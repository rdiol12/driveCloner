// Tools > "Fix a bad update": why a Windows that is not running broke, and the fix. Pages: What happened (likely
// cause + the last 30 days), Updates (remove one, roll back unfinished ones, pause), Drivers (remove an added driver),
// Crashes (what each crash dump says). The work is in UpdateFix.cs.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    internal sealed class UpdateFixForm : Form
    {
        public const int PageWhat = 0, PageUpdates = 1, PageDrivers = 2, PageCrashes = 3;
        private const string Title0 = "Fix a bad update";
        private static readonly string[] PageNames = { "What happened", "Updates", "Drivers", "Crashes" };
        private static readonly string[] PageIcons = { "history", "update", "chip", "bug" };
        private static readonly string[] PageHints =
        {
            "What changed and what went wrong in the last 30 days, and the likely cause.",
            "Updates installed on this Windows, newest first. Remove the one that broke it, or roll back an unfinished one.",
            "Drivers added to this Windows, newest first. Removing one lets Windows go back to the driver it had before.",
            "What each crash dump says: the stop code, what it means, and the driver it points to."
        };

        private FixScan scan;
        private readonly List<string> roots = new List<string>();
        private int page = -1;
        private readonly Panel[] pages = new Panel[4];
        private readonly ComboBox cboWin = new FluentCombo();
        private readonly FluentButton btnRescan = new FluentButton();
        private readonly Label lblStatus = new Label();
        private Font titleFont, pageFont, cardFont;
        private Rectangle[] navRects = new Rectangle[0];
        private int navHover = -1;
        private readonly bool preview;
        private bool busy;
        private string emptyReason;

        public UpdateFixForm(int startPage) : this(startPage, null) { }

        // fake: a made-up scan (screenshots).
        public UpdateFixForm(int startPage, FixScan fake)
        {
            preview = fake != null;
            Text = Title0;
            Font = new Font(Theme.FontName, Ui.Pt(9f));
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            ClientSize = new Size(1180, 740);
            MinimumSize = new Size(980, 600);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            titleFont = Theme.Semibold(Font, Font.SizeInPoints + 6f);
            pageFont = Theme.Semibold(Font, Font.SizeInPoints + 4f);
            cardFont = Theme.Semibold(Font, Font.SizeInPoints + 1f);

            cboWin.DropDownStyle = ComboBoxStyle.DropDownList;
            cboWin.SelectedIndexChanged += delegate { if (!preview && cboWin.SelectedIndex >= 0 && cboWin.SelectedIndex < roots.Count) Rescan(); };
            btnRescan.Text = "Scan again";
            btnRescan.Click += delegate { Rescan(); };
            lblStatus.ForeColor = Theme.Sub;
            lblStatus.AutoEllipsis = true;
            Controls.AddRange(new Control[] { cboWin, btnRescan, lblStatus });

            pages[PageWhat] = BuildWhat();
            pages[PageUpdates] = BuildUpdates();
            pages[PageDrivers] = BuildDrivers();
            pages[PageCrashes] = BuildCrashes();
            foreach (Panel p in pages) { p.Visible = false; Controls.Add(p); }

            Ui.Fit(this);
            ShowPage(startPage);
            if (preview) { cboWin.Items.Add(fake.Root.TrimEnd('\\') + "  Windows"); cboWin.SelectedIndex = 0; Present(fake); }
            Load += delegate
            {
                Rectangle wa = Screen.FromControl(this).WorkingArea;
                if (!preview && (wa.Width < Width || wa.Height < Height)) WindowState = FormWindowState.Maximized;
            };
            Shown += delegate { if (!preview) FindWindows(); };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { titleFont.Dispose(); pageFont.Dispose(); cardFont.Dispose(); }
            base.Dispose(disposing);
        }

        // "action:updatefix" / "action:crashes" (Start menu, All tools) -> the page it opens; -1 for other targets.
        public static int PageFor(string target)
        {
            switch ((target ?? "").ToLowerInvariant())
            {
                case "action:updatefix": return PageWhat;
                case "action:crashes": return PageCrashes;
                default: return -1;
            }
        }

        // Screenshots: open a page with one of its rows selected.
        internal void PreviewPage(int p, int row)
        {
            ShowPage(p);
            FlatList l = p == PageUpdates ? upList : p == PageDrivers ? drvList : p == PageCrashes ? crashList : whatList;
            if (row >= 0 && row < l.Rows.Count) l.SetRows(l.Rows, l.Rows[row].Tag);
            ActiveControl = l;
        }

        // ---- frame -------------------------------------------------------------------------------------------------

        private static int S(float px) { return Theme.S(px); }
        private int NavW { get { return S(232); } }
        private int HeadH { get { return S(84); } }
        private Rectangle Content { get { return new Rectangle(NavW + S(12), HeadH, ClientSize.Width - NavW - S(36), ClientSize.Height - HeadH - S(40)); } }

        protected override void OnResize(EventArgs e) { base.OnResize(e); DoLayout(); Invalidate(); }

        private void DoLayout()
        {
            if (cboWin == null) return;
            int w = ClientSize.Width;
            cboWin.SetBounds(w - S(24) - S(300), S(26), S(300), S(28));
            btnRescan.SetBounds(cboWin.Left - S(12) - S(120), S(24), S(120), S(32));
            lblStatus.SetBounds(NavW + S(12), ClientSize.Height - S(32), w - NavW - S(36), S(24));
            Rectangle c = Content;
            foreach (Panel p in pages) if (p != null) p.Bounds = c;
            navRects = new Rectangle[PageNames.Length];
            for (int i = 0; i < navRects.Length; i++) navRects[i] = new Rectangle(S(12), HeadH + S(4) + i * S(40), NavW - S(20), S(36));
        }

        private int NavHit(Point p) { for (int i = 0; i < navRects.Length; i++) if (navRects[i].Contains(p)) return i; return -1; }
        protected override void OnMouseMove(MouseEventArgs e) { int h = NavHit(e.Location); if (h != navHover) { navHover = h; Invalidate(); } base.OnMouseMove(e); }
        protected override void OnMouseLeave(EventArgs e) { navHover = -1; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { int h = NavHit(e.Location); if (h >= 0) ShowPage(h); base.OnMouseDown(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Icons.Tile(g, "update", Icons.Blue, new RectangleF(S(22), S(20), S(44), S(44)), S(8));
            int tx = S(80);
            Theme.Write(g, Title0, titleFont, t.Text, new Rectangle(tx, S(14), S(520), S(34)), false);
            string sub = scan == null ? (emptyReason ?? "Looking for Windows on this PC's drives...")
                : scan.Product + " on " + scan.Root.TrimEnd('\\') + "  ·  nothing changes until you choose a fix";
            Theme.Write(g, sub, Font, t.Sub, new Rectangle(tx, S(48), Math.Max(S(100), btnRescan.Left - tx - S(16)), S(22)), false);
            for (int i = 0; i < navRects.Length; i++)
            {
                Rectangle r = navRects[i];
                bool sel = i == page, hot = i == navHover;
                if (sel || hot) Theme.FillRound(g, sel ? t.NavSel : t.NavHover, r, S(4));
                if (sel) Theme.FillRound(g, t.Accent, new RectangleF(r.X, r.Y + (r.Height - S(16)) / 2f, S(3), S(16)), S(1.5f));
                int ic = S(16);
                Icons.Draw(g, PageIcons[i], new RectangleF(r.X + S(14), r.Y + (r.Height - ic) / 2f, ic, ic), t.Text, t.Text);
                Theme.Write(g, PageNames[i], Font, t.Text, new Rectangle(r.X + S(44), r.Y, r.Width - S(80), r.Height), false);
                int n = scan == null ? 0 : i == PageUpdates ? scan.Updates.Count : i == PageDrivers ? scan.Drivers.Count : i == PageCrashes ? scan.Crashes.Count : 0;
                if (n > 0)
                {
                    string s = n.ToString(CultureInfo.InvariantCulture);
                    bool bad = i == PageCrashes;
                    int bw = Math.Max(S(20), TextRenderer.MeasureText(s, Font).Width + S(8));
                    Rectangle b = new Rectangle(r.Right - bw - S(10), r.Y + (r.Height - S(20)) / 2, bw, S(20));
                    Theme.FillRound(g, bad ? t.Accent : t.NavHover, b, S(10));
                    TextRenderer.DrawText(g, s, Font, b, bad ? t.OnAccent : t.Sub, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }
            }
        }

        private void ShowPage(int i)
        {
            if (i < 0 || i >= pages.Length || i == page) return;
            page = i;
            for (int k = 0; k < pages.Length; k++) pages[k].Visible = k == i;
            DoLayout();
            Invalidate();
        }

        private void PageTitle(Panel p, int i)
        {
            Label t = new Label { Text = PageNames[i], Font = pageFont, AutoSize = false };
            t.SetBounds(0, S(2), S(600), S(32));
            Label h = new Label { Text = PageHints[i], ForeColor = Theme.Sub, AutoSize = false, AutoEllipsis = true };
            h.SetBounds(0, S(36), S(900), S(22));
            p.Controls.Add(t); p.Controls.Add(h);
            p.Resize += delegate { h.Width = p.Width; };
        }

        private void Status(string s, Color c) { lblStatus.ForeColor = c; lblStatus.Text = s; }
        private void Status(string s) { Status(s, Theme.Sub); }
        private void OnUi(MethodInvoker m) { try { if (!IsDisposed && IsHandleCreated) BeginInvoke(m); } catch (Exception) { } }
        private static string When(DateTime? t) { return t == null ? "" : t.Value.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture); }
        private static string Day(DateTime? t) { return t == null ? "" : t.Value.ToString("d MMM yyyy", CultureInfo.CurrentCulture); }

        // ---- choosing the Windows, scanning ------------------------------------------------------------------------

        private void FindWindows()
        {
            roots.Clear(); cboWin.Items.Clear();
            foreach (string r in HardwareSwap.FindWindows()) { roots.Add(r); cboWin.Items.Add(r.TrimEnd('\\') + "  Windows"); }
            if (roots.Count == 0)
            {
                emptyReason = "No Windows found on this PC's drives";
                whatList.EmptyText = "No installed Windows was found. If its drive is locked with BitLocker, unlock it first " +
                                     "(Tools > Unlock a BitLocker drive), then open this window again. This tool works on a Windows " +
                                     "that is not running, so on a normal PC start it from the rescue USB.";
                cboWin.Enabled = false; btnRescan.Enabled = false;
                Invalidate(); whatList.Invalidate();
                return;
            }
            cboWin.SelectedIndex = 0;   // scans it
        }

        private void Rescan()
        {
            if (preview || busy || cboWin.SelectedIndex < 0 || cboWin.SelectedIndex >= roots.Count) return;
            string root = roots[cboWin.SelectedIndex];
            busy = true; Enable();
            Status("Reading the Windows on " + root.TrimEnd('\\') + "...");
            Thread t = new Thread(delegate()
            {
                FixScan s = null; Exception err = null;
                try { s = UpdateFix.Scan(root, null, delegate(string m) { OnUi(delegate { Status(m); }); }); }
                catch (Exception ex) { err = ex; }
                OnUi(delegate
                {
                    busy = false;
                    if (err != null)
                    {
                        scan = null; emptyReason = "Could not read the Windows on " + root.TrimEnd('\\');
                        Status(emptyReason + ": " + err.Message.Split('\r')[0], Theme.Bad);
                        Enable(); Invalidate();
                        return;
                    }
                    Present(s);
                    Status(s.EventsNote.Length > 0 ? s.EventsNote : "Read " + s.Product + " on " + s.Root.TrimEnd('\\') + ".", s.EventsNote.Length > 0 ? Theme.Warn : Theme.Sub);
                });
            });
            t.IsBackground = true;
            t.Start();
        }

        private void Present(FixScan s)
        {
            scan = s;
            ShowWhat(); ShowUpdates(); ShowDrivers(); ShowCrashes();
            Enable();
            Invalidate();
        }

        private void Enable()
        {
            bool ok = scan != null && !busy;
            btnRescan.Enabled = !busy && roots.Count > 0;
            cboWin.Enabled = !busy && roots.Count > 0;
            foreach (FixCard c in cards) c.Button.Enabled = ok;
            InstalledUpdate u = upList.Selected == null ? null : upList.Selected.Tag as InstalledUpdate;
            upRemove.Enabled = ok && u != null && !u.Permanent;
            upPause.Enabled = ok; upClear.Enabled = ok;
            upRevert.Enabled = ok;
            drvRemove.Enabled = ok && drvList.Selected != null;
            CrashDump c0 = crashList.Selected == null ? null : crashList.Selected.Tag as CrashDump;
            crashOff.Enabled = ok && c0 != null && c0.Culprit.Length > 0 && !c0.CulpritIsMicrosoft;
            if (preview) { btnRescan.Enabled = true; cboWin.Enabled = true; }
        }

        // ---- What happened -----------------------------------------------------------------------------------------

        private readonly Panel cardHost = new Panel();
        private readonly List<FixCard> cards = new List<FixCard>();
        private readonly FlatList whatList = new FlatList();
        private readonly Label whatHead = new Label();

        private Panel BuildWhat()
        {
            Panel p = new Panel();
            PageTitle(p, PageWhat);
            whatHead.Text = "Last " + UpdateFix.Days + " days";
            whatHead.Font = cardFont;
            whatList.Columns.Add(new FlatColumn("When", 170, false));
            whatList.Columns.Add(new FlatColumn("What happened", 380, true));
            whatList.Columns.Add(new FlatColumn("Details", 330, false));
            whatList.EmptyText = "Reading...";
            whatList.RowActivated += delegate(FlatRow r) { Open(r.Tag); };
            RemoteCard listCard = new RemoteCard();
            listCard.Controls.Add(whatList);
            p.Controls.AddRange(new Control[] { cardHost, whatHead, listCard });
            p.Resize += delegate { WhatLayout(p, listCard); };
            cardHost.Resize += delegate { foreach (FixCard c in cards) c.Width = cardHost.Width; };
            return p;
        }

        private void WhatLayout(Panel p, RemoteCard listCard)
        {
            int y = S(72);
            int h = 0, bw = 0;
            foreach (FixCard c in cards) if (c.Button.Visible) bw = Math.Max(bw, c.ButtonWidth);
            foreach (FixCard c in cards) c.MinButton = bw;
            foreach (FixCard c in cards) { c.Width = p.Width; c.Top = h; c.Height = c.Measure(); h += c.Height + S(10); }
            cardHost.SetBounds(0, y, p.Width, h);
            y += h + S(8);
            whatHead.SetBounds(0, y, S(400), S(24));
            y += S(30);
            listCard.SetBounds(0, y, p.Width, Math.Max(S(80), p.Height - y));
            whatList.SetBounds(S(4), S(4), listCard.Width - S(8), listCard.Height - S(8));
        }

        private void ShowWhat()
        {
            foreach (FixCard c in cards) { cardHost.Controls.Remove(c); c.Dispose(); }
            cards.Clear();
            int n = 0;
            foreach (FixSuggestion s in scan.Suggestions)
            {
                if (n++ >= 3) break;
                FixCard c = new FixCard(s, cardFont);
                FixSuggestion s0 = s;
                c.Button.Click += delegate { RunSuggestion(s0); };
                cards.Add(c);
                cardHost.Controls.Add(c);
            }
            List<FlatRow> rows = new List<FlatRow>();
            foreach (TimelineItem t in scan.Timeline)
            {
                FlatRow r = new FlatRow(t.Item, When(t.Time), t.Text, t.Detail) { Icon = KindIcon(t.Kind) };
                if (t.Severity == 2) r.Color(1, Theme.Bad);
                else if (t.Severity == 1) r.Color(1, Theme.Warn);
                rows.Add(r);
            }
            whatList.EmptyText = "Nothing was installed and nothing went wrong in the last " + UpdateFix.Days + " days.";
            whatList.SetRows(rows, null);
            pages[PageWhat].PerformLayout();
            WhatLayout(pages[PageWhat], (RemoteCard)whatList.Parent);
        }

        private static string KindIcon(string kind)
        {
            switch (kind)
            {
                case "crash": case "shutdown": return "error";
                case "update": return "update";
                case "updatefail": return "warning";
                case "driver": return "chip";
                case "service": return "services";
                case "disk": return "disk";
                default: return "info";
            }
        }

        // Double-click on a line of What happened: show it on its own page.
        private void Open(object item)
        {
            if (item is InstalledUpdate) { ShowPage(PageUpdates); Select(upList, item); }
            else if (item is AddedDriver) { ShowPage(PageDrivers); Select(drvList, item); }
            else if (item is CrashDump) { ShowPage(PageCrashes); Select(crashList, item); }
        }

        private static void Select(FlatList l, object tag)
        {
            l.SetRows(l.Rows, tag);
            for (int i = 0; i < l.Rows.Count; i++) if (l.Rows[i].Tag == tag) l.Reveal(i);
        }

        private void RunSuggestion(FixSuggestion s)
        {
            switch (s.Action)
            {
                case "revert": Revert(); break;
                case "removeupdate": RemoveUpdate((InstalledUpdate)s.Item); break;
                case "removedriver": RemoveDriver((AddedDriver)s.Item); break;
                case "disabledriver": DisableDriver(s.Target); break;
            }
        }

        // ---- Updates -----------------------------------------------------------------------------------------------

        private readonly FlatList upList = new FlatList();
        private readonly RemoteCard upPending = new RemoteCard();
        private readonly IconBox upPendIcon = new IconBox();
        private readonly Label upPendText = new Label();
        private readonly FluentButton upRevert = new FluentButton(), upRemove = new FluentButton(), upPause = new FluentButton(), upClear = new FluentButton();
        private readonly Label upDetail = new Label();

        private Panel BuildUpdates()
        {
            Panel p = new Panel();
            PageTitle(p, PageUpdates);
            upList.Columns.Add(new FlatColumn("Installed", 170, false));
            upList.Columns.Add(new FlatColumn("Update", 420, true));
            upList.Columns.Add(new FlatColumn("KB", 110, false));
            upList.Columns.Add(new FlatColumn("Status", 160, false));
            upList.EmptyText = "Reading...";
            upList.SelectionChanged += delegate { UpdateDetail(); };
            RemoteCard listCard = new RemoteCard();
            listCard.Controls.Add(upList);
            upPendText.AutoEllipsis = true;
            upRevert.Text = "Roll back unfinished updates"; upRevert.Primary = true;
            upRevert.Click += delegate { Revert(); };
            upPending.Controls.AddRange(new Control[] { upPendIcon, upPendText, upRevert });
            upPending.Visible = false;
            upRemove.Text = "Remove update..."; upRemove.Click += delegate { if (upList.Selected != null) RemoveUpdate(upList.Selected.Tag as InstalledUpdate); };
            upPause.Text = "Pause updates"; upPause.Click += delegate { Pause(); };
            upClear.Text = "Clear update downloads"; upClear.Click += delegate { ClearDownloads(); };
            upDetail.ForeColor = Theme.Sub; upDetail.AutoEllipsis = true;
            p.Controls.AddRange(new Control[] { upPending, listCard, upDetail, upPause, upClear, upRemove });
            p.Resize += delegate { UpdatesLayout(p, listCard); };
            upPending.VisibleChanged += delegate { UpdatesLayout(p, listCard); };
            return p;
        }

        private void UpdatesLayout(Panel p, RemoteCard listCard)
        {
            int y = S(72);
            if (upPending.Visible)
            {
                upPending.SetBounds(0, y, p.Width, S(64));
                upPendIcon.SetBounds(S(18), S(21), S(22), S(22));
                upRevert.SetBounds(upPending.Width - S(16) - S(230), S(16), S(230), S(32));
                upPendText.SetBounds(S(54), S(12), upRevert.Left - S(66), S(42));
                y += S(76);
            }
            int bh = S(52);
            listCard.SetBounds(0, y, p.Width, p.Height - y - bh);
            upList.SetBounds(S(4), S(4), listCard.Width - S(8), listCard.Height - S(8));
            int by = listCard.Bottom + S(14);
            upRemove.SetBounds(p.Width - S(150), by, S(150), S(32));
            upClear.SetBounds(upRemove.Left - S(8) - S(190), by, S(190), S(32));
            upPause.SetBounds(upClear.Left - S(8) - S(170), by, S(170), S(32));
            upDetail.SetBounds(0, by + S(5), Math.Max(0, upPause.Left - S(12)), S(22));
        }

        private void ShowUpdates()
        {
            List<FlatRow> rows = new List<FlatRow>();
            foreach (InstalledUpdate u in scan.Updates)
            {
                FlatRow r = new FlatRow(u, Day(u.Installed), u.Title, u.Kb, u.StateText) { Icon = "update", Dim = u.Permanent };
                if (u.State != 0x70 && u.State != 0x80) r.Color(3, Theme.Warn);
                rows.Add(r);
            }
            upList.EmptyText = "No updates are listed for this Windows.";
            upList.SetRows(rows, upList.Selected == null ? null : upList.Selected.Tag);
            PendingInfo pi = scan.Pending;
            upPending.Visible = pi.Any;
            upPendIcon.Warning = true;
            upPendText.Text = "An update was left half installed" + (pi.PendingXml ? " (pending.xml)" : "") +
                              ". Windows may restart again and again, or hang at \"Working on updates\". Rolling it back lets Windows start.";
            upPause.Text = scan.PausedUntil != null ? "Resume updates" : "Pause updates";
            UpdateDetail();
        }

        private void UpdateDetail()
        {
            InstalledUpdate u = upList.Selected == null ? null : upList.Selected.Tag as InstalledUpdate;
            string paused = scan != null && scan.PausedUntil != null ? "Updates are paused until " + Day(scan.PausedUntil) + ".  " : "";
            upDetail.Text = u == null ? paused + "Select an update to remove it."
                : u.Permanent ? paused + "This update is permanent: Windows does not allow removing it."
                : paused + u.Id;
            Enable();
        }

        // ---- Drivers -----------------------------------------------------------------------------------------------

        private readonly FlatList drvList = new FlatList();
        private readonly FluentButton drvRemove = new FluentButton();
        private readonly Label drvDetail = new Label();

        private Panel BuildDrivers()
        {
            Panel p = new Panel();
            PageTitle(p, PageDrivers);
            drvList.Columns.Add(new FlatColumn("Added", 170, false));
            drvList.Columns.Add(new FlatColumn("Driver", 300, true));
            drvList.Columns.Add(new FlatColumn("Type", 130, false));
            drvList.Columns.Add(new FlatColumn("Version", 150, false));
            drvList.Columns.Add(new FlatColumn("File", 170, false));
            drvList.EmptyText = "Reading...";
            drvList.SelectionChanged += delegate
            {
                AddedDriver d = drvList.Selected == null ? null : drvList.Selected.Tag as AddedDriver;
                drvDetail.Text = d == null ? "Only drivers added after Windows was installed are listed; Windows' own drivers stay."
                    : d.Inf + "  ·  " + d.Original + (d.Dated != null ? "  ·  driver dated " + Day(d.Dated) : "");
                Enable();
            };
            RemoteCard listCard = new RemoteCard();
            listCard.Controls.Add(drvList);
            drvRemove.Text = "Remove driver...";
            drvRemove.Click += delegate { if (drvList.Selected != null) RemoveDriver(drvList.Selected.Tag as AddedDriver); };
            drvDetail.ForeColor = Theme.Sub; drvDetail.AutoEllipsis = true;
            drvDetail.Text = "Only drivers added after Windows was installed are listed; Windows' own drivers stay.";
            p.Controls.AddRange(new Control[] { listCard, drvDetail, drvRemove });
            p.Resize += delegate
            {
                int y = S(72), bh = S(52);
                listCard.SetBounds(0, y, p.Width, p.Height - y - bh);
                drvList.SetBounds(S(4), S(4), listCard.Width - S(8), listCard.Height - S(8));
                drvRemove.SetBounds(p.Width - S(150), listCard.Bottom + S(14), S(150), S(32));
                drvDetail.SetBounds(0, listCard.Bottom + S(19), p.Width - S(170), S(22));
            };
            return p;
        }

        private void ShowDrivers()
        {
            List<FlatRow> rows = new List<FlatRow>();
            foreach (AddedDriver d in scan.Drivers)
                rows.Add(new FlatRow(d, Day(d.Added), d.Provider.Length > 0 ? d.Provider : d.Original, d.ClassText, d.Version, d.Original) { Icon = "chip" });
            drvList.EmptyText = "No drivers were added to this Windows.";
            drvList.SetRows(rows, drvList.Selected == null ? null : drvList.Selected.Tag);
        }

        // ---- Crashes -----------------------------------------------------------------------------------------------

        private readonly FlatList crashList = new FlatList();
        private readonly RemoteCard crashCard = new RemoteCard();
        private readonly Label crashTitle = new Label(), crashText = new Label(), crashMore = new Label();
        private readonly FluentButton crashOff = new FluentButton();

        private Panel BuildCrashes()
        {
            Panel p = new Panel();
            PageTitle(p, PageCrashes);
            crashList.Columns.Add(new FlatColumn("When", 170, false));
            crashList.Columns.Add(new FlatColumn("Stop code", 330, true));
            crashList.Columns.Add(new FlatColumn("Probably caused by", 300, false));
            crashList.EmptyText = "Reading...";
            crashList.SelectionChanged += delegate { CrashDetail(); };
            RemoteCard listCard = new RemoteCard();
            listCard.Controls.Add(crashList);
            crashTitle.Font = cardFont; crashTitle.AutoEllipsis = true;
            crashText.AutoEllipsis = true;
            crashMore.ForeColor = Theme.Sub; crashMore.AutoEllipsis = true;
            crashOff.Text = "Turn off this driver...";
            crashOff.Click += delegate
            {
                CrashDump c = crashList.Selected == null ? null : crashList.Selected.Tag as CrashDump;
                if (c != null && c.Culprit.Length > 0) DisableDriver(c.Culprit);
            };
            crashCard.Controls.AddRange(new Control[] { crashTitle, crashText, crashMore, crashOff });
            p.Controls.AddRange(new Control[] { listCard, crashCard });
            p.Resize += delegate
            {
                int y = S(72), dh = S(128);
                listCard.SetBounds(0, y, p.Width, p.Height - y - dh - S(12));
                crashList.SetBounds(S(4), S(4), listCard.Width - S(8), listCard.Height - S(8));
                crashCard.SetBounds(0, listCard.Bottom + S(12), p.Width, dh);
                crashOff.SetBounds(crashCard.Width - S(16) - S(190), S(14), S(190), S(32));
                crashTitle.SetBounds(S(18), S(18), crashOff.Left - S(30), S(24));
                crashText.SetBounds(S(18), S(54), crashCard.Width - S(36), S(42));
                crashMore.SetBounds(S(18), S(98), crashCard.Width - S(36), S(22));
            };
            return p;
        }

        private void ShowCrashes()
        {
            List<FlatRow> rows = new List<FlatRow>();
            foreach (CrashDump c in scan.Crashes)
            {
                string by = c.Culprit.Length == 0 ? (c.Readable ? "Not known" : "Could not read this dump")
                    : c.Culprit + (c.CulpritCompany.Length > 0 ? " (" + Company(c.CulpritCompany) + ")" : "");
                FlatRow r = new FlatRow(c, When(c.Time), c.Readable ? c.Name : "Unreadable dump", by) { Icon = "error" };
                if (c.Culprit.Length > 0 && !c.CulpritIsMicrosoft) r.Color(2, Theme.Bad);
                rows.Add(r);
            }
            crashList.EmptyText = "This Windows has no crash dumps. It saves one each time it crashes with a blue screen, " +
                                  "unless that was turned off or the disk was full.";
            crashList.SetRows(rows, crashList.Selected == null ? null : crashList.Selected.Tag);
            if (crashList.Selected == null && rows.Count > 0) crashList.SetRows(rows, rows[0].Tag);
            CrashDetail();
        }

        private static string Company(string c)
        {
            foreach (string cut in new[] { " Corporation", ", Inc.", " Inc.", " Ltd.", " Co., Ltd.", " Incorporated", " Technologies" })
                if (c.EndsWith(cut, StringComparison.OrdinalIgnoreCase)) return c.Substring(0, c.Length - cut.Length);
            return c;
        }

        private void CrashDetail()
        {
            CrashDump c = crashList.Selected == null ? null : crashList.Selected.Tag as CrashDump;
            crashCard.Visible = c != null;
            if (c == null) { Enable(); return; }
            crashTitle.Text = c.Readable ? c.Name + "  (" + c.CodeText + ")" : System.IO.Path.GetFileName(c.Path);
            crashText.Text = !c.Readable ? "This file is not a Windows crash dump, or it is damaged."
                : c.Meaning + (c.Culprit.Length == 0 ? ""
                : c.CulpritIsMicrosoft || c.CulpritCompany.Length == 0
                    ? " It points to " + c.Culprit + ", a Windows file, which usually means another driver or the hardware caused it."
                    : " It points to " + c.Culprit + " from " + c.CulpritCompany + ". Install that company's newest driver, or turn it off to start Windows.");
            crashMore.Text = c.Path + "  ·  " + ToolStore.Size(c.Size) + (c.Readable ? "  ·  parameters " + Hex(c.Params[0]) + ", " + Hex(c.Params[1]) + ", " + Hex(c.Params[2]) + ", " + Hex(c.Params[3]) : "");
            crashOff.Visible = c.Culprit.Length > 0 && !c.CulpritIsMicrosoft;
            Enable();
        }

        private static string Hex(ulong v) { return "0x" + v.ToString("X", CultureInfo.InvariantCulture); }

        // ---- fixes -------------------------------------------------------------------------------------------------

        private bool Ask(string heading, string text, string yes)
        {
            if (preview) return false;
            return AskDialog.Show(this, Title0, heading, text, "warning", 0, yes, "Cancel") == 0;
        }

        // Runs dism in the background, with its progress in the status line, then scans again.
        private void RunDism(string doing, string args, string done)
        {
            if (scan == null || busy) return;
            string root = scan.Root;
            busy = true; Enable();
            Status(doing + "...");
            Thread t = new Thread(delegate()
            {
                StringBuilder output = new StringBuilder();
                int rc = -1; Exception err = null;
                try { rc = UpdateFix.Dism(root, args, delegate(int pc) { OnUi(delegate { Status(doing + "... " + pc + "%"); }); }, output); }
                catch (Exception ex) { err = ex; }
                OnUi(delegate
                {
                    busy = false;
                    bool restart = rc == 3010;
                    if (err == null && (rc == 0 || restart))
                    {
                        Status(done, Theme.Ok);
                        Rescan();
                        AfterFix(done);
                        return;
                    }
                    string msg = err != null ? err.Message : UpdateFix.DismError(rc, output);
                    Status("Could not finish: " + msg, Theme.Bad);
                    Enable();
                    AskDialog.Show(this, Title0, "That did not work", msg, "error", 0, "OK");
                });
            });
            t.IsBackground = true;
            t.Start();
        }

        private void AfterFix(string done)
        {
            AskDialog.Show(this, Title0, "Done", done + " Restart the PC from its own drive to see if Windows starts and works again.", "ok", 0, "OK");
        }

        private void Revert()
        {
            if (!Ask("Roll back unfinished updates?",
                "Windows undoes the updates it had not finished installing (DISM /RevertPendingActions). It starts as it was before them, " +
                "and installs them again later. Use it when Windows restarts again and again or hangs at \"Working on updates\".", "Roll back")) return;
            RunDism("Rolling back unfinished updates", UpdateFix.RevertArgs, "Unfinished updates were rolled back.");
        }

        private void RemoveUpdate(InstalledUpdate u)
        {
            if (u == null) return;
            if (u.Permanent) { AskDialog.Show(this, Title0, "This update can't be removed", "Windows marks this update as permanent. Servicing stack updates usually are.", "info", 0, "OK"); return; }
            if (!Ask("Remove " + (u.Kb.Length > 0 ? u.Kb : "this update") + "?",
                u.Title + "\r\nInstalled " + Day(u.Installed) + ".\r\n\r\nWindows goes back to the version it had before this update. " +
                "This takes a few minutes. Windows Update installs it again later unless you pause updates.", "Remove update")) return;
            RunDism("Removing " + (u.Kb.Length > 0 ? u.Kb : u.Title), UpdateFix.RemoveUpdateArgs(u), (u.Kb.Length > 0 ? u.Kb : u.Title) + " was removed.");
        }

        private void RemoveDriver(AddedDriver d)
        {
            if (d == null) return;
            if (!Ask("Remove this driver?",
                d.Title + " (" + d.Original + (d.Version.Length > 0 ? ", version " + d.Version : "") + "), added " + Day(d.Added) + ".\r\n\r\n" +
                "Windows uses the driver it had before, or its own basic one. If this is the driver for the drive Windows is on, Windows may not start without it.", "Remove driver")) return;
            RunDism("Removing " + d.Original, UpdateFix.RemoveDriverArgs(d), d.Original + " was removed.");
        }

        private void DisableDriver(string file)
        {
            if (scan == null || busy) return;
            if (!Ask("Turn off " + file + "?",
                "Windows starts without this driver. The device it runs stops working until you turn it back on (Registry & Settings > Services & drivers) " +
                "or install a newer driver. Don't turn off the driver of the drive Windows is on.", "Turn off")) return;
            try
            {
                string svc;
                using (OfflineWindows w = OfflineWindows.Open(scan.Root, null)) svc = UpdateFix.DisableDriver(w, file);
                Status(file + " is turned off (service " + svc + ").", Theme.Ok);
                AfterFix(file + " is turned off.");
            }
            catch (Exception ex)
            {
                Status("Could not turn off " + file + ": " + ex.Message.Split('\r')[0], Theme.Bad);
                AskDialog.Show(this, Title0, "That did not work", ex.Message, "error", 0, "OK");
            }
        }

        private void Pause()
        {
            if (scan == null || busy) return;
            bool resume = scan.PausedUntil != null;
            if (preview) return;
            try
            {
                using (OfflineWindows w = OfflineWindows.Open(scan.Root, null))
                {
                    UpdateFix.PauseUpdates(w, resume ? 0 : 35);
                    scan.PausedUntil = UpdateFix.PausedUntil(w);
                }
                Status(resume ? "Windows Update is no longer paused." : "Windows Update is paused until " + Day(scan.PausedUntil) + ", so a removed update does not come straight back.", Theme.Ok);
                ShowUpdates();
            }
            catch (Exception ex) { Status("Could not change the pause: " + ex.Message.Split('\r')[0], Theme.Bad); }
        }

        private void ClearDownloads()
        {
            if (scan == null || busy) return;
            if (!Ask("Clear Windows Update's downloads?",
                "The SoftwareDistribution folder is renamed, so Windows downloads its updates afresh. That fixes updates that fail again and again. " +
                "Your update history list starts empty.", "Clear downloads")) return;
            try
            {
                string to = UpdateFix.ClearDownloads(scan.Root);
                Status(to == null ? "There were no update downloads to clear." : "Update downloads cleared (old folder kept as " + System.IO.Path.GetFileName(to) + ").", Theme.Ok);
            }
            catch (Exception ex) { Status("Could not clear the downloads: " + ex.Message.Split('\r')[0], Theme.Bad); }
        }
    }

    // A likely cause on "What happened": icon, title, text, and the fix as a button.
    internal sealed class FixCard : Control, IThemed
    {
        public readonly FluentButton Button = new FluentButton();
        private readonly FixSuggestion s;
        private readonly Font titleFont;

        public FixCard(FixSuggestion s, Font titleFont)
        {
            this.s = s; this.titleFont = titleFont;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Button.Text = s.Button; Button.Primary = true;
            Button.Visible = s.Button.Length > 0;
            Controls.Add(Button);
        }

        public void ThemeChanged() { Invalidate(); }
        private static int S(float px) { return Theme.S(px); }
        private int TextW { get { return Width - S(70) - (Button.Visible ? Button.Width + S(32) : S(20)); } }

        // The same button width on every card, so the buttons line up.
        public int ButtonWidth { get { return TextRenderer.MeasureText(Button.Text, Font).Width + S(32); } }
        public int MinButton;

        public int Measure()
        {
            Button.Width = Math.Max(Math.Max(S(170), MinButton), ButtonWidth);
            Size ts = TextRenderer.MeasureText(s.Text, Font, new Size(Math.Max(S(100), TextW), 1000), TextFormatFlags.WordBreak);
            return Math.Max(S(76), S(44) + ts.Height + S(14));
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Button.SetBounds(Width - S(18) - Button.Width, S(18), Button.Width, S(32));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(Parent != null ? Parent.BackColor : t.Win)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.Card(g, new RectangleF(0, 0, Width - 1, Height - 1), S(8), t.Card, t.Line);
            if (s.Problem) Theme.FillRound(g, t.Warn, new RectangleF(0, S(10), S(3), Height - S(20)), S(1.5f));
            Color ic = s.Problem ? t.Warn : t.Ok;
            Icons.Draw(g, s.Problem ? "warning" : "ok", new RectangleF(S(20), S(18), S(22), S(22)), ic, ic);
            Theme.Write(g, s.Title, titleFont, t.Text, new Rectangle(S(56), S(14), TextW, S(26)), false);
            TextRenderer.DrawText(g, s.Text, Font, new Rectangle(S(56), S(42), TextW, Height - S(48)), t.Sub, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        }
    }

    internal sealed partial class MainForm
    {
        private void OpenUpdateFix(int page)
        {
            UpdateFixForm f = new UpdateFixForm(page);
            f.FormClosed += delegate { f.Dispose(); };
            f.Show(this);
        }
    }
}
