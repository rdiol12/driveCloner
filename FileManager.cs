using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

namespace DriveCloner
{
    // "File Explorer" on the rescue desktop. WinPE has no Explorer, so this uses Explorer++ (a free, open-source file
    // manager that is known to run in WinPE), which the rescue builder downloads into extra-tools. Without it, files can
    // still be browsed, copied and deleted in Windows' own Open dialog, which WinPE does have.
    internal static class FileManager
    {
        public static string ExplorerPlusPlus
        {
            get
            {
                foreach (string root in ShellCatalog.ToolRoots())
                {
                    try
                    {
                        string[] hits = Directory.GetFiles(root, "Explorer++.exe", SearchOption.AllDirectories);
                        if (hits.Length > 0) return hits[0];
                    }
                    catch (Exception) { }
                }
                return null;
            }
        }

        // path: a folder to show; "" or null = This PC. select: a file to highlight (best effort).
        public static void Open(string path) { Open(path, null); }

        public static void Open(string path, string select)
        {
            string epp = ExplorerPlusPlus;
            if (epp != null)
            {
                try
                {
                    // A quoted path must not end in a single backslash ("C:\" would swallow the closing quote).
                    string arg = string.IsNullOrEmpty(path) ? "" : path.TrimEnd('\\');
                    if (arg.EndsWith(":")) arg += "\\\\";
                    ShellCatalog.Start(epp, arg.Length == 0 ? "" : "\"" + arg + "\"", null);
                    return;
                }
                catch (Exception) { }
            }
            BrowseWithDialog(path);
        }

        private static void BrowseWithDialog(string path)
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "Browse files  (right-click for copy, paste, delete, rename)";
                d.Filter = "All files (*.*)|*.*";
                d.CheckFileExists = true;
                d.Multiselect = false;
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path)) d.InitialDirectory = path;
                if (d.ShowDialog() == DialogResult.OK) OpenFile(d.FileName);
            }
        }

        private static readonly string[] TextTypes = { ".txt", ".log", ".ini", ".inf", ".xml", ".cfg", ".conf", ".csv", ".json", ".md",
                                                       ".reg", ".ps1", ".cmd", ".bat", ".vbs", ".htm", ".html", ".nfo", ".cs", ".py" };

        // Programs run; text files open in Notepad++ when it is on the USB, else Notepad; anything else is handed to
        // Windows, and to Notepad when Windows has no program for it.
        public static void OpenFile(string file)
        {
            string ext = Path.GetExtension(file).ToLowerInvariant();
            try
            {
                if (ext == ".exe" || ext == ".com") { ShellCatalog.Start(file, "", Path.GetDirectoryName(file)); return; }
                if (Array.IndexOf(TextTypes, ext) >= 0 && ext != ".cmd" && ext != ".bat") { Edit(file); return; }
                ProcessStartInfo psi = new ProcessStartInfo(file);
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch (Exception)
            {
                if (MessageBox.Show("Windows has no program for " + Path.GetFileName(file) + " here. Open it in Notepad?", "DriveCloner",
                                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) Edit(file);
            }
        }

        private static void Edit(string file)
        {
            string npp = null;
            foreach (string root in ShellCatalog.ToolRoots())
            {
                try { string[] h = Directory.GetFiles(root, "notepad++.exe", SearchOption.AllDirectories); if (h.Length > 0) { npp = h[0]; break; } }
                catch (Exception) { }
            }
            ShellCatalog.Start(npp ?? Path.Combine(Environment.SystemDirectory, "notepad.exe"), "\"" + file + "\"", null);
        }
    }
}
