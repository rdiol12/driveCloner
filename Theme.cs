using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DriveCloner
{
    // The app's Windows 11-style look: one palette per theme (light / dark), applied to every window, plus the small
    // custom-drawn controls that standard WinForms cannot restyle (buttons, combo boxes, the progress bar).
    // Everything is drawn with GDI+ - no icon fonts or images - so it looks the same inside WinPE, which has neither
    // the Segoe icon fonts nor (usually) visual styles.
    internal sealed class Palette
    {
        public Color Win, Page, Card, Line, Text, Sub, Accent, OnAccent, NavSel, NavHover, Ctl, CtlHover, CtlDown, CtlBorder,
                     Field, Ok, Bad, Warn, Track, Free, Disabled;
    }

    internal interface IThemed { void ThemeChanged(); }

    internal static class Theme
    {
        private static Color C(int rgb) { return Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255); }

        public static readonly Palette Light = new Palette
        {
            Win = C(0xF3F3F3), Page = C(0xFAFAFA), Card = C(0xFFFFFF), Line = C(0xE5E5E5), Text = C(0x1A1A1A), Sub = C(0x5C5C5C),
            Accent = C(0x005FB8), OnAccent = C(0xFFFFFF), NavSel = C(0xE4E4E4), NavHover = C(0xEBEBEB), Ctl = C(0xFBFBFB),
            CtlHover = C(0xF0F0F0), CtlDown = C(0xE6E6E6), CtlBorder = C(0xCFCFCF), Field = C(0xFFFFFF), Ok = C(0x0F7B0F),
            Bad = C(0xC42B1C), Warn = C(0x9D5D00), Track = C(0xDCDCDC), Free = C(0xE4E4E4), Disabled = C(0xA0A0A0)
        };

        public static readonly Palette Dark = new Palette
        {
            Win = C(0x202020), Page = C(0x272727), Card = C(0x2F2F2F), Line = C(0x3D3D3D), Text = C(0xFFFFFF), Sub = C(0xC8C8C8),
            Accent = C(0x60CDFF), OnAccent = C(0x00263A), NavSel = C(0x343434), NavHover = C(0x2B2B2B), Ctl = C(0x373737),
            CtlHover = C(0x414141), CtlDown = C(0x2E2E2E), CtlBorder = C(0x505050), Field = C(0x1E1E1E), Ok = C(0x6CCB5F),
            Bad = C(0xFF99A4), Warn = C(0xFCE100), Track = C(0x484848), Free = C(0x414141), Disabled = C(0x7C7C7C)
        };

        private static Palette cur;
        public static Palette Cur { get { if (cur == null) cur = InitialDark() ? Dark : Light; return cur; } }
        public static bool IsDark { get { return Cur == Dark; } }

        // Shortcuts for the colours code assigns at run time (status texts and the like).
        public static Color Text { get { return Cur.Text; } }
        public static Color Sub { get { return Cur.Sub; } }
        public static Color Ok { get { return Cur.Ok; } }
        public static Color Bad { get { return Cur.Bad; } }
        public static Color Warn { get { return Cur.Warn; } }
        public static Color Field { get { return Cur.Field; } }
        public static Color Accent { get { return Cur.Accent; } }

        private static float scale;
        public static int S(float px) { if (scale <= 0f) scale = Ui.Factor(); return (int)Math.Round(px * scale); }

        // The user's saved choice wins; else the rescue USB starts dark and a normal Windows follows its app theme.
        private static bool InitialDark()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software\\DriveCloner"))
                {
                    string v = k == null ? null : k.GetValue("Theme") as string;
                    if (v == "dark") return true;
                    if (v == "light") return false;
                }
            }
            catch (Exception) { }
            if (WinPeBuilder.IsWinPe()) return true;
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                           "Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize"))
                {
                    object v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    if (v is int) return (int)v == 0;
                }
            }
            catch (Exception) { }
            return false;
        }

        public static void Toggle()
        {
            cur = IsDark ? Light : Dark;
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey("Software\\DriveCloner"))
                    k.SetValue("Theme", IsDark ? "dark" : "light");
            }
            catch (Exception) { }
            foreach (Form f in new List<Form>(AsList(Application.OpenForms))) Apply(f);
        }

        private static IEnumerable<Form> AsList(FormCollection forms) { foreach (Form f in forms) yield return f; }

        // ---- applying the palette to a window -------------------------------------------------------------------

        public static void Apply(Form form)
        {
            if (form == null) return;
            try
            {
                form.BackColor = Cur.Win;
                form.ForeColor = Cur.Text;
                foreach (Control c in form.Controls) ApplyTo(c, Cur.Win);
                TitleBar(form);
                form.Invalidate(true);
            }
            catch (Exception) { }   // a look must never break a rescue tool
        }

        private static Color MapFore(Color c)
        {
            Palette[] both = { Light, Dark };
            foreach (Palette p in both)
            {
                if (c == p.Text) return Cur.Text;
                if (c == p.Sub) return Cur.Sub;
                if (c == p.Ok) return Cur.Ok;
                if (c == p.Bad) return Cur.Bad;
                if (c == p.Warn) return Cur.Warn;
                if (c == p.Accent) return Cur.Accent;
            }
            if (c.IsSystemColor) return c == SystemColors.GrayText ? Cur.Sub : Cur.Text;
            return c;
        }

        private static void ApplyTo(Control c, Color parentBack)
        {
            Color back = parentBack;
            IThemed themed = c as IThemed;
            if (c is TabPage)
            {
                ((TabPage)c).UseVisualStyleBackColor = false;
                c.BackColor = back = Cur.Page;
                c.ForeColor = Cur.Text;
            }
            else if (c is TextBoxBase)
            {
                TextBoxBase t = (TextBoxBase)c;
                t.BackColor = t.BorderStyle == BorderStyle.None ? back : Cur.Field;   // borderless = text shown like a label
                t.ForeColor = Cur.Text;
                if (t.BorderStyle == BorderStyle.Fixed3D) t.BorderStyle = BorderStyle.FixedSingle;
                Scrollbars(c);
            }
            else if (c is ComboBox)
            {
                ((ComboBox)c).FlatStyle = FlatStyle.Flat;
                c.BackColor = Cur.Field; c.ForeColor = Cur.Text;
            }
            else if (c is ListView || c is ListBox || c is TreeView || c is NumericUpDown)
            {
                c.BackColor = Cur.Field; c.ForeColor = Cur.Text;
                Scrollbars(c);
            }
            else if (c is LinkLabel)
            {
                LinkLabel l = (LinkLabel)c;
                l.LinkColor = Cur.Accent; l.ActiveLinkColor = Cur.Text; l.VisitedLinkColor = Cur.Accent;
                l.DisabledLinkColor = Cur.Disabled;
                l.BackColor = back;
            }
            else if (c is ButtonBase || c is Label)
            {
                c.ForeColor = MapFore(c.ForeColor);
                if (!(c is Button)) c.BackColor = back;
            }
            else if (themed == null)
            {
                c.BackColor = back; c.ForeColor = Cur.Text;   // panels, group boxes, tab control
            }
            if (themed != null) themed.ThemeChanged();
            if (c is NumericUpDown) return;   // its inner edit box follows the control's own colours
            foreach (Control child in c.Controls) ApplyTo(child, back);
        }

        // ---- native niceties, all optional -----------------------------------------------------------------------

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);

        private static void WhenHandle(Control c, Action<IntPtr> act)
        {
            if (c.IsHandleCreated) { try { act(c.Handle); } catch (Exception) { } }
            else
            {
                EventHandler h = null;
                h = delegate { c.HandleCreated -= h; try { act(c.Handle); } catch (Exception) { } };
                c.HandleCreated += h;
            }
        }

        // Dark caption on Windows 10 20H1+ / 11. Does nothing where DWM is missing (WinPE).
        private static void TitleBar(Form f)
        {
            bool dark = IsDark;
            WhenHandle(f, delegate(IntPtr h)
            {
                int on = dark ? 1 : 0;
                if (DwmSetWindowAttribute(h, 20, ref on, 4) != 0) DwmSetWindowAttribute(h, 19, ref on, 4);
            });
        }

        // Rounded corners for a borderless pop-up on Windows 11 (ignored elsewhere).
        public static void RoundCorners(Form f)
        {
            WhenHandle(f, delegate(IntPtr h) { int round = 2; DwmSetWindowAttribute(h, 33, ref round, 4); });
        }

        private static void Scrollbars(Control c)
        {
            bool dark = IsDark;
            WhenHandle(c, delegate(IntPtr h) { SetWindowTheme(h, dark ? "DarkMode_Explorer" : "Explorer", null); });
        }

        // ---- drawing helpers -------------------------------------------------------------------------------------

        public static GraphicsPath Round(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = Math.Max(0.1f, Math.Min(radius * 2f, Math.Min(r.Width, r.Height)));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void FillRound(Graphics g, Color fill, RectangleF r, float radius)
        {
            using (GraphicsPath p = Round(r, radius)) using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);
        }

        public static void Card(Graphics g, RectangleF r, float radius, Color fill, Color border)
        {
            r = new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f);
            using (GraphicsPath p = Round(r, radius))
            {
                using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);
                using (Pen pen = new Pen(border)) g.DrawPath(pen, p);
            }
        }

        // The family for all regular text. WinPE ships every Segoe UI face except the regular one (segoeui.ttf), so
        // Windows draws "Segoe UI" text with the italic face. On the rescue USB, PrepareFonts() loads the regular face
        // from a Windows found on the PC's drives; failing that, text uses Segoe UI Semilight, which WinPE has.
        public static string FontName = "Segoe UI";

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        private static extern int AddFontResourceEx(string file, uint flags, IntPtr reserved);

        // Call once at start, before any window or font is made.
        public static void PrepareFonts()
        {
            try
            {
                if (!WinPeBuilder.IsWinPe()) return;
                // Copied into WinPE's own (RAM) font folder, so the PC's drive is not kept open and stays free to
                // be backed up, restored or repartitioned.
                string own = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "segoeui.ttf");
                if (!System.IO.File.Exists(own))
                    foreach (System.IO.DriveInfo d in System.IO.DriveInfo.GetDrives())
                    {
                        try
                        {
                            if (d.DriveType != System.IO.DriveType.Fixed || !d.IsReady) continue;
                            string f = System.IO.Path.Combine(d.RootDirectory.FullName, @"Windows\Fonts\segoeui.ttf");
                            if (!System.IO.File.Exists(f)) continue;
                            System.IO.File.Copy(f, own, false);
                            break;
                        }
                        catch (Exception) { }
                    }
                if (System.IO.File.Exists(own) && AddFontResourceEx(own, 0, IntPtr.Zero) > 0) return;
                FontName = "Segoe UI Semilight";
            }
            catch (Exception) { }
        }

        // Windows 11 headings are Segoe UI Semibold, not Bold. Full Windows has it; where it is missing (some WinPE builds)
        // this falls back to Bold of the same family.
        private static int semiboldState;   // 0 = not checked, 1 = installed, 2 = missing
        public static Font Semibold(Font basis, float sizePt)
        {
            if (semiboldState == 0)
            {
                semiboldState = 2;
                try
                {
                    using (System.Drawing.Text.InstalledFontCollection fc = new System.Drawing.Text.InstalledFontCollection())
                        foreach (FontFamily ff in fc.Families) if (ff.Name == "Segoe UI Semibold") { semiboldState = 1; break; }
                }
                catch (Exception) { }
            }
            if (semiboldState == 1 && (basis.FontFamily.Name == "Segoe UI" || basis.FontFamily.Name == "Segoe UI Semilight")) return new Font("Segoe UI Semibold", sizePt, FontStyle.Regular);
            return new Font(basis.FontFamily, sizePt, FontStyle.Bold);
        }
        public static Font Semibold(Font basis) { return Semibold(basis, basis.SizeInPoints); }

        public static void Write(Graphics g, string s, Font f, Color c, Rectangle r, bool wrap)
        {
            TextFormatFlags fl = TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding |
                                 (wrap ? TextFormatFlags.WordBreak : TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, s ?? "", f, r, c, fl);
        }
    }

    // Line icons drawn in a 24x24 design box. Names are the ones NavPanel / HomeView / the network button use.
    internal static class Icons
    {
        public static readonly Color Blue = Color.FromArgb(0, 120, 212), Green = Color.FromArgb(15, 123, 15),
            Orange = Color.FromArgb(194, 87, 12), Purple = Color.FromArgb(122, 63, 196), Teal = Color.FromArgb(14, 122, 134),
            Pink = Color.FromArgb(181, 51, 138), Slate = Color.FromArgb(84, 96, 110), Red = Color.FromArgb(164, 38, 44);

        public static int TileStyle = 1;   // 0 = glyph only, 1 = accent glyph on a neutral square, 2 = soft tint of the category colour

        // An icon "tile" the Windows 11 way: a Fluent outline icon, no saturated blocks with white glyphs. TileStyle picks
        // how much colour it gets; `fill` (the old tile colour) is only used by style 2.
        public static void Tile(Graphics g, string icon, Color fill, RectangleF r, float radius)
        {
            SmoothingMode old = g.SmoothingMode; g.SmoothingMode = SmoothingMode.AntiAlias;
            Palette t = Theme.Cur;
            Color glyph = Ink(fill);
            float inset = r.Width * (TileStyle == 0 ? 0.12f : 0.24f);
            if (TileStyle == 1) { glyph = t.Accent; Theme.Card(g, r, Math.Min(radius, Theme.S(6)), t.Ctl, t.Line); }
            else if (TileStyle == 2)
                Theme.FillRound(g, Color.FromArgb(Theme.IsDark ? 46 : 28, fill), r, Math.Min(radius, Theme.S(6)));
            else glyph = t.Text;
            Draw(g, icon, RectangleF.Inflate(r, -inset, -inset), glyph, glyph);
            g.SmoothingMode = old;
        }

        // The category colour, toned for text-like use on the current theme (readable, not neon).
        public static Color Ink(Color c)
        {
            if (!Theme.IsDark) return c;
            return Color.FromArgb(255, (c.R + 2 * 235) / 3, (c.G + 2 * 235) / 3, (c.B + 2 * 235) / 3);
        }

        // The Fluent icon (see FluentIcons.cs); the older hand-drawn shapes below are only a fallback for unknown names.
        // Wi-Fi: "wifi0".."wifi3" draw all arcs in `dim`, then the arcs up to the signal level in `color`.
        public static void Draw(Graphics g, string icon, RectangleF box, Color color, Color dim)
        {
            if (icon != null && icon.StartsWith("wifi") && icon.Length == 5)
            {
                int level = icon[4] - '0';
                FluentIcons.Fill(g, "wifi3", box, level >= 3 ? color : dim);
                if (level >= 1 && level < 3) FluentIcons.Fill(g, "wifi" + level, box, color);
                return;
            }
            if (icon != null && FluentIcons.Fill(g, icon, box, color)) return;
            DrawLegacy(g, icon, box, color, dim);
        }

        private static void DrawLegacy(Graphics g, string icon, RectangleF box, Color color, Color dim)
        {
            SmoothingMode old = g.SmoothingMode; g.SmoothingMode = SmoothingMode.AntiAlias;
            float u = box.Width / 24f, x = box.X, y = box.Y;
            using (Pen p = new Pen(color, Math.Max(1.2f, 2f * u)))
            using (SolidBrush b = new SolidBrush(color))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                Func<float, float, PointF> P = delegate(float a, float c) { return new PointF(x + a * u, y + c * u); };
                Action<float, float, float, float> RR = delegate(float a, float c, float w, float h)
                {
                    using (GraphicsPath path = Theme.Round(new RectangleF(x + a * u, y + c * u, w * u, h * u), 2f * u)) g.DrawPath(p, path);
                };
                switch (icon)
                {
                    case "home":
                        g.DrawPolygon(p, new PointF[] { P(4, 11), P(12, 4), P(20, 11), P(20, 20), P(15, 20), P(15, 14), P(9, 14), P(9, 20), P(4, 20) });
                        break;
                    case "backup":
                        g.DrawLine(p, P(12, 4), P(12, 15)); g.DrawLines(p, new PointF[] { P(7.5f, 10.5f), P(12, 15), P(16.5f, 10.5f) });
                        g.DrawLine(p, P(4, 20), P(20, 20));
                        break;
                    case "restore":
                        g.DrawLine(p, P(12, 16), P(12, 5)); g.DrawLines(p, new PointF[] { P(7.5f, 9.5f), P(12, 5), P(16.5f, 9.5f) });
                        g.DrawLine(p, P(4, 20), P(20, 20));
                        break;
                    case "clone":
                        RR(3, 6, 7, 12); RR(14, 6, 7, 12); g.DrawLine(p, P(10, 12), P(14, 12));
                        break;
                    case "vm":
                        RR(3, 4, 18, 12); g.DrawLine(p, P(8, 20), P(16, 20)); g.DrawLine(p, P(12, 16), P(12, 20));
                        break;
                    case "usb":
                        RR(8, 9, 8, 12); g.DrawLines(p, new PointF[] { P(10, 9), P(10, 4), P(14, 4), P(14, 9) });
                        break;
                    case "tools":
                        g.DrawLine(p, P(4, 6), P(20, 6)); g.DrawLine(p, P(4, 12), P(20, 12)); g.DrawLine(p, P(4, 18), P(20, 18));
                        g.FillEllipse(b, x + 7 * u, y + 3.5f * u, 5 * u, 5 * u); g.FillEllipse(b, x + 13 * u, y + 9.5f * u, 5 * u, 5 * u);
                        g.FillEllipse(b, x + 6 * u, y + 15.5f * u, 5 * u, 5 * u);
                        break;
                    case "user":
                        g.DrawEllipse(p, x + 8 * u, y + 4 * u, 8 * u, 8 * u); g.DrawArc(p, x + 4 * u, y + 14 * u, 16 * u, 14 * u, 180, 180);
                        break;
                    case "disk":
                        RR(3, 6, 18, 12); g.FillEllipse(b, x + 15.5f * u, y + 10.5f * u, 3 * u, 3 * u);
                        break;
                    case "ram":   // a memory stick: board, chips, contact pins
                        RR(2, 7, 20, 9); g.FillRectangle(b, x + 5 * u, y + 9.5f * u, 3 * u, 4 * u); g.FillRectangle(b, x + 10.5f * u, y + 9.5f * u, 3 * u, 4 * u);
                        g.FillRectangle(b, x + 16 * u, y + 9.5f * u, 3 * u, 4 * u);
                        for (int i = 0; i < 5; i++) g.DrawLine(p, P(4.5f + i * 3.75f, 16), P(4.5f + i * 3.75f, 19));
                        break;
                    case "ethernet":
                        RR(3, 3, 18, 11); g.DrawLine(p, P(12, 14), P(12, 19)); g.DrawLine(p, P(7, 20), P(17, 20));
                        g.DrawLines(p, new PointF[] { P(9, 6.5f), P(9, 10), P(15, 10), P(15, 6.5f) });
                        break;
                    case "clock":
                        g.DrawEllipse(p, x + 3.5f * u, y + 3.5f * u, 17 * u, 17 * u);
                        g.DrawLines(p, new PointF[] { P(12, 7.5f), P(12, 12), P(15.5f, 14) });
                        break;
                    case "apps":      // 2 x 2 tiles: "All tools"
                        RR(4, 4, 7, 7); RR(13, 4, 7, 7); RR(4, 13, 7, 7); RR(13, 13, 7, 7);
                        break;
                    case "chip":      // drivers
                        RR(6, 6, 12, 12);
                        for (int i = 0; i < 3; i++)
                        {
                            float k = 9 + i * 3;
                            g.DrawLine(p, P(k, 3), P(k, 6)); g.DrawLine(p, P(k, 18), P(k, 21));
                            g.DrawLine(p, P(3, k), P(6, k)); g.DrawLine(p, P(18, k), P(21, k));
                        }
                        break;
                    case "shield":    // Smart App Control / security
                        g.DrawPolygon(p, new PointF[] { P(12, 3), P(20, 6), P(19, 13), P(12, 21), P(5, 13), P(4, 6) });
                        g.DrawLines(p, new PointF[] { P(8.5f, 12), P(11, 14.5f), P(15.5f, 9.5f) });
                        break;
                    case "search":
                        g.DrawEllipse(p, x + 4 * u, y + 4 * u, 11 * u, 11 * u); g.DrawLine(p, P(13.5f, 13.5f), P(20, 20));
                        break;
                    case "theme":
                        g.DrawEllipse(p, x + 4 * u, y + 4 * u, 16 * u, 16 * u); g.FillPie(b, x + 4 * u, y + 4 * u, 16 * u, 16 * u, 90, 180);
                        break;
                    case "wifi0": case "wifi1": case "wifi2": case "wifi3":
                    {
                        int level = icon[4] - '0';
                        using (Pen off = new Pen(dim, p.Width))
                        using (SolidBrush offB = new SolidBrush(dim))
                        {
                            off.StartCap = LineCap.Round; off.EndCap = LineCap.Round;
                            float cx = 12, cy = 19.5f;
                            float[] radii = { 5.5f, 10.5f, 15.5f };
                            for (int i = 0; i < 3; i++)
                                g.DrawArc(level > i ? p : off, x + (cx - radii[i]) * u, y + (cy - radii[i]) * u, 2 * radii[i] * u, 2 * radii[i] * u, 228, 84);
                            g.FillEllipse(level > 0 ? b : offB, x + (cx - 1.6f) * u, y + (cy - 1.6f) * u, 3.2f * u, 3.2f * u);
                        }
                        break;
                    }
                }
            }
            g.SmoothingMode = old;
        }

        // Small round status mark in the icon's bottom-right corner: '!' (attention) or 'x' (not working).
        public static void Badge(Graphics g, RectangleF iconBox, char kind, Color fill, Color back)
        {
            SmoothingMode old = g.SmoothingMode; g.SmoothingMode = SmoothingMode.AntiAlias;
            float d = iconBox.Width * 0.58f;
            RectangleF r = new RectangleF(iconBox.Right - d * 0.72f, iconBox.Bottom - d * 0.72f, d, d);
            using (SolidBrush b = new SolidBrush(back)) g.FillEllipse(b, RectangleF.Inflate(r, d * 0.14f, d * 0.14f));
            using (SolidBrush b = new SolidBrush(fill)) g.FillEllipse(b, r);
            using (Pen p = new Pen(back, Math.Max(1.2f, d * 0.15f)))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                float cx = r.X + d / 2f, cy = r.Y + d / 2f, k = d * 0.2f;
                if (kind == 'x') { g.DrawLine(p, cx - k, cy - k, cx + k, cy + k); g.DrawLine(p, cx - k, cy + k, cx + k, cy - k); }
                else { g.DrawLine(p, cx, cy - k * 1.3f, cx, cy + k * 0.2f); g.DrawLine(p, cx, cy + k * 1.25f, cx, cy + k * 1.3f); }
            }
            g.SmoothingMode = old;
        }
    }

    // Rounded Windows 11-style push button. `Primary` gives the accent-filled "do it" look.
    internal sealed class FluentButton : Button, IThemed
    {
        public bool Primary;
        private bool hover, down;

        public void ThemeChanged() { Invalidate(); }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(Parent != null ? Parent.BackColor : t.Win)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color fill, border, text;
            if (!Enabled) { fill = t.Ctl; border = t.Line; text = t.Disabled; }
            else if (Primary) { fill = down ? ControlPaint.Dark(t.Accent, 0.08f) : hover ? ControlPaint.Light(t.Accent, 0.25f) : t.Accent; border = fill; text = t.OnAccent; }
            else { fill = down ? t.CtlDown : hover ? t.CtlHover : t.Ctl; border = t.CtlBorder; text = t.Text; }
            RectangleF r = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float rad = Theme.S(4);
            using (GraphicsPath p = Theme.Round(r, rad))
            {
                using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);
                using (Pen pen = new Pen(border)) g.DrawPath(pen, p);
            }
            if (Focused && ShowFocusCues)
                using (GraphicsPath p = Theme.Round(RectangleF.Inflate(r, -2.5f, -2.5f), rad))
                using (Pen pen = new Pen(Primary ? t.OnAccent : t.Text) { DashStyle = DashStyle.Dot }) g.DrawPath(pen, p);
            TextFormatFlags fl = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak;
            if (!ShowKeyboardCues) fl |= TextFormatFlags.HidePrefix;
            Rectangle tr = Rectangle.Inflate(ClientRectangle, -Theme.S(4), -1);
            TextRenderer.DrawText(g, Text, Font, tr, text, fl);
        }
    }

    // Check boxes and radio buttons with a theme-coloured glyph (the stock ones stay white in dark mode and look
    // like Windows 95 inside WinPE, which has no visual styles).
    internal static class GlyphPaint
    {
        public static void Draw(ButtonBase c, PaintEventArgs e, bool isChecked, bool radio, bool hover)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(c.Parent != null ? c.Parent.BackColor : t.Page)) g.FillRectangle(b, c.ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float d = Math.Min(Theme.S(16), c.Height - 2);
            RectangleF box = new RectangleF(1.5f, (c.Height - d) / 2f, d - 1f, d - 1f);
            Color on = c.Enabled ? t.Accent : t.Disabled, edge = c.Enabled ? (hover ? t.Text : t.Sub) : t.Disabled;
            using (GraphicsPath p = radio ? Ellipse(box) : Theme.Round(box, Theme.S(3)))
            {
                if (isChecked) { using (SolidBrush b = new SolidBrush(on)) g.FillPath(b, p); }
                else
                {
                    using (SolidBrush b = new SolidBrush(t.Field)) g.FillPath(b, p);
                    using (Pen pen = new Pen(edge)) g.DrawPath(pen, p);
                }
            }
            if (isChecked && radio)
                using (SolidBrush b = new SolidBrush(t.OnAccent)) g.FillEllipse(b, RectangleF.Inflate(box, -d * 0.28f, -d * 0.28f));
            else if (isChecked)
                using (Pen pen = new Pen(t.OnAccent, Math.Max(1.5f, d * 0.12f)))
                {
                    pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                    g.DrawLines(pen, new PointF[] { new PointF(box.X + d * 0.22f, box.Y + d * 0.5f), new PointF(box.X + d * 0.41f, box.Y + d * 0.68f), new PointF(box.X + d * 0.74f, box.Y + d * 0.28f) });
                }
            Rectangle tr = new Rectangle((int)d + Theme.S(4), 0, c.Width - (int)d - Theme.S(4), c.Height);
            // One line (cut with "..." if too long) unless the control was made tall enough for two.
            bool multi = c.Height >= c.Font.Height * 2;
            TextFormatFlags fl = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
                                 (multi ? TextFormatFlags.WordBreak : TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            if (!c.Focused) fl |= TextFormatFlags.HidePrefix;
            Color text = !c.Enabled ? t.Disabled : c.ForeColor;
            TextRenderer.DrawText(g, c.Text, c.Font, tr, text, fl);
            if (c.Focused)
            {
                Size ts = TextRenderer.MeasureText(g, c.Text, c.Font, tr.Size, fl);
                Rectangle fr = new Rectangle(tr.X - 2, Math.Max(0, (c.Height - ts.Height) / 2 - 1), Math.Min(tr.Width, ts.Width + 4), Math.Min(c.Height - 1, ts.Height + 2));
                ControlPaint.DrawFocusRectangle(g, fr, text, c.Parent != null ? c.Parent.BackColor : t.Page);
            }
        }

        private static GraphicsPath Ellipse(RectangleF r) { GraphicsPath p = new GraphicsPath(); p.AddEllipse(r); return p; }
    }

    internal sealed class FluentCheck : CheckBox, IThemed
    {
        private bool hover;
        public void ThemeChanged() { Invalidate(); }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnPaint(PaintEventArgs e) { GlyphPaint.Draw(this, e, Checked, false, hover); }
    }

    internal sealed class FluentRadio : RadioButton, IThemed
    {
        private bool hover;
        public void ThemeChanged() { Invalidate(); }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnPaint(PaintEventArgs e) { GlyphPaint.Draw(this, e, Checked, true, hover); }
    }

    // A flat ComboBox whose drop-down arrow and border follow the theme (the stock flat one draws a black arrow).
    internal sealed class FluentCombo : ComboBox
    {
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg != 0x000F || FlatStyle != FlatStyle.Flat || !IsHandleCreated) return;   // WM_PAINT
            try
            {
                Palette t = Theme.Cur;
                using (Graphics g = Graphics.FromHwnd(Handle))
                {
                    int bw = SystemInformation.VerticalScrollBarWidth;
                    Rectangle btn = new Rectangle(Width - bw - 1, 1, bw, Height - 2);
                    using (SolidBrush b = new SolidBrush(BackColor)) g.FillRectangle(b, btn);
                    using (Pen pen = new Pen(t.CtlBorder)) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    float cx = btn.X + btn.Width / 2f, cy = btn.Y + btn.Height / 2f, k = Math.Max(3f, bw * 0.2f);
                    using (Pen pen = new Pen(Enabled ? t.Sub : t.Disabled, Math.Max(1.3f, k * 0.4f)))
                    {
                        pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                        g.DrawLines(pen, new PointF[] { new PointF(cx - k, cy - k * 0.5f), new PointF(cx, cy + k * 0.5f), new PointF(cx + k, cy - k * 0.5f) });
                    }
                }
            }
            catch (Exception) { }
        }
    }

    // Thin rounded progress bar with the same members the app used on ProgressBar (Style, Value, Maximum).
    internal sealed class FluentBar : Control, IThemed
    {
        private readonly Timer tick = new Timer();
        private ProgressBarStyle style = ProgressBarStyle.Blocks;
        private int value, maximum = 100, phase;

        public FluentBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            tick.Interval = 30;
            tick.Tick += delegate { phase = (phase + 3) % 140; Invalidate(); };
        }

        public void ThemeChanged() { Invalidate(); }
        public int Maximum { get { return maximum; } set { maximum = Math.Max(1, value); Invalidate(); } }
        public int Value
        {
            get { return value; }
            set { int v = Math.Max(0, Math.Min(maximum, value)); if (v != this.value) { this.value = v; Invalidate(); } }
        }
        public ProgressBarStyle Style
        {
            get { return style; }
            set { if (style == value) return; style = value; tick.Enabled = style == ProgressBarStyle.Marquee; Invalidate(); }
        }

        protected override void Dispose(bool disposing) { if (disposing) tick.Dispose(); base.Dispose(disposing); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(Parent != null ? Parent.BackColor : t.Win)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float h = Math.Min(Height, Theme.S(6));
            RectangleF track = new RectangleF(0, (Height - h) / 2f, Width, h);
            Theme.FillRound(g, t.Track, track, h / 2f);
            if (style == ProgressBarStyle.Marquee)
            {
                float w = Width * 0.3f, x = (phase / 140f) * (Width + w) - w;
                Region old = g.Clip;
                using (GraphicsPath clip = Theme.Round(track, h / 2f))
                {
                    g.SetClip(clip, CombineMode.Intersect);
                    Theme.FillRound(g, t.Accent, new RectangleF(x, track.Y, w, h), h / 2f);
                    g.Clip = old;
                }
            }
            else if (value > 0)
            {
                float w = Math.Max(h, Width * (value / (float)maximum));
                Theme.FillRound(g, t.Accent, new RectangleF(0, track.Y, w, h), h / 2f);
            }
        }
    }

    // A TabControl with no tab strip: the left NavPanel switches pages, the pages fill the whole control.
    internal sealed class PagedTabs : TabControl
    {
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x1328 && !DesignMode) { m.Result = (IntPtr)1; return; }   // TCM_ADJUSTRECT
            base.WndProc(ref m);
        }
    }

    // The left menu: app name, one row per page (coloured icon + name), and the light/dark switch at the bottom.
    internal sealed class NavPanel : Control, IThemed
    {
        private sealed class Item { public string Icon, Text; public Color Color; }
        private readonly List<Item> items = new List<Item>();
        private int selected, hover = -1;
        private Font bold;
        public event EventHandler SelectedChanged;

        public NavPanel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
        }

        public void ThemeChanged() { Invalidate(); }
        public void Add(string icon, string text, Color color) { items.Add(new Item { Icon = icon, Text = text, Color = color }); Invalidate(); }

        public int SelectedIndex
        {
            get { return selected; }
            set
            {
                if (value < 0 || value >= items.Count || value == selected) return;
                selected = value; Invalidate();
                if (SelectedChanged != null) SelectedChanged(this, EventArgs.Empty);
            }
        }

        private Font Bold { get { if (bold == null) bold = Theme.Semibold(Font); return bold; } }
        protected override void OnFontChanged(EventArgs e) { if (bold != null) { bold.Dispose(); bold = null; } base.OnFontChanged(e); }
        protected override void Dispose(bool disposing) { if (disposing) { if (bold != null) bold.Dispose(); if (appIcon != null) appIcon.Dispose(); } base.Dispose(disposing); }

        private int Top0 { get { return Theme.S(56); } }
        private int RowH { get { return Theme.S(40); } }
        private Rectangle Row(int i) { return new Rectangle(Theme.S(6), Top0 + i * RowH, Width - Theme.S(12), RowH - Theme.S(4)); }
        private Rectangle ThemeRow { get { return new Rectangle(Theme.S(6), Height - RowH - Theme.S(6), Width - Theme.S(12), RowH - Theme.S(4)); } }

        // items.Count = the theme switch; -1 = nothing.
        private int Hit(Point p)
        {
            for (int i = 0; i < items.Count; i++) if (Row(i).Contains(p)) return i;
            return ThemeRow.Contains(p) ? items.Count : -1;
        }

        protected override void OnMouseMove(MouseEventArgs e) { int h = Hit(e.Location); if (h != hover) { hover = h; Invalidate(); } base.OnMouseMove(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            int h = Hit(e.Location);
            if (h == items.Count) Theme.Toggle(); else if (h >= 0) SelectedIndex = h;
            base.OnMouseDown(e);
        }
        protected override bool IsInputKey(Keys k) { return k == Keys.Up || k == Keys.Down || base.IsInputKey(k); }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Up) SelectedIndex = selected - 1;
            else if (e.KeyCode == Keys.Down) SelectedIndex = selected + 1;
            base.OnKeyDown(e);
        }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        // Windows 11 navigation: a 16 px monochrome Fluent icon, regular-weight text, a soft fill and a short accent pill
        // for the selected page. No coloured tiles.
        private void DrawRow(Graphics g, Rectangle r, string icon, string text, bool sel, bool hot)
        {
            Palette t = Theme.Cur;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (sel || hot) Theme.FillRound(g, sel ? t.NavSel : t.NavHover, r, Theme.S(4));
            if (sel) Theme.FillRound(g, t.Accent, new RectangleF(r.X, r.Y + (r.Height - Theme.S(16)) / 2f, Theme.S(3), Theme.S(16)), Theme.S(1.5f));
            int ic = Theme.S(16);
            RectangleF box = new RectangleF(r.X + Theme.S(14), r.Y + (r.Height - ic) / 2f, ic, ic);
            Icons.Draw(g, icon, box, t.Text, t.Text);
            Rectangle tr = new Rectangle((int)box.Right + Theme.S(14), r.Y, r.Right - (int)box.Right - Theme.S(18), r.Height);
            Theme.Write(g, text, Font, t.Text, tr, false);
        }

        private Bitmap appIcon;
        private Bitmap AppIcon
        {
            get
            {
                if (appIcon != null) return appIcon;
                try
                {
                    Form f = FindForm();
                    Icon src = f != null && f.Icon != null ? f.Icon : Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                    if (src != null) using (Icon sized = new Icon(src, Theme.S(32), Theme.S(32))) appIcon = sized.ToBitmap();
                }
                catch (Exception) { }
                return appIcon;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.Clear(t.Win);
            int ic = Theme.S(20);
            RectangleF logo = new RectangleF(Theme.S(18), Theme.S(16), ic, ic);
            if (AppIcon != null) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(AppIcon, logo); }
            else Icons.Draw(g, "disk", logo, t.Accent, t.Accent);
            int tx = (int)logo.Right + Theme.S(12);
            Theme.Write(g, "DriveCloner", Bold, t.Text, new Rectangle(tx, Theme.S(8), Width - tx, Theme.S(20)), false);
            Theme.Write(g, WinPeBuilder.IsWinPe() ? "Rescue USB" : "Backup and restore", Font, t.Sub,
                        new Rectangle(tx, Theme.S(26), Width - tx, Theme.S(18)), false);
            for (int i = 0; i < items.Count; i++)
                DrawRow(g, Row(i), items[i].Icon, items[i].Text, i == selected, i == hover);
            DrawRow(g, ThemeRow, "theme", Theme.IsDark ? "Switch to light" : "Switch to dark", false, hover == items.Count);
            if (Focused && ShowFocusCues && selected < items.Count)
                ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(Row(selected), -2, -2), t.Text, t.NavSel);
        }
    }
}
