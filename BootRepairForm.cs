using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DriveCloner
{
    // Tools > "Repair Windows startup...": shows what the scan found (every disk with Windows or a boot partition),
    // the recommended repair already chosen, and the exact steps it will run. A partition change (format / create /
    // shrink / set active) needs an extra tick, and anything that can't work blocks the Repair button with the reason.
    internal sealed class BootRepairForm : Form
    {
        private BootScan scan;
        private readonly BootCards cards = new BootCards();
        private readonly Panel cardsBox = new Panel();
        private readonly ComboBox cbDefault = new FluentCombo();
        private readonly ComboBox cbDisk = new FluentCombo();
        private readonly CheckBox chkAll = new FluentCheck(), chkFresh = new FluentCheck(), chkChk = new FluentCheck(),
                                  chkUpdates = new FluentCheck(), chkSfc = new FluentCheck(), chkSure = new FluentCheck();
        private readonly PlanView plan = new PlanView();
        private readonly Panel planBox = new Panel();
        private readonly FluentButton go = new FluentButton();
        private bool filling;

        public BootOptions Options;
        public BootPlan Plan;
        public BootScan Scan { get { return scan; } }

        public BootRepairForm(BootScan first)
        {
            scan = first;
            Text = "Repair Windows startup";
            Font = new Font(Theme.FontName, Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(780, 676);

            Header head = new Header();
            head.Title = "Repair Windows startup";
            head.Sub = "Finds every Windows on this PC's drives, fixes or re-creates the boot partition and rebuilds the boot menu with all " +
                       "of them - with Windows' own tools (bcdboot, bcdedit, bootsect, diskpart, chkdsk). Your files and programs are not touched.";
            head.SetBounds(0, 0, 780, 84);

            Label lf = Section("Found on this PC", 16, 96);
            Button rescan = new FluentButton(); rescan.Text = "Scan again"; rescan.SetBounds(664, 92, 100, 28);
            rescan.Click += delegate { Rescan(); };
            cardsBox.SetBounds(16, 124, 748, 196); cardsBox.AutoScroll = true;
            cards.SetBounds(0, 0, 728, 10);
            cardsBox.Controls.Add(cards);

            Label lr = Section("Repair", 16, 334);
            Label l1 = new Label(); l1.Text = "Start this Windows by default:"; l1.SetBounds(16, 362, 360, 18);
            cbDefault.DropDownStyle = ComboBoxStyle.DropDownList; cbDefault.SetBounds(16, 382, 360, 24);
            Label l2 = new Label(); l2.Text = "Boot from (where the boot files go):"; l2.SetBounds(16, 414, 360, 18);
            cbDisk.DropDownStyle = ComboBoxStyle.DropDownList; cbDisk.SetBounds(16, 434, 360, 24);

            chkAll.SetBounds(16, 470, 360, 22);
            chkFresh.Text = "Start the boot menu fresh (the old one is saved first)"; chkFresh.SetBounds(16, 496, 360, 22);
            chkChk.Text = "Check the drives for errors first (chkdsk)"; chkChk.SetBounds(16, 522, 360, 22); chkChk.Checked = true;
            chkUpdates.Text = "Undo unfinished Windows updates (restart loops)"; chkUpdates.SetBounds(16, 548, 360, 22);
            chkSfc.Text = "Repair Windows system files (sfc - slow)"; chkSfc.SetBounds(16, 574, 360, 22);

            Label lp = Section("What will happen", 396, 334);
            planBox.SetBounds(396, 360, 368, 240); planBox.AutoScroll = true;
            plan.SetBounds(0, 0, 348, 10);
            planBox.Controls.Add(plan);

            chkSure.Text = "I understand the partition change marked above can't be undone"; chkSure.SetBounds(16, 630, 470, 22);
            go.Text = "Repair"; go.Primary = true; go.SetBounds(560, 626, 110, 34);
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(678, 626, 86, 34);
            go.Click += delegate { Accept(); };

            cbDefault.SelectedIndexChanged += delegate { if (!filling) { PickDiskFor(cbDefault.SelectedItem as WinInstall); Replan(); } };
            cbDisk.SelectedIndexChanged += delegate { if (!filling) { BootDisk d = cbDisk.SelectedItem as BootDisk; if (d != null) chkFresh.Checked = d.BcdState != "ok" || d.EspState != "ok"; Replan(); } };
            foreach (CheckBox c in new CheckBox[] { chkAll, chkFresh, chkChk, chkUpdates, chkSfc, chkSure })
                c.CheckedChanged += delegate { if (!filling) Replan(); };

            Controls.AddRange(new Control[] { head, lf, rescan, cardsBox, lr, l1, cbDefault, l2, cbDisk, chkAll, chkFresh, chkChk, chkUpdates, chkSfc,
                                              lp, planBox, chkSure, go, cancel });
            AcceptButton = go; CancelButton = cancel;
            Fill();
            Ui.Fit(this);
            Resize += delegate { FitInner(); };
            FitInner();
        }

        private Label Section(string text, int x, int y)
        {
            Label l = new Label(); l.Text = text; l.Font = new Font(Font, FontStyle.Bold); l.SetBounds(x, y, 360, 22);
            return l;
        }

        // Content width = box width, less the scroll bar when the content is taller than the box.
        private void FitInner()
        {
            int bar = SystemInformation.VerticalScrollBarWidth + 1;
            cards.Relayout();
            cards.Width = cardsBox.Width - (cards.Height > cardsBox.Height ? bar : 0);
            plan.Width = planBox.Width - bar;
            plan.Relayout();
            if (plan.Height <= planBox.Height) { plan.Width = planBox.Width; plan.Relayout(); }
        }

        private void Rescan()
        {
            Cursor = Cursors.WaitCursor;
            try { scan = BootRepair.Scan(); }
            catch (Exception ex) { MessageBox.Show(this, "The scan failed: " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            finally { Cursor = Cursors.Default; }
            Fill();
            FitInner();
        }

        private void Fill()
        {
            filling = true;
            BootOptions rec = BootRepair.Recommend(scan);
            cbDefault.Items.Clear();
            foreach (WinInstall w in scan.AllWindows()) cbDefault.Items.Add(w);
            if (rec.Default != null) cbDefault.SelectedItem = rec.Default;
            cbDisk.Items.Clear();
            foreach (BootDisk d in scan.Disks) if (d.Windows.Count > 0 || d.Esp != null) cbDisk.Items.Add(d);
            if (rec.Disk != null) cbDisk.SelectedItem = rec.Disk;
            int n = scan.AllWindows().Count;
            chkAll.Text = "Put every Windows found in the boot menu (" + n + " found)";
            chkAll.Checked = true; chkAll.Enabled = n > 1;
            chkFresh.Checked = rec.Fresh;
            chkUpdates.Checked = false; chkSfc.Checked = false; chkSure.Checked = false;
            cards.Scan = scan;
            filling = false;
            Replan();
        }

        private void PickDiskFor(WinInstall w)
        {
            if (w == null) return;
            BootDisk d = scan.DiskOf(w);
            if (d == null) return;
            filling = true;
            cbDisk.SelectedItem = d;
            chkFresh.Checked = d.BcdState != "ok" || d.EspState != "ok";
            filling = false;
        }

        private BootOptions Current()
        {
            BootOptions o = new BootOptions();
            o.Default = cbDefault.SelectedItem as WinInstall;
            o.Disk = cbDisk.SelectedItem as BootDisk;
            if (o.Default != null)
            {
                if (chkAll.Checked) o.Entries.AddRange(scan.AllWindows());
                else o.Entries.Add(o.Default);
            }
            o.Fresh = chkFresh.Checked;
            o.Chkdsk = chkChk.Checked;
            o.RevertUpdates = chkUpdates.Checked;
            o.Sfc = chkSfc.Checked;
            o.AllowPartitionChange = chkSure.Checked;
            return o;
        }

        private void Replan()
        {
            BootOptions o = Current();
            BootPlan p = BootRepair.Plan(scan, o);
            plan.Plan = p;
            cards.Default = o.Default;
            cards.Target = o.Disk;
            chkSure.Visible = p.Risky.Count > 0;
            go.Enabled = p.Blockers.Count == 0 && (p.Risky.Count == 0 || chkSure.Checked);
            FitInner();
        }

        private void Accept()
        {
            Options = Current();
            Plan = BootRepair.Plan(scan, Options);
            if (Plan.Blockers.Count > 0) return;
            if (Plan.Risky.Count > 0 && !Options.AllowPartitionChange) return;
            string msg = "Repair the startup of " + Options.Default.Short + " on " + Options.Disk.ToString().Split(new string[] { "  -  " }, StringSplitOptions.None)[0] + "?\r\n\r\n";
            foreach (string r in Plan.Risky) msg += "!  " + r + "\r\n";
            msg += "\r\nThe old boot menu is saved first. Files and programs are not touched.";
            if (MessageBox.Show(this, msg, Text, MessageBoxButtons.OKCancel, Plan.Risky.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Question) != DialogResult.OK) return;
            DialogResult = DialogResult.OK;
            Close();
        }

        // ------------------------------------------------------------------------------------------------------------

        private sealed class Header : Control, IThemed
        {
            public string Title = "", Sub = "";
            public Header() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true); }
            public void ThemeChanged() { Invalidate(); }
            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                Palette t = Theme.Cur;
                using (SolidBrush b = new SolidBrush(t.Card)) g.FillRectangle(b, ClientRectangle);
                using (Pen p = new Pen(t.Line)) g.DrawLine(p, 0, Height - 1, Width, Height - 1);
                float s = Theme.S(40);
                Icons.Tile(g, "tools", Icons.Red, new RectangleF(Theme.S(16), Theme.S(16), s, s), Theme.S(6));
                int x = Theme.S(70);
                using (Font big = new Font(Font.FontFamily, Font.Size * 1.35f, FontStyle.Bold))
                    TextRenderer.DrawText(g, Title, big, new Rectangle(x, Theme.S(12), Width - x - Theme.S(12), Theme.S(26)), t.Text, TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(g, Sub, Font, new Rectangle(x, Theme.S(38), Width - x - Theme.S(16), Height - Theme.S(42)), t.Sub,
                                      TextFormatFlags.Left | TextFormatFlags.WordBreak);
            }
        }

        // One card per disk: what it is, the state of its boot partition and menu, and the Windows installs on it.
        private sealed class BootCards : Control, IThemed
        {
            private BootScan scan;
            public WinInstall Default;
            public BootDisk Target;
            public BootScan Scan { set { scan = value; Relayout(); } }

            public BootCards() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true); }
            public void ThemeChanged() { Invalidate(); }

            private int Row { get { return Theme.S(22); } }
            private int CardH(BootDisk d) { return Theme.S(58) + Row * Math.Max(1, d.Windows.Count + d.Locked.Count) + Theme.S(6); }

            public void Relayout()
            {
                int h = Theme.S(4);
                if (scan != null)
                {
                    foreach (BootDisk d in scan.Disks) h += CardH(d) + Theme.S(8);
                    if (scan.Disks.Count == 0) h = Theme.S(70);
                }
                Height = h;
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                Palette t = Theme.Cur;
                using (SolidBrush b = new SolidBrush(Parent != null ? Parent.BackColor : t.Win)) g.FillRectangle(b, ClientRectangle);
                if (scan == null) return;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                if (scan.Disks.Count == 0)
                {
                    Theme.Card(g, new RectangleF(0, 0, Width, Theme.S(62)), Theme.S(6), t.Card, t.Line);
                    Theme.Write(g, "No drive with Windows or a boot partition was found. If Windows is encrypted with BitLocker, unlock it first " +
                                   "(Tools > Unlock a BitLocker drive), then press Scan again.", Font, t.Sub,
                                new Rectangle(Theme.S(14), Theme.S(10), Width - Theme.S(28), Theme.S(44)), true);
                    return;
                }
                int y = 0;
                using (Font bold = new Font(Font, FontStyle.Bold))
                foreach (BootDisk d in scan.Disks)
                {
                    int h = CardH(d);
                    bool target = d == Target;
                    Theme.Card(g, new RectangleF(0, y, Width, h), Theme.S(6), t.Card, target ? t.Accent : t.Line);
                    if (target) using (Pen p = new Pen(t.Accent, 2f)) using (GraphicsPath gp = Theme.Round(new RectangleF(1, y + 1, Width - 2, h - 2), Theme.S(6))) g.DrawPath(p, gp);
                    int pad = Theme.S(12), icon = Theme.S(32);
                    Icons.Tile(g, "disk", d.Gpt ? Icons.Blue : Icons.Slate, new RectangleF(pad, y + Theme.S(12), icon, icon), Theme.S(5));
                    int x = pad + icon + Theme.S(12);

                    string pill = d.Gpt ? "GPT  -  UEFI" : "MBR  -  Legacy";
                    Size ps = TextRenderer.MeasureText(pill, Font);
                    Rectangle pr = new Rectangle(Width - pad - ps.Width - Theme.S(14), y + Theme.S(10), ps.Width + Theme.S(14), Theme.S(22));
                    Theme.FillRound(g, t.NavSel, pr, Theme.S(11));
                    TextRenderer.DrawText(g, pill, Font, pr, t.Sub, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                    if (target)
                    {
                        string tag = "Boots from here";
                        Size ts = TextRenderer.MeasureText(tag, Font);
                        Rectangle tr = new Rectangle(pr.X - ts.Width - Theme.S(22), pr.Y, ts.Width + Theme.S(14), pr.Height);
                        Theme.FillRound(g, t.Accent, tr, Theme.S(11));
                        TextRenderer.DrawText(g, tag, Font, tr, t.OnAccent, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                        pr = tr;
                    }
                    string title = "Disk " + d.Info.Number + "   " + (d.Info.Name.Length > 0 ? d.Info.Name : "Drive") + "   " + Util.Size(d.Info.Size);
                    Theme.Write(g, title, bold, t.Text, new Rectangle(x, y + Theme.S(9), pr.X - x - Theme.S(8), Theme.S(22)), false);

                    Color sc; string st = Status(d, out sc);
                    int dot = Theme.S(8);
                    using (SolidBrush b = new SolidBrush(sc)) g.FillEllipse(b, x, y + Theme.S(36), dot, dot);
                    Theme.Write(g, st, Font, t.Sub, new Rectangle(x + dot + Theme.S(8), y + Theme.S(30), Width - x - dot - Theme.S(20), Theme.S(20)), false);

                    int ry = y + Theme.S(58);
                    using (Pen line = new Pen(t.Line)) g.DrawLine(line, x, ry - Theme.S(4), Width - pad, ry - Theme.S(4));
                    foreach (WinInstall w in d.Windows)
                    {
                        WinLogo(g, new RectangleF(x, ry + Theme.S(5), Theme.S(12), Theme.S(12)), t.Accent);
                        string text = w.Root.TrimEnd('\\') + "   " + w.Name + (w.Build.Length > 0 ? "  -  build " + w.Build : "") +
                                      (w.Size > 0 ? "  -  " + Util.Size(w.Free) + " free of " + Util.Size(w.Size) : "") + (w.Running ? "  -  running now" : "");
                        int tx = x + Theme.S(22);
                        Theme.Write(g, text, Font, t.Text, new Rectangle(tx, ry, Width - tx - Theme.S(110), Row), false);
                        if (w == Default)
                            Theme.Write(g, "Default", bold, t.Accent, new Rectangle(Width - pad - Theme.S(90), ry, Theme.S(90), Row), false);
                        ry += Row;
                    }
                    foreach (string l in d.Locked)
                    {
                        Theme.Write(g, l + "   locked by BitLocker - unlock it (Tools > Unlock a BitLocker drive) to include it", Font, t.Warn,
                                    new Rectangle(x + Theme.S(22), ry, Width - x - Theme.S(34), Row), false);
                        ry += Row;
                    }
                    if (d.Windows.Count + d.Locked.Count == 0)
                        Theme.Write(g, "No Windows on this disk", Font, t.Sub, new Rectangle(x + Theme.S(22), ry, Width - x - Theme.S(34), Row), false);
                    y += h + Theme.S(8);
                }
            }

            private static void WinLogo(Graphics g, RectangleF r, Color c)
            {
                float gap = r.Width * 0.1f, s = (r.Width - gap) / 2f;
                using (SolidBrush b = new SolidBrush(c))
                {
                    g.FillRectangle(b, r.X, r.Y, s, s); g.FillRectangle(b, r.X + s + gap, r.Y, s, s);
                    g.FillRectangle(b, r.X, r.Y + s + gap, s, s); g.FillRectangle(b, r.X + s + gap, r.Y + s + gap, s, s);
                }
            }

            private static string Status(BootDisk d, out Color c)
            {
                Palette t = Theme.Cur;
                string part = d.Gpt ? "EFI partition" : "Active partition";
                switch (d.EspState)
                {
                    case "missing": c = t.Bad; return "No EFI partition - this disk can't start Windows in UEFI mode";
                    case "none": c = t.Bad; return "No active (boot) partition - the BIOS finds nothing to start";
                    case "damaged": c = t.Bad; return part + " can't be read - its file system is damaged";
                }
                string info = part + " OK (" + d.Esp.Fs + ", " + Util.Size(d.Esp.Size) + ")";
                if (d.BcdState == "missing") { c = t.Warn; return info + ", but the boot menu is missing"; }
                if (d.BcdState == "damaged") { c = t.Warn; return info + ", but the boot menu is damaged"; }
                if (d.BcdEntries == 0) { c = t.Warn; return info + ", but the boot menu has no Windows in it"; }
                c = t.Ok;
                return info + "  -  boot menu: " + d.BcdEntries + " Windows";
            }
        }

        // The plan as a list: steps, partition changes (warning colour), blockers (red) and notes.
        private sealed class PlanView : Control, IThemed
        {
            private BootPlan plan;
            public BootPlan Plan { set { plan = value; Relayout(); } }
            public PlanView() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true); }
            public void ThemeChanged() { Invalidate(); }

            private sealed class Line { public string Text; public char Kind; }   // s step, r risky, b blocker, n note

            private List<Line> Lines()
            {
                List<Line> l = new List<Line>();
                if (plan == null) return l;
                foreach (string s in plan.Blockers) l.Add(new Line { Text = s, Kind = 'b' });
                foreach (string s in plan.Steps) l.Add(new Line { Text = s, Kind = plan.Risky.Contains(s) ? 'r' : 's' });
                foreach (string s in plan.Notes) l.Add(new Line { Text = s, Kind = 'n' });
                return l;
            }

            private int TextW { get { return Width - Theme.S(48); } }

            public void Relayout()
            {
                int h = Theme.S(12);
                foreach (Line l in Lines()) h += Measure(l.Text) + Theme.S(8);
                Height = Math.Max(h + Theme.S(4), Theme.S(60));
                Invalidate();
            }

            private int Measure(string s)
            {
                return TextRenderer.MeasureText(s, Font, new Size(Math.Max(50, TextW), 1000), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding).Height;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                Palette t = Theme.Cur;
                using (SolidBrush b = new SolidBrush(Parent != null ? Parent.BackColor : t.Win)) g.FillRectangle(b, ClientRectangle);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Theme.Card(g, new RectangleF(0, 0, Width, Height), Theme.S(6), t.Card, t.Line);
                int y = Theme.S(10), n = 0;
                foreach (Line l in Lines())
                {
                    int h = Measure(l.Text);
                    Rectangle mark = new Rectangle(Theme.S(12), y + Theme.S(1), Theme.S(18), Theme.S(18));
                    Color fg = t.Text;
                    if (l.Kind == 's')
                    {
                        n++;
                        Theme.FillRound(g, t.NavSel, mark, Theme.S(9));
                        TextRenderer.DrawText(g, n.ToString(), Font, mark, t.Sub, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                    }
                    else
                    {
                        Color c = l.Kind == 'b' ? t.Bad : l.Kind == 'r' ? t.Warn : t.Sub;
                        Theme.FillRound(g, c, mark, Theme.S(9));
                        using (Font bf = new Font(Font, FontStyle.Bold)) TextRenderer.DrawText(g, l.Kind == 'n' ? "i" : "!", bf, mark, t.Card, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                        fg = l.Kind == 'n' ? t.Sub : c;
                        if (l.Kind == 'r') fg = t.Text;
                    }
                    Theme.Write(g, l.Text, Font, fg, new Rectangle(Theme.S(38), y, TextW, h + Theme.S(2)), true);
                    y += h + Theme.S(8);
                }
            }
        }
    }
}
