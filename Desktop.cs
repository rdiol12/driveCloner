using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace DriveCloner
{
    // "DriveCloner.exe /desktop": the rescue USB's desktop. Plain WinPE has no Explorer, so without this the PC boots
    // to a console and one app. This gives it a Windows 11-style desktop drawn by us: wallpaper, desktop icons, a
    // taskbar (Start, pinned programs, every open window, network and clock) and a Start menu with the ToolCatalog
    // categories, search and power options. startnet.cmd starts it; it never exits on its own (Restart / Shut down
    // end the session), and it opens DriveCloner itself once the desktop is up.
    internal static class RescueDesktop
    {
        public const string EnvFlag = "DRIVECLONER_DESKTOP";   // set for every program started from the desktop

        public static string AppExe { get { return Application.ExecutablePath; } }

        // The Start menu's list, filled once in the background when the desktop starts (it scans folders).
        public static volatile List<ToolEntry> Catalog;

        public static int Run(string[] args)
        {
            Environment.SetEnvironmentVariable(EnvFlag, "1");
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // The desktop must never stop on an error dialog: log it and carry on.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object s, System.Threading.ThreadExceptionEventArgs e)
            {
                try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "DriveCloner-desktop.log"), DateTime.Now.ToString("s") + " " + e.Exception + "\r\n"); }
                catch (Exception) { }
            };
            bool openApp = !Array.Exists(args, delegate(string a) { return a.Equals("/noapp", StringComparison.OrdinalIgnoreCase); });
            DesktopForm d = new DesktopForm(openApp);
            Application.Run(d);
            return 0;
        }

        // Starts a program the way the Start menu / desktop do. Never throws: a failure is shown as a message.
        public static Process Launch(string exe, string args)
        {
            try
            {
                ProcessStartInfo psi;
                if (exe.EndsWith(".msc", StringComparison.OrdinalIgnoreCase))
                    psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mmc.exe"), "\"" + exe + "\" " + (args ?? ""));
                else psi = new ProcessStartInfo(exe, Environment.ExpandEnvironmentVariables(args ?? ""));
                psi.UseShellExecute = false;
                string dir = Path.GetDirectoryName(exe);
                psi.WorkingDirectory = string.IsNullOrEmpty(dir) ? Environment.SystemDirectory : dir;
                return Process.Start(psi);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not start " + Path.GetFileName(exe) + ":\r\n" + ex.Message, "DriveCloner",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return null;
            }
        }

        public static void Launch(ToolEntry e)
        {
            if (e.IsFeature) Launch(AppExe, "\"/open:" + e.Target + "\"");
            else Launch(e.Exe, e.Args);
        }

        // Explorer++ (bundled on the USB by build-winpe.cmd, GPL v3) is the file manager: WinPE has no Explorer.
        public static string FileManager()
        {
            string own = Path.Combine(ToolCatalog.AppDir, @"ExplorerPP\Explorer++.exe");
            if (File.Exists(own)) return own;
            foreach (string root in ToolCatalog.ToolRoots())
            {
                foreach (string n in new string[] { "Explorer++.exe", @"ExplorerPP\Explorer++.exe", @"Explorer++\Explorer++.exe" })
                {
                    string p = Path.Combine(root, n);
                    if (File.Exists(p)) return p;
                }
            }
            return null;
        }

        public static string Sys(string file)
        {
            string p = Path.Combine(Environment.SystemDirectory, file);
            return File.Exists(p) ? p : null;
        }

        // Brings another program's window to the front. The taskbar never takes the focus itself, so Windows' foreground
        // lock would refuse a plain SetForegroundWindow: SwitchToThisWindow (what Alt+Tab uses) restores and activates.
        public static void Activate(IntPtr h)
        {
            if (DeskNative.IsIconic(h)) DeskNative.ShowWindow(h, 9 /*SW_RESTORE*/);
            try { DeskNative.SwitchToThisWindow(h, true); } catch (Exception) { }
            if (DeskNative.GetForegroundWindow() != h)
            {
                DeskNative.keybd_event(0x12 /*VK_MENU*/, 0, 0, UIntPtr.Zero);
                DeskNative.keybd_event(0x12, 0, 2 /*KEYEVENTF_KEYUP*/, UIntPtr.Zero);
                DeskNative.SetForegroundWindow(h);
            }
        }

        public static void Power(bool restart)
        {
            if (WinPeBuilder.IsWinPe()) Launch(Path.Combine(Environment.SystemDirectory, "wpeutil.exe"), restart ? "reboot" : "shutdown");
            else Application.Exit();   // on a normal Windows (testing) just close the desktop
        }

        // ---- icons of programs, cached -------------------------------------------------------------------------
        private static readonly Dictionary<string, Bitmap> iconCache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);

        public static Bitmap ExeIcon(string path, int size)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string key = path + "|" + size;
            Bitmap b;
            if (iconCache.TryGetValue(key, out b)) return b;
            b = null;
            try
            {
                IntPtr[] large = new IntPtr[1], small = new IntPtr[1];
                Icon ic = null;
                if (DeskNative.ExtractIconEx(path, 0, large, small, 1) > 0)
                {
                    IntPtr h = size <= 20 && small[0] != IntPtr.Zero ? small[0] : large[0];
                    if (h != IntPtr.Zero) ic = (Icon)Icon.FromHandle(h).Clone();
                    if (large[0] != IntPtr.Zero) DeskNative.DestroyIcon(large[0]);
                    if (small[0] != IntPtr.Zero) DeskNative.DestroyIcon(small[0]);
                }
                if (ic == null) ic = Icon.ExtractAssociatedIcon(path);
                if (ic != null)
                {
                    b = new Bitmap(size, size);
                    using (Graphics g = Graphics.FromImage(b))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        using (Bitmap src = ic.ToBitmap()) g.DrawImage(src, new Rectangle(0, 0, size, size));
                    }
                    ic.Dispose();
                }
            }
            catch (Exception) { b = null; }
            iconCache[key] = b;
            return b;
        }

        public static Bitmap WindowIcon(IntPtr hwnd, string exe, int size)
        {
            try
            {
                IntPtr h = DeskNative.SendMessageTimeout(hwnd, 0x7F /*WM_GETICON*/, (IntPtr)(size <= 20 ? 2 : 1), size <= 20 ? 0 : 1);
                if (h == IntPtr.Zero) h = DeskNative.SendMessageTimeout(hwnd, 0x7F, (IntPtr)1, 1);
                if (h == IntPtr.Zero) h = DeskNative.GetClassLongPtr(hwnd, size <= 20 ? -34 : -14);   // GCLP_HICONSM / GCLP_HICON
                if (h != IntPtr.Zero)
                {
                    Bitmap b = new Bitmap(size, size);
                    using (Graphics g = Graphics.FromImage(b))
                    using (Icon ic = Icon.FromHandle(h))
                    using (Bitmap src = ic.ToBitmap())
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawImage(src, new Rectangle(0, 0, size, size));
                    }
                    return b;
                }
            }
            catch (Exception) { }
            return null;
        }

        public static Font UiFont(float pt, bool semibold)
        {
            Font f = new Font("Segoe UI", Ui.Pt(pt));
            if (!semibold) return f;
            Font s = Theme.Semibold(f, Ui.Pt(pt));
            f.Dispose();
            return s;
        }

        public static void Text(Graphics g, string s, Font f, Color c, Rectangle r, TextFormatFlags extra)
        {
            TextRenderer.DrawText(g, s, f, r, c, TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | extra);
        }
    }

    // A thing on the desktop or the taskbar that can be started.
    internal sealed class DeskShortcut
    {
        public string Name, Exe, Args = "", Glyph;
        public Color GlyphColor = Color.White;
        public ToolEntry Entry;   // when it comes from the ToolCatalog
        public void Start()
        {
            if (Entry != null) RescueDesktop.Launch(Entry);
            else RescueDesktop.Launch(Exe, Args);
        }
        public void Paint(Graphics g, Rectangle box)
        {
            if (Glyph != null) { Icons.Draw(g, Glyph, box, GlyphColor, GlyphColor); return; }
            Bitmap b = RescueDesktop.ExeIcon(Exe, box.Width);
            if (b != null) g.DrawImage(b, box);
            else Icons.Draw(g, "apps", box, Color.White, Color.White);
        }
    }

    // ---- the desktop: wallpaper + icons, always at the bottom of the window stack ----------------------------------
    internal sealed class DesktopForm : Form
    {
        private readonly bool openApp;
        private readonly List<DeskShortcut> items = new List<DeskShortcut>();
        private readonly List<Rectangle> cells = new List<Rectangle>();
        private Bitmap wallpaper;
        private Font font;
        private int sel = -1, hover = -1;
        private TaskbarForm taskbar;

        public DesktopForm(bool openApp)
        {
            this.openApp = openApp;
            Text = "Desktop";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = Screen.PrimaryScreen.Bounds;
            DoubleBuffered = true;
            BackColor = Color.FromArgb(12, 28, 58);
            font = RescueDesktop.UiFont(9f, false);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) { }

            string app = RescueDesktop.AppExe;
            items.Add(new DeskShortcut { Name = "DriveCloner", Exe = app, Args = "" });
            string fm = RescueDesktop.FileManager();
            if (fm != null) items.Add(new DeskShortcut { Name = "This PC", Exe = fm, Args = "" });
            items.Add(new DeskShortcut { Name = "All tools", Exe = app, Args = "\"/open:page:All tools\"", Glyph = "apps", GlyphColor = Color.FromArgb(96, 205, 255) });
            string cmd = RescueDesktop.Sys("cmd.exe");
            if (cmd != null) items.Add(new DeskShortcut { Name = "Command Prompt", Exe = cmd, Args = "/k cd /d X:\\" });
            string ps = RescueDesktop.Sys(@"WindowsPowerShell\v1.0\powershell.exe");
            if (ps != null) items.Add(new DeskShortcut { Name = "PowerShell", Exe = ps, Args = "" });
            string np = RescueDesktop.Sys("notepad.exe");
            if (np != null) items.Add(new DeskShortcut { Name = "Notepad", Exe = np, Args = "" });
            string rg = RescueDesktop.Sys("regedit.exe") ?? (File.Exists(Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"X:\Windows", "regedit.exe")) ? Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"X:\Windows", "regedit.exe") : null);
            if (rg != null) items.Add(new DeskShortcut { Name = "Registry Editor", Exe = rg, Args = "" });
            string tm = RescueDesktop.Sys("taskmgr.exe");
            if (tm != null) items.Add(new DeskShortcut { Name = "Task Manager", Exe = tm, Args = "" });

            MouseDown += delegate(object s, MouseEventArgs e) { sel = Hit(e.Location); Invalidate(); };
            MouseDoubleClick += delegate(object s, MouseEventArgs e) { int i = Hit(e.Location); if (i >= 0) items[i].Start(); };
            MouseMove += delegate(object s, MouseEventArgs e) { int i = Hit(e.Location); if (i != hover) { hover = i; Invalidate(); } };
            MouseLeave += delegate { if (hover != -1) { hover = -1; Invalidate(); } };
            KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter && sel >= 0) items[sel].Start(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80;   // WS_EX_TOOLWINDOW: not in Alt+Tab
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x46 /*WM_WINDOWPOSCHANGING*/)
            {
                // Stay below every other window, like a real desktop.
                DeskNative.WINDOWPOS wp = (DeskNative.WINDOWPOS)Marshal.PtrToStructure(m.LParam, typeof(DeskNative.WINDOWPOS));
                wp.hwndInsertAfter = (IntPtr)1;   // HWND_BOTTOM
                wp.flags &= ~0x0004u;             // clear SWP_NOZORDER
                Marshal.StructureToPtr(wp, m.LParam, false);
            }
            base.WndProc(ref m);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            DeskNative.SetWindowPos(Handle, (IntPtr)1, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);   // bottom, no move/size/activate
            taskbar = new TaskbarForm(this);
            taskbar.Show();
            if (WinPeBuilder.IsWinPe())
            {
                // Maximized windows stop above the taskbar.
                Rectangle s = Screen.PrimaryScreen.Bounds;
                DeskNative.RECT r = new DeskNative.RECT { Left = s.Left, Top = s.Top, Right = s.Right, Bottom = s.Bottom - taskbar.Height };
                DeskNative.SystemParametersInfo(0x2F /*SPI_SETWORKAREA*/, 0, ref r, 2 /*SPIF_SENDCHANGE*/);
                // Minimized windows live on the taskbar only (without a shell Windows parks them as small title bars).
                DeskNative.MINIMIZEDMETRICS mm = new DeskNative.MINIMIZEDMETRICS();
                mm.cbSize = (uint)Marshal.SizeOf(typeof(DeskNative.MINIMIZEDMETRICS));
                DeskNative.SystemParametersInfo(0x2B /*SPI_GETMINIMIZEDMETRICS*/, mm.cbSize, ref mm, 0);
                mm.iArrange |= 0x0008;   // ARW_HIDE
                DeskNative.SystemParametersInfo(0x2C /*SPI_SETMINIMIZEDMETRICS*/, mm.cbSize, ref mm, 2);
                HideConsoles();
                Timer t = new Timer { Interval = 2500 };
                t.Tick += delegate { t.Stop(); t.Dispose(); HideConsoles(); };
                t.Start();
            }
            NetMonitor.Start(this);
            System.Threading.ThreadPool.QueueUserWorkItem(delegate { try { RescueDesktop.Catalog = ToolCatalog.All(null); } catch (Exception) { } });
            if (openApp)
            {
                // Open DriveCloner and give it the focus once its window is up (the desktop itself must not keep it).
                Process p = RescueDesktop.Launch(RescueDesktop.AppExe, "");
                if (p != null)
                {
                    int tries = 0;
                    Timer t = new Timer { Interval = 500 };
                    t.Tick += delegate
                    {
                        IntPtr h = IntPtr.Zero;
                        try { p.Refresh(); h = p.HasExited ? IntPtr.Zero : p.MainWindowHandle; } catch (Exception) { }
                        if (h != IntPtr.Zero || ++tries > 40) { t.Stop(); t.Dispose(); if (h != IntPtr.Zero) RescueDesktop.Activate(h); }
                    };
                    t.Start();
                }
            }
        }

        // startnet.cmd's console (it waits for this process) - hidden; "Command Prompt" on the desktop opens a fresh one.
        private static void HideConsoles()
        {
            DeskNative.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                StringBuilder cls = new StringBuilder(64);
                DeskNative.GetClassName(h, cls, cls.Capacity);
                if (cls.ToString() == "ConsoleWindowClass" && DeskNative.IsWindowVisible(h))
                {
                    StringBuilder t = new StringBuilder(256);
                    DeskNative.GetWindowText(h, t, t.Capacity);
                    if (t.ToString().IndexOf("startnet", StringComparison.OrdinalIgnoreCase) >= 0) DeskNative.ShowWindow(h, 0);
                }
                return true;
            }, IntPtr.Zero);
        }

        private int Hit(Point p)
        {
            for (int i = 0; i < cells.Count; i++) if (cells[i].Contains(p)) return i;
            return -1;
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            if (wallpaper == null || wallpaper.Size != ClientSize) { if (wallpaper != null) wallpaper.Dispose(); wallpaper = Wallpaper.Make(ClientSize); }
            g.DrawImageUnscaled(wallpaper, 0, 0);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            // icons in columns from the top left, like Windows
            cells.Clear();
            int cw = Theme.S(84), ch = Theme.S(90), ico = Theme.S(40), top = Theme.S(8), left = Theme.S(6);
            int usable = ClientSize.Height - Theme.S(56);
            int rows = Math.Max(1, (usable - top) / ch);
            for (int i = 0; i < items.Count; i++)
            {
                Rectangle cell = new Rectangle(left + (i / rows) * cw, top + (i % rows) * ch, cw - Theme.S(4), ch - Theme.S(4));
                cells.Add(cell);
                if (i == sel || i == hover)
                {
                    Color fill = i == sel ? Color.FromArgb(70, 160, 200, 255) : Color.FromArgb(40, 255, 255, 255);
                    Theme.FillRound(g, fill, cell, Theme.S(4));
                }
                Rectangle ib = new Rectangle(cell.X + (cell.Width - ico) / 2, cell.Y + Theme.S(6), ico, ico);
                items[i].Paint(g, ib);
                Rectangle tr = new Rectangle(cell.X + 2, ib.Bottom + Theme.S(4), cell.Width - 4, cell.Bottom - ib.Bottom - Theme.S(4));
                TextFormatFlags f = TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.WordBreak;
                Rectangle sh = tr; sh.Offset(1, 1);
                RescueDesktop.Text(g, items[i].Name, font, Color.FromArgb(160, 0, 0, 0), sh, f);
                RescueDesktop.Text(g, items[i].Name, font, Color.White, tr, f);
            }

            // corner label, like an edition watermark
            using (Font small = RescueDesktop.UiFont(8.5f, false))
            {
                string s = "DriveCloner Rescue USB" + (WinPeBuilder.IsWinPe() ? "  -  Windows PE" : "");
                Size sz = TextRenderer.MeasureText(s, small);
                RescueDesktop.Text(g, s, small, Color.FromArgb(150, 255, 255, 255),
                    new Rectangle(ClientSize.Width - sz.Width - Theme.S(16), ClientSize.Height - Theme.S(48) - sz.Height - Theme.S(10), sz.Width + 4, sz.Height),
                    TextFormatFlags.Left);
            }
        }
    }

    // Our own wallpaper (drawn, not an image file): deep blue with soft light ribbons.
    internal static class Wallpaper
    {
        public static Bitmap Make(Size size)
        {
            int w = Math.Max(1, size.Width), h = Math.Max(1, size.Height);
            Bitmap b = new Bitmap(w, h);
            using (Graphics g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (LinearGradientBrush bg = new LinearGradientBrush(new Rectangle(0, 0, w, h), Color.FromArgb(10, 22, 52), Color.FromArgb(18, 66, 128), 35f))
                    g.FillRectangle(bg, 0, 0, w, h);
                Glow(g, new RectangleF(w * 0.30f, h * 0.10f, w * 0.85f, h * 1.10f), Color.FromArgb(110, 40, 140, 240));
                Glow(g, new RectangleF(w * 0.55f, h * 0.35f, w * 0.55f, h * 0.75f), Color.FromArgb(90, 120, 210, 255));
                Glow(g, new RectangleF(-w * 0.20f, h * 0.55f, w * 0.60f, h * 0.70f), Color.FromArgb(70, 70, 60, 200));
                // two flowing ribbons
                Ribbon(g, w, h, 0.62f, 0.10f, Color.FromArgb(70, 140, 220, 255));
                Ribbon(g, w, h, 0.70f, 0.06f, Color.FromArgb(55, 200, 235, 255));
                Ribbon(g, w, h, 0.78f, 0.04f, Color.FromArgb(40, 255, 255, 255));
            }
            return b;
        }

        private static void Glow(Graphics g, RectangleF r, Color c)
        {
            using (GraphicsPath p = new GraphicsPath())
            {
                p.AddEllipse(r);
                using (PathGradientBrush br = new PathGradientBrush(p))
                {
                    br.CenterColor = c;
                    br.SurroundColors = new Color[] { Color.FromArgb(0, c) };
                    g.FillPath(br, p);
                }
            }
        }

        private static void Ribbon(Graphics g, int w, int h, float y, float thick, Color c)
        {
            using (GraphicsPath p = new GraphicsPath())
            {
                PointF[] top = { new PointF(-w * 0.1f, h * (y + 0.18f)), new PointF(w * 0.30f, h * (y - 0.12f)), new PointF(w * 0.62f, h * (y + 0.16f)), new PointF(w * 1.1f, h * (y - 0.30f)) };
                PointF[] bot = { new PointF(w * 1.1f, h * (y - 0.30f + thick)), new PointF(w * 0.62f, h * (y + 0.16f + thick * 1.6f)), new PointF(w * 0.30f, h * (y - 0.12f + thick)), new PointF(-w * 0.1f, h * (y + 0.18f + thick * 0.6f)) };
                p.AddBeziers(top);
                p.AddLine(top[3], bot[0]);
                p.AddBeziers(bot);
                p.CloseFigure();
                RectangleF bounds = p.GetBounds();
                using (LinearGradientBrush br = new LinearGradientBrush(bounds, Color.FromArgb(0, c), c, 0f))
                {
                    ColorBlend cb = new ColorBlend(3);
                    cb.Colors = new Color[] { Color.FromArgb(0, c), c, Color.FromArgb(c.A / 3, c) };
                    cb.Positions = new float[] { 0f, 0.55f, 1f };
                    br.InterpolationColors = cb;
                    g.FillPath(br, p);
                }
            }
        }
    }

    // ---- the taskbar ----------------------------------------------------------------------------------------------
    internal sealed class TaskbarForm : Form
    {
        private sealed class Btn
        {
            public Rectangle R;
            public DeskShortcut Pin;        // pinned program (may also have windows)
            public List<IntPtr> Wins = new List<IntPtr>();
            public string Exe;
            public bool Start, Net, Clock;
        }

        private readonly DesktopForm desktop;
        private readonly List<DeskShortcut> pins = new List<DeskShortcut>();
        private List<Btn> btns = new List<Btn>();
        private readonly Timer tick = new Timer { Interval = 500 };
        private readonly Font clockFont;
        private int hover = -1;
        private StartMenuForm start;
        private DateTime startClosedAt;
        private readonly int myPid = Process.GetCurrentProcess().Id;
        private IntPtr lastActive;
        private static readonly Color Bar = Color.FromArgb(28, 32, 40), BarLine = Color.FromArgb(58, 64, 74);

        public TaskbarForm(DesktopForm desktop)
        {
            this.desktop = desktop;
            Text = "Taskbar";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Rectangle s = Screen.PrimaryScreen.Bounds;
            int h = Theme.S(48);
            Bounds = new Rectangle(s.Left, s.Bottom - h, s.Width, h);
            DoubleBuffered = true;
            BackColor = Bar;
            clockFont = RescueDesktop.UiFont(8.5f, false);

            string app = RescueDesktop.AppExe;
            pins.Add(new DeskShortcut { Name = "DriveCloner", Exe = app });
            string fm = RescueDesktop.FileManager();
            if (fm != null) pins.Add(new DeskShortcut { Name = "Files", Exe = fm });
            string cmd = RescueDesktop.Sys("cmd.exe");
            if (cmd != null) pins.Add(new DeskShortcut { Name = "Command Prompt", Exe = cmd, Args = "/k cd /d X:\\" });
            string np = RescueDesktop.Sys("notepad.exe");
            if (np != null) pins.Add(new DeskShortcut { Name = "Notepad", Exe = np });

            tick.Tick += delegate { Rebuild(); };
            tick.Start();
            NetMonitor.Changed += delegate { Invalidate(); };
            MouseMove += delegate(object s2, MouseEventArgs e) { int i = Hit(e.Location); if (i != hover) { hover = i; Invalidate(); } };
            MouseLeave += delegate { hover = -1; Invalidate(); };
            MouseUp += OnClick;
            Rebuild();
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80 | 0x08000000; return cp; }   // TOOLWINDOW | NOACTIVATE
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        private int Hit(Point p) { for (int i = 0; i < btns.Count; i++) if (btns[i].R.Contains(p)) return i; return -1; }

        // Every top-level window a person would switch to, with the program it belongs to.
        private List<KeyValuePair<IntPtr, string>> Windows()
        {
            List<KeyValuePair<IntPtr, string>> l = new List<KeyValuePair<IntPtr, string>>();
            DeskNative.EnumWindows(delegate(IntPtr h, IntPtr p)
            {
                if (!DeskNative.IsWindowVisible(h) || DeskNative.GetWindow(h, 4 /*GW_OWNER*/) != IntPtr.Zero) return true;
                long ex = DeskNative.GetWindowLongPtr(h, -20).ToInt64();
                if ((ex & 0x80) != 0 && (ex & 0x40000) == 0) return true;   // tool window (unless WS_EX_APPWINDOW)
                if (DeskNative.GetWindowTextLength(h) == 0) return true;
                uint pid; DeskNative.GetWindowThreadProcessId(h, out pid);
                if (pid == myPid) return true;
                if (DeskNative.IsIconic(h)) ParkMinimized(h);
                l.Add(new KeyValuePair<IntPtr, string>(h, ProcessPath(pid)));
                return true;
            }, IntPtr.Zero);
            return l;
        }

        // Without Explorer, Windows draws a minimized window as a small title bar at the bottom left. Move that off screen:
        // the window lives on the taskbar only, as in Windows.
        private static void ParkMinimized(IntPtr h)
        {
            DeskNative.WINDOWPLACEMENT wp = new DeskNative.WINDOWPLACEMENT();
            wp.length = (uint)Marshal.SizeOf(typeof(DeskNative.WINDOWPLACEMENT));
            if (!DeskNative.GetWindowPlacement(h, ref wp) || wp.ptMinPosition.X <= -30000) return;
            wp.ptMinPosition = new Point(-32000, -32000);
            wp.flags |= 1;   // WPF_SETMINPOSITION
            DeskNative.SetWindowPlacement(h, ref wp);
        }

        private static string ProcessPath(uint pid)
        {
            IntPtr h = DeskNative.OpenProcess(0x1000 /*QUERY_LIMITED_INFORMATION*/, false, pid);
            if (h == IntPtr.Zero) return "";
            try
            {
                StringBuilder sb = new StringBuilder(1024);
                int n = sb.Capacity;
                return DeskNative.QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : "";
            }
            finally { DeskNative.CloseHandle(h); }
        }

        private void Rebuild()
        {
            IntPtr fg = DeskNative.GetForegroundWindow();
            if (fg != Handle && (start == null || fg != start.Handle)) lastActive = fg;
            List<Btn> l = new List<Btn>();
            l.Add(new Btn { Start = true });
            foreach (DeskShortcut s in pins) l.Add(new Btn { Pin = s, Exe = s.Exe });
            foreach (KeyValuePair<IntPtr, string> w in Windows())
            {
                Btn host = null;
                foreach (Btn b in l)
                    if (b.Exe != null && w.Value.Length > 0 && string.Equals(Path.GetFileName(b.Exe), Path.GetFileName(w.Value), StringComparison.OrdinalIgnoreCase))
                    { host = b; break; }
                if (host == null) { host = new Btn { Exe = w.Value }; l.Add(host); }
                host.Wins.Add(w.Key);
            }
            l.Add(new Btn { Net = true });
            l.Add(new Btn { Clock = true });

            // layout: Start + programs centered, network + clock at the right
            int bw = Theme.S(44), bh = Theme.S(40), y = (Height - bh) / 2;
            int programs = l.Count - 2;
            int x = (Width - programs * (bw + Theme.S(4))) / 2;
            for (int i = 0; i < programs; i++) { l[i].R = new Rectangle(x, y, bw, bh); x += bw + Theme.S(4); }
            int cw = Theme.S(84);
            l[l.Count - 1].R = new Rectangle(Width - cw - Theme.S(10), y, cw, bh);
            l[l.Count - 2].R = new Rectangle(l[l.Count - 1].R.X - Theme.S(42), y, Theme.S(38), bh);
            btns = l;
            Invalidate();
        }

        private void OnClick(object sender, MouseEventArgs e)
        {
            int i = Hit(e.Location);
            if (i < 0) return;
            Btn b = btns[i];
            if (b.Start) { ToggleStart(); return; }
            if (b.Net) { RescueDesktop.Launch(RescueDesktop.AppExe, "\"/open:page:Home\""); return; }
            if (b.Clock) return;
            if (e.Button == MouseButtons.Middle && b.Pin != null) { b.Pin.Start(); return; }
            if (b.Wins.Count == 0) { if (b.Pin != null) b.Pin.Start(); return; }
            // cycle through the program's windows; clicking the active one minimizes it
            IntPtr target = b.Wins[0];
            int at = b.Wins.IndexOf(lastActive);
            if (at >= 0)
            {
                if (b.Wins.Count == 1) { DeskNative.ShowWindow(lastActive, 6 /*SW_MINIMIZE*/); lastActive = IntPtr.Zero; Rebuild(); return; }
                target = b.Wins[(at + 1) % b.Wins.Count];
            }
            RescueDesktop.Activate(target);
            lastActive = target;
            Rebuild();
        }

        private void ToggleStart()
        {
            if (start != null && !start.IsDisposed && start.Visible) { start.CloseMenu(); return; }
            if ((DateTime.Now - startClosedAt).TotalMilliseconds < 250) return;   // the click that just closed it
            start = new StartMenuForm(this);
            start.FormClosed += delegate { startClosedAt = DateTime.Now; Invalidate(); };
            start.Show();
            start.Activate();
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using (SolidBrush br = new SolidBrush(Bar)) g.FillRectangle(br, ClientRectangle);
            using (Pen p = new Pen(BarLine)) g.DrawLine(p, 0, 0, Width, 0);
            for (int i = 0; i < btns.Count; i++)
            {
                Btn b = btns[i];
                bool open = b.Start && start != null && !start.IsDisposed && start.Visible;
                bool active = b.Wins.Contains(lastActive);
                if (i == hover || open || active)
                    Theme.FillRound(g, Color.FromArgb(i == hover ? 34 : 22, 255, 255, 255), b.R, Theme.S(4));
                int ico = Theme.S(24);
                Rectangle ib = new Rectangle(b.R.X + (b.R.Width - ico) / 2, b.R.Y + (b.R.Height - ico) / 2, ico, ico);
                if (b.Start) StartGlyph(g, ib);
                else if (b.Net)
                {
                    NetSnapshot ns = NetMonitor.Current;
                    NetAdapter a = ns.Primary;
                    Rectangle nb = Rectangle.Inflate(ib, -Theme.S(2), -Theme.S(2));
                    if (a != null) NetPaint.Icon(g, a.Icon, a.Badge, nb, Color.White, Bar);
                    else NetPaint.Icon(g, "ethernet", 'x', nb, Color.White, Bar);
                }
                else if (b.Clock)
                {
                    DateTime n = DateTime.Now;
                    string s = n.ToString("H:mm") + "\n" + n.ToString("d/M/yyyy");
                    RescueDesktop.Text(g, s, clockFont, Color.White, b.R, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                }
                else
                {
                    Bitmap bmp = null;
                    if (b.Pin != null) { b.Pin.Paint(g, ib); }
                    else
                    {
                        bmp = RescueDesktop.ExeIcon(b.Exe, ico);
                        if (bmp == null && b.Wins.Count > 0) bmp = RescueDesktop.WindowIcon(b.Wins[0], b.Exe, ico);
                        if (bmp != null) g.DrawImage(bmp, ib);
                        else Icons.Draw(g, "apps", ib, Color.White, Color.White);
                    }
                    if (b.Wins.Count > 0)
                    {
                        int lw = active ? Theme.S(16) : Theme.S(6);
                        Theme.FillRound(g, active ? Color.FromArgb(96, 205, 255) : Color.FromArgb(160, 170, 180),
                            new RectangleF(b.R.X + (b.R.Width - lw) / 2f, b.R.Bottom - Theme.S(3), lw, Theme.S(3)), Theme.S(1.5f));
                    }
                }
            }
        }

        // Our own Start mark: the DriveCloner logo glyph in the accent blue.
        private static void StartGlyph(Graphics g, Rectangle r)
        {
            Icons.Draw(g, "logo", r, Color.FromArgb(96, 205, 255), Color.FromArgb(96, 205, 255));
        }

        public Rectangle StartButton { get { return btns.Count > 0 ? btns[0].R : Rectangle.Empty; } }
    }

    // ---- the Start menu: search, categories on the left, tools on the right, power at the bottom --------------------
    internal sealed class StartMenuForm : Form
    {
        private readonly TextBox search = new TextBox();
        private readonly List<ToolEntry> all;
        private readonly List<string> cats = new List<string>();
        private string cat;
        private readonly List<KeyValuePair<Rectangle, string>> catRects = new List<KeyValuePair<Rectangle, string>>();
        private readonly List<KeyValuePair<Rectangle, ToolEntry>> toolRects = new List<KeyValuePair<Rectangle, ToolEntry>>();
        private Rectangle powerRect, restartRect, shutRect, listArea;
        private bool powerOpen;
        private int scroll;
        private Point mouse = new Point(-1, -1);
        private readonly Font title, body, small, bold;
        private static readonly Color Back = Color.FromArgb(36, 40, 48), Line = Color.FromArgb(64, 70, 80),
                                      Hover = Color.FromArgb(52, 58, 68), Sel = Color.FromArgb(60, 68, 82), Sub = Color.FromArgb(185, 192, 200),
                                      Accent = Color.FromArgb(96, 205, 255);

        public StartMenuForm(TaskbarForm bar)
        {
            Text = "Start";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            BackColor = Back;
            KeyPreview = true;
            title = RescueDesktop.UiFont(10.5f, true);
            body = RescueDesktop.UiFont(9.5f, false);
            small = RescueDesktop.UiFont(8f, false);
            bold = RescueDesktop.UiFont(9.5f, true);

            Rectangle scr = Screen.PrimaryScreen.Bounds;
            int w = Math.Min(Theme.S(720), scr.Width - Theme.S(24));
            int h = Math.Min(Theme.S(640), scr.Height - bar.Height - Theme.S(24));
            Bounds = new Rectangle(scr.Left + (scr.Width - w) / 2, bar.Top - h - Theme.S(12), w, h);

            all = RescueDesktop.Catalog ?? ToolCatalog.All(null);
            foreach (string c in ToolCatalog.Categories) if (all.Exists(delegate(ToolEntry t) { return t.Category == c; })) cats.Add(c);
            foreach (ToolEntry t in all) if (!cats.Contains(t.Category)) cats.Add(t.Category);
            cat = cats.Count > 0 ? cats[0] : "";

            search.BorderStyle = BorderStyle.None;
            search.BackColor = Color.FromArgb(24, 27, 33);
            search.ForeColor = Color.White;
            search.Font = body;
            search.SetBounds(Theme.S(48), Theme.S(28), w - Theme.S(80), Theme.S(24));
            search.TextChanged += delegate { scroll = 0; Invalidate(); };
            search.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { List<ToolEntry> v = VisibleTools(); if (v.Count > 0) Go(v[0]); e.Handled = e.SuppressKeyPress = true; }
            };
            Controls.Add(search);

            // Clicking anywhere else closes it. Closing raises Deactivate again, so only the first request counts.
            Deactivate += delegate { SafeClose(); };
            KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) SafeClose(); };
            MouseMove += delegate(object s, MouseEventArgs e) { mouse = e.Location; Invalidate(); };
            MouseLeave += delegate { mouse = new Point(-1, -1); Invalidate(); };
            MouseWheel += delegate(object s, MouseEventArgs e) { scroll = Math.Max(0, scroll - Math.Sign(e.Delta) * Theme.S(48)); Invalidate(); };
            MouseUp += OnClick;
            Shown += delegate { Theme.RoundCorners(this); search.Focus(); };
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80; cp.ClassStyle |= 0x20000 /*CS_DROPSHADOW*/; return cp; }
        }

        private List<ToolEntry> VisibleTools()
        {
            string q = search.Text.Trim();
            if (q.Length == 0) return all.FindAll(delegate(ToolEntry t) { return t.Category == cat; });
            return all.FindAll(delegate(ToolEntry t)
            {
                return t.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 || (t.Hint ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                       || t.Category.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
            });
        }

        public void CloseMenu() { SafeClose(); }
        private bool closing;
        private void SafeClose()
        {
            if (closing || IsDisposed) return;
            closing = true;
            BeginInvoke((MethodInvoker)delegate { if (!IsDisposed) Close(); });
        }

        private void Go(ToolEntry t) { SafeClose(); RescueDesktop.Launch(t); }

        private void OnClick(object sender, MouseEventArgs e)
        {
            if (powerOpen)
            {
                if (restartRect.Contains(e.Location)) { RescueDesktop.Power(true); return; }
                if (shutRect.Contains(e.Location)) { RescueDesktop.Power(false); return; }
                powerOpen = false; Invalidate(); return;
            }
            if (powerRect.Contains(e.Location)) { powerOpen = true; Invalidate(); return; }
            foreach (KeyValuePair<Rectangle, string> c in catRects)
                if (c.Key.Contains(e.Location)) { cat = c.Value; search.Text = ""; scroll = 0; Invalidate(); return; }
            foreach (KeyValuePair<Rectangle, ToolEntry> t in toolRects)
                if (t.Key.Contains(e.Location) && listArea.Contains(e.Location)) { Go(t.Value); return; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            int W = ClientSize.Width, H = ClientSize.Height, pad = Theme.S(24);
            using (Pen p = new Pen(Line)) g.DrawRectangle(p, 0, 0, W - 1, H - 1);

            // search box
            Rectangle sb = new Rectangle(pad, Theme.S(20), W - 2 * pad, Theme.S(38));
            Theme.FillRound(g, search.BackColor, sb, Theme.S(19));
            using (Pen p = new Pen(Accent)) g.DrawLine(p, sb.X + Theme.S(16), sb.Bottom - 1, sb.Right - Theme.S(16), sb.Bottom - 1);
            Icons.Draw(g, "search", new Rectangle(sb.X + Theme.S(14), sb.Y + Theme.S(11), Theme.S(16), Theme.S(16)), Sub, Sub);
            search.SetBounds(sb.X + Theme.S(40), sb.Y + Theme.S(10), sb.Width - Theme.S(56), Theme.S(20));
            if (search.Text.Length == 0 && !search.Focused)
                RescueDesktop.Text(g, "Search for tools", body, Sub, new Rectangle(sb.X + Theme.S(40), sb.Y, sb.Width, sb.Height), TextFormatFlags.VerticalCenter);

            int top = sb.Bottom + Theme.S(18), foot = Theme.S(64);
            int catW = Theme.S(210);

            // categories
            catRects.Clear();
            bool searching = search.Text.Trim().Length > 0;
            RescueDesktop.Text(g, "Categories", bold, Color.White, new Rectangle(pad, top, catW, Theme.S(22)), TextFormatFlags.Left);
            int y = top + Theme.S(30);
            foreach (string c in cats)
            {
                Rectangle r = new Rectangle(pad - Theme.S(6), y, catW, Theme.S(36));
                bool selc = !searching && c == cat;
                if (selc || r.Contains(mouse)) Theme.FillRound(g, selc ? Sel : Hover, r, Theme.S(4));
                if (selc) Theme.FillRound(g, Accent, new RectangleF(r.X, r.Y + Theme.S(10), Theme.S(3), Theme.S(16)), Theme.S(1.5f));
                Color cc = Icons.Ink(ToolCatalog.CategoryColor(c));
                cc = Color.FromArgb(255, (cc.R + 2 * 235) / 3, (cc.G + 2 * 235) / 3, (cc.B + 2 * 235) / 3);
                Icons.Draw(g, ToolCatalog.CategoryGlyph(c), new Rectangle(r.X + Theme.S(12), r.Y + Theme.S(8), Theme.S(20), Theme.S(20)), cc, cc);
                RescueDesktop.Text(g, c, body, Color.White, new Rectangle(r.X + Theme.S(42), r.Y, r.Width - Theme.S(46), r.Height), TextFormatFlags.VerticalCenter);
                catRects.Add(new KeyValuePair<Rectangle, string>(r, c));
                y += Theme.S(38);
            }

            // tools of the category (or search results)
            int lx = pad + catW + Theme.S(16), lw = W - lx - pad;
            List<ToolEntry> list = VisibleTools();
            RescueDesktop.Text(g, searching ? "Results" : cat, bold, Color.White, new Rectangle(lx, top, lw, Theme.S(22)), TextFormatFlags.Left);
            listArea = new Rectangle(lx - Theme.S(6), top + Theme.S(28), lw + Theme.S(6), H - foot - top - Theme.S(36));
            toolRects.Clear();
            Region old = g.Clip;
            g.SetClip(listArea);
            int rowH = Theme.S(52);
            int maxScroll = Math.Max(0, list.Count * rowH - listArea.Height);
            if (scroll > maxScroll) scroll = maxScroll;
            y = listArea.Y - scroll;
            foreach (ToolEntry t in list)
            {
                Rectangle r = new Rectangle(listArea.X, y, listArea.Width - Theme.S(4), rowH - Theme.S(4));
                if (r.Contains(mouse) && listArea.Contains(mouse)) Theme.FillRound(g, Hover, r, Theme.S(4));
                Rectangle ib = new Rectangle(r.X + Theme.S(10), r.Y + (r.Height - Theme.S(28)) / 2, Theme.S(28), Theme.S(28));
                if (t.IsFeature)
                {
                    Theme.FillRound(g, Color.FromArgb(48, 54, 64), ib, Theme.S(5));
                    Icons.Draw(g, t.Glyph, Rectangle.Inflate(ib, -Theme.S(5), -Theme.S(5)), Accent, Accent);
                }
                else
                {
                    Bitmap bmp = RescueDesktop.ExeIcon(t.Exe, Theme.S(28));
                    if (bmp != null) g.DrawImage(bmp, ib); else Icons.Draw(g, "apps", ib, Color.White, Color.White);
                }
                int tx = ib.Right + Theme.S(12);
                RescueDesktop.Text(g, t.Name, body, Color.White, new Rectangle(tx, r.Y + Theme.S(6), r.Right - tx, Theme.S(20)), TextFormatFlags.Left);
                string hint = searching ? t.Category + (string.IsNullOrEmpty(t.Hint) ? "" : "  -  " + t.Hint) : (t.Hint ?? "");
                RescueDesktop.Text(g, hint, small, Sub, new Rectangle(tx, r.Y + Theme.S(26), r.Right - tx, Theme.S(18)), TextFormatFlags.Left);
                toolRects.Add(new KeyValuePair<Rectangle, ToolEntry>(r, t));
                y += rowH;
            }
            if (list.Count == 0) RescueDesktop.Text(g, "Nothing found.", body, Sub, new Rectangle(listArea.X + Theme.S(10), listArea.Y, listArea.Width, Theme.S(24)), TextFormatFlags.Left);
            g.Clip = old;

            // footer: who/what this is, and power
            Rectangle fr = new Rectangle(0, H - foot, W, foot);
            using (SolidBrush br = new SolidBrush(Color.FromArgb(30, 33, 40))) g.FillRectangle(br, fr);
            using (Pen p = new Pen(Line)) g.DrawLine(p, 0, fr.Y, W, fr.Y);
            Rectangle av = new Rectangle(pad, fr.Y + (foot - Theme.S(32)) / 2, Theme.S(32), Theme.S(32));
            using (SolidBrush br = new SolidBrush(Color.FromArgb(52, 60, 72))) g.FillEllipse(br, av);
            Icons.Draw(g, "user", Rectangle.Inflate(av, -Theme.S(7), -Theme.S(7)), Color.White, Color.White);
            RescueDesktop.Text(g, WinPeBuilder.IsWinPe() ? "Rescue USB (Administrator)" : "DriveCloner desktop", body, Color.White,
                new Rectangle(av.Right + Theme.S(12), fr.Y, W / 2, foot), TextFormatFlags.VerticalCenter);
            powerRect = new Rectangle(W - pad - Theme.S(40), fr.Y + (foot - Theme.S(40)) / 2, Theme.S(40), Theme.S(40));
            if (powerRect.Contains(mouse) || powerOpen) Theme.FillRound(g, Hover, powerRect, Theme.S(4));
            PowerGlyph(g, Rectangle.Inflate(powerRect, -Theme.S(11), -Theme.S(11)));

            if (powerOpen)
            {
                Rectangle m = new Rectangle(powerRect.Right - Theme.S(180), powerRect.Y - Theme.S(96), Theme.S(180), Theme.S(88));
                Theme.Card(g, m, Theme.S(6), Color.FromArgb(44, 49, 58), Line);
                restartRect = new Rectangle(m.X + Theme.S(4), m.Y + Theme.S(4), m.Width - Theme.S(8), Theme.S(38));
                shutRect = new Rectangle(m.X + Theme.S(4), m.Y + Theme.S(46), m.Width - Theme.S(8), Theme.S(38));
                foreach (Rectangle r in new Rectangle[] { restartRect, shutRect })
                    if (r.Contains(mouse)) Theme.FillRound(g, Hover, r, Theme.S(4));
                RescueDesktop.Text(g, WinPeBuilder.IsWinPe() ? "Restart" : "Close desktop", body, Color.White, Rectangle.Inflate(restartRect, -Theme.S(12), 0), TextFormatFlags.VerticalCenter);
                RescueDesktop.Text(g, WinPeBuilder.IsWinPe() ? "Shut down" : "Close desktop", body, Color.White, Rectangle.Inflate(shutRect, -Theme.S(12), 0), TextFormatFlags.VerticalCenter);
            }
        }

        private static void PowerGlyph(Graphics g, Rectangle r)
        {
            using (Pen p = new Pen(Color.White, Math.Max(1.5f, r.Width / 9f)))
            {
                p.StartCap = p.EndCap = LineCap.Round;
                g.DrawArc(p, r, -60, 300);
                g.DrawLine(p, r.X + r.Width / 2f, r.Y - r.Height * 0.08f, r.X + r.Width / 2f, r.Y + r.Height * 0.42f);
            }
        }
    }

    internal static class DeskNative
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool SystemParametersInfo(uint action, uint param, ref RECT r, uint winIni);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll")] public static extern void SwitchToThisWindow(IntPtr h, bool altTab);
        [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        [DllImport("user32.dll")] public static extern bool SystemParametersInfo(uint action, uint param, ref MINIMIZEDMETRICS m, uint winIni);

        [StructLayout(LayoutKind.Sequential)]
        public struct WINDOWPLACEMENT { public uint length, flags, showCmd; public Point ptMinPosition, ptMaxPosition; public RECT rcNormalPosition; }
        [DllImport("user32.dll")] public static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT wp);
        [DllImport("user32.dll")] public static extern bool SetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT wp);

        [StructLayout(LayoutKind.Sequential)]
        public struct MINIMIZEDMETRICS { public uint cbSize; public int iWidth, iHorzGap, iVertGap, iArrange; }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern uint ExtractIconEx(string file, int index, IntPtr[] large, IntPtr[] small, uint n);
        [DllImport("kernel32.dll")] public static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder s, ref int size);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr64(IntPtr h, int i);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern IntPtr GetWindowLong32(IntPtr h, int i);
        public static IntPtr GetWindowLongPtr(IntPtr h, int i) { return IntPtr.Size == 8 ? GetWindowLongPtr64(h, i) : GetWindowLong32(h, i); }

        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] private static extern IntPtr GetClassLongPtr64(IntPtr h, int i);
        [DllImport("user32.dll", EntryPoint = "GetClassLongW")] private static extern IntPtr GetClassLong32(IntPtr h, int i);
        public static IntPtr GetClassLongPtr(IntPtr h, int i) { return IntPtr.Size == 8 ? GetClassLongPtr64(h, i) : GetClassLong32(h, i); }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
        public static IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, int l)
        {
            IntPtr r;
            return SendMessageTimeout(h, msg, w, (IntPtr)l, 2 /*SMTO_ABORTIFHUNG*/, 200, out r) == IntPtr.Zero ? IntPtr.Zero : r;
        }
    }
}
