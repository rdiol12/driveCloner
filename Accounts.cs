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
    internal sealed class UserAccountInfo
    {
        public string Username = "";
        public string FullName = "";
        public bool IsAdministrator;
        public bool IsEnabled;
        public bool InUsersGroup;
        public int UserListFlag = -1; // -1 = no Winlogon UserList entry, 0 = explicitly hidden, 1 = explicitly shown
        public string Description = "";
        public uint Rid;              // SAM RID - populated for offline targets (used to edit the SAM hive)
        public bool Offline;          // true when read from an offline/mounted Windows install rather than this PC

        // Would this account appear on the login / switch-user screen?
        //   enabled, not hidden by a UserList=0 entry, and (live only) a member of Users or Administrators.
        // Group membership isn't read from an offline SAM here, so that condition is skipped for offline targets.
        public bool VisibleOnLogin
        {
            get
            {
                if (UserListFlag == 0) return false;
                if (!IsEnabled) return false;
                if (!Offline && !InUsersGroup && !IsAdministrator) return false;
                return true;
            }
        }

        // Plain-language explanation of the visibility verdict above.
        public string VisibilityReason
        {
            get
            {
                List<string> reasons = new List<string>();
                if (UserListFlag == 0) reasons.Add("hidden by the Winlogon UserList entry (set to 0)");
                if (!IsEnabled) reasons.Add("the account is disabled");
                if (!Offline && !InUsersGroup && !IsAdministrator) reasons.Add("not a member of the Users or Administrators group");
                if (reasons.Count == 0) return "VISIBLE on the login / switch-user screen";
                return "HIDDEN - " + string.Join("; ", reasons.ToArray());
            }
        }

        public override string ToString()
        {
            return Username + (FullName.Length > 0 ? " (" + FullName + ")" : "") +
                   (IsAdministrator ? " [Administrator]" : " [Regular User]") +
                   (IsEnabled ? "" : " [Disabled]") +
                   (VisibleOnLogin ? "" : " [Hidden]");
        }
    }

    internal static class UserAccountExtractor
    {
        public static List<UserAccountInfo> GetLocalUsers()
        {
            List<UserAccountInfo> list = new List<UserAccountInfo>();
            string script =
                "$admins = @{}\r\n" +
                "try { foreach ($m in Get-LocalGroupMember -SID S-1-5-32-544 -ErrorAction Stop) { $admins[$m.SID.Value] = $true } } catch {}\r\n" +
                "$usersGrp = @{}\r\n" +
                "try { foreach ($m in Get-LocalGroupMember -SID S-1-5-32-545 -ErrorAction Stop) { $usersGrp[$m.SID.Value] = $true } } catch {}\r\n" +
                "$hide = @{}\r\n" +
                "$k = 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\\SpecialAccounts\\UserList'\r\n" +
                "if (Test-Path $k) {\r\n" +
                "  $p = Get-ItemProperty -Path $k\r\n" +
                "  foreach ($prop in $p.PSObject.Properties) {\r\n" +
                "    if ($prop.Name -notlike 'PS*') { $hide[$prop.Name.ToLower()] = [int]$prop.Value }\r\n" +
                "  }\r\n" +
                "}\r\n" +
                "foreach ($acc in Get-LocalUser) {\r\n" +
                "  $sid = $acc.SID.Value\r\n" +
                "  $isAdmin = $admins.ContainsKey($sid)\r\n" +
                "  $inUsers = $usersGrp.ContainsKey($sid)\r\n" +
                "  $ulf = if ($hide.ContainsKey($acc.Name.ToLower())) { $hide[$acc.Name.ToLower()] } else { -1 }\r\n" +
                "  \"{0}`t{1}`t{2}`t{3}`t{4}`t{5}`t{6}\" -f $acc.Name, $acc.FullName, $isAdmin, $acc.Enabled, $inUsers, $ulf, $acc.Description\r\n" +
                "}\r\n";

            // A failure here propagates to the caller (which reports it) instead of silently
            // returning an empty list that looks like "this PC has no accounts".
            string output = Ps.Must(script, null, 30000, "Could not retrieve local user accounts.");
            foreach (string line in output.Replace("\r", "").Split('\n'))
            {
                string[] f = line.Split('\t');
                if (f.Length < 6) continue;
                UserAccountInfo info = new UserAccountInfo();
                info.Username = f[0];
                info.FullName = f[1];
                bool.TryParse(f[2], out info.IsAdministrator);
                bool.TryParse(f[3], out info.IsEnabled);
                bool.TryParse(f[4], out info.InUsersGroup);
                if (!int.TryParse(f[5], out info.UserListFlag)) info.UserListFlag = -1;
                // Description is last, so a tab inside it is preserved by re-joining the remainder.
                info.Description = f.Length > 6 ? string.Join("\t", f, 6, f.Length - 6) : "";
                list.Add(info);
            }
            return list;
        }
    }

    internal static class UtilmanRecoveryManager
    {
        private static void TakeOwnershipAndGrant(Job job, string filePath)
        {
            string takeown = Path.Combine(Environment.SystemDirectory, "takeown.exe");
            string icacls = Path.Combine(Environment.SystemDirectory, "icacls.exe");
            StringBuilder out1 = new StringBuilder();
            Proc.Run(takeown, "/F \"" + filePath + "\" /A", job, null, out1);
            StringBuilder out2 = new StringBuilder();
            Proc.Run(icacls, "\"" + filePath + "\" /grant Administrators:F", job, null, out2);
        }

        public static bool IsUtilmanPatched(string windowsRoot)
        {
            string sys32 = Path.Combine(windowsRoot, "Windows", "System32");
            return File.Exists(Path.Combine(sys32, "utilman.exe.bak"));
        }

        public static void EnableUtilmanCmd(Job job, string windowsRoot)
        {
            string sys32 = Path.Combine(windowsRoot, "Windows", "System32");
            string utilman = Path.Combine(sys32, "utilman.exe");
            string backup = Path.Combine(sys32, "utilman.exe.bak");
            string cmd = Path.Combine(sys32, "cmd.exe");

            if (!File.Exists(utilman) || !File.Exists(cmd))
                throw new FileNotFoundException("Could not find utilman.exe or cmd.exe in " + sys32);

            job.Log("Taking ownership of utilman.exe in " + sys32 + "...");
            TakeOwnershipAndGrant(job, utilman);

            job.Log("Backing up utilman.exe to utilman.exe.bak...");
            if (!File.Exists(backup))
                File.Copy(utilman, backup, false);

            job.Log("Replacing utilman.exe with cmd.exe for login screen recovery...");
            File.Copy(cmd, utilman, true);
            job.Log("Utilman recovery enabled on " + windowsRoot + ".");
        }

        public static void RestoreUtilman(Job job, string windowsRoot)
        {
            string sys32 = Path.Combine(windowsRoot, "Windows", "System32");
            string utilman = Path.Combine(sys32, "utilman.exe");
            string backup = Path.Combine(sys32, "utilman.exe.bak");

            if (!File.Exists(backup))
                throw new FileNotFoundException("Backup file utilman.exe.bak not found in " + sys32);

            TakeOwnershipAndGrant(job, utilman);
            File.Copy(backup, utilman, true);
            File.Delete(backup);
            job.Log("Original utilman.exe restored on " + windowsRoot + ".");
        }
    }

    internal sealed class OfflineSamUser
    {
        public string Username = "";
        public int Rid;
        public bool IsBuiltInAdmin { get { return Rid == 500; } }

        public override string ToString()
        {
            return Username + " (RID: " + Rid + (IsBuiltInAdmin ? " - Built-in Admin" : "") + ")";
        }
    }

    internal static class OfflineSamInspector
    {
        // Reading the account RID needs the TYPE of the default value under
        // ...\Users\Names\<user> (the RID is stored as the value's type, not its data),
        // which the managed registry API does not expose - so query it directly.
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int RegOpenKeyEx(IntPtr hKey, string subKey, int options, int samDesired, out IntPtr result);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int RegQueryValueEx(IntPtr hKey, string valueName, IntPtr reserved, out int type, IntPtr data, IntPtr dataLen);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern int RegCloseKey(IntPtr hKey);

        private static readonly IntPtr HKEY_LOCAL_MACHINE = new IntPtr(unchecked((int)0x80000002));
        private const int KEY_READ = 0x20019;

        private static int RidOf(string userSubKey)
        {
            IntPtr h;
            if (RegOpenKeyEx(HKEY_LOCAL_MACHINE, userSubKey, 0, KEY_READ, out h) != 0) return 0;
            try
            {
                int type;
                if (RegQueryValueEx(h, null, IntPtr.Zero, out type, IntPtr.Zero, IntPtr.Zero) == 0) return type;
                return 0;
            }
            finally { RegCloseKey(h); }
        }

        public static List<OfflineSamUser> LoadOfflineSamAndAudit(Job job, string windowsRoot)
        {
            string samPath = Path.Combine(windowsRoot, "Windows", "System32", "config", "SAM");
            if (!File.Exists(samPath))
                throw new FileNotFoundException("SAM registry hive not found at " + samPath);

            List<OfflineSamUser> users = new List<OfflineSamUser>();

            job.Log("Mounting offline SAM hive: " + samPath);
            string mountName = OfflineHive.Load(job, samPath, "DC_OFFLINE_SAM", true);   // read-only: a temp copy is loaded

            try
            {
                // Each subkey under ...\Users\Names is an account name; its RID is read from RidOf above.
                string namesSub = mountName + "\\SAM\\Domains\\Account\\Users\\Names";
                string[] names = null;
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(namesSub))
                {
                    if (k != null) names = k.GetSubKeyNames();
                }

                job.Log("=== Offline SAM Accounts on " + windowsRoot + " ===");
                if (names != null)
                {
                    foreach (string user in names)
                    {
                        OfflineSamUser u = new OfflineSamUser();
                        u.Username = user;
                        u.Rid = RidOf(namesSub + "\\" + user);
                        users.Add(u);
                        job.Log("  User: " + u.ToString());
                    }
                }
                if (users.Count == 0)
                    job.Log("  No user entries found (or the Names subkey could not be read).");
            }
            finally
            {
                OfflineHive.Unload(job, mountName);
            }
            return users;
        }

        public static void ResetLocalUserPassword(Job job, string username, string newPassword)
        {
            job.Log("Resetting local password for user '" + username + "'...");
            string script =
                "$pw = " + Ps.ReadSecret + "\r\n" +
                "$sec = ConvertTo-SecureString $pw -AsPlainText -Force\r\n" +
                "Set-LocalUser -Name " + Ps.Q(username) + " -Password $sec\r\n" +
                "Enable-LocalUser -Name " + Ps.Q(username) + " -ErrorAction SilentlyContinue\r\n";
            Ps.Must(script, newPassword, 30000, "Failed to reset local password for " + username + ".");
            job.Log("Password successfully updated for '" + username + "'.");
        }

        public static void CreateLocalUser(Job job, string username, string password, bool makeAdmin)
        {
            job.Log("Creating local user '" + username + "'...");
            string script;
            if (string.IsNullOrEmpty(password))
            {
                script = "New-LocalUser -Name " + Ps.Q(username) + " -NoPassword -ErrorAction Stop\r\n";
            }
            else
            {
                script =
                    "$pw = " + Ps.ReadSecret + "\r\n" +
                    "$sec = ConvertTo-SecureString $pw -AsPlainText -Force\r\n" +
                    "New-LocalUser -Name " + Ps.Q(username) + " -Password $sec -ErrorAction Stop\r\n";
            }

            if (makeAdmin)
            {
                script += "Add-LocalGroupMember -SID S-1-5-32-544 -Member " + Ps.Q(username) + " -ErrorAction Stop\r\n";
            }

            Ps.Must(script, string.IsNullOrEmpty(password) ? null : password, 30000,
                "Failed to create local user '" + username + "'.");
            job.Log("Local user '" + username + "' created successfully.");
        }

        public static void RenameLocalUser(Job job, string oldUsername, string newUsername)
        {
            job.Log("Renaming local user '" + oldUsername + "' to '" + newUsername + "'...");
            string script = "Rename-LocalUser -Name " + Ps.Q(oldUsername) + " -NewName " + Ps.Q(newUsername) + " -ErrorAction Stop\r\n";
            Ps.Must(script, null, 30000,
                "Failed to rename local user '" + oldUsername + "' to '" + newUsername + "'.");
            job.Log("Local user '" + oldUsername + "' renamed to '" + newUsername + "' successfully.");
        }


    }

    // Reads and edits the Winlogon "SpecialAccounts\UserList" (which accounts show on the login screen)
    // in an OFFLINE Windows install's SOFTWARE hive, via reg.exe load/unload - the same proven approach
    // OfflineSamInspector uses for the SAM hive.
    internal static class OfflineLogin
    {
        private const string UserListKey =
            "\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\\SpecialAccounts\\UserList";

        // Logs a failed "reg unload" (a hive left loaded keeps its disk from detaching until reboot). Returns the code.
        internal static int LogUnload(Job job, string mount, int code)
        {
            if (code != 0 && job != null)
                job.Log("Warning: could not unload the offline registry hive HKLM\\" + mount + " (reg unload exit " + code +
                        "); it stays loaded until reboot and can keep its disk from detaching.");
            return code;
        }

        private static string SoftwarePath(string windowsRoot)
        {
            return Path.Combine(windowsRoot, "Windows", "System32", "config", "SOFTWARE");
        }

        private static string SystemPath(string windowsRoot)
        {
            return Path.Combine(windowsRoot, "Windows", "System32", "config", "SYSTEM");
        }

        // Which ControlSetNNN is the active one in an offline SYSTEM hive (mount = loaded-hive prefix, e.g. "DC_X").
        // Reads Select\Current; falls back to ControlSet001.
        private static string ActiveControlSet(string mount)
        {
            try
            {
                using (Microsoft.Win32.RegistryKey sel = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(mount + "\\Select"))
                    if (sel != null)
                    {
                        int cur = Convert.ToInt32(sel.GetValue("Current", 1), CultureInfo.InvariantCulture);
                        if (cur > 0) return "ControlSet" + cur.ToString("000", CultureInfo.InvariantCulture);
                    }
            }
            catch (Exception) { }
            return "ControlSet001";
        }

        // PowerShell single-quoted string literal escaping (' -> '').
        private static string PsSingle(string s) { return (s ?? "").Replace("'", "''"); }

        // Creates (or, if it already exists, re-enables and re-passwords) a LOCAL account on an OFFLINE Windows the
        // next time it boots. An offline install can't run net.exe directly, so this injects a one-time, self-deleting
        // service that runs as LocalSystem at boot, does the work with PowerShell (group membership by SID, so it is
        // locale-independent), then removes both itself and its script. This is the offline counterpart to the live
        // "Create" button, which can only touch the running OS.
        public static void CreateUserAtFirstBoot(Job job, string windowsRoot, string user, string password, bool admin)
        {
            // 1. Drop the PowerShell payload into the offline Windows\Temp.
            string tempDir = Path.Combine(windowsRoot, "Windows", "Temp");
            Directory.CreateDirectory(tempDir);
            string u = PsSingle(user);
            StringBuilder ps = new StringBuilder();
            // FIRST, and unconditionally: DISABLE this one-time service (Start=4) so it never auto-starts again - this
            // stops the duplicate-on-every-boot without yanking the service's key out from under the Service Control
            // Manager mid-boot (which can make Windows flag the boot as failed and drop into Startup Repair). The key
            // is fully removed by the 'sc delete' below, which the SCM completes cleanly once this process exits.
            ps.Append("Set-ItemProperty 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\DCAddUser' -Name Start -Value 4 -ErrorAction SilentlyContinue\r\n");
            ps.Append("$ErrorActionPreference='SilentlyContinue'\r\n");
            ps.Append("$log=\"$env:WINDIR\\Temp\\dc_adduser.log\"\r\n");
            ps.Append("(\"[{0}] DriveCloner add-user starting\" -f (Get-Date)) | Out-File $log -Append\r\n");
            ps.Append("try { & \"$env:WINDIR\\System32\\sc.exe\" delete DCAddUser | Out-Null } catch {}\r\n");
            ps.Append("try {\r\n");
            ps.Append("  $u='" + u + "'\r\n");
            // Check existence by net.exe's exit code (reliable), NOT Get-LocalUser (which can miss accounts) - so the
            // account is created at most once and never duplicated.
            ps.Append("  & \"$env:WINDIR\\System32\\net.exe\" user $u *> $null; $exists = ($LASTEXITCODE -eq 0)\r\n");
            if (string.IsNullOrEmpty(password))
            {
                ps.Append("  if (-not $exists) { New-LocalUser -Name $u -NoPassword -AccountNeverExpires | Out-Null }\r\n");
            }
            else
            {
                ps.Append("  $p=ConvertTo-SecureString '" + PsSingle(password) + "' -AsPlainText -Force\r\n");
                ps.Append("  if ($exists) { Set-LocalUser -Name $u -Password $p } else { New-LocalUser -Name $u -Password $p -AccountNeverExpires -PasswordNeverExpires | Out-Null }\r\n");
            }
            ps.Append("  Enable-LocalUser -Name $u\r\n");
            // S-1-5-32-545 = Users, S-1-5-32-544 = Administrators (SIDs are the same in every language).
            ps.Append("  try { Add-LocalGroupMember -SID S-1-5-32-545 -Member $u -ErrorAction Stop } catch { if ($_.FullyQualifiedErrorId -notmatch 'MemberExists') { } }\r\n");
            if (admin)
                ps.Append("  try { Add-LocalGroupMember -SID S-1-5-32-544 -Member $u -ErrorAction Stop } catch { if ($_.FullyQualifiedErrorId -notmatch 'MemberExists') { } }\r\n");
            ps.Append("  (\"[{0}] done: user=$u existed=$exists admin=" + (admin ? "yes" : "no") + "\" -f (Get-Date)) | Out-File $log -Append\r\n");
            ps.Append("} catch { (\"[{0}] ERROR {1}\" -f (Get-Date), $_) | Out-File $log -Append }\r\n");
            ps.Append("Remove-Item \"$env:WINDIR\\Temp\\dc_adduser.ps1\" -Force -ErrorAction SilentlyContinue\r\n");
            File.WriteAllText(Path.Combine(tempDir, "dc_adduser.ps1"), ps.ToString(), new UTF8Encoding(false));

            // 2. Inject the one-time boot service into the offline SYSTEM hive's active control set.
            string sysPath = SystemPath(windowsRoot);
            if (!File.Exists(sysPath)) throw new FileNotFoundException("SYSTEM hive not found at " + sysPath);
            string mount = OfflineHive.Load(job, sysPath, "DC_ADDUSR", false);
            try
            {
                string cs = ActiveControlSet(mount);
                using (Microsoft.Win32.RegistryKey svc =
                       Microsoft.Win32.Registry.LocalMachine.CreateSubKey(mount + "\\" + cs + "\\Services\\DCAddUser"))
                {
                    if (svc == null) throw new IOException("Could not create the boot service key in the offline SYSTEM hive.");
                    svc.SetValue("Type", 0x10, Microsoft.Win32.RegistryValueKind.DWord);           // WIN32_OWN_PROCESS
                    svc.SetValue("Start", 2, Microsoft.Win32.RegistryValueKind.DWord);             // AUTO_START
                    svc.SetValue("ErrorControl", 0, Microsoft.Win32.RegistryValueKind.DWord);      // IGNORE: a start failure never blocks boot
                    // Run PowerShell synchronously (no detaching) so Windows sees the service's process working and
                    // exiting cleanly, rather than a process that vanishes instantly - which keeps the boot "healthy".
                    svc.SetValue("ImagePath",
                        "%ComSpec% /c powershell -NoProfile -ExecutionPolicy Bypass -File \"%WINDIR%\\Temp\\dc_adduser.ps1\"",
                        Microsoft.Win32.RegistryValueKind.ExpandString);
                    svc.SetValue("ObjectName", "LocalSystem", Microsoft.Win32.RegistryValueKind.String);
                    svc.SetValue("DisplayName", "DriveCloner Add User (one-time)", Microsoft.Win32.RegistryValueKind.String);
                }
                if (job != null)
                    job.Log("Queued a one-time boot task to create '" + user + "'" + (admin ? " (Administrator)" : "") +
                            " on the offline Windows at " + windowsRoot + " (" + cs + "). It runs the next time that Windows starts, then removes itself.");
            }
            finally
            {
                OfflineHive.Unload(job, mount);
            }
        }

        // ---- Direct offline SAM edit: create / delete a real account in an offline Windows -----------------
        // These write the account straight into the SAM so it is present immediately: it shows in Audit and on the
        // login screen WITHOUT booting the Windows. The hive is loaded with the kernel (reg load), so all cell
        // allocation and key creation is done by Windows itself - hive integrity is guaranteed; only the record
        // CONTENT is built by DriveCloner (from an existing account as a template), so the worst a content mistake
        // can do is leave a non-working account, never an unbootable hive. The SAM is backed up first.
        // SAM subkeys deny write access even to Administrators. The supported way to edit them offline is to open the
        // keys with REG_OPTION_BACKUP_RESTORE while holding SeBackup/SeRestore, which bypasses the ACL check. All of
        // the structural SAM writes below go through this raw-API path for that reason.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1)]
        private struct TokenPriv { public int Count; public long Luid; public int Attr; }
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern bool LookupPrivilegeValueW(string host, string name, out long luid);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPriv newState, int bufLen, IntPtr prev, IntPtr retLen);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern int RegCreateKeyExW(IntPtr hKey, string subKey, int reserved, string cls, int options, int samDesired, IntPtr sec, out IntPtr result, out int disposition);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern int RegSetValueExW(IntPtr hKey, string valueName, int reserved, int type, byte[] data, int cbData);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern int RegQueryValueExW(IntPtr hKey, string valueName, int reserved, out int type, byte[] data, ref int cbData);
        [System.Runtime.InteropServices.DllImport("ntdll.dll")]
        private static extern int NtDeleteKey(IntPtr keyHandle);
        [System.Runtime.InteropServices.DllImport("advapi32.dll")]
        private static extern int RegFlushKey(IntPtr hKey);
        [System.Runtime.InteropServices.DllImport("advapi32.dll")]
        private static extern int RegCloseKey(IntPtr hKey);

        private static readonly IntPtr HKLM = new IntPtr(unchecked((int)0x80000002));
        private const int REG_OPTION_BACKUP_RESTORE = 0x4;
        private const int KEY_ALL_ACCESS = 0xF003F;
        private const int REG_BINARY = 3;

        private static void EnablePriv(IntPtr token, string name)
        {
            long luid;
            if (!LookupPrivilegeValueW(null, name, out luid)) return;
            TokenPriv tp = new TokenPriv(); tp.Count = 1; tp.Luid = luid; tp.Attr = 0x2 /*SE_PRIVILEGE_ENABLED*/;
            AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }

        private static void EnableBackupRestore()
        {
            IntPtr token;
            if (!OpenProcessToken(System.Diagnostics.Process.GetCurrentProcess().Handle, 0x28 /*ADJUST|QUERY*/, out token)) return;
            try { EnablePriv(token, "SeBackupPrivilege"); EnablePriv(token, "SeRestorePrivilege"); EnablePriv(token, "SeTakeOwnershipPrivilege"); }
            finally { RegCloseKey(token); }
        }

        // Create-or-open a key under HKLM via the backup/restore path (ignores the ACL). Caller closes the handle.
        private static IntPtr OpenBR(string subKeyUnderHklm)
        {
            IntPtr h; int disp;
            int rc = RegCreateKeyExW(HKLM, subKeyUnderHklm, 0, null, REG_OPTION_BACKUP_RESTORE, KEY_ALL_ACCESS, IntPtr.Zero, out h, out disp);
            if (rc != 0) throw new IOException("Could not open/create the SAM key '" + subKeyUnderHklm + "' (Win32 error " + rc + ").");
            return h;
        }

        private static void SetBin(IntPtr h, string name, byte[] data)
        {
            int rc = RegSetValueExW(h, name, 0, REG_BINARY, data, data.Length);
            if (rc != 0) throw new IOException("Could not write the SAM value '" + (name ?? "(default)") + "' (Win32 error " + rc + ").");
        }

        private static byte[] GetBin(IntPtr h, string name)
        {
            int type, cb = 0;
            RegQueryValueExW(h, name, 0, out type, null, ref cb);
            if (cb <= 0) return null;
            byte[] buf = new byte[cb];
            int rc = RegQueryValueExW(h, name, 0, out type, buf, ref cb);
            return rc == 0 ? buf : null;
        }

        private static string SamPath(string windowsRoot)
        {
            return Path.Combine(windowsRoot, "Windows", "System32", "config", "SAM");
        }

        private static void BackupSam(string samPath)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            string bak = samPath + "." + stamp + ".bak";
            try { if (!File.Exists(bak)) File.Copy(samPath, bak, false); } catch (Exception) { }
        }

        private static void AddToAlias(string mount, string aliasHex, byte[] memberSid, uint rid)
        {
            IntPtr h = OpenBR(mount + "\\SAM\\Domains\\Builtin\\Aliases\\" + aliasHex);
            try
            {
                byte[] c = GetBin(h, "C");
                if (c == null) throw new IOException("Alias " + aliasHex + " has no 'C' membership record.");
                if (HiveHashExtractor.CHasMember(c, rid)) return;   // already a member
                SetBin(h, "C", HiveHashExtractor.AddMemberToC(c, memberSid));
                RegFlushKey(h);
            }
            finally { RegCloseKey(h); }
        }

        // Create a real local account directly in an offline SAM. Visible immediately (no boot needed).
        public static void CreateUserDirect(Job job, string windowsRoot, string user, string password, bool admin)
        {
            string samPath = SamPath(windowsRoot);
            string sysPath = SystemPath(windowsRoot);
            if (!File.Exists(samPath)) throw new FileNotFoundException("SAM hive not found at " + samPath);
            if (HiveHashExtractor.NamesHasUser(samPath, user) || HiveHashExtractor.FindRidByName(samPath, user) != 0)
                throw new IOException("An account named '" + user + "' already exists on that Windows.");

            BackupSam(samPath);
            HiveHashExtractor.NewUserRecords rec = HiveHashExtractor.BuildNewUser(samPath, user);
            if (!rec.HasPasswordSlot && !string.IsNullOrEmpty(password))
                job.Log("Note: no existing account had a password slot to copy, so '" + user + "' is created with a BLANK password - set one after first sign-in.");

            EnableBackupRestore();
            string mount = OfflineHive.Load(job, samPath, "DC_SAMNEW", false);
            try
            {
                string account = mount + "\\SAM\\Domains\\Account";
                string ridHex = rec.Rid.ToString("X8", CultureInfo.InvariantCulture);

                IntPtr hNew = OpenBR(account + "\\Users\\" + ridHex);
                try { SetBin(hNew, "F", rec.F); SetBin(hNew, "V", rec.V); RegFlushKey(hNew); } finally { RegCloseKey(hNew); }

                IntPtr hName = OpenBR(account + "\\Users\\Names\\" + user);
                try { RegSetValueExW(hName, null, 0, unchecked((int)rec.Rid), new byte[0], 0); RegFlushKey(hName); } finally { RegCloseKey(hName); }

                if (rec.AccountF != null)
                {
                    IntPtr hAcc = OpenBR(account);
                    try { SetBin(hAcc, "F", rec.AccountF); RegFlushKey(hAcc); } finally { RegCloseKey(hAcc); }
                }

                AddToAlias(mount, "00000221", rec.MemberSid, rec.Rid);                 // Users (everyone)
                if (admin) AddToAlias(mount, "00000220", rec.MemberSid, rec.Rid);      // Administrators
            }
            finally
            {
                OfflineHive.Unload(job, mount);
            }

            // Password + enabled: reuse the proven in-place editors on the flushed file.
            try
            {
                if (!string.IsNullOrEmpty(password) && rec.HasPasswordSlot)
                    HiveHashExtractor.SetPassword(samPath, sysPath, rec.Rid, password);
                else
                    HiveHashExtractor.SetPassword(samPath, sysPath, rec.Rid, "");      // normalize to a known blank slot
            }
            catch (Exception ex)
            {
                job.Log("Note: could not set the password for '" + user + "' (" + ex.Message.Split('\r', '\n')[0] + "); it has a blank password for now.");
            }
            try { HiveHashExtractor.SetEnabled(samPath, rec.Rid, true); } catch (Exception) { }

            if (!HiveHashExtractor.NamesHasUser(samPath, user) || HiveHashExtractor.FindRidByName(samPath, user) != rec.Rid)
                throw new IOException("The account was written but did not verify in the SAM afterwards. The SAM backup (.bak) is next to the hive.");
            job.Log("Created offline account '" + user + "' (RID " + rec.Rid + ")" + (admin ? " as Administrator" : "") +
                    " directly in the SAM at " + windowsRoot + ". It is present now - Audit will list it and it shows on the login screen.");
        }

        // Delete a real local account directly from an offline SAM.
        public static void DeleteUserDirect(Job job, string windowsRoot, string user)
        {
            string samPath = SamPath(windowsRoot);
            if (!File.Exists(samPath)) throw new FileNotFoundException("SAM hive not found at " + samPath);
            uint rid = HiveHashExtractor.FindRidByName(samPath, user);
            if (rid == 0) throw new IOException("No account named '" + user + "' was found in the SAM.");
            if (rid == 500) throw new IOException("The built-in Administrator (RID 500) cannot be deleted.");

            BackupSam(samPath);
            // Strip group membership first (in-place, self-verifying editors; ignore "not a member").
            foreach (uint alias in new uint[] { 0x220, 0x221, 0x223 })
                try { HiveHashExtractor.RemoveAliasMember(samPath, alias, rid); } catch (Exception) { }

            EnableBackupRestore();
            string mount = OfflineHive.Load(job, samPath, "DC_SAMDEL", false);
            try
            {
                string account = mount + "\\SAM\\Domains\\Account";
                // Open each key with the backup/restore handle (which carries DELETE), then NtDeleteKey removes the
                // key the handle refers to - RegDeleteKeyEx would re-open the child and be blocked by its ACL.
                IntPtr hChild = OpenBR(account + "\\Users\\" + rid.ToString("X8", CultureInfo.InvariantCulture));
                int d1 = NtDeleteKey(hChild); RegCloseKey(hChild);
                IntPtr hName = OpenBR(account + "\\Users\\Names\\" + user);
                int d2 = NtDeleteKey(hName); RegCloseKey(hName);
                if (d1 != 0 || d2 != 0) job.Log("Note: NtDeleteKey status Users=" + d1 + " Names=" + d2 + " (0 = ok).");
            }
            finally
            {
                OfflineHive.Unload(job, mount);
            }

            if (HiveHashExtractor.FindRidByName(samPath, user) != 0 || HiveHashExtractor.NamesHasUser(samPath, user))
                throw new IOException("The account could not be fully removed from the SAM. The SAM backup (.bak) is next to the hive.");
            job.Log("Deleted offline account '" + user + "' (RID " + rid + ") directly from the SAM at " + windowsRoot + ".");
        }

        // account name -> 0 (hidden) / 1 (shown). Missing name = no entry. Empty on any failure.
        public static Dictionary<string, int> ReadUserList(Job job, string windowsRoot)
        {
            Dictionary<string, int> map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            string swPath = SoftwarePath(windowsRoot);
            if (!File.Exists(swPath)) return map;

            string mount = OfflineHive.Load(job, swPath, "DC_OFFLINE_SW", true);   // read-only: a temp copy is loaded
            try
            {
                using (Microsoft.Win32.RegistryKey k =
                       Microsoft.Win32.Registry.LocalMachine.OpenSubKey(mount + UserListKey))
                {
                    if (k != null)
                        foreach (string vn in k.GetValueNames())
                        {
                            if (string.IsNullOrEmpty(vn)) continue;
                            int iv = 0;
                            try { iv = Convert.ToInt32(k.GetValue(vn)); } catch (Exception) { }
                            map[vn] = iv;
                        }
                }
            }
            finally
            {
                OfflineHive.Unload(job, mount);
            }
            return map;
        }

        // hide=true  -> set UserList[username] = 0 (hidden); hide=false -> remove the entry (shown).
        public static void SetHidden(Job job, string windowsRoot, string username, bool hide)
        {
            string swPath = SoftwarePath(windowsRoot);
            if (!File.Exists(swPath))
                throw new FileNotFoundException("SOFTWARE hive not found at " + swPath);

            string mount = OfflineHive.Load(job, swPath, "DC_OFFLINE_SW", false);
            try
            {
                string key = mount + UserListKey;
                if (hide)
                {
                    using (Microsoft.Win32.RegistryKey ul = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(key))
                    {
                        if (ul == null) throw new IOException("Could not open or create the UserList key in the offline SOFTWARE hive.");
                        ul.SetValue(username, 0, Microsoft.Win32.RegistryValueKind.DWord);
                    }
                    if (job != null) job.Log("Set UserList[" + username + "] = 0 (hidden) on " + windowsRoot + ".");
                }
                else
                {
                    using (Microsoft.Win32.RegistryKey ul = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(key, true))
                    {
                        if (ul != null) { try { ul.DeleteValue(username, false); } catch (Exception) { } }
                    }
                    if (job != null) job.Log("Removed UserList[" + username + "] (shown) on " + windowsRoot + ".");
                }
            }
            finally
            {
                OfflineHive.Unload(job, mount);
            }
        }

        private const string WinlogonKey = "\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon";
        private const string RunOnceKey = "\\Microsoft\\Windows\\CurrentVersion\\RunOnce";

        // Set an offline Windows to auto-sign-in (blank password OK for console/auto logon) and run Sysprep once at boot.
        public static void SetupBootSysprep(Job job, string windowsRoot, string autoLogonUser)
        {
            string swPath = SoftwarePath(windowsRoot);
            if (!File.Exists(swPath)) throw new FileNotFoundException("SOFTWARE hive not found at " + swPath);
            string mount = OfflineHive.Load(job, swPath, "DC_BOOTSP", false);
            try
            {
                using (Microsoft.Win32.RegistryKey wl = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(mount + WinlogonKey, true))
                {
                    if (wl == null) throw new IOException("Could not open the Winlogon key in the offline SOFTWARE hive.");
                    wl.SetValue("AutoAdminLogon", "1", Microsoft.Win32.RegistryValueKind.String);
                    wl.SetValue("DefaultUserName", autoLogonUser, Microsoft.Win32.RegistryValueKind.String);
                    wl.SetValue("DefaultPassword", "", Microsoft.Win32.RegistryValueKind.String);
                    wl.SetValue("DefaultDomainName", ".", Microsoft.Win32.RegistryValueKind.String);
                    wl.SetValue("AutoLogonCount", 1, Microsoft.Win32.RegistryValueKind.DWord);
                }
                using (Microsoft.Win32.RegistryKey ro = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(mount + RunOnceKey))
                {
                    if (ro == null) throw new IOException("Could not open the RunOnce key in the offline SOFTWARE hive.");
                    ro.SetValue("!DriveClonerSysprep",
                        "cmd.exe /c \"%WINDIR%\\System32\\Sysprep\\sysprep.exe\" /generalize /oobe /shutdown /quiet",
                        Microsoft.Win32.RegistryValueKind.ExpandString);
                }
                if (job != null) job.Log("Set auto-logon (" + autoLogonUser + ") + one-time Sysprep on the offline Windows at " + windowsRoot + ".");
            }
            finally
            {
                OfflineHive.Unload(job, mount);
            }
        }

        // Remove the temporary auto-logon + one-time Sysprep task so they are not left in the generalized image.
        public static void ClearBootSysprep(Job job, string windowsRoot)
        {
            string swPath = SoftwarePath(windowsRoot);
            if (!File.Exists(swPath)) throw new FileNotFoundException("SOFTWARE hive not found at " + swPath);
            // A failed load THROWS: the caller must never believe the auto-logon + Sysprep task was removed when it was not.
            string mount = OfflineHive.Load(job, swPath, "DC_BOOTSP", false);
            try
            {
                using (Microsoft.Win32.RegistryKey wl = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(mount + WinlogonKey, true))
                    if (wl != null)
                    {
                        try { wl.SetValue("AutoAdminLogon", "0", Microsoft.Win32.RegistryValueKind.String); } catch (Exception) { }
                        try { wl.DeleteValue("DefaultPassword", false); } catch (Exception) { }
                        try { wl.DeleteValue("AutoLogonCount", false); } catch (Exception) { }
                    }
                using (Microsoft.Win32.RegistryKey ro = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(mount + RunOnceKey, true))
                    if (ro != null) { try { ro.DeleteValue("!DriveClonerSysprep", false); } catch (Exception) { } }
                if (job != null) job.Log("Removed the temporary auto-logon + Sysprep task from the image.");
            }
            finally
            {
                OfflineHive.Unload(job, mount);
            }
        }

        public sealed class SysprepInfo
        {
            public string ImageState = "";
            public int GeneralizationState = -1;
            public bool Sysprepped;
            public bool Read;            // did we actually open any hive?
            public string Summary = "";
        }

        // Reads an offline Windows' deployment state: ImageState (SOFTWARE hive) and GeneralizationState (SYSTEM hive).
        // Pass a hive file path, or null to skip it. Needs admin (reg load). ImageState is the richer signal.
        public static SysprepInfo ReadSysprep(Job job, string softwarePath, string systemPath, bool tagPresent)
        {
            SysprepInfo si = new SysprepInfo();
            string regExe = Path.Combine(Environment.SystemDirectory, "reg.exe");

            if (!string.IsNullOrEmpty(softwarePath) && File.Exists(softwarePath))
            {
                string mount = OfflineHive.TryLoad(job, softwarePath, "DC_SP_SW", true);
                if (mount != null)
                {
                    si.Read = true;
                    try
                    {
                        using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                               mount + "\\Microsoft\\Windows\\CurrentVersion\\Setup\\State"))
                            if (k != null) si.ImageState = (k.GetValue("ImageState") ?? "").ToString();
                    }
                    finally
                    {
                        OfflineHive.Unload(job, mount);
                    }
                }
            }

            if (!string.IsNullOrEmpty(systemPath) && File.Exists(systemPath))
            {
                string mount = OfflineHive.TryLoad(job, systemPath, "DC_SP_SY", true);
                if (mount != null)
                {
                    si.Read = true;
                    try
                    {
                        using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                               mount + "\\Setup\\Status\\SysprepStatus"))
                            if (k != null) { try { si.GeneralizationState = Convert.ToInt32(k.GetValue("GeneralizationState")); } catch (Exception) { } }
                    }
                    finally
                    {
                        OfflineHive.Unload(job, mount);
                    }
                }
            }

            string st = (si.ImageState ?? "").ToUpperInvariant();
            // ImageState is the only reliable signal. GeneralizationState == 7 is ALSO the resting value on a normal
            // (non-generalized) install, so it must NOT be treated as "sysprepped".
            si.Sysprepped = st.Contains("GENERALIZE");

            StringBuilder sb = new StringBuilder();
            if (si.Sysprepped)
                sb.Append("SYSPREPPED / GENERALIZED - hardware-independent. It runs first-time setup (OOBE) on next boot and " +
                          "re-detects hardware, so it is safe to deploy to a DIFFERENT PC.");
            else if (st == "IMAGE_STATE_COMPLETE" || (si.Read && si.GeneralizationState < 0 && st.Length == 0))
                sb.Append("SPECIALIZED (normal install) - tied to its current hardware. Moving it to a different PC may need " +
                          "Universal Restore (driver injection) or it can blue-screen INACCESSIBLE_BOOT_DEVICE.");
            else if (!si.Read)
                sb.Append("Could not read the hives (need the SOFTWARE/SYSTEM hive and administrator rights).");
            else
                sb.Append("State unclear - ImageState=" + (st.Length > 0 ? st : "(n/a)") + ", GeneralizationState=" + si.GeneralizationState + ".");

            if (si.ImageState.Length > 0) sb.Append("\r\n   ImageState = " + si.ImageState);
            if (si.GeneralizationState >= 0) sb.Append("\r\n   GeneralizationState = " + si.GeneralizationState +
                (si.GeneralizationState == 7 ? " (7 = resting value - normal on a non-generalized install too, so NOT a reliable 'generalized' signal; ImageState above is the one that counts)" :
                 si.GeneralizationState == 4 ? " (4 = generalize / reseal-to-OOBE complete)" : ""));
            if (tagPresent) sb.Append("\r\n   Sysprep_succeeded.tag present");
            si.Summary = sb.ToString();
            return si;
        }
    }

    // Renames a local account in an OFFLINE SAM. Both places that hold the name must change together:
    //   1. the username inside the RID's V record (rebuilt by HiveHashExtractor.RenameInV), and
    //   2. the Account\Users\Names\<old> index subkey (renamed to <new>, keeping its RID-typed default value).
    // The hive is mounted with reg.exe; the V value is rewritten through the OS registry (which resizes the
    // value correctly) and the Names subkey is renamed with the kernel's own RegRenameKey - so no raw
    // key-structure surgery is done by hand. The SAM is backed up first and the result is verified by a raw
    // re-read; on any failure the backup is restored.
    internal static class OfflineRename
    {
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int RegRenameKey(IntPtr hKey, string lpSubKeyName, string lpNewKeyName);

        public static void Rename(Job job, string windowsRoot, uint rid, string oldName, string newName)
        {
            string samPath = Path.Combine(windowsRoot, "Windows", "System32", "config", "SAM");
            if (!File.Exists(samPath)) throw new FileNotFoundException("SAM hive not found at " + samPath);

            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);
            string bak = samPath + "." + stamp + ".bak";
            File.Copy(samPath, bak, false);
            job.Log("Backed up SAM to " + Path.GetFileName(bak));

            string mount = OfflineHive.Load(job, samPath, "DC_OFFLINE_SAM_REN", false);

            string ridHex = rid.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
            Exception failure = null;
            try
            {
                // 1. rewrite the username inside the V record (the OS registry resizes the value for us)
                using (Microsoft.Win32.RegistryKey uk =
                       Microsoft.Win32.Registry.LocalMachine.OpenSubKey(mount + "\\SAM\\Domains\\Account\\Users\\" + ridHex, true))
                {
                    if (uk == null) throw new IOException("Account RID " + rid + " (" + ridHex + ") not found in the SAM.");
                    byte[] v = uk.GetValue("V") as byte[];
                    if (v == null || v.Length < 0xCC) throw new IOException("Could not read the account's V record.");
                    byte[] nv = HiveHashExtractor.RenameInV(v, newName);
                    uk.SetValue("V", nv, Microsoft.Win32.RegistryValueKind.Binary);
                }

                // 2. rename the Names index subkey <old> -> <new> using the kernel (keeps its RID-typed default value)
                using (Microsoft.Win32.RegistryKey names =
                       Microsoft.Win32.Registry.LocalMachine.OpenSubKey(mount + "\\SAM\\Domains\\Account\\Users\\Names", true))
                {
                    if (names == null) throw new IOException("Account\\Users\\Names key not found in the SAM.");
                    int rc = RegRenameKey(names.Handle.DangerousGetHandle(), oldName, newName);
                    if (rc != 0) throw new IOException("Renaming the Names index entry failed (RegRenameKey code " + rc + ").");
                }
                job.Log("Renamed '" + oldName + "' -> '" + newName + "' (RID " + rid + ") in the offline SAM.");
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                OfflineHive.Unload(job, mount);
            }

            // Verify by a raw re-read: V name must be the new name AND Names must have <new> and not <old>.
            bool ok = failure == null
                      && string.Equals(HiveHashExtractor.GetUserName(samPath, rid), newName, StringComparison.Ordinal)
                      && HiveHashExtractor.NamesHasUser(samPath, newName)
                      && !HiveHashExtractor.NamesHasUser(samPath, oldName);
            if (!ok)
            {
                try { File.Copy(bak, samPath, true); } catch (Exception) { }
                throw new IOException("Rename failed or could not be verified - the SAM was restored from the backup. " +
                                      (failure != null ? "Reason: " + failure.Message : "The re-read did not show the new name."));
            }
        }
    }

    // Reclaims disk space from a (sparse) file by deallocating clusters that contain ONLY zeros - the
    // "fake" zero space that bloats a sparse VHD. It reads each allocated region and punches a hole
    // (FSCTL_SET_ZERO_DATA) only over spans it has confirmed are all-zero, so real data is never touched.
    internal static class ZeroSpaceReclaimer
    {
        private const uint FSCTL_SET_SPARSE = 0x000900C4;
        private const uint FSCTL_QUERY_ALLOCATED_RANGES = 0x000940CF;
        private const uint FSCTL_SET_ZERO_DATA = 0x000980C8;
        private const int ERROR_MORE_DATA = 234;

        [StructLayout(LayoutKind.Sequential)]
        private struct FILE_ALLOCATED_RANGE_BUFFER { public long FileOffset; public long Length; }
        [StructLayout(LayoutKind.Sequential)]
        private struct FILE_ZERO_DATA_INFORMATION { public long FileOffset; public long BeyondFinalZero; }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint code,
            IntPtr inBuf, uint inSz, IntPtr outBuf, uint outSz, out uint ret, IntPtr ov);

        private static void Punch(Microsoft.Win32.SafeHandles.SafeFileHandle h, long offset, long end)
        {
            FILE_ZERO_DATA_INFORMATION z; z.FileOffset = offset; z.BeyondFinalZero = end;
            int sz = Marshal.SizeOf(typeof(FILE_ZERO_DATA_INFORMATION));
            IntPtr p = Marshal.AllocHGlobal(sz);
            try
            {
                Marshal.StructureToPtr(z, p, false);
                uint ret;
                if (!DeviceIoControl(h, FSCTL_SET_ZERO_DATA, p, (uint)sz, IntPtr.Zero, 0, out ret, IntPtr.Zero))
                    throw new IOException("Could not deallocate a zero range at " + offset + " (err " + Marshal.GetLastWin32Error() + ").");
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        private static List<long[]> Allocated(Microsoft.Win32.SafeHandles.SafeFileHandle h, long fileLen)
        {
            List<long[]> list = new List<long[]>();
            int one = Marshal.SizeOf(typeof(FILE_ALLOCATED_RANGE_BUFFER));
            int cap = 1024;
            IntPtr inB = Marshal.AllocHGlobal(one);
            IntPtr outB = Marshal.AllocHGlobal(one * cap);
            try
            {
                long scanFrom = 0;
                while (scanFrom < fileLen)
                {
                    FILE_ALLOCATED_RANGE_BUFFER q; q.FileOffset = scanFrom; q.Length = fileLen - scanFrom;
                    Marshal.StructureToPtr(q, inB, false);
                    uint ret;
                    bool ok = DeviceIoControl(h, FSCTL_QUERY_ALLOCATED_RANGES, inB, (uint)one, outB, (uint)(one * cap), out ret, IntPtr.Zero);
                    int err = Marshal.GetLastWin32Error();
                    int n = (int)(ret / one);
                    for (int i = 0; i < n; i++)
                    {
                        FILE_ALLOCATED_RANGE_BUFFER rb = (FILE_ALLOCATED_RANGE_BUFFER)
                            Marshal.PtrToStructure(new IntPtr(outB.ToInt64() + i * one), typeof(FILE_ALLOCATED_RANGE_BUFFER));
                        list.Add(new long[] { rb.FileOffset, rb.Length });
                    }
                    if (ok) break;
                    if (err != ERROR_MORE_DATA) throw new IOException("Could not read the file's allocated ranges (err " + err + ").");
                    if (n == 0) break;
                    long[] lastR = list[list.Count - 1];
                    scanFrom = lastR[0] + lastR[1];
                }
            }
            finally { Marshal.FreeHGlobal(inB); Marshal.FreeHGlobal(outB); }
            return list;
        }

        private static bool AllZero(byte[] b, int off, int len) { for (int i = off; i < off + len; i++) if (b[i] != 0) return false; return true; }

        // Returns bytes reclaimed. dry=true only measures. Honors job cancellation.
        public static long Reclaim(Job job, string path, bool dry)
        {
            const int CHUNK = 4 * 1024 * 1024;
            const int SUB = 64 * 1024;
            const long MINRUN = 1024 * 1024;

            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                Microsoft.Win32.SafeHandles.SafeFileHandle h = fs.SafeFileHandle;
                long len = fs.Length;
                uint r;
                if (!dry) DeviceIoControl(h, FSCTL_SET_SPARSE, IntPtr.Zero, 0, IntPtr.Zero, 0, out r, IntPtr.Zero);

                List<long[]> ranges = Allocated(h, len);
                long allocTotal = 0; foreach (long[] rg in ranges) allocTotal += rg[1];
                job.Log((dry ? "[dry run] " : "") + "Scanning " + (allocTotal >> 20) + " MB of allocated data in " + Path.GetFileName(path) + "...");

                byte[] buf = new byte[CHUNK];
                long reclaimed = 0, scanned = 0;
                DateTime last = DateTime.UtcNow;
                foreach (long[] rg in ranges)
                {
                    long pos = rg[0], end = rg[0] + rg[1], zeroStart = -1;
                    while (pos < end)
                    {
                        if (job.CancelRequested) throw new OperationCanceledException();
                        int want = (int)Math.Min(CHUNK, end - pos);
                        fs.Seek(pos, SeekOrigin.Begin);
                        int got = 0; while (got < want) { int k = fs.Read(buf, got, want - got); if (k <= 0) break; got += k; }
                        scanned += got;
                        for (int o = 0; o < got; o += SUB)
                        {
                            int sl = Math.Min(SUB, got - o);
                            long abs = pos + o;
                            if (AllZero(buf, o, sl)) { if (zeroStart < 0) zeroStart = abs; }
                            else if (zeroStart >= 0)
                            {
                                if (abs - zeroStart >= MINRUN) { if (!dry) Punch(h, zeroStart, abs); reclaimed += abs - zeroStart; }
                                zeroStart = -1;
                            }
                        }
                        pos += got;
                        if (got <= 0) break;
                        if ((DateTime.UtcNow - last).TotalSeconds >= 10)
                        { job.Log("  scanned " + (scanned >> 20) + " MB, reclaimed " + (reclaimed >> 20) + " MB..."); last = DateTime.UtcNow; }
                    }
                    if (zeroStart >= 0 && end - zeroStart >= MINRUN) { if (!dry) Punch(h, zeroStart, end); reclaimed += end - zeroStart; }
                }
                return reclaimed;
            }
        }
    }

    // Dialog to point a backup at an SMB network share: enter \\server\share + credentials, Test the
    // connection (maps it and shows free space), then OK maps it and hands back a target path to save to.
}
