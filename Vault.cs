using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // ------------------------------------------------------------------------------------
    //  Encrypted vault backups, powered by restic (https://restic.net, BSD-2-Clause, free to redistribute).
    //
    //  A "vault" is a restic repository folder (on a USB drive, a second disk or a network share). Every backup of a
    //  drive is fed to restic as one raw disk image through stdin; restic splits it into content-defined chunks,
    //  stores each chunk ONCE (so a second backup only stores what changed), compresses it (zstd) and encrypts it
    //  (AES-256 + Poly1305) with a key protected by the vault password. Restores read the image back with
    //  "restic dump" and write it to the target disk with DriveCloner's normal disk writer.
    //
    //  restic.exe is a single static Go program: it runs in full Windows and in WinPE without installing anything.
    //  DriveCloner looks for it next to DriveCloner.exe (the rescue USB builder copies it there), else downloads the
    //  latest release from GitHub and checks it against GitHub's published SHA-256.
    //  The password is passed only through the RESTIC_PASSWORD environment variable of the child process - never on
    //  a command line, in the log or on disk.
    // ------------------------------------------------------------------------------------

    internal sealed class VaultSnapshot
    {
        public string Id = "", ShortId = "", File = "", Host = "";
        public DateTime Time;
        public List<string> Tags = new List<string>();
        public long Size = -1;

        public string DiskLabel
        {
            get
            {
                foreach (string t in Tags)
                    if (t.StartsWith("drive:", StringComparison.Ordinal)) return t.Substring(6).Replace('_', ' ');
                return File.TrimStart('/');
            }
        }

        public override string ToString()
        {
            return Time.ToString("ddd d MMM yyyy  HH:mm", CultureInfo.InvariantCulture) + "   -   " + DiskLabel +
                   (Size > 0 ? "  (" + Util.Size(Size) + ")" : "") + "   [" + ShortId + "]";
        }
    }

    internal static class Restic
    {
        public const string ExeName = "restic.exe";
        private const string LatestApi = "https://api.github.com/repos/restic/restic/releases/latest";
        private const string DownloadPrefix = "https://github.com/restic/restic/releases/download/";

        // ---- finding / fetching restic.exe ----

        private static string AppDir()
        {
            try { return Path.GetDirectoryName(Application.ExecutablePath) ?? "."; } catch (Exception) { return "."; }
        }

        private static string TempDir()
        {
            return Path.Combine(Path.GetTempPath(), "DriveCloner");
        }

        public static string Find()
        {
            foreach (string dir in new string[] { AppDir(), Path.Combine(AppDir(), "tools"), TempDir() })
            {
                string p = Path.Combine(dir, ExeName);
                if (File.Exists(p)) return p;
            }
            return null;
        }

        // restic's name for this PC's processor.
        private static string Arch()
        {
            string a = (Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432") ??
                        Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "").ToUpperInvariant();
            if (a == "ARM64") return "arm64";
            if (a == "AMD64" || a == "X64" || Environment.Is64BitOperatingSystem) return "amd64";
            return "386";
        }

        public static string Ensure(Job job)
        {
            string have = Find();
            if (have != null)
            {
                job.Log("Using " + have + ".");
                return have;
            }
            job.Begin("Downloading restic (the vault engine)", 0);
            job.Log("restic.exe is not next to DriveCloner.exe - downloading the latest release from GitHub...");
            string json;
            try
            {
                Ventoy.PrepareNetwork();
                json = Ventoy.HttpGetString(LatestApi);
            }
            catch (Exception ex)
            {
                throw new IOException("restic.exe (the program that makes encrypted vault backups) was not found next to DriveCloner.exe, " +
                    "and it could not be downloaded (" + Reconnect0(ex.Message) + ").\r\n\r\nConnect to the internet, or put restic.exe " +
                    "(from github.com/restic/restic/releases, the windows_" + Arch() + " zip) next to DriveCloner.exe.");
            }
            Match m = Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"([^\"]+/restic_[0-9.]+_windows_" + Arch() + "\\.zip)\"");
            if (!m.Success || !m.Groups[1].Value.StartsWith(DownloadPrefix, StringComparison.Ordinal))
                throw new IOException("The latest restic release has no Windows " + Arch() + " download. Put restic.exe next to DriveCloner.exe by hand.");
            string url = m.Groups[1].Value;
            string name = url.Substring(url.LastIndexOf('/') + 1);

            // Next to DriveCloner.exe when possible (so the next rescue USB build takes it along), else %TEMP%.
            string dir = AppDir();
            try { string probe = Path.Combine(dir, ".write-test"); File.WriteAllText(probe, ""); File.Delete(probe); }
            catch (Exception) { dir = TempDir(); }
            Directory.CreateDirectory(dir);
            string zip = Path.Combine(TempDir(), name);
            Directory.CreateDirectory(TempDir());
            job.Log("Downloading " + url);
            Ventoy.HttpDownload(url, zip, job, "Downloading restic", null);
            try
            {
                string actual = Ventoy.Sha256(zip, job, "Checking the download");
                string listed = Ventoy.DigestFor(json, name);
                if (listed != null && listed != actual)
                    throw new IOException("The restic download does not match the checksum GitHub publishes for it - not used.");
                if (listed == null) job.Log("(GitHub listed no checksum for " + name + "; SHA-256 " + actual + ")");
                string exe = Path.Combine(dir, ExeName);
                using (ZipArchive za = ZipFile.OpenRead(zip))
                {
                    ZipArchiveEntry entry = null;
                    foreach (ZipArchiveEntry e in za.Entries)
                        if (e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) { entry = e; break; }
                    if (entry == null) throw new IOException("The restic download has no program inside.");
                    string tmp = exe + ".part";
                    entry.ExtractToFile(tmp, true);
                    if (File.Exists(exe)) File.Delete(exe);
                    File.Move(tmp, exe);
                }
                job.Log("restic saved as " + exe + ".");
                return exe;
            }
            finally
            {
                try { File.Delete(zip); } catch (Exception) { }
            }
        }

        private static string Reconnect0(string s)
        {
            int i = s.IndexOfAny(new char[] { '\r', '\n' });
            return i < 0 ? s : s.Substring(0, i);
        }

        // ---- the vault folder ----

        public static bool IsRepo(string folder)
        {
            try
            {
                return !string.IsNullOrEmpty(folder) && File.Exists(Path.Combine(folder, "config")) &&
                       Directory.Exists(Path.Combine(folder, "keys")) && Directory.Exists(Path.Combine(folder, "data"));
            }
            catch (Exception) { return false; }
        }

        // The Restore tab's Browse picks the vault's "config" file; a typed folder works too. null = not a vault.
        public static string RepoFromPick(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                if (Directory.Exists(path) && IsRepo(path)) return path.TrimEnd('\\');
                if (string.Equals(Path.GetFileName(path), "config", StringComparison.OrdinalIgnoreCase))
                {
                    string folder = Path.GetDirectoryName(path);
                    if (IsRepo(folder)) return folder;
                }
            }
            catch (Exception) { }
            return null;
        }

        // ---- running restic ----

        private static ProcessStartInfo Info(string exe, string repo, string password, string args)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.EnvironmentVariables["RESTIC_REPOSITORY"] = repo;
            psi.EnvironmentVariables["RESTIC_PASSWORD"] = password;
            psi.EnvironmentVariables["RESTIC_CACHE_DIR"] = Path.Combine(TempDir(), "restic-cache");
            psi.EnvironmentVariables["RESTIC_PROGRESS_FPS"] = "0.2";
            // WinPE has no user profile folders; restic only needs a writable TEMP.
            psi.EnvironmentVariables["TMP"] = Path.GetTempPath();
            psi.EnvironmentVariables["TEMP"] = Path.GetTempPath();
            return psi;
        }

        private static void Kill(Process p)
        {
            try { if (!p.HasExited) p.Kill(); } catch (Exception) { }
        }

        // Runs a short restic command, returns its exit code; stdout/stderr collected.
        public static int Run(Job job, string exe, string repo, string password, string args, StringBuilder stdout, StringBuilder stderr)
        {
            using (Process p = Process.Start(Info(exe, repo, password, args)))
            {
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (stdout) stdout.AppendLine(e.Data); };
                p.BeginErrorReadLine();
                p.BeginOutputReadLine();
                while (!p.WaitForExit(300))
                {
                    if (job != null && job.CancelRequested) { Kill(p); p.WaitForExit(5000); job.ThrowIfCancelled(); }
                }
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        // restic's documented exit codes, in words.
        public static string Explain(int code, StringBuilder stderr)
        {
            string tail = Proc.Tail(stderr, 3);
            switch (code)
            {
                case 10: return "There is no vault in that folder.";
                case 11: return "The vault is locked by another backup that is running (or crashed). If none is running, wait 30 minutes or " +
                                "run \"restic unlock\" on it." + (tail.Length > 0 ? "\r\n\r\n" + tail : "");
                case 12: return "Wrong password for this vault.";
                case 130: return "Stopped.";
            }
            return "restic stopped with code " + code + (tail.Length > 0 ? ":\r\n\r\n" + tail : ".");
        }

        public static void Init(Job job, string exe, string repo, string password)
        {
            job.Begin("Creating the vault", 0);
            StringBuilder o = new StringBuilder(), e = new StringBuilder();
            int rc = Run(job, exe, repo, password, "init --repository-version 2", o, e);
            if (rc != 0) throw new IOException("The vault could not be created in " + repo + ". " + Explain(rc, e));
            job.Log("Created a new encrypted vault in " + repo + ".");
        }

        // Fails fast on a wrong password / unreadable vault, before reading a whole drive.
        public static void Unlock(Job job, string exe, string repo, string password)
        {
            job.Begin("Opening the vault", 0);
            StringBuilder o = new StringBuilder(), e = new StringBuilder();
            int rc = Run(job, exe, repo, password, "cat config", o, e);
            if (rc != 0) throw new IOException(Explain(rc, e));
        }

        public static void Check(Job job, string exe, string repo, string password)
        {
            job.Begin("Checking the vault", 0);
            job.Log("Checking the vault's structure (restic check)...");
            StringBuilder o = new StringBuilder(), e = new StringBuilder();
            int rc = Run(job, exe, repo, password, "check", o, e);
            if (rc != 0) throw new IOException("The vault check found a problem. " + Explain(rc, e) + "\r\n\r\n" + Proc.Tail(o, 5));
            job.Log("Vault check passed.");
        }

        // Feeds the whole disk (src, already snapshot-wrapped if needed) to "restic backup --stdin". Returns the snapshot id.
        public static string Backup(Job job, string exe, string repo, string password, IBlockIO src, long length,
                                    string fileName, IList<string> tags, bool skipBad, out long added)
        {
            added = -1;
            StringBuilder args = new StringBuilder("backup --stdin --stdin-filename \"" + fileName + "\" --host DriveCloner --compression auto --json");
            foreach (string t in tags) args.Append(" --tag \"").Append(t).Append('"');
            ProcessStartInfo psi = Info(exe, repo, password, args.ToString());
            psi.RedirectStandardInput = true;
            StringBuilder stderr = new StringBuilder();
            string summary = null;
            using (Process p = Process.Start(psi))
            {
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null && e.Data.IndexOf("\"message_type\":\"summary\"", StringComparison.Ordinal) >= 0) summary = e.Data;
                };
                p.BeginErrorReadLine();
                p.BeginOutputReadLine();
                bool ok = false;
                try
                {
                    using (PipeWriter pipe = new PipeWriter(p))
                    {
                        CopyEngine.Copy(job, src, pipe, length, false, skipBad, null, false);
                    }
                    ok = true;
                }
                catch (IOException ex)
                {
                    Thread.Sleep(500);
                    if (p.HasExited && p.ExitCode != 0)
                        throw new IOException("The vault stopped taking the backup. " + Explain(p.ExitCode, stderr), ex);
                    throw;
                }
                finally
                {
                    if (!ok) { Kill(p); p.WaitForExit(5000); }
                }
                job.Begin("Finishing the vault backup (saving its index)", 0);
                while (!p.WaitForExit(500))
                {
                    if (job.CancelRequested) { Kill(p); job.ThrowIfCancelled(); }
                }
                p.WaitForExit();
                if (p.ExitCode != 0) throw new IOException(Explain(p.ExitCode, stderr));
            }
            string id = null;
            if (summary != null)
            {
                Match m = Regex.Match(summary, "\"snapshot_id\"\\s*:\\s*\"([0-9a-f]+)\"");
                if (m.Success) id = m.Groups[1].Value;
                Match a = Regex.Match(summary, "\"data_added\"\\s*:\\s*(\\d+)");
                if (a.Success) long.TryParse(a.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out added);
            }
            return id ?? "";
        }

        public static List<VaultSnapshot> Snapshots(Job job, string exe, string repo, string password)
        {
            StringBuilder o = new StringBuilder(), e = new StringBuilder();
            int rc = Run(job, exe, repo, password, "snapshots --json --tag drivecloner", o, e);
            if (rc != 0) throw new IOException(Explain(rc, e));
            return ParseSnapshots(o.ToString());
        }

        public static List<VaultSnapshot> ParseSnapshots(string json)
        {
            List<VaultSnapshot> list = new List<VaultSnapshot>();
            string[] parts = Regex.Split(json, "(?=\\{\"time\")");
            foreach (string part in parts)
            {
                Match id = Regex.Match(part, "\"id\"\\s*:\\s*\"([0-9a-f]{64})\"");
                Match time = Regex.Match(part, "^\\{\"time\"\\s*:\\s*\"([^\"]+)\"");
                if (!id.Success || !time.Success) continue;
                VaultSnapshot s = new VaultSnapshot();
                s.Id = id.Groups[1].Value;
                Match sh = Regex.Match(part, "\"short_id\"\\s*:\\s*\"([0-9a-f]+)\"");
                s.ShortId = sh.Success ? sh.Groups[1].Value : s.Id.Substring(0, 8);
                DateTime t;
                if (DateTime.TryParse(time.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out t))
                    s.Time = t.ToLocalTime();
                Match paths = Regex.Match(part, "\"paths\"\\s*:\\s*\\[\\s*\"([^\"]*)\"");
                if (paths.Success) s.File = paths.Groups[1].Value.Replace("\\\\", "\\");
                Match host = Regex.Match(part, "\"hostname\"\\s*:\\s*\"([^\"]*)\"");
                if (host.Success) s.Host = host.Groups[1].Value;
                Match tags = Regex.Match(part, "\"tags\"\\s*:\\s*\\[([^\\]]*)\\]");
                if (tags.Success)
                    foreach (Match t1 in Regex.Matches(tags.Groups[1].Value, "\"([^\"]*)\"")) s.Tags.Add(t1.Groups[1].Value);
                Match size = Regex.Match(part, "\"total_bytes_processed\"\\s*:\\s*(\\d+)");
                if (size.Success) long.TryParse(size.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out s.Size);
                list.Add(s);
            }
            list.Sort(delegate(VaultSnapshot a, VaultSnapshot b) { return b.Time.CompareTo(a.Time); });
            return list;
        }

        // Size of the disk image stored in a snapshot (needed before writing it to a disk).
        public static long ImageSize(Job job, string exe, string repo, string password, VaultSnapshot snap)
        {
            StringBuilder o = new StringBuilder(), e = new StringBuilder();
            int rc = Run(job, exe, repo, password, "ls --json " + snap.Id, o, e);
            if (rc != 0) throw new IOException(Explain(rc, e));
            foreach (string line in o.ToString().Split('\n'))
            {
                if (line.IndexOf("\"type\":\"file\"", StringComparison.Ordinal) < 0) continue;
                Match path = Regex.Match(line, "\"path\"\\s*:\\s*\"([^\"]+)\"");
                Match size = Regex.Match(line, "\"size\"\\s*:\\s*(\\d+)");
                if (!size.Success) continue;
                if (path.Success && snap.File.Length > 0 && path.Groups[1].Value != snap.File) continue;
                if (path.Success) snap.File = path.Groups[1].Value;
                return long.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture);
            }
            throw new IOException("That vault backup holds no drive image.");
        }

        // Streams the disk image out of the vault. Dispose the reader to stop restic.
        public static PipeReader Dump(string exe, string repo, string password, VaultSnapshot snap)
        {
            ProcessStartInfo psi = Info(exe, repo, password, "dump " + snap.Id + " \"" + snap.File + "\"");
            return new PipeReader(Process.Start(psi));
        }
    }

    // CopyEngine target that writes sequentially into restic's stdin.
    internal sealed class PipeWriter : IBlockIO
    {
        private readonly Process process;
        private readonly Stream stdin;
        private long pos;

        public PipeWriter(Process p)
        {
            process = p;
            stdin = p.StandardInput.BaseStream;
        }

        public long Length { get { return pos; } }
        public int Read(long offset, byte[] buffer, int count) { throw new NotSupportedException(); }

        public void Write(long offset, byte[] buffer, int count)
        {
            if (offset != pos) throw new InvalidOperationException("The vault takes the drive in order only.");
            if (process.HasExited) throw new IOException("The vault program (restic) stopped.");
            stdin.Write(buffer, 0, count);
            pos += count;
        }

        public void Flush() { try { stdin.Flush(); } catch (IOException) { } }

        public void Dispose()
        {
            try { stdin.Close(); } catch (Exception) { }
        }
    }

    // CopyEngine source that reads restic's "dump" output. Reads are sequential, except that the disk writer copies the
    // first 4 MB (partition table) LAST - so that block is kept in memory when it streams past.
    internal sealed class PipeReader : IBlockIO
    {
        private readonly Process process;
        private readonly Stream stdout;
        private readonly StringBuilder stderr = new StringBuilder();
        private readonly byte[] head = new byte[CopyEngine.Chunk];
        private int headLen;
        private long pos;
        public long ImageLength = -1;

        public PipeReader(Process p)
        {
            process = p;
            stdout = p.StandardOutput.BaseStream;
            p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };
            p.BeginErrorReadLine();
        }

        public long Length { get { return ImageLength; } }

        private int Fill(byte[] buffer, int at, int count)
        {
            int total = 0;
            while (total < count)
            {
                int got = stdout.Read(buffer, at + total, count - total);
                if (got <= 0) break;
                total += got;
            }
            return total;
        }

        private IOException Ended()
        {
            process.WaitForExit(5000);
            int code = process.HasExited ? process.ExitCode : -1;
            return new IOException("The vault stopped sending the drive image at byte " + pos + ". " +
                                   (code > 0 ? Restic.Explain(code, stderr) : "restic ended early."));
        }

        public int Read(long offset, byte[] buffer, int count)
        {
            if (offset + count <= headLen)
            {
                Buffer.BlockCopy(head, (int)offset, buffer, 0, count);
                return count;
            }
            if (offset < pos) throw new IOException("The vault can only be read in order (asked for byte " + offset + ", at " + pos + ").");
            byte[] skip = new byte[256 * 1024];
            while (pos < offset)
            {
                int want = (int)Math.Min(skip.Length, offset - pos);
                int got = Fill(skip, 0, want);
                if (got <= 0) throw Ended();
                Keep(skip, got);
                pos += got;
            }
            int n = Fill(buffer, 0, count);
            if (n < count && pos + n < ImageLength) throw Ended();
            Keep(buffer, n);
            pos += n;
            return n;
        }

        // Remember whatever passes through the first 4 MB.
        private void Keep(byte[] data, int count)
        {
            if (pos >= head.Length) return;
            int n = (int)Math.Min(count, head.Length - pos);
            Buffer.BlockCopy(data, 0, head, (int)pos, n);
            headLen = (int)Math.Max(headLen, pos + n);
        }

        public void Write(long offset, byte[] buffer, int count) { throw new NotSupportedException(); }
        public void Flush() { }

        public void Dispose()
        {
            try { if (!process.HasExited) process.Kill(); } catch (Exception) { }
            try { process.Dispose(); } catch (Exception) { }
        }
    }

    // ---- dialogs ----

    // Asks for the vault password. create=true: a new vault (type twice, with the "can't be recovered" warning).
    internal sealed class VaultPasswordForm : Form
    {
        private readonly TextBox txtPass = new TextBox();
        private readonly TextBox txtAgain = new TextBox();
        private readonly Label status = new Label();
        private readonly bool create;
        public string Password { get { return txtPass.Text; } }

        public VaultPasswordForm(string vault, bool create)
        {
            this.create = create;
            Text = create ? "DriveCloner - New encrypted vault" : "DriveCloner - Vault password";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(480, create ? 268 : 196);

            Label l0 = new Label();
            l0.Text = (create ? "A new vault will be created in:" : "Vault:") + "\r\n" + vault;
            l0.SetBounds(14, 12, 452, 36);

            Label l1 = new Label(); l1.Text = "Password:"; l1.SetBounds(14, 60, 110, 18);
            txtPass.SetBounds(128, 57, 338, 23); txtPass.UseSystemPasswordChar = true;
            Label l2 = new Label(); l2.Text = "Type it again:"; l2.SetBounds(14, 92, 110, 18);
            txtAgain.SetBounds(128, 89, 338, 23); txtAgain.UseSystemPasswordChar = true;
            l2.Visible = create; txtAgain.Visible = create;

            CheckBox show = new FluentCheck();
            show.Text = "Show the password";
            show.SetBounds(128, create ? 118 : 86, 338, 20);
            show.CheckedChanged += delegate { txtPass.UseSystemPasswordChar = !show.Checked; txtAgain.UseSystemPasswordChar = !show.Checked; };

            status.SetBounds(14, create ? 146 : 114, 452, create ? 72 : 36);
            if (create)
            {
                status.ForeColor = Theme.Warn;
                status.Text = "Write this password down and keep it safe. The vault is encrypted with it: without it NOBODY - not you, " +
                              "not DriveCloner - can open or restore these backups. DriveCloner never saves it.";
            }
            else
            {
                status.ForeColor = Theme.Sub;
                status.Text = "The password this vault was created with.";
            }

            Button ok = new FluentButton(); ok.Text = create ? "Create vault" : "Open"; ((FluentButton)ok).Primary = true;
            ok.SetBounds(238, create ? 228 : 156, 140, 30);
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.SetBounds(386, create ? 228 : 156, 80, 30);
            cancel.DialogResult = DialogResult.Cancel;
            ok.Click += delegate { if (Valid()) DialogResult = DialogResult.OK; };

            Controls.AddRange(new Control[] { l0, l1, txtPass, l2, txtAgain, show, status, ok, cancel });
            AcceptButton = ok; CancelButton = cancel;
            Theme.Apply(this);
        }

        private bool Valid()
        {
            if (txtPass.Text.Length == 0) { Say("Type the password."); return false; }
            if (!create) return true;
            if (txtPass.Text.Length < 8) { Say("Use at least 8 characters - a few words you can remember are best."); return false; }
            if (txtPass.Text != txtAgain.Text) { Say("The two passwords are not the same."); return false; }
            return true;
        }

        private void Say(string text)
        {
            status.ForeColor = Theme.Bad;
            status.Text = text;
        }
    }

    // Restore from a vault: password, list of backups (newest first), pick one.
    internal sealed class VaultRestoreForm : Form
    {
        private readonly string vault;
        private readonly TextBox txtPass = new TextBox();
        private readonly ListBox list = new ListBox();
        private readonly Label status = new Label();
        private readonly Button btnList = new FluentButton();
        private readonly Button ok = new FluentButton();
        public string Password { get { return txtPass.Text; } }
        public VaultSnapshot Picked { get { return list.SelectedItem as VaultSnapshot; } }

        public VaultRestoreForm(string vault)
        {
            this.vault = vault;
            Text = "DriveCloner - Restore from an encrypted vault";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(560, 360);

            Label l0 = new Label(); l0.Text = "Vault:  " + vault; l0.SetBounds(14, 12, 532, 18);
            Label l1 = new Label(); l1.Text = "Password:"; l1.SetBounds(14, 42, 80, 18);
            txtPass.SetBounds(96, 39, 300, 23); txtPass.UseSystemPasswordChar = true;
            btnList.Text = "Show backups"; btnList.SetBounds(406, 37, 140, 27);
            btnList.Click += delegate { LoadList(); };

            Label l2 = new Label(); l2.Text = "Backups in this vault (newest first) - pick the one to put back:"; l2.SetBounds(14, 74, 532, 18);
            list.SetBounds(14, 94, 532, 186);
            list.IntegralHeight = false;
            list.SelectedIndexChanged += delegate { ok.Enabled = list.SelectedItem != null; };
            list.DoubleClick += delegate { if (ok.Enabled) DialogResult = DialogResult.OK; };

            status.SetBounds(14, 286, 532, 32); status.ForeColor = Theme.Sub;
            status.Text = "Type the vault's password and press Show backups.";

            ok.Text = "Restore this one"; ((FluentButton)ok).Primary = true; ok.SetBounds(318, 322, 140, 30); ok.Enabled = false;
            ok.DialogResult = DialogResult.OK;
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.SetBounds(466, 322, 80, 30); cancel.DialogResult = DialogResult.Cancel;

            Controls.AddRange(new Control[] { l0, l1, txtPass, btnList, l2, list, status, ok, cancel });
            AcceptButton = btnList; CancelButton = cancel;
            Theme.Apply(this);
        }

        public void ShowList(List<VaultSnapshot> snaps)
        {
            list.Items.Clear();
            foreach (VaultSnapshot s in snaps) list.Items.Add(s);
            if (list.Items.Count > 0) list.SelectedIndex = 0;
        }

        private void LoadList()
        {
            if (txtPass.Text.Length == 0) { status.ForeColor = Theme.Bad; status.Text = "Type the password first."; return; }
            string pw = txtPass.Text;
            btnList.Enabled = false;
            status.ForeColor = Theme.Sub;
            status.Text = "Opening the vault...";
            Thread t = new Thread(delegate()
            {
                List<VaultSnapshot> snaps = null;
                string error = null;
                try
                {
                    Job j = new Job();
                    string exe = Restic.Ensure(j);
                    snaps = Restic.Snapshots(j, exe, vault, pw);
                }
                catch (Exception ex) { error = ex.Message; }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        btnList.Enabled = true;
                        if (error != null) { status.ForeColor = Theme.Bad; status.Text = error; return; }
                        ShowList(snaps);
                        status.ForeColor = Theme.Sub;
                        status.Text = snaps.Count == 0 ? "This vault has no DriveCloner backups yet."
                                                       : snaps.Count + " backup(s). Each one restores the WHOLE drive as it was then.";
                        if (snaps.Count > 0) AcceptButton = ok;
                    });
                }
                catch (Exception) { }
            });
            t.IsBackground = true;
            t.Start();
        }
    }
}
