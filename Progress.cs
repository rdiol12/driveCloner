using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace DriveCloner
{
    // Shown over the task pages while an operation runs: source -> target, a progress ring with the time left,
    // speed with a small graph, and the steps done so far. Purely a display - MainForm.OnTick feeds it.
    internal sealed class ProgressView : Control, IThemed
    {
        private readonly Timer spin = new Timer();
        private readonly List<string> steps = new List<string>();
        private readonly List<double> speeds = new List<double>();
        private string source = "", target = "", phase = "", eta = "", amount = "";
        private long done, total;
        private double speed, lastSpeed = -1;
        private bool showBytes, cancelling;
        private int angle;
        private Font bold, big, huge;

        public ProgressView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            spin.Interval = 40;
            spin.Tick += delegate { angle = (angle + 8) % 360; if (total <= 0 && Visible) Invalidate(); };
        }

        public void ThemeChanged() { Invalidate(); }

        private Font Bold { get { if (bold == null) bold = new Font(Font, FontStyle.Bold); return bold; } }
        private Font Big { get { if (big == null) big = new Font(Font.FontFamily, Font.SizeInPoints + 2f, FontStyle.Bold); return big; } }
        private Font Huge { get { if (huge == null) huge = new Font(Font.FontFamily, Font.SizeInPoints * 2.2f, FontStyle.Bold); return huge; } }
        private void DropFonts()
        {
            if (bold != null) { bold.Dispose(); bold = null; }
            if (big != null) { big.Dispose(); big = null; }
            if (huge != null) { huge.Dispose(); huge = null; }
        }
        protected override void OnFontChanged(EventArgs e) { DropFonts(); base.OnFontChanged(e); }
        protected override void Dispose(bool disposing) { if (disposing) { spin.Dispose(); DropFonts(); } base.Dispose(disposing); }
        protected override void OnVisibleChanged(EventArgs e) { spin.Enabled = Visible; base.OnVisibleChanged(e); }

        // A new operation starts: forget the previous one.
        public void Begin()
        {
            steps.Clear(); speeds.Clear();
            source = target = phase = eta = amount = "";
            done = total = 0; speed = 0; lastSpeed = -1; cancelling = false;
            Invalidate();
        }

        public void SetEnds(string from, string to)
        {
            from = from ?? ""; to = to ?? "";
            if (from == source && to == target) return;
            source = from; target = to; Invalidate();
        }

        public void Report(string phaseName, long doneNow, long totalNow, double bytesPerSecond, bool bytes, bool cancelRequested)
        {
            phaseName = phaseName ?? "";
            if (phaseName.Length > 0 && (steps.Count == 0 || steps[steps.Count - 1] != phaseName))
            {
                steps.Add(phaseName);
                speeds.Clear(); lastSpeed = -1;   // a new step has its own speed
            }
            phase = phaseName; done = doneNow; total = totalNow; showBytes = bytes; cancelling = cancelRequested;
            speed = bytes ? bytesPerSecond : 0;
            if (speed > 0 && speed != lastSpeed)   // MainForm refreshes its estimate every ~1.5 s: one graph point each time
            {
                lastSpeed = speed;
                speeds.Add(speed);
                if (speeds.Count > 80) speeds.RemoveAt(0);
            }
            eta = ""; amount = "";
            if (total > 0)
            {
                if (bytes) amount = Util.Size(done) + " of " + Util.Size(total);
                if (bytes && speed > 0 && done < total)
                {
                    string left = Util.Duration((total - done) / speed);
                    if (left.Length > 0) eta = left + " left";
                }
            }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.Clear(t.Page);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int pad = Theme.S(12), gap = Theme.S(10), rad = Theme.S(8);

            // ---- source -> target ----
            Rectangle flow = new Rectangle(pad, Theme.S(6), Width - 2 * pad, Theme.S(54));
            Theme.Card(g, flow, rad, t.Card, t.Line);
            int ic = Theme.S(34), fy = flow.Y + (flow.Height - ic) / 2;
            bool ends = source.Length > 0 || target.Length > 0;
            if (!ends)
            {
                Icons.Tile(g, "tools", Icons.Slate, new RectangleF(flow.X + Theme.S(12), fy, ic, ic), Theme.S(8));
                Theme.Write(g, steps.Count > 0 ? steps[0] : "Working", Big, t.Text,
                            new Rectangle(flow.X + Theme.S(12) + ic + Theme.S(10), flow.Y, flow.Width - ic - Theme.S(34), flow.Height), false);
            }
            else
            {
                int arrow = Theme.S(46), half = (flow.Width - Theme.S(24) - arrow) / 2;
                End(g, "disk", Icons.Slate, "From", source, new Rectangle(flow.X + Theme.S(12), flow.Y, half, flow.Height), ic);
                int ax = flow.X + Theme.S(12) + half, ay = flow.Y + flow.Height / 2;
                using (Pen p = new Pen(t.Accent, Theme.S(2)))
                {
                    p.StartCap = LineCap.Round; p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                    int k = Theme.S(5);
                    g.DrawLine(p, ax + Theme.S(8), ay, ax + arrow - Theme.S(10), ay);
                    g.DrawLines(p, new Point[] { new Point(ax + arrow - Theme.S(10) - k, ay - k), new Point(ax + arrow - Theme.S(10), ay), new Point(ax + arrow - Theme.S(10) - k, ay + k) });
                }
                End(g, "backup", Icons.Green, "To", target, new Rectangle(ax + arrow, flow.Y, half, flow.Height), ic);
            }

            // ---- ring ----
            int top = flow.Bottom + gap, bottom = Height - Theme.S(8);
            Rectangle left = new Rectangle(pad, top, (int)((Width - 2 * pad - gap) * 0.4f), bottom - top);
            Theme.Card(g, left, rad, t.Card, t.Line);
            int textH = Theme.S(44);
            int d = Math.Max(Theme.S(60), Math.Min(left.Width - Theme.S(40), left.Height - textH - Theme.S(26)));
            float pw = Math.Max(4f, d * 0.085f);
            RectangleF ring = new RectangleF(left.X + (left.Width - d) / 2f, left.Y + Theme.S(14), d, d);
            RectangleF arc = RectangleF.Inflate(ring, -pw / 2f, -pw / 2f);
            using (Pen track = new Pen(t.Track, pw)) g.DrawEllipse(track, arc);
            using (Pen p = new Pen(cancelling ? t.Warn : t.Accent, pw))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                if (total > 0)
                {
                    float frac = (float)Math.Max(0.0, Math.Min(1.0, (double)done / total));
                    if (frac > 0.002f) g.DrawArc(p, arc, -90, Math.Max(1f, 360f * frac));
                }
                else g.DrawArc(p, arc, angle - 90, 80);
            }
            Rectangle ringText = Rectangle.Round(ring);
            if (total > 0)
            {
                string pct = ((int)Math.Floor(Math.Max(0.0, Math.Min(100.0, done * 100.0 / total)))).ToString(CultureInfo.InvariantCulture) + "%";
                bool hasEta = eta.Length > 0;
                Rectangle pr = hasEta ? new Rectangle(ringText.X, ringText.Y + (int)(d * 0.24f), d, (int)(d * 0.34f)) : ringText;
                TextRenderer.DrawText(g, pct, Huge, pr, t.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                if (hasEta)
                    TextRenderer.DrawText(g, eta, Font, new Rectangle(ringText.X + (int)pw, ringText.Y + (int)(d * 0.58f), d - 2 * (int)pw, Theme.S(18)), t.Sub,
                                          TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            }
            else
                TextRenderer.DrawText(g, "Working", Bold, ringText, t.Sub, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            Rectangle phaseRect = new Rectangle(left.X + Theme.S(10), (int)ring.Bottom + Theme.S(8), left.Width - Theme.S(20), left.Bottom - (int)ring.Bottom - Theme.S(12));
            TextRenderer.DrawText(g, cancelling ? "Cancelling..." : phase, Bold, phaseRect, cancelling ? t.Warn : t.Text,
                                  TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            // ---- speed ----
            int rx = left.Right + gap, rw = Width - pad - rx;
            int statsH = (bottom - top - gap) / 2;
            Rectangle stats = new Rectangle(rx, top, rw, statsH);
            Theme.Card(g, stats, rad, t.Card, t.Line);
            int sx = stats.X + Theme.S(14), col = Theme.S(150);
            Stat(g, "Speed", speed > 0 ? Util.Size((long)speed) + "/s" : "-", sx, stats.Y + Theme.S(8), col);
            Stat(g, showBytes ? "Copied" : "Progress", amount.Length > 0 ? amount : (total > 0 ? "" : "-"), sx + col, stats.Y + Theme.S(8), stats.Right - sx - col - Theme.S(8));
            RectangleF graph = new RectangleF(sx, stats.Y + Theme.S(52), stats.Width - Theme.S(28), stats.Bottom - Theme.S(10) - (stats.Y + Theme.S(52)));
            if (graph.Height > Theme.S(10))
            {
                using (Pen baseLine = new Pen(t.Line)) g.DrawLine(baseLine, graph.X, graph.Bottom, graph.Right, graph.Bottom);
                if (speeds.Count >= 2)
                {
                    double max = 1; foreach (double v in speeds) max = Math.Max(max, v);
                    PointF[] pts = new PointF[speeds.Count];
                    for (int i = 0; i < speeds.Count; i++)
                        pts[i] = new PointF(graph.X + graph.Width * i / (float)(speeds.Count - 1),
                                            graph.Bottom - 1 - (float)(speeds[i] / max) * (graph.Height - Theme.S(4)));
                    using (GraphicsPath area = new GraphicsPath())
                    {
                        area.AddLines(pts);
                        area.AddLine(pts[pts.Length - 1].X, graph.Bottom, pts[0].X, graph.Bottom);
                        area.CloseFigure();
                        using (SolidBrush b = new SolidBrush(Color.FromArgb(46, t.Accent))) g.FillPath(b, area);
                    }
                    using (Pen p = new Pen(t.Accent, Theme.S(2))) { p.LineJoin = LineJoin.Round; g.DrawLines(p, pts); }
                }
            }

            // ---- steps ----
            Rectangle sc = new Rectangle(rx, stats.Bottom + gap, rw, bottom - stats.Bottom - gap);
            Theme.Card(g, sc, rad, t.Card, t.Line);
            Theme.Write(g, "Steps", Bold, t.Text, new Rectangle(sc.X + Theme.S(14), sc.Y + Theme.S(6), sc.Width - Theme.S(28), Theme.S(20)), false);
            int rowH = Theme.S(21), room = Math.Max(1, (sc.Height - Theme.S(32)) / rowH);
            int first = Math.Max(0, steps.Count - room), y = sc.Y + Theme.S(28);
            for (int i = first; i < steps.Count; i++, y += rowH)
            {
                bool now = i == steps.Count - 1;
                float dot = Theme.S(14);
                RectangleF dr = new RectangleF(sc.X + Theme.S(14), y + (rowH - dot) / 2f, dot, dot);
                if (now)
                {
                    using (Pen p = new Pen(t.Accent, Math.Max(2f, dot * 0.28f))) g.DrawEllipse(p, RectangleF.Inflate(dr, -dot * 0.14f, -dot * 0.14f));
                }
                else
                {
                    using (SolidBrush b = new SolidBrush(t.Ok)) g.FillEllipse(b, dr);
                    using (Pen p = new Pen(t.Card, Math.Max(1.4f, dot * 0.13f)))
                    {
                        p.StartCap = LineCap.Round; p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                        g.DrawLines(p, new PointF[] { new PointF(dr.X + dot * 0.28f, dr.Y + dot * 0.52f), new PointF(dr.X + dot * 0.44f, dr.Y + dot * 0.68f), new PointF(dr.X + dot * 0.72f, dr.Y + dot * 0.34f) });
                    }
                }
                Theme.Write(g, steps[i], now ? Bold : Font, now ? t.Text : t.Sub,
                            new Rectangle((int)dr.Right + Theme.S(8), y, sc.Right - (int)dr.Right - Theme.S(18), rowH), false);
            }
        }

        private void End(Graphics g, string icon, Color color, string label, string value, Rectangle r, int ic)
        {
            Palette t = Theme.Cur;
            RectangleF box = new RectangleF(r.X, r.Y + (r.Height - ic) / 2f, ic, ic);
            Icons.Tile(g, icon, color, box, Theme.S(8));
            int tx = (int)box.Right + Theme.S(10), tw = r.Right - tx - Theme.S(4), mid = r.Y + r.Height / 2;
            Theme.Write(g, label, Font, t.Sub, new Rectangle(tx, mid - Theme.S(19), tw, Theme.S(18)), false);
            Theme.Write(g, value.Length > 0 ? value : "-", Bold, t.Text, new Rectangle(tx, mid - Theme.S(1), tw, Theme.S(18)), false);
        }

        private void Stat(Graphics g, string label, string value, int x, int y, int w)
        {
            Palette t = Theme.Cur;
            Theme.Write(g, label, Font, t.Sub, new Rectangle(x, y, w, Theme.S(18)), false);
            Theme.Write(g, value, Big, t.Text, new Rectangle(x, y + Theme.S(18), w, Theme.S(24)), false);
        }
    }
}
