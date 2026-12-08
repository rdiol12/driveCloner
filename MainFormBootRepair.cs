using System;
using System.Collections.Generic;
using System.Windows.Forms;

namespace DriveCloner
{
    // Tools > "Repair Windows startup..." (see BootRepair.cs). Its own file, so MainForm only has the button.
    internal sealed partial class MainForm
    {
        private void StartBootRepair()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            BootScan scan;
            Cursor = Cursors.WaitCursor;
            AppendLog("Looking for Windows installs and boot partitions on every drive...");
            try { scan = BootRepair.Scan(); }
            catch (Exception ex) { BootRepair.RemoveTempLetters(); Info("The drives could not be scanned: " + ex.Message); return; }
            finally { Cursor = Cursors.Default; }

            BootOptions o; BootPlan plan;
            using (BootRepairForm f = new BootRepairForm(scan))
            {
                if (f.ShowDialog(this) != DialogResult.OK) { BootRepair.RemoveTempLetters(); return; }
                scan = f.Scan; o = f.Options; plan = f.Plan;
            }
            StartOp(delegate(Job j)
            {
                List<string> problems = new List<string>();
                string done = BootRepair.Run(j, scan, o, plan, problems);
                j.SummaryIsWarning = problems.Count > 0;
                string text = "Startup repair finished. Remove the rescue USB and restart: " + o.Default.Short + " should start" +
                              (o.Entries.Count > 1 ? " (pick another system in the menu)." : ".") + "\r\n\r\n" + done;
                if (problems.Count > 0) text += "\r\nNot everything worked:\r\n  - " + string.Join("\r\n  - ", problems.ToArray());
                foreach (string n in plan.Notes) text += "\r\n" + n;
                j.Summary = text;
            });
        }
    }
}
