// "DriveCloner.exe /offreg-selftest <Windows root> <log file>": exercises the offline registry & policy editor
// end to end against a copy of a Windows registry (CI makes one with "reg save" on the build machine): load the
// hives, read every page's data, write, undo, Group Policy on/off, .reg round trip, unload, put a backup back.
// Exit code 0 = everything passed.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DriveCloner
{
    internal static class OfflineSelfTest
    {
        public static int RunCli(string[] args)
        {
            int i = Array.FindIndex(args, delegate(string a) { return a.Equals("/offreg-selftest", StringComparison.OrdinalIgnoreCase); });
            string root = i + 1 < args.Length ? args[i + 1] : null;
            string logFile = i + 2 < args.Length ? args[i + 2] : null;
            StringBuilder log = new StringBuilder();
            bool ok;
            try { ok = Run(root, null, null, delegate(string s) { log.AppendLine(s); }); }
            catch (Exception ex) { log.AppendLine("FAIL: " + ex); ok = false; }
            log.AppendLine(ok ? "SELFTEST PASS" : "SELFTEST FAIL");
            if (logFile != null) File.WriteAllText(logFile, log.ToString());
            else Console.Write(log.ToString());
            return ok ? 0 : 1;
        }

        private sealed class Check
        {
            public int Failed;
            public Action<string> Log;
            public void That(bool cond, string what) { Log((cond ? "ok    " : "FAIL  ") + what); if (!cond) Failed++; }
        }

        // store/admx: null for the real thing; MemStore + made-up definitions for tests without Windows.
        public static bool Run(string root, RegStore store, AdmxSet admx, Action<string> log)
        {
            Check c = new Check { Log = log };
            OfflineWindows w = OfflineWindows.Open(root, store);
            bool real = !(store is MemStore);
            try
            {
                log("Opened " + w.ProductName + " " + w.DisplayVersion + " build " + w.Build + " (" + w.Edition + "), " + w.Ccs + ", " + w.Hives.Count + " hives");
                foreach (HiveInfo h in w.Hives) log("  hive " + h.Short + " = " + h.File);
                HiveInfo sw = w.Hive(HiveKind.Software), sys = w.Hive(HiveKind.System);
                c.That(w.SubKeys(sw, "").Count > 0, "SOFTWARE has keys");
                c.That(w.KeyExists(sys, w.Ccs), "SYSTEM has " + w.Ccs);

                // Pages' data.
                List<Tweak> tweaks = Tweaks.All();
                int known = 0, failed = 0;
                foreach (Tweak t in tweaks)
                {
                    try { if (t.Action ? t.Available(w) || true : t.Get(w) != null) known++; }
                    catch (Exception ex) { failed++; c.That(false, "tweak \"" + t.Title + "\" reads: " + ex.Message); }
                }
                c.That(failed == 0, known + " of " + tweaks.Count + " quick fixes know their state (the rest need user accounts)");
                List<OfflineService> svc = OfflineServices.List(w, null);
                c.That(svc.Count > 0, svc.Count + " services and drivers listed");
                int named = 0;
                foreach (OfflineService s in svc) if (s.Display != s.Key) named++;
                log("  " + named + " with a display name, e.g. " + (svc.Count > 0 ? svc[0].Display + " / " + svc[0].Company : ""));
                List<StartupItem> su = OfflineStartup.List(w);
                c.That(su != null, su.Count + " startup entries");

                // Writes and undo.
                const string path = @"DriveCloner-SelfTest\Sub";
                w.Set(sw, path, RegVal.Str("Text", "hello"));
                w.Set(sw, path, RegVal.Dword("Number", 42));
                w.Set(sw, path, RegVal.Multi("Lines", new[] { "a", "b" }));
                c.That(w.String(sw, path, "Text") == "hello" && w.Dword(sw, path, "Number") == 42, "write a string and a DWORD");
                w.RenameValue(sw, path, "Text", "Text2");
                c.That(w.Get(sw, path, "Text") == null && w.String(sw, path, "Text2") == "hello", "rename a value");
                w.RenameKey(sw, path, "Sub2");
                c.That(w.KeyExists(sw, @"DriveCloner-SelfTest\Sub2") && !w.KeyExists(sw, path), "rename a key");
                w.DeleteKey(sw, @"DriveCloner-SelfTest\Sub2");
                c.That(!w.KeyExists(sw, @"DriveCloner-SelfTest\Sub2"), "delete a key");
                w.UndoLast();
                c.That(w.Dword(sw, @"DriveCloner-SelfTest\Sub2", "Number") == 42, "undo the delete brings the key back with its values");
                int n = w.UndoAll();
                c.That(!w.KeyExists(sw, "DriveCloner-SelfTest"), "undo all (" + n + " changes) removes the test key");
                c.That(!real || (w.BackupDir != null && File.Exists(Path.Combine(w.BackupDir, "SOFTWARE.hiv"))), "SOFTWARE saved before the first write");

                Tweak verbose = tweaks.Find(delegate(Tweak t) { return t.Title.StartsWith("Show what Windows is doing"); });
                bool before = verbose.Get(w) == true;
                w.Batch("test", "", delegate { verbose.Set(w, !before); });
                c.That(verbose.Get(w) == !before, "quick fix toggles");
                w.UndoLast();
                c.That(verbose.Get(w) == before, "quick fix undo");

                // .reg round trip.
                w.Set(sw, @"DriveCloner-SelfTest\Reg", RegVal.Str("Quote", "a \"b\" c\\d"));
                w.Set(sw, @"DriveCloner-SelfTest\Reg", RegVal.Bin("Bytes", new byte[40]));
                w.Set(sw, @"DriveCloner-SelfTest\Reg", RegVal.Expand("", "%windir%\\x"));
                string reg = Path.Combine(Path.GetTempPath(), "dc-selftest.reg");
                if (real) RegFile.Export(w, sw, @"DriveCloner-SelfTest", reg);
                w.DeleteKey(sw, "DriveCloner-SelfTest");
                if (real)
                {
                    RegFile.Result r = RegFile.Import(w, reg, null);
                    c.That(r.Values == 3 && w.String(sw, @"DriveCloner-SelfTest\Reg", "Quote") == "a \"b\" c\\d" &&
                           w.Get(sw, @"DriveCloner-SelfTest\Reg", "Bytes").Data.Length == 40 &&
                           w.Get(sw, @"DriveCloner-SelfTest\Reg", "").Type == RegVal.EXPAND_SZ, ".reg export and import keep the values");
                }
                w.UndoAll();
                c.That(!w.KeyExists(sw, "DriveCloner-SelfTest"), ".reg changes undone");

                // Group Policy.
                if (admx == null) admx = Admx.Load(Admx.Folder(w.Root), null);
                log("Policy definitions: " + admx.Policies.Count + " settings in " + admx.Categories.Count + " folders, " + admx.Files + " files (" + admx.Failed + " unreadable), language " + admx.Language);
                c.That(admx.Policies.Count > 0, "policy definitions read");
                OfflineGpo gpo = new OfflineGpo(w);
                AdmxPolicy cf = admx.Policies.Find(delegate(AdmxPolicy p) { return p.Name == "DisableWindowsConsumerFeatures"; });
                c.That(cf != null, "found \"" + (cf == null ? "DisableWindowsConsumerFeatures" : cf.Display) + "\"");
                if (cf != null)
                {
                    PolicyState was = gpo.State(cf, false);
                    gpo.Apply(cf, false, PolicyState.Enabled, null);
                    gpo.Reload();
                    c.That(gpo.State(cf, false) == PolicyState.Enabled, "policy enabled (Registry.pol)");
                    c.That(w.Dword(sw, @"Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures") == 1, "policy enabled (registry)");
                    gpo.Apply(cf, false, PolicyState.Disabled, null);
                    gpo.Reload();
                    c.That(gpo.State(cf, false) == PolicyState.Disabled, "policy disabled");
                    gpo.Apply(cf, false, PolicyState.NotConfigured, null);
                    gpo.Reload();
                    c.That(gpo.State(cf, false) == PolicyState.NotConfigured, "policy back to not configured");
                    c.That(w.Get(sw, @"Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures") == null, "registry value removed");
                    if (real) c.That(File.ReadAllText(Path.Combine(gpo.Folder, "gpt.ini")).Contains("{35378EAC-683F-11D2-A89A-00C04FBBCFA2}"), "gpt.ini lists the registry extension");
                    w.UndoAll();
                    gpo.Reload();
                    c.That(gpo.State(cf, false) == was, "policy changes undone");
                }
                // Network page.
                List<HostsEntry> hosts = OfflineNetwork.Hosts(w);
                List<ProxySetting> proxies = OfflineNetwork.Proxies(w);
                List<OfflineAdapter> adapters = OfflineNetwork.Adapters(w);
                log("  network: " + hosts.Count + " hosts entries, " + proxies.Count + " proxy settings (" + proxies.FindAll(delegate(ProxySetting x) { return x.Set; }).Count + " set), " + adapters.Count + " adapters");
                foreach (OfflineAdapter a in adapters) log("    " + a.Name + ": " + a.Text);
                c.That(!real || adapters.Count > 0, "network adapters listed");
                if (adapters.Count > 0)
                {
                    OfflineAdapter a0 = adapters[0];
                    bool wasDhcp = a0.Dhcp;
                    OfflineNetwork.MakeAutomatic(w, a0);
                    c.That(OfflineNetwork.Adapters(w)[0].Dhcp, "adapter set to automatic");
                    w.UndoLast();
                    c.That(OfflineNetwork.Adapters(w)[0].Dhcp == wasDhcp, "adapter change undone");
                }

                // A policy with options, for the user side.
                AdmxPolicy withOptions = admx.Policies.Find(delegate(AdmxPolicy p) { return p.ForUser && p.Elements.Exists(delegate(AdmxElement e) { return e.Kind == "decimal" || e.Kind == "enum"; }); });
                if (withOptions != null)
                {
                    gpo.Apply(withOptions, true, PolicyState.Enabled, new Dictionary<string, object>());
                    gpo.Reload();
                    c.That(gpo.State(withOptions, true) == PolicyState.Enabled, "user policy with options enabled: " + withOptions.Display);
                    w.UndoAll();
                    gpo.Reload();
                }
            }
            finally
            {
                w.Dispose();
            }
            c.That(!w.Hives.Exists(delegate(HiveInfo h) { return h.Loaded; }), "every hive unloaded");

            if (real)
            {
                List<RegBackup> b = OfflineWindows.Backups(w.Root);
                c.That(b.Count > 0, b.Count + " saved copies of the registry");
                if (b.Count > 0)
                {
                    // Compare that copy with now, after one more change, and put the change back from the list.
                    using (OfflineWindows cw = OfflineWindows.Open(root, null))
                    {
                        HiveInfo csw = cw.Hive(HiveKind.Software);
                        cw.Set(csw, @"DriveCloner-Compare\Key", RegVal.Str("Value", "x"));
                        DateTime t0 = DateTime.Now;
                        List<RegDiff> d = RegCompare.Compare(cw, b[0], null, null);
                        log("  compared " + b[0].Describe() + " with now in " + (DateTime.Now - t0).TotalSeconds.ToString("0.0") + " s: " + d.Count + " differences");
                        foreach (RegDiff x in d.GetRange(0, Math.Min(10, d.Count))) log("    " + x.What + "  " + x.Hive.Short + "\\" + x.Where + "  " + x.Detail);
                        RegDiff mine = d.Find(delegate(RegDiff x) { return x.Kind == "added" && x.Value == null && x.Path == "DriveCloner-Compare"; });
                        c.That(mine != null, "the new key shows as added");
                        c.That(d.Count <= 5, "no unexpected differences (" + d.Count + ")");
                        if (mine != null) RegCompare.PutBack(cw, mine);
                        c.That(!cw.KeyExists(csw, "DriveCloner-Compare"), "put back from the comparison removes it");
                    }
                    OfflineWindows.RestoreBackup(b[0], delegate(string s) { log("  " + s); });
                    using (OfflineWindows again = OfflineWindows.Open(root, null))
                        c.That(again.SubKeys(again.Hive(HiveKind.Software), "").Count > 0, "registry opens after putting a copy back");
                }
            }
            log(c.Failed == 0 ? "All checks passed." : c.Failed + " check(s) failed.");
            return c.Failed == 0;
        }
    }
}
