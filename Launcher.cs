using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // The "All tools" page: everything in ToolCatalog, by category, as Windows 11-style tiles with a search box.
    // The same list (and the same categories) as the rescue USB's Start menu.
    internal sealed class LauncherView : Control, IThemed
    {
        private sealed class Cell { public Rectangle R; public ToolEntry Entry; public string Header; }

        private readonly TextBox search = new TextBox();
        private List<ToolEntry> entries = new List<ToolEntry>();
        private readonly List<Cell> cells = new List<Cell>();
        private readonly Dictionary<string, Bitmap> icons = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        private Cell hot;
        private int scroll, contentH;
        private bool loading;
        private Font bold, head;
        private readonly ToolTip tip = new ToolTip();
        private string tipText = "";

        public Action<ToolEntry> Open;                 // what a click does
        public Predicate<ToolEntry> FeatureAvailable;  // called on the UI thread

        private const int SearchH = 30, Pad = 4, HeaderH = 34, TileH = 54, Gap = 6;

        public LauncherView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            search.BorderStyle = BorderStyle.FixedSingle;
            search.TextChanged += delegate { scroll = 0; Arrange(); Invalidate(); };
            search.KeyDown += delegate(object o, KeyEventArgs e)
            {
                if (e.KeyCode != Keys.Enter) return;
                foreach (Cell c in cells) if (c.Entry != null) { Launch(c.Entry); break; }
                e.SuppressKeyPress = true;
            };
            Controls.Add(search);
            try { SetCue(); } catch (Exception) { }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, string l);

        private void SetCue()
        {
            search.HandleCreated += delegate { try { SendMessage(search.Handle, 0x1501, new IntPtr(1), "Search all tools"); } catch (Exception) { } };
        }

        public void ThemeChanged() { search.BackColor = Theme.Field; search.ForeColor = Theme.Text; Invalidate(); }

        private Font Bold { get { if (bold == null) bold = new Font(Font, FontStyle.Bold); return bold; } }
        private Font Head { get { if (head == null) head = new Font(Font.FontFamily, Font.Size * 1.1f, FontStyle.Bold); return head; } }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { tip.Dispose(); if (bold != null) bold.Dispose(); if (head != null) head.Dispose(); foreach (Bitmap b in icons.Values) if (b != null) b.Dispose(); }
            base.Dispose(disposing);
        }

        // Re-reads the catalog (DriveCloner's features now, programs on a background thread).
        public void Reload()
        {
            if (loading) return;
            loading = true;
            HashSet<string> ok = new HashSet<string>();
            foreach (ToolEntry f in ToolCatalog.Features())
                if (FeatureAvailable == null || FeatureAvailable(f)) ok.Add(f.Target);
            Invalidate();
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<ToolEntry> all;
                try { all = ToolCatalog.All(delegate(ToolEntry e) { return ok.Contains(e.Target); }); }
                catch (Exception) { all = new List<ToolEntry>(); }
                Dictionary<string, Bitmap> found = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
                foreach (ToolEntry e in all)
                    if (!e.IsFeature && !found.ContainsKey(e.Exe)) found[e.Exe] = ProgramIcon(e.Exe);
                try
                {
                    if (IsHandleCreated)
                        BeginInvoke((MethodInvoker)delegate
                        {
                            entries = all;
                            foreach (KeyValuePair<string, Bitmap> kv in found) if (!icons.ContainsKey(kv.Key)) icons[kv.Key] = kv.Value;
                            loading = false;
                            Arrange();
                            Invalidate();
                        });
                }
                catch (Exception) { }
            });
        }

        private static Bitmap ProgramIcon(string exe)
        {
            try
            {
                string src = exe;
                if (exe.EndsWith(".msc", StringComparison.OrdinalIgnoreCase)) src = System.IO.Path.Combine(Environment.SystemDirectory, "mmc.exe");
                using (Icon i = Icon.ExtractAssociatedIcon(src)) return i == null ? null : i.ToBitmap();
            }
            catch (Exception) { return null; }
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); ThemeChanged(); Reload(); }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Arrange(); }

        private void Arrange()
        {
            cells.Clear();
            int pad = Theme.S(Pad), w = Width - 2 * pad - Theme.S(10);
            search.SetBounds(pad, pad, Math.Min(Theme.S(360), w), Theme.S(SearchH));
            string q = search.Text.Trim();
            int cols = Math.Max(1, w / Theme.S(230));
            int tw = (w - (cols - 1) * Theme.S(Gap)) / cols, th = Theme.S(TileH);
            int y = pad + Theme.S(SearchH) + Theme.S(8);
            string cat = null;
            int col = 0;
            foreach (ToolEntry e in entries)
            {
                if (q.Length > 0 && e.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
                    e.Category.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 && e.Hint.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (e.Category != cat)
                {
                    if (cat != null && col > 0) y += th + Theme.S(Gap);
                    cat = e.Category; col = 0;
                    cells.Add(new Cell { Header = cat, R = new Rectangle(pad, y, w, Theme.S(HeaderH)) });
                    y += Theme.S(HeaderH);
                }
                cells.Add(new Cell { Entry = e, R = new Rectangle(pad + col * (tw + Theme.S(Gap)), y, tw, th) });
                if (++col == cols) { col = 0; y += th + Theme.S(Gap); }
            }
            if (col > 0) y += th + Theme.S(Gap);
            contentH = y + pad;
            scroll = Math.Max(0, Math.Min(scroll, contentH - Height));
        }

        private Rectangle Shifted(Rectangle r) { r.Offset(0, -scroll); return r; }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : t.Page);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int top = search.Bottom + Theme.S(4);
            g.SetClip(new Rectangle(0, top, Width, Height - top));
            if (entries.Count == 0)
                Theme.Write(g, loading ? "Looking for tools..." : "No tools found.", Font, t.Sub, new Rectangle(Theme.S(Pad), top + Theme.S(8), Width, Theme.S(24)), false);
            foreach (Cell c in cells)
            {
                Rectangle r = Shifted(c.R);
                if (r.Bottom < top || r.Top > Height) continue;
                if (c.Header != null)
                {
                    int hi = Theme.S(22);
                    Icons.Tile(g, ToolCatalog.CategoryGlyph(c.Header), ToolCatalog.CategoryColor(c.Header),
                               new RectangleF(r.X, r.Y + (r.Height - hi) / 2f, hi, hi), Theme.S(5));
                    Theme.Write(g, c.Header, Head, t.Text, new Rectangle(r.X + hi + Theme.S(10), r.Y, r.Width - hi - Theme.S(10), r.Height), false);
                    continue;
                }
                Theme.Card(g, new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1), Theme.S(6), c == hot ? t.CtlHover : t.Card, t.Line);
                int ic = Theme.S(32);
                RectangleF ib = new RectangleF(r.X + Theme.S(11), r.Y + (r.Height - ic) / 2f, ic, ic);
                Bitmap img = null;
                if (!c.Entry.IsFeature) icons.TryGetValue(c.Entry.Exe, out img);
                if (img != null) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(img, ib); }
                else Icons.Tile(g, c.Entry.IsFeature ? c.Entry.Glyph : "tools", c.Entry.IsFeature ? c.Entry.Color : Icons.Slate, ib, Theme.S(6));
                int tx = (int)ib.Right + Theme.S(11), tw = r.Right - tx - Theme.S(8);
                bool sub = c.Entry.Hint.Length > 0;
                Theme.Write(g, c.Entry.Name, Bold, t.Text, new Rectangle(tx, r.Y + (sub ? Theme.S(8) : 0), tw, sub ? Theme.S(19) : r.Height), false);
                if (sub) Theme.Write(g, c.Entry.Hint, Font, t.Sub, new Rectangle(tx, r.Y + Theme.S(27), tw, Theme.S(19)), false);
            }
            g.ResetClip();
            if (contentH > Height)
            {
                float vis = Height - top, h = Math.Max(Theme.S(24), vis * vis / Math.Max(1, contentH - top));
                float y = top + (vis - h) * scroll / Math.Max(1, contentH - Height);
                Theme.FillRound(g, t.Track, new RectangleF(Width - Theme.S(6), y, Theme.S(4), h), Theme.S(2));
            }
        }

        private Cell Hit(Point p)
        {
            if (p.Y < search.Bottom) return null;
            foreach (Cell c in cells) if (c.Entry != null && Shifted(c.R).Contains(p)) return c;
            return null;
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); if (!search.Focused) Focus(); }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            Cell c = Hit(e.Location);
            if (c != hot) { hot = c; Cursor = c != null ? Cursors.Hand : Cursors.Default; Invalidate(); }
            string tt = c == null ? "" : c.Entry.IsFeature ? c.Entry.Hint : c.Entry.Exe;
            if (tt != tipText) { tipText = tt; tip.SetToolTip(this, tt); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) { hot = null; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            scroll = Math.Max(0, Math.Min(Math.Max(0, contentH - Height), scroll - e.Delta / 120 * Theme.S(TileH)));
            hot = Hit(e.Location);
            Invalidate();
            base.OnMouseWheel(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            Cell c = Hit(e.Location);
            if (c != null) Launch(c.Entry);
        }

        private void Launch(ToolEntry e)
        {
            try
            {
                if (e.IsFeature) { if (Open != null) Open(e); }
                else ToolCatalog.StartProgram(e);
            }
            catch (Exception ex)
            {
                MessageBox.Show(FindForm(), "Could not start " + e.Name + ":\r\n\r\n" + ex.Message, "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}
