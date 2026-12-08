using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace DriveCloner
{
    // One row of the disk test: a CrystalDiskMark-style access pattern, read and write.
    internal sealed class DiskTest
    {
        public string Name, Hint, Args;
        public double ReadMBs = -1, WriteMBs = -1, ReadIops, WriteIops, ReadLatMs, WriteLatMs;
        public DiskTest(string name, string hint, string args) { Name = name; Hint = hint; Args = args; }
    }

    // What to test: a volume (read and write, through a test file) or a whole disk (read only, nothing written).
    internal sealed class BenchTarget
    {
        public string Root;      // "D:\" for a volume
        public int Disk = -1;    // disk number for a whole-disk read test
        public string Text = "";
        public override string ToString() { return Text; }
    }

    // Speed tests with proven free tools: Microsoft DiskSpd (MIT) for drives and 7-Zip's built-in benchmark (LGPL) for
    // the processor, the same engines CrystalDiskMark and most published CPU tables use. Both are downloaded on demand
    // into a DriveCloner-tools folder (see ToolStore) and run in Windows and in the rescue environment.
    internal static class Benchmark
    {
        public const string DiskSpdUrl = "https://github.com/microsoft/diskspd/releases/latest/download/DiskSpd.zip";
        public const string SevenZrUrl = "https://github.com/ip7z/7zip/releases/latest/download/7zr.exe";   // 7-Zip's own GitHub
        public const long TestFileBytes = 1L << 30;

        private static bool IsArm64()
        {
            string a = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432") ?? Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "";
            return a.Equals("ARM64", StringComparison.OrdinalIgnoreCase);
        }

        public static List<DiskTest> Tests()
        {
            return new List<DiskTest>
            {
                new DiskTest("Sequential 1 MB", "big files, copying, backups", "-b1M -o8 -t1"),
                new DiskTest("Random 4 KB, deep queue", "a busy PC", "-b4K -o32 -t1 -r"),
                new DiskTest("Random 4 KB, one at a time", "how quick Windows feels", "-b4K -o1 -t1 -r")
            };
        }

        public static string DiskSpdExe() { return ToolStore.Find(@"DiskSpd\diskspd.exe"); }

        public static string SevenZipExe()
        {
            string t = ToolStore.Find(@"7-Zip\7z.exe") ?? ToolStore.Find(@"7-Zip\7zr.exe");
            if (t != null) return t;
            foreach (string pf in new string[] { Environment.GetEnvironmentVariable("ProgramW6432"), Environment.GetEnvironmentVariable("ProgramFiles") })
            {
                if (string.IsNullOrEmpty(pf)) continue;
                string f = Path.Combine(pf, @"7-Zip\7z.exe");
                if (File.Exists(f)) return f;
            }
            return null;
        }

        // Downloads whichever of the two tools is missing into root.
        public static void EnsureTools(string root, bool disk, bool cpu, Action<string> status, Func<bool> cancel)
        {
            if (disk && DiskSpdExe() == null)
            {
                string dir = Path.Combine(root, "DiskSpd"), zip = Path.Combine(root, "diskspd-download.zip");
                Directory.CreateDirectory(dir);
                try
                {
                    status("Downloading Microsoft DiskSpd...");
                    ToolStore.Download(DiskSpdUrl, zip, null, cancel);
                    string arch = IsArm64() ? "arm64/" : "amd64/";
                    using (ZipArchive za = ZipFile.OpenRead(zip))
                        foreach (ZipArchiveEntry e in za.Entries)
                        {
                            string n = e.FullName.Replace('\\', '/');
                            if (n.Equals(arch + "diskspd.exe", StringComparison.OrdinalIgnoreCase)) e.ExtractToFile(Path.Combine(dir, "diskspd.exe"), true);
                            else if (n.Equals("EULA", StringComparison.OrdinalIgnoreCase) || n.Equals("LICENSE", StringComparison.OrdinalIgnoreCase))
                                e.ExtractToFile(Path.Combine(dir, "LICENSE.txt"), true);
                        }
                    if (!File.Exists(Path.Combine(dir, "diskspd.exe"))) throw new IOException("the DiskSpd download did not contain " + arch + "diskspd.exe.");
                    File.WriteAllText(Path.Combine(dir, "SOURCE.txt"), "Microsoft DiskSpd - MIT licence, downloaded unmodified from\r\n" + DiskSpdUrl +
                                      "\r\nSource code: https://github.com/microsoft/diskspd\r\n");
                }
                finally { try { File.Delete(zip); } catch (Exception) { } }
            }
            if (cpu && SevenZipExe() == null)
            {
                string dir = Path.Combine(root, "7-Zip");
                status("Downloading 7-Zip (7zr.exe)...");
                ToolStore.Download(SevenZrUrl, Path.Combine(dir, "7zr.exe"), null, cancel);
                File.WriteAllText(Path.Combine(dir, "SOURCE.txt"), "7zr.exe - 7-Zip by Igor Pavlov, GNU LGPL, downloaded unmodified from\r\n" + SevenZrUrl +
                                  "\r\nSource code and licence: https://www.7-zip.org\r\n");
            }
        }

        // ---- disk ---------------------------------------------------------------------------------------------------

        private static readonly Regex Total = new Regex(@"^\s*total:\s*(\d+)\s*\|\s*(\d+)\s*\|\s*([\d.]+)\s*\|\s*([\d.]+)(?:\s*\|\s*([\d.]+))?");

        // Runs one DiskSpd pass. Returns MB/s (decimal megabytes, as drive makers and CrystalDiskMark quote them).
        private static double RunPass(string exe, string target, string pattern, bool write, int seconds, Func<bool> cancel,
                                      out double iops, out double latMs)
        {
            // -Sh: no Windows or drive write cache, so the drive itself is measured. -W1: one second of warm-up.
            // -Zr: random data for writes, so drives that compress zeros do not look faster than they are. -L: latency.
            string args = pattern + " -d" + seconds + " -W1 -Sh -L " + (write ? "-w100 -Zr" : "-w0") + " " + target;
            StringBuilder o = new StringBuilder();
            int rc = ToolStore.Run(exe, args, cancel, delegate(string l) { lock (o) o.AppendLine(l); });
            iops = 0; latMs = 0;
            foreach (string line in o.ToString().Split('\n'))
            {
                Match m = Total.Match(line);
                if (!m.Success) continue;   // the first total: line is the "Total IO" section
                long bytes = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                iops = double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
                if (m.Groups[5].Success) latMs = double.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture);
                return bytes / 1000000.0 / seconds;
            }
            string text = o.ToString().Trim();
            throw new IOException("DiskSpd failed (exit " + rc + "): " + (text.Length > 300 ? text.Substring(text.Length - 300) : text));
        }

        // Runs every test on t; done is called after each pass so the window can show it.
        public static void RunDisk(BenchTarget t, List<DiskTest> tests, int seconds, Func<bool> cancel, Action<string> status, Action done)
        {
            string exe = DiskSpdExe();
            if (exe == null) throw new IOException("DiskSpd is not downloaded.");
            bool readOnly = t.Disk >= 0;
            string target, file = null;
            if (readOnly) target = "#" + t.Disk.ToString(CultureInfo.InvariantCulture);
            else
            {
                long free = new DriveInfo(t.Root).AvailableFreeSpace;
                long size = free > 3 * TestFileBytes ? TestFileBytes : free > 768L << 20 ? 256L << 20 : 0;
                if (size == 0) throw new IOException(t.Root + " has less than 768 MB free, too little for a test file.");
                file = Path.Combine(t.Root, "DriveCloner-speedtest.dat");
                target = "-c" + (size >> 20) + "M \"" + file + "\"";
            }
            try
            {
                foreach (DiskTest d in tests)
                {
                    status(d.Name + " - reading...");
                    d.ReadMBs = RunPass(exe, target, d.Args, false, seconds, cancel, out d.ReadIops, out d.ReadLatMs);
                    done();
                    if (readOnly) continue;
                    status(d.Name + " - writing...");
                    d.WriteMBs = RunPass(exe, target, d.Args, true, seconds, cancel, out d.WriteIops, out d.WriteLatMs);
                    done();
                }
            }
            finally { if (file != null) try { File.Delete(file); } catch (Exception) { } }
        }

        // A plain-words reading of the sequential and 4K results.
        public static string Verdict(List<DiskTest> tests)
        {
            double seq = Math.Max(tests[0].ReadMBs, 0), rnd = Math.Max(tests[2].ReadMBs, 0);
            if (seq <= 0) return "";
            if (seq < 45) return "Very slow - like a USB 2 port or a failing drive. Try another port or cable.";
            if (rnd < 2) return "Behaves like a spinning hard disk: fine for storage, slow for Windows.";
            if (seq < 600) return "Behaves like a SATA SSD (or a fast USB drive).";
            if (seq < 4000) return "Behaves like an NVMe SSD (PCIe 3).";
            return "Behaves like a fast NVMe SSD (PCIe 4 or newer).";
        }

        // ---- processor ----------------------------------------------------------------------------------------------

        private static readonly Regex Tot = new Regex(@"^Tot:\s+\d+\s+\d+\s+(\d+)\s*$");

        // 7-Zip's benchmark (LZMA compress + decompress). Returns the total rating in MIPS, the unit 7-Zip's
        // published results use. threads = 1 for one core, 0 for all.
        public static int RunCpu(int threads, Func<bool> cancel, Action<string> line)
        {
            string exe = SevenZipExe();
            if (exe == null) throw new IOException("7-Zip is not downloaded.");
            StringBuilder o = new StringBuilder();
            int rc = ToolStore.Run(exe, "b" + (threads > 0 ? " -mmt" + threads : ""), cancel, delegate(string l)
            {
                lock (o) o.AppendLine(l);
                if (line != null && l.Trim().Length > 0) line(l.Trim());
            });
            foreach (string l in o.ToString().Split('\n'))
            {
                Match m = Tot.Match(l.TrimEnd());
                if (m.Success) return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            }
            throw new IOException("the 7-Zip benchmark did not finish (exit " + rc + ").");
        }

        // "Intel(R) Core(TM) i7-8650U CPU @ 1.90GHz - 4 cores, 8 threads - 16 GB memory"
        public static string Machine()
        {
            string cpu = "", cores = "";
            try
            {
                using (System.Management.ManagementObjectSearcher s = new System.Management.ManagementObjectSearcher(
                           "SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor"))
                    foreach (System.Management.ManagementObject o in s.Get())
                    {
                        cpu = Regex.Replace(Convert.ToString(o["Name"]) ?? "", @"\s+", " ").Trim();
                        cores = Convert.ToString(o["NumberOfCores"]) + " cores, " + Convert.ToString(o["NumberOfLogicalProcessors"]) + " threads";
                        break;
                    }
            }
            catch (Exception) { }
            if (cpu.Length == 0) { cpu = "Processor"; cores = Environment.ProcessorCount + " threads"; }
            long mem = ToolStore.MemoryBytes();
            return cpu + "  -  " + cores + (mem > 0 ? "  -  " + Math.Round(mem / 1073741824.0) + " GB memory" : "");
        }
    }
}
