// What the offline editor offers besides raw registry and Group Policy: one-click fixes, services and drivers
// (start type), and the programs that start with Windows (enable / disable the way Task Manager does it, plus the
// places malware hides: the sign-in shell and "debugger" hijacks). Everything writes through OfflineWindows,
// so it is backed up and can be undone.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DriveCloner
{
    // ---- quick fixes ----------------------------------------------------------------------------------------------

    internal sealed class Tweak
    {
        public string Group, Title, Hint, OnText = "On", OffText = "Off";
        public bool PerUser, Action, Careful;
        public Func<OfflineWindows, bool?> Get;           // null = can't tell / not there
        public Action<OfflineWindows, bool> Set;
        public Func<OfflineWindows, bool> Available;     // Action tweaks: shown only when there is something to do
    }

    internal static class Tweaks
    {
        public const string Startup = "Startup and repair", Security = "Security and sign-in", Updates = "Windows Update",
                            Privacy = "Privacy and extras", Explorer = "File Explorer (every account)";

        private static HiveInfo Sw(OfflineWindows w) { return w.Hive(HiveKind.Software); }
        private static HiveInfo Sys(OfflineWindows w) { return w.Hive(HiveKind.System); }

        // A DWORD that means "on" at onValue. offValue null = delete it to turn off. missingIsOn: Windows' default.
        private static Tweak Dword(string group, string title, string hint, bool system, string path, string name,
                                   uint onValue, uint? offValue, bool missingIsOn)
        {
            return new Tweak
            {
                Group = group, Title = title, Hint = hint,
                Get = delegate(OfflineWindows w)
                {
                    HiveInfo h = system ? Sys(w) : Sw(w);
                    string p = system ? RegStore.Join(w.Ccs, path) : path;
                    uint? v = w.Dword(h, p, name);
                    if (v == null) return missingIsOn;
                    return v.Value == onValue;
                },
                Set = delegate(OfflineWindows w, bool on)
                {
                    HiveInfo h = system ? Sys(w) : Sw(w);
                    string p = system ? RegStore.Join(w.Ccs, path) : path;
                    if (on) w.Set(h, p, RegVal.Dword(name, onValue));
                    else if (offValue == null) w.DeleteValue(h, p, name);
                    else w.Set(h, p, RegVal.Dword(name, offValue.Value));
                }
            };
        }

        // The same DWORD in every account (and the profile new accounts are made from).
        private static Tweak UserDword(string title, string hint, string path, string name, uint onValue, uint offValue, bool missingIsOn)
        {
            return new Tweak
            {
                Group = Explorer, Title = title, Hint = hint, PerUser = true,
                Get = delegate(OfflineWindows w)
                {
                    bool? all = null;
                    foreach (HiveInfo u in w.Users)
                    {
                        uint? v = w.Dword(u, path, name);
                        bool on = v == null ? missingIsOn : v.Value == onValue;
                        all = all == null ? on : all.Value && on;
                    }
                    return all;
                },
                Set = delegate(OfflineWindows w, bool on)
                {
                    foreach (HiveInfo u in w.Users) w.Set(u, path, RegVal.Dword(name, on ? onValue : offValue));
                }
            };
        }

        public static List<Tweak> All()
        {
            List<Tweak> l = new List<Tweak>();
            const string pol = @"Microsoft\Windows\CurrentVersion\Policies\System";

            l.Add(Dword(Startup, "Show what Windows is doing while it starts",
                "Detailed status messages (\"Applying computer settings...\") instead of a spinning circle. Shows where a slow or stuck start hangs.",
                false, pol, "VerboseStatus", 1, null, false));
            l.Add(Dword(Startup, "Fast Startup",
                "Turn off when changes made from the rescue USB don't stick, when another system shares this disk, or when the PC won't fully shut down.",
                true, @"Control\Session Manager\Power", "HiberbootEnabled", 1, 0, true));
            l.Add(Dword(Startup, "Hibernation",
                "Off deletes hiberfil.sys at the next start (frees several GB) and also turns off Fast Startup.",
                true, @"Control\Power", "HibernateEnabled", 1, 0, true));
            l.Add(Dword(Startup, "Restart automatically after a crash",
                "Off keeps the blue screen up, so you can read the error code instead of the PC restarting in a loop.",
                true, @"Control\CrashControl", "AutoReboot", 1, 0, true));
            l.Add(new Tweak
            {
                Group = Startup, Title = "Clear unfinished file operations", Action = true, Careful = true,
                Hint = "An update or uninstall left files to replace at the next start. When Windows loops on \"Undoing changes\", clearing them can break the loop.",
                Available = delegate(OfflineWindows w) { return w.Get(Sys(w), w.Ccs + @"\Control\Session Manager", "PendingFileRenameOperations") != null; },
                Set = delegate(OfflineWindows w, bool on)
                {
                    w.DeleteValue(Sys(w), w.Ccs + @"\Control\Session Manager", "PendingFileRenameOperations");
                    w.DeleteValue(Sys(w), w.Ccs + @"\Control\Session Manager", "PendingFileRenameOperations2");
                }
            });

            Tweak uac = Dword(Security, "User Account Control",
                "The \"Do you want to allow this app...\" prompts. Turning it off also turns off protections Windows apps rely on; turn it back on when done.",
                false, pol, "EnableLUA", 1, 0, true);
            uac.Careful = true;
            l.Add(uac);
            l.Add(Dword(Security, "Prevent automatic device encryption",
                "Stops Windows from turning BitLocker on by itself after setup or a reset (the drive that suddenly asks for a recovery key).",
                true, @"Control\BitLocker", "PreventDeviceEncryption", 1, null, false));
            l.Add(new Tweak
            {
                Group = Security, Title = "Remote Desktop",
                Hint = "Lets this PC be reached with Remote Desktop (Pro and higher). Also opens Remote Desktop in Windows Firewall.",
                Get = delegate(OfflineWindows w)
                {
                    uint? v = w.Dword(Sys(w), w.Ccs + @"\Control\Terminal Server", "fDenyTSConnections");
                    return v == null || v.Value != 0 ? false : true;
                },
                Set = delegate(OfflineWindows w, bool on)
                {
                    w.Set(Sys(w), w.Ccs + @"\Control\Terminal Server", RegVal.Dword("fDenyTSConnections", on ? 0u : 1u));
                    string fw = w.Ccs + @"\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
                    foreach (RegVal v in w.Values(Sys(w), fw))
                    {
                        if (!v.Name.StartsWith("RemoteDesktop-", StringComparison.OrdinalIgnoreCase) || !v.IsText) continue;
                        string s = v.AsString();
                        if (s.IndexOf("|Dir=In|", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        string t = on ? s.Replace("|Active=FALSE|", "|Active=TRUE|") : s.Replace("|Active=TRUE|", "|Active=FALSE|");
                        if (t != s) w.Set(Sys(w), fw, RegVal.Str(v.Name, t));
                    }
                }
            });
            l.Add(new Tweak
            {
                Group = Security, Title = "Allow the Windows 11 upgrade on an unsupported PC",
                Hint = "Lets Windows 11 setup upgrade a PC without TPM 2.0 or with an older processor (Microsoft's own registry setting).",
                Get = delegate(OfflineWindows w) { uint? v = w.Dword(Sys(w), @"Setup\MoSetup", "AllowUpgradesWithUnsupportedTPMOrCPU"); return v == 1; },
                Set = delegate(OfflineWindows w, bool on)
                {
                    if (on) w.Set(Sys(w), @"Setup\MoSetup", RegVal.Dword("AllowUpgradesWithUnsupportedTPMOrCPU", 1));
                    else w.DeleteValue(Sys(w), @"Setup\MoSetup", "AllowUpgradesWithUnsupportedTPMOrCPU");
                }
            });

            l.Add(Dword(Updates, "Don't restart for updates while someone is signed in",
                "Windows waits for the user to restart instead of restarting on its own.",
                false, @"Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoRebootWithLoggedOnUsers", 1, null, false));
            l.Add(Dword(Updates, "Skip driver updates from Windows Update",
                "Keeps the drivers you installed. Useful when an update keeps replacing a working driver with one that breaks.",
                false, @"Policies\Microsoft\Windows\WindowsUpdate", "ExcludeWUDriversInQualityUpdate", 1, null, false));

            l.Add(Dword(Privacy, "Turn off suggested apps and ads",
                "Stops Windows from installing promoted apps and showing tips (fully honoured on Enterprise and Education).",
                false, @"Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1, null, false));
            l.Add(Dword(Privacy, "Send only required diagnostic data",
                "The lowest diagnostic data level Windows Home and Pro accept.",
                false, @"Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 1, null, false));
            l.Add(Dword(Privacy, "Turn off OneDrive",
                "OneDrive no longer starts or syncs. Files already on this PC stay where they are.",
                false, @"Policies\Microsoft\Windows\OneDrive", "DisableFileSyncNGSC", 1, null, false));

            const string adv = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
            l.Add(UserDword("Show file name extensions", "report.pdf instead of report. Helps spot \"invoice.pdf.exe\".", adv, "HideFileExt", 0, 1, false));
            l.Add(UserDword("Show hidden files and folders", "Shows files Windows and apps mark as hidden.", adv, "Hidden", 1, 2, false));
            l.Add(new Tweak
            {
                Group = Explorer, Title = "Classic right-click menu", PerUser = true,
                Hint = "Windows 11: the full menu right away, without \"Show more options\".",
                Get = delegate(OfflineWindows w)
                {
                    bool? all = null;
                    foreach (HiveInfo u in w.Users)
                    {
                        HiveInfo c = w.ClassesOf(u);
                        if (c == null) continue;
                        bool on = w.KeyExists(c, ClassicMenu);
                        all = all == null ? on : all.Value && on;
                    }
                    return all;
                },
                Set = delegate(OfflineWindows w, bool on)
                {
                    foreach (HiveInfo u in w.Users)
                    {
                        HiveInfo c = w.ClassesOf(u);
                        if (c == null) continue;
                        if (on) w.Set(c, ClassicMenu, RegVal.Str("", ""));
                        else w.DeleteKey(c, RegStore.Parent(ClassicMenu));
                    }
                }
            });
            return l;
        }

        private const string ClassicMenu = @"CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32";
    }

    // ---- services and drivers --------------------------------------------------------------------------------------

    internal sealed class OfflineService
    {
        public string Key, Display, Description = "", ImagePath = "", File, Company = "", Group = "";
        public int Type, Start;
        public bool Delayed;
        public bool IsDriver { get { return (Type & 0x0F) != 0 && (Type & 0x30) == 0; } }
        public bool IsMicrosoft { get { return Company.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0; } }

        public string StartText { get { return StartName(Start, Delayed); } }

        public static string StartName(int start, bool delayed)
        {
            switch (start)
            {
                case 0: return "Boot";
                case 1: return "System";
                case 2: return delayed ? "Automatic (delayed)" : "Automatic";
                case 3: return "Manual";
                case 4: return "Disabled";
                default: return start.ToString(CultureInfo.InvariantCulture);
            }
        }

        // Drivers whose loss stops Windows from starting.
        public bool Critical
        {
            get
            {
                if (Start <= 1 && IsDriver && IsMicrosoft) return true;
                foreach (string k in new[] { "disk", "volmgr", "volsnap", "partmgr", "NTFS", "storahci", "stornvme", "pci", "acpi", "Wof", "FltMgr", "CNG", "KSecDD", "mountmgr", "RpcSs", "DcomLaunch", "LSM", "BrokerInfrastructure", "Power", "PlugPlay", "EventLog", "ProfSvc", "Winmgmt", "SamSs" })
                    if (string.Equals(Key, k, StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
        }
    }

    internal static class OfflineServices
    {
        public static string Root(OfflineWindows w) { return w.Ccs + @"\Services"; }

        public static List<OfflineService> List(OfflineWindows w, Action<int, int> progress)
        {
            List<OfflineService> l = new List<OfflineService>();
            HiveInfo sys = w.Hive(HiveKind.System);
            List<string> keys = w.SubKeys(sys, Root(w));
            int n = 0;
            foreach (string k in keys)
            {
                n++;
                if (progress != null && n % 25 == 0) progress(n, keys.Count);
                string p = Root(w) + "\\" + k;
                uint? type = w.Dword(sys, p, "Type"), start = w.Dword(sys, p, "Start");
                if (type == null || start == null) continue;
                if ((type.Value & 0x3F) == 0) continue;   // adapters, recognizers, etc.
                OfflineService s = new OfflineService { Key = k, Type = (int)type.Value, Start = (int)start.Value };
                s.Delayed = w.Dword(sys, p, "DelayedAutostart") == 1;
                s.Display = Indirect(w, w.String(sys, p, "DisplayName")) ?? k;
                s.Description = Indirect(w, w.String(sys, p, "Description")) ?? "";
                s.ImagePath = w.String(sys, p, "ImagePath") ?? "";
                s.Group = w.String(sys, p, "Group") ?? "";
                s.File = ExeOf(w, s.ImagePath, s.IsDriver ? k : null);
                s.Company = CompanyOf(s.File);
                l.Add(s);
            }
            l.Sort(delegate(OfflineService a, OfflineService b) { return string.Compare(a.Display, b.Display, StringComparison.CurrentCultureIgnoreCase); });
            return l;
        }

        public static void SetStart(OfflineWindows w, OfflineService s, int start, bool delayed)
        {
            HiveInfo sys = w.Hive(HiveKind.System);
            string p = Root(w) + "\\" + s.Key;
            w.Batch(s.Display + ": " + OfflineService.StartName(start, delayed), w.ShortPath(sys, p), delegate
            {
                w.Set(sys, p, RegVal.Dword("Start", (uint)start));
                if (start == 2) w.Set(sys, p, RegVal.Dword("DelayedAutostart", delayed ? 1u : 0u));
            });
            s.Start = start; s.Delayed = start == 2 && delayed;
        }

        // "@%SystemRoot%\system32\x.dll,-100" read from that Windows' own files.
        public static string Indirect(OfflineWindows w, string s)
        {
            if (string.IsNullOrEmpty(s) || s[0] != '@') return s;
            if (w.Store is MemStore) return null;
            string body = s.Substring(1);
            int comma = body.LastIndexOf(',');
            if (comma < 0) return null;
            string file = w.MapPath(body.Substring(0, comma));
            if (file == null) return null;
            StringBuilder sb = new StringBuilder(1024);
            try { if (SHLoadIndirectString("@" + file + body.Substring(comma), sb, sb.Capacity, IntPtr.Zero) == 0) return sb.ToString(); }
            catch (Exception) { }
            return null;
        }

        // The program behind an ImagePath / Run command, as a path on the offline drive.
        public static string ExeOf(OfflineWindows w, string cmd, string driverName)
        {
            if (string.IsNullOrEmpty(cmd))
                return driverName == null ? null : w.MapPath(@"C:\Windows\System32\drivers\" + driverName + ".sys");
            string c = cmd.Trim();
            string exe;
            if (c.StartsWith("\"")) { int e = c.IndexOf('"', 1); exe = e > 0 ? c.Substring(1, e - 1) : c.Trim('"'); }
            else
            {
                int i = c.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (i < 0) i = c.IndexOf(".sys", StringComparison.OrdinalIgnoreCase);
                exe = i > 0 ? c.Substring(0, i + 4) : c.Split(' ')[0];
            }
            return w.MapPath(exe);
        }

        internal static Func<string, string> CompanyLookup;   // previews

        public static string CompanyOf(string file)
        {
            if (CompanyLookup != null) return CompanyLookup(file) ?? "";
            try
            {
                if (file == null || !System.IO.File.Exists(file)) return "";
                return FileVersionInfo.GetVersionInfo(file).CompanyName ?? "";
            }
            catch (Exception) { return ""; }
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int SHLoadIndirectString(string source, StringBuilder outBuf, int size, IntPtr reserved);
    }

    // ---- programs that start with Windows -------------------------------------------------------------------------

    internal sealed class StartupItem
    {
        public string Name, Command, Where, Company = "", Kind;   // Kind: run, runonce, folder, shell, ifeo
        public HiveInfo Hive;
        public string Path, ApprovedPath, File;   // registry key (or folder) / its StartupApproved key / program
        public bool Enabled = true, Suspicious;
        public string Warning;
    }

    internal static class OfflineStartup
    {
        private const string Run = @"Microsoft\Windows\CurrentVersion\Run", RunOnce = @"Microsoft\Windows\CurrentVersion\RunOnce",
                             Approved = @"Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
        public const string Winlogon = @"Microsoft\Windows NT\CurrentVersion\Winlogon", Ifeo = @"Microsoft\Windows NT\CurrentVersion\Image File Execution Options";

        public static List<StartupItem> List(OfflineWindows w)
        {
            List<StartupItem> l = new List<StartupItem>();
            HiveInfo sw = w.Hive(HiveKind.Software);
            AddRun(w, l, sw, Run, Approved + "\\Run", "All accounts", "run");
            AddRun(w, l, sw, @"WOW6432Node\" + Run, Approved + "\\Run32", "All accounts (32-bit)", "run");
            AddRun(w, l, sw, RunOnce, null, "All accounts, once", "runonce");
            AddFolder(w, l, sw, Path.Combine(w.Root, @"ProgramData\Microsoft\Windows\Start Menu\Programs\Startup"), "All accounts");
            foreach (HiveInfo u in w.Users)
            {
                if (u.Kind == HiveKind.DefaultUser) continue;
                AddRun(w, l, u, "Software\\" + Run, "Software\\" + Approved + "\\Run", u.UserName, "run");
                AddRun(w, l, u, "Software\\" + RunOnce, null, u.UserName + ", once", "runonce");
                string dir = u.File == null ? null : Path.GetDirectoryName(u.File);
                if (dir != null) AddFolder(w, l, u, Path.Combine(dir, @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup"), u.UserName);
            }

            // Sign-in shell: explorer.exe and userinit.exe unless something replaced them.
            string shell = w.String(sw, Winlogon, "Shell"), userinit = w.String(sw, Winlogon, "Userinit");
            if (shell != null && !shell.Trim().Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
                l.Add(new StartupItem { Name = "Windows shell (Winlogon)", Command = shell, Where = "All accounts", Kind = "shell", Hive = sw, Path = Winlogon, Suspicious = true,
                    Warning = "Windows starts \"" + shell + "\" instead of only explorer.exe at sign-in.", File = OfflineServices.ExeOf(w, shell, null) });
            if (userinit != null && !IsDefaultUserinit(userinit))
                l.Add(new StartupItem { Name = "Sign-in program (Userinit)", Command = userinit, Where = "All accounts", Kind = "userinit", Hive = sw, Path = Winlogon, Suspicious = true,
                    Warning = "Something was added to Userinit, which runs at every sign-in.", File = OfflineServices.ExeOf(w, userinit.Split(',')[0], null) });
            // "Debugger" on a program: Windows runs the debugger instead (sethc.exe / utilman.exe tricks, blocked tools).
            foreach (string exe in w.SubKeys(sw, Ifeo))
            {
                string dbg = w.String(sw, Ifeo + "\\" + exe, "Debugger");
                if (string.IsNullOrEmpty(dbg)) continue;
                l.Add(new StartupItem { Name = exe + " is redirected", Command = dbg, Where = "All accounts", Kind = "ifeo", Hive = sw, Path = Ifeo + "\\" + exe, Suspicious = true,
                    Warning = "Starting " + exe + " runs \"" + dbg + "\" instead.", File = OfflineServices.ExeOf(w, dbg, null) });
            }
            foreach (StartupItem i in l)
            {
                if (i.File == null) i.File = OfflineServices.ExeOf(w, i.Command, null);
                i.Company = OfflineServices.CompanyOf(i.File);
            }
            return l;
        }

        private static bool IsDefaultUserinit(string s)
        {
            string t = s.Trim().TrimEnd(',').Trim();
            return t.EndsWith("\\system32\\userinit.exe", StringComparison.OrdinalIgnoreCase) || t.Equals("userinit.exe", StringComparison.OrdinalIgnoreCase);
        }

        private static void AddRun(OfflineWindows w, List<StartupItem> l, HiveInfo h, string path, string approved, string where, string kind)
        {
            foreach (RegVal v in w.Values(h, path))
            {
                if (v.Name.Length == 0) continue;
                StartupItem i = new StartupItem { Name = v.Name, Command = v.AsString() ?? "", Where = where, Kind = kind, Hive = h, Path = path, ApprovedPath = approved };
                if (approved != null) i.Enabled = IsEnabled(w.Get(h, approved, v.Name));
                l.Add(i);
            }
        }

        private static void AddFolder(OfflineWindows w, List<StartupItem> l, HiveInfo h, string dir, string where)
        {
            string approved = (h.IsUser ? "Software\\" : "") + Approved + "\\StartupFolder";
            try
            {
                if (!Directory.Exists(dir)) return;
                foreach (string f in Directory.GetFiles(dir))
                {
                    string n = Path.GetFileName(f);
                    if (n.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                    l.Add(new StartupItem { Name = Path.GetFileNameWithoutExtension(f), Command = f, Where = where + " (Startup folder)", Kind = "folder", Hive = h, Path = dir,
                        ApprovedPath = approved, Enabled = IsEnabled(w.Get(h, approved, n)), File = f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? f : null });
                }
            }
            catch (Exception) { }
        }

        // StartupApproved data: first byte even (02 / 06) = enabled, odd (03 / 07) = disabled by the user.
        private static bool IsEnabled(RegVal v) { return v == null || v.Data.Length == 0 || (v.Data[0] & 1) == 0; }

        public static void SetEnabled(OfflineWindows w, StartupItem i, bool on)
        {
            if (i.ApprovedPath == null) throw new InvalidOperationException("This entry can only be removed.");
            string name = i.Kind == "folder" ? System.IO.Path.GetFileName(i.Command) : i.Name;
            byte[] d = new byte[12];
            d[0] = (byte)(on ? 2 : 3);
            if (!on) Buffer.BlockCopy(BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()), 0, d, 4, 8);
            w.Batch((on ? "Enable " : "Disable ") + i.Name + " at startup", i.Where, delegate { w.Set(i.Hive, i.ApprovedPath, RegVal.Bin(name, d)); });
            i.Enabled = on;
        }

        // Run / RunOnce: remove the value. Shell / Userinit: back to Windows' own. Debugger: remove it.
        public static void Fix(OfflineWindows w, StartupItem i)
        {
            switch (i.Kind)
            {
                case "run":
                case "runonce":
                    w.Batch("Remove " + i.Name + " from startup", i.Where, delegate
                    {
                        w.DeleteValue(i.Hive, i.Path, i.Name);
                        if (i.ApprovedPath != null) w.DeleteValue(i.Hive, i.ApprovedPath, i.Name);
                    });
                    break;
                case "shell": w.Batch("Reset the Windows shell to explorer.exe", "Winlogon", delegate { w.Set(i.Hive, i.Path, RegVal.Str("Shell", "explorer.exe")); }); break;
                case "userinit": w.Batch("Reset Userinit", "Winlogon", delegate { w.Set(i.Hive, i.Path, RegVal.Str("Userinit", "C:\\Windows\\system32\\userinit.exe,")); }); break;
                case "ifeo": w.Batch("Remove the redirect of " + RegStore.Leaf(i.Path), "Image File Execution Options", delegate { w.DeleteValue(i.Hive, i.Path, "Debugger"); }); break;
                default: throw new InvalidOperationException("Startup-folder items: disable them instead (the file stays).");
            }
        }
    }
}
