using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

// Scheduled backups.
//
//   BackupPlan     one saved schedule: which drive, what kind of backup, where to, how often, how many to keep.
//   BackupPlans    loads / saves plans (%ProgramData%\DriveCloner\Schedules\*.plan; in WinPE also the PC's own Windows).
//   TaskSched      registers a plan with the Windows Task Scheduler (schtasks.exe + task XML), runs as SYSTEM.
//   PlanRunner     runs a plan once: finds the drive by serial number, finds the backup drive by volume serial
//                  (drive letters change, above all between Windows and the rescue USB), calls the normal backup code
//                  in MainForm, then deletes the oldest backups beyond "keep".
//   Cli            DriveCloner.exe /schedule "<plan>"  and  DriveCloner.exe /backup /disk:.. /to:..  (no window).
//   ScheduleView / ScheduleForm   the "Scheduled backups" page and its New / Edit dialog.
//
// The scheduler layer is thin on purpose: the backup itself is exactly what the "Back up a drive" page does.

namespace DriveCloner
{
    internal sealed class BackupPlan
    {
        public string Id = "";                 // file name stem; also the task name
        public string Name = "";
        public bool Wim;                       // false = exact image (.vhd / .img), true = one partition as .wim
        public string DiskSerial = "", DiskName = "";
        public long DiskSize;
        public int DiskNumber = -1;
        public long PartOffset = -1;           // .wim: which partition (by its offset on the disk, not its letter)
        public string PartLabel = "";
        public string Folder = "";
        public string FolderSerial = "";       // volume serial of the backup drive, to find it under another letter
        public string FolderLabel = "";
        public string ShareUser = "", SharePass = "";   // SharePass is DPAPI (machine scope) protected, base64
        public bool Verify = true, SkipBad, Small;
        public int Keep = 3;                   // 0 = keep all
        public string Every = "weekly";        // daily | weekly | monthly
        public int Day = 1;                    // weekly: 0 = Sunday .. 6; monthly: 1 .. 28
        public int Hour = 2, Minute = 0;
        public bool Wake = true, CatchUp = true;

        // last run (written by the run itself)
        public DateTime LastRun = DateTime.MinValue;
        public string LastResult = "", LastMessage = "", LastFile = "";

        public string SourcePath;              // where it was loaded from (not saved)
        public bool Foreign;                   // loaded from another Windows (WinPE): run only, never edited

        public bool IsShare { get { return Folder.StartsWith("\\\\"); } }

        public string WhenText
        {
            get
            {
                string time = Hour.ToString("00", CultureInfo.InvariantCulture) + ":" + Minute.ToString("00", CultureInfo.InvariantCulture);
                if (Every == "daily") return "Every day at " + time;
                if (Every == "monthly") return "Monthly on the " + Ordinal(Day) + " at " + time;
                return "Every " + CultureInfo.InvariantCulture.DateTimeFormat.DayNames[Math.Max(0, Math.Min(6, Day))] + " at " + time;
            }
        }

        public string WhatText
        {
            get
            {
                string disk = DiskName.Length > 0 ? DiskName : "disk " + DiskNumber;
                return (Wim ? "Partition " + (PartLabel.Length > 0 ? PartLabel : "") + " of " + disk + " (.wim)" : disk + " (exact copy)");
            }
        }

        public static string Ordinal(int n)
        {
            string s = n.ToString(CultureInfo.InvariantCulture);
            if (n % 100 >= 11 && n % 100 <= 13) return s + "th";
            switch (n % 10) { case 1: return s + "st"; case 2: return s + "nd"; case 3: return s + "rd"; default: return s + "th"; }
        }

        // The next time it is due, from now (local time).
        public DateTime NextRun(DateTime now)
        {
            DateTime at = new DateTime(now.Year, now.Month, now.Day, Hour, Minute, 0);
            if (Every == "daily") return at > now ? at : at.AddDays(1);
            if (Every == "monthly")
            {
                DateTime m = new DateTime(now.Year, now.Month, Math.Max(1, Math.Min(28, Day)), Hour, Minute, 0);
                return m > now ? m : m.AddMonths(1);
            }
            for (int i = 0; i < 8; i++)
            {
                DateTime d = at.AddDays(i);
                if ((int)d.DayOfWeek == Day && d > now) return d;
            }
            return at.AddDays(7);
        }

        // ---- file format: key=value lines, UTF-8 ----
        public string Serialize()
        {
            StringBuilder sb = new StringBuilder("# DriveCloner scheduled backup. Edit it in DriveCloner, not by hand.\r\n");
            Action<string, string> W = delegate(string k, string v) { sb.Append(k).Append('=').Append((v ?? "").Replace("\r", " ").Replace("\n", " ")).Append("\r\n"); };
            CultureInfo ci = CultureInfo.InvariantCulture;
            W("Name", Name); W("Kind", Wim ? "wim" : "image");
            W("DiskSerial", DiskSerial); W("DiskName", DiskName); W("DiskSize", DiskSize.ToString(ci)); W("DiskNumber", DiskNumber.ToString(ci));
            W("PartOffset", PartOffset.ToString(ci)); W("PartLabel", PartLabel);
            W("Folder", Folder); W("FolderSerial", FolderSerial); W("FolderLabel", FolderLabel);
            W("ShareUser", ShareUser); W("SharePass", SharePass);
            W("Verify", Verify ? "1" : "0"); W("SkipBad", SkipBad ? "1" : "0"); W("Small", Small ? "1" : "0");
            W("Keep", Keep.ToString(ci)); W("Every", Every); W("Day", Day.ToString(ci));
            W("Hour", Hour.ToString(ci)); W("Minute", Minute.ToString(ci)); W("Wake", Wake ? "1" : "0"); W("CatchUp", CatchUp ? "1" : "0");
            W("LastRun", LastRun == DateTime.MinValue ? "" : LastRun.ToString("yyyy-MM-dd HH:mm:ss", ci));
            W("LastResult", LastResult); W("LastMessage", LastMessage); W("LastFile", LastFile);
            return sb.ToString();
        }

        public static BackupPlan Parse(string id, string text)
        {
            Dictionary<string, string> v = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0 || line[0] == '#') continue;
                int eq = line.IndexOf('=');
                if (eq > 0) v[line.Substring(0, eq).Trim()] = line.Substring(eq + 1);
            }
            Func<string, string> S = delegate(string k) { string r; return v.TryGetValue(k, out r) ? r : ""; };
            Func<string, long, long> L = delegate(string k, long def)
            {
                long r; return long.TryParse(S(k), NumberStyles.Integer, CultureInfo.InvariantCulture, out r) ? r : def;
            };
            Func<string, bool, bool> B = delegate(string k, bool def) { string r = S(k); return r.Length == 0 ? def : r == "1"; };
            BackupPlan p = new BackupPlan();
            p.Id = id;
            p.Name = S("Name").Length > 0 ? S("Name") : id;
            p.Wim = S("Kind") == "wim";
            p.DiskSerial = S("DiskSerial"); p.DiskName = S("DiskName"); p.DiskSize = L("DiskSize", 0); p.DiskNumber = (int)L("DiskNumber", -1);
            p.PartOffset = L("PartOffset", -1); p.PartLabel = S("PartLabel");
            p.Folder = S("Folder"); p.FolderSerial = S("FolderSerial"); p.FolderLabel = S("FolderLabel");
            p.ShareUser = S("ShareUser"); p.SharePass = S("SharePass");
            p.Verify = B("Verify", true); p.SkipBad = B("SkipBad", false); p.Small = B("Small", false);
            p.Keep = (int)Math.Max(0, Math.Min(999, L("Keep", 3)));
            p.Every = S("Every") == "daily" || S("Every") == "monthly" ? S("Every") : "weekly";
            p.Day = (int)L("Day", 1); p.Hour = (int)Math.Max(0, Math.Min(23, L("Hour", 2))); p.Minute = (int)Math.Max(0, Math.Min(59, L("Minute", 0)));
            p.Wake = B("Wake", true); p.CatchUp = B("CatchUp", true);
            DateTime t;
            if (DateTime.TryParseExact(S("LastRun"), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) p.LastRun = t;
            p.LastResult = S("LastResult"); p.LastMessage = S("LastMessage"); p.LastFile = S("LastFile");
            return p;
        }
    }

    internal static class BackupPlans
    {
        // %ProgramData%\DriveCloner - shared by the window (an admin) and the scheduled task (SYSTEM).
        public static string Home
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DriveCloner"); }
        }

        public static string Folder { get { return Path.Combine(Home, "Schedules"); } }

        public static string SafeId(string name)
        {
            string s = Regex.Replace(name ?? "", "[^A-Za-z0-9]+", "-").Trim('-');
            if (s.Length > 40) s = s.Substring(0, 40).Trim('-');
            return s.Length > 0 ? s : "backup";
        }

        // This Windows' plans; in the rescue USB also the plans of every Windows found on the PC's drives.
        public static List<BackupPlan> LoadAll()
        {
            List<BackupPlan> all = new List<BackupPlan>();
            ReadFolder(all, Folder, false);
            if (SafeIsWinPe())
            {
                foreach (DriveInfo di in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (di.DriveType != DriveType.Fixed && di.DriveType != DriveType.Removable) continue;
                        if (!di.IsReady || char.ToUpperInvariant(di.Name[0]) == 'X') continue;
                        ReadFolder(all, Path.Combine(di.Name, @"ProgramData\DriveCloner\Schedules"), true);
                    }
                    catch (Exception) { }
                }
            }
            all.Sort(delegate(BackupPlan a, BackupPlan b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
            return all;
        }

        private static void ReadFolder(List<BackupPlan> into, string folder, bool foreign)
        {
            try
            {
                if (!Directory.Exists(folder)) return;
                foreach (string f in Directory.GetFiles(folder, "*.plan"))
                {
                    try
                    {
                        BackupPlan p = BackupPlan.Parse(Path.GetFileNameWithoutExtension(f), File.ReadAllText(f, Encoding.UTF8));
                        p.SourcePath = f; p.Foreign = foreign;
                        into.Add(p);
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        public static BackupPlan Find(string idOrName)
        {
            foreach (BackupPlan p in LoadAll())
                if (string.Equals(p.Id, idOrName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p.Name, idOrName, StringComparison.OrdinalIgnoreCase)) return p;
            return null;
        }

        public static void Save(BackupPlan p)
        {
            string path = p.SourcePath;
            if (string.IsNullOrEmpty(path))
            {
                Secure.EnsureFolders();
                path = Path.Combine(Folder, p.Id + ".plan");
            }
            File.WriteAllText(path, p.Serialize(), Encoding.UTF8);
            p.SourcePath = path;
        }

        public static string UniqueId(string name)
        {
            string id = SafeId(name), tryId = id;
            for (int i = 2; File.Exists(Path.Combine(Folder, tryId + ".plan")); i++) tryId = id + "-" + i.ToString(CultureInfo.InvariantCulture);
            return tryId;
        }

        public static void Delete(BackupPlan p)
        {
            if (!string.IsNullOrEmpty(p.SourcePath)) File.Delete(p.SourcePath);
        }

        // Records the outcome of a run in the plan file (best effort - a run must never fail because of this).
        public static void Record(BackupPlan p, string result, string message, string file)
        {
            try
            {
                if (string.IsNullOrEmpty(p.SourcePath) || !File.Exists(p.SourcePath)) return;
                BackupPlan fresh = BackupPlan.Parse(p.Id, File.ReadAllText(p.SourcePath, Encoding.UTF8));
                fresh.SourcePath = p.SourcePath;
                fresh.LastRun = DateTime.Now; fresh.LastResult = result;
                fresh.LastMessage = (message ?? "").Split('\r')[0]; if (fresh.LastMessage.Length > 300) fresh.LastMessage = fresh.LastMessage.Substring(0, 300);
                fresh.LastFile = file ?? "";
                Save(fresh);
                p.LastRun = fresh.LastRun; p.LastResult = result; p.LastMessage = fresh.LastMessage; p.LastFile = fresh.LastFile;
            }
            catch (Exception) { }
        }

        public static bool SafeIsWinPe()
        {
            try { return WinPeBuilder.IsWinPe(); } catch (Exception) { return false; }
        }
    }

    // The scheduled task runs as SYSTEM, so what it runs and what it reads must not be changeable by ordinary users:
    // %ProgramData%\DriveCloner gets SYSTEM + Administrators full control, Users read-only, and the Schedules folder
    // (which holds network share passwords) is SYSTEM + Administrators only.
    internal static class Secure
    {
        public static void EnsureFolders()
        {
            Directory.CreateDirectory(BackupPlans.Home);
            Directory.CreateDirectory(BackupPlans.Folder);
            Lock(BackupPlans.Home, true);
            Lock(BackupPlans.Folder, false);
        }

        private static void Lock(string dir, bool usersMayRead)
        {
            try
            {
                DirectorySecurity ds = new DirectorySecurity();
                ds.SetAccessRuleProtection(true, false);
                InheritanceFlags inh = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    FileSystemRights.FullControl, inh, PropagationFlags.None, AccessControlType.Allow));
                ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    FileSystemRights.FullControl, inh, PropagationFlags.None, AccessControlType.Allow));
                if (usersMayRead)
                    ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                        FileSystemRights.ReadAndExecute, inh, PropagationFlags.None, AccessControlType.Allow));
                Directory.SetAccessControl(dir, ds);
            }
            catch (Exception) { }
            try
            {
                DirectorySecurity owner = new DirectorySecurity();
                owner.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
                Directory.SetAccessControl(dir, owner);
            }
            catch (Exception) { }
        }

        // ---- DPAPI, machine scope: the scheduled task (SYSTEM) must be able to read the share password back ----
        [StructLayout(LayoutKind.Sequential)]
        private struct Blob { public int cbData; public IntPtr pbData; }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref Blob dataIn, string description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, ref Blob dataOut);
        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(ref Blob dataIn, IntPtr description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, ref Blob dataOut);
        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr mem);

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DriveCloner.Schedule.v1");

        private static Blob Make(byte[] b)
        {
            Blob d = new Blob(); d.cbData = b.Length; d.pbData = Marshal.AllocHGlobal(Math.Max(1, b.Length));
            Marshal.Copy(b, 0, d.pbData, b.Length); return d;
        }

        private static byte[] Crypt(byte[] input, bool protect)
        {
            Blob inB = Make(input), ent = Make(Entropy), outB = new Blob();
            try
            {
                const int UI_FORBIDDEN = 0x1, LOCAL_MACHINE = 0x4;
                bool ok = protect
                    ? CryptProtectData(ref inB, "DriveCloner schedule", ref ent, IntPtr.Zero, IntPtr.Zero, UI_FORBIDDEN | LOCAL_MACHINE, ref outB)
                    : CryptUnprotectData(ref inB, IntPtr.Zero, ref ent, IntPtr.Zero, IntPtr.Zero, UI_FORBIDDEN, ref outB);
                if (!ok || outB.pbData == IntPtr.Zero) return null;
                byte[] r = new byte[outB.cbData]; Marshal.Copy(outB.pbData, r, 0, outB.cbData); return r;
            }
            finally
            {
                Marshal.FreeHGlobal(inB.pbData); Marshal.FreeHGlobal(ent.pbData);
                if (outB.pbData != IntPtr.Zero) LocalFree(outB.pbData);
            }
        }

        public static string Protect(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            try { byte[] r = Crypt(Encoding.UTF8.GetBytes(s), true); return r == null ? "" : Convert.ToBase64String(r); }
            catch (Exception) { return ""; }
        }

        // null when it cannot be decrypted (another PC, or the rescue USB).
        public static string Unprotect(string b64)
        {
            if (string.IsNullOrEmpty(b64)) return "";
            try { byte[] r = Crypt(Convert.FromBase64String(b64), false); return r == null ? null : Encoding.UTF8.GetString(r); }
            catch (Exception) { return null; }
        }

        // ---- volume serial numbers, to find the backup drive when its letter changed ----
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumeInformation(string root, StringBuilder name, int nameSize, out uint serial,
            out uint maxComponent, out uint flags, StringBuilder fs, int fsSize);

        public static string VolumeSerial(string root)
        {
            try
            {
                uint serial, max, flags;
                if (GetVolumeInformation(root, new StringBuilder(261), 261, out serial, out max, out flags, new StringBuilder(261), 261))
                    return serial.ToString("X8", CultureInfo.InvariantCulture);
            }
            catch (Exception) { }
            return "";
        }
    }

    internal static class TaskSched
    {
        private static string Schtasks { get { return Path.Combine(Environment.SystemDirectory, "schtasks.exe"); } }

        // Task Scheduler is not part of WinPE.
        public static bool Available { get { return !BackupPlans.SafeIsWinPe() && File.Exists(Schtasks); } }

        public static string TaskName(BackupPlan p) { return "\\DriveCloner\\Backup - " + p.Id; }

        // The copy of DriveCloner.exe the task runs, so the schedule keeps working if the downloaded file is moved.
        public static string ExePath { get { return Path.Combine(BackupPlans.Home, "DriveCloner.exe"); } }

        public static void InstallExe()
        {
            Secure.EnsureFolders();
            string me = Path.GetFullPath(Application.ExecutablePath);
            if (string.Equals(me, Path.GetFullPath(ExePath), StringComparison.OrdinalIgnoreCase)) return;
            // Delete first rather than overwrite, so the new file is created (and owned) by us inside the locked folder.
            try { if (File.Exists(ExePath)) File.Delete(ExePath); }
            catch (Exception) { return; }   // in use by a running backup: the copy there is still good
            File.Copy(me, ExePath, false);
        }

        public static string BuildXml(BackupPlan p)
        {
            DateTime start = DateTime.Today.AddHours(p.Hour).AddMinutes(p.Minute);
            StringBuilder trig = new StringBuilder();
            trig.Append("      <StartBoundary>").Append(start.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)).Append("</StartBoundary>\r\n");
            trig.Append("      <Enabled>true</Enabled>\r\n");
            if (p.Every == "daily")
                trig.Append("      <ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>\r\n");
            else if (p.Every == "monthly")
            {
                trig.Append("      <ScheduleByMonth><DaysOfMonth><Day>").Append(Math.Max(1, Math.Min(28, p.Day)).ToString(CultureInfo.InvariantCulture))
                    .Append("</Day></DaysOfMonth><Months>");
                foreach (string m in CultureInfo.InvariantCulture.DateTimeFormat.MonthNames) if (m.Length > 0) trig.Append('<').Append(m).Append(" />");
                trig.Append("</Months></ScheduleByMonth>\r\n");
            }
            else
                trig.Append("      <ScheduleByWeek><DaysOfWeek><").Append(CultureInfo.InvariantCulture.DateTimeFormat.DayNames[Math.Max(0, Math.Min(6, p.Day))])
                    .Append(" /></DaysOfWeek><WeeksInterval>1</WeeksInterval></ScheduleByWeek>\r\n");

            string exe = SecurityElement.Escape(ExePath);
            return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                "  <RegistrationInfo>\r\n    <Author>DriveCloner</Author>\r\n" +
                "    <Description>" + SecurityElement.Escape("DriveCloner scheduled backup \"" + p.Name + "\": " + p.WhatText + " to " + p.Folder) + "</Description>\r\n" +
                "  </RegistrationInfo>\r\n" +
                "  <Triggers>\r\n    <CalendarTrigger>\r\n" + trig + "    </CalendarTrigger>\r\n  </Triggers>\r\n" +
                "  <Principals>\r\n    <Principal id=\"Author\">\r\n      <UserId>S-1-5-18</UserId>\r\n      <RunLevel>HighestAvailable</RunLevel>\r\n" +
                "    </Principal>\r\n  </Principals>\r\n" +
                "  <Settings>\r\n" +
                "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                "    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
                "    <StartWhenAvailable>" + (p.CatchUp ? "true" : "false") + "</StartWhenAvailable>\r\n" +
                "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
                "    <IdleSettings>\r\n      <StopOnIdleEnd>false</StopOnIdleEnd>\r\n      <RestartOnIdle>false</RestartOnIdle>\r\n    </IdleSettings>\r\n" +
                "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
                "    <Enabled>true</Enabled>\r\n" +
                "    <Hidden>false</Hidden>\r\n" +
                "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
                "    <WakeToRun>" + (p.Wake ? "true" : "false") + "</WakeToRun>\r\n" +
                "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
                "    <Priority>7</Priority>\r\n" +
                "  </Settings>\r\n" +
                "  <Actions Context=\"Author\">\r\n    <Exec>\r\n" +
                "      <Command>" + exe + "</Command>\r\n" +
                "      <Arguments>" + SecurityElement.Escape("/schedule \"" + p.Id + "\"") + "</Arguments>\r\n" +
                "      <WorkingDirectory>" + SecurityElement.Escape(BackupPlans.Home) + "</WorkingDirectory>\r\n" +
                "    </Exec>\r\n  </Actions>\r\n</Task>\r\n";
        }

        // Creates or replaces the task. Throws with schtasks' own message on failure.
        public static void Register(BackupPlan p)
        {
            InstallExe();
            string xml = Path.Combine(Path.GetTempPath(), "DriveCloner-task-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                File.WriteAllText(xml, BuildXml(p), Encoding.Unicode);
                StringBuilder o = new StringBuilder();
                int rc = Proc.Run(Schtasks, "/Create /TN \"" + TaskName(p) + "\" /XML \"" + xml + "\" /F", null, null, o);
                if (rc != 0) throw new IOException("Windows Task Scheduler refused the schedule (schtasks code " + rc + "): " + Proc.Tail(o, 4).Trim());
            }
            finally { try { File.Delete(xml); } catch (Exception) { } }
        }

        public static void Remove(BackupPlan p)
        {
            try { Proc.Run(Schtasks, "/Delete /TN \"" + TaskName(p) + "\" /F", null, null, new StringBuilder()); } catch (Exception) { }
        }

        public static bool Exists(BackupPlan p)
        {
            try { return Proc.Run(Schtasks, "/Query /TN \"" + TaskName(p) + "\"", null, null, new StringBuilder()) == 0; }
            catch (Exception) { return false; }
        }
    }

    internal static class PlanRunner
    {
        // File names start with this, then " yyyy-MM-dd HHmm.ext". The id stays the same when the schedule is renamed.
        private static string Stem(BackupPlan p) { return p.Id.Length > 0 ? p.Id : BackupPlans.SafeId(p.Name); }

        public static DiskInfo FindDisk(BackupPlan p)
        {
            List<DiskInfo> disks = Inventory.List();
            string serial = (p.DiskSerial ?? "").Trim();
            DiskInfo hit = null; int count = 0;
            if (serial.Length > 0)
            {
                foreach (DiskInfo d in disks)
                    if (string.Equals(d.Serial.Trim(), serial, StringComparison.OrdinalIgnoreCase) && (p.DiskSize <= 0 || d.Size == p.DiskSize)) { hit = d; count++; }
                if (count == 1) return hit;
                if (count > 1) return null;
            }
            // No serial (some USB enclosures report none): model + size must match exactly one drive.
            count = 0;
            foreach (DiskInfo d in disks)
                if (d.Name == p.DiskName && d.Size == p.DiskSize && (serial.Length == 0 || d.Serial.Trim().Length == 0)) { hit = d; count++; }
            return count == 1 ? hit : null;
        }

        public static PartInfo FindPart(DiskInfo d, BackupPlan p)
        {
            foreach (PartInfo part in d.Parts) if (part.Offset == p.PartOffset) return part;
            return null;
        }

        // Returns the folder to write to (the letter may differ from when the plan was made), or throws.
        private static string ResolveFolder(Job job, BackupPlan p)
        {
            string folder = p.Folder;
            if (p.IsShare || p.FolderSerial.Length == 0) return folder;
            string root = Path.GetPathRoot(folder);
            if (Secure.VolumeSerial(root) == p.FolderSerial) return folder;
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady || di.DriveType == DriveType.Network || di.DriveType == DriveType.CDRom) continue;
                    if (Secure.VolumeSerial(di.Name) != p.FolderSerial) continue;
                    string moved = Path.Combine(di.Name, folder.Substring(root.Length));
                    job.Log("The backup drive" + (p.FolderLabel.Length > 0 ? " (" + p.FolderLabel + ")" : "") + " is " + di.Name.TrimEnd('\\') +
                            " now (it was " + root.TrimEnd('\\') + ") - saving to " + moved + ".");
                    return moved;
                }
                catch (Exception) { }
            }
            throw new IOException("The backup drive " + (p.FolderLabel.Length > 0 ? "\"" + p.FolderLabel + "\" " : "") + "(" + root.TrimEnd('\\') +
                                  " when the schedule was made) is not connected. Plug it in, or edit the schedule to save somewhere else.");
        }

        private static string ShareRoot(string unc)
        {
            string[] parts = unc.TrimStart('\\').Split('\\');
            return parts.Length >= 2 ? "\\\\" + parts[0] + "\\" + parts[1] : unc;
        }

        // Connects the share with the saved account. Returns the share root to disconnect afterwards, or null.
        private static string ConnectShare(Job job, BackupPlan p)
        {
            if (!p.IsShare || p.ShareUser.Length == 0) return null;
            string pass = Secure.Unprotect(p.SharePass);
            if (pass == null)
            {
                job.Log("The saved password for " + ShareRoot(p.Folder) + " can only be read by the Windows that saved it. " +
                        "Trying with the connection that is already open (in the rescue USB: connect the share first with \"Network (SMB)...\").");
                return null;
            }
            string share = ShareRoot(p.Folder);
            string args = "use \"" + share + "\"" + (pass.Length > 0 ? " \"" + pass + "\"" : "") + " /user:\"" + p.ShareUser + "\" /persistent:no";
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(Path.Combine(Environment.SystemDirectory, "net.exe"), args, null, null, o);   // no job: the password is never logged
            string text; lock (o) text = o.ToString();
            if (rc == 0) { job.Log("Connected to " + share + " as " + p.ShareUser + "."); return share; }
            if (text.IndexOf("1219", StringComparison.Ordinal) >= 0) { job.Log("Already connected to " + share + "."); return null; }
            throw new IOException("Could not connect to " + share + " as " + p.ShareUser + ": " + Proc.Tail(o, 3).Trim());
        }

        // Runs the plan once. Returns the backup file. Records the result in the plan file.
        public static string Run(Job job, BackupPlan p)
        {
            string file = null;
            try
            {
                file = RunCore(job, p);
                BackupPlans.Record(p, job.BadBytes > 0 ? "WARNING" : "OK", job.BadBytes > 0 ? Util.Size(job.BadBytes) + " could not be read (zeros in the image)." : "", file);
                return file;
            }
            catch (OperationCanceledException) { BackupPlans.Record(p, "CANCELLED", "Cancelled.", file); throw; }
            catch (Exception ex) { BackupPlans.Record(p, "FAILED", ex.Message, file); throw; }
        }

        private static string RunCore(Job job, BackupPlan p)
        {
            job.Begin("Scheduled backup: " + p.Name, 0);
            job.Note("Schedule", p.Name + "  (" + p.WhenText + ")");
            DiskInfo disk = FindDisk(p);
            if (disk == null)
                throw new IOException("The drive to back up (" + p.DiskName + ", " + Util.Size(p.DiskSize) +
                    (p.DiskSerial.Length > 0 ? ", serial " + p.DiskSerial : "") + ") is not connected, or more than one drive matches it.");
            job.Log("Drive to back up: " + disk + (disk.Number != p.DiskNumber && p.DiskNumber >= 0 ? "  (it was disk " + p.DiskNumber + " when the schedule was made)" : ""));

            string share = ConnectShare(job, p);
            try
            {
                string folder = ResolveFolder(job, p);
                Directory.CreateDirectory(folder);
                char letter = RootLetter(folder);
                foreach (PartInfo part in disk.Parts)
                    if (letter != '\0' && part.Letter == letter)
                        throw new IOException("The backup folder " + folder + " is on the drive being backed up. Edit the schedule to save to another drive.");

                string stem = Stem(p) + " " + DateTime.Now.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture);
                string path;
                if (!p.Wim)
                {
                    string ext = Vhd.CanHold(disk) ? Vhd.ExtensionFor(disk) : ".img";
                    path = Path.Combine(folder, stem + ext);
                    CheckRoom(job, folder, disk.Size, true);
                    job.Note("Source", "disk " + disk.Number + " - " + disk.Name + " - SN " + disk.Serial);
                    job.Note("Target", path);
                    MainForm.RunImageBackup(job, disk, path, p.Verify, p.SkipBad);
                }
                else
                {
                    PartInfo part = FindPart(disk, p);
                    if (part == null) throw new IOException("The partition to back up (" + p.PartLabel + ") is no longer on " + disk.Name + ". Edit the schedule.");
                    if (part.Letter == '\0') throw new IOException("The partition to back up (" + p.PartLabel + ") has no drive letter right now, so it cannot be read.");
                    string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                    if (!string.IsNullOrEmpty(windowsDir) && char.ToUpperInvariant(windowsDir[0]) == part.Letter)
                        throw new IOException("The running Windows (" + part.Letter + ":) cannot be saved as a .wim while it runs. Use an exact-copy schedule for it.");
                    path = Path.Combine(folder, stem + ".wim");
                    long used = -1;
                    try { DriveInfo s = new DriveInfo(part.Letter + ":\\"); used = s.TotalSize - s.TotalFreeSpace; } catch (Exception) { }
                    if (used > 0) CheckRoom(job, folder, used / 2, false);
                    VolumeItem v = new VolumeItem();
                    v.Letter = part.Letter; v.Label = part.Label; v.Size = part.Size; v.DiskNumber = disk.Number; v.DiskName = disk.Name;
                    v.HasWindows = Directory.Exists(part.Letter + ":\\Windows\\System32");
                    string name = (v.HasWindows ? "Windows" : (v.Label.Length > 0 ? v.Label : "Drive " + v.Letter)) + " from " +
                                  (disk.Name.Length > 0 ? disk.Name : "disk " + disk.Number) + ", " + DateTime.Now.ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture);
                    bool verify = p.Verify;
                    job.AskYesNo = delegate(string t, string m) { return verify; };   // the .sha256 check file = "check afterwards"
                    job.Note("Source", v.Root + "  (disk " + disk.Number + " - " + disk.Name + " - SN " + disk.Serial + ")");
                    job.Note("Target", path);
                    MainForm.RunWimBackup(job, v, path, name, p.Small);
                }
                Prune(job, folder, p, path);
                return path;
            }
            finally
            {
                if (share != null)
                    try { Proc.Run(Path.Combine(Environment.SystemDirectory, "net.exe"), "use \"" + share + "\" /delete /y", null, null, new StringBuilder()); } catch (Exception) { }
            }
        }

        private static char RootLetter(string path)
        {
            string root = Path.GetPathRoot(path);
            return string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':' ? '\0' : char.ToUpperInvariant(root[0]);
        }

        private static void CheckRoom(Job job, string folder, long need, bool fat32Matters)
        {
            try
            {
                if (folder.StartsWith("\\\\")) return;
                DriveInfo di = new DriveInfo(Path.GetPathRoot(folder));
                if (fat32Matters && string.Equals(di.DriveFormat, "FAT32", StringComparison.OrdinalIgnoreCase) && need > 4294967296L)
                    throw new IOException("The backup drive " + di.Name + " is FAT32, which cannot hold a file bigger than 4 GB. Use an NTFS or exFAT drive.");
                if (di.AvailableFreeSpace < need)
                    job.Log("Note: " + di.Name + " has " + Util.Size(di.AvailableFreeSpace) + " free, less than " + Util.Size(need) +
                            ". Empty space is not written, so it may still fit. Older backups are deleted only after this one succeeds.");
            }
            catch (IOException) { throw; }
            catch (Exception) { }
        }

        // Keeps the newest `Keep` backups made by this schedule (same name prefix + date stamp) and deletes the rest.
        private static void Prune(Job job, string folder, BackupPlan p, string justMade)
        {
            if (p.Keep <= 0) return;
            Regex mineRx = new Regex("^" + Regex.Escape(Stem(p)) + @" \d{4}-\d{2}-\d{2} \d{4}\.(vhd|vhdx|img|wim)$", RegexOptions.IgnoreCase);
            List<string> mine = new List<string>();
            foreach (string f in Directory.GetFiles(folder))
                if (mineRx.IsMatch(Path.GetFileName(f))) mine.Add(f);
            mine.Sort(StringComparer.OrdinalIgnoreCase);
            mine.Reverse();   // newest first (the stamp sorts by date)
            for (int i = p.Keep; i < mine.Count; i++)
            {
                if (string.Equals(mine[i], justMade, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    File.Delete(mine[i]);
                    BackupCheck.Delete(mine[i]);
                    try { File.Delete(ImageHash.SidecarPath(mine[i])); } catch (Exception) { }
                    job.Log("Deleted an older backup (keeping the newest " + p.Keep + "): " + Path.GetFileName(mine[i]));
                }
                catch (Exception ex) { job.Log("Could not delete the older backup " + Path.GetFileName(mine[i]) + ": " + ex.Message); }
            }
        }
    }

    // Command line (no window):
    //   DriveCloner.exe /schedule "<name>"      run a saved schedule now (this is what Task Scheduler runs)
    //   DriveCloner.exe /backup /disk:<number or serial> /to:<folder> [/wim:<letter>] [/keep:<n>] [/noverify] [/skipbad] [/small] [/name:<name>]
    //   DriveCloner.exe /schedules              list the saved schedules
    // Works in the normal Windows and in the rescue USB (for example from a startup script). Exit code 0 = OK.
    internal static class Cli
    {
        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int pid);

        private static void Say(string s) { try { Console.WriteLine(s); } catch (Exception) { } }

        public static bool Wants(string[] args)
        {
            if (args == null || args.Length == 0) return false;
            string a = args[0].ToLowerInvariant().TrimStart('-', '/');
            return a == "schedule" || a == "backup" || a == "schedules" || a == "help" || a == "?";
        }

        public static int Run(string[] args, bool isAdmin)
        {
            try { AttachConsole(-1); Say(""); } catch (Exception) { }
            string verb = args[0].ToLowerInvariant().TrimStart('-', '/');
            if (verb == "help" || verb == "?") { Usage(); return 0; }
            if (!isAdmin) { Say("DriveCloner: run this from an administrator command prompt (it reads drives directly)."); return 3; }
            if (!BackupPlans.SafeIsWinPe()) Ventoy.AppDirOverride = BackupPlans.Home;   // reports go where the window can show them

            if (verb == "schedules")
            {
                foreach (BackupPlan pl in BackupPlans.LoadAll())
                    Say(pl.Id + "  -  " + pl.Name + "  -  " + pl.WhatText + " to " + pl.Folder + "  -  " + pl.WhenText +
                        (pl.LastResult.Length > 0 ? "  -  last: " + pl.LastResult + " " + pl.LastRun.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : ""));
                return 0;
            }

            BackupPlan p;
            if (verb == "schedule")
            {
                if (args.Length < 2) { Usage(); return 2; }
                p = BackupPlans.Find(args[1]);
                if (p == null) { Say("No saved schedule called \"" + args[1] + "\". DriveCloner.exe /schedules lists them."); return 2; }
            }
            else
            {
                string err;
                p = FromArgs(args, out err);
                if (p == null) { Say(err); Say(""); Usage(); return 2; }
            }

            bool created;
            using (Mutex m = new Mutex(false, "Global\\DriveCloner.ScheduledBackup", out created))
            {
                bool mine = false;
                try { mine = m.WaitOne(0); } catch (AbandonedMutexException) { mine = true; }
                if (!mine) { Say("Another scheduled backup is still running. Not starting a second one."); return 4; }
                try { return RunJob(p); }
                finally { m.ReleaseMutex(); }
            }
        }

        private static int RunJob(BackupPlan p)
        {
            Job job = new Job();
            string file = null;
            Thread t = new Thread(delegate()
            {
                Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED);
                try { file = PlanRunner.Run(job, p); }
                catch (OperationCanceledException) { job.Cancelled = true; job.Log("Cancelled."); }
                catch (Exception ex) { job.Error = ex.Message; job.Log("ERROR: " + ex.Message); }
                finally { Native.SetThreadExecutionState(Native.ES_CONTINUOUS); job.Finished = true; }
            });
            t.IsBackground = true;
            t.Start();
            Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e) { e.Cancel = true; job.CancelRequested = true; };

            DateTime lastShown = DateTime.MinValue;
            string line;
            while (!job.Finished)
            {
                Thread.Sleep(500);
                while (job.TryTakeLog(out line)) Say(line);
                if ((DateTime.UtcNow - lastShown).TotalSeconds >= 10 && job.Total > 0)
                {
                    lastShown = DateTime.UtcNow;
                    Say("  " + job.Phase + ": " + (100.0 * job.Done / job.Total).ToString("0.0", CultureInfo.InvariantCulture) + "%  (" + Util.Size(job.Done) + " of " + Util.Size(job.Total) + ")");
                }
            }
            t.Join(2000);
            while (job.TryTakeLog(out line)) Say(line);

            string report = JobReport.Write(job, delegate(string s) { return s; });
            // In the rescue USB the report folder is on the RAM drive - keep a copy next to the backup too.
            if (report != null && file != null)
                try { File.Copy(report, Path.ChangeExtension(file, null) + ".report.txt", true); } catch (Exception) { }
            if (job.Summary != null) { Say(""); Say(job.Summary); }
            if (report != null) Say("Report: " + report);
            if (job.Error != null) { Say(""); Say("FAILED: " + job.Error); return 1; }
            return job.Cancelled ? 5 : 0;
        }

        private static BackupPlan FromArgs(string[] args, out string err)
        {
            err = null;
            BackupPlan p = new BackupPlan();
            p.Keep = 0;
            string disk = null, wim = null;
            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i], k = a, v = "";
                int c = a.IndexOf(':');
                if (c > 0) { k = a.Substring(0, c); v = a.Substring(c + 1).Trim('"'); }
                k = k.ToLowerInvariant().TrimStart('-', '/');
                int n;
                switch (k)
                {
                    case "disk": disk = v; break;
                    case "to": p.Folder = v; break;
                    case "wim": wim = v.TrimEnd(':', '\\'); break;
                    case "keep": if (int.TryParse(v, out n)) p.Keep = Math.Max(0, n); break;
                    case "noverify": p.Verify = false; break;
                    case "skipbad": p.SkipBad = true; break;
                    case "small": p.Small = true; break;
                    case "name": p.Name = v; break;
                    default: err = "Unknown option: " + a; return null;
                }
            }
            if (string.IsNullOrEmpty(disk) || p.Folder.Length == 0) { err = "/disk: and /to: are both needed."; return null; }
            DiskInfo d = null;
            int num;
            foreach (DiskInfo x in Inventory.List())
                if ((int.TryParse(disk, out num) && x.Number == num) || string.Equals(x.Serial.Trim(), disk.Trim(), StringComparison.OrdinalIgnoreCase)) { d = x; break; }
            if (d == null) { err = "No drive matches /disk:" + disk + ". Drives found:\r\n" + DiskList(); return null; }
            p.DiskSerial = d.Serial.Trim(); p.DiskName = d.Name; p.DiskSize = d.Size; p.DiskNumber = d.Number;
            if (wim != null)
            {
                p.Wim = true;
                char L = wim.Length > 0 ? char.ToUpperInvariant(wim[0]) : '\0';
                foreach (PartInfo part in d.Parts) if (part.Letter == L) { p.PartOffset = part.Offset; p.PartLabel = L + ": " + part.Label; }
                if (p.PartOffset < 0) { err = "Disk " + d.Number + " has no partition " + L + ":."; return null; }
            }
            if (p.Name.Length == 0) p.Name = BackupPlans.SafeId(d.Name);
            p.Folder = Path.GetFullPath(p.Folder);
            return p;
        }

        private static string DiskList()
        {
            StringBuilder sb = new StringBuilder();
            foreach (DiskInfo x in Inventory.List()) sb.Append("  ").Append(x).Append("  SN ").Append(x.Serial.Trim()).Append("\r\n");
            return sb.ToString();
        }

        private static void Usage()
        {
            Say("DriveCloner command line (run as administrator; works in Windows and in the rescue USB):");
            Say("  DriveCloner.exe /backup /disk:<number or serial> /to:<folder> [options]");
            Say("      /wim:<letter>   save one partition as .wim instead of an exact copy of the whole drive");
            Say("      /keep:<n>       keep the newest n backups of this name in the folder, delete older ones");
            Say("      /name:<name>    file name start (default: the drive's model)");
            Say("      /noverify  /skipbad  /small");
            Say("  DriveCloner.exe /schedule \"<name>\"   run a saved schedule now");
            Say("  DriveCloner.exe /schedules            list saved schedules");
            Say("Example:  DriveCloner.exe /backup /disk:0 /to:E:\\Backups /keep:3");
            Say("In a batch file:  start /wait \"\" DriveCloner.exe /backup ...   (waits, and sets %ERRORLEVEL%)");
            Say("Exit code: 0 OK, 1 failed, 2 bad command, 3 not administrator, 4 another backup running, 5 cancelled.");
        }
    }

    // ------------------------------------------------------------------------------------------------- the page

    // The list of schedules, drawn as cards like the Home page.
    internal sealed class ScheduleView : Control, IThemed
    {
        private List<BackupPlan> plans = new List<BackupPlan>();
        private int selected = -1, hover = -1, scroll;
        private Font bold;
        public event EventHandler SelectionChanged;
        public event EventHandler Activated;   // double-click

        public ScheduleView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
        }

        public void ThemeChanged() { Invalidate(); }
        private Font Bold { get { if (bold == null) bold = new Font(Font, FontStyle.Bold); return bold; } }
        protected override void OnFontChanged(EventArgs e) { if (bold != null) { bold.Dispose(); bold = null; } base.OnFontChanged(e); }
        protected override void Dispose(bool disposing) { if (disposing && bold != null) bold.Dispose(); base.Dispose(disposing); }

        public BackupPlan Selected { get { return selected >= 0 && selected < plans.Count ? plans[selected] : null; } }

        public void SetPlans(List<BackupPlan> list)
        {
            string keep = Selected != null ? Selected.SourcePath : null;
            plans = list ?? new List<BackupPlan>();
            selected = plans.Count > 0 ? 0 : -1;
            for (int i = 0; i < plans.Count; i++) if (plans[i].SourcePath == keep) selected = i;
            scroll = 0;
            Invalidate();
            if (SelectionChanged != null) SelectionChanged(this, EventArgs.Empty);
        }

        private int Pad { get { return Theme.S(12); } }
        private int RowH { get { return Theme.S(70); } }
        private int Top0 { get { return BackupPlans.SafeIsWinPe() ? Theme.S(70) : Theme.S(6); } }
        private Rectangle Row(int i) { return new Rectangle(Pad, Top0 + (i - scroll) * (RowH + Theme.S(8)), Width - 2 * Pad, RowH); }

        private int Hit(Point p)
        {
            for (int i = scroll; i < plans.Count; i++) if (Row(i).Contains(p)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e) { int h = Hit(e.Location); if (h != hover) { hover = h; Invalidate(); } base.OnMouseMove(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            int h = Hit(e.Location);
            if (h >= 0 && h != selected) { selected = h; Invalidate(); if (SelectionChanged != null) SelectionChanged(this, EventArgs.Empty); }
            base.OnMouseDown(e);
        }
        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            if (Hit(e.Location) >= 0 && Activated != null) Activated(this, EventArgs.Empty);
            base.OnMouseDoubleClick(e);
        }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            int max = Math.Max(0, plans.Count - 1);
            scroll = Math.Max(0, Math.Min(max, scroll - Math.Sign(e.Delta)));
            Invalidate();
            base.OnMouseWheel(e);
        }

        private static void Center(Graphics g, string s, Font f, Color c, Rectangle r)
        {
            TextRenderer.DrawText(g, s, f, r, c, TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : t.Page);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int rad = Theme.S(8);

            if (BackupPlans.SafeIsWinPe())
            {
                Rectangle b = new Rectangle(Pad, Theme.S(6), Width - 2 * Pad, Theme.S(56));
                Theme.Card(g, b, rad, t.Card, t.Warn);
                Icons.Badge(g, new RectangleF(b.X + Theme.S(4), b.Y + Theme.S(4), Theme.S(28), Theme.S(28)), '!', t.Warn, t.Card);
                Theme.Write(g, "Rescue USB: schedules can't start by themselves here (there is no Task Scheduler). Schedules saved in this " +
                    "PC's Windows are listed below - Run now runs one. From a script:  DriveCloner.exe /backup /disk:0 /to:E:\\Backups",
                    Font, t.Text, new Rectangle(b.X + Theme.S(40), b.Y + Theme.S(4), b.Width - Theme.S(52), b.Height - Theme.S(8)), true);
            }

            if (plans.Count == 0)
            {
                Rectangle c = new Rectangle(Pad, Top0, Width - 2 * Pad, Math.Max(Theme.S(90), Height - Top0 - Theme.S(8)));
                Theme.Card(g, c, rad, t.Card, t.Line);
                int ic = Theme.S(48);
                RectangleF box = new RectangleF(c.X + (c.Width - ic) / 2f, c.Y + Theme.S(22), ic, ic);
                Icons.Tile(g, "clock", Icons.Green, box, Theme.S(12));
                Center(g, "No scheduled backups yet", Bold, t.Text, new Rectangle(c.X, (int)box.Bottom + Theme.S(12), c.Width, Theme.S(22)));
                Center(g, BackupPlans.SafeIsWinPe() ? "None were found in this PC's Windows." :
                    "Press \"New schedule\" to back up a drive every day, week or month - even while you are not signed in.",
                    Font, t.Sub, new Rectangle(c.X + Theme.S(20), (int)box.Bottom + Theme.S(36), c.Width - Theme.S(40), Theme.S(40)));
                return;
            }

            DateTime now = DateTime.Now;
            for (int i = scroll; i < plans.Count; i++)
            {
                Rectangle r = Row(i);
                if (r.Y > Height) break;
                BackupPlan p = plans[i];
                bool sel = i == selected;
                Theme.Card(g, r, rad, sel ? t.NavSel : hover == i ? t.CtlHover : t.Card, sel ? t.Accent : t.Line);
                int ic = Theme.S(40);
                RectangleF box = new RectangleF(r.X + Theme.S(14), r.Y + (r.Height - ic) / 2f, ic, ic);
                Icons.Tile(g, "clock", p.LastResult == "FAILED" ? Icons.Red : Icons.Green, box, Theme.S(10));

                int rightW = Theme.S(230);
                int tx = (int)box.Right + Theme.S(12), tw = r.Right - tx - rightW - Theme.S(10);
                Theme.Write(g, p.Name + (p.Foreign ? "   (from the PC's Windows)" : ""), Bold, t.Text, new Rectangle(tx, r.Y + Theme.S(9), tw, Theme.S(20)), false);
                Theme.Write(g, p.WhatText, Font, t.Sub, new Rectangle(tx, r.Y + Theme.S(29), tw, Theme.S(18)), false);
                Theme.Write(g, "to " + p.Folder + (p.Keep > 0 ? "   -   keeps the newest " + p.Keep : "   -   keeps all"), Font, t.Sub,
                            new Rectangle(tx, r.Y + Theme.S(46), tw, Theme.S(18)), false);

                int rx = r.Right - rightW - Theme.S(8);
                Theme.Write(g, p.WhenText, Bold, t.Text, new Rectangle(rx, r.Y + Theme.S(9), rightW, Theme.S(20)), false);
                string next = p.Foreign ? "Runs from the PC's Windows" : "Next: " + p.NextRun(now).ToString("ddd d MMM, HH:mm", CultureInfo.InvariantCulture);
                Theme.Write(g, next, Font, t.Sub, new Rectangle(rx, r.Y + Theme.S(29), rightW, Theme.S(18)), false);

                string last; Color lc;
                if (p.LastResult.Length == 0) { last = "Not run yet"; lc = t.Sub; }
                else
                {
                    last = "Last: " + p.LastRun.ToString("d MMM HH:mm", CultureInfo.InvariantCulture) + "  -  " +
                           (p.LastResult == "OK" ? "OK" : p.LastResult == "FAILED" ? "failed" : p.LastResult == "CANCELLED" ? "cancelled" : "OK, with warnings");
                    lc = p.LastResult == "OK" ? t.Ok : p.LastResult == "FAILED" ? t.Bad : t.Warn;
                }
                float dot = Theme.S(8);
                using (SolidBrush b = new SolidBrush(lc)) g.FillEllipse(b, rx, r.Y + Theme.S(46) + (Theme.S(18) - dot) / 2f, dot, dot);
                Theme.Write(g, last, Font, lc, new Rectangle(rx + (int)dot + Theme.S(6), r.Y + Theme.S(46), rightW - (int)dot - Theme.S(6), Theme.S(18)), false);
            }
            if (Focused && ShowFocusCues && selected >= scroll && selected < plans.Count)
                ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(Row(selected), -3, -3), t.Text, t.NavSel);
        }
    }

    // New / Edit schedule.
    internal sealed class ScheduleForm : Form
    {
        private readonly TextBox txtName = new TextBox();
        private readonly ComboBox cbDisk = new FluentCombo();
        private readonly RadioButton rbImg = new FluentRadio(), rbWim = new FluentRadio();
        private readonly ComboBox cbPart = new FluentCombo();
        private readonly TextBox txtFolder = new TextBox();
        private readonly TextBox txtUser = new TextBox(), txtPass = new TextBox();
        private readonly Label lblUser = new Label(), lblPass = new Label();
        private readonly ComboBox cbEvery = new FluentCombo(), cbDay = new FluentCombo(), cbTime = new FluentCombo(), cbKeep = new FluentCombo();
        private readonly CheckBox chkVerify = new FluentCheck(), chkSkipBad = new FluentCheck(), chkWake = new FluentCheck(), chkCatchUp = new FluentCheck();
        private readonly Label status = new Label();
        private readonly BackupPlan plan;
        private readonly bool isNew;
        private bool passChanged;

        private sealed class PartItem
        {
            public PartInfo Part; public bool Running;
            public override string ToString()
            {
                return Part.Letter + ":  " + (Part.Label.Length > 0 ? Part.Label : "(no name)") + "   -   " + Util.Size(Part.Size) +
                       (Running ? "   (the running Windows - use an exact copy instead)" : "");
            }
        }

        public BackupPlan Result { get { return plan; } }

        public ScheduleForm(BackupPlan existing, List<DiskInfo> disks)
        {
            isNew = existing == null;
            plan = existing ?? new BackupPlan();
            Text = isNew ? "DriveCloner - New scheduled backup" : "DriveCloner - Edit scheduled backup";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(540, 470);
            ShowInTaskbar = false;

            Label l0 = new Label(); l0.Text = "Name:"; l0.SetBounds(14, 16, 110, 18);
            txtName.SetBounds(128, 13, 398, 23);

            Label l1 = new Label(); l1.Text = "Drive to back up:"; l1.SetBounds(14, 50, 110, 18);
            cbDisk.DropDownStyle = ComboBoxStyle.DropDownList; cbDisk.SetBounds(128, 47, 398, 24);
            foreach (DiskInfo d in disks) cbDisk.Items.Add(d);
            cbDisk.SelectedIndexChanged += delegate { FillParts(); if (isNew && (txtName.Text.Length == 0 || txtName.Tag as string == txtName.Text)) SuggestName(); };

            rbImg.Text = "Exact copy of the whole drive (.vhd) - fine for the running Windows"; rbImg.SetBounds(128, 78, 398, 22);
            rbWim.Text = "One partition as .wim (smaller):"; rbWim.SetBounds(128, 102, 220, 22);
            cbPart.DropDownStyle = ComboBoxStyle.DropDownList; cbPart.SetBounds(128, 126, 398, 24);
            rbImg.CheckedChanged += delegate { UpdateKind(); };
            rbWim.CheckedChanged += delegate { UpdateKind(); };

            Label l2 = new Label(); l2.Text = "Save to folder:"; l2.SetBounds(14, 164, 110, 18);
            txtFolder.SetBounds(128, 161, 310, 23);
            txtFolder.TextChanged += delegate { UpdateShare(); };
            Button browse = new FluentButton(); browse.Text = "Browse..."; browse.SetBounds(444, 159, 82, 27);
            browse.Click += delegate { Browse(); };

            lblUser.Text = "Share user:"; lblUser.SetBounds(128, 196, 70, 18);
            txtUser.SetBounds(200, 193, 130, 23);
            lblPass.Text = "Password:"; lblPass.SetBounds(340, 196, 64, 18);
            txtPass.SetBounds(406, 193, 120, 23); txtPass.UseSystemPasswordChar = true;
            txtPass.TextChanged += delegate { passChanged = true; };

            Label l3 = new Label(); l3.Text = "How often:"; l3.SetBounds(14, 232, 110, 18);
            cbEvery.DropDownStyle = ComboBoxStyle.DropDownList; cbEvery.SetBounds(128, 229, 110, 24);
            cbEvery.Items.AddRange(new object[] { "Every day", "Every week", "Every month" });
            cbEvery.SelectedIndexChanged += delegate { FillDays(); };
            cbDay.DropDownStyle = ComboBoxStyle.DropDownList; cbDay.SetBounds(244, 229, 140, 24);
            Label at = new Label(); at.Text = "at"; at.SetBounds(392, 232, 20, 18);
            cbTime.DropDownStyle = ComboBoxStyle.DropDownList; cbTime.SetBounds(414, 229, 112, 24);
            for (int h = 0; h < 24; h++)
                for (int m = 0; m < 60; m += 30)
                    cbTime.Items.Add(h.ToString("00", CultureInfo.InvariantCulture) + ":" + m.ToString("00", CultureInfo.InvariantCulture));

            Label l4 = new Label(); l4.Text = "Keep:"; l4.SetBounds(14, 266, 110, 18);
            cbKeep.DropDownStyle = ComboBoxStyle.DropDownList; cbKeep.SetBounds(128, 263, 160, 24);
            cbKeep.Items.AddRange(new object[] { "The newest 1", "The newest 2", "The newest 3", "The newest 5", "The newest 7", "The newest 10", "The newest 30", "All of them" });
            Label keepHint = new Label(); keepHint.Text = "Older ones are deleted only after a new backup succeeds.";
            keepHint.SetBounds(296, 260, 230, 32); keepHint.ForeColor = Theme.Sub;

            chkVerify.Text = "Check each backup after it is written (recommended)"; chkVerify.SetBounds(128, 298, 398, 20);
            chkSkipBad.Text = "Keep going if the drive has unreadable sectors"; chkSkipBad.SetBounds(128, 320, 398, 20);
            chkWake.Text = "Wake the PC from sleep to run it"; chkWake.SetBounds(128, 342, 398, 20);
            chkCatchUp.Text = "If the PC was off at that time, run it as soon as it is back on"; chkCatchUp.SetBounds(128, 364, 398, 20);

            status.SetBounds(14, 392, 512, 34); status.ForeColor = Theme.Sub;
            status.Text = "Runs through Windows Task Scheduler as the system account, so nobody has to be signed in.";

            Button ok = new FluentButton(); ok.Text = "Save schedule"; ok.SetBounds(316, 432, 120, 30); ((FluentButton)ok).Primary = true;
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.SetBounds(444, 432, 82, 30); cancel.DialogResult = DialogResult.Cancel;
            ok.Click += delegate { if (Commit()) { DialogResult = DialogResult.OK; Close(); } };

            Controls.AddRange(new Control[] { l0, txtName, l1, cbDisk, rbImg, rbWim, cbPart, l2, txtFolder, browse, lblUser, txtUser, lblPass, txtPass,
                                              l3, cbEvery, cbDay, at, cbTime, l4, cbKeep, keepHint, chkVerify, chkSkipBad, chkWake, chkCatchUp, status, ok, cancel });
            AcceptButton = ok; CancelButton = cancel;
            LoadFrom(disks);
            Ui.Fit(this);
        }

        private void LoadFrom(List<DiskInfo> disks)
        {
            txtName.Text = plan.Name;
            int pick = -1;
            for (int i = 0; i < cbDisk.Items.Count; i++)
            {
                DiskInfo d = (DiskInfo)cbDisk.Items[i];
                if (!isNew && d.Serial.Trim() == plan.DiskSerial && d.Size == plan.DiskSize) pick = i;
                if (isNew && pick < 0 && d.HostsWindows) pick = i;   // most people schedule a backup of their Windows drive
            }
            if (pick < 0 && cbDisk.Items.Count > 0) pick = 0;
            rbImg.Checked = !plan.Wim; rbWim.Checked = plan.Wim;
            if (pick >= 0) cbDisk.SelectedIndex = pick;
            txtFolder.Text = isNew ? SuggestFolder() : plan.Folder;
            txtUser.Text = plan.ShareUser;
            txtPass.Text = plan.SharePass.Length > 0 ? "********" : "";
            passChanged = false;
            cbEvery.SelectedIndex = plan.Every == "daily" ? 0 : plan.Every == "monthly" ? 2 : 1;
            FillDays();
            cbTime.SelectedItem = plan.Hour.ToString("00", CultureInfo.InvariantCulture) + ":" + (plan.Minute < 30 ? "00" : "30");
            int[] keeps = { 1, 2, 3, 5, 7, 10, 30, 0 };
            cbKeep.SelectedIndex = Math.Max(0, Array.IndexOf(keeps, plan.Keep));
            if (Array.IndexOf(keeps, plan.Keep) < 0) cbKeep.SelectedIndex = 2;
            chkVerify.Checked = plan.Verify; chkSkipBad.Checked = plan.SkipBad; chkWake.Checked = plan.Wake; chkCatchUp.Checked = plan.CatchUp;
            UpdateKind(); UpdateShare();
            if (isNew) SuggestName();
        }

        private void SuggestName()
        {
            DiskInfo d = cbDisk.SelectedItem as DiskInfo;
            if (d == null) return;
            string n = d.HostsWindows ? "Windows drive" : (d.Name.Length > 0 ? d.Name : "Disk " + d.Number);
            txtName.Text = n; txtName.Tag = n;
        }

        private string SuggestFolder()
        {
            DiskInfo src = cbDisk.SelectedItem as DiskInfo;
            string best = null; long free = -1;
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if ((di.DriveType != DriveType.Fixed && di.DriveType != DriveType.Removable) || !di.IsReady) continue;
                    char L = char.ToUpperInvariant(di.Name[0]);
                    bool onSrc = false;
                    if (src != null) foreach (PartInfo p in src.Parts) if (p.Letter == L) onSrc = true;
                    if (onSrc || string.Equals(di.DriveFormat, "FAT32", StringComparison.OrdinalIgnoreCase)) continue;
                    if (di.AvailableFreeSpace > free) { free = di.AvailableFreeSpace; best = di.Name; }
                }
                catch (Exception) { }
            }
            return best == null ? "" : Path.Combine(best, "Backups");
        }

        private void FillParts()
        {
            cbPart.Items.Clear();
            DiskInfo d = cbDisk.SelectedItem as DiskInfo;
            if (d == null) return;
            string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            char running = string.IsNullOrEmpty(windowsDir) ? '\0' : char.ToUpperInvariant(windowsDir[0]);
            int pick = -1;
            foreach (PartInfo p in d.Parts)
            {
                if (p.Letter == '\0') continue;
                int at = cbPart.Items.Add(new PartItem { Part = p, Running = p.Letter == running });
                if ((p.Offset == plan.PartOffset || pick < 0) && p.Letter != running) pick = at;
            }
            if (pick >= 0) cbPart.SelectedIndex = pick;
            rbWim.Enabled = cbPart.Items.Count > 0;
            if (!rbWim.Enabled) rbImg.Checked = true;
        }

        private void FillDays()
        {
            cbDay.Items.Clear();
            if (cbEvery.SelectedIndex == 0) { cbDay.Enabled = false; return; }
            cbDay.Enabled = true;
            if (cbEvery.SelectedIndex == 1)
            {
                foreach (string n in CultureInfo.InvariantCulture.DateTimeFormat.DayNames) cbDay.Items.Add("on " + n);
                cbDay.SelectedIndex = plan.Every == "weekly" ? Math.Max(0, Math.Min(6, plan.Day)) : 1;
            }
            else
            {
                for (int i = 1; i <= 28; i++) cbDay.Items.Add("on the " + BackupPlan.Ordinal(i));
                cbDay.SelectedIndex = plan.Every == "monthly" ? Math.Max(0, Math.Min(27, plan.Day - 1)) : 0;
            }
        }

        private void UpdateKind()
        {
            cbPart.Enabled = rbWim.Checked;
            chkSkipBad.Enabled = rbImg.Checked;
        }

        private void UpdateShare()
        {
            bool share = txtFolder.Text.Trim().StartsWith("\\\\");
            lblUser.Enabled = txtUser.Enabled = lblPass.Enabled = txtPass.Enabled = share;
        }

        private void Browse()
        {
            using (FolderBrowserDialog f = new FolderBrowserDialog())
            {
                f.Description = "Where should the scheduled backups go? Pick a folder on another drive (or type a \\\\server\\share path).";
                try { if (Directory.Exists(txtFolder.Text)) f.SelectedPath = txtFolder.Text; } catch (Exception) { }
                if (f.ShowDialog(this) == DialogResult.OK) txtFolder.Text = f.SelectedPath;
            }
        }

        private void Fail(string msg) { status.ForeColor = Theme.Bad; status.Text = msg; }

        private bool Commit()
        {
            DiskInfo d = cbDisk.SelectedItem as DiskInfo;
            string name = txtName.Text.Trim();
            string folder = txtFolder.Text.Trim().Trim('"').TrimEnd('\\');
            if (name.Length == 0) { Fail("Give the schedule a name."); return false; }
            if (d == null) { Fail("Pick the drive to back up."); return false; }
            if (folder.Length == 0) { Fail("Choose the folder to save the backups in."); return false; }
            bool share = folder.StartsWith("\\\\");
            if (!share)
            {
                try { folder = Path.GetFullPath(folder); } catch (Exception) { Fail("That folder name is not valid."); return false; }
                string root = Path.GetPathRoot(folder);
                if (root == null || root.Length < 2 || root[1] != ':') { Fail("Choose a folder on a drive (like E:\\Backups) or a network share (\\\\server\\share)."); return false; }
                if (root.TrimEnd('\\').Length == folder.TrimEnd('\\').Length) { Fail("Choose a folder, not the top of a drive (for example " + root + "Backups)."); return false; }
                if (!Directory.Exists(root)) { Fail("Drive " + root + " is not connected."); return false; }
                foreach (PartInfo p in d.Parts)
                    if (p.Letter == char.ToUpperInvariant(root[0])) { Fail("The backups cannot be saved onto the drive that is being backed up."); return false; }
                try
                {
                    DriveInfo di = new DriveInfo(root);
                    if (rbImg.Checked && string.Equals(di.DriveFormat, "FAT32", StringComparison.OrdinalIgnoreCase) && d.Size > 4294967296L)
                    { Fail("Drive " + root + " is FAT32, which cannot hold a file bigger than 4 GB. Use an NTFS or exFAT drive."); return false; }
                }
                catch (Exception) { }
            }
            PartItem part = cbPart.SelectedItem as PartItem;
            if (rbWim.Checked)
            {
                if (part == null) { Fail("Pick the partition to save as .wim."); return false; }
                if (part.Running) { Fail("The running Windows cannot be saved as a .wim while it runs. Choose \"Exact copy of the whole drive\"."); return false; }
            }
            if (rbImg.Checked && Vhd.IsVhdName("x" + Vhd.ExtensionFor(d)) && !Vhd.CanHold(d))
                status.Text = "This drive is too big for .vhd, so the backups will be .img files.";

            plan.Name = name;
            if (isNew) plan.Id = BackupPlans.UniqueId(name);
            plan.Wim = rbWim.Checked;
            plan.DiskSerial = d.Serial.Trim(); plan.DiskName = d.Name; plan.DiskSize = d.Size; plan.DiskNumber = d.Number;
            plan.PartOffset = plan.Wim ? part.Part.Offset : -1;
            plan.PartLabel = plan.Wim ? part.Part.Letter + ": " + part.Part.Label : "";
            plan.Folder = folder;
            plan.FolderSerial = share ? "" : Secure.VolumeSerial(Path.GetPathRoot(folder));
            plan.FolderLabel = "";
            if (!share) try { plan.FolderLabel = new DriveInfo(Path.GetPathRoot(folder)).VolumeLabel; } catch (Exception) { }
            plan.ShareUser = share ? txtUser.Text.Trim() : "";
            if (!share) plan.SharePass = "";
            else if (passChanged) plan.SharePass = Secure.Protect(txtPass.Text);
            plan.Every = cbEvery.SelectedIndex == 0 ? "daily" : cbEvery.SelectedIndex == 2 ? "monthly" : "weekly";
            plan.Day = cbEvery.SelectedIndex == 1 ? cbDay.SelectedIndex : cbEvery.SelectedIndex == 2 ? cbDay.SelectedIndex + 1 : 0;
            string time = (cbTime.SelectedItem as string) ?? "02:00";
            plan.Hour = int.Parse(time.Substring(0, 2), CultureInfo.InvariantCulture);
            plan.Minute = int.Parse(time.Substring(3, 2), CultureInfo.InvariantCulture);
            int[] keeps = { 1, 2, 3, 5, 7, 10, 30, 0 };
            plan.Keep = keeps[Math.Max(0, cbKeep.SelectedIndex)];
            plan.Verify = chkVerify.Checked; plan.SkipBad = chkSkipBad.Checked; plan.Wake = chkWake.Checked; plan.CatchUp = chkCatchUp.Checked;

            Cursor = Cursors.WaitCursor;
            try
            {
                if (!share) Directory.CreateDirectory(folder);
                BackupPlans.Save(plan);
                TaskSched.Register(plan);
            }
            catch (Exception ex)
            {
                Fail("Could not save the schedule: " + ex.Message);
                return false;
            }
            finally { Cursor = Cursors.Default; }
            return true;
        }
    }
}
