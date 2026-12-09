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
    internal static class WinPeBuilder
    {
        private static readonly string[] Packages = { "WMI", "NetFx", "Scripting", "PowerShell", "StorageWMI", "DismCmdlets" };
        // BitLocker in the rescue environment: EnhancedStorage first, then SecureStartup (which needs WMI, added above).
        // RNDIS = phone USB tethering (Microsoft's own package, always the same build as the WinPE, so it always loads).
        private static readonly string[] OptionalPackages = { "EnhancedStorage", "SecureStartup", "RNDIS", "Dot3Svc" };

        private static string Pf86 { get { return Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? @"C:\Program Files (x86)"; } }
        private static string Kit { get { return Path.Combine(Pf86, @"Windows Kits\10\Assessment and Deployment Kit"); } }
        private static string DT { get { return Path.Combine(Kit, "Deployment Tools"); } }
        private static string OCS { get { return Path.Combine(Kit, @"Windows Preinstallation Environment\amd64\WinPE_OCs"); } }
        private static string AdkDism { get { return Path.Combine(DT, @"amd64\DISM\dism.exe"); } }
        private static string SetEnv { get { return Path.Combine(DT, "DandISetEnv.bat"); } }

        public static bool AdkReady { get { return File.Exists(AdkDism) && File.Exists(Path.Combine(OCS, "WinPE-NetFx.cab")); } }

        // True when running inside WinPE (the rescue USB), where auto-loading the host's drivers is wanted.
        // startnet.cmd of the rescue image: networking, then the desktop (which opens DriveCloner). The desktop only ends
        // if it fails; then DriveCloner alone, and the console as the last resort (closing it would restart the PC).
        public const string StartnetCmd =
            "wpeinit\r\n" +
            "start \"DriveCloner desktop\" /wait \"%SystemDrive%\\DriveCloner\\DriveCloner.exe\" /desktop\r\n" +
            "start \"DriveCloner\" /wait \"%SystemDrive%\\DriveCloner\\DriveCloner.exe\"\r\n" +
            "cmd.exe\r\n";

        public static bool IsWinPe()
        {
            try { using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\MiniNT")) return k != null; }
            catch (Exception) { return false; }
        }

        private static void Tool(Job job, string exe, string args, string what)
        {
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(exe, args, job, null, o);
            if (rc != 0) throw new IOException(what + " failed (exit " + rc + "): " + Proc.Tail(o, 6));
        }

        // Runs an ADK command (copype / MakeWinPEMedia) after DandISetEnv.bat has set up its environment.
        private static void ViaEnv(Job job, string commandLine, string what)
        {
            string line = "/c call \"" + SetEnv + "\" >nul && " + commandLine;
            Tool(job, Path.Combine(Environment.SystemDirectory, "cmd.exe"), line, what);
        }

        private static void EnsureAdk(Job job, string workDir)
        {
            if (AdkReady) return;
            Directory.CreateDirectory(workDir);
            job.Log("The Windows ADK is required to build WinPE and was not found. Downloading and installing it (this is large)...");

            if (!File.Exists(AdkDism))
            {
                string setup = Path.Combine(workDir, "adksetup.exe");
                Download(job, "https://go.microsoft.com/fwlink/?linkid=2271337", setup, "Windows ADK (Deployment Tools)");
                Tool(job, setup, "/quiet /norestart /features OptionId.DeploymentTools", "ADK Deployment Tools install");
            }
            if (!File.Exists(Path.Combine(OCS, "WinPE-NetFx.cab")))
            {
                string setup = Path.Combine(workDir, "adkwinpesetup.exe");
                Download(job, "https://go.microsoft.com/fwlink/?linkid=2271338", setup, "Windows PE add-on");
                Tool(job, setup, "/quiet /norestart /features OptionId.WindowsPreinstallationEnvironment", "WinPE add-on install");
            }
            if (!AdkReady)
                throw new IOException("The Windows ADK + WinPE add-on could not be installed automatically. Install them from " +
                                      "Microsoft's site (ADK with Deployment Tools, plus the Windows PE add-on), then try again.");
        }

        private static void Download(Job job, string url, string dest, string what)
        {
            job.Log("Downloading " + what + "...");
            using (System.Net.WebClient wc = new System.Net.WebClient())
                wc.DownloadFile(url, dest);
            if (!File.Exists(dest)) throw new IOException("Could not download " + what + ".");
        }

        // Builds the ISO. driversDir may be null/empty. Returns the ISO path.
        public static void Build(Job job, string appExe, string driversDir, string outIso, string workRoot, bool wifi)
        {
            if (!File.Exists(appExe)) throw new FileNotFoundException("DriveCloner.exe was not found at " + appExe);
            string work = Path.Combine(workRoot, "DriveClonerPE");
            EnsureAdk(job, work);

            string pe = Path.Combine(work, "pe");
            string mnt = Path.Combine(work, "mount");

            // A previous interrupted build can leave boot.wim mounted (by copype or by Mount-Image), which then makes
            // THIS build fail with "still mounted" / "already mounted for read/write". Clear any orphaned WIM mounts
            // first so a retry self-heals, then the stale working folders can actually be deleted.
            try { job.Log("Clearing any leftover WinPE mounts (cleanup-mountpoints)..."); StringBuilder oc = new StringBuilder(); Proc.Run(AdkDism, "/Cleanup-Mountpoints", job, null, oc); } catch (Exception) { }

            try { if (Directory.Exists(pe)) Directory.Delete(pe, true); } catch (Exception) { }
            try { if (Directory.Exists(mnt)) Directory.Delete(mnt, true); } catch (Exception) { }
            Directory.CreateDirectory(mnt);

            job.Log("Creating the WinPE working copy (copype)...");
            ViaEnv(job, "copype amd64 \"" + pe + "\"", "copype");

            string boot = Path.Combine(pe, @"media\sources\boot.wim");
            job.Log("Mounting boot.wim...");
            Tool(job, AdkDism, "/Mount-Image /ImageFile:\"" + boot + "\" /Index:1 /MountDir:\"" + mnt + "\"", "Mount-Image");

            foreach (string p in Packages)
            {
                job.Log("Adding WinPE-" + p + "...");
                Tool(job, AdkDism, "/Image:\"" + mnt + "\" /Add-Package /PackagePath:\"" + Path.Combine(OCS, "WinPE-" + p + ".cab") + "\"", "Add-Package " + p);
                string lang = Path.Combine(OCS, "en-us", "WinPE-" + p + "_en-us.cab");
                if (File.Exists(lang))
                    Tool(job, AdkDism, "/Image:\"" + mnt + "\" /Add-Package /PackagePath:\"" + lang + "\"", "Add-Package " + p + " en-us");
            }

            // Optional: BitLocker support (manage-bde) so an encrypted disk can be unlocked in the rescue environment,
            // phone USB tethering, and Microsoft's own Wired AutoConfig (dot3svc). Dot3Svc must be added here, BEFORE the
            // WiFi graft runs: the graft then finds dot3svc "already in WinPE" and keeps the official package instead
            // of copying the service from a PC (a copied dot3svc quits with error 87). Not fatal when a package is missing from this ADK or refuses to install.
            foreach (string p in OptionalPackages)
            {
                try
                {
                    string cab = Path.Combine(OCS, "WinPE-" + p + ".cab");
                    if (!File.Exists(cab)) { job.Log("Optional WinPE-" + p + " is not in this ADK - skipped."); continue; }
                    job.Log("Adding WinPE-" + p + (p == "RNDIS" ? " (phone USB tethering)..." :
                                                     p == "Dot3Svc" ? " (Wired AutoConfig, 802.1X wired network)..." : " (BitLocker support)..."));
                    Tool(job, AdkDism, "/Image:\"" + mnt + "\" /Add-Package /PackagePath:\"" + cab + "\"", "Add-Package " + p);
                    string lang = Path.Combine(OCS, "en-us", "WinPE-" + p + "_en-us.cab");
                    if (File.Exists(lang))
                        Tool(job, AdkDism, "/Image:\"" + mnt + "\" /Add-Package /PackagePath:\"" + lang + "\"", "Add-Package " + p + " en-us");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { job.Log("Optional WinPE-" + p + " could not be added (continuing without it): " + ex.Message.Split('\r')[0]); }
            }

            Tool(job, AdkDism, "/Image:\"" + mnt + "\" /Set-ScratchSpace:512", "Set-ScratchSpace");

            if (!string.IsNullOrEmpty(driversDir) && Directory.Exists(driversDir) &&
                Directory.GetFiles(driversDir, "*.inf", SearchOption.AllDirectories).Length > 0)
            {
                job.Log("Injecting drivers from " + driversDir + "...");
                StringBuilder o = new StringBuilder();
                Proc.Run(AdkDism, "/Image:\"" + mnt + "\" /Add-Driver /Driver:\"" + driversDir + "\" /Recurse /ForceUnsigned", job, null, o);
            }

            // Bundled NIC drivers ("net-drivers" next to DriveCloner.exe): injected so wpeinit brings the wired line up at
            // boot on any PC whose card they cover, and copied in as-is for the app's runtime fallback (drvload).
            string netDrv = null;
            foreach (string name in new string[] { "net-drivers", "netdrivers" })
            {
                string d = Path.Combine(Path.GetDirectoryName(appExe) ?? ".", name);
                if (Directory.Exists(d) && Directory.GetFiles(d, "*.inf", SearchOption.AllDirectories).Length > 0) { netDrv = d; break; }
            }
            if (netDrv != null)
            {
                job.Log("Injecting the bundled network drivers from " + netDrv + "...");
                StringBuilder o = new StringBuilder();
                int rc = Proc.Run(AdkDism, "/Image:\"" + mnt + "\" /Add-Driver /Driver:\"" + netDrv + "\" /Recurse /ForceUnsigned", job, null, o);
                if (rc != 0) job.Log("  some bundled drivers were not added (DISM code " + rc + ") - the app will retry them at boot.");
                CopyTree(netDrv, Path.Combine(mnt, @"DriveCloner\net-drivers"));
            }

            if (wifi)
            {
                try { GraftWifi(job, mnt); }
                catch (OperationCanceledException) { throw; }   // a cancel must stop the build, not be logged as a WiFi problem
                catch (Exception ex) { job.Log("Experimental WiFi support could not be added (building without it): " + ex.Message.Split('\r')[0]); }
            }

            job.Log("Embedding DriveCloner and setting it to auto-launch...");
            string appDir = Path.Combine(mnt, "DriveCloner");
            Directory.CreateDirectory(appDir);
            File.Copy(appExe, Path.Combine(appDir, "DriveCloner.exe"), true);
            string chntpw = Path.Combine(Path.GetDirectoryName(appExe) ?? ".", "chntpw.exe");
            if (File.Exists(chntpw)) File.Copy(chntpw, Path.Combine(appDir, "chntpw.exe"), true);
            // restic.exe (encrypted vault backups) when it sits next to DriveCloner.exe, so vaults work offline on the USB.
            string restic = Path.Combine(Path.GetDirectoryName(appExe) ?? ".", Restic.ExeName);
            if (File.Exists(restic)) File.Copy(restic, Path.Combine(appDir, Restic.ExeName), true);
            // bootsect.exe (ADK) so "Repair Windows startup" can rewrite the MBR boot code of Legacy disks.
            string bootsect = Path.Combine(DT, @"amd64\BCDBoot\bootsect.exe");
            if (File.Exists(bootsect)) File.Copy(bootsect, Path.Combine(appDir, "bootsect.exe"), true);
            SmartCtl.CopyInto(job, appDir);   // disk health checks (smartmontools, GPL - its notice goes along)

            string startnet = Path.Combine(mnt, @"Windows\System32\startnet.cmd");
            File.WriteAllText(startnet, WinPeBuilder.StartnetCmd);

            // Remote access (screen over VNC, cmd/PowerShell over SSH) when it is turned on under Boot USB > Remote access.
            // It adds its own line to startnet.cmd, so it must run after startnet.cmd is written.
            RemoteAccess.AddToImage(job, mnt, appExe);

            job.Log("Committing the image...");
            Tool(job, AdkDism, "/Unmount-Image /MountDir:\"" + mnt + "\" /Commit", "Unmount-Image");

            try { if (File.Exists(outIso)) File.Delete(outIso); } catch (Exception) { }
            job.Log("Building the ISO...");
            ViaEnv(job, "MakeWinPEMedia /ISO \"" + pe + "\" \"" + outIso + "\"", "MakeWinPEMedia");
        }

        // Copies a folder tree (files + subfolders), overwriting.
        private static void CopyTree(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string f in Directory.GetFiles(src))
                File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
            foreach (string d in Directory.GetDirectories(src))
                CopyTree(d, Path.Combine(dst, Path.GetFileName(d)));
        }

        // EXPERIMENTAL / BEST EFFORT: graft a WLAN (WiFi) stack into the mounted WinPE so "Connect to WiFi" can work there.
        // The ADK's WinPE has no WiFi support. The source is, in order of preference:
        //   1. this PC's Windows Recovery image (winre.wim) - Win10/11 WinRE already is a WiFi-capable WinPE, so its files
        //      and registry are WinPE-shaped; it is mounted read-only and its hives are read from temporary copies;
        //   2. this PC's running Windows.
        // What is grafted: the WLAN / EAP / connection-manager binaries (+ their .mui resources), the Native WiFi drivers
        // and the catalogs that sign them (WinPE enforces kernel-mode signing), the inbox network INFs, L2Schemas, the
        // services, their svchost group membership, the netsh helper registration and the Native WiFi filter's
        // network-class registration. Files and keys WinPE already has are never overwritten.
        // It can still fail to bring up WLAN: the WiFi adapter's own driver must be in the image (use the driver option),
        // and the source build should match the WinPE build. Nothing here is fatal to the ISO build.
        private static readonly string[] WifiDlls =
        {
            // WLAN service, API, security and netsh helper
            "wlansvc.dll", "wlanapi.dll", "wlanmsm.dll", "wlansec.dll", "wlanutil.dll", "wlancfg.dll", "wlanhlp.dll",
            "wlansvcpal.dll", "wlanext.exe", "wlgpclnt.dll", "wlanhc.dll", "WlanConn.dll", "wlanpref.dll", "wlandlg.dll",
            "wlanmm.dll", "wlanui.dll", "WlanRadioManager.dll", "wificonnapi.dll", "wfdprov.dll",
            // layer-2 / 802.1X / EAP
            "L2SecHC.dll", "l2nacp.dll", "l2gpstore.dll", "onex.dll", "eappcfg.dll", "eappgnui.dll", "eapphost.dll",
            "eappprxy.dll", "eapprovp.dll", "eapsvc.dll", "eapp3hst.dll", "rastls.dll", "raschap.dll",
            // Windows Connection Manager (WlanSvc depends on Wcmsvc)
            "wcmsvc.dll", "wcmapi.dll", "wcmcsp.dll",
            // wired AutoConfig (shares the layer-2 pieces) + its netsh helper
            "dot3svc.dll", "dot3api.dll", "dot3cfg.dll", "dot3msm.dll", "dot3hc.dll", "dot3gpclnt.dll",
            // needed by the WinRE WLAN stack
            "dmcmnutils.dll", "mdmregistration.dll",
            // delay-loaded by wlansvc/wlanapi/wlancfg/wcmsvc and absent from WinPE (found by an offline import scan)
            "MobileNetworking.dll", "npmproxy.dll", "IpNatHlpClient.dll", "deviceassociation.dll", "WFDSConMgr.dll", "WiFiDisplay.dll",
            "netshell.dll"
        };
        private static readonly string[] WifiForceSameBuild = { "wlanutil.dll", "sysntfy.dll" };
        private static readonly string[] WifiDrivers =
        {
            "nwifi.sys", "vwifibus.sys", "vwififlt.sys", "vwifimp.sys", "ndisuio.sys", "wdiwifi.sys", "WifiCx.sys", "NetAdapterCx.sys"
        };
        private static readonly string[] WifiServices =
        {
            "WlanSvc", "Wcmsvc", "EapHost", "dot3svc", "Ndisuio", "NativeWifiP", "vwififlt", "vwifibus", "vwifimp",
            "wdiwifi", "WifiCx", "NetAdapterCx"
        };
        private static readonly string[] WifiInfs = { "netnwifi.inf", "netvwifibus.inf", "netvwifimp.inf", "netvwififlt.inf" };
        // network-class components (ComponentId) to register: the Native WiFi filter, the virtual WiFi filter, NDIS usermode I/O
        private static readonly string[] WifiComponents = { "ms_nativewifip", "ms_vwifi", "ms_ndisuio" };
        private static readonly string[] WifiNetClasses =
        {
            "{4d36e974-e325-11ce-bfc1-08002be10318}",   // NetService (filters)
            "{4d36e975-e325-11ce-bfc1-08002be10318}"    // NetTrans (protocols)
        };

        private static string RegExe { get { return Path.Combine(Environment.SystemDirectory, "reg.exe"); } }
        private static string SysDism { get { return Path.Combine(Environment.SystemDirectory, "dism.exe"); } }
        // The ADK's DISM when installed (it matches the WinPE image's version), else Windows' own.
        internal static string BestDism { get { return File.Exists(AdkDism) ? AdkDism : SysDism; } }
        internal static void DiscardStaleMount(string dir) { DiscardMount(dir); }

        [DllImport("wintrust.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CryptCATAdminAcquireContext2(out IntPtr hCatAdmin, IntPtr subsystem, string hashAlgorithm, IntPtr strongHashPolicy, uint flags);
        [DllImport("wintrust.dll", SetLastError = true)]
        private static extern bool CryptCATAdminCalcHashFromFileHandle2(IntPtr hCatAdmin, IntPtr hFile, ref uint cbHash, byte[] hash, uint flags);
        [DllImport("wintrust.dll", SetLastError = true)]
        private static extern bool CryptCATAdminReleaseContext(IntPtr hCatAdmin, uint flags);

        // Copies a file only when the destination does not have it yet (WinPE's own binaries always win).
        private static bool CopyMissing(string from, string to, Job job)
        {
            try
            {
                if (!File.Exists(from) || File.Exists(to)) return false;
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                try { File.Copy(from, to, false); }
                catch (UnauthorizedAccessException)
                {
                    // WinPE folders such as Windows\schemas\EAPMethods belong to TrustedInstaller: take ownership of
                    // the destination folder, grant Administrators full control, and try once more.
                    string dir = Path.GetDirectoryName(to);
                    Proc.Run(Path.Combine(Environment.SystemDirectory, "takeown.exe"), "/f \"" + dir + "\" /a", null, null, new StringBuilder());
                    Proc.Run(Path.Combine(Environment.SystemDirectory, "icacls.exe"), "\"" + dir + "\" /grant *S-1-5-32-544:F", null, null, new StringBuilder());
                    File.Copy(from, to, false);
                }
                try { File.SetAttributes(to, FileAttributes.Normal); } catch (Exception) { }
                return true;
            }
            catch (Exception ex)
            {
                if (job != null) job.Log("  (skipped " + Path.GetFileName(from) + ": " + ex.Message.Split('\r')[0] + ")");
                return false;
            }
        }

        private static int CopyTreeMissing(string from, string to, Job job)
        {
            int n = 0;
            try
            {
                if (!Directory.Exists(from)) return 0;
                foreach (string f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
                    if (CopyMissing(f, Path.Combine(to, f.Substring(from.Length).TrimStart('\\')), job)) n++;
            }
            catch (Exception ex) { if (job != null) job.Log("  (skipped folder " + from + ": " + ex.Message.Split('\r')[0] + ")"); }
            return n;
        }

        private static Microsoft.Win32.RegistryKey Hklm(string rel, bool writable)
        {
            return Microsoft.Win32.Registry.LocalMachine.OpenSubKey(rel, writable);
        }

        private static bool KeyExists(string rel)
        {
            try { using (Microsoft.Win32.RegistryKey k = Hklm(rel, false)) return k != null; }
            catch (Exception) { return false; }
        }

        // Like KeyExists, but a key we are not allowed to open still counts as present (it exists, it is just locked).
        private static bool KeyPresent(string rel)
        {
            try { using (Microsoft.Win32.RegistryKey k = Hklm(rel, false)) return k != null; }
            catch (System.Security.SecurityException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
            catch (Exception) { return false; }
        }

        // reg copy between two HKLM-relative keys; logs a failure and returns whether it worked. Never cancelable.
        private static bool RegCopy(Job job, string fromRel, string toRel)
        {
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(RegExe, "copy \"HKLM\\" + fromRel + "\" \"HKLM\\" + toRel + "\" /s /f", null, null, o);
            if (rc == 0) return true;

            // Locked keys (e.g. Microsoft\WcmSvc) deny even administrators a normal read. "reg save" uses the BACKUP
            // privilege and "reg restore" the RESTORE privilege, which both bypass the key's permissions - so save the
            // source subtree to a file and restore it into the destination key.
            string tmp = Path.Combine(Path.GetTempPath(), "dc_regcopy_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".hiv");
            try
            {
                StringBuilder o2 = new StringBuilder();
                int rs = Proc.Run(RegExe, "save \"HKLM\\" + fromRel + "\" \"" + tmp + "\" /y", null, null, o2);
                if (rs == 0)
                {
                    Proc.Run(RegExe, "add \"HKLM\\" + toRel + "\" /f", null, null, new StringBuilder());
                    StringBuilder o3 = new StringBuilder();
                    int rr = Proc.Run(RegExe, "restore \"HKLM\\" + toRel + "\" \"" + tmp + "\"", null, null, o3);
                    if (rr == 0) { job.Log("  copied locked key " + fromRel + " via backup/restore."); return true; }
                    job.Log("  reg copy FAILED for " + fromRel + " (normal: denied; restore: " + Proc.Tail(o3, 1) + ")");
                }
                else job.Log("  reg copy FAILED for " + fromRel + " (normal: " + Proc.Tail(o, 1) + "; save: " + Proc.Tail(o2, 1) + ")");
            }
            finally { try { File.Delete(tmp); } catch (Exception) { } }
            return false;
        }

        private static void LoadHive(string name, string file, List<string> loaded)
        {
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(RegExe, "load HKLM\\" + name + " \"" + file + "\"", null, null, o);   // null job: must not be cancelled half-way
            if (rc != 0) throw new IOException("reg load of " + file + " failed (code " + rc + "): " + Proc.Tail(o, 2));
            loaded.Add(name);
        }

        private static void UnloadHive(Job job, string name)
        {
            int rc = -1;
            for (int i = 0; i < 4 && rc != 0; i++)
            {
                if (i > 0) Thread.Sleep(700);
                GC.Collect(); GC.WaitForPendingFinalizers();
                StringBuilder o = new StringBuilder();
                try { rc = Proc.Run(RegExe, "unload HKLM\\" + name, null, null, o); } catch (Exception) { rc = -1; }
            }
            if (rc != 0)
                job.Log("  WARNING: could not unload registry hive HKLM\\" + name + " (code " + rc + "). The WinPE image may fail to save; a reboot releases it.");
        }

        // Discards a (possibly stale) DISM mount and removes its folder. Best effort.
        private static void DiscardMount(string dir)
        {
            if (!Directory.Exists(dir)) return;
            try
            {
                StringBuilder o = new StringBuilder();
                Proc.Run(SysDism, "/English /Unmount-Image /MountDir:\"" + dir + "\" /Discard", null, null, o);
            }
            catch (Exception) { }
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }

        // Where this PC's winre.wim is: next to System32 when WinRE is disabled, otherwise on the recovery partition
        // (reagentc reports it as a \\?\GLOBALROOT\device\... path, which DISM can open directly). null = not found.
        // A WinRE taken from a Windows ISO of the SAME build as the ADK's WinPE, kept next to DriveCloner.exe.
        // It is the preferred WiFi source: it matches the rescue WinPE, so the WiFi stack loads on EVERY PC.
        public static string AppWinRePath
        {
            get { return Path.Combine(Path.GetDirectoryName(typeof(WinPeBuilder).Assembly.Location) ?? ".", @"WinRE\winre.wim"); }
        }

        // Copies Windows\System32\Recovery\Winre.wim out of a Windows installation ISO into destWim. Handles both
        // install.wim and install.esd (an .esd cannot be mounted, so index 1 is exported to a temporary .wim first).
        public static void ExtractWinReFromIso(Job job, string iso, string destWim, string workDir)
        {
            string id = Guid.NewGuid().ToString("N").Substring(0, 8);
            string mnt = Path.Combine(workDir, "iso-wim-mount-" + id);
            string tmpWim = Path.Combine(workDir, "iso-index1-" + id + ".wim");
            bool isoMounted = false, wimMounted = false;
            try
            {
                job.Log("Opening " + Path.GetFileName(iso) + " to take its WiFi-capable recovery image (WinRE)...");
                string letter = Ps.Must("$v = Mount-DiskImage -ImagePath " + Ps.Q(iso) + " -PassThru | Get-Volume; $v.DriveLetter", null, 120000,
                                        "Could not open the ISO.").Trim();
                isoMounted = true;
                if (letter.Length == 0) throw new IOException("The ISO opened but got no drive letter.");
                string src = letter.Substring(letter.Length - 1) + @":\sources\";
                string image = File.Exists(src + "install.wim") ? src + "install.wim" : (File.Exists(src + "install.esd") ? src + "install.esd" : null);
                if (image == null) throw new IOException("This ISO has no sources\\install.wim or install.esd - use a Windows 10/11 installation ISO.");
                if (image.EndsWith(".esd", StringComparison.OrdinalIgnoreCase))
                {
                    job.Log("The ISO uses install.esd - converting edition 1 to a temporary .wim (several minutes)...");
                    Tool(job, SysDism, "/Export-Image /SourceImageFile:\"" + image + "\" /SourceIndex:1 /DestinationImageFile:\"" + tmpWim + "\" /Compress:max", "Export-Image");
                    image = tmpWim;
                }
                Directory.CreateDirectory(mnt);
                job.Log("Mounting the Windows image read-only...");
                Tool(job, SysDism, "/Mount-Image /ImageFile:\"" + image + "\" /Index:1 /MountDir:\"" + mnt + "\" /ReadOnly", "Mount-Image");
                wimMounted = true;
                string re = Path.Combine(mnt, @"Windows\System32\Recovery\Winre.wim");
                if (!File.Exists(re)) throw new IOException("This Windows image has no Recovery\\Winre.wim inside.");
                Directory.CreateDirectory(Path.GetDirectoryName(destWim));
                File.Copy(re, destWim, true);
                File.SetAttributes(destWim, FileAttributes.Normal);
                job.Log("Saved the WiFi source: " + destWim + " (" + Util.Size(new FileInfo(destWim).Length) + ").");
            }
            finally
            {
                if (wimMounted) { try { Proc.Run(SysDism, "/Unmount-Image /MountDir:\"" + mnt + "\" /Discard", null, null, new StringBuilder()); } catch (Exception) { } }
                try { if (Directory.Exists(mnt)) Directory.Delete(mnt, true); } catch (Exception) { }
                try { if (File.Exists(tmpWim)) File.Delete(tmpWim); } catch (Exception) { }
                if (isoMounted) { try { Ps.Run("Dismount-DiskImage -ImagePath " + Ps.Q(iso), null, 60000, new StringBuilder()); } catch (Exception) { } }
            }
        }

        private static string FindWinReWim()
        {
            try
            {
                if (File.Exists(AppWinRePath)) return AppWinRePath;   // the matching-build WinRE stored with the app wins
                string local = Path.Combine(Environment.SystemDirectory, @"Recovery\winre.wim");
                if (File.Exists(local)) return local;
                string reagentc = Path.Combine(Environment.SystemDirectory, "reagentc.exe");
                if (!File.Exists(reagentc)) return null;
                StringBuilder o = new StringBuilder();
                Proc.Run(reagentc, "/info", null, null, o);
                string text;
                lock (o) text = o.ToString();
                Match m = Regex.Match(text, @"(\\\\\?\\GLOBALROOT\\[^\r\n]+)");
                if (!m.Success) return null;
                return m.Groups[1].Value.Trim().TrimEnd('\\') + "\\winre.wim";
            }
            catch (Exception) { return null; }
        }

        // Authenticode hashes (SHA-256 and SHA-1) of a file, as they appear inside a security catalog.
        private static void AddCatalogHashes(string file, List<byte[]> hashes)
        {
            foreach (string alg in new string[] { "SHA256", "SHA1" })
            {
                IntPtr h = IntPtr.Zero;
                try
                {
                    if (!CryptCATAdminAcquireContext2(out h, IntPtr.Zero, alg, IntPtr.Zero, 0)) { h = IntPtr.Zero; continue; }
                    using (FileStream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        byte[] buf = new byte[64];
                        uint cb = (uint)buf.Length;
                        if (CryptCATAdminCalcHashFromFileHandle2(h, fs.SafeFileHandle.DangerousGetHandle(), ref cb, buf, 0) && cb > 0 && cb <= buf.Length)
                        {
                            byte[] x = new byte[(int)cb];
                            Array.Copy(buf, x, (int)cb);
                            hashes.Add(x);
                        }
                    }
                }
                catch (Exception) { }
                finally { if (h != IntPtr.Zero) CryptCATAdminReleaseContext(h, 0); }
            }
        }

        private static bool ContainsAny(byte[] data, List<byte[]> patterns, bool[] firstByte)
        {
            for (int i = 0; i < data.Length; i++)
            {
                if (!firstByte[data[i]]) continue;
                foreach (byte[] p in patterns)
                {
                    if (p[0] != data[i] || i + p.Length > data.Length) continue;
                    int j = 1;
                    while (j < p.Length && data[i + j] == p[j]) j++;
                    if (j == p.Length) return true;
                }
            }
            return false;
        }

        // The grafted .sys files are catalog-signed: without the catalog that lists them, WinPE's kernel refuses to load
        // them. Find the source catalogs that contain their hashes and copy those too.
        private static int CopyDriverCatalogs(Job job, string srcSys32, string dstSys32, List<string> driverFiles)
        {
            int n = 0;
            try
            {
                List<byte[]> hashes = new List<byte[]>();
                foreach (string f in driverFiles) AddCatalogHashes(f, hashes);
                if (hashes.Count == 0) return 0;
                bool[] first = new bool[256];
                foreach (byte[] h in hashes) first[h[0]] = true;
                const string rel = @"CatRoot\{F750E6C3-38EE-11D1-85E5-00C04FC295EE}";
                string src = Path.Combine(srcSys32, rel), dst = Path.Combine(dstSys32, rel);
                if (!Directory.Exists(src)) return 0;
                foreach (string cat in Directory.GetFiles(src, "*.cat"))
                {
                    job.ThrowIfCancelled();
                    string to = Path.Combine(dst, Path.GetFileName(cat));
                    if (File.Exists(to)) continue;
                    byte[] data;
                    try
                    {
                        if (new FileInfo(cat).Length > 64L * 1024 * 1024) continue;
                        data = File.ReadAllBytes(cat);
                    }
                    catch (Exception) { continue; }
                    if (ContainsAny(data, hashes, first) && CopyMissing(cat, to, job)) n++;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { job.Log("  (driver catalogs not copied: " + ex.Message.Split('\r')[0] + ")"); }
            return n;
        }

        private static string RegString(string rel, string value)
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Hklm(rel, false))
                {
                    if (k == null) return null;
                    object v = k.GetValue(value);
                    return v == null ? null : v.ToString();
                }
            }
            catch (Exception) { return null; }
        }

        // Adds a service to its svchost group in the WinPE SOFTWARE hive (without this svchost refuses to host it).
        private static void EnsureSvchostGroup(Job job, string srcSw, string dSw, string group, string svc)
        {
            const string svchost = "\\Microsoft\\Windows NT\\CurrentVersion\\Svchost";
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(dSw + svchost))
            {
                if (k == null) throw new IOException("could not open the Svchost key of the WinPE SOFTWARE hive");
                List<string> list = new List<string>();
                string[] cur = k.GetValue(group) as string[];
                bool has = false;
                if (cur != null)
                    foreach (string x in cur)
                    {
                        if (string.IsNullOrEmpty(x)) continue;
                        list.Add(x);
                        if (string.Equals(x, svc, StringComparison.OrdinalIgnoreCase)) has = true;
                    }
                if (!has)
                {
                    list.Add(svc);
                    k.SetValue(group, list.ToArray(), Microsoft.Win32.RegistryValueKind.MultiString);
                    job.Log("  svchost group " + group + ": added " + svc + (cur == null ? " (new group)" : ""));
                }
            }
            // the group's own settings (security / COM initialisation) when WinPE does not have the group at all
            if (!KeyExists(dSw + svchost + "\\" + group) && KeyExists(srcSw + svchost + "\\" + group))
                RegCopy(job, srcSw + svchost + "\\" + group, dSw + svchost + "\\" + group);
        }

        // ---- privileged registry write (build time, as administrator) ----
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 4)]
        private struct TokPriv1 { public int Count; public long Luid; public int Attr; }
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern bool LookupPrivilegeValue(string system, string name, out long luid);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokPriv1 state, int len, IntPtr prev, IntPtr retLen);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr h);

        private static void EnablePrivilege(string name)
        {
            IntPtr tok;
            if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x0028, out tok)) return;   // ADJUST_PRIVILEGES | QUERY
            try
            {
                long luid;
                if (!LookupPrivilegeValue(null, name, out luid)) return;
                TokPriv1 tp = new TokPriv1();
                tp.Count = 1; tp.Luid = luid; tp.Attr = 2;   // SE_PRIVILEGE_ENABLED
                AdjustTokenPrivileges(tok, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
            finally { CloseHandle(tok); }
        }

        // Puts SYSTEM\...\Control\Winlogon\Notifications\Components\<name> (copied from the source, values + permissions)
        // into the WinPE hive. WlanSvc creates this key at start-up to register for logon/logoff notifications; its
        // parent belongs to TrustedInstaller and SYSTEM may only READ it, so in a grafted WinPE the create fails with
        // ACCESS DENIED and WlanSvc quits with error 87 (found with a kernel registry trace). A real install creates
        // the key ahead of time. The parent is taken over temporarily and its original owner/permissions are restored.
        private static void AddWinlogonComponent(Job job, string srcCs, string dCs, string name)
        {
            const string rel = "\\Control\\Winlogon\\Notifications\\Components";
            string sKey = srcCs + rel + "\\" + name, dParent = dCs + rel;
            if (!KeyPresent(sKey)) { job.Log("  (source has no Winlogon notification component " + name + ")"); return; }
            if (KeyExists(dParent + "\\" + name)) return;

            // the source key's values (readable: Administrators have full control on it)
            List<string> names = new List<string>(); List<object> vals = new List<object>(); List<Microsoft.Win32.RegistryValueKind> kinds = new List<Microsoft.Win32.RegistryValueKind>();
            using (Microsoft.Win32.RegistryKey s = Hklm(sKey, false))
            {
                if (s == null) { job.Log("  (could not read Winlogon component " + name + " on the source)"); return; }
                foreach (string v in s.GetValueNames())
                {
                    names.Add(v);
                    kinds.Add(s.GetValueKind(v));
                    vals.Add(s.GetValue(v, null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames));
                }
            }

            EnablePrivilege("SeTakeOwnershipPrivilege");
            EnablePrivilege("SeRestorePrivilege");
            EnablePrivilege("SeBackupPrivilege");
            System.Security.Principal.SecurityIdentifier admins =
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);
            const System.Security.AccessControl.RegistryRights ownDac =
                System.Security.AccessControl.RegistryRights.TakeOwnership | System.Security.AccessControl.RegistryRights.ChangePermissions |
                System.Security.AccessControl.RegistryRights.ReadPermissions;

            byte[] original = null;
            try
            {
                // 1. remember the parent's security, take ownership, grant Administrators full control
                //    (only take-ownership + read here: changing permissions is refused until we ARE the owner)
                using (Microsoft.Win32.RegistryKey p = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(dParent,
                       Microsoft.Win32.RegistryKeyPermissionCheck.ReadWriteSubTree,
                       System.Security.AccessControl.RegistryRights.TakeOwnership | System.Security.AccessControl.RegistryRights.ReadPermissions))
                {
                    if (p == null) { job.Log("  (WinPE has no Winlogon\\Notifications\\Components key)"); return; }
                    original = p.GetAccessControl(System.Security.AccessControl.AccessControlSections.All).GetSecurityDescriptorBinaryForm();
                    System.Security.AccessControl.RegistrySecurity own = new System.Security.AccessControl.RegistrySecurity();
                    own.SetOwner(admins);
                    p.SetAccessControl(own);
                }
                using (Microsoft.Win32.RegistryKey p = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(dParent,
                       Microsoft.Win32.RegistryKeyPermissionCheck.ReadWriteSubTree, ownDac))
                {
                    System.Security.AccessControl.RegistrySecurity sec = p.GetAccessControl();
                    sec.AddAccessRule(new System.Security.AccessControl.RegistryAccessRule(admins,
                        System.Security.AccessControl.RegistryRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
                    p.SetAccessControl(sec);
                }
                // 2. create the component key with the source's values and the source's permissions
                using (Microsoft.Win32.RegistryKey p = Hklm(dParent, true))
                using (Microsoft.Win32.RegistryKey c = p.CreateSubKey(name))
                {
                    for (int i = 0; i < names.Count; i++) c.SetValue(names[i], vals[i], kinds[i]);
                }
                using (Microsoft.Win32.RegistryKey c = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(dParent + "\\" + name,
                       Microsoft.Win32.RegistryKeyPermissionCheck.ReadWriteSubTree, ownDac))
                {
                    // as on a real install: SYSTEM and Administrators full control, Users read, owner SYSTEM
                    System.Security.AccessControl.RegistrySecurity cs = new System.Security.AccessControl.RegistrySecurity();
                    cs.SetSecurityDescriptorSddlForm("O:SYG:SYD:PAI(A;;KA;;;SY)(A;;KA;;;BA)(A;;KR;;;BU)");
                    c.SetAccessControl(cs);
                }
                job.Log("  Winlogon notification component added: " + name + " (WlanSvc/Dot3svc need it to start).");
            }
            catch (Exception ex) { job.Log("  (could not add Winlogon component " + name + ": " + ex.Message.Split('\r')[0] + ")"); }
            finally
            {
                // 3. put the parent's original owner (TrustedInstaller) and permissions back exactly
                if (original != null)
                {
                    try
                    {
                        using (Microsoft.Win32.RegistryKey p = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(dParent,
                               Microsoft.Win32.RegistryKeyPermissionCheck.ReadWriteSubTree, ownDac))
                        {
                            System.Security.AccessControl.RegistrySecurity back = new System.Security.AccessControl.RegistrySecurity();
                            back.SetSecurityDescriptorBinaryForm(original);
                            p.SetAccessControl(back);
                        }
                    }
                    catch (Exception ex) { job.Log("  (could not restore the permissions of Winlogon\\Notifications\\Components: " + ex.Message.Split('\r')[0] + ")"); }
                }
            }
        }

        // Compares the numeric file versions. The FileVersion STRING is not enough: wlanutil.dll carries the same string
        // in the original (10.0.26100.1) and the patched (10.0.26100.9444) copy, so a string compare never replaced it.
        private static bool SameFileVersion(string a, string b)
        {
            FileVersionInfo x = FileVersionInfo.GetVersionInfo(a), y = FileVersionInfo.GetVersionInfo(b);
            return x.FileMajorPart == y.FileMajorPart && x.FileMinorPart == y.FileMinorPart &&
                   x.FileBuildPart == y.FileBuildPart && x.FilePrivatePart == y.FilePrivatePart;
        }

        // All registry work of the graft. Source and destination keys are HKLM-relative (live hive or loaded offline hive).
        private static void GraftWifiRegistry(Job job, string srcSys, string srcSw, string dCs, string dSw, string dSys32)
        {
            // WlanSvc / Dot3svc logon-notification registration (missing => WlanSvc quits with error 87)
            AddWinlogonComponent(job, srcSys, dCs, "Wlansvc");
            AddWinlogonComponent(job, srcSys, dCs, "Dot3svc");

            // --- services (SYSTEM hive) ---
            List<string> grafted = new List<string>();
            StringBuilder kept = new StringBuilder(), absent = new StringBuilder(), done = new StringBuilder();
            foreach (string svc in WifiServices)
            {
                string s = srcSys + "\\Services\\" + svc, d = dCs + "\\Services\\" + svc;
                if (KeyExists(d)) { kept.Append(' ').Append(svc); continue; }       // WinPE's own configuration wins
                if (!KeyExists(s)) { absent.Append(' ').Append(svc); continue; }
                if (RegCopy(job, s, d)) { grafted.Add(svc); done.Append(' ').Append(svc); }
            }
            job.Log("  services copied:" + (done.Length > 0 ? done.ToString() : " (none)") +
                    (kept.Length > 0 ? "   already in WinPE:" + kept : "") +
                    (absent.Length > 0 ? "   not on the source:" + absent : ""));

            foreach (string svc in grafted)
            {
                try
                {
                    using (Microsoft.Win32.RegistryKey k = Hklm(dCs + "\\Services\\" + svc, true))
                    {
                        if (k == null) continue;
                        if (string.Equals(svc, "WlanSvc", StringComparison.OrdinalIgnoreCase))
                        {
                            // The source PC's hosted-network settings hold a passphrase encrypted for THAT PC only:
                            // useless (and possibly fatal to WlanSvc start) elsewhere, and private - never carry it over.
                            try { k.DeleteSubKeyTree(@"Parameters\HostedNetworkSettings", false); job.Log("  removed the source PC's hosted-network settings from WlanSvc."); }
                            catch (Exception) { }
                        }
                        // a dependency WinPE does not have would make the service refuse to start (error 1075)
                        string[] deps = k.GetValue("DependOnService") as string[];
                        if (deps != null)
                        {
                            List<string> keep = new List<string>();
                            foreach (string dep in deps)
                            {
                                if (string.IsNullOrEmpty(dep)) continue;
                                if (dep[0] == '+' || KeyExists(dCs + "\\Services\\" + dep)) keep.Add(dep);
                                else job.Log("  " + svc + ": dropped dependency on " + dep + " (not available in WinPE)");
                            }
                            if (keep.Count != deps.Length)
                            {
                                if (keep.Count == 0) k.DeleteValue("DependOnService", false);
                                else k.SetValue("DependOnService", keep.ToArray(), Microsoft.Win32.RegistryValueKind.MultiString);
                            }
                        }
                        int type = Convert.ToInt32(k.GetValue("Type", 0), CultureInfo.InvariantCulture);
                        if ((type & 0x30) == 0) continue;   // a kernel driver: nothing more to do
                        // Win32 service: start on demand (the app runs "sc start wlansvc"), never during WinPE boot
                        if (Convert.ToInt32(k.GetValue("Start", 3), CultureInfo.InvariantCulture) == 2)
                            k.SetValue("Start", 3, Microsoft.Win32.RegistryValueKind.DWord);
                        k.DeleteValue("DelayedAutostart", false);
                        if (string.Equals(svc, "WlanSvc", StringComparison.OrdinalIgnoreCase))
                        {
                            // Register WlanSvc the way WinRE does: own-process type in its own WlansvcGroup with
                            // CoInitializeSecurityParam. This alone does NOT cure error 87 (that is the sysntfy.dll
                            // build mismatch, fixed in GraftWifi); it only matches the one WinPE-family image where
                            // WlanSvc is known to start. The regex below then adds WlanSvc to the new group.
                            k.SetValue("ImagePath", @"%SystemRoot%\system32\svchost.exe -k WlansvcGroup", Microsoft.Win32.RegistryValueKind.ExpandString);
                            k.SetValue("Type", 0x20, Microsoft.Win32.RegistryValueKind.DWord);
                            using (Microsoft.Win32.RegistryKey g = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(
                                       dSw + @"\Microsoft\Windows NT\CurrentVersion\Svchost\WlansvcGroup"))
                                if (g != null) g.SetValue("CoInitializeSecurityParam", 1, Microsoft.Win32.RegistryValueKind.DWord);
                            job.Log("  WlanSvc: registered in svchost group WlansvcGroup (as in WinRE).");
                        }
                        string image = Convert.ToString(k.GetValue("ImagePath", "", Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames), CultureInfo.InvariantCulture);
                        Match m = Regex.Match(image ?? "", @"svchost(?:\.exe)?""?\s.*?-k\s+""?([^\s""]+)", RegexOptions.IgnoreCase);
                        if (m.Success) EnsureSvchostGroup(job, srcSw, dSw, m.Groups[1].Value, svc);
                    }
                }
                catch (Exception ex) { job.Log("  (could not finish setting up service " + svc + ": " + ex.Message.Split('\r')[0] + ")"); }
            }

            // --- netsh helpers + service settings (SOFTWARE hive) ---
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(dSw + "\\Microsoft\\NetSh"))
                {
                    if (k != null)
                        foreach (string helper in new string[] { "wlancfg", "dot3cfg" })
                            if (File.Exists(Path.Combine(dSys32, helper + ".dll")) && k.GetValue(helper) == null)
                            {
                                k.SetValue(helper, helper + ".dll", Microsoft.Win32.RegistryValueKind.String);
                                job.Log("  netsh helper registered: " + helper + ".dll");
                            }
                }
                // The WLAN / connection-manager settings. These keys are permission-locked, so a plain existence check
                // reports "absent" and the copy used to be skipped silently - WlanSvc then started without its
                // configuration and quit with error 87. KeyPresent counts a locked key as present; RegCopy falls back to
                // backup/restore for it.
                foreach (string rel in new string[] { "\\Microsoft\\WlanSvc", "\\Microsoft\\WcmSvc" })
                {
                    if (!KeyPresent(srcSw + rel)) { job.Log("  (source has no SOFTWARE" + rel + ")"); continue; }
                    if (KeyPresent(dSw + rel)) continue;
                    if (RegCopy(job, srcSw + rel, dSw + rel)) job.Log("  settings copied: SOFTWARE" + rel);
                }
            }
            catch (Exception ex) { job.Log("  (netsh helper registration failed: " + ex.Message.Split('\r')[0] + ")"); }

            // --- network-class registration of the Native WiFi filter & co. (so they get bound to the adapter) ---
            try
            {
                foreach (string cls in WifiNetClasses)
                {
                    string sCls = srcSys + "\\Control\\Network\\" + cls, dCls = dCs + "\\Control\\Network\\" + cls;
                    string[] instances;
                    using (Microsoft.Win32.RegistryKey k = Hklm(sCls, false))
                    {
                        if (k == null) continue;
                        instances = k.GetSubKeyNames();
                    }
                    List<string> have = new List<string>();
                    using (Microsoft.Win32.RegistryKey k = Hklm(dCls, false))
                    {
                        if (k != null)
                            foreach (string g in k.GetSubKeyNames())
                            {
                                string c = RegString(dCls + "\\" + g, "ComponentId");
                                if (c != null) have.Add(c.ToLowerInvariant());
                            }
                    }
                    foreach (string g in instances)
                    {
                        string comp = RegString(sCls + "\\" + g, "ComponentId");
                        if (comp == null) continue;
                        comp = comp.ToLowerInvariant();
                        if (Array.IndexOf(WifiComponents, comp) < 0 || have.Contains(comp)) continue;
                        if (!RegCopy(job, sCls + "\\" + g, dCls + "\\" + g)) continue;
                        have.Add(comp);
                        job.Log("  network component registered: " + comp);
                        string sf = srcSys + "\\Control\\NetworkSetup2\\Filters\\" + g, df = dCs + "\\Control\\NetworkSetup2\\Filters\\" + g;
                        if (KeyExists(sf) && !KeyExists(df)) RegCopy(job, sf, df);
                    }
                }
            }
            catch (Exception ex) { job.Log("  (network component registration failed: " + ex.Message.Split('\r')[0] + ")"); }
        }

        // The WLAN (wlansvc.dll) build number at a Windows root, or -1 if there is no WLAN stack there.
        private static int WlanBuildOf(string winRoot)
        {
            try { return FileVersionInfo.GetVersionInfo(Path.Combine(winRoot, @"System32\wlansvc.dll")).FileBuildPart; }
            catch (Exception) { return -1; }
        }

        // Installed Windows roots on the attached drives that have a WLAN stack (so they can serve as a WiFi source),
        // excluding WinPE's own boot drive. Used to prefer a source whose build matches the WinPE build.
        private static List<string> AttachedWindowsRoots()
        {
            List<string> roots = new List<string>();
            string self = Path.GetPathRoot(Environment.SystemDirectory) ?? "";
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady) continue;
                    if (di.DriveType != DriveType.Fixed && di.DriveType != DriveType.Removable) continue;
                    if (string.Equals(di.Name, self, StringComparison.OrdinalIgnoreCase)) continue;
                    string winRoot = Path.Combine(di.Name, "Windows");
                    if (File.Exists(Path.Combine(winRoot, @"System32\wlansvc.dll"))) roots.Add(winRoot);
                }
                catch (Exception) { }
            }
            return roots;
        }

        // Loads COPIES of an offline Windows root's SYSTEM + SOFTWARE hives under HKLM and returns their HKLM subpaths,
        // mirroring how the WinRE source is loaded (the copies go under hiveDir and the mounts are added to `loaded`).
        private static void LoadOfflineWindowsHives(string winRoot, string hiveDir, string tag, List<string> loaded, out string srcSys, out string srcSw)
        {
            Directory.CreateDirectory(hiveDir);
            string hs = Path.Combine(hiveDir, "SYSTEM"), hw = Path.Combine(hiveDir, "SOFTWARE");
            File.Copy(Path.Combine(winRoot, @"System32\config\SYSTEM"), hs, true);
            File.Copy(Path.Combine(winRoot, @"System32\config\SOFTWARE"), hw, true);
            File.SetAttributes(hs, FileAttributes.Normal);
            File.SetAttributes(hw, FileAttributes.Normal);
            LoadHive("DCVOL_SYS_" + tag, hs, loaded);
            LoadHive("DCVOL_SW_" + tag, hw, loaded);
            srcSys = "DCVOL_SYS_" + tag + "\\ControlSet001";
            srcSw = "DCVOL_SW_" + tag;
        }

        private static void GraftWifi(Job job, string mnt)
        {
            job.Log("Adding EXPERIMENTAL WiFi (WLAN) support to WinPE...");
            string work = Path.GetDirectoryName(mnt) ?? Path.GetTempPath();
            string id = Guid.NewGuid().ToString("N").Substring(0, 8);
            string reMnt = Path.Combine(work, "winre-mount");
            string reHives = Path.Combine(work, "winre-hives-" + id);
            bool reMountTried = false;
            List<string> loaded = new List<string>();   // HKLM hive mounts to unload, in load order
            try
            {
                // ---- pick the WLAN source, PREFERRING one whose Windows build matches this WinPE ----
                // Kernel-mode WiFi drivers (nwifi.sys etc.) will not load across different Windows builds, so matching
                // the build is what makes WiFi actually work. Preference order: an attached installed Windows of the
                // SAME build, then this PC's WinRE, then this PC's running Windows (with a loud warning on a mismatch).
                string dWin = Path.Combine(mnt, "Windows");
                string dSys32 = Path.Combine(dWin, "System32");
                int peBuild = -1;
                try { peBuild = FileVersionInfo.GetVersionInfo(Path.Combine(dSys32, "ntdll.dll")).FileBuildPart; } catch (Exception) { }
                job.Log("  This WinPE is Windows build " + (peBuild >= 0 ? peBuild.ToString() : "?") + ".");

                string srcWin = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string srcSys = @"SYSTEM\CurrentControlSet", srcSw = "SOFTWARE", srcName = "this PC's running Windows";
                bool matched = false;

                // 1. an attached installed Windows whose build matches this WinPE - unless a WinRE is stored with the
                //    app: that one was picked to match the ADK's WinPE and wins (FindWinReWim returns it first).
                bool storedWinRe = File.Exists(AppWinRePath);
                if (storedWinRe) job.Log("  Using the WinRE stored with the app (" + AppWinRePath + ") as the WLAN source.");
                foreach (string winRoot in storedWinRe ? new List<string>() : AttachedWindowsRoots())
                {
                    int b = WlanBuildOf(winRoot);
                    string at = Path.GetPathRoot(winRoot) ?? winRoot;
                    job.Log("  Attached Windows at " + at + " has WLAN build " + (b >= 0 ? b.ToString() : "?") + ".");
                    if (b >= 0 && b == peBuild)
                    {
                        try
                        {
                            string vSys, vSw;
                            LoadOfflineWindowsHives(winRoot, Path.Combine(work, "vol-hives-" + id), id, loaded, out vSys, out vSw);
                            srcWin = winRoot; srcSys = vSys; srcSw = vSw;
                            srcName = "an installed Windows on " + at + " (build " + b + ", matches WinPE)";
                            matched = true;
                            break;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { job.Log("  (could not use that Windows: " + ex.Message.Split('\r')[0] + ")"); }
                    }
                }

                // 2. this PC's WinRE (only if no build-matched Windows was attached).
                string reWim = matched ? null : FindWinReWim();
                if (!matched)
                {
                    if (reWim == null)
                        job.Log("  No build-matched Windows was attached and no WinRE image was found - falling back to this PC's running Windows.");
                    else
                    {
                        try
                        {
                            DiscardMount(reMnt);   // a stale mount from an interrupted earlier build
                            Directory.CreateDirectory(reMnt);
                            job.Log("  Opening " + reWim + " (read-only) as the WLAN source...");
                            reMountTried = true;
                            StringBuilder mo = new StringBuilder();
                            int mrc = Proc.Run(SysDism, "/English /Mount-Image /ImageFile:\"" + reWim + "\" /Index:1 /MountDir:\"" + reMnt + "\" /ReadOnly", job, null, mo);
                            if (mrc != 0) throw new IOException("DISM could not open it (code " + mrc + "): " + Proc.Tail(mo, 2));
                            if (!File.Exists(Path.Combine(reMnt, @"Windows\System32\wlansvc.dll")))
                                throw new IOException("it has no WLAN service inside");
                            // the mount is read-only, so load COPIES of its hives
                            Directory.CreateDirectory(reHives);
                            string hs = Path.Combine(reHives, "SYSTEM"), hw = Path.Combine(reHives, "SOFTWARE");
                            File.Copy(Path.Combine(reMnt, @"Windows\System32\config\SYSTEM"), hs, true);
                            File.Copy(Path.Combine(reMnt, @"Windows\System32\config\SOFTWARE"), hw, true);
                            File.SetAttributes(hs, FileAttributes.Normal);
                            File.SetAttributes(hw, FileAttributes.Normal);
                            LoadHive("DCRE_SYS_" + id, hs, loaded);
                            LoadHive("DCRE_SW_" + id, hw, loaded);
                            srcWin = Path.Combine(reMnt, "Windows");
                            srcSys = "DCRE_SYS_" + id + "\\ControlSet001";
                            srcSw = "DCRE_SW_" + id;
                            srcName = "this PC's Windows Recovery image (WinRE)";
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            job.Log("  WinRE could not be used (" + ex.Message.Split('\r')[0] + ") - using this PC's running Windows as the WLAN source.");
                        }
                    }
                }

                string sSys32 = Path.Combine(srcWin, "System32");
                if (!File.Exists(Path.Combine(sSys32, "wlansvc.dll")))
                    throw new IOException("the chosen WLAN source has no wlansvc.dll to copy");
                job.Log("  WLAN source: " + srcName + ".");
                try
                {
                    int sb = FileVersionInfo.GetVersionInfo(Path.Combine(sSys32, "wlansvc.dll")).FileBuildPart;
                    if (peBuild >= 0 && sb == peBuild)
                        job.Log("  GOOD: the WLAN files (build " + sb + ") match this WinPE - WiFi has the best chance of working.");
                    else
                        job.Log("  NOTE: the WLAN files are build " + sb + " but this WinPE is build " + peBuild +
                                " - mixed builds often fail to load. To make WiFi reliable, attach a disk holding an installed Windows " +
                                "of build " + peBuild + " and rebuild, or build the ISO on a PC of that build.");
                }
                catch (Exception) { }
                job.ThrowIfCancelled();

                // ---- 1. inbox network driver packages, added properly through DISM (needs the WinPE hives unloaded) ----
                string repo = Path.Combine(sSys32, @"DriverStore\FileRepository");
                foreach (string inf in WifiInfs)
                {
                    if (File.Exists(Path.Combine(dWin, "INF", inf))) continue;
                    string[] pk = new string[0];
                    try { if (Directory.Exists(repo)) pk = Directory.GetDirectories(repo, inf + "_*"); } catch (Exception) { }
                    if (pk.Length == 0) continue;
                    string infPath = Path.Combine(pk[pk.Length - 1], inf);
                    if (!File.Exists(infPath)) continue;
                    StringBuilder o = new StringBuilder();
                    int rc = Proc.Run(AdkDism, "/English /Image:\"" + mnt + "\" /Add-Driver /Driver:\"" + infPath + "\" /ForceUnsigned", job, null, o);
                    job.Log("  driver package " + inf + ": " + (rc == 0 ? "added" : "not added (DISM code " + rc + ")"));
                }

                // ---- 2. files ----
                List<string> langs = new List<string>();
                langs.Add("en-US");
                try { string ui = CultureInfo.InstalledUICulture.Name; if (!string.IsNullOrEmpty(ui) && !langs.Contains(ui)) langs.Add(ui); } catch (Exception) { }
                int files = 0;
                List<string> newDrivers = new List<string>();
                foreach (string f in WifiDlls)
                {
                    if (CopyMissing(Path.Combine(sSys32, f), Path.Combine(dSys32, f), job)) files++;
                    foreach (string lang in langs)
                        if (CopyMissing(Path.Combine(sSys32, lang, f + ".mui"), Path.Combine(dSys32, lang, f + ".mui"), job)) files++;
                }
                // Files WinPE already ships in ITS build: replace them so the whole WiFi set is one build
                // (an offline scan found WinPE's own wlanutil.dll mixed in with the source's wlansvc/wlanapi).
                // sysntfy.dll is the Winlogon-notification helper WlanSvc loads first (SysNotifyStartServer): the ADK's
                // original-release copy next to a patched wlansvc.dll makes WlanSvc quit with error 87 right after loading it.
                foreach (string f in WifiForceSameBuild)
                {
                    string from = Path.Combine(sSys32, f), to = Path.Combine(dSys32, f);
                    if (!File.Exists(from) || !File.Exists(to)) continue;
                    try
                    {
                        if (SameFileVersion(from, to)) continue;
                        // WinPE's system files belong to TrustedInstaller: take ownership so the copy is allowed.
                        Proc.Run(Path.Combine(Environment.SystemDirectory, "takeown.exe"), "/f \"" + to + "\" /a", null, null, new StringBuilder());
                        Proc.Run(Path.Combine(Environment.SystemDirectory, "icacls.exe"), "\"" + to + "\" /grant *S-1-5-32-544:F", null, null, new StringBuilder());
                        File.SetAttributes(to, FileAttributes.Normal);
                        // WinPE's system files are hard links into WinSxS: overwriting one in place inside the mounted
                        // image silently keeps the OLD content. Remove the link first, then copy, then check the result.
                        File.Delete(to);
                        File.Copy(from, to, true);
                        if (!SameFileVersion(from, to))
                            throw new IOException("the image still has the old version");
                        files++;
                        job.Log("  replaced " + f + " with the WLAN source's copy (keeps the WiFi set one build).");
                    }
                    catch (Exception ex) { job.Log("  (could not replace " + f + ": " + ex.Message.Split('\r')[0] + ")"); }
                }
                foreach (string f in WifiDrivers)
                {
                    string from = Path.Combine(sSys32, "drivers", f);
                    if (CopyMissing(from, Path.Combine(dSys32, "drivers", f), job)) { files++; newDrivers.Add(from); }
                    foreach (string lang in langs)
                        if (CopyMissing(Path.Combine(sSys32, "drivers", lang, f + ".mui"), Path.Combine(dSys32, "drivers", lang, f + ".mui"), job)) files++;
                }
                foreach (string inf in WifiInfs)   // also by their own names, for INFs that Include= them
                    if (CopyMissing(Path.Combine(srcWin, "INF", inf), Path.Combine(dWin, "INF", inf), job)) files++;
                files += CopyTreeMissing(Path.Combine(srcWin, "L2Schemas"), Path.Combine(dWin, "L2Schemas"), job);
                // WlanSvc's data store (profiles, interface state). Created EMPTY - the source's saved networks are
                // deliberately not copied (their keys are bound to that PC, and they are private).
                try
                {
                    string pd = Path.Combine(Path.GetDirectoryName(dWin) ?? mnt, @"ProgramData\Microsoft\Wlansvc\Profiles\Interfaces");
                    Directory.CreateDirectory(pd);
                    job.Log("  created the WiFi data folder (ProgramData\\Microsoft\\Wlansvc).");
                }
                catch (Exception ex) { job.Log("  (could not create ProgramData\\Microsoft\\Wlansvc: " + ex.Message.Split('\r')[0] + ")"); }
                files += CopyTreeMissing(Path.Combine(srcWin, @"schemas\EAPHost"), Path.Combine(dWin, @"schemas\EAPHost"), job);
                files += CopyTreeMissing(Path.Combine(srcWin, @"schemas\EAPMethods"), Path.Combine(dWin, @"schemas\EAPMethods"), job);
                job.ThrowIfCancelled();
                int cats = CopyDriverCatalogs(job, sSys32, dSys32, newDrivers);
                job.Log("  files copied: " + files + " (" + newDrivers.Count + " driver(s), " + cats + " signing catalog(s)).");
                if (newDrivers.Count > 0 && cats == 0)
                    job.Log("  NOTE: no signing catalog was found for the copied drivers - WinPE may refuse to load them.");
                if (!File.Exists(Path.Combine(dSys32, "wlansvc.dll")) || !File.Exists(Path.Combine(dSys32, "wlancfg.dll")))
                    throw new IOException("the WLAN service files could not be copied into WinPE");

                // ---- 3. registry (WinPE SYSTEM + SOFTWARE hives) ----
                string dSysM = "DCPE_SYS_" + id, dSwM = "DCPE_SW_" + id;
                LoadHive(dSysM, Path.Combine(dSys32, @"config\SYSTEM"), loaded);
                LoadHive(dSwM, Path.Combine(dSys32, @"config\SOFTWARE"), loaded);
                string dCs = dSysM + "\\ControlSet001";
                try
                {
                    using (Microsoft.Win32.RegistryKey k = Hklm(dSysM + "\\Select", false))
                        if (k != null)
                        {
                            int cur = Convert.ToInt32(k.GetValue("Current", 1), CultureInfo.InvariantCulture);
                            if (cur > 0) dCs = dSysM + "\\ControlSet" + cur.ToString("000", CultureInfo.InvariantCulture);
                        }
                }
                catch (Exception) { }
                GraftWifiRegistry(job, srcSys, srcSw, dCs, dSwM, dSys32);

                job.Log("WiFi support grafted from " + srcName + ". (Experimental - in WinPE use the app's \"Connect to WiFi\" button. " +
                        "The WiFi adapter's own driver must also be in the image; if WiFi can't start, use a cable / USB tether.)");
            }
            finally
            {
                for (int i = loaded.Count - 1; i >= 0; i--) UnloadHive(job, loaded[i]);
                if (reMountTried) DiscardMount(reMnt);
                try { if (Directory.Exists(reHives)) Directory.Delete(reHives, true); } catch (Exception) { }
            }
        }
    }

    // Adds / removes a "DriveCloner Rescue" entry in THIS PC's own Windows Boot Manager menu. Picking it at startup loads the
    // rescue WinPE (the same boot.wim the rescue ISO contains) from the local disk into RAM - no USB needed.
    // How: boot.wim + boot.sdi are copied to <drive>\DriveClonerBoot\, a BCD "device options" object describes the RAM disk
    // (where boot.sdi is), and an OS-loader entry boots winload from inside the WIM (ramdisk=[X:]\DriveClonerBoot\boot.wim,
    // {options}; winpe yes). This is the mechanism Windows' own Recovery Environment uses.
    // Limits: the boot manager cannot read a WIM from a BitLocker-encrypted volume, so the files are only ever put on an
    // unencrypted NTFS drive. The whole WIM is in RAM once started, so the internal disk is not in use and can be imaged,
    // restored or cloned (erasing it also removes this menu entry, of course).
    internal static class BootMenu
    {
        public const string FolderName = "DriveClonerBoot";
        public const string Description = "DriveCloner Rescue";
        private const string OptionsDescription = "DriveCloner Rescue (RAM disk options)";
        private const string StateName = "bootmenu.txt";

        private static string BcdEdit { get { return Path.Combine(Environment.SystemDirectory, "bcdedit.exe"); } }

        public sealed class State
        {
            public string Folder;
            public int OldTimeout = -1;   // the boot-menu timeout before DriveCloner raised it (-1 = it was not changed)
            public string AppStamp = "";  // which DriveCloner.exe was put into the rescue image (see Stamp)
        }

        // Identifies a build of DriveCloner.exe (size + last-write time), to notice when the rescue image holds an older one.
        public static string Stamp(string exe)
        {
            try
            {
                FileInfo fi = new FileInfo(exe);
                return fi.Length.ToString(CultureInfo.InvariantCulture) + "-" + fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception) { return ""; }
        }

        // Startup health check. Returns null when there is no entry or all is well; otherwise what is wrong.
        // broken = the entry cannot boot (its files are gone); otherwise it is only out of date.
        public static string Upkeep(string appExe, out bool broken)
        {
            broken = false;
            try
            {
                List<string> loaders = new List<string>(), options = new List<string>();
                FindEntries(loaders, options);
                if (loaders.Count == 0) return null;
                State s = Find();
                if (s == null || !File.Exists(Path.Combine(s.Folder, "boot.wim")) || !File.Exists(Path.Combine(s.Folder, "boot.sdi")))
                {
                    broken = true;
                    return "The \"" + Description + "\" boot-menu entry exists, but its files (" + FolderName + "\\boot.wim / boot.sdi) are missing, so it cannot start.";
                }
                if (s.AppStamp.Length > 0 && s.AppStamp != Stamp(appExe))
                    return "The \"" + Description + "\" boot-menu entry holds an OLDER DriveCloner than this one.";
                return null;
            }
            catch (Exception) { return null; }
        }

        // Runs bcdedit; returns its output, or null when it failed and must == false.
        private static string Bcd(string args, bool must)
        {
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(BcdEdit, args, null, null, o);
            string text;
            lock (o) text = o.ToString();
            if (rc != 0 && must)
                throw new IOException("Changing the boot menu failed (bcdedit " + args + ", code " + rc + "): " + Proc.Tail(o, 3));
            return rc == 0 ? text : null;
        }

        private static string NewGuidFrom(string bcdOutput, string what)
        {
            Match m = Regex.Match(bcdOutput ?? "", @"\{[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\}");
            if (!m.Success) throw new IOException("Windows did not report the new boot entry (" + what + ").");
            return m.Value;
        }

        // True when this Windows was started by UEFI firmware (its loader is winload.efi), false for legacy BIOS.
        public static bool IsUefi()
        {
            string text = Bcd("/enum {current}", true);
            Match m = Regex.Match(text, @"(?im)^path\s+(\S+)");   // element names are not localized
            if (!m.Success) throw new IOException("Could not read this PC's boot configuration (no loader path in bcdedit /enum {current}).");
            return m.Groups[1].Value.EndsWith(".efi", StringComparison.OrdinalIgnoreCase);
        }

        // Drive letters whose volume is BitLocker / device-encrypted (fully, partly, or protected). Empty if it cannot be read.
        public static HashSet<char> EncryptedDrives()
        {
            HashSet<char> set = new HashSet<char>();
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(@"root\CIMV2\Security\MicrosoftVolumeEncryption",
                                                                                 "SELECT * FROM Win32_EncryptableVolume"))
                    foreach (ManagementObject mo in s.Get())
                    {
                        string dl = mo["DriveLetter"] as string;
                        if (string.IsNullOrEmpty(dl)) continue;
                        int prot = 0, conv = 0;
                        try { prot = Convert.ToInt32(mo["ProtectionStatus"], CultureInfo.InvariantCulture); } catch (Exception) { }
                        try { conv = Convert.ToInt32(mo["ConversionStatus"], CultureInfo.InvariantCulture); } catch (Exception) { }
                        if (prot != 0 || conv != 0) set.Add(char.ToUpperInvariant(dl[0]));
                    }
            }
            catch (Exception) { }
            return set;
        }

        // An unencrypted, local NTFS drive with enough room: the Windows drive when possible, else another fixed drive.
        // Returns its root ("C:\") or null, with the reason in why.
        public static string PickTargetDrive(long needBytes, HashSet<char> encrypted, out string why)
        {
            why = null;
            string sys = Path.GetPathRoot(Environment.SystemDirectory);
            List<string> order = new List<string>();
            order.Add(sys);
            foreach (DriveInfo di in DriveInfo.GetDrives())
                if (!string.Equals(di.Name, sys, StringComparison.OrdinalIgnoreCase)) order.Add(di.Name);
            bool sysEncrypted = false, sysFull = false;
            foreach (string root in order)
            {
                try
                {
                    DriveInfo di = new DriveInfo(root);
                    bool isSys = string.Equals(root, sys, StringComparison.OrdinalIgnoreCase);
                    if (!di.IsReady || di.DriveType != DriveType.Fixed) continue;
                    if (!string.Equals(di.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)) continue;
                    if (encrypted.Contains(char.ToUpperInvariant(root[0]))) { if (isSys) sysEncrypted = true; continue; }
                    if (di.AvailableFreeSpace < needBytes) { if (isSys) sysFull = true; continue; }
                    return root;
                }
                catch (Exception) { }
            }
            if (sysEncrypted)
                why = "Drive " + sys.Substring(0, 2) + " is BitLocker / device-encrypted, and the Windows Boot Manager cannot load the rescue image " +
                      "from an encrypted drive. There is no other unencrypted internal NTFS drive with " + Util.Size(needBytes) + " free.\r\n\r\n" +
                      "Use the rescue USB instead (Build rescue ISO, then add it to a Ventoy drive).";
            else if (sysFull)
                why = "Drive " + sys.Substring(0, 2) + " needs about " + Util.Size(needBytes) + " free for the rescue image.";
            else
                why = "No suitable local NTFS drive with " + Util.Size(needBytes) + " free was found.";
            return null;
        }

        // boot.sdi that goes with a boot.wim: the ADK copy next to it, else the one every Windows installation carries.
        public static string ResolveSdi(string bootWim, bool uefi)
        {
            List<string> cands = new List<string>();
            try
            {
                string media = Path.GetDirectoryName(Path.GetDirectoryName(bootWim) ?? "") ?? "";
                if (media.Length > 0) cands.Add(Path.Combine(media, @"boot\boot.sdi"));
                cands.Add(Path.Combine(Path.GetDirectoryName(bootWim) ?? "", "boot.sdi"));
            }
            catch (Exception) { }
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            cands.Add(Path.Combine(win, uefi ? @"Boot\DVD\EFI\boot.sdi" : @"Boot\DVD\PCAT\boot.sdi"));
            cands.Add(Path.Combine(win, uefi ? @"Boot\DVD\PCAT\boot.sdi" : @"Boot\DVD\EFI\boot.sdi"));
            foreach (string c in cands)
                try { if (File.Exists(c)) return c; } catch (Exception) { }
            return null;
        }

        // The boot.wim left by the last successful "Build rescue ISO" (<drive>\DriveClonerPE\pe\media\sources\boot.wim).
        // A build that is still mounted / was interrupted (non-empty mount folder) is not offered.
        public static string FindBuiltBootWim()
        {
            string best = null; DateTime bestTime = DateTime.MinValue;
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady) continue;
                    string work = Path.Combine(di.Name, "DriveClonerPE");
                    string wim = Path.Combine(work, @"pe\media\sources\boot.wim");
                    if (!File.Exists(wim)) continue;
                    string mnt = Path.Combine(work, "mount");
                    if (Directory.Exists(mnt) && Directory.GetFileSystemEntries(mnt).Length > 0) continue;
                    DateTime t = File.GetLastWriteTime(wim);
                    if (t > bestTime) { bestTime = t; best = wim; }
                }
                catch (Exception) { }
            }
            return best;
        }

        // Copies \sources\boot.wim and \boot\boot.sdi out of a rescue ISO.
        public static void ExtractFromIso(Job job, string iso, string destWim, string destSdi)
        {
            job.Log("Opening " + iso + "...");
            string o = Ps.Must(
                "$p = " + Ps.Q(iso) + "\r\n" +
                "$img = Mount-DiskImage -ImagePath $p -PassThru\r\n" +
                "$l = ''\r\n" +
                "for($i = 0; $i -lt 30 -and -not $l; $i++){\r\n" +
                "  $v = Get-DiskImage -ImagePath $p | Get-Volume\r\n" +
                "  if($v -and $v.DriveLetter){ $l = [string]$v.DriveLetter } else { Start-Sleep -Milliseconds 500 }\r\n" +
                "}\r\n" +
                "'LETTER=' + $l\r\n", null, 120000, "Could not open the ISO " + iso + ".");
            try
            {
                Match m = Regex.Match(o, @"LETTER=([A-Za-z])");
                if (!m.Success) throw new IOException("Windows opened the ISO but gave it no drive letter.");
                string root = char.ToUpperInvariant(m.Groups[1].Value[0]) + ":\\";
                string wim = Path.Combine(root, @"sources\boot.wim");
                string sdi = Path.Combine(root, @"boot\boot.sdi");
                if (!File.Exists(wim))
                    throw new IOException("That ISO has no \\sources\\boot.wim - it is not a DriveCloner rescue ISO. Use \"Build rescue ISO\" first.");
                File.Copy(wim, destWim, true);
                File.SetAttributes(destWim, FileAttributes.Normal);
                if (File.Exists(sdi)) { File.Copy(sdi, destSdi, true); File.SetAttributes(destSdi, FileAttributes.Normal); }
            }
            finally
            {
                try { Ps.Must("Dismount-DiskImage -ImagePath " + Ps.Q(iso) + " | Out-Null", null, 60000, "Could not close the ISO."); }
                catch (Exception ex) { job.Log("Note: " + ex.Message.Split('\r')[0]); }
            }
        }

        // Makes sure the WIM really is a DriveCloner rescue image and puts the CURRENT DriveCloner.exe into it, so the
        // rescue environment always runs the same version (and features) as the app that created the menu entry.
        private static void RefreshAppInWim(Job job, string wim, string folder, string appExe)
        {
            string mnt = Path.Combine(folder, "mount");
            string dism = WinPeBuilder.BestDism;
            WinPeBuilder.DiscardStaleMount(mnt);
            Directory.CreateDirectory(mnt);
            job.Begin("Checking the rescue image and putting the current DriveCloner into it", 0);
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(dism, "/English /Mount-Image /ImageFile:\"" + wim + "\" /Index:1 /MountDir:\"" + mnt + "\"", null, null, o);
            if (rc != 0)
            {
                WinPeBuilder.DiscardStaleMount(mnt);
                throw new IOException("The rescue image could not be opened to check it (DISM code " + rc + "): " + Proc.Tail(o, 3));
            }
            bool commit = false;
            string problem = null;
            try
            {
                string sys32 = Path.Combine(mnt, @"Windows\System32");
                if (!File.Exists(Path.Combine(sys32, "winload.efi")) && !File.Exists(Path.Combine(sys32, @"boot\winload.efi")) &&
                    !File.Exists(Path.Combine(sys32, @"boot\winload.exe")))
                    problem = "it is not a bootable Windows PE image";
                else if (!Directory.Exists(Path.Combine(mnt, @"Windows\Microsoft.NET\Framework64")))
                    problem = "it has no .NET Framework inside, so DriveCloner cannot run in it";
                else if (!File.Exists(Path.Combine(sys32, @"WindowsPowerShell\v1.0\powershell.exe")))
                    problem = "it has no PowerShell inside, which most DriveCloner features need";
                if (problem == null)
                {
                    string appDir = Path.Combine(mnt, "DriveCloner");
                    Directory.CreateDirectory(appDir);
                    File.Copy(appExe, Path.Combine(appDir, "DriveCloner.exe"), true);
                    string side = Path.GetDirectoryName(appExe) ?? ".";
                    foreach (string extra in new string[] { "chntpw.exe", Restic.ExeName })
                        if (File.Exists(Path.Combine(side, extra))) File.Copy(Path.Combine(side, extra), Path.Combine(appDir, extra), true);
                    SmartCtl.CopyInto(job, appDir);
                    string startnet = Path.Combine(sys32, "startnet.cmd");
                    string cur = File.Exists(startnet) ? File.ReadAllText(startnet) : "";
                    if (cur.IndexOf("DriveCloner.exe", StringComparison.OrdinalIgnoreCase) < 0)
                        File.WriteAllText(startnet, WinPeBuilder.StartnetCmd);
                    commit = true;
                }
            }
            finally
            {
                StringBuilder uo = new StringBuilder();
                int urc = Proc.Run(dism, "/English /Unmount-Image /MountDir:\"" + mnt + "\" " + (commit ? "/Commit" : "/Discard"), null, null, uo);
                if (urc != 0 && commit)
                {
                    WinPeBuilder.DiscardStaleMount(mnt);
                    problem = "the updated image could not be saved (DISM code " + urc + "): " + Proc.Tail(uo, 2);
                }
                try { if (Directory.Exists(mnt)) Directory.Delete(mnt, true); } catch (Exception) { }
            }
            if (problem != null)
                throw new IOException("That boot.wim cannot be used as the DriveCloner rescue environment: " + problem +
                                      ".\r\n\r\nUse \"Build rescue ISO\" first, then add that image.");
            job.Log("The rescue image was checked and now contains this version of DriveCloner.");
        }

        public static State Find()
        {
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady || di.DriveType != DriveType.Fixed) continue;
                    string folder = Path.Combine(di.Name, FolderName);
                    if (!Directory.Exists(folder)) continue;
                    State s = new State();
                    s.Folder = folder;
                    string file = Path.Combine(folder, StateName);
                    if (File.Exists(file))
                        foreach (string line in File.ReadAllLines(file))
                        {
                            int eq = line.IndexOf('=');
                            if (eq <= 0) continue;
                            if (line.Substring(0, eq).Trim() == "timeout") int.TryParse(line.Substring(eq + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out s.OldTimeout);
                            if (line.Substring(0, eq).Trim() == "app") s.AppStamp = line.Substring(eq + 1).Trim();
                        }
                    return s;
                }
                catch (Exception) { }
            }
            return null;
        }

        // Identifiers of every BCD object DriveCloner created (found by description, so nothing depends on a saved file).
        // loaders = the menu entries, options = their RAM-disk option objects.
        public static void FindEntries(List<string> loaders, List<string> options)
        {
            string all = Bcd("/enum all /v", true);
            foreach (string block in Regex.Split(all.Replace("\r", ""), @"\n\s*\n"))
            {
                Match d = Regex.Match(block, @"(?im)^description\s+(.+?)\s*$");
                if (!d.Success) continue;
                string desc = d.Groups[1].Value;
                Match id = Regex.Match(block, @"\{[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\}");   // the identifier is the first GUID of a block
                if (!id.Success) continue;
                if (string.Equals(desc, OptionsDescription, StringComparison.OrdinalIgnoreCase)) { if (!options.Contains(id.Value)) options.Add(id.Value); }
                else if (string.Equals(desc, Description, StringComparison.OrdinalIgnoreCase)) { if (!loaders.Contains(id.Value)) loaders.Add(id.Value); }
            }
        }

        public static bool Installed()
        {
            try
            {
                List<string> l = new List<string>(), o = new List<string>();
                FindEntries(l, o);
                return l.Count > 0;
            }
            catch (Exception) { return false; }
        }

        // Adds (or replaces) the menu entry. bootWim / bootSdi are already inside folder. Returns the entry's identifier.
        public static string Add(Job job, string folder, string appExe)
        {
            string wim = Path.Combine(folder, "boot.wim");
            string sdi = Path.Combine(folder, "boot.sdi");
            if (!File.Exists(wim)) throw new IOException("boot.wim is missing in " + folder + ".");
            if (!File.Exists(sdi)) throw new IOException("boot.sdi is missing in " + folder + ".");
            bool uefi = IsUefi();

            RefreshAppInWim(job, wim, folder, appExe);

            job.Begin("Adding \"" + Description + "\" to this PC's boot menu", 0);
            // remove entries from an earlier setup first (the files were already replaced by the caller)
            List<string> oldL = new List<string>(), oldO = new List<string>();
            FindEntries(oldL, oldO);
            foreach (string g in oldL) Bcd("/delete " + g + " /cleanup", false);
            foreach (string g in oldO) Bcd("/delete " + g, false);

            string drive = folder.Substring(0, 2);                      // "C:"
            string rel = folder.Substring(2).TrimEnd('\\');             // "\DriveClonerBoot"
            string opt = null, entry = null;
            int oldTimeout = -1;
            State prev = Find();
            if (prev != null) oldTimeout = prev.OldTimeout;             // keep the ORIGINAL timeout across re-adds
            try
            {
                opt = NewGuidFrom(Bcd("/create /d \"" + OptionsDescription + "\" /device", true), "RAM disk options");
                Bcd("/set " + opt + " ramdisksdidevice partition=" + drive, true);
                Bcd("/set " + opt + " ramdisksdipath " + rel + "\\boot.sdi", true);

                entry = NewGuidFrom(Bcd("/create /d \"" + Description + "\" /application osloader", true), "menu entry");
                string ram = "ramdisk=[" + drive + "]" + rel + "\\boot.wim," + opt;
                Bcd("/set " + entry + " device " + ram, true);
                Bcd("/set " + entry + " osdevice " + ram, true);
                Bcd("/set " + entry + " path \\windows\\system32\\boot\\" + (uefi ? "winload.efi" : "winload.exe"), true);
                Bcd("/set " + entry + " systemroot \\windows", true);
                Bcd("/set " + entry + " winpe yes", true);
                Bcd("/set " + entry + " detecthal yes", true);
                Bcd("/set " + entry + " nx OptIn", false);
                Bcd("/set " + entry + " locale en-US", false);
                Bcd("/set " + entry + " inherit {bootloadersettings}", false);
                Bcd("/displayorder " + entry + " /addlast", true);

                // the menu only appears when its timeout is long enough to react
                string mgr = Bcd("/enum {bootmgr}", false);
                Match t = Regex.Match(mgr ?? "", @"(?im)^timeout\s+(\d+)");
                int cur = t.Success ? int.Parse(t.Groups[1].Value, CultureInfo.InvariantCulture) : -1;
                if (cur < 5)
                {
                    if (Bcd("/timeout 10", false) != null)
                    {
                        if (oldTimeout < 0 && cur >= 0) oldTimeout = cur;
                        job.Log("The boot-menu wait was " + (cur >= 0 ? cur + " s" : "not set") + " - set to 10 s so the menu can be used.");
                    }
                }
            }
            catch (Exception)
            {
                if (entry != null) Bcd("/delete " + entry + " /cleanup", false);
                if (opt != null) Bcd("/delete " + opt, false);
                throw;
            }

            try
            {
                File.WriteAllLines(Path.Combine(folder, StateName), new string[]
                {
                    "entry=" + entry, "options=" + opt, "timeout=" + oldTimeout.ToString(CultureInfo.InvariantCulture),
                    "app=" + Stamp(appExe)
                });
                File.WriteAllText(Path.Combine(folder, "README.txt"),
                    "This folder holds the DriveCloner Rescue environment that is started from this PC's boot menu.\r\n" +
                    "Do not delete it by hand: open DriveCloner -> \"Boot USB (multi-boot)\" tab -> \"Remove DriveCloner from boot menu\",\r\n" +
                    "which removes the menu entry and this folder together.\r\n");
            }
            catch (Exception ex) { job.Log("Note: could not write the setup notes: " + ex.Message.Split('\r')[0]); }
            job.Log("Boot menu entry " + entry + " created (" + (uefi ? "UEFI" : "legacy BIOS") + " loader, image on " + drive + ").");
            return entry;
        }

        // Removes every DriveCloner entry from the boot menu, restores the menu timeout and deletes the files.
        // Returns how many menu entries were removed.
        public static int Remove(Job job)
        {
            job.Begin("Removing \"" + Description + "\" from this PC's boot menu", 0);
            List<string> loaders = new List<string>(), options = new List<string>();
            FindEntries(loaders, options);
            foreach (string g in loaders)
            {
                Bcd("/delete " + g + " /cleanup", true);
                job.Log("Removed boot menu entry " + g + ".");
            }
            foreach (string g in options) Bcd("/delete " + g, false);

            State s = Find();
            if (s != null)
            {
                if (s.OldTimeout >= 0 && Bcd("/timeout " + s.OldTimeout.ToString(CultureInfo.InvariantCulture), false) != null)
                    job.Log("Boot-menu wait put back to " + s.OldTimeout + " s.");
                try
                {
                    WinPeBuilder.DiscardStaleMount(Path.Combine(s.Folder, "mount"));
                    foreach (string f in Directory.GetFiles(s.Folder)) { try { File.SetAttributes(f, FileAttributes.Normal); } catch (Exception) { } }
                    Directory.Delete(s.Folder, true);
                    job.Log("Deleted " + s.Folder + ".");
                }
                catch (Exception ex) { job.Log("Note: could not delete " + s.Folder + " (" + ex.Message.Split('\r')[0] + ") - delete it by hand."); }
            }
            return loaders.Count;
        }
    }

    // ------------------------------------------------------------------------------------
    //  OfflineHive, JobReport, DiskGate, Provisioning, DriverPacks, HardwareInventory, BitLocker, ImageLibrary
    // ------------------------------------------------------------------------------------

    // THE one place that loads / unloads an offline registry hive (reg.exe load/unload under HKLM).
    //  - never cancelable (a cancel between load and unload would leave the hive loaded and its disk undetachable);
    //  - readOnly loads a TEMPORARY COPY of the hive (+ its .LOG files), so nothing is written to the offline Windows and
    //    read-only media work; if the copy cannot be made it falls back to loading in place;
    //  - unload drops managed handles, retries, ALWAYS logs a failure, and removes the temporary copy.
    internal static class OfflineHive
    {
        private static readonly Dictionary<string, string> temps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static string RegExe { get { return Path.Combine(Environment.SystemDirectory, "reg.exe"); } }

        public static string Load(Job job, string hiveFile, string prefix, bool readOnly)
        {
            string mount = prefix + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string file = hiveFile;
            string tempDir = null;
            if (readOnly)
            {
                try
                {
                    tempDir = Path.Combine(Path.GetTempPath(), "dc_hive_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    Directory.CreateDirectory(tempDir);
                    string name = Path.GetFileName(hiveFile);
                    string copy = Path.Combine(tempDir, name);
                    File.Copy(hiveFile, copy, true);
                    File.SetAttributes(copy, FileAttributes.Normal);
                    foreach (string ext in new string[] { ".LOG", ".LOG1", ".LOG2" })   // pending transactions of an unclean shutdown
                    {
                        try
                        {
                            string l = hiveFile + ext;
                            if (File.Exists(l)) { File.Copy(l, copy + ext, true); File.SetAttributes(copy + ext, FileAttributes.Normal); }
                        }
                        catch (Exception) { }
                    }
                    file = copy;
                }
                catch (Exception)
                {
                    try { if (tempDir != null && Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch (Exception) { }
                    tempDir = null;
                    file = hiveFile;   // could not copy: load in place
                }
            }
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(RegExe, "load HKLM\\" + mount + " \"" + file + "\"", null, null, o);
            if (rc != 0)
            {
                try { if (tempDir != null) Directory.Delete(tempDir, true); } catch (Exception) { }
                throw new IOException("Failed to mount the offline " + Path.GetFileName(hiveFile) + " hive (reg load exit " + rc + "): " + Proc.Tail(o, 4));
            }
            if (tempDir != null) lock (temps) temps[mount] = tempDir;
            return mount;
        }

        // Like Load, but returns null instead of throwing.
        public static string TryLoad(Job job, string hiveFile, string prefix, bool readOnly)
        {
            try { return Load(job, hiveFile, prefix, readOnly); }
            catch (Exception ex)
            {
                if (job != null) job.Log("Note: " + ex.Message.Split('\r')[0]);
                return null;
            }
        }

        public static bool Unload(Job job, string mount)
        {
            if (string.IsNullOrEmpty(mount)) return true;
            int rc = -1;
            for (int i = 0; i < 4 && rc != 0; i++)
            {
                if (i > 0) Thread.Sleep(600);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                StringBuilder o = new StringBuilder();
                try { rc = Proc.Run(RegExe, "unload HKLM\\" + mount, null, null, o); } catch (Exception) { rc = -1; }
            }
            if (rc != 0 && job != null)
                job.Log("Warning: could not unload the offline registry hive HKLM\\" + mount + " (reg unload exit " + rc +
                        "); it stays loaded until reboot and can keep its disk from detaching.");
            string tempDir = null;
            lock (temps) { if (temps.TryGetValue(mount, out tempDir)) temps.Remove(mount); }
            if (tempDir != null && rc == 0) { try { Directory.Delete(tempDir, true); } catch (Exception) { } }
            return rc == 0;
        }

        // Load, run, always unload.
        public static void With(Job job, string hiveFile, string prefix, bool readOnly, Action<string> act)
        {
            string mount = Load(job, hiveFile, prefix, readOnly);
            try { act(mount); }
            finally { Unload(job, mount); }
        }
    }

    // Writes one report per finished operation (what / when / source / target / result + the full log) and keeps a
    // running jobs.csv, so there is a record that a machine was imaged. Files live in <AppDir>\reports and can be
    // exported (copied) from the Tools tab.
    internal static class JobReport
    {
        public static string Folder
        {
            get
            {
                string d = Path.Combine(Ventoy.AppDir, "reports");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        private static string Safe(string s)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in s ?? "")
            {
                if (char.IsLetterOrDigit(c)) sb.Append(c);
                else if (sb.Length > 0 && sb[sb.Length - 1] != '-') sb.Append('-');
                if (sb.Length >= 40) break;
            }
            return sb.ToString().Trim('-');
        }

        public static string Csv(string s)
        {
            s = (s ?? "").Replace("\r", " ").Replace("\n", " ");
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        private static string NoteValue(List<KeyValuePair<string, string>> notes, string key)
        {
            StringBuilder sb = new StringBuilder();
            foreach (KeyValuePair<string, string> n in notes)
                if (string.Equals(n.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    if (sb.Length > 0) sb.Append("; ");
                    sb.Append(n.Value);
                }
            return sb.ToString();
        }

        // Returns the report's path, or null when it could not be written. redact is applied to every log line.
        public static string Write(Job job, Func<string, string> redact)
        {
            try
            {
                DateTime end = DateTime.Now;
                string result = job.Error != null ? "FAILED" : (job.Cancelled ? "CANCELLED" : "OK");
                string what = job.FirstPhase.Length > 0 ? job.FirstPhase : "Operation";
                List<KeyValuePair<string, string>> notes = job.Notes();
                string file = Path.Combine(Folder, job.Started.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Safe(what) + "-" + result + ".txt");

                StringBuilder sb = new StringBuilder();
                sb.Append("DriveCloner job report\r\n======================\r\n");
                sb.Append("Operation : ").Append(what).Append("\r\n");
                sb.Append("Result    : ").Append(result).Append("\r\n");
                sb.Append("Started   : ").Append(job.Started.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append("\r\n");
                sb.Append("Finished  : ").Append(end.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append("\r\n");
                sb.Append("Duration  : ").Append(((long)(end - job.Started).TotalSeconds).ToString(CultureInfo.InvariantCulture)).Append(" s\r\n");
                sb.Append("Machine   : ").Append(Environment.MachineName).Append(WinPeBuilder.IsWinPe() ? "  (rescue environment)" : "").Append("\r\n");
                foreach (KeyValuePair<string, string> n in notes)
                    sb.Append((n.Key + "          ").Substring(0, 10)).Append(": ").Append(n.Value).Append("\r\n");
                if (job.Error != null) sb.Append("\r\nERROR\r\n-----\r\n").Append(redact(job.Error)).Append("\r\n");
                if (job.Summary != null) sb.Append("\r\nSUMMARY\r\n-------\r\n").Append(redact(job.Summary)).Append("\r\n");
                sb.Append("\r\nLOG\r\n---\r\n");
                foreach (string line in job.History()) sb.Append(redact(line)).Append("\r\n");
                File.WriteAllText(file, sb.ToString(), Encoding.UTF8);

                string csv = Path.Combine(Folder, "jobs.csv");
                bool fresh = !File.Exists(csv);
                StringBuilder row = new StringBuilder();
                if (fresh) row.Append("Started,Finished,Seconds,Machine,Operation,Result,Source,Target,Hash,Error,Report\r\n");
                row.Append(Csv(job.Started.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))).Append(',')
                   .Append(Csv(end.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))).Append(',')
                   .Append(((long)(end - job.Started).TotalSeconds).ToString(CultureInfo.InvariantCulture)).Append(',')
                   .Append(Csv(Environment.MachineName)).Append(',').Append(Csv(what)).Append(',').Append(result).Append(',')
                   .Append(Csv(NoteValue(notes, "Source"))).Append(',').Append(Csv(NoteValue(notes, "Target"))).Append(',')
                   .Append(Csv(NoteValue(notes, "Hash"))).Append(',')
                   .Append(Csv(job.Error != null ? redact(job.Error.Split('\r')[0]) : "")).Append(',')
                   .Append(Csv(Path.GetFileName(file))).Append("\r\n");
                File.AppendAllText(csv, row.ToString(), Encoding.UTF8);
                return file;
            }
            catch (Exception) { return null; }
        }
    }

    // THE shared gate in front of every action that erases or repartitions a disk. It shows the disk's model, serial
    // number, size and partitions, and the user must type the DISK NUMBER to continue. Before the dialog is even shown
    // it REFUSES: the disk Windows is running from, the disk DriveCloner itself (or the rescue boot media) is on, the
    // disk that holds the source image, a disk that changed since it was picked, and - when an expected model / size is
    // given (deployment recipes) - any disk that does not match.
}
