// Renders the real flyout with made-up data for the README. Built only by docs\render-screenshots.ps1.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Reflection;
using System.Windows.Forms;

namespace MemWatch
{
    static class Demo
    {
        const long MB = 1L << 20;

        static Agent A(string label, string kind, string host, int mb, int procs, double growth, bool leak)
        {
            return new Agent { Pid = label.GetHashCode(), Label = label, Kind = kind, Host = host, Bytes = mb * MB, Processes = procs, Growth = growth, Leak = leak, AgeMin = 30 };
        }
        static Group G(string name, string kind, int count, int mb) { return new Group { Name = name, Kind = kind, Count = count, Bytes = mb * MB }; }

        static Snap Sample(int availMB, bool leak)
        {
            const int total = 32 * 1024;
            var s = new Snap { Total = total * MB, Avail = availMB * MB, Load = 100 - availMB * 100 / total, WslRunning = true, WslBytes = 2300 * MB };
            s.Agents.Add(A("api/fix-auth", "codex", "Terminal", leak ? 2410 : 980, 9, leak ? 85 : 2, leak));
            s.Agents.Add(A("web/redesign", "claude", "VS Code", 860, 7, 1, false));
            s.Agents.Add(A("shop/checkout", "claude", "Terminal", 720, 6, 3, false));
            s.Agents.Add(A("infra/terraform", "claude", "Terminal", 610, 5, 0, false));
            s.Agents.Add(A("web/e2e-tests", "codex", "Terminal", 540, 4, 0, false));
            s.Groups.AddRange(new[] { G("Chrome", "chrome", 24, 3150), G("Node", "agent", 21, 2600), G("WSL \u00B7 Docker", "wsl", 1, 2300), G("Claude Code", "agent", 3, 1240), G("VS Code", "app", 14, 1180), G("Defender", "system", 1, 420) });
            s.Containers.Add(new Container { Id = "a1", Name = "postgres", MemMB = 612, MemPct = 7.5, Cpu = 1.2 });
            s.Containers.Add(new Container { Id = "b2", Name = "api-dev", MemMB = 438, MemPct = 5.3, Cpu = 3.8 });
            s.Containers.Add(new Container { Id = "c3", Name = "redis", MemMB = 41, MemPct = 0.5, Cpu = 0.2 });
            if (leak) s.Leaks.Add(new LeakInfo { Pid = 1, Name = "codex", Label = "api/fix-auth", Bytes = 2410 * MB, Growth = 85, Window = 8, Pids = new List<int> { 1 } });
            return s;
        }

        static void Save(string path, Snap snap, string tab, float scale)
        {
            var history = new List<float>();
            for (int i = 0; i < 450; i++) history.Add(snap.Load - 16 + 16f * i / 449 + (float)(2.2 * Math.Sin(i / 19.0) * Math.Sin(i / 7.0)) * (449 - i) / 449);
            using (var f = new Flyout(history))
            {
                f.CreateControl();
                f.Update(snap);
                f.SetScale(scale);
                typeof(Flyout).GetField("tab", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(f, tab);
                using (var raw = new Bitmap(f.Width, f.Height))
                using (var img = new Bitmap(f.Width, f.Height))
                using (var g = Graphics.FromImage(img))
                using (var p = new GraphicsPath())
                {
                    f.DrawToBitmap(raw, new Rectangle(0, 0, f.Width, f.Height));
                    float d = 20 * scale, w = f.Width - 1, h = f.Height - 1;
                    p.AddArc(0, 0, d, d, 180, 90); p.AddArc(w - d, 0, d, d, 270, 90); p.AddArc(w - d, h - d, d, d, 0, 90); p.AddArc(0, h - d, d, d, 90, 90); p.CloseFigure();
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var b = new TextureBrush(raw)) g.FillPath(b, p);
                    img.Save(path);
                }
            }
        }

        // The real tray icon, drawn by Program.UpdateGlyph.
        static Bitmap Glyph(int pct, Level level)
        {
            const BindingFlags f = BindingFlags.NonPublic | BindingFlags.Static;
            var field = typeof(Program).GetField("tray", f);
            if (field.GetValue(null) == null) field.SetValue(null, new NotifyIcon());
            typeof(Program).GetMethod("UpdateGlyph", f).Invoke(null, new object[] { new Snap { Load = pct }, level });
            return ((NotifyIcon)field.GetValue(null)).Icon.ToBitmap();
        }

        // Three taskbar corners. The icon is real; the taskbar around it is drawn.
        static void SaveTray(string path)
        {
            var states = new[] { Tuple.Create(64, Level.Healthy), Tuple.Create(85, Level.Tight), Tuple.Create(94, Level.Critical) };
            const int PW = 460, Gap = 30, H = 96;
            using (var img = new Bitmap(PW * 3 + Gap * 2, H))
            using (var g = Graphics.FromImage(img))
            using (var bar = new SolidBrush(Color.FromArgb(32, 32, 32)))
            using (var hover = new SolidBrush(Color.FromArgb(58, 58, 58)))
            using (var white = new SolidBrush(Color.FromArgb(235, 235, 235)))
            using (var sys = new Font("Segoe MDL2 Assets", 28, GraphicsUnit.Pixel))
            using (var txt = new Font("Segoe UI", 23, GraphicsUnit.Pixel))
            using (var right = new StringFormat { Alignment = StringAlignment.Far })
            {
                g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.AntiAlias; g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                for (int i = 0; i < 3; i++)
                {
                    int x = i * (PW + Gap);
                    using (var p = Rounded(x, 0, PW - 1, H - 1, 18)) g.FillPath(bar, p);
                    g.DrawString("\uE70E", sys, white, x + 24, 34);
                    using (var p = Rounded(x + 76, 14, 68, 68, 12)) g.FillPath(hover, p);
                    using (var icon = Glyph(states[i].Item1, states[i].Item2)) g.DrawImage(icon, x + 86, 24, 48, 48);
                    g.DrawString("\uE701", sys, white, x + 164, 34);
                    g.DrawString("\uE767", sys, white, x + 216, 34);
                    g.DrawString("10:24 AM", txt, white, x + PW - 24, 16, right);
                    g.DrawString("1/15/2027", txt, white, x + PW - 24, 48, right);
                }
                img.Save(path);
            }
        }

        static GraphicsPath Rounded(float x, float y, float w, float h, float d)
        {
            var p = new GraphicsPath();
            p.AddArc(x, y, d, d, 180, 90); p.AddArc(x + w - d, y, d, d, 270, 90); p.AddArc(x + w - d, y + h - d, d, d, 0, 90); p.AddArc(x, y + h - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }

        [STAThread]
        static void Main(string[] args)
        {
            Native.SetProcessDpiAwarenessContext((IntPtr)(-4));   // otherwise Windows clips the 2x render to the scaled screen
            Save(args[0] + "\\agents.png", Sample(5200, true), "agents", 2f);
            Save(args[0] + "\\apps.png", Sample(11800, false), "apps", 2f);
            Save(args[0] + "\\docker.png", Sample(11800, false), "docker", 2f);
            SaveTray(args[0] + "\\tray.png");
        }
    }
}
