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

        // Set by the UI so a background job can ask the user a blocking OK/Cancel question (marshalled to the UI thread).
        // (title, message) -> true = OK, false = Cancel. May be null (e.g. no UI); callers must handle that.
        public Func<string, string, bool> AskYesNo;

        public long BadBytes;
        public long ConsecutiveBad;
        public long MismatchBlocks;
        public long FirstMismatch = -1;

        public long Total { get { return Interlocked.Read(ref total); } }
        public long Done { get { return Interlocked.Read(ref done); } }

        // ---- per-job report (see JobReport): what ran, when, on what, and every logged line ----
        public readonly DateTime Started = DateTime.Now;
        public volatile string FirstPhase = "";
        private readonly List<string> history = new List<string>();
        private readonly List<KeyValuePair<string, string>> notes = new List<KeyValuePair<string, string>>();

        // Records a fact for the job report (source, target, image, hash...). Never put a password here.
        public void Note(string key, string value)
        {
            lock (notes) notes.Add(new KeyValuePair<string, string>(key, value ?? ""));
        }

        public List<KeyValuePair<string, string>> Notes()
        {
            lock (notes) return new List<KeyValuePair<string, string>>(notes);
        }

        public List<string> History()
        {
            lock (history) return new List<string>(history);
        }

        public void Begin(string phase, long newTotal)
        {
            Interlocked.Exchange(ref done, 0);
            Interlocked.Exchange(ref total, newTotal);
            Phase = phase;
            if (FirstPhase.Length == 0 && !string.IsNullOrEmpty(phase)) FirstPhase = phase;
            lock (history) history.Add(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  [" + phase + "]");
        }

        public void Add(long n) { Interlocked.Add(ref done, n); }
        public void SetDone(long n) { Interlocked.Exchange(ref done, n); }

        public void Log(string line)
        {
            log.Enqueue(line);
            lock (history) history.Add(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + line);
        }
        public bool TryTakeLog(out string line) { return log.TryDequeue(out line); }

        // UI-only log (shown on screen but NOT written to the on-disk DriveCloner.log) - for credential material.
        private readonly ConcurrentQueue<string> uiLog = new ConcurrentQueue<string>();
        public void LogUi(string line) { uiLog.Enqueue(line); }
        public bool TryTakeUiLog(out string line) { return uiLog.TryDequeue(out line); }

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
            "setlocal EnableExtensions DisableDelayedExpansion",
            "title Restore a Windows image (.wim) onto this PC",
            "",
            "rem --- find the .wim file(s) sitting next to this script ---",
            "set \"COUNT=0\"",
            "for %%F in (\"%~dp0*.wim\") do call :addwim \"%%~fF\"",
            "if %COUNT%==0 (",
            "  echo No .wim image was found next to this script.",
            "  echo Keep Restore-WIM.cmd in the SAME folder as the .wim file.",
            "  pause & exit /b 1",
            ")",
            "set \"WIM=%WIM_1%\"",
            "if %COUNT%==1 goto havewim",
            "echo More than one image is in this folder:",
            "for /L %%N in (1,1,%COUNT%) do call :showwim %%N",
            "echo.",
            "set \"SEL=\"",
            "set /p SEL=Type the NUMBER of the image to restore (or just Enter to cancel): ",
            "if not defined SEL (echo Cancelled. & pause & exit /b 0)",
            "call :checknum SEL",
            "if defined BAD (echo That is not a number. Nothing was changed. & pause & exit /b 1)",
            "set \"WIM=\"",
            "call set \"WIM=%%WIM_%SEL%%%\"",
            "if not defined WIM (echo There is no image with that number. Nothing was changed. & pause & exit /b 1)",
            ":havewim",
            "echo Image to restore:",
            "echo    \"%WIM%\"",
            "echo.",
            "rem --- a .wim can hold several images (editions, or backups added later): show them and ask which ---",
            "set \"IDX=1\"",
            "dism /English /Get-ImageInfo /ImageFile:\"%WIM%\" | findstr /B /C:\"Index\" /C:\"Name\"",
            "set \"IDXIN=\"",
            "set /p IDXIN=Image number (Index) to restore - just Enter for 1: ",
            "if defined IDXIN call :checknum IDXIN",
            "if defined IDXIN if defined BAD (echo That is not a number. Nothing was changed. & pause & exit /b 1)",
            "if defined IDXIN set \"IDX=%IDXIN%\"",
            "echo.",
            "",
            "rem --- which disk holds this script + image? It must never be the one that gets erased ---",
            "set \"DPS=%TEMP%\\dc_restore.txt\"",
            "set \"SRCDISK=\"",
            "set \"SRCDRV=%~d0\"",
            "if not \"%SRCDRV:~1,1%\"==\":\" goto nosrc",
            "> \"%DPS%\" echo select volume %SRCDRV:~0,1%",
            ">>\"%DPS%\" echo detail volume",
            "for /f \"tokens=1,2,3\" %%A in ('diskpart /s \"%DPS%\" 2^>nul ^| findstr /R /C:\"^[ *]*Disk [0-9]\"') do call :srcdisk \"%%A\" \"%%B\" \"%%C\"",
            ":nosrc",
            "",
            "echo ========================= DISKS IN THIS PC =========================",
            "echo list disk | diskpart",
            "echo ====================================================================",
            "if defined SRCDISK echo (This script and the image are on disk %SRCDISK% - that one cannot be chosen.)",
            "if not defined SRCDISK echo NOTE: could not work out which disk holds the image - do NOT pick the drive this script is on.",
            "echo.",
            "echo WARNING: the disk you choose will be COMPLETELY ERASED.",
            "set \"DISKNUM=\"",
            "set /p DISKNUM=Type the DISK NUMBER to restore onto (or just Enter to cancel): ",
            "if not defined DISKNUM (echo Cancelled. & pause & exit /b 0)",
            "call :checknum DISKNUM",
            "if defined BAD (echo That is not a disk number. Nothing was changed. & pause & exit /b 1)",
            ":stripzero",
            "if \"%DISKNUM%\"==\"0\" goto stripped",
            "if not \"%DISKNUM:~0,1%\"==\"0\" goto stripped",
            "set \"DISKNUM=%DISKNUM:~1%\"",
            "goto stripzero",
            ":stripped",
            "if defined SRCDISK if \"%DISKNUM%\"==\"%SRCDISK%\" (",
            "  echo Disk %DISKNUM% holds this script and the image - erasing it would destroy the image.",
            "  echo Nothing was changed. Pick the PC's internal disk instead.",
            "  pause & exit /b 1",
            ")",
            "echo.",
            "echo About to ERASE disk %DISKNUM% and write Windows onto it.",
            "set \"OK=\"",
            "set /p OK=Type  YES  to continue: ",
            "setlocal EnableDelayedExpansion",
            "set \"GO=\"",
            "if /I \"!OK!\"==\"YES\" set \"GO=1\"",
            "endlocal & set \"GO=%GO%\"",
            "if not defined GO (echo Cancelled. & pause & exit /b 0)",
            "",
            "rem --- two drive letters that are really free (checked BEFORE anything is erased) ---",
            "set \"SL=\"",
            "set \"WL=\"",
            "for %%L in (S W T U V R Q P O N M L K J) do call :pick %%L",
            "if not defined WL (echo Could not find two free drive letters. Nothing was changed. & pause & exit /b 1)",
            "",
            "> \"%DPS%\" echo select disk %DISKNUM%",
            ">>\"%DPS%\" echo clean",
            ">>\"%DPS%\" echo convert gpt",
            ">>\"%DPS%\" echo create partition efi size=260",
            ">>\"%DPS%\" echo format quick fs=fat32 label=System",
            ">>\"%DPS%\" echo assign letter=%SL%",
            ">>\"%DPS%\" echo create partition msr size=16",
            ">>\"%DPS%\" echo create partition primary",
            ">>\"%DPS%\" echo format quick fs=ntfs label=Windows",
            ">>\"%DPS%\" echo assign letter=%WL%",
            "echo.",
            "echo Preparing disk %DISKNUM% (UEFI / GPT) ...",
            "diskpart /s \"%DPS%\" || (echo diskpart failed. & pause & exit /b 1)",
            "",
            "echo.",
            "echo Applying the image to %WL%: - this can take a while ...",
            "dism /Apply-Image /ImageFile:\"%WIM%\" /Index:%IDX% /ApplyDir:%WL%:\\ || (echo DISM failed. & pause & exit /b 1)",
            "",
            "echo Writing UEFI boot files ...",
            "bcdboot %WL%:\\Windows /s %SL%: /f UEFI || (echo bcdboot failed. & pause & exit /b 1)",
            "",
            "echo.",
            "echo ====================================================================",
            "echo  DONE. Windows was restored onto disk %DISKNUM%.",
            "echo  Remove this drive and restart - the PC boots the new Windows.",
            "echo  (If the image was sysprepped, the first boot runs Windows setup.)",
            "echo ====================================================================",
            "pause",
            "exit /b 0",
            "",
            "rem ======================= helpers =======================",
            ":addwim",
            "set /a COUNT+=1",
            "set \"WIM_%COUNT%=%~1\"",
            "exit /b 0",
            "",
            ":showwim",
            "call set \"ONE=%%WIM_%1%%\"",
            "for %%I in (\"%ONE%\") do echo    %1.  \"%%~nxI\"",
            "exit /b 0",
            "",
            "rem sets BAD when the named variable is not made of digits only (safe for any typed text)",
            ":checknum",
            "setlocal EnableDelayedExpansion",
            "set \"V=!%~1!\"",
            "set \"BAD=\"",
            "if not defined V set \"BAD=1\"",
            "for /f \"delims=0123456789\" %%A in (\"!V!\") do set \"BAD=1\"",
            "endlocal & set \"BAD=%BAD%\"",
            "exit /b 0",
            "",
            "rem diskpart prints the volume's disk as \"* Disk 1 ...\" or \"  Disk 1 ...\"",
            ":srcdisk",
            "if \"%~1\"==\"*\" (set \"SRCDISK=%~3\") else set \"SRCDISK=%~2\"",
            "exit /b 0",
            "",
            "rem takes the first free letter for the System partition and the second for Windows",
            ":pick",
            "if defined WL exit /b 0",
            "if exist %1:\\ exit /b 0",
            "fsutil fsinfo drives 2>nul | find /I \"%1:\" >nul && exit /b 0",
            "if not defined SL (set \"SL=%1\") else set \"WL=%1\"",
            "exit /b 0"
        };

        private static readonly string[] Readme =
        {
            "HOW TO PUT THIS WINDOWS IMAGE (.WIM) ONTO A PC",
            "==============================================",
            "",
            "This folder has:",
            "   *.wim            - the captured Windows image",
            "   Restore-WIM.cmd  - a script that writes it onto a PC's disk",
            "",
            "EASIEST - from inside Windows:",
            "   Open DriveCloner -> \"Restore a backup\" tab -> pick this .wim and the target",
            "   drive. (Do NOT restore onto the drive Windows is currently running from.)",
            "",
            "FROM THE RESCUE / BOOT-MENU DRIVE (to rewrite a PC's main disk):",
            "   1. Copy this whole folder (the .wim AND Restore-WIM.cmd) onto your DriveCloner",
            "      rescue / Ventoy USB.",
            "   2. Boot the target PC from that USB (one-time boot menu -> the USB, UEFI mode).",
            "   3. When DriveCloner (WinPE) opens, close it to get a command prompt.",
            "   4. Change to this folder, e.g.:   D:   then   cd \\Backups",
            "   5. Run:   Restore-WIM.cmd",
            "   6. It lists the disks - type the DISK NUMBER to restore onto (IT WILL BE",
            "      ERASED), type YES to confirm, and wait.",
            "   7. Remove the USB and restart - the PC boots the restored Windows.",
            "",
            "NOTES:",
            "   - This writes a UEFI / GPT layout (almost all modern PCs). Set the PC to UEFI",
            "     mode (not Legacy/CSM) in its BIOS.",
            "   - If the image was sysprepped / generalized, the first boot runs Windows setup",
            "     (OOBE) and configures itself for the new hardware.",
            "   - If the folder holds several .wim files, or a .wim holds several images, the script",
            "     lists them and asks which one to restore (Enter = image 1).",
            "   - It refuses to erase the disk that this script and the image are on, and makes the",
            "     restored disk bootable with bcdboot."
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

        // Current CPU usage percent of a running VM (from the host - no sign-in needed), or -1 if it can't be read.
        public static int CpuUsage(string vm)
        {
            try
            {
                string s = Ps.Must("(Get-VM -Name " + Ps.Q(vm) + ").CPUUsage", null, 30000, "").Trim();
                int c;
                return int.TryParse(s, out c) ? c : -1;
            }
            catch (Exception) { return -1; }
        }

        public static string BootDiskPath(string vm)
        {
            string raw = Ps.Must("$d = Get-VMHardDiskDrive -VMName " + Ps.Q(vm) + " | Sort-Object ControllerType, ControllerNumber, ControllerLocation | " +
                           "Select-Object -First 1\r\nif ($d) { $d.Path }", null, 60000, "Could not find the disk of VM " + vm + ".").Trim();
            // Defensive: ignore any stray progress/CLIXML noise and return the line that is an actual disk path.
            foreach (string line in raw.Replace("\r", "").Split('\n'))
            {
                string t = line.Trim();
                if (t.Length > 3 && (t[1] == ':' || t.StartsWith("\\\\", StringComparison.Ordinal)) &&
                    (t.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase) || t.EndsWith(".avhdx", StringComparison.OrdinalIgnoreCase) ||
                     t.EndsWith(".vhd", StringComparison.OrdinalIgnoreCase)))
                    return t;
            }
            return "";   // no virtual-disk path in the output (no disk, a pass-through disk, or only noise) - never hand back raw text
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

        public static void Start(string vm)
        {
            Ps.Must("if ((Get-VM -Name " + Ps.Q(vm) + ").State -ne 'Running') { Start-VM -Name " + Ps.Q(vm) + " }",
                    null, 120000, "Could not start VM " + vm + ".");
        }

        public static void Stop(string vm)
        {
            Ps.Must("Stop-VM -Name " + Ps.Q(vm) + " -TurnOff -Force -ErrorAction SilentlyContinue", null, 120000,
                    "Could not turn off VM " + vm + ".");
        }

        // Looks inside the VM for the usual reasons Sysprep fails, BEFORE running it: Store apps installed for one user
        // only (not provisioned for all users) and a pending restart. Returns one line per finding; empty = nothing found
        // or the check itself could not run (it never blocks Sysprep).
        public static List<string> SysprepPrecheck(string vm, string user, string password)
        {
            List<string> found = new List<string>();
            try
            {
                string text = Ps.Must(string.Format(Cred, Ps.Q(user)) +
                    "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock {\r\n" +
                    "  $ErrorActionPreference = 'SilentlyContinue'\r\n" +
                    "  $prov = @(Get-AppxProvisionedPackage -Online | ForEach-Object { $_.DisplayName })\r\n" +
                    "  Get-AppxPackage -AllUsers | Where-Object { -not $_.IsFramework -and $_.SignatureKind -ne 'System' -and -not $_.NonRemovable -and ($prov -notcontains $_.Name) } |\r\n" +
                    "    Select-Object -ExpandProperty Name -Unique | ForEach-Object { 'DCFIND APPX ' + $_ }\r\n" +
                    "  if (Test-Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Component Based Servicing\\RebootPending') { 'DCFIND PENDING a Windows servicing restart is pending' }\r\n" +
                    "  if (Test-Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\WindowsUpdate\\Auto Update\\RebootRequired') { 'DCFIND PENDING a Windows Update restart is pending' }\r\n" +
                    "  if (Get-BitLockerVolume | Where-Object { $_.VolumeType -eq 'OperatingSystem' -and $_.ProtectionStatus -eq 'On' }) { 'DCFIND BITLOCKER the Windows drive is BitLocker-protected (Sysprep refuses to run)' }\r\n" +
                    "}\r\n", password, 180000, "Could not check VM " + vm + " before Sysprep.");
                foreach (string raw in text.Replace("\r", "").Split('\n'))
                {
                    int i = raw.IndexOf("DCFIND ", StringComparison.Ordinal);
                    if (i >= 0) found.Add(raw.Substring(i + 7).Trim());
                }
            }
            catch (Exception) { }
            return found;
        }

        // Removes the per-user Store apps that block Sysprep (installed for a user but not provisioned for all users).
        // Provisioning them to keep them is not reliable - Windows refuses it (0x8051100f) and a failed attempt leaves
        // the AppX state corrupted (Sysprep then dies with 0x800703fa), so removal is the supported fix (it is what
        // Microsoft's own Sysprep guidance says). Removes the package for every user AND any provisioned copy, then
        // verifies it is gone. Returns one line per app ("OK <name>" removed / "FAILED <name> : why").
        public static List<string> RemoveBlockingAppx(string vm, string user, string password, List<string> names)
        {
            List<string> outList = new List<string>();
            if (names == null || names.Count == 0) return outList;
            StringBuilder arr = new StringBuilder();
            foreach (string n in names) { if (arr.Length > 0) arr.Append(','); arr.Append("'").Append(n.Replace("'", "''")).Append("'"); }
            try
            {
                string text = Ps.Must(string.Format(Cred, Ps.Q(user)) +
                    "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock {\r\n" +
                    "  $ErrorActionPreference='SilentlyContinue'\r\n" +
                    "  $names = @(" + arr + ")\r\n" +
                    "  foreach ($n in $names) {\r\n" +
                    "    Get-AppxPackage -AllUsers -Name $n | ForEach-Object { Remove-AppxPackage -Package $_.PackageFullName -AllUsers -ErrorAction SilentlyContinue }\r\n" +
                    "    Get-AppxProvisionedPackage -Online | Where-Object { $_.DisplayName -eq $n } | ForEach-Object { Remove-AppxProvisionedPackage -Online -PackageName $_.PackageName -ErrorAction SilentlyContinue }\r\n" +
                    "    if (Get-AppxPackage -AllUsers -Name $n) { 'DCRM FAILED ' + $n + ' : could not be removed' } else { 'DCRM OK ' + $n }\r\n" +
                    "  }\r\n" +
                    "}\r\n", password, 420000, "Could not remove the blocking apps in VM " + vm + ".");
                foreach (string raw in text.Replace("\r", "").Split('\n'))
                {
                    int i = raw.IndexOf("DCRM ", StringComparison.Ordinal);
                    if (i >= 0) outList.Add(raw.Substring(i + 5).Trim());
                }
            }
            catch (Exception ex) { outList.Add("FAILED : " + ex.Message.Split('\r', '\n')[0]); }
            return outList;
        }

        // KEEP the Sysprep-blocking apps instead of removing them: provisions each one for ALL users (current and future)
        // from its installed folder, so Sysprep no longer sees "installed for a user but not provisioned". Merely
        // installing it for every existing user would NOT help - Sysprep needs it provisioned. Best effort: Windows
        // refuses some packages (e.g. 0x8051100f, missing dependencies or license), so each one is verified afterwards.
        // Returns one line per app ("OK <name>" provisioned / "FAILED <name> : why"); the caller removes the failures.
        public static List<string> ProvisionBlockingAppx(string vm, string user, string password, List<string> names)
        {
            List<string> outList = new List<string>();
            if (names == null || names.Count == 0) return outList;
            StringBuilder arr = new StringBuilder();
            foreach (string n in names) { if (arr.Length > 0) arr.Append(','); arr.Append("'").Append(n.Replace("'", "''")).Append("'"); }
            try
            {
                string text = Ps.Must(string.Format(Cred, Ps.Q(user)) +
                    "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock {\r\n" +
                    "  $names = @(" + arr + ")\r\n" +
                    "  foreach ($n in $names) {\r\n" +
                    "    $p = Get-AppxPackage -AllUsers -Name $n -ErrorAction SilentlyContinue | Sort-Object Version -Descending | Select-Object -First 1\r\n" +
                    "    if (-not $p -or -not $p.InstallLocation) { 'DCPROV FAILED ' + $n + ' : not installed / no install folder'; continue }\r\n" +
                    "    try { Add-AppxProvisionedPackage -Online -FolderPath $p.InstallLocation -SkipLicense -ErrorAction Stop | Out-Null }\r\n" +
                    "    catch { 'DCPROV FAILED ' + $n + ' : ' + $_.Exception.Message.Split([char]10)[0].Trim(); continue }\r\n" +
                    "    if (Get-AppxProvisionedPackage -Online | Where-Object { $_.DisplayName -eq $n }) { 'DCPROV OK ' + $n }\r\n" +
                    "    else { 'DCPROV FAILED ' + $n + ' : Windows did not keep it provisioned' }\r\n" +
                    "  }\r\n" +
                    "}\r\n", password, 600000, "Could not provision the blocking apps in VM " + vm + ".");
                foreach (string raw in text.Replace("\r", "").Split('\n'))
                {
                    int i = raw.IndexOf("DCPROV ", StringComparison.Ordinal);
                    if (i >= 0) outList.Add(raw.Substring(i + 7).Trim());
                }
            }
            catch (Exception ex) { outList.Add("FAILED : " + ex.Message.Split('\r', '\n')[0]); }
            return outList;
        }

        public static void StartSysprep(string vm, string user, string password, bool quiet)
        {
            // /quiet hides Sysprep's window (and its error dialog) - good for an automated run, but a failure is then
            // invisible inside the VM. Unticking it lets Sysprep show its window and any error on the VM's console.
            string args = quiet
                ? "'/generalize','/oobe','/shutdown','/quiet'"
                : "'/generalize','/oobe','/shutdown'";
            Ps.Must(string.Format(Cred, Ps.Q(user)) +
                "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock {\r\n" +
                "  $exe = Join-Path $env:WINDIR 'System32\\Sysprep\\sysprep.exe'\r\n" +
                "  if (Get-Process sysprep -ErrorAction SilentlyContinue) { throw 'Sysprep is already open in the VM - close it there first.' }\r\n" +
                "  Start-Process -FilePath $exe -ArgumentList " + args + "\r\n" +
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

        // Reads the live Windows deployment state (ImageState) inside the RUNNING VM, so the caller can tell whether it is
        // ALREADY Sysprepped (generalized) before trying to Sysprep it again. ImageState is the reliable signal (the same
        // one ReadSysprep uses offline): "IMAGE_STATE_COMPLETE" = a normal/specialized install, anything containing
        // "GENERALIZE" = already generalized. Returns the raw ImageState string, or null if it could not be read.
        public static string LiveImageState(string vm, string user, string password)
        {
            StringBuilder output = new StringBuilder();
            try
            {
                int code = Ps.Run(string.Format(Cred, Ps.Q(user)) +
                    "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock {\r\n" +
                    "  $p = 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Setup\\State'\r\n" +
                    "  $v = (Get-ItemProperty -Path $p -Name ImageState -ErrorAction SilentlyContinue).ImageState\r\n" +
                    "  if ($v) { 'DCIMG ' + $v }\r\n" +
                    "}\r\n", password, 60000, output);
                if (code != 0) return null;
            }
            catch (Exception) { return null; }
            string text; lock (output) text = output.ToString();
            foreach (string raw in text.Replace("\r", "").Split('\n'))
            {
                int i = raw.IndexOf("DCIMG ", StringComparison.Ordinal);
                if (i >= 0) return raw.Substring(i + 6).Trim();
            }
            return null;
        }

        // Clears a stale "already generalized" marker INSIDE the running VM so Sysprep can run again: resets ImageState
        // to IMAGE_STATE_COMPLETE and GeneralizationState/CleanupState to their ready values (7 / 2), and deletes
        // Sysprep_succeeded.tag. Deleting the .tag alone does NOT unblock a re-run - ImageState is what Sysprep checks -
        // so all four are reset together. Use only when the reported generalized state is wrong/stale. Returns a status
        // line (never throws - a failure is reported to the log so the caller can still proceed).
        public static string ClearSysprepMarker(string vm, string user, string password)
        {
            try
            {
                string text = Ps.Must(string.Format(Cred, Ps.Q(user)) +
                    "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock {\r\n" +
                    "  $ErrorActionPreference='SilentlyContinue'\r\n" +
                    "  Set-ItemProperty -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Setup\\State' -Name ImageState -Value 'IMAGE_STATE_COMPLETE'\r\n" +
                    "  Set-ItemProperty -Path 'HKLM:\\SYSTEM\\Setup\\Status\\SysprepStatus' -Name GeneralizationState -Value 7 -Type DWord\r\n" +
                    "  Set-ItemProperty -Path 'HKLM:\\SYSTEM\\Setup\\Status\\SysprepStatus' -Name CleanupState -Value 2 -Type DWord\r\n" +
                    "  $tag = Join-Path $env:WINDIR 'System32\\Sysprep\\Sysprep_succeeded.tag'\r\n" +
                    "  if (Test-Path $tag) { Remove-Item $tag -Force }\r\n" +
                    "  $now = (Get-ItemProperty -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Setup\\State' -Name ImageState).ImageState\r\n" +
                    "  'DCCLR ImageState is now ' + $now\r\n" +
                    "}\r\n", password, 120000, "Could not clear the Sysprep marker in VM " + vm + ".");
                foreach (string raw in text.Replace("\r", "").Split('\n'))
                {
                    int i = raw.IndexOf("DCCLR ", StringComparison.Ordinal);
                    if (i >= 0) return "Marker cleared - " + raw.Substring(i + 6).Trim();
                }
                return "Marker cleared.";
            }
            catch (Exception ex) { return "WARNING: could not clear the marker (" + ex.Message.Split('\r', '\n')[0] + ") - Sysprep may refuse to run."; }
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
    //  New Modules: UserAccountExtractor, UtilmanRecoveryManager, OfflineSamInspector, OfflineSamHashExtractor
    // ------------------------------------------------------------------------------------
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
    internal sealed class NetworkShareForm : Form
    {
        private readonly TextBox txtUnc = new TextBox();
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
            ClientSize = new Size(480, 250);

            Label l1 = new Label(); l1.Text = "Network folder  (\\\\server-or-IP\\share):"; l1.SetBounds(14, 12, 452, 18);
            txtUnc.SetBounds(14, 32, 452, 23); txtUnc.Text = "\\\\";

            Label l2 = new Label(); l2.Text = "User:"; l2.SetBounds(14, 66, 44, 18);
            txtUser.SetBounds(60, 63, 180, 23);
            Label l3 = new Label(); l3.Text = "Password:"; l3.SetBounds(256, 66, 64, 18);
            txtPass.SetBounds(322, 63, 144, 23); txtPass.UseSystemPasswordChar = true;

            Label l4 = new Label(); l4.Text = "File name:"; l4.SetBounds(14, 100, 64, 18);
            txtFile.SetBounds(80, 97, 386, 23); txtFile.Text = string.IsNullOrEmpty(suggestedFile) ? "pc-backup.wim" : suggestedFile;
            l4.Visible = !forRestore; txtFile.Visible = !forRestore;   // restore browses for the file instead

            Button btnTest = new Button(); btnTest.Text = "Test connection"; btnTest.SetBounds(14, 134, 140, 28);
            btnTest.Click += delegate { Test(); };

            status.SetBounds(14, 170, 452, 40); status.ForeColor = SystemColors.GrayText;
            status.Text = forRestore
                ? "Enter the share and credentials, then Test. Next you'll pick the backup file on it. Tip: use the IP address."
                : "Enter the share and credentials, then Test. Tip: use the IP address; use WIM for the backup.";

            Button ok = new Button(); ok.Text = forRestore ? "Connect && pick file" : "Use this share"; ok.SetBounds(238, 214, 140, 30); ok.DialogResult = DialogResult.OK;
            Button cancel = new Button(); cancel.Text = "Cancel"; cancel.SetBounds(386, 214, 80, 30); cancel.DialogResult = DialogResult.Cancel;
            ok.Click += delegate { if (!Commit()) { DialogResult = DialogResult.None; } };
            cancel.Click += delegate { Unmap(); };

            Controls.AddRange(new Control[] { l1, txtUnc, l2, txtUser, l3, txtPass, l4, txtFile, btnTest, status, ok, cancel });
            AcceptButton = btnTest; CancelButton = cancel;
            FormClosed += delegate { if (DialogResult != DialogResult.OK) Unmap(); };

            try   // pre-fill the last share/user (never the password)
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software\\DriveCloner"))
                    if (k != null)
                    {
                        string s = k.GetValue("LastShare") as string; if (!string.IsNullOrEmpty(s)) txtUnc.Text = s;
                        string u = k.GetValue("LastUser") as string; if (!string.IsNullOrEmpty(u)) txtUser.Text = u;
                    }
            }
            catch (Exception) { }
        }

        private void SaveShare()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey("Software\\DriveCloner"))
                {
                    k.SetValue("LastShare", txtUnc.Text.Trim());
                    k.SetValue("LastUser", txtUser.Text.Trim());
                }
            }
            catch (Exception) { }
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
            string unc = txtUnc.Text.Trim();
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
                throw new IOException((tail.Length > 0 ? tail : "net use failed (code " + rc + ").") + NetUseHint(outText));
            }
            mappedLetter = L.ToString();
            return mappedLetter;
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
                status.ForeColor = Color.DarkGreen;
                status.Text = "Connected OK (mapped " + L + ":)." + (free >= 0 ? " Free space there: " + Util.Size(free) + "." : "");
            }
            catch (Exception ex)
            {
                status.ForeColor = Color.Firebrick;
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
                    if (string.IsNullOrEmpty(file)) { status.ForeColor = Color.Firebrick; status.Text = "Enter a file name."; return false; }
                    ResultPath = mappedLetter + ":\\" + file;
                }
                SaveShare();
                return true;
            }
            catch (Exception ex)
            {
                status.ForeColor = Color.Firebrick;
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
        private readonly ComboBox cbo = new ComboBox();
        private readonly TextBox txtPw = new TextBox();
        private readonly Label status = new Label();
        private readonly Button connect = new Button();
        private readonly Button rescan = new Button();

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
            CheckBox show = new CheckBox(); show.Text = "Show password"; show.SetBounds(86, 78, 140, 20);
            show.CheckedChanged += delegate { txtPw.UseSystemPasswordChar = !show.Checked; };
            status.SetBounds(12, 104, 424, 88); status.ForeColor = SystemColors.GrayText;   // room for multi-part errors
            connect.Text = "Connect"; connect.SetBounds(266, 200, 84, 30); connect.Click += delegate { StartConnect(); };
            Button close = new Button(); close.Text = "Close"; close.DialogResult = DialogResult.Cancel; close.SetBounds(356, 200, 80, 30);
            CancelButton = close;
            Controls.AddRange(new Control[] { l1, cbo, rescan, l2, txtPw, show, status, connect, close });
            Shown += delegate { StartScan(); };
        }

        private void Busy(bool b) { connect.Enabled = !b; rescan.Enabled = !b; }

        private void StartScan()
        {
            Busy(true);
            status.ForeColor = SystemColors.GrayText; status.Text = "Scanning for networks...";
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
                            if (nets.Count == 0) { status.ForeColor = Color.Firebrick; status.Text = err; }
                            else { status.ForeColor = SystemColors.GrayText; status.Text = nets.Count + " network(s) found. Pick one, type the password, Connect."; }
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
            if (ssid.Length == 0) { status.ForeColor = Color.Firebrick; status.Text = "Pick or type a network name first."; return; }
            string pw = txtPw.Text;
            Busy(true);
            status.ForeColor = SystemColors.GrayText; status.Text = "Connecting to \"" + ssid + "\"...";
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
                            if (ok) { status.ForeColor = Color.Green; status.Text = "Connected to \"" + ssid + "\". You can close this and use the network."; }
                            else { status.ForeColor = Color.Firebrick; status.Text = string.IsNullOrEmpty(err) ? "Could not connect." : err; }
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
    internal static class WinPeBuilder
    {
        private static readonly string[] Packages = { "WMI", "NetFx", "Scripting", "PowerShell", "StorageWMI", "DismCmdlets" };
        // BitLocker in the rescue environment: EnhancedStorage first, then SecureStartup (which needs WMI, added above).
        // RNDIS = phone USB tethering (Microsoft's own package, always the same build as the WinPE, so it always loads).
        private static readonly string[] OptionalPackages = { "EnhancedStorage", "SecureStartup", "RNDIS" };

        private static string Pf86 { get { return Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? @"C:\Program Files (x86)"; } }
        private static string Kit { get { return Path.Combine(Pf86, @"Windows Kits\10\Assessment and Deployment Kit"); } }
        private static string DT { get { return Path.Combine(Kit, "Deployment Tools"); } }
        private static string OCS { get { return Path.Combine(Kit, @"Windows Preinstallation Environment\amd64\WinPE_OCs"); } }
        private static string AdkDism { get { return Path.Combine(DT, @"amd64\DISM\dism.exe"); } }
        private static string SetEnv { get { return Path.Combine(DT, "DandISetEnv.bat"); } }

        public static bool AdkReady { get { return File.Exists(AdkDism) && File.Exists(Path.Combine(OCS, "WinPE-NetFx.cab")); } }

        // True when running inside WinPE (the rescue USB), where auto-loading the host's drivers is wanted.
        public static bool IsWinPe()
        {
            try { using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\MiniNT")) return k != null; }
            catch (Exception) { return false; }
        }

        private static void Tool(Job job, string exe, string args, string what)
        {
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(exe, args, job, null, o);
            if (rc != 0) throw new IOException(what + " failed (exit " + rc + "): " + Proc.Tail(o, 6));
        }

        // Runs an ADK command (copype / MakeWinPEMedia) after DandISetEnv.bat has set up its environment.
        private static void ViaEnv(Job job, string commandLine, string what)
        {
            string line = "/c call \"" + SetEnv + "\" >nul && " + commandLine;
            Tool(job, Path.Combine(Environment.SystemDirectory, "cmd.exe"), line, what);
        }

        private static void EnsureAdk(Job job, string workDir)
        {
            if (AdkReady) return;
            Directory.CreateDirectory(workDir);
            job.Log("The Windows ADK is required to build WinPE and was not found. Downloading and installing it (this is large)...");

            if (!File.Exists(AdkDism))
            {
                string setup = Path.Combine(workDir, "adksetup.exe");
                Download(job, "https://go.microsoft.com/fwlink/?linkid=2271337", setup, "Windows ADK (Deployment Tools)");
                Tool(job, setup, "/quiet /norestart /features OptionId.DeploymentTools", "ADK Deployment Tools install");
            }
            if (!File.Exists(Path.Combine(OCS, "WinPE-NetFx.cab")))
            {
                string setup = Path.Combine(workDir, "adkwinpesetup.exe");
                Download(job, "https://go.microsoft.com/fwlink/?linkid=2271338", setup, "Windows PE add-on");
                Tool(job, setup, "/quiet /norestart /features OptionId.WindowsPreinstallationEnvironment", "WinPE add-on install");
            }
            if (!AdkReady)
                throw new IOException("The Windows ADK + WinPE add-on could not be installed automatically. Install them from " +
                                      "Microsoft's site (ADK with Deployment Tools, plus the Windows PE add-on), then try again.");
        }

        private static void Download(Job job, string url, string dest, string what)
        {
            job.Log("Downloading " + what + "...");
            using (System.Net.WebClient wc = new System.Net.WebClient())
                wc.DownloadFile(url, dest);
            if (!File.Exists(dest)) throw new IOException("Could not download " + what + ".");
        }

        // Builds the ISO. driversDir may be null/empty. Returns the ISO path.
        public static void Build(Job job, string appExe, string driversDir, string outIso, string workRoot, bool wifi)
        {
            if (!File.Exists(appExe)) throw new FileNotFoundException("DriveCloner.exe was not found at " + appExe);
            string work = Path.Combine(workRoot, "DriveClonerPE");
            EnsureAdk(job, work);

            string pe = Path.Combine(work, "pe");
            string mnt = Path.Combine(work, "mount");

            // A previous interrupted build can leave boot.wim mounted (by copype or by Mount-Image), which then makes
            // THIS build fail with "still mounted" / "already mounted for read/write". Clear any orphaned WIM mounts
            // first so a retry self-heals, then the stale working folders can actually be deleted.
            try { job.Log("Clearing any leftover WinPE mounts (cleanup-mountpoints)..."); StringBuilder oc = new StringBuilder(); Proc.Run(AdkDism, "/Cleanup-Mountpoints", job, null, oc); } catch (Exception) { }

            try { if (Directory.Exists(pe)) Directory.Delete(pe, true); } catch (Exception) { }
            try { if (Directory.Exists(mnt)) Directory.Delete(mnt, true); } catch (Exception) { }
            Directory.CreateDirectory(mnt);

            job.Log("Creating the WinPE working copy (copype)...");
            ViaEnv(job, "copype amd64 \"" + pe + "\"", "copype");

            string boot = Path.Combine(pe, @"media\sources\boot.wim");
            job.Log("Mounting boot.wim...");
            Tool(job, AdkDism, "/Mount-Image /ImageFile:\"" + boot + "\" /Index:1 /MountDir:\"" + mnt + "\"", "Mount-Image");

            foreach (string p in Packages)
            {
                job.Log("Adding WinPE-" + p + "...");
                Tool(job, AdkDism, "/Image:\"" + mnt + "\" /Add-Package /PackagePath:\"" + Path.Combine(OCS, "WinPE-" + p + ".cab") + "\"", "Add-Package " + p);
                string lang = Path.Combine(OCS, "en-us", "WinPE-" + p + "_en-us.cab");
                if (File.Exists(lang))
                    Tool(job, AdkDism, "/Image:\"" + mnt + "\" /Add-Package /PackagePath:\"" + lang + "\"", "Add-Package " + p + " en-us");
            }

            // Optional: BitLocker support (manage-bde) so an encrypted disk can be unlocked in the rescue environment.
            // Not fatal when a package is missing from this ADK or refuses to install.
            foreach (string p in OptionalPackages)
            {
                try
                {
                    string cab = Path.Combine(OCS, "WinPE-" + p + ".cab");
                    if (!File.Exists(cab)) { job.Log("Optional WinPE-" + p + " is not in this ADK - skipped."); continue; }
                    job.Log("Adding WinPE-" + p + (p == "RNDIS" ? " (phone USB tethering)..." : " (BitLocker support)..."));
                    Tool(job, AdkDism, "/Image:\"" + mnt + "\" /Add-Package /PackagePath:\"" + cab + "\"", "Add-Package " + p);
                    string lang = Path.Combine(OCS, "en-us", "WinPE-" + p + "_en-us.cab");
                    if (File.Exists(lang))
                        Tool(job, AdkDism, "/Image:\"" + mnt + "\" /Add-Package /PackagePath:\"" + lang + "\"", "Add-Package " + p + " en-us");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { job.Log("Optional WinPE-" + p + " could not be added (continuing without it): " + ex.Message.Split('\r')[0]); }
            }

            Tool(job, AdkDism, "/Image:\"" + mnt + "\" /Set-ScratchSpace:512", "Set-ScratchSpace");

            if (!string.IsNullOrEmpty(driversDir) && Directory.Exists(driversDir) &&
                Directory.GetFiles(driversDir, "*.inf", SearchOption.AllDirectories).Length > 0)
            {
                job.Log("Injecting drivers from " + driversDir + "...");
                StringBuilder o = new StringBuilder();
                Proc.Run(AdkDism, "/Image:\"" + mnt + "\" /Add-Driver /Driver:\"" + driversDir + "\" /Recurse /ForceUnsigned", job, null, o);
            }

            // Bundled NIC drivers ("net-drivers" next to DriveCloner.exe): injected so wpeinit brings the wired line up at
            // boot on any PC whose card they cover, and copied in as-is for the app's runtime fallback (drvload).
            string netDrv = null;
            foreach (string name in new string[] { "net-drivers", "netdrivers" })
            {
                string d = Path.Combine(Path.GetDirectoryName(appExe) ?? ".", name);
                if (Directory.Exists(d) && Directory.GetFiles(d, "*.inf", SearchOption.AllDirectories).Length > 0) { netDrv = d; break; }
            }
            if (netDrv != null)
            {
                job.Log("Injecting the bundled network drivers from " + netDrv + "...");
                StringBuilder o = new StringBuilder();
                int rc = Proc.Run(AdkDism, "/Image:\"" + mnt + "\" /Add-Driver /Driver:\"" + netDrv + "\" /Recurse /ForceUnsigned", job, null, o);
                if (rc != 0) job.Log("  some bundled drivers were not added (DISM code " + rc + ") - the app will retry them at boot.");
                CopyTree(netDrv, Path.Combine(mnt, @"DriveCloner\net-drivers"));
            }

            if (wifi)
            {
                try { GraftWifi(job, mnt); }
                catch (OperationCanceledException) { throw; }   // a cancel must stop the build, not be logged as a WiFi problem
                catch (Exception ex) { job.Log("Experimental WiFi support could not be added (building without it): " + ex.Message.Split('\r')[0]); }
            }

            job.Log("Embedding DriveCloner and setting it to auto-launch...");
            string appDir = Path.Combine(mnt, "DriveCloner");
            Directory.CreateDirectory(appDir);
            File.Copy(appExe, Path.Combine(appDir, "DriveCloner.exe"), true);
            string chntpw = Path.Combine(Path.GetDirectoryName(appExe) ?? ".", "chntpw.exe");
            if (File.Exists(chntpw)) File.Copy(chntpw, Path.Combine(appDir, "chntpw.exe"), true);

            string startnet = Path.Combine(mnt, @"Windows\System32\startnet.cmd");
            File.WriteAllText(startnet, "wpeinit\r\nstart \"DriveCloner\" /wait \"%SystemDrive%\\DriveCloner\\DriveCloner.exe\"\r\ncmd.exe\r\n");

            job.Log("Committing the image...");
            Tool(job, AdkDism, "/Unmount-Image /MountDir:\"" + mnt + "\" /Commit", "Unmount-Image");

            try { if (File.Exists(outIso)) File.Delete(outIso); } catch (Exception) { }
            job.Log("Building the ISO...");
            ViaEnv(job, "MakeWinPEMedia /ISO \"" + pe + "\" \"" + outIso + "\"", "MakeWinPEMedia");
        }

        // Copies a folder tree (files + subfolders), overwriting.
        private static void CopyTree(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string f in Directory.GetFiles(src))
                File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
            foreach (string d in Directory.GetDirectories(src))
                CopyTree(d, Path.Combine(dst, Path.GetFileName(d)));
        }

        // EXPERIMENTAL / BEST EFFORT: graft a WLAN (WiFi) stack into the mounted WinPE so "Connect to WiFi" can work there.
        // The ADK's WinPE has no WiFi support. The source is, in order of preference:
        //   1. this PC's Windows Recovery image (winre.wim) - Win10/11 WinRE already is a WiFi-capable WinPE, so its files
        //      and registry are WinPE-shaped; it is mounted read-only and its hives are read from temporary copies;
        //   2. this PC's running Windows.
        // What is grafted: the WLAN / EAP / connection-manager binaries (+ their .mui resources), the Native WiFi drivers
        // and the catalogs that sign them (WinPE enforces kernel-mode signing), the inbox network INFs, L2Schemas, the
        // services, their svchost group membership, the netsh helper registration and the Native WiFi filter's
        // network-class registration. Files and keys WinPE already has are never overwritten.
        // It can still fail to bring up WLAN: the WiFi adapter's own driver must be in the image (use the driver option),
        // and the source build should match the WinPE build. Nothing here is fatal to the ISO build.
        private static readonly string[] WifiDlls =
        {
            // WLAN service, API, security and netsh helper
            "wlansvc.dll", "wlanapi.dll", "wlanmsm.dll", "wlansec.dll", "wlanutil.dll", "wlancfg.dll", "wlanhlp.dll",
            "wlansvcpal.dll", "wlanext.exe", "wlgpclnt.dll", "wlanhc.dll", "WlanConn.dll", "wlanpref.dll", "wlandlg.dll",
            "wlanmm.dll", "wlanui.dll", "WlanRadioManager.dll", "wificonnapi.dll", "wfdprov.dll",
            // layer-2 / 802.1X / EAP
            "L2SecHC.dll", "l2nacp.dll", "l2gpstore.dll", "onex.dll", "eappcfg.dll", "eappgnui.dll", "eapphost.dll",
            "eappprxy.dll", "eapprovp.dll", "eapsvc.dll", "eapp3hst.dll", "rastls.dll", "raschap.dll",
            // Windows Connection Manager (WlanSvc depends on Wcmsvc)
            "wcmsvc.dll", "wcmapi.dll", "wcmcsp.dll",
            // wired AutoConfig (shares the layer-2 pieces) + its netsh helper
            "dot3svc.dll", "dot3api.dll", "dot3cfg.dll", "dot3msm.dll", "dot3hc.dll", "dot3gpclnt.dll",
            // needed by the WinRE WLAN stack
            "dmcmnutils.dll", "mdmregistration.dll",
            // delay-loaded by wlansvc/wlanapi/wlancfg/wcmsvc and absent from WinPE (found by an offline import scan)
            "MobileNetworking.dll", "npmproxy.dll", "IpNatHlpClient.dll", "deviceassociation.dll", "WFDSConMgr.dll", "WiFiDisplay.dll",
            "netshell.dll"
        };
        private static readonly string[] WifiForceSameBuild = { "wlanutil.dll" };
        private static readonly string[] WifiDrivers =
        {
            "nwifi.sys", "vwifibus.sys", "vwififlt.sys", "vwifimp.sys", "ndisuio.sys", "wdiwifi.sys", "WifiCx.sys", "NetAdapterCx.sys"
        };
        private static readonly string[] WifiServices =
        {
            "WlanSvc", "Wcmsvc", "EapHost", "dot3svc", "Ndisuio", "NativeWifiP", "vwififlt", "vwifibus", "vwifimp",
            "wdiwifi", "WifiCx", "NetAdapterCx"
        };
        private static readonly string[] WifiInfs = { "netnwifi.inf", "netvwifibus.inf", "netvwifimp.inf", "netvwififlt.inf" };
        // network-class components (ComponentId) to register: the Native WiFi filter, the virtual WiFi filter, NDIS usermode I/O
        private static readonly string[] WifiComponents = { "ms_nativewifip", "ms_vwifi", "ms_ndisuio" };
        private static readonly string[] WifiNetClasses =
        {
            "{4d36e974-e325-11ce-bfc1-08002be10318}",   // NetService (filters)
            "{4d36e975-e325-11ce-bfc1-08002be10318}"    // NetTrans (protocols)
        };

        private static string RegExe { get { return Path.Combine(Environment.SystemDirectory, "reg.exe"); } }
        private static string SysDism { get { return Path.Combine(Environment.SystemDirectory, "dism.exe"); } }
        // The ADK's DISM when installed (it matches the WinPE image's version), else Windows' own.
        internal static string BestDism { get { return File.Exists(AdkDism) ? AdkDism : SysDism; } }
        internal static void DiscardStaleMount(string dir) { DiscardMount(dir); }

        [DllImport("wintrust.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CryptCATAdminAcquireContext2(out IntPtr hCatAdmin, IntPtr subsystem, string hashAlgorithm, IntPtr strongHashPolicy, uint flags);
        [DllImport("wintrust.dll", SetLastError = true)]
        private static extern bool CryptCATAdminCalcHashFromFileHandle2(IntPtr hCatAdmin, IntPtr hFile, ref uint cbHash, byte[] hash, uint flags);
        [DllImport("wintrust.dll", SetLastError = true)]
        private static extern bool CryptCATAdminReleaseContext(IntPtr hCatAdmin, uint flags);

        // Copies a file only when the destination does not have it yet (WinPE's own binaries always win).
        private static bool CopyMissing(string from, string to, Job job)
        {
            try
            {
                if (!File.Exists(from) || File.Exists(to)) return false;
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                try { File.Copy(from, to, false); }
                catch (UnauthorizedAccessException)
                {
                    // WinPE folders such as Windows\schemas\EAPMethods belong to TrustedInstaller: take ownership of
                    // the destination folder, grant Administrators full control, and try once more.
                    string dir = Path.GetDirectoryName(to);
                    Proc.Run(Path.Combine(Environment.SystemDirectory, "takeown.exe"), "/f \"" + dir + "\" /a", null, null, new StringBuilder());
                    Proc.Run(Path.Combine(Environment.SystemDirectory, "icacls.exe"), "\"" + dir + "\" /grant *S-1-5-32-544:F", null, null, new StringBuilder());
                    File.Copy(from, to, false);
                }
                try { File.SetAttributes(to, FileAttributes.Normal); } catch (Exception) { }
                return true;
            }
            catch (Exception ex)
            {
                if (job != null) job.Log("  (skipped " + Path.GetFileName(from) + ": " + ex.Message.Split('\r')[0] + ")");
                return false;
            }
        }

        private static int CopyTreeMissing(string from, string to, Job job)
        {
            int n = 0;
            try
            {
                if (!Directory.Exists(from)) return 0;
                foreach (string f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
                    if (CopyMissing(f, Path.Combine(to, f.Substring(from.Length).TrimStart('\\')), job)) n++;
            }
            catch (Exception ex) { if (job != null) job.Log("  (skipped folder " + from + ": " + ex.Message.Split('\r')[0] + ")"); }
            return n;
        }

        private static Microsoft.Win32.RegistryKey Hklm(string rel, bool writable)
        {
            return Microsoft.Win32.Registry.LocalMachine.OpenSubKey(rel, writable);
        }

        private static bool KeyExists(string rel)
        {
            try { using (Microsoft.Win32.RegistryKey k = Hklm(rel, false)) return k != null; }
            catch (Exception) { return false; }
        }

        // Like KeyExists, but a key we are not allowed to open still counts as present (it exists, it is just locked).
        private static bool KeyPresent(string rel)
        {
            try { using (Microsoft.Win32.RegistryKey k = Hklm(rel, false)) return k != null; }
            catch (System.Security.SecurityException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
            catch (Exception) { return false; }
        }

        // reg copy between two HKLM-relative keys; logs a failure and returns whether it worked. Never cancelable.
        private static bool RegCopy(Job job, string fromRel, string toRel)
        {
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(RegExe, "copy \"HKLM\\" + fromRel + "\" \"HKLM\\" + toRel + "\" /s /f", null, null, o);
            if (rc == 0) return true;

            // Locked keys (e.g. Microsoft\WcmSvc) deny even administrators a normal read. "reg save" uses the BACKUP
            // privilege and "reg restore" the RESTORE privilege, which both bypass the key's permissions - so save the
            // source subtree to a file and restore it into the destination key.
            string tmp = Path.Combine(Path.GetTempPath(), "dc_regcopy_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".hiv");
            try
            {
                StringBuilder o2 = new StringBuilder();
                int rs = Proc.Run(RegExe, "save \"HKLM\\" + fromRel + "\" \"" + tmp + "\" /y", null, null, o2);
                if (rs == 0)
                {
                    Proc.Run(RegExe, "add \"HKLM\\" + toRel + "\" /f", null, null, new StringBuilder());
                    StringBuilder o3 = new StringBuilder();
                    int rr = Proc.Run(RegExe, "restore \"HKLM\\" + toRel + "\" \"" + tmp + "\"", null, null, o3);
                    if (rr == 0) { job.Log("  copied locked key " + fromRel + " via backup/restore."); return true; }
                    job.Log("  reg copy FAILED for " + fromRel + " (normal: denied; restore: " + Proc.Tail(o3, 1) + ")");
                }
                else job.Log("  reg copy FAILED for " + fromRel + " (normal: " + Proc.Tail(o, 1) + "; save: " + Proc.Tail(o2, 1) + ")");
            }
            finally { try { File.Delete(tmp); } catch (Exception) { } }
            return false;
        }

        private static void LoadHive(string name, string file, List<string> loaded)
        {
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(RegExe, "load HKLM\\" + name + " \"" + file + "\"", null, null, o);   // null job: must not be cancelled half-way
            if (rc != 0) throw new IOException("reg load of " + file + " failed (code " + rc + "): " + Proc.Tail(o, 2));
            loaded.Add(name);
        }

        private static void UnloadHive(Job job, string name)
        {
            int rc = -1;
            for (int i = 0; i < 4 && rc != 0; i++)
            {
                if (i > 0) Thread.Sleep(700);
                GC.Collect(); GC.WaitForPendingFinalizers();
                StringBuilder o = new StringBuilder();
                try { rc = Proc.Run(RegExe, "unload HKLM\\" + name, null, null, o); } catch (Exception) { rc = -1; }
            }
            if (rc != 0)
                job.Log("  WARNING: could not unload registry hive HKLM\\" + name + " (code " + rc + "). The WinPE image may fail to save; a reboot releases it.");
        }

        // Discards a (possibly stale) DISM mount and removes its folder. Best effort.
        private static void DiscardMount(string dir)
        {
            if (!Directory.Exists(dir)) return;
            try
            {
                StringBuilder o = new StringBuilder();
                Proc.Run(SysDism, "/English /Unmount-Image /MountDir:\"" + dir + "\" /Discard", null, null, o);
            }
            catch (Exception) { }
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }

        // Where this PC's winre.wim is: next to System32 when WinRE is disabled, otherwise on the recovery partition
        // (reagentc reports it as a \\?\GLOBALROOT\device\... path, which DISM can open directly). null = not found.
        // A WinRE taken from a Windows ISO of the SAME build as the ADK's WinPE, kept next to DriveCloner.exe.
        // It is the preferred WiFi source: it matches the rescue WinPE, so the WiFi stack loads on EVERY PC.
        public static string AppWinRePath
        {
            get { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath) ?? ".", @"WinRE\winre.wim"); }
        }

        // Copies Windows\System32\Recovery\Winre.wim out of a Windows installation ISO into destWim. Handles both
        // install.wim and install.esd (an .esd cannot be mounted, so index 1 is exported to a temporary .wim first).
        public static void ExtractWinReFromIso(Job job, string iso, string destWim, string workDir)
        {
            string id = Guid.NewGuid().ToString("N").Substring(0, 8);
            string mnt = Path.Combine(workDir, "iso-wim-mount-" + id);
            string tmpWim = Path.Combine(workDir, "iso-index1-" + id + ".wim");
            bool isoMounted = false, wimMounted = false;
            try
            {
                job.Log("Opening " + Path.GetFileName(iso) + " to take its WiFi-capable recovery image (WinRE)...");
                string letter = Ps.Must("$v = Mount-DiskImage -ImagePath " + Ps.Q(iso) + " -PassThru | Get-Volume; $v.DriveLetter", null, 120000,
                                        "Could not open the ISO.").Trim();
                isoMounted = true;
                if (letter.Length == 0) throw new IOException("The ISO opened but got no drive letter.");
                string src = letter.Substring(letter.Length - 1) + @":\sources\";
                string image = File.Exists(src + "install.wim") ? src + "install.wim" : (File.Exists(src + "install.esd") ? src + "install.esd" : null);
                if (image == null) throw new IOException("This ISO has no sources\\install.wim or install.esd - use a Windows 10/11 installation ISO.");
                if (image.EndsWith(".esd", StringComparison.OrdinalIgnoreCase))
                {
                    job.Log("The ISO uses install.esd - converting edition 1 to a temporary .wim (several minutes)...");
                    Tool(job, SysDism, "/Export-Image /SourceImageFile:\"" + image + "\" /SourceIndex:1 /DestinationImageFile:\"" + tmpWim + "\" /Compress:max", "Export-Image");
                    image = tmpWim;
                }
                Directory.CreateDirectory(mnt);
                job.Log("Mounting the Windows image read-only...");
                Tool(job, SysDism, "/Mount-Image /ImageFile:\"" + image + "\" /Index:1 /MountDir:\"" + mnt + "\" /ReadOnly", "Mount-Image");
                wimMounted = true;
                string re = Path.Combine(mnt, @"Windows\System32\Recovery\Winre.wim");
                if (!File.Exists(re)) throw new IOException("This Windows image has no Recovery\\Winre.wim inside.");
                Directory.CreateDirectory(Path.GetDirectoryName(destWim));
                File.Copy(re, destWim, true);
                File.SetAttributes(destWim, FileAttributes.Normal);
                job.Log("Saved the WiFi source: " + destWim + " (" + Util.Size(new FileInfo(destWim).Length) + ").");
            }
            finally
            {
                if (wimMounted) { try { Proc.Run(SysDism, "/Unmount-Image /MountDir:\"" + mnt + "\" /Discard", null, null, new StringBuilder()); } catch (Exception) { } }
                try { if (Directory.Exists(mnt)) Directory.Delete(mnt, true); } catch (Exception) { }
                try { if (File.Exists(tmpWim)) File.Delete(tmpWim); } catch (Exception) { }
                if (isoMounted) { try { Ps.Run("Dismount-DiskImage -ImagePath " + Ps.Q(iso), null, 60000, new StringBuilder()); } catch (Exception) { } }
            }
        }

        private static string FindWinReWim()
        {
            try
            {
                if (File.Exists(AppWinRePath)) return AppWinRePath;   // the matching-build WinRE stored with the app wins
                string local = Path.Combine(Environment.SystemDirectory, @"Recovery\winre.wim");
                if (File.Exists(local)) return local;
                string reagentc = Path.Combine(Environment.SystemDirectory, "reagentc.exe");
                if (!File.Exists(reagentc)) return null;
                StringBuilder o = new StringBuilder();
                Proc.Run(reagentc, "/info", null, null, o);
                string text;
                lock (o) text = o.ToString();
                Match m = Regex.Match(text, @"(\\\\\?\\GLOBALROOT\\[^\r\n]+)");
                if (!m.Success) return null;
                return m.Groups[1].Value.Trim().TrimEnd('\\') + "\\winre.wim";
            }
            catch (Exception) { return null; }
        }

        // Authenticode hashes (SHA-256 and SHA-1) of a file, as they appear inside a security catalog.
        private static void AddCatalogHashes(string file, List<byte[]> hashes)
        {
            foreach (string alg in new string[] { "SHA256", "SHA1" })
            {
                IntPtr h = IntPtr.Zero;
                try
                {
                    if (!CryptCATAdminAcquireContext2(out h, IntPtr.Zero, alg, IntPtr.Zero, 0)) { h = IntPtr.Zero; continue; }
                    using (FileStream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        byte[] buf = new byte[64];
                        uint cb = (uint)buf.Length;
                        if (CryptCATAdminCalcHashFromFileHandle2(h, fs.SafeFileHandle.DangerousGetHandle(), ref cb, buf, 0) && cb > 0 && cb <= buf.Length)
                        {
                            byte[] x = new byte[(int)cb];
                            Array.Copy(buf, x, (int)cb);
                            hashes.Add(x);
                        }
                    }
                }
                catch (Exception) { }
                finally { if (h != IntPtr.Zero) CryptCATAdminReleaseContext(h, 0); }
            }
        }

        private static bool ContainsAny(byte[] data, List<byte[]> patterns, bool[] firstByte)
        {
            for (int i = 0; i < data.Length; i++)
            {
                if (!firstByte[data[i]]) continue;
                foreach (byte[] p in patterns)
                {
                    if (p[0] != data[i] || i + p.Length > data.Length) continue;
                    int j = 1;
                    while (j < p.Length && data[i + j] == p[j]) j++;
                    if (j == p.Length) return true;
                }
            }
            return false;
        }

        // The grafted .sys files are catalog-signed: without the catalog that lists them, WinPE's kernel refuses to load
        // them. Find the source catalogs that contain their hashes and copy those too.
        private static int CopyDriverCatalogs(Job job, string srcSys32, string dstSys32, List<string> driverFiles)
        {
            int n = 0;
            try
            {
                List<byte[]> hashes = new List<byte[]>();
                foreach (string f in driverFiles) AddCatalogHashes(f, hashes);
                if (hashes.Count == 0) return 0;
                bool[] first = new bool[256];
                foreach (byte[] h in hashes) first[h[0]] = true;
                const string rel = @"CatRoot\{F750E6C3-38EE-11D1-85E5-00C04FC295EE}";
                string src = Path.Combine(srcSys32, rel), dst = Path.Combine(dstSys32, rel);
                if (!Directory.Exists(src)) return 0;
                foreach (string cat in Directory.GetFiles(src, "*.cat"))
                {
                    job.ThrowIfCancelled();
                    string to = Path.Combine(dst, Path.GetFileName(cat));
                    if (File.Exists(to)) continue;
                    byte[] data;
                    try
                    {
                        if (new FileInfo(cat).Length > 64L * 1024 * 1024) continue;
                        data = File.ReadAllBytes(cat);
                    }
                    catch (Exception) { continue; }
                    if (ContainsAny(data, hashes, first) && CopyMissing(cat, to, job)) n++;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { job.Log("  (driver catalogs not copied: " + ex.Message.Split('\r')[0] + ")"); }
            return n;
        }

        private static string RegString(string rel, string value)
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Hklm(rel, false))
                {
                    if (k == null) return null;
                    object v = k.GetValue(value);
                    return v == null ? null : v.ToString();
                }
            }
            catch (Exception) { return null; }
        }

        // Adds a service to its svchost group in the WinPE SOFTWARE hive (without this svchost refuses to host it).
        private static void EnsureSvchostGroup(Job job, string srcSw, string dSw, string group, string svc)
        {
            const string svchost = "\\Microsoft\\Windows NT\\CurrentVersion\\Svchost";
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(dSw + svchost))
            {
                if (k == null) throw new IOException("could not open the Svchost key of the WinPE SOFTWARE hive");
                List<string> list = new List<string>();
                string[] cur = k.GetValue(group) as string[];
                bool has = false;
                if (cur != null)
                    foreach (string x in cur)
                    {
                        if (string.IsNullOrEmpty(x)) continue;
                        list.Add(x);
                        if (string.Equals(x, svc, StringComparison.OrdinalIgnoreCase)) has = true;
                    }
                if (!has)
                {
                    list.Add(svc);
                    k.SetValue(group, list.ToArray(), Microsoft.Win32.RegistryValueKind.MultiString);
                    job.Log("  svchost group " + group + ": added " + svc + (cur == null ? " (new group)" : ""));
                }
            }
            // the group's own settings (security / COM initialisation) when WinPE does not have the group at all
            if (!KeyExists(dSw + svchost + "\\" + group) && KeyExists(srcSw + svchost + "\\" + group))
                RegCopy(job, srcSw + svchost + "\\" + group, dSw + svchost + "\\" + group);
        }

        // ---- privileged registry write (build time, as administrator) ----
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 4)]
        private struct TokPriv1 { public int Count; public long Luid; public int Attr; }
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern bool LookupPrivilegeValue(string system, string name, out long luid);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokPriv1 state, int len, IntPtr prev, IntPtr retLen);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr h);

        private static void EnablePrivilege(string name)
        {
            IntPtr tok;
            if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x0028, out tok)) return;   // ADJUST_PRIVILEGES | QUERY
            try
            {
                long luid;
                if (!LookupPrivilegeValue(null, name, out luid)) return;
                TokPriv1 tp = new TokPriv1();
                tp.Count = 1; tp.Luid = luid; tp.Attr = 2;   // SE_PRIVILEGE_ENABLED
                AdjustTokenPrivileges(tok, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
            finally { CloseHandle(tok); }
        }

        // Puts SYSTEM\...\Control\Winlogon\Notifications\Components\<name> (copied from the source, values + permissions)
        // into the WinPE hive. WlanSvc creates this key at start-up to register for logon/logoff notifications; its
        // parent belongs to TrustedInstaller and SYSTEM may only READ it, so in a grafted WinPE the create fails with
        // ACCESS DENIED and WlanSvc quits with error 87 (found with a kernel registry trace). A real install creates
        // the key ahead of time. The parent is taken over temporarily and its original owner/permissions are restored.
        private static void AddWinlogonComponent(Job job, string srcCs, string dCs, string name)
        {
            const string rel = "\\Control\\Winlogon\\Notifications\\Components";
            string sKey = srcCs + rel + "\\" + name, dParent = dCs + rel;
            if (!KeyPresent(sKey)) { job.Log("  (source has no Winlogon notification component " + name + ")"); return; }
            if (KeyExists(dParent + "\\" + name)) return;

            // the source key's values (readable: Administrators have full control on it)
            List<string> names = new List<string>(); List<object> vals = new List<object>(); List<Microsoft.Win32.RegistryValueKind> kinds = new List<Microsoft.Win32.RegistryValueKind>();
            using (Microsoft.Win32.RegistryKey s = Hklm(sKey, false))
            {
                if (s == null) { job.Log("  (could not read Winlogon component " + name + " on the source)"); return; }
                foreach (string v in s.GetValueNames())
                {
                    names.Add(v);
                    kinds.Add(s.GetValueKind(v));
                    vals.Add(s.GetValue(v, null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames));
                }
            }

            EnablePrivilege("SeTakeOwnershipPrivilege");
            EnablePrivilege("SeRestorePrivilege");
            EnablePrivilege("SeBackupPrivilege");
            System.Security.Principal.SecurityIdentifier admins =
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);
            const System.Security.AccessControl.RegistryRights ownDac =
                System.Security.AccessControl.RegistryRights.TakeOwnership | System.Security.AccessControl.RegistryRights.ChangePermissions |
                System.Security.AccessControl.RegistryRights.ReadPermissions;

            byte[] original = null;
            try
            {
                // 1. remember the parent's security, take ownership, grant Administrators full control
                //    (only take-ownership + read here: changing permissions is refused until we ARE the owner)
                using (Microsoft.Win32.RegistryKey p = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(dParent,
                       Microsoft.Win32.RegistryKeyPermissionCheck.ReadWriteSubTree,
                       System.Security.AccessControl.RegistryRights.TakeOwnership | System.Security.AccessControl.RegistryRights.ReadPermissions))
                {
                    if (p == null) { job.Log("  (WinPE has no Winlogon\\Notifications\\Components key)"); return; }
                    original = p.GetAccessControl(System.Security.AccessControl.AccessControlSections.All).GetSecurityDescriptorBinaryForm();
                    System.Security.AccessControl.RegistrySecurity own = new System.Security.AccessControl.RegistrySecurity();
                    own.SetOwner(admins);
                    p.SetAccessControl(own);
                }
                using (Microsoft.Win32.RegistryKey p = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(dParent,
                       Microsoft.Win32.RegistryKeyPermissionCheck.ReadWriteSubTree, ownDac))
                {
                    System.Security.AccessControl.RegistrySecurity sec = p.GetAccessControl();
                    sec.AddAccessRule(new System.Security.AccessControl.RegistryAccessRule(admins,
                        System.Security.AccessControl.RegistryRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
                    p.SetAccessControl(sec);
                }
                // 2. create the component key with the source's values and the source's permissions
                using (Microsoft.Win32.RegistryKey p = Hklm(dParent, true))
                using (Microsoft.Win32.RegistryKey c = p.CreateSubKey(name))
                {
                    for (int i = 0; i < names.Count; i++) c.SetValue(names[i], vals[i], kinds[i]);
                }
                using (Microsoft.Win32.RegistryKey c = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(dParent + "\\" + name,
                       Microsoft.Win32.RegistryKeyPermissionCheck.ReadWriteSubTree, ownDac))
                {
                    // as on a real install: SYSTEM and Administrators full control, Users read, owner SYSTEM
                    System.Security.AccessControl.RegistrySecurity cs = new System.Security.AccessControl.RegistrySecurity();
                    cs.SetSecurityDescriptorSddlForm("O:SYG:SYD:PAI(A;;KA;;;SY)(A;;KA;;;BA)(A;;KR;;;BU)");
                    c.SetAccessControl(cs);
                }
                job.Log("  Winlogon notification component added: " + name + " (WlanSvc/Dot3svc need it to start).");
            }
            catch (Exception ex) { job.Log("  (could not add Winlogon component " + name + ": " + ex.Message.Split('\r')[0] + ")"); }
            finally
            {
                // 3. put the parent's original owner (TrustedInstaller) and permissions back exactly
                if (original != null)
                {
                    try
                    {
                        using (Microsoft.Win32.RegistryKey p = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(dParent,
                               Microsoft.Win32.RegistryKeyPermissionCheck.ReadWriteSubTree, ownDac))
                        {
                            System.Security.AccessControl.RegistrySecurity back = new System.Security.AccessControl.RegistrySecurity();
                            back.SetSecurityDescriptorBinaryForm(original);
                            p.SetAccessControl(back);
                        }
                    }
                    catch (Exception ex) { job.Log("  (could not restore the permissions of Winlogon\\Notifications\\Components: " + ex.Message.Split('\r')[0] + ")"); }
                }
            }
        }

        // All registry work of the graft. Source and destination keys are HKLM-relative (live hive or loaded offline hive).
        private static void GraftWifiRegistry(Job job, string srcSys, string srcSw, string dCs, string dSw, string dSys32)
        {
            // WlanSvc / Dot3svc logon-notification registration (missing => WlanSvc quits with error 87)
            AddWinlogonComponent(job, srcSys, dCs, "Wlansvc");
            AddWinlogonComponent(job, srcSys, dCs, "Dot3svc");

            // --- services (SYSTEM hive) ---
            List<string> grafted = new List<string>();
            StringBuilder kept = new StringBuilder(), absent = new StringBuilder(), done = new StringBuilder();
            foreach (string svc in WifiServices)
            {
                string s = srcSys + "\\Services\\" + svc, d = dCs + "\\Services\\" + svc;
                if (KeyExists(d)) { kept.Append(' ').Append(svc); continue; }       // WinPE's own configuration wins
                if (!KeyExists(s)) { absent.Append(' ').Append(svc); continue; }
                if (RegCopy(job, s, d)) { grafted.Add(svc); done.Append(' ').Append(svc); }
            }
            job.Log("  services copied:" + (done.Length > 0 ? done.ToString() : " (none)") +
                    (kept.Length > 0 ? "   already in WinPE:" + kept : "") +
                    (absent.Length > 0 ? "   not on the source:" + absent : ""));

            foreach (string svc in grafted)
            {
                try
                {
                    using (Microsoft.Win32.RegistryKey k = Hklm(dCs + "\\Services\\" + svc, true))
                    {
                        if (k == null) continue;
                        if (string.Equals(svc, "WlanSvc", StringComparison.OrdinalIgnoreCase))
                        {
                            // The source PC's hosted-network settings hold a passphrase encrypted for THAT PC only:
                            // useless (and possibly fatal to WlanSvc start) elsewhere, and private - never carry it over.
                            try { k.DeleteSubKeyTree(@"Parameters\HostedNetworkSettings", false); job.Log("  removed the source PC's hosted-network settings from WlanSvc."); }
                            catch (Exception) { }
                        }
                        // a dependency WinPE does not have would make the service refuse to start (error 1075)
                        string[] deps = k.GetValue("DependOnService") as string[];
                        if (deps != null)
                        {
                            List<string> keep = new List<string>();
                            foreach (string dep in deps)
                            {
                                if (string.IsNullOrEmpty(dep)) continue;
                                if (dep[0] == '+' || KeyExists(dCs + "\\Services\\" + dep)) keep.Add(dep);
                                else job.Log("  " + svc + ": dropped dependency on " + dep + " (not available in WinPE)");
                            }
                            if (keep.Count != deps.Length)
                            {
                                if (keep.Count == 0) k.DeleteValue("DependOnService", false);
                                else k.SetValue("DependOnService", keep.ToArray(), Microsoft.Win32.RegistryValueKind.MultiString);
                            }
                        }
                        int type = Convert.ToInt32(k.GetValue("Type", 0), CultureInfo.InvariantCulture);
                        if ((type & 0x30) == 0) continue;   // a kernel driver: nothing more to do
                        // Win32 service: start on demand (the app runs "sc start wlansvc"), never during WinPE boot
                        if (Convert.ToInt32(k.GetValue("Start", 3), CultureInfo.InvariantCulture) == 2)
                            k.SetValue("Start", 3, Microsoft.Win32.RegistryValueKind.DWord);
                        k.DeleteValue("DelayedAutostart", false);
                        string image = Convert.ToString(k.GetValue("ImagePath", "", Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames), CultureInfo.InvariantCulture);
                        Match m = Regex.Match(image ?? "", @"svchost(?:\.exe)?""?\s.*?-k\s+""?([^\s""]+)", RegexOptions.IgnoreCase);
                        if (m.Success) EnsureSvchostGroup(job, srcSw, dSw, m.Groups[1].Value, svc);
                    }
                }
                catch (Exception ex) { job.Log("  (could not finish setting up service " + svc + ": " + ex.Message.Split('\r')[0] + ")"); }
            }

            // --- netsh helpers + service settings (SOFTWARE hive) ---
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(dSw + "\\Microsoft\\NetSh"))
                {
                    if (k != null)
                        foreach (string helper in new string[] { "wlancfg", "dot3cfg" })
                            if (File.Exists(Path.Combine(dSys32, helper + ".dll")) && k.GetValue(helper) == null)
                            {
                                k.SetValue(helper, helper + ".dll", Microsoft.Win32.RegistryValueKind.String);
                                job.Log("  netsh helper registered: " + helper + ".dll");
                            }
                }
                // The WLAN / connection-manager settings. These keys are permission-locked, so a plain existence check
                // reports "absent" and the copy used to be skipped silently - WlanSvc then started without its
                // configuration and quit with error 87. KeyPresent counts a locked key as present; RegCopy falls back to
                // backup/restore for it.
                foreach (string rel in new string[] { "\\Microsoft\\WlanSvc", "\\Microsoft\\WcmSvc" })
                {
                    if (!KeyPresent(srcSw + rel)) { job.Log("  (source has no SOFTWARE" + rel + ")"); continue; }
                    if (KeyPresent(dSw + rel)) continue;
                    if (RegCopy(job, srcSw + rel, dSw + rel)) job.Log("  settings copied: SOFTWARE" + rel);
                }
            }
            catch (Exception ex) { job.Log("  (netsh helper registration failed: " + ex.Message.Split('\r')[0] + ")"); }

            // --- network-class registration of the Native WiFi filter & co. (so they get bound to the adapter) ---
            try
            {
                foreach (string cls in WifiNetClasses)
                {
                    string sCls = srcSys + "\\Control\\Network\\" + cls, dCls = dCs + "\\Control\\Network\\" + cls;
                    string[] instances;
                    using (Microsoft.Win32.RegistryKey k = Hklm(sCls, false))
                    {
                        if (k == null) continue;
                        instances = k.GetSubKeyNames();
                    }
                    List<string> have = new List<string>();
                    using (Microsoft.Win32.RegistryKey k = Hklm(dCls, false))
                    {
                        if (k != null)
                            foreach (string g in k.GetSubKeyNames())
                            {
                                string c = RegString(dCls + "\\" + g, "ComponentId");
                                if (c != null) have.Add(c.ToLowerInvariant());
                            }
                    }
                    foreach (string g in instances)
                    {
                        string comp = RegString(sCls + "\\" + g, "ComponentId");
                        if (comp == null) continue;
                        comp = comp.ToLowerInvariant();
                        if (Array.IndexOf(WifiComponents, comp) < 0 || have.Contains(comp)) continue;
                        if (!RegCopy(job, sCls + "\\" + g, dCls + "\\" + g)) continue;
                        have.Add(comp);
                        job.Log("  network component registered: " + comp);
                        string sf = srcSys + "\\Control\\NetworkSetup2\\Filters\\" + g, df = dCs + "\\Control\\NetworkSetup2\\Filters\\" + g;
                        if (KeyExists(sf) && !KeyExists(df)) RegCopy(job, sf, df);
                    }
                }
            }
            catch (Exception ex) { job.Log("  (network component registration failed: " + ex.Message.Split('\r')[0] + ")"); }
        }

        // The WLAN (wlansvc.dll) build number at a Windows root, or -1 if there is no WLAN stack there.
        private static int WlanBuildOf(string winRoot)
        {
            try { return FileVersionInfo.GetVersionInfo(Path.Combine(winRoot, @"System32\wlansvc.dll")).FileBuildPart; }
            catch (Exception) { return -1; }
        }

        // Installed Windows roots on the attached drives that have a WLAN stack (so they can serve as a WiFi source),
        // excluding WinPE's own boot drive. Used to prefer a source whose build matches the WinPE build.
        private static List<string> AttachedWindowsRoots()
        {
            List<string> roots = new List<string>();
            string self = Path.GetPathRoot(Environment.SystemDirectory) ?? "";
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady) continue;
                    if (di.DriveType != DriveType.Fixed && di.DriveType != DriveType.Removable) continue;
                    if (string.Equals(di.Name, self, StringComparison.OrdinalIgnoreCase)) continue;
                    string winRoot = Path.Combine(di.Name, "Windows");
                    if (File.Exists(Path.Combine(winRoot, @"System32\wlansvc.dll"))) roots.Add(winRoot);
                }
                catch (Exception) { }
            }
            return roots;
        }

        // Loads COPIES of an offline Windows root's SYSTEM + SOFTWARE hives under HKLM and returns their HKLM subpaths,
        // mirroring how the WinRE source is loaded (the copies go under hiveDir and the mounts are added to `loaded`).
        private static void LoadOfflineWindowsHives(string winRoot, string hiveDir, string tag, List<string> loaded, out string srcSys, out string srcSw)
        {
            Directory.CreateDirectory(hiveDir);
            string hs = Path.Combine(hiveDir, "SYSTEM"), hw = Path.Combine(hiveDir, "SOFTWARE");
            File.Copy(Path.Combine(winRoot, @"System32\config\SYSTEM"), hs, true);
            File.Copy(Path.Combine(winRoot, @"System32\config\SOFTWARE"), hw, true);
            File.SetAttributes(hs, FileAttributes.Normal);
            File.SetAttributes(hw, FileAttributes.Normal);
            LoadHive("DCVOL_SYS_" + tag, hs, loaded);
            LoadHive("DCVOL_SW_" + tag, hw, loaded);
            srcSys = "DCVOL_SYS_" + tag + "\\ControlSet001";
            srcSw = "DCVOL_SW_" + tag;
        }

        private static void GraftWifi(Job job, string mnt)
        {
            job.Log("Adding EXPERIMENTAL WiFi (WLAN) support to WinPE...");
            string work = Path.GetDirectoryName(mnt) ?? Path.GetTempPath();
            string id = Guid.NewGuid().ToString("N").Substring(0, 8);
            string reMnt = Path.Combine(work, "winre-mount");
            string reHives = Path.Combine(work, "winre-hives-" + id);
            bool reMountTried = false;
            List<string> loaded = new List<string>();   // HKLM hive mounts to unload, in load order
            try
            {
                // ---- pick the WLAN source, PREFERRING one whose Windows build matches this WinPE ----
                // Kernel-mode WiFi drivers (nwifi.sys etc.) will not load across different Windows builds, so matching
                // the build is what makes WiFi actually work. Preference order: an attached installed Windows of the
                // SAME build, then this PC's WinRE, then this PC's running Windows (with a loud warning on a mismatch).
                string dWin = Path.Combine(mnt, "Windows");
                string dSys32 = Path.Combine(dWin, "System32");
                int peBuild = -1;
                try { peBuild = FileVersionInfo.GetVersionInfo(Path.Combine(dSys32, "ntdll.dll")).FileBuildPart; } catch (Exception) { }
                job.Log("  This WinPE is Windows build " + (peBuild >= 0 ? peBuild.ToString() : "?") + ".");

                string srcWin = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string srcSys = @"SYSTEM\CurrentControlSet", srcSw = "SOFTWARE", srcName = "this PC's running Windows";
                bool matched = false;

                // 1. an attached installed Windows whose build matches this WinPE.
                foreach (string winRoot in AttachedWindowsRoots())
                {
                    int b = WlanBuildOf(winRoot);
                    string at = Path.GetPathRoot(winRoot) ?? winRoot;
                    job.Log("  Attached Windows at " + at + " has WLAN build " + (b >= 0 ? b.ToString() : "?") + ".");
                    if (b >= 0 && b == peBuild)
                    {
                        try
                        {
                            string vSys, vSw;
                            LoadOfflineWindowsHives(winRoot, Path.Combine(work, "vol-hives-" + id), id, loaded, out vSys, out vSw);
                            srcWin = winRoot; srcSys = vSys; srcSw = vSw;
                            srcName = "an installed Windows on " + at + " (build " + b + ", matches WinPE)";
                            matched = true;
                            break;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { job.Log("  (could not use that Windows: " + ex.Message.Split('\r')[0] + ")"); }
                    }
                }

                // 2. this PC's WinRE (only if no build-matched Windows was attached).
                string reWim = matched ? null : FindWinReWim();
                if (!matched)
                {
                    if (reWim == null)
                        job.Log("  No build-matched Windows was attached and no WinRE image was found - falling back to this PC's running Windows.");
                    else
                    {
                        try
                        {
                            DiscardMount(reMnt);   // a stale mount from an interrupted earlier build
                            Directory.CreateDirectory(reMnt);
                            job.Log("  Opening " + reWim + " (read-only) as the WLAN source...");
                            reMountTried = true;
                            StringBuilder mo = new StringBuilder();
                            int mrc = Proc.Run(SysDism, "/English /Mount-Image /ImageFile:\"" + reWim + "\" /Index:1 /MountDir:\"" + reMnt + "\" /ReadOnly", job, null, mo);
                            if (mrc != 0) throw new IOException("DISM could not open it (code " + mrc + "): " + Proc.Tail(mo, 2));
                            if (!File.Exists(Path.Combine(reMnt, @"Windows\System32\wlansvc.dll")))
                                throw new IOException("it has no WLAN service inside");
                            // the mount is read-only, so load COPIES of its hives
                            Directory.CreateDirectory(reHives);
                            string hs = Path.Combine(reHives, "SYSTEM"), hw = Path.Combine(reHives, "SOFTWARE");
                            File.Copy(Path.Combine(reMnt, @"Windows\System32\config\SYSTEM"), hs, true);
                            File.Copy(Path.Combine(reMnt, @"Windows\System32\config\SOFTWARE"), hw, true);
                            File.SetAttributes(hs, FileAttributes.Normal);
                            File.SetAttributes(hw, FileAttributes.Normal);
                            LoadHive("DCRE_SYS_" + id, hs, loaded);
                            LoadHive("DCRE_SW_" + id, hw, loaded);
                            srcWin = Path.Combine(reMnt, "Windows");
                            srcSys = "DCRE_SYS_" + id + "\\ControlSet001";
                            srcSw = "DCRE_SW_" + id;
                            srcName = "this PC's Windows Recovery image (WinRE)";
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            job.Log("  WinRE could not be used (" + ex.Message.Split('\r')[0] + ") - using this PC's running Windows as the WLAN source.");
                        }
                    }
                }

                string sSys32 = Path.Combine(srcWin, "System32");
                if (!File.Exists(Path.Combine(sSys32, "wlansvc.dll")))
                    throw new IOException("the chosen WLAN source has no wlansvc.dll to copy");
                job.Log("  WLAN source: " + srcName + ".");
                try
                {
                    int sb = FileVersionInfo.GetVersionInfo(Path.Combine(sSys32, "wlansvc.dll")).FileBuildPart;
                    if (peBuild >= 0 && sb == peBuild)
                        job.Log("  GOOD: the WLAN files (build " + sb + ") match this WinPE - WiFi has the best chance of working.");
                    else
                        job.Log("  NOTE: the WLAN files are build " + sb + " but this WinPE is build " + peBuild +
                                " - mixed builds often fail to load. To make WiFi reliable, attach a disk holding an installed Windows " +
                                "of build " + peBuild + " and rebuild, or build the ISO on a PC of that build.");
                }
                catch (Exception) { }
                job.ThrowIfCancelled();

                // ---- 1. inbox network driver packages, added properly through DISM (needs the WinPE hives unloaded) ----
                string repo = Path.Combine(sSys32, @"DriverStore\FileRepository");
                foreach (string inf in WifiInfs)
                {
                    if (File.Exists(Path.Combine(dWin, "INF", inf))) continue;
                    string[] pk = new string[0];
                    try { if (Directory.Exists(repo)) pk = Directory.GetDirectories(repo, inf + "_*"); } catch (Exception) { }
                    if (pk.Length == 0) continue;
                    string infPath = Path.Combine(pk[pk.Length - 1], inf);
                    if (!File.Exists(infPath)) continue;
                    StringBuilder o = new StringBuilder();
                    int rc = Proc.Run(AdkDism, "/English /Image:\"" + mnt + "\" /Add-Driver /Driver:\"" + infPath + "\" /ForceUnsigned", job, null, o);
                    job.Log("  driver package " + inf + ": " + (rc == 0 ? "added" : "not added (DISM code " + rc + ")"));
                }

                // ---- 2. files ----
                List<string> langs = new List<string>();
                langs.Add("en-US");
                try { string ui = CultureInfo.InstalledUICulture.Name; if (!string.IsNullOrEmpty(ui) && !langs.Contains(ui)) langs.Add(ui); } catch (Exception) { }
                int files = 0;
                List<string> newDrivers = new List<string>();
                foreach (string f in WifiDlls)
                {
                    if (CopyMissing(Path.Combine(sSys32, f), Path.Combine(dSys32, f), job)) files++;
                    foreach (string lang in langs)
                        if (CopyMissing(Path.Combine(sSys32, lang, f + ".mui"), Path.Combine(dSys32, lang, f + ".mui"), job)) files++;
                }
                // WiFi-only files WinPE already ships in ITS build: replace them so the whole WiFi set is one build
                // (an offline scan found WinPE's own wlanutil.dll mixed in with the source's wlansvc/wlanapi).
                foreach (string f in WifiForceSameBuild)
                {
                    string from = Path.Combine(sSys32, f), to = Path.Combine(dSys32, f);
                    if (!File.Exists(from) || !File.Exists(to)) continue;
                    try
                    {
                        if (FileVersionInfo.GetVersionInfo(from).FileVersion == FileVersionInfo.GetVersionInfo(to).FileVersion) continue;
                        // WinPE's system files belong to TrustedInstaller: take ownership so the copy is allowed.
                        Proc.Run(Path.Combine(Environment.SystemDirectory, "takeown.exe"), "/f \"" + to + "\" /a", null, null, new StringBuilder());
                        Proc.Run(Path.Combine(Environment.SystemDirectory, "icacls.exe"), "\"" + to + "\" /grant *S-1-5-32-544:F", null, null, new StringBuilder());
                        File.SetAttributes(to, FileAttributes.Normal);
                        File.Copy(from, to, true);
                        files++;
                        job.Log("  replaced " + f + " with the WLAN source's copy (keeps the WiFi set one build).");
                    }
                    catch (Exception ex) { job.Log("  (could not replace " + f + ": " + ex.Message.Split('\r')[0] + ")"); }
                }
                foreach (string f in WifiDrivers)
                {
                    string from = Path.Combine(sSys32, "drivers", f);
                    if (CopyMissing(from, Path.Combine(dSys32, "drivers", f), job)) { files++; newDrivers.Add(from); }
                    foreach (string lang in langs)
                        if (CopyMissing(Path.Combine(sSys32, "drivers", lang, f + ".mui"), Path.Combine(dSys32, "drivers", lang, f + ".mui"), job)) files++;
                }
                foreach (string inf in WifiInfs)   // also by their own names, for INFs that Include= them
                    if (CopyMissing(Path.Combine(srcWin, "INF", inf), Path.Combine(dWin, "INF", inf), job)) files++;
                files += CopyTreeMissing(Path.Combine(srcWin, "L2Schemas"), Path.Combine(dWin, "L2Schemas"), job);
                // WlanSvc's data store (profiles, interface state). Created EMPTY - the source's saved networks are
                // deliberately not copied (their keys are bound to that PC, and they are private).
                try
                {
                    string pd = Path.Combine(Path.GetDirectoryName(dWin) ?? mnt, @"ProgramData\Microsoft\Wlansvc\Profiles\Interfaces");
                    Directory.CreateDirectory(pd);
                    job.Log("  created the WiFi data folder (ProgramData\\Microsoft\\Wlansvc).");
                }
                catch (Exception ex) { job.Log("  (could not create ProgramData\\Microsoft\\Wlansvc: " + ex.Message.Split('\r')[0] + ")"); }
                files += CopyTreeMissing(Path.Combine(srcWin, @"schemas\EAPHost"), Path.Combine(dWin, @"schemas\EAPHost"), job);
                files += CopyTreeMissing(Path.Combine(srcWin, @"schemas\EAPMethods"), Path.Combine(dWin, @"schemas\EAPMethods"), job);
                job.ThrowIfCancelled();
                int cats = CopyDriverCatalogs(job, sSys32, dSys32, newDrivers);
                job.Log("  files copied: " + files + " (" + newDrivers.Count + " driver(s), " + cats + " signing catalog(s)).");
                if (newDrivers.Count > 0 && cats == 0)
                    job.Log("  NOTE: no signing catalog was found for the copied drivers - WinPE may refuse to load them.");
                if (!File.Exists(Path.Combine(dSys32, "wlansvc.dll")) || !File.Exists(Path.Combine(dSys32, "wlancfg.dll")))
                    throw new IOException("the WLAN service files could not be copied into WinPE");

                // ---- 3. registry (WinPE SYSTEM + SOFTWARE hives) ----
                string dSysM = "DCPE_SYS_" + id, dSwM = "DCPE_SW_" + id;
                LoadHive(dSysM, Path.Combine(dSys32, @"config\SYSTEM"), loaded);
                LoadHive(dSwM, Path.Combine(dSys32, @"config\SOFTWARE"), loaded);
                string dCs = dSysM + "\\ControlSet001";
                try
                {
                    using (Microsoft.Win32.RegistryKey k = Hklm(dSysM + "\\Select", false))
                        if (k != null)
                        {
                            int cur = Convert.ToInt32(k.GetValue("Current", 1), CultureInfo.InvariantCulture);
                            if (cur > 0) dCs = dSysM + "\\ControlSet" + cur.ToString("000", CultureInfo.InvariantCulture);
                        }
                }
                catch (Exception) { }
                GraftWifiRegistry(job, srcSys, srcSw, dCs, dSwM, dSys32);

                job.Log("WiFi support grafted from " + srcName + ". (Experimental - in WinPE use the app's \"Connect to WiFi\" button. " +
                        "The WiFi adapter's own driver must also be in the image; if WiFi can't start, use a cable / USB tether.)");
            }
            finally
            {
                for (int i = loaded.Count - 1; i >= 0; i--) UnloadHive(job, loaded[i]);
                if (reMountTried) DiscardMount(reMnt);
                try { if (Directory.Exists(reHives)) Directory.Delete(reHives, true); } catch (Exception) { }
            }
        }
    }

    // Adds / removes a "DriveCloner Rescue" entry in THIS PC's own Windows Boot Manager menu. Picking it at startup loads the
    // rescue WinPE (the same boot.wim the rescue ISO contains) from the local disk into RAM - no USB needed.
    // How: boot.wim + boot.sdi are copied to <drive>\DriveClonerBoot\, a BCD "device options" object describes the RAM disk
    // (where boot.sdi is), and an OS-loader entry boots winload from inside the WIM (ramdisk=[X:]\DriveClonerBoot\boot.wim,
    // {options}; winpe yes). This is the mechanism Windows' own Recovery Environment uses.
    // Limits: the boot manager cannot read a WIM from a BitLocker-encrypted volume, so the files are only ever put on an
    // unencrypted NTFS drive. The whole WIM is in RAM once started, so the internal disk is not in use and can be imaged,
    // restored or cloned (erasing it also removes this menu entry, of course).
    internal static class BootMenu
    {
        public const string FolderName = "DriveClonerBoot";
        public const string Description = "DriveCloner Rescue";
        private const string OptionsDescription = "DriveCloner Rescue (RAM disk options)";
        private const string StateName = "bootmenu.txt";

        private static string BcdEdit { get { return Path.Combine(Environment.SystemDirectory, "bcdedit.exe"); } }

        public sealed class State
        {
            public string Folder;
            public int OldTimeout = -1;   // the boot-menu timeout before DriveCloner raised it (-1 = it was not changed)
            public string AppStamp = "";  // which DriveCloner.exe was put into the rescue image (see Stamp)
        }

        // Identifies a build of DriveCloner.exe (size + last-write time), to notice when the rescue image holds an older one.
        public static string Stamp(string exe)
        {
            try
            {
                FileInfo fi = new FileInfo(exe);
                return fi.Length.ToString(CultureInfo.InvariantCulture) + "-" + fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception) { return ""; }
        }

        // Startup health check. Returns null when there is no entry or all is well; otherwise what is wrong.
        // broken = the entry cannot boot (its files are gone); otherwise it is only out of date.
        public static string Upkeep(string appExe, out bool broken)
        {
            broken = false;
            try
            {
                List<string> loaders = new List<string>(), options = new List<string>();
                FindEntries(loaders, options);
                if (loaders.Count == 0) return null;
                State s = Find();
                if (s == null || !File.Exists(Path.Combine(s.Folder, "boot.wim")) || !File.Exists(Path.Combine(s.Folder, "boot.sdi")))
                {
                    broken = true;
                    return "The \"" + Description + "\" boot-menu entry exists, but its files (" + FolderName + "\\boot.wim / boot.sdi) are missing, so it cannot start.";
                }
                if (s.AppStamp.Length > 0 && s.AppStamp != Stamp(appExe))
                    return "The \"" + Description + "\" boot-menu entry holds an OLDER DriveCloner than this one.";
                return null;
            }
            catch (Exception) { return null; }
        }

        // Runs bcdedit; returns its output, or null when it failed and must == false.
        private static string Bcd(string args, bool must)
        {
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(BcdEdit, args, null, null, o);
            string text;
            lock (o) text = o.ToString();
            if (rc != 0 && must)
                throw new IOException("Changing the boot menu failed (bcdedit " + args + ", code " + rc + "): " + Proc.Tail(o, 3));
            return rc == 0 ? text : null;
        }

        private static string NewGuidFrom(string bcdOutput, string what)
        {
            Match m = Regex.Match(bcdOutput ?? "", @"\{[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\}");
            if (!m.Success) throw new IOException("Windows did not report the new boot entry (" + what + ").");
            return m.Value;
        }

        // True when this Windows was started by UEFI firmware (its loader is winload.efi), false for legacy BIOS.
        public static bool IsUefi()
        {
            string text = Bcd("/enum {current}", true);
            Match m = Regex.Match(text, @"(?im)^path\s+(\S+)");   // element names are not localized
            if (!m.Success) throw new IOException("Could not read this PC's boot configuration (no loader path in bcdedit /enum {current}).");
            return m.Groups[1].Value.EndsWith(".efi", StringComparison.OrdinalIgnoreCase);
        }

        // Drive letters whose volume is BitLocker / device-encrypted (fully, partly, or protected). Empty if it cannot be read.
        public static HashSet<char> EncryptedDrives()
        {
            HashSet<char> set = new HashSet<char>();
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(@"root\CIMV2\Security\MicrosoftVolumeEncryption",
                                                                                 "SELECT * FROM Win32_EncryptableVolume"))
                    foreach (ManagementObject mo in s.Get())
                    {
                        string dl = mo["DriveLetter"] as string;
                        if (string.IsNullOrEmpty(dl)) continue;
                        int prot = 0, conv = 0;
                        try { prot = Convert.ToInt32(mo["ProtectionStatus"], CultureInfo.InvariantCulture); } catch (Exception) { }
                        try { conv = Convert.ToInt32(mo["ConversionStatus"], CultureInfo.InvariantCulture); } catch (Exception) { }
                        if (prot != 0 || conv != 0) set.Add(char.ToUpperInvariant(dl[0]));
                    }
            }
            catch (Exception) { }
            return set;
        }

        // An unencrypted, local NTFS drive with enough room: the Windows drive when possible, else another fixed drive.
        // Returns its root ("C:\") or null, with the reason in why.
        public static string PickTargetDrive(long needBytes, HashSet<char> encrypted, out string why)
        {
            why = null;
            string sys = Path.GetPathRoot(Environment.SystemDirectory);
            List<string> order = new List<string>();
            order.Add(sys);
            foreach (DriveInfo di in DriveInfo.GetDrives())
                if (!string.Equals(di.Name, sys, StringComparison.OrdinalIgnoreCase)) order.Add(di.Name);
            bool sysEncrypted = false, sysFull = false;
            foreach (string root in order)
            {
                try
                {
                    DriveInfo di = new DriveInfo(root);
                    bool isSys = string.Equals(root, sys, StringComparison.OrdinalIgnoreCase);
                    if (!di.IsReady || di.DriveType != DriveType.Fixed) continue;
                    if (!string.Equals(di.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)) continue;
                    if (encrypted.Contains(char.ToUpperInvariant(root[0]))) { if (isSys) sysEncrypted = true; continue; }
                    if (di.AvailableFreeSpace < needBytes) { if (isSys) sysFull = true; continue; }
                    return root;
                }
                catch (Exception) { }
            }
            if (sysEncrypted)
                why = "Drive " + sys.Substring(0, 2) + " is BitLocker / device-encrypted, and the Windows Boot Manager cannot load the rescue image " +
                      "from an encrypted drive. There is no other unencrypted internal NTFS drive with " + Util.Size(needBytes) + " free.\r\n\r\n" +
                      "Use the rescue USB instead (Build rescue ISO, then add it to a Ventoy drive).";
            else if (sysFull)
                why = "Drive " + sys.Substring(0, 2) + " needs about " + Util.Size(needBytes) + " free for the rescue image.";
            else
                why = "No suitable local NTFS drive with " + Util.Size(needBytes) + " free was found.";
            return null;
        }

        // boot.sdi that goes with a boot.wim: the ADK copy next to it, else the one every Windows installation carries.
        public static string ResolveSdi(string bootWim, bool uefi)
        {
            List<string> cands = new List<string>();
            try
            {
                string media = Path.GetDirectoryName(Path.GetDirectoryName(bootWim) ?? "") ?? "";
                if (media.Length > 0) cands.Add(Path.Combine(media, @"boot\boot.sdi"));
                cands.Add(Path.Combine(Path.GetDirectoryName(bootWim) ?? "", "boot.sdi"));
            }
            catch (Exception) { }
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            cands.Add(Path.Combine(win, uefi ? @"Boot\DVD\EFI\boot.sdi" : @"Boot\DVD\PCAT\boot.sdi"));
            cands.Add(Path.Combine(win, uefi ? @"Boot\DVD\PCAT\boot.sdi" : @"Boot\DVD\EFI\boot.sdi"));
            foreach (string c in cands)
                try { if (File.Exists(c)) return c; } catch (Exception) { }
            return null;
        }

        // The boot.wim left by the last successful "Build rescue ISO" (<drive>\DriveClonerPE\pe\media\sources\boot.wim).
        // A build that is still mounted / was interrupted (non-empty mount folder) is not offered.
        public static string FindBuiltBootWim()
        {
            string best = null; DateTime bestTime = DateTime.MinValue;
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady) continue;
                    string work = Path.Combine(di.Name, "DriveClonerPE");
                    string wim = Path.Combine(work, @"pe\media\sources\boot.wim");
                    if (!File.Exists(wim)) continue;
                    string mnt = Path.Combine(work, "mount");
                    if (Directory.Exists(mnt) && Directory.GetFileSystemEntries(mnt).Length > 0) continue;
                    DateTime t = File.GetLastWriteTime(wim);
                    if (t > bestTime) { bestTime = t; best = wim; }
                }
                catch (Exception) { }
            }
            return best;
        }

        // Copies \sources\boot.wim and \boot\boot.sdi out of a rescue ISO.
        public static void ExtractFromIso(Job job, string iso, string destWim, string destSdi)
        {
            job.Log("Opening " + iso + "...");
            string o = Ps.Must(
                "$p = " + Ps.Q(iso) + "\r\n" +
                "$img = Mount-DiskImage -ImagePath $p -PassThru\r\n" +
                "$l = ''\r\n" +
                "for($i = 0; $i -lt 30 -and -not $l; $i++){\r\n" +
                "  $v = Get-DiskImage -ImagePath $p | Get-Volume\r\n" +
                "  if($v -and $v.DriveLetter){ $l = [string]$v.DriveLetter } else { Start-Sleep -Milliseconds 500 }\r\n" +
                "}\r\n" +
                "'LETTER=' + $l\r\n", null, 120000, "Could not open the ISO " + iso + ".");
            try
            {
                Match m = Regex.Match(o, @"LETTER=([A-Za-z])");
                if (!m.Success) throw new IOException("Windows opened the ISO but gave it no drive letter.");
                string root = char.ToUpperInvariant(m.Groups[1].Value[0]) + ":\\";
                string wim = Path.Combine(root, @"sources\boot.wim");
                string sdi = Path.Combine(root, @"boot\boot.sdi");
                if (!File.Exists(wim))
                    throw new IOException("That ISO has no \\sources\\boot.wim - it is not a DriveCloner rescue ISO. Use \"Build rescue ISO\" first.");
                File.Copy(wim, destWim, true);
                File.SetAttributes(destWim, FileAttributes.Normal);
                if (File.Exists(sdi)) { File.Copy(sdi, destSdi, true); File.SetAttributes(destSdi, FileAttributes.Normal); }
            }
            finally
            {
                try { Ps.Must("Dismount-DiskImage -ImagePath " + Ps.Q(iso) + " | Out-Null", null, 60000, "Could not close the ISO."); }
                catch (Exception ex) { job.Log("Note: " + ex.Message.Split('\r')[0]); }
            }
        }

        // Makes sure the WIM really is a DriveCloner rescue image and puts the CURRENT DriveCloner.exe into it, so the
        // rescue environment always runs the same version (and features) as the app that created the menu entry.
        private static void RefreshAppInWim(Job job, string wim, string folder, string appExe)
        {
            string mnt = Path.Combine(folder, "mount");
            string dism = WinPeBuilder.BestDism;
            WinPeBuilder.DiscardStaleMount(mnt);
            Directory.CreateDirectory(mnt);
            job.Begin("Checking the rescue image and putting the current DriveCloner into it", 0);
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(dism, "/English /Mount-Image /ImageFile:\"" + wim + "\" /Index:1 /MountDir:\"" + mnt + "\"", null, null, o);
            if (rc != 0)
            {
                WinPeBuilder.DiscardStaleMount(mnt);
                throw new IOException("The rescue image could not be opened to check it (DISM code " + rc + "): " + Proc.Tail(o, 3));
            }
            bool commit = false;
            string problem = null;
            try
            {
                string sys32 = Path.Combine(mnt, @"Windows\System32");
                if (!File.Exists(Path.Combine(sys32, "winload.efi")) && !File.Exists(Path.Combine(sys32, @"boot\winload.efi")) &&
                    !File.Exists(Path.Combine(sys32, @"boot\winload.exe")))
                    problem = "it is not a bootable Windows PE image";
                else if (!Directory.Exists(Path.Combine(mnt, @"Windows\Microsoft.NET\Framework64")))
                    problem = "it has no .NET Framework inside, so DriveCloner cannot run in it";
                else if (!File.Exists(Path.Combine(sys32, @"WindowsPowerShell\v1.0\powershell.exe")))
                    problem = "it has no PowerShell inside, which most DriveCloner features need";
                if (problem == null)
                {
                    string appDir = Path.Combine(mnt, "DriveCloner");
                    Directory.CreateDirectory(appDir);
                    File.Copy(appExe, Path.Combine(appDir, "DriveCloner.exe"), true);
                    string side = Path.GetDirectoryName(appExe) ?? ".";
                    foreach (string extra in new string[] { "chntpw.exe" })
                        if (File.Exists(Path.Combine(side, extra))) File.Copy(Path.Combine(side, extra), Path.Combine(appDir, extra), true);
                    string startnet = Path.Combine(sys32, "startnet.cmd");
                    string cur = File.Exists(startnet) ? File.ReadAllText(startnet) : "";
                    if (cur.IndexOf("DriveCloner.exe", StringComparison.OrdinalIgnoreCase) < 0)
                        File.WriteAllText(startnet, "wpeinit\r\nstart \"DriveCloner\" /wait \"%SystemDrive%\\DriveCloner\\DriveCloner.exe\"\r\ncmd.exe\r\n");
                    commit = true;
                }
            }
            finally
            {
                StringBuilder uo = new StringBuilder();
                int urc = Proc.Run(dism, "/English /Unmount-Image /MountDir:\"" + mnt + "\" " + (commit ? "/Commit" : "/Discard"), null, null, uo);
                if (urc != 0 && commit)
                {
                    WinPeBuilder.DiscardStaleMount(mnt);
                    problem = "the updated image could not be saved (DISM code " + urc + "): " + Proc.Tail(uo, 2);
                }
                try { if (Directory.Exists(mnt)) Directory.Delete(mnt, true); } catch (Exception) { }
            }
            if (problem != null)
                throw new IOException("That boot.wim cannot be used as the DriveCloner rescue environment: " + problem +
                                      ".\r\n\r\nUse \"Build rescue ISO\" first, then add that image.");
            job.Log("The rescue image was checked and now contains this version of DriveCloner.");
        }

        public static State Find()
        {
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady || di.DriveType != DriveType.Fixed) continue;
                    string folder = Path.Combine(di.Name, FolderName);
                    if (!Directory.Exists(folder)) continue;
                    State s = new State();
                    s.Folder = folder;
                    string file = Path.Combine(folder, StateName);
                    if (File.Exists(file))
                        foreach (string line in File.ReadAllLines(file))
                        {
                            int eq = line.IndexOf('=');
                            if (eq <= 0) continue;
                            if (line.Substring(0, eq).Trim() == "timeout") int.TryParse(line.Substring(eq + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out s.OldTimeout);
                            if (line.Substring(0, eq).Trim() == "app") s.AppStamp = line.Substring(eq + 1).Trim();
                        }
                    return s;
                }
                catch (Exception) { }
            }
            return null;
        }

        // Identifiers of every BCD object DriveCloner created (found by description, so nothing depends on a saved file).
        // loaders = the menu entries, options = their RAM-disk option objects.
        public static void FindEntries(List<string> loaders, List<string> options)
        {
            string all = Bcd("/enum all /v", true);
            foreach (string block in Regex.Split(all.Replace("\r", ""), @"\n\s*\n"))
            {
                Match d = Regex.Match(block, @"(?im)^description\s+(.+?)\s*$");
                if (!d.Success) continue;
                string desc = d.Groups[1].Value;
                Match id = Regex.Match(block, @"\{[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\}");   // the identifier is the first GUID of a block
                if (!id.Success) continue;
                if (string.Equals(desc, OptionsDescription, StringComparison.OrdinalIgnoreCase)) { if (!options.Contains(id.Value)) options.Add(id.Value); }
                else if (string.Equals(desc, Description, StringComparison.OrdinalIgnoreCase)) { if (!loaders.Contains(id.Value)) loaders.Add(id.Value); }
            }
        }

        public static bool Installed()
        {
            try
            {
                List<string> l = new List<string>(), o = new List<string>();
                FindEntries(l, o);
                return l.Count > 0;
            }
            catch (Exception) { return false; }
        }

        // Adds (or replaces) the menu entry. bootWim / bootSdi are already inside folder. Returns the entry's identifier.
        public static string Add(Job job, string folder, string appExe)
        {
            string wim = Path.Combine(folder, "boot.wim");
            string sdi = Path.Combine(folder, "boot.sdi");
            if (!File.Exists(wim)) throw new IOException("boot.wim is missing in " + folder + ".");
            if (!File.Exists(sdi)) throw new IOException("boot.sdi is missing in " + folder + ".");
            bool uefi = IsUefi();

            RefreshAppInWim(job, wim, folder, appExe);

            job.Begin("Adding \"" + Description + "\" to this PC's boot menu", 0);
            // remove entries from an earlier setup first (the files were already replaced by the caller)
            List<string> oldL = new List<string>(), oldO = new List<string>();
            FindEntries(oldL, oldO);
            foreach (string g in oldL) Bcd("/delete " + g + " /cleanup", false);
            foreach (string g in oldO) Bcd("/delete " + g, false);

            string drive = folder.Substring(0, 2);                      // "C:"
            string rel = folder.Substring(2).TrimEnd('\\');             // "\DriveClonerBoot"
            string opt = null, entry = null;
            int oldTimeout = -1;
            State prev = Find();
            if (prev != null) oldTimeout = prev.OldTimeout;             // keep the ORIGINAL timeout across re-adds
            try
            {
                opt = NewGuidFrom(Bcd("/create /d \"" + OptionsDescription + "\" /device", true), "RAM disk options");
                Bcd("/set " + opt + " ramdisksdidevice partition=" + drive, true);
                Bcd("/set " + opt + " ramdisksdipath " + rel + "\\boot.sdi", true);

                entry = NewGuidFrom(Bcd("/create /d \"" + Description + "\" /application osloader", true), "menu entry");
                string ram = "ramdisk=[" + drive + "]" + rel + "\\boot.wim," + opt;
                Bcd("/set " + entry + " device " + ram, true);
                Bcd("/set " + entry + " osdevice " + ram, true);
                Bcd("/set " + entry + " path \\windows\\system32\\boot\\" + (uefi ? "winload.efi" : "winload.exe"), true);
                Bcd("/set " + entry + " systemroot \\windows", true);
                Bcd("/set " + entry + " winpe yes", true);
                Bcd("/set " + entry + " detecthal yes", true);
                Bcd("/set " + entry + " nx OptIn", false);
                Bcd("/set " + entry + " locale en-US", false);
                Bcd("/set " + entry + " inherit {bootloadersettings}", false);
                Bcd("/displayorder " + entry + " /addlast", true);

                // the menu only appears when its timeout is long enough to react
                string mgr = Bcd("/enum {bootmgr}", false);
                Match t = Regex.Match(mgr ?? "", @"(?im)^timeout\s+(\d+)");
                int cur = t.Success ? int.Parse(t.Groups[1].Value, CultureInfo.InvariantCulture) : -1;
                if (cur < 5)
                {
                    if (Bcd("/timeout 10", false) != null)
                    {
                        if (oldTimeout < 0 && cur >= 0) oldTimeout = cur;
                        job.Log("The boot-menu wait was " + (cur >= 0 ? cur + " s" : "not set") + " - set to 10 s so the menu can be used.");
                    }
                }
            }
            catch (Exception)
            {
                if (entry != null) Bcd("/delete " + entry + " /cleanup", false);
                if (opt != null) Bcd("/delete " + opt, false);
                throw;
            }

            try
            {
                File.WriteAllLines(Path.Combine(folder, StateName), new string[]
                {
                    "entry=" + entry, "options=" + opt, "timeout=" + oldTimeout.ToString(CultureInfo.InvariantCulture),
                    "app=" + Stamp(appExe)
                });
                File.WriteAllText(Path.Combine(folder, "README.txt"),
                    "This folder holds the DriveCloner Rescue environment that is started from this PC's boot menu.\r\n" +
                    "Do not delete it by hand: open DriveCloner -> \"Boot USB (multi-boot)\" tab -> \"Remove DriveCloner from boot menu\",\r\n" +
                    "which removes the menu entry and this folder together.\r\n");
            }
            catch (Exception ex) { job.Log("Note: could not write the setup notes: " + ex.Message.Split('\r')[0]); }
            job.Log("Boot menu entry " + entry + " created (" + (uefi ? "UEFI" : "legacy BIOS") + " loader, image on " + drive + ").");
            return entry;
        }

        // Removes every DriveCloner entry from the boot menu, restores the menu timeout and deletes the files.
        // Returns how many menu entries were removed.
        public static int Remove(Job job)
        {
            job.Begin("Removing \"" + Description + "\" from this PC's boot menu", 0);
            List<string> loaders = new List<string>(), options = new List<string>();
            FindEntries(loaders, options);
            foreach (string g in loaders)
            {
                Bcd("/delete " + g + " /cleanup", true);
                job.Log("Removed boot menu entry " + g + ".");
            }
            foreach (string g in options) Bcd("/delete " + g, false);

            State s = Find();
            if (s != null)
            {
                if (s.OldTimeout >= 0 && Bcd("/timeout " + s.OldTimeout.ToString(CultureInfo.InvariantCulture), false) != null)
                    job.Log("Boot-menu wait put back to " + s.OldTimeout + " s.");
                try
                {
                    WinPeBuilder.DiscardStaleMount(Path.Combine(s.Folder, "mount"));
                    foreach (string f in Directory.GetFiles(s.Folder)) { try { File.SetAttributes(f, FileAttributes.Normal); } catch (Exception) { } }
                    Directory.Delete(s.Folder, true);
                    job.Log("Deleted " + s.Folder + ".");
                }
                catch (Exception ex) { job.Log("Note: could not delete " + s.Folder + " (" + ex.Message.Split('\r')[0] + ") - delete it by hand."); }
            }
            return loaders.Count;
        }
    }

    // ------------------------------------------------------------------------------------
    //  OfflineHive, JobReport, DiskGate, Provisioning, DriverPacks, HardwareInventory, BitLocker, ImageLibrary
    // ------------------------------------------------------------------------------------

    // THE one place that loads / unloads an offline registry hive (reg.exe load/unload under HKLM).
    //  - never cancelable (a cancel between load and unload would leave the hive loaded and its disk undetachable);
    //  - readOnly loads a TEMPORARY COPY of the hive (+ its .LOG files), so nothing is written to the offline Windows and
    //    read-only media work; if the copy cannot be made it falls back to loading in place;
    //  - unload drops managed handles, retries, ALWAYS logs a failure, and removes the temporary copy.
    internal static class OfflineHive
    {
        private static readonly Dictionary<string, string> temps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static string RegExe { get { return Path.Combine(Environment.SystemDirectory, "reg.exe"); } }

        public static string Load(Job job, string hiveFile, string prefix, bool readOnly)
        {
            string mount = prefix + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string file = hiveFile;
            string tempDir = null;
            if (readOnly)
            {
                try
                {
                    tempDir = Path.Combine(Path.GetTempPath(), "dc_hive_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    Directory.CreateDirectory(tempDir);
                    string name = Path.GetFileName(hiveFile);
                    string copy = Path.Combine(tempDir, name);
                    File.Copy(hiveFile, copy, true);
                    File.SetAttributes(copy, FileAttributes.Normal);
                    foreach (string ext in new string[] { ".LOG", ".LOG1", ".LOG2" })   // pending transactions of an unclean shutdown
                    {
                        try
                        {
                            string l = hiveFile + ext;
                            if (File.Exists(l)) { File.Copy(l, copy + ext, true); File.SetAttributes(copy + ext, FileAttributes.Normal); }
                        }
                        catch (Exception) { }
                    }
                    file = copy;
                }
                catch (Exception)
                {
                    try { if (tempDir != null && Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch (Exception) { }
                    tempDir = null;
                    file = hiveFile;   // could not copy: load in place
                }
            }
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(RegExe, "load HKLM\\" + mount + " \"" + file + "\"", null, null, o);
            if (rc != 0)
            {
                try { if (tempDir != null) Directory.Delete(tempDir, true); } catch (Exception) { }
                throw new IOException("Failed to mount the offline " + Path.GetFileName(hiveFile) + " hive (reg load exit " + rc + "): " + Proc.Tail(o, 4));
            }
            if (tempDir != null) lock (temps) temps[mount] = tempDir;
            return mount;
        }

        // Like Load, but returns null instead of throwing.
        public static string TryLoad(Job job, string hiveFile, string prefix, bool readOnly)
        {
            try { return Load(job, hiveFile, prefix, readOnly); }
            catch (Exception ex)
            {
                if (job != null) job.Log("Note: " + ex.Message.Split('\r')[0]);
                return null;
            }
        }

        public static bool Unload(Job job, string mount)
        {
            if (string.IsNullOrEmpty(mount)) return true;
            int rc = -1;
            for (int i = 0; i < 4 && rc != 0; i++)
            {
                if (i > 0) Thread.Sleep(600);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                StringBuilder o = new StringBuilder();
                try { rc = Proc.Run(RegExe, "unload HKLM\\" + mount, null, null, o); } catch (Exception) { rc = -1; }
            }
            if (rc != 0 && job != null)
                job.Log("Warning: could not unload the offline registry hive HKLM\\" + mount + " (reg unload exit " + rc +
                        "); it stays loaded until reboot and can keep its disk from detaching.");
            string tempDir = null;
            lock (temps) { if (temps.TryGetValue(mount, out tempDir)) temps.Remove(mount); }
            if (tempDir != null && rc == 0) { try { Directory.Delete(tempDir, true); } catch (Exception) { } }
            return rc == 0;
        }

        // Load, run, always unload.
        public static void With(Job job, string hiveFile, string prefix, bool readOnly, Action<string> act)
        {
            string mount = Load(job, hiveFile, prefix, readOnly);
            try { act(mount); }
            finally { Unload(job, mount); }
        }
    }

    // Writes one report per finished operation (what / when / source / target / result + the full log) and keeps a
    // running jobs.csv, so there is a record that a machine was imaged. Files live in <AppDir>\reports and can be
    // exported (copied) from the Tools tab.
    internal static class JobReport
    {
        public static string Folder
        {
            get
            {
                string d = Path.Combine(Ventoy.AppDir, "reports");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        private static string Safe(string s)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in s ?? "")
            {
                if (char.IsLetterOrDigit(c)) sb.Append(c);
                else if (sb.Length > 0 && sb[sb.Length - 1] != '-') sb.Append('-');
                if (sb.Length >= 40) break;
            }
            return sb.ToString().Trim('-');
        }

        public static string Csv(string s)
        {
            s = (s ?? "").Replace("\r", " ").Replace("\n", " ");
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        private static string NoteValue(List<KeyValuePair<string, string>> notes, string key)
        {
            StringBuilder sb = new StringBuilder();
            foreach (KeyValuePair<string, string> n in notes)
                if (string.Equals(n.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    if (sb.Length > 0) sb.Append("; ");
                    sb.Append(n.Value);
                }
            return sb.ToString();
        }

        // Returns the report's path, or null when it could not be written. redact is applied to every log line.
        public static string Write(Job job, Func<string, string> redact)
        {
            try
            {
                DateTime end = DateTime.Now;
                string result = job.Error != null ? "FAILED" : (job.Cancelled ? "CANCELLED" : "OK");
                string what = job.FirstPhase.Length > 0 ? job.FirstPhase : "Operation";
                List<KeyValuePair<string, string>> notes = job.Notes();
                string file = Path.Combine(Folder, job.Started.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Safe(what) + "-" + result + ".txt");

                StringBuilder sb = new StringBuilder();
                sb.Append("DriveCloner job report\r\n======================\r\n");
                sb.Append("Operation : ").Append(what).Append("\r\n");
                sb.Append("Result    : ").Append(result).Append("\r\n");
                sb.Append("Started   : ").Append(job.Started.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append("\r\n");
                sb.Append("Finished  : ").Append(end.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append("\r\n");
                sb.Append("Duration  : ").Append(((long)(end - job.Started).TotalSeconds).ToString(CultureInfo.InvariantCulture)).Append(" s\r\n");
                sb.Append("Machine   : ").Append(Environment.MachineName).Append(WinPeBuilder.IsWinPe() ? "  (rescue environment)" : "").Append("\r\n");
                foreach (KeyValuePair<string, string> n in notes)
                    sb.Append((n.Key + "          ").Substring(0, 10)).Append(": ").Append(n.Value).Append("\r\n");
                if (job.Error != null) sb.Append("\r\nERROR\r\n-----\r\n").Append(redact(job.Error)).Append("\r\n");
                if (job.Summary != null) sb.Append("\r\nSUMMARY\r\n-------\r\n").Append(redact(job.Summary)).Append("\r\n");
                sb.Append("\r\nLOG\r\n---\r\n");
                foreach (string line in job.History()) sb.Append(redact(line)).Append("\r\n");
                File.WriteAllText(file, sb.ToString(), Encoding.UTF8);

                string csv = Path.Combine(Folder, "jobs.csv");
                bool fresh = !File.Exists(csv);
                StringBuilder row = new StringBuilder();
                if (fresh) row.Append("Started,Finished,Seconds,Machine,Operation,Result,Source,Target,Hash,Error,Report\r\n");
                row.Append(Csv(job.Started.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))).Append(',')
                   .Append(Csv(end.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))).Append(',')
                   .Append(((long)(end - job.Started).TotalSeconds).ToString(CultureInfo.InvariantCulture)).Append(',')
                   .Append(Csv(Environment.MachineName)).Append(',').Append(Csv(what)).Append(',').Append(result).Append(',')
                   .Append(Csv(NoteValue(notes, "Source"))).Append(',').Append(Csv(NoteValue(notes, "Target"))).Append(',')
                   .Append(Csv(NoteValue(notes, "Hash"))).Append(',')
                   .Append(Csv(job.Error != null ? redact(job.Error.Split('\r')[0]) : "")).Append(',')
                   .Append(Csv(Path.GetFileName(file))).Append("\r\n");
                File.AppendAllText(csv, row.ToString(), Encoding.UTF8);
                return file;
            }
            catch (Exception) { return null; }
        }
    }

    // THE shared gate in front of every action that erases or repartitions a disk. It shows the disk's model, serial
    // number, size and partitions, and the user must type the DISK NUMBER to continue. Before the dialog is even shown
    // it REFUSES: the disk Windows is running from, the disk DriveCloner itself (or the rescue boot media) is on, the
    // disk that holds the source image, a disk that changed since it was picked, and - when an expected model / size is
    // given (deployment recipes) - any disk that does not match.
    internal sealed class DiskGate : Form
    {
        private readonly TextBox box = new TextBox();
        private readonly Button ok = new Button();

        private static bool HasLetter(DiskInfo d, char letter)
        {
            letter = char.ToUpperInvariant(letter);
            foreach (PartInfo p in d.Parts) if (p.Letter != '\0' && char.ToUpperInvariant(p.Letter) == letter) return true;
            return false;
        }

        private static char LetterOf(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return '\0';
                string root = Path.GetPathRoot(Path.GetFullPath(path));
                if (root != null && root.Length >= 2 && root[1] == ':') return char.ToUpperInvariant(root[0]);
            }
            catch (Exception) { }
            return '\0';
        }

        // The drive WinPE was started from (when it is a real drive), as WinPE records it. '\0' when unknown.
        private static char PeBootLetter()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control"))
                {
                    if (k == null) return '\0';
                    string v = k.GetValue("PEBootRamdiskSourceDrive") as string;
                    if (!string.IsNullOrEmpty(v) && v.Length >= 2 && v[1] == ':') return char.ToUpperInvariant(v[0]);
                }
            }
            catch (Exception) { }
            return '\0';
        }

        // null = this disk may be erased; otherwise the reason it must not be.
        // expectModel (substring, case-insensitive) and expectSize (bytes, 2% tolerance) are optional: null / 0 = not checked.
        public static string Refusal(DiskInfo picked, string sourcePath, string expectModel, long expectSize)
        {
            if (picked == null) return "No disk was chosen.";
            DiskInfo now;
            try { now = Inventory.Find(picked.Number); }
            catch (Exception ex) { return "The disks could not be re-read (" + ex.Message.Split('\r')[0] + ")."; }
            if (now == null) return "Disk " + picked.Number + " is no longer connected.";
            if (now.Identity != picked.Identity)
                return "Disk " + picked.Number + " is not the drive that was picked any more (drives were plugged or unplugged). Refresh and pick again.";
            if (now.HostsWindows) return "Disk " + now.Number + " is the disk this Windows is running from.";
            char exe = LetterOf(Application.ExecutablePath);
            if (exe != '\0' && HasLetter(now, exe))
                return "Disk " + now.Number + " holds DriveCloner itself (" + exe + ":) - it is the boot / rescue drive.";
            char pe = PeBootLetter();
            if (pe != '\0' && HasLetter(now, pe))
                return "Disk " + now.Number + " is the drive this rescue environment was started from (" + pe + ":).";
            char src = LetterOf(sourcePath);
            if (src != '\0' && HasLetter(now, src))
                return "Disk " + now.Number + " holds the source image (" + sourcePath + "). Erasing it would destroy the image.";
            if (!string.IsNullOrEmpty(expectModel) && (now.Name ?? "").IndexOf(expectModel.Trim(), StringComparison.OrdinalIgnoreCase) < 0)
                return "Disk " + now.Number + " is \"" + now.Name + "\", not the expected model \"" + expectModel + "\".";
            if (expectSize > 0 && Math.Abs(now.Size - expectSize) > expectSize / 50)
                return "Disk " + now.Number + " is " + Util.Size(now.Size) + ", not the expected " + Util.Size(expectSize) + ".";
            return null;
        }

        public static string Describe(DiskInfo d)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("Disk number : ").Append(d.Number).Append("\r\n");
            sb.Append("Model       : ").Append(d.Name.Length > 0 ? d.Name : "(unknown)").Append("\r\n");
            sb.Append("Serial      : ").Append(string.IsNullOrEmpty(d.Serial) ? "(none reported)" : d.Serial.Trim()).Append("\r\n");
            sb.Append("Size        : ").Append(Util.Size(d.Size)).Append("   (").Append(d.Bus);
            if (d.Style.Length > 0) sb.Append(", ").Append(d.Style);
            sb.Append(")\r\n");
            sb.Append("Partitions  : ");
            if (d.Parts.Count == 0) sb.Append("(none)\r\n");
            else
            {
                sb.Append("\r\n");
                foreach (PartInfo p in d.Parts)
                    sb.Append("   ").Append(p.Number).Append(":  ").Append(p.Letter != '\0' ? p.Letter + ":" : "--")
                      .Append("  ").Append(Util.Size(p.Size)).Append(p.Label.Length > 0 ? "  \"" + p.Label + "\"" : "").Append("\r\n");
            }
            return sb.ToString();
        }

        private DiskGate(DiskInfo disk, string heading, string details, string title, string okText)
        {
            Text = title ?? "Confirm - this erases a drive";
            Font = new Font("Segoe UI", Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(600, 470);

            Label head = new Label();
            head.Text = heading;
            head.Font = new Font(Font, FontStyle.Bold);
            head.ForeColor = Color.Firebrick;
            head.SetBounds(14, 12, 572, 22);

            TextBox info = new TextBox();
            info.Multiline = true; info.ReadOnly = true; info.ScrollBars = ScrollBars.Vertical; info.TabStop = false;
            info.Font = new Font("Consolas", Ui.Pt(9f));
            info.BackColor = SystemColors.Window;
            info.Text = Describe(disk);
            info.SetBounds(14, 40, 572, 150);

            TextBox body = new TextBox();
            body.Multiline = true; body.ReadOnly = true; body.ScrollBars = ScrollBars.Vertical; body.TabStop = false;
            body.BorderStyle = BorderStyle.None; body.BackColor = SystemColors.Control;
            body.Text = details;
            body.SetBounds(14, 198, 572, 178);

            Label ask = new Label();
            ask.Text = "To continue, type the DISK NUMBER shown above:";
            ask.SetBounds(14, 390, 300, 20);
            box.SetBounds(318, 387, 80, 23);
            string need = disk.Number.ToString(CultureInfo.InvariantCulture);
            box.TextChanged += delegate { ok.Enabled = box.Text.Trim() == need; };

            ok.Text = okText ?? "Erase and continue";
            ok.Enabled = false;
            ok.DialogResult = DialogResult.OK;
            ok.SetBounds(270, 428, 220, 30);
            Button cancel = new Button();
            cancel.Text = "Cancel";
            cancel.DialogResult = DialogResult.Cancel;
            cancel.SetBounds(498, 428, 88, 30);

            Controls.AddRange(new Control[] { head, info, body, ask, box, ok, cancel });
            AcceptButton = ok;
            CancelButton = cancel;
            ActiveControl = box;
            Ui.Fit(this);
        }

        // Runs the refusal checks, then shows the dialog. True only when the user typed the disk number and pressed OK.
        public static bool Confirm(IWin32Window owner, DiskInfo disk, string heading, string details, string sourcePath)
        {
            return Confirm(owner, disk, heading, details, sourcePath, null, 0);
        }

        public static bool Confirm(IWin32Window owner, DiskInfo disk, string heading, string details, string sourcePath, string expectModel, long expectSize)
        {
            return Confirm(owner, disk, heading, details, sourcePath, expectModel, expectSize, null, null);
        }

        // title / okText: wording for actions that are not a plain "erase" (e.g. "remove partitions, then convert").
        public static bool Confirm(IWin32Window owner, DiskInfo disk, string heading, string details, string sourcePath, string expectModel, long expectSize,
                                   string title, string okText)
        {
            string no = Refusal(disk, sourcePath, expectModel, expectSize);
            if (no != null)
            {
                MessageBox.Show(owner, "DriveCloner will not change that disk:\r\n\r\n" + no, "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Stop);
                return false;
            }
            using (DiskGate dlg = new DiskGate(disk, heading, details, title, okText))
                return dlg.ShowDialog(owner) == DialogResult.OK;
        }
    }

    // Second, independent confirmation for the EXPERIMENTAL destructive tools: the user must type an exact word.
    internal sealed class TypedConfirm : Form
    {
        private TypedConfirm(string title, string text, string word)
        {
            Text = title;
            Font = new Font("Segoe UI", Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(520, 250);
            Label body = new Label(); body.Text = text; body.SetBounds(14, 12, 492, 150);
            Label ask = new Label(); ask.Text = "Type  " + word + "  to continue:"; ask.Font = new Font(Font, FontStyle.Bold);
            ask.ForeColor = Color.Firebrick; ask.SetBounds(14, 172, 220, 20);
            TextBox box = new TextBox(); box.SetBounds(240, 169, 120, 23);
            Button ok = new Button(); ok.Text = "Continue"; ok.Enabled = false; ok.DialogResult = DialogResult.OK; ok.SetBounds(326, 208, 86, 30);
            Button cancel = new Button(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(420, 208, 86, 30);
            box.TextChanged += delegate { ok.Enabled = box.Text.Trim() == word; };   // exact, case-sensitive
            Controls.AddRange(new Control[] { body, ask, box, ok, cancel });
            AcceptButton = ok; CancelButton = cancel; ActiveControl = box;
            Ui.Fit(this);
        }

        public static bool Ask(IWin32Window owner, string title, string text, string word)
        {
            using (TypedConfirm f = new TypedConfirm(title, text, word))
                return f.ShowDialog(owner) == DialogResult.OK;
        }
    }

    // What to do to a freshly restored Windows so it sets itself up without a person at the keyboard.
    // Passwords are held in memory only (never saved to DriveCloner's settings).
    internal sealed class ProvisionOptions
    {
        public bool Enabled;
        public string NamePattern = "*";       // "*" = Windows picks a random name. Tokens: %SERIAL% %ASSET% %RAND4%
        public string AssetTag = "";
        public string AdminUser = "";
        public string AdminPassword = "";
        public string Locale = "";             // e.g. en-US; empty = ask during setup
        public string TimeZone = "";           // e.g. "Pacific Standard Time"; empty = leave
        public bool SkipOobe = true;
        public string Domain = "";
        public string DomainUser = "";
        public string DomainPassword = "";
        public string DomainOu = "";
        public string PpkgPath = "";
        public string ScriptsFolder = "";      // post-image tasks: every .cmd / .bat / .ps1 in it runs once at first boot
        public bool DriverPack = true;         // inject the driver pack that matches THIS PC's model
    }

    internal static class Provisioning
    {
        public static readonly ProvisionOptions Current = new ProvisionOptions();

        private static string X(string s)
        {
            return (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
        }

        public static string BiosSerial()
        {
            return HardwareInventory.First(@"root\CIMV2", "SELECT SerialNumber FROM Win32_BIOS", "SerialNumber");
        }

        // Turns the pattern into a valid NetBIOS name (max 15 of A-Z 0-9 -), or "*" for "let Windows pick".
        public static string ResolveName(ProvisionOptions o)
        {
            string p = (o.NamePattern ?? "").Trim();
            if (p.Length == 0 || p.IndexOf('*') >= 0) return "*";
            string serial = BiosSerial();
            string rand = Guid.NewGuid().ToString("N").Substring(0, 4).ToUpperInvariant();
            p = Regex.Replace(p, "%SERIAL%", serial ?? "", RegexOptions.IgnoreCase);
            p = Regex.Replace(p, "%ASSET%", o.AssetTag ?? "", RegexOptions.IgnoreCase);
            p = Regex.Replace(p, "%RAND4%", rand, RegexOptions.IgnoreCase);
            StringBuilder sb = new StringBuilder();
            foreach (char c in p)
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-') sb.Append(char.ToUpperInvariant(c));
            string name = sb.ToString().Trim('-');
            if (name.Length > 15) name = name.Substring(name.Length - 15).TrimStart('-');   // keep the unique tail (serial)
            bool allDigits = name.Length > 0;
            foreach (char c in name) if (c < '0' || c > '9') allDigits = false;
            if (name.Length == 0 || allDigits) return "*";
            return name;
        }

        private static string Arch(string winRoot)
        {
            string w = Path.Combine(winRoot, "Windows");
            if (Directory.Exists(Path.Combine(w, "SysArm32"))) return "arm64";
            if (Directory.Exists(Path.Combine(w, "SysWOW64"))) return "amd64";
            return "x86";
        }

        private static string Component(string name, string arch)
        {
            return "    <component name=\"" + name + "\" processorArchitecture=\"" + arch + "\" publicKeyToken=\"31bf3856ad364e35\" " +
                   "language=\"neutral\" versionScope=\"nonSxS\" xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\">\r\n";
        }

        public static string BuildUnattend(ProvisionOptions o, string arch, string computerName)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<unattend xmlns=\"urn:schemas-microsoft-com:unattend\">\r\n");

            sb.Append("  <settings pass=\"specialize\">\r\n");
            sb.Append(Component("Microsoft-Windows-Shell-Setup", arch));
            sb.Append("      <ComputerName>").Append(X(computerName)).Append("</ComputerName>\r\n");
            if (!string.IsNullOrEmpty(o.TimeZone)) sb.Append("      <TimeZone>").Append(X(o.TimeZone)).Append("</TimeZone>\r\n");
            sb.Append("    </component>\r\n");
            if (!string.IsNullOrEmpty(o.Domain))
            {
                sb.Append(Component("Microsoft-Windows-UnattendedJoin", arch));
                sb.Append("      <Identification>\r\n        <Credentials>\r\n");
                sb.Append("          <Domain>").Append(X(o.Domain)).Append("</Domain>\r\n");
                sb.Append("          <Username>").Append(X(o.DomainUser)).Append("</Username>\r\n");
                sb.Append("          <Password>").Append(X(o.DomainPassword)).Append("</Password>\r\n");
                sb.Append("        </Credentials>\r\n");
                sb.Append("        <JoinDomain>").Append(X(o.Domain)).Append("</JoinDomain>\r\n");
                if (!string.IsNullOrEmpty(o.DomainOu)) sb.Append("        <MachineObjectOU>").Append(X(o.DomainOu)).Append("</MachineObjectOU>\r\n");
                sb.Append("      </Identification>\r\n    </component>\r\n");
            }
            sb.Append("  </settings>\r\n");

            sb.Append("  <settings pass=\"oobeSystem\">\r\n");
            if (!string.IsNullOrEmpty(o.Locale))
            {
                sb.Append(Component("Microsoft-Windows-International-Core", arch));
                sb.Append("      <InputLocale>").Append(X(o.Locale)).Append("</InputLocale>\r\n");
                sb.Append("      <SystemLocale>").Append(X(o.Locale)).Append("</SystemLocale>\r\n");
                sb.Append("      <UILanguage>").Append(X(o.Locale)).Append("</UILanguage>\r\n");
                sb.Append("      <UserLocale>").Append(X(o.Locale)).Append("</UserLocale>\r\n");
                sb.Append("    </component>\r\n");
            }
            bool account = !string.IsNullOrEmpty(o.AdminUser);
            if (o.SkipOobe || account)
            {
                sb.Append(Component("Microsoft-Windows-Shell-Setup", arch));
                if (o.SkipOobe)
                {
                    sb.Append("      <OOBE>\r\n");
                    sb.Append("        <HideEULAPage>true</HideEULAPage>\r\n");
                    sb.Append("        <HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>\r\n");
                    sb.Append("        <HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>\r\n");
                    sb.Append("        <ProtectYourPC>3</ProtectYourPC>\r\n");
                    // the account pages may only be hidden when an account is created here - otherwise setup cannot finish
                    if (account)
                    {
                        sb.Append("        <HideOnlineAccountScreens>true</HideOnlineAccountScreens>\r\n");
                        sb.Append("        <HideLocalAccountScreen>true</HideLocalAccountScreen>\r\n");
                    }
                    sb.Append("      </OOBE>\r\n");
                }
                if (account)
                {
                    sb.Append("      <UserAccounts>\r\n        <LocalAccounts>\r\n          <LocalAccount wcm:action=\"add\">\r\n");
                    sb.Append("            <Password>\r\n              <Value>").Append(X(o.AdminPassword)).Append("</Value>\r\n");
                    sb.Append("              <PlainText>true</PlainText>\r\n            </Password>\r\n");
                    sb.Append("            <Group>Administrators</Group>\r\n");
                    sb.Append("            <Name>").Append(X(o.AdminUser)).Append("</Name>\r\n");
                    sb.Append("            <DisplayName>").Append(X(o.AdminUser)).Append("</DisplayName>\r\n");
                    sb.Append("          </LocalAccount>\r\n        </LocalAccounts>\r\n      </UserAccounts>\r\n");
                }
                sb.Append("    </component>\r\n");
            }
            sb.Append("  </settings>\r\n</unattend>\r\n");
            return sb.ToString();
        }

        private static string BatchSafe(string s)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in s ?? "")
                if (c != '"' && c != '%' && c != '&' && c != '|' && c != '<' && c != '>' && c != '^' && c != '!' && c >= 32) sb.Append(c);
            return sb.ToString().Trim();
        }

        // Writes the answer file, the first-boot script, the post-image tasks, the provisioning package and the model's
        // driver pack into the restored Windows at winRoot ("W:\"). Never throws: every problem comes back as a line of
        // text for the job summary, because the restore itself has already succeeded.
        public static List<string> Apply(Job job, string winRoot, ProvisionOptions o, string imagePath)
        {
            List<string> problems = new List<string>();
            if (o == null || !o.Enabled) return problems;
            string win = Path.Combine(winRoot, "Windows");
            if (!Directory.Exists(Path.Combine(win, "System32"))) return problems;
            job.Begin("Applying the deployment settings", 0);

            // 1. answer file
            try
            {
                bool generalized = true;
                try
                {
                    string sw = Path.Combine(win, @"System32\config\SOFTWARE");
                    OfflineLogin.SysprepInfo si = OfflineLogin.ReadSysprep(job, File.Exists(sw) ? sw : null, null, false);
                    if (si.Read) generalized = si.Sysprepped;
                }
                catch (Exception) { }
                if (!generalized)
                    problems.Add("The image is NOT generalized (sysprepped), so Windows will ignore the answer file (computer name, account, " +
                                 "setup pages). The first-boot script and drivers still apply.");
                string name = ResolveName(o);
                string dir = Path.Combine(win, @"Panther\Unattend");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "Unattend.xml"), BuildUnattend(o, Arch(winRoot), name), new UTF8Encoding(false));
                job.Log("Answer file written (computer name: " + (name == "*" ? "random" : name) +
                        (string.IsNullOrEmpty(o.AdminUser) ? "" : ", local admin: " + o.AdminUser) +
                        (string.IsNullOrEmpty(o.Domain) ? "" : ", joins domain: " + o.Domain) + ").");
                job.Note("Computer", name == "*" ? "(random name)" : name);
            }
            catch (Exception ex) { problems.Add("The answer file could not be written: " + ex.Message.Split('\r')[0]); }

            // 2. first-boot script + post-image tasks
            try
            {
                string scripts = Path.Combine(win, @"Setup\Scripts");
                string own = Path.Combine(scripts, "DriveCloner");
                Directory.CreateDirectory(own);
                int tasks = 0;
                if (!string.IsNullOrEmpty(o.ScriptsFolder) && Directory.Exists(o.ScriptsFolder))
                    foreach (string f in Directory.GetFiles(o.ScriptsFolder))
                    {
                        File.Copy(f, Path.Combine(own, Path.GetFileName(f)), true);
                        string e = Path.GetExtension(f).ToLowerInvariant();
                        if (e == ".cmd" || e == ".bat" || e == ".ps1") tasks++;
                    }
                StringBuilder sc = new StringBuilder();
                sc.Append("@echo off\r\nsetlocal EnableExtensions\r\n");
                sc.Append("set \"DC=%WINDIR%\\Setup\\Scripts\\DriveCloner\"\r\n");
                sc.Append("set \"LOG=%WINDIR%\\Temp\\DriveCloner-FirstBoot.log\"\r\n");
                sc.Append(">>\"%LOG%\" echo ==== %DATE% %TIME% DriveCloner first-boot tasks ====\r\n");
                sc.Append("reg add \"HKLM\\SOFTWARE\\DriveCloner\" /v DeployedOn /t REG_SZ /d \"")
                  .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append("\" /f >nul 2>&1\r\n");
                if (!string.IsNullOrEmpty(imagePath))
                    sc.Append("reg add \"HKLM\\SOFTWARE\\DriveCloner\" /v Image /t REG_SZ /d \"").Append(BatchSafe(Path.GetFileName(imagePath))).Append("\" /f >nul 2>&1\r\n");
                if (BatchSafe(o.AssetTag).Length > 0)
                    sc.Append("reg add \"HKLM\\SOFTWARE\\DriveCloner\" /v AssetTag /t REG_SZ /d \"").Append(BatchSafe(o.AssetTag)).Append("\" /f >nul 2>&1\r\n");
                sc.Append("for %%F in (\"%DC%\\*.cmd\" \"%DC%\\*.bat\") do if /I not \"%%~nxF\"==\"FirstBoot.cmd\" (\r\n");
                sc.Append("  >>\"%LOG%\" echo --- %%~nxF\r\n  call \"%%F\" >>\"%LOG%\" 2>&1\r\n)\r\n");
                sc.Append("for %%F in (\"%DC%\\*.ps1\") do (\r\n");
                sc.Append("  >>\"%LOG%\" echo --- %%~nxF\r\n  powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"%%F\" >>\"%LOG%\" 2>&1\r\n)\r\n");
                sc.Append("rem the answer file can hold passwords - remove it now that setup has used it\r\n");
                sc.Append("del /f /q \"%WINDIR%\\Panther\\Unattend\\Unattend.xml\" >nul 2>&1\r\n");
                sc.Append(">>\"%LOG%\" echo ==== %DATE% %TIME% done ====\r\nexit /b 0\r\n");
                File.WriteAllText(Path.Combine(own, "FirstBoot.cmd"), sc.ToString(), Encoding.ASCII);

                // Windows runs %WINDIR%\Setup\Scripts\SetupComplete.cmd once, as SYSTEM, at the end of setup.
                string complete = Path.Combine(scripts, "SetupComplete.cmd");
                const string callLine = "call \"%WINDIR%\\Setup\\Scripts\\DriveCloner\\FirstBoot.cmd\"";
                string existing = File.Exists(complete) ? File.ReadAllText(complete) : "";
                if (existing.IndexOf("DriveCloner\\FirstBoot.cmd", StringComparison.OrdinalIgnoreCase) < 0)
                    File.WriteAllText(complete, (existing.Length > 0 ? existing.TrimEnd() + "\r\n" : "@echo off\r\n") + callLine + "\r\n", Encoding.ASCII);
                job.Log("First-boot script written" + (tasks > 0 ? " with " + tasks + " post-image task(s)" : "") + ".");
            }
            catch (Exception ex) { problems.Add("The first-boot script could not be written: " + ex.Message.Split('\r')[0]); }

            string dism = Path.Combine(Environment.SystemDirectory, "dism.exe");

            // 3. provisioning package
            if (!string.IsNullOrEmpty(o.PpkgPath))
            {
                try
                {
                    if (!File.Exists(o.PpkgPath)) problems.Add("The provisioning package was not found: " + o.PpkgPath);
                    else
                    {
                        StringBuilder po = new StringBuilder();
                        int rc = Proc.Run(dism, "/English /Image:\"" + winRoot + "\" /Add-ProvisioningPackage /PackagePath:\"" + o.PpkgPath + "\"", null, null, po);
                        if (rc != 0) problems.Add("The provisioning package was not added (DISM code " + rc + "): " + Proc.Tail(po, 2));
                        else job.Log("Provisioning package added: " + Path.GetFileName(o.PpkgPath));
                    }
                }
                catch (Exception ex) { problems.Add("The provisioning package was not added: " + ex.Message.Split('\r')[0]); }
            }

            // 4. the driver pack for this PC's model
            if (o.DriverPack)
            {
                try
                {
                    string make, model;
                    DriverPacks.ThisModel(out make, out model);
                    string pack = DriverPacks.Find(make, model, imagePath);
                    if (pack == null) job.Log("No driver pack for \"" + make + " " + model + "\" was found (looked for DriverPacks\\" + DriverPacks.Safe(make) + "\\" + DriverPacks.Safe(model) + ").");
                    else
                    {
                        job.Begin("Injecting the driver pack for " + model, 0);
                        StringBuilder dout = new StringBuilder();
                        int rc = Proc.Run(dism, "/English /Image:\"" + winRoot + "\" /Add-Driver /Driver:\"" + pack + "\" /Recurse /ForceUnsigned", null, null, dout);
                        if (rc != 0) problems.Add("Some drivers from " + pack + " were not added (DISM code " + rc + "): " + Proc.Tail(dout, 2));
                        else job.Log("Driver pack injected: " + pack);
                        job.Note("Drivers", pack);
                    }
                }
                catch (Exception ex) { problems.Add("The driver pack was not injected: " + ex.Message.Split('\r')[0]); }
            }
            return problems;
        }
    }

    // Driver packs: one folder per hardware model -  DriverPacks\<Manufacturer>\<Model>\  (any .inf tree inside).
    // Looked for next to DriveCloner.exe, next to the image being restored, and in \DriverPacks on every drive (so the
    // IMAGES partition of the boot USB or a mapped share works). The model is the PC DriveCloner is RUNNING on, which is
    // the right one when the rescue environment restores a PC's own disk.
    internal static class DriverPacks
    {
        public static string Safe(string s)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in (s ?? "").Trim())
                sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '_' : c);
            string r = sb.ToString().Trim().TrimEnd('.');
            return r.Length > 0 ? r : "Unknown";
        }

        public static void ThisModel(out string make, out string model)
        {
            make = HardwareInventory.First(@"root\CIMV2", "SELECT Manufacturer FROM Win32_ComputerSystem", "Manufacturer") ?? "";
            model = HardwareInventory.First(@"root\CIMV2", "SELECT Model FROM Win32_ComputerSystem", "Model") ?? "";
        }

        public static string LocalRoot
        {
            get { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath) ?? ".", "DriverPacks"); }
        }

        public static List<string> Roots(string imagePath)
        {
            List<string> roots = new List<string>();
            roots.Add(LocalRoot);
            try { if (!string.IsNullOrEmpty(imagePath)) roots.Add(Path.Combine(Path.GetDirectoryName(imagePath) ?? "", "DriverPacks")); } catch (Exception) { }
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try { if (di.IsReady) roots.Add(Path.Combine(di.Name, "DriverPacks")); } catch (Exception) { }
            }
            return roots;
        }

        // The pack folder for a model, or null. Only folders that actually contain an .inf count.
        public static string Find(string make, string model, string imagePath)
        {
            if (string.IsNullOrEmpty(model)) return null;
            foreach (string root in Roots(imagePath))
            {
                try
                {
                    if (!Directory.Exists(root)) continue;
                    foreach (string cand in new string[] { Path.Combine(root, Safe(make), Safe(model)), Path.Combine(root, Safe(model)) })
                        if (Directory.Exists(cand) && Directory.GetFiles(cand, "*.inf", SearchOption.AllDirectories).Length > 0) return cand;
                }
                catch (Exception) { }
            }
            return null;
        }
    }

    // One line of facts about the PC DriveCloner is running on - appended to a CSV so booting each PC once builds a
    // fleet inventory (asset records, Windows 11 readiness).
    internal static class HardwareInventory
    {
        public static string First(string scope, string query, string prop)
        {
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(scope, query))
                    foreach (ManagementObject mo in s.Get())
                    {
                        object v = mo[prop];
                        if (v != null) return Convert.ToString(v, CultureInfo.InvariantCulture).Trim();
                    }
            }
            catch (Exception) { }
            return null;
        }

        private static List<ManagementObject> All(string scope, string query)
        {
            List<ManagementObject> list = new List<ManagementObject>();
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(scope, query))
                    foreach (ManagementObject mo in s.Get()) list.Add(mo);
            }
            catch (Exception) { }
            return list;
        }

        private static string Str(ManagementObject mo, string prop)
        {
            try { object v = mo[prop]; return v == null ? "" : Convert.ToString(v, CultureInfo.InvariantCulture).Trim(); }
            catch (Exception) { return ""; }
        }

        public static string Firmware()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control"))
                    if (k != null)
                    {
                        object v = k.GetValue("PEFirmwareType");
                        if (v != null) return Convert.ToInt32(v, CultureInfo.InvariantCulture) == 2 ? "UEFI" : "BIOS";
                    }
            }
            catch (Exception) { }
            try { return BootMenu.IsUefi() ? "UEFI" : "BIOS"; } catch (Exception) { }
            return "";
        }

        public static string SecureBoot()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State"))
                {
                    if (k == null) return "not supported";
                    object v = k.GetValue("UEFISecureBootEnabled");
                    if (v == null) return "unknown";
                    return Convert.ToInt32(v, CultureInfo.InvariantCulture) != 0 ? "on" : "off";
                }
            }
            catch (Exception) { return "unknown"; }
        }

        public static readonly string[] Columns =
        {
            "Date", "ComputerName", "Manufacturer", "Model", "Serial", "AssetTag", "BIOS", "CPU", "RAM_GB", "Firmware",
            "SecureBoot", "TPM", "Disks", "DiskHealth", "MACs", "OS"
        };

        public static string[] Collect()
        {
            string make = First(@"root\CIMV2", "SELECT Manufacturer FROM Win32_ComputerSystem", "Manufacturer") ?? "";
            string model = First(@"root\CIMV2", "SELECT Model FROM Win32_ComputerSystem", "Model") ?? "";
            string ramText = First(@"root\CIMV2", "SELECT TotalPhysicalMemory FROM Win32_ComputerSystem", "TotalPhysicalMemory") ?? "";
            double ram;
            string ramGb = double.TryParse(ramText, NumberStyles.Float, CultureInfo.InvariantCulture, out ram)
                ? Math.Round(ram / (1024.0 * 1024 * 1024)).ToString(CultureInfo.InvariantCulture) : "";
            string serial = First(@"root\CIMV2", "SELECT SerialNumber FROM Win32_BIOS", "SerialNumber") ?? "";
            string bios = First(@"root\CIMV2", "SELECT SMBIOSBIOSVersion FROM Win32_BIOS", "SMBIOSBIOSVersion") ?? "";
            string asset = First(@"root\CIMV2", "SELECT SMBIOSAssetTag FROM Win32_SystemEnclosure", "SMBIOSAssetTag") ?? "";
            string cpu = First(@"root\CIMV2", "SELECT Name FROM Win32_Processor", "Name") ?? "";
            string os = (First(@"root\CIMV2", "SELECT Caption FROM Win32_OperatingSystem", "Caption") ?? "") + " " +
                        (First(@"root\CIMV2", "SELECT Version FROM Win32_OperatingSystem", "Version") ?? "");
            if (WinPeBuilder.IsWinPe()) os = "(rescue environment) " + os;

            string tpm = "none found";
            foreach (ManagementObject mo in All(@"root\CIMV2\Security\MicrosoftTpm", "SELECT * FROM Win32_Tpm"))
            {
                string spec = Str(mo, "SpecVersion");
                tpm = spec.Length > 0 ? spec.Split(',')[0].Trim() : "present";
                break;
            }

            StringBuilder disks = new StringBuilder(), health = new StringBuilder();
            foreach (ManagementObject mo in All(@"root\Microsoft\Windows\Storage", "SELECT * FROM MSFT_PhysicalDisk"))
            {
                long size; long.TryParse(Str(mo, "Size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out size);
                string media = Str(mo, "MediaType");
                media = media == "4" ? "SSD" : (media == "3" ? "HDD" : "");
                if (disks.Length > 0) { disks.Append(" | "); health.Append(" | "); }
                disks.Append(Str(mo, "FriendlyName")).Append(" ").Append(Util.Size(size)).Append(media.Length > 0 ? " " + media : "")
                     .Append(" SN:").Append(Str(mo, "SerialNumber"));
                string h = Str(mo, "HealthStatus");
                health.Append(h == "0" ? "Healthy" : (h == "1" ? "WARNING" : (h == "2" ? "UNHEALTHY" : "unknown")));
            }
            // classic SMART "failure predicted" flag, where the driver exposes it
            foreach (ManagementObject mo in All(@"root\WMI", "SELECT * FROM MSStorageDriver_FailurePredictStatus"))
                if (string.Equals(Str(mo, "PredictFailure"), "True", StringComparison.OrdinalIgnoreCase))
                    health.Append(health.Length > 0 ? " | " : "").Append("SMART FAILURE PREDICTED");

            StringBuilder macs = new StringBuilder();
            try
            {
                foreach (System.Net.NetworkInformation.NetworkInterface n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Ethernet &&
                        n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211) continue;
                    string a = n.GetPhysicalAddress().ToString();
                    if (a.Length != 12) continue;
                    if (macs.Length > 0) macs.Append(" | ");
                    macs.Append(n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211 ? "WiFi " : "LAN ").Append(a);
                }
            }
            catch (Exception) { }

            return new string[]
            {
                DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), Environment.MachineName, make, model, serial, asset, bios, cpu,
                ramGb, Firmware(), SecureBoot(), tpm, disks.ToString(), health.ToString(), macs.ToString(), os.Trim()
            };
        }

        // Appends this PC as one row (the header is written when the file is new).
        public static void AppendTo(string csvPath, string[] row)
        {
            StringBuilder sb = new StringBuilder();
            if (!File.Exists(csvPath))
            {
                for (int i = 0; i < Columns.Length; i++) sb.Append(i > 0 ? "," : "").Append(Columns[i]);
                sb.Append("\r\n");
            }
            for (int i = 0; i < row.Length; i++) sb.Append(i > 0 ? "," : "").Append(JobReport.Csv(row[i]));
            sb.Append("\r\n");
            File.AppendAllText(csvPath, sb.ToString(), Encoding.UTF8);
        }
    }

    // BitLocker helpers built on manage-bde (present in full Windows; in the rescue environment only when the ISO was
    // built with the WinPE-SecureStartup / WinPE-EnhancedStorage packages, which "Build rescue ISO" now tries to add).
    internal static class BitLocker
    {
        private static string ManageBde { get { return Path.Combine(Environment.SystemDirectory, "manage-bde.exe"); } }
        public static bool Available { get { return File.Exists(ManageBde); } }

        // Unlocks a locked volume with its 48-digit recovery key. Throws with manage-bde's own message on failure.
        public static void Unlock(Job job, char letter, string recoveryKey)
        {
            if (!Available) throw new IOException("manage-bde.exe is not available here. Rebuild the rescue ISO with this version of DriveCloner (it adds BitLocker support).");
            string key = Regex.Replace(recoveryKey ?? "", @"[^0-9]", "");
            if (key.Length != 48) throw new IOException("A BitLocker recovery key is 48 digits (8 groups of 6).");
            StringBuilder groups = new StringBuilder();
            for (int i = 0; i < 48; i += 6) groups.Append(i > 0 ? "-" : "").Append(key.Substring(i, 6));
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(ManageBde, "-unlock " + letter + ": -RecoveryPassword " + groups, null, null, o);
            if (rc != 0) throw new IOException("Drive " + letter + ": could not be unlocked (manage-bde code " + rc + "): " + Proc.Tail(o, 3));
            if (job != null) job.Log("Drive " + letter + ": unlocked.");   // the key itself is never logged
        }

        // Suspends BitLocker on the Windows drive for ONE restart, so a boot-configuration change does not trigger the
        // recovery-key prompt. Protection resumes by itself after that restart. Returns true when it was suspended.
        public static bool SuspendForOneBoot(Job job, char letter)
        {
            try
            {
                if (!Available) return false;
                StringBuilder o = new StringBuilder();
                int rc = Proc.Run(ManageBde, "-protectors -disable " + letter + ": -RebootCount 1", null, null, o);
                if (job != null)
                    job.Log(rc == 0 ? "BitLocker on " + letter + ": is suspended for the next restart only (it resumes by itself)."
                                    : "Note: BitLocker on " + letter + ": could not be suspended (manage-bde code " + rc + ") - have the recovery key ready.");
                return rc == 0;
            }
            catch (Exception) { return false; }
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
        private readonly ComboBox cbUser = new ComboBox();
        private readonly TextBox txtPw = new TextBox();
        private readonly CheckBox chkBlank = new CheckBox();
        private readonly TextBox txtConfirm = new TextBox();
        private readonly Button ok = new Button();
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
            warn.SetBounds(14, 124, 442, 50); warn.ForeColor = Color.Firebrick;

            Label l3 = new Label(); l3.Text = "Type RESET to confirm:"; l3.SetBounds(14, 186, 150, 20);
            txtConfirm.SetBounds(172, 183, 120, 23);
            txtConfirm.TextChanged += delegate { ok.Enabled = txtConfirm.Text.Trim() == "RESET" && cbUser.SelectedIndex >= 0; };

            ok.Text = "Reset password"; ok.Enabled = false; ok.DialogResult = DialogResult.OK; ok.SetBounds(248, 218, 140, 30);
            Button cancel = new Button(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(396, 218, 60, 30);
            ok.Click += delegate
            {
                Action = AccountAction.Password;
                Rid = this.users[cbUser.SelectedIndex].Rid;
                NewPassword = chkBlank.Checked ? null : txtPw.Text;
            };

            Button btnEnable = new Button(); btnEnable.Text = "Enable"; btnEnable.DialogResult = DialogResult.OK; btnEnable.SetBounds(14, 218, 96, 30);
            btnEnable.Click += delegate { Action = AccountAction.Enable; Rid = this.users[cbUser.SelectedIndex].Rid; };
            Button btnDisable = new Button(); btnDisable.Text = "Disable"; btnDisable.DialogResult = DialogResult.OK; btnDisable.SetBounds(116, 218, 96, 30);
            btnDisable.Click += delegate { Action = AccountAction.Disable; Rid = this.users[cbUser.SelectedIndex].Rid; };

            Button btnPromote = new Button(); btnPromote.Text = "Promote (chntpw)"; btnPromote.DialogResult = DialogResult.OK; btnPromote.SetBounds(300, 183, 156, 27);
            btnPromote.Click += delegate { Action = AccountAction.Promote; Rid = this.users[cbUser.SelectedIndex].Rid; };

            Controls.AddRange(new Control[] { l1, cbUser, chkBlank, l2, txtPw, warn, l3, txtConfirm, btnEnable, btnDisable, btnPromote, ok, cancel });
            AcceptButton = ok; CancelButton = cancel;
            Ui.Fit(this);
        }
    }

    // "Deployment settings": what DriveCloner adds to a restored Windows image so it sets itself up unattended.
    internal sealed class ProvisionForm : Form
    {
        private readonly CheckBox chkOn = new CheckBox();
        private readonly TextBox txtName = new TextBox(), txtAsset = new TextBox(), txtUser = new TextBox(), txtPw = new TextBox();
        private readonly TextBox txtLocale = new TextBox(), txtZone = new TextBox();
        private readonly CheckBox chkOobe = new CheckBox(), chkDrivers = new CheckBox();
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
            note.ForeColor = SystemColors.GrayText; note.SetBounds(14, 34, 612, 34);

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
            Button bp = new Button(); bp.Text = "Browse..."; bp.SetBounds(546, y - 1, 80, 25);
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
            Button bs = new Button(); bs.Text = "Browse..."; bs.SetBounds(546, y - 1, 80, 25);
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
            sn.ForeColor = SystemColors.GrayText; sn.SetBounds(130, y, 496, 34);
            y += 40;
            chkDrivers.Text = "Inject the driver pack that matches THIS PC's model  (DriverPacks\\<Manufacturer>\\<Model>)";
            chkDrivers.Checked = o.DriverPack; chkDrivers.SetBounds(14, y, 612, 22);

            Button ok = new Button(); ok.Text = "OK"; ok.SetBounds(446, 478, 86, 30);
            Button cancel = new Button(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(540, 478, 86, 30);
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
        private readonly ComboBox cb = new ComboBox();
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
            hint.ForeColor = SystemColors.GrayText; hint.SetBounds(130, 78, 376, 48);
            Button ok = new Button(); ok.Text = "Unlock"; ok.SetBounds(326, 130, 86, 30);
            Button cancel = new Button(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(420, 130, 86, 30);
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
            Button browse = new Button(); browse.Text = "Browse..."; browse.SetBounds(632, 11, 84, 25);
            Button scan = new Button(); scan.Text = "Scan"; scan.SetBounds(722, 11, 86, 25);
            list.View = View.Details; list.FullRowSelect = true; list.HideSelection = false; list.MultiSelect = false;
            list.Columns.Add("File", 190); list.Columns.Add("#", 30); list.Columns.Add("Image name", 250);
            list.Columns.Add("Needs", 80); list.Columns.Add("File size", 80); list.Columns.Add("Saved", 120);
            list.SetBounds(12, 44, 796, 270);
            Label ln = new Label(); ln.Text = "Note for the selected image file:"; ln.SetBounds(12, 322, 400, 18);
            txtNote.Multiline = true; txtNote.ScrollBars = ScrollBars.Vertical; txtNote.SetBounds(12, 342, 796, 76);
            Button save = new Button(); save.Text = "Save note"; save.SetBounds(12, 428, 110, 30);
            Button use = new Button(); use.Text = "Use this image for Restore"; use.SetBounds(520, 428, 196, 30);
            Button close = new Button(); close.Text = "Close"; close.DialogResult = DialogResult.Cancel; close.SetBounds(722, 428, 86, 30);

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
                        bad.Tag = f; bad.ForeColor = Color.Firebrick; list.Items.Add(bad);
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
        private readonly Button btnBkNet = new Button();
        private readonly Button btnBkStart = new Button();
        private string bkSuggested = "";
        // "Restore a backup" tab
        private readonly TextBox txtRsFile = new TextBox();
        private readonly Button btnRsBrowse = new Button();
        private readonly Button btnRsNet = new Button();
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
        private readonly Button btnVtDrivers = new Button();
        private readonly Button btnVtBuildPe = new Button();
        private readonly Button btnVtLoadDrivers = new Button();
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
        private readonly Button btnRecAttachImage = new Button();
        private readonly Button btnRecAttachVm = new Button();
        private readonly Button btnRecDetachImage = new Button();
        private readonly Button btnRecReclaimZeros = new Button();
        private string recAttachedVhd;   // path of a .vhd/.vhdx DriveCloner attached, so Detach can release it
        private readonly Label lblRecUtilmanStatus = new Label();
        private readonly Button btnRecEnableUtilman = new Button();
        private readonly Button btnRecRestoreUtilman = new Button();
        private readonly Button btnRecAuditSam = new Button();
        private readonly Button btnRecExtractHashes = new Button();
        private readonly Button btnRecExtractImage = new Button();
        private readonly ComboBox cbRecLocalUsers = new ComboBox();
        private readonly TextBox txtRecNewPass = new TextBox();
        private readonly Button btnRecResetPass = new Button();
        private readonly Button btnRecOfflineReset = new Button();
        private readonly Button btnRecEnableLive = new Button();
        private readonly Button btnRecDisableLive = new Button();
        private readonly Button btnRecMakeAdmin = new Button();
        private readonly Button btnRecRemoveAdmin = new Button();
        private readonly Button btnRecShowOnLogin = new Button();
        private readonly Button btnRecHideFromLogin = new Button();
        private readonly Button btnRecDeleteUser = new Button();
        private readonly TextBox txtRecNewUser = new TextBox();
        private readonly CheckBox chkRecNewUserAdmin = new CheckBox();
        private readonly Button btnRecCreateUser = new Button();
        private readonly Button btnRecRenameUser = new Button();


        // "Image from a VM" tab
        private readonly RadioButton rbVmHyperV = new RadioButton();
        private readonly RadioButton rbVmFile = new RadioButton();
        private readonly ComboBox cbVm = new ComboBox();
        private readonly Button btnVmRefresh = new Button();
        private readonly TextBox txtVmFile = new TextBox();
        private readonly Button btnVmFileBrowse = new Button();
        private readonly CheckBox chkVmSysprep = new CheckBox();
        private readonly CheckBox chkVmFixApps = new CheckBox();
        private readonly CheckBox chkVmReSysprep = new CheckBox();
        private readonly CheckBox chkVmKeepApps = new CheckBox();
        private readonly CheckBox chkVmSysprepQuiet = new CheckBox();
        private readonly Label lblVmUser = new Label();
        private readonly TextBox txtVmUser = new TextBox();
        private readonly Label lblVmPass = new Label();
        private readonly TextBox txtVmPass = new TextBox();
        private readonly CheckBox chkVmCheckpoint = new CheckBox();
        private readonly TextBox txtVmCheckpointName = new TextBox();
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
            ClientSize = new Size(780, 696);
            MinimumSize = new Size(796, 636);

            tabs.SetBounds(12, 12, 756, 320);
            tabs.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            tabs.TabPages.Add(BuildBackupTab());
            tabs.TabPages.Add(BuildRestoreTab());
            tabs.TabPages.Add(BuildCloneTab());
            tabs.TabPages.Add(BuildVmTab());
            tabs.TabPages.Add(BuildVentoyTab());
            tabs.TabPages.Add(BuildToolsTab());
            tabs.TabPages.Add(BuildRecoveryTab());
            tabs.SelectedIndexChanged += delegate
            {
                if (tabs.SelectedTab != null && tabs.SelectedTab.Text == "Image from a VM" && rbVmHyperV.Checked && !vmsLoaded && job == null)
                    LoadVms(false);
            };

            bar.SetBounds(12, 344, 660, 22);
            bar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            bar.Maximum = 1000;

            btnCancel.Text = "Cancel";
            btnCancel.SetBounds(682, 341, 86, 28);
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

            lblStatus.SetBounds(12, 374, 416, 20);
            lblStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            lblStatus.Text = "Ready.";

            Button btnRestart = new Button();
            btnRestart.Text = "Restart PC";
            btnRestart.SetBounds(432, 370, 84, 26);
            btnRestart.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRestart.Click += delegate { RestartNow(); };
            Controls.Add(btnRestart);

            chkShutdown.Text = "Shut down the PC when done";
            chkShutdown.SetBounds(520, 372, 186, 22);
            chkShutdown.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            lnkCopyLog.Text = "Copy log";
            lnkCopyLog.AutoSize = true;
            lnkCopyLog.Location = new Point(710, 374);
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
            txtLog.SetBounds(12, 400, 756, 284);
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
                AutoLoadDriversIfWinPe();   // in the rescue USB, borrow the booted machine's own drivers automatically
                CheckBootMenuUpkeep();      // a stale / broken "DriveCloner Rescue" boot-menu entry on this PC?
            };

            Ui.Fit(this);
            float zoom = Ui.Factor();
            if (zoom > 1.01f) MinimumSize = new Size((int)(796 * zoom), (int)(636 * zoom));
        }

        private static string LogPath
        {
            get { return Path.Combine(Ventoy.AppDir, "DriveCloner.log"); }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
        private static extern int RegisterWindowMessage(string lpString);
        private static readonly int WM_QUERYCANCELAUTOPLAY = RegisterWindowMessage("QueryCancelAutoPlay");

        protected override void WndProc(ref Message m)
        {
            // Stop Windows from auto-opening an Explorer window / AutoPlay for the disks DriveCloner mounts, while it is the active window.
            if (WM_QUERYCANCELAUTOPLAY != 0 && m.Msg == WM_QUERYCANCELAUTOPLAY) { m.Result = (IntPtr)1; return; }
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

        private static readonly Size PageSize = new Size(748, 292);

        private TabPage BuildToolsTab()
        {
            TabPage page = new TabPage("Tools");
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;

            Label lc = new Label();
            lc.Text = "Convert a disk image to a compact DYNAMIC .vhdx (so a big/sparse/fixed image can be attached and " +
                      "boots in a VM, and takes only its real size on disk):";
            lc.SetBounds(12, 12, 722, 36);
            Button btnCvConvert = new Button();
            btnCvConvert.Text = "Convert image to dynamic VHDX...";
            btnCvConvert.SetBounds(12, 52, 260, 30);
            btnCvConvert.Click += delegate { ConvertToDynamic(); };

            Label sep = new Label(); sep.BorderStyle = BorderStyle.Fixed3D; sep.SetBounds(12, 100, 722, 2);
            sep.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label lv = new Label();
            lv.Text = "Verify a backup is intact. \"Create checksum\" writes a .sha256 next to the file; \"Verify\" re-reads the " +
                      "file and checks it against that checksum - run it after a backup, and again before you rely on a restore:";
            lv.SetBounds(12, 116, 722, 36);
            Button btnVfCreate = new Button();
            btnVfCreate.Text = "Create checksum...";
            btnVfCreate.SetBounds(12, 156, 180, 30);
            btnVfCreate.Click += delegate { HashBackup(true); };
            Button btnVfVerify = new Button();
            btnVfVerify.Text = "Verify against checksum...";
            btnVfVerify.SetBounds(200, 156, 220, 30);
            btnVfVerify.Click += delegate { HashBackup(false); };

            Label sep2 = new Label(); sep2.BorderStyle = BorderStyle.Fixed3D; sep2.SetBounds(12, 200, 722, 2);
            sep2.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label lu = new Label();
            lu.Text = "Universal Restore: inject drivers into an already-restored/cloned Windows so it boots on DIFFERENT hardware " +
                      "(fixes the \"INACCESSIBLE_BOOT_DEVICE\" blue screen after moving a system to another PC):";
            lu.SetBounds(12, 210, 722, 36);
            Button btnUniversal = new Button();
            btnUniversal.Text = "Make Windows bootable on new hardware...";
            btnUniversal.SetBounds(12, 250, 300, 30);
            btnUniversal.Click += delegate { InjectDriversIntoWindows(); };

            Label sep3 = new Label(); sep3.BorderStyle = BorderStyle.Fixed3D; sep3.SetBounds(12, 296, 722, 2);
            sep3.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label lb = new Label();
            lb.Text = "Change a drive's BOOT MODE so it starts on modern UEFI-only PCs (no CSM) or on older Legacy/CSM PCs. " +
                      "Converting to UEFI changes ONLY the partition table and boot files - Windows, your programs and files are left as they are. " +
                      "Pick a drive - or an image file (.vhd/.vhdx) - below; each shows what it is NOW (never this PC's own Windows disk):";
            lb.SetBounds(12, 308, 722, 48);

            ComboBox cboBootDisk = new ComboBox();
            cboBootDisk.DropDownStyle = ComboBoxStyle.DropDownList;
            cboBootDisk.SetBounds(12, 360, 620, 24);
            cboBootDisk.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cboBootDisk.SelectedIndexChanged += delegate
            {
                if (bootComboPopulating) return;
                BootChoice bc = cboBootDisk.SelectedItem as BootChoice;
                if (bc != null && bc.IsBrowse) AttachImageForBootConvert(cboBootDisk);
            };
            Button btnBootRefresh = new Button();
            btnBootRefresh.Text = "Refresh";
            btnBootRefresh.SetBounds(640, 359, 94, 26);
            btnBootRefresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnBootRefresh.Click += delegate { PopulateBootDiskCombo(cboBootDisk); };

            Button btnToUefi = new Button();
            btnToUefi.Text = "Convert to UEFI (GPT)...";
            btnToUefi.SetBounds(12, 396, 230, 30);
            btnToUefi.Click += delegate { ConvertToUefi(cboBootDisk); };
            Button btnToLegacy = new Button();
            btnToLegacy.Text = "Set / repair Legacy (MBR) boot...";
            btnToLegacy.SetBounds(252, 396, 260, 30);
            btnToLegacy.Click += delegate { MakeLegacyBoot(cboBootDisk); };

            Label sep4 = new Label(); sep4.BorderStyle = BorderStyle.Fixed3D; sep4.SetBounds(12, 440, 722, 2);
            sep4.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Label lw = new Label();
            lw.Text = "Turn a captured Windows image (.wim) into a ready-to-boot .vhdx you can run in a VM: it creates a new dynamic VHDX, " +
                      "lays out UEFI/GPT, applies the image and makes it bootable. In Hyper-V, attach it to a new Generation 2 VM.";
            lw.SetBounds(12, 452, 722, 44);
            Button btnWimToVhdx = new Button();
            btnWimToVhdx.Text = "Restore WIM to a bootable VHDX (for a VM)...";
            btnWimToVhdx.SetBounds(12, 500, 320, 30);
            btnWimToVhdx.Click += delegate { RestoreWimToVhdx(); };

            PopulateBootDiskCombo(cboBootDisk);

            // ---- deployment / fleet tools ----
            Label sep5 = new Label(); sep5.BorderStyle = BorderStyle.Fixed3D; sep5.SetBounds(12, 544, 722, 2);
            sep5.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Label ld = new Label();
            ld.Text = "Deploying to many PCs: \"Deployment settings\" makes every restored Windows image set itself up (computer name, local admin, " +
                      "domain join, first-boot tasks, the PC model's driver pack). The other buttons keep driver packs, an inventory and job records.";
            ld.SetBounds(12, 556, 722, 36);
            Button btnDeploy = new Button();
            btnDeploy.Text = "Deployment settings...";
            btnDeploy.SetBounds(12, 596, 170, 30);
            btnDeploy.Click += delegate { using (ProvisionForm f = new ProvisionForm(Provisioning.Current)) if (f.ShowDialog(this) == DialogResult.OK) AppendLog(Provisioning.Current.Enabled ? "Deployment settings are ON for the next Restore of a .wim." : "Deployment settings are off."); };
            Button btnPack = new Button();
            btnPack.Text = "Save this PC's drivers as a driver pack";
            btnPack.SetBounds(190, 596, 270, 30);
            btnPack.Click += delegate { SaveDriverPack(); };
            Button btnLibrary = new Button();
            btnLibrary.Text = "Image library...";
            btnLibrary.SetBounds(468, 596, 130, 30);
            btnLibrary.Click += delegate { OpenImageLibrary(); };
            Button btnInventory = new Button();
            btnInventory.Text = "Add this PC to an inventory (CSV)...";
            btnInventory.SetBounds(12, 632, 250, 30);
            btnInventory.Click += delegate { ExportInventory(); };
            Button btnReports = new Button();
            btnReports.Text = "Job reports...";
            btnReports.SetBounds(270, 632, 120, 30);
            btnReports.Click += delegate { try { Process.Start("explorer.exe", "\"" + JobReport.Folder + "\""); } catch (Exception ex) { Info(ex.Message); } };
            Button btnUnlock = new Button();
            btnUnlock.Text = "Unlock a BitLocker drive...";
            btnUnlock.SetBounds(398, 632, 200, 30);
            btnUnlock.Click += delegate { UnlockBitLocker(); };
            Label padBottom = new Label(); padBottom.SetBounds(12, 664, 10, 10);

            page.AutoScroll = true;
            page.Controls.AddRange(new Control[] { lc, btnCvConvert, sep, lv, btnVfCreate, btnVfVerify, sep2, lu, btnUniversal,
                sep3, lb, cboBootDisk, btnBootRefresh, btnToUefi, btnToLegacy, sep4, lw, btnWimToVhdx,
                sep5, ld, btnDeploy, btnPack, btnLibrary, btnInventory, btnReports, btnUnlock, padBottom });
            return page;
        }

        // One entry in the boot-mode picker: either a disk (physical or an attached image) or the "pick an image file" sentinel.
        private sealed class BootChoice
        {
            public readonly DiskInfo Disk;
            public readonly bool IsBrowse;
            private BootChoice(DiskInfo d, bool browse) { Disk = d; IsBrowse = browse; }
            public BootChoice(DiskInfo d) : this(d, false) { }
            public static BootChoice Browse() { return new BootChoice(null, true); }

            public override string ToString()
            {
                if (IsBrowse) return "[ Pick an image file (.vhd / .vhdx) to convert... ]";
                string style = (Disk.Style ?? "").ToUpperInvariant();
                string mode = style.Contains("GPT") ? "NOW: UEFI (GPT)" : style.Contains("MBR") ? "NOW: Legacy (MBR)" : "NOW: style unknown";
                StringBuilder sb = new StringBuilder();
                sb.Append("Disk ").Append(Disk.Number).Append("  -  ").Append(Disk.Name.Length > 0 ? Disk.Name : "Unknown drive");
                sb.Append("  -  ").Append(Util.Size(Disk.Size)).Append("  -  ").Append(mode);
                string letters = Disk.Letters;
                if (letters.Length > 0) sb.Append("  [").Append(letters).Append("]");
                if (Disk.Bus != null && Disk.Bus.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) >= 0) sb.Append("  (attached image)");
                if (Disk.HostsWindows) sb.Append("  ** THIS PC'S WINDOWS - do not convert **");
                if (Disk.IsOffline) sb.Append("  (offline)");
                return sb.ToString();
            }
        }

        private bool bootComboPopulating;

        private void PopulateBootDiskCombo(ComboBox cbo)
        {
            bootComboPopulating = true;
            try
            {
                BootChoice prev = cbo.SelectedItem as BootChoice;
                int prevNum = (prev != null && prev.Disk != null) ? prev.Disk.Number : -1;
                cbo.Items.Clear();
                try
                {
                    foreach (DiskInfo d in Inventory.List())
                        cbo.Items.Add(new BootChoice(d));
                }
                catch (Exception ex) { Info("Could not list the disks on this PC:\r\n\r\n" + ex.Message); }
                cbo.Items.Add(BootChoice.Browse());
                int pick = 0;
                if (prevNum >= 0)
                    for (int i = 0; i < cbo.Items.Count; i++)
                    {
                        BootChoice b = cbo.Items[i] as BootChoice;
                        if (b != null && b.Disk != null && b.Disk.Number == prevNum) { pick = i; break; }
                    }
                if (cbo.Items.Count > 0) cbo.SelectedIndex = pick;
            }
            finally { bootComboPopulating = false; }
        }

        private void SelectBootDiskByNumber(ComboBox cbo, int number)
        {
            if (number < 0) return;
            for (int i = 0; i < cbo.Items.Count; i++)
            {
                BootChoice bc = cbo.Items[i] as BootChoice;
                if (bc != null && bc.Disk != null && bc.Disk.Number == number) { cbo.SelectedIndex = i; return; }
            }
        }

        private DiskInfo SelectedBootDisk(ComboBox cbo)
        {
            BootChoice bc = cbo.SelectedItem as BootChoice;
            if (bc == null || bc.IsBrowse || bc.Disk == null)
            { Info("Pick a drive from the list first - or choose \"Pick an image file...\" to attach a .vhd/.vhdx."); return null; }
            DiskInfo now = Inventory.Find(bc.Disk.Number);
            if (now == null) { Info("That disk is no longer connected. Click Refresh and pick again."); return null; }
            if (now.HostsWindows)
            {
                Info("That is THIS PC's own running Windows disk. Changing the live system disk from inside Windows is not allowed.\r\n\r\n" +
                     "Pick the cloned/target drive instead - or, to convert the machine you are running on, do it from the DriveCloner rescue (WinPE) environment.");
                return null;
            }
            return now;
        }

        // Attach a .vhd/.vhdx so it appears in the picker as a disk that can be converted. Detach it from the Recovery tab when done.
        private void AttachImageForBootConvert(ComboBox cbo)
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); PopulateBootDiskCombo(cbo); return; }
            if (recAttachedVhd != null)
            { Info("DriveCloner already has an image attached:\r\n" + recAttachedVhd + "\r\n\r\nDetach it (Recovery tab) before attaching another."); PopulateBootDiskCombo(cbo); return; }
            string path;
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Pick an image to convert (.vhd / .vhdx)";
                dlg.Filter = "Virtual disks (*.vhd;*.vhdx;*.avhdx)|*.vhd;*.vhdx;*.avhdx|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) { PopulateBootDiskCombo(cbo); return; }
                path = dlg.FileName;
            }
            if (!File.Exists(path)) { Info("That file was not found."); PopulateBootDiskCombo(cbo); return; }
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".img" || ext == ".raw" || ext == ".dd")
            { Info("Raw " + ext + " images can't be attached directly. First convert it with Tools -> \"Convert image to dynamic VHDX...\", then pick the .vhdx here."); PopulateBootDiskCombo(cbo); return; }
            FileAttributes at; try { at = File.GetAttributes(path); } catch (Exception) { at = 0; }
            if ((at & FileAttributes.Encrypted) != 0) { Info("That image is EFS-encrypted; diskpart can't attach it. Decrypt it first."); PopulateBootDiskCombo(cbo); return; }
            if ((at & FileAttributes.Compressed) != 0) { Info("That image is NTFS-compressed; diskpart can't attach it. Uncompress it first."); PopulateBootDiskCombo(cbo); return; }
            if ((at & FileAttributes.SparseFile) != 0) { Info("That image is sparse; diskpart can't attach it. Convert it to a dynamic VHDX first (Tools -> Convert image to dynamic VHDX)."); PopulateBootDiskCombo(cbo); return; }

            // A disk that Hyper-V checkpoints (.avhdx children) depend on must never be attached read-write: any write to a
            // parent invalidates every child and corrupts the VM's checkpoint chain. For an .avhdx we cannot tell which
            // sibling is the newest, so any sibling of the same disk is refused too.
            try
            {
                string stem = Path.GetFileNameWithoutExtension(path);
                if (ext == ".avhdx" || ext == ".avhd")
                {
                    int us = stem.LastIndexOf('_');
                    if (us > 0) stem = stem.Substring(0, us);
                }
                List<string> kids = new List<string>();
                foreach (string f in Directory.GetFiles(Path.GetDirectoryName(path), "*.avhd*"))
                    if (!string.Equals(f, path, StringComparison.OrdinalIgnoreCase) &&
                        Path.GetFileName(f).StartsWith(stem + "_", StringComparison.OrdinalIgnoreCase))
                        kids.Add(Path.GetFileName(f));
                if (kids.Count > 0)
                {
                    Info("That disk belongs to a Hyper-V VM that has checkpoints:\r\n    " + kids[0] +
                         (kids.Count > 1 ? "\r\n    (+ " + (kids.Count - 1) + " more)" : "") +
                         "\r\n\r\nChanging it would corrupt the checkpoint chain. In Hyper-V Manager delete (merge) the VM's checkpoints first, " +
                         "or export the VM and convert the exported disk.");
                    PopulateBootDiskCombo(cbo);
                    return;
                }
            }
            catch (Exception) { }

            int[] picked = { -1 };
            StartOp(delegate(Job j)
            {
                j.Begin("Attaching " + Path.GetFileName(path), 0);
                HashSet<int> before = new HashSet<int>();
                foreach (DiskInfo di in Inventory.List()) before.Add(di.Number);
                DiskPart.Attach(path);
                recAttachedVhd = path;
                foreach (DiskInfo di in Inventory.List())
                    if (!before.Contains(di.Number)) { picked[0] = di.Number; break; }
                j.Summary = "Attached " + Path.GetFileName(path) + ". Choose its boot mode, then press Detach (Recovery tab) when done so the file flushes and unlocks.";
            }, delegate { PopulateBootDiskCombo(cbo); SelectBootDiskByNumber(cbo, picked[0]); });
        }

        // Convert an MBR/Legacy disk to GPT/UEFI in place with Windows' mbr2gpt (data preserved; validated first, nothing changes on failure).
        // One logical partition (inside an extended container) that blocks mbr2gpt and must be moved aside.
        private sealed class LogicalPart
        {
            public long Offset;
            public char Letter;
            public long SizeBytes;
            public long UsedBytes;
            public string Label = "";
            public string Describe()
            {
                return (Letter != '\0' ? Letter + ": " : "(no letter) ") +
                       (string.IsNullOrEmpty(Label) ? "" : "\"" + Label + "\" ") +
                       Util.Size(SizeBytes) + " (" + Util.Size(UsedBytes) + " used)";
            }
        }

        private void ConvertToUefi(ComboBox cbo)
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            DiskInfo d = SelectedBootDisk(cbo);
            if (d == null) return;
            if ((d.Style ?? "").ToUpperInvariant().Contains("GPT"))
            { Info("Disk " + d.Number + " is already GPT/UEFI - nothing to convert. It should boot on UEFI PCs as-is."); return; }

            long extOffset; List<LogicalPart> logicals;
            try { DetectBlocking(d.Number, out extOffset, out logicals); }
            catch (Exception ex) { Info("Could not read the disk layout:\r\n\r\n" + ex.Message); return; }

            int diskNo = d.Number; string ident = d.Identity;

            // --- Simple case: no extended/logical partition -> straight mbr2gpt ---
            if (extOffset < 0)
            {
                DialogResult go = MessageBox.Show(this,
                    "Convert to UEFI (GPT):\r\n" + d + "\r\n\r\n" +
                    "This flips the disk from MBR/Legacy to GPT so it boots on modern UEFI-only PCs (like your HP 290 - no CSM needed). " +
                    "It changes ONLY the partition table and boot files; Windows, your programs, files and settings are left exactly as they are.\r\n\r\n" +
                    "The disk is CHECKED first and NOTHING is changed if the check fails. Back up anything important first. Convert now?",
                    "Convert to UEFI (GPT)", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
                if (go != DialogResult.OK) return;
                StartOp(delegate(Job j)
                {
                    VerifyTarget(diskNo, ident);
                    RunMbr2Gpt(j, diskNo);
                    j.Summary = "Disk " + diskNo + " is now GPT/UEFI.\r\n\r\n" +
                                "Connect it internally and boot it in UEFI mode - Secure Boot can stay ON, and no CSM/Legacy is needed. " +
                                "On your HP 290 it should now show up as a UEFI boot option.";
                }, delegate { PopulateBootDiskCombo(cbo); });
                return;
            }

            // --- Blocking extended/logical partition present: offer the automatic keep-data flow ---
            long totalUsed = 0;
            StringBuilder desc = new StringBuilder();
            foreach (LogicalPart lp in logicals) { desc.Append("    - ").Append(lp.Describe()).Append("\r\n"); totalUsed += lp.UsedBytes; }
            if (logicals.Count == 0) desc.Append("    - (an empty extended partition)\r\n");

            DialogResult go2 = MessageBox.Show(this,
                "Disk " + diskNo + " has an EXTENDED/LOGICAL partition, which mbr2gpt cannot convert:\r\n\r\n" + desc +
                "\r\nDriveCloner can convert it anyway, WITHOUT losing that data, automatically:\r\n" +
                "    1. Copy the above partition(s) to a backup folder you choose" + (totalUsed > 0 ? " (needs ~" + Util.Size(totalUsed) + " free)" : "") + ".\r\n" +
                "    2. Remove the extra partition(s).  Your boot partition and Windows are left untouched.\r\n" +
                "    3. Convert the disk to GPT/UEFI with mbr2gpt.\r\n" +
                "    4. Recreate the partition(s) and copy the data back.\r\n\r\n" +
                "The backup folder is KEPT until it all succeeds. NOTE: this still changes this Windows' boot mode - if it is your special " +
                "secured install, test on a CLONE first and keep the original as a fallback.\r\n\r\nProceed?",
                "Convert to UEFI - keep data", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
            if (go2 != DialogResult.OK) return;

            string backupRoot = null;
            if (logicals.Count > 0)
            {
                using (FolderBrowserDialog fb = new FolderBrowserDialog())
                {
                    fb.Description = "Choose a backup folder on ANOTHER drive (needs ~" + Util.Size(totalUsed) + " free) to hold the data during the convert.";
                    if (fb.ShowDialog(this) != DialogResult.OK) return;
                    backupRoot = fb.SelectedPath;
                }
                try
                {
                    string rootPath = Path.GetPathRoot(backupRoot);
                    DriveInfo bi = new DriveInfo(rootPath);
                    if (bi.AvailableFreeSpace < totalUsed + (100L * 1024 * 1024))
                    { Info("That location has only " + Util.Size(bi.AvailableFreeSpace) + " free, but about " + Util.Size(totalUsed) + " is needed. Pick another drive."); return; }
                    char bl = char.ToUpperInvariant(rootPath[0]);
                    foreach (DiskInfo di in Inventory.List())
                        if (di.Number == diskNo)
                            foreach (PartInfo p in di.Parts)
                                if (p.Letter != '\0' && char.ToUpperInvariant(p.Letter) == bl)
                                { Info("The backup folder is on the SAME disk you are converting. Choose a folder on a DIFFERENT drive."); return; }
                }
                catch (Exception ex) { Info("Could not check the backup location:\r\n\r\n" + ex.Message); return; }
            }

            string backupRootF = backupRoot;
            StartOp(delegate(Job j) { ConvertToUefiKeepDataWork(j, diskNo, ident, extOffset, logicals, backupRootF); },
                    delegate { PopulateBootDiskCombo(cbo); });
        }

        // Read the disk's MBR layout; report the extended partition offset (-1 if none) and the logical partitions inside it.
        private void DetectBlocking(int diskNo, out long extOffset, out List<LogicalPart> logicals)
        {
            extOffset = -1;
            logicals = new List<LogicalPart>();
            string script =
                "$dn=" + diskNo + "\r\n" +
                "$gps = Get-Partition -DiskNumber $dn\r\n" +
                "$ext = $gps | Where-Object { $_.MbrType -eq 5 -or $_.MbrType -eq 15 -or $_.Type -like '*Extended*' } | Select-Object -First 1\r\n" +
                "$w = @(Get-CimInstance Win32_DiskPartition | Where-Object { $_.DiskIndex -eq $dn })\r\n" +
                "if($ext){\r\n" +
                "  foreach($p in $gps){\r\n" +
                "    if($ext -and $p.PartitionNumber -eq $ext.PartitionNumber){ continue }\r\n" +
                "    $match = $w | Where-Object { [int64]$_.StartingOffset -eq [int64]$p.Offset } | Select-Object -First 1\r\n" +
                "    $inRange = ($p.Offset -gt $ext.Offset -and $p.Offset -lt ($ext.Offset + $ext.Size))\r\n" +
                "    $isLogical = $inRange -or ($match -and -not $match.PrimaryPartition)\r\n" +
                "    if($isLogical){\r\n" +
                "      $dl=''; $used=0; $lab=''\r\n" +
                "      if($p.DriveLetter -and [int][char]$p.DriveLetter -ne 0){ $dl=[string]$p.DriveLetter; try{ $v=Get-Volume -DriveLetter $p.DriveLetter -ErrorAction Stop; $used=[int64]($v.Size-$v.SizeRemaining); $lab=$v.FileSystemLabel }catch{} }\r\n" +
                "      \"LOG`t$($p.Offset)`t$dl`t$($p.Size)`t$used`t$lab\"\r\n" +
                "    }\r\n" +
                "  }\r\n" +
                "  \"EXT`t$($ext.Offset)\"\r\n" +
                "} else { 'NOEXT' }\r\n";
            string outp = Ps.Must(script, null, 60000, "Could not read the disk layout.");
            foreach (string raw in outp.Replace("\r", "").Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                string[] f = line.Split('\t');
                if (f[0] == "LOG" && f.Length >= 5)
                {
                    LogicalPart lp = new LogicalPart();
                    long.TryParse(f[1], out lp.Offset);
                    lp.Letter = (f[2].Length > 0) ? f[2][0] : '\0';
                    long.TryParse(f[3], out lp.SizeBytes);
                    long.TryParse(f[4], out lp.UsedBytes);
                    lp.Label = (f.Length >= 6) ? f[5] : "";
                    logicals.Add(lp);
                }
                else if (f[0] == "EXT" && f.Length >= 2)
                {
                    long.TryParse(f[1], out extOffset);
                }
            }
        }

        private void ConvertToUefiKeepDataWork(Job j, int diskNo, string ident, long extOffset, List<LogicalPart> logicals, string backupRoot)
        {
            string exe = Path.Combine(Environment.SystemDirectory, "mbr2gpt.exe");
            if (!File.Exists(exe)) throw new IOException("mbr2gpt.exe was not found on this PC (needs Windows 10 or 11).");
            VerifyTarget(diskNo, ident);
            string robo = Path.Combine(Environment.SystemDirectory, "robocopy.exe");
            // /COPYALL keeps ACLs + owner + auditing, /B reads in backup mode (this app runs elevated, so files the admin has
            // no ACL access to are still copied), /SL copies file symlinks as links. /COPYALL needs an NTFS/ReFS backup
            // folder; on FAT/exFAT fall back to data+attributes+times (and 2-second time matching for the verify pass).
            // /XJ: junctions are skipped, not followed (following them can loop or copy another volume).
            bool aclCapable = false;
            if (backupRoot != null)
            {
                try
                {
                    string fs = new DriveInfo(Path.GetPathRoot(backupRoot)).DriveFormat;
                    aclCapable = string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase) || string.Equals(fs, "ReFS", StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception) { }
                if (!aclCapable && logicals.Count > 0)
                    j.Log("Note: the backup folder is not on an NTFS drive, so file permissions (ACLs/owner) cannot be kept - only data, attributes and times are copied.");
            }
            string roTail = "/E " + (aclCapable ? "/COPYALL /DCOPY:DAT" : "/COPY:DAT /DCOPY:DAT /FFT") +
                            " /B /SL /R:1 /W:1 /XJ /NFL /NDL /NP /NJH /NJS";
            const string roExclude = " /XD \"System Volume Information\" \"$RECYCLE.BIN\"";

            // 1. Back up each logical partition to the backup folder, then VERIFY the copy before anything is removed.
            List<string[]> restorePlan = new List<string[]>();   // { backupDir, label, sizeBytes, usedBytes, originalLetter }
            foreach (LogicalPart lp in logicals)
            {
                char letter = lp.Letter;
                if (letter == '\0') letter = AssignTempLetterByOffset(diskNo, lp.Offset);
                if (letter == '\0') throw new IOException("Could not reach a logical partition to back it up (no drive letter). Nothing was changed.");
                string dir = Path.Combine(backupRoot, "dc_disk" + diskNo + "_off" + lp.Offset + "_" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                Directory.CreateDirectory(dir);
                j.Begin("Backing up " + letter + ":  (" + Util.Size(lp.UsedBytes) + ")", 0);
                j.Log("robocopy " + letter + ":\\ -> " + dir);
                StringBuilder ro = new StringBuilder();
                int rc = Proc.Run(robo, letter + ":\\ \"" + dir + "\" " + roTail + roExclude, j, null, ro);
                if (rc >= 8) throw new IOException("Backup of " + letter + ": failed (robocopy code " + rc + "). Nothing on the disk was changed.\r\n\r\n" + Proc.Tail(ro, 6));

                // robocopy stamps the drive root's Hidden+System attributes onto the backup folder - make it visible again.
                try
                {
                    DirectoryInfo bd = new DirectoryInfo(dir);
                    bd.Attributes = bd.Attributes & ~(FileAttributes.Hidden | FileAttributes.System);
                }
                catch (Exception) { }

                // Verify: a list-only pass compares every file (name, size, time) and counts files + bytes on both sides.
                // Exit bit 1 = some file is missing/different in the backup; 8+ = something could not be read.
                j.Begin("Verifying the backup of " + letter + ":", 0);
                StringBuilder vo = new StringBuilder();
                int vrc = Proc.Run(robo, letter + ":\\ \"" + dir + "\" " + roTail.Replace(" /NJS", "") + roExclude + " /L /BYTES", j, null, vo);
                if (vrc >= 8 || (vrc & 1) != 0)
                    throw new IOException("The backup of " + letter + ": does not match the partition (verify code " + vrc +
                        ") - some files are missing or differ in the backup, so NOTHING on the disk was changed.\r\n" +
                        "Close programs using " + letter + ": and try again.\r\n\r\n" + Proc.Tail(vo, 8));
                j.Log("Backup of " + letter + ": verified - every file and byte count matches.");

                restorePlan.Add(new string[] { dir, lp.Label ?? "", lp.SizeBytes.ToString(CultureInfo.InvariantCulture),
                                               lp.UsedBytes.ToString(CultureInfo.InvariantCulture), lp.Letter == '\0' ? "" : lp.Letter.ToString() });
            }

            // 2. Remove the logical partition(s) then the extended container (selected by exact byte offset).
            j.Begin("Removing the extra partition(s)", 0);
            VerifyTarget(diskNo, ident);
            StringBuilder del = new StringBuilder();
            del.Append("$dn=").Append(diskNo).Append("\r\n");
            foreach (LogicalPart lp in logicals)
                del.Append("Get-Partition -DiskNumber $dn | Where-Object { $_.Offset -eq ").Append(lp.Offset)
                   .Append(" } | Remove-Partition -Confirm:$false -ErrorAction Stop\r\n");
            del.Append("$e = Get-Partition -DiskNumber $dn | Where-Object { $_.Offset -eq ").Append(extOffset).Append(" }\r\n");
            del.Append("if($e){ $e | Remove-Partition -Confirm:$false -ErrorAction SilentlyContinue }\r\n");
            del.Append("$still = Get-Partition -DiskNumber $dn | Where-Object { $_.MbrType -eq 5 -or $_.MbrType -eq 15 -or $_.Type -like '*Extended*' }\r\n");
            del.Append("if($still){ throw 'An extended partition still remains after removal.' }\r\n");
            del.Append("'ok'\r\n");
            Ps.Must(del.ToString(), null, 5 * 60 * 1000,
                    "Could not remove the extra partition(s)." + (backupRoot != null ? " Your data is safe in:\r\n" + backupRoot : ""));

            // 3. Convert MBR -> GPT/UEFI. If it fails here, the extra partition is already removed - the data is still
            //    safe in the backup folder, and the error must say so.
            try { RunMbr2Gpt(j, diskNo); }
            catch (Exception ex)
            {
                throw new IOException(ex.Message +
                    (backupRoot != null ? "\r\n\r\nYour backed-up data is safe in:\r\n" + backupRoot +
                     "\r\n(The extra partition was removed but the disk was not converted. You can create a new partition and copy the data back.)" : ""));
            }

            // 4. Recreate the partition(s) and copy the data back.
            for (int ri = 0; ri < restorePlan.Count; ri++)
            {
                string[] rp = restorePlan[ri];
                string dir = rp[0]; string label = rp[1];
                long size = long.Parse(rp[2], CultureInfo.InvariantCulture);
                long used = long.Parse(rp[3], CultureInfo.InvariantCulture);
                // Space that must stay free for the partitions still to be recreated after this one, so that a
                // "does not fit at its old size" fallback can never swallow the whole disk.
                long reserve = 0;
                for (int k = ri + 1; k < restorePlan.Count; k++) reserve += long.Parse(restorePlan[k][2], CultureInfo.InvariantCulture);
                long minSize = used > 0 ? used + used / 20 + 64L * 1024 * 1024 : 16L * 1024 * 1024;

                // Prefer the partition's original drive letter when it is still free.
                char want = rp[4].Length > 0 ? char.ToUpperInvariant(rp[4][0]) : '\0';
                if (want != '\0')
                {
                    try { foreach (string ld in Environment.GetLogicalDrives()) if (ld.Length > 0 && char.ToUpperInvariant(ld[0]) == want) want = '\0'; }
                    catch (Exception) { want = '\0'; }
                }
                if (want == '\0') want = FirstFreeLetter(null);
                if (want == '\0') throw new IOException("Converted OK, but no drive letter is free to mount the recreated partition. Your data is safe in:\r\n" + dir);

                j.Begin("Recreating a partition and restoring its data", 0);
                string create =
                    "$dn=" + diskNo + "\r\n$sz=" + size.ToString(CultureInfo.InvariantCulture) +
                    "\r\n$reserve=" + reserve.ToString(CultureInfo.InvariantCulture) +
                    "\r\n$min=" + minSize.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                    "try { $p = New-Partition -DiskNumber $dn -Size $sz -ErrorAction Stop }\r\n" +
                    "catch {\r\n" +
                    "  $avail = [int64](Get-Disk -Number $dn).LargestFreeExtent - $reserve\r\n" +
                    "  $avail = [int64]([math]::Floor($avail / 1MB)) * 1MB - 1MB\r\n" +
                    "  if($avail -lt $min){ throw ('Not enough free space to recreate the partition (only {0} MB is available).' -f [int64]($avail / 1MB)) }\r\n" +
                    "  $p = New-Partition -DiskNumber $dn -Size $avail -ErrorAction Stop\r\n" +
                    "}\r\n" +
                    "Start-Sleep -Milliseconds 500\r\n" +
                    "$p | Format-Volume -FileSystem NTFS -NewFileSystemLabel " + Ps.Q(string.IsNullOrEmpty(label) ? "Data" : label) + " -Confirm:$false -Force | Out-Null\r\n" +
                    "Add-PartitionAccessPath -DiskNumber $dn -PartitionNumber $p.PartitionNumber -AccessPath '" + want + ":\\' -ErrorAction Stop\r\n" +
                    "$q = Get-Partition -DriveLetter " + want + " -ErrorAction SilentlyContinue\r\n" +
                    "if($q -and $q.DiskNumber -eq $dn -and $q.PartitionNumber -eq $p.PartitionNumber){ 'LETTER=" + want + "' } else { 'LETTER=' }\r\n";
                string letterOut = Ps.Must(create, null, 5 * 60 * 1000,
                    "Converted OK, but could not recreate a data partition. Your data is safe in:\r\n" + dir);
                // Only an explicit, verified LETTER= line is trusted (never a stray character from other output).
                Match lm = Regex.Match(letterOut, @"LETTER=([A-Za-z])");
                char nl = lm.Success ? char.ToUpperInvariant(lm.Groups[1].Value[0]) : '\0';
                if (nl == '\0') throw new IOException("Converted OK, but the recreated partition got no drive letter. Your data is safe in:\r\n" + dir);
                j.Log("robocopy " + dir + " -> " + nl + ":\\");
                StringBuilder ro2 = new StringBuilder();
                int rc2 = Proc.Run(robo, "\"" + dir + "\" " + nl + ":\\ " + roTail, j, null, ro2);
                if (rc2 >= 8) throw new IOException("Converted OK, but copying data back failed (robocopy code " + rc2 + "). Your data is safe in:\r\n" + dir);
            }

            j.Summary = "Disk " + diskNo + " is now GPT/UEFI" + (restorePlan.Count > 0 ? " and your data was restored" : "") + ".\r\n\r\n" +
                        "Connect it internally and boot in UEFI mode (Secure Boot can stay ON; no CSM needed). On your HP 290 it should now be a UEFI boot option." +
                        (backupRoot != null ? "\r\n\r\nYour backup copy is KEPT at:\r\n" + backupRoot + "\r\nDelete it once you've confirmed everything is fine." : "");
        }

        // Give the partition at this byte offset a drive letter (for backup); returns '\0' if it couldn't.
        private char AssignTempLetterByOffset(int diskNo, long offset)
        {
            string script =
                "$p = Get-Partition -DiskNumber " + diskNo + " | Where-Object { $_.Offset -eq " + offset + " } | Select-Object -First 1\r\n" +
                "if($p -and -not $p.DriveLetter){ try{ Add-PartitionAccessPath -DiskNumber " + diskNo + " -PartitionNumber $p.PartitionNumber -AssignDriveLetter -ErrorAction Stop }catch{}; $p = Get-Partition -DiskNumber " + diskNo + " -PartitionNumber $p.PartitionNumber }\r\n" +
                "if($p -and $p.DriveLetter -and [int][char]$p.DriveLetter -ne 0){ 'LETTER=' + [string]$p.DriveLetter } else { 'LETTER=' }\r\n";
            string o = Ps.Must(script, null, 60000, "Could not assign a drive letter to a partition.");
            Match m = Regex.Match(o, @"LETTER=([A-Za-z])");
            if (!m.Success) return '\0';
            char letter = char.ToUpperInvariant(m.Groups[1].Value[0]);
            // Verify the assigned letter really maps to the partition at this exact offset (never trust a stray letter).
            try
            {
                string check = Ps.Must("$p = Get-Partition -DriveLetter " + letter + " -ErrorAction SilentlyContinue\r\n" +
                    "if($p -and $p.DiskNumber -eq " + diskNo + " -and [int64]$p.Offset -eq " + offset + "){ 'OK' } else { 'NO' }\r\n",
                    null, 30000, "Could not verify the assigned drive letter.");
                if (check.IndexOf("OK", StringComparison.Ordinal) < 0) return '\0';
            }
            catch (Exception) { return '\0'; }
            return letter;
        }

        // Make sure the disk we are about to modify is still the one we targeted, and never this PC's Windows.
        private void VerifyTarget(int diskNo, string ident)
        {
            DiskInfo now = Inventory.Find(diskNo);
            if (now == null) throw new IOException("The target disk (Disk " + diskNo + ") is no longer connected - aborting before any change.");
            if (now.Identity != ident) throw new IOException("Disk " + diskNo + " changed identity (it may have re-enumerated / a different drive is now at that number) - aborting before any change.");
            if (now.HostsWindows) throw new IOException("Refusing: Disk " + diskNo + " is this PC's own running Windows disk.");
        }

        // mbr2gpt validate + convert on a disk (throws with the tool's output on any failure).
        private void RunMbr2Gpt(Job j, int diskNo)
        {
            string exe = Path.Combine(Environment.SystemDirectory, "mbr2gpt.exe");
            if (!File.Exists(exe)) throw new IOException("mbr2gpt.exe was not found on this PC (needs Windows 10 or 11).");
            j.Cancelable = false;   // never kill mbr2gpt mid-rewrite of the partition table
            j.Begin("Checking disk " + diskNo + " can be converted", 0);
            j.Log("mbr2gpt /validate /disk:" + diskNo + " /allowFullOS");
            StringBuilder vo = new StringBuilder();
            int vc = Proc.Run(exe, "/validate /disk:" + diskNo + " /allowFullOS", j, null, vo);
            if (vc != 0)
                throw new IOException("mbr2gpt validation failed (code " + vc + "). Nothing was changed.\r\n\r\n" + Proc.Tail(vo, 8));
            j.Begin("Converting disk " + diskNo + " to GPT/UEFI", 0);
            j.Log("mbr2gpt /convert /disk:" + diskNo + " /allowFullOS");
            StringBuilder co = new StringBuilder();
            int cc = Proc.Run(exe, "/convert /disk:" + diskNo + " /allowFullOS", j, null, co);
            if (cc != 0)
                throw new IOException("The conversion did not complete (mbr2gpt code " + cc + "):\r\n\r\n" + Proc.Tail(co, 8) +
                    "\r\n\r\nIf it failed part-way, try again from the DriveCloner rescue (WinPE) environment, where the disk is fully offline.");
        }

        // (Re)write Legacy BIOS boot files on an MBR disk so it starts on CSM/Legacy PCs. GPT->MBR is one-way, so not attempted.
        private void MakeLegacyBoot(ComboBox cbo)
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            DiskInfo d = SelectedBootDisk(cbo);
            if (d == null) return;

            if ((d.Style ?? "").ToUpperInvariant().Contains("GPT"))
            {
                Info("Disk " + d.Number + " is GPT (UEFI-style).\r\n\r\n" +
                     "Windows has no safe in-place way to turn GPT back into MBR/Legacy (mbr2gpt is one-way, and a GPT->MBR conversion would " +
                     "have to wipe the disk). To get a Legacy/CSM drive, clone or restore onto a disk that is MBR.\r\n\r\n" +
                     "In practice almost every PC from the last decade boots UEFI, so converting TO UEFI is usually the better fix.");
                return;
            }

            DialogResult go = MessageBox.Show(this,
                "Set / repair Legacy (BIOS) boot on:\r\n" + d + "\r\n\r\n" +
                "This (re)writes the Legacy boot files so the disk starts on older CSM/Legacy PCs. It only writes boot files - it does NOT " +
                "repartition the disk or touch your Windows, programs or data.\r\n\r\nContinue?",
                "Set / repair Legacy boot", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if (go != DialogResult.OK) return;

            int diskNo = d.Number;
            string ident = d.Identity;
            StartOp(delegate(Job j)
            {
                j.Begin("Writing Legacy boot files on disk " + diskNo, 0);
                VerifyTarget(diskNo, ident);   // still the same disk, and never this PC's own Windows disk
                string script =
                    "$dn = " + diskNo + "\r\n" +
                    "$added = New-Object System.Collections.ArrayList\r\n" +
                    "$rc = -1; $winL = ''; $sysL = ''\r\n" +
                    "function Find-Win($dn){\r\n" +
                    "  foreach($p in (Get-Partition -DiskNumber $dn | Sort-Object Size -Descending)){\r\n" +
                    "    $dl = $p.DriveLetter\r\n" +
                    "    if($dl){ if(Test-Path ('{0}:\\Windows\\System32\\ntoskrnl.exe' -f $dl)){ return $p } }\r\n" +
                    "  }\r\n" +
                    "  return $null\r\n" +
                    "}\r\n" +
                    "try {\r\n" +   // the finally below removes the temporary drive letters even when something throws
                    "$win = Find-Win $dn\r\n" +
                    "if(-not $win){\r\n" +
                    "  foreach($p in (Get-Partition -DiskNumber $dn | Where-Object { -not $_.DriveLetter -and $_.Size -gt 15GB })){\r\n" +
                    "    try{ Add-PartitionAccessPath -DiskNumber $dn -PartitionNumber $p.PartitionNumber -AssignDriveLetter -ErrorAction Stop; [void]$added.Add($p.PartitionNumber) }catch{}\r\n" +
                    "  }\r\n" +
                    "  $win = Find-Win $dn\r\n" +
                    "}\r\n" +
                    "if(-not $win){ throw 'No bootable Windows was found on that disk (no \\Windows\\System32\\ntoskrnl.exe).' }\r\n" +
                    "$winL = (Get-Partition -DiskNumber $dn -PartitionNumber $win.PartitionNumber).DriveLetter\r\n" +
                    "$sys = Get-Partition -DiskNumber $dn | Sort-Object Offset | Select-Object -First 1\r\n" +
                    "$sysL = $sys.DriveLetter\r\n" +
                    "if(-not $sysL){\r\n" +
                    "  try{ Add-PartitionAccessPath -DiskNumber $dn -PartitionNumber $sys.PartitionNumber -AssignDriveLetter -ErrorAction Stop; [void]$added.Add($sys.PartitionNumber); $sysL=(Get-Partition -DiskNumber $dn -PartitionNumber $sys.PartitionNumber).DriveLetter }catch{}\r\n" +
                    "}\r\n" +
                    "if(-not $sysL){ $sysL = $winL }\r\n" +
                    "$sysPart = Get-Partition -DiskNumber $dn | Where-Object { $_.DriveLetter -eq $sysL } | Select-Object -First 1\r\n" +
                    "try{ Set-Partition -DiskNumber $dn -PartitionNumber $sysPart.PartitionNumber -IsActive $true -ErrorAction Stop }catch{}\r\n" +
                    "& \"$env:windir\\System32\\bcdboot.exe\" ('{0}:\\Windows' -f $winL) /s ('{0}:' -f $sysL) /f BIOS\r\n" +
                    "$rc = $LASTEXITCODE\r\n" +
                    "} finally {\r\n" +
                    "foreach($pn in $added){ try{ $l=(Get-Partition -DiskNumber $dn -PartitionNumber $pn).DriveLetter; if($l){ Remove-PartitionAccessPath -DiskNumber $dn -PartitionNumber $pn -AccessPath ('{0}:\\' -f $l) -ErrorAction Stop } }catch{} }\r\n" +
                    "}\r\n" +
                    "if($rc -ne 0){ throw ('bcdboot failed with code {0}.' -f $rc) }\r\n" +
                    "'Legacy boot written. Windows={0}: System={1}:' -f $winL,$sysL\r\n";
                string outp = Ps.Must(script, null, 10 * 60 * 1000,
                    "Could not write the Legacy boot files on disk " + diskNo + ".");
                j.Log(outp);
                j.Summary = "Legacy (BIOS) boot files were written on disk " + diskNo + ".\r\n\r\n" +
                            "It will boot on PCs that have CSM/Legacy enabled, connected internally. (UEFI-only PCs still need the UEFI/GPT conversion.)";
            }, delegate { PopulateBootDiskCombo(cbo); });
        }

        // Universal Restore: add drivers to an offline (restored/cloned) Windows so it boots on other hardware.
        private void InjectDriversIntoWindows()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string winFolder;
            using (FolderBrowserDialog fb = new FolderBrowserDialog())
            {
                fb.Description = "Select the WINDOWS folder of the restored/cloned install (e.g. E:\\Windows).";
                if (fb.ShowDialog(this) != DialogResult.OK) return;
                winFolder = fb.SelectedPath;
            }
            if (!Directory.Exists(Path.Combine(winFolder, "System32")))
            { Info("That folder does not look like a Windows folder (no System32 inside). Pick the install's \\Windows folder."); return; }
            string imageRoot = Directory.GetParent(winFolder).FullName;
            if (!imageRoot.EndsWith("\\")) imageRoot += "\\";

            string driversDir;
            DialogResult useThisPc = MessageBox.Show(this,
                "Use THIS computer's own drivers?\r\n\r\n" +
                "Yes - this PC's drivers (use when the restored Windows will run on hardware like this machine).\r\n" +
                "No - pick a driver folder or vendor WinPE/driver pack instead.",
                "Universal Restore - driver source", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (useThisPc == DialogResult.Cancel) return;
            if (useThisPc == DialogResult.Yes)
            {
                driversDir = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory), @"Windows\System32\DriverStore\FileRepository");
            }
            else
            {
                using (FolderBrowserDialog fb = new FolderBrowserDialog())
                {
                    fb.Description = "Select the folder of drivers (.inf files, any subfolders) to inject.";
                    if (fb.ShowDialog(this) != DialogResult.OK) return;
                    driversDir = fb.SelectedPath;
                }
            }
            if (!Directory.Exists(driversDir) || Directory.GetFiles(driversDir, "*.inf", SearchOption.AllDirectories).Length == 0)
            { Info("No .inf drivers were found in that folder."); return; }

            StartOp(delegate(Job j)
            {
                j.Begin("Injecting drivers into the restored Windows", 0);
                j.Log("Target: " + imageRoot + "   Drivers: " + driversDir);
                StringBuilder o = new StringBuilder();
                int rc = Proc.Run(Path.Combine(Environment.SystemDirectory, "dism.exe"),
                                  "/Image:\"" + imageRoot + "\" /Add-Driver /Driver:\"" + driversDir + "\" /Recurse /ForceUnsigned", j, null, o);
                if (rc != 0) throw new IOException("dism /Add-Driver failed (exit " + rc + "): " + Proc.Tail(o, 6));
                j.Summary = "Drivers were injected into the Windows at " + imageRoot + ". It should now boot on that hardware " +
                            "(for Intel VMD/RST machines, also set SATA/VMD mode in that PC's BIOS to match).";
            });
        }

        private static char FirstFreeLetter(char[] exclude)
        {
            HashSet<char> used = new HashSet<char>();
            try { foreach (string d in Environment.GetLogicalDrives()) if (!string.IsNullOrEmpty(d)) used.Add(char.ToUpperInvariant(d[0])); }
            catch (Exception) { }
            if (exclude != null) foreach (char e in exclude) used.Add(char.ToUpperInvariant(e));
            for (char c = 'D'; c <= 'Z'; c++) if (!used.Contains(c)) return c;
            return '\0';
        }

        // Apply a captured .wim to a brand-new dynamic VHDX and make it UEFI-bootable (ready for a Gen-2 Hyper-V VM).
        private void RestoreWimToVhdx()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string wim;
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Choose the Windows image (.wim) to put on a VHDX";
                dlg.Filter = "Windows image (*.wim)|*.wim|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                wim = dlg.FileName;
            }
            string vhdx;
            using (SaveFileDialog dlg = Dlg.Save())
            {
                dlg.Title = "Save the bootable VHDX as";
                dlg.Filter = "Virtual disk (*.vhdx)|*.vhdx";
                dlg.FileName = Path.GetFileNameWithoutExtension(wim) + ".vhdx";
                try { dlg.InitialDirectory = Path.GetDirectoryName(wim); } catch (Exception) { }
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                vhdx = dlg.FileName;
            }
            if (File.Exists(vhdx) && MessageBox.Show(this, Path.GetFileName(vhdx) + " already exists and will be replaced.",
                    "DriveCloner", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            long sizeMbDefault = 131072;   // 128 GB max; dynamic, so it only uses the image's real size on disk.

            // Which image inside the .wim? Ask only when it holds more than one.
            List<WimEdition> editions;
            Cursor = Cursors.WaitCursor;
            try { editions = Wim.Editions(wim); }
            catch (Exception ex) { Info("Could not read that image file:\r\n\r\n" + ex.Message); return; }
            finally { Cursor = Cursors.Default; }
            if (editions.Count == 0) { Info("No Windows image was found inside " + Path.GetFileName(wim) + "."); return; }
            WimEdition edition = editions[0];
            if (editions.Count > 1)
            {
                edition = PickWimEdition(editions, Path.GetFileName(wim));
                if (edition == null) return;
            }
            int index = edition.Index;

            // The image must fit inside the virtual disk, and the (growing) .vhdx must fit on the drive that holds it.
            const long mb = 1024L * 1024;
            if (edition.Size > 0)
            {
                long needMb = edition.Size / mb + edition.Size / mb / 8 + 2048;   // image + 12% + room for the boot partitions
                if (needMb > sizeMbDefault) sizeMbDefault = needMb;                // a bigger image gets a bigger (still dynamic) disk
                try
                {
                    DriveInfo od = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(vhdx)));
                    long free = od.AvailableFreeSpace;
                    try { if (File.Exists(vhdx)) free += new FileInfo(vhdx).Length; } catch (Exception) { }   // it is replaced
                    if (free < edition.Size + 1024 * mb)
                    {
                        Info("That image needs about " + Util.Size(edition.Size) + " once unpacked, but drive " + od.Name +
                             " has only " + Util.Size(free) + " free. Choose another place for the .vhdx.");
                        return;
                    }
                }
                catch (Exception) { }   // a network path etc.: cannot check, the apply reports a full disk itself
            }
            long sizeMb = sizeMbDefault;

            StartOp(delegate(Job j)
            {
                j.ShowBytes = false;
                if (File.Exists(vhdx))
                {
                    try { File.Delete(vhdx); }
                    catch (Exception ex)
                    {
                        throw new IOException("The existing " + Path.GetFileName(vhdx) + " could not be replaced (" + ex.Message.Split('\r')[0] +
                                              "). If it is attached or used by a VM, detach it / shut the VM down first.");
                    }
                }
                char efi = FirstFreeLetter(null);
                char win = FirstFreeLetter(new char[] { efi });
                if (efi == '\0' || win == '\0') throw new IOException("No free drive letters are available to build the VHDX.");

                j.Begin("Creating and partitioning the VHDX", 0);
                j.Log("Creating " + vhdx + " (dynamic, up to " + (sizeMb / 1024) + " GB) and laying out UEFI/GPT...");
                bool ok = false;
                try
                {
                    DiskPart.CreateBootableGptVhdx(vhdx, sizeMb, efi, win);
                    j.Begin("Applying the Windows image to the VHDX", 0);
                    j.Log("Applying image " + index + (edition.Name.Length > 0 ? " (" + edition.Name + ")" : "") + " from " + wim + "...");
                    Wim.Apply(j, wim, index, win + ":\\");
                    j.Begin("Making the VHDX bootable", 0);
                    Wim.MakeBootable(j, win + ":\\", efi, "UEFI");
                    ok = true;
                    j.Summary = "Created a bootable VHDX:\r\n" + vhdx + "\r\n\r\n" +
                        "In Hyper-V Manager: New -> Virtual Machine -> Generation 2 -> \"Use an existing virtual hard disk\" -> pick this .vhdx, " +
                        "then Start it. If the image was generalized, the first boot runs Windows setup. " +
                        "(If it won't start, turn off Secure Boot for that VM in its Settings -> Security.)";
                }
                finally
                {
                    try { DiskPart.Detach(vhdx); }
                    catch (Exception ex) { j.Log("Could not detach the VHDX: " + ex.Message.Split('\r')[0]); }
                    if (!ok)
                    {
                        // a half-built disk is useless - do not leave it behind
                        try { if (File.Exists(vhdx)) { File.Delete(vhdx); j.Log("Removed the incomplete " + Path.GetFileName(vhdx) + "."); } }
                        catch (Exception ex) { j.Log("The incomplete " + vhdx + " could not be removed: " + ex.Message.Split('\r')[0]); }
                    }
                }
            });
        }

        // Lets the user choose one image (edition) of a multi-image .wim. Returns null when cancelled.
        private WimEdition PickWimEdition(List<WimEdition> editions, string fileName)
        {
            using (Form f = new Form())
            {
                f.Text = "Choose the Windows edition";
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MaximizeBox = false; f.MinimizeBox = false; f.ShowInTaskbar = false;
                f.StartPosition = FormStartPosition.CenterParent;
                f.ClientSize = new Size(560, 300);
                Label l = new Label();
                l.Text = fileName + " holds " + editions.Count + " images. Pick the one to put on the VHDX:";
                l.SetBounds(12, 10, 536, 20);
                ListBox lb = new ListBox();
                lb.SetBounds(12, 34, 536, 212);
                lb.HorizontalScrollbar = true;
                foreach (WimEdition e in editions) lb.Items.Add(e);
                lb.SelectedIndex = 0;
                Button ok = new Button(); ok.Text = "OK"; ok.DialogResult = DialogResult.OK; ok.SetBounds(372, 258, 84, 30);
                Button cancel = new Button(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(464, 258, 84, 30);
                lb.DoubleClick += delegate { if (lb.SelectedItem != null) f.DialogResult = DialogResult.OK; };
                f.AcceptButton = ok; f.CancelButton = cancel;
                f.Controls.AddRange(new Control[] { l, lb, ok, cancel });
                Ui.Fit(f);
                if (f.ShowDialog(this) != DialogResult.OK) return null;
                return lb.SelectedItem as WimEdition;
            }
        }

        // Convert a .vhd/.vhdx/.img to a compact dynamic .vhdx via Hyper-V's Convert-VHD.
        private void ConvertToDynamic()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string src;
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Choose the image to convert";
                dlg.Filter = "Disk images (*.vhd;*.vhdx;*.img)|*.vhd;*.vhdx;*.img|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                src = dlg.FileName;
            }
            string dst;
            using (SaveFileDialog dlg = Dlg.Save())
            {
                dlg.Title = "Save the dynamic VHDX as";
                dlg.Filter = "Dynamic VHDX (*.vhdx)|*.vhdx";
                dlg.FileName = Path.GetFileNameWithoutExtension(src) + "-dyn.vhdx";
                try { dlg.InitialDirectory = Path.GetDirectoryName(src); } catch (Exception) { }
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                dst = dlg.FileName;
            }
            StartOp(delegate(Job j)
            {
                j.Begin("Converting to dynamic VHDX", 0);
                j.Log("Convert-VHD " + src + " -> " + dst + " (this reads the whole image once)...");
                Ps.Must("Convert-VHD -Path " + Ps.Q(src) + " -DestinationPath " + Ps.Q(dst) + " -VHDType Dynamic",
                        null, 4 * 60 * 60 * 1000,
                        "Could not convert the image. This uses Hyper-V's Convert-VHD - if it is missing, enable the " +
                        "\"Hyper-V Module for Windows PowerShell\" feature, or run it from a PC that has it.");
                j.Summary = "Converted to a compact dynamic disk:\r\n" + dst + "\r\n\r\nYou can Attach Image... this .vhdx directly.";
            });
        }

        // Create or verify a .sha256 sidecar for a backup file.
        private void HashBackup(bool create)
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string file;
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = create ? "Choose the backup to checksum" : "Choose the backup to verify";
                dlg.Filter = "Backups (*.vhd;*.vhdx;*.img;*.wim)|*.vhd;*.vhdx;*.img;*.wim|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                file = dlg.FileName;
            }
            string side = file + ".sha256";
            if (!create && !File.Exists(side)) { Info("No checksum file (" + Path.GetFileName(side) + ") was found next to it. Use \"Create checksum\" first (ideally right after the backup)."); return; }
            StartOp(delegate(Job j)
            {
                j.Cancelable = true;
                j.Begin(create ? "Creating checksum" : "Verifying backup", 0);
                string hash = Sha256File(j, file);
                if (create)
                {
                    File.WriteAllText(side, hash + " *" + Path.GetFileName(file) + "\r\n");
                    j.Summary = "Checksum written to " + Path.GetFileName(side) + ".";
                }
                else
                {
                    string want = (File.ReadAllText(side).Trim().Split(' ')[0] ?? "").Trim();
                    bool ok = string.Equals(want, hash, StringComparison.OrdinalIgnoreCase);
                    j.Summary = ok ? "VERIFIED - the backup matches its checksum; it is intact."
                                   : "MISMATCH - the backup does NOT match its checksum. It is corrupted or was changed.\r\nExpected " + want + "\r\nGot      " + hash;
                    j.SummaryIsWarning = !ok;
                }
            });
        }

        private static string Sha256File(Job j, string path)
        {
            using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                byte[] buf = new byte[4 * 1024 * 1024];
                long total = fs.Length, done = 0; int n;
                DateTime last = DateTime.UtcNow;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    if (j.CancelRequested) throw new OperationCanceledException();
                    sha.TransformBlock(buf, 0, n, null, 0);
                    done += n;
                    if ((DateTime.UtcNow - last).TotalSeconds >= 5)
                    { j.Log("  hashed " + (done >> 20) + " / " + (total >> 20) + " MB..."); last = DateTime.UtcNow; }
                }
                sha.TransformFinalBlock(buf, 0, 0);
                StringBuilder sb = new StringBuilder();
                foreach (byte b in sha.Hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        private TabPage BuildRecoveryTab()
        {
            TabPage page = new TabPage("Recovery & Accounts");
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;

            Label l1 = new Label();
            l1.Text = "Target Windows partition (offline/mounted drive or running OS):";
            l1.SetBounds(12, 10, 480, 18);

            cbRecTargetDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            cbRecTargetDrive.SetBounds(12, 30, 210, 24);
            cbRecTargetDrive.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cbRecTargetDrive.SelectedIndexChanged += delegate { UpdateRecoveryDriveStatus(); };

            btnRecRefreshDrives.Text = "Refresh";
            btnRecRefreshDrives.SetBounds(228, 28, 62, 27);
            btnRecRefreshDrives.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecRefreshDrives.Click += delegate { RefreshRecoveryDrives(); };

            btnRecAttachImage.Text = "Disk Image...";
            btnRecAttachImage.SetBounds(296, 28, 108, 27);
            btnRecAttachImage.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecAttachImage.Click += delegate { AttachImageTarget(); };

            btnRecAttachVm.Text = "Hyper-V VM...";
            btnRecAttachVm.SetBounds(410, 28, 96, 27);
            btnRecAttachVm.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecAttachVm.Click += delegate { AttachVmTarget(); };

            btnRecDetachImage.Text = "Detach";
            btnRecDetachImage.SetBounds(512, 28, 58, 27);
            btnRecDetachImage.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecDetachImage.Click += delegate { DetachImageTarget(); };

            btnRecReclaimZeros.Text = "Reclaim Zeros...";
            btnRecReclaimZeros.SetBounds(576, 28, 128, 27);
            btnRecReclaimZeros.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecReclaimZeros.Click += delegate { ReclaimZerosInImage(); };

            lblRecUtilmanStatus.Text = "Select a Windows partition to inspect Utilman recovery status or audit offline SAM accounts.";
            lblRecUtilmanStatus.ForeColor = SystemColors.GrayText;
            lblRecUtilmanStatus.SetBounds(12, 60, 722, 18);
            lblRecUtilmanStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            btnRecEnableUtilman.Text = "Enable Utilman CMD";
            btnRecEnableUtilman.SetBounds(12, 84, 150, 30);
            btnRecEnableUtilman.Click += delegate { StartEnableUtilman(); };

            btnRecRestoreUtilman.Text = "Restore Utilman";
            btnRecRestoreUtilman.SetBounds(166, 84, 128, 30);
            btnRecRestoreUtilman.Click += delegate { StartRestoreUtilman(); };

            btnRecAuditSam.Text = "Audit Offline SAM";
            btnRecAuditSam.SetBounds(298, 84, 132, 30);
            btnRecAuditSam.Click += delegate { StartAuditOfflineSam(); };

            btnRecExtractHashes.Text = "Extract Hashes (drive)";
            btnRecExtractHashes.SetBounds(434, 84, 156, 30);
            btnRecExtractHashes.Click += delegate { StartExtractOfflineHashes(); };

            btnRecExtractImage.Text = "Extract from Image...";
            btnRecExtractImage.SetBounds(594, 84, 140, 30);
            btnRecExtractImage.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecExtractImage.Click += delegate { StartExtractHashesFromImage(); };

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
            // The closed box stays 300px for layout; widen the opened list so full entries are readable.
            cbRecLocalUsers.DropDownWidth = 560;

            Button btnRecLoadLocal = new Button();
            btnRecLoadLocal.Text = "Audit & Log Users";
            btnRecLoadLocal.SetBounds(398, 161, 145, 27);
            btnRecLoadLocal.Click += delegate { AuditAndPopulateLocalUsers(); };

            btnRecEnableLive.Text = "Enable";
            btnRecEnableLive.SetBounds(548, 161, 88, 27);
            btnRecEnableLive.Click += delegate { SetLiveAccountState(true); };

            btnRecDisableLive.Text = "Disable";
            btnRecDisableLive.SetBounds(642, 161, 88, 27);
            btnRecDisableLive.Click += delegate { SetLiveAccountState(false); };

            Label lPass = new Label();
            lPass.Text = "New Password:";
            lPass.SetBounds(12, 202, 92, 18);

            txtRecNewPass.SetBounds(108, 199, 282, 23);
            txtRecNewPass.UseSystemPasswordChar = true;

            btnRecResetPass.Text = "Set Local Password";
            btnRecResetPass.SetBounds(398, 197, 165, 28);
            btnRecResetPass.Click += delegate { StartResetLocalPassword(); };

            btnRecOfflineReset.Text = "Reset Offline Password...";
            btnRecOfflineReset.SetBounds(573, 196, 161, 30);
            btnRecOfflineReset.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecOfflineReset.Click += delegate { StartOfflineReset(); };

            btnRecMakeAdmin.Text = "Make Admin (this PC)";
            btnRecMakeAdmin.SetBounds(398, 227, 165, 27);
            btnRecMakeAdmin.Click += delegate { SetLiveAdmin(true); };

            btnRecRemoveAdmin.Text = "Remove Admin (this PC)";
            btnRecRemoveAdmin.SetBounds(573, 227, 161, 27);
            btnRecRemoveAdmin.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecRemoveAdmin.Click += delegate { SetLiveAdmin(false); };

            btnRecShowOnLogin.Text = "Show on Login Screen";
            btnRecShowOnLogin.SetBounds(398, 258, 165, 27);
            btnRecShowOnLogin.Click += delegate { MakeAccountVisibleOnLogin(); };

            btnRecHideFromLogin.Text = "Hide from Login Screen";
            btnRecHideFromLogin.SetBounds(573, 258, 161, 27);
            btnRecHideFromLogin.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRecHideFromLogin.Click += delegate { HideAccountFromLogin(); };

            btnRecDeleteUser.Text = "Delete Local User";
            btnRecDeleteUser.SetBounds(12, 258, 160, 27);
            btnRecDeleteUser.Click += delegate { StartDeleteLocalUser(); };

            Label lNewUser = new Label();
            lNewUser.Text = "Name:";
            lNewUser.SetBounds(12, 231, 44, 18);

            txtRecNewUser.SetBounds(58, 228, 108, 23);

            chkRecNewUserAdmin.Text = "Admin";
            chkRecNewUserAdmin.SetBounds(170, 230, 58, 20);

            btnRecCreateUser.Text = "Create";
            btnRecCreateUser.SetBounds(230, 227, 74, 27);
            btnRecCreateUser.Click += delegate { StartCreateLocalUser(); };

            btnRecRenameUser.Text = "Rename";
            btnRecRenameUser.SetBounds(308, 227, 82, 27);
            btnRecRenameUser.Click += delegate { StartRenameLocalUser(); };

            page.Controls.AddRange(new Control[] {
                l1, cbRecTargetDrive, btnRecRefreshDrives, btnRecAttachImage, btnRecAttachVm, btnRecDetachImage, btnRecReclaimZeros, lblRecUtilmanStatus,
                btnRecEnableUtilman, btnRecRestoreUtilman, btnRecAuditSam, btnRecExtractHashes, btnRecExtractImage,
                sep, l2, lUser, cbRecLocalUsers, btnRecLoadLocal, btnRecEnableLive, btnRecDisableLive,
                btnRecMakeAdmin, btnRecRemoveAdmin, btnRecShowOnLogin, btnRecHideFromLogin, btnRecDeleteUser,
                lPass, txtRecNewPass, btnRecResetPass, btnRecOfflineReset,
                lNewUser, txtRecNewUser, chkRecNewUserAdmin, btnRecCreateUser, btnRecRenameUser
            });

            // Let every button on this tab size itself to its text, so the caption is never clipped
            // at higher DPI / display-scaling settings. Height is pinned so the layout still looks right.
            foreach (Control c in page.Controls)
            {
                Button b = c as Button;
                if (b == null) continue;
                b.AutoSize = true;
                b.AutoSizeMode = AutoSizeMode.GrowAndShrink;
                b.AutoEllipsis = false;
                b.MinimumSize = new Size(0, 27);
                b.Padding = new Padding(8, 0, 8, 0);
            }

            // The top drive/image row is laid out by hand. Measure each caption in the real font and pack the buttons
            // from the right edge, so none of them clip at higher DPI / display scaling, then let the drive dropdown
            // fill whatever width is left. (Fixed pixel widths clipped "Refresh"->"Refre" etc. at 125% scaling.)
            int rowRight = 734, rowGap = 6, rowY = 28, rowH = 27, rowX = rowRight;
            foreach (Button b in new Button[] { btnRecReclaimZeros, btnRecDetachImage, btnRecAttachVm, btnRecAttachImage, btnRecRefreshDrives })
            {
                b.AutoSize = false;
                b.MinimumSize = new Size(0, 0);
                b.Padding = new Padding(0);                 // the general styling loop above adds 16px padding that would eat into the width and clip the caption
                int w = TextRenderer.MeasureText(b.Text, b.Font).Width + 28;
                rowX -= w;
                b.SetBounds(rowX, rowY, w, rowH);
                b.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                rowX -= rowGap;
            }
            cbRecTargetDrive.SetBounds(12, 30, Math.Max(120, rowX - 12), 24);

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

        // Select the first target that is NOT the running-OS drive (i.e. a freshly attached offline Windows).
        private void SelectFirstOfflineWindows()
        {
            for (int i = 0; i < cbRecTargetDrive.Items.Count; i++)
            {
                string item = cbRecTargetDrive.Items[i] as string;
                if (item != null && item.Length >= 3 &&
                    !string.Equals(item.Substring(0, 3), Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
                {
                    cbRecTargetDrive.SelectedIndex = i;
                    return;
                }
            }
        }

        // Attach a .vhd/.vhdx read-write from inside the app so it appears in the target dropdown.
        private void AttachImageTarget()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            if (recAttachedVhd != null) { Info("DriveCloner already has an image attached:\r\n" + recAttachedVhd + "\r\n\r\nDetach it before attaching another."); return; }
            string path;
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Attach a virtual disk (.vhd / .vhdx) as a drive";
                dlg.Filter = "Virtual disks (*.vhd;*.vhdx;*.avhdx)|*.vhd;*.vhdx;*.avhdx|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                path = dlg.FileName;
            }
            if (!File.Exists(path)) { Info("That file was not found."); return; }

            // diskpart refuses virtual disks that are encrypted, NTFS-compressed, or sparse. Detect those up
            // front and, for the common sparse case, offer to clear the sparse FLAG (instant, no expansion).
            FileAttributes at;
            try { at = File.GetAttributes(path); } catch (Exception) { at = 0; }
            if ((at & FileAttributes.Encrypted) != 0)
            {
                Info("This .vhd is EFS-encrypted, which diskpart cannot attach. Decrypt it first (right-click the file - " +
                     "Properties - Advanced - uncheck 'Encrypt contents'), then try again.");
                return;
            }
            if ((at & FileAttributes.Compressed) != 0)
            {
                Info("This .vhd is NTFS-compressed, which diskpart cannot attach. Uncompress it (right-click - Properties - " +
                     "Advanced - uncheck 'Compress contents', or move it to a non-compressed folder) and try again. Note it will " +
                     "expand to its full size on disk once uncompressed.");
                return;
            }
            if ((at & FileAttributes.SparseFile) != 0)
            {
                // Do NOT clear the sparse flag: on a large virtual disk that forces NTFS to allocate the file's
                // full logical size, which can fill the drive. The safe fix is to convert it to a dynamic disk.
                Info("This .vhd is a SPARSE file, which diskpart cannot attach.\r\n\r\n" +
                     "Do NOT just clear the sparse flag - on a large disk that tries to allocate its full size and can " +
                     "fill your drive. Instead, convert it to a compact DYNAMIC disk on a drive that has room, then attach that:\r\n\r\n" +
                     "    Convert-VHD -Path \"" + path + "\" -DestinationPath \"<D>:\\copy.vhdx\" -VHDType Dynamic\r\n\r\n" +
                     "(run in an elevated PowerShell; the new .vhdx is only as big as the real data). Then use Attach Image... on the .vhdx.");
                return;
            }

            StartOp(delegate(Job j)
            {
                j.Begin("Attaching " + Path.GetFileName(path), 0);
                DiskPart.Attach(path);   // read-write, in place (no copy, no extra disk space)
                recAttachedVhd = path;
                j.Summary = "Attached " + Path.GetFileName(path) + " read-write. Its Windows partition is selected as the target - " +
                            "click 'Audit & Log Users'. Press 'Detach' when finished so your edits flush and the file unlocks.";
            }, delegate { RefreshRecoveryDrives(); SelectFirstOfflineWindows(); });
        }

        // Pick a Hyper-V VM and attach its current boot disk read-write, so its offline Windows appears in the
        // target dropdown for the account / Utilman / hash tools - no need to hunt for the .vhdx file by hand.
        private void AttachVmTarget()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            if (recAttachedVhd != null) { Info("DriveCloner already has an image attached:\r\n" + recAttachedVhd + "\r\n\r\nDetach it before attaching another."); return; }

            List<VmInfo> vms;
            try
            {
                Cursor = Cursors.WaitCursor;
                try { vms = HyperV.List(); } finally { Cursor = Cursors.Default; }
            }
            catch (Exception ex)
            {
                Info("Could not list the Hyper-V virtual machines. Is Hyper-V turned on?\r\n\r\n" + ex.Message +
                     "\r\n\r\nFor another VM program, use \"Disk Image...\" and pick the VM's .vhdx file directly.");
                return;
            }
            if (vms.Count == 0)
            {
                Info("No Hyper-V virtual machines were found.\r\n\r\n" +
                     "If this PC does have VMs, Hyper-V refused to list them - usually because DriveCloner is not running as " +
                     "administrator, or your account is not in the \"Hyper-V Administrators\" group. Right-click DriveCloner and " +
                     "\"Run as administrator\", or add your account to that group.\r\n\r\n" +
                     "For a VM from another program (VirtualBox/VMware), use \"Disk Image...\" and pick its .vhdx/.vhd file directly.");
                return;
            }

            VmInfo vm = PickVm(vms);
            if (vm == null) return;

            // The VM must be OFF. Attaching a running (or saved/paused) VM's disk read-write would corrupt it:
            // two writers on one disk, and a saved/paused VM resumes expecting its disk unchanged.
            string state;
            try { state = HyperV.State(vm.Name); }
            catch (Exception ex) { Info(ex.Message); return; }
            if (!VmStateIsOff(state))
            {
                Info("\"" + vm.Name + "\" is " + state.Trim() + ". Shut the VM down (not saved/paused - fully Off) before attaching its disk, " +
                     "or editing it would corrupt the VM.");
                return;
            }

            // Ask Hyper-V for the CURRENT boot disk: after a checkpoint the VM runs on a new .avhdx, so the cached
            // list entry can be stale. BootDiskPath returns the live top disk, which is the one safe to write to.
            string path;
            try { path = HyperV.BootDiskPath(vm.Name); }
            catch (Exception ex) { Info(ex.Message); return; }
            if (string.IsNullOrEmpty(path))
            { Info("\"" + vm.Name + "\" has no virtual hard disk attached (it may use a pass-through physical disk). Nothing to attach."); return; }
            if (!File.Exists(path))
            { Info("The VM's disk file was not found:\r\n" + path); return; }

            FileAttributes at;
            try { at = File.GetAttributes(path); } catch (Exception) { at = 0; }
            if ((at & (FileAttributes.Encrypted | FileAttributes.Compressed | FileAttributes.SparseFile)) != 0)
            {
                Info("The VM's disk\r\n    " + path + "\r\nis encrypted, NTFS-compressed or sparse, which diskpart cannot attach. " +
                     "Use \"Disk Image...\" on that file for the detailed fix, or convert it to a plain dynamic .vhdx first.");
                return;
            }

            string name = vm.Name, disk = path;
            StartOp(delegate(Job j)
            {
                j.Begin("Attaching the disk of VM " + name, 0);
                DiskPart.Attach(disk);   // read-write, in place (no copy, no extra disk space)
                recAttachedVhd = disk;
                j.Summary = "Attached the disk of \"" + name + "\" (" + Path.GetFileName(disk) + ") read-write. Its Windows partition is " +
                            "selected as the target - click 'Audit & Log Users', reset a password, etc. Press 'Detach' when finished " +
                            "so your edits flush and the VM can start again.";
            }, delegate { RefreshRecoveryDrives(); SelectFirstOfflineWindows(); });
        }

        // Small modal list of Hyper-V VMs. Returns the chosen VM, or null when cancelled.
        private VmInfo PickVm(List<VmInfo> vms)
        {
            using (Form f = new Form())
            {
                f.Text = "Attach a Hyper-V virtual machine";
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MaximizeBox = false; f.MinimizeBox = false; f.ShowInTaskbar = false;
                f.StartPosition = FormStartPosition.CenterParent;
                f.ClientSize = new Size(560, 300);
                Label l = new Label();
                l.Text = "Pick a VM. Its disk is attached read-write, so the VM must be shut down (Off):";
                l.SetBounds(12, 10, 536, 20);
                ListBox lb = new ListBox();
                lb.SetBounds(12, 34, 536, 212);
                lb.HorizontalScrollbar = true;
                foreach (VmInfo v in vms) lb.Items.Add(v);
                lb.SelectedIndex = 0;
                Button ok = new Button(); ok.Text = "Attach"; ok.DialogResult = DialogResult.OK; ok.SetBounds(372, 258, 84, 30);
                Button cancel = new Button(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(464, 258, 84, 30);
                lb.DoubleClick += delegate { if (lb.SelectedItem != null) f.DialogResult = DialogResult.OK; };
                f.AcceptButton = ok; f.CancelButton = cancel;
                f.Controls.AddRange(new Control[] { l, lb, ok, cancel });
                Ui.Fit(f);
                if (f.ShowDialog(this) != DialogResult.OK) return null;
                return lb.SelectedItem as VmInfo;
            }
        }

        // Reclaim "fake" zero space from a sparse disk image: deallocate clusters that are all zeros.
        private void ReclaimZerosInImage()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string path;
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Reclaim zero space from a disk image (sparse .vhd/.vhdx/.img)";
                dlg.Filter = "Disk images (*.vhd;*.vhdx;*.img;*.raw;*.dd)|*.vhd;*.vhdx;*.img;*.raw;*.dd|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                path = dlg.FileName;
            }
            if (!File.Exists(path)) { Info("That file was not found."); return; }
            if (recAttachedVhd != null && string.Equals(recAttachedVhd, path, StringComparison.OrdinalIgnoreCase))
            { Info("Detach this image before reclaiming its space."); return; }
            if (MessageBox.Show(this,
                "Reclaim unused (all-zero) space inside:\r\n" + path + "\r\n\r\n" +
                "This deallocates only clusters that contain nothing but zeros - real data is read and left untouched. " +
                "It can take a while on a large image (it reads the allocated data once). Proceed?",
                "DriveCloner - Reclaim Zeros", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            StartOp(delegate(Job j)
            {
                j.Begin("Reclaiming zero space", 0);
                j.Cancelable = true;
                long freed = ZeroSpaceReclaimer.Reclaim(j, path, false);
                j.Summary = "Reclaimed " + Util.Size(freed) + " of zero space from " + Path.GetFileName(path) + ".";
            });
        }

        // Finds the virtual-disk FILE that backs a drive letter (e.g. an attached .vhdx/.avhdx), or null if that
        // letter is on a physical disk. Lets Detach release a disk even when the app did not attach it this session.
        private static string VirtualDiskFileBehind(char letter)
        {
            try
            {
                foreach (DiskInfo d in Inventory.List())
                {
                    bool hasLetter = false;
                    foreach (PartInfo p in d.Parts) if (p.Letter == letter) { hasLetter = true; break; }
                    if (!hasLetter) continue;
                    if (d.Bus != null && d.Bus.StartsWith("Virtual", StringComparison.Ordinal) &&
                        !string.IsNullOrEmpty(d.Location) && d.Location.IndexOf(':') == 1 && File.Exists(d.Location))
                        return d.Location;
                    return null;   // the letter is on a physical disk
                }
            }
            catch (Exception) { }
            return null;
        }

        // Detach a virtual disk. Normally releases the one DriveCloner attached this session; if it attached none
        // (e.g. the app was restarted, or the disk was attached elsewhere), it offers to detach the virtual disk
        // backing the currently selected target - so a VM disk never stays locked and blocking the VM from booting.
        private void DetachImageTarget()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string path = recAttachedVhd;
            if (path == null)
            {
                string root = SelectedRecoveryRoot();
                char letter = (root != null && root.Length >= 1) ? char.ToUpperInvariant(root[0]) : '\0';
                string backing = letter == '\0' ? null : VirtualDiskFileBehind(letter);
                if (backing == null)
                {
                    Info("DriveCloner has not attached an image this session, and the selected target (" +
                         (root ?? "none") + ") is not a virtual disk DriveCloner can detach.\r\n\r\n" +
                         "If a disk is stuck attached, detach it in Disk Management (right-click the disk - Detach VHD).");
                    return;
                }
                if (string.Equals(Path.GetPathRoot(Environment.SystemDirectory), root, StringComparison.OrdinalIgnoreCase))
                { Info("That is the running Windows drive - it will not be detached."); return; }
                if (MessageBox.Show(this,
                    "DriveCloner didn't attach anything this session, but " + letter + ":\\ is backed by a virtual disk:\r\n    " +
                    backing + "\r\n\r\nDetach it now? (Do this before starting the VM that owns it.)",
                    "DriveCloner - Detach Virtual Disk", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return;
                path = backing;
            }
            string target = path;
            StartOp(delegate(Job j)
            {
                j.Begin("Detaching " + Path.GetFileName(target), 0);
                DiskPart.Detach(target);
                if (string.Equals(recAttachedVhd, target, StringComparison.OrdinalIgnoreCase)) recAttachedVhd = null;
                j.Summary = "Detached " + Path.GetFileName(target) + ". Changes are flushed to the disk file; the VM that owns it can start again.";
            }, delegate { RefreshRecoveryDrives(); });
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
            string samPathAudit = Path.Combine(root, "Windows", "System32", "config", "SAM");
            if (!File.Exists(samPathAudit)) { Info("SAM not found under " + Path.Combine(root, "Windows", "System32", "config") + "."); return; }
            StartOp(delegate(Job j)
            {
                j.Begin("Listing accounts in the offline SAM", 0);
                List<SamAccount> users = HiveHashExtractor.ListUsers(samPathAudit);
                j.Log("=== Local accounts on " + root + " ===");
                foreach (SamAccount u in users) j.Log("  " + u.ToString());
                j.Summary = "Found " + users.Count + " local account(s) on " + root + " (listed above). Use \"Reset Offline Password...\" to change or blank one.";
            });
        }

        private void StartExtractOfflineHashes()
        {
            string root = SelectedRecoveryRoot();
            if (root == null) { Info("Select a target Windows partition first."); return; }
            if (string.Equals(root, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
            {
                Info("Cannot mount the active SAM/SYSTEM hives of the currently running Windows OS because they are locked by the kernel. Select an offline Windows drive.");
                return;
            }
            string samPath = Path.Combine(root, "Windows", "System32", "config", "SAM");
            string sysPath = Path.Combine(root, "Windows", "System32", "config", "SYSTEM");
            if (!File.Exists(samPath) || !File.Exists(sysPath))
            {
                Info("SAM or SYSTEM registry hive not found under " + Path.Combine(root, "Windows", "System32", "config") + ".");
                return;
            }
            string wordlist = AskWordlist();
            StartOp(delegate(Job j)
            {
                j.Begin("Extracting offline NTLM hashes", 0);
                j.Log("Reading SAM and SYSTEM hives from " + root + "...");
                List<string> hashes = HiveHashExtractor.Extract(samPath, sysPath);
                j.Log("=== Offline SAM NTLM Hashes (" + root + ") ===");
                foreach (string line in hashes)
                    j.Log("  " + line);
                string pwdump = SaveHashes(j, hashes);
                int recovered = wordlist != null ? CrackAndLog(j, hashes, wordlist) : -1;
                if (wordlist != null) Hashcat.Suggest(j, pwdump, wordlist);
                j.Summary = "Extracted " + hashes.Count + " account hash(es) from " + root + "." +
                    (recovered >= 0 ? " " + recovered + " weak password(s) recovered - see the log." : " Check the log below (or DriveCloner.log) to copy them.");
            });
        }

        // Point at a disk image / backup; it is mounted, the Windows partition is found, the SAM is read, then it is detached.
        private void StartExtractHashesFromImage()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            if (openedChild != null || openedMount != null) { Info("A backup is open for copying files. Press \"Close opened backup\" first."); return; }
            string path;
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Choose a disk image or backup to read the SAM from";
                dlg.Filter = "Disk images (*.vhd;*.vhdx;*.img;*.raw;*.dd;*.bin)|*.vhd;*.vhdx;*.img;*.raw;*.dd;*.bin|All files (*.*)|*.*";
                string start = RestoreStartFolder();
                if (start != null) dlg.InitialDirectory = start;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                path = dlg.FileName;
            }
            if (!File.Exists(path)) { Info("That file was not found."); return; }
            string wordlist = AskWordlist();
            StartOp(delegate(Job j) { ExtractHashesFromImageWork(j, path, wordlist); });
        }

        // Optional wordlist for recovering weak passwords; Cancel/skip returns null.
        private string AskWordlist()
        {
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Optional: choose a password wordlist to recover WEAK passwords (Cancel to skip)";
                dlg.Filter = "Wordlists (*.txt;*.lst;*.dic)|*.txt;*.lst;*.dic|All files (*.*)|*.*";
                return dlg.ShowDialog(this) == DialogResult.OK ? dlg.FileName : null;
            }
        }

        // Cracks the extracted hashes against a wordlist and logs recovered plaintext; returns how many were recovered.
        private static int CrackAndLog(Job job, List<string> hashes, string wordlist)
        {
            job.Begin("Recovering passwords from the wordlist", 0);
            job.Log("Trying to recover weak passwords from " + wordlist + " ...");
            Dictionary<string, string> found = PasswordCracker.Crack(hashes, wordlist, delegate(string p) { job.Log(p); });
            job.Log("=== Recovered passwords ===");
            int rec = 0;
            foreach (string line in hashes)
            {
                if (line.StartsWith("#")) continue;
                string[] f = line.Split(':');
                if (f.Length < 4) continue;
                string nt = f[3].ToLowerInvariant();
                if (nt == PasswordCracker.BlankNt) job.Log("  " + f[0] + " : (blank / no password)");
                else if (found.ContainsKey(nt)) { job.LogUi("  " + f[0] + " : " + found[nt]); rec++; }
                else job.Log("  " + f[0] + " : (not in wordlist - likely strong)");
            }
            job.Log(rec + " weak password(s) recovered.");
            return rec;
        }

        // Saves extracted pwdump lines to a file for external tools; returns the path (or null).
        private static string SaveHashes(Job job, List<string> hashes)
        {
            try
            {
                string dir = Path.Combine(Ventoy.AppDir, "hashes");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "hashes-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".pwdump");
                List<string> clean = new List<string>();
                foreach (string l in hashes) if (!l.StartsWith("#")) clean.Add(l);
                File.WriteAllLines(path, clean.ToArray());
                job.Log("Saved " + clean.Count + " line(s) to " + path + "  (pwdump format - contains credential hashes; delete when done).");
                return path;
            }
            catch (Exception ex) { job.Log("Could not save the .pwdump file: " + ex.Message); return null; }
        }

        private void StartOfflineReset()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string root = SelectedRecoveryRoot();
            if (root == null) { Info("Select a target Windows partition first."); return; }
            if (string.Equals(root, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
            {
                Info("That is the running Windows drive - offline reset is for a different, offline Windows install. Use \"Set Local Password\" for this PC.");
                return;
            }
            string samPath = Path.Combine(root, "Windows", "System32", "config", "SAM");
            string sysPath = Path.Combine(root, "Windows", "System32", "config", "SYSTEM");
            if (!File.Exists(samPath) || !File.Exists(sysPath))
            {
                Info("SAM or SYSTEM not found under " + Path.Combine(root, "Windows", "System32", "config") + ".");
                return;
            }
            List<SamAccount> users;
            try { users = HiveHashExtractor.ListUsers(samPath); }
            catch (Exception ex) { Info("Could not read the accounts from that SAM: " + ex.Message); return; }
            if (users.Count == 0) { Info("No local accounts were found in that SAM."); return; }

            uint rid;
            string pw;
            ResetPasswordForm.AccountAction action;
            using (ResetPasswordForm dlg = new ResetPasswordForm(users, root))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                action = dlg.Action;
                rid = dlg.Rid;
                pw = dlg.NewPassword;
            }
            string name = "";
            foreach (SamAccount u in users) if (u.Rid == rid) name = u.Name;

            if (action == ResetPasswordForm.AccountAction.Promote)
            {
                LaunchChntpw(samPath, name);
                return;
            }

            StartOp(delegate(Job j)
            {
                if (action == ResetPasswordForm.AccountAction.Enable)
                {
                    j.Begin("Enabling the account", 0);
                    j.Log("Enabling " + name + " (RID " + rid + ") on " + root + "...");
                    HiveHashExtractor.SetEnabled(samPath, rid, true);
                    j.Summary = "\"" + name + "\" is now ENABLED on " + root + ". On a workgroup PC it shows on the sign-in screen and can be " +
                        "fast-switched to (if it has no password, set one with Reset first).";
                }
                else if (action == ResetPasswordForm.AccountAction.Disable)
                {
                    j.Begin("Disabling the account", 0);
                    j.Log("Disabling " + name + " (RID " + rid + ") on " + root + "...");
                    HiveHashExtractor.SetEnabled(samPath, rid, false);
                    j.Summary = "\"" + name + "\" is now DISABLED on " + root + ".";
                }
                else
                {
                    j.Begin(pw == null ? "Blanking the password" : "Setting the password", 0);
                    j.Log((pw == null ? "Blanking" : "Setting") + " the password for " + name + " (RID " + rid + ") on " + root + "...");
                    HiveHashExtractor.SetPassword(samPath, sysPath, rid, pw);
                    j.Summary = (pw == null ? "The password for \"" + name + "\" was blanked" : "The password for \"" + name + "\" was set") +
                        " on the offline Windows at " + root + ". The original SAM was backed up (SAM.<time>.bak). Boot it and sign in" +
                        (pw == null ? " with a blank password." : " with the new password.");
                }
            });
        }

        private static void ExtractHashesFromImageWork(Job job, string imagePath, string wordlist)
        {
            job.Cancelable = false;
            job.ShowBytes = false;
            string ext = Path.GetExtension(imagePath).ToLowerInvariant();
            bool isVhd = ext == ".vhd" || ext == ".vhdx";
            Directory.CreateDirectory(OpenedFolder);
            string tag = Guid.NewGuid().ToString("N").Substring(0, 8);

            // Preferred path for everything except .vhdx: read SAM/SYSTEM straight out of the image
            // (no mount, no copy; the original file is opened read-only and never modified - works on sparse backups).
            if (ext != ".vhdx")
            {
                string outDir = Path.Combine(OpenedFolder, "hives-" + tag);
                string samFile = null, sysFile = null;
                try
                {
                    job.Begin("Reading hives from " + Path.GetFileName(imagePath), 0);
                    job.Log("Reading SAM and SYSTEM directly from the image (nothing is mounted; the file is not changed)...");
                    ImageHiveReader.ExtractHives(imagePath, outDir, out samFile, out sysFile);
                    job.Log("Extracting hashes...");
                    List<string> hashes = HiveHashExtractor.Extract(samFile, sysFile);
                    job.Log("=== Offline SAM NTLM Hashes (" + Path.GetFileName(imagePath) + ") ===");
                    foreach (string line in hashes) job.Log("  " + line);
                    string pwdump = SaveHashes(job, hashes);
                    int recovered = wordlist != null ? CrackAndLog(job, hashes, wordlist) : -1;
                    if (wordlist != null) Hashcat.Suggest(job, pwdump, wordlist);
                    job.Summary = "Extracted " + hashes.Count + " account hash(es) from " + Path.GetFileName(imagePath) +
                        " (read directly - nothing was mounted, copied, or modified)." +
                        (recovered >= 0 ? " " + recovered + " weak password(s) recovered from the wordlist - see the log." : "");
                }
                finally
                {
                    try { if (samFile != null) File.Delete(samFile); } catch (Exception) { }
                    try { if (sysFile != null) File.Delete(sysFile); } catch (Exception) { }
                    try { if (Directory.Exists(outDir)) Directory.Delete(outDir, true); } catch (Exception) { }
                }
                return;
            }

            string child = null;     // differencing child for .vhd/.vhdx (keeps the original untouched)
            string tempVhd = null;   // temporary mountable copy for a raw/sparse image
            string attachPath;

            // diskpart cannot attach a VHD that is sparse, NTFS-compressed or encrypted. DriveCloner saves
            // its .vhd backups SPARSE, so those cannot be mounted in place - we copy them to a plain file
            // (space permitting). We NEVER modify the original backup to make it mountable.
            bool mountableInPlace = false;
            if (isVhd)
            {
                try
                {
                    FileAttributes a = File.GetAttributes(imagePath);
                    mountableInPlace = (a & (FileAttributes.SparseFile | FileAttributes.Compressed | FileAttributes.Encrypted)) == 0;
                }
                catch (Exception) { }
            }

            if (isVhd && mountableInPlace)
            {
                child = Path.Combine(OpenedFolder, "hashget-" + tag + ext);
                job.Begin("Opening " + Path.GetFileName(imagePath), 0);
                job.Log("Attaching " + imagePath + " through a throwaway child disk (the original file is not changed)...");
                DiskPart.AttachThroughChild(imagePath, child);
                attachPath = child;
            }
            else if (isVhd)
            {
                // Sparse/compressed/encrypted VHD: copy to a plain file - the original is never modified.
                attachPath = CopyToPlainVhdAndAttach(job, imagePath, ext, tag, out tempVhd);
            }
            else
            {
                long len = new FileInfo(imagePath).Length;
                if (len < 512 || len % 512 != 0)
                    throw new IOException("This raw image's size is not a whole number of 512-byte sectors, so it cannot be mounted as a disk.");
                tempVhd = Path.Combine(OpenedFolder, "hashget-" + tag + ".vhd");
                long free = -1;
                try { free = new DriveInfo(Path.GetPathRoot(tempVhd)).AvailableFreeSpace; } catch (Exception) { }
                if (free >= 0 && free < len + 1024 * 1024)
                    throw new IOException("Not enough room to make a temporary mountable copy of this raw image (needs about " + Util.Size(len) +
                        " free on " + Path.GetPathRoot(tempVhd) + "). Convert it to a .vhd on a bigger drive, or restore it to a spare disk first.");
                job.Begin("Preparing a mountable copy", len);
                job.Log("Raw image: writing a temporary mountable .vhd copy (" + Util.Size(len) + ")...");
                using (FileIO inp = new FileIO(imagePath, false))
                using (FileIO outp = new FileIO(tempVhd, true))
                {
                    CopyEngine.Copy(job, inp, outp, len, false, false, null);
                    outp.SetLength(len);
                    byte[] footer = Vhd.Footer(len);
                    outp.Write(len, footer, footer.Length);
                    outp.Flush();
                }
                job.Begin("Opening the copy", 0);
                DiskPart.Attach(tempVhd);
                attachPath = tempVhd;
            }

            try
            {
                DiskInfo vd = null;
                for (int i = 0; i < 15 && vd == null; i++)
                {
                    Thread.Sleep(1000);
                    foreach (DiskInfo d in Inventory.List())
                        if (string.Equals(d.Location, attachPath, StringComparison.OrdinalIgnoreCase)) { vd = d; break; }
                }
                if (vd == null) throw new IOException("Windows attached the image, but it did not show up as a drive.");
                if (vd.IsOffline)
                {
                    job.Log("Bringing the attached image online...");
                    DiskPart.Online(vd.Number);
                }

                string root = null;
                for (int i = 0; i < 8 && root == null; i++)
                {
                    root = FindConfigRoot(vd.Number);
                    if (root == null) Thread.Sleep(1000);
                }
                if (root == null)
                {
                    // No lettered volume carries \Windows; give the biggest partition a letter and look again.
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
                                    null, 60000, "Could not assign a drive letter to the image's partition.");
                        }
                        catch (Exception ex) { job.Log(ex.Message.Split('\r')[0]); }
                        for (int i = 0; i < 5 && root == null; i++)
                        {
                            Thread.Sleep(1000);
                            root = FindConfigRoot(vd.Number);
                        }
                    }
                }
                if (root == null)
                    throw new IOException("No readable Windows installation (\\Windows\\System32\\config\\SAM) was found in " +
                        Path.GetFileName(imagePath) + ". If the volume is BitLocker-encrypted, unlock it first.");

                string samPath = Path.Combine(root, "Windows", "System32", "config", "SAM");
                string sysPath = Path.Combine(root, "Windows", "System32", "config", "SYSTEM");
                job.Log("Extracting from " + Path.GetFileName(imagePath) + " (opened as " + root.Substring(0, 2) + ")...");
                List<string> hashes = HiveHashExtractor.Extract(samPath, sysPath);
                job.Log("=== Offline SAM NTLM Hashes (" + Path.GetFileName(imagePath) + ") ===");
                foreach (string line in hashes) job.Log("  " + line);
                job.Summary = "Extracted " + hashes.Count + " account hash(es) from " + Path.GetFileName(imagePath) +
                    ". See the log below (or DriveCloner.log). The image was detached and the temporary copy removed.";
            }
            finally
            {
                try { DiskPart.Detach(attachPath); }
                catch (Exception ex) { job.Log("Could not detach the image: " + ex.Message.Split('\r')[0]); }
                if (child != null) { try { File.Delete(child); } catch (Exception) { } }
                if (tempVhd != null) { try { File.Delete(tempVhd); } catch (Exception) { } }
            }
        }

        // Used when a sparse/compressed/encrypted VHD can't be mounted in place: copy it to a plain (non-sparse)
        // file. The ORIGINAL backup is never modified.
        private static string CopyToPlainVhdAndAttach(Job job, string imagePath, string ext, string tag, out string tempVhd)
        {
            long flen = new FileInfo(imagePath).Length;
            tempVhd = Path.Combine(OpenedFolder, "hashget-" + tag + ext);
            long vfree = -1;
            try { vfree = new DriveInfo(Path.GetPathRoot(tempVhd)).AvailableFreeSpace; } catch (Exception) { }
            if (vfree >= 0 && vfree < flen + 1024 * 1024)
                throw new IOException("This backup is sparse/compressed, which Windows cannot mount directly, so a full non-sparse copy is needed (" +
                    Util.Size(flen) + "), but " + Path.GetPathRoot(tempVhd) + " has only " + Util.Size(Math.Max(0, vfree)) +
                    " free. Either free that much space, or - better - restore the backup to a spare disk and audit that, or audit the source Windows drive directly.");
            job.Begin("Preparing a mountable copy", flen);
            job.Log("Writing a non-sparse copy (" + Util.Size(flen) + ")...");
            using (FileIO inp = new FileIO(imagePath, false))
            using (FileIO outp = new FileIO(tempVhd, true))
            {
                CopyEngine.Copy(job, inp, outp, inp.Length, false, false, null);
                outp.Flush();
            }
            job.Begin("Opening the copy", 0);
            DiskPart.Attach(tempVhd);
            return tempVhd;
        }

        // Root like "E:\" of the partition on this disk that holds \Windows\System32\config\SAM, or null.
        private static string FindConfigRoot(int diskNumber)
        {
            DiskInfo now = Inventory.Find(diskNumber);
            if (now == null) return null;
            foreach (PartInfo p in now.Parts)
            {
                if (p.Letter == '\0') continue;
                try
                {
                    if (File.Exists(p.Letter + ":\\Windows\\System32\\config\\SAM")) return p.Letter + ":\\";
                }
                catch (Exception) { }
            }
            return null;
        }

        private void AuditAndPopulateLocalUsers()
        {
            AuditAndPopulateLocalUsers(true);
        }

        // announce = false for a silent auto-refresh after an operation (no "Found N users" popup);
        // errors are still shown either way.
        private void AuditAndPopulateLocalUsers(bool announce)
        {
            cbRecLocalUsers.Items.Clear();
            string root = SelectedRecoveryRoot();
            bool live = IsRunningOsRoot(root);
            List<UserAccountInfo> users;
            try
            {
                users = live ? UserAccountExtractor.GetLocalUsers() : GetOfflineUsers(root);
            }
            catch (Exception ex)
            {
                AppendLog(live ? "=== Local User & Administrator Audit (this PC) ==="
                               : "=== Offline Windows Account Audit on " + root + " ===");
                AppendLog("  ERROR: " + ex.Message);
                Info((live ? "Could not read the local accounts: " : "Could not read the offline accounts: ") + ex.Message +
                     (live ? "\r\n\r\nIf you just renamed the account you are signed in with, sign out and back in (or reboot) to clear " +
                             "Windows' name/SID cache, then try again." : ""));
                return;
            }
            AppendLog(live ? "=== Local User & Administrator Audit (this PC) ==="
                           : "=== Offline Windows Account Audit on " + root + " ===");
            if (!live)
                AppendLog("  (Offline target: account state and Administrators-group membership are read from the SAM hive. " +
                          "[Administrator] marks the built-in RID-500 account and any account in the Administrators group.)");
            foreach (UserAccountInfo u in users)
            {
                cbRecLocalUsers.Items.Add(u);
                AppendLog("  " + u.ToString());
                AppendLog("    Login screen: " + u.VisibilityReason);
                if (u.Description.Length > 0)
                    AppendLog("    Desc: " + u.Description);
            }
            if (!live)
            {
                try
                {
                    string sw = Path.Combine(root, "Windows", "System32", "config", "SOFTWARE");
                    string sy = Path.Combine(root, "Windows", "System32", "config", "SYSTEM");
                    bool tag = File.Exists(Path.Combine(root, "Windows", "System32", "Sysprep", "Sysprep_succeeded.tag"));
                    OfflineLogin.SysprepInfo si = OfflineLogin.ReadSysprep(null, File.Exists(sw) ? sw : null, File.Exists(sy) ? sy : null, tag);
                    AppendLog("  Deployment / sysprep state: " + si.Summary.Replace("\r\n", "\r\n   "));
                }
                catch (Exception) { }
            }
            if (cbRecLocalUsers.Items.Count > 0)
                cbRecLocalUsers.SelectedIndex = 0;
            if (announce)
                Info("Found " + users.Count + (live ? " local" : " offline") + " user(s) on " + (live ? "this PC" : root) +
                     ". Details written to the log.");
        }

        // True when the target is the running Windows (so live cmdlets apply); false for an offline/mounted install.
        private bool IsRunningOsRoot(string root)
        {
            return root == null ||
                   string.Equals(root, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase);
        }

        // Builds the account list for an offline/mounted Windows install from its SAM hive (+ the SOFTWARE
        // UserList for login visibility). RID is kept so edits can target the right account.
        private List<UserAccountInfo> GetOfflineUsers(string root)
        {
            string samPath = Path.Combine(root, "Windows", "System32", "config", "SAM");
            if (!File.Exists(samPath))
                throw new FileNotFoundException("No offline Windows (\\Windows\\System32\\config\\SAM) was found on " + root + ".");

            Dictionary<string, int> userList;
            try { userList = OfflineLogin.ReadUserList(null, root); }
            catch (Exception) { userList = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); }

            List<UserAccountInfo> list = new List<UserAccountInfo>();
            foreach (SamAccount a in HiveHashExtractor.ListUsers(samPath))
            {
                UserAccountInfo info = new UserAccountInfo();
                info.Offline = true;
                info.Username = a.Name;
                info.Rid = a.Rid;
                info.IsEnabled = !a.Disabled;
                // Read real Administrators-group membership from the SAM (the Builtin\Aliases\00000220 'C' record),
                // not just the built-in RID-500 - so an account promoted/created as admin shows as Administrator.
                bool inAdmins = a.BuiltinAdmin;
                try { inAdmins = inAdmins || HiveHashExtractor.IsAliasMember(samPath, 0x220, a.Rid); } catch (Exception) { }
                info.IsAdministrator = inAdmins;
                info.InUsersGroup = true;                // unknown offline - don't flag "not in Users" as a hide reason
                int flag;
                info.UserListFlag = userList.TryGetValue(a.Name, out flag) ? flag : -1;
                list.Add(info);
            }
            return list;
        }

        // Launches chntpw (the proven offline SAM editor) on the selected drive's SAM for the chosen user,
        // so you can promote it to Administrator (menu option 3) with validated code rather than a hand-rolled edit.
        private void LaunchChntpw(string samPath, string username)
        {
            string exe = FindChntpw();
            if (exe == null)
            {
                Info("chntpw.exe was not found. Put the Windows build of chntpw.exe next to DriveCloner.exe (or on PATH) - it ships with " +
                     "Hiren's BootCD PE and the chntpw project - then try again. (Offline group promotion is done by chntpw, not DriveCloner, " +
                     "because that edit must be exactly right.)");
                return;
            }
            try
            {
                string args = "/k \"\"" + exe + "\" -u \"" + username + "\" \"" + samPath + "\"\"";
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", args);
                psi.UseShellExecute = true;
                psi.WorkingDirectory = Path.GetDirectoryName(exe);
                Process.Start(psi);
                AppendLog("Launched chntpw on " + samPath + " for \"" + username + "\". In its User Edit Menu press 3 (Promote user to " +
                          "administrator), then q, then y to write the change. Back it up first if unsure.");
            }
            catch (Exception ex) { Info("Could not launch chntpw: " + ex.Message); }
        }

        private static string FindChntpw()
        {
            List<string> cands = new List<string>();
            try { cands.Add(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath) ?? ".", "chntpw.exe")); } catch (Exception) { }
            cands.Add(Path.Combine(Ventoy.AppDir, "chntpw.exe"));
            try { foreach (string p in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')) { string t = p.Trim(); if (t.Length > 0) cands.Add(Path.Combine(t, "chntpw.exe")); } } catch (Exception) { }
            foreach (string c in cands) { try { if (File.Exists(c)) return c; } catch (Exception) { } }
            return null;
        }

        // Add/remove the selected LIVE account to/from the local Administrators group (by SID, locale-independent).
        private void SetLiveAdmin(bool add)
        {
            UserAccountInfo selected = cbRecLocalUsers.SelectedItem as UserAccountInfo;
            if (selected == null) { Info("Click 'Audit & Log Users' and select a user account first."); return; }
            string username = selected.Username;
            string root = SelectedRecoveryRoot();
            if (!IsRunningOsRoot(root))
            {
                if (!selected.Offline) { Info("Re-run 'Audit & Log Users' for the selected offline drive first."); return; }
                string offSam = Path.Combine(root, "Windows", "System32", "config", "SAM");
                if (add)
                {
                    LaunchChntpw(offSam, username);   // promotion to admin on an offline SAM is done by chntpw
                    return;
                }
                uint remRid = selected.Rid;
                StartOp(delegate(Job j)
                {
                    j.Begin("Removing admin rights (offline)", 0);
                    HiveHashExtractor.RemoveAliasMember(offSam, 0x220, remRid);   // 0x220 = Administrators alias
                    j.Summary = "'" + username + "' (RID " + remRid + ") was removed from the Administrators group on the offline " +
                                "Windows at " + root + ". The SAM was backed up (SAM.<time>.bak) and the change was verified.";
                }, delegate { AuditAndPopulateLocalUsers(false); });
                return;
            }
            StartOp(delegate(Job j)
            {
                j.Begin((add ? "Granting" : "Removing") + " admin rights", 0);
                string ignore = add ? "MemberExists" : "MemberNotFound|ObjectNotFound";
                string cmd = (add ? "Add-LocalGroupMember" : "Remove-LocalGroupMember") + " -SID S-1-5-32-544 -Member " + Ps.Q(username);
                // "already a member" / "not a member" means the goal is already met - treat as success.
                Ps.Must("try { " + cmd + " -ErrorAction Stop } catch { if ($_.FullyQualifiedErrorId -notmatch '" + ignore + "') { throw } }",
                        null, 30000, "Could not " + (add ? "add" : "remove") + " '" + username + "' " + (add ? "to" : "from") + " the Administrators group.");
                j.Summary = add
                    ? "'" + username + "' is now an administrator on this PC (it may already have been one)."
                    : "'" + username + "' is no longer in the local Administrators group on this PC.";
            }, delegate { AuditAndPopulateLocalUsers(false); });
        }

        // Make the selected LIVE local account appear on the login / switch-user screen.
        // This does NOT grant access - the account's password is still required to sign in.
        // Three reasons an enabled local account is hidden, all fixed here:
        //   1. the account is disabled            -> Enable-LocalUser
        //   2. it is not in the local Users group -> Add-LocalGroupMember -SID S-1-5-32-545
        //   3. a Winlogon UserList value hides it -> remove that value
        private void MakeAccountVisibleOnLogin()
        {
            UserAccountInfo selected = cbRecLocalUsers.SelectedItem as UserAccountInfo;
            if (selected == null) { Info("Click 'Audit & Log Users' and select a user account first."); return; }
            string username = selected.Username;
            string root = SelectedRecoveryRoot();
            if (!IsRunningOsRoot(root))
            {
                if (!selected.Offline) { Info("Re-run 'Audit & Log Users' for the selected offline drive first."); return; }
                string samPath = Path.Combine(root, "Windows", "System32", "config", "SAM");
                uint rid = selected.Rid;
                StartOp(delegate(Job j)
                {
                    j.Begin("Making '" + username + "' visible on the offline login screen", 0);
                    HiveHashExtractor.SetEnabled(samPath, rid, true);     // enable in the SAM hive
                    OfflineLogin.SetHidden(j, root, username, false);     // clear any UserList hide in the SOFTWARE hive
                    j.Summary = "'" + username + "' is now enabled and un-hidden on the offline Windows at " + root +
                                ". It will appear on that PC's login screen once booted (its password is still required). " +
                                "Group membership is not changed for an offline target.";
                }, delegate { AuditAndPopulateLocalUsers(false); });
                return;
            }
            StartOp(delegate(Job j)
            {
                j.Begin("Making '" + username + "' visible on the login screen", 0);
                string u = Ps.Q(username);
                string script =
                    "$u = " + u + "\r\n" +
                    // 1. enable the account (no-op if already enabled)
                    "try { Enable-LocalUser -Name $u -ErrorAction Stop } catch {}\r\n" +
                    // 2. ensure membership of the local Users group (SID is locale-independent)
                    "try { Add-LocalGroupMember -SID S-1-5-32-545 -Member $u -ErrorAction Stop }\r\n" +
                    "catch { if ($_.FullyQualifiedErrorId -notmatch 'MemberExists') { throw } }\r\n" +
                    // 3. remove any Winlogon 'hide this account' entry
                    "$k = 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\\SpecialAccounts\\UserList'\r\n" +
                    "if (Test-Path $k) { Remove-ItemProperty -Path $k -Name $u -ErrorAction SilentlyContinue }\r\n";
                Ps.Must(script, null, 30000, "Could not make '" + username + "' visible on the login screen.");
                j.Summary = "'" + username + "' is now enabled, in the local Users group, and un-hidden. It should appear on the " +
                            "login / switch-user screen (its password is still required to sign in). A sign-out or reboot may be needed.";
            }, delegate { AuditAndPopulateLocalUsers(false); });
        }

        // Hide the selected LIVE local account from the login / switch-user screen (Winlogon UserList = 0).
        // The account is NOT disabled or deleted - it still exists and can be used; it just stops being listed.
        private void HideAccountFromLogin()
        {
            UserAccountInfo selected = cbRecLocalUsers.SelectedItem as UserAccountInfo;
            if (selected == null) { Info("Click 'Audit & Log Users' and select a user account first."); return; }
            string username = selected.Username;
            string root = SelectedRecoveryRoot();
            if (!IsRunningOsRoot(root))
            {
                if (!selected.Offline) { Info("Re-run 'Audit & Log Users' for the selected offline drive first."); return; }
                StartOp(delegate(Job j)
                {
                    j.Begin("Hiding '" + username + "' on the offline login screen", 0);
                    OfflineLogin.SetHidden(j, root, username, true);      // set UserList=0 in the SOFTWARE hive
                    j.Summary = "'" + username + "' is now hidden on the offline Windows at " + root +
                                " (the account still exists; reverse it with 'Show on Login Screen').";
                }, delegate { AuditAndPopulateLocalUsers(false); });
                return;
            }
            StartOp(delegate(Job j)
            {
                j.Begin("Hiding '" + username + "' from the login screen", 0);
                string u = Ps.Q(username);
                string script =
                    "$u = " + u + "\r\n" +
                    "$k = 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\\SpecialAccounts\\UserList'\r\n" +
                    "if (-not (Test-Path $k)) { New-Item -Path $k -Force | Out-Null }\r\n" +
                    "New-ItemProperty -Path $k -Name $u -Value 0 -PropertyType DWord -Force | Out-Null\r\n";
                Ps.Must(script, null, 30000, "Could not hide '" + username + "' from the login screen.");
                j.Summary = "'" + username + "' is now hidden from the login / switch-user screen (the account still exists and " +
                            "works - use 'Show on Login Screen' to reverse this). A sign-out or reboot may be needed.";
            }, delegate { AuditAndPopulateLocalUsers(false); });
        }

        // Enable/disable the selected LIVE (current-PC) local account via the LocalAccounts module.
        private void SetLiveAccountState(bool enable)
        {
            UserAccountInfo selected = cbRecLocalUsers.SelectedItem as UserAccountInfo;
            if (selected == null) { Info("Click 'Audit & Log Users' and select a user account first."); return; }
            string username = selected.Username;
            string root = SelectedRecoveryRoot();
            if (!IsRunningOsRoot(root))
            {
                if (!selected.Offline) { Info("Re-run 'Audit & Log Users' for the selected offline drive first."); return; }
                string samPath = Path.Combine(root, "Windows", "System32", "config", "SAM");
                uint rid = selected.Rid;
                StartOp(delegate(Job j)
                {
                    j.Begin((enable ? "Enabling" : "Disabling") + " offline account", 0);
                    HiveHashExtractor.SetEnabled(samPath, rid, enable);
                    j.Summary = "Offline account '" + username + "' (RID " + rid + ") on " + root + " is now " +
                                (enable ? "ENABLED" : "DISABLED") + ".";
                }, delegate { AuditAndPopulateLocalUsers(false); });
                return;
            }
            StartOp(delegate(Job j)
            {
                j.Begin((enable ? "Enabling" : "Disabling") + " local account", 0);
                Ps.Must((enable ? "Enable-LocalUser" : "Disable-LocalUser") + " -Name " + Ps.Q(username), null, 30000,
                        "Could not " + (enable ? "enable" : "disable") + " '" + username + "'.");
                j.Summary = "Local account '" + username + "' is now " + (enable ? "ENABLED" : "DISABLED") + " on this PC.";
            }, delegate { AuditAndPopulateLocalUsers(false); });
        }

        private void StartResetLocalPassword()
        {
            UserAccountInfo selected = cbRecLocalUsers.SelectedItem as UserAccountInfo;
            if (selected == null) { Info("Click 'Audit & Log Users' and select a user account first."); return; }
            string root = SelectedRecoveryRoot();
            bool offline = !IsRunningOsRoot(root);
            if (offline && !selected.Offline) { Info("Re-run 'Audit & Log Users' for the selected offline drive first."); return; }

            string newPw = txtRecNewPass.Text;
            if (string.IsNullOrEmpty(newPw)) { Info("Enter a new password first."); return; }
            string username = selected.Username;

            if (MessageBox.Show(this, "Reset the password for '" + username + "'" + (offline ? " on the offline Windows at " + root : " on this PC") + "?",
                "DriveCloner - Password Reset", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            txtRecNewPass.Text = "";
            if (offline)
            {
                string samPath = Path.Combine(root, "Windows", "System32", "config", "SAM");
                string sysPath = Path.Combine(root, "Windows", "System32", "config", "SYSTEM");
                uint rid = selected.Rid;
                StartOp(delegate(Job j)
                {
                    j.Begin("Setting offline password", 0);
                    HiveHashExtractor.SetPassword(samPath, sysPath, rid, newPw);   // SAM backed up to SAM.<stamp>.bak first
                    j.Summary = "Password set for '" + username + "' (RID " + rid + ") on the offline Windows at " + root +
                                ". The original SAM was backed up (SAM.<time>.bak). Setting (not blanking) needs an existing " +
                                "password slot - if it failed, blank it with \"Reset Offline Password...\" instead.";
                }, delegate { AuditAndPopulateLocalUsers(false); });
                return;
            }
            StartOp(delegate(Job j)
            {
                j.Begin("Resetting local password", 0);
                OfflineSamInspector.ResetLocalUserPassword(j, username, newPw);
                j.Summary = "Password successfully updated for local user '" + username + "'.";
            }, delegate { AuditAndPopulateLocalUsers(false); });
        }

        // Windows local account names cannot contain these, cannot be only dots/spaces, and cannot exceed 20 chars.
        private static string InvalidAccountNameReason(string name)
        {
            if (string.IsNullOrEmpty(name)) return "Enter a username first.";
            if (name.Length > 20) return "A username can be at most 20 characters.";
            if (name.IndexOfAny("\"/\\[]:;|=,+*?<>".ToCharArray()) >= 0)
                return "A username cannot contain any of these characters:  \" / \\ [ ] : ; | = , + * ? < >";
            foreach (char c in name) if (c < 32) return "A username cannot contain control characters.";
            if (name.Trim(' ', '.').Length == 0) return "A username cannot be only dots or spaces.";
            return null;
        }

        private void StartCreateLocalUser()
        {
            string root = SelectedRecoveryRoot();
            bool offline = !IsRunningOsRoot(root);
            if (offline && root == null) { Info("Select a target Windows partition first (attach the VM or disk image above)."); return; }

            string username = txtRecNewUser.Text.Trim();
            string bad = InvalidAccountNameReason(username);
            if (bad != null) { Info(bad); return; }

            string password = txtRecNewPass.Text;
            bool makeAdmin = chkRecNewUserAdmin.Checked;
            string pwDesc = string.IsNullOrEmpty(password) ? "with NO password" : "with the entered password";
            string adminDesc = makeAdmin ? " (Administrator)" : "";

            if (offline)
            {
                if (MessageBox.Show(this,
                    "Create local user '" + username + "'" + adminDesc + " " + pwDesc + " on the OFFLINE Windows at " + root + "?\r\n\r\n" +
                    "When that Windows next boots, a one-time task (which then deletes itself) has Windows create the account. " +
                    "It then appears on the login screen, and you sign in with the name and password you set here. It is not " +
                    "listed in Audit until after that first boot.\r\n\r\n" +
                    "For a VM: finish here, press Detach, then start the VM.",
                    "DriveCloner - Create Offline User", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return;

                string offUser = username, offPass = password; bool offAdmin = makeAdmin;
                txtRecNewUser.Text = "";
                txtRecNewPass.Text = "";
                StartOp(delegate(Job j)
                {
                    j.Begin("Queuing offline account creation", 0);
                    // Clear any prior/incomplete SAM entry of this name so Windows can create it cleanly at boot.
                    try
                    {
                        string offSam = Path.Combine(root, "Windows", "System32", "config", "SAM");
                        if (HiveHashExtractor.FindRidByName(offSam, offUser) != 0 || HiveHashExtractor.NamesHasUser(offSam, offUser))
                        {
                            OfflineLogin.DeleteUserDirect(j, root, offUser);
                            j.Log("Removed a pre-existing '" + offUser + "' SAM entry so the account can be recreated cleanly at boot.");
                        }
                    }
                    catch (Exception ex) { j.Log("Note: could not pre-clear '" + offUser + "' (" + ex.Message.Split('\r', '\n')[0] + ")."); }
                    OfflineLogin.CreateUserAtFirstBoot(j, root, offUser, offPass, offAdmin);
                    j.Summary = "'" + offUser + "'" + adminDesc + " will be created on the Windows at " + root +
                                " the first time it boots, then the task removes itself. For a VM: Detach, then start it. " +
                                "(A log is left at Windows\\Temp\\dc_adduser.log on that install.)";
                }, delegate { AuditAndPopulateLocalUsers(false); });
                return;
            }

            if (MessageBox.Show(this,
                "Create local user '" + username + "'" + adminDesc + " " + pwDesc + " on this PC?",
                "DriveCloner - Create Local User", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            txtRecNewUser.Text = "";
            txtRecNewPass.Text = "";
            StartOp(delegate(Job j)
            {
                j.Begin("Creating local user", 0);
                OfflineSamInspector.CreateLocalUser(j, username, password, makeAdmin);
                j.Summary = "Local user '" + username + "' created successfully" + adminDesc + ".";
            }, delegate { AuditAndPopulateLocalUsers(false); });
        }

        private void StartRenameLocalUser()
        {
            UserAccountInfo selected = cbRecLocalUsers.SelectedItem as UserAccountInfo;
            if (selected == null)
            {
                Info("Click 'Audit & Log Users' and select the existing user account to rename first.");
                return;
            }
            string root = SelectedRecoveryRoot();
            bool offline = !IsRunningOsRoot(root);
            if (offline && !selected.Offline) { Info("Re-run 'Audit & Log Users' for the selected offline drive first."); return; }

            string newUsername = txtRecNewUser.Text.Trim();
            if (string.IsNullOrEmpty(newUsername))
            {
                Info("Enter the new username in the 'Name' box first.");
                return;
            }

            string oldUsername = selected.Username;
            if (string.Equals(oldUsername, newUsername, StringComparison.Ordinal))
            {
                Info("The new username is identical to the current one.");
                return;
            }

            if (MessageBox.Show(this,
                "Rename local user '" + oldUsername + "' to '" + newUsername + "'" + (offline ? " on the offline Windows at " + root : " on this PC") + "?",
                "DriveCloner - Rename Local User", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            txtRecNewUser.Text = "";
            if (offline)
            {
                uint rid = selected.Rid;
                StartOp(delegate(Job j)
                {
                    j.Begin("Renaming offline user", 0);
                    OfflineRename.Rename(j, root, rid, oldUsername, newUsername);
                    j.Summary = "'" + oldUsername + "' was renamed to '" + newUsername + "' (RID " + rid + ") on the offline Windows at " +
                                root + ". The SAM was backed up (SAM.<time>.bak) and the change was verified.";
                }, delegate { AuditAndPopulateLocalUsers(false); });
                return;
            }
            StartOp(delegate(Job j)
            {
                j.Begin("Renaming local user", 0);
                OfflineSamInspector.RenameLocalUser(j, oldUsername, newUsername);
                j.Summary = "Local user '" + oldUsername + "' was renamed to '" + newUsername + "' on this PC.";
            }, delegate { AuditAndPopulateLocalUsers(false); });
        }

        // Permanently delete the selected LIVE local account (Remove-LocalUser). Irreversible.
        private void StartDeleteLocalUser()
        {
            UserAccountInfo selected = cbRecLocalUsers.SelectedItem as UserAccountInfo;
            if (selected == null)
            {
                Info("Click 'Audit & Log Users' and select the local account to delete first.");
                return;
            }
            string root = SelectedRecoveryRoot();
            bool offline = !IsRunningOsRoot(root);
            string username = selected.Username;

            if (offline)
            {
                if (!selected.Offline) { Info("Re-run 'Audit & Log Users' for the selected offline drive first."); return; }
                if (selected.Rid == 500) { Info("The built-in Administrator (RID 500) cannot be deleted."); return; }
                if (MessageBox.Show(this,
                    "Permanently DELETE the local account '" + username + "' from the OFFLINE Windows at " + root + "?\r\n\r\n" +
                    "This removes the account from that Windows's account database (SAM) immediately and cannot be undone. The SAM " +
                    "is backed up first (SAM.<time>.bak next to the hive). Its profile folder under Users is left on disk.\r\n\r\n" +
                    "For a VM: finish here, press Detach, then start the VM.",
                    "DriveCloner - Delete Offline User", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                    return;
                string offUser = username;
                StartOp(delegate(Job j)
                {
                    j.Begin("Deleting offline account from the SAM", 0);
                    OfflineLogin.DeleteUserDirect(j, root, offUser);
                    j.Summary = "Offline account '" + offUser + "' was deleted from the SAM at " + root +
                                ". Its profile folder under Users was left in place. For a VM: Detach, then start it.";
                }, delegate { AuditAndPopulateLocalUsers(false); });
                return;
            }

            if (MessageBox.Show(this,
                "Permanently DELETE the local account '" + username + "' from this PC?\r\n\r\n" +
                "This cannot be undone. The account and its password are removed immediately. Its profile folder " +
                "under C:\\Users is left on disk - delete that separately if you also want the account's files gone.\r\n\r\n" +
                "Do not delete the account you are currently signed in with, or the only remaining administrator.",
                "DriveCloner - Delete Local User", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;

            StartOp(delegate(Job j)
            {
                j.Begin("Deleting local user '" + username + "'", 0);
                Ps.Must("Remove-LocalUser -Name " + Ps.Q(username), null, 30000,
                        "Could not delete '" + username + "'. (Built-in accounts and the account in use may be protected.)");
                j.Summary = "Local account '" + username + "' was deleted from this PC. Its profile folder under C:\\Users (if any) " +
                            "was left in place.";
            }, delegate { AuditAndPopulateLocalUsers(false); });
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

            txtBkFile.SetBounds(74, 179, 452, 23);
            txtBkFile.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            btnBkNet.Text = "Network (SMB)...";
            btnBkNet.SetBounds(534, 177, 100, 27);
            btnBkNet.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnBkNet.Click += delegate { BackupToNetwork(); };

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
                                                   lblBkPart, cbBkPart, chkBkSmall, l2, txtBkFile, btnBkNet, btnBkBrowse, hint, btnBkStart });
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

            txtRsFile.SetBounds(12, 26, 514, 23);
            txtRsFile.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            txtRsFile.Leave += delegate { UpdateRestoreMode(false); };

            btnRsNet.Text = "Network (SMB)...";
            btnRsNet.SetBounds(534, 24, 100, 27);
            btnRsNet.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRsNet.Click += delegate { RestoreFromNetwork(); };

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

            page.Controls.AddRange(new Control[] { l1, txtRsFile, btnRsNet, btnRsBrowse, lblRsKind, lblRsEdition, cbRsEdition, l2, cbRsDrive,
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

            btnVtBuildPe.Text = "Build rescue ISO...";
            btnVtBuildPe.SetBounds(12, 244, 180, 28);
            btnVtBuildPe.Click += delegate { StartBuildPe(); };

            btnVtLoadDrivers.Text = "Load this PC's drivers now";
            btnVtLoadDrivers.SetBounds(200, 244, 206, 28);
            btnVtLoadDrivers.Click += delegate { LoadDriversIntoPe(); };

            btnVtDrivers.Text = "Export this PC's drivers...";
            btnVtDrivers.SetBounds(414, 244, 200, 28);
            btnVtDrivers.Click += delegate { ExportDrivers(); };

            Button btnWifi = new Button();
            btnWifi.Text = "Connect to WiFi...";
            btnWifi.SetBounds(620, 244, 118, 28);
            btnWifi.Click += delegate { using (WifiForm f = new WifiForm()) f.ShowDialog(this); };

            // No-USB rescue: start the rescue environment from THIS PC's own boot menu.
            Button btnBootMenuAdd = new Button();
            btnBootMenuAdd.Text = "Add DriveCloner to this PC's boot menu";
            btnBootMenuAdd.SetBounds(12, 187, 290, 24);
            btnBootMenuAdd.Click += delegate { AddToBootMenu(); };

            Button btnBootMenuRemove = new Button();
            btnBootMenuRemove.Text = "Remove DriveCloner from boot menu";
            btnBootMenuRemove.SetBounds(310, 187, 262, 24);
            btnBootMenuRemove.Click += delegate { RemoveFromBootMenu(); };

            page.Controls.AddRange(new Control[] { intro, l1, cbVt, chkSecureBoot, chkGpt, chkImagesPart, nudIsoGb,
                                                   btnVtInstall, btnVtAdd, btnVtRescue, btnBootMenuAdd, btnBootMenuRemove, lnkZip, btnVtRefresh,
                                                   btnVtBuildPe, btnVtLoadDrivers, btnVtDrivers, btnWifi });
            return page;
        }

        // Export this PC's third-party drivers so they can be injected into WinPE (see build-winpe.cmd).
        private void ExportDrivers()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string dest;
            using (FolderBrowserDialog fb = new FolderBrowserDialog())
            {
                fb.Description = "Choose a folder to export this PC's drivers into. Tip: name it 'drivers' and put it next to " +
                                 "build-winpe.cmd, then rebuild the ISO - they get injected into WinPE automatically.";
                fb.ShowNewFolderButton = true;
                if (fb.ShowDialog(this) != DialogResult.OK) return;
                dest = fb.SelectedPath;
            }
            StartOp(delegate(Job j)
            {
                j.Begin("Exporting drivers", 0);
                Directory.CreateDirectory(dest);
                StringBuilder o = new StringBuilder();
                int rc = Proc.Run(Path.Combine(Environment.SystemDirectory, "dism.exe"),
                                  "/online /export-driver /destination:\"" + dest + "\"", j, null, o);
                if (rc != 0) throw new IOException("dism /export-driver failed (exit " + rc + "): " + Proc.Tail(o, 6));
                j.Summary = "This PC's third-party drivers were exported to " + dest + ". Put that folder (named \"drivers\") " +
                            "next to build-winpe.cmd and build the ISO - the network/storage drivers get injected into WinPE.";
            });
        }

        // Driver stores of any installed Windows found on the attached disks (not WinPE's own X:).
        // Covers both a live Windows and a Windows.old left by an upgrade, on every ready volume - so a bare-metal
        // restore (where the only Windows may be an upgrade leftover) still has somewhere to borrow a NIC driver from.
        private List<string> WindowsDriverStores()
        {
            List<string> list = new List<string>();
            string self = Path.GetPathRoot(Environment.SystemDirectory);   // WinPE's own drive (usually X:\)
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady) continue;
                    if (string.Equals(di.Name, self, StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (string winDir in new string[] { "Windows", "Windows.old" })
                    {
                        string repo = Path.Combine(di.Name, winDir + @"\System32\DriverStore\FileRepository");
                        if (Directory.Exists(repo) && !list.Contains(repo)) list.Add(repo);
                    }
                }
                catch (Exception) { }
            }
            return list;
        }

        // A folder of NIC drivers bundled with the app / baked into the rescue ISO, used as a fallback when no
        // installed Windows is attached to borrow from (e.g. a fresh restore onto an erased disk). IT staff can drop
        // their Ethernet driver's .inf tree here so the wired line always comes up. Returns null when absent/empty.
        private static string BundledNetDriverDir()
        {
            try
            {
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                foreach (string name in new string[] { "net-drivers", "netdrivers" })
                {
                    string d = Path.Combine(exeDir ?? ".", name);
                    if (Directory.Exists(d) && Directory.GetFiles(d, "*.inf", SearchOption.AllDirectories).Length > 0)
                        return d;
                }
            }
            catch (Exception) { }
            return null;
        }

        // True when at least one non-virtual network adapter is up and holds a routable IPv4 address (a real DHCP/static
        // lease, not a 169.254.x APIPA self-assignment). `detail` is filled with a short human-readable status either way.
        private static bool NetworkIsUp(out string detail)
        {
            StringBuilder sb = new StringBuilder();
            bool any = false;
            try
            {
                foreach (System.Net.NetworkInformation.NetworkInterface n in
                         System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    System.Net.NetworkInformation.NetworkInterfaceType t = n.NetworkInterfaceType;
                    if (t == System.Net.NetworkInformation.NetworkInterfaceType.Loopback ||
                        t == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                    if (n.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    foreach (System.Net.NetworkInformation.UnicastIPAddressInformation ua in n.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                        byte[] b = ua.Address.GetAddressBytes();
                        if (b[0] == 127) continue;                      // loopback
                        if (b[0] == 169 && b[1] == 254) continue;        // APIPA - adapter is up but got no lease
                        string kind = t == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211 ? "WiFi" : "wired";
                        sb.Append(sb.Length > 0 ? ", " : "").Append(kind).Append(" ").Append(ua.Address);
                        any = true;
                    }
                }
            }
            catch (Exception ex) { detail = "could not read network state (" + ex.Message.Split('\r')[0] + ")"; return false; }
            detail = any ? "network is up: " + sb : "no adapter has an IP address yet";
            return any;
        }

        // Asks WinPE (or Windows) to bring the wired line up now, rather than waiting for the next DHCP cycle - run after
        // a NIC driver is loaded so the adapter picks up a lease immediately. Best effort; failures are swallowed.
        private static void InitializeNetworkNow(Job j)
        {
            if (!WinPeBuilder.IsWinPe()) return;   // a normal Windows already has its lease; don't disturb it
            try
            {
                Proc.Run(Path.Combine(Environment.SystemDirectory, "wpeutil.exe"), "InitializeNetwork", j, null, new StringBuilder());
                Proc.Run(Path.Combine(Environment.SystemDirectory, "ipconfig.exe"), "/renew", j, null, new StringBuilder());
            }
            catch (Exception) { }
        }

        // Loads one driver INF into the RUNNING system right now. In WinPE "dism /online /Add-Driver" does not work
        // (WinPE cannot be serviced online) - the WinPE tool is drvload, which loads the driver immediately. On a normal
        // Windows, pnputil /add-driver /install does the same. Returns true when the tool reported success.
        private static bool LoadDriverLive(Job j, string inf)
        {
            StringBuilder o = new StringBuilder();
            int rc;
            if (WinPeBuilder.IsWinPe())
                rc = Proc.Run(Path.Combine(Environment.SystemDirectory, "drvload.exe"), "\"" + inf + "\"", j, null, o);
            else
                rc = Proc.Run(Path.Combine(Environment.SystemDirectory, "pnputil.exe"), "/add-driver \"" + inf + "\" /install", j, null, o);
            return rc == 0;
        }

        private void StartLoadDrivers(List<string> stores)
        {
            StartOp(delegate(Job j)
            {
                j.Begin("Loading this PC's drivers", 0);
                int total = 0;
                foreach (string s in stores)
                {
                    j.Log("Loading drivers from " + s + " ...");
                    string[] infs = new string[0];
                    try { infs = Directory.GetFiles(s, "*.inf", SearchOption.AllDirectories); } catch (Exception) { }
                    foreach (string inf in infs) if (LoadDriverLive(j, inf)) total++;
                    j.Log("  done with " + s);
                }
                j.Log("=== Finished loading all drivers from " + stores.Count + " driver store(s): " + total + " loaded. ===");
                j.Summary = "Loaded the installed Windows's drivers into this environment. Network and storage devices " +
                            "should come up within a few seconds - then Back up a drive / Network (SMB) will work on this machine.";
            });
        }

        // The network device-setup class GUID; an INF in this class is a WiFi or Ethernet adapter driver.
        private const string NetClassGuid = "{4d36e972-e325-11ce-bfc1-08002be10318}";

        // Network-class (WiFi + Ethernet) INFs inside an offline Windows driver store. Reads each INF's [Version]
        // and keeps the ones whose Class/ClassGuid is Net. This is what WinPE lacks (above all WiFi); storage is built in.
        private static List<string> NetworkInfsIn(string repo)
        {
            List<string> infs = new List<string>();
            string[] files;
            try { files = Directory.GetFiles(repo, "*.inf", SearchOption.AllDirectories); }
            catch (Exception) { return infs; }
            foreach (string inf in files)
            {
                try
                {
                    string text = File.ReadAllText(inf);
                    if (text.IndexOf(NetClassGuid, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        System.Text.RegularExpressions.Regex.IsMatch(text, @"(?im)^\s*Class\s*=\s*Net\s*(;.*)?$"))
                        infs.Add(inf);
                }
                catch (Exception) { }
            }
            return infs;
        }

        // Fast path: inject ONLY the booted PC's network drivers into the live WinPE, so WiFi/Ethernet come up quickly.
        private void StartLoadNetworkDrivers(List<string> stores)
        {
            StartOp(delegate(Job j)
            {
                j.Begin("Loading this PC's network drivers", 0);
                int total = LoadNetInfs(j, stores);

                // Bring the line up now and check it really got an address. A loaded driver is not the same as a working
                // connection - the old message only said Ethernet "should" come up, which hid the case where it never did.
                InitializeNetworkNow(j);
                string status;
                bool up = WaitForNetwork(j, 20000, out status);

                // Fallback: nothing borrowed from an installed Windows gave a lease (or there was none - a bare-metal
                // restore onto an erased disk). Try the NIC drivers bundled with the app / baked into the ISO.
                string bundled = BundledNetDriverDir();
                if (!up && bundled != null)
                {
                    j.Log("No working connection yet - trying the bundled network drivers in " + bundled + " ...");
                    total += LoadNetInfs(j, new List<string> { bundled });
                    InitializeNetworkNow(j);
                    up = WaitForNetwork(j, 20000, out status);
                }

                j.Log("=== Finished loading network drivers: " + total + " driver(s) installed. " + status + ". ===");
                if (up)
                    j.Summary = "Network ready (" + status.Replace("network is up: ", "") + "). Back up / restore over Network (SMB) " +
                                "and downloads will work here.";
                else
                    j.Summary = total + " network driver(s) loaded, but " + status + ".\r\n\r\n" +
                                "- Check the Ethernet cable is plugged in and the port's link light is on.\r\n" +
                                "- If this PC's network card still has no driver, put its .inf driver in a \"net-drivers\" folder next to " +
                                "DriveCloner.exe and rebuild the rescue ISO (or attach a disk with an installed Windows from this PC).\r\n" +
                                "- A USB-Ethernet adapter or phone USB tethering also works.";
            });
        }

        // Loads every network-class INF found under each folder into the running system. Returns how many loaded.
        private static int LoadNetInfs(Job j, List<string> stores)
        {
            int total = 0;
            foreach (string s in stores)
            {
                List<string> infs = NetworkInfsIn(s);
                j.Log("Found " + infs.Count + " network driver(s) in " + s);
                foreach (string inf in infs)
                    if (LoadDriverLive(j, inf)) { total++; j.Log("  loaded " + Path.GetFileName(inf)); }
            }
            return total;
        }

        // Polls until an adapter holds a real IPv4 lease or the timeout passes (DHCP can take several seconds after a
        // driver loads). Logs the final state. Returns true when the network is up.
        private static bool WaitForNetwork(Job j, int timeoutMs, out string status)
        {
            DateTime until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            bool up;
            while (true)
            {
                up = NetworkIsUp(out status);
                if (up || DateTime.UtcNow >= until) break;
                System.Threading.Thread.Sleep(2000);
            }
            j.Log((up ? "OK: " : "Not connected: ") + status);
            return up;
        }

        private bool driversAutoTried;
        // On launch inside WinPE, automatically borrow the booted machine's own NETWORK drivers so its NIC/WiFi works.
        // Network-only keeps this fast (storage controllers are already covered by WinPE's built-in drivers).
        private void AutoLoadDriversIfWinPe()
        {
            if (driversAutoTried) return;
            driversAutoTried = true;
            if (!WinPeBuilder.IsWinPe()) return;
            List<string> stores = WindowsDriverStores();
            if (stores.Count == 0 && BundledNetDriverDir() == null)
            {
                string st;
                if (NetworkIsUp(out st)) { AppendLog("Rescue mode: " + st + "."); return; }
                AppendLog("Rescue mode: no installed Windows was found on the disks to borrow drivers from, and no bundled " +
                          "\"net-drivers\" folder is in the ISO. If the network card is missing, use \"Load this PC's drivers now\" " +
                          "after attaching a disk, or put its driver in net-drivers next to DriveCloner.exe and rebuild the ISO.");
                return;
            }
            AppendLog(stores.Count > 0
                ? "Rescue mode: auto-loading this machine's NETWORK drivers from its installed Windows (fast)..."
                : "Rescue mode: no installed Windows attached - loading the bundled network drivers...");
            StartLoadNetworkDrivers(stores);
        }

        private void LoadDriversIntoPe()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            if (!WinPeBuilder.IsWinPe())
            {
                if (MessageBox.Show(this,
                    "This is meant for the rescue (WinPE) USB - it loads an installed Windows's drivers into the CURRENT environment.\r\n\r\n" +
                    "You appear to be on a normal Windows, where that would add another disk's drivers to this running system. Continue anyway?",
                    "DriveCloner - Load drivers", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }
            List<string> stores = WindowsDriverStores();
            if (stores.Count == 0)
            {
                if (BundledNetDriverDir() != null) { StartLoadNetworkDrivers(stores); return; }   // bundled net-drivers only
                Info("No installed Windows was found on the attached disks to take drivers from, and there is no " +
                     "\"net-drivers\" folder next to DriveCloner.exe.");
                return;
            }
            DialogResult r = MessageBox.Show(this,
                "Load only the NETWORK drivers (WiFi + Ethernet) from this PC's installed Windows?\r\n\r\n" +
                "Yes  =  network drivers only - fast, and usually all WinPE needs (storage drivers are built in).\r\n" +
                "No   =  ALL of this PC's drivers - slower, use only if a disk/controller isn't showing up.",
                "DriveCloner - Load drivers", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (r == DialogResult.Cancel) return;
            if (r == DialogResult.Yes) StartLoadNetworkDrivers(stores);
            else StartLoadDrivers(stores);
        }

        // Pick a fixed/removable drive with enough free space to build WinPE (PE copy + ISO).
        private string PickWorkRoot()
        {
            // Building WinPE (copype + mounting boot.wim) needs a local NTFS volume. exFAT/FAT sticks - above all the
            // Ventoy data partition, which often has the most free space - FAIL at the mount/stage step, so they are
            // never chosen. A fixed NTFS drive is strongly preferred over a removable NTFS one; among equals, most free.
            string best = null; long bestScore = -1;
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady) continue;
                    if (di.DriveType != DriveType.Fixed && di.DriveType != DriveType.Removable) continue;
                    if (!string.Equals(di.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)) continue;
                    long free = di.AvailableFreeSpace;
                    if (free < 3L * 1024 * 1024 * 1024) continue;
                    long score = free + (di.DriveType == DriveType.Fixed ? (1L << 52) : 0L);   // any fixed drive outranks any removable
                    if (score > bestScore) { bestScore = score; best = di.Name; }
                }
                catch (Exception) { }
            }
            return best;
        }

        private void StartBuildPe()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string exe = Application.ExecutablePath;
            if (!WinPeBuilder.AdkReady)
            {
                if (MessageBox.Show(this,
                    "Building the rescue ISO needs the Windows ADK + WinPE add-on (a one-time download of a couple of GB, installed silently). " +
                    "Download and install it now, then build the ISO?",
                    "DriveCloner - Build rescue ISO", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            }
            string outIso;
            using (SaveFileDialog dlg = Dlg.Save())
            {
                dlg.Title = "Save the DriveCloner rescue ISO as";
                dlg.Filter = "Bootable ISO (*.iso)|*.iso";
                dlg.FileName = "DriveClonerPE.iso";
                try { dlg.InitialDirectory = Path.GetDirectoryName(exe); } catch (Exception) { }
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                outIso = dlg.FileName;
            }
            bool incl = MessageBox.Show(this,
                "Also capture THIS PC's network drivers (WiFi + Ethernet) and bake them into the ISO?\r\n\r\n" +
                "This is small (tens of MB) and lets the rescue USB use this PC's network card - especially WiFi, which WinPE has no driver for. " +
                "Storage/disk drivers are already built into WinPE, so they are NOT captured; that keeps the ISO small and fast to boot.",
                "DriveCloner - Build rescue ISO", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
            bool wifi = MessageBox.Show(this,
                "Add EXPERIMENTAL WiFi support to the rescue environment?\r\n\r\n" +
                "WinPE has no WiFi by default. This copies this PC's WLAN files + WiFi driver so the app's \"Connect to WiFi\" button " +
                "can try to join a network (you pick the network and type the password when booted).\r\n\r\n" +
                "It is hardware-dependent and may not work on every machine - wired Ethernet or USB tethering is always reliable. Add it anyway?",
                "DriveCloner - Build rescue ISO (experimental WiFi)", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
            if (wifi) incl = true;   // WiFi needs this PC's NIC driver captured too
            string workRoot = PickWorkRoot();
            if (workRoot == null) { Info("Building WinPE needs a drive with at least ~3 GB free (plus room for the ADK on C:)."); return; }

            // WiFi works on every PC only if the WiFi stack matches the RESCUE's own build (the ADK's WinPE, 24H2 /
            // build 26100) - not the build of whichever PC builds the ISO. The source is the WinRE inside a Windows 11
            // 24H2 installation ISO; it is extracted once and kept next to DriveCloner.exe for all later builds.
            string wifiIso = null;
            if (wifi && !File.Exists(WinPeBuilder.AppWinRePath))
            {
                if (MessageBox.Show(this,
                    "For WiFi to work on EVERY PC, the rescue needs WiFi files of its own Windows build (Windows 11 24H2).\r\n\r\n" +
                    "Pick a Windows 11 24H2 installation ISO (from microsoft.com/software-download/windows11, or the Media Creation Tool). " +
                    "DriveCloner takes the WiFi-capable recovery image (WinRE) out of it once and keeps it in a \"WinRE\" folder next to the app.\r\n\r\n" +
                    "Pick the ISO now?  (No = build anyway with this PC's WiFi files, which usually do NOT load)",
                    "DriveCloner - WiFi source", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    using (OpenFileDialog d = Dlg.Open())
                    {
                        d.Title = "Choose a Windows 11 24H2 installation ISO";
                        d.Filter = "Windows ISO (*.iso)|*.iso";
                        if (d.ShowDialog(this) == DialogResult.OK) wifiIso = d.FileName;
                    }
                }
            }

            StartOp(delegate(Job j)
            {
                j.Begin("Building rescue ISO", 0);
                if (wifiIso != null)
                {
                    try { WinPeBuilder.ExtractWinReFromIso(j, wifiIso, WinPeBuilder.AppWinRePath, Path.Combine(workRoot, "DriveClonerPE")); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { j.Log("Could not take WinRE from the ISO (" + ex.Message.Split('\r')[0] + ") - continuing with the other WiFi sources."); }
                }
                string driversDir = null;
                string manual = Path.Combine(Path.GetDirectoryName(exe) ?? ".", "drivers");
                if (Directory.Exists(manual)) driversDir = manual;
                if (incl)
                {
                    string cap = Path.Combine(workRoot, "DriveClonerPE", "captured-drivers");
                    try { if (Directory.Exists(cap)) Directory.Delete(cap, true); } catch (Exception) { }
                    Directory.CreateDirectory(cap);
                    j.Log("Capturing this PC's NETWORK drivers only (WiFi + Ethernet) - storage drivers are already built into WinPE...");
                    StringBuilder o = new StringBuilder();
                    // Only the network-class (Net) driver packages are captured. That is what WinPE actually lacks (above all WiFi),
                    // and it keeps the image tiny and fast to boot. dism /online /export-driver has NO class filter and would dump
                    // every third-party driver (GPU, chipset, audio - gigabytes), so instead enumerate the driver store and copy just
                    // the Net-class packages: Get-WindowsDriver gives each package's folder in the DriverStore via OriginalFileName.
                    string capq = cap.Replace("'", "''");
                    int rc = Ps.Run(
                        "$dest = '" + capq + "'\r\n" +
                        "$n = 0\r\n" +
                        "Get-WindowsDriver -Online | Where-Object { $_.ClassName -eq 'Net' } | ForEach-Object {\r\n" +
                        "  $src = Split-Path $_.OriginalFileName -Parent\r\n" +
                        "  if (Test-Path -LiteralPath $src) {\r\n" +
                        "    $to = Join-Path $dest (Split-Path $src -Leaf)\r\n" +
                        "    Copy-Item -LiteralPath $src -Destination $to -Recurse -Force -ErrorAction SilentlyContinue\r\n" +
                        "    $n++\r\n" +
                        "    Write-Output ('  captured ' + $_.Driver + '  [' + $_.ProviderName + ']')\r\n" +
                        "  }\r\n" +
                        "}\r\n" +
                        "Write-Output ('NETDRV_COUNT=' + $n)\r\n",
                        null, 300000, o);
                    foreach (string line in o.ToString().Replace("\r", "").Split('\n'))
                        if (line.Trim().Length > 0) j.Log(line.TrimEnd());
                    int count = 0;
                    System.Text.RegularExpressions.Match mm =
                        System.Text.RegularExpressions.Regex.Match(o.ToString(), @"NETDRV_COUNT=(\d+)");
                    if (mm.Success) int.TryParse(mm.Groups[1].Value, out count);
                    if (count > 0) { j.Log("Captured " + count + " network driver package(s)."); driversDir = cap; }
                    else j.Log("No capturable network drivers were found (exit " + rc + ") - WinPE's built-in drivers will be used.");
                }
                WinPeBuilder.Build(j, exe, driversDir, outIso, workRoot, wifi);
                j.Summary = "Rescue ISO built:\r\n" + outIso + "\r\n\r\nAdd it to your Ventoy USB (step 2) and boot it - DriveCloner " +
                            "starts automatically and, on another machine, auto-loads that machine's drivers." +
                            (wifi ? "\r\n\r\nExperimental WiFi was added: in the rescue app use \"Connect to WiFi\". If it can't start, use a cable or USB tether." : "");
            });
        }

        // Exports THIS PC's third-party drivers into DriverPacks\<Manufacturer>\<Model>, where a later Restore finds them.
        private void SaveDriverPack()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            if (WinPeBuilder.IsWinPe()) { Info("Save a driver pack from the PC's normal Windows (the rescue environment only has generic drivers)."); return; }
            string make, model;
            DriverPacks.ThisModel(out make, out model);
            if (model.Length == 0) { Info("This PC does not report a model name, so a driver pack cannot be filed for it."); return; }
            string root;
            using (FolderBrowserDialog fb = new FolderBrowserDialog())
            {
                fb.Description = "Choose the DriverPacks folder (put it next to DriveCloner.exe, next to your images, or in the root of the IMAGES drive). " +
                                 "A subfolder \"" + DriverPacks.Safe(make) + "\\" + DriverPacks.Safe(model) + "\" is created in it.";
                fb.ShowNewFolderButton = true;
                try { Directory.CreateDirectory(DriverPacks.LocalRoot); fb.SelectedPath = DriverPacks.LocalRoot; } catch (Exception) { }
                if (fb.ShowDialog(this) != DialogResult.OK) return;
                root = fb.SelectedPath;
            }
            string dest = Path.Combine(root, DriverPacks.Safe(make), DriverPacks.Safe(model));
            StartOp(delegate(Job j)
            {
                j.ShowBytes = false;
                j.Begin("Saving the driver pack for " + model, 0);
                j.Note("Target", dest);
                Directory.CreateDirectory(dest);
                StringBuilder o = new StringBuilder();
                int rc = Proc.Run(Path.Combine(Environment.SystemDirectory, "dism.exe"), "/online /export-driver /destination:\"" + dest + "\"", j, null, o);
                if (rc != 0) throw new IOException("dism /export-driver failed (exit " + rc + "): " + Proc.Tail(o, 6));
                j.Summary = "The driver pack for \"" + make + " " + model + "\" was saved to\r\n" + dest + "\r\n\r\n" +
                            "With \"Deployment settings\" switched on, a Restore that runs ON a PC of this model injects it automatically. " +
                            "Keep the DriverPacks folder next to DriveCloner.exe, next to the images, or in the root of any drive.";
            });
        }

        private void ExportInventory()
        {
            string csv;
            using (SaveFileDialog dlg = Dlg.Save())
            {
                dlg.Title = "Inventory file - this PC is ADDED as a new row if the file exists";
                dlg.Filter = "CSV (*.csv)|*.csv";
                dlg.FileName = "DriveCloner-inventory.csv";
                dlg.OverwritePrompt = false;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                csv = dlg.FileName;
            }
            Cursor = Cursors.WaitCursor;
            try
            {
                string[] row = HardwareInventory.Collect();
                HardwareInventory.AppendTo(csv, row);
                StringBuilder sb = new StringBuilder("This PC was added to " + csv + ":\r\n");
                for (int i = 0; i < row.Length && i < HardwareInventory.Columns.Length; i++)
                    sb.Append("\r\n").Append(HardwareInventory.Columns[i]).Append(": ").Append(row[i]);
                AppendLog("Inventory row added to " + csv);
                Cursor = Cursors.Default;
                Info(sb.ToString());
            }
            catch (Exception ex) { Cursor = Cursors.Default; Info("The inventory could not be written:\r\n\r\n" + ex.Message); }
        }

        private void OpenImageLibrary()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string start = "";
            try { string cur = txtRsFile.Text.Trim().Trim('"'); if (cur.Length > 0) start = Path.GetDirectoryName(cur) ?? ""; } catch (Exception) { }
            using (ImageLibraryForm f = new ImageLibraryForm(start))
            {
                if (f.ShowDialog(this) != DialogResult.OK || f.SelectedPath == null) return;
                txtRsFile.Text = f.SelectedPath;
                UpdateRestoreMode(false);
                foreach (TabPage p in tabs.TabPages) if (p.Text == "Restore a backup") { tabs.SelectedTab = p; break; }
            }
        }

        private void UnlockBitLocker()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            if (!BitLocker.Available)
            {
                Info("BitLocker tools (manage-bde) are not available here.\r\n\r\nIn the rescue environment they are only present when the rescue ISO " +
                     "was built with this version of DriveCloner - rebuild it with \"Build rescue ISO\".");
                return;
            }
            char letter; string key;
            using (BitLockerForm f = new BitLockerForm())
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                letter = f.Letter; key = f.Key;
            }
            StartOp(delegate(Job j)
            {
                j.ShowBytes = false;
                j.Begin("Unlocking drive " + letter + ":", 0);
                BitLocker.Unlock(j, letter, key);
                j.Summary = "Drive " + letter + ": is unlocked until this PC restarts. Its files can now be backed up, and offline tools " +
                            "(password reset, driver injection) can work on it.";
            });
        }

        // Puts a "DriveCloner Rescue" entry into this PC's own Windows boot menu (see BootMenu). One-time setup, removable.
        private void AddToBootMenu()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            if (WinPeBuilder.IsWinPe())
            {
                Info("You are already inside the DriveCloner rescue environment. Add the boot-menu entry from the PC's normal Windows.");
                return;
            }

            // 1. Which rescue image? Prefer the one left by the last "Build rescue ISO"; otherwise an ISO / boot.wim the user picks.
            string source = BootMenu.FindBuiltBootWim();
            if (source != null)
            {
                DialogResult r = MessageBox.Show(this,
                    "Use the rescue image from the last \"Build rescue ISO\"?\r\n\r\n" + source + "\r\n(built " +
                    File.GetLastWriteTime(source).ToString("g") + ")\r\n\r\n" +
                    "Yes - use it.\r\nNo - let me pick a DriveClonerPE.iso (or a boot.wim) myself.",
                    "DriveCloner - Add to boot menu", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (r == DialogResult.Cancel) return;
                if (r == DialogResult.No) source = null;
            }
            if (source == null)
            {
                using (OpenFileDialog dlg = Dlg.Open())
                {
                    dlg.Title = "Pick the DriveCloner rescue ISO (DriveClonerPE.iso) or its boot.wim";
                    dlg.Filter = "Rescue ISO or boot.wim (*.iso;*.wim)|*.iso;*.wim|All files (*.*)|*.*";
                    try { dlg.InitialDirectory = Path.GetDirectoryName(Application.ExecutablePath); } catch (Exception) { }
                    if (dlg.ShowDialog(this) != DialogResult.OK)
                    {
                        Info("No rescue image was chosen.\r\n\r\nIf you have not built one yet, press \"Build rescue ISO...\" first - " +
                             "then come back and press this button again.");
                        return;
                    }
                    source = dlg.FileName;
                }
            }
            if (!File.Exists(source)) { Info("That file was not found:\r\n" + source); return; }
            bool fromIso = string.Equals(Path.GetExtension(source), ".iso", StringComparison.OrdinalIgnoreCase);

            // 2. Where can it live? Never on a BitLocker-encrypted drive - the boot manager cannot read the image from there.
            long need;
            try { need = new FileInfo(source).Length * 2 + 600L * 1024 * 1024; }   // the image + room while the app is put into it
            catch (Exception ex) { Info("Could not read " + source + ":\r\n\r\n" + ex.Message); return; }
            HashSet<char> encrypted = BootMenu.EncryptedDrives();
            string why;
            string root = BootMenu.PickTargetDrive(need, encrypted, out why);
            if (root == null) { Info("DriveCloner cannot be added to this PC's boot menu:\r\n\r\n" + why); return; }
            string folder = Path.Combine(root, BootMenu.FolderName);
            char sysLetter = char.ToUpperInvariant(Environment.SystemDirectory[0]);

            string msg =
                "Add \"" + BootMenu.Description + "\" to this PC's startup menu?\r\n\r\n" +
                "  - The rescue image is copied to " + folder + " (about " + Util.Size(need / 2) + ") and the current DriveCloner is put into it.\r\n" +
                "  - A new entry is added to the Windows Boot Manager menu. Windows stays the default; the menu waits a few seconds at startup.\r\n" +
                "  - Picking the entry loads the rescue environment into memory from this disk - no USB needed.\r\n" +
                "  - \"Remove DriveCloner from boot menu\" undoes all of it.\r\n\r\n" +
                (encrypted.Count > 0
                    ? "BITLOCKER: this PC has an encrypted drive" + (encrypted.Contains(sysLetter) ? " (the Windows drive " + sysLetter + ":)" : "") +
                      ". Changing the boot menu can make Windows ask for the BitLocker RECOVERY KEY at the next start - make sure you have it " +
                      "(account.microsoft.com/devices/recoverykey) before you continue. Inside the rescue environment an encrypted drive stays " +
                      "locked: it can be imaged or cloned sector-by-sector, but its files cannot be read.\r\n\r\n"
                    : "") +
                "Continue?";
            if (MessageBox.Show(this, msg, "DriveCloner - Add to boot menu", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;

            string exe = Application.ExecutablePath;
            StartOp(delegate(Job j)
            {
                j.ShowBytes = false;
                j.Cancelable = false;   // half a boot entry is worse than waiting a minute
                BootMenu.State prev = BootMenu.Find();
                if (prev != null && !string.Equals(prev.Folder.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    BootMenu.Remove(j);   // an earlier setup on another drive
                Directory.CreateDirectory(folder);
                bool ok = false;
                try
                {
                    string wim = Path.Combine(folder, "boot.wim"), sdi = Path.Combine(folder, "boot.sdi");
                    j.Begin("Copying the rescue image to " + folder, 0);
                    if (fromIso)
                    {
                        if (File.Exists(sdi)) { File.SetAttributes(sdi, FileAttributes.Normal); File.Delete(sdi); }
                        BootMenu.ExtractFromIso(j, source, wim, sdi);
                    }
                    else
                    {
                        File.Copy(source, wim, true);
                        File.SetAttributes(wim, FileAttributes.Normal);
                    }
                    if (!fromIso || !File.Exists(sdi))
                    {
                        string s = BootMenu.ResolveSdi(source, BootMenu.IsUefi());
                        if (s == null)
                            throw new IOException("The RAM-disk helper file boot.sdi was not found (looked next to the image and in " +
                                                  Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\Boot\\DVD). Build the rescue ISO first.");
                        File.Copy(s, sdi, true);
                        File.SetAttributes(sdi, FileAttributes.Normal);
                    }
                    // A BitLocker-protected Windows drive: suspend protection for the next restart only, so the changed boot
                    // menu does not make Windows ask for the recovery key.
                    if (encrypted.Contains(sysLetter)) BitLocker.SuspendForOneBoot(j, sysLetter);
                    BootMenu.Add(j, folder, exe);
                    ok = true;
                    j.Summary =
                        "\"" + BootMenu.Description + "\" is now in this PC's boot menu.\r\n\r\n" +
                        "TO USE IT: choose Restart (not Shut down). When the \"Choose an operating system\" menu appears, pick \"" +
                        BootMenu.Description + "\". The rescue environment loads into memory (a minute or so) and DriveCloner starts by itself.\r\n" +
                        "If the menu does not appear: hold Shift while clicking Restart -> \"Use another operating system\".\r\n\r\n" +
                        "To get back to Windows: close DriveCloner and type  wpeutil reboot  (or just power off and on).\r\n\r\n" +
                        "After you update DriveCloner, press \"Add DriveCloner to this PC's boot menu\" again - it refreshes the copy inside the rescue image.\r\n" +
                        "To undo everything: \"Remove DriveCloner from boot menu\".\r\n\r\nFiles: " + folder;
                }
                finally
                {
                    if (!ok && !BootMenu.Installed())
                    {
                        // nothing in the boot menu points here - do not leave a half-set-up folder behind
                        try { WinPeBuilder.DiscardStaleMount(Path.Combine(folder, "mount")); Directory.Delete(folder, true); } catch (Exception) { }
                    }
                }
            });
        }

        // At startup (normal Windows only): look at this PC's "DriveCloner Rescue" boot-menu entry in the background and
        // offer to refresh it when it holds an older DriveCloner, or to repair / remove it when its files are gone.
        private void CheckBootMenuUpkeep()
        {
            if (WinPeBuilder.IsWinPe()) return;
            string exe = Application.ExecutablePath;
            Thread t = new Thread(delegate()
            {
                try
                {
                    bool broken;
                    string issue = BootMenu.Upkeep(exe, out broken);
                    if (issue == null) return;
                    BeginInvoke((MethodInvoker)delegate
                    {
                        try
                        {
                            AppendLog(issue + " (Boot USB tab: \"Add DriveCloner to this PC's boot menu\" refreshes it, \"Remove...\" removes it.)");
                            if (job != null) return;   // something is already running (never interrupt it with a question)
                            if (broken)
                            {
                                DialogResult r = MessageBox.Show(this, issue + "\r\n\r\nYes - set it up again now.\r\nNo - remove the entry from the boot menu.\r\nCancel - leave it.",
                                    "DriveCloner - boot menu entry", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
                                if (r == DialogResult.Yes) AddToBootMenu();
                                else if (r == DialogResult.No) RemoveFromBootMenu();
                            }
                            else if (MessageBox.Show(this, issue + "\r\n\r\nRefresh it now, so the rescue environment has this version's features and fixes?",
                                         "DriveCloner - boot menu entry", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                                AddToBootMenu();
                        }
                        catch (Exception) { }
                    });
                }
                catch (Exception) { }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void RemoveFromBootMenu()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            if (WinPeBuilder.IsWinPe()) { Info("Remove the boot-menu entry from the PC's normal Windows, not from the rescue environment."); return; }
            if (!BootMenu.Installed() && BootMenu.Find() == null) { Info("DriveCloner is not in this PC's boot menu - there is nothing to remove."); return; }
            if (MessageBox.Show(this,
                    "Remove \"" + BootMenu.Description + "\" from this PC's boot menu and delete its files?\r\n\r\n" +
                    "Windows itself is not touched. You can add it again at any time.",
                    "DriveCloner - Remove from boot menu", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            StartOp(delegate(Job j)
            {
                j.ShowBytes = false;
                j.Cancelable = false;
                int n = BootMenu.Remove(j);
                j.Summary = n > 0
                    ? "\"" + BootMenu.Description + "\" was removed from this PC's boot menu and its files were deleted."
                    : "There was no \"" + BootMenu.Description + "\" entry in the boot menu; the leftover files were cleaned up.";
            });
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

            chkVmSysprepQuiet.Text = "Run Sysprep silently";
            chkVmSysprepQuiet.Checked = true;   // matches the old behaviour; untick to let Sysprep show its window/errors in the VM
            chkVmSysprepQuiet.SetBounds(560, 90, 174, 22);

            chkVmCheckpoint.Text = "Checkpoint first";
            chkVmCheckpoint.Checked = true;
            chkVmCheckpoint.SetBounds(30, 114, 112, 22);
            chkVmCheckpoint.CheckedChanged += delegate { UpdateVmMode(); };

            Label lblVmCpName = new Label();
            lblVmCpName.Text = "name:";
            lblVmCpName.SetBounds(146, 116, 40, 18);
            txtVmCheckpointName.SetBounds(188, 112, 160, 23);   // blank = auto name "Before Sysprep (DriveCloner) <date>"

            chkVmFixApps.Text = "Fix Sysprep-blocking Store apps automatically (needed to generalize)";
            chkVmFixApps.Checked = true;
            chkVmFixApps.SetBounds(356, 114, 378, 22);
            chkVmFixApps.CheckedChanged += delegate { UpdateVmMode(); };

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

            chkVmReSysprep.Text = "Already Sysprepped? Clear the marker and Sysprep again";
            chkVmReSysprep.Checked = false;   // off by default: a VM that really is generalized is left as-is
            chkVmReSysprep.SetBounds(12, 250, 350, 22);

            // Keep the blocking apps: provision them for all users instead of removing them (best effort - any that
            // Windows refuses to provision are still removed, so generalize can succeed).
            chkVmKeepApps.Text = "Keep those apps: install them for all users (removes only ones that fail)";
            chkVmKeepApps.Checked = false;
            chkVmKeepApps.SetBounds(370, 250, 364, 22);

            Button btnVmSysprep = new Button();
            btnVmSysprep.Text = "Sysprep state";
            btnVmSysprep.SetBounds(322, 216, 120, 30);
            btnVmSysprep.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnVmSysprep.Click += delegate
            {
                if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
                string dp;
                if (!TryGetVmOrFileDisk(out dp, "check its sysprep state")) return;
                StartOp(delegate(Job j) { InspectImageWork(j, dp, false); });
            };

            Button btnExtractUsers = new Button();
            btnExtractUsers.Text = "Extract Users";
            btnExtractUsers.SetBounds(448, 216, 130, 30);
            btnExtractUsers.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnExtractUsers.Click += delegate
            {
                if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
                string dp;
                if (!TryGetVmOrFileDisk(out dp, "read its accounts")) return;
                StartOp(delegate(Job j) { InspectImageWork(j, dp, true); });
            };

            btnVmStart.SetBounds(584, 216, 150, 30);
            btnVmStart.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnVmStart.Click += delegate { StartVmCapture(); };

            page.Controls.AddRange(new Control[] { rbVmHyperV, rbVmFile, cbVm, btnVmRefresh, txtVmFile, btnVmFileBrowse, chkVmSysprep,
                                                   lblVmUser, txtVmUser, lblVmPass, txtVmPass, chkVmSysprepQuiet, chkVmCheckpoint, lblVmCpName, txtVmCheckpointName, chkVmFixApps, lblVmInfo, l2, txtVmOut,
                                                   btnVmOutBrowse, chkVmSmall, chkVmReSysprep, chkVmKeepApps, btnVmSysprep, btnExtractUsers, btnVmStart });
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
            lblVmUser.Enabled = txtVmUser.Enabled = lblVmPass.Enabled = txtVmPass.Enabled = chkVmCheckpoint.Enabled = chkVmFixApps.Enabled = chkVmSysprepQuiet.Enabled = chkVmReSysprep.Enabled = sysprep;
            txtVmCheckpointName.Enabled = sysprep && chkVmCheckpoint.Checked;
            chkVmKeepApps.Enabled = sysprep && chkVmFixApps.Checked;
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
            using (OpenFileDialog dlg = Dlg.Open())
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
            using (SaveFileDialog dlg = Dlg.Save())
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
            string checkpointNameInput = checkpoint ? txtVmCheckpointName.Text.Trim() : null;
            if (sysprep)
            {
                string msg = "If VM \"" + vm.Name + "\" is NOT already generalized, Sysprep runs inside it - it removes what makes that " +
                    "Windows unique (computer name, security IDs, activation) and shuts the VM down, then it is saved. If it is ALREADY " +
                    "sysprepped, Sysprep is skipped and it is just saved as-is.\r\n\r\n" +
                    (checkpoint ? "A checkpoint is taken first (only if Sysprep actually runs), so you can put the VM back as it was."
                                : "No checkpoint is taken - if Sysprep runs, that cannot be undone.") +
                    "\r\n\r\nWith a VM admin user + password, DriveCloner signs in and runs Sysprep. Leave them BLANK and it instead sets the " +
                    "VM to auto-logon and Sysprep ITSELF at boot (works best when the account is the built-in Administrator). " +
                    "Either way it is skipped if the VM is already generalized." +
                    "\r\n\r\nContinue?";
                if (MessageBox.Show(this, msg, "DriveCloner - Sysprep", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }
            else if (hv)
            {
                string state;
                try { state = HyperV.State(vm.Name); }
                catch (Exception ex) { Info(ex.Message); return; }
                if (!VmStateIsOff(state))
                {
                    Info("VM \"" + vm.Name + "\" is " + state + ". Shut it down first (in Windows inside the VM, or Hyper-V Manager - Shut Down), " +
                         "or tick \"Run Sysprep in the VM first\", which shuts it down by itself.");
                    return;
                }
            }

            string vmName = hv ? vm.Name : null;
            string disk = hv ? null : Path.GetFullPath(file);
            bool smallest = chkVmSmall.Checked;
            bool fixApps = sysprep && chkVmFixApps.Checked;
            txtVmPass.Text = "";
            bool quiet = chkVmSysprepQuiet.Checked;
            bool reSysprep = sysprep && chkVmReSysprep.Checked;
            bool keepApps = fixApps && chkVmKeepApps.Checked;
            StartOp(delegate(Job j) { CaptureVmWork(j, vmName, disk, sysprep, user, password, checkpoint, path, smallest, fixApps, quiet, reSysprep, checkpointNameInput, keepApps); });
        }

        // Reads the accounts (and sysprep/deployment state) from a VM or image DISK file - offline, from its hives.
        private void InspectImageWork(Job job, string imagePath, bool includeUsers)
        {
            job.Cancelable = false;
            job.ShowBytes = false;
            string ext = Path.GetExtension(imagePath).ToLowerInvariant();
            string tag = Guid.NewGuid().ToString("N").Substring(0, 8);

            // Fast path (no mount) for flat images only. .vhdx AND .avhdx (checkpoint/differencing) must be mounted.
            if (ext != ".vhdx" && ext != ".avhdx")
            {
                Directory.CreateDirectory(OpenedFolder);
                string outDir = Path.Combine(OpenedFolder, "vmusers-" + tag);
                string samFile = null, sysFile = null;
                try
                {
                    job.Begin((includeUsers ? "Reading accounts from " : "Checking sysprep state of ") + Path.GetFileName(imagePath), 0);
                    job.Log("Reading hives directly from the image (nothing is mounted; the file is not changed)...");
                    ImageHiveReader.ExtractHives(imagePath, outDir, out samFile, out sysFile);
                    List<SamAccount> users = includeUsers ? HiveHashExtractor.ListUsers(samFile) : null;
                    ReportImageUsers(job, imagePath, users, null, sysFile, false, includeUsers);
                }
                finally
                {
                    try { if (samFile != null) File.Delete(samFile); } catch (Exception) { }
                    try { if (sysFile != null) File.Delete(sysFile); } catch (Exception) { }
                    try { if (Directory.Exists(outDir)) Directory.Delete(outDir, true); } catch (Exception) { }
                }
                return;
            }

            // .vhdx: attach through a throwaway child (or a plain copy if sparse/compressed) and read from the mounted root.
            Directory.CreateDirectory(OpenedFolder);
            string child = null, tempVhd = null, attachPath = null;
            bool mountableInPlace = false;
            try { FileAttributes a = File.GetAttributes(imagePath); mountableInPlace = (a & (FileAttributes.SparseFile | FileAttributes.Compressed | FileAttributes.Encrypted)) == 0; }
            catch (Exception) { }

            try
            {
                // The attach is inside the try so a failed attach still removes the throwaway child / temp copy below.
                if (mountableInPlace)
                {
                    child = Path.Combine(OpenedFolder, "vmusers-" + tag + ".vhdx");
                    job.Begin("Opening " + Path.GetFileName(imagePath), 0);
                    job.Log("Attaching " + imagePath + " through a throwaway child disk (the original file is not changed)...");
                    attachPath = child;
                    DiskPart.AttachThroughChild(imagePath, child);
                }
                else
                {
                    attachPath = CopyToPlainVhdAndAttach(job, imagePath, ext, tag, out tempVhd);
                }

                DiskInfo vd = null;
                for (int i = 0; i < 15 && vd == null; i++)
                {
                    Thread.Sleep(1000);
                    foreach (DiskInfo d in Inventory.List())
                        if (string.Equals(d.Location, attachPath, StringComparison.OrdinalIgnoreCase)) { vd = d; break; }
                }
                if (vd == null) throw new IOException("Windows attached the VM disk, but it did not show up as a drive.");
                if (vd.IsOffline) { job.Log("Bringing the attached disk online..."); DiskPart.Online(vd.Number); }

                string root = null;
                for (int i = 0; i < 8 && root == null; i++) { root = FindConfigRoot(vd.Number); if (root == null) Thread.Sleep(1000); }
                if (root == null)
                {
                    DiskInfo now = Inventory.Find(vd.Number);
                    PartInfo biggest = null;
                    if (now != null) foreach (PartInfo p in now.Parts) if (p.Letter == '\0' && (biggest == null || p.Size > biggest.Size)) biggest = p;
                    if (biggest != null)
                    {
                        try { Ps.Must("Add-PartitionAccessPath -DiskNumber " + vd.Number + " -PartitionNumber " + biggest.Number + " -AssignDriveLetter", null, 60000, "Could not assign a drive letter to the VM disk's partition."); }
                        catch (Exception ex) { job.Log(ex.Message.Split('\r')[0]); }
                        for (int i = 0; i < 5 && root == null; i++) { Thread.Sleep(1000); root = FindConfigRoot(vd.Number); }
                    }
                }
                if (root == null)
                    throw new IOException("No readable Windows installation (\\Windows\\System32\\config\\SAM) was found in " +
                        Path.GetFileName(imagePath) + ". If the volume is BitLocker-encrypted, unlock it first.");

                string sw = Path.Combine(root, "Windows", "System32", "config", "SOFTWARE");
                string sy = Path.Combine(root, "Windows", "System32", "config", "SYSTEM");
                bool tagPresent = File.Exists(Path.Combine(root, "Windows", "System32", "Sysprep", "Sysprep_succeeded.tag"));
                job.Log((includeUsers ? "Reading accounts from " : "Checking sysprep state of ") + Path.GetFileName(imagePath) + " (opened as " + root.Substring(0, 2) + ")...");
                List<UserAccountInfo> users = includeUsers ? GetOfflineUsers(root) : null;
                ReportImageUsersFromRoot(job, imagePath, users, sw, sy, tagPresent, includeUsers);
            }
            finally
            {
                if (attachPath != null && File.Exists(attachPath))
                {
                    try { DiskPart.Detach(attachPath); } catch (Exception ex) { job.Log("Could not detach the VM disk: " + ex.Message.Split('\r')[0]); }
                }
                if (child != null) { try { File.Delete(child); } catch (Exception) { } }
                if (tempVhd != null) { try { File.Delete(tempVhd); } catch (Exception) { } }
            }
        }

        private void ReportImageUsers(Job job, string imagePath, List<SamAccount> users, string softwareFile, string sysFile, bool tagPresent, bool includeUsers)
        {
            StringBuilder sb = new StringBuilder();
            if (includeUsers && users != null)
            {
                sb.Append("Accounts in ").Append(Path.GetFileName(imagePath)).Append(":\r\n\r\n");
                job.Log("=== Users & Admins in " + Path.GetFileName(imagePath) + " ===");
                foreach (SamAccount a in users)
                {
                    string line = a.Name + "  (RID " + a.Rid + ")" + (a.BuiltinAdmin ? "  [built-in Administrator]" : "") + (a.Disabled ? "  [disabled]" : "");
                    sb.Append(line).Append("\r\n"); job.Log("  " + line);
                }
                sb.Append("\r\nDeployment state: ");
            }
            else sb.Append("Deployment / sysprep state of ").Append(Path.GetFileName(imagePath)).Append(":\r\n\r\n");
            OfflineLogin.SysprepInfo si = OfflineLogin.ReadSysprep(job, softwareFile, sysFile, tagPresent);
            sb.Append(si.Summary);
            job.Log("Deployment state: " + si.Summary.Replace("\r\n", "  "));
            job.Summary = sb.ToString();
        }

        private void ReportImageUsersFromRoot(Job job, string imagePath, List<UserAccountInfo> users, string softwarePath, string systemPath, bool tagPresent, bool includeUsers)
        {
            StringBuilder sb = new StringBuilder();
            if (includeUsers && users != null)
            {
                sb.Append("Accounts in ").Append(Path.GetFileName(imagePath)).Append(":\r\n\r\n");
                job.Log("=== Users & Admins in " + Path.GetFileName(imagePath) + " ===");
                foreach (UserAccountInfo u in users) { sb.Append(u.ToString()).Append("\r\n"); job.Log("  " + u.ToString()); }
                sb.Append("\r\nDeployment state: ");
            }
            else sb.Append("Deployment / sysprep state of ").Append(Path.GetFileName(imagePath)).Append(":\r\n\r\n");
            OfflineLogin.SysprepInfo si = OfflineLogin.ReadSysprep(job, softwarePath, systemPath, tagPresent);
            sb.Append(si.Summary);
            job.Log("Deployment state: " + si.Summary.Replace("\r\n", "  "));
            job.Summary = sb.ToString();
        }

        // Robust "is this VM state Off" (tolerates warning noise in the state output).
        private static bool VmStateIsOff(string state)
        {
            if (string.IsNullOrEmpty(state)) return false;
            foreach (string line in state.Replace("\r", "").Split('\n'))
                if (line.Trim().Equals("Off", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Resolves the disk to inspect for the VM tab (Hyper-V VM must be OFF, or the browsed disk file).
        private bool TryGetVmOrFileDisk(out string diskPath, string action)
        {
            diskPath = null;
            if (rbVmHyperV.Checked)
            {
                VmInfo vm = cbVm.SelectedItem as VmInfo;
                if (vm == null) { Info("Pick a VM first (click Refresh if the list is empty)."); return false; }
                string state;
                try { state = HyperV.State(vm.Name); }
                catch (Exception ex) { Info(ex.Message); return false; }
                if (!VmStateIsOff(state))
                {
                    string shown = "";
                    foreach (string line in (state ?? "").Replace("\r", "").Split('\n')) if (line.Trim().Length > 0) shown = line.Trim();
                    Info("VM \"" + vm.Name + "\" is \"" + (shown.Length > 0 ? shown : "(unknown)") + "\", not Off.\r\n\r\n" +
                         "To " + action + ", the VM must be fully SHUT DOWN (\"Shut Down\" or \"Turn Off\" in Hyper-V Manager). " +
                         "A SAVED or PAUSED VM still locks its disk - shut it down and try again.");
                    return false;
                }
                // Ask Hyper-V for the CURRENT disk: the cached list entry is stale after a checkpoint (the VM then runs on a new .avhdx).
                try { diskPath = HyperV.BootDiskPath(vm.Name); }
                catch (Exception ex) { Info(ex.Message); return false; }
                if (string.IsNullOrEmpty(diskPath) || !File.Exists(diskPath))
                { Info("Could not find that VM's disk file" + (string.IsNullOrEmpty(diskPath) ? "." : ":\r\n" + diskPath)); return false; }
            }
            else
            {
                diskPath = txtVmFile.Text.Trim().Trim('"');
                if (diskPath.Length == 0 || !File.Exists(diskPath)) { Info("Choose the VM disk file first (Browse...)."); return false; }
            }
            return true;
        }

        // Mounts a VM/image disk read-only and reports whether its Windows is generalized (sysprepped). null = couldn't tell.
        private static bool? IsDiskGeneralized(Job job, string diskPath)
        {
            if (string.IsNullOrEmpty(diskPath) || !File.Exists(diskPath)) return null;
            HashSet<string> before = new HashSet<string>();
            foreach (DiskInfo d in Inventory.List()) before.Add(d.Identity);
            try { DiskPart.AttachReadOnly(diskPath); }
            catch (Exception) { return null; }
            try
            {
                DiskInfo vd = null;
                for (int i = 0; i < 12 && vd == null; i++)
                {
                    Thread.Sleep(1000);
                    foreach (DiskInfo d in Inventory.List())
                    {
                        if (string.Equals(d.Location, diskPath, StringComparison.OrdinalIgnoreCase)) { vd = d; break; }
                        if (vd == null && !before.Contains(d.Identity) && d.Bus.StartsWith("Virtual", StringComparison.Ordinal)) vd = d;
                    }
                }
                if (vd == null || vd.IsOffline) return null;
                string root = null;
                for (int i = 0; i < 8 && root == null; i++)
                {
                    DiskInfo now = Inventory.Find(vd.Number);
                    if (now != null) foreach (PartInfo p in now.Parts) if (p.Letter != '\0' && HasWindowsFolder(p.Letter)) { root = p.Letter + ":\\"; break; }
                    if (root == null) Thread.Sleep(1000);
                }
                if (root == null) return null;
                string sw = Path.Combine(root, "Windows", "System32", "config", "SOFTWARE");
                string sy = Path.Combine(root, "Windows", "System32", "config", "SYSTEM");
                OfflineLogin.SysprepInfo si = OfflineLogin.ReadSysprep(job, File.Exists(sw) ? sw : null, File.Exists(sy) ? sy : null, false);
                return si.Read ? (bool?)si.Sysprepped : null;
            }
            finally
            {
                try { DiskPart.Detach(diskPath); }
                catch (Exception ex)
                {
                    if (job != null) job.Log("WARNING: could not detach the VM disk " + diskPath + " (" + ex.Message.Split('\r')[0] +
                                             "). The VM cannot start until it is detached (Disk Management -> Detach VHD, or reboot).");
                }
            }
        }

        // Mounts a VM disk READ-WRITE, finds its Windows root, runs the action, then detaches (edits persist to the disk file).
        private static void WithVmDiskRW(Job job, string diskPath, Action<string> act)
        {
            if (string.IsNullOrEmpty(diskPath) || !File.Exists(diskPath))
                throw new IOException("Could not find the VM's disk file: " + (diskPath ?? "(none)"));
            HashSet<string> before = new HashSet<string>();
            foreach (DiskInfo d in Inventory.List()) before.Add(d.Identity);
            DiskPart.Attach(diskPath);   // read-write, in place
            try
            {
                DiskInfo vd = null;
                for (int i = 0; i < 15 && vd == null; i++)
                {
                    Thread.Sleep(1000);
                    foreach (DiskInfo d in Inventory.List())
                    {
                        if (string.Equals(d.Location, diskPath, StringComparison.OrdinalIgnoreCase)) { vd = d; break; }
                        if (vd == null && !before.Contains(d.Identity) && d.Bus.StartsWith("Virtual", StringComparison.Ordinal)) vd = d;
                    }
                }
                if (vd == null) throw new IOException("The VM disk was attached but did not show up as a drive.");
                if (vd.IsOffline) DiskPart.Online(vd.Number);
                string root = null;
                for (int i = 0; i < 8 && root == null; i++)
                {
                    DiskInfo now = Inventory.Find(vd.Number);
                    if (now != null) foreach (PartInfo p in now.Parts) if (p.Letter != '\0' && HasWindowsFolder(p.Letter)) { root = p.Letter + ":\\"; break; }
                    if (root == null) Thread.Sleep(1000);
                }
                if (root == null) throw new IOException("No Windows installation was found on the VM disk.");
                act(root);
            }
            finally
            {
                try { DiskPart.Detach(diskPath); }
                catch (Exception ex)
                {
                    if (job != null) job.Log("WARNING: could not detach the VM disk " + diskPath + " (" + ex.Message.Split('\r')[0] +
                                             "). The VM cannot start until it is detached (Disk Management -> Detach VHD, or reboot).");
                }
            }
        }

        // Set the VM to auto-logon + Sysprep itself at boot (no password). Also enables the account if it is disabled.
        private static void InjectBootSysprep(Job job, string diskPath, string autoUser)
        {
            WithVmDiskRW(job, diskPath, delegate(string root)
            {
                try
                {
                    string samPath = Path.Combine(root, "Windows", "System32", "config", "SAM");
                    foreach (SamAccount a in HiveHashExtractor.ListUsers(samPath))
                        if (string.Equals(a.Name, autoUser, StringComparison.OrdinalIgnoreCase) && a.Disabled)
                        {
                            HiveHashExtractor.SetEnabled(samPath, a.Rid, true);
                            if (job != null) job.Log("Enabled the auto-logon account '" + autoUser + "' (it was disabled).");
                        }
                }
                catch (Exception ex)
                {
                    if (job != null) job.Log("Note: could not check/enable the auto-logon account '" + autoUser + "' in the VM's SAM (" +
                                             ex.Message.Split('\r')[0] + "). If that account is disabled, the auto-logon will not happen.");
                }
                OfflineLogin.SetupBootSysprep(job, root, autoUser);
            });
        }

        private static void CleanupBootSysprep(Job job, string diskPath)
        {
            WithVmDiskRW(job, diskPath, delegate(string root) { OfflineLogin.ClearBootSysprep(job, root); });
        }

        private static void CaptureVmWork(Job job, string vm, string disk, bool sysprep, string user, string password, bool checkpoint,
                                          string wimPath, bool smallest, bool fixApps, bool quiet, bool reSysprep, string checkpointNameInput, bool keepApps)
        {
            job.ShowBytes = false;
            string checkpointName = null;
            bool runSysprep = sysprep;
            if (vm != null && sysprep && !reSysprep)
            {
                // Already generalized? Then skip Sysprep and just save it as-is (the VM must be Off to peek its disk).
                // Skipped when reSysprep is set - there the VM is booted and its marker cleared so Sysprep runs again.
                try
                {
                    if (VmStateIsOff(HyperV.State(vm)))
                    {
                        string dp = HyperV.BootDiskPath(vm);
                        if (!string.IsNullOrEmpty(dp) && IsDiskGeneralized(job, dp) == true)
                        {
                            job.Log("The VM is already sysprepped (generalized) - skipping Sysprep; saving it as-is.");
                            runSysprep = false;
                        }
                    }
                }
                catch (Exception) { }
            }
            if (vm != null && runSysprep)
            {
                if (checkpoint)
                {
                    job.Begin("Taking a checkpoint of the VM", 0);
                    // Use the name the user typed; if they left it blank, fall back to the auto name.
                    checkpointName = !string.IsNullOrEmpty(checkpointNameInput)
                        ? checkpointNameInput
                        : "Before Sysprep (DriveCloner) " + DateTime.Now.ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture);
                    HyperV.Checkpoint(vm, checkpointName);
                    job.Log("Checkpoint \"" + checkpointName + "\" taken - apply it in Hyper-V Manager to put the VM back as it was.");
                }
                job.ThrowIfCancelled();
                bool haveCreds = !string.IsNullOrEmpty(user) && !string.IsNullOrEmpty(password);
                if (!haveCreds)
                {
                    // No password given: set the VM to auto-logon and Sysprep itself at boot (no credentials needed).
                    string autoUser = string.IsNullOrEmpty(user) ? "Administrator" : user;
                    // The VM must be fully OFF to edit its disk safely and to auto-logon cleanly.
                    if (!VmStateIsOff(HyperV.State(vm)))
                        throw new IOException("To Sysprep VM \"" + vm + "\" without a password, it must be fully SHUT DOWN first " +
                            "(a Saved/Paused/Running VM can't be prepared safely). Shut it down, or type the admin password so DriveCloner can sign in.");

                    job.Begin("Preparing the VM to Sysprep itself", 0);
                    job.Log("No VM password given - setting auto-logon (" + autoUser + ") + a one-time Sysprep task on the VM's disk...");
                    InjectBootSysprep(job, HyperV.BootDiskPath(vm), autoUser);

                    bool cleaned = false;
                    try
                    {
                        job.Begin("Starting the VM so it Syspreps itself", 0);
                        HyperV.Start(vm);
                        job.Log("The VM auto-signs in and runs Sysprep, then shuts itself down (usually 2 to 15 minutes).");
                        Stopwatch aw = Stopwatch.StartNew();
                        while (true)
                        {
                            for (int i = 0; i < 15; i++) { job.ThrowIfCancelled(); Thread.Sleep(1000); }
                            string st = ""; try { st = HyperV.State(vm); } catch (Exception) { }
                            if (VmStateIsOff(st)) break;
                            if (aw.Elapsed.TotalMinutes > 60)
                                throw new IOException("The VM did not Sysprep and shut down within an hour. The auto-logon account must be an " +
                                    "ENABLED admin with a BLANK password (ideally the built-in Administrator). Open the VM to see what happened." +
                                    (checkpointName != null ? "\r\n\r\nTo put it back: apply checkpoint \"" + checkpointName + "\"." : ""));
                        }
                    }
                    finally
                    {
                        // ALWAYS remove the auto-logon + one-time Sysprep task - on success, cancel, timeout or error - so it is never left
                        // armed on the VM or baked into the captured image. Turn the VM off first if it is still running.
                        try { if (!VmStateIsOff(HyperV.State(vm))) HyperV.Stop(vm); } catch (Exception) { }
                        try { CleanupBootSysprep(job, HyperV.BootDiskPath(vm)); cleaned = true; }
                        catch (Exception ex) { job.Log("WARNING: could not remove the auto-logon helper: " + ex.Message.Split('\r')[0]); }
                    }
                    if (!cleaned)
                        throw new IOException("Sysprep ran, but the temporary auto-logon + one-time Sysprep task could NOT be removed from the VM. " +
                            "Do NOT deploy this image - open the VM and delete the RunOnce value \"!DriveClonerSysprep\" and the Winlogon " +
                            "AutoAdminLogon/DefaultPassword values, or it will auto-logon and re-Sysprep. Then capture again.");

                    bool? gen = null;
                    try { gen = IsDiskGeneralized(job, HyperV.BootDiskPath(vm)); } catch (Exception) { }
                    if (gen == false)
                        throw new IOException("The VM shut down but did NOT end up generalized - Sysprep likely did not run. The auto-logon " +
                            "account must be an ENABLED admin with a blank password (ideally the built-in Administrator). " +
                            (checkpointName != null ? "Apply checkpoint \"" + checkpointName + "\" to restore the VM, then " : "Then ") +
                            "try again with the VM's admin user name and password entered.");
                    job.Log("The VM Sysprepped itself and is off.");
                }
                else
                {
                job.Begin("Starting the VM and signing in", 0);
                job.Log("Signing in to VM \"" + vm + "\" as " + user + "...");
                HyperV.StartAndSignIn(vm, user, password);
                job.ThrowIfCancelled();

                // Already Sysprepped (generalized) while the VM is running? Then don't Sysprep it again - that would
                // re-run generalize on an image that is already generalized. Shut the VM down and capture it as-is,
                // UNLESS the user ticked "clear the marker and Sysprep again" (reSysprep), meaning the reported state
                // is stale/wrong: then clear the marker inside the VM so Sysprep can run.
                job.Begin("Checking whether the VM is already Sysprepped", 0);
                string liveState = HyperV.LiveImageState(vm, user, password);
                bool alreadyGen = liveState != null && liveState.ToUpperInvariant().Contains("GENERALIZE");
                if (alreadyGen && !reSysprep)
                {
                    job.Log("The VM is already Sysprepped (generalized) - ImageState=" + liveState +
                            ". Skipping Sysprep; shutting the VM down and saving it as-is. " +
                            "(Tick \"clear the (stale) marker and Sysprep again\" if that state is wrong and you want to re-run Sysprep.)");
                    runSysprep = false;
                    job.Begin("Shutting the VM down", 0);
                    try { if (!VmStateIsOff(HyperV.State(vm))) HyperV.Stop(vm); } catch (Exception) { }
                    Stopwatch offw = Stopwatch.StartNew();
                    while (true)
                    {
                        string st = ""; try { st = HyperV.State(vm); } catch (Exception) { }
                        if (VmStateIsOff(st)) break;
                        if (offw.Elapsed.TotalMinutes > 10)
                            throw new IOException("The VM is already Sysprepped but did not shut down within 10 minutes. " +
                                "Shut it down yourself, then capture again.");
                        for (int i = 0; i < 5; i++) { job.ThrowIfCancelled(); Thread.Sleep(1000); }
                    }
                    job.Log("The VM is off.");
                }
                else
                {
                if (alreadyGen && reSysprep)
                {
                    job.Begin("Clearing the stale Sysprep marker", 0);
                    job.Log("The VM reports already generalized (ImageState=" + liveState +
                            "), but \"clear the marker\" is ticked - resetting ImageState/GeneralizationState and deleting " +
                            "Sysprep_succeeded.tag so Sysprep can run again...");
                    job.Log("   " + HyperV.ClearSysprepMarker(vm, user, password));
                }
                else if (liveState != null) job.Log("Not generalized yet (ImageState=" + liveState + ") - running Sysprep.");

                // Pre-check: the usual causes of a failed Sysprep, reported BEFORE the long wait (advisory - it does not block).
                job.Begin("Checking the VM for things that make Sysprep fail", 0);
                List<string> risks = HyperV.SysprepPrecheck(vm, user, password);
                bool bitlockerOn = false;
                foreach (string r in risks)
                    if (r.StartsWith("BITLOCKER", StringComparison.OrdinalIgnoreCase)) bitlockerOn = true;
                if (risks.Count == 0) job.Log("Sysprep pre-check: nothing suspicious found.");
                else
                {
                    job.Log("Sysprep pre-check found " + risks.Count + " thing(s) that often make Sysprep fail:");
                    List<string> appNames = new List<string>();
                    int shown = 0;
                    foreach (string r in risks)
                    {
                        // Collect EVERY blocking app (only the log is capped) - stopping here left apps past the cap unfixed.
                        if (r.StartsWith("APPX ", StringComparison.Ordinal)) appNames.Add(r.Substring(5).Trim());
                        if (shown == 25) job.Log("   ... and " + (risks.Count - 25) + " more");
                        if (shown++ >= 25) continue;
                        job.Log(r.StartsWith("APPX ", StringComparison.Ordinal)
                            ? "   Store app installed for one user only: " + r.Substring(5) +
                              (!fixApps ? "   (fix: Get-AppxPackage " + r.Substring(5) + " | Remove-AppxPackage)"
                               : keepApps ? "   (will be provisioned for all users; removed only if that fails)"
                               : "   (will be removed so Sysprep can generalize)")
                            : "   " + r.Substring(r.IndexOf(' ') + 1));
                    }

                    List<string> toRemove = appNames;
                    if (fixApps && keepApps && appNames.Count > 0)
                    {
                        job.Begin("Provisioning " + appNames.Count + " Sysprep-blocking app(s) for all users", 0);
                        List<string> failed = new List<string>();
                        List<string> kept = new List<string>();
                        foreach (string line in HyperV.ProvisionBlockingAppx(vm, user, password, appNames))
                        {
                            job.Log("   " + line);
                            if (line.StartsWith("OK ", StringComparison.Ordinal)) kept.Add(line.Substring(3).Trim());
                        }
                        // Anything NOT confirmed provisioned (refused, or the whole call failed) would still block
                        // Sysprep, so it falls back to removal.
                        foreach (string n in appNames)
                            if (!kept.Contains(n)) failed.Add(n);
                        job.Log("Kept " + (appNames.Count - failed.Count) + " of " + appNames.Count + " blocking app(s) by provisioning them for all users." +
                                (failed.Count > 0 ? " " + failed.Count + " could not be provisioned and will be removed instead so Sysprep can generalize." : ""));
                        toRemove = failed;
                    }

                    if (fixApps && toRemove.Count > 0)
                    {
                        job.Begin("Removing " + toRemove.Count + " Sysprep-blocking app(s)", 0);
                        int okCount = 0;
                        foreach (string line in HyperV.RemoveBlockingAppx(vm, user, password, toRemove))
                        {
                            job.Log("   " + line);
                            if (line.StartsWith("OK ", StringComparison.Ordinal)) okCount++;
                        }
                        job.Log("Removed " + okCount + " of " + toRemove.Count + " blocking app(s)." +
                                (okCount < toRemove.Count ? " Any that failed may still block Sysprep." :
                                 " Sysprep should no longer be blocked by Store apps.") +
                                " (A removed language pack can be re-added after deployment.)");
                    }
                    else if (!fixApps)
                        job.Log("Sysprep is started anyway; if it fails, remove the apps above inside the VM and try again.");
                }
                job.ThrowIfCancelled();

                // Hard block: BitLocker protection ON on the OS drive makes Sysprep /generalize fail, and forcing it can
                // leave the image in IMAGE_STATE_UNDEPLOYABLE (the failure we hit before). Stop now with clear guidance
                // instead of starting a Sysprep that is going to fail.
                if (bitlockerOn)
                    throw new IOException("Sysprep cannot run: BitLocker protection is ON on the VM's Windows drive. " +
                        "Sysprep /generalize refuses to run on a protected drive, and forcing it can leave the image " +
                        "UNDEPLOYABLE. Inside the VM, turn protection off - run  manage-bde -off C:  and wait for it to " +
                        "reach 0% (or  Disable-BitLocker -MountPoint C: ) - then capture again. " +
                        "(Tip: if the drive must stay encrypted, Sysprep it first, then re-enable BitLocker after deployment.)");

                // Collision guard: if a Sysprep is already running in the VM (e.g. one started by hand), do not launch a
                // second one on top of it - that collision is what can drive the generalize into UNDEPLOYABLE. Let the one
                // already in progress finish; the wait loop below monitors it to shutdown just the same.
                job.Begin("Sysprep is running in the VM", 0);
                bool? already = HyperV.SysprepRunning(vm, user, password);
                if (already == true)
                    job.Log("A Sysprep is ALREADY running in the VM - not starting another one. Waiting for the one in progress to finish.");
                else
                {
                    HyperV.StartSysprep(vm, user, password, quiet);
                    job.Log("Sysprep started in the VM. It shuts the VM down when it has finished - usually within 2 to 15 minutes.");
                }

                Stopwatch watch = Stopwatch.StartNew();
                int notRunning = 0, idle = 0;
                while (true)
                {
                    for (int i = 0; i < 15; i++) { job.ThrowIfCancelled(); Thread.Sleep(1000); }
                    string state = "";
                    try { state = HyperV.State(vm); } catch (Exception) { }
                    if (VmStateIsOff(state)) break;
                    if (watch.Elapsed.TotalMinutes > 60)
                        throw new IOException("Sysprep has not shut the VM down after an hour. Look inside the VM to see what it is doing." +
                            (checkpointName != null ? "\r\n\r\nTo put the VM back: apply checkpoint \"" + checkpointName + "\"." : ""));
                    if (watch.Elapsed.TotalSeconds < 60) continue;

                    // Stuck-detector that needs NO sign-in into the VM: a VM that is generalizing is busy, so if it sits
                    // near 0% CPU for several minutes without shutting down, Sysprep has almost certainly failed and is
                    // just sitting there. (The sign-in-based check below misses this when the VM's session is torn down.)
                    int cpu = HyperV.CpuUsage(vm);
                    if (cpu >= 0 && cpu <= 1) idle++; else if (cpu > 1) idle = 0;
                    if (idle == 8) job.Log("Sysprep looks idle (near 0% CPU). Still watching - will report a failure if it stays idle.");
                    if (idle >= 20)   // ~5 minutes near 0% CPU while still running
                    {
                        string errs = HyperV.SysprepErrors(vm, user, password);
                        throw new IOException("Sysprep appears stuck: the VM has sat near 0% CPU for about 5 minutes without " +
                            "shutting down, so Sysprep most likely failed (it is probably waiting on an error you cannot see " +
                            "from here).\r\n\r\n" +
                            (errs.Length > 0 ? "Its error log ends with:\r\n\r\n" + Ps.LastLines(errs, 8) + "\r\n\r\n" : "") +
                            "The usual cause is a Store app installed for one user only (e.g. an Edge component or a language " +
                            "pack) that Sysprep cannot remove. Remove it inside the VM, reboot, and try again." +
                            (checkpointName != null ? "\r\n\r\nTo put the VM back: apply checkpoint \"" + checkpointName + "\"." : ""));
                    }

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
                }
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

        // Runs AFTER the .wim is fully written and safe (never inside a delete-on-cancel scope). Asks the user whether to
        // create the optional .sha256 verification checksum; OK = create it, Cancel = skip. Either way the image is kept.
        // The checksum is only used for the "Verify a backup" feature and the fast pre-restore size check - the restore
        // and the WinPE/rescue environment do NOT need it (DISM's embedded /CheckIntegrity covers integrity on apply).
        private static void MaybeWriteChecksum(Job job, string wimPath)
        {
            if (job == null || !File.Exists(wimPath)) return;
            bool want = true;
            if (job.AskYesNo != null)
                want = job.AskYesNo("Create verification checksum?",
                    "The image was saved to:\r\n" + wimPath + "\r\n\r\n" +
                    "Create a .sha256 verification checksum now?\r\n" +
                    "It re-reads the whole file (can take a few minutes) and lets DriveCloner detect later corruption and " +
                    "check a copy is complete before a restore.\r\n\r\n" +
                    "OK = create it        Cancel = skip\r\n" +
                    "(The image is already saved and fully restorable either way - the restore does not need this file.)");
            if (!want)
            {
                job.Log("Checksum skipped at your request. The image is saved and restorable; you can create the .sha256 later " +
                        "with \"Create checksum\" on the Tools tab.");
                return;
            }
            try { ImageHash.HashAndWriteSidecar(job, wimPath); }
            catch (OperationCanceledException)
            {
                job.Log("Checksum cancelled. The image is saved and restorable; create the .sha256 later with \"Create checksum\" if you want it.");
            }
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
                Wim.Capture(job, root, wimPath, name, smallest, false);   // sidecar handled after, so Cancel can't delete the .wim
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
            // The .wim is complete and safe now. Offer the optional checksum (skip/cancel cannot delete the image).
            MaybeWriteChecksum(job, wimPath);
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
            if (!DiskGate.Confirm(this, dst, "Disk " + dst.Number + " will be completely erased.", details, null)) return;

            bool verify = chkVerify.Checked;
            bool skipBad = chkSkipBad.Checked;
            StartOp(delegate(Job j)
            {
                j.Note("Source", "Disk " + src.Number + " - " + src.Name + " - SN " + src.Serial + " - " + Util.Size(src.Size));
                j.Note("Target", "Disk " + dst.Number + " - " + dst.Name + " - SN " + dst.Serial + " - " + Util.Size(dst.Size));
                j.Note("Verify", verify ? "read-back verify requested" : "no read-back verify");
                CloneWork(j, src, dst, verify, skipBad);
            });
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
            using (SaveFileDialog dlg = Dlg.Save())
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

        // Point the backup at an SMB share: enter \\server\share + credentials, test, and fill in the Save-to path.
        private void BackupToNetwork()
        {
            DiskInfo disk = cbBkDrive.SelectedItem as DiskInfo;
            string stem = SafeName(disk != null ? disk.Name : "pc") + "-" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string suggested = rbBkFiles.Checked ? stem
                             : stem + (rbBkImg.Checked ? (disk != null ? Vhd.ExtensionFor(disk) : ".vhd") : ".wim");
            using (NetworkShareForm f = new NetworkShareForm(suggested, false))
            {
                if (f.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(f.ResultPath))
                {
                    txtBkFile.Text = f.ResultPath;
                    lblStatus.Text = "Network share connected. Pick a format (WIM is smallest) and press Start backup.";
                }
            }
        }

        // Restore from a backup that lives on an SMB share: connect to the share, then pick the image on it.
        private void RestoreFromNetwork()
        {
            using (NetworkShareForm f = new NetworkShareForm("", true))
            {
                if (f.ShowDialog(this) != DialogResult.OK || string.IsNullOrEmpty(f.MappedRoot)) return;
                using (OpenFileDialog dlg = Dlg.Open())
                {
                    dlg.Title = "Pick the backup to restore from the network share";
                    dlg.Filter = "Backups (*.vhd;*.vhdx;*.img;*.wim)|*.vhd;*.vhdx;*.img;*.wim|All files (*.*)|*.*";
                    try { if (Directory.Exists(f.MappedRoot)) dlg.InitialDirectory = f.MappedRoot; } catch (Exception) { }
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                    txtRsFile.Text = dlg.FileName;
                    UpdateRestoreMode(false);
                }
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

            string locked = BitLockerLockedOn(disk);
            if (locked.Length > 0)
            {
                string msg = img
                    ? "A partition on this drive is BitLocker-LOCKED (" + locked + "). An exact image copies it as encrypted data - " +
                      "it restores fine and you unlock it later with the key, but its files can't be read now.\r\n\r\nContinue?"
                    : "A partition on this drive is BitLocker-LOCKED (" + locked + "). A WIM (file-level) backup CANNOT read a locked " +
                      "volume - unlock it first (manage-bde -unlock " + locked + " -RecoveryPassword <key>), or use the exact-image mode.\r\n\r\nContinue anyway?";
                if (MessageBox.Show(this, msg, "DriveCloner - BitLocker", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }

            if (img) StartSaveImage(disk, path, chkBkVerify.Checked, chkBkSkipBad.Checked);
            else StartCaptureWim(disk, path);
        }

        // Returns a comma list of BitLocker-LOCKED partition letters on the disk (best-effort; "" if none/unknown).
        private string BitLockerLockedOn(DiskInfo disk)
        {
            string mbde = Path.Combine(Environment.SystemDirectory, "manage-bde.exe");
            if (!File.Exists(mbde)) return "";
            List<string> locked = new List<string>();
            try
            {
                foreach (PartInfo p in disk.Parts)
                {
                    if (p.Letter == '\0') continue;
                    StringBuilder o = new StringBuilder();
                    Proc.Run(mbde, "-status " + p.Letter + ":", null, null, o);
                    string s = o.ToString();
                    int idx = s.IndexOf("Lock Status", StringComparison.OrdinalIgnoreCase);
                    if (idx < 0) continue;
                    int colon = s.IndexOf(':', idx);
                    int nl = colon >= 0 ? s.IndexOf('\n', colon) : -1;
                    string val = (colon >= 0 && nl > colon) ? s.Substring(colon + 1, nl - colon - 1).Trim() : "";
                    if (val.Equals("Locked", StringComparison.OrdinalIgnoreCase)) locked.Add(p.Letter + ":");
                }
            }
            catch (Exception) { }
            return string.Join(", ", locked.ToArray());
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
            bool append = false;
            if (File.Exists(path))
            {
                DialogResult ex = MessageBox.Show(this,
                    Path.GetFileName(path) + " already exists.\r\n\r\n" +
                    "Yes - ADD this backup to it as a new image (incremental: only files that changed take extra space, and every " +
                    "earlier image in the file stays restorable).\r\n" +
                    "No - REPLACE the file with this backup.",
                    "DriveCloner", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (ex == DialogResult.Cancel) return;
                append = ex == DialogResult.Yes;
            }

            string name = (volume.HasWindows ? "Windows" : (volume.Label.Length > 0 ? volume.Label : "Drive " + volume.Letter)) +
                          " from " + (disk.Name.Length > 0 ? disk.Name : "disk " + disk.Number) +
                          ", " + DateTime.Now.ToString(append ? "yyyy-MM-dd HH.mm" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
            bool smallest = chkBkSmall.Checked;
            bool appendF = append;
            StartOp(delegate(Job j)
            {
                j.Note("Source", volume.Root + "  (disk " + disk.Number + " - " + disk.Name + " - SN " + disk.Serial + ")");
                j.Note("Target", path + (appendF ? "  [added as a new image]" : ""));
                CaptureWimWork(j, volume, path, name, smallest, appendF);
            });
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
            using (OpenFileDialog dlg = Dlg.Open())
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

        private OfflineLogin.SysprepInfo restoreSysprep;
        private void StartRestore()
        {
            string path = RestorePath();
            if (path.Length == 0) { Info("Choose the backup file first (Browse...)."); return; }
            if (!File.Exists(path)) { Info("That file was not found."); return; }
            DiskInfo disk = cbRsDrive.SelectedItem as DiskInfo;
            if (disk == null) { Info("Pick the drive to restore onto."); return; }
            UpdateRestoreMode(false);
            bool isWim = IsWimFile(path);
            bool legacy = chkRsOption.Checked;

            // First, read the image's deployment (sysprep) state and WARN before any destructive write:
            //  - generalized/sysprepped  -> safe to deploy to different hardware (runs OOBE);
            //  - specialized/not sysprepped -> tied to its original PC (duplicate SID / driver / activation issues
            //    if put on a different machine). The detection runs as a quick job; the restore is launched from its
            //    success callback (by then the detect job has cleared, so a new job can start).
            restoreSysprep = null;
            StartOp(
                delegate(Job j) { restoreSysprep = ReadImageSysprep(j, path); },
                delegate
                {
                    if (!ConfirmSysprepBeforeRestore(restoreSysprep, Path.GetFileName(path))) return;
                    if (isWim) StartApplyWim(path, disk, legacy);
                    else StartRestoreImage(disk, path, legacy);
                });
        }

        // Reads the <NAME>/<DESCRIPTION> of image 1 from the .wim's XML metadata (no mounting, no admin) and returns a
        // sysprep verdict when they say "generalized" / "sysprepped" (or "not sysprepped" / "specialized"); else null.
        private static OfflineLogin.SysprepInfo WimNameHint(string wim)
        {
            try
            {
                string xml;
                using (FileStream fs = new FileStream(wim, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (BinaryReader br = new BinaryReader(fs))
                {
                    fs.Position = 0x48;                      // XML data resource header
                    byte[] raw = br.ReadBytes(8);
                    long off = br.ReadInt64();
                    raw[7] = 0;                              // top byte holds flags; size is the low 7 bytes
                    long size = BitConverter.ToInt64(raw, 0);
                    if (size <= 0 || size > 16 * 1024 * 1024 || off <= 0 || off + size > fs.Length) return null;
                    fs.Position = off;
                    xml = Encoding.Unicode.GetString(br.ReadBytes((int)size));
                }
                Match m = Regex.Match(xml, @"<IMAGE INDEX=""1"">(.*?)</IMAGE>", RegexOptions.Singleline);
                string img = m.Success ? m.Groups[1].Value : xml;
                string text = "";
                foreach (string t in new string[] { "NAME", "DESCRIPTION", "DISPLAYNAME", "DISPLAYDESCRIPTION" })
                {
                    Match v = Regex.Match(img, "<" + t + ">([^<]*)</" + t + ">");
                    if (v.Success) text += " " + v.Groups[1].Value;
                }
                string low = text.ToLowerInvariant();
                OfflineLogin.SysprepInfo si = new OfflineLogin.SysprepInfo();
                si.Read = true;
                if (low.Contains("not sysprep") || low.Contains("specialized"))
                {
                    si.Sysprepped = false;
                    si.Summary = "SPECIALIZED (not sysprepped) - according to the image's description: \"" + text.Trim() + "\"";
                    return si;
                }
                if (low.Contains("generalized") || low.Contains("sysprepped"))
                {
                    si.Sysprepped = true;
                    si.ImageState = "IMAGE_STATE_GENERALIZE_RESEAL_TO_OOBE (from the image description)";
                    si.Summary = "GENERALIZED (sysprepped) - according to the image's description: \"" + text.Trim() + "\"";
                    return si;
                }
                return null;
            }
            catch (Exception) { return null; }
        }

        // Shows the deployment/sysprep warning before a restore. Returns true to proceed.
        private bool ConfirmSysprepBeforeRestore(OfflineLogin.SysprepInfo si, string name)
        {
            if (si == null || !si.Read)
                return MessageBox.Show(this,
                    "Could not determine whether \"" + name + "\" is sysprepped (generalized).\r\n\r\n" +
                    "If it goes onto a DIFFERENT PC than it came from and it is NOT generalized, it can cause duplicate-identity " +
                    "(SID), driver, activation and domain/Intune problems.\r\n\r\nContinue with the restore?",
                    "DriveCloner - Deployment check", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;

            if (si.Sysprepped)
                return MessageBox.Show(this,
                    "\"" + name + "\" is GENERALIZED (sysprepped).\r\n\r\n" + si.Summary + "\r\n\r\n" +
                    "It is safe to deploy to DIFFERENT hardware - the first boot runs Windows setup (OOBE) and re-detects the hardware.\r\n\r\n" +
                    "Restore it now?",
                    "DriveCloner - Ready to deploy", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes;

            return MessageBox.Show(this,
                "WARNING: \"" + name + "\" is NOT sysprepped - it is SPECIALIZED (tied to the PC it was captured from).\r\n\r\n" + si.Summary + "\r\n\r\n" +
                "Restoring it onto a DIFFERENT PC can cause:\r\n" +
                "   - duplicate SID / computer identity (breaks domain join, WSUS, Intune)\r\n" +
                "   - wrong or missing drivers (it keeps the original PC's drivers)\r\n" +
                "   - Windows re-activation prompts\r\n\r\n" +
                "It is best restored onto the SAME machine (or identical hardware). To deploy to many/different PCs, " +
                "use a GENERALIZED (sysprepped) image instead.\r\n\r\nRestore anyway?",
                "DriveCloner - NOT generalized", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
        }

        // Reads the deployment/sysprep state of a restore source (disk image or .wim). Returns null if it cannot be
        // determined. Reuses the same no-mount hive reader / throwaway-child attach used by the inspection button.
        private OfflineLogin.SysprepInfo ReadImageSysprep(Job job, string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            string tag = Guid.NewGuid().ToString("N").Substring(0, 8);
            job.Cancelable = false; job.ShowBytes = false;
            job.Begin("Checking deployment (sysprep) state of " + Path.GetFileName(path), 0);
            string dism = Path.Combine(Environment.SystemDirectory, "dism.exe");

            // ---- .wim: mount read-only and read its registry ----
            if (IsWimFile(path))
            {
                if (path.EndsWith(".swm", StringComparison.OrdinalIgnoreCase)) return null;
                // DISM WIM mount in WinPE fails with error 5 (access denied) when the mount folder is on the X: RAM drive
                // (and earlier also under X:\...\systemprofile). So try a real writable NTFS volume first - a short folder
                // at its root - and only fall back to X: as a last resort, moving on to the next candidate on any failure.
                string mnt = null;
                bool mounted = false;
                int rc = -1;
                StringBuilder o = new StringBuilder();
                try
                {
                    foreach (string root in WimMountRoots())
                    {
                        mnt = Path.Combine(root, @"DCMount\sp-wim-" + tag);
                        try { if (Directory.Exists(mnt)) Directory.Delete(mnt, true); } catch (Exception) { }
                        Directory.CreateDirectory(mnt);
                        job.Log("Mounting the image read-only to read its registry on " + root + " (nothing is changed)...");
                        o = new StringBuilder();
                        rc = Proc.Run(dism, "/Mount-Image /ImageFile:\"" + path + "\" /Index:1 /MountDir:\"" + mnt + "\" /ReadOnly", job, null, o);
                        if (rc == 0) { mounted = true; break; }
                        job.Log("  mount on " + root + " failed (DISM " + rc + "): " + Proc.Tail(o, 1));
                        try { if (Directory.Exists(mnt)) Directory.Delete(mnt, true); } catch (Exception) { }
                    }
                    if (!mounted)
                    {
                        job.Log("Could not mount the .wim to check it (DISM " + rc + "): " + Proc.Tail(o, 2));
                        // Fallback without mounting: the image's own description (inside every .wim). DriveCloner names
                        // images "<name>, generalized, <date>" when it captures a sysprepped Windows.
                        OfflineLogin.SysprepInfo hint = WimNameHint(path);
                        if (hint != null) job.Log("Deployment state from the image's description: " + hint.Summary.Replace("\r\n", "  "));
                        else job.Log("The image's description does not say either - skipping the sysprep check.");
                        return hint;
                    }
                    string sw = Path.Combine(mnt, @"Windows\System32\config\SOFTWARE");
                    string sy = Path.Combine(mnt, @"Windows\System32\config\SYSTEM");
                    bool tg = File.Exists(Path.Combine(mnt, @"Windows\System32\Sysprep\Sysprep_succeeded.tag"));
                    return OfflineLogin.ReadSysprep(job, File.Exists(sw) ? sw : null, File.Exists(sy) ? sy : null, tg);
                }
                catch (Exception ex) { job.Log("Sysprep check skipped: " + ex.Message.Split('\r')[0]); return null; }
                finally
                {
                    if (mounted) { try { Proc.Run(dism, "/Unmount-Image /MountDir:\"" + mnt + "\" /Discard", job, null, new StringBuilder()); } catch (Exception) { } }
                    try { if (mnt != null && Directory.Exists(mnt)) Directory.Delete(mnt, true); } catch (Exception) { }
                }
            }

            // ---- flat disk image (.vhd/.img/.raw/.dd): read hives directly, nothing mounted ----
            if (ext != ".vhdx" && ext != ".avhdx")
            {
                string outDir = Path.Combine(OpenedFolder, "sp-" + tag);
                try
                {
                    Directory.CreateDirectory(outDir);
                    job.Log("Reading the registry directly from the image (nothing is mounted)...");
                    string sam, sys, sw;
                    ImageHiveReader.ExtractHives(path, outDir, out sam, out sys, out sw, true);
                    return OfflineLogin.ReadSysprep(job, sw, sys, false);
                }
                catch (Exception ex) { job.Log("Sysprep check skipped: " + ex.Message.Split('\r')[0]); return null; }
                finally { try { if (Directory.Exists(outDir)) Directory.Delete(outDir, true); } catch (Exception) { } }
            }

            // ---- .vhdx/.avhdx: attach through a throwaway child and read from the mounted root ----
            string child = null, tempVhd = null, attachPath = null;
            bool inPlace = false;
            try { FileAttributes a = File.GetAttributes(path); inPlace = (a & (FileAttributes.SparseFile | FileAttributes.Compressed | FileAttributes.Encrypted)) == 0; }
            catch (Exception) { }
            try
            {
                if (inPlace)
                {
                    child = Path.Combine(OpenedFolder, "sp-" + tag + ".vhdx");
                    attachPath = child;
                    job.Log("Attaching the image through a throwaway child disk (the original is not changed)...");
                    DiskPart.AttachThroughChild(path, child);
                }
                else attachPath = CopyToPlainVhdAndAttach(job, path, ext, tag, out tempVhd);

                DiskInfo vd = null;
                for (int i = 0; i < 15 && vd == null; i++)
                {
                    Thread.Sleep(1000);
                    foreach (DiskInfo d in Inventory.List())
                        if (string.Equals(d.Location, attachPath, StringComparison.OrdinalIgnoreCase)) { vd = d; break; }
                }
                if (vd == null) { job.Log("The image did not show up as a drive - skipping the sysprep check."); return null; }
                if (vd.IsOffline) DiskPart.Online(vd.Number);

                string root = null;
                for (int i = 0; i < 8 && root == null; i++) { root = FindConfigRoot(vd.Number); if (root == null) Thread.Sleep(1000); }
                if (root == null) { job.Log("No readable Windows was found in the image - skipping the sysprep check."); return null; }
                string sw = Path.Combine(root, @"Windows\System32\config\SOFTWARE");
                string sy = Path.Combine(root, @"Windows\System32\config\SYSTEM");
                bool tg = File.Exists(Path.Combine(root, @"Windows\System32\Sysprep\Sysprep_succeeded.tag"));
                return OfflineLogin.ReadSysprep(job, File.Exists(sw) ? sw : null, File.Exists(sy) ? sy : null, tg);
            }
            catch (Exception ex) { job.Log("Sysprep check skipped: " + ex.Message.Split('\r')[0]); return null; }
            finally
            {
                if (attachPath != null && File.Exists(attachPath)) { try { DiskPart.Detach(attachPath); } catch (Exception) { } }
                if (child != null) { try { File.Delete(child); } catch (Exception) { } }
                if (tempVhd != null) { try { File.Delete(tempVhd); } catch (Exception) { } }
            }
        }

        // Volume roots to try as a DISM WIM read-only mount location, best first: a real fixed NTFS volume (most free
        // space), then a removable NTFS one, then the WinPE RAM drive (X:) as a last resort - that RAM drive is the one
        // that commonly refuses a WIM mount with error 5, which is why it is tried last rather than first.
        private static List<string> WimMountRoots()
        {
            List<string> roots = new List<string>();
            string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"X:\";
            foreach (DriveType want in new DriveType[] { DriveType.Fixed, DriveType.Removable })
            {
                List<DriveInfo> cands = new List<DriveInfo>();
                foreach (DriveInfo di in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!di.IsReady) continue;
                        if (string.Equals(di.Name, sysRoot, StringComparison.OrdinalIgnoreCase)) continue;
                        if (di.DriveType != want) continue;
                        if (!string.Equals(di.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)) continue;   // WIM mount needs NTFS
                        if (di.AvailableFreeSpace < 64L * 1024 * 1024) continue;                                    // room for mount metadata
                        cands.Add(di);
                    }
                    catch (Exception) { }
                }
                cands.Sort(delegate(DriveInfo a, DriveInfo b) { return b.AvailableFreeSpace.CompareTo(a.AvailableFreeSpace); });
                foreach (DriveInfo di in cands) if (!roots.Contains(di.Name)) roots.Add(di.Name);
            }
            if (!roots.Contains(sysRoot)) roots.Add(sysRoot);   // last resort: the WinPE RAM drive
            return roots;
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
            if (Provisioning.Current.Enabled)
                details += "\r\n\r\nDEPLOYMENT SETTINGS ARE ON: after the restore an answer file" +
                           (Provisioning.Current.DriverPack ? ", this PC model's driver pack" : "") + " and the first-boot tasks are added.";
            if (!DiskGate.Confirm(this, disk, "Disk " + disk.Number + " will be completely erased.", details, path)) return;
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
                // Full check of a .wim: re-read it and compare with the checksum stored when it was captured (or create
                // one now if it has none). Restores no longer do this every time - they only do a 1-second check.
                string wim = path;
                StartOp(delegate(Job j)
                {
                    j.Begin("Verifying " + Path.GetFileName(wim), 0);
                    string bad = ImageHash.FullVerify(j, wim);
                    if (bad != null) { j.Summary = "NOT OK - " + bad; j.SummaryIsWarning = true; }
                    else j.Summary = "VERIFIED - " + Path.GetFileName(wim) + " matches its checksum; it is intact.";
                });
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
            List<string> provisionProblems = new List<string>();
            job.Note("Source", wimPath + "  [image " + edition.Index + ": " + edition.Name + "]");
            job.Note("Target", "Disk " + dst.Number + " - " + dst.Name + " - SN " + dst.Serial + " - " + Util.Size(dst.Size));
            job.Note("Verify", "quick check (size vs. stored checksum + readable header); full checksum verify only if DISM fails - use \"Check this backup\" for a full check");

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
                    // answer file, first-boot tasks, provisioning package and the model's driver pack (only when switched on)
                    provisionProblems = Provisioning.Apply(job, win + ":\\", Provisioning.Current, wimPath);
                }
                try { DiskPart.RemoveLetter(sys); } catch (Exception) { }
            });

            StringBuilder sum = new StringBuilder();
            if (hasWindows)
            {
                sum.Append("\"" + edition.Name + "\" is now on disk " + dst.Number + " and the drive is bootable (" +
                    (firmware == "UEFI" ? "UEFI" : (firmware == "BIOS" ? "legacy BIOS" : "UEFI and legacy BIOS")) + ").");
            }
            else
            {
                sum.Append("\"" + edition.Name + "\" was unpacked onto disk " + dst.Number + " (as drive " + win + ":). " +
                    "It had no Windows folder, so no boot files were written.");
            }
            if (hasWindows && Provisioning.Current.Enabled)
            {
                if (provisionProblems.Count == 0) sum.Append("\r\n\r\nDeployment settings were applied (answer file, first-boot tasks" +
                                                             (Provisioning.Current.DriverPack ? ", driver pack if one matched" : "") + ").");
                else
                {
                    sum.Append("\r\n\r\nDEPLOYMENT SETTINGS - please check:");
                    foreach (string p in provisionProblems) sum.Append("\r\n  - ").Append(p);
                    job.SummaryIsWarning = true;
                }
            }
            job.Summary = sum.ToString();
        }

        private static void CaptureWimWork(Job job, VolumeItem volume, string wimPath, string name, bool smallest)
        {
            CaptureWimWork(job, volume, wimPath, name, smallest, false);
        }

        private static void CaptureWimWork(Job job, VolumeItem volume, string wimPath, string name, bool smallest, bool append)
        {
            append = append && File.Exists(wimPath);
            job.Log((append ? "Adding " : "Saving ") + volume.Root + (append ? " as a new image to " : " into ") + wimPath + "...");
            if (append)
            {
                // An append never deletes the existing file - if it fails, the earlier images are still there.
                long before = new FileInfo(wimPath).Length;
                Wim.Append(job, volume.Root, wimPath, name);
                job.Log("Added as a new image; the file grew by " + Util.Size(Math.Max(0, new FileInfo(wimPath).Length - before)) + ".");
            }
            else
            {
                bool complete = false;
                try
                {
                    if (File.Exists(wimPath)) File.Delete(wimPath);
                    Wim.Capture(job, volume.Root, wimPath, name, smallest, false);   // sidecar handled after, so Cancel can't delete the .wim
                    complete = true;
                }
                finally
                {
                    if (!complete)
                    {
                        try { File.Delete(wimPath); } catch (Exception) { }
                    }
                }
                // The .wim is complete and safe now. Offer the optional checksum (skip/cancel cannot delete the image).
                MaybeWriteChecksum(job, wimPath);
            }
            string folder = Path.GetDirectoryName(wimPath);
            bool kit = RestoreKit.Write(folder);
            StringBuilder sum = new StringBuilder(volume.Root + (append ? " was added as a new image to\r\n" : " was saved to\r\n") + wimPath +
                                                  "  (" + Util.Size(new FileInfo(wimPath).Length) + ")");
            if (append) sum.Append("\r\n\r\nWhen restoring, pick the image by its name/date in the \"Edition\" list.");
            sum.Append("\r\n\r\nTo put it onto a drive: the \"Restore a backup\" tab here.");
            if (kit)
                sum.Append("\r\n\r\nTo restore it from the boot menu on any PC: start that PC from your boot USB, open a command window " +
                           "(Ctrl+Alt+F2 in Rescuezilla) and run " + RestoreKit.ScriptName + " from the same folder. See \"" +
                           RestoreKit.ReadmeName + "\" there.");
            job.Summary = sum.ToString();
        }

        // ---------------------------------------------------------------- Ventoy / boot USB

        private void StartVentoyInstall()
        {
            DiskInfo dst = cbVt.SelectedItem as DiskInfo;
            if (dst == null) { Info("Pick the drive to set up first."); return; }
            if (dst.HostsWindows) { Info("That is the drive Windows is running from - it cannot be used."); return; }
            if (dst.Size < 256L * 1024 * 1024) { Info("That drive is too small for Ventoy."); return; }

            long reserveMb = 0;
            if (chkImagesPart.Checked)
            {
                long keepBytes = (long)nudIsoGb.Value * 1024L * 1024 * 1024;
                long imagesBytes = dst.Size - keepBytes - 256L * 1024 * 1024;
                if (imagesBytes < 4L * 1024 * 1024 * 1024)
                {
                    Info("With " + nudIsoGb.Value + " GB kept for boot ISO files, less than 4 GB would be left for the IMAGES partition. " +
                         "Lower the ISO space or untick the IMAGES partition.");
                    return;
                }
                reserveMb = imagesBytes / (1024L * 1024);
            }

            string details =
                "DRIVE:  " + dst + "\r\n\r\n" +
                "Everything on this drive will be permanently erased. Ventoy will be installed so a PC can boot from it and " +
                "pick from any ISO files you copy onto it." +
                (reserveMb > 0
                    ? "\r\n\r\nThe drive will be split into two partitions: a " + nudIsoGb.Value + " GB \"Ventoy\" partition for boot " +
                      "ISO files, and an NTFS \"IMAGES\" partition (" + Util.Size(reserveMb * 1024L * 1024) + ") for backups."
                    : "");
            if (!DiskGate.Confirm(this, dst, "Disk " + dst.Number + " will be completely erased.", details, null)) return;

            bool gpt = chkGpt.Checked;
            bool sb = chkSecureBoot.Checked;
            StartOp(delegate(Job j) { VentoyWork(j, dst, gpt, sb, reserveMb); });
        }

        private static void VentoyWork(Job job, DiskInfo dst, bool gpt, bool secureBoot, long reserveMb)
        {
            job.Begin("Checking the drive", 0);
            CheckUnchanged(dst, "target");

            string exe = Ventoy.Ensure(job);
            job.ThrowIfCancelled();

            job.Log("Installing Ventoy onto disk " + dst.Number + "...");
            job.DestinationErased = true;
            Ventoy.Install(job, exe, dst.Number, gpt, secureBoot, reserveMb);

            job.Begin("Waiting for Windows to mount the drive", 0);
            string root = Ventoy.WaitForLabelled(dst.Number, "Ventoy");

            string imagesRoot = null;
            if (reserveMb > 0)
            {
                job.Begin("Creating the IMAGES partition", 0);
                job.Log("Creating and formatting the IMAGES partition...");
                try
                {
                    DiskPart.CreateImagesPartition(dst.Number);
                    imagesRoot = Ventoy.WaitForLabelled(dst.Number, "IMAGES");
                }
                catch (Exception ex)
                {
                    job.Log("Could not create the IMAGES partition: " + ex.Message.Split('\r')[0]);
                }
            }

            StringBuilder sum = new StringBuilder();
            sum.Append("Ventoy is installed on disk ").Append(dst.Number).Append(".");
            if (root != null)
            {
                sum.Append("\r\n\r\nIts boot partition is mounted as ").Append(root)
                   .Append(". Copy your ISO files there (or use \"2. Add ISO / WIM files...\").");
            }
            if (reserveMb > 0)
            {
                if (imagesRoot != null)
                    sum.Append("\r\n\r\nThe IMAGES partition is mounted as ").Append(imagesRoot).Append(" - save backups there.");
                else
                    sum.Append("\r\n\r\nThe IMAGES partition could not be created automatically; open Disk Management and format the unallocated space on disk ")
                       .Append(dst.Number).Append(" as NTFS.");
            }
            sum.Append("\r\n\r\nPress \"3. Add backup / restore tool (Rescuezilla)\" next so the boot menu can also back up, restore and clone drives on any PC.");
            job.Summary = sum.ToString();
        }

        private void StartAddRescue()
        {
            string root = VentoyRoot();
            if (root == null)
            {
                Info("No Ventoy drive was found. Plug it in, or run \"1. Set up the drive\" first.");
                return;
            }
            string existing = RescueTool.FindExisting(root);
            if (existing != null)
            {
                if (MessageBox.Show(this, Path.GetFileName(existing) + " is already on " + root + ". Download the latest Rescuezilla anyway?",
                    "DriveCloner", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            }
            StartOp(delegate(Job j)
            {
                string path = RescueTool.Download(j, root);
                if (existing != null && !string.Equals(existing, path, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(existing); } catch (Exception) { }
                }
                j.Summary = Path.GetFileName(path) + " is now on " + root + ".\r\n\r\n" +
                    "Boot any PC from this USB drive and pick Rescuezilla from the menu to back up, restore or clone its drives.";
            });
        }

        private void UseLocalVentoyZip()
        {
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Select the Ventoy Windows zip file";
                dlg.Filter = "Ventoy zip (ventoy-*-windows.zip)|ventoy-*-windows.zip|Zip files (*.zip)|*.zip";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    Cursor = Cursors.WaitCursor;
                    string exe = Ventoy.Unpack(dlg.FileName);
                    AppendLog("Unpacked Ventoy from " + dlg.FileName + " to " + Path.GetDirectoryName(exe));
                    Info("Ventoy is ready. Now press \"1. Set up the drive (erases it)\".");
                }
                catch (Exception ex)
                {
                    Info("Could not use that zip file:\r\n\r\n" + ex.Message);
                }
                finally
                {
                    Cursor = Cursors.Default;
                }
            }
        }

        private string VentoyRoot()
        {
            DiskInfo picked = cbVt.SelectedItem as DiskInfo;
            if (picked != null)
            {
                string r = Ventoy.FindDataDrive(picked.Number);
                if (r != null) return r;
            }
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.IsReady && string.Equals(d.VolumeLabel, "Ventoy", StringComparison.OrdinalIgnoreCase))
                        return d.Name;
                }
                catch (Exception) { }
            }
            return null;
        }

        private string ImagesRoot()
        {
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.IsReady && string.Equals(d.VolumeLabel, "IMAGES", StringComparison.OrdinalIgnoreCase))
                        return d.Name;
                }
                catch (Exception) { }
            }
            return null;
        }

        private static bool HasLetter(DiskInfo d, char letter)
        {
            foreach (PartInfo p in d.Parts)
                if (p.Letter == letter) return true;
            return false;
        }

        private static char RootLetter(string path)
        {
            string root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':') return '\0';
            return char.ToUpperInvariant(root[0]);
        }

        private void StartSaveImage(DiskInfo src, string path, bool verify, bool skipBad)
        {
            char letter = RootLetter(path);
            if (letter != '\0' && HasLetter(src, letter))
            {
                Info("The backup cannot be saved onto the drive that is being backed up. Choose a place on another drive.");
                return;
            }
            if (!EnsureFolder(path)) return;
            if (letter != '\0')
            {
                try
                {
                    DriveInfo di = new DriveInfo(letter + ":\\");
                    if (string.Equals(di.DriveFormat, "FAT32", StringComparison.OrdinalIgnoreCase) && src.Size > 4294967296L)
                    {
                        Info("Drive " + letter + ": is formatted FAT32, which cannot hold a file bigger than 4 GB. Save the image to an NTFS or exFAT drive.");
                        return;
                    }
                    long free = di.AvailableFreeSpace;
                    if (free < src.Size)
                    {
                        if (MessageBox.Show(this, "Drive " + letter + ": has " + Util.Size(free) + " free, which is smaller than the whole drive (" +
                            Util.Size(src.Size) + "). Empty space is not written, so the file can be smaller, but it may run out of room. Try anyway?",
                            "DriveCloner", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                    }
                }
                catch (Exception) { }
            }
            if (File.Exists(path))
            {
                if (MessageBox.Show(this, Path.GetFileName(path) + " already exists and will be replaced.", "DriveCloner",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            }
            StartOp(delegate(Job j) { SaveImageWork(j, src, path, verify, skipBad); });
        }

        private void StartRestoreImage(DiskInfo dst, string path, bool verify)
        {
            long length = BackupDataLength(path);
            if (Vhd.IsVhdName(path) && length < 0)
            {
                Info("This .vhd is not a fixed-size virtual disk (such as the ones DriveCloner makes), or it is open in another program.");
                return;
            }
            if (!Vhd.IsVhdName(path) && (length <= 0 || length % 512 != 0))
            {
                Info("This file does not look like a whole-drive image (its size is not a whole number of 512-byte sectors).");
                return;
            }
            if (dst.HostsWindows) { Info("That is the drive Windows is running from - it cannot be used."); return; }
            if (dst.Size < length)
            {
                Info("The drive (" + Util.Size(dst.Size) + ") is smaller than the image (" + Util.Size(length) +
                     "). Restore onto a drive at least as big.");
                return;
            }
            if (dst.SectorSize > 512 && length % dst.SectorSize != 0)
            {
                Info("This image does not fit the " + dst.SectorSize + "-byte sectors of the destination drive.");
                return;
            }
            char letter = RootLetter(path);
            if (letter != '\0' && HasLetter(dst, letter))
            {
                Info("The image file is stored on the drive you are about to erase. Pick a different drive, or move the image file first.");
                return;
            }

            string details =
                "IMAGE:  " + path + "  (" + Util.Size(length) + ")\r\n\r\n" +
                "TO:        " + dst + "\r\n\r\n" +
                "Everything on the TO drive will be permanently erased and replaced by the contents of the image.";
            if (!DiskGate.Confirm(this, dst, "Disk " + dst.Number + " will be completely erased.", details, path)) return;
            StartOp(delegate(Job j)
            {
                j.Note("Source", path);
                j.Note("Target", "Disk " + dst.Number + " - " + dst.Name + " - SN " + dst.Serial + " - " + Util.Size(dst.Size));
                RestoreImageWork(j, path, dst, verify);
            });
        }

        private void StartAddImages()
        {
            string root = VentoyRoot();
            if (root == null)
            {
                Info("No Ventoy drive was found. Plug it in, or run \"1. Set up the drive\" first.");
                return;
            }

            string[] files;
            using (OpenFileDialog dlg = Dlg.Open())
            {
                dlg.Title = "Select ISO or WIM files to put on the boot drive";
                dlg.Filter = "Boot images (*.iso;*.wim;*.img;*.vhd;*.vhdx)|*.iso;*.wim;*.img;*.vhd;*.vhdx|All files (*.*)|*.*";
                dlg.Multiselect = true;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                files = dlg.FileNames;
            }

            long total = 0;
            bool hasWim = false;
            foreach (string f in files)
            {
                total += new FileInfo(f).Length;
                if (string.Equals(Path.GetExtension(f), ".wim", StringComparison.OrdinalIgnoreCase)) hasWim = true;
            }
            long free = new DriveInfo(root).AvailableFreeSpace;
            if (total > free)
            {
                Info("Those files need " + Util.Size(total) + " but " + root + " only has " + Util.Size(free) + " free.");
                return;
            }

            StartOp(delegate(Job j) { CopyImagesWork(j, files, root, total, hasWim); });
        }

        private static void CopyImagesWork(Job job, string[] files, string root, long total, bool hasWim)
        {
            string pluginNote = hasWim ? Ventoy.EnsureWimPlugin(job, root) : null;

            job.Begin("Copying image files to " + root, total);
            byte[] buffer = new byte[CopyEngine.Chunk];
            foreach (string src in files)
            {
                job.ThrowIfCancelled();
                string dst = Path.Combine(root, Path.GetFileName(src));
                job.Log("Copying " + Path.GetFileName(src) + " (" + Util.Size(new FileInfo(src).Length) + ") to " + dst);
                using (FileStream input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan))
                using (FileStream output = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    int got;
                    while ((got = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        job.ThrowIfCancelled();
                        output.Write(buffer, 0, got);
                        job.Add(got);
                    }
                    output.Flush(true);
                }
            }
            StringBuilder sum = new StringBuilder("Copied " + files.Length + " file(s) to " + root + ".\r\n\r\n" +
                "Restart a PC and choose this drive in its boot menu (usually F12, F11, F8 or Esc at power-on) to start from them.");
            if (pluginNote != null)
            {
                job.SummaryIsWarning = true;
                sum.Append("\r\n\r\n").Append(pluginNote);
            }
            job.Summary = sum.ToString();
        }

        // ---------------------------------------------------------------- runner and progress

        // Optional callback run on the UI thread after an operation finishes successfully (e.g. refresh a list).
        private Action jobDone;

        private void StartOp(Action<Job> work)
        {
            StartOp(work, null);
        }

        private void StartOp(Action<Job> work, Action onSuccessUi)
        {
            if (job != null) return;
            if (openedChild != null || openedMount != null)
            {
                Info("A backup is currently open to copy files out. Press \"Close opened backup\" first.");
                return;
            }
            jobDone = onSuccessUi;
            Job current = new Job();
            // Let the background job pop a blocking OK/Cancel box on the UI thread (used e.g. for the optional checksum).
            current.AskYesNo = delegate(string title, string text)
            {
                try
                {
                    return (bool)this.Invoke(new Func<bool>(delegate
                    {
                        return MessageBox.Show(this, text, title, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;
                    }));
                }
                catch (Exception) { return true; }   // if the UI can't be reached, don't block the pipeline
            };
            job = current;
            lastPhase = "";
            lastDone = 0;
            lastSample = DateTime.UtcNow;
            speed = 0;

            SetBusy(true);
            bar.Style = ProgressBarStyle.Marquee;
            lblStatus.Text = "Starting...";
            Taskbar.State(this, Taskbar.Busy);
            timer.Start();

            Thread t = new Thread(delegate()
            {
                Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED);
                try
                {
                    work(current);
                }
                catch (OperationCanceledException)
                {
                    current.Cancelled = true;
                    current.Log("Cancelled.");
                }
                catch (Exception ex)
                {
                    current.Error = ex.Message;
                    current.Log("ERROR: " + ex.Message);
                }
                finally
                {
                    Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
                    current.Finished = true;
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void OnTick()
        {
            Job current = job;
            if (current == null) return;

            string line;
            while (current.TryTakeLog(out line))
                AppendLog(line);
            while (current.TryTakeUiLog(out line))
                AppendLogUiOnly(line);

            btnCancel.Enabled = current.Cancelable && !current.CancelRequested && !current.Finished;

            if (current.Finished)
            {
                timer.Stop();
                job = null;
                SetBusy(false);
                bar.Style = ProgressBarStyle.Blocks;

                // A per-operation success callback (e.g. refresh the account list). Taken once, run only on success.
                Action onSuccessCb = jobDone;
                jobDone = null;

                // Every finished operation leaves a report (what / when / source / target / result / log) in <AppDir>\reports.
                string reportFile = JobReport.Write(current, RedactSecrets);
                if (reportFile != null) AppendLog("Job report saved: " + reportFile);

                if (current.Error != null)
                {
                    bar.Value = 0;
                    Text = Title;
                    Taskbar.State(this, Taskbar.Error);
                    Taskbar.Value(this, 1, 1);
                    Taskbar.Flash(this);
                    lblStatus.Text = "Stopped because of an error.";
                    MessageBox.Show(this, current.Error, "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    Taskbar.State(this, Taskbar.None);
                    RefreshDisks(true);
                }
                else if (current.Cancelled)
                {
                    bar.Value = 0;
                    Text = Title;
                    Taskbar.State(this, Taskbar.None);
                    lblStatus.Text = "Cancelled.";
                    RefreshDisks(true);
                }
                else
                {
                    bar.Value = bar.Maximum;
                    Text = Title;
                    Taskbar.State(this, Taskbar.Normal);
                    Taskbar.Value(this, 1, 1);
                    Taskbar.Flash(this);
                    lblStatus.Text = "Done.";
                    if (current.Opened != null)
                    {
                        if (current.OpenedIsWim) openedMount = current.Opened;
                        else openedChild = current.Opened;
                        btnRsOpen.Text = "Close opened backup";
                    }
                    if (chkShutdown.Checked)
                    {
                        ShutDown();
                        return;
                    }
                    if (current.Summary != null)
                        MessageBox.Show(this, current.Summary, "DriveCloner", MessageBoxButtons.OK,
                            current.SummaryIsWarning ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
                    if (current.OpenPath != null)
                    {
                        try { Process.Start("explorer.exe", "\"" + current.OpenPath + "\""); } catch (Exception) { }
                    }
                    Taskbar.State(this, Taskbar.None);
                    RefreshDisks(true);
                    UpdateRecoveryDriveStatus();
                    if (onSuccessCb != null) { try { onSuccessCb(); } catch (Exception) { } }
                }
                return;
            }

            long total = current.Total;
            long done = current.Done;
            string phase = current.Phase;

            if (phase != lastPhase)
            {
                lastPhase = phase;
                lastDone = done;
                lastSample = DateTime.UtcNow;
                speed = 0;
            }

            if (total <= 0)
            {
                bar.Style = ProgressBarStyle.Marquee;
                Text = phase + " - " + Title;
                Taskbar.State(this, Taskbar.Busy);
                lblStatus.Text = current.CancelRequested ? "Cancelling..." : phase + "...";
                return;
            }

            bar.Style = ProgressBarStyle.Blocks;
            int permille = (int)Math.Max(0, Math.Min(1000, done * 1000L / total));
            bar.Value = permille;
            Text = (permille / 10).ToString(CultureInfo.InvariantCulture) + "% - " + phase + " - " + Title;
            Taskbar.State(this, Taskbar.Normal);
            Taskbar.Value(this, done, total);

            DateTime now = DateTime.UtcNow;
            double dt = (now - lastSample).TotalSeconds;
            if (dt >= 1.5 && done >= lastDone)
            {
                double instant = (done - lastDone) / dt;
                speed = speed <= 0 ? instant : speed * 0.7 + instant * 0.3;
                lastDone = done;
                lastSample = now;
            }

            StringBuilder status = new StringBuilder();
            status.Append(phase).Append(": ");
            if (current.ShowBytes)
                status.Append(Util.Size(done)).Append(" of ").Append(Util.Size(total));
            status.Append(" (").Append((permille / 10.0).ToString("0.0", CultureInfo.InvariantCulture)).Append("%)");
            if (current.ShowBytes && speed > 0 && done < total)
            {
                status.Append("  -  ").Append(Util.Size((long)speed)).Append("/s");
                string eta = Util.Duration((total - done) / speed);
                if (eta.Length > 0) status.Append(", about ").Append(eta).Append(" left");
            }
            if (current.CancelRequested) status.Append("  -  cancelling...");
            lblStatus.Text = status.ToString();
        }

        private void SetBusy(bool busy)
        {
            foreach (TabPage p in tabs.TabPages) p.Enabled = !busy;
            btnCancel.Enabled = busy;
        }

        // Restarts or powers off the machine. WinPE has no shutdown.exe - it uses wpeutil.
        private static void PowerAction(bool restart, int delaySeconds)
        {
            ProcessStartInfo psi;
            if (WinPeBuilder.IsWinPe())
                psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wpeutil.exe"), restart ? "reboot" : "shutdown");
            else
                psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
                    (restart ? "/r" : "/s") + " /t " + delaySeconds + " /c \"DriveCloner\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            Process.Start(psi);
        }

        private void RestartNow()
        {
            bool busy = job != null && !job.Finished;
            string msg = busy
                ? "An operation is STILL RUNNING.\r\n\r\nRestarting now will interrupt it - a disk being written or restored can be left half-done and unbootable.\r\n\r\nRestart anyway?"
                : "Restart this PC now?" +
                  (WinPeBuilder.IsWinPe() ? "\r\n\r\nIf you just restored Windows and want to boot it, remove the USB stick (or pick the internal disk in the boot menu)." : "");
            if (MessageBox.Show(this, msg, "DriveCloner - Restart", MessageBoxButtons.YesNo,
                    busy ? MessageBoxIcon.Warning : MessageBoxIcon.Question,
                    busy ? MessageBoxDefaultButton.Button2 : MessageBoxDefaultButton.Button1) != DialogResult.Yes) return;
            AppendLog("Restarting the PC...");
            try { PowerAction(true, 0); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "The PC could not be restarted automatically:\r\n\r\n" + ex.Message +
                    (WinPeBuilder.IsWinPe() ? "\r\n\r\nClose DriveCloner and type:  wpeutil reboot" : ""),
                    "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ShutDown()
        {
            AppendLog("Shutting down as requested...");
            try
            {
                PowerAction(false, 10);
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "The operation finished, but Windows could not be shut down automatically:\r\n\r\n" + ex.Message,
                    "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void AppendLog(string line)
        {
            string stamp = DateTime.Now.ToString("HH:mm:ss  ", CultureInfo.InvariantCulture);
            txtLog.AppendText(stamp + line + "\r\n");
            // Keep credential hashes out of the on-disk log (they still show on screen and in the .pwdump).
            try { File.AppendAllText(LogPath, stamp + RedactSecrets(line) + "\r\n", Encoding.UTF8); } catch (Exception) { }
        }

        // UI-only line (recovered plaintext passwords) - shown on screen, never written to disk.
        private void AppendLogUiOnly(string line)
        {
            txtLog.AppendText(DateTime.Now.ToString("HH:mm:ss  ", CultureInfo.InvariantCulture) + line + "\r\n");
        }

        private static string RedactSecrets(string line)
        {
            return Regex.Replace(line, "[0-9a-fA-F]{32}", "<hash redacted>");
        }

        private void Info(string message)
        {
            MessageBox.Show(this, message, "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    // ------------------------------------------------------------------------------------
    //  Entry point
    // ------------------------------------------------------------------------------------
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        private static bool IsAdmin()
        {
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch (Exception) { return false; }
        }

        private static void RelaunchAsAdmin()
        {
            ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath);
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            Process.Start(psi);
        }

        [STAThread]
        private static int Main(string[] args)
        {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                try { SetProcessDPIAware(); } catch (Exception) { }
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // .NET Framework 4.x defaults to old TLS/SSL that Microsoft's download servers reject. Enable TLS 1.2/1.3
            // globally so the ADK, Ventoy and Rescuezilla downloads can build a secure channel.
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072 | (SecurityProtocolType)12288; } catch (Exception) { }
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch (Exception) { }

            if (!IsAdmin())
            {
                try
                {
                    RelaunchAsAdmin();
                    return 0;
                }
                catch (Win32Exception)
                {
                    MessageBox.Show("DriveCloner needs administrator rights so it can read and write drives directly.",
                        "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return 1;
                }
            }

            Application.Run(new MainForm());
            return 0;
        }
    }
}
