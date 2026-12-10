// "Fix a bad update": find out why a Windows that is not running broke, and undo what broke it.
// Reads, without starting that Windows: its installed updates (Component Based Servicing in the SOFTWARE hive), the
// drivers that were added to it (Windows\INF\oem*.inf), updates left half-installed (pending.xml), its crash dumps
// (Windows\Minidump) and the important events of its System and Setup logs. From these it suggests a likely cause.
// Fixes: remove an update or driver package (DISM /Image), roll back unfinished updates, clear Windows Update's
// download folder, pause updates, turn off a driver. The window is UpdateFixForm.cs.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace DriveCloner
{
    internal sealed class InstalledUpdate
    {
        public string Id = "", Title = "", Kb = "", Kind = "", Build = "";
        public DateTime? Installed;
        public int State;
        public bool Permanent { get { return State == 0x80; } }
        public string StateText
        {
            get
            {
                switch (State)
                {
                    case 0x70: return "Installed";
                    case 0x80: return "Permanent";
                    case 0x60: return "Waiting for restart";
                    case 0x65: return "Partly installed";
                    case 0x05: return "Being removed";
                    default: return "State " + State.ToString("X", CultureInfo.InvariantCulture);
                }
            }
        }
    }

    internal sealed class AddedDriver
    {
        public string Inf = "", Original = "", Class = "", Provider = "", Version = "", Path = "";
        public DateTime? Added, Dated;
        public string Title
        {
            get
            {
                if (Provider.Length == 0) return Original;
                string c = ClassText;
                return Provider + " " + (c != Class ? c.ToLowerInvariant() : c) + " driver";   // "NVIDIA graphics driver", "Microsoft RDMA driver"
            }
        }
        public string ClassText { get { return UpdateFix.ClassName(Class); } }
    }

    internal sealed class PendingInfo
    {
        public bool PendingXml, RebootPending;
        public int PackagesPending;
        public bool Any { get { return PendingXml || RebootPending || PackagesPending > 0; } }
    }

    internal sealed class CrashDump
    {
        public string Path = "", Culprit = "", CulpritCompany = "";
        public DateTime Time;
        public long Size;
        public uint Code;
        public ulong[] Params = new ulong[4];
        public bool Readable;
        public int ModuleCount;          // drivers listed in the dump (0: not a small dump, or not understood)
        public string ModuleSample = "";
        public string CodeText { get { return "0x" + Code.ToString("X8", CultureInfo.InvariantCulture); } }
        public string Name { get { return UpdateFix.BugCheckName(Code); } }
        public string Meaning { get { return UpdateFix.BugCheckMeaning(Code); } }
        public bool CulpritIsMicrosoft { get { return CulpritCompany.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0; } }
        // A driver from another company: the one worth turning off or updating.
        public bool CulpritIsThirdParty { get { return Culprit.Length > 0 && CulpritCompany.Length > 0 && !CulpritIsMicrosoft; } }
    }

    // One line of "What happened".
    internal sealed class TimelineItem
    {
        public DateTime Time;
        public string Kind = "";      // crash, shutdown, update, updatefail, driver, service, disk
        public string Text = "", Detail = "";
        public int Severity;          // 0 info, 1 warning, 2 problem
        public object Item;           // InstalledUpdate / AddedDriver / CrashDump
        public bool IsProblem { get { return Severity == 2; } }
    }

    internal sealed class FixSuggestion
    {
        public string Title = "", Text = "", Action = "", Button = "";   // Action: revert, removeupdate, removedriver, disabledriver, none
        public object Item;
        public string Target = "";                                       // driver file for disabledriver
        public bool Problem = true;
    }

    internal sealed class FixScan
    {
        public string Root = "", Product = "Windows";
        public List<InstalledUpdate> Updates = new List<InstalledUpdate>();
        public List<AddedDriver> Drivers = new List<AddedDriver>();
        public PendingInfo Pending = new PendingInfo();
        public List<CrashDump> Crashes = new List<CrashDump>();
        public List<TimelineItem> Events = new List<TimelineItem>();
        public string EventsNote = "";
        public DateTime? PausedUntil;
        public List<TimelineItem> Timeline = new List<TimelineItem>();
        public List<FixSuggestion> Suggestions = new List<FixSuggestion>();
        public DateTime Now = DateTime.Now;
    }

    internal static class UpdateFix
    {
        public const string Cbs = @"Microsoft\Windows\CurrentVersion\Component Based Servicing";
        public const string UxSettings = @"Microsoft\WindowsUpdate\UX\Settings";
        public const int Days = 30;

        // "C:\" stays, "D:\Images\Win\" loses its last backslash: a root to Path.Combine onto.
        private static string R(string root) { return root.EndsWith(":\\") ? root : root.TrimEnd('\\'); }

        // Previews and tests: events instead of reading .evtx files.
        internal static Func<string, List<TimelineItem>> FakeEvents;

        // ---- everything at once ------------------------------------------------------------------------------------

        public static FixScan Scan(string root, RegStore store, Action<string> status)
        {
            FixScan s = new FixScan();
            s.Root = root.EndsWith("\\") ? root : root + "\\";
            using (OfflineWindows w = OfflineWindows.Open(s.Root, store))
            {
                s.Product = w.ProductName + (w.DisplayVersion.Length > 0 ? " " + w.DisplayVersion : "");
                if (status != null) status("Reading the installed updates...");
                s.Updates = ListUpdates(w);
                s.Pending = Pending(w);
                s.PausedUntil = PausedUntil(w);
                if (status != null) status("Reading the added drivers...");
                s.Drivers = ListDrivers(w);
                if (status != null) status("Reading crash dumps...");
                s.Crashes = ListCrashes(w);
            }
            if (status != null) status("Reading the event logs...");
            string note;
            s.Events = ReadEvents(s.Root, out note);
            s.EventsNote = note;
            Name(s);
            BuildTimeline(s);
            Diagnose(s);
            return s;
        }

        // ---- updates -----------------------------------------------------------------------------------------------

        public static List<InstalledUpdate> ListUpdates(OfflineWindows w)
        {
            List<InstalledUpdate> l = new List<InstalledUpdate>();
            HiveInfo sw = w.Hive(HiveKind.Software);
            string root = Cbs + @"\Packages";
            if (sw == null || !w.KeyExists(sw, root)) return l;
            foreach (string id in w.SubKeys(sw, root))
            {
                if (!id.StartsWith("Package_for_", StringComparison.OrdinalIgnoreCase)) continue;
                string p = root + "\\" + id;
                if (w.Dword(sw, p, "Visibility") != 1) continue;
                uint state = w.Dword(sw, p, "CurrentState") ?? 0;
                if (state != 0x70 && state != 0x80 && state != 0x60 && state != 0x65 && state != 0x05) continue;
                InstalledUpdate u = new InstalledUpdate { Id = id, State = (int)state };
                uint? hi = w.Dword(sw, p, "InstallTimeHigh"), lo = w.Dword(sw, p, "InstallTimeLow");
                if (hi != null && lo != null)
                {
                    long ft = ((long)hi.Value << 32) | lo.Value;
                    try { if (ft > 0) u.Installed = DateTime.FromFileTimeUtc(ft).ToLocalTime(); } catch (Exception) { }
                }
                Describe(u, (w.String(sw, p, "InstallName") ?? "") + " " + (w.String(sw, p, "InstallLocation") ?? ""));
                l.Add(u);
            }
            l.Sort(delegate(InstalledUpdate a, InstalledUpdate b) { return Nullable.Compare(b.Installed, a.Installed); });
            return l;
        }

        // A name a person knows, from "Package_for_RollupFix~31bf3856ad364e35~amd64~~26100.2033.1.10".
        public static void Describe(InstalledUpdate u, string hints)
        {
            string[] parts = u.Id.Split('~');
            string name = parts[0].Substring("Package_for_".Length);
            string ver = parts.Length > 4 ? parts[4] : "";
            string[] v = ver.Split('.');
            u.Build = v.Length >= 2 ? v[0] + "." + v[1] : ver;
            Match kb = Regex.Match(name + " " + hints, @"KB(\d{6,8})", RegexOptions.IgnoreCase);
            if (kb.Success) u.Kb = "KB" + kb.Groups[1].Value;
            if (name.StartsWith("RollupFix", StringComparison.OrdinalIgnoreCase)) { u.Kind = "Cumulative update"; u.Title = "Cumulative update for Windows" + (u.Build.Length > 0 ? " (build " + u.Build + ")" : ""); }
            else if (name.StartsWith("ServicingStack", StringComparison.OrdinalIgnoreCase)) { u.Kind = "Servicing stack"; u.Title = "Servicing stack update" + (u.Build.Length > 0 ? " (" + u.Build + ")" : ""); }
            else if (name.StartsWith("DotNetRollup", StringComparison.OrdinalIgnoreCase)) { u.Kind = ".NET Framework"; u.Title = ".NET Framework cumulative update"; }
            else if (name.StartsWith("KB", StringComparison.OrdinalIgnoreCase)) { u.Kind = "Update"; u.Title = "Update"; }
            else { u.Kind = "Windows component"; u.Title = "Windows component update (" + name + ")"; }
            if (u.Kb.Length > 0 && u.Title == "Update") u.Title = "Update " + u.Kb;
        }

        // Titles Windows Update logged ("2026-11 Cumulative Update for Windows 11 Version 24H2 ... (KB5070000)").
        private static void Name(FixScan s)
        {
            Dictionary<string, string> titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (TimelineItem e in s.Events)
            {
                if (e.Kind != "update") continue;
                Match kb = Regex.Match(e.Detail, @"KB\d{6,8}", RegexOptions.IgnoreCase);
                if (kb.Success) titles[kb.Value] = e.Detail;
            }
            foreach (InstalledUpdate u in s.Updates)
            {
                string t;
                if (u.Kb.Length > 0 && titles.TryGetValue(u.Kb, out t)) u.Title = t;
            }
        }

        public static PendingInfo Pending(OfflineWindows w)
        {
            PendingInfo p = new PendingInfo();
            p.PendingXml = File.Exists(Path.Combine(R(w.Root), "Windows", "WinSxS", "pending.xml"));
            HiveInfo sw = w.Hive(HiveKind.Software);
            if (sw != null)
            {
                p.RebootPending = w.KeyExists(sw, Cbs + @"\RebootPending");
                if (w.KeyExists(sw, Cbs + @"\PackagesPending")) p.PackagesPending = w.SubKeys(sw, Cbs + @"\PackagesPending").Count;
            }
            return p;
        }

        public static DateTime? PausedUntil(OfflineWindows w)
        {
            HiveInfo sw = w.Hive(HiveKind.Software);
            if (sw == null) return null;
            string s = w.String(sw, UxSettings, "PauseUpdatesExpiryTime");
            DateTime t;
            if (s != null && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t))
            {
                DateTime local = t.ToLocalTime();
                return local > DateTime.Now ? (DateTime?)local : null;
            }
            return null;
        }

        // Pause Windows Update (what Settings > Windows Update > Pause does), so a removed update does not come
        // straight back. days = 0 resumes.
        public static void PauseUpdates(OfflineWindows w, int days)
        {
            HiveInfo sw = w.Hive(HiveKind.Software);
            DateTime now = DateTime.UtcNow;
            string start = now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            string end = now.AddDays(days).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            string[] names = { "PauseUpdatesStartTime", "PauseUpdatesExpiryTime", "PauseFeatureUpdatesStartTime", "PauseFeatureUpdatesEndTime", "PauseQualityUpdatesStartTime", "PauseQualityUpdatesEndTime" };
            w.Batch(days > 0 ? "Pause Windows Update for " + days + " days" : "Resume Windows Update", w.ShortPath(sw, UxSettings), delegate
            {
                if (days <= 0) { foreach (string n in names) w.DeleteValue(sw, UxSettings, n); return; }
                w.CreateKey(sw, UxSettings);
                foreach (string n in names) w.Set(sw, UxSettings, RegVal.Str(n, n.Contains("Start") ? start : end));
            });
        }

        // ---- drivers -----------------------------------------------------------------------------------------------

        public static List<AddedDriver> ListDrivers(OfflineWindows w)
        {
            List<AddedDriver> l = new List<AddedDriver>();
            string dir = Path.Combine(R(w.Root), "Windows", "INF");
            string[] files;
            try { files = Directory.GetFiles(dir, "oem*.inf"); } catch (Exception) { return l; }
            HiveInfo sys = w.Hive(HiveKind.System);
            foreach (string f in files)
            {
                AddedDriver d = new AddedDriver { Inf = Path.GetFileName(f).ToLowerInvariant(), Path = f };
                try { d.Added = File.GetCreationTime(f); } catch (Exception) { }
                ReadInf(f, d);
                try
                {
                    RegVal v = sys == null ? null : w.Store.Get(w.Key(sys, @"DriverDatabase\DriverInfFiles\" + d.Inf), "");
                    string[] pk = v == null ? null : (v.Type == RegVal.MULTI_SZ ? v.AsMulti() : new[] { v.AsString() });
                    if (pk != null && pk.Length > 0 && pk[0].Length > 0)
                    {
                        string n = pk[pk.Length - 1];
                        int i = n.IndexOf(".inf_", StringComparison.OrdinalIgnoreCase);
                        d.Original = i > 0 ? n.Substring(0, i + 4) : n;
                    }
                }
                catch (Exception) { }
                if (d.Original.Length == 0) d.Original = d.Inf;
                l.Add(d);
            }
            l.Sort(delegate(AddedDriver a, AddedDriver b) { return Nullable.Compare(b.Added, a.Added); });
            return l;
        }

        // [Version] Class, Provider, DriverVer, with %strings% resolved.
        public static void ReadInf(string file, AddedDriver d)
        {
            string text;
            try
            {
                using (StreamReader r = new StreamReader(file, Encoding.Default, true)) text = r.ReadToEnd();
            }
            catch (Exception) { return; }
            ParseInf(text, d);
        }

        public static void ParseInf(string text, AddedDriver d)
        {
            Dictionary<string, string> version = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> strings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> cur = null;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                int sc = line.IndexOf(';');
                if (sc >= 0 && line.IndexOf('"') < 0) line = line.Substring(0, sc).Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    string sec = line.Substring(1, line.Length - 2).Trim();
                    cur = sec.Equals("Version", StringComparison.OrdinalIgnoreCase) ? version
                        : sec.Equals("Strings", StringComparison.OrdinalIgnoreCase) ? strings : null;
                    continue;
                }
                if (cur == null) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                if (cur == strings) { int c2 = v.IndexOf(';'); if (c2 >= 0 && v.StartsWith("\"") && v.IndexOf('"', 1) < c2) v = v.Substring(0, c2).Trim(); }
                if (!cur.ContainsKey(k)) cur[k] = v.Trim('"');
            }
            Func<string, string> res = delegate(string s)
            {
                if (s == null) return "";
                return Regex.Replace(s, "%([^%]+)%", delegate(Match m) { string r; return strings.TryGetValue(m.Groups[1].Value, out r) ? r.Trim('"') : m.Value; });
            };
            string val;
            if (version.TryGetValue("Class", out val)) d.Class = res(val);
            if (version.TryGetValue("Provider", out val)) d.Provider = res(val);
            if (version.TryGetValue("DriverVer", out val))
            {
                string[] p = res(val).Split(',');
                DateTime t;
                if (p.Length > 0 && DateTime.TryParseExact(p[0].Trim(), new[] { "MM/dd/yyyy", "M/d/yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) d.Dated = t;
                if (p.Length > 1) d.Version = p[1].Trim();
            }
        }

        public static string ClassName(string cls)
        {
            switch ((cls ?? "").ToLowerInvariant())
            {
                case "display": return "Graphics";
                case "net": return "Network";
                case "media": return "Sound";
                case "hdc": case "scsiadapter": return "Storage";
                case "system": return "System";
                case "usb": return "USB";
                case "bluetooth": return "Bluetooth";
                case "hidclass": return "Input";
                case "keyboard": return "Keyboard";
                case "mouse": return "Mouse";
                case "printer": return "Printer";
                case "image": case "camera": return "Camera";
                case "biometric": return "Fingerprint";
                case "softwarecomponent": return "Software component";
                case "extension": return "Extension";
                case "firmware": return "Firmware";
                case "monitor": return "Monitor";
                case "sensor": return "Sensor";
                case "": return "Other";
                default: return cls;
            }
        }

        // ---- crash dumps -------------------------------------------------------------------------------------------

        public static List<CrashDump> ListCrashes(OfflineWindows w)
        {
            List<CrashDump> l = new List<CrashDump>();
            List<string> files = new List<string>();
            try { files.AddRange(Directory.GetFiles(Path.Combine(R(w.Root), "Windows", "Minidump"), "*.dmp")); } catch (Exception) { }
            string full = Path.Combine(R(w.Root), "Windows", "MEMORY.DMP");
            if (File.Exists(full)) files.Add(full);
            foreach (string f in files)
            {
                CrashDump d = ReadDump(f, delegate(string module) { return DriverCompany(w, module); });
                if (d != null) l.Add(d);
            }
            l.Sort(delegate(CrashDump a, CrashDump b) { return b.Time.CompareTo(a.Time); });
            return l;
        }

        private static string DriverCompany(OfflineWindows w, string module)
        {
            foreach (string sub in new[] { Path.Combine("Windows", "System32", "drivers"), Path.Combine("Windows", "System32") })
            {
                string f = Path.Combine(R(w.Root), sub, module);
                if (File.Exists(f)) return OfflineServices.CompanyOf(f);
            }
            return "";
        }

        public static CrashDump ReadDump(string path, Func<string, string> companyOf)
        {
            CrashDump d = new CrashDump { Path = path };
            try
            {
                FileInfo fi = new FileInfo(path);
                d.Time = fi.LastWriteTime; d.Size = fi.Length;
                // A minidump is small enough to read whole; of a full MEMORY.DMP only the header.
                int want = (int)Math.Min(fi.Length, fi.Length <= 64L << 20 ? fi.Length : 0x2000);
                byte[] b = new byte[want];
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    int got = 0;
                    while (got < want) { int n = fs.Read(b, got, want - got); if (n <= 0) break; got += n; }
                }
                ParseDump(b, d, companyOf);
            }
            catch (Exception) { }
            return d;
        }

        // DUMP_HEADER64 ("PAGE" "DU64"): BugCheckCode at 0x38, its four parameters at 0x40. 32-bit ("PAGEDUMP"):
        // code at 0x20, parameters at 0x24. A small dump then holds a TRIAGE_DUMP right after the header (0x2000 /
        // 0x1000) with the loaded driver list and the crashing thread's stack, which give the driver to blame.
        public static void ParseDump(byte[] b, CrashDump d, Func<string, string> companyOf)
        {
            if (b.Length < 0x60 || Encoding.ASCII.GetString(b, 0, 4) != "PAGE") return;
            string kind = Encoding.ASCII.GetString(b, 4, 4);
            bool x64 = kind == "DU64";
            if (!x64 && kind != "DUMP") return;
            if (x64)
            {
                d.Code = BitConverter.ToUInt32(b, 0x38);
                for (int i = 0; i < 4; i++) d.Params[i] = BitConverter.ToUInt64(b, 0x40 + 8 * i);
            }
            else
            {
                d.Code = BitConverter.ToUInt32(b, 0x20);
                for (int i = 0; i < 4; i++) d.Params[i] = BitConverter.ToUInt32(b, 0x24 + 4 * i);
            }
            d.Readable = true;
            // Started by a person (keyboard, tool, power button held): no driver is to blame.
            uint plain = d.Code & 0x0FFFFFFF;
            if (plain == 0xE2 || plain == 0x1C8 || plain == 0xDEADDEAD) { try { FindCulprit(b, d, x64, companyOf); } catch (Exception) { } d.Culprit = ""; d.CulpritCompany = ""; return; }
            try { FindCulprit(b, d, x64, companyOf); } catch (Exception) { }
        }

        private sealed class DumpModule { public string Name; public ulong Base, Size; }

        private static void FindCulprit(byte[] b, CrashDump d, bool x64, Func<string, string> companyOf)
        {
            int t = x64 ? 0x2000 : 0x1000;
            if (b.Length < t + 0x60) return;
            uint sizeOfDump = U32(b, t + 4);
            if (sizeOfDump == 0 || sizeOfDump > b.Length + 0x1000) return;   // not a small (triage) dump
            int stackOff = (int)U32(b, t + 40), stackSize = (int)U32(b, t + 44);
            int listOff = (int)U32(b, t + 48), count = (int)U32(b, t + 52);
            int poolOff = (int)U32(b, t + 56), poolSize = (int)U32(b, t + 60);
            if (count <= 0 || count > 2000 || listOff <= 0 || listOff >= b.Length || poolOff <= 0 || poolOff + poolSize > b.Length) return;
            int ptr = x64 ? 8 : 4;

            // The entry size differs between Windows versions: find the stride at which every entry starts with the
            // offset of a driver name in the string pool.
            int stride = 0;
            for (int s = 0x20; s <= 0x200 && stride == 0; s += 4)
            {
                if (listOff + s * count > b.Length) break;
                bool ok = true;
                for (int i = 0; i < count && ok; i++) ok = DumpString(b, (int)U32(b, listOff + i * s), poolOff, poolSize) != null;
                if (ok) stride = s;
            }
            if (stride == 0) return;
            // DllBase, EntryPoint, SizeOfImage follow each other in the loader entry: find where.
            int field = -1;
            for (int f = 4; f + 2 * ptr + 4 <= stride && field < 0; f += 4)
            {
                int good = 0;
                for (int i = 0; i < count; i++)
                {
                    int e = listOff + i * stride + f;
                    ulong bas = x64 ? BitConverter.ToUInt64(b, e) : U32(b, e);
                    ulong ep = x64 ? BitConverter.ToUInt64(b, e + ptr) : U32(b, e + ptr);
                    uint size = U32(b, e + 2 * ptr);
                    bool kernel = x64 ? (bas >> 48) == 0xFFFF : bas >= 0x80000000UL;
                    if (kernel && size > 0x1000 && size < 0x10000000 && (bas & 0xFFF) == 0 && ep >= bas && ep < bas + size) good++;
                }
                if (good >= Math.Max(1, count * 8 / 10)) field = f;
            }
            if (field < 0) return;
            List<DumpModule> mods = new List<DumpModule>();
            for (int i = 0; i < count; i++)
            {
                int e = listOff + i * stride;
                mods.Add(new DumpModule
                {
                    Name = DumpString(b, (int)U32(b, e), poolOff, poolSize),
                    Base = x64 ? BitConverter.ToUInt64(b, e + field) : U32(b, e + field),
                    Size = U32(b, e + field + 2 * ptr)
                });
            }

            d.ModuleCount = mods.Count;
            for (int i = 0; i < mods.Count && i < 4; i++) d.ModuleSample += (i > 0 ? ", " : "") + mods[i].Name;

            // Addresses: the bug check parameters first, then the crashing thread's stack from its top.
            List<ulong> addrs = new List<ulong>(d.Params);
            if (stackOff > 0 && stackSize > 0 && stackOff + stackSize <= b.Length)
                for (int o = stackOff; o + ptr <= stackOff + stackSize; o += ptr) addrs.Add(x64 ? BitConverter.ToUInt64(b, o) : U32(b, o));
            string firstOther = null, firstThirdParty = null, thirdCompany = "";
            Dictionary<string, string> companies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (ulong a in addrs)
            {
                if (a == 0) continue;
                foreach (DumpModule m in mods)
                {
                    if (a < m.Base || a >= m.Base + m.Size) continue;
                    string n = m.Name;
                    if (IsKernelCore(n)) break;
                    if (firstOther == null) firstOther = n;
                    string c;
                    if (!companies.TryGetValue(n, out c)) { c = companyOf == null ? "" : (companyOf(n) ?? ""); companies[n] = c; }
                    if (firstThirdParty == null && c.Length > 0 && c.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) < 0) { firstThirdParty = n; thirdCompany = c; }
                    break;
                }
                if (firstThirdParty != null) break;
            }
            if (firstThirdParty != null) { d.Culprit = firstThirdParty; d.CulpritCompany = thirdCompany; }
            else if (firstOther != null) { d.Culprit = firstOther; string c; companies.TryGetValue(firstOther, out c); d.CulpritCompany = c ?? ""; }
        }

        private static bool IsKernelCore(string n)
        {
            foreach (string k in new[] { "ntoskrnl.exe", "ntkrnlmp.exe", "ntkrnlpa.exe", "ntkrpamp.exe", "hal.dll", "halmacpi.dll", "halacpi.dll" })
                if (string.Equals(n, k, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static uint U32(byte[] b, int o) { return o >= 0 && o + 4 <= b.Length ? BitConverter.ToUInt32(b, o) : 0; }

        // DUMP_STRING: ULONG length in characters, then the UTF-16 text, inside the string pool; driver file names only.
        private static string DumpString(byte[] b, int off, int poolOff, int poolSize)
        {
            if (off < poolOff || off + 4 > poolOff + poolSize) return null;
            int len = (int)U32(b, off);
            if (len <= 0 || len > 260 || off + 4 + len * 2 > poolOff + poolSize) return null;
            string s = Encoding.Unicode.GetString(b, off + 4, len * 2);
            int slash = s.LastIndexOf('\\');
            if (slash >= 0) s = s.Substring(slash + 1);
            string low = s.ToLowerInvariant();
            if (!(low.EndsWith(".sys") || low.EndsWith(".dll") || low.EndsWith(".exe"))) return null;
            foreach (char c in s) if (c < 32 || c > 126) return null;
            return s;
        }

        public static string BugCheckName(uint code)
        {
            string n, m;
            return BugCheck(code, out n, out m) ? n : "Stop code " + "0x" + code.ToString("X8", CultureInfo.InvariantCulture);
        }

        public static string BugCheckMeaning(uint code)
        {
            string n, m;
            return BugCheck(code, out n, out m) ? m : "Windows stopped because of an error it could not recover from.";
        }

        private static bool BugCheck(uint code, out string name, out string meaning)
        {
            if ((code & 0xF0000000) == 0x10000000) code &= 0x0FFFFFFF;   // 0x1000007E = 0x7E with more parameters
            switch (code)
            {
                case 0x0A: name = "IRQL_NOT_LESS_OR_EQUAL"; meaning = "A driver used memory it was not allowed to use."; return true;
                case 0x19: name = "BAD_POOL_HEADER"; meaning = "Windows' memory pool was damaged, usually by a driver."; return true;
                case 0x1A: name = "MEMORY_MANAGEMENT"; meaning = "Memory management failed. Often faulty RAM, sometimes a driver."; return true;
                case 0x1E: name = "KMODE_EXCEPTION_NOT_HANDLED"; meaning = "A driver hit an error it did not handle."; return true;
                case 0x24: name = "NTFS_FILE_SYSTEM"; meaning = "The drive's file system is damaged. Check the drive for errors."; return true;
                case 0x3B: name = "SYSTEM_SERVICE_EXCEPTION"; meaning = "A driver or system file failed while serving a program."; return true;
                case 0x50: name = "PAGE_FAULT_IN_NONPAGED_AREA"; meaning = "Windows read memory that was not there: faulty RAM, a driver or antivirus."; return true;
                case 0x7A: name = "KERNEL_DATA_INPAGE_ERROR"; meaning = "Windows could not read back from the drive: a failing drive or cable."; return true;
                case 0x7B: name = "INACCESSIBLE_BOOT_DEVICE"; meaning = "Windows could not reach its own drive: a storage driver, or the disk mode (AHCI / RAID) changed."; return true;
                case 0x7E: name = "SYSTEM_THREAD_EXCEPTION_NOT_HANDLED"; meaning = "A driver hit an error it did not handle."; return true;
                case 0x7F: name = "UNEXPECTED_KERNEL_MODE_TRAP"; meaning = "A processor fault: hardware, overheating, sometimes a driver."; return true;
                case 0x8E: name = "KERNEL_MODE_EXCEPTION_NOT_HANDLED"; meaning = "A driver hit an error it did not handle."; return true;
                case 0x9C: name = "MACHINE_CHECK_EXCEPTION"; meaning = "The hardware reported a fatal error."; return true;
                case 0x9F: name = "DRIVER_POWER_STATE_FAILURE"; meaning = "A driver did not handle sleep, wake or shutdown in time."; return true;
                case 0xA0: name = "INTERNAL_POWER_ERROR"; meaning = "Power management failed, often while hibernating."; return true;
                case 0xBE: name = "ATTEMPTED_WRITE_TO_READONLY_MEMORY"; meaning = "A driver wrote to memory that is read-only."; return true;
                case 0xC2: name = "BAD_POOL_CALLER"; meaning = "A driver misused Windows' memory pool."; return true;
                case 0xC4: name = "DRIVER_VERIFIER_DETECTED_VIOLATION"; meaning = "Driver Verifier caught a driver doing something wrong."; return true;
                case 0xC5: name = "DRIVER_CORRUPTED_EXPOOL"; meaning = "A driver damaged Windows' memory pool."; return true;
                case 0xD1: name = "DRIVER_IRQL_NOT_LESS_OR_EQUAL"; meaning = "A driver used memory it was not allowed to use."; return true;
                case 0xE2: name = "MANUALLY_INITIATED_CRASH"; meaning = "Someone started this crash on purpose (keyboard or tool)."; return true;
                case 0xED: name = "UNMOUNTABLE_BOOT_VOLUME"; meaning = "Windows could not open its own drive. Check the drive for errors."; return true;
                case 0xEF: name = "CRITICAL_PROCESS_DIED"; meaning = "A core Windows process stopped: often damaged system files or a bad update."; return true;
                case 0xF4: name = "CRITICAL_OBJECT_TERMINATION"; meaning = "A core Windows process stopped, often because the drive stopped answering."; return true;
                case 0xFC: name = "ATTEMPTED_EXECUTE_OF_NOEXECUTE_MEMORY"; meaning = "A driver ran code from memory that holds data."; return true;
                case 0x101: name = "CLOCK_WATCHDOG_TIMEOUT"; meaning = "A processor stopped responding: CPU, overclocking or BIOS."; return true;
                case 0x109: name = "CRITICAL_STRUCTURE_CORRUPTION"; meaning = "Windows' own code or data was changed: a driver, faulty RAM or tampering."; return true;
                case 0x116: name = "VIDEO_TDR_FAILURE"; meaning = "The graphics driver stopped responding and could not be restarted."; return true;
                case 0x117: name = "VIDEO_TDR_TIMEOUT_DETECTED"; meaning = "The graphics driver stopped responding."; return true;
                case 0x119: name = "VIDEO_SCHEDULER_INTERNAL_ERROR"; meaning = "The graphics driver or card failed."; return true;
                case 0x124: name = "WHEA_UNCORRECTABLE_ERROR"; meaning = "The hardware reported a fatal error: CPU, RAM, overheating or overclocking."; return true;
                case 0x133: name = "DPC_WATCHDOG_VIOLATION"; meaning = "A driver took too long. Often a storage (SSD) or network driver."; return true;
                case 0x139: name = "KERNEL_SECURITY_CHECK_FAILURE"; meaning = "Windows found damaged data, usually from a driver."; return true;
                case 0x13A: name = "KERNEL_MODE_HEAP_CORRUPTION"; meaning = "A driver damaged Windows' memory."; return true;
                case 0x154: name = "UNEXPECTED_STORE_EXCEPTION"; meaning = "Windows could not read compressed memory or the page file: drive or RAM."; return true;
                case 0x1C8: name = "MANUALLY_INITIATED_POWER_BUTTON_HOLD"; meaning = "The power button was held to force a restart."; return true;
                case 0xC000021A: name = "STATUS_SYSTEM_PROCESS_TERMINATED"; meaning = "A core Windows process failed: damaged system files or a bad update."; return true;
                default: name = null; meaning = null; return false;
            }
        }

        // ---- event logs --------------------------------------------------------------------------------------------

        public static List<TimelineItem> ReadEvents(string root, out string note)
        {
            note = "";
            if (FakeEvents != null) return FakeEvents(root);
            List<TimelineItem> l = new List<TimelineItem>();
            string logs = Path.Combine(R(root), "Windows", "System32", "winevt", "Logs");
            int read = 0;
            try
            {
                read += EventsFrom(Path.Combine(logs, "System.evtx"), "41 6008 1001 19 20 7000 7023 7026 7031 7034 7 51 153 55 98 20001", l);
                read += EventsFrom(Path.Combine(logs, "Setup.evtx"), "2", l);
            }
            catch (Exception ex) { note = "The event logs could not be read here: " + ex.Message.Split('\r')[0]; }
            if (read < 0) note = "This Windows has no event logs.";
            l.Sort(delegate(TimelineItem a, TimelineItem b) { return b.Time.CompareTo(a.Time); });
            return l;
        }

        private static int EventsFrom(string file, string ids, List<TimelineItem> l)
        {
            if (!File.Exists(file)) return -1;
            List<string> or = new List<string>();
            foreach (string id in ids.Split(' ')) or.Add("EventID=" + id);
            long ms = (long)Days * 24 * 3600 * 1000;
            string q = "*[System[(" + string.Join(" or ", or.ToArray()) + ") and TimeCreated[timediff(@SystemTime) <= " + ms.ToString(CultureInfo.InvariantCulture) + "]]]";
            return EvtxReader.Read(file, q, delegate(string provider, int id, DateTime time, Dictionary<string, string> data)
            {
                TimelineItem t = FromEvent(provider, id, time, data);
                if (t != null) l.Add(t);
            });
        }

        private static string D(Dictionary<string, string> data, string name)
        {
            string v;
            return data.TryGetValue(name, out v) && v != null ? v.Trim() : "";
        }

        // The events that matter, in words. The text comes from the event's own data, so it needs none of the
        // message files of the Windows that wrote it.
        public static TimelineItem FromEvent(string provider, int id, DateTime time, Dictionary<string, string> data)
        {
            string p = provider ?? "";
            TimelineItem t = new TimelineItem { Time = time };
            if (id == 41 && p.EndsWith("Kernel-Power"))
            {
                uint code = 0;
                string bc = D(data, "BugcheckCode");
                if (bc.Length > 0) uint.TryParse(bc, NumberStyles.Integer, CultureInfo.InvariantCulture, out code);
                t.Kind = "shutdown"; t.Severity = 2;
                t.Text = code != 0 ? "Windows crashed (" + BugCheckName(code) + ")" : "Windows stopped without shutting down";
                t.Detail = code != 0 ? BugCheckMeaning(code) : "A crash, a freeze that needed the power button, or a power cut.";
                if (code != 0) t.Kind = "crash";
                return t;
            }
            if (id == 6008 && p == "EventLog") return null;   // the same as Kernel-Power 41
            if (id == 1001 && (p.Contains("WER-SystemErrorReporting") || p == "BugCheck")) return null;   // the dump says more
            if (p.EndsWith("WindowsUpdateClient"))
            {
                if (id == 19) { t.Kind = "update"; t.Severity = 0; t.Text = "Windows Update installed an update"; t.Detail = D(data, "updateTitle"); return t; }
                if (id == 20) { t.Kind = "updatefail"; t.Severity = 1; t.Text = "An update failed to install"; t.Detail = D(data, "updateTitle") + ErrorSuffix(D(data, "errorCode")); return t; }
                return null;
            }
            if (p.EndsWith("Servicing") && id == 2)
            {
                string pkg = D(data, "PackageIdentifier"), state = D(data, "IntendedPackageState"), err = D(data, "ErrorCode");
                if (pkg.Length == 0 || state != "Installed") return null;
                bool failed = err.Length > 0 && err != "0x0" && err != "0";
                t.Kind = failed ? "updatefail" : "update"; t.Severity = failed ? 1 : 0;
                t.Text = failed ? "An update failed to install" : "An update was installed";
                t.Detail = pkg + (failed ? ErrorSuffix(err) : "");
                return t;
            }
            if (p == "Service Control Manager" || p.EndsWith("Service Control Manager"))
            {
                string svc = D(data, "param1");
                switch (id)
                {
                    case 7026: t.Kind = "service"; t.Severity = 1; t.Text = "Drivers failed to load at startup"; t.Detail = OneLine(svc); return t;
                    case 7000: t.Kind = "service"; t.Severity = 1; t.Text = "A service did not start: " + svc; t.Detail = ErrorText(D(data, "param2")); return t;
                    case 7023: t.Kind = "service"; t.Severity = 1; t.Text = "A service stopped with an error: " + svc; t.Detail = ErrorText(D(data, "param2")); return t;
                    case 7031: case 7034: t.Kind = "service"; t.Severity = 1; t.Text = "A service crashed: " + svc; return t;
                }
                return null;
            }
            if ((p == "disk" || p.EndsWith("Disk")) && (id == 7 || id == 51 || id == 153))
            {
                t.Kind = "disk"; t.Severity = 2; t.Text = id == 7 ? "The drive has a bad block" : id == 51 ? "Error writing to the drive" : "The drive had to retry a read or write";
                t.Detail = D(data, "param1").Length > 0 ? D(data, "param1") : D(data, "DeviceName");
                return t;
            }
            if (p.EndsWith("Ntfs") && (id == 55 || id == 98))
            {
                t.Kind = "disk"; t.Severity = id == 55 ? 2 : 1; t.Text = id == 55 ? "The file system is damaged" : "A volume needs a disk check";
                t.Detail = D(data, "DriveName").Length > 0 ? D(data, "DriveName") : D(data, "VolumeName");
                return t;
            }
            if (p.EndsWith("UserPnp") && id == 20001)
            {
                string drv = D(data, "DriverName"), prov = D(data, "DriverProvider"), dev = D(data, "DeviceInstanceID");
                if (drv.Length == 0) return null;
                t.Kind = "driver"; t.Severity = 0; t.Text = "A driver was installed: " + drv;
                t.Detail = (prov.Length > 0 ? prov : "") + (dev.Length > 0 ? (prov.Length > 0 ? ", for " : "For ") + dev : "");
                return t;
            }
            return null;
        }

        private static string OneLine(string s)
        {
            List<string> parts = new List<string>();
            foreach (string p in s.Split('\r', '\n')) if (p.Trim().Length > 0) parts.Add(p.Trim());
            return string.Join(", ", parts.ToArray());
        }

        // "%%2" in an event is Windows error 2: its text from this (rescue) Windows.
        private static string ErrorText(string s)
        {
            int n;
            if (s.StartsWith("%%") && int.TryParse(s.Substring(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
            {
                try { return new System.ComponentModel.Win32Exception(n).Message; } catch (Exception) { return "Error " + n; }
            }
            return s;
        }

        private static string ErrorSuffix(string code) { return code.Length > 0 ? " (error " + code + ")" : ""; }

        // ---- what happened, and what to do -------------------------------------------------------------------------

        public static void BuildTimeline(FixScan s)
        {
            List<TimelineItem> l = new List<TimelineItem>();
            DateTime from = s.Now.AddDays(-Days);
            foreach (InstalledUpdate u in s.Updates)
                if (u.Installed != null && u.Installed.Value >= from)
                    l.Add(new TimelineItem { Time = u.Installed.Value, Kind = "update", Text = "Installed: " + u.Title, Detail = u.Kb, Item = u });
            foreach (AddedDriver d in s.Drivers)
                if (d.Added != null && d.Added.Value >= from)
                    l.Add(new TimelineItem { Time = d.Added.Value, Kind = "driver", Text = "Driver added: " + d.Title, Detail = d.Original + (d.Version.Length > 0 ? ", version " + d.Version : ""), Item = d });
            foreach (CrashDump c in s.Crashes)
                if (c.Time >= from)
                    l.Add(new TimelineItem
                    {
                        Time = c.Time, Kind = "crash", Severity = 2, Item = c,
                        Text = "Windows crashed (" + c.Name + ")",
                        Detail = c.CulpritIsThirdParty ? "Probably caused by " + c.Culprit + (c.CulpritCompany.Length > 0 ? " (" + c.CulpritCompany + ")" : "") : c.Meaning
                    });
            foreach (TimelineItem e in s.Events)
            {
                if (e.Kind == "update" || e.Kind == "driver") continue;   // already listed from the updates and drivers
                // A crash event with a dump of the same minute: the dump line says more.
                if (e.Kind == "crash" || e.Kind == "shutdown")
                {
                    bool dup = false;
                    foreach (CrashDump c in s.Crashes) if (Math.Abs((c.Time - e.Time).TotalMinutes) < 15) dup = true;
                    if (dup) continue;
                }
                l.Add(e);
            }
            l.Sort(delegate(TimelineItem a, TimelineItem b) { return b.Time.CompareTo(a.Time); });
            s.Timeline = l;
        }

        public static void Diagnose(FixScan s)
        {
            List<FixSuggestion> l = new List<FixSuggestion>();
            if (s.Pending.Any)
                l.Add(new FixSuggestion
                {
                    Title = "Windows is stuck finishing an update",
                    Text = "An update was left half installed. That often makes Windows restart again and again, or hang at \"Working on updates\". Rolling it back lets Windows start; it installs the update again later.",
                    Action = "revert", Button = "Roll back unfinished updates"
                });

            List<TimelineItem> problems = new List<TimelineItem>();
            foreach (TimelineItem t in s.Timeline) if (t.IsProblem) problems.Add(t);
            if (problems.Count > 0)
            {
                // The first problem of the latest run of problems, and what changed in the 7 days before it.
                problems.Sort(delegate(TimelineItem a, TimelineItem b) { return a.Time.CompareTo(b.Time); });
                DateTime first = problems[problems.Count - 1].Time;
                for (int i = problems.Count - 2; i >= 0; i--)
                {
                    if ((first - problems[i].Time).TotalDays > 7) break;
                    first = problems[i].Time;
                }
                TimelineItem change = null;
                foreach (TimelineItem t in s.Timeline)
                    if ((t.Item is InstalledUpdate || t.Item is AddedDriver) && t.Time <= first && (first - t.Time).TotalDays <= 7 && (change == null || t.Time > change.Time))
                        change = t;
                int after = 0;
                foreach (TimelineItem p in problems) if (p.Time >= first) after++;
                string when = first.ToString("d MMM", CultureInfo.CurrentCulture);
                InstalledUpdate cu = change == null ? null : change.Item as InstalledUpdate;
                AddedDriver cd = change == null ? null : change.Item as AddedDriver;
                if (cu != null && !cu.Permanent)
                    l.Add(new FixSuggestion
                    {
                        Title = "The problems started after an update",
                        Text = cu.Title + (cu.Kb.Length > 0 && !cu.Title.Contains(cu.Kb) ? " (" + cu.Kb + ")" : "") + " was installed on " + cu.Installed.Value.ToString("d MMM", CultureInfo.CurrentCulture) +
                               ". " + Plural(after, "problem", "problems") + " followed, starting " + when + ". Removing the update usually brings back the Windows that worked; pause updates afterwards so it does not come straight back.",
                        Action = "removeupdate", Button = "Remove this update", Item = cu
                    });
                else if (cd != null)
                    l.Add(new FixSuggestion
                    {
                        Title = "The problems started after a driver was added",
                        Text = cd.Title + " (" + cd.Original + (cd.Version.Length > 0 ? ", version " + cd.Version : "") + ") was added on " + cd.Added.Value.ToString("d MMM", CultureInfo.CurrentCulture) +
                               ". " + Plural(after, "problem", "problems") + " followed, starting " + when + ". Removing it lets Windows go back to the driver it had before.",
                        Action = "removedriver", Button = "Remove this driver", Item = cd
                    });
            }

            // The same non-Microsoft driver blamed by the crash dumps.
            Dictionary<string, int> blamed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            CrashDump example = null;
            foreach (CrashDump c in s.Crashes)
            {
                if (!c.CulpritIsThirdParty) continue;
                int n; blamed.TryGetValue(c.Culprit, out n); blamed[c.Culprit] = n + 1;
                if (example == null || blamed[c.Culprit] > blamed[example.Culprit]) example = c;
            }
            if (example != null)
                l.Add(new FixSuggestion
                {
                    Title = "Crashes point to " + example.Culprit,
                    Text = Plural(blamed[example.Culprit], "crash dump names", "crash dumps name") + " " + example.Culprit + " from " + example.CulpritCompany +
                           ". Turning it off lets Windows start without it; then install that company's newest driver, or remove it.",
                    Action = "disabledriver", Button = "Turn off this driver", Target = example.Culprit, Item = example
                });

            bool disk = false;
            foreach (TimelineItem t in s.Timeline) if (t.Kind == "disk" && t.Severity == 2) disk = true;
            if (disk)
                l.Add(new FixSuggestion
                {
                    Title = "The drive reported errors",
                    Text = "Windows logged read or write errors on its drive. A failing drive causes freezes and crashes that no update fixes. Check it with Disk health (Disk Tools), and back it up first.",
                    Action = "none"
                });

            if (l.Count == 0)
                l.Add(new FixSuggestion
                {
                    Problem = false,
                    Title = s.Timeline.Count == 0 ? "Nothing happened in the last " + Days + " days" : "No clear cause",
                    Text = problems.Count == 0
                        ? "No crashes, failed updates or unfinished updates were found. If Windows still does not start, try Repair Windows startup."
                        : "Nothing was installed shortly before the problems started. See Crashes for what the dumps say, or try Repair Windows startup.",
                    Action = "none"
                });
            s.Suggestions = l;
        }

        private static string Plural(int n, string one, string many) { return n == 1 ? "One " + one : n.ToString(CultureInfo.CurrentCulture) + " " + many; }

        // ---- fixes -------------------------------------------------------------------------------------------------

        // dism /Image:<root>. Progress 0-100 from its "[==== 40.0% ]" bar. Returns the exit code; output collects all text.
        public static int Dism(string root, string args, Action<int> progress, StringBuilder output)
        {
            string scratch = Path.Combine(R(root), "Windows", "Temp");
            try { Directory.CreateDirectory(scratch); } catch (Exception) { }
            ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "dism.exe"),
                "/English /Image:\"" + root.TrimEnd('\\') + "\\\" /ScratchDir:\"" + scratch + "\" " + args)
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            using (Process p = Process.Start(psi))
            {
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                p.BeginErrorReadLine();
                StringBuilder line = new StringBuilder();
                int c;
                while ((c = p.StandardOutput.Read()) >= 0)
                {
                    if (c == '\r' || c == '\n')
                    {
                        string l = line.ToString(); line.Length = 0;
                        if (l.Trim().Length > 0 && l.IndexOf('%') < 0) lock (output) output.AppendLine(l);
                        continue;
                    }
                    line.Append((char)c);
                    if (c == '%' && progress != null)
                    {
                        Match m = Regex.Match(line.ToString(), @"(\d+(?:\.\d)?)%");
                        double pc;
                        if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out pc)) progress((int)pc);
                    }
                }
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        public static string DismError(int code, StringBuilder output)
        {
            string text = output.ToString();
            Match m = Regex.Match(text, @"Error: (\S+)\s+(.+?)(\r?\n\r?\n|$)", RegexOptions.Singleline);
            string msg = m.Success ? m.Groups[2].Value.Trim() : "";
            if (msg.Length > 300) msg = msg.Substring(0, 300) + "...";
            return "DISM stopped with code " + code + (msg.Length > 0 ? ": " + msg : ".");
        }

        public static string RemoveUpdateArgs(InstalledUpdate u) { return "/Remove-Package /PackageName:" + u.Id; }
        public static string RemoveDriverArgs(AddedDriver d) { return "/Remove-Driver /Driver:" + d.Inf; }
        public const string RevertArgs = "/Cleanup-Image /RevertPendingActions";

        // Windows Update's download folder, renamed (not deleted) so Windows downloads updates afresh.
        public static string ClearDownloads(string root)
        {
            string sd = Path.Combine(R(root), "Windows", "SoftwareDistribution");
            if (!Directory.Exists(sd)) return null;
            string to = sd + ".old";
            if (Directory.Exists(to)) to = sd + ".old-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            Directory.Move(sd, to);
            return to;
        }

        // The service that loads a driver file ("nvlddmkm.sys"), or null.
        public static string ServiceOf(OfflineWindows w, string driverFile)
        {
            HiveInfo sys = w.Hive(HiveKind.System);
            string root = OfflineServices.Root(w);
            string bare = Path.GetFileNameWithoutExtension(driverFile);
            foreach (string k in w.SubKeys(sys, root))
            {
                string img = w.String(sys, root + "\\" + k, "ImagePath") ?? "";
                if (img.Length > 0 ? img.EndsWith("\\" + driverFile, StringComparison.OrdinalIgnoreCase) || img.Equals(driverFile, StringComparison.OrdinalIgnoreCase)
                                   : k.Equals(bare, StringComparison.OrdinalIgnoreCase))
                    return k;
            }
            return null;
        }

        // Start = 4 for the driver's service. Returns the service name; throws when it can't.
        public static string DisableDriver(OfflineWindows w, string driverFile)
        {
            string k = ServiceOf(w, driverFile);
            if (k == null) throw new InvalidOperationException("No service loads " + driverFile + ".");
            HiveInfo sys = w.Hive(HiveKind.System);
            string p = OfflineServices.Root(w) + "\\" + k;
            w.Batch(driverFile + ": Disabled", w.ShortPath(sys, p), delegate { w.Set(sys, p, RegVal.Dword("Start", 4)); });
            return k;
        }
    }

    // Reads an .evtx file of a Windows that is not running (EvtQuery with EvtQueryFilePath). Each event gives its
    // provider, id, time and named data (EventData / UserData), taken from its XML.
    internal static class EvtxReader
    {
        public delegate void Sink(string provider, int id, DateTime time, Dictionary<string, string> data);

        public static int Read(string file, string xpath, Sink sink)
        {
            int n = 0;
            System.Diagnostics.Eventing.Reader.EventLogQuery q = new System.Diagnostics.Eventing.Reader.EventLogQuery(file, System.Diagnostics.Eventing.Reader.PathType.FilePath, xpath);
            q.ReverseDirection = true;
            using (System.Diagnostics.Eventing.Reader.EventLogReader r = new System.Diagnostics.Eventing.Reader.EventLogReader(q))
            {
                for (System.Diagnostics.Eventing.Reader.EventRecord e = r.ReadEvent(); e != null && n < 5000; e = r.ReadEvent())
                {
                    using (e)
                    {
                        n++;
                        try { Parse(e.ToXml(), sink); } catch (Exception) { }
                    }
                }
            }
            return n;
        }

        public static void Parse(string xml, Sink sink)
        {
            System.Xml.XmlDocument d = new System.Xml.XmlDocument();
            d.LoadXml(xml);
            string provider = "", time = "";
            int id = 0, unnamed = 0;
            Dictionary<string, string> data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Xml.XmlNode n in d.GetElementsByTagName("*"))
            {
                switch (n.LocalName)
                {
                    case "Provider": if (n.Attributes["Name"] != null) provider = n.Attributes["Name"].Value; break;
                    case "EventID": int.TryParse(n.InnerText, NumberStyles.Integer, CultureInfo.InvariantCulture, out id); break;
                    case "TimeCreated": if (n.Attributes["SystemTime"] != null) time = n.Attributes["SystemTime"].Value; break;
                    case "Data":
                        if (n.Attributes["Name"] != null) data[n.Attributes["Name"].Value] = n.InnerText;
                        else data["param" + (++unnamed).ToString(CultureInfo.InvariantCulture)] = n.InnerText;
                        break;
                    default:
                        // UserData: <EventXML><Name>value</Name>...</EventXML>
                        if (n.ParentNode != null && n.ParentNode.ParentNode != null && n.ParentNode.ParentNode.LocalName == "UserData" && n.ChildNodes.Count == 1 && n.FirstChild is System.Xml.XmlText)
                            data[n.LocalName] = n.InnerText;
                        break;
                }
            }
            DateTime t;
            if (!DateTime.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t)) return;
            sink(provider, id, t.ToLocalTime(), data);
        }
    }
}
