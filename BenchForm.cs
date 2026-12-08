using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // The disk results as a small table of read / write speeds with bars, CrystalDiskMark-style.
    internal sealed class DiskResults : Control, IThemed
    {
        public List<DiskTest> Tests = Benchmark.Tests();
        public bool ReadOnly;
        private Font bold, big;

        public DiskResults()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Cur.Card;
        }

        public void ThemeChanged() { BackColor = Theme.Cur.Card; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(t.Card)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (bold == null) { bold = new Font(Font, FontStyle.Bold); big = new Font(Font.FontFamily, Font.SizeInPoints + 2f, FontStyle.Bold); }
            int labelW = 190, colW = (Width - labelW) / 2;
            Theme.Write(g, "Read", bold, t.Sub, new Rectangle(labelW, 0, colW - 8, 18), false);
            Theme.Write(g, ReadOnly ? "Write (not tested - read-only)" : "Write", bold, t.Sub, new Rectangle(labelW + colW, 0, colW - 8, 18), false);
            double max = 1;
            foreach (DiskTest d in Tests) max = Math.Max(max, Math.Max(d.ReadMBs, d.WriteMBs));
            int y = 22, rowH = (Height - 22) / Math.Max(1, Tests.Count);
            foreach (DiskTest d in Tests)
            {
                Theme.Write(g, d.Name, bold, t.Text, new Rectangle(2, y + 2, labelW - 10, 18), false);
                Theme.Write(g, d.Hint, Font, t.Sub, new Rectangle(2, y + 20, labelW - 10, 18), false);
                Cell(g, d.ReadMBs, d.ReadIops, labelW, y, colW - 12, max);
                if (!ReadOnly) Cell(g, d.WriteMBs, d.WriteIops, labelW + colW, y, colW - 12, max);
                y += rowH;
            }
        }

        private void Cell(Graphics g, double mbs, double iops, int x, int y, int w, double max)
        {
            Palette t = Theme.Cur;
            string v = mbs < 0 ? "-" : mbs >= 100 ? mbs.ToString("N0") + " MB/s" : mbs.ToString("0.0") + " MB/s";
            Theme.Write(g, v, big, mbs < 0 ? t.Sub : t.Text, new Rectangle(x, y, w, 22), false);
            if (mbs >= 0 && iops > 0) Theme.Write(g, iops.ToString("N0") + " IOPS", Font, t.Sub, new Rectangle(x + w / 2 + 10, y + 4, w / 2 - 10, 18), false);
            RectangleF track = new RectangleF(x, y + 28, w, 5);
            Theme.FillRound(g, t.Track, track, 2.5f);
            if (mbs > 0)
            {
                // Log scale, so 30 MB/s and 7,000 MB/s both show as something.
                float f = (float)Math.Max(0.03, Math.Log10(1 + mbs) / Math.Log10(1 + Math.Max(max, 1000)));
                Theme.FillRound(g, t.Accent, new RectangleF(x, y + 28, w * f, 5), 2.5f);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { if (bold != null) bold.Dispose(); if (big != null) big.Dispose(); }
            base.Dispose(disposing);
        }
    }

    // Tools > "Speed test": how fast a drive and this PC's processor are, with DiskSpd and 7-Zip's benchmark.
    internal sealed class BenchForm : Form
    {
        private readonly ComboBox cboTarget = new FluentCombo();
        private readonly Label lblMachine = new Label(), lblVerdict = new Label(), lblCpu1 = new Label(), lblCpuAll = new Label(),
                               lblCpuNote = new Label(), lblStatus = new Label(), lblTitle = new Label(), lblTools = new Label();
        private readonly Button btnDisk = new FluentButton(), btnCpu = new FluentButton(), btnCopy = new FluentButton();
        private readonly DiskResults grid = new DiskResults();
        private readonly FluentBar bar = new FluentBar();
        private volatile bool cancel;
        private bool busy;
        private Button running;
        private Font titleFont, headFont, bigFont;
        private string machine = "";
        public static bool Preview { get; set; }

        public BenchForm()
        {
            Text = "Speed test";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(620, 640);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            titleFont = new Font(Font.FontFamily, Font.SizeInPoints + 5f, FontStyle.Bold);
            headFont = new Font(Font.FontFamily, Font.SizeInPoints + 1.5f, FontStyle.Bold);
            bigFont = new Font(Font.FontFamily, Font.SizeInPoints + 6f, FontStyle.Bold);

            lblTitle.Text = "Speed test"; lblTitle.Font = titleFont; lblTitle.SetBounds(84, 18, 500, 30);
            lblMachine.ForeColor = Theme.Sub; lblMachine.SetBounds(84, 48, 516, 36); lblMachine.Text = "Reading this PC's details...";

            // ---- card 1: drive ----
            RemoteCard disk = new RemoteCard(); disk.SetBounds(20, 96, 580, 288);
            Label h1 = new Label(); h1.Text = "Drive speed"; h1.Font = headFont; h1.SetBounds(18, 14, 300, 24);
            cboTarget.DropDownStyle = ComboBoxStyle.DropDownList; cboTarget.SetBounds(18, 46, 420, 24);
            btnDisk.Text = "Test drive"; ((FluentButton)btnDisk).Primary = true; btnDisk.SetBounds(446, 44, 116, 30);
            btnDisk.Click += delegate { if (busy) Stop(); else StartDisk(); };
            Label hint = new Label(); hint.ForeColor = Theme.Sub; hint.SetBounds(18, 76, 544, 34);
            hint.Text = "A drive letter is tested with a 1 GB file that is deleted afterwards. A whole disk is only read - use that on a drive you want to recover deleted files from.";
            grid.SetBounds(18, 114, 544, 136);
            lblVerdict.SetBounds(18, 256, 544, 20);
            disk.Controls.AddRange(new Control[] { h1, cboTarget, btnDisk, hint, grid, lblVerdict });

            // ---- card 2: processor ----
            RemoteCard cpu = new RemoteCard(); cpu.SetBounds(20, 398, 580, 140);
            Label h2 = new Label(); h2.Text = "Processor speed"; h2.Font = headFont; h2.SetBounds(18, 14, 300, 24);
            btnCpu.Text = "Test processor"; ((FluentButton)btnCpu).Primary = true; btnCpu.SetBounds(446, 11, 116, 30);
            btnCpu.Click += delegate { if (busy) Stop(); else StartCpu(); };
            Label l1 = new Label(); l1.Text = "One core"; l1.ForeColor = Theme.Sub; l1.SetBounds(18, 48, 200, 18);
            Label l2 = new Label(); l2.Text = "All cores"; l2.ForeColor = Theme.Sub; l2.SetBounds(240, 48, 200, 18);
            lblCpu1.Font = bigFont; lblCpu1.SetBounds(18, 66, 210, 30); lblCpu1.Text = "-";
            lblCpuAll.Font = bigFont; lblCpuAll.SetBounds(240, 66, 210, 30); lblCpuAll.Text = "-";
            lblCpuNote.ForeColor = Theme.Sub; lblCpuNote.SetBounds(18, 102, 544, 30);
            lblCpuNote.Text = "7-Zip's benchmark, in MIPS - the same numbers as the 7-Zip results lists online, so you can compare PCs.";
            cpu.Controls.AddRange(new Control[] { h2, btnCpu, l1, l2, lblCpu1, lblCpuAll, lblCpuNote });

            bar.SetBounds(20, 552, 580, 6);
            lblStatus.ForeColor = Theme.Sub; lblStatus.SetBounds(20, 562, 580, 20);
            lblTools.ForeColor = Theme.Sub; lblTools.SetBounds(20, 584, 380, 34);
            lblTools.Text = "Uses Microsoft DiskSpd and 7-Zip (free). They are downloaded the first time into a DriveCloner-tools folder.";
            btnCopy.Text = "Copy results"; btnCopy.SetBounds(410, 598, 92, 30);
            btnCopy.Click += delegate { try { Clipboard.SetText(Report()); lblStatus.Text = "Results copied."; } catch (Exception) { } };
            Button close = new FluentButton(); close.Text = "Close"; close.DialogResult = DialogResult.Cancel; close.SetBounds(510, 598, 90, 30);
            CancelButton = close;
            Controls.AddRange(new Control[] { lblTitle, lblMachine, disk, cpu, bar, lblStatus, lblTools, btnCopy, close });

            FormClosing += delegate(object s, FormClosingEventArgs e) { if (busy) { Stop(); e.Cancel = true; } };
            Shown += delegate { if (!Preview) LoadTargets(); };
            Theme.Apply(this);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            ToolIcons.Tile(e.Graphics, "gauge", Icons.Teal, new RectangleF(20, 20, 50, 50));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { titleFont.Dispose(); headFont.Dispose(); bigFont.Dispose(); }
            base.Dispose(disposing);
        }

        // Drive letters first (read + write), then whole disks (read only). WMI can take a few seconds.
        private void LoadTargets()
        {
            cboTarget.Items.Add("Looking for drives...");
            cboTarget.SelectedIndex = 0;
            Thread t = new Thread(delegate()
            {
                string m = Benchmark.Machine();
                List<BenchTarget> list = new List<BenchTarget>();
                string sys = "";
                try { sys = System.IO.Path.GetPathRoot(Environment.SystemDirectory) ?? ""; } catch (Exception) { }
                foreach (System.IO.DriveInfo d in System.IO.DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!d.IsReady || (d.DriveType != System.IO.DriveType.Fixed && d.DriveType != System.IO.DriveType.Removable)) continue;
                        if (WinPeBuilder.IsWinPe() && d.Name.Equals(sys, StringComparison.OrdinalIgnoreCase)) continue;
                        BenchTarget b = new BenchTarget(); b.Root = d.Name;
                        b.Text = d.Name.TrimEnd('\\') + "  " + (d.VolumeLabel.Length > 0 ? d.VolumeLabel : "Drive") + "  -  read and write  (" +
                                 ToolStore.Size(d.AvailableFreeSpace) + " free)";
                        list.Add(b);
                    }
                    catch (Exception) { }
                }
                try
                {
                    foreach (DiskInfo di in Inventory.List())
                    {
                        BenchTarget b = new BenchTarget(); b.Disk = di.Number;
                        b.Text = "Disk " + di.Number + "  " + (di.Name.Length > 0 ? di.Name : "drive") + "  " + Util.Size(di.Size) +
                                 (di.Bus.Length > 0 ? " (" + di.Bus + ")" : "") + "  -  read only, whole disk";
                        list.Add(b);
                    }
                }
                catch (Exception) { }
                Ui(delegate
                {
                    machine = m; lblMachine.Text = m;
                    cboTarget.Items.Clear();
                    foreach (BenchTarget b in list) cboTarget.Items.Add(b);
                    if (cboTarget.Items.Count > 0) cboTarget.SelectedIndex = 0;
                });
            });
            t.IsBackground = true; t.Start();
        }

        // Screenshots.
        internal void Fake(string m, string target, double[] mbs, int one, int all, string status)
        {
            machine = m; lblMachine.Text = m;
            BenchTarget b = new BenchTarget(); b.Root = "C:\\"; b.Text = target;
            cboTarget.Items.Add(b); cboTarget.SelectedIndex = 0;
            for (int i = 0; i < grid.Tests.Count; i++) { grid.Tests[i].ReadMBs = mbs[i * 2]; grid.Tests[i].WriteMBs = mbs[i * 2 + 1]; grid.Tests[i].ReadIops = mbs[i * 2] * 1000000 / (i == 0 ? 1048576 : 4096); grid.Tests[i].WriteIops = mbs[i * 2 + 1] * 1000000 / (i == 0 ? 1048576 : 4096); }
            lblVerdict.ForeColor = Theme.Ok; lblVerdict.Text = Benchmark.Verdict(grid.Tests);
            if (one > 0) lblCpu1.Text = one.ToString("N0") + " MIPS";
            if (all > 0) lblCpuAll.Text = all.ToString("N0") + " MIPS";
            lblStatus.Text = status;
            bar.Maximum = 100; bar.Value = 100;
        }

        private string ToolRoot()
        {
            List<string> roots = ToolStore.SaveRoots();
            return roots.Count > 0 ? roots[0] : ToolStore.AppTools;
        }

        private void StartDisk()
        {
            BenchTarget t = cboTarget.SelectedItem as BenchTarget;
            if (t == null || Preview) return;
            grid.Tests = Benchmark.Tests(); grid.ReadOnly = t.Disk >= 0; grid.Invalidate();
            lblVerdict.Text = "";
            int passes = grid.Tests.Count * (grid.ReadOnly ? 1 : 2), passDone = 0;
            Run(btnDisk, delegate(Action<string> status)
            {
                Benchmark.EnsureTools(ToolRoot(), true, false, status, delegate { return cancel; });
                Benchmark.RunDisk(t, grid.Tests, 5, delegate { return cancel; }, status, delegate
                {
                    passDone++;
                    int p = passDone * 100 / passes;
                    Ui(delegate { grid.Invalidate(); bar.Style = ProgressBarStyle.Blocks; bar.Maximum = 100; bar.Value = p; });
                });
                Ui(delegate { lblVerdict.ForeColor = Theme.Ok; lblVerdict.Text = Benchmark.Verdict(grid.Tests); });
                return "Drive test finished.";
            });
        }

        private void StartCpu()
        {
            if (Preview) return;
            lblCpu1.Text = "-"; lblCpuAll.Text = "-";
            Run(btnCpu, delegate(Action<string> status)
            {
                Benchmark.EnsureTools(ToolRoot(), false, true, status, delegate { return cancel; });
                status("Testing one core (about 30 seconds)...");
                int one = Benchmark.RunCpu(1, delegate { return cancel; }, null);
                Ui(delegate { lblCpu1.Text = one.ToString("N0") + " MIPS"; bar.Style = ProgressBarStyle.Blocks; bar.Maximum = 100; bar.Value = 50; });
                status("Testing all cores (about 30 seconds)...");
                int all = Benchmark.RunCpu(0, delegate { return cancel; }, null);
                Ui(delegate { lblCpuAll.Text = all.ToString("N0") + " MIPS"; bar.Value = 100; });
                return "Processor test finished.";
            });
        }

        private void Run(Button which, Func<Action<string>, string> work)
        {
            cancel = false; busy = true; running = which;
            which.Text = "Stop";
            (which == btnDisk ? btnCpu : btnDisk).Enabled = false; cboTarget.Enabled = false;
            bar.Style = ProgressBarStyle.Marquee;
            lblStatus.ForeColor = Theme.Sub;
            Thread t = new Thread(delegate()
            {
                string msg = null, err = null;
                try { msg = work(delegate(string s) { Ui(delegate { lblStatus.ForeColor = Theme.Sub; lblStatus.Text = s; }); }); }
                catch (OperationCanceledException) { err = "Stopped."; }
                catch (Exception ex) { err = ex.Message.Split('\r')[0]; }
                Ui(delegate
                {
                    busy = false;
                    btnDisk.Text = "Test drive"; btnCpu.Text = "Test processor";
                    btnDisk.Enabled = btnCpu.Enabled = cboTarget.Enabled = true;
                    bar.Style = ProgressBarStyle.Blocks; if (err != null) bar.Value = 0;
                    grid.Invalidate();
                    lblStatus.ForeColor = err != null ? Theme.Bad : Theme.Ok;
                    lblStatus.Text = err ?? msg;
                });
            });
            t.IsBackground = true; t.Start();
        }

        private void Stop() { cancel = true; if (running != null) running.Enabled = false; lblStatus.Text = "Stopping..."; }

        private string Report()
        {
            StringBuilder r = new StringBuilder();
            r.AppendLine("DriveCloner speed test - " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            r.AppendLine(machine);
            r.AppendLine("Drive: " + cboTarget.Text);
            foreach (DiskTest d in grid.Tests)
                r.AppendLine("  " + d.Name.PadRight(28) + "read " + (d.ReadMBs < 0 ? "-" : d.ReadMBs.ToString("0.0") + " MB/s").PadRight(14) +
                             "write " + (d.WriteMBs < 0 ? "-" : d.WriteMBs.ToString("0.0") + " MB/s"));
            r.AppendLine("Processor (7-Zip MIPS): one core " + lblCpu1.Text + ", all cores " + lblCpuAll.Text);
            return r.ToString();
        }

        private void Ui(MethodInvoker m)
        {
            try { if (!IsDisposed && IsHandleCreated) BeginInvoke(m); } catch (Exception) { }
        }
    }
}
