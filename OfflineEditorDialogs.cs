// Dialogs of the offline registry & policy window: edit a registry value, name a key, and a policy setting
// (the gpedit dialog: Not configured / Enabled / Disabled, its options, and Microsoft's help text).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;

namespace DriveCloner
{
    internal abstract class EditorDialog : Form
    {
        protected Font HeadFont;
        protected readonly Panel Foot = new Panel();
        protected readonly FluentButton Ok = new FluentButton(), Cancel = new FluentButton();
        protected readonly Label Error = new Label();

        protected EditorDialog(string title, int w, int h)
        {
            Text = title;
            Font = new Font(Theme.FontName, Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(w, h);
            HeadFont = Theme.Semibold(Font, Font.SizeInPoints + 3f);
            Foot.SetBounds(0, h - 60, w, 60);
            Ok.Text = "OK"; Ok.Primary = true; Ok.SetBounds(w - 220, 14, 96, 32);
            Cancel.Text = "Cancel"; Cancel.DialogResult = DialogResult.Cancel; Cancel.SetBounds(w - 116, 14, 96, 32);
            Error.ForeColor = Theme.Bad; Error.SetBounds(20, 14, w - 250, 34);
            Foot.Controls.AddRange(new Control[] { Error, Ok, Cancel });
            Controls.Add(Foot);
            AcceptButton = Ok; CancelButton = Cancel;
            Ok.Click += delegate
            {
                string err = Validate0();
                if (err == null) { DialogResult = DialogResult.OK; return; }
                Error.Text = err;
            };
        }

        protected abstract string Validate0();

        protected void Finish()
        {
            Ui.Fit(this);
            Foot.BackColor = Theme.IsDark ? Theme.Cur.Win : Theme.Cur.Page;
            foreach (Control c in Foot.Controls) if (c is Label) c.BackColor = Foot.BackColor;
            Error.ForeColor = Theme.Bad;
        }

        protected Label Head(string text, int x, int y, int w)
        {
            Label l = new Label { Text = text, Font = HeadFont, AutoSize = false };
            l.SetBounds(x, y, w, 30);
            Controls.Add(l);
            return l;
        }

        protected Label Small(string text, int x, int y, int w, int h, bool sub)
        {
            Label l = new Label { Text = text, AutoSize = false };
            if (sub) l.ForeColor = Theme.Sub;
            l.SetBounds(x, y, w, h);
            Controls.Add(l);
            return l;
        }

        protected override void Dispose(bool disposing) { if (disposing && HeadFont != null) HeadFont.Dispose(); base.Dispose(disposing); }
    }

    internal sealed class NameDialog : EditorDialog
    {
        private readonly TextBox box = new TextBox();
        public string Value { get { return box.Text.Trim(); } }

        public NameDialog(string title, string heading, string label, string initial) : base(title, 460, 210)
        {
            Head(heading, 20, 16, 420);
            Small(label, 20, 56, 420, 20, true);
            box.Text = initial ?? ""; box.SetBounds(20, 80, 420, 26);
            Controls.Add(box);
            Shown += delegate { box.Focus(); box.SelectAll(); };
            Finish();
        }

        protected override string Validate0()
        {
            if (Value.Length == 0) return "Type a name.";
            if (Value.IndexOf('\\') >= 0) return "A key name can't contain \\.";
            return null;
        }
    }

    internal sealed class ValueDialog : EditorDialog
    {
        private readonly TextBox name = new TextBox(), data = new TextBox();
        private readonly ComboBox type = new FluentCombo();
        private readonly RadioButton hex = new FluentRadio(), dec = new FluentRadio();
        private readonly Label dataLabel;
        private static readonly int[] Types = { RegVal.SZ, RegVal.EXPAND_SZ, RegVal.MULTI_SZ, RegVal.DWORD, RegVal.QWORD, RegVal.BINARY };
        private static readonly string[] TypeNames = { "String (REG_SZ)", "Expandable string (REG_EXPAND_SZ)", "Multi-string (REG_MULTI_SZ)",
                                                       "Number, 32-bit (REG_DWORD)", "Number, 64-bit (REG_QWORD)", "Binary (REG_BINARY)" };
        private int shownType;
        public RegVal Result;

        public ValueDialog(RegVal v, bool isNew, string where) : base(isNew ? "New value" : "Edit value", 560, Tall(v, isNew) ? 430 : 290)
        {
            Head(isNew ? "New value" : "Edit " + (v.Name.Length == 0 ? "(Default)" : v.Name), 20, 16, 520);
            Small(where, 20, 48, 520, 20, true);
            Small("Name", 20, 80, 200, 20, false);
            name.Text = v.Name; name.SetBounds(20, 102, 300, 26); name.ReadOnly = !isNew;
            Small("Type", 336, 80, 200, 20, false);
            type.DropDownStyle = ComboBoxStyle.DropDownList; type.SetBounds(336, 102, 204, 26);
            foreach (string s in TypeNames) type.Items.Add(s);
            int ti = Array.IndexOf(Types, v.Type);
            if (ti < 0) { type.Items.Add(RegVal.TypeName(v.Type)); ti = type.Items.Count - 1; }
            type.SelectedIndex = ti;
            type.Enabled = isNew;
            dataLabel = Small("Value data", 20, 140, 300, 20, false);
            hex.Text = "Hexadecimal"; hex.SetBounds(336, 138, 110, 22);
            dec.Text = "Decimal"; dec.SetBounds(450, 138, 90, 22); dec.Checked = true;
            data.SetBounds(20, 164, 520, 190);
            data.Font = new Font(FontFamily.GenericMonospace, Font.SizeInPoints);
            Controls.AddRange(new Control[] { name, type, hex, dec, data });
            shownType = v.Type;
            Fill(v);
            type.SelectedIndexChanged += delegate { int t = TypeAt(); if (t != shownType) { shownType = t; Fill(new RegVal { Name = name.Text, Type = t }); } };
            hex.CheckedChanged += delegate { if (hex.Checked) Rebase(true); };
            dec.CheckedChanged += delegate { if (dec.Checked) Rebase(false); };
            Shown += delegate { (isNew ? (Control)name : data).Focus(); if (!isNew) data.SelectAll(); };
            Finish();
        }

        private static bool Tall(RegVal v, bool isNew) { return isNew || !(v.IsText || v.Type == RegVal.DWORD || v.Type == RegVal.QWORD); }

        private int TypeAt() { return type.SelectedIndex >= 0 && type.SelectedIndex < Types.Length ? Types[type.SelectedIndex] : shownType; }
        private bool Number { get { return shownType == RegVal.DWORD || shownType == RegVal.QWORD; } }

        private void Fill(RegVal v)
        {
            bool multi = v.Type == RegVal.MULTI_SZ || (!v.IsText && !Number);
            data.Multiline = multi; data.ScrollBars = multi ? ScrollBars.Vertical : ScrollBars.None; data.AcceptsReturn = multi;
            data.Height = multi ? 190 : 26;
            hex.Visible = dec.Visible = Number;
            dataLabel.Text = v.Type == RegVal.MULTI_SZ ? "Value data (one entry per line)" : !v.IsText && !Number ? "Value data (hex bytes)" : "Value data";
            if (v.IsText) data.Text = v.AsString() ?? "";
            else if (v.Type == RegVal.MULTI_SZ) data.Text = string.Join("\r\n", v.AsMulti() ?? new string[0]);
            else if (v.AsDword() != null) data.Text = dec.Checked ? v.AsDword().Value.ToString(CultureInfo.InvariantCulture) : v.AsDword().Value.ToString("x", CultureInfo.InvariantCulture);
            else if (v.AsQword() != null) data.Text = dec.Checked ? v.AsQword().Value.ToString(CultureInfo.InvariantCulture) : v.AsQword().Value.ToString("x", CultureInfo.InvariantCulture);
            else if (Number) data.Text = "0";
            else data.Text = Hex(v.Data);
        }

        private static string Hex(byte[] b)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < b.Length; i++)
            {
                if (i > 0) sb.Append(i % 16 == 0 ? "\r\n" : " ");
                sb.Append(b[i].ToString("x2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        private void Rebase(bool toHex)
        {
            ulong n;
            bool ok = toHex ? ulong.TryParse(data.Text.Trim(), out n)
                            : ulong.TryParse(data.Text.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out n);
            if (ok) data.Text = toHex ? n.ToString("x", CultureInfo.InvariantCulture) : n.ToString(CultureInfo.InvariantCulture);
        }

        protected override string Validate0()
        {
            string n = name.Text;
            int t = shownType;
            string s = data.Text;
            if (t == RegVal.SZ || t == RegVal.EXPAND_SZ) { Result = RegVal.Text(n, s, t); return null; }
            if (t == RegVal.MULTI_SZ) { Result = RegVal.Multi(n, s.Replace("\r\n", "\n").Split('\n')); return null; }
            if (Number)
            {
                ulong v;
                bool ok = dec.Checked ? ulong.TryParse(s.Trim(), out v) : ulong.TryParse(s.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v);
                if (!ok) return "Type a " + (dec.Checked ? "decimal" : "hexadecimal") + " number.";
                if (t == RegVal.DWORD && v > uint.MaxValue) return "Too big for a 32-bit number (max 4294967295).";
                Result = t == RegVal.DWORD ? RegVal.Dword(n, (uint)v) : RegVal.Qword(n, v);
                return null;
            }
            List<byte> bytes = new List<byte>();
            foreach (string p in s.Split(new[] { ' ', ',', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                byte b;
                if (!byte.TryParse(p, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b)) return "\"" + p + "\" is not a hex byte (00 to ff).";
                bytes.Add(b);
            }
            Result = new RegVal { Name = n, Type = t, Data = bytes.ToArray() };
            return null;
        }
    }

    // The gpedit dialog for one setting.
    internal sealed class PolicyDialog : EditorDialog
    {
        private readonly AdmxPolicy p;
        private readonly RadioButton rbNot = new FluentRadio(), rbOn = new FluentRadio(), rbOff = new FluentRadio();
        private readonly Panel options = new Panel();
        private readonly Dictionary<string, Control> inputs = new Dictionary<string, Control>();
        public PolicyState State;
        public Dictionary<string, object> Values = new Dictionary<string, object>();

        public PolicyDialog(AdmxPolicy policy, string where, PolicyState state, Dictionary<string, object> current) : base(policy.Display, 900, 640)
        {
            p = policy;
            Label h = Head(policy.Display, 20, 16, 860);
            h.AutoEllipsis = true;
            Small(where, 20, 48, 860, 20, true);

            rbNot.Text = "Not configured"; rbNot.SetBounds(20, 84, 200, 24);
            rbOn.Text = "Enabled"; rbOn.SetBounds(20, 112, 200, 24);
            rbOff.Text = "Disabled"; rbOff.SetBounds(20, 140, 200, 24);
            (state == PolicyState.Enabled ? rbOn : state == PolicyState.Disabled ? rbOff : rbNot).Checked = true;
            Controls.AddRange(new Control[] { rbNot, rbOn, rbOff });

            Small("Supported on", 240, 84, 640, 20, true);
            Label sup = Small(string.IsNullOrEmpty(policy.SupportedOn) ? "Not stated" : policy.SupportedOn, 240, 106, 640, 40, false);
            sup.AutoEllipsis = true;

            Label oh = new Label { Text = "Options", Font = Theme.Semibold(Font, Font.SizeInPoints + 1f) };
            oh.SetBounds(20, 182, 400, 24);
            Label hh = new Label { Text = "Help", Font = oh.Font };
            hh.SetBounds(460, 182, 420, 24);
            Controls.AddRange(new Control[] { oh, hh });

            RemoteCard oc = new RemoteCard(); oc.SetBounds(20, 210, 420, 356);
            options.AutoScroll = true; options.SetBounds(1, 1, 418, 354);
            oc.Controls.Add(options);
            RemoteCard hc = new RemoteCard(); hc.SetBounds(460, 210, 420, 356);
            TextBox help = new TextBox
            {
                Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None, ScrollBars = ScrollBars.Vertical,
                Text = (policy.Explain ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n"), TabStop = false
            };
            help.SetBounds(14, 12, 400, 332);
            hc.Controls.Add(help);
            Controls.AddRange(new Control[] { oc, hc });
            BuildOptions(current ?? new Dictionary<string, object>());
            EventHandler sync = delegate { options.Enabled = rbOn.Checked; };
            rbOn.CheckedChanged += sync; sync(null, null);
            Finish();
            help.BackColor = Theme.Cur.Card;
            options.BackColor = Theme.Cur.Card;
            foreach (Control c in options.Controls) if (c is Label || c is CheckBox) c.BackColor = Theme.Cur.Card;
        }

        private void BuildOptions(Dictionary<string, object> cur)
        {
            int y = 12, w = 380;
            List<string> order = new List<string>(p.PresentationText);
            foreach (AdmxElement e in p.Elements) if (!order.Contains("\u0001" + e.Id)) order.Add("\u0001" + e.Id);
            if (p.Elements.Count == 0)
            {
                Label none = new Label { Text = "This setting has no options: Enabled or Disabled is all it takes.", ForeColor = Theme.Sub };
                none.SetBounds(14, y, w, 40);
                options.Controls.Add(none);
                return;
            }
            foreach (string item in order)
            {
                if (!item.StartsWith("\u0001"))
                {
                    if (item.Length == 0) continue;
                    Label l = new Label { Text = item, ForeColor = Theme.Sub };
                    int hgt = TextRenderer.MeasureText(item, Font, new Size(w, 400), TextFormatFlags.WordBreak).Height + 4;
                    l.SetBounds(14, y, w, hgt);
                    options.Controls.Add(l); y += hgt + 6;
                    continue;
                }
                AdmxElement e = p.Elements.Find(delegate(AdmxElement x) { return x.Id == item.Substring(1); });
                if (e == null) continue;
                object v;
                cur.TryGetValue(e.Id, out v);
                if (e.Kind == "boolean")
                {
                    FluentCheck c = new FluentCheck { Text = e.Label, Checked = v is bool ? (bool)v : e.DefaultChecked };
                    c.SetBounds(14, y, w, 24);
                    options.Controls.Add(c); inputs[e.Id] = c; y += 32;
                    continue;
                }
                Label lab = new Label { Text = e.Label };
                int lh = TextRenderer.MeasureText(e.Label, Font, new Size(w, 400), TextFormatFlags.WordBreak).Height + 2;
                lab.SetBounds(14, y, w, lh);
                options.Controls.Add(lab); y += lh + 4;
                Control input;
                switch (e.Kind)
                {
                    case "decimal":
                    case "longDecimal":
                    {
                        NumericUpDown n = new NumericUpDown { Minimum = e.Min, Maximum = Math.Max(e.Min, e.Max) };
                        decimal d = v is uint ? (uint)v : v is ulong ? (ulong)v : ParseDec(e.Default, e.Min);
                        n.Value = Math.Max(n.Minimum, Math.Min(n.Maximum, d));
                        n.SetBounds(14, y, 160, 26); input = n; y += 34;
                        break;
                    }
                    case "enum":
                    {
                        ComboBox c = new FluentCombo { DropDownStyle = ComboBoxStyle.DropDownList };
                        foreach (AdmxEnumItem it in e.Items) c.Items.Add(it.Display);
                        int idx = v is int ? (int)v : e.DefaultItem;
                        if (idx >= 0 && idx < c.Items.Count) c.SelectedIndex = idx;
                        c.SetBounds(14, y, w, 26); input = c; y += 34;
                        break;
                    }
                    case "multiText":
                    case "list":
                    {
                        TextBox t = new TextBox { Multiline = true, ScrollBars = ScrollBars.Vertical, AcceptsReturn = true };
                        if (e.Kind == "multiText" && v is string[]) t.Text = string.Join("\r\n", (string[])v);
                        if (e.Kind == "list" && v is List<string[]>)
                        {
                            List<string> lines = new List<string>();
                            foreach (string[] r in (List<string[]>)v) lines.Add(e.ExplicitValue ? r[0] + "=" + r[1] : r[1]);
                            t.Text = string.Join("\r\n", lines.ToArray());
                        }
                        t.SetBounds(14, y, w, 96); input = t; y += 100;
                        Label hint = new Label { Text = e.Kind == "list" && e.ExplicitValue ? "One per line, as name=value" : "One per line", ForeColor = Theme.Sub };
                        hint.SetBounds(14, y, w, 20); options.Controls.Add(hint); y += 26;
                        break;
                    }
                    default:
                    {
                        TextBox t = new TextBox { Text = v as string ?? e.Default ?? "", MaxLength = Math.Max(1, e.MaxLength) };
                        t.SetBounds(14, y, w, 26); input = t; y += 34;
                        break;
                    }
                }
                options.Controls.Add(input); inputs[e.Id] = input;
            }
        }

        private static decimal ParseDec(string s, ulong def) { decimal d; return decimal.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out d) ? d : def; }

        protected override string Validate0()
        {
            State = rbOn.Checked ? PolicyState.Enabled : rbOff.Checked ? PolicyState.Disabled : PolicyState.NotConfigured;
            Values.Clear();
            if (State != PolicyState.Enabled) return null;
            foreach (AdmxElement e in p.Elements)
            {
                Control c;
                if (!inputs.TryGetValue(e.Id, out c)) continue;
                switch (e.Kind)
                {
                    case "boolean": Values[e.Id] = ((CheckBox)c).Checked; break;
                    case "decimal": Values[e.Id] = (uint)((NumericUpDown)c).Value; break;
                    case "longDecimal": Values[e.Id] = (ulong)((NumericUpDown)c).Value; break;
                    case "enum": Values[e.Id] = ((ComboBox)c).SelectedIndex; break;
                    case "multiText": Values[e.Id] = Lines(c.Text).ToArray(); break;
                    case "list":
                    {
                        List<string[]> rows = new List<string[]>();
                        foreach (string l in Lines(c.Text))
                        {
                            int eq = l.IndexOf('=');
                            if (e.ExplicitValue) rows.Add(eq > 0 ? new[] { l.Substring(0, eq).Trim(), l.Substring(eq + 1).Trim() } : new[] { l, l });
                            else rows.Add(new[] { l, l });
                        }
                        Values[e.Id] = rows;
                        break;
                    }
                    default:
                        if (e.Required && c.Text.Trim().Length == 0) return "\"" + e.Label.TrimEnd(':') + "\" is needed.";
                        Values[e.Id] = c.Text;
                        break;
                }
            }
            return null;
        }

        private static List<string> Lines(string s)
        {
            List<string> l = new List<string>();
            foreach (string x in s.Replace("\r\n", "\n").Split('\n')) if (x.Trim().Length > 0) l.Add(x.Trim());
            return l;
        }
    }
}
