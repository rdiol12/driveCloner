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

        // Like Copy, but can start part-way (resume) and keeps a checkpoint: every ~30 s / 1 GB the target is flushed and
        // checkpoint(pos) is called (the caller saves its resume journal). If the target drops out and comes back
        // (TargetReconnectedException from ResilientFile), the copy rewinds to the last checkpoint - anything written
        // after it may not have reached the drive/share - and carries on.
        public const long CheckpointBytes = 1024L * 1024 * 1024;
        public const int CheckpointSeconds = 30;

        public static void CopyResumable(Job job, IBlockIO src, IBlockIO dst, long length, long startAt, bool firstChunkLast,
                                         bool skipBad, ulong[] hashes, bool skipZeroWrites, Action<long> checkpoint)
        {
            byte[] buffer = new byte[Chunk];
            long start = firstChunkLast ? Math.Min((long)Chunk, length) : 0;
            long pos = Math.Max(start, startAt - startAt % Chunk);
            long saved = pos;
            Stopwatch since = Stopwatch.StartNew();
            job.SetDone(pos);

            while (pos < length)
            {
                job.ThrowIfCancelled();
                int n = (int)Math.Min((long)Chunk, length - pos);
                try
                {
                    CopyOne(job, src, dst, pos, buffer, n, skipBad, hashes, skipZeroWrites);
                    pos += n;
                    if (pos >= length || pos - saved >= CheckpointBytes || since.Elapsed.TotalSeconds >= CheckpointSeconds)
                    {
                        dst.Flush();
                        saved = pos;
                        since.Reset();
                        since.Start();
                        if (checkpoint != null) checkpoint(pos);
                    }
                }
                catch (TargetReconnectedException)
                {
                    job.Log("Going back to the last safely saved point (" + Util.Size(saved) + ") and continuing from there.");
                    pos = saved;
                    job.SetDone(pos);
                }
            }

            if (start > 0)
            {
                while (true)
                {
                    job.ThrowIfCancelled();
                    try
                    {
                        CopyOne(job, src, dst, 0, buffer, (int)start, skipBad, hashes, skipZeroWrites);
                        dst.Flush();
                        break;
                    }
                    catch (TargetReconnectedException) { }
                }
            }
            else
            {
                while (true)
                {
                    try { dst.Flush(); break; }
                    catch (TargetReconnectedException) { }
                }
            }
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
}
