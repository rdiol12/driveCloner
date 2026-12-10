// "DriveCloner.exe /disktools-selftest <work folder> <log file> [partitions] [boot] [bitlocker] [mbr2gpt]": runs the tools that
// write to disks - the partition manager, "Repair Windows startup" and BitLocker unlock - against real virtual disks
// (VHD files attached with diskpart) on the CI runner, through the same code the windows use. Every partition gets
// files of random bytes first; after each change the MD5 of every file is compared with the one before, so a change
// that should leave data alone is caught the moment it touches a single byte. Exit code 0 = everything passed.
// It never touches a disk it did not create itself: each step checks that the disk number still belongs to its VHD.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DriveCloner
{
    internal static class DiskToolsSelfTest
    {
        private static Action<string> log;
        private static int failed, passed;
        private static readonly List<string> vhds = new List<string>();
        private const long MB = 1024L * 1024L;

        public static int RunCli(string[] args)
        {
            int i = Array.FindIndex(args, delegate(string a) { return a.Equals("/disktools-selftest", StringComparison.OrdinalIgnoreCase); });
            string dir = i + 1 < args.Length ? args[i + 1] : null;
            string logFile = i + 2 < args.Length ? args[i + 2] : null;
            List<string> parts = new List<string>();
            for (int k = i + 3; k < args.Length; k++) parts.Add(args[k].ToLowerInvariant());
            if (parts.Count == 0) parts.AddRange(new string[] { "partitions", "boot", "bitlocker", "mbr2gpt" });

            log = delegate(string s)
            {
                string line = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " " + s;
                if (logFile != null) { try { File.AppendAllText(logFile, line + "\r\n"); } catch (Exception) { } }
                else Console.WriteLine(line);
            };
            failed = 0; passed = 0;
            try
            {
                if (string.IsNullOrEmpty(dir)) throw new ArgumentException("Usage: /disktools-selftest <work folder> <log> [partitions] [boot] [bitlocker] [mbr2gpt]");
                Directory.CreateDirectory(dir);
                foreach (string p in parts)
                {
                    try
                    {
                        if (p == "partitions") Partitions(dir);
                        else if (p == "boot") Boot(dir);
                        else if (p == "bitlocker") BitLockerTest(dir);
                        else if (p == "mbr2gpt") Mbr2Gpt(dir);
                        else That(false, "unknown part " + p);
                    }
                    catch (Exception ex) { That(false, p + " stopped with " + ex); }
                    finally { DetachAll(); }
                }
            }
            catch (Exception ex) { That(false, "self-test stopped: " + ex); }
            log(passed + " checks passed, " + failed + " failed");
            log(failed == 0 ? "SELFTEST PASS" : "SELFTEST FAIL");
            return failed == 0 ? 0 : 1;
        }

        private static void That(bool ok, string what)
        {
            log((ok ? "ok    " : "FAIL  ") + what);
            if (ok) passed++; else failed++;
        }

        private static void Head(string what) { log(""); log("==== " + what + " ===="); }

        private static void Throws(Action a, string expect, string what)
        {
            try { a(); That(false, what + " - it did NOT refuse"); }
            catch (Exception ex)
            {
                bool ok = expect == null || ex.Message.IndexOf(expect, StringComparison.OrdinalIgnoreCase) >= 0;
                That(ok, what + " - refused: " + ex.Message.Replace("\r\n", " "));
            }
        }

        // =============================================== disks and files ===============================================

        private static string Dp(string script, bool mustWork)
        {
            string f = Path.Combine(Path.GetTempPath(), "dc-selftest-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(f, script, Encoding.ASCII);
            try
            {
                StringBuilder o = new StringBuilder();
                int rc = Proc.Run(Path.Combine(Environment.SystemDirectory, "diskpart.exe"), "/s \"" + f + "\"", null, null, o);
                if (rc != 0 && mustWork) throw new IOException("diskpart failed (" + rc + ") on: " + script.Replace("\r\n", " / ") + "\r\n" + Proc.Tail(o, 6));
                return o.ToString();
            }
            finally { try { File.Delete(f); } catch (Exception) { } }
        }

        // Makes and attaches a VHD; returns its disk number. style "GPT", "MBR" or null (left uninitialized).
        private static int NewVhd(string path, long sizeMb, string style)
        {
            if (File.Exists(path)) { Dp("select vdisk file=\"" + path + "\"\r\ndetach vdisk noerr\r\n", false); File.Delete(path); }
            Dp("create vdisk file=\"" + path + "\" maximum=" + sizeMb + " type=expandable\r\nselect vdisk file=\"" + path + "\"\r\nattach vdisk\r\n", true);
            vhds.Add(path);
            int n = DiskOf(path);
            Dp("select disk " + n + "\r\nonline disk noerr\r\nattributes disk clear readonly noerr\r\n" +
               (style != null ? "convert " + style.ToLowerInvariant() + "\r\n" : ""), true);
            Wait(delegate { DiskInfo d = Inventory.Find(n); return d != null && (style == null || d.Style.ToUpperInvariant().Contains(style)); }, 20);
            log("      made " + Path.GetFileName(path) + " (" + sizeMb + " MB, " + (style ?? "blank") + ") = disk " + n);
            return n;
        }

        private static int DiskOf(string vhd)
        {
            for (int t = 0; t < 20; t++)
            {
                Match m = Regex.Match(Dp("select vdisk file=\"" + vhd + "\"\r\ndetail vdisk\r\n", false), @"Associated disk#:\s*(\d+)", RegexOptions.IgnoreCase);
                if (m.Success) return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                Thread.Sleep(500);
            }
            throw new IOException(vhd + " is attached but has no disk number.");
        }

        // The disk number must still be this test's own VHD before anything is written to it.
        private static void Mine(int n, string vhd)
        {
            if (DiskOf(vhd) != n) throw new IOException("Disk " + n + " is no longer " + vhd + " - stopping so no other disk is touched.");
        }

        private static void DetachAll()
        {
            foreach (string v in vhds) { try { Dp("select vdisk file=\"" + v + "\"\r\ndetach vdisk noerr\r\n", false); } catch (Exception) { } }
            vhds.Clear();
        }

        private static bool Wait(Func<bool> ok, int seconds)
        {
            DateTime end = DateTime.Now.AddSeconds(seconds);
            while (true)
            {
                try { if (ok()) return true; } catch (Exception) { }
                if (DateTime.Now > end) return false;
                Thread.Sleep(500);
            }
        }

        private static bool Ready(char letter)
        {
            return Wait(delegate { return new DriveInfo(letter + ":\\").IsReady; }, 20);
        }

        // Files of random bytes in different sizes (one bigger than a typical cluster run), in a sub folder too.
        private static void Fill(char letter, int seed, int count)
        {
            if (!Ready(letter)) throw new IOException(letter + ": did not come up.");
            Random r = new Random(seed);
            string root = letter + ":\\data" + seed;
            Directory.CreateDirectory(Path.Combine(root, "sub folder"));
            int[] sizes = { 1, 511, 4096, 70000, 300000, 1500000, 6 * 1024 * 1024 };
            for (int i = 0; i < count; i++)
            {
                byte[] b = new byte[sizes[i % sizes.Length] + r.Next(0, 3000)];
                r.NextBytes(b);
                string f = Path.Combine(i % 3 == 0 ? Path.Combine(root, "sub folder") : root, "file " + i + ".bin");
                using (FileStream fs = new FileStream(f, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough))
                    fs.Write(b, 0, b.Length);
            }
        }

        // MD5 of every file on the volume (system folders left out), keyed by path.
        private static SortedDictionary<string, string> Snap(char letter)
        {
            SortedDictionary<string, string> s = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!Ready(letter)) { s["<" + letter + ": is not readable>"] = ""; return s; }
            Walk(letter + ":\\", letter + ":\\", s);
            return s;
        }

        private static void Walk(string root, string dir, SortedDictionary<string, string> s)
        {
            foreach (string f in Directory.GetFiles(dir))
            {
                // bcdboot reads the target Windows' BCD template hive, which updates that hive's header and logs
                if (Path.GetFileName(f).StartsWith("BCD-Template", StringComparison.OrdinalIgnoreCase)) continue;
                using (MD5 md5 = MD5.Create())
                using (FileStream fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    s[f.Substring(root.Length)] = BitConverter.ToString(md5.ComputeHash(fs));
            }
            foreach (string d in Directory.GetDirectories(dir))
            {
                string name = Path.GetFileName(d);
                if (name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) || name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(BootRepair.BackupFolder, StringComparison.OrdinalIgnoreCase)) continue;
                Walk(root, d, s);
            }
        }

        private static void Same(SortedDictionary<string, string> before, SortedDictionary<string, string> after, string what)
        {
            int diff = 0;
            string first = null;
            foreach (KeyValuePair<string, string> kv in before)
            {
                string h;
                if (!after.TryGetValue(kv.Key, out h) || h != kv.Value) { diff++; if (first == null) first = kv.Key + (h == null ? " is missing" : " changed"); }
            }
            int added = 0;
            foreach (string k in after.Keys) if (!before.ContainsKey(k)) added++;
            That(diff == 0 && before.Count > 0, what + ": " + before.Count + " files, " + (diff == 0 ? "every byte the same" : diff + " differ (" + first + ")") +
                 (added > 0 ? " (+" + added + " new files)" : ""));
        }

        private static string Ps(string script)
        {
            StringBuilder o = new StringBuilder();
            int rc = DriveCloner.Ps.Run(script, null, 600000, o);
            if (rc != 0) throw new IOException("PowerShell failed (" + rc + "): " + o.ToString().Trim());
            return o.ToString();
        }

        // ============================================== partition manager ==============================================

        private static PmDisk Pm(int n)
        {
            PmDisk d = null;
            Wait(delegate { d = PartitionTable.Read().Find(delegate(PmDisk x) { return x.Number == n; }); return d != null; }, 10);
            if (d == null) throw new IOException("Partition manager does not see disk " + n + ".");
            return d;
        }

        private static PmPart ByLetter(PmDisk d, char l) { return d.Parts.Find(delegate(PmPart p) { return !p.IsFree && p.Letter == l; }); }
        private static PmPart ByNumber(PmDisk d, int no) { return d.Parts.Find(delegate(PmPart p) { return !p.IsFree && p.Number == no; }); }

        private static PmPart Gap(PmDisk d, int index)
        {
            List<PmPart> gaps = d.Parts.FindAll(delegate(PmPart p) { return p.IsFree; });
            return index < gaps.Count ? gaps[index] : null;
        }

        private static List<char> letters;
        private static char NextLetter()
        {
            if (letters == null || letters.Count == 0) letters = PartitionTable.FreeLetters();
            letters.RemoveAll(delegate(char c) { return c <= 'E' || Directory.Exists(c + ":\\"); });
            char l = letters[letters.Count - 1];
            letters.RemoveAt(letters.Count - 1);
            return l;
        }

        private static bool Near(long bytes, long mb) { return Math.Abs(bytes - mb * MB) <= 2 * MB; }

        private static void Partitions(string dir)
        {
            Head("Partition manager");
            // The runner's own Windows disk must show up as protected.
            List<PmDisk> all = PartitionTable.Read();
            char win = char.ToUpperInvariant(Environment.GetFolderPath(Environment.SpecialFolder.Windows)[0]);
            PmDisk sys = all.Find(delegate(PmDisk x) { return ByLetter(x, win) != null; });
            That(sys != null && sys.Protected && ByLetter(sys, win).Protected, "the running Windows' disk and " + win + ": are protected" + (sys != null ? " (" + sys.ProtectedWhy + ")" : ""));

            string vhdA = Path.Combine(dir, "pm-gpt.vhd");
            int a = NewVhd(vhdA, 1200, "GPT");
            PmDisk d = Pm(a);
            That(d.Style == "GPT" && !d.Protected && d.PartitionCount <= 1, "new GPT disk " + a + ": " + d.Facts + ", " + d.PartitionCount + " partition(s)");

            // create three partitions: NTFS, FAT32, exFAT (the last one fills the rest)
            char l1 = NextLetter(), l2 = NextLetter(), l3 = NextLetter();
            PmPart g = Gap(d, 0);
            Mine(a, vhdA);
            PartitionOps.Run(d, g, PartitionOps.Create(d, g, 300, "data", "NTFS", "PM One", l1));
            d = Pm(a); PmPart p1 = ByLetter(d, l1);
            That(p1 != null && Near(p1.Size, 300) && p1.FileSystem == "NTFS" && p1.Label == "PM One" && p1.Offset >= g.Offset,
                 "create 300 MB NTFS -> " + Desc(p1));
            Fill(l1, 1, 12);

            g = Gap(d, 0);
            PartitionOps.Run(d, g, PartitionOps.Create(d, g, 200, "data", "FAT32", "PMTWO", l2));
            d = Pm(a); PmPart p2 = ByLetter(d, l2);
            That(p2 != null && Near(p2.Size, 200) && p2.FileSystem == "FAT32" && p2.Offset > p1.Offset, "create 200 MB FAT32 after it -> " + Desc(p2));
            Fill(l2, 2, 9);

            g = Gap(d, 0);
            long gapMb = g.Size / MB;
            PartitionOps.Run(d, g, PartitionOps.Create(d, g, gapMb + 50, "data", "exFAT", "PMTHREE", l3));
            d = Pm(a); PmPart p3 = ByLetter(d, l3);
            That(p3 != null && p3.FileSystem == "exFAT" && Gap(d, 0) == null, "create exFAT in all the rest -> " + Desc(p3) + ", free gaps left: " + (Gap(d, 0) == null ? "none" : Desc(Gap(d, 0))));
            Fill(l3, 3, 9);
            SortedDictionary<string, string> s1 = Snap(l1), s2 = Snap(l2), s3 = Snap(l3);

            // shrink, then grow
            long min, max;
            PartitionTable.SupportedSize(a, p1.Number, out min, out max);
            That(min > 0 && min < 200 * MB && max >= p1.Size, "Windows reports resize limits for " + l1 + ": " + Util.Size(min) + " .. " + Util.Size(max));
            Mine(a, vhdA);
            PartitionOps.Run(d, p1, PartitionOps.Resize(d, p1, 200));
            d = Pm(a); p1 = ByLetter(d, l1);
            That(p1 != null && Near(p1.Size, 200), "shrink " + l1 + ": to 200 MB -> " + Desc(p1));
            Same(s1, Snap(l1), "  shrunk " + l1 + ":"); Same(s2, Snap(l2), "  neighbour " + l2 + ":"); Same(s3, Snap(l3), "  neighbour " + l3 + ":");

            PartitionTable.SupportedSize(a, p1.Number, out min, out max);
            PartitionOps.Run(d, p1, PartitionOps.Resize(d, p1, 280));
            d = Pm(a); p1 = ByLetter(d, l1);
            That(p1 != null && Near(p1.Size, 280), "grow " + l1 + ": to 280 MB -> " + Desc(p1));
            Same(s1, Snap(l1), "  grown " + l1 + ":"); Same(s2, Snap(l2), "  neighbour " + l2 + ":"); Same(s3, Snap(l3), "  neighbour " + l3 + ":");

            // a resize that cannot fit must fail without harm
            Throws(delegate { PartitionOps.Run(Pm(a), ByLetter(Pm(a), l1), PartitionOps.Resize(Pm(a), ByLetter(Pm(a), l1), 900)); }, null, "grow " + l1 + ": past the next partition");
            Same(s1, Snap(l1), "  " + l1 + ": after the refused grow"); Same(s2, Snap(l2), "  " + l2 + ": after the refused grow");

            // drive letter
            char l4 = NextLetter();
            d = Pm(a); p2 = ByLetter(d, l2);
            PartitionOps.Run(d, p2, PartitionOps.SetLetter(d, p2, l4));
            That(Ready(l4) && !Directory.Exists(l2 + ":\\"), "change " + l2 + ": to " + l4 + ":");
            Same(s2, Snap(l4), "  files under the new letter " + l4 + ":");
            l2 = l4;

            // format the exFAT one as NTFS
            d = Pm(a); p3 = ByLetter(d, l3);
            PartitionOps.Run(d, p3, PartitionOps.Format(d, p3, "NTFS", "Fresh", true, true));
            d = Pm(a); p3 = ByLetter(d, l3);
            That(p3 != null && p3.FileSystem == "NTFS" && p3.Label == "Fresh" && Snap(l3).Count == 0, "format " + l3 + ": as NTFS -> " + Desc(p3) + ", files left: " + Snap(l3).Count);
            Same(s1, Snap(l1), "  neighbour " + l1 + ":"); Same(s2, Snap(l2), "  neighbour " + l2 + ":");
            Fill(l3, 4, 6); s3 = Snap(l3);

            // delete the middle one, then create a new partition in the hole it left
            d = Pm(a); p2 = ByLetter(d, l2);
            long holeAt = p2.Offset, holeEnd = p2.Offset + p2.Size;
            PartitionOps.Run(d, p2, PartitionOps.Delete(d, p2));
            d = Pm(a);
            PmPart hole = Gap(d, 0);
            That(ByLetter(d, l2) == null && hole != null && hole.Offset <= holeAt + MB && hole.Offset + hole.Size >= holeEnd - MB, "delete " + l2 + ": -> free " + Desc(hole));
            Same(s1, Snap(l1), "  neighbour " + l1 + ":"); Same(s3, Snap(l3), "  neighbour " + l3 + ":");

            char l5 = NextLetter();
            PartitionOps.Run(d, hole, PartitionOps.Create(d, hole, 100, "data", "FAT32", "MIDDLE", l5));
            d = Pm(a); PmPart p5 = ByLetter(d, l5);
            That(p5 != null && p5.Offset >= hole.Offset && p5.Offset + p5.Size <= hole.Offset + hole.Size && Near(p5.Size, 100),
                 "create 100 MB in that hole -> " + Desc(p5) + " (hole was " + Desc(hole) + ")");
            Same(s1, Snap(l1), "  neighbour " + l1 + ":"); Same(s3, Snap(l3), "  neighbour " + l3 + ":");
            Fill(l5, 5, 4);

            // safety nets: a swapped disk or a moved partition must stop the change before diskpart runs
            d = Pm(a); p1 = ByLetter(d, l1);
            PmDisk swapped = new PmDisk(); swapped.Number = d.Number; swapped.DevicePath = d.DevicePath; swapped.Serial = d.Serial + "X"; swapped.Size = d.Size;
            Throws(delegate { PartitionOps.Run(swapped, p1, PartitionOps.Delete(swapped, p1)); }, "not the same disk", "delete on a disk that was swapped since it was read");
            PmPart moved = new PmPart(); moved.Number = p1.Number; moved.Offset = p1.Offset + MB; moved.Size = p1.Size; moved.Letter = p1.Letter;
            Throws(delegate { PartitionOps.Run(d, moved, PartitionOps.Delete(d, moved)); }, "layout", "delete of a partition that moved since it was read");
            That(ByLetter(Pm(a), l1) != null, "  " + l1 + ": is still there");
            Same(s1, Snap(l1), "  " + l1 + ": after both refusals");

            // ---- MBR disk: primaries, an extended partition with logical drives, erase ----
            string vhdB = Path.Combine(dir, "pm-mbr.vhd");
            int b = NewVhd(vhdB, 900, "MBR");
            PmDisk e = Pm(b);
            That(e.Style == "MBR" && e.PartitionCount == 0, "new MBR disk " + b + ": " + e.Facts);
            char m1 = NextLetter(), m2 = NextLetter(), m3 = NextLetter();
            g = Gap(e, 0);
            Mine(b, vhdB);
            PartitionOps.Run(e, g, PartitionOps.Create(e, g, 250, "data", "NTFS", "MBR One", m1));
            e = Pm(b); PmPart q1 = ByLetter(e, m1);
            That(q1 != null && Near(q1.Size, 250) && !q1.IsLogical, "create primary 250 MB NTFS -> " + Desc(q1));
            Fill(m1, 11, 9);
            SortedDictionary<string, string> t1 = Snap(m1);
            // an extended partition (the manager has no button for it - logical drives go in one that exists)
            Dp("select disk " + b + "\r\ncreate partition extended\r\n", true);
            e = Pm(b);
            PmPart inExt = e.Parts.Find(delegate(PmPart p) { return p.IsFree && p.InExtended; });
            That(inExt != null, "free space inside the extended partition is shown as such: " + Desc(inExt));
            PartitionOps.Run(e, inExt, PartitionOps.Create(e, inExt, 200, "data", "FAT32", "LOGIC1", m2));
            e = Pm(b); PmPart q2 = ByLetter(e, m2);
            That(q2 != null && q2.IsLogical && Near(q2.Size, 200), "create logical 200 MB FAT32 -> " + Desc(q2) + (q2 != null && q2.IsLogical ? ", logical" : ""));
            Fill(m2, 12, 6);
            e = Pm(b);
            inExt = e.Parts.Find(delegate(PmPart p) { return p.IsFree && p.InExtended; });
            PartitionOps.Run(e, inExt, PartitionOps.Create(e, inExt, 99999, "data", "NTFS", "LOGIC2", m3));
            e = Pm(b); PmPart q3 = ByLetter(e, m3);
            That(q3 != null && q3.IsLogical && q3.Size >= inExt.Size - 3 * MB, "create second logical drive in all the rest -> " + Desc(q3) + " (free was " + Desc(inExt) + ")");
            Fill(m3, 13, 6);
            SortedDictionary<string, string> t3 = Snap(m3);
            Same(t1, Snap(m1), "  primary " + m1 + ":");
            // shrink a logical drive, delete the first logical, data in the others stays
            PartitionOps.Run(e, q3, PartitionOps.Resize(e, q3, 150));
            e = Pm(b); q3 = ByLetter(e, m3);
            That(q3 != null && Near(q3.Size, 150), "shrink logical " + m3 + ": to 150 MB -> " + Desc(q3));
            Same(t3, Snap(m3), "  shrunk " + m3 + ":");
            q2 = ByLetter(e, m2);
            PartitionOps.Run(e, q2, PartitionOps.Delete(e, q2));
            e = Pm(b);
            That(ByLetter(e, m2) == null, "delete logical " + m2 + ":");
            Same(t1, Snap(m1), "  primary " + m1 + ":"); Same(t3, Snap(m3), "  logical " + m3 + ":");

            // erase disk A as MBR, then disk B as GPT: the other disk must not change
            d = Pm(a);
            Mine(a, vhdA);
            PartitionOps.Run(d, null, PartitionOps.Erase(d, "MBR"));
            d = Pm(a);
            That(d.Style == "MBR" && d.PartitionCount == 0, "erase disk " + a + " as MBR -> " + d.Facts + ", " + d.PartitionCount + " partitions");
            Same(t1, Snap(m1), "  other disk's " + m1 + ":"); Same(t3, Snap(m3), "  other disk's " + m3 + ":");
            e = Pm(b);
            Mine(b, vhdB);
            PartitionOps.Run(e, null, PartitionOps.Erase(e, "GPT"));
            e = Pm(b);
            That(e.Style == "GPT" && e.PartitionCount <= 1, "erase disk " + b + " as GPT -> " + e.Facts);
            // the blank-disk case (Initialize)
            string vhdC = Path.Combine(dir, "pm-raw.vhd");
            int c = NewVhd(vhdC, 100, null);
            PmDisk f = Pm(c);
            That(f.Blank, "a brand-new disk shows as not initialized");
            Mine(c, vhdC);
            PartitionOps.Run(f, null, PartitionOps.Erase(f, "GPT"));
            That(Pm(c).Style == "GPT", "initialize it as GPT");
            DetachAll();
        }

        private static string Desc(PmPart p)
        {
            if (p == null) return "(not found)";
            return (p.IsFree ? "free " : "#" + p.Number + " " + (p.Letter != '\0' ? p.Letter + ": " : "") + p.FileSystem + " ") +
                   (p.Size / MB) + " MB at " + (p.Offset / MB) + " MB";
        }

        // ================================================= boot repair =================================================

        // A minimal Windows the boot repair (and bcdboot) accepts: boot files, kernel, loaders, BCD template, SYSTEM hive.
        private static void FakeWindows(char l, string hive)
        {
            string src = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string dst = l + @":\Windows";
            CopyDir(Path.Combine(src, "Boot"), Path.Combine(dst, "Boot"));
            Directory.CreateDirectory(Path.Combine(dst, @"System32\config"));
            Directory.CreateDirectory(Path.Combine(dst, @"System32\en-US"));
            foreach (string file in new string[] { "winload.efi", "winload.exe", "ntoskrnl.exe", "bcdboot.exe", @"config\BCD-Template", "bootstr.dll", @"en-US\bootstr.dll.mui" })
                if (File.Exists(Path.Combine(src, @"System32\" + file))) File.Copy(Path.Combine(src, @"System32\" + file), Path.Combine(dst, @"System32\" + file), true);
                else log("      (no " + file + " on this PC)");
            File.Copy(hive, Path.Combine(dst, @"System32\config\SYSTEM"), true);
        }

        private static void CopyDir(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
            foreach (string d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
        }

        private static BootDisk ScanFor(int n, out BootScan scan)
        {
            scan = BootRepair.Scan();
            return scan.Disks.Find(delegate(BootDisk x) { return x.Info.Number == n; });
        }

        private static string RunRepair(BootScan scan, BootOptions o, BootPlan plan, out List<string> problems)
        {
            Job j = new Job();
            problems = new List<string>();
            string done;
            try { done = BootRepair.Run(j, scan, o, plan, problems); }
            catch (Exception)
            {
                foreach (string h in j.History()) log("        | " + h);
                Diagnose(o);
                throw;
            }
            foreach (string h in j.History()) log("        | " + h);
            foreach (string p in problems) log("      problem: " + p);
            return done;
        }

        // After a failed repair: bcdboot again, verbose, into the disk's EFI partition, to see what it trips over.
        private static void Diagnose(BootOptions o)
        {
            try
            {
                DiskInfo di = Inventory.Find(o.Disk.Info.Number);
                BootScan sc; BootDisk bd = ScanFor(di.Number, out sc);
                if (bd == null || bd.Esp == null) { log("      (no EFI partition to diagnose on)"); return; }
                Look(di.Number, bd.Esp.Number, delegate(char l)
                {
                    StringBuilder o2 = new StringBuilder();
                    int rc = Proc.Run(Path.Combine(Environment.SystemDirectory, "bcdboot.exe"), "\"" + o.Default.Root + "Windows\" /s " + l + ": /f UEFI /v", null, null, o2);
                    log("      bcdboot /v again -> " + rc);
                    foreach (string line in o2.ToString().Split('\n')) if (line.Trim().Length > 0) log("        bcdboot: " + line.TrimEnd());
                    return 0;
                });
            }
            catch (Exception ex) { log("      diagnose failed: " + ex.Message); }
        }

        private static string FirmwareOrder()
        {
            StringBuilder o = new StringBuilder();
            Proc.Run(Path.Combine(Environment.SystemDirectory, "bcdedit.exe"), "/enum {fwbootmgr}", null, null, o);
            Match m = Regex.Match(o.ToString(), @"displayorder\s+((\{[^}]+\}\s*)+)", RegexOptions.IgnoreCase);
            return m.Success ? Regex.Replace(m.Groups[1].Value, @"\s+", " ").Trim() : o.ToString().Trim();
        }

        // Mounts partition (disk n, number) at a free letter for a look, runs the check, takes the letter away again.
        private static T Look<T>(int n, int part, Func<char, T> check)
        {
            char l = NextLetter();
            Dp("select disk " + n + "\r\nselect partition " + part + "\r\nassign letter=" + l + "\r\n", true);
            try { Ready(l); return check(l); }
            finally { Dp("select disk " + n + "\r\nselect partition " + part + "\r\nremove letter=" + l + " noerr\r\n", false); }
        }

        private static string Bcd(string store)
        {
            StringBuilder o = new StringBuilder();
            Proc.Run(Path.Combine(Environment.SystemDirectory, "bcdedit.exe"), "/store \"" + store + "\" /enum all", null, null, o);
            return o.ToString();
        }

        // What the new boot partition holds after a UEFI repair.
        private static void CheckEsp(int n, string vhd, int expectEntries, char defaultWin)
        {
            BootDisk bd; BootScan sc;
            bd = ScanFor(n, out sc);
            That(bd != null && bd.EspState == "ok" && bd.BcdState == "ok" && bd.BcdEntries == expectEntries,
                 "  scan after repair: boot partition " + (bd == null ? "?" : bd.EspState) + ", boot menu " + (bd == null ? "?" : bd.BcdState) +
                 ", " + (bd == null ? 0 : bd.BcdEntries) + " Windows entr" + (bd != null && bd.BcdEntries == 1 ? "y" : "ies"));
            if (bd == null || bd.Esp == null) return;
            That(bd.Esp.Letter == '\0', "  the boot partition has no drive letter left over");
            string bcd = Look(n, bd.Esp.Number, delegate(char l)
            {
                That(new DriveInfo(l + ":\\").DriveFormat.StartsWith("FAT", StringComparison.OrdinalIgnoreCase), "  boot partition is FAT32");
                That(File.Exists(l + @":\EFI\Microsoft\Boot\bootmgfw.efi"), "  \\EFI\\Microsoft\\Boot\\bootmgfw.efi is there");
                That(File.Exists(l + @":\EFI\Boot\bootx64.efi"), "  \\EFI\\Boot\\bootx64.efi (the firmware's fallback) is there");
                return Bcd(l + @":\EFI\Microsoft\Boot\BCD");
            });
            Match def = Regex.Match(bcd, @"identifier\s+\{default\}[\s\S]*?device\s+partition=(\S+)", RegexOptions.IgnoreCase);
            That(def.Success && def.Groups[1].Value.StartsWith(defaultWin + ":", StringComparison.OrdinalIgnoreCase),
                 "  the default entry starts the Windows on " + defaultWin + ": (" + (def.Success ? def.Groups[1].Value : "no default entry") + ")");
        }

        private static void Boot(string dir)
        {
            Head("Boot repair");
            string hive = Path.Combine(dir, "SYSTEM.hiv");
            if (File.Exists(hive)) File.Delete(hive);
            StringBuilder ro = new StringBuilder();
            Proc.Run(Path.Combine(Environment.SystemDirectory, "reg.exe"), "save HKLM\\SYSTEM \"" + hive + "\" /y", null, null, ro);
            if (!File.Exists(hive)) throw new IOException("reg save failed: " + ro);
            string fwBefore = FirmwareOrder();
            log("      firmware boot order before: " + fwBefore);

            // ---- the plan's own guard rails, on made-up disks ----
            {
                BootScan s = new BootScan();
                BootDisk bd = new BootDisk(); bd.Info = new DiskInfo(); bd.Info.Number = 99; bd.Info.Style = "GPT"; bd.EspState = "damaged";
                bd.Esp = new BootPart();
                WinInstall w = new WinInstall(); w.Root = "C:\\"; w.Disk = 99; w.Uefi = true; w.Running = true; bd.Windows.Add(w);
                s.Disks.Add(bd);
                BootOptions o = new BootOptions(); o.Disk = bd; o.Default = w; o.Entries.Add(w);
                BootPlan p = BootRepair.Plan(s, o);
                That(p.Blockers.Count > 0, "plan refuses to format the boot partition of the running Windows: " + (p.Blockers.Count > 0 ? p.Blockers[0] : "no blocker"));
                bd.EspState = "missing"; bd.LargestFree = 0; w.Free = 1L << 30;
                p = BootRepair.Plan(s, o);
                That(p.Blockers.Count > 0, "plan refuses to shrink + re-create on the running Windows' disk");
                o.AllowPartitionChange = false; bd.EspState = "missing"; w.Running = false; bd.Info.HostsWindows = false; w.Free = 5L << 30; bd.LargestFree = 1L << 30;
                p = BootRepair.Plan(s, o);
                That(p.Risky.Count > 0, "creating a boot partition counts as risky (needs the I understand box)");
                Throws(delegate { BootRepair.Run(new Job(), s, o, p, new List<string>()); }, "not confirmed", "repair without the I understand box");
            }

            BootScan scan; BootDisk d; BootOptions opt; BootPlan plan; List<string> problems;

            // ---- 1. GPT disk, two Windows, no EFI partition, free space at the end -> create one ----
            string v1 = Path.Combine(dir, "boot-gpt.vhd");
            int n1 = NewVhd(v1, 20480, "GPT");
            char w1 = NextLetter(), w2 = NextLetter();
            Dp("select disk " + n1 + "\r\ncreate partition primary size=9000\r\nformat fs=ntfs quick label=Win1\r\nassign letter=" + w1 +
               "\r\ncreate partition primary size=9000\r\nformat fs=ntfs quick label=Win2\r\nassign letter=" + w2 + "\r\n", true);
            Ready(w1); Ready(w2);
            FakeWindows(w1, hive); FakeWindows(w2, hive);
            Fill(w1, 21, 9); Fill(w2, 22, 6);
            SortedDictionary<string, string> sw1 = Snap(w1), sw2 = Snap(w2);
            d = ScanFor(n1, out scan);
            That(scan.AllWindows().Exists(delegate(WinInstall x) { return x.Running; }), "scan marks this PC's own Windows as running");
            That(d != null && d.Windows.Count == 2 && d.EspState == "missing", "scan of disk " + n1 + ": " + (d == null ? "not listed" : d.Windows.Count + " Windows, boot partition " + d.EspState));
            if (d != null && d.Windows.Count == 2)
            {
                opt = new BootOptions(); opt.Disk = d;
                opt.Default = d.Windows.Find(delegate(WinInstall x) { return x.Root[0] == w1; });
                opt.Entries.AddRange(d.Windows); opt.AllowPartitionChange = true; opt.Fresh = true;
                plan = BootRepair.Plan(scan, opt);
                That(plan.Esp == EspAction.Create && plan.Blockers.Count == 0, "plan: " + plan.Esp + (plan.Blockers.Count > 0 ? " BLOCKED " + plan.Blockers[0] : ""));
                Mine(n1, v1);
                RunRepair(scan, opt, plan, out problems);
                That(problems.Count == 0, "repair finished with " + problems.Count + " problems");
                CheckEsp(n1, v1, 2, w1);
                Same(sw1, Snap(w1), "  Windows " + w1 + ":"); Same(sw2, Snap(w2), "  Windows " + w2 + ":");
                That(FirmwareOrder() == fwBefore, "  this PC's own firmware boot order is unchanged");

                // ---- 2. same disk: wreck the EFI partition -> it gets formatted and rebuilt ----
                d = ScanFor(n1, out scan);
                int esp = d.Esp.Number;
                Look(n1, esp, delegate(char l) { Zap(l); return 0; });
                d = ScanFor(n1, out scan);
                That(d.EspState == "damaged", "after wiping its first 1 MB the boot partition scans as " + d.EspState);
                opt = new BootOptions(); opt.Disk = d; opt.Default = d.Windows.Find(delegate(WinInstall x) { return x.Root[0] == w2; });
                opt.Entries.Add(opt.Default); opt.AllowPartitionChange = true; opt.Fresh = true;
                plan = BootRepair.Plan(scan, opt);
                That(plan.Esp == EspAction.Format && plan.Blockers.Count == 0, "plan: " + plan.Esp);
                Mine(n1, v1);
                RunRepair(scan, opt, plan, out problems);
                CheckEsp(n1, v1, 1, w2);
                Same(sw1, Snap(w1), "  Windows " + w1 + ":"); Same(sw2, Snap(w2), "  Windows " + w2 + ":");

                // ---- 3. healthy disk, repair again keeping the menu: the old one is backed up ----
                d = ScanFor(n1, out scan);
                opt = new BootOptions(); opt.Disk = d; opt.Default = d.Windows.Find(delegate(WinInstall x) { return x.Root[0] == w1; });
                opt.Entries.AddRange(d.Windows); opt.Fresh = false;
                plan = BootRepair.Plan(scan, opt);
                That(plan.Esp == EspAction.Use && plan.Risky.Count == 0, "plan for a healthy disk: " + plan.Esp + ", nothing risky");
                RunRepair(scan, opt, plan, out problems);
                string[] backups = Directory.Exists(w1 + @":\" + BootRepair.BackupFolder) ? Directory.GetDirectories(w1 + @":\" + BootRepair.BackupFolder) : new string[0];
                That(backups.Length >= 1 && File.Exists(Path.Combine(backups[backups.Length - 1], "BCD")) && File.Exists(Path.Combine(backups[backups.Length - 1], "boot-menu.txt")),
                     "  the old boot menu was saved to " + w1 + ":\\" + BootRepair.BackupFolder + " (" + backups.Length + " copies)");
                CheckEsp(n1, v1, 2, w1);
                Same(sw1, Snap(w1), "  Windows " + w1 + ":"); Same(sw2, Snap(w2), "  Windows " + w2 + ":");
            }
            DetachAll();

            // ---- 4. GPT disk full to the brim, no EFI partition -> shrink Windows and make room ----
            string v2 = Path.Combine(dir, "boot-full.vhd");
            int n2 = NewVhd(v2, 10240, "GPT");
            char w3 = NextLetter();
            Dp("select disk " + n2 + "\r\ncreate partition primary\r\nformat fs=ntfs quick label=Windows\r\nassign letter=" + w3 + "\r\n", true);
            Ready(w3); FakeWindows(w3, hive); Fill(w3, 23, 9);
            SortedDictionary<string, string> sw3 = Snap(w3);
            long sizeBefore = new DriveInfo(w3 + ":\\").TotalSize;
            d = ScanFor(n2, out scan);
            That(d != null && d.Windows.Count == 1 && d.EspState == "missing", "scan of full disk " + n2 + ": " + (d == null ? "not listed" : d.Windows.Count + " Windows, boot partition " + d.EspState));
            if (d != null && d.Windows.Count == 1)
            {
                opt = new BootOptions(); opt.Disk = d; opt.Default = d.Windows[0]; opt.Entries.Add(d.Windows[0]); opt.AllowPartitionChange = true; opt.Fresh = true;
                plan = BootRepair.Plan(scan, opt);
                That(plan.Esp == EspAction.ShrinkCreate && plan.Blockers.Count == 0, "plan: " + plan.Esp + (plan.Blockers.Count > 0 ? " BLOCKED " + plan.Blockers[0] : ""));
                Mine(n2, v2);
                RunRepair(scan, opt, plan, out problems);
                long sizeAfter = new DriveInfo(w3 + ":\\").TotalSize;
                That(sizeBefore - sizeAfter >= (BootRepair.ShrinkMb - 2) * MB && sizeBefore - sizeAfter <= (BootRepair.ShrinkMb + 2) * MB,
                     "  Windows shrank by " + ((sizeBefore - sizeAfter) / MB) + " MB");
                CheckEsp(n2, v2, 1, w3);
                Same(sw3, Snap(w3), "  Windows " + w3 + ":");
            }
            DetachAll();

            // ---- 5. MBR (Legacy BIOS) disk, no active partition -> mark active, boot files, MBR code ----
            string v3 = Path.Combine(dir, "boot-mbr.vhd");
            int n3 = NewVhd(v3, 10240, "MBR");
            char w4 = NextLetter(), w5 = NextLetter();
            Dp("select disk " + n3 + "\r\ncreate partition primary size=9500\r\nformat fs=ntfs quick label=Windows\r\nassign letter=" + w4 +
               "\r\ncreate partition primary\r\nformat fs=ntfs quick label=Data\r\nassign letter=" + w5 + "\r\n", true);
            Ready(w4); FakeWindows(w4, hive); Fill(w4, 24, 9); Fill(w5, 25, 6);
            SortedDictionary<string, string> sw4 = Snap(w4), sw5 = Snap(w5);
            byte[] mbrBefore = Sector0(n3);
            d = ScanFor(n3, out scan);
            That(d != null && d.Windows.Count == 1 && d.EspState == "none", "scan of MBR disk " + n3 + ": " + (d == null ? "not listed" : d.Windows.Count + " Windows, boot partition " + d.EspState));
            if (d != null && d.Windows.Count == 1)
            {
                opt = new BootOptions(); opt.Disk = d; opt.Default = d.Windows[0]; opt.Entries.Add(d.Windows[0]); opt.AllowPartitionChange = true; opt.Fresh = true;
                plan = BootRepair.Plan(scan, opt);
                That(plan.Esp == EspAction.SetActive && plan.Firmware == "BIOS" && plan.Blockers.Count == 0, "plan: " + plan.Esp + ", " + plan.Firmware);
                Mine(n3, v3);
                RunRepair(scan, opt, plan, out problems);
                That(problems.Count == 0, "repair finished with " + problems.Count + " problems");
                d = ScanFor(n3, out scan);
                That(d.EspState == "ok" && d.BcdState == "ok" && d.BcdEntries == 1 && d.Esp != null && d.Esp.Number == opt.Default.Part,
                     "  the Windows partition is active and holds a working boot menu (" + d.EspState + "/" + d.BcdState + ")");
                That(File.Exists(w4 + @":\bootmgr") && File.Exists(w4 + @":\Boot\BCD"), "  \\bootmgr and \\Boot\\BCD are on " + w4 + ":");
                byte[] mbrAfter = Sector0(n3);
                bool code = false; for (int i = 0; i < 440; i++) if (mbrAfter[i] != 0) { code = true; break; }
                bool table = true; for (int i = 446; i < 510; i++) if (i % 16 != 14 && mbrAfter[i] != mbrBefore[i]) table = false;   // byte 0 of each entry = active flag
                That(code && mbrAfter[510] == 0x55 && mbrAfter[511] == 0xAA, "  the MBR has boot code and its signature");
                That(table, "  the partition table itself is unchanged (only the active flag)");
                That(mbrAfter[446] == 0x80 && mbrAfter[462] == 0x00, "  entry 1 is active, entry 2 is not");
                Same(sw4, Snap(w4), "  Windows " + w4 + ":"); Same(sw5, Snap(w5), "  data " + w5 + ":");
                That(FirmwareOrder() == fwBefore, "  this PC's own firmware boot order is unchanged");
            }
            DetachAll();
        }

        // Overwrites the first 1 MB of a volume (lock + dismount first, as a crash or a bad tool would leave it).
        private static void Zap(char l)
        {
            using (SafeFileHandle h = Native.CreateFileW(@"\\.\" + l + ":", Native.GENERIC_READ | Native.GENERIC_WRITE, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE,
                                                         IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) throw new IOException("cannot open " + l + ": (" + Marshal.GetLastWin32Error() + ")");
                uint got;
                Native.DeviceIoControlPlain(h, Native.FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out got, IntPtr.Zero);
                Native.DeviceIoControlPlain(h, 0x00090020 /* FSCTL_DISMOUNT_VOLUME */, IntPtr.Zero, 0, IntPtr.Zero, 0, out got, IntPtr.Zero);
                byte[] zero = new byte[MB];
                uint wrote;
                if (!Native.WriteFile(h, zero, (uint)zero.Length, out wrote, IntPtr.Zero)) throw new IOException("cannot wipe " + l + ": (" + Marshal.GetLastWin32Error() + ")");
            }
        }

        private static byte[] Sector0(int n)
        {
            using (SafeFileHandle h = Native.CreateFileW(@"\\.\PhysicalDrive" + n, Native.GENERIC_READ, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE,
                                                         IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero))
            {
                byte[] b = new byte[512];
                uint read;
                if (h.IsInvalid || !Native.ReadFile(h, b, 512, out read, IntPtr.Zero)) throw new IOException("cannot read disk " + n);
                return b;
            }
        }

        // ================================================== BitLocker ==================================================

        private static BdeVolume Bde(int disk)
        {
            BdeVolume v = null;
            Wait(delegate { v = BitLocker.Volumes().Find(delegate(BdeVolume x) { return x.DiskNumber == disk; }); return v != null; }, 15);
            return v;
        }

        private static void Lock(char l, int disk)
        {
            Ps("Lock-BitLocker -MountPoint '" + l + ":' -ForceDismount | Out-Null");
            BdeVolume v = null;
            That(Wait(delegate { v = Bde(disk); return v != null && v.Locked; }, 30), "  locked again" + (v != null ? " (" + v.Name + ")" : ""));
        }

        private static string WrongKey(string key)
        {
            // still a valid-looking key (every group a multiple of 11 below 720896), just not this drive's
            StringBuilder s = new StringBuilder();
            string[] g = key.Split('-');
            for (int i = 0; i < g.Length; i++)
            {
                int n = int.Parse(g[i], CultureInfo.InvariantCulture);
                if (i == 3) n = (n + 11) % 720896 / 11 * 11;
                s.Append(i > 0 ? "-" : "").Append(n.ToString("000000", CultureInfo.InvariantCulture));
            }
            return s.ToString();
        }

        private static void BitLockerTest(string dir)
        {
            Head("BitLocker unlock");
            string vhd = Path.Combine(dir, "bitlocker.vhd");
            int n = NewVhd(vhd, 700, "GPT");
            char l = NextLetter();
            Dp("select disk " + n + "\r\ncreate partition primary\r\nformat fs=ntfs quick label=Secret\r\nassign letter=" + l + "\r\n", true);
            Ready(l);
            Fill(l, 31, 14);
            SortedDictionary<string, string> s = Snap(l);
            string keyDir = Path.Combine(dir, "bek");
            if (Directory.Exists(keyDir)) Directory.Delete(keyDir, true);
            Directory.CreateDirectory(keyDir);
            const string password = "Ron's Test Pa55word!";
            Mine(n, vhd);
            string o = Ps(
                "$pw = ConvertTo-SecureString " + DriveCloner.Ps.Q(password) + " -AsPlainText -Force\r\n" +
                "Enable-BitLocker -MountPoint '" + l + ":' -EncryptionMethod XtsAes128 -UsedSpaceOnly -PasswordProtector -Password $pw -SkipHardwareTest | Out-Null\r\n" +
                "Add-BitLockerKeyProtector -MountPoint '" + l + ":' -RecoveryPasswordProtector | Out-Null\r\n" +
                "Add-BitLockerKeyProtector -MountPoint '" + l + ":' -RecoveryKeyProtector -RecoveryKeyPath " + DriveCloner.Ps.Q(keyDir) + " | Out-Null\r\n" +
                "for ($i = 0; $i -lt 300; $i++) { $v = Get-BitLockerVolume -MountPoint '" + l + ":'; if ($v.VolumeStatus -eq 'FullyEncrypted') { break }; Start-Sleep 1 }\r\n" +
                "$v = Get-BitLockerVolume -MountPoint '" + l + ":'\r\n" +
                "'STATUS ' + $v.VolumeStatus + ' ' + $v.EncryptionPercentage\r\n" +
                "$r = $v.KeyProtector | Where-Object { $_.KeyProtectorType -eq 'RecoveryPassword' }\r\n" +
                "'KEY ' + $r.RecoveryPassword\r\n'KEYID ' + $r.KeyProtectorId\r\n");
            string key = Regex.Match(o, @"KEY (\S+)").Groups[1].Value.Trim();
            string keyId = Regex.Match(o, @"KEYID \{?([0-9A-Fa-f]{8})").Groups[1].Value.ToUpperInvariant();
            string[] beks = Directory.GetFiles(keyDir, "*.BEK");
            log("      " + Regex.Match(o, @"STATUS .*").Value.Trim() + ", key ID " + keyId + ", " + beks.Length + " key file(s)");
            That(key.Length == 55 && beks.Length == 1, "encrypted " + l + ": with a password, a recovery key and a .BEK key file");
            Same(s, Snap(l), "  " + l + ": while unlocked after encryption");

            BdeVolume v = Bde(n);
            That(v != null && !v.Locked, "unlocked BitLocker drive is listed as not locked");
            Lock(l, n);
            v = Bde(n);
            That(v != null && v.Locked && v.HasPassword && v.HasKeyFile && v.RecoveryKeyIds.Contains(keyId),
                 "the locked drive is found: " + (v == null ? "no" : v.Name + ", disk " + v.DiskNumber + " partition " + v.PartNumber + ", key ID " + v.KeyIdText +
                 (v.HasPassword ? ", password" : "") + (v.HasKeyFile ? ", key file" : "")));
            DiskInfo di = Inventory.Find(n);
            That(BitLocker.LockedOn(di).Count == 1, "the backup / clone gate sees 1 locked drive on disk " + n);
            if (v == null) return;

            // wrong secrets: refused with a clear reason, drive stays locked, nothing changes
            BdeVolume vv = v;
            Throws(delegate { BitLocker.Unlock(vv, BdeMethod.RecoveryKey, key.Substring(0, 50)); }, "48 digits", "recovery key with digits missing");
            string typo = key.Substring(0, 2) + (key[2] == '9' ? '0' : (char)(key[2] + 1)) + key.Substring(3);
            Throws(delegate { BitLocker.Unlock(vv, BdeMethod.RecoveryKey, typo); }, "not valid", "recovery key with one mistyped digit");
            Throws(delegate { BitLocker.Unlock(vv, BdeMethod.RecoveryKey, WrongKey(key)); }, "does not open this drive", "another drive's recovery key");
            Throws(delegate { BitLocker.Unlock(vv, BdeMethod.Password, "wrong password"); }, "Wrong password", "wrong password");
            Throws(delegate { BitLocker.Unlock(vv, BdeMethod.Password, password.ToLowerInvariant()); }, "Wrong password", "password in the wrong case");
            Throws(delegate { BitLocker.Unlock(vv, BdeMethod.KeyFile, Path.Combine(keyDir, "missing.BEK")); }, "does not exist", "key file that does not exist");
            v = Bde(n);
            That(v != null && v.Locked, "  still locked after the wrong tries");

            // each right way opens it, and every file is the same as before encryption
            BitLocker.Unlock(v, BdeMethod.Password, password);
            That(Ready(l) && !Bde(n).Locked, "unlock with the password");
            Same(s, Snap(l), "  " + l + ":");
            Lock(l, n);

            v = Bde(n);
            BitLocker.Unlock(v, BdeMethod.RecoveryKey, key.Replace("-", " "));
            That(Ready(l) && !Bde(n).Locked, "unlock with the recovery key (typed with spaces)");
            Same(s, Snap(l), "  " + l + ":");
            Lock(l, n);

            v = Bde(n);
            BitLocker.Unlock(v, BdeMethod.KeyFile, beks[0]);
            That(Ready(l) && !Bde(n).Locked, "unlock with the .BEK key file");
            Same(s, Snap(l), "  " + l + ":");
            Lock(l, n);

            BitLocker.Unlock(null, l, key.Replace("-", ""));
            That(Ready(l) && !Bde(n).Locked, "unlock with manage-bde (the fallback when WMI is missing), key typed without dashes");
            Same(s, Snap(l), "  " + l + ":");
            Lock(l, n);

            // a locked drive with no drive letter (common in the rescue USB) is found and opened by its volume path
            int pn = Bde(n).PartNumber;
            Dp("select disk " + n + "\r\nselect partition " + pn + "\r\nremove letter=" + l + " noerr\r\n", false);
            v = Bde(n);
            That(v != null && v.Letter == '\0' && v.Locked && v.Name.Length > 0, "locked drive without a letter is listed as \"" + (v == null ? "" : v.Name) + "\"");
            if (v != null && v.Letter == '\0')
            {
                BitLocker.Unlock(v, BdeMethod.RecoveryKey, key);
                That(!Bde(n).Locked, "unlock it by its volume path");
                Dp("select disk " + n + "\r\nselect partition " + pn + "\r\nassign letter=" + l + "\r\n", false);
                Same(s, Snap(l), "  " + l + ":");
            }
            DetachAll();
        }

        // ============================================ MBR -> GPT (keep data) ============================================

        // An MBR Windows disk made bootable by the boot repair (active partition, \Boot\BCD, MBR code), as mbr2gpt wants it.
        private static char LegacyWindows(int n, string vhd, string hive, out BootScan scan, out BootDisk d)
        {
            char w = NextLetter();
            Dp("select disk " + n + "\r\ncreate partition primary size=9500\r\nformat fs=ntfs quick label=Windows\r\nassign letter=" + w + "\r\n", true);
            Ready(w); FakeWindows(w, hive);
            d = ScanFor(n, out scan);
            BootOptions o = new BootOptions(); o.Disk = d; o.Default = d.Windows[0]; o.Entries.Add(d.Windows[0]); o.AllowPartitionChange = true; o.Fresh = true;
            List<string> problems;
            Mine(n, vhd);
            RunRepair(scan, o, BootRepair.Plan(scan, o), out problems);
            return w;
        }

        private static void AfterGpt(int n, char w, SortedDictionary<string, string> sw)
        {
            DiskInfo di = Inventory.Find(n);
            That(di != null && di.Style.ToUpperInvariant().Contains("GPT"), "  disk " + n + " is now " + (di == null ? "?" : di.Style));
            BootScan sc; BootDisk bd = ScanFor(n, out sc);
            That(bd != null && bd.EspState == "ok" && bd.BcdState == "ok" && bd.BcdEntries >= 1,
                 "  it has a working EFI partition and boot menu (" + (bd == null ? "not found" : bd.EspState + "/" + bd.BcdState + ", " + bd.BcdEntries + " entries") + ")");
            if (!Ready(w))
            {
                // mbr2gpt can leave the Windows volume without its letter
                PmPart wp = Pm(n).Parts.Find(delegate(PmPart x) { return !x.IsFree && x.Label == "Windows"; });
                if (wp != null) Dp("select disk " + n + "\r\nselect partition " + wp.Number + "\r\nassign letter=" + w + "\r\n", false);
            }
            // mbr2gpt moves booting to the new EFI partition, removes the Legacy \Boot folder and updates the Windows' SYSTEM
            // hive for the new disk layout - all on purpose; everything else must be byte for byte the same
            Same(NoLegacyBoot(sw), NoLegacyBoot(Snap(w)), "  Windows " + w + ": (Legacy boot files and SYSTEM hive left out)");
            log("      Legacy \\bootmgr on " + w + ": after the conversion: " + (File.Exists(w + @":\bootmgr") ? "still there" : "removed"));
        }

        private static SortedDictionary<string, string> NoLegacyBoot(SortedDictionary<string, string> s)
        {
            SortedDictionary<string, string> r = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> kv in s)
                if (!kv.Key.StartsWith(@"Boot\", StringComparison.OrdinalIgnoreCase) && !kv.Key.Equals("bootmgr", StringComparison.OrdinalIgnoreCase) &&
                    !kv.Key.Equals("BOOTNXT", StringComparison.OrdinalIgnoreCase) &&
                    !kv.Key.StartsWith(@"Windows\System32\config\SYSTEM", StringComparison.OrdinalIgnoreCase)) r[kv.Key] = kv.Value;
            return r;
        }

        private static void Mbr2Gpt(string dir)
        {
            Head("Convert to UEFI (GPT) keeping data");
            string hive = Path.Combine(dir, "SYSTEM.hiv");
            if (!File.Exists(hive)) { StringBuilder ro = new StringBuilder(); Proc.Run(Path.Combine(Environment.SystemDirectory, "reg.exe"), "save HKLM\\SYSTEM \"" + hive + "\" /y", null, null, ro); }
            BootScan scan; BootDisk d;

            // ---- 1. plain MBR Windows disk + a primary data partition: straight mbr2gpt ----
            string v1 = Path.Combine(dir, "m2g-plain.vhd");
            int n1 = NewVhd(v1, 12288, "MBR");
            char w1 = LegacyWindows(n1, v1, hive, out scan, out d);
            char p1 = NextLetter();
            Dp("select disk " + n1 + "\r\ncreate partition primary\r\nformat fs=ntfs quick label=Data\r\nassign letter=" + p1 + "\r\n", true);
            Fill(w1, 41, 9); Fill(p1, 42, 9);
            SortedDictionary<string, string> sw1 = Snap(w1), sp1 = Snap(p1);
            long ext; List<MainForm.LogicalPart> logicals;
            MainForm.DetectBlocking(n1, out ext, out logicals);
            That(ext < 0 && logicals.Count == 0, "no extended partition found on the plain disk");
            Job j = new Job();
            try
            {
                Mine(n1, v1);
                MainForm.VerifyTarget(n1, Inventory.Find(n1).Identity);
                MainForm.RunMbr2Gpt(j, n1);
                That(true, "mbr2gpt validated and converted disk " + n1);
            }
            catch (Exception ex) { That(false, "mbr2gpt on the plain disk: " + ex.Message.Replace("\r\n", " | ")); }
            finally { foreach (string h in j.History()) log("        | " + h); }
            AfterGpt(n1, w1, sw1);
            Same(sp1, Snap(p1), "  data " + p1 + ":");
            DetachAll();

            // ---- 2. MBR Windows disk with an extended partition and two logical drives: back up, convert, put back ----
            string v2 = Path.Combine(dir, "m2g-logical.vhd");
            int n2 = NewVhd(v2, 12288, "MBR");
            char w2 = LegacyWindows(n2, v2, hive, out scan, out d);
            char la = NextLetter(), lb = NextLetter();
            Dp("select disk " + n2 + "\r\ncreate partition extended\r\ncreate partition logical size=900\r\nformat fs=ntfs quick label=Photos\r\nassign letter=" + la +
               "\r\ncreate partition logical size=600\r\nformat fs=fat32 quick label=MUSIC\r\nassign letter=" + lb + "\r\n", true);
            Fill(w2, 43, 9); Fill(la, 44, 12); Fill(lb, 45, 9);
            SortedDictionary<string, string> sw2 = Snap(w2), sa = Snap(la), sb = Snap(lb);
            MainForm.DetectBlocking(n2, out ext, out logicals);
            That(ext > 0 && logicals.Count == 2, "found the extended partition and " + logicals.Count + " logical drives: " +
                 string.Join(", ", logicals.ConvertAll(delegate(MainForm.LogicalPart x) { return x.Describe(); }).ToArray()));
            string backup = Path.Combine(dir, "m2g-backup");
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            Directory.CreateDirectory(backup);
            j = new Job();
            try
            {
                Mine(n2, v2);
                MainForm.ConvertToUefiKeepDataWork(j, n2, Inventory.Find(n2).Identity, ext, logicals, backup);
                That(true, "keep-data conversion finished: " + (j.Summary ?? "").Split('\r')[0]);
            }
            catch (Exception ex) { That(false, "keep-data conversion: " + ex.Message.Replace("\r\n", " | ")); }
            finally { foreach (string h in j.History()) log("        | " + h); }
            AfterGpt(n2, w2, sw2);
            PmDisk pd = Pm(n2);
            foreach (PmPart x in pd.Parts) log("      now: " + Desc(x) + " " + x.Label);
            PmPart ra = pd.Parts.Find(delegate(PmPart x) { return !x.IsFree && x.Label == "Photos"; });
            PmPart rb = pd.Parts.Find(delegate(PmPart x) { return !x.IsFree && x.Label == "MUSIC"; });
            That(ra != null && ra.Letter != '\0' && rb != null && rb.Letter != '\0', "both drives are back: " + Desc(ra) + ", " + Desc(rb));
            if (ra != null && ra.Letter != '\0') Same(sa, Snap(ra.Letter), "  Photos (" + ra.Letter + ":)");
            if (rb != null && rb.Letter != '\0') Same(sb, Snap(rb.Letter), "  MUSIC (" + rb.Letter + ":)");
            That(Directory.GetDirectories(backup).Length == 2, "  the backup copies are kept in " + backup + " until the user deletes them");
            DetachAll();
        }
    }
}
