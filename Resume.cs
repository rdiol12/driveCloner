using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace DriveCloner
{
    // ------------------------------------------------------------------------------------
    //  Resume after failure (exact-image backups and restores)
    //
    //  Two layers, both for the byte-for-byte .vhd/.img path (DriveCloner's own copy engine):
    //   1. In the same run: when the backup file sits on a USB drive or a network share that drops out, the copy
    //      PAUSES and waits (up to WaitLimit) for it to come back - plug the drive back in / reconnect the network -
    //      then reopens the file and carries on from the last point that was safely flushed to it.
    //   2. In a later run: every ~30 s / 1 GB the copy flushes the file and saves a small "resume journal" next to
    //      the image (which disk, how far, the 4 MB block checksums so far). Starting the SAME backup (or restore)
    //      again offers to continue from there instead of from zero.
    //  Works the same in full Windows and in the WinPE rescue USB (plain Win32 file I/O, no extra tools).
    // ------------------------------------------------------------------------------------

    // Thrown by ResilientFile (write mode) after the target vanished and came back. Deliberately NOT an IOException,
    // so the copy engine's ordinary write-retry loop doesn't swallow it: the engine rewinds to its last checkpoint,
    // because writes the OS had accepted (but not yet flushed) before the drop may never have reached the drive/share.
    internal sealed class TargetReconnectedException : Exception
    {
        public TargetReconnectedException() : base("The backup location came back after a disconnect.") { }
    }

    internal static class Reconnect
    {
        public static int WaitLimitMinutes = 30;
        private const int PollMs = 3000;

        // Windows errors that mean "the drive/share went away", not "the data is bad" or "the disk is full".
        private static readonly int[] GoneCodes = {
            2, 3, 6, 15, 21, 31, 51, 53, 55, 59, 64, 67, 121, 1006, 1167, 1231, 1236, 2250
        };

        public static bool LooksDisconnected(Exception ex, string path)
        {
            if (ex is DeviceGoneException) return true;
            if (ex is ObjectDisposedException) return true;
            if (ex is UnauthorizedAccessException) return false;
            IOException io = ex as IOException;
            if (io == null) return false;
            int code = Marshal.GetHRForException(io) & 0xFFFF;
            if (code == 112 || code == 39) return false;   // disk full - waiting will not help
            if (Array.IndexOf(GoneCodes, code) >= 0) return true;
            return !LocationReachable(path);
        }

        public static bool LocationReachable(string path)
        {
            try
            {
                string folder = Path.GetDirectoryName(path);
                return !string.IsNullOrEmpty(folder) && Directory.Exists(folder);
            }
            catch (Exception) { return false; }
        }

        public static string Describe(string path)
        {
            string root = "";
            try { root = Path.GetPathRoot(path) ?? ""; } catch (Exception) { }
            if (root.StartsWith(@"\\", StringComparison.Ordinal)) return "the network share " + root.TrimEnd('\\');
            if (root.Length >= 2 && root[1] == ':')
            {
                try
                {
                    DriveInfo di = new DriveInfo(root);
                    if (di.DriveType == DriveType.Network) return "the network drive " + root.Substring(0, 2);
                }
                catch (Exception) { }
                return "drive " + root.Substring(0, 2);
            }
            return Path.GetDirectoryName(path);
        }

        // Blocks until reopen() succeeds, the user cancels, or the limit passes. Restores the job's phase/progress after.
        public static void WaitFor(Job job, string path, Action reopen, Exception cause)
        {
            string what = Describe(path);
            string oldPhase = job.Phase;
            long oldTotal = job.Total, oldDone = job.Done;
            bool oldShowBytes = job.ShowBytes;
            job.Log("Lost " + what + " (" + FirstLine(cause.Message) + ").");
            job.Log("Waiting for it to come back - plug the drive back in or reconnect the network. Nothing is lost: the copy carries on " +
                    "from where it was. (Gives up after " + WaitLimitMinutes + " minutes; Cancel keeps what was saved so far.)");
            job.ShowBytes = false;
            job.Begin("Waiting for " + what + " to come back - plug it back in / reconnect the network", 0);
            Stopwatch sw = Stopwatch.StartNew();
            Exception last = cause;
            while (true)
            {
                job.ThrowIfCancelled();
                if (sw.Elapsed.TotalMinutes >= WaitLimitMinutes)
                    throw new IOException("Lost " + what + " and it did not come back within " + WaitLimitMinutes + " minutes (" +
                        FirstLine(last.Message) + ").\r\n\r\nWhat was saved so far is kept: start the same job again to continue from there.");
                Thread.Sleep(PollMs);
                if (!LocationReachable(path)) continue;
                try
                {
                    reopen();
                    break;
                }
                catch (Exception ex)
                {
                    if (ex is OperationCanceledException) throw;
                    last = ex;
                }
            }
            job.Log(char.ToUpper(what[0]) + what.Substring(1) + " is back after " + ((int)sw.Elapsed.TotalSeconds) + " s - continuing.");
            job.ShowBytes = oldShowBytes;
            job.Begin(oldPhase, oldTotal);
            job.SetDone(oldDone);
        }

        public static string FirstLine(string text)
        {
            if (text == null) return "";
            int i = text.IndexOfAny(new char[] { '\r', '\n' });
            return i < 0 ? text : text.Substring(0, i);
        }
    }

    // An image file (backup target, or restore source) that survives its USB drive / network share dropping out.
    // Reads retry transparently (they are repeatable). Writes/flushes reopen, then throws
    // TargetReconnectedException so the copy engine rewinds to its last flushed checkpoint.
    internal sealed class ResilientFile : IBlockIO
    {
        private readonly Job job;
        private readonly string path;
        private readonly bool writing;
        private FileStream stream;
        private bool sparse;

        // create=true truncates (a fresh backup); false opens the existing file (resume, or a restore source).
        public ResilientFile(Job job, string path, bool writing, bool create)
        {
            this.job = job;
            this.path = path;
            this.writing = writing;
            stream = Open(create);
        }

        private FileStream Open(bool create)
        {
            if (!writing)
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            return new FileStream(path, create ? FileMode.Create : FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096);
        }

        private int recoveries;   // in a row, with no successful I/O between them

        private void Recover(Exception cause)
        {
            // A drive that is present but keeps failing is broken, not unplugged: don't loop on it forever.
            if (++recoveries > 5)
                throw new IOException(Reconnect.Describe(path) + " keeps failing even though it is there: " + cause.Message, cause);
            try { stream.Dispose(); } catch (Exception) { }
            Reconnect.WaitFor(job, path, delegate
            {
                FileStream s = Open(false);
                stream = s;
                if (sparse) SetSparse();
            }, cause);
        }

        public long Length
        {
            get
            {
                while (true)
                {
                    try { return stream.Length; }
                    catch (Exception ex)
                    {
                        if (!Reconnect.LooksDisconnected(ex, path)) throw;
                        Recover(ex);
                    }
                }
            }
        }

        public int Read(long offset, byte[] buffer, int count)
        {
            while (true)
            {
                try
                {
                    stream.Position = offset;
                    int total = 0;
                    while (total < count)
                    {
                        int got = stream.Read(buffer, total, count - total);
                        if (got <= 0) break;
                        total += got;
                    }
                    recoveries = 0;
                    return total;
                }
                catch (Exception ex)
                {
                    if (!Reconnect.LooksDisconnected(ex, path)) throw;
                    Recover(ex);   // reads are repeatable: just try again
                }
            }
        }

        public void Write(long offset, byte[] buffer, int count)
        {
            try
            {
                stream.Position = offset;
                stream.Write(buffer, 0, count);
                recoveries = 0;
            }
            catch (Exception ex)
            {
                if (!Reconnect.LooksDisconnected(ex, path)) throw;
                Recover(ex);
                throw new TargetReconnectedException();
            }
        }

        public void Flush()
        {
            if (!writing) return;
            try { stream.Flush(true); }
            catch (Exception ex)
            {
                if (!Reconnect.LooksDisconnected(ex, path)) throw;
                Recover(ex);
                throw new TargetReconnectedException();
            }
        }

        public void SetLength(long length)
        {
            try { stream.SetLength(length); }
            catch (Exception ex)
            {
                if (!Reconnect.LooksDisconnected(ex, path)) throw;
                Recover(ex);
                stream.SetLength(length);
            }
        }

        public void TrySetSparse()
        {
            sparse = true;
            SetSparse();
        }

        private void SetSparse()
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
            try { stream.Dispose(); } catch (Exception) { }
        }
    }

    // The small file that lets a stopped backup/restore continue later. Binary, written atomically (temp + rename),
    // never holds a password. Kind: "backup" (next to the image: <image>.resume) or "restore" (<image>.restore-resume,
    // or in %TEMP% when the image's folder is read-only).
    internal sealed class ResumeJournal
    {
        private const string Magic = "DriveCloner resume 1";

        public string Kind = "";
        public string DiskKey = "";     // which physical disk (serial + size)
        public string ImageStamp = "";  // restore only: which image file (size + last write)
        public long Length;
        public long Done;               // bytes safely flushed (from the copy's start point)
        public bool Live;               // backup taken from a snapshot of a running drive: not safe to continue later
        public DateTime Saved;
        public ulong[] Hashes;          // 4 MB block checksums for [0, Done) - lets "check afterwards" cover the whole file

        public static string BackupPath(string image) { return image + ".resume"; }

        public static string RestorePath(string image)
        {
            return image + ".restore-resume";
        }

        public static string RestoreFallbackPath(string image)
        {
            string id;
            using (SHA1 sha = SHA1.Create())
                id = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(image.ToLowerInvariant()))).Replace("-", "").Substring(0, 16);
            return Path.Combine(Path.Combine(Path.GetTempPath(), "DriveCloner"), "restore-" + id + ".resume");
        }

        public static string KeyFor(DiskInfo d)
        {
            string serial = (d.Serial ?? "").Trim();
            string id = serial.Length > 0 ? "sn:" + serial : "dev:" + (d.DevicePath ?? "") + "|" + (d.Location ?? "");
            return id + "|" + d.Size.ToString(CultureInfo.InvariantCulture);
        }

        public static string StampFor(string image)
        {
            FileInfo fi = new FileInfo(image);
            return fi.Length.ToString(CultureInfo.InvariantCulture) + "|" + fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
        }

        public void Save(string file)
        {
            string dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = file + ".tmp";
            using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough))
            using (BinaryWriter w = new BinaryWriter(fs, Encoding.UTF8))
            {
                w.Write(Magic);
                w.Write(Kind);
                w.Write(DiskKey);
                w.Write(ImageStamp);
                w.Write(Length);
                w.Write(Done);
                w.Write(Live);
                w.Write(DateTime.UtcNow.Ticks);
                w.Write(CopyEngine.Chunk);
                int n = Hashes == null ? 0 : (int)Math.Min((long)Hashes.Length, (Done + CopyEngine.Chunk - 1) / CopyEngine.Chunk);
                w.Write(n);
                for (int i = 0; i < n; i++) w.Write(Hashes[i]);
                w.Flush();
                fs.Flush(true);
            }
            if (File.Exists(file)) File.Delete(file);
            File.Move(tmp, file);
        }

        public static ResumeJournal TryLoad(string file)
        {
            try
            {
                if (!File.Exists(file)) return null;
                using (FileStream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (BinaryReader r = new BinaryReader(fs, Encoding.UTF8))
                {
                    if (r.ReadString() != Magic) return null;
                    ResumeJournal j = new ResumeJournal();
                    j.Kind = r.ReadString();
                    j.DiskKey = r.ReadString();
                    j.ImageStamp = r.ReadString();
                    j.Length = r.ReadInt64();
                    j.Done = r.ReadInt64();
                    j.Live = r.ReadBoolean();
                    j.Saved = new DateTime(r.ReadInt64(), DateTimeKind.Utc).ToLocalTime();
                    if (r.ReadInt32() != CopyEngine.Chunk) return null;
                    int n = r.ReadInt32();
                    if (j.Length <= 0 || j.Done < 0 || j.Done > j.Length || n < 0 || n > (j.Length + CopyEngine.Chunk - 1) / CopyEngine.Chunk) return null;
                    j.Hashes = CopyEngine.NewHashTable(j.Length);
                    for (int i = 0; i < n; i++) j.Hashes[i] = r.ReadUInt64();
                    return j;
                }
            }
            catch (Exception) { return null; }
        }

        public static void Delete(string file)
        {
            if (file == null) return;
            try { File.Delete(file); } catch (Exception) { }
            try { File.Delete(file + ".tmp"); } catch (Exception) { }
        }

        public string Progress()
        {
            int pct = Length > 0 ? (int)(Done * 100 / Length) : 0;
            return pct + "% (" + Util.Size(Done) + " of " + Util.Size(Length) + ", stopped " +
                   Saved.ToString("d MMM HH:mm", CultureInfo.InvariantCulture) + ")";
        }
    }

    // Glue between a running copy and its journal: the copy engine calls Checkpoint() after each flush.
    internal sealed class ResumePoint
    {
        public ResumeJournal Journal;
        public string File;            // where the journal lives (may move to %TEMP% if the first place is read-only)
        public string Fallback;        // restore only
        public long StartAt;           // where this run starts (0 = fresh)
        private bool warned;

        public void Checkpoint(Job job, long done, ulong[] hashes)
        {
            Journal.Done = done;
            Journal.Hashes = hashes;
            try { Journal.Save(File); }
            catch (Exception ex)
            {
                if (Fallback != null && File != Fallback)
                {
                    try
                    {
                        File = Fallback;
                        Journal.Save(File);
                        return;
                    }
                    catch (Exception) { }
                }
                if (!warned)
                {
                    warned = true;
                    job.Log("(could not save the resume point: " + Reconnect.FirstLine(ex.Message) + " - the copy goes on, but could only " +
                            "be continued later from the last saved point)");
                }
            }
        }

        public void Finish()
        {
            ResumeJournal.Delete(File);
            if (Fallback != null) ResumeJournal.Delete(Fallback);
        }

        public static ResumeJournal FindRestore(string image, DiskInfo dst, out string where)
        {
            where = null;
            string stamp;
            try { stamp = ResumeJournal.StampFor(image); } catch (Exception) { return null; }
            foreach (string f in new string[] { ResumeJournal.RestorePath(image), ResumeJournal.RestoreFallbackPath(image) })
            {
                ResumeJournal j = ResumeJournal.TryLoad(f);
                if (j == null || j.Kind != "restore" || j.ImageStamp != stamp || j.DiskKey != ResumeJournal.KeyFor(dst) || j.Done <= 0) continue;
                where = f;
                return j;
            }
            return null;
        }
    }
}
