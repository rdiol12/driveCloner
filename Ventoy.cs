using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Management;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

namespace DriveCloner
{
    internal static class Ventoy
    {
        private const string LatestApi = "https://api.github.com/repos/ventoy/Ventoy/releases/latest";
        private const string DownloadPrefix = "https://github.com/ventoy/Ventoy/releases/download/";

        public static string AppDirOverride = null;

        public static string AppDir
        {
            get
            {
                string dir = AppDirOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveCloner");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        private static string VentoyRoot { get { return Path.Combine(AppDir, "ventoy"); } }

        public static string FindInstaller()
        {
            if (!Directory.Exists(VentoyRoot)) return null;
            string[] found = Directory.GetFiles(VentoyRoot, "Ventoy2Disk.exe", SearchOption.AllDirectories);
            return found.Length > 0 ? found[0] : null;
        }

        private const string Advice = "\r\n\r\nOn a PC with internet, download the Windows zip from https://www.ventoy.net and then use " +
            "\"No internet on this PC? Use a Ventoy zip I already downloaded\" on the multi-boot tab.";

        public static string InstalledVersion(string exe)
        {
            Match m = Regex.Match(Path.GetFileName(Path.GetDirectoryName(exe)) ?? "", "^ventoy-([0-9][0-9A-Za-z.\\-]*)$", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        public static int CompareVersions(string a, string b)
        {
            string[] x = Regex.Split(a ?? "", "[^0-9]+"), y = Regex.Split(b ?? "", "[^0-9]+");
            for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
            {
                long xi = 0, yi = 0;
                if (i < x.Length) long.TryParse(x[i], NumberStyles.None, CultureInfo.InvariantCulture, out xi);
                if (i < y.Length) long.TryParse(y[i], NumberStyles.None, CultureInfo.InvariantCulture, out yi);
                if (xi != yi) return xi < yi ? -1 : 1;
            }
            return 0;
        }

        public static string Ensure(Job job)
        {
            string exe = FindInstaller();
            if (exe != null)
            {
                string have = InstalledVersion(exe);
                string latest = null;
                job.Begin("Checking for a newer Ventoy", 0);
                try
                {
                    PrepareNetwork();
                    latest = LatestVersion();
                }
                catch (Exception ex)
                {
                    job.Log("Could not check for a newer Ventoy (" + ex.Message + ").");
                }
                if (latest == null || have == null || CompareVersions(latest, have) <= 0)
                {
                    job.Log("Using Ventoy " + (have ?? "") + " from " + Path.GetDirectoryName(exe) +
                            (latest != null && have != null ? " - the latest version." : "."));
                    return exe;
                }
                job.Log("Ventoy " + latest + " is out (this PC has " + have + ") - downloading it.");
                try
                {
                    return Download(job);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    exe = FindInstaller();
                    if (exe == null) throw;
                    job.Log("The update failed (" + ex.Message.Split('\r')[0] + ") - using Ventoy " + have + " instead.");
                    return exe;
                }
            }
            return Download(job);
        }

        private static string Download(Job job)
        {
            string exe;
            job.Begin("Looking up the latest Ventoy release", 0);
            PrepareNetwork();

            string json = null;
            string zipUrl = null;
            try
            {
                json = HttpGetString(LatestApi);
                Match m = Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"([^\"]+-windows\\.zip)\"");
                if (m.Success && m.Groups[1].Value.StartsWith(DownloadPrefix, StringComparison.Ordinal))
                    zipUrl = m.Groups[1].Value;
            }
            catch (Exception ex)
            {
                job.Log("GitHub's release list did not answer (" + ex.Message + ") - trying the direct link.");
            }
            if (zipUrl == null)
            {
                json = null;
                try { zipUrl = LatestByRedirect(); }
                catch (Exception ex)
                {
                    throw new IOException("Could not reach GitHub to download Ventoy (" + ex.Message + ")." + Advice);
                }
            }

            string zipName = zipUrl.Substring(zipUrl.LastIndexOf('/') + 1);
            string zipPath = Path.Combine(AppDir, zipName);
            job.Log("Downloading " + zipUrl);
            job.Begin("Downloading Ventoy", 0);
            try
            {
                HttpDownload(zipUrl, zipPath, job, "Downloading Ventoy", null);
            }
            catch (WebException ex)
            {
                throw new IOException("The Ventoy download failed (" + ex.Message + ")." + Advice);
            }

            string actual = Sha256(zipPath);
            job.Log("SHA-256 of the download: " + actual);

            string listed = json != null ? DigestFor(json, zipName) : null;
            string source = "GitHub's release list";
            if (listed == null)
            {
                listed = PublishedSha256(zipUrl, zipName);
                source = "Ventoy's sha256.txt";
            }
            if (listed != null && listed != actual)
            {
                try { File.Delete(zipPath); } catch (Exception) { }
                throw new IOException("The downloaded Ventoy zip does not match the checksum in " + source + ". It was deleted - try again.");
            }
            job.Log(listed != null
                ? "Checksum matches the one in " + source + "."
                : "WARNING: no published checksum could be fetched to compare with; the file came over HTTPS from Ventoy's GitHub page.");

            try
            {
                exe = Unpack(zipPath);
            }
            catch (InvalidDataException)
            {
                try { File.Delete(zipPath); } catch (Exception) { }
                throw new IOException("The Ventoy download is damaged (not a valid zip). It was deleted - try again." + Advice);
            }
            job.Log("Ventoy unpacked to " + Path.GetDirectoryName(exe));
            return exe;
        }

        private static string LatestVersion()
        {
            HttpWebRequest r = Request("https://github.com/ventoy/Ventoy/releases/latest");
            r.AllowAutoRedirect = false;
            r.Timeout = 15000;
            using (HttpWebResponse resp = (HttpWebResponse)r.GetResponse())
            {
                string location = resp.Headers["Location"] ?? "";
                Match m = Regex.Match(location, "/releases/tag/v?([0-9][0-9A-Za-z.\\-]*)$");
                if (!m.Success) throw new IOException("GitHub gave an unexpected answer");
                return m.Groups[1].Value;
            }
        }

        private static string LatestByRedirect()
        {
            string version = LatestVersion();
            return DownloadPrefix + "v" + version + "/ventoy-" + version + "-windows.zip";
        }

        private static string PublishedSha256(string fileUrl, string fileName)
        {
            try
            {
                string text = HttpGetString(fileUrl.Substring(0, fileUrl.LastIndexOf('/') + 1) + "sha256.txt");
                Match m = Regex.Match(text, "(?im)^\\s*([0-9a-f]{64})\\s+\\*?" + Regex.Escape(fileName) + "\\s*$");
                return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
            }
            catch (Exception) { return null; }
        }

        public static string FindDataDrive(int diskNumber)
        {
            return FindLabelled(diskNumber, "Ventoy");
        }

        private const string WimPluginUrl = "https://github.com/ventoy/wimiso/releases/latest/download/ventoy_wimboot.img";
        private const string WimPluginV10 = "05e3aadd3374737546a8545c29405933cff5325b0e26cc605da942bf41a93137";

        public static string EnsureWimPlugin(Job job, string root)
        {
            string folder = Path.Combine(root, "ventoy");
            string target = Path.Combine(folder, "ventoy_wimboot.img");
            if (File.Exists(target)) return null;
            try
            {
                Directory.CreateDirectory(folder);
                PrepareNetwork();
                job.Log("Downloading Ventoy's WIM plugin: " + WimPluginUrl);
                HttpDownload(WimPluginUrl, target, job, "Downloading Ventoy's WIM plugin", root);
                string actual = Sha256(target, null, null);
                job.Log(actual == WimPluginV10
                    ? "WIM plugin installed (checksum matches the published v1.0 file)."
                    : "WIM plugin installed (SHA-256 " + actual + ").");
                return null;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return "Ventoy's WIM plugin could not be downloaded (" + ex.Message + "). Without it the .wim files will not start from the menu.";
            }
        }

        public static string FindLabelled(int diskNumber, string label)
        {
            DiskInfo d = Inventory.Find(diskNumber);
            if (d == null) return null;
            foreach (PartInfo p in d.Parts)
                if (p.Letter != '\0' && string.Equals(p.Label, label, StringComparison.OrdinalIgnoreCase))
                    return p.Letter + ":\\";
            return null;
        }

        public static string WaitForLabelled(int diskNumber, string label)
        {
            for (int i = 0; i < 8; i++)
            {
                try
                {
                    string root = FindLabelled(diskNumber, label);
                    if (root != null) return root;
                }
                catch (Exception) { }
                Thread.Sleep(1500);
            }
            return null;
        }

        public static string Unpack(string zipPath)
        {
            if (Directory.Exists(VentoyRoot)) Directory.Delete(VentoyRoot, true);
            Directory.CreateDirectory(VentoyRoot);
            ZipFile.ExtractToDirectory(zipPath, VentoyRoot);
            string exe = FindInstaller();
            if (exe == null)
                throw new IOException("That zip does not contain Ventoy2Disk.exe - is it the Windows download of Ventoy?");
            return exe;
        }

        public static void Install(Job job, string exe, int diskNumber, bool gpt, bool secureBoot, long reserveMb)
        {
            string dir = Path.GetDirectoryName(exe);
            string[] stale = { "cli_done.txt", "cli_percent.txt", "cli_log.txt" };
            foreach (string name in stale)
            {
                try { File.Delete(Path.Combine(dir, name)); } catch (Exception) { }
            }

            string args = "VTOYCLI /I /PhyDrive:" + diskNumber.ToString(CultureInfo.InvariantCulture);
            if (gpt) args += " /GPT";
            if (!secureBoot) args += " /NOSB";
            args += " /NOUSBCheck";
            if (reserveMb > 0) args += " /R:" + reserveMb.ToString(CultureInfo.InvariantCulture);
            job.Log("Running: Ventoy2Disk.exe " + args);

            job.Cancelable = false;
            job.ShowBytes = false;
            job.Begin("Installing Ventoy", 100);

            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.WorkingDirectory = dir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            int exitCode;
            using (Process p = Process.Start(psi))
            {
                Stopwatch watch = Stopwatch.StartNew();
                while (!p.WaitForExit(500))
                {
                    if (watch.Elapsed.TotalMinutes > 20)
                    {
                        try { p.Kill(); } catch (Exception) { }
                        throw new IOException("Ventoy did not finish within 20 minutes and was stopped.");
                    }
                    string pct = ReadTrimmed(Path.Combine(dir, "cli_percent.txt"));
                    int value;
                    if (pct != null && int.TryParse(pct, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                        job.SetDone(Math.Max(0, Math.Min(100, value)));
                }
                exitCode = p.ExitCode;
            }

            string done = ReadTrimmed(Path.Combine(dir, "cli_done.txt"));
            if (done == "0")
            {
                job.SetDone(100);
                return;
            }

            string tail = Tail(Path.Combine(dir, "cli_log.txt"), 12);
            if (done == null)
            {
                for (int i = 0; i < 5; i++)
                {
                    if (FindDataDrive(diskNumber) != null)
                    {
                        job.SetDone(100);
                        return;
                    }
                    Thread.Sleep(2000);
                }
            }
            if (done == null)
                throw new IOException("Ventoy finished (exit code " + exitCode + ") but did not report a result." + tail);
            throw new IOException("Ventoy reported that the install failed." + tail);
        }

        private static string ReadTrimmed(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader r = new StreamReader(fs))
                {
                    return r.ReadToEnd().Trim();
                }
            }
            catch (Exception) { return null; }
        }

        private static string Tail(string path, int lines)
        {
            string text = ReadTrimmed(path);
            if (string.IsNullOrEmpty(text)) return "";
            string[] all = text.Split(new char[] { '\n' });
            StringBuilder sb = new StringBuilder("\r\n\r\nLast lines of Ventoy's log:\r\n");
            for (int i = Math.Max(0, all.Length - lines); i < all.Length; i++)
                sb.Append(all[i].TrimEnd('\r')).Append("\r\n");
            return sb.ToString();
        }

        internal static void PrepareNetwork()
        {
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch (Exception) { }
            try
            {
                if (WebRequest.DefaultWebProxy != null)
                    WebRequest.DefaultWebProxy.Credentials = CredentialCache.DefaultCredentials;
            }
            catch (Exception) { }
        }

        private static HttpWebRequest Request(string url)
        {
            HttpWebRequest r = (HttpWebRequest)WebRequest.Create(url);
            r.UserAgent = "DriveCloner";
            r.AllowAutoRedirect = true;
            r.Timeout = 30000;
            r.ReadWriteTimeout = 60000;
            return r;
        }

        internal static string HttpGetString(string url)
        {
            using (WebResponse resp = Request(url).GetResponse())
            using (StreamReader reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }

        internal static void HttpDownload(string url, string path, Job job, string phase, string spaceRoot)
        {
            string partial = path + ".part";
            try
            {
                using (WebResponse resp = Request(url).GetResponse())
                {
                    long size = Math.Max(0, resp.ContentLength);
                    if (spaceRoot != null && size > 0)
                    {
                        long free = long.MaxValue;
                        try { free = new DriveInfo(spaceRoot).AvailableFreeSpace; } catch (Exception) { }
                        if (free < size + 16 * 1024 * 1024)
                            throw new IOException("Not enough room on " + spaceRoot + ".");
                    }
                    using (Stream input = resp.GetResponseStream())
                    using (FileStream output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        job.Begin(phase, size);
                        byte[] buffer = new byte[256 * 1024];
                        int got;
                        while ((got = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            job.ThrowIfCancelled();
                            output.Write(buffer, 0, got);
                            job.Add(got);
                        }
                        output.Flush(true);
                        if (size > 0 && output.Length != size)
                            throw new IOException("The download stopped early.");
                    }
                }
                if (File.Exists(path)) File.Delete(path);
                File.Move(partial, path);
            }
            finally
            {
                try { if (File.Exists(partial)) File.Delete(partial); } catch (Exception) { }
            }
        }

        internal static string DigestFor(string json, string fileName)
        {
            Match dig = Regex.Match(json, "\"name\"\\s*:\\s*\"" + Regex.Escape(fileName) +
                "\"(?:(?!\"browser_download_url\").)*?\"digest\"\\s*:\\s*\"sha256:([0-9a-fA-F]{64})\"", RegexOptions.Singleline);
            return dig.Success ? dig.Groups[1].Value.ToLowerInvariant() : null;
        }

        internal static string Sha256(string path, Job job, string phase)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan))
            {
                if (job != null) job.Begin(phase, fs.Length);
                byte[] buffer = new byte[1024 * 1024];
                int got;
                while ((got = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (job != null) { job.ThrowIfCancelled(); job.Add(got); }
                    sha.TransformBlock(buffer, 0, got, null, 0);
                }
                sha.TransformFinalBlock(buffer, 0, 0);
                StringBuilder sb = new StringBuilder(64);
                foreach (byte b in sha.Hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        private static string Sha256(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream fs = File.OpenRead(path))
            {
                byte[] hash = sha.ComputeHash(fs);
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }
    }

    internal static class RestoreKit
    {
        public const string ScriptName = "Restore-WIM.cmd";
        public const string ReadmeName = "How to restore a WIM from the boot menu.txt";

        private static readonly string[] Script =
        {
            "@echo off",
            "setlocal EnableExtensions DisableDelayedExpansion",
            "title Restore a Windows image (.wim) onto this PC",
            "",
            "rem --- find the .wim file(s) sitting next to this script ---",
            "set \"COUNT=0\"",
            "for %%F in (\"%~dp0*.wim\") do call :addwim \"%%~fF\"",
            "if %COUNT%==0 (",
            "  echo No .wim image was found next to this script.",
            "  echo Keep Restore-WIM.cmd in the SAME folder as the .wim file.",
            "  pause & exit /b 1",
            ")",
            "set \"WIM=%WIM_1%\"",
            "if %COUNT%==1 goto havewim",
            "echo More than one image is in this folder:",
            "for /L %%N in (1,1,%COUNT%) do call :showwim %%N",
            "echo.",
            "set \"SEL=\"",
            "set /p SEL=Type the NUMBER of the image to restore (or just Enter to cancel): ",
            "if not defined SEL (echo Cancelled. & pause & exit /b 0)",
            "call :checknum SEL",
            "if defined BAD (echo That is not a number. Nothing was changed. & pause & exit /b 1)",
            "set \"WIM=\"",
            "call set \"WIM=%%WIM_%SEL%%%\"",
            "if not defined WIM (echo There is no image with that number. Nothing was changed. & pause & exit /b 1)",
            ":havewim",
            "echo Image to restore:",
            "echo    \"%WIM%\"",
            "echo.",
            "rem --- a .wim can hold several images (editions, or backups added later): show them and ask which ---",
            "set \"IDX=1\"",
            "dism /English /Get-ImageInfo /ImageFile:\"%WIM%\" | findstr /B /C:\"Index\" /C:\"Name\"",
            "set \"IDXIN=\"",
            "set /p IDXIN=Image number (Index) to restore - just Enter for 1: ",
            "if defined IDXIN call :checknum IDXIN",
            "if defined IDXIN if defined BAD (echo That is not a number. Nothing was changed. & pause & exit /b 1)",
            "if defined IDXIN set \"IDX=%IDXIN%\"",
            "echo.",
            "",
            "rem --- which disk holds this script + image? It must never be the one that gets erased ---",
            "set \"DPS=%TEMP%\\dc_restore.txt\"",
            "set \"SRCDISK=\"",
            "set \"SRCDRV=%~d0\"",
            "if not \"%SRCDRV:~1,1%\"==\":\" goto nosrc",
            "> \"%DPS%\" echo select volume %SRCDRV:~0,1%",
            ">>\"%DPS%\" echo detail volume",
            "for /f \"tokens=1,2,3\" %%A in ('diskpart /s \"%DPS%\" 2^>nul ^| findstr /R /C:\"^[ *]*Disk [0-9]\"') do call :srcdisk \"%%A\" \"%%B\" \"%%C\"",
            ":nosrc",
            "",
            "echo ========================= DISKS IN THIS PC =========================",
            "echo list disk | diskpart",
            "echo ====================================================================",
            "if defined SRCDISK echo (This script and the image are on disk %SRCDISK% - that one cannot be chosen.)",
            "if not defined SRCDISK echo NOTE: could not work out which disk holds the image - do NOT pick the drive this script is on.",
            "echo.",
            "echo WARNING: the disk you choose will be COMPLETELY ERASED.",
            "set \"DISKNUM=\"",
            "set /p DISKNUM=Type the DISK NUMBER to restore onto (or just Enter to cancel): ",
            "if not defined DISKNUM (echo Cancelled. & pause & exit /b 0)",
            "call :checknum DISKNUM",
            "if defined BAD (echo That is not a disk number. Nothing was changed. & pause & exit /b 1)",
            ":stripzero",
            "if \"%DISKNUM%\"==\"0\" goto stripped",
            "if not \"%DISKNUM:~0,1%\"==\"0\" goto stripped",
            "set \"DISKNUM=%DISKNUM:~1%\"",
            "goto stripzero",
            ":stripped",
            "if defined SRCDISK if \"%DISKNUM%\"==\"%SRCDISK%\" (",
            "  echo Disk %DISKNUM% holds this script and the image - erasing it would destroy the image.",
            "  echo Nothing was changed. Pick the PC's internal disk instead.",
            "  pause & exit /b 1",
            ")",
            "echo.",
            "echo About to ERASE disk %DISKNUM% and write Windows onto it.",
            "set \"OK=\"",
            "set /p OK=Type  YES  to continue: ",
            "setlocal EnableDelayedExpansion",
            "set \"GO=\"",
            "if /I \"!OK!\"==\"YES\" set \"GO=1\"",
            "endlocal & set \"GO=%GO%\"",
            "if not defined GO (echo Cancelled. & pause & exit /b 0)",
            "",
            "rem --- two drive letters that are really free (checked BEFORE anything is erased) ---",
            "set \"SL=\"",
            "set \"WL=\"",
            "for %%L in (S W T U V R Q P O N M L K J) do call :pick %%L",
            "if not defined WL (echo Could not find two free drive letters. Nothing was changed. & pause & exit /b 1)",
            "",
            "> \"%DPS%\" echo select disk %DISKNUM%",
            ">>\"%DPS%\" echo clean",
            ">>\"%DPS%\" echo convert gpt",
            ">>\"%DPS%\" echo create partition efi size=260",
            ">>\"%DPS%\" echo format quick fs=fat32 label=System",
            ">>\"%DPS%\" echo assign letter=%SL%",
            ">>\"%DPS%\" echo create partition msr size=16",
            ">>\"%DPS%\" echo create partition primary",
            ">>\"%DPS%\" echo format quick fs=ntfs label=Windows",
            ">>\"%DPS%\" echo assign letter=%WL%",
            "echo.",
            "echo Preparing disk %DISKNUM% (UEFI / GPT) ...",
            "diskpart /s \"%DPS%\" || (echo diskpart failed. & pause & exit /b 1)",
            "",
            "echo.",
            "echo Applying the image to %WL%: - this can take a while ...",
            "dism /Apply-Image /ImageFile:\"%WIM%\" /Index:%IDX% /ApplyDir:%WL%:\\ || (echo DISM failed. & pause & exit /b 1)",
            "",
            "echo Writing UEFI boot files ...",
            "bcdboot %WL%:\\Windows /s %SL%: /f UEFI || (echo bcdboot failed. & pause & exit /b 1)",
            "",
            "echo.",
            "echo ====================================================================",
            "echo  DONE. Windows was restored onto disk %DISKNUM%.",
            "echo  Remove this drive and restart - the PC boots the new Windows.",
            "echo  (If the image was sysprepped, the first boot runs Windows setup.)",
            "echo ====================================================================",
            "pause",
            "exit /b 0",
            "",
            "rem ======================= helpers =======================",
            ":addwim",
            "set /a COUNT+=1",
            "set \"WIM_%COUNT%=%~1\"",
            "exit /b 0",
            "",
            ":showwim",
            "call set \"ONE=%%WIM_%1%%\"",
            "for %%I in (\"%ONE%\") do echo    %1.  \"%%~nxI\"",
            "exit /b 0",
            "",
            "rem sets BAD when the named variable is not made of digits only (safe for any typed text)",
            ":checknum",
            "setlocal EnableDelayedExpansion",
            "set \"V=!%~1!\"",
            "set \"BAD=\"",
            "if not defined V set \"BAD=1\"",
            "for /f \"delims=0123456789\" %%A in (\"!V!\") do set \"BAD=1\"",
            "endlocal & set \"BAD=%BAD%\"",
            "exit /b 0",
            "",
            "rem diskpart prints the volume's disk as \"* Disk 1 ...\" or \"  Disk 1 ...\"",
            ":srcdisk",
            "if \"%~1\"==\"*\" (set \"SRCDISK=%~3\") else set \"SRCDISK=%~2\"",
            "exit /b 0",
            "",
            "rem takes the first free letter for the System partition and the second for Windows",
            ":pick",
            "if defined WL exit /b 0",
            "if exist %1:\\ exit /b 0",
            "fsutil fsinfo drives 2>nul | find /I \"%1:\" >nul && exit /b 0",
            "if not defined SL (set \"SL=%1\") else set \"WL=%1\"",
            "exit /b 0"
        };

        private static readonly string[] Readme =
        {
            "HOW TO PUT THIS WINDOWS IMAGE (.WIM) ONTO A PC",
            "==============================================",
            "",
            "This folder has:",
            "   *.wim            - the captured Windows image",
            "   Restore-WIM.cmd  - a script that writes it onto a PC's disk",
            "",
            "EASIEST - from inside Windows:",
            "   Open DriveCloner -> \"Restore a backup\" tab -> pick this .wim and the target",
            "   drive. (Do NOT restore onto the drive Windows is currently running from.)",
            "",
            "FROM THE RESCUE / BOOT-MENU DRIVE (to rewrite a PC's main disk):",
            "   1. Copy this whole folder (the .wim AND Restore-WIM.cmd) onto your DriveCloner",
            "      rescue / Ventoy USB.",
            "   2. Boot the target PC from that USB (one-time boot menu -> the USB, UEFI mode).",
            "   3. When DriveCloner (WinPE) opens, close it to get a command prompt.",
            "   4. Change to this folder, e.g.:   D:   then   cd \\Backups",
            "   5. Run:   Restore-WIM.cmd",
            "   6. It lists the disks - type the DISK NUMBER to restore onto (IT WILL BE",
            "      ERASED), type YES to confirm, and wait.",
            "   7. Remove the USB and restart - the PC boots the restored Windows.",
            "",
            "NOTES:",
            "   - This writes a UEFI / GPT layout (almost all modern PCs). Set the PC to UEFI",
            "     mode (not Legacy/CSM) in its BIOS.",
            "   - If the image was sysprepped / generalized, the first boot runs Windows setup",
            "     (OOBE) and configures itself for the new hardware.",
            "   - If the folder holds several .wim files, or a .wim holds several images, the script",
            "     lists them and asks which one to restore (Enter = image 1).",
            "   - It refuses to erase the disk that this script and the image are on, and makes the",
            "     restored disk bootable with bcdboot."
        };

        public static bool Write(string folder)
        {
            try
            {
                File.WriteAllText(Path.Combine(folder, ScriptName), string.Join("\r\n", Script) + "\r\n", Encoding.ASCII);
                File.WriteAllText(Path.Combine(folder, ReadmeName), string.Join("\r\n", Readme) + "\r\n", Encoding.ASCII);
                return true;
            }
            catch (Exception) { return false; }
        }
    }
}
