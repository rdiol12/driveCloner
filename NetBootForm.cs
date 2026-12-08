using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // Boot USB > "Network boot (PXE)": serve the rescue ISO to other PCs on this network, so they start it with no USB.
    internal sealed class NetBootForm : Form
    {
        private sealed class Adapter
        {
            public IPAddress Ip; public string Text;
            public override string ToString() { return Text; }
        }

        private readonly ComboBox cboNic = new FluentCombo();
        private readonly Label lblImage = new Label(), lblServer = new Label(), lblTitle = new Label(), lblSub = new Label(), lblHow = new Label();
        private readonly Button btnIso = new FluentButton(), btnStart = new FluentButton();
        private readonly ListView list = new ListView();
        private readonly TextBox log = new TextBox();
        private readonly FluentBar bar = new FluentBar();
        private NetBootServer server;
        private volatile bool cancel;
        private bool busy;
        private Font titleFont, headFont;
        public static bool Preview { get; set; }

        public NetBootForm()
        {
            Text = "Network boot";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(620, 700);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            titleFont = new Font(Font.FontFamily, Font.SizeInPoints + 5f, FontStyle.Bold);
            headFont = new Font(Font.FontFamily, Font.SizeInPoints + 1.5f, FontStyle.Bold);

            lblTitle.Text = "Network boot"; lblTitle.Font = titleFont; lblTitle.SetBounds(84, 18, 500, 30);
            lblSub.Text = "Start other PCs on this network from the rescue USB's image, with no USB stick: in their boot menu pick network (PXE) boot.";
            lblSub.ForeColor = Theme.Sub; lblSub.SetBounds(84, 48, 516, 36);

            // ---- card 1: the image ----
            RemoteCard img = new RemoteCard(); img.SetBounds(20, 96, 580, 104);
            Label h1 = new Label(); h1.Text = "Rescue image"; h1.Font = headFont; h1.SetBounds(18, 14, 300, 24);
            lblImage.SetBounds(18, 42, 420, 52);
            btnIso.Text = "Choose ISO..."; btnIso.SetBounds(446, 44, 116, 30);
            btnIso.Click += delegate { ChooseIso(); };
            img.Controls.AddRange(new Control[] { h1, lblImage, btnIso });

            // ---- card 2: the server ----
            RemoteCard srv = new RemoteCard(); srv.SetBounds(20, 214, 580, 150);
            Label h2 = new Label(); h2.Text = "Server on this PC"; h2.Font = headFont; h2.SetBounds(18, 14, 300, 24);
            Label ln = new Label(); ln.Text = "Network"; ln.SetBounds(18, 49, 80, 20);
            cboNic.DropDownStyle = ComboBoxStyle.DropDownList; cboNic.SetBounds(100, 46, 338, 24);
            btnStart.Text = "Start"; ((FluentButton)btnStart).Primary = true; btnStart.SetBounds(446, 44, 116, 30);
            btnStart.Click += delegate { if (server != null) StopServer(); else StartServer(); };
            bar.SetBounds(18, 80, 544, 6); bar.Visible = false;
            lblServer.SetBounds(18, 88, 544, 20);
            lblHow.ForeColor = Theme.Sub; lblHow.SetBounds(18, 108, 544, 36);
            lblHow.Text = "Your router keeps giving out addresses: this PC only answers PCs that ask to network boot. Secure Boot can stay on. Keep this window open while they start.";
            srv.Controls.AddRange(new Control[] { h2, ln, cboNic, btnStart, bar, lblServer, lblHow });

            // ---- card 3: PCs ----
            RemoteCard pcs = new RemoteCard(); pcs.SetBounds(20, 378, 580, 266);
            Label h3 = new Label(); h3.Text = "PCs starting from this one"; h3.Font = headFont; h3.SetBounds(18, 14, 360, 24);
            list.View = View.Details; list.FullRowSelect = true; list.HeaderStyle = ColumnHeaderStyle.Nonclickable; list.BorderStyle = BorderStyle.None;
            list.Columns.Add("PC (network card)", 140); list.Columns.Add("Type", 100); list.Columns.Add("Address", 100); list.Columns.Add("What it is doing", 200);
            list.SetBounds(18, 44, 544, 120);
            log.Multiline = true; log.ReadOnly = true; log.ScrollBars = ScrollBars.Vertical; log.BorderStyle = BorderStyle.None;
            log.Font = new Font(FontFamily.GenericMonospace, Font.SizeInPoints - 0.5f);
            log.SetBounds(18, 172, 544, 84);
            pcs.Controls.AddRange(new Control[] { h3, list, log });

            Button close = new FluentButton(); close.Text = "Close"; close.DialogResult = DialogResult.Cancel; close.SetBounds(510, 656, 90, 30);
            CancelButton = close;
            Controls.AddRange(new Control[] { lblTitle, lblSub, img, srv, pcs, close });

            FillAdapters();
            ShowImage();
            ShowServer(null);
            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (busy) { cancel = true; e.Cancel = true; return; }
                if (server != null)
                {
                    if (MessageBox.Show(this, "Stop network boot? PCs that are still loading the image will fail.", "Network boot",
                                        MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) { e.Cancel = true; return; }
                    StopServer();
                }
            };
            Theme.Apply(this);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            ToolIcons.Tile(e.Graphics, "netboot", Icons.Blue, new RectangleF(20, 20, 50, 50));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { titleFont.Dispose(); headFont.Dispose(); if (server != null) server.Dispose(); }
            base.Dispose(disposing);
        }

        private void FillAdapters()
        {
            cboNic.Items.Clear();
            try
            {
                foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (UnicastIPAddressInformation u in n.GetIPProperties().UnicastAddresses)
                    {
                        if (u.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        byte[] a = u.Address.GetAddressBytes();
                        if (a[0] == 127 || (a[0] == 169 && a[1] == 254)) continue;
                        Adapter ad = new Adapter(); ad.Ip = u.Address;
                        ad.Text = u.Address + "  -  " + n.Name + (n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? "  (Wi-Fi)" : "");
                        // Wired first: most PCs can only network boot over a cable.
                        if (n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) cboNic.Items.Add(ad); else cboNic.Items.Insert(0, ad);
                    }
                }
            }
            catch (Exception) { }
            if (cboNic.Items.Count > 0) cboNic.SelectedIndex = 0;
        }

        // Screenshots.
        internal void Fake(string nic, string image, string status, string[][] rows, string logText)
        {
            Adapter ad = new Adapter(); ad.Ip = IPAddress.Loopback; ad.Text = nic;
            cboNic.Items.Clear(); cboNic.Items.Add(ad); cboNic.SelectedIndex = 0;
            lblImage.ForeColor = Theme.Ok; lblImage.Text = image;
            lblServer.ForeColor = Theme.Ok; lblServer.Text = status;
            btnStart.Text = "Stop"; cboNic.Enabled = btnIso.Enabled = false;
            foreach (string[] r in rows) list.Items.Add(new ListViewItem(r));
            log.Text = logText;
        }

        private void ShowImage()
        {
            string[] p = NetBoot.PreparedImage();
            if (p == null)
            {
                lblImage.ForeColor = Theme.Sub;
                lblImage.Text = "Pick the rescue ISO to serve: the one \"Build rescue ISO...\" made, or a Win10XPE build. Its boot files are copied to this PC (about 600 MB).";
                return;
            }
            bool changed = false;
            try { FileInfo fi = new FileInfo(p[0]); changed = fi.Exists && fi.Length.ToString() != p[1]; } catch (Exception) { }
            lblImage.ForeColor = changed ? Theme.Warn : Theme.Ok;
            lblImage.Text = Path.GetFileName(p[0]) + "  -  " + (p[3] == "arm64" ? "ARM64" : "64-bit") + ", built " + p[2] + "\r\n" +
                            (changed ? "The ISO has changed since it was copied - choose it again to serve the new one." : Path.GetDirectoryName(p[0]));
        }

        private void ShowServer(string text)
        {
            if (text != null) { lblServer.ForeColor = Theme.Sub; lblServer.Text = text; return; }
            if (WinPeBuilder.IsWinPe())
            {
                lblServer.ForeColor = Theme.Warn;
                lblServer.Text = "Run this on a normal Windows PC on the same network (it serves the ISO from there).";
                btnStart.Enabled = btnIso.Enabled = false;
                return;
            }
            lblServer.ForeColor = Theme.Sub;
            lblServer.Text = cboNic.Items.Count == 0 ? "This PC has no network connection." : "Not running.";
        }

        private void Busy(bool on)
        {
            busy = on;
            btnIso.Enabled = btnStart.Enabled = cboNic.Enabled = !on;
            bar.Visible = on; bar.Style = ProgressBarStyle.Marquee;
        }

        private void ChooseIso()
        {
            if (Preview) return;
            string iso;
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Filter = "Rescue ISO (*.iso)|*.iso";
                d.Title = "Choose the rescue ISO to serve";
                if (d.ShowDialog(this) != DialogResult.OK) return;
                iso = d.FileName;
            }
            Work(delegate(Action<string> status)
            {
                NetBoot.PrepareImage(iso, status, delegate { return cancel; });
                return "Ready. Press Start.";
            });
        }

        private void Work(Func<Action<string>, string> job)
        {
            cancel = false; Busy(true);
            Thread t = new Thread(delegate()
            {
                string msg = null, err = null;
                try { msg = job(delegate(string s) { Ui(delegate { ShowServer(s); }); }); }
                catch (OperationCanceledException) { err = "Stopped."; }
                catch (Exception ex) { err = ex.Message.Split('\r')[0]; }
                Ui(delegate
                {
                    Busy(false); ShowImage();
                    lblServer.ForeColor = err != null ? Theme.Bad : Theme.Ok;
                    lblServer.Text = err ?? msg;
                });
            });
            t.IsBackground = true; t.Start();
        }

        private void StartServer()
        {
            if (Preview) return;
            Adapter ad = cboNic.SelectedItem as Adapter;
            if (ad == null) { lblServer.ForeColor = Theme.Bad; lblServer.Text = "Connect this PC to the network (a cable is best) first."; return; }
            string[] img = NetBoot.PreparedImage();
            if (img == null) { lblServer.ForeColor = Theme.Bad; lblServer.Text = "Choose the rescue ISO first."; return; }
            cancel = false; Busy(true);
            Thread t = new Thread(delegate()
            {
                string err = null;
                NetBootServer s = null;
                try
                {
                    NetBoot.EnsureLoaders(delegate(string x) { Ui(delegate { ShowServer(x); }); }, delegate { return cancel; });
                    NetBoot.OpenFirewall(Application.ExecutablePath);
                    s = new NetBootServer(ad.Ip);
                    s.ImageArch = img[3];
                    s.Log = delegate(string line) { Ui(delegate { log.AppendText(line + "\r\n"); }); };
                    s.Changed = delegate(NetClient c) { Ui(delegate { ShowClient(c); }); };
                    s.Start();
                }
                catch (OperationCanceledException) { err = "Stopped."; }
                catch (Exception ex) { err = ex.Message.Split('\r')[0]; }
                Ui(delegate
                {
                    Busy(false);
                    if (err != null)
                    {
                        NetBoot.CloseFirewall();
                        lblServer.ForeColor = Theme.Bad; lblServer.Text = err;
                        return;
                    }
                    server = s;
                    btnStart.Text = "Stop"; cboNic.Enabled = btnIso.Enabled = false;
                    lblServer.ForeColor = Theme.Ok;
                    lblServer.Text = "Running on " + s.Ip + (s.HttpPort != 80 ? " (HTTP port " + s.HttpPort + ")" : "") + ". Start the other PC and pick network boot.";
                    log.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  Network boot is on (" + s.Ip + ").\r\n");
                });
            });
            t.IsBackground = true; t.Start();
        }

        private void StopServer()
        {
            if (server != null) { server.Dispose(); server = null; }
            NetBoot.CloseFirewall();
            btnStart.Text = "Start"; cboNic.Enabled = btnIso.Enabled = true;
            ShowServer(null);
            log.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  Network boot is off.\r\n");
        }

        private void ShowClient(NetClient c)
        {
            ListViewItem it = null;
            foreach (ListViewItem x in list.Items) if ((string)x.Tag == c.Mac) it = x;
            string doing = c.Stage + (c.Percent >= 0 && c.Percent < 100 ? " " + c.Percent + "%" : "");
            if (it == null)
            {
                it = new ListViewItem(new string[] { c.Mac, c.Arch, c.Ip, doing });
                it.Tag = c.Mac;
                list.Items.Add(it);
            }
            else { it.SubItems[1].Text = c.Arch; it.SubItems[2].Text = c.Ip; it.SubItems[3].Text = doing; }
            it.ForeColor = c.Stage.StartsWith("Can't") ? Theme.Bad : c.Percent == 100 ? Theme.Ok : Theme.Text;
        }

        private void Ui(MethodInvoker m)
        {
            try { if (!IsDisposed && IsHandleCreated) BeginInvoke(m); } catch (Exception) { }
        }
    }
}
