// SidChanger - gives an OFFLINE Windows a new machine SID without Sysprep, the way NewSID / SIDCHG do:
// every place the old machine SID S-1-5-21-a-b-c appears is rewritten to a new random S-1-5-21-x-y-z.
//
//   1. Registry: SAM, SECURITY, SYSTEM, SOFTWARE, DEFAULT and every user's NTUSER.DAT / UsrClass.dat are
//      loaded (RegLoadKey) and walked with REG_OPTION_BACKUP_RESTORE (SeBackup/SeRestore ignore the ACLs).
//      In each key: the security descriptor, every value (binary SID, and the SID as text) and value names;
//      keys named after a SID (ProfileList\S-1-5-21-...-1001 and friends) are renamed (RegRenameKey).
//   2. Files: every file and folder's owner / group / DACL / SACL on the Windows drive; files and folders
//      named after a SID ($Recycle.Bin, Protect, Crypto) are renamed; Task Scheduler's task files are
//      rewritten (they carry the SID as text).
//
// The new SID keeps the digit count of the old one, so the text form has the same length everywhere.
// The hives are copied to <drive>\DriveCloner-SidBackup\<time> first, and the change is symmetric: running
// it again from the new SID back to the old one undoes it ("Undo" in the dialog).
//
// Not supported by Microsoft (Sysprep is). Known losses: per-user DPAPI secrets (saved passwords, browser
// logins, Wi-Fi passwords of that user, EFS) and the Windows Hello PIN are bound to the user's SID.
// Written for C# 5 / .NET Framework 4.x.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace DriveCloner
{
    internal static class SidChanger
    {
        public const string BackupFolder = "DriveCloner-SidBackup";

        // ---------------------------------------------------------------- public entry points

        public static bool IsRunningWindows(string root)
        {
            return string.Equals(Path.GetPathRoot(Environment.SystemDirectory), root, StringComparison.OrdinalIgnoreCase);
        }

        // Why the Windows on `root` cannot be changed, or null.
        public static string Problem(string root)
        {
            if (IsRunningWindows(root))
                return "The SID of the Windows that is running cannot be changed from inside it.\r\n\r\n" +
                       "Boot the DriveCloner USB, pick this Windows' drive on \"Recovery & Accounts\" and run New Machine SID from there.";
            if (!File.Exists(Path.Combine(root, @"Windows\System32\config\SAM")))
                return "No Windows found on " + root + " (Windows\\System32\\config\\SAM is missing).";
            if (IsHibernated(root))
                return "The Windows on " + root + " is hibernated, or was shut down with Fast Startup. Changing it now would be lost " +
                       "or damage it when it resumes.\r\n\r\nStart that Windows and shut it down fully (hold Shift while you click Shut down), " +
                       "then try again.";
            return null;
        }

        // The machine SID of the offline Windows, as "S-1-5-21-a-b-c".
        public static string ReadMachineSid(string root)
        {
            EnablePrivileges();
            string mount = LoadHive(Path.Combine(root, @"Windows\System32\config\SAM"), "DCSID_READ");
            try
            {
                IntPtr h = OpenKey(HKLM, mount + @"\SAM\Domains\Account");
                try
                {
                    byte[] v = QueryValue(h, "V");
                    if (v == null) throw new IOException("The SAM of " + root + " has no SAM\\Domains\\Account\\V value.");
                    for (int i = v.Length - 24; i >= 0; i--)
                        if (v[i] == 1 && v[i + 1] == 4 && Match(v, i + 2, Authority21)) return SidText(v, i + 12);
                    throw new IOException("The machine SID was not found in the SAM of " + root + ".");
                }
                finally { RegCloseKey(h); }
            }
            finally { UnloadHive(mount); }
        }

        // A random machine SID with the same number of digits in each part as `like`.
        public static string NewSid(string like)
        {
            uint[] old = SubAuthorities(like);
            byte[] rnd = new byte[4];
            StringBuilder sb = new StringBuilder("S-1-5-21");
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
            {
                foreach (uint o in old)
                {
                    int digits = o.ToString(CultureInfo.InvariantCulture).Length;
                    ulong lo = digits <= 1 ? 1 : (ulong)Math.Pow(10, digits - 1), hi = Math.Min((ulong)Math.Pow(10, digits) - 1, uint.MaxValue);
                    uint pick;
                    do { rng.GetBytes(rnd); pick = BitConverter.ToUInt32(rnd, 0); } while (pick < lo || pick > hi || pick == o);
                    sb.Append('-').Append(pick.ToString(CultureInfo.InvariantCulture));
                }
            }
            return sb.ToString();
        }

        public static bool IsMachineSid(string sid)
        {
            try { SubAuthorities(sid); return true; } catch (ArgumentException) { return false; }
        }

        // The last change recorded in <root>\DriveCloner-SidBackup, as { old SID, new SID }, or null.
        public static string[] LastChange(string root)
        {
            string dir = Path.Combine(root, BackupFolder);
            if (!Directory.Exists(dir)) return null;
            string[] subs = Directory.GetDirectories(dir);
            Array.Sort(subs, StringComparer.OrdinalIgnoreCase);
            for (int i = subs.Length - 1; i >= 0; i--)
            {
                string f = Path.Combine(subs[i], "sid.txt");
                if (!File.Exists(f)) continue;
                string[] l = File.ReadAllLines(f);
                if (l.Length >= 2 && l[0].StartsWith("S-1-5-21-") && l[1].StartsWith("S-1-5-21-")) return new string[] { l[0].Trim(), l[1].Trim() };
            }
            return null;
        }

        public sealed class Report
        {
            public int Hives, Keys, KeysChanged, ValuesChanged, KeysRenamed, Files, FilesChanged, Renamed, TaskFiles, Errors;
            public string Log;
        }

        // Rewrites oldSid to newSid everywhere on the Windows at `root` (offline). Not cancellable.
        public static Report Change(Job job, string root, string oldSid, string newSid)
        {
            SubAuthorities(oldSid); SubAuthorities(newSid);   // validates both
            if (oldSid.Length != newSid.Length) throw new ArgumentException("The new SID must have as many digits as the old one.");
            string problem = Problem(root);
            if (problem != null) throw new IOException(problem);
            job.Cancelable = false;
            EnablePrivileges();

            Ctx c = new Ctx(oldSid, newSid);
            c.Report = new Report();
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string backup = Path.Combine(Path.Combine(root, BackupFolder), stamp);
            c.Skip = Path.Combine(root, BackupFolder);
            string logFile = Path.Combine(root, @"Windows\Temp\DriveCloner-ChangeSid-" + stamp + ".log");
            c.Report.Log = logFile;
            using (c.LogWriter = new StreamWriter(logFile, false, Encoding.UTF8))
            {
                c.Write("Changing the machine SID of " + root + ": " + oldSid + " -> " + newSid);

                // 0. the hives to change, and a copy of each
                List<string> hives = HiveFiles(root);
                job.Begin("Backing up the registry to " + backup, 0);
                Directory.CreateDirectory(backup);
                File.WriteAllLines(Path.Combine(backup, "sid.txt"), new string[] { oldSid, newSid, "This folder holds the registry as it was before DriveCloner changed the machine SID." });
                int n = 0;
                foreach (string hive in hives)
                {
                    string dest = Path.Combine(backup, (n++).ToString("00", CultureInfo.InvariantCulture) + "-" + Path.GetFileName(hive));
                    foreach (string ext in new string[] { "", ".LOG1", ".LOG2" })
                        if (File.Exists(hive + ext)) BackupCopy(hive + ext, dest + ext);
                    File.AppendAllText(Path.Combine(backup, "hives.txt"), dest + " = " + hive + "\r\n");
                }

                // 1. registry
                int i = 0;
                foreach (string hive in hives)
                {
                    i++;
                    job.Begin("Registry " + i + " of " + hives.Count + ": " + hive.Substring(root.Length), 0);
                    string mount;
                    try { mount = LoadHive(hive, "DCSID_" + i); }
                    catch (Exception ex) { c.Error("Could not load " + hive + ": " + ex.Message); continue; }
                    try
                    {
                        IntPtr h = OpenKey(HKLM, mount);
                        try { WalkKey(job, c, h, mount, 0); }
                        finally { RegCloseKey(h); }
                        c.Report.Hives++;
                    }
                    finally { UnloadHive(mount); }
                }
                c.Write("Registry: " + c.Report.Keys + " keys, " + c.Report.KeysChanged + " permissions, " + c.Report.ValuesChanged +
                        " values, " + c.Report.KeysRenamed + " keys renamed.");

                // 2. files and folders
                job.Begin("Permissions of the files on " + root, 0);
                WalkFolder(job, c, root.TrimEnd('\\'), 0);
                c.Write("Files: " + c.Report.Files + " checked, " + c.Report.FilesChanged + " permissions changed, " + c.Report.Renamed + " renamed.");

                // 3. scheduled tasks hold the SID as text (UTF-16)
                job.Begin("Scheduled tasks", 0);
                string tasks = Path.Combine(root, @"Windows\System32\Tasks");
                if (Directory.Exists(tasks)) RewriteTaskFiles(c, tasks);
                c.Write("Task files changed: " + c.Report.TaskFiles + ". Problems: " + c.Report.Errors + ".");
            }
            return c.Report;
        }

        // ---------------------------------------------------------------- what to change

        private static List<string> HiveFiles(string root)
        {
            List<string> l = new List<string>();
            string cfg = Path.Combine(root, @"Windows\System32\config");
            foreach (string h in new string[] { "SAM", "SECURITY", "SYSTEM", "SOFTWARE", "DEFAULT" })
                if (File.Exists(Path.Combine(cfg, h))) l.Add(Path.Combine(cfg, h));
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> user = delegate(string profile)
            {
                if (!seen.Add(profile.TrimEnd('\\'))) return;
                string nt = Path.Combine(profile, "NTUSER.DAT"), cls = Path.Combine(profile, @"AppData\Local\Microsoft\Windows\UsrClass.dat");
                if (File.Exists(nt)) l.Add(nt);
                if (File.Exists(cls)) l.Add(cls);
            };
            string users = Path.Combine(root, "Users");
            if (Directory.Exists(users)) foreach (string d in Directory.GetDirectories(users)) user(d);
            string svc = Path.Combine(root, @"Windows\ServiceProfiles");
            if (Directory.Exists(svc)) foreach (string d in Directory.GetDirectories(svc)) user(d);
            return l;
        }

        private sealed class Ctx
        {
            public readonly byte[] OldBin, NewBin;          // 00 00 00 00 00 05 15 00 00 00 a b c  (any sub-authority count)
            public readonly byte[] OldW, NewW, OldA, NewA;  // "-21-a-b-c" as UTF-16 and ASCII
            public readonly string OldText, NewText;
            public Report Report;
            public string Skip;
            public StreamWriter LogWriter;
            public DateTime LastPhase = DateTime.MinValue;

            public Ctx(string oldSid, string newSid)
            {
                OldBin = BinTail(oldSid); NewBin = BinTail(newSid);
                OldText = oldSid.Substring(5); NewText = newSid.Substring(5);   // "-21-..." after "S-1-5"
                OldW = Encoding.Unicode.GetBytes(OldText); NewW = Encoding.Unicode.GetBytes(NewText);
                OldA = Encoding.ASCII.GetBytes(OldText); NewA = Encoding.ASCII.GetBytes(NewText);
            }

            // Replaces in place; true when something changed.
            public bool Fix(byte[] data)
            {
                if (data == null) return false;
                bool a = ReplaceAll(data, OldBin, NewBin), b = ReplaceAll(data, OldW, NewW), d = ReplaceAll(data, OldA, NewA);
                return a || b || d;
            }

            public string FixName(string name)
            {
                if (name == null || name.IndexOf(OldText, StringComparison.OrdinalIgnoreCase) < 0) return null;
                int i;
                while ((i = name.IndexOf(OldText, StringComparison.OrdinalIgnoreCase)) >= 0)
                    name = name.Substring(0, i) + NewText + name.Substring(i + OldText.Length);
                return name;
            }

            public void Write(string line) { if (LogWriter != null) LogWriter.WriteLine(DateTime.Now.ToString("HH:mm:ss ", CultureInfo.InvariantCulture) + line); }
            public void Error(string line) { Report.Errors++; if (Report.Errors <= 500) Write("PROBLEM " + line); }
        }

        // ---------------------------------------------------------------- registry walk

        private static void WalkKey(Job job, Ctx c, IntPtr h, string path, int depth)
        {
            if (depth > 200) { c.Error("Too deep, skipped: " + path); return; }
            c.Report.Keys++;
            if ((c.Report.Keys & 1023) == 0) job.Phase = "Registry: " + c.Report.Keys.ToString("N0") + " keys checked, " + (c.Report.ValuesChanged + c.Report.KeysChanged) + " changes";

            // security descriptor
            byte[] sd = GetKeySd(h, true) ?? GetKeySd(h, false);
            if (sd != null && c.Fix(sd))
            {
                int rc = RegSetKeySecurity(h, AllInfo, sd);
                if (rc != 0) rc = RegSetKeySecurity(h, NoSacl, sd);
                if (rc == 0) c.Report.KeysChanged++; else c.Error("permissions of " + path + " (error " + rc + ")");
            }

            // values
            List<KeyValuePair<string, KeyValuePair<int, byte[]>>> values = EnumValues(h);
            foreach (KeyValuePair<string, KeyValuePair<int, byte[]>> v in values)
            {
                byte[] data = v.Value.Value;
                bool changed = c.Fix(data);
                string newName = c.FixName(v.Key);
                if (!changed && newName == null) continue;
                int rc = RegSetValueExW(h, newName ?? v.Key, 0, v.Value.Key, data, data == null ? 0 : data.Length);
                if (rc == 0 && newName != null) rc = RegDeleteValueW(h, v.Key);
                if (rc == 0) c.Report.ValuesChanged++; else c.Error("value " + path + "\\" + v.Key + " (error " + rc + ")");
            }

            // subkeys, then rename the ones named after the SID
            foreach (string name in EnumKeys(h))
            {
                IntPtr sub;
                int rc = RegCreateKeyExW(h, name, 0, null, REG_OPTION_BACKUP_RESTORE | REG_OPTION_OPEN_LINK, KEY_ALL_ACCESS | ACCESS_SYSTEM_SECURITY, IntPtr.Zero, out sub, IntPtr.Zero);
                if (rc != 0) rc = RegCreateKeyExW(h, name, 0, null, REG_OPTION_BACKUP_RESTORE | REG_OPTION_OPEN_LINK, KEY_ALL_ACCESS, IntPtr.Zero, out sub, IntPtr.Zero);
                if (rc != 0) rc = RegCreateKeyExW(h, name, 0, null, REG_OPTION_BACKUP_RESTORE, KEY_ALL_ACCESS, IntPtr.Zero, out sub, IntPtr.Zero);
                if (rc != 0) { c.Error("open " + path + "\\" + name + " (error " + rc + ")"); continue; }
                try { WalkKey(job, c, sub, path + "\\" + name, depth + 1); }
                finally { RegCloseKey(sub); }
                string renamed = c.FixName(name);
                if (renamed != null)
                {
                    rc = RegRenameKey(h, name, renamed);
                    if (rc == 0) c.Report.KeysRenamed++; else c.Error("rename " + path + "\\" + name + " (error " + rc + ")");
                }
            }
        }

        private static byte[] GetKeySd(IntPtr h, bool withSacl)
        {
            int info = withSacl ? AllInfo : NoSacl, size = 0;
            RegGetKeySecurity(h, info, null, ref size);
            if (size <= 0) return null;
            byte[] sd = new byte[size];
            return RegGetKeySecurity(h, info, sd, ref size) == 0 ? sd : null;
        }

        private static List<string> EnumKeys(IntPtr h)
        {
            List<string> l = new List<string>();
            StringBuilder name = new StringBuilder(512);
            for (int i = 0; ; i++)
            {
                int len = name.Capacity;
                int rc = RegEnumKeyExW(h, i, name, ref len, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (rc != 0) break;   // 259 = no more items
                l.Add(name.ToString(0, len));
            }
            return l;
        }

        private static List<KeyValuePair<string, KeyValuePair<int, byte[]>>> EnumValues(IntPtr h)
        {
            List<KeyValuePair<string, KeyValuePair<int, byte[]>>> l = new List<KeyValuePair<string, KeyValuePair<int, byte[]>>>();
            StringBuilder name = new StringBuilder(16384);
            byte[] buf = new byte[64 * 1024];
            for (int i = 0; ; i++)
            {
                int nameLen = name.Capacity, type, size = buf.Length;
                int rc = RegEnumValueW(h, i, name, ref nameLen, IntPtr.Zero, out type, buf, ref size);
                if (rc == 234)   // ERROR_MORE_DATA: a bigger value
                {
                    buf = new byte[Math.Max(size, buf.Length * 2)];
                    nameLen = name.Capacity; size = buf.Length;
                    rc = RegEnumValueW(h, i, name, ref nameLen, IntPtr.Zero, out type, buf, ref size);
                }
                if (rc != 0) break;
                byte[] data = new byte[size];
                Buffer.BlockCopy(buf, 0, data, 0, size);
                l.Add(new KeyValuePair<string, KeyValuePair<int, byte[]>>(name.ToString(0, nameLen), new KeyValuePair<int, byte[]>(type, data)));
            }
            return l;
        }

        private static string LoadHive(string file, string name)
        {
            RegUnLoadKeyW(HKLM, name);   // left over from a crash
            int rc = RegLoadKeyW(HKLM, name, file);
            if (rc != 0) throw new IOException("RegLoadKey " + file + " failed (error " + rc + ").");
            return name;
        }

        private static void UnloadHive(string name)
        {
            for (int i = 0; i < 10; i++)
            {
                if (RegUnLoadKeyW(HKLM, name) == 0) return;
                GC.Collect(); Thread.Sleep(300);
            }
        }

        private static IntPtr OpenKey(IntPtr parent, string sub)
        {
            IntPtr h;
            int rc = RegCreateKeyExW(parent, sub, 0, null, REG_OPTION_BACKUP_RESTORE, KEY_ALL_ACCESS | ACCESS_SYSTEM_SECURITY, IntPtr.Zero, out h, IntPtr.Zero);
            if (rc != 0) rc = RegCreateKeyExW(parent, sub, 0, null, REG_OPTION_BACKUP_RESTORE, KEY_ALL_ACCESS, IntPtr.Zero, out h, IntPtr.Zero);
            if (rc != 0) throw new IOException("Could not open HKLM\\" + sub + " (error " + rc + ").");
            return h;
        }

        private static byte[] QueryValue(IntPtr h, string name)
        {
            int type, size = 0;
            if (RegQueryValueExW(h, name, IntPtr.Zero, out type, null, ref size) != 0 || size <= 0) return null;
            byte[] b = new byte[size];
            return RegQueryValueExW(h, name, IntPtr.Zero, out type, b, ref size) == 0 ? b : null;
        }

        // ---------------------------------------------------------------- file walk

        private static void WalkFolder(Job job, Ctx c, string dir, int depth)
        {
            if (depth > 120) return;
            FixFileSd(job, c, depth == 0 ? dir + "\\" : dir);   // "D:" alone would open the volume, not its root folder
            WIN32_FIND_DATA fd;
            IntPtr find = FindFirstFileW(LongPath(dir) + "\\*", out fd);
            if (find == INVALID) return;
            List<string> renames = new List<string>();
            try
            {
                do
                {
                    string n = fd.cFileName;
                    if (n == "." || n == "..") continue;
                    string full = dir + "\\" + n;
                    if (string.Equals(full, c.Skip, StringComparison.OrdinalIgnoreCase)) continue;
                    bool isDir = (fd.dwFileAttributes & 0x10) != 0, isLink = (fd.dwFileAttributes & 0x400) != 0;
                    if (isDir && !isLink) WalkFolder(job, c, full, depth + 1);
                    else FixFileSd(job, c, full);
                    if (c.FixName(n) != null) renames.Add(n);
                } while (FindNextFileW(find, out fd));
            }
            finally { FindClose(find); }
            foreach (string n in renames)
            {
                int err = Rename(dir + "\\" + n, c.FixName(n));
                if (err == 0) c.Report.Renamed++;
                else c.Error("rename " + dir + "\\" + n + " (error " + err + ")");
            }
        }

        private static void FixFileSd(Job job, Ctx c, string path)
        {
            c.Report.Files++;
            if ((c.Report.Files & 4095) == 0) job.Phase = "Files: " + c.Report.Files.ToString("N0") + " checked, " + c.Report.FilesChanged + " changed";
            bool sacl = true;
            IntPtr f = CreateFileW(LongPath(path), READ_CONTROL | WRITE_DAC | WRITE_OWNER | ACCESS_SYSTEM_SECURITY, 7, IntPtr.Zero, 3, BACKUP_SEMANTICS | OPEN_REPARSE_POINT, IntPtr.Zero);
            if (f == INVALID)
            {
                sacl = false;
                f = CreateFileW(LongPath(path), READ_CONTROL | WRITE_DAC | WRITE_OWNER, 7, IntPtr.Zero, 3, BACKUP_SEMANTICS | OPEN_REPARSE_POINT, IntPtr.Zero);
            }
            if (f == INVALID) { c.Error("open " + path + " (error " + Marshal.GetLastWin32Error() + ")"); return; }
            try
            {
                int info = sacl ? AllInfo : NoSacl, size;
                GetKernelObjectSecurity(f, info, null, 0, out size);
                if (size <= 0) return;
                byte[] sd = new byte[size];
                if (!GetKernelObjectSecurity(f, info, sd, size, out size)) return;
                if (!c.Fix(sd)) return;
                if (SetKernelObjectSecurity(f, info, sd)) c.Report.FilesChanged++;
                else c.Error("permissions of " + path + " (error " + Marshal.GetLastWin32Error() + ")");
            }
            finally { CloseHandle(f); }
        }

        // Renames a file or folder within its folder; a user's own folders (Protect, Crypto) may deny Administrators,
        // so this goes through a backup-semantics handle and a same-folder FileRenameInfo. 0 or a Win32 error.
        private static int Rename(string path, string newName)
        {
            if (MoveFileW(LongPath(path), LongPath(Path.Combine(Path.GetDirectoryName(path), newName)))) return 0;
            IntPtr f = CreateFileW(LongPath(path), DELETE | SYNCHRONIZE, 7, IntPtr.Zero, 3, BACKUP_SEMANTICS | OPEN_REPARSE_POINT, IntPtr.Zero);
            if (f == INVALID) return Marshal.GetLastWin32Error();
            try
            {
                // FILE_RENAME_INFO { DWORD Flags (padded to a pointer); HANDLE RootDirectory; DWORD FileNameLength; WCHAR FileName[] }
                byte[] name = Encoding.Unicode.GetBytes(newName);
                int nameAt = IntPtr.Size * 2 + 4;
                byte[] info = new byte[nameAt + name.Length + 2];
                Buffer.BlockCopy(BitConverter.GetBytes(name.Length), 0, info, IntPtr.Size * 2, 4);
                Buffer.BlockCopy(name, 0, info, nameAt, name.Length);
                return SetFileInformationByHandle(f, 3 /*FileRenameInfo*/, info, info.Length) ? 0 : Marshal.GetLastWin32Error();
            }
            finally { CloseHandle(f); }
        }

        private static void RewriteTaskFiles(Ctx c, string dir)
        {
            string[] files;
            try { files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories); }
            catch (Exception ex) { c.Error("task folder " + dir + ": " + ex.Message); return; }
            foreach (string f in files)
            {
                try
                {
                    byte[] b = File.ReadAllBytes(f);
                    if (!c.Fix(b)) continue;
                    File.WriteAllBytes(f, b);
                    c.Report.TaskFiles++;
                }
                catch (Exception ex) { c.Error("task file " + f + ": " + ex.Message); }
            }
        }

        // Copies a file the ACL may deny, through backup semantics.
        private static void BackupCopy(string src, string dst)
        {
            IntPtr f = CreateFileW(LongPath(src), GENERIC_READ, 7, IntPtr.Zero, 3, BACKUP_SEMANTICS, IntPtr.Zero);
            if (f == INVALID) throw new IOException("Could not read " + src + " to back it up (error " + Marshal.GetLastWin32Error() + ").");
            using (FileStream s = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(f, true), FileAccess.Read))
            using (FileStream d = File.Create(dst))
                s.CopyTo(d);
        }

        // ---------------------------------------------------------------- helpers

        private static readonly byte[] Authority21 = { 0, 0, 0, 0, 0, 5, 0x15, 0, 0, 0 };

        private static uint[] SubAuthorities(string sid)
        {
            string[] p = (sid ?? "").Trim().Split('-');
            if (p.Length != 7 || p[0] != "S" || p[1] != "1" || p[2] != "5" || p[3] != "21") throw new ArgumentException("Not a machine SID: " + sid);
            uint[] r = new uint[3];
            for (int i = 0; i < 3; i++)
                if (!uint.TryParse(p[4 + i], NumberStyles.None, CultureInfo.InvariantCulture, out r[i])) throw new ArgumentException("Not a machine SID: " + sid);
            return r;
        }

        private static byte[] BinTail(string sid)
        {
            uint[] s = SubAuthorities(sid);
            byte[] b = new byte[Authority21.Length + 12];
            Buffer.BlockCopy(Authority21, 0, b, 0, Authority21.Length);
            for (int i = 0; i < 3; i++) Buffer.BlockCopy(BitConverter.GetBytes(s[i]), 0, b, Authority21.Length + i * 4, 4);
            return b;
        }

        private static string SidText(byte[] v, int at)
        {
            return "S-1-5-21-" + BitConverter.ToUInt32(v, at).ToString(CultureInfo.InvariantCulture) + "-" +
                   BitConverter.ToUInt32(v, at + 4).ToString(CultureInfo.InvariantCulture) + "-" +
                   BitConverter.ToUInt32(v, at + 8).ToString(CultureInfo.InvariantCulture);
        }

        private static bool Match(byte[] data, int at, byte[] find)
        {
            if (at < 0 || at + find.Length > data.Length) return false;
            for (int j = 0; j < find.Length; j++) if (data[at + j] != find[j]) return false;
            return true;
        }

        // Same-length, in-place replace; true when anything was replaced.
        internal static bool ReplaceAll(byte[] data, byte[] find, byte[] repl)
        {
            bool any = false;
            for (int i = 0; i + find.Length <= data.Length; i++)
            {
                if (data[i] != find[0] || !Match(data, i, find)) continue;
                Buffer.BlockCopy(repl, 0, data, i, repl.Length);
                i += find.Length - 1;
                any = true;
            }
            return any;
        }

        private static bool IsHibernated(string root)
        {
            string hib = Path.Combine(root, "hiberfil.sys");
            if (!File.Exists(hib)) return false;
            try
            {
                byte[] b = new byte[4];
                IntPtr f = CreateFileW(LongPath(hib), GENERIC_READ, 7, IntPtr.Zero, 3, BACKUP_SEMANTICS, IntPtr.Zero);
                if (f == INVALID) return false;
                using (FileStream s = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(f, true), FileAccess.Read))
                    if (s.Read(b, 0, 4) < 4) return false;
                string sig = Encoding.ASCII.GetString(b).ToUpperInvariant();
                return sig == "HIBR" || sig == "WAKE" || sig == "RSTR";
            }
            catch (Exception) { return false; }
        }

        private static string LongPath(string p) { return p.StartsWith(@"\\?\") ? p : @"\\?\" + p; }

        private static void EnablePrivileges()
        {
            IntPtr token;
            if (!OpenProcessToken(System.Diagnostics.Process.GetCurrentProcess().Handle, 0x28, out token)) return;
            try
            {
                foreach (string p in new string[] { "SeBackupPrivilege", "SeRestorePrivilege", "SeTakeOwnershipPrivilege", "SeSecurityPrivilege" })
                {
                    long luid;
                    if (!LookupPrivilegeValueW(null, p, out luid)) continue;
                    TokenPriv tp = new TokenPriv(); tp.Count = 1; tp.Luid = luid; tp.Attr = 2;
                    AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                }
            }
            finally { CloseHandle(token); }
        }

        // ---------------------------------------------------------------- Win32

        private static readonly IntPtr HKLM = new IntPtr(unchecked((int)0x80000002));
        private static readonly IntPtr INVALID = new IntPtr(-1);
        private const int REG_OPTION_BACKUP_RESTORE = 0x4, REG_OPTION_OPEN_LINK = 0x8;
        private const int KEY_ALL_ACCESS = 0xF003F, ACCESS_SYSTEM_SECURITY = 0x01000000;
        private const int AllInfo = 0xF /*OWNER|GROUP|DACL|SACL*/, NoSacl = 0x7;
        private const uint READ_CONTROL = 0x20000, WRITE_DAC = 0x40000, WRITE_OWNER = 0x80000, GENERIC_READ = 0x80000000;
        private const uint DELETE = 0x10000, SYNCHRONIZE = 0x100000;
        private const uint BACKUP_SEMANTICS = 0x02000000, OPEN_REPARSE_POINT = 0x00200000;

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct TokenPriv { public int Count; public long Luid; public int Attr; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WIN32_FIND_DATA
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime, ftLastAccessTime, ftLastWriteTime;
            public uint nFileSizeHigh, nFileSizeLow, dwReserved0, dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
        }

        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool LookupPrivilegeValueW(string host, string name, out long luid);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPriv state, int len, IntPtr prev, IntPtr retLen);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegLoadKeyW(IntPtr hKey, string subKey, string file);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegUnLoadKeyW(IntPtr hKey, string subKey);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegCreateKeyExW(IntPtr hKey, string subKey, int reserved, string cls, int options, int sam, IntPtr sec, out IntPtr result, IntPtr disposition);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegEnumKeyExW(IntPtr hKey, int index, StringBuilder name, ref int nameLen, IntPtr reserved, IntPtr cls, IntPtr clsLen, IntPtr lastWrite);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegEnumValueW(IntPtr hKey, int index, StringBuilder name, ref int nameLen, IntPtr reserved, out int type, byte[] data, ref int dataLen);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegQueryValueExW(IntPtr hKey, string name, IntPtr reserved, out int type, byte[] data, ref int dataLen);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegSetValueExW(IntPtr hKey, string name, int reserved, int type, byte[] data, int len);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegDeleteValueW(IntPtr hKey, string name);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegRenameKey(IntPtr hKey, string oldName, string newName);
        [DllImport("advapi32.dll")] private static extern int RegGetKeySecurity(IntPtr hKey, int info, byte[] sd, ref int size);
        [DllImport("advapi32.dll")] private static extern int RegSetKeySecurity(IntPtr hKey, int info, byte[] sd);
        [DllImport("advapi32.dll")] private static extern int RegCloseKey(IntPtr hKey);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetKernelObjectSecurity(IntPtr h, int info, byte[] sd, int len, out int needed);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool SetKernelObjectSecurity(IntPtr h, int info, byte[] sd);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr FindFirstFileW(string name, out WIN32_FIND_DATA data);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool FindNextFileW(IntPtr h, out WIN32_FIND_DATA data);
        [DllImport("kernel32.dll")] private static extern bool FindClose(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetFileInformationByHandle(IntPtr h, int infoClass, byte[] info, int size);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool MoveFileW(string from, string to);
    }
}

namespace DriveCloner
{
    using System.Drawing;
    using System.Windows.Forms;

    internal sealed class SidChangeForm : Form
    {
        private readonly CheckBox chkSure = new FluentCheck();
        private readonly FluentButton ok = new FluentButton();
        public string NewSid;     // set when the user confirms
        public bool Undo;

        public SidChangeForm(string root, string current, string proposed, string[] last)
        {
            Text = "New machine SID: the Windows on " + root;
            Font = new Font(Theme.FontName, Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(560, 350);

            Label what = new Label();
            what.Text = "Gives this Windows its own machine SID, so copies of one PC no longer clash on a network " +
                        "(since the 2025 updates, PCs with the same SID cannot sign in to each other). No Sysprep: programs, " +
                        "settings, accounts, the computer name and the domain stay as they are.";
            what.SetBounds(14, 12, 532, 52);

            Label l1 = new Label(); l1.Text = "Now:"; l1.SetBounds(14, 74, 60, 20);
            TextBox t1 = new TextBox(); t1.ReadOnly = true; t1.Text = current; t1.SetBounds(80, 71, 380, 23);
            Label l2 = new Label(); l2.Text = "New:"; l2.SetBounds(14, 104, 60, 20);
            TextBox t2 = new TextBox(); t2.Text = proposed; t2.SetBounds(80, 101, 380, 23);
            Button rnd = new FluentButton(); rnd.Text = "Random"; rnd.SetBounds(468, 99, 78, 27);
            rnd.Click += delegate { t2.Text = SidChanger.NewSid(current); };
            Label tip = new Label(); tip.Text = "Random, or type one with as many digits as now."; tip.ForeColor = Theme.Sub; tip.SetBounds(80, 126, 466, 18);

            Label lost = new Label();
            lost.Text = "Microsoft does not support changing a SID this way (only Sysprep). What each user loses:\r\n" +
                        "  - saved passwords in Credential Manager, browser logins and cookies, EFS-encrypted files\r\n" +
                        "  - the Windows Hello PIN / fingerprint (set it up again; the password still works)\r\n" +
                        "Store apps may need a repair. Every file's permissions are rewritten, which takes several minutes.\r\n\r\n" +
                        "The registry is copied to " + root + SidChanger.BackupFolder + " first, and \"Undo\" changes the SID back.";
            lost.ForeColor = Theme.Warn;
            lost.SetBounds(14, 148, 532, 106);

            chkSure.Text = "I understand: users lose saved passwords and their PIN.";
            chkSure.SetBounds(14, 266, 532, 22);
            chkSure.CheckedChanged += delegate { ok.Enabled = chkSure.Checked; };

            ok.Text = "Change SID"; ok.Primary = true; ok.Enabled = false; ok.DialogResult = DialogResult.OK; ok.SetBounds(360, 304, 112, 32);
            ok.Click += delegate
            {
                string want = t2.Text.Trim().ToUpperInvariant();
                string why = !SidChanger.IsMachineSid(want) ? "That is not a machine SID (S-1-5-21-number-number-number)." :
                             want.Length != current.Length ? "The new SID must have as many digits as the current one (" + (current.Length - 9) + " digits and dashes after S-1-5-21-)." :
                             string.Equals(want, current, StringComparison.OrdinalIgnoreCase) ? "That is the SID it already has." : null;
                if (why != null) { MessageBox.Show(this, why, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); DialogResult = DialogResult.None; return; }
                NewSid = want;
            };
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(480, 304, 66, 32);
            Controls.AddRange(new Control[] { what, l1, t1, l2, t2, rnd, tip, lost, chkSure, ok, cancel });

            if (last != null && string.Equals(last[1], current, StringComparison.OrdinalIgnoreCase))
            {
                Button undo = new FluentButton();
                undo.Text = "Undo: back to " + last[0];
                undo.SetBounds(14, 304, 330, 32);
                undo.DialogResult = DialogResult.OK;
                undo.Click += delegate { NewSid = last[0]; Undo = true; };
                Controls.Add(undo);
            }
            AcceptButton = ok; CancelButton = cancel;
            ActiveControl = chkSure;
            Ui.Fit(this);
        }
    }
}
