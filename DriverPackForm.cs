using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // Tools > "Driver pack": puts Snappy Driver Installer Origin and its driver packs on the USB stick, indexes them,
    // and shows which of this PC's devices lack a driver and whether the pack has one (DriverPack.cs does the work).
    internal sealed class DriverPackForm : Form
    {
        private readonly ComboBox cboDrive = new FluentCombo();
        private readonly Label lblTitle = new Label(), lblSub = new Label(), lblState = new Label(), lblStateSub = new Label(),
                               lblStatus = new Label(), lblFoot = new Label(), lblPc = new Label();
        private readonly RadioButton rbPick = new FluentRadio(), rbAll = new FluentRadio();
        private readonly Button btnGet = new FluentButton(), btnIndex = new FluentButton(), btnCheck = new FluentButton(), btnLoad = new FluentButton();
        private readonly ListBox lstPc = new ListBox();
        private readonly FluentBar bar = new FluentBar();
        private Font titleFont, headFont, stateFont;
        private volatile bool cancel;
        private bool busy;
        private Button running;
        public static bool Preview { get; set; }

        public DriverPackForm()
        {
            Text = "Driver pack";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(620, 730);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            titleFont = Theme.Semibold(Font, Font.SizeInPoints + 5f);
            headFont = Theme.Semibold(Font, Font.SizeInPoints + 1.5f);
            stateFont = Theme.Semibold(Font, Font.SizeInPoints + 3f);

            lblTitle.Text = "Driver pack"; lblTitle.Font = titleFont; lblTitle.SetBounds(84, 18, 500, 30);
            lblSub.ForeColor = Theme.Sub; lblSub.SetBounds(84, 48, 516, 36);
            lblSub.Text = "Drivers for almost any PC, kept on the USB stick. At start-up the rescue USB loads what a PC is missing: disk controllers, network, Wi-Fi, chipset, USB.";

            // ---- card 1: where it is ----
            RemoteCard where = new RemoteCard(); where.SetBounds(20, 96, 580, 162);
            Label h1 = new Label(); h1.Text = "On the USB stick"; h1.Font = headFont; h1.SetBounds(18, 14, 300, 24);
            cboDrive.DropDownStyle = ComboBoxStyle.DropDownList; cboDrive.SetBounds(18, 44, 544, 24);
            cboDrive.SelectedIndexChanged += delegate { if (!Preview) ShowState(); };
            lblState.Font = stateFont; lblState.SetBounds(18, 80, 544, 26);
            lblStateSub.ForeColor = Theme.Sub; lblStateSub.SetBounds(18, 108, 544, 40);
            where.Controls.AddRange(new Control[] { h1, cboDrive, lblState, lblStateSub });

            // ---- card 2: getting the drivers ----
            RemoteCard get = new RemoteCard(); get.SetBounds(20, 272, 580, 210);
            Label h2 = new Label(); h2.Text = "Get the drivers"; h2.Font = headFont; h2.SetBounds(18, 14, 300, 24);
            rbPick.Text = "Network, disk and chipset drivers (recommended)"; rbPick.Checked = true; rbPick.SetBounds(18, 46, 544, 22);
            Label p1 = new Label(); p1.ForeColor = Theme.Sub; p1.SetBounds(40, 68, 522, 34);
            p1.Text = "Snappy Driver Installer opens: tick LAN, WLAN-WiFi, MassStorage, Chipset, USB, CardReader and Touchpad in its update list. A few GB.";
            rbAll.Text = "Every driver pack"; rbAll.SetBounds(18, 106, 544, 22);
            Label p2 = new Label(); p2.ForeColor = Theme.Sub; p2.SetBounds(40, 128, 522, 20);
            p2.Text = "All of Snappy Driver Installer's packs, graphics and sound included. Tens of GB, takes hours.";
            btnGet.Text = "Download"; ((FluentButton)btnGet).Primary = true; btnGet.SetBounds(18, 162, 130, 32);
            btnGet.Click += delegate { if (busy) Stop(); else StartGet(); };
            btnIndex.Text = "Re-read the packs"; btnIndex.SetBounds(156, 162, 150, 32);
            btnIndex.Click += delegate { if (busy) Stop(); else StartIndex(); };
            get.Controls.AddRange(new Control[] { h2, rbPick, p1, rbAll, p2, btnGet, btnIndex });

            // ---- card 3: this PC ----
            RemoteCard pc = new RemoteCard(); pc.SetBounds(20, 496, 580, 150);
            Label h3 = new Label(); h3.Text = "This PC"; h3.Font = headFont; h3.SetBounds(18, 14, 200, 24);
            btnCheck.Text = "Check this PC"; btnCheck.SetBounds(298, 11, 130, 30);
            btnCheck.Click += delegate { if (!busy) StartCheck(); };
            btnLoad.Text = "Load them now"; ((FluentButton)btnLoad).Primary = true; btnLoad.SetBounds(434, 11, 128, 30);
            btnLoad.Visible = WinPeBuilder.IsWinPe() || Preview;
            btnLoad.Click += delegate { if (!busy) StartLoad(); };
            if (!btnLoad.Visible) btnCheck.Left = 432;
            lblPc.ForeColor = Theme.Sub; lblPc.SetBounds(18, 46, 544, 20);
            lblPc.Text = "Lists the devices that have no driver, and whether the pack has one for each.";
            lstPc.BorderStyle = BorderStyle.None; lstPc.IntegralHeight = false; lstPc.SetBounds(18, 70, 544, 66);
            pc.Controls.AddRange(new Control[] { h3, btnCheck, btnLoad, lblPc, lstPc });

            bar.SetBounds(20, 660, 580, 6);
            lblStatus.ForeColor = Theme.Sub; lblStatus.SetBounds(20, 670, 580, 20);
            lblFoot.ForeColor = Theme.Sub; lblFoot.SetBounds(20, 692, 470, 32);
            lblFoot.Text = "Snappy Driver Installer Origin is free software (GPL). Its packs are the hardware makers' own drivers; they stay on your USB stick.";
            Button close = new FluentButton(); close.Text = "Close"; close.DialogResult = DialogResult.Cancel; close.SetBounds(510, 692, 90, 30);
            CancelButton = close;
            Controls.AddRange(new Control[] { lblTitle, lblSub, where, get, pc, bar, lblStatus, lblFoot, close });

            FormClosing += delegate(object s, FormClosingEventArgs e) { if (busy) { Stop(); e.Cancel = true; } };
            Shown += delegate { ActiveControl = close; if (!Preview) LoadDrives(); };
            Theme.Apply(this);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            ToolIcons.Tile(e.Graphics, "chip", Icons.Teal, new RectangleF(20, 20, 50, 50));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { titleFont.Dispose(); headFont.Dispose(); stateFont.Dispose(); }
            base.Dispose(disposing);
        }

        private sealed class DriveChoice
        {
            public string Root, Text;   // Root = <drive>\DriveCloner-tools
            public override string ToString() { return Text; }
        }

        // Drives to put it on: the one that already has it first, then USB sticks, then the rest.
        private void LoadDrives()
        {
            cboDrive.Items.Clear();
            string have = DriverPack.FindSdio();
            foreach (string root in ToolStore.SaveRoots())
            {
                DriveChoice c = new DriveChoice { Root = root, Text = ToolStore.Describe(root) };
                if (have != null && string.Equals(Path.Combine(root, DriverPack.Folder), have, StringComparison.OrdinalIgnoreCase)) cboDrive.Items.Insert(0, c);
                else cboDrive.Items.Add(c);
            }
            if (cboDrive.Items.Count > 0) cboDrive.SelectedIndex = 0;
            ShowState();
        }

        private string Sdio()
        {
            DriveChoice c = cboDrive.SelectedItem as DriveChoice;
            return c == null ? null : Path.Combine(c.Root, DriverPack.Folder);
        }

        private void ShowState()
        {
            string sdio = Sdio();
            if (sdio == null) { lblState.Text = "No drive to put it on"; lblStateSub.Text = "Plug in the USB stick."; return; }
            if (DriverPack.SdioExe(sdio) == null)
            {
                lblState.ForeColor = Theme.Cur.Text; lblState.Text = "Not on this drive yet";
                lblStateSub.Text = "Download below. Snappy Driver Installer and its packs go to " + sdio + ".";
                return;
            }
            DriverPack.IndexStats s = DriverPack.Stats(sdio);
            int packs = DriverPack.Packs(sdio).Count;
            if (s.Packs == 0)
            {
                lblState.ForeColor = Theme.Warn;
                lblState.Text = packs == 0 ? "Snappy Driver Installer is here, but no driver packs yet" : packs + " driver packs, not read yet";
                lblStateSub.Text = packs == 0 ? "Download below to fetch them." : "Press \"Re-read the packs\" so the rescue USB can use them.";
                return;
            }
            lblState.ForeColor = Theme.Ok;
            lblState.Text = "Ready: " + s.Drivers.ToString("N0") + " drivers in " + s.Packs + " packs";
            lblStateSub.Text = ToolStore.Size(s.Bytes) + " in " + sdio + ". Read " + s.Updated.ToString("d MMM yyyy") + ".";
        }

        // ---- the work ----

        private void StartGet()
        {
            string sdio = Sdio();
            if (sdio == null || Preview) return;
            bool all = rbAll.Checked;
            Run(btnGet, delegate(Action<string> status)
            {
                Directory.CreateDirectory(sdio);
                if (DriverPack.SdioExe(sdio) == null) DriverPack.DownloadSdio(sdio, status, delegate { return cancel; });
                DriverPack.RunSdio(sdio, all, status, delegate { return cancel; });
                return Index(sdio, status);
            });
        }

        private void StartIndex()
        {
            string sdio = Sdio();
            if (sdio == null || Preview) return;
            Run(btnIndex, delegate(Action<string> status) { return Index(sdio, status); });
        }

        private string Index(string sdio, Action<string> status)
        {
            if (DriverPack.Packs(sdio).Count == 0) return "No driver packs were downloaded. Run the download again and tick some packs.";
            DriverPack.IndexStats s = DriverPack.BuildIndex(sdio, status, delegate(int n, int total)
            {
                Ui(delegate { bar.Style = ProgressBarStyle.Blocks; bar.Maximum = total; bar.Value = n; });
            }, delegate { return cancel; });
            Ui(ShowState);
            return "Ready: " + s.Drivers.ToString("N0") + " drivers in " + s.Packs + " packs. The rescue USB uses them at its next start.";
        }

        private void StartCheck()
        {
            string sdio = Sdio();
            if (sdio == null || Preview) return;
            Run(btnCheck, delegate(Action<string> status)
            {
                status("Looking at this PC's devices...");
                List<PnpDevice> missing = new List<PnpDevice>();
                foreach (PnpDevice d in PnpDevice.List()) if (d.NeedsDriver) missing.Add(d);
                List<DriverPack.Pick> picks = DriverPack.Stats(sdio).Packs > 0 ? DriverPack.Match(sdio, missing, false) : new List<DriverPack.Pick>();
                List<string> rows = new List<string>();
                int found = 0;
                foreach (PnpDevice d in missing)
                {
                    DriverPack.Pick hit = null;
                    foreach (DriverPack.Pick p in picks) if (p.Device == d) hit = p;
                    if (hit != null) found++;
                    rows.Add((hit != null ? "\u2713  " : "\u2013  ") + d.Name + (hit != null ? "  -  " + Path.GetFileName(hit.Inf) + " (" + hit.Class + ")" : "  -  not in the pack"));
                }
                Ui(delegate
                {
                    lstPc.Items.Clear();
                    foreach (string r in rows) lstPc.Items.Add(r);
                    lblPc.Text = missing.Count == 0 ? "Every device has a driver." : missing.Count + " device(s) have no driver; the pack has drivers for " + found + ".";
                });
                return "Checked.";
            });
        }

        private void StartLoad()
        {
            string sdio = Sdio();
            if (sdio == null || Preview) return;
            Run(btnLoad, delegate(Action<string> status)
            {
                DriverPack.BootResult r = DriverPack.LoadMissing(sdio, status, delegate { return cancel; });
                return r.Loaded + " driver(s) loaded" + (r.Unmatched.Count > 0 ? "; " + r.Unmatched.Count + " device(s) are not in the pack." : ".");
            });
        }

        private void Run(Button which, Func<Action<string>, string> work)
        {
            cancel = false; busy = true; running = which;
            string label = which.Text;
            if (which == btnGet || which == btnIndex) which.Text = "Stop";
            foreach (Button b in new[] { btnGet, btnIndex, btnCheck, btnLoad }) if (b != which) b.Enabled = false;
            cboDrive.Enabled = false;
            bar.Style = ProgressBarStyle.Marquee;
            lblStatus.ForeColor = Theme.Sub;
            Thread t = new Thread(delegate()
            {
                string msg = null, err = null;
                try { msg = work(delegate(string s) { Ui(delegate { lblStatus.ForeColor = Theme.Sub; lblStatus.Text = s; }); }); }
                catch (OperationCanceledException) { err = "Stopped. Download again later: it carries on where it stopped."; }
                catch (Exception ex) { err = ex.Message.Split('\r')[0]; }
                Ui(delegate
                {
                    busy = false;
                    which.Text = label;
                    foreach (Button b in new[] { btnGet, btnIndex, btnCheck, btnLoad }) b.Enabled = true;
                    cboDrive.Enabled = true;
                    bar.Style = ProgressBarStyle.Blocks; bar.Maximum = 100; bar.Value = err != null ? 0 : 100;
                    lblStatus.ForeColor = err != null ? Theme.Bad : Theme.Ok;
                    lblStatus.Text = err ?? msg;
                    ShowState();
                });
            });
            t.IsBackground = true; t.Start();
        }

        private void Stop() { cancel = true; if (running != null) running.Enabled = false; lblStatus.Text = "Stopping..."; }

        private void Ui(MethodInvoker m)
        {
            try { if (!IsDisposed && IsHandleCreated) BeginInvoke(m); } catch (Exception) { }
        }

        // Screenshots.
        internal void Fake(string drive, string state, Color stateColor, string stateSub, string[] rows, string pcLine, string status)
        {
            cboDrive.Items.Add(new DriveChoice { Root = "E:\\DriveCloner-tools", Text = drive }); cboDrive.SelectedIndex = 0;
            lblState.Text = state; lblState.ForeColor = stateColor; lblStateSub.Text = stateSub;
            foreach (string r in rows) lstPc.Items.Add(r);
            if (pcLine != null) lblPc.Text = pcLine;
            lblStatus.Text = status; lblStatus.ForeColor = Theme.Ok;
            bar.Maximum = 100; bar.Value = string.IsNullOrEmpty(status) ? 0 : 100;
            ActiveControl = null;
        }
    }

    internal sealed partial class MainForm
    {
        private void OpenDriverPack()
        {
            using (DriverPackForm f = new DriverPackForm()) f.ShowDialog(this);
        }

        // At start-up in the rescue USB, when a driver pack is on a drive: load what this PC is missing from it first,
        // then the usual network flow (borrow the installed Windows' drivers, bundled net-drivers) if still offline.
        private void StartDriverPackAtBoot(string sdio, List<string> stores)
        {
            AppendLog("Rescue mode: loading the drivers this PC is missing from the driver pack in " + sdio + "...");
            StartOp(delegate(Job j)
            {
                j.Begin("Loading drivers from the driver pack", 0);
                DriverPack.BootResult r = DriverPack.LoadMissing(sdio, j.Log, delegate { return j.CancelRequested; });
                j.Log("Driver pack: " + r.Missing + " device(s) had no driver, " + r.Loaded + " driver(s) loaded.");
                foreach (string u in r.Unmatched) j.Log("  not in the pack: " + u);
                if (r.NetLoaded > 0) InitializeNetworkNow(j);
                string status;
                bool up = WaitForNetwork(j, r.NetLoaded > 0 ? 20000 : 3000, out status);
                if (!up && (stores.Count > 0 || BundledNetDriverDir() != null)) { RunNetworkDrivers(j, stores); return; }
                j.Summary = r.Loaded == 0 && r.Missing == 0
                    ? "Every device of this PC already has a driver. " + (up ? "Network ready." : "No network: " + status + ".")
                    : r.Loaded + " driver(s) loaded from the driver pack" + (r.StorageLoaded > 0 ? " (disk controller drivers included)" : "") +
                      ". " + (up ? "Network ready (" + status.Replace("network is up: ", "") + ")." : "No network yet: " + status + ".") +
                      (r.Unmatched.Count > 0 ? " " + r.Unmatched.Count + " device(s) have no driver in the pack (see details)." : "");
            }, delegate { RefreshDisks(true); });
        }
    }
}
