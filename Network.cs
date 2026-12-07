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
    // Recently used SMB shares (path + user, and optionally a password), so the Network (SMB) dialog can offer them again.
    // Kept in two places:
    //  - this PC's app folder (%LOCALAPPDATA%\DriveCloner\saved-shares.txt). Only here is a password ever stored, and only
    //    encrypted with Windows DPAPI for the current user - it can't be read on another PC or by another account.
    //  - the boot USB (the drive holding DriveClonerPE.iso, or labelled Ventoy), as DriveCloner-shares.txt. Paths and user
    //    names only, never a password. WinPE runs from a RAM drive that is wiped on every boot, so this is what lets the
    //    rescue USB remember shares between boots (and carries shares used on a normal PC over to the rescue USB).
    internal sealed class SavedShare
    {
        public string Unc = "";
        public string User = "";
        public string Password = "";   // plain text in memory only; empty when none is saved (or it could not be decrypted)
        public DateTime LastUsed = DateTime.MinValue;

        public override string ToString() { return Unc; }   // what the share combo box shows and edits

        public string Describe()
        {
            string who = string.IsNullOrEmpty(User) ? "no user name" : User;
            return who + (Password.Length > 0 ? ", password saved" : "") +
                   (LastUsed > DateTime.MinValue ? ", last used " + LastUsed.ToString("d MMM yyyy", CultureInfo.InvariantCulture) : "");
        }
    }

    internal static class SavedShares
    {
        private const int MaxShares = 10;
        private const string LocalName = "saved-shares.txt";
        private const string UsbName = "DriveCloner-shares.txt";
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DriveCloner.SavedShares.v1");

        // Passwords can be remembered only on a normal Windows: in WinPE the DPAPI keys live on the RAM drive and are
        // gone after a reboot, so a saved password could never be read back.
        public static bool CanRememberPasswords { get { return !WinPeBuilder.IsWinPe(); } }

        private static string LocalFile
        {
            get { try { return Path.Combine(Ventoy.AppDir, LocalName); } catch (Exception) { return Path.Combine(Path.GetTempPath(), LocalName); } }
        }

        // The boot USB's data partition, or null. Same test the WiFi report uses.
        private static string BootUsbRoot()
        {
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady || di.DriveType == DriveType.CDRom || di.DriveType == DriveType.Network) continue;
                    if (string.Equals(di.Name, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase)) continue;
                    if (File.Exists(Path.Combine(di.Name, "DriveClonerPE.iso")) ||
                        string.Equals(di.VolumeLabel, "Ventoy", StringComparison.OrdinalIgnoreCase))
                        return di.Name;
                }
                catch (Exception) { }
            }
            return null;
        }

        private static string Key(SavedShare s) { return (s.Unc.TrimEnd('\\') + "|" + s.User).ToLowerInvariant(); }

        // Most recently used first. Never throws.
        public static List<SavedShare> Load()
        {
            Dictionary<string, SavedShare> all = new Dictionary<string, SavedShare>();
            ReadInto(all, LocalFile, true);
            string usb = BootUsbRoot();
            if (usb != null) ReadInto(all, Path.Combine(usb, UsbName), false);
            if (all.Count == 0) MigrateLastShare(all);
            List<SavedShare> list = new List<SavedShare>(all.Values);
            list.Sort(delegate(SavedShare a, SavedShare b) { return b.LastUsed.CompareTo(a.LastUsed); });
            if (list.Count > MaxShares) list.RemoveRange(MaxShares, list.Count - MaxShares);
            return list;
        }

        // Line format (UTF-8, tab-separated): unc, user, last-used (UTC ticks), DPAPI-protected password in base64 (or empty).
        private static void ReadInto(Dictionary<string, SavedShare> all, string file, bool trustPasswords)
        {
            try
            {
                if (!File.Exists(file)) return;
                foreach (string line in File.ReadAllLines(file, Encoding.UTF8))
                {
                    if (line.Length == 0 || line[0] == '#') continue;
                    string[] f = line.Split('\t');
                    if (f.Length < 1 || !f[0].StartsWith("\\\\")) continue;
                    SavedShare s = new SavedShare();
                    s.Unc = f[0].Trim();
                    s.User = f.Length > 1 ? f[1].Trim() : "";
                    long ticks;
                    if (f.Length > 2 && long.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks) &&
                        ticks > 0 && ticks <= DateTime.MaxValue.Ticks)
                        s.LastUsed = new DateTime(ticks, DateTimeKind.Utc).ToLocalTime();
                    if (trustPasswords && f.Length > 3 && f[3].Length > 0) s.Password = Unprotect(f[3]);
                    SavedShare have;
                    if (all.TryGetValue(Key(s), out have))
                    {
                        if (s.LastUsed > have.LastUsed) have.LastUsed = s.LastUsed;
                        if (have.Password.Length == 0) have.Password = s.Password;
                    }
                    else all[Key(s)] = s;
                }
            }
            catch (Exception) { }
        }

        // Older versions remembered only the last share + user in the registry.
        private static void MigrateLastShare(Dictionary<string, SavedShare> all)
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software\\DriveCloner"))
                {
                    if (k == null) return;
                    string unc = k.GetValue("LastShare") as string;
                    if (string.IsNullOrEmpty(unc) || !unc.StartsWith("\\\\") || unc.Length < 5) return;
                    SavedShare s = new SavedShare();
                    s.Unc = unc; s.User = (k.GetValue("LastUser") as string) ?? "";
                    all[Key(s)] = s;
                }
            }
            catch (Exception) { }
        }

        // Records a share that just connected. password = null keeps nothing (and forgets one saved before).
        public static void Remember(string unc, string user, string password)
        {
            SavedShare s = new SavedShare();
            s.Unc = (unc ?? "").Trim(); s.User = (user ?? "").Trim(); s.LastUsed = DateTime.Now;
            s.Password = (password != null && CanRememberPasswords) ? password : "";
            if (!s.Unc.StartsWith("\\\\")) return;
            List<SavedShare> list = Load();
            list.RemoveAll(delegate(SavedShare x) { return Key(x) == Key(s); });
            list.Insert(0, s);
            Save(list);
        }

        public static void Forget(SavedShare s)
        {
            List<SavedShare> list = Load();
            list.RemoveAll(delegate(SavedShare x) { return Key(x) == Key(s); });
            Save(list);
            // The boot USB copy is merged back in by Load(), so rewrite it too - also when it is now empty.
        }

        private static void Save(List<SavedShare> list)
        {
            if (list.Count > MaxShares) list.RemoveRange(MaxShares, list.Count - MaxShares);
            StringBuilder local = new StringBuilder("# DriveCloner saved network shares. Passwords are encrypted for this Windows account only.\r\n");
            StringBuilder usb = new StringBuilder("# DriveCloner saved network shares (no passwords are ever stored here).\r\n");
            foreach (SavedShare s in list)
            {
                string head = s.Unc.Replace("\t", " ") + "\t" + s.User.Replace("\t", " ") + "\t" +
                              s.LastUsed.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture);
                local.Append(head).Append('\t').Append(s.Password.Length > 0 ? Protect(s.Password) : "").Append("\r\n");
                usb.Append(head).Append("\r\n");
            }
            try { File.WriteAllText(LocalFile, local.ToString(), Encoding.UTF8); } catch (Exception) { }
            string root = BootUsbRoot();
            if (root != null) try { File.WriteAllText(Path.Combine(root, UsbName), usb.ToString(), Encoding.UTF8); } catch (Exception) { }
        }

        // ---- DPAPI (CryptProtectData), current-user scope. P/Invoke so no extra assembly reference is needed. ----
        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob { public int cbData; public IntPtr pbData; }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref DataBlob dataIn, string description, ref DataBlob entropy,
            IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob entropy,
            IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr mem);

        private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

        private static DataBlob Blob(byte[] b)
        {
            DataBlob d = new DataBlob();
            d.cbData = b.Length;
            d.pbData = Marshal.AllocHGlobal(Math.Max(1, b.Length));
            Marshal.Copy(b, 0, d.pbData, b.Length);
            return d;
        }

        private static byte[] Crypt(byte[] input, bool protect)
        {
            DataBlob inB = Blob(input), ent = Blob(Entropy), outB = new DataBlob();
            try
            {
                bool ok = protect
                    ? CryptProtectData(ref inB, "DriveCloner share", ref ent, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref outB)
                    : CryptUnprotectData(ref inB, IntPtr.Zero, ref ent, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref outB);
                if (!ok || outB.pbData == IntPtr.Zero) return null;
                byte[] r = new byte[outB.cbData];
                Marshal.Copy(outB.pbData, r, 0, outB.cbData);
                return r;
            }
            finally
            {
                Marshal.FreeHGlobal(inB.pbData); Marshal.FreeHGlobal(ent.pbData);
                if (outB.pbData != IntPtr.Zero) LocalFree(outB.pbData);
            }
        }

        private static string Protect(string password)
        {
            try { byte[] r = Crypt(Encoding.UTF8.GetBytes(password), true); return r == null ? "" : Convert.ToBase64String(r); }
            catch (Exception) { return ""; }
        }

        // "" when it can't be decrypted (another PC or account, or WinPE) - the user just types it again.
        private static string Unprotect(string b64)
        {
            try { byte[] r = Crypt(Convert.FromBase64String(b64), false); return r == null ? "" : Encoding.UTF8.GetString(r); }
            catch (Exception) { return ""; }
        }
    }

    internal sealed class NetworkShareForm : Form
    {
        private readonly ComboBox cbUnc = new FluentCombo();     // type a share, or pick a saved one
        private readonly CheckBox chkRemember = new FluentCheck();
        private readonly CheckBox chkCompat = new FluentCheck();   // relax SMB security for old NAS (off by default)
        private readonly Button btnForget = new FluentButton();
        private string defaultHint;   // the normal grey status line, restored when the compat box is unticked
        private readonly TextBox txtUser = new TextBox();
        private readonly TextBox txtPass = new TextBox();
        private readonly TextBox txtFile = new TextBox();
        private readonly Label status = new Label();
        private string mappedLetter;   // drive letter currently mapped by this dialog, or null
        private readonly bool forRestore;

        public string ResultPath;      // backup: "Z:\\pc-backup.wim"
        public string MappedRoot;      // "Z:\\" - where the share is mounted (used by restore to browse it)

        public NetworkShareForm(string suggestedFile, bool forRestore)
        {
            this.forRestore = forRestore;
            Text = forRestore ? "DriveCloner - Restore from network (SMB)" : "DriveCloner - Network destination (SMB)";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(480, 310);

            Label l1 = new Label(); l1.Text = "Network folder  (\\\\server-or-IP\\share) - type one, or pick a saved one:"; l1.SetBounds(14, 12, 452, 18);
            cbUnc.DropDownStyle = ComboBoxStyle.DropDown; cbUnc.SetBounds(14, 32, 366, 23); cbUnc.Text = "\\\\";
            cbUnc.SelectedIndexChanged += delegate { PickSaved(cbUnc.SelectedItem as SavedShare); };
            btnForget.Text = "Forget"; btnForget.SetBounds(386, 31, 80, 25); btnForget.Enabled = false;
            btnForget.Click += delegate { ForgetSelected(); };

            Label l2 = new Label(); l2.Text = "User:"; l2.SetBounds(14, 66, 44, 18);
            txtUser.SetBounds(60, 63, 180, 23);
            Label l3 = new Label(); l3.Text = "Password:"; l3.SetBounds(256, 66, 64, 18);
            txtPass.SetBounds(322, 63, 144, 23); txtPass.UseSystemPasswordChar = true;
            ToolTip tip = new ToolTip();
            tip.SetToolTip(txtUser, "For a domain account, use DOMAIN\\user or user@domain. Leave blank for a share that needs no sign-in.");

            chkRemember.SetBounds(60, 91, 406, 20);
            if (SavedShares.CanRememberPasswords)
                chkRemember.Text = "Remember the password on this PC (encrypted for your Windows account)";
            else
            {
                chkRemember.Text = "Remember password - not possible in the rescue USB (share and user are remembered)";
                chkRemember.Enabled = false;
            }

            chkCompat.Text = "Allow older / insecure servers (guest access, relax SMB signing) - old NAS only";
            chkCompat.SetBounds(60, 115, 406, 20);
            chkCompat.CheckedChanged += delegate
            {
                if (chkCompat.Checked)
                {
                    status.ForeColor = Theme.Warn;
                    status.Text = "Insecure mode: allows unauthenticated guest access and turns off SMB signing for this session. " +
                                  "Use only for a trusted local NAS you control.";
                }
                else { status.ForeColor = Theme.Sub; status.Text = defaultHint; }
            };

            Label l4 = new Label(); l4.Text = "File name:"; l4.SetBounds(14, 158, 64, 18);
            txtFile.SetBounds(80, 155, 386, 23); txtFile.Text = string.IsNullOrEmpty(suggestedFile) ? "pc-backup.wim" : suggestedFile;
            l4.Visible = !forRestore; txtFile.Visible = !forRestore;   // restore browses for the file instead

            Button btnTest = new FluentButton(); btnTest.Text = "Test connection"; btnTest.SetBounds(14, 192, 140, 28);
            btnTest.Click += delegate { Test(); };

            defaultHint = forRestore
                ? "Enter the share and credentials, then Test. Next you'll pick the backup file on it. Tip: use the IP address."
                : "Enter the share and credentials, then Test. Tip: use the IP address; use WIM for the backup.";
            status.SetBounds(14, 228, 452, 40); status.ForeColor = Theme.Sub;
            status.Text = defaultHint;

            Button ok = new FluentButton(); ok.Text = forRestore ? "Connect && pick file" : "Use this share"; ok.SetBounds(238, 274, 140, 30); ok.DialogResult = DialogResult.OK;
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.SetBounds(386, 274, 80, 30); cancel.DialogResult = DialogResult.Cancel;
            ok.Click += delegate { if (!Commit()) { DialogResult = DialogResult.None; } };
            cancel.Click += delegate { Unmap(); };

            Controls.AddRange(new Control[] { l1, cbUnc, btnForget, l2, txtUser, l3, txtPass, chkRemember, chkCompat, l4, txtFile, btnTest, status, ok, cancel });
            AcceptButton = btnTest; CancelButton = cancel;
            FormClosed += delegate { if (DialogResult != DialogResult.OK) Unmap(); };

            // Offer the saved shares, most recent first, and pre-fill the latest one.
            LoadSaved();
            if (cbUnc.Items.Count > 0) cbUnc.SelectedIndex = 0;
            Theme.Apply(this);
        }

        private void LoadSaved()
        {
            cbUnc.Items.Clear();
            foreach (SavedShare s in SavedShares.Load()) cbUnc.Items.Add(s);
        }

        private void PickSaved(SavedShare s)
        {
            btnForget.Enabled = s != null;
            if (s == null) return;
            Unmap();   // a different share than the one tested
            txtUser.Text = s.User;
            txtPass.Text = s.Password;
            chkRemember.Checked = s.Password.Length > 0;
            status.ForeColor = Theme.Sub;
            status.Text = "Saved share: " + s.Describe() + "." + (s.Password.Length == 0 ? " Enter the password if it needs one." : "");
        }

        private void ForgetSelected()
        {
            SavedShare s = cbUnc.SelectedItem as SavedShare;
            if (s == null) return;
            SavedShares.Forget(s);
            LoadSaved();
            cbUnc.Text = "\\\\"; txtUser.Text = ""; txtPass.Text = ""; chkRemember.Checked = false; btnForget.Enabled = false;
            status.ForeColor = Theme.Sub;
            status.Text = "Forgot " + s.Unc + ".";
        }

        private void SaveShare()
        {
            SavedShares.Remember(cbUnc.Text, txtUser.Text, chkRemember.Checked ? txtPass.Text : null);
        }

        private static string NetExe { get { return Path.Combine(Environment.SystemDirectory, "net.exe"); } }

        private static char FreeLetter()
        {
            for (char c = 'Z'; c >= 'D'; c--)
                if (!Directory.Exists(c + ":\\")) return c;
            return '\0';
        }

        private void Unmap()
        {
            if (mappedLetter == null) return;
            StringBuilder o = new StringBuilder();
            Proc.Run(NetExe, "use " + mappedLetter + ": /delete /y", null, null, o);
            mappedLetter = null;
        }

        // Maps the share to a free drive letter. Returns the letter, or throws with the net.exe message.
        private string Map()
        {
            Unmap();
            ApplyCompat();
            string unc = cbUnc.Text.Trim();
            if (!unc.StartsWith("\\\\") || unc.Length < 5) throw new IOException("Enter the share as \\\\server\\share (two backslashes).");
            char L = FreeLetter();
            if (L == '\0') throw new IOException("No free drive letter is available to map the share.");
            string args = "use " + L + ": \"" + unc + "\"";
            if (txtPass.TextLength > 0) args += " \"" + txtPass.Text + "\"";
            if (txtUser.TextLength > 0) args += " /user:\"" + txtUser.Text.Trim() + "\"";
            args += " /persistent:no";
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(NetExe, args, null, null, o);
            if (rc != 0)
            {
                string outText; lock (o) outText = o.ToString();
                string tail = Proc.Tail(o, 6).Trim();
                string extra = chkCompat.Checked ? "" :
                    "\r\n\r\nFor an old NAS that uses guest access (or blocks with a security-policy / guest message), " +
                    "tick \"Allow older / insecure servers\" and try again.";
                throw new IOException((tail.Length > 0 ? tail : "net use failed (code " + rc + ").") + NetUseHint(outText) + extra);
            }
            mappedLetter = L.ToString();
            return mappedLetter;
        }

        // When "allow older / insecure servers" is ticked, relax the SMB client so an old NAS that uses unauthenticated
        // guest access or no SMB signing can be reached. Best effort: the cmdlet may be absent in WinPE, and failures are
        // ignored. These are machine-wide SMB client settings - in the rescue USB they live only in RAM; on a normal
        // Windows they persist for this session (and are only applied when the user explicitly ticks the box).
        private void ApplyCompat()
        {
            if (!chkCompat.Checked) return;
            try
            {
                Ps.Run("try { Set-SmbClientConfiguration -EnableInsecureGuestLogons $true -RequireSecuritySigning $false " +
                       "-Force -ErrorAction Stop } catch {}", null, 30000, new StringBuilder());
            }
            catch (Exception) { }
        }

        // Turns a raw "System error NN" from net.exe into actionable advice (above all error 67 in WinPE).
        private static string NetUseHint(string netOutput)
        {
            string t = netOutput ?? "";
            if (t.IndexOf("error 67", StringComparison.OrdinalIgnoreCase) >= 0 ||
                t.IndexOf("network name cannot be found", StringComparison.OrdinalIgnoreCase) >= 0)
                return "\r\n\r\nError 67 = the server or share name could not be found. Try:\r\n" +
                       "  - use the server's IP ADDRESS, e.g. \\\\192.168.1.10\\share  (name lookup often fails in the rescue environment)\r\n" +
                       "  - check the SHARE name is exactly right (the shared name, not a local folder path)\r\n" +
                       "  - make sure this PC is on the network (has an IP) - plug in Ethernet, or use \"Load this PC's drivers\" / \"Connect to WiFi\" first.";
            if (t.IndexOf("error 53", StringComparison.OrdinalIgnoreCase) >= 0)
                return "\r\n\r\nError 53 = the network path was not found. The server is unreachable - check it is on and on the same network, " +
                       "allow File and Printer Sharing through its firewall, and try its IP address.";
            if (t.IndexOf("error 1219", StringComparison.OrdinalIgnoreCase) >= 0)
                return "\r\n\r\nError 1219 = you already have a connection to that server with different credentials. " +
                       "Disconnect it first (net use * /delete) or reuse the same account.";
            if (t.IndexOf("error 1326", StringComparison.OrdinalIgnoreCase) >= 0 ||
                t.IndexOf("error 86", StringComparison.OrdinalIgnoreCase) >= 0 ||
                t.IndexOf("error 5 ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                t.IndexOf("access is denied", StringComparison.OrdinalIgnoreCase) >= 0)
                return "\r\n\r\nThat looks like a sign-in problem - check the username (try SERVER\\user or user@domain) and the password.";
            return "";
        }

        private void Test()
        {
            try
            {
                string L = Map();
                long free = -1;
                try { free = new DriveInfo(L + ":\\").AvailableFreeSpace; } catch (Exception) { }
                status.ForeColor = Theme.Ok;
                status.Text = "Connected OK (mapped " + L + ":)." + (free >= 0 ? " Free space there: " + Util.Size(free) + "." : "");
            }
            catch (Exception ex)
            {
                status.ForeColor = Theme.Bad;
                status.Text = "Could not connect: " + ex.Message.Split('\r', '\n')[0];
            }
        }

        private bool Commit()
        {
            try
            {
                if (mappedLetter == null) Map();   // map now if they didn't Test first
                MappedRoot = mappedLetter + ":\\";
                if (!forRestore)
                {
                    string file = txtFile.Text.Trim();
                    if (string.IsNullOrEmpty(file)) { status.ForeColor = Theme.Bad; status.Text = "Enter a file name."; return false; }
                    ResultPath = mappedLetter + ":\\" + file;
                }
                SaveShare();
                return true;
            }
            catch (Exception ex)
            {
                status.ForeColor = Theme.Bad;
                status.Text = "Could not connect: " + ex.Message.Split('\r', '\n')[0];
                return false;
            }
        }
    }

    // Scans and joins WiFi networks via netsh (works in full Windows, and in WinPE if the WLAN stack was grafted in).
    internal static class WifiManager
    {
        private static string Netsh { get { return Path.Combine(Environment.SystemDirectory, "netsh.exe"); } }
        // Starts the WLAN AutoConfig service (and the pieces it needs). Returns null when it is running, otherwise the
        // real reason. NOTE: WinPE has NO sc.exe - the old "sc start" approach never started anything there. The service
        // control API is used directly (net start as a fallback), and each part is started on its own so a failure
        // names the exact component (e.g. the nwifi.sys driver refusing to load).
        private static string EnsureService()
        {
            // If the WLAN stack was never grafted into this rescue ISO, no amount of service-starting can help. Say that
            // plainly (with how to fix it) instead of letting WlanSvc fail with a confusing "service is not running".
            if (WinPeBuilder.IsWinPe() &&
                !File.Exists(Path.Combine(Environment.SystemDirectory, "wlansvc.dll")))
                return "This rescue USB was built without WiFi support (no WLAN stack in the image). Rebuild the ISO with " +
                       "\"Build rescue ISO\" and answer Yes to \"Add WiFi support\". For now, use a cable or USB tether.";

            StringBuilder notes = new StringBuilder();
            // Start the event log first, so a WiFi-service failure is actually recorded (and can go into the report).
            try { bool el; StartServiceNow("EventLog", 15000, out el); } catch (Exception) { }
            string nc = EnsureNativeWifiInstalled();
            if (nc != null) notes.Append("\r\n  netcfg: ").Append(nc);
            // NlaSvc (Network Location Awareness) + netprofm (Network List) must be RUNNING: WlanSvc and dot3svc register
            // with NLA's RPC endpoint "nlaplg" while starting. WinPE has both services but never starts them, so the call
            // failed with RPC_S_SERVER_UNAVAILABLE (1722) and both services quit with error 87 (found with an RPC trace).
            string wcmErr = null;
            foreach (string dep in new string[] { "Ndisuio", "NativeWifiP", "vwififlt", "NlaSvc", "netprofm", "Wcmsvc", "EapHost" })
            {
                bool started;
                string e = StartServiceNow(dep, 15000, out started);
                if (e != null) { notes.Append("\r\n  ").Append(dep).Append(": ").Append(e); if (dep == "Wcmsvc") wcmErr = e; }
            }
            // WlanSvc depends on Wcmsvc (Windows Connection Manager). In WinPE Wcmsvc often quits with the SAME error 87
            // as WlanSvc (the '-p' flag / service SID / required privileges), and then WlanSvc can never start because its
            // dependency is down. Apply the same repair ladder to Wcmsvc first - without this, "Connect to WiFi" fails
            // with a confusing "service is not running" even though it was tried.
            if (wcmErr != null && WinPeBuilder.IsWinPe())
            {
                StringBuilder wcmRepairs = new StringBuilder();
                string r = TryServiceRepairs("Wcmsvc", wcmRepairs);
                notes.Append("\r\n  Wcmsvc repair: ").Append(r == null ? "STARTED after a repair" : "still failed").Append(wcmRepairs);
                if (r == null) wcmErr = null;
            }
            bool wStarted;
            TraceStart();   // records the WiFi service's own messages during startup (WinPE only)
            StringBuilder repairs = new StringBuilder();
            string w;
            try
            {
                w = StartServiceNow("WlanSvc", 45000, out wStarted);
                if (w != null)
                {
                    // One retry: right after the filter is installed the first start can race the adapter binding.
                    System.Threading.Thread.Sleep(3000);
                    w = StartServiceNow("WlanSvc", 45000, out wStarted);
                }
                if (w != null && WinPeBuilder.IsWinPe())
                {
                    string r = TryWlanSvcRepairs(repairs);
                    if (r == null) { w = null; wStarted = true; }
                    else
                    {
                        // Comparison: dot3svc makes the SAME logon-notification (sysntfy) registration at start-up and is
                        // an official WinPE component. If it starts, sysntfy works here and the WlanSvc failure is its own.
                        bool d3;
                        string d = StartServiceNow("dot3svc", 30000, out d3);
                        repairs.Append("\r\n  comparison: dot3svc (same sysntfy registration) -> ")
                               .Append(d == null ? "STARTED" : d + " | " + ServiceDiag("dot3svc"));
                    }
                }
            }
            finally { TraceStop(); }
            if (w == null)
            {
                if (wStarted) System.Threading.Thread.Sleep(2500);   // just started - give it a moment to find the adapter
                if (repairs.Length > 0) WriteWifiReport("STARTED after a repair:" + repairs);   // record which repair worked
                return null;
            }
            string where = WriteWifiReport(w + (repairs.Length > 0 ? "\r\nRepair attempts:" + repairs : ""));
            return "WiFi service (WlanSvc) did not start: " + w + "\r\nDetails: " + ServiceDiag("WlanSvc") +
                   (notes.Length > 0 ? "\r\nParts that failed:" + notes : "") +
                   (where != null ? "\r\nFull report saved: " + where : "") + "\r\nUse a cable or USB tether.";
        }

        // ---------- live repairs for WlanSvc (WinPE only; every change lives only in the RAM-based WinPE) ----------
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr OpenSCManager(string machine, string db, uint access);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr OpenService(IntPtr scm, string name, uint access);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern bool ChangeServiceConfig(IntPtr svc, uint type, uint start, uint error, string binary, string group,
                                                       IntPtr tag, string deps, string user, string password, string display);
        [System.Runtime.InteropServices.DllImport("advapi32.dll")]
        private static extern bool CloseServiceHandle(IntPtr h);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern bool ChangeServiceConfig2(IntPtr svc, uint level, IntPtr info);

        // level 6 = SERVICE_CONFIG_REQUIRED_PRIVILEGES_INFO (multi-sz), level 5 = SERVICE_CONFIG_SERVICE_SID_INFO (dword).
        private static string SetServiceConfig2(string name, uint level, IntPtr info)
        {
            IntPtr scm = OpenSCManager(null, null, 0x0001);
            if (scm == IntPtr.Zero) return "OpenSCManager failed (" + System.Runtime.InteropServices.Marshal.GetLastWin32Error() + ")";
            try
            {
                IntPtr s = OpenService(scm, name, 0x0002);
                if (s == IntPtr.Zero) return "OpenService failed (" + System.Runtime.InteropServices.Marshal.GetLastWin32Error() + ")";
                try
                {
                    if (!ChangeServiceConfig2(s, level, info))
                        return "ChangeServiceConfig2 failed (" + System.Runtime.InteropServices.Marshal.GetLastWin32Error() + ")";
                    return null;
                }
                finally { CloseServiceHandle(s); }
            }
            finally { CloseServiceHandle(scm); }
        }

        private static string SetRequiredPrivileges(string name, string multiSz)
        {
            IntPtr str = System.Runtime.InteropServices.Marshal.StringToHGlobalUni(multiSz);
            IntPtr info = System.Runtime.InteropServices.Marshal.AllocHGlobal(IntPtr.Size);
            try { System.Runtime.InteropServices.Marshal.WriteIntPtr(info, str); return SetServiceConfig2(name, 6, info); }
            finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(info); System.Runtime.InteropServices.Marshal.FreeHGlobal(str); }
        }

        private static string SetServiceSidType(string name, int sidType)
        {
            IntPtr info = System.Runtime.InteropServices.Marshal.AllocHGlobal(4);
            try { System.Runtime.InteropServices.Marshal.WriteInt32(info, sidType); return SetServiceConfig2(name, 5, info); }
            finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(info); }
        }

        // Changes a service's type/command line through the service manager (a registry edit would only apply after a
        // reboot, because the service manager caches the configuration). type 0xFFFFFFFF = leave unchanged.
        private static string SetServiceCommand(string name, string binary, uint type)
        {
            IntPtr scm = OpenSCManager(null, null, 0x0001);
            if (scm == IntPtr.Zero) return "OpenSCManager failed (" + System.Runtime.InteropServices.Marshal.GetLastWin32Error() + ")";
            try
            {
                IntPtr s = OpenService(scm, name, 0x0002);   // SERVICE_CHANGE_CONFIG
                if (s == IntPtr.Zero) return "OpenService failed (" + System.Runtime.InteropServices.Marshal.GetLastWin32Error() + ")";
                try
                {
                    if (!ChangeServiceConfig(s, type, 0xFFFFFFFF, 0xFFFFFFFF, binary, null, IntPtr.Zero, null, null, null, null))
                        return "ChangeServiceConfig failed (" + System.Runtime.InteropServices.Marshal.GetLastWin32Error() + ")";
                    return null;
                }
                finally { CloseServiceHandle(s); }
            }
            finally { CloseServiceHandle(scm); }
        }

        // Tries the likely causes of WlanSvc quitting with error 87, one after another (each builds on the previous),
        // stopping at the first that lets it start. Every attempt and its result goes into `log`.
        private static string TryWlanSvcRepairs(StringBuilder log)
        {
            return TryServiceRepairs("WlanSvc", log);
        }

        // Reads a service's launch command (ImagePath) WITHOUT expanding %SystemRoot% etc., so the repaired value can be
        // written back unchanged except for the flag that was removed. null when the service/value is absent.
        private static string ServiceImagePath(string name)
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                       @"SYSTEM\CurrentControlSet\Services\" + name))
                    if (k != null) return k.GetValue("ImagePath", null,
                        Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            }
            catch (Exception) { }
            return null;
        }

        // Removes a whitespace-delimited svchost flag ("-p", or "-s Name" with its value) from a command line, case-
        // insensitively. Returns the command unchanged when the flag is absent.
        private static string RemoveSvchostFlag(string cmd, string flag, bool hasValue)
        {
            if (string.IsNullOrEmpty(cmd)) return cmd;
            string pattern = @"\s+" + System.Text.RegularExpressions.Regex.Escape(flag) + (hasValue ? @"\s+\S+" : @"(?=\s|$)");
            return System.Text.RegularExpressions.Regex.Replace(cmd, pattern, "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase).TrimEnd();
        }

        // Tries the likely causes of a WLAN svchost service (WlanSvc or its Wcmsvc dependency) quitting with error 87 in
        // WinPE, one after another, stopping at the first that lets it start. The '-p'/'-s' repairs transform the service's
        // OWN command line, so they are correct whether it runs as LocalSystem (WlanSvc) or LocalService (Wcmsvc). The
        // hosted-network repair is WlanSvc-specific and skipped for other services. Every attempt and result goes into `log`.
        private static string TryServiceRepairs(string svc, StringBuilder log)
        {
            string orig = ServiceImagePath(svc);
            string noP = RemoveSvchostFlag(orig, "-p", false);
            string noPS = RemoveSvchostFlag(noP, "-s", true);
            bool isWlan = string.Equals(svc, "WlanSvc", StringComparison.OrdinalIgnoreCase);
            string[] what =
            {
                "remove hosted-network settings copied from the source PC (encrypted for that PC only)",
                "start without the '-p' process-policy flag",
                "run in the shared svchost group (no '-p', no '-s')",
                "minimal required privileges (drop SeAudit/SeDebug/SeLoadDriver)",
                "no per-service security identity (ServiceSidType 0)"
            };
            for (int i = 0; i < what.Length; i++)
            {
                if (i == 0 && !isWlan) continue;   // hosted-network settings only exist for WlanSvc
                string change = null;
                try
                {
                    if (i == 0)
                    {
                        using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                               @"SYSTEM\CurrentControlSet\Services\WlanSvc\Parameters", true))
                            if (k != null) k.DeleteSubKeyTree("HostedNetworkSettings", false);
                    }
                    else if (i == 1) change = orig == null ? "no ImagePath to edit" : SetServiceCommand(svc, noP, 0xFFFFFFFF);
                    else if (i == 2) change = orig == null ? "no ImagePath to edit" : SetServiceCommand(svc, noPS, 0x20);
                    else if (i == 3) change = SetRequiredPrivileges(svc, "SeChangeNotifyPrivilege\0SeImpersonatePrivilege\0SeTcbPrivilege\0\0");
                    else change = SetServiceSidType(svc, 0);
                }
                catch (Exception ex) { change = ex.Message.Split('\r')[0]; }
                if (change != null) { log.Append("\r\n  repair ").Append(i + 1).Append(" (").Append(what[i]).Append("): could not apply - ").Append(change); continue; }
                bool st;
                string e = StartServiceNow(svc, 30000, out st);
                log.Append("\r\n  repair ").Append(i + 1).Append(" (").Append(what[i]).Append("): ")
                   .Append(e == null ? "STARTED" : e + " | " + ServiceDiag(svc));
                if (e == null) return null;
            }
            return "all repairs failed";
        }

        // ETW trace of the WiFi service (WLAN-AutoConfig), svchost, the service manager and the Native WiFi driver,
        // by provider GUID (their manifests need not be registered in WinPE). Decoded later on a normal PC.
        // WinPE has no logman.exe, so the trace session is driven directly through the ETW API (what logman uses).
        [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern uint StartTrace(out ulong handle, string name, IntPtr props);
        [System.Runtime.InteropServices.DllImport("advapi32.dll")]
        private static extern uint EnableTraceEx2(ulong handle, ref Guid provider, uint code, byte level, ulong any, ulong all, uint timeout, IntPtr p);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern uint ControlTrace(ulong handle, string name, IntPtr props, uint code);

        private const string TraceName = "DriveClonerWlan";
        private static string etlPath;
        private static ulong traceHandle;
        private static string traceNote = "";

        // EVENT_TRACE_PROPERTIES (x64: 120 bytes) + room for the logger name and the .etl path.
        // Where the trace is written: straight onto the boot USB when it can be found (the WinPE RAM drive has only
        // ~512 MB of scratch space and kernel registry tracing is large), else TEMP. Capped and circular either way.
        private static string TraceFolder()
        {
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady || di.DriveType == DriveType.CDRom || di.DriveType == DriveType.Network) continue;
                    if (string.Equals(di.Name, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase)) continue;
                    if (File.Exists(Path.Combine(di.Name, "DriveClonerPE.iso")) ||
                        string.Equals(di.VolumeLabel, "Ventoy", StringComparison.OrdinalIgnoreCase))
                        return di.Name;
                }
                catch (Exception) { }
            }
            return Path.GetTempPath();
        }

        private static IntPtr NewTraceProps(string etl)
        {
            const int baseSize = 120, nameBytes = 1024, fileBytes = 2048;
            int total = baseSize + nameBytes + fileBytes;
            IntPtr p = System.Runtime.InteropServices.Marshal.AllocHGlobal(total);
            System.Runtime.InteropServices.Marshal.Copy(new byte[total], 0, p, total);
            System.Runtime.InteropServices.Marshal.WriteInt32(p, 0, total);             // Wnode.BufferSize
            System.Runtime.InteropServices.Marshal.WriteInt32(p, 40, 1);                // Wnode.ClientContext = QPC clock
            System.Runtime.InteropServices.Marshal.WriteInt32(p, 44, 0x00020000);       // WNODE_FLAG_TRACED_GUID
            System.Runtime.InteropServices.Marshal.WriteInt32(p, 48, 256);              // BufferSize (KB)
            System.Runtime.InteropServices.Marshal.WriteInt32(p, 52, 32);               // MinimumBuffers
            System.Runtime.InteropServices.Marshal.WriteInt32(p, 56, 512);              // MaximumBuffers (kernel registry tracing is busy)
            System.Runtime.InteropServices.Marshal.WriteInt32(p, 60, 300);              // MaximumFileSize (MB)
            System.Runtime.InteropServices.Marshal.WriteInt32(p, 64, 0x00000002);       // EVENT_TRACE_FILE_MODE_CIRCULAR (keeps the newest)
            System.Runtime.InteropServices.Marshal.WriteInt32(p, 68, 1);                // FlushTimer (s)
            System.Runtime.InteropServices.Marshal.WriteInt32(p, 112, baseSize + nameBytes);  // LogFileNameOffset
            System.Runtime.InteropServices.Marshal.WriteInt32(p, 116, baseSize);              // LoggerNameOffset
            if (etl != null)
            {
                char[] c = (etl + "\0").ToCharArray();
                System.Runtime.InteropServices.Marshal.Copy(c, 0, IntPtr.Add(p, baseSize + nameBytes), c.Length);
            }
            return p;
        }

        private static void TraceStart()
        {
            etlPath = null; traceHandle = 0; traceNote = "";
            if (!WinPeBuilder.IsWinPe()) return;
            try
            {
                string etl = Path.Combine(TraceFolder(), "DriveCloner-wifi-trace.etl");
                IntPtr stop = NewTraceProps(null);
                try { ControlTrace(0, TraceName, stop, 1); } finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(stop); }
                try { File.Delete(etl); } catch (Exception) { }
                IntPtr props = NewTraceProps(etl);
                uint rc;
                ulong h;
                try { rc = StartTrace(out h, TraceName, props); } finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(props); }
                if (rc != 0) { traceNote = "StartTrace failed (" + rc + ")"; return; }
                traceHandle = h;
                etlPath = etl;
                foreach (string g in new string[] {
                    "9580D7DD-0379-4658-9870-D5BE7D52D6DE",   // Microsoft-Windows-WLAN-AutoConfig
                    "06184C97-5201-480E-92AF-3A3626C5B140",   // Microsoft-Windows-Services-Svchost
                    "555908D1-A6D7-4695-8E1E-26931D2012F4",   // Service Control Manager
                    "0BD3506A-9030-4F76-9B88-3E8FE1F7CFB6",   // Microsoft-Windows-NWiFi
                    "67D07935-283A-4791-8F8D-FA9117F3E6F2",   // Microsoft-Windows-Wcmsvc
                    "6AD52B32-D609-4BE9-AE07-CE8DAE937E39",   // Microsoft-Windows-RPC (which endpoint sysntfy calls, and why it fails)
                    "B92CF7FD-DC10-4C6B-A72D-1613BF25E597" }) // Microsoft-Windows-Wired-AutoConfig (dot3svc comparison)
                {
                    Guid guid = new Guid(g);
                    uint er = EnableTraceEx2(h, ref guid, 1, 5, ulong.MaxValue, 0, 0, IntPtr.Zero);
                    if (er != 0) traceNote += " enable " + g.Substring(0, 8) + " failed (" + er + ");";
                }
                // Process-Monitor-style: every registry operation with its result, plus process/image loads and file
                // opens - so the failed lookup that makes WlanSvc quit with error 87 shows up just before event 4002.
                string[][] kernel = {
                    new string[] { "70EB4F03-C1DE-4F73-A051-33D13D5413BD", "FFFFFFFFFFFFFFFF" },   // Kernel-Registry (all ops)
                    new string[] { "22FB2CD6-0E7B-422B-A0C7-2FAD1FD0E716", "0000000000000050" },   // Kernel-Process (process + image)
                    new string[] { "EDD08927-9CC4-4E65-B970-C2560FB5C289", "0000000000000090" } }; // Kernel-File (names + creates)
                foreach (string[] k in kernel)
                {
                    Guid guid = new Guid(k[0]);
                    ulong kw = ulong.Parse(k[1], System.Globalization.NumberStyles.HexNumber);
                    uint er = EnableTraceEx2(h, ref guid, 1, 5, kw, 0, 0, IntPtr.Zero);
                    if (er != 0) traceNote += " enable " + k[0].Substring(0, 8) + " failed (" + er + ");";
                }
            }
            catch (Exception ex) { etlPath = null; traceNote = ex.Message.Split('\r')[0]; }
        }

        private static void TraceStop()
        {
            if (etlPath == null) return;
            IntPtr props = NewTraceProps(null);
            try { ControlTrace(traceHandle, TraceName, props, 1); }
            catch (Exception) { }
            finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(props); }
        }

        // Collects everything needed to diagnose a WiFi-service failure inside WinPE (event logs, service states, the
        // adapter, registry, data folder) and saves it as DriveCloner-wifi-report.txt on the boot USB (and in TEMP),
        // so it can be read later on a normal PC. Returns where it was saved.
        private static string WriteWifiReport(string failure)
        {
            StringBuilder r = new StringBuilder();
            Func<string, string, string> run = delegate(string exe, string args)
            {
                StringBuilder o = new StringBuilder();
                try { Proc.Run(Path.Combine(Environment.SystemDirectory, exe), args, null, null, o); }
                catch (Exception ex) { return "(" + exe + " could not run: " + ex.Message.Split('\r')[0] + ")"; }
                lock (o) return o.ToString();
            };
            try
            {
                r.Append("DriveCloner WiFi report  ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append("\r\n");
                r.Append("WinPE: ").Append(WinPeBuilder.IsWinPe()).Append("   ntdll: ");
                try { r.Append(FileVersionInfo.GetVersionInfo(Path.Combine(Environment.SystemDirectory, "ntdll.dll")).FileVersion); } catch (Exception) { }
                r.Append("\r\nFailure: ").Append(failure).Append("\r\n\r\n=== services ===\r\n");
                foreach (string s in new string[] { "EventLog", "WlanSvc", "Wcmsvc", "NativeWifiP", "Ndisuio", "EapHost", "vwififlt", "wdiwifi",
                                                    "RpcSs", "RpcEptMapper", "DcomLaunch", "BFE", "nsi", "Dhcp", "Dnscache", "netprofm", "NlaSvc",
                                                    "KeyIso", "WinHttpAutoProxySvc", "mpssvc", "BrokerInfrastructure", "SystemEventsBroker", "TimeBrokerSvc",
                                                    "dot3svc", "LSM", "SENS", "ProfSvc", "gpsvc", "SessionEnv", "UserManager" })
                    r.Append(s.PadRight(22)).Append(ServiceDiag(s)).Append("\r\n");

                r.Append("\r\n=== netsh wlan show drivers ===\r\n").Append(run("netsh.exe", "wlan show drivers"));
                r.Append("\r\n=== network adapters (WMI) ===\r\n");
                try
                {
                    using (ManagementObjectSearcher s = new ManagementObjectSearcher(
                        "SELECT Name, PNPDeviceID, ServiceName, ConfigManagerErrorCode, NetConnectionStatus FROM Win32_NetworkAdapter WHERE PhysicalAdapter = TRUE"))
                        foreach (ManagementObject mo in s.Get())
                            r.Append(mo["Name"]).Append(" | svc=").Append(mo["ServiceName"]).Append(" | cmErr=").Append(mo["ConfigManagerErrorCode"])
                             .Append(" | conn=").Append(mo["NetConnectionStatus"]).Append(" | ").Append(mo["PNPDeviceID"]).Append("\r\n");
                }
                catch (Exception ex) { r.Append("(WMI failed: ").Append(ex.Message.Split('\r')[0]).Append(")\r\n"); }

                // (WinPE keeps no event-log files, so the WiFi service's own messages come from the ETW trace instead.)
                r.Append("\r\n=== ETW trace ===\r\n").Append(etlPath != null ? "captured: DriveCloner-wifi-trace.etl (copied next to this report)\r\n"
                                                                               : "not captured: " + traceNote + "\r\n");
                if (etlPath != null && traceNote.Length > 0) r.Append("trace notes:").Append(traceNote).Append("\r\n");

                r.Append("\r\n=== registry: Services\\WlanSvc ===\r\n").Append(run("reg.exe", "query HKLM\\SYSTEM\\CurrentControlSet\\Services\\WlanSvc /s"));
                r.Append("\r\n=== registry: Services\\Wcmsvc ===\r\n").Append(run("reg.exe", "query HKLM\\SYSTEM\\CurrentControlSet\\Services\\Wcmsvc /s"));
                r.Append("\r\n=== registry: SOFTWARE\\Microsoft\\WlanSvc (top) ===\r\n").Append(run("reg.exe", "query HKLM\\SOFTWARE\\Microsoft\\WlanSvc"));
                r.Append("\r\n=== registry: svchost groups ===\r\n").Append(run("reg.exe", "query \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Svchost\" /v LocalSystemNetworkRestricted"));
                r.Append(run("reg.exe", "query \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Svchost\\LocalSystemNetworkRestricted\""));
                r.Append("\r\n=== data folder ===\r\n").Append(run("cmd.exe", "/c dir /s /b \"%ProgramData%\\Microsoft\\Wlansvc\""));
                r.Append("\r\n=== netcfg (installed network components) ===\r\n").Append(run("netcfg.exe", "-s n"));
            }
            catch (Exception ex) { r.Append("\r\n(report incomplete: ").Append(ex.Message).Append(")\r\n"); }

            string saved = null;
            string name = "DriveCloner-wifi-report.txt";
            try { string t = Path.Combine(Path.GetTempPath(), name); File.WriteAllText(t, r.ToString(), Encoding.UTF8); saved = t; } catch (Exception) { }
            // Also onto the boot USB: the drive that holds DriveClonerPE.iso (Ventoy data partition), else every removable drive.
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady || di.DriveType == DriveType.CDRom || di.DriveType == DriveType.Network) continue;
                    if (string.Equals(di.Name, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase)) continue;
                    bool bootUsb = File.Exists(Path.Combine(di.Name, "DriveClonerPE.iso")) ||
                                   string.Equals(di.VolumeLabel, "Ventoy", StringComparison.OrdinalIgnoreCase);
                    if (!bootUsb && di.DriveType != DriveType.Removable) continue;
                    string p = Path.Combine(di.Name, name);
                    File.WriteAllText(p, r.ToString(), Encoding.UTF8);
                    saved = p;
                    string etlHere = Path.Combine(di.Name, "DriveCloner-wifi-trace.etl");
                    if (etlPath != null && File.Exists(etlPath) && !string.Equals(etlPath, etlHere, StringComparison.OrdinalIgnoreCase))
                        try { File.Copy(etlPath, etlHere, true); } catch (Exception) { }
                }
                catch (Exception) { }
            }
            return saved;
        }

        // Why a service is not running, as Windows records it: state, exit code (+ meaning) and process id.
        // Exit 1067 = its process crashed; 1066 = the service reported its own error code (shown in hex).
        private static string ServiceDiag(string name)
        {
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(
                    "SELECT State, ExitCode, ServiceSpecificExitCode, ProcessId FROM Win32_Service WHERE Name='" + name + "'"))
                {
                    foreach (ManagementObject mo in s.Get())
                    {
                        int ec = Convert.ToInt32(mo["ExitCode"]);
                        int sc = Convert.ToInt32(mo["ServiceSpecificExitCode"]);
                        string meaning = ec == 0 ? "" : " - " + new System.ComponentModel.Win32Exception(ec).Message.Split('\r')[0];
                        return "state " + mo["State"] + ", exit code " + ec + meaning +
                               (ec == 1066 ? " (service error 0x" + sc.ToString("X8") + ")" : "") + ", pid " + mo["ProcessId"];
                    }
                }
                // kernel drivers (NativeWifiP, Ndisuio, ...) are listed separately from services
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(
                    "SELECT State, ExitCode FROM Win32_SystemDriver WHERE Name='" + name + "'"))
                {
                    foreach (ManagementObject mo in s.Get())
                    {
                        int ec = Convert.ToInt32(mo["ExitCode"]);
                        return "driver, state " + mo["State"] + ", exit code " + ec +
                               (ec == 0 ? "" : " - " + new System.ComponentModel.Win32Exception(ec).Message.Split('\r')[0]);
                    }
                }
                return "not registered";
            }
            catch (Exception ex) { return "no details available (" + ex.Message.Split('\r')[0] + ")"; }
        }

        // The Native WiFi filter (nwifi.sys) must be INSTALLED through Windows' network-configuration engine, which
        // records it under Control\NetworkSetup2 - a key so locked down that not even SYSTEM can read it on the source
        // PC, so the ISO graft can never copy it. Without that record NDIS refuses the filter and nwifi.sys fails with
        // "A device attached to the system is not functioning". netcfg installs it properly at runtime from the
        // netnwifi.inf the graft placed in the image. Done once per session, only in WinPE.
        private static bool netCfgTried;
        private static string EnsureNativeWifiInstalled()
        {
            if (netCfgTried || !WinPeBuilder.IsWinPe()) return null;
            netCfgTried = true;
            string netcfg = Path.Combine(Environment.SystemDirectory, "netcfg.exe");
            if (!File.Exists(netcfg)) return "netcfg.exe is not in this WinPE";
            // Both WiFi network filters need a proper install: the Native WiFi filter (nwifi.sys) AND the Virtual WiFi
            // filter (vwififlt.sys). Without the second one vwififlt fails with "A device attached to the system is not
            // functioning" and WlanSvc quits during start-up with error 87.
            StringBuilder errs = new StringBuilder();
            foreach (string comp in new string[] { "ms_nativewifip", "ms_vwifi" })
            {
                StringBuilder o = new StringBuilder();
                int rc = Proc.Run(netcfg, "-c s -i " + comp, null, null, o);
                string text; lock (o) text = o.ToString();
                if (text.IndexOf("already", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // Half-registered by the graft (class key copied, NetworkSetup2 record missing): remove, install cleanly.
                    Proc.Run(netcfg, "-u " + comp, null, null, new StringBuilder());
                    o = new StringBuilder();
                    rc = Proc.Run(netcfg, "-c s -i " + comp, null, null, o);
                }
                if (rc != 0) errs.Append(comp).Append(" (code ").Append(rc).Append("): ").Append(LastLine(o)).Append("; ");
            }
            return errs.Length == 0 ? null : "could not install: " + errs.ToString().TrimEnd(' ', ';');
        }

        // Starts one service and waits until it runs. null = running; otherwise the Windows error text.
        private static string StartServiceNow(string name, int waitMs, out bool started)
        {
            started = false;
            try { return StartServiceApi(name, waitMs, out started); }
            catch (Exception ex)
            {
                // Only reached if the service API itself is unavailable: net.exe is always present in WinPE.
                StringBuilder o = new StringBuilder();
                int rc;
                try { rc = Proc.Run(Path.Combine(Environment.SystemDirectory, "net.exe"), "start " + name, null, null, o); }
                catch (Exception ex2) { return ex2.Message.Split('\r')[0]; }
                string text; lock (o) text = o.ToString();
                if (rc == 0) { started = true; return null; }
                if (text.IndexOf("already been started", StringComparison.OrdinalIgnoreCase) >= 0) return null;
                string last = LastLine(o);
                return last.Length > 0 ? last : ex.Message.Split('\r')[0];
            }
        }

        private static string StartServiceApi(string name, int waitMs, out bool started)
        {
            started = false;
            using (System.ServiceProcess.ServiceController sc = new System.ServiceProcess.ServiceController(name))
            {
                try
                {
                    System.ServiceProcess.ServiceControllerStatus st = sc.Status;
                    if (st == System.ServiceProcess.ServiceControllerStatus.Running) return null;
                    if (st != System.ServiceProcess.ServiceControllerStatus.StartPending) { sc.Start(); started = true; }
                    sc.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Running, TimeSpan.FromMilliseconds(waitMs));
                    return null;
                }
                catch (InvalidOperationException ex)
                {
                    // The inner Win32Exception carries the real reason (not installed, dependency failed, driver failed...)
                    Exception inner = ex.InnerException ?? ex;
                    return inner.Message.Split('\r')[0];
                }
                catch (System.ServiceProcess.TimeoutException)
                {
                    return "did not reach 'running' within " + (waitMs / 1000) + " s";
                }
            }
        }

        private static string LastLine(StringBuilder output)
        {
            string text;
            lock (output) text = output.ToString();
            string last = "";
            foreach (string raw in text.Replace("\r", "").Split('\n'))
                if (raw.Trim().Length > 0) last = raw.Trim();
            return last;
        }

        public static List<string> Scan(out string error)
        {
            error = null;
            string svc = EnsureService();
            List<string> ssids = new List<string>();
            string text = "";
            int rc = 0;
            StringBuilder o = new StringBuilder();
            for (int attempt = 0; attempt < 2 && ssids.Count == 0; attempt++)
            {
                if (attempt > 0) System.Threading.Thread.Sleep(3000);   // a freshly started service has not scanned yet
                o = new StringBuilder();
                rc = Proc.Run(Netsh, "wlan show networks mode=bssid", null, null, o);
                lock (o) text = o.ToString();
                foreach (string raw in text.Replace("\r", "").Split('\n'))
                {
                    // "SSID 1 : name" - the SSID label is not localized. Hidden networks have an empty name and are skipped.
                    Match m = Regex.Match(raw.Trim(), @"^SSID\s+\d+\s*:\s*(.+)$");
                    if (m.Success)
                    {
                        string s = m.Groups[1].Value.Trim();
                        if (s.Length > 0 && !ssids.Contains(s)) ssids.Add(s);
                    }
                }
                if (svc != null) break;   // the service is not running - a retry cannot help
            }
            if (ssids.Count == 0)
            {
                error = FirstMeaningful(text);
                if (string.IsNullOrEmpty(error) && rc != 0) error = LastLine(o);
                if (svc != null) error = svc + (string.IsNullOrEmpty(error) ? "" : "\r\n" + error);
                if (string.IsNullOrEmpty(error))
                    error = "No wireless networks / no WiFi adapter available here. In WinPE this means WiFi support didn't initialize - use a cable or USB tether.";
            }
            return ssids;
        }

        private static string FirstMeaningful(string text)
        {
            foreach (string raw in (text ?? "").Replace("\r", "").Split('\n'))
            {
                string l = raw.Trim();
                if (l.Length == 0) continue;
                if (l.IndexOf("powered down", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    l.IndexOf("no wireless", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    l.IndexOf("not running", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    l.IndexOf("is not started", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    l.IndexOf("AutoConfig", StringComparison.OrdinalIgnoreCase) >= 0)
                    return l;
            }
            return null;
        }

        // Joins a network.
        // SUPPORTED: open networks (empty password) and WPA2-Personal (8-63 character passphrase, or the 64-hex-digit key).
        // NOT SUPPORTED here (use Windows' own WiFi screen, a cable or a USB tether): WPA3-only (SAE) networks, old WPA/TKIP
        // and WEP, enterprise (802.1X) networks, captive portals, and hidden (non-broadcast) SSIDs (no <nonBroadcast> is
        // written). A WPA2/WPA3 "transition mode" network works through its WPA2 side.
        // The SSID never goes onto the netsh command line: the profile carries it (as hex + name) and netsh is given only a
        // profile name that is known to be safe to quote.
        // On a normal PC (not WinPE) an existing saved profile of the same name is NOT overwritten - it is used as-is.
        public static bool Connect(string ssid, string password, out string error)
        {
            error = null;
            ssid = (ssid ?? "").Trim();
            password = password ?? "";
            byte[] ssidBytes = Encoding.UTF8.GetBytes(ssid);
            if (ssidBytes.Length == 0 || ssidBytes.Length > 32) { error = "A network name must be 1 to 32 bytes long."; return false; }
            bool hexKey = Regex.IsMatch(password, "^[0-9A-Fa-f]{64}$");
            if (password.Length > 0 && !hexKey && (password.Length < 8 || password.Length > 63))
            {
                error = "A WPA2 password is 8 to 63 characters (or the 64-digit hex key). Leave it empty only for an open network.";
                return false;
            }

            string svc = EnsureService();
            if (svc != null) { error = svc; return false; }

            string profile = ProfileName(ssid, ssidBytes);
            bool winPe = WinPeBuilder.IsWinPe();
            bool reuse = !winPe && ProfileExists(profile);
            string reuseNote = reuse
                ? " Windows already had a saved profile for this network, so it was used as-is and the password typed here was NOT applied. " +
                  "To change it, use Windows' own WiFi settings (Forget, then reconnect)."
                : "";

            // Reuse an existing saved profile as-is (normal Windows only).
            if (reuse)
            {
                string errR;
                if (AddConnectWait(profile, null, ssid, false, out errR)) return true;
                error = errR + reuseNote;
                return false;
            }

            // Open network: one open profile.
            if (string.IsNullOrEmpty(password))
            {
                string xmlO = BuildProfileXml(profile, ssid, ssidBytes, password, hexKey, winPe, "open");
                string errO;
                if (AddConnectWait(profile, xmlO, ssid, true, out errO)) return true;
                error = "Open network: " + errO;
                return false;
            }

            // Password network: try WPA2-PSK first (also covers WPA2/WPA3 "transition" networks), then WPA3-SAE
            // (for WPA3-only networks). This is how both modern WiFi security types are supported without having to
            // know in advance which one the access point uses.
            string[] auths = new string[] { "WPA2PSK", "WPA3SAE" };
            string lastErr = null;
            foreach (string auth in auths)
            {
                Proc.Run(Netsh, "wlan delete profile name=\"" + profile + "\"", null, null, new StringBuilder());  // clear a prior attempt
                string xml = BuildProfileXml(profile, ssid, ssidBytes, password, hexKey, winPe, auth);
                string err;
                if (AddConnectWait(profile, xml, ssid, true, out err)) return true;
                lastErr = auth + " -> " + err;
            }
            error = "Could not connect (tried WPA2 and WPA3). Last attempt: " + lastErr +
                    ". Likely a wrong password, weak signal, a hidden network, or an unsupported type (enterprise/802.1X or WEP, " +
                    "which this tool does not support - use a cable or USB tether for those)." + reuseNote;
            return false;
        }

        // Writes the profile (when xml != null), issues the connect, and waits ~30s for a wireless interface to really be
        // on `ssid`. The "State : connected" text is localized, so the test keys off the interface's SSID line (not
        // localized) plus the adapter's operational status.
        private static bool AddConnectWait(string profile, string xml, string ssid, bool addProfile, out string error)
        {
            error = null;
            string tmp = Path.Combine(Path.GetTempPath(), "dc_wifi_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".xml");
            try
            {
                if (addProfile && xml != null)
                {
                    File.WriteAllText(tmp, xml, Encoding.UTF8);
                    StringBuilder o1 = new StringBuilder();
                    int rc1 = Proc.Run(Netsh, "wlan add profile filename=\"" + tmp + "\" user=all", null, null, o1);
                    if (rc1 != 0) { error = "Windows did not accept the network settings (netsh code " + rc1 + "): " + LastLine(o1); return false; }
                }
                StringBuilder o2 = new StringBuilder();
                int rc2 = Proc.Run(Netsh, "wlan connect name=\"" + profile + "\"", null, null, o2);
                if (rc2 != 0) { error = "Could not start connecting (netsh code " + rc2 + "): " + LastLine(o2); return false; }
            }
            catch (Exception ex) { error = ex.Message.Split('\r')[0]; return false; }
            finally { try { File.Delete(tmp); } catch (Exception) { } }

            int stable = 0;
            for (int i = 0; i < 20; i++)
            {
                System.Threading.Thread.Sleep(1500);
                StringBuilder o = new StringBuilder();
                Proc.Run(Netsh, "wlan show interfaces", null, null, o);
                string text;
                lock (o) text = o.ToString();
                if (!InterfaceOnSsid(text, ssid)) { stable = 0; continue; }
                stable++;
                bool? up = WirelessUp();
                if (up == true) return true;
                if (Regex.IsMatch(text, @"(?m)^\s*State\s*:\s*connected\s*$", RegexOptions.IgnoreCase)) return true;
                if (up == null && stable >= 4) return true;   // adapter status unknown here: accept a steady association
            }
            error = "set up but did not connect within ~30s";
            return false;
        }

        // True when some WLAN interface reports this SSID ("SSID : name"; the BSSID line does not match).
        private static bool InterfaceOnSsid(string showInterfaces, string ssid)
        {
            bool ascii = true;
            foreach (char c in ssid) if (c > 126 || c < 32) ascii = false;
            foreach (string raw in (showInterfaces ?? "").Replace("\r", "").Split('\n'))
            {
                Match m = Regex.Match(raw.Trim(), @"^SSID\s*:\s*(.*)$");
                if (!m.Success) continue;
                string v = m.Groups[1].Value.Trim();
                if (string.Equals(v, ssid, StringComparison.Ordinal)) return true;
                if (!ascii && v.Length > 0) return true;   // the console code page may garble a non-ASCII name
            }
            return false;
        }

        // true = a wireless adapter is operational (associated and authenticated); false = none is; null = cannot tell.
        private static bool? WirelessUp()
        {
            try
            {
                bool any = false;
                foreach (System.Net.NetworkInformation.NetworkInterface n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211) continue;
                    any = true;
                    if (n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up) return true;
                }
                return any ? (bool?)false : null;
            }
            catch (Exception) { return null; }
        }

        private static string Hex(byte[] bytes)
        {
            StringBuilder sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes) sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        // The profile name is the only user-derived text put on the netsh command line, so it must survive being wrapped in
        // quotes: no quote, no control characters, and no trailing backslash (which would escape the closing quote).
        private static string ProfileName(string ssid, byte[] ssidBytes)
        {
            bool safe = !ssid.EndsWith("\\", StringComparison.Ordinal);
            foreach (char c in ssid) if (c == '"' || c < 32 || c == 127) safe = false;
            return safe ? ssid : "DriveCloner-" + Hex(ssidBytes);
        }

        // Locale-independent "is there a saved profile with this name": export it and see whether a file appears.
        private static bool ProfileExists(string profile)
        {
            string dir = Path.Combine(Path.GetTempPath(), "dc_wifi_chk_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                Directory.CreateDirectory(dir);
                StringBuilder o = new StringBuilder();
                Proc.Run(Netsh, "wlan export profile name=\"" + profile + "\" folder=\"" + dir + "\"", null, null, o);
                return Directory.GetFiles(dir, "*.xml").Length > 0;
            }
            catch (Exception) { return false; }
            finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
        }

        private static string Esc(string s)
        {
            return (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
        }

        // auth is "open", "WPA2PSK" or "WPA3SAE". WPA3-SAE always uses AES; so does WPA2-PSK here.
        private static string BuildProfileXml(string profile, string ssid, byte[] ssidBytes, string password, bool hexKey, bool autoConnect, string auth)
        {
            // In WinPE the profile auto-connects; on a normal PC it is "manual" so DriveCloner does not leave an
            // auto-joining network behind.
            string head = "<?xml version=\"1.0\"?>\r\n<WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">\r\n" +
                          "<name>" + Esc(profile) + "</name>\r\n" +
                          "<SSIDConfig><SSID><hex>" + Hex(ssidBytes) + "</hex><name>" + Esc(ssid) + "</name></SSID></SSIDConfig>\r\n" +
                          "<connectionType>ESS</connectionType><connectionMode>" + (autoConnect ? "auto" : "manual") + "</connectionMode>\r\n<MSM><security>";
            if (auth == "open" || string.IsNullOrEmpty(password))
                return head + "<authEncryption><authentication>open</authentication><encryption>none</encryption><useOneX>false</useOneX></authEncryption>" +
                       "</security></MSM>\r\n</WLANProfile>";
            // WPA3-SAE requires the passphrase form (a 64-hex PSK is a WPA2 concept); fall back to passPhrase for SAE.
            string keyType = (hexKey && auth == "WPA2PSK") ? "networkKey" : "passPhrase";
            return head + "<authEncryption><authentication>" + auth + "</authentication><encryption>AES</encryption><useOneX>false</useOneX></authEncryption>\r\n" +
                   "<sharedKey><keyType>" + keyType + "</keyType><protected>false</protected><keyMaterial>" +
                   Esc(password) + "</keyMaterial></sharedKey>" +
                   "</security></MSM>\r\n</WLANProfile>";
        }
    }

    internal sealed class WifiForm : Form
    {
        private readonly ComboBox cbo = new FluentCombo();
        private readonly TextBox txtPw = new TextBox();
        private readonly Label status = new Label();
        private readonly Button connect = new FluentButton();
        private readonly Button rescan = new FluentButton();

        public WifiForm()
        {
            Text = "Connect to WiFi";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(448, 240);

            Label l1 = new Label(); l1.Text = "Network:"; l1.SetBounds(12, 16, 70, 20);
            cbo.DropDownStyle = ComboBoxStyle.DropDown; cbo.SetBounds(86, 13, 258, 24);
            rescan.Text = "Rescan"; rescan.SetBounds(352, 12, 84, 26); rescan.Click += delegate { StartScan(); };
            Label l2 = new Label(); l2.Text = "Password:"; l2.SetBounds(12, 52, 70, 20);
            txtPw.SetBounds(86, 49, 350, 23); txtPw.UseSystemPasswordChar = true;
            CheckBox show = new FluentCheck(); show.Text = "Show password"; show.SetBounds(86, 78, 140, 20);
            show.CheckedChanged += delegate { txtPw.UseSystemPasswordChar = !show.Checked; };
            status.SetBounds(12, 104, 424, 88); status.ForeColor = Theme.Sub;   // room for multi-part errors
            connect.Text = "Connect"; connect.SetBounds(266, 200, 84, 30); connect.Click += delegate { StartConnect(); };
            Button close = new FluentButton(); close.Text = "Close"; close.DialogResult = DialogResult.Cancel; close.SetBounds(356, 200, 80, 30);
            CancelButton = close;
            Controls.AddRange(new Control[] { l1, cbo, rescan, l2, txtPw, show, status, connect, close });
            Shown += delegate { StartScan(); };
            Theme.Apply(this);
        }

        private void Busy(bool b) { connect.Enabled = !b; rescan.Enabled = !b; }

        private void StartScan()
        {
            Busy(true);
            status.ForeColor = Theme.Sub; status.Text = "Scanning for networks...";
            System.Threading.Thread t = new System.Threading.Thread(delegate()
            {
                string err = null; List<string> nets = null;
                try { nets = WifiManager.Scan(out err); }
                catch (Exception ex) { err = ex.Message.Split('\r')[0]; nets = new List<string>(); }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        try
                        {
                            cbo.Items.Clear();
                            foreach (string s in nets) cbo.Items.Add(s);
                            if (cbo.Items.Count > 0) cbo.SelectedIndex = 0;
                            if (nets.Count == 0) { status.ForeColor = Theme.Bad; status.Text = err; }
                            else { status.ForeColor = Theme.Sub; status.Text = nets.Count + " network(s) found. Pick one, type the password, Connect."; }
                        }
                        finally { Busy(false); }
                    });
                }
                catch (Exception) { }
            });
            t.IsBackground = true; t.Start();
        }

        private void StartConnect()
        {
            string ssid = cbo.Text.Trim();
            if (ssid.Length == 0) { status.ForeColor = Theme.Bad; status.Text = "Pick or type a network name first."; return; }
            string pw = txtPw.Text;
            Busy(true);
            status.ForeColor = Theme.Sub; status.Text = "Connecting to \"" + ssid + "\"...";
            System.Threading.Thread t = new System.Threading.Thread(delegate()
            {
                string err = null; bool ok = false;
                try { ok = WifiManager.Connect(ssid, pw, out err); }
                catch (Exception ex) { err = ex.Message.Split('\r')[0]; ok = false; }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        try
                        {
                            if (ok) { status.ForeColor = Theme.Ok; status.Text = "Connected to \"" + ssid + "\". You can close this and use the network."; }
                            else { status.ForeColor = Theme.Bad; status.Text = string.IsNullOrEmpty(err) ? "Could not connect." : err; }
                        }
                        finally { Busy(false); }
                    });
                }
                catch (Exception) { }
            });
            t.IsBackground = true; t.Start();
        }
    }

    // Builds a bootable DriveCloner WinPE ISO entirely in-process (no build-winpe.cmd, no command prompt).
    // It drives the Windows ADK tools (copype / dism / MakeWinPEMedia) - installing the ADK silently if
    // it is missing - mounts boot.wim, adds the packages DriveCloner needs, injects drivers, embeds the
    // app with an auto-launch startnet.cmd, and produces the ISO.
}
