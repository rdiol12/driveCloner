// The Backup, Restore and Copy pages, laid out as numbered steps (TaskPages.cs): each step is a card, the main button
// sits in a bar at the bottom. The controls themselves and everything they do are unchanged (see MainForm.cs).
using System;
using System.Drawing;
using System.Windows.Forms;

namespace DriveCloner
{
    internal sealed partial class MainForm
    {
        private TaskPage bkPage, rsPage, cpPage;
        private StepCard bkDriveCard, bkKindCard, bkSaveCard, rsFileCard, rsDriveCard, cpFromCard, cpToCard;

        private static int S(int px) { return Theme.S(px); }

        // A control placed at full content width; returns the y under it.
        private static int Row(StepCard card, Control c, int y, int width, int height)
        {
            int x = card.ContentLeft, w = width - x - S(16);
            c.SetBounds(x, y, w, height);
            return y + height;
        }

        private static int Wrap(StepCard card, Label l, int y, int width)
        {
            int x = card.ContentLeft, w = width - x - S(16);
            int h = CardLayout.TextHeight(l, w);
            l.SetBounds(x, y, w, h);
            return y + h;
        }

        // A text box with buttons to its right, all on one line.
        private static int FieldRow(StepCard card, Control field, Control[] buttons, int[] widths, int y, int width)
        {
            int x = card.ContentLeft, right = width - S(16), h = S(30);
            for (int i = buttons.Length - 1; i >= 0; i--)
            {
                right -= S(widths[i]);
                buttons[i].SetBounds(right, y, S(widths[i]), h);
                right -= S(8);
            }
            field.SetBounds(x, y + (h - field.Height) / 2, Math.Max(S(80), right - x), field.Height);
            return y + h;
        }

        // Check boxes one under the other (only the visible ones).
        private static int Checks(StepCard card, Control[] boxes, int y, int width)
        {
            foreach (Control c in boxes)
            {
                if (!c.Visible) continue;
                y = Row(card, c, y, width, S(26));
            }
            return y;
        }

        private static Label Caption(string text)
        {
            Label l = new Label();
            l.Text = text;
            l.ForeColor = Theme.Sub;
            return l;
        }

        private TabPage TaskTab(string title, out TaskPage tp)
        {
            TabPage page = new TabPage(title);
            page.UseVisualStyleBackColor = true;
            page.Size = PageSize;
            tp = new TaskPage();
            page.Controls.Add(tp);
            return page;
        }

        private void RelayoutTaskPages()
        {
            UpdateStepMarks();
            foreach (TaskPage p in new TaskPage[] { bkPage, rsPage, cpPage })
                if (p != null) p.Relayout();
        }

        private const string BkSaveNote = "Filled in for you on another drive: the IMAGES partition of your boot USB, or the one with the most free space.";

        // Ticks a step once it has an answer, so it is clear what is still missing before the main button.
        private void UpdateStepMarks()
        {
            if (bkDriveCard != null)
            {
                bkDriveCard.Done = cbBkDrive.SelectedItem != null && (!cbBkPart.Visible || cbBkPart.SelectedItem != null);
                bkKindCard.Done = rbBkImg.Checked || rbBkWim.Checked || rbBkFiles.Checked;
                // Say what is wrong with the save place here, before Start, instead of only in a message box after it.
                DiskInfo src = cbBkDrive.SelectedItem as DiskInfo;
                string place = txtBkFile.Text.Trim();
                string problem = place.Length == 0
                    ? (src == null ? null : "No other drive to save to. Plug in a USB drive or external disk (it fills in here), or use Network.")
                    : BackupSaveClash(src, place);
                string note = problem ?? BkSaveNote;
                if (note != bkSaveCard.Note || (problem != null) != bkSaveCard.NoteWarns)
                {
                    bkSaveCard.Note = note;
                    bkSaveCard.NoteWarns = problem != null;
                    bkSaveCard.Invalidate();
                }
                bkSaveCard.Done = place.Length > 0 && problem == null;
            }
            if (rsFileCard != null)
            {
                rsFileCard.Done = txtRsFile.Text.Trim().Length > 0 && (!cbRsEdition.Visible || cbRsEdition.SelectedItem != null);
                rsDriveCard.Done = cbRsDrive.SelectedItem != null;
            }
            if (cpFromCard != null)
            {
                DiskInfo s = cbSrc.SelectedItem as DiskInfo, d = cbDst.SelectedItem as DiskInfo;
                cpFromCard.Done = s != null;
                cpToCard.Done = s != null && d != null && s.Number != d.Number && d.Size >= s.Size;
            }
        }

        // ------------------------------------------------------------------------------------------- Back up a drive

        private TabPage BuildBackupTab()
        {
            TabPage page = TaskTab("Back up a drive", out bkPage);

            cbBkDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            cbBkDrive.SelectedIndexChanged += delegate { FillBackupParts(); SuggestBackupPath(); UpdateStepMarks(); };
            lblBkPart.Text = "Partition:";
            cbBkPart.DropDownStyle = ComboBoxStyle.DropDownList;
            cbBkPart.SelectedIndexChanged += delegate { SuggestBackupPath(); UpdateStepMarks(); };

            bkDriveCard = new StepCard(1, "Choose the drive", "Plug a drive in at any time; the list updates by itself.");
            bkDriveCard.Controls.AddRange(new Control[] { cbBkDrive, lblBkPart, cbBkPart });
            bkDriveCard.Arranger = delegate (StepCard c, int w, int y)
            {
                y = Row(c, cbBkDrive, y, w, cbBkDrive.Height);
                if (cbBkPart.Visible)
                {
                    y += S(10);
                    int x = c.ContentLeft, lw = S(72);
                    lblBkPart.SetBounds(x, y + (cbBkPart.Height - lblBkPart.Font.Height) / 2, lw, lblBkPart.Font.Height + S(2));
                    cbBkPart.SetBounds(x + lw, y, w - x - lw - S(16), cbBkPart.Height);
                    y += cbBkPart.Height;
                }
                return y + S(18);
            };

            ChoiceRadio img = (ChoiceRadio)rbBkImg, wim = (ChoiceRadio)rbBkWim, files = (ChoiceRadio)rbBkFiles;
            img.Text = "Exact copy (.vhd)"; img.Icon = "disk";
            img.Description = "The whole drive, byte for byte.";
            img.Checked = true;
            img.CheckedChanged += delegate { UpdateBackupMode(); };
            wim.Text = "Windows only (.wim)"; wim.Icon = "window";
            wim.Description = "One partition, compressed.";
            wim.CheckedChanged += delegate { UpdateBackupMode(); };
            files.Text = "Just the files"; files.Icon = "folder";
            files.Description = "Readable files, for a failing drive.";

            lblBkKind.ForeColor = Theme.Sub;
            chkBkVerify.Text = "Check the file afterwards (recommended)";
            chkBkVerify.Checked = true;
            chkBkVault.Text = "Encrypt with a password, only store what changed (vault)";
            chkBkVault.CheckedChanged += delegate { UpdateBackupMode(); };
            chkBkSkipBad.Text = "Keep going if the drive has unreadable sectors (they become zeros in the file)";
            chkBkSmall.Text = "Make the file as small as possible (slower)";
            chkBkChanges.Text = "Only save what changed since last time (incremental)";
            chkBkChanges.CheckedChanged += delegate { UpdateBackupMode(); };

            bkKindCard = new StepCard(2, "Choose what to save", null);
            bkKindCard.Controls.AddRange(new Control[] { img, wim, files, lblBkKind, chkBkVerify, chkBkVault, chkBkSkipBad, chkBkSmall, chkBkChanges });
            bkKindCard.Arranger = delegate (StepCard c, int w, int y)
            {
                ChoiceRadio[] tiles = { img, wim, files };
                int x = c.ContentLeft, gap = S(10), avail = w - x - S(16);
                int tw = (avail - 2 * gap) / 3, th = 0;
                foreach (ChoiceRadio t in tiles) th = Math.Max(th, t.Measure(tw));
                for (int i = 0; i < tiles.Length; i++) tiles[i].SetBounds(x + i * (tw + gap), y, i == 2 ? avail - 2 * (tw + gap) : tw, th);
                y += th + S(12);
                y = Wrap(c, lblBkKind, y, w) + S(8);
                y = Checks(c, new Control[] { chkBkVerify, chkBkVault, chkBkSkipBad, chkBkSmall, chkBkChanges }, y, w);
                return y + S(14);
            };

            btnBkNet.Text = "Network (SMB)...";
            btnBkNet.Click += delegate { BackupToNetwork(); };
            btnBkBrowse.Text = "Browse...";
            btnBkBrowse.Click += delegate { BrowseBackup(); };
            txtBkFile.TextChanged += delegate { UpdateStepMarks(); };

            bkSaveCard = new StepCard(3, "Choose where to save it", BkSaveNote);
            bkSaveCard.Controls.AddRange(new Control[] { txtBkFile, btnBkNet, btnBkBrowse });
            bkSaveCard.Arranger = delegate (StepCard c, int w, int y)
            {
                return FieldRow(c, txtBkFile, new Control[] { btnBkBrowse, btnBkNet }, new int[] { 100, 140 }, y, w) + S(18);
            };

            bkPage.Add(bkDriveCard); bkPage.Add(bkKindCard); bkPage.Add(bkSaveCard);

            btnBkStart.Text = "Start backup";
            btnBkStart.Click += delegate { StartBackup(); };
            bkPage.Bar.AddRight(btnBkStart, 150);

            UpdateBackupMode();
            return page;
        }

        // ------------------------------------------------------------------------------------------ Restore a backup

        private TabPage BuildRestoreTab()
        {
            TabPage page = TaskTab("Restore a backup", out rsPage);

            txtRsFile.Leave += delegate { UpdateRestoreMode(false); };
            txtRsFile.TextChanged += delegate { UpdateStepMarks(); };
            btnRsNet.Text = "Network (SMB)...";
            btnRsNet.Click += delegate { RestoreFromNetwork(); };
            btnRsBrowse.Text = "Browse...";
            btnRsBrowse.Click += delegate { BrowseRestore(); };
            lblRsKind.ForeColor = Theme.Sub;
            lblRsEdition.Text = "Edition:";
            cbRsEdition.DropDownStyle = ComboBoxStyle.DropDownList;
            cbRsEdition.SelectedIndexChanged += delegate { UpdateStepMarks(); };

            // Things to do with the backup without restoring it.
            Label also = Caption("Without restoring the whole drive:");
            btnRsOpen.Text = "Restore files...";
            btnRsOpen.Click += delegate { if (openedChild != null || openedMount != null) ShowFileBrowser(); else StartOpenBackup(); };
            btnRsCheck.Text = "Check this backup";
            btnRsCheck.Click += delegate { StartCheckBackup(); };

            rsFileCard = new StepCard(1, "Choose the backup", "A .vhd, .img or .wim file, or an encrypted vault. Browse... starts on your boot USB's IMAGES partition.");
            rsFileCard.Controls.AddRange(new Control[] { txtRsFile, btnRsNet, btnRsBrowse, lblRsKind, lblRsEdition, cbRsEdition, also, btnRsOpen, btnRsCheck });
            rsFileCard.Arranger = delegate (StepCard c, int w, int y)
            {
                y = FieldRow(c, txtRsFile, new Control[] { btnRsBrowse, btnRsNet }, new int[] { 100, 140 }, y, w) + S(8);
                y = Wrap(c, lblRsKind, y, w);
                int x = c.ContentLeft;
                if (cbRsEdition.Visible)
                {
                    y += S(8);
                    int lw = S(72);
                    lblRsEdition.SetBounds(x, y + (cbRsEdition.Height - lblRsEdition.Font.Height) / 2, lw, lblRsEdition.Font.Height + S(2));
                    cbRsEdition.SetBounds(x + lw, y, w - x - lw - S(16), cbRsEdition.Height);
                    y += cbRsEdition.Height;
                }
                y += S(12);
                int aw = TextRenderer.MeasureText(also.Text, also.Font).Width + S(8), bh = S(30);
                also.SetBounds(x, y + (bh - also.Font.Height) / 2, aw, also.Font.Height + S(2));
                btnRsOpen.SetBounds(x + aw, y, S(170), bh);
                btnRsCheck.SetBounds(btnRsOpen.Right + S(8), y, S(150), bh);
                return y + bh + S(18);
            };

            cbRsDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            cbRsDrive.SelectedIndexChanged += delegate { UpdateStepMarks(); };
            rsDriveCard = new StepCard(2, "Choose the drive to restore onto", "Everything on this drive will be erased.");
            rsDriveCard.NoteWarns = true;
            rsDriveCard.Controls.Add(cbRsDrive);
            rsDriveCard.Arranger = delegate (StepCard c, int w, int y) { return Row(c, cbRsDrive, y, w, cbRsDrive.Height) + S(18); };

            chkRsSwap.Text = "Going into a different PC: add this PC's drivers so Windows starts (driver swap)";
            chkRsSwap.CheckedChanged += delegate { HardwareSwap.ForRestore.Enabled = chkRsSwap.Checked; };
            lnkRsSwap.Text = "Choose drivers...";
            lnkRsSwap.TextAlign = ContentAlignment.MiddleRight;
            lnkRsSwap.AutoSize = false;
            lnkRsSwap.LinkClicked += delegate { ChooseRestoreDrivers(); };

            StepCard opts = new StepCard(3, "Options", null);
            opts.Controls.AddRange(new Control[] { chkRsOption, chkRsSwap, lnkRsSwap });
            opts.Arranger = delegate (StepCard c, int w, int y)
            {
                y = Row(c, chkRsOption, y, w, S(26));
                int lw = TextRenderer.MeasureText(lnkRsSwap.Text, lnkRsSwap.Font).Width + S(24);
                Row(c, chkRsSwap, y, w - lw - S(8), S(26));
                lnkRsSwap.SetBounds(w - S(16) - lw, y, lw, S(26));
                return y + S(26) + S(14);
            };

            rsPage.Add(rsFileCard); rsPage.Add(rsDriveCard); rsPage.Add(opts);

            btnRsStart.Text = "Restore";
            btnRsStart.Click += delegate { StartRestore(); };
            rsPage.Bar.AddRight(btnRsStart, 150);

            UpdateRestoreMode(false);
            return page;
        }

        // --------------------------------------------------------------------------------------- Copy drive to drive

        private TabPage BuildCloneTab()
        {
            TabPage page = TaskTab("Copy drive to drive", out cpPage);

            cbSrc.DropDownStyle = ComboBoxStyle.DropDownList;
            cbSrc.SelectedIndexChanged += delegate { UpdateInfo(); };
            cbDst.DropDownStyle = ComboBoxStyle.DropDownList;
            cbDst.SelectedIndexChanged += delegate { UpdateInfo(); };

            cpFromCard = new StepCard(1, "Choose the drive to copy from", "The drive that is copied stays as it is.");
            cpFromCard.Controls.Add(cbSrc);
            cpFromCard.Arranger = delegate (StepCard c, int w, int y) { return Row(c, cbSrc, y, w, cbSrc.Height) + S(18); };

            cpToCard = new StepCard(2, "Choose the drive to copy to", "Everything on this drive will be erased.");
            cpToCard.NoteWarns = true;
            cpToCard.Controls.AddRange(new Control[] { cbDst, lblInfo });
            cpToCard.Arranger = delegate (StepCard c, int w, int y)
            {
                y = Row(c, cbDst, y, w, cbDst.Height) + S(10);
                return Wrap(c, lblInfo, y, w) + S(14);
            };

            chkVerify.Text = "Check the copy afterwards (reads the new drive back - recommended)";
            chkVerify.Checked = true;
            chkSkipBad.Text = "Keep going if the source has unreadable sectors (they become zeros in the copy)";
            StepCard opts = new StepCard(3, "Options", null);
            opts.Controls.AddRange(new Control[] { chkVerify, chkSkipBad });
            opts.Arranger = delegate (StepCard c, int w, int y) { return Checks(c, new Control[] { chkVerify, chkSkipBad }, y, w) + S(14); };

            cpPage.Add(cpFromCard); cpPage.Add(cpToCard); cpPage.Add(opts);

            btnRefresh.Text = "Refresh drive list";
            btnRefresh.Click += delegate { RefreshDisks(false); };
            btnTest.Text = "Test (changes nothing)";
            btnTest.Click += delegate { StartTest(); };
            btnClone.Text = "Start cloning";
            btnClone.Click += delegate { StartClone(); };
            cpPage.Bar.AddLeft(btnRefresh, 150);
            cpPage.Bar.AddLeft(btnTest, 180);
            cpPage.Bar.AddRight(btnClone, 150);
            return page;
        }
    }
}
