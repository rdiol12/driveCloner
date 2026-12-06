// ImageHiveReader - pull registry hive files (SAM, SYSTEM) straight out of a disk image
// (.vhd fixed, or raw .img/.dd) by parsing the partition table + NTFS. No mounting, no copy,
// and the image file is opened READ-ONLY and never modified.
//
// Supports: MBR and GPT partitioning; NTFS volumes; resident and non-resident attributes;
// $ATTRIBUTE_LIST (so big directories like System32 and fragmented files resolve correctly).
// Not supported: .vhdx container, dynamic VHDs, BitLocker-encrypted volumes.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DriveCloner
{
    internal static class ImageHiveReader
    {
        // Extracts SAM and SYSTEM to outDir; returns their paths. Throws if no Windows volume is found.
        public static void ExtractHives(string imagePath, string outDir, out string samPath, out string sysPath)
        {
            string sw;
            ExtractHives(imagePath, outDir, out samPath, out sysPath, out sw, false);
        }

        // Also extracts SOFTWARE when includeSoftware is true - needed to read an image's sysprep / ImageState.
        public static void ExtractHives(string imagePath, string outDir, out string samPath, out string sysPath, out string softwarePath, bool includeSoftware)
        {
            using (FileStream fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                long dataLen = DiskDataLength(imagePath, fs);
                Reader rd = new Reader(fs);

                string found = null;
                Ntfs ntfs = null;
                foreach (long partOff in PartitionOffsets(rd, dataLen))
                {
                    byte[] boot = new byte[512];
                    if (rd.Read(partOff, boot, 0, 512) != 512) continue;
                    if (Encoding.ASCII.GetString(boot, 3, 4) != "NTFS") continue;
                    try
                    {
                        Ntfs n = new Ntfs(rd, partOff);
                        byte[] probe = n.ReadFile(@"Windows\System32\config\SAM");
                        if (probe != null) { ntfs = n; found = "ok"; break; }
                    }
                    catch (Exception) { }
                }
                if (ntfs == null || found == null)
                    throw new IOException("No readable NTFS Windows volume (\\Windows\\System32\\config\\SAM) was found in " +
                        Path.GetFileName(imagePath) + ". If it is a .vhdx, dynamic VHD, or BitLocker-encrypted, this reader cannot open it.");

                Directory.CreateDirectory(outDir);
                samPath = WriteHiveWithLogs(ntfs, outDir, "SAM");
                sysPath = WriteHiveWithLogs(ntfs, outDir, "SYSTEM");
                softwarePath = includeSoftware ? WriteHiveWithLogs(ntfs, outDir, "SOFTWARE") : null;
            }
        }

        // Writes the hive plus its transaction logs (.LOG1/.LOG2) under the same base name, so RegLoadKey can
        // RECOVER a "dirty" hive - one captured from a running system, where the two sequence numbers differ -
        // instead of failing with 1009 (ERROR_BADDB). The hive is named exactly SAM/SYSTEM so the kernel finds
        // "<path>.LOG1"/".LOG2" next to it.
        private static string WriteHiveWithLogs(Ntfs ntfs, string outDir, string name)
        {
            byte[] hive = ntfs.ReadFile(@"Windows\System32\config\" + name);
            if (hive == null) throw new IOException("Could not read the " + name + " hive from the image.");
            string path = Path.Combine(outDir, name);
            File.WriteAllBytes(path, hive);
            string[] logExts = { ".LOG1", ".LOG2", ".LOG" };
            foreach (string ext in logExts)
            {
                try
                {
                    byte[] lb = ntfs.ReadFile(@"Windows\System32\config\" + name + ext);
                    if (lb != null) File.WriteAllBytes(path + ext, lb);
                }
                catch (Exception) { }
            }
            return path;
        }

        // Logical disk size inside the file: a fixed .vhd is raw data + a 512-byte footer; raw images are the whole file.
        private static long DiskDataLength(string imagePath, FileStream fs)
        {
            string ext = Path.GetExtension(imagePath).ToLowerInvariant();
            if (ext == ".vhd" && fs.Length >= 512)
            {
                byte[] f = new byte[512];
                fs.Position = fs.Length - 512;
                int got = 0; while (got < 512) { int k = fs.Read(f, got, 512 - got); if (k <= 0) break; got += k; }
                if (got == 512 && Encoding.ASCII.GetString(f, 0, 8) == "conectix")
                    return fs.Length - 512;
            }
            return fs.Length;
        }

        // ---- raw reader ----
        private sealed class Reader
        {
            private readonly FileStream fs;
            public Reader(FileStream fs) { this.fs = fs; }
            public int Read(long offset, byte[] buf, int dst, int count)
            {
                fs.Position = offset;
                int total = 0;
                while (total < count)
                {
                    int k = fs.Read(buf, dst + total, count - total);
                    if (k <= 0) break;
                    total += k;
                }
                return total;
            }
            public byte[] Read(long offset, int count)
            {
                byte[] b = new byte[count];
                Read(offset, b, 0, count);
                return b;
            }
        }

        // ---- partition table ----
        private static List<long> PartitionOffsets(Reader rd, long dataLen)
        {
            List<long> list = new List<long>();
            byte[] mbr = rd.Read(0, 512);
            if (!(mbr[510] == 0x55 && mbr[511] == 0xAA)) return list;
            // Try 512-byte sectors first, then 4096 (4Kn disks). The NTFS/\Windows probe filters wrong offsets.
            CollectPartitions(rd, mbr, dataLen, 512, list);
            CollectPartitions(rd, mbr, dataLen, 4096, list);
            return list;
        }

        private static void CollectPartitions(Reader rd, byte[] mbr, long dataLen, int sec, List<long> list)
        {
            bool gpt = false;
            for (int e = 0; e < 4; e++)
                if (mbr[446 + e * 16 + 4] == 0xEE) gpt = true;

            if (gpt)
            {
                byte[] hdr = rd.Read(sec, 512);
                if (Encoding.ASCII.GetString(hdr, 0, 8) == "EFI PART")
                {
                    long entryLba = (long)U64(hdr, 72);
                    int num = (int)U32(hdr, 80);
                    int esize = (int)U32(hdr, 84);
                    if (num > 0 && num < 1024 && esize >= 128 && esize < 4096)
                    {
                        byte[] ents = rd.Read(entryLba * sec, num * esize);
                        for (int i = 0; i < num; i++)
                        {
                            int o = i * esize;
                            bool empty = true;
                            for (int j = 0; j < 16; j++) if (ents[o + j] != 0) { empty = false; break; }
                            if (empty) continue;
                            long startLba = (long)U64(ents, o + 32);
                            long off = startLba * sec;
                            if (startLba > 0 && off < dataLen && !list.Contains(off)) list.Add(off);
                        }
                    }
                }
            }
            else
            {
                for (int e = 0; e < 4; e++)
                {
                    int o = 446 + e * 16;
                    byte type = mbr[o + 4];
                    long startLba = U32(mbr, o + 8);
                    long off = startLba * sec;
                    if (type != 0 && startLba > 0 && off < dataLen && !list.Contains(off)) list.Add(off);
                }
            }
        }

        // ---- NTFS ----
        private sealed class Run { public long Length; public long Lcn; public bool Sparse; }

        private sealed class Ntfs
        {
            private readonly Reader rd;
            private readonly long partOff;
            private readonly int bytesPerSector;
            private readonly long clusterSize;
            private readonly int mftRecordSize;
            private readonly List<Run> mftRuns;

            public Ntfs(Reader rd, long partOff)
            {
                this.rd = rd;
                this.partOff = partOff;
                byte[] boot = rd.Read(partOff, 512);
                bytesPerSector = U16(boot, 0x0B);
                int secPerClus = boot[0x0D];
                if (bytesPerSector == 0 || secPerClus == 0) throw new IOException("Not an NTFS boot sector.");
                clusterSize = (long)bytesPerSector * secPerClus;
                long mftLcn = (long)U64(boot, 0x30);
                sbyte cpr = (sbyte)boot[0x40];
                mftRecordSize = cpr >= 0 ? (int)(cpr * clusterSize) : (1 << (-cpr));

                // Bootstrap: read $MFT record 0 directly, then take its $DATA runlist as the MFT extents.
                byte[] rec0 = rd.Read(partOff + mftLcn * clusterSize, mftRecordSize);
                Fixup(rec0, "FILE");
                mftRuns = DataRuns(rec0);
                if (mftRuns == null || mftRuns.Count == 0)
                    throw new IOException("Could not read the MFT runlist.");
            }

            public byte[] ReadFile(string path)
            {
                long rec = 5; // root directory
                string[] parts = path.Split('\\');
                for (int i = 0; i < parts.Length; i++)
                {
                    if (parts[i].Length == 0) continue;
                    long child = FindInDir(rec, parts[i]);
                    if (child < 0) return null;
                    rec = child;
                }
                return ReadData(rec);
            }

            // --- MFT record access ---
            private byte[] ReadMftRecord(long n)
            {
                byte[] b = ReadVirtual(mftRuns, n * mftRecordSize, mftRecordSize);
                Fixup(b, "FILE");
                return b;
            }

            private void Fixup(byte[] b, string magic)
            {
                if (Encoding.ASCII.GetString(b, 0, 4) != magic) throw new IOException("Bad " + magic + " record.");
                int usaOff = U16(b, 4);
                int usaCount = U16(b, 6);
                for (int i = 1; i < usaCount; i++)
                {
                    int sectorEnd = i * bytesPerSector - 2;
                    if (sectorEnd + 1 >= b.Length) break;
                    b[sectorEnd] = b[usaOff + i * 2];
                    b[sectorEnd + 1] = b[usaOff + i * 2 + 1];
                }
            }

            // --- attribute enumeration (base record + $ATTRIBUTE_LIST extensions) ---
            private List<byte[]> RecordChain(long recNum)
            {
                List<byte[]> result = new List<byte[]>();
                byte[] baseRec = ReadMftRecord(recNum);
                result.Add(baseRec);

                // $ATTRIBUTE_LIST = 0x20
                byte[] alData = null;
                foreach (int ao in AttrOffsets(baseRec))
                {
                    if (U32(baseRec, ao) == 0x20) { alData = AttrData(baseRec, ao); break; }
                }
                if (alData != null)
                {
                    HashSet<long> seen = new HashSet<long>();
                    seen.Add(recNum);
                    int p = 0;
                    while (p + 26 <= alData.Length)
                    {
                        int recLen = U16(alData, p + 4);
                        if (recLen < 24) break;
                        long baseRef = (long)(U64(alData, p + 16) & 0x0000FFFFFFFFFFFFL);
                        if (baseRef != 0 && !seen.Contains(baseRef))
                        {
                            seen.Add(baseRef);
                            try { result.Add(ReadMftRecord(baseRef)); } catch (Exception) { }
                        }
                        p += recLen;
                    }
                }
                return result;
            }

            private IEnumerable<int> AttrOffsets(byte[] rec)
            {
                int off = U16(rec, 0x14);
                while (off + 4 <= rec.Length)
                {
                    uint type = U32(rec, off);
                    if (type == 0xFFFFFFFF) yield break;
                    int len = (int)U32(rec, off + 4);
                    if (len <= 0 || off + len > rec.Length) yield break;
                    yield return off;
                    off += len;
                }
            }

            private string AttrName(byte[] rec, int ao)
            {
                int nameLen = rec[ao + 9];
                if (nameLen == 0) return "";
                int nameOff = U16(rec, ao + 10);
                return Encoding.Unicode.GetString(rec, ao + nameOff, nameLen * 2);
            }

            // Full data of a single attribute (resident -> value; non-resident -> read its runs).
            private byte[] AttrData(byte[] rec, int ao)
            {
                if (rec[ao + 8] == 0) // resident
                {
                    int vlen = (int)U32(rec, ao + 0x10);
                    int voff = U16(rec, ao + 0x14);
                    byte[] v = new byte[vlen];
                    Array.Copy(rec, ao + voff, v, 0, vlen);
                    return v;
                }
                long realSize = (long)U64(rec, ao + 0x30);
                List<Run> runs = DecodeRuns(rec, ao + U16(rec, ao + 0x20));
                return ReadVirtual(runs, 0, realSize);
            }

            private List<Run> DataRuns(byte[] rec)
            {
                foreach (int ao in AttrOffsets(rec))
                    if (U32(rec, ao) == 0x80 && rec[ao + 9] == 0 && rec[ao + 8] != 0)
                        return DecodeRuns(rec, ao + U16(rec, ao + 0x20));
                return null;
            }

            // Read the unnamed $DATA (0x80) of a file, across the record chain, ordered by VCN.
            private byte[] ReadData(long recNum)
            {
                List<byte[]> chain = RecordChain(recNum);
                // resident small file?
                foreach (byte[] rec in chain)
                    foreach (int ao in AttrOffsets(rec))
                        if (U32(rec, ao) == 0x80 && rec[ao + 9] == 0 && rec[ao + 8] == 0)
                            return AttrData(rec, ao);

                long realSize = -1;
                List<KeyValuePair<long, List<Run>>> frags = new List<KeyValuePair<long, List<Run>>>();
                foreach (byte[] rec in chain)
                    foreach (int ao in AttrOffsets(rec))
                        if (U32(rec, ao) == 0x80 && rec[ao + 9] == 0 && rec[ao + 8] != 0)
                        {
                            long startVcn = (long)U64(rec, ao + 0x10);
                            if (startVcn == 0) realSize = (long)U64(rec, ao + 0x30);
                            frags.Add(new KeyValuePair<long, List<Run>>(startVcn, DecodeRuns(rec, ao + U16(rec, ao + 0x20))));
                        }
                if (frags.Count == 0) return null;
                if (realSize < 0) realSize = 0;
                frags.Sort(delegate(KeyValuePair<long, List<Run>> a, KeyValuePair<long, List<Run>> b) { return a.Key.CompareTo(b.Key); });
                byte[] outBuf = new byte[realSize];
                foreach (KeyValuePair<long, List<Run>> frag in frags)
                {
                    long vcnByte = frag.Key * clusterSize;
                    byte[] part = ReadRuns(frag.Value);
                    long copy = Math.Min(part.Length, realSize - vcnByte);
                    if (copy > 0) Array.Copy(part, 0, outBuf, vcnByte, copy);
                }
                return outBuf;
            }

            // Find a child entry (by name) in a directory, searching $INDEX_ROOT + all $INDEX_ALLOCATION.
            private long FindInDir(long dirRec, string name)
            {
                List<byte[]> chain = RecordChain(dirRec);
                long indexBlockSize = 4096;

                foreach (byte[] rec in chain)
                    foreach (int ao in AttrOffsets(rec))
                        if (U32(rec, ao) == 0x90 && AttrName(rec, ao) == "$I30")
                        {
                            byte[] ir = AttrData(rec, ao);
                            indexBlockSize = U32(ir, 0x08);
                            int nodeStart = 0x10;
                            int entriesOff = nodeStart + (int)U32(ir, nodeStart + 0x00);
                            long r = ScanEntries(ir, entriesOff, name);
                            if (r >= -1 && r != -2) { if (r >= 0) return r; }
                        }

                // $INDEX_ALLOCATION (0xA0) blocks
                List<byte[]> allocFrags = new List<byte[]>();
                foreach (byte[] rec in chain)
                    foreach (int ao in AttrOffsets(rec))
                        if (U32(rec, ao) == 0xA0 && AttrName(rec, ao) == "$I30" && rec[ao + 8] != 0)
                        {
                            List<Run> runs = DecodeRuns(rec, ao + U16(rec, ao + 0x20));
                            allocFrags.Add(ReadRuns(runs));
                        }
                foreach (byte[] alloc in allocFrags)
                {
                    for (long bpos = 0; bpos + indexBlockSize <= alloc.Length; bpos += indexBlockSize)
                    {
                        if (Encoding.ASCII.GetString(alloc, (int)bpos, 4) != "INDX") continue;
                        byte[] blk = new byte[indexBlockSize];
                        Array.Copy(alloc, bpos, blk, 0, indexBlockSize);
                        Fixup(blk, "INDX");
                        int nodeStart = 0x18;
                        int entriesOff = nodeStart + (int)U32(blk, nodeStart + 0x00);
                        long r = ScanEntries(blk, entriesOff, name);
                        if (r >= 0) return r;
                    }
                }
                return -1;
            }

            // Scan index entries from offset; return child record number if found, else -1.
            private long ScanEntries(byte[] b, int off, string name)
            {
                while (off + 16 <= b.Length)
                {
                    long fileRef = (long)(U64(b, off) & 0x0000FFFFFFFFFFFFL);
                    int entryLen = U16(b, off + 8);
                    int flags = U16(b, off + 12);
                    if ((flags & 0x02) != 0) break;         // last entry
                    if (entryLen <= 0) break;
                    if (off + 0x52 > b.Length) break;   // guard against a truncated/corrupt index entry
                    int nameLen = b[off + 0x50];
                    if (nameLen > 0 && off + 0x52 + nameLen * 2 <= b.Length)
                    {
                        string entry = Encoding.Unicode.GetString(b, off + 0x52, nameLen * 2);
                        if (string.Equals(entry, name, StringComparison.OrdinalIgnoreCase)) return fileRef;
                    }
                    off += entryLen;
                }
                return -1;
            }

            // --- runs ---
            private List<Run> DecodeRuns(byte[] rec, int pos)
            {
                List<Run> runs = new List<Run>();
                long lcn = 0;
                while (pos < rec.Length)
                {
                    int header = rec[pos++];
                    if (header == 0) break;
                    int lenBytes = header & 0x0F;
                    int offBytes = (header >> 4) & 0x0F;
                    if (lenBytes == 0 || pos + lenBytes + offBytes > rec.Length) break;
                    long length = 0;
                    for (int i = 0; i < lenBytes; i++) length |= (long)rec[pos + i] << (8 * i);
                    pos += lenBytes;
                    Run run = new Run();
                    run.Length = length;
                    if (offBytes == 0) { run.Sparse = true; }
                    else
                    {
                        long off = 0;
                        for (int i = 0; i < offBytes; i++) off |= (long)rec[pos + i] << (8 * i);
                        if ((rec[pos + offBytes - 1] & 0x80) != 0)   // sign-extend
                            for (int i = offBytes; i < 8; i++) off |= (long)0xFF << (8 * i);
                        pos += offBytes;
                        lcn += off;
                        run.Lcn = lcn;
                    }
                    runs.Add(run);
                }
                return runs;
            }

            private byte[] ReadRuns(List<Run> runs)
            {
                long total = 0;
                foreach (Run r in runs) total += r.Length * clusterSize;
                return ReadVirtual(runs, 0, total);
            }

            private byte[] ReadVirtual(List<Run> runs, long voff, long len)
            {
                byte[] outBuf = new byte[len];
                long pos = 0;
                foreach (Run r in runs)
                {
                    long rb = r.Length * clusterSize;
                    long runStart = pos, runEnd = pos + rb;
                    long a = Math.Max(voff, runStart), e = Math.Min(voff + len, runEnd);
                    if (a < e)
                    {
                        long within = a - runStart;
                        int take = (int)(e - a);
                        int dst = (int)(a - voff);
                        if (!r.Sparse) rd.Read(partOff + r.Lcn * clusterSize + within, outBuf, dst, take);
                    }
                    pos = runEnd;
                    if (pos >= voff + len) break;
                }
                return outBuf;
            }
        }

        // ---- little-endian helpers ----
        private static int U16(byte[] b, int o) { return b[o] | (b[o + 1] << 8); }
        private static uint U32(byte[] b, int o) { return (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24)); }
        private static ulong U64(byte[] b, int o)
        {
            uint lo = U32(b, o), hi = U32(b, o + 4);
            return ((ulong)hi << 32) | lo;
        }

#if TEST_IMAGEHIVE
        internal static class _Test
        {
            private static int Main(string[] args)
            {
                if (args.Length < 2) { Console.WriteLine("usage: test <image> <outdir>"); return 2; }
                try
                {
                    string sam, sys;
                    ImageHiveReader.ExtractHives(args[0], args[1], out sam, out sys);
                    Report("SAM", sam);
                    Report("SYSTEM", sys);
                    return 0;
                }
                catch (Exception ex) { Console.WriteLine("ERROR: " + ex.Message); return 1; }
            }
            private static void Report(string label, string path)
            {
                byte[] head = new byte[4];
                using (FileStream fs = File.OpenRead(path)) fs.Read(head, 0, 4);
                string magic = Encoding.ASCII.GetString(head);
                Console.WriteLine(label + ": " + new FileInfo(path).Length + " bytes, magic='" + magic + "'" +
                    (magic == "regf" ? "  OK (valid registry hive)" : "  <-- NOT a hive!"));
            }
        }
#endif
    }
}
