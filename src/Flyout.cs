// Flyout UI: hero, trend, stats, one recommendation, tabbed lists (Agents / Apps / Docker), footer.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MemWatch
{
    class Theme
    {
        public Color Bg, Surface, Border, Text, Muted, Accent, OnAccent, Ok, Warn, Crit;
        public bool Light;
        public static Theme Current()
        {
            bool light = false;
            try { light = Convert.ToInt32(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0)) == 1; } catch { }
            if (light) return new Theme
            {
                Light = true, Bg = Hex("F9F9F9"), Surface = Hex("EDEDED"), Border = Hex("E0E0E0"), Text = Hex("1A1A1A"), Muted = Hex("6B6B6B"),
                Accent = Hex("005FB8"), OnAccent = Color.White, Ok = Hex("0F7B0F"), Warn = Hex("9D5D00"), Crit = Hex("C42B1C")
            };
            return new Theme
            {
                Bg = Hex("1E1E1E"), Surface = Hex("2A2A2A"), Border = Hex("333333"), Text = Hex("F3F3F3"), Muted = Hex("9D9D9D"),
                Accent = Hex("60CDFF"), OnAccent = Hex("0A0A0A"), Ok = Hex("6CCB5F"), Warn = Hex("FCB900"), Crit = Hex("FF6A5F")
            };
        }
        public Color For(Level l) { return l == Level.Critical ? Crit : l == Level.Tight ? Warn : Ok; }
        static Color Hex(string h) { return ColorTranslator.FromHtml("#" + h); }
    }

    static class Fonts
    {
        static readonly HashSet<string> Installed = new HashSet<string>(new InstalledFontCollection().Families.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
        static string Pick(params string[] c) { foreach (var f in c) if (Installed.Contains(f)) return f; return "Segoe UI"; }
        public static readonly string Display = Pick("Segoe UI Variable Display Semib", "Segoe UI Semibold");
        public static readonly string Text = Pick("Segoe UI Variable Text", "Segoe UI");
        public static readonly string TextSemi = Pick("Segoe UI Variable Text Semibold", "Segoe UI Semibold");
    }

    class Row
    {
        public string Name, Meta, Value, ActionLabel, ActionKey;
        public Color? MetaColor; public double Bar; public bool Quiet, Confirm = true, TwoLine;
        public Action Action;
    }

    class Flyout : Form
    {
        public const int W = 372;
        const int Pad = 20, Rows = 6;
        readonly List<float> history;
        Snap snap; Level level; Rec rec; Theme t = Theme.Current();
        float s = 1f;
        readonly List<KeyValuePair<Rectangle, Action>> hits = new List<KeyValuePair<Rectangle, Action>>();
        Point mouse = new Point(-1, -1);
        string pendingKey; DateTime pendingAt;
        string tab = null;                         // agents | apps | docker  (null = auto)
        readonly Timer fade = new Timer { Interval = 12 };
        public DateTime HiddenAt = DateTime.MinValue;

        public Flyout(List<float> history)
        {
            this.history = history;
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true; KeyPreview = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            fade.Tick += (o, e) => { Opacity = Math.Min(1, Opacity + 0.18); if (Opacity >= 1) fade.Stop(); };
            Deactivate += (o, e) => HideFlyout();
            KeyDown += OnKey;
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= 0x80; cp.ClassStyle |= 0x20000; return cp; }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int round = 2; Native.DwmSetWindowAttribute(Handle, 33, ref round, 4);
        }

        void OnKey(object o, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) HideFlyout();
            else if (e.KeyCode == Keys.D1 || e.KeyCode == Keys.A && !e.Control) SetTab("agents");
            else if (e.KeyCode == Keys.D2 || e.KeyCode == Keys.P) SetTab("apps");
            else if ((e.KeyCode == Keys.D3 || e.KeyCode == Keys.D) && DockerVisible) SetTab("docker");
            else if (e.KeyCode == Keys.Enter && rec != null) { Confirmed(rec.Key, rec.Run)(); Program.RefreshSoon(); }
        }
        void SetTab(string k) { tab = k; Invalidate(); }

        public void ShowAt(Snap sn)
        {
            t = Theme.Current();
            Update(sn);
            var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            if (!IsHandleCreated) CreateHandle();
            s = Native.GetDpiForWindow(Handle) / 96f;
            int border = ColorTranslator.ToWin32(t.Border); Native.DwmSetWindowAttribute(Handle, 34, ref border, 4);
            int w = (int)(W * s), h = (int)(MeasureHeight() * s);
            Bounds = new Rectangle(wa.Right - w - (int)(12 * s), wa.Bottom - h - (int)(12 * s), w, h);
            Opacity = 0; Show(); Activate(); Native.SetForegroundWindow(Handle); fade.Start();
        }

        public void HideFlyout()
        {
            if (!Visible) return;
            Hide(); HiddenAt = DateTime.Now; pendingKey = null; tab = null;
            GC.Collect(); Native.Trim();
        }

        public void Update(Snap sn)
        {
            snap = sn; level = Sampler.Eval(sn); rec = Sampler.Recommend(sn, level);
            if (pendingKey != null && (DateTime.Now - pendingAt).TotalSeconds > 4) pendingKey = null;
            Invalidate();
        }

        public void SetScale(float scale) { s = scale; Size = new Size((int)(W * s), (int)(MeasureHeight() * s)); }
        int MeasureHeight() { return 18 + 26 + 54 + 60 + 50 + 1 + 12 + 64 + 16 + 30 + Rows * 40 + 8 + 1 + 40; }

        bool DockerVisible { get { return snap != null && (snap.WslRunning || snap.Containers.Count > 0); } }
        string ActiveTab { get { if (tab == "docker" && !DockerVisible) return "apps"; return tab ?? (snap != null && snap.Agents.Count > 0 ? "agents" : "apps"); } }

        // ---------------- helpers
        int S(float v) { return (int)Math.Round(v * s); }
        Font F(string fam, float px) { return new Font(fam, px * s, GraphicsUnit.Pixel); }
        static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90); p.CloseFigure(); return p;
        }
        void Txt(Graphics g, string txt, Font f, Color c, int x, int y, int w = 10000, bool right = false)
        {
            var flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | (right ? TextFormatFlags.Right : 0);
            TextRenderer.DrawText(g, txt, f, new Rectangle(x, y, w, f.Height + S(4)), c, flags);
        }
        int TextW(Graphics g, string txt, Font f) { return TextRenderer.MeasureText(g, txt, f, new Size(10000, 100), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width; }
        static Color A(Color c, int a) { return Color.FromArgb(a, c); }
        bool Hover(Rectangle r) { return r.Contains(mouse); }
        void Hit(Rectangle r, Action a) { hits.Add(new KeyValuePair<Rectangle, Action>(r, a)); }

        // Two-step confirm for destructive actions: first click arms (turns red), second click within 4 s runs.
        Action Confirmed(string key, Action run)
        {
            return () =>
            {
                if (pendingKey == key) { pendingKey = null; run(); }
                else { pendingKey = key; pendingAt = DateTime.Now; }
                Invalidate();
            };
        }

        void Button(Graphics g, Rectangle r, string label, string key, Action run, bool filled, bool confirm = true)
        {
            bool armed = confirm && pendingKey == key, hov = Hover(r);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Round(r, S(6)))
            {
                Color bg = armed ? t.Crit : filled ? t.Accent : (hov ? A(t.Text, 18) : Color.Transparent);
                if (filled && hov && !armed) bg = ControlPaint.Light(bg, 0.15f);
                if (bg.A > 0) using (var b = new SolidBrush(bg)) g.FillPath(b, path);
                if (!filled && !armed) using (var pen = new Pen(t.Border, Math.Max(1, s))) g.DrawPath(pen, path);
            }
            using (var f = F(Fonts.TextSemi, 12))
                TextRenderer.DrawText(g, armed ? "Confirm" : label, f, r, armed ? Color.White : filled ? t.OnAccent : t.Text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            Hit(r, confirm ? Confirmed(key, run) : () => { run(); HideFlyout(); });
        }

        // ---------------- paint
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; hits.Clear();
            g.Clear(t.Bg);
            if (snap == null) return;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            int w = ClientSize.Width, x0 = S(Pad), x1 = w - S(Pad), cw = x1 - x0;
            Color lc = t.For(level);
            int y = S(18);

            // Header
            using (var f = F(Fonts.Text, 12)) Txt(g, "Memory", f, t.Muted, x0, y + S(3));
            using (var f = F(Fonts.TextSemi, 12))
            {
                string st = level == Level.Healthy ? "Healthy" : level == Level.Tight ? "Tight" : "Critical";
                int pw = TextW(g, st, f) + S(30), ph = S(22);
                var pr = new Rectangle(x1 - pw, y, pw, ph);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = Round(pr, ph / 2f)) using (var b = new SolidBrush(A(lc, t.Light ? 28 : 38))) g.FillPath(b, path);
                using (var b = new SolidBrush(lc)) g.FillEllipse(b, pr.X + S(10), pr.Y + (ph - S(7)) / 2f, S(7), S(7));
                Txt(g, st, f, lc, pr.X + S(22), pr.Y + (ph - f.Height) / 2);
            }
            y += S(26);

            // Hero
            using (var big = F(Fonts.Display, 40))
            {
                string pct = snap.Load + "%";
                Txt(g, pct, big, t.Text, x0 - S(2), y);
                int bx = x0 + TextW(g, pct, big) + S(14);
                using (var f = F(Fonts.TextSemi, 15)) Txt(g, Fmt.GB(snap.Avail) + " free", f, t.Text, bx, y + S(10));
                string sub = Pressure.Paging == "heavy" ? "Swapping heavily to disk" : Pressure.Paging == "light" ? "Some paging to disk" : "of " + Fmt.GB(snap.Total) + " \u00B7 " + Fmt.GB(snap.Total - snap.Avail) + " in use";
                using (var f = F(Fonts.Text, 12)) Txt(g, sub, f, Pressure.Paging == "none" ? t.Muted : t.Warn, bx, y + S(31), x1 - bx);
            }
            y += S(54);

            // Trend
            DrawSpark(g, new Rectangle(x0, y, cw, S(36)), lc);
            int mins; lock (history) mins = Math.Max(1, (int)Math.Round(history.Count * 2 / 60.0));
            using (var f = F(Fonts.Text, 10)) { Txt(g, mins + " min ago", f, t.Muted, x0, y + S(38)); Txt(g, "now", f, t.Muted, x1 - S(60), y + S(38), S(60), true); }
            y += S(60);

            // Stats: agents, room, paging
            int room = Sampler.Room(snap);
            long held = snap.ReservedMB;
            Stat(g, x0, y, "Agents \u00B7 " + snap.Agents.Count, snap.Agents.Count == 0 ? "None" : Fmt.GB(snap.AgentBytes), t.Text);
            Stat(g, x0 + cw / 3, y, held > 0 ? "Room \u00B7 " + Fmt.MBs(held) + " held" : "Room", room <= 0 ? "No new agents" : "~" + room + (room == 1 ? " agent" : " agents"), room <= 0 ? t.Warn : t.Text);
            Stat(g, x0 + 2 * cw / 3, y, "Paging", Pressure.Paging == "none" ? "None" : Pressure.Paging == "light" ? "Light" : "Heavy", Pressure.Paging == "heavy" ? t.Crit : Pressure.Paging == "light" ? t.Warn : t.Text);
            y += S(50);

            using (var pen = new Pen(t.Border, Math.Max(1, s))) g.DrawLine(pen, x0, y, x1, y);
            y += S(12);

            // Recommendation (fixed height so nothing jumps)
            var card = new Rectangle(x0, y, cw, S(64));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (rec != null)
            {
                Color tone = rec.Key.StartsWith("leak") || rec.Key.StartsWith("runaway") ? t.Crit : lc;
                using (var path = Round(card, S(8))) using (var b = new SolidBrush(A(tone, t.Light ? 22 : 30))) g.FillPath(b, path);
                int bw; using (var bf = F(Fonts.TextSemi, 12)) bw = Math.Max(S(72), TextW(g, rec.Button, bf) + S(32));
                var br = new Rectangle(card.Right - S(14) - bw, card.Y + (card.Height - S(30)) / 2, bw, S(30));
                int tx = card.X + S(14), tw = br.X - tx - S(10);
                using (var f = F(Fonts.TextSemi, 13)) Txt(g, rec.Title, f, t.Text, tx, card.Y + S(13), tw);
                using (var f = F(Fonts.Text, 12)) Txt(g, rec.Sub, f, t.Muted, tx, card.Y + S(34), tw);
                Button(g, br, rec.Button, rec.Key, rec.Run, true, rec.Action != "review_tabs");
            }
            else
            {
                using (var path = Round(card, S(8))) using (var b = new SolidBrush(t.Surface)) g.FillPath(b, path);
                using (var b = new SolidBrush(t.Ok)) g.FillEllipse(b, card.X + S(16), card.Y + S(19), S(8), S(8));
                using (var f = F(Fonts.TextSemi, 13)) Txt(g, "All clear", f, t.Text, card.X + S(32), card.Y + S(13));
                using (var f = F(Fonts.Text, 12)) Txt(g, Fmt.MBs(Sampler.BudgetMB(snap)) + " free for new work \u00B7 no leaks detected", f, t.Muted, card.X + S(32), card.Y + S(34), card.Width - S(44));
            }
            y += S(64 + 16);

            // Tabs
            var tabs = new List<KeyValuePair<string, string>> {
                new KeyValuePair<string, string>("agents", "Agents"), new KeyValuePair<string, string>("apps", "Apps") };
            if (DockerVisible) tabs.Add(new KeyValuePair<string, string>("docker", "Docker"));
            int tx0 = x0;
            using (var f = F(Fonts.TextSemi, 13))
                foreach (var tb in tabs)
                {
                    string key = tb.Key; bool on = ActiveTab == key;
                    int tw = TextW(g, tb.Value, f);
                    var r = new Rectangle(tx0, y, tw, S(24));
                    Txt(g, tb.Value, f, on ? t.Text : Hover(r) ? A(t.Text, 220) : t.Muted, tx0, y);
                    if (on) using (var b = new SolidBrush(t.Accent)) g.FillRectangle(b, tx0, y + S(22), tw, Math.Max(2, S(2)));
                    Hit(new Rectangle(r.X - S(6), r.Y - S(4), r.Width + S(12), r.Height + S(6)), () => SetTab(key));
                    tx0 += tw + S(22);
                }
            using (var pen = new Pen(t.Border, Math.Max(1, s))) g.DrawLine(pen, x0, y + S(24), x1, y + S(24));
            y += S(30);

            // List
            var rows = RowsFor(ActiveTab);
            if (rows.Count == 0)
            {
                string empty = ActiveTab == "agents" ? "No agents running" : ActiveTab == "docker" ? (snap.WslRunning ? "No running containers" : "Docker is off") : "Nothing to show";
                using (var f = F(Fonts.Text, 13)) Txt(g, empty, f, t.Muted, x0, y + S(14));
            }
            for (int i = 0; i < Rows && i < rows.Count; i++) { DrawRow(g, rows[i], x0, x1, y); y += S(40); }
            y = S(MeasureHeight() - 49);

            using (var pen = new Pen(t.Border, Math.Max(1, s))) g.DrawLine(pen, x0, y, x1, y);
            y += S(13);

            // Footer
            using (var f = F(Fonts.Text, 12))
            {
                int fx = x0;
                fx = Link(g, f, "Task Manager", fx, y, () => { try { Process.Start("taskmgr.exe"); } catch { } HideFlyout(); });
                string digest = LatestDigest();
                if (digest != null) fx = Link(g, f, "Digest", fx + S(18), y, () => { try { Process.Start(new ProcessStartInfo(digest) { UseShellExecute = true }); } catch { } HideFlyout(); });
                fx = Link(g, f, "Logs", fx + S(18), y, () => { try { Process.Start("explorer.exe", Program.Dir); } catch { } HideFlyout(); });
                Txt(g, "Win+Alt+M", f, A(t.Muted, 150), x1 - S(100), y, S(100), true);
            }
        }

        static string LatestDigest()
        {
            try
            {
                var d = Path.Combine(Program.Dir, "digests");
                return Directory.Exists(d) ? Directory.GetFiles(d, "*.md").OrderByDescending(f => f).FirstOrDefault() : null;
            }
            catch { return null; }
        }

        List<Row> RowsFor(string which)
        {
            var list = new List<Row>();
            if (which == "agents")
            {
                long max = Math.Max(1, snap.Agents.Select(a => a.Bytes).DefaultIfEmpty(1).Max());
                foreach (var a in snap.Agents)
                {
                    var pids = a.Pids.ToArray();
                    bool growing = a.Leak || a.Growth >= 20;
                    list.Add(new Row
                    {
                        Name = a.Label,
                        Meta = growing ? "\u2191 " + a.Growth.ToString("0") + " MB/min" : a.Kind + " \u00B7 " + a.Host + (a.Processes > 1 ? " \u00B7 " + a.Processes + " proc" : ""),
                        MetaColor = a.Leak ? t.Crit : growing ? (Color?)t.Warn : null,
                        Value = Fmt.GB(a.Bytes), Bar = a.Bytes / (double)max, TwoLine = true,
                        ActionLabel = "End", ActionKey = "agent:" + a.Pid, Action = () => Sampler.Kill(pids)
                    });
                }
            }
            else if (which == "docker")
            {
                double max = Math.Max(1, snap.Containers.Select(c => c.MemMB).DefaultIfEmpty(1).Max());
                if (snap.WslRunning)
                    list.Add(new Row { Name = "WSL VM (total)", Meta = "includes Linux page cache", Value = Fmt.GB(snap.WslBytes), Bar = 1, Quiet = true, TwoLine = true,
                        ActionLabel = "Shut down", ActionKey = "wsl", Action = Sampler.ShutdownWsl });
                foreach (var c in snap.Containers)
                {
                    string id = c.Id;
                    list.Add(new Row { Name = c.Name, Meta = "cpu " + c.Cpu.ToString("0.#") + "% \u00B7 " + c.MemPct.ToString("0.#") + "% of VM", Value = Fmt.MBs(c.MemMB), Bar = c.MemMB / max, TwoLine = true,
                        ActionLabel = "Stop", ActionKey = "ctr:" + id, Action = () => Docker.Stop(id) });
                }
            }
            else
            {
                long max = Math.Max(1, snap.Groups.Count > 0 ? snap.Groups[0].Bytes : 1);
                foreach (var gr in snap.Groups.Take(Rows))
                {
                    var r = new Row { Name = gr.Name, Meta = gr.Count > 1 ? "\u00D7" + gr.Count : null, Value = Fmt.GB(gr.Bytes), Bar = gr.Bytes / (double)max, Quiet = gr.Kind == "system" || gr.Kind == "agent" };
                    var pids = gr.Pids.ToArray();
                    if (gr.Kind == "wsl") { r.ActionLabel = "Shut down"; r.ActionKey = "wsl"; r.Action = Sampler.ShutdownWsl; }
                    else if (gr.Kind == "chrome") { r.ActionLabel = "Tabs"; r.ActionKey = "chrome"; r.Action = Sampler.ChromeDiscards; r.Confirm = false; }
                    else if (gr.Kind == "app") { r.ActionLabel = "Quit"; r.ActionKey = "quit:" + gr.Name; r.Action = () => Sampler.Kill(pids); }
                    list.Add(r);
                }
            }
            return list;
        }

        void DrawRow(Graphics g, Row r, int x0, int x1, int y)
        {
            int cw = x1 - x0;
            var row = new Rectangle(x0 - S(8), y, cw + S(16), S(40));
            bool hov = Hover(row);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (hov) using (var path = Round(row, S(6))) using (var b = new SolidBrush(t.Surface)) g.FillPath(b, path);

            using (var fv = F(Fonts.TextSemi, 13)) Txt(g, r.Value, fv, t.Text, x1 - S(80), y + S(10), S(80), true);
            int nameMax = cw - S(90);
            if (hov && r.Action != null)
            {
                using (var f = F(Fonts.TextSemi, 12))
                {
                    int bw = TextW(g, pendingKey == r.ActionKey ? "Confirm" : r.ActionLabel, f) + S(20);
                    var br = new Rectangle(x1 - S(88) - bw, y + S(8), bw, S(24));
                    Button(g, br, r.ActionLabel, r.ActionKey, r.Action, false, r.Confirm);
                    nameMax = br.X - x0 - S(8);
                }
            }
            if (r.TwoLine)
            {
                using (var fn = F(Fonts.Text, 13)) Txt(g, r.Name, fn, t.Text, x0, y + S(3), nameMax);
                using (var fm = F(Fonts.Text, 11)) Txt(g, r.Meta ?? "", fm, r.MetaColor ?? t.Muted, x0, y + S(20), nameMax);
            }
            else
            using (var fn = F(Fonts.Text, 13))
            {
                Txt(g, r.Name, fn, t.Text, x0, y + S(10), nameMax);
                int nw = Math.Min(nameMax, TextW(g, r.Name, fn));
                if (!string.IsNullOrEmpty(r.Meta) && nw + S(50) < nameMax)
                    using (var fm = F(Fonts.Text, 12)) Txt(g, r.Meta, fm, r.MetaColor ?? t.Muted, x0 + nw + S(8), y + S(11), nameMax - nw - S(8));
            }
            int barY = y + S(r.TwoLine ? 37 : 33), barW = (int)(cw * Math.Max(0, Math.Min(1, r.Bar)));
            using (var b = new SolidBrush(A(t.Text, t.Light ? 18 : 22))) g.FillRectangle(b, x0, barY, cw, Math.Max(1, S(2)));
            Color bc = r.MetaColor ?? (r.Quiet ? t.Muted : t.Accent);
            using (var b = new SolidBrush(A(bc, 200))) g.FillRectangle(b, x0, barY, Math.Max(S(2), barW), Math.Max(1, S(2)));
        }

        int Link(Graphics g, Font f, string label, int x, int y, Action a)
        {
            int w = TextW(g, label, f); var r = new Rectangle(x, y - S(2), w, f.Height + S(4));
            Txt(g, label, f, Hover(r) ? t.Text : t.Muted, x, y);
            Hit(r, a); return x + w;
        }

        void Stat(Graphics g, int x, int y, string label, string value, Color vc)
        {
            using (var f = F(Fonts.Text, 11)) Txt(g, label, f, t.Muted, x, y, S(112));
            using (var f = F(Fonts.TextSemi, 15)) Txt(g, value, f, vc, x, y + S(17), S(112));
        }

        void DrawSpark(Graphics g, Rectangle r, Color c)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(A(t.Text, 18), Math.Max(1, s)) { DashStyle = DashStyle.Dot })
            {
                float tightY = r.Y + r.Height * (Sampler.HealthyFreePct / 100f);
                float criticalY = r.Y + r.Height * (Sampler.CriticalFreePct / 100f);
                g.DrawLine(pen, r.X, tightY, r.Right, tightY);
                g.DrawLine(pen, r.X, criticalY, r.Right, criticalY);
            }
            float[] h;
            lock (history) h = history.ToArray();
            if (h.Length < 2) return;
            int n = Math.Max(h.Length, 30);
            var pts = new List<PointF>();
            for (int i = 0; i < h.Length; i++)
                pts.Add(new PointF(r.Right - (h.Length - 1 - i) * (r.Width / (float)(n - 1)), r.Bottom - r.Height * (h[i] / 100f)));
            using (var fill = new GraphicsPath())
            {
                fill.AddLines(pts.ToArray());
                fill.AddLine(pts[pts.Count - 1], new PointF(pts[pts.Count - 1].X, r.Bottom));
                fill.AddLine(new PointF(pts[pts.Count - 1].X, r.Bottom), new PointF(pts[0].X, r.Bottom));
                fill.CloseFigure();
                using (var b = new LinearGradientBrush(r, A(c, 70), A(c, 0), LinearGradientMode.Vertical)) g.FillPath(b, fill);
            }
            using (var pen = new Pen(c, 1.6f * s) { LineJoin = LineJoin.Round }) g.DrawLines(pen, pts.ToArray());
            var last = pts[pts.Count - 1];
            using (var b = new SolidBrush(c)) g.FillEllipse(b, last.X - S(3), last.Y - S(3), S(6), S(6));
        }

        protected override void OnMouseMove(MouseEventArgs e) { mouse = e.Location; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { mouse = new Point(-1, -1); Invalidate(); }
        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            foreach (var h in hits) if (h.Key.Contains(e.Location)) { h.Value(); Program.RefreshSoon(); return; }
        }
    }
}
