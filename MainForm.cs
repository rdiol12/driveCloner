using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Management;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

namespace DriveCloner
{
    internal sealed partial class MainForm : Form
    {
        private readonly PagedTabs tabs = new PagedTabs();   // no tab strip: the left menu (nav) switches pages
        private readonly NavPanel nav = new NavPanel();
        private readonly Label lblPage = new Label();          // big title of the current page
        private readonly NetButton netButton = new NetButton();
        private readonly HomeView home = new HomeView();
        private readonly ProgressView progress = new ProgressView();   // covers the pages while an operation runs
        private DateTime jobStarted;
        private const int NavW = 212, HeadH = 40;              // room the menu and the header take (unscaled px)
        private readonly ComboBox cbSrc = new FluentCombo();
        private readonly ComboBox cbDst = new FluentCombo();
        private readonly ComboBox cbVt = new FluentCombo();
        private readonly Label lblInfo = new Label();
        private readonly CheckBox chkVerify = new FluentCheck();
        private readonly CheckBox chkSkipBad = new FluentCheck();
        private readonly CheckBox chkGpt = new FluentCheck();
        private readonly CheckBox chkSecureBoot = new FluentCheck();
        private readonly Button btnRefresh = new FluentButton();
        private readonly Button btnClone = new FluentButton();
        private readonly Button btnTest = new FluentButton();
        // "Back up a drive" tab
        private readonly ComboBox cbBkDrive = new FluentCombo();
        private readonly RadioButton rbBkImg = new FluentRadio();
        private readonly RadioButton rbBkWim = new FluentRadio();
        private readonly RadioButton rbBkFiles = new FluentRadio();
        private readonly Label lblBkKind = new Label();
        private readonly Label lblBkPart = new Label();
        private readonly ComboBox cbBkPart = new FluentCombo();
        private readonly CheckBox chkBkVerify = new FluentCheck();
        private readonly CheckBox chkBkVault = new FluentCheck();   // exact copy into an encrypted restic vault (MainFormVault.cs)
        private readonly CheckBox chkBkSkipBad = new FluentCheck();
        private readonly CheckBox chkBkSmall = new FluentCheck();
        private readonly CheckBox chkBkChanges = new FluentCheck();   // .wim: add a new version holding only what changed
        private readonly TextBox txtBkFile = new TextBox();
        private readonly Button btnBkBrowse = new FluentButton();
        private readonly Button btnBkNet = new FluentButton();
        private readonly Button btnBkStart = new FluentButton();
        private string bkSuggested = "";
        // "Restore a backup" tab
        private readonly TextBox txtRsFile = new TextBox();
        private readonly Button btnRsBrowse = new FluentButton();
        private readonly Button btnRsNet = new FluentButton();
        private readonly Label lblRsKind = new Label();
        private readonly Label lblRsEdition = new Label();
        private readonly ComboBox cbRsEdition = new FluentCombo();
        private readonly ComboBox cbRsDrive = new FluentCombo();
        private readonly CheckBox chkRsOption = new FluentCheck();
        private readonly CheckBox chkRsSwap = new FluentCheck();       // restore to different hardware (driver swap)
        private readonly LinkLabel lnkRsSwap = new LinkLabel();
        private static SwapOptions restoreSwap;                         // snapshot for the running restore; null = off
        private readonly Button btnRsStart = new FluentButton();
        private string rsMode = "";
        // "Boot USB" tab
        private readonly CheckBox chkImagesPart = new FluentCheck();
        private readonly NumericUpDown nudIsoGb = new NumericUpDown();
        private readonly Button btnVtRescue = new FluentButton();
        private readonly Button btnVtDrivers = new FluentButton();
        private readonly Button btnVtBuildPe = new FluentButton();
        private readonly Button btnVtLoadDrivers = new FluentButton();
        private string editionsFor = "";
        private HashSet<string> knownDisks;
        private List<DiskInfo> allDisks = new List<DiskInfo>();
        private string isoSpaceFor = "";
        private readonly LinkLabel lnkCopyLog = new LinkLabel();
        private readonly LinkLabel lnkDetails = new LinkLabel();   // shows / hides the log
        private bool detailsShown = true;
        private Control[] footer;                                   // the status row under the page (moves with the log)
        private readonly System.Windows.Forms.Timer plugTimer = new System.Windows.Forms.Timer();
        private string lastDriveSignature = "";
        private const string Title = "DriveCloner";
        private readonly Button btnVtRefresh = new FluentButton();
        private readonly Button btnVtInstall = new FluentButton();
        private readonly Button btnVtAdd = new FluentButton();
        private readonly LinkLabel lnkZip = new LinkLabel();
        private readonly FluentBar bar = new FluentBar();
        private readonly Button btnCancel = new FluentButton();
        private readonly Label lblStatus = new Label();
        private readonly CheckBox chkShutdown = new FluentCheck();
        private readonly TextBox txtLog = new TextBox();
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly Button btnRsCheck = new FluentButton();
        private readonly Button btnRsOpen = new FluentButton();
        private string openedChild;
        private string openedMount;
        private bool copyingOut;      // the "Restore files" copy runs while its backup is open

        // "Recovery & Accounts" tab controls
        private readonly ComboBox cbRecTargetDrive = new FluentCombo();
        private readonly Button btnRecRefreshDrives = new FluentButton();
        private readonly Button btnRecAttachImage = new FluentButton();
        private readonly Button btnRecAttachVm = new FluentButton();
        private readonly Button btnRecDetachImage = new FluentButton();
        private readonly Button btnRecReclaimZeros = new FluentButton();
        private string recAttachedVhd;   // path of a .vhd/.vhdx DriveCloner attached, so Detach can release it
        private readonly Label lblRecUtilmanStatus = new Label();
        private readonly Button btnRecEnableUtilman = new FluentButton();
        private readonly Button btnRecRestoreUtilman = new FluentButton();
        private readonly Button btnRecAuditSam = new FluentButton();
        private readonly Button btnRecExtractHashes = new FluentButton();
        private readonly Button btnRecExtractImage = new FluentButton();
        private readonly ComboBox cbRecLocalUsers = new FluentCombo();
        private readonly TextBox txtRecNewPass = new TextBox();
        private readonly Button btnRecResetPass = new FluentButton();
        private readonly Button btnRecOfflineReset = new FluentButton();
        private readonly Button btnRecEnableLive = new FluentButton();
        private readonly Button btnRecDisableLive = new FluentButton();
        private readonly Button btnRecMakeAdmin = new FluentButton();
        private readonly Button btnRecRemoveAdmin = new FluentButton();
        private readonly Button btnRecShowOnLogin = new FluentButton();
        private readonly Button btnRecHideFromLogin = new FluentButton();
        private readonly Button btnRecDeleteUser = new FluentButton();
        private readonly Button btnRecNewSid = new FluentButton();
        private readonly TextBox txtRecNewUser = new TextBox();
        private readonly CheckBox chkRecNewUserAdmin = new FluentCheck();
        private readonly Button btnRecCreateUser = new FluentButton();
        private readonly Button btnRecRenameUser = new FluentButton();


        // "Image from a VM" tab
        private readonly RadioButton rbVmHyperV = new FluentRadio();
        private readonly RadioButton rbVmFile = new FluentRadio();
        private readonly ComboBox cbVm = new FluentCombo();
        private readonly Button btnVmRefresh = new FluentButton();
        private readonly TextBox txtVmFile = new TextBox();
        private readonly Button btnVmFileBrowse = new FluentButton();
        private readonly CheckBox chkVmSysprep = new FluentCheck();
        private readonly CheckBox chkVmFixApps = new FluentCheck();
        private readonly CheckBox chkVmReSysprep = new FluentCheck();
        private readonly CheckBox chkVmKeepApps = new FluentCheck();
        private readonly CheckBox chkVmSysprepQuiet = new FluentCheck();
        private readonly Label lblVmUser = new Label();
        private readonly TextBox txtVmUser = new TextBox();
        private readonly Label lblVmPass = new Label();
        private readonly TextBox txtVmPass = new TextBox();
        private readonly CheckBox chkVmCheckpoint = new FluentCheck();
        private readonly TextBox txtVmCheckpointName = new TextBox();
        private readonly Label lblVmInfo = new Label();
        private readonly TextBox txtVmOut = new TextBox();
        private readonly Button btnVmOutBrowse = new FluentButton();
        private readonly CheckBox chkVmSmall = new FluentCheck();
        private readonly Button btnVmStart = new FluentButton();
        private bool vmsLoaded;
        private string vmOutSuggested = "";

        private Job job;
        private string lastPhase = "";
        private long lastDone;
        private DateTime lastSample;
        private double speed;

        public MainForm()
        {
            Text = Title;
            Font = new Font(Theme.FontName, Ui.Pt(9f));
            StartPosition = FormStartPosition.CenterScreen;
            // On a rescue USB without our desktop (/desktop) there is nothing to go back to: fill the screen, and cover
            // the startnet.cmd console that otherwise ends up on top of (or peeking out behind) the window.
            if (WinPeBuilder.IsWinPe() && Environment.GetEnvironmentVariable(RescueDesktop.EnvFlag) == null) WindowState = FormWindowState.Maximized;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) { }
            // The controls below keep their original coordinates (a 780 x 696 window); at the end they are all moved
            // right / down to make room for the left menu and the header.
            ClientSize = new Size(780 + NavW, 696 + HeadH);
            MinimumSize = new Size(796 + NavW, 636 + HeadH);

            tabs.SetBounds(12, 12, 756, 320);
            tabs.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            tabs.TabPages.Add(BuildHomeTab());
            tabs.TabPages.Add(BuildLauncherTab());
            tabs.TabPages.Add(BuildBackupTab());
            tabs.TabPages.Add(BuildScheduleTab());
            tabs.TabPages.Add(BuildRestoreTab());
            tabs.TabPages.Add(BuildCloneTab());
            tabs.TabPages.Add(BuildVmTab());
            tabs.TabPages.Add(BuildVentoyTab());
            tabs.TabPages.Add(BuildToolsTab());
            tabs.TabPages.Add(BuildRecoveryTab());
            tabs.SelectedIndexChanged += delegate
            {
                nav.SelectedIndex = tabs.SelectedIndex;
                lblPage.Text = tabs.SelectedTab == null ? "" : tabs.SelectedTab.Text;
                if (tabs.SelectedTab != null && tabs.SelectedTab.Text == ScheduleTitle) RefreshSchedules();
                if (tabs.SelectedTab != null && tabs.SelectedTab.Text == "Image from a VM" && rbVmHyperV.Checked && !vmsLoaded && job == null)
                {
                    // Paint the page first: listing the VMs runs PowerShell and can take a while.
                    Update();
                    BeginInvoke((MethodInvoker)delegate { LoadVms(false); });
                }
            };

            bar.SetBounds(12, 344, 660, 22);
            bar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            bar.Maximum = 1000;

            btnCancel.Text = "Cancel";
            btnCancel.SetBounds(682, 341, 86, 28);
            btnCancel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnCancel.Enabled = false;
            btnCancel.Visible = bar.Visible = false;   // shown while something runs (SetBusy)
            btnCancel.Click += delegate
            {
                if (job != null && job.Cancelable)
                {
                    job.CancelRequested = true;
                    btnCancel.Enabled = false;
                    lblStatus.Text = "Cancelling...";
                }
            };

            lblStatus.SetBounds(12, 374, 336, 20);
            lblStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            lblStatus.Text = "Ready.";

            Button btnRestart = new FluentButton();
            btnRestart.Text = "Restart PC";
            btnRestart.SetBounds(432, 370, 84, 26);
            btnRestart.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRestart.Click += delegate { RestartNow(); };
            Controls.Add(btnRestart);

            chkShutdown.Text = "Shut down the PC when done";
            chkShutdown.SetBounds(520, 372, 186, 22);
            chkShutdown.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            lnkDetails.Text = "Show details";
            lnkDetails.AutoSize = true;
            lnkDetails.Location = new Point(352, 374);
            lnkDetails.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            lnkDetails.LinkClicked += delegate { ShowDetails(!detailsShown); };

            lnkCopyLog.Text = "Copy log";
            lnkCopyLog.AutoSize = true;
            lnkCopyLog.Location = new Point(710, 374);
            lnkCopyLog.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            lnkCopyLog.LinkClicked += delegate
            {
                try
                {
                    Clipboard.SetText(txtLog.Text.Length > 0 ? txtLog.Text : " ");
                    lblStatus.Text = "Log copied - paste it wherever you need it.";
                }
                catch (Exception) { }
            };

            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.Font = new Font("Consolas", Ui.Pt(LogFontDefault));
            txtLog.SetBounds(12, 404, 756, 280);

            logGrip.SetBounds(12, 396, 756, 8);   // drag it to make the log taller or shorter (MainFormLog.cs)
            logGrip.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            SetUpLogResize();
            txtLog.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;

            Controls.AddRange(new Control[] { tabs, bar, btnCancel, lblStatus, chkShutdown, lnkDetails, lnkCopyLog, logGrip, txtLog });
            footer = new Control[] { bar, btnCancel, lblStatus, btnRestart, chkShutdown, lnkDetails, lnkCopyLog, logGrip };
            foreach (Button main in new Button[] { btnBkStart, btnRsStart, btnClone, btnVmStart, btnVtInstall })
                ((FluentButton)main).Primary = true;   // each page's main action gets the accent colour

            // ---- the Windows 11-style shell: left menu, page title, network button ----
            foreach (Control c in Controls) c.Location = new Point(c.Left + NavW, c.Top + HeadH);

            nav.SetBounds(0, 0, NavW, ClientSize.Height);
            nav.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left;
            nav.Add("home", "Home", Icons.Blue);
            nav.Add("apps", LauncherTitle, Icons.Slate);
            nav.Add("backup", "Back up a drive", Icons.Green);
            nav.Add("clock", "Scheduled backups", Icons.Teal);
            nav.Add("restore", "Restore a backup", Icons.Orange);
            nav.Add("clone", "Copy drive to drive", Icons.Purple);
            nav.Add("vm", "Image from a VM", Icons.Teal);
            nav.Add("usb", "Boot USB (multi-boot)", Icons.Pink);
            nav.Add("tools", "Tools", Icons.Slate);
            nav.Add("user", "Recovery & Accounts", Icons.Red);
            nav.SelectedChanged += delegate { if (nav.SelectedIndex < tabs.TabPages.Count) tabs.SelectedIndex = nav.SelectedIndex; };

            lblPage.SetBounds(NavW + 12, 8, 440, 34);
            lblPage.Font = Theme.Semibold(new Font(Theme.FontName, Ui.Pt(15f)));
            lblPage.TextAlign = ContentAlignment.MiddleLeft;
            lblPage.UseMnemonic = false;   // "Recovery & Accounts", not "Recovery _Accounts"
            lblPage.Text = "Home";

            netButton.SetBounds(ClientSize.Width - 12 - 250, 10, 250, 30);
            netButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            netButton.ConnectWifi = delegate { using (WifiForm f = new WifiForm()) f.ShowDialog(this); NetMonitor.Refresh(); };
            netButton.LoadDrivers = delegate { LoadDriversIntoPe(); };

            progress.Bounds = tabs.Bounds;
            progress.Anchor = tabs.Anchor;
            progress.Visible = false;

            Controls.AddRange(new Control[] { nav, lblPage, netButton, progress });
            progress.BringToFront();
            FormClosed += delegate { NetMonitor.Stop(); };

            timer.Interval = 400;
            timer.Tick += delegate { OnTick(); };

            plugTimer.Interval = 1500;
            plugTimer.Tick += delegate
            {
                if (job != null) { plugTimer.Stop(); return; }
                if (!CanFocus || cbSrc.DroppedDown || cbDst.DroppedDown || cbVt.DroppedDown || cbBkDrive.DroppedDown ||
                    cbBkPart.DroppedDown || cbRsDrive.DroppedDown || cbRsEdition.DroppedDown) return;
                plugTimer.Stop();
                RefreshDisks(true);
                UpdateRecoveryDriveStatus();
            };

            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (job != null && !job.Finished)
                {
                    e.Cancel = true;
                    MessageBox.Show(this, "An operation is still running. Press Cancel and wait for it to stop before closing.",
                        "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                CloseOpenedBackup();
            };

            Shown += delegate
            {
                // WinPE: startnet.cmd's console otherwise stays in front of the app. Lift the window above it now and
                // once more a moment later (the console can repaint on top while wpeinit finishes).
                if (WinPeBuilder.IsWinPe())
                {
                    TopMost = true; TopMost = false; Activate();
                    System.Windows.Forms.Timer front = new System.Windows.Forms.Timer { Interval = 1500 };
                    front.Tick += delegate { front.Stop(); front.Dispose(); TopMost = true; TopMost = false; Activate(); };
                    front.Start();
                }
                AppendLog("Back up a drive: saves a drive into one file - an exact copy of the whole drive (.vhd), or just Windows, much smaller (.wim).");
                AppendLog("Restore a backup: puts such a file back onto a drive, opens it to copy single files out, or checks it for damage.");
                AppendLog("Copy drive to drive: copies every sector of one drive onto another, so the copy boots the same way the original does.");
                AppendLog("Image from a VM: runs Sysprep in a Hyper-V virtual machine (or takes any VM's disk file) and saves its Windows into a .wim.");
                AppendLog("Boot USB: makes a USB drive that offers your ISO files - and a backup / restore tool - when a PC starts.");
                AppendLog("Plug in a drive at any time: it is picked by itself as the drive to back up and to copy from.");
                AppendLog("Not sure? \"Test (changes nothing)\" on the copy tab checks both drives without writing anything.");
                AppendLog("This log is also saved to " + LogPath);
                AppendLog("");
                RefreshDisks(false);
                NetMonitor.Start(this);     // live wired / Wi-Fi status for the network button and the Home page
                AutoLoadDriversIfWinPe();   // in the rescue USB, borrow the booted machine's own drivers automatically
                CheckBootMenuUpkeep();      // a stale / broken "DriveCloner Rescue" boot-menu entry on this PC?
                NoteLockedDrives();         // BitLocker-locked drives: say so up front (BitLockerUnlock.cs)
                LauncherStartup();          // "/open:" from a Start menu shortcut; the rescue USB's Start menu and capture offer
            };

            Ui.Fit(this);
            ShowDetails(false);   // the log stays one click away ("Show details"), like the details pane of Windows' own tools
            float zoom = Ui.Factor();
            if (zoom > 1.01f) MinimumSize = new Size((int)((796 + NavW) * zoom), (int)((636 + HeadH) * zoom));
        }

        // Folds the log away (the page grows into its space, the status row moves to the bottom) or brings it back.
        private void ShowDetails(bool show)
        {
            if (show == detailsShown || footer == null) return;
            // Hiding: the log's room goes back to the page. Showing: the log comes back at the height the user dragged it
            // to (or a default that grows with the window), placed explicitly - a hidden control is not reliably
            // re-anchored while the window is resized, so its old bounds can't be trusted.
            int gap = Theme.S(10);   // status row bottom (394) to log top (404), grip in between
            int delta = show ? gap + LogHeightToShow(tabs.Height - gap) : txtLog.Bottom - lblStatus.Bottom;
            SuspendLayout();
            if (!show) txtLog.Visible = logGrip.Visible = false;
            AnchorStyles grow = show ? AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right : AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            tabs.Anchor = progress.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            tabs.Height += show ? -delta : delta;
            progress.Height += show ? -delta : delta;
            tabs.Anchor = progress.Anchor = grow;
            foreach (Control c in footer)
            {
                c.Top += show ? -delta : delta;
                c.Anchor = (c.Anchor & ~(AnchorStyles.Top | AnchorStyles.Bottom)) | (show ? AnchorStyles.Top : AnchorStyles.Bottom);
            }
            if (show)
            {
                int top = lblStatus.Bottom + gap;
                txtLog.SetBounds(tabs.Left, top, tabs.Width, Math.Max(Theme.S(LogMinH), ClientSize.Height - Theme.S(12) - top));
                logGrip.SetBounds(tabs.Left, top - logGrip.Height, tabs.Width, logGrip.Height);
                txtLog.Visible = logGrip.Visible = true;
            }
            detailsShown = show;
            lnkDetails.Text = show ? "Hide details" : "Show details";
            ResumeLayout(true);
        }

        private static string LogPath
        {
            get { return Path.Combine(Ventoy.AppDir, "DriveCloner.log"); }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
        private static extern int RegisterWindowMessage(string lpString);
        private static readonly int WM_QUERYCANCELAUTOPLAY = RegisterWindowMessage("QueryCancelAutoPlay");

        protected override void WndProc(ref Message m)
        {
            // Stop Windows from auto-opening an Explorer window / AutoPlay for the disks DriveCloner mounts, while it is the active window.
            if (WM_QUERYCANCELAUTOPLAY != 0 && m.Msg == WM_QUERYCANCELAUTOPLAY) { m.Result = (IntPtr)1; return; }
            const int WM_DEVICECHANGE = 0x0219;
            if (m.Msg == WM_DEVICECHANGE)
            {
                long what = m.WParam.ToInt64();
                if (what == 0x0007 || what == 0x8000 || what == 0x8004)
                {
                    plugTimer.Stop();
                    plugTimer.Start();
                }
            }
            base.WndProc(ref m);
        }

        // ---------------------------------------------------------------- layout

        private static readonly Size PageSize = new Size(748, 292);

        private TabPage BuildHomeTab()
        {
            TabPage page = new TabPage("Home");
            page.Size = PageSize;
            home.Dock = DockStyle.Fill;
            home.Navigate += delegate(string title)
            {
                foreach (TabPage p in tabs.TabPages) if (p.Text == title) { tabs.SelectedTab = p; break; }
            };
            home.OpenNetwork = delegate { netButton.Focus(); netButton.PerformOpen(); };
            page.Controls.Add(home);
            return page;
        }

        private TabPage BuildToolsTab()
        {
            TabPage page = new TabPage("Tools");
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;

            Label lc = new Label();
            lc.Text = "Convert a disk image to a compact DYNAMIC .vhdx (so a big/sparse/fixed image can be attached and " +
                      "boots in a VM, and takes only its real size on disk):";
            lc.SetBounds(12, 12, 722, 36);
            Button btnCvConvert = new FluentButton();
            btnCvConvert.Text = "Convert image to dynamic VHDX...";
            btnCvConvert.SetBounds(12, 52, 260, 30);
            btnCvConvert.Click += delegate { ConvertToDynamic(); };

            Label sep = new Label(); sep.BorderStyle = BorderStyle.Fixed3D; sep.SetBounds(12, 100, 722, 2);
            sep.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label lv = new Label();
            lv.Text = "Verify a backup is intact. \"Create checksum\" writes a .sha256 next to the file; \"Verify\" re-reads the " +
                      "file and checks it against that checksum - run it after a backup, and again before you rely on a restore:";
            lv.SetBounds(12, 116, 722, 36);
            Button btnVfCreate = new FluentButton();
            btnVfCreate.Text = "Create checksum...";
            btnVfCreate.SetBounds(12, 156, 180, 30);
            btnVfCreate.Click += delegate { HashBackup(true); };
            Button btnVfVerify = new FluentButton();
            btnVfVerify.Text = "Verify against checksum...";
            btnVfVerify.SetBounds(200, 156, 220, 30);
            btnVfVerify.Click += delegate { HashBackup(false); };

            Label sep2 = new Label(); sep2.BorderStyle = BorderStyle.Fixed3D; sep2.SetBounds(12, 200, 722, 2);
            sep2.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label lu = new Label();
            lu.Text = "Universal Restore: inject drivers into an already-restored/cloned Windows so it boots on DIFFERENT hardware " +
                      "(INACCESSIBLE_BOOT_DEVICE after a move) - or repair a Windows that no longer starts (boot menu, EFI partition, MBR):";
            lu.SetBounds(12, 210, 722, 36);
            Button btnUniversal = new FluentButton();
            btnUniversal.Text = "Make Windows bootable on new hardware...";
            btnUniversal.SetBounds(12, 250, 300, 30);
            btnUniversal.Click += delegate { InjectDriversIntoWindows(); };
            Button btnBootRepair = new FluentButton();
            btnBootRepair.Text = "Repair Windows startup...";
            btnBootRepair.SetBounds(320, 250, 220, 30);
            btnBootRepair.Click += delegate { StartBootRepair(); };
            Button btnDriverPack = new FluentButton();
            btnDriverPack.Text = "Driver pack...";
            btnDriverPack.SetBounds(548, 250, 150, 30);
            btnDriverPack.Click += delegate { OpenDriverPack(); };

            Label sep3 = new Label(); sep3.BorderStyle = BorderStyle.Fixed3D; sep3.SetBounds(12, 296, 722, 2);
            sep3.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label lb = new Label();
            lb.Text = "Change a drive's BOOT MODE so it starts on modern UEFI-only PCs (no CSM) or on older Legacy/CSM PCs. " +
                      "Converting to UEFI changes ONLY the partition table and boot files - Windows, your programs and files are left as they are. " +
                      "Pick a drive - or an image file (.vhd/.vhdx) - below; each shows what it is NOW (never this PC's own Windows disk):";
            lb.SetBounds(12, 308, 722, 48);

            ComboBox cboBootDisk = new FluentCombo();
            cboBootDisk.DropDownStyle = ComboBoxStyle.DropDownList;
            cboBootDisk.SetBounds(12, 360, 620, 24);
            cboBootDisk.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cboBootDisk.SelectedIndexChanged += delegate
            {
                if (bootComboPopulating) return;
                BootChoice bc = cboBootDisk.SelectedItem as BootChoice;
                if (bc != null && bc.IsBrowse) AttachImageForBootConvert(cboBootDisk);
            };
            Button btnBootRefresh = new FluentButton();
            btnBootRefresh.Text = "Refresh";
            btnBootRefresh.SetBounds(640, 359, 94, 26);
            btnBootRefresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnBootRefresh.Click += delegate { PopulateBootDiskCombo(cboBootDisk); };

            Button btnToUefi = new FluentButton();
            btnToUefi.Text = "Convert to UEFI (GPT)...";
            btnToUefi.SetBounds(12, 396, 230, 30);
            btnToUefi.Click += delegate { ConvertToUefi(cboBootDisk); };
            Button btnToLegacy = new FluentButton();
            btnToLegacy.Text = "Set / repair Legacy (MBR) boot...";
            btnToLegacy.SetBounds(252, 396, 260, 30);
            btnToLegacy.Click += delegate { MakeLegacyBoot(cboBootDisk); };

            Label sep4 = new Label(); sep4.BorderStyle = BorderStyle.Fixed3D; sep4.SetBounds(12, 440, 722, 2);
            sep4.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Label lw = new Label();
            lw.Text = "Turn a captured Windows image (.wim) into a ready-to-boot .vhdx you can run in a VM: it creates a new dynamic VHDX, " +
                      "lays out UEFI/GPT, applies the image and makes it bootable. In Hyper-V, attach it to a new Generation 2 VM.";
            lw.SetBounds(12, 452, 722, 44);
            Button btnWimToVhdx = new FluentButton();
            btnWimToVhdx.Text = "Restore WIM to a bootable VHDX (for a VM)...";
            btnWimToVhdx.SetBounds(12, 500, 320, 30);
            btnWimToVhdx.Click += delegate { RestoreWimToVhdx(); };

            PopulateBootDiskCombo(cboBootDisk);

            // ---- deployment / fleet tools ----
            Label sep5 = new Label(); sep5.BorderStyle = BorderStyle.Fixed3D; sep5.SetBounds(12, 544, 722, 2);
            sep5.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Label ld = new Label();
            ld.Text = "Deploying to many PCs: \"Deployment settings\" makes every restored Windows image set itself up (computer name, local admin, " +
                      "domain join, first-boot tasks, the PC model's driver pack). The other buttons keep driver packs, an inventory and job records.";
            ld.SetBounds(12, 556, 722, 36);
            Button btnDeploy = new FluentButton();
            btnDeploy.Text = "Deployment settings...";
            btnDeploy.SetBounds(12, 596, 170, 30);
            btnDeploy.Click += delegate { using (ProvisionForm f = new ProvisionForm(Provisioning.Current)) if (f.ShowDialog(this) == DialogResult.OK) AppendLog(Provisioning.Current.Enabled ? "Deployment settings are ON for the next Restore of a .wim." : "Deployment settings are off."); };
            Button btnPack = new FluentButton();
            btnPack.Text = "Save this PC's drivers as a driver pack";
            btnPack.SetBounds(190, 596, 270, 30);
            btnPack.Click += delegate { SaveDriverPack(); };
            Button btnLibrary = new FluentButton();
            btnLibrary.Text = "Image library...";
            btnLibrary.SetBounds(468, 596, 130, 30);
            btnLibrary.Click += delegate { OpenImageLibrary(); };
            Button btnInventory = new FluentButton();
            btnInventory.Text = "Add this PC to an inventory (CSV)...";
            btnInventory.SetBounds(12, 632, 250, 30);
            btnInventory.Click += delegate { ExportInventory(); };
            Button btnReports = new FluentButton();
            btnReports.Text = "Job reports...";
            btnReports.SetBounds(270, 632, 120, 30);
            btnReports.Click += delegate { try { Process.Start("explorer.exe", "\"" + JobReport.Folder + "\""); } catch (Exception ex) { Info(ex.Message); } };
            Button btnUnlock = new FluentButton();
            btnUnlock.Text = "Unlock BitLocker drives...";
            btnUnlock.SetBounds(398, 632, 200, 30);
            btnUnlock.Click += delegate { UnlockBitLocker(); };

            // ---- checking a PC: proven free tools, downloaded on demand ----
            Label sep6 = new Label(); sep6.BorderStyle = BorderStyle.Fixed3D; sep6.SetBounds(12, 676, 722, 2);
            sep6.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Label lk = new Label();
            lk.Text = "Check a PC: scan a Windows drive for viruses while it is not running (ClamAV, or this PC's Microsoft Defender), " +
                      "or measure how fast a drive and the processor are (Microsoft DiskSpd and 7-Zip's benchmark).";
            lk.SetBounds(12, 688, 722, 36);
            Button btnVirus = new FluentButton();
            btnVirus.Text = "Scan a drive for viruses...";
            btnVirus.SetBounds(12, 728, 200, 30);
            btnVirus.Click += delegate { using (AntivirusForm f = new AntivirusForm()) f.ShowDialog(this); };
            Button btnBench = new FluentButton();
            btnBench.Text = "Speed test...";
            btnBench.SetBounds(220, 728, 140, 30);
            btnBench.Click += delegate { using (BenchForm f = new BenchForm()) f.ShowDialog(this); };
            Label sep7 = new Label(); sep7.BorderStyle = BorderStyle.Fixed3D; sep7.SetBounds(12, 768, 722, 2);
            sep7.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Label lpm = new Label();
            lpm.Text = "Partitions: see every drive's partitions, and create, format, resize, delete or re-letter them, erase a disk, " +
                       "or switch it between MBR and GPT - with Windows' own diskpart, each change only after you confirm it:";
            lpm.SetBounds(12, 780, 722, 36);
            Button btnParts = new FluentButton();
            btnParts.Text = "Partition manager...";
            btnParts.SetBounds(12, 820, 200, 30);
            btnParts.Click += delegate { OpenPartitionManager(); };
            Button btnHealth = new FluentButton();
            btnHealth.Text = "Disk health (SMART)...";
            btnHealth.SetBounds(220, 820, 180, 30);
            btnHealth.Click += delegate { OpenDiskHealth(-1); };
            Label padBottom = new Label(); padBottom.SetBounds(12, 852, 10, 10);

            page.AutoScroll = true;
            page.Controls.AddRange(new Control[] { lc, btnCvConvert, sep, lv, btnVfCreate, btnVfVerify, sep2, lu, btnUniversal, btnBootRepair, btnDriverPack,
                sep3, lb, cboBootDisk, btnBootRefresh, btnToUefi, btnToLegacy, sep4, lw, btnWimToVhdx,
                sep5, ld, btnDeploy, btnPack, btnLibrary, btnInventory, btnReports, btnUnlock, sep6, lk, btnVirus, btnBench, sep7, lpm, btnParts, btnHealth, padBottom });
            return page;
        }

        // Tools > Partition manager. "Convert to GPT - keep everything" comes back here and runs the mbr2gpt flow above.
        private void OpenPartitionManager()
        {
            if (job != null && !job.Finished) { Info("Wait for the running operation to finish first - it may be using a disk."); return; }
            int toGpt;
            using (PartitionManagerForm f = new PartitionManagerForm(AppendLog))
            {
                f.ShowDialog(this);
                toGpt = f.ConvertToGptDisk;
            }
            if (toGpt < 0) return;
            DiskInfo d = Inventory.Find(toGpt);
            if (d == null) { Info("Disk " + toGpt + " is not there any more."); return; }
            ConvertToUefi(d, delegate { });
        }

        // One entry in the boot-mode picker: either a disk (physical or an attached image) or the "pick an image file" sentinel.
        private sealed class BootChoice
        {
            public readonly DiskInfo Disk;
            public readonly bool IsBrowse;
            private BootChoice(DiskInfo d, bool browse) { Disk = d; IsBrowse = browse; }
            public BootChoice(DiskInfo d) : this(d, false) { }
            public static BootChoice Browse() { return new BootChoice(null, true); }

            public override string ToString()
            {
                if (IsBrowse) return "[ Pick an image file (.vhd / .vhdx) to convert... ]";
                string style = (Disk.Style ?? "").ToUpperInvariant();
                string mode = style.Contains("GPT") ? "NOW: UEFI (GPT)" : style.Contains("MBR") ? "NOW: Legacy (MBR)" : "NOW: style unknown";
                StringBuilder sb = new StringBuilder();
                sb.Append("Disk ").Append(Disk.Number).Append("  -  ").Append(Disk.Name.Length > 0 ? Disk.Name : "Unknown drive");
                sb.Append("  -  ").Append(Util.Size(Disk.Size)).Append("  -  ").Append(mode);
                string letters = Disk.Letters;
                if (letters.Length > 0) sb.Append("  [").Append(letters).Append("]");
                if (Disk.Bus != null && Disk.Bus.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) >= 0) sb.Append("  (attached image)");
                if (Disk.HostsWindows) sb.Append("  ** THIS PC'S WINDOWS - do not convert **");
                if (Disk.IsOffline) sb.Append("  (offline)");
                return sb.ToString();
            }
        }

        private bool bootComboPopulating;

        private void PopulateBootDiskCombo(ComboBox cbo)
        {
            bootComboPopulating = true;
            try
            {
                BootChoice prev = cbo.SelectedItem as BootChoice;
                int prevNum = (prev != null && prev.Disk != null) ? prev.Disk.Number : -1;
                cbo.Items.Clear();
                try
                {
                    foreach (DiskInfo d in Inventory.List())
                        cbo.Items.Add(new BootChoice(d));
                }
                catch (Exception ex) { Info("Could not list the disks on this PC:\r\n\r\n" + ex.Message); }
                cbo.Items.Add(BootChoice.Browse());
                int pick = 0;
                if (prevNum >= 0)
                    for (int i = 0; i < cbo.Items.Count; i++)
                    {
                        BootChoice b = cbo.Items[i] as BootChoice;
                        if (b != null && b.Disk != null && b.Disk.Number == prevNum) { pick = i; break; }
                    }
                if (cbo.Items.Count > 0) cbo.SelectedIndex = pick;
            }
            finally { bootComboPopulating = false; }
        }

        private void SelectBootDiskByNumber(ComboBox cbo, int number)
        {
            if (number < 0) return;
            for (int i = 0; i < cbo.Items.Count; i++)
            {
                BootChoice bc = cbo.Items[i] as BootChoice;
                if (bc != null && bc.Disk != null && bc.Disk.Number == number) { cbo.SelectedIndex = i; return; }
            }
        }

        private DiskInfo SelectedBootDisk(ComboBox cbo)
        {
            BootChoice bc = cbo.SelectedItem as BootChoice;
            if (bc == null || bc.IsBrowse || bc.Disk == null)
            { Info("Pick a drive from the list first - or choose \"Pick an image file...\" to attach a .vhd/.vhdx."); return null; }
            DiskInfo now = Inventory.Find(bc.Disk.Number);
            if (now == null) { Info("That disk is no longer connected. Click Refresh and pick again."); return null; }
            if (now.HostsWindows)
            {
                Info("That is THIS PC's own running Windows disk. Changing the live system disk from inside Windows is not allowed.\r\n\r\n" +
                     "Pick the cloned/target drive instead - or, to convert the machine you are running on, do it from the DriveCloner rescue (WinPE) environment.");
                return null;
            }
            return now;
        }

        // Attach a .vhd/.vhdx so it appears in the picker as a disk that can be converted. Detach it from the Recovery tab when done.
        private void AttachImageForBootConvert(ComboBox cbo)
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); PopulateBootDiskCombo(cbo); return; }
            if (recAttachedVhd != null)
            { Info("DriveCloner already has an image attached:\r\n" + recAttachedVhd + "\r\n\r\nDetach it (Recovery tab) before attaching another."); PopulateBootDiskCombo(cbo); return; }
            string path;
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Pick an image to convert (.vhd / .vhdx)";
                dlg.Filter = "Virtual disks (*.vhd;*.vhdx;*.avhdx)|*.vhd;*.vhdx;*.avhdx|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) { PopulateBootDiskCombo(cbo); return; }
                path = dlg.FileName;
            }
            if (!File.Exists(path)) { Info("That file was not found."); PopulateBootDiskCombo(cbo); return; }
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".img" || ext == ".raw" || ext == ".dd")
            { Info("Raw " + ext + " images can't be attached directly. First convert it with Tools -> \"Convert image to dynamic VHDX...\", then pick the .vhdx here."); PopulateBootDiskCombo(cbo); return; }
            FileAttributes at; try { at = File.GetAttributes(path); } catch (Exception) { at = 0; }
            if ((at & FileAttributes.Encrypted) != 0) { Info("That image is EFS-encrypted; diskpart can't attach it. Decrypt it first."); PopulateBootDiskCombo(cbo); return; }
            if ((at & FileAttributes.Compressed) != 0) { Info("That image is NTFS-compressed; diskpart can't attach it. Uncompress it first."); PopulateBootDiskCombo(cbo); return; }
            if ((at & FileAttributes.SparseFile) != 0) { Info("That image is sparse; diskpart can't attach it. Convert it to a dynamic VHDX first (Tools -> Convert image to dynamic VHDX)."); PopulateBootDiskCombo(cbo); return; }

            // A disk that Hyper-V checkpoints (.avhdx children) depend on must never be attached read-write: any write to a
            // parent invalidates every child and corrupts the VM's checkpoint chain. For an .avhdx we cannot tell which
            // sibling is the newest, so any sibling of the same disk is refused too.
            try
            {
                string stem = Path.GetFileNameWithoutExtension(path);
                if (ext == ".avhdx" || ext == ".avhd")
                {
                    int us = stem.LastIndexOf('_');
                    if (us > 0) stem = stem.Substring(0, us);
                }
                List<string> kids = new List<string>();
                foreach (string f in Directory.GetFiles(Path.GetDirectoryName(path), "*.avhd*"))
                    if (!string.Equals(f, path, StringComparison.OrdinalIgnoreCase) &&
                        Path.GetFileName(f).StartsWith(stem + "_", StringComparison.OrdinalIgnoreCase))
                        kids.Add(Path.GetFileName(f));
                if (kids.Count > 0)
                {
                    Info("That disk belongs to a Hyper-V VM that has checkpoints:\r\n    " + kids[0] +
                         (kids.Count > 1 ? "\r\n    (+ " + (kids.Count - 1) + " more)" : "") +
                         "\r\n\r\nChanging it would corrupt the checkpoint chain. In Hyper-V Manager delete (merge) the VM's checkpoints first, " +
                         "or export the VM and convert the exported disk.");
                    PopulateBootDiskCombo(cbo);
                    return;
                }
            }
            catch (Exception) { }

            int[] picked = { -1 };
            StartOp(delegate(Job j)
            {
                j.Begin("Attaching " + Path.GetFileName(path), 0);
                HashSet<int> before = new HashSet<int>();
                foreach (DiskInfo di in Inventory.List()) before.Add(di.Number);
                DiskPart.Attach(path);
                recAttachedVhd = path;
                foreach (DiskInfo di in Inventory.List())
                    if (!before.Contains(di.Number)) { picked[0] = di.Number; break; }
                j.Summary = "Attached " + Path.GetFileName(path) + ". Choose its boot mode, then press Detach (Recovery tab) when done so the file flushes and unlocks.";
            }, delegate { PopulateBootDiskCombo(cbo); SelectBootDiskByNumber(cbo, picked[0]); });
        }

        // Convert an MBR/Legacy disk to GPT/UEFI in place with Windows' mbr2gpt (data preserved; validated first, nothing changes on failure).
        // One logical partition (inside an extended container) that blocks mbr2gpt and must be moved aside.
        private sealed class LogicalPart
        {
            public long Offset;
            public char Letter;
            public long SizeBytes;
            public long UsedBytes;
            public string Label = "";
            public string Describe()
            {
                return (Letter != '\0' ? Letter + ": " : "(no letter) ") +
                       (string.IsNullOrEmpty(Label) ? "" : "\"" + Label + "\" ") +
                       Util.Size(SizeBytes) + " (" + Util.Size(UsedBytes) + " used)";
            }
        }

        private void ConvertToUefi(ComboBox cbo)
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            DiskInfo d = SelectedBootDisk(cbo);
            if (d == null) return;
            ConvertToUefi(d, delegate { PopulateBootDiskCombo(cbo); });
        }

        // Also reached from the partition manager ("Convert to GPT - keep everything").
        private void ConvertToUefi(DiskInfo d, MethodInvoker after)
        {
            if ((d.Style ?? "").ToUpperInvariant().Contains("GPT"))
            { Info("Disk " + d.Number + " is already GPT/UEFI - nothing to convert. It should boot on UEFI PCs as-is."); return; }

            long extOffset; List<LogicalPart> logicals;
            try { DetectBlocking(d.Number, out extOffset, out logicals); }
            catch (Exception ex) { Info("Could not read the disk layout:\r\n\r\n" + ex.Message); return; }

            int diskNo = d.Number; string ident = d.Identity;

            // --- Simple case: no extended/logical partition -> straight mbr2gpt ---
            if (extOffset < 0)
            {
                DialogResult go = MessageBox.Show(this,
                    "Convert to UEFI (GPT):\r\n" + d + "\r\n\r\n" +
                    "This flips the disk from MBR/Legacy to GPT so it boots on modern UEFI-only PCs (like your HP 290 - no CSM needed). " +
                    "It changes ONLY the partition table and boot files; Windows, your programs, files and settings are left exactly as they are.\r\n\r\n" +
                    "The disk is CHECKED first and NOTHING is changed if the check fails. Back up anything important first. Convert now?",
                    "Convert to UEFI (GPT)", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
                if (go != DialogResult.OK) return;
                StartOp(delegate(Job j)
                {
                    VerifyTarget(diskNo, ident);
                    RunMbr2Gpt(j, diskNo);
                    j.Summary = "Disk " + diskNo + " is now GPT/UEFI.\r\n\r\n" +
                                "Connect it internally and boot it in UEFI mode - Secure Boot can stay ON, and no CSM/Legacy is needed. " +
                                "On your HP 290 it should now show up as a UEFI boot option.";
                }, delegate { after(); });
                return;
            }

            // --- Blocking extended/logical partition present: offer the automatic keep-data flow ---
            long totalUsed = 0;
            StringBuilder desc = new StringBuilder();
            foreach (LogicalPart lp in logicals) { desc.Append("    - ").Append(lp.Describe()).Append("\r\n"); totalUsed += lp.UsedBytes; }
            if (logicals.Count == 0) desc.Append("    - (an empty extended partition)\r\n");

            DialogResult go2 = MessageBox.Show(this,
                "Disk " + diskNo + " has an EXTENDED/LOGICAL partition, which mbr2gpt cannot convert:\r\n\r\n" + desc +
                "\r\nDriveCloner can convert it anyway, WITHOUT losing that data, automatically:\r\n" +
                "    1. Copy the above partition(s) to a backup folder you choose" + (totalUsed > 0 ? " (needs ~" + Util.Size(totalUsed) + " free)" : "") + ".\r\n" +
                "    2. Remove the extra partition(s).  Your boot partition and Windows are left untouched.\r\n" +
                "    3. Convert the disk to GPT/UEFI with mbr2gpt.\r\n" +
                "    4. Recreate the partition(s) and copy the data back.\r\n\r\n" +
                "The backup folder is KEPT until it all succeeds. NOTE: this still changes this Windows' boot mode - if it is your special " +
                "secured install, test on a CLONE first and keep the original as a fallback.\r\n\r\nProceed?",
                "Convert to UEFI - keep data", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
            if (go2 != DialogResult.OK) return;

            string backupRoot = null;
            if (logicals.Count > 0)
            {
                using (FolderBrowserDialog fb = new FolderBrowserDialog())
                {
                    fb.Description = "Choose a backup folder on ANOTHER drive (needs ~" + Util.Size(totalUsed) + " free) to hold the data during the convert.";
                    if (fb.ShowDialog(this) != DialogResult.OK) return;
                    backupRoot = fb.SelectedPath;
                }
                try
                {
                    string rootPath = Path.GetPathRoot(backupRoot);
                    DriveInfo bi = new DriveInfo(rootPath);
                    if (bi.AvailableFreeSpace < totalUsed + (100L * 1024 * 1024))
                    { Info("That location has only " + Util.Size(bi.AvailableFreeSpace) + " free, but about " + Util.Size(totalUsed) + " is needed. Pick another drive."); return; }
                    char bl = char.ToUpperInvariant(rootPath[0]);
                    foreach (DiskInfo di in Inventory.List())
                        if (di.Number == diskNo)
                            foreach (PartInfo p in di.Parts)
                                if (p.Letter != '\0' && char.ToUpperInvariant(p.Letter) == bl)
                                { Info("The backup folder is on the SAME disk you are converting. Choose a folder on a DIFFERENT drive."); return; }
                }
                catch (Exception ex) { Info("Could not check the backup location:\r\n\r\n" + ex.Message); return; }
            }

            string backupRootF = backupRoot;
            StartOp(delegate(Job j) { ConvertToUefiKeepDataWork(j, diskNo, ident, extOffset, logicals, backupRootF); },
                    delegate { after(); });
        }

        // Read the disk's MBR layout; report the extended partition offset (-1 if none) and the logical partitions inside it.
        private void DetectBlocking(int diskNo, out long extOffset, out List<LogicalPart> logicals)
        {
            extOffset = -1;
            logicals = new List<LogicalPart>();
            string script =
                "$dn=" + diskNo + "\r\n" +
                "$gps = Get-Partition -DiskNumber $dn\r\n" +
                "$ext = $gps | Where-Object { $_.MbrType -eq 5 -or $_.MbrType -eq 15 -or $_.Type -like '*Extended*' } | Select-Object -First 1\r\n" +
                "$w = @(Get-CimInstance Win32_DiskPartition | Where-Object { $_.DiskIndex -eq $dn })\r\n" +
                "if($ext){\r\n" +
                "  foreach($p in $gps){\r\n" +
                "    if($ext -and $p.PartitionNumber -eq $ext.PartitionNumber){ continue }\r\n" +
                "    $match = $w | Where-Object { [int64]$_.StartingOffset -eq [int64]$p.Offset } | Select-Object -First 1\r\n" +
                "    $inRange = ($p.Offset -gt $ext.Offset -and $p.Offset -lt ($ext.Offset + $ext.Size))\r\n" +
                "    $isLogical = $inRange -or ($match -and -not $match.PrimaryPartition)\r\n" +
                "    if($isLogical){\r\n" +
                "      $dl=''; $used=0; $lab=''\r\n" +
                "      if($p.DriveLetter -and [int][char]$p.DriveLetter -ne 0){ $dl=[string]$p.DriveLetter; try{ $v=Get-Volume -DriveLetter $p.DriveLetter -ErrorAction Stop; $used=[int64]($v.Size-$v.SizeRemaining); $lab=$v.FileSystemLabel }catch{} }\r\n" +
                "      \"LOG`t$($p.Offset)`t$dl`t$($p.Size)`t$used`t$lab\"\r\n" +
                "    }\r\n" +
                "  }\r\n" +
                "  \"EXT`t$($ext.Offset)\"\r\n" +
                "} else { 'NOEXT' }\r\n";
            string outp = Ps.Must(script, null, 60000, "Could not read the disk layout.");
            foreach (string raw in outp.Replace("\r", "").Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                string[] f = line.Split('\t');
                if (f[0] == "LOG" && f.Length >= 5)
                {
                    LogicalPart lp = new LogicalPart();
                    long.TryParse(f[1], out lp.Offset);
                    lp.Letter = (f[2].Length > 0) ? f[2][0] : '\0';
                    long.TryParse(f[3], out lp.SizeBytes);
                    long.TryParse(f[4], out lp.UsedBytes);
                    lp.Label = (f.Length >= 6) ? f[5] : "";
                    logicals.Add(lp);
                }
                else if (f[0] == "EXT" && f.Length >= 2)
                {
                    long.TryParse(f[1], out extOffset);
                }
            }
        }

        private void ConvertToUefiKeepDataWork(Job j, int diskNo, string ident, long extOffset, List<LogicalPart> logicals, string backupRoot)
        {
            string exe = Path.Combine(Environment.SystemDirectory, "mbr2gpt.exe");
            if (!File.Exists(exe)) throw new IOException("mbr2gpt.exe was not found on this PC (needs Windows 10 or 11).");
            VerifyTarget(diskNo, ident);
            string robo = Path.Combine(Environment.SystemDirectory, "robocopy.exe");
            // /COPYALL keeps ACLs + owner + auditing, /B reads in backup mode (this app runs elevated, so files the admin has
            // no ACL access to are still copied), /SL copies file symlinks as links. /COPYALL needs an NTFS/ReFS backup
            // folder; on FAT/exFAT fall back to data+attributes+times (and 2-second time matching for the verify pass).
            // /XJ: junctions are skipped, not followed (following them can loop or copy another volume).
            bool aclCapable = false;
            if (backupRoot != null)
            {
                try
                {
                    string fs = new DriveInfo(Path.GetPathRoot(backupRoot)).DriveFormat;
                    aclCapable = string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase) || string.Equals(fs, "ReFS", StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception) { }
                if (!aclCapable && logicals.Count > 0)
                    j.Log("Note: the backup folder is not on an NTFS drive, so file permissions (ACLs/owner) cannot be kept - only data, attributes and times are copied.");
            }
            string roTail = "/E " + (aclCapable ? "/COPYALL /DCOPY:DAT" : "/COPY:DAT /DCOPY:DAT /FFT") +
                            " /B /SL /R:1 /W:1 /XJ /NFL /NDL /NP /NJH /NJS";
            const string roExclude = " /XD \"System Volume Information\" \"$RECYCLE.BIN\"";

            // 1. Back up each logical partition to the backup folder, then VERIFY the copy before anything is removed.
            List<string[]> restorePlan = new List<string[]>();   // { backupDir, label, sizeBytes, usedBytes, originalLetter }
            foreach (LogicalPart lp in logicals)
            {
                char letter = lp.Letter;
                if (letter == '\0') letter = AssignTempLetterByOffset(diskNo, lp.Offset);
                if (letter == '\0') throw new IOException("Could not reach a logical partition to back it up (no drive letter). Nothing was changed.");
                string dir = Path.Combine(backupRoot, "dc_disk" + diskNo + "_off" + lp.Offset + "_" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                Directory.CreateDirectory(dir);
                j.Begin("Backing up " + letter + ":  (" + Util.Size(lp.UsedBytes) + ")", 0);
                j.Log("robocopy " + letter + ":\\ -> " + dir);
                StringBuilder ro = new StringBuilder();
                int rc = Proc.Run(robo, letter + ":\\ \"" + dir + "\" " + roTail + roExclude, j, null, ro);
                if (rc >= 8) throw new IOException("Backup of " + letter + ": failed (robocopy code " + rc + "). Nothing on the disk was changed.\r\n\r\n" + Proc.Tail(ro, 6));

                // robocopy stamps the drive root's Hidden+System attributes onto the backup folder - make it visible again.
                try
                {
                    DirectoryInfo bd = new DirectoryInfo(dir);
                    bd.Attributes = bd.Attributes & ~(FileAttributes.Hidden | FileAttributes.System);
                }
                catch (Exception) { }

                // Verify: a list-only pass compares every file (name, size, time) and counts files + bytes on both sides.
                // Exit bit 1 = some file is missing/different in the backup; 8+ = something could not be read.
                j.Begin("Verifying the backup of " + letter + ":", 0);
                StringBuilder vo = new StringBuilder();
                int vrc = Proc.Run(robo, letter + ":\\ \"" + dir + "\" " + roTail.Replace(" /NJS", "") + roExclude + " /L /BYTES", j, null, vo);
                if (vrc >= 8 || (vrc & 1) != 0)
                    throw new IOException("The backup of " + letter + ": does not match the partition (verify code " + vrc +
                        ") - some files are missing or differ in the backup, so NOTHING on the disk was changed.\r\n" +
                        "Close programs using " + letter + ": and try again.\r\n\r\n" + Proc.Tail(vo, 8));
                j.Log("Backup of " + letter + ": verified - every file and byte count matches.");

                restorePlan.Add(new string[] { dir, lp.Label ?? "", lp.SizeBytes.ToString(CultureInfo.InvariantCulture),
                                               lp.UsedBytes.ToString(CultureInfo.InvariantCulture), lp.Letter == '\0' ? "" : lp.Letter.ToString() });
            }

            // 2. Remove the logical partition(s) then the extended container (selected by exact byte offset).
            j.Begin("Removing the extra partition(s)", 0);
            VerifyTarget(diskNo, ident);
            StringBuilder del = new StringBuilder();
            del.Append("$dn=").Append(diskNo).Append("\r\n");
            foreach (LogicalPart lp in logicals)
                del.Append("Get-Partition -DiskNumber $dn | Where-Object { $_.Offset -eq ").Append(lp.Offset)
                   .Append(" } | Remove-Partition -Confirm:$false -ErrorAction Stop\r\n");
            del.Append("$e = Get-Partition -DiskNumber $dn | Where-Object { $_.Offset -eq ").Append(extOffset).Append(" }\r\n");
            del.Append("if($e){ $e | Remove-Partition -Confirm:$false -ErrorAction SilentlyContinue }\r\n");
            del.Append("$still = Get-Partition -DiskNumber $dn | Where-Object { $_.MbrType -eq 5 -or $_.MbrType -eq 15 -or $_.Type -like '*Extended*' }\r\n");
            del.Append("if($still){ throw 'An extended partition still remains after removal.' }\r\n");
            del.Append("'ok'\r\n");
            Ps.Must(del.ToString(), null, 5 * 60 * 1000,
                    "Could not remove the extra partition(s)." + (backupRoot != null ? " Your data is safe in:\r\n" + backupRoot : ""));

            // 3. Convert MBR -> GPT/UEFI. If it fails here, the extra partition is already removed - the data is still
            //    safe in the backup folder, and the error must say so.
            try { RunMbr2Gpt(j, diskNo); }
            catch (Exception ex)
            {
                throw new IOException(ex.Message +
                    (backupRoot != null ? "\r\n\r\nYour backed-up data is safe in:\r\n" + backupRoot +
                     "\r\n(The extra partition was removed but the disk was not converted. You can create a new partition and copy the data back.)" : ""));
            }

            // 4. Recreate the partition(s) and copy the data back.
            for (int ri = 0; ri < restorePlan.Count; ri++)
            {
                string[] rp = restorePlan[ri];
                string dir = rp[0]; string label = rp[1];
                long size = long.Parse(rp[2], CultureInfo.InvariantCulture);
                long used = long.Parse(rp[3], CultureInfo.InvariantCulture);
                // Space that must stay free for the partitions still to be recreated after this one, so that a
                // "does not fit at its old size" fallback can never swallow the whole disk.
                long reserve = 0;
                for (int k = ri + 1; k < restorePlan.Count; k++) reserve += long.Parse(restorePlan[k][2], CultureInfo.InvariantCulture);
                long minSize = used > 0 ? used + used / 20 + 64L * 1024 * 1024 : 16L * 1024 * 1024;

                // Prefer the partition's original drive letter when it is still free.
                char want = rp[4].Length > 0 ? char.ToUpperInvariant(rp[4][0]) : '\0';
                if (want != '\0')
                {
                    try { foreach (string ld in Environment.GetLogicalDrives()) if (ld.Length > 0 && char.ToUpperInvariant(ld[0]) == want) want = '\0'; }
                    catch (Exception) { want = '\0'; }
                }
                if (want == '\0') want = FirstFreeLetter(null);
                if (want == '\0') throw new IOException("Converted OK, but no drive letter is free to mount the recreated partition. Your data is safe in:\r\n" + dir);

                j.Begin("Recreating a partition and restoring its data", 0);
                string create =
                    "$dn=" + diskNo + "\r\n$sz=" + size.ToString(CultureInfo.InvariantCulture) +
                    "\r\n$reserve=" + reserve.ToString(CultureInfo.InvariantCulture) +
                    "\r\n$min=" + minSize.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                    "try { $p = New-Partition -DiskNumber $dn -Size $sz -ErrorAction Stop }\r\n" +
                    "catch {\r\n" +
                    "  $avail = [int64](Get-Disk -Number $dn).LargestFreeExtent - $reserve\r\n" +
                    "  $avail = [int64]([math]::Floor($avail / 1MB)) * 1MB - 1MB\r\n" +
                    "  if($avail -lt $min){ throw ('Not enough free space to recreate the partition (only {0} MB is available).' -f [int64]($avail / 1MB)) }\r\n" +
                    "  $p = New-Partition -DiskNumber $dn -Size $avail -ErrorAction Stop\r\n" +
                    "}\r\n" +
                    "Start-Sleep -Milliseconds 500\r\n" +
                    "$p | Format-Volume -FileSystem NTFS -NewFileSystemLabel " + Ps.Q(string.IsNullOrEmpty(label) ? "Data" : label) + " -Confirm:$false -Force | Out-Null\r\n" +
                    "Add-PartitionAccessPath -DiskNumber $dn -PartitionNumber $p.PartitionNumber -AccessPath '" + want + ":\\' -ErrorAction Stop\r\n" +
                    "$q = Get-Partition -DriveLetter " + want + " -ErrorAction SilentlyContinue\r\n" +
                    "if($q -and $q.DiskNumber -eq $dn -and $q.PartitionNumber -eq $p.PartitionNumber){ 'LETTER=" + want + "' } else { 'LETTER=' }\r\n";
                string letterOut = Ps.Must(create, null, 5 * 60 * 1000,
                    "Converted OK, but could not recreate a data partition. Your data is safe in:\r\n" + dir);
                // Only an explicit, verified LETTER= line is trusted (never a stray character from other output).
                Match lm = Regex.Match(letterOut, @"LETTER=([A-Za-z])");
                char nl = lm.Success ? char.ToUpperInvariant(lm.Groups[1].Value[0]) : '\0';
                if (nl == '\0') throw new IOException("Converted OK, but the recreated partition got no drive letter. Your data is safe in:\r\n" + dir);
                j.Log("robocopy " + dir + " -> " + nl + ":\\");
                StringBuilder ro2 = new StringBuilder();
                int rc2 = Proc.Run(robo, "\"" + dir + "\" " + nl + ":\\ " + roTail, j, null, ro2);
                if (rc2 >= 8) throw new IOException("Converted OK, but copying data back failed (robocopy code " + rc2 + "). Your data is safe in:\r\n" + dir);
            }

            j.Summary = "Disk " + diskNo + " is now GPT/UEFI" + (restorePlan.Count > 0 ? " and your data was restored" : "") + ".\r\n\r\n" +
                        "Connect it internally and boot in UEFI mode (Secure Boot can stay ON; no CSM needed). On your HP 290 it should now be a UEFI boot option." +
                        (backupRoot != null ? "\r\n\r\nYour backup copy is KEPT at:\r\n" + backupRoot + "\r\nDelete it once you've confirmed everything is fine." : "");
        }

        // Give the partition at this byte offset a drive letter (for backup); returns '\0' if it couldn't.
        private char AssignTempLetterByOffset(int diskNo, long offset)
        {
            string script =
                "$p = Get-Partition -DiskNumber " + diskNo + " | Where-Object { $_.Offset -eq " + offset + " } | Select-Object -First 1\r\n" +
                "if($p -and -not $p.DriveLetter){ try{ Add-PartitionAccessPath -DiskNumber " + diskNo + " -PartitionNumber $p.PartitionNumber -AssignDriveLetter -ErrorAction Stop }catch{}; $p = Get-Partition -DiskNumber " + diskNo + " -PartitionNumber $p.PartitionNumber }\r\n" +
                "if($p -and $p.DriveLetter -and [int][char]$p.DriveLetter -ne 0){ 'LETTER=' + [string]$p.DriveLetter } else { 'LETTER=' }\r\n";
            string o = Ps.Must(script, null, 60000, "Could not assign a drive letter to a partition.");
            Match m = Regex.Match(o, @"LETTER=([A-Za-z])");
            if (!m.Success) return '\0';
            char letter = char.ToUpperInvariant(m.Groups[1].Value[0]);
            // Verify the assigned letter really maps to the partition at this exact offset (never trust a stray letter).
            try
            {
                string check = Ps.Must("$p = Get-Partition -DriveLetter " + letter + " -ErrorAction SilentlyContinue\r\n" +
                    "if($p -and $p.DiskNumber -eq " + diskNo + " -and [int64]$p.Offset -eq " + offset + "){ 'OK' } else { 'NO' }\r\n",
                    null, 30000, "Could not verify the assigned drive letter.");
                if (check.IndexOf("OK", StringComparison.Ordinal) < 0) return '\0';
            }
            catch (Exception) { return '\0'; }
            return letter;
        }

        // Make sure the disk we are about to modify is still the one we targeted, and never this PC's Windows.
        private void VerifyTarget(int diskNo, string ident)
        {
            DiskInfo now = Inventory.Find(diskNo);
            if (now == null) throw new IOException("The target disk (Disk " + diskNo + ") is no longer connected - aborting before any change.");
            if (now.Identity != ident) throw new IOException("Disk " + diskNo + " changed identity (it may have re-enumerated / a different drive is now at that number) - aborting before any change.");
            if (now.HostsWindows) throw new IOException("Refusing: Disk " + diskNo + " is this PC's own running Windows disk.");
        }

        // mbr2gpt validate + convert on a disk (throws with the tool's output on any failure).
        private void RunMbr2Gpt(Job j, int diskNo)
        {
            string exe = Path.Combine(Environment.SystemDirectory, "mbr2gpt.exe");
            if (!File.Exists(exe)) throw new IOException("mbr2gpt.exe was not found on this PC (needs Windows 10 or 11).");
            j.Cancelable = false;   // never kill mbr2gpt mid-rewrite of the partition table
            j.Begin("Checking disk " + diskNo + " can be converted", 0);
            j.Log("mbr2gpt /validate /disk:" + diskNo + " /allowFullOS");
            StringBuilder vo = new StringBuilder();
            int vc = Proc.Run(exe, "/validate /disk:" + diskNo + " /allowFullOS", j, null, vo);
            if (vc != 0)
                throw new IOException("mbr2gpt validation failed (code " + vc + "). Nothing was changed.\r\n\r\n" + Proc.Tail(vo, 8));
            j.Begin("Converting disk " + diskNo + " to GPT/UEFI", 0);
            j.Log("mbr2gpt /convert /disk:" + diskNo + " /allowFullOS");
            StringBuilder co = new StringBuilder();
            int cc = Proc.Run(exe, "/convert /disk:" + diskNo + " /allowFullOS", j, null, co);
            if (cc != 0)
                throw new IOException("The conversion did not complete (mbr2gpt code " + cc + "):\r\n\r\n" + Proc.Tail(co, 8) +
                    "\r\n\r\nIf it failed part-way, try again from the DriveCloner rescue (WinPE) environment, where the disk is fully offline.");
        }

        // (Re)write Legacy BIOS boot files on an MBR disk so it starts on CSM/Legacy PCs. GPT->MBR is one-way, so not attempted.
        private void MakeLegacyBoot(ComboBox cbo)
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            DiskInfo d = SelectedBootDisk(cbo);
            if (d == null) return;

            if ((d.Style ?? "").ToUpperInvariant().Contains("GPT"))
            {
                Info("Disk " + d.Number + " is GPT (UEFI-style).\r\n\r\n" +
                     "Windows has no safe in-place way to turn GPT back into MBR/Legacy (mbr2gpt is one-way, and a GPT->MBR conversion would " +
                     "have to wipe the disk). To get a Legacy/CSM drive, clone or restore onto a disk that is MBR.\r\n\r\n" +
                     "In practice almost every PC from the last decade boots UEFI, so converting TO UEFI is usually the better fix.");
                return;
            }

            DialogResult go = MessageBox.Show(this,
                "Set / repair Legacy (BIOS) boot on:\r\n" + d + "\r\n\r\n" +
                "This (re)writes the Legacy boot files so the disk starts on older CSM/Legacy PCs. It only writes boot files - it does NOT " +
                "repartition the disk or touch your Windows, programs or data.\r\n\r\nContinue?",
                "Set / repair Legacy boot", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if (go != DialogResult.OK) return;

            int diskNo = d.Number;
            string ident = d.Identity;
            StartOp(delegate(Job j)
            {
                j.Begin("Writing Legacy boot files on disk " + diskNo, 0);
                VerifyTarget(diskNo, ident);   // still the same disk, and never this PC's own Windows disk
                string script =
                    "$dn = " + diskNo + "\r\n" +
                    "$added = New-Object System.Collections.ArrayList\r\n" +
                    "$rc = -1; $winL = ''; $sysL = ''\r\n" +
                    "function Find-Win($dn){\r\n" +
                    "  foreach($p in (Get-Partition -DiskNumber $dn | Sort-Object Size -Descending)){\r\n" +
                    "    $dl = $p.DriveLetter\r\n" +
                    "    if($dl){ if(Test-Path ('{0}:\\Windows\\System32\\ntoskrnl.exe' -f $dl)){ return $p } }\r\n" +
                    "  }\r\n" +
                    "  return $null\r\n" +
                    "}\r\n" +
                    "try {\r\n" +   // the finally below removes the temporary drive letters even when something throws
                    "$win = Find-Win $dn\r\n" +
                    "if(-not $win){\r\n" +
                    "  foreach($p in (Get-Partition -DiskNumber $dn | Where-Object { -not $_.DriveLetter -and $_.Size -gt 15GB })){\r\n" +
                    "    try{ Add-PartitionAccessPath -DiskNumber $dn -PartitionNumber $p.PartitionNumber -AssignDriveLetter -ErrorAction Stop; [void]$added.Add($p.PartitionNumber) }catch{}\r\n" +
                    "  }\r\n" +
                    "  $win = Find-Win $dn\r\n" +
                    "}\r\n" +
                    "if(-not $win){ throw 'No bootable Windows was found on that disk (no \\Windows\\System32\\ntoskrnl.exe).' }\r\n" +
                    "$winL = (Get-Partition -DiskNumber $dn -PartitionNumber $win.PartitionNumber).DriveLetter\r\n" +
                    "$sys = Get-Partition -DiskNumber $dn | Sort-Object Offset | Select-Object -First 1\r\n" +
                    "$sysL = $sys.DriveLetter\r\n" +
                    "if(-not $sysL){\r\n" +
                    "  try{ Add-PartitionAccessPath -DiskNumber $dn -PartitionNumber $sys.PartitionNumber -AssignDriveLetter -ErrorAction Stop; [void]$added.Add($sys.PartitionNumber); $sysL=(Get-Partition -DiskNumber $dn -PartitionNumber $sys.PartitionNumber).DriveLetter }catch{}\r\n" +
                    "}\r\n" +
                    "if(-not $sysL){ $sysL = $winL }\r\n" +
                    "$sysPart = Get-Partition -DiskNumber $dn | Where-Object { $_.DriveLetter -eq $sysL } | Select-Object -First 1\r\n" +
                    "try{ Set-Partition -DiskNumber $dn -PartitionNumber $sysPart.PartitionNumber -IsActive $true -ErrorAction Stop }catch{}\r\n" +
                    "& \"$env:windir\\System32\\bcdboot.exe\" ('{0}:\\Windows' -f $winL) /s ('{0}:' -f $sysL) /f BIOS\r\n" +
                    "$rc = $LASTEXITCODE\r\n" +
                    "} finally {\r\n" +
                    "foreach($pn in $added){ try{ $l=(Get-Partition -DiskNumber $dn -PartitionNumber $pn).DriveLetter; if($l){ Remove-PartitionAccessPath -DiskNumber $dn -PartitionNumber $pn -AccessPath ('{0}:\\' -f $l) -ErrorAction Stop } }catch{} }\r\n" +
                    "}\r\n" +
                    "if($rc -ne 0){ throw ('bcdboot failed with code {0}.' -f $rc) }\r\n" +
                    "'Legacy boot written. Windows={0}: System={1}:' -f $winL,$sysL\r\n";
                string outp = Ps.Must(script, null, 10 * 60 * 1000,
                    "Could not write the Legacy boot files on disk " + diskNo + ".");
                j.Log(outp);
                j.Summary = "Legacy (BIOS) boot files were written on disk " + diskNo + ".\r\n\r\n" +
                            "It will boot on PCs that have CSM/Legacy enabled, connected internally. (UEFI-only PCs still need the UEFI/GPT conversion.)";
            }, delegate { PopulateBootDiskCombo(cbo); });
        }

        // Universal Restore: add drivers to an offline (restored/cloned) Windows so it boots on other hardware.
        // Tools > "Make Windows bootable on new hardware": the driver swap for a Windows that is already on a drive.
        private void InjectDriversIntoWindows()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            SwapOptions o;
            string root;
            using (HardwareSwapForm f = new HardwareSwapForm(HardwareSwap.ForRestore, true, null))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                o = f.Options;
                root = f.TargetRoot;
            }
            StartOp(delegate(Job j)
            {
                j.ShowBytes = false;
                j.Note("Target", root);
                SwapReport r = HardwareSwap.Apply(j, root, o, null);
                j.SummaryIsWarning = r.Problems.Count > 0;
                j.Summary = "The Windows on " + root + " was prepared for this PC.\r\n\r\n" + r.Text() +
                            "\r\n\r\nIf it still does not start: set the disk mode in this PC's firmware (BIOS) setup to AHCI, or add the " +
                            "Intel RST/VMD driver for this model as a driver folder and run this again.";
            });
        }

        // Restore page "Choose drivers..." link: which drivers the driver swap adds after the restore.
        private void ChooseRestoreDrivers()
        {
            using (HardwareSwapForm f = new HardwareSwapForm(HardwareSwap.ForRestore, false, RestorePath()))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                bool on = HardwareSwap.ForRestore.Enabled;
                SwapOptions o = f.Options;
                HardwareSwap.ForRestore.ModelPack = o.ModelPack;
                HardwareSwap.ForRestore.ThisPc = o.ThisPc;
                HardwareSwap.ForRestore.StorageFix = o.StorageFix;
                HardwareSwap.ForRestore.Folders = o.Folders;
                HardwareSwap.ForRestore.Enabled = on;
                chkRsSwap.Checked = true;
            }
        }

        // After a whole-drive restore: the lettered partition on that disk that holds Windows, or null.
        private static string RestoredWindowsRoot(DiskInfo dst)
        {
            for (int i = 0; i < 8; i++)
            {
                DiskInfo now = null;
                try { now = Inventory.Find(dst.Number); } catch (Exception) { }
                if (now != null && !now.IsOffline)
                    foreach (PartInfo p in now.Parts)
                        if (p.Letter != '\0' && File.Exists(p.Letter + ":\\Windows\\System32\\config\\SYSTEM")) return p.Letter + ":\\";
                Thread.Sleep(1500);
            }
            return null;
        }

        private static char FirstFreeLetter(char[] exclude)
        {
            HashSet<char> used = new HashSet<char>();
            try { foreach (string d in Environment.GetLogicalDrives()) if (!string.IsNullOrEmpty(d)) used.Add(char.ToUpperInvariant(d[0])); }
            catch (Exception) { }
            if (exclude != null) foreach (char e in exclude) used.Add(char.ToUpperInvariant(e));
            for (char c = 'D'; c <= 'Z'; c++) if (!used.Contains(c)) return c;
            return '\0';
        }

        // Apply a captured .wim to a brand-new dynamic VHDX and make it UEFI-bootable (ready for a Gen-2 Hyper-V VM).
        private void RestoreWimToVhdx()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string wim;
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Choose the Windows image (.wim) to put on a VHDX";
                dlg.Filter = "Windows image (*.wim)|*.wim|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                wim = dlg.FileName;
            }
            string vhdx;
            using (SaveFileDialog dlg = Dlg.Save())
            {
                dlg.Title = "Save the bootable VHDX as";
                dlg.Filter = "Virtual disk (*.vhdx)|*.vhdx";
                dlg.FileName = Path.GetFileNameWithoutExtension(wim) + ".vhdx";
                try { dlg.InitialDirectory = Path.GetDirectoryName(wim); } catch (Exception) { }
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                vhdx = dlg.FileName;
            }
            if (File.Exists(vhdx) && MessageBox.Show(this, Path.GetFileName(vhdx) + " already exists and will be replaced.",
                    "DriveCloner", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            long sizeMbDefault = 131072;   // 128 GB max; dynamic, so it only uses the image's real size on disk.

            // Which image inside the .wim? Ask only when it holds more than one.
            List<WimEdition> editions;
            Cursor = Cursors.WaitCursor;
            try { editions = Wim.Editions(wim); }
            catch (Exception ex) { Info("Could not read that image file:\r\n\r\n" + ex.Message); return; }
            finally { Cursor = Cursors.Default; }
            if (editions.Count == 0) { Info("No Windows image was found inside " + Path.GetFileName(wim) + "."); return; }
            WimEdition edition = editions[0];
            if (editions.Count > 1)
            {
                edition = PickWimEdition(editions, Path.GetFileName(wim));
                if (edition == null) return;
            }
            int index = edition.Index;

            // The image must fit inside the virtual disk, and the (growing) .vhdx must fit on the drive that holds it.
            const long mb = 1024L * 1024;
            if (edition.Size > 0)
            {
                long needMb = edition.Size / mb + edition.Size / mb / 8 + 2048;   // image + 12% + room for the boot partitions
                if (needMb > sizeMbDefault) sizeMbDefault = needMb;                // a bigger image gets a bigger (still dynamic) disk
                try
                {
                    DriveInfo od = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(vhdx)));
                    long free = od.AvailableFreeSpace;
                    try { if (File.Exists(vhdx)) free += new FileInfo(vhdx).Length; } catch (Exception) { }   // it is replaced
                    if (free < edition.Size + 1024 * mb)
                    {
                        Info("That image needs about " + Util.Size(edition.Size) + " once unpacked, but drive " + od.Name +
                             " has only " + Util.Size(free) + " free. Choose another place for the .vhdx.");
                        return;
                    }
                }
                catch (Exception) { }   // a network path etc.: cannot check, the apply reports a full disk itself
            }
            long sizeMb = sizeMbDefault;

            StartOp(delegate(Job j)
            {
                j.ShowBytes = false;
                if (File.Exists(vhdx))
                {
                    try { File.Delete(vhdx); }
                    catch (Exception ex)
                    {
                        throw new IOException("The existing " + Path.GetFileName(vhdx) + " could not be replaced (" + ex.Message.Split('\r')[0] +
                                              "). If it is attached or used by a VM, detach it / shut the VM down first.");
                    }
                }
                char efi = FirstFreeLetter(null);
                char win = FirstFreeLetter(new char[] { efi });
                if (efi == '\0' || win == '\0') throw new IOException("No free drive letters are available to build the VHDX.");

                j.Begin("Creating and partitioning the VHDX", 0);
                j.Log("Creating " + vhdx + " (dynamic, up to " + (sizeMb / 1024) + " GB) and laying out UEFI/GPT...");
                bool ok = false;
                try
                {
                    DiskPart.CreateBootableGptVhdx(vhdx, sizeMb, efi, win);
                    j.Begin("Applying the Windows image to the VHDX", 0);
                    j.Log("Applying image " + index + (edition.Name.Length > 0 ? " (" + edition.Name + ")" : "") + " from " + wim + "...");
                    Wim.Apply(j, wim, index, win + ":\\");
                    j.Begin("Making the VHDX bootable", 0);
                    Wim.MakeBootable(j, win + ":\\", efi, "UEFI");
                    ok = true;
                    j.Summary = "Created a bootable VHDX:\r\n" + vhdx + "\r\n\r\n" +
                        "In Hyper-V Manager: New -> Virtual Machine -> Generation 2 -> \"Use an existing virtual hard disk\" -> pick this .vhdx, " +
                        "then Start it. If the image was generalized, the first boot runs Windows setup. " +
                        "(If it won't start, turn off Secure Boot for that VM in its Settings -> Security.)";
                }
                finally
                {
                    try { DiskPart.Detach(vhdx); }
                    catch (Exception ex) { j.Log("Could not detach the VHDX: " + ex.Message.Split('\r')[0]); }
                    if (!ok)
                    {
                        // a half-built disk is useless - do not leave it behind
                        try { if (File.Exists(vhdx)) { File.Delete(vhdx); j.Log("Removed the incomplete " + Path.GetFileName(vhdx) + "."); } }
                        catch (Exception ex) { j.Log("The incomplete " + vhdx + " could not be removed: " + ex.Message.Split('\r')[0]); }
                    }
                }
            });
        }

        // Lets the user choose one image (edition) of a multi-image .wim. Returns null when cancelled.
        private WimEdition PickWimEdition(List<WimEdition> editions, string fileName)
        {
            using (Form f = new Form())
            {
                f.Text = "Choose the Windows edition";
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MaximizeBox = false; f.MinimizeBox = false; f.ShowInTaskbar = false;
                f.StartPosition = FormStartPosition.CenterParent;
                f.ClientSize = new Size(560, 300);
                Label l = new Label();
                l.Text = fileName + " holds " + editions.Count + " images. Pick the one to put on the VHDX:";
                l.SetBounds(12, 10, 536, 20);
                ListBox lb = new ListBox();
                lb.SetBounds(12, 34, 536, 212);
                lb.HorizontalScrollbar = true;
                foreach (WimEdition e in editions) lb.Items.Add(e);
                lb.SelectedIndex = 0;
                Button ok = new FluentButton(); ok.Text = "OK"; ok.DialogResult = DialogResult.OK; ok.SetBounds(372, 258, 84, 30);
                Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(464, 258, 84, 30);
                lb.DoubleClick += delegate { if (lb.SelectedItem != null) f.DialogResult = DialogResult.OK; };
                f.AcceptButton = ok; f.CancelButton = cancel;
                f.Controls.AddRange(new Control[] { l, lb, ok, cancel });
                Ui.Fit(f);
                if (f.ShowDialog(this) != DialogResult.OK) return null;
                return lb.SelectedItem as WimEdition;
            }
        }

        // Convert a .vhd/.vhdx/.img to a compact dynamic .vhdx via Hyper-V's Convert-VHD.
        private void ConvertToDynamic()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string src;
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Choose the image to convert";
                dlg.Filter = "Disk images (*.vhd;*.vhdx;*.img)|*.vhd;*.vhdx;*.img|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                src = dlg.FileName;
            }
            string dst;
            using (SaveFileDialog dlg = Dlg.Save())
            {
                dlg.Title = "Save the dynamic VHDX as";
                dlg.Filter = "Dynamic VHDX (*.vhdx)|*.vhdx";
                dlg.FileName = Path.GetFileNameWithoutExtension(src) + "-dyn.vhdx";
                try { dlg.InitialDirectory = Path.GetDirectoryName(src); } catch (Exception) { }
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                dst = dlg.FileName;
            }
            StartOp(delegate(Job j)
            {
                j.Begin("Converting to dynamic VHDX", 0);
                j.Log("Convert-VHD " + src + " -> " + dst + " (this reads the whole image once)...");
                Ps.Must("Convert-VHD -Path " + Ps.Q(src) + " -DestinationPath " + Ps.Q(dst) + " -VHDType Dynamic",
                        null, 4 * 60 * 60 * 1000,
                        "Could not convert the image. This uses Hyper-V's Convert-VHD - if it is missing, enable the " +
                        "\"Hyper-V Module for Windows PowerShell\" feature, or run it from a PC that has it.");
                j.Summary = "Converted to a compact dynamic disk:\r\n" + dst + "\r\n\r\nYou can Attach Image... this .vhdx directly.";
            });
        }

        // Create or verify a .sha256 sidecar for a backup file.
        private void HashBackup(bool create)
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string file;
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = create ? "Choose the backup to checksum" : "Choose the backup to verify";
                dlg.Filter = "Backups (*.vhd;*.vhdx;*.img;*.wim)|*.vhd;*.vhdx;*.img;*.wim|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                file = dlg.FileName;
            }
            string side = file + ".sha256";
            if (!create && !File.Exists(side)) { Info("No checksum file (" + Path.GetFileName(side) + ") was found next to it. Use \"Create checksum\" first (ideally right after the backup)."); return; }
            StartOp(delegate(Job j)
            {
                j.Cancelable = true;
                j.Begin(create ? "Creating checksum" : "Verifying backup", 0);
                string hash = Sha256File(j, file);
                if (create)
                {
                    File.WriteAllText(side, hash + " *" + Path.GetFileName(file) + "\r\n");
                    j.Summary = "Checksum written to " + Path.GetFileName(side) + ".";
                }
                else
                {
                    string want = (File.ReadAllText(side).Trim().Split(' ')[0] ?? "").Trim();
                    bool ok = string.Equals(want, hash, StringComparison.OrdinalIgnoreCase);
                    j.Summary = ok ? "VERIFIED - the backup matches its checksum; it is intact."
                                   : "MISMATCH - the backup does NOT match its checksum. It is corrupted or was changed.\r\nExpected " + want + "\r\nGot      " + hash;
                    j.SummaryIsWarning = !ok;
                }
            });
        }

        private static string Sha256File(Job j, string path)
        {
            using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                byte[] buf = new byte[4 * 1024 * 1024];
                long total = fs.Length, done = 0; int n;
                DateTime last = DateTime.UtcNow;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    if (j.CancelRequested) throw new OperationCanceledException();
                    sha.TransformBlock(buf, 0, n, null, 0);
                    done += n;
                    if ((DateTime.UtcNow - last).TotalSeconds >= 5)
                    { j.Log("  hashed " + (done >> 20) + " / " + (total >> 20) + " MB..."); last = DateTime.UtcNow; }
                }
                sha.TransformFinalBlock(buf, 0, 0);
                StringBuilder sb = new StringBuilder();
                foreach (byte b in sha.Hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        private TabPage BuildRecoveryTab()
        {
            TabPage page = new TabPage("Recovery & Accounts");
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;

            Label l1 = new Label();
            l1.Text = "Target Windows partition (offline/mounted drive or running OS):";
            l1.SetBounds(12, 10, 480, 18);

            cbRecTargetDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            cbRecTargetDrive.SetBounds(12, 30, 210, 24);
            cbRecTargetDrive.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cbRecTargetDrive.SelectedIndexChanged += delegate { UpdateRecoveryDriveStatus(); };

            btnRecRefreshDrives.Text = "Refresh";
            btnRecRefreshDrives.SetBounds(228, 28, 62, 27);
            btnRecRefreshDrives.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecRefreshDrives.Click += delegate { RefreshRecoveryDrives(); };

            btnRecAttachImage.Text = "Disk Image...";
            btnRecAttachImage.SetBounds(296, 28, 108, 27);
            btnRecAttachImage.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecAttachImage.Click += delegate { AttachImageTarget(); };

            btnRecAttachVm.Text = "Hyper-V VM...";
            btnRecAttachVm.SetBounds(410, 28, 96, 27);
            btnRecAttachVm.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecAttachVm.Click += delegate { AttachVmTarget(); };

            btnRecDetachImage.Text = "Detach";
            btnRecDetachImage.SetBounds(512, 28, 58, 27);
            btnRecDetachImage.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecDetachImage.Click += delegate { DetachImageTarget(); };

            btnRecReclaimZeros.Text = "Reclaim Zeros...";
            btnRecReclaimZeros.SetBounds(576, 28, 128, 27);
            btnRecReclaimZeros.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecReclaimZeros.Click += delegate { ReclaimZerosInImage(); };

            lblRecUtilmanStatus.Text = "Select a Windows partition to inspect Utilman recovery status or audit offline SAM accounts.";
            lblRecUtilmanStatus.ForeColor = Theme.Sub;
            lblRecUtilmanStatus.SetBounds(12, 60, 722, 18);
            lblRecUtilmanStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            btnRecEnableUtilman.Text = "Enable Utilman CMD";
            btnRecEnableUtilman.SetBounds(12, 84, 150, 30);
            btnRecEnableUtilman.Click += delegate { StartEnableUtilman(); };

            btnRecRestoreUtilman.Text = "Restore Utilman";
            btnRecRestoreUtilman.SetBounds(166, 84, 128, 30);
            btnRecRestoreUtilman.Click += delegate { StartRestoreUtilman(); };

            btnRecAuditSam.Text = "Audit Offline SAM";
            btnRecAuditSam.SetBounds(298, 84, 132, 30);
            btnRecAuditSam.Click += delegate { StartAuditOfflineSam(); };

            btnRecExtractHashes.Text = "Extract Hashes (drive)";
            btnRecExtractHashes.SetBounds(434, 84, 156, 30);
            btnRecExtractHashes.Click += delegate { StartExtractOfflineHashes(); };

            btnRecExtractImage.Text = "Extract from Image...";
            btnRecExtractImage.SetBounds(594, 84, 140, 30);
            btnRecExtractImage.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecExtractImage.Click += delegate { StartExtractHashesFromImage(); };

            Label sep = new Label();
            sep.BorderStyle = BorderStyle.Fixed3D;
            sep.SetBounds(12, 126, 722, 2);
            sep.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label l2 = new Label();
            l2.Text = "Local Windows Account Management (Current System):";
            l2.Font = new Font(Font, FontStyle.Bold);
            l2.SetBounds(12, 138, 500, 18);

            Label lUser = new Label();
            lUser.Text = "Local User:";
            lUser.SetBounds(12, 166, 75, 18);

            cbRecLocalUsers.DropDownStyle = ComboBoxStyle.DropDownList;
            cbRecLocalUsers.SetBounds(90, 163, 300, 24);
            // The closed box stays 300px for layout; widen the opened list so full entries are readable.
            cbRecLocalUsers.DropDownWidth = 560;

            Button btnRecLoadLocal = new FluentButton();
            btnRecLoadLocal.Text = "Audit & Log Users";
            btnRecLoadLocal.SetBounds(398, 161, 145, 27);
            btnRecLoadLocal.Click += delegate { AuditAndPopulateLocalUsers(); };

            btnRecEnableLive.Text = "Enable";
            btnRecEnableLive.SetBounds(548, 161, 88, 27);
            btnRecEnableLive.Click += delegate { SetLiveAccountState(true); };

            btnRecDisableLive.Text = "Disable";
            btnRecDisableLive.SetBounds(642, 161, 88, 27);
            btnRecDisableLive.Click += delegate { SetLiveAccountState(false); };

            Label lPass = new Label();
            lPass.Text = "New Password:";
            lPass.SetBounds(12, 202, 92, 18);

            txtRecNewPass.SetBounds(108, 199, 282, 23);
            txtRecNewPass.UseSystemPasswordChar = true;

            btnRecResetPass.Text = "Set Local Password";
            btnRecResetPass.SetBounds(398, 197, 165, 28);
            btnRecResetPass.Click += delegate { StartResetLocalPassword(); };

            btnRecOfflineReset.Text = "Reset Offline Password...";
            btnRecOfflineReset.SetBounds(573, 196, 161, 30);
            btnRecOfflineReset.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecOfflineReset.Click += delegate { StartOfflineReset(); };

            btnRecMakeAdmin.Text = "Make Admin (this PC)";
            btnRecMakeAdmin.SetBounds(398, 227, 165, 27);
            btnRecMakeAdmin.Click += delegate { SetLiveAdmin(true); };

            btnRecRemoveAdmin.Text = "Remove Admin (this PC)";
            btnRecRemoveAdmin.SetBounds(573, 227, 161, 27);
            btnRecRemoveAdmin.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecRemoveAdmin.Click += delegate { SetLiveAdmin(false); };

            btnRecShowOnLogin.Text = "Show on Login Screen";
            btnRecShowOnLogin.SetBounds(398, 258, 165, 27);
            btnRecShowOnLogin.Click += delegate { MakeAccountVisibleOnLogin(); };

            btnRecHideFromLogin.Text = "Hide from Login Screen";
            btnRecHideFromLogin.SetBounds(573, 258, 161, 27);
            btnRecHideFromLogin.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecHideFromLogin.Click += delegate { HideAccountFromLogin(); };

            btnRecDeleteUser.Text = "Delete Local User";
            btnRecDeleteUser.SetBounds(12, 258, 160, 27);

            btnRecNewSid.Text = "New Machine SID...";
            btnRecNewSid.SetBounds(180, 258, 210, 27);
            btnRecNewSid.Click += delegate { StartChangeSid(); };
            btnRecDeleteUser.Click += delegate { StartDeleteLocalUser(); };

            Label lNewUser = new Label();
            lNewUser.Text = "Name:";
            lNewUser.SetBounds(12, 231, 44, 18);

            txtRecNewUser.SetBounds(58, 228, 108, 23);

            chkRecNewUserAdmin.Text = "Admin";
            chkRecNewUserAdmin.SetBounds(170, 230, 58, 20);

            btnRecCreateUser.Text = "Create";
            btnRecCreateUser.SetBounds(230, 227, 74, 27);
            btnRecCreateUser.Click += delegate { StartCreateLocalUser(); };

            btnRecRenameUser.Text = "Rename";
            btnRecRenameUser.SetBounds(308, 227, 82, 27);
            btnRecRenameUser.Click += delegate { StartRenameLocalUser(); };

            page.Controls.AddRange(new Control[] {
                l1, cbRecTargetDrive, btnRecRefreshDrives, btnRecAttachImage, btnRecAttachVm, btnRecDetachImage, btnRecReclaimZeros, lblRecUtilmanStatus,
                btnRecEnableUtilman, btnRecRestoreUtilman, btnRecAuditSam, btnRecExtractHashes, btnRecExtractImage,
                sep, l2, lUser, cbRecLocalUsers, btnRecLoadLocal, btnRecEnableLive, btnRecDisableLive,
                btnRecMakeAdmin, btnRecRemoveAdmin, btnRecShowOnLogin, btnRecHideFromLogin, btnRecDeleteUser, btnRecNewSid,
                lPass, txtRecNewPass, btnRecResetPass, btnRecOfflineReset,
                lNewUser, txtRecNewUser, chkRecNewUserAdmin, btnRecCreateUser, btnRecRenameUser
            });

            // Let every button on this tab size itself to its text, so the caption is never clipped
            // at higher DPI / display-scaling settings. Height is pinned so the layout still looks right.
            foreach (Control c in page.Controls)
            {
                Button b = c as Button;
                if (b == null) continue;
                b.AutoSize = true;
                b.AutoSizeMode = AutoSizeMode.GrowAndShrink;
                b.AutoEllipsis = false;
                b.MinimumSize = new Size(0, 27);
                b.Padding = new Padding(8, 0, 8, 0);
            }

            // The top drive/image row is laid out by hand. Measure each caption in the real font and pack the buttons
            // from the right edge, so none of them clip at higher DPI / display scaling, then let the drive dropdown
            // fill whatever width is left. (Fixed pixel widths clipped "Refresh"->"Refre" etc. at 125% scaling.)
            int rowRight = 734, rowGap = 6, rowY = 28, rowH = 27, rowX = rowRight;
            foreach (Button b in new Button[] { btnRecReclaimZeros, btnRecDetachImage, btnRecAttachVm, btnRecAttachImage, btnRecRefreshDrives })
            {
                b.AutoSize = false;
                b.MinimumSize = new Size(0, 0);
                b.Padding = new Padding(0);                 // the general styling loop above adds 16px padding that would eat into the width and clip the caption
                int w = TextRenderer.MeasureText(b.Text, b.Font).Width + 28;
                rowX -= w;
                b.SetBounds(rowX, rowY, w, rowH);
                b.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                rowX -= rowGap;
            }
            cbRecTargetDrive.SetBounds(12, 30, Math.Max(120, rowX - 12), 24);

            RefreshRecoveryDrives();
            return page;
        }

        private void RefreshRecoveryDrives()
        {
            cbRecTargetDrive.Items.Clear();
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady) continue;
                    string winDir = Path.Combine(di.Name, "Windows", "System32");
                    if (Directory.Exists(winDir))
                    {
                        string label = string.IsNullOrEmpty(di.VolumeLabel) ? "Windows Volume" : di.VolumeLabel;
                        cbRecTargetDrive.Items.Add(di.Name + "  (" + label + " - " + Util.Size(di.TotalSize) + ")");
                    }
                }
                catch (Exception) { }
            }
            if (cbRecTargetDrive.Items.Count > 0)
                cbRecTargetDrive.SelectedIndex = 0;
            UpdateRecoveryDriveStatus();
        }

        // Select the first target that is NOT the running-OS drive (i.e. a freshly attached offline Windows).
        private void SelectFirstOfflineWindows()
        {
            for (int i = 0; i < cbRecTargetDrive.Items.Count; i++)
            {
                string item = cbRecTargetDrive.Items[i] as string;
                if (item != null && item.Length >= 3 &&
                    !string.Equals(item.Substring(0, 3), Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
                {
                    cbRecTargetDrive.SelectedIndex = i;
                    return;
                }
            }
        }

        // Attach a .vhd/.vhdx read-write from inside the app so it appears in the target dropdown.
        private void AttachImageTarget()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            if (recAttachedVhd != null) { Info("DriveCloner already has an image attached:\r\n" + recAttachedVhd + "\r\n\r\nDetach it before attaching another."); return; }
            string path;
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Attach a virtual disk (.vhd / .vhdx) as a drive";
                dlg.Filter = "Virtual disks (*.vhd;*.vhdx;*.avhdx)|*.vhd;*.vhdx;*.avhdx|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                path = dlg.FileName;
            }
            if (!File.Exists(path)) { Info("That file was not found."); return; }

            // diskpart refuses virtual disks that are encrypted, NTFS-compressed, or sparse. Detect those up
            // front and, for the common sparse case, offer to clear the sparse FLAG (instant, no expansion).
            FileAttributes at;
            try { at = File.GetAttributes(path); } catch (Exception) { at = 0; }
            if ((at & FileAttributes.Encrypted) != 0)
            {
                Info("This .vhd is EFS-encrypted, which diskpart cannot attach. Decrypt it first (right-click the file - " +
                     "Properties - Advanced - uncheck 'Encrypt contents'), then try again.");
                return;
            }
            if ((at & FileAttributes.Compressed) != 0)
            {
                Info("This .vhd is NTFS-compressed, which diskpart cannot attach. Uncompress it (right-click - Properties - " +
                     "Advanced - uncheck 'Compress contents', or move it to a non-compressed folder) and try again. Note it will " +
                     "expand to its full size on disk once uncompressed.");
                return;
            }
            if ((at & FileAttributes.SparseFile) != 0)
            {
                // Do NOT clear the sparse flag: on a large virtual disk that forces NTFS to allocate the file's
                // full logical size, which can fill the drive. The safe fix is to convert it to a dynamic disk.
                Info("This .vhd is a SPARSE file, which diskpart cannot attach.\r\n\r\n" +
                     "Do NOT just clear the sparse flag - on a large disk that tries to allocate its full size and can " +
                     "fill your drive. Instead, convert it to a compact DYNAMIC disk on a drive that has room, then attach that:\r\n\r\n" +
                     "    Convert-VHD -Path \"" + path + "\" -DestinationPath \"<D>:\\copy.vhdx\" -VHDType Dynamic\r\n\r\n" +
                     "(run in an elevated PowerShell; the new .vhdx is only as big as the real data). Then use Attach Image... on the .vhdx.");
                return;
            }

            StartOp(delegate(Job j)
            {
                j.Begin("Attaching " + Path.GetFileName(path), 0);
                DiskPart.Attach(path);   // read-write, in place (no copy, no extra disk space)
                recAttachedVhd = path;
                j.Summary = "Attached " + Path.GetFileName(path) + " read-write. Its Windows partition is selected as the target - " +
                            "click 'Audit & Log Users'. Press 'Detach' when finished so your edits flush and the file unlocks.";
            }, delegate { RefreshRecoveryDrives(); SelectFirstOfflineWindows(); });
        }

        // Pick a Hyper-V VM and attach its current boot disk read-write, so its offline Windows appears in the
        // target dropdown for the account / Utilman / hash tools - no need to hunt for the .vhdx file by hand.
        private void AttachVmTarget()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            if (recAttachedVhd != null) { Info("DriveCloner already has an image attached:\r\n" + recAttachedVhd + "\r\n\r\nDetach it before attaching another."); return; }

            List<VmInfo> vms;
            try
            {
                Cursor = Cursors.WaitCursor;
                try { vms = HyperV.List(); } finally { Cursor = Cursors.Default; }
            }
            catch (Exception ex)
            {
                Info("Could not list the Hyper-V virtual machines. Is Hyper-V turned on?\r\n\r\n" + ex.Message +
                     "\r\n\r\nFor another VM program, use \"Disk Image...\" and pick the VM's .vhdx file directly.");
                return;
            }
            if (vms.Count == 0)
            {
                Info("No Hyper-V virtual machines were found.\r\n\r\n" +
                     "If this PC does have VMs, Hyper-V refused to list them - usually because DriveCloner is not running as " +
                     "administrator, or your account is not in the \"Hyper-V Administrators\" group. Right-click DriveCloner and " +
                     "\"Run as administrator\", or add your account to that group.\r\n\r\n" +
                     "For a VM from another program (VirtualBox/VMware), use \"Disk Image...\" and pick its .vhdx/.vhd file directly.");
                return;
            }

            VmInfo vm = PickVm(vms);
            if (vm == null) return;

            // The VM must be OFF. Attaching a running (or saved/paused) VM's disk read-write would corrupt it:
            // two writers on one disk, and a saved/paused VM resumes expecting its disk unchanged.
            string state;
            try { state = HyperV.State(vm.Name); }
            catch (Exception ex) { Info(ex.Message); return; }
            if (!VmStateIsOff(state))
            {
                Info("\"" + vm.Name + "\" is " + state.Trim() + ". Shut the VM down (not saved/paused - fully Off) before attaching its disk, " +
                     "or editing it would corrupt the VM.");
                return;
            }

            // Ask Hyper-V for the CURRENT boot disk: after a checkpoint the VM runs on a new .avhdx, so the cached
            // list entry can be stale. BootDiskPath returns the live top disk, which is the one safe to write to.
            string path;
            try { path = HyperV.BootDiskPath(vm.Name); }
            catch (Exception ex) { Info(ex.Message); return; }
            if (string.IsNullOrEmpty(path))
            { Info("\"" + vm.Name + "\" has no virtual hard disk attached (it may use a pass-through physical disk). Nothing to attach."); return; }
            if (!File.Exists(path))
            { Info("The VM's disk file was not found:\r\n" + path); return; }

            FileAttributes at;
            try { at = File.GetAttributes(path); } catch (Exception) { at = 0; }
            if ((at & (FileAttributes.Encrypted | FileAttributes.Compressed | FileAttributes.SparseFile)) != 0)
            {
                Info("The VM's disk\r\n    " + path + "\r\nis encrypted, NTFS-compressed or sparse, which diskpart cannot attach. " +
                     "Use \"Disk Image...\" on that file for the detailed fix, or convert it to a plain dynamic .vhdx first.");
                return;
            }

            string name = vm.Name, disk = path;
            StartOp(delegate(Job j)
            {
                j.Begin("Attaching the disk of VM " + name, 0);
                DiskPart.Attach(disk);   // read-write, in place (no copy, no extra disk space)
                recAttachedVhd = disk;
                j.Summary = "Attached the disk of \"" + name + "\" (" + Path.GetFileName(disk) + ") read-write. Its Windows partition is " +
                            "selected as the target - click 'Audit & Log Users', reset a password, etc. Press 'Detach' when finished " +
                            "so your edits flush and the VM can start again.";
            }, delegate { RefreshRecoveryDrives(); SelectFirstOfflineWindows(); });
        }

        // Small modal list of Hyper-V VMs. Returns the chosen VM, or null when cancelled.
        private VmInfo PickVm(List<VmInfo> vms)
        {
            using (Form f = new Form())
            {
                f.Text = "Attach a Hyper-V virtual machine";
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MaximizeBox = false; f.MinimizeBox = false; f.ShowInTaskbar = false;
                f.StartPosition = FormStartPosition.CenterParent;
                f.ClientSize = new Size(560, 300);
                Label l = new Label();
                l.Text = "Pick a VM. Its disk is attached read-write, so the VM must be shut down (Off):";
                l.SetBounds(12, 10, 536, 20);
                ListBox lb = new ListBox();
                lb.SetBounds(12, 34, 536, 212);
                lb.HorizontalScrollbar = true;
                foreach (VmInfo v in vms) lb.Items.Add(v);
                lb.SelectedIndex = 0;
                Button ok = new FluentButton(); ok.Text = "Attach"; ok.DialogResult = DialogResult.OK; ok.SetBounds(372, 258, 84, 30);
                Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(464, 258, 84, 30);
                lb.DoubleClick += delegate { if (lb.SelectedItem != null) f.DialogResult = DialogResult.OK; };
                f.AcceptButton = ok; f.CancelButton = cancel;
                f.Controls.AddRange(new Control[] { l, lb, ok, cancel });
                Ui.Fit(f);
                if (f.ShowDialog(this) != DialogResult.OK) return null;
                return lb.SelectedItem as VmInfo;
            }
        }

        // Reclaim "fake" zero space from a sparse disk image: deallocate clusters that are all zeros.
        private void ReclaimZerosInImage()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string path;
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Reclaim zero space from a disk image (sparse .vhd/.vhdx/.img)";
                dlg.Filter = "Disk images (*.vhd;*.vhdx;*.img;*.raw;*.dd)|*.vhd;*.vhdx;*.img;*.raw;*.dd|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                path = dlg.FileName;
            }
            if (!File.Exists(path)) { Info("That file was not found."); return; }
            if (recAttachedVhd != null && string.Equals(recAttachedVhd, path, StringComparison.OrdinalIgnoreCase))
            { Info("Detach this image before reclaiming its space."); return; }
            if (MessageBox.Show(this,
                "Reclaim unused (all-zero) space inside:\r\n" + path + "\r\n\r\n" +
                "This deallocates only clusters that contain nothing but zeros - real data is read and left untouched. " +
                "It can take a while on a large image (it reads the allocated data once). Proceed?",
                "DriveCloner - Reclaim Zeros", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            StartOp(delegate(Job j)
            {
                j.Begin("Reclaiming zero space", 0);
                j.Cancelable = true;
                long freed = ZeroSpaceReclaimer.Reclaim(j, path, false);
                j.Summary = "Reclaimed " + Util.Size(freed) + " of zero space from " + Path.GetFileName(path) + ".";
            });
        }

        // Finds the virtual-disk FILE that backs a drive letter (e.g. an attached .vhdx/.avhdx), or null if that
        // letter is on a physical disk. Lets Detach release a disk even when the app did not attach it this session.
        private static string VirtualDiskFileBehind(char letter)
        {
            try
            {
                foreach (DiskInfo d in Inventory.List())
                {
                    bool hasLetter = false;
                    foreach (PartInfo p in d.Parts) if (p.Letter == letter) { hasLetter = true; break; }
                    if (!hasLetter) continue;
                    if (d.Bus != null && d.Bus.StartsWith("Virtual", StringComparison.Ordinal) &&
                        !string.IsNullOrEmpty(d.Location) && d.Location.IndexOf(':') == 1 && File.Exists(d.Location))
                        return d.Location;
                    return null;   // the letter is on a physical disk
                }
            }
            catch (Exception) { }
            return null;
        }

        // Detach a virtual disk. Normally releases the one DriveCloner attached this session; if it attached none
        // (e.g. the app was restarted, or the disk was attached elsewhere), it offers to detach the virtual disk
        // backing the currently selected target - so a VM disk never stays locked and blocking the VM from booting.
        private void DetachImageTarget()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string path = recAttachedVhd;
            if (path == null)
            {
                string root = SelectedRecoveryRoot();
                char letter = (root != null && root.Length >= 1) ? char.ToUpperInvariant(root[0]) : '\0';
                string backing = letter == '\0' ? null : VirtualDiskFileBehind(letter);
                if (backing == null)
                {
                    Info("DriveCloner has not attached an image this session, and the selected target (" +
                         (root ?? "none") + ") is not a virtual disk DriveCloner can detach.\r\n\r\n" +
                         "If a disk is stuck attached, detach it in Disk Management (right-click the disk - Detach VHD).");
                    return;
                }
                if (string.Equals(Path.GetPathRoot(Environment.SystemDirectory), root, StringComparison.OrdinalIgnoreCase))
                { Info("That is the running Windows drive - it will not be detached."); return; }
                if (MessageBox.Show(this,
                    "DriveCloner didn't attach anything this session, but " + letter + ":\\ is backed by a virtual disk:\r\n    " +
                    backing + "\r\n\r\nDetach it now? (Do this before starting the VM that owns it.)",
                    "DriveCloner - Detach Virtual Disk", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return;
                path = backing;
            }
            string target = path;
            StartOp(delegate(Job j)
            {
                j.Begin("Detaching " + Path.GetFileName(target), 0);
                DiskPart.Detach(target);
                if (string.Equals(recAttachedVhd, target, StringComparison.OrdinalIgnoreCase)) recAttachedVhd = null;
                j.Summary = "Detached " + Path.GetFileName(target) + ". Changes are flushed to the disk file; the VM that owns it can start again.";
            }, delegate { RefreshRecoveryDrives(); });
        }

        // Gives the selected Windows (offline, or this PC) a new machine SID through Sysprep /generalize - see NewSid.cs.
        private void StartNewSid() { StartNewSid(false); }

        // forImaging: Sysprep then shut down, so the rescue USB can capture the generalized Windows into a .wim.
        private void StartNewSid(bool forImaging)
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string root = SelectedRecoveryRoot();
            if (root == null)
            {
                foreach (TabPage p in tabs.TabPages) if (p.Text == "Recovery & Accounts") { tabs.SelectedTab = p; break; }
                Info("Select the Windows partition first (the drop-down at the top of \"Recovery & Accounts\"), then try again.");
                return;
            }
            bool here = NewSid.IsRunningWindows(root);
            string problem;
            Cursor = Cursors.WaitCursor;
            try { problem = NewSid.Problem(null, root); } finally { Cursor = Cursors.Default; }
            if (problem != null) { Info(problem); return; }
            NewSidOptions opts;
            using (NewSidForm f = new NewSidForm(root, here, forImaging))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                opts = f.Options;
            }
            StartOp(delegate(Job j)
            {
                if (here)
                {
                    NewSid.RunNow(j, opts);
                    j.Summary = forImaging ? "Sysprep is generalizing this PC; it shuts down when done. Then boot the DriveCloner USB to capture it."
                                           : "Sysprep is giving this PC a new SID; it restarts into a short Windows setup.";
                }
                else
                {
                    NewSid.Schedule(j, root, opts);
                    if (forImaging)
                        j.Summary = "The Windows on " + root + " is generalized on its next start, then the PC shuts down by itself.\r\n\r\n" +
                                    "1. Remove the USB (or pick the internal disk) and start the PC once.\r\n" +
                                    "2. When it has shut down, boot this USB again: DriveCloner offers to capture it into a .wim.\r\n\r\n" +
                                    "If Sysprep fails, Windows starts normally and leaves DriveCloner-NewSid-FAILED.txt on its drive.";
                    else
                    j.Summary = "The Windows on " + root + " gets a new SID on its next start: it runs Sysprep, restarts, and goes through a short " +
                                "Windows setup before the sign-in screen.\r\n\r\nIf it fails, Windows starts normally and leaves " +
                                "DriveCloner-NewSid-FAILED.txt on its drive (log: Windows\\Temp\\DriveCloner-NewSid.log).";
                }
            });
        }

        private string SelectedRecoveryRoot()
        {
            string item = cbRecTargetDrive.SelectedItem as string;
            if (string.IsNullOrEmpty(item) || item.Length < 3) return null;
            return item.Substring(0, 3);
        }

        private void UpdateRecoveryDriveStatus()
        {
            string root = SelectedRecoveryRoot();
            if (root == null)
            {
                lblRecUtilmanStatus.Text = "No Windows partition found.";
                lblRecUtilmanStatus.ForeColor = Theme.Sub;
                return;
            }
            bool patched = UtilmanRecoveryManager.IsUtilmanPatched(root);
            if (patched)
            {
                lblRecUtilmanStatus.Text = "Status on " + root + ": Utilman recovery is ENABLED (utilman.exe.bak exists).";
                lblRecUtilmanStatus.ForeColor = Theme.Warn;
            }
            else
            {
                lblRecUtilmanStatus.Text = "Status on " + root + ": Standard Utilman.exe is intact.";
                lblRecUtilmanStatus.ForeColor = Theme.Ok;
            }
        }

        private void StartEnableUtilman()
        {
            string root = SelectedRecoveryRoot();
            if (root == null) { Info("Select a target Windows partition first."); return; }
            if (string.Equals(root, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
            {
                if (MessageBox.Show(this, "You selected the currently running Windows drive (" + root + "). Usually Utilman replacement is performed on an offline/target drive. Continue anyway?",
                    "DriveCloner - Utilman Recovery", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }
            StartOp(delegate(Job j)
            {
                j.Begin("Enabling Utilman CMD recovery", 0);
                UtilmanRecoveryManager.EnableUtilmanCmd(j, root);
                j.Summary = "Utilman recovery enabled on " + root + ". Pressing Win+U or clicking Accessibility at the login screen will open an elevated Command Prompt.";
            });
        }

        private void StartRestoreUtilman()
        {
            string root = SelectedRecoveryRoot();
            if (root == null) { Info("Select a target Windows partition first."); return; }
            StartOp(delegate(Job j)
            {
                j.Begin("Restoring original Utilman.exe", 0);
                UtilmanRecoveryManager.RestoreUtilman(j, root);
                j.Summary = "Original utilman.exe restored on " + root + ".";
            });
        }

        private void StartAuditOfflineSam()
        {
            string root = SelectedRecoveryRoot();
            if (root == null) { Info("Select a target Windows partition first."); return; }
            if (string.Equals(root, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
            {
                Info("Cannot mount the active SAM hive of the currently running Windows OS because it is locked by the kernel. Use 'Audit & Log Users' below for the active OS, or select an offline Windows drive.");
                return;
            }
            string samPathAudit = Path.Combine(root, "Windows", "System32", "config", "SAM");
            if (!File.Exists(samPathAudit)) { Info("SAM not found under " + Path.Combine(root, "Windows", "System32", "config") + "."); return; }
            StartOp(delegate(Job j)
            {
                j.Begin("Listing accounts in the offline SAM", 0);
                List<SamAccount> users = HiveHashExtractor.ListUsers(samPathAudit);
                j.Log("=== Local accounts on " + root + " ===");
                foreach (SamAccount u in users) j.Log("  " + u.ToString());
                j.Summary = "Found " + users.Count + " local account(s) on " + root + " (listed above). Use \"Reset Offline Password...\" to change or blank one.";
            });
        }

        private void StartExtractOfflineHashes()
        {
            string root = SelectedRecoveryRoot();
            if (root == null) { Info("Select a target Windows partition first."); return; }
            if (string.Equals(root, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
            {
                Info("Cannot mount the active SAM/SYSTEM hives of the currently running Windows OS because they are locked by the kernel. Select an offline Windows drive.");
                return;
            }
            string samPath = Path.Combine(root, "Windows", "System32", "config", "SAM");
            string sysPath = Path.Combine(root, "Windows", "System32", "config", "SYSTEM");
            if (!File.Exists(samPath) || !File.Exists(sysPath))
            {
                Info("SAM or SYSTEM registry hive not found under " + Path.Combine(root, "Windows", "System32", "config") + ".");
                return;
            }
            string wordlist = AskWordlist();
            StartOp(delegate(Job j)
            {
                j.Begin("Extracting offline NTLM hashes", 0);
                j.Log("Reading SAM and SYSTEM hives from " + root + "...");
                List<string> hashes = HiveHashExtractor.Extract(samPath, sysPath);
                j.Log("=== Offline SAM NTLM Hashes (" + root + ") ===");
                foreach (string line in hashes)
                    j.Log("  " + line);
                string pwdump = SaveHashes(j, hashes);
                int recovered = wordlist != null ? CrackAndLog(j, hashes, wordlist) : -1;
                if (wordlist != null) Hashcat.Suggest(j, pwdump, wordlist);
                j.Summary = "Extracted " + hashes.Count + " account hash(es) from " + root + "." +
                    (recovered >= 0 ? " " + recovered + " weak password(s) recovered - see the log." : " Check the log below (or DriveCloner.log) to copy them.");
            });
        }

        // Point at a disk image / backup; it is mounted, the Windows partition is found, the SAM is read, then it is detached.
        private void StartExtractHashesFromImage()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            if (openedChild != null || openedMount != null) { Info("A backup is open for copying files. Press \"Close opened backup\" first."); return; }
            string path;
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Choose a disk image or backup to read the SAM from";
                dlg.Filter = "Disk images (*.vhd;*.vhdx;*.img;*.raw;*.dd;*.bin)|*.vhd;*.vhdx;*.img;*.raw;*.dd;*.bin|All files (*.*)|*.*";
                string start = RestoreStartFolder();
                if (start != null) dlg.InitialDirectory = start;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                path = dlg.FileName;
            }
            if (!File.Exists(path)) { Info("That file was not found."); return; }
            string wordlist = AskWordlist();
            StartOp(delegate(Job j) { ExtractHashesFromImageWork(j, path, wordlist); });
        }

        // Optional wordlist for recovering weak passwords; Cancel/skip returns null.
        private string AskWordlist()
        {
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Optional: choose a password wordlist to recover WEAK passwords (Cancel to skip)";
                dlg.Filter = "Wordlists (*.txt;*.lst;*.dic)|*.txt;*.lst;*.dic|All files (*.*)|*.*";
                return dlg.ShowDialog(this) == DialogResult.OK ? dlg.FileName : null;
            }
        }

        // Cracks the extracted hashes against a wordlist and logs recovered plaintext; returns how many were recovered.
        private static int CrackAndLog(Job job, List<string> hashes, string wordlist)
        {
            job.Begin("Recovering passwords from the wordlist", 0);
            job.Log("Trying to recover weak passwords from " + wordlist + " ...");
            Dictionary<string, string> found = PasswordCracker.Crack(hashes, wordlist, delegate(string p) { job.Log(p); });
            job.Log("=== Recovered passwords ===");
            int rec = 0;
            foreach (string line in hashes)
            {
                if (line.StartsWith("#")) continue;
                string[] f = line.Split(':');
                if (f.Length < 4) continue;
                string nt = f[3].ToLowerInvariant();
                if (nt == PasswordCracker.BlankNt) job.Log("  " + f[0] + " : (blank / no password)");
                else if (found.ContainsKey(nt)) { job.LogUi("  " + f[0] + " : " + found[nt]); rec++; }
                else job.Log("  " + f[0] + " : (not in wordlist - likely strong)");
            }
            job.Log(rec + " weak password(s) recovered.");
            return rec;
        }

        // Saves extracted pwdump lines to a file for external tools; returns the path (or null).
        private static string SaveHashes(Job job, List<string> hashes)
        {
            try
            {
                string dir = Path.Combine(Ventoy.AppDir, "hashes");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "hashes-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".pwdump");
                List<string> clean = new List<string>();
                foreach (string l in hashes) if (!l.StartsWith("#")) clean.Add(l);
                File.WriteAllLines(path, clean.ToArray());
                job.Log("Saved " + clean.Count + " line(s) to " + path + "  (pwdump format - contains credential hashes; delete when done).");
                return path;
            }
            catch (Exception ex) { job.Log("Could not save the .pwdump file: " + ex.Message); return null; }
        }

        private void StartOfflineReset()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string root = SelectedRecoveryRoot();
            if (root == null) { Info("Select a target Windows partition first."); return; }
            if (string.Equals(root, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
            {
                Info("That is the running Windows drive - offline reset is for a different, offline Windows install. Use \"Set Local Password\" for this PC.");
                return;
            }
            string samPath = Path.Combine(root, "Windows", "System32", "config", "SAM");
            string sysPath = Path.Combine(root, "Windows", "System32", "config", "SYSTEM");
            if (!File.Exists(samPath) || !File.Exists(sysPath))
            {
                Info("SAM or SYSTEM not found under " + Path.Combine(root, "Windows", "System32", "config") + ".");
                return;
            }
            List<SamAccount> users;
            try { users = HiveHashExtractor.ListUsers(samPath); }
            catch (Exception ex) { Info("Could not read the accounts from that SAM: " + ex.Message); return; }
            if (users.Count == 0) { Info("No local accounts were found in that SAM."); return; }

            uint rid;
            string pw;
            ResetPasswordForm.AccountAction action;
            using (ResetPasswordForm dlg = new ResetPasswordForm(users, root))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                action = dlg.Action;
                rid = dlg.Rid;
                pw = dlg.NewPassword;
            }
            string name = "";
            foreach (SamAccount u in users) if (u.Rid == rid) name = u.Name;

            if (action == ResetPasswordForm.AccountAction.Promote)
            {
                LaunchChntpw(samPath, name);
                return;
            }

            StartOp(delegate(Job j)
            {
                if (action == ResetPasswordForm.AccountAction.Enable)
                {
                    j.Begin("Enabling the account", 0);
                    j.Log("Enabling " + name + " (RID " + rid + ") on " + root + "...");
                    HiveHashExtractor.SetEnabled(samPath, rid, true);
                    j.Summary = "\"" + name + "\" is now ENABLED on " + root + ". On a workgroup PC it shows on the sign-in screen and can be " +
                        "fast-switched to (if it has no password, set one with Reset first).";
                }
                else if (action == ResetPasswordForm.AccountAction.Disable)
                {
                    j.Begin("Disabling the account", 0);
                    j.Log("Disabling " + name + " (RID " + rid + ") on " + root + "...");
                    HiveHashExtractor.SetEnabled(samPath, rid, false);
                    j.Summary = "\"" + name + "\" is now DISABLED on " + root + ".";
                }
                else
                {
                    j.Begin(pw == null ? "Blanking the password" : "Setting the password", 0);
                    j.Log((pw == null ? "Blanking" : "Setting") + " the password for " + name + " (RID " + rid + ") on " + root + "...");
                    HiveHashExtractor.SetPassword(samPath, sysPath, rid, pw);
                    j.Summary = (pw == null ? "The password for \"" + name + "\" was blanked" : "The password for \"" + name + "\" was set") +
                        " on the offline Windows at " + root + ". The original SAM was backed up (SAM.<time>.bak). Boot it and sign in" +
                        (pw == null ? " with a blank password." : " with the new password.");
                }
            });
        }

        private static void ExtractHashesFromImageWork(Job job, string imagePath, string wordlist)
        {
            job.Cancelable = false;
            job.ShowBytes = false;
            string ext = Path.GetExtension(imagePath).ToLowerInvariant();
            bool isVhd = ext == ".vhd" || ext == ".vhdx";
            Directory.CreateDirectory(OpenedFolder);
            string tag = Guid.NewGuid().ToString("N").Substring(0, 8);

            // Preferred path for everything except .vhdx: read SAM/SYSTEM straight out of the image
            // (no mount, no copy; the original file is opened read-only and never modified - works on sparse backups).
            if (ext != ".vhdx")
            {
                string outDir = Path.Combine(OpenedFolder, "hives-" + tag);
                string samFile = null, sysFile = null;
                try
                {
                    job.Begin("Reading hives from " + Path.GetFileName(imagePath), 0);
                    job.Log("Reading SAM and SYSTEM directly from the image (nothing is mounted; the file is not changed)...");
                    ImageHiveReader.ExtractHives(imagePath, outDir, out samFile, out sysFile);
                    job.Log("Extracting hashes...");
                    List<string> hashes = HiveHashExtractor.Extract(samFile, sysFile);
                    job.Log("=== Offline SAM NTLM Hashes (" + Path.GetFileName(imagePath) + ") ===");
                    foreach (string line in hashes) job.Log("  " + line);
                    string pwdump = SaveHashes(job, hashes);
                    int recovered = wordlist != null ? CrackAndLog(job, hashes, wordlist) : -1;
                    if (wordlist != null) Hashcat.Suggest(job, pwdump, wordlist);
                    job.Summary = "Extracted " + hashes.Count + " account hash(es) from " + Path.GetFileName(imagePath) +
                        " (read directly - nothing was mounted, copied, or modified)." +
                        (recovered >= 0 ? " " + recovered + " weak password(s) recovered from the wordlist - see the log." : "");
                }
                finally
                {
                    try { if (samFile != null) File.Delete(samFile); } catch (Exception) { }
                    try { if (sysFile != null) File.Delete(sysFile); } catch (Exception) { }
                    try { if (Directory.Exists(outDir)) Directory.Delete(outDir, true); } catch (Exception) { }
                }
                return;
            }

            string child = null;     // differencing child for .vhd/.vhdx (keeps the original untouched)
            string tempVhd = null;   // temporary mountable copy for a raw/sparse image
            string attachPath;

            // diskpart cannot attach a VHD that is sparse, NTFS-compressed or encrypted. DriveCloner saves
            // its .vhd backups SPARSE, so those cannot be mounted in place - we copy them to a plain file
            // (space permitting). We NEVER modify the original backup to make it mountable.
            bool mountableInPlace = false;
            if (isVhd)
            {
                try
                {
                    FileAttributes a = File.GetAttributes(imagePath);
                    mountableInPlace = (a & (FileAttributes.SparseFile | FileAttributes.Compressed | FileAttributes.Encrypted)) == 0;
                }
                catch (Exception) { }
            }

            if (isVhd && mountableInPlace)
            {
                child = Path.Combine(OpenedFolder, "hashget-" + tag + ext);
                job.Begin("Opening " + Path.GetFileName(imagePath), 0);
                job.Log("Attaching " + imagePath + " through a throwaway child disk (the original file is not changed)...");
                DiskPart.AttachThroughChild(imagePath, child);
                attachPath = child;
            }
            else if (isVhd)
            {
                // Sparse/compressed/encrypted VHD: copy to a plain file - the original is never modified.
                attachPath = CopyToPlainVhdAndAttach(job, imagePath, ext, tag, out tempVhd);
            }
            else
            {
                long len = new FileInfo(imagePath).Length;
                if (len < 512 || len % 512 != 0)
                    throw new IOException("This raw image's size is not a whole number of 512-byte sectors, so it cannot be mounted as a disk.");
                tempVhd = Path.Combine(OpenedFolder, "hashget-" + tag + ".vhd");
                long free = -1;
                try { free = new DriveInfo(Path.GetPathRoot(tempVhd)).AvailableFreeSpace; } catch (Exception) { }
                if (free >= 0 && free < len + 1024 * 1024)
                    throw new IOException("Not enough room to make a temporary mountable copy of this raw image (needs about " + Util.Size(len) +
                        " free on " + Path.GetPathRoot(tempVhd) + "). Convert it to a .vhd on a bigger drive, or restore it to a spare disk first.");
                job.Begin("Preparing a mountable copy", len);
                job.Log("Raw image: writing a temporary mountable .vhd copy (" + Util.Size(len) + ")...");
                using (FileIO inp = new FileIO(imagePath, false))
                using (FileIO outp = new FileIO(tempVhd, true))
                {
                    CopyEngine.Copy(job, inp, outp, len, false, false, null);
                    outp.SetLength(len);
                    byte[] footer = Vhd.Footer(len);
                    outp.Write(len, footer, footer.Length);
                    outp.Flush();
                }
                job.Begin("Opening the copy", 0);
                DiskPart.Attach(tempVhd);
                attachPath = tempVhd;
            }

            try
            {
                DiskInfo vd = null;
                for (int i = 0; i < 15 && vd == null; i++)
                {
                    Thread.Sleep(1000);
                    foreach (DiskInfo d in Inventory.List())
                        if (string.Equals(d.Location, attachPath, StringComparison.OrdinalIgnoreCase)) { vd = d; break; }
                }
                if (vd == null) throw new IOException("Windows attached the image, but it did not show up as a drive.");
                if (vd.IsOffline)
                {
                    job.Log("Bringing the attached image online...");
                    DiskPart.Online(vd.Number);
                }

                string root = null;
                for (int i = 0; i < 8 && root == null; i++)
                {
                    root = FindConfigRoot(vd.Number);
                    if (root == null) Thread.Sleep(1000);
                }
                if (root == null)
                {
                    // No lettered volume carries \Windows; give the biggest partition a letter and look again.
                    DiskInfo now = Inventory.Find(vd.Number);
                    PartInfo biggest = null;
                    if (now != null)
                        foreach (PartInfo p in now.Parts)
                            if (p.Letter == '\0' && (biggest == null || p.Size > biggest.Size)) biggest = p;
                    if (biggest != null)
                    {
                        try
                        {
                            Ps.Must("Add-PartitionAccessPath -DiskNumber " + vd.Number + " -PartitionNumber " + biggest.Number + " -AssignDriveLetter",
                                    null, 60000, "Could not assign a drive letter to the image's partition.");
                        }
                        catch (Exception ex) { job.Log(ex.Message.Split('\r')[0]); }
                        for (int i = 0; i < 5 && root == null; i++)
                        {
                            Thread.Sleep(1000);
                            root = FindConfigRoot(vd.Number);
                        }
                    }
                }
                if (root == null)
                    throw new IOException("No readable Windows installation (\\Windows\\System32\\config\\SAM) was found in " +
                        Path.GetFileName(imagePath) + ". If the volume is BitLocker-encrypted, unlock it first.");

                string samPath = Path.Combine(root, "Windows", "System32", "config", "SAM");
                string sysPath = Path.Combine(root, "Windows", "System32", "config", "SYSTEM");
                job.Log("Extracting from " + Path.GetFileName(imagePath) + " (opened as " + root.Substring(0, 2) + ")...");
                List<string> hashes = HiveHashExtractor.Extract(samPath, sysPath);
                job.Log("=== Offline SAM NTLM Hashes (" + Path.GetFileName(imagePath) + ") ===");
                foreach (string line in hashes) job.Log("  " + line);
                job.Summary = "Extracted " + hashes.Count + " account hash(es) from " + Path.GetFileName(imagePath) +
                    ". See the log below (or DriveCloner.log). The image was detached and the temporary copy removed.";
            }
            finally
            {
                try { DiskPart.Detach(attachPath); }
                catch (Exception ex) { job.Log("Could not detach the image: " + ex.Message.Split('\r')[0]); }
                if (child != null) { try { File.Delete(child); } catch (Exception) { } }
                if (tempVhd != null) { try { File.Delete(tempVhd); } catch (Exception) { } }
            }
        }

        // Used when a sparse/compressed/encrypted VHD can't be mounted in place: copy it to a plain (non-sparse)
        // file. The ORIGINAL backup is never modified.
        private static string CopyToPlainVhdAndAttach(Job job, string imagePath, string ext, string tag, out string tempVhd)
        {
            long flen = new FileInfo(imagePath).Length;
            tempVhd = Path.Combine(OpenedFolder, "hashget-" + tag + ext);
            long vfree = -1;
            try { vfree = new DriveInfo(Path.GetPathRoot(tempVhd)).AvailableFreeSpace; } catch (Exception) { }
            if (vfree >= 0 && vfree < flen + 1024 * 1024)
                throw new IOException("This backup is sparse/compressed, which Windows cannot mount directly, so a full non-sparse copy is needed (" +
                    Util.Size(flen) + "), but " + Path.GetPathRoot(tempVhd) + " has only " + Util.Size(Math.Max(0, vfree)) +
                    " free. Either free that much space, or - better - restore the backup to a spare disk and audit that, or audit the source Windows drive directly.");
            job.Begin("Preparing a mountable copy", flen);
            job.Log("Writing a non-sparse copy (" + Util.Size(flen) + ")...");
            using (FileIO inp = new FileIO(imagePath, false))
            using (FileIO outp = new FileIO(tempVhd, true))
            {
                CopyEngine.Copy(job, inp, outp, inp.Length, false, false, null);
                outp.Flush();
            }
            job.Begin("Opening the copy", 0);
            DiskPart.Attach(tempVhd);
            return tempVhd;
        }

        // Root like "E:\" of the partition on this disk that holds \Windows\System32\config\SAM, or null.
        private static string FindConfigRoot(int diskNumber)
        {
            DiskInfo now = Inventory.Find(diskNumber);
            if (now == null) return null;
            foreach (PartInfo p in now.Parts)
            {
                if (p.Letter == '\0') continue;
                try
                {
                    if (File.Exists(p.Letter + ":\\Windows\\System32\\config\\SAM")) return p.Letter + ":\\";
                }
                catch (Exception) { }
            }
            return null;
        }

        private void AuditAndPopulateLocalUsers()
        {
            AuditAndPopulateLocalUsers(true);
        }

        // announce = false for a silent auto-refresh after an operation (no "Found N users" popup);
        // errors are still shown either way.
        private void AuditAndPopulateLocalUsers(bool announce)
        {
            cbRecLocalUsers.Items.Clear();
            string root = SelectedRecoveryRoot();
            bool live = IsRunningOsRoot(root);
            List<UserAccountInfo> users;
            try
            {
                users = live ? UserAccountExtractor.GetLocalUsers() : GetOfflineUsers(root);
            }
            catch (Exception ex)
            {
                AppendLog(live ? "=== Local User & Administrator Audit (this PC) ==="
                               : "=== Offline Windows Account Audit on " + root + " ===");
                AppendLog("  ERROR: " + ex.Message);
                Info((live ? "Could not read the local accounts: " : "Could not read the offline accounts: ") + ex.Message +
                     (live ? "\r\n\r\nIf you just renamed the account you are signed in with, sign out and back in (or reboot) to clear " +
                             "Windows' name/SID cache, then try again." : ""));
                return;
            }
            AppendLog(live ? "=== Local User & Administrator Audit (this PC) ==="
                           : "=== Offline Windows Account Audit on " + root + " ===");
            if (!live)
                AppendLog("  (Offline target: account state and Administrators-group membership are read from the SAM hive. " +
                          "[Administrator] marks the built-in RID-500 account and any account in the Administrators group.)");
            foreach (UserAccountInfo u in users)
            {
                cbRecLocalUsers.Items.Add(u);
                AppendLog("  " + u.ToString());
                AppendLog("    Login screen: " + u.VisibilityReason);
                if (u.Description.Length > 0)
                    AppendLog("    Desc: " + u.Description);
            }
            if (!live)
            {
                try
                {
                    string sw = Path.Combine(root, "Windows", "System32", "config", "SOFTWARE");
                    string sy = Path.Combine(root, "Windows", "System32", "config", "SYSTEM");
                    bool tag = File.Exists(Path.Combine(root, "Windows", "System32", "Sysprep", "Sysprep_succeeded.tag"));
                    OfflineLogin.SysprepInfo si = OfflineLogin.ReadSysprep(null, File.Exists(sw) ? sw : null, File.Exists(sy) ? sy : null, tag);
                    AppendLog("  Deployment / sysprep state: " + si.Summary.Replace("\r\n", "\r\n   "));
                }
                catch (Exception) { }
            }
            if (cbRecLocalUsers.Items.Count > 0)
                cbRecLocalUsers.SelectedIndex = 0;
            if (announce)
                Info("Found " + users.Count + (live ? " local" : " offline") + " user(s) on " + (live ? "this PC" : root) +
                     ". Details written to the log.");
        }

        // True when the target is the running Windows (so live cmdlets apply); false for an offline/mounted install.
        private bool IsRunningOsRoot(string root)
        {
            return root == null ||
                   string.Equals(root, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase);
        }

        // Builds the account list for an offline/mounted Windows install from its SAM hive (+ the SOFTWARE
        // UserList for login visibility). RID is kept so edits can target the right account.
        private List<UserAccountInfo> GetOfflineUsers(string root)
        {
            string samPath = Path.Combine(root, "Windows", "System32", "config", "SAM");
            if (!File.Exists(samPath))
                throw new FileNotFoundException("No offline Windows (\\Windows\\System32\\config\\SAM) was found on " + root + ".");

            Dictionary<string, int> userList;
            try { userList = OfflineLogin.ReadUserList(null, root); }
            catch (Exception) { userList = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); }

            List<UserAccountInfo> list = new List<UserAccountInfo>();
            foreach (SamAccount a in HiveHashExtractor.ListUsers(samPath))
            {
                UserAccountInfo info = new UserAccountInfo();
                info.Offline = true;
                info.Username = a.Name;
                info.Rid = a.Rid;
                info.IsEnabled = !a.Disabled;
                // Read real Administrators-group membership from the SAM (the Builtin\Aliases\00000220 'C' record),
                // not just the built-in RID-500 - so an account promoted/created as admin shows as Administrator.
                bool inAdmins = a.BuiltinAdmin;
                try { inAdmins = inAdmins || HiveHashExtractor.IsAliasMember(samPath, 0x220, a.Rid); } catch (Exception) { }
                info.IsAdministrator = inAdmins;
                info.InUsersGroup = true;                // unknown offline - don't flag "not in Users" as a hide reason
                int flag;
                info.UserListFlag = userList.TryGetValue(a.Name, out flag) ? flag : -1;
                list.Add(info);
            }
            return list;
        }

        // Launches chntpw (the proven offline SAM editor) on the selected drive's SAM for the chosen user,
        // so you can promote it to Administrator (menu option 3) with validated code rather than a hand-rolled edit.
        private void LaunchChntpw(string samPath, string username)
        {
            string exe = FindChntpw();
            if (exe == null)
            {
                Info("chntpw.exe was not found. Put the Windows build of chntpw.exe next to DriveCloner.exe (or on PATH) - it ships with " +
                     "Hiren's BootCD PE and the chntpw project - then try again. (Offline group promotion is done by chntpw, not DriveCloner, " +
                     "because that edit must be exactly right.)");
                return;
            }
            try
            {
                string args = "/k \"\"" + exe + "\" -u \"" + username + "\" \"" + samPath + "\"\"";
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", args);
                psi.UseShellExecute = true;
                psi.WorkingDirectory = Path.GetDirectoryName(exe);
                Process.Start(psi);
                AppendLog("Launched chntpw on " + samPath + " for \"" + username + "\". In its User Edit Menu press 3 (Promote user to " +
                          "administrator), then q, then y to write the change. Back it up first if unsure.");
            }
            catch (Exception ex) { Info("Could not launch chntpw: " + ex.Message); }
        }

        private static string FindChntpw()
        {
            List<string> cands = new List<string>();
            try { cands.Add(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath) ?? ".", "chntpw.exe")); } catch (Exception) { }
            cands.Add(Path.Combine(Ventoy.AppDir, "chntpw.exe"));
            try { foreach (string p in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')) { string t = p.Trim(); if (t.Length > 0) cands.Add(Path.Combine(t, "chntpw.exe")); } } catch (Exception) { }
            foreach (string c in cands) { try { if (File.Exists(c)) return c; } catch (Exception) { } }
            return null;
        }

        // Add/remove the selected LIVE account to/from the local Administrators group (by SID, locale-independent).
        private void SetLiveAdmin(bool add)
        {
            UserAccountInfo selected = cbRecLocalUsers.SelectedItem as UserAccountInfo;
            if (selected == null) { Info("Click 'Audit & Log Users' and select a user account first."); return; }
            string username = selected.Username;
            string root = SelectedRecoveryRoot();
            if (!IsRunningOsRoot(root))
            {
                if (!selected.Offline) { Info("Re-run 'Audit & Log Users' for the selected offline drive first."); return; }
                string offSam = Path.Combine(root, "Windows", "System32", "config", "SAM");
                if (add)
                {
                    LaunchChntpw(offSam, username);   // promotion to admin on an offline SAM is done by chntpw
                    return;
                }
                uint remRid = selected.Rid;
                StartOp(delegate(Job j)
                {
                    j.Begin("Removing admin rights (offline)", 0);
                    HiveHashExtractor.RemoveAliasMember(offSam, 0x220, remRid);   // 0x220 = Administrators alias
                    j.Summary = "'" + username + "' (RID " + remRid + ") was removed from the Administrators group on the offline " +
                                "Windows at " + root + ". The SAM was backed up (SAM.<time>.bak) and the change was verified.";
                }, delegate { AuditAndPopulateLocalUsers(false); });
                return;
            }
            StartOp(delegate(Job j)
            {
                j.Begin((add ? "Granting" : "Removing") + " admin rights", 0);
                string ignore = add ? "MemberExists" : "MemberNotFound|ObjectNotFound";
                string cmd = (add ? "Add-LocalGroupMember" : "Remove-LocalGroupMember") + " -SID S-1-5-32-544 -Member " + Ps.Q(username);
                // "already a member" / "not a member" means the goal is already met - treat as success.
                Ps.Must("try { " + cmd + " -ErrorAction Stop } catch { if ($_.FullyQualifiedErrorId -notmatch '" + ignore + "') { throw } }",
                        null, 30000, "Could not " + (add ? "add" : "remove") + " '" + username + "' " + (add ? "to" : "from") + " the Administrators group.");
                j.Summary = add
                    ? "'" + username + "' is now an administrator on this PC (it may already have been one)."
                    : "'" + username + "' is no longer in the local Administrators group on this PC.";
            }, delegate { AuditAndPopulateLocalUsers(false); });
        }

        // Make the selected LIVE local account appear on the login / switch-user screen.
        // This does NOT grant access - the account's password is still required to sign in.
        // Three reasons an enabled local account is hidden, all fixed here:
        //   1. the account is disabled            -> Enable-LocalUser
        //   2. it is not in the local Users group -> Add-LocalGroupMember -SID S-1-5-32-545
        //   3. a Winlogon UserList value hides it -> remove that value
        private void MakeAccountVisibleOnLogin()
        {
            UserAccountInfo selected = cbRecLocalUsers.SelectedItem as UserAccountInfo;
            if (selected == null) { Info("Click 'Audit & Log Users' and select a user account first."); return; }
            string username = selected.Username;
            string root = SelectedRecoveryRoot();
            if (!IsRunningOsRoot(root))
            {
                if (!selected.Offline) { Info("Re-run 'Audit & Log Users' for the selected offline drive first."); return; }
                string samPath = Path.Combine(root, "Windows", "System32", "config", "SAM");
                uint rid = selected.Rid;
                StartOp(delegate(Job j)
                {
                    j.Begin("Making '" + username + "' visible on the offline login screen", 0);
                    HiveHashExtractor.SetEnabled(samPath, rid, true);     // enable in the SAM hive
                    OfflineLogin.SetHidden(j, root, username, false);     // clear any UserList hide in the SOFTWARE hive
                    j.Summary = "'" + username + "' is now enabled and un-hidden on the offline Windows at " + root +
                                ". It will appear on that PC's login screen once booted (its password is still required). " +
                                "Group membership is not changed for an offline target.";
                }, delegate { AuditAndPopulateLocalUsers(false); });
                return;
            }
            StartOp(delegate(Job j)
            {
                j.Begin("Making '" + username + "' visible on the login screen", 0);
                string u = Ps.Q(username);
                string script =
                    "$u = " + u + "\r\n" +
                    // 1. enable the account (no-op if already enabled)
                    "try { Enable-LocalUser -Name $u -ErrorAction Stop } catch {}\r\n" +
                    // 2. ensure membership of the local Users group (SID is locale-independent)
                    "try { Add-LocalGroupMember -SID S-1-5-32-545 -Member $u -ErrorAction Stop }\r\n" +
                    "catch { if ($_.FullyQualifiedErrorId -notmatch 'MemberExists') { throw } }\r\n" +
                    // 3. remove any Winlogon 'hide this account' entry
                    "$k = 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\\SpecialAccounts\\UserList'\r\n" +
                    "if (Test-Path $k) { Remove-ItemProperty -Path $k -Name $u -ErrorAction SilentlyContinue }\r\n";
                Ps.Must(script, null, 30000, "Could not make '" + username + "' visible on the login screen.");
                j.Summary = "'" + username + "' is now enabled, in the local Users group, and un-hidden. It should appear on the " +
                            "login / switch-user screen (its password is still required to sign in). A sign-out or reboot may be needed.";
            }, delegate { AuditAndPopulateLocalUsers(false); });
        }

        // Hide the selected LIVE local account from the login / switch-user screen (Winlogon UserList = 0).
        // The account is NOT disabled or deleted - it still exists and can be used; it just stops being listed.
        private void HideAccountFromLogin()
        {
            UserAccountInfo selected = cbRecLocalUsers.SelectedItem as UserAccountInfo;
            if (selected == null) { Info("Click 'Audit & Log Users' and select a user account first."); return; }
            string username = selected.Username;
            string root = SelectedRecoveryRoot();
            if (!IsRunningOsRoot(root))
            {
                if (!selected.Offline) { Info("Re-run 'Audit & Log Users' for the selected offline drive first."); return; }
                StartOp(delegate(Job j)
                {
                    j.Begin("Hiding '" + username + "' on the offline login screen", 0);
                    OfflineLogin.SetHidden(j, root, username, true);      // set UserList=0 in the SOFTWARE hive
                    j.Summary = "'" + username + "' is now hidden on the offline Windows at " + root +
                                " (the account still exists; reverse it with 'Show on Login Screen').";
                }, delegate { AuditAndPopulateLocalUsers(false); });
                return;
            }
            StartOp(delegate(Job j)
            {
                j.Begin("Hiding '" + username + "' from the login screen", 0);
                string u = Ps.Q(username);
                string script =
                    "$u = " + u + "\r\n" +
                    "$k = 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\\SpecialAccounts\\UserList'\r\n" +
                    "if (-not (Test-Path $k)) { New-Item -Path $k -Force | Out-Null }\r\n" +
                    "New-ItemProperty -Path $k -Name $u -Value 0 -PropertyType DWord -Force | Out-Null\r\n";
                Ps.Must(script, null, 30000, "Could not hide '" + username + "' from the login screen.");
                j.Summary = "'" + username + "' is now hidden from the login / switch-user screen (the account still exists and " +
                            "works - use 'Show on Login Screen' to reverse this). A sign-out or reboot may be needed.";
            }, delegate { AuditAndPopulateLocalUsers(false); });
        }

        // Enable/disable the selected LIVE (current-PC) local account via the LocalAccounts module.
        private void SetLiveAccountState(bool enable)
        {
            UserAccountInfo selected = cbRecLocalUsers.SelectedItem as UserAccountInfo;
            if (selected == null) { Info("Click 'Audit & Log Users' and select a user account first."); return; }
            string username = selected.Username;
            string root = SelectedRecoveryRoot();
            if (!IsRunningOsRoot(root))
            {
                if (!selected.Offline) { Info("Re-run 'Audit & Log Users' for the selected offline drive first."); return; }
                string samPath = Path.Combine(root, "Windows", "System32", "config", "SAM");
                uint rid = selected.Rid;
                StartOp(delegate(Job j)
                {
                    j.Begin((enable ? "Enabling" : "Disabling") + " offline account", 0);
                    HiveHashExtractor.SetEnabled(samPath, rid, enable);
                    j.Summary = "Offline account '" + username + "' (RID " + rid + ") on " + root + " is now " +
                                (enable ? "ENABLED" : "DISABLED") + ".";
                }, delegate { AuditAndPopulateLocalUsers(false); });
                return;
            }
            StartOp(delegate(Job j)
            {
                j.Begin((enable ? "Enabling" : "Disabling") + " local account", 0);
                Ps.Must((enable ? "Enable-LocalUser" : "Disable-LocalUser") + " -Name " + Ps.Q(username), null, 30000,
                        "Could not " + (enable ? "enable" : "disable") + " '" + username + "'.");
                j.Summary = "Local account '" + username + "' is now " + (enable ? "ENABLED" : "DISABLED") + " on this PC.";
            }, delegate { AuditAndPopulateLocalUsers(false); });
        }

        private void StartResetLocalPassword()
        {
            UserAccountInfo selected = cbRecLocalUsers.SelectedItem as UserAccountInfo;
            if (selected == null) { Info("Click 'Audit & Log Users' and select a user account first."); return; }
            string root = SelectedRecoveryRoot();
            bool offline = !IsRunningOsRoot(root);
            if (offline && !selected.Offline) { Info("Re-run 'Audit & Log Users' for the selected offline drive first."); return; }

            string newPw = txtRecNewPass.Text;
            if (string.IsNullOrEmpty(newPw)) { Info("Enter a new password first."); return; }
            string username = selected.Username;

            if (MessageBox.Show(this, "Reset the password for '" + username + "'" + (offline ? " on the offline Windows at " + root : " on this PC") + "?",
                "DriveCloner - Password Reset", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            txtRecNewPass.Text = "";
            if (offline)
            {
                string samPath = Path.Combine(root, "Windows", "System32", "config", "SAM");
                string sysPath = Path.Combine(root, "Windows", "System32", "config", "SYSTEM");
                uint rid = selected.Rid;
                StartOp(delegate(Job j)
                {
                    j.Begin("Setting offline password", 0);
                    HiveHashExtractor.SetPassword(samPath, sysPath, rid, newPw);   // SAM backed up to SAM.<stamp>.bak first
                    j.Summary = "Password set for '" + username + "' (RID " + rid + ") on the offline Windows at " + root +
                                ". The original SAM was backed up (SAM.<time>.bak). Setting (not blanking) needs an existing " +
                                "password slot - if it failed, blank it with \"Reset Offline Password...\" instead.";
                }, delegate { AuditAndPopulateLocalUsers(false); });
                return;
            }
            StartOp(delegate(Job j)
            {
                j.Begin("Resetting local password", 0);
                OfflineSamInspector.ResetLocalUserPassword(j, username, newPw);
                j.Summary = "Password successfully updated for local user '" + username + "'.";
            }, delegate { AuditAndPopulateLocalUsers(false); });
        }

        // Windows local account names cannot contain these, cannot be only dots/spaces, and cannot exceed 20 chars.
        private static string InvalidAccountNameReason(string name)
        {
            if (string.IsNullOrEmpty(name)) return "Enter a username first.";
            if (name.Length > 20) return "A username can be at most 20 characters.";
            if (name.IndexOfAny("\"/\\[]:;|=,+*?<>".ToCharArray()) >= 0)
                return "A username cannot contain any of these characters:  \" / \\ [ ] : ; | = , + * ? < >";
            foreach (char c in name) if (c < 32) return "A username cannot contain control characters.";
            if (name.Trim(' ', '.').Length == 0) return "A username cannot be only dots or spaces.";
            return null;
        }

        private void StartCreateLocalUser()
        {
            string root = SelectedRecoveryRoot();
            bool offline = !IsRunningOsRoot(root);
            if (offline && root == null) { Info("Select a target Windows partition first (attach the VM or disk image above)."); return; }

            string username = txtRecNewUser.Text.Trim();
            string bad = InvalidAccountNameReason(username);
            if (bad != null) { Info(bad); return; }

            string password = txtRecNewPass.Text;
            bool makeAdmin = chkRecNewUserAdmin.Checked;
            string pwDesc = string.IsNullOrEmpty(password) ? "with NO password" : "with the entered password";
            string adminDesc = makeAdmin ? " (Administrator)" : "";

            if (offline)
            {
                if (MessageBox.Show(this,
                    "Create local user '" + username + "'" + adminDesc + " " + pwDesc + " on the OFFLINE Windows at " + root + "?\r\n\r\n" +
                    "When that Windows next boots, a one-time task (which then deletes itself) has Windows create the account. " +
                    "It then appears on the login screen, and you sign in with the name and password you set here. It is not " +
                    "listed in Audit until after that first boot.\r\n\r\n" +
                    "For a VM: finish here, press Detach, then start the VM.",
                    "DriveCloner - Create Offline User", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return;

                string offUser = username, offPass = password; bool offAdmin = makeAdmin;
                txtRecNewUser.Text = "";
                txtRecNewPass.Text = "";
                StartOp(delegate(Job j)
                {
                    j.Begin("Queuing offline account creation", 0);
                    // Clear any prior/incomplete SAM entry of this name so Windows can create it cleanly at boot.
                    try
                    {
                        string offSam = Path.Combine(root, "Windows", "System32", "config", "SAM");
                        if (HiveHashExtractor.FindRidByName(offSam, offUser) != 0 || HiveHashExtractor.NamesHasUser(offSam, offUser))
                        {
                            OfflineLogin.DeleteUserDirect(j, root, offUser);
                            j.Log("Removed a pre-existing '" + offUser + "' SAM entry so the account can be recreated cleanly at boot.");
                        }
                    }
                    catch (Exception ex) { j.Log("Note: could not pre-clear '" + offUser + "' (" + ex.Message.Split('\r', '\n')[0] + ")."); }
                    OfflineLogin.CreateUserAtFirstBoot(j, root, offUser, offPass, offAdmin);
                    j.Summary = "'" + offUser + "'" + adminDesc + " will be created on the Windows at " + root +
                                " the first time it boots, then the task removes itself. For a VM: Detach, then start it. " +
                                "(A log is left at Windows\\Temp\\dc_adduser.log on that install.)";
                }, delegate { AuditAndPopulateLocalUsers(false); });
                return;
            }

            if (MessageBox.Show(this,
                "Create local user '" + username + "'" + adminDesc + " " + pwDesc + " on this PC?",
                "DriveCloner - Create Local User", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            txtRecNewUser.Text = "";
            txtRecNewPass.Text = "";
            StartOp(delegate(Job j)
            {
                j.Begin("Creating local user", 0);
                OfflineSamInspector.CreateLocalUser(j, username, password, makeAdmin);
                j.Summary = "Local user '" + username + "' created successfully" + adminDesc + ".";
            }, delegate { AuditAndPopulateLocalUsers(false); });
        }

        private void StartRenameLocalUser()
        {
            UserAccountInfo selected = cbRecLocalUsers.SelectedItem as UserAccountInfo;
            if (selected == null)
            {
                Info("Click 'Audit & Log Users' and select the existing user account to rename first.");
                return;
            }
            string root = SelectedRecoveryRoot();
            bool offline = !IsRunningOsRoot(root);
            if (offline && !selected.Offline) { Info("Re-run 'Audit & Log Users' for the selected offline drive first."); return; }

            string newUsername = txtRecNewUser.Text.Trim();
            if (string.IsNullOrEmpty(newUsername))
            {
                Info("Enter the new username in the 'Name' box first.");
                return;
            }

            string oldUsername = selected.Username;
            if (string.Equals(oldUsername, newUsername, StringComparison.Ordinal))
            {
                Info("The new username is identical to the current one.");
                return;
            }

            if (MessageBox.Show(this,
                "Rename local user '" + oldUsername + "' to '" + newUsername + "'" + (offline ? " on the offline Windows at " + root : " on this PC") + "?",
                "DriveCloner - Rename Local User", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            txtRecNewUser.Text = "";
            if (offline)
            {
                uint rid = selected.Rid;
                StartOp(delegate(Job j)
                {
                    j.Begin("Renaming offline user", 0);
                    OfflineRename.Rename(j, root, rid, oldUsername, newUsername);
                    j.Summary = "'" + oldUsername + "' was renamed to '" + newUsername + "' (RID " + rid + ") on the offline Windows at " +
                                root + ". The SAM was backed up (SAM.<time>.bak) and the change was verified.";
                }, delegate { AuditAndPopulateLocalUsers(false); });
                return;
            }
            StartOp(delegate(Job j)
            {
                j.Begin("Renaming local user", 0);
                OfflineSamInspector.RenameLocalUser(j, oldUsername, newUsername);
                j.Summary = "Local user '" + oldUsername + "' was renamed to '" + newUsername + "' on this PC.";
            }, delegate { AuditAndPopulateLocalUsers(false); });
        }

        // Permanently delete the selected LIVE local account (Remove-LocalUser). Irreversible.
        private void StartDeleteLocalUser()
        {
            UserAccountInfo selected = cbRecLocalUsers.SelectedItem as UserAccountInfo;
            if (selected == null)
            {
                Info("Click 'Audit & Log Users' and select the local account to delete first.");
                return;
            }
            string root = SelectedRecoveryRoot();
            bool offline = !IsRunningOsRoot(root);
            string username = selected.Username;

            if (offline)
            {
                if (!selected.Offline) { Info("Re-run 'Audit & Log Users' for the selected offline drive first."); return; }
                if (selected.Rid == 500) { Info("The built-in Administrator (RID 500) cannot be deleted."); return; }
                if (MessageBox.Show(this,
                    "Permanently DELETE the local account '" + username + "' from the OFFLINE Windows at " + root + "?\r\n\r\n" +
                    "This removes the account from that Windows's account database (SAM) immediately and cannot be undone. The SAM " +
                    "is backed up first (SAM.<time>.bak next to the hive). Its profile folder under Users is left on disk.\r\n\r\n" +
                    "For a VM: finish here, press Detach, then start the VM.",
                    "DriveCloner - Delete Offline User", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                    return;
                string offUser = username;
                StartOp(delegate(Job j)
                {
                    j.Begin("Deleting offline account from the SAM", 0);
                    OfflineLogin.DeleteUserDirect(j, root, offUser);
                    j.Summary = "Offline account '" + offUser + "' was deleted from the SAM at " + root +
                                ". Its profile folder under Users was left in place. For a VM: Detach, then start it.";
                }, delegate { AuditAndPopulateLocalUsers(false); });
                return;
            }

            if (MessageBox.Show(this,
                "Permanently DELETE the local account '" + username + "' from this PC?\r\n\r\n" +
                "This cannot be undone. The account and its password are removed immediately. Its profile folder " +
                "under C:\\Users is left on disk - delete that separately if you also want the account's files gone.\r\n\r\n" +
                "Do not delete the account you are currently signed in with, or the only remaining administrator.",
                "DriveCloner - Delete Local User", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;

            StartOp(delegate(Job j)
            {
                j.Begin("Deleting local user '" + username + "'", 0);
                Ps.Must("Remove-LocalUser -Name " + Ps.Q(username), null, 30000,
                        "Could not delete '" + username + "'. (Built-in accounts and the account in use may be protected.)");
                j.Summary = "Local account '" + username + "' was deleted from this PC. Its profile folder under C:\\Users (if any) " +
                            "was left in place.";
            }, delegate { AuditAndPopulateLocalUsers(false); });
        }



        private TabPage BuildCloneTab()
        {
            TabPage page = new TabPage("Copy drive to drive");
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;

            Label l1 = new Label();
            l1.Text = "Copy FROM (source drive):";
            l1.SetBounds(12, 12, 700, 18);

            cbSrc.DropDownStyle = ComboBoxStyle.DropDownList;
            cbSrc.SetBounds(12, 32, 722, 24);
            cbSrc.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cbSrc.SelectedIndexChanged += delegate { UpdateInfo(); };

            Label l2 = new Label();
            l2.Text = "Copy TO (destination drive) - everything on this drive will be erased:";
            l2.SetBounds(12, 66, 700, 18);

            cbDst.DropDownStyle = ComboBoxStyle.DropDownList;
            cbDst.SetBounds(12, 86, 722, 24);
            cbDst.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cbDst.SelectedIndexChanged += delegate { UpdateInfo(); };

            lblInfo.SetBounds(12, 118, 722, 36);
            lblInfo.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            chkVerify.Text = "Check the copy afterwards (reads the new drive back - recommended)";
            chkVerify.Checked = true;
            chkVerify.SetBounds(12, 158, 722, 22);

            chkSkipBad.Text = "Keep going if the source has unreadable sectors (they become zeros in the copy)";
            chkSkipBad.SetBounds(12, 182, 722, 22);

            btnRefresh.Text = "Refresh drive list";
            btnRefresh.SetBounds(12, 216, 150, 30);
            btnRefresh.Click += delegate { RefreshDisks(false); };

            btnTest.Text = "Test (changes nothing)";
            btnTest.SetBounds(172, 216, 170, 30);
            btnTest.Click += delegate { StartTest(); };

            btnClone.Text = "Start cloning";
            btnClone.SetBounds(584, 216, 150, 30);
            btnClone.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnClone.Click += delegate { StartClone(); };

            page.Controls.AddRange(new Control[] { l1, cbSrc, l2, cbDst, lblInfo, chkVerify, chkSkipBad, btnRefresh, btnTest, btnClone });
            return page;
        }

        private TabPage BuildBackupTab()
        {
            TabPage page = new TabPage("Back up a drive");
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;

            Label l1 = new Label();
            l1.Text = "Drive to back up:";
            l1.SetBounds(12, 8, 700, 18);

            cbBkDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            cbBkDrive.SetBounds(12, 26, 722, 24);
            cbBkDrive.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cbBkDrive.SelectedIndexChanged += delegate { FillBackupParts(); SuggestBackupPath(); };

            rbBkImg.Text = "Exact copy of the drive (.vhd)";
            rbBkImg.Checked = true;
            rbBkImg.SetBounds(12, 58, 230, 22);
            rbBkImg.CheckedChanged += delegate { UpdateBackupMode(); };

            rbBkWim.Text = "Windows only (.wim)";
            rbBkWim.SetBounds(250, 58, 190, 22);
            rbBkWim.CheckedChanged += delegate { UpdateBackupMode(); };

            rbBkFiles.Text = "Just the files, skip damaged ones";
            rbBkFiles.SetBounds(448, 58, 286, 22);

            lblBkKind.SetBounds(12, 82, 722, 32);
            lblBkKind.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            lblBkKind.ForeColor = Theme.Sub;

            chkBkVerify.Text = "Check the file afterwards (recommended)";
            chkBkVerify.Checked = true;
            chkBkVerify.SetBounds(12, 118, 330, 22);

            chkBkVault.Text = "Encrypt with a password, only store what changed (vault)";
            chkBkVault.SetBounds(350, 118, 384, 22);
            chkBkVault.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            chkBkVault.CheckedChanged += delegate { UpdateBackupMode(); };
            page.Controls.Add(chkBkVault);

            chkBkSkipBad.Text = "Keep going if the drive has unreadable sectors (they become zeros in the file)";
            chkBkSkipBad.SetBounds(12, 142, 722, 22);

            lblBkPart.Text = "Partition:";
            lblBkPart.SetBounds(12, 121, 70, 18);

            cbBkPart.DropDownStyle = ComboBoxStyle.DropDownList;
            cbBkPart.SetBounds(84, 118, 650, 24);
            cbBkPart.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            chkBkSmall.Text = "Make the file as small as possible (slower)";
            chkBkSmall.SetBounds(12, 146, 330, 22);

            chkBkChanges.Text = "Only save what changed since last time (incremental)";
            chkBkChanges.SetBounds(350, 146, 384, 22);
            chkBkChanges.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            chkBkChanges.CheckedChanged += delegate { UpdateBackupMode(); };

            Label l2 = new Label();
            l2.Text = "Save to:";
            l2.SetBounds(12, 182, 60, 18);

            txtBkFile.SetBounds(74, 179, 452, 23);
            txtBkFile.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            btnBkNet.Text = "Network (SMB)...";
            btnBkNet.SetBounds(534, 177, 100, 27);
            btnBkNet.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnBkNet.Click += delegate { BackupToNetwork(); };

            btnBkBrowse.Text = "Browse...";
            btnBkBrowse.SetBounds(640, 177, 94, 27);
            btnBkBrowse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnBkBrowse.Click += delegate { BrowseBackup(); };

            Label hint = new Label();
            hint.Text = "The place and file name are filled in for you (the IMAGES partition of your boot USB, or the drive with the " +
                        "most free space). Use Browse... to change them.";
            hint.SetBounds(12, 212, 560, 36);
            hint.ForeColor = Theme.Sub;

            btnBkStart.Text = "Start backup";
            btnBkStart.SetBounds(584, 216, 150, 30);
            btnBkStart.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnBkStart.Click += delegate { StartBackup(); };

            page.Controls.AddRange(new Control[] { l1, cbBkDrive, rbBkImg, rbBkWim, rbBkFiles, lblBkKind, chkBkVerify, chkBkSkipBad,
                                                   lblBkPart, cbBkPart, chkBkSmall, chkBkChanges, l2, txtBkFile, btnBkNet, btnBkBrowse, hint, btnBkStart });
            UpdateBackupMode();
            return page;
        }

        private TabPage BuildRestoreTab()
        {
            TabPage page = new TabPage("Restore a backup");
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;

            Label l1 = new Label();
            l1.Text = "Backup file (.vhd, .img or .wim):";
            l1.SetBounds(12, 8, 700, 18);

            txtRsFile.SetBounds(12, 26, 514, 23);
            txtRsFile.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            txtRsFile.Leave += delegate { UpdateRestoreMode(false); };

            btnRsNet.Text = "Network (SMB)...";
            btnRsNet.SetBounds(534, 24, 100, 27);
            btnRsNet.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRsNet.Click += delegate { RestoreFromNetwork(); };

            btnRsBrowse.Text = "Browse...";
            btnRsBrowse.SetBounds(640, 24, 94, 27);
            btnRsBrowse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRsBrowse.Click += delegate { BrowseRestore(); };

            lblRsKind.SetBounds(12, 56, 722, 32);
            lblRsKind.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            lblRsKind.ForeColor = Theme.Sub;

            lblRsEdition.Text = "Edition:";
            lblRsEdition.SetBounds(12, 95, 70, 18);

            cbRsEdition.DropDownStyle = ComboBoxStyle.DropDownList;
            cbRsEdition.SetBounds(84, 92, 650, 24);
            cbRsEdition.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label l2 = new Label();
            l2.Text = "Drive to restore onto - everything on this drive will be erased:";
            l2.SetBounds(12, 126, 722, 18);

            cbRsDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            cbRsDrive.SetBounds(12, 144, 722, 24);
            cbRsDrive.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            chkRsOption.SetBounds(12, 176, 722, 22);

            chkRsSwap.Text = "Going into a different PC: add this PC's drivers so Windows starts (driver swap)";
            chkRsSwap.SetBounds(12, 200, 560, 22);
            chkRsSwap.CheckedChanged += delegate { HardwareSwap.ForRestore.Enabled = chkRsSwap.Checked; };
            lnkRsSwap.Text = "Choose drivers...";
            lnkRsSwap.TextAlign = ContentAlignment.MiddleRight;
            lnkRsSwap.SetBounds(580, 200, 154, 22);
            lnkRsSwap.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            lnkRsSwap.LinkClicked += delegate { ChooseRestoreDrivers(); };

            Label hint = new Label();
            hint.Text = "Browse... starts in the IMAGES partition of your boot USB, or a Backups folder.";
            hint.SetBounds(12, 232, 270, 44);
            hint.ForeColor = Theme.Sub;

            btnRsOpen.Text = "Restore files...";
            btnRsOpen.SetBounds(290, 240, 150, 30);
            btnRsOpen.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRsOpen.Click += delegate { if (openedChild != null || openedMount != null) ShowFileBrowser(); else StartOpenBackup(); };

            btnRsCheck.Text = "Check this backup";
            btnRsCheck.SetBounds(446, 240, 132, 30);
            btnRsCheck.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRsCheck.Click += delegate { StartCheckBackup(); };

            btnRsStart.Text = "Restore";
            btnRsStart.SetBounds(584, 240, 150, 30);
            btnRsStart.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRsStart.Click += delegate { StartRestore(); };

            page.Controls.AddRange(new Control[] { l1, txtRsFile, btnRsNet, btnRsBrowse, lblRsKind, lblRsEdition, cbRsEdition, l2, cbRsDrive,
                                                   chkRsOption, chkRsSwap, lnkRsSwap, hint, btnRsOpen, btnRsCheck, btnRsStart });
            UpdateRestoreMode(false);
            return page;
        }

        private TabPage BuildVentoyTab()
        {
            TabPage page = new TabPage("Boot USB (multi-boot)");
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;

            Label intro = new Label();
            intro.Text = "Makes a drive that shows a menu when a PC starts from it (Ventoy): put ISO files on it and pick one. With Rescuezilla " +
                         "on it you can also back up, restore and clone drives from that menu on any PC, like an Acronis boot disk.";
            intro.SetBounds(12, 8, 722, 34);
            intro.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label l1 = new Label();
            l1.Text = "Drive to set up:";
            l1.SetBounds(12, 46, 700, 18);

            cbVt.DropDownStyle = ComboBoxStyle.DropDownList;
            cbVt.SetBounds(12, 64, 722, 24);
            cbVt.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cbVt.SelectedIndexChanged += delegate { UpdateIsoSpace(); };

            chkSecureBoot.Text = "Secure Boot support (recommended)";
            chkSecureBoot.Checked = true;
            chkSecureBoot.SetBounds(12, 94, 330, 22);

            chkGpt.Text = "Use a GPT partition table (leave off for older PCs)";
            chkGpt.SetBounds(352, 94, 382, 22);

            chkImagesPart.Text = "Add an IMAGES partition for backups.  Space to keep for boot ISO files (GB):";
            chkImagesPart.Checked = true;
            chkImagesPart.SetBounds(12, 120, 520, 22);
            chkImagesPart.CheckedChanged += delegate { nudIsoGb.Enabled = chkImagesPart.Checked; };

            nudIsoGb.Minimum = 4;
            nudIsoGb.Maximum = 4000;
            nudIsoGb.Value = 16;
            nudIsoGb.SetBounds(540, 119, 70, 23);

            btnVtInstall.Text = "1. Set up the drive (erases it)";
            btnVtInstall.SetBounds(12, 154, 230, 30);
            btnVtInstall.Click += delegate { StartVentoyInstall(); };

            btnVtAdd.Text = "2. Add ISO / WIM files...";
            btnVtAdd.SetBounds(250, 154, 180, 30);
            btnVtAdd.Click += delegate { StartAddImages(); };

            btnVtRescue.Text = "3. Add backup / restore tool (Rescuezilla)";
            btnVtRescue.SetBounds(438, 154, 296, 30);
            btnVtRescue.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            btnVtRescue.Click += delegate { StartAddRescue(); };

            lnkZip.Text = "No internet on this PC? Use a Ventoy zip I already downloaded...";
            lnkZip.SetBounds(12, 216, 500, 20);
            lnkZip.LinkClicked += delegate { UseLocalVentoyZip(); };

            btnVtRefresh.Text = "Refresh drive list";
            btnVtRefresh.SetBounds(584, 208, 150, 30);
            btnVtRefresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnVtRefresh.Click += delegate { RefreshDisks(false); };

            btnVtBuildPe.Text = "Build rescue ISO...";
            btnVtBuildPe.SetBounds(12, 244, 180, 28);
            btnVtBuildPe.Click += delegate { StartBuildPe(); };

            btnVtLoadDrivers.Text = "Load this PC's drivers now";
            btnVtLoadDrivers.SetBounds(200, 244, 206, 28);
            btnVtLoadDrivers.Click += delegate { LoadDriversIntoPe(); };

            btnVtDrivers.Text = "Export this PC's drivers...";
            btnVtDrivers.SetBounds(414, 244, 200, 28);
            btnVtDrivers.Click += delegate { ExportDrivers(); };

            Button btnWifi = new FluentButton();
            btnWifi.Text = "Connect to WiFi...";
            btnWifi.SetBounds(620, 244, 118, 28);
            btnWifi.Click += delegate { using (WifiForm f = new WifiForm()) f.ShowDialog(this); };

            // Reach a rescue-USB PC from another computer (its screen over VNC, cmd/PowerShell over SSH), and find them.
            Button btnRemote = new FluentButton();
            btnRemote.Text = "Remote access...";
            btnRemote.SetBounds(12, 280, 180, 28);
            btnRemote.Click += delegate { using (RemoteAccessForm f = new RemoteAccessForm()) f.ShowDialog(this); };

            // RAM test: MemTest86+ onto the boot USB, Windows Memory Diagnostic on this PC.
            Button btnRam = new FluentButton();
            btnRam.Text = "RAM test...";
            btnRam.SetBounds(200, 280, 140, 28);
            btnRam.Click += delegate { OpenRamTest(); };
            // Start other PCs from the rescue image over the network (PXE), with no USB stick.
            Button btnNetBoot = new FluentButton();
            btnNetBoot.Text = "Network boot (PXE)...";
            btnNetBoot.SetBounds(348, 280, 206, 28);
            btnNetBoot.Click += delegate { using (NetBootForm f = new NetBootForm()) f.ShowDialog(this); };

            // No-USB rescue: start the rescue environment from THIS PC's own boot menu.
            Button btnBootMenuAdd = new FluentButton();
            btnBootMenuAdd.Text = "Add DriveCloner to this PC's boot menu";
            btnBootMenuAdd.SetBounds(12, 187, 290, 24);
            btnBootMenuAdd.Click += delegate { AddToBootMenu(); };

            Button btnBootMenuRemove = new FluentButton();
            btnBootMenuRemove.Text = "Remove DriveCloner from boot menu";
            btnBootMenuRemove.SetBounds(310, 187, 262, 24);
            btnBootMenuRemove.Click += delegate { RemoveFromBootMenu(); };

            page.Controls.AddRange(new Control[] { intro, l1, cbVt, chkSecureBoot, chkGpt, chkImagesPart, nudIsoGb,
                                                   btnVtInstall, btnVtAdd, btnVtRescue, btnBootMenuAdd, btnBootMenuRemove, lnkZip, btnVtRefresh,
                                                   btnVtBuildPe, btnVtLoadDrivers, btnVtDrivers, btnWifi, btnRemote, btnRam, btnNetBoot });
            return page;
        }

        // Export this PC's third-party drivers so they can be injected into WinPE (see build-winpe.cmd).
        private void ExportDrivers()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string dest;
            using (FolderBrowserDialog fb = new FolderBrowserDialog())
            {
                fb.Description = "Choose a folder to export this PC's drivers into. Tip: name it 'drivers' and put it next to " +
                                 "build-winpe.cmd, then rebuild the ISO - they get injected into WinPE automatically.";
                fb.ShowNewFolderButton = true;
                if (fb.ShowDialog(this) != DialogResult.OK) return;
                dest = fb.SelectedPath;
            }
            StartOp(delegate(Job j)
            {
                j.Begin("Exporting drivers", 0);
                Directory.CreateDirectory(dest);
                StringBuilder o = new StringBuilder();
                int rc = Proc.Run(Path.Combine(Environment.SystemDirectory, "dism.exe"),
                                  "/online /export-driver /destination:\"" + dest + "\"", j, null, o);
                if (rc != 0) throw new IOException("dism /export-driver failed (exit " + rc + "): " + Proc.Tail(o, 6));
                j.Summary = "This PC's third-party drivers were exported to " + dest + ". Put that folder (named \"drivers\") " +
                            "next to build-winpe.cmd and build the ISO - the network/storage drivers get injected into WinPE.";
            });
        }

        // Driver stores of any installed Windows found on the attached disks (not WinPE's own X:).
        // Covers both a live Windows and a Windows.old left by an upgrade, on every ready volume - so a bare-metal
        // restore (where the only Windows may be an upgrade leftover) still has somewhere to borrow a NIC driver from.
        private List<string> WindowsDriverStores()
        {
            List<string> list = new List<string>();
            string self = Path.GetPathRoot(Environment.SystemDirectory);   // WinPE's own drive (usually X:\)
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady) continue;
                    if (string.Equals(di.Name, self, StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (string winDir in new string[] { "Windows", "Windows.old" })
                    {
                        string repo = Path.Combine(di.Name, winDir + @"\System32\DriverStore\FileRepository");
                        if (Directory.Exists(repo) && !list.Contains(repo)) list.Add(repo);
                    }
                }
                catch (Exception) { }
            }
            return list;
        }

        // A folder of NIC drivers bundled with the app / baked into the rescue ISO, used as a fallback when no
        // installed Windows is attached to borrow from (e.g. a fresh restore onto an erased disk). IT staff can drop
        // their Ethernet driver's .inf tree here so the wired line always comes up. Returns null when absent/empty.
        private static string BundledNetDriverDir()
        {
            try
            {
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                foreach (string name in new string[] { "net-drivers", "netdrivers" })
                {
                    string d = Path.Combine(exeDir ?? ".", name);
                    if (Directory.Exists(d) && Directory.GetFiles(d, "*.inf", SearchOption.AllDirectories).Length > 0)
                        return d;
                }
            }
            catch (Exception) { }
            return null;
        }

        // True when at least one non-virtual network adapter is up and holds a routable IPv4 address (a real DHCP/static
        // lease, not a 169.254.x APIPA self-assignment). `detail` is filled with a short human-readable status either way.
        private static bool NetworkIsUp(out string detail)
        {
            StringBuilder sb = new StringBuilder();
            bool any = false;
            try
            {
                foreach (System.Net.NetworkInformation.NetworkInterface n in
                         System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    System.Net.NetworkInformation.NetworkInterfaceType t = n.NetworkInterfaceType;
                    if (t == System.Net.NetworkInformation.NetworkInterfaceType.Loopback ||
                        t == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                    if (n.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    foreach (System.Net.NetworkInformation.UnicastIPAddressInformation ua in n.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                        byte[] b = ua.Address.GetAddressBytes();
                        if (b[0] == 127) continue;                      // loopback
                        if (b[0] == 169 && b[1] == 254) continue;        // APIPA - adapter is up but got no lease
                        string kind = t == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211 ? "WiFi" : "wired";
                        sb.Append(sb.Length > 0 ? ", " : "").Append(kind).Append(" ").Append(ua.Address);
                        any = true;
                    }
                }
            }
            catch (Exception ex) { detail = "could not read network state (" + ex.Message.Split('\r')[0] + ")"; return false; }
            detail = any ? "network is up: " + sb : "no adapter has an IP address yet";
            return any;
        }

        // Asks WinPE (or Windows) to bring the wired line up now, rather than waiting for the next DHCP cycle - run after
        // a NIC driver is loaded so the adapter picks up a lease immediately. Best effort; failures are swallowed.
        private static void InitializeNetworkNow(Job j)
        {
            if (!WinPeBuilder.IsWinPe()) return;   // a normal Windows already has its lease; don't disturb it
            try
            {
                Proc.Run(Path.Combine(Environment.SystemDirectory, "wpeutil.exe"), "InitializeNetwork", j, null, new StringBuilder());
                Proc.Run(Path.Combine(Environment.SystemDirectory, "ipconfig.exe"), "/renew", j, null, new StringBuilder());
            }
            catch (Exception) { }
        }

        // Loads one driver INF into the RUNNING system right now. In WinPE "dism /online /Add-Driver" does not work
        // (WinPE cannot be serviced online) - the WinPE tool is drvload, which loads the driver immediately. On a normal
        // Windows, pnputil /add-driver /install does the same. Returns true when the tool reported success.
        private static bool LoadDriverLive(Job j, string inf)
        {
            StringBuilder o = new StringBuilder();
            int rc;
            if (WinPeBuilder.IsWinPe())
                rc = Proc.Run(Path.Combine(Environment.SystemDirectory, "drvload.exe"), "\"" + inf + "\"", j, null, o);
            else
                rc = Proc.Run(Path.Combine(Environment.SystemDirectory, "pnputil.exe"), "/add-driver \"" + inf + "\" /install", j, null, o);
            return rc == 0;
        }

        private void StartLoadDrivers(List<string> stores)
        {
            StartOp(delegate(Job j)
            {
                j.Begin("Loading this PC's drivers", 0);
                int total = 0;
                foreach (string s in stores)
                {
                    j.Log("Loading drivers from " + s + " ...");
                    string[] infs = new string[0];
                    try { infs = Directory.GetFiles(s, "*.inf", SearchOption.AllDirectories); } catch (Exception) { }
                    foreach (string inf in infs) if (LoadDriverLive(j, inf)) total++;
                    j.Log("  done with " + s);
                }
                j.Log("=== Finished loading all drivers from " + stores.Count + " driver store(s): " + total + " loaded. ===");
                j.Summary = "Loaded the installed Windows's drivers into this environment. Network and storage devices " +
                            "should come up within a few seconds - then Back up a drive / Network (SMB) will work on this machine.";
            });
        }

        // The network device-setup class GUID; an INF in this class is a WiFi or Ethernet adapter driver.
        private const string NetClassGuid = "{4d36e972-e325-11ce-bfc1-08002be10318}";

        // Network-class (WiFi + Ethernet) INFs inside an offline Windows driver store. Reads each INF's [Version]
        // and keeps the ones whose Class/ClassGuid is Net. This is what WinPE lacks (above all WiFi); storage is built in.
        private static List<string> NetworkInfsIn(string repo)
        {
            List<string> infs = new List<string>();
            string[] files;
            try { files = Directory.GetFiles(repo, "*.inf", SearchOption.AllDirectories); }
            catch (Exception) { return infs; }
            foreach (string inf in files)
            {
                try
                {
                    string text = File.ReadAllText(inf);
                    if (text.IndexOf(NetClassGuid, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        System.Text.RegularExpressions.Regex.IsMatch(text, @"(?im)^\s*Class\s*=\s*Net\s*(;.*)?$"))
                        infs.Add(inf);
                }
                catch (Exception) { }
            }
            return infs;
        }

        // Fast path: inject ONLY the booted PC's network drivers into the live WinPE, so WiFi/Ethernet come up quickly.
        private void StartLoadNetworkDrivers(List<string> stores)
        {
            StartOp(delegate(Job j) { RunNetworkDrivers(j, stores); });
        }

        private static void RunNetworkDrivers(Job j, List<string> stores)
        {
            {
                j.Begin("Loading this PC's network drivers", 0);
                int total = LoadNetInfs(j, stores);

                // Bring the line up now and check it really got an address. A loaded driver is not the same as a working
                // connection - the old message only said Ethernet "should" come up, which hid the case where it never did.
                InitializeNetworkNow(j);
                string status;
                bool up = WaitForNetwork(j, 20000, out status);

                // Fallback: nothing borrowed from an installed Windows gave a lease (or there was none - a bare-metal
                // restore onto an erased disk). Try the NIC drivers bundled with the app / baked into the ISO.
                string bundled = BundledNetDriverDir();
                if (!up && bundled != null)
                {
                    j.Log("No working connection yet - trying the bundled network drivers in " + bundled + " ...");
                    total += LoadNetInfs(j, new List<string> { bundled });
                    InitializeNetworkNow(j);
                    up = WaitForNetwork(j, 20000, out status);
                }

                j.Log("=== Finished loading network drivers: " + total + " driver(s) installed. " + status + ". ===");
                if (up)
                    j.Summary = "Network ready (" + status.Replace("network is up: ", "") + "). Back up / restore over Network (SMB) " +
                                "and downloads will work here.";
                else
                    j.Summary = total + " network driver(s) loaded, but " + status + ".\r\n\r\n" +
                                "- Check the Ethernet cable is plugged in and the port's link light is on.\r\n" +
                                "- If this PC's network card still has no driver, put its .inf driver in a \"net-drivers\" folder next to " +
                                "DriveCloner.exe and rebuild the rescue ISO (or attach a disk with an installed Windows from this PC).\r\n" +
                                "- A USB-Ethernet adapter or phone USB tethering also works.";
            }
        }

        // Loads every network-class INF found under each folder into the running system. Returns how many loaded.
        private static int LoadNetInfs(Job j, List<string> stores)
        {
            int total = 0;
            foreach (string s in stores)
            {
                List<string> infs = NetworkInfsIn(s);
                j.Log("Found " + infs.Count + " network driver(s) in " + s);
                foreach (string inf in infs)
                    if (LoadDriverLive(j, inf)) { total++; j.Log("  loaded " + Path.GetFileName(inf)); }
            }
            return total;
        }

        // Polls until an adapter holds a real IPv4 lease or the timeout passes (DHCP can take several seconds after a
        // driver loads). Logs the final state. Returns true when the network is up.
        private static bool WaitForNetwork(Job j, int timeoutMs, out string status)
        {
            DateTime until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            bool up;
            while (true)
            {
                up = NetworkIsUp(out status);
                if (up || DateTime.UtcNow >= until) break;
                System.Threading.Thread.Sleep(2000);
            }
            j.Log((up ? "OK: " : "Not connected: ") + status);
            return up;
        }

        private bool driversAutoTried;
        // On launch inside WinPE, automatically borrow the booted machine's own NETWORK drivers so its NIC/WiFi works.
        // Network-only keeps this fast (storage controllers are already covered by WinPE's built-in drivers).
        private void AutoLoadDriversIfWinPe()
        {
            if (driversAutoTried) return;
            driversAutoTried = true;
            if (!WinPeBuilder.IsWinPe()) return;
            List<string> stores = WindowsDriverStores();
            string pack = null;
            try { pack = DriverPack.Find(); } catch (Exception) { }
            if (pack != null) { StartDriverPackAtBoot(pack, stores); return; }   // DriverPackBoot.cs
            if (stores.Count == 0 && BundledNetDriverDir() == null)
            {
                string st;
                if (NetworkIsUp(out st)) { AppendLog("Rescue mode: " + st + "."); return; }
                AppendLog("Rescue mode: no installed Windows was found on the disks to borrow drivers from, and no bundled " +
                          "\"net-drivers\" folder is in the ISO. If the network card is missing, use \"Load this PC's drivers now\" " +
                          "after attaching a disk, or put its driver in net-drivers next to DriveCloner.exe and rebuild the ISO.");
                return;
            }
            AppendLog(stores.Count > 0
                ? "Rescue mode: auto-loading this machine's NETWORK drivers from its installed Windows (fast)..."
                : "Rescue mode: no installed Windows attached - loading the bundled network drivers...");
            StartLoadNetworkDrivers(stores);
        }

        private void LoadDriversIntoPe()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            if (!WinPeBuilder.IsWinPe())
            {
                if (MessageBox.Show(this,
                    "This is meant for the rescue (WinPE) USB - it loads an installed Windows's drivers into the CURRENT environment.\r\n\r\n" +
                    "You appear to be on a normal Windows, where that would add another disk's drivers to this running system. Continue anyway?",
                    "DriveCloner - Load drivers", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }
            List<string> stores = WindowsDriverStores();
            if (stores.Count == 0)
            {
                if (BundledNetDriverDir() != null) { StartLoadNetworkDrivers(stores); return; }   // bundled net-drivers only
                Info("No installed Windows was found on the attached disks to take drivers from, and there is no " +
                     "\"net-drivers\" folder next to DriveCloner.exe.");
                return;
            }
            DialogResult r = MessageBox.Show(this,
                "Load only the NETWORK drivers (WiFi + Ethernet) from this PC's installed Windows?\r\n\r\n" +
                "Yes  =  network drivers only - fast, and usually all WinPE needs (storage drivers are built in).\r\n" +
                "No   =  ALL of this PC's drivers - slower, use only if a disk/controller isn't showing up.",
                "DriveCloner - Load drivers", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (r == DialogResult.Cancel) return;
            if (r == DialogResult.Yes) StartLoadNetworkDrivers(stores);
            else StartLoadDrivers(stores);
        }

        // Pick a fixed/removable drive with enough free space to build WinPE (PE copy + ISO).
        private string PickWorkRoot()
        {
            // Building WinPE (copype + mounting boot.wim) needs a local NTFS volume. exFAT/FAT sticks - above all the
            // Ventoy data partition, which often has the most free space - FAIL at the mount/stage step, so they are
            // never chosen. A fixed NTFS drive is strongly preferred over a removable NTFS one; among equals, most free.
            string best = null; long bestScore = -1;
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady) continue;
                    if (di.DriveType != DriveType.Fixed && di.DriveType != DriveType.Removable) continue;
                    if (!string.Equals(di.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)) continue;
                    long free = di.AvailableFreeSpace;
                    if (free < 3L * 1024 * 1024 * 1024) continue;
                    long score = free + (di.DriveType == DriveType.Fixed ? (1L << 52) : 0L);   // any fixed drive outranks any removable
                    if (score > bestScore) { bestScore = score; best = di.Name; }
                }
                catch (Exception) { }
            }
            return best;
        }

        private void StartBuildPe()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string exe = Application.ExecutablePath;
            if (!WinPeBuilder.AdkReady)
            {
                if (MessageBox.Show(this,
                    "Building the rescue ISO needs the Windows ADK + WinPE add-on (a one-time download of a couple of GB, installed silently). " +
                    "Download and install it now, then build the ISO?",
                    "DriveCloner - Build rescue ISO", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            }
            string outIso;
            using (SaveFileDialog dlg = Dlg.Save())
            {
                dlg.Title = "Save the DriveCloner rescue ISO as";
                dlg.Filter = "Bootable ISO (*.iso)|*.iso";
                dlg.FileName = "DriveClonerPE.iso";
                try { dlg.InitialDirectory = Path.GetDirectoryName(exe); } catch (Exception) { }
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                outIso = dlg.FileName;
            }
            bool incl = MessageBox.Show(this,
                "Also capture THIS PC's network drivers (WiFi + Ethernet) and bake them into the ISO?\r\n\r\n" +
                "This is small (tens of MB) and lets the rescue USB use this PC's network card - especially WiFi, which WinPE has no driver for. " +
                "Storage/disk drivers are already built into WinPE, so they are NOT captured; that keeps the ISO small and fast to boot.",
                "DriveCloner - Build rescue ISO", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
            bool wifi = MessageBox.Show(this,
                "Add EXPERIMENTAL WiFi support to the rescue environment?\r\n\r\n" +
                "WinPE has no WiFi by default. This copies this PC's WLAN files + WiFi driver so the app's \"Connect to WiFi\" button " +
                "can try to join a network (you pick the network and type the password when booted).\r\n\r\n" +
                "It is hardware-dependent and may not work on every machine - wired Ethernet or USB tethering is always reliable. Add it anyway?",
                "DriveCloner - Build rescue ISO (experimental WiFi)", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
            if (wifi) incl = true;   // WiFi needs this PC's NIC driver captured too
            string workRoot = PickWorkRoot();
            if (workRoot == null) { Info("Building WinPE needs a drive with at least ~3 GB free (plus room for the ADK on C:)."); return; }

            // WiFi works on every PC only if the WiFi stack matches the RESCUE's own build (the ADK's WinPE, 24H2 /
            // build 26100) - not the build of whichever PC builds the ISO. The source is the WinRE inside a Windows 11
            // 24H2 installation ISO; it is extracted once and kept next to DriveCloner.exe for all later builds.
            string wifiIso = null;
            if (wifi && !File.Exists(WinPeBuilder.AppWinRePath))
            {
                if (MessageBox.Show(this,
                    "For WiFi to work on EVERY PC, the rescue needs WiFi files of its own Windows build (Windows 11 24H2).\r\n\r\n" +
                    "Pick a Windows 11 24H2 installation ISO (from microsoft.com/software-download/windows11, or the Media Creation Tool). " +
                    "DriveCloner takes the WiFi-capable recovery image (WinRE) out of it once and keeps it in a \"WinRE\" folder next to the app.\r\n\r\n" +
                    "Pick the ISO now?  (No = build anyway with this PC's WiFi files, which usually do NOT load)",
                    "DriveCloner - WiFi source", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    using (OpenFileDialog d = Dlg.Open())
                    {
                        d.Title = "Choose a Windows 11 24H2 installation ISO";
                        d.Filter = "Windows ISO (*.iso)|*.iso";
                        if (d.ShowDialog(this) == DialogResult.OK) wifiIso = d.FileName;
                    }
                }
            }

            StartOp(delegate(Job j)
            {
                j.Begin("Building rescue ISO", 0);
                if (wifiIso != null)
                {
                    try { WinPeBuilder.ExtractWinReFromIso(j, wifiIso, WinPeBuilder.AppWinRePath, Path.Combine(workRoot, "DriveClonerPE")); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { j.Log("Could not take WinRE from the ISO (" + ex.Message.Split('\r')[0] + ") - continuing with the other WiFi sources."); }
                }
                string driversDir = null;
                string manual = Path.Combine(Path.GetDirectoryName(exe) ?? ".", "drivers");
                if (Directory.Exists(manual)) driversDir = manual;
                if (incl)
                {
                    string cap = Path.Combine(workRoot, "DriveClonerPE", "captured-drivers");
                    try { if (Directory.Exists(cap)) Directory.Delete(cap, true); } catch (Exception) { }
                    Directory.CreateDirectory(cap);
                    j.Log("Capturing this PC's NETWORK drivers only (WiFi + Ethernet) - storage drivers are already built into WinPE...");
                    StringBuilder o = new StringBuilder();
                    // Only the network-class (Net) driver packages are captured. That is what WinPE actually lacks (above all WiFi),
                    // and it keeps the image tiny and fast to boot. dism /online /export-driver has NO class filter and would dump
                    // every third-party driver (GPU, chipset, audio - gigabytes), so instead enumerate the driver store and copy just
                    // the Net-class packages: Get-WindowsDriver gives each package's folder in the DriverStore via OriginalFileName.
                    string capq = cap.Replace("'", "''");
                    int rc = Ps.Run(
                        "$dest = '" + capq + "'\r\n" +
                        "$n = 0\r\n" +
                        "Get-WindowsDriver -Online | Where-Object { $_.ClassName -eq 'Net' } | ForEach-Object {\r\n" +
                        "  $src = Split-Path $_.OriginalFileName -Parent\r\n" +
                        "  if (Test-Path -LiteralPath $src) {\r\n" +
                        "    $to = Join-Path $dest (Split-Path $src -Leaf)\r\n" +
                        "    Copy-Item -LiteralPath $src -Destination $to -Recurse -Force -ErrorAction SilentlyContinue\r\n" +
                        "    $n++\r\n" +
                        "    Write-Output ('  captured ' + $_.Driver + '  [' + $_.ProviderName + ']')\r\n" +
                        "  }\r\n" +
                        "}\r\n" +
                        "Write-Output ('NETDRV_COUNT=' + $n)\r\n",
                        null, 300000, o);
                    foreach (string line in o.ToString().Replace("\r", "").Split('\n'))
                        if (line.Trim().Length > 0) j.Log(line.TrimEnd());
                    int count = 0;
                    System.Text.RegularExpressions.Match mm =
                        System.Text.RegularExpressions.Regex.Match(o.ToString(), @"NETDRV_COUNT=(\d+)");
                    if (mm.Success) int.TryParse(mm.Groups[1].Value, out count);
                    if (count > 0) { j.Log("Captured " + count + " network driver package(s)."); driversDir = cap; }
                    else j.Log("No capturable network drivers were found (exit " + rc + ") - WinPE's built-in drivers will be used.");
                }
                WinPeBuilder.Build(j, exe, driversDir, outIso, workRoot, wifi);
                j.Summary = "Rescue ISO built:\r\n" + outIso + "\r\n\r\nAdd it to your Ventoy USB (step 2) and boot it - DriveCloner " +
                            "starts automatically and, on another machine, auto-loads that machine's drivers." +
                            (wifi ? "\r\n\r\nExperimental WiFi was added: in the rescue app use \"Connect to WiFi\". If it can't start, use a cable or USB tether." : "") +
                            (RemoteSettings.Load(RemoteAccess.FolderFor(exe)).Enabled
                                ? "\r\n\r\nRemote access is on: from another PC on the same network, open Boot USB > Remote access... to find the rescue PC " +
                                  "and see its screen or open its command line (check the build log above for any problem)." : "");
            });
        }

        // Exports THIS PC's third-party drivers into DriverPacks\<Manufacturer>\<Model>, where a later Restore finds them.
        private void SaveDriverPack()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            if (WinPeBuilder.IsWinPe()) { Info("Save a driver pack from the PC's normal Windows (the rescue environment only has generic drivers)."); return; }
            string make, model;
            DriverPacks.ThisModel(out make, out model);
            if (model.Length == 0) { Info("This PC does not report a model name, so a driver pack cannot be filed for it."); return; }
            string root;
            using (FolderBrowserDialog fb = new FolderBrowserDialog())
            {
                fb.Description = "Choose the DriverPacks folder (put it next to DriveCloner.exe, next to your images, or in the root of the IMAGES drive). " +
                                 "A subfolder \"" + DriverPacks.Safe(make) + "\\" + DriverPacks.Safe(model) + "\" is created in it.";
                fb.ShowNewFolderButton = true;
                try { Directory.CreateDirectory(DriverPacks.LocalRoot); fb.SelectedPath = DriverPacks.LocalRoot; } catch (Exception) { }
                if (fb.ShowDialog(this) != DialogResult.OK) return;
                root = fb.SelectedPath;
            }
            string dest = Path.Combine(root, DriverPacks.Safe(make), DriverPacks.Safe(model));
            StartOp(delegate(Job j)
            {
                j.ShowBytes = false;
                j.Begin("Saving the driver pack for " + model, 0);
                j.Note("Target", dest);
                Directory.CreateDirectory(dest);
                StringBuilder o = new StringBuilder();
                int rc = Proc.Run(Path.Combine(Environment.SystemDirectory, "dism.exe"), "/online /export-driver /destination:\"" + dest + "\"", j, null, o);
                if (rc != 0) throw new IOException("dism /export-driver failed (exit " + rc + "): " + Proc.Tail(o, 6));
                j.Summary = "The driver pack for \"" + make + " " + model + "\" was saved to\r\n" + dest + "\r\n\r\n" +
                            "With \"Deployment settings\" switched on, a Restore that runs ON a PC of this model injects it automatically. " +
                            "Keep the DriverPacks folder next to DriveCloner.exe, next to the images, or in the root of any drive.";
            });
        }

        private void ExportInventory()
        {
            string csv;
            using (SaveFileDialog dlg = Dlg.Save())
            {
                dlg.Title = "Inventory file - this PC is ADDED as a new row if the file exists";
                dlg.Filter = "CSV (*.csv)|*.csv";
                dlg.FileName = "DriveCloner-inventory.csv";
                dlg.OverwritePrompt = false;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                csv = dlg.FileName;
            }
            Cursor = Cursors.WaitCursor;
            try
            {
                string[] row = HardwareInventory.Collect();
                HardwareInventory.AppendTo(csv, row);
                StringBuilder sb = new StringBuilder("This PC was added to " + csv + ":\r\n");
                for (int i = 0; i < row.Length && i < HardwareInventory.Columns.Length; i++)
                    sb.Append("\r\n").Append(HardwareInventory.Columns[i]).Append(": ").Append(row[i]);
                AppendLog("Inventory row added to " + csv);
                Cursor = Cursors.Default;
                Info(sb.ToString());
            }
            catch (Exception ex) { Cursor = Cursors.Default; Info("The inventory could not be written:\r\n\r\n" + ex.Message); }
        }

        private void OpenImageLibrary()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string start = "";
            try { string cur = txtRsFile.Text.Trim().Trim('"'); if (cur.Length > 0) start = Path.GetDirectoryName(cur) ?? ""; } catch (Exception) { }
            using (ImageLibraryForm f = new ImageLibraryForm(start))
            {
                if (f.ShowDialog(this) != DialogResult.OK || f.SelectedPath == null) return;
                txtRsFile.Text = f.SelectedPath;
                UpdateRestoreMode(false);
                foreach (TabPage p in tabs.TabPages) if (p.Text == "Restore a backup") { tabs.SelectedTab = p; break; }
            }
        }

        private void UnlockBitLocker()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            ShowBitLockerUnlock(null);
        }

        // Puts a "DriveCloner Rescue" entry into this PC's own Windows boot menu (see BootMenu). One-time setup, removable.
        private void AddToBootMenu()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            if (WinPeBuilder.IsWinPe())
            {
                Info("You are already inside the DriveCloner rescue environment. Add the boot-menu entry from the PC's normal Windows.");
                return;
            }

            // 1. Which rescue image? Prefer the one left by the last "Build rescue ISO"; otherwise an ISO / boot.wim the user picks.
            string source = BootMenu.FindBuiltBootWim();
            if (source != null)
            {
                DialogResult r = MessageBox.Show(this,
                    "Use the rescue image from the last \"Build rescue ISO\"?\r\n\r\n" + source + "\r\n(built " +
                    File.GetLastWriteTime(source).ToString("g") + ")\r\n\r\n" +
                    "Yes - use it.\r\nNo - let me pick a DriveClonerPE.iso (or a boot.wim) myself.",
                    "DriveCloner - Add to boot menu", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (r == DialogResult.Cancel) return;
                if (r == DialogResult.No) source = null;
            }
            if (source == null)
            {
                using (OpenFileDialog dlg = Dlg.Open())
                {
                    dlg.Title = "Pick the DriveCloner rescue ISO (DriveClonerPE.iso) or its boot.wim";
                    dlg.Filter = "Rescue ISO or boot.wim (*.iso;*.wim)|*.iso;*.wim|All files (*.*)|*.*";
                    try { dlg.InitialDirectory = Path.GetDirectoryName(Application.ExecutablePath); } catch (Exception) { }
                    if (dlg.ShowDialog(this) != DialogResult.OK)
                    {
                        Info("No rescue image was chosen.\r\n\r\nIf you have not built one yet, press \"Build rescue ISO...\" first - " +
                             "then come back and press this button again.");
                        return;
                    }
                    source = dlg.FileName;
                }
            }
            if (!File.Exists(source)) { Info("That file was not found:\r\n" + source); return; }
            bool fromIso = string.Equals(Path.GetExtension(source), ".iso", StringComparison.OrdinalIgnoreCase);

            // 2. Where can it live? Never on a BitLocker-encrypted drive - the boot manager cannot read the image from there.
            long need;
            try { need = new FileInfo(source).Length * 2 + 600L * 1024 * 1024; }   // the image + room while the app is put into it
            catch (Exception ex) { Info("Could not read " + source + ":\r\n\r\n" + ex.Message); return; }
            HashSet<char> encrypted = BootMenu.EncryptedDrives();
            string why;
            string root = BootMenu.PickTargetDrive(need, encrypted, out why);
            if (root == null) { Info("DriveCloner cannot be added to this PC's boot menu:\r\n\r\n" + why); return; }
            string folder = Path.Combine(root, BootMenu.FolderName);
            char sysLetter = char.ToUpperInvariant(Environment.SystemDirectory[0]);

            string msg =
                "Add \"" + BootMenu.Description + "\" to this PC's startup menu?\r\n\r\n" +
                "  - The rescue image is copied to " + folder + " (about " + Util.Size(need / 2) + ") and the current DriveCloner is put into it.\r\n" +
                "  - A new entry is added to the Windows Boot Manager menu. Windows stays the default; the menu waits a few seconds at startup.\r\n" +
                "  - Picking the entry loads the rescue environment into memory from this disk - no USB needed.\r\n" +
                "  - \"Remove DriveCloner from boot menu\" undoes all of it.\r\n\r\n" +
                (encrypted.Count > 0
                    ? "BITLOCKER: this PC has an encrypted drive" + (encrypted.Contains(sysLetter) ? " (the Windows drive " + sysLetter + ":)" : "") +
                      ". Changing the boot menu can make Windows ask for the BitLocker RECOVERY KEY at the next start - make sure you have it " +
                      "(account.microsoft.com/devices/recoverykey) before you continue. Inside the rescue environment an encrypted drive stays " +
                      "locked: it can be imaged or cloned sector-by-sector, but its files cannot be read.\r\n\r\n"
                    : "") +
                "Continue?";
            if (MessageBox.Show(this, msg, "DriveCloner - Add to boot menu", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;

            string exe = Application.ExecutablePath;
            StartOp(delegate(Job j)
            {
                j.ShowBytes = false;
                j.Cancelable = false;   // half a boot entry is worse than waiting a minute
                BootMenu.State prev = BootMenu.Find();
                if (prev != null && !string.Equals(prev.Folder.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    BootMenu.Remove(j);   // an earlier setup on another drive
                Directory.CreateDirectory(folder);
                bool ok = false;
                try
                {
                    string wim = Path.Combine(folder, "boot.wim"), sdi = Path.Combine(folder, "boot.sdi");
                    j.Begin("Copying the rescue image to " + folder, 0);
                    if (fromIso)
                    {
                        if (File.Exists(sdi)) { File.SetAttributes(sdi, FileAttributes.Normal); File.Delete(sdi); }
                        BootMenu.ExtractFromIso(j, source, wim, sdi);
                    }
                    else
                    {
                        File.Copy(source, wim, true);
                        File.SetAttributes(wim, FileAttributes.Normal);
                    }
                    if (!fromIso || !File.Exists(sdi))
                    {
                        string s = BootMenu.ResolveSdi(source, BootMenu.IsUefi());
                        if (s == null)
                            throw new IOException("The RAM-disk helper file boot.sdi was not found (looked next to the image and in " +
                                                  Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\Boot\\DVD). Build the rescue ISO first.");
                        File.Copy(s, sdi, true);
                        File.SetAttributes(sdi, FileAttributes.Normal);
                    }
                    // A BitLocker-protected Windows drive: suspend protection for the next restart only, so the changed boot
                    // menu does not make Windows ask for the recovery key.
                    if (encrypted.Contains(sysLetter)) BitLocker.SuspendForOneBoot(j, sysLetter);
                    BootMenu.Add(j, folder, exe);
                    ok = true;
                    j.Summary =
                        "\"" + BootMenu.Description + "\" is now in this PC's boot menu.\r\n\r\n" +
                        "TO USE IT: choose Restart (not Shut down). When the \"Choose an operating system\" menu appears, pick \"" +
                        BootMenu.Description + "\". The rescue environment loads into memory (a minute or so) and DriveCloner starts by itself.\r\n" +
                        "If the menu does not appear: hold Shift while clicking Restart -> \"Use another operating system\".\r\n\r\n" +
                        "To get back to Windows: close DriveCloner and type  wpeutil reboot  (or just power off and on).\r\n\r\n" +
                        "After you update DriveCloner, press \"Add DriveCloner to this PC's boot menu\" again - it refreshes the copy inside the rescue image.\r\n" +
                        "To undo everything: \"Remove DriveCloner from boot menu\".\r\n\r\nFiles: " + folder;
                }
                finally
                {
                    if (!ok && !BootMenu.Installed())
                    {
                        // nothing in the boot menu points here - do not leave a half-set-up folder behind
                        try { WinPeBuilder.DiscardStaleMount(Path.Combine(folder, "mount")); Directory.Delete(folder, true); } catch (Exception) { }
                    }
                }
            });
        }

        // At startup (normal Windows only): look at this PC's "DriveCloner Rescue" boot-menu entry in the background and
        // offer to refresh it when it holds an older DriveCloner, or to repair / remove it when its files are gone.
        private void CheckBootMenuUpkeep()
        {
            if (WinPeBuilder.IsWinPe()) return;
            string exe = Application.ExecutablePath;
            Thread t = new Thread(delegate()
            {
                try
                {
                    bool broken;
                    string issue = BootMenu.Upkeep(exe, out broken);
                    if (issue == null) return;
                    BeginInvoke((MethodInvoker)delegate
                    {
                        try
                        {
                            AppendLog(issue + " (Boot USB tab: \"Add DriveCloner to this PC's boot menu\" refreshes it, \"Remove...\" removes it.)");
                            if (job != null) return;   // something is already running (never interrupt it with a question)
                            if (broken)
                            {
                                DialogResult r = MessageBox.Show(this, issue + "\r\n\r\nYes - set it up again now.\r\nNo - remove the entry from the boot menu.\r\nCancel - leave it.",
                                    "DriveCloner - boot menu entry", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
                                if (r == DialogResult.Yes) AddToBootMenu();
                                else if (r == DialogResult.No) RemoveFromBootMenu();
                            }
                            else if (MessageBox.Show(this, issue + "\r\n\r\nRefresh it now, so the rescue environment has this version's features and fixes?",
                                         "DriveCloner - boot menu entry", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                                AddToBootMenu();
                        }
                        catch (Exception) { }
                    });
                }
                catch (Exception) { }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void RemoveFromBootMenu()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            if (WinPeBuilder.IsWinPe()) { Info("Remove the boot-menu entry from the PC's normal Windows, not from the rescue environment."); return; }
            if (!BootMenu.Installed() && BootMenu.Find() == null) { Info("DriveCloner is not in this PC's boot menu - there is nothing to remove."); return; }
            if (MessageBox.Show(this,
                    "Remove \"" + BootMenu.Description + "\" from this PC's boot menu and delete its files?\r\n\r\n" +
                    "Windows itself is not touched. You can add it again at any time.",
                    "DriveCloner - Remove from boot menu", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            StartOp(delegate(Job j)
            {
                j.ShowBytes = false;
                j.Cancelable = false;
                int n = BootMenu.Remove(j);
                j.Summary = n > 0
                    ? "\"" + BootMenu.Description + "\" was removed from this PC's boot menu and its files were deleted."
                    : "There was no \"" + BootMenu.Description + "\" entry in the boot menu; the leftover files were cleaned up.";
            });
        }

        private TabPage BuildVmTab()
        {
            TabPage page = new TabPage("Image from a VM");
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;

            rbVmHyperV.Text = "Hyper-V virtual machine";
            rbVmHyperV.Checked = true;
            rbVmHyperV.SetBounds(12, 6, 220, 22);
            rbVmHyperV.CheckedChanged += delegate { UpdateVmMode(); };

            rbVmFile.Text = "A virtual disk file (.vhdx / .vhd) from any VM program";
            rbVmFile.SetBounds(240, 6, 494, 22);
            if (WinPeBuilder.IsWinPe())
            {
                // The rescue USB has no Hyper-V (listing VMs there only hangs on PowerShell): start on the disk-file mode.
                rbVmHyperV.Checked = false;
                rbVmFile.Checked = true;
                rbVmHyperV.Enabled = false;
            }

            cbVm.DropDownStyle = ComboBoxStyle.DropDownList;
            cbVm.SetBounds(12, 32, 600, 24);
            cbVm.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cbVm.SelectedIndexChanged += delegate { SuggestVmOut(); };

            btnVmRefresh.Text = "Refresh";
            btnVmRefresh.SetBounds(620, 30, 114, 27);
            btnVmRefresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnVmRefresh.Click += delegate { LoadVms(true); };

            txtVmFile.SetBounds(12, 32, 600, 23);
            txtVmFile.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            txtVmFile.Leave += delegate { SuggestVmOut(); };

            btnVmFileBrowse.Text = "Browse...";
            btnVmFileBrowse.SetBounds(620, 30, 114, 27);
            btnVmFileBrowse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnVmFileBrowse.Click += delegate { BrowseVmFile(); };

            chkVmSysprep.Text = "Run Sysprep in the VM first (generalize: needed to put this Windows on other PCs)";
            chkVmSysprep.Checked = true;
            chkVmSysprep.SetBounds(12, 62, 722, 22);
            chkVmSysprep.CheckedChanged += delegate { UpdateVmMode(); };

            lblVmUser.Text = "VM admin user:";
            lblVmUser.SetBounds(30, 91, 96, 18);
            txtVmUser.SetBounds(128, 88, 170, 23);
            txtVmUser.Text = "Administrator";

            lblVmPass.Text = "Password:";
            lblVmPass.SetBounds(312, 91, 64, 18);
            txtVmPass.SetBounds(378, 88, 170, 23);
            txtVmPass.UseSystemPasswordChar = true;

            chkVmSysprepQuiet.Text = "Run Sysprep silently";
            chkVmSysprepQuiet.Checked = true;   // matches the old behaviour; untick to let Sysprep show its window/errors in the VM
            chkVmSysprepQuiet.SetBounds(560, 90, 174, 22);

            chkVmCheckpoint.Text = "Checkpoint first";
            chkVmCheckpoint.Checked = true;
            chkVmCheckpoint.SetBounds(30, 114, 112, 22);
            chkVmCheckpoint.CheckedChanged += delegate { UpdateVmMode(); };

            Label lblVmCpName = new Label();
            lblVmCpName.Text = "name:";
            lblVmCpName.SetBounds(146, 116, 40, 18);
            txtVmCheckpointName.SetBounds(188, 112, 160, 23);   // blank = auto name "Before Sysprep (DriveCloner) <date>"

            chkVmFixApps.Text = "Fix Sysprep-blocking Store apps automatically (needed to generalize)";
            chkVmFixApps.Checked = true;
            chkVmFixApps.SetBounds(356, 114, 378, 22);
            chkVmFixApps.CheckedChanged += delegate { UpdateVmMode(); };

            lblVmInfo.SetBounds(12, 140, 722, 36);
            lblVmInfo.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            lblVmInfo.ForeColor = Theme.Sub;

            Label l2 = new Label();
            l2.Text = "Save to:";
            l2.SetBounds(12, 185, 60, 18);
            txtVmOut.SetBounds(74, 182, 558, 23);
            txtVmOut.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            btnVmOutBrowse.Text = "Browse...";
            btnVmOutBrowse.SetBounds(640, 180, 94, 27);
            btnVmOutBrowse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnVmOutBrowse.Click += delegate { BrowseVmOut(); };

            chkVmSmall.Text = "Make the file as small as possible (slower)";
            chkVmSmall.SetBounds(12, 220, 270, 22);

            chkVmReSysprep.Text = "Already Sysprepped? Clear the marker and Sysprep again";
            chkVmReSysprep.Checked = false;   // off by default: a VM that really is generalized is left as-is
            chkVmReSysprep.SetBounds(12, 250, 350, 22);

            // Keep the blocking apps: provision them for all users instead of removing them (best effort - any that
            // Windows refuses to provision are still removed, so generalize can succeed).
            chkVmKeepApps.Text = "Keep those apps: install them for all users (removes only ones that fail)";
            chkVmKeepApps.Checked = false;
            chkVmKeepApps.SetBounds(370, 250, 364, 22);

            Button btnVmSysprep = new FluentButton();
            btnVmSysprep.Text = "Sysprep state";
            btnVmSysprep.SetBounds(322, 216, 120, 30);
            btnVmSysprep.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnVmSysprep.Click += delegate
            {
                if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
                string dp;
                if (!TryGetVmOrFileDisk(out dp, "check its sysprep state")) return;
                StartOp(delegate(Job j) { InspectImageWork(j, dp, false); });
            };

            Button btnExtractUsers = new FluentButton();
            btnExtractUsers.Text = "Extract Users";
            btnExtractUsers.SetBounds(448, 216, 130, 30);
            btnExtractUsers.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnExtractUsers.Click += delegate
            {
                if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
                string dp;
                if (!TryGetVmOrFileDisk(out dp, "read its accounts")) return;
                StartOp(delegate(Job j) { InspectImageWork(j, dp, true); });
            };

            btnVmStart.SetBounds(584, 216, 150, 30);
            btnVmStart.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnVmStart.Click += delegate { StartVmCapture(); };

            page.Controls.AddRange(new Control[] { rbVmHyperV, rbVmFile, cbVm, btnVmRefresh, txtVmFile, btnVmFileBrowse, chkVmSysprep,
                                                   lblVmUser, txtVmUser, lblVmPass, txtVmPass, chkVmSysprepQuiet, chkVmCheckpoint, lblVmCpName, txtVmCheckpointName, chkVmFixApps, lblVmInfo, l2, txtVmOut,
                                                   btnVmOutBrowse, chkVmSmall, chkVmReSysprep, chkVmKeepApps, btnVmSysprep, btnExtractUsers, btnVmStart });
            UpdateVmMode();
            return page;
        }

        private void UpdateVmMode()
        {
            bool hv = rbVmHyperV.Checked;
            bool sysprep = hv && chkVmSysprep.Checked;
            cbVm.Visible = hv;
            btnVmRefresh.Visible = hv;
            txtVmFile.Visible = !hv;
            btnVmFileBrowse.Visible = !hv;
            chkVmSysprep.Enabled = hv;
            lblVmUser.Enabled = txtVmUser.Enabled = lblVmPass.Enabled = txtVmPass.Enabled = chkVmCheckpoint.Enabled = chkVmFixApps.Enabled = chkVmSysprepQuiet.Enabled = chkVmReSysprep.Enabled = sysprep;
            txtVmCheckpointName.Enabled = sysprep && chkVmCheckpoint.Checked;
            chkVmKeepApps.Enabled = sysprep && chkVmFixApps.Checked;
            btnVmStart.Text = sysprep ? "Sysprep and save" : "Save as WIM";
            lblVmInfo.Text = !hv
                ? "Run Sysprep inside that VM yourself (sysprep /generalize /oobe /shutdown) and let it shut down. Then pick its disk " +
                  "file here: its Windows is saved into a .wim, and the file itself is never changed."
                : sysprep
                    ? "The VM is started if needed, Sysprep runs inside it and shuts it down, then its Windows is saved into a .wim. " +
                      "Put that onto a real drive with the \"Restore a backup\" tab."
                    : "The VM must be shut down. Its Windows is saved into a .wim as it is - without Sysprep, use it only to restore " +
                      "this same Windows, not to set up other PCs.";
            if (hv && !vmsLoaded && tabs.SelectedTab != null && tabs.SelectedTab.Text == "Image from a VM") LoadVms(false);
            SuggestVmOut();
        }

        private void LoadVms(bool complain)
        {
            string keep = cbVm.SelectedItem == null ? null : ((VmInfo)cbVm.SelectedItem).Name;
            cbVm.Items.Clear();
            try
            {
                Cursor = Cursors.WaitCursor;
                foreach (VmInfo v in HyperV.List())
                {
                    int at = cbVm.Items.Add(v);
                    if (v.Name == keep) cbVm.SelectedIndex = at;
                }
                vmsLoaded = true;
                if (cbVm.SelectedIndex < 0 && cbVm.Items.Count > 0) cbVm.SelectedIndex = 0;
                if (cbVm.Items.Count == 0 && complain) Info("Hyper-V has no virtual machines on this PC.");
            }
            catch (Exception ex)
            {
                vmsLoaded = true;
                AppendLog("Could not list the Hyper-V VMs: " + ex.Message.Split('\r')[0]);
                if (complain) Info("Could not list the Hyper-V virtual machines. Is Hyper-V turned on?\r\n\r\n" + ex.Message +
                                   "\r\n\r\nFor another VM program, choose \"A virtual disk file\".");
            }
            finally
            {
                Cursor = Cursors.Default;
            }
        }

        private void BrowseVmFile()
        {
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Choose the VM's virtual disk";
                dlg.Filter = "Virtual disks (*.vhdx;*.vhd;*.avhdx)|*.vhdx;*.vhd;*.avhdx|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                txtVmFile.Text = dlg.FileName;
            }
            SuggestVmOut();
        }

        private string VmSourceName()
        {
            if (rbVmHyperV.Checked)
            {
                VmInfo v = cbVm.SelectedItem as VmInfo;
                return v == null ? null : v.Name;
            }
            string f = txtVmFile.Text.Trim().Trim('"');
            try { return f.Length == 0 ? null : Path.GetFileNameWithoutExtension(f); }
            catch (Exception) { return null; }
        }

        private void SuggestVmOut()
        {
            string current = txtVmOut.Text.Trim();
            if (current.Length > 0 && current != vmOutSuggested) return;
            string name = VmSourceName();
            string folder = name == null ? null : SuggestedFolder(new DiskInfo());
            string path = folder == null ? "" : Path.Combine(folder, SafeName(name) + "-" +
                          DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".wim");
            for (int i = 2; path.Length > 0 && File.Exists(path) && i < 100; i++)
                path = Path.Combine(folder, SafeName(name) + "-" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) +
                                    "-" + i.ToString(CultureInfo.InvariantCulture) + ".wim");
            vmOutSuggested = path;
            txtVmOut.Text = path;
        }

        private void BrowseVmOut()
        {
            using (SaveFileDialog dlg = Dlg.Save())
            {
                dlg.Title = "Save the Windows image as";
                dlg.Filter = "Windows image (*.wim)|*.wim";
                dlg.DefaultExt = "wim";
                dlg.OverwritePrompt = false;
                try
                {
                    string current = txtVmOut.Text.Trim();
                    if (current.Length > 0)
                    {
                        string folder = Path.GetDirectoryName(current);
                        if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder)) dlg.InitialDirectory = folder;
                        dlg.FileName = Path.GetFileName(current);
                    }
                }
                catch (Exception) { }
                if (dlg.ShowDialog(this) == DialogResult.OK) txtVmOut.Text = dlg.FileName;
            }
        }

        private void StartVmCapture()
        {
            bool hv = rbVmHyperV.Checked;
            bool sysprep = hv && chkVmSysprep.Checked;
            VmInfo vm = cbVm.SelectedItem as VmInfo;
            string file = txtVmFile.Text.Trim().Trim('"');
            if (hv && vm == null) { Info("Pick the virtual machine first (press Refresh if the list is empty)."); return; }
            if (hv && vm.DiskPath.Length == 0) { Info("That VM has no virtual disk."); return; }
            if (!hv)
            {
                if (file.Length == 0 || !File.Exists(file)) { Info("Choose the VM's disk file first (Browse...)."); return; }
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext != ".vhdx" && ext != ".vhd" && ext != ".avhdx")
                {
                    Info("Windows can only open .vhdx and .vhd disks. VirtualBox and VMware can convert their disks to .vhd " +
                         "(for example: VBoxManage clonemedium disk.vdi disk.vhd --format VHD).");
                    return;
                }
            }

            string path = txtVmOut.Text.Trim().Trim('"');
            if (path.Length == 0) { Info("Choose where to save the .wim (Browse...)."); return; }
            try { path = Path.GetFullPath(path); }
            catch (Exception) { Info("That file name is not valid."); return; }
            if (Path.GetExtension(path).Length == 0) path += ".wim";
            if (txtVmOut.Text.Trim() == vmOutSuggested) vmOutSuggested = path;
            txtVmOut.Text = path;
            if (!EnsureFolder(path)) return;
            if (File.Exists(path) && MessageBox.Show(this, Path.GetFileName(path) + " already exists and will be replaced.", "DriveCloner",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

            string user = txtVmUser.Text.Trim(), password = txtVmPass.Text;
            bool checkpoint = chkVmCheckpoint.Checked;
            string checkpointNameInput = checkpoint ? txtVmCheckpointName.Text.Trim() : null;
            if (sysprep)
            {
                string msg = "If VM \"" + vm.Name + "\" is NOT already generalized, Sysprep runs inside it - it removes what makes that " +
                    "Windows unique (computer name, security IDs, activation) and shuts the VM down, then it is saved. If it is ALREADY " +
                    "sysprepped, Sysprep is skipped and it is just saved as-is.\r\n\r\n" +
                    (checkpoint ? "A checkpoint is taken first (only if Sysprep actually runs), so you can put the VM back as it was."
                                : "No checkpoint is taken - if Sysprep runs, that cannot be undone.") +
                    "\r\n\r\nWith a VM admin user + password, DriveCloner signs in and runs Sysprep. Leave them BLANK and it instead sets the " +
                    "VM to auto-logon and Sysprep ITSELF at boot (works best when the account is the built-in Administrator). " +
                    "Either way it is skipped if the VM is already generalized." +
                    "\r\n\r\nContinue?";
                if (MessageBox.Show(this, msg, "DriveCloner - Sysprep", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }
            else if (hv)
            {
                string state;
                try { state = HyperV.State(vm.Name); }
                catch (Exception ex) { Info(ex.Message); return; }
                if (!VmStateIsOff(state))
                {
                    Info("VM \"" + vm.Name + "\" is " + state + ". Shut it down first (in Windows inside the VM, or Hyper-V Manager - Shut Down), " +
                         "or tick \"Run Sysprep in the VM first\", which shuts it down by itself.");
                    return;
                }
            }

            string vmName = hv ? vm.Name : null;
            string disk = hv ? null : Path.GetFullPath(file);
            bool smallest = chkVmSmall.Checked;
            bool fixApps = sysprep && chkVmFixApps.Checked;
            txtVmPass.Text = "";
            bool quiet = chkVmSysprepQuiet.Checked;
            bool reSysprep = sysprep && chkVmReSysprep.Checked;
            bool keepApps = fixApps && chkVmKeepApps.Checked;
            StartOp(delegate(Job j) { CaptureVmWork(j, vmName, disk, sysprep, user, password, checkpoint, path, smallest, fixApps, quiet, reSysprep, checkpointNameInput, keepApps); });
        }

        // Reads the accounts (and sysprep/deployment state) from a VM or image DISK file - offline, from its hives.
        private void InspectImageWork(Job job, string imagePath, bool includeUsers)
        {
            job.Cancelable = false;
            job.ShowBytes = false;
            string ext = Path.GetExtension(imagePath).ToLowerInvariant();
            string tag = Guid.NewGuid().ToString("N").Substring(0, 8);

            // Fast path (no mount) for flat images only. .vhdx AND .avhdx (checkpoint/differencing) must be mounted.
            if (ext != ".vhdx" && ext != ".avhdx")
            {
                Directory.CreateDirectory(OpenedFolder);
                string outDir = Path.Combine(OpenedFolder, "vmusers-" + tag);
                string samFile = null, sysFile = null;
                try
                {
                    job.Begin((includeUsers ? "Reading accounts from " : "Checking sysprep state of ") + Path.GetFileName(imagePath), 0);
                    job.Log("Reading hives directly from the image (nothing is mounted; the file is not changed)...");
                    ImageHiveReader.ExtractHives(imagePath, outDir, out samFile, out sysFile);
                    List<SamAccount> users = includeUsers ? HiveHashExtractor.ListUsers(samFile) : null;
                    ReportImageUsers(job, imagePath, users, null, sysFile, false, includeUsers);
                }
                finally
                {
                    try { if (samFile != null) File.Delete(samFile); } catch (Exception) { }
                    try { if (sysFile != null) File.Delete(sysFile); } catch (Exception) { }
                    try { if (Directory.Exists(outDir)) Directory.Delete(outDir, true); } catch (Exception) { }
                }
                return;
            }

            // .vhdx: attach through a throwaway child (or a plain copy if sparse/compressed) and read from the mounted root.
            Directory.CreateDirectory(OpenedFolder);
            string child = null, tempVhd = null, attachPath = null;
            bool mountableInPlace = false;
            try { FileAttributes a = File.GetAttributes(imagePath); mountableInPlace = (a & (FileAttributes.SparseFile | FileAttributes.Compressed | FileAttributes.Encrypted)) == 0; }
            catch (Exception) { }

            try
            {
                // The attach is inside the try so a failed attach still removes the throwaway child / temp copy below.
                if (mountableInPlace)
                {
                    child = Path.Combine(OpenedFolder, "vmusers-" + tag + ".vhdx");
                    job.Begin("Opening " + Path.GetFileName(imagePath), 0);
                    job.Log("Attaching " + imagePath + " through a throwaway child disk (the original file is not changed)...");
                    attachPath = child;
                    DiskPart.AttachThroughChild(imagePath, child);
                }
                else
                {
                    attachPath = CopyToPlainVhdAndAttach(job, imagePath, ext, tag, out tempVhd);
                }

                DiskInfo vd = null;
                for (int i = 0; i < 15 && vd == null; i++)
                {
                    Thread.Sleep(1000);
                    foreach (DiskInfo d in Inventory.List())
                        if (string.Equals(d.Location, attachPath, StringComparison.OrdinalIgnoreCase)) { vd = d; break; }
                }
                if (vd == null) throw new IOException("Windows attached the VM disk, but it did not show up as a drive.");
                if (vd.IsOffline) { job.Log("Bringing the attached disk online..."); DiskPart.Online(vd.Number); }

                string root = null;
                for (int i = 0; i < 8 && root == null; i++) { root = FindConfigRoot(vd.Number); if (root == null) Thread.Sleep(1000); }
                if (root == null)
                {
                    DiskInfo now = Inventory.Find(vd.Number);
                    PartInfo biggest = null;
                    if (now != null) foreach (PartInfo p in now.Parts) if (p.Letter == '\0' && (biggest == null || p.Size > biggest.Size)) biggest = p;
                    if (biggest != null)
                    {
                        try { Ps.Must("Add-PartitionAccessPath -DiskNumber " + vd.Number + " -PartitionNumber " + biggest.Number + " -AssignDriveLetter", null, 60000, "Could not assign a drive letter to the VM disk's partition."); }
                        catch (Exception ex) { job.Log(ex.Message.Split('\r')[0]); }
                        for (int i = 0; i < 5 && root == null; i++) { Thread.Sleep(1000); root = FindConfigRoot(vd.Number); }
                    }
                }
                if (root == null)
                    throw new IOException("No readable Windows installation (\\Windows\\System32\\config\\SAM) was found in " +
                        Path.GetFileName(imagePath) + ". If the volume is BitLocker-encrypted, unlock it first.");

                string sw = Path.Combine(root, "Windows", "System32", "config", "SOFTWARE");
                string sy = Path.Combine(root, "Windows", "System32", "config", "SYSTEM");
                bool tagPresent = File.Exists(Path.Combine(root, "Windows", "System32", "Sysprep", "Sysprep_succeeded.tag"));
                job.Log((includeUsers ? "Reading accounts from " : "Checking sysprep state of ") + Path.GetFileName(imagePath) + " (opened as " + root.Substring(0, 2) + ")...");
                List<UserAccountInfo> users = includeUsers ? GetOfflineUsers(root) : null;
                ReportImageUsersFromRoot(job, imagePath, users, sw, sy, tagPresent, includeUsers);
            }
            finally
            {
                if (attachPath != null && File.Exists(attachPath))
                {
                    try { DiskPart.Detach(attachPath); } catch (Exception ex) { job.Log("Could not detach the VM disk: " + ex.Message.Split('\r')[0]); }
                }
                if (child != null) { try { File.Delete(child); } catch (Exception) { } }
                if (tempVhd != null) { try { File.Delete(tempVhd); } catch (Exception) { } }
            }
        }

        private void ReportImageUsers(Job job, string imagePath, List<SamAccount> users, string softwareFile, string sysFile, bool tagPresent, bool includeUsers)
        {
            StringBuilder sb = new StringBuilder();
            if (includeUsers && users != null)
            {
                sb.Append("Accounts in ").Append(Path.GetFileName(imagePath)).Append(":\r\n\r\n");
                job.Log("=== Users & Admins in " + Path.GetFileName(imagePath) + " ===");
                foreach (SamAccount a in users)
                {
                    string line = a.Name + "  (RID " + a.Rid + ")" + (a.BuiltinAdmin ? "  [built-in Administrator]" : "") + (a.Disabled ? "  [disabled]" : "");
                    sb.Append(line).Append("\r\n"); job.Log("  " + line);
                }
                sb.Append("\r\nDeployment state: ");
            }
            else sb.Append("Deployment / sysprep state of ").Append(Path.GetFileName(imagePath)).Append(":\r\n\r\n");
            OfflineLogin.SysprepInfo si = OfflineLogin.ReadSysprep(job, softwareFile, sysFile, tagPresent);
            sb.Append(si.Summary);
            job.Log("Deployment state: " + si.Summary.Replace("\r\n", "  "));
            job.Summary = sb.ToString();
        }

        private void ReportImageUsersFromRoot(Job job, string imagePath, List<UserAccountInfo> users, string softwarePath, string systemPath, bool tagPresent, bool includeUsers)
        {
            StringBuilder sb = new StringBuilder();
            if (includeUsers && users != null)
            {
                sb.Append("Accounts in ").Append(Path.GetFileName(imagePath)).Append(":\r\n\r\n");
                job.Log("=== Users & Admins in " + Path.GetFileName(imagePath) + " ===");
                foreach (UserAccountInfo u in users) { sb.Append(u.ToString()).Append("\r\n"); job.Log("  " + u.ToString()); }
                sb.Append("\r\nDeployment state: ");
            }
            else sb.Append("Deployment / sysprep state of ").Append(Path.GetFileName(imagePath)).Append(":\r\n\r\n");
            OfflineLogin.SysprepInfo si = OfflineLogin.ReadSysprep(job, softwarePath, systemPath, tagPresent);
            sb.Append(si.Summary);
            job.Log("Deployment state: " + si.Summary.Replace("\r\n", "  "));
            job.Summary = sb.ToString();
        }

        // Robust "is this VM state Off" (tolerates warning noise in the state output).
        private static bool VmStateIsOff(string state)
        {
            if (string.IsNullOrEmpty(state)) return false;
            foreach (string line in state.Replace("\r", "").Split('\n'))
                if (line.Trim().Equals("Off", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Resolves the disk to inspect for the VM tab (Hyper-V VM must be OFF, or the browsed disk file).
        private bool TryGetVmOrFileDisk(out string diskPath, string action)
        {
            diskPath = null;
            if (rbVmHyperV.Checked)
            {
                VmInfo vm = cbVm.SelectedItem as VmInfo;
                if (vm == null) { Info("Pick a VM first (click Refresh if the list is empty)."); return false; }
                string state;
                try { state = HyperV.State(vm.Name); }
                catch (Exception ex) { Info(ex.Message); return false; }
                if (!VmStateIsOff(state))
                {
                    string shown = "";
                    foreach (string line in (state ?? "").Replace("\r", "").Split('\n')) if (line.Trim().Length > 0) shown = line.Trim();
                    Info("VM \"" + vm.Name + "\" is \"" + (shown.Length > 0 ? shown : "(unknown)") + "\", not Off.\r\n\r\n" +
                         "To " + action + ", the VM must be fully SHUT DOWN (\"Shut Down\" or \"Turn Off\" in Hyper-V Manager). " +
                         "A SAVED or PAUSED VM still locks its disk - shut it down and try again.");
                    return false;
                }
                // Ask Hyper-V for the CURRENT disk: the cached list entry is stale after a checkpoint (the VM then runs on a new .avhdx).
                try { diskPath = HyperV.BootDiskPath(vm.Name); }
                catch (Exception ex) { Info(ex.Message); return false; }
                if (string.IsNullOrEmpty(diskPath) || !File.Exists(diskPath))
                { Info("Could not find that VM's disk file" + (string.IsNullOrEmpty(diskPath) ? "." : ":\r\n" + diskPath)); return false; }
            }
            else
            {
                diskPath = txtVmFile.Text.Trim().Trim('"');
                if (diskPath.Length == 0 || !File.Exists(diskPath)) { Info("Choose the VM disk file first (Browse...)."); return false; }
            }
            return true;
        }

        // Mounts a VM/image disk read-only and reports whether its Windows is generalized (sysprepped). null = couldn't tell.
        private static bool? IsDiskGeneralized(Job job, string diskPath)
        {
            if (string.IsNullOrEmpty(diskPath) || !File.Exists(diskPath)) return null;
            HashSet<string> before = new HashSet<string>();
            foreach (DiskInfo d in Inventory.List()) before.Add(d.Identity);
            try { DiskPart.AttachReadOnly(diskPath); }
            catch (Exception) { return null; }
            try
            {
                DiskInfo vd = null;
                for (int i = 0; i < 12 && vd == null; i++)
                {
                    Thread.Sleep(1000);
                    foreach (DiskInfo d in Inventory.List())
                    {
                        if (string.Equals(d.Location, diskPath, StringComparison.OrdinalIgnoreCase)) { vd = d; break; }
                        if (vd == null && !before.Contains(d.Identity) && d.Bus.StartsWith("Virtual", StringComparison.Ordinal)) vd = d;
                    }
                }
                if (vd == null || vd.IsOffline) return null;
                string root = null;
                for (int i = 0; i < 8 && root == null; i++)
                {
                    DiskInfo now = Inventory.Find(vd.Number);
                    if (now != null) foreach (PartInfo p in now.Parts) if (p.Letter != '\0' && HasWindowsFolder(p.Letter)) { root = p.Letter + ":\\"; break; }
                    if (root == null) Thread.Sleep(1000);
                }
                if (root == null) return null;
                string sw = Path.Combine(root, "Windows", "System32", "config", "SOFTWARE");
                string sy = Path.Combine(root, "Windows", "System32", "config", "SYSTEM");
                OfflineLogin.SysprepInfo si = OfflineLogin.ReadSysprep(job, File.Exists(sw) ? sw : null, File.Exists(sy) ? sy : null, false);
                return si.Read ? (bool?)si.Sysprepped : null;
            }
            finally
            {
                try { DiskPart.Detach(diskPath); }
                catch (Exception ex)
                {
                    if (job != null) job.Log("WARNING: could not detach the VM disk " + diskPath + " (" + ex.Message.Split('\r')[0] +
                                             "). The VM cannot start until it is detached (Disk Management -> Detach VHD, or reboot).");
                }
            }
        }

        // Mounts a VM disk READ-WRITE, finds its Windows root, runs the action, then detaches (edits persist to the disk file).
        private static void WithVmDiskRW(Job job, string diskPath, Action<string> act)
        {
            if (string.IsNullOrEmpty(diskPath) || !File.Exists(diskPath))
                throw new IOException("Could not find the VM's disk file: " + (diskPath ?? "(none)"));
            HashSet<string> before = new HashSet<string>();
            foreach (DiskInfo d in Inventory.List()) before.Add(d.Identity);
            DiskPart.Attach(diskPath);   // read-write, in place
            try
            {
                DiskInfo vd = null;
                for (int i = 0; i < 15 && vd == null; i++)
                {
                    Thread.Sleep(1000);
                    foreach (DiskInfo d in Inventory.List())
                    {
                        if (string.Equals(d.Location, diskPath, StringComparison.OrdinalIgnoreCase)) { vd = d; break; }
                        if (vd == null && !before.Contains(d.Identity) && d.Bus.StartsWith("Virtual", StringComparison.Ordinal)) vd = d;
                    }
                }
                if (vd == null) throw new IOException("The VM disk was attached but did not show up as a drive.");
                if (vd.IsOffline) DiskPart.Online(vd.Number);
                string root = null;
                for (int i = 0; i < 8 && root == null; i++)
                {
                    DiskInfo now = Inventory.Find(vd.Number);
                    if (now != null) foreach (PartInfo p in now.Parts) if (p.Letter != '\0' && HasWindowsFolder(p.Letter)) { root = p.Letter + ":\\"; break; }
                    if (root == null) Thread.Sleep(1000);
                }
                if (root == null) throw new IOException("No Windows installation was found on the VM disk.");
                act(root);
            }
            finally
            {
                try { DiskPart.Detach(diskPath); }
                catch (Exception ex)
                {
                    if (job != null) job.Log("WARNING: could not detach the VM disk " + diskPath + " (" + ex.Message.Split('\r')[0] +
                                             "). The VM cannot start until it is detached (Disk Management -> Detach VHD, or reboot).");
                }
            }
        }

        // Set the VM to auto-logon + Sysprep itself at boot (no password). Also enables the account if it is disabled.
        private static void InjectBootSysprep(Job job, string diskPath, string autoUser)
        {
            WithVmDiskRW(job, diskPath, delegate(string root)
            {
                try
                {
                    string samPath = Path.Combine(root, "Windows", "System32", "config", "SAM");
                    foreach (SamAccount a in HiveHashExtractor.ListUsers(samPath))
                        if (string.Equals(a.Name, autoUser, StringComparison.OrdinalIgnoreCase) && a.Disabled)
                        {
                            HiveHashExtractor.SetEnabled(samPath, a.Rid, true);
                            if (job != null) job.Log("Enabled the auto-logon account '" + autoUser + "' (it was disabled).");
                        }
                }
                catch (Exception ex)
                {
                    if (job != null) job.Log("Note: could not check/enable the auto-logon account '" + autoUser + "' in the VM's SAM (" +
                                             ex.Message.Split('\r')[0] + "). If that account is disabled, the auto-logon will not happen.");
                }
                OfflineLogin.SetupBootSysprep(job, root, autoUser);
            });
        }

        private static void CleanupBootSysprep(Job job, string diskPath)
        {
            WithVmDiskRW(job, diskPath, delegate(string root) { OfflineLogin.ClearBootSysprep(job, root); });
        }

        private static void CaptureVmWork(Job job, string vm, string disk, bool sysprep, string user, string password, bool checkpoint,
                                          string wimPath, bool smallest, bool fixApps, bool quiet, bool reSysprep, string checkpointNameInput, bool keepApps)
        {
            job.ShowBytes = false;
            string checkpointName = null;
            bool runSysprep = sysprep;
            if (vm != null && sysprep && !reSysprep)
            {
                // Already generalized? Then skip Sysprep and just save it as-is (the VM must be Off to peek its disk).
                // Skipped when reSysprep is set - there the VM is booted and its marker cleared so Sysprep runs again.
                try
                {
                    if (VmStateIsOff(HyperV.State(vm)))
                    {
                        string dp = HyperV.BootDiskPath(vm);
                        if (!string.IsNullOrEmpty(dp) && IsDiskGeneralized(job, dp) == true)
                        {
                            job.Log("The VM is already sysprepped (generalized) - skipping Sysprep; saving it as-is.");
                            runSysprep = false;
                        }
                    }
                }
                catch (Exception) { }
            }
            if (vm != null && runSysprep)
            {
                if (checkpoint)
                {
                    job.Begin("Taking a checkpoint of the VM", 0);
                    // Use the name the user typed; if they left it blank, fall back to the auto name.
                    checkpointName = !string.IsNullOrEmpty(checkpointNameInput)
                        ? checkpointNameInput
                        : "Before Sysprep (DriveCloner) " + DateTime.Now.ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture);
                    HyperV.Checkpoint(vm, checkpointName);
                    job.Log("Checkpoint \"" + checkpointName + "\" taken - apply it in Hyper-V Manager to put the VM back as it was.");
                }
                job.ThrowIfCancelled();
                bool haveCreds = !string.IsNullOrEmpty(user) && !string.IsNullOrEmpty(password);
                if (!haveCreds)
                {
                    // No password given: set the VM to auto-logon and Sysprep itself at boot (no credentials needed).
                    string autoUser = string.IsNullOrEmpty(user) ? "Administrator" : user;
                    // The VM must be fully OFF to edit its disk safely and to auto-logon cleanly.
                    if (!VmStateIsOff(HyperV.State(vm)))
                        throw new IOException("To Sysprep VM \"" + vm + "\" without a password, it must be fully SHUT DOWN first " +
                            "(a Saved/Paused/Running VM can't be prepared safely). Shut it down, or type the admin password so DriveCloner can sign in.");

                    job.Begin("Preparing the VM to Sysprep itself", 0);
                    job.Log("No VM password given - setting auto-logon (" + autoUser + ") + a one-time Sysprep task on the VM's disk...");
                    InjectBootSysprep(job, HyperV.BootDiskPath(vm), autoUser);

                    bool cleaned = false;
                    try
                    {
                        job.Begin("Starting the VM so it Syspreps itself", 0);
                        HyperV.Start(vm);
                        job.Log("The VM auto-signs in and runs Sysprep, then shuts itself down (usually 2 to 15 minutes).");
                        Stopwatch aw = Stopwatch.StartNew();
                        while (true)
                        {
                            for (int i = 0; i < 15; i++) { job.ThrowIfCancelled(); Thread.Sleep(1000); }
                            string st = ""; try { st = HyperV.State(vm); } catch (Exception) { }
                            if (VmStateIsOff(st)) break;
                            if (aw.Elapsed.TotalMinutes > 60)
                                throw new IOException("The VM did not Sysprep and shut down within an hour. The auto-logon account must be an " +
                                    "ENABLED admin with a BLANK password (ideally the built-in Administrator). Open the VM to see what happened." +
                                    (checkpointName != null ? "\r\n\r\nTo put it back: apply checkpoint \"" + checkpointName + "\"." : ""));
                        }
                    }
                    finally
                    {
                        // ALWAYS remove the auto-logon + one-time Sysprep task - on success, cancel, timeout or error - so it is never left
                        // armed on the VM or baked into the captured image. Turn the VM off first if it is still running.
                        try { if (!VmStateIsOff(HyperV.State(vm))) HyperV.Stop(vm); } catch (Exception) { }
                        try { CleanupBootSysprep(job, HyperV.BootDiskPath(vm)); cleaned = true; }
                        catch (Exception ex) { job.Log("WARNING: could not remove the auto-logon helper: " + ex.Message.Split('\r')[0]); }
                    }
                    if (!cleaned)
                        throw new IOException("Sysprep ran, but the temporary auto-logon + one-time Sysprep task could NOT be removed from the VM. " +
                            "Do NOT deploy this image - open the VM and delete the RunOnce value \"!DriveClonerSysprep\" and the Winlogon " +
                            "AutoAdminLogon/DefaultPassword values, or it will auto-logon and re-Sysprep. Then capture again.");

                    bool? gen = null;
                    try { gen = IsDiskGeneralized(job, HyperV.BootDiskPath(vm)); } catch (Exception) { }
                    if (gen == false)
                        throw new IOException("The VM shut down but did NOT end up generalized - Sysprep likely did not run. The auto-logon " +
                            "account must be an ENABLED admin with a blank password (ideally the built-in Administrator). " +
                            (checkpointName != null ? "Apply checkpoint \"" + checkpointName + "\" to restore the VM, then " : "Then ") +
                            "try again with the VM's admin user name and password entered.");
                    job.Log("The VM Sysprepped itself and is off.");
                }
                else
                {
                job.Begin("Starting the VM and signing in", 0);
                job.Log("Signing in to VM \"" + vm + "\" as " + user + "...");
                HyperV.StartAndSignIn(vm, user, password);
                job.ThrowIfCancelled();

                // Already Sysprepped (generalized) while the VM is running? Then don't Sysprep it again - that would
                // re-run generalize on an image that is already generalized. Shut the VM down and capture it as-is,
                // UNLESS the user ticked "clear the marker and Sysprep again" (reSysprep), meaning the reported state
                // is stale/wrong: then clear the marker inside the VM so Sysprep can run.
                job.Begin("Checking whether the VM is already Sysprepped", 0);
                string liveState = HyperV.LiveImageState(vm, user, password);
                bool alreadyGen = liveState != null && liveState.ToUpperInvariant().Contains("GENERALIZE");
                if (alreadyGen && !reSysprep)
                {
                    job.Log("The VM is already Sysprepped (generalized) - ImageState=" + liveState +
                            ". Skipping Sysprep; shutting the VM down and saving it as-is. " +
                            "(Tick \"clear the (stale) marker and Sysprep again\" if that state is wrong and you want to re-run Sysprep.)");
                    runSysprep = false;
                    job.Begin("Shutting the VM down", 0);
                    try { if (!VmStateIsOff(HyperV.State(vm))) HyperV.Stop(vm); } catch (Exception) { }
                    Stopwatch offw = Stopwatch.StartNew();
                    while (true)
                    {
                        string st = ""; try { st = HyperV.State(vm); } catch (Exception) { }
                        if (VmStateIsOff(st)) break;
                        if (offw.Elapsed.TotalMinutes > 10)
                            throw new IOException("The VM is already Sysprepped but did not shut down within 10 minutes. " +
                                "Shut it down yourself, then capture again.");
                        for (int i = 0; i < 5; i++) { job.ThrowIfCancelled(); Thread.Sleep(1000); }
                    }
                    job.Log("The VM is off.");
                }
                else
                {
                if (alreadyGen && reSysprep)
                {
                    job.Begin("Clearing the stale Sysprep marker", 0);
                    job.Log("The VM reports already generalized (ImageState=" + liveState +
                            "), but \"clear the marker\" is ticked - resetting ImageState/GeneralizationState and deleting " +
                            "Sysprep_succeeded.tag so Sysprep can run again...");
                    job.Log("   " + HyperV.ClearSysprepMarker(vm, user, password));
                }
                else if (liveState != null) job.Log("Not generalized yet (ImageState=" + liveState + ") - running Sysprep.");

                // Pre-check: the usual causes of a failed Sysprep, reported BEFORE the long wait (advisory - it does not block).
                job.Begin("Checking the VM for things that make Sysprep fail", 0);
                List<string> risks = HyperV.SysprepPrecheck(vm, user, password);
                bool bitlockerOn = false;
                foreach (string r in risks)
                    if (r.StartsWith("BITLOCKER", StringComparison.OrdinalIgnoreCase)) bitlockerOn = true;
                if (risks.Count == 0) job.Log("Sysprep pre-check: nothing suspicious found.");
                else
                {
                    job.Log("Sysprep pre-check found " + risks.Count + " thing(s) that often make Sysprep fail:");
                    List<string> appNames = new List<string>();
                    int shown = 0;
                    foreach (string r in risks)
                    {
                        // Collect EVERY blocking app (only the log is capped) - stopping here left apps past the cap unfixed.
                        if (r.StartsWith("APPX ", StringComparison.Ordinal)) appNames.Add(r.Substring(5).Trim());
                        if (shown == 25) job.Log("   ... and " + (risks.Count - 25) + " more");
                        if (shown++ >= 25) continue;
                        job.Log(r.StartsWith("APPX ", StringComparison.Ordinal)
                            ? "   Store app installed for one user only: " + r.Substring(5) +
                              (!fixApps ? "   (fix: Get-AppxPackage " + r.Substring(5) + " | Remove-AppxPackage)"
                               : keepApps ? "   (will be provisioned for all users; removed only if that fails)"
                               : "   (will be removed so Sysprep can generalize)")
                            : "   " + r.Substring(r.IndexOf(' ') + 1));
                    }

                    List<string> toRemove = appNames;
                    if (fixApps && keepApps && appNames.Count > 0)
                    {
                        job.Begin("Provisioning " + appNames.Count + " Sysprep-blocking app(s) for all users", 0);
                        List<string> failed = new List<string>();
                        List<string> kept = new List<string>();
                        foreach (string line in HyperV.ProvisionBlockingAppx(vm, user, password, appNames))
                        {
                            job.Log("   " + line);
                            if (line.StartsWith("OK ", StringComparison.Ordinal)) kept.Add(line.Substring(3).Trim());
                        }
                        // Anything NOT confirmed provisioned (refused, or the whole call failed) would still block
                        // Sysprep, so it falls back to removal.
                        foreach (string n in appNames)
                            if (!kept.Contains(n)) failed.Add(n);
                        job.Log("Kept " + (appNames.Count - failed.Count) + " of " + appNames.Count + " blocking app(s) by provisioning them for all users." +
                                (failed.Count > 0 ? " " + failed.Count + " could not be provisioned and will be removed instead so Sysprep can generalize." : ""));
                        toRemove = failed;
                    }

                    if (fixApps && toRemove.Count > 0)
                    {
                        job.Begin("Removing " + toRemove.Count + " Sysprep-blocking app(s)", 0);
                        int okCount = 0;
                        foreach (string line in HyperV.RemoveBlockingAppx(vm, user, password, toRemove))
                        {
                            job.Log("   " + line);
                            if (line.StartsWith("OK ", StringComparison.Ordinal)) okCount++;
                        }
                        job.Log("Removed " + okCount + " of " + toRemove.Count + " blocking app(s)." +
                                (okCount < toRemove.Count ? " Any that failed may still block Sysprep." :
                                 " Sysprep should no longer be blocked by Store apps.") +
                                " (A removed language pack can be re-added after deployment.)");
                    }
                    else if (!fixApps)
                        job.Log("Sysprep is started anyway; if it fails, remove the apps above inside the VM and try again.");
                }
                job.ThrowIfCancelled();

                // Hard block: BitLocker protection ON on the OS drive makes Sysprep /generalize fail, and forcing it can
                // leave the image in IMAGE_STATE_UNDEPLOYABLE (the failure we hit before). Stop now with clear guidance
                // instead of starting a Sysprep that is going to fail.
                if (bitlockerOn)
                    throw new IOException("Sysprep cannot run: BitLocker protection is ON on the VM's Windows drive. " +
                        "Sysprep /generalize refuses to run on a protected drive, and forcing it can leave the image " +
                        "UNDEPLOYABLE. Inside the VM, turn protection off - run  manage-bde -off C:  and wait for it to " +
                        "reach 0% (or  Disable-BitLocker -MountPoint C: ) - then capture again. " +
                        "(Tip: if the drive must stay encrypted, Sysprep it first, then re-enable BitLocker after deployment.)");

                // Collision guard: if a Sysprep is already running in the VM (e.g. one started by hand), do not launch a
                // second one on top of it - that collision is what can drive the generalize into UNDEPLOYABLE. Let the one
                // already in progress finish; the wait loop below monitors it to shutdown just the same.
                job.Begin("Sysprep is running in the VM", 0);
                bool? already = HyperV.SysprepRunning(vm, user, password);
                if (already == true)
                    job.Log("A Sysprep is ALREADY running in the VM - not starting another one. Waiting for the one in progress to finish.");
                else
                {
                    HyperV.StartSysprep(vm, user, password, quiet);
                    job.Log("Sysprep started in the VM. It shuts the VM down when it has finished - usually within 2 to 15 minutes.");
                }

                Stopwatch watch = Stopwatch.StartNew();
                int notRunning = 0, idle = 0;
                while (true)
                {
                    for (int i = 0; i < 15; i++) { job.ThrowIfCancelled(); Thread.Sleep(1000); }
                    string state = "";
                    try { state = HyperV.State(vm); } catch (Exception) { }
                    if (VmStateIsOff(state)) break;
                    if (watch.Elapsed.TotalMinutes > 60)
                        throw new IOException("Sysprep has not shut the VM down after an hour. Look inside the VM to see what it is doing." +
                            (checkpointName != null ? "\r\n\r\nTo put the VM back: apply checkpoint \"" + checkpointName + "\"." : ""));
                    if (watch.Elapsed.TotalSeconds < 60) continue;

                    // Stuck-detector that needs NO sign-in into the VM: a VM that is generalizing is busy, so if it sits
                    // near 0% CPU for several minutes without shutting down, Sysprep has almost certainly failed and is
                    // just sitting there. (The sign-in-based check below misses this when the VM's session is torn down.)
                    int cpu = HyperV.CpuUsage(vm);
                    if (cpu >= 0 && cpu <= 1) idle++; else if (cpu > 1) idle = 0;
                    if (idle == 8) job.Log("Sysprep looks idle (near 0% CPU). Still watching - will report a failure if it stays idle.");
                    if (idle >= 20)   // ~5 minutes near 0% CPU while still running
                    {
                        string errs = HyperV.SysprepErrors(vm, user, password);
                        throw new IOException("Sysprep appears stuck: the VM has sat near 0% CPU for about 5 minutes without " +
                            "shutting down, so Sysprep most likely failed (it is probably waiting on an error you cannot see " +
                            "from here).\r\n\r\n" +
                            (errs.Length > 0 ? "Its error log ends with:\r\n\r\n" + Ps.LastLines(errs, 8) + "\r\n\r\n" : "") +
                            "The usual cause is a Store app installed for one user only (e.g. an Edge component or a language " +
                            "pack) that Sysprep cannot remove. Remove it inside the VM, reboot, and try again." +
                            (checkpointName != null ? "\r\n\r\nTo put the VM back: apply checkpoint \"" + checkpointName + "\"." : ""));
                    }

                    bool? running = HyperV.SysprepRunning(vm, user, password);
                    if (running == false) notRunning++; else notRunning = 0;
                    if (notRunning >= 2)
                    {
                        string errors = HyperV.SysprepErrors(vm, user, password);
                        throw new IOException("Sysprep stopped without shutting the VM down, so it failed. Its error log in the VM " +
                            "(C:\\Windows\\System32\\Sysprep\\Panther\\setuperr.log) ends with:\r\n\r\n" +
                            (errors.Length > 0 ? Ps.LastLines(errors, 8) : "(could not be read)") +
                            "\r\n\r\nA common cause is a Store app installed for one user only: remove it in the VM " +
                            "(Get-AppxPackage <name> | Remove-AppxPackage) and try again." +
                            (checkpointName != null ? "\r\n\r\nTo put the VM back: apply checkpoint \"" + checkpointName + "\"." : ""));
                    }
                }
                job.Log("Sysprep finished and the VM is off.");
                }
                }
            }
            if (vm != null)
            {
                disk = HyperV.BootDiskPath(vm);
                if (disk.Length == 0) throw new IOException("VM \"" + vm + "\" has no virtual disk.");
            }

            string name = (vm ?? Path.GetFileNameWithoutExtension(disk)) + (sysprep ? ", generalized" : "") + ", " +
                          DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            CaptureVirtualDisk(job, disk, wimPath, name, smallest);

            string folder = Path.GetDirectoryName(wimPath);
            bool kit = RestoreKit.Write(folder);
            StringBuilder sum = new StringBuilder("The Windows from " + (vm != null ? "VM \"" + vm + "\"" : Path.GetFileName(disk)) +
                " was saved to\r\n" + wimPath + "  (" + Util.Size(new FileInfo(wimPath).Length) + ")");
            sum.Append("\r\n\r\nTo put it onto a drive: the \"Restore a backup\" tab.");
            if (kit) sum.Append(" To do it from the boot menu, see \"" + RestoreKit.ReadmeName + "\" in the same folder.");
            if (sysprep)
                sum.Append("\r\n\r\nThe VM is generalized now: its next start runs first-time setup." +
                           (checkpointName != null ? " To put it back as it was, apply checkpoint \"" + checkpointName + "\"." : ""));
            job.Summary = sum.ToString();
        }

        // Runs AFTER the .wim is fully written and safe (never inside a delete-on-cancel scope). Asks the user whether to
        // create the optional .sha256 verification checksum; OK = create it, Cancel = skip. Either way the image is kept.
        // The checksum is only used for the "Verify a backup" feature and the fast pre-restore size check - the restore
        // and the WinPE/rescue environment do NOT need it (DISM's embedded /CheckIntegrity covers integrity on apply).
        private static void MaybeWriteChecksum(Job job, string wimPath)
        {
            if (job == null || !File.Exists(wimPath)) return;
            bool want = true;
            if (job.AskYesNo != null)
                want = job.AskYesNo("Create verification checksum?",
                    "The image was saved to:\r\n" + wimPath + "\r\n\r\n" +
                    "Create a .sha256 verification checksum now?\r\n" +
                    "It re-reads the whole file (can take a few minutes) and lets DriveCloner detect later corruption and " +
                    "check a copy is complete before a restore.\r\n\r\n" +
                    "OK = create it        Cancel = skip\r\n" +
                    "(The image is already saved and fully restorable either way - the restore does not need this file.)");
            if (!want)
            {
                job.Log("Checksum skipped at your request. The image is saved and restorable; you can create the .sha256 later " +
                        "with \"Create checksum\" on the Tools tab.");
                return;
            }
            try { ImageHash.HashAndWriteSidecar(job, wimPath); }
            catch (OperationCanceledException)
            {
                job.Log("Checksum cancelled. The image is saved and restorable; create the .sha256 later with \"Create checksum\" if you want it.");
            }
        }

        private static void CaptureVirtualDisk(Job job, string disk, string wimPath, string name, bool smallest)
        {
            job.Begin("Opening the virtual disk", 0);
            HashSet<string> before = new HashSet<string>();
            foreach (DiskInfo d in Inventory.List()) before.Add(d.Identity);
            job.Log("Opening " + disk + " (read-only)...");
            DiskPart.AttachReadOnly(disk);
            bool complete = false;
            try
            {
                DiskInfo vd = null;
                for (int i = 0; i < 15 && vd == null; i++)
                {
                    Thread.Sleep(1000);
                    foreach (DiskInfo d in Inventory.List())
                    {
                        if (string.Equals(d.Location, disk, StringComparison.OrdinalIgnoreCase)) { vd = d; break; }
                        if (vd == null && !before.Contains(d.Identity) && d.Bus.StartsWith("Virtual", StringComparison.Ordinal)) vd = d;
                    }
                }
                if (vd == null) throw new IOException("Windows opened the virtual disk, but it did not show up as a drive.");
                if (vd.IsOffline)
                    throw new IOException("Windows keeps the virtual disk offline, because it has the same disk ID as a drive of this PC. " +
                                          "Disconnect that drive (or capture the VM from inside it) and try again.");

                string root = null;
                for (int i = 0; i < 10 && root == null; i++)
                {
                    DiskInfo now = Inventory.Find(vd.Number);
                    if (now != null)
                        foreach (PartInfo p in now.Parts)
                            if (p.Letter != '\0' && HasWindowsFolder(p.Letter)) { root = p.Letter + ":\\"; break; }
                    if (root == null) Thread.Sleep(1000);
                }
                if (root == null)
                {
                    DiskInfo now = Inventory.Find(vd.Number);
                    PartInfo biggest = null;
                    if (now != null)
                        foreach (PartInfo p in now.Parts)
                            if (p.Letter == '\0' && (biggest == null || p.Size > biggest.Size)) biggest = p;
                    if (biggest != null)
                    {
                        try
                        {
                            Ps.Must("Add-PartitionAccessPath -DiskNumber " + vd.Number + " -PartitionNumber " + biggest.Number + " -AssignDriveLetter",
                                    null, 60000, "Could not give the VM's Windows partition a drive letter.");
                        }
                        catch (Exception ex) { job.Log(ex.Message.Split('\r')[0]); }
                        Thread.Sleep(2000);
                        now = Inventory.Find(vd.Number);
                        if (now != null)
                            foreach (PartInfo p in now.Parts)
                                if (p.Letter != '\0' && HasWindowsFolder(p.Letter)) { root = p.Letter + ":\\"; break; }
                    }
                }
                if (root == null) throw new IOException("No Windows installation was found on " + Path.GetFileName(disk) + ".");

                job.Log("Windows found on the virtual disk (opened as " + root.Substring(0, 2) + "). Saving it into " + wimPath + "...");
                if (File.Exists(wimPath)) File.Delete(wimPath);
                Wim.Capture(job, root, wimPath, name, smallest, false);   // sidecar handled after, so Cancel can't delete the .wim
                complete = true;
            }
            finally
            {
                try { DiskPart.Detach(disk); }
                catch (Exception ex) { job.Log("Could not close the virtual disk: " + ex.Message.Split('\r')[0]); }
                if (!complete)
                {
                    try { File.Delete(wimPath); } catch (Exception) { }
                }
            }
            // The .wim is complete and safe now. Offer the optional checksum (skip/cancel cannot delete the image).
            MaybeWriteChecksum(job, wimPath);
        }

        private void UpdateIsoSpace()
        {
            DiskInfo d = cbVt.SelectedItem as DiskInfo;
            if (d == null || d.Identity == isoSpaceFor) return;
            isoSpaceFor = d.Identity;
            long gb = d.Size / 1073741824L;
            if (gb < 24)
            {
                chkImagesPart.Checked = false;
                return;
            }
            long suggested = gb >= 200 ? 32 : (gb >= 100 ? 24 : (gb >= 48 ? 16 : 8));
            decimal max = Math.Max(4, gb - 8);
            nudIsoGb.Maximum = max;
            nudIsoGb.Value = Math.Min(max, Math.Max(4, suggested));
            chkImagesPart.Checked = true;
        }

        // ---------------------------------------------------------------- drive list

        private void RefreshDisks(bool quiet)
        {
            string src = Identity(cbSrc), dst = Identity(cbDst), vt = Identity(cbVt), bk = Identity(cbBkDrive), rs = Identity(cbRsDrive);
            List<DiskInfo> disks;
            try
            {
                Cursor = Cursors.WaitCursor;
                disks = Inventory.List();
            }
            catch (Exception ex)
            {
                Cursor = Cursors.Default;
                if (!quiet) AppendLog("Could not list the drives: " + ex.Message);
                return;
            }
            Cursor = Cursors.Default;

            StringBuilder signature = new StringBuilder();
            foreach (DiskInfo d in disks) signature.Append(d).Append('\n');
            bool changed = signature.ToString() != lastDriveSignature;
            if (quiet && !changed) return;
            lastDriveSignature = signature.ToString();

            DiskInfo arrived = null;
            if (knownDisks != null)
                foreach (DiskInfo d in disks)
                    if (!knownDisks.Contains(d.Identity)) arrived = d;
            knownDisks = new HashSet<string>();
            foreach (DiskInfo d in disks) knownDisks.Add(d.Identity);
            bool pickArrived = arrived != null && arrived.Parts.Count > 0;
            if (pickArrived)
            {
                src = arrived.Identity;
                bk = arrived.Identity;
            }

            cbSrc.Items.Clear();
            cbDst.Items.Clear();
            cbVt.Items.Clear();
            foreach (DiskInfo d in disks)
            {
                cbSrc.Items.Add(d);
                if (!d.HostsWindows)
                {
                    cbDst.Items.Add(d);
                    cbVt.Items.Add(d);
                }
            }
            Reselect(cbSrc, src);
            Reselect(cbDst, dst);
            Reselect(cbVt, vt);
            allDisks = disks;
            home.SetDisks(disks);
            FillBackupDrives(bk);
            FillRestoreDrives(rs);
            RefreshRecoveryDrives();
            UpdateInfo();
            AppendLog((quiet ? "Drives changed - list updated: " : "Found ") + disks.Count + " drive(s).");
            if (pickArrived)
                AppendLog("New drive: " + arrived + " - picked as the drive to back up and to copy from.");
            else if (arrived != null)
                AppendLog("New drive: " + arrived + " - it is blank, so it was not picked as a drive to back up or copy from.");
            if (cbDst.Items.Count == 0)
                AppendLog("No drive can be used as a destination yet - plug in the drive you want to copy to.");
        }

        private static string Identity(ComboBox cb)
        {
            DiskInfo d = cb.SelectedItem as DiskInfo;
            return d == null ? null : d.Identity;
        }

        private static void Reselect(ComboBox cb, string identity)
        {
            if (identity == null) return;
            for (int i = 0; i < cb.Items.Count; i++)
            {
                if (((DiskInfo)cb.Items[i]).Identity == identity)
                {
                    cb.SelectedIndex = i;
                    return;
                }
            }
        }

        private void UpdateInfo()
        {
            DiskInfo s = cbSrc.SelectedItem as DiskInfo;
            DiskInfo d = cbDst.SelectedItem as DiskInfo;
            lblInfo.ForeColor = Theme.Text;
            if (s == null || d == null)
            {
                lblInfo.Text = "Pick the drive to copy from and the drive to copy to.";
                return;
            }
            if (s.Number == d.Number)
            {
                lblInfo.ForeColor = Theme.Bad;
                lblInfo.Text = "Source and destination are the same drive - pick two different drives.";
                return;
            }
            if (d.Size < s.Size)
            {
                lblInfo.ForeColor = Theme.Bad;
                lblInfo.Text = "The destination (" + Util.Size(d.Size) + ") is smaller than the source (" + Util.Size(s.Size) +
                               "). A whole-drive copy needs a destination at least as big as the source.";
                return;
            }
            string text = "All " + Util.Size(s.Size) + " of disk " + s.Number + " will be copied over disk " + d.Number + ".";
            if (d.Size > s.Size)
                text += " The extra " + Util.Size(d.Size - s.Size) + " on the destination is added to the last partition when that is possible.";
            if (s.HostsWindows)
                text += " The source is the Windows drive this PC is running from, so it is copied from a snapshot (shadow copy).";
            lblInfo.Text = text;
        }

        // ---------------------------------------------------------------- clone

        private bool PickedPair(out DiskInfo src, out DiskInfo dst)
        {
            src = cbSrc.SelectedItem as DiskInfo;
            dst = cbDst.SelectedItem as DiskInfo;
            if (src == null || dst == null) { Info("Pick both a source and a destination drive first."); return false; }
            if (src.Number == dst.Number) { Info("Source and destination must be two different drives."); return false; }
            if (dst.HostsWindows) { Info("That is the drive Windows is running from - it cannot be the destination."); return false; }
            if (dst.Size < src.Size)
            {
                Info("The destination (" + Util.Size(dst.Size) + ") is smaller than the source (" + Util.Size(src.Size) +
                     "). Use a destination that is at least as big.");
                return false;
            }
            if (src.SectorSize > 0 && dst.SectorSize > 0 && src.SectorSize != dst.SectorSize)
            {
                Info("These two drives use different sector sizes (" + src.SectorSize + " and " + dst.SectorSize +
                     " bytes). A sector-by-sector copy between them would not be readable or bootable, so it is not allowed.");
                return false;
            }
            return true;
        }

        private void StartTest()
        {
            DiskInfo src, dst;
            if (!PickedPair(out src, out dst)) return;
            bool verify = chkVerify.Checked;
            StartOp(delegate(Job j) { TestWork(j, src, dst, verify); });
        }

        private void StartClone()
        {
            DiskInfo src, dst;
            if (!PickedPair(out src, out dst)) return;
            if (!BitLockerGate(src, false)) return;

            string details =
                "FROM:  " + src + "\r\n\r\n" +
                "TO:      " + dst + "\r\n\r\n" +
                "Everything on the TO drive - all partitions and files - will be permanently replaced by a copy of the FROM drive." +
                (src.HostsWindows
                    ? "\r\n\r\nThe FROM drive is in use by Windows right now, so it is copied from a snapshot (shadow copy) taken when the " +
                      "copy starts. The copy shows the drive at that one moment - like a PC that lost power just then: it boots fine, " +
                      "and programs that were in the middle of saving recover the way they do after a power cut."
                    : "");
            if (!DiskGate.Confirm(this, dst, "Disk " + dst.Number + " will be completely erased.", details, null)) return;
            if (!HealthGate(src, dst, chkSkipBad)) return;   // failing source / target? (DiskHealthForm.cs)

            bool verify = chkVerify.Checked;
            bool skipBad = chkSkipBad.Checked;
            StartOp(delegate(Job j)
            {
                j.Note("Source", "Disk " + src.Number + " - " + src.Name + " - SN " + src.Serial + " - " + Util.Size(src.Size));
                j.Note("Target", "Disk " + dst.Number + " - " + dst.Name + " - SN " + dst.Serial + " - " + Util.Size(dst.Size));
                j.Note("Verify", verify ? "read-back verify requested" : "no read-back verify");
                CloneWork(j, src, dst, verify, skipBad);
            });
        }

        private static void CheckUnchanged(DiskInfo picked, string role)
        {
            DiskInfo now = Inventory.Find(picked.Number);
            if (now == null || now.Identity != picked.Identity)
                throw new InvalidOperationException("The " + role + " drive changed or was unplugged after you picked it. " +
                    "Nothing was erased. Pick the drives again.");
            if (role != "source" && now.HostsWindows)
                throw new InvalidOperationException("The " + role + " is the drive Windows is running from. Nothing was erased.");
        }

        private const string BadSourceAdvice = "\r\n\r\nThe source drive has a damaged area. Tick \"Keep going if the source has " +
            "unreadable sectors\" and start again to copy everything that can still be read.";

        private static long PreflightSource(DiskInfo src, bool skipBad)
        {
            using (DeviceIO input = new DeviceIO(src.Number, false))
            {
                long length = input.Length;
                byte[] probe = new byte[1024 * 1024];
                int n = (int)Math.Min((long)probe.Length, length);
                try
                {
                    if (input.Read(0, probe, n) != n)
                        throw new IOException("Read failed: the start of the source drive could not be read.");
                    if (length > n && input.Read(length - n, probe, n) != n)
                        throw new IOException("Read failed: the end of the source drive could not be read.");
                }
                catch (DeviceGoneException) { throw; }
                catch (IOException ex)
                {
                    if (!skipBad) throw new IOException(ex.Message + " Nothing was changed." + BadSourceAdvice);
                }
                return length;
            }
        }

        private static void PreflightDest(DiskInfo dst, long length)
        {
            using (DeviceIO output = new DeviceIO(dst.Number, true))
            {
                if (output.Length < length)
                    throw new IOException("The destination (" + Util.Size(output.Length) + ") is smaller than what has to be written (" +
                        Util.Size(length) + "). Nothing was erased.");
            }
        }

        private static long Preflight(DiskInfo src, DiskInfo dst, bool skipBad)
        {
            CheckUnchanged(src, "source");
            CheckUnchanged(dst, "destination");
            long length = PreflightSource(src, skipBad);
            PreflightDest(dst, length);
            return length;
        }

        private static DeviceIO OpenForWriting(int diskNumber)
        {
            for (int attempt = 1; ; attempt++)
            {
                try { return new DeviceIO(diskNumber, true); }
                catch (IOException)
                {
                    if (attempt >= 5) throw;
                    Thread.Sleep(1000);
                }
            }
        }

        private static void TestWork(Job job, DiskInfo src, DiskInfo dst, bool verify)
        {
            job.Begin("Checking both drives", 0);
            long length = Preflight(src, dst, false);
            job.Log("Both drives opened. Source: " + Util.Size(length) + ". The destination can be opened for writing and is big enough.");

            const int chunksPerSample = 16;
            long chunk = CopyEngine.Chunk;
            long[] starts = { 0, (length / 2 / chunk) * chunk, ((length - chunksPerSample * chunk) / chunk) * chunk };
            long read = 0;
            Stopwatch watch = new Stopwatch();
            job.Begin("Measuring how fast the source reads", 3 * chunksPerSample * chunk);
            using (DeviceIO input = new DeviceIO(src.Number, false))
            {
                byte[] buffer = new byte[CopyEngine.Chunk];
                foreach (long start in starts)
                {
                    if (start < 0) continue;
                    for (int i = 0; i < chunksPerSample; i++)
                    {
                        job.ThrowIfCancelled();
                        long pos = start + i * chunk;
                        if (pos + chunk > length) break;
                        watch.Start();
                        if (input.Read(pos, buffer, CopyEngine.Chunk) != CopyEngine.Chunk)
                            throw new IOException("Read failed: the source returned less data than expected at byte " + pos + "." + BadSourceAdvice);
                        watch.Stop();
                        read += chunk;
                        job.Add(chunk);
                    }
                }
            }

            StringBuilder sum = new StringBuilder("Test passed - nothing was changed on either drive.\r\n\r\n" +
                "Disk " + src.Number + " can be read and disk " + dst.Number + " can be opened for writing.");
            double seconds = watch.Elapsed.TotalSeconds;
            if (read > 0 && seconds > 0.05)
            {
                double speed = read / seconds;
                double estimate = length / speed * (verify ? 2 : 1);
                sum.Append("\r\n\r\nThe source reads at about ").Append(Util.Size((long)speed)).Append("/s, so cloning all ")
                   .Append(Util.Size(length)).Append(verify ? " and checking the copy" : "").Append(" should take roughly ")
                   .Append(Util.Duration(estimate)).Append(" - longer if the destination drive is slower.");
            }
            job.Summary = sum.ToString();
        }

        private static void WriteDisk(Job job, IBlockIO input, long length, DiskInfo dst, bool verify, bool skipBad,
                                      string sourceName, string readAdvice)
        {
            WriteDisk(job, input, length, dst, verify, skipBad, sourceName, readAdvice, null);
        }

        // point != null: an image restore that saves a resume journal as it goes, and may start part-way (point.StartAt).
        private static void WriteDisk(Job job, IBlockIO input, long length, DiskInfo dst, bool verify, bool skipBad,
                                      string sourceName, string readAdvice, ResumePoint point)
        {
            job.ThrowIfCancelled();
            job.Begin("Erasing the destination's partition table", 0);
            job.Log("Erasing disk " + dst.Number + "...");
            job.DestinationErased = true;
            DiskPart.Clean(dst.Number);

            using (DeviceIO output = OpenForWriting(dst.Number))
            {
                if (output.Length < length)
                    throw new IOException("The destination turned out to be too small (" +
                        Util.Size(output.Length) + ", " + Util.Size(length) + " needed).");

                ulong[] hashes = verify ? CopyEngine.NewHashTable(length) : null;
                if (point != null)
                {
                    // Always keep the block checksums on a resumable restore, so a later run can still check everything.
                    hashes = point.StartAt > 0 && point.Journal.Hashes != null ? point.Journal.Hashes : CopyEngine.NewHashTable(length);
                }
                job.Log("Copying " + Util.Size(length) + " from " + sourceName + " to disk " + dst.Number + "...");
                job.Begin("Copying", length);
                try
                {
                    if (point == null)
                        CopyEngine.Copy(job, input, output, length, true, skipBad, hashes);
                    else
                    {
                        ulong[] table = hashes;
                        CopyEngine.CopyResumable(job, input, output, length, point.StartAt, true, skipBad, table, false,
                            delegate(long done) { point.Checkpoint(job, done, table); });
                    }
                }
                catch (DeviceGoneException) { throw; }
                catch (IOException ex)
                {
                    if (readAdvice != null && !skipBad && ex.Message.IndexOf("Read failed", StringComparison.Ordinal) >= 0)
                        throw new IOException(ex.Message + readAdvice);
                    throw;
                }
                job.Log("Copy finished.");

                if (verify)
                {
                    job.Log("Reading the new drive back to check it...");
                    job.Begin("Checking the copy", length);
                    CopyEngine.Verify(job, output, length, hashes);
                    if (job.MismatchBlocks > 0)
                        throw new IOException("The check failed: " + job.MismatchBlocks + " of the 4 MB blocks read back from the new drive " +
                            "are not what was written (first one at byte " + job.FirstMismatch + "). The destination drive, its cable or " +
                            "its USB port is faulty - or it is a fake-capacity USB stick. Do not trust this copy.");
                    job.Log("Check passed.");
                }
                output.Flush();
                output.UpdateProperties();
            }
        }

        private static void Guarded(Job job, Action body)
        {
            try
            {
                body();
            }
            catch (OperationCanceledException)
            {
                if (job.DestinationErased)
                    job.Log("The destination was already erased and holds an incomplete copy - run it again or re-format it before using it.");
                else
                    job.Log("Nothing was erased.");
                throw;
            }
            catch (Exception ex)
            {
                if (!job.DestinationErased) throw;
                throw new IOException(ex.Message + "\r\n\r\nThe destination drive was already erased and does not hold a usable copy. " +
                    "Fix the problem and run it again, or re-format the drive.");
            }
        }

        private const string SameIdNote = "\r\n\r\nThe new drive has the same disk ID as the original, so Windows keeps it offline (or hides its " +
            "letters) while both are connected. That is normal: unplug it and use it on its own. Do not bring it \"Online\" in Disk " +
            "Management while the original is connected, because that changes its ID and can stop it booting.";

        private static void CloneWork(Job job, DiskInfo src, DiskInfo dst, bool verify, bool skipBad)
        {
            job.Begin("Checking both drives", 0);
            long length = Preflight(src, dst, skipBad);
            job.Log("Both drives respond. Source size: " + Util.Size(length) + ".");

            List<SafeFileHandle> locks = new List<SafeFileHandle>();
            SnapshotSet snaps = null;
            string frozenAt = null;
            try
            {
                Guarded(job, delegate
                {
                    snaps = FreezeSource(job, src, locks);
                    if (snaps != null) frozenAt = snaps.TakenAt.ToString("HH:mm", CultureInfo.InvariantCulture);

                    using (DeviceIO raw = new DeviceIO(src.Number, false))
                    {
                        if (raw.Length != length)
                            throw new IOException("The source drive changed while it was being checked. Nothing was erased.");
                        IBlockIO input = snaps != null ? snaps.Wrap(raw) : raw;
                        WriteDisk(job, input, length, dst, verify, skipBad, "disk " + src.Number, BadSourceAdvice);
                    }
                });
            }
            finally
            {
                if (snaps != null) snaps.Dispose();
                VolumeLock.Release(locks);
            }

            StringBuilder sum = new StringBuilder();
            sum.Append("Disk ").Append(src.Number).Append(" was copied to disk ").Append(dst.Number).Append(".");
            if (verify)
                sum.Append("\r\n\r\nChecked: everything read back from the new drive matches what was written.");
            if (job.BadBytes > 0)
            {
                job.SummaryIsWarning = true;
                sum.Append("\r\n\r\n").Append(Util.Size(job.BadBytes)).Append(" of the source could not be read and was filled with zeros. " +
                    "The source drive is failing - files in those areas are damaged in the copy.");
            }
            if (frozenAt != null)
                sum.Append("\r\n\r\nThe copy shows the drive as it was at " + frozenAt + ", when the snapshot was taken; changes made after that are not in it.");
            sum.Append(SameIdNote);
            string grown = GrowLastPartition(job, dst, length);
            if (grown != null) sum.Append("\r\n\r\n").Append(grown);
            job.Summary = sum.ToString();
        }

        private static SnapshotSet FreezeSource(Job job, DiskInfo src, List<SafeFileHandle> locks)
        {
            DiskInfo now = Inventory.Find(src.Number) ?? src;
            if (!src.HostsWindows && VolumeLock.TryLockAll(now, locks))
            {
                job.Log("Source drive locked, so nothing can change it during the copy.");
                return null;
            }
            job.Begin("Taking a snapshot of the drive", 0);
            job.Log("The drive is in use, so Windows takes a snapshot of it (a shadow copy). The copy will show the drive as it is now, " +
                    "even if files change while it runs.");
            SnapshotSet snaps = SnapshotSet.TryCreate(job, now);
            if (snaps == null)
                job.Log("No snapshot was possible - copying the drive live. For a cleaner copy, close programs using it " +
                        "(or copy it from the boot menu with Rescuezilla).");
            return snaps;
        }

        // ---------------------------------------------------------------- image files

        private static void SaveImageWork(Job job, DiskInfo src, string path, bool verify, bool skipBad)
        {
            SaveImageWork(job, src, path, verify, skipBad, null);
        }

        // resume != null continues an unfinished backup of the same drive into the same file (see Resume.cs).
        private static void SaveImageWork(Job job, DiskInfo src, string path, bool verify, bool skipBad, ResumeJournal resume)
        {
            job.Begin("Checking the drive", 0);
            CheckUnchanged(src, "source");
            long length = PreflightSource(src, skipBad);
            job.Log("Drive responds. Size: " + Util.Size(length) + ".");
            if (resume != null && (resume.Length != length || resume.DiskKey != ResumeJournal.KeyFor(src) || !File.Exists(path)))
            {
                job.Log("The unfinished backup does not match this drive any more - starting over.");
                resume = null;
            }

            List<SafeFileHandle> locks = new List<SafeFileHandle>();
            SnapshotSet snaps = null;
            string frozenAt = null;
            bool vhd = Vhd.IsVhdName(path);
            bool complete = false;
            ResumePoint point = new ResumePoint();
            point.File = ResumeJournal.BackupPath(path);
            if (resume == null) ResumeJournal.Delete(point.File);
            BackupCheck.Delete(path);
            try
            {
                snaps = FreezeSource(job, src, locks);
                if (snaps != null) frozenAt = snaps.TakenAt.ToString("HH:mm", CultureInfo.InvariantCulture);
                if (snaps != null && resume != null)
                {
                    // A snapshot shows the drive as it is NOW; the part saved earlier shows it as it was then - mixing them
                    // would give a backup that is neither. Only a drive that is not running Windows can be continued.
                    job.Log("This drive is in use, so the backup is taken from a fresh snapshot - it starts over.");
                    resume = null;
                }
                point.Journal = new ResumeJournal();
                point.Journal.Kind = "backup";
                point.Journal.DiskKey = ResumeJournal.KeyFor(src);
                point.Journal.Length = length;
                point.Journal.Live = snaps != null;
                point.StartAt = resume != null ? resume.Done : 0;

                using (DeviceIO raw = new DeviceIO(src.Number, false))
                using (ResilientFile output = new ResilientFile(job, path, true, resume == null))
                {
                    IBlockIO input = snaps != null ? snaps.Wrap(raw) : raw;
                    output.TrySetSparse();
                    ulong[] hashes = resume != null ? resume.Hashes : CopyEngine.NewHashTable(length);
                    if (resume != null)
                        job.Log("Continuing the unfinished backup of disk " + src.Number + " in " + path + " from " + resume.Progress() + "...");
                    else
                        job.Log("Saving disk " + src.Number + " to " + path + "...");
                    job.Begin("Saving the backup", length);
                    try
                    {
                        CopyEngine.CopyResumable(job, input, output, length, point.StartAt, false, skipBad, hashes, true,
                            delegate(long done) { if (!point.Journal.Live) point.Checkpoint(job, done, hashes); });
                        output.SetLength(length);
                        if (vhd)
                        {
                            byte[] footer = Vhd.Footer(length);
                            output.Write(length, footer, footer.Length);
                        }
                        output.Flush();
                    }
                    catch (DeviceGoneException) { throw; }
                    catch (IOException ex)
                    {
                        int code = Marshal.GetHRForException(ex) & 0xFFFF;
                        if (code == 112 || code == 39)
                            throw new IOException("The drive the image is being saved to is full. Free some space or save the image somewhere else.");
                        if (!skipBad && ex.Message.IndexOf("Read failed", StringComparison.Ordinal) >= 0)
                            throw new IOException(ex.Message + BadSourceAdvice);
                        throw;
                    }

                    if (verify)
                    {
                        job.Log("Reading the image back to check it...");
                        job.Begin("Checking the image", length);
                        CopyEngine.Verify(job, output, length, hashes);
                        if (job.MismatchBlocks > 0)
                            throw new IOException("The check failed: " + job.MismatchBlocks + " of the 4 MB blocks read back from the image file " +
                                "are not what was written. The drive the image was saved to (or its cable / USB port) is faulty.");
                        job.Log("Check passed.");
                    }
                    try
                    {
                        BackupCheck.Write(path, length, hashes);
                        job.Log("Saved " + BackupCheck.PathFor(path) + " - it lets \"Check this backup\" find damage later.");
                    }
                    catch (Exception ex)
                    {
                        job.Log("Could not save the check file (" + ex.Message + "). The backup itself is fine.");
                    }
                }
                complete = true;
                point.Finish();
            }
            finally
            {
                if (snaps != null) snaps.Dispose();
                VolumeLock.Release(locks);
                if (!complete)
                {
                    ResumeJournal kept = ResumeJournal.TryLoad(point.File);
                    if (kept != null && kept.Done > 0 && !kept.Live && File.Exists(path))
                    {
                        job.Log("The unfinished backup was KEPT (" + kept.Progress() + "). Start the same backup again - same drive, " +
                                "same file - to continue from there instead of from zero. It cannot be restored until it is finished.");
                    }
                    else
                    {
                        try { File.Delete(path); } catch (Exception) { }
                        ResumeJournal.Delete(point.File);
                    }
                    BackupCheck.Delete(path);
                }
            }

            StringBuilder sum = new StringBuilder("Disk " + src.Number + " was saved to\r\n" + path);
            if (verify) sum.Append("\r\n\r\nChecked: the backup reads back exactly as it was written.");
            if (frozenAt != null)
                sum.Append("\r\n\r\nThe backup shows the drive as it was at " + frozenAt + ", when the snapshot was taken.");
            if (vhd)
                sum.Append("\r\n\r\nTo copy single files out of it: \"Open to copy files\" on the \"Restore a backup\" tab.");
            if (job.BadBytes > 0)
            {
                job.SummaryIsWarning = true;
                sum.Append("\r\n\r\n").Append(Util.Size(job.BadBytes)).Append(" of the drive could not be read and is zeros in the image. " +
                    "The drive is failing.");
            }
            sum.Append("\r\n\r\nTo put it back on a drive: the \"Restore a backup\" tab here, or Restore in Rescuezilla from the boot menu.");
            job.Summary = sum.ToString();
        }

        private static void RestoreImageWork(Job job, string path, DiskInfo dst, bool verify)
        {
            RestoreImageWork(job, path, dst, verify, null, null);
        }

        // resume/resumeFile: continue a restore of this image onto this drive that stopped part-way (see Resume.cs).
        private static void RestoreImageWork(Job job, string path, DiskInfo dst, bool verify, ResumeJournal resume, string resumeFile)
        {
            job.Begin("Checking the image and the drive", 0);
            CheckUnchanged(dst, "destination");
            ResumePoint point = new ResumePoint();
            point.File = resumeFile ?? ResumeJournal.RestorePath(path);
            point.Fallback = ResumeJournal.RestoreFallbackPath(path);
            point.Journal = new ResumeJournal();
            point.Journal.Kind = "restore";
            point.Journal.DiskKey = ResumeJournal.KeyFor(dst);
            try { point.Journal.ImageStamp = ResumeJournal.StampFor(path); } catch (Exception) { }
            bool restored = false;
            try
            {
            using (ResilientFile input = new ResilientFile(job, path, false, false))
            {
                long length = BackupDataLength(path);
                if (length < 0)
                    throw new IOException("This .vhd is not a fixed-size virtual disk, or it is open in another program. Nothing was erased.");
                if (length <= 0 || length % 512 != 0)
                    throw new IOException("This file is not a whole-drive image (its size is not a whole number of sectors). Nothing was erased.");
                if (dst.SectorSize > 512 && length % dst.SectorSize != 0)
                    throw new IOException("This image does not fit the " + dst.SectorSize + "-byte sectors of the destination drive. Nothing was erased.");
                PreflightDest(dst, length);
                job.Log("Image: " + Util.Size(length) + ". The destination can be opened for writing and is big enough.");
                point.Journal.Length = length;
                if (resume != null && resume.Length == length)
                {
                    // The drive is erased again first (that only touches its partition tables), so the tail is re-copied too.
                    long tailGuard = Math.Max((long)CopyEngine.Chunk, length - 8L * 1024 * 1024);
                    point.StartAt = Math.Min(resume.Done, tailGuard);
                    point.Journal.Hashes = resume.Hashes;
                    job.Log("Continuing the unfinished restore from " + resume.Progress() + ".");
                }
                Guarded(job, delegate { WriteDisk(job, input, length, dst, verify, false, "the image", null, point); });
                restored = true;
                point.Finish();
            }
            }
            finally
            {
                if (!restored)
                {
                    ResumeJournal kept = ResumeJournal.TryLoad(point.File);
                    if (kept != null && kept.Done > 0)
                        job.Log("Restore progress was saved (" + kept.Progress() + "). Restore the same image onto the same drive again to " +
                                "continue from there instead of from zero.");
                }
            }

            StringBuilder sum = new StringBuilder("The image was restored onto disk " + dst.Number + ".");
            if (verify)
                sum.Append("\r\n\r\nChecked: everything read back from the drive matches the image.");
            sum.Append("\r\n\r\nIf the drive this image was made from is also connected, Windows keeps the restored one offline because " +
                "both have the same disk ID - unplug one of them.");
            string grown = GrowLastPartition(job, dst, BackupDataLength(path));
            if (grown != null) sum.Append("\r\n\r\n").Append(grown);
            SwapOptions swap = restoreSwap;
            if (swap != null)
            {
                string winRoot = RestoredWindowsRoot(dst);
                if (winRoot == null)
                {
                    sum.Append("\r\n\r\nDriver swap NOT done: Windows on disk " + dst.Number + " did not get a drive letter (or the disk stayed " +
                               "offline). Use Tools > \"Make Windows bootable on new hardware...\" once it shows up.");
                    job.SummaryIsWarning = true;
                }
                else
                {
                    SwapReport r = HardwareSwap.Apply(job, winRoot, swap, path);
                    sum.Append("\r\n\r\n").Append(r.Text());
                    if (r.Problems.Count > 0) job.SummaryIsWarning = true;
                }
            }
            job.Summary = sum.ToString();
        }

        private static long BackupDataLength(string path)
        {
            if (Vhd.IsVhdName(path)) return Vhd.DataLength(path);
            return new FileInfo(path).Length;
        }

        private static string GrowLastPartition(Job job, DiskInfo dst, long written)
        {
            const long Gb = 1024L * 1024 * 1024;
            if (written <= 0 || dst.Size - written < Gb) return null;
            string extra = Util.Size(dst.Size - written);
            string later = "The drive is " + extra + " bigger than the copy. That space is unused for now; you can add it to a partition " +
                           "later in Disk Management (right-click the partition before it, \"Extend Volume\").";
            try
            {
                job.Begin("Adding the extra space", 0);
                DiskInfo now = null;
                for (int i = 0; i < 8; i++)
                {
                    Thread.Sleep(1500);
                    try { now = Inventory.Find(dst.Number); } catch (Exception) { now = null; }
                    if (now != null && now.Identity == dst.Identity && now.Parts.Count > 0 && !now.IsOffline)
                    {
                        bool lettered = false;
                        foreach (PartInfo p in now.Parts) if (p.Letter != '\0') lettered = true;
                        if (lettered) break;
                    }
                }
                if (now == null || now.Identity != dst.Identity || now.IsOffline || now.Parts.Count == 0) return later;

                PartInfo last = null;
                foreach (PartInfo p in now.Parts)
                    if (last == null || p.Offset > last.Offset) last = p;
                if (last.Letter == '\0')
                    return "The drive is " + extra + " bigger than the copy. The last partition on it is a hidden one (usually Windows' " +
                           "recovery partition), so the space was not added automatically - doing that would mean moving partitions. " +
                           "You can still make a new partition in it with Disk Management.";
                string fs = "";
                try { fs = new DriveInfo(last.Letter + ":\\").DriveFormat ?? ""; } catch (Exception) { }
                if (!string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase)) return later;

                DiskPart.Extend(now.Number, last.Number);
                job.Log("Drive " + last.Letter + ": was extended by " + extra + ".");
                return "Drive " + last.Letter + ": was extended into the extra " + extra + " of the bigger drive.";
            }
            catch (Exception ex)
            {
                job.Log("Could not add the extra space: " + ex.Message.Split('\r')[0]);
                return later;
            }
        }

        // ---------------------------------------------------------------- "Back up a drive" tab

        private const string ImgExplained = "Everything on the drive, byte for byte. Restores to an identical, bootable drive at least as big " +
            "as this one, and opens like a drive to copy single files out. The file is about as big as the whole drive.";
        private const string WimExplained = "Only the files of one partition (normally Windows), compressed. Restores onto a drive of any size " +
            "that has room for it, and is made bootable again.";
        private const string FilesExplained = "Copies every file that can still be read into a folder; files on damaged spots are skipped " +
            "and listed. Best for a failing drive. Run it again to continue - files already copied are skipped. Not bootable.";

        private const string WimIncrementalExplained = "Incremental: the first run saves everything; every later run adds a new " +
            "dated version to the SAME .wim that only takes space for files that changed. Any version can be restored.";

        private void UpdateBackupMode()
        {
            bool img = rbBkImg.Checked, wim = rbBkWim.Checked, files = rbBkFiles.Checked;
            lblBkKind.Text = img ? ImgExplained : (wim ? WimExplained : FilesExplained);
            chkBkVerify.Visible = img;
            chkBkVault.Visible = img;
            if (img && chkBkVault.Checked) lblBkKind.Text = VaultExplained;
            chkBkSkipBad.Visible = img;
            lblBkPart.Visible = wim || files;
            cbBkPart.Visible = wim || files;
            chkBkSmall.Visible = wim;
            chkBkChanges.Visible = wim;
            chkBkSmall.Enabled = !(wim && chkBkChanges.Checked);   // a new version keeps the file's existing compression
            if (wim && chkBkChanges.Checked) lblBkKind.Text = WimIncrementalExplained;
            cbBkPart.Items.Clear();
            FillBackupParts();
            SuggestBackupPath();
        }

        private void FillBackupDrives(string keep)
        {
            cbBkDrive.Items.Clear();
            foreach (DiskInfo d in allDisks) cbBkDrive.Items.Add(d);
            Reselect(cbBkDrive, keep);
            FillBackupParts();
            SuggestBackupPath();
        }

        private static char RunningWindowsLetter()
        {
            string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return string.IsNullOrEmpty(windowsDir) ? '\0' : char.ToUpperInvariant(windowsDir[0]);
        }

        private static bool HasWindowsFolder(char letter)
        {
            try { return Directory.Exists(letter + ":\\Windows\\System32"); }
            catch (Exception) { return false; }
        }

        private void FillBackupParts()
        {
            object selected = cbBkPart.SelectedItem;
            string keep = selected == null ? null : selected.ToString();
            cbBkPart.Items.Clear();
            DiskInfo d = cbBkDrive.SelectedItem as DiskInfo;
            bool files = rbBkFiles.Checked;
            if (d == null || !(rbBkWim.Checked || files)) return;

            char running = RunningWindowsLetter();
            int keepAt = -1, windowsAt = -1, biggestAt = -1;
            long biggest = -1;
            VolumeItem all = null;
            if (files)
            {
                all = new VolumeItem();
                all.Members = new List<VolumeItem>();
                all.DiskNumber = d.Number;
                all.DiskName = d.Name;
                cbBkPart.Items.Add(all);
            }
            foreach (PartInfo p in d.Parts)
            {
                if (p.Letter == '\0' || p.Letter == running) continue;
                VolumeItem v = new VolumeItem();
                v.Letter = p.Letter;
                v.Label = p.Label;
                v.Size = p.Size;
                v.DiskNumber = d.Number;
                v.DiskName = d.Name;
                v.HasWindows = HasWindowsFolder(p.Letter);
                int at = cbBkPart.Items.Add(v);
                if (all != null) all.Members.Add(v);
                if (keep != null && v.ToString() == keep) keepAt = at;
                if (v.HasWindows && windowsAt < 0) windowsAt = at;
                if (p.Size > biggest) { biggest = p.Size; biggestAt = at; }
            }
            if (all != null)
            {
                if (all.Members.Count == 0) { cbBkPart.Items.Clear(); return; }
                cbBkPart.Items[0] = all;
                if (keep != null && all.ToString() == keep) keepAt = 0;
                cbBkPart.SelectedIndex = keepAt >= 0 ? keepAt : 0;
                return;
            }
            int pick = keepAt >= 0 ? keepAt : (windowsAt >= 0 ? windowsAt : biggestAt);
            if (pick >= 0) cbBkPart.SelectedIndex = pick;
        }

        private void SuggestBackupPath()
        {
            string current = txtBkFile.Text.Trim();
            DiskInfo d = cbBkDrive.SelectedItem as DiskInfo;
            string ext = rbBkFiles.Checked ? "" : (rbBkWim.Checked ? ".wim" : (d != null ? Vhd.ExtensionFor(d) : ".vhd"));
            if (rbBkImg.Checked && chkBkVault.Checked)
            {
                if (current.Length > 0 && current != bkSuggested && !Path.HasExtension(current)) return;   // a folder the user chose
                string vf = d == null ? null : SuggestedFolder(d);
                bkSuggested = vf == null ? "" : VaultFolderFor(vf);
                txtBkFile.Text = bkSuggested;
                return;
            }
            if (current.Length > 0 && current != bkSuggested)
            {
                try
                {
                    string had = Path.GetExtension(current).ToLowerInvariant();
                    if ((had == ".img" || had == ".vhd" || had == ".wim") && had != ext)
                        txtBkFile.Text = ext.Length > 0 ? Path.ChangeExtension(current, ext) : Path.ChangeExtension(current, null);
                }
                catch (Exception) { }
                return;
            }
            string path = d == null ? "" : SuggestedFile(d, ext);
            bkSuggested = path;
            txtBkFile.Text = path;
        }

        private static string SafeName(string name)
        {
            string s = Regex.Replace(name ?? "", "[^A-Za-z0-9]+", "-").Trim('-');
            return s.Length > 0 ? s : "drive";
        }

        private string SuggestedFile(DiskInfo source, string ext)
        {
            string folder = SuggestedFolder(source);
            if (folder == null) return "";
            string stem = SafeName(source.Name) + "-" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (ext == ".wim" && chkBkChanges.Checked)
                return Path.Combine(folder, SafeName(source.Name) + "-incremental.wim");   // same name every time: versions pile up in it
            string path = Path.Combine(folder, stem + ext);
            if (ext.Length == 0) return path;
            for (int i = 2; File.Exists(path) && i < 100; i++)
                path = Path.Combine(folder, stem + "-" + i.ToString(CultureInfo.InvariantCulture) + ext);
            return path;
        }

        private string SuggestedFolder(DiskInfo source)
        {
            string images = ImagesRoot();
            if (images != null && !HasLetter(source, images[0])) return images;

            string bestRoot = null;
            long bestFree = -1;
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (di.DriveType != DriveType.Fixed && di.DriveType != DriveType.Removable) continue;
                    if (!di.IsReady) continue;
                    if (HasLetter(source, char.ToUpperInvariant(di.Name[0]))) continue;
                    if (string.Equals(di.DriveFormat, "FAT32", StringComparison.OrdinalIgnoreCase)) continue;
                    long free = di.AvailableFreeSpace;
                    if (free > bestFree) { bestFree = free; bestRoot = di.Name; }
                }
                catch (Exception) { }
            }
            return bestRoot == null ? null : Path.Combine(bestRoot, "Backups");
        }

        private void BrowseBackup()
        {
            if (rbBkImg.Checked && chkBkVault.Checked)
            {
                using (FolderBrowserDialog fb = new FolderBrowserDialog())
                {
                    fb.Description = "Choose the vault folder - an existing DriveCloner vault, or where to create a new one";
                    fb.ShowNewFolderButton = true;
                    if (fb.ShowDialog(this) != DialogResult.OK) return;
                    string pickedVault = fb.SelectedPath;
                    bool empty = true;
                    try { empty = Directory.GetFileSystemEntries(pickedVault).Length == 0; } catch (Exception) { }
                    txtBkFile.Text = Restic.IsRepo(pickedVault) || empty ? pickedVault : VaultFolderFor(pickedVault);
                }
                return;
            }
            if (rbBkFiles.Checked)
            {
                using (FolderBrowserDialog fb = new FolderBrowserDialog())
                {
                    fb.Description = "Choose where to put the folder with the copied files";
                    fb.ShowNewFolderButton = true;
                    if (fb.ShowDialog(this) != DialogResult.OK) return;
                    DiskInfo src = cbBkDrive.SelectedItem as DiskInfo;
                    string stem = SafeName(src != null ? src.Name : "drive") + "-" +
                                  DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    txtBkFile.Text = Path.Combine(fb.SelectedPath, stem);
                }
                return;
            }
            bool img = rbBkImg.Checked;
            DiskInfo disk = cbBkDrive.SelectedItem as DiskInfo;
            string ext = img ? (disk != null ? Vhd.ExtensionFor(disk) : ".vhd") : ".wim";
            using (SaveFileDialog dlg = Dlg.Save())
            {
                dlg.Title = img ? "Save the drive copy as" : "Save the Windows image as";
                dlg.Filter = img ? "Exact drive copy (*" + ext + ")|*" + ext : "Windows image (*.wim)|*.wim";
                dlg.DefaultExt = ext.Substring(1);
                dlg.OverwritePrompt = false;
                try
                {
                    string current = txtBkFile.Text.Trim().Trim('"');
                    if (current.Length > 0)
                    {
                        string folder = Path.GetDirectoryName(current);
                        if (!string.IsNullOrEmpty(folder) && !Directory.Exists(folder)) folder = Path.GetPathRoot(current);
                        if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder)) dlg.InitialDirectory = folder;
                        dlg.FileName = Path.GetFileName(current);
                    }
                }
                catch (Exception) { }
                if (dlg.ShowDialog(this) == DialogResult.OK) txtBkFile.Text = dlg.FileName;
            }
        }

        // Point the backup at an SMB share: enter \\server\share + credentials, test, and fill in the Save-to path.
        private void BackupToNetwork()
        {
            DiskInfo disk = cbBkDrive.SelectedItem as DiskInfo;
            string stem = SafeName(disk != null ? disk.Name : "pc") + "-" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string suggested = rbBkFiles.Checked ? stem
                             : stem + (rbBkImg.Checked ? (disk != null ? Vhd.ExtensionFor(disk) : ".vhd") : ".wim");
            using (NetworkShareForm f = new NetworkShareForm(suggested, false))
            {
                if (f.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(f.ResultPath))
                {
                    txtBkFile.Text = f.ResultPath;
                    lblStatus.Text = "Network share connected. Pick a format (WIM is smallest) and press Start backup.";
                }
            }
        }

        // Restore from a backup that lives on an SMB share: connect to the share, then pick the image on it.
        private void RestoreFromNetwork()
        {
            using (NetworkShareForm f = new NetworkShareForm("", true))
            {
                if (f.ShowDialog(this) != DialogResult.OK || string.IsNullOrEmpty(f.MappedRoot)) return;
                using (OpenFileDialog dlg = Dlg.Open())
                {
                    dlg.Title = "Pick the backup to restore from the network share";
                    dlg.Filter = "Backups (*.vhd;*.vhdx;*.img;*.wim)|*.vhd;*.vhdx;*.img;*.wim|All files (*.*)|*.*";
                    try { if (Directory.Exists(f.MappedRoot)) dlg.InitialDirectory = f.MappedRoot; } catch (Exception) { }
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                    txtRsFile.Text = dlg.FileName;
                    UpdateRestoreMode(false);
                }
            }
        }

        private bool EnsureFolder(string path)
        {
            string folder = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(folder)) { Info("That is not a valid place to save to."); return false; }
            if (Directory.Exists(folder)) return true;
            string parent = Path.GetDirectoryName(folder);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    return true;
                }
                catch (Exception ex) { Info("Could not create the folder " + folder + ": " + ex.Message); return false; }
            }
            Info("The folder " + folder + " does not exist. Choose a place with Browse...");
            return false;
        }

        private void StartBackup()
        {
            DiskInfo disk = cbBkDrive.SelectedItem as DiskInfo;
            if (disk == null) { Info("Pick the drive to back up first."); return; }
            bool img = rbBkImg.Checked;
            if (!HealthGate(disk, null, img ? chkBkSkipBad : null)) return;   // failing drive? (DiskHealthForm.cs)
            string path = txtBkFile.Text.Trim().Trim('"');
            if (path.Length == 0)
            {
                Info("There is no other drive with room for the backup. Plug one in, or choose a place with Browse...");
                return;
            }
            try { path = Path.GetFullPath(path); }
            catch (Exception) { Info("That file name is not valid."); return; }
            if (!BitLockerGate(disk, rbBkFiles.Checked || !img)) return;
            if (rbBkFiles.Checked)
            {
                txtBkFile.Text = path;
                StartCopyFiles(disk, path);
                return;
            }
            if (img && chkBkVault.Checked)
            {
                StartVaultBackup(disk, path, chkBkVerify.Checked, chkBkSkipBad.Checked);
                return;
            }
            if (Path.GetExtension(path).Length == 0) path += img ? Vhd.ExtensionFor(disk) : ".wim";
            if (img && Vhd.IsVhdName(path) && !Vhd.CanHold(disk))
            {
                Info("This drive cannot be saved as a .vhd (it is bigger than 2040 GB or uses 4096-byte sectors). Save it as .img instead.");
                return;
            }
            if (txtBkFile.Text.Trim() == bkSuggested) bkSuggested = path;
            txtBkFile.Text = path;

            if (img) StartSaveImage(disk, path, chkBkVerify.Checked, chkBkSkipBad.Checked);
            else StartCaptureWim(disk, path);
        }

        private void StartCaptureWim(DiskInfo disk, string path)
        {
            VolumeItem volume = cbBkPart.SelectedItem as VolumeItem;
            if (volume == null)
            {
                if (disk.HostsWindows)
                    Info("The Windows this PC is running from cannot be saved as a .wim while it runs (its files are in use).\r\n\r\n" +
                         "Choose \"Exact copy of the whole drive\" instead, or back it up with Rescuezilla from a boot USB.");
                else
                    Info("This drive has no partition with a drive letter, so there is nothing to save as a .wim. " +
                         "Choose \"Exact copy of the whole drive\" instead.");
                return;
            }
            char letter = RootLetter(path);
            if (letter == volume.Letter)
            {
                Info("The .wim cannot be saved onto the partition that is being saved. Choose a place on another drive.");
                return;
            }
            if (!EnsureFolder(path)) return;

            long used = -1;
            try
            {
                DriveInfo source = new DriveInfo(volume.Root);
                used = source.TotalSize - source.TotalFreeSpace;
            }
            catch (Exception) { }
            if (letter != '\0')
            {
                try
                {
                    DriveInfo target = new DriveInfo(letter + ":\\");
                    if (string.Equals(target.DriveFormat, "FAT32", StringComparison.OrdinalIgnoreCase) && used > 4294967296L)
                    {
                        Info("Drive " + letter + ": is formatted FAT32, which cannot hold a file bigger than 4 GB. Save the .wim to an NTFS or exFAT drive.");
                        return;
                    }
                    long free = target.AvailableFreeSpace;
                    if (used > 0 && free < used / 3)
                    {
                        if (MessageBox.Show(this, "Drive " + volume.Letter + ": holds " + Util.Size(used) + " but drive " + letter + ": has only " +
                            Util.Size(free) + " free. The .wim is compressed, but that is probably not enough room. Try anyway?", "DriveCloner",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                    }
                }
                catch (Exception) { }
            }
            bool append = false;
            if (File.Exists(path) && chkBkChanges.Checked)
            {
                append = true;   // incremental: add a new version, no question
            }
            else if (File.Exists(path))
            {
                DialogResult ex = MessageBox.Show(this,
                    Path.GetFileName(path) + " already exists.\r\n\r\n" +
                    "Yes - ADD this backup to it as a new image (incremental: only files that changed take extra space, and every " +
                    "earlier image in the file stays restorable).\r\n" +
                    "No - REPLACE the file with this backup.",
                    "DriveCloner", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (ex == DialogResult.Cancel) return;
                append = ex == DialogResult.Yes;
            }

            string name = (volume.HasWindows ? "Windows" : (volume.Label.Length > 0 ? volume.Label : "Drive " + volume.Letter)) +
                          " from " + (disk.Name.Length > 0 ? disk.Name : "disk " + disk.Number) +
                          ", " + DateTime.Now.ToString(append || chkBkChanges.Checked ? "yyyy-MM-dd HH.mm" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
            bool smallest = chkBkSmall.Checked;
            bool appendF = append;
            StartOp(delegate(Job j)
            {
                j.Note("Source", volume.Root + "  (disk " + disk.Number + " - " + disk.Name + " - SN " + disk.Serial + ")");
                j.Note("Target", path + (appendF ? "  [added as a new image]" : ""));
                CaptureWimWork(j, volume, path, name, smallest, appendF);
            });
        }

        private void StartCopyFiles(DiskInfo disk, string folder)
        {
            VolumeItem pick = cbBkPart.SelectedItem as VolumeItem;
            if (pick == null)
            {
                Info(disk.HostsWindows
                    ? "The Windows this PC is running from is left out here. Copy your own folders from it in Explorer instead."
                    : "This drive has no partition with a drive letter, so there are no files to copy.");
                return;
            }
            List<VolumeItem> parts = pick.Members ?? new List<VolumeItem>(new VolumeItem[] { pick });
            char letter = RootLetter(folder);
            if (letter != '\0' && HasLetter(disk, letter))
            {
                Info("The files cannot be copied onto the drive they come from. Choose a place on another drive.");
                return;
            }
            if (string.IsNullOrEmpty(Path.GetDirectoryName(folder)))
            {
                Info("Choose a folder to copy into, not the top of a drive (for example " + folder.TrimEnd('\\') + "\\Backups\\Old drive).");
                return;
            }

            long used = 0;
            foreach (VolumeItem v in parts)
            {
                try
                {
                    DriveInfo di = new DriveInfo(v.Root);
                    used += di.TotalSize - di.TotalFreeSpace;
                }
                catch (Exception) { }
            }
            if (letter != '\0')
            {
                try
                {
                    long free = new DriveInfo(letter + ":\\").AvailableFreeSpace;
                    if (used > 0 && free < used &&
                        MessageBox.Show(this, "The partitions hold up to " + Util.Size(used) + " but drive " + letter + ": has " + Util.Size(free) +
                            " free. Files already copied there earlier do not count twice. Start anyway?", "DriveCloner",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                }
                catch (Exception) { }
            }
            try { Directory.CreateDirectory(folder); }
            catch (Exception ex) { Info("Could not create the folder " + folder + ": " + ex.Message); return; }

            bool continuing = Directory.GetFileSystemEntries(folder).Length > 0;
            StartOp(delegate(Job j) { CopyFilesWork(j, parts, folder, used, continuing); });
        }

        private static readonly Regex RoboFile = new Regex(@"^(?:New File|Newer|Older|Changed|Tweaked|Modified)\s+(\d+)\s+(.+)$");
        private static readonly Regex RoboError = new Regex(@"ERROR (\d+) \(0x[0-9A-Fa-f]+\) [A-Za-z ]*?([A-Za-z]:\\.*)$");
        public const string SkippedListName = "Files that could not be copied.txt";

        private static void CopyFilesWork(Job job, List<VolumeItem> parts, string folder, long total, bool continuing)
        {
            job.ShowBytes = true;
            job.Begin("Copying files", Math.Max(0, total));
            if (continuing)
                job.Log("The folder already has files from an earlier run - those are skipped, so the progress only counts what is still missing.");

            List<string> failed = new List<string>();
            long doneBytes = 0;
            foreach (VolumeItem v in parts)
            {
                job.ThrowIfCancelled();
                string label = Regex.Replace(v.Label ?? "", "[\\\\/:*?\"<>|]", "_").Trim();
                string target = Path.Combine(folder, v.Letter + (label.Length > 0 ? " " + label : ""));
                Directory.CreateDirectory(target);
                job.Phase = "Copying files from " + v.Letter + ":";
                job.Log("Copying the files of " + v.Letter + ": into " + target + "...");

                string root = v.Root;
                bool gone = false;
                int skippedHere = 0;
                string args = v.Letter + ":\\ \"" + target + "\" /E /COPY:DAT /DCOPY:DAT /R:0 /W:0 /XJ /B /NP /NDL /NJH /NJS /BYTES /FP" +
                              " /XF pagefile.sys hiberfil.sys swapfile.sys /XD \"System Volume Information\" \"$Recycle.Bin\"";
                StringBuilder output = new StringBuilder();
                int code = Proc.Run(Path.Combine(Environment.SystemDirectory, "robocopy.exe"), args, job, delegate(string piece)
                {
                    Match m = RoboFile.Match(piece);
                    if (m.Success)
                    {
                        long n;
                        if (long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out n))
                        {
                            doneBytes += n;
                            if (total > 0) job.SetDone(Math.Min(total, doneBytes));
                        }
                        return;
                    }
                    Match e = RoboError.Match(piece);
                    if (!e.Success || gone) return;
                    if (!Directory.Exists(root))
                    {
                        gone = true;
                        return;
                    }
                    string file = e.Groups[2].Value.Trim();
                    lock (failed) failed.Add(file + "    (Windows error " + e.Groups[1].Value + ")");
                    skippedHere++;
                    if (skippedHere <= 50) job.Log("Skipped, cannot be read: " + file);
                    else if (skippedHere == 51) job.Log("More files are being skipped - the full list is saved at the end.");
                }, output);

                if (gone || !Directory.Exists(root))
                    throw new IOException("The drive disconnected while its files were being copied (at " + v.Letter + ":).\r\n\r\n" +
                        "Plug it back in and press \"Start backup\" again with the same folder: files already copied are skipped, " +
                        "so it continues where it stopped.");
                if (code >= 16)
                    throw new IOException("Windows' copy tool (robocopy) stopped with a serious error (code " + code + ").\r\n\r\n" + Proc.Tail(output, 6));
                job.Log(v.Letter + ": done" + (skippedHere > 0 ? " - " + skippedHere + " file(s) could not be read." : " - every file was copied."));
            }
            if (total > 0) job.SetDone(total);

            string listPath = Path.Combine(folder, SkippedListName);
            try
            {
                if (failed.Count > 0) File.WriteAllLines(listPath, failed.ToArray(), Encoding.UTF8);
                else if (File.Exists(listPath)) File.Delete(listPath);
            }
            catch (Exception) { }

            job.OpenPath = folder;
            StringBuilder sum = new StringBuilder("The files were copied into\r\n" + folder);
            if (failed.Count > 0)
            {
                job.SummaryIsWarning = true;
                sum.Append("\r\n\r\n" + failed.Count + " file(s) sit on damaged spots and could not be read. They were skipped; the list is in \"" +
                           SkippedListName + "\" in that folder.\r\n\r\nRunning it again with the same folder tries only those (and anything " +
                           "else missing) once more - a damaged spot sometimes reads on a second try.");
            }
            else
                sum.Append("\r\n\r\nEvery file could be read.");
            job.Summary = sum.ToString();
        }

        // ---------------------------------------------------------------- "Restore a backup" tab

        private string RestorePath()
        {
            string path = txtRsFile.Text.Trim().Trim('"');
            if (path.Length == 0) return "";
            try { return Path.GetFullPath(path); }
            catch (Exception) { return ""; }
        }

        private static bool IsWimFile(string path)
        {
            try
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();
                return ext == ".wim" || ext == ".esd" || ext == ".swm";
            }
            catch (Exception) { return false; }
        }

        private void UpdateRestoreMode(bool complain)
        {
            string path = RestorePath();
            bool wim = IsWimFile(path);
            string mode = wim ? "wim" : "img";
            if (rsMode != mode)
            {
                rsMode = mode;
                chkRsOption.Checked = !wim;
            }
            lblRsEdition.Visible = wim;
            cbRsEdition.Visible = wim;
            chkRsOption.Text = wim ? "This is for an old PC without UEFI (legacy BIOS / MBR)" : "Check the drive afterwards (recommended)";
            if (path.Length == 0)
                lblRsKind.Text = "Choose a backup with Browse... - an exact drive copy (.vhd or .img) or a Windows image (.wim).";
            else if (Restic.RepoFromPick(path) != null)
                lblRsKind.Text = "Encrypted vault: press Restore, type its password and pick which dated backup to put back. The drive " +
                                 "becomes identical to the one that was backed up; it must be at least as big.";
            else if (wim)
                lblRsKind.Text = "Windows image (.wim): the drive is partitioned, Windows is unpacked onto it and it is made bootable. " +
                                 "Any drive with enough room will do.";
            else
                lblRsKind.Text = "Exact drive copy: the drive becomes identical to the one the copy was made from. It must be at " +
                                 "least as big as that drive.";
            if (wim) LoadEditions(path, complain);
            else
            {
                cbRsEdition.Items.Clear();
                editionsFor = "";
            }
        }

        private void LoadEditions(string path, bool complain)
        {
            if (path == editionsFor && cbRsEdition.Items.Count > 0) return;
            cbRsEdition.Items.Clear();
            editionsFor = "";
            if (path.Length == 0 || !File.Exists(path))
            {
                if (complain) Info("That file was not found.");
                return;
            }
            try
            {
                Cursor = Cursors.WaitCursor;
                foreach (WimEdition e in Wim.Editions(path)) cbRsEdition.Items.Add(e);
                editionsFor = path;
                if (cbRsEdition.Items.Count > 0) cbRsEdition.SelectedIndex = 0;
                else if (complain) Info("Windows found no images inside that file.");
            }
            catch (Exception ex)
            {
                if (complain) Info(ex.Message);
                else AppendLog("Could not read " + path + ": " + ex.Message);
            }
            finally
            {
                Cursor = Cursors.Default;
            }
        }

        private string RestoreStartFolder()
        {
            string images = ImagesRoot();
            if (images != null) return images;
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (di.DriveType != DriveType.Fixed && di.DriveType != DriveType.Removable) continue;
                    if (!di.IsReady) continue;
                    string folder = Path.Combine(di.Name, "Backups");
                    if (Directory.Exists(folder)) return folder;
                }
                catch (Exception) { }
            }
            return null;
        }

        private void BrowseRestore()
        {
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Choose the backup to restore";
                dlg.Filter = "Backups (*.vhd;*.img;*.wim;*.esd;vault config)|*.vhd;*.img;*.wim;*.esd;config|" +
                             "Encrypted vaults (the vault folder's \"config\" file)|config|" +
                             "Exact drive copies (*.vhd;*.img;*.dd;*.raw;*.bin)|*.vhd;*.img;*.dd;*.raw;*.bin|" +
                             "Windows images (*.wim;*.esd)|*.wim;*.esd|All files (*.*)|*.*";
                string start = RestoreStartFolder();
                if (start != null) dlg.InitialDirectory = start;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                txtRsFile.Text = dlg.FileName;
            }
            UpdateRestoreMode(true);
        }

        private void FillRestoreDrives(string keep)
        {
            cbRsDrive.Items.Clear();
            foreach (DiskInfo d in allDisks)
                if (!d.HostsWindows) cbRsDrive.Items.Add(d);
            Reselect(cbRsDrive, keep);
        }

        private OfflineLogin.SysprepInfo restoreSysprep;
        private void StartRestore()
        {
            string path = RestorePath();
            if (path.Length == 0) { Info("Choose the backup file first (Browse...)."); return; }
            string vault = Restic.RepoFromPick(path);
            if (vault != null)
            {
                DiskInfo vdisk = cbRsDrive.SelectedItem as DiskInfo;
                if (vdisk == null) { Info("Pick the drive to restore onto."); return; }
                StartVaultRestore(vault, vdisk, chkRsOption.Checked);
                return;
            }
            if (!File.Exists(path)) { Info("That file was not found."); return; }
            DiskInfo disk = cbRsDrive.SelectedItem as DiskInfo;
            if (disk == null) { Info("Pick the drive to restore onto."); return; }
            UpdateRestoreMode(false);
            bool isWim = IsWimFile(path);
            bool legacy = chkRsOption.Checked;

            // First, read the image's deployment (sysprep) state and WARN before any destructive write:
            //  - generalized/sysprepped  -> safe to deploy to different hardware (runs OOBE);
            //  - specialized/not sysprepped -> tied to its original PC (duplicate SID / driver / activation issues
            //    if put on a different machine). The detection runs as a quick job; the restore is launched from its
            //    success callback (by then the detect job has cleared, so a new job can start).
            restoreSysprep = null;
            StartOp(
                delegate(Job j) { restoreSysprep = ReadImageSysprep(j, path); },
                delegate
                {
                    if (!ConfirmSysprepBeforeRestore(restoreSysprep, Path.GetFileName(path))) return;
                    restoreSwap = chkRsSwap.Checked ? HardwareSwap.ForRestore.Copy() : null;
                    if (isWim) StartApplyWim(path, disk, legacy);
                    else StartRestoreImage(disk, path, legacy);
                });
        }

        // Reads the <NAME>/<DESCRIPTION> of image 1 from the .wim's XML metadata (no mounting, no admin) and returns a
        // sysprep verdict when they say "generalized" / "sysprepped" (or "not sysprepped" / "specialized"); else null.
        private static OfflineLogin.SysprepInfo WimNameHint(string wim)
        {
            try
            {
                string xml;
                using (FileStream fs = new FileStream(wim, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (BinaryReader br = new BinaryReader(fs))
                {
                    fs.Position = 0x48;                      // XML data resource header
                    byte[] raw = br.ReadBytes(8);
                    long off = br.ReadInt64();
                    raw[7] = 0;                              // top byte holds flags; size is the low 7 bytes
                    long size = BitConverter.ToInt64(raw, 0);
                    if (size <= 0 || size > 16 * 1024 * 1024 || off <= 0 || off + size > fs.Length) return null;
                    fs.Position = off;
                    xml = Encoding.Unicode.GetString(br.ReadBytes((int)size));
                }
                Match m = Regex.Match(xml, @"<IMAGE INDEX=""1"">(.*?)</IMAGE>", RegexOptions.Singleline);
                string img = m.Success ? m.Groups[1].Value : xml;
                string text = "";
                foreach (string t in new string[] { "NAME", "DESCRIPTION", "DISPLAYNAME", "DISPLAYDESCRIPTION" })
                {
                    Match v = Regex.Match(img, "<" + t + ">([^<]*)</" + t + ">");
                    if (v.Success) text += " " + v.Groups[1].Value;
                }
                string low = text.ToLowerInvariant();
                OfflineLogin.SysprepInfo si = new OfflineLogin.SysprepInfo();
                si.Read = true;
                if (low.Contains("not sysprep") || low.Contains("specialized"))
                {
                    si.Sysprepped = false;
                    si.Summary = "SPECIALIZED (not sysprepped) - according to the image's description: \"" + text.Trim() + "\"";
                    return si;
                }
                if (low.Contains("generalized") || low.Contains("sysprepped"))
                {
                    si.Sysprepped = true;
                    si.ImageState = "IMAGE_STATE_GENERALIZE_RESEAL_TO_OOBE (from the image description)";
                    si.Summary = "GENERALIZED (sysprepped) - according to the image's description: \"" + text.Trim() + "\"";
                    return si;
                }
                return null;
            }
            catch (Exception) { return null; }
        }

        // Shows the deployment/sysprep warning before a restore. Returns true to proceed.
        private bool ConfirmSysprepBeforeRestore(OfflineLogin.SysprepInfo si, string name)
        {
            if (si == null || !si.Read)
                return MessageBox.Show(this,
                    "Could not determine whether \"" + name + "\" is sysprepped (generalized).\r\n\r\n" +
                    "If it goes onto a DIFFERENT PC than it came from and it is NOT generalized, it can cause duplicate-identity " +
                    "(SID), driver, activation and domain/Intune problems.\r\n\r\nContinue with the restore?",
                    "DriveCloner - Deployment check", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;

            if (si.Sysprepped)
                return MessageBox.Show(this,
                    "\"" + name + "\" is GENERALIZED (sysprepped).\r\n\r\n" + si.Summary + "\r\n\r\n" +
                    "It is safe to deploy to DIFFERENT hardware - the first boot runs Windows setup (OOBE) and re-detects the hardware.\r\n\r\n" +
                    "Restore it now?",
                    "DriveCloner - Ready to deploy", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes;

            return MessageBox.Show(this,
                "WARNING: \"" + name + "\" is NOT sysprepped - it is SPECIALIZED (tied to the PC it was captured from).\r\n\r\n" + si.Summary + "\r\n\r\n" +
                "Restoring it onto a DIFFERENT PC can cause:\r\n" +
                "   - duplicate SID / computer identity (breaks domain join, WSUS, Intune)\r\n" +
                "   - wrong or missing drivers (it keeps the original PC's drivers)\r\n" +
                "   - Windows re-activation prompts\r\n\r\n" +
                "It is best restored onto the SAME machine (or identical hardware). To deploy to many/different PCs, " +
                "use a GENERALIZED (sysprepped) image instead.\r\n\r\nRestore anyway?",
                "DriveCloner - NOT generalized", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
        }

        // Reads the deployment/sysprep state of a restore source (disk image or .wim). Returns null if it cannot be
        // determined. Reuses the same no-mount hive reader / throwaway-child attach used by the inspection button.
        private OfflineLogin.SysprepInfo ReadImageSysprep(Job job, string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            string tag = Guid.NewGuid().ToString("N").Substring(0, 8);
            job.Cancelable = false; job.ShowBytes = false;
            job.Begin("Checking deployment (sysprep) state of " + Path.GetFileName(path), 0);
            string dism = Path.Combine(Environment.SystemDirectory, "dism.exe");

            // ---- .wim: mount read-only and read its registry ----
            if (IsWimFile(path))
            {
                if (path.EndsWith(".swm", StringComparison.OrdinalIgnoreCase)) return null;
                // DISM WIM mount in WinPE fails with error 5 (access denied) when the mount folder is on the X: RAM drive
                // (and earlier also under X:\...\systemprofile). So try a real writable NTFS volume first - a short folder
                // at its root - and only fall back to X: as a last resort, moving on to the next candidate on any failure.
                string mnt = null;
                bool mounted = false;
                int rc = -1;
                StringBuilder o = new StringBuilder();
                try
                {
                    foreach (string root in WimMountRoots())
                    {
                        mnt = Path.Combine(root, @"DCMount\sp-wim-" + tag);
                        try { if (Directory.Exists(mnt)) Directory.Delete(mnt, true); } catch (Exception) { }
                        Directory.CreateDirectory(mnt);
                        job.Log("Mounting the image read-only to read its registry on " + root + " (nothing is changed)...");
                        o = new StringBuilder();
                        rc = Proc.Run(dism, "/Mount-Image /ImageFile:\"" + path + "\" /Index:1 /MountDir:\"" + mnt + "\" /ReadOnly", job, null, o);
                        if (rc == 0) { mounted = true; break; }
                        job.Log("  mount on " + root + " failed (DISM " + rc + "): " + Proc.Tail(o, 1));
                        try { if (Directory.Exists(mnt)) Directory.Delete(mnt, true); } catch (Exception) { }
                    }
                    if (!mounted)
                    {
                        job.Log("Could not mount the .wim to check it (DISM " + rc + "): " + Proc.Tail(o, 2));
                        // Fallback without mounting: the image's own description (inside every .wim). DriveCloner names
                        // images "<name>, generalized, <date>" when it captures a sysprepped Windows.
                        OfflineLogin.SysprepInfo hint = WimNameHint(path);
                        if (hint != null) job.Log("Deployment state from the image's description: " + hint.Summary.Replace("\r\n", "  "));
                        else job.Log("The image's description does not say either - skipping the sysprep check.");
                        return hint;
                    }
                    string sw = Path.Combine(mnt, @"Windows\System32\config\SOFTWARE");
                    string sy = Path.Combine(mnt, @"Windows\System32\config\SYSTEM");
                    bool tg = File.Exists(Path.Combine(mnt, @"Windows\System32\Sysprep\Sysprep_succeeded.tag"));
                    return OfflineLogin.ReadSysprep(job, File.Exists(sw) ? sw : null, File.Exists(sy) ? sy : null, tg);
                }
                catch (Exception ex) { job.Log("Sysprep check skipped: " + ex.Message.Split('\r')[0]); return null; }
                finally
                {
                    if (mounted) { try { Proc.Run(dism, "/Unmount-Image /MountDir:\"" + mnt + "\" /Discard", job, null, new StringBuilder()); } catch (Exception) { } }
                    try { if (mnt != null && Directory.Exists(mnt)) Directory.Delete(mnt, true); } catch (Exception) { }
                }
            }

            // ---- flat disk image (.vhd/.img/.raw/.dd): read hives directly, nothing mounted ----
            if (ext != ".vhdx" && ext != ".avhdx")
            {
                string outDir = Path.Combine(OpenedFolder, "sp-" + tag);
                try
                {
                    Directory.CreateDirectory(outDir);
                    job.Log("Reading the registry directly from the image (nothing is mounted)...");
                    string sam, sys, sw;
                    ImageHiveReader.ExtractHives(path, outDir, out sam, out sys, out sw, true);
                    return OfflineLogin.ReadSysprep(job, sw, sys, false);
                }
                catch (Exception ex) { job.Log("Sysprep check skipped: " + ex.Message.Split('\r')[0]); return null; }
                finally { try { if (Directory.Exists(outDir)) Directory.Delete(outDir, true); } catch (Exception) { } }
            }

            // ---- .vhdx/.avhdx: attach through a throwaway child and read from the mounted root ----
            string child = null, tempVhd = null, attachPath = null;
            bool inPlace = false;
            try { FileAttributes a = File.GetAttributes(path); inPlace = (a & (FileAttributes.SparseFile | FileAttributes.Compressed | FileAttributes.Encrypted)) == 0; }
            catch (Exception) { }
            try
            {
                if (inPlace)
                {
                    child = Path.Combine(OpenedFolder, "sp-" + tag + ".vhdx");
                    attachPath = child;
                    job.Log("Attaching the image through a throwaway child disk (the original is not changed)...");
                    DiskPart.AttachThroughChild(path, child);
                }
                else attachPath = CopyToPlainVhdAndAttach(job, path, ext, tag, out tempVhd);

                DiskInfo vd = null;
                for (int i = 0; i < 15 && vd == null; i++)
                {
                    Thread.Sleep(1000);
                    foreach (DiskInfo d in Inventory.List())
                        if (string.Equals(d.Location, attachPath, StringComparison.OrdinalIgnoreCase)) { vd = d; break; }
                }
                if (vd == null) { job.Log("The image did not show up as a drive - skipping the sysprep check."); return null; }
                if (vd.IsOffline) DiskPart.Online(vd.Number);

                string root = null;
                for (int i = 0; i < 8 && root == null; i++) { root = FindConfigRoot(vd.Number); if (root == null) Thread.Sleep(1000); }
                if (root == null) { job.Log("No readable Windows was found in the image - skipping the sysprep check."); return null; }
                string sw = Path.Combine(root, @"Windows\System32\config\SOFTWARE");
                string sy = Path.Combine(root, @"Windows\System32\config\SYSTEM");
                bool tg = File.Exists(Path.Combine(root, @"Windows\System32\Sysprep\Sysprep_succeeded.tag"));
                return OfflineLogin.ReadSysprep(job, File.Exists(sw) ? sw : null, File.Exists(sy) ? sy : null, tg);
            }
            catch (Exception ex) { job.Log("Sysprep check skipped: " + ex.Message.Split('\r')[0]); return null; }
            finally
            {
                if (attachPath != null && File.Exists(attachPath)) { try { DiskPart.Detach(attachPath); } catch (Exception) { } }
                if (child != null) { try { File.Delete(child); } catch (Exception) { } }
                if (tempVhd != null) { try { File.Delete(tempVhd); } catch (Exception) { } }
            }
        }

        // Volume roots to try as a DISM WIM read-only mount location, best first: a real fixed NTFS volume (most free
        // space), then a removable NTFS one, then the WinPE RAM drive (X:) as a last resort - that RAM drive is the one
        // that commonly refuses a WIM mount with error 5, which is why it is tried last rather than first.
        private static List<string> WimMountRoots()
        {
            List<string> roots = new List<string>();
            string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"X:\";
            foreach (DriveType want in new DriveType[] { DriveType.Fixed, DriveType.Removable })
            {
                List<DriveInfo> cands = new List<DriveInfo>();
                foreach (DriveInfo di in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!di.IsReady) continue;
                        if (string.Equals(di.Name, sysRoot, StringComparison.OrdinalIgnoreCase)) continue;
                        if (di.DriveType != want) continue;
                        if (!string.Equals(di.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)) continue;   // WIM mount needs NTFS
                        if (di.AvailableFreeSpace < 64L * 1024 * 1024) continue;                                    // room for mount metadata
                        cands.Add(di);
                    }
                    catch (Exception) { }
                }
                cands.Sort(delegate(DriveInfo a, DriveInfo b) { return b.AvailableFreeSpace.CompareTo(a.AvailableFreeSpace); });
                foreach (DriveInfo di in cands) if (!roots.Contains(di.Name)) roots.Add(di.Name);
            }
            if (!roots.Contains(sysRoot)) roots.Add(sysRoot);   // last resort: the WinPE RAM drive
            return roots;
        }

        private void StartApplyWim(string path, DiskInfo disk, bool legacy)
        {
            if (path.EndsWith(".swm", StringComparison.OrdinalIgnoreCase)) { Info("Split images (.swm) are not supported - use the single .wim file."); return; }
            LoadEditions(path, true);
            WimEdition edition = cbRsEdition.SelectedItem as WimEdition;
            if (edition == null) return;
            if (disk.HostsWindows) { Info("That is the drive Windows is running from - it cannot be used."); return; }
            char letter = RootLetter(path);
            if (letter != '\0' && HasLetter(disk, letter))
            {
                Info("The .wim file is stored on the drive you are about to erase. Pick a different drive, or move the file first.");
                return;
            }
            long needed = edition.Size + 3L * 1024 * 1024 * 1024;
            if (edition.Size > 0 && disk.Size < needed)
            {
                Info("That drive is too small: this image needs about " + Util.Size(needed) + " and the drive has " + Util.Size(disk.Size) + ".");
                return;
            }

            string details =
                "IMAGE:  " + Path.GetFileName(path) + "  -  " + edition.Name + "\r\n\r\n" +
                "TO:        " + disk + "\r\n\r\n" +
                "Everything on the TO drive will be permanently erased. Windows from the image is then unpacked onto it and the " +
                "drive is made bootable for " + (legacy ? "old PCs without UEFI (legacy BIOS)." : "UEFI PCs (all PCs that can run Windows 11).");
            if (Provisioning.Current.Enabled)
                details += "\r\n\r\nDEPLOYMENT SETTINGS ARE ON: after the restore an answer file" +
                           (Provisioning.Current.DriverPack ? ", this PC model's driver pack" : "") + " and the first-boot tasks are added.";
            if (!DiskGate.Confirm(this, disk, "Disk " + disk.Number + " will be completely erased.", details, path)) return;
            StartOp(delegate(Job j) { ApplyWimWork(j, path, edition, disk, legacy); });
        }

        // ---------------------------------------------------------------- open a backup / check a backup

        private static string OpenedFolder { get { return Path.Combine(Ventoy.AppDir, "opened"); } }

        private void StartOpenBackup()
        {
            string path = RestorePath();
            if (path.Length == 0) { Info("Choose the backup file first (Browse...)."); return; }
            if (Restic.RepoFromPick(path) != null) { Info("Copying single files out of an encrypted vault is not supported yet - restore the whole backup onto a spare drive, then copy from it."); return; }
            if (!File.Exists(path)) { Info("That file was not found."); return; }

            if (IsWimFile(path))
            {
                if (path.EndsWith(".swm", StringComparison.OrdinalIgnoreCase)) { Info("Split images (.swm) are not supported - use the single .wim file."); return; }
                LoadEditions(path, true);
                WimEdition edition = cbRsEdition.SelectedItem as WimEdition;
                if (edition == null) return;
                string folder = Path.Combine(OpenedFolder, "wim");
                StartOp(delegate(Job j)
                {
                    j.Cancelable = false;
                    if (Directory.Exists(folder) && Directory.GetFileSystemEntries(folder).Length > 0)
                    {
                        try { Wim.Unmount(folder); } catch (Exception) { }
                        if (Directory.GetFileSystemEntries(folder).Length > 0)
                            throw new IOException("The folder " + folder + " is not empty, so the image cannot be opened there. " +
                                                  "Restart the PC and try again.");
                    }
                    Directory.CreateDirectory(folder);
                    j.Log("Opening \"" + edition.Name + "\" from " + path + " (read-only)...");
                    Wim.MountReadOnly(j, path, edition.Index, folder);
                    j.Opened = folder;
                    j.OpenedIsWim = true;
                    j.OpenPath = folder;
                    j.Summary = "\"" + edition.Name + "\" is open (read-only) in\r\n" + folder + "\r\n\r\nCopy what you need, then press " +
                                "\"Close opened backup\". Nothing in the image can be changed.";
                });
                return;
            }

            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".vhd" && ext != ".vhdx")
            {
                // a raw .img cannot be attached by Windows; 7-Zip (free) can browse and extract from it
                string fm = FileRestore.SevenZipFm();
                if (fm != null)
                {
                    try { Process.Start(fm, "\"" + path + "\""); AppendLog("Opened " + Path.GetFileName(path) + " in 7-Zip to copy files out."); return; }
                    catch (Exception ex) { Info("7-Zip could not be started: " + ex.Message); return; }
                }
                Info("Windows cannot open a raw .img backup by itself. Put 7-Zip (free, 7zFM.exe) in a \"7-Zip\" folder next to " +
                     "DriveCloner.exe or in \\Tools\\7-Zip on the USB, and this button opens the image in it. Or restore it onto a spare drive.");
                return;
            }
            // .vhd (DriveCloner's own fixed ones, and dynamic ones) and Hyper-V .vhdx: opened through a child disk of the same kind
            string child = Path.Combine(OpenedFolder, "open-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ext);
            StartOp(delegate(Job j) { OpenVhdWork(j, path, child); });
        }

        private static void OpenVhdWork(Job job, string path, string child)
        {
            job.Cancelable = false;
            job.ShowBytes = false;
            job.Begin("Opening the backup", 0);
            Directory.CreateDirectory(Path.GetDirectoryName(child));
            HashSet<string> before = new HashSet<string>();
            foreach (DiskInfo d in Inventory.List()) before.Add(d.Identity);

            job.Log("Opening " + path + " (the file itself is not changed)...");
            DiskPart.AttachThroughChild(path, child);
            try
            {
                DiskInfo disk = null;
                for (int i = 0; i < 15 && disk == null; i++)
                {
                    Thread.Sleep(1000);
                    foreach (DiskInfo d in Inventory.List())
                    {
                        if (string.Equals(d.Location, child, StringComparison.OrdinalIgnoreCase)) { disk = d; break; }
                        if (disk == null && !before.Contains(d.Identity) && d.Bus.StartsWith("Virtual", StringComparison.Ordinal)) disk = d;
                    }
                }
                if (disk == null) throw new IOException("Windows opened the backup, but it did not show up as a drive.");
                if (disk.IsOffline)
                {
                    job.Log("The backup has the same disk ID as a drive that is connected. The opened copy gets a new ID; the backup file keeps its own.");
                    DiskPart.Online(disk.Number);
                }

                string letters = "";
                string root = null;
                for (int i = 0; i < 10 && root == null; i++)
                {
                    Thread.Sleep(1000);
                    DiskInfo now = Inventory.Find(disk.Number);
                    if (now == null) continue;
                    letters = now.Letters;
                    foreach (PartInfo p in now.Parts)
                    {
                        if (p.Letter == '\0') continue;
                        if (root == null || HasWindowsFolder(p.Letter)) root = p.Letter + ":\\";
                    }
                }
                job.Opened = child;
                job.OpenPath = root;
                job.Summary = root != null
                    ? "The backup is open as disk " + disk.Number + ": " + letters + ".\r\n\r\nCopy what you need, then press \"Close opened backup\". " +
                      "Anything you change there is thrown away when it is closed - the backup file stays exactly as it was."
                    : "The backup is open as disk " + disk.Number + ", but Windows gave none of its partitions a drive letter (they may be " +
                      "hidden, BitLocker-encrypted, or a file system Windows cannot read). Look at it in Disk Management, then press " +
                      "\"Close opened backup\".";
            }
            catch (Exception)
            {
                try { DiskPart.Detach(child); } catch (Exception) { }
                try { File.Delete(child); } catch (Exception) { }
                throw;
            }
        }

        // "Restore files": the in-app browser over the opened backup (the rescue USB has no Explorer). Ticked files are
        // copied out by a normal job; the browser comes back afterwards until the user closes the backup.
        private void ShowFileBrowser()
        {
            if (openedChild == null && openedMount == null) return;
            List<KeyValuePair<string, string>> roots = OpenedRoots();
            if (roots.Count == 0)
            {
                Info("The opened backup has no partition with a drive letter (hidden, BitLocker-encrypted, or a file system Windows " +
                     "cannot read). It will be closed.");
                CloseOpenedBackup();
                return;
            }
            string name = Path.GetFileName(RestorePath());
            List<string> items;
            string dest;
            bool skip;
            using (FileRestoreForm f = new FileRestoreForm(name, roots))
            {
                DialogResult r = f.ShowDialog(this);
                if (r != DialogResult.OK)
                {
                    if (f.KeepOpen) AppendLog("The backup stays open for Explorer - press \"Browse opened backup\" to close it.");
                    else CloseOpenedBackup();
                    return;
                }
                items = new List<string>(f.Picked);
                dest = f.Destination;
                skip = f.SkipExisting;
            }
            copyingOut = true;
            try { StartOp(delegate(Job j) { FileRestore.CopyOut(j, items, dest, skip); }, delegate { BeginInvoke(new Action(ShowFileBrowser)); }); }
            finally { copyingOut = false; }
        }

        private List<KeyValuePair<string, string>> OpenedRoots()
        {
            List<KeyValuePair<string, string>> roots = new List<KeyValuePair<string, string>>();
            if (openedMount != null)
            {
                roots.Add(new KeyValuePair<string, string>(openedMount, Path.GetFileName(RestorePath())));
                return roots;
            }
            try
            {
                foreach (DiskInfo d in Inventory.List())
                {
                    if (!string.Equals(d.Location, openedChild, StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (PartInfo p in d.Parts)
                    {
                        if (p.Letter == '\0') continue;
                        string root = p.Letter + ":\\", label = "";
                        try { label = new DriveInfo(root).VolumeLabel; } catch (Exception) { }
                        roots.Add(new KeyValuePair<string, string>(root, p.Letter + ":  " + (label.Length > 0 ? label : "Partition " + p.Number) +
                                                                         (HasWindowsFolder(p.Letter) ? " (Windows)" : "")));
                    }
                }
            }
            catch (Exception) { }
            return roots;
        }

        private void CloseOpenedBackup()
        {
            if (openedChild == null && openedMount == null) return;
            try
            {
                Cursor = Cursors.WaitCursor;
                if (openedChild != null)
                {
                    DiskPart.Detach(openedChild);
                    try { File.Delete(openedChild); } catch (Exception) { }
                    openedChild = null;
                }
                if (openedMount != null)
                {
                    Wim.Unmount(openedMount);
                    openedMount = null;
                }
                btnRsOpen.Text = "Restore files...";
                AppendLog("The opened backup was closed.");
                RefreshDisks(true);
            }
            catch (Exception ex)
            {
                Info("Could not close the opened backup: " + ex.Message.Split('\r')[0] +
                     "\r\n\r\nClose any Explorer window or program using it, then try again.");
            }
            finally
            {
                Cursor = Cursors.Default;
            }
        }

        private void StartCheckBackup()
        {
            string path = RestorePath();
            if (path.Length == 0) { Info("Choose the backup file first (Browse...)."); return; }
            if (Restic.RepoFromPick(path) != null) { StartVaultCheck(Restic.RepoFromPick(path)); return; }
            if (!File.Exists(path)) { Info("That file was not found."); return; }
            if (openedChild != null || openedMount != null) { Info("Press \"Close opened backup\" first."); return; }
            if (IsWimFile(path))
            {
                // Full check of a .wim: re-read it and compare with the checksum stored when it was captured (or create
                // one now if it has none). Restores no longer do this every time - they only do a 1-second check.
                string wim = path;
                StartOp(delegate(Job j)
                {
                    j.Begin("Verifying " + Path.GetFileName(wim), 0);
                    string bad = ImageHash.FullVerify(j, wim);
                    if (bad != null) { j.Summary = "NOT OK - " + bad; j.SummaryIsWarning = true; }
                    else j.Summary = "VERIFIED - " + Path.GetFileName(wim) + " matches its checksum; it is intact.";
                });
                return;
            }
            long length;
            ulong[] hashes;
            bool readable;
            try { readable = BackupCheck.TryRead(path, out length, out hashes); }
            catch (Exception ex) { Info("Could not read the check file: " + ex.Message); return; }
            if (!readable)
            {
                Info("There is no check file (" + Path.GetFileName(BackupCheck.PathFor(path)) + ") next to this backup, so it cannot be " +
                     "checked on its own. Backups made with this version of DriveCloner always get one - keep it next to the backup.");
                return;
            }
            long data = BackupDataLength(path);
            if (data != length)
            {
                Info("The backup is damaged: it holds " + Util.Size(Math.Max(0, data)) + " of drive data, but " + Util.Size(length) +
                     " was saved. Do not rely on it.");
                return;
            }
            StartOp(delegate(Job j) { CheckBackupWork(j, path, length, hashes); });
        }

        private static void CheckBackupWork(Job job, string path, long length, ulong[] hashes)
        {
            using (FileIO input = new FileIO(path, false))
            {
                job.Log("Checking " + path + "...");
                job.Begin("Checking the backup", length);
                CopyEngine.Verify(job, input, length, hashes);
            }
            if (job.MismatchBlocks > 0)
                throw new IOException("The backup is damaged: " + job.MismatchBlocks + " of its 4 MB blocks are not what was saved (the first " +
                    "one at byte " + job.FirstMismatch + "). Do not rely on it - make a new backup, and check the drive it is stored on.");
            job.Summary = "The backup is intact: every block reads back exactly as it was saved (" +
                          File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + ").";
        }

        private static void PickLetters(out char system, out char windows)
        {
            string used = "";
            foreach (DriveInfo d in DriveInfo.GetDrives()) used += char.ToUpperInvariant(d.Name[0]);
            system = '\0';
            windows = '\0';
            foreach (char c in "STUVRQPONMLKJIHGZYXW")
            {
                if (used.IndexOf(c) >= 0) continue;
                if (system == '\0') { system = c; continue; }
                windows = c;
                break;
            }
            if (windows == '\0') throw new IOException("No free drive letters are left on this PC. Nothing was erased.");
        }

        private static void ApplyWimWork(Job job, string wimPath, WimEdition edition, DiskInfo dst, bool legacy)
        {
            job.Begin("Checking the drive", 0);
            CheckUnchanged(dst, "destination");
            PreflightDest(dst, 1);
            char system, windows;
            PickLetters(out system, out windows);
            char sys = system, win = windows;
            string firmware = legacy ? "BIOS" : "UEFI";
            bool hasWindows = false;
            List<string> provisionProblems = new List<string>();
            SwapOptions swap = restoreSwap;
            SwapReport swapReport = null;
            if (swap != null && Provisioning.Current.Enabled && Provisioning.Current.DriverPack) swap.ModelPack = false;   // already added
            job.Note("Source", wimPath + "  [image " + edition.Index + ": " + edition.Name + "]");
            job.Note("Target", "Disk " + dst.Number + " - " + dst.Name + " - SN " + dst.Serial + " - " + Util.Size(dst.Size));
            job.Note("Verify", "quick check (size vs. stored checksum + readable header); full checksum verify only if DISM fails - use \"Check this backup\" for a full check");

            Guarded(job, delegate
            {
                job.Cancelable = false;
                job.Begin("Preparing the drive", 0);
                job.Log("Erasing disk " + dst.Number + " and creating the partitions Windows needs...");
                job.DestinationErased = true;
                try
                {
                    DiskPart.PrepareWindowsDisk(dst.Number, firmware, sys, win);
                }
                catch (IOException ex)
                {
                    if (legacy) throw;
                    job.Log("The UEFI layout was refused (" + ex.Message.Split('\r')[0] + ") - using the layout for USB sticks.");
                    firmware = "ALL";
                    DiskPart.PrepareWindowsDisk(dst.Number, firmware, sys, win);
                }

                job.Cancelable = true;
                job.Log("Unpacking \"" + edition.Name + "\" from " + wimPath + "...");
                Wim.Apply(job, wimPath, edition.Index, win + ":\\");
                job.Cancelable = false;

                hasWindows = Directory.Exists(win + ":\\Windows\\System32");
                if (hasWindows)
                {
                    Wim.MakeBootable(job, win + ":\\", sys, firmware);
                    job.Log("Boot files written (" + firmware + ").");
                    // answer file, first-boot tasks, provisioning package and the model's driver pack (only when switched on)
                    provisionProblems = Provisioning.Apply(job, win + ":\\", Provisioning.Current, wimPath);
                    if (swap != null) swapReport = HardwareSwap.Apply(job, win + ":\\", swap, wimPath);
                }
                try { DiskPart.RemoveLetter(sys); } catch (Exception) { }
            });

            StringBuilder sum = new StringBuilder();
            if (hasWindows)
            {
                sum.Append("\"" + edition.Name + "\" is now on disk " + dst.Number + " and the drive is bootable (" +
                    (firmware == "UEFI" ? "UEFI" : (firmware == "BIOS" ? "legacy BIOS" : "UEFI and legacy BIOS")) + ").");
            }
            else
            {
                sum.Append("\"" + edition.Name + "\" was unpacked onto disk " + dst.Number + " (as drive " + win + ":). " +
                    "It had no Windows folder, so no boot files were written.");
            }
            if (hasWindows && Provisioning.Current.Enabled)
            {
                if (provisionProblems.Count == 0) sum.Append("\r\n\r\nDeployment settings were applied (answer file, first-boot tasks" +
                                                             (Provisioning.Current.DriverPack ? ", driver pack if one matched" : "") + ").");
                else
                {
                    sum.Append("\r\n\r\nDEPLOYMENT SETTINGS - please check:");
                    foreach (string p in provisionProblems) sum.Append("\r\n  - ").Append(p);
                    job.SummaryIsWarning = true;
                }
            }
            if (swapReport != null)
            {
                sum.Append("\r\n\r\n").Append(swapReport.Text());
                if (swapReport.Problems.Count > 0) job.SummaryIsWarning = true;
            }
            job.Summary = sum.ToString();
        }

        private static void CaptureWimWork(Job job, VolumeItem volume, string wimPath, string name, bool smallest)
        {
            CaptureWimWork(job, volume, wimPath, name, smallest, false);
        }

        private static void CaptureWimWork(Job job, VolumeItem volume, string wimPath, string name, bool smallest, bool append)
        {
            append = append && File.Exists(wimPath);
            job.Log((append ? "Adding " : "Saving ") + volume.Root + (append ? " as a new image to " : " into ") + wimPath + "...");
            if (append)
            {
                // An append never deletes the existing file - if it fails, the earlier images are still there.
                long before = new FileInfo(wimPath).Length;
                Wim.Append(job, volume.Root, wimPath, name);
                job.Log("Added as a new image; the file grew by " + Util.Size(Math.Max(0, new FileInfo(wimPath).Length - before)) + ".");
            }
            else
            {
                bool complete = false;
                try
                {
                    if (File.Exists(wimPath)) File.Delete(wimPath);
                    Wim.Capture(job, volume.Root, wimPath, name, smallest, false);   // sidecar handled after, so Cancel can't delete the .wim
                    complete = true;
                }
                finally
                {
                    if (!complete)
                    {
                        try { File.Delete(wimPath); } catch (Exception) { }
                    }
                }
                // The .wim is complete and safe now. Offer the optional checksum (skip/cancel cannot delete the image).
                MaybeWriteChecksum(job, wimPath);
            }
            string folder = Path.GetDirectoryName(wimPath);
            bool kit = RestoreKit.Write(folder);
            StringBuilder sum = new StringBuilder(volume.Root + (append ? " was added as a new image to\r\n" : " was saved to\r\n") + wimPath +
                                                  "  (" + Util.Size(new FileInfo(wimPath).Length) + ")");
            if (append)
            {
                sum.Append("\r\n\r\nWhen restoring, pick the version by its name/date in the \"Edition\" list.");
                try
                {
                    List<WimEdition> versions = Wim.Editions(wimPath);
                    sum.Append("\r\n\r\nThe file now holds " + versions.Count + " version" + (versions.Count == 1 ? "" : "s") + ":");
                    int from = Math.Max(0, versions.Count - 5);
                    if (from > 0) sum.Append("\r\n   ... (" + from + " older)");
                    for (int i = from; i < versions.Count; i++) sum.Append("\r\n   " + versions[i].Index + ". " + versions[i].Name);
                }
                catch (Exception) { }
            }
            sum.Append("\r\n\r\nTo put it onto a drive: the \"Restore a backup\" tab here.");
            if (kit)
                sum.Append("\r\n\r\nTo restore it from the boot menu on any PC: start that PC from your boot USB, open a command window " +
                           "(Ctrl+Alt+F2 in Rescuezilla) and run " + RestoreKit.ScriptName + " from the same folder. See \"" +
                           RestoreKit.ReadmeName + "\" there.");
            job.Summary = sum.ToString();
        }

        // ---------------------------------------------------------------- Ventoy / boot USB

        private void StartVentoyInstall()
        {
            DiskInfo dst = cbVt.SelectedItem as DiskInfo;
            if (dst == null) { Info("Pick the drive to set up first."); return; }
            if (dst.HostsWindows) { Info("That is the drive Windows is running from - it cannot be used."); return; }
            if (dst.Size < 256L * 1024 * 1024) { Info("That drive is too small for Ventoy."); return; }

            long reserveMb = 0;
            if (chkImagesPart.Checked)
            {
                long keepBytes = (long)nudIsoGb.Value * 1024L * 1024 * 1024;
                long imagesBytes = dst.Size - keepBytes - 256L * 1024 * 1024;
                if (imagesBytes < 4L * 1024 * 1024 * 1024)
                {
                    Info("With " + nudIsoGb.Value + " GB kept for boot ISO files, less than 4 GB would be left for the IMAGES partition. " +
                         "Lower the ISO space or untick the IMAGES partition.");
                    return;
                }
                reserveMb = imagesBytes / (1024L * 1024);
            }

            string details =
                "DRIVE:  " + dst + "\r\n\r\n" +
                "Everything on this drive will be permanently erased. Ventoy will be installed so a PC can boot from it and " +
                "pick from any ISO files you copy onto it." +
                (reserveMb > 0
                    ? "\r\n\r\nThe drive will be split into two partitions: a " + nudIsoGb.Value + " GB \"Ventoy\" partition for boot " +
                      "ISO files, and an NTFS \"IMAGES\" partition (" + Util.Size(reserveMb * 1024L * 1024) + ") for backups."
                    : "");
            if (!DiskGate.Confirm(this, dst, "Disk " + dst.Number + " will be completely erased.", details, null)) return;

            bool gpt = chkGpt.Checked;
            bool sb = chkSecureBoot.Checked;
            StartOp(delegate(Job j) { VentoyWork(j, dst, gpt, sb, reserveMb); });
        }

        private static void VentoyWork(Job job, DiskInfo dst, bool gpt, bool secureBoot, long reserveMb)
        {
            job.Begin("Checking the drive", 0);
            CheckUnchanged(dst, "target");

            string exe = Ventoy.Ensure(job);
            job.ThrowIfCancelled();

            job.Log("Installing Ventoy onto disk " + dst.Number + "...");
            job.DestinationErased = true;
            Ventoy.Install(job, exe, dst.Number, gpt, secureBoot, reserveMb);

            job.Begin("Waiting for Windows to mount the drive", 0);
            string root = Ventoy.WaitForLabelled(dst.Number, "Ventoy");

            string imagesRoot = null;
            if (reserveMb > 0)
            {
                job.Begin("Creating the IMAGES partition", 0);
                job.Log("Creating and formatting the IMAGES partition...");
                try
                {
                    DiskPart.CreateImagesPartition(dst.Number);
                    imagesRoot = Ventoy.WaitForLabelled(dst.Number, "IMAGES");
                }
                catch (Exception ex)
                {
                    job.Log("Could not create the IMAGES partition: " + ex.Message.Split('\r')[0]);
                }
            }

            StringBuilder sum = new StringBuilder();
            sum.Append("Ventoy is installed on disk ").Append(dst.Number).Append(".");
            if (root != null)
            {
                sum.Append("\r\n\r\nIts boot partition is mounted as ").Append(root)
                   .Append(". Copy your ISO files there (or use \"2. Add ISO / WIM files...\").");
            }
            if (reserveMb > 0)
            {
                if (imagesRoot != null)
                    sum.Append("\r\n\r\nThe IMAGES partition is mounted as ").Append(imagesRoot).Append(" - save backups there.");
                else
                    sum.Append("\r\n\r\nThe IMAGES partition could not be created automatically; open Disk Management and format the unallocated space on disk ")
                       .Append(dst.Number).Append(" as NTFS.");
            }
            sum.Append("\r\n\r\nPress \"3. Add backup / restore tool (Rescuezilla)\" next so the boot menu can also back up, restore and clone drives on any PC.");
            job.Summary = sum.ToString();
        }

        private void OpenRamTest()
        {
            string root = VentoyRoot(), to;
            using (RamTestForm f = new RamTestForm(root)) { f.ShowDialog(this); to = f.DownloadTo; }
            if (to == null) return;
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string existing = MemTest.FindExisting(to);
            StartOp(delegate(Job j)
            {
                string path = MemTest.Download(j, to);
                if (existing != null && !string.Equals(existing, path, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(existing); } catch (Exception) { }
                }
                j.Summary = Path.GetFileName(path) + " is now on " + to + ".\r\n\r\n" +
                    "Boot the PC from this USB drive and pick memtest86plus from the menu. Let it finish at least one full pass; " +
                    "any red error line means the RAM (or its settings, such as XMP/EXPO) is faulty. " +
                    "If it does not start with Secure Boot on, turn Secure Boot off for the test.";
            });
        }

        private void StartAddRescue()
        {
            string root = VentoyRoot();
            if (root == null)
            {
                Info("No Ventoy drive was found. Plug it in, or run \"1. Set up the drive\" first.");
                return;
            }
            string existing = RescueTool.FindExisting(root);
            if (existing != null)
            {
                if (MessageBox.Show(this, Path.GetFileName(existing) + " is already on " + root + ". Download the latest Rescuezilla anyway?",
                    "DriveCloner", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            }
            StartOp(delegate(Job j)
            {
                string path = RescueTool.Download(j, root);
                if (existing != null && !string.Equals(existing, path, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(existing); } catch (Exception) { }
                }
                j.Summary = Path.GetFileName(path) + " is now on " + root + ".\r\n\r\n" +
                    "Boot any PC from this USB drive and pick Rescuezilla from the menu to back up, restore or clone its drives.";
            });
        }

        private void UseLocalVentoyZip()
        {
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Select the Ventoy Windows zip file";
                dlg.Filter = "Ventoy zip (ventoy-*-windows.zip)|ventoy-*-windows.zip|Zip files (*.zip)|*.zip";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    Cursor = Cursors.WaitCursor;
                    string exe = Ventoy.Unpack(dlg.FileName);
                    AppendLog("Unpacked Ventoy from " + dlg.FileName + " to " + Path.GetDirectoryName(exe));
                    Info("Ventoy is ready. Now press \"1. Set up the drive (erases it)\".");
                }
                catch (Exception ex)
                {
                    Info("Could not use that zip file:\r\n\r\n" + ex.Message);
                }
                finally
                {
                    Cursor = Cursors.Default;
                }
            }
        }

        private string VentoyRoot()
        {
            DiskInfo picked = cbVt.SelectedItem as DiskInfo;
            if (picked != null)
            {
                string r = Ventoy.FindDataDrive(picked.Number);
                if (r != null) return r;
            }
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.IsReady && string.Equals(d.VolumeLabel, "Ventoy", StringComparison.OrdinalIgnoreCase))
                        return d.Name;
                }
                catch (Exception) { }
            }
            return null;
        }

        private string ImagesRoot()
        {
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.IsReady && string.Equals(d.VolumeLabel, "IMAGES", StringComparison.OrdinalIgnoreCase))
                        return d.Name;
                }
                catch (Exception) { }
            }
            return null;
        }

        private static bool HasLetter(DiskInfo d, char letter)
        {
            foreach (PartInfo p in d.Parts)
                if (p.Letter == letter) return true;
            return false;
        }

        private static char RootLetter(string path)
        {
            string root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':') return '\0';
            return char.ToUpperInvariant(root[0]);
        }

        private void StartSaveImage(DiskInfo src, string path, bool verify, bool skipBad)
        {
            char letter = RootLetter(path);
            if (letter != '\0' && HasLetter(src, letter))
            {
                Info("The backup cannot be saved onto the drive that is being backed up. Choose a place on another drive.");
                return;
            }
            if (!EnsureFolder(path)) return;
            if (letter != '\0')
            {
                try
                {
                    DriveInfo di = new DriveInfo(letter + ":\\");
                    if (string.Equals(di.DriveFormat, "FAT32", StringComparison.OrdinalIgnoreCase) && src.Size > 4294967296L)
                    {
                        Info("Drive " + letter + ": is formatted FAT32, which cannot hold a file bigger than 4 GB. Save the image to an NTFS or exFAT drive.");
                        return;
                    }
                    long free = di.AvailableFreeSpace;
                    if (free < src.Size)
                    {
                        if (MessageBox.Show(this, "Drive " + letter + ": has " + Util.Size(free) + " free, which is smaller than the whole drive (" +
                            Util.Size(src.Size) + "). Empty space is not written, so the file can be smaller, but it may run out of room. Try anyway?",
                            "DriveCloner", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                    }
                }
                catch (Exception) { }
            }
            ResumeJournal resume = null;
            if (File.Exists(path))
            {
                ResumeJournal j0 = ResumeJournal.TryLoad(ResumeJournal.BackupPath(path));
                if (j0 != null && j0.Kind == "backup" && j0.Done > 0 && !j0.Live && j0.DiskKey == ResumeJournal.KeyFor(src))
                {
                    DialogResult a = MessageBox.Show(this, Path.GetFileName(path) + " is an UNFINISHED backup of this drive, stopped at " +
                        j0.Progress() + ".\r\n\r\n" +
                        "Yes - CONTINUE from there (only the rest is read and saved).\r\n" +
                        "No - start over and replace it.\r\n\r\n" +
                        "Continue only if this drive was not used (started, written to) since then.",
                        "DriveCloner - continue the backup?", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (a == DialogResult.Cancel) return;
                    if (a == DialogResult.Yes) resume = j0;
                }
                else if (MessageBox.Show(this, Path.GetFileName(path) + " already exists and will be replaced.", "DriveCloner",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            }
            StartOp(delegate(Job j) { SaveImageWork(j, src, path, verify, skipBad, resume); });
        }

        private void StartRestoreImage(DiskInfo dst, string path, bool verify)
        {
            ResumeJournal unfinished = ResumeJournal.TryLoad(ResumeJournal.BackupPath(path));
            if (unfinished != null && unfinished.Kind == "backup")
            {
                Info("This backup was never finished (it stopped at " + unfinished.Progress() + "), so it cannot be restored.\r\n\r\n" +
                     "Run the same backup again on the \"Back up a drive\" tab to finish it first.");
                return;
            }
            long length = BackupDataLength(path);
            if (Vhd.IsVhdName(path) && length < 0)
            {
                Info("This .vhd is not a fixed-size virtual disk (such as the ones DriveCloner makes), or it is open in another program.");
                return;
            }
            if (!Vhd.IsVhdName(path) && (length <= 0 || length % 512 != 0))
            {
                Info("This file does not look like a whole-drive image (its size is not a whole number of 512-byte sectors).");
                return;
            }
            if (dst.HostsWindows) { Info("That is the drive Windows is running from - it cannot be used."); return; }
            if (dst.Size < length)
            {
                Info("The drive (" + Util.Size(dst.Size) + ") is smaller than the image (" + Util.Size(length) +
                     "). Restore onto a drive at least as big.");
                return;
            }
            if (dst.SectorSize > 512 && length % dst.SectorSize != 0)
            {
                Info("This image does not fit the " + dst.SectorSize + "-byte sectors of the destination drive.");
                return;
            }
            char letter = RootLetter(path);
            if (letter != '\0' && HasLetter(dst, letter))
            {
                Info("The image file is stored on the drive you are about to erase. Pick a different drive, or move the image file first.");
                return;
            }

            string details =
                "IMAGE:  " + path + "  (" + Util.Size(length) + ")\r\n\r\n" +
                "TO:        " + dst + "\r\n\r\n" +
                "Everything on the TO drive will be permanently erased and replaced by the contents of the image.";
            string resumeFile;
            ResumeJournal resume = ResumePoint.FindRestore(path, dst, out resumeFile);
            if (resume != null)
            {
                DialogResult a = MessageBox.Show(this, "A restore of this image onto this drive stopped at " + resume.Progress() + ".\r\n\r\n" +
                    "Yes - CONTINUE from there.\r\n" +
                    "No - start the restore over from the beginning.",
                    "DriveCloner - continue the restore?", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (a == DialogResult.Cancel) return;
                if (a == DialogResult.No) { ResumeJournal.Delete(resumeFile); resume = null; resumeFile = null; }
                else details += "\r\n\r\nThe unfinished restore continues from " + resume.Progress() + ".";
            }
            if (!DiskGate.Confirm(this, dst, "Disk " + dst.Number + " will be completely erased.", details, path)) return;
            StartOp(delegate(Job j)
            {
                j.Note("Source", path);
                j.Note("Target", "Disk " + dst.Number + " - " + dst.Name + " - SN " + dst.Serial + " - " + Util.Size(dst.Size));
                if (resume != null) j.Note("Resumed", resume.Progress());
                RestoreImageWork(j, path, dst, verify, resume, resumeFile);
            });
        }

        private void StartAddImages()
        {
            string root = VentoyRoot();
            if (root == null)
            {
                Info("No Ventoy drive was found. Plug it in, or run \"1. Set up the drive\" first.");
                return;
            }

            string[] files;
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Select ISO or WIM files to put on the boot drive";
                dlg.Filter = "Boot images (*.iso;*.wim;*.img;*.vhd;*.vhdx)|*.iso;*.wim;*.img;*.vhd;*.vhdx|All files (*.*)|*.*";
                dlg.Multiselect = true;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                files = dlg.FileNames;
            }

            long total = 0;
            bool hasWim = false;
            foreach (string f in files)
            {
                total += new FileInfo(f).Length;
                if (string.Equals(Path.GetExtension(f), ".wim", StringComparison.OrdinalIgnoreCase)) hasWim = true;
            }
            long free = new DriveInfo(root).AvailableFreeSpace;
            if (total > free)
            {
                Info("Those files need " + Util.Size(total) + " but " + root + " only has " + Util.Size(free) + " free.");
                return;
            }

            StartOp(delegate(Job j) { CopyImagesWork(j, files, root, total, hasWim); });
        }

        private static void CopyImagesWork(Job job, string[] files, string root, long total, bool hasWim)
        {
            string pluginNote = hasWim ? Ventoy.EnsureWimPlugin(job, root) : null;

            job.Begin("Copying image files to " + root, total);
            byte[] buffer = new byte[CopyEngine.Chunk];
            foreach (string src in files)
            {
                job.ThrowIfCancelled();
                string dst = Path.Combine(root, Path.GetFileName(src));
                job.Log("Copying " + Path.GetFileName(src) + " (" + Util.Size(new FileInfo(src).Length) + ") to " + dst);
                using (FileStream input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan))
                using (FileStream output = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    int got;
                    while ((got = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        job.ThrowIfCancelled();
                        output.Write(buffer, 0, got);
                        job.Add(got);
                    }
                    output.Flush(true);
                }
            }
            StringBuilder sum = new StringBuilder("Copied " + files.Length + " file(s) to " + root + ".\r\n\r\n" +
                "Restart a PC and choose this drive in its boot menu (usually F12, F11, F8 or Esc at power-on) to start from them.");
            if (pluginNote != null)
            {
                job.SummaryIsWarning = true;
                sum.Append("\r\n\r\n").Append(pluginNote);
            }
            job.Summary = sum.ToString();
        }

        // ---------------------------------------------------------------- runner and progress

        // Optional callback run on the UI thread after an operation finishes successfully (e.g. refresh a list).
        private Action jobDone;

        private void StartOp(Action<Job> work)
        {
            StartOp(work, null);
        }

        private void StartOp(Action<Job> work, Action onSuccessUi)
        {
            if (job != null) return;
            if (!copyingOut && (openedChild != null || openedMount != null))
            {
                Info("A backup is currently open to copy files out. Press \"Close opened backup\" first.");
                return;
            }
            jobDone = onSuccessUi;
            Job current = new Job();
            // Let the background job pop a blocking OK/Cancel box on the UI thread (used e.g. for the optional checksum).
            current.AskYesNo = delegate(string title, string text)
            {
                try
                {
                    return (bool)this.Invoke(new Func<bool>(delegate
                    {
                        return MessageBox.Show(this, text, title, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;
                    }));
                }
                catch (Exception) { return true; }   // if the UI can't be reached, don't block the pipeline
            };
            job = current;
            lastPhase = "";
            lastDone = 0;
            lastSample = DateTime.UtcNow;
            speed = 0;

            SetBusy(true);
            progress.Begin();
            jobStarted = DateTime.UtcNow;
            bar.Style = ProgressBarStyle.Marquee;
            lblStatus.Text = "Starting...";
            Taskbar.State(this, Taskbar.Busy);
            timer.Start();

            Thread t = new Thread(delegate()
            {
                Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED);
                try
                {
                    work(current);
                }
                catch (OperationCanceledException)
                {
                    current.Cancelled = true;
                    current.Log("Cancelled.");
                }
                catch (Exception ex)
                {
                    current.Error = ex.Message;
                    current.Log("ERROR: " + ex.Message);
                }
                finally
                {
                    Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
                    current.Finished = true;
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void OnTick()
        {
            Job current = job;
            if (current == null) return;

            string line;
            while (current.TryTakeLog(out line))
                AppendLog(line);
            while (current.TryTakeUiLog(out line))
                AppendLogUiOnly(line);

            btnCancel.Enabled = current.Cancelable && !current.CancelRequested && !current.Finished;

            if (current.Finished)
            {
                timer.Stop();
                job = null;
                SetBusy(false);
                progress.Visible = false;
                bar.Style = ProgressBarStyle.Blocks;

                // A per-operation success callback (e.g. refresh the account list). Taken once, run only on success.
                Action onSuccessCb = jobDone;
                jobDone = null;

                // Every finished operation leaves a report (what / when / source / target / result / log) in <AppDir>\reports.
                string reportFile = JobReport.Write(current, RedactSecrets);
                if (reportFile != null) AppendLog("Job report saved: " + reportFile);

                if (current.Error != null)
                {
                    bar.Value = 0;
                    Text = Title;
                    Taskbar.State(this, Taskbar.Error);
                    Taskbar.Value(this, 1, 1);
                    Taskbar.Flash(this);
                    lblStatus.Text = "Stopped because of an error.";
                    ShowDetails(true);
                    MessageBox.Show(this, current.Error, "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    Taskbar.State(this, Taskbar.None);
                    RefreshDisks(true);
                }
                else if (current.Cancelled)
                {
                    bar.Value = 0;
                    Text = Title;
                    Taskbar.State(this, Taskbar.None);
                    lblStatus.Text = "Cancelled.";
                    RefreshDisks(true);
                }
                else
                {
                    bar.Value = bar.Maximum;
                    Text = Title;
                    Taskbar.State(this, Taskbar.Normal);
                    Taskbar.Value(this, 1, 1);
                    Taskbar.Flash(this);
                    lblStatus.Text = "Done.";
                    if (current.Opened != null)
                    {
                        if (current.OpenedIsWim) openedMount = current.Opened;
                        else openedChild = current.Opened;
                        btnRsOpen.Text = "Browse opened backup";
                    }
                    if (chkShutdown.Checked)
                    {
                        ShutDown();
                        return;
                    }
                    bool browse = current.Opened != null && current.OpenPath != null;   // an opened backup: the file browser takes over
                    if (current.Summary != null && !browse)
                        MessageBox.Show(this, current.Summary, "DriveCloner", MessageBoxButtons.OK,
                            current.SummaryIsWarning ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
                    if (browse) BeginInvoke(new Action(ShowFileBrowser));
                    else if (current.OpenPath != null)
                    {
                        try { Process.Start("explorer.exe", "\"" + current.OpenPath + "\""); } catch (Exception) { }
                    }
                    Taskbar.State(this, Taskbar.None);
                    RefreshDisks(true);
                    UpdateRecoveryDriveStatus();
                    if (onSuccessCb != null) { try { onSuccessCb(); } catch (Exception) { } }
                }
                return;
            }

            long total = current.Total;
            long done = current.Done;
            string phase = current.Phase;

            if (phase != lastPhase)
            {
                lastPhase = phase;
                lastDone = done;
                lastSample = DateTime.UtcNow;
                speed = 0;
            }

            // The progress screen replaces the (disabled) page once the operation has run for a moment - quick ones
            // such as refreshing a list never flash it.
            if (!progress.Visible && (DateTime.UtcNow - jobStarted).TotalSeconds >= 0.8)
            {
                progress.Visible = true;
                progress.BringToFront();
            }
            if (progress.Visible)
            {
                string from = "", to = "";
                foreach (KeyValuePair<string, string> note in current.Notes())
                {
                    if (note.Key == "Source") from = note.Value;
                    else if (note.Key == "Target") to = note.Value;
                }
                progress.SetEnds(from, to);
            }

            if (total <= 0)
            {
                progress.Report(phase, 0, 0, 0, false, current.CancelRequested);
                bar.Style = ProgressBarStyle.Marquee;
                Text = phase + " - " + Title;
                Taskbar.State(this, Taskbar.Busy);
                lblStatus.Text = current.CancelRequested ? "Cancelling..." : phase + "...";
                return;
            }

            bar.Style = ProgressBarStyle.Blocks;
            int permille = (int)Math.Max(0, Math.Min(1000, done * 1000L / total));
            bar.Value = permille;
            Text = (permille / 10).ToString(CultureInfo.InvariantCulture) + "% - " + phase + " - " + Title;
            Taskbar.State(this, Taskbar.Normal);
            Taskbar.Value(this, done, total);

            DateTime now = DateTime.UtcNow;
            double dt = (now - lastSample).TotalSeconds;
            if (dt >= 1.5 && done >= lastDone)
            {
                double instant = (done - lastDone) / dt;
                speed = speed <= 0 ? instant : speed * 0.7 + instant * 0.3;
                lastDone = done;
                lastSample = now;
            }

            StringBuilder status = new StringBuilder();
            status.Append(phase).Append(": ");
            if (current.ShowBytes)
                status.Append(Util.Size(done)).Append(" of ").Append(Util.Size(total));
            status.Append(" (").Append((permille / 10.0).ToString("0.0", CultureInfo.InvariantCulture)).Append("%)");
            if (current.ShowBytes && speed > 0 && done < total)
            {
                status.Append("  -  ").Append(Util.Size((long)speed)).Append("/s");
                string eta = Util.Duration((total - done) / speed);
                if (eta.Length > 0) status.Append(", about ").Append(eta).Append(" left");
            }
            if (current.CancelRequested) status.Append("  -  cancelling...");
            lblStatus.Text = status.ToString();
            progress.Report(phase, done, total, speed, current.ShowBytes, current.CancelRequested);
        }

        private void SetBusy(bool busy)
        {
            foreach (TabPage p in tabs.TabPages) p.Enabled = !busy;
            btnCancel.Enabled = busy;
            bar.Visible = btnCancel.Visible = busy;   // idle: no empty progress bar or greyed-out Cancel under the page
        }

        // Restarts or powers off the machine. WinPE has no shutdown.exe - it uses wpeutil.
        private static void PowerAction(bool restart, int delaySeconds)
        {
            ProcessStartInfo psi;
            if (WinPeBuilder.IsWinPe())
                psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wpeutil.exe"), restart ? "reboot" : "shutdown");
            else
                psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
                    (restart ? "/r" : "/s") + " /t " + delaySeconds + " /c \"DriveCloner\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            Process.Start(psi);
        }

        private void RestartNow()
        {
            bool busy = job != null && !job.Finished;
            string msg = busy
                ? "An operation is STILL RUNNING.\r\n\r\nRestarting now will interrupt it - a disk being written or restored can be left half-done and unbootable.\r\n\r\nRestart anyway?"
                : "Restart this PC now?" +
                  (WinPeBuilder.IsWinPe() ? "\r\n\r\nIf you just restored Windows and want to boot it, remove the USB stick (or pick the internal disk in the boot menu)." : "");
            if (MessageBox.Show(this, msg, "DriveCloner - Restart", MessageBoxButtons.YesNo,
                    busy ? MessageBoxIcon.Warning : MessageBoxIcon.Question,
                    busy ? MessageBoxDefaultButton.Button2 : MessageBoxDefaultButton.Button1) != DialogResult.Yes) return;
            AppendLog("Restarting the PC...");
            try { PowerAction(true, 0); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "The PC could not be restarted automatically:\r\n\r\n" + ex.Message +
                    (WinPeBuilder.IsWinPe() ? "\r\n\r\nClose DriveCloner and type:  wpeutil reboot" : ""),
                    "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ShutDown()
        {
            AppendLog("Shutting down as requested...");
            try
            {
                PowerAction(false, 10);
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "The operation finished, but Windows could not be shut down automatically:\r\n\r\n" + ex.Message,
                    "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void AppendLog(string line)
        {
            string stamp = DateTime.Now.ToString("HH:mm:ss  ", CultureInfo.InvariantCulture);
            txtLog.AppendText(stamp + line + "\r\n");
            // Keep credential hashes out of the on-disk log (they still show on screen and in the .pwdump).
            try { File.AppendAllText(LogPath, stamp + RedactSecrets(line) + "\r\n", Encoding.UTF8); } catch (Exception) { }
        }

        // UI-only line (recovered plaintext passwords) - shown on screen, never written to disk.
        private void AppendLogUiOnly(string line)
        {
            txtLog.AppendText(DateTime.Now.ToString("HH:mm:ss  ", CultureInfo.InvariantCulture) + line + "\r\n");
        }

        private static string RedactSecrets(string line)
        {
            return Regex.Replace(line, "[0-9a-fA-F]{32}", "<hash redacted>");
        }

        private void Info(string message)
        {
            MessageBox.Show(this, message, "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // ---------------------------------------------------------------- scheduled backups (see Schedule.cs)

        // Entry points for scheduled and command-line backups: exactly the same work as the "Back up a drive" page.
        internal static void RunImageBackup(Job job, DiskInfo src, string path, bool verify, bool skipBad)
        {
            SaveImageWork(job, src, path, verify, skipBad);
        }

        internal static void RunWimBackup(Job job, VolumeItem volume, string path, string name, bool smallest)
        {
            CaptureWimWork(job, volume, path, name, smallest, false);
        }

        private const string ScheduleTitle = "Scheduled backups";
        private readonly ScheduleView schedules = new ScheduleView();
        private readonly Button btnScNew = new FluentButton(), btnScEdit = new FluentButton(), btnScRun = new FluentButton(), btnScDelete = new FluentButton();

        private TabPage BuildScheduleTab()
        {
            TabPage page = new TabPage(ScheduleTitle);
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;

            schedules.SetBounds(0, 0, PageSize.Width, PageSize.Height - 44);
            schedules.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            schedules.SelectionChanged += delegate { UpdateScheduleButtons(); };
            schedules.Activated += delegate { if (btnScEdit.Enabled) EditSchedule(schedules.Selected); };

            bool pe = BackupPlans.SafeIsWinPe();
            btnScNew.Text = "New schedule";
            btnScNew.SetBounds(12, PageSize.Height - 38, 130, 30);
            btnScNew.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnScNew.Enabled = !pe;
            ((FluentButton)btnScNew).Primary = true;
            btnScNew.Click += delegate { EditSchedule(null); };

            btnScEdit.Text = "Edit...";
            btnScEdit.SetBounds(150, PageSize.Height - 38, 90, 30);
            btnScEdit.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnScEdit.Click += delegate { EditSchedule(schedules.Selected); };

            btnScRun.Text = "Run now";
            btnScRun.SetBounds(248, PageSize.Height - 38, 90, 30);
            btnScRun.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnScRun.Click += delegate { RunScheduleNow(schedules.Selected); };

            btnScDelete.Text = "Delete";
            btnScDelete.SetBounds(346, PageSize.Height - 38, 90, 30);
            btnScDelete.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnScDelete.Click += delegate { DeleteSchedule(schedules.Selected); };

            page.Controls.AddRange(new Control[] { schedules, btnScNew, btnScEdit, btnScRun, btnScDelete });
            UpdateScheduleButtons();
            return page;
        }

        private void RefreshSchedules()
        {
            try { schedules.SetPlans(BackupPlans.LoadAll()); } catch (Exception) { schedules.SetPlans(null); }
        }

        private void UpdateScheduleButtons()
        {
            BackupPlan p = schedules.Selected;
            bool pe = BackupPlans.SafeIsWinPe();
            btnScEdit.Enabled = p != null && !p.Foreign && !pe;
            btnScDelete.Enabled = p != null && !p.Foreign && !pe;
            btnScRun.Enabled = p != null && job == null;
        }

        private void EditSchedule(BackupPlan p)
        {
            if (!TaskSched.Available) { Info("Windows Task Scheduler is not available here, so schedules can only be made in the PC's normal Windows."); return; }
            using (ScheduleForm f = new ScheduleForm(p, allDisks))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                AppendLog("Scheduled backup \"" + f.Result.Name + "\" saved: " + f.Result.WhenText.ToLowerInvariant() + ", " + f.Result.WhatText +
                          " to " + f.Result.Folder + ". Next run: " + f.Result.NextRun(DateTime.Now).ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture) + ".");
            }
            RefreshSchedules();
        }

        private void DeleteSchedule(BackupPlan p)
        {
            if (p == null) return;
            if (MessageBox.Show(this, "Delete the schedule \"" + p.Name + "\"?\r\n\nBackups it already made are kept.", "DriveCloner",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            TaskSched.Remove(p);
            try { BackupPlans.Delete(p); }
            catch (Exception ex) { Info("Could not delete the schedule file: " + ex.Message); }
            RefreshSchedules();
        }

        private void RunScheduleNow(BackupPlan p)
        {
            if (p == null) return;
            StartOp(delegate(Job j) { PlanRunner.Run(j, p); });
            // Show the new "last run" (OK or failed) once the run ends.
            System.Windows.Forms.Timer wait = new System.Windows.Forms.Timer();
            wait.Interval = 1000;
            wait.Tick += delegate { if (job != null) return; wait.Stop(); wait.Dispose(); RefreshSchedules(); };
            wait.Start();
        }
    }

    // ------------------------------------------------------------------------------------
    //  Entry point
    // ------------------------------------------------------------------------------------
}
