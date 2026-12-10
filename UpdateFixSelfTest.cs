// "DriveCloner.exe /updatefix-selftest <Windows root> <log file>": the "Fix a bad update" reader against a copy of a
// real Windows (CI builds one from the build machine: its registry, added drivers, filtered event logs and a kernel
// triage dump made without crashing). Reads everything the window shows, pauses and resumes updates, turns a driver
// off and undoes it. Exit code 0 = everything passed.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DriveCloner
{
    internal static class UpdateFixSelfTest
    {
        public static int RunCli(string[] args)
        {
            int i = Array.FindIndex(args, delegate(string a) { return a.Equals("/updatefix-selftest", StringComparison.OrdinalIgnoreCase); });
            string root = i + 1 < args.Length ? args[i + 1] : null;
            string logFile = i + 2 < args.Length ? args[i + 2] : null;
            StringBuilder log = new StringBuilder();
            int failed;
            try { failed = Run(root, delegate(string s) { log.AppendLine(s); }); }
            catch (Exception ex) { log.AppendLine("FAIL: " + ex); failed = 1; }
            log.AppendLine(failed == 0 ? "SELFTEST PASS" : "SELFTEST FAIL");
            if (logFile != null) File.WriteAllText(logFile, log.ToString());
            else Console.Write(log.ToString());
            return failed == 0 ? 0 : 1;
        }

        public static int Run(string root, Action<string> log)
        {
            int failed = 0;
            Action<bool, string> that = delegate(bool ok, string what) { log((ok ? "ok    " : "FAIL  ") + what); if (!ok) failed++; };
            DateTime t0 = DateTime.Now;
            FixScan s = UpdateFix.Scan(root, null, delegate(string m) { log("      " + m); });
            log("      scanned in " + (DateTime.Now - t0).TotalSeconds.ToString("0.0") + " s: " + s.Product);

            that(s.Updates.Count > 0, "installed updates listed: " + s.Updates.Count);
            foreach (InstalledUpdate u in s.Updates.GetRange(0, Math.Min(6, s.Updates.Count)))
                log("      " + (u.Installed == null ? "(no date)" : u.Installed.Value.ToString("yyyy-MM-dd")) + "  " + u.StateText + "  " + u.Title + "  " + u.Kb + "  [" + u.Id + "]");
            that(s.Updates.Exists(delegate(InstalledUpdate u) { return u.Installed != null; }), "install dates read");

            log("      added drivers: " + s.Drivers.Count);
            foreach (AddedDriver d in s.Drivers.GetRange(0, Math.Min(6, s.Drivers.Count)))
                log("      " + d.Inf + "  " + d.Original + "  " + d.ClassText + "  " + d.Provider + "  " + d.Version);
            string inf = Path.Combine(root, @"Windows\INF");
            if (Directory.Exists(inf) && Directory.GetFiles(inf, "oem*.inf").Length > 0)
                that(s.Drivers.Count > 0 && s.Drivers.TrueForAll(delegate(AddedDriver d) { return d.Class.Length > 0; }), "every added driver has a class");

            that(s.EventsNote.Length == 0, "event logs readable" + (s.EventsNote.Length > 0 ? ": " + s.EventsNote : ": " + s.Events.Count + " events that matter"));
            foreach (TimelineItem e in s.Events.GetRange(0, Math.Min(8, s.Events.Count)))
                log("      " + e.Time.ToString("yyyy-MM-dd HH:mm") + "  " + e.Text + "  |  " + e.Detail);

            log("      crash dumps: " + s.Crashes.Count);
            foreach (CrashDump c in s.Crashes)
            {
                log("      " + Path.GetFileName(c.Path) + "  " + c.CodeText + " " + c.Name + "  modules " + c.ModuleCount + " (" + c.ModuleSample + ")  culprit '" + c.Culprit + "' " + c.CulpritCompany);
                that(c.Readable, "dump header read: " + Path.GetFileName(c.Path));
                if (c.Size < (64L << 20)) that(c.ModuleCount > 20 && c.ModuleSample.IndexOf("ntoskrnl", StringComparison.OrdinalIgnoreCase) >= 0, "driver list found in the small dump");
            }

            log("      pending: xml " + s.Pending.PendingXml + ", reboot " + s.Pending.RebootPending + ", packages " + s.Pending.PackagesPending + "; paused until " + (s.PausedUntil == null ? "-" : s.PausedUntil.Value.ToString("yyyy-MM-dd")));
            foreach (FixSuggestion f in s.Suggestions) log("      suggestion: " + f.Title + " [" + f.Action + "]");
            that(s.Suggestions.Count > 0, "a verdict is given");

            using (OfflineWindows w = OfflineWindows.Open(root, null))
            {
                DateTime? before = UpdateFix.PausedUntil(w);
                UpdateFix.PauseUpdates(w, 35);
                DateTime? until = UpdateFix.PausedUntil(w);
                that(until != null && (until.Value - DateTime.Now).TotalDays > 34, "pause updates for 35 days");
                w.UndoLast();
                that(Nullable.Equals(UpdateFix.PausedUntil(w), before), "undo the pause");
                string svc = UpdateFix.ServiceOf(w, "disk.sys");
                that(svc != null && svc.Equals("disk", StringComparison.OrdinalIgnoreCase), "service of disk.sys: " + svc);
                HiveInfo sys = w.Hive(HiveKind.System);
                string p = OfflineServices.Root(w) + @"\beep";
                uint? start = w.Dword(sys, p, "Start");
                if (start != null)
                {
                    UpdateFix.DisableDriver(w, "beep.sys");
                    that(w.Dword(sys, p, "Start") == 4, "turn off beep.sys");
                    w.UndoLast();
                    that(w.Dword(sys, p, "Start") == start, "undo turning it off");
                }
            }
            return failed;
        }
    }
}
