// Step-by-step layout for the Backup, Restore and Copy pages: numbered cards stacked in a scrolling column, and a bar
// at the bottom that keeps the main button in view however small the page gets (a 1024 x 768 screen with the log open).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DriveCloner
{
    // One page: a scrolling column of StepCards and an action bar under it.
    internal sealed class TaskPage : Panel
    {
        public readonly StepColumn Body = new StepColumn();
        public readonly ActionBar Bar = new ActionBar();

        public TaskPage()
        {
            Dock = DockStyle.Fill;
            Bar.Dock = DockStyle.Bottom;
            Bar.Height = 60;   // unscaled: the window's DPI scaling (Ui.Fit) scales it
            Body.Dock = DockStyle.Fill;
            Controls.Add(Body);
            Controls.Add(Bar);
            Body.BringToFront();   // the bar docks first, the column takes what is left
        }

        public StepCard Add(StepCard c) { Body.Controls.Add(c); return c; }

        // Call after a text or a choice changed what a card shows.
        public void Relayout() { Body.PerformLayout(); Body.Invalidate(true); }
    }

    // Lays the cards out top to bottom at full width; scrolls when they do not fit.
    internal sealed class StepColumn : Panel
    {
        private bool busy;
        public StepColumn() { AutoScroll = true; DoubleBuffered = true; }

        protected override void OnLayout(LayoutEventArgs e)
        {
            if (busy) return;
            busy = true;
            try
            {
                // Lay out for the full width; if that is taller than the room, again for the width left next to the
                // scroll bar (cards wider than the view would bring a sideways scroll bar too).
                int total = Place(Width, false);
                if (total > Height) total = Place(Width - SystemInformation.VerticalScrollBarWidth, false);
                Place(total > Height ? Width - SystemInformation.VerticalScrollBarWidth : Width, true);
                Size want = new Size(0, total);
                if (AutoScrollMinSize != want) AutoScrollMinSize = want;
            }
            finally { busy = false; }
            base.OnLayout(e);   // ScrollableControl: shows or hides the scroll bar for the new height
        }

        // Arranges the visible cards for this outer width (moving them only when `apply`); returns the total height.
        private int Place(int outer, bool apply)
        {
            int pad = Theme.S(12), gap = Theme.S(10);
            int y = pad, scroll = AutoScrollPosition.Y;
            int w = Math.Max(Theme.S(300), outer - 2 * pad);
            foreach (Control c in Controls)
            {
                StepCard card = c as StepCard;
                if (card == null || !card.Visible) continue;
                int h = card.Arrange(w);
                if (apply) card.SetBounds(pad, y + scroll, w, h);
                y += h + gap;
            }
            return y - gap + pad;
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); PerformLayout(); }
    }

    // The strip under the cards: secondary buttons on the left, the main one on the right.
    internal sealed class ActionBar : Panel, IThemed
    {
        public readonly List<Control> LeftSide = new List<Control>(), RightSide = new List<Control>();
        private readonly Dictionary<Control, int> widths = new Dictionary<Control, int>();   // unscaled px

        public ActionBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Cur.Page;
        }

        public void ThemeChanged() { BackColor = Theme.Cur.Page; Invalidate(); }

        // Widths are unscaled px: the bar scales them itself, so the window's DPI scaling cannot apply twice.
        public void AddLeft(Control c, int width) { widths[c] = width; LeftSide.Add(c); Controls.Add(c); }
        public void AddRight(Control c, int width) { widths[c] = width; RightSide.Add(c); Controls.Add(c); }

        protected override void OnLayout(LayoutEventArgs e)
        {
            int pad = Theme.S(12), gap = Theme.S(8), h = Theme.S(32), top = (Height - h) / 2 + Theme.S(2);
            int x = pad;
            foreach (Control c in LeftSide)
            {
                if (!c.Visible) continue;
                int w = Theme.S(widths[c]);
                c.SetBounds(x, top, w, h);
                x += w + gap;
            }
            int r = Width - pad;
            for (int i = RightSide.Count - 1; i >= 0; i--)
            {
                Control c = RightSide[i];
                if (!c.Visible) continue;
                r -= Theme.S(widths[c]);
                c.SetBounds(r, top, Theme.S(widths[c]), h);
                r -= gap;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(BackColor)) e.Graphics.FillRectangle(b, ClientRectangle);
            using (Pen p = new Pen(Theme.Cur.Line)) e.Graphics.DrawLine(p, 0, 0, Width, 0);
        }
    }

    // A card with a step number (a tick once the step is filled in), a title, an optional line under it, and
    // whatever controls the page puts in it. Arrange (set by the page) places those controls and returns the height.
    internal sealed class StepCard : Panel, IThemed
    {
        public int Number;
        public string Title, Note;
        public bool NoteWarns;   // the line under the title is a warning ("everything on this drive will be erased")
        public Func<StepCard, int, int, int> Arranger;   // (card, width, top of the content) -> card height
        private bool done;
        private Font titleFont;

        public StepCard(int number, string title, string note)
        {
            Number = number; Title = title; Note = note;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Cur.Card;
        }

        public bool Done { get { return done; } set { if (done != value) { done = value; Invalidate(); } } }

        public void ThemeChanged() { BackColor = Theme.Cur.Card; Invalidate(); }

        protected override void OnFontChanged(EventArgs e) { titleFont = null; base.OnFontChanged(e); }

        private Font TitleFont { get { if (titleFont == null) titleFont = Theme.Semibold(Font, Font.SizeInPoints + 1.5f); return titleFont; } }

        // Children paint their own background in the card colour, whatever the theme pass gives them.
        protected override void OnControlAdded(ControlEventArgs e)
        {
            base.OnControlAdded(e);
            Control c = e.Control;
            if (c is TextBoxBase || c is ComboBox || c is Button) return;
            c.BackColorChanged += delegate { if (c.BackColor != Theme.Cur.Card) c.BackColor = Theme.Cur.Card; };
            c.BackColor = Theme.Cur.Card;
        }

        public int HeaderHeight
        {
            get
            {
                int h = Theme.S(16) + TitleFont.Height;
                if (!string.IsNullOrEmpty(Note)) h += Theme.S(2) + Font.Height;
                return h + Theme.S(12);
            }
        }

        public int Arrange(int width)
        {
            int top = HeaderHeight;
            return Arranger == null ? top : Arranger(this, width, top);
        }

        // When something inside is shown or hidden, the column has to move the cards under this one.
        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (Parent != null && e.AffectedControl != this) Parent.PerformLayout();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(Parent != null ? Parent.BackColor : t.Page)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.Card(g, new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), Theme.S(8), t.Card, t.Line);

            // Step marker: a ring with the number, or a filled accent circle with a tick when the step is done.
            float d = Theme.S(24), x = Theme.S(16), y = Theme.S(14) + (TitleFont.Height - d) / 2f;
            RectangleF m = new RectangleF(x, y, d, d);
            if (done)
            {
                using (SolidBrush b = new SolidBrush(t.Accent)) g.FillEllipse(b, m);
                using (Pen pen = new Pen(t.OnAccent, Math.Max(1.6f, d * 0.09f)))
                {
                    pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                    g.DrawLines(pen, new PointF[] { new PointF(x + d * 0.29f, y + d * 0.52f), new PointF(x + d * 0.44f, y + d * 0.66f), new PointF(x + d * 0.72f, y + d * 0.36f) });
                }
            }
            else
            {
                using (Pen pen = new Pen(t.CtlBorder, Math.Max(1f, Theme.S(1)))) g.DrawEllipse(pen, RectangleF.Inflate(m, -0.5f, -0.5f));
                TextRenderer.DrawText(g, Number.ToString(), Font, Rectangle.Round(m), t.Sub,
                                      TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }

            int tx = (int)(x + d + Theme.S(12));
            Rectangle tr = new Rectangle(tx, Theme.S(14), Width - tx - Theme.S(16), TitleFont.Height);
            TextRenderer.DrawText(g, Title, TitleFont, tr, t.Text, TextFormatFlags.Left | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            if (!string.IsNullOrEmpty(Note))
            {
                Rectangle nr = new Rectangle(tx, tr.Bottom + Theme.S(2), tr.Width, Font.Height);
                if (NoteWarns)
                {
                    float ic = Theme.S(14);
                    Icons.Draw(g, "warning", new RectangleF(tx, nr.Y + (nr.Height - ic) / 2f, ic, ic), t.Warn, t.Warn);
                    nr.X += (int)ic + Theme.S(6); nr.Width -= (int)ic + Theme.S(6);
                }
                TextRenderer.DrawText(g, Note, Font, nr, NoteWarns ? t.Warn : t.Sub, TextFormatFlags.Left | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            }
        }

        protected override void OnPaint(PaintEventArgs e) { }

        // Left edge of the content: lined up with the title, not the step marker.
        public int ContentLeft { get { return Theme.S(16) + Theme.S(24) + Theme.S(12); } }
    }

    // A radio button drawn as a choice tile (Windows 11 Settings style): icon, name, one or two lines on what it does;
    // the picked one gets an accent border. It is still a real RadioButton, so grouping and the keyboard work as before.
    internal sealed class ChoiceRadio : RadioButton, IThemed
    {
        public string Icon = "disk", Description = "";
        private bool hover;
        private Font titleFont;

        public ChoiceRadio()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void ThemeChanged() { Invalidate(); }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnCheckedChanged(EventArgs e) { Invalidate(); base.OnCheckedChanged(e); }
        protected override void OnFontChanged(EventArgs e) { titleFont = null; base.OnFontChanged(e); }

        private Font TitleFont { get { if (titleFont == null) titleFont = Theme.Semibold(Font); return titleFont; } }

        // Height that fits the name and the description at this width.
        public int Measure(int width)
        {
            int pad = Theme.S(12);
            Size s = TextRenderer.MeasureText(Description, Font, new Size(width - 2 * pad, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
            return pad + Math.Max(TitleFont.Height, Theme.S(20)) + Theme.S(4) + s.Height + pad;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(Parent != null ? Parent.BackColor : t.Card)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool on = Checked;
            RectangleF r = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            Color fill = on ? (Theme.IsDark ? Color.FromArgb(24, t.Accent) : Color.FromArgb(12, t.Accent)) : hover ? t.CtlHover : t.Ctl;
            Color edge = !Enabled ? t.Line : on ? t.Accent : hover ? t.Sub : t.CtlBorder;
            Theme.Card(g, r, Theme.S(6), Blend(t.Card, fill), edge);
            if (on) using (GraphicsPath p = Theme.Round(RectangleF.Inflate(r, -1f, -1f), Theme.S(5))) using (Pen pen = new Pen(t.Accent)) g.DrawPath(pen, p);

            // First line: icon, name, and a small radio dot on the right so it still reads as "pick one".
            int pad = Theme.S(12), lineH = Math.Max(TitleFont.Height, Theme.S(20));
            float ic = Theme.S(18);
            Icons.Draw(g, Icon, new RectangleF(pad, pad + (lineH - ic) / 2f, ic, ic), Enabled ? (on ? t.Accent : t.Sub) : t.Disabled, t.Line);
            float d = Theme.S(16);
            RectangleF dot = new RectangleF(Width - pad - d, pad + (lineH - d) / 2f, d, d);
            if (on)
            {
                using (SolidBrush b = new SolidBrush(Enabled ? t.Accent : t.Disabled)) g.FillEllipse(b, dot);
                using (SolidBrush b = new SolidBrush(t.OnAccent)) g.FillEllipse(b, RectangleF.Inflate(dot, -d * 0.28f, -d * 0.28f));
            }
            else
            {
                using (SolidBrush b = new SolidBrush(t.Field)) g.FillEllipse(b, dot);
                using (Pen pen = new Pen(hover ? t.Text : t.Sub)) g.DrawEllipse(pen, dot);
            }
            int tx = pad + (int)ic + Theme.S(8);
            Rectangle tr = new Rectangle(tx, pad, (int)dot.X - Theme.S(6) - tx, lineH);
            TextFormatFlags one = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
            if (!Focused || !ShowKeyboardCues) one |= TextFormatFlags.HidePrefix;
            TextRenderer.DrawText(g, Text, TitleFont, tr, Enabled ? t.Text : t.Disabled, one);
            Rectangle dr = new Rectangle(pad, tr.Bottom + Theme.S(4), Width - 2 * pad, Height - tr.Bottom - Theme.S(4));
            TextRenderer.DrawText(g, Description, Font, dr, Enabled ? t.Sub : t.Disabled, TextFormatFlags.Left | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
            if (Focused && ShowFocusCues)
                using (GraphicsPath p = Theme.Round(RectangleF.Inflate(r, -3.5f, -3.5f), Theme.S(4)))
                using (Pen pen = new Pen(t.Text) { DashStyle = DashStyle.Dot }) g.DrawPath(pen, p);
        }

        private static Color Blend(Color under, Color over)
        {
            float a = over.A / 255f;
            return Color.FromArgb((int)(under.R + (over.R - under.R) * a), (int)(under.G + (over.G - under.G) * a), (int)(under.B + (over.B - under.B) * a));
        }
    }

    // Small helpers the pages use to place controls inside a card.
    internal static class CardLayout
    {
        // Height of a wrapping label at this width (at least one line).
        public static int TextHeight(Control l, int width)
        {
            string s = string.IsNullOrEmpty(l.Text) ? " " : l.Text;
            Size sz = TextRenderer.MeasureText(s, l.Font, new Size(Math.Max(10, width), 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
            return Math.Max(l.Font.Height, sz.Height) + Theme.S(2);
        }
    }
}
