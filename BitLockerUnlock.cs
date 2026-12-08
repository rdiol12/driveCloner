using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace DriveCloner
{
    // ------------------------------------------------------------------------------------
    //  BitLocker: finding locked drives and unlocking them with what the owner has - the 48-digit recovery key, the
    //  drive's password, or a startup key file (.BEK). Nothing here gets around the encryption: without one of those
    //  a locked drive stays locked.
    //
    //  Windows' own BitLocker WMI provider (Win32_EncryptableVolume) does the work. It is in every Windows that has
    //  BitLocker and in the rescue environment when the ISO was built with WinPE-SecureStartup (the in-app builder
    //  adds it). Its answers do not depend on the display language, unlike manage-bde's text, which is the fallback
    //  for a recovery key when the provider is missing.
    // ------------------------------------------------------------------------------------

    internal sealed class BdeVolume
    {
        public string DeviceId = "";          // \\?\Volume{guid}\ - also works for a volume with no drive letter
        public char Letter;                   // '\0' when it has none
        public bool Locked;
        public int DiskNumber = -1, PartNumber = -1;
        public long Size;
        public string Label = "";
        public List<string> RecoveryKeyIds = new List<string>();   // first 8 characters, as the blue recovery screen shows them
        public bool HasPassword, HasKeyFile, HasTpm;
        public bool JustUnlocked;

        public string Name
        {
            get
            {
                if (Letter != '\0') return Letter + ":" + (Label.Length > 0 ? "  " + Label : "");
                return PartNumber > 0 ? "Disk " + DiskNumber + ", partition " + PartNumber + " (no letter)" : "Volume without a letter";
            }
        }

        public string Where
        {
            get
            {
                StringBuilder sb = new StringBuilder();
                if (DiskNumber >= 0) sb.Append("Disk ").Append(DiskNumber);
                if (PartNumber > 0 && Letter != '\0') sb.Append(", partition ").Append(PartNumber);
                if (Size > 0) sb.Append(sb.Length > 0 ? "  -  " : "").Append(Util.Size(Size));
                return sb.ToString();
            }
        }

        public string KeyIdText { get { return RecoveryKeyIds.Count == 0 ? "" : string.Join(" or ", RecoveryKeyIds.ToArray()); } }
    }

    internal enum BdeMethod { RecoveryKey, Password, KeyFile }

    internal static partial class BitLocker
    {
        private const string Ns = @"root\CIMV2\Security\MicrosoftVolumeEncryption";

        // Screenshots / tests replace this with fake drives.
        public static Func<List<BdeVolume>> Provider = QueryVolumes;

        // True when the BitLocker WMI provider answers (it is what reads the lock state and unlocks with a password).
        public static bool WmiAvailable
        {
            get
            {
                try { using (ManagementObjectSearcher s = new ManagementObjectSearcher(Ns, "SELECT DeviceID FROM Win32_EncryptableVolume")) s.Get().Count.ToString(); return true; }
                catch (Exception) { return false; }
            }
        }

        public static bool CanUnlock { get { return Provider != QueryVolumes || WmiAvailable || Available; } }

        // Every BitLocker-encrypted volume (locked or not), with its place on the disks. Empty when none or unreadable.
        public static List<BdeVolume> Volumes()
        {
            try { return Provider() ?? new List<BdeVolume>(); } catch (Exception) { return new List<BdeVolume>(); }
        }

        public static List<BdeVolume> LockedVolumes()
        {
            List<BdeVolume> r = new List<BdeVolume>();
            foreach (BdeVolume v in Volumes()) if (v.Locked) r.Add(v);
            return r;
        }

        // The locked BitLocker volumes on one disk.
        public static List<BdeVolume> LockedOn(DiskInfo disk)
        {
            List<BdeVolume> r = new List<BdeVolume>();
            if (disk == null) return r;
            foreach (BdeVolume v in LockedVolumes())
            {
                if (v.DiskNumber == disk.Number) { r.Add(v); continue; }
                if (v.DiskNumber >= 0) continue;
                foreach (PartInfo p in disk.Parts)
                    if (p.Letter != '\0' && p.Letter == v.Letter) { r.Add(v); break; }
            }
            return r;
        }

        public static string Names(List<BdeVolume> vols)
        {
            List<string> n = new List<string>();
            foreach (BdeVolume v in vols) n.Add(v.Letter != '\0' ? v.Letter + ":" : "partition " + v.PartNumber);
            return string.Join(", ", n.ToArray());
        }

        private static string Trim(string volumePath) { return (volumePath ?? "").TrimEnd('\\').ToLowerInvariant(); }

        private static List<BdeVolume> QueryVolumes()
        {
            List<BdeVolume> list = new List<BdeVolume>();
            using (ManagementObjectSearcher s = new ManagementObjectSearcher(Ns, "SELECT * FROM Win32_EncryptableVolume"))
                foreach (ManagementObject mo in s.Get())
                {
                    BdeVolume v = new BdeVolume();
                    v.DeviceId = (mo["DeviceID"] as string) ?? "";
                    string dl = mo["DriveLetter"] as string;
                    if (!string.IsNullOrEmpty(dl)) v.Letter = char.ToUpperInvariant(dl[0]);
                    int conv = 0, prot = 0;
                    try { conv = Convert.ToInt32(mo["ConversionStatus"], CultureInfo.InvariantCulture); } catch (Exception) { }
                    try { prot = Convert.ToInt32(mo["ProtectionStatus"], CultureInfo.InvariantCulture); } catch (Exception) { }
                    uint lockStatus = 0;
                    try
                    {
                        ManagementBaseObject o = mo.InvokeMethod("GetLockStatus", null, null);
                        if (o != null && Convert.ToUInt32(o["ReturnValue"], CultureInfo.InvariantCulture) == 0)
                            lockStatus = Convert.ToUInt32(o["LockStatus"], CultureInfo.InvariantCulture);
                    }
                    catch (Exception) { }
                    v.Locked = lockStatus == 1;
                    // Not encrypted, not protected and not locked: an ordinary volume - leave it out.
                    // (A locked volume reports ConversionStatus / ProtectionStatus as unknown, so Locked keeps it in.)
                    if (!v.Locked && conv == 0 && prot == 0) continue;
                    ReadProtectors(mo, v);
                    list.Add(v);
                }
            PlaceOnDisks(list);
            return list;
        }

        // Which unlock methods the volume takes, and the recovery key ID(s) to look up the right key with.
        private static void ReadProtectors(ManagementObject mo, BdeVolume v)
        {
            try
            {
                ManagementBaseObject inP = mo.GetMethodParameters("GetKeyProtectors");
                inP["KeyProtectorType"] = 0u;
                ManagementBaseObject o = mo.InvokeMethod("GetKeyProtectors", inP, null);
                string[] ids = o == null ? null : o["VolumeKeyProtectorID"] as string[];
                if (ids == null) return;
                foreach (string id in ids)
                {
                    ManagementBaseObject tp = mo.GetMethodParameters("GetKeyProtectorType");
                    tp["VolumeKeyProtectorID"] = id;
                    ManagementBaseObject t = mo.InvokeMethod("GetKeyProtectorType", tp, null);
                    uint type = t == null ? 0 : Convert.ToUInt32(t["KeyProtectorType"], CultureInfo.InvariantCulture);
                    if (type == 3) v.RecoveryKeyIds.Add(id.Trim('{', '}').Substring(0, 8).ToUpperInvariant());
                    else if (type == 8) v.HasPassword = true;
                    else if (type == 2) v.HasKeyFile = true;
                    else if (type == 1 || type == 4 || type == 5 || type == 6) v.HasTpm = true;
                }
            }
            catch (Exception) { }
        }

        private static void PlaceOnDisks(List<BdeVolume> vols)
        {
            if (vols.Count == 0) return;
            List<DiskInfo> disks;
            try { disks = Inventory.List(); } catch (Exception) { return; }
            foreach (BdeVolume v in vols)
                foreach (DiskInfo d in disks)
                    foreach (PartInfo p in d.Parts)
                    {
                        bool same = (p.VolumePath != null && Trim(p.VolumePath) == Trim(v.DeviceId)) ||
                                    (v.Letter != '\0' && p.Letter == v.Letter);
                        if (!same) continue;
                        v.DiskNumber = d.Number; v.PartNumber = p.Number; v.Size = p.Size;
                        if (p.Label.Length > 0) v.Label = p.Label;
                    }
        }

        // Unlocks one volume. Throws IOException with a plain-language reason on failure. The secret is never logged.
        public static void Unlock(BdeVolume v, BdeMethod method, string secret)
        {
            if (method == BdeMethod.RecoveryKey)
            {
                string digits = Regex.Replace(secret ?? "", @"[^0-9]", "");
                if (digits.Length != 48) throw new IOException("A recovery key has 48 digits (8 groups of 6). This one has " + digits.Length + ".");
                StringBuilder groups = new StringBuilder();
                for (int i = 0; i < 48; i += 6)
                {
                    string g = digits.Substring(i, 6);
                    // Every real group is a multiple of 11 below 720896 - catches a mistyped digit before Windows counts a failed try.
                    int n = int.Parse(g, CultureInfo.InvariantCulture);
                    if (n % 11 != 0 || n >= 720896) throw new IOException("Group " + (i / 6 + 1) + " (" + g + ") is not valid - check that block of 6 digits again.");
                    groups.Append(i > 0 ? "-" : "").Append(g);
                }
                secret = groups.ToString();
            }
            else if (string.IsNullOrEmpty(secret)) throw new IOException(method == BdeMethod.Password ? "Type the drive's password." : "Pick the .BEK key file.");

            ManagementObject mo = Find(v);
            if (mo == null)
            {
                // No WMI provider: manage-bde can still take a recovery key (it needs the drive letter).
                if (method == BdeMethod.RecoveryKey && Available && v.Letter != '\0') { Unlock(null, v.Letter, secret); return; }
                throw new IOException("Windows' BitLocker support is not in this environment" +
                    (WinPeBuilder.IsWinPe() ? " - rebuild the rescue ISO with this version of DriveCloner (\"Build rescue ISO\" adds it)." : "."));
            }
            uint rc;
            using (mo)
            {
                if (method == BdeMethod.KeyFile)
                {
                    if (!File.Exists(secret)) throw new IOException("The key file " + secret + " does not exist.");
                    ManagementBaseObject gp = mo.GetMethodParameters("GetExternalKeyFromFile");
                    gp["PathWithFileName"] = secret;
                    ManagementBaseObject g = mo.InvokeMethod("GetExternalKeyFromFile", gp, null);
                    rc = Convert.ToUInt32(g["ReturnValue"], CultureInfo.InvariantCulture);
                    if (rc != 0) throw new IOException("That file is not a BitLocker key file for any drive (" + Hex(rc) + ").");
                    ManagementBaseObject up = mo.GetMethodParameters("UnlockWithExternalKey");
                    up["ExternalKey"] = g["ExternalKey"];
                    rc = Convert.ToUInt32(mo.InvokeMethod("UnlockWithExternalKey", up, null)["ReturnValue"], CultureInfo.InvariantCulture);
                }
                else
                {
                    string m = method == BdeMethod.RecoveryKey ? "UnlockWithNumericalPassword" : "UnlockWithPassphrase";
                    ManagementBaseObject p = mo.GetMethodParameters(m);
                    p[method == BdeMethod.RecoveryKey ? "NumericalPassword" : "Passphrase"] = secret;
                    rc = Convert.ToUInt32(mo.InvokeMethod(m, p, null)["ReturnValue"], CultureInfo.InvariantCulture);
                }
            }
            if (rc != 0) throw new IOException(Explain(rc, method));
            v.Locked = false; v.JustUnlocked = true;
        }

        private static ManagementObject Find(BdeVolume v)
        {
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(Ns, "SELECT * FROM Win32_EncryptableVolume"))
                    foreach (ManagementObject mo in s.Get())
                    {
                        if (Trim(mo["DeviceID"] as string) == Trim(v.DeviceId)) return mo;
                        mo.Dispose();
                    }
            }
            catch (Exception) { }
            return null;
        }

        private static string Hex(uint rc) { return "0x" + rc.ToString("X8", CultureInfo.InvariantCulture); }

        private static string Explain(uint rc, BdeMethod method)
        {
            switch (rc)
            {
                case 0x80310027:   // FVE_E_FAILED_AUTHENTICATION
                    return method == BdeMethod.RecoveryKey ? "That recovery key does not open this drive. Check that its Key ID matches the one shown here."
                         : method == BdeMethod.Password ? "Wrong password for this drive (passwords are case-sensitive)."
                         : "That key file belongs to a different drive.";
                case 0x80310033:   // FVE_E_PROTECTOR_NOT_FOUND
                    return "This drive has no " + (method == BdeMethod.Password ? "password" : method == BdeMethod.KeyFile ? "key file" : "recovery key") +
                           " set - try another way to unlock it.";
                case 0x80310008: return "This drive is not BitLocker-encrypted.";   // FVE_E_NOT_ACTIVATED
                default: return "Windows could not unlock the drive (" + Hex(rc) + "). Check what was typed and try again.";
            }
        }
    }

    // ---- the dialog --------------------------------------------------------------------------------------------

    // Lists the locked drives as cards; pick one, choose how to unlock it, type the key / password or pick the file.
    // The window stays open so several drives can be unlocked in a row.
    internal sealed class BitLockerUnlockForm : Form
    {
        private readonly List<BdeVolume> vols;
        private readonly VolumeList list;
        private readonly RadioButton rbKey = new FluentRadio(), rbPw = new FluentRadio(), rbFile = new FluentRadio();
        private readonly TextBox txt = new TextBox();
        private readonly Button btnBrowse = new FluentButton(), btnUnlock = new FluentButton(), btnShow = new FluentButton();
        private readonly Label lblHint = new Label(), lblResult = new Label(), lblField = new Label(), h1 = new Label();
        private readonly Font titleFont, headFont;
        public int UnlockedCount;
        public List<string> UnlockedNames = new List<string>();

        public BitLockerUnlockForm(List<BdeVolume> volumes, BdeVolume select)
        {
            vols = volumes;
            Text = "Unlock BitLocker drives";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(600, 592);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            titleFont = new Font(Font.FontFamily, Font.SizeInPoints + 5f, FontStyle.Bold);
            headFont = new Font(Font.FontFamily, Font.SizeInPoints + 1.5f, FontStyle.Bold);

            Label title = new Label(); title.Text = "Unlock BitLocker drives"; title.Font = titleFont; title.SetBounds(84, 18, 490, 30);
            Label sub = new Label();
            sub.Text = "A locked drive can't be read until it is unlocked with its recovery key, its password or its key file. " +
                       "It stays unlocked until this PC restarts. Nothing is saved or logged.";
            sub.ForeColor = Theme.Sub; sub.SetBounds(84, 48, 496, 36);

            RemoteCard drives = new RemoteCard(); drives.SetBounds(20, 96, 560, 228);
            h1.Font = headFont; h1.SetBounds(18, 12, 520, 24);
            Count();
            list = new VolumeList(vols); list.SetBounds(14, 42, 532, 176);
            list.SelectedChanged += delegate { ShowFor(list.Selected); };
            drives.Controls.AddRange(new Control[] { h1, list });

            RemoteCard how = new RemoteCard(); how.SetBounds(20, 338, 560, 196);
            Label h2 = new Label(); h2.Text = "Unlock with"; h2.Font = headFont; h2.SetBounds(18, 12, 300, 24);
            rbKey.Text = "Recovery key"; rbKey.SetBounds(18, 42, 130, 22); rbKey.Checked = true;
            rbPw.Text = "Password"; rbPw.SetBounds(156, 42, 110, 22);
            rbFile.Text = "Key file (.BEK)"; rbFile.SetBounds(274, 42, 150, 22);
            EventHandler mode = delegate(object o, EventArgs a) { if (((RadioButton)o).Checked) ModeChanged(); };
            rbKey.CheckedChanged += mode; rbPw.CheckedChanged += mode; rbFile.CheckedChanged += mode;
            lblField.SetBounds(18, 77, 110, 20);
            txt.SetBounds(130, 74, 312, 23);
            txt.TextChanged += delegate { lblResult.Text = ""; };
            btnShow.Text = "Show"; btnShow.SetBounds(450, 72, 92, 27);
            btnShow.Click += delegate { txt.UseSystemPasswordChar = !txt.UseSystemPasswordChar; btnShow.Text = txt.UseSystemPasswordChar ? "Show" : "Hide"; };
            btnBrowse.Text = "Browse..."; btnBrowse.SetBounds(450, 72, 92, 27);
            btnBrowse.Click += delegate { BrowseKeyFile(); };
            lblHint.ForeColor = Theme.Sub; lblHint.SetBounds(130, 104, 412, 50);
            lblResult.SetBounds(18, 158, 524, 30);
            how.Controls.AddRange(new Control[] { h2, rbKey, rbPw, rbFile, lblField, txt, btnShow, btnBrowse, lblHint, lblResult });

            ((FluentButton)btnUnlock).Primary = true; btnUnlock.Text = "Unlock"; btnUnlock.SetBounds(390, 548, 92, 30);
            btnUnlock.Click += delegate { DoUnlock(); };
            Button close = new FluentButton(); close.Text = "Close"; close.DialogResult = DialogResult.Cancel; close.SetBounds(490, 548, 90, 30);
            AcceptButton = btnUnlock; CancelButton = close;
            Controls.AddRange(new Control[] { title, sub, drives, how, btnUnlock, close });

            BdeVolume first = select;
            if (first == null) foreach (BdeVolume v in vols) if (v.Locked) { first = v; break; }
            if (first == null && vols.Count > 0) first = vols[0];
            list.Selected = first;
            ModeChanged();
            ShowFor(first);
            Theme.Apply(this);
            Ui.Fit(this);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { titleFont.Dispose(); headFont.Dispose(); }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float k = Ui.Factor();
            RectangleF r = new RectangleF(20 * k, 20 * k, 50 * k, 50 * k);
            Theme.FillRound(e.Graphics, Icons.Teal, r, 10 * k);
            LockGlyph.Draw(e.Graphics, RectangleF.Inflate(r, -11 * k, -11 * k), Color.White, true);
        }

        private void Count()
        {
            int locked = 0; foreach (BdeVolume v in vols) if (v.Locked) locked++;
            h1.Text = vols.Count == 0 ? "No BitLocker drives found" : locked == 0 ? "Every BitLocker drive is unlocked"
                    : locked == 1 ? "1 locked drive" : locked + " locked drives";
        }

        private BdeMethod Method { get { return rbPw.Checked ? BdeMethod.Password : rbFile.Checked ? BdeMethod.KeyFile : BdeMethod.RecoveryKey; } }

        private void ModeChanged()
        {
            BdeMethod m = Method;
            lblField.Text = m == BdeMethod.RecoveryKey ? "Recovery key" : m == BdeMethod.Password ? "Password" : "Key file";
            txt.Text = "";
            txt.UseSystemPasswordChar = m == BdeMethod.Password;
            txt.ReadOnly = false;
            btnShow.Text = "Show";
            btnShow.Visible = m == BdeMethod.Password;
            btnBrowse.Visible = m == BdeMethod.KeyFile;
            lblResult.Text = "";
            ShowFor(list.Selected);
            if (Visible) txt.Focus();
        }

        private void ShowFor(BdeVolume v)
        {
            BdeMethod m = Method;
            bool any = v != null && v.Locked;
            btnUnlock.Enabled = any;
            if (v == null)
            {
                lblHint.Text = WinPeBuilder.IsWinPe() && !BitLocker.CanUnlock
                    ? "This rescue USB was built without Windows' BitLocker support. Rebuild it with \"Build rescue ISO\" in this version."
                    : "When a drive is locked, it shows up above.";
                return;
            }
            if (!v.Locked) { lblHint.Text = v.Name + " is unlocked - its files can be read."; return; }
            if (m == BdeMethod.RecoveryKey)
                lblHint.Text = (v.KeyIdText.Length > 0 ? "Look for Key ID " + v.KeyIdText + ". " : "") +
                    "Personal PC: aka.ms/myrecoverykey (the Microsoft account). Work or school PC: ask IT. Also on a printout or USB stick saved when BitLocker was turned on.";
            else if (m == BdeMethod.Password)
                lblHint.Text = v.HasPassword ? "The password chosen when BitLocker was turned on for this drive (case-sensitive)."
                                             : "This drive has no password set - use its recovery key instead.";
            else
                lblHint.Text = "A .BEK file saved when BitLocker was turned on (often on a USB stick, file name = the key's ID). It may be hidden.";
        }

        private void BrowseKeyFile()
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "Pick the BitLocker key file";
                d.Filter = "BitLocker key files (*.bek)|*.bek|All files (*.*)|*.*";
                if (d.ShowDialog(this) == DialogResult.OK) txt.Text = d.FileName;
            }
        }

        private void DoUnlock()
        {
            BdeVolume v = list.Selected;
            if (v == null || !v.Locked) return;
            Cursor old = Cursor;
            Cursor = Cursors.WaitCursor;
            try
            {
                BitLocker.Unlock(v, Method, txt.Text);
                UnlockedCount++;
                UnlockedNames.Add(v.Letter != '\0' ? v.Letter + ":" : v.Name);
                txt.Text = "";   // before the result line: typing clears it
                lblResult.ForeColor = Theme.Ok;
                lblResult.Text = v.Name.Trim() + " is unlocked.";
                BdeVolume next = null;
                foreach (BdeVolume o in vols) if (o.Locked) { next = o; break; }
                if (next != null) list.Selected = next;
                list.Invalidate();
                Count();
                ShowFor(list.Selected);
            }
            catch (Exception ex)
            {
                lblResult.ForeColor = Theme.Bad;
                lblResult.Text = ex.Message;
            }
            finally { Cursor = old; }
        }

        // Shows the result line (used by the screenshot harness).
        public void PreviewResult(string text, bool ok) { lblResult.ForeColor = ok ? Theme.Ok : Theme.Bad; lblResult.Text = text; }
        public void PreviewText(string text) { txt.Text = text; }
    }

    // A lock drawn with GDI+ (WinPE has no icon fonts).
    internal static class LockGlyph
    {
        public static void Draw(Graphics g, RectangleF box, Color color, bool closed)
        {
            float u = box.Width / 24f;
            using (Pen p = new Pen(color, Math.Max(1.2f, 2f * u)))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                using (GraphicsPath body = Theme.Round(new RectangleF(box.X + 4 * u, box.Y + 10.5f * u, 16 * u, 11 * u), 2 * u)) g.DrawPath(p, body);
                if (closed) g.DrawArc(p, box.X + 7.5f * u, box.Y + 3 * u, 9 * u, 15 * u, 180, 180);
                else g.DrawArc(p, box.X + 13 * u, box.Y + 2 * u, 9 * u, 15 * u, 180, 180);
                g.DrawLine(p, box.X + 12 * u, box.Y + 15 * u, box.X + 12 * u, box.Y + 17.5f * u);
            }
        }
    }

    // The card rows of the dialog: a lock tile, the drive's name, where it is and its key ID, and its state.
    internal sealed class VolumeList : Control, IThemed
    {
        private readonly List<BdeVolume> vols;
        private BdeVolume selected;
        private int hover = -1, scroll;
        public event EventHandler SelectedChanged;

        public VolumeList(List<BdeVolume> volumes)
        {
            vols = volumes;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void ThemeChanged() { Invalidate(); }

        public BdeVolume Selected
        {
            get { return selected; }
            set { selected = value; Invalidate(); if (SelectedChanged != null) SelectedChanged(this, EventArgs.Empty); }
        }

        private int RowH { get { return Theme.S(58); } }

        private int At(Point p) { int i = (p.Y + scroll) / RowH; return i >= 0 && i < vols.Count ? i : -1; }

        protected override void OnMouseMove(MouseEventArgs e) { int h = At(e.Location); if (h != hover) { hover = h; Invalidate(); } base.OnMouseMove(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseClick(MouseEventArgs e) { int h = At(e.Location); if (h >= 0) Selected = vols[h]; base.OnMouseClick(e); }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            int max = Math.Max(0, vols.Count * RowH - Height);
            scroll = Math.Max(0, Math.Min(max, scroll - Math.Sign(e.Delta) * RowH));
            Invalidate(); base.OnMouseWheel(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.Clear(t.Card);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (vols.Count == 0)
            {
                Theme.Write(g, BitLocker.CanUnlock
                    ? "No drive on this PC is BitLocker-encrypted, or none is plugged in yet."
                    : "Windows' BitLocker support is not available here, so locked drives can't be listed or unlocked." +
                      (WinPeBuilder.IsWinPe() ? " Rebuild the rescue ISO with this version (\"Build rescue ISO\") to add it." : ""),
                    Font, t.Sub, new Rectangle(Theme.S(4), Theme.S(4), Width - Theme.S(8), Height - Theme.S(8)), true);
                return;
            }
            using (Font bold = new Font(Font, FontStyle.Bold))
                for (int i = 0; i < vols.Count; i++)
                {
                    BdeVolume v = vols[i];
                    Rectangle r = new Rectangle(0, i * RowH - scroll, Width - Theme.S(7), RowH - Theme.S(6));
                    if (r.Bottom < 0 || r.Top > Height) continue;
                    bool sel = v == selected;
                    Theme.Card(g, r, Theme.S(6), sel ? t.NavSel : hover == i ? t.CtlHover : t.Card, sel ? t.Accent : t.Line);
                    if (sel) Theme.FillRound(g, t.Accent, new RectangleF(r.X + Theme.S(2), r.Y + Theme.S(14), Theme.S(3), r.Height - Theme.S(28)), Theme.S(1.5f));
                    RectangleF tile = new RectangleF(r.X + Theme.S(12), r.Y + Theme.S(8), Theme.S(36), Theme.S(36));
                    Theme.FillRound(g, v.Locked ? Icons.Orange : Icons.Green, tile, Theme.S(8));
                    LockGlyph.Draw(g, RectangleF.Inflate(tile, -Theme.S(8), -Theme.S(8)), Color.White, v.Locked);
                    int tx = (int)tile.Right + Theme.S(12), tw = r.Right - tx - Theme.S(110);
                    Theme.Write(g, v.Name, bold, t.Text, new Rectangle(tx, r.Y + Theme.S(5), tw, Theme.S(20)), false);
                    string line2 = v.Where;
                    if (v.KeyIdText.Length > 0) line2 += (line2.Length > 0 ? "  -  " : "") + "Key ID " + v.KeyIdText;
                    Theme.Write(g, line2, Font, t.Sub, new Rectangle(tx, r.Y + Theme.S(26), tw, Theme.S(20)), false);
                    string state = v.Locked ? "Locked" : v.JustUnlocked ? "Unlocked now" : "Unlocked";
                    TextRenderer.DrawText(g, state, bold, new Rectangle(r.Right - Theme.S(112), r.Y, Theme.S(100), r.Height),
                        v.Locked ? t.Warn : t.Ok, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                }
            int full = vols.Count * RowH;
            if (full > Height)   // more rows than fit: a thin thumb on the right (the mouse wheel scrolls)
            {
                float th = Math.Max(Theme.S(16), Height * (float)Height / full), ty = (Height - th) * scroll / (float)(full - Height);
                Theme.FillRound(g, t.CtlBorder, new RectangleF(Width - Theme.S(3), ty, Theme.S(3), th), Theme.S(1.5f));
            }
        }
    }

    // Asked before a backup or copy reads a drive with a locked BitLocker partition on it.
    internal sealed class BitLockerGateForm : Form
    {
        public const DialogResult UnlockChoice = DialogResult.Yes, ContinueChoice = DialogResult.Ignore;

        public BitLockerGateForm(DiskInfo disk, List<BdeVolume> locked, bool needsFiles)
        {
            Text = "DriveCloner - BitLocker";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(520, 190);
            Font headFont = new Font(Font.FontFamily, Font.SizeInPoints + 2.5f, FontStyle.Bold);
            Disposed += delegate { headFont.Dispose(); };
            Label h = new Label(); h.Font = headFont; h.SetBounds(84, 18, 420, 28);
            h.Text = locked.Count == 1 ? "Drive " + BitLocker.Names(locked) + " is locked by BitLocker" : "Drives " + BitLocker.Names(locked) + " are locked by BitLocker";
            Label body = new Label(); body.SetBounds(84, 52, 420, 80);
            body.Text = needsFiles
                ? "This kind of backup reads files, and files on a locked drive can't be read. Unlock it first with its recovery key, " +
                  "password or key file. (If you are backing up a different partition of this disk, you can continue.)"
                : "You can go ahead without unlocking: an exact copy takes the encrypted data as it is, and the copy opens with the same " +
                  "key afterwards. Unlock it only if you also want to read its files here.";
            Button unlock = new FluentButton(); unlock.Text = "Unlock..."; ((FluentButton)unlock).Primary = true; unlock.DialogResult = UnlockChoice;
            Button cont = new FluentButton(); cont.Text = needsFiles ? "Continue anyway" : "Continue locked"; cont.DialogResult = ContinueChoice;
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel;
            cancel.SetBounds(418, 146, 90, 30);
            cont.SetBounds(278, 146, 132, 30); unlock.SetBounds(178, 146, 92, 30);
            AcceptButton = unlock; CancelButton = cancel;
            Controls.AddRange(new Control[] { h, body, unlock, cont, cancel });
            Theme.Apply(this);
            Ui.Fit(this);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float k = Ui.Factor();
            RectangleF r = new RectangleF(20 * k, 20 * k, 48 * k, 48 * k);
            Theme.FillRound(e.Graphics, Icons.Orange, r, 10 * k);
            LockGlyph.Draw(e.Graphics, RectangleF.Inflate(r, -11 * k, -11 * k), Color.White, true);
        }
    }

    internal sealed partial class MainForm
    {
        // Opens the unlock dialog. Returns how many drives were unlocked.
        private int ShowBitLockerUnlock(BdeVolume select)
        {
            List<BdeVolume> vols;
            Cursor old = Cursor; Cursor = Cursors.WaitCursor;
            try { vols = BitLocker.Volumes(); } finally { Cursor = old; }
            if (select != null)
                foreach (BdeVolume v in vols) if (v.DeviceId == select.DeviceId) { select = v; break; }
            using (BitLockerUnlockForm f = new BitLockerUnlockForm(vols, select))
            {
                f.ShowDialog(this);
                foreach (string n in f.UnlockedNames) AppendLog("BitLocker: " + n + " unlocked (until this PC restarts).");
                if (f.UnlockedCount > 0) RefreshDisks(true);
                return f.UnlockedCount;
            }
        }

        // At start-up: one log line per locked drive, read on a background thread (WMI can take a moment).
        private void NoteLockedDrives()
        {
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                List<BdeVolume> locked = BitLocker.LockedVolumes();
                if (locked.Count == 0) return;
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        foreach (BdeVolume v in locked)
                            AppendLog("BitLocker: " + v.Name.Trim() + (v.Where.Length > 0 ? " (" + v.Where + ")" : "") + " is LOCKED" +
                                      (v.KeyIdText.Length > 0 ? ", recovery key ID " + v.KeyIdText : "") + ". Unlock it on Tools > \"Unlock BitLocker drives\".");
                    });
                }
                catch (Exception) { }
            });
        }

        // Before a backup or copy reads a disk: if a partition on it is BitLocker-locked, offer to unlock it.
        // needsFiles = the job reads files (WIM capture, file copy), which can't work on a locked volume.
        // Returns false when the user cancelled (or a file-level job would fail).
        private bool BitLockerGate(DiskInfo disk, bool needsFiles)
        {
            List<BdeVolume> locked = BitLocker.LockedOn(disk);
            if (locked.Count == 0) return true;
            DialogResult r;
            using (BitLockerGateForm f = new BitLockerGateForm(disk, locked, needsFiles)) r = f.ShowDialog(this);
            if (r == BitLockerGateForm.ContinueChoice) return true;
            if (r != BitLockerGateForm.UnlockChoice) return false;
            ShowBitLockerUnlock(locked[0]);
            List<BdeVolume> still = BitLocker.LockedOn(disk);
            if (still.Count == 0) return true;
            return MessageBox.Show(this, "Drive " + BitLocker.Names(still) + " is still locked. " +
                                   (needsFiles ? "Its files can't be read. Go on anyway?" : "Copy it as it is (encrypted)?"), "DriveCloner - BitLocker",
                                   MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        }
    }
}
