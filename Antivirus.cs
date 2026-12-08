using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace DriveCloner
{
    // One thing a scan found.
    internal sealed class Threat
    {
        public string Name = "", File = "";
        public string Moved;   // where it went when it was quarantined
    }

    // Offline virus scan of a drive with a proven free engine: ClamAV (Cisco Talos, GPL - works in the rescue
    // environment too) or, on a normal Windows, that PC's own Microsoft Defender. Scanning a Windows that is not running
    // is the point: its malware cannot hide files or stop the scanner. Nothing is deleted - a found file is only listed,
    // and moved to a quarantine folder on the same drive when asked.
    internal static class Antivirus
    {
        public const string ClamVersion = "1.5.5";
        public const string ClamFolder = "ClamAV";

        public static string ClamUrl
        {
            get
            {
                return "https://github.com/Cisco-Talos/clamav/releases/download/clamav-" + ClamVersion + "/clamav-" + ClamVersion +
                       ".win." + (IsArm64() ? "arm64" : "x64") + ".zip";
            }
        }

        private static bool IsArm64()
        {
            string a = (Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432") ?? Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "");
            return a.Equals("ARM64", StringComparison.OrdinalIgnoreCase);
        }

        // The ClamAV folder (with clamscan.exe), or null.
        public static string ClamHome
        {
            get
            {
                string exe = ToolStore.Find(Path.Combine(ClamFolder, "clamscan.exe"));
                return exe == null ? null : Path.GetDirectoryName(exe);
            }
        }

        public static string DbFolder(string home) { return Path.Combine(home, "database"); }

        // When the newest definitions file was written, or null when there are none yet.
        public static DateTime? DefinitionsDate(string home)
        {
            if (home == null) return null;
            string db = DbFolder(home);
            bool main = File.Exists(Path.Combine(db, "main.cvd")) || File.Exists(Path.Combine(db, "main.cld"));
            if (!main) return null;
            DateTime best = DateTime.MinValue;
            foreach (string n in new string[] { "daily.cvd", "daily.cld" })
            {
                string f = Path.Combine(db, n);
                if (File.Exists(f) && File.GetLastWriteTime(f) > best) best = File.GetLastWriteTime(f);
            }
            return best == DateTime.MinValue ? (DateTime?)null : best;
        }

        // Downloads ClamAV into root\ClamAV (only the programs it needs, about 100 MB of the 225 MB zip).
        public static string InstallClam(string root, Action<string> status, Func<bool> cancel)
        {
            string home = Path.Combine(root, ClamFolder);
            Directory.CreateDirectory(home);
            // The zip goes next to its destination, not to %TEMP%: in the rescue environment that is the RAM drive.
            string zip = Path.Combine(root, "clamav-download.zip");
            try
            {
                ToolStore.Download(ClamUrl, zip, delegate(long done, long total)
                {
                    status("Downloading ClamAV " + ClamVersion + "...  " + ToolStore.Size(done) + (total > 0 ? " of " + ToolStore.Size(total) : ""));
                }, cancel);
                status("Unpacking ClamAV...");
                using (ZipArchive za = ZipFile.OpenRead(zip))
                {
                    foreach (ZipArchiveEntry e in za.Entries)
                    {
                        string name = e.FullName.Replace('/', '\\');
                        int slash = name.IndexOf('\\');
                        if (slash < 0 || e.Name.Length == 0) continue;
                        string rel = name.Substring(slash + 1);   // drop the clamav-x.y.z.win.x64\ folder
                        string low = rel.ToLowerInvariant();
                        bool want = (low.IndexOf('\\') < 0 && (low.EndsWith(".dll") || low == "clamscan.exe" || low == "freshclam.exe")) ||
                                    low.StartsWith("certs\\") || low == "copying.txt";
                        if (!want) continue;
                        string dst = Path.Combine(home, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(dst));
                        e.ExtractToFile(dst, true);
                    }
                }
                if (!File.Exists(Path.Combine(home, "clamscan.exe"))) throw new IOException("the ClamAV download did not contain clamscan.exe.");
                File.WriteAllText(Path.Combine(home, "SOURCE.txt"),
                    "ClamAV " + ClamVersion + " (Cisco Talos) - GNU GPL v2, downloaded unmodified by DriveCloner from\r\n" + ClamUrl +
                    "\r\nSource code: https://github.com/Cisco-Talos/clamav\r\nThe virus definitions in \"database\" come from database.clamav.net (freshclam).\r\n");
            }
            finally { try { File.Delete(zip); File.Delete(zip + ".part"); } catch (Exception) { } }
            return home;
        }

        // Gets or refreshes the virus definitions (about 400 MB the first time, a few MB a day after that).
        public static void UpdateClam(string home, Action<string> status, Func<bool> cancel)
        {
            string db = DbFolder(home);
            Directory.CreateDirectory(db);
            string conf = Path.Combine(home, "freshclam.conf");
            File.WriteAllText(conf,
                "# Written by DriveCloner\r\nDatabaseDirectory \"" + db + "\"\r\nDatabaseMirror database.clamav.net\r\n" +
                "ScriptedUpdates yes\r\nConnectTimeout 30\r\nReceiveTimeout 0\r\n", Encoding.ASCII);
            StringBuilder log = new StringBuilder();
            int rc = ToolStore.Run(Path.Combine(home, "freshclam.exe"), "--config-file=\"" + conf + "\" --datadir=\"" + db + "\" --stdout --show-progress",
                cancel, delegate(string line)
                {
                    string t = line.Trim();
                    if (t.Length == 0) return;
                    lock (log) log.AppendLine(t);
                    status(t.Length > 110 ? t.Substring(0, 110) : t);
                });
            if (rc != 0 && DefinitionsDate(home) == null)
            {
                string tail = log.ToString().Trim();
                int cut = Math.Max(0, tail.Length - 300);
                throw new IOException("freshclam could not download the definitions (exit " + rc + "): " + tail.Substring(cut));
            }
        }

        // ---- Microsoft Defender (normal Windows only) --------------------------------------------------------------

        public static string DefenderExe()
        {
            if (WinPeBuilder.IsWinPe()) return null;
            List<string> c = new List<string>();
            try
            {
                string plat = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Microsoft\Windows Defender\Platform");
                if (Directory.Exists(plat))
                {
                    List<string> vers = new List<string>(Directory.GetDirectories(plat));
                    vers.Sort(delegate(string a, string b) { return VersionOf(b).CompareTo(VersionOf(a)); });
                    foreach (string v in vers) c.Add(Path.Combine(v, "MpCmdRun.exe"));
                }
            }
            catch (Exception) { }
            foreach (string pf in new string[] { Environment.GetEnvironmentVariable("ProgramW6432"), Environment.GetEnvironmentVariable("ProgramFiles") })
                if (!string.IsNullOrEmpty(pf)) c.Add(Path.Combine(pf, @"Windows Defender\MpCmdRun.exe"));
            foreach (string f in c) if (File.Exists(f)) return f;
            return null;
        }

        private static Version VersionOf(string dir)
        {
            Version v;
            string n = Path.GetFileName(dir);
            int dash = n.IndexOf('-');
            if (dash > 0) n = n.Substring(0, dash);
            return Version.TryParse(n, out v) ? v : new Version(0, 0);
        }

        public static void UpdateDefender(Action<string> status, Func<bool> cancel)
        {
            string exe = DefenderExe();
            if (exe == null) throw new IOException("Microsoft Defender is not on this PC.");
            StringBuilder o = new StringBuilder();
            status("Microsoft Defender is updating its definitions...");
            int rc = ToolStore.Run(exe, "-SignatureUpdate", cancel, delegate(string l) { lock (o) o.AppendLine(l); });
            if (rc != 0) throw new IOException("Defender could not update (exit " + rc + "). " + o.ToString().Trim().Replace("\r\n", " "));
        }

        // ---- the scan -----------------------------------------------------------------------------------------------

        // The folders a quick scan covers on a Windows drive: where malware nearly always sits or starts from.
        public static List<string> QuickTargets(string drive)
        {
            List<string> t = new List<string>();
            foreach (string rel in new string[] { "Users", "ProgramData", @"Windows\Temp", @"Windows\System32\Tasks", @"Windows\System32\drivers",
                                                  @"Windows\SysWOW64\drivers", "Program Files", "Program Files (x86)", "Temp" })
            {
                string p = Path.Combine(drive, rel);
                if (Directory.Exists(p)) t.Add(p);
            }
            if (t.Count == 0) t.Add(drive);
            return t;
        }

        // Counts the files under the targets (for the progress bar) - runs next to the scan, so it never delays it.
        public static void CountFiles(List<string> targets, Func<bool> stop, Action<long> counted)
        {
            long n = 0;
            Stack<string> dirs = new Stack<string>();
            foreach (string t in targets) dirs.Push(t);
            DateTime last = DateTime.MinValue;
            while (dirs.Count > 0 && !stop())
            {
                string d = dirs.Pop();
                try
                {
                    foreach (string f in Directory.EnumerateFiles(d)) n++;
                    foreach (string s in Directory.EnumerateDirectories(d))
                    {
                        try { if ((File.GetAttributes(s) & FileAttributes.ReparsePoint) == 0) dirs.Push(s); } catch (Exception) { }
                    }
                }
                catch (Exception) { }
                if ((DateTime.UtcNow - last).TotalMilliseconds > 500) { counted(n); last = DateTime.UtcNow; }
            }
            if (!stop()) counted(n);
        }

        // "E:\" must reach the program as E:\ - a lone backslash before the closing quote would escape it.
        private static string Quote(string path)
        {
            string p = path.TrimEnd('\\');
            return "\"" + p + (p.Length == 2 && p[1] == ':' ? "\\\\" : "") + "\"";
        }

        private static readonly Regex ClamLine = new Regex(@"^(.+): (.+?) FOUND$");

        // Scans with ClamAV. file gets every file it finished (for the progress), threat every find.
        // Returns a one-line summary; throws when ClamAV itself failed.
        public static string ScanClam(string home, List<string> targets, Func<bool> cancel, Action<string> file, Action<Threat> threat)
        {
            StringBuilder args = new StringBuilder();
            args.Append("--database=\"" + DbFolder(home) + "\" --recursive --stdout --bell=no --max-filesize=200M --max-scansize=400M");
            args.Append(" --exclude-dir=\"System Volume Information\"");
            foreach (string t in targets) args.Append(" " + Quote(t));
            string scanned = null, infected = null, error = null;
            bool summary = false;
            int rc = ToolStore.Run(Path.Combine(home, "clamscan.exe"), args.ToString(), cancel, delegate(string line)
            {
                if (line.StartsWith("----------- SCAN SUMMARY")) { summary = true; return; }
                if (summary)
                {
                    if (line.StartsWith("Scanned files:")) scanned = line.Substring(14).Trim();
                    else if (line.StartsWith("Infected files:")) infected = line.Substring(15).Trim();
                    return;
                }
                Match m = ClamLine.Match(line);
                if (m.Success) { Threat t = new Threat(); t.File = m.Groups[1].Value; t.Name = m.Groups[2].Value; threat(t); file(t.File); return; }
                if (line.StartsWith("ERROR:") || line.StartsWith("LibClamAV Error")) { if (error == null) error = line; return; }
                int colon = line.LastIndexOf(": ", StringComparison.Ordinal);
                if (colon > 2) file(line.Substring(0, colon));
            });
            if (rc == 2 && scanned == null) throw new IOException("ClamAV could not scan: " + (error ?? "exit 2") +
                                                                 (DefinitionsDate(home) == null ? " - download the definitions first." : ""));
            return "ClamAV checked " + (scanned ?? "?") + " files; " + (infected ?? "0") + " infected.";
        }

        private static readonly Regex DefThreat = new Regex(@"^\s*Threat\s*:\s*(.+)$"), DefFile = new Regex(@"^\s*file\s*:\s*(.+)$", RegexOptions.IgnoreCase);

        // Scans with Microsoft Defender (custom scan, report only - Defender is told not to clean anything itself).
        public static string ScanDefender(List<string> targets, Func<bool> cancel, Action<string> file, Action<Threat> threat)
        {
            string exe = DefenderExe();
            if (exe == null) throw new IOException("Microsoft Defender is not on this PC.");
            int found = 0;
            foreach (string t in targets)
            {
                file(t);
                string current = null;
                StringBuilder o = new StringBuilder();
                int rc = ToolStore.Run(exe, "-Scan -ScanType 3 -File " + Quote(t) + " -DisableRemediation",
                    cancel, delegate(string line)
                    {
                        lock (o) o.AppendLine(line);
                        Match m = DefThreat.Match(line);
                        if (m.Success) { current = m.Groups[1].Value.Trim(); return; }
                        m = DefFile.Match(line);
                        if (m.Success && current != null)
                        {
                            Threat th = new Threat(); th.Name = current; th.File = m.Groups[1].Value.Trim();
                            found++; threat(th);
                        }
                    });
                // 0 = clean, 2 = threats found; anything else is Defender refusing (e.g. turned off by another antivirus).
                if (rc != 0 && rc != 2)
                    throw new IOException("Microsoft Defender could not scan (exit " + rc + "): " + o.ToString().Trim().Replace("\r\n", " ") +
                                          " - is another antivirus in charge on this PC? Use ClamAV instead.");
            }
            return "Microsoft Defender finished; " + found + " found.";
        }

        // ---- quarantine ---------------------------------------------------------------------------------------------

        // Moves the file into <drive>\DriveCloner-Quarantine\<when>\<its path>.quarantine and notes where it came from.
        // A file inside an archive cannot be moved on its own; that is reported, not forced.
        public static string Quarantine(Threat t, string stamp)
        {
            string src = t.File;
            int arrow = src.IndexOf("->", StringComparison.Ordinal);
            if (arrow > 0) src = src.Substring(0, arrow).Trim();   // Defender: "archive.zip->inner.exe"
            if (!File.Exists(src)) return "not found (it may be inside an archive)";
            string root = Path.GetPathRoot(src);
            string folder = Path.Combine(root, @"DriveCloner-Quarantine\" + stamp);
            string rel = src.Substring(root.Length);
            string dst = Path.Combine(folder, rel + ".quarantine");
            Directory.CreateDirectory(Path.GetDirectoryName(dst));
            File.SetAttributes(src, FileAttributes.Normal);
            File.Move(src, dst);
            File.AppendAllText(Path.Combine(folder, "quarantine.txt"),
                DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "\t" + t.Name + "\t" + src + "\t->\t" + dst + "\r\n", Encoding.UTF8);
            t.Moved = dst;
            return null;
        }
    }
}
