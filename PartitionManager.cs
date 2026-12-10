using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Text;
using System.Windows.Forms;

namespace DriveCloner
{
    // Partition manager: the layout of every disk (from Windows' Storage WMI, which the rescue USB has through
    // WinPE-StorageWMI) and the changes, done by Windows' own diskpart. Nothing here writes to a disk by itself.

    // One stretch of a disk: a partition, or unallocated space between partitions (IsFree).
    internal sealed class PmPart
    {
        public int Number;              // 0 for free space
        public long Offset, Size;
        public char Letter;
        public bool IsFree, InExtended; // free space; free space inside an MBR extended partition
        public bool IsExtended, IsLogical, IsActive, IsHidden, IsBoot, IsSystem;
        public int MbrType;
        public string GptType = "";
        public string FileSystem = "", Label = "";
        public long Free = -1;          // bytes free in its file system; -1 when unknown (no volume)
        public bool Protected;          // holds the running Windows or this app: never deleted or formatted
        public string ProtectedWhy = "";

        public long Used { get { return Free >= 0 && Size > 0 ? Math.Max(0, Size - Free) : -1; } }

        // What the partition is for, in words.
        public string Role
        {
            get
            {
                if (IsFree) return InExtended ? "Free space (in extended)" : "Unallocated";
                string g = GptType.Trim('{', '}').ToLowerInvariant();
                if (g == "c12a7328-f81f-11d2-ba4b-00a0c93ec93b" || MbrType == 0xEF) return "EFI system";
                if (g == "e3c9e316-0b5c-4db8-817d-f92df00215ae") return "Microsoft reserved";
                if (g == "de94bba4-06d1-4d40-a16a-bfd50179d6ac" || MbrType == 0x27) return "Recovery";
                if (g == "5808c8aa-7e8f-42e0-85d2-e1e90434cfb3" || g == "af9b60a0-1431-4f62-bc68-3311714a69ad" || MbrType == 0x42) return "Dynamic disk";
                if (g == "0fc63daf-8483-4772-8e79-3d69d8477de4" || MbrType == 0x83) return "Linux";
                if (g == "0657fd6d-a4ab-43c4-84e5-0933c84b4f4f" || MbrType == 0x82) return "Linux swap";
                if (IsExtended) return "Extended";
                return IsLogical ? "Logical" : (GptType.Length > 0 ? "Basic data" : "Primary");
            }
        }

        // A partition only Windows' boot uses: deleting or formatting it can stop a PC from starting.
        public bool IsBootPart
        {
            get { string r = Role; return r == "EFI system" || r == "Microsoft reserved" || r == "Recovery" || IsActive; }
        }

        public string Title
        {
            get
            {
                if (IsFree) return Role;
                string s = Letter != '\0' ? Letter + ":" : "";
                if (Label.Length > 0) s += (s.Length > 0 ? "  " : "") + Label;
                if (s.Length == 0) s = Role == "Primary" || Role == "Basic data" || Role == "Logical" ? "Partition " + Number : Role;
                return s;
            }
        }
    }

    internal sealed class PmDisk
    {
        public int Number;
        public string Name = "", Bus = "", Style = "", Serial = "", DevicePath = "";
        public long Size;
        public bool IsOffline, IsReadOnly;
        public bool Protected;          // the running Windows or this app lives on it: no erase or convert
        public string ProtectedWhy = "";
        public readonly List<PmPart> Parts = new List<PmPart>();   // partitions and free space, in disk order

        public string Identity { get { return DevicePath + "|" + Serial + "|" + Size.ToString(CultureInfo.InvariantCulture); } }
        public bool Blank { get { return Style == "RAW"; } }
        public int PartitionCount { get { int n = 0; foreach (PmPart p in Parts) if (!p.IsFree) n++; return n; } }
        public int PrimaryCount { get { int n = 0; foreach (PmPart p in Parts) if (!p.IsFree && !p.IsLogical) n++; return n; } }

        public string Facts
        {
            get
            {
                string s = Util.Size(Size) + "  -  " + (Blank ? "not initialized" : Style) + "  -  " + Bus;
                if (IsOffline) s += "  -  offline";
                if (IsReadOnly) s += "  -  read-only";
                return s;
            }
        }
    }

    internal static class PartitionTable
    {
        public static Func<List<PmDisk>> Provider = Query;   // screenshots swap in a made-up layout
        public const long MB = 1024L * 1024L;
        private const long MinGap = 8 * MB;                  // smaller gaps are alignment slack, not usable space
        private const string Ns = @"\\.\root\Microsoft\Windows\Storage";

        public static List<PmDisk> Read() { return Provider(); }

        private static List<PmDisk> Query()
        {
            try { using (ManagementClass mc = new ManagementClass(Ns + ":MSFT_StorageSetting")) mc.InvokeMethod("UpdateHostStorageCache", null); }
            catch (Exception) { }
            ManagementScope scope = new ManagementScope(Ns);
            scope.Connect();

            bool pe = WinPeBuilder.IsWinPe();
            char winLetter = '\0', appLetter = '\0';
            try { if (!pe) winLetter = char.ToUpperInvariant(Environment.GetFolderPath(Environment.SpecialFolder.Windows)[0]); } catch (Exception) { }
            try { string a = Path.GetPathRoot(Application.ExecutablePath); if (a != null && a.Length >= 2 && a[1] == ':') appLetter = char.ToUpperInvariant(a[0]); } catch (Exception) { }

            Dictionary<int, PmDisk> byNo = new Dictionary<int, PmDisk>();
            List<PmDisk> disks = new List<PmDisk>();
            foreach (ManagementBaseObject mo in Get(scope, "SELECT * FROM MSFT_Disk"))
            {
                PmDisk d = new PmDisk();
                d.Number = (int)Num(mo, "Number");
                d.Name = Str(mo, "FriendlyName");
                d.Serial = Str(mo, "SerialNumber");
                d.DevicePath = Str(mo, "Path");
                d.Size = Num(mo, "Size");
                long st = Num(mo, "PartitionStyle");
                d.Style = st == 1 ? "MBR" : st == 2 ? "GPT" : "RAW";
                d.Bus = BusName((int)Num(mo, "BusType"));
                d.IsOffline = Flag(mo, "IsOffline");
                d.IsReadOnly = Flag(mo, "IsReadOnly");
                if (!pe && (Flag(mo, "IsBoot") || Flag(mo, "IsSystem"))) { d.Protected = true; d.ProtectedWhy = "This PC's running Windows is on this disk."; }
                if (d.Size <= 0) continue;
                byNo[d.Number] = d; disks.Add(d);
            }

            // file system, label and free space of every volume, keyed by its \\?\Volume{...} path
            Dictionary<string, ManagementBaseObject> vols = new Dictionary<string, ManagementBaseObject>(StringComparer.OrdinalIgnoreCase);
            try { foreach (ManagementBaseObject v in Get(scope, "SELECT * FROM MSFT_Volume")) { string p = Str(v, "Path").TrimEnd('\\'); if (p.Length > 0) vols[p] = v; } }
            catch (Exception) { }

            foreach (ManagementBaseObject mo in Get(scope, "SELECT * FROM MSFT_Partition"))
            {
                PmDisk d;
                if (!byNo.TryGetValue((int)Num(mo, "DiskNumber"), out d)) continue;
                PmPart p = new PmPart();
                p.Number = (int)Num(mo, "PartitionNumber");
                p.Offset = Num(mo, "Offset");
                p.Size = Num(mo, "Size");
                p.Letter = Letter(mo);
                p.MbrType = (int)Num(mo, "MbrType");
                p.GptType = Str(mo, "GptType");
                p.IsActive = Flag(mo, "IsActive");
                p.IsHidden = Flag(mo, "IsHidden");
                p.IsBoot = Flag(mo, "IsBoot");
                p.IsSystem = Flag(mo, "IsSystem");
                p.IsExtended = p.MbrType == 5 || p.MbrType == 15;
                string[] paths = null;
                try { paths = mo["AccessPaths"] as string[]; } catch (Exception) { }
                if (paths != null)
                    foreach (string ap in paths)
                    {
                        ManagementBaseObject v;
                        if (ap != null && vols.TryGetValue(ap.TrimEnd('\\'), out v))
                        {
                            p.FileSystem = Str(v, "FileSystem");
                            p.Label = Str(v, "FileSystemLabel");
                            if (Num(v, "Size") > 0) p.Free = Num(v, "SizeRemaining");
                        }
                    }
                if (!pe && (p.IsBoot || p.IsSystem)) { p.Protected = true; p.ProtectedWhy = "the running Windows starts from it"; }
                if (p.Letter != '\0' && p.Letter == winLetter) { p.Protected = true; p.ProtectedWhy = "it is this PC's running Windows"; }
                if (p.Letter != '\0' && p.Letter == appLetter) { p.Protected = true; p.ProtectedWhy = "DriveCloner is running from it"; }
                d.Parts.Add(p);
            }

            foreach (PmDisk d in disks)
            {
                foreach (PmPart p in d.Parts)
                    if (p.Protected && !d.Protected) { d.Protected = true; d.ProtectedWhy = (p.Letter != '\0' ? p.Letter + ": - " : "A partition here - ") + p.ProtectedWhy + "."; }
                AddFreeSpace(d);
            }
            disks.Sort(delegate(PmDisk a, PmDisk b) { return a.Number.CompareTo(b.Number); });
            return disks;
        }

        // Mark logical partitions and fill the gaps between partitions with free-space entries.
        public static void AddFreeSpace(PmDisk d)
        {
            d.Parts.RemoveAll(delegate(PmPart p) { return p.IsFree; });
            if (d.Blank || d.IsOffline) return;
            d.Parts.Sort(delegate(PmPart a, PmPart b) { return a.Offset.CompareTo(b.Offset); });
            PmPart ext = d.Parts.Find(delegate(PmPart p) { return p.IsExtended; });
            List<PmPart> top = new List<PmPart>(), inExt = new List<PmPart>();
            foreach (PmPart p in d.Parts)
            {
                if (ext != null && !p.IsExtended && p.Offset >= ext.Offset && p.Offset < ext.Offset + ext.Size) { p.IsLogical = true; inExt.Add(p); }
                else top.Add(p);
            }
            List<PmPart> gaps = new List<PmPart>();
            Gaps(top, MB, d.Size - (d.Style == "GPT" ? MB : 0), false, gaps);
            if (ext != null) Gaps(inExt, ext.Offset + MB, ext.Offset + ext.Size, true, gaps);
            d.Parts.AddRange(gaps);
            d.Parts.Sort(delegate(PmPart a, PmPart b)
            {
                int c = a.Offset.CompareTo(b.Offset);
                return c != 0 ? c : (a.IsExtended ? -1 : b.IsExtended ? 1 : 0);
            });
        }

        private static void Gaps(List<PmPart> parts, long start, long end, bool inExt, List<PmPart> into)
        {
            long cur = start;
            foreach (PmPart p in parts)
            {
                if (p.Offset - cur >= MinGap) into.Add(new PmPart { IsFree = true, InExtended = inExt, Offset = cur, Size = p.Offset - cur });
                // a logical drive after another one needs room for its own extended boot record (EBR) in front
                cur = Math.Max(cur, p.Offset + p.Size + (inExt ? MB : 0));
            }
            if (end - cur >= MinGap) into.Add(new PmPart { IsFree = true, InExtended = inExt, Offset = cur, Size = end - cur });
        }

        // The smallest and largest size Windows can resize the partition to (shrink stops at unmovable files).
        public static void SupportedSize(int disk, int part, out long min, out long max)
        {
            min = max = 0;
            ManagementScope scope = new ManagementScope(Ns);
            scope.Connect();
            string q = "SELECT * FROM MSFT_Partition WHERE DiskNumber=" + disk + " AND PartitionNumber=" + part;
            using (ManagementObjectSearcher s = new ManagementObjectSearcher(scope, new ObjectQuery(q)))
                foreach (ManagementObject mo in s.Get())
                {
                    ManagementBaseObject r = mo.InvokeMethod("GetSupportedSize", null, null);
                    if (r == null) continue;
                    min = Num(r, "SizeMin"); max = Num(r, "SizeMax");
                    long rv = Num(r, "ReturnValue");
                    if (rv != 0 || max <= 0) throw new IOException("Windows could not work out how far this partition can be resized (code " + rv + ").");
                    return;
                }
            throw new IOException("Partition " + part + " was not found on disk " + disk + ".");
        }

        private static IEnumerable<ManagementBaseObject> Get(ManagementScope scope, string query)
        {
            using (ManagementObjectSearcher s = new ManagementObjectSearcher(scope, new ObjectQuery(query)))
                foreach (ManagementBaseObject mo in s.Get()) yield return mo;
        }

        private static string Str(ManagementBaseObject mo, string n)
        {
            try { object o = mo[n]; return o == null ? "" : Convert.ToString(o, CultureInfo.InvariantCulture).Trim(); } catch (Exception) { return ""; }
        }
        private static long Num(ManagementBaseObject mo, string n)
        {
            try { object o = mo[n]; return o == null ? 0 : Convert.ToInt64(o, CultureInfo.InvariantCulture); } catch (Exception) { return 0; }
        }
        private static bool Flag(ManagementBaseObject mo, string n)
        {
            try { object o = mo[n]; return o != null && Convert.ToBoolean(o, CultureInfo.InvariantCulture); } catch (Exception) { return false; }
        }
        private static char Letter(ManagementBaseObject mo)
        {
            try
            {
                object o = mo["DriveLetter"];
                if (o == null) return '\0';
                char c = char.ToUpperInvariant(Convert.ToChar(o, CultureInfo.InvariantCulture));
                return c >= 'A' && c <= 'Z' ? c : '\0';
            }
            catch (Exception) { return '\0'; }
        }

        private static string BusName(int bus)
        {
            switch (bus)
            {
                case 1: return "SCSI"; case 3: return "ATA"; case 7: return "USB"; case 8: return "RAID"; case 9: return "iSCSI";
                case 10: return "SAS"; case 11: return "SATA"; case 12: return "SD card"; case 13: return "MMC"; case 14: return "Virtual";
                case 15: return "Virtual disk file"; case 16: return "Storage Spaces"; case 17: return "NVMe";
                default: return "Internal";
            }
        }

        // Drive letters nobody uses right now, for the letter pickers.
        public static List<char> FreeLetters()
        {
            List<char> free = new List<char>();
            bool[] used = new bool[26];
            try { foreach (string drive in Environment.GetLogicalDrives()) { char c = char.ToUpperInvariant(drive[0]); if (c >= 'A' && c <= 'Z') used[c - 'A'] = true; } }
            catch (Exception) { }
            for (char c = 'D'; c <= 'Z'; c++) if (!used[c - 'A']) free.Add(c);
            return free;
        }
    }

    // The changes, each one diskpart script. Before it runs, the disk is read again and must still be the same one
    // the user picked, with the partition at the same place, so a re-plugged USB stick can never take the hit.
    internal static class PartitionOps
    {
        public static Func<string, string> Runner = RunDiskpart;   // screenshots / tests: no diskpart

        public static string Mb(long bytes) { return (bytes / PartitionTable.MB).ToString(CultureInfo.InvariantCulture); }

        private static string Sel(PmDisk d, PmPart p)
        {
            string s = "select disk " + d.Number.ToString(CultureInfo.InvariantCulture) + "\r\n";
            if (p != null && !p.IsFree) s += "select partition " + p.Number.ToString(CultureInfo.InvariantCulture) + "\r\n";
            return s;
        }

        public static string SafeLabel(string label, string fs)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in (label ?? "").Trim())
                if (c >= ' ' && "\"*/:<>?\\|+,.;=[]".IndexOf(c) < 0) sb.Append(c);
            int max = fs == "NTFS" ? 32 : 11;
            string s = sb.ToString();
            return s.Length > max ? s.Substring(0, max) : s;
        }

        private static string FormatLine(string fs, string label, bool quick)
        {
            string l = SafeLabel(label, fs);
            return "format fs=" + fs.ToLowerInvariant() + (l.Length > 0 ? " label=\"" + l + "\"" : "") + (quick ? " quick" : "") + " override\r\n";
        }

        public static string Create(PmDisk d, PmPart gap, long sizeMb, string kind, string fs, string label, char letter)
        {
            long startKb = ((gap.Offset + PartitionTable.MB - 1) / PartitionTable.MB) * 1024;   // 1 MB aligned
            long maxMb = (gap.Offset + gap.Size) / PartitionTable.MB - startKb / 1024;
            StringBuilder s = new StringBuilder(Sel(d, null));
            string what = kind == "efi" ? "efi" : (gap.InExtended ? "logical" : "primary");
            s.Append("create partition ").Append(what);
            // diskpart refuses "create partition logical offset=..." without a size ("not enough usable space"),
            // and a logical drive that reaches the very end of the extended partition: give it a size 1 MB short.
            if (what == "logical") sizeMb = Math.Min(sizeMb, maxMb - 1);
            if (sizeMb < maxMb) s.Append(" size=").Append(sizeMb.ToString(CultureInfo.InvariantCulture));
            s.Append(" offset=").Append(startKb.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            if (kind == "efi") fs = "FAT32";
            if (fs != null) s.Append(FormatLine(fs, kind == "efi" && string.IsNullOrEmpty(label) ? "SYSTEM" : label, true));
            if (kind != "efi") s.Append(letter != '\0' ? "assign letter=" + letter + "\r\n" : "assign\r\n");
            return s.ToString();
        }

        public static string Format(PmDisk d, PmPart p, string fs, string label, bool quick, bool giveLetter)
        {
            string s = Sel(d, p) + FormatLine(fs, label, quick);
            if (giveLetter && p.Letter == '\0') s += "assign\r\n";
            return s;
        }

        public static string Delete(PmDisk d, PmPart p) { return Sel(d, p) + "delete partition override\r\n"; }

        public static string Resize(PmDisk d, PmPart p, long newMb)
        {
            long cur = p.Size / PartitionTable.MB;
            if (newMb < cur) return Sel(d, p) + "shrink desired=" + (cur - newMb) + " minimum=" + (cur - newMb) + "\r\n";
            return Sel(d, p) + "extend size=" + (newMb - cur) + "\r\n";
        }

        public static string SetLetter(PmDisk d, PmPart p, char letter)
        {
            string s = Sel(d, p);
            if (p.Letter != '\0') s += "remove letter=" + p.Letter + "\r\n";
            if (letter != '\0') s += "assign letter=" + letter + "\r\n";
            return s;
        }

        public static string Erase(PmDisk d, string style)
        {
            return Sel(d, null) + "online disk noerr\r\nattributes disk clear readonly noerr\r\nclean\r\nconvert " + style.ToLowerInvariant() + "\r\n";
        }

        public static string Online(PmDisk d) { return Sel(d, null) + "online disk\r\nattributes disk clear readonly noerr\r\n"; }

        // Re-read the disk and make sure it is still the one (and the partition the same) the user picked.
        public static void Check(PmDisk picked, PmPart part)
        {
            PmDisk now = PartitionTable.Read().Find(delegate(PmDisk x) { return x.Number == picked.Number; });
            if (now == null || now.Identity != picked.Identity)
                throw new IOException("Disk " + picked.Number + " is not the same disk any more (was it unplugged or swapped?). Nothing was changed - press Refresh.");
            if (part != null && !part.IsFree)
            {
                PmPart p = now.Parts.Find(delegate(PmPart x) { return !x.IsFree && x.Number == part.Number; });
                if (p == null || p.Offset != part.Offset)
                    throw new IOException("The partition layout of disk " + picked.Number + " changed. Nothing was changed - press Refresh.");
            }
        }

        public static string Run(PmDisk d, PmPart p, string script)
        {
            Check(d, p);
            return Runner(script + "rescan\r\n");
        }

        private static string RunDiskpart(string commands)
        {
            string script = Path.Combine(Path.GetTempPath(), "drivecloner-pm-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(script, commands, Encoding.ASCII);
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("diskpart.exe", "/s \"" + script + "\"");
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                using (Process pr = Process.Start(psi))
                {
                    string output = pr.StandardOutput.ReadToEnd();
                    pr.WaitForExit();
                    if (pr.ExitCode != 0) throw new IOException("diskpart stopped with an error:\r\n\r\n" + Tail(output));
                    return output;
                }
            }
            finally { try { File.Delete(script); } catch (Exception) { } }
        }

        private static string Tail(string output)
        {
            string[] lines = (output ?? "").Replace("\r", "").Trim().Split('\n');
            int from = Math.Max(0, lines.Length - 8);
            return string.Join("\r\n", lines, from, lines.Length - from).Trim();
        }
    }
}
