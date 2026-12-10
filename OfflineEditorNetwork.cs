// Registry & policies, part 2: the Network page (hosts file, proxy, adapters), the results list of the registry
// search, and comparing a saved copy of the registry with now (Changes page). Engine: OfflineNetwork.cs, RegCompare.cs.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    internal sealed partial class OfflineEditorForm
    {
        // ---- Network -----------------------------------------------------------------------------------------------

        private readonly FlatList netList = new FlatList();
        private readonly RemoteCard netWarn = new RemoteCard();
        private readonly IconBox netWarnIcon = new IconBox();
        private readonly Label netWarnText = new Label(), netDetail = new Label();
        private readonly FluentButton netFix = new FluentButton(), netResetHosts = new FluentButton(), netResetAll = new FluentButton();

        private Panel BuildNetwork()
        {
            Panel p = new Panel();
            PageTitle(p, PageNetwork);
            netList.Columns.Add(new FlatColumn("Setting", 260, false));
            netList.Columns.Add(new FlatColumn("Value", 300, true));
            netList.Columns.Add(new FlatColumn("Note", 300, false));
            netList.EmptyText = "Reading...";
            netList.SelectionChanged += delegate { NetButtons(); };
            netList.RowActivated += delegate { NetFix(); };
            RemoteCard listCard = new RemoteCard();
            listCard.Controls.Add(netList);
            netWarnText.AutoEllipsis = true;
            netWarn.Controls.AddRange(new Control[] { netWarnIcon, netWarnText });
            netWarn.Visible = false;
            netFix.Text = "Remove"; netFix.Click += delegate { NetFix(); };
            netResetHosts.Text = "Reset hosts file"; netResetHosts.Click += delegate { NetResetHosts(); };
            netResetAll.Text = "Reset all network settings"; netResetAll.Click += delegate { NetResetAll(); };
            netDetail.ForeColor = Theme.Sub; netDetail.AutoEllipsis = true;
            p.Controls.AddRange(new Control[] { netWarn, listCard, netDetail, netResetAll, netResetHosts, netFix });
            Action layout = delegate
            {
                int y = S(72);
                if (netWarn.Visible)
                {
                    netWarn.SetBounds(0, y, p.Width, S(64));
                    netWarnIcon.SetBounds(S(18), S(21), S(22), S(22));
                    netWarnText.SetBounds(S(54), S(12), netWarn.Width - S(72), S(42));
                    y += S(76);
                }
                int bh = S(52);
                listCard.SetBounds(0, y, p.Width, p.Height - y - bh);
                netList.SetBounds(S(4), S(4), listCard.Width - S(8), listCard.Height - S(8));
                int by = listCard.Bottom + S(14);
                int wf = Math.Max(S(150), TextRenderer.MeasureText(netFix.Text, Font).Width + S(32));
                netFix.SetBounds(p.Width - wf, by, wf, S(32));
                netResetHosts.SetBounds(netFix.Left - S(8) - S(150), by, S(150), S(32));
                netResetAll.SetBounds(netResetHosts.Left - S(8) - S(210), by, S(210), S(32));
                netDetail.SetBounds(0, by + S(5), Math.Max(0, netResetAll.Left - S(12)), S(22));
            };
            p.Resize += delegate { layout(); };
            netWarn.VisibleChanged += delegate { layout(); };
            netFix.TextChanged += delegate { layout(); };
            return p;
        }

        private void LoadNetwork()
        {
            if (win == null) return;
            List<FlatRow> rows = new List<FlatRow>();
            List<string> warn = new List<string>();
            try
            {
                List<HostsEntry> hosts = OfflineNetwork.Hosts(win);
                rows.Add(new FlatRow(null, "Hosts file", "", "") { Group = true });
                int shown = 0;
                foreach (HostsEntry e in hosts)
                {
                    if (e.Host == "localhost") continue;
                    FlatRow r = new FlatRow(e, e.Host, e.Ip, e.Note) { Icon = e.Suspicious ? "warning" : "globe" };
                    if (e.Suspicious) r.Color(2, Theme.Warn);
                    rows.Add(r); shown++;
                }
                if (shown == 0) rows.Add(new FlatRow("hosts-empty", "No entries", "", "As Windows comes: every name is looked up on the internet") { Icon = "ok", Dim = true });
                int bad = hosts.FindAll(delegate(HostsEntry e) { return e.Suspicious; }).Count;
                if (bad > 0) warn.Add(bad == 1 ? "the hosts file blocks or redirects a Microsoft or security site" : "the hosts file blocks or redirects " + bad + " Microsoft or security sites");

                rows.Add(new FlatRow(null, "Proxy", "", "") { Group = true });
                foreach (ProxySetting ps in OfflineNetwork.Proxies(win))
                {
                    FlatRow r = new FlatRow(ps, ps.Who, ps.Text, ps.Set ? "Web traffic goes through this" : "") { Icon = ps.Set ? "warning" : "user", Dim = !ps.Set };
                    if (ps.Hive == null) r.Icon = ps.Set ? "warning" : "services";
                    if (ps.Set) r.Color(1, Theme.Warn);
                    rows.Add(r);
                    if (ps.Set) warn.Add(ps.Who + " uses a proxy (" + ps.Text + ")");
                }

                rows.Add(new FlatRow(null, "Network adapters", "", "") { Group = true });
                string g = OfflineNetwork.GlobalDns(win);
                if (g.Length > 0) rows.Add(new FlatRow("global-dns", "All adapters", "DNS " + g, "Set for every adapter") { Icon = "ethernet" }.Color(1, Theme.Warn));
                List<OfflineAdapter> ads = OfflineNetwork.Adapters(win);
                foreach (OfflineAdapter a in ads)
                    rows.Add(new FlatRow(a, a.Name, a.Text, a.Changed ? "Set by hand: wrong on another network" : "") { Icon = a.Name.IndexOf("Wi-Fi", StringComparison.OrdinalIgnoreCase) >= 0 ? "wifi3" : "ethernet", Dim = !a.Changed });
                if (ads.Count == 0) rows.Add(new FlatRow("no-adapters", "No network adapters", "", "Windows has not set one up yet") { Dim = true });
            }
            catch (Exception ex) { netList.EmptyText = "Could not read the network settings: " + ex.Message; rows.Clear(); }
            netWarn.Visible = warn.Count > 0;
            netWarnIcon.Warning = true;
            netWarnText.Text = warn.Count == 0 ? "" : Cap(string.Join("; ", warn.ToArray())) + ". Select it and choose Remove, or reset everything.";
            netList.Refresh(rows);
            NetButtons();
        }

        private static string Cap(string s) { return s.Length == 0 ? s : char.ToUpper(s[0]) + s.Substring(1); }

        private void NetButtons()
        {
            object t = netList.Selected == null ? null : netList.Selected.Tag;
            HostsEntry he = t as HostsEntry; ProxySetting ps = t as ProxySetting; OfflineAdapter na = t as OfflineAdapter;
            netFix.Text = he != null ? "Remove entry" : ps != null ? "Remove proxy" : na != null || "global-dns".Equals(t) ? "Use automatic" : "Remove";
            netFix.Enabled = win != null && (he != null || (ps != null && ps.Set) || (na != null && na.Changed) || "global-dns".Equals(t));
            netResetHosts.Enabled = netResetAll.Enabled = win != null;
            netDetail.Text = he != null ? "Line " + (he.Line + 1) + " of " + (win == null ? "hosts" : OfflineNetwork.HostsPath(win))
                : na != null ? "Adapter " + na.Guid
                : ps != null && ps.Hive != null ? "HKCU\\" + OfflineNetwork.InetSettings + "  ·  " + ps.Who
                : ps != null ? "HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Internet Settings\\Connections › WinHttpSettings"
                : "Changes are saved in this Windows and can be undone.";
        }

        private void NetFix()
        {
            if (win == null || netList.Selected == null) return;
            object t = netList.Selected.Tag;
            HostsEntry he = t as HostsEntry; ProxySetting ps = t as ProxySetting; OfflineAdapter na = t as OfflineAdapter;
            if (he != null && Do("remove the hosts entry", delegate { OfflineNetwork.RemoveHosts(win, new[] { he }); }))
                Status("Removed " + he.Host + " from the hosts file.", Theme.Ok);
            else if (ps != null && ps.Set && Do("remove the proxy", delegate { win.Batch("Remove the proxy of " + ps.Who, "Network", delegate { OfflineNetwork.RemoveProxy(win, ps); }); }))
                Status(ps.Who + " no longer uses a proxy.", Theme.Ok);
            else if (na != null && na.Changed && Do("change the adapter", delegate { OfflineNetwork.MakeAutomatic(win, na); }))
                Status(na.Name + " gets its address and DNS from the network again.", Theme.Ok);
            else if ("global-dns".Equals(t) && Do("change DNS", delegate { win.Batch("Automatic DNS for all adapters", "Network", delegate { OfflineNetwork.ClearGlobalDns(win); }); }))
                Status("DNS is automatic again.", Theme.Ok);
            LoadNetwork();
        }

        private void NetResetHosts()
        {
            if (win == null) return;
            if (!preview && AskDialog.Show(this, "Network", "Reset the hosts file?",
                    "The hosts file goes back to how Windows comes, without entries. Programs that put entries there on purpose (ad blockers, " +
                    "some development tools) add them again. You can undo this.", "warning", 0, "Reset", "Cancel") != 0) return;
            if (Do("reset the hosts file", delegate { OfflineNetwork.ResetHosts(win); })) Status("The hosts file is as Windows comes.", Theme.Ok);
            LoadNetwork();
        }

        private void NetResetAll()
        {
            if (win == null) return;
            if (!preview && AskDialog.Show(this, "Network", "Reset all network settings?",
                    "The hosts file goes back to how Windows comes, no account uses a proxy, and every adapter gets its address and DNS from the " +
                    "network. Wi-Fi passwords and VPNs stay. This fixes most \"connected, no internet\" problems after malware or an old setup. " +
                    "You can undo it.", "warning", 0, "Reset", "Cancel") != 0) return;
            if (Do("reset the network settings", delegate { OfflineNetwork.ResetAll(win); })) Status("Network settings are reset.", Theme.Ok);
            LoadNetwork();
        }

        // ---- registry search results -------------------------------------------------------------------------------

        private sealed class FindHit { public HiveInfo Hive; public string Key; public RegVal Value; }
        private const int FindMax = 2000;
        private volatile bool findStopped;
        private readonly RemoteCard findCard = new RemoteCard();
        private readonly FlatList findList = new FlatList();
        private readonly Label findHead = new Label();
        private readonly FluentButton findClose = new FluentButton();
        private readonly List<FlatRow> findRows = new List<FlatRow>();
        private string findQuery = "";

        private void BuildFindResults(Panel p)
        {
            findList.Columns.Add(new FlatColumn("Key", 300, true));
            findList.Columns.Add(new FlatColumn("Value", 130, false));
            findList.Columns.Add(new FlatColumn("Data", 170, false));
            findList.EmptyText = "Searching...";
            findList.SelectionChanged += delegate { FindOpen(); };
            findHead.Font = cardFont; findHead.AutoEllipsis = true;
            findClose.Text = "Close";
            findClose.Click += delegate { findStopped = true; findCard.Visible = false; };
            findCard.Controls.AddRange(new Control[] { findHead, findClose, findList });
            findCard.Visible = false;
            p.Controls.Add(findCard);
            findCard.VisibleChanged += delegate { p.Width++; p.Width--; };
        }

        private void FindLayout(Rectangle r)
        {
            findCard.Bounds = r;
            findClose.SetBounds(findCard.Width - S(12) - S(90), S(10), S(90), S(30));
            findHead.SetBounds(S(16), S(14), findClose.Left - S(28), S(24));
            findList.SetBounds(S(4), S(48), findCard.Width - S(8), findCard.Height - S(52));
        }

        private void FindBegin(string q)
        {
            findStopped = false;
            findQuery = q;
            findRows.Clear();
            findList.EmptyText = "Searching...";
            findList.SetRows(new List<FlatRow>(), null);
            findHead.Text = "Searching the whole registry for \"" + q + "\"...";
            findCard.Visible = true;
            Status("Searching every hive for \"" + q + "\"... (Esc stops)");
        }

        private void FindProgress(List<FindHit> hits, int keys, bool done)
        {
            foreach (FindHit h in hits)
            {
                string data = h.Value == null ? "" : h.Value.Display();
                FlatRow r = new FlatRow(h, win.ShortPath(h.Hive, h.Key), h.Value == null ? "" : (h.Value.Name.Length == 0 ? "(Default)" : h.Value.Name), data)
                { Icon = h.Value == null ? "folder" : "key" };
                findRows.Add(r);
            }
            if (hits.Count > 0) findList.Refresh(new List<FlatRow>(findRows));
            string n = findRows.Count.ToString("N0", CultureInfo.CurrentCulture);
            if (!done)
            {
                findHead.Text = n + " found so far for \"" + findQuery + "\"";
                Status("Searching... " + keys.ToString("N0", CultureInfo.CurrentCulture) + " keys so far (Esc stops)");
                return;
            }
            findList.EmptyText = "Nothing in this registry contains \"" + findQuery + "\".";
            findList.Invalidate();
            bool capped = findRows.Count >= FindMax;
            findHead.Text = (findRows.Count == 0 ? "Nothing found" : n + (capped ? "+ results" : findRows.Count == 1 ? " result" : " results")) + " for \"" + findQuery + "\"";
            Status(findStopped ? "Search stopped after " + keys.ToString("N0", CultureInfo.CurrentCulture) + " keys."
                : "Searched " + keys.ToString("N0", CultureInfo.CurrentCulture) + " keys" + (capped ? "; showing the first " + FindMax.ToString("N0", CultureInfo.CurrentCulture) + " results" : "") + ". Select a result to open it.",
                findRows.Count > 0 ? Theme.Ok : Theme.Warn);
        }

        private void FindOpen()
        {
            FindHit h = findList.Selected == null ? null : findList.Selected.Tag as FindHit;
            if (h == null || win == null) return;
            NavigateTo(h.Hive, h.Key);
            if (h.Value != null)
            {
                int i = regValues.Rows.FindIndex(delegate(FlatRow r) { return Equals(r.Tag, h.Value.Name); });
                if (i >= 0) regValues.SelectedIndex = i;
            }
        }

        // ---- compare a saved copy with now ---------------------------------------------------------------------------

        private readonly FlatList cmpList = new FlatList();
        private readonly FluentButton cmpBack = new FluentButton(), cmpPut = new FluentButton();
        private Label bkHead;
        private Action changesLayout;
        private volatile bool cmpStop;
        private List<RegDiff> diffs;
        private RegBackup cmpOf;

        private void BuildCompare(RemoteCard c2)
        {
            cmpList.Columns.Add(new FlatColumn("Change", 130, false));
            cmpList.Columns.Add(new FlatColumn("Where", 380, true));
            cmpList.Columns.Add(new FlatColumn("Then  →  now", 300, false));
            cmpList.EmptyText = "Comparing...";
            cmpList.Visible = false;
            cmpList.SelectionChanged += delegate { cmpPut.Enabled = SelectedDiff != null && SelectedDiff.CanPutBack; };
            cmpList.RowActivated += delegate { PutBackDiff(); };
            c2.Controls.Add(cmpList);
            cmpBack.Text = "Back to saved copies"; cmpBack.Visible = false;
            cmpBack.Click += delegate { cmpStop = true; CompareMode(false); };
            cmpPut.Text = "Put this back"; cmpPut.Visible = false; cmpPut.Primary = true;
            cmpPut.Click += delegate { PutBackDiff(); };
        }

        private RegDiff SelectedDiff { get { return cmpList.Selected == null ? null : cmpList.Selected.Tag as RegDiff; } }

        private void CompareMode(bool on)
        {
            cmpList.Visible = cmpBack.Visible = cmpPut.Visible = on;
            bkList.Visible = bkCompare.Visible = bkRestore.Visible = !on;
            if (!on) { bkHead.Text = "Saved copies of the registry"; diffs = null; cmpOf = null; ShowChanges(); }
            if (changesLayout != null) changesLayout();
        }

        private void CompareBackup()
        {
            RegBackup b = bkList.Selected == null ? null : bkList.Selected.Tag as RegBackup;
            if (b == null || win == null) return;
            cmpOf = b; diffs = null; cmpStop = false;
            CompareMode(true);
            bkHead.Text = "Since the copy of " + b.Time.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture);
            cmpList.EmptyText = "Comparing...";
            cmpList.SetRows(new List<FlatRow>(), null);
            cmpPut.Enabled = false;
            if (changesLayout != null) changesLayout();
            OfflineWindows w = win;
            Status("Comparing the saved copy with the registry now... (Esc stops)");
            Thread t = new Thread(delegate()
            {
                List<RegDiff> l = null; Exception err = null;
                try { l = RegCompare.Compare(w, b, delegate(int n) { OnUi(delegate { Status("Comparing... " + n.ToString("N0", CultureInfo.CurrentCulture) + " keys (Esc stops)"); }); }, delegate { return cmpStop || win != w; }); }
                catch (Exception ex) { err = ex; }
                OnUi(delegate
                {
                    if (cmpOf != b || win != w) return;
                    if (err != null) { Fail("Could not compare", err); cmpList.EmptyText = "Could not compare: " + err.Message; cmpList.Invalidate(); return; }
                    diffs = l;
                    ShowCompare();
                    Status(cmpStop ? "Comparison stopped; showing what was found." : l.Count == 0 ? "Nothing changed since this copy was saved."
                        : l.Count.ToString("N0", CultureInfo.CurrentCulture) + (l.Count >= RegCompare.MaxDiffs ? "+" : "") + " differences. Select one and choose Put this back to undo it.",
                        l.Count == 0 ? Theme.Ok : Theme.Sub);
                });
            });
            t.IsBackground = true; t.Start();
        }

        // Differences, grouped by hive, as rows.
        private void ShowCompare()
        {
            if (diffs == null) return;
            List<FlatRow> rows = new List<FlatRow>();
            HiveInfo cur = null;
            foreach (RegDiff d in diffs)
            {
                if (d.Hive != cur) { cur = d.Hive; rows.Add(new FlatRow(null, cur.Short, "", "") { Group = true }); }
                FlatRow r = new FlatRow(d, d.What, d.Hive.Short + (d.Path.Length > 0 ? "\\" + d.Path : "") + (d.Value != null ? " › " + (d.Value.Length == 0 ? "(Default)" : d.Value) : ""), d.Detail)
                { Icon = d.Kind == "added" ? "add" : d.Kind == "removed" ? "delete" : "edit" };
                if (d.Kind == "removed") r.Color(0, Theme.Bad);
                else if (d.Kind == "added") r.Color(0, Theme.Ok);
                rows.Add(r);
            }
            cmpList.EmptyText = "Nothing changed in these registry files since the copy was saved.";
            cmpList.Refresh(rows);
            cmpPut.Enabled = SelectedDiff != null && SelectedDiff.CanPutBack;
        }

        private void PutBackDiff()
        {
            RegDiff d = SelectedDiff;
            if (d == null || win == null || !d.CanPutBack) return;
            if (Do("put it back", delegate { RegCompare.PutBack(win, d); }))
            {
                Status("Put back: " + d.What.ToLowerInvariant() + " at " + d.Where + ". Undo it with Undo last change.", Theme.Ok);
                int i = cmpList.SelectedIndex;
                diffs.Remove(d);
                ShowCompare();
                if (i < cmpList.Rows.Count) cmpList.SelectedIndex = i;
                AfterUndo();
            }
        }

        // Screenshots.
        internal void PreviewCompare(RegBackup b, List<RegDiff> l)
        {
            ShowPage(PageChanges);
            cmpOf = b; CompareMode(true);
            bkHead.Text = "Since the copy of " + b.Time.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture);
            diffs = l; ShowCompare();
            if (changesLayout != null) changesLayout();
            cmpList.SelectedIndex = 1;
        }

        internal void PreviewFind(string q)
        {
            ShowPage(PageRegistry);
            regFind.Text = q;
            Find();
        }
    }
}
