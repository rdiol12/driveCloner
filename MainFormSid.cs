// "New Machine SID..." on Recovery & Accounts: our own offline SID change (SidChanger.cs), no Sysprep.
using System;
using System.Windows.Forms;

namespace DriveCloner
{
    internal sealed partial class MainForm
    {
        private void StartChangeSid()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            string root = SelectedRecoveryRoot();
            if (root == null)
            {
                foreach (TabPage p in tabs.TabPages) if (p.Text == "Recovery & Accounts") { tabs.SelectedTab = p; break; }
                Info("Select the Windows partition first (the drop-down at the top of \"Recovery & Accounts\"), then try again.");
                return;
            }
            string problem = SidChanger.Problem(root);
            if (problem != null) { Info(problem); return; }
            string current;
            string[] last;
            Cursor = Cursors.WaitCursor;
            try { current = SidChanger.ReadMachineSid(root); last = SidChanger.LastChange(root); }
            catch (Exception ex) { Info(ex.Message); return; }
            finally { Cursor = Cursors.Default; }

            string target; bool undo;
            using (SidChangeForm f = new SidChangeForm(root, current, SidChanger.NewSid(current), last))
            {
                if (f.ShowDialog(this) != DialogResult.OK || f.NewSid == null) return;
                target = f.NewSid; undo = f.Undo;
            }
            StartOp(delegate(Job j)
            {
                SidChanger.Report r = SidChanger.Change(j, root, current, target);
                j.Note("Old SID", current);
                j.Note("New SID", target);
                j.Summary = (undo ? "The Windows on " + root + " has its old SID back: " : "The Windows on " + root + " now has the SID ") + target + ".\r\n\r\n" +
                            r.Hives + " registry hives (" + r.ValuesChanged + " values, " + r.KeysChanged + " key permissions, " + r.KeysRenamed +
                            " keys renamed), " + r.FilesChanged + " file permissions, " + r.Renamed + " folders renamed, " + r.TaskFiles + " scheduled tasks.\r\n\r\n" +
                            (r.Errors > 0 ? r.Errors + " item(s) could not be changed; see " + r.Log + ".\r\n\r\n" : "Log: " + r.Log + "\r\n\r\n") +
                            "Start that Windows and sign in. Users set up their PIN again; saved passwords in Credential Manager and the browser are gone.";
                j.SummaryIsWarning = r.Errors > 0;
            });
        }
    }
}
