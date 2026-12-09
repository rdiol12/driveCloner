using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // Live network status: which adapter carries the connection (wired or Wi-Fi), its address, and for Wi-Fi the
    // network name and signal. Read with .NET's NetworkInterface plus the native WLAN API, so it does not depend on the
    // language of netsh's output, and it degrades cleanly in WinPE (no wlanapi.dll / WlanSvc -> Wi-Fi shows as off).
    internal enum NetState { Wired, Wifi, NoAddress, Unplugged, WifiOff, NoAdapter }

    internal sealed class NetAdapter
    {
        public string Id = "", Name = "", Description = "", Ip = "", Ssid = "";
        public bool Wifi, Virtual, Up, Apipa, HasGateway;
        public long Speed;
        public int Signal = -1;   // 0-100, -1 unknown

        public int Level { get { return Signal < 0 ? 3 : Signal >= 67 ? 3 : Signal >= 34 ? 2 : 1; } }
        public bool Connected { get { return Up && Ip.Length > 0 && !Apipa; } }

        public string SpeedText
        {
            get
            {
                if (Speed <= 0 || Speed >= long.MaxValue / 2) return "";
                if (Speed >= 1000000000L) return (Speed / 1000000000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " Gbps";
                return (Speed / 1000000L).ToString(System.Globalization.CultureInfo.InvariantCulture) + " Mbps";
            }
        }

        public string SignalText
        {
            get { return Signal < 0 ? "" : Signal + "% (" + (Signal >= 67 ? "strong" : Signal >= 34 ? "fair" : "weak") + ")"; }
        }

        public string Icon { get { return Wifi ? "wifi" + (Connected ? Level : 0) : "ethernet"; } }
        public char Badge { get { return Connected ? '\0' : Up ? '!' : 'x'; } }

        public string Title { get { return Wifi ? (Ssid.Length > 0 ? "Wi-Fi - " + Ssid : "Wi-Fi") : (Virtual ? "Ethernet (virtual switch)" : "Ethernet"); } }

        public string StateText
        {
            get
            {
                if (Connected) return "Connected";
                if (Up) return Apipa ? "No IP address from the router yet" : "Connected, waiting for an IP address";
                return Wifi ? "Not connected" : "Cable unplugged";
            }
        }
    }

    internal sealed class NetSnapshot
    {
        public List<NetAdapter> Adapters = new List<NetAdapter>();
        public NetState State = NetState.NoAdapter;
        public NetAdapter Primary;
        public bool WlanService;   // false: the WLAN service / API is not available (typical in WinPE without grafted Wi-Fi)

        public string Title
        {
            get
            {
                switch (State)
                {
                    case NetState.Wired: return "Ethernet";
                    case NetState.Wifi: return Primary.Ssid.Length > 0 ? Primary.Ssid : "Wi-Fi";
                    case NetState.NoAddress: return "No IP address";
                    case NetState.Unplugged: return "Not connected";
                    case NetState.WifiOff: return "Wi-Fi not connected";
                    default: return "No network driver";
                }
            }
        }

        public string Detail
        {
            get
            {
                switch (State)
                {
                    case NetState.Wired: case NetState.Wifi: return Primary.Ip;
                    case NetState.NoAddress: return Primary.Wifi ? "Wi-Fi" : "cable is in";
                    case NetState.Unplugged: return "cable unplugged";
                    default: return "";
                }
            }
        }

        public string Explain
        {
            get
            {
                switch (State)
                {
                    case NetState.Wired: return "Connected by cable" + (Primary.SpeedText.Length > 0 ? " at " + Primary.SpeedText : "") + ".";
                    case NetState.Wifi: return "Connected by Wi-Fi" + (Primary.Signal >= 0 ? ", signal " + Primary.SignalText : "") + ".";
                    case NetState.NoAddress: return "The adapter is connected but the router has not given it an address. Check the router, or wait a few seconds.";
                    case NetState.Unplugged: return "A network card was found, but no cable is plugged in" + (HasWifi ? " and Wi-Fi is not connected." : ".");
                    case NetState.WifiOff: return WlanService ? "Wi-Fi is not connected. Use Connect to Wi-Fi." : "A Wi-Fi adapter was found, but the Wi-Fi service is not running here.";
                    default: return "No network adapter is working. Its driver is probably missing - use Load network drivers.";
                }
            }
        }

        public bool HasWifi { get { foreach (NetAdapter a in Adapters) if (a.Wifi) return true; return false; } }
        public string Icon { get { return Primary != null ? Primary.Icon : "ethernet"; } }
        public char Badge { get { return State == NetState.Wired || State == NetState.Wifi ? '\0' : State == NetState.NoAddress ? '!' : State == NetState.NoAdapter ? '!' : 'x'; } }

        public string Signature
        {
            get
            {
                StringBuilder sb = new StringBuilder(State.ToString());
                foreach (NetAdapter a in Adapters)
                    sb.Append('|').Append(a.Id).Append(a.Up).Append(a.Ip).Append(a.Ssid).Append(a.Signal / 5).Append(a.Speed);
                return sb.ToString();
            }
        }

        public static NetSnapshot Read()
        {
            NetSnapshot s = new NetSnapshot();
            try
            {
                foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    NetworkInterfaceType t = n.NetworkInterfaceType;
                    bool wifi = t == NetworkInterfaceType.Wireless80211;
                    bool wired = t == NetworkInterfaceType.Ethernet || t == NetworkInterfaceType.GigabitEthernet ||
                                 t == NetworkInterfaceType.FastEthernetT || t == NetworkInterfaceType.FastEthernetFx ||
                                 t == NetworkInterfaceType.Ethernet3Megabit;
                    if (!wifi && !wired) continue;
                    string desc = n.Description ?? "", name = n.Name ?? "";
                    string both = (desc + " " + name).ToLowerInvariant();
                    if (both.Contains("bluetooth") || both.Contains("wan miniport") || both.Contains("wi-fi direct") ||
                        both.Contains("kernel debug") || both.Contains("loopback") || both.Contains("teredo") || both.Contains("isatap"))
                        continue;
                    NetAdapter a = new NetAdapter();
                    a.Id = n.Id ?? ""; a.Name = name; a.Description = desc; a.Wifi = wifi;
                    a.Virtual = both.Contains("virtual") || both.Contains("hyper-v") || both.Contains("vmware") || both.Contains("vethernet") ||
                                both.Contains("tap-") || both.Contains("wintun") || both.Contains("wireguard") || both.Contains("npcap") || both.Contains("vpn");
                    a.Up = n.OperationalStatus == OperationalStatus.Up;
                    try { a.Speed = n.Speed; } catch (Exception) { }
                    try
                    {
                        IPInterfaceProperties ip = n.GetIPProperties();
                        foreach (GatewayIPAddressInformation gw in ip.GatewayAddresses)
                            if (gw.Address != null && gw.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                                !gw.Address.Equals(System.Net.IPAddress.Any)) a.HasGateway = true;
                        foreach (UnicastIPAddressInformation ua in ip.UnicastAddresses)
                        {
                            if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                            byte[] b = ua.Address.GetAddressBytes();
                            if (b[0] == 127) continue;
                            bool apipa = b[0] == 169 && b[1] == 254;
                            if (a.Ip.Length == 0 || (a.Apipa && !apipa)) { a.Ip = ua.Address.ToString(); a.Apipa = apipa; }
                        }
                    }
                    catch (Exception) { }
                    s.Adapters.Add(a);
                }
            }
            catch (Exception) { }
            s.WlanService = Wlan.Fill(s.Adapters);
            s.Adapters.Sort(delegate(NetAdapter x, NetAdapter y) { return Rank(x).CompareTo(Rank(y)); });

            NetAdapter wiredOk = null, wifiOk = null, virtOk = null, limited = null, wiredAny = null, wifiAny = null;
            foreach (NetAdapter a in s.Adapters)
            {
                if (a.Virtual) { if (a.Connected && a.HasGateway && virtOk == null) virtOk = a; continue; }
                if (a.Wifi) { if (wifiAny == null) wifiAny = a; } else if (wiredAny == null) wiredAny = a;
                if (a.Connected) { if (a.Wifi) { if (wifiOk == null) wifiOk = a; } else if (wiredOk == null) wiredOk = a; }
                else if (a.Up && limited == null) limited = a;
            }
            if (wiredOk != null) { s.State = NetState.Wired; s.Primary = wiredOk; }
            else if (wifiOk != null) { s.State = NetState.Wifi; s.Primary = wifiOk; }
            else if (virtOk != null) { s.State = NetState.Wired; s.Primary = virtOk; }
            else if (limited != null) { s.State = NetState.NoAddress; s.Primary = limited; }
            else if (wiredAny != null) { s.State = NetState.Unplugged; s.Primary = wiredAny; }
            else if (wifiAny != null) { s.State = NetState.WifiOff; s.Primary = wifiAny; }
            else { s.State = NetState.NoAdapter; s.Primary = null; }
            // Virtual switches are noise unless one of them carries the connection.
            s.Adapters.RemoveAll(delegate(NetAdapter a) { return a.Virtual && a != s.Primary; });
            return s;
        }

        private static int Rank(NetAdapter a) { return (a.Connected ? 0 : a.Up ? 2 : 4) + (a.Virtual ? 6 : 0) + (a.Wifi ? 1 : 0); }
    }

    // The native WLAN API (wlanapi.dll): current SSID and signal quality per Wi-Fi adapter.
    internal static class Wlan
    {
        [DllImport("wlanapi.dll")] private static extern int WlanOpenHandle(int version, IntPtr reserved, out int negotiated, out IntPtr handle);
        [DllImport("wlanapi.dll")] private static extern int WlanCloseHandle(IntPtr handle, IntPtr reserved);
        [DllImport("wlanapi.dll")] private static extern int WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);
        [DllImport("wlanapi.dll")] private static extern int WlanQueryInterface(IntPtr handle, ref Guid iface, int opCode, IntPtr reserved,
                                                                              out int size, out IntPtr data, IntPtr valueType);
        [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr memory);

        // Fills Ssid / Signal on the Wi-Fi adapters. Returns false when the WLAN service cannot be reached at all.
        public static bool Fill(List<NetAdapter> adapters)
        {
            IntPtr h = IntPtr.Zero, list = IntPtr.Zero;
            try
            {
                int ver;
                if (WlanOpenHandle(2, IntPtr.Zero, out ver, out h) != 0) return false;
                if (WlanEnumInterfaces(h, IntPtr.Zero, out list) != 0 || list == IntPtr.Zero) return true;
                int count = Marshal.ReadInt32(list, 0);
                const int itemSize = 16 + 512 + 4;   // GUID + WCHAR[256] description + state
                for (int i = 0; i < count && i < 16; i++)
                {
                    IntPtr item = new IntPtr(list.ToInt64() + 8 + (long)i * itemSize);
                    Guid g = (Guid)Marshal.PtrToStructure(item, typeof(Guid));
                    int state = Marshal.ReadInt32(item, 16 + 512);
                    if (state != 1) continue;   // wlan_interface_state_connected
                    int size; IntPtr data;
                    if (WlanQueryInterface(h, ref g, 7, IntPtr.Zero, out size, out data, IntPtr.Zero) != 0 || data == IntPtr.Zero) continue;
                    try
                    {
                        // WLAN_CONNECTION_ATTRIBUTES: state(4) mode(4) profile WCHAR[256](512) then WLAN_ASSOCIATION_ATTRIBUTES:
                        // ssidLen(4) ssid[32] bssType(4) bssid[6] pad(2) phyType(4) phyIndex(4) signalQuality(4)
                        if (size < 580) continue;
                        int ssidLen = Math.Max(0, Math.Min(32, Marshal.ReadInt32(data, 520)));
                        byte[] ssid = new byte[ssidLen];
                        Marshal.Copy(new IntPtr(data.ToInt64() + 524), ssid, 0, ssidLen);
                        int quality = Marshal.ReadInt32(data, 576);
                        foreach (NetAdapter a in adapters)
                        {
                            Guid id;
                            if (!a.Wifi || !Guid.TryParse(a.Id, out id) || id != g) continue;
                            a.Ssid = Encoding.UTF8.GetString(ssid);
                            a.Signal = Math.Max(0, Math.Min(100, quality));
                        }
                    }
                    finally { WlanFreeMemory(data); }
                }
                return true;
            }
            catch (Exception) { return false; }   // DllNotFoundException in a WinPE without the WLAN stack
            finally
            {
                try { if (list != IntPtr.Zero) WlanFreeMemory(list); if (h != IntPtr.Zero) WlanCloseHandle(h, IntPtr.Zero); } catch (Exception) { }
            }
        }
    }

    // Re-reads the status on a background thread every few seconds and at once when Windows reports a network change;
    // raises Changed on the UI thread only when something visible changed.
    internal static class NetMonitor
    {
        private static Control ui;
        private static System.Threading.Timer timer;
        private static int busy;
        private static NetSnapshot current = new NetSnapshot();
        private static string lastSignature = "";
        public static event EventHandler Changed;

        public static NetSnapshot Current { get { return current; } }

        public static void Start(Control uiControl)
        {
            if (timer != null) return;
            ui = uiControl;
            timer = new System.Threading.Timer(delegate { Poll(); }, null, 300, 4000);
            try
            {
                NetworkChange.NetworkAddressChanged += delegate { Refresh(); };
                NetworkChange.NetworkAvailabilityChanged += delegate { Refresh(); };
            }
            catch (Exception) { }
        }

        public static void Stop()
        {
            System.Threading.Timer t = timer; timer = null;
            if (t != null) t.Dispose();
        }

        public static void Refresh() { ThreadPool.QueueUserWorkItem(delegate { Poll(); }); }

        private static void Poll()
        {
            if (timer == null || Interlocked.Exchange(ref busy, 1) == 1) return;
            try
            {
                NetSnapshot s = NetSnapshot.Read();
                string sig = s.Signature;
                if (sig == lastSignature) return;
                Control c = ui;
                if (c == null || c.IsDisposed || !c.IsHandleCreated) return;   // try again on the next tick
                lastSignature = sig;
                c.BeginInvoke((MethodInvoker)delegate
                {
                    current = s;
                    EventHandler h = Changed;
                    if (h != null) h(null, EventArgs.Empty);
                });
            }
            catch (Exception) { }
            finally { Interlocked.Exchange(ref busy, 0); }
        }
    }

    // Shared painting of "icon + optional status badge" for the button, the pop-up panel and the Home card.
    internal static class NetPaint
    {
        public static void Icon(Graphics g, string icon, char badge, RectangleF box, Color color, Color back)
        {
            Palette t = Theme.Cur;
            Icons.Draw(g, icon, box, color, t.Track);
            if (badge != '\0') Icons.Badge(g, box, badge, badge == '!' ? (Theme.IsDark ? t.Warn : t.Warn) : t.Bad, back);
        }
    }

    // The pill at the top right of the window: icon, network name (or "Ethernet"), IP address. Click opens NetFlyout.
    internal sealed class NetButton : Control, IThemed
    {
        private bool hover;
        private Font bold;
        private readonly ToolTip tip = new ToolTip();
        public Action ConnectWifi, LoadDrivers;
        private NetFlyout flyout;
        private DateTime flyoutClosed = DateTime.MinValue;

        public NetButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            Cursor = Cursors.Hand;
            AccessibleRole = AccessibleRole.PushButton;
            NetMonitor.Changed += OnNetChanged;
            OnNetChanged(null, EventArgs.Empty);
        }

        private void OnNetChanged(object sender, EventArgs e)
        {
            NetSnapshot s = NetMonitor.Current;
            AccessibleName = "Network: " + s.Title + " " + s.Detail;
            try { tip.SetToolTip(this, s.Explain + "\r\nClick for details."); } catch (Exception) { }
            Invalidate();
        }

        public void ThemeChanged() { Invalidate(); }
        private Font Bold { get { if (bold == null) bold = new Font(Font, FontStyle.Bold); return bold; } }
        protected override void OnFontChanged(EventArgs e) { if (bold != null) { bold.Dispose(); bold = null; } base.OnFontChanged(e); }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { NetMonitor.Changed -= OnNetChanged; tip.Dispose(); if (bold != null) bold.Dispose(); }
            base.Dispose(disposing);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnClick(EventArgs e) { base.OnClick(e); Open(); }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) Open();
            base.OnKeyDown(e);
        }

        public void PerformOpen() { Open(); }

        private void Open()
        {
            // Clicking the button while the panel is open closes it (the panel deactivates first) - don't reopen at once.
            if (flyout != null || (DateTime.UtcNow - flyoutClosed).TotalMilliseconds < 250) return;
            NetMonitor.Refresh();
            flyout = new NetFlyout(ConnectWifi, LoadDrivers);
            flyout.FormClosed += delegate { flyout = null; flyoutClosed = DateTime.UtcNow; };
            Point p = PointToScreen(new Point(Width - flyout.Width, Height + Theme.S(6)));
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            p.X = Math.Max(wa.Left, Math.Min(p.X, wa.Right - flyout.Width));
            p.Y = Math.Max(wa.Top, Math.Min(p.Y, wa.Bottom - flyout.Height));
            flyout.Location = p;
            flyout.Show(FindForm());
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            NetSnapshot s = NetMonitor.Current;
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(Parent != null ? Parent.BackColor : t.Win)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color fill = hover ? t.CtlHover : t.Ctl;
            Theme.Card(g, new RectangleF(0, 0, Width, Height), Height / 2f, fill, t.CtlBorder);
            int ic = Theme.S(18);
            RectangleF box = new RectangleF(Theme.S(12), (Height - ic) / 2f, ic, ic);
            bool ok = s.State == NetState.Wired || s.State == NetState.Wifi;
            NetPaint.Icon(g, s.Icon, s.Badge, box, ok ? t.Text : t.Sub, fill);
            int x = (int)box.Right + Theme.S(9), right = Width - Theme.S(12);
            Size ts = TextRenderer.MeasureText(g, s.Title, Bold, new Size(1000, Height), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            string detail = s.Detail;
            int detailW = detail.Length == 0 ? 0 : TextRenderer.MeasureText(g, detail, Font, new Size(1000, Height), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width + Theme.S(8);
            int titleW = Math.Min(ts.Width + 2, Math.Max(Theme.S(40), right - x - detailW));
            Theme.Write(g, s.Title, Bold, t.Text, new Rectangle(x, 0, titleW, Height), false);
            if (detail.Length > 0 && right - (x + titleW + Theme.S(8)) > Theme.S(20))
                Theme.Write(g, detail, Font, t.Sub, new Rectangle(x + titleW + Theme.S(8), 0, right - (x + titleW + Theme.S(8)), Height), false);
            if (Focused && ShowFocusCues)
                using (GraphicsPath p = Theme.Round(new RectangleF(2.5f, 2.5f, Width - 5f, Height - 5f), Height / 2f))
                using (Pen pen = new Pen(t.Text) { DashStyle = DashStyle.Dot }) g.DrawPath(pen, p);
        }
    }

    // The panel under the network button: one card per adapter, then the actions. Closes when it loses focus.
    internal sealed class NetFlyout : Form
    {
        private readonly FluentButton btnWifi = new FluentButton(), btnDrivers = new FluentButton(), btnRefresh = new FluentButton();
        private Font bold, title;
        private const int W = 340, Pad = 14, CardH = 74, HeadH = 44, FootH = 74;

        public NetFlyout(Action connectWifi, Action loadDrivers)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            KeyPreview = true;
            Font = new Font(Theme.FontName, Ui.Pt(9f));
            bold = new Font(Font, FontStyle.Bold);
            title = new Font(Theme.FontName, Ui.Pt(11f), FontStyle.Bold);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);

            btnWifi.Text = "Connect to Wi-Fi...";
            btnDrivers.Text = "Load network drivers";
            btnRefresh.Text = "Refresh";
            btnWifi.Click += delegate { Close(); if (connectWifi != null) connectWifi(); };
            btnDrivers.Click += delegate { Close(); if (loadDrivers != null) loadDrivers(); };
            btnRefresh.Click += delegate { NetMonitor.Refresh(); };
            Controls.AddRange(new Control[] { btnWifi, btnDrivers, btnRefresh });

            NetMonitor.Changed += OnNetChanged;
            FormClosed += delegate { NetMonitor.Changed -= OnNetChanged; bold.Dispose(); title.Dispose(); };
            Deactivate += delegate { if (!IsDisposed) BeginInvoke((MethodInvoker)delegate { if (!IsDisposed) Close(); }); };
            KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); };
            Arrange();
            Theme.Apply(this);
            BackColor = Theme.Cur.Page;
            Theme.RoundCorners(this);
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ClassStyle |= 0x00020000; return cp; }   // CS_DROPSHADOW
        }

        private void OnNetChanged(object sender, EventArgs e) { Arrange(); Invalidate(); }

        private int Rows { get { return Math.Max(1, Math.Min(4, NetMonitor.Current.Adapters.Count)); } }

        private void Arrange()
        {
            int S14 = Theme.S(Pad), bh = Theme.S(30);
            // The most useful next step gets the accent colour: drivers when no adapter works at all, Wi-Fi otherwise.
            NetSnapshot now = NetMonitor.Current;
            btnDrivers.Primary = now.State == NetState.NoAdapter;
            btnWifi.Primary = !btnDrivers.Primary && now.State != NetState.Wired && now.State != NetState.Wifi;
            btnWifi.Invalidate(); btnDrivers.Invalidate();
            ClientSize = new Size(Theme.S(W), Theme.S(HeadH) + Rows * Theme.S(CardH) + Theme.S(42) + Theme.S(FootH));
            int y = ClientSize.Height - Theme.S(FootH) + Theme.S(2), w = ClientSize.Width - 2 * S14;
            btnWifi.SetBounds(S14, y, w, bh);
            int half = (w - Theme.S(8)) / 2;
            btnDrivers.SetBounds(S14, y + bh + Theme.S(8), w - half - Theme.S(8), bh);
            btnRefresh.SetBounds(S14 + w - half, y + bh + Theme.S(8), half, bh);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            NetSnapshot s = NetMonitor.Current;
            Graphics g = e.Graphics;
            g.Clear(t.Page);
            using (Pen pen = new Pen(t.CtlBorder)) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            int pad = Theme.S(Pad);
            Theme.Write(g, "Network", title, t.Text, new Rectangle(pad, Theme.S(8), Width - 2 * pad, Theme.S(28)), false);
            int y = Theme.S(HeadH), ch = Theme.S(CardH);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (s.Adapters.Count == 0)
            {
                RectangleF card = new RectangleF(pad, y, Width - 2 * pad, ch - Theme.S(8));
                Theme.Card(g, card, Theme.S(6), t.Card, t.Line);
                int ic0 = Theme.S(24);
                RectangleF box0 = new RectangleF(card.X + Theme.S(12), card.Y + Theme.S(12), ic0, ic0);
                NetPaint.Icon(g, "ethernet", '!', box0, t.Sub, t.Card);
                int tx0 = (int)box0.Right + Theme.S(12);
                Theme.Write(g, "No network adapter", bold, t.Text, new Rectangle(tx0, (int)card.Y + Theme.S(8), (int)card.Right - tx0 - 4, Theme.S(20)), false);
                Theme.Write(g, "Driver missing", bold, t.Warn, new Rectangle(tx0, (int)card.Y + Theme.S(28), (int)card.Right - tx0 - 4, Theme.S(20)), false);
            }
            for (int i = 0; i < s.Adapters.Count && i < 4; i++)
            {
                NetAdapter a = s.Adapters[i];
                RectangleF card = new RectangleF(pad, y + i * ch, Width - 2 * pad, ch - Theme.S(8));
                Theme.Card(g, card, Theme.S(6), t.Card, t.Line);
                int ic = Theme.S(24);
                RectangleF box = new RectangleF(card.X + Theme.S(12), card.Y + Theme.S(12), ic, ic);
                NetPaint.Icon(g, a.Icon, a.Badge, box, a.Connected ? t.Accent : t.Sub, t.Card);
                int tx = (int)box.Right + Theme.S(12), tw = (int)card.Right - tx - Theme.S(6), line = Theme.S(19);
                int ty = (int)card.Y + Theme.S(5);
                Theme.Write(g, a.Title, bold, t.Text, new Rectangle(tx, ty, tw, line), false);
                string st = a.StateText + (a.Up && a.Ip.Length > 0 ? "  -  " + a.Ip : "");
                Theme.Write(g, st, Font, a.Connected ? t.Ok : a.Up ? t.Warn : t.Bad, new Rectangle(tx, ty + line, tw, line), false);
                string extra = a.Wifi && a.Connected && a.Signal >= 0 ? "Signal " + a.SignalText : !a.Wifi && a.Up ? a.SpeedText : "";
                Theme.Write(g, (extra.Length > 0 ? extra + "  -  " : "") + a.Description, Font, t.Sub, new Rectangle(tx, ty + 2 * line, tw, line), false);
            }
            Rectangle note = new Rectangle(pad, y + Rows * ch - Theme.S(2), Width - 2 * pad, Theme.S(34));
            Theme.Write(g, s.Explain, Font, t.Sub, note, true);
        }
    }
}
