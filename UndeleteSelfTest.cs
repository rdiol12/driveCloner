// "DriveCloner.exe /undelete-selftest <drive> <expected file> <log file>": "Recover deleted files" against a real
// Windows volume. CI makes small NTFS, FAT32 and exFAT drives, copies files on, deletes them (and sends one to the
// Recycle Bin), and lists each deleted file as "<path>|<md5>" in the expected file. This scans the drive raw,
// finds every expected file and checks that what it recovers has the same MD5. Exit code 0 = everything passed.
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DriveCloner
{
    internal static class UndeleteSelfTest
    {
        public static int RunCli(string[] args)
        {
            int i = Array.FindIndex(args, delegate(string a) { return a.Equals("/undelete-selftest", StringComparison.OrdinalIgnoreCase); });
            string drive = i + 1 < args.Length ? args[i + 1] : null;
            string expected = i + 2 < args.Length ? args[i + 2] : null;
            string logFile = i + 3 < args.Length ? args[i + 3] : null;
            StringBuilder log = new StringBuilder();
            int failed;
            try { failed = Run(drive, expected, delegate(string s) { log.AppendLine(s); }); }
            catch (Exception ex) { log.AppendLine("FAIL: " + ex); failed = 1; }
            log.AppendLine(failed == 0 ? "SELFTEST PASS" : "SELFTEST FAIL");
            if (logFile != null) File.AppendAllText(logFile, log.ToString());
            else Console.Write(log.ToString());
            return failed == 0 ? 0 : 1;
        }

        public static int Run(string drive, string expectedFile, Action<string> log)
        {
            int failed = 0;
            Action<bool, string> that = delegate(bool ok, string what) { log((ok ? "ok    " : "FAIL  ") + what); if (!ok) failed++; };
            bool image = File.Exists(drive);
            DateTime t0 = DateTime.Now;
            using (VolumeReader v = image ? VolumeReader.OpenImage(drive) : VolumeReader.OpenDrive(drive))
            {
                Undelete.Trace = log;
                DeletedScan s;
                try { s = Undelete.Scan(v, drive, null, null); } finally { Undelete.Trace = null; }
                if (!image) s.Files.AddRange(Undelete.RecycleBin(drive, null));
                log("      " + drive + " " + s.FileSystem + ", cluster " + s.ClusterSize + ": " + s.Files.Count + " deleted files in " +
                    (DateTime.Now - t0).TotalSeconds.ToString("0.0") + " s (" + s.Scanned + " records)");
                foreach (DeletedFile f in s.Files)
                    log("      " + f.Path + "  " + f.Size + "  " + f.ChanceText + (f.Problem != null ? " (" + f.Problem + ")" : ""));
                foreach (string line in File.ReadAllLines(expectedFile))
                {
                    string[] p = line.Trim().Split('|');
                    if (p.Length < 2) continue;
                    string path = p[0].Trim(), md5 = p[1].Trim().ToLowerInvariant();
                    bool bin = path.StartsWith("recycle:", StringComparison.OrdinalIgnoreCase);
                    if (bin) path = path.Substring(8);
                    DeletedFile hit = Find(s, path, bin);
                    that(hit != null, "found " + (bin ? "in the Recycle Bin " : "") + path + (hit != null && hit.Path != path ? " (as " + hit.Path + ")" : ""));
                    if (hit == null) continue;
                    that(bin ? hit.LivePath != null : hit.Chance == 2, "chance of " + path + ": " + hit.ChanceText);
                    MemoryStream m = new MemoryStream();
                    Undelete.Recover(v, s, hit, m, null);
                    string got;
                    using (MD5 h = MD5.Create()) got = BitConverter.ToString(h.ComputeHash(m.ToArray())).Replace("-", "").ToLowerInvariant();
                    that(got == md5, "recovered " + path + " byte for byte (" + m.Length + " bytes, md5 " + got + ")");
                }
            }
            return failed;
        }

        // Exact path first; FAT keeps no first letter for 8.3-only names ("_mall.txt"), so then match the rest.
        private static DeletedFile Find(DeletedScan s, string path, bool bin)
        {
            foreach (DeletedFile f in s.Files)
                if ((f.LivePath != null) == bin && f.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) return f;
            int cut = path.LastIndexOf('\\');
            string folder = cut <= 0 ? "\\" : path.Substring(0, cut), name = path.Substring(cut + 1);
            foreach (DeletedFile f in s.Files)
                if ((f.LivePath != null) == bin && f.Name.StartsWith("_", StringComparison.Ordinal) && name.Length > 1 &&
                    f.Name.Substring(1).Equals(name.Substring(1), StringComparison.OrdinalIgnoreCase) &&
                    f.Folder.TrimEnd('\\').Equals(folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    return f;
            return null;
        }
    }
}
