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
}
