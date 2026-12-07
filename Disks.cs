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
    internal sealed class PartInfo
    {
        public int Number;
        public char Letter;
        public string Label = "";
        public long Size;
        public long Offset;
        public string VolumePath;
    }

    internal sealed class DiskInfo
    {
        public int Number;
        public string Name = "";
        public string Serial = "";
        public string DevicePath = "";
        public string Location = "";
        public long Size;
        public int SectorSize;
        public string Bus = "";
        public string Style = "";
        public bool HostsWindows;
        public bool IsOffline;
        public bool IsReadOnly;
        public List<PartInfo> Parts = new List<PartInfo>();

        public string Identity
        {
            get { return DevicePath + "|" + Serial + "|" + Size.ToString(CultureInfo.InvariantCulture); }
        }

        public string Letters
        {
            get
            {
                StringBuilder sb = new StringBuilder();
                foreach (PartInfo p in Parts)
                {
                    if (p.Letter == '\0') continue;
                    if (sb.Length > 0) sb.Append(", ");
                    sb.Append(p.Letter).Append(':');
                    if (p.Label.Length > 0) sb.Append(' ').Append(p.Label);
                }
                return sb.ToString();
            }
        }

        public override string ToString()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("Disk ").Append(Number).Append("  -  ").Append(Name.Length > 0 ? Name : "Unknown drive");
            sb.Append("  -  ").Append(Util.Size(Size));
            sb.Append("  (").Append(Bus);
            if (Style.Length > 0) sb.Append(", ").Append(Style);
            sb.Append(")");
            string letters = Letters;
            if (letters.Length > 0) sb.Append("  [").Append(letters).Append("]");
            if (HostsWindows) sb.Append("  ** THIS PC'S WINDOWS DRIVE **");
            if (IsOffline) sb.Append("  (offline)");
            if (IsReadOnly) sb.Append("  (read-only)");
            return sb.ToString();
        }
    }

    internal static class Inventory
    {
        public static Func<List<DiskInfo>> Provider = QueryWindows;

        public static List<DiskInfo> List()
        {
            return Provider();
        }

        public static DiskInfo Find(int number)
        {
            foreach (DiskInfo d in List())
                if (d.Number == number) return d;
            return null;
        }

        private const string StorageNamespace = @"\\.\root\Microsoft\Windows\Storage";

        private static List<DiskInfo> QueryWindows()
        {
            try
            {
                using (ManagementClass mc = new ManagementClass(StorageNamespace + ":MSFT_StorageSetting"))
                {
                    mc.InvokeMethod("UpdateHostStorageCache", null);
                }
            }
            catch (Exception) { }

            ManagementScope scope = new ManagementScope(StorageNamespace);
            scope.Connect();

            Dictionary<int, DiskInfo> byNumber = new Dictionary<int, DiskInfo>();
            List<DiskInfo> result = new List<DiskInfo>();

            using (ManagementObjectSearcher s = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM MSFT_Disk")))
            {
                foreach (ManagementBaseObject mo in s.Get())
                {
                    DiskInfo d = new DiskInfo();
                    d.Number = (int)Num(mo, "Number");
                    d.Name = Str(mo, "FriendlyName");
                    d.Serial = Str(mo, "SerialNumber");
                    d.DevicePath = Str(mo, "Path");
                    d.Location = Str(mo, "Location");
                    d.Size = Num(mo, "Size");
                    d.SectorSize = (int)Num(mo, "LogicalSectorSize");
                    d.Bus = BusName((int)Num(mo, "BusType"));
                    long style = Num(mo, "PartitionStyle");
                    d.Style = style == 1 ? "MBR" : (style == 2 ? "GPT" : "blank");
                    d.HostsWindows = Flag(mo, "IsSystem") || Flag(mo, "IsBoot");
                    d.IsOffline = Flag(mo, "IsOffline");
                    d.IsReadOnly = Flag(mo, "IsReadOnly");
                    if (d.Size <= 0) continue;
                    byNumber[d.Number] = d;
                    result.Add(d);
                }
            }

            char windowsLetter = '\0';
            string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrEmpty(windowsDir)) windowsLetter = char.ToUpperInvariant(windowsDir[0]);

            using (ManagementObjectSearcher s = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM MSFT_Partition")))
            {
                foreach (ManagementBaseObject mo in s.Get())
                {
                    DiskInfo d;
                    if (!byNumber.TryGetValue((int)Num(mo, "DiskNumber"), out d)) continue;
                    PartInfo p = new PartInfo();
                    p.Number = (int)Num(mo, "PartitionNumber");
                    p.Size = Num(mo, "Size");
                    p.Offset = Num(mo, "Offset");
                    p.Letter = Letter(mo, "DriveLetter");
                    string[] paths = null;
                    try { paths = mo["AccessPaths"] as string[]; } catch (Exception) { }
                    if (paths != null)
                    {
                        foreach (string path in paths)
                        {
                            if (path != null && path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
                                p.VolumePath = path.TrimEnd('\\');
                        }
                    }
                    if (p.Letter != '\0' && p.Letter == windowsLetter) d.HostsWindows = true;
                    d.Parts.Add(p);
                }
            }

            foreach (DiskInfo d in result)
            {
                foreach (PartInfo p in d.Parts)
                {
                    if (p.Letter == '\0') continue;
                    try
                    {
                        DriveInfo info = new DriveInfo(p.Letter + ":\\");
                        if (info.IsReady) p.Label = (info.VolumeLabel ?? "").Trim();
                    }
                    catch (Exception) { }
                }
            }

            result.Sort(delegate(DiskInfo x, DiskInfo y) { return x.Number.CompareTo(y.Number); });
            foreach (DiskInfo d in result)
                d.Parts.Sort(delegate(PartInfo x, PartInfo y) { return x.Number.CompareTo(y.Number); });
            return result;
        }

        private static string Str(ManagementBaseObject mo, string name)
        {
            try
            {
                object o = mo[name];
                return o == null ? "" : Convert.ToString(o, CultureInfo.InvariantCulture).Trim();
            }
            catch (Exception) { return ""; }
        }

        private static long Num(ManagementBaseObject mo, string name)
        {
            try
            {
                object o = mo[name];
                return o == null ? 0 : Convert.ToInt64(o, CultureInfo.InvariantCulture);
            }
            catch (Exception) { return 0; }
        }

        private static bool Flag(ManagementBaseObject mo, string name)
        {
            try
            {
                object o = mo[name];
                return o != null && Convert.ToBoolean(o, CultureInfo.InvariantCulture);
            }
            catch (Exception) { return false; }
        }

        private static char Letter(ManagementBaseObject mo, string name)
        {
            try
            {
                object o = mo[name];
                if (o == null) return '\0';
                char c = Convert.ToChar(o, CultureInfo.InvariantCulture);
                c = char.ToUpperInvariant(c);
                return (c >= 'A' && c <= 'Z') ? c : '\0';
            }
            catch (Exception) { return '\0'; }
        }

        private static string BusName(int bus)
        {
            switch (bus)
            {
                case 1: return "SCSI";
                case 3: return "ATA";
                case 7: return "USB";
                case 8: return "RAID";
                case 9: return "iSCSI";
                case 10: return "SAS";
                case 11: return "SATA";
                case 12: return "SD card";
                case 13: return "MMC";
                case 14: return "Virtual";
                case 15: return "Virtual disk file";
                case 16: return "Storage Spaces";
                case 17: return "NVMe";
                default: return "Internal";
            }
        }
    }

    internal static class DiskPart
    {
        private static void Run(string commands, string failure)
        {
            string script = Path.Combine(Path.GetTempPath(), "drivecloner-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(script, commands, Encoding.ASCII);
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("diskpart.exe", "/s \"" + script + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                using (Process p = Process.Start(psi))
                {
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit();
                    if (p.ExitCode != 0)
                        throw new IOException(failure + "\r\n\r\n" + output.Trim());
                }
            }
            finally
            {
                try { File.Delete(script); } catch (Exception) { }
            }
        }

        public static void Clean(int diskNumber)
        {
            Run("select disk " + diskNumber.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                "online disk noerr\r\n" +
                "attributes disk clear readonly noerr\r\n" +
                "clean\r\n",
                "Windows (diskpart) could not erase disk " + diskNumber +
                ". Close any program or Explorer window using that drive and try again.");
        }

        public static void PrepareWindowsDisk(int diskNumber, string layout, char system, char windows)
        {
            StringBuilder script = new StringBuilder();
            script.Append("select disk ").Append(diskNumber.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            script.Append("online disk noerr\r\n");
            script.Append("attributes disk clear readonly noerr\r\n");
            script.Append("clean\r\n");
            if (layout == "UEFI")
            {
                script.Append("convert gpt\r\n");
                script.Append("create partition efi size=260\r\n");
                script.Append("format quick fs=fat32 label=System\r\n");
                script.Append("assign letter=").Append(system).Append("\r\n");
                script.Append("create partition msr size=16\r\n");
            }
            else
            {
                script.Append("convert mbr\r\n");
                script.Append("create partition primary size=500\r\n");
                script.Append("format quick fs=").Append(layout == "ALL" ? "fat32" : "ntfs").Append(" label=System\r\n");
                script.Append("active\r\n");
                script.Append("assign letter=").Append(system).Append("\r\n");
            }
            script.Append("create partition primary\r\n");
            script.Append("format quick fs=ntfs label=Windows\r\n");
            script.Append("assign letter=").Append(windows).Append("\r\n");
            Run(script.ToString(), "Windows (diskpart) could not prepare disk " + diskNumber + ".");
        }

        public static void RemoveLetter(char letter)
        {
            Run("select volume " + letter + "\r\nremove letter=" + letter + " noerr\r\n", "Could not remove drive letter " + letter + ".");
        }

        public static void Extend(int diskNumber, int partitionNumber)
        {
            Run("select disk " + diskNumber.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                "select partition " + partitionNumber.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                "extend\r\n",
                "Windows (diskpart) could not extend partition " + partitionNumber + " on disk " + diskNumber + ".");
        }

        public static void AttachThroughChild(string backup, string child)
        {
            Run("create vdisk file=\"" + child + "\" parent=\"" + backup + "\"\r\n" +
                "select vdisk file=\"" + child + "\"\r\n" +
                "attach vdisk\r\n",
                "Windows (diskpart) could not open the backup " + backup + ".");
        }

        public static void Online(int diskNumber)
        {
            Run("select disk " + diskNumber.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                "online disk noerr\r\n" +
                "attributes disk clear readonly noerr\r\n",
                "Windows (diskpart) could not bring disk " + diskNumber + " online.");
        }

        public static void AttachReadOnly(string vdisk)
        {
            Run("select vdisk file=\"" + vdisk + "\"\r\n" +
                "attach vdisk readonly\r\n",
                "Windows (diskpart) could not open " + vdisk + ".");
        }

        // Attaches a virtual disk read-write (used for disposable temp/child disks).
        public static void Attach(string vdisk)
        {
            Run("select vdisk file=\"" + vdisk + "\"\r\n" +
                "attach vdisk\r\n",
                "Windows (diskpart) could not open " + vdisk + ".");
        }

        public static void Detach(string vdisk)
        {
            Run("select vdisk file=\"" + vdisk + "\"\r\n" +
                "detach vdisk noerr\r\n",
                "Windows (diskpart) could not close " + vdisk + ".");
        }

        // Creates a NEW dynamic .vhdx, attaches it, and lays out a UEFI/GPT layout (ESP + MSR + Windows), lettered efi/win.
        public static void CreateBootableGptVhdx(string vhdx, long sizeMb, char efi, char win)
        {
            Run("create vdisk file=\"" + vhdx + "\" maximum=" + sizeMb.ToString(CultureInfo.InvariantCulture) + " type=expandable\r\n" +
                "select vdisk file=\"" + vhdx + "\"\r\n" +
                "attach vdisk\r\n" +
                "convert gpt\r\n" +
                "create partition efi size=260\r\n" +
                "format quick fs=fat32 label=System\r\n" +
                "assign letter=" + efi + "\r\n" +
                "create partition msr size=16\r\n" +
                "create partition primary\r\n" +
                "format quick fs=ntfs label=Windows\r\n" +
                "assign letter=" + win + "\r\n",
                "Windows (diskpart) could not create/partition the VHDX " + vhdx + ".");
        }

        public static void CreateImagesPartition(int diskNumber)
        {
            Run("select disk " + diskNumber.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                "create partition primary\r\n" +
                "format fs=ntfs label=IMAGES quick\r\n" +
                "assign\r\n",
                "Windows (diskpart) could not create the IMAGES partition on disk " + diskNumber + ".");
        }
    }

    internal static class VolumeLock
    {
        public static bool TryLockAll(DiskInfo disk, List<SafeFileHandle> held)
        {
            foreach (PartInfo p in disk.Parts)
            {
                if (string.IsNullOrEmpty(p.VolumePath)) continue;
                SafeFileHandle h = Native.CreateFileW(p.VolumePath, Native.GENERIC_READ,
                    Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
                if (h.IsInvalid)
                {
                    h.Dispose();
                    continue;
                }
                uint returned;
                if (!Native.DeviceIoControlPlain(h, Native.FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out returned, IntPtr.Zero))
                {
                    h.Dispose();
                    Release(held);
                    return false;
                }
                held.Add(h);
            }
            return true;
        }

        public static void Release(List<SafeFileHandle> held)
        {
            foreach (SafeFileHandle h in held)
            {
                try { h.Dispose(); } catch (Exception) { }
            }
            held.Clear();
        }
    }

    // ------------------------------------------------------------------------------------
    //  Ventoy, RestoreKit, Proc, Wim, RescueTool, Vhd, BackupCheck, Vss, Ps, HyperV
    // ------------------------------------------------------------------------------------
}
