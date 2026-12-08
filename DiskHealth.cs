using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Management;
using System.Text;
using System.Windows.Forms;

namespace DriveCloner
{
    // ------------------------------------------------------------------------------------
    //  Disk health: SMART status, temperature, wear and the error counters that predict a dying drive, read with
    //  smartctl from smartmontools (https://www.smartmontools.org, GPL-2.0, the standard open-source SMART tool).
    //  When smartctl is not available, Windows' own storage health (MSFT_PhysicalDisk + its reliability counters)
    //  gives a shorter answer. Plus a read-only surface scan that reads every sector and lists the unreadable ones.
    //
    //  smartctl.exe is looked for next to DriveCloner.exe (the rescue USB builders copy it there), else the official
    //  Windows installer of a pinned version is downloaded from SourceForge, checked against its SHA-256, and only
    //  smartctl.exe + drivedb.h are unpacked from it with the installer's own silent "extract only" switches.
    // ------------------------------------------------------------------------------------

    internal enum HealthVerdict { Unknown, Good, Caution, Bad }

    internal sealed class HealthReport
    {
        public int DiskNumber;
        public string Model = "", Serial = "", Firmware = "", Kind = "";   // Kind: "NVMe SSD", "SATA SSD", "Hard disk"
        public HealthVerdict Verdict = HealthVerdict.Unknown;
        public string SmartStatus = "";       // "Passed" / "FAILED" / ""
        public int TempC = -1;
        public long PowerOnHours = -1, PowerCycles = -1;
        public int LifeLeft = -1;             // percent of rated life left (SSDs)
        public long Reallocated = -1, Pending = -1, Uncorrectable = -1, MediaErrors = -1, CrcErrors = -1;
        public List<string> Problems = new List<string>();   // plain-language reasons for Caution / Bad
        public string Source = "";            // "smartctl 7.5" / "Windows"
        public string RawText = "";           // the full tool output, for "Full report"
        public string Error = "";             // why nothing could be read

        public string VerdictText
        {
            get { return Verdict == HealthVerdict.Good ? "Good" : Verdict == HealthVerdict.Caution ? "Caution" : Verdict == HealthVerdict.Bad ? "Bad" : "Unknown"; }
        }

        public string Summary
        {
            get
            {
                if (Verdict == HealthVerdict.Unknown) return Error.Length > 0 ? Error : "The drive does not report its health.";
                if (Problems.Count == 0) return "No warning signs" + (TempC >= 0 ? ", " + TempC + " \u00B0C" : "") + ".";
                return string.Join(" ", Problems.ToArray());
            }
        }

        public void Bump(HealthVerdict v, string why)
        {
            if (v > Verdict) Verdict = v;
            if (!string.IsNullOrEmpty(why) && !Problems.Contains(why)) Problems.Add(why);
        }
    }

    internal static class SmartCtl
    {
        public const string Version = "7.5";
        private const string InstallerUrl = "https://downloads.sourceforge.net/project/smartmontools/smartmontools/7.5/smartmontools-7.5.win32-setup.exe";
        private const string InstallerSha256 = "896337fcc253220614cf8cdbd5cf2321c5aa326a37a04160a672a281e6104c70";
        private const string Exe64Sha256 = "b5db94e5082c042be44994b7a4fa8f7b5c8e713b2ab1c9a560d8f7a7995ea27d";
        private const string Exe32Sha256 = "3084b7b54252cfaa9b1e50c3b4f555d84185ba12c82ebb0ebc0443102b573d12";
        public const string ExeName = "smartctl.exe";
        public const string NoticeName = "smartctl-NOTICE.txt";

        // Screenshots / tests replace this.
        public static Func<int, HealthReport> Provider = ReadReal;

        private static string AppDir() { try { return Path.GetDirectoryName(Application.ExecutablePath) ?? "."; } catch (Exception) { return "."; } }
        private static string TempDir() { return Path.Combine(Path.GetTempPath(), @"DriveCloner\smartmontools"); }

        public static string Find()
        {
            List<string> dirs = new List<string> { AppDir(), Path.Combine(AppDir(), "tools"), Path.Combine(AppDir(), @"smartmontools\bin"), TempDir() };
            string pf = Environment.GetEnvironmentVariable("ProgramFiles");
            if (!string.IsNullOrEmpty(pf)) dirs.Add(Path.Combine(pf, @"smartmontools\bin"));
            foreach (string d in dirs)
            {
                string p = Path.Combine(d, ExeName);
                if (File.Exists(p)) return p;
            }
            return null;
        }

        // smartctl.exe, downloading it once when it is missing. Throws IOException when it can't be had.
        public static string Ensure(Job job)
        {
            string have = Find();
            if (have != null) return have;
            if (job != null) job.Log("smartctl (smartmontools " + Version + ", GPL) is not next to DriveCloner.exe - downloading it from SourceForge...");
            string tmp = TempDir();
            Directory.CreateDirectory(tmp);
            string setup = Path.Combine(Path.GetTempPath(), @"DriveCloner\smartmontools-" + Version + "-setup.exe");
            try
            {
                Ventoy.PrepareNetwork();
                Ventoy.HttpDownload(InstallerUrl, setup, job ?? new Job(), "Downloading smartmontools", null);
            }
            catch (Exception ex)
            {
                throw new IOException("smartctl (the disk health reader) is not next to DriveCloner.exe and could not be downloaded (" + ex.Message +
                    "). Connect to the internet once, or put smartctl.exe (smartmontools, bin folder) next to DriveCloner.exe.");
            }
            try
            {
                if (Ventoy.Sha256(setup, null, null) != InstallerSha256)
                    throw new IOException("The smartmontools download does not match its known checksum - not used.");
                bool x64 = Environment.Is64BitOperatingSystem;
                string dest = Path.Combine(tmp, "x");
                // The installer's documented silent mode: only smartctl + its drive database, no uninstaller, no registry.
                ProcessStartInfo psi = new ProcessStartInfo(setup, "/S /SO " + (x64 ? "x64" : "x32") + ",smartctl,drivedb /D=" + dest);
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi)) { if (!p.WaitForExit(120000)) { try { p.Kill(); } catch (Exception) { } } }
                string exe = Path.Combine(dest, @"bin\" + ExeName);
                if (!File.Exists(exe)) exe = Path.Combine(dest, @"bin32\" + ExeName);
                if (!File.Exists(exe)) throw new IOException("The smartmontools installer did not unpack smartctl.exe.");
                string sum = Ventoy.Sha256(exe, null, null);
                if (sum != Exe64Sha256 && sum != Exe32Sha256) throw new IOException("The unpacked smartctl.exe does not match its known checksum - not used.");
                string target = Path.Combine(tmp, ExeName);
                File.Copy(exe, target, true);
                string db = Path.Combine(dest, @"bin\drivedb.h");
                if (File.Exists(db)) File.Copy(db, Path.Combine(tmp, "drivedb.h"), true);
                WriteNotice(tmp);
                // Next to DriveCloner.exe too when that folder is writable, so the next rescue USB build takes it along.
                try { CopyFiles(tmp, AppDir()); } catch (Exception) { }
                try { Directory.Delete(dest, true); } catch (Exception) { }
                if (job != null) job.Log("smartctl " + Version + " is ready.");
                return Find() ?? target;
            }
            finally { try { File.Delete(setup); } catch (Exception) { } }
        }

        private static void CopyFiles(string fromDir, string toDir)
        {
            foreach (string n in new string[] { ExeName, "drivedb.h", NoticeName })
            {
                string s = Path.Combine(fromDir, n);
                if (File.Exists(s)) File.Copy(s, Path.Combine(toDir, n), true);
            }
        }

        private static void WriteNotice(string dir)
        {
            File.WriteAllText(Path.Combine(dir, NoticeName),
                "smartctl.exe and drivedb.h are from smartmontools " + Version + " (https://www.smartmontools.org), unchanged.\r\n" +
                "smartmontools is free software under the GNU General Public License, version 2.\r\n" +
                "Its source code: https://sourceforge.net/projects/smartmontools/files/smartmontools/" + Version + "/smartmontools-" + Version + ".tar.gz\r\n");
        }

        // For the rescue USB builders: puts smartctl (when it can be had) into the image's DriveCloner folder. Never fails the build.
        public static void CopyInto(Job job, string appDir)
        {
            try
            {
                string exe = Find();
                if (exe == null) exe = Ensure(job);
                string dir = Path.GetDirectoryName(exe);
                File.Copy(exe, Path.Combine(appDir, ExeName), true);
                if (File.Exists(Path.Combine(dir, "drivedb.h"))) File.Copy(Path.Combine(dir, "drivedb.h"), Path.Combine(appDir, "drivedb.h"), true);
                WriteNotice(appDir);
                if (job != null) job.Log("Added smartctl (disk health checks).");
            }
            catch (Exception ex)
            {
                if (job != null) job.Log("Disk health tool (smartctl) not added: " + ex.Message.Split('\r')[0] + " The rescue USB will use Windows' shorter health info.");
            }
        }

        // ---- reading a drive ----

        public static HealthReport Read(int disk) { return Provider(disk); }

        // Uses smartctl only when it is already here (no download, so this is quick enough to run before a copy).
        public static HealthReport ReadQuick(int disk)
        {
            if (Provider != ReadReal) return Provider(disk);
            string exe = Find();
            HealthReport r = exe != null ? FromSmartctl(exe, disk, false) : null;
            if (r == null || r.Verdict == HealthVerdict.Unknown) r = FromWindows(disk, r);
            return r;
        }

        private static HealthReport ReadReal(int disk)
        {
            string exe = null;
            string err = "";
            try { exe = Ensure(null); } catch (Exception ex) { err = ex.Message; }
            HealthReport r = exe != null ? FromSmartctl(exe, disk, true) : null;
            if (r == null || r.Verdict == HealthVerdict.Unknown) r = FromWindows(disk, r);
            if (r.Verdict == HealthVerdict.Unknown && err.Length > 0 && r.Error.Length == 0) r.Error = err;
            return r;
        }

        private static HealthReport FromSmartctl(string exe, int disk, bool withText)
        {
            HealthReport r = new HealthReport();
            r.DiskNumber = disk;
            r.Source = "smartctl " + Version;
            StringBuilder o = new StringBuilder();
            int rc;
            try { rc = Proc.Run(exe, "-x -j /dev/pd" + disk.ToString(CultureInfo.InvariantCulture), null, null, o); }
            catch (Exception ex) { r.Error = "smartctl could not run: " + ex.Message; return r; }
            string text = o.ToString();
            object root;
            try { root = MiniJson.Parse(text); }
            catch (Exception) { r.Error = "smartctl gave no readable answer (exit code " + rc + ")."; return r; }
            Fill(r, root, rc);
            // A readable text copy for "Full report" (a second, quick run without JSON).
            if (withText) try { StringBuilder t = new StringBuilder(); Proc.Run(exe, "-x /dev/pd" + disk.ToString(CultureInfo.InvariantCulture), null, null, t); r.RawText = t.ToString(); }
            catch (Exception) { r.RawText = text; }
            return r;
        }

        // Everything the verdict needs, from smartctl's JSON. Thresholds follow the common practice of tools such as
        // CrystalDiskInfo: any reallocated / pending / uncorrectable sector is "Caution"; a failed SMART check, a NVMe
        // critical warning or spare below its threshold is "Bad".
        internal static void Fill(HealthReport r, object root, int rc)
        {
            r.Model = MiniJson.Str(root, "model_name");
            r.Serial = MiniJson.Str(root, "serial_number");
            r.Firmware = MiniJson.Str(root, "firmware_version");
            string proto = MiniJson.Str(root, "device.protocol");
            long rot = MiniJson.Num(root, "rotation_rate");
            r.Kind = proto == "NVMe" ? "NVMe SSD" : rot == 0 ? "SSD" : rot > 0 ? "Hard disk (" + rot + " rpm)" : proto;
            if ((rc & 2) != 0 && r.Model.Length == 0)
            {
                r.Error = "This drive does not answer SMART questions (common for USB adapters and some RAID controllers).";
                return;
            }
            object passed = MiniJson.Get(root, "smart_status.passed");
            if (passed is bool)
            {
                r.SmartStatus = (bool)passed ? "Passed" : "FAILED";
                if (!(bool)passed) r.Bump(HealthVerdict.Bad, "The drive's own self-assessment says it is FAILING.");
                else if (r.Verdict == HealthVerdict.Unknown) r.Verdict = HealthVerdict.Good;
            }
            if ((rc & 8) != 0) r.Bump(HealthVerdict.Bad, "The drive's own self-assessment says it is FAILING.");
            if ((rc & 16) != 0) r.Bump(HealthVerdict.Caution, "A health value was below its limit in the past.");

            long t = MiniJson.Num(root, "temperature.current");
            if (t > 0 && t < 150) r.TempC = (int)t;
            r.PowerOnHours = MiniJson.Num(root, "power_on_time.hours");
            r.PowerCycles = MiniJson.Num(root, "power_cycle_count");

            object nvme = MiniJson.Get(root, "nvme_smart_health_information_log");
            if (nvme != null)
            {
                long crit = MiniJson.Num(nvme, "critical_warning");
                long spare = MiniJson.Num(nvme, "available_spare"), thr = MiniJson.Num(nvme, "available_spare_threshold");
                long used = MiniJson.Num(nvme, "percentage_used");
                r.MediaErrors = MiniJson.Num(nvme, "media_errors");
                if (used >= 0) r.LifeLeft = (int)Math.Max(0, 100 - used);
                if (crit > 0)
                {
                    if ((crit & 0x2) != 0 && (crit & ~0x2) == 0) r.Bump(HealthVerdict.Caution, "The drive reports it is running too hot.");
                    else r.Bump(HealthVerdict.Bad, "The drive reports a critical warning (spare space, reliability or read-only mode).");
                }
                if (spare >= 0 && thr > 0 && spare <= thr) r.Bump(HealthVerdict.Bad, "Its spare space is used up (" + spare + "% left).");
                if (used >= 100) r.Bump(HealthVerdict.Caution, "It has used up its rated write life.");
                else if (used >= 90) r.Bump(HealthVerdict.Caution, "It is near the end of its rated write life (" + used + "% used).");
                if (r.MediaErrors > 0) r.Bump(HealthVerdict.Caution, r.MediaErrors + " media error(s) - parts of it could not be read correctly.");
            }

            IList table = MiniJson.Get(root, "ata_smart_attributes.table") as IList;
            if (table != null)
                foreach (object a in table)
                {
                    long id = MiniJson.Num(a, "id"), raw = MiniJson.Num(a, "raw.value"), val = MiniJson.Num(a, "value");
                    string failed = MiniJson.Str(a, "when_failed");
                    if (failed == "now") r.Bump(HealthVerdict.Bad, "\"" + MiniJson.Str(a, "name").Replace('_', ' ') + "\" is below the maker's failure limit.");
                    switch (id)
                    {
                        case 5: r.Reallocated = raw & 0xFFFFFFFF; break;
                        case 197: r.Pending = raw & 0xFFFFFFFF; break;
                        case 198: r.Uncorrectable = raw & 0xFFFFFFFF; break;
                        case 187: if (r.Uncorrectable < 0) r.Uncorrectable = raw & 0xFFFFFFFF; break;
                        case 199: r.CrcErrors = raw & 0xFFFFFFFF; break;
                        case 169: case 177: case 202: case 231: case 233:
                            // "life left" style attributes: the normalized value counts down from 100
                            if (r.LifeLeft < 0 && val > 0 && val <= 100 && r.Kind.IndexOf("SSD", StringComparison.Ordinal) >= 0) r.LifeLeft = (int)val;
                            break;
                    }
                }
            if (r.Reallocated > 0) r.Bump(HealthVerdict.Caution, r.Reallocated + " reallocated sector(s) - the drive has already replaced worn-out spots.");
            if (r.Pending > 0) r.Bump(HealthVerdict.Caution, r.Pending + " sector(s) waiting to be reallocated - they may be unreadable now.");
            if (r.Uncorrectable > 0) r.Bump(HealthVerdict.Caution, r.Uncorrectable + " uncorrectable error(s).");
            if (r.LifeLeft >= 0 && r.LifeLeft <= 10 && nvme == null) r.Bump(HealthVerdict.Caution, "Only " + r.LifeLeft + "% of its rated life is left.");
            bool hdd = r.Kind.StartsWith("Hard", StringComparison.Ordinal);
            if (r.TempC >= (hdd ? 55 : 70)) r.Bump(HealthVerdict.Caution, "It is hot (" + r.TempC + " \u00B0C).");
            if (r.Verdict == HealthVerdict.Unknown && (r.TempC >= 0 || r.PowerOnHours >= 0)) r.Verdict = HealthVerdict.Good;
            if (r.Verdict == HealthVerdict.Unknown) r.Error = "This drive does not answer SMART questions (common for USB adapters and some RAID controllers).";
        }

        // Windows' own view: HealthStatus plus the reliability counters, through the Storage WMI provider.
        private static HealthReport FromWindows(int disk, HealthReport prior)
        {
            HealthReport r = new HealthReport();
            r.DiskNumber = disk;
            r.Source = "Windows";
            if (prior != null) { r.Model = prior.Model; r.Serial = prior.Serial; r.Kind = prior.Kind; r.RawText = prior.RawText; }
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage",
                           "SELECT * FROM MSFT_PhysicalDisk WHERE DeviceId = '" + disk.ToString(CultureInfo.InvariantCulture) + "'"))
                    foreach (ManagementObject mo in s.Get())
                    {
                        if (r.Model.Length == 0) r.Model = (mo["FriendlyName"] as string ?? "").Trim();
                        if (r.Serial.Length == 0) r.Serial = (mo["SerialNumber"] as string ?? "").Trim();
                        int media = 0, health = -1;
                        try { media = Convert.ToInt32(mo["MediaType"], CultureInfo.InvariantCulture); } catch (Exception) { }
                        try { health = Convert.ToInt32(mo["HealthStatus"], CultureInfo.InvariantCulture); } catch (Exception) { }
                        if (r.Kind.Length == 0) r.Kind = media == 4 ? "SSD" : media == 3 ? "Hard disk" : "";
                        if (health == 0) r.Verdict = HealthVerdict.Good;
                        else if (health == 1) r.Bump(HealthVerdict.Caution, "Windows rates this drive's health as Warning.");
                        else if (health == 2) r.Bump(HealthVerdict.Bad, "Windows rates this drive as Unhealthy.");
                        try
                        {
                            ManagementBaseObject o = mo.InvokeMethod("GetStorageReliabilityCounter", null, null);
                            ManagementBaseObject c = o == null ? null : o["StorageReliabilityCounter"] as ManagementBaseObject;
                            if (c != null)
                            {
                                long v;
                                if (TryNum(c, "Temperature", out v) && v > 0 && v < 150) r.TempC = (int)v;
                                if (TryNum(c, "PowerOnHours", out v)) r.PowerOnHours = v;
                                if (TryNum(c, "Wear", out v) && v >= 0 && v <= 100) r.LifeLeft = (int)(100 - v);
                                if (TryNum(c, "ReadErrorsUncorrected", out v)) { r.Uncorrectable = v; if (v > 0) r.Bump(HealthVerdict.Caution, v + " uncorrectable read error(s)."); }
                            }
                        }
                        catch (Exception) { }
                    }
            }
            catch (Exception) { }
            if (r.Verdict == HealthVerdict.Unknown && prior != null) r.Error = prior.Error;
            if (r.Verdict == HealthVerdict.Unknown && r.Error.Length == 0) r.Error = "This drive does not report its health.";
            return r;
        }

        private static bool TryNum(ManagementBaseObject o, string name, out long v)
        {
            v = -1;
            try { object x = o[name]; if (x == null) return false; v = Convert.ToInt64(x, CultureInfo.InvariantCulture); return true; }
            catch (Exception) { return false; }
        }
    }

    // A small JSON reader (the app has no JSON library and must stay .NET 4 / in-box csc). Objects become
    // Dictionary<string, object>, arrays List<object>, numbers double, plus string / bool / null.
    internal static class MiniJson
    {
        public static object Parse(string s)
        {
            int i = s.IndexOf('{');
            if (i < 0) throw new FormatException("no JSON object");
            object v = Value(s, ref i);
            return v;
        }

        private static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

        private static object Value(string s, ref int i)
        {
            Ws(s, ref i);
            if (i >= s.Length) throw new FormatException("end of text");
            char c = s[i];
            if (c == '{')
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                i++; Ws(s, ref i);
                if (s[i] == '}') { i++; return d; }
                while (true)
                {
                    Ws(s, ref i);
                    string k = Str(s, ref i);
                    Ws(s, ref i);
                    if (s[i] != ':') throw new FormatException("':' expected");
                    i++;
                    d[k] = Value(s, ref i);
                    Ws(s, ref i);
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == '}') { i++; return d; }
                    throw new FormatException("',' or '}' expected");
                }
            }
            if (c == '[')
            {
                List<object> l = new List<object>();
                i++; Ws(s, ref i);
                if (s[i] == ']') { i++; return l; }
                while (true)
                {
                    l.Add(Value(s, ref i));
                    Ws(s, ref i);
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == ']') { i++; return l; }
                    throw new FormatException("',' or ']' expected");
                }
            }
            if (c == '"') return Str(s, ref i);
            if (string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
            if (string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
            if (string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
            int st = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            if (i == st) throw new FormatException("unexpected '" + c + "'");
            return double.Parse(s.Substring(st, i - st), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        private static string Str(string s, ref int i)
        {
            if (s[i] != '"') throw new FormatException("string expected");
            i++;
            StringBuilder sb = new StringBuilder();
            while (s[i] != '"')
            {
                char c = s[i++];
                if (c != '\\') { sb.Append(c); continue; }
                char e = s[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u': sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture)); i += 4; break;
                    default: sb.Append(e); break;
                }
            }
            i++;
            return sb.ToString();
        }

        // "a.b.c" path through nested objects; null when any step is missing.
        public static object Get(object root, string path)
        {
            object cur = root;
            foreach (string part in path.Split('.'))
            {
                Dictionary<string, object> d = cur as Dictionary<string, object>;
                if (d == null || !d.TryGetValue(part, out cur)) return null;
            }
            return cur;
        }

        public static string Str(object root, string path) { object v = Get(root, path); return v == null ? "" : Convert.ToString(v, CultureInfo.InvariantCulture).Trim(); }

        public static long Num(object root, string path)
        {
            object v = Get(root, path);
            if (v is double) return (long)(double)v;
            return -1;
        }
    }

    // ---- read-only surface scan --------------------------------------------------------------------------------

    internal static class SurfaceScan
    {
        private const int Chunk = 4 * 1024 * 1024;

        // Reads every sector of the disk (nothing is written). Unreadable areas are narrowed down to the sector and
        // listed; reads much slower than the drive's normal pace are counted as "slow areas" (weak spots).
        public static void Run(Job job, DiskInfo disk)
        {
            int sector = disk.SectorSize > 0 ? disk.SectorSize : 512;
            List<long> bad = new List<long>();
            int slow = 0;
            using (DeviceIO dev = new DeviceIO(disk.Number, false))
            {
                long length = dev.Length - dev.Length % sector;
                job.Begin("Reading every sector of disk " + disk.Number + " (nothing is written)", length);
                byte[] buf = new byte[Chunk];
                Stopwatch sw = new Stopwatch();
                double typical = 0;   // running median-ish estimate of ms per chunk
                long pos = 0;
                while (pos < length)
                {
                    job.ThrowIfCancelled();
                    int n = (int)Math.Min((long)Chunk, length - pos);
                    sw.Reset(); sw.Start();
                    bool ok;
                    try { ok = dev.Read(pos, buf, n) == n; }
                    catch (DeviceGoneException) { throw; }
                    catch (IOException) { ok = false; }
                    sw.Stop();
                    if (!ok) Narrow(job, dev, pos, n, sector, bad);
                    else
                    {
                        double ms = sw.Elapsed.TotalMilliseconds;
                        if (typical <= 0) typical = ms;
                        else if (ms > Math.Max(500, typical * 8)) { slow++; if (slow <= 20) job.Log("Slow read at " + Util.Size(pos) + " (" + (int)ms + " ms) - a weak spot."); }
                        else typical = typical * 0.95 + ms * 0.05;
                    }
                    job.Add(n);
                    pos += n;
                }
            }
            job.Note("Unreadable sectors", bad.Count.ToString(CultureInfo.InvariantCulture));
            job.Note("Slow areas", slow.ToString(CultureInfo.InvariantCulture));
            if (bad.Count == 0)
                job.Summary = "Surface scan of disk " + disk.Number + ": every sector could be read" +
                              (slow > 0 ? ", but " + slow + " area(s) were very slow to read - a sign of weak spots. Copy what matters soon." : ". No bad sectors.");
            else
            {
                job.SummaryIsWarning = true;
                job.Summary = "Surface scan of disk " + disk.Number + ": " + bad.Count + " unreadable sector(s)" + (slow > 0 ? " and " + slow + " slow area(s)" : "") +
                              ". This drive is failing: copy it once, now, onto a healthy drive (Copy drive to drive with \"Keep going if the source has " +
                              "unreadable sectors\" ticked), and don't keep using it. The first ones are listed in the log.";
            }
        }

        // A chunk failed: retry it in 64 KB pieces, then the failing pieces sector by sector.
        private static void Narrow(Job job, DeviceIO dev, long start, int count, int sector, List<long> bad)
        {
            const int Piece = 64 * 1024;
            byte[] pbuf = new byte[Piece];
            for (long p = start; p < start + count; p += Piece)
            {
                job.ThrowIfCancelled();
                int pn = (int)Math.Min((long)Piece, start + count - p);
                if (TryRead(dev, p, pbuf, pn)) continue;
                byte[] sbuf = new byte[sector];
                for (long s = p; s < p + pn; s += sector)
                {
                    if (TryRead(dev, s, sbuf, sector)) continue;
                    bad.Add(s / sector);
                    if (bad.Count <= 50) job.Log("Unreadable sector " + (s / sector).ToString(CultureInfo.InvariantCulture) + " (at " + Util.Size(s) + ").");
                    else if (bad.Count == 51) job.Log("(more unreadable sectors - only the first 50 are listed)");
                }
            }
        }

        private static bool TryRead(DeviceIO dev, long pos, byte[] buf, int n)
        {
            try { return dev.Read(pos, buf, n) == n; }
            catch (DeviceGoneException) { throw; }
            catch (IOException) { return false; }
        }
    }
}
