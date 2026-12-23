// Backend: sampling, agent attribution, leak detection, pressure, Docker, reservations, status/history output.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace MemWatch
{
    enum Level { Healthy, Tight, Critical }

    class Group
    {
        public string Name, Kind;                 // app | agent | wsl | chrome | system
        public int Count; public long Bytes;
        public List<int> Pids = new List<int>();
    }

    class Agent
    {
        public int Pid; public string Kind, Host, Cwd, Label;
        public long Bytes, ChildBytes; public int Processes; public double AgeMin, Growth; public bool Leak;
        public List<int> Pids = new List<int>();
    }

    class LeakInfo { public int Pid; public string Name, Label; public long Bytes; public double Growth, Window; public List<int> Pids; }
    class Container { public string Id, Name; public double MemMB, MemPct, Cpu; }
    // MB = requested; UsedMB = what the owner's process tree already uses; Effective = the part still held back.
    class Reservation
    {
        public string Id, Label; public long MB, UsedMB; public int OwnerPid; public DateTime Expires;
        public long Effective { get { return Math.Max(0, MB - UsedMB); } }
    }
    class Rec { public string Key, Title, Sub, Button, Action; public Action Run; }

    class Snap
    {
        public DateTime At = DateTime.Now;
        public long Total, Avail, CommitUsed, CommitLimit, Compressed; public int Load;
        public List<Group> Groups = new List<Group>();
        public List<Agent> Agents = new List<Agent>();
        public List<LeakInfo> Leaks = new List<LeakInfo>();
        public List<Container> Containers = new List<Container>();
        public List<Reservation> Reservations = new List<Reservation>();
        public long WslBytes; public bool WslRunning;
        public int RunawayPid; public string RunawayName; public long RunawayBytes; public List<int> RunawayPids;
        public double CommitPct { get { return CommitLimit == 0 ? 0 : 100.0 * CommitUsed / CommitLimit; } }
        public long AgentBytes { get { return Agents.Sum(a => a.Bytes); } }
        public long ReservedMB { get { return Reservations.Sum(r => r.Effective); } }
    }

    static class Fmt
    {
        public static string GB(long b)
        {
            double g = b / 1073741824.0;
            if (g >= 10) return g.ToString("0") + " GB";
            if (b >= 1000L * 1048576) return g.ToString("0.0") + " GB";
            return (b / 1048576.0).ToString("0") + " MB";
        }
        public static string MBs(double mb) { return mb >= 1024 ? (mb / 1024).ToString("0.0") + " GB" : mb.ToString("0") + " MB"; }
        public static string Iso(DateTime d) { return d.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture); }
    }

    // ------------------------------------------------------------------ paging pressure
    static class Pressure
    {
        static System.Diagnostics.PerformanceCounter counter;
        static bool tried;
        const double HeavyPagesPerSecond = 1500;
        static int consecutiveHeavySamples;
        public static bool SustainedHeavy { get { return consecutiveHeavySamples >= 3; } }
        public static double Faults;                 // smoothed hard-fault page reads / s
        public static string Paging = "none";        // none | light | heavy
        public static void Sample()
        {
            try
            {
                if (counter == null && !tried) { tried = true; counter = new System.Diagnostics.PerformanceCounter("Memory", "Pages Input/sec", true); counter.NextValue(); return; }
                if (counter == null) return;
                RecordSample(counter.NextValue());
            }
            catch
            {
                counter = null;
                consecutiveHeavySamples = 0;
                Faults = 0;
                Paging = "none";
            }
        }

        internal static void RecordSample(double pagesPerSecond)
        {
            consecutiveHeavySamples = pagesPerSecond > HeavyPagesPerSecond ? Math.Min(3, consecutiveHeavySamples + 1) : 0;
            Faults = Faults * 0.7 + pagesPerSecond * 0.3;
            Paging = SustainedHeavy || Faults > HeavyPagesPerSecond ? "heavy" : Faults > 400 ? "light" : "none";
        }
    }

    // ------------------------------------------------------------------ growth tracking (leaks)
    static class Tracker
    {
        const double WindowMin = 10;
        static readonly Dictionary<string, List<KeyValuePair<DateTime, double>>> series = new Dictionary<string, List<KeyValuePair<DateTime, double>>>();

        public static void Add(string key, long bytes, DateTime now)
        {
            List<KeyValuePair<DateTime, double>> s;
            if (!series.TryGetValue(key, out s)) { s = new List<KeyValuePair<DateTime, double>>(); series[key] = s; }
            if (s.Count > 0 && (now - s[s.Count - 1].Key).TotalSeconds < 9) return;     // one sample per ~10 s
            s.Add(new KeyValuePair<DateTime, double>(now, bytes / 1048576.0));
            while (s.Count > 0 && (now - s[0].Key).TotalMinutes > WindowMin) s.RemoveAt(0);
        }

        public static void Prune(HashSet<string> alive)
        {
            foreach (var k in series.Keys.Where(k => !alive.Contains(k)).ToList()) series.Remove(k);
        }

        /// Least-squares slope in MB/min. Leak = sustained (>=5 min), steep (>=40 MB/min), large (>=400 MB) and steady (R^2 >= 0.7).
        public static bool Analyze(string key, out double slope, out double window)
        {
            slope = 0; window = 0;
            List<KeyValuePair<DateTime, double>> s;
            if (!series.TryGetValue(key, out s) || s.Count < 6) return false;
            DateTime t0 = s[0].Key; int n = s.Count;
            double mx = 0, my = 0;
            foreach (var p in s) { mx += (p.Key - t0).TotalMinutes; my += p.Value; }
            mx /= n; my /= n;
            double sxy = 0, sxx = 0, syy = 0;
            foreach (var p in s) { double dx = (p.Key - t0).TotalMinutes - mx, dy = p.Value - my; sxy += dx * dy; sxx += dx * dx; syy += dy * dy; }
            if (sxx <= 0) return false;
            slope = sxy / sxx;
            window = (s[n - 1].Key - t0).TotalMinutes;
            double r2 = syy <= 0 ? 0 : (sxy * sxy) / (sxx * syy);
            double growth = s[n - 1].Value - s[0].Value;
            return window >= 5 && slope >= 40 && growth >= 400 && r2 >= 0.7;
        }
    }

    // ------------------------------------------------------------------ learned state (agent footprint, prefs)
    static class Learned
    {
        public static double AgentAvgMB = 650; public static long Samples; public static bool AutoReclaim;
        static DateTime lastSave = DateTime.MinValue, lastLearn = DateTime.MinValue;
        static string FilePath { get { return Path.Combine(Program.Dir, "tray-state.json"); } }

        public static void Load()
        {
            try
            {
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(FilePath));
                if (d.ContainsKey("agent_avg_mb")) AgentAvgMB = Convert.ToDouble(d["agent_avg_mb"], CultureInfo.InvariantCulture);
                if (d.ContainsKey("samples")) Samples = Convert.ToInt64(d["samples"]);
                if (d.ContainsKey("auto_reclaim")) AutoReclaim = Convert.ToBoolean(d["auto_reclaim"]);
            }
            catch { }
        }

        public static void Save()
        {
            try
            {
                var d = new Dictionary<string, object> { { "agent_avg_mb", Math.Round(AgentAvgMB) }, { "samples", Samples }, { "auto_reclaim", AutoReclaim } };
                File.WriteAllText(FilePath, new JavaScriptSerializer().Serialize(d));
            }
            catch { }
        }

        /// Once a minute, fold settled worker agents (>= 3 min old) into an EWMA of per-agent footprint.
        public static void Learn(Snap s)
        {
            if ((DateTime.Now - lastLearn).TotalSeconds < 60) return;
            lastLearn = DateTime.Now;
            foreach (var a in s.Agents.Where(a => a.AgeMin >= 3 && (a.Host == "Orca" || a.Host == "Terminal") && !a.Leak))
            {
                double mb = a.Bytes / 1048576.0;
                AgentAvgMB = Samples < 20 ? (AgentAvgMB * Samples + mb) / (Samples + 1) : AgentAvgMB * 0.95 + mb * 0.05;
                Samples++;
            }
            if ((DateTime.Now - lastSave).TotalMinutes >= 5) { Save(); lastSave = DateTime.Now; }
        }
    }

    // ------------------------------------------------------------------ Docker (background, only while the WSL VM runs)
    static class Docker
    {
        public static List<Container> Latest = new List<Container>();
        static int busy; static DateTime last = DateTime.MinValue;
        static readonly string Exe = Find();

        static string Find()
        {
            var c = new List<string> {
                Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\Programs\DockerDesktop\resources\bin\docker.exe"),
                @"C:\Program Files\Docker\Docker\resources\bin\docker.exe" };
            foreach (var p in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')) if (p.Length > 0) c.Add(Path.Combine(p.Trim(), "docker.exe"));
            return c.FirstOrDefault(File.Exists);
        }

        public static void Poke(bool wslUp)
        {
            if (!wslUp) { Latest = new List<Container>(); return; }
            if (Exe == null || (DateTime.Now - last).TotalSeconds < 20) return;
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            last = DateTime.Now;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { Latest = Query(); } catch { }
                finally { Interlocked.Exchange(ref busy, 0); }
            });
        }

        static List<Container> Query()
        {
            var list = new List<Container>();
            var psi = new ProcessStartInfo(Exe, "stats --no-stream --format \"{{json .}}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var p = Process.Start(psi))
            {
                var outTask = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(12000)) { try { p.Kill(); } catch { } return list; }
                var js = new JavaScriptSerializer();
                foreach (var line in outTask.Result.Split('\n'))
                {
                    if (line.Trim().Length == 0) continue;
                    try
                    {
                        var d = js.Deserialize<Dictionary<string, object>>(line);
                        string usage = Convert.ToString(d["MemUsage"]);
                        list.Add(new Container
                        {
                            Id = Convert.ToString(d["ID"]), Name = Convert.ToString(d["Name"]),
                            MemMB = SizeMB(usage.Split('/')[0]), MemPct = Pct(d["MemPerc"]), Cpu = Pct(d["CPUPerc"])
                        });
                    }
                    catch { }
                }
            }
            return list.OrderByDescending(c => c.MemMB).ToList();
        }

        static double Pct(object o) { double v; double.TryParse(Convert.ToString(o).Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out v); return v; }
        static double SizeMB(string s)
        {
            s = s.Trim(); int i = 0;
            while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.')) i++;
            double v; double.TryParse(s.Substring(0, i), NumberStyles.Float, CultureInfo.InvariantCulture, out v);
            string u = s.Substring(i).Trim().ToUpperInvariant();
            if (u.StartsWith("G")) return v * 1024; if (u.StartsWith("K")) return v / 1024; if (u.StartsWith("B")) return v / 1048576; return v;
        }

        public static void Stop(string id) { Run("stop " + id); }
        public static void ReclaimCache() { Spawn("wsl.exe", "-d docker-desktop sh -c \"sync; echo 1 > /proc/sys/vm/drop_caches\""); }
        static void Run(string args) { if (Exe != null) Spawn(Exe, args); last = DateTime.MinValue; }
        public static void Spawn(string exe, string args)
        {
            try { Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true }); } catch { }
        }
    }

    // ------------------------------------------------------------------ reservations (written by the memwatch CLI)
    static class Reservations
    {
        public static List<Reservation> Read()
        {
            var list = new List<Reservation>();
            string dir = Path.Combine(Program.Dir, "reservations");
            if (!Directory.Exists(dir)) return list;
            var js = new JavaScriptSerializer();
            foreach (var f in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    var d = js.Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
                    DateTime exp = DateTime.Parse(Convert.ToString(d["expires"]), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToLocalTime();
                    bool alive = exp > DateTime.Now;
                    object owner; int ownerPid = 0;
                    if (alive && d.TryGetValue("owner_pid", out owner) && owner != null)
                    {
                        ownerPid = Convert.ToInt32(owner);
                        try { using (Process.GetProcessById(ownerPid)) { } } catch { alive = false; }
                    }
                    if (!alive) { try { File.Delete(f); } catch { } continue; }
                    list.Add(new Reservation { Id = Convert.ToString(d["id"]), Label = Convert.ToString(d["label"]), MB = Convert.ToInt64(d["mb"]), OwnerPid = ownerPid, Expires = exp });
                }
                catch { }
            }
            return list;
        }
    }

    // ------------------------------------------------------------------ sampler
    static class Sampler
    {
        const long GB = 1L << 30;
        public const long RunawayBytes = 4 * GB;
        public const int CriticalFreePct = 8, HealthyFreePct = 20;
        const long BytesPerMB = 1048576;
        static readonly int Session = Native.CurrentSession();
        static readonly int Self = Process.GetCurrentProcess().Id;

        static readonly HashSet<string> AgentLike = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "node", "claude", "codex", "bun", "python", "pythonw", "uv", "deno", "cursor-agent", "gemini" };
        static readonly Dictionary<string, string> AgentRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            { { "claude", "claude" }, { "codex", "codex" }, { "cursor-agent", "cursor" }, { "gemini", "gemini" } };
        static readonly HashSet<string> Protected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System","Idle","Registry","smss","csrss","wininit","winlogon","services","lsass","svchost","dwm","explorer",
            "fontdrvhost","sihost","ctfmon","audiodg","MsMpEng","Memory Compression","SearchHost","StartMenuExperienceHost",
            "ShellExperienceHost","TextInputHost","RuntimeBroker","conhost","WorkloadsSessionHost","TiWorker","TrustedInstaller",
            "SearchIndexer","spoolsv","powershell","pwsh","WindowsTerminal","OpenConsole","orca","Orca","orca-sidecar","orca-terminal-host",
            "MemWatchTray","Taskmgr","ShellHost","dllhost","taskhostw","LockApp","SecurityHealthSystray","SecurityHealthService","WmiPrvSE",
            "MpDefenderCoreService","NisSrv","MicrosoftSecurityApp","AggregatorHost","UserOOBEBroker","ApplicationFrameHost","bash","cmd"
        };
        static readonly Dictionary<string, string> Friendly = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            {"vmmem","WSL \u00B7 Docker"},{"vmmemWSL","WSL \u00B7 Docker"},{"chrome","Chrome"},{"msedge","Edge"},{"msedgewebview2","WebView2 apps"},
            {"WorkloadsSessionHost","Windows AI"},{"dwm","Desktop compositor"},{"MsMpEng","Defender"},{"Memory Compression","Compressed memory"},
            {"svchost","Windows services"},{"node","Node"},{"claude","Claude Code"},{"codex","Codex CLI"},{"orca","Orca"},{"Code","VS Code"},
            {"Cursor","Cursor"},{"Docker Desktop","Docker Desktop"},{"com.docker.backend","Docker backend"},{"TiWorker","Windows Update"},
            {"SearchIndexer","Search indexer"},{"explorer","Explorer"},{"python","Python"},{"bun","Bun"},
            {"OneDrive.Sync.Service","OneDrive"},{"cursor-agent","Cursor agent"}
        };

        static readonly Dictionary<int, string> cmdCache = new Dictionary<int, string>();
        static readonly Dictionary<int, string> cwdCache = new Dictionary<int, string>();
        static readonly Dictionary<int, DateTime> startCache = new Dictionary<int, DateTime>();
        static readonly Dictionary<string, string> pathCache = new Dictionary<string, string>();

        static string ExeBase(string exe) { return exe == null ? "" : exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe.Substring(0, exe.Length - 4) : exe; }

        static bool IsCodexApp(int pid, string name)
        {
            if (!name.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase)) return false;
            string path;
            if (!pathCache.TryGetValue("chatgpt", out path)) { path = Native.PathOf(pid) ?? ""; if (path.Length > 0) pathCache["chatgpt"] = path; }
            return path.IndexOf("OpenAI.Codex", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static string FriendlyName(int pid, string n)
        {
            if (n.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase)) return IsCodexApp(pid, n) ? "Codex app" : "ChatGPT";
            string f; return Friendly.TryGetValue(n, out f) ? f : n;
        }

        static string KindOf(string n, int pid, int session)
        {
            if (n.StartsWith("vmmem", StringComparison.OrdinalIgnoreCase)) return "wsl";
            if (AgentLike.Contains(n)) return "agent";
            if (n.Equals("chrome", StringComparison.OrdinalIgnoreCase)) return "chrome";
            if (Protected.Contains(n) || session != Session || pid == Self) return "system";
            return "app";
        }

        public static string CommandLine(int pid)
        {
            string c;
            if (cmdCache.TryGetValue(pid, out c)) return c;
            c = "";
            try
            {
                using (var q = new ManagementObjectSearcher("SELECT CommandLine FROM Win32_Process WHERE ProcessId=" + pid))
                    foreach (ManagementObject o in q.Get()) { c = (o["CommandLine"] as string) ?? ""; o.Dispose(); }
            }
            catch { }
            cmdCache[pid] = c; return c;
        }

        public static void Memory(Snap s)
        {
            var m = new Native.MEMSTATUS();
            Native.GlobalMemoryStatusEx(m);
            s.Total = (long)m.ullTotalPhys; s.Avail = (long)m.ullAvailPhys; s.Load = (int)m.dwMemoryLoad;
            s.CommitLimit = (long)m.ullTotalPageFile; s.CommitUsed = (long)(m.ullTotalPageFile - m.ullAvailPageFile);
        }

        public static Snap Full()
        {
            var s = new Snap(); Memory(s);
            var tree = Native.ProcessTree();
            var bytes = new Dictionary<int, long>();
            var names = new Dictionary<int, string>();
            var map = new Dictionary<string, Group>();

            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id == 0 || p.Id == 4) continue;
                    string n = p.ProcessName;
                    string kind = KindOf(n, p.Id, p.SessionId);
                    long b = kind == "wsl" ? p.WorkingSet64 : p.PrivateMemorySize64;   // VM memory isn't process-private on the host
                    if (n == "Memory Compression") s.Compressed = p.WorkingSet64;
                    bytes[p.Id] = b; names[p.Id] = n;
                    string fname = FriendlyName(p.Id, n);
                    Group g;
                    if (!map.TryGetValue(fname, out g)) { g = new Group { Name = fname, Kind = kind }; map[fname] = g; }
                    else if (kind == "system") g.Kind = "system";
                    g.Count++; g.Bytes += b; g.Pids.Add(p.Id);
                    if (kind == "wsl") { s.WslBytes += b; s.WslRunning = s.WslRunning || b > 0; }
                }
                catch { }
                finally { p.Dispose(); }
            }
            s.Groups = map.Values.OrderByDescending(g => g.Bytes).ToList();

            BuildAgents(s, tree, bytes, names);
            DetectLeaks(s, bytes, names);

            s.Containers = Docker.Latest;
            Docker.Poke(s.WslRunning);
            s.Reservations = Reservations.Read();
            // A running job's real usage already shows up in "available"; only hold back what it hasn't used yet.
            foreach (var r in s.Reservations.Where(r => r.OwnerPid != 0))
            {
                long used = 0; var stack = new Stack<int>(); var seen = new HashSet<int>(); stack.Push(r.OwnerPid);
                while (stack.Count > 0)
                {
                    int pid = stack.Pop(); if (!seen.Add(pid)) continue;
                    long b; if (bytes.TryGetValue(pid, out b)) used += b;
                    foreach (var kv in tree) if (kv.Value.Parent == pid && kv.Key != pid) stack.Push(kv.Key);
                }
                r.UsedMB = used / 1048576;
            }
            Learned.Learn(s);
            foreach (var pid in cmdCache.Keys.Where(k => !bytes.ContainsKey(k)).ToList()) { cmdCache.Remove(pid); cwdCache.Remove(pid); startCache.Remove(pid); }
            return s;
        }

        // An agent = an agent root process (claude/codex/...) + every descendant (its MCP servers, shells, builds).
        static void BuildAgents(Snap s, Dictionary<int, Native.ProcNode> tree, Dictionary<int, long> bytes, Dictionary<int, string> names)
        {
            var children = new Dictionary<int, List<int>>();
            foreach (var kv in tree)
            {
                List<int> l;
                if (!children.TryGetValue(kv.Value.Parent, out l)) { l = new List<int>(); children[kv.Value.Parent] = l; }
                l.Add(kv.Key);
            }
            foreach (var kv in tree)
            {
                string n = ExeBase(kv.Value.Exe), kind;
                if (!AgentRoots.TryGetValue(n, out kind) || !bytes.ContainsKey(kv.Key)) continue;
                // skip if an ancestor is already an agent root (it is part of that agent)
                bool nested = false; int cur = kv.Value.Parent;
                for (int i = 0; i < 8 && tree.ContainsKey(cur); i++) { if (AgentRoots.ContainsKey(ExeBase(tree[cur].Exe))) { nested = true; break; } cur = tree[cur].Parent; }
                if (nested) continue;
                if (kind == "claude" && CommandLine(kv.Key).Contains("--chrome-native-host")) continue;   // browser bridge helper, not an agent

                var a = new Agent { Pid = kv.Key, Kind = kind, Host = HostOf(kv.Key, tree, names) };
                var stack = new Stack<int>(); stack.Push(kv.Key);
                var seen = new HashSet<int>();
                while (stack.Count > 0)
                {
                    int pid = stack.Pop();
                    if (!seen.Add(pid)) continue;
                    long b; if (bytes.TryGetValue(pid, out b)) { a.Bytes += b; a.Processes++; a.Pids.Add(pid); if (pid != kv.Key) a.ChildBytes += b; }
                    List<int> ch; if (children.TryGetValue(pid, out ch)) foreach (var c in ch) if (c != pid) stack.Push(c);
                }
                string cwd;
                if (!cwdCache.TryGetValue(a.Pid, out cwd)) { cwd = Native.CwdOf(a.Pid) ?? ""; cwdCache[a.Pid] = cwd; }
                a.Cwd = cwd; a.Label = a.Host == "Codex app" ? "Codex desktop" : LabelOf(cwd, a.Host);
                DateTime st;
                if (!startCache.TryGetValue(a.Pid, out st)) { try { using (var p = Process.GetProcessById(a.Pid)) st = p.StartTime; } catch { st = DateTime.Now; } startCache[a.Pid] = st; }
                a.AgeMin = (DateTime.Now - st).TotalMinutes;
                s.Agents.Add(a);
            }
            s.Agents = s.Agents.OrderByDescending(a => a.Bytes).ToList();
        }

        static string HostOf(int pid, Dictionary<int, Native.ProcNode> tree, Dictionary<int, string> names)
        {
            bool shell = false; int cur = tree.ContainsKey(pid) ? tree[pid].Parent : 0;
            for (int i = 0; i < 10 && tree.ContainsKey(cur); i++)
            {
                string n = ExeBase(tree[cur].Exe);
                if (n.Equals("Orca", StringComparison.OrdinalIgnoreCase)) return "Orca";
                if (n.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase)) return IsCodexApp(cur, n) ? "Codex app" : "ChatGPT";
                if (n.Equals("Code", StringComparison.OrdinalIgnoreCase)) return "VS Code";
                if (n.Equals("Cursor", StringComparison.OrdinalIgnoreCase)) return "Cursor";
                if (n == "bash" || n == "cmd" || n == "powershell" || n == "pwsh" || n == "WindowsTerminal" || n == "OpenConsole" || n == "wezterm-gui") shell = true;
                cur = tree[cur].Parent;
            }
            return shell ? "Terminal" : "Other";
        }

        static string LabelOf(string cwd, string host)
        {
            if (string.IsNullOrEmpty(cwd)) return host + " session";
            var parts = cwd.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return cwd;
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
            if (cwd.Equals(home, StringComparison.OrdinalIgnoreCase)) return "~ (home)";
            return parts.Length >= 2 ? parts[parts.Length - 2] + "/" + parts[parts.Length - 1] : parts[parts.Length - 1];
        }

        static void DetectLeaks(Snap s, Dictionary<int, long> bytes, Dictionary<int, string> names)
        {
            var now = DateTime.Now; var alive = new HashSet<string>();
            var agentOf = new Dictionary<int, Agent>();
            foreach (var a in s.Agents) foreach (var pid in a.Pids) agentOf[pid] = a;

            foreach (var a in s.Agents)
            {
                string key = "a:" + a.Pid; alive.Add(key); Tracker.Add(key, a.Bytes, now);
                double slope, win;
                a.Leak = Tracker.Analyze(key, out slope, out win); a.Growth = slope;
                if (a.Leak) s.Leaks.Add(new LeakInfo { Pid = a.Pid, Name = a.Kind, Label = a.Label, Bytes = a.Bytes, Growth = slope, Window = win, Pids = a.Pids });
                if (a.Bytes > RunawayBytes && a.Bytes > s.RunawayBytes) { s.RunawayPid = a.Pid; s.RunawayName = a.Kind + " \u00B7 " + a.Label; s.RunawayBytes = a.Bytes; s.RunawayPids = a.Pids; }
            }
            foreach (var kv in bytes)
            {
                if (kv.Value < 300L << 20) continue;
                string n = names[kv.Key];
                if (n.StartsWith("vmmem", StringComparison.OrdinalIgnoreCase) || n == "Memory Compression" || n == "System") continue;
                string key = "p:" + kv.Key; alive.Add(key); Tracker.Add(key, kv.Value, now);
                double slope, win;
                if (!Tracker.Analyze(key, out slope, out win)) continue;
                Agent owner; agentOf.TryGetValue(kv.Key, out owner);
                if (owner != null && owner.Leak) continue;                     // already reported at agent level
                s.Leaks.Add(new LeakInfo { Pid = kv.Key, Name = n, Label = owner != null ? owner.Label : FriendlyName(kv.Key, n), Bytes = kv.Value, Growth = slope, Window = win, Pids = new List<int> { kv.Key } });
                if (AgentLike.Contains(n) && kv.Value > RunawayBytes && kv.Value > s.RunawayBytes)
                { s.RunawayPid = kv.Key; s.RunawayName = n + (owner != null ? " \u00B7 " + owner.Label : ""); s.RunawayBytes = kv.Value; s.RunawayPids = new List<int> { kv.Key }; }
            }
            Tracker.Prune(alive);
            s.Leaks = s.Leaks.OrderByDescending(l => l.Growth).ToList();
        }

        // ------------------------------------------------------------------ evaluation
        public static Level Eval(Snap s)
        {
            if (s.Avail * 100 >= s.Total * HealthyFreePct) return Level.Healthy;
            return s.Avail * 100 < s.Total * CriticalFreePct || Pressure.SustainedHeavy ? Level.Critical : Level.Tight;
        }

        public static string Reason(Snap s)
        {
            double usedPct = s.Total == 0 ? 0 : 100.0 * (s.Total - s.Avail) / s.Total;
            string reason = usedPct.ToString("0.00", CultureInfo.InvariantCulture) + "% physical RAM used, " + Fmt.GB(s.Avail) + " available";
            if (Pressure.Paging == "none") return reason;
            string paging = Pressure.SustainedHeavy ? "sustained heavy" : Pressure.Paging;
            return reason + "; " + paging + " paging to disk (" + Pressure.Faults.ToString("0") + " smoothed pages/s)";
        }

        public static long FloorMB(Snap s) { return (long)Math.Ceiling(s.Total * CriticalFreePct / (100.0 * BytesPerMB)); }
        public static long BudgetMB(Snap s, Level level, long reserved)
        {
            return level == Level.Critical ? 0 : Math.Max(0, s.Avail / BytesPerMB - FloorMB(s) - reserved);
        }
        public static long BudgetMB(Snap s) { return BudgetMB(s, Eval(s), s.ReservedMB); }
        public static double AgentBudgetMB { get { return Math.Max(200, Math.Round(Learned.AgentAvgMB)); } }
        public static int Room(Snap s) { return (int)(BudgetMB(s) / AgentBudgetMB); }

        // Ordered rules: the single most useful action right now, or null when nothing needs doing.
        public static Rec Recommend(Snap s, Level lv)
        {
            if (s.RunawayPid != 0)
            {
                var pids = (s.RunawayPids ?? new List<int> { s.RunawayPid }).ToArray();
                return new Rec { Key = "runaway:" + s.RunawayPid, Action = "end_process", Title = s.RunawayName + " is using " + Fmt.GB(s.RunawayBytes),
                    Sub = "Likely runaway \u00B7 ends " + pids.Length + (pids.Length == 1 ? " process" : " processes"), Button = "End", Run = () => Kill(pids) };
            }
            var leak = s.Leaks.FirstOrDefault();
            if (leak != null)
            {
                var pids = leak.Pids.ToArray();
                return new Rec { Key = "leak:" + leak.Pid, Action = "end_process", Title = leak.Label + " is growing " + leak.Growth.ToString("0") + " MB/min",
                    Sub = Fmt.GB(leak.Bytes) + " now \u00B7 steady climb for " + leak.Window.ToString("0") + " min", Button = "End", Run = () => Kill(pids) };
            }
            if (lv == Level.Healthy) return null;
            var big = s.Containers.FirstOrDefault(c => c.MemMB > 1536);
            if (big != null)
            {
                string id = big.Id;
                return new Rec { Key = "ctr:" + id, Action = "stop_container", Title = "Container " + big.Name + " uses " + Fmt.MBs(big.MemMB), Sub = "Stops it; start again with docker start", Button = "Stop", Run = () => Docker.Stop(id) };
            }
            if (s.WslBytes > 2 * GB)
                return new Rec { Key = "wsl", Action = "shutdown_wsl", Title = "WSL \u00B7 Docker is holding " + Fmt.GB(s.WslBytes), Sub = "Shuts down the VM and any running containers", Button = "Shut down", Run = ShutdownWsl };
            var chrome = s.Groups.FirstOrDefault(g => g.Kind == "chrome");
            if (chrome != null && chrome.Bytes > 3 * GB)
                return new Rec { Key = "chrome", Action = "review_tabs", Title = "Chrome is using " + Fmt.GB(chrome.Bytes), Sub = chrome.Count + " processes \u00B7 discard background tabs", Button = "Review", Run = ChromeDiscards };
            var app = s.Groups.FirstOrDefault(g => g.Kind == "app" && g.Bytes > 512L << 20);
            if (app != null)
            {
                var pids = app.Pids.ToArray();
                return new Rec { Key = "quit:" + app.Name, Action = "quit_app", Title = "Quit " + app.Name, Sub = "Frees ~" + Fmt.GB(app.Bytes) + " \u00B7 force quits " + app.Count + (app.Count == 1 ? " process" : " processes"), Button = "Quit", Run = () => Kill(pids) };
            }
            return null;
        }

        public static void Kill(IEnumerable<int> pids)
        {
            // children first so parents can't respawn them
            foreach (int pid in pids.Reverse()) { try { using (var p = Process.GetProcessById(pid)) p.Kill(); } catch { } }
        }
        public static void ShutdownWsl() { Docker.Spawn("wsl.exe", "--shutdown"); }
        public static void ChromeDiscards() { try { Process.Start(new ProcessStartInfo("chrome.exe", "chrome://discards") { UseShellExecute = true }); } catch { } }
    }

    // ------------------------------------------------------------------ outputs for agents + digest
    static class Output
    {
        static DateTime lastHistoryMinute = DateTime.MinValue;
        static readonly JavaScriptSerializer Js = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };

        public static void WriteStatus(Snap mem, Snap full, Level lv, Rec rec)
        {
            try
            {
                var now = DateTime.Now;
                long availMB = mem.Avail / 1048576;
                var reservations = full.Reservations;
                long reserved = reservations.Sum(r => r.Effective);
                long budget = Sampler.BudgetMB(mem, lv, reserved);
                var d = new Dictionary<string, object>
                {
                    { "schema", "memwatch/1" },
                    { "updated", Fmt.Iso(now) },
                    { "updated_unix_ms", (long)(now.ToUniversalTime() - new DateTime(1970, 1, 1)).TotalMilliseconds },
                    { "level", lv.ToString().ToLowerInvariant() },
                    { "level_reason", Sampler.Reason(mem) },
                    { "memory", new Dictionary<string, object> {
                        { "total_mb", mem.Total / 1048576 }, { "available_mb", availMB }, { "used_pct", mem.Load },
                        { "commit_used_mb", mem.CommitUsed / 1048576 }, { "commit_limit_mb", mem.CommitLimit / 1048576 },
                        { "commit_pct", Math.Round(mem.CommitPct, 1) }, { "compressed_mb", full.Compressed / 1048576 } } },
                    { "pressure", new Dictionary<string, object> { { "hard_faults_per_sec", Math.Round(Pressure.Faults) }, { "paging", Pressure.Paging }, { "sustained_heavy", Pressure.SustainedHeavy } } },
                    { "budget", new Dictionary<string, object> {
                        { "reserve_floor_mb", Sampler.FloorMB(mem) }, { "reserved_mb", reserved }, { "available_for_new_work_mb", budget },
                        { "agent_avg_mb", Sampler.AgentBudgetMB }, { "room_for_agents", (int)(budget / Sampler.AgentBudgetMB) } } },
                    { "agents", full.Agents.Select(a => (object)new Dictionary<string, object> {
                        { "pid", a.Pid }, { "kind", a.Kind }, { "host", a.Host }, { "cwd", a.Cwd }, { "label", a.Label },
                        { "mb", a.Bytes / 1048576 }, { "processes", a.Processes }, { "mcp_mb", a.ChildBytes / 1048576 },
                        { "growth_mb_per_min", Math.Round(a.Growth, 1) }, { "leak_suspect", a.Leak }, { "age_min", Math.Round(a.AgeMin) } }).ToList() },
                    { "groups", full.Groups.Take(10).Select(g => (object)new Dictionary<string, object> {
                        { "name", g.Name }, { "kind", g.Kind }, { "count", g.Count }, { "mb", g.Bytes / 1048576 } }).ToList() },
                    { "wsl", new Dictionary<string, object> { { "running", full.WslRunning }, { "mb", full.WslBytes / 1048576 } } },
                    { "containers", full.Containers.Select(c => (object)new Dictionary<string, object> {
                        { "id", c.Id }, { "name", c.Name }, { "mem_mb", Math.Round(c.MemMB) }, { "mem_pct", c.MemPct }, { "cpu_pct", c.Cpu } }).ToList() },
                    { "leaks", full.Leaks.Select(l => (object)new Dictionary<string, object> {
                        { "pid", l.Pid }, { "name", l.Name }, { "label", l.Label }, { "mb", l.Bytes / 1048576 },
                        { "growth_mb_per_min", Math.Round(l.Growth, 1) }, { "window_min", Math.Round(l.Window, 1) } }).ToList() },
                    { "recommendation", rec == null ? null : new Dictionary<string, object> { { "title", rec.Title }, { "detail", rec.Sub }, { "action", rec.Action } } },
                    { "reservations", reservations.Select(r => (object)new Dictionary<string, object> {
                        { "id", r.Id }, { "label", r.Label }, { "mb", r.MB }, { "used_mb", r.UsedMB }, { "effective_mb", r.Effective },
                        { "owner_pid", r.OwnerPid }, { "expires", Fmt.Iso(r.Expires) } }).ToList() }
                };
                string path = Path.Combine(Program.Dir, "status.json"), tmp = path + ".tmp";
                File.WriteAllText(tmp, Js.Serialize(d), new UTF8Encoding(false));
                try { if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path); }
                catch { File.Copy(tmp, path, true); File.Delete(tmp); }
            }
            catch { }
        }

        public static void WriteHistory(Snap mem, Snap full, Level lv)
        {
            var now = DateTime.Now; var minute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);
            if (minute == lastHistoryMinute) return;
            lastHistoryMinute = minute;
            try
            {
                string dir = Path.Combine(Program.Dir, "history"); Directory.CreateDirectory(dir);
                string f = Path.Combine(dir, now.ToString("yyyy-MM-dd") + ".csv");
                if (!File.Exists(f)) File.WriteAllText(f, "time,used_pct,available_mb,commit_pct,hard_faults,paging,level,agents,agent_mb,wsl_mb,reserved_mb,top,agent_detail\r\n");
                Func<string, string> clean = x => (x ?? "").Replace(",", " ").Replace(";", " ").Replace("|", " ").Replace("=", " ");
                string top = string.Join(";", full.Groups.Take(5).Select(g => clean(g.Name) + "=" + g.Bytes / 1048576));
                string ag = string.Join(";", full.Agents.Select(a => clean(a.Label) + "|" + a.Kind + "|" + a.Bytes / 1048576));
                File.AppendAllText(f, string.Join(",", new[] {
                    now.ToString("yyyy-MM-ddTHH:mm:ss"), mem.Load.ToString(), (mem.Avail / 1048576).ToString(), mem.CommitPct.ToString("0.0", CultureInfo.InvariantCulture),
                    Pressure.Faults.ToString("0"), Pressure.Paging, lv.ToString().ToLowerInvariant(), full.Agents.Count.ToString(), (full.AgentBytes / 1048576).ToString(),
                    (full.WslBytes / 1048576).ToString(), full.ReservedMB.ToString(), top, ag }) + "\r\n");
            }
            catch { }
        }
    }
}
