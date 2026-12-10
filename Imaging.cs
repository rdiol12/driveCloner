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
    internal static class Proc
    {
        private static readonly Regex ProgressBar = new Regex(@"^\[[=\s]*\d{1,3}\.\d%[=\s]*\]$");

        public static int Run(string exe, string args, Job job, Action<string> onPiece, StringBuilder output)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using (Process p = Process.Start(psi))
            {
                p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data != null) lock (output) output.AppendLine(e.Data);
                };
                p.BeginErrorReadLine();

                Thread reader = new Thread(delegate()
                {
                    try
                    {
                        StringBuilder piece = new StringBuilder();
                        int c;
                        while ((c = p.StandardOutput.Read()) >= 0)
                        {
                            if (c != '\r' && c != '\n')
                            {
                                piece.Append((char)c);
                                continue;
                            }
                            string text = piece.ToString().Trim();
                            piece.Length = 0;
                            if (text.Length == 0) continue;
                            if (onPiece != null) onPiece(text);
                            if (!ProgressBar.IsMatch(text)) lock (output) output.AppendLine(text);
                        }
                        string rest = piece.ToString().Trim();
                        if (rest.Length > 0) lock (output) output.AppendLine(rest);
                    }
                    catch (Exception) { }
                });
                reader.IsBackground = true;
                reader.Start();

                bool killed = false;
                while (!p.WaitForExit(300))
                {
                    if (!killed && job != null && job.Cancelable && job.CancelRequested)
                    {
                        KillTree(p);
                        killed = true;
                    }
                }
                reader.Join(killed ? 1500 : 15000);
                if (job != null) job.ThrowIfCancelled();
                return p.ExitCode;
            }
        }

        private static void KillTree(Process p)
        {
            try
            {
                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                {
                    ProcessStartInfo kill = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                        "/PID " + p.Id.ToString(CultureInfo.InvariantCulture) + " /T /F");
                    kill.UseShellExecute = false;
                    kill.CreateNoWindow = true;
                    using (Process t = Process.Start(kill)) t.WaitForExit(10000);
                }
            }
            catch (Exception) { }
            try { if (!p.HasExited) p.Kill(); } catch (Exception) { }
        }

        public static string Tail(StringBuilder output, int lines)
        {
            string[] all;
            lock (output) all = output.ToString().Split(new char[] { '\n' });
            List<string> kept = new List<string>();
            foreach (string line in all)
                if (line.Trim().Length > 0) kept.Add(line.TrimEnd('\r'));
            StringBuilder sb = new StringBuilder();
            for (int i = Math.Max(0, kept.Count - lines); i < kept.Count; i++) sb.Append(kept[i]).Append("\r\n");
            return sb.ToString().TrimEnd();
        }
    }

    internal sealed class WimEdition
    {
        public int Index;
        public string Name = "";
        public long Size;

        public override string ToString()
        {
            return Index + ":  " + (Name.Length > 0 ? Name : "(no name)") +
                   (Size > 0 ? "   -   needs " + Util.Size(Size) + " on the drive" : "");
        }
    }

    internal sealed class VolumeItem
    {
        public char Letter;
        public string Label = "";
        public long Size;
        public int DiskNumber;
        public string DiskName = "";
        public bool HasWindows;
        public List<VolumeItem> Members;

        public string Root { get { return Letter + ":\\"; } }

        public override string ToString()
        {
            if (Members != null)
            {
                StringBuilder sb = new StringBuilder();
                foreach (VolumeItem m in Members) sb.Append(sb.Length > 0 ? ", " : "").Append(m.Letter).Append(':');
                return "All partitions with a drive letter (" + sb + ")";
            }
            return Letter + ":  " + (Label.Length > 0 ? Label : "(no name)") + "   -   " + Util.Size(Size) +
                   (HasWindows ? "   -   Windows" : "") + "   (on disk " + DiskNumber + ", " + DiskName + ")";
        }
    }

    internal static class Wim
    {
        private static string Tool(string name)
        {
            return Path.Combine(Environment.SystemDirectory, name);
        }

        public static List<WimEdition> Editions(string wimPath)
        {
            StringBuilder output = new StringBuilder();
            int code = Proc.Run(Tool("dism.exe"), "/English /Get-ImageInfo /ImageFile:\"" + wimPath + "\"", null, null, output);
            if (code != 0)
                throw new IOException("Windows could not read that image file (DISM code " + code + ").");
            return ParseEditions(output.ToString());
        }

        public static List<WimEdition> ParseEditions(string text)
        {
            List<WimEdition> list = new List<WimEdition>();
            string[] blocks = Regex.Split(text, @"(?m)^Index\s*:\s*");
            for (int i = 1; i < blocks.Length; i++)
            {
                Match number = Regex.Match(blocks[i], @"^(\d+)");
                if (!number.Success) continue;
                WimEdition e = new WimEdition();
                e.Index = int.Parse(number.Groups[1].Value, CultureInfo.InvariantCulture);
                Match name = Regex.Match(blocks[i], @"(?m)^Name\s*:\s*(.*?)\s*$");
                if (name.Success) e.Name = name.Groups[1].Value;
                Match size = Regex.Match(blocks[i], @"(?m)^Size\s*:\s*([\d.,\s\u00A0]+)bytes");
                if (size.Success)
                {
                    string digits = Regex.Replace(size.Groups[1].Value, @"\D", "");
                    long bytes;
                    if (long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out bytes)) e.Size = bytes;
                }
                list.Add(e);
            }
            return list;
        }

        private static void RunDism(Job job, string args, string phase)
        {
            job.ShowBytes = false;
            job.Begin(phase, 1000);
            StringBuilder output = new StringBuilder();
            bool[] finalizing = { false };
            int code = Proc.Run(Tool("dism.exe"), "/English " + args, job, delegate(string piece)
            {
                if (finalizing[0]) return;   // after 100%, DISM is writing/verifying metadata with no % - keep an animated "finalizing" state
                Match m = Regex.Match(piece, @"(\d{1,3}\.\d)%");
                double percent;
                if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out percent))
                {
                    if (percent >= 100.0)
                    {
                        finalizing[0] = true;
                        job.Begin("Finalizing and verifying the image (this can take a few minutes)", 0);
                    }
                    else job.SetDone((long)Math.Max(0, Math.Min(1000, percent * 10)));
                }
            }, output);
            if (code != 0)
                throw new IOException("Windows' imaging tool (DISM) stopped with code " + code + ".");
            job.SetDone(1000);
        }

        // Restore. Faster than "DISM /CheckIntegrity", which re-reads the WHOLE image before writing anything (minutes of
        // a frozen 0% - twice the USB reading on a USB 2 port):
        //  1. a 3-second read probe warns when the image sits on a slow (USB 2 / hub) port;
        //  2. WinPE is switched to the High performance power plan for the unpack (restored afterwards);
        //  3. a 1-2 s quick check (size vs. the checksum file saved at capture + DISM can read the header) replaces the
        //     full integrity pass; only if DISM then fails is the whole file verified, to say whether the image is damaged.
        public static void Apply(Job job, string wimPath, int index, string root)
        {
            try
            {
                double mbps = UsbSpeed.MeasureReadMBps(wimPath, 256);
                if (mbps > 0) job.Log("Image read speed: " + mbps.ToString("0", CultureInfo.InvariantCulture) + " MB/s.");
                string warn = UsbSpeed.SlowPortWarning(mbps);
                if (warn != null) job.Log("WARNING: " + warn);
            }
            catch (Exception) { }

            string oldPlan = PowerPlan.SetHighPerformance(job);
            try
            {
                string bad = ImageHash.QuickCheck(job, wimPath);
                if (bad != null) throw new IOException(bad);

                StringBuilder output = new StringBuilder();
                int rc = IoProgress.RunDismWithReadProgress(job,
                    "/English /Apply-Image /ImageFile:\"" + wimPath + "\" /Index:" + index.ToString(CultureInfo.InvariantCulture) + " /ApplyDir:" + root,
                    "Preparing the image", "Unpacking Windows onto the drive", 0, output);
                if (rc != 0)
                {
                    job.Log("DISM stopped with code " + rc + ": " + Proc.Tail(output, 3));
                    job.Log("Checking whether the image file itself is damaged (reads the whole file)...");
                    string v = ImageHash.FullVerify(job, wimPath);
                    throw new IOException("Windows' imaging tool (DISM) stopped with code " + rc + ".\r\n\r\n" +
                        (v != null ? v : "The image file itself checked out OK, so the problem is with the target drive or DISM."));
                }
                job.SetDone(1000);
            }
            finally { PowerPlan.Restore(job, oldPlan); }
        }

        public static void MountReadOnly(Job job, string wimPath, int index, string folder)
        {
            RunDism(job, "/Mount-Image /ImageFile:\"" + wimPath + "\" /Index:" + index.ToString(CultureInfo.InvariantCulture) +
                         " /MountDir:\"" + folder + "\" /ReadOnly", "Opening the image");
        }

        public static void Unmount(string folder)
        {
            StringBuilder output = new StringBuilder();
            int code = Proc.Run(Tool("dism.exe"), "/English /Unmount-Image /MountDir:\"" + folder + "\" /Discard", null, null, output);
            if (code != 0)
                throw new IOException("Windows could not close the opened image (DISM code " + code + ").");
        }

        // Incremental capture: adds the drive as a NEW image (index) inside an existing .wim. Files identical to ones already
        // in the .wim are stored once, so only what changed takes space; every earlier image stays restorable.
        public static void Append(Job job, string root, string wimPath, string name)
        {
            string safeName = name.Replace("\"", "'").Trim();
            if (safeName.Length == 0) safeName = "Backup";
            RunDism(job, "/Append-Image /ImageFile:\"" + wimPath + "\" /CaptureDir:" + root + " /Name:\"" + safeName + "\" /CheckIntegrity" +
                         CaptureConfigArg(job), "Adding the drive to the WIM as a new image");
            ImageHash.HashAndWriteSidecar(job, wimPath);   // the file changed: refresh its checksum
        }

        public static void Capture(Job job, string root, string wimPath, string name, bool smallest)
        {
            Capture(job, root, wimPath, name, smallest, true);
        }

        // writeSidecar=false writes only the .wim (DISM already embeds a /CheckIntegrity hash inside it, which is all the
        // restore needs). The .sha256 sidecar is optional and is handled by the caller AFTER the capture is safely done,
        // so skipping/cancelling it can never delete the finished image.
        public static void Capture(Job job, string root, string wimPath, string name, bool smallest, bool writeSidecar)
        {
            string safeName = name.Replace("\"", "'").Trim();
            if (safeName.Length == 0) safeName = "Backup";
            RunDism(job, "/Capture-Image /ImageFile:\"" + wimPath + "\" /CaptureDir:" + root + " /Name:\"" + safeName + "\"" +
                         " /Compress:" + (smallest ? "max" : "fast") + " /CheckIntegrity" + CaptureConfigArg(job), "Saving the drive into the WIM");
            // Verify once, here, and store the checksum next to the image: restores then only need a 1-second check.
            if (writeSidecar) ImageHash.HashAndWriteSidecar(job, wimPath);
        }

        // Exclusion list for captures (temp files, update caches, crash dumps, page/hibernation files...): smaller and
        // faster images. If it cannot be written the capture simply runs with DISM's built-in defaults.
        private static string CaptureConfigArg(Job job)
        {
            try
            {
                string ini = CaptureTuning.WriteWimScript(Path.Combine(Path.GetTempPath(), "DriveCloner"));
                return " /ConfigFile:\"" + ini + "\"";
            }
            catch (Exception ex)
            {
                job.Log("(capture exclusion list not used: " + ex.Message.Split('\r')[0] + ")");
                return "";
            }
        }

        public static void MakeBootable(Job job, string windowsRoot, char systemLetter, string firmware)
        {
            job.Begin("Making the drive bootable", 0);
            StringBuilder output = new StringBuilder();
            int code = Proc.Run(Tool("bcdboot.exe"), windowsRoot + "Windows /s " + systemLetter + ": /f " + firmware, null, null, output);
            if (code != 0)
                throw new IOException("Windows was unpacked, but the boot files could not be written (bcdboot code " + code + ").");
        }
    }

    internal static class RescueTool
    {
        private const string LatestApi = "https://api.github.com/repos/rescuezilla/rescuezilla/releases/latest";
        private const string DownloadPrefix = "https://github.com/rescuezilla/rescuezilla/releases/download/";

        public static string FindExisting(string root)
        {
            try
            {
                string[] found = Directory.GetFiles(root, "rescuezilla*.iso", SearchOption.TopDirectoryOnly);
                return found.Length > 0 ? found[0] : null;
            }
            catch (Exception) { return null; }
        }

        public static string Download(Job job, string root)
        {
            job.Begin("Looking up the latest Rescuezilla release", 0);
            Ventoy.PrepareNetwork();
            string json;
            try { json = Ventoy.HttpGetString(LatestApi); }
            catch (Exception ex)
            {
                throw new IOException("Could not reach GitHub to download Rescuezilla (" + ex.Message + ").");
            }
            Match m = Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"([^\"]+/rescuezilla-[^\"/]*64bit[^\"/]*\\.iso)\"");
            if (!m.Success || !m.Groups[1].Value.StartsWith(DownloadPrefix, StringComparison.Ordinal))
                throw new IOException("Could not find the 64-bit ISO in the latest Rescuezilla release.");
            string url = m.Groups[1].Value;
            string name = url.Substring(url.LastIndexOf('/') + 1);
            string target = Path.Combine(root, name);

            job.Log("Downloading " + url);
            try
            {
                Ventoy.HttpDownload(url, target, job, "Downloading Rescuezilla", root);
            }
            catch (WebException ex)
            {
                throw new IOException("The Rescuezilla download failed (" + ex.Message + ").");
            }

            string actual = Ventoy.Sha256(target, job, "Checking the download");
            string listed = Ventoy.DigestFor(json, name);
            if (listed != null && listed != actual)
            {
                try { File.Delete(target); } catch (Exception) { }
                throw new IOException("The Rescuezilla ISO on the drive does not match the checksum.");
            }
            return target;
        }
    }

    internal static class Vhd
    {
        public const int FooterSize = 512;
        public const long MaxSize = 2040L * 1024 * 1024 * 1024;

        public static bool CanHold(DiskInfo d)
        {
            return d.Size > 0 && d.Size <= MaxSize && (d.SectorSize == 0 || d.SectorSize == 512);
        }

        public static string ExtensionFor(DiskInfo d)
        {
            return CanHold(d) ? ".vhd" : ".img";
        }

        public static bool IsVhdName(string path)
        {
            try { return string.Equals(Path.GetExtension(path), ".vhd", StringComparison.OrdinalIgnoreCase); }
            catch (Exception) { return false; }
        }

        public static byte[] Footer(long size)
        {
            byte[] f = new byte[FooterSize];
            Encoding.ASCII.GetBytes("conectix", 0, 8, f, 0);
            PutBE(f, 8, 2, 4);
            PutBE(f, 12, 0x00010000, 4);
            PutBE(f, 16, ulong.MaxValue, 8);
            DateTime epoch = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            PutBE(f, 24, (ulong)(uint)(DateTime.UtcNow - epoch).TotalSeconds, 4);
            Encoding.ASCII.GetBytes("dcln", 0, 4, f, 28);
            PutBE(f, 32, 0x00010000, 4);
            Encoding.ASCII.GetBytes("Wi2k", 0, 4, f, 36);
            PutBE(f, 40, (ulong)size, 8);
            PutBE(f, 48, (ulong)size, 8);
            Geometry(size, f);
            PutBE(f, 60, 2, 4);
            Buffer.BlockCopy(Guid.NewGuid().ToByteArray(), 0, f, 68, 16);
            PutBE(f, 64, Checksum(f), 4);
            return f;
        }

        private static uint Checksum(byte[] f)
        {
            uint sum = 0;
            for (int i = 0; i < FooterSize; i++)
                if (i < 64 || i >= 68) sum += f[i];
            return ~sum;
        }

        private static void Geometry(long size, byte[] f)
        {
            long total = size / 512;
            if (total > 65535L * 16 * 255) total = 65535L * 16 * 255;
            long spt, heads, cylTimesHeads;
            if (total >= 65535L * 16 * 63)
            {
                spt = 255; heads = 16; cylTimesHeads = total / spt;
            }
            else
            {
                spt = 17; cylTimesHeads = total / spt;
                heads = (cylTimesHeads + 1023) / 1024;
                if (heads < 4) heads = 4;
                if (cylTimesHeads >= heads * 1024 || heads > 16) { spt = 31; heads = 16; cylTimesHeads = total / spt; }
                if (cylTimesHeads >= heads * 1024) { spt = 63; heads = 16; cylTimesHeads = total / spt; }
            }
            long cylinders = cylTimesHeads / heads;
            PutBE(f, 56, (ulong)cylinders, 2);
            f[58] = (byte)heads;
            f[59] = (byte)spt;
        }

        private static void PutBE(byte[] f, int at, ulong value, int bytes)
        {
            for (int i = bytes - 1; i >= 0; i--) { f[at + i] = (byte)value; value >>= 8; }
        }

        private static ulong GetBE(byte[] f, int at, int bytes)
        {
            ulong v = 0;
            for (int i = 0; i < bytes; i++) v = (v << 8) | f[at + i];
            return v;
        }

        public static long DataLength(string path)
        {
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (fs.Length < 2 * FooterSize) return -1;
                    byte[] f = new byte[FooterSize];
                    fs.Position = fs.Length - FooterSize;
                    int got = 0;
                    while (got < FooterSize)
                    {
                        int n = fs.Read(f, got, FooterSize - got);
                        if (n <= 0) return -1;
                        got += n;
                    }
                    if (Encoding.ASCII.GetString(f, 0, 8) != "conectix") return -1;
                    if (GetBE(f, 60, 4) != 2) return -1;
                    if ((uint)GetBE(f, 64, 4) != Checksum(f)) return -1;
                    long size = (long)GetBE(f, 48, 8);
                    return size == fs.Length - FooterSize ? size : -1;
                }
            }
            catch (Exception) { return -1; }
        }
    }

    internal static class BackupCheck
    {
        private const string Header = "DriveCloner backup check 1";

        public static string PathFor(string backup)
        {
            return backup + ".check";
        }

        public static void Write(string backup, long length, ulong[] hashes)
        {
            using (StreamWriter w = new StreamWriter(PathFor(backup), false, Encoding.ASCII))
            {
                w.WriteLine(Header);
                w.WriteLine("length " + length.ToString(CultureInfo.InvariantCulture));
                w.WriteLine("chunk " + CopyEngine.Chunk.ToString(CultureInfo.InvariantCulture));
                foreach (ulong h in hashes) w.WriteLine(h.ToString("x16", CultureInfo.InvariantCulture));
            }
        }

        public static bool TryRead(string backup, out long length, out ulong[] hashes)
        {
            length = 0;
            hashes = null;
            string file = PathFor(backup);
            if (!File.Exists(file)) return false;
            using (StreamReader r = new StreamReader(file, Encoding.ASCII))
            {
                if (r.ReadLine() != Header) return false;
                string len = r.ReadLine();
                string chunk = r.ReadLine();
                if (len == null || !len.StartsWith("length ", StringComparison.Ordinal)) return false;
                if (chunk != "chunk " + CopyEngine.Chunk.ToString(CultureInfo.InvariantCulture)) return false;
                if (!long.TryParse(len.Substring(7), NumberStyles.None, CultureInfo.InvariantCulture, out length) || length <= 0) return false;
                ulong[] table = CopyEngine.NewHashTable(length);
                for (int i = 0; i < table.Length; i++)
                {
                    string line = r.ReadLine();
                    if (line == null || !ulong.TryParse(line, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out table[i])) return false;
                }
                hashes = table;
                return true;
            }
        }

        public static void Delete(string backup)
        {
            try { File.Delete(PathFor(backup)); } catch (Exception) { }
        }
    }

    internal static class Vss
    {
        private const string Scope = @"\\.\root\cimv2";

        public static string Create(string volume, out string device)
        {
            device = null;
            string id;
            using (ManagementClass sc = new ManagementClass(Scope + ":Win32_ShadowCopy"))
            {
                ManagementBaseObject input = sc.GetMethodParameters("Create");
                input["Volume"] = volume;
                input["Context"] = "ClientAccessible";
                ManagementBaseObject output = sc.InvokeMethod("Create", input, null);
                uint result = Convert.ToUInt32(output["ReturnValue"], CultureInfo.InvariantCulture);
                if (result != 0) throw new IOException("VSS error " + result);
                id = Convert.ToString(output["ShadowID"], CultureInfo.InvariantCulture);
            }
            using (ManagementObjectSearcher s = new ManagementObjectSearcher(Scope, "SELECT * FROM Win32_ShadowCopy WHERE ID='" + id + "'"))
            {
                foreach (ManagementBaseObject mo in s.Get())
                    device = Convert.ToString(mo["DeviceObject"], CultureInfo.InvariantCulture);
            }
            if (string.IsNullOrEmpty(device))
            {
                try { Delete(id); } catch (Exception) { }
                throw new IOException("Windows made snapshot but device object is empty");
            }
            return id;
        }

        public static void Delete(string id)
        {
            using (ManagementObjectSearcher s = new ManagementObjectSearcher(Scope, "SELECT * FROM Win32_ShadowCopy WHERE ID='" + id + "'"))
            {
                foreach (ManagementBaseObject mo in s.Get())
                {
                    ManagementObject o = mo as ManagementObject;
                    if (o != null) o.Delete();
                }
            }
        }
    }

    internal sealed class SnapshotSet : IDisposable
    {
        private sealed class Region
        {
            public long Offset;
            public long Length;
            public IBlockIO Volume;
        }

        private readonly List<Region> regions = new List<Region>();
        private readonly List<string> ids = new List<string>();
        private readonly Job job;
        public DateTime TakenAt;

        private SnapshotSet(Job job)
        {
            this.job = job;
        }

        public static SnapshotSet TryCreate(Job job, DiskInfo disk)
        {
            SnapshotSet set = new SnapshotSet(job);
            set.TakenAt = DateTime.Now;
            try
            {
                foreach (PartInfo p in disk.Parts)
                {
                    if (string.IsNullOrEmpty(p.VolumePath) || p.Size <= 0) continue;
                    job.ThrowIfCancelled();
                    string name = p.Letter != '\0' ? "drive " + p.Letter + ":" : "partition " + p.Number;
                    try
                    {
                        string device;
                        string id = Vss.Create(p.VolumePath + "\\", out device);
                        set.ids.Add(id);
                        Region r = new Region();
                        r.Offset = p.Offset;
                        r.Volume = new DeviceIO(device, false, "snapshot");
                        r.Length = Math.Min(p.Size, r.Volume.Length);
                        set.regions.Add(r);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception) { }
                }
            }
            catch (Exception)
            {
                set.Dispose();
                throw;
            }
            if (set.regions.Count == 0)
            {
                set.Dispose();
                return null;
            }
            set.regions.Sort(delegate(Region x, Region y) { return x.Offset.CompareTo(y.Offset); });
            return set;
        }

        public IBlockIO Wrap(IBlockIO disk)
        {
            return new Reader(disk, regions);
        }

        public void Dispose()
        {
            foreach (Region r in regions)
            {
                try { r.Volume.Dispose(); } catch (Exception) { }
            }
            regions.Clear();
            foreach (string id in ids)
            {
                try { Vss.Delete(id); } catch (Exception) { }
            }
            ids.Clear();
        }

        private sealed class Reader : IBlockIO
        {
            private readonly IBlockIO disk;
            private readonly List<Region> regions;
            private byte[] scratch;

            public Reader(IBlockIO disk, List<Region> regions)
            {
                this.disk = disk;
                this.regions = regions;
            }

            public long Length { get { return disk.Length; } }

            public int Read(long offset, byte[] buffer, int count)
            {
                int done = 0;
                while (done < count)
                {
                    long pos = offset + done;
                    int want = count - done;
                    IBlockIO from = disk;
                    long at = pos;
                    foreach (Region r in regions)
                    {
                        if (pos >= r.Offset && pos < r.Offset + r.Length)
                        {
                            from = r.Volume;
                            at = pos - r.Offset;
                            want = (int)Math.Min(want, r.Offset + r.Length - pos);
                            break;
                        }
                        if (r.Offset > pos)
                        {
                            want = (int)Math.Min(want, r.Offset - pos);
                            break;
                        }
                    }
                    int got;
                    if (done == 0)
                    {
                        got = from.Read(at, buffer, want);
                    }
                    else
                    {
                        if (scratch == null || scratch.Length < want) scratch = new byte[Math.Max(want, CopyEngine.Chunk)];
                        got = from.Read(at, scratch, want);
                        if (got > 0) Buffer.BlockCopy(scratch, 0, buffer, done, got);
                    }
                    if (got < want) return done + Math.Max(0, got);
                    done += want;
                }
                return count;
            }

            public void Write(long offset, byte[] buffer, int count) { throw new NotSupportedException(); }
            public void Flush() { }
            public void Dispose() { }
        }
    }

    internal static class Ps
    {
        public static string Q(string s)
        {
            return "'" + (s ?? "").Replace("'", "''") + "'";
        }

        public const string ReadSecret =
            "[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(([Console]::In.ReadLine() -replace '[^A-Za-z0-9+/=]', '')))";

        public static int Run(string script, string secret, int timeoutMs, StringBuilder output)
        {
            string full = "$ErrorActionPreference = 'Stop'\r\n$ProgressPreference = 'SilentlyContinue'\r\n[Console]::OutputEncoding = [Text.Encoding]::UTF8\r\n" + script;
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(full));
            ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            // Started from PowerShell 7 (pwsh), PSModulePath points at PowerShell 7's modules, which Windows PowerShell
            // can't load (ConvertTo-SecureString, Get-Disk... "module could not be loaded"). Without it, it uses its own.
            psi.EnvironmentVariables.Remove("PSModulePath");
            using (Process p = Process.Start(psi))
            {
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (secret != null) p.StandardInput.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(secret)));
                p.StandardInput.Close();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch (Exception) { }
                    throw new IOException("PowerShell did not answer within " + (timeoutMs / 1000) + " seconds.");
                }
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        public static string Must(string script, string secret, int timeoutMs, string failure)
        {
            StringBuilder output = new StringBuilder();
            int code = Run(script, secret, timeoutMs, output);
            string text;
            lock (output) text = output.ToString().Trim();
            if (code != 0) throw new IOException(failure + "\r\n\r\n" + LastLines(text, 6));
            return text;
        }

        public static string LastLines(string text, int lines)
        {
            string[] all = (text ?? "").Replace("\r", "").Split('\n');
            List<string> kept = new List<string>();
            foreach (string l in all) if (l.Trim().Length > 0) kept.Add(l.TrimEnd());
            return string.Join("\r\n", kept.GetRange(Math.Max(0, kept.Count - lines), Math.Min(lines, kept.Count)).ToArray());
        }
    }

    // WinPE has no modern (Vista/IFileDialog) common file dialog registered, so the default WinForms SaveFileDialog/
    // OpenFileDialog crash there with CLASS_E_CLASSNOTAVAILABLE ({C0B4E2F3-...} = FileSaveDialog). These factories turn
    // the auto-upgrade off in WinPE so WinForms uses the classic Win32 dialog, which works everywhere. On a normal
    // Windows the modern dialog is kept. (SaveFileDialog/OpenFileDialog are sealed, so helpers, not subclasses.)
    internal static class Dlg
    {
        public static SaveFileDialog Save()
        {
            SaveFileDialog d = new SaveFileDialog();
            try { if (WinPeBuilder.IsWinPe()) d.AutoUpgradeEnabled = false; } catch (Exception) { }
            return d;
        }
        public static OpenFileDialog Open()
        {
            OpenFileDialog d = new OpenFileDialog();
            try { if (WinPeBuilder.IsWinPe()) d.AutoUpgradeEnabled = false; } catch (Exception) { }
            return d;
        }
    }
}
