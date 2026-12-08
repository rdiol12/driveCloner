using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // A rounded card that keeps its own background (the theme would otherwise give child labels the window colour).
    internal sealed class RemoteCard : Panel, IThemed
    {
        public RemoteCard()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Cur.Card;   // what the check boxes and buttons inside paint behind themselves
        }

        public void ThemeChanged() { BackColor = Theme.Cur.Card; Invalidate(); }

        protected override void OnControlAdded(ControlEventArgs e)
        {
            base.OnControlAdded(e);
            Control c = e.Control;
            if (c is TextBoxBase || c is Button) return;
            c.BackColorChanged += delegate { if (c.BackColor != Theme.Cur.Card) c.BackColor = Theme.Cur.Card; };
            c.BackColor = Theme.Cur.Card;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(Parent != null ? Parent.BackColor : Theme.Cur.Win)) e.Graphics.FillRectangle(b, ClientRectangle);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.Card(e.Graphics, new RectangleF(0, 0, Width, Height), Theme.S(8), Theme.Cur.Card, Theme.Cur.Line);
        }
        protected override void OnPaint(PaintEventArgs e) { }
    }

    // One found rescue PC: an icon, its name and addresses, and buttons to open its screen or a command prompt.
    internal sealed class RescuePcRow : Control, IThemed
    {
        public readonly RescuePc Pc;
        public readonly Button Screen = new FluentButton(), Shell = new FluentButton(), Copy = new FluentButton();
        private Font bold;

        public RescuePcRow(RescuePc pc)
        {
            Pc = pc;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Screen.Text = "See screen"; Shell.Text = "Command line"; Copy.Text = "Copy IP";
            ((FluentButton)Screen).Primary = true;
            Screen.Enabled = pc.Vnc; Shell.Enabled = pc.Ssh;
            Controls.AddRange(new Control[] { Screen, Shell, Copy });
            BackColor = Theme.Cur.Card;
        }

        public void ThemeChanged() { BackColor = Theme.Cur.Card; Invalidate(); }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            int h = 30, y = (Height - h) / 2;
            Copy.SetBounds(Width - 72, y, 72, h);
            Shell.SetBounds(Copy.Left - 106, y, 100, h);
            Screen.SetBounds(Shell.Left - 92, y, 86, h);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(t.Card)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (bold == null) bold = new Font(Font, FontStyle.Bold);
            RectangleF tile = new RectangleF(0, (Height - 36) / 2f, 36, 36);
            Icons.Tile(g, "usb", Icons.Pink, tile, 6);
            int x = 48, right = Screen.Left - 8;
            Theme.Write(g, Pc.Name, bold, t.Text, new Rectangle(x, 6, right - x, 20), false);
            string where = Pc.Ip + (Pc.Ips.Count > 1 ? "  (+" + (Pc.Ips.Count - 1) + ")" : "") + (Pc.Model.Length > 0 ? "  -  " + Pc.Model : "");
            Theme.Write(g, where, Font, t.Sub, new Rectangle(x, 26, right - x, 18), false);
            string what = (Pc.Vnc ? "Screen ready" : "No screen server") + "  -  " + (Pc.Ssh ? "SSH ready" : "No SSH");
            Theme.Write(g, what, Font, Pc.Vnc || Pc.Ssh ? t.Ok : t.Warn, new Rectangle(x, 44, right - x, 18), false);
        }

        protected override void Dispose(bool disposing) { if (disposing && bold != null) bold.Dispose(); base.Dispose(disposing); }
    }

    // Boot USB > Remote access: what the rescue USB starts at boot, and the rescue PCs on this network to connect to.
    internal sealed class RemoteAccessForm : Form
    {
        private readonly CheckBox chkOn = new FluentCheck(), chkVnc = new FluentCheck(), chkSsh = new FluentCheck(), chkShow = new FluentCheck();
        private readonly TextBox txtName = new TextBox(), txtPw = new TextBox();
        private readonly Label lblTools = new Label(), lblFound = new Label(), lblTitle = new Label(), lblSub = new Label();
        private readonly Button btnSave = new FluentButton(), btnSearch = new FluentButton();
        private readonly Panel list = new Panel();
        private readonly Dictionary<string, RescuePc> found = new Dictionary<string, RescuePc>(StringComparer.OrdinalIgnoreCase);
        private readonly string folder;
        private volatile bool stopSearch;
        private Thread searcher;
        private Font titleFont, headFont;
        public static bool Preview { get; set; }   // screenshots: no network search, no downloads

        public RemoteAccessForm()
        {
            folder = RemoteAccess.AppFolder;
            Text = "Remote access";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(620, 668);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);

            titleFont = new Font(Font.FontFamily, Font.SizeInPoints + 5f, FontStyle.Bold);
            headFont = new Font(Font.FontFamily, Font.SizeInPoints + 1.5f, FontStyle.Bold);

            lblTitle.Text = "Remote access"; lblTitle.Font = titleFont; lblTitle.SetBounds(84, 18, 500, 30);
            lblSub.Text = "Reach a PC that runs the rescue USB from another computer - its screen, cmd and PowerShell - even when its own screen is broken.";
            lblSub.ForeColor = Theme.Sub; lblSub.SetBounds(84, 48, 516, 36);

            // ---- card 1: what the rescue USB does at boot ----
            RemoteCard set = new RemoteCard(); set.SetBounds(20, 96, 580, 276);
            Label h1 = new Label(); h1.Text = "On the rescue USB"; h1.Font = headFont; h1.SetBounds(18, 14, 300, 24);
            chkOn.Text = "Start remote access by itself when the rescue USB boots (no screen or keyboard needed)";
            chkOn.SetBounds(18, 44, 548, 22);
            chkVnc.Text = "See and control the screen (VNC, port 5900)"; chkVnc.SetBounds(42, 70, 520, 22);
            chkSsh.Text = "Command line: cmd and PowerShell (SSH, port 22, user \"administrator\")"; chkSsh.SetBounds(42, 94, 520, 22);
            Label ln = new Label(); ln.Text = "PC name"; ln.SetBounds(18, 133, 110, 20);
            txtName.SetBounds(132, 130, 200, 23); txtName.MaxLength = 15;
            Label lnh = new Label(); lnh.Text = "Shown in your router's list"; lnh.ForeColor = Theme.Sub; lnh.SetBounds(344, 133, 220, 20);
            Label lp = new Label(); lp.Text = "Password"; lp.SetBounds(18, 167, 110, 20);
            txtPw.SetBounds(132, 164, 200, 23); txtPw.UseSystemPasswordChar = true;
            chkShow.Text = "Show"; chkShow.SetBounds(344, 165, 80, 22);
            chkShow.CheckedChanged += delegate { txtPw.UseSystemPasswordChar = !chkShow.Checked; };
            Label hint = new Label();
            hint.Text = "The screen (VNC) uses only the first 8 characters. The password is saved on the USB stick, so use one just for this.";
            hint.ForeColor = Theme.Sub; hint.SetBounds(18, 196, 548, 34);
            lblTools.SetBounds(18, 232, 548, 36);
            set.Controls.AddRange(new Control[] { h1, chkOn, chkVnc, chkSsh, ln, txtName, lnh, lp, txtPw, chkShow, hint, lblTools });

            // ---- card 2: rescue PCs found on this network ----
            RemoteCard net = new RemoteCard(); net.SetBounds(20, 386, 580, 222);
            Label h2 = new Label(); h2.Text = "Rescue PCs on this network"; h2.Font = headFont; h2.SetBounds(18, 14, 360, 24);
            btnSearch.Text = "Search again"; btnSearch.SetBounds(452, 11, 110, 30);
            btnSearch.Click += delegate { lock (found) found.Clear(); RebuildList(); };
            lblFound.ForeColor = Theme.Sub; lblFound.SetBounds(18, 44, 548, 36);
            list.SetBounds(18, 82, 548, 130); list.AutoScroll = true;
            net.Controls.AddRange(new Control[] { h2, btnSearch, lblFound, list });

            btnSave.Text = "Save"; ((FluentButton)btnSave).Primary = true; btnSave.SetBounds(410, 624, 92, 30);
            btnSave.Click += delegate { SaveSettings(); };
            Button close = new FluentButton(); close.Text = "Close"; close.DialogResult = DialogResult.Cancel; close.SetBounds(510, 624, 90, 30);
            CancelButton = close;

            Controls.AddRange(new Control[] { lblTitle, lblSub, set, net, btnSave, close });

            RemoteSettings s = RemoteSettings.Load(folder);
            chkOn.Checked = s.Enabled; chkVnc.Checked = s.Vnc; chkSsh.Checked = s.Ssh;
            txtName.Text = s.Name; txtPw.Text = s.Password;
            chkOn.CheckedChanged += delegate { EnableParts(); };
            EnableParts();
            ShowToolsState(null);
            RebuildList();

            Shown += delegate { StartSearch(); };
            FormClosed += delegate { stopSearch = true; };
            Theme.Apply(this);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Icons.Tile(e.Graphics, "ethernet", Icons.Blue, new RectangleF(20, 20, 50, 50), 10);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { titleFont.Dispose(); headFont.Dispose(); }
            base.Dispose(disposing);
        }

        private void EnableParts()
        {
            bool on = chkOn.Checked;
            chkVnc.Enabled = on; chkSsh.Enabled = on; txtName.Enabled = on; txtPw.Enabled = on;
        }

        private void ShowToolsState(string message)
        {
            if (message != null) { lblTools.ForeColor = Theme.Sub; lblTools.Text = message; return; }
            bool vnc = RemoteAccess.HasVnc(folder), ssh = RemoteAccess.HasSsh(folder);
            if (vnc && ssh) { lblTools.ForeColor = Theme.Ok; lblTools.Text = "TightVNC " + RemoteAccess.TightVncVersion + " and OpenSSH are downloaded and ready."; }
            else
            {
                lblTools.ForeColor = Theme.Sub;
                lblTools.Text = (vnc ? "OpenSSH" : ssh ? "TightVNC" : "TightVNC and OpenSSH") +
                                " will be downloaded from the official sites when you press Save (free, a few MB) and put on the USB with the app.";
            }
        }

        private void SaveSettings()
        {
            RemoteSettings s = new RemoteSettings();
            s.Enabled = chkOn.Checked; s.Vnc = chkVnc.Checked; s.Ssh = chkSsh.Checked;
            s.Name = System.Text.RegularExpressions.Regex.Replace(txtName.Text.Trim(), "[^A-Za-z0-9-]", "");
            s.Password = txtPw.Text;
            if (s.Enabled)
            {
                if (!s.Vnc && !s.Ssh) { Bad("Tick the screen, the command line, or both."); return; }
                if (s.Password.Length < 4) { Bad("Pick a password of at least 4 characters - anyone on the network could connect otherwise."); return; }
                if (s.Password.IndexOf('"') >= 0) { Bad("The password cannot contain a double quote (\")."); return; }
                if (s.Name.Length == 0) s.Name = "RESCUE-PC";
            }
            txtName.Text = s.Name;
            try { s.Save(folder); }
            catch (Exception ex) { Bad("Could not save next to DriveCloner.exe (" + ex.Message.Split('\r')[0] + "). Run it from a folder you can write to."); return; }
            if (!s.Enabled || Preview) { ShowToolsState("Saved. " + (s.Enabled ? "Rebuild the rescue ISO to use it." : "Remote access is off for the next rescue ISO.")); return; }

            btnSave.Enabled = false;
            Thread t = new Thread(delegate()
            {
                string err = null;
                try { RemoteAccess.EnsureTools(folder, s, delegate(string line) { Ui(delegate { ShowToolsState(line); }); }); }
                catch (Exception ex) { err = ex.Message.Split('\r')[0]; }
                Ui(delegate
                {
                    btnSave.Enabled = true;
                    if (err != null) Bad("Saved, but a download failed: " + err + " - it is tried again when the rescue ISO is built.");
                    else { ShowToolsState(null); lblTools.Text = "Saved and ready. Build the rescue ISO (or run build-winpe.cmd) to put it on the USB."; }
                });
            });
            t.IsBackground = true; t.Start();
        }

        private void Bad(string text) { lblTools.ForeColor = Theme.Bad; lblTools.Text = text; }

        private void Ui(MethodInvoker m)
        {
            try { if (!IsDisposed && IsHandleCreated) BeginInvoke(m); } catch (Exception) { }
        }

        private void StartSearch()
        {
            if (Preview) return;
            searcher = new Thread(delegate()
            {
                try
                {
                    RemoteAccess.Search(delegate { return stopSearch; }, delegate(RescuePc pc)
                    {
                        bool isNew;
                        lock (found) { isNew = !found.ContainsKey(pc.Name + "|" + pc.Ip); found[pc.Name + "|" + pc.Ip] = pc; }
                        if (isNew) Ui(RebuildList);
                    });
                }
                catch (Exception ex) { Ui(delegate { lblFound.ForeColor = Theme.Bad; lblFound.Text = "Cannot search this network: " + ex.Message.Split('\r')[0]; }); }
            });
            searcher.IsBackground = true;
            searcher.Start();
        }

        // Screenshots / tests: show a PC as if it had answered.
        internal void AddFound(RescuePc pc) { lock (found) found[pc.Name + "|" + pc.Ip] = pc; RebuildList(); }

        private void RebuildList()
        {
            List<RescuePc> pcs;
            lock (found) pcs = new List<RescuePc>(found.Values);
            pcs.Sort(delegate(RescuePc a, RescuePc b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
            list.SuspendLayout();
            foreach (Control c in new List<Control>(AsList(list.Controls))) c.Dispose();
            list.Controls.Clear();
            int y = 0;
            foreach (RescuePc pc in pcs)
            {
                RescuePcRow row = new RescuePcRow(pc);
                row.Font = Font;
                row.SetBounds(0, y, list.ClientSize.Width - (pcs.Count > 2 ? SystemInformation.VerticalScrollBarWidth : 0), 66);
                RescuePc p = pc;
                row.Screen.Click += delegate { Report(RemoteAccess.OpenScreen(p.Ip, txtPw.Text)); };
                row.Shell.Click += delegate { Report(RemoteAccess.OpenCommandLine(p.Ip)); };
                row.Copy.Click += delegate { try { Clipboard.SetText(p.Ip); lblFound.ForeColor = Theme.Sub; lblFound.Text = "Copied " + p.Ip + "."; } catch (Exception) { } };
                list.Controls.Add(row);
                y += 72;
            }
            list.ResumeLayout();
            Theme.Apply(this);
            lblFound.ForeColor = Theme.Sub;
            lblFound.Text = pcs.Count == 0
                ? "Searching...  Start the other PC from the rescue USB with its network cable in - it answers about a minute after it boots."
                : pcs.Count + " found. The screen asks for the password; the command line logs in as \"" + RemoteAccess.SshUser + "\" (type powershell for PowerShell).";
        }

        private void Report(string problem)
        {
            if (problem == null) return;
            lblFound.ForeColor = Theme.Warn; lblFound.Text = problem;
            MessageBox.Show(this, problem, "Remote access", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private static IEnumerable<Control> AsList(Control.ControlCollection cc) { foreach (Control c in cc) yield return c; }
    }
}
