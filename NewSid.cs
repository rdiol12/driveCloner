using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace DriveCloner
{
    // "New SID": gives a cloned or restored Windows its own machine SID, so copies of one PC stop clashing on a network
    // or domain. Since the September 2025 updates, PCs that share a machine SID fail Kerberos / NTLM sign-ins to each
    // other (Microsoft KB "Kerberos and NTLM authentication failures due to duplicate SIDs").
    //
    // It uses Microsoft's supported route, Sysprep /generalize, NOT an offline SID rewrite (what NewSID did, and why it
    // was retired: it misses ACLs, DPAPI and app data). Local accounts, their files and programs are kept; the PC gets
    // a new SID (local accounts get new SIDs too, and Sysprep moves their profiles over), leaves any domain, and goes
    // through a short Windows setup ("OOBE") on its next start, which the answer file can fill in.
    //
    //  - Offline (rescue USB, or another disk): a one-shot boot command is set in the target's SYSTEM hive
    //    (HKLM\SYSTEM\Setup CmdLine + SetupType 2, the mechanism Windows setup itself uses). On the target's next start
    //    it clears itself, then runs Sysprep, which restarts into setup.
    //  - The Windows DriveCloner is running on: Sysprep runs now and restarts the PC.
    internal sealed class NewSidOptions
    {
        public string ComputerName = "*";      // "*" = random; or a pattern like ProvisionOptions.NamePattern
        public bool UseDeploymentSettings;     // answer setup with Provisioning.Current (account, language, domain...)
        public bool RemoveBlockingApps;        // remove Store apps installed for one user only (the usual Sysprep blocker)
        public bool ForImaging;                // shut down after generalizing, so the USB can capture a .wim (no setup run)
    }

    internal static class NewSid
    {
        private const string ScriptName = "DriveCloner-NewSid.cmd", AnswerName = "DriveCloner-NewSid.xml";

        // Left by "Generalize for imaging" until Sysprep has run; the rescue USB looks for it to offer the capture.
        public const string ImagingFlag = @"Windows\Setup\Scripts\DriveCloner-GeneralizeForImaging.flag";

        public static bool IsRunningWindows(string root)
        {
            return !WinPeBuilder.IsWinPe() &&
                   string.Equals(Path.GetPathRoot(root), Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase);
        }

        // Why this Windows can't get a new SID, or null when it can. May read the target's registry (needs admin).
        public static string Problem(Job job, string root)
        {
            string win = Path.Combine(root, "Windows");
            if (!File.Exists(Path.Combine(win, @"System32\config\SYSTEM")))
                return "There is no Windows on " + root + " (or the drive is locked by BitLocker - unlock it first).";
            if (!File.Exists(Path.Combine(win, @"System32\Sysprep\sysprep.exe")))
                return "This Windows has no Sysprep (" + Path.Combine(win, @"System32\Sysprep\sysprep.exe") + "), which gives it the new SID.";
            if (IsRunningWindows(root)) return null;
            try
            {
                OfflineLogin.SysprepInfo si = OfflineLogin.ReadSysprep(job, Path.Combine(win, @"System32\config\SOFTWARE"), null, false);
                if (si.Read && si.Sysprepped)
                    return "This Windows is already generalized (sysprepped): it creates a new SID by itself on its next start, so there is nothing to do.";
            }
            catch (Exception) { }
            return null;
        }

        private static string Arch(string root)
        {
            string w = Path.Combine(root, "Windows");
            if (Directory.Exists(Path.Combine(w, "SysArm32"))) return "arm64";
            if (Directory.Exists(Path.Combine(w, "SysWOW64"))) return "amd64";
            return "x86";
        }

        // The answer file: keep drivers and activation as they are (generalize pass), then the deployment settings.
        public static string Answer(NewSidOptions o, string arch)
        {
            ProvisionOptions p;
            if (o.UseDeploymentSettings)
            {
                ProvisionOptions c = Provisioning.Current;
                p = new ProvisionOptions
                {
                    AdminUser = c.AdminUser, AdminPassword = c.AdminPassword, Locale = c.Locale, TimeZone = c.TimeZone,
                    SkipOobe = c.SkipOobe, Domain = c.Domain, DomainUser = c.DomainUser, DomainPassword = c.DomainPassword,
                    DomainOu = c.DomainOu, AssetTag = c.AssetTag
                };
            }
            else p = new ProvisionOptions { SkipOobe = false };
            // An image is deployed to many PCs: a fixed name in its answer file would give them all the same name.
            p.NamePattern = o.ForImaging || string.IsNullOrEmpty(o.ComputerName) ? "*" : o.ComputerName;
            string xml = Provisioning.BuildUnattend(p, arch, Provisioning.ResolveName(p));
            string comp = "processorArchitecture=\"" + arch + "\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\" " +
                          "xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\"";
            string generalize =
                "  <settings pass=\"generalize\">\r\n" +
                // Keep every installed driver: the PC is the same hardware, and setup is much faster.
                "    <component name=\"Microsoft-Windows-PnpSysprep\" " + comp + ">\r\n" +
                "      <PersistAllDeviceInstalls>true</PersistAllDeviceInstalls>\r\n    </component>\r\n" +
                // Don't use up one of the PC's limited activation "rearms".
                "    <component name=\"Microsoft-Windows-Security-SPP\" " + comp + ">\r\n" +
                "      <SkipRearm>1</SkipRearm>\r\n    </component>\r\n" +
                "  </settings>\r\n";
            int at = xml.IndexOf("  <settings pass=\"specialize\">", StringComparison.Ordinal);
            return at < 0 ? xml : xml.Substring(0, at) + generalize + xml.Substring(at);
        }

        // The script that runs Sysprep. offline: it first removes its own boot trigger, so it can never run twice.
        private static string Script(NewSidOptions o, bool offline)
        {
            StringBuilder s = new StringBuilder();
            s.Append("@echo off\r\nsetlocal EnableExtensions\r\n");
            s.Append("set \"LOG=%WINDIR%\\Temp\\DriveCloner-NewSid.log\"\r\n");
            s.Append(">>\"%LOG%\" echo ==== %DATE% %TIME% DriveCloner: new machine SID (Sysprep /generalize) ====\r\n");
            if (offline)
            {
                s.Append("rem One shot: clear the boot trigger first, whatever happens next.\r\n");
                s.Append("reg add \"HKLM\\SYSTEM\\Setup\" /v SetupType /t REG_DWORD /d 0 /f >>\"%LOG%\" 2>&1\r\n");
                s.Append("reg add \"HKLM\\SYSTEM\\Setup\" /v CmdLine /t REG_SZ /d \"\" /f >>\"%LOG%\" 2>&1\r\n");
            }
            s.Append("rem A clone of a PC that was sysprepped before still carries that run's markers; Sysprep needs them reset.\r\n");
            s.Append("reg add \"HKLM\\SYSTEM\\Setup\\Status\\SysprepStatus\" /v GeneralizationState /t REG_DWORD /d 7 /f >>\"%LOG%\" 2>&1\r\n");
            s.Append("reg add \"HKLM\\SYSTEM\\Setup\\Status\\SysprepStatus\" /v CleanupState /t REG_DWORD /d 2 /f >>\"%LOG%\" 2>&1\r\n");
            s.Append("del /f /q \"%WINDIR%\\System32\\Sysprep\\Sysprep_succeeded.tag\" >nul 2>&1\r\n");
            if (o.RemoveBlockingApps)
            {
                s.Append("rem Store apps installed for one user only make Sysprep fail; remove them (all users + provisioned copy).\r\n");
                s.Append("\"%WINDIR%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoProfile -ExecutionPolicy Bypass -Command \"" +
                         "$ErrorActionPreference='SilentlyContinue'; $prov=@(Get-AppxProvisionedPackage -Online | ForEach-Object { $_.DisplayName }); " +
                         "Get-AppxPackage -AllUsers | Where-Object { -not $_.IsFramework -and $_.SignatureKind -ne 'System' -and -not $_.NonRemovable -and ($prov -notcontains $_.Name) } | " +
                         "ForEach-Object { 'removing ' + $_.Name; Remove-AppxPackage -Package $_.PackageFullName -AllUsers }\" >>\"%LOG%\" 2>&1\r\n");
            }
            s.Append("\"%WINDIR%\\System32\\Sysprep\\sysprep.exe\" /generalize /oobe " + (o.ForImaging ? "/shutdown" : "/reboot") +
                     " /quiet /unattend:\"%WINDIR%\\Setup\\Scripts\\" + AnswerName + "\"\r\n");
            s.Append("set RC=%ERRORLEVEL%\r\n");
            s.Append(">>\"%LOG%\" echo sysprep exit code %RC%\r\n");
            s.Append("rem Sysprep restarts / shuts down the PC when it works. Still here = it failed; Windows starts normally, with the old SID.\r\n");
            s.Append("ping -n 6 127.0.0.1 >nul\r\n");
            s.Append("if exist \"%WINDIR%\\System32\\Sysprep\\Panther\\setuperr.log\" type \"%WINDIR%\\System32\\Sysprep\\Panther\\setuperr.log\" >>\"%LOG%\"\r\n");
            s.Append("> \"%SystemDrive%\\DriveCloner-NewSid-FAILED.txt\" echo Giving this PC a new SID did not work (Sysprep exit %RC%). Details: %LOG%\r\n");
            s.Append(">>\"%SystemDrive%\\DriveCloner-NewSid-FAILED.txt\" echo The usual cause is a Store app installed for one user only: run New SID again with \"remove the Store apps that block Sysprep\" ticked.\r\n");
            if (o.ForImaging) s.Append("del /f /q \"%SystemRoot%\\Setup\\Scripts\\DriveCloner-GeneralizeForImaging.flag\" >nul 2>&1\r\n");
            s.Append("exit /b 0\r\n");
            return s.ToString();
        }

        private static void WriteFiles(Job job, string root, NewSidOptions o, bool offline)
        {
            string dir = Path.Combine(root, @"Windows\Setup\Scripts");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, AnswerName), Answer(o, Arch(root)), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dir, ScriptName), Script(o, offline), Encoding.ASCII);
            try { File.Delete(Path.Combine(root, "DriveCloner-NewSid-FAILED.txt")); } catch (Exception) { }
            string flag = Path.Combine(root, ImagingFlag);
            if (o.ForImaging) File.WriteAllText(flag, "Generalize for imaging, set " + DateTime.Now.ToString("s") + "\r\n");
            else try { File.Delete(flag); } catch (Exception) { }
            job.Log("Wrote " + Path.Combine(dir, ScriptName) + " and the answer file " + AnswerName + ".");
        }

        // Windows volumes that were generalized for imaging and are now ready to capture (flag present, and the
        // registry confirms Sysprep generalized them). Reads registries: call off the UI thread.
        public static List<string> ReadyToCapture()
        {
            List<string> roots = new List<string>();
            string self = Path.GetPathRoot(Environment.SystemDirectory);
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                    string root = d.RootDirectory.FullName;
                    if (string.Equals(root, self, StringComparison.OrdinalIgnoreCase) || !File.Exists(Path.Combine(root, ImagingFlag))) continue;
                    OfflineLogin.SysprepInfo si = OfflineLogin.ReadSysprep(null, Path.Combine(root, @"Windows\System32\config\SOFTWARE"), null, false);
                    if (si.Read && si.Sysprepped) roots.Add(root);
                }
                catch (Exception) { }
            }
            return roots;
        }

        // Offline target: the new SID is made on its next start.
        public static void Schedule(Job job, string root, NewSidOptions o)
        {
            job.Begin("Preparing a new SID for the Windows on " + root, 0);
            WriteFiles(job, root, o, true);
            string sys = Path.Combine(root, @"Windows\System32\config\SYSTEM");
            string mount = OfflineHive.Load(job, sys, "DC_SID_SYS", false);
            try
            {
                string reg = Path.Combine(Environment.SystemDirectory, "reg.exe");
                string key = "HKLM\\" + mount + "\\Setup";
                RegOrThrow(job, reg, "add \"" + key + "\" /v CmdLine /t REG_SZ /d \"cmd.exe /c %SystemRoot%\\Setup\\Scripts\\" + ScriptName + "\" /f");
                RegOrThrow(job, reg, "add \"" + key + "\" /v SetupType /t REG_DWORD /d 2 /f");
                job.Log("Set the one-shot start-up command in the target's registry (HKLM\\SYSTEM\\Setup CmdLine, SetupType 2).");
            }
            finally { OfflineHive.Unload(job, mount); }
        }

        private static void RegOrThrow(Job job, string reg, string args)
        {
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(reg, args, job, null, o);
            if (rc != 0) throw new IOException("reg " + args.Split(' ')[0] + " failed (exit " + rc + "): " + Proc.Tail(o, 2));
        }

        // The Windows we are running on: run it now (Sysprep restarts the PC).
        public static void RunNow(Job job, NewSidOptions o)
        {
            string root = Path.GetPathRoot(Environment.SystemDirectory);
            job.Begin("Giving this PC a new SID (Sysprep /generalize) - it restarts when done", 0);
            WriteFiles(job, root, o, false);
            StringBuilder outp = new StringBuilder();
            string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            int rc = Proc.Run(cmd, "/c \"" + Path.Combine(root, @"Windows\Setup\Scripts\" + ScriptName) + "\"", job, null, outp);
            job.Log("Sysprep script finished (exit " + rc + ").");
            string failed = Path.Combine(root, "DriveCloner-NewSid-FAILED.txt");
            if (File.Exists(failed))
                throw new IOException("Sysprep could not generalize this Windows. " + File.ReadAllText(failed).Replace("\r\n", " "));
        }
    }

    internal sealed class NewSidForm : Form
    {
        private readonly TextBox txtName = new TextBox();
        private readonly CheckBox chkDeploy = new FluentCheck(), chkApps = new FluentCheck(), chkSure = new FluentCheck();
        private readonly FluentButton ok = new FluentButton();
        public NewSidOptions Options = new NewSidOptions();

        public NewSidForm(string root, bool runningWindows) : this(root, runningWindows, false) { }

        public NewSidForm(string root, bool runningWindows, bool forImaging)
        {
            Options.ForImaging = forImaging;
            Text = (forImaging ? "Generalize for imaging: " : "New SID for ") + "the Windows on " + root;
            Font = new Font(Theme.FontName, Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(520, 400);

            Label what = new Label();
            what.Text = "Gives this Windows its own machine SID, so copies of one PC no longer clash on a network or domain " +
                        "(since the 2025 updates, PCs with the same SID cannot sign in to each other).\r\n\r\n" +
                        "It uses Microsoft's Sysprep /generalize. Programs, files and local accounts are kept. The PC leaves any domain, " +
                        (runningWindows ? "restarts NOW, " : "and on its NEXT start ") + "runs a short Windows setup (a few minutes) before the sign-in screen.";
            if (forImaging)
                what.Text = "Prepares this Windows to be captured as an image for other PCs (Sysprep /generalize).\r\n\r\n" +
                            (runningWindows ? "It runs NOW and the PC shuts down. " : "On its NEXT start it runs Sysprep and the PC shuts down by itself. ") +
                            "Then boot the DriveCloner USB: it offers to capture that Windows into a .wim on a network share or USB stick. " +
                            "Don't start that Windows in between, or it runs its first-time setup.";
            what.SetBounds(14, 12, 492, 110);

            Label l1 = new Label(); l1.Text = "New computer name:"; l1.SetBounds(14, 132, 130, 20);
            txtName.Text = "*"; txtName.SetBounds(150, 129, 150, 23);
            Label l1b = new Label(); l1b.Text = "* = random name"; l1b.ForeColor = Theme.Sub; l1b.SetBounds(308, 132, 200, 20);
            if (forImaging) { txtName.Enabled = false; l1b.Text = "random on every PC the image goes to"; }

            chkDeploy.Text = "Fill in Windows setup from the Deployment settings (account, language, domain)";
            chkDeploy.SetBounds(14, 164, 492, 22);
            Label l2 = new Label();
            l2.Text = "Unticked, setup asks for region, keyboard and a new account on screen.";
            l2.ForeColor = Theme.Sub; l2.SetBounds(32, 186, 474, 18);

            chkApps.Text = "Remove Store apps that are installed for only one user (they make Sysprep fail)";
            chkApps.SetBounds(14, 214, 492, 22);
            Label l3 = new Label();
            l3.Text = "Only tick this if a first try failed (DriveCloner-NewSid-FAILED.txt on the Windows drive). Those apps can be reinstalled from the Store.";
            l3.ForeColor = Theme.Sub; l3.SetBounds(32, 236, 474, 34);

            chkSure.Text = forImaging ? "I understand: this Windows is generalized and leaves its domain."
                                      : "I understand: this PC goes through Windows setup again and leaves its domain.";
            chkSure.SetBounds(14, 290, 492, 22);
            chkSure.CheckedChanged += delegate { ok.Enabled = chkSure.Checked; };

            ok.Text = forImaging ? (runningWindows ? "Generalize and shut down" : "Generalize on next start")
                                 : runningWindows ? "Give new SID and restart" : "Give new SID on next start";
            ok.Primary = true; ok.Enabled = false; ok.DialogResult = DialogResult.OK; ok.SetBounds(236, 352, 196, 32);
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(440, 352, 66, 32);
            ok.Click += delegate
            {
                Options.ComputerName = txtName.Text.Trim().Length == 0 ? "*" : txtName.Text.Trim();
                Options.UseDeploymentSettings = chkDeploy.Checked;
                Options.RemoveBlockingApps = chkApps.Checked;
            };
            Controls.AddRange(new Control[] { what, l1, txtName, l1b, chkDeploy, l2, chkApps, l3, chkSure, ok, cancel });
            AcceptButton = ok; CancelButton = cancel;
            Ui.Fit(this);
        }
    }
}
