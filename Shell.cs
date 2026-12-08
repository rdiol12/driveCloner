using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace DriveCloner
{
    // The rescue USB's Windows-style desktop ("DriveCloner.exe /shell"): a wallpaper with icons, a taskbar with Start,
    // open windows, network and clock, a Start menu, and a file manager (FileManager.cs). WinPE has no Explorer, so
    // without this the rescue environment is one app window on a black screen. Everything here is our own code; the
    // only outside programs it starts are the ones WinPE itself has (cmd, notepad, regedit...) and whatever the user put
    // in an "extra-tools" folder (see ShellCatalog).

    // One thing that can be started from the desktop, Start or the taskbar.
    internal sealed class ShellItem
    {
        public string Name = "", Path, Args, Category = "", Glyph, Hint = "";
        public Color Color = Icons.Blue;
        public Action Run;          // built-in action instead of a program
        public bool Pinned;         // shown on the taskbar and in Start's top grid
        private Bitmap icon; private int iconSize;

        public bool Available { get { return Run != null || (Path != null && File.Exists(Path)); } }

        // A tile with our own glyph for built-ins, the program's own icon for anything else.
        public Bitmap Icon(int size)
        {
            if (icon != null && iconSize == size) return icon;
            if (icon != null) icon.Dispose();
            iconSize = size;
            icon = new Bitmap(size, size);
            using (Graphics g = Graphics.FromImage(icon))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                Image own = Glyph == null && Path != null ? ShellIcons.ForFile(Path, size > 20) : null;
                if (own != null) g.DrawImage(own, 0, 0, size, size);
                else ShellGlyph.Tile(g, Glyph ?? "app", Color, new RectangleF(0, 0, size, size), size * 0.22f);
            }
            return icon;
        }

        public void Launch()
        {
            try
            {
                if (Run != null) { Run(); return; }
                ShellCatalog.Start(Path, Args, null);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not start " + Name + ":\r\n\r\n" + ex.Message, "DriveCloner", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    // What the desktop and Start offer: WinPE's own tools, DriveCloner's actions, and the user's extra tools.
    internal static class ShellCatalog
    {
        public const string ToolsFolderName = "extra-tools";     // next to DriveCloner.exe, copied into the image
        public const string UsbToolsFolderName = "DriveCloner-tools";   // on any drive's root, e.g. the Ventoy USB

        public static string AppDir { get { return System.IO.Path.GetDirectoryName(Application.ExecutablePath) ?? "."; } }
        public static string ImageToolsDir { get { return System.IO.Path.Combine(AppDir, ToolsFolderName); } }
        private static string Sys(string exe) { return System.IO.Path.Combine(Environment.SystemDirectory, exe); }

        public static bool Preview;   // screenshots on a PC without WinPE's programs: list them anyway

        public static List<ShellItem> BuiltIns()
        {
            List<ShellItem> l = new List<ShellItem>();
            l.Add(new ShellItem { Name = "DriveCloner", Path = Application.ExecutablePath, Glyph = "clone", Color = Icons.Blue, Pinned = true,
                                  Hint = "Back up, restore and copy drives" });
            l.Add(new ShellItem { Name = "File Explorer", Glyph = "folder", Color = Color.FromArgb(214, 150, 20), Pinned = true,
                                  Hint = "Browse, copy and delete files", Run = delegate { FileManager.Open(null); } });
            l.Add(new ShellItem { Name = "Command Prompt", Path = Sys("cmd.exe"), Args = "/k cd /d %SystemDrive%\\", Glyph = "cmd",
                                  Color = Color.FromArgb(72, 72, 72), Pinned = true });
            l.Add(new ShellItem { Name = "PowerShell", Path = Sys(@"WindowsPowerShell\v1.0\powershell.exe"), Args = "-NoLogo", Glyph = "ps",
                                  Color = Color.FromArgb(1, 36, 86) });
            l.Add(new ShellItem { Name = "Notepad", Path = Sys("notepad.exe"), Glyph = "note", Color = Icons.Teal });
            l.Add(new ShellItem { Name = "Registry Editor", Path = Sys("regedit.exe"), Glyph = "reg", Color = Icons.Purple,
                                  Hint = "Edit this environment's registry, or File > Load Hive for an installed Windows" });
            l.Add(new ShellItem { Name = "Task Manager", Path = Sys("taskmgr.exe"), Glyph = "task", Color = Icons.Green });
            l.Add(new ShellItem { Name = "DiskPart", Path = Sys("cmd.exe"), Args = "/k diskpart", Glyph = "disk", Color = Icons.Slate,
                                  Hint = "Microsoft's command-line partition tool" });
            l.Add(new ShellItem { Name = "Connect to Wi-Fi", Glyph = "wifi3", Color = Icons.Blue, Run = ConnectWifi });
            l.Add(new ShellItem { Name = "Load network drivers", Path = Application.ExecutablePath, Args = "/loaddrivers", Glyph = "ethernet",
                                  Color = Icons.Teal, Hint = "Opens DriveCloner and loads this PC's network drivers" });
            l.Add(new ShellItem { Name = "Extra tools folder", Glyph = "tools", Color = Icons.Orange,
                                  Hint = "Put your own portable programs here", Run = delegate { FileManager.Open(ToolsDirToOpen()); } });
            if (!Preview) l.RemoveAll(delegate(ShellItem i) { return !i.Available; });
            return l;
        }

        public static void ConnectWifi()
        {
            using (WifiForm f = new WifiForm()) { f.StartPosition = FormStartPosition.CenterScreen; f.ShowDialog(); }
            NetMonitor.Refresh();
        }

        private static string ToolsDirToOpen()
        {
            foreach (string r in ToolRoots()) return r;
            return ImageToolsDir;
        }

        // extra-tools in the image first, then DriveCloner-tools on the root of every other drive (so tools can be
        // added by copying them onto the USB stick, with no rebuild).
        public static List<string> ToolRoots()
        {
            List<string> roots = new List<string>();
            if (Directory.Exists(ImageToolsDir)) roots.Add(ImageToolsDir);
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.DriveType == DriveType.CDRom || d.DriveType == DriveType.Network || !d.IsReady) continue;
                    string p = System.IO.Path.Combine(d.RootDirectory.FullName, UsbToolsFolderName);
                    if (Directory.Exists(p)) roots.Add(p);
                }
                catch (Exception) { }
            }
            return roots;
        }

        public static List<ShellItem> ExtraTools()
        {
            List<ShellItem> l = new List<ShellItem>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in ToolRoots())
            {
                try { ScanRoot(root, l, seen); } catch (Exception) { }
            }
            l.Sort(delegate(ShellItem a, ShellItem b)
            {
                int c = string.Compare(a.Category, b.Category, StringComparison.OrdinalIgnoreCase);
                return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            return l;
        }

        private static readonly string[] Runnable = { ".exe", ".cmd", ".bat", ".com" };
        private static readonly string[] NotTheTool = { "unins", "uninst", "setup", "install", "update", "crash", "helper",
                                                         "report", "elevat", "register", "vcredist", "dotnet" };

        private static bool IsRunnable(string f)
        {
            string ext = System.IO.Path.GetExtension(f).ToLowerInvariant();
            return Array.IndexOf(Runnable, ext) >= 0;
        }

        private static bool LooksLikeHelper(string f)
        {
            string n = System.IO.Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
            foreach (string s in NotTheTool) if (n.Contains(s)) return true;
            return false;
        }

        // Rules, so most portable programs need no setup at all:
        //  - menu.txt in the folder, one line per entry:  Name | path\to\program.exe | arguments | Category
        //    (path relative to the folder; lines starting with # are notes). Programs it lists are not listed twice.
        //  - every .exe / .cmd / .bat directly in the folder is one entry.
        //  - a sub-folder with its own menu.txt lists what that file says (paths relative to the sub-folder).
        //  - every other sub-folder is one tool: its program is <folder name>.exe, or the 64-bit one, or the only one there
        //    (looking one level deeper too). When it holds several programs, each is listed under the folder's name.
        private static void ReadMenu(string dir, List<ShellItem> l, HashSet<string> seen)
        {
            string menu = System.IO.Path.Combine(dir, "menu.txt");
            if (File.Exists(menu))
            {
                string root = dir;
                foreach (string raw in File.ReadAllLines(menu))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    string[] p = line.Split('|');
                    if (p.Length < 2) continue;
                    string exe = p[1].Trim().Trim('"');
                    exe = Environment.ExpandEnvironmentVariables(exe);
                    if (!System.IO.Path.IsPathRooted(exe)) exe = System.IO.Path.Combine(root, exe);
                    if (!File.Exists(exe)) continue;
                    seen.Add(System.IO.Path.GetFullPath(exe));
                    l.Add(new ShellItem { Name = p[0].Trim(), Path = exe, Args = p.Length > 2 ? p[2].Trim() : null,
                                          Category = p.Length > 3 ? p[3].Trim() : "" });
                }
            }
        }

        private static void ScanRoot(string root, List<ShellItem> l, HashSet<string> seen)
        {
            ReadMenu(root, l, seen);
            foreach (string f in Directory.GetFiles(root))
            {
                if (!IsRunnable(f) || LooksLikeHelper(f) || !seen.Add(System.IO.Path.GetFullPath(f))) continue;
                l.Add(new ShellItem { Name = NiceName(f, System.IO.Path.GetFileNameWithoutExtension(f)), Path = f });
            }
            foreach (string d in Directory.GetDirectories(root))
            {
                string folder = System.IO.Path.GetFileName(d);
                if (folder.StartsWith(".") || folder.StartsWith("_")) continue;   // a way to hide a folder
                if (File.Exists(System.IO.Path.Combine(d, "menu.txt"))) { ReadMenu(d, l, seen); continue; }   // the tool says what to list
                List<string> found = Programs(d);
                if (found.Count == 0) foreach (string sub in SafeDirs(d)) found.AddRange(Programs(sub));
                found.RemoveAll(delegate(string f) { return seen.Contains(System.IO.Path.GetFullPath(f)); });
                if (found.Count == 0) continue;
                string pick = Pick(found, folder);
                if (pick != null)
                {
                    seen.Add(System.IO.Path.GetFullPath(pick));
                    l.Add(new ShellItem { Name = folder, Path = pick, Hint = pick });
                }
                else
                    foreach (string f in found)
                    {
                        seen.Add(System.IO.Path.GetFullPath(f));
                        l.Add(new ShellItem { Name = NiceName(f, System.IO.Path.GetFileNameWithoutExtension(f)), Path = f, Category = folder, Hint = f });
                    }
            }
        }

        private static IEnumerable<string> SafeDirs(string d)
        {
            try { return Directory.GetDirectories(d); } catch (Exception) { return new string[0]; }
        }

        private static List<string> Programs(string dir)
        {
            List<string> l = new List<string>();
            try
            {
                foreach (string f in Directory.GetFiles(dir))
                    if (System.IO.Path.GetExtension(f).Equals(".exe", StringComparison.OrdinalIgnoreCase) && !LooksLikeHelper(f)) l.Add(f);
            }
            catch (Exception) { }
            return l;
        }

        private static string Pick(List<string> found, string folder)
        {
            if (found.Count == 1) return found[0];
            string key = folder.ToLowerInvariant().Replace(" ", "").Replace("-", "").Replace("_", "");
            foreach (string f in found)
            {
                string n = System.IO.Path.GetFileNameWithoutExtension(f).ToLowerInvariant().Replace(" ", "").Replace("-", "").Replace("_", "");
                if (n == key || n == key + "64" || n == key + "x64" || n == key + "portable") return f;
            }
            List<string> x64 = found.FindAll(delegate(string f)
            {
                string n = System.IO.Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
                return n.EndsWith("64") || n.Contains("x64") || n.Contains("_64");
            });
            if (Environment.Is64BitOperatingSystem && x64.Count == 1 && found.Count == 2) return x64[0];
            if (!Environment.Is64BitOperatingSystem && x64.Count == 1 && found.Count == 2) return found.Find(delegate(string f) { return f != x64[0]; });
            return null;
        }

        private static string NiceName(string file, string fallback)
        {
            try
            {
                string d = FileVersionInfo.GetVersionInfo(file).FileDescription;
                if (!string.IsNullOrEmpty(d)) { d = d.Trim(); if (d.Length >= 3 && d.Length <= 40) return d; }
            }
            catch (Exception) { }
            return fallback;
        }

        // Starts a program. Scripts go through cmd so they get a window; everything else runs directly.
        public static void Start(string path, string args, string workDir)
        {
            string a = args == null ? "" : Environment.ExpandEnvironmentVariables(args);
            string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            ProcessStartInfo psi;
            if (ext == ".cmd" || ext == ".bat")
                psi = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/k \"\"" + path + "\" " + a + "\"");
            else
                psi = new ProcessStartInfo(path, a);
            psi.UseShellExecute = false;
            psi.WorkingDirectory = workDir ?? System.IO.Path.GetDirectoryName(path) ?? Environment.SystemDirectory;
            Process.Start(psi);
        }
    }

    // File and window icons from Windows itself (SHGetFileInfo works in WinPE), cached per file type.
    internal static class ShellIcons
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon; public int iIcon; public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(string path, uint attr, ref SHFILEINFO info, uint size, uint flags);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);

        private const uint SHGFI_ICON = 0x100, SHGFI_LARGEICON = 0x0, SHGFI_SMALLICON = 0x1, SHGFI_USEFILEATTRIBUTES = 0x10,
                           SHGFI_TYPENAME = 0x400, FILE_ATTRIBUTE_NORMAL = 0x80, FILE_ATTRIBUTE_DIRECTORY = 0x10;

        private static readonly Dictionary<string, Image> cache = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);

        // Programs and icon files keep their own icon; other files share their type's icon. Null when Windows has none.
        public static Image ForFile(string path, bool large)
        {
            string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            bool own = ext == ".exe" || ext == ".ico" || ext == ".lnk";
            string key = (large ? "L" : "S") + (own ? path : ext);
            Image img;
            if (cache.TryGetValue(key, out img)) return img;
            img = null;
            try
            {
                SHFILEINFO fi = new SHFILEINFO();
                uint flags = SHGFI_ICON | (large ? SHGFI_LARGEICON : SHGFI_SMALLICON) | (own ? 0 : SHGFI_USEFILEATTRIBUTES);
                SHGetFileInfo(own ? path : "x" + ext, FILE_ATTRIBUTE_NORMAL, ref fi, (uint)Marshal.SizeOf(fi), flags);
                if (fi.hIcon != IntPtr.Zero)
                {
                    using (Icon i = System.Drawing.Icon.FromHandle(fi.hIcon)) img = i.ToBitmap();
                    DestroyIcon(fi.hIcon);
                }
            }
            catch (Exception) { }
            if (img == null && own)
            {
                try { using (Icon i = System.Drawing.Icon.ExtractAssociatedIcon(path)) if (i != null) img = i.ToBitmap(); }
                catch (Exception) { }
            }
            cache[key] = img;
            return img;
        }

        public static string TypeName(string path, bool dir)
        {
            try
            {
                SHFILEINFO fi = new SHFILEINFO();
                SHGetFileInfo(dir ? "folder" : "x" + System.IO.Path.GetExtension(path), dir ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL,
                              ref fi, (uint)Marshal.SizeOf(fi), SHGFI_TYPENAME | SHGFI_USEFILEATTRIBUTES);
                if (!string.IsNullOrEmpty(fi.szTypeName)) return fi.szTypeName;
            }
            catch (Exception) { }
            if (dir) return "File folder";
            string ext = System.IO.Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
            return ext.Length > 0 ? ext + " File" : "File";
        }
    }

    // Glyphs the shell needs on top of the app's own set (Icons.Draw), in the same 24-unit grid.
    internal static class ShellGlyph
    {
        public static void Tile(Graphics g, string icon, Color fill, RectangleF r, float radius)
        {
            SmoothingMode old = g.SmoothingMode; g.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.FillRound(g, fill, r, radius);   // flat, like the app's own Icons.Tile
            float inset = r.Width * 0.2f;
            Draw(g, icon, RectangleF.Inflate(r, -inset, -inset), Color.White);
            g.SmoothingMode = old;
        }

        public static void Draw(Graphics g, string icon, RectangleF box, Color color)
        {
            float u = box.Width / 24f, x = box.X, y = box.Y;
            Func<float, float, PointF> P = delegate(float a, float c) { return new PointF(x + a * u, y + c * u); };
            using (Pen p = new Pen(color, Math.Max(1.2f, 2f * u)))
            using (SolidBrush b = new SolidBrush(color))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                switch (icon)
                {
                    case "start":     // 3 x 3 app grid
                        for (int i = 0; i < 3; i++)
                            for (int j = 0; j < 3; j++)
                                Theme.FillRound(g, color, new RectangleF(x + (3 + i * 6.5f) * u, y + (3 + j * 6.5f) * u, 5 * u, 5 * u), 1.2f * u);
                        return;
                    case "folder":
                        g.DrawPolygon(p, new PointF[] { P(3, 6), P(9, 6), P(11, 8.5f), P(21, 8.5f), P(21, 19), P(3, 19) });
                        g.DrawLine(p, P(3, 11), P(21, 11));
                        return;
                    case "cmd":
                        g.DrawLines(p, new PointF[] { P(5, 7), P(10, 12), P(5, 17) });
                        g.DrawLine(p, P(12, 17), P(19, 17));
                        return;
                    case "ps":
                        g.DrawLines(p, new PointF[] { P(6, 7), P(12, 12), P(6, 17) });
                        g.DrawLine(p, P(13, 17), P(19, 17));
                        g.DrawLine(p, P(4, 4), P(20, 4));
                        return;
                    case "note":
                        using (GraphicsPath gp = Theme.Round(new RectangleF(x + 5 * u, y + 3 * u, 14 * u, 18 * u), 2 * u)) g.DrawPath(p, gp);
                        g.DrawLine(p, P(8.5f, 8), P(15.5f, 8)); g.DrawLine(p, P(8.5f, 12), P(15.5f, 12)); g.DrawLine(p, P(8.5f, 16), P(13, 16));
                        return;
                    case "reg":
                        for (int i = 0; i < 2; i++)
                            for (int j = 0; j < 2; j++)
                                if (!(i == 1 && j == 0))
                                    using (GraphicsPath gp = Theme.Round(new RectangleF(x + (4 + i * 8.5f) * u, y + (4 + j * 8.5f) * u, 7 * u, 7 * u), 1.2f * u)) g.DrawPath(p, gp);
                        g.FillRectangle(b, x + 13 * u, y + 3.5f * u, 7.5f * u, 7.5f * u);
                        return;
                    case "task":
                        g.DrawLines(p, new PointF[] { P(3, 13), P(7.5f, 13), P(10, 7), P(14, 18), P(16.5f, 12), P(21, 12) });
                        return;
                    case "power":
                        g.DrawArc(p, x + 5 * u, y + 5 * u, 14 * u, 14 * u, -60, 300);
                        g.DrawLine(p, P(12, 3.5f), P(12, 11));
                        return;
                    case "restart":
                        g.DrawArc(p, x + 5 * u, y + 5 * u, 14 * u, 14 * u, -80, 300);
                        g.DrawLines(p, new PointF[] { P(9, 4), P(13, 5.5f), P(11, 9) });
                        return;
                    case "search":
                        g.DrawEllipse(p, x + 4 * u, y + 4 * u, 11 * u, 11 * u); g.DrawLine(p, P(13.5f, 13.5f), P(20, 20));
                        return;
                    case "app":
                        using (GraphicsPath gp = Theme.Round(new RectangleF(x + 3 * u, y + 4 * u, 18 * u, 16 * u), 2 * u)) g.DrawPath(p, gp);
                        g.DrawLine(p, P(3, 8.5f), P(21, 8.5f));
                        return;
                    case "pc":
                        using (GraphicsPath gp = Theme.Round(new RectangleF(x + 3 * u, y + 4 * u, 18 * u, 12 * u), 1.5f * u)) g.DrawPath(p, gp);
                        g.DrawLine(p, P(9, 20), P(15, 20)); g.DrawLine(p, P(12, 16), P(12, 20));
                        return;
                    case "up":
                        g.DrawLine(p, P(12, 19), P(12, 5)); g.DrawLines(p, new PointF[] { P(6.5f, 10.5f), P(12, 5), P(17.5f, 10.5f) });
                        return;
                    case "back":
                        g.DrawLine(p, P(19, 12), P(5, 12)); g.DrawLines(p, new PointF[] { P(10.5f, 6.5f), P(5, 12), P(10.5f, 17.5f) });
                        return;
                    case "fwd":
                        g.DrawLine(p, P(5, 12), P(19, 12)); g.DrawLines(p, new PointF[] { P(13.5f, 6.5f), P(19, 12), P(13.5f, 17.5f) });
                        return;
                    case "refresh":
                        g.DrawArc(p, x + 5 * u, y + 5 * u, 14 * u, 14 * u, 30, 300);
                        g.DrawLines(p, new PointF[] { P(19.5f, 4.5f), P(19.5f, 9.5f), P(14.5f, 9.5f) });
                        return;
                }
            }
            Icons.Draw(g, icon, box, color, Color.FromArgb(120, color));
        }
    }

    // Win32 pieces shared by the desktop and the taskbar.
    internal static class ShellNative
    {
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        public struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }
        public delegate bool EnumProc(IntPtr h, IntPtr l);
        public delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);

        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll", EntryPoint = "GetWindowLong")] public static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] public static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, string l);
        [DllImport("user32.dll")] public static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", EntryPoint = "GetClassLongPtr")] private static extern IntPtr GetClassLongPtr64(IntPtr h, int index);
        [DllImport("user32.dll", EntryPoint = "GetClassLong")] private static extern IntPtr GetClassLong32(IntPtr h, int index);
        [DllImport("user32.dll")] public static extern bool SystemParametersInfo(uint action, uint param, ref RECT r, uint winIni);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")] public static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint thread);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

        public static IntPtr ClassIcon(IntPtr h, int index)
        {
            return IntPtr.Size == 8 ? GetClassLongPtr64(h, index) : GetClassLong32(h, index);
        }

        // True when a real Explorer taskbar is running (testing the shell on a normal Windows): then the shell leaves
        // the work area and the Windows key alone.
        public static bool ExplorerRunning { get { try { return FindWindow("Shell_TrayWnd", null) != IntPtr.Zero; } catch (Exception) { return false; } } }
    }

    // ---- the desktop ------------------------------------------------------------------------------------------------

    internal sealed class DesktopShell : Form
    {
        private readonly ShellTaskbar taskbar;
        private List<ShellItem> items = new List<ShellItem>();
        private readonly List<Rectangle> cells = new List<Rectangle>();
        private int selected = -1, hot = -1;
        private Bitmap wallpaper;
        private readonly ContextMenuStrip deskMenu = new ContextMenuStrip(), iconMenu = new ContextMenuStrip();
        private Font iconFont, infoFont, infoBold;
        private string info = "";
        private readonly Timer rescan = new Timer();
        private string lastToolsSig = "";

        public DesktopShell(bool startApp)
        {
            Text = "DriveCloner desktop";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = Screen.PrimaryScreen.Bounds;
            BackColor = Color.FromArgb(10, 30, 64);
            Font = new Font("Segoe UI", Ui.Pt(9f));
            iconFont = new Font("Segoe UI", Ui.Pt(9f));
            infoFont = new Font("Segoe UI", Ui.Pt(9f));
            infoBold = new Font("Segoe UI", Ui.Pt(11f), FontStyle.Bold);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            KeyPreview = true;

            taskbar = new ShellTaskbar(this);

            deskMenu.Items.Add("Open File Explorer", null, delegate { FileManager.Open(null); });
            deskMenu.Items.Add("Open Command Prompt", null, delegate { ShellCatalog.Start(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/k cd /d %SystemDrive%\\", null); });
            deskMenu.Items.Add("Open the extra tools folder", null, delegate { OpenToolsFolder(); });
            deskMenu.Items.Add(new ToolStripSeparator());
            deskMenu.Items.Add("Refresh", null, delegate { Reload(); });
            deskMenu.Items.Add("Switch light / dark", null, delegate { Theme.Toggle(); taskbar.Invalidate(true); });
            iconMenu.Items.Add("Open", null, delegate { if (selected >= 0) items[selected].Launch(); });
            iconMenu.Items.Add("Open file location", null, delegate
            {
                if (selected >= 0 && items[selected].Path != null) FileManager.Open(Path.GetDirectoryName(items[selected].Path), items[selected].Path);
            });

            rescan.Interval = 5000;   // a USB stick with a DriveCloner-tools folder plugged in later shows up by itself
            rescan.Tick += delegate { string sig = ToolsSignature(); if (sig != lastToolsSig) Reload(); };

            Load += delegate
            {
                MakeWallpaper();
                Reload();
                taskbar.Show();
                rescan.Start();
                if (startApp) ShellCatalog.Start(Application.ExecutablePath, "", null);
            };
            FormClosed += delegate { rescan.Stop(); taskbar.RestoreWorkArea(); };
            Resize += delegate { MakeWallpaper(); Layout2(); Invalidate(); };
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += delegate
            {
                if (IsDisposed) return;
                BeginInvoke((MethodInvoker)delegate { Bounds = Screen.PrimaryScreen.Bounds; taskbar.Place(); });
            };
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80; return cp; }   // WS_EX_TOOLWINDOW: not in Alt+Tab
        }

        // Keep the desktop under every other window, as Explorer's desktop is.
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x46)   // WM_WINDOWPOSCHANGING
            {
                ShellNative.WINDOWPOS wp = (ShellNative.WINDOWPOS)Marshal.PtrToStructure(m.LParam, typeof(ShellNative.WINDOWPOS));
                wp.hwndInsertAfter = new IntPtr(1);   // HWND_BOTTOM
                wp.flags &= ~0x4u;                    // ~SWP_NOZORDER
                Marshal.StructureToPtr(wp, m.LParam, false);
            }
            base.WndProc(ref m);
        }

        public void OpenToolsFolder()
        {
            List<string> roots = ShellCatalog.ToolRoots();
            string dir = roots.Count > 0 ? roots[0] : ShellCatalog.ImageToolsDir;
            if (!Directory.Exists(dir)) { try { Directory.CreateDirectory(dir); } catch (Exception) { } }
            FileManager.Open(dir);
        }

        private static string ToolsSignature()
        {
            StringBuilder sb = new StringBuilder();
            foreach (string r in ShellCatalog.ToolRoots())
            {
                sb.Append(r).Append('|');
                try { sb.Append(Directory.GetLastWriteTimeUtc(r).Ticks).Append('|'); } catch (Exception) { }
            }
            return sb.ToString();
        }

        public void Reload()
        {
            lastToolsSig = ToolsSignature();
            items = ShellCatalog.BuiltIns();
            // The desktop keeps the everyday few; the rest of WinPE's tools are one click away in Start.
            string[] onDesktop = { "DriveCloner", "File Explorer", "Command Prompt", "Connect to Wi-Fi", "Extra tools folder" };
            items.RemoveAll(delegate(ShellItem i) { return Array.IndexOf(onDesktop, i.Name) < 0; });
            items.Insert(0, new ShellItem { Name = "This PC", Glyph = "pc", Color = Icons.Slate, Run = delegate { FileManager.Open(""); } });
            foreach (ShellItem t in ShellCatalog.ExtraTools())
                if (t.Path == null || !Path.GetFileName(t.Path).Equals("Explorer++.exe", StringComparison.OrdinalIgnoreCase)) items.Add(t);
            taskbar.Reload();
            selected = -1; hot = -1;
            info = SystemInfo();
            Layout2();
            Invalidate();
        }

        private static string SystemInfo()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(WinPeBuilder.IsWinPe() ? "Rescue environment (Windows PE)" : "Desktop preview").Append("\r\n");
            long ram = Mem.TotalBytes;
            if (ram > 0) sb.Append("Memory: ").Append(Fmt.Size(ram)).Append("\r\n");
            sb.Append("Computer: ").Append(Environment.MachineName).Append("\r\n");
            sb.Append("Windows ").Append(Environment.OSVersion.Version.ToString());
            return sb.ToString();
        }

        private void MakeWallpaper()
        {
            Size sz = ClientSize;
            if (sz.Width < 10 || sz.Height < 10) return;
            if (wallpaper != null) wallpaper.Dispose();
            wallpaper = new Bitmap(sz.Width, sz.Height);
            using (Graphics g = Graphics.FromImage(wallpaper))
            {
                string custom = FindCustomWallpaper();
                if (custom != null)
                {
                    try
                    {
                        using (Image img = Image.FromFile(custom))
                        {
                            float s = Math.Max((float)sz.Width / img.Width, (float)sz.Height / img.Height);
                            int w = (int)(img.Width * s), h = (int)(img.Height * s);
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.DrawImage(img, (sz.Width - w) / 2, (sz.Height - h) / 2, w, h);
                            return;
                        }
                    }
                    catch (Exception) { }
                }
                PaintBloom(g, sz);
            }
        }

        // wallpaper.jpg / .png in the extra tools folder (or next to DriveCloner.exe) replaces the drawn one.
        private static string FindCustomWallpaper()
        {
            List<string> dirs = ShellCatalog.ToolRoots();
            dirs.Add(ShellCatalog.AppDir);
            foreach (string d in dirs)
                foreach (string n in new string[] { "wallpaper.jpg", "wallpaper.png", "wallpaper.bmp" })
                    if (File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
            return null;
        }

        // A soft Windows 11-like "bloom": deep blue gradient with layered glowing ribbons, all drawn, no image files.
        private static void PaintBloom(Graphics g, Size sz)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle all = new Rectangle(Point.Empty, sz);
            using (LinearGradientBrush bg = new LinearGradientBrush(all, Color.FromArgb(6, 18, 44), Color.FromArgb(20, 64, 130), 35f))
                g.FillRectangle(bg, all);
            float cx = sz.Width * 0.5f, cy = sz.Height * 0.58f, R = Math.Min(sz.Width, sz.Height) * 0.42f;
            Color[] petals = { Color.FromArgb(70, 0, 120, 212), Color.FromArgb(80, 30, 150, 255), Color.FromArgb(90, 96, 205, 255),
                               Color.FromArgb(70, 140, 220, 255), Color.FromArgb(60, 0, 90, 180) };
            for (int i = 0; i < 5; i++)
            {
                float ang = -90 + (i - 2) * 24f;
                using (GraphicsPath p = new GraphicsPath())
                {
                    p.AddEllipse(-R * 0.34f, -R, R * 0.68f, R * 1.25f);
                    using (Matrix m = new Matrix())
                    {
                        m.Translate(cx, cy);
                        m.Rotate(ang + 90);
                        p.Transform(m);
                    }
                    using (PathGradientBrush pb = new PathGradientBrush(p))
                    {
                        pb.CenterColor = petals[i];
                        pb.SurroundColors = new Color[] { Color.FromArgb(0, petals[i]) };
                        pb.FocusScales = new PointF(0.35f, 0.6f);
                        g.FillPath(pb, p);
                    }
                }
            }
            using (GraphicsPath glow = new GraphicsPath())
            {
                glow.AddEllipse(cx - R * 0.6f, cy - R * 0.75f, R * 1.2f, R * 1.2f);
                using (PathGradientBrush pb = new PathGradientBrush(glow))
                {
                    pb.CenterColor = Color.FromArgb(70, 180, 230, 255);
                    pb.SurroundColors = new Color[] { Color.FromArgb(0, 20, 64, 130) };
                    g.FillPath(pb, glow);
                }
            }
        }

        private int CellW { get { return Theme.S(84); } }
        private int CellH { get { return Theme.S(88); } }

        private void Layout2()
        {
            cells.Clear();
            int top = Theme.S(10), left = Theme.S(8), bottom = ClientSize.Height - taskbar.BarHeight - Theme.S(8);
            int x = left, y = top;
            for (int i = 0; i < items.Count; i++)
            {
                if (y + CellH > bottom && y > top) { y = top; x += CellW + Theme.S(4); }
                cells.Add(new Rectangle(x, y, CellW, CellH));
                y += CellH + Theme.S(2);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            if (wallpaper != null) g.DrawImageUnscaled(wallpaper, 0, 0); else g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            int ic = Theme.S(40);
            for (int i = 0; i < items.Count && i < cells.Count; i++)
            {
                Rectangle c = cells[i];
                if (!e.ClipRectangle.IntersectsWith(c)) continue;
                if (i == selected || i == hot)
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(i == selected ? 80 : 45, 255, 255, 255)))
                    using (GraphicsPath p = Theme.Round(new RectangleF(c.X + 1, c.Y + 1, c.Width - 2, c.Height - 2), Theme.S(4))) g.FillPath(b, p);
                g.DrawImage(items[i].Icon(ic), c.X + (c.Width - ic) / 2, c.Y + Theme.S(7), ic, ic);
                Rectangle tr = new Rectangle(c.X + Theme.S(3), c.Y + Theme.S(7) + ic + Theme.S(4), c.Width - Theme.S(6), c.Bottom - (c.Y + Theme.S(7) + ic + Theme.S(4)));
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
                {
                    Rectangle sh = tr; sh.Offset(1, 1);
                    using (SolidBrush shadow = new SolidBrush(Color.FromArgb(170, 0, 0, 0))) g.DrawString(items[i].Name, iconFont, shadow, sh, sf);
                    g.DrawString(items[i].Name, iconFont, Brushes.White, tr, sf);
                }
            }
            // System panel, top right (like BGInfo on rescue disks).
            Rectangle ir = new Rectangle(ClientSize.Width - Theme.S(330), Theme.S(16), Theme.S(310), Theme.S(110));
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
            {
                g.DrawString("DriveCloner", infoBold, Brushes.White, new Rectangle(ir.X, ir.Y, ir.Width, Theme.S(24)), sf);
                using (SolidBrush b = new SolidBrush(Color.FromArgb(210, 255, 255, 255)))
                    g.DrawString(info, infoFont, b, new Rectangle(ir.X, ir.Y + Theme.S(26), ir.Width, ir.Height), sf);
            }
        }

        private int HitTest(Point p)
        {
            for (int i = 0; i < cells.Count; i++) if (cells[i].Contains(p)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = HitTest(e.Location);
            if (h != hot) { Invalidate(Cell(hot)); hot = h; Invalidate(Cell(hot)); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) { Invalidate(Cell(hot)); hot = -1; base.OnMouseLeave(e); }

        private Rectangle Cell(int i) { return i >= 0 && i < cells.Count ? cells[i] : Rectangle.Empty; }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            int h = HitTest(e.Location);
            Invalidate(Cell(selected)); selected = h; Invalidate(Cell(selected));
            if (e.Button == MouseButtons.Right)
            {
                if (h >= 0)
                {
                    iconMenu.Items[1].Visible = items[h].Path != null && items[h].Run == null;
                    iconMenu.Show(this, e.Location);
                }
                else deskMenu.Show(this, e.Location);
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            int h = HitTest(e.Location);
            if (h >= 0 && e.Button == MouseButtons.Left) items[h].Launch();
            base.OnMouseDoubleClick(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter && selected >= 0) items[selected].Launch();
            else if (e.KeyCode == Keys.F5) Reload();
            else if (e.KeyCode == Keys.Down || e.KeyCode == Keys.Up || e.KeyCode == Keys.Left || e.KeyCode == Keys.Right)
            {
                int perCol = 1;
                for (int i = 1; i < cells.Count; i++) { if (cells[i].X != cells[0].X) break; perCol++; }
                int n = selected < 0 ? 0 : selected + (e.KeyCode == Keys.Down ? 1 : e.KeyCode == Keys.Up ? -1 : e.KeyCode == Keys.Right ? perCol : -perCol);
                if (n >= 0 && n < items.Count) { Invalidate(Cell(selected)); selected = n; Invalidate(Cell(selected)); }
            }
            base.OnKeyDown(e);
        }
    }

    internal static class Mem
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }
        [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

        public static long TotalBytes
        {
            get
            {
                try
                {
                    MEMORYSTATUSEX m = new MEMORYSTATUSEX(); m.dwLength = (uint)Marshal.SizeOf(m);
                    return GlobalMemoryStatusEx(ref m) ? (long)m.ullTotalPhys : 0;
                }
                catch (Exception) { return 0; }
            }
        }
    }

    internal static class Fmt
    {
        public static string Size(long b)
        {
            string[] u = { "bytes", "KB", "MB", "GB", "TB" };
            double v = b; int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return i == 0 ? b + " bytes" : v.ToString(v >= 100 ? "0" : v >= 10 ? "0.#" : "0.##") + " " + u[i];
        }
    }

    // ---- the taskbar ------------------------------------------------------------------------------------------------

    internal sealed class ShellTaskbar : Form
    {
        private sealed class Btn { public Rectangle R; public ShellItem Item; public IntPtr Hwnd; public string Kind; public string Title; }

        private readonly DesktopShell desk;
        private readonly List<Btn> buttons = new List<Btn>();
        private List<ShellItem> pinned = new List<ShellItem>();
        private readonly List<IntPtr> windows = new List<IntPtr>();
        private readonly Dictionary<IntPtr, Bitmap> winIcons = new Dictionary<IntPtr, Bitmap>();
        private readonly Timer tick = new Timer();
        private IntPtr lastActive;
        private Btn hot;
        private StartMenu start;
        private DateTime startClosed = DateTime.MinValue;
        private NetFlyout flyout;
        private DateTime flyoutClosed = DateTime.MinValue;
        private readonly ToolTip tip = new ToolTip();
        private string tipText = "";
        private Font clockFont;
        private bool workAreaSet;
        private ShellNative.RECT oldWorkArea;
        private IntPtr hook = IntPtr.Zero;
        private ShellNative.HookProc hookProc;
        private bool winDown, winUsed;

        public int BarHeight { get { return Theme.S(48); } }

        public ShellTaskbar(DesktopShell desk)
        {
            this.desk = desk;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            Font = new Font("Segoe UI", Ui.Pt(9f));
            clockFont = new Font("Segoe UI", Ui.Pt(8.5f));
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Place();
            tick.Interval = 700;
            tick.Tick += delegate { RefreshWindows(); };
            Load += delegate
            {
                SetWorkArea();
                NetMonitor.Start(this);
                NetMonitor.Changed += delegate { Invalidate(); };
                RefreshWindows();
                tick.Start();
                HookWinKey();
            };
            FormClosed += delegate { tick.Stop(); if (hook != IntPtr.Zero) ShellNative.UnhookWindowsHookEx(hook); };
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80; return cp; }   // WS_EX_TOOLWINDOW
        }

        public void Place()
        {
            Rectangle s = Screen.PrimaryScreen.Bounds;
            Bounds = new Rectangle(s.Left, s.Bottom - BarHeight, s.Width, BarHeight);
            if (workAreaSet) { workAreaSet = false; SetWorkArea(); }
        }

        // Maximized windows stop above the taskbar (Explorer normally does this; WinPE has no Explorer).
        private void SetWorkArea()
        {
            if (ShellNative.ExplorerRunning || workAreaSet) return;
            try
            {
                ShellNative.RECT cur = new ShellNative.RECT();
                ShellNative.SystemParametersInfo(0x30, 0, ref cur, 0);   // SPI_GETWORKAREA
                oldWorkArea = cur;
                Rectangle s = Screen.PrimaryScreen.Bounds;
                ShellNative.RECT r = new ShellNative.RECT { Left = s.Left, Top = s.Top, Right = s.Right, Bottom = s.Bottom - BarHeight };
                workAreaSet = ShellNative.SystemParametersInfo(0x2F, 0, ref r, 2);   // SPI_SETWORKAREA, SPIF_SENDCHANGE
            }
            catch (Exception) { }
        }

        public void RestoreWorkArea()
        {
            if (!workAreaSet) return;
            try { ShellNative.SystemParametersInfo(0x2F, 0, ref oldWorkArea, 2); } catch (Exception) { }
            workAreaSet = false;
        }

        // The Windows key opens Start (WinPE has nothing else listening for it).
        private void HookWinKey()
        {
            if (ShellNative.ExplorerRunning) return;
            try
            {
                hookProc = KeyHook;
                hook = ShellNative.SetWindowsHookEx(13, hookProc, ShellNative.GetModuleHandle(null), 0);   // WH_KEYBOARD_LL
            }
            catch (Exception) { hook = IntPtr.Zero; }
        }

        private IntPtr KeyHook(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0)
            {
                int vk = Marshal.ReadInt32(l);
                int msg = w.ToInt32();
                bool down = msg == 0x100 || msg == 0x104, up = msg == 0x101 || msg == 0x105;
                bool isWin = vk == 0x5B || vk == 0x5C;
                if (isWin && down) { if (!winDown) { winDown = true; winUsed = false; } }
                else if (isWin && up)
                {
                    bool open = winDown && !winUsed;
                    winDown = false;
                    if (open) { BeginInvoke((MethodInvoker)ToggleStart); return new IntPtr(1); }
                }
                else if (down && winDown)
                {
                    winUsed = true;
                    if (vk == 0x45) { BeginInvoke((MethodInvoker)delegate { FileManager.Open(""); }); return new IntPtr(1); }   // Win+E
                    if (vk == 0x44) { BeginInvoke((MethodInvoker)ShowDesktop); return new IntPtr(1); }                   // Win+D
                    if (vk == 0x52) { BeginInvoke((MethodInvoker)RunBox); return new IntPtr(1); }                         // Win+R
                }
            }
            return ShellNative.CallNextHookEx(hook, code, w, l);
        }

        public void Reload()
        {
            pinned = ShellCatalog.BuiltIns().FindAll(delegate(ShellItem i) { return i.Pinned; });
            Arrange();
            Invalidate();
        }

        private bool IsShellWindow(IntPtr h)
        {
            if (h == Handle || h == desk.Handle) return true;
            if (start != null && !start.IsDisposed && h == start.Handle) return true;
            if (flyout != null && !flyout.IsDisposed && h == flyout.Handle) return true;
            return false;
        }

        // Top-level windows that belong on a taskbar: visible, not owned, not tool windows, with a title.
        private void RefreshWindows()
        {
            try { ReadWindows(); } catch (Exception) { }   // the clock and buttons keep working even if a window call fails
            Invalidate();
        }

        private void ReadWindows()
        {
            IntPtr fg = ShellNative.GetForegroundWindow();
            if (fg != IntPtr.Zero && !IsShellWindow(fg)) lastActive = fg;
            List<IntPtr> now = new List<IntPtr>();
            ShellNative.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!ShellNative.IsWindowVisible(h) || IsShellWindow(h)) return true;
                if (ShellNative.GetWindow(h, 4) != IntPtr.Zero) return true;   // GW_OWNER: dialogs and pop-ups
                int ex = ShellNative.GetWindowLong(h, -20);
                if ((ex & 0x80) != 0 && (ex & 0x40000) == 0) return true;      // WS_EX_TOOLWINDOW without WS_EX_APPWINDOW
                if (ShellNative.GetWindowTextLength(h) == 0) return true;
                now.Add(h);
                return true;
            }, IntPtr.Zero);
            // Keep the order windows first appeared in (Explorer does the same), new ones at the end.
            List<IntPtr> ordered = new List<IntPtr>();
            foreach (IntPtr h in windows) if (now.Contains(h)) ordered.Add(h);
            foreach (IntPtr h in now) if (!ordered.Contains(h)) ordered.Add(h);
            List<IntPtr> gone = new List<IntPtr>();
            foreach (IntPtr h in winIcons.Keys) if (!ordered.Contains(h)) gone.Add(h);
            foreach (IntPtr h in gone) { winIcons[h].Dispose(); winIcons.Remove(h); }
            bool changed = ordered.Count != windows.Count;
            for (int i = 0; !changed && i < ordered.Count; i++) changed = ordered[i] != windows[i];
            windows.Clear(); windows.AddRange(ordered);
            if (changed) Arrange();
        }

        private static string TitleOf(IntPtr h)
        {
            int n = ShellNative.GetWindowTextLength(h);
            StringBuilder sb = new StringBuilder(n + 1);
            ShellNative.GetWindowText(h, sb, sb.Capacity);
            return sb.ToString();
        }

        private static string SafeTitle(IntPtr h) { try { return TitleOf(h); } catch (Exception) { return ""; } }

        private Bitmap IconOf(IntPtr h)
        {
            Bitmap b;
            if (winIcons.TryGetValue(h, out b)) return b;
            IntPtr hi = IntPtr.Zero, r;
            try
            {
                if (ShellNative.SendMessageTimeout(h, 0x7F, new IntPtr(2), IntPtr.Zero, 2, 100, out r) != IntPtr.Zero) hi = r;   // ICON_SMALL2
                if (hi == IntPtr.Zero && ShellNative.SendMessageTimeout(h, 0x7F, IntPtr.Zero, IntPtr.Zero, 2, 100, out r) != IntPtr.Zero) hi = r;
                if (hi == IntPtr.Zero && ShellNative.SendMessageTimeout(h, 0x7F, new IntPtr(1), IntPtr.Zero, 2, 100, out r) != IntPtr.Zero) hi = r;
                if (hi == IntPtr.Zero) hi = ShellNative.ClassIcon(h, -34);   // GCL_HICONSM
                if (hi == IntPtr.Zero) hi = ShellNative.ClassIcon(h, -14);   // GCL_HICON
                if (hi != IntPtr.Zero) using (Icon i = Icon.FromHandle(hi)) b = new Bitmap(i.ToBitmap(), Theme.S(20), Theme.S(20));
            }
            catch (Exception) { b = null; }
            if (b == null)
            {
                b = new Bitmap(Theme.S(20), Theme.S(20));
                using (Graphics g = Graphics.FromImage(b)) ShellGlyph.Tile(g, "app", Icons.Slate, new RectangleF(0, 0, b.Width, b.Height), Theme.S(4));
            }
            winIcons[h] = b;
            return b;
        }

        // Windows 11 layout: Start, pinned apps and open windows as one centred row of icons; network and clock on the right.
        private void Arrange()
        {
            buttons.Clear();
            int h = BarHeight, pad = Theme.S(4), sq = h - 2 * pad, gap = Theme.S(4);
            int count = 1 + pinned.Count + windows.Count;
            int sep = windows.Count > 0 ? Theme.S(10) : 0;
            int clockW = Theme.S(84), netW = Theme.S(40);
            int maxW = Width - 2 * (clockW + netW + Theme.S(30));
            int cell = sq + gap;
            if (count * cell + sep > maxW) cell = Math.Max(Theme.S(28), (maxW - sep) / count);
            int x = (Width - (count * cell + sep - gap)) / 2;
            buttons.Add(new Btn { R = new Rectangle(x, pad, cell - gap, sq), Kind = "start", Title = "Start" });
            x += cell;
            foreach (ShellItem i in pinned)
            {
                buttons.Add(new Btn { R = new Rectangle(x, pad, cell - gap, sq), Kind = "pin", Item = i, Title = i.Name });
                x += cell;
            }
            x += sep;
            foreach (IntPtr w in windows)
            {
                buttons.Add(new Btn { R = new Rectangle(x, pad, cell - gap, sq), Kind = "win", Hwnd = w });
                x += cell;
            }
            buttons.Add(new Btn { R = new Rectangle(Width - Theme.S(10) - clockW, pad, clockW, sq), Kind = "clock", Title = "" });
            buttons.Add(new Btn { R = new Rectangle(Width - Theme.S(14) - clockW - netW, pad, netW, sq), Kind = "net", Title = "Network" });
            buttons.Add(new Btn { R = new Rectangle(Width - Theme.S(6), 0, Theme.S(6), h), Kind = "showdesk", Title = "Show desktop" });
            if (sep > 0)
                buttons.Add(new Btn { R = new Rectangle(buttons[pinned.Count].R.Right + gap + sep / 2 - 1, Theme.S(14), 1, h - Theme.S(28)), Kind = "sep" });
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Arrange(); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            Color bar = Theme.IsDark ? Color.FromArgb(28, 28, 28) : Color.FromArgb(238, 238, 238);
            g.Clear(bar);
            using (Pen line = new Pen(Theme.IsDark ? Color.FromArgb(52, 52, 52) : Color.FromArgb(214, 214, 214))) g.DrawLine(line, 0, 0, Width, 0);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            IntPtr fg = lastActive;
            foreach (Btn b in buttons)
            {
                bool isHot = b == hot;
                bool active = false;
                try { active = b.Kind == "win" && b.Hwnd == fg && !ShellNative.IsIconic(b.Hwnd); } catch (Exception) { }
                if (b.Kind == "start" && start != null) active = true;
                if (isHot || active)
                    using (SolidBrush hb = new SolidBrush(active ? (Theme.IsDark ? Color.FromArgb(58, 58, 58) : Color.White)
                                                                  : (Theme.IsDark ? Color.FromArgb(45, 45, 45) : Color.FromArgb(250, 250, 250))))
                    using (GraphicsPath p = Theme.Round(new RectangleF(b.R.X, b.R.Y, b.R.Width, b.R.Height), Theme.S(4))) g.FillPath(hb, p);
                int ic = Theme.S(24);
                switch (b.Kind)
                {
                    case "start":
                        ShellGlyph.Draw(g, "start", new RectangleF(b.R.X + (b.R.Width - ic) / 2f, b.R.Y + (b.R.Height - ic) / 2f, ic, ic), t.Accent);
                        break;
                    case "pin":
                        g.DrawImage(b.Item.Icon(ic), b.R.X + (b.R.Width - ic) / 2, b.R.Y + (b.R.Height - ic) / 2, ic, ic);
                        break;
                    case "win":
                    {
                        int si = Theme.S(22);
                        g.DrawImage(IconOf(b.Hwnd), b.R.X + (b.R.Width - si) / 2, b.R.Y + (b.R.Height - si) / 2 - Theme.S(1), si, si);
                        int iw = active ? Theme.S(18) : Theme.S(8);
                        Theme.FillRound(g, active ? t.Accent : t.Sub, new RectangleF(b.R.X + (b.R.Width - iw) / 2f, b.R.Bottom - Theme.S(3), iw, Theme.S(3)), Theme.S(1.5f));
                        break;
                    }
                    case "net":
                    {
                        NetSnapshot s = NetMonitor.Current;
                        int ni = Theme.S(20);
                        NetPaint.Icon(g, s.Icon, s.Badge, new RectangleF(b.R.X + (b.R.Width - ni) / 2f, b.R.Y + (b.R.Height - ni) / 2f, ni, ni),
                                      t.Text, isHot ? (Theme.IsDark ? Color.FromArgb(45, 45, 45) : Color.FromArgb(250, 250, 250)) : bar);
                        break;
                    }
                    case "clock":
                    {
                        DateTime n = DateTime.Now;
                        using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
                        using (SolidBrush tb = new SolidBrush(t.Text))
                            g.DrawString(n.ToString("t") + "\r\n" + n.ToString("d"), clockFont, tb, new RectangleF(b.R.X, b.R.Y, b.R.Width - Theme.S(8), b.R.Height), sf);
                        break;
                    }
                    case "sep":
                        using (SolidBrush sb = new SolidBrush(t.Line)) g.FillRectangle(sb, b.R);
                        break;
                    case "showdesk":
                        using (Pen pen = new Pen(t.Line)) g.DrawLine(pen, b.R.X, Theme.S(12), b.R.X, Height - Theme.S(12));
                        break;
                }
            }
        }

        private Btn Hit(Point p) { foreach (Btn b in buttons) if (b.Kind != "sep" && b.R.Contains(p)) return b; return null; }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            Btn b = Hit(e.Location);
            if (b != hot) { hot = b; Invalidate(); }
            string tt = b == null ? "" : b.Kind == "win" ? SafeTitle(b.Hwnd) : b.Kind == "net" ? NetMonitor.Current.Title + "\r\n" + NetMonitor.Current.Detail
                      : b.Kind == "clock" ? DateTime.Now.ToString("D") : b.Title ?? "";
            if (tt != tipText) { tipText = tt; tip.SetToolTip(this, tt); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) { hot = null; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            Btn b = Hit(e.Location);
            base.OnMouseUp(e);
            if (b == null) return;
            if (e.Button == MouseButtons.Right)
            {
                if (b.Kind == "win") WindowMenu(b.Hwnd, e.Location);
                else if (b.Kind == "start") PowerMenu(PointToScreen(e.Location));
                return;
            }
            if (e.Button != MouseButtons.Left) return;
            switch (b.Kind)
            {
                case "start": ToggleStart(); break;
                case "pin": b.Item.Launch(); break;
                case "win": Activate(b.Hwnd); break;
                case "net": OpenNet(b.R); break;
                case "showdesk": ShowDesktop(); break;
            }
        }

        private void Activate(IntPtr h)
        {
            if (!ShellNative.IsWindow(h)) return;
            if (h == lastActive && !ShellNative.IsIconic(h)) { ShellNative.ShowWindow(h, 6); lastActive = IntPtr.Zero; }   // SW_MINIMIZE
            else
            {
                if (ShellNative.IsIconic(h)) ShellNative.ShowWindow(h, 9);   // SW_RESTORE
                ShellNative.SetForegroundWindow(h);
                lastActive = h;
            }
            Invalidate();
        }

        private void WindowMenu(IntPtr h, Point at)
        {
            ContextMenuStrip m = new ContextMenuStrip();
            m.Items.Add("Restore", null, delegate { ShellNative.ShowWindow(h, 9); ShellNative.SetForegroundWindow(h); });
            m.Items.Add("Minimize", null, delegate { ShellNative.ShowWindow(h, 6); });
            m.Items.Add("Maximize", null, delegate { ShellNative.ShowWindow(h, 3); ShellNative.SetForegroundWindow(h); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Close window", null, delegate
            {
                IntPtr r; ShellNative.SendMessageTimeout(h, 0x10, IntPtr.Zero, IntPtr.Zero, 2, 2000, out r);   // WM_CLOSE
            });
            m.Closed += delegate { BeginInvoke((MethodInvoker)delegate { m.Dispose(); }); };
            m.Show(this, at, ToolStripDropDownDirection.AboveRight);
        }

        public void ShowDesktop()
        {
            foreach (IntPtr h in new List<IntPtr>(windows)) ShellNative.ShowWindow(h, 6);
        }

        public void ToggleStart()
        {
            if (start != null) { start.Close(); return; }
            if ((DateTime.UtcNow - startClosed).TotalMilliseconds < 250) return;   // the click that closed it
            start = new StartMenu(this, desk);
            start.FormClosed += delegate { start = null; startClosed = DateTime.UtcNow; Invalidate(); };
            Rectangle s = Screen.PrimaryScreen.Bounds;
            start.Location = new Point(s.Left + Theme.S(8), Top - start.Height - Theme.S(8));
            start.Show();
            start.Activate();
            Invalidate();
        }

        private void OpenNet(Rectangle r)
        {
            if (flyout != null || (DateTime.UtcNow - flyoutClosed).TotalMilliseconds < 250) return;
            NetMonitor.Refresh();
            flyout = new NetFlyout(ShellCatalog.ConnectWifi, delegate { ShellCatalog.Start(Application.ExecutablePath, "/loaddrivers", null); });
            flyout.FormClosed += delegate { flyout = null; flyoutClosed = DateTime.UtcNow; };
            Point p = PointToScreen(new Point(r.Right - flyout.Width, -flyout.Height - Theme.S(8)));
            Rectangle s = Screen.PrimaryScreen.Bounds;
            p.X = Math.Max(s.Left, Math.Min(p.X, s.Right - flyout.Width - Theme.S(8)));
            flyout.Location = p;
            flyout.TopMost = true;
            flyout.Show();
            flyout.Activate();
        }

        public void PowerMenu(Point screenAt)
        {
            ContextMenuStrip m = new ContextMenuStrip();
            m.Items.Add("Restart", null, delegate { Power(true); });
            m.Items.Add("Shut down", null, delegate { Power(false); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Run...", null, delegate { RunBox(); });
            m.Items.Add("Close the desktop (command prompt only)", null, delegate
            {
                if (MessageBox.Show("Close the desktop? Open programs keep running. To get it back, type:\r\n\r\n    " +
                                    Application.ExecutablePath + " /shell", "DriveCloner", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                    desk.Close();
            });
            m.Closed += delegate { BeginInvoke((MethodInvoker)delegate { m.Dispose(); }); };
            m.Show(screenAt, ToolStripDropDownDirection.AboveRight);
        }

        public static void Power(bool restart)
        {
            if (MessageBox.Show((restart ? "Restart" : "Shut down") + " this PC now?\r\n\r\nAnything still running (a backup, a restore, a copy) will be cut off." +
                                (restart ? "\r\n\r\nTo start the restored Windows, remove the USB stick or pick the internal disk in the boot menu." : ""),
                                "DriveCloner", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try
            {
                ProcessStartInfo psi = WinPeBuilder.IsWinPe()
                    ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wpeutil.exe"), restart ? "reboot" : "shutdown")
                    : new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), restart ? "/r /t 0" : "/s /t 0");
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                Process.Start(psi);
            }
            catch (Exception ex) { MessageBox.Show("Could not do that: " + ex.Message, "DriveCloner"); }
        }

        public static void RunBox()
        {
            using (Form f = new Form())
            {
                f.Text = "Run"; f.FormBorderStyle = FormBorderStyle.FixedDialog; f.MaximizeBox = false; f.MinimizeBox = false;
                f.StartPosition = FormStartPosition.CenterScreen; f.ClientSize = new Size(420, 110); f.Font = new Font("Segoe UI", Ui.Pt(9f));
                Label l = new Label { Text = "Type the name of a program, folder or file to open:", AutoSize = false };
                l.SetBounds(12, 12, 396, 20);
                TextBox tb = new TextBox(); tb.SetBounds(12, 36, 396, 24);
                Button ok = new FluentButton { Text = "OK", DialogResult = DialogResult.OK }; ok.SetBounds(232, 72, 84, 28);
                Button cancel = new FluentButton { Text = "Cancel", DialogResult = DialogResult.Cancel }; cancel.SetBounds(324, 72, 84, 28);
                f.Controls.AddRange(new Control[] { l, tb, ok, cancel });
                f.AcceptButton = ok; f.CancelButton = cancel;
                Ui.Fit(f);
                if (f.ShowDialog() != DialogResult.OK || tb.Text.Trim().Length == 0) return;
                string cmd = Environment.ExpandEnvironmentVariables(tb.Text.Trim());
                try
                {
                    if (Directory.Exists(cmd)) { FileManager.Open(cmd); return; }
                    if (File.Exists(cmd)) { FileManager.OpenFile(cmd); return; }
                    // Anything else goes to cmd, which finds programs on PATH and handles arguments.
                    ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c start \"\" " + cmd);
                    psi.UseShellExecute = false; psi.CreateNoWindow = true;
                    Process.Start(psi);
                }
                catch (Exception ex) { MessageBox.Show("Could not run that: " + ex.Message, "Run"); }
            }
        }
    }

    // ---- Start ------------------------------------------------------------------------------------------------------

    internal sealed class StartMenu : Form
    {
        private sealed class Row { public Rectangle R; public ShellItem Item; public string Header; public bool Tile; }

        private readonly ShellTaskbar bar;
        private readonly DesktopShell desk;
        private readonly TextBox search = new TextBox();
        private readonly List<ShellItem> builtIns, tools;
        private readonly List<Row> rows = new List<Row>();
        private Row hot;
        private int scroll, contentH;
        private Rectangle listArea, powerR, toolsLinkR, searchR;
        private bool powerHot, linkHot;
        private Font bold, head, tileFont;
        private readonly ToolTip tip = new ToolTip();

        public StartMenu(ShellTaskbar bar, DesktopShell desk)
        {
            this.bar = bar; this.desk = desk;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            KeyPreview = true;
            Font = new Font("Segoe UI", Ui.Pt(9f));
            bold = new Font(Font, FontStyle.Bold);
            head = new Font("Segoe UI", Ui.Pt(10f), FontStyle.Bold);
            tileFont = new Font("Segoe UI", Ui.Pt(8.5f));
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Rectangle s = Screen.PrimaryScreen.Bounds;
            ClientSize = new Size(Theme.S(600), Math.Min(Theme.S(660), s.Height - bar.BarHeight - Theme.S(24)));

            builtIns = ShellCatalog.BuiltIns();
            tools = ShellCatalog.ExtraTools();

            // A Windows 11 search pill: drawn in OnPaint, with a borderless text box inside it.
            searchR = new Rectangle(Theme.S(24), Theme.S(20), ClientSize.Width - Theme.S(48), Theme.S(36));
            search.BorderStyle = BorderStyle.None;
            search.SetBounds(searchR.X + Theme.S(40), searchR.Y + (searchR.Height - Theme.S(18)) / 2, searchR.Width - Theme.S(52), Theme.S(18));
            search.TextChanged += delegate { scroll = 0; Build(); Invalidate(); };
            search.KeyDown += delegate(object o, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { ShellItem first = FirstItem(); if (first != null) { Close(); first.Launch(); } e.SuppressKeyPress = true; }
            };
            Controls.Add(search);
            listArea = new Rectangle(0, Theme.S(64), ClientSize.Width, ClientSize.Height - Theme.S(64) - Theme.S(60));
            powerR = new Rectangle(ClientSize.Width - Theme.S(60), ClientSize.Height - Theme.S(50), Theme.S(40), Theme.S(40));
            toolsLinkR = new Rectangle(Theme.S(24), ClientSize.Height - Theme.S(50), Theme.S(320), Theme.S(40));

            Deactivate += delegate { if (!IsDisposed) BeginInvoke((MethodInvoker)delegate { if (!IsDisposed && !ContainsFocus) Close(); }); };
            KeyDown += delegate(object o, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); };
            FormClosed += delegate { bold.Dispose(); head.Dispose(); tileFont.Dispose(); tip.Dispose(); };
            Theme.Apply(this);
            search.BackColor = Theme.Cur.Field;
            search.ForeColor = Theme.Cur.Text;
            Build();
            Shown += delegate { search.Focus(); };
            search.HandleCreated += delegate
            {
                try { ShellNative.SendMessage(search.Handle, 0x1501, new IntPtr(1), "Search for apps and tools"); } catch (Exception) { }   // EM_SETCUEBANNER
            };
            search.GotFocus += delegate { Invalidate(searchR); };
            search.LostFocus += delegate { Invalidate(searchR); };
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ClassStyle |= 0x00020000; cp.ExStyle |= 0x80; return cp; }   // drop shadow, tool window
        }

        private ShellItem FirstItem() { foreach (Row r in rows) if (r.Item != null) return r.Item; return null; }

        private void Build()
        {
            rows.Clear();
            string q = search.Text.Trim();
            int x0 = Theme.S(24), w = ClientSize.Width - 2 * x0, y = listArea.Y;
            int rowH = Theme.S(40);
            if (q.Length > 0)
            {
                rows.Add(new Row { Header = "Results", R = new Rectangle(x0, y, w, Theme.S(30)) }); y += Theme.S(30);
                List<ShellItem> all = new List<ShellItem>(builtIns); all.AddRange(tools);
                foreach (ShellItem i in all)
                    if (i.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 || i.Category.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    { rows.Add(new Row { Item = i, R = new Rectangle(x0, y, w, rowH) }); y += rowH; }
                if (rows.Count == 1) { rows.Add(new Row { Header = "Nothing matches \"" + q + "\"", R = new Rectangle(x0, y, w, Theme.S(30)) }); y += Theme.S(30); }
            }
            else
            {
                rows.Add(new Row { Header = "Pinned", R = new Rectangle(x0, y, w, Theme.S(30)) }); y += Theme.S(32);
                int cols = 6, tw = w / cols, th = Theme.S(84);
                for (int i = 0; i < builtIns.Count; i++)
                {
                    int c = i % cols;
                    if (c == 0 && i > 0) y += th;
                    rows.Add(new Row { Item = builtIns[i], Tile = true, R = new Rectangle(x0 + c * tw, y, tw, th) });
                }
                y += th + Theme.S(10);
                rows.Add(new Row { Header = "Extra tools", R = new Rectangle(x0, y, w, Theme.S(30)) }); y += Theme.S(30);
                if (tools.Count == 0)
                {
                    rows.Add(new Row { Header = "-none", R = new Rectangle(x0, y, w, Theme.S(54)) }); y += Theme.S(54);
                }
                string cat = null;
                foreach (ShellItem i in tools)
                {
                    if (i.Category != cat)
                    {
                        cat = i.Category;
                        if (cat.Length > 0) { rows.Add(new Row { Header = "+" + cat, R = new Rectangle(x0, y, w, Theme.S(26)) }); y += Theme.S(26); }
                    }
                    rows.Add(new Row { Item = i, R = new Rectangle(x0, y, w, rowH) }); y += rowH;
                }
            }
            contentH = y - listArea.Y;
        }

        private Rectangle Shifted(Rectangle r) { r.Offset(0, -scroll); return r; }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.Clear(t.Page);
            using (Pen p = new Pen(t.CtlBorder)) g.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.Card(g, searchR, searchR.Height / 2f, t.Field, search.Focused ? t.Accent : t.CtlBorder);
            int si = Theme.S(18);
            ShellGlyph.Draw(g, "search", new RectangleF(searchR.X + Theme.S(14), searchR.Y + (searchR.Height - si) / 2f, si, si), t.Sub);
            g.SetClip(listArea);
            foreach (Row r in rows)
            {
                Rectangle R = Shifted(r.R);
                if (R.Bottom < listArea.Top || R.Top > listArea.Bottom) continue;
                if (r.Header != null)
                {
                    if (r.Header == "-none")
                        Theme.Write(g, "Put portable programs in the \"" + ShellCatalog.ToolsFolderName + "\" folder next to DriveCloner.exe before building the USB, " +
                                       "or in a \"" + ShellCatalog.UsbToolsFolderName + "\" folder on the USB stick. They show up here.", Font, t.Sub, R, true);
                    else if (r.Header.StartsWith("+"))
                        Theme.Write(g, r.Header.Substring(1), bold, t.Sub, new Rectangle(R.X + Theme.S(8), R.Y, R.Width, R.Height), false);
                    else Theme.Write(g, r.Header, head, t.Text, R, false);
                    continue;
                }
                if (r == hot)
                    using (SolidBrush hb = new SolidBrush(t.CtlHover))
                    using (GraphicsPath p = Theme.Round(new RectangleF(R.X + 2, R.Y + 2, R.Width - 4, R.Height - 4), Theme.S(4))) g.FillPath(hb, p);
                if (r.Tile)
                {
                    int ic = Theme.S(34);
                    g.DrawImage(r.Item.Icon(ic), R.X + (R.Width - ic) / 2, R.Y + Theme.S(10), ic, ic);
                    using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
                    using (SolidBrush tb = new SolidBrush(t.Text))
                        g.DrawString(r.Item.Name, tileFont, tb, new RectangleF(R.X + 2, R.Y + Theme.S(50), R.Width - 4, Theme.S(32)), sf);
                }
                else
                {
                    int ic = Theme.S(26);
                    g.DrawImage(r.Item.Icon(ic), R.X + Theme.S(10), R.Y + (R.Height - ic) / 2, ic, ic);
                    string sub = r.Item.Category.Length > 0 && search.Text.Length > 0 ? r.Item.Category : "";
                    Theme.Write(g, r.Item.Name + (sub.Length > 0 ? "   (" + sub + ")" : ""), Font, t.Text,
                                new Rectangle(R.X + Theme.S(48), R.Y, R.Width - Theme.S(56), R.Height), false);
                }
            }
            g.ResetClip();
            if (contentH > listArea.Height)   // scroll position marker
            {
                float frac = (float)listArea.Height / contentH, h = Math.Max(Theme.S(30), listArea.Height * frac);
                float y = listArea.Y + (listArea.Height - h) * scroll / Math.Max(1, contentH - listArea.Height);
                Theme.FillRound(g, t.Track, new RectangleF(Width - Theme.S(10), y, Theme.S(4), h), Theme.S(2));
            }
            // Footer: where tools go, and power.
            using (SolidBrush fb = new SolidBrush(t.Win)) g.FillRectangle(fb, 1, ClientSize.Height - Theme.S(60), Width - 2, Theme.S(59));
            using (Pen p = new Pen(t.Line)) g.DrawLine(p, 1, ClientSize.Height - Theme.S(60), Width - 2, ClientSize.Height - Theme.S(60));
            if (linkHot) using (SolidBrush hb = new SolidBrush(t.CtlHover))
                using (GraphicsPath p = Theme.Round(toolsLinkR, Theme.S(4))) g.FillPath(hb, p);
            int fi = Theme.S(22);
            ShellGlyph.Draw(g, "tools", new RectangleF(toolsLinkR.X + Theme.S(8), toolsLinkR.Y + (toolsLinkR.Height - fi) / 2f, fi, fi), t.Text);
            Theme.Write(g, "Open the extra tools folder", Font, t.Text, new Rectangle(toolsLinkR.X + Theme.S(40), toolsLinkR.Y, toolsLinkR.Width - Theme.S(44), toolsLinkR.Height), false);
            if (powerHot) using (SolidBrush hb = new SolidBrush(t.CtlHover))
                using (GraphicsPath p = Theme.Round(powerR, Theme.S(4))) g.FillPath(hb, p);
            ShellGlyph.Draw(g, "power", new RectangleF(powerR.X + (powerR.Width - fi) / 2f, powerR.Y + (powerR.Height - fi) / 2f, fi, fi), t.Text);
        }

        private Row Hit(Point p)
        {
            if (!listArea.Contains(p)) return null;
            foreach (Row r in rows) if (r.Item != null && Shifted(r.R).Contains(p)) return r;
            return null;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            Row r = Hit(e.Location);
            bool ph = powerR.Contains(e.Location), lh = toolsLinkR.Contains(e.Location);
            if (r != hot || ph != powerHot || lh != linkHot)
            {
                hot = r; powerHot = ph; linkHot = lh; Invalidate();
                tip.SetToolTip(this, r != null ? (r.Item.Hint.Length > 0 ? r.Item.Hint : r.Item.Name) : ph ? "Power" : "");
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            int max = Math.Max(0, contentH - listArea.Height);
            scroll = Math.Max(0, Math.Min(max, scroll - e.Delta / 120 * Theme.S(60)));
            hot = Hit(e.Location);
            Invalidate();
            base.OnMouseWheel(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            if (powerR.Contains(e.Location)) { Point at = PointToScreen(new Point(powerR.X, powerR.Y)); Close(); bar.PowerMenu(at); return; }
            if (toolsLinkR.Contains(e.Location)) { Close(); desk.OpenToolsFolder(); return; }
            Row r = Hit(e.Location);
            if (r != null) { Close(); r.Item.Launch(); }
        }
    }
}
