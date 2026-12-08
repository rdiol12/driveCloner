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
    // Tools > "Scan a drive for viruses": pick a drive, quick or full, ClamAV or this PC's Defender; results are listed
    // and can be moved to a quarantine folder on that drive.
    internal sealed class AntivirusForm : Form
    {
        private sealed class DriveChoice
        {
            public string Root, Text;
            public bool Windows;
            public override string ToString() { return Text; }
        }

        private readonly ComboBox cboDrive = new FluentCombo(), cboEngine = new FluentCombo(), cboSave = new FluentCombo();
        private readonly RadioButton rbQuick = new FluentRadio(), rbFull = new FluentRadio();
        private readonly Label lblDefs = new Label(), lblSave = new Label(), lblStatus = new Label(), lblFile = new Label(), lblTitle = new Label(), lblSub = new Label();
        private readonly Button btnDefs = new FluentButton(), btnScan = new FluentButton(), btnMove = new FluentButton(), btnReport = new FluentButton();
        private readonly FluentBar bar = new FluentBar();
        private readonly ListView list = new ListView();
        private readonly List<Threat> threats = new List<Threat>();
        private volatile bool cancel;
        private bool busy;
        private long done, total;
        private string lastFile = "", summary = "";
        private System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer();
        private Font titleFont, headFont;
        public static bool Preview { get; set; }   // screenshots: nothing is downloaded or scanned

        public AntivirusForm()
        {
            Text = "Virus scan";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(620, 700);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            titleFont = new Font(Font.FontFamily, Font.SizeInPoints + 5f, FontStyle.Bold);
            headFont = new Font(Font.FontFamily, Font.SizeInPoints + 1.5f, FontStyle.Bold);

            lblTitle.Text = "Virus scan"; lblTitle.Font = titleFont; lblTitle.SetBounds(84, 18, 500, 30);
            lblSub.Text = "Check a Windows drive for viruses while that Windows is not running, so its malware cannot hide or fight back. Nothing is deleted.";
            lblSub.ForeColor = Theme.Sub; lblSub.SetBounds(84, 48, 516, 36);

            // ---- card 1: what to scan ----
            RemoteCard what = new RemoteCard(); what.SetBounds(20, 96, 580, 150);
            Label h1 = new Label(); h1.Text = "What to scan"; h1.Font = headFont; h1.SetBounds(18, 14, 300, 24);
            Label ld = new Label(); ld.Text = "Drive"; ld.SetBounds(18, 49, 90, 20);
            cboDrive.DropDownStyle = ComboBoxStyle.DropDownList; cboDrive.SetBounds(110, 46, 452, 24);
            rbQuick.Text = "Quick - user folders, ProgramData, Program Files, drivers and tasks"; rbQuick.SetBounds(110, 78, 452, 22); rbQuick.Checked = true;
            rbFull.Text = "Full - every file on the drive (can take an hour or more)"; rbFull.SetBounds(110, 100, 452, 22);
            Label le = new Label(); le.Text = "Scanner"; le.SetBounds(18, 133, 90, 20);
            cboEngine.DropDownStyle = ComboBoxStyle.DropDownList; cboEngine.SetBounds(110, 130, 452, 24);
            what.Controls.AddRange(new Control[] { h1, ld, cboDrive, rbQuick, rbFull, le, cboEngine });
            what.Height = 168;

            // ---- card 2: definitions ----
            RemoteCard defs = new RemoteCard(); defs.SetBounds(20, 278, 580, 118);
            Label h2 = new Label(); h2.Text = "Virus definitions"; h2.Font = headFont; h2.SetBounds(18, 14, 300, 24);
            lblDefs.SetBounds(18, 42, 420, 36);
            btnDefs.SetBounds(446, 44, 116, 30);
            btnDefs.Click += delegate { GetDefinitions(); };
            lblSave.Text = "Save to"; lblSave.SetBounds(18, 83, 90, 20);
            cboSave.DropDownStyle = ComboBoxStyle.DropDownList; cboSave.SetBounds(110, 80, 452, 24);
            defs.Controls.AddRange(new Control[] { h2, lblDefs, btnDefs, lblSave, cboSave });

            // ---- card 3: results ----
            RemoteCard res = new RemoteCard(); res.SetBounds(20, 410, 580, 236);
            Label h3 = new Label(); h3.Text = "Results"; h3.Font = headFont; h3.SetBounds(18, 14, 300, 24);
            bar.SetBounds(18, 44, 544, 6);
            lblStatus.SetBounds(18, 56, 544, 20);
            lblFile.ForeColor = Theme.Sub; lblFile.SetBounds(18, 76, 544, 18); lblFile.AutoEllipsis = true;
            list.View = View.Details; list.FullRowSelect = true; list.CheckBoxes = true; list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            list.BorderStyle = BorderStyle.None;
            list.Columns.Add("Threat", 200); list.Columns.Add("File", 320);
            list.SetBounds(18, 98, 544, 92);
            btnMove.Text = "Move ticked to quarantine"; btnMove.SetBounds(18, 196, 200, 30); btnMove.Enabled = false;
            btnMove.Click += delegate { MoveTicked(); };
            btnReport.Text = "Save report..."; btnReport.SetBounds(226, 196, 120, 30); btnReport.Enabled = false;
            btnReport.Click += delegate { SaveReport(); };
            res.Controls.AddRange(new Control[] { h3, bar, lblStatus, lblFile, list, btnMove, btnReport });

            btnScan.Text = "Scan"; ((FluentButton)btnScan).Primary = true; btnScan.SetBounds(410, 658, 92, 30);
            btnScan.Click += delegate { if (busy) { cancel = true; btnScan.Enabled = false; } else StartScan(); };
            Button close = new FluentButton(); close.Text = "Close"; close.DialogResult = DialogResult.Cancel; close.SetBounds(510, 658, 90, 30);
            CancelButton = close;
            Controls.AddRange(new Control[] { lblTitle, lblSub, what, defs, res, btnScan, close });

            FillDrives();
            cboEngine.Items.Add("ClamAV " + Antivirus.ClamVersion + " - free, open source, works on the rescue USB");
            if (Antivirus.DefenderExe() != null) cboEngine.Items.Add("Microsoft Defender - the one built into this PC's Windows");
            cboEngine.SelectedIndex = 0;
            cboEngine.SelectedIndexChanged += delegate { ShowDefs(); };
            foreach (string r in ToolStore.SaveRoots()) cboSave.Items.Add(new KeyValuePair<string, string>(r, ToolStore.Describe(r)));
            cboSave.DisplayMember = "Value";
            if (cboSave.Items.Count > 0) cboSave.SelectedIndex = 0;
            ShowDefs();
            lblStatus.Text = "Pick a drive and press Scan.";

            tick.Interval = 300;
            tick.Tick += delegate { ShowProgress(); };
            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (busy) { cancel = true; e.Cancel = true; lblStatus.Text = "Stopping..."; }
            };
            Theme.Apply(this);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            ToolIcons.Tile(e.Graphics, "shield", Icons.Green, new RectangleF(20, 20, 50, 50));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { titleFont.Dispose(); headFont.Dispose(); tick.Dispose(); }
            base.Dispose(disposing);
        }

        private bool UseDefender { get { return cboEngine.SelectedIndex == 1; } }

        private void FillDrives()
        {
            cboDrive.Items.Clear();
            string sys = "";
            try { sys = Path.GetPathRoot(Environment.SystemDirectory) ?? ""; } catch (Exception) { }
            DriveChoice pick = null;
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady || (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable)) continue;
                    bool self = d.Name.Equals(sys, StringComparison.OrdinalIgnoreCase);
                    if (self && WinPeBuilder.IsWinPe()) continue;   // the rescue environment's own RAM drive
                    DriveChoice c = new DriveChoice();
                    c.Root = d.Name;
                    c.Windows = File.Exists(Path.Combine(d.Name, @"Windows\System32\config\SYSTEM"));
                    string label = d.VolumeLabel.Length > 0 ? d.VolumeLabel : d.DriveType == DriveType.Removable ? "USB drive" : "Drive";
                    c.Text = d.Name.TrimEnd('\\') + "  " + label + (c.Windows ? (self ? "  -  the Windows running now" : "  -  has Windows") : "") +
                             "  (" + ToolStore.Size(d.TotalSize - d.TotalFreeSpace) + " used)";
                    cboDrive.Items.Add(c);
                    if (pick == null && c.Windows && !self) pick = c;
                }
                catch (Exception) { }
            }
            if (pick != null) cboDrive.SelectedItem = pick;
            else if (cboDrive.Items.Count > 0) cboDrive.SelectedIndex = 0;
        }

        // Screenshots: a drive that is not on this machine.
        internal void AddDrive(string root, string text, bool windows)
        {
            DriveChoice c = new DriveChoice(); c.Root = root; c.Text = text; c.Windows = windows;
            cboDrive.Items.Insert(0, c); cboDrive.SelectedIndex = 0;
        }

        private void ShowDefs()
        {
            if (UseDefender)
            {
                lblDefs.ForeColor = Theme.Sub;
                lblDefs.Text = "Defender keeps its own definitions. Update them before scanning if this PC was offline for a while.";
                btnDefs.Text = "Update now"; lblSave.Visible = cboSave.Visible = false;
                return;
            }
            string home = Antivirus.ClamHome;
            DateTime? when = Antivirus.DefinitionsDate(home);
            lblSave.Visible = cboSave.Visible = home == null;
            if (home == null)
            {
                lblDefs.ForeColor = Theme.Sub;
                lblDefs.Text = "ClamAV is not downloaded yet: about 100 MB for the scanner plus 400 MB of definitions. Put it on the USB stick so the rescue USB has it too.";
                btnDefs.Text = "Download";
            }
            else if (when == null)
            {
                lblDefs.ForeColor = Theme.Warn;
                lblDefs.Text = "ClamAV is in " + home + " but has no definitions yet (about 400 MB).";
                btnDefs.Text = "Download";
            }
            else
            {
                int age = (int)(DateTime.Now - when.Value).TotalDays;
                lblDefs.ForeColor = age > 7 ? Theme.Warn : Theme.Ok;
                lblDefs.Text = "Definitions from " + when.Value.ToString("d MMM yyyy", CultureInfo.CurrentCulture) +
                               (age <= 0 ? " (today)" : " (" + age + (age == 1 ? " day" : " days") + " old)") +
                               (age > 7 ? " - update them if there is internet." : ".") + "  " + home;
                btnDefs.Text = "Update now";
            }
        }

        // Screenshots: show definitions as if downloaded.
        internal void FakeDefinitions(string text) { lblDefs.ForeColor = Theme.Ok; lblDefs.Text = text; btnDefs.Text = "Update now"; lblSave.Visible = cboSave.Visible = false; }

        private void GetDefinitions()
        {
            if (busy || Preview) return;
            bool defender = UseDefender;
            string root = null;
            if (!defender && Antivirus.ClamHome == null)
            {
                if (cboSave.SelectedItem == null) { Bad("There is no drive to save ClamAV to."); return; }
                root = ((KeyValuePair<string, string>)cboSave.SelectedItem).Key;
            }
            Busy(true, "Stop");
            cancel = false;
            Thread t = new Thread(delegate()
            {
                string err = null;
                Action<string> status = delegate(string s) { Ui(delegate { lblStatus.ForeColor = Theme.Sub; lblStatus.Text = s; }); };
                Func<bool> stop = delegate { return cancel; };
                try
                {
                    if (defender) Antivirus.UpdateDefender(status, stop);
                    else
                    {
                        string home = Antivirus.ClamHome ?? Antivirus.InstallClam(root, status, stop);
                        status("Downloading the virus definitions (freshclam)...");
                        Antivirus.UpdateClam(home, status, stop);
                    }
                }
                catch (OperationCanceledException) { err = "Stopped."; }
                catch (Exception ex) { err = ex.Message.Split('\r')[0]; }
                Ui(delegate
                {
                    Busy(false, null);
                    ShowDefs();
                    if (err != null) Bad(err);
                    else { lblStatus.ForeColor = Theme.Ok; lblStatus.Text = "Definitions are up to date."; }
                });
            });
            t.IsBackground = true; t.Start();
        }

        private void StartScan()
        {
            if (Preview) return;
            DriveChoice d = cboDrive.SelectedItem as DriveChoice;
            if (d == null) { Bad("Pick a drive to scan."); return; }
            bool defender = UseDefender;
            string home = Antivirus.ClamHome;
            if (!defender && Antivirus.DefinitionsDate(home) == null) { Bad("Download ClamAV and its definitions first (Virus definitions > Download)."); return; }
            List<string> targets = rbQuick.Checked && d.Windows ? Antivirus.QuickTargets(d.Root) : new List<string> { d.Root };
            if (!defender && ToolStore.MemoryBytes() > 0 && ToolStore.MemoryBytes() < 2048L * 1048576L)
                lblStatus.Text = "This PC has less than 2 GB of memory; ClamAV needs about 1.5 GB, so it may fail.";

            threats.Clear(); list.Items.Clear();
            btnMove.Enabled = btnReport.Enabled = false;
            done = 0; total = 0; lastFile = ""; summary = "";
            cancel = false;
            Busy(true, "Stop");
            bar.Style = ProgressBarStyle.Marquee;
            tick.Start();
            DateTime started = DateTime.Now;

            Thread counter = new Thread(delegate() { Antivirus.CountFiles(targets, delegate { return cancel || !busy; }, delegate(long n) { Interlocked.Exchange(ref total, n); }); });
            counter.IsBackground = true; counter.Priority = ThreadPriority.BelowNormal; counter.Start();

            Thread t = new Thread(delegate()
            {
                string err = null, sum = null;
                Action<string> file = delegate(string f) { Interlocked.Increment(ref done); lastFile = f; };
                Action<Threat> found = delegate(Threat th) { Ui(delegate { AddThreat(th); }); };
                try
                {
                    sum = defender ? Antivirus.ScanDefender(targets, delegate { return cancel; }, file, found)
                                   : Antivirus.ScanClam(home, targets, delegate { return cancel; }, file, found);
                }
                catch (OperationCanceledException) { err = "Scan stopped."; }
                catch (Exception ex) { err = ex.Message.Split('\r')[0]; }
                TimeSpan took = DateTime.Now - started;
                Ui(delegate
                {
                    tick.Stop();
                    Busy(false, null);
                    bar.Style = ProgressBarStyle.Blocks; bar.Value = err == null ? bar.Maximum : 0;
                    lblFile.Text = "";
                    summary = (sum ?? err) + "  (" + (int)took.TotalMinutes + " min " + took.Seconds + " s)";
                    btnReport.Enabled = true;
                    if (err != null) Bad(err);
                    else if (threats.Count == 0) { lblStatus.ForeColor = Theme.Ok; lblStatus.Text = "No threats found. " + summary; }
                    else { lblStatus.ForeColor = Theme.Bad; lblStatus.Text = threats.Count + " found - tick what to move to quarantine. " + summary; }
                });
            });
            t.IsBackground = true; t.Start();
        }

        private void ShowProgress()
        {
            long d = Interlocked.Read(ref done), n = Interlocked.Read(ref total);
            if (UseDefender) { lblStatus.ForeColor = Theme.Sub; lblStatus.Text = "Microsoft Defender is scanning... " + (threats.Count > 0 ? threats.Count + " found so far." : ""); return; }
            if (n > 0 && d <= n) { bar.Style = ProgressBarStyle.Blocks; bar.Maximum = 1000; bar.Value = (int)(d * 1000 / n); }
            lblStatus.ForeColor = threats.Count > 0 ? Theme.Bad : Theme.Sub;
            lblStatus.Text = "Checked " + d.ToString("N0") + (n > 0 ? " of about " + n.ToString("N0") : "") + " files" +
                             (threats.Count > 0 ? "  -  " + threats.Count + " found" : "  -  nothing found so far");
            lblFile.Text = lastFile;
        }

        internal void AddThreat(Threat th)
        {
            threats.Add(th);
            ListViewItem it = new ListViewItem(th.Name);
            it.SubItems.Add(th.File);
            it.Tag = th; it.Checked = true;
            it.ForeColor = Theme.Bad;
            list.Items.Add(it);
            btnMove.Enabled = !busy;
        }

        private void MoveTicked()
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            int moved = 0, failed = 0;
            StringBuilder why = new StringBuilder();
            foreach (ListViewItem it in list.Items)
            {
                Threat th = (Threat)it.Tag;
                if (!it.Checked || th.Moved != null) continue;
                string problem;
                try { problem = Antivirus.Quarantine(th, stamp); }
                catch (Exception ex) { problem = ex.Message.Split('\r')[0]; }
                if (problem == null) { moved++; it.ForeColor = Theme.Sub; it.Text = th.Name + "  (moved)"; it.Checked = false; }
                else { failed++; if (why.Length == 0) why.Append(Path.GetFileName(th.File) + ": " + problem); }
            }
            if (failed > 0) Bad(moved + " moved to \\DriveCloner-Quarantine on that drive; " + failed + " could not be: " + why);
            else { lblStatus.ForeColor = Theme.Ok; lblStatus.Text = moved + " moved to \\DriveCloner-Quarantine\\" + stamp + " on that drive (quarantine.txt lists where each came from)."; }
        }

        private void SaveReport()
        {
            using (SaveFileDialog sf = new SaveFileDialog())
            {
                sf.Filter = "Text file (*.txt)|*.txt";
                sf.FileName = "virus-scan-" + DateTime.Now.ToString("yyyy-MM-dd-HHmm", CultureInfo.InvariantCulture) + ".txt";
                if (sf.ShowDialog(this) != DialogResult.OK) return;
                StringBuilder r = new StringBuilder();
                DriveChoice d = cboDrive.SelectedItem as DriveChoice;
                r.AppendLine("DriveCloner virus scan - " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
                r.AppendLine("Drive: " + (d == null ? "?" : d.Text) + (rbQuick.Checked ? "  (quick)" : "  (full)"));
                r.AppendLine("Scanner: " + cboEngine.Text);
                r.AppendLine(summary);
                r.AppendLine();
                foreach (Threat th in threats) r.AppendLine(th.Name + "\t" + th.File + (th.Moved != null ? "\t(moved to " + th.Moved + ")" : ""));
                try { File.WriteAllText(sf.FileName, r.ToString(), Encoding.UTF8); }
                catch (Exception ex) { Bad(ex.Message); }
            }
        }

        private void Busy(bool on, string scanText)
        {
            busy = on;
            btnScan.Enabled = true;
            btnScan.Text = on ? "Stop" : "Scan";
            btnDefs.Enabled = cboDrive.Enabled = cboEngine.Enabled = rbQuick.Enabled = rbFull.Enabled = cboSave.Enabled = !on;
            if (!on) btnMove.Enabled = threats.Count > 0;
        }

        private void Bad(string text) { lblStatus.ForeColor = Theme.Bad; lblStatus.Text = text; }

        private void Ui(MethodInvoker m)
        {
            try { if (!IsDisposed && IsHandleCreated) BeginInvoke(m); } catch (Exception) { }
        }

        // Screenshots: show a finished scan.
        internal void FakeResult(string status, string file)
        {
            bar.Style = ProgressBarStyle.Blocks; bar.Maximum = 1000; bar.Value = 620;
            lblStatus.ForeColor = threats.Count > 0 ? Theme.Bad : Theme.Sub; lblStatus.Text = status; lblFile.Text = file;
            btnScan.Text = "Stop";
        }
    }
}
