// Tools > "Recover deleted files": finds files that were deleted on an NTFS, FAT32/FAT16 or exFAT drive and copies
// them to another drive. Reads the drive raw (\\.\X:), never writes to it.
//   NTFS : every $MFT record that is no longer in use but still has a name and data; folders from the parent refs,
//          chance from $Bitmap (are the file's clusters now used by something else?).
//   FAT  : directory entries starting with 0xE5 (long names kept when their checksum still fits), data assumed
//          contiguous from the first cluster (Windows zeroes the FAT chain), chance from the FAT.
//   exFAT: file entry sets with the in-use bit cleared (0x05/0x40/0x41), contiguous when NoFatChain, chance from the
//          allocation bitmap.
// The window is UndeleteForm.cs; `/undelete-selftest` (UndeleteSelfTest.cs) tests it on real Windows in CI.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DriveCloner
{
    // A piece of a file on the volume, in bytes. Start -1 = sparse (reads as zeros).
    internal struct ClusterRun
    {
        public long Start;
        public long Length;
        public ClusterRun(long start, long length) { Start = start; Length = length; }
    }

    internal sealed class DeletedFile
    {
        public string Name = "";
        public string Folder = "";      // "\Users\ron\Pictures"; "?" parts where the folder is gone
        public long Size;
        public DateTime Modified;       // local time; MinValue = unknown
        public bool IsFolder;
        public byte[] Resident;         // NTFS small files: the data lives in the MFT record
        public List<ClusterRun> Runs = new List<ClusterRun>();
        public int Chance;              // 2 = good, 1 = partly overwritten, 0 = overwritten / can't be read
        public string Problem;          // why the chance is not good; null when good
        public long Id;                 // MFT record or directory entry offset
        public string LivePath;         // still in the Recycle Bin: the $R file to copy

        public string Path { get { return Folder.TrimEnd('\\') + "\\" + Name; } }
        public string Extension { get { int i = Name.LastIndexOf('.'); return i > 0 ? Name.Substring(i + 1).ToLowerInvariant() : ""; } }
        public string Kind { get { return Undelete.KindOf(Extension); } }
        public string ChanceText { get { return LivePath != null ? "In the Recycle Bin" : Chance == 2 ? "Good" : Chance == 1 ? "Partly overwritten" : "Overwritten"; } }
    }

    internal sealed class DeletedScan
    {
        public string Drive = "";       // "D:" (or an image path)
        public string FileSystem = "";
        public long ClusterSize;
        public long VolumeSize;
        public List<DeletedFile> Files = new List<DeletedFile>();
        public int Scanned;             // records / directory entries looked at
        public string Note;             // e.g. "Stopped early"
    }

    // Reads a volume (or a file holding one) in whole sectors, as a raw volume handle requires.
    internal sealed class VolumeReader : IDisposable
    {
        private readonly IBlockIO io;
        private readonly long start;
        private readonly byte[] buf = new byte[1 << 20];
        private long bufAt = -1;
        private int bufLen;
        public readonly long Length;

        public VolumeReader(IBlockIO io, long start, long length) { this.io = io; this.start = start; Length = length; }

        public static VolumeReader OpenDrive(string drive)
        {
            string d = drive.TrimEnd('\\');
            IBlockIO io = new DeviceIO(@"\\.\" + d, false, "drive " + d);
            return new VolumeReader(io, 0, io.Length);
        }

        public static VolumeReader OpenImage(string path)
        {
            IBlockIO io = new FileIO(path, false);
            return new VolumeReader(io, 0, io.Length);
        }

        // Fills count bytes at offset; bytes past the end read as zero.
        public void Read(long offset, byte[] dst, int dstAt, int count)
        {
            while (count > 0)
            {
                if (bufAt < 0 || offset < bufAt || offset >= bufAt + bufLen)
                {
                    long at = offset & ~(long)4095;
                    int want = buf.Length;
                    if (at + want > Length) want = (int)Math.Max(0, ((Length - at) + 511) & ~511L);
                    bufAt = at;
                    bufLen = 0;
                    if (want > 0)
                    {
                        int got = io.Read(start + at, buf, want);
                        bufLen = Math.Max(0, got);
                    }
                    if (bufLen == 0)
                    {
                        Array.Clear(dst, dstAt, count);
                        bufAt = -1;
                        return;
                    }
                }
                int o = (int)(offset - bufAt);
                int n = Math.Min(count, bufLen - o);
                Buffer.BlockCopy(buf, o, dst, dstAt, n);
                dstAt += n; offset += n; count -= n;
            }
        }

        public byte[] Read(long offset, int count)
        {
            byte[] b = new byte[count];
            Read(offset, b, 0, count);
            return b;
        }

        public void Dispose() { io.Dispose(); }
    }

    internal static class Undelete
    {
        public delegate void Progress(int percent, int found);

        public static Action<string> Trace;   // self-test: raw folder entries of FAT / exFAT

        private static void TraceEntry(string where, byte[] d, int o)
        {
            if (Trace == null) return;
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < 32; i++) sb.Append(d[o + i].ToString("x2"));
            Trace("      " + where + " +" + o + " " + sb);
        }

        public static readonly string[] Kinds = { "Pictures", "Documents", "Videos", "Music", "Archives", "Other" };

        public static string KindOf(string ext)
        {
            switch (ext)
            {
                case "jpg": case "jpeg": case "png": case "gif": case "bmp": case "tif": case "tiff": case "heic": case "webp":
                case "raw": case "cr2": case "cr3": case "nef": case "arw": case "dng": case "psd": case "svg": case "ico":
                    return "Pictures";
                case "doc": case "docx": case "xls": case "xlsx": case "ppt": case "pptx": case "pdf": case "txt": case "rtf":
                case "odt": case "ods": case "odp": case "csv": case "md": case "pages": case "numbers": case "key": case "one":
                case "pst": case "msg": case "eml": case "epub": case "xml": case "json": case "html": case "htm":
                    return "Documents";
                case "mp4": case "mov": case "avi": case "mkv": case "wmv": case "m4v": case "mts": case "m2ts": case "3gp": case "webm":
                    return "Videos";
                case "mp3": case "wav": case "flac": case "m4a": case "aac": case "ogg": case "wma": case "opus":
                    return "Music";
                case "zip": case "7z": case "rar": case "tar": case "gz": case "iso": case "cab": case "bak":
                    return "Archives";
                default:
                    return "Other";
            }
        }

        // Which file system is on the volume: "NTFS", "FAT32", "FAT16", "FAT12", "exFAT", or null.
        public static string Detect(VolumeReader v)
        {
            byte[] b = v.Read(0, 512);
            string oem = Encoding.ASCII.GetString(b, 3, 8);
            if (oem == "NTFS    ") return "NTFS";
            if (oem == "EXFAT   ") return "exFAT";
            if (b[510] == 0x55 && b[511] == 0xAA)
            {
                int bps = U16(b, 11);
                if (bps >= 512 && bps <= 4096 && b[13] != 0 && U16(b, 14) != 0 && b[16] != 0)
                {
                    FatInfo f = FatInfo.Parse(b);
                    if (f != null) return f.Type;
                }
            }
            return null;
        }

        public static DeletedScan Scan(VolumeReader v, string drive, Progress progress, Func<bool> stop)
        {
            string fs = Detect(v);
            if (fs == null) throw new IOException(drive + " has no NTFS, FAT or exFAT file system that can be read. " +
                "If it is encrypted with BitLocker, unlock it first.");
            DeletedScan s;
            if (fs == "NTFS") s = NtfsScan(v, progress, stop);
            else if (fs == "exFAT") s = ExFatScan(v, progress, stop);
            else s = FatScan(v, progress, stop);
            CheckWiped(v, s, stop);
            s.Drive = drive;
            s.FileSystem = fs;
            s.VolumeSize = v.Length;
            s.Files.Sort(delegate(DeletedFile a, DeletedFile b)
            {
                int c = string.Compare(a.Folder, b.Folder, StringComparison.OrdinalIgnoreCase);
                return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            return s;
        }

        // SSDs (TRIM) and some USB sticks erase freed space soon after a delete: the file's clusters are free, but read
        // as zeros. A file whose start, middle and end are all zeros is marked as erased.
        private static void CheckWiped(VolumeReader v, DeletedScan s, Func<bool> stop)
        {
            byte[] b = new byte[4096];
            foreach (DeletedFile f in s.Files)
            {
                if (stop != null && stop()) return;
                if (f.Chance == 0 || f.Resident != null || f.LivePath != null || f.Runs.Count == 0 || f.Size < 64) continue;
                bool zero = true;
                long[] at = { 0, f.Size / 2, Math.Max(0, f.Size - 4096) };
                foreach (long o in at)
                {
                    long pos = Locate(f, o);
                    if (pos < 0) continue;
                    int n = (int)Math.Min(b.Length, f.Size - o);
                    v.Read(pos, b, 0, n);
                    for (int i = 0; i < n && zero; i++) if (b[i] != 0) zero = false;
                    if (!zero) break;
                }
                if (zero) { f.Chance = 0; f.Problem = "The drive has already erased it (SSDs do this after a delete)"; }
            }
        }

        // Volume byte offset of a file offset (-1 when it falls in a sparse or missing piece).
        private static long Locate(DeletedFile f, long offset)
        {
            foreach (ClusterRun r in f.Runs)
            {
                if (offset < r.Length) return r.Start < 0 ? -1 : r.Start + offset;
                offset -= r.Length;
            }
            return -1;
        }

        // Copies a deleted file's data to output. Returns the bytes written.
        public static long Recover(VolumeReader v, DeletedScan scan, DeletedFile f, Stream output, Func<bool> stop)
        {
            if (f.LivePath != null)
            {
                long n = 0;
                byte[] b = new byte[1 << 20];
                using (FileStream fs = new FileStream(f.LivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    for (int got; (got = fs.Read(b, 0, b.Length)) > 0; n += got)
                    {
                        if (stop != null && stop()) break;
                        output.Write(b, 0, got);
                    }
                return n;
            }
            if (f.Resident != null)
            {
                int n = (int)Math.Min(f.Resident.Length, f.Size);
                output.Write(f.Resident, 0, n);
                return n;
            }
            long left = f.Size, written = 0;
            byte[] buf = new byte[1 << 20];
            foreach (ClusterRun r in f.Runs)
            {
                long bytes = r.Length;
                long pos = r.Start;
                while (bytes > 0 && left > 0)
                {
                    if (stop != null && stop()) return written;
                    int n = (int)Math.Min(buf.Length, Math.Min(bytes, left));
                    if (pos < 0) Array.Clear(buf, 0, n);
                    else { v.Read(pos, buf, 0, n); pos += n; }
                    output.Write(buf, 0, n);
                    bytes -= n; left -= n; written += n;
                }
                if (left <= 0) break;
            }
            return written;
        }

        // The first bytes of a file, for a preview (null if it can't be read).
        public static byte[] Head(VolumeReader v, DeletedScan scan, DeletedFile f, int max)
        {
            int n = (int)Math.Min(max, f.Size);
            if (n <= 0) return new byte[0];
            MemoryStream m = new MemoryStream(n);
            LimitedStream l = new LimitedStream(m, n);
            try { Recover(v, scan, f, l, null); } catch (LimitedStream.Full) { }
            return m.ToArray();
        }

        private sealed class LimitedStream : Stream
        {
            public sealed class Full : Exception { }
            private readonly Stream inner; private long left;
            public LimitedStream(Stream s, long max) { inner = s; left = max; }
            public override void Write(byte[] b, int o, int c)
            {
                int n = (int)Math.Min(c, left);
                inner.Write(b, o, n); left -= n;
                if (left <= 0) throw new Full();
            }
            public override bool CanRead { get { return false; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return true; } }
            public override long Length { get { return inner.Length; } }
            public override long Position { get { return inner.Position; } set { } }
            public override void Flush() { }
            public override int Read(byte[] b, int o, int c) { throw new NotSupportedException(); }
            public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); }
            public override void SetLength(long v) { throw new NotSupportedException(); }
        }

        // What is in the drive's Recycle Bin ($Recycle.Bin\<user>\$I* describes each $R* item). Folders are listed
        // file by file. The drive must have a letter (it is read through the file system, not raw).
        public static List<DeletedFile> RecycleBin(string drive, Func<bool> stop)
        {
            List<DeletedFile> l = new List<DeletedFile>();
            string bin = drive.TrimEnd('\\') + "\\$Recycle.Bin";
            string[] users;
            try { users = Directory.GetDirectories(bin); } catch (Exception) { return l; }
            foreach (string u in users)
            {
                string[] infos;
                try { infos = Directory.GetFiles(u, "$I*"); } catch (Exception) { continue; }
                foreach (string info in infos)
                {
                    if (stop != null && stop()) return l;
                    string original; DateTime when;
                    if (!ReadRecycleInfo(info, out original, out when)) continue;
                    string item = System.IO.Path.Combine(u, "$R" + System.IO.Path.GetFileName(info).Substring(2));
                    string origFolder = System.IO.Path.GetDirectoryName(original) ?? "";
                    if (origFolder.Length >= 2 && origFolder[1] == ':') origFolder = origFolder.Substring(2);
                    if (File.Exists(item)) l.Add(BinFile(item, origFolder, System.IO.Path.GetFileName(original), when));
                    else if (Directory.Exists(item))
                    {
                        string top = origFolder.TrimEnd('\\') + "\\" + System.IO.Path.GetFileName(original);
                        try
                        {
                            foreach (string f in Directory.GetFiles(item, "*", SearchOption.AllDirectories))
                            {
                                string rel = System.IO.Path.GetDirectoryName(f).Substring(item.Length);
                                l.Add(BinFile(f, top + rel, System.IO.Path.GetFileName(f), when));
                                if (l.Count > 200000) return l;
                            }
                        }
                        catch (Exception) { }
                    }
                }
            }
            return l;
        }

        private static DeletedFile BinFile(string path, string folder, string name, DateTime when)
        {
            FileInfo fi = new FileInfo(path);
            return new DeletedFile
            {
                Name = name, Folder = folder.Length == 0 ? "\\" : folder, Size = fi.Length, Chance = 2, LivePath = path,
                Modified = fi.LastWriteTime
            };
        }

        // $I file: version 1 (Vista-8.1) = header, size, time, 260 chars; version 2 (Windows 10+) = header, size, time, length, name.
        internal static bool ReadRecycleInfo(string path, out string original, out DateTime deleted)
        {
            original = null; deleted = DateTime.MinValue;
            byte[] b;
            try { b = File.ReadAllBytes(path); } catch (Exception) { return false; }
            if (b.Length < 28) return false;
            long ver = U64(b, 0);
            deleted = FileTime(U64(b, 16));
            if (ver == 2 && b.Length >= 28)
            {
                int n = (int)U32(b, 24);
                if (n <= 0 || 28 + n * 2 > b.Length) return false;
                original = Encoding.Unicode.GetString(b, 28, n * 2).TrimEnd('\0');
            }
            else if (ver == 1 && b.Length >= 24 + 520)
                original = Encoding.Unicode.GetString(b, 24, 520).Split('\0')[0];
            else return false;
            return original.Length > 0;
        }

        // A name that Windows accepts, for the file written out.
        public static string SafeName(string name)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in name ?? "") sb.Append(c < 32 || "<>:\"/\\|?*".IndexOf(c) >= 0 ? '_' : c);
            string s = sb.ToString().Trim().TrimEnd('.');
            return s.Length == 0 ? "file" : s;
        }

        // ---- helpers --------------------------------------------------------------------------------------------------

        internal static int U16(byte[] b, int o) { return b[o] | (b[o + 1] << 8); }
        internal static uint U32(byte[] b, int o) { return (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24)); }
        internal static long U64(byte[] b, int o) { return (long)U32(b, o) | ((long)U32(b, o + 4) << 32); }

        private static DateTime FileTime(long ft)
        {
            if (ft <= 0 || ft > DateTime.MaxValue.ToFileTimeUtc()) return DateTime.MinValue;
            try { return DateTime.FromFileTimeUtc(ft).ToLocalTime(); } catch (ArgumentException) { return DateTime.MinValue; }
        }

        // Sets Chance from a "is this cluster used now" test.
        // used: is the cluster at this byte offset of the volume in use now.
        private static void Rate(DeletedFile f, long clusterSize, Func<long, bool> used, long volumeSize)
        {
            if (f.Resident != null || f.Size == 0) { if (f.Problem != null) f.Chance = 0; else f.Chance = 2; return; }
            long need = (f.Size + clusterSize - 1) / clusterSize, total = 0, busy = 0;
            foreach (ClusterRun r in f.Runs)
            {
                for (long i = 0; i * clusterSize < r.Length && total < need; i++, total++)
                {
                    if (r.Start < 0) continue;
                    long at = r.Start + i * clusterSize;
                    if (at + clusterSize > volumeSize || used(at)) busy++;
                    if (busy > 0 && total > 64 && busy < total) { busy = -1; break; }  // partly: enough to know
                }
                if (busy < 0) break;
            }
            if (f.Problem != null) { f.Chance = 0; return; }
            if (total < need) { f.Chance = 1; f.Problem = "Part of the file's location is gone"; return; }
            if (busy == 0) f.Chance = 2;
            else if (busy < 0 || busy < total) { f.Chance = 1; f.Problem = "Some of it was overwritten by newer files"; }
            else { f.Chance = 0; f.Problem = "Its space was reused by newer files"; }
        }

        // ================================================================================================================
        //  NTFS
        // ================================================================================================================

        private sealed class MftEntry
        {
            public string Name; public int NameSpace = 99; public long Parent = -1; public int ParentSeq;
            public int Seq; public bool InUse, IsDir; public long Size = -1; public DateTime Modified = DateTime.MinValue;
            public byte[] Resident; public List<KeyValuePair<long, List<ClusterRun>>> Data; public string Problem;
            public bool HasData;
        }

        private static DeletedScan NtfsScan(VolumeReader v, Progress progress, Func<bool> stop)
        {
            byte[] boot = v.Read(0, 512);
            int bps = U16(boot, 11);
            int spcRaw = boot[13];
            long spc = spcRaw <= 0x80 ? spcRaw : 1L << (256 - spcRaw);
            long cs = bps * spc;
            long mftLcn = U64(boot, 0x30);
            int cpr = (sbyte)boot[0x40];
            int recSize = cpr > 0 ? (int)(cpr * cs) : 1 << (-cpr);
            if (bps < 512 || cs <= 0 || recSize < 512 || recSize > 65536) throw new IOException("The NTFS boot sector looks damaged.");

            DeletedScan scan = new DeletedScan { ClusterSize = cs };
            long clusterCount = v.Length / cs;

            // $MFT's own record says where the rest of the MFT is.
            byte[] rec0 = v.Read(mftLcn * cs, recSize);
            if (!Fixup(rec0, bps)) throw new IOException("The first record of the NTFS file table can't be read.");
            MftEntry self = ParseRecord(rec0, cs);
            if (self == null || self.Data == null || self.Data.Count == 0) throw new IOException("The NTFS file table can't be located.");
            List<ClusterRun> mftRuns = Join(self.Data);
            long mftBytes = self.Size > 0 ? self.Size : 0;
            if (mftBytes == 0) foreach (ClusterRun r in mftRuns) mftBytes += r.Length;
            long records = mftBytes / recSize;

            Dictionary<long, MftEntry> all = new Dictionary<long, MftEntry>();
            Dictionary<long, List<KeyValuePair<long, List<ClusterRun>>>> extData = new Dictionary<long, List<KeyValuePair<long, List<ClusterRun>>>>();
            byte[] rec = new byte[recSize];
            long index = 0;
            int lastPct = -1, found = 0;
            foreach (ClusterRun r in mftRuns)
            {
                if (r.Start < 0) { index += r.Length / recSize; continue; }
                long bytes = r.Length;
                for (long off = 0; off + recSize <= bytes && index < records; off += recSize, index++)
                {
                    if (stop != null && stop()) { scan.Note = "Stopped early"; index = records; break; }
                    v.Read(r.Start + off, rec, 0, recSize);
                    scan.Scanned++;
                    if (rec[0] != 'F' || rec[1] != 'I' || rec[2] != 'L' || rec[3] != 'E') continue;
                    if (!Fixup(rec, bps)) continue;
                    long baseRef = U64(rec, 0x20) & 0xFFFFFFFFFFFFL;
                    MftEntry e = ParseRecord(rec, cs);
                    if (e == null) continue;
                    if (baseRef != 0)
                    {
                        if (e.Data != null)
                        {
                            List<KeyValuePair<long, List<ClusterRun>>> l;
                            if (!extData.TryGetValue(baseRef, out l)) extData[baseRef] = l = new List<KeyValuePair<long, List<ClusterRun>>>();
                            l.AddRange(e.Data);
                        }
                        continue;
                    }
                    if (e.InUse && !e.IsDir && index != 6) continue;   // live files: not needed (folders give the paths)
                    e.Resident = e.InUse && index != 6 ? null : e.Resident;
                    all[index] = e;
                    if (!e.InUse && !e.IsDir && e.Name != null) found++;
                    int pct = (int)(index * 90 / Math.Max(1, records));
                    if (pct != lastPct && progress != null) { lastPct = pct; progress(pct, found); }
                }
            }

            // $Bitmap (record 6): which clusters are in use now.
            byte[] bitmap = null;
            MftEntry bm;
            if (all.TryGetValue(6, out bm))
            {
                if (bm.Resident != null) bitmap = bm.Resident;
                else if (bm.Data != null)
                {
                    DeletedFile tmp = new DeletedFile { Size = bm.Size > 0 ? bm.Size : (clusterCount + 7) / 8, Runs = Join(bm.Data) };
                    if (tmp.Size < 256L * 1024 * 1024)
                    {
                        MemoryStream ms = new MemoryStream();
                        Recover(v, scan, tmp, ms, null);
                        bitmap = ms.ToArray();
                    }
                }
            }
            Func<long, bool> used = delegate(long at)
            {
                if (bitmap == null) return false;
                long c = at / cs, b = c >> 3;
                return b >= bitmap.LongLength || (bitmap[b] & (1 << (int)(c & 7))) != 0;
            };

            Dictionary<long, string> folders = new Dictionary<long, string>();
            foreach (KeyValuePair<long, MftEntry> kv in all)
            {
                MftEntry e = kv.Value;
                if (e.InUse || e.IsDir || e.Name == null || kv.Key < 24) continue;
                if (e.Name.StartsWith("$", StringComparison.Ordinal) && e.Parent == 11) continue;   // $Extend metadata
                List<KeyValuePair<long, List<ClusterRun>>> ext;
                if (extData.TryGetValue(kv.Key, out ext)) { if (e.Data == null) e.Data = new List<KeyValuePair<long, List<ClusterRun>>>(); e.Data.AddRange(ext); }
                DeletedFile f = new DeletedFile
                {
                    Id = kv.Key, Name = e.Name, Size = Math.Max(0, e.Size), Modified = e.Modified,
                    Resident = e.Resident, Problem = e.Problem, Chance = -1,
                    Folder = FolderOf(all, folders, e.Parent, e.ParentSeq, 0)
                };
                if (e.Data != null) f.Runs = Join(e.Data);
                if (!e.HasData) { f.Problem = f.Problem ?? "Its data record is gone"; }
                Rate(f, cs, used, v.Length);
                scan.Files.Add(f);
            }
            if (progress != null) progress(100, scan.Files.Count);
            return scan;
        }

        private static string FolderOf(Dictionary<long, MftEntry> all, Dictionary<long, string> cache, long parent, int seq, int depth)
        {
            if (parent == 5) return "\\";
            string key;
            if (cache.TryGetValue(parent, out key)) return key;
            MftEntry p;
            string result;
            if (depth > 64 || parent < 0 || !all.TryGetValue(parent, out p) || p.Name == null || !p.IsDir || (seq != 0 && p.Seq != seq && p.Seq != seq + 1))
                result = "\\(folder gone)";
            else
                result = FolderOf(all, cache, p.Parent, p.ParentSeq, depth + 1).TrimEnd('\\') + "\\" + p.Name;
            cache[parent] = result;
            return result;
        }

        private static List<ClusterRun> Join(List<KeyValuePair<long, List<ClusterRun>>> parts)
        {
            parts.Sort(delegate(KeyValuePair<long, List<ClusterRun>> a, KeyValuePair<long, List<ClusterRun>> b) { return a.Key.CompareTo(b.Key); });
            List<ClusterRun> l = new List<ClusterRun>();
            foreach (KeyValuePair<long, List<ClusterRun>> p in parts) l.AddRange(p.Value);
            return l;
        }

        // Applies the update sequence array; false if a sector was torn.
        private static bool Fixup(byte[] rec, int bps)
        {
            int usaOff = U16(rec, 4), usaCount = U16(rec, 6);
            if (usaOff + usaCount * 2 > rec.Length || usaCount < 2) return false;
            int sector = Math.Min(bps, rec.Length / (usaCount - 1));
            for (int i = 1; i < usaCount; i++)
            {
                int end = i * sector - 2;
                if (end + 1 >= rec.Length) break;
                if (rec[end] != rec[usaOff] || rec[end + 1] != rec[usaOff + 1]) return false;
                rec[end] = rec[usaOff + i * 2];
                rec[end + 1] = rec[usaOff + i * 2 + 1];
            }
            return true;
        }

        private static MftEntry ParseRecord(byte[] rec, long clusterSize)
        {
            int flags = U16(rec, 0x16);
            MftEntry e = new MftEntry { InUse = (flags & 1) != 0, IsDir = (flags & 2) != 0, Seq = U16(rec, 0x10) };
            int at = U16(rec, 0x14);
            int used = (int)Math.Min(U32(rec, 0x18), (uint)rec.Length);
            int guard = 0;
            while (at + 16 <= used && guard++ < 64)
            {
                uint type = U32(rec, at);
                if (type == 0xFFFFFFFF) break;
                int len = (int)U32(rec, at + 4);
                if (len < 16 || at + len > rec.Length) break;
                bool nonres = rec[at + 8] != 0;
                int nameLen = rec[at + 9];
                int aflags = U16(rec, at + 0x0C);
                if (type == 0x10 && !nonres)
                {
                    int co = at + U16(rec, at + 0x14);
                    if (co + 0x10 <= at + len) e.Modified = FileTime(U64(rec, co + 0x08));
                }
                else if (type == 0x30 && !nonres)
                {
                    int co = at + U16(rec, at + 0x14);
                    if (co + 0x42 <= at + len)
                    {
                        int n = rec[co + 0x40], ns = rec[co + 0x41];
                        int rank = ns == 1 || ns == 3 ? 0 : ns == 0 ? 1 : 2;   // Win32 > POSIX > DOS 8.3
                        if (co + 0x42 + n * 2 <= at + len && rank < e.NameSpace)
                        {
                            e.NameSpace = rank;
                            e.Name = Encoding.Unicode.GetString(rec, co + 0x42, n * 2);
                            long pref = U64(rec, co);
                            e.Parent = pref & 0xFFFFFFFFFFFFL;
                            e.ParentSeq = (int)((ulong)pref >> 48);
                            if (e.Size < 0) e.Size = U64(rec, co + 0x30);
                            if (e.Modified == DateTime.MinValue) e.Modified = FileTime(U64(rec, co + 0x10));
                        }
                    }
                }
                else if (type == 0x80 && nameLen == 0)
                {
                    e.HasData = true;
                    if ((aflags & 0x0001) != 0) e.Problem = "It was compressed by Windows";
                    if ((aflags & 0x4000) != 0) e.Problem = "It was encrypted by Windows (EFS)";
                    if (!nonres)
                    {
                        int clen = (int)U32(rec, at + 0x10), co = at + U16(rec, at + 0x14);
                        if (co + clen <= at + len) { e.Resident = new byte[clen]; Buffer.BlockCopy(rec, co, e.Resident, 0, clen); e.Size = clen; }
                    }
                    else
                    {
                        long startVcn = U64(rec, at + 0x10);
                        if (startVcn == 0) e.Size = U64(rec, at + 0x30);
                        List<ClusterRun> runs = DecodeRuns(rec, at + U16(rec, at + 0x20), at + len, clusterSize);
                        if (e.Data == null) e.Data = new List<KeyValuePair<long, List<ClusterRun>>>();
                        e.Data.Add(new KeyValuePair<long, List<ClusterRun>>(startVcn, runs));
                    }
                }
                at += len;
            }
            return e;
        }

        internal static List<ClusterRun> DecodeRuns(byte[] b, int at, int end, long clusterSize)
        {
            List<ClusterRun> l = new List<ClusterRun>();
            long lcn = 0;
            while (at < end && b[at] != 0)
            {
                int h = b[at++];
                int ls = h & 0x0F, os = h >> 4;
                if (ls == 0 || ls > 8 || os > 8 || at + ls + os > end) break;
                long count = 0;
                for (int i = 0; i < ls; i++) count |= (long)b[at + i] << (8 * i);
                at += ls;
                if (os == 0) { l.Add(new ClusterRun(-1, count * clusterSize)); continue; }
                long delta = 0;
                for (int i = 0; i < os; i++) delta |= (long)b[at + i] << (8 * i);
                if ((b[at + os - 1] & 0x80) != 0) delta |= -1L << (8 * os);
                at += os;
                lcn += delta;
                l.Add(new ClusterRun(lcn * clusterSize, count * clusterSize));
            }
            return l;
        }

        // ================================================================================================================
        //  FAT12 / FAT16 / FAT32
        // ================================================================================================================

        private sealed class FatInfo
        {
            public string Type; public int Bps; public long Cs; public long FatStart, FatSize, RootStart, RootBytes, DataStart, Clusters;
            public uint RootCluster;

            public static FatInfo Parse(byte[] b)
            {
                FatInfo f = new FatInfo();
                f.Bps = U16(b, 11);
                f.Cs = (long)f.Bps * b[13];
                long reserved = U16(b, 14);
                int fats = b[16];
                int rootEntries = U16(b, 17);
                long total = U16(b, 19); if (total == 0) total = U32(b, 32);
                long fatSecs = U16(b, 22); if (fatSecs == 0) fatSecs = U32(b, 36);
                if (fatSecs == 0 || total == 0) return null;
                long rootSecs = (rootEntries * 32L + f.Bps - 1) / f.Bps;
                f.FatStart = reserved * f.Bps;
                f.FatSize = fatSecs * f.Bps;
                f.RootStart = (reserved + fats * fatSecs) * f.Bps;
                f.RootBytes = rootSecs * f.Bps;
                f.DataStart = f.RootStart + f.RootBytes;
                f.Clusters = (total * f.Bps - f.DataStart) / f.Cs;
                f.Type = f.Clusters < 4085 ? "FAT12" : f.Clusters < 65525 ? "FAT16" : "FAT32";
                if (f.Type == "FAT32") { f.RootCluster = U32(b, 44); f.RootBytes = 0; }
                return f;
            }

            public long Offset(long cluster) { return DataStart + (cluster - 2) * Cs; }
        }

        private static uint FatNext(byte[] fat, FatInfo f, long c)
        {
            if (f.Type == "FAT32") { long o = c * 4; return o + 4 <= fat.LongLength ? U32(fat, (int)o) & 0x0FFFFFFF : 0x0FFFFFFF; }
            if (f.Type == "FAT16") { long o = c * 2; return o + 2 <= fat.LongLength ? (uint)U16(fat, (int)o) : 0xFFFF; }
            long p = c + c / 2;
            if (p + 2 > fat.LongLength) return 0xFFF;
            int v = U16(fat, (int)p);
            return (uint)((c & 1) != 0 ? v >> 4 : v & 0xFFF);
        }

        private static bool FatEnd(FatInfo f, uint n)
        {
            return n < 2 || (f.Type == "FAT32" ? n >= 0x0FFFFFF7 : f.Type == "FAT16" ? n >= 0xFFF7 : n >= 0xFF7);
        }

        private static DeletedScan FatScan(VolumeReader v, Progress progress, Func<bool> stop)
        {
            FatInfo f = FatInfo.Parse(v.Read(0, 512));
            if (f == null || f.FatSize > 512L * 1024 * 1024) throw new IOException("The FAT boot sector looks damaged.");
            byte[] fat = v.Read(f.FatStart, (int)f.FatSize);
            DeletedScan scan = new DeletedScan { ClusterSize = f.Cs };
            Func<long, bool> used = delegate(long at) { return FatNext(fat, f, (at - f.DataStart) / f.Cs + 2) != 0; };

            // Each folder to read: (byte ranges, path, deleted?)
            Queue<KeyValuePair<List<KeyValuePair<long, long>>, string>> todo = new Queue<KeyValuePair<List<KeyValuePair<long, long>>, string>>();
            HashSet<long> seen = new HashSet<long>();
            List<KeyValuePair<long, long>> root = new List<KeyValuePair<long, long>>();
            if (f.Type == "FAT32") root = ChainRanges(fat, f, f.RootCluster, seen);
            else root.Add(new KeyValuePair<long, long>(f.RootStart, f.RootBytes));
            todo.Enqueue(new KeyValuePair<List<KeyValuePair<long, long>>, string>(root, "\\"));
            // Windows deletes a folder by marking only the folder's own entry: what is inside still looks in use.
            HashSet<string> gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int folders = 0;
            while (todo.Count > 0)
            {
                if (stop != null && stop()) { scan.Note = "Stopped early"; break; }
                if (++folders > 200000) break;
                KeyValuePair<List<KeyValuePair<long, long>>, string> d = todo.Dequeue();
                byte[] dir = ReadRanges(v, d.Key, 8 * 1024 * 1024);
                List<string> lfn = new List<string>();
                for (int o = 0; o + 32 <= dir.Length; o += 32)
                {
                    scan.Scanned++;
                    byte first = dir[o];
                    TraceEntry(d.Value, dir, o);
                    if (first == 0) break;   // end of the folder
                    int attr = dir[o + 11];
                    if (gone.Contains(d.Value) && (attr & 0xC0) != 0) break;   // past the end of a deleted folder
                    if (attr == 0x0F) { lfn.Add(LfnPart(dir, o)); continue; }
                    string longName = LongName(lfn, dir, o);
                    lfn.Clear();
                    if ((attr & 0x08) != 0) continue;                       // volume label
                    string shortName = ShortName(dir, o);
                    if (shortName == "." || shortName == "..") continue;
                    long cluster = U16(dir, o + 26) | (f.Type == "FAT32" ? (long)U16(dir, o + 20) << 16 : 0);
                    long size = U32(dir, o + 28);
                    bool isDir = (attr & 0x10) != 0;
                    bool deleted = first == 0xE5 || gone.Contains(d.Value);
                    string name = longName ?? (first == 0xE5 ? "_" + shortName.Substring(1) : shortName);
                    if (isDir)
                    {
                        if (cluster < 2 || cluster >= f.Clusters + 2 || seen.Contains(cluster)) continue;
                        string p = d.Value.TrimEnd('\\') + "\\" + name;
                        List<KeyValuePair<long, long>> ranges;
                        if (deleted)
                        {
                            // its cluster chain is gone: read on from the first cluster (an end marker or junk stops it)
                            seen.Add(cluster);
                            gone.Add(p);
                            ranges = new List<KeyValuePair<long, long>>();
                            for (long k = 0; k < 8 && cluster + k < f.Clusters + 2; k++)
                                ranges.Add(new KeyValuePair<long, long>(f.Offset(cluster + k), f.Cs));
                        }
                        else ranges = ChainRanges(fat, f, cluster, seen);
                        todo.Enqueue(new KeyValuePair<List<KeyValuePair<long, long>>, string>(ranges, p));
                        continue;
                    }
                    if (!deleted) continue;
                    if (name.Length == 0 || (cluster != 0 && (cluster < 2 || cluster >= f.Clusters + 2)) || size > 0xFFFFFFFFL) continue;
                    DeletedFile df = new DeletedFile
                    {
                        Id = d.Key.Count > 0 ? d.Key[0].Key + o : o, Name = name, Folder = d.Value, Size = size,
                        Modified = DosTime(U16(dir, o + 24), U16(dir, o + 22)), Chance = -1
                    };
                    if (size > 0)
                    {
                        if (cluster == 0) df.Problem = "Its location was erased";
                        else df.Runs.Add(new ClusterRun(f.Offset(cluster), (size + f.Cs - 1) / f.Cs * f.Cs));
                    }
                    Rate(df, f.Cs, used, v.Length);
                    scan.Files.Add(df);
                }
                if (progress != null) progress(Math.Min(95, folders), scan.Files.Count);
            }
            if (progress != null) progress(100, scan.Files.Count);
            return scan;
        }

        private static List<KeyValuePair<long, long>> ChainRanges(byte[] fat, FatInfo f, long c, HashSet<long> seen)
        {
            List<KeyValuePair<long, long>> l = new List<KeyValuePair<long, long>>();
            int guard = 0;
            while (c >= 2 && c < f.Clusters + 2 && guard++ < 65536 && seen.Add(c))
            {
                l.Add(new KeyValuePair<long, long>(f.Offset(c), f.Cs));
                uint n = FatNext(fat, f, c);
                if (FatEnd(f, n)) break;
                c = n;
            }
            return l;
        }

        private static byte[] ReadRanges(VolumeReader v, List<KeyValuePair<long, long>> ranges, long max)
        {
            MemoryStream m = new MemoryStream();
            foreach (KeyValuePair<long, long> r in ranges)
            {
                long n = Math.Min(r.Value, max - m.Length);
                if (n <= 0) break;
                byte[] b = v.Read(r.Key, (int)n);
                m.Write(b, 0, b.Length);
            }
            return m.ToArray();
        }

        private static string LfnPart(byte[] d, int o)
        {
            StringBuilder sb = new StringBuilder();
            int[] at = { 1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30 };
            foreach (int a in at)
            {
                char c = (char)U16(d, o + a);
                if (c == 0 || c == 0xFFFF) break;
                sb.Append(c);
            }
            return sb.ToString();
        }

        // The long name stored before a short entry, if its checksum fits (the first byte of a deleted short name is
        // gone, so every value is tried).
        private static string LongName(List<string> parts, byte[] d, int o)
        {
            if (parts.Count == 0) return null;
            int lfnStart = o - parts.Count * 32;
            byte want = d[lfnStart + 13];
            for (int i = 0; i < parts.Count; i++) if (d[lfnStart + i * 32 + 13] != want) return null;
            byte[] sn = new byte[11];
            Buffer.BlockCopy(d, o, sn, 0, 11);
            bool ok = false;
            for (int first = 0; first < 256 && !ok; first++)
            {
                if (d[o] != 0xE5 && first != d[o]) continue;
                sn[0] = (byte)first;
                byte sum = 0;
                for (int i = 0; i < 11; i++) sum = (byte)(((sum & 1) << 7) + (sum >> 1) + sn[i]);
                ok = sum == want;
            }
            if (!ok) return null;
            StringBuilder sb = new StringBuilder();
            for (int i = parts.Count - 1; i >= 0; i--) sb.Append(parts[i]);   // stored last part first
            return sb.ToString();
        }

        // Byte 12 bits 3/4: Windows shows the base / extension in lower case (names like "video.mp4" get no long name).
        private static string ShortName(byte[] d, int o)
        {
            string n = Encoding.GetEncoding(437).GetString(d, o, 8).TrimEnd(' ');
            string e = Encoding.GetEncoding(437).GetString(d, o + 8, 3).TrimEnd(' ');
            if ((d[o + 12] & 0x08) != 0) n = n.ToLowerInvariant();
            if ((d[o + 12] & 0x10) != 0) e = e.ToLowerInvariant();
            return e.Length > 0 ? n + "." + e : n;
        }

        private static DateTime DosTime(int date, int time)
        {
            try
            {
                int y = 1980 + (date >> 9), m = (date >> 5) & 15, dd = date & 31;
                if (m < 1 || m > 12 || dd < 1) return DateTime.MinValue;
                return new DateTime(y, m, dd, time >> 11, (time >> 5) & 63, Math.Min(59, (time & 31) * 2));
            }
            catch (ArgumentException) { return DateTime.MinValue; }
        }

        // ================================================================================================================
        //  exFAT
        // ================================================================================================================

        private static DeletedScan ExFatScan(VolumeReader v, Progress progress, Func<bool> stop)
        {
            byte[] b = v.Read(0, 512);
            long bps = 1L << b[108], cs = bps << b[109];
            long fatOff = U32(b, 80) * bps, heapOff = U32(b, 88) * bps;
            long clusters = U32(b, 92);
            uint rootCl = U32(b, 96);
            if (b[108] < 9 || b[108] > 12 || b[109] > 25 || clusters == 0) throw new IOException("The exFAT boot sector looks damaged.");
            DeletedScan scan = new DeletedScan { ClusterSize = cs };

            Func<long, long> off = delegate(long c) { return heapOff + (c - 2) * cs; };
            Func<long, uint> next = delegate(long c)
            {
                byte[] e = v.Read(fatOff + c * 4, 4);
                return U32(e, 0);
            };
            Func<long, bool, long, List<KeyValuePair<long, long>>> chain = delegate(long c, bool contiguous, long len)
            {
                List<KeyValuePair<long, long>> l = new List<KeyValuePair<long, long>>();
                if (contiguous) { l.Add(new KeyValuePair<long, long>(off(c), Math.Max(cs, (len + cs - 1) / cs * cs))); return l; }
                int guard = 0;
                while (c >= 2 && c < clusters + 2 && guard++ < 65536)
                {
                    l.Add(new KeyValuePair<long, long>(off(c), cs));
                    uint n = next(c);
                    if (n < 2 || n >= 0xFFFFFFF7) break;
                    c = n;
                }
                return l;
            };

            byte[] bitmap = null;
            Queue<KeyValuePair<List<KeyValuePair<long, long>>, string>> todo = new Queue<KeyValuePair<List<KeyValuePair<long, long>>, string>>();
            todo.Enqueue(new KeyValuePair<List<KeyValuePair<long, long>>, string>(chain(rootCl, false, 0), "\\"));
            HashSet<long> seenDirs = new HashSet<long> { rootCl };
            HashSet<string> gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // as for FAT
            List<DeletedFile> pending = new List<DeletedFile>();
            int folders = 0;
            while (todo.Count > 0)
            {
                if (stop != null && stop()) { scan.Note = "Stopped early"; break; }
                if (++folders > 200000) break;
                KeyValuePair<List<KeyValuePair<long, long>>, string> d = todo.Dequeue();
                byte[] dir = ReadRanges(v, d.Key, 64 * 1024 * 1024);
                for (int o = 0; o + 32 <= dir.Length; o += 32)
                {
                    scan.Scanned++;
                    int t = dir[o];
                    TraceEntry(d.Value, dir, o);
                    if (t == 0) break;
                    if (t == 0x81 && bitmap == null && d.Value == "\\")
                    {
                        long bc = U32(dir, o + 20), blen = U64(dir, o + 24);
                        if (blen > 0 && blen < 512L * 1024 * 1024) bitmap = ReadRanges(v, chain(bc, false, blen), blen);
                        continue;
                    }
                    if ((t & 0x7F) != 0x05) continue;   // file entry (in use 0x85, deleted 0x05)
                    bool setDeleted = t == 0x05;
                    int sec = dir[o + 1];
                    if (sec < 2 || o + (sec + 1) * 32 > dir.Length) continue;
                    int so = o + 32;
                    if ((dir[so] & 0x7F) != 0x40) continue;
                    // a deleted set must be deleted throughout; a live set live throughout
                    bool mixed = false;
                    for (int k = 1; k <= sec; k++) if (((dir[o + k * 32] & 0x80) != 0) == setDeleted) mixed = true;
                    if (mixed) continue;
                    bool deleted = setDeleted || gone.Contains(d.Value);
                    int attr = U16(dir, o + 4);
                    int flags = dir[so + 1], nameLen = dir[so + 3];
                    long validLen = U64(dir, so + 8), dataLen = U64(dir, so + 24);
                    long first = U32(dir, so + 20);
                    StringBuilder name = new StringBuilder();
                    for (int k = 2; k <= sec && name.Length < nameLen; k++)
                    {
                        int no = o + k * 32;
                        if ((dir[no] & 0x7F) != 0x41) break;
                        for (int ci = 0; ci < 15 && name.Length < nameLen; ci++) name.Append((char)U16(dir, no + 2 + ci * 2));
                    }
                    string nm = name.ToString();
                    bool isDir = (attr & 0x10) != 0;
                    bool noChain = (flags & 2) != 0;
                    o += sec * 32;
                    if (nm.Length == 0) continue;
                    if (isDir)
                    {
                        if (first < 2 || first >= clusters + 2 || !seenDirs.Add(first)) continue;
                        List<KeyValuePair<long, long>> r = deleted || noChain ? chain(first, true, Math.Max(dataLen, cs)) : chain(first, false, 0);
                        string sub = d.Value.TrimEnd('\\') + "\\" + nm;
                        if (deleted) gone.Add(sub);
                        todo.Enqueue(new KeyValuePair<List<KeyValuePair<long, long>>, string>(r, sub));
                        continue;
                    }
                    if (!deleted) continue;
                    DeletedFile df = new DeletedFile
                    {
                        Id = (d.Key.Count > 0 ? d.Key[0].Key : 0) + o, Name = nm, Folder = d.Value, Size = dataLen,
                        Modified = ExTime(U32(dir, o - sec * 32 + 12)), Chance = -1
                    };
                    if (dataLen > 0)
                    {
                        if (first < 2 || first >= clusters + 2) df.Problem = "Its location was erased";
                        else df.Runs.Add(new ClusterRun(off(first), (dataLen + cs - 1) / cs * cs));
                    }
                    df.Chance = noChain ? -1 : -2;   // -2: was not marked contiguous, may be in pieces
                    pending.Add(df);
                }
                if (progress != null) progress(Math.Min(95, folders), pending.Count);
            }

            Func<long, bool> used = delegate(long at)
            {
                if (bitmap == null) return false;
                long i = (at - heapOff) / cs;
                if (i < 0) return true;
                return (i >> 3) >= bitmap.LongLength || (bitmap[i >> 3] & (1 << (int)(i & 7))) != 0;
            };
            foreach (DeletedFile df in pending)
            {
                bool frag = df.Chance == -2;
                Rate(df, cs, used, v.Length);
                if (frag && df.Chance == 2 && df.Size > cs) { df.Chance = 1; df.Problem = "It may have been stored in pieces"; }
            }
            scan.Files.AddRange(pending);
            if (progress != null) progress(100, scan.Files.Count);
            return scan;
        }

        private static DateTime ExTime(uint ts)
        {
            return DosTime((int)(ts >> 16), (int)(ts & 0xFFFF));
        }
    }
}
