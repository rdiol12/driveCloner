// The log under the pages ("Show details"): a grip above it to drag it taller or shorter, Ctrl + mouse wheel for a
// bigger or smaller text, both remembered, and a window that always fits on the screen so the log is never cut off.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DriveCloner
{
    internal sealed partial class MainForm
    {
        private readonly LogGrip logGrip = new LogGrip();
        private const int LogDefaultH = 280, LogMinH = 72, PageMinH = 150;   // unscaled px
        private const float LogFontDefault = 10f;

        private void SetUpLogResize()
        {
            logGrip.CurrentHeight = delegate { return txtLog.Height; };
            logGrip.Resizing = delegate (int h) { SetLogHeight(h); };
            logGrip.Resized = delegate { SaveLayoutValue("LogHeight", (int)Math.Round(txtLog.Height / Ui.Factor())); };
            logGrip.Reset = delegate
            {
                SaveLayoutValue("LogHeight", 0);
                SetLogHeight(LogHeightToShow(tabs.Height + txtLog.Height));
            };
            new ToolTip().SetToolTip(logGrip, "Drag to make the log taller or shorter (double-click: back to normal)");

            int pts = LoadLayoutValue("LogFontPt");
            if (pts >= 7 && pts <= 20) txtLog.Font = new Font("Consolas", Ui.Pt(pts));
            txtLog.MouseWheel += delegate (object s, MouseEventArgs e)
            {
                if ((ModifierKeys & Keys.Control) == 0) return;
                float now = txtLog.Font.SizeInPoints / (Ui.Pt(1f));
                int next = (int)Math.Round(now) + (e.Delta > 0 ? 1 : -1);
                if (next < 7 || next > 20) return;
                txtLog.Font = new Font("Consolas", Ui.Pt(next));
                SaveLayoutValue("LogFontPt", next);
                txtLog.SelectionStart = txtLog.TextLength;
                txtLog.ScrollToCaret();
            };

            Load += delegate { FitWindowToScreen(); };
            Resize += delegate
            {
                // Shrinking the window takes the room from the log first: keep a few lines of it.
                if (detailsShown && WindowState != FormWindowState.Minimized && txtLog.Height < Theme.S(LogMinH)) SetLogHeight(Theme.S(LogMinH));
            };
        }

        // How tall the log comes back when it is shown: where the user dragged it last time, else about 40% of the
        // room (never less than the original 280 px) - always leaving the page at least PageMinH.
        private int LogHeightToShow(int room)
        {
            int saved = LoadLayoutValue("LogHeight");
            int h = saved > 0 ? Theme.S(saved) : Math.Max(Theme.S(LogDefaultH), (int)(room * 0.4));
            h = Math.Min(h, room - Theme.S(PageMinH));
            return Math.Max(h, Math.Min(Theme.S(LogMinH), room - Theme.S(60)));
        }

        // Moves the line between the page and the log: the page and the status row above it give or take the room.
        private void SetLogHeight(int h)
        {
            if (!detailsShown) return;
            int max = txtLog.Height + tabs.Height - Theme.S(PageMinH);
            int min = Theme.S(LogMinH);
            if (h > max) h = max;
            if (h < min) h = min;
            int d = h - txtLog.Height;
            if (d == 0 || tabs.Height - d < Theme.S(60)) return;
            SuspendLayout();
            tabs.Height -= d;
            progress.Height -= d;
            foreach (Control c in footer) c.Top -= d;
            txtLog.Top -= d;
            txtLog.Height += d;
            ResumeLayout(true);
            Update();   // repaint while dragging, not only when the mouse stops
        }

        // A window taller than the screen (a 1024 x 768 PC, the rescue USB's taskbar) loses the log off the bottom;
        // on a big screen the window opens taller, and the extra room goes to the log.
        private void FitWindowToScreen()
        {
            if (WindowState != FormWindowState.Normal) return;
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            int wantH = Math.Max(Height, Math.Min(wa.Height, (int)(wa.Height * 0.88)));
            int h = Math.Min(wantH, wa.Height), w = Math.Min(Width, wa.Width);
            if (MinimumSize.Height > h || MinimumSize.Width > w) MinimumSize = new Size(Math.Min(MinimumSize.Width, w), Math.Min(MinimumSize.Height, h));
            if (h == Height && w == Width && wa.Contains(Bounds)) return;
            SetBounds(wa.Left + (wa.Width - w) / 2, wa.Top + (wa.Height - h) / 2, w, h);
        }

        private static int LoadLayoutValue(string name)
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software\\DriveCloner"))
                {
                    object v = k == null ? null : k.GetValue(name);
                    if (v is int) return (int)v;
                }
            }
            catch (Exception) { }
            return 0;
        }

        private static void SaveLayoutValue(string name, int value)
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey("Software\\DriveCloner"))
                    k.SetValue(name, value, Microsoft.Win32.RegistryValueKind.DWord);
            }
            catch (Exception) { }
        }
    }

    // The thin bar above the log with a small handle in the middle: drag it up or down (like the splitters in
    // Windows' own tools); double-click puts the log back to its normal height.
    internal sealed class LogGrip : Control, IThemed
    {
        public Func<int> CurrentHeight;
        public Action<int> Resizing;
        public Action Resized, Reset;
        private bool hot, dragging;
        private int startY, startH;

        public LogGrip()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.SizeNS;
            TabStop = false;
        }

        public void ThemeChanged() { Invalidate(); }

        protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || CurrentHeight == null) return;
            dragging = true;
            startY = MousePosition.Y;   // screen coordinates: the grip itself moves while it is dragged
            startH = CurrentHeight();
            Capture = true;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging && Resizing != null) Resizing(startH + (startY - MousePosition.Y));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!dragging) return;
            dragging = false;
            Capture = false;
            Invalidate();
            if (Resized != null) Resized();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (dragging && !Capture) { dragging = false; Invalidate(); if (Resized != null) Resized(); }
        }

        protected override void OnDoubleClick(EventArgs e)
        {
            base.OnDoubleClick(e);
            if (Reset != null) Reset();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Theme.Cur.Win);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int w = Theme.S(hot || dragging ? 48 : 36), t = Math.Max(2, Theme.S(3));
            Rectangle r = new Rectangle((Width - w) / 2, (Height - t) / 2, w, t);
            Color c = dragging ? Theme.Cur.Accent : hot ? Theme.Cur.Sub : Theme.Cur.CtlBorder;
            using (GraphicsPath p = new GraphicsPath())
            {
                p.AddArc(r.Left, r.Top, t, t, 90, 180);
                p.AddArc(r.Right - t, r.Top, t, t, 270, 180);
                p.CloseFigure();
                using (SolidBrush b = new SolidBrush(c)) g.FillPath(b, p);
            }
        }
    }
}
