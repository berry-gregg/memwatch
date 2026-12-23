// App shell: tray glyph, timers, hotkey, menu, proactive alerts, status/history output.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MemWatch
{
    // Receives the global hotkey (Win+Alt+M).
    class HotkeyWindow : NativeWindow, IDisposable
    {
        readonly Action onHotkey;
        public HotkeyWindow(Action onHotkey)
        {
            this.onHotkey = onHotkey;
            CreateHandle(new CreateParams());
            Native.RegisterHotKey(Handle, 1, 0x0001 | 0x0008 | 0x4000, (uint)Keys.M);   // ALT | WIN | NOREPEAT
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == 1) onHotkey();
            base.WndProc(ref m);
        }
        public void Dispose() { Native.UnregisterHotKey(Handle, 1); DestroyHandle(); }
    }

    static class Program
    {
        public static readonly string Dir = Environment.GetEnvironmentVariable("MEMWATCH_DIR") ?? Path.GetDirectoryName(Application.ExecutablePath);
        public const int HistoryLen = 450;                 // 15 min at 2 s
        static readonly List<float> History = new List<float>();
        static NotifyIcon tray; static Flyout fly;
        static IntPtr lastIcon = IntPtr.Zero; static string lastGlyph = "";
        static Snap lastFull = new Snap(); static DateTime lastFullAt = DateTime.MinValue, lastAlertAt = DateTime.MinValue, lastReclaim = DateTime.MinValue;
        static Level lastLevel = Level.Healthy; static int lastRunaway; static readonly HashSet<int> alertedLeaks = new HashSet<int>();
        static System.Windows.Forms.Timer timer;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "MemWatch Tray";

        // Design check: MemWatchTray.exe --render out.png [dpi%] [tab]
        static void Render(string path, int dpiPct, string tabName)
        {
            try { Native.SetProcessDpiAwarenessContext((IntPtr)(-4)); } catch { }
            Learned.Load();
            for (int i = 0; i < 30; i++) History.Add(60 + (float)(8 * Math.Sin(i / 4.0)) + i * 0.3f);
            var f = new Flyout(History);
            f.CreateControl();
            Pressure.Sample(); Thread.Sleep(300); Pressure.Sample();
            var snap = Sampler.Full();
            f.Update(snap);
            f.SetScale(dpiPct / 100f);
            if (tabName != null) typeof(Flyout).GetField("tab", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).SetValue(f, tabName);
            using (var bmp = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height)); bmp.Save(path); }
        }

        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "--render") { Render(args[1], args.Length > 2 ? int.Parse(args[2]) : 150, args.Length > 3 ? args[3] : null); return; }
            bool created;
            using (var mutex = new Mutex(true, "Local\\MemWatchTray", out created))
            {
                if (!created) return;
                try { File.Delete(Path.Combine(Dir, "tray.quit")); } catch { }
                try { Native.SetProcessDpiAwarenessContext((IntPtr)(-4)); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Learned.Load();

                fly = new Flyout(History);
                tray = new NotifyIcon { Visible = true, Text = "MemWatch" };
                tray.MouseClick += (o, e) => { if (e.Button == MouseButtons.Left) Toggle(); };
                tray.BalloonTipClicked += (o, e) => Toggle();
                tray.ContextMenuStrip = BuildMenu();

                using (var hk = new HotkeyWindow(Toggle))
                {
                    timer = new System.Windows.Forms.Timer { Interval = 2000 };
                    timer.Tick += (o, e) => Tick();
                    Tick(); timer.Start();
                    Native.Trim();
                    Application.Run();
                }
                Learned.Save();
                tray.Visible = false;
            }
        }

        static ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip { ShowImageMargin = false };
            m.Items.Add("Open   (Win+Alt+M)", null, (o, e) => Toggle());
            var reclaim = new ToolStripMenuItem("Auto-reclaim Docker cache when tight") { CheckOnClick = true, Checked = Learned.AutoReclaim };
            reclaim.Click += (o, e) => { Learned.AutoReclaim = reclaim.Checked; Learned.Save(); };
            m.Items.Add(reclaim);
            var startup = new ToolStripMenuItem("Start with Windows") { CheckOnClick = true, Checked = IsStartup() };
            startup.Click += (o, e) => SetStartup(startup.Checked);
            m.Items.Add(startup);
            m.Items.Add("Open folder (logs, digests)", null, (o, e) => Process.Start("explorer.exe", Dir));
            m.Items.Add(new ToolStripSeparator());
            // Deliberate quit: leave a marker so the watchdog task doesn't relaunch us until next start.
            m.Items.Add("Quit MemWatch", null, (o, e) => { try { File.WriteAllText(Path.Combine(Dir, "tray.quit"), DateTime.Now.ToString("o")); } catch { } Application.Exit(); });
            return m;
        }

        static bool IsStartup() { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue(RunName) != null; }
        static void SetStartup(bool on)
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
            { if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\""); else k.DeleteValue(RunName, false); }
        }

        static void Toggle()
        {
            if (fly.Visible) { fly.HideFlyout(); return; }
            if ((DateTime.Now - fly.HiddenAt).TotalMilliseconds < 250) return;   // the tray click that just closed it
            lastFull = Sampler.Full(); lastFullAt = DateTime.Now;
            fly.ShowAt(lastFull);
        }

        public static void RefreshSoon()
        {
            var t = new System.Windows.Forms.Timer { Interval = 900 };
            t.Tick += (o, e) => { t.Stop(); t.Dispose(); lastFullAt = DateTime.MinValue; Tick(); };
            t.Start();
        }

        static void Tick()
        {
            Pressure.Sample();
            var mem = new Snap(); Sampler.Memory(mem);
            lock (History) { History.Add(mem.Load); if (History.Count > HistoryLen) History.RemoveAt(0); }

            // Full process scan: every tick while the flyout is open, every 10 s otherwise.
            if (fly.Visible || (DateTime.Now - lastFullAt).TotalSeconds >= 10)
            {
                lastFull = Sampler.Full(); lastFullAt = DateTime.Now;
                if (fly.Visible) fly.Update(lastFull);
                Heartbeat();
                Alerts(lastFull);
                AutoReclaim(lastFull);
                var top = lastFull.Groups.FirstOrDefault();
                string tip = "Memory " + mem.Load + "% \u00B7 " + Fmt.GB(mem.Avail) + " free" + (top != null ? "\n" + top.Name + " " + Fmt.GB(top.Bytes) : "");
                tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            }
            else if (fly.Visible) fly.Invalidate();

            // Merge fresh memory numbers with the latest process-level data for agents/consumers.
            var merged = lastFull; merged.Total = mem.Total; merged.Avail = mem.Avail; merged.Load = mem.Load; merged.CommitUsed = mem.CommitUsed; merged.CommitLimit = mem.CommitLimit;
            var lv = Sampler.Eval(merged);
            Output.WriteStatus(mem, merged, lv, Sampler.Recommend(merged, lv));
            Output.WriteHistory(mem, merged, lv);
            UpdateGlyph(mem, lv);
        }

        static void Heartbeat() { try { File.WriteAllText(Path.Combine(Dir, "tray.heartbeat"), DateTime.UtcNow.ToString("o")); } catch { } }

        static void AutoReclaim(Snap s)
        {
            if (!Learned.AutoReclaim || Sampler.Eval(s) == Level.Healthy || s.WslBytes < 2L << 30 || (DateTime.Now - lastReclaim).TotalMinutes < 10) return;
            lastReclaim = DateTime.Now; Docker.ReclaimCache();
        }

        // Proactive: notify on transitions only (critical, new runaway, new leak), 15 min cooldown.
        static void Alerts(Snap s)
        {
            var lv = Sampler.Eval(s);
            bool newCritical = lv == Level.Critical && lastLevel != Level.Critical;
            bool newRunaway = s.RunawayPid != 0 && s.RunawayPid != lastRunaway;
            var leak = s.Leaks.FirstOrDefault(l => !alertedLeaks.Contains(l.Pid));
            lastLevel = lv; lastRunaway = s.RunawayPid;
            if (!(newCritical || newRunaway || leak != null) || (DateTime.Now - lastAlertAt).TotalMinutes < 15 || fly.Visible) return;
            if (leak != null) alertedLeaks.Add(leak.Pid);
            var rec = Sampler.Recommend(s, lv);
            tray.ShowBalloonTip(6000, AlertTitle(s, newRunaway, leak != null), AlertBody(rec), ToolTipIcon.Warning);
            lastAlertAt = DateTime.Now;
        }

        internal static string AlertTitle(Snap s, bool runaway, bool leak)
        {
            return runaway ? "Runaway process" : leak ? "Possible memory leak" : "Memory critical \u00B7 " + Fmt.GB(s.Avail) + " free";
        }
        internal static string AlertBody(Rec rec) { return (rec != null ? rec.Title + ". " : "") + "Click to review."; }

        static void UpdateGlyph(Snap s, Level lv)
        {
            int pct = Math.Min(99, s.Load);
            string key = pct + ":" + lv;
            if (key == lastGlyph) return;
            lastGlyph = key;

            var th = Theme.Current();
            Color fg = lv == Level.Healthy ? (th.Light ? Color.FromArgb(26, 26, 26) : Color.White) : th.For(lv);
            const int N = 32;
            using (var bmp = new Bitmap(N, N))
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using (var f = new Font(Fonts.Display, 21f, GraphicsUnit.Pixel))
                using (var b = new SolidBrush(fg))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(pct.ToString(), f, b, new RectangleF(-2, -3, N + 4, N - 2), sf);
                using (var track = new SolidBrush(Color.FromArgb(70, fg))) g.FillRectangle(track, 2, N - 5, N - 4, 3);
                using (var fill = new SolidBrush(fg)) g.FillRectangle(fill, 2, N - 5, (N - 4) * s.Load / 100f, 3);
                IntPtr h = bmp.GetHicon();
                var old = tray.Icon;
                tray.Icon = Icon.FromHandle(h);
                if (lastIcon != IntPtr.Zero) Native.DestroyIcon(lastIcon);
                if (old != null) old.Dispose();
                lastIcon = h;
            }
        }
    }
}
