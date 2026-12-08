using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // Where the free third-party tools that DriveCloner downloads on demand live (ClamAV, DiskSpd, 7-Zip's benchmark,
    // iPXE...). They are too big, or change too often, to bake into the rescue image, so they sit in a folder next to
    // DriveCloner.exe ("tools") or in a "DriveCloner-tools" folder at the root of any drive - normally the USB stick, so
    // the rescue environment finds what was downloaded on a normal PC, and a rescue PC with internet can add to it.
    internal static class ToolStore
    {
        public const string DriveFolder = "DriveCloner-tools";

        public static string AppTools
        {
            get { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath) ?? ".", "tools"); }
        }

        // Every folder that may hold tools, app folder first.
        public static List<string> Roots()
        {
            List<string> r = new List<string>();
            r.Add(AppTools);
            foreach (DriveInfo d in Drives()) r.Add(Path.Combine(d.Name, DriveFolder));
            return r;
        }

        // The first root that has rel (a file or folder below a root, e.g. @"ClamAV\clamscan.exe").
        public static string Find(string rel)
        {
            foreach (string root in Roots())
            {
                try
                {
                    string p = Path.Combine(root, rel);
                    if (File.Exists(p) || Directory.Exists(p)) return p;
                }
                catch (Exception) { }
            }
            return null;
        }

        // Places a download can go, best first: a drive that already has tools, then the app folder (not in the rescue
        // environment, where it is a RAM drive that is gone at the next boot), then removable drives, then the rest.
        public static List<string> SaveRoots()
        {
            List<string> have = new List<string>(), usb = new List<string>(), other = new List<string>();
            foreach (DriveInfo d in Drives())
            {
                string p = Path.Combine(d.Name, DriveFolder);
                bool exists = false;
                try { exists = Directory.Exists(p); } catch (Exception) { }
                if (exists) have.Add(p);
                else if (d.DriveType == DriveType.Removable) usb.Add(p);
                else other.Add(p);
            }
            List<string> r = new List<string>(have);
            if (!WinPeBuilder.IsWinPe()) r.Add(AppTools);
            r.AddRange(usb); r.AddRange(other);
            if (r.Count == 0) r.Add(AppTools);
            return r;
        }

        private static IEnumerable<DriveInfo> Drives()
        {
            DriveInfo[] all;
            try { all = DriveInfo.GetDrives(); } catch (Exception) { yield break; }
            string sys = "";
            try { sys = Path.GetPathRoot(Environment.SystemDirectory) ?? ""; } catch (Exception) { }
            foreach (DriveInfo d in all)
            {
                bool ok;
                try
                {
                    ok = d.IsReady && (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable) &&
                         !(WinPeBuilder.IsWinPe() && d.Name.Equals(sys, StringComparison.OrdinalIgnoreCase));
                }
                catch (Exception) { ok = false; }
                if (ok) yield return d;
            }
        }

        public static string Describe(string root)
        {
            if (root.Equals(AppTools, StringComparison.OrdinalIgnoreCase)) return "Next to DriveCloner.exe (" + root + ")";
            try
            {
                DriveInfo d = new DriveInfo(Path.GetPathRoot(root));
                string label = d.VolumeLabel;
                return d.Name.TrimEnd('\\') + "  " + (label.Length > 0 ? label : d.DriveType == DriveType.Removable ? "USB drive" : "Drive") +
                       "  (" + (d.AvailableFreeSpace / 1073741824L) + " GB free)";
            }
            catch (Exception) { return root; }
        }

        // Downloads url to dest (via a .part file). progress gets (bytes so far, total or -1). Throws on failure.
        public static void Download(string url, string dest, Action<long, long> progress, Func<bool> cancel)
        {
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch (Exception) { }   // TLS 1.2 on .NET 4.0
            Directory.CreateDirectory(Path.GetDirectoryName(dest));
            string part = dest + ".part";
            HttpWebRequest rq = (HttpWebRequest)WebRequest.Create(url);
            rq.UserAgent = "DriveCloner";
            rq.Timeout = 30000; rq.ReadWriteTimeout = 60000;
            using (HttpWebResponse rs = (HttpWebResponse)rq.GetResponse())
            using (Stream src = rs.GetResponseStream())
            using (FileStream dst = new FileStream(part, FileMode.Create, FileAccess.Write))
            {
                long total = rs.ContentLength, done = 0;
                byte[] buf = new byte[256 * 1024];
                int n; DateTime last = DateTime.MinValue;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    if (cancel != null && cancel()) throw new OperationCanceledException();
                    dst.Write(buf, 0, n);
                    done += n;
                    if (progress != null && (DateTime.UtcNow - last).TotalMilliseconds > 250) { progress(done, total); last = DateTime.UtcNow; }
                }
                if (total > 0 && done != total) throw new IOException("The download of " + url + " stopped early.");
                if (progress != null) progress(done, total);
            }
            if (File.Exists(dest)) File.Delete(dest);
            File.Move(part, dest);
        }

        // Runs a console tool, hands every output line (stdout and stderr) to onLine, and kills it when cancel says so.
        public static int Run(string exe, string args, Func<bool> cancel, Action<string> onLine)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false; psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
            psi.WorkingDirectory = Path.GetDirectoryName(exe);
            using (Process p = new Process())
            {
                p.StartInfo = psi;
                DataReceivedEventHandler h = delegate(object s, DataReceivedEventArgs e) { if (e.Data != null && onLine != null) onLine(e.Data); };
                p.OutputDataReceived += h; p.ErrorDataReceived += h;
                p.Start();
                p.BeginOutputReadLine(); p.BeginErrorReadLine();
                while (!p.WaitForExit(250))
                {
                    if (cancel != null && cancel())
                    {
                        try { p.Kill(); } catch (Exception) { }
                        p.WaitForExit(5000);
                        throw new OperationCanceledException();
                    }
                }
                p.WaitForExit();   // flushes the async readers
                return p.ExitCode;
            }
        }

        public static void CopyFolder(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
            foreach (string d in Directory.GetDirectories(src)) CopyFolder(d, Path.Combine(dst, Path.GetFileName(d)));
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct MemStatus { public uint Length, Load; public ulong Total, Avail, PageTotal, PageAvail, VirtTotal, VirtAvail, ExtAvail; }
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool GlobalMemoryStatusEx(ref MemStatus m);

        // Installed memory in bytes (0 if unknown).
        public static long MemoryBytes()
        {
            try
            {
                MemStatus m = new MemStatus();
                m.Length = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(MemStatus));
                return GlobalMemoryStatusEx(ref m) ? (long)m.Total : 0;
            }
            catch (Exception) { return 0; }
        }

        public static string Size(long bytes)
        {
            if (bytes >= 1073741824L) return (bytes / 1073741824.0).ToString("0.0") + " GB";
            if (bytes >= 1048576L) return (bytes / 1048576.0).ToString("0") + " MB";
            return (bytes / 1024.0).ToString("0") + " KB";
        }
    }

    // The window icons of the tool dialogs, drawn like the app's other icons (white line art on a coloured tile).
    internal static class ToolIcons
    {
        public static void Tile(Graphics g, string icon, Color fill, RectangleF r)
        {
            SmoothingMode old = g.SmoothingMode; g.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.FillRound(g, fill, r, r.Width * 0.2f);
            float u = r.Width / 24f, x = r.X, y = r.Y;
            Func<float, float, PointF> P = delegate(float a, float b) { return new PointF(x + a * u, y + b * u); };
            using (Pen p = new Pen(Color.White, Math.Max(1.5f, 1.8f * u)))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                if (icon == "shield")
                {
                    using (GraphicsPath s = new GraphicsPath())
                    {
                        s.AddLine(P(12, 5), P(18, 7.2f));
                        s.AddBezier(P(18, 7.2f), P(18, 13), P(16, 16.5f), P(12, 19));
                        s.AddBezier(P(12, 19), P(8, 16.5f), P(6, 13), P(6, 7.2f));
                        s.CloseFigure();
                        g.DrawPath(p, s);
                    }
                    g.DrawLines(p, new PointF[] { P(9.3f, 12), P(11.3f, 14), P(14.8f, 10.2f) });
                }
                else if (icon == "gauge")
                {
                    g.DrawArc(p, x + 5 * u, y + 6 * u, 14 * u, 14 * u, 150, 240);
                    g.DrawLine(p, P(12, 13), P(15.5f, 9.5f));
                    using (SolidBrush b = new SolidBrush(Color.White)) g.FillEllipse(b, x + 10.6f * u, y + 11.6f * u, 2.8f * u, 2.8f * u);
                }
                else if (icon == "netboot")
                {
                    g.DrawRectangle(p, x + 7 * u, y + 4.5f * u, 10 * u, 7 * u);
                    g.DrawLine(p, P(12, 11.5f), P(12, 15.5f));
                    g.DrawLine(p, P(5, 15.5f), P(19, 15.5f));
                    g.DrawLine(p, P(5, 15.5f), P(5, 18.5f)); g.DrawLine(p, P(12, 15.5f), P(12, 18.5f)); g.DrawLine(p, P(19, 15.5f), P(19, 18.5f));
                }
            }
            g.SmoothingMode = old;
        }
    }
}
