using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // Tools > Partition manager: every disk, its partitions drawn as a map and a list, and the usual changes
    // (create, format, resize, drive letter, delete, erase / initialize, MBR <-> GPT). Windows' diskpart does the work.
    internal sealed class PartitionManagerForm : Form
    {
        internal static readonly Color[] PartColors = { Icons.Blue, Icons.Green, Icons.Purple, Icons.Orange, Icons.Teal, Icons.Pink };

        private List<PmDisk> disks = new List<PmDisk>();
        private PmDisk disk;
        private PmPart part;
        private bool busy;
        private readonly Action<string> log;
        public int ConvertToGptDisk = -1;   // set when the user picks "keep Windows" MBR -> GPT: the main window runs mbr2gpt

        private readonly PmDiskList diskList;
        private readonly PmMap map;
        private readonly PmPartList partList;
        private readonly Panel partScroll = new Panel();
        private readonly RemoteCard right = new RemoteCard();
        private readonly Label lblDisk = new Label(), lblFacts = new Label(), lblStatus = new Label(), lblWhat = new Label();
        private readonly Button btnCreate = new FluentButton(), btnFormat = new FluentButton(), btnResize = new FluentButton(),
                                btnLetter = new FluentButton(), btnDelete = new FluentButton(), btnErase = new FluentButton(),
                                btnToGpt = new FluentButton(), btnOnline = new FluentButton(), btnRefresh = new FluentButton();
        private Font titleFont, headFont;

        public PartitionManagerForm(Action<string> log)
        {
            this.log = log;
            Text = "Partition manager";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(940, 640);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            titleFont = new Font(Font.FontFamily, Font.SizeInPoints + 5f, FontStyle.Bold);
            headFont = new Font(Font.FontFamily, Font.SizeInPoints + 1.5f, FontStyle.Bold);

            Label title = new Label(); title.Text = "Partitions"; title.Font = titleFont; title.SetBounds(84, 18, 500, 30);
            Label sub = new Label();
            sub.Text = "See every drive's partitions and change them with Windows' own tools. Changes happen only when you confirm them - back up first.";
            sub.ForeColor = Theme.Sub; sub.SetBounds(84, 48, 836, 36);

            RemoteCard left = new RemoteCard(); left.SetBounds(20, 96, 270, 480);
            Label hDisks = new Label(); hDisks.Text = "Drives"; hDisks.Font = headFont; hDisks.SetBounds(16, 12, 200, 24);
            diskList = new PmDiskList(this); diskList.SetBounds(8, 44, 254, 428);
            left.Controls.AddRange(new Control[] { hDisks, diskList });

            right.SetBounds(302, 96, 618, 480);
            lblDisk.Font = headFont; lblDisk.SetBounds(16, 12, 586, 24);
            lblFacts.ForeColor = Theme.Sub; lblFacts.SetBounds(16, 38, 586, 20);
            map = new PmMap(this); map.SetBounds(16, 64, 586, 58);
            partScroll.SetBounds(16, 132, 586, 228); partScroll.AutoScroll = true;
            partList = new PmPartList(this); partList.SetBounds(0, 0, 586, 228);
            partScroll.Controls.Add(partList);
            lblWhat.ForeColor = Theme.Sub; lblWhat.SetBounds(16, 364, 586, 34);

            btnCreate.Text = "Create..."; btnFormat.Text = "Format..."; btnResize.Text = "Resize...";
            btnLetter.Text = "Drive letter..."; btnDelete.Text = "Delete...";
            ((FluentButton)btnCreate).Primary = true;
            int x = 16;
            foreach (Button b in new Button[] { btnCreate, btnFormat, btnResize, btnLetter, btnDelete }) { b.SetBounds(x, 400, b == btnLetter ? 120 : 108, 30); x += b.Width + 8; }
            btnErase.Text = "Erase / initialize disk..."; btnToGpt.Text = "Convert to GPT..."; btnOnline.Text = "Bring online";
            btnErase.SetBounds(16, 438, 200, 30); btnToGpt.SetBounds(224, 438, 150, 30); btnOnline.SetBounds(382, 438, 120, 30);
            right.Controls.AddRange(new Control[] { lblDisk, lblFacts, map, partScroll, lblWhat, btnCreate, btnFormat, btnResize, btnLetter,
                                                    btnDelete, btnErase, btnToGpt, btnOnline });

            lblStatus.SetBounds(20, 592, 660, 36); lblStatus.ForeColor = Theme.Sub;
            btnRefresh.Text = "Refresh"; btnRefresh.SetBounds(724, 594, 94, 30);
            Button close = new FluentButton(); close.Text = "Close"; close.DialogResult = DialogResult.Cancel; close.SetBounds(826, 594, 94, 30);
            CancelButton = close;
            Controls.AddRange(new Control[] { title, sub, left, right, lblStatus, btnRefresh, close });

            btnCreate.Click += delegate { DoCreate(); };
            btnFormat.Click += delegate { DoFormat(); };
            btnResize.Click += delegate { DoResize(); };
            btnLetter.Click += delegate { DoLetter(); };
            btnDelete.Click += delegate { DoDelete(); };
            btnErase.Click += delegate { DoErase("GPT"); };
            btnToGpt.Click += delegate { if (disk.Style == "GPT") DoErase("MBR"); else DoToGpt(); };
            btnOnline.Click += delegate { Change("Bringing disk " + disk.Number + " online...", disk, null, PartitionOps.Online(disk), "Disk " + disk.Number + " is online."); };
            btnRefresh.Click += delegate { Reload(-1, -1); };
            FormClosing += delegate(object s, FormClosingEventArgs e) { if (busy && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };

            Theme.Apply(this);
            Reload(-1, -1);
        }

        internal List<PmDisk> Disks { get { return disks; } }
        internal PmDisk Disk { get { return disk; } }
        internal PmPart Part { get { return part; } }
        internal bool Busy { get { return busy; } }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Icons.Tile(e.Graphics, "disk", Icons.Teal, new RectangleF(20, 20, 50, 50), 10);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { titleFont.Dispose(); headFont.Dispose(); }
            base.Dispose(disposing);
        }

        // ---- reading and selection ----

        // Read every disk again; keep the same disk (and partition, by offset) selected when it is still there.
        private void Reload(int keepDisk, long keepOffset)
        {
            if (disk != null && keepDisk < 0) { keepDisk = disk.Number; keepOffset = part != null ? part.Offset : -1; }
            try { disks = PartitionTable.Read(); }
            catch (Exception ex) { disks = new List<PmDisk>(); Status("Could not read the drives: " + First(ex.Message), Theme.Bad); }
            disk = disks.Find(delegate(PmDisk d) { return d.Number == keepDisk; });
            if (disk == null && disks.Count > 0) disk = disks.Find(delegate(PmDisk d) { return !d.Protected; }) ?? disks[0];
            part = null;
            if (disk != null) part = disk.Parts.Find(delegate(PmPart p) { return p.Offset == keepOffset; });
            if (disk != null && part == null && disk.Parts.Count > 0) part = disk.Parts[0];
            Refill();
        }

        internal void SelectDisk(PmDisk d)
        {
            if (busy || d == null) return;
            disk = d; part = d.Parts.Count > 0 ? d.Parts[0] : null;
            Refill();
        }

        internal void SelectPart(PmPart p)
        {
            if (busy || p == null) return;
            part = p;
            Refill();
        }

        internal Color ColorOf(PmPart p)
        {
            if (p.IsFree) return Color.Empty;
            if (p.IsExtended || p.IsBootPart || p.Role == "Microsoft reserved") return Icons.Slate;
            int n = 0;
            foreach (PmPart q in disk.Parts)
            {
                if (q == p) break;
                if (!q.IsFree && !q.IsExtended && !q.IsBootPart && q.Role != "Microsoft reserved") n++;
            }
            return PartColors[n % PartColors.Length];
        }

        private void Refill()
        {
            if (disk == null)
            {
                lblDisk.Text = "No drives found"; lblFacts.Text = "Plug a drive in and press Refresh.";
            }
            else
            {
                lblDisk.Text = "Disk " + disk.Number + "  -  " + (disk.Name.Length > 0 ? disk.Name : "Unknown drive");
                lblFacts.Text = disk.Facts + "  -  " + disk.PartitionCount + " partition(s)";
            }
            int rows = disk == null ? 0 : disk.Parts.Count;
            partList.Height = Math.Max(partScroll.ClientSize.Height, rows * PmPartList.RowH);
            partList.Width = partScroll.ClientSize.Width - (rows * PmPartList.RowH > partScroll.Height ? SystemInformation.VerticalScrollBarWidth : 0);
            diskList.Invalidate(); map.Invalidate(); partList.Invalidate();
            UpdateButtons();
        }

        private void UpdateButtons()
        {
            bool d = disk != null && !busy, p = d && part != null;
            bool usable = d && !disk.IsOffline && !disk.IsReadOnly && !disk.Blank;
            btnCreate.Enabled = usable && p && part.IsFree && CreateBlockReason() == null;
            btnFormat.Enabled = usable && p && !part.IsFree && !part.IsExtended && !part.Protected;
            btnResize.Enabled = usable && p && !part.IsFree && !part.IsExtended;
            btnLetter.Enabled = usable && p && !part.IsFree && !part.IsExtended;
            btnDelete.Enabled = usable && p && !part.IsFree && !part.Protected;
            btnErase.Enabled = d && !disk.Protected && !disk.IsReadOnly;
            btnErase.Text = d && disk.Blank ? "Initialize disk..." : "Erase / initialize disk...";
            btnToGpt.Enabled = d && !disk.Protected && !disk.IsReadOnly && !disk.Blank;
            btnToGpt.Text = d && disk.Style == "GPT" ? "Convert to MBR..." : "Convert to GPT...";
            btnOnline.Visible = d && (disk.IsOffline || disk.IsReadOnly);
            btnRefresh.Enabled = !busy;
            lblWhat.ForeColor = Theme.Sub;
            lblWhat.Text = Describe();
            if (d && disk.Protected && (part == null || part.Protected)) lblWhat.ForeColor = Theme.Warn;
        }

        private string Describe()
        {
            if (disk == null) return "";
            if (disk.Blank) return "This disk is not initialized yet (no partition table). Initialize it as GPT (modern PCs) or MBR (old PCs) to use it.";
            if (disk.IsOffline) return "Windows has this disk offline. Bring it online to see and change its partitions.";
            if (part == null) return "No partitions. Erase / initialize the disk, or create a partition in its free space.";
            if (part.IsFree)
            {
                string why = CreateBlockReason();
                return Util.Size(part.Size) + " of unallocated space." + (why != null ? " " + why : " Create a partition here.");
            }
            string s = part.Role + (part.FileSystem.Length > 0 ? ", " + part.FileSystem : part.IsExtended ? "" : ", no file system") +
                       ", " + Util.Size(part.Size) + (part.Used >= 0 ? " (" + Util.Size(part.Used) + " used)" : "") + ".";
            if (part.Protected) s += " Protected: " + part.ProtectedWhy + " - it can be resized or get another letter, but never be deleted or formatted here.";
            else if (part.IsBootPart) s += " Windows needs this partition to start - change it only if you know why.";
            return s;
        }

        private string CreateBlockReason()
        {
            if (disk == null || part == null || !part.IsFree) return null;
            if (disk.Style == "MBR" && !part.InExtended && disk.PrimaryCount >= 4) return "MBR disks hold at most 4 primary partitions - delete one, or convert the disk to GPT.";
            if (part.Size < 2 * PartitionTable.MB) return "Too small for a partition.";
            return null;
        }

        private void Status(string text, Color color) { lblStatus.ForeColor = color; lblStatus.Text = text; }
        private static string First(string s) { return (s ?? "").Replace("\r", "").Split('\n')[0]; }

        // ---- running a change ----

        private void Change(string doing, PmDisk d, PmPart p, string script, string done)
        {
            if (busy) return;
            busy = true; UseWaitCursor = true;
            Status(doing, Theme.Sub);
            UpdateButtons(); diskList.Invalidate();
            int keepDisk = d.Number; long keepOffset = p != null ? p.Offset : -1;
            if (log != null) log("Partition manager: " + doing);
            Thread t = new Thread(delegate()
            {
                string err = null;
                try { PartitionOps.Run(d, p, script); }
                catch (Exception ex) { err = ex.Message; }
                Ui(delegate
                {
                    busy = false; UseWaitCursor = false;
                    Reload(keepDisk, keepOffset);
                    if (err == null) { Status(done, Theme.Ok); if (log != null) log("Partition manager: " + done); }
                    else
                    {
                        Status("That did not work: " + First(err), Theme.Bad);
                        if (log != null) log("Partition manager: FAILED - " + err);
                        MessageBox.Show(this, err, "Partition manager", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                });
            });
            t.IsBackground = true; t.Start();
        }

        private void Ui(MethodInvoker m) { try { if (!IsDisposed && IsHandleCreated) BeginInvoke(m); } catch (Exception) { } }

        private string Where(PmPart p)
        {
            return (p.Letter != '\0' ? p.Letter + ": " : "") + (p.Label.Length > 0 ? "\"" + p.Label + "\" " : "") +
                   "(partition " + p.Number + " on disk " + disk.Number + ", " + Util.Size(p.Size) + ")";
        }

        private string Loses(PmPart p)
        {
            return p.Used > 0 ? "Everything on it - " + Util.Size(p.Used) + " of files - is lost." : "Anything on it is lost.";
        }

        // ---- the actions ----

        private void DoCreate()
        {
            PmDisk d = disk; PmPart gap = part;
            long maxMb = Math.Max(1, (gap.Offset + gap.Size) / PartitionTable.MB - (gap.Offset + PartitionTable.MB - 1) / PartitionTable.MB);
            PmDialog dlg = new PmDialog("Create a partition", "In the " + Util.Size(gap.Size) + " of free space on disk " + d.Number + ".", "Create");
            NumericUpDown size = dlg.SizeBox(maxMb, maxMb);
            ComboBox kind = null;
            if (d.Style == "GPT" && !gap.InExtended) kind = dlg.Combo("Type", new string[] { "Data (Basic data)", "EFI system partition (for booting UEFI)" }, 0);
            ComboBox fs = dlg.Combo("File system", new string[] { "NTFS", "exFAT", "FAT32", "None (leave unformatted)" }, 0);
            TextBox label = dlg.TextField("Name (label)", "New Volume");
            ComboBox letter = dlg.Letters("Drive letter", '\0', true);
            if (kind != null) kind.SelectedIndexChanged += delegate { bool efi = kind.SelectedIndex == 1; fs.Enabled = !efi; letter.Enabled = !efi; if (efi && size.Value > 300) size.Value = Math.Min(260, size.Maximum); };
            dlg.Hint("FAT32 is for small drives and old devices (Windows formats it only up to 32 GB). Use NTFS for Windows, exFAT to share with a Mac or a TV.");
            using (dlg)
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                bool efi = kind != null && kind.SelectedIndex == 1;
                string f = efi ? "FAT32" : fs.SelectedIndex == 3 ? null : (string)fs.SelectedItem;
                if (f == "FAT32" && !efi && size.Value > 32768 && !Ask("Windows can format FAT32 only up to 32 GB, so this will probably fail. Try anyway?")) return;
                char l = PmDialog.LetterOf(letter);
                string script = PartitionOps.Create(d, gap, (long)size.Value, efi ? "efi" : "data", f, label.Text, l);
                Change("Creating a " + Util.Size((long)size.Value * PartitionTable.MB) + " partition on disk " + d.Number + "...", d, gap, script,
                       "Created a " + Util.Size((long)size.Value * PartitionTable.MB) + " partition on disk " + d.Number + ".");
            }
        }

        private void DoFormat()
        {
            PmDisk d = disk; PmPart p = part;
            PmDialog dlg = new PmDialog("Format " + p.Title, Where(p) + ". " + Loses(p), "Format");
            dlg.Danger = "FORMAT";
            int cur = p.FileSystem == "exFAT" ? 1 : p.FileSystem.StartsWith("FAT") ? 2 : 0;
            if (p.Role == "EFI system") cur = 2;
            ComboBox fs = dlg.Combo("File system", new string[] { "NTFS", "exFAT", "FAT32" }, cur);
            TextBox label = dlg.TextField("Name (label)", p.Label);
            CheckBox quick = dlg.Check("Quick format (a full format also checks every sector, and can take hours)", true);
            if (p.IsBootPart) dlg.Hint("This is a " + p.Role + " partition - Windows may not start without it.", true);
            using (dlg)
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                string f = (string)fs.SelectedItem;
                Change("Formatting " + p.Title + " as " + f + "...", d, p, PartitionOps.Format(d, p, f, label.Text, quick.Checked, true), p.Title + " is formatted as " + f + ".");
            }
        }

        private void DoResize()
        {
            PmDisk d = disk; PmPart p = part;
            long min = 0, max = 0; string err = null;
            Status("Working out how far " + p.Title + " can shrink and grow...", Theme.Sub);
            Cursor = Cursors.WaitCursor; Application.DoEvents();
            try { PartitionTable.SupportedSize(d.Number, p.Number, out min, out max); }
            catch (Exception ex) { err = First(ex.Message); }
            Cursor = Cursors.Default;
            if (err != null)
            {
                // Without Windows' answer: no shrinking, growing only into the free space right after it.
                min = p.Size; max = p.Size;
                int i = d.Parts.IndexOf(p);
                if (i >= 0 && i + 1 < d.Parts.Count && d.Parts[i + 1].IsFree && d.Parts[i + 1].InExtended == p.IsLogical) max += d.Parts[i + 1].Size;
            }
            Status("", Theme.Sub);
            long curMb = p.Size / PartitionTable.MB, minMb = (min + PartitionTable.MB - 1) / PartitionTable.MB, maxMb = max / PartitionTable.MB;
            minMb = Math.Min(minMb, curMb); maxMb = Math.Max(maxMb, curMb);
            if (minMb >= maxMb) { Info(p.Title + " cannot be resized: " + (err ?? "it cannot shrink, and there is no free space right after it.")); return; }
            PmDialog dlg = new PmDialog("Resize " + p.Title, Where(p) + ".", "Resize");
            NumericUpDown size = dlg.SizeBox(maxMb, curMb);
            size.Minimum = minMb;
            dlg.Hint("Smallest: " + Util.Size(minMb * PartitionTable.MB) + " (files that cannot move set this).  Largest: " + Util.Size(maxMb * PartitionTable.MB) +
                     " (only free space right after it counts).  Shrinking leaves the space free after it; growing uses free space after it.");
            if (p.FileSystem.Length > 0 && p.FileSystem != "NTFS") dlg.Hint("Windows resizes only NTFS (and empty) partitions - " + p.FileSystem + " will probably refuse.", true);
            dlg.Hint("Your files stay where they are, but a power cut in the middle can damage the partition: back it up first.", true);
            using (dlg)
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                long n = (long)size.Value;
                if (n == curMb) return;
                Change((n < curMb ? "Shrinking " : "Growing ") + p.Title + " to " + Util.Size(n * PartitionTable.MB) + "...", d, p,
                       PartitionOps.Resize(d, p, n), p.Title + " is now " + Util.Size(n * PartitionTable.MB) + ".");
            }
        }

        private void DoLetter()
        {
            PmDisk d = disk; PmPart p = part;
            if (p.Protected && p.Letter != '\0') { Info(p.Title + " keeps its letter: " + p.ProtectedWhy + "."); return; }
            PmDialog dlg = new PmDialog("Drive letter for " + p.Title, Where(p) + ". Programs and shortcuts that use the old letter stop finding their files.", "Change");
            ComboBox letter = dlg.Letters("Drive letter", p.Letter, false);
            using (dlg)
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                char l = PmDialog.LetterOf(letter);
                if (l == p.Letter) return;
                Change(l == '\0' ? "Removing the letter " + p.Letter + ":..." : "Giving " + p.Title + " the letter " + l + ":...", d, p, PartitionOps.SetLetter(d, p, l),
                       l == '\0' ? "Removed the drive letter." : "The partition is now " + l + ":.");
            }
        }

        private void DoDelete()
        {
            PmDisk d = disk; PmPart p = part;
            if (p.IsExtended && d.Parts.Exists(delegate(PmPart q) { return q.IsLogical; })) { Info("Delete the logical partitions inside the extended partition first."); return; }
            PmDialog dlg = new PmDialog("Delete " + p.Title, Where(p) + ". " + Loses(p) + " The space becomes unallocated.", "Delete");
            dlg.Danger = "DELETE";
            if (p.IsBootPart) dlg.Hint("This is a " + p.Role + " partition. Windows on this disk may not start without it.", true);
            using (dlg)
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                Change("Deleting " + p.Title + "...", d, p, PartitionOps.Delete(d, p), "Deleted " + p.Title + ".");
            }
        }

        private void DoErase(string style0)
        {
            PmDisk d = disk;
            int n = d.PartitionCount;
            PmDialog dlg = new PmDialog(d.Blank ? "Initialize disk " + d.Number : "Erase disk " + d.Number,
                "Disk " + d.Number + "  -  " + d.Name + "  -  " + Util.Size(d.Size) + ".  " +
                (n > 0 ? "ALL " + n + " partition(s) on it and every file are wiped; the disk is left empty with a new partition table." : "The disk gets a new, empty partition table."),
                d.Blank ? "Initialize" : "Erase");
            if (n > 0) dlg.Danger = "ERASE " + d.Number;
            if (style0 == "MBR" && n > 0) dlg.Hint("Windows has no tool that turns GPT into MBR and keeps the files, so the disk is erased. Back up what you need first.", true);
            dlg.Radio("GPT - for PCs from about 2012 on (UEFI), and any disk over 2 TB", style0 != "MBR");
            RadioButton mbr = dlg.Radio("MBR - for old PCs that start in Legacy / BIOS mode", style0 == "MBR");
            if (d.Size > 2199023255552L) dlg.Hint("MBR can use only the first 2 TB of this " + Util.Size(d.Size) + " disk.", true);
            using (dlg)
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                string style = mbr.Checked ? "MBR" : "GPT";
                Change((d.Blank ? "Initializing" : "Erasing") + " disk " + d.Number + " as " + style + "...", d, null, PartitionOps.Erase(d, style),
                       "Disk " + d.Number + " is now an empty " + style + " disk.");
            }
        }

        private void DoToGpt()
        {
            PmDisk d = disk;
            if (d.PartitionCount == 0) { Change("Converting disk " + d.Number + " to GPT...", d, null, PartitionOps.Erase(d, "GPT"), "Disk " + d.Number + " is now GPT."); return; }
            using (PmDialog dlg = new PmDialog("Convert disk " + d.Number + " to GPT",
                "Windows can convert a disk to GPT and keep its files only when Windows is installed on it (mbr2gpt, the same as Tools > Convert to UEFI). " +
                "For any other disk the only way is to erase it.", "Continue"))
            {
                RadioButton keep = dlg.Radio("Keep everything - this disk has Windows on it (mbr2gpt; it checks first and changes nothing if it cannot)", true);
                dlg.Radio("Erase the disk and make it an empty GPT disk", false);
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                if (keep.Checked) { ConvertToGptDisk = d.Number; DialogResult = DialogResult.OK; Close(); return; }
            }
            DoErase("GPT");
        }

        private void Info(string text) { MessageBox.Show(this, text, "Partition manager", MessageBoxButtons.OK, MessageBoxIcon.Information); }
        private bool Ask(string text) { return MessageBox.Show(this, text, "Partition manager", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes; }
    }

    // ---- the painted parts ----

    // The disks, one row each: a drive tile, name, size and style, and why it is protected.
    internal sealed class PmDiskList : Control, IThemed
    {
        private readonly PartitionManagerForm owner;
        private int hover = -1;
        private Font bold;
        private const int RowH = 70;

        public PmDiskList(PartitionManagerForm owner)
        {
            this.owner = owner;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        public void ThemeChanged() { Invalidate(); }

        private int Row(int y) { int h = Theme.S(RowH); return y / h; }

        protected override void OnMouseMove(MouseEventArgs e) { int r = Row(e.Y); if (r != hover) { hover = r; Invalidate(); } }
        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            int r = Row(e.Y);
            if (r >= 0 && r < owner.Disks.Count) owner.SelectDisk(owner.Disks[r]);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(t.Card)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (bold == null) bold = new Font(Font, FontStyle.Bold);
            int h = Theme.S(RowH), y = 0;
            for (int i = 0; i < owner.Disks.Count; i++, y += h)
            {
                PmDisk d = owner.Disks[i];
                Rectangle r = new Rectangle(0, y + 2, Width - 1, h - 4);
                bool sel = d == owner.Disk;
                if (sel || i == hover) Theme.FillRound(g, sel ? t.NavSel : t.NavHover, r, Theme.S(6));
                if (sel) Theme.FillRound(g, t.Accent, new RectangleF(r.X + 1, r.Y + h / 2 - Theme.S(10), Theme.S(3), Theme.S(16)), Theme.S(2));
                Color tile = d.Bus == "USB" || d.Bus == "SD card" ? Icons.Pink : d.Bus == "Virtual disk file" || d.Bus == "Virtual" ? Icons.Purple : Icons.Blue;
                Icons.Tile(g, d.Bus == "USB" ? "usb" : "disk", tile, new RectangleF(r.X + Theme.S(10), r.Y + (r.Height - Theme.S(34)) / 2f, Theme.S(34), Theme.S(34)), Theme.S(6));
                int x = r.X + Theme.S(54), w = r.Right - x - Theme.S(6);
                Theme.Write(g, "Disk " + d.Number + "  " + (d.Name.Length > 0 ? d.Name : "Unknown drive"), bold, t.Text, new Rectangle(x, r.Y + Theme.S(6), w, Theme.S(18)), false);
                Theme.Write(g, Util.Size(d.Size) + "  -  " + (d.Blank ? "not initialized" : d.Style) + "  -  " + d.Bus, Font, t.Sub, new Rectangle(x, r.Y + Theme.S(24), w, Theme.S(18)), false);
                string tag = d.Protected ? (d.ProtectedWhy.IndexOf("DriveCloner") >= 0 ? "DriveCloner runs from it - protected" : "This PC's Windows - protected")
                           : d.IsOffline ? "Offline" : d.Blank ? "Needs initializing" : d.PartitionCount + " partition(s)";
                Theme.Write(g, tag, Font, d.Protected || d.IsOffline || d.Blank ? t.Warn : t.Sub, new Rectangle(x, r.Y + Theme.S(42), w, Theme.S(18)), false);
            }
            if (owner.Disks.Count == 0) Theme.Write(g, "No drives found.", Font, t.Sub, new Rectangle(8, 8, Width - 16, 20), false);
        }

        protected override void Dispose(bool disposing) { if (disposing && bold != null) bold.Dispose(); base.Dispose(disposing); }
    }

    // The selected disk as a bar of partitions, sized by share (small ones keep a readable minimum). Click to select.
    internal sealed class PmMap : Control, IThemed
    {
        private readonly PartitionManagerForm owner;
        private readonly List<KeyValuePair<RectangleF, PmPart>> hits = new List<KeyValuePair<RectangleF, PmPart>>();
        private Font bold;

        public PmMap(PartitionManagerForm owner)
        {
            this.owner = owner;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        public void ThemeChanged() { Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            foreach (KeyValuePair<RectangleF, PmPart> h in hits) if (h.Key.Contains(e.Location)) { owner.SelectPart(h.Value); return; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(t.Card)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (bold == null) bold = new Font(Font, FontStyle.Bold);
            hits.Clear();
            PmDisk d = owner.Disk;
            RectangleF bar = new RectangleF(1, 1, Width - 3, Height - 3);
            if (d == null || d.Blank || d.IsOffline || d.Parts.Count == 0)
            {
                Theme.Card(g, bar, Theme.S(6), t.Free, t.Line);
                string s = d == null ? "" : d.Blank ? "Not initialized" : d.IsOffline ? "Offline" : "Empty - no partitions";
                Theme.Write(g, s, Font, t.Sub, Rectangle.Round(RectangleF.Inflate(bar, -10, -6)), false);
                return;
            }
            List<PmPart> segs = d.Parts.FindAll(delegate(PmPart p) { return !p.IsExtended; });
            float minW = Theme.S(58), gap = Theme.S(4);
            double big = 0; int small = 0;
            foreach (PmPart p in segs) { if ((double)p.Size / d.Size * bar.Width < minW) small++; else big += p.Size; }
            float room = bar.Width - small * minW - gap * (segs.Count - 1), x = bar.X;
            foreach (PmPart p in segs)
            {
                float w = (double)p.Size / d.Size * bar.Width < minW ? minW : (float)(p.Size / Math.Max(1.0, big) * room);
                RectangleF r = new RectangleF(x, bar.Y, Math.Max(4, w), bar.Height);
                Color c = owner.ColorOf(p);
                bool sel = p == owner.Part;
                if (p.IsFree)
                {
                    Theme.Card(g, r, Theme.S(6), t.Free, t.Line);
                    using (HatchBrush hb = new HatchBrush(HatchStyle.WideUpwardDiagonal, Color.FromArgb(40, t.Sub), Color.Transparent))
                    using (GraphicsPath path = Theme.Round(r, Theme.S(6))) g.FillPath(hb, path);
                }
                else
                {
                    Theme.Card(g, r, Theme.S(6), Color.FromArgb(Theme.IsDark ? 60 : 38, c), Color.FromArgb(120, c));
                    using (GraphicsPath top = Theme.Round(new RectangleF(r.X, r.Y, r.Width, Theme.S(7)), Theme.S(3)))
                    using (SolidBrush b = new SolidBrush(c)) g.FillPath(b, top);
                    if (p.Used >= 0 && p.Size > 0)
                    {
                        float uw = (float)(r.Width - Theme.S(12)) * (float)Math.Min(1.0, (double)p.Used / p.Size);
                        RectangleF track = new RectangleF(r.X + Theme.S(6), r.Bottom - Theme.S(10), r.Width - Theme.S(12), Theme.S(4));
                        if (track.Width > 8)
                        {
                            Theme.FillRound(g, Color.FromArgb(70, c), track, Theme.S(2));
                            if (uw > 1) Theme.FillRound(g, c, new RectangleF(track.X, track.Y, uw, track.Height), Theme.S(2));
                        }
                    }
                }
                if (r.Width > Theme.S(30))
                {
                    Rectangle tr = new Rectangle((int)r.X + Theme.S(6), (int)r.Y + Theme.S(10), (int)r.Width - Theme.S(10), Theme.S(18));
                    Theme.Write(g, p.IsFree ? "Free" : p.Letter != '\0' ? p.Letter + ":" : Short(p), bold, t.Text, tr, false);
                    tr.Y += Theme.S(17);
                    Theme.Write(g, Util.Size(p.Size), Font, t.Sub, tr, false);
                }
                if (sel)
                    using (Pen pen = new Pen(t.Accent, Theme.S(2)))
                    using (GraphicsPath path = Theme.Round(RectangleF.Inflate(r, -1, -1), Theme.S(6))) g.DrawPath(pen, path);
                hits.Add(new KeyValuePair<RectangleF, PmPart>(r, p));
                x += w + gap;
            }
        }

        private static string Short(PmPart p)
        {
            switch (p.Role) { case "EFI system": return "EFI"; case "Microsoft reserved": return "MSR"; case "Recovery": return "Recovery"; default: return p.Label.Length > 0 ? p.Label : "#" + p.Number; }
        }

        protected override void Dispose(bool disposing) { if (disposing && bold != null) bold.Dispose(); base.Dispose(disposing); }
    }

    // The selected disk's partitions and free space as a list: swatch, name, kind, file system, size and use.
    internal sealed class PmPartList : Control, IThemed
    {
        public const int RowH = 44;
        private readonly PartitionManagerForm owner;
        private int hover = -1;
        private Font bold;

        public PmPartList(PartitionManagerForm owner)
        {
            this.owner = owner;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        public void ThemeChanged() { Invalidate(); }

        private int Row(int y) { return y / Theme.S(RowH); }
        protected override void OnMouseMove(MouseEventArgs e) { int r = Row(e.Y); if (r != hover) { hover = r; Invalidate(); } }
        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            int r = Row(e.Y);
            if (owner.Disk != null && r >= 0 && r < owner.Disk.Parts.Count) owner.SelectPart(owner.Disk.Parts[r]);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(t.Card)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (bold == null) bold = new Font(Font, FontStyle.Bold);
            PmDisk d = owner.Disk;
            if (d == null) return;
            int h = Theme.S(RowH), y = 0;
            for (int i = 0; i < d.Parts.Count; i++, y += h)
            {
                PmPart p = d.Parts[i];
                Rectangle r = new Rectangle(0, y + 1, Width - 1, h - 2);
                bool sel = p == owner.Part;
                if (sel || i == hover) Theme.FillRound(g, sel ? t.NavSel : t.NavHover, r, Theme.S(6));
                int indent = p.IsLogical || (p.IsFree && p.InExtended) ? Theme.S(18) : 0;
                RectangleF sw = new RectangleF(r.X + Theme.S(10) + indent, r.Y + (r.Height - Theme.S(16)) / 2f, Theme.S(16), Theme.S(16));
                Color c = owner.ColorOf(p);
                if (p.IsFree) Theme.Card(g, sw, Theme.S(4), t.Free, t.CtlBorder); else Theme.FillRound(g, c, sw, Theme.S(4));
                int x = (int)sw.Right + Theme.S(10);
                int colKind = r.Right - Theme.S(330), colSize = r.Right - Theme.S(150);
                Theme.Write(g, p.Title, bold, t.Text, new Rectangle(x, r.Y + Theme.S(4), colKind - x - 6, Theme.S(18)), false);
                string flags = p.IsFree ? "" : p.Protected ? "Protected - " + p.ProtectedWhy : p.IsActive ? "Active (boots in Legacy mode)" : p.IsHidden ? "Hidden" : "Partition " + p.Number;
                Theme.Write(g, flags, Font, p.Protected ? t.Warn : t.Sub, new Rectangle(x, r.Y + Theme.S(22), colKind - x - 6, Theme.S(18)), false);
                Theme.Write(g, p.Role, Font, t.Text, new Rectangle(colKind, r.Y + Theme.S(4), colSize - colKind - 6, Theme.S(18)), false);
                Theme.Write(g, p.IsFree || p.IsExtended ? "" : p.FileSystem.Length > 0 ? p.FileSystem : "No file system", Font, t.Sub,
                            new Rectangle(colKind, r.Y + Theme.S(22), colSize - colKind - 6, Theme.S(18)), false);
                Theme.Write(g, Util.Size(p.Size), Font, t.Text, new Rectangle(colSize, r.Y + Theme.S(4), r.Right - colSize - Theme.S(10), Theme.S(18)), false);
                if (p.Used >= 0)
                {
                    RectangleF track = new RectangleF(colSize, r.Y + Theme.S(27), r.Right - colSize - Theme.S(14), Theme.S(5));
                    double share = p.Size > 0 ? (double)p.Used / p.Size : 0;
                    Theme.FillRound(g, t.Track, track, Theme.S(2));
                    Theme.FillRound(g, share > 0.9 ? t.Bad : c, new RectangleF(track.X, track.Y, Math.Max(2f, (float)(track.Width * Math.Min(1, share))), track.Height), Theme.S(2));
                }
            }
        }

        protected override void Dispose(bool disposing) { if (disposing && bold != null) bold.Dispose(); base.Dispose(disposing); }
    }

    // A small confirm dialog: a message, a few fields, and for destructive changes a word the user must type.
    internal sealed class PmDialog : Form
    {
        private readonly Label message = new Label();
        private readonly Button ok = new FluentButton(), cancel = new FluentButton();
        private readonly TextBox confirm = new TextBox();
        private readonly Label confirmLabel = new Label();
        private int y;
        private string danger;
        private bool laidOut;

        public PmDialog(string title, string text, string okText)
        {
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(520, 200);
            Font headFont = new Font(Font.FontFamily, Font.SizeInPoints + 3f, FontStyle.Bold);
            Label h = new Label(); h.Text = title; h.Font = headFont; h.SetBounds(20, 16, 480, 28);
            Disposed += delegate { headFont.Dispose(); };
            message.Text = text; message.SetBounds(20, 48, 480, 10);
            using (Graphics g = CreateGraphics()) message.Height = (int)Math.Ceiling(g.MeasureString(text, Font, 480).Height) + 4;
            y = message.Bottom + 12;
            ok.Text = okText; ((FluentButton)ok).Primary = true; ok.DialogResult = DialogResult.OK;
            cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel;
            AcceptButton = ok; CancelButton = cancel;
            Controls.AddRange(new Control[] { h, message, ok, cancel });
        }

        // A word the user must type before OK is allowed (destructive changes).
        public string Danger { get { return danger; } set { danger = value; } }

        private Label Caption(string text)
        {
            Label l = new Label(); l.Text = text; l.SetBounds(20, y + 4, 120, 20);
            Controls.Add(l);
            return l;
        }

        public NumericUpDown SizeBox(long maxMb, long valueMb)
        {
            Caption("Size (MB)");
            NumericUpDown n = new NumericUpDown();
            n.Minimum = 1; n.Maximum = Math.Max(1, maxMb); n.Value = Math.Max(1, Math.Min(maxMb, valueMb)); n.ThousandsSeparator = true;
            n.SetBounds(150, y, 150, 24);
            Label gb = new Label(); gb.ForeColor = Theme.Sub; gb.SetBounds(310, y + 4, 190, 20);
            EventHandler upd = delegate { gb.Text = "= " + Util.Size((long)n.Value * PartitionTable.MB) + "   (max " + Util.Size(maxMb * PartitionTable.MB) + ")"; };
            n.ValueChanged += upd; upd(null, null);
            Controls.Add(n); Controls.Add(gb);
            y += 34;
            return n;
        }

        public ComboBox Combo(string caption, string[] items, int selected)
        {
            Caption(caption);
            ComboBox c = new FluentCombo(); c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.Items.AddRange(items); c.SelectedIndex = selected;
            c.SetBounds(150, y, 350, 24);
            Controls.Add(c); y += 34;
            return c;
        }

        public TextBox TextField(string caption, string value)
        {
            Caption(caption);
            TextBox t = new TextBox(); t.Text = value; t.MaxLength = 32; t.SetBounds(150, y, 350, 24);
            Controls.Add(t); y += 34;
            return t;
        }

        public ComboBox Letters(string caption, char current, bool auto)
        {
            List<string> items = new List<string>();
            items.Add(auto ? "Next free letter" : "None (no drive letter)");
            if (current != '\0') items.Add(current + ":");
            foreach (char c in PartitionTable.FreeLetters()) items.Add(c + ":");
            return Combo(caption, items.ToArray(), current != '\0' ? 1 : 0);
        }

        public static char LetterOf(ComboBox c)
        {
            string s = c.SelectedItem as string;
            return s != null && s.Length == 2 && s[1] == ':' ? s[0] : '\0';
        }

        public CheckBox Check(string text, bool on)
        {
            CheckBox c = new FluentCheck(); c.Text = text; c.Checked = on; c.SetBounds(20, y, 480, 22);
            Controls.Add(c); y += 30;
            return c;
        }

        public RadioButton Radio(string text, bool on)
        {
            RadioButton r = new FluentRadio(); r.Text = text; r.Checked = on; r.SetBounds(20, y, 480, 26);
            Controls.Add(r); y += 30;
            return r;
        }

        public void Hint(string text) { Hint(text, false); }
        public void Hint(string text, bool warn)
        {
            Label l = new Label(); l.Text = text; l.ForeColor = warn ? Theme.Warn : Theme.Sub;
            using (Graphics g = CreateGraphics()) l.SetBounds(20, y, 480, (int)Math.Ceiling(g.MeasureString(text, Font, 480).Height) + 4);
            Controls.Add(l); y = l.Bottom + 8;
        }

        protected override void OnLoad(EventArgs e)
        {
            Layout2();
            base.OnLoad(e);
        }

        // Screenshots call this instead of ShowDialog.
        internal void Layout2()
        {
            if (laidOut) return;
            laidOut = true;
            if (danger != null)
            {
                confirmLabel.Text = "Type " + danger + " to confirm:"; confirmLabel.ForeColor = Theme.Bad;
                confirmLabel.SetBounds(20, y + 4, 230, 20);
                confirm.SetBounds(254, y, 246, 24);
                Controls.Add(confirmLabel); Controls.Add(confirm);
                ok.Enabled = false;
                confirm.TextChanged += delegate { ok.Enabled = string.Equals(confirm.Text.Trim(), danger, StringComparison.OrdinalIgnoreCase); };
                y += 36;
            }
            ok.SetBounds(306, y + 8, 94, 30); cancel.SetBounds(406, y + 8, 94, 30);
            ClientSize = new Size(520, y + 54);
            Theme.Apply(this);
        }
    }
}
