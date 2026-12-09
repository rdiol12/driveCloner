using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // Restore to different hardware ("driver swap"). A Windows restored or cloned from ANOTHER PC usually stops with the
    // INACCESSIBLE_BOOT_DEVICE blue screen on the new one, because the new disk controller's driver is either missing or
    // not set to load at boot. This makes such a Windows start on the PC DriveCloner is running on, with Windows' own tools:
    //   1. DISM /Image /Add-Driver adds drivers offline: this PC model's driver pack, a shared "Common" pack, the
    //      drivers the running system (rescue USB or Windows) loaded for THIS PC, and any folder the user picks;
    //   2. reg.exe loads the restored Windows' SYSTEM hive and sets Windows' own disk controller drivers (AHCI, NVMe,
    //      Intel RST/VMD, RAID, IDE, Hyper-V) to start at boot and drops their StartOverride - Microsoft's documented
    //      fix for switching a PC between IDE/RAID/AHCI.
    // Nothing is erased. Works the same inside the WinPE rescue USB and in a normal Windows.
    internal sealed class SwapOptions
    {
        public bool Enabled;                // Restore page: run it after the restore
        public bool ModelPack = true;       // DriverPacks\<Manufacturer>\<Model> and DriverPacks\Common
        public bool ThisPc = true;          // third-party drivers the running system has loaded for this PC
        public bool FullPack = true;        // the USB's full driver pack (DriverPack.cs): drivers that match this PC's devices
        public bool StorageFix = true;      // boot-start the in-box disk controller drivers
        public List<string> Folders = new List<string>();

        public SwapOptions Copy()
        {
            SwapOptions c = (SwapOptions)MemberwiseClone();
            c.Folders = new List<string>(Folders);
            return c;
        }
    }

    internal sealed class SwapReport
    {
        public int DriversAdded;
        public readonly List<string> Sources = new List<string>();
        public readonly List<string> ControllersOn = new List<string>();
        public readonly List<string> Problems = new List<string>();

        public string Text()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("Driver swap: ").Append(DriversAdded).Append(" driver package(s) added");
            if (Sources.Count > 0) sb.Append(" from ").Append(string.Join(", ", Sources.ToArray()));
            sb.Append(".");
            if (ControllersOn.Count > 0) sb.Append(" Disk controller drivers set to start at boot: ").Append(string.Join(", ", ControllersOn.ToArray())).Append(".");
            foreach (string p in Problems) sb.Append("\r\n  - ").Append(p);
            return sb.ToString();
        }
    }

    internal static class HardwareSwap
    {
        // What the Restore page uses (changed by its check box and "Choose drivers...").
        public static readonly SwapOptions ForRestore = new SwapOptions();

        // Windows' own boot-critical disk controller drivers. Only ones whose .sys exists in the restored Windows are touched.
        private static readonly string[] Controllers =
        {
            "storahci", "stornvme", "iaStorV", "iaStorAVC", "iaStorAC", "iaStorVD", "iaStorA", "msahci", "pciide", "intelide",
            "atapi", "amdsata", "amdxata", "nvraid", "nvstor", "LSI_SAS", "LSI_SAS2i", "LSI_SAS3i", "megasas", "megasas2i",
            "megasas35i", "percsas2i", "percsas3i", "SmartSAMD", "arcsas", "storufs", "sdstor", "storvsc"
        };

        private const string HiveName = "DC_HWSWAP";
        private static string Sys(string exe) { return Path.Combine(Environment.SystemDirectory, exe); }

        // ---- where drivers come from -------------------------------------------------------------------------------

        public static string ModelPack(string imagePath, out string modelName)
        {
            string make = "", model = "";
            try { DriverPacks.ThisModel(out make, out model); } catch (Exception) { }
            modelName = (make + " " + model).Trim();
            return DriverPacks.Find(make, model, imagePath);
        }

        // DriverPacks\Common: drivers wanted on every PC (Intel RST/VMD, a USB 3 or NIC pack...).
        public static string CommonPack(string imagePath)
        {
            foreach (string root in DriverPacks.Roots(imagePath))
            {
                try
                {
                    string c = Path.Combine(root, "Common");
                    if (Directory.Exists(c) && Directory.GetFiles(c, "*.inf", SearchOption.AllDirectories).Length > 0) return c;
                }
                catch (Exception) { }
            }
            return null;
        }

        // The third-party (oemNN.inf) drivers the RUNNING system has installed, as their driver-store folders. In the
        // rescue USB these are the drivers it loaded for this PC (disk controller, network...), so they fit this PC.
        public static List<string> ThisPcDriverFolders()
        {
            List<string> folders = new List<string>();
            try
            {
                StringBuilder o = new StringBuilder();
                if (Proc.Run(Sys("pnputil.exe"), "/enum-drivers", null, null, o) != 0) return folders;
                string repo = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\DriverStore\FileRepository");
                if (!Directory.Exists(repo)) return folders;
                string[] all = Directory.GetDirectories(repo);
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // "Original Name:  iastorvd.inf" (English); other UI languages still print the .inf name after a colon
                foreach (Match m in Regex.Matches(o.ToString(), @"(?m)^[^:\r\n]*:\s*([^\s:]+\.inf)\s*$", RegexOptions.IgnoreCase))
                {
                    string inf = m.Groups[1].Value.ToLowerInvariant();
                    if (Regex.IsMatch(inf, @"^oem\d+\.inf$")) continue;   // the "Published Name" line
                    string prefix = inf + "_";
                    foreach (string d in all)
                        if (Path.GetFileName(d).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && seen.Add(d)) folders.Add(d);
                }
            }
            catch (Exception) { }
            return folders;
        }

        // Windows installations DriveCloner can fix: every lettered volume with Windows\System32, except the running one.
        public static List<string> FindWindows()
        {
            List<string> roots = new List<string>();
            string running = "";
            try { running = Path.GetPathRoot(Environment.SystemDirectory) ?? ""; } catch (Exception) { }
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (string.Equals(d.Name, running, StringComparison.OrdinalIgnoreCase)) continue;
                    if (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable) continue;
                    if (!d.IsReady) continue;
                    if (File.Exists(Path.Combine(d.Name, @"Windows\System32\config\SYSTEM"))) roots.Add(d.Name);
                }
                catch (Exception) { }
            }
            return roots;
        }

        // ---- the work ----------------------------------------------------------------------------------------------

        // winRoot = "W:\". Never throws for a single failed step; everything comes back in the report.
        public static SwapReport Apply(Job job, string winRoot, SwapOptions o, string imagePath)
        {
            SwapReport r = new SwapReport();
            if (!winRoot.EndsWith("\\")) winRoot += "\\";
            string hive = Path.Combine(winRoot, @"Windows\System32\config\SYSTEM");
            if (!File.Exists(hive))
            {
                r.Problems.Add("No Windows was found at " + winRoot + " (it may be BitLocker-locked) - nothing was changed.");
                return r;
            }
            job.Log("Driver swap for the Windows on " + winRoot + " so it starts on this PC...");

            List<KeyValuePair<string, string>> sources = new List<KeyValuePair<string, string>>();
            if (o.ModelPack)
            {
                string model;
                string pack = ModelPack(imagePath, out model);
                if (pack != null) sources.Add(new KeyValuePair<string, string>("driver pack for " + model, pack));
                else job.Log("No driver pack for \"" + model + "\" (DriverPacks\\<Manufacturer>\\<Model>) - skipped.");
                string common = CommonPack(imagePath);
                if (common != null) sources.Add(new KeyValuePair<string, string>("Common driver pack", common));
            }
            foreach (string f in o.Folders)
                if (Directory.Exists(f)) sources.Add(new KeyValuePair<string, string>(f, f));
                else r.Problems.Add("Driver folder not found: " + f);
            if (o.FullPack)
            {
                string sdio = null;
                try { sdio = DriverPack.Find(); } catch (Exception) { }
                if (sdio != null)
                {
                    try
                    {
                        foreach (string d in DriverPack.FoldersForThisPc(sdio, job.Log, delegate { return job.CancelRequested; }))
                            sources.Add(new KeyValuePair<string, string>("the full driver pack", d));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { r.Problems.Add("The full driver pack could not be read: " + ex.Message.Split('\r')[0]); }
                }
            }
            if (o.ThisPc)
            {
                List<string> mine = ThisPcDriverFolders();
                job.Log("Drivers this PC is using right now: " + mine.Count + " package(s).");
                foreach (string d in mine) sources.Add(new KeyValuePair<string, string>("this PC's drivers", d));
            }

            string dism = Sys("dism.exe");
            HashSet<string> used = new HashSet<string>();
            for (int i = 0; i < sources.Count; i++)
            {
                job.ThrowIfCancelled();
                KeyValuePair<string, string> s = sources[i];
                job.Begin("Adding drivers (" + (i + 1) + " of " + sources.Count + ")", 0);
                StringBuilder dout = new StringBuilder();
                int rc;
                try
                {
                    rc = Proc.Run(dism, "/English /Image:\"" + winRoot.TrimEnd('\\') + "\\\" /Add-Driver /Driver:\"" + s.Value + "\" /Recurse", job, null, dout);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { r.Problems.Add("DISM could not run for " + s.Value + ": " + ex.Message.Split('\r')[0]); continue; }
                int ok = Regex.Matches(dout.ToString(), @"successfully installed", RegexOptions.IgnoreCase).Count;
                r.DriversAdded += ok;
                if (ok > 0 && used.Add(s.Key)) r.Sources.Add(s.Key);
                if (rc != 0 && ok == 0) r.Problems.Add("No drivers were added from " + s.Value + " (DISM code " + rc + "): " + Proc.Tail(dout, 1));
                else if (rc != 0) job.Log("  some drivers in " + s.Value + " were skipped (not for this Windows, or unsigned).");
                job.Log("  " + ok + " added from " + s.Value);
            }
            if (sources.Count == 0) job.Log("No driver sources - only the disk controller fix runs.");

            if (o.StorageFix)
            {
                job.Begin("Setting the disk controller drivers to start at boot", 0);
                try { StorageFix(job, winRoot, r); }
                catch (Exception ex) { r.Problems.Add("The disk controller fix could not be applied: " + ex.Message.Split('\r')[0]); }
            }
            job.Note("Driver swap", r.DriversAdded + " driver package(s); controllers: " + string.Join(" ", r.ControllersOn.ToArray()));
            return r;
        }

        private static void StorageFix(Job job, string winRoot, SwapReport r)
        {
            string hive = Path.Combine(winRoot, @"Windows\System32\config\SYSTEM");
            string drivers = Path.Combine(winRoot, @"Windows\System32\drivers");
            Reg("unload HKLM\\" + HiveName);   // a stale load from an earlier crash
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(Sys("reg.exe"), "load HKLM\\" + HiveName + " \"" + hive + "\"", null, null, o);
            if (rc != 0) throw new IOException("reg load failed (code " + rc + "): " + Proc.Tail(o, 1));
            try
            {
                string current = Reg("query HKLM\\" + HiveName + "\\Select /v Current");
                Match m = Regex.Match(current ?? "", @"REG_DWORD\s+0x([0-9a-fA-F]+)");
                int set = m.Success ? int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) : 1;
                string services = "HKLM\\" + HiveName + "\\ControlSet" + set.ToString("000", CultureInfo.InvariantCulture) + "\\Services\\";
                foreach (string svc in Controllers)
                {
                    string key = services + svc;
                    string info = Reg("query \"" + key + "\"");
                    if (info == null) continue;
                    Match ip = Regex.Match(info, @"ImagePath\s+REG_EXPAND_SZ\s+(.+)", RegexOptions.IgnoreCase);
                    string sysFile = ip.Success ? Path.GetFileName(ip.Groups[1].Value.Trim()) : svc + ".sys";
                    if (!File.Exists(Path.Combine(drivers, sysFile))) continue;   // never boot-start a driver that is not there
                    Match st = Regex.Match(info, @"\bStart\s+REG_DWORD\s+0x([0-9a-fA-F]+)", RegexOptions.IgnoreCase);
                    bool already = st.Success && st.Groups[1].Value == "0";
                    if (!already && Reg("add \"" + key + "\" /v Start /t REG_DWORD /d 0 /f") == null)
                    { r.Problems.Add("Could not change " + svc); continue; }
                    bool hadOverride = Reg("query \"" + key + "\\StartOverride\"") != null;
                    if (hadOverride) Reg("delete \"" + key + "\\StartOverride\" /f");
                    if (!already || hadOverride) r.ControllersOn.Add(svc);
                }
                job.Log("Disk controller drivers set to start at boot: " +
                        (r.ControllersOn.Count > 0 ? string.Join(", ", r.ControllersOn.ToArray()) : "(all were already)") + ".");
            }
            finally
            {
                bool gone = false;
                for (int i = 0; i < 5 && !gone; i++)
                {
                    if (i > 0) Thread.Sleep(700);
                    GC.Collect(); GC.WaitForPendingFinalizers();
                    gone = Reg("unload HKLM\\" + HiveName) != null;
                }
                if (!gone) r.Problems.Add("The restored Windows' registry could not be closed (HKLM\\" + HiveName + "). Restart before using that drive.");
            }
        }

        // reg.exe; returns its output, or null when it failed.
        private static string Reg(string args)
        {
            StringBuilder o = new StringBuilder();
            try { return Proc.Run(Sys("reg.exe"), args, null, null, o) == 0 ? o.ToString() : null; }
            catch (Exception) { return null; }
        }
    }

    // The driver swap window. Two uses: "fix a Windows that is already on a drive" (pick it, Start), and, from the
    // Restore page, "choose the drivers for the restore" (no Windows picker - the restore supplies it).
    internal sealed class HardwareSwapForm : Form
    {
        private sealed class Target
        {
            public string Root, Text;
            public override string ToString() { return Text; }
        }

        private readonly bool pickTarget;
        private readonly ComboBox cbTarget = new FluentCombo();
        private readonly CheckBox chkModel = new FluentCheck();
        private readonly CheckBox chkThisPc = new FluentCheck();
        private readonly CheckBox chkFullPack = new FluentCheck();
        private readonly CheckBox chkStorage = new FluentCheck();
        private readonly ListBox lbFolders = new ListBox();
        private readonly Button btnRemove = new FluentButton();

        public readonly SwapOptions Options;
        public string TargetRoot;

        public HardwareSwapForm(SwapOptions start, bool pickTarget, string imagePath)
        {
            this.pickTarget = pickTarget;
            Options = start.Copy();
            Text = pickTarget ? "Make Windows start on this PC" : "Drivers for a restore to a different PC";
            Font = new Font(Theme.FontName, Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            int y = 0;
            ClientSize = new Size(620, 10);

            HeaderPanel head = new HeaderPanel();
            head.Title = pickTarget ? "Make Windows start on this PC" : "Restore to a different PC";
            head.Sub = "For a Windows that came from another PC. Adds drivers for this PC and turns on the disk controller drivers, " +
                       "so it does not stop with INACCESSIBLE_BOOT_DEVICE. Nothing is erased.";
            head.SetBounds(0, 0, 620, 84);
            Controls.Add(head);
            y = 96;

            if (pickTarget)
            {
                Label lt = new Label(); lt.Text = "Windows to fix:"; lt.SetBounds(16, y, 588, 18);
                cbTarget.DropDownStyle = ComboBoxStyle.DropDownList; cbTarget.SetBounds(16, y + 20, 488, 24);
                Button browse = new FluentButton(); browse.Text = "Browse..."; browse.SetBounds(510, y + 19, 94, 26);
                browse.Click += delegate { BrowseTarget(); };
                Controls.AddRange(new Control[] { lt, cbTarget, browse });
                FillTargets();
                y += 58;
            }

            Label ld = new Label(); ld.Text = "Drivers to add:"; ld.SetBounds(16, y, 588, 18); Controls.Add(ld);
            y += 22;

            string model;
            string pack = HardwareSwap.ModelPack(imagePath, out model);
            string common = HardwareSwap.CommonPack(imagePath);
            chkModel.Text = pack != null
                ? "Driver pack for this model (" + model + ")" + (common != null ? " + Common pack" : "")
                : (common != null ? "Common driver pack (no pack for " + Short(model) + ")" : "Driver pack for this model - none found for " + Short(model));
            chkModel.Checked = Options.ModelPack && (pack != null || common != null);
            chkModel.Enabled = pack != null || common != null;
            chkModel.SetBounds(16, y, 588, 22);
            Label lm = Hint(pack ?? common ?? "Put one in DriverPacks\\<Manufacturer>\\<Model> next to DriveCloner.exe, next to the image, or on any drive.", y + 22);
            y += 46;

            int mine = HardwareSwap.ThisPcDriverFolders().Count;
            chkThisPc.Text = "Drivers this PC is using right now (" + mine + " found)";
            chkThisPc.Checked = Options.ThisPc && mine > 0;
            chkThisPc.Enabled = mine > 0;
            chkThisPc.SetBounds(16, y, 588, 22);
            Label lp = Hint(WinPeBuilder.IsWinPe()
                ? "What the rescue USB loaded for this PC's disk and network - the closest match."
                : "The drivers this Windows added for this PC (not Windows' built-in ones).", y + 22);
            y += 46;

            string sdioDir = null;
            try { sdioDir = DriverPack.Find(); } catch (Exception) { }
            chkFullPack.Text = sdioDir != null ? "Matching drivers from the full driver pack" : "Full driver pack - not on this PC or USB stick yet";
            chkFullPack.Checked = Options.FullPack && sdioDir != null;
            chkFullPack.Enabled = sdioDir != null;
            chkFullPack.SetBounds(16, y, 588, 22);
            Label lpk = Hint(sdioDir != null
                ? "Disk controller, network, chipset and USB drivers that fit this PC's hardware, from " + sdioDir
                : "Tools > Driver pack puts Snappy Driver Installer's packs on the USB stick.", y + 22);
            y += 46;

            Label lf = new Label(); lf.Text = "Other driver folders (.inf files, subfolders are searched):"; lf.SetBounds(16, y, 588, 18);
            lbFolders.SetBounds(16, y + 20, 488, 58); lbFolders.HorizontalScrollbar = true;
            foreach (string f in Options.Folders) lbFolders.Items.Add(f);
            Button add = new FluentButton(); add.Text = "Add folder..."; add.SetBounds(510, y + 19, 94, 26);
            add.Click += delegate { AddFolder(); };
            btnRemove.Text = "Remove"; btnRemove.SetBounds(510, y + 51, 94, 26);
            btnRemove.Click += delegate { if (lbFolders.SelectedIndex >= 0) lbFolders.Items.RemoveAt(lbFolders.SelectedIndex); SyncRemove(); };
            lbFolders.SelectedIndexChanged += delegate { SyncRemove(); };
            y += 90;

            chkStorage.Text = "Turn on Windows' own disk controller drivers (AHCI, NVMe, Intel RST/VMD, RAID)";
            chkStorage.Checked = Options.StorageFix;
            chkStorage.SetBounds(16, y, 588, 22);
            Label ls = Hint("Sets them to start at boot - the usual cure for INACCESSIBLE_BOOT_DEVICE. Recommended.", y + 22);
            y += 52;

            Button go = new FluentButton(); ((FluentButton)go).Primary = true;
            go.Text = pickTarget ? "Start" : "OK"; go.SetBounds(404, y, 98, 32);
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(508, y, 96, 32);
            go.Click += delegate { Accept(); };
            Controls.AddRange(new Control[] { chkModel, lm, chkThisPc, lp, chkFullPack, lpk, lf, lbFolders, add, btnRemove, chkStorage, ls, go, cancel });
            ClientSize = new Size(620, y + 46);
            AcceptButton = go; CancelButton = cancel;
            SyncRemove();
            Ui.Fit(this);
        }

        private static string Short(string model) { return model.Length > 0 ? "\"" + model + "\"" : "this PC"; }

        private Label Hint(string text, int y)
        {
            Label l = new Label(); l.Text = text; l.ForeColor = Theme.Sub; l.AutoEllipsis = true; l.SetBounds(38, y, 566, 18);
            return l;
        }

        private void SyncRemove() { btnRemove.Enabled = lbFolders.SelectedIndex >= 0; }

        private void FillTargets()
        {
            cbTarget.Items.Clear();
            foreach (string root in HardwareSwap.FindWindows()) cbTarget.Items.Add(Describe(root));
            if (cbTarget.Items.Count > 0) cbTarget.SelectedIndex = 0;
        }

        private static Target Describe(string root)
        {
            Target t = new Target(); t.Root = root; t.Text = root + "Windows";
            try
            {
                DriveInfo d = new DriveInfo(root);
                t.Text = root.TrimEnd('\\') + "  " + (d.VolumeLabel.Length > 0 ? d.VolumeLabel : "Windows") + "  -  " + Util.Size(d.TotalSize) +
                         ", " + Util.Size(d.AvailableFreeSpace) + " free";
            }
            catch (Exception) { }
            return t;
        }

        private void BrowseTarget()
        {
            using (FolderBrowserDialog fb = new FolderBrowserDialog())
            {
                fb.Description = "Pick the drive (or the Windows folder) of the Windows to fix.";
                if (fb.ShowDialog(this) != DialogResult.OK) return;
                string p = fb.SelectedPath;
                if (string.Equals(Path.GetFileName(p.TrimEnd('\\')), "Windows", StringComparison.OrdinalIgnoreCase)) p = Path.GetDirectoryName(p.TrimEnd('\\'));
                if (!p.EndsWith("\\")) p += "\\";
                if (!File.Exists(Path.Combine(p, @"Windows\System32\config\SYSTEM")))
                { MessageBox.Show(this, "There is no Windows in " + p + ".", "DriveCloner"); return; }
                Target t = Describe(p);
                cbTarget.Items.Add(t);
                cbTarget.SelectedItem = t;
            }
        }

        private void AddFolder()
        {
            using (FolderBrowserDialog fb = new FolderBrowserDialog())
            {
                fb.Description = "Pick a folder of drivers (.inf files - a vendor driver pack, or the unpacked driver download).";
                if (fb.ShowDialog(this) != DialogResult.OK) return;
                string[] infs = new string[0];
                try { infs = Directory.GetFiles(fb.SelectedPath, "*.inf", SearchOption.AllDirectories); } catch (Exception) { }
                if (infs.Length == 0) { MessageBox.Show(this, "No .inf drivers are in that folder. Unpack the driver download first.", "DriveCloner"); return; }
                if (!lbFolders.Items.Contains(fb.SelectedPath)) lbFolders.Items.Add(fb.SelectedPath);
            }
        }

        private void Accept()
        {
            if (pickTarget)
            {
                Target t = cbTarget.SelectedItem as Target;
                if (t == null) { MessageBox.Show(this, "No other Windows was found on this PC's drives. Use Browse... to pick it.", "DriveCloner"); return; }
                TargetRoot = t.Root;
            }
            Options.ModelPack = chkModel.Checked;
            Options.ThisPc = chkThisPc.Checked;
            Options.FullPack = chkFullPack.Checked;
            Options.StorageFix = chkStorage.Checked;
            Options.Folders.Clear();
            foreach (object o in lbFolders.Items) Options.Folders.Add((string)o);
            if (!Options.ModelPack && !Options.ThisPc && !Options.FullPack && !Options.StorageFix && Options.Folders.Count == 0)
            { MessageBox.Show(this, "Pick at least one thing to do.", "DriveCloner"); return; }
            DialogResult = DialogResult.OK;
        }

        // The coloured icon tile, title and one line of explanation at the top of the window.
        private sealed class HeaderPanel : Control, IThemed
        {
            public string Title = "", Sub = "";
            public HeaderPanel() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true); }
            public void ThemeChanged() { Invalidate(); }
            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                Palette t = Theme.Cur;
                using (SolidBrush b = new SolidBrush(t.Card)) g.FillRectangle(b, ClientRectangle);
                using (Pen p = new Pen(t.Line)) g.DrawLine(p, 0, Height - 1, Width, Height - 1);
                float s = Theme.S(40);
                Icons.Tile(g, "disk", Icons.Teal, new RectangleF(Theme.S(16), Theme.S(16), s, s), Theme.S(6));
                int x = Theme.S(70);
                using (Font big = new Font(Font.FontFamily, Font.Size * 1.35f, FontStyle.Bold))
                    TextRenderer.DrawText(g, Title, big, new Rectangle(x, Theme.S(12), Width - x - Theme.S(12), Theme.S(26)), t.Text, TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(g, Sub, Font, new Rectangle(x, Theme.S(38), Width - x - Theme.S(16), Height - Theme.S(42)), t.Sub,
                                      TextFormatFlags.Left | TextFormatFlags.WordBreak);
            }
        }
    }
}
