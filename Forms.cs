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
    internal sealed class EraseConfirm : Form
    {
        private readonly TextBox box;
        private readonly Button ok;

        public EraseConfirm(string heading, string details)
        {
            Text = "Confirm - this erases a drive";
            Font = new Font("Segoe UI", Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(560, 300);

            Label head = new Label();
            head.Text = heading;
            head.Font = new Font(Font, FontStyle.Bold);
            head.ForeColor = Theme.Bad;
            head.SetBounds(14, 12, 532, 22);

            Label body = new Label();
            body.Text = details;
            body.SetBounds(14, 40, 532, 170);

            Label ask = new Label();
            ask.Text = "Type ERASE to continue:";
            ask.SetBounds(14, 222, 150, 20);

            box = new TextBox();
            box.SetBounds(168, 219, 140, 23);
            box.TextChanged += delegate { ok.Enabled = box.Text.Trim() == "ERASE"; };

            ok = new FluentButton();
            ok.Text = "Erase and continue";
            ok.Enabled = false;
            ok.DialogResult = DialogResult.OK;
            ok.SetBounds(300, 258, 150, 30);

            Button cancel = new FluentButton();
            cancel.Text = "Cancel";
            cancel.DialogResult = DialogResult.Cancel;
            cancel.SetBounds(458, 258, 88, 30);

            Controls.AddRange(new Control[] { head, body, ask, box, ok, cancel });
            AcceptButton = ok;
            CancelButton = cancel;
            Ui.Fit(this);
        }
    }

    // ------------------------------------------------------------------------------------
    //  Main window
    // ------------------------------------------------------------------------------------
    // Optional Hashcat integration: builds the correct command for the saved .pwdump and launches Hashcat
    // (in its own console, where its live status belongs) when hashcat.exe can be found.
    internal static class Hashcat
    {
        public static string Find()
        {
            List<string> cands = new List<string>();
            try { cands.Add(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath) ?? ".", "hashcat.exe")); } catch (Exception) { }
            cands.Add(Path.Combine(Ventoy.AppDir, "hashcat.exe"));
            try
            {
                foreach (string p in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
                {
                    string t = p.Trim();
                    if (t.Length > 0) cands.Add(Path.Combine(t, "hashcat.exe"));
                }
            }
            catch (Exception) { }
            foreach (string c in cands)
            {
                try { if (File.Exists(c)) return c; } catch (Exception) { }
            }
            return null;
        }

        public static void Suggest(Job job, string pwdumpPath, string wordlist)
        {
            if (pwdumpPath == null) return;
            string exe = Find();
            // Add a mutation rule so common-word variants (Password123!, Summer2024!, l33t, etc.) are tried too.
            // Rule names vary by hashcat version (best64 on v6, best66 on v8), so pick the first one present.
            string rule = null;
            if (exe != null)
            {
                try
                {
                    string rdir = Path.Combine(Path.GetDirectoryName(exe), "rules");
                    string[] prefer = { "best64.rule", "best66.rule", "top10_2025.rule", "rockyou-30000.rule", "dive.rule" };
                    foreach (string nm in prefer)
                    {
                        string r = Path.Combine(rdir, nm);
                        if (File.Exists(r)) { rule = r; break; }
                    }
                }
                catch (Exception) { }
            }
            string ruleArg = rule != null ? " -r \"" + rule + "\"" : "";
            string ruleShown = rule != null ? " -r \"" + rule + "\"" : "";
            job.Log("For a full GPU crack with Hashcat:  " + (exe ?? "hashcat") +
                " -m 1000 -a 0 --username \"" + pwdumpPath + "\" \"" + (wordlist ?? "rockyou.txt") + "\"" + ruleShown);
            if (exe == null)
            {
                job.Log("(hashcat.exe was not found next to DriveCloner or on PATH - put it there to launch it automatically.)");
                return;
            }
            if (wordlist == null) return;
            try
            {
                string hcdir = Path.GetDirectoryName(exe);
                if (!Directory.Exists(Path.Combine(hcdir, "OpenCL")) && !Directory.Exists(Path.Combine(hcdir, "modules")))
                    job.Log("Warning: hashcat.exe appears separated from its support folders (no OpenCL/modules alongside it); it may fail to start. Keep the whole hashcat folder together.");
                string args = "/k \"\"" + exe + "\" -m 1000 -a 0 --username \"" + pwdumpPath + "\" \"" + wordlist + "\"" + ruleArg + "\"";
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", args);
                psi.UseShellExecute = true;
                psi.WorkingDirectory = hcdir;
                Process.Start(psi);
                job.Log("Launched Hashcat in a new console window" + (rule != null ? " (with " + Path.GetFileName(rule) + " rules)" : "") +
                        " - watch it there for recovered passwords.");
            }
            catch (Exception ex) { job.Log("Could not launch Hashcat: " + ex.Message); }
        }
    }

    // Dialog for choosing an account and a new (or blank) password for an offline SAM reset.
    internal sealed class ResetPasswordForm : Form
    {
        private readonly ComboBox cbUser = new FluentCombo();
        private readonly TextBox txtPw = new TextBox();
        private readonly CheckBox chkBlank = new FluentCheck();
        private readonly TextBox txtConfirm = new TextBox();
        private readonly Button ok = new FluentButton();
        private readonly List<SamAccount> users;

        public enum AccountAction { Password, Enable, Disable, Promote }
        public uint Rid;
        public string NewPassword;   // null = blank the password
        public AccountAction Action = AccountAction.Password;

        public ResetPasswordForm(List<SamAccount> users, string driveRoot)
        {
            this.users = users;
            Text = "Offline password reset - " + driveRoot;
            Font = new Font("Segoe UI", Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(470, 258);

            Label l1 = new Label(); l1.Text = "Account on " + driveRoot + ":"; l1.SetBounds(14, 14, 442, 18);
            cbUser.DropDownStyle = ComboBoxStyle.DropDownList; cbUser.SetBounds(14, 34, 442, 24);
            foreach (SamAccount u in users) cbUser.Items.Add(u.ToString());
            if (cbUser.Items.Count > 0) cbUser.SelectedIndex = 0;

            chkBlank.Text = "Blank the password (sign in with no password)"; chkBlank.SetBounds(14, 66, 442, 22);
            chkBlank.CheckedChanged += delegate { txtPw.Enabled = !chkBlank.Checked; };

            Label l2 = new Label(); l2.Text = "New password:"; l2.SetBounds(14, 96, 100, 18);
            txtPw.SetBounds(120, 93, 336, 23); txtPw.UseSystemPasswordChar = true;

            Label warn = new Label();
            warn.Text = "This overwrites the account's stored password on the OFFLINE Windows install. The SAM hive is backed " +
                        "up first (SAM.<time>.bak). Only for drives / PCs you administer.";
            warn.SetBounds(14, 124, 442, 50); warn.ForeColor = Theme.Bad;

            Label l3 = new Label(); l3.Text = "Type RESET to confirm:"; l3.SetBounds(14, 186, 150, 20);
            txtConfirm.SetBounds(172, 183, 120, 23);
            txtConfirm.TextChanged += delegate { ok.Enabled = txtConfirm.Text.Trim() == "RESET" && cbUser.SelectedIndex >= 0; };

            ok.Text = "Reset password"; ok.Enabled = false; ok.DialogResult = DialogResult.OK; ok.SetBounds(248, 218, 140, 30);
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(396, 218, 60, 30);
            ok.Click += delegate
            {
                Action = AccountAction.Password;
                Rid = this.users[cbUser.SelectedIndex].Rid;
                NewPassword = chkBlank.Checked ? null : txtPw.Text;
            };

            Button btnEnable = new FluentButton(); btnEnable.Text = "Enable"; btnEnable.DialogResult = DialogResult.OK; btnEnable.SetBounds(14, 218, 96, 30);
            btnEnable.Click += delegate { Action = AccountAction.Enable; Rid = this.users[cbUser.SelectedIndex].Rid; };
            Button btnDisable = new FluentButton(); btnDisable.Text = "Disable"; btnDisable.DialogResult = DialogResult.OK; btnDisable.SetBounds(116, 218, 96, 30);
            btnDisable.Click += delegate { Action = AccountAction.Disable; Rid = this.users[cbUser.SelectedIndex].Rid; };

            Button btnPromote = new FluentButton(); btnPromote.Text = "Promote (chntpw)"; btnPromote.DialogResult = DialogResult.OK; btnPromote.SetBounds(300, 183, 156, 27);
            btnPromote.Click += delegate { Action = AccountAction.Promote; Rid = this.users[cbUser.SelectedIndex].Rid; };

            Controls.AddRange(new Control[] { l1, cbUser, chkBlank, l2, txtPw, warn, l3, txtConfirm, btnEnable, btnDisable, btnPromote, ok, cancel });
            AcceptButton = ok; CancelButton = cancel;
            Ui.Fit(this);
        }
    }

    // "Deployment settings": what DriveCloner adds to a restored Windows image so it sets itself up unattended.
    internal sealed class ProvisionForm : Form
    {
        private readonly CheckBox chkOn = new FluentCheck();
        private readonly TextBox txtName = new TextBox(), txtAsset = new TextBox(), txtUser = new TextBox(), txtPw = new TextBox();
        private readonly TextBox txtLocale = new TextBox(), txtZone = new TextBox();
        private readonly CheckBox chkOobe = new FluentCheck(), chkDrivers = new FluentCheck();
        private readonly TextBox txtDomain = new TextBox(), txtDomUser = new TextBox(), txtDomPw = new TextBox(), txtOu = new TextBox();
        private readonly TextBox txtPpkg = new TextBox(), txtScripts = new TextBox();

        private Label L(string text, int x, int y, int w)
        {
            Label l = new Label(); l.Text = text; l.SetBounds(x, y + 3, w, 18); Controls.Add(l); return l;
        }

        public ProvisionForm(ProvisionOptions o)
        {
            Text = "Deployment settings (answer file, first-boot tasks, drivers)";
            Font = new Font("Segoe UI", Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(640, 520);

            chkOn.Text = "Apply these settings after every \"Restore\" of a Windows image (.wim)";
            chkOn.Checked = o.Enabled; chkOn.SetBounds(14, 10, 610, 22);
            Label note = new Label();
            note.Text = "The answer file only takes effect on a GENERALIZED (sysprepped) image. Passwords are kept in memory only, are written " +
                        "into the restored Windows for setup to use, and the first-boot script deletes that file afterwards.";
            note.ForeColor = Theme.Sub; note.SetBounds(14, 34, 612, 34);

            int y = 76;
            L("Computer name:", 14, y, 110); txtName.Text = o.NamePattern; txtName.SetBounds(130, y, 170, 23);
            L("* = random.  Tokens: %SERIAL%  %ASSET%  %RAND4%   e.g.  LAB-%SERIAL%", 310, y, 320);
            y += 30;
            L("Asset tag:", 14, y, 110); txtAsset.Text = o.AssetTag; txtAsset.SetBounds(130, y, 170, 23);
            L("(saved in the PC's registry: HKLM\\SOFTWARE\\DriveCloner)", 310, y, 320);
            y += 30;
            L("Local admin user:", 14, y, 110); txtUser.Text = o.AdminUser; txtUser.SetBounds(130, y, 170, 23);
            L("Password:", 310, y, 60); txtPw.Text = o.AdminPassword; txtPw.UseSystemPasswordChar = true; txtPw.SetBounds(376, y, 250, 23);
            y += 30;
            L("Language / region:", 14, y, 110); txtLocale.Text = o.Locale; txtLocale.SetBounds(130, y, 170, 23);
            L("e.g. en-US, de-DE  (empty = setup asks)", 310, y, 320);
            y += 30;
            L("Time zone:", 14, y, 110); txtZone.Text = o.TimeZone; txtZone.SetBounds(130, y, 250, 23);
            L("e.g. W. Europe Standard Time", 390, y, 240);
            y += 30;
            chkOobe.Text = "Skip the first-run setup pages (licence, privacy, WiFi; the account pages too when an admin user is given above)";
            chkOobe.Checked = o.SkipOobe; chkOobe.SetBounds(14, y, 612, 22);
            y += 34;
            L("Join domain:", 14, y, 110); txtDomain.Text = o.Domain; txtDomain.SetBounds(130, y, 170, 23);
            L("OU (optional):", 310, y, 80); txtOu.Text = o.DomainOu; txtOu.SetBounds(396, y, 230, 23);
            y += 30;
            L("Domain join user:", 14, y, 110); txtDomUser.Text = o.DomainUser; txtDomUser.SetBounds(130, y, 170, 23);
            L("Password:", 310, y, 60); txtDomPw.Text = o.DomainPassword; txtDomPw.UseSystemPasswordChar = true; txtDomPw.SetBounds(376, y, 250, 23);
            y += 34;
            L("Provisioning pkg:", 14, y, 110); txtPpkg.Text = o.PpkgPath; txtPpkg.SetBounds(130, y, 410, 23);
            Button bp = new FluentButton(); bp.Text = "Browse..."; bp.SetBounds(546, y - 1, 80, 25);
            bp.Click += delegate
            {
                using (OpenFileDialog d = Dlg.Open())
                {
                    d.Filter = "Provisioning package (*.ppkg)|*.ppkg|All files (*.*)|*.*";
                    if (d.ShowDialog(this) == DialogResult.OK) txtPpkg.Text = d.FileName;
                }
            };
            y += 30;
            L("Post-image tasks:", 14, y, 110); txtScripts.Text = o.ScriptsFolder; txtScripts.SetBounds(130, y, 410, 23);
            Button bs = new FluentButton(); bs.Text = "Browse..."; bs.SetBounds(546, y - 1, 80, 25);
            bs.Click += delegate
            {
                using (FolderBrowserDialog d = new FolderBrowserDialog())
                {
                    d.Description = "Folder of scripts (.cmd / .bat / .ps1) and installers to copy into the restored Windows. The scripts run once, as SYSTEM, at the end of setup.";
                    if (d.ShowDialog(this) == DialogResult.OK) txtScripts.Text = d.SelectedPath;
                }
            };
            y += 26;
            Label sn = new Label();
            sn.Text = "Every .cmd / .bat / .ps1 in that folder runs once at the end of Windows setup (as SYSTEM, no user signed in). " +
                      "Note: Windows does not run this first-boot script on installs activated with an OEM product key.";
            sn.ForeColor = Theme.Sub; sn.SetBounds(130, y, 496, 34);
            y += 40;
            chkDrivers.Text = "Inject the driver pack that matches THIS PC's model  (DriverPacks\\<Manufacturer>\\<Model>)";
            chkDrivers.Checked = o.DriverPack; chkDrivers.SetBounds(14, y, 612, 22);

            Button ok = new FluentButton(); ok.Text = "OK"; ok.SetBounds(446, 478, 86, 30);
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(540, 478, 86, 30);
            ok.Click += delegate
            {
                if (txtDomain.Text.Trim().Length > 0 && (txtDomUser.Text.Trim().Length == 0 || txtDomPw.Text.Length == 0))
                {
                    MessageBox.Show(this, "A domain join needs the user name and password of an account that may join PCs to the domain.",
                        "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                o.Enabled = chkOn.Checked;
                o.NamePattern = txtName.Text.Trim().Length > 0 ? txtName.Text.Trim() : "*";
                o.AssetTag = txtAsset.Text.Trim();
                o.AdminUser = txtUser.Text.Trim();
                o.AdminPassword = txtPw.Text;
                o.Locale = txtLocale.Text.Trim();
                o.TimeZone = txtZone.Text.Trim();
                o.SkipOobe = chkOobe.Checked;
                o.Domain = txtDomain.Text.Trim();
                o.DomainUser = txtDomUser.Text.Trim();
                o.DomainPassword = txtDomPw.Text;
                o.DomainOu = txtOu.Text.Trim();
                o.PpkgPath = txtPpkg.Text.Trim().Trim('"');
                o.ScriptsFolder = txtScripts.Text.Trim().Trim('"');
                o.DriverPack = chkDrivers.Checked;
                DialogResult = DialogResult.OK;
            };
            Controls.AddRange(new Control[] { chkOn, note, txtName, txtAsset, txtUser, txtPw, txtLocale, txtZone, chkOobe, txtDomain, txtOu,
                                              txtDomUser, txtDomPw, txtPpkg, bp, txtScripts, bs, sn, chkDrivers, ok, cancel });
            AcceptButton = ok; CancelButton = cancel;
            Ui.Fit(this);
        }
    }

    // Asks for a locked drive and its 48-digit BitLocker recovery key.
    internal sealed class BitLockerForm : Form
    {
        private readonly ComboBox cb = new FluentCombo();
        private readonly TextBox key = new TextBox();
        public char Letter;
        public string Key;

        public BitLockerForm()
        {
            Text = "Unlock a BitLocker drive";
            Font = new Font("Segoe UI", Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(520, 170);
            Label l1 = new Label(); l1.Text = "Locked drive:"; l1.SetBounds(14, 17, 110, 18);
            cb.DropDownStyle = ComboBoxStyle.DropDown; cb.SetBounds(130, 14, 80, 24);
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try { if (di.DriveType == DriveType.Fixed && !di.IsReady) cb.Items.Add(di.Name.Substring(0, 2)); } catch (Exception) { }
            }
            if (cb.Items.Count > 0) cb.SelectedIndex = 0;
            Label l2 = new Label(); l2.Text = "Recovery key:"; l2.SetBounds(14, 53, 110, 18);
            key.SetBounds(130, 50, 376, 23);
            Label hint = new Label();
            hint.Text = "The 48-digit key (8 groups of 6 digits). For a Microsoft account: account.microsoft.com/devices/recoverykey; " +
                        "for a school / work PC ask whoever manages Entra ID / Active Directory. The key is not logged or saved.";
            hint.ForeColor = Theme.Sub; hint.SetBounds(130, 78, 376, 48);
            Button ok = new FluentButton(); ok.Text = "Unlock"; ok.SetBounds(326, 130, 86, 30);
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(420, 130, 86, 30);
            ok.Click += delegate
            {
                string t = cb.Text.Trim();
                if (t.Length == 0 || !char.IsLetter(t[0])) { MessageBox.Show(this, "Type the drive letter, e.g. C:", "DriveCloner"); return; }
                Letter = char.ToUpperInvariant(t[0]);
                Key = key.Text;
                DialogResult = DialogResult.OK;
            };
            Controls.AddRange(new Control[] { l1, cb, l2, key, hint, ok, cancel });
            AcceptButton = ok; CancelButton = cancel;
            Ui.Fit(this);
        }
    }

    // Image library: every .wim in a folder (a share, the IMAGES partition...) with what is inside it and a free-text
    // note per image (kept next to it as <name>.wim.notes.txt), so "which image is the current one" has an answer.
    internal sealed class ImageLibraryForm : Form
    {
        private readonly TextBox txtFolder = new TextBox();
        private readonly ListView list = new ListView();
        private readonly TextBox txtNote = new TextBox();
        public string SelectedPath;

        private static string NotePath(string wim) { return wim + ".notes.txt"; }

        public ImageLibraryForm(string startFolder)
        {
            Text = "Image library";
            Font = new Font("Segoe UI", Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(820, 470);

            Label l = new Label(); l.Text = "Folder:"; l.SetBounds(12, 15, 50, 18);
            txtFolder.Text = startFolder ?? ""; txtFolder.SetBounds(66, 12, 560, 23);
            Button browse = new FluentButton(); browse.Text = "Browse..."; browse.SetBounds(632, 11, 84, 25);
            Button scan = new FluentButton(); scan.Text = "Scan"; scan.SetBounds(722, 11, 86, 25);
            list.View = View.Details; list.FullRowSelect = true; list.HideSelection = false; list.MultiSelect = false;
            list.Columns.Add("File", 190); list.Columns.Add("#", 30); list.Columns.Add("Image name", 250);
            list.Columns.Add("Needs", 80); list.Columns.Add("File size", 80); list.Columns.Add("Saved", 120);
            list.SetBounds(12, 44, 796, 270);
            Label ln = new Label(); ln.Text = "Note for the selected image file:"; ln.SetBounds(12, 322, 400, 18);
            txtNote.Multiline = true; txtNote.ScrollBars = ScrollBars.Vertical; txtNote.SetBounds(12, 342, 796, 76);
            Button save = new FluentButton(); save.Text = "Save note"; save.SetBounds(12, 428, 110, 30);
            Button use = new FluentButton(); use.Text = "Use this image for Restore"; use.SetBounds(520, 428, 196, 30);
            Button close = new FluentButton(); close.Text = "Close"; close.DialogResult = DialogResult.Cancel; close.SetBounds(722, 428, 86, 30);

            browse.Click += delegate
            {
                using (FolderBrowserDialog d = new FolderBrowserDialog())
                {
                    d.Description = "Folder that holds the Windows images (.wim)";
                    if (Directory.Exists(txtFolder.Text)) d.SelectedPath = txtFolder.Text;
                    if (d.ShowDialog(this) == DialogResult.OK) { txtFolder.Text = d.SelectedPath; Scan(); }
                }
            };
            scan.Click += delegate { Scan(); };
            list.SelectedIndexChanged += delegate
            {
                txtNote.Text = "";
                if (list.SelectedItems.Count == 0) return;
                try { string n = NotePath((string)list.SelectedItems[0].Tag); if (File.Exists(n)) txtNote.Text = File.ReadAllText(n); } catch (Exception) { }
            };
            save.Click += delegate
            {
                if (list.SelectedItems.Count == 0) return;
                try
                {
                    string n = NotePath((string)list.SelectedItems[0].Tag);
                    if (txtNote.Text.Trim().Length == 0) { if (File.Exists(n)) File.Delete(n); }
                    else File.WriteAllText(n, txtNote.Text, Encoding.UTF8);
                }
                catch (Exception ex) { MessageBox.Show(this, "The note could not be saved: " + ex.Message, "DriveCloner"); }
            };
            use.Click += delegate
            {
                if (list.SelectedItems.Count == 0) return;
                SelectedPath = (string)list.SelectedItems[0].Tag;
                DialogResult = DialogResult.OK;
            };
            list.DoubleClick += delegate { use.PerformClick(); };
            Controls.AddRange(new Control[] { l, txtFolder, browse, scan, list, ln, txtNote, save, use, close });
            CancelButton = close;
            Ui.Fit(this);
            Shown += delegate { if (Directory.Exists(txtFolder.Text)) Scan(); };
        }

        private void Scan()
        {
            list.Items.Clear();
            string folder = txtFolder.Text.Trim().Trim('"');
            if (!Directory.Exists(folder)) { MessageBox.Show(this, "That folder was not found.", "DriveCloner"); return; }
            Cursor = Cursors.WaitCursor;
            try
            {
                string[] files = Directory.GetFiles(folder, "*.wim");
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (string f in files)
                {
                    FileInfo fi = new FileInfo(f);
                    List<WimEdition> eds;
                    try { eds = Wim.Editions(f); } catch (Exception) { eds = new List<WimEdition>(); }
                    if (eds.Count == 0)
                    {
                        ListViewItem bad = new ListViewItem(new string[] { fi.Name, "", "(could not be read - damaged?)", "", Util.Size(fi.Length),
                                                                           fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) });
                        bad.Tag = f; bad.ForeColor = Theme.Bad; list.Items.Add(bad);
                        continue;
                    }
                    foreach (WimEdition e in eds)
                    {
                        ListViewItem it = new ListViewItem(new string[] { fi.Name, e.Index.ToString(CultureInfo.InvariantCulture),
                            e.Name.Length > 0 ? e.Name : "(no name)", e.Size > 0 ? Util.Size(e.Size) : "", Util.Size(fi.Length),
                            fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) });
                        it.Tag = f; list.Items.Add(it);
                    }
                }
                if (list.Items.Count == 0) MessageBox.Show(this, "No .wim images are in that folder.", "DriveCloner");
            }
            catch (Exception ex) { MessageBox.Show(this, "Could not read that folder: " + ex.Message, "DriveCloner"); }
            finally { Cursor = Cursors.Default; }
        }
    }
}
