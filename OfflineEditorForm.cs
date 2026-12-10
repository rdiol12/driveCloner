// Tools > "Registry & policies": edit a Windows that is not running, from the rescue USB.
// Pages: Quick fixes (one-click toggles), Group Policy (gpedit for that Windows, Home too), Services, Startup apps,
// Registry editor (browse, edit, .reg import/export), Changes (undo, and the saved copies of the registry).
// The work is in OfflineRegistry.cs, GroupPolicy.cs, OfflineTweaks.cs and RegFile.cs.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    internal sealed partial class OfflineEditorForm : Form
    {
        public const int PageFixes = 0, PagePolicy = 1, PageServices = 2, PageStartup = 3, PageRegistry = 4, PageNetwork = 5, PageChanges = 6;
        private static readonly string[] PageNames = { "Quick fixes", "Group Policy", "Services", "Startup apps", "Registry editor", "Network", "Changes" };
        private static readonly string[] PageIcons = { "wand", "policy", "services", "startup", "registry", "globe", "history" };
        private static readonly string[] PageHints =
        {
            "Common repairs and settings, one switch each. Windows uses them at its next start.",
            "The settings of the Local Group Policy Editor (gpedit.msc), for this Windows. Works on Windows Home too.",
            "Choose how services and drivers start. Disable a driver that crashes Windows, or a service that hangs it.",
            "Programs that start with Windows, and places malware uses to start itself.",
            "Browse and edit every registry key of this Windows. Paste a path into the address box to jump there.",
            "The hosts file, proxy and DNS of this Windows: where malware sends web traffic, and where \"no internet\" often comes from.",
            "Undo what you changed here, compare a copy of the registry saved before the first change with now, or put it back."
        };

        private OfflineWindows win;
        private OfflineGpo gpo;
        private AdmxSet admx;
        private readonly List<string> roots = new List<string>();
        private int page = -1;
        private readonly Panel[] pages = new Panel[7];
        private readonly ComboBox cboWin = new FluentCombo();
        private readonly FluentButton btnUndo = new FluentButton();
        private readonly Label lblStatus = new Label();
        private Font titleFont, pageFont, subFont, cardFont;
        private Rectangle[] navRects = new Rectangle[0];
        private int navHover = -1;
        private bool preview, closing;
        private string emptyReason;

        // Normal use: finds the Windows installations itself. preview: a made-up Windows (screenshots).
        public OfflineEditorForm(int startPage) : this(startPage, null, null) { }

        public OfflineEditorForm(int startPage, OfflineWindows fake, AdmxSet fakeAdmx)
        {
            preview = fake != null;
            Text = "Registry & policies";
            Font = new Font(Theme.FontName, Ui.Pt(9f));
            StartPosition = FormStartPosition.CenterScreen;
            MinimizeBox = true; MaximizeBox = true;
            ShowInTaskbar = true;
            ClientSize = new Size(1180, 740);
            MinimumSize = new Size(980, 600);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            titleFont = Theme.Semibold(Font, Font.SizeInPoints + 6f);
            pageFont = Theme.Semibold(Font, Font.SizeInPoints + 4f);
            subFont = new Font(Font.FontFamily, Font.SizeInPoints);
            cardFont = Theme.Semibold(Font, Font.SizeInPoints + 1f);

            cboWin.DropDownStyle = ComboBoxStyle.DropDownList;
            cboWin.SelectedIndexChanged += delegate { if (!preview && cboWin.SelectedIndex >= 0 && cboWin.SelectedIndex < roots.Count) OpenWindows(roots[cboWin.SelectedIndex]); };
            btnUndo.Text = "Undo last change";
            btnUndo.Click += delegate { UndoLast(); };
            lblStatus.ForeColor = Theme.Sub;
            lblStatus.AutoEllipsis = true;
            Controls.AddRange(new Control[] { cboWin, btnUndo, lblStatus });

            pages[PageFixes] = BuildFixes();
            pages[PagePolicy] = BuildPolicy();
            pages[PageServices] = BuildServices();
            pages[PageStartup] = BuildStartup();
            pages[PageRegistry] = BuildRegistry();
            pages[PageNetwork] = BuildNetwork();
            pages[PageChanges] = BuildChanges();
            foreach (Panel p in pages) { p.Visible = false; Controls.Add(p); }

            Ui.Fit(this);
            ShowPage(startPage);
            if (preview) { cboWin.Items.Add(Describe(fake.Root)); cboWin.SelectedIndex = 0; Use(fake, fakeAdmx); ActiveControl = fixes; }
            Load += delegate
            {
                // The rescue USB's 1280x800 screen (or a small laptop): use all of it.
                Rectangle wa = Screen.FromControl(this).WorkingArea;
                if (!preview && (wa.Width < Width || wa.Height < Height)) WindowState = FormWindowState.Maximized;
            };
            Shown += delegate { if (!preview) FindWindows(); };
            FormClosing += delegate(object s, FormClosingEventArgs e) { closing = true; Close0(); };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { titleFont.Dispose(); pageFont.Dispose(); subFont.Dispose(); cardFont.Dispose(); }
            base.Dispose(disposing);
        }

        // ---- frame: header, navigation, status ---------------------------------------------------------------------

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
            btnUndo.SetBounds(cboWin.Left - S(12) - S(150), S(24), S(150), S(32));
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

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.Z) && !(ActiveControl is TextBoxBase)) { UndoLast(); return true; }
            if (keyData == (Keys.Control | Keys.F) && page == PageRegistry) { regFind.Box.Focus(); return true; }
            if (keyData == (Keys.Control | Keys.F) && page == PagePolicy) { gpSearch.Box.Focus(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Icons.Tile(g, "registry", Icons.Blue, new RectangleF(S(22), S(20), S(44), S(44)), S(8));
            int tx = S(80);
            Theme.Write(g, "Registry & policies", titleFont, t.Text, new Rectangle(tx, S(14), S(520), S(34)), false);
            string sub = win == null ? (emptyReason ?? "Looking for Windows on this PC's drives...")
                : win.ProductName + (win.DisplayVersion.Length > 0 ? " " + win.DisplayVersion : "") + " on " + win.Root.TrimEnd('\\') +
                  "  ·  every change is backed up and can be undone";
            Theme.Write(g, sub, Font, t.Sub, new Rectangle(tx, S(48), Math.Max(S(100), btnUndo.Left - tx - S(16)), S(22)), false);
            for (int i = 0; i < navRects.Length; i++)
            {
                Rectangle r = navRects[i];
                bool sel = i == page, hot = i == navHover;
                if (sel || hot) Theme.FillRound(g, sel ? t.NavSel : t.NavHover, r, S(4));
                if (sel) Theme.FillRound(g, t.Accent, new RectangleF(r.X, r.Y + (r.Height - S(16)) / 2f, S(3), S(16)), S(1.5f));
                int ic = S(16);
                Icons.Draw(g, PageIcons[i], new RectangleF(r.X + S(14), r.Y + (r.Height - ic) / 2f, ic, ic), t.Text, t.Text);
                string name = PageNames[i];
                Theme.Write(g, name, Font, t.Text, new Rectangle(r.X + S(44), r.Y, r.Width - S(80), r.Height), false);
                if (i == PageChanges && win != null && win.Changes.Count > 0)
                {
                    string n = win.Changes.Count.ToString(CultureInfo.InvariantCulture);
                    int bw = Math.Max(S(20), TextRenderer.MeasureText(n, Font).Width + S(8));
                    Rectangle b = new Rectangle(r.Right - bw - S(10), r.Y + (r.Height - S(20)) / 2, bw, S(20));
                    Theme.FillRound(g, t.Accent, b, S(10));
                    TextRenderer.DrawText(g, n, Font, b, t.OnAccent, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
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
            if (win != null) PageOpened(i);
        }

        private void PageOpened(int i)
        {
            if (i == PageServices && services == null) LoadServices();
            if (i == PageStartup) LoadStartup();
            if (i == PageChanges) ShowChanges();
            if (i == PageRegistry && regTree.Rows.Count == 0) LoadRegTree();
            if (i == PageNetwork) LoadNetwork();
        }

        private Label PageTitle(Panel p, int i)
        {
            Label t = new Label { Text = PageNames[i], Font = pageFont, AutoSize = false };
            t.SetBounds(0, S(2), S(600), S(32));
            Label h = new Label { Text = PageHints[i], ForeColor = Theme.Sub, AutoSize = false, AutoEllipsis = true };
            h.SetBounds(0, S(36), S(900), S(22));
            p.Controls.Add(t); p.Controls.Add(h);
            p.Resize += delegate { h.Width = p.Width; };
            return h;
        }

        private void Status(string s, Color c) { lblStatus.ForeColor = c; lblStatus.Text = s; }
        private void Status(string s) { Status(s, Theme.Sub); }

        private void Fail(string what, Exception ex)
        {
            Status(what + ": " + ex.Message.Split('\r')[0], Theme.Bad);
            if (!preview) AskDialog.Show(this, "Registry & policies", what, ex.Message, "error", 0, "OK");
        }

        // Runs `work`; any error is shown and nothing more happens. Refreshes the frame (undo button, change count).
        private bool Do(string what, Action work)
        {
            if (win == null) return false;
            try { work(); }
            catch (Exception ex) { Fail("Could not " + what, ex); RefreshFrame(); return false; }
            RefreshFrame();
            return true;
        }

        private void RefreshFrame()
        {
            btnUndo.Enabled = win != null && win.CanUndo;
            Invalidate(new Rectangle(0, 0, NavW, ClientSize.Height));
            Invalidate(new Rectangle(0, 0, ClientSize.Width, HeadH));
            if (page == PageChanges) ShowChanges();
        }

        // ---- choosing the Windows ----------------------------------------------------------------------------------

        private static string Describe(string root)
        {
            try
            {
                DriveInfo d = new DriveInfo(root);
                string label = d.IsReady && d.VolumeLabel.Length > 0 ? d.VolumeLabel : "Windows";
                return root.TrimEnd('\\') + "  " + label + (d.IsReady ? "  ·  " + ToolStore.Size(d.TotalSize) : "");
            }
            catch (Exception) { return root.TrimEnd('\\') + "  Windows"; }
        }

        private void FindWindows()
        {
            roots.Clear(); cboWin.Items.Clear();
            foreach (string r in HardwareSwap.FindWindows()) { roots.Add(r); cboWin.Items.Add(Describe(r)); }
            if (roots.Count == 0)
            {
                emptyReason = "No Windows found on this PC's drives";
                fixes.EmptyText = "No installed Windows was found. If its drive is locked with BitLocker, unlock it first " +
                                  "(Tools > Unlock a BitLocker drive), then open this window again. This tool edits a Windows " +
                                  "that is not running, so on a normal PC start it from the rescue USB.";
                cboWin.Enabled = false; btnUndo.Enabled = false;
                Invalidate();
                return;
            }
            cboWin.SelectedIndex = 0;   // opens it
        }

        private void OpenWindows(string root)
        {
            if (win != null && string.Equals(win.Root, root.EndsWith("\\") ? root : root + "\\", StringComparison.OrdinalIgnoreCase)) return;
            Close0();
            Status("Opening the registry of the Windows on " + root + "...");
            Cursor = Cursors.WaitCursor;
            try { Use(OfflineWindows.Open(root, null), null); }
            catch (Exception ex) { emptyReason = "Could not open the Windows on " + root; Fail("Could not open the Windows on " + root, ex); Invalidate(); }
            finally { Cursor = Cursors.Default; }
        }

        private void Use(OfflineWindows w, AdmxSet fakeAdmx)
        {
            win = w;
            win.ChangesChanged += delegate { if (!closing) RefreshFrame(); };
            gpo = new OfflineGpo(w);
            services = null; startup = null;
            regTree.Rows.Clear(); regValues.Rows.Clear();
            LoadFixes();
            admx = fakeAdmx;
            if (admx != null) GpTree();
            else LoadAdmx();
            Status(preview ? "" : "Opened " + w.ProductName + " on " + w.Root.TrimEnd('\\') + ". Its registry stays open while this window is open.");
            RefreshFrame();
            if (page >= 0) PageOpened(page);
            Invalidate();
        }

        private void Close0()
        {
            if (win == null) return;
            OfflineWindows w = win;
            win = null; gpo = null;
            try { w.Dispose(); } catch (Exception) { }
            if (!closing) RefreshFrame();
        }

        private void UndoLast()
        {
            if (win == null || !win.CanUndo) return;
            RegChange c = null;
            if (Do("undo", delegate { c = win.UndoLast(); }) && c != null)
            {
                Status("Undone: " + c.What, Theme.Ok);
                AfterUndo();
            }
        }

        private void AfterUndo()
        {
            gpo.Reload();
            LoadFixes();
            if (admx != null) GpList();
            if (services != null) ServicesShow();
            if (startup != null) LoadStartup();
            RegShowValues();
            if (page == PageNetwork) LoadNetwork();
        }

        // ---- Quick fixes -------------------------------------------------------------------------------------------

        private readonly TweakList fixes = new TweakList();

        private Panel BuildFixes()
        {
            Panel p = new Panel();
            PageTitle(p, PageFixes);
            fixes.EmptyText = "";
            p.Controls.Add(fixes);
            p.Resize += delegate { fixes.SetBounds(0, S(72), p.Width, p.Height - S(72)); };
            fixes.Toggled += delegate(TweakList.Item it)
            {
                Tweak tw = it.Tweak;
                bool to = tw.Action || !(it.On ?? false);
                if (tw.Careful && !preview)
                {
                    int a = AskDialog.Show(this, "Quick fixes", tw.Action ? tw.Title + "?" : (to ? "Turn on" : "Turn off") + " \"" + tw.Title + "\"?",
                                           tw.Hint + "\r\n\r\nYou can undo this here afterwards.", "warning", 0, tw.Action ? "Clear" : to ? "Turn on" : "Turn off", "Cancel");
                    if (a != 0) return;
                }
                if (Do("change \"" + tw.Title + "\"", delegate
                {
                    win.Batch(tw.Title + (tw.Action ? "" : ": " + (to ? tw.OnText : tw.OffText)), tw.PerUser ? "Every account" : "Computer", delegate { tw.Set(win, to); });
                }))
                    Status(tw.Title + (tw.Action ? ": done." : ": " + (to ? tw.OnText : tw.OffText).ToLowerInvariant() + ".") + " Windows uses it at its next start.", Theme.Ok);
                LoadFixes();
            };
            return p;
        }

        private void LoadFixes()
        {
            fixes.Items.Clear();
            if (win == null) { fixes.Invalidate(); return; }
            string group = null;
            foreach (Tweak tw in Tweaks.All())
            {
                bool? on = null;
                try
                {
                    if (tw.Action) { if (tw.Available == null || !tw.Available(win)) continue; }
                    else on = tw.Get(win);
                }
                catch (Exception) { continue; }
                if (tw.Group != group) { group = tw.Group; fixes.Items.Add(new TweakList.Item { Header = group }); }
                fixes.Items.Add(new TweakList.Item { Tweak = tw, On = on });
            }
            fixes.Invalidate();
        }

        // ---- Group Policy ------------------------------------------------------------------------------------------

        private readonly FlatList gpTree = new FlatList(), gpPolicies = new FlatList();
        private readonly SearchField gpSearch = new SearchField();
        private readonly FluentCheck gpConfigured = new FluentCheck();
        private readonly RemoteCard gpDetail = new RemoteCard();
        private readonly Label gpName = new Label(), gpSupported = new Label(), gpCount = new Label();
        private readonly TextBox gpHelp = new TextBox();
        private readonly FluentButton gpEdit = new FluentButton();

        private sealed class GpNode
        {
            public bool User; public AdmxCategory Cat;
            public override bool Equals(object o) { GpNode n = o as GpNode; return n != null && n.User == User && n.Cat == Cat; }
            public override int GetHashCode() { return (Cat == null ? 0 : Cat.GetHashCode()) ^ (User ? 1 : 0); }
        }

        private sealed class GpItem
        {
            public bool User; public AdmxPolicy Policy; public AdmxCategory Folder;
            public override bool Equals(object o) { GpItem n = o as GpItem; return n != null && n.User == User && n.Policy == Policy && n.Folder == Folder; }
            public override int GetHashCode() { return (Policy == null ? 0 : Policy.GetHashCode()) ^ (Folder == null ? 0 : Folder.GetHashCode()) ^ (User ? 1 : 0); }
        }

        private Panel BuildPolicy()
        {
            Panel p = new Panel();
            PageTitle(p, PagePolicy);
            gpSearch.Hint = "Search settings (Ctrl+F)";
            gpSearch.Changed += delegate { GpList(); };
            gpConfigured.Text = "Only settings that are set";
            gpConfigured.CheckedChanged += delegate { GpList(); };
            gpCount.ForeColor = Theme.Sub; gpCount.TextAlign = ContentAlignment.MiddleRight;
            gpTree.ShowHeader = false;
            gpTree.EmptyText = "Reading the policy definitions of this Windows...";
            gpTree.ExpandToggled += delegate(FlatRow r) { GpToggle(r); };
            gpTree.SelectionChanged += delegate { if (gpSearch.Text.Length == 0 && !gpConfigured.Checked) GpList(); else { gpSearch.Text = ""; gpConfigured.Checked = false; } };
            gpPolicies.Columns.Add(new FlatColumn("Setting", 300, true));
            gpPolicies.Columns.Add(new FlatColumn("State", 120, false));
            gpPolicies.Columns.Add(new FlatColumn("Applies to", 110, false));
            gpPolicies.SelectionChanged += delegate { GpDetail(); };
            gpPolicies.RowActivated += delegate(FlatRow r) { GpOpen(r); };
            RemoteCard treeCard = new RemoteCard(), listCard = new RemoteCard();
            treeCard.Controls.Add(gpTree); listCard.Controls.Add(gpPolicies);
            gpName.Font = cardFont; gpName.AutoEllipsis = true;
            gpSupported.ForeColor = Theme.Sub; gpSupported.AutoEllipsis = true;
            gpHelp.Multiline = true; gpHelp.ReadOnly = true; gpHelp.BorderStyle = BorderStyle.None; gpHelp.ScrollBars = ScrollBars.Vertical; gpHelp.TabStop = false;
            gpEdit.Text = "Edit setting"; gpEdit.Primary = true;
            gpEdit.Click += delegate { if (gpPolicies.Selected != null) GpOpen(gpPolicies.Selected); };
            gpDetail.Controls.AddRange(new Control[] { gpName, gpSupported, gpHelp, gpEdit });
            p.Controls.AddRange(new Control[] { gpSearch, gpConfigured, gpCount, treeCard, listCard, gpDetail });
            p.Resize += delegate
            {
                int top = S(72), tw = S(300);
                gpSearch.SetBounds(0, top, S(320), S(32));
                gpConfigured.SetBounds(S(336), top + S(4), S(260), S(24));
                gpCount.SetBounds(p.Width - S(300), top + S(4), S(300), S(24));
                int y = top + S(44), detailH = S(176), h = p.Height - y;
                treeCard.SetBounds(0, y, tw, h);
                gpTree.SetBounds(S(4), S(6), tw - S(8), h - S(12));
                listCard.SetBounds(tw + S(12), y, p.Width - tw - S(12), h - detailH - S(12));
                gpPolicies.SetBounds(S(4), S(4), listCard.Width - S(8), listCard.Height - S(8));
                gpDetail.SetBounds(listCard.Left, listCard.Bottom + S(12), listCard.Width, detailH);
                gpName.SetBounds(S(18), S(14), gpDetail.Width - S(190), S(24));
                gpSupported.SetBounds(S(18), S(40), gpDetail.Width - S(190), S(20));
                gpEdit.SetBounds(gpDetail.Width - S(158), S(14), S(140), S(32));
                gpHelp.SetBounds(S(18), S(68), gpDetail.Width - S(36), detailH - S(80));
            };
            return p;
        }

        private void LoadAdmx()
        {
            OfflineWindows w = win;
            gpTree.Rows.Clear(); gpPolicies.Rows.Clear(); gpTree.Invalidate(); gpPolicies.Invalidate();
            gpTree.EmptyText = "Reading the policy definitions of this Windows...";
            Thread t = new Thread(delegate()
            {
                AdmxSet set = null;
                try { set = Admx.Load(Admx.Folder(w.Root), delegate(string s) { OnUi(delegate { gpTree.EmptyText = s; gpTree.Invalidate(); }); }); }
                catch (Exception) { }
                OnUi(delegate
                {
                    if (win != w) return;
                    admx = set;
                    if (set == null || set.Policies.Count == 0)
                    {
                        gpTree.EmptyText = "This Windows has no policy definitions (Windows\\PolicyDefinitions is missing or empty). " +
                                           "Copy the .admx files and their language folder from another PC with the same Windows version into it.";
                        gpTree.Invalidate();
                        return;
                    }
                    GpTree();
                });
            });
            t.IsBackground = true; t.Start();
        }

        private void OnUi(MethodInvoker m) { try { if (!IsDisposed && IsHandleCreated) BeginInvoke(m); } catch (Exception) { } }

        private void GpTree()
        {
            List<FlatRow> rows = new List<FlatRow>();
            rows.Add(new FlatRow(new GpNode { User = false }, "Computer Configuration") { Icon = "window", Expandable = true, Expanded = true });
            GpChildren(rows, null, false, 1, 0);
            rows.Add(new FlatRow(new GpNode { User = true }, "User Configuration") { Icon = "user", Expandable = true, Expanded = false });
            gpTree.SetRows(rows, rows[0].Tag);
            gpCount.Text = admx.Policies.Count.ToString("N0") + " settings";
        }

        private List<AdmxCategory> KidsOf(AdmxCategory c) { return c == null ? admx.Roots : c.Kids; }

        private void GpChildren(List<FlatRow> rows, AdmxCategory parent, bool user, int level, int at)
        {
            List<FlatRow> add = new List<FlatRow>();
            foreach (AdmxCategory k in KidsOf(parent))
            {
                if (!admx.Has(k, user)) continue;
                bool more = false;
                foreach (AdmxCategory kk in k.Kids) if (admx.Has(kk, user)) { more = true; break; }
                add.Add(new FlatRow(new GpNode { User = user, Cat = k }, k.Display) { Icon = "folder", Level = level, Expandable = more });
            }
            if (at <= 0) rows.AddRange(add); else rows.InsertRange(at, add);
        }

        private void GpToggle(FlatRow r)
        {
            int i = gpTree.Rows.IndexOf(r);
            if (i < 0) return;
            GpNode n = (GpNode)r.Tag;
            List<FlatRow> rows = new List<FlatRow>(gpTree.Rows);
            if (r.Expanded)
            {
                int j = i + 1;
                while (j < rows.Count && rows[j].Level > r.Level) j++;
                rows.RemoveRange(i + 1, j - i - 1);
                r.Expanded = false;
            }
            else
            {
                r.Expanded = true;
                List<FlatRow> tmp = new List<FlatRow>();
                GpChildren(tmp, n.Cat, n.User, r.Level + 1, 0);
                rows.InsertRange(i + 1, tmp);
            }
            gpTree.Refresh(rows);
        }

        private string StateText(PolicyState s) { return s == PolicyState.NotConfigured ? "Not configured" : s.ToString(); }

        private FlatRow PolicyRow(AdmxPolicy p, bool user)
        {
            PolicyState s = gpo.State(p, user);
            FlatRow r = new FlatRow(new GpItem { User = user, Policy = p }, p.Display, StateText(s), user ? "User" : "Computer");
            if (s != PolicyState.NotConfigured) r.Color(1, Theme.Cur.Text);
            return r;
        }

        private void GpList()
        {
            if (admx == null || gpo == null) return;
            List<FlatRow> rows = new List<FlatRow>();
            string q = gpSearch.Text.Trim();
            if (q.Length > 0 || gpConfigured.Checked)
            {
                foreach (bool user in new[] { false, true })
                    foreach (AdmxPolicy p in admx.Policies)
                    {
                        if (user ? !p.ForUser : !p.ForMachine) continue;
                        if (q.Length > 0 && p.Display.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) < 0 &&
                            (p.ValueName == null || p.ValueName.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0)) continue;
                        if (gpConfigured.Checked && gpo.State(p, user) == PolicyState.NotConfigured) continue;
                        rows.Add(PolicyRow(p, user));
                        if (rows.Count >= 1000) break;
                    }
                rows.Sort(delegate(FlatRow a, FlatRow b) { return string.Compare(a.Cells[0], b.Cells[0], StringComparison.CurrentCultureIgnoreCase); });
                gpPolicies.EmptyText = gpConfigured.Checked && q.Length == 0 ? "No setting is set in this Windows' Local Group Policy." : "No setting matches \"" + q + "\".";
                gpCount.Text = rows.Count.ToString("N0") + (rows.Count >= 1000 ? "+" : "") + " found";
            }
            else
            {
                FlatRow sel = gpTree.Selected;
                GpNode n = sel == null ? null : (GpNode)sel.Tag;
                if (n != null)
                {
                    foreach (AdmxCategory k in KidsOf(n.Cat))
                        if (admx.Has(k, n.User)) rows.Add(new FlatRow(new GpItem { User = n.User, Folder = k }, k.Display, "", "") { Icon = "folder" });
                    if (n.Cat != null)
                        foreach (AdmxPolicy p in n.Cat.Policies) if (n.User ? p.ForUser : p.ForMachine) rows.Add(PolicyRow(p, n.User));
                }
                gpPolicies.EmptyText = "Pick a folder on the left.";
                gpCount.Text = admx.Policies.Count.ToString("N0") + " settings";
            }
            gpPolicies.Refresh(rows);
            GpDetail();
        }

        private void GpDetail()
        {
            FlatRow r = gpPolicies.Selected;
            GpItem it = r == null ? null : r.Tag as GpItem;
            bool pol = it != null && it.Policy != null;
            gpEdit.Enabled = pol;
            if (!pol)
            {
                gpName.Text = it != null && it.Folder != null ? it.Folder.Display : "Pick a setting";
                gpSupported.Text = it != null && it.Folder != null ? "Folder. Double-click to open it." : "Double-click a setting to change it.";
                gpHelp.Text = "";
                gpEdit.Text = "Edit setting";
                return;
            }
            gpName.Text = it.Policy.Display;
            gpSupported.Text = (string.IsNullOrEmpty(it.Policy.SupportedOn) ? "" : "Requirements: " + it.Policy.SupportedOn + "    ") +
                               "Registry: " + it.Policy.Key + (it.Policy.ValueName != null ? " › " + it.Policy.ValueName : "");
            gpHelp.Text = (it.Policy.Explain ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n");
        }

        private string CategoryPath(AdmxPolicy p, bool user)
        {
            List<string> parts = new List<string>();
            AdmxCategory c;
            string id = p.Category;
            int guard = 0;
            while (id != null && admx.Categories.TryGetValue(id, out c) && guard++ < 20) { parts.Insert(0, c.Display); id = c.Parent; }
            parts.Insert(0, user ? "User Configuration" : "Computer Configuration");
            return string.Join(" › ", parts.ToArray());
        }

        private void GpOpen(FlatRow r)
        {
            GpItem it = r.Tag as GpItem;
            if (it == null) return;
            if (it.Folder != null)
            {
                // Open the folder in the tree.
                for (int i = 0; i < gpTree.Rows.Count; i++)
                {
                    GpNode n = (GpNode)gpTree.Rows[i].Tag;
                    if (n.Cat == it.Folder && n.User == it.User) { gpTree.SelectedIndex = i; return; }
                }
                ExpandTo(it.Folder, it.User);
                return;
            }
            AdmxPolicy p = it.Policy;
            using (PolicyDialog d = new PolicyDialog(p, CategoryPath(p, it.User), gpo.State(p, it.User), gpo.Current(p, it.User)))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                if (Do("change the policy", delegate { gpo.Apply(p, it.User, d.State, d.Values); }))
                    Status("\"" + p.Display + "\" is now " + StateText(d.State).ToLowerInvariant() + ". Windows applies it at its next start" +
                           (it.User ? " (at each account's next sign-in)." : "."), Theme.Ok);
            }
            GpList();
        }

        private void ExpandTo(AdmxCategory target, bool user)
        {
            List<AdmxCategory> chain = new List<AdmxCategory>();
            for (AdmxCategory c = target; c != null; )
            {
                chain.Insert(0, c);
                AdmxCategory parent;
                c = c.Parent != null && admx.Categories.TryGetValue(c.Parent, out parent) && parent != c ? parent : null;
            }
            // The side's root first.
            for (int i = 0; i < gpTree.Rows.Count; i++)
            {
                GpNode n = (GpNode)gpTree.Rows[i].Tag;
                if (n.Cat == null && n.User == user && !gpTree.Rows[i].Expanded) { GpToggle(gpTree.Rows[i]); break; }
            }
            foreach (AdmxCategory c in chain)
                for (int i = 0; i < gpTree.Rows.Count; i++)
                {
                    GpNode n = (GpNode)gpTree.Rows[i].Tag;
                    if (n.Cat != c || n.User != user) continue;
                    if (c == target) gpTree.SelectedIndex = i;
                    else if (!gpTree.Rows[i].Expanded && gpTree.Rows[i].Expandable) GpToggle(gpTree.Rows[i]);
                    break;
                }
        }

        // ---- Services ----------------------------------------------------------------------------------------------

        private List<OfflineService> services;
        private readonly FlatList svcList = new FlatList();
        private readonly SearchField svcSearch = new SearchField();
        private readonly FluentCheck svcHideMs = new FluentCheck(), svcDrivers = new FluentCheck();
        private readonly RemoteCard svcDetail = new RemoteCard();
        private readonly Label svcName = new Label(), svcDesc = new Label(), svcPath = new Label(), svcStartLabel = new Label(), svcCount = new Label();
        private readonly ComboBox svcStart = new FluentCombo();
        private readonly FluentButton svcApply = new FluentButton();
        private static readonly int[] StartValues = { 2, 2, 3, 4, 0, 1 };
        private static readonly bool[] StartDelayed = { false, true, false, false, false, false };

        private Panel BuildServices()
        {
            Panel p = new Panel();
            PageTitle(p, PageServices);
            svcSearch.Hint = "Search services";
            svcSearch.Changed += delegate { ServicesShow(); };
            svcHideMs.Text = "Hide Microsoft services"; svcHideMs.Checked = true;
            svcHideMs.CheckedChanged += delegate { ServicesShow(); };
            svcDrivers.Text = "Include drivers";
            svcDrivers.CheckedChanged += delegate { ServicesShow(); };
            svcCount.ForeColor = Theme.Sub; svcCount.TextAlign = ContentAlignment.MiddleRight;
            svcList.Columns.Add(new FlatColumn("Name", 260, true));
            svcList.Columns.Add(new FlatColumn("Startup", 170, false));
            svcList.Columns.Add(new FlatColumn("Publisher", 210, false));
            svcList.Columns.Add(new FlatColumn("Key", 170, false));
            svcList.EmptyText = "Reading services...";
            svcList.SelectionChanged += delegate { ServiceDetail(); };
            svcList.RowActivated += delegate { svcStart.Focus(); };
            RemoteCard listCard = new RemoteCard();
            listCard.Controls.Add(svcList);
            svcName.Font = cardFont; svcName.AutoEllipsis = true;
            svcDesc.ForeColor = Theme.Sub; svcDesc.AutoEllipsis = true;
            svcPath.ForeColor = Theme.Sub; svcPath.AutoEllipsis = true;
            svcStartLabel.Text = "Startup type";
            svcStart.DropDownStyle = ComboBoxStyle.DropDownList;
            svcApply.Text = "Apply"; svcApply.Primary = true;
            svcApply.Click += delegate { ServiceApply(); };
            svcDetail.Controls.AddRange(new Control[] { svcName, svcDesc, svcPath, svcStartLabel, svcStart, svcApply });
            p.Controls.AddRange(new Control[] { svcSearch, svcHideMs, svcDrivers, svcCount, listCard, svcDetail });
            p.Resize += delegate
            {
                int top = S(72);
                svcSearch.SetBounds(0, top, S(320), S(32));
                svcHideMs.SetBounds(S(336), top + S(4), S(210), S(24));
                svcDrivers.SetBounds(S(556), top + S(4), S(160), S(24));
                svcCount.SetBounds(p.Width - S(260), top + S(4), S(260), S(24));
                int y = top + S(44), dh = S(128);
                listCard.SetBounds(0, y, p.Width, p.Height - y - dh - S(12));
                svcList.SetBounds(S(4), S(4), listCard.Width - S(8), listCard.Height - S(8));
                svcDetail.SetBounds(0, listCard.Bottom + S(12), p.Width, dh);
                int rw = S(300);
                svcName.SetBounds(S(18), S(14), svcDetail.Width - rw - S(36), S(24));
                svcDesc.SetBounds(S(18), S(42), svcDetail.Width - rw - S(36), S(40));
                svcPath.SetBounds(S(18), S(88), svcDetail.Width - rw - S(36), S(22));
                svcStartLabel.SetBounds(svcDetail.Width - rw, S(14), rw - S(18), S(22));
                svcStart.SetBounds(svcDetail.Width - rw, S(40), rw - S(18), S(28));
                svcApply.SetBounds(svcDetail.Width - S(18) - S(110), S(80), S(110), S(32));
            };
            return p;
        }

        private void LoadServices()
        {
            OfflineWindows w = win;
            svcList.Rows.Clear(); svcList.EmptyText = "Reading services..."; svcList.Invalidate();
            if (preview) { services = OfflineServices.List(w, null); ServicesShow(); return; }
            Thread t = new Thread(delegate()
            {
                List<OfflineService> l = null; Exception err = null;
                try { l = OfflineServices.List(w, delegate(int n, int total) { OnUi(delegate { svcList.EmptyText = "Reading services... " + n + " of " + total; svcList.Invalidate(); }); }); }
                catch (Exception ex) { err = ex; }
                OnUi(delegate
                {
                    if (win != w) return;
                    if (err != null) { svcList.EmptyText = "Could not read the services: " + err.Message; svcList.Invalidate(); return; }
                    services = l; ServicesShow();
                });
            });
            t.IsBackground = true; t.Start();
        }


        private void ServicesShow()
        {
            if (services == null) return;
            string q = svcSearch.Text.Trim();
            List<FlatRow> rows = new List<FlatRow>();
            int hidden = 0;
            foreach (OfflineService s in services)
            {
                if (s.IsDriver && !svcDrivers.Checked) continue;
                if (svcHideMs.Checked && s.IsMicrosoft) { hidden++; continue; }
                if (q.Length > 0 && s.Display.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) < 0 && s.Key.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
                    s.Company.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
                FlatRow r = new FlatRow(s, s.Display, s.StartText, s.Company.Length > 0 ? s.Company : "Unknown", s.Key) { Icon = s.IsDriver ? "chip" : "services" };
                if (s.Start == 4) r.Dim = true;
                if (s.Start == 4) r.Color(1, Theme.Warn);
                rows.Add(r);
            }
            svcList.EmptyText = q.Length > 0 ? "Nothing matches \"" + q + "\"." : "No services to show.";
            svcList.Refresh(rows);
            svcCount.Text = rows.Count + " shown" + (hidden > 0 ? ", " + hidden + " from Microsoft hidden" : "");
            ServiceDetail();
        }

        private void ServiceDetail()
        {
            OfflineService s = svcList.Selected == null ? null : svcList.Selected.Tag as OfflineService;
            svcStart.Items.Clear();
            svcStart.Enabled = svcApply.Enabled = s != null;
            if (s == null) { svcName.Text = "Pick a service"; svcDesc.Text = "Its description and how it starts show here."; svcPath.Text = ""; return; }
            svcName.Text = s.Display;
            svcDesc.Text = s.Description.Length > 0 ? s.Description : (s.IsDriver ? "Driver" : "Service") + " \"" + s.Key + "\".";
            svcPath.Text = s.ImagePath;
            string[] names = { "Automatic", "Automatic (delayed start)", "Manual", "Disabled", "Boot (drivers)", "System (drivers)" };
            int n = s.IsDriver || s.Start <= 1 ? 6 : 4, sel = 2;
            for (int i = 0; i < n; i++)
            {
                svcStart.Items.Add(names[i]);
                if (StartValues[i] == s.Start && StartDelayed[i] == s.Delayed) sel = i;
            }
            svcStart.SelectedIndex = sel;
        }

        private void ServiceApply()
        {
            OfflineService s = svcList.Selected == null ? null : svcList.Selected.Tag as OfflineService;
            int i = svcStart.SelectedIndex;
            if (s == null || i < 0) return;
            int start = StartValues[i];
            bool delayed = StartDelayed[i];
            if (start == s.Start && delayed == s.Delayed) return;
            if (start == 4 && s.Critical && !preview)
            {
                int a = AskDialog.Show(this, "Services", "Disable " + s.Display + "?",
                    "Windows needs this " + (s.IsDriver ? "driver" : "service") + " to start. Disabling it will most likely stop Windows from starting " +
                    "(a blue screen or a black screen) until you set it back here.", "warning", 1, "Disable anyway", "Cancel");
                if (a != 0) return;
            }
            if (Do("change " + s.Display, delegate { OfflineServices.SetStart(win, s, start, delayed); }))
                Status(s.Display + " now starts: " + s.StartText.ToLowerInvariant() + ".", Theme.Ok);
            ServicesShow();
        }

        // ---- Startup apps ------------------------------------------------------------------------------------------

        private List<StartupItem> startup;
        private readonly FlatList suList = new FlatList();
        private readonly RemoteCard suWarn = new RemoteCard();
        private readonly Label suWarnText = new Label(), suCmd = new Label();
        private readonly IconBox suWarnIcon = new IconBox();
        private readonly FluentButton suToggle = new FluentButton(), suRemove = new FluentButton();

        private Panel BuildStartup()
        {
            Panel p = new Panel();
            PageTitle(p, PageStartup);
            suList.Columns.Add(new FlatColumn("Name", 230, true));
            suList.Columns.Add(new FlatColumn("Status", 120, false));
            suList.Columns.Add(new FlatColumn("Publisher", 190, false));
            suList.Columns.Add(new FlatColumn("For", 190, false));
            suList.EmptyText = "Nothing starts with Windows, apart from Windows itself.";
            suList.SelectionChanged += delegate { StartupDetail(); };
            RemoteCard listCard = new RemoteCard();
            listCard.Controls.Add(suList);
            suWarnText.AutoEllipsis = true;
            suWarn.Controls.Add(suWarnText);
            suWarn.Controls.Add(suWarnIcon);
            suCmd.ForeColor = Theme.Sub; suCmd.AutoEllipsis = true;
            suToggle.Text = "Disable";
            suToggle.Click += delegate { StartupToggle(); };
            suRemove.Text = "Remove";
            suRemove.Click += delegate { StartupFix(); };
            p.Controls.AddRange(new Control[] { suWarn, listCard, suCmd, suToggle, suRemove });
            p.Resize += delegate { StartupLayout(p, listCard); };
            suWarn.VisibleChanged += delegate { StartupLayout(p, listCard); };
            return p;
        }

        private void StartupLayout(Panel p, RemoteCard listCard)
        {
            int y = S(72);
            if (suWarn.Visible)
            {
                suWarn.SetBounds(0, y, p.Width, S(64));
                suWarnIcon.SetBounds(S(18), S(20), S(22), S(22));
                suWarnText.SetBounds(S(54), S(12), suWarn.Width - S(72), S(42));
                y += S(76);
            }
            int bh = S(52);
            listCard.SetBounds(0, y, p.Width, p.Height - y - bh);
            suList.SetBounds(S(4), S(4), listCard.Width - S(8), listCard.Height - S(8));
            suToggle.SetBounds(p.Width - S(250), listCard.Bottom + S(14), S(120), S(32));
            suRemove.SetBounds(p.Width - S(120), listCard.Bottom + S(14), S(120), S(32));
            suCmd.SetBounds(0, listCard.Bottom + S(18), p.Width - S(270), S(24));
        }

        private void LoadStartup()
        {
            if (win == null) return;
            try { startup = OfflineStartup.List(win); }
            catch (Exception ex) { suList.EmptyText = "Could not read the startup list: " + ex.Message; startup = new List<StartupItem>(); }
            List<FlatRow> rows = new List<FlatRow>();
            List<string> warn = new List<string>();
            foreach (StartupItem i in startup)
            {
                string status = i.Suspicious ? "Check this" : i.Enabled ? "Enabled" : "Disabled";
                FlatRow r = new FlatRow(i, i.Name, status, i.Company.Length > 0 ? i.Company : "Unknown", i.Where)
                { Icon = i.Suspicious ? "warning" : i.Kind == "folder" ? "folder" : "startup", Dim = !i.Enabled };
                if (i.Suspicious) { r.Color(1, Theme.Warn); warn.Add(i.Warning); }
                rows.Add(r);
            }
            suWarn.Visible = warn.Count > 0;
            suWarnText.Text = warn.Count == 0 ? "" : (warn.Count == 1 ? "One thing looks changed by a program: " : warn.Count + " things look changed by a program: ") +
                              string.Join(" ", warn.ToArray()) + " Malware does this. Select it below and press Reset if you didn't set it up.";
            suList.Refresh(rows);
            StartupDetail();
        }

        private void StartupDetail()
        {
            StartupItem i = suList.Selected == null ? null : suList.Selected.Tag as StartupItem;
            suToggle.Enabled = i != null && i.ApprovedPath != null;
            suRemove.Enabled = i != null && i.Kind != "folder";
            suToggle.Text = i != null && !i.Enabled ? "Enable" : "Disable";
            suRemove.Text = i != null && i.Suspicious ? "Reset" : "Remove";
            suCmd.Text = i == null ? "Pick an entry to enable, disable or remove it." : i.Command;
        }

        private void StartupToggle()
        {
            StartupItem i = suList.Selected == null ? null : suList.Selected.Tag as StartupItem;
            if (i == null) return;
            bool to = !i.Enabled;
            if (Do((to ? "enable " : "disable ") + i.Name, delegate { OfflineStartup.SetEnabled(win, i, to); }))
                Status(i.Name + (to ? " starts with Windows again." : " no longer starts with Windows (it stays installed)."), Theme.Ok);
            LoadStartup();
        }

        private void StartupFix()
        {
            StartupItem i = suList.Selected == null ? null : suList.Selected.Tag as StartupItem;
            if (i == null) return;
            if (!i.Suspicious && !preview)
            {
                int a = AskDialog.Show(this, "Startup apps", "Remove " + i.Name + " from startup?",
                    "The program stays installed; it just no longer starts with Windows. Disable is the gentler choice. You can undo this here.",
                    "warning", 0, "Remove", "Cancel");
                if (a != 0) return;
            }
            if (Do("change " + i.Name, delegate { OfflineStartup.Fix(win, i); }))
                Status(i.Suspicious ? i.Name + ": put back to Windows' own setting." : i.Name + " removed from startup.", Theme.Ok);
            LoadStartup();
        }

        // ---- Registry editor ---------------------------------------------------------------------------------------

        private sealed class KeyRef
        {
            public HiveInfo Hive; public string Path;
            public override bool Equals(object o) { KeyRef k = o as KeyRef; return k != null && k.Hive == Hive && string.Equals(k.Path, Path, StringComparison.OrdinalIgnoreCase); }
            public override int GetHashCode() { return Hive.GetHashCode() ^ Path.ToLowerInvariant().GetHashCode(); }
        }

        private readonly FlatList regTree = new FlatList(), regValues = new FlatList();
        private readonly SearchField regAddressField = new SearchField { ShowIcon = false };
        private TextBox regAddress { get { return regAddressField.Box; } }
        private readonly SearchField regFind = new SearchField();
        private readonly FluentButton regNewKey = new FluentButton(), regNewValue = new FluentButton(), regEdit = new FluentButton(), regRename = new FluentButton(),
                                      regDelete = new FluentButton(), regExport = new FluentButton(), regImport = new FluentButton();
        private volatile int findRun;

        private Panel BuildRegistry()
        {
            Panel p = new Panel();
            PageTitle(p, PageRegistry);
            regAddressField.Hint = "Type or paste a key, e.g. HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run";
            regAddress.KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; GoTo(regAddress.Text); } };
            regFind.Hint = "Find in the whole registry (Enter)";
            regFind.Box.KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Find(); } };
            regTree.ShowHeader = false;
            regTree.ExpandToggled += delegate(FlatRow r) { RegToggle(r); };
            regTree.SelectionChanged += delegate { RegShowValues(); };
            regValues.Columns.Add(new FlatColumn("Name", 220, false));
            regValues.Columns.Add(new FlatColumn("Type", 150, false));
            regValues.Columns.Add(new FlatColumn("Data", 200, true));
            regValues.RowActivated += delegate { RegEditValue(); };
            regValues.SelectionChanged += delegate { RegButtons(); };
            regValues.KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Delete) RegDelete(); if (e.KeyCode == Keys.F2) RegRename(); };
            regTree.KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Delete) RegDelete(); if (e.KeyCode == Keys.F2) RegRename(); };
            regNewKey.Text = "New key"; regNewKey.Click += delegate { RegNewKey(); };
            regNewValue.Text = "New value"; regNewValue.Click += delegate { RegNewValue(); };
            regEdit.Text = "Edit"; regEdit.Click += delegate { RegEditValue(); };
            regRename.Text = "Rename"; regRename.Click += delegate { RegRename(); };
            regDelete.Text = "Delete"; regDelete.Click += delegate { RegDelete(); };
            regExport.Text = "Export .reg"; regExport.Click += delegate { RegExport(); };
            regImport.Text = "Import .reg"; regImport.Click += delegate { RegImport(); };
            RemoteCard treeCard = new RemoteCard(), valCard = new RemoteCard();
            treeCard.Controls.Add(regTree); valCard.Controls.Add(regValues);
            FluentButton go = new FluentButton { Text = "Go" };
            go.Click += delegate { GoTo(regAddress.Text); };
            p.Controls.AddRange(new Control[] { regAddressField, go, regNewKey, regNewValue, regEdit, regRename, regDelete, regExport, regImport, regFind, treeCard, valCard });
            p.Resize += delegate
            {
                int top = S(72);
                regAddressField.SetBounds(0, top, p.Width - S(76), S(32));
                go.SetBounds(p.Width - S(64), top, S(64), S(32));
                int y = top + S(44), x = 0;
                foreach (FluentButton b in new[] { regNewKey, regNewValue, regEdit, regRename, regDelete, regExport, regImport })
                {
                    int bw = Math.Max(S(76), TextRenderer.MeasureText(b.Text, Font).Width + S(28));
                    b.SetBounds(x, y, bw, S(32)); x += bw + S(6);
                    if (b == regDelete) x += S(12);
                }
                regFind.SetBounds(Math.Max(x + S(12), p.Width - S(300)), y, Math.Min(S(300), p.Width - x - S(12)), S(32));
                int by = y + S(44), tw = S(360), h = p.Height - by;
                treeCard.SetBounds(0, by, tw, h);
                regTree.SetBounds(S(4), S(6), tw - S(8), h - S(12));
                int vh = findCard.Visible ? (h - S(12)) / 2 : h;
                valCard.SetBounds(tw + S(12), by, p.Width - tw - S(12), vh);
                regValues.SetBounds(S(4), S(4), valCard.Width - S(8), valCard.Height - S(8));
                if (findCard.Visible) FindLayout(new Rectangle(tw + S(12), by + vh + S(12), p.Width - tw - S(12), h - vh - S(12)));
            };
            BuildFindResults(p);
            return p;
        }

        private KeyRef CurKey { get { return regTree.Selected == null ? null : regTree.Selected.Tag as KeyRef; } }

        private void LoadRegTree()
        {
            if (win == null) return;
            List<FlatRow> rows = new List<FlatRow>();
            foreach (HiveInfo h in win.Hives)
                rows.Add(new FlatRow(new KeyRef { Hive = h, Path = "" }, HiveTitle(h)) { Icon = "registry", Expandable = true });
            regTree.SetRows(rows, rows.Count > 0 ? rows[0].Tag : null);
        }

        private static string HiveTitle(HiveInfo h)
        {
            switch (h.Kind)
            {
                case HiveKind.System: return "HKLM\\SYSTEM";
                case HiveKind.Software: return "HKLM\\SOFTWARE";
                case HiveKind.Default: return "HKU\\.DEFAULT";
                case HiveKind.User: return "HKCU  ·  " + h.UserName;
                case HiveKind.UserClasses: return "HKCU\\Software\\Classes  ·  " + h.UserName;
                default: return "HKCU  ·  new accounts (Default user)";
            }
        }

        private void RegToggle(FlatRow r)
        {
            int i = regTree.Rows.IndexOf(r);
            if (i < 0) return;
            KeyRef k = (KeyRef)r.Tag;
            List<FlatRow> rows = new List<FlatRow>(regTree.Rows);
            if (r.Expanded)
            {
                int j = i + 1;
                while (j < rows.Count && rows[j].Level > r.Level) j++;
                rows.RemoveRange(i + 1, j - i - 1);
                r.Expanded = false;
                regTree.Refresh(rows);
                return;
            }
            List<string> subs;
            try { subs = win.SubKeys(k.Hive, k.Path); }
            catch (Exception ex) { Fail("Could not open " + HiveTitle(k.Hive), ex); return; }
            r.Expanded = true;
            r.Expandable = subs.Count > 0;
            List<FlatRow> add = new List<FlatRow>();
            foreach (string s in subs)
                add.Add(new FlatRow(new KeyRef { Hive = k.Hive, Path = RegStore.Join(k.Path, s) }, s) { Icon = "folder", Level = r.Level + 1, Expandable = true });
            rows.InsertRange(i + 1, add);
            regTree.Refresh(rows);
        }

        private void RegShowValues()
        {
            KeyRef k = CurKey;
            if (k == null || win == null) { regValues.SetRows(new List<FlatRow>(), null); RegButtons(); return; }
            regAddress.Text = win.ShortPath(k.Hive, k.Path);
            List<FlatRow> rows = new List<FlatRow>();
            List<RegVal> vals;
            try { vals = win.Values(k.Hive, k.Path); }
            catch (Exception ex) { Fail("Could not read " + regAddress.Text, ex); vals = new List<RegVal>(); }
            bool hasDefault = vals.Exists(delegate(RegVal v) { return v.Name.Length == 0; });
            if (!hasDefault) rows.Add(new FlatRow(null, "(Default)", "REG_SZ", "(value not set)") { Dim = true });
            vals.Sort(delegate(RegVal a, RegVal b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
            foreach (RegVal v in vals)
                rows.Add(new FlatRow(v.Name, v.Name.Length == 0 ? "(Default)" : v.Name, RegVal.TypeName(v.Type), v.Display()));
            regValues.EmptyText = "";
            regValues.Refresh(rows);
            RegButtons();
        }

        private string CurValueName { get { FlatRow r = regValues.Selected; return r == null ? null : r.Tag as string ?? (r.Cells[0] == "(Default)" ? "" : null); } }

        private void RegButtons()
        {
            KeyRef k = CurKey;
            bool key = k != null, val = regValues.Selected != null && regValues.Selected.Tag is string;
            regNewKey.Enabled = regNewValue.Enabled = regExport.Enabled = regImport.Enabled = key;
            regEdit.Enabled = key && regValues.Selected != null;
            regRename.Enabled = val && CurValueName.Length > 0 || (key && k.Path.Length > 0 && !regValues.Focused);
            regDelete.Enabled = val || (key && k.Path.Length > 0);
        }

        private void RegEditValue()
        {
            KeyRef k = CurKey;
            string name = CurValueName;
            if (k == null || name == null) return;
            RegVal v = win.Get(k.Hive, k.Path, name) ?? RegVal.Str(name, "");
            using (ValueDialog d = new ValueDialog(v, false, win.ShortPath(k.Hive, k.Path)))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                if (Do("save the value", delegate { win.Set(k.Hive, k.Path, d.Result); })) Status("Saved " + (name.Length == 0 ? "(Default)" : name) + ".", Theme.Ok);
            }
            RegShowValues();
        }

        private void RegNewValue()
        {
            KeyRef k = CurKey;
            if (k == null) return;
            string name = "New value";
            for (int n = 2; win.Get(k.Hive, k.Path, name) != null; n++) name = "New value #" + n;
            using (ValueDialog d = new ValueDialog(RegVal.Str(name, ""), true, win.ShortPath(k.Hive, k.Path)))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                if (win.Get(k.Hive, k.Path, d.Result.Name) != null &&
                    AskDialog.Show(this, "Registry editor", "Replace \"" + d.Result.Name + "\"?", "A value with that name exists already.", "warning", 0, "Replace", "Cancel") != 0) return;
                if (Do("add the value", delegate { win.Set(k.Hive, k.Path, d.Result); })) Status("Added " + d.Result.Name + ".", Theme.Ok);
            }
            RegShowValues();
        }

        private void RegNewKey()
        {
            KeyRef k = CurKey;
            if (k == null) return;
            using (NameDialog d = new NameDialog("New key", "New key", "Under " + win.ShortPath(k.Hive, k.Path), "New key"))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                string path = RegStore.Join(k.Path, d.Value);
                if (!Do("create the key", delegate { win.CreateKey(k.Hive, path); })) return;
                Status("Created " + d.Value + ".", Theme.Ok);
                NavigateTo(k.Hive, path);
            }
        }

        private void RegRename()
        {
            KeyRef k = CurKey;
            if (k == null) return;
            string val = regValues.Focused || regValues.ContainsFocus ? CurValueName : null;
            if (val != null && val.Length > 0)
            {
                using (NameDialog d = new NameDialog("Rename value", "Rename value", "New name for \"" + val + "\"", val))
                {
                    if (d.ShowDialog(this) != DialogResult.OK || d.Value == val) return;
                    Do("rename the value", delegate { win.RenameValue(k.Hive, k.Path, val, d.Value); });
                }
                RegShowValues();
                return;
            }
            if (k.Path.Length == 0) return;
            using (NameDialog d = new NameDialog("Rename key", "Rename key", "New name for \"" + RegStore.Leaf(k.Path) + "\"", RegStore.Leaf(k.Path)))
            {
                if (d.ShowDialog(this) != DialogResult.OK || d.Value == RegStore.Leaf(k.Path)) return;
                if (!Do("rename the key", delegate { win.RenameKey(k.Hive, k.Path, d.Value); })) return;
                string parent = RegStore.Parent(k.Path);
                CollapseReload(k.Hive, parent);
                NavigateTo(k.Hive, RegStore.Join(parent, d.Value));
            }
        }

        private void RegDelete()
        {
            KeyRef k = CurKey;
            if (k == null) return;
            string val = (regValues.Focused || regValues.ContainsFocus) && regValues.Selected != null ? CurValueName : null;
            if (val != null)
            {
                if (win.Get(k.Hive, k.Path, val) == null) return;
                if (!preview && AskDialog.Show(this, "Registry editor", "Delete " + (val.Length == 0 ? "(Default)" : "\"" + val + "\"") + "?",
                        "From " + win.ShortPath(k.Hive, k.Path) + ". You can undo this here.", "warning", 0, "Delete", "Cancel") != 0) return;
                if (Do("delete the value", delegate { win.DeleteValue(k.Hive, k.Path, val); })) Status("Deleted " + (val.Length == 0 ? "(Default)" : val) + ".", Theme.Ok);
                RegShowValues();
                return;
            }
            if (k.Path.Length == 0) return;
            if (!preview && AskDialog.Show(this, "Registry editor", "Delete the key \"" + RegStore.Leaf(k.Path) + "\"?",
                    "With everything in it: " + win.ShortPath(k.Hive, k.Path) + ". You can undo this here while this window is open.", "warning", 0, "Delete", "Cancel") != 0) return;
            if (!Do("delete the key", delegate { win.DeleteKey(k.Hive, k.Path); })) return;
            Status("Deleted " + RegStore.Leaf(k.Path) + ".", Theme.Ok);
            string parent = RegStore.Parent(k.Path);
            CollapseReload(k.Hive, parent);
            NavigateTo(k.Hive, parent);
        }

        // Re-reads the children of an expanded key (after a rename / delete).
        private void CollapseReload(HiveInfo h, string path)
        {
            for (int i = 0; i < regTree.Rows.Count; i++)
                if (Equals(regTree.Rows[i].Tag, new KeyRef { Hive = h, Path = path }))
                {
                    if (regTree.Rows[i].Expanded) RegToggle(regTree.Rows[i]);
                    return;
                }
        }

        private void RegExport()
        {
            KeyRef k = CurKey;
            if (k == null) return;
            using (SaveFileDialog d = new SaveFileDialog { Filter = "Registry files (*.reg)|*.reg", FileName = (k.Path.Length == 0 ? k.Hive.Label : RegStore.Leaf(k.Path)) + ".reg" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                int n = 0;
                Cursor = Cursors.WaitCursor;
                try { n = RegFile.Export(win, k.Hive, k.Path, d.FileName); Status("Exported " + n + " key(s) to " + d.FileName + ".", Theme.Ok); }
                catch (Exception ex) { Fail("Could not export", ex); }
                finally { Cursor = Cursors.Default; }
            }
        }

        private void RegImport()
        {
            using (OpenFileDialog d = new OpenFileDialog { Filter = "Registry files (*.reg)|*.reg|All files|*.*" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                HiveInfo user = null;
                KeyRef k = CurKey;
                if (k != null && k.Hive.IsUser) user = k.Hive;
                else foreach (HiveInfo h in win.Users) if (h.Kind == HiveKind.User) { user = h; break; }
                RegFile.Result r = null;
                if (Do("import " + Path.GetFileName(d.FileName), delegate { r = RegFile.Import(win, d.FileName, user); }))
                {
                    Status("Imported " + r.Keys + " key(s) and " + r.Values + " value(s)" + (r.Deleted > 0 ? ", deleted " + r.Deleted : "") +
                           (user != null ? ". HKEY_CURRENT_USER went to " + user.UserName : "") + "." + (r.Skipped > 0 ? " " + r.Skipped + " key(s) skipped." : ""), Theme.Ok);
                    if (r.Problems.Count > 0)
                        AskDialog.Show(this, "Import", "Some lines were skipped", string.Join("\r\n", r.Problems.ToArray()), "info", 0, "OK");
                }
                LoadRegTree();
            }
        }

        private void GoTo(string typed)
        {
            if (win == null) return;
            HiveInfo user = CurKey != null && CurKey.Hive.IsUser ? CurKey.Hive : null;
            if (user == null) foreach (HiveInfo h in win.Users) if (h.Kind == HiveKind.User) { user = h; break; }
            HiveInfo hive; string path;
            if (!win.Resolve(typed, user, out hive, out path)) { Status("Not a path in this Windows' registry: " + typed, Theme.Bad); return; }
            if (!win.KeyExists(hive, path)) { Status("That key does not exist: " + typed, Theme.Bad); return; }
            NavigateTo(hive, path);
        }

        private void NavigateTo(HiveInfo hive, string path)
        {
            if (regTree.Rows.Count == 0) LoadRegTree();
            string cur = "";
            string[] parts = path.Length == 0 ? new string[0] : path.Split('\\');
            for (int depth = 0; depth <= parts.Length; depth++)
            {
                KeyRef want = new KeyRef { Hive = hive, Path = cur };
                int i = regTree.Rows.FindIndex(delegate(FlatRow r) { return Equals(r.Tag, want); });
                if (i < 0) break;
                if (depth == parts.Length) { regTree.SelectedIndex = i; regTree.Focus(); return; }
                if (!regTree.Rows[i].Expanded) RegToggle(regTree.Rows[i]);
                cur = RegStore.Join(cur, parts[depth]);
            }
        }

        // Every key, value name and text value that contains the words, in all hives, on a background thread. The
        // results list fills while it searches; Esc stops.
        private void Find()
        {
            string q = regFind.Text.Trim();
            if (q.Length == 0 || win == null) return;
            int run = ++findRun;
            OfflineWindows w = win;
            List<HiveInfo> hives = new List<HiveInfo>(w.Hives);
            FindBegin(q);
            Thread t = new Thread(delegate()
            {
                List<FindHit> batch = new List<FindHit>();
                int seen = 0, found = 0;
                foreach (HiveInfo h in hives)
                {
                    Queue<string> todo = new Queue<string>();
                    todo.Enqueue("");
                    while (todo.Count > 0 && run == findRun && !findStopped && win == w && found < FindMax)
                    {
                        string k = todo.Dequeue();
                        if (++seen % 2000 == 0)
                        {
                            int n = seen; List<FindHit> part = batch; batch = new List<FindHit>();
                            OnUi(delegate { if (run == findRun) FindProgress(part, n, false); });
                        }
                        try
                        {
                            if (k.Length > 0 && RegStore.Leaf(k).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) { batch.Add(new FindHit { Hive = h, Key = k }); found++; }
                            foreach (RegVal v in w.Values(h, k))
                            {
                                string d = v.IsText ? v.AsString() : v.Type == RegVal.MULTI_SZ ? string.Join(" ", v.AsMulti()) : null;
                                if (v.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 || (d != null && d.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0))
                                { batch.Add(new FindHit { Hive = h, Key = k, Value = v }); found++; }
                            }
                            foreach (string sub in w.SubKeys(h, k)) todo.Enqueue(RegStore.Join(k, sub));
                        }
                        catch (Exception) { }
                    }
                }
                int total = seen; List<FindHit> rest = batch;
                OnUi(delegate { if (run == findRun) FindProgress(rest, total, true); });
            });
            t.IsBackground = true; t.Start();
        }

        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Escape) { findStopped = true; cmpStop = true; } base.OnKeyDown(e); }

        // ---- Changes -----------------------------------------------------------------------------------------------

        private readonly FlatList chList = new FlatList(), bkList = new FlatList();
        private readonly FluentButton chUndo = new FluentButton(), chUndoAll = new FluentButton(), bkRestore = new FluentButton(), bkCompare = new FluentButton();
        private readonly Label bkNote = new Label();

        private Panel BuildChanges()
        {
            Panel p = new Panel();
            PageTitle(p, PageChanges);
            Label h1 = new Label { Text = "Changes made in this window", Font = cardFont };
            Label h2 = new Label { Text = "Saved copies of the registry", Font = cardFont };
            chList.Columns.Add(new FlatColumn("Time", 90, false));
            chList.Columns.Add(new FlatColumn("Change", 300, true));
            chList.Columns.Add(new FlatColumn("Where", 260, true));
            chList.EmptyText = "Nothing changed yet.";
            bkList.Columns.Add(new FlatColumn("Saved", 200, false));
            bkList.Columns.Add(new FlatColumn("Contains", 300, true));
            bkList.EmptyText = "No saved copies yet. One is made automatically before the first change.";
            chUndo.Text = "Undo last change"; chUndo.Click += delegate { UndoLast(); };
            chUndoAll.Text = "Undo all"; chUndoAll.Click += delegate { UndoAll(); };
            bkRestore.Text = "Put this copy back..."; bkRestore.Click += delegate { RestoreBackup(); };
            bkList.SelectionChanged += delegate { bkRestore.Enabled = bkCompare.Enabled = bkList.Selected != null; };
            bkCompare.Text = "Compare with now"; bkCompare.Click += delegate { CompareBackup(); };
            bkNote.ForeColor = Theme.Sub; bkNote.AutoEllipsis = true;
            RemoteCard c1 = new RemoteCard(), c2 = new RemoteCard();
            c1.Controls.Add(chList); c2.Controls.Add(bkList);
            bkHead = h2;
            BuildCompare(c2);
            p.Controls.AddRange(new Control[] { h1, chUndo, chUndoAll, c1, h2, bkNote, bkCompare, bkRestore, cmpBack, cmpPut, c2 });
            changesLayout = delegate
            {
                int y = S(72), half = cmpList.Visible ? S(150) : (p.Height - y - S(100)) / 2;
                h1.SetBounds(0, y + S(6), S(400), S(24));
                chUndoAll.SetBounds(p.Width - S(110), y, S(110), S(32));
                chUndo.SetBounds(chUndoAll.Left - S(8) - S(160), y, S(160), S(32));
                c1.SetBounds(0, y + S(42), p.Width, half);
                chList.SetBounds(S(4), S(4), c1.Width - S(8), c1.Height - S(8));
                int y2 = c1.Bottom + S(18);
                h2.SetBounds(0, y2 + S(6), h2.PreferredWidth + S(4), S(24));
                bkRestore.SetBounds(p.Width - S(190), y2, S(190), S(32));
                bkCompare.SetBounds(bkRestore.Left - S(8) - S(170), y2, S(170), S(32));
                cmpPut.SetBounds(p.Width - S(160), y2, S(160), S(32));
                cmpBack.SetBounds(cmpPut.Left - S(8) - S(170), y2, S(170), S(32));
                int noteRight = (cmpBack.Visible ? cmpBack.Left : bkCompare.Left) - S(12);
                bkNote.SetBounds(h2.Right + S(12), y2 + S(9), Math.Max(0, noteRight - h2.Right - S(12)), S(22));
                c2.SetBounds(0, y2 + S(42), p.Width, p.Height - y2 - S(42));
                bkList.SetBounds(S(4), S(4), c2.Width - S(8), c2.Height - S(8));
                cmpList.SetBounds(S(4), S(4), c2.Width - S(8), c2.Height - S(8));
            };
            p.Resize += delegate { changesLayout(); };
            return p;
        }

        private void ShowChanges()
        {
            List<FlatRow> rows = new List<FlatRow>();
            if (win != null)
                for (int i = win.Changes.Count - 1; i >= 0; i--)
                {
                    RegChange c = win.Changes[i];
                    rows.Add(new FlatRow(c, c.Time.ToString("HH:mm:ss"), c.What, c.Where) { Icon = i == win.Changes.Count - 1 ? "undo" : "history" });
                }
            chList.Refresh(rows);
            chUndo.Enabled = chUndoAll.Enabled = rows.Count > 0;
            List<FlatRow> bk = new List<FlatRow>();
            if (win != null && !preview)
                foreach (RegBackup b in OfflineWindows.Backups(win.Root))
                    bk.Add(new FlatRow(b, b.Time.ToString("d MMM yyyy, HH:mm"), b.Describe()) { Icon = "backup" });
            if (preview && FakeBackups != null) bk = FakeBackups();
            bkList.Refresh(bk);
            bkRestore.Enabled = bkCompare.Enabled = bkList.Selected != null;
            if (cmpList.Visible) { ShowCompare(); return; }
            bkNote.Text = win == null ? "" : "In " + Path.Combine(win.Root, OfflineWindows.BackupFolder);
        }

        internal static Func<List<FlatRow>> FakeBackups;

        private void UndoAll()
        {
            if (win == null || !win.CanUndo) return;
            if (!preview && AskDialog.Show(this, "Changes", "Undo all " + win.Changes.Count + " changes?",
                    "Everything changed in this window goes back to how it was.", "warning", 0, "Undo all", "Cancel") != 0) return;
            int n = 0;
            if (Do("undo", delegate { n = win.UndoAll(); })) Status(n + " change(s) undone.", Theme.Ok);
            AfterUndo();
        }

        private void RestoreBackup()
        {
            RegBackup b = bkList.Selected == null ? null : bkList.Selected.Tag as RegBackup;
            if (b == null || win == null) return;
            if (AskDialog.Show(this, "Changes", "Put back the copy from " + b.Time.ToString("d MMM yyyy, HH:mm") + "?",
                    "These registry files go back to how they were then: " + b.Describe() + ". Changes made to them since, by you or by Windows, " +
                    "are lost. The registry is closed for this and opened again.", "warning", 1, "Put it back", "Cancel") != 0) return;
            string root = win.Root;
            Close0();
            try
            {
                List<string> log = new List<string>();
                OfflineWindows.RestoreBackup(b, delegate(string s) { log.Add(s); });
                Status("Put back the copy from " + b.Time.ToString("d MMM yyyy, HH:mm") + " (" + log.Count + " file(s)).", Theme.Ok);
            }
            catch (Exception ex) { Fail("Could not put the copy back", ex); }
            Use(OfflineWindows.Open(root, null), null);
            ShowChanges();
        }

        // ---- screenshots -------------------------------------------------------------------------------------------

        internal void PreviewSelect(int pageIndex, string treePath, int listIndex)
        {
            ShowPage(pageIndex);
            if (pageIndex == PagePolicy && treePath != null)
            {
                foreach (AdmxCategory c in admx.Categories.Values)
                    if (c.Display == treePath) { ExpandTo(c, false); break; }
                if (listIndex >= 0) gpPolicies.SelectedIndex = listIndex;
            }
            if (pageIndex == PageRegistry && treePath != null)
            {
                HiveInfo h; string p;
                if (win.Resolve(treePath, win.Users.Count > 0 ? win.Users[0] : null, out h, out p)) NavigateTo(h, p);
                if (listIndex >= 0) regValues.SelectedIndex = listIndex;
            }
            if (pageIndex == PageServices && listIndex >= 0) svcList.SelectedIndex = listIndex;
            if (pageIndex == PageStartup && listIndex >= 0) suList.SelectedIndex = listIndex;
            ActiveControl = null;
        }

        // "action:gpedit" etc. (Start menu, All tools) -> the page it opens; -1 for other targets.
        public static int PageFor(string target)
        {
            switch ((target ?? "").ToLowerInvariant())
            {
                case "action:quickfixes": return PageFixes;
                case "action:gpedit": return PagePolicy;
                case "action:services": return PageServices;
                case "action:startupapps": return PageStartup;
                case "action:regedit": return PageRegistry;
                case "action:netsettings": return PageNetwork;
                default: return -1;
            }
        }

        internal OfflineWindows Session { get { return win; } }
        internal OfflineGpo Gpo { get { return gpo; } }
        internal AdmxSet Definitions { get { return admx; } }
        internal void SetStatus(string s, bool ok) { Status(s, ok ? Theme.Ok : Theme.Sub); }
    }

    internal sealed partial class MainForm
    {
        private void OpenOfflineEditor(int page)
        {
            OfflineEditorForm f = new OfflineEditorForm(page);
            f.FormClosed += delegate { f.Dispose(); };
            f.Show(this);
        }
    }
}
