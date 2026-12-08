using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // Health colours shared by the dialogs.
    internal static class HealthLook
    {
        public static Color Fill(HealthVerdict v)
        {
            return v == HealthVerdict.Good ? Icons.Green : v == HealthVerdict.Caution ? Color.FromArgb(202, 128, 0) : v == HealthVerdict.Bad ? Icons.Red : Icons.Slate;
        }

        public static Color Text(HealthVerdict v)
        {
            return v == HealthVerdict.Good ? Theme.Ok : v == HealthVerdict.Caution ? Theme.Warn : v == HealthVerdict.Bad ? Theme.Bad : Theme.Sub;
        }

        // A pulse line (heart-beat) glyph in a 24x24 design box.
        public static void Pulse(Graphics g, RectangleF box, Color color)
        {
            float u = box.Width / 24f, x = box.X, y = box.Y;
            using (Pen p = new Pen(color, Math.Max(1.2f, 2f * u)))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                g.DrawLines(p, new PointF[] {
                    new PointF(x + 2 * u, y + 13 * u), new PointF(x + 7 * u, y + 13 * u), new PointF(x + 9.5f * u, y + 6 * u),
                    new PointF(x + 13.5f * u, y + 20 * u), new PointF(x + 16 * u, y + 11 * u), new PointF(x + 17.5f * u, y + 13 * u),
                    new PointF(x + 22 * u, y + 13 * u) });
            }
        }
    }

    // The painted part of the dialog: the verdict card and the grid of numbers.
    internal sealed class HealthView : Control, IThemed
    {
        private HealthReport rep;
        private string busy = "";

        public HealthView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void ThemeChanged() { Invalidate(); }
        public void Show(HealthReport r) { rep = r; busy = ""; Invalidate(); }
        public void Busy(string text) { busy = text; Invalidate(); }

        private static string Hours(long h)
        {
            if (h < 0) return "-";
            string s = h.ToString("N0", CultureInfo.InvariantCulture) + " h";
            if (h >= 24 * 365) s += "  (" + (h / (24.0 * 365)).ToString("0.0", CultureInfo.InvariantCulture) + " years)";
            else if (h >= 48) s += "  (" + (h / 24) + " days)";
            return s;
        }

        private static string Count(long v) { return v < 0 ? "-" : v.ToString("N0", CultureInfo.InvariantCulture); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : t.Win);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int pad = Theme.S(18), rad = Theme.S(8);
            using (Font big = new Font(Font.FontFamily, Font.SizeInPoints + 6f, FontStyle.Bold))
            using (Font bold = new Font(Font, FontStyle.Bold))
            {
                // ---- verdict card ----
                Rectangle vc = new Rectangle(0, 0, Width - 1, Theme.S(118));
                Theme.Card(g, vc, rad, t.Card, t.Line);
                if (busy.Length > 0 || rep == null)
                {
                    Theme.Write(g, busy.Length > 0 ? busy : "Pick a drive.", Font, t.Sub, new Rectangle(pad, vc.Y + pad, vc.Width - 2 * pad, Theme.S(40)), true);
                    return;
                }
                HealthVerdict v = rep.Verdict;
                RectangleF tile = new RectangleF(pad, vc.Y + Theme.S(18), Theme.S(56), Theme.S(56));
                Theme.FillRound(g, HealthLook.Fill(v), tile, Theme.S(12));
                HealthLook.Pulse(g, RectangleF.Inflate(tile, -Theme.S(12), -Theme.S(12)), Color.White);
                int tx = (int)tile.Right + Theme.S(16), tw = vc.Right - tx - pad;
                Theme.Write(g, rep.VerdictText, big, HealthLook.Text(v), new Rectangle(tx, vc.Y + Theme.S(12), tw, Theme.S(32)), false);
                string who = rep.Model.Length > 0 ? rep.Model : "Disk " + rep.DiskNumber;
                if (rep.Kind.Length > 0) who += "  -  " + rep.Kind;
                if (rep.Serial.Length > 0) who += "  -  SN " + rep.Serial;
                Theme.Write(g, who, Font, t.Sub, new Rectangle(tx, vc.Y + Theme.S(44), tw, Theme.S(18)), false);
                Theme.Write(g, rep.Summary, Font, t.Text, new Rectangle(tx, vc.Y + Theme.S(66), tw, vc.Bottom - vc.Y - Theme.S(72)), true);

                // ---- numbers ----
                Rectangle nc = new Rectangle(0, vc.Bottom + Theme.S(12), Width - 1, Height - vc.Bottom - Theme.S(13));
                Theme.Card(g, nc, rad, t.Card, t.Line);
                bool hdd = rep.Kind.StartsWith("Hard", StringComparison.Ordinal);
                List<string[]> cells = new List<string[]>();   // label, value, state (ok / warn / bad / "")
                cells.Add(new string[] { "Temperature", rep.TempC >= 0 ? rep.TempC + " \u00B0C" : "-", rep.TempC < 0 ? "" : rep.TempC >= (hdd ? 55 : 70) ? "warn" : "ok" });
                cells.Add(new string[] { "Powered on", Hours(rep.PowerOnHours), "" });
                cells.Add(new string[] { "Life left", rep.LifeLeft >= 0 ? rep.LifeLeft + " %" : hdd ? "n/a (hard disk)" : "-", rep.LifeLeft < 0 ? "" : rep.LifeLeft <= 10 ? "warn" : "ok" });
                cells.Add(new string[] { "SMART self-check", rep.SmartStatus.Length > 0 ? rep.SmartStatus : "-", rep.SmartStatus == "FAILED" ? "bad" : rep.SmartStatus == "Passed" ? "ok" : "" });
                if (rep.MediaErrors >= 0 || rep.Kind == "NVMe SSD")
                    cells.Add(new string[] { "Media errors", Count(rep.MediaErrors), rep.MediaErrors > 0 ? "warn" : rep.MediaErrors == 0 ? "ok" : "" });
                else
                    cells.Add(new string[] { "Reallocated sectors", Count(rep.Reallocated), rep.Reallocated > 0 ? "warn" : rep.Reallocated == 0 ? "ok" : "" });
                cells.Add(new string[] { "Pending sectors", Count(rep.Pending), rep.Pending > 0 ? "warn" : rep.Pending == 0 ? "ok" : "" });
                cells.Add(new string[] { "Uncorrectable errors", Count(rep.Uncorrectable), rep.Uncorrectable > 0 ? "warn" : rep.Uncorrectable == 0 ? "ok" : "" });
                cells.Add(new string[] { "Cable (CRC) errors", Count(rep.CrcErrors), rep.CrcErrors > 0 ? "warn" : rep.CrcErrors == 0 ? "ok" : "" });

                int cols = 2, rows = (cells.Count + 1) / 2;
                int cw = (nc.Width - 2 * pad - Theme.S(24)) / cols, rh = Math.Min(Theme.S(44), (nc.Height - Theme.S(24)) / rows);
                for (int i = 0; i < cells.Count; i++)
                {
                    int cx = nc.X + pad + (i % cols) * (cw + Theme.S(24)), cy = nc.Y + Theme.S(12) + (i / cols) * rh;
                    string[] c = cells[i];
                    Color dot = c[2] == "ok" ? t.Ok : c[2] == "warn" ? t.Warn : c[2] == "bad" ? t.Bad : t.Disabled;
                    using (SolidBrush b = new SolidBrush(dot)) g.FillEllipse(b, cx, cy + rh / 2 - Theme.S(4), Theme.S(8), Theme.S(8));
                    Theme.Write(g, c[0], Font, t.Sub, new Rectangle(cx + Theme.S(16), cy, cw / 2, rh), false);
                    TextRenderer.DrawText(g, c[1], bold, new Rectangle(cx + cw / 2, cy, cw - cw / 2, rh), c[2] == "warn" ? t.Warn : c[2] == "bad" ? t.Bad : t.Text,
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
                    if (i / cols < rows - 1)
                        using (Pen ln = new Pen(t.Line)) g.DrawLine(ln, cx, cy + rh - 1, cx + cw, cy + rh - 1);
                }
            }
        }
    }

    // Tools > Disk health: pick a drive, see its health; Full report and a read-only Surface scan from here.
    internal sealed class DiskHealthForm : Form
    {
        private readonly ComboBox cb = new FluentCombo();
        private readonly HealthView view = new HealthView();
        private readonly Label lblSource = new Label();
        private readonly Button btnReport = new FluentButton(), btnScan = new FluentButton(), btnAgain = new FluentButton();
        private readonly Font titleFont;
        private HealthReport current;
        private int generation;
        public DiskInfo ScanRequested;

        public DiskHealthForm(List<DiskInfo> disks, int select)
        {
            Text = "Disk health";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(620, 560);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            titleFont = new Font(Font.FontFamily, Font.SizeInPoints + 5f, FontStyle.Bold);

            Label title = new Label(); title.Text = "Disk health"; title.Font = titleFont; title.SetBounds(84, 18, 500, 30);
            Label sub = new Label();
            sub.Text = "What the drive reports about itself (SMART): warning signs show up here before a drive dies. Check before copying an old drive.";
            sub.ForeColor = Theme.Sub; sub.SetBounds(84, 48, 516, 36);
            Label ld = new Label(); ld.Text = "Drive"; ld.SetBounds(20, 103, 60, 20);
            cb.DropDownStyle = ComboBoxStyle.DropDownList; cb.SetBounds(84, 99, 408, 26);
            foreach (DiskInfo d in disks) cb.Items.Add(d);
            btnAgain.Text = "Check again"; btnAgain.SetBounds(500, 97, 100, 30);
            btnAgain.Click += delegate { Check(); };
            view.SetBounds(20, 140, 580, 340);
            lblSource.ForeColor = Theme.Sub; lblSource.SetBounds(20, 490, 580, 18);
            btnReport.Text = "Full report..."; btnReport.SetBounds(20, 518, 120, 30);
            btnReport.Click += delegate { ShowReport(); };
            btnScan.Text = "Surface scan..."; btnScan.SetBounds(148, 518, 130, 30);
            btnScan.Click += delegate
            {
                DiskInfo d = cb.SelectedItem as DiskInfo;
                if (d == null) return;
                ScanRequested = d; DialogResult = DialogResult.OK;
            };
            Button close = new FluentButton(); close.Text = "Close"; close.DialogResult = DialogResult.Cancel; close.SetBounds(510, 518, 90, 30);
            CancelButton = close;
            Controls.AddRange(new Control[] { title, sub, ld, cb, btnAgain, view, lblSource, btnReport, btnScan, close });

            for (int i = 0; i < disks.Count; i++) if (disks[i].Number == select) cb.SelectedIndex = i;
            if (cb.SelectedIndex < 0 && cb.Items.Count > 0) cb.SelectedIndex = 0;
            cb.SelectedIndexChanged += delegate { Check(); };
            Shown += delegate { Check(); };
            Theme.Apply(this);
            Ui.Fit(this);
        }

        protected override void Dispose(bool disposing) { if (disposing) titleFont.Dispose(); base.Dispose(disposing); }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float k = Ui.Factor();
            RectangleF r = new RectangleF(20 * k, 20 * k, 50 * k, 50 * k);
            Theme.FillRound(e.Graphics, Icons.Red, r, 10 * k);
            HealthLook.Pulse(e.Graphics, RectangleF.Inflate(r, -11 * k, -11 * k), Color.White);
        }

        // Reads on a background thread (smartctl may have to be downloaded the first time).
        private void Check()
        {
            DiskInfo d = cb.SelectedItem as DiskInfo;
            if (d == null) { view.Busy("No drives found."); return; }
            int gen = ++generation;
            view.Busy("Reading disk " + d.Number + "...");
            btnReport.Enabled = false; btnAgain.Enabled = false;
            lblSource.Text = "";
            Thread th = new Thread(delegate()
            {
                HealthReport r;
                try { r = SmartCtl.Read(d.Number); }
                catch (Exception ex) { r = new HealthReport(); r.DiskNumber = d.Number; r.Error = ex.Message; }
                try { BeginInvoke((Action)delegate { if (gen == generation) Done(r); }); } catch (Exception) { }
            });
            th.IsBackground = true;
            th.Start();
        }

        private void Done(HealthReport r)
        {
            current = r;
            view.Show(r);
            btnAgain.Enabled = true;
            btnReport.Enabled = r.RawText.Length > 0;
            lblSource.Text = r.Source == "Windows" ? "Read from Windows' own storage health (smartctl was not available, so fewer details)."
                           : r.Source.Length > 0 ? "Read with " + r.Source + " (smartmontools, open source)." : "";
        }

        // For the screenshot harness.
        public void Preview(HealthReport r) { Done(r); }

        private void ShowReport()
        {
            if (current == null || current.RawText.Length == 0) return;
            using (Form f = new Form())
            {
                f.Text = "Full SMART report - disk " + current.DiskNumber;
                f.StartPosition = FormStartPosition.CenterParent; f.ShowInTaskbar = false;
                f.ClientSize = new Size(760, 560);
                TextBox tb = new TextBox();
                tb.Multiline = true; tb.ReadOnly = true; tb.ScrollBars = ScrollBars.Both; tb.WordWrap = false;
                tb.Font = new Font(FontFamily.GenericMonospace, Ui.Pt(9f));
                tb.Text = current.RawText.Replace("\r\n", "\n").Replace("\n", "\r\n");
                tb.Dock = DockStyle.Fill;
                f.Controls.Add(tb);
                Theme.Apply(f);
                f.ShowDialog(this);
            }
        }
    }

    // Shown before a copy or backup when the source (or the copy's target) shows signs of failing.
    internal sealed class HealthWarnForm : Form
    {
        private readonly CheckBox chkSkip = new FluentCheck();
        public bool SkipBad { get { return chkSkip.Visible && chkSkip.Checked; } }

        public HealthWarnForm(DiskInfo disk, HealthReport r, bool isSource, bool offerSkip, bool skipNow)
        {
            Text = "DriveCloner - disk health";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(540, offerSkip ? 252 : 220);
            Font headFont = new Font(Font.FontFamily, Font.SizeInPoints + 2.5f, FontStyle.Bold);
            Disposed += delegate { headFont.Dispose(); };
            verdict = r.Verdict;
            Label h = new Label(); h.Font = headFont; h.SetBounds(84, 18, 440, 28);
            h.Text = "Disk " + disk.Number + (r.Verdict == HealthVerdict.Bad ? " is failing" : " shows warning signs");
            Label body = new Label(); body.SetBounds(84, 52, 440, 112);
            body.Text = r.Summary + "\r\n\r\n" + (isSource
                ? "Copy it once, now, onto a healthy drive, and avoid other heavy use: every extra hour of reading can lose more of it."
                : "This is the drive being written to. A copy onto a failing drive may not be readable later - consider another one.");
            chkSkip.Text = "Keep going past unreadable sectors (they become zeros in the copy)";
            chkSkip.SetBounds(84, 170, 440, 22); chkSkip.Visible = offerSkip; chkSkip.Checked = skipNow || r.Verdict == HealthVerdict.Bad || r.Pending > 0;
            int by = offerSkip ? 210 : 178;
            Button go = new FluentButton(); go.Text = "Continue"; ((FluentButton)go).Primary = true; go.DialogResult = DialogResult.OK; go.SetBounds(316, by, 110, 30);
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(434, by, 92, 30);
            AcceptButton = go; CancelButton = cancel;
            Controls.AddRange(new Control[] { h, body, chkSkip, go, cancel });
            Theme.Apply(this);
            Ui.Fit(this);
        }

        private readonly HealthVerdict verdict;

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float k = Ui.Factor();
            RectangleF r = new RectangleF(20 * k, 20 * k, 48 * k, 48 * k);
            Theme.FillRound(e.Graphics, HealthLook.Fill(verdict), r, 10 * k);
            HealthLook.Pulse(e.Graphics, RectangleF.Inflate(r, -11 * k, -11 * k), Color.White);
        }
    }

    internal sealed partial class MainForm
    {
        private void OpenDiskHealth(int select)
        {
            List<DiskInfo> disks;
            try { disks = Inventory.List(); } catch (Exception ex) { Info(ex.Message); return; }
            DiskInfo scan;
            using (DiskHealthForm f = new DiskHealthForm(disks, select))
            {
                if (f.ShowDialog(this) != DialogResult.OK || f.ScanRequested == null) return;
                scan = f.ScanRequested;
            }
            StartSurfaceScan(scan);
        }

        private void StartSurfaceScan(DiskInfo disk)
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            double hours = disk.Size / (120.0 * 1000 * 1000) / 3600;
            string time = hours < 1 ? Math.Max(1, (int)(hours * 60)) + " minutes" : hours.ToString("0.#", CultureInfo.InvariantCulture) + " hours";
            if (MessageBox.Show(this, "Read every sector of disk " + disk.Number + " (" + disk.Name + ", " + Util.Size(disk.Size) + ")?\r\n\r\n" +
                    "Nothing is written. It takes roughly " + time + " (much longer on a damaged drive) and can be stopped at any time.\r\n\r\n" +
                    "On a drive that is already failing, every hour of reading can lose more of it: if its data matters and the health check " +
                    "shows warnings, copy it first and scan afterwards.", "DriveCloner - surface scan",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            StartOp(delegate(Job j)
            {
                j.Note("Disk", "Disk " + disk.Number + " - " + disk.Name + " - SN " + disk.Serial + " - " + Util.Size(disk.Size));
                SurfaceScan.Run(j, disk);
            });
        }

        // Before a copy / backup: a quick SMART look at the source (and the copy's target). Returns false to cancel.
        // skipBad is turned on when the user keeps the "keep going past unreadable sectors" tick.
        private bool HealthGate(DiskInfo src, DiskInfo dst, CheckBox skipBad)
        {
            Cursor old = Cursor; Cursor = Cursors.WaitCursor;
            HealthReport rs = null, rd = null;
            try
            {
                try { rs = SmartCtl.ReadQuick(src.Number); } catch (Exception) { }
                if (dst != null) try { rd = SmartCtl.ReadQuick(dst.Number); } catch (Exception) { }
            }
            finally { Cursor = old; }
            if (rs != null && rs.Verdict >= HealthVerdict.Caution)
            {
                AppendLog("Disk health: disk " + src.Number + " - " + rs.VerdictText + ": " + rs.Summary);
                using (HealthWarnForm f = new HealthWarnForm(src, rs, true, skipBad != null, skipBad != null && skipBad.Checked))
                {
                    if (f.ShowDialog(this) != DialogResult.OK) return false;
                    if (skipBad != null && f.SkipBad) skipBad.Checked = true;
                }
            }
            if (rd != null && rd.Verdict >= HealthVerdict.Caution)
            {
                AppendLog("Disk health: disk " + dst.Number + " - " + rd.VerdictText + ": " + rd.Summary);
                using (HealthWarnForm f = new HealthWarnForm(dst, rd, false, false, false))
                    if (f.ShowDialog(this) != DialogResult.OK) return false;
            }
            return true;
        }
    }
}
