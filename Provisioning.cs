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
    internal sealed class DiskGate : Form
    {
        private readonly TextBox box = new TextBox();
        private readonly Button ok = new FluentButton();

        private static bool HasLetter(DiskInfo d, char letter)
        {
            letter = char.ToUpperInvariant(letter);
            foreach (PartInfo p in d.Parts) if (p.Letter != '\0' && char.ToUpperInvariant(p.Letter) == letter) return true;
            return false;
        }

        private static char LetterOf(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return '\0';
                string root = Path.GetPathRoot(Path.GetFullPath(path));
                if (root != null && root.Length >= 2 && root[1] == ':') return char.ToUpperInvariant(root[0]);
            }
            catch (Exception) { }
            return '\0';
        }

        // The drive WinPE was started from (when it is a real drive), as WinPE records it. '\0' when unknown.
        private static char PeBootLetter()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control"))
                {
                    if (k == null) return '\0';
                    string v = k.GetValue("PEBootRamdiskSourceDrive") as string;
                    if (!string.IsNullOrEmpty(v) && v.Length >= 2 && v[1] == ':') return char.ToUpperInvariant(v[0]);
                }
            }
            catch (Exception) { }
            return '\0';
        }

        // null = this disk may be erased; otherwise the reason it must not be.
        // expectModel (substring, case-insensitive) and expectSize (bytes, 2% tolerance) are optional: null / 0 = not checked.
        public static string Refusal(DiskInfo picked, string sourcePath, string expectModel, long expectSize)
        {
            if (picked == null) return "No disk was chosen.";
            DiskInfo now;
            try { now = Inventory.Find(picked.Number); }
            catch (Exception ex) { return "The disks could not be re-read (" + ex.Message.Split('\r')[0] + ")."; }
            if (now == null) return "Disk " + picked.Number + " is no longer connected.";
            if (now.Identity != picked.Identity)
                return "Disk " + picked.Number + " is not the drive that was picked any more (drives were plugged or unplugged). Refresh and pick again.";
            if (now.HostsWindows) return "Disk " + now.Number + " is the disk this Windows is running from.";
            char exe = LetterOf(Application.ExecutablePath);
            if (exe != '\0' && HasLetter(now, exe))
                return "Disk " + now.Number + " holds DriveCloner itself (" + exe + ":) - it is the boot / rescue drive.";
            char pe = PeBootLetter();
            if (pe != '\0' && HasLetter(now, pe))
                return "Disk " + now.Number + " is the drive this rescue environment was started from (" + pe + ":).";
            char src = LetterOf(sourcePath);
            if (src != '\0' && HasLetter(now, src))
                return "Disk " + now.Number + " holds the source image (" + sourcePath + "). Erasing it would destroy the image.";
            if (!string.IsNullOrEmpty(expectModel) && (now.Name ?? "").IndexOf(expectModel.Trim(), StringComparison.OrdinalIgnoreCase) < 0)
                return "Disk " + now.Number + " is \"" + now.Name + "\", not the expected model \"" + expectModel + "\".";
            if (expectSize > 0 && Math.Abs(now.Size - expectSize) > expectSize / 50)
                return "Disk " + now.Number + " is " + Util.Size(now.Size) + ", not the expected " + Util.Size(expectSize) + ".";
            return null;
        }

        public static string Describe(DiskInfo d)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("Disk number : ").Append(d.Number).Append("\r\n");
            sb.Append("Model       : ").Append(d.Name.Length > 0 ? d.Name : "(unknown)").Append("\r\n");
            sb.Append("Serial      : ").Append(string.IsNullOrEmpty(d.Serial) ? "(none reported)" : d.Serial.Trim()).Append("\r\n");
            sb.Append("Size        : ").Append(Util.Size(d.Size)).Append("   (").Append(d.Bus);
            if (d.Style.Length > 0) sb.Append(", ").Append(d.Style);
            sb.Append(")\r\n");
            sb.Append("Partitions  : ");
            if (d.Parts.Count == 0) sb.Append("(none)\r\n");
            else
            {
                sb.Append("\r\n");
                foreach (PartInfo p in d.Parts)
                    sb.Append("   ").Append(p.Number).Append(":  ").Append(p.Letter != '\0' ? p.Letter + ":" : "--")
                      .Append("  ").Append(Util.Size(p.Size)).Append(p.Label.Length > 0 ? "  \"" + p.Label + "\"" : "").Append("\r\n");
            }
            return sb.ToString();
        }

        private DiskGate(DiskInfo disk, string heading, string details, string title, string okText)
        {
            Text = title ?? "Confirm - this erases a drive";
            Font = new Font(Theme.FontName, Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(600, 470);

            Label head = new Label();
            head.Text = heading;
            head.Font = new Font(Font, FontStyle.Bold);
            head.ForeColor = Theme.Bad;
            head.SetBounds(14, 12, 572, 22);

            TextBox info = new TextBox();
            info.Multiline = true; info.ReadOnly = true; info.ScrollBars = ScrollBars.Vertical; info.TabStop = false;
            info.Font = new Font("Consolas", Ui.Pt(9f));
            info.BackColor = Theme.Field;
            info.Text = Describe(disk);
            info.SetBounds(14, 40, 572, 150);

            TextBox body = new TextBox();
            body.Multiline = true; body.ReadOnly = true; body.ScrollBars = ScrollBars.Vertical; body.TabStop = false;
            body.BorderStyle = BorderStyle.None; body.BackColor = SystemColors.Control;
            body.Text = details;
            body.SetBounds(14, 198, 572, 178);

            Label ask = new Label();
            ask.Text = "To continue, type the DISK NUMBER shown above:";
            ask.SetBounds(14, 390, 300, 20);
            box.SetBounds(318, 387, 80, 23);
            string need = disk.Number.ToString(CultureInfo.InvariantCulture);
            box.TextChanged += delegate { ok.Enabled = box.Text.Trim() == need; };

            ok.Text = okText ?? "Erase and continue";
            ok.Enabled = false;
            ok.DialogResult = DialogResult.OK;
            ok.SetBounds(270, 428, 220, 30);
            Button cancel = new FluentButton();
            cancel.Text = "Cancel";
            cancel.DialogResult = DialogResult.Cancel;
            cancel.SetBounds(498, 428, 88, 30);

            Controls.AddRange(new Control[] { head, info, body, ask, box, ok, cancel });
            AcceptButton = ok;
            CancelButton = cancel;
            ActiveControl = box;
            Ui.Fit(this);
        }

        // Runs the refusal checks, then shows the dialog. True only when the user typed the disk number and pressed OK.
        public static bool Confirm(IWin32Window owner, DiskInfo disk, string heading, string details, string sourcePath)
        {
            return Confirm(owner, disk, heading, details, sourcePath, null, 0);
        }

        public static bool Confirm(IWin32Window owner, DiskInfo disk, string heading, string details, string sourcePath, string expectModel, long expectSize)
        {
            return Confirm(owner, disk, heading, details, sourcePath, expectModel, expectSize, null, null);
        }

        // title / okText: wording for actions that are not a plain "erase" (e.g. "remove partitions, then convert").
        public static bool Confirm(IWin32Window owner, DiskInfo disk, string heading, string details, string sourcePath, string expectModel, long expectSize,
                                   string title, string okText)
        {
            string no = Refusal(disk, sourcePath, expectModel, expectSize);
            if (no != null)
            {
                MessageBox.Show(owner, "DriveCloner will not change that disk:\r\n\r\n" + no, "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Stop);
                return false;
            }
            using (DiskGate dlg = new DiskGate(disk, heading, details, title, okText))
                return dlg.ShowDialog(owner) == DialogResult.OK;
        }
    }

    // Second, independent confirmation for the EXPERIMENTAL destructive tools: the user must type an exact word.
    internal sealed class TypedConfirm : Form
    {
        private TypedConfirm(string title, string text, string word)
        {
            Text = title;
            Font = new Font(Theme.FontName, Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(520, 250);
            Label body = new Label(); body.Text = text; body.SetBounds(14, 12, 492, 150);
            Label ask = new Label(); ask.Text = "Type  " + word + "  to continue:"; ask.Font = new Font(Font, FontStyle.Bold);
            ask.ForeColor = Theme.Bad; ask.SetBounds(14, 172, 220, 20);
            TextBox box = new TextBox(); box.SetBounds(240, 169, 120, 23);
            Button ok = new FluentButton(); ok.Text = "Continue"; ok.Enabled = false; ok.DialogResult = DialogResult.OK; ok.SetBounds(326, 208, 86, 30);
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(420, 208, 86, 30);
            box.TextChanged += delegate { ok.Enabled = box.Text.Trim() == word; };   // exact, case-sensitive
            Controls.AddRange(new Control[] { body, ask, box, ok, cancel });
            AcceptButton = ok; CancelButton = cancel; ActiveControl = box;
            Ui.Fit(this);
        }

        public static bool Ask(IWin32Window owner, string title, string text, string word)
        {
            using (TypedConfirm f = new TypedConfirm(title, text, word))
                return f.ShowDialog(owner) == DialogResult.OK;
        }
    }

    // What to do to a freshly restored Windows so it sets itself up without a person at the keyboard.
    // Passwords are held in memory only (never saved to DriveCloner's settings).
    internal sealed class ProvisionOptions
    {
        public bool Enabled;
        public string NamePattern = "*";       // "*" = Windows picks a random name. Tokens: %SERIAL% %ASSET% %RAND4%
        public string AssetTag = "";
        public string AdminUser = "";
        public string AdminPassword = "";
        public string Locale = "";             // e.g. en-US; empty = ask during setup
        public string TimeZone = "";           // e.g. "Pacific Standard Time"; empty = leave
        public bool SkipOobe = true;
        public string Domain = "";
        public string DomainUser = "";
        public string DomainPassword = "";
        public string DomainOu = "";
        public string PpkgPath = "";
        public string ScriptsFolder = "";      // post-image tasks: every .cmd / .bat / .ps1 in it runs once at first boot
        public bool DriverPack = true;         // inject the driver pack that matches THIS PC's model
    }

    internal static class Provisioning
    {
        public static readonly ProvisionOptions Current = new ProvisionOptions();

        private static string X(string s)
        {
            return (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
        }

        public static string BiosSerial()
        {
            return HardwareInventory.First(@"root\CIMV2", "SELECT SerialNumber FROM Win32_BIOS", "SerialNumber");
        }

        // Turns the pattern into a valid NetBIOS name (max 15 of A-Z 0-9 -), or "*" for "let Windows pick".
        public static string ResolveName(ProvisionOptions o)
        {
            string p = (o.NamePattern ?? "").Trim();
            if (p.Length == 0 || p.IndexOf('*') >= 0) return "*";
            string serial = BiosSerial();
            string rand = Guid.NewGuid().ToString("N").Substring(0, 4).ToUpperInvariant();
            p = Regex.Replace(p, "%SERIAL%", serial ?? "", RegexOptions.IgnoreCase);
            p = Regex.Replace(p, "%ASSET%", o.AssetTag ?? "", RegexOptions.IgnoreCase);
            p = Regex.Replace(p, "%RAND4%", rand, RegexOptions.IgnoreCase);
            StringBuilder sb = new StringBuilder();
            foreach (char c in p)
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-') sb.Append(char.ToUpperInvariant(c));
            string name = sb.ToString().Trim('-');
            if (name.Length > 15) name = name.Substring(name.Length - 15).TrimStart('-');   // keep the unique tail (serial)
            bool allDigits = name.Length > 0;
            foreach (char c in name) if (c < '0' || c > '9') allDigits = false;
            if (name.Length == 0 || allDigits) return "*";
            return name;
        }

        private static string Arch(string winRoot)
        {
            string w = Path.Combine(winRoot, "Windows");
            if (Directory.Exists(Path.Combine(w, "SysArm32"))) return "arm64";
            if (Directory.Exists(Path.Combine(w, "SysWOW64"))) return "amd64";
            return "x86";
        }

        private static string Component(string name, string arch)
        {
            return "    <component name=\"" + name + "\" processorArchitecture=\"" + arch + "\" publicKeyToken=\"31bf3856ad364e35\" " +
                   "language=\"neutral\" versionScope=\"nonSxS\" xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\">\r\n";
        }

        public static string BuildUnattend(ProvisionOptions o, string arch, string computerName)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<unattend xmlns=\"urn:schemas-microsoft-com:unattend\">\r\n");

            sb.Append("  <settings pass=\"specialize\">\r\n");
            sb.Append(Component("Microsoft-Windows-Shell-Setup", arch));
            sb.Append("      <ComputerName>").Append(X(computerName)).Append("</ComputerName>\r\n");
            if (!string.IsNullOrEmpty(o.TimeZone)) sb.Append("      <TimeZone>").Append(X(o.TimeZone)).Append("</TimeZone>\r\n");
            sb.Append("    </component>\r\n");
            if (!string.IsNullOrEmpty(o.Domain))
            {
                sb.Append(Component("Microsoft-Windows-UnattendedJoin", arch));
                sb.Append("      <Identification>\r\n        <Credentials>\r\n");
                sb.Append("          <Domain>").Append(X(o.Domain)).Append("</Domain>\r\n");
                sb.Append("          <Username>").Append(X(o.DomainUser)).Append("</Username>\r\n");
                sb.Append("          <Password>").Append(X(o.DomainPassword)).Append("</Password>\r\n");
                sb.Append("        </Credentials>\r\n");
                sb.Append("        <JoinDomain>").Append(X(o.Domain)).Append("</JoinDomain>\r\n");
                if (!string.IsNullOrEmpty(o.DomainOu)) sb.Append("        <MachineObjectOU>").Append(X(o.DomainOu)).Append("</MachineObjectOU>\r\n");
                sb.Append("      </Identification>\r\n    </component>\r\n");
            }
            sb.Append("  </settings>\r\n");

            sb.Append("  <settings pass=\"oobeSystem\">\r\n");
            if (!string.IsNullOrEmpty(o.Locale))
            {
                sb.Append(Component("Microsoft-Windows-International-Core", arch));
                sb.Append("      <InputLocale>").Append(X(o.Locale)).Append("</InputLocale>\r\n");
                sb.Append("      <SystemLocale>").Append(X(o.Locale)).Append("</SystemLocale>\r\n");
                sb.Append("      <UILanguage>").Append(X(o.Locale)).Append("</UILanguage>\r\n");
                sb.Append("      <UserLocale>").Append(X(o.Locale)).Append("</UserLocale>\r\n");
                sb.Append("    </component>\r\n");
            }
            bool account = !string.IsNullOrEmpty(o.AdminUser);
            if (o.SkipOobe || account)
            {
                sb.Append(Component("Microsoft-Windows-Shell-Setup", arch));
                if (o.SkipOobe)
                {
                    sb.Append("      <OOBE>\r\n");
                    sb.Append("        <HideEULAPage>true</HideEULAPage>\r\n");
                    sb.Append("        <HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>\r\n");
                    sb.Append("        <HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>\r\n");
                    sb.Append("        <ProtectYourPC>3</ProtectYourPC>\r\n");
                    // the account pages may only be hidden when an account is created here - otherwise setup cannot finish
                    if (account)
                    {
                        sb.Append("        <HideOnlineAccountScreens>true</HideOnlineAccountScreens>\r\n");
                        sb.Append("        <HideLocalAccountScreen>true</HideLocalAccountScreen>\r\n");
                    }
                    sb.Append("      </OOBE>\r\n");
                }
                if (account)
                {
                    sb.Append("      <UserAccounts>\r\n        <LocalAccounts>\r\n          <LocalAccount wcm:action=\"add\">\r\n");
                    sb.Append("            <Password>\r\n              <Value>").Append(X(o.AdminPassword)).Append("</Value>\r\n");
                    sb.Append("              <PlainText>true</PlainText>\r\n            </Password>\r\n");
                    sb.Append("            <Group>Administrators</Group>\r\n");
                    sb.Append("            <Name>").Append(X(o.AdminUser)).Append("</Name>\r\n");
                    sb.Append("            <DisplayName>").Append(X(o.AdminUser)).Append("</DisplayName>\r\n");
                    sb.Append("          </LocalAccount>\r\n        </LocalAccounts>\r\n      </UserAccounts>\r\n");
                }
                sb.Append("    </component>\r\n");
            }
            sb.Append("  </settings>\r\n</unattend>\r\n");
            return sb.ToString();
        }

        private static string BatchSafe(string s)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in s ?? "")
                if (c != '"' && c != '%' && c != '&' && c != '|' && c != '<' && c != '>' && c != '^' && c != '!' && c >= 32) sb.Append(c);
            return sb.ToString().Trim();
        }

        // Writes the answer file, the first-boot script, the post-image tasks, the provisioning package and the model's
        // driver pack into the restored Windows at winRoot ("W:\"). Never throws: every problem comes back as a line of
        // text for the job summary, because the restore itself has already succeeded.
        public static List<string> Apply(Job job, string winRoot, ProvisionOptions o, string imagePath)
        {
            List<string> problems = new List<string>();
            if (o == null || !o.Enabled) return problems;
            string win = Path.Combine(winRoot, "Windows");
            if (!Directory.Exists(Path.Combine(win, "System32"))) return problems;
            job.Begin("Applying the deployment settings", 0);

            // 1. answer file
            try
            {
                bool generalized = true;
                try
                {
                    string sw = Path.Combine(win, @"System32\config\SOFTWARE");
                    OfflineLogin.SysprepInfo si = OfflineLogin.ReadSysprep(job, File.Exists(sw) ? sw : null, null, false);
                    if (si.Read) generalized = si.Sysprepped;
                }
                catch (Exception) { }
                if (!generalized)
                    problems.Add("The image is NOT generalized (sysprepped), so Windows will ignore the answer file (computer name, account, " +
                                 "setup pages). The first-boot script and drivers still apply.");
                string name = ResolveName(o);
                string dir = Path.Combine(win, @"Panther\Unattend");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "Unattend.xml"), BuildUnattend(o, Arch(winRoot), name), new UTF8Encoding(false));
                job.Log("Answer file written (computer name: " + (name == "*" ? "random" : name) +
                        (string.IsNullOrEmpty(o.AdminUser) ? "" : ", local admin: " + o.AdminUser) +
                        (string.IsNullOrEmpty(o.Domain) ? "" : ", joins domain: " + o.Domain) + ").");
                job.Note("Computer", name == "*" ? "(random name)" : name);
            }
            catch (Exception ex) { problems.Add("The answer file could not be written: " + ex.Message.Split('\r')[0]); }

            // 2. first-boot script + post-image tasks
            try
            {
                string scripts = Path.Combine(win, @"Setup\Scripts");
                string own = Path.Combine(scripts, "DriveCloner");
                Directory.CreateDirectory(own);
                int tasks = 0;
                if (!string.IsNullOrEmpty(o.ScriptsFolder) && Directory.Exists(o.ScriptsFolder))
                    foreach (string f in Directory.GetFiles(o.ScriptsFolder))
                    {
                        File.Copy(f, Path.Combine(own, Path.GetFileName(f)), true);
                        string e = Path.GetExtension(f).ToLowerInvariant();
                        if (e == ".cmd" || e == ".bat" || e == ".ps1") tasks++;
                    }
                StringBuilder sc = new StringBuilder();
                sc.Append("@echo off\r\nsetlocal EnableExtensions\r\n");
                sc.Append("set \"DC=%WINDIR%\\Setup\\Scripts\\DriveCloner\"\r\n");
                sc.Append("set \"LOG=%WINDIR%\\Temp\\DriveCloner-FirstBoot.log\"\r\n");
                sc.Append(">>\"%LOG%\" echo ==== %DATE% %TIME% DriveCloner first-boot tasks ====\r\n");
                sc.Append("reg add \"HKLM\\SOFTWARE\\DriveCloner\" /v DeployedOn /t REG_SZ /d \"")
                  .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append("\" /f >nul 2>&1\r\n");
                if (!string.IsNullOrEmpty(imagePath))
                    sc.Append("reg add \"HKLM\\SOFTWARE\\DriveCloner\" /v Image /t REG_SZ /d \"").Append(BatchSafe(Path.GetFileName(imagePath))).Append("\" /f >nul 2>&1\r\n");
                if (BatchSafe(o.AssetTag).Length > 0)
                    sc.Append("reg add \"HKLM\\SOFTWARE\\DriveCloner\" /v AssetTag /t REG_SZ /d \"").Append(BatchSafe(o.AssetTag)).Append("\" /f >nul 2>&1\r\n");
                sc.Append("for %%F in (\"%DC%\\*.cmd\" \"%DC%\\*.bat\") do if /I not \"%%~nxF\"==\"FirstBoot.cmd\" (\r\n");
                sc.Append("  >>\"%LOG%\" echo --- %%~nxF\r\n  call \"%%F\" >>\"%LOG%\" 2>&1\r\n)\r\n");
                sc.Append("for %%F in (\"%DC%\\*.ps1\") do (\r\n");
                sc.Append("  >>\"%LOG%\" echo --- %%~nxF\r\n  powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"%%F\" >>\"%LOG%\" 2>&1\r\n)\r\n");
                sc.Append("rem the answer file can hold passwords - remove it now that setup has used it\r\n");
                sc.Append("del /f /q \"%WINDIR%\\Panther\\Unattend\\Unattend.xml\" >nul 2>&1\r\n");
                sc.Append(">>\"%LOG%\" echo ==== %DATE% %TIME% done ====\r\nexit /b 0\r\n");
                File.WriteAllText(Path.Combine(own, "FirstBoot.cmd"), sc.ToString(), Encoding.ASCII);

                // Windows runs %WINDIR%\Setup\Scripts\SetupComplete.cmd once, as SYSTEM, at the end of setup.
                string complete = Path.Combine(scripts, "SetupComplete.cmd");
                const string callLine = "call \"%WINDIR%\\Setup\\Scripts\\DriveCloner\\FirstBoot.cmd\"";
                string existing = File.Exists(complete) ? File.ReadAllText(complete) : "";
                if (existing.IndexOf("DriveCloner\\FirstBoot.cmd", StringComparison.OrdinalIgnoreCase) < 0)
                    File.WriteAllText(complete, (existing.Length > 0 ? existing.TrimEnd() + "\r\n" : "@echo off\r\n") + callLine + "\r\n", Encoding.ASCII);
                job.Log("First-boot script written" + (tasks > 0 ? " with " + tasks + " post-image task(s)" : "") + ".");
            }
            catch (Exception ex) { problems.Add("The first-boot script could not be written: " + ex.Message.Split('\r')[0]); }

            string dism = Path.Combine(Environment.SystemDirectory, "dism.exe");

            // 3. provisioning package
            if (!string.IsNullOrEmpty(o.PpkgPath))
            {
                try
                {
                    if (!File.Exists(o.PpkgPath)) problems.Add("The provisioning package was not found: " + o.PpkgPath);
                    else
                    {
                        StringBuilder po = new StringBuilder();
                        int rc = Proc.Run(dism, "/English /Image:\"" + winRoot + "\" /Add-ProvisioningPackage /PackagePath:\"" + o.PpkgPath + "\"", null, null, po);
                        if (rc != 0) problems.Add("The provisioning package was not added (DISM code " + rc + "): " + Proc.Tail(po, 2));
                        else job.Log("Provisioning package added: " + Path.GetFileName(o.PpkgPath));
                    }
                }
                catch (Exception ex) { problems.Add("The provisioning package was not added: " + ex.Message.Split('\r')[0]); }
            }

            // 4. the driver pack for this PC's model
            if (o.DriverPack)
            {
                try
                {
                    string make, model;
                    DriverPacks.ThisModel(out make, out model);
                    string pack = DriverPacks.Find(make, model, imagePath);
                    if (pack == null) job.Log("No driver pack for \"" + make + " " + model + "\" was found (looked for DriverPacks\\" + DriverPacks.Safe(make) + "\\" + DriverPacks.Safe(model) + ").");
                    else
                    {
                        job.Begin("Injecting the driver pack for " + model, 0);
                        StringBuilder dout = new StringBuilder();
                        int rc = Proc.Run(dism, "/English /Image:\"" + winRoot + "\" /Add-Driver /Driver:\"" + pack + "\" /Recurse /ForceUnsigned", null, null, dout);
                        if (rc != 0) problems.Add("Some drivers from " + pack + " were not added (DISM code " + rc + "): " + Proc.Tail(dout, 2));
                        else job.Log("Driver pack injected: " + pack);
                        job.Note("Drivers", pack);
                    }
                }
                catch (Exception ex) { problems.Add("The driver pack was not injected: " + ex.Message.Split('\r')[0]); }
            }
            return problems;
        }
    }

    // Driver packs: one folder per hardware model -  DriverPacks\<Manufacturer>\<Model>\  (any .inf tree inside).
    // Looked for next to DriveCloner.exe, next to the image being restored, and in \DriverPacks on every drive (so the
    // IMAGES partition of the boot USB or a mapped share works). The model is the PC DriveCloner is RUNNING on, which is
    // the right one when the rescue environment restores a PC's own disk.
    internal static class DriverPacks
    {
        public static string Safe(string s)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in (s ?? "").Trim())
                sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '_' : c);
            string r = sb.ToString().Trim().TrimEnd('.');
            return r.Length > 0 ? r : "Unknown";
        }

        public static void ThisModel(out string make, out string model)
        {
            make = HardwareInventory.First(@"root\CIMV2", "SELECT Manufacturer FROM Win32_ComputerSystem", "Manufacturer") ?? "";
            model = HardwareInventory.First(@"root\CIMV2", "SELECT Model FROM Win32_ComputerSystem", "Model") ?? "";
        }

        public static string LocalRoot
        {
            get { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath) ?? ".", "DriverPacks"); }
        }

        public static List<string> Roots(string imagePath)
        {
            List<string> roots = new List<string>();
            roots.Add(LocalRoot);
            try { if (!string.IsNullOrEmpty(imagePath)) roots.Add(Path.Combine(Path.GetDirectoryName(imagePath) ?? "", "DriverPacks")); } catch (Exception) { }
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try { if (di.IsReady) roots.Add(Path.Combine(di.Name, "DriverPacks")); } catch (Exception) { }
            }
            return roots;
        }

        // The pack folder for a model, or null. Only folders that actually contain an .inf count.
        public static string Find(string make, string model, string imagePath)
        {
            if (string.IsNullOrEmpty(model)) return null;
            foreach (string root in Roots(imagePath))
            {
                try
                {
                    if (!Directory.Exists(root)) continue;
                    foreach (string cand in new string[] { Path.Combine(root, Safe(make), Safe(model)), Path.Combine(root, Safe(model)) })
                        if (Directory.Exists(cand) && Directory.GetFiles(cand, "*.inf", SearchOption.AllDirectories).Length > 0) return cand;
                }
                catch (Exception) { }
            }
            return null;
        }
    }

    // One line of facts about the PC DriveCloner is running on - appended to a CSV so booting each PC once builds a
    // fleet inventory (asset records, Windows 11 readiness).
    internal static class HardwareInventory
    {
        public static string First(string scope, string query, string prop)
        {
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(scope, query))
                    foreach (ManagementObject mo in s.Get())
                    {
                        object v = mo[prop];
                        if (v != null) return Convert.ToString(v, CultureInfo.InvariantCulture).Trim();
                    }
            }
            catch (Exception) { }
            return null;
        }

        private static List<ManagementObject> All(string scope, string query)
        {
            List<ManagementObject> list = new List<ManagementObject>();
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(scope, query))
                    foreach (ManagementObject mo in s.Get()) list.Add(mo);
            }
            catch (Exception) { }
            return list;
        }

        private static string Str(ManagementObject mo, string prop)
        {
            try { object v = mo[prop]; return v == null ? "" : Convert.ToString(v, CultureInfo.InvariantCulture).Trim(); }
            catch (Exception) { return ""; }
        }

        public static string Firmware()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control"))
                    if (k != null)
                    {
                        object v = k.GetValue("PEFirmwareType");
                        if (v != null) return Convert.ToInt32(v, CultureInfo.InvariantCulture) == 2 ? "UEFI" : "BIOS";
                    }
            }
            catch (Exception) { }
            try { return BootMenu.IsUefi() ? "UEFI" : "BIOS"; } catch (Exception) { }
            return "";
        }

        public static string SecureBoot()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State"))
                {
                    if (k == null) return "not supported";
                    object v = k.GetValue("UEFISecureBootEnabled");
                    if (v == null) return "unknown";
                    return Convert.ToInt32(v, CultureInfo.InvariantCulture) != 0 ? "on" : "off";
                }
            }
            catch (Exception) { return "unknown"; }
        }

        public static readonly string[] Columns =
        {
            "Date", "ComputerName", "Manufacturer", "Model", "Serial", "AssetTag", "BIOS", "CPU", "RAM_GB", "Firmware",
            "SecureBoot", "TPM", "Disks", "DiskHealth", "MACs", "OS"
        };

        public static string[] Collect()
        {
            string make = First(@"root\CIMV2", "SELECT Manufacturer FROM Win32_ComputerSystem", "Manufacturer") ?? "";
            string model = First(@"root\CIMV2", "SELECT Model FROM Win32_ComputerSystem", "Model") ?? "";
            string ramText = First(@"root\CIMV2", "SELECT TotalPhysicalMemory FROM Win32_ComputerSystem", "TotalPhysicalMemory") ?? "";
            double ram;
            string ramGb = double.TryParse(ramText, NumberStyles.Float, CultureInfo.InvariantCulture, out ram)
                ? Math.Round(ram / (1024.0 * 1024 * 1024)).ToString(CultureInfo.InvariantCulture) : "";
            string serial = First(@"root\CIMV2", "SELECT SerialNumber FROM Win32_BIOS", "SerialNumber") ?? "";
            string bios = First(@"root\CIMV2", "SELECT SMBIOSBIOSVersion FROM Win32_BIOS", "SMBIOSBIOSVersion") ?? "";
            string asset = First(@"root\CIMV2", "SELECT SMBIOSAssetTag FROM Win32_SystemEnclosure", "SMBIOSAssetTag") ?? "";
            string cpu = First(@"root\CIMV2", "SELECT Name FROM Win32_Processor", "Name") ?? "";
            string os = (First(@"root\CIMV2", "SELECT Caption FROM Win32_OperatingSystem", "Caption") ?? "") + " " +
                        (First(@"root\CIMV2", "SELECT Version FROM Win32_OperatingSystem", "Version") ?? "");
            if (WinPeBuilder.IsWinPe()) os = "(rescue environment) " + os;

            string tpm = "none found";
            foreach (ManagementObject mo in All(@"root\CIMV2\Security\MicrosoftTpm", "SELECT * FROM Win32_Tpm"))
            {
                string spec = Str(mo, "SpecVersion");
                tpm = spec.Length > 0 ? spec.Split(',')[0].Trim() : "present";
                break;
            }

            StringBuilder disks = new StringBuilder(), health = new StringBuilder();
            foreach (ManagementObject mo in All(@"root\Microsoft\Windows\Storage", "SELECT * FROM MSFT_PhysicalDisk"))
            {
                long size; long.TryParse(Str(mo, "Size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out size);
                string media = Str(mo, "MediaType");
                media = media == "4" ? "SSD" : (media == "3" ? "HDD" : "");
                if (disks.Length > 0) { disks.Append(" | "); health.Append(" | "); }
                disks.Append(Str(mo, "FriendlyName")).Append(" ").Append(Util.Size(size)).Append(media.Length > 0 ? " " + media : "")
                     .Append(" SN:").Append(Str(mo, "SerialNumber"));
                string h = Str(mo, "HealthStatus");
                health.Append(h == "0" ? "Healthy" : (h == "1" ? "WARNING" : (h == "2" ? "UNHEALTHY" : "unknown")));
            }
            // classic SMART "failure predicted" flag, where the driver exposes it
            foreach (ManagementObject mo in All(@"root\WMI", "SELECT * FROM MSStorageDriver_FailurePredictStatus"))
                if (string.Equals(Str(mo, "PredictFailure"), "True", StringComparison.OrdinalIgnoreCase))
                    health.Append(health.Length > 0 ? " | " : "").Append("SMART FAILURE PREDICTED");

            StringBuilder macs = new StringBuilder();
            try
            {
                foreach (System.Net.NetworkInformation.NetworkInterface n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Ethernet &&
                        n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211) continue;
                    string a = n.GetPhysicalAddress().ToString();
                    if (a.Length != 12) continue;
                    if (macs.Length > 0) macs.Append(" | ");
                    macs.Append(n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211 ? "WiFi " : "LAN ").Append(a);
                }
            }
            catch (Exception) { }

            return new string[]
            {
                DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), Environment.MachineName, make, model, serial, asset, bios, cpu,
                ramGb, Firmware(), SecureBoot(), tpm, disks.ToString(), health.ToString(), macs.ToString(), os.Trim()
            };
        }

        // Appends this PC as one row (the header is written when the file is new).
        public static void AppendTo(string csvPath, string[] row)
        {
            StringBuilder sb = new StringBuilder();
            if (!File.Exists(csvPath))
            {
                for (int i = 0; i < Columns.Length; i++) sb.Append(i > 0 ? "," : "").Append(Columns[i]);
                sb.Append("\r\n");
            }
            for (int i = 0; i < row.Length; i++) sb.Append(i > 0 ? "," : "").Append(JobReport.Csv(row[i]));
            sb.Append("\r\n");
            File.AppendAllText(csvPath, sb.ToString(), Encoding.UTF8);
        }
    }

    // BitLocker helpers built on manage-bde (present in full Windows; in the rescue environment only when the ISO was
    // built with the WinPE-SecureStartup / WinPE-EnhancedStorage packages, which "Build rescue ISO" now tries to add).
    internal static partial class BitLocker
    {
        private static string ManageBde { get { return Path.Combine(Environment.SystemDirectory, "manage-bde.exe"); } }
        public static bool Available { get { return File.Exists(ManageBde); } }

        // Unlocks a locked volume with its 48-digit recovery key. Throws with manage-bde's own message on failure.
        public static void Unlock(Job job, char letter, string recoveryKey)
        {
            if (!Available) throw new IOException("manage-bde.exe is not available here. Rebuild the rescue ISO with this version of DriveCloner (it adds BitLocker support).");
            string key = Regex.Replace(recoveryKey ?? "", @"[^0-9]", "");
            if (key.Length != 48) throw new IOException("A BitLocker recovery key is 48 digits (8 groups of 6).");
            StringBuilder groups = new StringBuilder();
            for (int i = 0; i < 48; i += 6) groups.Append(i > 0 ? "-" : "").Append(key.Substring(i, 6));
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(ManageBde, "-unlock " + letter + ": -RecoveryPassword " + groups, null, null, o);
            if (rc != 0) throw new IOException("Drive " + letter + ": could not be unlocked (manage-bde code " + rc + "): " + Proc.Tail(o, 3));
            if (job != null) job.Log("Drive " + letter + ": unlocked.");   // the key itself is never logged
        }

        // Suspends BitLocker on the Windows drive for ONE restart, so a boot-configuration change does not trigger the
        // recovery-key prompt. Protection resumes by itself after that restart. Returns true when it was suspended.
        public static bool SuspendForOneBoot(Job job, char letter)
        {
            try
            {
                if (!Available) return false;
                StringBuilder o = new StringBuilder();
                int rc = Proc.Run(ManageBde, "-protectors -disable " + letter + ": -RebootCount 1", null, null, o);
                if (job != null)
                    job.Log(rc == 0 ? "BitLocker on " + letter + ": is suspended for the next restart only (it resumes by itself)."
                                    : "Note: BitLocker on " + letter + ": could not be suspended (manage-bde code " + rc + ") - have the recovery key ready.");
                return rc == 0;
            }
            catch (Exception) { return false; }
        }
    }

    // ------------------------------------------------------------------------------------
    //  Ui, Taskbar, Util, EraseConfirm
    // ------------------------------------------------------------------------------------
    internal static class Ui
    {
        public static float TestZoom = 1f;

        public static float Pt(float points)
        {
            return points * TestZoom;
        }

        public static float Factor()
        {
            if (TestZoom != 1f) return TestZoom;
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f;
            }
            catch (Exception) { return 1f; }
        }

        public static void Fit(Form form)
        {
            float f = Factor();
            if (f > 1.01f) form.Scale(new SizeF(f, f));
            Theme.Apply(form);   // every window is sized through here, so this is also where it gets the app's look
        }
    }

    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eedaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(IntPtr hwnd, ulong completed, ulong total);
        void SetProgressState(IntPtr hwnd, int state);
    }

    [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090"), ClassInterface(ClassInterfaceType.None)]
    internal class TaskbarListObject { }

    internal static class Taskbar
    {
        public const int None = 0, Busy = 1, Normal = 2, Error = 4, Paused = 8;
        private static ITaskbarList3 list;
        private static bool unavailable;

        private static ITaskbarList3 Get()
        {
            if (list == null && !unavailable)
            {
                try
                {
                    list = (ITaskbarList3)new TaskbarListObject();
                    list.HrInit();
                }
                catch (Exception)
                {
                    unavailable = true;
                    list = null;
                }
            }
            return list;
        }

        public static void State(Form f, int state)
        {
            try
            {
                ITaskbarList3 l = Get();
                if (l != null && f.IsHandleCreated) l.SetProgressState(f.Handle, state);
            }
            catch (Exception) { }
        }

        public static void Value(Form f, long done, long total)
        {
            try
            {
                ITaskbarList3 l = Get();
                if (l != null && f.IsHandleCreated && total > 0) l.SetProgressValue(f.Handle, (ulong)Math.Max(0, done), (ulong)total);
            }
            catch (Exception) { }
        }

        public static void Flash(Form f)
        {
            try
            {
                if (Form.ActiveForm == f || !f.IsHandleCreated) return;
                Native.FLASHWINFO info = new Native.FLASHWINFO();
                info.cbSize = (uint)Marshal.SizeOf(typeof(Native.FLASHWINFO));
                info.hwnd = f.Handle;
                info.dwFlags = Native.FLASHW_ALL | Native.FLASHW_TIMERNOFG;
                info.uCount = uint.MaxValue;
                Native.FlashWindowEx(ref info);
            }
            catch (Exception) { }
        }
    }

    internal static class Util
    {
        public static string Size(long bytes)
        {
            double b = bytes;
            if (b >= 1099511627776.0) return (b / 1099511627776.0).ToString("0.00", CultureInfo.InvariantCulture) + " TB";
            if (b >= 1073741824.0) return (b / 1073741824.0).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
            if (b >= 1048576.0) return (b / 1048576.0).ToString("0", CultureInfo.InvariantCulture) + " MB";
            if (b >= 1024.0) return (b / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB";
            return bytes.ToString(CultureInfo.InvariantCulture) + " bytes";
        }

        public static string Duration(double seconds)
        {
            if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds)) return "";
            long s = (long)seconds;
            if (s >= 3600) return (s / 3600) + " h " + ((s % 3600) / 60) + " min";
            if (s >= 60) return (s / 60) + " min " + (s % 60) + " s";
            return s + " s";
        }
    }
}
