using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

namespace DriveCloner
{
    // "Encrypted vault" backups and restores (see Vault.cs). Kept in its own file so the rest of MainForm only has
    // small hooks: the vault checkbox on the backup tab and the vault pick on the restore tab.
    internal sealed partial class MainForm
    {
        private const string VaultExplained = "Encrypted vault (restic): the whole drive, compressed and locked with a password. Every " +
            "run reads the drive again but only STORES what changed, so many dated versions fit. Save to a folder; restore any version.";

        private static string VaultFolderFor(string folder)
        {
            return Path.Combine(folder, "DriveCloner-vault");
        }

        private static string VaultTag(string text)
        {
            string s = Regex.Replace(text ?? "", "[^A-Za-z0-9.-]+", "_").Trim('_');
            return s.Length > 0 ? s : "drive";
        }

        private void StartVaultBackup(DiskInfo disk, string folder, bool check, bool skipBad)
        {
            if (Path.HasExtension(folder) && (folder.EndsWith(".vhd", StringComparison.OrdinalIgnoreCase) ||
                                              folder.EndsWith(".img", StringComparison.OrdinalIgnoreCase)))
                folder = Path.ChangeExtension(folder, null);
            char letter = RootLetter(folder);
            if (letter != '\0' && HasLetter(disk, letter))
            {
                Info("The vault cannot be on the drive that is being backed up. Choose a folder on another drive.");
                return;
            }
            bool exists = Restic.IsRepo(folder);
            if (!exists && Directory.Exists(folder) && Directory.GetFileSystemEntries(folder).Length > 0)
            {
                Info("The folder " + folder + " already has other files in it and is not a vault. Choose an empty or new folder " +
                     "(for example " + VaultFolderFor(folder) + ").");
                return;
            }
            string password;
            using (VaultPasswordForm f = new VaultPasswordForm(folder, !exists))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                password = f.Password;
            }
            txtBkFile.Text = folder;
            StartOp(delegate(Job j)
            {
                j.Note("Source", "disk " + disk.Number + " - " + disk.Name + " - SN " + disk.Serial);
                j.Note("Target", folder + "  [encrypted vault]");
                VaultBackupWork(j, disk, folder, password, !exists, check, skipBad);
            });
        }

        private static void VaultBackupWork(Job job, DiskInfo src, string vault, string password, bool create, bool check, bool skipBad)
        {
            job.Begin("Checking the drive", 0);
            CheckUnchanged(src, "source");
            long length = PreflightSource(src, skipBad);
            job.Log("Drive responds. Size: " + Util.Size(length) + ".");

            string exe = Restic.Ensure(job);
            if (create)
            {
                Directory.CreateDirectory(vault);
                Restic.Init(job, exe, vault, password);
            }
            else Restic.Unlock(job, exe, vault, password);

            string driveLabel = src.Name.Length > 0 ? src.Name : "disk " + src.Number;
            string fileName = SafeName(src.Name) + "-" + VaultTag(src.Serial.Length > 0 ? src.Serial : "disk" + src.Number) + ".img";
            List<string> tags = new List<string>();
            tags.Add("drivecloner");
            tags.Add("drive:" + VaultTag(driveLabel));
            tags.Add("disk:" + VaultTag(ResumeKey(src)));

            List<SafeFileHandle> locks = new List<SafeFileHandle>();
            SnapshotSet snaps = null;
            string frozenAt = null;
            string id;
            long added;
            try
            {
                snaps = FreezeSource(job, src, locks);
                if (snaps != null) frozenAt = snaps.TakenAt.ToString("HH:mm", CultureInfo.InvariantCulture);
                using (DeviceIO raw = new DeviceIO(src.Number, false))
                {
                    IBlockIO input = snaps != null ? snaps.Wrap(raw) : raw;
                    job.Log("Saving disk " + src.Number + " into the vault " + vault + " (encrypted, compressed, only new data is stored)...");
                    job.Begin("Saving the drive into the encrypted vault", length);
                    id = Restic.Backup(job, exe, vault, password, input, length, fileName, tags, skipBad, out added);
                }
            }
            finally
            {
                if (snaps != null) snaps.Dispose();
                VolumeLock.Release(locks);
            }
            job.Log("Vault backup " + (id.Length >= 8 ? id.Substring(0, 8) : id) + " saved" +
                    (added >= 0 ? " - " + Util.Size(added) + " of new data stored (after compression)." : "."));
            if (check) Restic.Check(job, exe, vault, password);

            int versions = -1;
            try
            {
                versions = 0;
                foreach (VaultSnapshot s in Restic.Snapshots(job, exe, vault, password))
                    if (s.Tags.Contains("disk:" + VaultTag(ResumeKey(src)))) versions++;
            }
            catch (Exception) { versions = -1; }

            StringBuilder sum = new StringBuilder("Disk " + src.Number + " was saved into the encrypted vault\r\n" + vault);
            if (added >= 0) sum.Append("\r\n\r\nNew data stored this time: " + Util.Size(added) + " (the rest was already in the vault).");
            if (versions > 0) sum.Append("\r\nThe vault now holds " + versions + " version" + (versions == 1 ? "" : "s") + " of this drive.");
            if (check) sum.Append("\r\n\r\nChecked: the vault's structure is intact.");
            if (frozenAt != null) sum.Append("\r\n\r\nThe backup shows the drive as it was at " + frozenAt + ", when the snapshot was taken.");
            if (job.BadBytes > 0)
            {
                job.SummaryIsWarning = true;
                sum.Append("\r\n\r\n").Append(Util.Size(job.BadBytes)).Append(" of the drive could not be read and is zeros in the backup. The drive is failing.");
            }
            sum.Append("\r\n\r\nKEEP THE PASSWORD SAFE - without it the vault cannot be opened. To restore: \"Restore a backup\" tab, " +
                       "Browse..., open the vault folder and pick its \"config\" file.");
            job.Summary = sum.ToString();
        }

        private static string ResumeKey(DiskInfo d)
        {
            string serial = (d.Serial ?? "").Trim();
            return (serial.Length > 0 ? serial : "disk" + d.Number) + "-" + d.Size.ToString(CultureInfo.InvariantCulture);
        }

        // "Check this backup" on a vault: restic check, reading back every stored piece (finds damage on the backup drive).
        private void StartVaultCheck(string vault)
        {
            string password;
            using (VaultPasswordForm f = new VaultPasswordForm(vault, false))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                password = f.Password;
            }
            StartOp(delegate(Job j)
            {
                j.Note("Source", vault + "  [encrypted vault]");
                string exe = Restic.Ensure(j);
                Restic.Unlock(j, exe, vault, password);
                j.Begin("Reading back everything in the vault", 0);
                j.Log("Reading back and decrypting every piece stored in the vault (restic check --read-data). This takes a while.");
                StringBuilder o = new StringBuilder(), e = new StringBuilder();
                int rc = Restic.Run(j, exe, vault, password, "check --read-data", o, e);
                if (rc != 0) throw new IOException("The vault is DAMAGED. " + Restic.Explain(rc, e) + "\r\n\r\n" + Proc.Tail(o, 6));
                j.Summary = "The vault " + vault + " checked out OK: every stored piece was read back, decrypted and matched its checksum.";
            });
        }

        // Restore tab: the picked path is a vault (its folder, or its "config" file).
        private void StartVaultRestore(string vault, DiskInfo dst, bool verify)
        {
            if (dst.HostsWindows) { Info("That is the drive Windows is running from - it cannot be used."); return; }
            char letter = RootLetter(vault);
            if (letter != '\0' && HasLetter(dst, letter))
            {
                Info("The vault is stored on the drive you are about to erase. Pick a different drive.");
                return;
            }
            string password;
            VaultSnapshot snap;
            using (VaultRestoreForm f = new VaultRestoreForm(vault))
            {
                if (f.ShowDialog(this) != DialogResult.OK || f.Picked == null) return;
                password = f.Password;
                snap = f.Picked;
            }
            if (snap.Size > 0 && dst.Size < snap.Size)
            {
                Info("The drive (" + Util.Size(dst.Size) + ") is smaller than the backed-up drive (" + Util.Size(snap.Size) +
                     "). Restore onto a drive at least as big.");
                return;
            }
            string details =
                "VAULT:  " + vault + "\r\n" +
                "BACKUP: " + snap + "\r\n\r\n" +
                "TO:        " + dst + "\r\n\r\n" +
                "Everything on the TO drive will be permanently erased and replaced by the drive as it was in that backup.";
            if (!DiskGate.Confirm(this, dst, "Disk " + dst.Number + " will be completely erased.", details, null)) return;
            StartOp(delegate(Job j)
            {
                j.Note("Source", vault + "  [vault backup " + snap.ShortId + ", " + snap.Time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "]");
                j.Note("Target", "Disk " + dst.Number + " - " + dst.Name + " - SN " + dst.Serial + " - " + Util.Size(dst.Size));
                VaultRestoreWork(j, vault, password, snap, dst, verify);
            });
        }

        private static void VaultRestoreWork(Job job, string vault, string password, VaultSnapshot snap, DiskInfo dst, bool verify)
        {
            job.Begin("Checking the vault and the drive", 0);
            CheckUnchanged(dst, "destination");
            string exe = Restic.Ensure(job);
            long length = Restic.ImageSize(job, exe, vault, password, snap);
            if (length <= 0 || length % 512 != 0)
                throw new IOException("The backup in the vault is not a whole-drive image. Nothing was erased.");
            if (dst.SectorSize > 512 && length % dst.SectorSize != 0)
                throw new IOException("This backup does not fit the " + dst.SectorSize + "-byte sectors of the destination drive. Nothing was erased.");
            PreflightDest(dst, length);
            job.Log("Vault backup " + snap.ShortId + ": " + Util.Size(length) + ". The destination can be opened for writing and is big enough.");
            using (PipeReader input = Restic.Dump(exe, vault, password, snap))
            {
                input.ImageLength = length;
                Guarded(job, delegate { WriteDisk(job, input, length, dst, verify, false, "the vault", null); });
            }
            StringBuilder sum = new StringBuilder("The vault backup from " + snap.Time.ToString("d MMM yyyy HH:mm", CultureInfo.InvariantCulture) +
                                                  " was restored onto disk " + dst.Number + ".");
            if (verify) sum.Append("\r\n\r\nChecked: everything read back from the drive matches what the vault sent.");
            string grown = GrowLastPartition(job, dst, length);
            if (grown != null) sum.Append("\r\n\r\n").Append(grown);
            job.Summary = sum.ToString();
        }
    }
}
