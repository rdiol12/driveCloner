// DriveCloner - copy a whole drive to another drive, or build a multi-boot USB with Ventoy.
//
// Needs:  Windows 10 / 11 (.NET Framework 4.5 or later, which is part of Windows).
// Build:  csc /target:winexe /optimize+ /win32icon:app.ico /win32manifest:app.manifest
//             /r:System.Management.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll
//             /r:System.Windows.Forms.dll /r:System.Drawing.dll DriveCloner.cs
//
// Written for the C# 5 compiler in .NET Framework 4.x, so no newer language features are used.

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

[assembly: System.Reflection.AssemblyTitle("DriveCloner")]
[assembly: System.Reflection.AssemblyProduct("DriveCloner")]
[assembly: System.Reflection.AssemblyDescription("Clone a whole drive to another drive, or build a multi-boot USB with Ventoy")]
[assembly: System.Reflection.AssemblyVersion("1.5.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.5.0.0")]

namespace DriveCloner
{
    // ------------------------------------------------------------------------------------
    //  Win32 calls (raw disk access is not possible through FileStream on .NET Framework)
    // ------------------------------------------------------------------------------------
    internal static class Native
    {
        public const uint GENERIC_READ = 0x80000000;
        public const uint GENERIC_WRITE = 0x40000000;
        public const uint FILE_SHARE_READ = 1;
        public const uint FILE_SHARE_WRITE = 2;
        public const uint OPEN_EXISTING = 3;

        public const uint FSCTL_LOCK_VOLUME = 0x00090018;
        public const uint FSCTL_SET_SPARSE = 0x000900C4;
        public const uint IOCTL_DISK_GET_LENGTH_INFO = 0x0007405C;
        public const uint IOCTL_DISK_UPDATE_PROPERTIES = 0x00070140;

        public const uint ES_CONTINUOUS = 0x80000000;
        public const uint ES_SYSTEM_REQUIRED = 0x00000001;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(SafeFileHandle h, byte[] buffer, uint count, out uint read, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteFile(SafeFileHandle h, byte[] buffer, uint count, out uint written, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetFilePointerEx(SafeFileHandle h, long distance, out long newPosition, uint method);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool FlushFileBuffers(SafeFileHandle h);

        [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "DeviceIoControl")]
        public static extern bool DeviceIoControlLength(SafeFileHandle h, uint code, IntPtr inBuffer, uint inSize,
            out long outBuffer, uint outSize, out uint returned, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "DeviceIoControl")]
        public static extern bool DeviceIoControlPlain(SafeFileHandle h, uint code, IntPtr inBuffer, uint inSize,
            IntPtr outBuffer, uint outSize, out uint returned, IntPtr overlapped);

        [DllImport("kernel32.dll")]
        public static extern uint SetThreadExecutionState(uint flags);

        [StructLayout(LayoutKind.Sequential)]
        public struct FLASHWINFO
        {
            public uint cbSize;
            public IntPtr hwnd;
            public uint dwFlags;
            public uint uCount;
            public uint dwTimeout;
        }

        public const uint FLASHW_ALL = 3;
        public const uint FLASHW_TIMERNOFG = 12;

        [DllImport("user32.dll")]
        public static extern bool FlashWindowEx(ref FLASHWINFO info);

        public static string Describe(string what, int error)
        {
            return what + ": " + new Win32Exception(error).Message + " (Windows error " + error + ")";
        }
    }

    // ------------------------------------------------------------------------------------
    //  Block I/O: one implementation for physical drives, one for ordinary files
    // ------------------------------------------------------------------------------------
    internal interface IBlockIO : IDisposable
    {
        long Length { get; }
        int Read(long offset, byte[] buffer, int count);
        void Write(long offset, byte[] buffer, int count);
        void Flush();
    }

    internal sealed class DeviceGoneException : IOException
    {
        public DeviceGoneException(string message) : base(message) { }
    }

    internal sealed class DeviceIO : IBlockIO
    {
        private readonly SafeFileHandle handle;
        private readonly string name;
        private readonly long length;

        public DeviceIO(int diskNumber, bool forWriting)
            : this(@"\\.\PhysicalDrive" + diskNumber.ToString(CultureInfo.InvariantCulture), forWriting, "disk " + diskNumber)
        {
        }

        public DeviceIO(string devicePath, bool forWriting, string label)
        {
            name = devicePath;
            uint access = Native.GENERIC_READ;
            if (forWriting) access |= Native.GENERIC_WRITE;
            handle = Native.CreateFileW(name, access, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE,
                IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int e = Marshal.GetLastWin32Error();
                throw new IOException(Native.Describe("Cannot open " + label, e));
            }
            uint returned;
            if (!Native.DeviceIoControlLength(handle, Native.IOCTL_DISK_GET_LENGTH_INFO, IntPtr.Zero, 0,
                out length, 8, out returned, IntPtr.Zero))
            {
                int e = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException(Native.Describe("Cannot read the size of " + label, e));
            }
        }

        public long Length { get { return length; } }

        private IOException Failure(string what, long offset, int error)
        {
            string text = Native.Describe(what + " failed on " + name + " at byte " + offset, error);
            if (error == 2 || error == 3 || error == 6 || error == 21 || error == 31 || error == 55 || error == 433 || error == 1167)
                return new DeviceGoneException(text + "\r\n\r\nThe drive was disconnected or stopped responding. Check the cable or use another USB port.");
            if (error == 19)
                return new DeviceGoneException(text + "\r\n\r\nThe drive is write-protected. If it has a lock switch, unlock it.");
            return new IOException(text);
        }

        private void Seek(long offset)
        {
            long newPosition;
            if (!Native.SetFilePointerEx(handle, offset, out newPosition, 0))
                throw Failure("Seek", offset, Marshal.GetLastWin32Error());
        }

        public int Read(long offset, byte[] buffer, int count)
        {
            Seek(offset);
            uint got;
            if (!Native.ReadFile(handle, buffer, (uint)count, out got, IntPtr.Zero))
                throw Failure("Read", offset, Marshal.GetLastWin32Error());
            return (int)got;
        }

        public void Write(long offset, byte[] buffer, int count)
        {
            Seek(offset);
            uint written;
            if (!Native.WriteFile(handle, buffer, (uint)count, out written, IntPtr.Zero))
                throw Failure("Write", offset, Marshal.GetLastWin32Error());
            if (written != (uint)count)
                throw new IOException("Write on " + name + " at byte " + offset + " was cut short.");
        }

        public void Flush()
        {
            Native.FlushFileBuffers(handle);
        }

        public void UpdateProperties()
        {
            uint returned;
            Native.DeviceIoControlPlain(handle, Native.IOCTL_DISK_UPDATE_PROPERTIES, IntPtr.Zero, 0,
                IntPtr.Zero, 0, out returned, IntPtr.Zero);
        }

        public void Dispose()
        {
            handle.Dispose();
        }
    }

    internal sealed class FileIO : IBlockIO
    {
        private readonly FileStream stream;

        public FileIO(string path, bool create)
        {
            if (create)
                stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 4096);
            else
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        }

        public long Length { get { return stream.Length; } }

        public int Read(long offset, byte[] buffer, int count)
        {
            stream.Position = offset;
            int total = 0;
            while (total < count)
            {
                int got = stream.Read(buffer, total, count - total);
                if (got <= 0) break;
                total += got;
            }
            return total;
        }

        public void Write(long offset, byte[] buffer, int count)
        {
            stream.Position = offset;
            stream.Write(buffer, 0, count);
        }

        public void Flush()
        {
            stream.Flush(true);
        }

        public void SetLength(long length)
        {
            stream.SetLength(length);
        }

        public void TrySetSparse()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            try
            {
                uint returned;
                Native.DeviceIoControlPlain(stream.SafeFileHandle, Native.FSCTL_SET_SPARSE, IntPtr.Zero, 0,
                    IntPtr.Zero, 0, out returned, IntPtr.Zero);
            }
            catch (Exception) { }
        }

        public void Dispose()
        {
            stream.Dispose();
        }
    }

    // ------------------------------------------------------------------------------------
    //  Job and CopyEngine
    // ------------------------------------------------------------------------------------
    internal sealed class Job
    {
        private long total;
        private long done;
        private readonly ConcurrentQueue<string> log = new ConcurrentQueue<string>();

        public volatile string Phase = "";
        public volatile bool CancelRequested;
        public volatile bool Cancelable = true;
        public volatile bool ShowBytes = true;
        public volatile bool Finished;
        public volatile bool Cancelled;
        public volatile string Error;
        public volatile string Summary;
        public volatile bool SummaryIsWarning;

        public volatile string OpenPath;
        public volatile string Opened;
        public volatile bool OpenedIsWim;
        public volatile bool DestinationErased;

        public long BadBytes;
        public long ConsecutiveBad;
        public long MismatchBlocks;
        public long FirstMismatch = -1;

        public long Total { get { return Interlocked.Read(ref total); } }
        public long Done { get { return Interlocked.Read(ref done); } }

        public void Begin(string phase, long newTotal)
        {
            Interlocked.Exchange(ref done, 0);
            Interlocked.Exchange(ref total, newTotal);
            Phase = phase;
        }

        public void Add(long n) { Interlocked.Add(ref done, n); }
        public void SetDone(long n) { Interlocked.Exchange(ref done, n); }

        public void Log(string line) { log.Enqueue(line); }
        public bool TryTakeLog(out string line) { return log.TryDequeue(out line); }

        public void ThrowIfCancelled()
        {
            if (CancelRequested) throw new OperationCanceledException();
        }
    }

    internal static class CopyEngine
    {
        public const int Chunk = 4 * 1024 * 1024;
        public const int Block = 64 * 1024;
        public const int Piece = 4096;
        public const long GiveUpAfterBad = 16L * 1024 * 1024;
        public const int WriteAttempts = 4;
        public static int RetryDelayMs = 1500;

        public static ulong[] NewHashTable(long length)
        {
            return new ulong[(length + Chunk - 1) / Chunk];
        }

        public static ulong Hash(byte[] data, int count)
        {
            ulong h = 14695981039346656037UL ^ (ulong)count;
            int i = 0;
            int words = count & ~7;
            for (; i < words; i += 8)
            {
                h = (h ^ BitConverter.ToUInt64(data, i)) * 1099511628211UL;
                h = (h << 29) | (h >> 35);
            }
            for (; i < count; i++)
                h = (h ^ data[i]) * 1099511628211UL;
            return h;
        }

        public static void Copy(Job job, IBlockIO src, IBlockIO dst, long length, bool firstChunkLast, bool skipBad, ulong[] hashes)
        {
            Copy(job, src, dst, length, firstChunkLast, skipBad, hashes, false);
        }

        public static void Copy(Job job, IBlockIO src, IBlockIO dst, long length, bool firstChunkLast, bool skipBad, ulong[] hashes, bool skipZeroWrites)
        {
            byte[] buffer = new byte[Chunk];
            long start = firstChunkLast ? Math.Min((long)Chunk, length) : 0;

            long pos = start;
            while (pos < length)
            {
                job.ThrowIfCancelled();
                int n = (int)Math.Min((long)Chunk, length - pos);
                CopyOne(job, src, dst, pos, buffer, n, skipBad, hashes, skipZeroWrites);
                pos += n;
            }

            if (start > 0)
            {
                job.ThrowIfCancelled();
                CopyOne(job, src, dst, 0, buffer, (int)start, skipBad, hashes, skipZeroWrites);
            }
            dst.Flush();
        }

        private static void CopyOne(Job job, IBlockIO src, IBlockIO dst, long pos, byte[] buffer, int n, bool skipBad, ulong[] hashes, bool skipZeroWrites)
        {
            ReadChunk(job, src, pos, buffer, n, skipBad);
            if (hashes != null) hashes[pos / Chunk] = Hash(buffer, n);
            if (!skipZeroWrites || !IsAllZero(buffer, n))
                WriteWithRetry(job, dst, pos, buffer, n);
            job.Add(n);
        }

        public static bool IsAllZero(byte[] data, int count)
        {
            int i = 0;
            int words = count & ~7;
            for (; i < words; i += 8)
                if (BitConverter.ToUInt64(data, i) != 0) return false;
            for (; i < count; i++)
                if (data[i] != 0) return false;
            return true;
        }

        public static void Verify(Job job, IBlockIO dst, long length, ulong[] hashes)
        {
            byte[] buffer = new byte[Chunk];
            long pos = 0;
            while (pos < length)
            {
                job.ThrowIfCancelled();
                int n = (int)Math.Min((long)Chunk, length - pos);
                bool readOk = false;
                for (int attempt = 0; attempt < 2 && !readOk; attempt++)
                {
                    try { readOk = dst.Read(pos, buffer, n) == n; }
                    catch (DeviceGoneException) { throw; }
                    catch (IOException) { readOk = false; }
                    if (!readOk && attempt == 0) Pause();
                }
                if (!readOk || Hash(buffer, n) != hashes[pos / Chunk])
                {
                    if (job.FirstMismatch < 0) job.FirstMismatch = pos;
                    job.MismatchBlocks++;
                }
                job.Add(n);
                pos += n;
            }
        }

        private static void Pause()
        {
            if (RetryDelayMs > 0) Thread.Sleep(RetryDelayMs);
        }

        private static string FirstLine(string text)
        {
            int i = text.IndexOf('\r');
            return i < 0 ? text : text.Substring(0, i);
        }

        private static void WriteWithRetry(Job job, IBlockIO dst, long offset, byte[] buffer, int count)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    dst.Write(offset, buffer, count);
                    return;
                }
                catch (DeviceGoneException) { throw; }
                catch (IOException ex)
                {
                    if (attempt >= WriteAttempts) throw;
                    job.Log("Write problem at byte " + offset + " (attempt " + attempt + " of " + WriteAttempts + "): " +
                            FirstLine(ex.Message) + " - trying again.");
                    job.ThrowIfCancelled();
                    Pause();
                }
            }
        }

        private static void ReadChunk(Job job, IBlockIO src, long offset, byte[] buffer, int count, bool skipBad)
        {
            IOException failure = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (src.Read(offset, buffer, count) == count)
                    {
                        job.ConsecutiveBad = 0;
                        return;
                    }
                    failure = new IOException("Read failed: the source returned less data than expected at byte " + offset + ".");
                }
                catch (DeviceGoneException) { throw; }
                catch (IOException ex) { failure = ex; }
                if (attempt == 0)
                {
                    job.ThrowIfCancelled();
                    Pause();
                }
            }
            if (!skipBad) throw failure;

            byte[] block = new byte[Block];
            for (int b = 0; b < count; b += Block)
            {
                job.ThrowIfCancelled();
                int bn = Math.Min(Block, count - b);
                if (TryRead(src, offset + b, block, bn))
                {
                    Buffer.BlockCopy(block, 0, buffer, b, bn);
                    job.ConsecutiveBad = 0;
                    continue;
                }
                for (int p = 0; p < bn; p += Piece)
                {
                    int n = Math.Min(Piece, bn - p);
                    if (TryRead(src, offset + b + p, block, n))
                    {
                        Buffer.BlockCopy(block, 0, buffer, b + p, n);
                        job.ConsecutiveBad = 0;
                        continue;
                    }
                    Array.Clear(buffer, b + p, n);
                    Interlocked.Add(ref job.BadBytes, n);
                    job.ConsecutiveBad += n;
                    if (job.ConsecutiveBad >= GiveUpAfterBad)
                        throw new IOException("Read failed: " + Util.Size(GiveUpAfterBad) + " in a row could not be read (around byte " +
                            (offset + b + p) + "). The source drive has stopped responding or is too damaged to copy this way.");
                }
            }
        }

        private static bool TryRead(IBlockIO src, long offset, byte[] buffer, int count)
        {
            try { return src.Read(offset, buffer, count) == count; }
            catch (DeviceGoneException) { throw; }
            catch (IOException) { return false; }
        }
    }

    // ------------------------------------------------------------------------------------
    //  Inventory and DiskPart
    // ------------------------------------------------------------------------------------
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

        public static void Detach(string vdisk)
        {
            Run("select vdisk file=\"" + vdisk + "\"\r\n" +
                "detach vdisk noerr\r\n",
                "Windows (diskpart) could not close " + vdisk + ".");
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
    internal static class Ventoy
    {
        private const string LatestApi = "https://api.github.com/repos/ventoy/Ventoy/releases/latest";
        private const string DownloadPrefix = "https://github.com/ventoy/Ventoy/releases/download/";

        public static string AppDirOverride = null;

        public static string AppDir
        {
            get
            {
                string dir = AppDirOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveCloner");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        private static string VentoyRoot { get { return Path.Combine(AppDir, "ventoy"); } }

        public static string FindInstaller()
        {
            if (!Directory.Exists(VentoyRoot)) return null;
            string[] found = Directory.GetFiles(VentoyRoot, "Ventoy2Disk.exe", SearchOption.AllDirectories);
            return found.Length > 0 ? found[0] : null;
        }

        private const string Advice = "\r\n\r\nOn a PC with internet, download the Windows zip from https://www.ventoy.net and then use " +
            "\"No internet on this PC? Use a Ventoy zip I already downloaded\" on the multi-boot tab.";

        public static string InstalledVersion(string exe)
        {
            Match m = Regex.Match(Path.GetFileName(Path.GetDirectoryName(exe)) ?? "", "^ventoy-([0-9][0-9A-Za-z.\\-]*)$", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        public static int CompareVersions(string a, string b)
        {
            string[] x = Regex.Split(a ?? "", "[^0-9]+"), y = Regex.Split(b ?? "", "[^0-9]+");
            for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
            {
                long xi = 0, yi = 0;
                if (i < x.Length) long.TryParse(x[i], NumberStyles.None, CultureInfo.InvariantCulture, out xi);
                if (i < y.Length) long.TryParse(y[i], NumberStyles.None, CultureInfo.InvariantCulture, out yi);
                if (xi != yi) return xi < yi ? -1 : 1;
            }
            return 0;
        }

        public static string Ensure(Job job)
        {
            string exe = FindInstaller();
            if (exe != null)
            {
                string have = InstalledVersion(exe);
                string latest = null;
                job.Begin("Checking for a newer Ventoy", 0);
                try
                {
                    PrepareNetwork();
                    latest = LatestVersion();
                }
                catch (Exception ex)
                {
                    job.Log("Could not check for a newer Ventoy (" + ex.Message + ").");
                }
                if (latest == null || have == null || CompareVersions(latest, have) <= 0)
                {
                    job.Log("Using Ventoy " + (have ?? "") + " from " + Path.GetDirectoryName(exe) +
                            (latest != null && have != null ? " - the latest version." : "."));
                    return exe;
                }
                job.Log("Ventoy " + latest + " is out (this PC has " + have + ") - downloading it.");
                try
                {
                    return Download(job);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    exe = FindInstaller();
                    if (exe == null) throw;
                    job.Log("The update failed (" + ex.Message.Split('\r')[0] + ") - using Ventoy " + have + " instead.");
                    return exe;
                }
            }
            return Download(job);
        }

        private static string Download(Job job)
        {
            string exe;
            job.Begin("Looking up the latest Ventoy release", 0);
            PrepareNetwork();

            string json = null;
            string zipUrl = null;
            try
            {
                json = HttpGetString(LatestApi);
                Match m = Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"([^\"]+-windows\\.zip)\"");
                if (m.Success && m.Groups[1].Value.StartsWith(DownloadPrefix, StringComparison.Ordinal))
                    zipUrl = m.Groups[1].Value;
            }
            catch (Exception ex)
            {
                job.Log("GitHub's release list did not answer (" + ex.Message + ") - trying the direct link.");
            }
            if (zipUrl == null)
            {
                json = null;
                try { zipUrl = LatestByRedirect(); }
                catch (Exception ex)
                {
                    throw new IOException("Could not reach GitHub to download Ventoy (" + ex.Message + ")." + Advice);
                }
            }

            string zipName = zipUrl.Substring(zipUrl.LastIndexOf('/') + 1);
            string zipPath = Path.Combine(AppDir, zipName);
            job.Log("Downloading " + zipUrl);
            job.Begin("Downloading Ventoy", 0);
            try
            {
                HttpDownload(zipUrl, zipPath, job, "Downloading Ventoy", null);
            }
            catch (WebException ex)
            {
                throw new IOException("The Ventoy download failed (" + ex.Message + ")." + Advice);
            }

            string actual = Sha256(zipPath);
            job.Log("SHA-256 of the download: " + actual);

            string listed = json != null ? DigestFor(json, zipName) : null;
            string source = "GitHub's release list";
            if (listed == null)
            {
                listed = PublishedSha256(zipUrl, zipName);
                source = "Ventoy's sha256.txt";
            }
            if (listed != null && listed != actual)
            {
                try { File.Delete(zipPath); } catch (Exception) { }
                throw new IOException("The downloaded Ventoy zip does not match the checksum in " + source + ". It was deleted - try again.");
            }
            job.Log(listed != null
                ? "Checksum matches the one in " + source + "."
                : "WARNING: no published checksum could be fetched to compare with; the file came over HTTPS from Ventoy's GitHub page.");

            try
            {
                exe = Unpack(zipPath);
            }
            catch (InvalidDataException)
            {
                try { File.Delete(zipPath); } catch (Exception) { }
                throw new IOException("The Ventoy download is damaged (not a valid zip). It was deleted - try again." + Advice);
            }
            job.Log("Ventoy unpacked to " + Path.GetDirectoryName(exe));
            return exe;
        }

        private static string LatestVersion()
        {
            HttpWebRequest r = Request("https://github.com/ventoy/Ventoy/releases/latest");
            r.AllowAutoRedirect = false;
            r.Timeout = 15000;
            using (HttpWebResponse resp = (HttpWebResponse)r.GetResponse())
            {
                string location = resp.Headers["Location"] ?? "";
                Match m = Regex.Match(location, "/releases/tag/v?([0-9][0-9A-Za-z.\\-]*)$");
                if (!m.Success) throw new IOException("GitHub gave an unexpected answer");
                return m.Groups[1].Value;
            }
        }

        private static string LatestByRedirect()
        {
            string version = LatestVersion();
            return DownloadPrefix + "v" + version + "/ventoy-" + version + "-windows.zip";
        }

        private static string PublishedSha256(string fileUrl, string fileName)
        {
            try
            {
                string text = HttpGetString(fileUrl.Substring(0, fileUrl.LastIndexOf('/') + 1) + "sha256.txt");
                Match m = Regex.Match(text, "(?im)^\\s*([0-9a-f]{64})\\s+\\*?" + Regex.Escape(fileName) + "\\s*$");
                return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
            }
            catch (Exception) { return null; }
        }

        public static string FindDataDrive(int diskNumber)
        {
            return FindLabelled(diskNumber, "Ventoy");
        }

        private const string WimPluginUrl = "https://github.com/ventoy/wimiso/releases/latest/download/ventoy_wimboot.img";
        private const string WimPluginV10 = "05e3aadd3374737546a8545c29405933cff5325b0e26cc605da942bf41a93137";

        public static string EnsureWimPlugin(Job job, string root)
        {
            string folder = Path.Combine(root, "ventoy");
            string target = Path.Combine(folder, "ventoy_wimboot.img");
            if (File.Exists(target)) return null;
            try
            {
                Directory.CreateDirectory(folder);
                PrepareNetwork();
                job.Log("Downloading Ventoy's WIM plugin: " + WimPluginUrl);
                HttpDownload(WimPluginUrl, target, job, "Downloading Ventoy's WIM plugin", root);
                string actual = Sha256(target, null, null);
                job.Log(actual == WimPluginV10
                    ? "WIM plugin installed (checksum matches the published v1.0 file)."
                    : "WIM plugin installed (SHA-256 " + actual + ").");
                return null;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return "Ventoy's WIM plugin could not be downloaded (" + ex.Message + "). Without it the .wim files will not start from the menu.";
            }
        }

        public static string FindLabelled(int diskNumber, string label)
        {
            DiskInfo d = Inventory.Find(diskNumber);
            if (d == null) return null;
            foreach (PartInfo p in d.Parts)
                if (p.Letter != '\0' && string.Equals(p.Label, label, StringComparison.OrdinalIgnoreCase))
                    return p.Letter + ":\\";
            return null;
        }

        public static string WaitForLabelled(int diskNumber, string label)
        {
            for (int i = 0; i < 8; i++)
            {
                try
                {
                    string root = FindLabelled(diskNumber, label);
                    if (root != null) return root;
                }
                catch (Exception) { }
                Thread.Sleep(1500);
            }
            return null;
        }

        public static string Unpack(string zipPath)
        {
            if (Directory.Exists(VentoyRoot)) Directory.Delete(VentoyRoot, true);
            Directory.CreateDirectory(VentoyRoot);
            ZipFile.ExtractToDirectory(zipPath, VentoyRoot);
            string exe = FindInstaller();
            if (exe == null)
                throw new IOException("That zip does not contain Ventoy2Disk.exe - is it the Windows download of Ventoy?");
            return exe;
        }

        public static void Install(Job job, string exe, int diskNumber, bool gpt, bool secureBoot, long reserveMb)
        {
            string dir = Path.GetDirectoryName(exe);
            string[] stale = { "cli_done.txt", "cli_percent.txt", "cli_log.txt" };
            foreach (string name in stale)
            {
                try { File.Delete(Path.Combine(dir, name)); } catch (Exception) { }
            }

            string args = "VTOYCLI /I /PhyDrive:" + diskNumber.ToString(CultureInfo.InvariantCulture);
            if (gpt) args += " /GPT";
            if (!secureBoot) args += " /NOSB";
            args += " /NOUSBCheck";
            if (reserveMb > 0) args += " /R:" + reserveMb.ToString(CultureInfo.InvariantCulture);
            job.Log("Running: Ventoy2Disk.exe " + args);

            job.Cancelable = false;
            job.ShowBytes = false;
            job.Begin("Installing Ventoy", 100);

            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.WorkingDirectory = dir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            int exitCode;
            using (Process p = Process.Start(psi))
            {
                Stopwatch watch = Stopwatch.StartNew();
                while (!p.WaitForExit(500))
                {
                    if (watch.Elapsed.TotalMinutes > 20)
                    {
                        try { p.Kill(); } catch (Exception) { }
                        throw new IOException("Ventoy did not finish within 20 minutes and was stopped.");
                    }
                    string pct = ReadTrimmed(Path.Combine(dir, "cli_percent.txt"));
                    int value;
                    if (pct != null && int.TryParse(pct, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                        job.SetDone(Math.Max(0, Math.Min(100, value)));
                }
                exitCode = p.ExitCode;
            }

            string done = ReadTrimmed(Path.Combine(dir, "cli_done.txt"));
            if (done == "0")
            {
                job.SetDone(100);
                return;
            }

            string tail = Tail(Path.Combine(dir, "cli_log.txt"), 12);
            if (done == null)
            {
                for (int i = 0; i < 5; i++)
                {
                    if (FindDataDrive(diskNumber) != null)
                    {
                        job.SetDone(100);
                        return;
                    }
                    Thread.Sleep(2000);
                }
            }
            if (done == null)
                throw new IOException("Ventoy finished (exit code " + exitCode + ") but did not report a result." + tail);
            throw new IOException("Ventoy reported that the install failed." + tail);
        }

        private static string ReadTrimmed(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader r = new StreamReader(fs))
                {
                    return r.ReadToEnd().Trim();
                }
            }
            catch (Exception) { return null; }
        }

        private static string Tail(string path, int lines)
        {
            string text = ReadTrimmed(path);
            if (string.IsNullOrEmpty(text)) return "";
            string[] all = text.Split(new char[] { '\n' });
            StringBuilder sb = new StringBuilder("\r\n\r\nLast lines of Ventoy's log:\r\n");
            for (int i = Math.Max(0, all.Length - lines); i < all.Length; i++)
                sb.Append(all[i].TrimEnd('\r')).Append("\r\n");
            return sb.ToString();
        }

        internal static void PrepareNetwork()
        {
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch (Exception) { }
            try
            {
                if (WebRequest.DefaultWebProxy != null)
                    WebRequest.DefaultWebProxy.Credentials = CredentialCache.DefaultCredentials;
            }
            catch (Exception) { }
        }

        private static HttpWebRequest Request(string url)
        {
            HttpWebRequest r = (HttpWebRequest)WebRequest.Create(url);
            r.UserAgent = "DriveCloner";
            r.AllowAutoRedirect = true;
            r.Timeout = 30000;
            r.ReadWriteTimeout = 60000;
            return r;
        }

        internal static string HttpGetString(string url)
        {
            using (WebResponse resp = Request(url).GetResponse())
            using (StreamReader reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }

        internal static void HttpDownload(string url, string path, Job job, string phase, string spaceRoot)
        {
            string partial = path + ".part";
            try
            {
                using (WebResponse resp = Request(url).GetResponse())
                {
                    long size = Math.Max(0, resp.ContentLength);
                    if (spaceRoot != null && size > 0)
                    {
                        long free = long.MaxValue;
                        try { free = new DriveInfo(spaceRoot).AvailableFreeSpace; } catch (Exception) { }
                        if (free < size + 16 * 1024 * 1024)
                            throw new IOException("Not enough room on " + spaceRoot + ".");
                    }
                    using (Stream input = resp.GetResponseStream())
                    using (FileStream output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        job.Begin(phase, size);
                        byte[] buffer = new byte[256 * 1024];
                        int got;
                        while ((got = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            job.ThrowIfCancelled();
                            output.Write(buffer, 0, got);
                            job.Add(got);
                        }
                        output.Flush(true);
                        if (size > 0 && output.Length != size)
                            throw new IOException("The download stopped early.");
                    }
                }
                if (File.Exists(path)) File.Delete(path);
                File.Move(partial, path);
            }
            finally
            {
                try { if (File.Exists(partial)) File.Delete(partial); } catch (Exception) { }
            }
        }

        internal static string DigestFor(string json, string fileName)
        {
            Match dig = Regex.Match(json, "\"name\"\\s*:\\s*\"" + Regex.Escape(fileName) +
                "\"(?:(?!\"browser_download_url\").)*?\"digest\"\\s*:\\s*\"sha256:([0-9a-fA-F]{64})\"", RegexOptions.Singleline);
            return dig.Success ? dig.Groups[1].Value.ToLowerInvariant() : null;
        }

        internal static string Sha256(string path, Job job, string phase)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan))
            {
                if (job != null) job.Begin(phase, fs.Length);
                byte[] buffer = new byte[1024 * 1024];
                int got;
                while ((got = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (job != null) { job.ThrowIfCancelled(); job.Add(got); }
                    sha.TransformBlock(buffer, 0, got, null, 0);
                }
                sha.TransformFinalBlock(buffer, 0, 0);
                StringBuilder sb = new StringBuilder(64);
                foreach (byte b in sha.Hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        private static string Sha256(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream fs = File.OpenRead(path))
            {
                byte[] hash = sha.ComputeHash(fs);
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }
    }

    internal static class RestoreKit
    {
        public const string ScriptName = "Restore-WIM.cmd";
        public const string ReadmeName = "How to restore a WIM from the boot menu.txt";

        private static readonly string[] Script =
        {
            "@echo off",
            "rem ---------------------------------------------------------------------------",
            "rem  Restore-WIM.cmd  -  made by DriveCloner",
            "rem  Puts a Windows image (.wim) onto a drive of THIS computer and makes it",
            "rem  bootable. Run it from the command prompt of a Windows installer or WinPE",
            "rem  (Shift+F10 on the first Setup screen). Keep it in the same folder as the",
            "rem  .wim files. It only uses diskpart, dism and bcdboot.",
            "rem ---------------------------------------------------------------------------",
            "setlocal EnableExtensions DisableDelayedExpansion",
            "title Restore a Windows image onto this PC",
            "set \"HERE=%~dp0\"",
            "set \"MYDRIVE=%~d0\"",
            "set \"MYLETTER=%MYDRIVE:~0,1%\"",
            "set \"TMPF=%TEMP%\\dc-diskpart.txt\"",
            "set \"OUTF=%TEMP%\\dc-out.txt\"",
            "",
            "echo.",
            "echo  ===================================================================",
            "echo   Restore a Windows image onto a drive of THIS computer.",
            "echo   The drive you choose will be COMPLETELY ERASED.",
            "echo  ===================================================================",
            "echo.",
            "echo  Images in %HERE%",
            "echo.",
            "dir /b \"%HERE%*.wim\" \"%HERE%*.esd\" 2>nul",
            "echo.",
            "set \"WIM=\"",
            "set /p \"WIM=Type the file name of the image, with .wim : \"",
            "if not defined WIM goto :cancel",
            "if not exist \"%HERE%%WIM%\" goto :nofile",
            "",
            "echo.",
            "dism /English /Get-ImageInfo /ImageFile:\"%HERE%%WIM%\"",
            "if errorlevel 1 goto :failed",
            "echo.",
            "set \"IDX=1\"",
            "set /p \"IDX=Type the Index number to restore [1] : \"",
            "echo %IDX%| findstr /r /x \"[0-9][0-9]*\" >nul",
            "if errorlevel 1 goto :cancel",
            "",
            "echo.",
            "> \"%TMPF%\" echo list disk",
            "diskpart /s \"%TMPF%\"",
            "echo.",
            "set \"DISK=\"",
            "set /p \"DISK=Type the number of the disk to ERASE and restore onto : \"",
            "if not defined DISK goto :cancel",
            "echo %DISK%| findstr /r /x \"[0-9][0-9]*\" >nul",
            "if errorlevel 1 goto :cancel",
            "",
            "> \"%TMPF%\" echo select disk %DISK%",
            ">> \"%TMPF%\" echo detail disk",
            "diskpart /s \"%TMPF%\" > \"%OUTF%\"",
            "if errorlevel 1 goto :nodisk",
            "echo.",
            "type \"%OUTF%\"",
            "",
            "rem Never erase the USB drive this script and the images are on.",
            "findstr /i \"VTOYEFI Ventoy IMAGES\" \"%OUTF%\" >nul",
            "if not errorlevel 1 goto :isusb",
            "findstr /r /c:\"[0-9]  *%MYLETTER%  \" \"%OUTF%\" >nul",
            "if not errorlevel 1 goto :isusb",
            "",
            "echo.",
            "set \"SURE=\"",
            "set /p \"SURE=Type ERASE to wipe disk %DISK% and restore the image. Anything else cancels : \"",
            "if /i not \"%SURE%\"==\"ERASE\" goto :cancel",
            "",
            "rem UEFI or old BIOS? WinPE records how this PC was started.",
            "set \"FW=UEFI\"",
            "set \"FWT=\"",
            "wpeutil UpdateBootInfo >nul 2>&1",
            "for /f \"tokens=3\" %%A in ('reg query HKLM\\System\\CurrentControlSet\\Control /v PEFirmwareType 2^>nul') do set \"FWT=%%A\"",
            "if \"%FWT%\"==\"0x1\" set \"FW=BIOS\"",
            "",
            "rem Two unused drive letters: one for the small boot partition, one for Windows.",
            "set \"SL=\"",
            "for %%L in (S T U V R Q P) do if not defined SL if not exist %%L:\\ set \"SL=%%L\"",
            "set \"WL=\"",
            "for %%L in (W Y Z O N M L) do if not defined WL if not exist %%L:\\ set \"WL=%%L\"",
            "if not defined SL goto :noletters",
            "if not defined WL goto :noletters",
            "",
            "> \"%TMPF%\" echo select disk %DISK%",
            ">> \"%TMPF%\" echo clean",
            "if \"%FW%\"==\"BIOS\" goto :mbr",
            ">> \"%TMPF%\" echo convert gpt",
            ">> \"%TMPF%\" echo create partition efi size=260",
            ">> \"%TMPF%\" echo format quick fs=fat32 label=System",
            ">> \"%TMPF%\" echo assign letter=%SL%",
            ">> \"%TMPF%\" echo create partition msr size=16",
            ">> \"%TMPF%\" echo create partition primary",
            ">> \"%TMPF%\" echo format quick fs=ntfs label=Windows",
            ">> \"%TMPF%\" echo assign letter=%WL%",
            "goto :partition",
            "",
            ":mbr",
            ">> \"%TMPF%\" echo convert mbr",
            ">> \"%TMPF%\" echo create partition primary size=500",
            ">> \"%TMPF%\" echo format quick fs=ntfs label=System",
            ">> \"%TMPF%\" echo active",
            ">> \"%TMPF%\" echo assign letter=%SL%",
            ">> \"%TMPF%\" echo create partition primary",
            ">> \"%TMPF%\" echo format quick fs=ntfs label=Windows",
            ">> \"%TMPF%\" echo assign letter=%WL%",
            "",
            ":partition",
            "echo.",
            "echo  Preparing disk %DISK% for %FW% ...",
            "diskpart /s \"%TMPF%\"",
            "if errorlevel 1 goto :failed",
            "",
            "echo.",
            "echo  Restoring the image. This takes a while ...",
            "dism /Apply-Image /ImageFile:\"%HERE%%WIM%\" /Index:%IDX% /ApplyDir:%WL%:\\",
            "if errorlevel 1 goto :failed",
            "",
            "echo.",
            "echo  Making the drive bootable ...",
            "bcdboot %WL%:\\Windows /s %SL%: /f %FW%",
            "if errorlevel 1 goto :failed",
            "",
            "echo.",
            "echo  ===================================================================",
            "echo   DONE. Take out the USB drive and restart the PC:  wpeutil reboot",
            "echo  ===================================================================",
            "goto :end",
            "",
            ":nofile",
            "echo.",
            "echo  That file was not found in %HERE%",
            "goto :end",
            "",
            ":nodisk",
            "echo.",
            "echo  There is no disk with that number.",
            "goto :end",
            "",
            ":isusb",
            "echo.",
            "echo  That is the USB drive this tool and your images are on. It was NOT erased.",
            "echo  Start again and choose the disk inside the computer.",
            "goto :end",
            "",
            ":noletters",
            "echo.",
            "echo  No free drive letters were found. Nothing was erased.",
            "goto :end",
            "",
            ":failed",
            "echo.",
            "echo  SOMETHING WENT WRONG - read the message above. The chosen disk may be",
            "echo  erased or half restored; fix the problem and run this again.",
            "goto :end",
            "",
            ":cancel",
            "echo.",
            "echo  Cancelled. Nothing was erased.",
            "",
            ":end",
            "echo.",
            "endlocal",
        };

        private static readonly string[] Readme =
        {
            "HOW TO PUT A WINDOWS IMAGE (.WIM) ONTO A PC FROM THE BOOT-MENU DRIVE",
            "=====================================================================",
            "",
            "You need on the USB drive:",
            "  - on the \"Ventoy\" part : any Windows 10 or 11 installer ISO",
            "  - on the \"IMAGES\" part : your .wim file(s) and Restore-WIM.cmd, together,",
            "                           not inside a sub-folder",
            "",
            "Steps on the PC you want to restore:",
            "  1. Start the PC from the USB drive and pick the Windows installer ISO in",
            "     the menu.",
            "  2. When the first Windows Setup screen appears, press Shift+F10.",
            "     A black command window opens.",
            "  3. Type this line exactly and press Enter:",
            "",
            "     for %d in (C D E F G H I J K L) do if exist %d:\\Restore-WIM.cmd %d:\\Restore-WIM.cmd",
            "",
            "  4. Answer the questions: which image, which Index, which disk.",
            "     The disk you choose is erased. The tool refuses to erase the USB drive.",
            "  5. When it says DONE, take out the USB drive and type:  wpeutil reboot",
            "",
            "Notes",
            "  - The tool makes the right kind of boot partition by itself (UEFI or old",
            "    BIOS), matching how the PC was started.",
            "  - An image taken from one PC and restored onto other PCs should be",
            "    prepared with Sysprep (generalize) before it is captured, otherwise the",
            "    copies share the same computer identity.",
            "  - Inside Windows you can do the same thing with DriveCloner:",
            "    \"Restore a backup\" tab.",
        };

        public static bool Write(string folder)
        {
            try
            {
                File.WriteAllText(Path.Combine(folder, ScriptName), string.Join("\r\n", Script) + "\r\n", Encoding.ASCII);
                File.WriteAllText(Path.Combine(folder, ReadmeName), string.Join("\r\n", Readme) + "\r\n", Encoding.ASCII);
                return true;
            }
            catch (Exception) { return false; }
        }
    }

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
            int code = Proc.Run(Tool("dism.exe"), "/English " + args, job, delegate(string piece)
            {
                Match m = Regex.Match(piece, @"(\d{1,3}\.\d)%");
                double percent;
                if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out percent))
                    job.SetDone((long)Math.Max(0, Math.Min(1000, percent * 10)));
            }, output);
            if (code != 0)
                throw new IOException("Windows' imaging tool (DISM) stopped with code " + code + ".");
            job.SetDone(1000);
        }

        public static void Apply(Job job, string wimPath, int index, string root)
        {
            RunDism(job, "/Apply-Image /ImageFile:\"" + wimPath + "\" /Index:" + index.ToString(CultureInfo.InvariantCulture) +
                         " /ApplyDir:" + root + " /CheckIntegrity", "Unpacking Windows onto the drive");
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

        public static void Capture(Job job, string root, string wimPath, string name, bool smallest)
        {
            string safeName = name.Replace("\"", "'").Trim();
            if (safeName.Length == 0) safeName = "Backup";
            RunDism(job, "/Capture-Image /ImageFile:\"" + wimPath + "\" /CaptureDir:" + root + " /Name:\"" + safeName + "\"" +
                         " /Compress:" + (smallest ? "max" : "fast") + " /CheckIntegrity", "Saving the drive into the WIM");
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
            string full = "$ErrorActionPreference = 'Stop'\r\n[Console]::OutputEncoding = [Text.Encoding]::UTF8\r\n" + script;
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(full));
            ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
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

    internal sealed class VmInfo
    {
        public string Name = "";
        public string State = "";
        public string Generation = "";
        public string DiskPath = "";

        public override string ToString()
        {
            return Name + "   -   " + State + "   (generation " + Generation + (DiskPath.Length > 0 ? ", " + Path.GetFileName(DiskPath) : ", no disk") + ")";
        }
    }

    internal static class HyperV
    {
        private const string Cred =
            "$pw = " + Ps.ReadSecret + "\r\n" +
            "$cred = New-Object System.Management.Automation.PSCredential({0}, (ConvertTo-SecureString $pw -AsPlainText -Force))\r\n";

        public static List<VmInfo> List()
        {
            string text = Ps.Must(
                "Get-VM | ForEach-Object {\r\n" +
                "  $d = Get-VMHardDiskDrive -VM $_ | Sort-Object ControllerType, ControllerNumber, ControllerLocation | Select-Object -First 1\r\n" +
                "  \"{0}`t{1}`t{2}`t{3}\" -f $_.Name, $_.State, $_.Generation, $(if ($d) { $d.Path } else { '' })\r\n" +
                "}\r\n", null, 60000, "Could not list the Hyper-V virtual machines.");
            List<VmInfo> list = new List<VmInfo>();
            foreach (string line in text.Replace("\r", "").Split('\n'))
            {
                string[] f = line.Split('\t');
                if (f.Length < 4) continue;
                VmInfo v = new VmInfo();
                v.Name = f[0];
                v.State = f[1];
                v.Generation = f[2];
                v.DiskPath = f[3];
                list.Add(v);
            }
            return list;
        }

        public static string State(string vm)
        {
            return Ps.Must("(Get-VM -Name " + Ps.Q(vm) + ").State.ToString()", null, 60000, "Could not read the state of VM " + vm + ".").Trim();
        }

        public static string BootDiskPath(string vm)
        {
            return Ps.Must("$d = Get-VMHardDiskDrive -VMName " + Ps.Q(vm) + " | Sort-Object ControllerType, ControllerNumber, ControllerLocation | " +
                           "Select-Object -First 1\r\nif ($d) { $d.Path }", null, 60000, "Could not find the disk of VM " + vm + ".").Trim();
        }

        public static void Checkpoint(string vm, string name)
        {
            Ps.Must("Checkpoint-VM -Name " + Ps.Q(vm) + " -SnapshotName " + Ps.Q(name), null, 600000,
                    "Could not take a checkpoint of VM " + vm + ".");
        }

        public static void StartAndSignIn(string vm, string user, string password)
        {
            Ps.Must(string.Format(Cred, Ps.Q(user)) +
                "if ((Get-VM -Name " + Ps.Q(vm) + ").State -ne 'Running') { Start-VM -Name " + Ps.Q(vm) + " }\r\n" +
                "$until = (Get-Date).AddMinutes(5)\r\n" +
                "while ($true) {\r\n" +
                "  try { Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock { 1 } | Out-Null; break }\r\n" +
                "  catch {\r\n" +
                "    if ($_.Exception.Message -match 'credential|password|user name') { throw 'The VM refused the user name or password: ' + $_.Exception.Message }\r\n" +
                "    if ((Get-Date) -gt $until) { throw 'Could not sign in to the VM within 5 minutes: ' + $_.Exception.Message }\r\n" +
                "    Start-Sleep -Seconds 5\r\n" +
                "  }\r\n" +
                "}\r\n", password, 420000, "Could not start or sign in to VM " + vm + ".");
        }

        public static void StartSysprep(string vm, string user, string password)
        {
            Ps.Must(string.Format(Cred, Ps.Q(user)) +
                "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock {\r\n" +
                "  $exe = Join-Path $env:WINDIR 'System32\\Sysprep\\sysprep.exe'\r\n" +
                "  if (Get-Process sysprep -ErrorAction SilentlyContinue) { throw 'Sysprep is already open in the VM - close it there first.' }\r\n" +
                "  Start-Process -FilePath $exe -ArgumentList '/generalize','/oobe','/shutdown','/quiet'\r\n" +
                "}\r\n", password, 120000, "Could not start Sysprep in VM " + vm + ".");
        }

        public static bool? SysprepRunning(string vm, string user, string password)
        {
            StringBuilder output = new StringBuilder();
            try
            {
                int code = Ps.Run(string.Format(Cred, Ps.Q(user)) +
                    "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock { [bool](Get-Process sysprep -ErrorAction SilentlyContinue) }\r\n",
                    password, 60000, output);
                if (code != 0) return null;
            }
            catch (Exception) { return null; }
            string text;
            lock (output) text = output.ToString();
            if (text.IndexOf("True", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (text.IndexOf("False", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return null;
        }

        public static string SysprepErrors(string vm, string user, string password)
        {
            try
            {
                return Ps.Must(string.Format(Cred, Ps.Q(user)) +
                    "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock {\r\n" +
                    "  $log = Join-Path $env:WINDIR 'System32\\Sysprep\\Panther\\setuperr.log'\r\n" +
                    "  if (Test-Path $log) { Get-Content $log -Tail 12 }\r\n" +
                    "}\r\n", password, 60000, "");
            }
            catch (Exception) { return ""; }
        }
    }

    // ------------------------------------------------------------------------------------
    //  New Modules: UserAccountExtractor, UtilmanRecoveryManager, OfflineSamInspector
    // ------------------------------------------------------------------------------------
    internal sealed class UserAccountInfo
    {
        public string Username = "";
        public string FullName = "";
        public bool IsAdministrator;
        public bool IsEnabled;
        public string Description = "";

        public override string ToString()
        {
            return Username + (FullName.Length > 0 ? " (" + FullName + ")" : "") +
                   (IsAdministrator ? " [Administrator]" : " [Regular User]") +
                   (IsEnabled ? "" : " [Disabled]");
        }
    }

    internal static class UserAccountExtractor
    {
        public static List<UserAccountInfo> GetLocalUsers()
        {
            List<UserAccountInfo> list = new List<UserAccountInfo>();
            string script =
                "$accounts = Get-CimInstance Win32_UserAccount -Filter \"LocalAccount=True\"\r\n" +
                "foreach ($acc in $accounts) {\r\n" +
                "  $isAdmin = $false\r\n" +
                "  try {\r\n" +
                "    $groups = Get-CimAssociatedGroup -CimInstance $acc -ErrorAction SilentlyContinue\r\n" +
                "    foreach ($g in $groups) {\r\n" +
                "      if ($g.Name -eq 'Administrators' -or $g.Name -eq '×ž× ×”×œ×™×') { $isAdmin = $true }\r\n" +
                "    }\r\n" +
                "  } catch {}\r\n" +
                "  \"{0}`t{1}`t{2}`t{3}`t{4}\" -f $acc.Name, $acc.FullName, $isAdmin, (-not $acc.Disabled), $acc.Description\r\n" +
                "}\r\n";

            try
            {
                string output = Ps.Must(script, null, 30000, "Could not retrieve local user accounts.");
                foreach (string line in output.Replace("\r", "").Split('\n'))
                {
                    string[] f = line.Split('\t');
                    if (f.Length < 4) continue;
                    UserAccountInfo info = new UserAccountInfo();
                    info.Username = f[0];
                    info.FullName = f[1];
                    bool.TryParse(f[2], out info.IsAdministrator);
                    bool.TryParse(f[3], out info.IsEnabled);
                    info.Description = f.Length > 4 ? f[4] : "";
                    list.Add(info);
                }
            }
            catch (Exception) { }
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

            string mountName = "DC_OFFLINE_SAM_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string regExe = Path.Combine(Environment.SystemDirectory, "reg.exe");
            List<OfflineSamUser> users = new List<OfflineSamUser>();

            job.Log("Mounting offline SAM hive: " + samPath);
            StringBuilder loadOut = new StringBuilder();
            int loadCode = Proc.Run(regExe, "load HKLM\\" + mountName + " \"" + samPath + "\"", job, null, loadOut);
            if (loadCode != 0)
                throw new IOException("Failed to mount offline SAM hive (reg load exit " + loadCode + "): " + Proc.Tail(loadOut, 4));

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
                // Drop our managed handles before asking reg.exe to unload the hive.
                GC.Collect();
                GC.WaitForPendingFinalizers();
                StringBuilder unloadOut = new StringBuilder();
                int unloadCode = Proc.Run(regExe, "unload HKLM\\" + mountName, null, null, unloadOut);
                if (unloadCode != 0)
                    job.Log("Warning: could not unload the offline SAM hive (reg unload exit " + unloadCode + "); it is released on reboot.");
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
            head.ForeColor = Color.Firebrick;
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

            ok = new Button();
            ok.Text = "Erase and continue";
            ok.Enabled = false;
            ok.DialogResult = DialogResult.OK;
            ok.SetBounds(300, 258, 150, 30);

            Button cancel = new Button();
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
    internal sealed class MainForm : Form
    {
        private readonly TabControl tabs = new TabControl();
        private readonly ComboBox cbSrc = new ComboBox();
        private readonly ComboBox cbDst = new ComboBox();
        private readonly ComboBox cbVt = new ComboBox();
        private readonly Label lblInfo = new Label();
        private readonly CheckBox chkVerify = new CheckBox();
        private readonly CheckBox chkSkipBad = new CheckBox();
        private readonly CheckBox chkGpt = new CheckBox();
        private readonly CheckBox chkSecureBoot = new CheckBox();
        private readonly Button btnRefresh = new Button();
        private readonly Button btnClone = new Button();
        private readonly Button btnTest = new Button();
        // "Back up a drive" tab
        private readonly ComboBox cbBkDrive = new ComboBox();
        private readonly RadioButton rbBkImg = new RadioButton();
        private readonly RadioButton rbBkWim = new RadioButton();
        private readonly RadioButton rbBkFiles = new RadioButton();
        private readonly Label lblBkKind = new Label();
        private readonly Label lblBkPart = new Label();
        private readonly ComboBox cbBkPart = new ComboBox();
        private readonly CheckBox chkBkVerify = new CheckBox();
        private readonly CheckBox chkBkSkipBad = new CheckBox();
        private readonly CheckBox chkBkSmall = new CheckBox();
        private readonly TextBox txtBkFile = new TextBox();
        private readonly Button btnBkBrowse = new Button();
        private readonly Button btnBkStart = new Button();
        private string bkSuggested = "";
        // "Restore a backup" tab
        private readonly TextBox txtRsFile = new TextBox();
        private readonly Button btnRsBrowse = new Button();
        private readonly Label lblRsKind = new Label();
        private readonly Label lblRsEdition = new Label();
        private readonly ComboBox cbRsEdition = new ComboBox();
        private readonly ComboBox cbRsDrive = new ComboBox();
        private readonly CheckBox chkRsOption = new CheckBox();
        private readonly Button btnRsStart = new Button();
        private string rsMode = "";
        // "Boot USB" tab
        private readonly CheckBox chkImagesPart = new CheckBox();
        private readonly NumericUpDown nudIsoGb = new NumericUpDown();
        private readonly Button btnVtRescue = new Button();
        private string editionsFor = "";
        private HashSet<string> knownDisks;
        private List<DiskInfo> allDisks = new List<DiskInfo>();
        private string isoSpaceFor = "";
        private readonly LinkLabel lnkCopyLog = new LinkLabel();
        private readonly System.Windows.Forms.Timer plugTimer = new System.Windows.Forms.Timer();
        private string lastDriveSignature = "";
        private const string Title = "DriveCloner";
        private readonly Button btnVtRefresh = new Button();
        private readonly Button btnVtInstall = new Button();
        private readonly Button btnVtAdd = new Button();
        private readonly LinkLabel lnkZip = new LinkLabel();
        private readonly ProgressBar bar = new ProgressBar();
        private readonly Button btnCancel = new Button();
        private readonly Label lblStatus = new Label();
        private readonly CheckBox chkShutdown = new CheckBox();
        private readonly TextBox txtLog = new TextBox();
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly Button btnRsCheck = new Button();
        private readonly Button btnRsOpen = new Button();
        private string openedChild;
        private string openedMount;

        // "Recovery & Accounts" tab controls
        private readonly ComboBox cbRecTargetDrive = new ComboBox();
        private readonly Button btnRecRefreshDrives = new Button();
        private readonly Label lblRecUtilmanStatus = new Label();
        private readonly Button btnRecEnableUtilman = new Button();
        private readonly Button btnRecRestoreUtilman = new Button();
        private readonly Button btnRecAuditSam = new Button();
        private readonly ComboBox cbRecLocalUsers = new ComboBox();
        private readonly TextBox txtRecNewPass = new TextBox();
        private readonly Button btnRecResetPass = new Button();

        // "Image from a VM" tab
        private readonly RadioButton rbVmHyperV = new RadioButton();
        private readonly RadioButton rbVmFile = new RadioButton();
        private readonly ComboBox cbVm = new ComboBox();
        private readonly Button btnVmRefresh = new Button();
        private readonly TextBox txtVmFile = new TextBox();
        private readonly Button btnVmFileBrowse = new Button();
        private readonly CheckBox chkVmSysprep = new CheckBox();
        private readonly Label lblVmUser = new Label();
        private readonly TextBox txtVmUser = new TextBox();
        private readonly Label lblVmPass = new Label();
        private readonly TextBox txtVmPass = new TextBox();
        private readonly CheckBox chkVmCheckpoint = new CheckBox();
        private readonly Label lblVmInfo = new Label();
        private readonly TextBox txtVmOut = new TextBox();
        private readonly Button btnVmOutBrowse = new Button();
        private readonly CheckBox chkVmSmall = new CheckBox();
        private readonly Button btnVmStart = new Button();
        private bool vmsLoaded;
        private string vmOutSuggested = "";

        private Job job;
        private string lastPhase = "";
        private long lastDone;
        private DateTime lastSample;
        private double speed;

        public MainForm()
        {
            Text = Title;
            Font = new Font("Segoe UI", Ui.Pt(9f));
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) { }
            ClientSize = new Size(780, 660);
            MinimumSize = new Size(796, 600);

            tabs.SetBounds(12, 12, 756, 284);
            tabs.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            tabs.TabPages.Add(BuildBackupTab());
            tabs.TabPages.Add(BuildRestoreTab());
            tabs.TabPages.Add(BuildCloneTab());
            tabs.TabPages.Add(BuildVmTab());
            tabs.TabPages.Add(BuildVentoyTab());
            tabs.TabPages.Add(BuildRecoveryTab());
            tabs.SelectedIndexChanged += delegate
            {
                if (tabs.SelectedTab != null && tabs.SelectedTab.Text == "Image from a VM" && rbVmHyperV.Checked && !vmsLoaded && job == null)
                    LoadVms(false);
            };

            bar.SetBounds(12, 308, 660, 22);
            bar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            bar.Maximum = 1000;

            btnCancel.Text = "Cancel";
            btnCancel.SetBounds(682, 305, 86, 28);
            btnCancel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnCancel.Enabled = false;
            btnCancel.Click += delegate
            {
                if (job != null && job.Cancelable)
                {
                    job.CancelRequested = true;
                    btnCancel.Enabled = false;
                    lblStatus.Text = "Cancelling...";
                }
            };

            lblStatus.SetBounds(12, 338, 520, 20);
            lblStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            lblStatus.Text = "Ready.";

            chkShutdown.Text = "Shut down the PC when done";
            chkShutdown.SetBounds(520, 336, 186, 22);
            chkShutdown.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            lnkCopyLog.Text = "Copy log";
            lnkCopyLog.AutoSize = true;
            lnkCopyLog.Location = new Point(710, 338);
            lnkCopyLog.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            lnkCopyLog.LinkClicked += delegate
            {
                try
                {
                    Clipboard.SetText(txtLog.Text.Length > 0 ? txtLog.Text : " ");
                    lblStatus.Text = "Log copied - paste it wherever you need it.";
                }
                catch (Exception) { }
            };

            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.BackColor = SystemColors.Window;
            txtLog.Font = new Font("Consolas", Ui.Pt(9f));
            txtLog.SetBounds(12, 364, 756, 284);
            txtLog.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;

            Controls.AddRange(new Control[] { tabs, bar, btnCancel, lblStatus, chkShutdown, lnkCopyLog, txtLog });

            timer.Interval = 400;
            timer.Tick += delegate { OnTick(); };

            plugTimer.Interval = 1500;
            plugTimer.Tick += delegate
            {
                if (job != null) { plugTimer.Stop(); return; }
                if (!CanFocus || cbSrc.DroppedDown || cbDst.DroppedDown || cbVt.DroppedDown || cbBkDrive.DroppedDown ||
                    cbBkPart.DroppedDown || cbRsDrive.DroppedDown || cbRsEdition.DroppedDown) return;
                plugTimer.Stop();
                RefreshDisks(true);
                UpdateRecoveryDriveStatus();
            };

            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (job != null && !job.Finished)
                {
                    e.Cancel = true;
                    MessageBox.Show(this, "An operation is still running. Press Cancel and wait for it to stop before closing.",
                        "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                CloseOpenedBackup();
            };

            Shown += delegate
            {
                AppendLog("Back up a drive: saves a drive into one file - an exact copy of the whole drive (.vhd), or just Windows, much smaller (.wim).");
                AppendLog("Restore a backup: puts such a file back onto a drive, opens it to copy single files out, or checks it for damage.");
                AppendLog("Copy drive to drive: copies every sector of one drive onto another, so the copy boots the same way the original does.");
                AppendLog("Image from a VM: runs Sysprep in a Hyper-V virtual machine (or takes any VM's disk file) and saves its Windows into a .wim.");
                AppendLog("Boot USB: makes a USB drive that offers your ISO files - and a backup / restore tool - when a PC starts.");
                AppendLog("Plug in a drive at any time: it is picked by itself as the drive to back up and to copy from.");
                AppendLog("Not sure? \"Test (changes nothing)\" on the copy tab checks both drives without writing anything.");
                AppendLog("This log is also saved to " + LogPath);
                AppendLog("");
                RefreshDisks(false);
            };

            Ui.Fit(this);
            float zoom = Ui.Factor();
            if (zoom > 1.01f) MinimumSize = new Size((int)(796 * zoom), (int)(600 * zoom));
        }

        private static string LogPath
        {
            get { return Path.Combine(Ventoy.AppDir, "DriveCloner.log"); }
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_DEVICECHANGE = 0x0219;
            if (m.Msg == WM_DEVICECHANGE)
            {
                long what = m.WParam.ToInt64();
                if (what == 0x0007 || what == 0x8000 || what == 0x8004)
                {
                    plugTimer.Stop();
                    plugTimer.Start();
                }
            }
            base.WndProc(ref m);
        }

        // ---------------------------------------------------------------- layout

        private static readonly Size PageSize = new Size(748, 256);

        private TabPage BuildRecoveryTab()
        {
            TabPage page = new TabPage("Recovery & Accounts");
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;

            Label l1 = new Label();
            l1.Text = "Target Windows partition (offline/mounted drive or running OS):";
            l1.SetBounds(12, 10, 480, 18);

            cbRecTargetDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            cbRecTargetDrive.SetBounds(12, 30, 596, 24);
            cbRecTargetDrive.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cbRecTargetDrive.SelectedIndexChanged += delegate { UpdateRecoveryDriveStatus(); };

            btnRecRefreshDrives.Text = "Refresh";
            btnRecRefreshDrives.SetBounds(616, 28, 118, 27);
            btnRecRefreshDrives.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecRefreshDrives.Click += delegate { RefreshRecoveryDrives(); };

            lblRecUtilmanStatus.Text = "Select a Windows partition to inspect Utilman recovery status or audit offline SAM accounts.";
            lblRecUtilmanStatus.ForeColor = SystemColors.GrayText;
            lblRecUtilmanStatus.SetBounds(12, 60, 722, 18);
            lblRecUtilmanStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            btnRecEnableUtilman.Text = "Enable Utilman CMD";
            btnRecEnableUtilman.SetBounds(12, 84, 175, 30);
            btnRecEnableUtilman.Click += delegate { StartEnableUtilman(); };

            btnRecRestoreUtilman.Text = "Restore Original Utilman";
            btnRecRestoreUtilman.SetBounds(195, 84, 185, 30);
            btnRecRestoreUtilman.Click += delegate { StartRestoreUtilman(); };

            btnRecAuditSam.Text = "Audit Offline SAM Users";
            btnRecAuditSam.SetBounds(388, 84, 195, 30);
            btnRecAuditSam.Click += delegate { StartAuditOfflineSam(); };

            Label sep = new Label();
            sep.BorderStyle = BorderStyle.Fixed3D;
            sep.SetBounds(12, 126, 722, 2);
            sep.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label l2 = new Label();
            l2.Text = "Local Windows Account Management (Current System):";
            l2.Font = new Font(Font, FontStyle.Bold);
            l2.SetBounds(12, 138, 500, 18);

            Label lUser = new Label();
            lUser.Text = "Local User:";
            lUser.SetBounds(12, 166, 75, 18);

            cbRecLocalUsers.DropDownStyle = ComboBoxStyle.DropDownList;
            cbRecLocalUsers.SetBounds(90, 163, 300, 24);

            Button btnRecLoadLocal = new Button();
            btnRecLoadLocal.Text = "Audit & Log Users";
            btnRecLoadLocal.SetBounds(398, 161, 145, 27);
            btnRecLoadLocal.Click += delegate { AuditAndPopulateLocalUsers(); };

            Label lPass = new Label();
            lPass.Text = "New Password:";
            lPass.SetBounds(12, 202, 92, 18);

            txtRecNewPass.SetBounds(108, 199, 282, 23);
            txtRecNewPass.UseSystemPasswordChar = true;

            btnRecResetPass.Text = "Set Local Password";
            btnRecResetPass.SetBounds(398, 197, 165, 28);
            btnRecResetPass.Click += delegate { StartResetLocalPassword(); };

            page.Controls.AddRange(new Control[] {
                l1, cbRecTargetDrive, btnRecRefreshDrives, lblRecUtilmanStatus,
                btnRecEnableUtilman, btnRecRestoreUtilman, btnRecAuditSam,
                sep, l2, lUser, cbRecLocalUsers, btnRecLoadLocal,
                lPass, txtRecNewPass, btnRecResetPass
            });

            RefreshRecoveryDrives();
            return page;
        }

        private void RefreshRecoveryDrives()
        {
            cbRecTargetDrive.Items.Clear();
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady) continue;
                    string winDir = Path.Combine(di.Name, "Windows", "System32");
                    if (Directory.Exists(winDir))
                    {
                        string label = string.IsNullOrEmpty(di.VolumeLabel) ? "Windows Volume" : di.VolumeLabel;
                        cbRecTargetDrive.Items.Add(di.Name + "  (" + label + " - " + Util.Size(di.TotalSize) + ")");
                    }
                }
                catch (Exception) { }
            }
            if (cbRecTargetDrive.Items.Count > 0)
                cbRecTargetDrive.SelectedIndex = 0;
            UpdateRecoveryDriveStatus();
        }

        private string SelectedRecoveryRoot()
        {
            string item = cbRecTargetDrive.SelectedItem as string;
            if (string.IsNullOrEmpty(item) || item.Length < 3) return null;
            return item.Substring(0, 3);
        }

        private void UpdateRecoveryDriveStatus()
        {
            string root = SelectedRecoveryRoot();
            if (root == null)
            {
                lblRecUtilmanStatus.Text = "No Windows partition found.";
                lblRecUtilmanStatus.ForeColor = SystemColors.GrayText;
                return;
            }
            bool patched = UtilmanRecoveryManager.IsUtilmanPatched(root);
            if (patched)
            {
                lblRecUtilmanStatus.Text = "Status on " + root + ": Utilman recovery is ENABLED (utilman.exe.bak exists).";
                lblRecUtilmanStatus.ForeColor = Color.DarkOrange;
            }
            else
            {
                lblRecUtilmanStatus.Text = "Status on " + root + ": Standard Utilman.exe is intact.";
                lblRecUtilmanStatus.ForeColor = Color.DarkGreen;
            }
        }

        private void StartEnableUtilman()
        {
            string root = SelectedRecoveryRoot();
            if (root == null) { Info("Select a target Windows partition first."); return; }
            if (string.Equals(root, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
            {
                if (MessageBox.Show(this, "You selected the currently running Windows drive (" + root + "). Usually Utilman replacement is performed on an offline/target drive. Continue anyway?",
                    "DriveCloner - Utilman Recovery", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }
            StartOp(delegate(Job j)
            {
                j.Begin("Enabling Utilman CMD recovery", 0);
                UtilmanRecoveryManager.EnableUtilmanCmd(j, root);
                j.Summary = "Utilman recovery enabled on " + root + ". Pressing Win+U or clicking Accessibility at the login screen will open an elevated Command Prompt.";
            });
        }

        private void StartRestoreUtilman()
        {
            string root = SelectedRecoveryRoot();
            if (root == null) { Info("Select a target Windows partition first."); return; }
            StartOp(delegate(Job j)
            {
                j.Begin("Restoring original Utilman.exe", 0);
                UtilmanRecoveryManager.RestoreUtilman(j, root);
                j.Summary = "Original utilman.exe restored on " + root + ".";
            });
        }

        private void StartAuditOfflineSam()
        {
            string root = SelectedRecoveryRoot();
            if (root == null) { Info("Select a target Windows partition first."); return; }
            if (string.Equals(root, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
            {
                Info("Cannot mount the active SAM hive of the currently running Windows OS because it is locked by the kernel. Use 'Audit & Log Users' below for the active OS, or select an offline Windows drive.");
                return;
            }
            StartOp(delegate(Job j)
            {
                j.Begin("Auditing offline SAM registry hive", 0);
                List<OfflineSamUser> users = OfflineSamInspector.LoadOfflineSamAndAudit(j, root);
                j.Summary = "Offline SAM audit completed for " + root + ". Found " + users.Count + " user account(s) (logged to DriveCloner.log).";
            });
        }

        private void AuditAndPopulateLocalUsers()
        {
            cbRecLocalUsers.Items.Clear();
            List<UserAccountInfo> users = UserAccountExtractor.GetLocalUsers();
            AppendLog("=== Local User & Administrator Audit ===");
            foreach (UserAccountInfo u in users)
            {
                cbRecLocalUsers.Items.Add(u);
                AppendLog("  " + u.ToString());
                if (u.Description.Length > 0)
                    AppendLog("    Desc: " + u.Description);
            }
            if (cbRecLocalUsers.Items.Count > 0)
                cbRecLocalUsers.SelectedIndex = 0;
            Info("Found " + users.Count + " local user(s). Details written to the log.");
        }

        private void StartResetLocalPassword()
        {
            UserAccountInfo selected = cbRecLocalUsers.SelectedItem as UserAccountInfo;
            if (selected == null) { Info("Click 'Audit & Log Users' and select a user account first."); return; }
            string newPw = txtRecNewPass.Text;
            if (string.IsNullOrEmpty(newPw)) { Info("Enter a new password first."); return; }

            if (MessageBox.Show(this, "Reset local password for user '" + selected.Username + "'?",
                "DriveCloner - Password Reset", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            string username = selected.Username;
            txtRecNewPass.Text = "";
            StartOp(delegate(Job j)
            {
                j.Begin("Resetting local password", 0);
                OfflineSamInspector.ResetLocalUserPassword(j, username, newPw);
                j.Summary = "Password successfully updated for local user '" + username + "'.";
            });
        }

        private TabPage BuildCloneTab()
        {
            TabPage page = new TabPage("Copy drive to drive");
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;

            Label l1 = new Label();
            l1.Text = "Copy FROM (source drive):";
            l1.SetBounds(12, 12, 700, 18);

            cbSrc.DropDownStyle = ComboBoxStyle.DropDownList;
            cbSrc.SetBounds(12, 32, 722, 24);
            cbSrc.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cbSrc.SelectedIndexChanged += delegate { UpdateInfo(); };

            Label l2 = new Label();
            l2.Text = "Copy TO (destination drive) - everything on this drive will be erased:";
            l2.SetBounds(12, 66, 700, 18);

            cbDst.DropDownStyle = ComboBoxStyle.DropDownList;
            cbDst.SetBounds(12, 86, 722, 24);
            cbDst.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cbDst.SelectedIndexChanged += delegate { UpdateInfo(); };

            lblInfo.SetBounds(12, 118, 722, 36);
            lblInfo.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            chkVerify.Text = "Check the copy afterwards (reads the new drive back - recommended)";
            chkVerify.Checked = true;
            chkVerify.SetBounds(12, 158, 722, 22);

            chkSkipBad.Text = "Keep going if the source has unreadable sectors (they become zeros in the copy)";
            chkSkipBad.SetBounds(12, 182, 722, 22);

            btnRefresh.Text = "Refresh drive list";
            btnRefresh.SetBounds(12, 216, 150, 30);
            btnRefresh.Click += delegate { RefreshDisks(false); };

            btnTest.Text = "Test (changes nothing)";
            btnTest.SetBounds(172, 216, 170, 30);
            btnTest.Click += delegate { StartTest(); };

            btnClone.Text = "Start cloning";
            btnClone.SetBounds(584, 216, 150, 30);
            btnClone.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnClone.Click += delegate { StartClone(); };

            page.Controls.AddRange(new Control[] { l1, cbSrc, l2, cbDst, lblInfo, chkVerify, chkSkipBad, btnRefresh, btnTest, btnClone });
            return page;
        }

        private TabPage BuildBackupTab()
        {
            TabPage page = new TabPage("Back up a drive");
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;

            Label l1 = new Label();
            l1.Text = "Drive to back up:";
            l1.SetBounds(12, 8, 700, 18);

            cbBkDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            cbBkDrive.SetBounds(12, 26, 722, 24);
            cbBkDrive.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cbBkDrive.SelectedIndexChanged += delegate { FillBackupParts(); SuggestBackupPath(); };

            rbBkImg.Text = "Exact copy of the drive (.vhd)";
            rbBkImg.Checked = true;
            rbBkImg.SetBounds(12, 58, 230, 22);
            rbBkImg.CheckedChanged += delegate { UpdateBackupMode(); };

            rbBkWim.Text = "Windows only (.wim)";
            rbBkWim.SetBounds(250, 58, 190, 22);
            rbBkWim.CheckedChanged += delegate { UpdateBackupMode(); };

            rbBkFiles.Text = "Just the files, skip damaged ones";
            rbBkFiles.SetBounds(448, 58, 286, 22);

            lblBkKind.SetBounds(12, 82, 722, 32);
            lblBkKind.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            lblBkKind.ForeColor = SystemColors.GrayText;

            chkBkVerify.Text = "Check the file afterwards (recommended)";
            chkBkVerify.Checked = true;
            chkBkVerify.SetBounds(12, 118, 722, 22);

            chkBkSkipBad.Text = "Keep going if the drive has unreadable sectors (they become zeros in the file)";
            chkBkSkipBad.SetBounds(12, 142, 722, 22);

            lblBkPart.Text = "Partition:";
            lblBkPart.SetBounds(12, 121, 70, 18);

            cbBkPart.DropDownStyle = ComboBoxStyle.DropDownList;
            cbBkPart.SetBounds(84, 118, 650, 24);
            cbBkPart.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            chkBkSmall.Text = "Make the file as small as possible (slower)";
            chkBkSmall.SetBounds(12, 146, 722, 22);

            Label l2 = new Label();
            l2.Text = "Save to:";
            l2.SetBounds(12, 182, 60, 18);

            txtBkFile.SetBounds(74, 179, 558, 23);
            txtBkFile.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            btnBkBrowse.Text = "Browse...";
            btnBkBrowse.SetBounds(640, 177, 94, 27);
            btnBkBrowse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnBkBrowse.Click += delegate { BrowseBackup(); };

            Label hint = new Label();
            hint.Text = "The place and file name are filled in for you (the IMAGES partition of your boot USB, or the drive with the " +
                        "most free space). Use Browse... to change them.";
            hint.SetBounds(12, 212, 560, 36);
            hint.ForeColor = SystemColors.GrayText;

            btnBkStart.Text = "Start backup";
            btnBkStart.SetBounds(584, 216, 150, 30);
            btnBkStart.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnBkStart.Click += delegate { StartBackup(); };

            page.Controls.AddRange(new Control[] { l1, cbBkDrive, rbBkImg, rbBkWim, rbBkFiles, lblBkKind, chkBkVerify, chkBkSkipBad,
                                                   lblBkPart, cbBkPart, chkBkSmall, l2, txtBkFile, btnBkBrowse, hint, btnBkStart });
            UpdateBackupMode();
            return page;
        }

        private TabPage BuildRestoreTab()
        {
            TabPage page = new TabPage("Restore a backup");
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;

            Label l1 = new Label();
            l1.Text = "Backup file (.vhd, .img or .wim):";
            l1.SetBounds(12, 8, 700, 18);

            txtRsFile.SetBounds(12, 26, 620, 23);
            txtRsFile.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            txtRsFile.Leave += delegate { UpdateRestoreMode(false); };

            btnRsBrowse.Text = "Browse...";
            btnRsBrowse.SetBounds(640, 24, 94, 27);
            btnRsBrowse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRsBrowse.Click += delegate { BrowseRestore(); };

            lblRsKind.SetBounds(12, 56, 722, 32);
            lblRsKind.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            lblRsKind.ForeColor = SystemColors.GrayText;

            lblRsEdition.Text = "Edition:";
            lblRsEdition.SetBounds(12, 95, 70, 18);

            cbRsEdition.DropDownStyle = ComboBoxStyle.DropDownList;
            cbRsEdition.SetBounds(84, 92, 650, 24);
            cbRsEdition.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label l2 = new Label();
            l2.Text = "Drive to restore onto - everything on this drive will be erased:";
            l2.SetBounds(12, 126, 722, 18);

            cbRsDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            cbRsDrive.SetBounds(12, 144, 722, 24);
            cbRsDrive.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            chkRsOption.SetBounds(12, 176, 722, 22);

            Label hint = new Label();
            hint.Text = "Browse... starts in the IMAGES partition of your boot USB, or a Backups folder.";
            hint.SetBounds(12, 208, 270, 44);
            hint.ForeColor = SystemColors.GrayText;

            btnRsOpen.Text = "Open to copy files";
            btnRsOpen.SetBounds(290, 216, 150, 30);
            btnRsOpen.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRsOpen.Click += delegate { if (openedChild != null || openedMount != null) CloseOpenedBackup(); else StartOpenBackup(); };

            btnRsCheck.Text = "Check this backup";
            btnRsCheck.SetBounds(446, 216, 132, 30);
            btnRsCheck.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRsCheck.Click += delegate { StartCheckBackup(); };

            btnRsStart.Text = "Restore";
            btnRsStart.SetBounds(584, 216, 150, 30);
            btnRsStart.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRsStart.Click += delegate { StartRestore(); };

            page.Controls.AddRange(new Control[] { l1, txtRsFile, btnRsBrowse, lblRsKind, lblRsEdition, cbRsEdition, l2, cbRsDrive,
                                                   chkRsOption, hint, btnRsOpen, btnRsCheck, btnRsStart });
            UpdateRestoreMode(false);
            return page;
        }

        private TabPage BuildVentoyTab()
        {
            TabPage page = new TabPage("Boot USB (multi-boot)");
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;

            Label intro = new Label();
            intro.Text = "Makes a drive that shows a menu when a PC starts from it (Ventoy): put ISO files on it and pick one. With Rescuezilla " +
                         "on it you can also back up, restore and clone drives from that menu on any PC, like an Acronis boot disk.";
            intro.SetBounds(12, 8, 722, 34);
            intro.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label l1 = new Label();
            l1.Text = "Drive to set up:";
            l1.SetBounds(12, 46, 700, 18);

            cbVt.DropDownStyle = ComboBoxStyle.DropDownList;
            cbVt.SetBounds(12, 64, 722, 24);
            cbVt.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cbVt.SelectedIndexChanged += delegate { UpdateIsoSpace(); };

            chkSecureBoot.Text = "Secure Boot support (recommended)";
            chkSecureBoot.Checked = true;
            chkSecureBoot.SetBounds(12, 94, 330, 22);

            chkGpt.Text = "Use a GPT partition table (leave off for older PCs)";
            chkGpt.SetBounds(352, 94, 382, 22);

            chkImagesPart.Text = "Add an IMAGES partition for backups.  Space to keep for boot ISO files (GB):";
            chkImagesPart.Checked = true;
            chkImagesPart.SetBounds(12, 120, 520, 22);
            chkImagesPart.CheckedChanged += delegate { nudIsoGb.Enabled = chkImagesPart.Checked; };

            nudIsoGb.Minimum = 4;
            nudIsoGb.Maximum = 4000;
            nudIsoGb.Value = 16;
            nudIsoGb.SetBounds(540, 119, 70, 23);

            btnVtInstall.Text = "1. Set up the drive (erases it)";
            btnVtInstall.SetBounds(12, 154, 230, 30);
            btnVtInstall.Click += delegate { StartVentoyInstall(); };

            btnVtAdd.Text = "2. Add ISO / WIM files...";
            btnVtAdd.SetBounds(250, 154, 180, 30);
            btnVtAdd.Click += delegate { StartAddImages(); };

            btnVtRescue.Text = "3. Add backup / restore tool (Rescuezilla)";
            btnVtRescue.SetBounds(438, 154, 296, 30);
            btnVtRescue.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            btnVtRescue.Click += delegate { StartAddRescue(); };

            lnkZip.Text = "No internet on this PC? Use a Ventoy zip I already downloaded...";
            lnkZip.SetBounds(12, 216, 500, 20);
            lnkZip.LinkClicked += delegate { UseLocalVentoyZip(); };

            btnVtRefresh.Text = "Refresh drive list";
            btnVtRefresh.SetBounds(584, 208, 150, 30);
            btnVtRefresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnVtRefresh.Click += delegate { RefreshDisks(false); };

            page.Controls.AddRange(new Control[] { intro, l1, cbVt, chkSecureBoot, chkGpt, chkImagesPart, nudIsoGb,
                                                   btnVtInstall, btnVtAdd, btnVtRescue, lnkZip, btnVtRefresh });
            return page;
        }

        private TabPage BuildVmTab()
        {
            TabPage page = new TabPage("Image from a VM");
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;

            rbVmHyperV.Text = "Hyper-V virtual machine";
            rbVmHyperV.Checked = true;
            rbVmHyperV.SetBounds(12, 6, 220, 22);
            rbVmHyperV.CheckedChanged += delegate { UpdateVmMode(); };

            rbVmFile.Text = "A virtual disk file (.vhdx / .vhd) from any VM program";
            rbVmFile.SetBounds(240, 6, 494, 22);

            cbVm.DropDownStyle = ComboBoxStyle.DropDownList;
            cbVm.SetBounds(12, 32, 600, 24);
            cbVm.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cbVm.SelectedIndexChanged += delegate { SuggestVmOut(); };

            btnVmRefresh.Text = "Refresh";
            btnVmRefresh.SetBounds(620, 30, 114, 27);
            btnVmRefresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnVmRefresh.Click += delegate { LoadVms(true); };

            txtVmFile.SetBounds(12, 32, 600, 23);
            txtVmFile.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            txtVmFile.Leave += delegate { SuggestVmOut(); };

            btnVmFileBrowse.Text = "Browse...";
            btnVmFileBrowse.SetBounds(620, 30, 114, 27);
            btnVmFileBrowse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnVmFileBrowse.Click += delegate { BrowseVmFile(); };

            chkVmSysprep.Text = "Run Sysprep in the VM first (generalize: needed to put this Windows on other PCs)";
            chkVmSysprep.Checked = true;
            chkVmSysprep.SetBounds(12, 62, 722, 22);
            chkVmSysprep.CheckedChanged += delegate { UpdateVmMode(); };

            lblVmUser.Text = "VM admin user:";
            lblVmUser.SetBounds(30, 91, 96, 18);
            txtVmUser.SetBounds(128, 88, 170, 23);
            txtVmUser.Text = "Administrator";

            lblVmPass.Text = "Password:";
            lblVmPass.SetBounds(312, 91, 64, 18);
            txtVmPass.SetBounds(378, 88, 170, 23);
            txtVmPass.UseSystemPasswordChar = true;

            chkVmCheckpoint.Text = "Take a checkpoint first, so the VM can be put back as it was (Sysprep cannot be undone)";
            chkVmCheckpoint.Checked = true;
            chkVmCheckpoint.SetBounds(30, 114, 704, 22);

            lblVmInfo.SetBounds(12, 140, 722, 36);
            lblVmInfo.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            lblVmInfo.ForeColor = SystemColors.GrayText;

            Label l2 = new Label();
            l2.Text = "Save to:";
            l2.SetBounds(12, 185, 60, 18);
            txtVmOut.SetBounds(74, 182, 558, 23);
            txtVmOut.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            btnVmOutBrowse.Text = "Browse...";
            btnVmOutBrowse.SetBounds(640, 180, 94, 27);
            btnVmOutBrowse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnVmOutBrowse.Click += delegate { BrowseVmOut(); };

            chkVmSmall.Text = "Make the file as small as possible (slower)";
            chkVmSmall.SetBounds(12, 220, 270, 22);

            Button btnExtractUsers = new Button();
            btnExtractUsers.Text = "Extract Users & Admins";
            btnExtractUsers.SetBounds(420, 216, 156, 30);
            btnExtractUsers.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnExtractUsers.Click += delegate
            {
                List<UserAccountInfo> users = UserAccountExtractor.GetLocalUsers();
                StringBuilder sb = new StringBuilder("Local Users found on this system:\r\n\r\n");
                AppendLog("=== Local User & Administrator Audit ===");
                foreach (UserAccountInfo u in users)
                {
                    string line = u.ToString();
                    sb.Append(line).Append("\r\n");
                    AppendLog("  " + line);
                    if (u.Description.Length > 0)
                    {
                        sb.Append("  Desc: ").Append(u.Description).Append("\r\n");
                        AppendLog("    Desc: " + u.Description);
                    }
                }
                Info(sb.ToString());
            };

            btnVmStart.SetBounds(584, 216, 150, 30);
            btnVmStart.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnVmStart.Click += delegate { StartVmCapture(); };

            page.Controls.AddRange(new Control[] { rbVmHyperV, rbVmFile, cbVm, btnVmRefresh, txtVmFile, btnVmFileBrowse, chkVmSysprep,
                                                   lblVmUser, txtVmUser, lblVmPass, txtVmPass, chkVmCheckpoint, lblVmInfo, l2, txtVmOut,
                                                   btnVmOutBrowse, chkVmSmall, btnExtractUsers, btnVmStart });
            UpdateVmMode();
            return page;
        }

        private void UpdateVmMode()
        {
            bool hv = rbVmHyperV.Checked;
            bool sysprep = hv && chkVmSysprep.Checked;
            cbVm.Visible = hv;
            btnVmRefresh.Visible = hv;
            txtVmFile.Visible = !hv;
            btnVmFileBrowse.Visible = !hv;
            chkVmSysprep.Enabled = hv;
            lblVmUser.Enabled = txtVmUser.Enabled = lblVmPass.Enabled = txtVmPass.Enabled = chkVmCheckpoint.Enabled = sysprep;
            btnVmStart.Text = sysprep ? "Sysprep and save" : "Save as WIM";
            lblVmInfo.Text = !hv
                ? "Run Sysprep inside that VM yourself (sysprep /generalize /oobe /shutdown) and let it shut down. Then pick its disk " +
                  "file here: its Windows is saved into a .wim, and the file itself is never changed."
                : sysprep
                    ? "The VM is started if needed, Sysprep runs inside it and shuts it down, then its Windows is saved into a .wim. " +
                      "Put that onto a real drive with the \"Restore a backup\" tab."
                    : "The VM must be shut down. Its Windows is saved into a .wim as it is - without Sysprep, use it only to restore " +
                      "this same Windows, not to set up other PCs.";
            if (hv && !vmsLoaded && tabs.SelectedTab != null && tabs.SelectedTab.Text == "Image from a VM") LoadVms(false);
            SuggestVmOut();
        }

        private void LoadVms(bool complain)
        {
            string keep = cbVm.SelectedItem == null ? null : ((VmInfo)cbVm.SelectedItem).Name;
            cbVm.Items.Clear();
            try
            {
                Cursor = Cursors.WaitCursor;
                foreach (VmInfo v in HyperV.List())
                {
                    int at = cbVm.Items.Add(v);
                    if (v.Name == keep) cbVm.SelectedIndex = at;
                }
                vmsLoaded = true;
                if (cbVm.SelectedIndex < 0 && cbVm.Items.Count > 0) cbVm.SelectedIndex = 0;
                if (cbVm.Items.Count == 0 && complain) Info("Hyper-V has no virtual machines on this PC.");
            }
            catch (Exception ex)
            {
                vmsLoaded = true;
                AppendLog("Could not list the Hyper-V VMs: " + ex.Message.Split('\r')[0]);
                if (complain) Info("Could not list the Hyper-V virtual machines. Is Hyper-V turned on?\r\n\r\n" + ex.Message +
                                   "\r\n\r\nFor another VM program, choose \"A virtual disk file\".");
            }
            finally
            {
                Cursor = Cursors.Default;
            }
        }

        private void BrowseVmFile()
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "Choose the VM's virtual disk";
                dlg.Filter = "Virtual disks (*.vhdx;*.vhd;*.avhdx)|*.vhdx;*.vhd;*.avhdx|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                txtVmFile.Text = dlg.FileName;
            }
            SuggestVmOut();
        }

        private string VmSourceName()
        {
            if (rbVmHyperV.Checked)
            {
                VmInfo v = cbVm.SelectedItem as VmInfo;
                return v == null ? null : v.Name;
            }
            string f = txtVmFile.Text.Trim().Trim('"');
            try { return f.Length == 0 ? null : Path.GetFileNameWithoutExtension(f); }
            catch (Exception) { return null; }
        }

        private void SuggestVmOut()
        {
            string current = txtVmOut.Text.Trim();
            if (current.Length > 0 && current != vmOutSuggested) return;
            string name = VmSourceName();
            string folder = name == null ? null : SuggestedFolder(new DiskInfo());
            string path = folder == null ? "" : Path.Combine(folder, SafeName(name) + "-" +
                          DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".wim");
            for (int i = 2; path.Length > 0 && File.Exists(path) && i < 100; i++)
                path = Path.Combine(folder, SafeName(name) + "-" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) +
                                    "-" + i.ToString(CultureInfo.InvariantCulture) + ".wim");
            vmOutSuggested = path;
            txtVmOut.Text = path;
        }

        private void BrowseVmOut()
        {
            using (SaveFileDialog dlg = new SaveFileDialog())
            {
                dlg.Title = "Save the Windows image as";
                dlg.Filter = "Windows image (*.wim)|*.wim";
                dlg.DefaultExt = "wim";
                dlg.OverwritePrompt = false;
                try
                {
                    string current = txtVmOut.Text.Trim();
                    if (current.Length > 0)
                    {
                        string folder = Path.GetDirectoryName(current);
                        if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder)) dlg.InitialDirectory = folder;
                        dlg.FileName = Path.GetFileName(current);
                    }
                }
                catch (Exception) { }
                if (dlg.ShowDialog(this) == DialogResult.OK) txtVmOut.Text = dlg.FileName;
            }
        }

        private void StartVmCapture()
        {
            bool hv = rbVmHyperV.Checked;
            bool sysprep = hv && chkVmSysprep.Checked;
            VmInfo vm = cbVm.SelectedItem as VmInfo;
            string file = txtVmFile.Text.Trim().Trim('"');
            if (hv && vm == null) { Info("Pick the virtual machine first (press Refresh if the list is empty)."); return; }
            if (hv && vm.DiskPath.Length == 0) { Info("That VM has no virtual disk."); return; }
            if (!hv)
            {
                if (file.Length == 0 || !File.Exists(file)) { Info("Choose the VM's disk file first (Browse...)."); return; }
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext != ".vhdx" && ext != ".vhd" && ext != ".avhdx")
                {
                    Info("Windows can only open .vhdx and .vhd disks. VirtualBox and VMware can convert their disks to .vhd " +
                         "(for example: VBoxManage clonemedium disk.vdi disk.vhd --format VHD).");
                    return;
                }
            }

            string path = txtVmOut.Text.Trim().Trim('"');
            if (path.Length == 0) { Info("Choose where to save the .wim (Browse...)."); return; }
            try { path = Path.GetFullPath(path); }
            catch (Exception) { Info("That file name is not valid."); return; }
            if (Path.GetExtension(path).Length == 0) path += ".wim";
            if (txtVmOut.Text.Trim() == vmOutSuggested) vmOutSuggested = path;
            txtVmOut.Text = path;
            if (!EnsureFolder(path)) return;
            if (File.Exists(path) && MessageBox.Show(this, Path.GetFileName(path) + " already exists and will be replaced.", "DriveCloner",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

            string user = txtVmUser.Text.Trim(), password = txtVmPass.Text;
            bool checkpoint = chkVmCheckpoint.Checked;
            if (sysprep)
            {
                if (user.Length == 0 || password.Length == 0)
                {
                    Info("Type the user name and password of an administrator account inside the VM. DriveCloner uses them to start " +
                         "Sysprep there (they are not saved anywhere).");
                    return;
                }
                string msg = "Sysprep will generalize the Windows in VM \"" + vm.Name + "\": it removes what makes that Windows unique " +
                    "(computer name, security IDs, activation) and shuts the VM down. The next time the VM starts, it goes through " +
                    "first-time setup like a new PC.\r\n\r\n" +
                    (checkpoint ? "A checkpoint is taken first, so you can put the VM back as it was (Hyper-V Manager - Checkpoints - Apply)."
                                : "No checkpoint is taken - this cannot be undone.") +
                    "\r\n\r\nContinue?";
                if (MessageBox.Show(this, msg, "DriveCloner - Sysprep", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }
            else if (hv)
            {
                string state;
                try { state = HyperV.State(vm.Name); }
                catch (Exception ex) { Info(ex.Message); return; }
                if (!string.Equals(state, "Off", StringComparison.OrdinalIgnoreCase))
                {
                    Info("VM \"" + vm.Name + "\" is " + state + ". Shut it down first (in Windows inside the VM, or Hyper-V Manager - Shut Down), " +
                         "or tick \"Run Sysprep in the VM first\", which shuts it down by itself.");
                    return;
                }
            }

            string vmName = hv ? vm.Name : null;
            string disk = hv ? null : Path.GetFullPath(file);
            bool smallest = chkVmSmall.Checked;
            txtVmPass.Text = "";
            StartOp(delegate(Job j) { CaptureVmWork(j, vmName, disk, sysprep, user, password, checkpoint, path, smallest); });
        }

        private static void CaptureVmWork(Job job, string vm, string disk, bool sysprep, string user, string password, bool checkpoint,
                                          string wimPath, bool smallest)
        {
            job.ShowBytes = false;
            string checkpointName = null;
            if (vm != null && sysprep)
            {
                if (checkpoint)
                {
                    job.Begin("Taking a checkpoint of the VM", 0);
                    checkpointName = "Before Sysprep (DriveCloner) " + DateTime.Now.ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture);
                    HyperV.Checkpoint(vm, checkpointName);
                    job.Log("Checkpoint \"" + checkpointName + "\" taken - apply it in Hyper-V Manager to put the VM back as it was.");
                }
                job.ThrowIfCancelled();
                job.Begin("Starting the VM and signing in", 0);
                job.Log("Signing in to VM \"" + vm + "\" as " + user + "...");
                HyperV.StartAndSignIn(vm, user, password);
                job.ThrowIfCancelled();

                job.Begin("Sysprep is running in the VM", 0);
                HyperV.StartSysprep(vm, user, password);
                job.Log("Sysprep started in the VM. It shuts the VM down when it has finished - usually within 2 to 15 minutes.");

                Stopwatch watch = Stopwatch.StartNew();
                int notRunning = 0;
                while (true)
                {
                    for (int i = 0; i < 15; i++) { job.ThrowIfCancelled(); Thread.Sleep(1000); }
                    string state = "";
                    try { state = HyperV.State(vm); } catch (Exception) { }
                    if (string.Equals(state, "Off", StringComparison.OrdinalIgnoreCase)) break;
                    if (watch.Elapsed.TotalMinutes > 60)
                        throw new IOException("Sysprep has not shut the VM down after an hour. Look inside the VM to see what it is doing." +
                            (checkpointName != null ? "\r\n\r\nTo put the VM back: apply checkpoint \"" + checkpointName + "\"." : ""));
                    if (watch.Elapsed.TotalSeconds < 60) continue;
                    bool? running = HyperV.SysprepRunning(vm, user, password);
                    if (running == false) notRunning++; else notRunning = 0;
                    if (notRunning >= 2)
                    {
                        string errors = HyperV.SysprepErrors(vm, user, password);
                        throw new IOException("Sysprep stopped without shutting the VM down, so it failed. Its error log in the VM " +
                            "(C:\\Windows\\System32\\Sysprep\\Panther\\setuperr.log) ends with:\r\n\r\n" +
                            (errors.Length > 0 ? Ps.LastLines(errors, 8) : "(could not be read)") +
                            "\r\n\r\nA common cause is a Store app installed for one user only: remove it in the VM " +
                            "(Get-AppxPackage <name> | Remove-AppxPackage) and try again." +
                            (checkpointName != null ? "\r\n\r\nTo put the VM back: apply checkpoint \"" + checkpointName + "\"." : ""));
                    }
                }
                job.Log("Sysprep finished and the VM is off.");
            }
            if (vm != null)
            {
                disk = HyperV.BootDiskPath(vm);
                if (disk.Length == 0) throw new IOException("VM \"" + vm + "\" has no virtual disk.");
            }

            string name = (vm ?? Path.GetFileNameWithoutExtension(disk)) + (sysprep ? ", generalized" : "") + ", " +
                          DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            CaptureVirtualDisk(job, disk, wimPath, name, smallest);

            string folder = Path.GetDirectoryName(wimPath);
            bool kit = RestoreKit.Write(folder);
            StringBuilder sum = new StringBuilder("The Windows from " + (vm != null ? "VM \"" + vm + "\"" : Path.GetFileName(disk)) +
                " was saved to\r\n" + wimPath + "  (" + Util.Size(new FileInfo(wimPath).Length) + ")");
            sum.Append("\r\n\r\nTo put it onto a drive: the \"Restore a backup\" tab.");
            if (kit) sum.Append(" To do it from the boot menu, see \"" + RestoreKit.ReadmeName + "\" in the same folder.");
            if (sysprep)
                sum.Append("\r\n\r\nThe VM is generalized now: its next start runs first-time setup." +
                           (checkpointName != null ? " To put it back as it was, apply checkpoint \"" + checkpointName + "\"." : ""));
            job.Summary = sum.ToString();
        }

        private static void CaptureVirtualDisk(Job job, string disk, string wimPath, string name, bool smallest)
        {
            job.Begin("Opening the virtual disk", 0);
            HashSet<string> before = new HashSet<string>();
            foreach (DiskInfo d in Inventory.List()) before.Add(d.Identity);
            job.Log("Opening " + disk + " (read-only)...");
            DiskPart.AttachReadOnly(disk);
            bool complete = false;
            try
            {
                DiskInfo vd = null;
                for (int i = 0; i < 15 && vd == null; i++)
                {
                    Thread.Sleep(1000);
                    foreach (DiskInfo d in Inventory.List())
                    {
                        if (string.Equals(d.Location, disk, StringComparison.OrdinalIgnoreCase)) { vd = d; break; }
                        if (vd == null && !before.Contains(d.Identity) && d.Bus.StartsWith("Virtual", StringComparison.Ordinal)) vd = d;
                    }
                }
                if (vd == null) throw new IOException("Windows opened the virtual disk, but it did not show up as a drive.");
                if (vd.IsOffline)
                    throw new IOException("Windows keeps the virtual disk offline, because it has the same disk ID as a drive of this PC. " +
                                          "Disconnect that drive (or capture the VM from inside it) and try again.");

                string root = null;
                for (int i = 0; i < 10 && root == null; i++)
                {
                    DiskInfo now = Inventory.Find(vd.Number);
                    if (now != null)
                        foreach (PartInfo p in now.Parts)
                            if (p.Letter != '\0' && HasWindowsFolder(p.Letter)) { root = p.Letter + ":\\"; break; }
                    if (root == null) Thread.Sleep(1000);
                }
                if (root == null)
                {
                    DiskInfo now = Inventory.Find(vd.Number);
                    PartInfo biggest = null;
                    if (now != null)
                        foreach (PartInfo p in now.Parts)
                            if (p.Letter == '\0' && (biggest == null || p.Size > biggest.Size)) biggest = p;
                    if (biggest != null)
                    {
                        try
                        {
                            Ps.Must("Add-PartitionAccessPath -DiskNumber " + vd.Number + " -PartitionNumber " + biggest.Number + " -AssignDriveLetter",
                                    null, 60000, "Could not give the VM's Windows partition a drive letter.");
                        }
                        catch (Exception ex) { job.Log(ex.Message.Split('\r')[0]); }
                        Thread.Sleep(2000);
                        now = Inventory.Find(vd.Number);
                        if (now != null)
                            foreach (PartInfo p in now.Parts)
                                if (p.Letter != '\0' && HasWindowsFolder(p.Letter)) { root = p.Letter + ":\\"; break; }
                    }
                }
                if (root == null) throw new IOException("No Windows installation was found on " + Path.GetFileName(disk) + ".");

                job.Log("Windows found on the virtual disk (opened as " + root.Substring(0, 2) + "). Saving it into " + wimPath + "...");
                if (File.Exists(wimPath)) File.Delete(wimPath);
                Wim.Capture(job, root, wimPath, name, smallest);
                complete = true;
            }
            finally
            {
                try { DiskPart.Detach(disk); }
                catch (Exception ex) { job.Log("Could not close the virtual disk: " + ex.Message.Split('\r')[0]); }
                if (!complete)
                {
                    try { File.Delete(wimPath); } catch (Exception) { }
                }
            }
        }

        private void UpdateIsoSpace()
        {
            DiskInfo d = cbVt.SelectedItem as DiskInfo;
            if (d == null || d.Identity == isoSpaceFor) return;
            isoSpaceFor = d.Identity;
            long gb = d.Size / 1073741824L;
            if (gb < 24)
            {
                chkImagesPart.Checked = false;
                return;
            }
            long suggested = gb >= 200 ? 32 : (gb >= 100 ? 24 : (gb >= 48 ? 16 : 8));
            decimal max = Math.Max(4, gb - 8);
            nudIsoGb.Maximum = max;
            nudIsoGb.Value = Math.Min(max, Math.Max(4, suggested));
            chkImagesPart.Checked = true;
        }

        // ---------------------------------------------------------------- drive list

        private void RefreshDisks(bool quiet)
        {
            string src = Identity(cbSrc), dst = Identity(cbDst), vt = Identity(cbVt), bk = Identity(cbBkDrive), rs = Identity(cbRsDrive);
            List<DiskInfo> disks;
            try
            {
                Cursor = Cursors.WaitCursor;
                disks = Inventory.List();
            }
            catch (Exception ex)
            {
                Cursor = Cursors.Default;
                if (!quiet) AppendLog("Could not list the drives: " + ex.Message);
                return;
            }
            Cursor = Cursors.Default;

            StringBuilder signature = new StringBuilder();
            foreach (DiskInfo d in disks) signature.Append(d).Append('\n');
            bool changed = signature.ToString() != lastDriveSignature;
            if (quiet && !changed) return;
            lastDriveSignature = signature.ToString();

            DiskInfo arrived = null;
            if (knownDisks != null)
                foreach (DiskInfo d in disks)
                    if (!knownDisks.Contains(d.Identity)) arrived = d;
            knownDisks = new HashSet<string>();
            foreach (DiskInfo d in disks) knownDisks.Add(d.Identity);
            bool pickArrived = arrived != null && arrived.Parts.Count > 0;
            if (pickArrived)
            {
                src = arrived.Identity;
                bk = arrived.Identity;
            }

            cbSrc.Items.Clear();
            cbDst.Items.Clear();
            cbVt.Items.Clear();
            foreach (DiskInfo d in disks)
            {
                cbSrc.Items.Add(d);
                if (!d.HostsWindows)
                {
                    cbDst.Items.Add(d);
                    cbVt.Items.Add(d);
                }
            }
            Reselect(cbSrc, src);
            Reselect(cbDst, dst);
            Reselect(cbVt, vt);
            allDisks = disks;
            FillBackupDrives(bk);
            FillRestoreDrives(rs);
            RefreshRecoveryDrives();
            UpdateInfo();
            AppendLog((quiet ? "Drives changed - list updated: " : "Found ") + disks.Count + " drive(s).");
            if (pickArrived)
                AppendLog("New drive: " + arrived + " - picked as the drive to back up and to copy from.");
            else if (arrived != null)
                AppendLog("New drive: " + arrived + " - it is blank, so it was not picked as a drive to back up or copy from.");
            if (cbDst.Items.Count == 0)
                AppendLog("No drive can be used as a destination yet - plug in the drive you want to copy to.");
        }

        private static string Identity(ComboBox cb)
        {
            DiskInfo d = cb.SelectedItem as DiskInfo;
            return d == null ? null : d.Identity;
        }

        private static void Reselect(ComboBox cb, string identity)
        {
            if (identity == null) return;
            for (int i = 0; i < cb.Items.Count; i++)
            {
                if (((DiskInfo)cb.Items[i]).Identity == identity)
                {
                    cb.SelectedIndex = i;
                    return;
                }
            }
        }

        private void UpdateInfo()
        {
            DiskInfo s = cbSrc.SelectedItem as DiskInfo;
            DiskInfo d = cbDst.SelectedItem as DiskInfo;
            lblInfo.ForeColor = SystemColors.ControlText;
            if (s == null || d == null)
            {
                lblInfo.Text = "Pick the drive to copy from and the drive to copy to.";
                return;
            }
            if (s.Number == d.Number)
            {
                lblInfo.ForeColor = Color.Firebrick;
                lblInfo.Text = "Source and destination are the same drive - pick two different drives.";
                return;
            }
            if (d.Size < s.Size)
            {
                lblInfo.ForeColor = Color.Firebrick;
                lblInfo.Text = "The destination (" + Util.Size(d.Size) + ") is smaller than the source (" + Util.Size(s.Size) +
                               "). A whole-drive copy needs a destination at least as big as the source.";
                return;
            }
            string text = "All " + Util.Size(s.Size) + " of disk " + s.Number + " will be copied over disk " + d.Number + ".";
            if (d.Size > s.Size)
                text += " The extra " + Util.Size(d.Size - s.Size) + " on the destination is added to the last partition when that is possible.";
            if (s.HostsWindows)
                text += " The source is the Windows drive this PC is running from, so it is copied from a snapshot (shadow copy).";
            lblInfo.Text = text;
        }

        // ---------------------------------------------------------------- clone

        private bool PickedPair(out DiskInfo src, out DiskInfo dst)
        {
            src = cbSrc.SelectedItem as DiskInfo;
            dst = cbDst.SelectedItem as DiskInfo;
            if (src == null || dst == null) { Info("Pick both a source and a destination drive first."); return false; }
            if (src.Number == dst.Number) { Info("Source and destination must be two different drives."); return false; }
            if (dst.HostsWindows) { Info("That is the drive Windows is running from - it cannot be the destination."); return false; }
            if (dst.Size < src.Size)
            {
                Info("The destination (" + Util.Size(dst.Size) + ") is smaller than the source (" + Util.Size(src.Size) +
                     "). Use a destination that is at least as big.");
                return false;
            }
            if (src.SectorSize > 0 && dst.SectorSize > 0 && src.SectorSize != dst.SectorSize)
            {
                Info("These two drives use different sector sizes (" + src.SectorSize + " and " + dst.SectorSize +
                     " bytes). A sector-by-sector copy between them would not be readable or bootable, so it is not allowed.");
                return false;
            }
            return true;
        }

        private void StartTest()
        {
            DiskInfo src, dst;
            if (!PickedPair(out src, out dst)) return;
            bool verify = chkVerify.Checked;
            StartOp(delegate(Job j) { TestWork(j, src, dst, verify); });
        }

        private void StartClone()
        {
            DiskInfo src, dst;
            if (!PickedPair(out src, out dst)) return;

            string details =
                "FROM:  " + src + "\r\n\r\n" +
                "TO:      " + dst + "\r\n\r\n" +
                "Everything on the TO drive - all partitions and files - will be permanently replaced by a copy of the FROM drive." +
                (src.HostsWindows
                    ? "\r\n\r\nThe FROM drive is in use by Windows right now, so it is copied from a snapshot (shadow copy) taken when the " +
                      "copy starts. The copy shows the drive at that one moment - like a PC that lost power just then: it boots fine, " +
                      "and programs that were in the middle of saving recover the way they do after a power cut."
                    : "");
            using (EraseConfirm dlg = new EraseConfirm("Disk " + dst.Number + " will be completely erased.", details))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
            }

            bool verify = chkVerify.Checked;
            bool skipBad = chkSkipBad.Checked;
            StartOp(delegate(Job j) { CloneWork(j, src, dst, verify, skipBad); });
        }

        private static void CheckUnchanged(DiskInfo picked, string role)
        {
            DiskInfo now = Inventory.Find(picked.Number);
            if (now == null || now.Identity != picked.Identity)
                throw new InvalidOperationException("The " + role + " drive changed or was unplugged after you picked it. " +
                    "Nothing was erased. Pick the drives again.");
            if (role != "source" && now.HostsWindows)
                throw new InvalidOperationException("The " + role + " is the drive Windows is running from. Nothing was erased.");
        }

        private const string BadSourceAdvice = "\r\n\r\nThe source drive has a damaged area. Tick \"Keep going if the source has " +
            "unreadable sectors\" and start again to copy everything that can still be read.";

        private static long PreflightSource(DiskInfo src, bool skipBad)
        {
            using (DeviceIO input = new DeviceIO(src.Number, false))
            {
                long length = input.Length;
                byte[] probe = new byte[1024 * 1024];
                int n = (int)Math.Min((long)probe.Length, length);
                try
                {
                    if (input.Read(0, probe, n) != n)
                        throw new IOException("Read failed: the start of the source drive could not be read.");
                    if (length > n && input.Read(length - n, probe, n) != n)
                        throw new IOException("Read failed: the end of the source drive could not be read.");
                }
                catch (DeviceGoneException) { throw; }
                catch (IOException ex)
                {
                    if (!skipBad) throw new IOException(ex.Message + " Nothing was changed." + BadSourceAdvice);
                }
                return length;
            }
        }

        private static void PreflightDest(DiskInfo dst, long length)
        {
            using (DeviceIO output = new DeviceIO(dst.Number, true))
            {
                if (output.Length < length)
                    throw new IOException("The destination (" + Util.Size(output.Length) + ") is smaller than what has to be written (" +
                        Util.Size(length) + "). Nothing was erased.");
            }
        }

        private static long Preflight(DiskInfo src, DiskInfo dst, bool skipBad)
        {
            CheckUnchanged(src, "source");
            CheckUnchanged(dst, "destination");
            long length = PreflightSource(src, skipBad);
            PreflightDest(dst, length);
            return length;
        }

        private static DeviceIO OpenForWriting(int diskNumber)
        {
            for (int attempt = 1; ; attempt++)
            {
                try { return new DeviceIO(diskNumber, true); }
                catch (IOException)
                {
                    if (attempt >= 5) throw;
                    Thread.Sleep(1000);
                }
            }
        }

        private static void TestWork(Job job, DiskInfo src, DiskInfo dst, bool verify)
        {
            job.Begin("Checking both drives", 0);
            long length = Preflight(src, dst, false);
            job.Log("Both drives opened. Source: " + Util.Size(length) + ". The destination can be opened for writing and is big enough.");

            const int chunksPerSample = 16;
            long chunk = CopyEngine.Chunk;
            long[] starts = { 0, (length / 2 / chunk) * chunk, ((length - chunksPerSample * chunk) / chunk) * chunk };
            long read = 0;
            Stopwatch watch = new Stopwatch();
            job.Begin("Measuring how fast the source reads", 3 * chunksPerSample * chunk);
            using (DeviceIO input = new DeviceIO(src.Number, false))
            {
                byte[] buffer = new byte[CopyEngine.Chunk];
                foreach (long start in starts)
                {
                    if (start < 0) continue;
                    for (int i = 0; i < chunksPerSample; i++)
                    {
                        job.ThrowIfCancelled();
                        long pos = start + i * chunk;
                        if (pos + chunk > length) break;
                        watch.Start();
                        if (input.Read(pos, buffer, CopyEngine.Chunk) != CopyEngine.Chunk)
                            throw new IOException("Read failed: the source returned less data than expected at byte " + pos + "." + BadSourceAdvice);
                        watch.Stop();
                        read += chunk;
                        job.Add(chunk);
                    }
                }
            }

            StringBuilder sum = new StringBuilder("Test passed - nothing was changed on either drive.\r\n\r\n" +
                "Disk " + src.Number + " can be read and disk " + dst.Number + " can be opened for writing.");
            double seconds = watch.Elapsed.TotalSeconds;
            if (read > 0 && seconds > 0.05)
            {
                double speed = read / seconds;
                double estimate = length / speed * (verify ? 2 : 1);
                sum.Append("\r\n\r\nThe source reads at about ").Append(Util.Size((long)speed)).Append("/s, so cloning all ")
                   .Append(Util.Size(length)).Append(verify ? " and checking the copy" : "").Append(" should take roughly ")
                   .Append(Util.Duration(estimate)).Append(" - longer if the destination drive is slower.");
            }
            job.Summary = sum.ToString();
        }

        private static void WriteDisk(Job job, IBlockIO input, long length, DiskInfo dst, bool verify, bool skipBad,
                                      string sourceName, string readAdvice)
        {
            job.ThrowIfCancelled();
            job.Begin("Erasing the destination's partition table", 0);
            job.Log("Erasing disk " + dst.Number + "...");
            job.DestinationErased = true;
            DiskPart.Clean(dst.Number);

            using (DeviceIO output = OpenForWriting(dst.Number))
            {
                if (output.Length < length)
                    throw new IOException("The destination turned out to be too small (" +
                        Util.Size(output.Length) + ", " + Util.Size(length) + " needed).");

                ulong[] hashes = verify ? CopyEngine.NewHashTable(length) : null;
                job.Log("Copying " + Util.Size(length) + " from " + sourceName + " to disk " + dst.Number + "...");
                job.Begin("Copying", length);
                try
                {
                    CopyEngine.Copy(job, input, output, length, true, skipBad, hashes);
                }
                catch (DeviceGoneException) { throw; }
                catch (IOException ex)
                {
                    if (readAdvice != null && !skipBad && ex.Message.IndexOf("Read failed", StringComparison.Ordinal) >= 0)
                        throw new IOException(ex.Message + readAdvice);
                    throw;
                }
                job.Log("Copy finished.");

                if (verify)
                {
                    job.Log("Reading the new drive back to check it...");
                    job.Begin("Checking the copy", length);
                    CopyEngine.Verify(job, output, length, hashes);
                    if (job.MismatchBlocks > 0)
                        throw new IOException("The check failed: " + job.MismatchBlocks + " of the 4 MB blocks read back from the new drive " +
                            "are not what was written (first one at byte " + job.FirstMismatch + "). The destination drive, its cable or " +
                            "its USB port is faulty - or it is a fake-capacity USB stick. Do not trust this copy.");
                    job.Log("Check passed.");
                }
                output.Flush();
                output.UpdateProperties();
            }
        }

        private static void Guarded(Job job, Action body)
        {
            try
            {
                body();
            }
            catch (OperationCanceledException)
            {
                if (job.DestinationErased)
                    job.Log("The destination was already erased and holds an incomplete copy - run it again or re-format it before using it.");
                else
                    job.Log("Nothing was erased.");
                throw;
            }
            catch (Exception ex)
            {
                if (!job.DestinationErased) throw;
                throw new IOException(ex.Message + "\r\n\r\nThe destination drive was already erased and does not hold a usable copy. " +
                    "Fix the problem and run it again, or re-format the drive.");
            }
        }

        private const string SameIdNote = "\r\n\r\nThe new drive has the same disk ID as the original, so Windows keeps it offline (or hides its " +
            "letters) while both are connected. That is normal: unplug it and use it on its own. Do not bring it \"Online\" in Disk " +
            "Management while the original is connected, because that changes its ID and can stop it booting.";

        private static void CloneWork(Job job, DiskInfo src, DiskInfo dst, bool verify, bool skipBad)
        {
            job.Begin("Checking both drives", 0);
            long length = Preflight(src, dst, skipBad);
            job.Log("Both drives respond. Source size: " + Util.Size(length) + ".");

            List<SafeFileHandle> locks = new List<SafeFileHandle>();
            SnapshotSet snaps = null;
            string frozenAt = null;
            try
            {
                Guarded(job, delegate
                {
                    snaps = FreezeSource(job, src, locks);
                    if (snaps != null) frozenAt = snaps.TakenAt.ToString("HH:mm", CultureInfo.InvariantCulture);

                    using (DeviceIO raw = new DeviceIO(src.Number, false))
                    {
                        if (raw.Length != length)
                            throw new IOException("The source drive changed while it was being checked. Nothing was erased.");
                        IBlockIO input = snaps != null ? snaps.Wrap(raw) : raw;
                        WriteDisk(job, input, length, dst, verify, skipBad, "disk " + src.Number, BadSourceAdvice);
                    }
                });
            }
            finally
            {
                if (snaps != null) snaps.Dispose();
                VolumeLock.Release(locks);
            }

            StringBuilder sum = new StringBuilder();
            sum.Append("Disk ").Append(src.Number).Append(" was copied to disk ").Append(dst.Number).Append(".");
            if (verify)
                sum.Append("\r\n\r\nChecked: everything read back from the new drive matches what was written.");
            if (job.BadBytes > 0)
            {
                job.SummaryIsWarning = true;
                sum.Append("\r\n\r\n").Append(Util.Size(job.BadBytes)).Append(" of the source could not be read and was filled with zeros. " +
                    "The source drive is failing - files in those areas are damaged in the copy.");
            }
            if (frozenAt != null)
                sum.Append("\r\n\r\nThe copy shows the drive as it was at " + frozenAt + ", when the snapshot was taken; changes made after that are not in it.");
            sum.Append(SameIdNote);
            string grown = GrowLastPartition(job, dst, length);
            if (grown != null) sum.Append("\r\n\r\n").Append(grown);
            job.Summary = sum.ToString();
        }

        private static SnapshotSet FreezeSource(Job job, DiskInfo src, List<SafeFileHandle> locks)
        {
            DiskInfo now = Inventory.Find(src.Number) ?? src;
            if (!src.HostsWindows && VolumeLock.TryLockAll(now, locks))
            {
                job.Log("Source drive locked, so nothing can change it during the copy.");
                return null;
            }
            job.Begin("Taking a snapshot of the drive", 0);
            job.Log("The drive is in use, so Windows takes a snapshot of it (a shadow copy). The copy will show the drive as it is now, " +
                    "even if files change while it runs.");
            SnapshotSet snaps = SnapshotSet.TryCreate(job, now);
            if (snaps == null)
                job.Log("No snapshot was possible - copying the drive live. For a cleaner copy, close programs using it " +
                        "(or copy it from the boot menu with Rescuezilla).");
            return snaps;
        }

        // ---------------------------------------------------------------- image files

        private static void SaveImageWork(Job job, DiskInfo src, string path, bool verify, bool skipBad)
        {
            job.Begin("Checking the drive", 0);
            CheckUnchanged(src, "source");
            long length = PreflightSource(src, skipBad);
            job.Log("Drive responds. Size: " + Util.Size(length) + ".");

            List<SafeFileHandle> locks = new List<SafeFileHandle>();
            SnapshotSet snaps = null;
            string frozenAt = null;
            bool vhd = Vhd.IsVhdName(path);
            bool complete = false;
            BackupCheck.Delete(path);
            try
            {
                snaps = FreezeSource(job, src, locks);
                if (snaps != null) frozenAt = snaps.TakenAt.ToString("HH:mm", CultureInfo.InvariantCulture);

                using (DeviceIO raw = new DeviceIO(src.Number, false))
                using (FileIO output = new FileIO(path, true))
                {
                    IBlockIO input = snaps != null ? snaps.Wrap(raw) : raw;
                    output.TrySetSparse();
                    ulong[] hashes = CopyEngine.NewHashTable(length);
                    job.Log("Saving disk " + src.Number + " to " + path + "...");
                    job.Begin("Saving the backup", length);
                    try
                    {
                        CopyEngine.Copy(job, input, output, length, false, skipBad, hashes, true);
                        output.SetLength(length);
                        if (vhd)
                        {
                            byte[] footer = Vhd.Footer(length);
                            output.Write(length, footer, footer.Length);
                        }
                        output.Flush();
                    }
                    catch (DeviceGoneException) { throw; }
                    catch (IOException ex)
                    {
                        int code = Marshal.GetHRForException(ex) & 0xFFFF;
                        if (code == 112 || code == 39)
                            throw new IOException("The drive the image is being saved to is full. Free some space or save the image somewhere else.");
                        if (!skipBad && ex.Message.IndexOf("Read failed", StringComparison.Ordinal) >= 0)
                            throw new IOException(ex.Message + BadSourceAdvice);
                        throw;
                    }

                    if (verify)
                    {
                        job.Log("Reading the image back to check it...");
                        job.Begin("Checking the image", length);
                        CopyEngine.Verify(job, output, length, hashes);
                        if (job.MismatchBlocks > 0)
                            throw new IOException("The check failed: " + job.MismatchBlocks + " of the 4 MB blocks read back from the image file " +
                                "are not what was written. The drive the image was saved to (or its cable / USB port) is faulty.");
                        job.Log("Check passed.");
                    }
                    try
                    {
                        BackupCheck.Write(path, length, hashes);
                        job.Log("Saved " + BackupCheck.PathFor(path) + " - it lets \"Check this backup\" find damage later.");
                    }
                    catch (Exception ex)
                    {
                        job.Log("Could not save the check file (" + ex.Message + "). The backup itself is fine.");
                    }
                }
                complete = true;
            }
            finally
            {
                if (snaps != null) snaps.Dispose();
                VolumeLock.Release(locks);
                if (!complete)
                {
                    try { File.Delete(path); } catch (Exception) { }
                    BackupCheck.Delete(path);
                }
            }

            StringBuilder sum = new StringBuilder("Disk " + src.Number + " was saved to\r\n" + path);
            if (verify) sum.Append("\r\n\r\nChecked: the backup reads back exactly as it was written.");
            if (frozenAt != null)
                sum.Append("\r\n\r\nThe backup shows the drive as it was at " + frozenAt + ", when the snapshot was taken.");
            if (vhd)
                sum.Append("\r\n\r\nTo copy single files out of it: \"Open to copy files\" on the \"Restore a backup\" tab.");
            if (job.BadBytes > 0)
            {
                job.SummaryIsWarning = true;
                sum.Append("\r\n\r\n").Append(Util.Size(job.BadBytes)).Append(" of the drive could not be read and is zeros in the image. " +
                    "The drive is failing.");
            }
            sum.Append("\r\n\r\nTo put it back on a drive: the \"Restore a backup\" tab here, or Restore in Rescuezilla from the boot menu.");
            job.Summary = sum.ToString();
        }

        private static void RestoreImageWork(Job job, string path, DiskInfo dst, bool verify)
        {
            job.Begin("Checking the image and the drive", 0);
            CheckUnchanged(dst, "destination");
            using (FileIO input = new FileIO(path, false))
            {
                long length = BackupDataLength(path);
                if (length < 0)
                    throw new IOException("This .vhd is not a fixed-size virtual disk, or it is open in another program. Nothing was erased.");
                if (length <= 0 || length % 512 != 0)
                    throw new IOException("This file is not a whole-drive image (its size is not a whole number of sectors). Nothing was erased.");
                if (dst.SectorSize > 512 && length % dst.SectorSize != 0)
                    throw new IOException("This image does not fit the " + dst.SectorSize + "-byte sectors of the destination drive. Nothing was erased.");
                PreflightDest(dst, length);
                job.Log("Image: " + Util.Size(length) + ". The destination can be opened for writing and is big enough.");
                Guarded(job, delegate { WriteDisk(job, input, length, dst, verify, false, "the image", null); });
            }

            StringBuilder sum = new StringBuilder("The image was restored onto disk " + dst.Number + ".");
            if (verify)
                sum.Append("\r\n\r\nChecked: everything read back from the drive matches the image.");
            sum.Append("\r\n\r\nIf the drive this image was made from is also connected, Windows keeps the restored one offline because " +
                "both have the same disk ID - unplug one of them.");
            string grown = GrowLastPartition(job, dst, BackupDataLength(path));
            if (grown != null) sum.Append("\r\n\r\n").Append(grown);
            job.Summary = sum.ToString();
        }

        private static long BackupDataLength(string path)
        {
            if (Vhd.IsVhdName(path)) return Vhd.DataLength(path);
            return new FileInfo(path).Length;
        }

        private static string GrowLastPartition(Job job, DiskInfo dst, long written)
        {
            const long Gb = 1024L * 1024 * 1024;
            if (written <= 0 || dst.Size - written < Gb) return null;
            string extra = Util.Size(dst.Size - written);
            string later = "The drive is " + extra + " bigger than the copy. That space is unused for now; you can add it to a partition " +
                           "later in Disk Management (right-click the partition before it, \"Extend Volume\").";
            try
            {
                job.Begin("Adding the extra space", 0);
                DiskInfo now = null;
                for (int i = 0; i < 8; i++)
                {
                    Thread.Sleep(1500);
                    try { now = Inventory.Find(dst.Number); } catch (Exception) { now = null; }
                    if (now != null && now.Identity == dst.Identity && now.Parts.Count > 0 && !now.IsOffline)
                    {
                        bool lettered = false;
                        foreach (PartInfo p in now.Parts) if (p.Letter != '\0') lettered = true;
                        if (lettered) break;
                    }
                }
                if (now == null || now.Identity != dst.Identity || now.IsOffline || now.Parts.Count == 0) return later;

                PartInfo last = null;
                foreach (PartInfo p in now.Parts)
                    if (last == null || p.Offset > last.Offset) last = p;
                if (last.Letter == '\0')
                    return "The drive is " + extra + " bigger than the copy. The last partition on it is a hidden one (usually Windows' " +
                           "recovery partition), so the space was not added automatically - doing that would mean moving partitions. " +
                           "You can still make a new partition in it with Disk Management.";
                string fs = "";
                try { fs = new DriveInfo(last.Letter + ":\\").DriveFormat ?? ""; } catch (Exception) { }
                if (!string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase)) return later;

                DiskPart.Extend(now.Number, last.Number);
                job.Log("Drive " + last.Letter + ": was extended by " + extra + ".");
                return "Drive " + last.Letter + ": was extended into the extra " + extra + " of the bigger drive.";
            }
            catch (Exception ex)
            {
                job.Log("Could not add the extra space: " + ex.Message.Split('\r')[0]);
                return later;
            }
        }

        // ---------------------------------------------------------------- "Back up a drive" tab

        private const string ImgExplained = "Everything on the drive, byte for byte. Restores to an identical, bootable drive at least as big " +
            "as this one, and opens like a drive to copy single files out. The file is about as big as the whole drive.";
        private const string WimExplained = "Only the files of one partition (normally Windows), compressed. Restores onto a drive of any size " +
            "that has room for it, and is made bootable again.";
        private const string FilesExplained = "Copies every file that can still be read into a folder; files on damaged spots are skipped " +
            "and listed. Best for a failing drive. Run it again to continue - files already copied are skipped. Not bootable.";

        private void UpdateBackupMode()
        {
            bool img = rbBkImg.Checked, wim = rbBkWim.Checked, files = rbBkFiles.Checked;
            lblBkKind.Text = img ? ImgExplained : (wim ? WimExplained : FilesExplained);
            chkBkVerify.Visible = img;
            chkBkSkipBad.Visible = img;
            lblBkPart.Visible = wim || files;
            cbBkPart.Visible = wim || files;
            chkBkSmall.Visible = wim;
            cbBkPart.Items.Clear();
            FillBackupParts();
            SuggestBackupPath();
        }

        private void FillBackupDrives(string keep)
        {
            cbBkDrive.Items.Clear();
            foreach (DiskInfo d in allDisks) cbBkDrive.Items.Add(d);
            Reselect(cbBkDrive, keep);
            FillBackupParts();
            SuggestBackupPath();
        }

        private static char RunningWindowsLetter()
        {
            string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return string.IsNullOrEmpty(windowsDir) ? '\0' : char.ToUpperInvariant(windowsDir[0]);
        }

        private static bool HasWindowsFolder(char letter)
        {
            try { return Directory.Exists(letter + ":\\Windows\\System32"); }
            catch (Exception) { return false; }
        }

        private void FillBackupParts()
        {
            object selected = cbBkPart.SelectedItem;
            string keep = selected == null ? null : selected.ToString();
            cbBkPart.Items.Clear();
            DiskInfo d = cbBkDrive.SelectedItem as DiskInfo;
            bool files = rbBkFiles.Checked;
            if (d == null || !(rbBkWim.Checked || files)) return;

            char running = RunningWindowsLetter();
            int keepAt = -1, windowsAt = -1, biggestAt = -1;
            long biggest = -1;
            VolumeItem all = null;
            if (files)
            {
                all = new VolumeItem();
                all.Members = new List<VolumeItem>();
                all.DiskNumber = d.Number;
                all.DiskName = d.Name;
                cbBkPart.Items.Add(all);
            }
            foreach (PartInfo p in d.Parts)
            {
                if (p.Letter == '\0' || p.Letter == running) continue;
                VolumeItem v = new VolumeItem();
                v.Letter = p.Letter;
                v.Label = p.Label;
                v.Size = p.Size;
                v.DiskNumber = d.Number;
                v.DiskName = d.Name;
                v.HasWindows = HasWindowsFolder(p.Letter);
                int at = cbBkPart.Items.Add(v);
                if (all != null) all.Members.Add(v);
                if (keep != null && v.ToString() == keep) keepAt = at;
                if (v.HasWindows && windowsAt < 0) windowsAt = at;
                if (p.Size > biggest) { biggest = p.Size; biggestAt = at; }
            }
            if (all != null)
            {
                if (all.Members.Count == 0) { cbBkPart.Items.Clear(); return; }
                cbBkPart.Items[0] = all;
                if (keep != null && all.ToString() == keep) keepAt = 0;
                cbBkPart.SelectedIndex = keepAt >= 0 ? keepAt : 0;
                return;
            }
            int pick = keepAt >= 0 ? keepAt : (windowsAt >= 0 ? windowsAt : biggestAt);
            if (pick >= 0) cbBkPart.SelectedIndex = pick;
        }

        private void SuggestBackupPath()
        {
            string current = txtBkFile.Text.Trim();
            DiskInfo d = cbBkDrive.SelectedItem as DiskInfo;
            string ext = rbBkFiles.Checked ? "" : (rbBkWim.Checked ? ".wim" : (d != null ? Vhd.ExtensionFor(d) : ".vhd"));
            if (current.Length > 0 && current != bkSuggested)
            {
                try
                {
                    string had = Path.GetExtension(current).ToLowerInvariant();
                    if ((had == ".img" || had == ".vhd" || had == ".wim") && had != ext)
                        txtBkFile.Text = ext.Length > 0 ? Path.ChangeExtension(current, ext) : Path.ChangeExtension(current, null);
                }
                catch (Exception) { }
                return;
            }
            string path = d == null ? "" : SuggestedFile(d, ext);
            bkSuggested = path;
            txtBkFile.Text = path;
        }

        private static string SafeName(string name)
        {
            string s = Regex.Replace(name ?? "", "[^A-Za-z0-9]+", "-").Trim('-');
            return s.Length > 0 ? s : "drive";
        }

        private string SuggestedFile(DiskInfo source, string ext)
        {
            string folder = SuggestedFolder(source);
            if (folder == null) return "";
            string stem = SafeName(source.Name) + "-" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string path = Path.Combine(folder, stem + ext);
            if (ext.Length == 0) return path;
            for (int i = 2; File.Exists(path) && i < 100; i++)
                path = Path.Combine(folder, stem + "-" + i.ToString(CultureInfo.InvariantCulture) + ext);
            return path;
        }

        private string SuggestedFolder(DiskInfo source)
        {
            string images = ImagesRoot();
            if (images != null && !HasLetter(source, images[0])) return images;

            string bestRoot = null;
            long bestFree = -1;
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (di.DriveType != DriveType.Fixed && di.DriveType != DriveType.Removable) continue;
                    if (!di.IsReady) continue;
                    if (HasLetter(source, char.ToUpperInvariant(di.Name[0]))) continue;
                    if (string.Equals(di.DriveFormat, "FAT32", StringComparison.OrdinalIgnoreCase)) continue;
                    long free = di.AvailableFreeSpace;
                    if (free > bestFree) { bestFree = free; bestRoot = di.Name; }
                }
                catch (Exception) { }
            }
            return bestRoot == null ? null : Path.Combine(bestRoot, "Backups");
        }

        private void BrowseBackup()
        {
            if (rbBkFiles.Checked)
            {
                using (FolderBrowserDialog fb = new FolderBrowserDialog())
                {
                    fb.Description = "Choose where to put the folder with the copied files";
                    fb.ShowNewFolderButton = true;
                    if (fb.ShowDialog(this) != DialogResult.OK) return;
                    DiskInfo src = cbBkDrive.SelectedItem as DiskInfo;
                    string stem = SafeName(src != null ? src.Name : "drive") + "-" +
                                  DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    txtBkFile.Text = Path.Combine(fb.SelectedPath, stem);
                }
                return;
            }
            bool img = rbBkImg.Checked;
            DiskInfo disk = cbBkDrive.SelectedItem as DiskInfo;
            string ext = img ? (disk != null ? Vhd.ExtensionFor(disk) : ".vhd") : ".wim";
            using (SaveFileDialog dlg = new SaveFileDialog())
            {
                dlg.Title = img ? "Save the drive copy as" : "Save the Windows image as";
                dlg.Filter = img ? "Exact drive copy (*" + ext + ")|*" + ext : "Windows image (*.wim)|*.wim";
                dlg.DefaultExt = ext.Substring(1);
                dlg.OverwritePrompt = false;
                try
                {
                    string current = txtBkFile.Text.Trim().Trim('"');
                    if (current.Length > 0)
                    {
                        string folder = Path.GetDirectoryName(current);
                        if (!string.IsNullOrEmpty(folder) && !Directory.Exists(folder)) folder = Path.GetPathRoot(current);
                        if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder)) dlg.InitialDirectory = folder;
                        dlg.FileName = Path.GetFileName(current);
                    }
                }
                catch (Exception) { }
                if (dlg.ShowDialog(this) == DialogResult.OK) txtBkFile.Text = dlg.FileName;
            }
        }

        private bool EnsureFolder(string path)
        {
            string folder = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(folder)) { Info("That is not a valid place to save to."); return false; }
            if (Directory.Exists(folder)) return true;
            string parent = Path.GetDirectoryName(folder);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    return true;
                }
                catch (Exception ex) { Info("Could not create the folder " + folder + ": " + ex.Message); return false; }
            }
            Info("The folder " + folder + " does not exist. Choose a place with Browse...");
            return false;
        }

        private void StartBackup()
        {
            DiskInfo disk = cbBkDrive.SelectedItem as DiskInfo;
            if (disk == null) { Info("Pick the drive to back up first."); return; }
            bool img = rbBkImg.Checked;
            string path = txtBkFile.Text.Trim().Trim('"');
            if (path.Length == 0)
            {
                Info("There is no other drive with room for the backup. Plug one in, or choose a place with Browse...");
                return;
            }
            try { path = Path.GetFullPath(path); }
            catch (Exception) { Info("That file name is not valid."); return; }
            if (rbBkFiles.Checked)
            {
                txtBkFile.Text = path;
                StartCopyFiles(disk, path);
                return;
            }
            if (Path.GetExtension(path).Length == 0) path += img ? Vhd.ExtensionFor(disk) : ".wim";
            if (img && Vhd.IsVhdName(path) && !Vhd.CanHold(disk))
            {
                Info("This drive cannot be saved as a .vhd (it is bigger than 2040 GB or uses 4096-byte sectors). Save it as .img instead.");
                return;
            }
            if (txtBkFile.Text.Trim() == bkSuggested) bkSuggested = path;
            txtBkFile.Text = path;

            if (img) StartSaveImage(disk, path, chkBkVerify.Checked, chkBkSkipBad.Checked);
            else StartCaptureWim(disk, path);
        }

        private void StartCaptureWim(DiskInfo disk, string path)
        {
            VolumeItem volume = cbBkPart.SelectedItem as VolumeItem;
            if (volume == null)
            {
                if (disk.HostsWindows)
                    Info("The Windows this PC is running from cannot be saved as a .wim while it runs (its files are in use).\r\n\r\n" +
                         "Choose \"Exact copy of the whole drive\" instead, or back it up with Rescuezilla from a boot USB.");
                else
                    Info("This drive has no partition with a drive letter, so there is nothing to save as a .wim. " +
                         "Choose \"Exact copy of the whole drive\" instead.");
                return;
            }
            char letter = RootLetter(path);
            if (letter == volume.Letter)
            {
                Info("The .wim cannot be saved onto the partition that is being saved. Choose a place on another drive.");
                return;
            }
            if (!EnsureFolder(path)) return;

            long used = -1;
            try
            {
                DriveInfo source = new DriveInfo(volume.Root);
                used = source.TotalSize - source.TotalFreeSpace;
            }
            catch (Exception) { }
            if (letter != '\0')
            {
                try
                {
                    DriveInfo target = new DriveInfo(letter + ":\\");
                    if (string.Equals(target.DriveFormat, "FAT32", StringComparison.OrdinalIgnoreCase) && used > 4294967296L)
                    {
                        Info("Drive " + letter + ": is formatted FAT32, which cannot hold a file bigger than 4 GB. Save the .wim to an NTFS or exFAT drive.");
                        return;
                    }
                    long free = target.AvailableFreeSpace;
                    if (used > 0 && free < used / 3)
                    {
                        if (MessageBox.Show(this, "Drive " + volume.Letter + ": holds " + Util.Size(used) + " but drive " + letter + ": has only " +
                            Util.Size(free) + " free. The .wim is compressed, but that is probably not enough room. Try anyway?", "DriveCloner",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                    }
                }
                catch (Exception) { }
            }
            if (File.Exists(path))
            {
                if (MessageBox.Show(this, Path.GetFileName(path) + " already exists and will be replaced.", "DriveCloner",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            }

            string name = (volume.HasWindows ? "Windows" : (volume.Label.Length > 0 ? volume.Label : "Drive " + volume.Letter)) +
                          " from " + (disk.Name.Length > 0 ? disk.Name : "disk " + disk.Number) +
                          ", " + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            bool smallest = chkBkSmall.Checked;
            StartOp(delegate(Job j) { CaptureWimWork(j, volume, path, name, smallest); });
        }

        private void StartCopyFiles(DiskInfo disk, string folder)
        {
            VolumeItem pick = cbBkPart.SelectedItem as VolumeItem;
            if (pick == null)
            {
                Info(disk.HostsWindows
                    ? "The Windows this PC is running from is left out here. Copy your own folders from it in Explorer instead."
                    : "This drive has no partition with a drive letter, so there are no files to copy.");
                return;
            }
            List<VolumeItem> parts = pick.Members ?? new List<VolumeItem>(new VolumeItem[] { pick });
            char letter = RootLetter(folder);
            if (letter != '\0' && HasLetter(disk, letter))
            {
                Info("The files cannot be copied onto the drive they come from. Choose a place on another drive.");
                return;
            }
            if (string.IsNullOrEmpty(Path.GetDirectoryName(folder)))
            {
                Info("Choose a folder to copy into, not the top of a drive (for example " + folder.TrimEnd('\\') + "\\Backups\\Old drive).");
                return;
            }

            long used = 0;
            foreach (VolumeItem v in parts)
            {
                try
                {
                    DriveInfo di = new DriveInfo(v.Root);
                    used += di.TotalSize - di.TotalFreeSpace;
                }
                catch (Exception) { }
            }
            if (letter != '\0')
            {
                try
                {
                    long free = new DriveInfo(letter + ":\\").AvailableFreeSpace;
                    if (used > 0 && free < used &&
                        MessageBox.Show(this, "The partitions hold up to " + Util.Size(used) + " but drive " + letter + ": has " + Util.Size(free) +
                            " free. Files already copied there earlier do not count twice. Start anyway?", "DriveCloner",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                }
                catch (Exception) { }
            }
            try { Directory.CreateDirectory(folder); }
            catch (Exception ex) { Info("Could not create the folder " + folder + ": " + ex.Message); return; }

            bool continuing = Directory.GetFileSystemEntries(folder).Length > 0;
            StartOp(delegate(Job j) { CopyFilesWork(j, parts, folder, used, continuing); });
        }

        private static readonly Regex RoboFile = new Regex(@"^(?:New File|Newer|Older|Changed|Tweaked|Modified)\s+(\d+)\s+(.+)$");
        private static readonly Regex RoboError = new Regex(@"ERROR (\d+) \(0x[0-9A-Fa-f]+\) [A-Za-z ]*?([A-Za-z]:\\.*)$");
        public const string SkippedListName = "Files that could not be copied.txt";

        private static void CopyFilesWork(Job job, List<VolumeItem> parts, string folder, long total, bool continuing)
        {
            job.ShowBytes = true;
            job.Begin("Copying files", Math.Max(0, total));
            if (continuing)
                job.Log("The folder already has files from an earlier run - those are skipped, so the progress only counts what is still missing.");

            List<string> failed = new List<string>();
            long doneBytes = 0;
            foreach (VolumeItem v in parts)
            {
                job.ThrowIfCancelled();
                string label = Regex.Replace(v.Label ?? "", "[\\\\/:*?\"<>|]", "_").Trim();
                string target = Path.Combine(folder, v.Letter + (label.Length > 0 ? " " + label : ""));
                Directory.CreateDirectory(target);
                job.Phase = "Copying files from " + v.Letter + ":";
                job.Log("Copying the files of " + v.Letter + ": into " + target + "...");

                string root = v.Root;
                bool gone = false;
                int skippedHere = 0;
                string args = v.Letter + ":\\ \"" + target + "\" /E /COPY:DAT /DCOPY:DAT /R:0 /W:0 /XJ /B /NP /NDL /NJH /NJS /BYTES /FP" +
                              " /XF pagefile.sys hiberfil.sys swapfile.sys /XD \"System Volume Information\" \"$Recycle.Bin\"";
                StringBuilder output = new StringBuilder();
                int code = Proc.Run(Path.Combine(Environment.SystemDirectory, "robocopy.exe"), args, job, delegate(string piece)
                {
                    Match m = RoboFile.Match(piece);
                    if (m.Success)
                    {
                        long n;
                        if (long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out n))
                        {
                            doneBytes += n;
                            if (total > 0) job.SetDone(Math.Min(total, doneBytes));
                        }
                        return;
                    }
                    Match e = RoboError.Match(piece);
                    if (!e.Success || gone) return;
                    if (!Directory.Exists(root))
                    {
                        gone = true;
                        return;
                    }
                    string file = e.Groups[2].Value.Trim();
                    lock (failed) failed.Add(file + "    (Windows error " + e.Groups[1].Value + ")");
                    skippedHere++;
                    if (skippedHere <= 50) job.Log("Skipped, cannot be read: " + file);
                    else if (skippedHere == 51) job.Log("More files are being skipped - the full list is saved at the end.");
                }, output);

                if (gone || !Directory.Exists(root))
                    throw new IOException("The drive disconnected while its files were being copied (at " + v.Letter + ":).\r\n\r\n" +
                        "Plug it back in and press \"Start backup\" again with the same folder: files already copied are skipped, " +
                        "so it continues where it stopped.");
                if (code >= 16)
                    throw new IOException("Windows' copy tool (robocopy) stopped with a serious error (code " + code + ").\r\n\r\n" + Proc.Tail(output, 6));
                job.Log(v.Letter + ": done" + (skippedHere > 0 ? " - " + skippedHere + " file(s) could not be read." : " - every file was copied."));
            }
            if (total > 0) job.SetDone(total);

            string listPath = Path.Combine(folder, SkippedListName);
            try
            {
                if (failed.Count > 0) File.WriteAllLines(listPath, failed.ToArray(), Encoding.UTF8);
                else if (File.Exists(listPath)) File.Delete(listPath);
            }
            catch (Exception) { }

            job.OpenPath = folder;
            StringBuilder sum = new StringBuilder("The files were copied into\r\n" + folder);
            if (failed.Count > 0)
            {
                job.SummaryIsWarning = true;
                sum.Append("\r\n\r\n" + failed.Count + " file(s) sit on damaged spots and could not be read. They were skipped; the list is in \"" +
                           SkippedListName + "\" in that folder.\r\n\r\nRunning it again with the same folder tries only those (and anything " +
                           "else missing) once more - a damaged spot sometimes reads on a second try.");
            }
            else
                sum.Append("\r\n\r\nEvery file could be read.");
            job.Summary = sum.ToString();
        }

        // ---------------------------------------------------------------- "Restore a backup" tab

        private string RestorePath()
        {
            string path = txtRsFile.Text.Trim().Trim('"');
            if (path.Length == 0) return "";
            try { return Path.GetFullPath(path); }
            catch (Exception) { return ""; }
        }

        private static bool IsWimFile(string path)
        {
            try
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();
                return ext == ".wim" || ext == ".esd" || ext == ".swm";
            }
            catch (Exception) { return false; }
        }

        private void UpdateRestoreMode(bool complain)
        {
            string path = RestorePath();
            bool wim = IsWimFile(path);
            string mode = wim ? "wim" : "img";
            if (rsMode != mode)
            {
                rsMode = mode;
                chkRsOption.Checked = !wim;
            }
            lblRsEdition.Visible = wim;
            cbRsEdition.Visible = wim;
            chkRsOption.Text = wim ? "This is for an old PC without UEFI (legacy BIOS / MBR)" : "Check the drive afterwards (recommended)";
            if (path.Length == 0)
                lblRsKind.Text = "Choose a backup with Browse... - an exact drive copy (.vhd or .img) or a Windows image (.wim).";
            else if (wim)
                lblRsKind.Text = "Windows image (.wim): the drive is partitioned, Windows is unpacked onto it and it is made bootable. " +
                                 "Any drive with enough room will do.";
            else
                lblRsKind.Text = "Exact drive copy: the drive becomes identical to the one the copy was made from. It must be at " +
                                 "least as big as that drive.";
            if (wim) LoadEditions(path, complain);
            else
            {
                cbRsEdition.Items.Clear();
                editionsFor = "";
            }
        }

        private void LoadEditions(string path, bool complain)
        {
            if (path == editionsFor && cbRsEdition.Items.Count > 0) return;
            cbRsEdition.Items.Clear();
            editionsFor = "";
            if (path.Length == 0 || !File.Exists(path))
            {
                if (complain) Info("That file was not found.");
                return;
            }
            try
            {
                Cursor = Cursors.WaitCursor;
                foreach (WimEdition e in Wim.Editions(path)) cbRsEdition.Items.Add(e);
                editionsFor = path;
                if (cbRsEdition.Items.Count > 0) cbRsEdition.SelectedIndex = 0;
                else if (complain) Info("Windows found no images inside that file.");
            }
            catch (Exception ex)
            {
                if (complain) Info(ex.Message);
                else AppendLog("Could not read " + path + ": " + ex.Message);
            }
            finally
            {
                Cursor = Cursors.Default;
            }
        }

        private string RestoreStartFolder()
        {
            string images = ImagesRoot();
            if (images != null) return images;
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (di.DriveType != DriveType.Fixed && di.DriveType != DriveType.Removable) continue;
                    if (!di.IsReady) continue;
                    string folder = Path.Combine(di.Name, "Backups");
                    if (Directory.Exists(folder)) return folder;
                }
                catch (Exception) { }
            }
            return null;
        }

        private void BrowseRestore()
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "Choose the backup to restore";
                dlg.Filter = "Backups (*.vhd;*.img;*.wim;*.esd)|*.vhd;*.img;*.wim;*.esd|" +
                             "Exact drive copies (*.vhd;*.img;*.dd;*.raw;*.bin)|*.vhd;*.img;*.dd;*.raw;*.bin|" +
                             "Windows images (*.wim;*.esd)|*.wim;*.esd|All files (*.*)|*.*";
                string start = RestoreStartFolder();
                if (start != null) dlg.InitialDirectory = start;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                txtRsFile.Text = dlg.FileName;
            }
            UpdateRestoreMode(true);
        }

        private void FillRestoreDrives(string keep)
        {
            cbRsDrive.Items.Clear();
            foreach (DiskInfo d in allDisks)
                if (!d.HostsWindows) cbRsDrive.Items.Add(d);
            Reselect(cbRsDrive, keep);
        }

        private void StartRestore()
        {
            string path = RestorePath();
            if (path.Length == 0) { Info("Choose the backup file first (Browse...)."); return; }
            if (!File.Exists(path)) { Info("That file was not found."); return; }
            DiskInfo disk = cbRsDrive.SelectedItem as DiskInfo;
            if (disk == null) { Info("Pick the drive to restore onto."); return; }
            UpdateRestoreMode(false);
            if (IsWimFile(path)) StartApplyWim(path, disk, chkRsOption.Checked);
            else StartRestoreImage(disk, path, chkRsOption.Checked);
        }

        private void StartApplyWim(string path, DiskInfo disk, bool legacy)
        {
            if (path.EndsWith(".swm", StringComparison.OrdinalIgnoreCase)) { Info("Split images (.swm) are not supported - use the single .wim file."); return; }
            LoadEditions(path, true);
            WimEdition edition = cbRsEdition.SelectedItem as WimEdition;
            if (edition == null) return;
            if (disk.HostsWindows) { Info("That is the drive Windows is running from - it cannot be used."); return; }
            char letter = RootLetter(path);
            if (letter != '\0' && HasLetter(disk, letter))
            {
                Info("The .wim file is stored on the drive you are about to erase. Pick a different drive, or move the file first.");
                return;
            }
            long needed = edition.Size + 3L * 1024 * 1024 * 1024;
            if (edition.Size > 0 && disk.Size < needed)
            {
                Info("That drive is too small: this image needs about " + Util.Size(needed) + " and the drive has " + Util.Size(disk.Size) + ".");
                return;
            }

            string details =
                "IMAGE:  " + Path.GetFileName(path) + "  -  " + edition.Name + "\r\n\r\n" +
                "TO:        " + disk + "\r\n\r\n" +
                "Everything on the TO drive will be permanently erased. Windows from the image is then unpacked onto it and the " +
                "drive is made bootable for " + (legacy ? "old PCs without UEFI (legacy BIOS)." : "UEFI PCs (all PCs that can run Windows 11).");
            using (EraseConfirm dlg = new EraseConfirm("Disk " + disk.Number + " will be completely erased.", details))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
            }
            StartOp(delegate(Job j) { ApplyWimWork(j, path, edition, disk, legacy); });
        }

        // ---------------------------------------------------------------- open a backup / check a backup

        private static string OpenedFolder { get { return Path.Combine(Ventoy.AppDir, "opened"); } }

        private void StartOpenBackup()
        {
            string path = RestorePath();
            if (path.Length == 0) { Info("Choose the backup file first (Browse...)."); return; }
            if (!File.Exists(path)) { Info("That file was not found."); return; }

            if (IsWimFile(path))
            {
                if (path.EndsWith(".swm", StringComparison.OrdinalIgnoreCase)) { Info("Split images (.swm) are not supported - use the single .wim file."); return; }
                LoadEditions(path, true);
                WimEdition edition = cbRsEdition.SelectedItem as WimEdition;
                if (edition == null) return;
                string folder = Path.Combine(OpenedFolder, "wim");
                StartOp(delegate(Job j)
                {
                    j.Cancelable = false;
                    if (Directory.Exists(folder) && Directory.GetFileSystemEntries(folder).Length > 0)
                    {
                        try { Wim.Unmount(folder); } catch (Exception) { }
                        if (Directory.GetFileSystemEntries(folder).Length > 0)
                            throw new IOException("The folder " + folder + " is not empty, so the image cannot be opened there. " +
                                                  "Restart the PC and try again.");
                    }
                    Directory.CreateDirectory(folder);
                    j.Log("Opening \"" + edition.Name + "\" from " + path + " (read-only)...");
                    Wim.MountReadOnly(j, path, edition.Index, folder);
                    j.Opened = folder;
                    j.OpenedIsWim = true;
                    j.OpenPath = folder;
                    j.Summary = "\"" + edition.Name + "\" is open (read-only) in\r\n" + folder + "\r\n\r\nCopy what you need, then press " +
                                "\"Close opened backup\". Nothing in the image can be changed.";
                });
                return;
            }

            if (!Vhd.IsVhdName(path))
            {
                Info("Only .vhd and .wim backups can be opened here. To get files out of an .img, open it with 7-Zip " +
                     "(\"Open archive\"), or restore it onto a spare drive.");
                return;
            }
            if (Vhd.DataLength(path) < 0)
            {
                Info("This .vhd is not a fixed-size virtual disk (such as the ones DriveCloner makes), or it is open in another program.");
                return;
            }
            string child = Path.Combine(OpenedFolder, "open-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".vhd");
            StartOp(delegate(Job j) { OpenVhdWork(j, path, child); });
        }

        private static void OpenVhdWork(Job job, string path, string child)
        {
            job.Cancelable = false;
            job.ShowBytes = false;
            job.Begin("Opening the backup", 0);
            Directory.CreateDirectory(Path.GetDirectoryName(child));
            HashSet<string> before = new HashSet<string>();
            foreach (DiskInfo d in Inventory.List()) before.Add(d.Identity);

            job.Log("Opening " + path + " (the file itself is not changed)...");
            DiskPart.AttachThroughChild(path, child);
            try
            {
                DiskInfo disk = null;
                for (int i = 0; i < 15 && disk == null; i++)
                {
                    Thread.Sleep(1000);
                    foreach (DiskInfo d in Inventory.List())
                    {
                        if (string.Equals(d.Location, child, StringComparison.OrdinalIgnoreCase)) { disk = d; break; }
                        if (disk == null && !before.Contains(d.Identity) && d.Bus.StartsWith("Virtual", StringComparison.Ordinal)) disk = d;
                    }
                }
                if (disk == null) throw new IOException("Windows opened the backup, but it did not show up as a drive.");
                if (disk.IsOffline)
                {
                    job.Log("The backup has the same disk ID as a drive that is connected. The opened copy gets a new ID; the backup file keeps its own.");
                    DiskPart.Online(disk.Number);
                }

                string letters = "";
                string root = null;
                for (int i = 0; i < 10 && root == null; i++)
                {
                    Thread.Sleep(1000);
                    DiskInfo now = Inventory.Find(disk.Number);
                    if (now == null) continue;
                    letters = now.Letters;
                    foreach (PartInfo p in now.Parts)
                    {
                        if (p.Letter == '\0') continue;
                        if (root == null || HasWindowsFolder(p.Letter)) root = p.Letter + ":\\";
                    }
                }
                job.Opened = child;
                job.OpenPath = root;
                job.Summary = root != null
                    ? "The backup is open as disk " + disk.Number + ": " + letters + ".\r\n\r\nCopy what you need, then press \"Close opened backup\". " +
                      "Anything you change there is thrown away when it is closed - the backup file stays exactly as it was."
                    : "The backup is open as disk " + disk.Number + ", but Windows gave none of its partitions a drive letter (they may be " +
                      "hidden, BitLocker-encrypted, or a file system Windows cannot read). Look at it in Disk Management, then press " +
                      "\"Close opened backup\".";
            }
            catch (Exception)
            {
                try { DiskPart.Detach(child); } catch (Exception) { }
                try { File.Delete(child); } catch (Exception) { }
                throw;
            }
        }

        private void CloseOpenedBackup()
        {
            if (openedChild == null && openedMount == null) return;
            try
            {
                Cursor = Cursors.WaitCursor;
                if (openedChild != null)
                {
                    DiskPart.Detach(openedChild);
                    try { File.Delete(openedChild); } catch (Exception) { }
                    openedChild = null;
                }
                if (openedMount != null)
                {
                    Wim.Unmount(openedMount);
                    openedMount = null;
                }
                btnRsOpen.Text = "Open to copy files";
                AppendLog("The opened backup was closed.");
                RefreshDisks(true);
            }
            catch (Exception ex)
            {
                Info("Could not close the opened backup: " + ex.Message.Split('\r')[0] +
                     "\r\n\r\nClose any Explorer window or program using it, then try again.");
            }
            finally
            {
                Cursor = Cursors.Default;
            }
        }

        private void StartCheckBackup()
        {
            string path = RestorePath();
            if (path.Length == 0) { Info("Choose the backup file first (Browse...)."); return; }
            if (!File.Exists(path)) { Info("That file was not found."); return; }
            if (openedChild != null || openedMount != null) { Info("Press \"Close opened backup\" first."); return; }
            if (IsWimFile(path))
            {
                Info("A .wim made by DriveCloner carries its own integrity table: Windows checks it while restoring it and stops " +
                     "before writing anything wrong if the file is damaged.");
                return;
            }
            long length;
            ulong[] hashes;
            bool readable;
            try { readable = BackupCheck.TryRead(path, out length, out hashes); }
            catch (Exception ex) { Info("Could not read the check file: " + ex.Message); return; }
            if (!readable)
            {
                Info("There is no check file (" + Path.GetFileName(BackupCheck.PathFor(path)) + ") next to this backup, so it cannot be " +
                     "checked on its own. Backups made with this version of DriveCloner always get one - keep it next to the backup.");
                return;
            }
            long data = BackupDataLength(path);
            if (data != length)
            {
                Info("The backup is damaged: it holds " + Util.Size(Math.Max(0, data)) + " of drive data, but " + Util.Size(length) +
                     " was saved. Do not rely on it.");
                return;
            }
            StartOp(delegate(Job j) { CheckBackupWork(j, path, length, hashes); });
        }

        private static void CheckBackupWork(Job job, string path, long length, ulong[] hashes)
        {
            using (FileIO input = new FileIO(path, false))
            {
                job.Log("Checking " + path + "...");
                job.Begin("Checking the backup", length);
                CopyEngine.Verify(job, input, length, hashes);
            }
            if (job.MismatchBlocks > 0)
                throw new IOException("The backup is damaged: " + job.MismatchBlocks + " of its 4 MB blocks are not what was saved (the first " +
                    "one at byte " + job.FirstMismatch + "). Do not rely on it - make a new backup, and check the drive it is stored on.");
            job.Summary = "The backup is intact: every block reads back exactly as it was saved (" +
                          File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + ").";
        }

        private static void PickLetters(out char system, out char windows)
        {
            string used = "";
            foreach (DriveInfo d in DriveInfo.GetDrives()) used += char.ToUpperInvariant(d.Name[0]);
            system = '\0';
            windows = '\0';
            foreach (char c in "STUVRQPONMLKJIHGZYXW")
            {
                if (used.IndexOf(c) >= 0) continue;
                if (system == '\0') { system = c; continue; }
                windows = c;
                break;
            }
            if (windows == '\0') throw new IOException("No free drive letters are left on this PC. Nothing was erased.");
        }

        private static void ApplyWimWork(Job job, string wimPath, WimEdition edition, DiskInfo dst, bool legacy)
        {
            job.Begin("Checking the drive", 0);
            CheckUnchanged(dst, "destination");
            PreflightDest(dst, 1);
            char system, windows;
            PickLetters(out system, out windows);
            char sys = system, win = windows;
            string firmware = legacy ? "BIOS" : "UEFI";
            bool hasWindows = false;

            Guarded(job, delegate
            {
                job.Cancelable = false;
                job.Begin("Preparing the drive", 0);
                job.Log("Erasing disk " + dst.Number + " and creating the partitions Windows needs...");
                job.DestinationErased = true;
                try
                {
                    DiskPart.PrepareWindowsDisk(dst.Number, firmware, sys, win);
                }
                catch (IOException ex)
                {
                    if (legacy) throw;
                    job.Log("The UEFI layout was refused (" + ex.Message.Split('\r')[0] + ") - using the layout for USB sticks.");
                    firmware = "ALL";
                    DiskPart.PrepareWindowsDisk(dst.Number, firmware, sys, win);
                }

                job.Cancelable = true;
                job.Log("Unpacking \"" + edition.Name + "\" from " + wimPath + "...");
                Wim.Apply(job, wimPath, edition.Index, win + ":\\");
                job.Cancelable = false;

                hasWindows = Directory.Exists(win + ":\\Windows\\System32");
                if (hasWindows)
                {
                    Wim.MakeBootable(job, win + ":\\", sys, firmware);
                    job.Log("Boot files written (" + firmware + ").");
                }
                try { DiskPart.RemoveLetter(sys); } catch (Exception) { }
            });

            StringBuilder sum = new StringBuilder();
            if (hasWindows)
            {
                sum.Append("\"" + edition.Name + "\" is now on disk " + dst.Number + " and the drive is bootable (" +
                    (firmware == "UEFI" ? "UEFI" : (firmware == "BIOS" ? "legacy BIOS" : "UEFI and legacy BIOS")) + ").");
                sum.Append("\r\n\r\nPut the drive in the PC it is for and start it. The first start takes longer: Windows detects the hardware, " +
                           "and an image that was prepared with Sysprep runs its first-time setup.");
            }
            else
            {
                job.SummaryIsWarning = true;
                sum.Append("The files from the image are now on disk " + dst.Number + ", but the image has no Windows folder, so nothing was made bootable.");
            }
            sum.Append("\r\n\r\nFor now the new partition shows up here as drive " + win + ":");
            job.Summary = sum.ToString();
        }

        private static void CaptureWimWork(Job job, VolumeItem volume, string wimPath, string name, bool smallest)
        {
            job.Begin("Checking the drive", 0);
            if (!Directory.Exists(volume.Root))
                throw new IOException("Drive " + volume.Letter + ": is no longer there.");
            bool complete = false;
            try
            {
                if (File.Exists(wimPath)) File.Delete(wimPath);
                job.Log("Saving drive " + volume.Letter + ": into " + wimPath + "...");
                Wim.Capture(job, volume.Root, wimPath, name, smallest);
                complete = true;
            }
            finally
            {
                if (!complete)
                {
                    try { File.Delete(wimPath); } catch (Exception) { }
                }
            }

            string folder = Path.GetDirectoryName(wimPath);
            bool kit = RestoreKit.Write(folder);
            StringBuilder sum = new StringBuilder("Drive " + volume.Letter + ": was saved to\r\n" + wimPath +
                "  (" + Util.Size(new FileInfo(wimPath).Length) + ")");
            sum.Append("\r\n\r\nTo put it onto a drive: use the \"Restore a backup\" tab.");
            if (kit)
                sum.Append("\r\n\r\nTo restore it on a PC from the boot menu, see \"" + RestoreKit.ReadmeName + "\" in the same folder.");
            sum.Append("\r\n\r\nIf this image is meant for other PCs, the Windows in it should have been prepared with Sysprep (generalize) first.");
            job.Summary = sum.ToString();
        }

        // ---------------------------------------------------------------- Ventoy

        private void StartVentoyInstall()
        {
            DiskInfo d = cbVt.SelectedItem as DiskInfo;
            if (d == null) { Info("Pick the drive to set up first."); return; }
            if (d.HostsWindows) { Info("That is the drive Windows is running from - it cannot be used."); return; }

            long reserveMb = 0;
            string layout = "Afterwards the drive shows up as a normal drive called \"Ventoy\". Copy ISO files onto it and it will " +
                            "offer them in a menu when a PC boots from it.";
            if (chkImagesPart.Checked)
            {
                long isoGb = (long)nudIsoGb.Value;
                long totalMb = d.Size / (1024 * 1024);
                reserveMb = totalMb - isoGb * 1024;
                if (reserveMb < 4096)
                {
                    Info("This drive is too small to split that way. Lower the space for boot ISO files, or untick the IMAGES partition.");
                    return;
                }
                layout = "Afterwards it shows up as two drives: \"Ventoy\" (" + isoGb + " GB, for the ISO files offered in the boot menu) " +
                         "and \"IMAGES\" (about " + Util.Size(reserveMb * 1024 * 1024) + ", for your backups).";
            }

            string details = "DRIVE:  " + d + "\r\n\r\n" +
                "Ventoy will be installed on this drive and everything on it will be permanently erased.\r\n\r\n" + layout;
            using (EraseConfirm dlg = new EraseConfirm("Disk " + d.Number + " will be completely erased.", details))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
            }

            bool gpt = chkGpt.Checked;
            bool secureBoot = chkSecureBoot.Checked;
            StartOp(delegate(Job j)
            {
                j.Begin("Preparing", 0);
                string exe = Ventoy.Ensure(j);
                j.ThrowIfCancelled();
                CheckUnchanged(d, "selected");
                Ventoy.Install(j, exe, d.Number, gpt, secureBoot, reserveMb);
                j.Log("Ventoy installed on disk " + d.Number + ".");

                string root = Ventoy.WaitForLabelled(d.Number, "Ventoy");

                string images = null;
                string partProblem = null;
                if (reserveMb > 0)
                {
                    j.Begin("Creating the IMAGES partition", 0);
                    try
                    {
                        DiskPart.CreateImagesPartition(d.Number);
                        images = Ventoy.WaitForLabelled(d.Number, "IMAGES");
                        j.Log("IMAGES partition created" + (images != null ? " (drive " + images.Substring(0, 2) + ")." : "."));
                    }
                    catch (Exception ex)
                    {
                        partProblem = ex.Message.Split('\r')[0];
                        j.Log("Could not create the IMAGES partition: " + ex.Message);
                    }
                }

                j.OpenPath = root;
                StringBuilder sum = new StringBuilder("The boot-menu drive is ready on disk " + d.Number);
                if (root != null) sum.Append(" - \"Ventoy\" is drive ").Append(root.Substring(0, 2));
                if (images != null) sum.Append(", \"IMAGES\" is drive ").Append(images.Substring(0, 2));
                sum.Append(".\r\n\r\nNext: press \"3. Add backup / restore tool\" to put Rescuezilla on it, and \"2. Add ISO / WIM files...\" for " +
                           "anything else you want in the menu (Windows or Linux installers, for example).");
                if (images != null && RestoreKit.Write(images))
                    sum.Append("\r\n\r\nTo restore Windows images (.wim) from the boot menu, read \"" + RestoreKit.ReadmeName + "\" on the IMAGES drive.");
                if (partProblem != null)
                {
                    j.SummaryIsWarning = true;
                    sum.Append("\r\n\r\nThe IMAGES partition could not be created (" + partProblem + "). The boot menu itself works. Keep backups on " +
                               "another drive, or make a partition in the empty space with Windows Disk Management.");
                }
                if (secureBoot)
                    sum.Append("\r\n\r\nOn a PC with Secure Boot, the very first boot shows a one-time blue \"enroll key\" screen - " +
                               "follow it once and it will not ask again on that PC.");
                j.Summary = sum.ToString();
            });
        }

        private string PickedVentoyRoot()
        {
            DiskInfo picked = cbVt.SelectedItem as DiskInfo;
            if (picked == null) { Info("Pick the boot-menu drive first."); return null; }
            DiskInfo d;
            try { d = Inventory.Find(picked.Number); }
            catch (Exception ex) { Info("Could not read the drive list: " + ex.Message); return null; }
            if (d == null || d.Identity != picked.Identity) { Info("That drive is no longer connected."); RefreshDisks(true); return null; }

            string root = null;
            bool labelled = false;
            foreach (PartInfo p in d.Parts)
            {
                if (p.Letter == '\0') continue;
                string candidate = p.Letter + ":\\";
                if (string.Equals(p.Label, "Ventoy", StringComparison.OrdinalIgnoreCase)) { root = candidate; labelled = true; break; }
                if (root == null) root = candidate;
            }
            if (root == null)
            {
                Info("This drive has no drive letter yet. If you just set it up, unplug the drive and plug it back in.");
                return null;
            }
            if (!labelled)
            {
                if (MessageBox.Show(this, "Drive " + root + " is not labelled \"Ventoy\", so it may not be a boot-menu drive " +
                    "(use step 1 first). Put the files on " + root + " anyway?", "DriveCloner",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return null;
            }
            return root;
        }

        private void StartAddRescue()
        {
            string root = PickedVentoyRoot();
            if (root == null) return;
            string existing = RescueTool.FindExisting(root);
            if (existing != null)
            {
                Info("Rescuezilla is already on this drive (" + Path.GetFileName(existing) + "). Delete that file first if you want a fresh download.");
                return;
            }
            StartOp(delegate(Job j)
            {
                string file = RescueTool.Download(j, root);
                j.Summary = Path.GetFileName(file) + " is now on the boot-menu drive.\r\n\r\n" +
                    "To use it: start a PC from this drive, choose Rescuezilla in the menu, then Backup, Restore or Clone.\r\n\r\n" +
                    "Save backups to the IMAGES partition. Rescuezilla's own backups are compressed and only hold the used part of a drive; " +
                    "it can also work with the exact copies (.vhd / .img) made on the \"Back up a drive\" tab here.";
            });
        }

        private static char RootLetter(string path)
        {
            if (path.Length >= 3 && path[1] == ':' && char.IsLetter(path[0])) return char.ToUpperInvariant(path[0]);
            return '\0';
        }

        private static bool HasLetter(DiskInfo disk, char letter)
        {
            foreach (PartInfo p in disk.Parts)
                if (p.Letter == letter) return true;
            return false;
        }

        private string ImagesRoot()
        {
            foreach (DiskInfo d in allDisks)
                foreach (PartInfo p in d.Parts)
                    if (p.Letter != '\0' && string.Equals(p.Label, "IMAGES", StringComparison.OrdinalIgnoreCase))
                        return p.Letter + ":\\";
            return null;
        }

        private void StartSaveImage(DiskInfo disk, string path, bool verify, bool skipBad)
        {
            char letter = RootLetter(path);
            if (letter != '\0' && HasLetter(disk, letter))
            {
                Info("The backup cannot be saved onto the drive that is being backed up. Choose a place on another drive.");
                return;
            }
            if (!EnsureFolder(path)) return;

            string fileSystem = "";
            long free = -1;
            if (letter != '\0')
            {
                try
                {
                    DriveInfo info = new DriveInfo(letter + ":\\");
                    fileSystem = info.DriveFormat ?? "";
                    free = info.AvailableFreeSpace;
                    if (File.Exists(path)) free += new FileInfo(path).Length;
                }
                catch (Exception) { free = -1; }
            }
            if (string.Equals(fileSystem, "FAT32", StringComparison.OrdinalIgnoreCase) && disk.Size >= 4294967296L)
            {
                Info("Drive " + letter + ": is formatted FAT32, which cannot hold a file bigger than 4 GB. Save the backup to an NTFS or exFAT drive.");
                return;
            }
            if (free >= 0 && free < disk.Size)
            {
                if (!string.Equals(fileSystem, "NTFS", StringComparison.OrdinalIgnoreCase))
                {
                    Info("Not enough room: the backup needs " + Util.Size(disk.Size) + " but drive " + letter + ": has " + Util.Size(free) + " free.\r\n\r\n" +
                         "Choose \"Windows only, much smaller (.wim)\" instead, or save to a bigger drive.");
                    return;
                }
                if (MessageBox.Show(this, "The backup can grow to " + Util.Size(disk.Size) + " but drive " + letter + ": has only " + Util.Size(free) +
                    " free.\r\n\r\nParts of the drive that are completely empty (zeros) take no room in the file, so it may still fit - " +
                    "that is common with SSDs, less so with hard disks. Try anyway?", "DriveCloner",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            }
            if (File.Exists(path))
            {
                if (MessageBox.Show(this, Path.GetFileName(path) + " already exists and will be replaced.", "DriveCloner",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            }

            StartOp(delegate(Job j) { SaveImageWork(j, disk, path, verify, skipBad); });
        }

        private void StartRestoreImage(DiskInfo disk, string path, bool verify)
        {
            if (disk.HostsWindows) { Info("That is the drive Windows is running from - it cannot be the destination."); return; }
            char letter = RootLetter(path);
            if (letter != '\0' && HasLetter(disk, letter))
            {
                Info("The backup file is stored on the drive you are about to erase. Pick a different drive.");
                return;
            }

            if (openedChild != null || openedMount != null)
            {
                Info("A backup is open for copying files. Press \"Close opened backup\" first.");
                return;
            }
            long length;
            bool looksRight;
            try
            {
                length = BackupDataLength(path);
                if (length < 0)
                {
                    Info("This .vhd is not a fixed-size virtual disk (such as the ones DriveCloner makes), or it is open in another " +
                         "program. Only fixed-size .vhd files can be restored here.");
                    return;
                }
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    byte[] first = new byte[512];
                    looksRight = fs.Read(first, 0, 512) == 512 && first[510] == 0x55 && first[511] == 0xAA;
                }
            }
            catch (Exception ex) { Info("Could not open the backup: " + ex.Message); return; }

            if (length > disk.Size)
            {
                Info("The backup (" + Util.Size(length) + ") is bigger than the destination drive (" + Util.Size(disk.Size) +
                     "). Use a drive at least as big as the one the backup was made from.");
                return;
            }
            if (!looksRight)
            {
                if (MessageBox.Show(this, "This file does not look like an exact copy of a whole drive (it has no partition table). " +
                    "Restore it anyway?", "DriveCloner", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }

            string details =
                "BACKUP:  " + path + "  (" + Util.Size(length) + ")\r\n\r\n" +
                "TO:          " + disk + "\r\n\r\n" +
                "Everything on the TO drive - all partitions and files - will be permanently replaced by the contents of the backup.";
            using (EraseConfirm dlg = new EraseConfirm("Disk " + disk.Number + " will be completely erased.", details))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
            }

            StartOp(delegate(Job j) { RestoreImageWork(j, path, disk, verify); });
        }

        private void StartAddImages()
        {
            string root = PickedVentoyRoot();
            if (root == null) return;

            string[] files;
            using (OpenFileDialog ofd = new OpenFileDialog())
            {
                ofd.Title = "Choose the images to put on the multi-boot drive";
                ofd.Filter = "Bootable images (*.iso;*.img;*.wim;*.vhd;*.vhdx;*.efi)|*.iso;*.img;*.wim;*.vhd;*.vhdx;*.efi|All files (*.*)|*.*";
                ofd.Multiselect = true;
                if (ofd.ShowDialog(this) != DialogResult.OK) return;
                files = ofd.FileNames;
            }

            long total = 0;
            List<string> existing = new List<string>();
            foreach (string f in files)
            {
                total += new FileInfo(f).Length;
                if (File.Exists(Path.Combine(root, Path.GetFileName(f)))) existing.Add(Path.GetFileName(f));
            }
            long free = 0;
            try { free = new DriveInfo(root).AvailableFreeSpace; } catch (Exception) { }
            if (free > 0 && total > free && existing.Count == 0)
            {
                Info("Not enough room: the files need " + Util.Size(total) + " but " + root + " has " + Util.Size(free) + " free.");
                return;
            }
            if (existing.Count > 0)
            {
                if (MessageBox.Show(this, "These files are already on the drive and will be replaced:\r\n\r\n" +
                    string.Join("\r\n", existing.ToArray()), "DriveCloner",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            }

            string destRoot = root;
            long grandTotal = total;
            StartOp(delegate(Job j)
            {
                j.Begin("Copying images", grandTotal);
                foreach (string f in files)
                {
                    string name = Path.GetFileName(f);
                    string target = Path.Combine(destRoot, name);
                    j.Phase = "Copying " + name;
                    j.Log("Copying " + name + " (" + Util.Size(new FileInfo(f).Length) + ")...");
                    bool complete = false;
                    try
                    {
                        using (FileIO input = new FileIO(f, false))
                        using (FileIO output = new FileIO(target, true))
                        {
                            CopyEngine.Copy(j, input, output, input.Length, false, false, null);
                        }
                        complete = true;
                    }
                    finally
                    {
                        if (!complete)
                        {
                            try { File.Delete(target); } catch (Exception) { }
                        }
                    }
                }
                bool anyWim = false;
                foreach (string f in files)
                    if (f.EndsWith(".wim", StringComparison.OrdinalIgnoreCase)) anyWim = true;
                string pluginProblem = anyWim ? Ventoy.EnsureWimPlugin(j, destRoot) : null;

                StringBuilder sum = new StringBuilder(files.Length + " file(s) copied to " + destRoot +
                    ". Use \"Safely remove hardware\" before unplugging the drive.");
                if (anyWim)
                    sum.Append("\r\n\r\nAbout .wim files: only WinPE-type ones (such as boot.wim) start from the menu. A Windows installation " +
                               "image (install.wim, or a backup you made) does not start by itself - put it onto a drive with the " +
                               "\"Restore a backup\" tab, or with Restore-WIM.cmd from the boot menu.");
                if (pluginProblem != null)
                {
                    j.SummaryIsWarning = true;
                    sum.Append("\r\n\r\n").Append(pluginProblem);
                }
                j.Summary = sum.ToString();
            });
        }

        private void UseLocalVentoyZip()
        {
            if (job != null && !job.Finished) return;
            using (OpenFileDialog ofd = new OpenFileDialog())
            {
                ofd.Title = "Choose the Ventoy Windows zip (ventoy-x.x.xx-windows.zip)";
                ofd.Filter = "Ventoy zip (*.zip)|*.zip";
                if (ofd.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    Cursor = Cursors.WaitCursor;
                    string exe = Ventoy.Unpack(ofd.FileName);
                    AppendLog("Ventoy unpacked to " + Path.GetDirectoryName(exe) + ". \"Install Ventoy\" will now use it.");
                }
                catch (Exception ex)
                {
                    Info("Could not use that zip: " + ex.Message);
                }
                finally
                {
                    Cursor = Cursors.Default;
                }
            }
        }

        // ---------------------------------------------------------------- running operations

        private void StartOp(Action<Job> work)
        {
            if (job != null && !job.Finished)
            {
                Info("Another operation is still running. Wait for it to finish or press Cancel.");
                return;
            }
            Job j = new Job();
            job = j;
            lastPhase = "";
            speed = 0;
            SetBusy(true);
            Taskbar.State(this, Taskbar.Busy);

            Thread t = new Thread(delegate()
            {
                try { Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED); } catch (Exception) { }
                try
                {
                    work(j);
                }
                catch (OperationCanceledException)
                {
                    j.Cancelled = true;
                }
                catch (Exception ex)
                {
                    j.Error = ex.Message;
                }
                finally
                {
                    try { Native.SetThreadExecutionState(Native.ES_CONTINUOUS); } catch (Exception) { }
                    j.Finished = true;
                }
            });
            t.IsBackground = true;
            t.Start();
            timer.Start();
        }

        private void SetBusy(bool busy)
        {
            foreach (TabPage page in tabs.TabPages)
                foreach (Control c in page.Controls)
                    c.Enabled = !busy;
            btnCancel.Enabled = busy;
            if (!busy)
            {
                nudIsoGb.Enabled = chkImagesPart.Checked;
                UpdateVmMode();
                bar.Style = ProgressBarStyle.Blocks;
                bar.Value = 0;
            }
        }

        private void OnTick()
        {
            Job j = job;
            if (j == null) return;

            bool finished = j.Finished;
            string line;
            while (j.TryTakeLog(out line)) AppendLog(line);

            string phase = j.Phase;
            long total = j.Total, done = j.Done;
            DateTime now = DateTime.UtcNow;
            if (phase != lastPhase)
            {
                lastPhase = phase;
                lastDone = done;
                lastSample = now;
                speed = 0;
            }
            else
            {
                double dt = (now - lastSample).TotalSeconds;
                if (dt >= 1.0)
                {
                    double inst = Math.Max(0, done - lastDone) / dt;
                    speed = speed <= 0 ? inst : speed * 0.7 + inst * 0.3;
                    lastDone = done;
                    lastSample = now;
                }
            }

            btnCancel.Enabled = j.Cancelable && !j.CancelRequested && !finished;

            if (!finished)
            {
                if (total > 0)
                {
                    bar.Style = ProgressBarStyle.Blocks;
                    bar.Value = (int)Math.Max(0, Math.Min(1000, done * 1000 / total));
                    Taskbar.State(this, Taskbar.Normal);
                    Taskbar.Value(this, done, total);
                    string text = phase + ":  " + (done * 100.0 / total).ToString("0.0", CultureInfo.InvariantCulture) + "%";
                    if (j.ShowBytes)
                    {
                        text += "   " + Util.Size(done) + " of " + Util.Size(total);
                        if (speed > 0)
                        {
                            text += "   " + Util.Size((long)speed) + "/s";
                            string eta = Util.Duration((total - done) / speed);
                            if (eta.Length > 0) text += "   about " + eta + " left";
                        }
                    }
                    if (!j.CancelRequested) lblStatus.Text = text;
                    Text = (done * 100 / total) + "% - " + phase + " - " + Title;
                }
                else
                {
                    bar.Style = ProgressBarStyle.Marquee;
                    Taskbar.State(this, Taskbar.Busy);
                    if (!j.CancelRequested) lblStatus.Text = phase + "...";
                }
                return;
            }

            timer.Stop();
            job = null;
            Text = Title;
            SetBusy(false);
            RefreshDisks(true);
            SuggestBackupPath();
            if (j.Opened != null)
            {
                if (j.OpenedIsWim) openedMount = j.Opened; else openedChild = j.Opened;
                btnRsOpen.Text = "Close opened backup";
            }

            bool succeeded = !j.Cancelled && j.Error == null;
            Taskbar.State(this, succeeded || j.Cancelled ? Taskbar.None : Taskbar.Error);
            Taskbar.Flash(this);
            try
            {
                if (succeeded) System.Media.SystemSounds.Asterisk.Play();
                else if (!j.Cancelled) System.Media.SystemSounds.Hand.Play();
            }
            catch (Exception) { }

            bool shutDown = chkShutdown.Checked && j.Opened == null;
            if (chkShutdown.Checked && !succeeded)
                AppendLog("Not shutting down: the job did not finish, so the PC stays on to show what happened.");

            if (j.Cancelled)
            {
                lblStatus.Text = "Cancelled.";
                AppendLog("Cancelled.");
            }
            else if (j.Error != null)
            {
                lblStatus.Text = "Failed.";
                AppendLog("FAILED: " + j.Error);
                MessageBox.Show(this, j.Error, "DriveCloner - failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            else if (shutDown && StartShutdown())
            {
                string summary = j.Summary ?? "Done.";
                lblStatus.Text = "Done - shutting down.";
                AppendLog("DONE: " + summary);
                AppendLog("Shutting the PC down in 60 seconds, as asked.");
                if (MessageBox.Show(this, summary + "\r\n\r\nThe PC shuts down in 60 seconds, as you asked. Press Cancel to keep it on.",
                        "DriveCloner", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) == DialogResult.Cancel)
                {
                    CancelShutdown();
                    chkShutdown.Checked = false;
                    lblStatus.Text = "Done.";
                    AppendLog("Shutdown cancelled.");
                }
            }
            else
            {
                string summary = j.Summary ?? "Done.";
                lblStatus.Text = "Done.";
                AppendLog("DONE: " + summary);
                if (j.OpenPath != null)
                {
                    try { Process.Start("explorer.exe", j.OpenPath); } catch (Exception) { }
                }
                MessageBox.Show(this, summary, "DriveCloner", MessageBoxButtons.OK,
                    j.SummaryIsWarning ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            }
        }

        private bool StartShutdown()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
                    "/s /t 60 /c \"DriveCloner has finished and shuts the PC down, as asked.\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi))
                {
                    p.WaitForExit(10000);
                    return p.ExitCode == 0;
                }
            }
            catch (Exception ex)
            {
                AppendLog("Could not start the shutdown: " + ex.Message);
                return false;
            }
        }

        private void CancelShutdown()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/a");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi)) p.WaitForExit(10000);
            }
            catch (Exception) { }
        }

        private void AppendLog(string line)
        {
            string stamp = line.Length == 0 ? "" : DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  ";
            string text = stamp + line.Replace("\r\n\r\n", "\r\n").Replace("\r\n", "\r\n          ") + "\r\n";
            txtLog.AppendText(text);
            try { File.AppendAllText(LogPath, text); } catch (Exception) { }
        }

        private void Info(string text)
        {
            MessageBox.Show(this, text, "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool admin = false;
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                {
                    admin = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch (Exception) { }

            if (!admin)
            {
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath);
                    psi.UseShellExecute = true;
                    psi.Verb = "runas";
                    Process.Start(psi);
                }
                catch (Exception)
                {
                    MessageBox.Show("DriveCloner needs administrator rights.", "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                return;
            }

            bool first;
            using (Mutex single = new Mutex(true, "DriveCloner-single-instance", out first))
            {
                if (!first)
                {
                    MessageBox.Show("DriveCloner is already open.", "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Application.Run(new MainForm());
            }
        }
    }
}
