// Tools > "Recover deleted files": pick a drive, scan it, tick the files to get back, copy them to another drive.
// The left column filters by kind (Pictures, Documents, ...), the right card previews the selected file. The drive
// being scanned is only read. The work is in Undelete.cs.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    internal sealed class UndeleteForm : Form
    {
        private const string Title0 = "Recover deleted files";
        private static readonly string[] Filters = { "All files", "Pictures", "Documents", "Videos", "Music", "Archives", "Other" };
        private static readonly string[] FilterIcons = { "apps", "image", "image", "video", "music", "archive", "file" };

        private readonly ComboBox cboDrive = new FluentCombo();
        private readonly FluentButton btnScan = new FluentButton();
        private readonly SearchField search = new SearchField();
        private readonly FluentButton btnAll = new FluentButton();
        private readonly FluentButton btnRecover = new FluentButton();
        private readonly Label lblStatus = new Label();
        private readonly Label lblPick = new Label();
        private readonly FlatList list = new FlatList();
        private readonly RemoteCard listCard = new RemoteCard();
        private readonly RemoteCard prevCard = new RemoteCard();
        private readonly PreviewBox preview = new PreviewBox();
        private readonly ProgressLine bar = new ProgressLine();
        private Font titleFont, smallFont;
        private Rectangle[] navRects = new Rectangle[0];
        private Rectangle goodRect;
        private int navHover = -1, filter;
        private bool onlyGood = true;

        private readonly List<string> drives = new List<string>();
        private DeletedScan scan;
        private VolumeReader reader;
        private readonly HashSet<DeletedFile> picked = new HashSet<DeletedFile>();
        private readonly bool fake;
        private volatile bool stop;
        private bool busy;
        private int previewToken;

        public UndeleteForm() : this(null, null) { }

        // demo: a scan made beforehand, e.g. of a disk image (screenshots); demoReader reads its previews.
        public UndeleteForm(DeletedScan demo, VolumeReader demoReader)
        {
            fake = demo != null;
            reader = demoReader;
            Text = Title0;
            Font = new Font(Theme.FontName, Ui.Pt(9f));
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            ClientSize = new Size(1240, 760);
            MinimumSize = new Size(1000, 600);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            titleFont = Theme.Semibold(Font, Font.SizeInPoints + 6f);
            smallFont = new Font(Font.FontFamily, Font.SizeInPoints - 0.5f);

            cboDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            btnScan.Text = "Scan";
            btnScan.Primary = true;
            btnScan.Click += delegate { if (busy) stop = true; else StartScan(); };
            search.Hint = "Search names and folders";
            search.Changed += delegate { Fill(); };
            btnAll.Text = "Select all";
            btnAll.Click += delegate { SelectAll(); };
            btnRecover.Text = "Recover...";
            btnRecover.Primary = true;
            btnRecover.Click += delegate { RecoverPicked(); };
            lblStatus.ForeColor = Theme.Sub;
            lblStatus.AutoEllipsis = true;
            lblPick.ForeColor = Theme.Sub;
            lblPick.TextAlign = ContentAlignment.MiddleRight;

            list.Checks = true;
            list.Columns.Add(new FlatColumn("Name", 170, true));
            list.Columns.Add(new FlatColumn("Was in", 150, true));
            list.Columns.Add(new FlatColumn("Size", 76, false));
            list.Columns.Add(new FlatColumn("Changed", 104, false));
            list.Columns.Add(new FlatColumn("Chance", 138, false));
            list.EmptyText = "Pick a drive and press Scan. The drive is only read: nothing on it changes.";
            list.SelectionChanged += delegate { ShowPreview(); };
            list.CheckChanged += delegate { SyncPicked(); };
            list.RowActivated += delegate(FlatRow r) { r.Checked = !r.Checked; list.Invalidate(); SyncPicked(); };
            listCard.Controls.Add(list);
            prevCard.Controls.Add(preview);
            bar.Visible = false;

            Controls.AddRange(new Control[] { cboDrive, btnScan, search, btnAll, listCard, prevCard, bar, lblStatus, lblPick, btnRecover });
            Ui.Fit(this);
            Load += delegate
            {
                Rectangle wa = Screen.FromControl(this).WorkingArea;
                if (!fake && (wa.Width < Width || wa.Height < Height)) WindowState = FormWindowState.Maximized;
            };
            if (fake)
            {
                cboDrive.Items.Add(demo.Drive + "  Data  ·  " + demo.FileSystem + "  ·  " + Bytes(demo.VolumeSize));
                cboDrive.SelectedIndex = 0;
                scan = demo;
                Fill();
                Status("Found " + Count(demo.Files.Count, "deleted file") + " on " + demo.Drive + ".");
            }
            else Shown += delegate { FindDrives(); };
            Enable();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                stop = true;
                titleFont.Dispose(); smallFont.Dispose();
                if (reader != null && !busy) reader.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override void OnFormClosing(FormClosingEventArgs e) { stop = true; base.OnFormClosing(e); }

        // ---- frame -------------------------------------------------------------------------------------------------

        private static int S(float px) { return Theme.S(px); }
        private int NavW { get { return S(232); } }
        private int HeadH { get { return S(84); } }

        protected override void OnResize(EventArgs e) { base.OnResize(e); DoLayout(); Invalidate(); }

        private void DoLayout()
        {
            if (cboDrive == null || list == null) return;
            int w = ClientSize.Width, h = ClientSize.Height;
            btnScan.SetBounds(w - S(24) - S(110), S(24), S(110), S(32));
            cboDrive.SetBounds(btnScan.Left - S(12) - S(320), S(26), S(320), S(28));
            int cx = NavW + S(12), cw = w - cx - S(24);
            search.SetBounds(cx, HeadH + S(2), Math.Min(S(360), cw - S(140)), S(32));
            btnAll.SetBounds(search.Right + S(10), HeadH + S(2), S(110), S(32));
            int top = HeadH + S(46), bottom = h - S(60);
            int pw = Math.Min(S(290), cw / 3);
            listCard.SetBounds(cx, top, cw - pw - S(12), bottom - top);
            list.SetBounds(S(4), S(4), listCard.Width - S(8), listCard.Height - S(8));
            prevCard.SetBounds(listCard.Right + S(12), top, pw, bottom - top);
            preview.SetBounds(S(6), S(6), prevCard.Width - S(12), prevCard.Height - S(12));
            bar.SetBounds(cx, bottom + S(6), cw, S(3));
            btnRecover.SetBounds(w - S(24) - S(150), h - S(46), S(150), S(32));
            lblPick.SetBounds(btnRecover.Left - S(12) - S(260), h - S(46), S(260), S(32));
            lblStatus.SetBounds(cx, h - S(46), lblPick.Left - cx - S(12), S(32));
            lblStatus.TextAlign = ContentAlignment.MiddleLeft;
            navRects = new Rectangle[Filters.Length];
            for (int i = 0; i < navRects.Length; i++) navRects[i] = new Rectangle(S(12), HeadH + i * S(40), NavW - S(20), S(36));
            goodRect = new Rectangle(S(12), HeadH + Filters.Length * S(40) + S(20), NavW - S(20), S(56));
        }

        private int NavHit(Point p) { for (int i = 0; i < navRects.Length; i++) if (navRects[i].Contains(p)) return i; return goodRect.Contains(p) ? 100 : -1; }
        protected override void OnMouseMove(MouseEventArgs e) { int h = NavHit(e.Location); if (h != navHover) { navHover = h; Invalidate(); } base.OnMouseMove(e); }
        protected override void OnMouseLeave(EventArgs e) { navHover = -1; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            int h = NavHit(e.Location);
            if (h == 100) { onlyGood = !onlyGood; Fill(); Invalidate(); }
            else if (h >= 0 && h != filter) { filter = h; Fill(); Invalidate(); }
            base.OnMouseDown(e);
        }

        // Screenshots: pick a filter and a row, tick a few.
        internal void PreviewState(int f, int row, int ticks)
        {
            filter = f; Fill();
            for (int i = 0; i < ticks && i < list.Rows.Count; i++) list.Rows[i].Checked = true;
            SyncPicked();
            if (row >= 0 && row < list.Rows.Count) list.SelectedIndex = row;
            ActiveControl = list;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Icons.Tile(g, "recover", Icons.Green, new RectangleF(S(22), S(20), S(44), S(44)), S(8));
            int tx = S(80);
            Theme.Write(g, Title0, titleFont, t.Text, new Rectangle(tx, S(14), S(520), S(34)), false);
            string sub = scan == null ? "Finds files deleted from a drive and copies them to another drive. The drive you scan is only read."
                : scan.Drive + "  ·  " + scan.FileSystem + "  ·  " + Count(scan.Files.Count, "deleted file") + " found  ·  nothing on " + scan.Drive + " changes";
            Theme.Write(g, sub, Font, t.Sub, new Rectangle(tx, S(48), Math.Max(S(100), cboDrive.Left - tx - S(16)), S(22)), false);

            int[] counts = Counts();
            for (int i = 0; i < navRects.Length; i++)
            {
                Rectangle r = navRects[i];
                bool sel = i == filter, hot = i == navHover;
                if (sel || hot) Theme.FillRound(g, sel ? t.NavSel : t.NavHover, r, S(4));
                if (sel) Theme.FillRound(g, t.Accent, new RectangleF(r.X, r.Y + (r.Height - S(16)) / 2f, S(3), S(16)), S(1.5f));
                int ic = S(16);
                string icon = i == 2 ? "document" : FilterIcons[i];
                Icons.Draw(g, icon, new RectangleF(r.X + S(14), r.Y + (r.Height - ic) / 2f, ic, ic), t.Text, t.Text);
                Theme.Write(g, Filters[i], Font, t.Text, new Rectangle(r.X + S(44), r.Y, r.Width - S(100), r.Height), false);
                if (scan != null)
                {
                    string s = counts[i].ToString("N0", CultureInfo.CurrentCulture);
                    TextRenderer.DrawText(g, s, smallFont, new Rectangle(r.Right - S(70), r.Y, S(58), r.Height), t.Sub,
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                }
            }
            // "Hide files that can't be recovered" toggle
            Rectangle gr = goodRect;
            using (Pen p = new Pen(t.Line)) g.DrawLine(p, gr.X + S(8), gr.Y - S(10), gr.Right - S(8), gr.Y - S(10));
            if (navHover == 100) Theme.FillRound(g, t.NavHover, gr, S(4));
            Rectangle sw = new Rectangle(gr.X + S(12), gr.Y + S(8), S(40), S(20));
            DrawSwitch(g, sw, onlyGood, t);
            Theme.Write(g, "Hide overwritten files", Font, t.Text, new Rectangle(sw.Right + S(10), gr.Y + S(4), gr.Width - S(70), S(26)), false);
            Theme.Write(g, "Their space was reused", smallFont, t.Sub, new Rectangle(sw.Right + S(10), gr.Y + S(28), gr.Width - S(70), S(22)), false);
        }

        private static void DrawSwitch(Graphics g, Rectangle r, bool on, Palette t)
        {
            float rad = r.Height / 2f;
            if (on) Theme.FillRound(g, t.Accent, r, rad);
            else using (GraphicsPath p = Theme.Round(new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1), rad)) using (Pen pen = new Pen(t.Sub, Theme.S(1f))) g.DrawPath(pen, p);
            float k = r.Height - S(8);
            float x = on ? r.Right - S(4) - k : r.X + S(4);
            using (SolidBrush b = new SolidBrush(on ? t.OnAccent : t.Sub)) g.FillEllipse(b, x, r.Y + S(4), k, k);
        }

        private int[] Counts()
        {
            int[] c = new int[Filters.Length];
            if (scan == null) return c;
            foreach (DeletedFile f in scan.Files)
            {
                if (onlyGood && f.Chance == 0 && f.LivePath == null) continue;
                c[0]++;
                int k = Array.IndexOf(Undelete.Kinds, f.Kind);
                if (k >= 0) c[k + 1]++;
            }
            return c;
        }

        // ---- list --------------------------------------------------------------------------------------------------

        private void Fill()
        {
            if (scan == null) { list.SetRows(new List<FlatRow>(), null); return; }
            string q = search.Text.Trim();
            string kind = filter == 0 ? null : Undelete.Kinds[filter - 1];
            List<FlatRow> rows = new List<FlatRow>();
            object keep = list.Selected != null ? list.Selected.Tag : null;
            foreach (DeletedFile f in scan.Files)
            {
                if (onlyGood && f.Chance == 0 && f.LivePath == null) continue;
                if (kind != null && f.Kind != kind) continue;
                if (q.Length > 0 && f.Path.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) continue;
                FlatRow r = new FlatRow(f, f.Name, f.Folder, Bytes(f.Size), f.Modified == DateTime.MinValue ? "" : f.Modified.ToString("d MMM yyyy", CultureInfo.CurrentCulture), f.ChanceText);
                r.Icon = KindIcon(f.Kind);
                r.Checked = picked.Contains(f);
                r.Color(4, f.LivePath != null || f.Chance == 2 ? Theme.Ok : f.Chance == 1 ? Theme.Warn : Theme.Bad);
                if (f.Chance == 0 && f.LivePath == null) r.Dim = true;
                rows.Add(r);
            }
            list.EmptyText = scan.Files.Count == 0 ? "No deleted files were found on " + scan.Drive + "."
                : "No deleted files match. Try All files, or turn off Hide overwritten files.";
            list.SetRows(rows, keep);
            SyncPicked();
            Invalidate();
        }

        private static string KindIcon(string kind)
        {
            switch (kind)
            {
                case "Pictures": return "image";
                case "Documents": return "document";
                case "Videos": return "video";
                case "Music": return "music";
                case "Archives": return "archive";
                default: return "file";
            }
        }

        private void SyncPicked()
        {
            foreach (FlatRow r in list.Rows)
            {
                DeletedFile f = r.Tag as DeletedFile;
                if (f == null) continue;
                if (r.Checked) picked.Add(f); else picked.Remove(f);
            }
            long bytes = 0;
            foreach (DeletedFile f in picked) bytes += f.Size;
            lblPick.Text = picked.Count == 0 ? "Tick the files to recover" : Count(picked.Count, "file") + " picked  ·  " + Bytes(bytes);
            bool all = list.Rows.Count > 0;
            foreach (FlatRow r in list.Rows) if (!r.Checked) { all = false; break; }
            btnAll.Text = all ? "Select none" : "Select all";
            Enable();
        }

        private void SelectAll()
        {
            bool all = btnAll.Text == "Select none";
            foreach (FlatRow r in list.Rows) r.Checked = !all;
            list.Invalidate();
            SyncPicked();
        }

        private void ShowPreview()
        {
            DeletedFile f = list.Selected == null ? null : list.Selected.Tag as DeletedFile;
            int token = ++previewToken;
            preview.Set(f, null, null);
            if (f == null || scan == null || (reader == null && f.LivePath == null)) return;
            string ext = f.Extension;
            bool image = ext == "jpg" || ext == "jpeg" || ext == "png" || ext == "gif" || ext == "bmp";
            bool text = ext == "txt" || ext == "csv" || ext == "md" || ext == "log" || ext == "ini" || ext == "xml" || ext == "json" || ext == "html" || ext == "htm";
            if (!(image && f.Size <= 40L * 1024 * 1024) && !text) return;
            DeletedScan s = scan; VolumeReader v = reader;
            Thread th = new Thread(delegate()
            {
                Image img = null; string txt = null;
                try
                {
                    byte[] b;
                    lock (s) b = Undelete.Head(v, s, f, image ? (int)f.Size : 4096);
                    if (image) img = Image.FromStream(new MemoryStream(b));
                    else txt = Encoding.UTF8.GetString(b);
                }
                catch (Exception) { }
                OnUi(delegate { if (token == previewToken) preview.Set(f, img, txt); else if (img != null) img.Dispose(); });
            });
            th.IsBackground = true;
            th.Start();
        }

        // ---- scanning ----------------------------------------------------------------------------------------------

        private void FindDrives()
        {
            drives.Clear(); cboDrive.Items.Clear();
            string sys = (Environment.GetEnvironmentVariable("SystemDrive") ?? "").ToUpperInvariant();
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                if (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable) continue;
                string letter = d.Name.Substring(0, 2).ToUpperInvariant();
                if (letter == "X:" && sys == "X:") continue;   // the rescue USB's RAM drive
                string label = "", fs = "", size = "";
                try { if (d.IsReady) { label = d.VolumeLabel; fs = d.DriveFormat; size = Bytes(d.TotalSize); } } catch (Exception) { }
                if (label.Length == 0) label = d.DriveType == DriveType.Removable ? "USB drive" : "Local disk";
                drives.Add(letter);
                cboDrive.Items.Add(letter + "  " + label + (fs.Length > 0 ? "  ·  " + fs : "") + (size.Length > 0 ? "  ·  " + size : ""));
            }
            if (drives.Count == 0) { list.EmptyText = "No drives were found. Connect the drive and open this window again."; list.Invalidate(); }
            else cboDrive.SelectedIndex = 0;
            Enable();
        }

        private void StartScan()
        {
            if (fake || busy || cboDrive.SelectedIndex < 0 || cboDrive.SelectedIndex >= drives.Count) return;
            string drive = drives[cboDrive.SelectedIndex];
            busy = true; stop = false;
            if (reader != null) { reader.Dispose(); reader = null; }
            scan = null; picked.Clear(); Fill();
            list.EmptyText = "Scanning " + drive + "...";
            bar.Value = 0; bar.Visible = true;
            Status("Scanning " + drive + "...");
            Enable();
            Thread th = new Thread(delegate()
            {
                DeletedScan s = null; VolumeReader v = null; Exception err = null;
                try
                {
                    v = VolumeReader.OpenDrive(drive);
                    s = Undelete.Scan(v, drive, delegate(int pct, int found)
                    {
                        OnUi(delegate { bar.Value = pct; Status("Scanning " + drive + "...  " + Count(found, "deleted file") + " so far"); });
                    }, delegate { return stop; });
                    if (!stop) s.Files.AddRange(Undelete.RecycleBin(drive, delegate { return stop; }));
                }
                catch (Exception ex) { err = ex; if (v != null) { v.Dispose(); v = null; } }
                OnUi(delegate
                {
                    busy = false; bar.Visible = false;
                    if (IsDisposed) { if (v != null) v.Dispose(); return; }
                    if (err != null)
                    {
                        list.EmptyText = "Could not scan " + drive + ": " + err.Message.Split('\r')[0];
                        Status("Could not scan " + drive + ".", Theme.Bad);
                        Fill(); Enable(); Invalidate();
                        return;
                    }
                    reader = v; scan = s;
                    Fill();
                    int good = 0;
                    foreach (DeletedFile f in s.Files) if (f.Chance == 2) good++;
                    Status((s.Note != null ? s.Note + ". " : "") + "Found " + Count(s.Files.Count, "deleted file") + " on " + drive + ", " +
                           good.ToString("N0", CultureInfo.CurrentCulture) + " with a good chance.", Theme.Sub);
                    Enable(); Invalidate();
                });
            });
            th.IsBackground = true;
            th.Start();
        }

        private void Enable()
        {
            btnScan.Text = busy ? "Stop" : "Scan";
            btnScan.Enabled = fake || busy || drives.Count > 0;
            cboDrive.Enabled = !busy && (fake || drives.Count > 0);
            btnRecover.Enabled = !busy && scan != null && picked.Count > 0;
            btnAll.Enabled = !busy && list.Rows.Count > 0;
            search.Enabled = scan != null;
        }

        // ---- recovering --------------------------------------------------------------------------------------------

        private void RecoverPicked()
        {
            if (fake || busy || scan == null || picked.Count == 0) return;
            string dest;
            using (FolderBrowserDialog fb = new FolderBrowserDialog())
            {
                fb.Description = "Where should the recovered files go? Pick a folder on another drive.";
                if (fb.ShowDialog(this) != DialogResult.OK) return;
                dest = fb.SelectedPath;
            }
            if (dest.StartsWith(scan.Drive, StringComparison.OrdinalIgnoreCase))
            {
                if (AskDialog.Show(this, Title0, "Save on the drive you are recovering from?",
                    "Writing to " + scan.Drive + " can overwrite the deleted files you are trying to get back, including the ones " +
                    "you picked. Pick a folder on another drive, like a USB stick.", "warning", 0, "Pick another folder", "Save there anyway") != 1)
                    return;
            }
            string root = Path.Combine(dest, "Recovered from " + scan.Drive.TrimEnd(':', '\\') + " " + DateTime.Now.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture));
            List<DeletedFile> files = new List<DeletedFile>(picked);
            files.Sort(delegate(DeletedFile a, DeletedFile b) { return string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase); });
            busy = true; stop = false;
            bar.Value = 0; bar.Visible = true;
            Enable();
            DeletedScan s = scan; VolumeReader v = reader;
            Thread th = new Thread(delegate()
            {
                int ok = 0, failed = 0; string lastErr = null;
                long total = 0, done = 0;
                foreach (DeletedFile f in files) total += Math.Max(1, f.Size);
                for (int i = 0; i < files.Count && !stop; i++)
                {
                    DeletedFile f = files[i];
                    int n = i + 1;
                    OnUi(delegate { Status("Recovering " + n + " of " + files.Count + ": " + f.Name); bar.Value = (int)(done * 100 / Math.Max(1, total)); });
                    try
                    {
                        string folder = root;
                        foreach (string part in f.Folder.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries)) folder = Path.Combine(folder, Undelete.SafeName(part));
                        Directory.CreateDirectory(folder);
                        string target = Unique(Path.Combine(folder, Undelete.SafeName(f.Name)));
                        using (FileStream fs = new FileStream(target, FileMode.CreateNew, FileAccess.Write))
                            lock (s) Undelete.Recover(v, s, f, fs, delegate { return stop; });
                        if (f.Modified != DateTime.MinValue) try { File.SetLastWriteTime(target, f.Modified); } catch (Exception) { }
                        ok++;
                    }
                    catch (Exception ex) { failed++; lastErr = f.Name + ": " + ex.Message.Split('\r')[0]; }
                    done += Math.Max(1, f.Size);
                }
                bool stopped = stop;
                OnUi(delegate
                {
                    busy = false; bar.Visible = false; Enable();
                    if (failed > 0) Status("Recovered " + Count(ok, "file") + ", " + failed + " failed. Last error: " + lastErr, Theme.Bad);
                    else if (stopped) Status("Stopped. Recovered " + Count(ok, "file") + " to " + root + ".", Theme.Warn);
                    else Status("Recovered " + Count(ok, "file") + " to " + root + ".", Theme.Ok);
                    if (ok > 0 && !stopped && Directory.Exists(root))
                        AskDialog.Show(this, Title0, "Recovered " + Count(ok, "file"), "They are in " + root + ". Files that were " +
                            "partly overwritten may not open, or may open with parts missing.", "ok", 0, "OK");
                });
            });
            th.IsBackground = true;
            th.Start();
        }

        private static string Unique(string path)
        {
            if (!File.Exists(path)) return path;
            string dir = Path.GetDirectoryName(path), name = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
            for (int i = 2; ; i++)
            {
                string p = Path.Combine(dir, name + " (" + i + ")" + ext);
                if (!File.Exists(p)) return p;
            }
        }

        // ---- small helpers -----------------------------------------------------------------------------------------

        private void Status(string s, Color c) { lblStatus.ForeColor = c; lblStatus.Text = s; }
        private void Status(string s) { Status(s, Theme.Sub); }
        private void OnUi(MethodInvoker m) { try { if (!IsDisposed && IsHandleCreated) BeginInvoke(m); } catch (Exception) { } }

        private static string Count(int n, string what) { return n.ToString("N0", CultureInfo.CurrentCulture) + " " + what + (n == 1 ? "" : "s"); }

        internal static string Bytes(long b)
        {
            if (b < 1024) return b + " bytes";
            string[] u = { "KB", "MB", "GB", "TB" };
            double v = b; int i = -1;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return v.ToString(v < 10 ? "0.0" : "0", CultureInfo.CurrentCulture) + " " + u[i];
        }

        // ---- preview card ------------------------------------------------------------------------------------------

        private sealed class PreviewBox : Control, IThemed
        {
            private DeletedFile file;
            private Image image;
            private string text;
            private Font head;

            public PreviewBox()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            }

            public void ThemeChanged() { Invalidate(); }

            public void Set(DeletedFile f, Image img, string txt)
            {
                if (image != null && image != img) image.Dispose();
                file = f; image = img; text = txt;
                Invalidate();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) { if (image != null) image.Dispose(); if (head != null) head.Dispose(); }
                base.Dispose(disposing);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Palette t = Theme.Cur;
                Graphics g = e.Graphics;
                g.Clear(t.Card);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                if (head == null) head = Theme.Semibold(Font, Font.SizeInPoints + 1f);
                int pad = S(10), w = Width - 2 * pad;
                if (file == null)
                {
                    Theme.Write(g, "Select a file to see it here", Font, t.Sub, new Rectangle(pad, pad, w, S(40)), true);
                    return;
                }
                Rectangle box = new Rectangle(pad, pad, w, Math.Min(S(220), Height / 2));
                using (GraphicsPath p = Theme.Round(box, S(6))) using (SolidBrush b = new SolidBrush(t.Win)) g.FillPath(b, p);
                if (image != null)
                {
                    float k = Math.Min((float)box.Width / image.Width, (float)box.Height / image.Height);
                    k = Math.Min(k, 4f);
                    int iw = (int)(image.Width * k), ih = (int)(image.Height * k);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(image, box.X + (box.Width - iw) / 2, box.Y + (box.Height - ih) / 2, iw, ih);
                }
                else if (text != null)
                {
                    string s = text.Replace("\r", "").Replace("\t", "    ");
                    StringBuilder clean = new StringBuilder();
                    foreach (char c in s) clean.Append(c == '\n' || c >= ' ' ? c : '·');
                    TextRenderer.DrawText(g, clean.ToString(), Font, Rectangle.Inflate(box, -S(10), -S(8)), t.Text,
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                }
                else
                {
                    int ic = S(48);
                    Icons.Draw(g, KindIcon(file.Kind), new RectangleF(box.X + (box.Width - ic) / 2f, box.Y + (box.Height - ic) / 2f, ic, ic), t.Sub, t.Sub);
                }
                int y = box.Bottom + S(14);
                Theme.Write(g, file.Name, head, t.Text, new Rectangle(pad, y, w, S(26)), false);
                y += S(30);
                Theme.Write(g, "Was in", Font, t.Sub, new Rectangle(pad, y, S(80), S(24)), false);
                Rectangle fr = new Rectangle(pad + S(84), y + S(3), w - S(84), S(40));
                string folder = file.Folder.Replace("\\", "\\\u200B");   // lets a long path wrap after any folder
                Size need = TextRenderer.MeasureText(g, folder, Font, new Size(fr.Width, 1000), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, folder, Font, fr, t.Text, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                y += need.Height > S(24) ? S(46) : S(26);
                y = Line(g, "Size", Bytes(file.Size), t.Text, y, pad, w);
                if (file.Modified != DateTime.MinValue) y = Line(g, "Changed", file.Modified.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture), t.Text, y, pad, w);
                Color cc = file.LivePath != null || file.Chance == 2 ? t.Ok : file.Chance == 1 ? t.Warn : t.Bad;
                y = Line(g, "Chance", file.ChanceText, cc, y, pad, w);
                string note = file.LivePath != null ? "It is still in the Recycle Bin, so it comes back whole."
                    : file.Chance == 2 ? "Its space has not been reused, so it should come back whole."
                    : file.Problem ?? "";
                if (note.Length > 0)
                    TextRenderer.DrawText(g, note, Font, new Rectangle(pad, y + S(6), w, Height - y - S(10)), t.Sub, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            }

            private int Line(Graphics g, string k, string v, Color c, int y, int pad, int w)
            {
                Palette t = Theme.Cur;
                Theme.Write(g, k, Font, t.Sub, new Rectangle(pad, y, S(80), S(24)), false);
                Theme.Write(g, v, Font, c, new Rectangle(pad + S(84), y, w - S(84), S(24)), false);
                return y + S(26);
            }
        }

        // Thin accent progress line under the list.
        private sealed class ProgressLine : Control, IThemed
        {
            private int value;
            public int Value { get { return value; } set { this.value = Math.Max(0, Math.Min(100, value)); Invalidate(); } }
            public ProgressLine() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); }
            public void ThemeChanged() { Invalidate(); }
            protected override void OnPaint(PaintEventArgs e)
            {
                Palette t = Theme.Cur;
                e.Graphics.Clear(t.Line);
                using (SolidBrush b = new SolidBrush(t.Accent)) e.Graphics.FillRectangle(b, 0, 0, Width * value / 100, Height);
            }
        }
    }

    internal sealed partial class MainForm
    {
        private void OpenUndelete()
        {
            UndeleteForm f = new UndeleteForm();
            f.FormClosed += delegate { f.Dispose(); };
            f.Show(this);
        }
    }
}
