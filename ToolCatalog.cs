using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows.Forms;

namespace DriveCloner
{
    // One list of everything the rescue USB offers, by category, Strelec-style: DriveCloner's own features, the
    // free tools a Win10XPE build carries, Windows' own tools, and whatever the user adds. The same list feeds the
    // "All tools" page in the app and the categorized Start menu that "DriveCloner.exe /startmenu" builds.
    //
    // Adding something (other features slot in here):
    //  - a DriveCloner feature: one Feature(...) line in Features() below. Target is "page:<tab title>" (opens that
    //    page), "click:<button text>" (opens the button's page and presses it) or "action:<name>" (MainForm's handler).
    //    Entries whose page / button / handler doesn't exist in this build are simply not shown.
    //  - a free tool: one Known(...) line in KnownTools(): it is shown only when its program is found.
    //  - without code: lines in "tools-menu.txt" next to DriveCloner.exe, or programs in an "extra-tools" folder.
    internal sealed class ToolEntry
    {
        public string Category = "", Name = "", Hint = "", Glyph = "tools", Target = "", Exe, Args = "";
        public Color Color = Icons.Slate;
        public bool IsFeature { get { return Exe == null; } }
    }

    internal static class ToolCatalog
    {
        public const string Backup = "Backup & Restore", Disks = "Disk Tools", Accounts = "Passwords & Accounts",
                            Network = "Network & Remote", Boot = "Boot & Recovery", Settings = "Registry & Settings", Drivers = "Drivers", Utilities = "Utilities";

        // Display order. A category that is not here (from tools-menu.txt) is shown after these.
        public static readonly string[] Categories = { Backup, Disks, Accounts, Network, Boot, Settings, Drivers, Utilities };

        public static Color CategoryColor(string c)
        {
            switch (c)
            {
                case Backup: return Icons.Green;
                case Disks: return Icons.Purple;
                case Accounts: return Icons.Red;
                case Network: return Icons.Blue;
                case Boot: return Icons.Pink;
                case Drivers: return Icons.Teal;
                case Settings: return Icons.Blue;
                default: return Icons.Slate;
            }
        }

        public static string CategoryGlyph(string c)
        {
            switch (c)
            {
                case Backup: return "backup";
                case Disks: return "disk";
                case Accounts: return "user";
                case Network: return "globe";
                case Boot: return "usb";
                case Drivers: return "chip";
                case Settings: return "registry";
                default: return "tools";
            }
        }

        private static ToolEntry Feature(string cat, string name, string glyph, Color color, string target, string hint)
        {
            return new ToolEntry { Category = cat, Name = name, Glyph = glyph, Color = color, Target = target, Hint = hint };
        }

        // DriveCloner's own features.
        public static List<ToolEntry> Features()
        {
            List<ToolEntry> l = new List<ToolEntry>();
            l.Add(Feature(Backup, "Back up a drive", "backup", Icons.Green, "page:Back up a drive", "Save a whole drive, or just Windows, into one file"));
            l.Add(Feature(Backup, "Scheduled backups", "clock", Icons.Teal, "page:Scheduled backups", "Back up automatically on a schedule"));
            l.Add(Feature(Backup, "Restore a backup", "restore", Icons.Orange, "page:Restore a backup", "Put a backup back onto a drive"));
            l.Add(Feature(Backup, "Restore single files", "restore", Icons.Orange, "click:Restore files...", "Copy files out of a backup"));
            l.Add(Feature(Backup, "Recover deleted files", "recover", Icons.Green, "action:undelete", "Get back files deleted from a drive or USB stick"));
            l.Add(Feature(Backup, "Copy drive to drive", "clone", Icons.Purple, "page:Copy drive to drive", "Sector by sector, so the copy boots"));
            l.Add(Feature(Backup, "Verify a backup", "backup", Icons.Green, "click:Verify against checksum...", "Check a backup against its checksum"));
            l.Add(Feature(Backup, "Image from a VM", "vm", Icons.Teal, "page:Image from a VM", "Sysprep a Hyper-V VM and capture it"));
            l.Add(Feature(Backup, "Generalize for imaging", "backup", Icons.Green, "action:generalize", "Sysprep a Windows, then capture it to a .wim"));
            l.Add(Feature(Disks, "Unlock a BitLocker drive", "disk", Icons.Purple, "click:Unlock a BitLocker drive...", "With the password or recovery key"));
            l.Add(Feature(Disks, "Convert an image to VHDX", "disk", Icons.Purple, "click:Convert image to dynamic VHDX...", "Make a disk image usable in a VM"));
            l.Add(Feature(Accounts, "Accounts & recovery", "user", Icons.Red, "page:Recovery & Accounts", "Local accounts of this or another Windows"));
            l.Add(Feature(Accounts, "Reset a Windows password", "user", Icons.Red, "click:Reset Offline Password...", "For a Windows that is not running"));
            l.Add(Feature(Accounts, "New machine SID", "user", Icons.Red, "click:New Machine SID...", "Give a cloned Windows its own identity"));
            l.Add(Feature(Accounts, "Smart App Control", "shield", Icons.Blue, "action:sac", "Turn Smart App Control off or on"));
            l.Add(Feature(Utilities, "Scan for viruses", "shield", Icons.Green, "click:Scan a drive for viruses...", "ClamAV or Defender on a Windows that is not running"));
            l.Add(Feature(Network, "Connect to Wi-Fi", "wifi3", Icons.Blue, "action:wifi", "Join a wireless network"));
            l.Add(Feature(Network, "Remote access", "remote", Icons.Blue, "click:Remote access...", "Let someone help on this PC"));
            l.Add(Feature(Boot, "Make a boot USB", "usb", Icons.Pink, "page:Boot USB (multi-boot)", "Multi-boot USB with Ventoy and this rescue"));
            l.Add(Feature(Boot, "Boot on new hardware", "usb", Icons.Pink, "click:Make Windows bootable on new hardware...", "Fix a restored Windows for another PC"));
            l.Add(Feature(Boot, "Repair Legacy (MBR) boot", "usb", Icons.Pink, "click:Set / repair Legacy (MBR) boot...", "Rewrite the boot code of an MBR disk"));
            l.Add(Feature(Boot, "Fix a bad update", "update", Icons.Pink, "action:updatefix", "Remove the update or driver that broke Windows"));
            l.Add(Feature(Boot, "Why did it crash?", "bug", Icons.Pink, "action:crashes", "What the blue screen dumps say"));
            l.Add(Feature(Boot, "Repair Windows startup", "usb", Icons.Pink, "click:Repair Windows startup...", "Fix a Windows that no longer starts"));
            l.Add(Feature(Boot, "Restore WIM to a VHDX", "vm", Icons.Teal, "click:Restore WIM to a bootable VHDX (for a VM)...", "Boot a backup in a VM"));
            l.Add(Feature(Settings, "Quick fixes", "wand", Icons.Blue, "action:quickfixes", "One-switch repairs for the installed Windows"));
            l.Add(Feature(Settings, "Group Policy editor", "policy", Icons.Blue, "action:gpedit", "gpedit for the installed Windows, Home too"));
            l.Add(Feature(Settings, "Registry editor", "registry", Icons.Blue, "action:regedit", "Edit the installed Windows' registry, with undo"));
            l.Add(Feature(Settings, "Services & drivers", "services", Icons.Blue, "action:services", "Turn off a service or driver that breaks startup"));
            l.Add(Feature(Settings, "Hosts, proxy & DNS", "globe", Icons.Blue, "action:netsettings", "Fix \"no internet\" left by malware or an old setup"));
            l.Add(Feature(Settings, "Startup apps", "startup", Icons.Blue, "action:startupapps", "Stop programs, and malware, starting with Windows"));
            l.Add(Feature(Drivers, "Driver pack", "chip", Icons.Teal, "click:Driver pack...", "Drivers for almost any PC, loaded at boot"));
            l.Add(Feature(Drivers, "Load network drivers", "netcard", Icons.Teal, "action:loaddrivers", "Borrow this PC's network drivers"));
            l.Add(Feature(Utilities, "Other DriveCloner tools", "tools", Icons.Slate, "page:Tools", "Checksums, conversions and more"));
            return l;
        }

        private sealed class Known { public string Category, Name, Hint, File; public string[] Alt; }

        private static Known K(string cat, string name, string file, string hint, params string[] alt)
        {
            return new Known { Category = cat, Name = name, File = file, Hint = hint, Alt = alt };
        }

        // Proven free tools (most are Win10XPE plugins). Each is shown only when its program is found.
        private static List<Known> KnownTools()
        {
            List<Known> l = new List<Known>();
            l.Add(K(Disks, "TestDisk", "testdisk_win.exe", "Find and repair lost partitions"));
            l.Add(K(Disks, "WinDirStat", "windirstat.exe", "What fills up a drive"));
            l.Add(K(Disks, "CrystalDiskInfo", "DiskInfo64.exe", "Drive health (S.M.A.R.T.)", "DiskInfo32.exe", "DiskInfo.exe"));
            l.Add(K(Disks, "HxD hex editor", "HxD.exe", "Raw disk and file editor", "HxD64.exe"));
            l.Add(K(Boot, "PhotoRec", "qphotorec_win.exe", "Recover deleted files", "photorec_win.exe"));
            l.Add(K(Boot, "Ventoy", "Ventoy2Disk.exe", "Make a multi-boot USB"));
            l.Add(K(Boot, "EasyBCD", "EasyBCD.exe", "Edit the Windows boot menu"));
            l.Add(K(Drivers, "Snappy Driver Installer", "SDIO_x64_R*.exe", "Drivers for almost any PC", "SDI_x64*.exe", "SDIO_R*.exe", "SDI*.exe"));
            l.Add(K(Network, "PuTTY", "putty.exe", "SSH and serial terminal"));
            l.Add(K(Network, "WinSCP", "WinSCP.exe", "Copy files over SFTP / FTP"));
            l.Add(K(Network, "Firefox", "firefox.exe", "Web browser"));
            l.Add(K(Network, "Chromium", "chrome.exe", "Web browser"));
            l.Add(K(Utilities, "Explorer++", "Explorer++.exe", "File manager"));
            l.Add(K(Utilities, "7-Zip", "7zFM.exe", "Open and make archives"));
            l.Add(K(Utilities, "Notepad++", "notepad++.exe", "Text editor"));
            l.Add(K(Utilities, "Process Explorer", "procexp64.exe", "What is running", "procexp.exe"));
            l.Add(K(Utilities, "BGInfo", "BGInfo64.exe", "PC details on the desktop", "BGInfo.exe"));
            return l;
        }

        // Windows' own tools (present in WinPE and in Windows).
        private static List<ToolEntry> WindowsTools()
        {
            List<ToolEntry> l = new List<ToolEntry>();
            string s = Environment.SystemDirectory;
            Action<string, string, string, string, string> add = delegate(string cat, string name, string file, string args, string hint)
            {
                string p = Path.Combine(s, file);
                if (File.Exists(p)) l.Add(new ToolEntry { Category = cat, Name = name, Exe = p, Args = args, Hint = hint });
            };
            add(Disks, "DiskPart", "cmd.exe", "/k diskpart", "Microsoft's partition tool");
            add(Disks, "Disk Management", "diskmgmt.msc", "", "Partitions and drive letters");
            add(Boot, "Startup repair (bootrec)", "cmd.exe", "/k echo bootrec /fixmbr  /fixboot  /rebuildbcd   -   bcdboot C:\\Windows", "Boot repair commands");
            add(Utilities, "Command Prompt", "cmd.exe", "/k cd /d %SystemDrive%\\", "");
            add(Utilities, "PowerShell", @"WindowsPowerShell\v1.0\powershell.exe", "-NoLogo", "");
            add(Utilities, "Regedit (Microsoft)", "regedit.exe", "", "Windows' own registry editor");
            add(Utilities, "Notepad", "notepad.exe", "", "");
            add(Utilities, "Task Manager", "taskmgr.exe", "", "");
            return l;
        }

        public static string AppDir { get { return Path.GetDirectoryName(Application.ExecutablePath) ?? "."; } }

        // Program folders to look in: Program Files (Win10XPE puts its plugins there), extra-tools next to the app,
        // and a DriveCloner-tools folder on any drive's root (tools added to the USB stick without a rebuild).
        public static List<string> ToolRoots()
        {
            List<string> roots = new List<string>();
            Action<string> add = delegate(string d)
            {
                if (string.IsNullOrEmpty(d) || !Directory.Exists(d)) return;
                foreach (string r in roots) if (string.Equals(r.TrimEnd('\\'), d.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
                roots.Add(d);
            };
            add(Path.Combine(AppDir, "extra-tools"));
            add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            add(Environment.GetEnvironmentVariable("ProgramW6432"));
            add(Environment.GetEnvironmentVariable("ProgramFiles(x86)"));
            try { add(Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\", "Program Files")); }
            catch (Exception) { }
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try { if (d.DriveType != DriveType.CDRom && d.DriveType != DriveType.Network && d.IsReady) add(Path.Combine(d.RootDirectory.FullName, "DriveCloner-tools")); }
                catch (Exception) { }
            }
            return roots;
        }

        // The file name (may contain *) in a root, up to three folders down. Never throws.
        private static string Find(string root, string pattern, int depth)
        {
            try
            {
                string[] hit = Directory.GetFiles(root, pattern);
                if (hit.Length > 0) return hit[0];
                if (depth <= 0) return null;
                foreach (string d in Directory.GetDirectories(root))
                {
                    string n = Path.GetFileName(d);
                    if (n.StartsWith("Windows", StringComparison.OrdinalIgnoreCase) && root.EndsWith("Program Files", StringComparison.OrdinalIgnoreCase)) continue;
                    string f = Find(d, pattern, depth - 1);
                    if (f != null) return f;
                }
            }
            catch (Exception) { }
            return null;
        }

        // Everything available here, sorted by category order then name. featureAvailable decides which DriveCloner
        // features this build has (null: all). Scans folders, so call it off the UI thread.
        public static List<ToolEntry> All(Predicate<ToolEntry> featureAvailable)
        {
            List<ToolEntry> l = new List<ToolEntry>();
            foreach (ToolEntry f in Features()) if (featureAvailable == null || featureAvailable(f)) l.Add(f);
            l.AddRange(WindowsTools());
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<string> roots = ToolRoots();
            foreach (Known k in KnownTools())
            {
                string found = null;
                List<string> pats = new List<string> { k.File };
                pats.AddRange(k.Alt);
                foreach (string pat in pats)
                {
                    foreach (string r in roots) { found = Find(r, pat, 3); if (found != null) break; }
                    if (found != null) break;
                }
                if (found != null && seen.Add(found)) l.Add(new ToolEntry { Category = k.Category, Name = k.Name, Exe = found, Hint = k.Hint });
            }
            ReadMenuFile(Path.Combine(AppDir, "tools-menu.txt"), l, seen);
            ScanExtraTools(Path.Combine(AppDir, "extra-tools"), l, seen);
            l.Sort(delegate(ToolEntry a, ToolEntry b)
            {
                int c = Order(a.Category).CompareTo(Order(b.Category));
                if (c == 0) c = string.Compare(a.Category, b.Category, StringComparison.OrdinalIgnoreCase);
                if (c == 0) c = (a.IsFeature ? 0 : 1).CompareTo(b.IsFeature ? 0 : 1);   // DriveCloner's own first
                return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            return l;
        }

        private static int Order(string cat) { int i = Array.IndexOf(Categories, cat); return i < 0 ? Categories.Length : i; }

        // tools-menu.txt:  Category | Name | program (relative to DriveCloner.exe, or full path) | arguments | hint
        private static void ReadMenuFile(string file, List<ToolEntry> l, HashSet<string> seen)
        {
            if (!File.Exists(file)) return;
            try
            {
                foreach (string raw in File.ReadAllLines(file))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    string[] p = line.Split('|');
                    if (p.Length < 3) continue;
                    string exe = Environment.ExpandEnvironmentVariables(p[2].Trim().Trim('"'));
                    if (!Path.IsPathRooted(exe)) exe = Path.Combine(AppDir, exe);
                    if (!File.Exists(exe) || !seen.Add(exe)) continue;
                    l.Add(new ToolEntry { Category = p[0].Trim().Length > 0 ? p[0].Trim() : Utilities, Name = p[1].Trim(), Exe = exe,
                                          Args = p.Length > 3 ? p[3].Trim() : "", Hint = p.Length > 4 ? p[4].Trim() : "" });
                }
            }
            catch (Exception) { }
        }

        // extra-tools: each sub-folder is one tool (its <folder>.exe, or its only program); sub-folders of a category
        // folder named like a category ("Disk Tools\MyTool") go into that category.
        private static void ScanExtraTools(string dir, List<ToolEntry> l, HashSet<string> seen)
        {
            if (!Directory.Exists(dir)) return;
            try
            {
                foreach (string d in Directory.GetDirectories(dir))
                {
                    string name = Path.GetFileName(d);
                    if (Order(name) < Categories.Length)
                    {
                        foreach (string t in Directory.GetDirectories(d)) AddFolderTool(t, name, l, seen);
                        foreach (string f in Directory.GetFiles(d, "*.exe")) if (seen.Add(f)) l.Add(new ToolEntry { Category = name, Name = Path.GetFileNameWithoutExtension(f), Exe = f });
                    }
                    else AddFolderTool(d, Utilities, l, seen);
                }
                foreach (string f in Directory.GetFiles(dir, "*.exe"))
                    if (seen.Add(f)) l.Add(new ToolEntry { Category = Utilities, Name = Path.GetFileNameWithoutExtension(f), Exe = f });
            }
            catch (Exception) { }
        }

        private static void AddFolderTool(string d, string cat, List<ToolEntry> l, HashSet<string> seen)
        {
            string name = Path.GetFileName(d);
            List<string> exes = new List<string>();
            try
            {
                foreach (string f in Directory.GetFiles(d, "*.exe"))
                {
                    string n = Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
                    if (n.Contains("unins") || n.Contains("setup") || n.Contains("update") || n.Contains("crash")) continue;
                    exes.Add(f);
                }
            }
            catch (Exception) { return; }
            string pick = exes.Count == 1 ? exes[0] : exes.Find(delegate(string f)
            {
                string n = Path.GetFileNameWithoutExtension(f);
                return n.Equals(name, StringComparison.OrdinalIgnoreCase) || n.Equals(name + "64", StringComparison.OrdinalIgnoreCase);
            });
            if (pick != null && seen.Add(pick)) l.Add(new ToolEntry { Category = cat, Name = name, Exe = pick });
        }

        public static void StartProgram(ToolEntry e)
        {
            string args = Environment.ExpandEnvironmentVariables(e.Args ?? "");
            ProcessStartInfo psi;
            if (e.Exe.EndsWith(".msc", StringComparison.OrdinalIgnoreCase))
                psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mmc.exe"), "\"" + e.Exe + "\" " + args);
            else psi = new ProcessStartInfo(e.Exe, args);
            psi.UseShellExecute = false;
            psi.WorkingDirectory = Path.GetDirectoryName(e.Exe) ?? Environment.SystemDirectory;
            Process.Start(psi);
        }

        // ---- the categorized Start menu (rescue USB) -----------------------------------------------------------

        // Writes one Start menu folder per category with a shortcut per entry. DriveCloner features point at
        // "DriveCloner.exe /open:<target>". Returns the number of shortcuts written.
        public static int BuildStartMenu(Predicate<ToolEntry> featureAvailable)
        {
            string programs = null;
            try { programs = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms); } catch (Exception) { }
            if (string.IsNullOrEmpty(programs))
                try { programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs); } catch (Exception) { }
            if (string.IsNullOrEmpty(programs)) return 0;
            int n = 0;
            foreach (ToolEntry e in All(featureAvailable))
            {
                try
                {
                    string dir = Path.Combine(programs, Safe(e.Category));
                    Directory.CreateDirectory(dir);
                    string lnk = Path.Combine(dir, Safe(e.Name) + ".lnk");
                    if (e.IsFeature)
                        Shortcut.Create(lnk, Application.ExecutablePath, "/open:\"" + e.Target + "\"", AppDir, e.Hint, Application.ExecutablePath);
                    else
                        Shortcut.Create(lnk, e.Exe, e.Args, Path.GetDirectoryName(e.Exe), e.Hint, e.Exe.EndsWith(".msc") ? null : e.Exe);
                    n++;
                }
                catch (Exception) { }
            }
            try { SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); } catch (Exception) { }   // SHCNE_ASSOCCHANGED: refresh Start
            return n;
        }

        [DllImport("shell32.dll")] private static extern void SHChangeNotify(int eventId, int flags, IntPtr item1, IntPtr item2);

        private static string Safe(string s)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in s) sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '-' : c);
            return sb.ToString().Trim().TrimEnd('.');
        }
    }

    // Writes .lnk files through Windows' own ShellLink object (works wherever Explorer does, including Win10XPE).
    internal static class Shortcut
    {
        [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLinkObject { }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int max, IntPtr findData, int flags);
            void GetIDList(out IntPtr pidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int max);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int max);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int max);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
            void GetHotkey(out short hotkey);
            void SetHotkey(short hotkey);
            void GetShowCmd(out int showCmd);
            void SetShowCmd(int showCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int max, out int index);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, int reserved);
            void Resolve(IntPtr hwnd, int flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
        }

        public static void Create(string lnk, string target, string args, string workDir, string description, string icon)
        {
            IShellLinkW link = (IShellLinkW)new ShellLinkObject();
            try
            {
                link.SetPath(target);
                if (!string.IsNullOrEmpty(args)) link.SetArguments(args);
                if (!string.IsNullOrEmpty(workDir)) link.SetWorkingDirectory(workDir);
                if (!string.IsNullOrEmpty(description)) link.SetDescription(description);
                if (!string.IsNullOrEmpty(icon)) link.SetIconLocation(icon, 0);
                ((IPersistFile)link).Save(lnk, true);
            }
            finally { Marshal.FinalReleaseComObject(link); }
        }
    }
}
