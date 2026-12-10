using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // The "All tools" page, "/open:<target>" (Start menu shortcuts), the rescue USB's categorized Start menu, and the
    // "capture the generalized Windows?" offer. See ToolCatalog.cs for the list itself.
    internal sealed partial class MainForm
    {
        public const string LauncherTitle = "All tools";
        private readonly LauncherView launcher = new LauncherView();
        public string OpenOnStart;   // "/open:<target>" from a Start menu shortcut

        private TabPage BuildLauncherTab()
        {
            TabPage page = new TabPage(LauncherTitle);
            page.Size = PageSize;
            launcher.Dock = DockStyle.Fill;
            launcher.Open = delegate(ToolEntry e) { OpenTarget(e.Target); };
            launcher.FeatureAvailable = delegate(ToolEntry e) { return TargetAvailable(e.Target); };
            page.Controls.Add(launcher);
            return page;
        }

        private Dictionary<string, Action> launcherActions;
        private Dictionary<string, Action> LauncherActions
        {
            get
            {
                if (launcherActions == null)
                {
                    launcherActions = new Dictionary<string, Action>(StringComparer.OrdinalIgnoreCase);
                    launcherActions["wifi"] = delegate { using (WifiForm f = new WifiForm()) f.ShowDialog(this); NetMonitor.Refresh(); };
                    launcherActions["loaddrivers"] = delegate { LoadDriversIntoPe(); };
                    launcherActions["generalize"] = delegate { StartGeneralizeForImaging(); };
                    launcherActions["sac"] = delegate { StartSmartAppControl(); };
                    launcherActions["quickfixes"] = delegate { OpenOfflineEditor(OfflineEditorForm.PageFixes); };
                    launcherActions["gpedit"] = delegate { OpenOfflineEditor(OfflineEditorForm.PagePolicy); };
                    launcherActions["services"] = delegate { OpenOfflineEditor(OfflineEditorForm.PageServices); };
                    launcherActions["startupapps"] = delegate { OpenOfflineEditor(OfflineEditorForm.PageStartup); };
                    launcherActions["regedit"] = delegate { OpenOfflineEditor(OfflineEditorForm.PageRegistry); };
                    launcherActions["netsettings"] = delegate { OpenOfflineEditor(OfflineEditorForm.PageNetwork); };
                    launcherActions["updatefix"] = delegate { OpenUpdateFix(UpdateFixForm.PageWhat); };
                    launcherActions["crashes"] = delegate { OpenUpdateFix(UpdateFixForm.PageCrashes); };
                    launcherActions["undelete"] = delegate { OpenUndelete(); };
                }
                return launcherActions;
            }
        }

        private TabPage PageOf(Control c)
        {
            for (Control p = c; p != null; p = p.Parent) if (p is TabPage) return (TabPage)p;
            return null;
        }

        private Button FindButton(Control root, string text)
        {
            foreach (Control c in root.Controls)
            {
                Button b = c as Button;
                if (b != null && b.Text == text) return b;
                Button inner = FindButton(c, text);
                if (inner != null) return inner;
            }
            return null;
        }

        private TabPage FindPage(string title)
        {
            foreach (TabPage p in tabs.TabPages) if (p.Text == title) return p;
            return null;
        }

        public bool TargetAvailable(string target)
        {
            if (string.IsNullOrEmpty(target)) return false;
            int c = target.IndexOf(':');
            if (c < 0) return false;
            string kind = target.Substring(0, c), what = target.Substring(c + 1);
            if (kind == "page") return FindPage(what) != null;
            if (kind == "click") return FindButton(tabs, what) != null;
            if (kind == "action") return LauncherActions.ContainsKey(what);
            return false;
        }

        // page:<tab title> opens the page; click:<button text> opens the button's page and presses it;
        // action:<name> runs a handler from LauncherActions.
        public void OpenTarget(string target)
        {
            if (!TargetAvailable(target)) { Info("That part of DriveCloner is not in this version (" + target + ")."); return; }
            int c = target.IndexOf(':');
            string kind = target.Substring(0, c), what = target.Substring(c + 1);
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            if (kind == "page") { tabs.SelectedTab = FindPage(what); return; }
            if (kind == "action") { LauncherActions[what](); return; }
            Button b = FindButton(tabs, what);
            TabPage page = PageOf(b);
            if (page != null) tabs.SelectedTab = page;
            if (b.Enabled) b.PerformClick();
            else Info("\"" + what.TrimEnd('.') + "\" can't be used right now - another operation may be running.");
        }

        // Called from Shown.
        private void LauncherStartup()
        {
            if (!string.IsNullOrEmpty(OpenOnStart))
            {
                string t = OpenOnStart;
                BeginInvoke((MethodInvoker)delegate { OpenTarget(t); });
            }
            if (!WinPeBuilder.IsWinPe()) return;
            // The rescue USB: (re)build the categorized Start menu, then look for a Windows generalized for imaging.
            HashSet<string> ok = new HashSet<string>();
            foreach (ToolEntry f in ToolCatalog.Features()) if (TargetAvailable(f.Target)) ok.Add(f.Target);
            Thread th = new Thread(delegate()
            {
                try { ToolCatalog.BuildStartMenu(delegate(ToolEntry e) { return ok.Contains(e.Target); }); } catch (Exception) { }
                List<string> ready = null;
                try { ready = NewSid.ReadyToCapture(); } catch (Exception) { }
                if (ready != null && ready.Count > 0)
                    try { BeginInvoke((MethodInvoker)delegate { OfferCapture(ready[0]); }); } catch (Exception) { }
            });
            th.IsBackground = true;
            th.SetApartmentState(ApartmentState.STA);   // ShellLink is a COM object
            th.Start();
        }

        private void OfferCapture(string root)
        {
            if (job != null && !job.Finished) return;
            if (MessageBox.Show(this,
                    "The Windows on " + root + " was generalized for imaging and is ready to capture.\r\n\r\n" +
                    "Capture it into a .wim now? DriveCloner opens \"Back up a drive\" set to \"Windows only (.wim)\" for that " +
                    "partition: choose where to save it (a network share or a USB stick) and start.",
                    "DriveCloner - capture the generalized Windows", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            TabPage p = FindPage("Back up a drive");
            if (p != null) tabs.SelectedTab = p;
            rbBkWim.Checked = true;
            string letter = root.Substring(0, 2);   // "D:"
            foreach (object o in cbBkDrive.Items)
            {
                // pick the disk, then the partition, whose text mentions that drive letter (best effort)
                if (o.ToString().IndexOf(letter, StringComparison.OrdinalIgnoreCase) >= 0) { cbBkDrive.SelectedItem = o; break; }
            }
            foreach (object o in cbBkPart.Items)
                if (o.ToString().IndexOf(letter, StringComparison.OrdinalIgnoreCase) >= 0) { cbBkPart.SelectedItem = o; break; }
            try { File.Delete(Path.Combine(root, NewSid.ImagingFlag)); } catch (Exception) { }   // offer it once
        }

        private void StartGeneralizeForImaging() { StartNewSid(true); }

        // Smart App Control on/off for the Windows picked on "Recovery & Accounts" (this PC or an offline one).
        private void StartSmartAppControl()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string root = SelectedRecoveryRoot();
            if (root == null)
            {
                TabPage rec = FindPage("Recovery & Accounts");
                if (rec != null) tabs.SelectedTab = rec;
                Info("Select the Windows partition first (the drop-down at the top of \"Recovery & Accounts\"), then try again.");
                return;
            }
            int current;
            Cursor = Cursors.WaitCursor;
            try { current = SmartAppControl.Read(root); }
            catch (Exception ex) { Info(ex.Message); return; }
            finally { Cursor = Cursors.Default; }
            int choice;
            using (SmartAppControlForm f = new SmartAppControlForm(root, current))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                choice = f.Choice;
            }
            bool here = SmartAppControl.IsRunningWindows(root);
            StartOp(delegate(Job j)
            {
                SmartAppControl.Write(j, root, choice);
                j.Summary = "Smart App Control on " + root + " is set to " + SmartAppControl.Describe(choice) + ". It applies at the " +
                            (here ? "next restart of this PC." : "next start of that Windows.") +
                            (choice == SmartAppControl.On ? " Check Windows Security > App & browser control afterwards: an older Windows may keep it off." : "");
            });
        }
    }
}
