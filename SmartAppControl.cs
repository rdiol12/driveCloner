// Smart App Control (SAC) on/off for this PC or for an offline Windows (rescue USB).
// The state is HKLM\SYSTEM\CurrentControlSet\Control\CI\Policy\VerifiedAndReputablePolicyState:
// 0 = off, 1 = on, 2 = evaluation. Before the early-2026 update (KB5074105) Windows only let SAC be turned
// back on with a reset/reinstall; since then Windows Security can turn it on again. We write the value and
// let Windows apply it at the next start. An older Windows may ignore "on" once SAC was off.
using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DriveCloner
{
    internal static class SmartAppControl
    {
        public const int Off = 0, On = 1, Evaluation = 2;
        private const string HiveName = "DC_SAC_SYS";
        private const string PolicyPath = @"Control\CI\Policy";
        private const string ValueName = "VerifiedAndReputablePolicyState";

        public static string Describe(int state)
        {
            switch (state)
            {
                case Off: return "Off";
                case On: return "On";
                case Evaluation: return "Evaluation (Windows decides)";
                default: return "Not set (Windows older than 22H2, or never configured)";
            }
        }

        public static bool IsRunningWindows(string root)
        {
            return string.Equals(Path.GetPathRoot(Environment.SystemDirectory), root, StringComparison.OrdinalIgnoreCase);
        }

        // -1 when the value is missing or the hive cannot be read.
        public static int Read(string root)
        {
            if (IsRunningWindows(root))
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\" + PolicyPath))
                {
                    object v = k == null ? null : k.GetValue(ValueName);
                    return v is int ? (int)v : -1;
                }
            }
            int result = -1;
            WithOfflineHive(root, delegate(string set)
            {
                string o = Reg("query \"" + set + "\\" + PolicyPath + "\" /v " + ValueName);
                Match m = Regex.Match(o ?? "", @"REG_DWORD\s+0x([0-9a-fA-F]+)");
                if (m.Success) result = int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            });
            return result;
        }

        public static void Write(Job job, string root, int state)
        {
            job.Begin("Setting Smart App Control to " + Describe(state) + " on " + root, 0);
            if (IsRunningWindows(root))
            {
                using (RegistryKey k = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\" + PolicyPath))
                    k.SetValue(ValueName, state, RegistryValueKind.DWord);
                return;
            }
            bool ok = false;
            WithOfflineHive(root, delegate(string set)
            {
                ok = Reg("add \"" + set + "\\" + PolicyPath + "\" /v " + ValueName + " /t REG_DWORD /d " +
                         state.ToString(CultureInfo.InvariantCulture) + " /f") != null;
            });
            if (!ok) throw new IOException("Could not write Smart App Control's setting into the registry of the Windows on " + root + ".");
        }

        // Loads <root>\Windows\System32\config\SYSTEM and calls `use` with the path of its current control set.
        private static void WithOfflineHive(string root, Action<string> use)
        {
            string hive = Path.Combine(root, @"Windows\System32\config\SYSTEM");
            if (!File.Exists(hive)) throw new FileNotFoundException("No Windows registry on " + root + ".");
            Reg("unload HKLM\\" + HiveName);   // left over from a crash
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(Sys("reg.exe"), "load HKLM\\" + HiveName + " \"" + hive + "\"", null, null, o);
            if (rc != 0) throw new IOException("reg load failed (code " + rc + "): " + Proc.Tail(o, 1));
            try
            {
                Match m = Regex.Match(Reg("query HKLM\\" + HiveName + "\\Select /v Current") ?? "", @"REG_DWORD\s+0x([0-9a-fA-F]+)");
                int set = m.Success ? int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) : 1;
                use("HKLM\\" + HiveName + "\\ControlSet" + set.ToString("000", CultureInfo.InvariantCulture));
            }
            finally
            {
                for (int i = 0; i < 5 && Reg("unload HKLM\\" + HiveName) == null; i++)
                {
                    GC.Collect(); System.Threading.Thread.Sleep(500);
                }
            }
        }

        private static string Sys(string exe) { return Path.Combine(Environment.SystemDirectory, exe); }

        private static string Reg(string args)
        {
            StringBuilder o = new StringBuilder();
            try { return Proc.Run(Sys("reg.exe"), args, null, null, o) == 0 ? o.ToString() : null; }
            catch (Exception) { return null; }
        }
    }

    internal sealed class SmartAppControlForm : Form
    {
        private readonly RadioButton rbOff = new FluentRadio(), rbOn = new FluentRadio(), rbEval = new FluentRadio();
        public int Choice = SmartAppControl.Off;

        public SmartAppControlForm(string root, int current)
        {
            bool here = SmartAppControl.IsRunningWindows(root);
            Text = "Smart App Control: the Windows on " + root;
            Font = new Font(Theme.FontName, Ui.Pt(9f));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(500, 330);

            Label what = new Label();
            what.Text = "Smart App Control blocks programs that are not signed or not known to Microsoft (it can block tools like " +
                        "this one).\r\n\r\nNow: " + SmartAppControl.Describe(current) + ". The change applies at the " +
                        (here ? "next restart." : "next start of that Windows.");
            what.SetBounds(14, 12, 472, 80);

            rbOff.Text = "Off"; rbOff.SetBounds(14, 100, 460, 22);
            rbOn.Text = "On"; rbOn.SetBounds(14, 128, 460, 22);
            rbEval.Text = "Evaluation: Windows watches for a while, then turns it on or off by itself"; rbEval.SetBounds(14, 156, 472, 22);
            (current == SmartAppControl.Off ? rbOn : rbOff).Checked = true;

            Label note = new Label();
            note.Text = "Turning it back on works on Windows 11 with the 2026 updates. An older Windows may ignore \"On\" once " +
                        "it was off: there only a reset or reinstall turns it on again.";
            note.ForeColor = Theme.Sub; note.SetBounds(14, 190, 472, 50);

            FluentButton ok = new FluentButton(); ok.Text = "Apply"; ok.Primary = true; ok.DialogResult = DialogResult.OK; ok.SetBounds(330, 284, 84, 32);
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(420, 284, 66, 32);
            ok.Click += delegate { Choice = rbOn.Checked ? SmartAppControl.On : rbEval.Checked ? SmartAppControl.Evaluation : SmartAppControl.Off; };
            Controls.AddRange(new Control[] { what, rbOff, rbOn, rbEval, note, ok, cancel });
            AcceptButton = ok; CancelButton = cancel;
            Ui.Fit(this);
        }
    }
}
