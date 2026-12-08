using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace DriveCloner
{
    // RAM test: MemTest86+ (GPL v2, memtest.org) as an ISO on the Ventoy boot USB, so any PC can boot it from the
    // menu, and Windows Memory Diagnostic (mdsched) on a normal Windows, with its last result read from the event log.
    internal static class MemTest
    {
        private const string Site = "https://memtest.org/";
        private const string Fallback = "9.10";   // used when the site's page cannot be read

        public static string FindExisting(string root)
        {
            try
            {
                string[] found = Directory.GetFiles(root, "memtest86plus*.iso", SearchOption.TopDirectoryOnly);
                return found.Length > 0 ? found[0] : null;
            }
            catch (Exception) { return null; }
        }

        private static string LatestVersion(Job job)
        {
            try
            {
                string html = Ventoy.HttpGetString(Site);
                Match m = Regex.Match(html, "download/v([0-9][0-9.]*)/mt86plus_\\1_x86_64\\.iso\\.zip");
                if (m.Success) return m.Groups[1].Value;
            }
            catch (Exception ex) { job.Log("Could not read " + Site + " (" + ex.Message.Split('\r')[0] + ") - trying version " + Fallback + "."); }
            return Fallback;
        }

        // Download the 64-bit ISO (boots in UEFI and Legacy mode), check it against the site's sha256sum.txt and put the
        // ISO on the Ventoy partition. Returns the ISO's path.
        public static string Download(Job job, string root)
        {
            job.Begin("Looking up the latest MemTest86+", 0);
            Ventoy.PrepareNetwork();
            string ver = LatestVersion(job);
            string folder = Site + "download/v" + ver + "/";
            string zipName = "mt86plus_" + ver + "_x86_64.iso.zip";
            string zip = Path.Combine(Path.GetTempPath(), "DriveCloner-" + zipName);
            job.Log("Downloading " + folder + zipName);
            try { Ventoy.HttpDownload(folder + zipName, zip, job, "Downloading MemTest86+ " + ver, null); }
            catch (WebException ex) { throw new IOException("The MemTest86+ download failed (" + ex.Message + ")."); }
            try
            {
                string actual = Ventoy.Sha256(zip, job, "Checking the download");
                string listed = null;
                try
                {
                    Match m = Regex.Match(Ventoy.HttpGetString(folder + "sha256sum.txt"), "(?im)^\\s*([0-9a-f]{64})\\s+\\*?" + Regex.Escape(zipName) + "\\s*$");
                    if (m.Success) listed = m.Groups[1].Value.ToLowerInvariant();
                }
                catch (Exception) { }
                if (listed == null) job.Log("Note: memtest.org's checksum list could not be read, so the download was not checked against it.");
                else if (listed != actual) throw new IOException("The MemTest86+ download does not match memtest.org's checksum - it was not used.");

                string target = Path.Combine(root, "memtest86plus-" + ver + "-x86_64.iso");
                job.Begin("Putting MemTest86+ on the USB", 0);
                using (ZipArchive a = ZipFile.OpenRead(zip))
                {
                    ZipArchiveEntry iso = null;
                    foreach (ZipArchiveEntry e in a.Entries) if (e.Name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)) { iso = e; break; }
                    if (iso == null) throw new IOException("The MemTest86+ zip has no ISO in it.");
                    string part = target + ".part";
                    using (Stream s = iso.Open()) using (FileStream f = new FileStream(part, FileMode.Create, FileAccess.Write)) s.CopyTo(f);
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(part, target);
                }
                return target;
            }
            finally { try { File.Delete(zip); } catch (Exception) { } }
        }

        // ---- Windows Memory Diagnostic (full Windows only; WinPE has no mdsched) ----

        public static string MdschedPath { get { return Path.Combine(Environment.SystemDirectory, "mdsched.exe"); } }
        public static Func<bool> AvailableProvider = delegate { return !WinPeBuilder.IsWinPe() && File.Exists(MdschedPath); };   // screenshots override
        public static bool WindowsToolAvailable { get { return AvailableProvider(); } }

        public static void StartWindowsTool()
        {
            ProcessStartInfo psi = new ProcessStartInfo(MdschedPath);
            psi.UseShellExecute = true;
            Process.Start(psi);   // shows Windows' own "Restart now and check / Check next time" choice
        }

        // The last Windows Memory Diagnostic result: "when: message", or null when it has never run.
        public static Func<string> LastResultProvider = ReadLastResult;
        private static string ReadLastResult()
        {
            try
            {
                EventLogQuery q = new EventLogQuery("System", PathType.LogName,
                    "*[System[Provider[@Name='Microsoft-Windows-MemoryDiagnostics-Results']]]");
                q.ReverseDirection = true;
                using (EventLogReader r = new EventLogReader(q))
                using (EventRecord e = r.ReadEvent())
                {
                    if (e == null) return null;
                    string text = null;
                    try { text = e.FormatDescription(); } catch (Exception) { }
                    if (string.IsNullOrEmpty(text)) text = e.Id == 1101 ? "No memory errors were found." : e.Id == 1102 ? "Memory errors were found." : "Event " + e.Id + ".";
                    return (e.TimeCreated.HasValue ? e.TimeCreated.Value.ToString("yyyy-MM-dd HH:mm") + ": " : "") + text.Trim();
                }
            }
            catch (Exception) { return null; }
        }
    }

    // Tools / Boot USB > RAM test: MemTest86+ for the boot USB, and Windows Memory Diagnostic for this PC.
    internal sealed class RamTestForm : Form
    {
        private readonly Label lblUsb = new Label(), lblWin = new Label();
        private readonly Button btnUsb = new FluentButton(), btnWin = new FluentButton();
        private Font titleFont, headFont;
        private readonly string usbRoot;
        public string DownloadTo;   // set when the user asks for MemTest86+ on the USB: the main window downloads it

        public RamTestForm(string ventoyRoot)
        {
            usbRoot = ventoyRoot;
            Text = "RAM test";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(620, 534);
            titleFont = new Font(Font.FontFamily, Font.SizeInPoints + 5f, FontStyle.Bold);
            headFont = new Font(Font.FontFamily, Font.SizeInPoints + 1.5f, FontStyle.Bold);

            Label title = new Label(); title.Text = "RAM test"; title.Font = titleFont; title.SetBounds(84, 18, 500, 30);
            Label sub = new Label();
            sub.Text = "Bad memory causes random crashes, blue screens and corrupted files - and can spoil a backup. Test it before you trust a PC.";
            sub.ForeColor = Theme.Sub; sub.SetBounds(84, 48, 516, 36);

            RemoteCard usb = new RemoteCard(); usb.SetBounds(20, 96, 580, 200);
            Label h1 = new Label(); h1.Text = "MemTest86+ on the boot USB"; h1.Font = headFont; h1.SetBounds(18, 14, 400, 24);
            Label t1 = new Label();
            t1.Text = "Tests every byte of RAM outside Windows, on any PC - UEFI or old Legacy BIOS. Boot the USB, pick memtest86plus from the menu " +
                      "and let it finish at least one full pass (red lines are errors). Free and open source (GPL), downloaded from memtest.org.";
            t1.SetBounds(18, 42, 548, 66);
            lblUsb.SetBounds(18, 110, 548, 36);
            btnUsb.SetBounds(18, 154, 260, 30); ((FluentButton)btnUsb).Primary = true;
            usb.Controls.AddRange(new Control[] { h1, t1, lblUsb, btnUsb });

            RemoteCard win = new RemoteCard(); win.SetBounds(20, 310, 580, 166);
            Label h2 = new Label(); h2.Text = "Windows Memory Diagnostic on this PC"; h2.Font = headFont; h2.SetBounds(18, 14, 400, 24);
            Label t2 = new Label();
            t2.Text = "Built into Windows: the PC restarts, tests its RAM for about 15 minutes, then starts Windows again and reports the result.";
            t2.SetBounds(18, 42, 548, 36);
            lblWin.SetBounds(18, 80, 548, 36);
            btnWin.Text = "Restart and test...";
            btnWin.SetBounds(18, 122, 180, 30);
            win.Controls.AddRange(new Control[] { h2, t2, lblWin, btnWin });

            Button close = new FluentButton(); close.Text = "Close"; close.DialogResult = DialogResult.Cancel; close.SetBounds(510, 490, 90, 30);
            CancelButton = close;
            Controls.AddRange(new Control[] { title, sub, usb, win, close });

            string existing = usbRoot != null ? MemTest.FindExisting(usbRoot) : null;
            if (usbRoot == null)
            {
                lblUsb.ForeColor = Theme.Warn;
                lblUsb.Text = "No Ventoy boot USB found. Plug it in, or make one on the Boot USB page first.";
                btnUsb.Text = "Put MemTest86+ on the USB"; btnUsb.Enabled = false;
            }
            else if (existing != null)
            {
                lblUsb.ForeColor = Theme.Ok;
                lblUsb.Text = Path.GetFileName(existing) + " is on " + usbRoot + " - ready to boot.";
                btnUsb.Text = "Update to the latest version";
            }
            else
            {
                lblUsb.ForeColor = Theme.Sub;
                lblUsb.Text = "Boot USB found at " + usbRoot + ". MemTest86+ (about 5 MB) is not on it yet.";
                btnUsb.Text = "Put MemTest86+ on the USB";
            }
            btnUsb.Click += delegate { DownloadTo = usbRoot; DialogResult = DialogResult.OK; Close(); };

            if (!MemTest.WindowsToolAvailable)
            {
                lblWin.ForeColor = Theme.Sub;
                lblWin.Text = WinPeBuilder.IsWinPe() ? "Not available on the rescue USB - use MemTest86+ above." : "mdsched.exe is missing from this Windows.";
                btnWin.Enabled = false;
            }
            else
            {
                string last = MemTest.LastResultProvider();
                lblWin.ForeColor = last == null ? Theme.Sub : Regex.IsMatch(last, "\\bno (memory )?errors", RegexOptions.IgnoreCase) ? Theme.Ok : Theme.Warn;
                lblWin.Text = last == null ? "It has not run on this PC yet." : "Last result " + last;
            }
            btnWin.Click += delegate
            {
                try { MemTest.StartWindowsTool(); Close(); }
                catch (Exception ex) { lblWin.ForeColor = Theme.Bad; lblWin.Text = "Could not start it: " + ex.Message.Split('\r')[0]; }
            };
            Theme.Apply(this);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Icons.Tile(e.Graphics, "ram", Icons.Green, new RectangleF(20, 20, 50, 50), 10);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { titleFont.Dispose(); headFont.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
