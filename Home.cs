using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace DriveCloner
{
    // The Home page: four big task tiles, the drives drawn as partition maps, and a network card.
    internal sealed class HomeView : Control, IThemed
    {
        private sealed class Tile { public string Icon, Title, Sub, Page; public Color Color; public Rectangle Bounds; }
        private sealed class Seg { public double Share; public int Index = -2; public double UsedShare = -1; }   // Index: -2 unallocated, -1 system
        private sealed class DiskRow { public string Title = "", Legend = ""; public List<Seg> Segs = new List<Seg>(); }

        private readonly List<Tile> tiles = new List<Tile>();
        private List<DiskRow> disks = new List<DiskRow>();
        private int moreDisks;
        private int hover = -1;
        private Font bold, big;
        public event Action<string> Navigate;   // argument: the page's title
        public Action OpenNetwork;

        // Partitions in shades of the accent colour (like Settings > Storage), system partitions in grey.
        private static Color PartColor(int n)
        {
            Color a = Theme.Cur.Accent, w = Theme.IsDark ? Color.Black : Color.White;
            float k = (n % 3) * 0.28f;
            return Color.FromArgb(255, (int)(a.R + (w.R - a.R) * k), (int)(a.G + (w.G - a.G) * k), (int)(a.B + (w.B - a.B) * k));
        }
        private static Color SystemPart { get { return Theme.IsDark ? Color.FromArgb(120, 120, 120) : Color.FromArgb(150, 150, 150); } }

        public HomeView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);
            tiles.Add(new Tile { Icon = "backup", Title = "Back up", Sub = "Save a drive into one file", Page = "Back up a drive", Color = Icons.Green });
            tiles.Add(new Tile { Icon = "restore", Title = "Restore", Sub = "Put a backup back onto a drive", Page = "Restore a backup", Color = Icons.Orange });
            tiles.Add(new Tile { Icon = "clone", Title = "Copy drive", Sub = "Sector by sector, drive to drive", Page = "Copy drive to drive", Color = Icons.Purple });
            tiles.Add(new Tile { Icon = "usb", Title = "Boot USB", Sub = "Make a multi-boot rescue stick", Page = "Boot USB (multi-boot)", Color = Icons.Pink });
            NetMonitor.Changed += OnNetChanged;
        }

        private void OnNetChanged(object sender, EventArgs e) { Invalidate(); }
        public void ThemeChanged() { Invalidate(); }

        private Font Bold { get { if (bold == null) bold = Theme.Semibold(Font); return bold; } }
        private Font Big { get { if (big == null) big = Theme.Semibold(Font, Font.SizeInPoints + 2f); return big; } }
        protected override void OnFontChanged(EventArgs e)
        {
            if (bold != null) { bold.Dispose(); bold = null; }
            if (big != null) { big.Dispose(); big = null; }
            base.OnFontChanged(e);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { NetMonitor.Changed -= OnNetChanged; if (bold != null) bold.Dispose(); if (big != null) big.Dispose(); }
            base.Dispose(disposing);
        }

        // Called with the fresh drive list whenever it changes. Free space is read here (once), not while painting.
        public void SetDisks(List<DiskInfo> list)
        {
            List<DiskRow> rows = new List<DiskRow>();
            foreach (DiskInfo d in list ?? new List<DiskInfo>())
            {
                DiskRow r = new DiskRow();
                r.Title = "Disk " + d.Number + "  -  " + (d.Name.Length > 0 ? d.Name : "Unknown drive") + "  -  " + Util.Size(d.Size);
                double total = Math.Max(1, d.Size), covered = 0;
                List<string> legend = new List<string>();
                int n = 0;
                foreach (PartInfo p in d.Parts)
                {
                    Seg s = new Seg();
                    s.Share = Math.Max(0, p.Size) / total; covered += s.Share;
                    s.Index = p.Letter == '\0' ? -1 : n++;
                    if (p.Letter != '\0')
                    {
                        string text = p.Letter + ":" + (p.Label.Length > 0 ? " " + p.Label : "");
                        try
                        {
                            DriveInfo di = new DriveInfo(p.Letter + ":\\");
                            if (di.IsReady && di.TotalSize > 0)
                            {
                                s.UsedShare = 1.0 - (double)di.TotalFreeSpace / di.TotalSize;
                                text += " (" + Util.Size(di.TotalFreeSpace) + " free)";
                            }
                        }
                        catch (Exception) { }
                        legend.Add(text);
                    }
                    r.Segs.Add(s);
                }
                if (covered < 0.995) r.Segs.Add(new Seg { Share = 1.0 - covered });   // unallocated
                r.Legend = legend.Count > 0 ? string.Join("     ", legend.ToArray())
                         : d.Parts.Count == 0 ? "Blank - no partitions" : d.Parts.Count + " partition(s), none with a drive letter";
                if (d.HostsWindows) r.Legend += "     (this Windows)";
                rows.Add(r);
            }
            moreDisks = Math.Max(0, rows.Count - 8);
            if (rows.Count > 8) rows.RemoveRange(8, rows.Count - 8);
            disks = rows;
            Invalidate();
        }

        // ---- layout ----
        private int Pad { get { return Theme.S(12); } }
        private int TileH { get { return Theme.S(88); } }
        private Rectangle DrivesCard { get { int y = Theme.S(6) + TileH + Theme.S(10); int w = (int)((Width - 2 * Pad - Theme.S(10)) * 0.62f); return new Rectangle(Pad, y, w, Height - y - Theme.S(8)); } }
        private Rectangle NetCard { get { Rectangle d = DrivesCard; int x = d.Right + Theme.S(10); return new Rectangle(x, d.Y, Width - Pad - x, d.Height); } }

        private void LayoutTiles()
        {
            int gap = Theme.S(10), w = (Width - 2 * Pad - 3 * gap) / 4;
            for (int i = 0; i < tiles.Count; i++) tiles[i].Bounds = new Rectangle(Pad + i * (w + gap), Theme.S(6), w, TileH);
        }

        // 0-3 = tiles, 4 = network card, -1 = nothing.
        private int Hit(Point p)
        {
            LayoutTiles();
            for (int i = 0; i < tiles.Count; i++) if (tiles[i].Bounds.Contains(p)) return i;
            return NetCard.Contains(p) ? 4 : -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = Hit(e.Location);
            if (h != hover) { hover = h; Cursor = h >= 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
            base.OnMouseMove(e);
        }
        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseClick(MouseEventArgs e)
        {
            int h = Hit(e.Location);
            if (h >= 0 && h < tiles.Count) { if (Navigate != null) Navigate(tiles[h].Page); }
            else if (h == 4 && OpenNetwork != null) OpenNetwork();
            base.OnMouseClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : t.Page);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            LayoutTiles();
            int rad = Theme.S(6);

            for (int i = 0; i < tiles.Count; i++)
            {
                Tile tl = tiles[i];
                Theme.Card(g, tl.Bounds, rad, hover == i ? t.CtlHover : t.Card, t.Line);
                int ic = Theme.S(40);
                RectangleF box = new RectangleF(tl.Bounds.X + Theme.S(12), tl.Bounds.Y + Theme.S(12), ic, ic);
                Icons.Tile(g, tl.Icon, tl.Color, box, Theme.S(6));
                int tx = (int)box.Right + Theme.S(10), tw = tl.Bounds.Right - tx - Theme.S(8);
                Theme.Write(g, tl.Title, Big, t.Text, new Rectangle(tx, tl.Bounds.Y + Theme.S(10), tw, Theme.S(24)), false);
                Theme.Write(g, tl.Sub, Font, t.Sub, new Rectangle(tx, tl.Bounds.Y + Theme.S(36), tw, Theme.S(44)), true);
            }

            // ---- drives ----
            Rectangle dc = DrivesCard;
            Theme.Card(g, dc, rad, t.Card, t.Line);
            int ix = dc.X + Theme.S(14), iw = dc.Width - Theme.S(28);
            Theme.Write(g, "Drives", Bold, t.Text, new Rectangle(ix, dc.Y + Theme.S(8), iw, Theme.S(20)), false);
            int rowH = Theme.S(58), y = dc.Y + Theme.S(32);
            int fits = Math.Max(1, (dc.Bottom - y) / rowH), hidden = moreDisks + Math.Max(0, disks.Count - fits);
            if (hidden > 0)
                TextRenderer.DrawText(g, "+" + hidden + " more on the task pages", Font, new Rectangle(ix, dc.Y + Theme.S(8), iw, Theme.S(20)), t.Sub,
                                      TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            int drawn = 0;
            if (disks.Count == 0)
                Theme.Write(g, "No drives found yet. Plug one in and it shows up here.", Font, t.Sub, new Rectangle(ix, y, iw, Theme.S(20)), false);
            foreach (DiskRow r in disks)
            {
                if (drawn++ >= fits) break;
                Theme.Write(g, r.Title, Font, t.Text, new Rectangle(ix, y, iw, Theme.S(18)), false);
                RectangleF bar = new RectangleF(ix, y + Theme.S(20), iw, Theme.S(12));
                Region old = g.Clip;
                using (GraphicsPath clip = Theme.Round(bar, Theme.S(4)))
                {
                    g.SetClip(clip, CombineMode.Intersect);
                    using (SolidBrush free = new SolidBrush(t.Free)) g.FillRectangle(free, bar);
                    // Every partition gets at least a sliver so small EFI / recovery partitions stay visible.
                    float minW = Theme.S(5), gapW = Math.Max(1, Theme.S(2)), x = bar.X;
                    double shareSum = 0; int small = 0;
                    foreach (Seg s in r.Segs) { if (s.Share * bar.Width < minW) small++; else shareSum += s.Share; }
                    float room = bar.Width - small * minW;
                    foreach (Seg s in r.Segs)
                    {
                        float w = s.Share * bar.Width < minW ? minW : (float)(s.Share / Math.Max(1e-9, shareSum) * room);
                        RectangleF sr = new RectangleF(x, bar.Y, Math.Max(1, w - gapW), bar.Height);
                        if (s.Index > -2)
                        {
                            Color sc = s.Index == -1 ? SystemPart : PartColor(s.Index);
                            if (s.UsedShare >= 0)
                            {
                                using (SolidBrush b = new SolidBrush(Color.FromArgb(Theme.IsDark ? 90 : 60, sc))) g.FillRectangle(b, sr);
                                using (SolidBrush b = new SolidBrush(sc)) g.FillRectangle(b, sr.X, sr.Y, (float)(sr.Width * Math.Min(1.0, s.UsedShare)), sr.Height);
                            }
                            else using (SolidBrush b = new SolidBrush(sc)) g.FillRectangle(b, sr);
                        }
                        x += w;
                    }
                    g.Clip = old;
                }
                Theme.Write(g, r.Legend, Font, t.Sub, new Rectangle(ix, y + Theme.S(34), iw, Theme.S(16)), false);
                y += rowH;
            }

            // ---- network ----
            Rectangle nc = NetCard;
            NetSnapshot net = NetMonitor.Current;
            Theme.Card(g, nc, rad, hover == 4 ? t.CtlHover : t.Card, t.Line);
            int nx = nc.X + Theme.S(14), nw = nc.Width - Theme.S(28);
            Theme.Write(g, "Network", Bold, t.Text, new Rectangle(nx, nc.Y + Theme.S(8), nw, Theme.S(20)), false);
            bool ok = net.State == NetState.Wired || net.State == NetState.Wifi;
            int cs = Theme.S(40);
            RectangleF circle = new RectangleF(nx, nc.Y + Theme.S(34), cs, cs);
            Color cfill = ok ? Icons.Blue : Icons.Slate;
            Theme.FillRound(g, Color.FromArgb(Theme.IsDark ? 46 : 28, cfill), circle, Theme.S(6));
            RectangleF glyph = RectangleF.Inflate(circle, -cs * 0.24f, -cs * 0.24f);
            Icons.Draw(g, net.Icon, glyph, Icons.Ink(cfill), Color.FromArgb(70, Icons.Ink(cfill)));
            if (net.Badge != '\0') Icons.Badge(g, new RectangleF(circle.Right - cs * 0.6f, circle.Bottom - cs * 0.6f, cs * 0.6f, cs * 0.6f), net.Badge, net.Badge == '!' ? t.Warn : t.Bad, hover == 4 ? t.CtlHover : t.Card);
            int tx2 = (int)circle.Right + Theme.S(10), tw2 = nc.Right - tx2 - Theme.S(10);
            Theme.Write(g, net.Title, Big, t.Text, new Rectangle(tx2, nc.Y + Theme.S(33), tw2, Theme.S(22)), false);
            string stateLine = net.State == NetState.Wired ? "Connected by cable" : net.State == NetState.Wifi ? "Connected by Wi-Fi"
                             : net.Primary != null ? net.Primary.StateText : "Driver missing";
            Theme.Write(g, stateLine, Font, ok ? t.Sub : net.Badge == '!' ? t.Warn : t.Bad, new Rectangle(tx2, nc.Y + Theme.S(55), tw2, Theme.S(18)), false);

            int ry = nc.Y + Theme.S(84), rh = Theme.S(20);
            if (ok)
            {
                NetAdapter a = net.Primary;
                if (a.Wifi && a.Signal >= 0)
                {
                    Row(g, "Signal", a.SignalText, nx, ry, nw, rh); ry += rh;
                    RectangleF track = new RectangleF(nx, ry + Theme.S(1), nw, Theme.S(4));
                    Theme.FillRound(g, t.Track, track, Theme.S(2));
                    Theme.FillRound(g, t.Accent, new RectangleF(track.X, track.Y, Math.Max(track.Height, track.Width * a.Signal / 100f), track.Height), Theme.S(2));
                    ry += Theme.S(10);
                }
                Row(g, "IP address", a.Ip, nx, ry, nw, rh); ry += rh;
                if (!a.Wifi && a.SpeedText.Length > 0) { Row(g, "Link speed", a.SpeedText, nx, ry, nw, rh); ry += rh; }
                foreach (NetAdapter other in net.Adapters)
                    if (other != a && ry + rh < nc.Bottom - Theme.S(4)) { Row(g, other.Wifi ? "Wi-Fi" : "Ethernet", other.StateText, nx, ry, nw, rh); ry += rh; }
            }
            else
                Theme.Write(g, net.Explain + " Click for options.", Font, t.Sub, new Rectangle(nx, ry, nw, Math.Max(rh, nc.Bottom - ry - Theme.S(6))), true);
        }

        private void Row(Graphics g, string label, string value, int x, int y, int w, int h)
        {
            Palette t = Theme.Cur;
            Theme.Write(g, label, Font, t.Sub, new Rectangle(x, y, w / 2, h), false);
            TextRenderer.DrawText(g, value, Font, new Rectangle(x + w / 3, y, w - w / 3, h), t.Text,
                                  TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }
}
