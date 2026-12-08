using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace DriveCloner
{
    // The full driver pack on the rescue USB (Strelec-style), built on Snappy Driver Installer Origin (SDIO, GPL v3,
    // https://www.glenn.delahoy.com/snappy-driver-installer-origin/). Nothing of it is in git or in the ISO:
    //   1. on a normal PC, Tools > Driver pack downloads SDIO itself (an official zip, over HTTPS) into
    //      <USB>\DriveCloner-tools\SDIO and lets SDIO fetch its driver packs (DP_*.7z, from SDIO's own torrent);
    //   2. DriveCloner reads every .inf in those packs once and writes a small index of hardware IDs
    //      (SDIO\DriveCloner-index\<pack>.idx, text) - which driver fits which device;
    //   3. at boot, the rescue USB lists the devices that have NO driver, looks their hardware IDs up in that index,
    //      unpacks only the matching driver folders (SDIO's own 7-Zip) and loads them with drvload. Disk controllers
    //      (Intel RST/VMD, RAID), network and Wi-Fi cards, chipset and USB controllers come up; nothing else is loaded;
    //   4. "Restore to different hardware" adds the same matching drivers to the restored Windows.
    // Packs can also be unpacked folders (SDIO\drivers\<name>\...), so any .inf tree dropped there is used too.
    internal static class DriverPack
    {
        public const string Folder = "SDIO";                 // below a DriveCloner-tools folder
        public const string IndexFolder = "DriveCloner-index";
        public const string CacheFolder = "DriveCloner-cache";
        public const string PageUrl = "https://www.glenn.delahoy.com/snappy-driver-installer-origin/";
        public const string KnownZipUrl = "https://www.glenn.delahoy.com/downloads/sdio/SDIO_2.0.9.894.zip";

        // Device setup classes worth loading in the rescue environment and adding to a restored Windows: disk
        // controllers, network + Wi-Fi, chipset, USB, input, card readers. Graphics, sound, printers... are left out.
        public static readonly string[] UsefulClasses = { "Net", "SCSIAdapter", "HDC", "System", "USB", "HIDClass", "Keyboard", "Mouse", "SDHost", "Bluetooth" };

        // SDIO packs that never hold such drivers - not indexed (saves a long unpack of several GB of graphics drivers).
        private static readonly string[] SkipPacks = { "Video", "Graphics", "Sound", "Printer", "Webcam", "Biometric", "Monitor", "Modem", "Telephone", "TV", "Scanner" };

        // ---- where it is ------------------------------------------------------------------------------------------

        // The SDIO folder that holds an index (the USB stick's, normally), or null.
        public static string Find()
        {
            foreach (string root in ToolStore.Roots())
            {
                try
                {
                    string d = Path.Combine(root, Folder);
                    if (Directory.Exists(Path.Combine(d, IndexFolder)) && Directory.GetFiles(Path.Combine(d, IndexFolder), "*.idx").Length > 0) return d;
                }
                catch (Exception) { }
            }
            return null;
        }

        // The SDIO folder on any drive, indexed or not (to resume a download), or null.
        public static string FindSdio()
        {
            foreach (string root in ToolStore.Roots())
            {
                try { string d = Path.Combine(root, Folder); if (SdioExe(d) != null) return d; }
                catch (Exception) { }
            }
            return null;
        }

        public static string DriversDir(string sdio) { return Path.Combine(sdio, "drivers"); }

        // SDIO_x64_R<build>.exe (newest) on 64-bit Windows, else SDIO_R<build>.exe. SDIO's own note: the 32-bit build
        // does not run in a 64-bit WinPE (it has no WOW64).
        public static string SdioExe(string sdio)
        {
            if (string.IsNullOrEmpty(sdio) || !Directory.Exists(sdio)) return null;
            string arch = NativeArch();
            string[] pats = arch == "x86" ? new[] { "SDIO_R*.exe" } : new[] { "SDIO_x64_R*.exe", "SDIO_x64*.exe" };
            foreach (string pat in pats)
            {
                string[] f = Directory.GetFiles(sdio, pat);
                if (f.Length > 0) { Array.Sort(f, StringComparer.OrdinalIgnoreCase); return f[f.Length - 1]; }
            }
            return null;
        }

        // AMD64, x86 or ARM64 - of the machine, not of this process.
        public static string NativeArch()
        {
            string a = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432");
            if (string.IsNullOrEmpty(a)) a = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "AMD64";
            a = a.ToUpperInvariant();
            return a == "X86" ? "x86" : a == "ARM64" ? "ARM64" : "AMD64";
        }

        private static int ArchBit()
        {
            string a = NativeArch();
            return a == "x86" ? 1 : a == "ARM64" ? 4 : 2;
        }

        // Driver packs: *.7z files and unpacked folders in SDIO\drivers.
        public static List<string> Packs(string sdio)
        {
            List<string> l = new List<string>();
            string d = DriversDir(sdio);
            if (!Directory.Exists(d)) return l;
            foreach (string f in Directory.GetFiles(d, "*.7z")) l.Add(f);
            foreach (string f in Directory.GetDirectories(d)) l.Add(f);
            l.Sort(StringComparer.OrdinalIgnoreCase);
            return l;
        }

        public static bool Skipped(string pack)
        {
            string n = Path.GetFileName(pack);
            foreach (string s in SkipPacks)
                if (n.IndexOf("_" + s, StringComparison.OrdinalIgnoreCase) >= 0 || n.StartsWith(s, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // ---- getting SDIO -----------------------------------------------------------------------------------------

        // Downloads and unpacks the newest SDIO zip into sdio (its official site; the version is read off the page).
        public static void DownloadSdio(string sdio, Action<string> status, Func<bool> cancel)
        {
            string url = KnownZipUrl;
            try
            {
                status("Looking up the newest Snappy Driver Installer Origin...");
                string tmpPage = Path.Combine(Path.GetTempPath(), "sdio-page.html");
                ToolStore.Download(PageUrl, tmpPage, null, cancel);
                Match m = Regex.Match(File.ReadAllText(tmpPage), @"https?://[^""'\s<>]*/downloads/sdio/SDIO_[0-9.]+\.zip", RegexOptions.IgnoreCase);
                if (m.Success) url = m.Value;
                try { File.Delete(tmpPage); } catch (Exception) { }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { }   // the known version still works

            string zip = Path.Combine(sdio, Path.GetFileName(url));
            status("Downloading " + Path.GetFileName(url) + "...");
            ToolStore.Download(url, zip, delegate(long done, long total)
            {
                status("Downloading " + Path.GetFileName(url) + " (" + ToolStore.Size(done) + (total > 0 ? " of " + ToolStore.Size(total) : "") + ")...");
            }, cancel);
            status("Unpacking Snappy Driver Installer Origin...");
            string tmp = Path.Combine(sdio, "_unzip");
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            System.IO.Compression.ZipFile.ExtractToDirectory(zip, tmp);
            // The zip may or may not have a top folder: take the folder that holds the program.
            string top = tmp;
            string[] exes = Directory.GetFiles(tmp, "SDIO_*.exe", SearchOption.AllDirectories);
            if (exes.Length > 0) top = Path.GetDirectoryName(exes[0]);
            MergeInto(top, sdio);
            Directory.Delete(tmp, true);
            File.Delete(zip);
            File.WriteAllText(Path.Combine(sdio, "SOURCE.txt"),
                "Snappy Driver Installer Origin by Glenn Delahoy - free software, GNU GPL v3 (source: https://sourceforge.net/projects/snappy-driver-installer-origin/).\r\n" +
                "Downloaded unmodified by DriveCloner from " + url + "\r\n" +
                "The driver packs in .\\drivers are the hardware makers' own drivers, fetched by SDIO itself.\r\n");
            if (SdioExe(sdio) == null) throw new IOException("The SDIO download has no SDIO program for this PC in it.");
        }

        private static void MergeInto(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string f in Directory.GetFiles(src))
            {
                string t = Path.Combine(dst, Path.GetFileName(f));
                if (File.Exists(t)) File.Delete(t);
                File.Move(f, t);
            }
            foreach (string d in Directory.GetDirectories(src)) MergeInto(d, Path.Combine(dst, Path.GetFileName(d)));
        }

        // Runs SDIO's own script engine to fetch every driver pack (all = true) or opens SDIO so the user ticks the
        // packs they want in its update list. Waits until SDIO closes.
        public static int RunSdio(string sdio, bool all, Action<string> status, Func<bool> cancel)
        {
            string exe = SdioExe(sdio);
            if (exe == null) throw new IOException("Snappy Driver Installer Origin is not downloaded yet.");
            string args;
            if (all)
            {
                string script = Path.Combine(sdio, "DriveCloner-get-all.txt");
                File.WriteAllText(script,
                    "# Written by DriveCloner: fetch SDIO's indexes and every driver pack, install nothing.\r\n" +
                    "logging on\r\nenableinstall off\r\ninit\r\ncheckupdates\r\nonerror goto :end\r\n" +
                    "get indexes\r\nget driverpacks all\r\n:end\r\nend\r\n");
                args = "-script:\"" + script + "\" -license:1 -norestorepnt -nosnapshot";
                status("Snappy Driver Installer is downloading every driver pack. This is large and can take hours - it can be stopped and run again later, it picks up where it stopped.");
            }
            else
            {
                args = "-checkupdates -license:1 -norestorepnt -nosnapshot";
                status("In Snappy Driver Installer, click the update notice, tick the driver packs you want and press OK. Close it when the download is done.");
            }
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false; psi.WorkingDirectory = sdio;
            using (Process p = Process.Start(psi))
            {
                while (!p.WaitForExit(500))
                {
                    if (cancel()) { try { p.Kill(); } catch (Exception) { } throw new OperationCanceledException(); }
                }
                return p.ExitCode;
            }
        }

        // ---- unpacking --------------------------------------------------------------------------------------------

        // A 7-Zip that runs here: SDIO's own (-7z, x64 or x86 to match the PC, also fine inside WinPE), else 7-Zip.
        private static bool Unpack(string sdio, string archive, string outDir, string what, bool recurse, Func<bool> cancel)
        {
            Directory.CreateDirectory(outDir);
            string exe = SdioExe(sdio);
            string args;
            if (exe != null) args = "-7z x \"" + archive + "\" -y -o\"" + outDir + "\" " + what + (recurse ? " -r" : "");
            else
            {
                exe = Benchmark.SevenZipExe();
                if (exe == null) return false;
                args = "x \"" + archive + "\" -y -o\"" + outDir + "\" " + what + (recurse ? " -r" : "");
            }
            ToolStore.Run(exe, args, cancel, null);
            return true;
        }

        // ---- the index --------------------------------------------------------------------------------------------
        // One text file per pack:
        //   #DCDRV1 <tab> pack file name <tab> pack size <tab> pack time (UTC ticks)
        //   F <tab> id <tab> .inf path inside the pack <tab> class <tab> yyyyMMdd <tab> version
        //   H <tab> file id <tab> arch bits (1 x86, 2 x64, 4 ARM64) <tab> hwid <tab> hwid ...   (lower case)

        private static string IndexDir(string sdio) { return Path.Combine(sdio, IndexFolder); }
        private static string IndexFile(string sdio, string pack) { return Path.Combine(IndexDir(sdio), Path.GetFileName(pack) + ".idx"); }

        private static string Stamp(string pack)
        {
            if (File.Exists(pack)) { FileInfo fi = new FileInfo(pack); return fi.Length + "\t" + fi.LastWriteTimeUtc.Ticks; }
            return "dir\t" + Directory.GetLastWriteTimeUtc(pack).Ticks;
        }

        public static bool UpToDate(string sdio, string pack)
        {
            string idx = IndexFile(sdio, pack);
            if (!File.Exists(idx) || !File.Exists(pack)) return false;   // unpacked folders are cheap to read again, and their date says little
            using (StreamReader r = new StreamReader(idx))
            {
                string head = r.ReadLine() ?? "";
                return head == "#DCDRV1\t" + Path.GetFileName(pack) + "\t" + Stamp(pack);
            }
        }

        // Indexes every pack that changed since last time, drops indexes of packs that are gone. Returns the summary.
        public static IndexStats BuildIndex(string sdio, Action<string> status, Action<int, int> progress, Func<bool> cancel)
        {
            Directory.CreateDirectory(IndexDir(sdio));
            List<string> packs = Packs(sdio);
            HashSet<string> keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int n = 0;
            foreach (string pack in packs)
            {
                if (cancel()) throw new OperationCanceledException();
                n++;
                if (progress != null) progress(n, packs.Count);
                if (Skipped(pack)) continue;
                keep.Add(Path.GetFileName(IndexFile(sdio, pack)));
                if (UpToDate(sdio, pack)) continue;
                status("Reading the drivers in " + Path.GetFileName(pack) + " (" + n + " of " + packs.Count + ")...");
                string infRoot = pack, tmp = null;
                if (File.Exists(pack))
                {
                    tmp = Path.Combine(Path.GetTempPath(), "dc-inf-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    if (!Unpack(sdio, pack, tmp, "*.inf", true, cancel)) throw new IOException("No 7-Zip to read " + Path.GetFileName(pack) + " with.");
                    infRoot = tmp;
                }
                try { WriteIndex(sdio, pack, infRoot); }
                finally { if (tmp != null) try { Directory.Delete(tmp, true); } catch (Exception) { } }
            }
            foreach (string f in Directory.GetFiles(IndexDir(sdio), "*.idx"))
                if (!keep.Contains(Path.GetFileName(f))) try { File.Delete(f); } catch (Exception) { }
            return Stats(sdio);
        }

        private static void WriteIndex(string sdio, string pack, string infRoot)
        {
            string idx = IndexFile(sdio, pack), part = idx + ".part";
            using (StreamWriter w = new StreamWriter(part, false, new UTF8Encoding(false)))
            {
                w.WriteLine("#DCDRV1\t" + Path.GetFileName(pack) + "\t" + Stamp(pack));
                int id = 0;
                foreach (string inf in Directory.GetFiles(infRoot, "*.inf", SearchOption.AllDirectories))
                {
                    InfInfo info;
                    try { info = InfInfo.Read(inf); } catch (Exception) { continue; }
                    if (info.Models.Count == 0) continue;
                    string rel = inf.Substring(infRoot.Length).TrimStart('\\', '/');
                    w.WriteLine("F\t" + id + "\t" + rel + "\t" + info.Class + "\t" + info.Date + "\t" + info.Version);
                    foreach (KeyValuePair<int, List<string>> m in info.Models)
                        w.WriteLine("H\t" + id + "\t" + m.Key + "\t" + string.Join("\t", m.Value.ToArray()));
                    id++;
                }
            }
            if (File.Exists(idx)) File.Delete(idx);
            File.Move(part, idx);
        }

        internal sealed class IndexStats { public int Packs, Drivers; public long Bytes; public DateTime Updated; }

        public static IndexStats Stats(string sdio)
        {
            IndexStats s = new IndexStats();
            try
            {
                foreach (string pack in Packs(sdio)) try { if (File.Exists(pack)) s.Bytes += new FileInfo(pack).Length; } catch (Exception) { }
                if (!Directory.Exists(IndexDir(sdio))) return s;
                foreach (string f in Directory.GetFiles(IndexDir(sdio), "*.idx"))
                {
                    s.Packs++;
                    DateTime t = File.GetLastWriteTime(f);
                    if (t > s.Updated) s.Updated = t;
                    foreach (string line in File.ReadLines(f)) if (line.StartsWith("F\t")) s.Drivers++;
                }
            }
            catch (Exception) { }
            return s;
        }

        // ---- matching ---------------------------------------------------------------------------------------------

        internal sealed class Pick
        {
            public PnpDevice Device;
            public string Pack, Inf, Class, Date, Version;
            public int Rank;                         // position of the matching ID in the device's list (lower is better)
            public string Folder;                    // set once unpacked
        }

        // The best driver in the index for each device, Windows' way: the earliest of the device's own IDs that any
        // driver lists wins (hardware IDs before compatible IDs), then the newest driver date.
        public static List<Pick> Match(string sdio, List<PnpDevice> devices, bool usefulOnly)
        {
            Dictionary<string, List<KeyValuePair<PnpDevice, int>>> want = new Dictionary<string, List<KeyValuePair<PnpDevice, int>>>(StringComparer.Ordinal);
            foreach (PnpDevice d in devices)
            {
                for (int i = 0; i < d.Ids.Count; i++)
                {
                    List<KeyValuePair<PnpDevice, int>> l;
                    if (!want.TryGetValue(d.Ids[i], out l)) want[d.Ids[i]] = l = new List<KeyValuePair<PnpDevice, int>>();
                    l.Add(new KeyValuePair<PnpDevice, int>(d, i));
                }
            }
            Dictionary<PnpDevice, Pick> best = new Dictionary<PnpDevice, Pick>();
            if (want.Count == 0 || !Directory.Exists(IndexDir(sdio))) return new List<Pick>();
            int arch = ArchBit();
            foreach (string idx in Directory.GetFiles(IndexDir(sdio), "*.idx"))
            {
                string pack = null;
                Dictionary<string, string[]> files = new Dictionary<string, string[]>();
                foreach (string line in File.ReadLines(idx))
                {
                    if (line.StartsWith("#DCDRV1\t")) { pack = Path.Combine(DriversDir(sdio), line.Split('\t')[1]); continue; }
                    if (line.StartsWith("F\t")) { string[] f = line.Split('\t'); if (f.Length >= 6) files[f[1]] = f; continue; }
                    if (!line.StartsWith("H\t")) continue;
                    string[] h = line.Split('\t');
                    int bits;
                    if (h.Length < 4 || !int.TryParse(h[2], out bits) || (bits & arch) == 0) continue;
                    for (int i = 3; i < h.Length; i++)
                    {
                        List<KeyValuePair<PnpDevice, int>> hits;
                        if (!want.TryGetValue(h[i], out hits)) continue;
                        string[] f;
                        if (!files.TryGetValue(h[1], out f)) continue;
                        if (usefulOnly && Array.IndexOf(UsefulClasses, f[3]) < 0 && !ClassIn(f[3])) continue;
                        foreach (KeyValuePair<PnpDevice, int> hit in hits)
                        {
                            Pick cur;
                            bool better = !best.TryGetValue(hit.Key, out cur) || hit.Value < cur.Rank ||
                                          (hit.Value == cur.Rank && (string.CompareOrdinal(f[4], cur.Date) > 0 ||
                                           (f[4] == cur.Date && CompareVersion(f[5], cur.Version) > 0)));
                            if (better)
                                best[hit.Key] = new Pick { Device = hit.Key, Pack = pack, Inf = f[2], Class = f[3], Date = f[4], Version = f[5], Rank = hit.Value };
                        }
                    }
                }
            }
            return new List<Pick>(best.Values);
        }

        private static bool ClassIn(string cls)
        {
            foreach (string c in UsefulClasses) if (string.Equals(c, cls, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static int CompareVersion(string a, string b)
        {
            string[] x = (a ?? "").Split('.'), y = (b ?? "").Split('.');
            for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
            {
                long p = 0, q = 0;
                if (i < x.Length) long.TryParse(x[i], out p);
                if (i < y.Length) long.TryParse(y[i], out q);
                if (p != q) return p.CompareTo(q);
            }
            return 0;
        }

        // Where unpacked drivers go: the USB stick (kept for the next boot) when it can be written, else TEMP.
        private static string CacheDir(string sdio)
        {
            string d = Path.Combine(sdio, CacheFolder);
            try
            {
                Directory.CreateDirectory(d);
                string probe = Path.Combine(d, ".w");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return d;
            }
            catch (Exception) { return Path.Combine(Path.GetTempPath(), "DriveCloner-drivers"); }
        }

        // Unpacks the folder of each picked .inf (once per folder). Returns the .inf paths on disk.
        public static List<string> Unpack(string sdio, List<Pick> picks, Action<string> log, Func<bool> cancel)
        {
            List<string> infs = new List<string>();
            HashSet<string> done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string cache = CacheDir(sdio);
            foreach (Pick p in picks)
            {
                if (cancel()) throw new OperationCanceledException();
                string dirInPack = Path.GetDirectoryName(p.Inf) ?? "";
                string path;
                if (Directory.Exists(p.Pack)) path = Path.Combine(p.Pack, p.Inf);
                else
                {
                    string outDir = Path.Combine(cache, Path.GetFileNameWithoutExtension(p.Pack));
                    path = Path.Combine(outDir, p.Inf);
                    if (!File.Exists(path) && done.Add(p.Pack + "|" + dirInPack))
                    {
                        log("  unpacking " + (dirInPack.Length > 0 ? dirInPack : p.Inf) + " from " + Path.GetFileName(p.Pack) + "...");
                        Unpack(sdio, p.Pack, outDir, "\"" + (dirInPack.Length > 0 ? dirInPack : p.Inf) + "\"", false, cancel);
                    }
                }
                if (File.Exists(path)) { p.Folder = Path.GetDirectoryName(path); if (!infs.Contains(path)) infs.Add(path); }
                else log("  could not unpack " + p.Inf + " from " + Path.GetFileName(p.Pack));
            }
            return infs;
        }

        // ---- at boot ----------------------------------------------------------------------------------------------

        internal sealed class BootResult { public int Missing, Loaded, NetLoaded, StorageLoaded; public List<string> Names = new List<string>(); public List<string> Unmatched = new List<string>(); }

        // Loads drivers for every device that has none, from the driver pack. Two rounds: a controller's driver can
        // reveal new devices behind it (a VMD/RAID controller's disks, a hub's devices). Never throws but for cancel.
        public static BootResult LoadMissing(string sdio, Action<string> log, Func<bool> cancel)
        {
            BootResult r = new BootResult();
            HashSet<string> tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int round = 0; round < 2; round++)
            {
                List<PnpDevice> missing = new List<PnpDevice>();
                foreach (PnpDevice d in PnpDevice.List()) if (d.NeedsDriver && !tried.Contains(d.InstanceKey)) missing.Add(d);
                if (missing.Count == 0) break;
                if (round == 0) r.Missing = missing.Count;
                log("Devices without a driver: " + missing.Count + ". Looking them up in the driver pack...");
                List<Pick> picks = Match(sdio, missing, true);
                foreach (PnpDevice d in missing)
                {
                    tried.Add(d.InstanceKey);
                    bool hit = false;
                    foreach (Pick p in picks) if (p.Device == d) hit = true;
                    if (!hit && round == 0) r.Unmatched.Add(d.Name + "  (" + (d.Ids.Count > 0 ? d.Ids[0] : "?") + ")");
                }
                if (picks.Count == 0) break;
                List<string> infs = Unpack(sdio, picks, log, cancel);
                foreach (string inf in infs)
                {
                    if (cancel()) throw new OperationCanceledException();
                    StringBuilder o = new StringBuilder();
                    int rc = -1;
                    try { rc = Proc.Run(Path.Combine(Environment.SystemDirectory, "drvload.exe"), "\"" + inf + "\"", null, null, o); }
                    catch (Exception ex) { log("  drvload failed for " + inf + ": " + ex.Message.Split('\r')[0]); }
                    Pick p = null;
                    foreach (Pick q in picks) if (q.Folder != null && string.Equals(Path.Combine(q.Folder, Path.GetFileName(q.Inf)), inf, StringComparison.OrdinalIgnoreCase)) p = q;
                    string what = p != null ? p.Device.Name : Path.GetFileName(inf);
                    if (rc == 0)
                    {
                        r.Loaded++;
                        r.Names.Add(what);
                        if (p != null && string.Equals(p.Class, "Net", StringComparison.OrdinalIgnoreCase)) r.NetLoaded++;
                        if (p != null && (string.Equals(p.Class, "SCSIAdapter", StringComparison.OrdinalIgnoreCase) || string.Equals(p.Class, "HDC", StringComparison.OrdinalIgnoreCase))) r.StorageLoaded++;
                        log("  loaded " + Path.GetFileName(inf) + " for " + what);
                    }
                    else log("  " + Path.GetFileName(inf) + " did not load (drvload code " + rc + ") for " + what);
                }
                PnpDevice.Rescan();
            }
            return r;
        }

        // Driver folders for a restored Windows: the best match for every device of this PC in the useful classes,
        // unpacked. Used by "Restore to different hardware".
        public static List<string> FoldersForThisPc(string sdio, Action<string> log, Func<bool> cancel)
        {
            List<Pick> picks = Match(sdio, PnpDevice.List(), true);
            log("Driver pack: " + picks.Count + " of this PC's devices have a matching driver.");
            Unpack(sdio, picks, log, cancel);
            List<string> folders = new List<string>();
            foreach (Pick p in picks) if (p.Folder != null && !folders.Contains(p.Folder)) folders.Add(p.Folder);
            return folders;
        }
    }

    // What an .inf says about itself: its class, date/version and the hardware IDs of each models section.
    internal sealed class InfInfo
    {
        public string Class = "", Date = "", Version = "";
        public readonly List<KeyValuePair<int, List<string>>> Models = new List<KeyValuePair<int, List<string>>>();

        public static InfInfo Read(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            string text;
            if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE) text = Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
            else if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF) text = Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
            else if (raw.Length >= 2 && raw[1] == 0 && raw[0] != 0) text = Encoding.Unicode.GetString(raw);
            else text = Encoding.Default.GetString(raw);
            return Parse(text);
        }

        public static InfInfo Parse(string text)
        {
            Dictionary<string, List<string>> sections = Sections(text);
            InfInfo info = new InfInfo();
            Dictionary<string, string> strings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, List<string>> s in sections)
            {
                if (!s.Key.StartsWith("strings", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (string line in s.Value)
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) { string k = line.Substring(0, eq).Trim(); if (!strings.ContainsKey(k)) strings[k] = Unquote(line.Substring(eq + 1).Trim()); }
                }
            }
            Func<string, string> expand = delegate(string v)
            {
                return Regex.Replace(v, @"%([^%]+)%", delegate(Match m) { string r; return strings.TryGetValue(m.Groups[1].Value, out r) ? r : m.Value; });
            };

            List<string> ver;
            if (sections.TryGetValue("version", out ver))
            {
                foreach (string line in ver)
                {
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    string k = line.Substring(0, eq).Trim(), v = expand(line.Substring(eq + 1).Trim());
                    if (k.Equals("Class", StringComparison.OrdinalIgnoreCase)) info.Class = Unquote(v);
                    else if (k.Equals("DriverVer", StringComparison.OrdinalIgnoreCase))
                    {
                        string[] p = v.Split(',');
                        DateTime d;
                        if (DateTime.TryParseExact(p[0].Trim(), new[] { "MM/dd/yyyy", "M/d/yyyy", "MM-dd-yyyy", "M-d-yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out d))
                            info.Date = d.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                        if (p.Length > 1) info.Version = p[1].Trim();
                    }
                }
            }
            info.Class = info.Class.Replace("\t", "");

            List<string> mfg;
            if (!sections.TryGetValue("manufacturer", out mfg)) return info;
            foreach (string line in mfg)
            {
                int eq = line.IndexOf('=');
                string value = eq >= 0 ? line.Substring(eq + 1) : line;
                string[] parts = value.Split(',');
                string baseName = Unquote(expand(parts[0].Trim()));
                if (baseName.Length == 0) continue;
                List<KeyValuePair<string, int>> targets = new List<KeyValuePair<string, int>>();
                if (parts.Length == 1) targets.Add(new KeyValuePair<string, int>(baseName, 1));   // undecorated: x86 only
                for (int i = 1; i < parts.Length; i++)
                {
                    string deco = parts[i].Trim();
                    int bits = DecorationArch(deco);
                    if (bits != 0) targets.Add(new KeyValuePair<string, int>(baseName + "." + deco, bits));
                }
                foreach (KeyValuePair<string, int> t in targets)
                {
                    List<string> models;
                    if (!sections.TryGetValue(t.Key.ToLowerInvariant(), out models)) continue;
                    List<string> ids = new List<string>();
                    foreach (string m in models)
                    {
                        int e = m.IndexOf('=');
                        if (e < 0) continue;
                        string[] f = m.Substring(e + 1).Split(',');
                        for (int i = 1; i < f.Length; i++)
                        {
                            string id = Unquote(expand(f[i].Trim())).ToLowerInvariant();
                            if (id.Length > 0 && id.IndexOf('\t') < 0 && !ids.Contains(id)) ids.Add(id);
                        }
                    }
                    if (ids.Count > 0) info.Models.Add(new KeyValuePair<int, List<string>>(t.Value, ids));
                }
            }
            return info;
        }

        // "NTamd64.10.0...16299" -> x64 (2). "NTx86" / "NT" -> x86 (1). "NTarm64" -> ARM64 (4). Itanium, 32-bit ARM -> 0.
        internal static int DecorationArch(string deco)
        {
            string d = deco.ToLowerInvariant();
            if (!d.StartsWith("nt")) return 0;
            string a = d.Substring(2).Split('.')[0];
            switch (a)
            {
                case "amd64": return 2;
                case "arm64": return 4;
                case "x86": case "": return 1;
                default: return 0;
            }
        }

        private static string Unquote(string s)
        {
            s = s.Trim();
            if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"') s = s.Substring(1, s.Length - 2);
            return s;
        }

        // Section name (lower case) -> its lines, comments removed, "\" continuations joined. Repeated sections merge.
        private static Dictionary<string, List<string>> Sections(string text)
        {
            Dictionary<string, List<string>> map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            List<string> cur = null;
            StringBuilder pending = new StringBuilder();
            foreach (string raw in text.Split('\n'))
            {
                string line = StripComment(raw.TrimEnd('\r'));
                if (line.EndsWith("\\")) { pending.Append(line, 0, line.Length - 1); continue; }
                if (pending.Length > 0) { line = pending.ToString() + line; pending.Length = 0; }
                string t = line.Trim();
                if (t.Length == 0) continue;
                if (t[0] == '[')
                {
                    int end = t.IndexOf(']');
                    string name = (end > 0 ? t.Substring(1, end - 1) : t.Substring(1)).Trim().ToLowerInvariant();
                    if (!map.TryGetValue(name, out cur)) map[name] = cur = new List<string>();
                    continue;
                }
                if (cur != null) cur.Add(t);
            }
            return map;
        }

        private static string StripComment(string s)
        {
            bool q = false;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '"') q = !q;
                else if (s[i] == ';' && !q) return s.Substring(0, i);
            }
            return s;
        }
    }

    // The devices Plug and Play sees right now, through SetupAPI (always there, WinPE included - unlike WMI).
    internal sealed class PnpDevice
    {
        public string Name = "", InstanceKey = "";
        public readonly List<string> Ids = new List<string>();   // hardware IDs then compatible IDs, lower case
        public int Problem;
        public bool HasProblem;

        // No driver: "not configured" (1), "reinstall" (18), "drivers not installed" (28).
        public bool NeedsDriver { get { return HasProblem && (Problem == 1 || Problem == 18 || Problem == 28); } }

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }

        private const int DIGCF_PRESENT = 0x2, DIGCF_ALLCLASSES = 0x4;
        private const int SPDRP_DEVICEDESC = 0, SPDRP_HARDWAREID = 1, SPDRP_COMPATIBLEIDS = 2, SPDRP_FRIENDLYNAME = 0xC;
        private const uint DN_HAS_PROBLEM = 0x400;

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string enumerator, IntPtr hwnd, int flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr set, int index, ref SP_DEVINFO_DATA data);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA data, int prop, out int regType, byte[] buf, int size, out int required);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SP_DEVINFO_DATA data, StringBuilder id, int size, out int required);
        [DllImport("setupapi.dll")]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [DllImport("cfgmgr32.dll")]
        private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, int flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Locate_DevNodeW(out uint devInst, string id, int flags);
        [DllImport("cfgmgr32.dll")]
        private static extern int CM_Reenumerate_DevNode(uint devInst, int flags);

        public static List<PnpDevice> List()
        {
            List<PnpDevice> l = new List<PnpDevice>();
            IntPtr set = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return l;
            try
            {
                for (int i = 0; ; i++)
                {
                    SP_DEVINFO_DATA d = new SP_DEVINFO_DATA();
                    d.cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                    if (!SetupDiEnumDeviceInfo(set, i, ref d)) break;
                    PnpDevice p = new PnpDevice();
                    foreach (string id in Multi(set, ref d, SPDRP_HARDWAREID)) p.Ids.Add(id.ToLowerInvariant());
                    foreach (string id in Multi(set, ref d, SPDRP_COMPATIBLEIDS)) if (!p.Ids.Contains(id.ToLowerInvariant())) p.Ids.Add(id.ToLowerInvariant());
                    List<string> name = Multi(set, ref d, SPDRP_FRIENDLYNAME);
                    if (name.Count == 0) name = Multi(set, ref d, SPDRP_DEVICEDESC);
                    p.Name = name.Count > 0 ? name[0] : (p.Ids.Count > 0 ? p.Ids[0] : "Unknown device");
                    StringBuilder inst = new StringBuilder(512);
                    int req;
                    if (SetupDiGetDeviceInstanceIdW(set, ref d, inst, inst.Capacity, out req)) p.InstanceKey = inst.ToString();
                    uint status, problem;
                    if (CM_Get_DevNode_Status(out status, out problem, d.DevInst, 0) == 0)
                    {
                        p.HasProblem = (status & DN_HAS_PROBLEM) != 0;
                        p.Problem = (int)problem;
                    }
                    l.Add(p);
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return l;
        }

        // REG_SZ or REG_MULTI_SZ property as a list.
        private static List<string> Multi(IntPtr set, ref SP_DEVINFO_DATA d, int prop)
        {
            List<string> l = new List<string>();
            byte[] buf = new byte[4096];
            int type, req;
            if (!SetupDiGetDeviceRegistryPropertyW(set, ref d, prop, out type, buf, buf.Length, out req))
            {
                if (req <= buf.Length) return l;
                buf = new byte[req];
                if (!SetupDiGetDeviceRegistryPropertyW(set, ref d, prop, out type, buf, buf.Length, out req)) return l;
            }
            foreach (string s in Encoding.Unicode.GetString(buf, 0, Math.Min(req, buf.Length)).Split('\0'))
                if (s.Trim().Length > 0) l.Add(s.Trim());
            return l;
        }

        // Asks Plug and Play to look for new devices (those behind a controller whose driver just loaded).
        public static void Rescan()
        {
            try
            {
                uint root;
                if (CM_Locate_DevNodeW(out root, null, 0) == 0) CM_Reenumerate_DevNode(root, 1 /* synchronous */);
            }
            catch (Exception) { }
        }
    }
}
