using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace DriveCloner
{
// =====================================================================================
//  IMAGING HELPERS  (C# 5 / .NET Framework 4.x, BCL only, x64 and x86 safe)
// =====================================================================================
//  The "using" lines below must be merged into the using block of the file / namespace
//  this is pasted into.
//
//  WHAT EACH CLASS IS FOR
//  ----------------------
//  ImageHash        SHA-256 of a .wim plus a "<wim>.sha256" sidecar. QuickCheck = 1-2 s
//                   pre-restore sanity test (replaces DISM /CheckIntegrity).
//                   FullVerify = re-hash and compare.
//  PowerPlan        Switches WinPE to the "High performance" power scheme (WinPE boots in
//                   Balanced, which throttles CPU and USB) and restores it afterwards.
//  UsbSpeed         3-second unbuffered read probe of the image file; warns when the
//                   stick sits on a USB 2 port / hub.
//  CaptureTuning    WimScript.ini (exclusion list) for DISM /Capture-Image, compression
//                   choice, and the component-store cleanup command.
//  IoProgress       Makes DISM's silent phases visible (process read-byte counter), then
//                   switches to DISM's own "NN.N%" output. Runs dism.exe itself.
//  UsedBlocksImager Disk -> dynamic VHDX and VHDX -> disk, copying only NTFS-allocated
//                   clusters (non-NTFS / BitLocker partitions are copied in full).
//  ImgNative, IoReadWatcher, DismOutputPump, ExtentCopier, RunList, ImgDiskInfo,
//  DiskPartInfo, VolExtent, CopyExtent, PendingWrite: internal plumbing.
//
//  INTEGRATION - where each piece is called
//  ----------------------------------------
//  A) After a WIM capture finishes successfully (DISM exit code 0):
//         ImageHash.HashAndWriteSidecar(job, wimPath);
//     (= ComputeSha256 + WriteSidecar; logs instead of throwing, except for Cancel.)
//
//  B) Before a WIM restore:
//         double mbps = UsbSpeed.MeasureReadMBps(wimPath, 256);
//         string warn = UsbSpeed.SlowPortWarning(mbps);
//         if (warn != null) job.Log(warn);              // or show a dialog
//         string oldPlan = PowerPlan.SetHighPerformance(job);   // no-op outside WinPE
//         try {
//             string bad = ImageHash.QuickCheck(job, wimPath);
//             if (bad != null) { /* show 'bad', abort */ }
//             // run DISM /Apply-Image WITHOUT /CheckIntegrity:
//             int rc = IoProgress.RunDismWithReadProgress(job,
//                 "/English /Apply-Image /ImageFile:\"" + wim + "\" /Index:" + n +
//                 " /ApplyDir:" + root, "Preparing image ...", 0, output);
//             if (rc != 0) { /* offer: ImageHash.FullVerify(job, wimPath) */ }
//         } finally { PowerPlan.Restore(job, oldPlan); }
//
//  C) "Verify image" button:
//         string bad = ImageHash.FullVerify(job, wimPath);   // null = OK
//
//  D) Capture:
//         string ini  = CaptureTuning.WriteWimScript(tempFolder);
//         string comp = CaptureTuning.ChooseCompression(destinationMBps, userWantsSmallest);
//         int rc = IoProgress.RunDismWithReadProgress(job,
//             "/English /Capture-Image /ImageFile:\"" + wim + "\" /CaptureDir:" + root +
//             " /Name:\"" + name + "\" /Compress:" + comp + " /ConfigFile:\"" + ini + "\"",
//             "Scanning files ...", 0, output);
//         then step A.
//     Before capturing a reference machine, run (inside that Windows, elevated):
//         CaptureTuning.CleanupCommandForOnlineSystem()
//
//  E) Full-disk backup / restore:
//         UsedBlocksImager.BackupDiskToVhdx(job, diskNumber, vhdxPath);
//         UsedBlocksImager.RestoreVhdxToDisk(job, vhdxPath, targetDiskNumber);
//     Both throw on failure (IOException with a readable message) and
//     OperationCanceledException on Cancel. RestoreVhdxToDisk ERASES the target disk -
//     the caller must have asked for confirmation first.
// =====================================================================================

using Microsoft.Win32.SafeHandles;

// -------------------------------------------------------------------------------------
//  Shared P/Invoke declarations and small unmanaged helpers.
//  IOCTL output buffers are read with Marshal.ReadInt32/64 at documented offsets instead
//  of marshalled structs, so there is no struct-packing risk; the offsets used are
//  identical on x86 and x64.
// -------------------------------------------------------------------------------------
internal static class ImgNative
{
    public const uint GENERIC_READ = 0x80000000;
    public const uint GENERIC_WRITE = 0x40000000;
    public const uint FILE_SHARE_READ = 0x1;
    public const uint FILE_SHARE_WRITE = 0x2;
    public const uint FILE_SHARE_DELETE = 0x4;
    public const uint OPEN_EXISTING = 3;
    public const uint FILE_FLAG_WRITE_THROUGH = 0x80000000;
    public const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
    public const uint FILE_FLAG_SEQUENTIAL_SCAN = 0x08000000;

    public const int ERROR_INSUFFICIENT_BUFFER = 122;
    public const int ERROR_MORE_DATA = 234;

    public const uint IOCTL_DISK_GET_DRIVE_GEOMETRY_EX = 0x000700A0;
    public const uint IOCTL_DISK_GET_DRIVE_LAYOUT_EX = 0x00070050;
    public const uint IOCTL_DISK_DELETE_DRIVE_LAYOUT = 0x0007C100;
    public const uint IOCTL_DISK_UPDATE_PROPERTIES = 0x00070140;
    public const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;
    public const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
    public const uint IOCTL_STORAGE_MANAGE_DATA_SET_ATTRIBUTES = 0x002D9404;
    public const uint FSCTL_LOCK_VOLUME = 0x00090018;
    public const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;
    public const uint FSCTL_GET_NTFS_VOLUME_DATA = 0x00090064;
    public const uint FSCTL_GET_VOLUME_BITMAP = 0x0009006F;

    public static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential)]
    public struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    // ULONG DeviceId + GUID VendorId = 20 bytes, 4-byte alignment (matches the native layout).
    [StructLayout(LayoutKind.Sequential)]
    public struct VIRTUAL_STORAGE_TYPE
    {
        public int DeviceId;
        public Guid VendorId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ReadFile(SafeFileHandle handle, IntPtr buffer, uint bytesToRead,
        out uint bytesRead, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WriteFile(SafeFileHandle handle, IntPtr buffer, uint bytesToWrite,
        out uint bytesWritten, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetFilePointerEx(SafeFileHandle handle, long distance, out long newPosition, uint moveMethod);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FlushFileBuffers(SafeFileHandle handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeviceIoControl(SafeFileHandle handle, uint ioControlCode, IntPtr inBuffer, uint inSize,
        IntPtr outBuffer, uint outSize, out uint bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool VirtualFree(IntPtr address, UIntPtr size, uint freeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessIoCounters(IntPtr processHandle, out IO_COUNTERS counters);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr FindFirstVolume([Out] StringBuilder volumeName, uint bufferLength);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FindNextVolume(IntPtr findHandle, [Out] StringBuilder volumeName, uint bufferLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FindVolumeClose(IntPtr findHandle);

    // ---- VirtDisk.dll (all functions return a Win32 error code, 0 = success) ----

    [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
    public static extern int CreateVirtualDisk(ref VIRTUAL_STORAGE_TYPE storageType, string path, int accessMask,
        IntPtr securityDescriptor, int flags, int providerSpecificFlags, IntPtr parameters, IntPtr overlapped, out IntPtr handle);

    [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
    public static extern int OpenVirtualDisk(ref VIRTUAL_STORAGE_TYPE storageType, string path, int accessMask,
        int flags, IntPtr parameters, out IntPtr handle);

    [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
    public static extern int AttachVirtualDisk(IntPtr handle, IntPtr securityDescriptor, int flags,
        int providerSpecificFlags, IntPtr parameters, IntPtr overlapped);

    [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
    public static extern int DetachVirtualDisk(IntPtr handle, int flags, int providerSpecificFlags);

    [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
    public static extern int GetVirtualDiskPhysicalPath(IntPtr handle, ref int diskPathSizeInBytes, [Out] StringBuilder diskPath);

    // ---- helpers ----

    public static IOException Error(string what, int win32Error)
    {
        string msg;
        try { msg = new Win32Exception(win32Error).Message; }
        catch (Exception) { msg = "unknown error"; }
        return new IOException(what + ": " + msg + " (error " + win32Error.ToString(CultureInfo.InvariantCulture) + ")");
    }

    /// <summary>Zero-filled HGlobal block for small IOCTL structures. Free with Marshal.FreeHGlobal.</summary>
    public static IntPtr AllocZeroed(int size)
    {
        IntPtr p = Marshal.AllocHGlobal(size);
        for (int i = 0; i < size; i++) Marshal.WriteByte(p, i, 0);
        return p;
    }

    /// <summary>Page-aligned buffer (VirtualAlloc) as required by FILE_FLAG_NO_BUFFERING. Free with FreeAligned.</summary>
    public static IntPtr AllocAligned(int size)
    {
        // MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE
        IntPtr p = VirtualAlloc(IntPtr.Zero, new UIntPtr((uint)size), 0x3000, 0x04);
        if (p == IntPtr.Zero) throw new OutOfMemoryException("Could not allocate an I/O buffer of " + size + " bytes.");
        return p;
    }

    public static void FreeAligned(IntPtr p)
    {
        if (p != IntPtr.Zero) VirtualFree(p, UIntPtr.Zero, 0x8000); // MEM_RELEASE
    }

    /// <summary>DeviceIoControl wrapper that captures the error code immediately.</summary>
    public static bool Ioctl(SafeFileHandle h, uint code, IntPtr inBuf, int inLen, IntPtr outBuf, int outLen,
        out int returned, out int error)
    {
        uint ret;
        bool ok = DeviceIoControl(h, code, inBuf, (uint)inLen, outBuf, (uint)outLen, out ret, IntPtr.Zero);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        returned = (int)ret;
        return ok;
    }

    /// <summary>Reads exactly 'length' bytes at 'offset'. Offset and length must be sector multiples for unbuffered handles.</summary>
    public static void ReadExact(SafeFileHandle h, long offset, IntPtr buffer, int length)
    {
        long newPos;
        if (!SetFilePointerEx(h, offset, out newPos, 0))
            throw Error("Seek to offset " + offset.ToString(CultureInfo.InvariantCulture) + " failed", Marshal.GetLastWin32Error());
        int done = 0;
        while (done < length)
        {
            uint got;
            if (!ReadFile(h, IntPtr.Add(buffer, done), (uint)(length - done), out got, IntPtr.Zero))
                throw Error("Read error at offset " + (offset + done).ToString(CultureInfo.InvariantCulture), Marshal.GetLastWin32Error());
            if (got == 0)
                throw new IOException("Unexpected end of device at offset " + (offset + done).ToString(CultureInfo.InvariantCulture) + ".");
            done += (int)got;
        }
    }

    /// <summary>Writes exactly 'length' bytes at 'offset'.</summary>
    public static void WriteExact(SafeFileHandle h, long offset, IntPtr buffer, int length)
    {
        long newPos;
        if (!SetFilePointerEx(h, offset, out newPos, 0))
            throw Error("Seek to offset " + offset.ToString(CultureInfo.InvariantCulture) + " failed", Marshal.GetLastWin32Error());
        int done = 0;
        while (done < length)
        {
            uint put;
            if (!WriteFile(h, IntPtr.Add(buffer, done), (uint)(length - done), out put, IntPtr.Zero))
                throw Error("Write error at offset " + (offset + done).ToString(CultureInfo.InvariantCulture), Marshal.GetLastWin32Error());
            if (put == 0)
                throw new IOException("The device accepted no data at offset " + (offset + done).ToString(CultureInfo.InvariantCulture) + ".");
            done += (int)put;
        }
    }

    public static string FormatBytes(long bytes)
    {
        double b = bytes;
        if (b >= 1024.0 * 1024.0 * 1024.0)
            return (b / (1024.0 * 1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
        if (b >= 1024.0 * 1024.0)
            return (b / (1024.0 * 1024.0)).ToString("0", CultureInfo.InvariantCulture) + " MB";
        return (b / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB";
    }
}

// =====================================================================================
//  1. ImageHash
// =====================================================================================
internal static class ImageHash
{
    private const int BufferSize = 4 * 1024 * 1024;

    /// <summary>SHA-256 of the whole file as lowercase hex. Shows byte progress; honours Cancel.</summary>
    public static string ComputeSha256(Job job, string path)
    {
        return ComputeSha256(job, path, "Verifying image ...");
    }

    public static string ComputeSha256(Job job, string path, string phase)
    {
        long length = new FileInfo(path).Length;
        if (job != null)
        {
            job.Begin(phase, length);
            job.ShowBytes = true;
        }
        HashAlgorithm sha = CreateSha256();
        try
        {
            // Small FileStream buffer: our 4 MB reads bypass it anyway.
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan))
            {
                byte[] buf = new byte[BufferSize];
                long done = 0;
                while (true)
                {
                    if (job != null) job.ThrowIfCancelled();
                    int n = fs.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    sha.TransformBlock(buf, 0, n, null, 0);
                    done += n;
                    if (job != null) job.SetDone(done);
                }
                sha.TransformFinalBlock(buf, 0, 0);
                return ToHex(sha.Hash);
            }
        }
        finally
        {
            ((IDisposable)sha).Dispose();
        }
    }

    /// <summary>
    /// Prefers the native CNG implementation (3-5x faster than SHA256Managed, which matters on
    /// multi-GB images) but is created by name so no System.Core reference is needed.
    /// </summary>
    private static HashAlgorithm CreateSha256()
    {
        string[] names = new string[] {
            "System.Security.Cryptography.SHA256Cng",
            "System.Security.Cryptography.SHA256CryptoServiceProvider"
        };
        for (int i = 0; i < names.Length; i++)
        {
            try
            {
                HashAlgorithm h = CryptoConfig.CreateFromName(names[i]) as HashAlgorithm;
                if (h != null) return h;
            }
            catch (Exception) { /* provider not present (stripped WinPE) - try the next */ }
        }
        return new SHA256Managed();
    }

    private static string ToHex(byte[] data)
    {
        StringBuilder sb = new StringBuilder(data.Length * 2);
        for (int i = 0; i < data.Length; i++) sb.Append(data[i].ToString("x2", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    public static string SidecarPath(string wimPath)
    {
        return wimPath + ".sha256";
    }

    /// <summary>
    /// Writes "&lt;wim&gt;.sha256": line 1 "&lt;sha256&gt; *&lt;filename&gt;" (sha256sum -c compatible),
    /// line 2 "size=&lt;length&gt;". UTF-8 without BOM, LF line ends. Throws on I/O errors.
    /// </summary>
    public static void WriteSidecar(string wimPath, string sha256, long length)
    {
        string text = sha256.ToLowerInvariant() + " *" + Path.GetFileName(wimPath) + "\n" +
                      "size=" + length.ToString(CultureInfo.InvariantCulture) + "\n";
        File.WriteAllText(SidecarPath(wimPath), text, new UTF8Encoding(false));
    }

    /// <summary>Reads the sidecar. length is -1 when the size line is missing. Never throws.</summary>
    public static bool TryReadSidecar(string wimPath, out string sha256, out long length)
    {
        sha256 = null;
        length = -1;
        try
        {
            string path = SidecarPath(wimPath);
            if (!File.Exists(path)) return false;
            string[] lines = File.ReadAllLines(path);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim().TrimStart('\uFEFF');
                if (line.Length == 0) continue;
                if (line.StartsWith("size=", StringComparison.OrdinalIgnoreCase))
                {
                    long v;
                    if (long.TryParse(line.Substring(5).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) length = v;
                    continue;
                }
                if (sha256 == null && line.Length >= 64)
                {
                    string hex = line.Substring(0, 64);
                    if (IsHex(hex) && (line.Length == 64 || char.IsWhiteSpace(line[64])))
                        sha256 = hex.ToLowerInvariant();
                }
            }
            return sha256 != null;
        }
        catch (Exception)
        {
            sha256 = null;
            length = -1;
            return false;
        }
    }

    private static bool IsHex(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!ok) return false;
        }
        return true;
    }

    /// <summary>
    /// Convenience for "after capture": hash + sidecar. Never throws except for Cancel;
    /// returns the hash or null when it could not be created (a line is logged).
    /// </summary>
    public static string HashAndWriteSidecar(Job job, string wimPath)
    {
        try
        {
            string sha = ComputeSha256(job, wimPath, "Computing image checksum ...");
            WriteSidecar(wimPath, sha, new FileInfo(wimPath).Length);
            if (job != null) job.Log("Checksum stored: " + Path.GetFileName(SidecarPath(wimPath)) + " (SHA-256 " + sha + ")");
            return sha;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (job != null) job.Log("Could not store a checksum for the image (" + ex.Message + "). The image itself is not affected.");
            return null;
        }
    }

    /// <summary>
    /// Fast pre-restore check (1-2 s, does not read the whole file): file exists, size matches
    /// the sidecar (catches truncated copies), and DISM can read the WIM header + metadata.
    /// Returns null when OK, otherwise a short human-readable reason.
    /// </summary>
    public static string QuickCheck(Job job, string wimPath)
    {
        try
        {
            FileInfo fi = new FileInfo(wimPath);
            if (!fi.Exists) return "The image file was not found: " + wimPath;
            if (fi.Length < 208) return "The image file is empty or far too small to be a valid image."; // WIM header = 208 bytes

            string sha;
            long expected;
            if (TryReadSidecar(wimPath, out sha, out expected) && expected >= 0 && expected != fi.Length)
            {
                return "The image file has the wrong size (" + ImgNative.FormatBytes(fi.Length) + " instead of " +
                       ImgNative.FormatBytes(expected) + "). It was probably not copied completely.";
            }

            if (job != null) job.Begin("Checking image ...", 0);
            StringBuilder output = new StringBuilder();
            int rc = Proc.Run(IoProgress.DismExePath(), "/English /Get-ImageInfo /ImageFile:\"" + wimPath + "\"", job, null, output);
            if (rc != 0)
            {
                string tail = "";
                try { tail = Proc.Tail(output, 3); } catch (Exception) { }
                if (tail == null) tail = "";
                tail = tail.Trim();
                return "DISM cannot read the image (exit code " + rc.ToString(CultureInfo.InvariantCulture) + ")" +
                       (tail.Length > 0 ? ": " + tail : ".");
            }
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return "The image could not be checked: " + ex.Message;
        }
    }

    /// <summary>
    /// Full verification (reads the whole file). With a sidecar: re-hash and compare.
    /// Without one: create it now (nothing to compare against) and report OK.
    /// Returns null when OK, otherwise the reason.
    /// </summary>
    public static string FullVerify(Job job, string wimPath)
    {
        try
        {
            FileInfo fi = new FileInfo(wimPath);
            if (!fi.Exists) return "The image file was not found: " + wimPath;

            string stored;
            long storedLength;
            bool haveSidecar = TryReadSidecar(wimPath, out stored, out storedLength);

            if (haveSidecar)
            {
                if (storedLength >= 0 && storedLength != fi.Length)
                {
                    return "The image file has the wrong size (" + ImgNative.FormatBytes(fi.Length) + " instead of " +
                           ImgNative.FormatBytes(storedLength) + "). It is incomplete or damaged.";
                }
                string actual = ComputeSha256(job, wimPath);
                if (!string.Equals(actual, stored, StringComparison.OrdinalIgnoreCase))
                {
                    return "The image is damaged: its checksum does not match the one stored when it was created " +
                           "(expected " + stored + ", found " + actual + ").";
                }
                if (job != null) job.Log("Image verified OK (SHA-256 " + actual + ").");
                return null;
            }

            if (File.Exists(SidecarPath(wimPath)) && job != null)
                job.Log("The stored checksum file is unreadable - it will be recreated.");

            string sha = ComputeSha256(job, wimPath);
            try
            {
                WriteSidecar(wimPath, sha, fi.Length);
                if (job != null) job.Log("no checksum was stored - one has been created now (SHA-256 " + sha + ").");
            }
            catch (Exception ex)
            {
                if (job != null) job.Log("no checksum was stored, and a new one could not be written (" + ex.Message + "). SHA-256 is " + sha + ".");
            }
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return "The image could not be read completely: " + ex.Message;
        }
    }
}

// =====================================================================================
//  2. PowerPlan
// =====================================================================================
internal static class PowerPlan
{
    public const string HighPerformanceGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    private const string GuidPattern = "[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}";

    /// <summary>Switches to High performance in WinPE only. Returns the previous scheme GUID, or null if nothing was changed.</summary>
    public static string SetHighPerformance(Job job)
    {
        return SetHighPerformance(job, false);
    }

    /// <summary>
    /// allowOnFullWindows = false: does nothing outside WinPE (never silently change an
    /// installed Windows' power plan). Returns the previously active scheme GUID to pass
    /// to Restore(), or null when nothing was changed. Never throws (except Cancel).
    /// </summary>
    public static string SetHighPerformance(Job job, bool allowOnFullWindows)
    {
        try
        {
            if (!allowOnFullWindows && !WinPeBuilder.IsWinPe()) return null;

            string previous = null;
            StringBuilder output = new StringBuilder();
            int rc = Proc.Run("powercfg.exe", "/getactivescheme", job, null, output);
            if (rc == 0)
            {
                Match m = Regex.Match(output.ToString(), GuidPattern);
                if (m.Success) previous = m.Value.ToLowerInvariant();
            }
            if (previous == HighPerformanceGuid) return null; // already active - nothing to restore

            StringBuilder setOutput = new StringBuilder();
            rc = Proc.Run("powercfg.exe", "/s " + HighPerformanceGuid, job, null, setOutput);
            if (rc != 0)
            {
                if (job != null) job.Log("Could not switch to the High performance power plan (powercfg exit code " +
                                         rc.ToString(CultureInfo.InvariantCulture) + ") - continuing.");
                return null;
            }
            if (job != null) job.Log("Power plan set to High performance.");
            return previous;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (job != null) job.Log("Could not change the power plan (" + ex.Message + ") - continuing.");
            return null;
        }
    }

    /// <summary>Re-activates the scheme returned by SetHighPerformance. Null/empty = no-op. Never throws.</summary>
    public static void Restore(Job job, string guid)
    {
        if (string.IsNullOrEmpty(guid)) return;
        try
        {
            if (!Regex.IsMatch(guid, "^" + GuidPattern + "$")) return;
            StringBuilder output = new StringBuilder();
            int rc = Proc.Run("powercfg.exe", "/s " + guid, job, null, output);
            if (job != null)
            {
                if (rc == 0) job.Log("Power plan restored.");
                else job.Log("Could not restore the previous power plan (powercfg exit code " + rc.ToString(CultureInfo.InvariantCulture) + ").");
            }
        }
        catch (Exception ex)
        {
            // Deliberately swallows Cancel as well: this runs in a finally block.
            try { if (job != null) job.Log("Could not restore the previous power plan (" + ex.Message + ")."); }
            catch (Exception) { }
        }
    }
}

// =====================================================================================
//  3. UsbSpeed
// =====================================================================================
internal static class UsbSpeed
{
    private const int Chunk = 1024 * 1024;          // 1 MB reads: a multiple of every sector size (512 / 4096)
    private const int MaxProbeMilliseconds = 3000;
    public const double SlowThresholdMBps = 60.0;   // USB 2 tops out around 30-40 MB/s

    public static double MeasureReadMBps(string filePath)
    {
        return MeasureReadMBps(filePath, 256);
    }

    /// <summary>
    /// Reads up to 'megabytes' MB from the MIDDLE of the file, bypassing the file cache
    /// (FILE_FLAG_NO_BUFFERING), stops after about 3 s, and returns MB/s.
    /// Returns -1 when no measurement was possible (file too small, unreadable). Never throws.
    /// </summary>
    public static double MeasureReadMBps(string filePath, int megabytes)
    {
        try
        {
            if (megabytes <= 0) megabytes = 256;
            long length = new FileInfo(filePath).Length;
            long want = Math.Min((long)megabytes * Chunk, length);
            want -= want % Chunk;
            if (want < 8L * Chunk) return -1;        // under 8 MB the number would be noise

            // Start offset: centred, rounded DOWN to 1 MB so it is sector-aligned.
            long start = (length - want) / 2;
            start -= start % Chunk;

            double mbps = MeasureUnbuffered(filePath, start, want);
            if (mbps > 0) return mbps;
            return MeasureBuffered(filePath, start, want);
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private static double MeasureUnbuffered(string filePath, long start, long want)
    {
        SafeFileHandle h = null;
        IntPtr buf = IntPtr.Zero;
        try
        {
            h = ImgNative.CreateFile(filePath, ImgNative.GENERIC_READ,
                ImgNative.FILE_SHARE_READ | ImgNative.FILE_SHARE_WRITE | ImgNative.FILE_SHARE_DELETE,
                IntPtr.Zero, ImgNative.OPEN_EXISTING,
                ImgNative.FILE_FLAG_NO_BUFFERING | ImgNative.FILE_FLAG_SEQUENTIAL_SCAN, IntPtr.Zero);
            if (h.IsInvalid) return -1;

            buf = ImgNative.VirtualAlloc(IntPtr.Zero, new UIntPtr((uint)Chunk), 0x3000, 0x04);
            if (buf == IntPtr.Zero) return -1;

            long pos;
            if (!ImgNative.SetFilePointerEx(h, start, out pos, 0)) return -1;

            Stopwatch sw = Stopwatch.StartNew();
            long total = 0;
            while (total < want && sw.ElapsedMilliseconds < MaxProbeMilliseconds)
            {
                uint got;
                if (!ImgNative.ReadFile(h, buf, (uint)Chunk, out got, IntPtr.Zero)) break;
                if (got == 0) break;
                total += got;
            }
            sw.Stop();
            return ToMBps(total, sw);
        }
        catch (Exception)
        {
            return -1;
        }
        finally
        {
            ImgNative.FreeAligned(buf);
            if (h != null) h.Dispose();
        }
    }

    // Fallback (network share, odd file system): ordinary read; may be flattered by the cache.
    private static double MeasureBuffered(string filePath, long start, long want)
    {
        try
        {
            using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan))
            {
                fs.Seek(start, SeekOrigin.Begin);
                byte[] buf = new byte[Chunk];
                Stopwatch sw = Stopwatch.StartNew();
                long total = 0;
                while (total < want && sw.ElapsedMilliseconds < MaxProbeMilliseconds)
                {
                    int n = fs.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    total += n;
                }
                sw.Stop();
                return ToMBps(total, sw);
            }
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private static double ToMBps(long bytes, Stopwatch sw)
    {
        double seconds = sw.Elapsed.TotalSeconds;
        if (bytes < 4L * Chunk || seconds <= 0.001) return -1;
        return (bytes / (double)Chunk) / seconds;
    }

    /// <summary>null when the drive is fast enough (or the speed is unknown, mbps &lt;= 0); otherwise a friendly warning.</summary>
    public static string SlowPortWarning(double mbps)
    {
        if (mbps <= 0 || mbps >= SlowThresholdMBps) return null;
        return "This drive reads at only " + mbps.ToString("0", CultureInfo.InvariantCulture) +
               " MB/s - probably a USB 2 port or hub. Plug it into a blue USB 3 / USB-C / rear port for a 3-8x faster restore.";
    }
}

// =====================================================================================
//  4. CaptureTuning
// =====================================================================================
internal static class CaptureTuning
{
    /// <summary>
    /// Writes WimScript.ini into 'folder' and returns its full path. Pass it to DISM as
    /// /ConfigFile:"path". NOTE: a config file REPLACES DISM's built-in exclusion list, so
    /// the built-in defaults are repeated here. Throws on I/O errors (the caller should then
    /// simply capture without /ConfigFile).
    /// </summary>
    public static string WriteWimScript(string folder)
    {
        string[] lines = new string[] {
            "[ExclusionList]",
            // --- DISM's own defaults (must be repeated, see note above) ---
            @"\$ntfs.log",                 // NTFS transaction log: rebuilt by the file system
            @"\hiberfil.sys",              // hibernation file: RAM-sized, useless on another boot
            @"\pagefile.sys",              // page file: recreated at boot
            @"\swapfile.sys",              // UWP swap file: recreated at boot
            "\"\\System Volume Information\"", // restore points / VSS storage / indexer data (quoted: contains spaces)
            @"\RECYCLER",                  // XP-era recycle bin
            @"\Windows\CSC",               // Offline Files cache: per-machine, cannot be reused
            // --- extra space savers ---
            @"\$Recycle.Bin",              // recycle bin contents of every user
            @"\Windows\Temp\*",            // system temp files (folder itself is kept)
            @"\Windows\SoftwareDistribution\Download\*",        // downloaded Windows Update payloads: re-downloadable
            @"\Windows\SoftwareDistribution\DataStore\Logs\*",  // Windows Update database logs
            @"\ProgramData\Microsoft\Windows\DeliveryOptimization\Cache\*", // peer-to-peer update cache
            @"\Windows.old",               // previous Windows installation left by an upgrade
            @"\Users\*\AppData\Local\Temp\*", // per-user temp files
            @"\*.dmp",                     // crash dumps in the volume root
            @"\Windows\MEMORY.DMP",        // full kernel memory dump (can be many GB)
            @"\Windows\Minidump\*",        // small crash dumps
            @"\Windows\LiveKernelReports\*", // live kernel dumps (often GBs on problem machines)
            "",
            "[CompressionExclusionList]",
            // Already-compressed formats: recompressing wastes CPU time for ~0% gain.
            "*.mp3",                       // compressed audio
            "*.zip",                       // archives
            "*.cab",                       // cabinet archives (drivers, updates)
            "*.7z",                        // archives
            "*.jpg",                       // compressed pictures
            "*.wim",                       // nested Windows images (e.g. winre.wim)
            "*.esd",                       // nested solid-compressed images
            @"\WINDOWS\inf\*.pnf"          // precompiled INF files (DISM default)
        };

        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "WimScript.ini");
        // Plain ANSI/ASCII, CRLF: the format DISM/ImageX have always read. All entries are ASCII.
        File.WriteAllText(path, string.Join("\r\n", lines) + "\r\n", Encoding.ASCII);
        return path;
    }

    /// <summary>
    /// "max" when the destination is slow (under 60 MB/s the drive, not the CPU, is the
    /// bottleneck, so a smaller image is also a faster one) or when the user asks for the
    /// smallest file; otherwise "fast". Unknown speed (&lt;= 0) counts as "not slow".
    /// Never returns "recovery" (ESD: very slow, and only valid for /Export-Image).
    /// targetMBps is the destination's WRITE speed; UsbSpeed measures READ speed, which is
    /// only an upper bound for sticks.
    /// </summary>
    public static string ChooseCompression(double targetMBps, bool userWantsSmallest)
    {
        if (userWantsSmallest) return "max";
        if (targetMBps > 0 && targetMBps < 60.0) return "max";
        return "fast";
    }

    /// <summary>
    /// Command to run INSIDE the reference Windows (elevated) before capture. Removes
    /// superseded component versions from WinSxS; typically saves 2-6 GB.
    /// WARNING: /ResetBase makes all installed updates permanent - they can no longer be
    /// uninstalled. Reboot afterwards if pending operations are reported.
    /// </summary>
    public static string CleanupCommandForOnlineSystem()
    {
        return "Dism.exe /Online /Cleanup-Image /StartComponentCleanup /ResetBase";
    }
}

// =====================================================================================
//  5. IoProgress
// =====================================================================================
internal static class IoProgress
{
    /// <summary>Full path to the native dism.exe (Sysnative for a 32-bit process on 64-bit Windows).</summary>
    public static string DismExePath()
    {
        try
        {
            string windir = Environment.GetEnvironmentVariable("windir");
            if (!string.IsNullOrEmpty(windir))
            {
                string sysnative = Path.Combine(windir, "Sysnative\\dism.exe");
                if (File.Exists(sysnative)) return sysnative;
                string system32 = Path.Combine(windir, "System32\\dism.exe");
                if (File.Exists(system32)) return system32;
            }
        }
        catch (Exception) { }
        return "dism.exe";
    }

    /// <summary>
    /// Shows 'phase' with byte progress driven by the process's cumulative read bytes, polled
    /// once a second. expectedBytes &lt;= 0 gives an indeterminate bar. Dispose() stops it and
    /// guarantees no further SetDone call. Safe if the process exits. Never throws.
    /// </summary>
    public static IDisposable WatchProcessReads(Job job, Process p, long expectedBytes, string phase)
    {
        return new IoReadWatcher(job, p, expectedBytes, phase);
    }

    public static int RunDismWithReadProgress(Job job, string dismArgs, string phase, long expectedBytes, StringBuilder output)
    {
        return RunDismWithReadProgress(job, dismArgs, phase, null, expectedBytes, output);
    }

    /// <summary>
    /// Runs dism.exe hidden with redirected output. Until DISM prints its first "NN.N%",
    /// progress is 'phase' driven by read bytes; afterwards it is 'percentPhase' on a 0..1000
    /// scale. percentPhase null = derived from the arguments. Cancel kills DISM and throws
    /// OperationCanceledException. All output is appended to 'output' (may be null).
    /// </summary>
    public static int RunDismWithReadProgress(Job job, string dismArgs, string phase, string percentPhase,
        long expectedBytes, StringBuilder output)
    {
        if (output == null) output = new StringBuilder();
        if (percentPhase == null) percentPhase = GuessPercentPhase(dismArgs, phase);

        ProcessStartInfo psi = new ProcessStartInfo(DismExePath(), dismArgs);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;

        using (Process p = new Process())
        {
            p.StartInfo = psi;
            p.Start();

            IDisposable watcher = null;
            try
            {
                watcher = WatchProcessReads(job, p, expectedBytes, phase);
                DismOutputPump pump = new DismOutputPump(job, output, percentPhase, watcher);

                // Both pipes must be drained continuously or DISM blocks on a full pipe.
                Thread tOut = new Thread(new ParameterizedThreadStart(pump.PumpStdout));
                Thread tErr = new Thread(new ParameterizedThreadStart(pump.PumpStderr));
                tOut.IsBackground = true;
                tErr.IsBackground = true;
                tOut.Start(p.StandardOutput);
                tErr.Start(p.StandardError);

                while (!p.WaitForExit(200))
                {
                    job.ThrowIfCancelled();
                }
                // Bounded wait: a stray child holding the pipe open must not hang us.
                tOut.Join(5000);
                tErr.Join(5000);
                return p.ExitCode;
            }
            finally
            {
                if (watcher != null) watcher.Dispose();
                try
                {
                    if (!p.HasExited)
                    {
                        p.Kill();
                        p.WaitForExit(5000);
                    }
                }
                catch (Exception) { /* already gone */ }
            }
        }
    }

    private static string GuessPercentPhase(string dismArgs, string fallback)
    {
        string a = dismArgs == null ? "" : dismArgs;
        if (a.IndexOf("/Apply-Image", StringComparison.OrdinalIgnoreCase) >= 0) return "Applying image ...";
        if (a.IndexOf("/Capture-Image", StringComparison.OrdinalIgnoreCase) >= 0) return "Capturing image ...";
        if (a.IndexOf("/Append-Image", StringComparison.OrdinalIgnoreCase) >= 0) return "Capturing image ...";
        if (a.IndexOf("/Export-Image", StringComparison.OrdinalIgnoreCase) >= 0) return "Exporting image ...";
        return fallback;
    }
}

/// <summary>Timer-driven read-bytes progress for one process (see IoProgress.WatchProcessReads).</summary>
internal sealed class IoReadWatcher : IDisposable
{
    private readonly object sync = new object();
    private readonly Job job;
    private readonly Process process;
    private readonly long expected;
    private Timer timer;
    private bool disposed;

    public IoReadWatcher(Job job, Process process, long expectedBytes, string phase)
    {
        this.job = job;
        this.process = process;
        this.expected = expectedBytes;
        try
        {
            // Begin synchronously so the order against a later percent-mode Begin is deterministic.
            job.Begin(phase, expectedBytes > 0 ? expectedBytes : 0);
            job.ShowBytes = expectedBytes > 0;
        }
        catch (Exception) { }
        if (expectedBytes > 0)
        {
            timer = new Timer(new TimerCallback(Tick), null, 1000, 1000);
        }
    }

    private void Tick(object state)
    {
        // TryEnter: skip the tick if the previous one is still running or Dispose holds the lock.
        if (!Monitor.TryEnter(sync)) return;
        try
        {
            if (disposed) return;
            IntPtr handle;
            try
            {
                if (process.HasExited) return;
                handle = process.Handle;
            }
            catch (Exception) { return; }

            ImgNative.IO_COUNTERS counters;
            if (!ImgNative.GetProcessIoCounters(handle, out counters)) return;
            long read = counters.ReadTransferCount > (ulong)long.MaxValue ? long.MaxValue : (long)counters.ReadTransferCount;
            job.SetDone(Math.Min(read, expected));
        }
        catch (Exception)
        {
            // Never let an exception escape on a timer thread (it would kill the process).
        }
        finally
        {
            Monitor.Exit(sync);
        }
    }

    public void Dispose()
    {
        // Taking the lock waits for an in-flight tick, so no stale SetDone can follow Dispose.
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            if (timer != null)
            {
                timer.Dispose();
                timer = null;
            }
        }
    }
}

/// <summary>Drains DISM's stdout/stderr and turns "NN.N%" into job progress (0..1000).</summary>
internal sealed class DismOutputPump
{
    // A percentage not preceded by a digit or dot (so a number split across two chunks is
    // never matched from its second half only).
    private static readonly Regex PercentRx = new Regex(@"(?<![\d.])(\d{1,3}(?:\.\d+)?)%");

    private readonly Job job;
    private readonly StringBuilder output;
    private readonly string percentPhase;
    private readonly IDisposable watcher;
    private bool percentMode;
    private int lastTenths = -1;
    private string carry = "";

    public DismOutputPump(Job job, StringBuilder output, string percentPhase, IDisposable watcher)
    {
        this.job = job;
        this.output = output;
        this.percentPhase = percentPhase;
        this.watcher = watcher;
    }

    public void PumpStdout(object reader) { Pump((StreamReader)reader, true); }
    public void PumpStderr(object reader) { Pump((StreamReader)reader, false); }

    private void Pump(StreamReader reader, bool parse)
    {
        char[] buf = new char[4096];
        try
        {
            while (true)
            {
                // Returns as soon as SOME data is available. DISM redraws its progress bar
                // with '\r', so line-based reading would deliver nothing until the end.
                int n = reader.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                string piece = new string(buf, 0, n);
                lock (output) { output.Append(piece); }
                if (parse)
                {
                    try { OnPiece(piece); }
                    catch (Exception) { /* keep draining whatever happens */ }
                }
            }
        }
        catch (Exception) { /* pipe closed */ }
    }

    private void OnPiece(string piece)
    {
        string text = carry + piece;
        MatchCollection matches = PercentRx.Matches(text);
        if (matches.Count > 0)
        {
            Match m = matches[matches.Count - 1];
            double pct;
            if (double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out pct) &&
                pct >= 0.0 && pct <= 100.0)
            {
                Report(pct);
            }
            carry = text.Substring(m.Index + m.Length);
        }
        else
        {
            carry = text;
        }
        if (carry.Length > 16) carry = carry.Substring(carry.Length - 16);
    }

    private void Report(double pct)
    {
        int tenths = (int)Math.Round(pct * 10.0);
        if (!percentMode)
        {
            percentMode = true;
            watcher.Dispose();              // stops byte progress before the mode switch
            job.Begin(percentPhase, 1000);
            job.ShowBytes = false;
            lastTenths = -1;
        }
        if (tenths != lastTenths)
        {
            lastTenths = tenths;
            job.SetDone(tenths);
        }
    }
}

// =====================================================================================
//  6. UsedBlocksImager
// =====================================================================================

internal sealed class DiskPartInfo
{
    public int Number;        // PartitionNumber as Windows reports it (1-based)
    public long Offset;       // bytes from the start of the disk
    public long Length;       // bytes
    public string Kind;       // "MBR 0x07" or the GPT type GUID, for logging
    public long End { get { return Offset + Length; } }
}

internal sealed class ImgDiskInfo
{
    public int DiskNumber;
    public long Size;
    public int BytesPerSector;
    public int PhysicalBytesPerSector;
    public bool IsGpt;
    public bool WholeRaw;     // no usable partition table: copy the entire disk
    public string WholeRawReason;
    public List<DiskPartInfo> Partitions = new List<DiskPartInfo>(); // sorted, non-overlapping, containers removed
}

internal sealed class VolExtent
{
    public string Name;       // \\?\Volume{guid}  (no trailing backslash)
    public int ExtentCount;
    public int Disk;
    public long Offset;
    public long Length;
}

internal sealed class CopyExtent
{
    public SafeFileHandle Source;
    public long SourceOffset;
    public long TargetOffset;
    public long Length;

    public CopyExtent(SafeFileHandle source, long sourceOffset, long targetOffset, long length)
    {
        Source = source;
        SourceOffset = sourceOffset;
        TargetOffset = targetOffset;
        Length = length;
    }
}

internal sealed class PendingWrite
{
    public IntPtr Buffer;
    public long Offset;
    public int Length;
}

/// <summary>Coalescing list of allocated cluster runs (start LCN, count).</summary>
internal sealed class RunList
{
    public readonly List<long> Starts = new List<long>();
    public readonly List<long> Counts = new List<long>();
    private readonly long mergeGap;
    private long lastEnd = -1;

    public RunList(long mergeGapClusters)
    {
        mergeGap = mergeGapClusters < 0 ? 0 : mergeGapClusters;
    }

    /// <summary>Must be called with ascending LCNs. Runs separated by at most mergeGap free clusters are merged.</summary>
    public void Add(long lcn, long count)
    {
        int last = Starts.Count - 1;
        if (last >= 0 && lcn <= lastEnd + mergeGap)
        {
            long newEnd = lcn + count;
            if (newEnd > lastEnd)
            {
                Counts[last] = newEnd - Starts[last];
                lastEnd = newEnd;
            }
        }
        else
        {
            Starts.Add(lcn);
            Counts.Add(count);
            lastEnd = lcn + count;
        }
    }
}

/// <summary>
/// Copies a list of extents with one reader thread and one writer thread and a pool of
/// 4 x 4 MB page-aligned buffers (the pool size is the queue bound). Progress = bytes written.
/// </summary>
internal sealed class ExtentCopier
{
    private const int BufSize = 4 * 1024 * 1024;
    private const int BufCount = 4;

    private readonly object sync = new object();
    private readonly Queue<IntPtr> free = new Queue<IntPtr>();
    private readonly Queue<PendingWrite> filled = new Queue<PendingWrite>();
    private readonly List<CopyExtent> extents;
    private readonly SafeFileHandle target;
    private bool readerDone;
    private bool abort;
    private Exception error;
    private long written;

    public ExtentCopier(List<CopyExtent> extents, SafeFileHandle target)
    {
        this.extents = extents;
        this.target = target;
    }

    public void Run(Job job, string phase, long totalBytes)
    {
        IntPtr[] buffers = new IntPtr[BufCount];
        try
        {
            for (int i = 0; i < BufCount; i++)
            {
                buffers[i] = ImgNative.AllocAligned(BufSize);
                free.Enqueue(buffers[i]);
            }

            job.Begin(phase, totalBytes);
            job.ShowBytes = true;

            Thread reader = new Thread(new ThreadStart(ReaderMain));
            Thread writer = new Thread(new ThreadStart(WriterMain));
            reader.IsBackground = true;
            writer.IsBackground = true;
            reader.Start();
            writer.Start();
            try
            {
                while (!writer.Join(200))
                {
                    job.SetDone(Interlocked.Read(ref written));
                    job.ThrowIfCancelled();
                }
            }
            finally
            {
                // Normal completion: harmless. Cancel / error: wakes both threads so they stop
                // after their current 4 MB I/O.
                lock (sync)
                {
                    abort = true;
                    Monitor.PulseAll(sync);
                }
                reader.Join();
                writer.Join();
            }

            if (error != null) throw new IOException(error.Message, error);
            job.SetDone(totalBytes);
        }
        finally
        {
            // Both threads have been joined (or were never started), so the buffers are idle.
            for (int i = 0; i < BufCount; i++) ImgNative.FreeAligned(buffers[i]);
        }
    }

    private void Fail(Exception ex)
    {
        lock (sync)
        {
            if (error == null) error = ex;
            abort = true;
            Monitor.PulseAll(sync);
        }
    }

    private IntPtr TakeFreeBuffer()
    {
        lock (sync)
        {
            while (free.Count == 0 && !abort) Monitor.Wait(sync);
            if (abort) return IntPtr.Zero;
            return free.Dequeue();
        }
    }

    private void ReaderMain()
    {
        try
        {
            for (int i = 0; i < extents.Count; i++)
            {
                CopyExtent e = extents[i];
                long pos = 0;
                while (pos < e.Length)
                {
                    IntPtr buf = TakeFreeBuffer();
                    if (buf == IntPtr.Zero) return; // aborted
                    int n = (int)Math.Min((long)BufSize, e.Length - pos);
                    ImgNative.ReadExact(e.Source, e.SourceOffset + pos, buf, n);
                    PendingWrite pw = new PendingWrite();
                    pw.Buffer = buf;
                    pw.Offset = e.TargetOffset + pos;
                    pw.Length = n;
                    lock (sync)
                    {
                        filled.Enqueue(pw);
                        Monitor.PulseAll(sync);
                    }
                    pos += n;
                }
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
        finally
        {
            lock (sync)
            {
                readerDone = true;
                Monitor.PulseAll(sync);
            }
        }
    }

    private void WriterMain()
    {
        try
        {
            while (true)
            {
                PendingWrite pw;
                lock (sync)
                {
                    while (filled.Count == 0 && !readerDone && !abort) Monitor.Wait(sync);
                    if (abort) return;
                    if (filled.Count == 0) return; // reader finished and everything is written
                    pw = filled.Dequeue();
                }
                ImgNative.WriteExact(target, pw.Offset, pw.Buffer, pw.Length);
                Interlocked.Add(ref written, pw.Length);
                lock (sync)
                {
                    free.Enqueue(pw.Buffer);
                    Monitor.PulseAll(sync);
                }
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }
}

/// <summary>
/// Disk -> dynamic VHDX -> disk, writing only allocated data.
///
/// CONSISTENCY: BackupDiskToVhdx reads the disk as it is. That is fine in WinPE (nothing is
/// mounted read/write). For a LIVE volume (above all the running Windows volume) the caller
/// must create a VSS snapshot first and pass its device path through 'snapshotDevices'
/// (partition number -> e.g. \\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy5). Bitmap AND
/// data of that partition are then read from the snapshot. VSS itself is not implemented here.
///
/// WRITE ORDER: partition contents first, partition table (first MB) LAST. Windows therefore
/// never sees a half-written disk as a set of mountable volumes (which would make it block
/// raw writes into them), and an interrupted run leaves a disk that is obviously blank.
/// </summary>
internal static class UsedBlocksImager
{
    private const long OneMB = 1024L * 1024L;
    private const int VirtualStorageTypeDeviceVhdx = 3;
    private static readonly Guid VendorMicrosoft = new Guid("EC984AEC-A0F9-47e9-901F-71415A66345B");

    // ---------------------------------------------------------------- public API

    public static void BackupDiskToVhdx(Job job, int diskNumber, string vhdxPath)
    {
        BackupDiskToVhdx(job, diskNumber, vhdxPath, null);
    }

    /// <param name="snapshotDevices">Optional: partition number -> alternate source device
    /// (shadow copy) for that partition. May be null.</param>
    public static void BackupDiskToVhdx(Job job, int diskNumber, string vhdxPath, IDictionary<int, string> snapshotDevices)
    {
        IntPtr vhd = IntPtr.Zero;
        SafeFileHandle src = null;
        SafeFileHandle dst = null;
        List<SafeFileHandle> keepOpen = new List<SafeFileHandle>();
        bool created = false;
        bool ok = false;
        try
        {
            job.Begin("Analysing disk " + diskNumber.ToString(CultureInfo.InvariantCulture) + " ...", 0);
            if (File.Exists(vhdxPath))
                throw new IOException("The backup file already exists: " + vhdxPath + ". Delete it or choose another name.");

            src = OpenDisk(diskNumber, false, 0);
            ImgDiskInfo info = ReadDiskInfo(src, diskNumber);
            job.Log("Source disk " + diskNumber.ToString(CultureInfo.InvariantCulture) + ": " + ImgNative.FormatBytes(info.Size) +
                    ", " + info.BytesPerSector.ToString(CultureInfo.InvariantCulture) + "-byte sectors, " +
                    (info.WholeRaw ? "no usable partition table" : (info.IsGpt ? "GPT" : "MBR") + ", " +
                    info.Partitions.Count.ToString(CultureInfo.InvariantCulture) + " partition(s)") + ".");

            // The partition table addresses sectors, so the virtual disk MUST use the same
            // logical sector size. VHDX supports exactly 512 and 4096.
            if (info.BytesPerSector != 512 && info.BytesPerSector != 4096)
                throw new IOException("The source disk uses " + info.BytesPerSector.ToString(CultureInfo.InvariantCulture) +
                                      "-byte sectors, which a VHDX cannot represent.");
            int physical = 0; // 0 = VHDX default
            if ((info.PhysicalBytesPerSector == 512 || info.PhysicalBytesPerSector == 4096) &&
                info.PhysicalBytesPerSector >= info.BytesPerSector)
                physical = info.PhysicalBytesPerSector;
            else if (info.BytesPerSector == 4096)
                physical = 4096;

            if (DisksOfPath(vhdxPath).Contains(diskNumber))
                job.Log("WARNING: the backup file is stored on the disk that is being backed up.");
            if (snapshotDevices == null && !SafeIsWinPe())
                job.Log("NOTE: volumes that are in use are copied without a snapshot and may be inconsistent. Run the backup from the rescue stick for a reliable image.");

            CreateDynamicVhdx(vhdxPath, info.Size, info.BytesPerSector, physical);
            created = true;

            vhd = OpenVhdx(vhdxPath, false);
            AttachVhdx(vhd, false);
            int vhdDisk = DiskNumberFromPath(GetPhysicalPath(vhd));
            if (vhdDisk == diskNumber)
                throw new IOException("Internal error: the virtual disk has the same number as the source disk.");
            dst = OpenDisk(vhdDisk, true, 5000);

            long dstSize;
            int dstSector;
            ReadGeometry(dst, out dstSize, out dstSector);
            if (dstSize < info.Size)
                throw new IOException("The virtual disk came out smaller than the source disk (" + dstSize + " < " + info.Size + ").");

            long total;
            List<CopyExtent> plan = BuildPlan(job, src, info, snapshotDevices, keepOpen, 0, out total);
            job.Log("Data to copy: " + ImgNative.FormatBytes(total) + " of " + ImgNative.FormatBytes(info.Size) + ".");
            CheckFreeSpace(vhdxPath, total);

            new ExtentCopier(plan, dst).Run(job, "Backing up disk " + diskNumber.ToString(CultureInfo.InvariantCulture) + " ...", total);

            if (!ImgNative.FlushFileBuffers(dst))
                job.Log("Note: flushing the virtual disk reported error " + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ".");
            ok = true;
        }
        finally
        {
            // Order matters: every handle onto the attached disk must be closed before detaching.
            CloseAll(keepOpen);
            CloseQuiet(dst);
            CloseQuiet(src);
            DetachAndClose(job, ref vhd);
            if (!ok && created)
            {
                try { File.Delete(vhdxPath); }
                catch (Exception) { SafeLog(job, "The incomplete backup file could not be deleted: " + vhdxPath); }
            }
        }
        try { job.Log("Backup finished: " + vhdxPath + " (" + ImgNative.FormatBytes(new FileInfo(vhdxPath).Length) + ")."); }
        catch (Exception) { }
    }

    /// <summary>
    /// Writes a VHDX made by BackupDiskToVhdx onto a physical disk. EVERYTHING on the target
    /// disk is destroyed. The target must be at least as large as the virtual disk and use
    /// the same logical sector size.
    /// </summary>
    public static void RestoreVhdxToDisk(Job job, string vhdxPath, int targetDiskNumber)
    {
        IntPtr vhd = IntPtr.Zero;
        SafeFileHandle src = null;
        SafeFileHandle dst = null;
        List<SafeFileHandle> keepOpen = new List<SafeFileHandle>();
        List<SafeFileHandle> targetLocks = new List<SafeFileHandle>();
        try
        {
            job.Begin("Preparing restore ...", 0);
            if (!File.Exists(vhdxPath)) throw new FileNotFoundException("The backup file was not found: " + vhdxPath);

            if (DisksOfPath(Environment.SystemDirectory).Contains(targetDiskNumber))
                throw new IOException("Disk " + targetDiskNumber.ToString(CultureInfo.InvariantCulture) +
                                      " contains the Windows that is currently running. Start from the rescue stick to restore onto it.");
            if (DisksOfPath(vhdxPath).Contains(targetDiskNumber))
                throw new IOException("The backup file is stored on disk " + targetDiskNumber.ToString(CultureInfo.InvariantCulture) +
                                      " itself - it cannot be restored onto the disk it lives on.");

            // ---- pass 1: attach only to learn the virtual disk's size, then validate ----
            vhd = OpenVhdx(vhdxPath, true);
            AttachVhdx(vhd, true);
            int srcDisk = DiskNumberFromPath(GetPhysicalPath(vhd));
            if (srcDisk == targetDiskNumber)
                throw new IOException("The target disk number is the mounted backup itself.");
            src = OpenDisk(srcDisk, false, 5000);
            long srcSize;
            int srcSector;
            ReadGeometry(src, out srcSize, out srcSector);

            dst = OpenDisk(targetDiskNumber, true, 0);
            long dstSize;
            int dstSector;
            ReadGeometry(dst, out dstSize, out dstSector);

            if (dstSize < srcSize)
                throw new IOException("The target disk is too small: it has " + ImgNative.FormatBytes(dstSize) + " (" +
                                      dstSize.ToString(CultureInfo.InvariantCulture) + " bytes) but the backup needs " +
                                      ImgNative.FormatBytes(srcSize) + " (" + srcSize.ToString(CultureInfo.InvariantCulture) + " bytes).");
            if (dstSector != srcSector)
                throw new IOException("The target disk uses " + dstSector.ToString(CultureInfo.InvariantCulture) +
                                      "-byte sectors but the backup was made from a disk with " +
                                      srcSector.ToString(CultureInfo.InvariantCulture) + "-byte sectors. The partition table would be unreadable.");

            // ---- wipe the target's layout (also removes any signature collision, see below) ----
            PrepareTarget(job, dst, targetDiskNumber, targetLocks);
            TryTrim(job, dst, dstSize);

            // ---- pass 2: re-attach ----
            // If the target still carried the same disk signature / GPT GUID as the backup
            // (restoring onto the original machine - the normal case!), Windows kept the virtual
            // disk OFFLINE and exposed no volumes. The collision is gone now; attaching again
            // brings it online so the NTFS bitmaps can be queried.
            CloseQuiet(src);
            src = null;
            DetachAndClose(job, ref vhd);
            vhd = OpenVhdx(vhdxPath, true);
            AttachVhdx(vhd, true);
            srcDisk = DiskNumberFromPath(GetPhysicalPath(vhd));
            if (srcDisk == targetDiskNumber)
                throw new IOException("The target disk number is the mounted backup itself.");
            src = OpenDisk(srcDisk, false, 5000);
            ImgDiskInfo info = ReadDiskInfo(src, srcDisk);

            job.Begin("Analysing backup ...", 0);
            long total;
            List<CopyExtent> plan = BuildPlan(job, src, info, null, keepOpen, 8000, out total);
            job.Log("Data to restore: " + ImgNative.FormatBytes(total) + " of " + ImgNative.FormatBytes(info.Size) + ".");

            new ExtentCopier(plan, dst).Run(job, "Restoring disk " + targetDiskNumber.ToString(CultureInfo.InvariantCulture) + " ...", total);

            if (!ImgNative.FlushFileBuffers(dst))
                job.Log("Note: flushing the target disk reported error " + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ".");

            // Detach the backup BEFORE Windows re-reads the target's partition table: both now
            // carry the same signature and the target would otherwise be taken offline.
            CloseAll(keepOpen);
            CloseQuiet(src);
            src = null;
            DetachAndClose(job, ref vhd);

            int returned, err;
            if (!ImgNative.Ioctl(dst, ImgNative.IOCTL_DISK_UPDATE_PROPERTIES, IntPtr.Zero, 0, IntPtr.Zero, 0, out returned, out err))
                job.Log("Note: Windows could not re-read the partition table (error " + err.ToString(CultureInfo.InvariantCulture) + "). It will be read at the next restart.");

            if (dstSize > srcSize && info.IsGpt)
                job.Log("Note: the target disk is larger than the original. The backup GPT header is not at the end of the disk; Windows repairs this itself, and the extra space appears as unallocated.");
            job.Log("Restore finished.");
        }
        finally
        {
            CloseAll(keepOpen);
            CloseQuiet(src);
            DetachAndClose(job, ref vhd);
            CloseAll(targetLocks);
            CloseQuiet(dst);
        }
    }

    // ---------------------------------------------------------------- copy plan

    /// <summary>
    /// Builds the list of extents to copy from a source disk: allocated NTFS clusters,
    /// whole non-NTFS partitions, then the metadata areas (last MB, MBR gaps, first MB - in
    /// that order, so the partition table is written last). Used by backup AND restore.
    /// </summary>
    private static List<CopyExtent> BuildPlan(Job job, SafeFileHandle srcDisk, ImgDiskInfo info,
        IDictionary<int, string> altSources, List<SafeFileHandle> keepOpen, int volumeWaitMs, out long total)
    {
        List<CopyExtent> plan = new List<CopyExtent>();
        total = 0;

        if (info.WholeRaw)
        {
            job.Log("  " + info.WholeRawReason + " - the whole disk is copied.");
            plan.Add(new CopyExtent(srcDisk, 0, 0, info.Size));
            total = info.Size;
            return plan;
        }

        IntPtr scratch = ImgNative.AllocAligned(65536);
        try
        {
            for (int i = 0; i < info.Partitions.Count; i++)
            {
                job.ThrowIfCancelled();
                DiskPartInfo part = info.Partitions[i];
                string label = "  Partition " + part.Number.ToString(CultureInfo.InvariantCulture) + " (" + part.Kind + ", " +
                               ImgNative.FormatBytes(part.Length) + ")";
                string alt = null;
                if (altSources != null && altSources.ContainsKey(part.Number)) alt = altSources[part.Number];

                // The OEM id in the boot sector, read from the RAW disk, tells what really is
                // on the partition - independent of whether Windows has mounted it.
                string oem = ReadOemId(srcDisk, part, info.BytesPerSector, scratch);
                bool planned = false;

                if (oem == "-FVE-FS-")
                {
                    // BitLocker: the disk holds ciphertext. Even when the volume is unlocked
                    // (so its bitmap is readable), free clusters hold BitLocker metadata and
                    // the boot area is relocated, so used-block copying is not safe.
                    job.Log(label + ": WARNING - BitLocker-encrypted. Encrypted volumes cannot be reduced to used blocks; copying it in full.");
                    if (alt != null) job.Log(label + ": the snapshot is ignored for an encrypted volume.");
                }
                else if (oem == "NTFS    ")
                {
                    try
                    {
                        long used = PlanNtfs(job, srcDisk, info, part, alt, keepOpen, plan, ref volumeWaitMs);
                        if (used >= 0)
                        {
                            planned = true;
                            job.Log(label + ": NTFS, " + ImgNative.FormatBytes(used) + " in use" + (alt != null ? " (from snapshot)" : "") + ".");
                        }
                        else
                        {
                            job.Log(label + ": NTFS, but Windows exposes no volume for it - copying it in full.");
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        job.Log(label + ": WARNING - used-block analysis failed (" + ex.Message + "); copying it in full.");
                    }
                }

                if (!planned)
                {
                    plan.Add(new CopyExtent(srcDisk, part.Offset, part.Offset, part.Length));
                    if (oem != "-FVE-FS-" && oem != "NTFS    ") job.Log(label + ": copied in full.");
                }
            }
        }
        finally
        {
            ImgNative.FreeAligned(scratch);
        }

        // ---- metadata outside the partitions (never overlapping a partition, so data read
        //      from a snapshot is never overwritten with live data) ----
        long headEnd = Math.Min(OneMB, info.Size);
        long tailStart = Math.Max(info.Size - OneMB, headEnd);

        // Last MB: backup GPT header + entries.
        AddUncovered(plan, srcDisk, tailStart, info.Size, info.Partitions);

        // MBR only: extended boot records sit in the gap in front of each logical drive.
        if (!info.IsGpt)
        {
            for (int i = 0; i < info.Partitions.Count; i++)
            {
                DiskPartInfo p = info.Partitions[i];
                AddUncovered(plan, srcDisk, Math.Max(p.Offset - OneMB, headEnd), Math.Min(p.Offset, tailStart), info.Partitions);
            }
        }

        // First MB (MBR / protective MBR / primary GPT / boot code): LAST.
        AddUncovered(plan, srcDisk, 0, headEnd, info.Partitions);

        for (int i = 0; i < plan.Count; i++) total += plan[i].Length;
        return plan;
    }

    /// <summary>Adds [start,end) minus all partitions as raw extents (same offset on source and target).</summary>
    private static void AddUncovered(List<CopyExtent> plan, SafeFileHandle srcDisk, long start, long end, List<DiskPartInfo> parts)
    {
        if (end <= start) return;
        long cur = start;
        for (int i = 0; i < parts.Count && cur < end; i++)
        {
            DiskPartInfo p = parts[i];
            if (p.End <= cur) continue;
            if (p.Offset >= end) break;
            if (p.Offset > cur) plan.Add(new CopyExtent(srcDisk, cur, cur, p.Offset - cur));
            cur = Math.Max(cur, p.End);
        }
        if (cur < end) plan.Add(new CopyExtent(srcDisk, cur, cur, end - cur));
    }

    /// <summary>Bytes 3..10 of the partition's first sector ("NTFS    ", "-FVE-FS-", "MSDOS5.0", ...). "" on failure.</summary>
    private static string ReadOemId(SafeFileHandle disk, DiskPartInfo part, int bytesPerSector, IntPtr scratch)
    {
        try
        {
            int len = 4096; // multiple of 512 and of 4096
            if (part.Length < len) len = bytesPerSector;
            if (part.Length < len || len > 65536) return "";
            ImgNative.ReadExact(disk, part.Offset, scratch, len);
            byte[] b = new byte[8];
            Marshal.Copy(IntPtr.Add(scratch, 3), b, 0, 8);
            return Encoding.ASCII.GetString(b);
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>
    /// Plans one NTFS partition from its allocation bitmap. Returns the planned byte count, or
    /// -1 when no volume device exists for the partition (caller copies it raw). Throws when
    /// the analysis fails; nothing has been added to 'plan' in that case.
    /// </summary>
    private static long PlanNtfs(Job job, SafeFileHandle srcDisk, ImgDiskInfo info, DiskPartInfo part, string alt,
        List<SafeFileHandle> keepOpen, List<CopyExtent> plan, ref int volumeWaitMs)
    {
        string device = alt;
        if (device == null)
        {
            device = FindVolume(job, info.DiskNumber, part.Offset, volumeWaitMs);
            if (device == null)
            {
                volumeWaitMs = 0; // the disk is evidently offline: do not wait again for every partition
                return -1;
            }
        }
        device = device.TrimEnd('\\'); // with a trailing backslash CreateFile opens the root DIRECTORY, not the volume

        SafeFileHandle vol = ImgNative.CreateFile(device, ImgNative.GENERIC_READ,
            ImgNative.FILE_SHARE_READ | ImgNative.FILE_SHARE_WRITE | ImgNative.FILE_SHARE_DELETE, IntPtr.Zero,
            ImgNative.OPEN_EXISTING, ImgNative.FILE_FLAG_NO_BUFFERING | ImgNative.FILE_FLAG_SEQUENTIAL_SCAN, IntPtr.Zero);
        if (vol.IsInvalid)
        {
            int e = Marshal.GetLastWin32Error();
            vol.Dispose();
            throw ImgNative.Error("Cannot open " + device, e);
        }

        bool keep = false;
        try
        {
            // NTFS_VOLUME_DATA_BUFFER: TotalClusters (LONGLONG) at 16, BytesPerCluster (DWORD) at 44.
            long totalClusters;
            int bytesPerCluster;
            IntPtr nv = ImgNative.AllocZeroed(256);
            try
            {
                int returned, err;
                if (!ImgNative.Ioctl(vol, ImgNative.FSCTL_GET_NTFS_VOLUME_DATA, IntPtr.Zero, 0, nv, 256, out returned, out err))
                    throw ImgNative.Error("The volume is not readable as NTFS", err);
                if (returned < 48) throw new IOException("Unexpected NTFS volume data size.");
                totalClusters = Marshal.ReadInt64(nv, 16);
                bytesPerCluster = Marshal.ReadInt32(nv, 44);
            }
            finally
            {
                Marshal.FreeHGlobal(nv);
            }

            if (bytesPerCluster <= 0 || bytesPerCluster % info.BytesPerSector != 0 || totalClusters <= 0 ||
                totalClusters > part.Length / bytesPerCluster)
                throw new IOException("The NTFS geometry does not match the partition (cluster size " +
                                      bytesPerCluster.ToString(CultureInfo.InvariantCulture) + ", " +
                                      totalClusters.ToString(CultureInfo.InvariantCulture) + " clusters).");

            // Merge runs separated by less than 256 KB of free space: fewer seeks, and the
            // extra bytes are irrelevant next to the VHDX's 32 MB allocation blocks.
            RunList runs = ReadAllocatedRuns(job, vol, totalClusters, (256 * 1024) / bytesPerCluster);

            List<CopyExtent> local = new List<CopyExtent>(runs.Starts.Count + 1);
            long bytes = 0;
            for (int i = 0; i < runs.Starts.Count; i++)
            {
                long off = runs.Starts[i] * bytesPerCluster;     // LCN -> volume offset (NTFS: LCN 0 = volume offset 0)
                long len = runs.Counts[i] * bytesPerCluster;
                if (alt != null)
                    local.Add(new CopyExtent(vol, off, part.Offset + off, len));              // read from the snapshot device
                else
                    local.Add(new CopyExtent(srcDisk, part.Offset + off, part.Offset + off, len)); // read from the disk
                bytes += len;
            }

            // The partition is slightly larger than the cluster area: the NTFS backup boot
            // sector lives in its last sector. Always copied from the disk itself.
            long fsEnd = totalClusters * bytesPerCluster;
            if (fsEnd < part.Length)
            {
                local.Add(new CopyExtent(srcDisk, part.Offset + fsEnd, part.Offset + fsEnd, part.Length - fsEnd));
                bytes += part.Length - fsEnd;
            }

            plan.AddRange(local);
            if (alt != null)
            {
                keepOpen.Add(vol); // the copier reads from it; the caller closes it afterwards
                keep = true;
            }
            return bytes;
        }
        finally
        {
            if (!keep) vol.Dispose();
        }
    }

    /// <summary>
    /// Reads the whole volume bitmap with FSCTL_GET_VOLUME_BITMAP in 1 MB pieces (8.3 million
    /// clusters per call) and returns the coalesced allocated runs.
    /// VOLUME_BITMAP_BUFFER: StartingLcn (LONGLONG) at 0, BitmapSize (LONGLONG, clusters from
    /// StartingLcn to the END of the volume) at 8, bitmap bytes from 16. The returned
    /// StartingLcn may be rounded down, hence the "lcn &gt;= next" guard.
    /// </summary>
    private static RunList ReadAllocatedRuns(Job job, SafeFileHandle vol, long totalClusters, long mergeGapClusters)
    {
        const int BitmapBytes = 1024 * 1024;
        const int OutSize = 16 + BitmapBytes;
        RunList runs = new RunList(mergeGapClusters);
        IntPtr inBuf = Marshal.AllocHGlobal(8);
        IntPtr outBuf = Marshal.AllocHGlobal(OutSize);
        try
        {
            byte[] managed = new byte[BitmapBytes];
            long next = 0;
            while (next < totalClusters)
            {
                job.ThrowIfCancelled();
                Marshal.WriteInt64(inBuf, next);
                int returned, err;
                bool ok = ImgNative.Ioctl(vol, ImgNative.FSCTL_GET_VOLUME_BITMAP, inBuf, 8, outBuf, OutSize, out returned, out err);
                if (!ok && err != ImgNative.ERROR_MORE_DATA)
                    throw ImgNative.Error("Reading the allocation bitmap failed", err);
                if (returned <= 16) throw new IOException("The allocation bitmap came back empty.");

                long startLcn = Marshal.ReadInt64(outBuf, 0);
                long remaining = Marshal.ReadInt64(outBuf, 8);
                long bitsHere = Math.Min(remaining, (long)(returned - 16) * 8);
                if (bitsHere <= 0) break;
                int bytesHere = (int)((bitsHere + 7) / 8);
                Marshal.Copy(IntPtr.Add(outBuf, 16), managed, 0, bytesHere);

                long limit = Math.Min(totalClusters, startLcn + bitsHere);
                for (int i = 0; i < bytesHere; i++)
                {
                    byte b = managed[i];
                    if (b == 0) continue;
                    long baseLcn = startLcn + (long)i * 8;
                    if (b == 0xFF && baseLcn >= next && baseLcn + 8 <= limit)
                    {
                        runs.Add(baseLcn, 8);
                        continue;
                    }
                    for (int bit = 0; bit < 8; bit++)
                    {
                        if ((b & (1 << bit)) == 0) continue;
                        long lcn = baseLcn + bit;
                        if (lcn >= next && lcn < limit) runs.Add(lcn, 1);
                    }
                }

                long newNext = startLcn + bitsHere;
                if (newNext <= next) break; // defensive: no forward progress
                next = newNext;
                if (ok) break;              // success (not MORE_DATA) = the rest of the bitmap was returned
            }
            return runs;
        }
        finally
        {
            Marshal.FreeHGlobal(inBuf);
            Marshal.FreeHGlobal(outBuf);
        }
    }

    // ---------------------------------------------------------------- disks and volumes

    private static SafeFileHandle OpenDisk(int diskNumber, bool forWrite, int retryMs)
    {
        string path = "\\\\.\\PhysicalDrive" + diskNumber.ToString(CultureInfo.InvariantCulture);
        uint access = forWrite ? (ImgNative.GENERIC_READ | ImgNative.GENERIC_WRITE) : ImgNative.GENERIC_READ;
        uint flags = forWrite
            ? (ImgNative.FILE_FLAG_NO_BUFFERING | ImgNative.FILE_FLAG_WRITE_THROUGH)
            : (ImgNative.FILE_FLAG_NO_BUFFERING | ImgNative.FILE_FLAG_SEQUENTIAL_SCAN);
        Stopwatch sw = Stopwatch.StartNew();
        while (true)
        {
            SafeFileHandle h = ImgNative.CreateFile(path, access, ImgNative.FILE_SHARE_READ | ImgNative.FILE_SHARE_WRITE,
                IntPtr.Zero, ImgNative.OPEN_EXISTING, flags, IntPtr.Zero);
            if (!h.IsInvalid) return h;
            int err = Marshal.GetLastWin32Error();
            h.Dispose();
            // A freshly attached virtual disk can take a moment to appear.
            if (sw.ElapsedMilliseconds >= retryMs)
                throw ImgNative.Error("Cannot open disk " + diskNumber.ToString(CultureInfo.InvariantCulture) +
                                      (forWrite ? " for writing" : "") + " (administrator rights are required)", err);
            Thread.Sleep(250);
        }
    }

    /// <summary>DISK_GEOMETRY_EX: BytesPerSector (DWORD) at 20, DiskSize (LONGLONG) at 24.</summary>
    private static void ReadGeometry(SafeFileHandle disk, out long size, out int bytesPerSector)
    {
        IntPtr buf = ImgNative.AllocZeroed(256);
        try
        {
            int returned, err;
            if (!ImgNative.Ioctl(disk, ImgNative.IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, IntPtr.Zero, 0, buf, 256, out returned, out err))
                throw ImgNative.Error("Cannot read the disk size", err);
            bytesPerSector = Marshal.ReadInt32(buf, 20);
            size = Marshal.ReadInt64(buf, 24);
            if (bytesPerSector <= 0 || size <= 0 || size % bytesPerSector != 0)
                throw new IOException("The disk reports an implausible size (" + size + " bytes, sector " + bytesPerSector + ").");
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    /// <summary>STORAGE_ACCESS_ALIGNMENT_DESCRIPTOR: BytesPerPhysicalSector (DWORD) at 20. Returns 0 if unknown.</summary>
    private static int ReadPhysicalSectorSize(SafeFileHandle disk)
    {
        IntPtr query = ImgNative.AllocZeroed(12);
        IntPtr result = ImgNative.AllocZeroed(64);
        try
        {
            Marshal.WriteInt32(query, 0, 6); // PropertyId = StorageAccessAlignmentProperty
            Marshal.WriteInt32(query, 4, 0); // QueryType  = PropertyStandardQuery
            int returned, err;
            if (!ImgNative.Ioctl(disk, ImgNative.IOCTL_STORAGE_QUERY_PROPERTY, query, 12, result, 64, out returned, out err)) return 0;
            if (returned < 24) return 0;
            return Marshal.ReadInt32(result, 20);
        }
        catch (Exception)
        {
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(query);
            Marshal.FreeHGlobal(result);
        }
    }

    /// <summary>
    /// Size, sector sizes and partition layout.
    /// DRIVE_LAYOUT_INFORMATION_EX: PartitionStyle (DWORD) at 0, PartitionCount (DWORD) at 4,
    /// 40-byte MBR/GPT union at 8, PartitionEntry[] from 48.
    /// PARTITION_INFORMATION_EX (144 bytes): PartitionStyle at 0, StartingOffset (LONGLONG) at 8,
    /// PartitionLength (LONGLONG) at 16, PartitionNumber (DWORD) at 24, union at 32
    /// (MBR: PartitionType BYTE at 32; GPT: PartitionType GUID at 32).
    /// </summary>
    private static ImgDiskInfo ReadDiskInfo(SafeFileHandle disk, int diskNumber)
    {
        ImgDiskInfo info = new ImgDiskInfo();
        info.DiskNumber = diskNumber;
        ReadGeometry(disk, out info.Size, out info.BytesPerSector);
        info.PhysicalBytesPerSector = ReadPhysicalSectorSize(disk);
        if (info.PhysicalBytesPerSector <= 0) info.PhysicalBytesPerSector = info.BytesPerSector;

        const int HeaderSize = 48;
        const int EntrySize = 144;
        int size = 32768;
        while (true)
        {
            IntPtr buf = ImgNative.AllocZeroed(size);
            try
            {
                int returned, err;
                if (!ImgNative.Ioctl(disk, ImgNative.IOCTL_DISK_GET_DRIVE_LAYOUT_EX, IntPtr.Zero, 0, buf, size, out returned, out err))
                {
                    if (err == ImgNative.ERROR_INSUFFICIENT_BUFFER && size < 4 * 1024 * 1024)
                    {
                        size *= 2;
                        continue; // 'finally' frees this buffer
                    }
                    info.WholeRaw = true;
                    info.WholeRawReason = "The partition table cannot be read (error " + err.ToString(CultureInfo.InvariantCulture) + ")";
                    return info;
                }

                int style = Marshal.ReadInt32(buf, 0);   // 0 = MBR, 1 = GPT, 2 = RAW
                int count = Marshal.ReadInt32(buf, 4);
                if (style != 0 && style != 1)
                {
                    info.WholeRaw = true;
                    info.WholeRawReason = "The disk has no partition table";
                    return info;
                }
                info.IsGpt = style == 1;

                for (int i = 0; i < count; i++)
                {
                    int e = HeaderSize + i * EntrySize;
                    if (e + EntrySize > returned) break;
                    long offset = Marshal.ReadInt64(buf, e + 8);
                    long length = Marshal.ReadInt64(buf, e + 16);
                    int number = Marshal.ReadInt32(buf, e + 24);
                    if (length <= 0) continue;

                    string kind;
                    if (!info.IsGpt)
                    {
                        byte type = Marshal.ReadByte(buf, e + 32);
                        if (type == 0) continue;                                   // unused slot
                        if (type == 0x05 || type == 0x0F || type == 0x85) continue; // extended CONTAINER: its logical drives are listed separately
                        kind = "MBR 0x" + type.ToString("X2", CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        byte[] g = new byte[16];
                        Marshal.Copy(IntPtr.Add(buf, e + 32), g, 0, 16);
                        kind = DescribeGptType(new Guid(g));
                    }

                    DiskPartInfo p = new DiskPartInfo();
                    p.Number = number;
                    p.Offset = offset;
                    p.Length = length;
                    p.Kind = kind;
                    info.Partitions.Add(p);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
            break;
        }

        info.Partitions.Sort(delegate(DiskPartInfo a, DiskPartInfo b) { return a.Offset.CompareTo(b.Offset); });

        // Anything odd (overlaps, unaligned or out-of-range partitions): do not be clever.
        long prevEnd = 0;
        for (int i = 0; i < info.Partitions.Count; i++)
        {
            DiskPartInfo p = info.Partitions[i];
            bool bad = p.Offset < prevEnd || p.Offset < 0 || p.End > info.Size ||
                       p.Offset % info.BytesPerSector != 0 || p.Length % info.BytesPerSector != 0;
            if (bad)
            {
                info.WholeRaw = true;
                info.WholeRawReason = "The partition table is unusual (overlapping or unaligned partitions)";
                break;
            }
            prevEnd = p.End;
        }
        return info;
    }

    private static string DescribeGptType(Guid type)
    {
        string s = type.ToString().ToLowerInvariant();
        if (s == "c12a7328-f81f-11d2-ba4b-00a0c93ec93b") return "EFI system";
        if (s == "e3c9e316-0b5c-4db8-817d-f92df00215ae") return "MSR";
        if (s == "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7") return "basic data";
        if (s == "de94bba4-06d1-4d40-a16a-bfd50179d6ac") return "recovery";
        return "GPT " + s;
    }

    /// <summary>
    /// All mounted-or-mountable volumes with their first disk extent.
    /// VOLUME_DISK_EXTENTS: NumberOfDiskExtents (DWORD) at 0, Extents[] from 8;
    /// DISK_EXTENT (24 bytes): DiskNumber (DWORD) at 0, StartingOffset (LONGLONG) at 8, ExtentLength (LONGLONG) at 16.
    /// </summary>
    private static List<VolExtent> ListVolumeExtents()
    {
        List<VolExtent> list = new List<VolExtent>();
        StringBuilder name = new StringBuilder(260);
        IntPtr find = ImgNative.FindFirstVolume(name, 260);
        if (find == ImgNative.INVALID_HANDLE_VALUE || find == IntPtr.Zero) return list;
        IntPtr buf = ImgNative.AllocZeroed(512);
        try
        {
            do
            {
                string vol = name.ToString().TrimEnd('\\');
                // Access 0 is enough for this IOCTL and does not force the file system to mount.
                using (SafeFileHandle h = ImgNative.CreateFile(vol, 0, ImgNative.FILE_SHARE_READ | ImgNative.FILE_SHARE_WRITE,
                    IntPtr.Zero, ImgNative.OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) continue;
                    int returned, err;
                    if (!ImgNative.Ioctl(h, ImgNative.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, IntPtr.Zero, 0, buf, 512, out returned, out err))
                        continue; // CD-ROM, empty card reader, spanned volume with many extents, ...
                    int n = Marshal.ReadInt32(buf, 0);
                    for (int i = 0; i < n && 8 + 24 * (i + 1) <= returned; i++)
                    {
                        VolExtent v = new VolExtent();
                        v.Name = vol;
                        v.ExtentCount = n;
                        v.Disk = Marshal.ReadInt32(buf, 8 + 24 * i);
                        v.Offset = Marshal.ReadInt64(buf, 8 + 24 * i + 8);
                        v.Length = Marshal.ReadInt64(buf, 8 + 24 * i + 16);
                        list.Add(v);
                    }
                }
            }
            while (ImgNative.FindNextVolume(find, name, 260));
        }
        catch (Exception)
        {
            // best effort: return what was collected
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
            ImgNative.FindVolumeClose(find);
        }
        return list;
    }

    /// <summary>Volume GUID path of the simple volume starting at 'offset' on 'disk', or null. Polls up to waitMs.</summary>
    private static string FindVolume(Job job, int disk, long offset, int waitMs)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (true)
        {
            List<VolExtent> all = ListVolumeExtents();
            for (int i = 0; i < all.Count; i++)
            {
                VolExtent v = all[i];
                if (v.ExtentCount == 1 && v.Disk == disk && v.Offset == offset) return v.Name;
            }
            if (sw.ElapsedMilliseconds >= waitMs) return null;
            job.ThrowIfCancelled();
            Thread.Sleep(250);
        }
    }

    /// <summary>Disk numbers behind the drive letter of 'path' (empty for UNC paths, RAM disks, errors).</summary>
    private static List<int> DisksOfPath(string path)
    {
        List<int> result = new List<int>();
        IntPtr buf = IntPtr.Zero;
        try
        {
            string root = Path.GetPathRoot(Path.GetFullPath(path));
            if (root == null || root.Length < 2 || root[1] != ':') return result;
            using (SafeFileHandle h = ImgNative.CreateFile("\\\\.\\" + root.Substring(0, 2), 0,
                ImgNative.FILE_SHARE_READ | ImgNative.FILE_SHARE_WRITE, IntPtr.Zero, ImgNative.OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return result;
                buf = ImgNative.AllocZeroed(512);
                int returned, err;
                if (!ImgNative.Ioctl(h, ImgNative.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, IntPtr.Zero, 0, buf, 512, out returned, out err))
                    return result;
                int n = Marshal.ReadInt32(buf, 0);
                for (int i = 0; i < n && 8 + 24 * (i + 1) <= returned; i++)
                    result.Add(Marshal.ReadInt32(buf, 8 + 24 * i));
            }
        }
        catch (Exception) { }
        finally
        {
            if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
        }
        return result;
    }

    // ---------------------------------------------------------------- restore target

    /// <summary>
    /// Locks and dismounts every volume on the target disk (Windows refuses raw writes into a
    /// mounted volume), then deletes the partition table. The lock handles are returned in
    /// 'locks' and must stay open until the restore has finished.
    /// </summary>
    private static void PrepareTarget(Job job, SafeFileHandle dst, int targetDisk, List<SafeFileHandle> locks)
    {
        List<string> seen = new List<string>();
        List<VolExtent> all = ListVolumeExtents();
        for (int i = 0; i < all.Count; i++)
        {
            VolExtent v = all[i];
            if (v.Disk != targetDisk || seen.Contains(v.Name)) continue;
            seen.Add(v.Name);
            job.ThrowIfCancelled();

            SafeFileHandle h = ImgNative.CreateFile(v.Name, ImgNative.GENERIC_READ | ImgNative.GENERIC_WRITE,
                ImgNative.FILE_SHARE_READ | ImgNative.FILE_SHARE_WRITE, IntPtr.Zero, ImgNative.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid)
            {
                int e = Marshal.GetLastWin32Error();
                h.Dispose();
                job.Log("  Note: a volume on the target disk could not be opened (error " + e.ToString(CultureInfo.InvariantCulture) + ") - continuing.");
                continue;
            }
            locks.Add(h);

            int returned, err;
            bool locked = false;
            for (int attempt = 0; attempt < 5 && !locked; attempt++)
            {
                locked = ImgNative.Ioctl(h, ImgNative.FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out returned, out err);
                if (!locked) Thread.Sleep(300);
            }
            // Without the lock this is a forced dismount: open files on that volume become invalid.
            bool dismounted = ImgNative.Ioctl(h, ImgNative.FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out returned, out err);
            if (!locked && !dismounted)
                throw new IOException("A volume on the target disk is in use and could not be dismounted (error " +
                                      err.ToString(CultureInfo.InvariantCulture) + "). Close all programs using that disk, or restore from the rescue stick.");
        }

        int r2, e2;
        if (!ImgNative.Ioctl(dst, ImgNative.IOCTL_DISK_DELETE_DRIVE_LAYOUT, IntPtr.Zero, 0, IntPtr.Zero, 0, out r2, out e2))
            job.Log("  Note: the old partition table could not be removed (error " + e2.ToString(CultureInfo.InvariantCulture) +
                    "). If the disk is read-only or offline, the restore will fail.");
        ImgNative.Ioctl(dst, ImgNative.IOCTL_DISK_UPDATE_PROPERTIES, IntPtr.Zero, 0, IntPtr.Zero, 0, out r2, out e2);
    }

    /// <summary>
    /// Best effort: TRIM the whole target if the device reports TRIM support. Silent when unsupported.
    /// DEVICE_TRIM_DESCRIPTOR: TrimEnabled (BOOLEAN) at 8.
    /// DEVICE_MANAGE_DATA_SET_ATTRIBUTES (28 bytes): Size 0, Action 4, Flags 8, ParameterBlockOffset 12,
    /// ParameterBlockLength 16, DataSetRangesOffset 20, DataSetRangesLength 24; one
    /// DEVICE_DATA_SET_RANGE { LONGLONG StartingOffset; ULONGLONG LengthInBytes } placed 8-aligned at 32.
    /// </summary>
    private static void TryTrim(Job job, SafeFileHandle dst, long diskSize)
    {
        IntPtr query = IntPtr.Zero;
        IntPtr result = IntPtr.Zero;
        IntPtr dsm = IntPtr.Zero;
        try
        {
            query = ImgNative.AllocZeroed(12);
            result = ImgNative.AllocZeroed(64);
            Marshal.WriteInt32(query, 0, 8); // PropertyId = StorageDeviceTrimProperty
            Marshal.WriteInt32(query, 4, 0); // PropertyStandardQuery
            int returned, err;
            if (!ImgNative.Ioctl(dst, ImgNative.IOCTL_STORAGE_QUERY_PROPERTY, query, 12, result, 64, out returned, out err)) return;
            if (returned < 9 || Marshal.ReadByte(result, 8) == 0) return;

            dsm = ImgNative.AllocZeroed(48);
            Marshal.WriteInt32(dsm, 0, 28);   // Size of the header structure
            Marshal.WriteInt32(dsm, 4, 1);    // Action = DeviceDsmAction_Trim
            Marshal.WriteInt32(dsm, 8, 0);    // Flags
            Marshal.WriteInt32(dsm, 20, 32);  // DataSetRangesOffset
            Marshal.WriteInt32(dsm, 24, 16);  // DataSetRangesLength
            Marshal.WriteInt64(dsm, 32, 0);         // StartingOffset
            Marshal.WriteInt64(dsm, 40, diskSize);  // LengthInBytes
            if (ImgNative.Ioctl(dst, ImgNative.IOCTL_STORAGE_MANAGE_DATA_SET_ATTRIBUTES, dsm, 48, IntPtr.Zero, 0, out returned, out err))
                job.Log("  Target disk trimmed (SSD).");
        }
        catch (Exception)
        {
            // nice-to-have only
        }
        finally
        {
            if (query != IntPtr.Zero) Marshal.FreeHGlobal(query);
            if (result != IntPtr.Zero) Marshal.FreeHGlobal(result);
            if (dsm != IntPtr.Zero) Marshal.FreeHGlobal(dsm);
        }
    }

    // ---------------------------------------------------------------- VHDX

    private static ImgNative.VIRTUAL_STORAGE_TYPE VhdxType()
    {
        ImgNative.VIRTUAL_STORAGE_TYPE t = new ImgNative.VIRTUAL_STORAGE_TYPE();
        t.DeviceId = VirtualStorageTypeDeviceVhdx;
        t.VendorId = VendorMicrosoft;
        return t;
    }

    /// <summary>
    /// CREATE_VIRTUAL_DISK_PARAMETERS, Version 2 (the union is 8-aligned, so it starts at 8):
    /// Version 0, UniqueId (GUID) 8, MaximumSize (ULONGLONG) 24, BlockSizeInBytes 32,
    /// SectorSizeInBytes 36, PhysicalSectorSizeInBytes 40; everything after stays zero
    /// (no parent, no source). Flags 0 = dynamically expanding.
    /// </summary>
    private static void CreateDynamicVhdx(string path, long size, int sectorSize, int physicalSectorSize)
    {
        IntPtr p = ImgNative.AllocZeroed(256);
        IntPtr handle = IntPtr.Zero;
        try
        {
            Marshal.WriteInt32(p, 0, 2);                               // CREATE_VIRTUAL_DISK_VERSION_2
            Marshal.Copy(Guid.NewGuid().ToByteArray(), 0, IntPtr.Add(p, 8), 16);
            Marshal.WriteInt64(p, 24, size);                           // MaximumSize
            Marshal.WriteInt32(p, 32, 0);                              // BlockSizeInBytes: default (32 MB)
            Marshal.WriteInt32(p, 36, sectorSize);                     // logical sector size
            Marshal.WriteInt32(p, 40, physicalSectorSize);             // 0 = default

            ImgNative.VIRTUAL_STORAGE_TYPE type = VhdxType();
            // Version 2 requires VIRTUAL_DISK_ACCESS_NONE (0).
            int rc = ImgNative.CreateVirtualDisk(ref type, path, 0, IntPtr.Zero, 0, 0, p, IntPtr.Zero, out handle);
            if (rc != 0)
                throw new IOException(ImgNative.Error("Cannot create the backup file " + path, rc).Message +
                                      " Note: a VHDX needs an NTFS-formatted drive with enough free space (FAT32 cannot hold files over 4 GB).");
        }
        finally
        {
            Marshal.FreeHGlobal(p);
            if (handle != IntPtr.Zero && handle != ImgNative.INVALID_HANDLE_VALUE) ImgNative.CloseHandle(handle);
        }
    }

    /// <summary>
    /// OPEN_VIRTUAL_DISK_PARAMETERS Version 2 (union 4-aligned, starts at 4): GetInfoOnly (BOOL) 4,
    /// ReadOnly (BOOL) 8, ResiliencyGuid 12. Falls back to Version 1 (RWDepth at 4) with explicit access masks.
    /// </summary>
    private static IntPtr OpenVhdx(string path, bool readOnly)
    {
        ImgNative.VIRTUAL_STORAGE_TYPE type = VhdxType();
        IntPtr p = ImgNative.AllocZeroed(64);
        try
        {
            IntPtr handle;
            Marshal.WriteInt32(p, 0, 2);
            Marshal.WriteInt32(p, 4, 0);
            Marshal.WriteInt32(p, 8, readOnly ? 1 : 0);
            int rc = ImgNative.OpenVirtualDisk(ref type, path, 0, 0, p, out handle);
            if (rc == 0) return handle;

            for (int i = 0; i < 64; i++) Marshal.WriteByte(p, i, 0);
            Marshal.WriteInt32(p, 0, 1);
            Marshal.WriteInt32(p, 4, 1); // OPEN_VIRTUAL_DISK_RW_DEPTH_DEFAULT
            // ATTACH_RO 0x10000 | DETACH 0x40000 | GET_INFO 0x80000   /   VIRTUAL_DISK_ACCESS_ALL 0x3F0000
            int access = readOnly ? 0x000D0000 : 0x003F0000;
            int rc1 = ImgNative.OpenVirtualDisk(ref type, path, access, 0, p, out handle);
            if (rc1 == 0) return handle;

            throw ImgNative.Error("Cannot open the backup file " + path + " (is it a valid VHDX?)", rc);
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    /// <summary>
    /// Attaches without a drive letter and WITHOUT permanent lifetime: Windows detaches the
    /// disk by itself when the handle closes, even if this process crashes.
    /// </summary>
    private static void AttachVhdx(IntPtr handle, bool readOnly)
    {
        IntPtr p = ImgNative.AllocZeroed(32);
        try
        {
            Marshal.WriteInt32(p, 0, 1); // ATTACH_VIRTUAL_DISK_VERSION_1
            int flags = 0x2;             // ATTACH_VIRTUAL_DISK_FLAG_NO_DRIVE_LETTER
            if (readOnly) flags |= 0x1;  // ATTACH_VIRTUAL_DISK_FLAG_READ_ONLY
            int rc = ImgNative.AttachVirtualDisk(handle, IntPtr.Zero, flags, 0, p, IntPtr.Zero);
            if (rc != 0) throw ImgNative.Error("Cannot mount the backup file", rc);
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    private static string GetPhysicalPath(IntPtr handle)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (true)
        {
            StringBuilder sb = new StringBuilder(260);
            int sizeInBytes = 260 * 2;
            int rc = ImgNative.GetVirtualDiskPhysicalPath(handle, ref sizeInBytes, sb);
            if (rc == 0 && sb.Length > 0) return sb.ToString();
            if (sw.ElapsedMilliseconds > 5000) throw ImgNative.Error("The mounted backup did not appear as a disk", rc);
            Thread.Sleep(200);
        }
    }

    private static int DiskNumberFromPath(string physicalPath)
    {
        int i = physicalPath.Length;
        while (i > 0 && char.IsDigit(physicalPath[i - 1])) i--;
        int n;
        if (i == physicalPath.Length || !int.TryParse(physicalPath.Substring(i), NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
            throw new IOException("Unexpected device path for the mounted backup: " + physicalPath);
        return n;
    }

    private static void DetachAndClose(Job job, ref IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        IntPtr h = handle;
        handle = IntPtr.Zero;
        try
        {
            int rc = ImgNative.DetachVirtualDisk(h, 0, 0);
            // 0 = detached. Other codes (e.g. "not attached") are harmless: closing the handle detaches anyway.
            if (rc != 0 && rc != 1168 /* ERROR_NOT_FOUND */ && rc != 21 /* ERROR_NOT_READY */)
                SafeLog(job, "  Note: detaching the backup file returned error " + rc.ToString(CultureInfo.InvariantCulture) + ".");
        }
        catch (Exception) { }
        try { ImgNative.CloseHandle(h); }
        catch (Exception) { }
    }

    // ---------------------------------------------------------------- small helpers

    private static void CheckFreeSpace(string vhdxPath, long needed)
    {
        long free;
        try
        {
            string root = Path.GetPathRoot(Path.GetFullPath(vhdxPath));
            if (root == null || root.Length < 2 || root[1] != ':') return;
            free = new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception)
        {
            return; // unknown: let the copy find out
        }
        if (free < needed)
            throw new IOException("Not enough free space for the backup: " + ImgNative.FormatBytes(needed) +
                                  " are needed but only " + ImgNative.FormatBytes(free) + " are free.");
    }

    private static bool SafeIsWinPe()
    {
        try { return WinPeBuilder.IsWinPe(); }
        catch (Exception) { return false; }
    }

    private static void SafeLog(Job job, string line)
    {
        try { if (job != null) job.Log(line); }
        catch (Exception) { }
    }

    private static void CloseQuiet(SafeFileHandle h)
    {
        try { if (h != null) h.Dispose(); }
        catch (Exception) { }
    }

    private static void CloseAll(List<SafeFileHandle> handles)
    {
        for (int i = 0; i < handles.Count; i++) CloseQuiet(handles[i]);
        handles.Clear();
    }
}
}
