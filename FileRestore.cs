using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // Restore single files and folders from a backup. The backup is opened read-only by Windows' own tools (DISM mounts a
    // .wim, diskpart attaches a .vhd/.vhdx through a throw-away child disk), then this window browses it and robocopy copies
    // the picked files out (backup mode, timestamps kept, junction loops skipped). The rescue USB has no Explorer, so this
    // is the only way to get a file out there; in normal Windows it works the same and can also hand off to Explorer.
    internal static class FileRestore
    {
        private static readonly Regex RoboFile = new Regex(@"^(?:New File|Newer|Older|Changed|Tweaked|Modified|Same)\s+(\d+)\s+(.+)$");
        private static readonly Regex RoboError = new Regex(@"ERROR (\d+) \(0x[0-9A-Fa-f]+\) [A-Za-z ]*?([A-Za-z]:\\.*)$");

        // Quotes a path for robocopy: a trailing backslash would escape the closing quote ("E:\" -> "E:\.").
        private static string Q(string path)
        {
            string p = path.TrimEnd('\\');
            if (p.EndsWith(":")) p += "\\.";
            return "\"" + p + "\"";
        }

        public static long SizeOf(string path, int budgetMs)
        {
            if (File.Exists(path)) { try { return new FileInfo(path).Length; } catch (Exception) { return 0; } }
            long total = 0;
            DateTime stop = DateTime.UtcNow.AddMilliseconds(budgetMs);
            Stack<string> dirs = new Stack<string>();
            dirs.Push(path);
            while (dirs.Count > 0)
            {
                if (DateTime.UtcNow > stop) return -1;   // too big to count quickly
                string d = dirs.Pop();
                try
                {
                    DirectoryInfo di = new DirectoryInfo(d);
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0 && d != path) continue;
                    foreach (FileInfo f in di.GetFiles()) total += f.Length;
                    foreach (DirectoryInfo s in di.GetDirectories()) dirs.Push(s.FullName);
                }
                catch (Exception) { }
            }
            return total;
        }

        // Copies each picked file/folder into dest (a folder keeps its name: dest\Documents\...).
        public static void CopyOut(Job job, List<string> items, string dest, bool skipExisting)
        {
            job.ShowBytes = true;
            job.Begin("Counting what to copy", 0);
            long total = 0;
            foreach (string i in items) { long n = SizeOf(i, 20000); if (n > 0) total += n; }
            job.Begin("Copying files out of the backup", total);
            job.Note("Copied to", dest);
            Directory.CreateDirectory(dest);
            string robo = Path.Combine(Environment.SystemDirectory, "robocopy.exe");
            string common = " /COPY:DAT /DCOPY:T /R:1 /W:1 /XJ /B /NP /NJH /NJS /NDL /BYTES /FP" + (skipExisting ? " /XC /XN /XO" : " /IS /IT");
            long done = 0;
            List<string> failed = new List<string>();
            int files = 0;
            foreach (string item in items)
            {
                job.ThrowIfCancelled();
                bool isDir = Directory.Exists(item);
                string name = Path.GetFileName(item.TrimEnd('\\'));
                if (name.Length == 0) name = "Drive " + item.Substring(0, 1);
                string args = isDir
                    ? Q(item) + " " + Q(Path.Combine(dest, name)) + " /E" + common
                    : Q(Path.GetDirectoryName(item)) + " " + Q(dest) + " \"" + name + "\"" + common;
                job.Log("Copying " + item + "...");
                StringBuilder output = new StringBuilder();
                int code = Proc.Run(robo, args, job, delegate(string piece)
                {
                    Match m = RoboFile.Match(piece);
                    if (m.Success)
                    {
                        long n;
                        if (long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out n)) done += n;
                        files++;
                        if (total > 0) job.SetDone(Math.Min(total, done));
                        return;
                    }
                    Match e = RoboError.Match(piece);
                    if (e.Success) lock (failed) failed.Add(e.Groups[2].Value.Trim() + "    (Windows error " + e.Groups[1].Value + ")");
                }, output);
                if (code >= 16)
                    throw new IOException("Windows' copy tool (robocopy) stopped with a serious error (code " + code + ") on " + item + ".\r\n\r\n" +
                                          Proc.Tail(output, 4));
            }
            if (total > 0) job.SetDone(total);
            StringBuilder sum = new StringBuilder();
            sum.Append(files).Append(" file(s), ").Append(Util.Size(done)).Append(" copied to\r\n").Append(dest).Append(".");
            if (skipExisting) sum.Append("\r\n\r\nFiles that were already there were left alone.");
            if (failed.Count > 0)
            {
                job.SummaryIsWarning = true;
                string list = Path.Combine(dest, "Files that could not be copied.txt");
                try { File.WriteAllLines(list, failed.ToArray(), Encoding.UTF8); } catch (Exception) { }
                sum.Append("\r\n\r\n").Append(failed.Count).Append(" file(s) could not be copied - the list is in \"Files that could not be copied.txt\".");
            }
            job.Summary = sum.ToString();
        }

        // 7-Zip File Manager (free, LGPL) opens raw .img disk images that Windows itself cannot attach.
        public static string SevenZipFm()
        {
            List<string> c = new List<string>();
            try
            {
                string app = Path.GetDirectoryName(Application.ExecutablePath) ?? ".";
                c.Add(Path.Combine(app, "7zFM.exe"));
                c.Add(Path.Combine(app, @"7-Zip\7zFM.exe"));
                c.Add(Path.Combine(app, @"tools\7-Zip\7zFM.exe"));
            }
            catch (Exception) { }
            foreach (string pf in new string[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramW6432") })
                if (!string.IsNullOrEmpty(pf)) c.Add(Path.Combine(pf, @"7-Zip\7zFM.exe"));
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    c.Add(Path.Combine(d.Name, @"Tools\7-Zip\7zFM.exe"));
                    c.Add(Path.Combine(d.Name, @"7-Zip\7zFM.exe"));
                }
                catch (Exception) { }
            }
            foreach (string p in c) { try { if (File.Exists(p)) return p; } catch (Exception) { } }
            return null;
        }
    }

    // The file browser over an opened backup: folders on the left, files with tick boxes on the right, a search box,
    // and "Restore selected...". Returns OK with Picked/Destination set, or Cancel when the user is done.
    internal sealed class FileRestoreForm : Form
    {
        private readonly TreeView tree = new TreeView();
        private readonly ListView list = new ListView();
        private readonly TextBox txtFind = new TextBox();
        private readonly Label lblPath = new Label();
        private readonly Label lblSel = new Label();
        private readonly CheckBox chkSkip = new FluentCheck();
        private readonly Button btnCopy = new FluentButton();
        private readonly Dictionary<string, bool> picked = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private string current;
        private bool filling;
        private readonly List<string> rootPaths = new List<string>();
        private readonly List<string> rootNames = new List<string>();

        public readonly List<string> Picked = new List<string>();
        public string Destination;
        public bool SkipExisting;
        public bool KeepOpen;      // the user handed it to Explorer: leave the backup open

        public FileRestoreForm(string title, List<KeyValuePair<string, string>> roots)
        {
            Text = "Restore files - " + title;
            Font = new Font(Theme.FontName, Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(900, 560);
            MinimumSize = new Size(640, 420);

            Label lt = new Label();
            lt.Text = "Tick the files and folders to get back, then press \"Restore selected...\". The backup is read-only - nothing in it can change.";
            lt.SetBounds(12, 10, 876, 18); lt.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right; lt.AutoEllipsis = true;
            lt.ForeColor = Theme.Sub;

            lblPath.SetBounds(12, 38, 560, 22); lblPath.AutoEllipsis = true; lblPath.TextAlign = ContentAlignment.MiddleLeft;
            lblPath.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            txtFind.SetBounds(580, 38, 230, 23); txtFind.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            Button find = new FluentButton(); find.Text = "Find"; find.SetBounds(816, 37, 72, 25); find.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            find.Click += delegate { Find(); };
            txtFind.KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Find(); } };

            ImageList icons = new ImageList();
            icons.ColorDepth = ColorDepth.Depth32Bit;
            icons.ImageSize = new Size(Theme.S(16), Theme.S(16));
            icons.Images.Add("folder", Glyph(true));
            icons.Images.Add("file", Glyph(false));
            icons.Images.Add("drive", Glyph(true));

            tree.SetBounds(12, 68, 250, 420); tree.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left;
            tree.ImageList = icons; tree.HideSelection = false; tree.BorderStyle = BorderStyle.FixedSingle; tree.ShowLines = false;
            tree.ItemHeight = Theme.S(22);
            tree.BeforeExpand += delegate(object s, TreeViewCancelEventArgs e) { Expand(e.Node); };
            tree.AfterSelect += delegate(object s, TreeViewEventArgs e) { Show((string)e.Node.Tag); };

            list.SetBounds(270, 68, 618, 420); list.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            list.View = View.Details; list.CheckBoxes = true; list.FullRowSelect = true; list.SmallImageList = icons; list.HideSelection = false;
            list.BorderStyle = BorderStyle.FixedSingle;
            list.Columns.Add("Name", 300); list.Columns.Add("Size", 90, HorizontalAlignment.Right); list.Columns.Add("Modified", 130); list.Columns.Add("Type", 80);
            list.ItemChecked += delegate(object s, ItemCheckedEventArgs e) { if (!filling) { picked[(string)e.Item.Tag] = e.Item.Checked; if (!e.Item.Checked) picked.Remove((string)e.Item.Tag); UpdateSel(); } };
            list.DoubleClick += delegate { if (list.SelectedItems.Count > 0 && Directory.Exists((string)list.SelectedItems[0].Tag)) Navigate((string)list.SelectedItems[0].Tag); };

            lblSel.SetBounds(12, 498, 420, 20); lblSel.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            chkSkip.Text = "Keep files that are already in the destination"; chkSkip.SetBounds(12, 522, 360, 24);
            chkSkip.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;

            Button explorer = new FluentButton(); explorer.Text = "Open in Explorer"; explorer.SetBounds(474, 516, 130, 32);
            explorer.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            explorer.Visible = HasExplorer();
            explorer.Click += delegate
            {
                try { Process.Start("explorer.exe", "\"" + (current ?? roots[0].Key) + "\""); KeepOpen = true; } catch (Exception) { }
            };
            btnCopy.Text = "Restore selected..."; ((FluentButton)btnCopy).Primary = true;
            btnCopy.SetBounds(612, 516, 150, 32); btnCopy.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            btnCopy.Click += delegate { Restore(); };
            Button close = new FluentButton(); close.Text = "Close backup"; close.DialogResult = DialogResult.Cancel;
            close.SetBounds(770, 516, 118, 32); close.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;

            Controls.AddRange(new Control[] { lt, lblPath, txtFind, find, tree, list, lblSel, chkSkip, explorer, btnCopy, close });
            CancelButton = close;

            foreach (KeyValuePair<string, string> r in roots)
            {
                rootPaths.Add(r.Key);
                rootNames.Add(r.Value);
                TreeNode n = new TreeNode(r.Value); n.Tag = r.Key; n.ImageKey = n.SelectedImageKey = "drive";
                n.Nodes.Add(new TreeNode("..."));
                tree.Nodes.Add(n);
            }
            UpdateSel();
            Ui.Fit(this);
            Shown += delegate
            {
                if (tree.Nodes.Count == 0) return;
                tree.SelectedNode = tree.Nodes[0];
                tree.Nodes[0].Expand();
            };
        }

        private static bool HasExplorer()
        {
            try { return !WinPeBuilder.IsWinPe() && File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")); }
            catch (Exception) { return false; }
        }

        private static Bitmap Glyph(bool folder)
        {
            int s = Theme.S(16);
            Bitmap b = new Bitmap(s, s);
            using (Graphics g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float u = s / 16f;
                if (folder)
                {
                    using (SolidBrush back = new SolidBrush(Color.FromArgb(220, 160, 40)))
                    using (SolidBrush front = new SolidBrush(Color.FromArgb(250, 200, 80)))
                    {
                        g.FillRectangle(back, 1 * u, 3 * u, 6 * u, 3 * u);
                        g.FillRectangle(back, 1 * u, 4 * u, 14 * u, 10 * u);
                        g.FillRectangle(front, 1 * u, 6 * u, 14 * u, 8 * u);
                    }
                }
                else
                {
                    using (SolidBrush paper = new SolidBrush(Color.FromArgb(245, 245, 245)))
                    using (Pen edge = new Pen(Color.FromArgb(120, 130, 140), Math.Max(1f, u)))
                    {
                        PointF[] pts = { new PointF(3 * u, 1 * u), new PointF(10 * u, 1 * u), new PointF(13 * u, 4 * u), new PointF(13 * u, 15 * u), new PointF(3 * u, 15 * u) };
                        g.FillPolygon(paper, pts);
                        g.DrawPolygon(edge, pts);
                    }
                }
            }
            return b;
        }

        private static void Expand(TreeNode node)
        {
            if (node.Nodes.Count != 1 || node.Nodes[0].Tag != null) return;   // already filled
            node.Nodes.Clear();
            foreach (string d in SubDirs((string)node.Tag))
            {
                TreeNode n = new TreeNode(Path.GetFileName(d)); n.Tag = d; n.ImageKey = n.SelectedImageKey = "folder";
                if (SubDirs(d).Length > 0) n.Nodes.Add(new TreeNode("..."));
                node.Nodes.Add(n);
            }
        }

        private static string[] SubDirs(string d)
        {
            try
            {
                List<string> keep = new List<string>();
                foreach (string s in Directory.GetDirectories(d))
                {
                    try { if ((new DirectoryInfo(s).Attributes & FileAttributes.ReparsePoint) != 0) continue; } catch (Exception) { continue; }
                    keep.Add(s);
                }
                keep.Sort(StringComparer.OrdinalIgnoreCase);
                return keep.ToArray();
            }
            catch (Exception) { return new string[0]; }
        }

        private void Navigate(string dir)
        {
            TreeNode n = tree.SelectedNode;
            if (n != null)
            {
                n.Expand();
                foreach (TreeNode c in n.Nodes) if (string.Equals((string)c.Tag, dir, StringComparison.OrdinalIgnoreCase)) { tree.SelectedNode = c; return; }
            }
            Show(dir);
        }

        private void Show(string dir)
        {
            current = dir;
            lblPath.Text = Pretty(dir);
            List<ListViewItem> items = new List<ListViewItem>();
            foreach (string d in SubDirs(dir)) items.Add(Row(d, true, Path.GetFileName(d)));
            try
            {
                string[] files = Directory.GetFiles(dir);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (string f in files) items.Add(Row(f, false, Path.GetFileName(f)));
            }
            catch (Exception ex) { lblPath.Text = Pretty(dir) + "   (cannot be listed: " + ex.Message.Split('\r')[0] + ")"; }
            Fill(items);
        }

        private ListViewItem Row(string path, bool dir, string name)
        {
            string size = "", when = "", type = dir ? "Folder" : "";
            try
            {
                if (dir) when = Directory.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                else
                {
                    FileInfo fi = new FileInfo(path);
                    size = Util.Size(fi.Length);
                    when = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                    type = fi.Extension.TrimStart('.').ToUpperInvariant();
                }
            }
            catch (Exception) { }
            ListViewItem it = new ListViewItem(new string[] { name, size, when, type });
            it.Tag = path;
            it.ImageKey = dir ? "folder" : "file";
            it.Checked = picked.ContainsKey(path);
            return it;
        }

        private void Fill(List<ListViewItem> items)
        {
            filling = true;
            list.BeginUpdate();
            list.Items.Clear();
            list.Items.AddRange(items.ToArray());
            list.EndUpdate();
            filling = false;
        }

        // Searches below the folder being shown, by name ("report", "*.docx"); stops at 1000 hits.
        private void Find()
        {
            string q = txtFind.Text.Trim();
            if (q.Length == 0 || current == null) { if (current != null) Show(current); return; }
            string pattern = q.IndexOf('*') >= 0 || q.IndexOf('?') >= 0 ? q : "*" + q + "*";
            Regex rx = new Regex("^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase);
            Cursor = Cursors.WaitCursor;
            List<ListViewItem> hits = new List<ListViewItem>();
            try
            {
                Stack<string> dirs = new Stack<string>();
                dirs.Push(current);
                DateTime stop = DateTime.UtcNow.AddSeconds(30);
                while (dirs.Count > 0 && hits.Count < 1000 && DateTime.UtcNow < stop)
                {
                    string d = dirs.Pop();
                    foreach (string s in SubDirs(d))
                    {
                        if (rx.IsMatch(Path.GetFileName(s))) hits.Add(Row(s, true, Rel(s)));
                        dirs.Push(s);
                    }
                    try { foreach (string f in Directory.GetFiles(d)) if (rx.IsMatch(Path.GetFileName(f))) hits.Add(Row(f, false, Rel(f))); }
                    catch (Exception) { }
                }
            }
            finally { Cursor = Cursors.Default; }
            lblPath.Text = hits.Count + (hits.Count >= 1000 ? "+" : "") + " found for \"" + q + "\" in " + Pretty(current);
            Fill(hits);
        }

        // "E:  Windows  >  Users  >  ron" instead of the mount folder's long real path.
        private string Pretty(string dir)
        {
            for (int i = 0; i < rootPaths.Count; i++)
            {
                string r = rootPaths[i].TrimEnd('\\', '/');
                if (!dir.StartsWith(r, StringComparison.OrdinalIgnoreCase)) continue;
                string rest = dir.Substring(r.Length).Trim('\\', '/');
                return rootNames[i] + (rest.Length > 0 ? "  >  " + rest.Replace("\\", "  >  ").Replace("/", "  >  ") : "");
            }
            return dir;
        }

        private string Rel(string path)
        {
            return path.Length > current.Length ? path.Substring(current.Length).TrimStart('\\') : path;
        }

        private void UpdateSel()
        {
            int n = picked.Count;
            lblSel.Text = n == 0 ? "Nothing ticked yet." : n + " item(s) ticked.";
            btnCopy.Enabled = n > 0;
        }

        private void Restore()
        {
            if (picked.Count == 0) return;
            using (FolderBrowserDialog fb = new FolderBrowserDialog())
            {
                fb.Description = "Where should the files go? (A folder on another drive, a USB stick, or a network share.)";
                if (fb.ShowDialog(this) != DialogResult.OK) return;
                Destination = fb.SelectedPath;
            }
            Picked.Clear();
            Picked.AddRange(picked.Keys);
            foreach (string r in rootPaths)
            {
                if ((Destination.TrimEnd('\\') + "\\").StartsWith(r.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(this, "That folder is inside the opened backup, which is read-only. Pick a folder on another drive.", "DriveCloner");
                    return;
                }
            }
            SkipExisting = chkSkip.Checked;
            DialogResult = DialogResult.OK;
        }
    }
}
