// Drawn controls for the offline registry & policy window, in the Windows 11 Settings style: a list / tree with
// columns (FlatList), a settings list with toggle switches (TweakList), a search field, and a themed question box.
// All painted with GDI+, so they look the same in WinPE (no visual styles there).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DriveCloner
{
    // A control with vertical scrolling and a thin Windows 11 scroll bar of its own.
    internal abstract class ScrollSurface : Control, IThemed
    {
        protected int Offset;
        private bool dragging, hotBar;
        private int dragStart, dragOffset;

        protected ScrollSurface()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
        }

        public virtual void ThemeChanged() { Invalidate(); }
        protected abstract int ContentHeight { get; }
        protected virtual int ViewTop { get { return 0; } }
        protected int ViewHeight { get { return Math.Max(1, Height - ViewTop); } }
        protected int MaxOffset { get { return Math.Max(0, ContentHeight - ViewHeight); } }

        public void ScrollTo(int y) { int o = Math.Max(0, Math.Min(MaxOffset, y)); if (o != Offset) { Offset = o; Invalidate(); } }
        protected void EnsureVisible(int top, int bottom)
        {
            if (top < Offset) ScrollTo(top);
            else if (bottom > Offset + ViewHeight) ScrollTo(bottom - ViewHeight);
        }

        protected override void OnMouseWheel(MouseEventArgs e) { ScrollTo(Offset - e.Delta / 120 * Theme.S(48)); base.OnMouseWheel(e); }
        protected override void OnResize(EventArgs e) { ScrollTo(Offset); base.OnResize(e); }

        private Rectangle Thumb
        {
            get
            {
                if (MaxOffset <= 0) return Rectangle.Empty;
                int track = ViewHeight - Theme.S(8);
                int h = Math.Max(Theme.S(28), (int)(track * (ViewHeight / (float)ContentHeight)));
                int y = ViewTop + Theme.S(4) + (int)((track - h) * (Offset / (float)MaxOffset));
                int w = hotBar || dragging ? Theme.S(6) : Theme.S(3);
                return new Rectangle(Width - w - Theme.S(3), y, w, h);
            }
        }

        private bool OnBar(Point p) { return MaxOffset > 0 && p.X >= Width - Theme.S(14) && p.Y >= ViewTop; }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            if (OnBar(e.Location))
            {
                Rectangle t = Thumb;
                if (e.Y < t.Top) ScrollTo(Offset - ViewHeight);
                else if (e.Y > t.Bottom) ScrollTo(Offset + ViewHeight);
                else { dragging = true; dragStart = e.Y; dragOffset = Offset; Capture = true; }
                return;
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragging)
            {
                int track = ViewHeight - Theme.S(8) - Thumb.Height;
                if (track > 0) ScrollTo(dragOffset + (int)((e.Y - dragStart) * (MaxOffset / (float)track)));
                return;
            }
            bool hb = OnBar(e.Location);
            if (hb != hotBar) { hotBar = hb; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e) { if (dragging) { dragging = false; Capture = false; Invalidate(); } base.OnMouseUp(e); }
        protected override void OnMouseLeave(EventArgs e) { if (hotBar) { hotBar = false; Invalidate(); } base.OnMouseLeave(e); }

        protected void PaintBar(Graphics g)
        {
            Rectangle t = Thumb;
            if (t.IsEmpty) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.FillRound(g, Color.FromArgb(hotBar || dragging ? 150 : 100, Theme.Cur.Sub), t, t.Width / 2f);
        }
    }

    internal sealed class FlatColumn
    {
        public string Title;
        public int Width;      // at 96 DPI; the last column with Fill takes the rest
        public bool Fill;
        public FlatColumn(string title, int width, bool fill) { Title = title; Width = width; Fill = fill; }
    }

    internal sealed class FlatRow
    {
        public string[] Cells;
        public Color[] Colors;   // per cell, Color.Empty = normal text
        public object Tag;
        public string Icon;
        public int Level;
        public bool Expandable, Expanded, Group, Dim;
        public bool Checked;     // FlatList.Checks: the row's tick box
        public FlatRow(object tag, params string[] cells) { Tag = tag; Cells = cells; }
        public FlatRow Color(int cell, Color c)
        {
            if (Colors == null) Colors = new Color[Cells.Length];
            if (cell < Colors.Length) Colors[cell] = c;
            return this;
        }
    }

    // A list with columns, or a tree (Level + Expandable rows; the owner adds and removes children on ExpandToggled).
    internal sealed class FlatList : ScrollSurface
    {
        public readonly List<FlatColumn> Columns = new List<FlatColumn>();
        public List<FlatRow> Rows = new List<FlatRow>();
        public bool ShowHeader = true;
        public bool Checks;      // a tick box in front of each row (click it, or Space)
        public string EmptyText = "";
        public event EventHandler SelectionChanged, CheckChanged;
        public event Action<FlatRow> RowActivated, ExpandToggled;
        private int selected = -1, hover = -1;
        private Font headFont, groupFont;

        private int RowH { get { return Theme.S(30); } }
        private int HeadH { get { return ShowHeader && Columns.Count > 0 ? Theme.S(34) : Theme.S(4); } }
        protected override int ViewTop { get { return HeadH; } }
        protected override int ContentHeight { get { return Rows.Count * RowH + Theme.S(4); } }

        public void SetRows(List<FlatRow> rows, object keepTag)
        {
            Rows = rows;
            selected = -1;
            if (keepTag != null) for (int i = 0; i < rows.Count; i++) if (Equals(rows[i].Tag, keepTag)) { selected = i; break; }
            ScrollTo(Offset);
            if (selected >= 0) Reveal(selected);
            Invalidate();
            if (SelectionChanged != null) SelectionChanged(this, EventArgs.Empty);
        }

        public void Refresh(List<FlatRow> rows)
        {
            object keep = Selected != null ? Selected.Tag : null;
            int o = Offset;
            SetRows(rows, keep);
            ScrollTo(o);
        }

        public FlatRow Selected { get { return selected >= 0 && selected < Rows.Count ? Rows[selected] : null; } }

        public int SelectedIndex
        {
            get { return selected; }
            set
            {
                int v = Math.Max(-1, Math.Min(Rows.Count - 1, value));
                if (v >= 0 && Rows[v].Group) return;
                if (v == selected) return;
                selected = v;
                if (v >= 0) Reveal(v);
                Invalidate();
                if (SelectionChanged != null) SelectionChanged(this, EventArgs.Empty);
            }
        }

        public void Reveal(int i) { EnsureVisible(i * RowH, (i + 1) * RowH + Theme.S(4)); }

        private int RowAt(Point p)
        {
            if (p.Y < HeadH) return -1;
            int i = (p.Y - HeadH + Offset) / RowH;
            return i >= 0 && i < Rows.Count ? i : -1;
        }

        private int[] Widths()
        {
            int avail = Width - Theme.S(20), fixedW = 0, fills = 0;
            foreach (FlatColumn c in Columns) { if (c.Fill) fills++; else fixedW += Theme.S(c.Width); }
            int[] w = new int[Columns.Count];
            for (int i = 0; i < Columns.Count; i++)
                w[i] = Columns[i].Fill ? Math.Max(Theme.S(Columns[i].Width), (avail - fixedW) / Math.Max(1, fills)) : Theme.S(Columns[i].Width);
            return w;
        }

        private Rectangle CheckBox(Rectangle row)
        {
            int b = Theme.S(18);
            return new Rectangle(row.X + Theme.S(8), row.Y + (row.Height - b) / 2, b, b);
        }

        private void Toggle(int i)
        {
            if (i < 0 || i >= Rows.Count || Rows[i].Group) return;
            Rows[i].Checked = !Rows[i].Checked;
            Invalidate();
            if (CheckChanged != null) CheckChanged(this, EventArgs.Empty);
        }

        private Rectangle Chevron(int i, Rectangle row)
        {
            int x = row.X + Theme.S(8) + Rows[i].Level * Theme.S(18);
            return new Rectangle(x, row.Y, Theme.S(18), row.Height);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            int i = RowAt(e.Location);
            if (i < 0 || e.X >= Width - Theme.S(14)) return;
            if (Rows[i].Expandable && Chevron(i, RowRect(i)).Contains(e.Location)) { if (ExpandToggled != null) ExpandToggled(Rows[i]); return; }
            if (Checks && e.X < CheckBox(RowRect(i)).Right + Theme.S(6)) Toggle(i);
            SelectedIndex = i;
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            int i = RowAt(e.Location);
            if (i >= 0 && i == selected)
            {
                if (Rows[i].Expandable && ExpandToggled != null && RowActivated == null) ExpandToggled(Rows[i]);
                else if (RowActivated != null) RowActivated(Rows[i]);
            }
            base.OnMouseDoubleClick(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = RowAt(e.Location);
            if (h != hover) { hover = h; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); base.OnMouseLeave(e); }

        protected override bool IsInputKey(Keys k)
        {
            switch (k & Keys.KeyCode)
            {
                case Keys.Up: case Keys.Down: case Keys.Left: case Keys.Right: case Keys.PageUp: case Keys.PageDown: case Keys.Home: case Keys.End: return true;
            }
            return base.IsInputKey(k);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            int page = Math.Max(1, ViewHeight / RowH - 1);
            switch (e.KeyCode)
            {
                case Keys.Up: Step(-1); break;
                case Keys.Down: Step(1); break;
                case Keys.PageUp: Step(-page); break;
                case Keys.PageDown: Step(page); break;
                case Keys.Home: Step(-Rows.Count); break;
                case Keys.End: Step(Rows.Count); break;
                case Keys.Right: case Keys.Left:
                {
                    FlatRow r = Selected;
                    if (r == null) break;
                    bool open = e.KeyCode == Keys.Right;
                    if (r.Expandable && r.Expanded != open && ExpandToggled != null) ExpandToggled(r);
                    else if (!open && r.Level > 0)
                        for (int i = selected - 1; i >= 0; i--) if (Rows[i].Level < r.Level) { SelectedIndex = i; break; }
                    break;
                }
                case Keys.Enter: if (Selected != null && RowActivated != null) RowActivated(Selected); break;
                case Keys.Space: if (Checks) Toggle(selected); break;
            }
            base.OnKeyDown(e);
        }

        private void Step(int d)
        {
            if (Rows.Count == 0) return;
            int i = selected < 0 ? (d > 0 ? -1 : Rows.Count) : selected;
            int dir = Math.Sign(d), target = Math.Max(0, Math.Min(Rows.Count - 1, i + d));
            while (target >= 0 && target < Rows.Count && Rows[target].Group) target += dir == 0 ? 1 : dir;
            if (target >= 0 && target < Rows.Count) SelectedIndex = target;
        }

        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnFontChanged(EventArgs e) { DropFonts(); base.OnFontChanged(e); }
        private void DropFonts() { if (headFont != null) { headFont.Dispose(); headFont = null; } if (groupFont != null) { groupFont.Dispose(); groupFont = null; } }
        protected override void Dispose(bool disposing) { if (disposing) DropFonts(); base.Dispose(disposing); }

        private Rectangle RowRect(int i) { return new Rectangle(Theme.S(4), HeadH + i * RowH - Offset, Width - Theme.S(18), RowH - Theme.S(2)); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : t.Card);
            if (headFont == null) headFont = new Font(Font.FontFamily, Font.SizeInPoints - 0.5f);
            if (groupFont == null) groupFont = Theme.Semibold(Font);
            int[] w = Widths();
            g.SetClip(new Rectangle(0, HeadH, Width, Height - HeadH));
            int first = Math.Max(0, Offset / RowH), last = Math.Min(Rows.Count - 1, (Offset + ViewHeight) / RowH + 1);
            for (int i = first; i <= last; i++)
            {
                FlatRow r = Rows[i];
                Rectangle rr = RowRect(i);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                if (r.Group)
                {
                    Theme.Write(g, r.Cells[0], groupFont, t.Text, new Rectangle(rr.X + Theme.S(10), rr.Y + Theme.S(6), rr.Width - Theme.S(20), rr.Height - Theme.S(6)), false);
                    continue;
                }
                bool sel = i == selected, hot = i == hover;
                if (sel || hot) Theme.FillRound(g, sel ? t.NavSel : t.NavHover, rr, Theme.S(4));
                if (sel) Theme.FillRound(g, t.Accent, new RectangleF(rr.X, rr.Y + (rr.Height - Theme.S(14)) / 2f, Theme.S(3), Theme.S(14)), Theme.S(1.5f));
                int x = rr.X + Theme.S(10);
                for (int c = 0; c < r.Cells.Length && c < Math.Max(1, w.Length); c++)
                {
                    int cw = w.Length == 0 ? rr.Width - Theme.S(10) : w[c];
                    int cx = x;
                    if (c == 0)
                    {
                        cx = rr.X + Theme.S(8) + r.Level * Theme.S(18);
                        if (Checks)
                        {
                            DrawCheck(g, CheckBox(rr), r.Checked, t);
                            cx += Theme.S(28);
                        }
                        if (r.Expandable || r.Level > 0 || AnyExpandable)
                        {
                            if (r.Expandable) DrawChevron(g, Chevron(i, rr), r.Expanded, t.Sub);
                            cx += Theme.S(20);
                        }
                        if (r.Icon != null)
                        {
                            int ic = Theme.S(16);
                            Icons.Draw(g, r.Icon, new RectangleF(cx, rr.Y + (rr.Height - ic) / 2f, ic, ic), r.Dim ? t.Sub : t.Text, t.Sub);
                            cx += ic + Theme.S(10);
                        }
                        cw = x + cw - cx;
                    }
                    Color col = r.Colors != null && c < r.Colors.Length && !r.Colors[c].IsEmpty ? r.Colors[c] : (r.Dim || c > 0 ? t.Sub : t.Text);
                    if (c == 0 && !r.Dim && (r.Colors == null || r.Colors[0].IsEmpty)) col = t.Text;
                    Theme.Write(g, r.Cells[c], Font, col, new Rectangle(cx, rr.Y, Math.Max(0, cw - Theme.S(12)), rr.Height), false);
                    x += w.Length == 0 ? 0 : w[c];
                }
            }
            if (Rows.Count == 0 && !string.IsNullOrEmpty(EmptyText))
                Theme.Write(g, EmptyText, Font, t.Sub, new Rectangle(Theme.S(16), HeadH + Theme.S(12), Width - Theme.S(32), Theme.S(60)), true);
            g.ResetClip();
            if (ShowHeader && Columns.Count > 0)
            {
                int x = Theme.S(14);
                for (int c = 0; c < Columns.Count; c++)
                {
                    Theme.Write(g, Columns[c].Title, headFont, t.Sub, new Rectangle(x, 0, w[c] - Theme.S(8), HeadH - Theme.S(2)), false);
                    x += w[c];
                }
                using (Pen p = new Pen(t.Line)) g.DrawLine(p, Theme.S(8), HeadH - 1, Width - Theme.S(8), HeadH - 1);
            }
            PaintBar(g);
            if (Focused && ShowFocusCues && Selected != null)
                ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(RowRect(selected), -2, -2), t.Text, t.NavSel);
        }

        private bool AnyExpandable { get { foreach (FlatRow r in Rows) if (r.Expandable) return true; return false; } }

        private static void DrawCheck(Graphics g, Rectangle b, bool on, Palette t)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (on)
            {
                Theme.FillRound(g, t.Accent, b, Theme.S(4));
                float k = b.Width;
                using (Pen p = new Pen(t.OnAccent, Math.Max(1.4f, Theme.S(1.6f))) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    g.DrawLines(p, new[] { new PointF(b.X + k * 0.26f, b.Y + k * 0.52f), new PointF(b.X + k * 0.43f, b.Y + k * 0.68f), new PointF(b.X + k * 0.75f, b.Y + k * 0.34f) });
            }
            else
            {
                using (GraphicsPath path = Theme.Round(new RectangleF(b.X + 0.5f, b.Y + 0.5f, b.Width - 1, b.Height - 1), Theme.S(4)))
                using (Pen p = new Pen(t.Sub, Math.Max(1f, Theme.S(1f))))
                    g.DrawPath(p, path);
            }
        }

        private static void DrawChevron(Graphics g, Rectangle box, bool open, Color c)
        {
            float cx = box.X + box.Width / 2f, cy = box.Y + box.Height / 2f, k = Theme.S(3.5f);
            using (Pen p = new Pen(c, Math.Max(1.2f, Theme.S(1.3f))) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                if (open) g.DrawLines(p, new[] { new PointF(cx - k, cy - k / 2), new PointF(cx, cy + k / 2), new PointF(cx + k, cy - k / 2) });
                else g.DrawLines(p, new[] { new PointF(cx - k / 2, cy - k), new PointF(cx + k / 2, cy), new PointF(cx - k / 2, cy + k) });
            }
        }
    }

    // Settings-style rows: title, a line of explanation, and a toggle switch (or a button for one-off fixes).
    internal sealed class TweakList : ScrollSurface
    {
        public sealed class Item { public Tweak Tweak; public bool? On; public bool Busy; public string Header; }
        public readonly List<Item> Items = new List<Item>();
        public event Action<Item> Toggled;
        public string EmptyText = "";
        private int hover = -1;
        private Font titleFont, headFont;
        private readonly List<Rectangle> rects = new List<Rectangle>();

        protected override int ContentHeight { get { Layout0(); return rects.Count == 0 ? 0 : rects[rects.Count - 1].Bottom + Theme.S(16); } }

        private void Layout0()
        {
            rects.Clear();
            int y = 0;
            foreach (Item i in Items)
            {
                if (i.Header != null) { y += rects.Count == 0 ? 0 : Theme.S(18); rects.Add(new Rectangle(0, y, Width - Theme.S(16), Theme.S(30))); y += Theme.S(32); continue; }
                rects.Add(new Rectangle(0, y, Width - Theme.S(16), Theme.S(70)));
                y += Theme.S(74);
            }
        }

        private Rectangle Switch(Rectangle r, Item i)
        {
            if (i.Tweak.Action) return new Rectangle(r.Right - Theme.S(18) - Theme.S(96), r.Y + (r.Height - Theme.S(32)) / 2, Theme.S(96), Theme.S(32));
            return new Rectangle(r.Right - Theme.S(18) - Theme.S(40), r.Y + (r.Height - Theme.S(20)) / 2, Theme.S(40), Theme.S(20));
        }

        private int Hit(Point p)
        {
            Layout0();
            for (int i = 0; i < rects.Count; i++)
            {
                Rectangle r = rects[i]; r.Offset(0, -Offset);
                if (Items[i].Header == null && r.Contains(p)) return i;
            }
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); int h = Hit(e.Location); if (h != hover) { hover = h; Invalidate(); } }
        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            int h = Hit(e.Location);
            if (h < 0 || e.X >= Width - Theme.S(14)) return;
            Item it = Items[h];
            Rectangle r = rects[h]; r.Offset(0, -Offset);
            bool onControl = Switch(r, it).Contains(e.Location) || !it.Tweak.Action;
            if (onControl && !it.Busy && (it.On != null || it.Tweak.Action) && Toggled != null) Toggled(it);
        }

        protected override void OnFontChanged(EventArgs e) { if (titleFont != null) { titleFont.Dispose(); titleFont = null; headFont.Dispose(); headFont = null; } base.OnFontChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : t.Win);
            if (titleFont == null) { titleFont = new Font(Font.FontFamily, Font.SizeInPoints + 0.5f); headFont = Theme.Semibold(Font, Font.SizeInPoints + 0.5f); }
            Layout0();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int i = 0; i < Items.Count; i++)
            {
                Rectangle r = rects[i]; r.Offset(0, -Offset);
                if (r.Bottom < 0 || r.Top > Height) continue;
                Item it = Items[i];
                if (it.Header != null)
                {
                    Theme.Write(g, it.Header, headFont, t.Text, new Rectangle(r.X + Theme.S(2), r.Y, r.Width, r.Height), false);
                    continue;
                }
                Theme.Card(g, r, Theme.S(6), i == hover ? t.NavHover == t.Win ? t.Card : Blend(t.Card, t.CtlHover) : t.Card, t.Line);
                Rectangle sw = Switch(r, it);
                int textW = sw.X - r.X - Theme.S(36);
                int ix = r.X + Theme.S(18);
                Icons.Draw(g, it.Tweak.PerUser ? "user" : it.Tweak.Action ? "wand" : Glyph(it.Tweak.Group),
                           new RectangleF(ix, r.Y + (r.Height - Theme.S(20)) / 2f, Theme.S(20), Theme.S(20)), t.Text, t.Sub);
                int tx = ix + Theme.S(38);
                Theme.Write(g, it.Tweak.Title, titleFont, t.Text, new Rectangle(tx, r.Y + Theme.S(12), textW - Theme.S(38), Theme.S(22)), false);
                Theme.Write(g, it.Tweak.Hint, Font, t.Sub, new Rectangle(tx, r.Y + Theme.S(33), textW - Theme.S(38), Theme.S(34)), true);
                if (it.Tweak.Action) DrawButton(g, sw, it.Busy ? "Working..." : "Clear", it.Busy);
                else
                {
                    string state = it.Busy ? "Saving..." : it.On == null ? "Mixed" : it.On.Value ? it.Tweak.OnText : it.Tweak.OffText;
                    Size ts = TextRenderer.MeasureText(state, Font);
                    Theme.Write(g, state, Font, t.Sub, new Rectangle(sw.X - ts.Width - Theme.S(12), sw.Y - Theme.S(4), ts.Width + Theme.S(4), sw.Height + Theme.S(8)), false);
                    DrawSwitch(g, sw, it.On == true, it.On == null || it.Busy);
                }
            }
            if (Items.Count == 0 && EmptyText.Length > 0) Theme.Write(g, EmptyText, Font, t.Sub, new Rectangle(Theme.S(4), Theme.S(8), Width - Theme.S(20), Theme.S(60)), true);
            PaintBar(g);
        }

        private static Color Blend(Color a, Color b) { return Color.FromArgb((a.R + b.R) / 2, (a.G + b.G) / 2, (a.B + b.B) / 2); }

        private static string Glyph(string group)
        {
            switch (group)
            {
                case Tweaks.Startup: return "power";
                case Tweaks.Security: return "shield";
                case Tweaks.Updates: return "restore";
                case Tweaks.Privacy: return "info";
                default: return "folder";
            }
        }

        public static void DrawSwitch(Graphics g, Rectangle r, bool on, bool dim)
        {
            Palette t = Theme.Cur;
            float h = r.Height, rad = h / 2f;
            RectangleF box = new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, h - 1f);
            float knob = h * (on ? 0.6f : 0.5f);
            if (on && !dim) Theme.FillRound(g, t.Accent, box, rad);
            else using (GraphicsPath p = Theme.Round(box, rad)) using (Pen pen = new Pen(dim ? t.Disabled : t.Sub)) g.DrawPath(pen, p);
            float kx = on ? box.Right - h / 2f - knob / 2f : box.X + h / 2f - knob / 2f;
            using (SolidBrush b = new SolidBrush(on && !dim ? t.OnAccent : dim ? t.Disabled : t.Sub))
                g.FillEllipse(b, kx, box.Y + (h - knob) / 2f - 0.5f, knob, knob);
        }

        private void DrawButton(Graphics g, Rectangle r, string text, bool dim)
        {
            Palette t = Theme.Cur;
            Theme.Card(g, r, Theme.S(4), t.Ctl, t.CtlBorder);
            TextRenderer.DrawText(g, text, Font, r, dim ? t.Disabled : t.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    // A rounded search field: magnifier, a borderless text box, and a grey hint while empty.
    internal sealed class SearchField : Control, IThemed
    {
        public readonly TextBox Box = new TextBox();
        public bool ShowIcon = true;
        public event EventHandler Changed;
        private readonly Timer debounce = new Timer();
        private readonly Label hint = new Label { AutoSize = false, TextAlign = ContentAlignment.MiddleLeft };
        public string Hint { get { return hint.Text; } set { hint.Text = value; } }

        public SearchField()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Box.BorderStyle = BorderStyle.None;
            Controls.Add(hint);
            Controls.Add(Box);
            hint.Text = "Search";
            hint.Click += delegate { Box.Focus(); };
            hint.BringToFront();
            debounce.Interval = 250;
            debounce.Tick += delegate { debounce.Stop(); if (Changed != null) Changed(this, EventArgs.Empty); };
            Box.TextChanged += delegate { Sync(); debounce.Stop(); debounce.Start(); };
            Box.GotFocus += delegate { Sync(); };
            Box.LostFocus += delegate { Sync(); };
            ThemeChanged();
        }

        public override string Text { get { return Box.Text; } set { Box.Text = value; } }
        public void ThemeChanged()
        {
            Box.BackColor = Theme.Cur.Field; Box.ForeColor = Theme.Cur.Text;
            hint.BackColor = Theme.Cur.Field; hint.ForeColor = Theme.Cur.Sub;
            Invalidate();
        }

        private void Sync() { hint.Visible = Box.Text.Length == 0 && !Box.Focused; Invalidate(); }
        protected override void Dispose(bool disposing) { if (disposing) debounce.Dispose(); base.Dispose(disposing); }

        protected override void OnLayout(LayoutEventArgs e)
        {
            int left = ShowIcon ? Theme.S(34) : Theme.S(10);
            Box.SetBounds(left, (Height - Box.Height) / 2, Width - left - Theme.S(10), Box.Height);
            hint.SetBounds(left, Theme.S(3), Width - left - Theme.S(10), Height - Theme.S(6));
            base.OnLayout(e);
        }

        protected override void OnMouseDown(MouseEventArgs e) { Box.Focus(); base.OnMouseDown(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : t.Win);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.Card(g, new RectangleF(0, 0, Width, Height), Theme.S(4), t.Field, t.CtlBorder);
            if (Box.Focused) using (Pen p = new Pen(t.Accent, Theme.S(2))) g.DrawLine(p, Theme.S(4), Height - Theme.S(1), Width - Theme.S(4), Height - Theme.S(1));
            int ic = Theme.S(16);
            if (ShowIcon) Icons.Draw(g, "search", new RectangleF(Theme.S(11), (Height - ic) / 2f, ic, ic), t.Sub, t.Sub);
        }
    }

    // Just an icon (in cards whose own painting can't be extended).
    internal sealed class IconBox : Control, IThemed
    {
        public string Icon = "warning";
        public bool Warning = true;
        public IconBox() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true); }
        public void ThemeChanged() { Invalidate(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent != null ? Parent.BackColor : Theme.Cur.Card);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Color c = Warning ? Theme.Warn : Theme.Accent;
            Icons.Draw(e.Graphics, Icon, new RectangleF(0, 0, Width, Height), c, c);
        }
    }

    // A themed question / message: heading, text, and up to three buttons.
    internal sealed class AskDialog : Form
    {
        private Font head;
        private readonly string icon;

        private AskDialog(string title, string heading, string text, string icon, string[] buttons, int primary)
        {
            this.icon = icon;
            Text = title;
            Font = new Font(Theme.FontName, Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            head = Theme.Semibold(Font, Font.SizeInPoints + 3f);
            int w = 480;
            Label h = new Label { Text = heading, Font = head, AutoSize = false };
            h.SetBounds(68, 20, w - 88, 28);
            Label body = new Label { Text = text, ForeColor = Theme.Sub, AutoSize = false };
            Size need = TextRenderer.MeasureText(text, Font, new Size(w - 88, 1000), TextFormatFlags.WordBreak);
            body.SetBounds(68, 54, w - 88, need.Height + 6);
            int by = body.Bottom + 24;
            ClientSize = new Size(w, by + 56);
            Panel foot = new Panel { BackColor = Theme.Cur.Card };
            foot.SetBounds(0, by, w, 56);
            int x = w - 20;
            for (int i = buttons.Length - 1; i >= 0; i--)
            {
                FluentButton b = new FluentButton { Text = buttons[i], Primary = i == primary, DialogResult = DialogResult.OK + 0 };
                int bw = Math.Max(96, TextRenderer.MeasureText(buttons[i], Font).Width + 36);
                x -= bw;
                b.SetBounds(x, 12, bw, 32);
                int idx = i;
                b.Click += delegate { Choice = idx; DialogResult = DialogResult.OK; };
                foot.Controls.Add(b);
                x -= 8;
                if (i == primary) AcceptButton = b;
                if (i == buttons.Length - 1) CancelButton = b;
            }
            Controls.AddRange(new Control[] { h, body, foot });
            Ui.Fit(this);
            foot.BackColor = Theme.IsDark ? Theme.Cur.Win : Theme.Cur.Page;
        }

        public int Choice = -1;

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Color c = icon == "warning" ? Theme.Warn : icon == "error" ? Theme.Bad : Theme.Accent;
            Icons.Draw(e.Graphics, icon, new RectangleF(Theme.S(24), Theme.S(22), Theme.S(28), Theme.S(28)), c, c);
        }

        protected override void Dispose(bool disposing) { if (disposing && head != null) head.Dispose(); base.Dispose(disposing); }

        // Returns the index of the button pressed; Esc / close = the last button.
        public static int Show(IWin32Window owner, string title, string heading, string text, string icon, int primary, params string[] buttons)
        {
            using (AskDialog d = new AskDialog(title, heading, text, icon, buttons, primary))
            {
                if (d.ShowDialog(owner) != DialogResult.OK) return buttons.Length - 1;
                return d.Choice < 0 ? buttons.Length - 1 : d.Choice;
            }
        }
    }
}
