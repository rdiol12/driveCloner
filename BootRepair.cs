using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace DriveCloner
{
    // Full boot repair ("Windows doesn't start"). Built only on Windows' own boot tools, the same ones Microsoft's
    // Startup Repair and "bootrec /rebuildbcd" use underneath:
    //   - scan:   every drive is searched for Windows installs (also on partitions without a drive letter) and for its
    //             boot partition (the EFI partition on GPT, the active partition on MBR), which is mounted and checked;
    //   - EFI:    a damaged EFI partition is re-formatted FAT32, a missing one is re-created in free space - or in 300 MB
    //             shrunk off the end of the Windows partition (diskpart);
    //   - menu:   the old boot menu (BCD) is saved, optionally started fresh, and bcdboot adds EVERY Windows found, the chosen
    //             one last so it is the default;
    //   - legacy: on MBR disks the active flag is set and bootsect /nt60 /mbr rewrites the MBR and boot sector code;
    //   - extra:  chkdsk /f first, DISM /RevertPendingActions (boot loops after a failed update), offline sfc.
    // Never touches a partition that holds Windows or files, except the shrink, and only after the user ticked a box.
    internal sealed class BootPart
    {
        public int Disk, Number;
        public long Offset, Size;
        public string GptType = "";
        public int MbrType;
        public bool Active;
        public char Letter;         // '\0' = none
        public bool TempLetter;     // given by the scan; taken away again afterwards
        public string Fs = "";      // "FAT32", "NTFS", "RAW", "" = not looked at

        public bool IsEsp
        {
            get { return GptType.IndexOf("c12a7328-f81f-11d2-ba4b-00a0c93ec93b", StringComparison.OrdinalIgnoreCase) >= 0 || MbrType == 0xEF; }
        }
        public bool IsBasicData
        {
            get
            {
                if (GptType.Length > 0) return GptType.IndexOf("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7", StringComparison.OrdinalIgnoreCase) >= 0;
                return MbrType == 0x07 || MbrType == 0x0B || MbrType == 0x0C || MbrType == 0x06 || MbrType == 0x0E;
            }
        }
    }

    internal sealed class WinInstall
    {
        public string Root = "";            // "C:\"
        public int Disk = -1, Part;
        public string Name = "Windows";     // "Windows 11"
        public string Build = "";           // "26100"
        public Version FileVersion = new Version(0, 0);
        public bool Uefi, Bios;             // has winload.efi / winload.exe
        public bool Running;                // the Windows DriveCloner runs on right now (never in the rescue USB)
        public long Free, Size;

        public string Short { get { return Root.TrimEnd('\\') + " " + Name + (Build.Length > 0 ? " (build " + Build + ")" : ""); } }
        public override string ToString() { return Short + (Running ? " - this Windows" : ""); }
    }

    internal sealed class BootDisk
    {
        public DiskInfo Info;
        public readonly List<BootPart> Parts = new List<BootPart>();
        public readonly List<WinInstall> Windows = new List<WinInstall>();
        public readonly List<string> Locked = new List<string>();   // BitLocker-locked volumes ("D:", "partition 3")
        public BootPart Esp;             // GPT: the EFI partition. MBR: the active partition.
        public string EspState = "";     // "ok", "missing", "damaged", "none" (MBR without active partition)
        public string BcdState = "";     // "ok", "missing", "damaged", "" = not checked
        public int BcdEntries;           // Windows entries in that boot menu
        public long LargestFree;         // biggest unpartitioned gap, bytes
        public bool Gpt { get { return (Info.Style ?? "").ToUpperInvariant().Contains("GPT"); } }
        public bool HostsRunning
        {
            get { foreach (WinInstall w in Windows) if (w.Running) return true; return Info.HostsWindows && !WinPeBuilder.IsWinPe(); }
        }

        public override string ToString()
        {
            return "Disk " + Info.Number + "  -  " + (Info.Name.Length > 0 ? Info.Name : "drive") + "  -  " + Util.Size(Info.Size) + "  -  " + (Gpt ? "GPT" : "MBR");
        }
    }

    internal sealed class BootScan
    {
        public readonly List<BootDisk> Disks = new List<BootDisk>();
        public string Firmware = "UEFI";     // how THIS PC started: "UEFI" or "BIOS"
        public bool InRescue;
        public readonly List<string> Notes = new List<string>();

        public List<WinInstall> AllWindows()
        {
            List<WinInstall> all = new List<WinInstall>();
            foreach (BootDisk d in Disks) all.AddRange(d.Windows);
            return all;
        }

        public BootDisk DiskOf(WinInstall w)
        {
            foreach (BootDisk d in Disks) if (d.Info.Number == w.Disk) return d;
            return null;
        }
    }

    internal sealed class BootOptions
    {
        public BootDisk Disk;                                           // the disk the PC boots from
        public WinInstall Default;                                      // starts by default
        public List<WinInstall> Entries = new List<WinInstall>();       // all in the menu, Default included
        public bool Fresh;                                              // start the boot menu (BCD) from scratch
        public bool AllowPartitionChange;                               // the user agreed to format/create/shrink
        public bool Chkdsk = true;
        public bool RevertUpdates;
        public bool Sfc;
    }

    internal enum EspAction { Use, Format, Create, ShrinkCreate, Active, SetActive }

    internal sealed class BootPlan
    {
        public EspAction Esp;
        public string Firmware = "UEFI";                        // what bcdboot /f gets
        public readonly List<string> Steps = new List<string>();
        public readonly List<string> Risky = new List<string>();    // need the "I understand" box
        public readonly List<string> Blockers = new List<string>(); // repair can't run
        public readonly List<string> Notes = new List<string>();
        public BootPart WinPart;                                // for ShrinkCreate / SetActive
    }

    internal static class BootRepair
    {
        public const int EspMb = 260;            // Microsoft's minimum for 4K-sector disks; fine for 512 too
        public const int ShrinkMb = 300;
        public const string BackupFolder = "DriveCloner-BootBackup";

        // The scan is swapped out by the screenshot harness (no Windows there).
        public static Func<BootScan> ScanProvider = ScanWindows;

        private static readonly List<BootPart> tempLetters = new List<BootPart>();

        private static string Sys(string exe) { return Path.Combine(Environment.SystemDirectory, exe); }

        // ================================================= scan =========================================================

        public static BootScan Scan() { return ScanProvider(); }

        private static BootScan ScanWindows()
        {
            RemoveTempLetters();
            BootScan scan = new BootScan();
            scan.InRescue = WinPeBuilder.IsWinPe();
            scan.Firmware = FirmwareType();
            Dictionary<string, BootPart> extra = PartitionDetails();
            string running = "";
            if (!scan.InRescue) { try { running = (Path.GetPathRoot(Environment.SystemDirectory) ?? "").ToUpperInvariant(); } catch (Exception) { } }

            foreach (DiskInfo di in Inventory.List())
            {
                if (di.Bus == "USB" && di.HostsWindows == false && scan.InRescue && IsRescueStick(di)) continue;
                BootDisk d = new BootDisk();
                d.Info = di;
                foreach (PartInfo pi in di.Parts)
                {
                    BootPart p;
                    if (!extra.TryGetValue(di.Number + "/" + pi.Number, out p)) { p = new BootPart(); p.Disk = di.Number; p.Number = pi.Number; }
                    p.Offset = pi.Offset; p.Size = pi.Size; p.Letter = pi.Letter;
                    d.Parts.Add(p);
                }
                d.LargestFree = LargestGap(d);

                foreach (BootPart p in d.Parts)
                {
                    if (p.IsEsp || p.Size < 8L * 1024 * 1024 * 1024) continue;
                    if (!p.IsBasicData && p.MbrType != 0 && p.GptType.Length == 0) continue;
                    bool given = false;
                    if (p.Letter == '\0')
                    {
                        if (!p.IsBasicData) continue;
                        if (!AssignLetter(p)) continue;
                        given = true;
                    }
                    string root = p.Letter + ":\\";
                    WinInstall w = ReadWindows(root);
                    if (w != null)
                    {
                        w.Disk = d.Info.Number; w.Part = p.Number;
                        w.Running = running.Length > 0 && string.Equals(root, running, StringComparison.OrdinalIgnoreCase);
                        d.Windows.Add(w);
                        continue;                           // a temporary letter stays until the repair is over
                    }
                    if (IsBitLockerLocked(p.Letter)) d.Locked.Add(given ? "partition " + p.Number : p.Letter + ":");
                    if (given) RemoveLetter(p);
                }

                CheckBootPartition(d);
                if (d.Windows.Count == 0 && d.Esp == null && d.Locked.Count == 0) continue;   // data-only disks are left out
                scan.Disks.Add(d);
            }
            return scan;
        }

        // The DriveCloner stick itself (rescue boot media) has no business in the list.
        private static bool IsRescueStick(DiskInfo di)
        {
            foreach (PartInfo p in di.Parts)
                if (p.Letter != '\0' && (File.Exists(p.Letter + @":\ventoy\ventoy.json") || File.Exists(p.Letter + @":\sources\boot.wim"))) return true;
            return false;
        }

        // Finds and checks the boot partition: GPT -> EFI partition (mounted, FAT32?, BCD readable?); MBR -> active one.
        private static void CheckBootPartition(BootDisk d)
        {
            if (d.Gpt)
            {
                foreach (BootPart p in d.Parts) if (p.IsEsp) { d.Esp = p; break; }
                if (d.Esp == null) { d.EspState = "missing"; return; }
            }
            else
            {
                foreach (BootPart p in d.Parts) if (p.Active) { d.Esp = p; break; }
                if (d.Esp == null) { d.EspState = "none"; return; }
            }
            bool given = false;
            if (d.Esp.Letter == '\0') { if (!AssignLetter(d.Esp)) { d.EspState = "damaged"; return; } given = true; }
            try
            {
                d.Esp.Fs = FileSystem(d.Esp.Letter);
                bool fat = d.Esp.Fs.StartsWith("FAT", StringComparison.OrdinalIgnoreCase);
                d.EspState = (d.Gpt ? fat : (fat || d.Esp.Fs == "NTFS")) ? "ok" : "damaged";
                if (d.EspState == "ok")
                {
                    string bcd = BcdPath(d.Esp.Letter, d.Gpt);
                    if (!File.Exists(bcd)) d.BcdState = "missing";
                    else
                    {
                        StringBuilder o = new StringBuilder();
                        int rc = -1;
                        try { rc = Proc.Run(Sys("bcdedit.exe"), "/store \"" + bcd + "\" /enum osloader", null, null, o); } catch (Exception) { }
                        d.BcdState = rc == 0 ? "ok" : "damaged";
                        if (rc == 0) d.BcdEntries = Regex.Matches(o.ToString(), @"\\winload\.(efi|exe)", RegexOptions.IgnoreCase).Count;
                    }
                }
            }
            finally { if (given) RemoveLetter(d.Esp); }
        }

        public static string BcdPath(char letter, bool gpt)
        {
            return letter + (gpt ? @":\EFI\Microsoft\Boot\BCD" : @":\Boot\BCD");
        }

        private static WinInstall ReadWindows(string root)
        {
            try
            {
                string win = Path.Combine(root, "Windows");
                if (!File.Exists(Path.Combine(win, @"System32\config\SYSTEM"))) return null;
                WinInstall w = new WinInstall();
                w.Root = root;
                w.Uefi = File.Exists(Path.Combine(win, @"System32\winload.efi"));
                w.Bios = File.Exists(Path.Combine(win, @"System32\winload.exe"));
                if (!w.Uefi && !w.Bios) return null;                 // XP and older: bcdboot can't add them
                string kernel = Path.Combine(win, @"System32\ntoskrnl.exe");
                if (File.Exists(kernel))
                {
                    FileVersionInfo fv = FileVersionInfo.GetVersionInfo(kernel);
                    w.FileVersion = new Version(fv.FileMajorPart, fv.FileMinorPart, fv.FileBuildPart, fv.FilePrivatePart);
                    w.Build = fv.FileBuildPart.ToString(CultureInfo.InvariantCulture);
                    w.Name = NameFor(w.FileVersion, File.Exists(Path.Combine(win, @"System32\ServerManager.exe")));
                }
                try { DriveInfo di = new DriveInfo(root); w.Free = di.AvailableFreeSpace; w.Size = di.TotalSize; } catch (Exception) { }
                return w;
            }
            catch (Exception) { return null; }
        }

        public static string NameFor(Version v, bool server)
        {
            if (server) return "Windows Server";
            if (v.Major >= 10) return v.Build >= 22000 ? "Windows 11" : "Windows 10";
            if (v.Major == 6 && v.Minor == 3) return "Windows 8.1";
            if (v.Major == 6 && v.Minor == 2) return "Windows 8";
            if (v.Major == 6 && v.Minor == 1) return "Windows 7";
            if (v.Major == 6 && v.Minor == 0) return "Windows Vista";
            return "Windows";
        }

        private static string FileSystem(char letter)
        {
            try { DriveInfo di = new DriveInfo(letter + ":\\"); return di.IsReady ? di.DriveFormat : "RAW"; }
            catch (Exception) { return "RAW"; }
        }

        private static long LargestGap(BootDisk d)
        {
            List<BootPart> parts = new List<BootPart>(d.Parts);
            parts.Sort(delegate(BootPart a, BootPart b) { return a.Offset.CompareTo(b.Offset); });
            long mb = 1024 * 1024, at = mb, best = 0;
            long end = d.Info.Size - (d.Gpt ? mb : 0);
            foreach (BootPart p in parts)
            {
                if (p.Offset > at) best = Math.Max(best, p.Offset - at);
                at = Math.Max(at, p.Offset + p.Size);
            }
            if (end > at) best = Math.Max(best, end - at);
            return best;
        }

        // GptType / MbrType / IsActive are not in Inventory's DiskInfo, so they come from the same WMI class here.
        private static Dictionary<string, BootPart> PartitionDetails()
        {
            Dictionary<string, BootPart> map = new Dictionary<string, BootPart>();
            try
            {
                ManagementScope scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
                scope.Connect();
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT DiskNumber, PartitionNumber, GptType, MbrType, IsActive FROM MSFT_Partition")))
                {
                    foreach (ManagementBaseObject mo in s.Get())
                    {
                        BootPart p = new BootPart();
                        p.Disk = Convert.ToInt32(mo["DiskNumber"], CultureInfo.InvariantCulture);
                        p.Number = Convert.ToInt32(mo["PartitionNumber"], CultureInfo.InvariantCulture);
                        object g = mo["GptType"]; p.GptType = g == null ? "" : g.ToString();
                        object m = mo["MbrType"]; p.MbrType = m == null ? 0 : Convert.ToInt32(m, CultureInfo.InvariantCulture);
                        object a = mo["IsActive"]; p.Active = a != null && Convert.ToBoolean(a, CultureInfo.InvariantCulture);
                        map[p.Disk + "/" + p.Number] = p;
                    }
                }
            }
            catch (Exception) { }
            return map;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFirmwareType(out uint type);

        public static string FirmwareType()
        {
            try { uint t; if (GetFirmwareType(out t)) return t == 2 ? "UEFI" : "BIOS"; } catch (Exception) { }
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control"))
                {
                    object v = k == null ? null : k.GetValue("PEFirmwareType");
                    if (v != null) return Convert.ToInt32(v, CultureInfo.InvariantCulture) == 2 ? "UEFI" : "BIOS";
                }
            }
            catch (Exception) { }
            return "UEFI";
        }

        // BitLocker writes "-FVE-FS-" where NTFS writes "NTFS    " in the volume's first sector.
        private static bool IsBitLockerLocked(char letter)
        {
            if (letter == '\0') return false;
            try
            {
                using (SafeFileHandle h = Native.CreateFileW(@"\\.\" + letter + ":", Native.GENERIC_READ, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE,
                                                             IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) return false;
                    byte[] b = new byte[4096]; uint read;
                    if (!Native.ReadFile(h, b, (uint)b.Length, out read, IntPtr.Zero) || read < 11) return false;
                    return Encoding.ASCII.GetString(b, 3, 8) == "-FVE-FS-" && FileSystem(letter) == "RAW";
                }
            }
            catch (Exception) { return false; }
        }

        // ============================================ drive letters ======================================================

        public static char FreeLetter()
        {
            HashSet<char> used = new HashSet<char>();
            foreach (DriveInfo di in DriveInfo.GetDrives()) used.Add(char.ToUpperInvariant(di.Name[0]));
            lock (tempLetters) foreach (BootPart p in tempLetters) used.Add(p.Letter);
            foreach (char c in "SRQPONMLKJTUVWYZ") if (!used.Contains(c)) return c;
            return '\0';
        }

        private static bool AssignLetter(BootPart p)
        {
            char c = FreeLetter();
            if (c == '\0') return false;
            string o;
            int rc = DiskPart("select disk " + p.Disk + "\r\nselect partition " + p.Number + "\r\nassign letter=" + c + "\r\n", out o);
            if (rc != 0) return false;
            if (!Directory.Exists(c + ":\\"))
            {
                // a letter on a volume that can't be read (wiped, RAW): take it away again instead of leaving it behind
                DiskPart("select disk " + p.Disk + "\r\nselect partition " + p.Number + "\r\nremove letter=" + c + " noerr\r\n", out o);
                return false;
            }
            p.Letter = c; p.TempLetter = true;
            lock (tempLetters) tempLetters.Add(p);
            return true;
        }

        private static void RemoveLetter(BootPart p)
        {
            if (!p.TempLetter || p.Letter == '\0') return;
            string o;
            DiskPart("select disk " + p.Disk + "\r\nselect partition " + p.Number + "\r\nremove letter=" + p.Letter + " noerr\r\n", out o);
            lock (tempLetters) tempLetters.Remove(p);
            p.Letter = '\0'; p.TempLetter = false;
        }

        // Takes away every drive letter the scan or the repair gave (the Repair window calls it when it is closed).
        public static void RemoveTempLetters()
        {
            List<BootPart> all;
            lock (tempLetters) all = new List<BootPart>(tempLetters);
            foreach (BootPart p in all) { try { RemoveLetter(p); } catch (Exception) { } }
        }

        private static int DiskPart(string commands, out string output)
        {
            string script = Path.Combine(Path.GetTempPath(), "drivecloner-boot-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(script, commands, Encoding.ASCII);
            try
            {
                StringBuilder o = new StringBuilder();
                int rc = Proc.Run(Sys("diskpart.exe"), "/s \"" + script + "\"", null, null, o);
                output = o.ToString();
                return rc;
            }
            finally { try { File.Delete(script); } catch (Exception) { } }
        }

        // ================================================= plan =========================================================

        // Recommended choices for a scan: the disk of the newest Windows (preferring disks the PC can boot in its mode).
        public static BootOptions Recommend(BootScan scan)
        {
            BootOptions o = new BootOptions();
            WinInstall best = null;
            foreach (WinInstall w in scan.AllWindows())
            {
                if (best == null) { best = w; continue; }
                bool wFits = Fits(scan, w), bFits = Fits(scan, best);
                if (wFits != bFits) { if (wFits) best = w; continue; }
                if (w.FileVersion > best.FileVersion) best = w;
            }
            o.Default = best;
            o.Disk = best != null ? scan.DiskOf(best) : (scan.Disks.Count > 0 ? scan.Disks[0] : null);
            if (best != null) o.Entries.AddRange(scan.AllWindows());
            if (o.Disk != null) o.Fresh = o.Disk.BcdState != "ok" || o.Disk.EspState != "ok";
            return o;
        }

        private static bool Fits(BootScan scan, WinInstall w)
        {
            BootDisk d = scan.DiskOf(w);
            return d != null && (d.Gpt == (scan.Firmware == "UEFI"));
        }

        public static BootPlan Plan(BootScan scan, BootOptions o)
        {
            BootPlan p = new BootPlan();
            if (o.Disk == null || o.Default == null)
            {
                p.Blockers.Add(scan.AllWindows().Count == 0
                    ? "No Windows was found on any drive. If it is encrypted with BitLocker, unlock it first (Tools > Unlock a BitLocker drive)."
                    : "Choose the Windows that should start.");
                return p;
            }
            BootDisk d = o.Disk;
            bool running = d.HostsRunning;
            p.Firmware = d.Gpt ? "UEFI" : "BIOS";
            if (d.Gpt && scan.Firmware == "BIOS")
                p.Notes.Add("This PC was started in Legacy/CSM mode, but disk " + d.Info.Number + " is GPT: it will start once the PC's firmware is set to UEFI.");
            if (!d.Gpt && scan.Firmware == "UEFI")
                p.Notes.Add("Disk " + d.Info.Number + " is MBR (Legacy): turn on CSM/Legacy in the firmware, or convert it with Tools > Convert to UEFI (GPT).");
            foreach (WinInstall w in o.Entries)
                if (d.Gpt ? !w.Uefi : !w.Bios)
                    p.Blockers.Add(w.Short + " has no " + (d.Gpt ? "UEFI" : "Legacy") + " boot loader, so it can't go in this disk's boot menu. Untick it.");

            // ---- the boot partition ----
            if (o.Chkdsk)
                foreach (WinInstall w in o.Entries)
                    if (!w.Running) p.Steps.Add("Check " + w.Root.TrimEnd('\\') + " for errors and fix them (chkdsk).");
            if (o.RevertUpdates)
            {
                if (o.Default.Running) p.Notes.Add("Undoing unfinished updates only works on a Windows that is not running - use the rescue USB.");
                else p.Steps.Add("Undo unfinished Windows updates on " + o.Default.Root.TrimEnd('\\') + " (DISM /RevertPendingActions).");
            }
            if (o.Sfc)
            {
                if (o.Default.Running) p.Notes.Add("For this Windows, run \"sfc /scannow\" in an administrator command prompt instead.");
                else p.Steps.Add("Repair Windows system files on " + o.Default.Root.TrimEnd('\\') + " (sfc /scannow, offline - can take 15 minutes).");
            }

            string dn = "disk " + d.Info.Number;
            if (d.Gpt)
            {
                if (d.EspState == "ok") { p.Esp = EspAction.Use; p.Steps.Add("Use the EFI partition on " + dn + " (" + Util.Size(d.Esp.Size) + ", " + d.Esp.Fs + ")."); }
                else if (d.EspState == "damaged")
                {
                    p.Esp = EspAction.Format;
                    Risk(p, "Format the damaged EFI partition on " + dn + " as FAT32 (anything still on it - other boot loaders - is lost).");
                    if (running) p.Blockers.Add("The EFI partition of the Windows you are running can't be formatted from inside it. Start the PC from the DriveCloner rescue USB and repair from there.");
                }
                else
                {
                    WinInstall onDisk = o.Default.Disk == d.Info.Number ? o.Default : (d.Windows.Count > 0 ? d.Windows[0] : null);
                    if (d.LargestFree >= (EspMb + 2) * 1024L * 1024)
                    {
                        p.Esp = EspAction.Create;
                        Risk(p, "Create a new " + EspMb + " MB EFI partition in the free space on " + dn + ".");
                    }
                    else if (onDisk != null)
                    {
                        p.Esp = EspAction.ShrinkCreate;
                        foreach (BootPart bp in d.Parts) if (bp.Number == onDisk.Part) p.WinPart = bp;
                        Risk(p, "Shrink " + onDisk.Root.TrimEnd('\\') + " by " + ShrinkMb + " MB and create a new EFI partition there (files are kept).");
                        if (onDisk.Free < 2L * 1024 * 1024 * 1024) p.Blockers.Add(onDisk.Root.TrimEnd('\\') + " needs at least 2 GB free space for the new EFI partition.");
                    }
                    else p.Blockers.Add(dn + " has no EFI partition, no free space and no Windows to make room on.");
                    if (running) p.Blockers.Add("The boot partition of the Windows you are running can't be re-created from inside it. Start from the DriveCloner rescue USB.");
                }
            }
            else
            {
                if (d.EspState == "ok") { p.Esp = EspAction.Active; p.Steps.Add("Use the active partition on " + dn + " (" + Util.Size(d.Esp.Size) + ", " + d.Esp.Fs + ")."); }
                else
                {
                    p.Esp = EspAction.SetActive;
                    WinInstall onDisk = o.Default.Disk == d.Info.Number ? o.Default : (d.Windows.Count > 0 ? d.Windows[0] : null);
                    if (onDisk == null) p.Blockers.Add(dn + " has no usable boot partition and no Windows on it.");
                    else
                    {
                        foreach (BootPart bp in d.Parts) if (bp.Number == onDisk.Part) p.WinPart = bp;
                        Risk(p, "Mark " + onDisk.Root.TrimEnd('\\') + " as the active (boot) partition of " + dn + ".");
                    }
                }
            }
            if (d.BcdState == "ok" || d.BcdState == "damaged")
                p.Steps.Add("Save a copy of the current boot menu to " + o.Default.Root + BackupFolder + ".");
            if (o.Fresh && running) p.Notes.Add("Inside the running Windows the boot menu can't be started fresh, so its entries are added and updated instead.");
            else if (o.Fresh && (d.BcdState == "ok" || d.BcdState == "damaged")) p.Steps.Add("Start the boot menu fresh (removes old entries, also ones for other systems).");
            List<WinInstall> order = Order(o);
            foreach (WinInstall w in order)
                p.Steps.Add((w == o.Default ? "Add " + w.Short + " as the DEFAULT" : "Add " + w.Short) + " to the boot menu (bcdboot /f " + p.Firmware + ").");
            if (!d.Gpt) p.Steps.Add("Rewrite the master boot record and boot sector code (bootsect /nt60 /mbr).");
            // bcdboot /s (always used here) leaves the firmware boot list alone - checked in CI - and writes \EFI\Boot\bootx64.efi,
            // which UEFI firmware starts from a disk with no boot entry of its own.
            if (d.Gpt && scan.Firmware == "UEFI") p.Notes.Add("The PC's boot list in its firmware is not changed. If the PC does not start Windows by itself, pick the disk (or \"Windows Boot Manager\") in its boot menu once.");
            if (o.Entries.Count > 1) p.Notes.Add("With " + o.Entries.Count + " systems in the menu, the PC shows a choice for 10 seconds at every start.");
            return p;
        }

        private static void Risk(BootPlan p, string text) { p.Risky.Add(text); p.Steps.Add(text); }

        // bcdboot run order: the others oldest first (each with /d, so it doesn't take the default), the default LAST.
        public static List<WinInstall> Order(BootOptions o)
        {
            List<WinInstall> rest = new List<WinInstall>();
            foreach (WinInstall w in o.Entries) if (w != o.Default) rest.Add(w);
            rest.Sort(delegate(WinInstall a, WinInstall b) { return a.FileVersion.CompareTo(b.FileVersion); });
            rest.Add(o.Default);
            return rest;
        }

        // ================================================= run ==========================================================

        public static string Run(Job j, BootScan scan, BootOptions o, BootPlan plan, List<string> problems)
        {
            j.ShowBytes = false;
            if (plan.Blockers.Count > 0) throw new IOException(plan.Blockers[0]);
            if (plan.Risky.Count > 0 && !o.AllowPartitionChange) throw new IOException("The partition change was not confirmed - nothing was changed.");
            BootDisk d = o.Disk;
            DiskInfo now = Inventory.Find(d.Info.Number);
            if (now == null || now.Identity != d.Info.Identity)
                throw new IOException("Disk " + d.Info.Number + " changed since the scan (unplugged or renumbered). Scan again - nothing was changed.");
            j.Note("Disk", d.ToString());
            j.Note("Default", o.Default.Short);
            StringBuilder done = new StringBuilder();
            try
            {
                // 1. file systems first, so the boot files land on a healthy volume
                if (o.Chkdsk)
                    foreach (WinInstall w in o.Entries)
                    {
                        if (w.Running) continue;
                        j.Begin("Checking " + w.Root.TrimEnd('\\') + " for errors (chkdsk)", 0);
                        int rc = Tool(j, Sys("chkdsk.exe"), w.Root.TrimEnd('\\') + " /f /x", null);
                        if (rc == 0 || rc == 1 || rc == 2) done.Append("Checked ").Append(w.Root.TrimEnd('\\')).Append(rc == 1 ? " - errors were found and fixed.\r\n" : " - no errors.\r\n");
                        else problems.Add("chkdsk could not finish on " + w.Root.TrimEnd('\\') + " (code " + rc + ").");
                    }
                if (o.RevertUpdates && !o.Default.Running)
                {
                    j.Begin("Undoing unfinished Windows updates", 0);
                    string scratch = Path.Combine(o.Default.Root, @"Windows\Temp");
                    int rc = Tool(j, Sys("dism.exe"), "/English /Image:" + o.Default.Root + " /ScratchDir:\"" + scratch + "\" /Cleanup-Image /RevertPendingActions", null);
                    if (rc == 0) done.Append("Unfinished updates were rolled back (they install again later).\r\n");
                    else problems.Add("DISM could not undo pending updates (code " + rc + ") - often there simply were none.");
                }
                if (o.Sfc && !o.Default.Running)
                {
                    if (!File.Exists(Sys("sfc.exe"))) problems.Add("sfc.exe is not in this rescue environment, so system files were not checked.");
                    else
                    {
                        j.Begin("Repairing Windows system files (sfc)", 0);
                        string root = o.Default.Root;
                        int rc = Tool(j, Sys("sfc.exe"), "/scannow /offbootdir=" + root + " /offwindir=" + root + "Windows", null);
                        if (rc == 0) done.Append("System files were checked (sfc). Its log: " + root + @"Windows\Logs\CBS\CBS.log" + "\r\n");
                        else problems.Add("sfc ended with code " + rc + " - see " + root + @"Windows\Logs\CBS\CBS.log.");
                    }
                }

                // 2. the boot partition
                j.Cancelable = false;   // from here on partitions and boot files change; stopping half-way is worse than finishing
                BootPart sys = PrepareBootPartition(j, d, plan, done);
                char s = sys.Letter;
                if (s == '\0') throw new IOException("The boot partition could not be given a drive letter, so no boot files were written.");
                if (o.Chkdsk && plan.Esp != EspAction.Format && plan.Esp != EspAction.Create && plan.Esp != EspAction.ShrinkCreate && !d.HostsRunning)
                {
                    j.Begin("Checking the boot partition (chkdsk)", 0);
                    int rc = Tool(j, Sys("chkdsk.exe"), s + ": /f /x", null);
                    if (rc != 0 && rc != 1 && rc != 2) problems.Add("chkdsk could not finish on the boot partition (code " + rc + ").");
                }

                // 3. save + optionally drop the old menu
                string bcd = BcdPath(s, d.Gpt);
                bool fresh = o.Fresh && !d.HostsRunning;   // the running Windows holds its boot menu open
                if (File.Exists(bcd))
                {
                    j.Begin("Saving the current boot menu", 0);
                    try
                    {
                        string dir = Path.Combine(o.Default.Root, BackupFolder + "\\" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
                        Directory.CreateDirectory(dir);
                        if (d.HostsRunning) { StringBuilder eo = new StringBuilder(); if (Proc.Run(Sys("bcdedit.exe"), "/export \"" + Path.Combine(dir, "BCD") + "\"", null, null, eo) != 0) throw new IOException(Proc.Tail(eo, 2)); }
                        else File.Copy(bcd, Path.Combine(dir, "BCD"), true);
                        StringBuilder list = new StringBuilder();
                        Proc.Run(Sys("bcdedit.exe"), "/store \"" + bcd + "\" /enum all /v", null, null, list);
                        File.WriteAllText(Path.Combine(dir, "boot-menu.txt"), list.ToString());
                        done.Append("The old boot menu was saved to ").Append(dir).Append(".\r\n");
                        j.Log("Saved the old boot menu (BCD) to " + dir);
                    }
                    catch (Exception ex) { if (fresh) throw new IOException("The old boot menu could not be saved, so it was left alone: " + ex.Message); problems.Add("The old boot menu could not be saved: " + ex.Message); }
                    if (fresh)
                    {
                        foreach (string f in new string[] { "", ".LOG", ".LOG1", ".LOG2" })
                        {
                            string path = bcd + f;
                            if (!File.Exists(path)) continue;
                            File.SetAttributes(path, FileAttributes.Normal);
                            File.Delete(path);
                        }
                        j.Log("Removed the old boot menu - bcdboot builds a new one.");
                    }
                }

                // 4. every Windows into the menu, the default last
                List<WinInstall> order = Order(o);
                for (int i = 0; i < order.Count; i++)
                {
                    WinInstall w = order[i];
                    bool last = i == order.Count - 1;
                    j.Begin("Adding " + w.Short + " to the boot menu", 0);
                    string args = "\"" + w.Root + "Windows\" /s " + s + ": /f " + plan.Firmware + (last ? "" : " /d");
                    int rc = Bcdboot(j, w, args);
                    if (rc != 0)
                    {
                        if (last) throw new IOException("bcdboot could not write the boot files for " + w.Short + " (code " + rc + "). See the log above.");
                        problems.Add("bcdboot could not add " + w.Short + " (code " + rc + ").");
                    }
                    else done.Append(last ? "Boot files written; default: " : "Added to the boot menu: ").Append(w.Short).Append(".\r\n");
                }

                // 5. legacy: MBR + boot sector code
                if (!d.Gpt)
                {
                    j.Begin("Rewriting the master boot record", 0);
                    string bootsect = FindBootsect();
                    if (bootsect != null)
                    {
                        int rc = Tool(j, bootsect, "/nt60 " + s + ": /mbr /force", null);
                        if (rc == 0) done.Append("Master boot record and boot sector rewritten (bootsect).\r\n");
                        else problems.Add("bootsect could not rewrite the boot code (code " + rc + ").");
                    }
                    else if (File.Exists(Sys("bootrec.exe")))
                    {
                        int rc = Tool(j, Sys("bootrec.exe"), "/fixmbr", null);
                        if (rc == 0) done.Append("Master boot record rewritten (bootrec /fixmbr).\r\n");
                        else problems.Add("bootrec /fixmbr failed (code " + rc + ").");
                    }
                    else problems.Add("bootsect.exe was not found, so the MBR code was not rewritten (the boot files are). Rebuild the rescue USB with the ADK installed to include it.");
                }

                if (o.Entries.Count > 1)
                {
                    StringBuilder bo = new StringBuilder();
                    string store = BcdPath(s, d.Gpt);
                    Proc.Run(Sys("bcdedit.exe"), "/store \"" + store + "\" /timeout 10", null, null, bo);
                    done.Append("The boot menu waits 10 seconds for a choice.\r\n");
                }
            }
            finally
            {
                RemoveTempLetters();
            }
            return done.ToString();
        }

        // Formats / creates / picks the boot partition and gives it a drive letter (temporary unless it already had one).
        private static BootPart PrepareBootPartition(Job j, BootDisk d, BootPlan plan, StringBuilder done)
        {
            string disk = "select disk " + d.Info.Number + "\r\n";
            switch (plan.Esp)
            {
                case EspAction.Use:
                case EspAction.Active:
                    if (d.Esp.Letter == '\0' && !AssignLetter(d.Esp)) throw new IOException("The boot partition could not be mounted. Run the repair again and let it re-format the partition.");
                    return d.Esp;
                case EspAction.Format:
                {
                    j.Begin("Formatting the EFI partition (FAT32)", 0);
                    char c = d.Esp.Letter != '\0' ? d.Esp.Letter : FreeLetter();
                    MustDiskPart(j, disk + "select partition " + d.Esp.Number + "\r\nformat quick fs=fat32 label=System\r\n" +
                                    (d.Esp.Letter == '\0' ? "assign letter=" + c + "\r\n" : ""), "The EFI partition could not be formatted.");
                    Mark(d.Esp, c);
                    done.Append("The EFI partition was formatted FAT32.\r\n");
                    return d.Esp;
                }
                case EspAction.Create:
                case EspAction.ShrinkCreate:
                {
                    StringBuilder sc = new StringBuilder(disk);
                    if (plan.Esp == EspAction.ShrinkCreate)
                    {
                        j.Begin("Making room for the EFI partition (shrinking " + (plan.WinPart.Letter != '\0' ? plan.WinPart.Letter + ":" : "Windows") + ")", 0);
                        // shrink works on a VOLUME; the Windows partition always has a letter here (the scan gave it one)
                        if (plan.WinPart.Letter != '\0') sc.Append("select volume ").Append(plan.WinPart.Letter).Append("\r\n");
                        else sc.Append("select partition ").Append(plan.WinPart.Number).Append("\r\n");
                        sc.Append("shrink desired=").Append(ShrinkMb).Append(" minimum=").Append(EspMb + 8).Append("\r\n").Append(disk);
                    }
                    else j.Begin("Creating a new EFI partition", 0);
                    char c = FreeLetter();
                    sc.Append("create partition efi size=").Append(EspMb).Append("\r\nformat quick fs=fat32 label=System\r\nassign letter=").Append(c).Append("\r\n");
                    MustDiskPart(j, sc.ToString(), "The EFI partition could not be created.");
                    BootPart p = new BootPart(); p.Disk = d.Info.Number; p.GptType = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";
                    p.Number = NewEspNumber(d);
                    Mark(p, c);
                    d.Esp = p;
                    done.Append(plan.Esp == EspAction.ShrinkCreate ? "Windows was shrunk by " + ShrinkMb + " MB and a new EFI partition was created.\r\n"
                                                                   : "A new EFI partition was created.\r\n");
                    return p;
                }
                default: // SetActive
                {
                    BootPart p = plan.WinPart;
                    j.Begin("Marking the Windows partition active", 0);
                    MustDiskPart(j, disk + "select partition " + p.Number + "\r\nactive\r\n", "The partition could not be marked active.");
                    done.Append("The Windows partition was marked active.\r\n");
                    return p;
                }
            }
        }

        private static void Mark(BootPart p, char c)
        {
            if (p.Letter == c) return;
            p.Letter = c; p.TempLetter = true;
            lock (tempLetters) tempLetters.Add(p);
        }

        // The number diskpart gave the new partition: the one that is now on the disk but was not at scan time.
        private static int NewEspNumber(BootDisk d)
        {
            DiskInfo now = Inventory.Find(d.Info.Number);
            if (now != null)
            {
                HashSet<long> before = new HashSet<long>();
                foreach (BootPart p in d.Parts) before.Add(p.Offset);
                foreach (PartInfo p in now.Parts) if (!before.Contains(p.Offset) && p.Size < 1024L * 1024 * 1024) return p.Number;
            }
            return d.Parts.Count + 1;
        }

        private static void MustDiskPart(Job j, string commands, string failure)
        {
            j.Log("diskpart: " + commands.Replace("\r\n", " / ").Trim(' ', '/'));
            string o;
            int rc = DiskPart(commands, out o);
            if (rc != 0) throw new IOException(failure + " (diskpart code " + rc + ")\r\n\r\n" + Ps.LastLines(o, 6));
        }

        // The target's own bcdboot when it is newer than the running one (a Windows 11 24H2 needs a 24H2 bcdboot);
        // if that can't run here (other CPU type) or fails, the rescue's own.
        private static int Bcdboot(Job j, WinInstall w, string args)
        {
            string own = Sys("bcdboot.exe");
            string theirs = Path.Combine(w.Root, @"Windows\System32\bcdboot.exe");
            if (!w.Running && File.Exists(theirs) && Newer(theirs, own))
            {
                try
                {
                    int rc = Tool(j, theirs, args, "bcdboot (from " + w.Root.TrimEnd('\\') + ")");
                    if (rc == 0) return 0;
                }
                catch (Exception ex) { if (ex is OperationCanceledException) throw; j.Log("Its own bcdboot can't run here (" + ex.Message + "); using this one."); }
            }
            return Tool(j, own, args, "bcdboot");
        }

        private static bool Newer(string a, string b)
        {
            try
            {
                FileVersionInfo x = FileVersionInfo.GetVersionInfo(a), y = FileVersionInfo.GetVersionInfo(b);
                return new Version(x.FileMajorPart, x.FileMinorPart, x.FileBuildPart, x.FilePrivatePart) >
                       new Version(y.FileMajorPart, y.FileMinorPart, y.FileBuildPart, y.FilePrivatePart);
            }
            catch (Exception) { return false; }
        }

        public static string FindBootsect()
        {
            List<string> places = new List<string>();
            places.Add(Sys("bootsect.exe"));
            try { places.Add(Path.Combine(Path.GetDirectoryName(System.Windows.Forms.Application.ExecutablePath) ?? ".", "bootsect.exe")); } catch (Exception) { }
            string pf = Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? @"C:\Program Files (x86)";
            places.Add(Path.Combine(pf, @"Windows Kits\10\Assessment and Deployment Kit\Deployment Tools\amd64\BCDBoot\bootsect.exe"));
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try { if (di.IsReady && di.DriveType == DriveType.Removable) places.Add(Path.Combine(di.Name, @"boot\bootsect.exe")); } catch (Exception) { }
            }
            foreach (string p in places) if (File.Exists(p)) return p;
            return null;
        }

        private static int Tool(Job j, string exe, string args, string name)
        {
            j.Log((name ?? Path.GetFileNameWithoutExtension(exe)) + " " + args);
            if (!File.Exists(exe)) { j.Log("  " + Path.GetFileName(exe) + " is not available here."); return -1; }
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(exe, args, j, null, o);
            string tail = Proc.Tail(o, 6);
            if (tail.Length > 0) foreach (string line in tail.Split('\n')) j.Log("  " + line.TrimEnd('\r'));
            return rc;
        }
    }
}
