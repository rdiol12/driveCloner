using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // Remote access to a PC booted from the rescue USB, for when its screen is broken or there is none: the screen over
    // VNC (TightVNC 2.x, GPL) and cmd / PowerShell over SSH (Microsoft's Win32-OpenSSH). Real Remote Desktop (RDP) does
    // not exist in WinPE, so these proven free tools stand in for it.
    //
    // Everything lives in a "remote-tools" folder next to DriveCloner.exe: the settings (remote-access.ini), the boot
    // script (rescue-remote.ps1, written from this file), and the downloaded TightVNC + OpenSSH. The in-app builder and
    // build-winpe.cmd both copy that folder into the image as X:\DriveCloner\remote and run the script with -Prepare,
    // which hooks it into startnet.cmd. At boot it turns the WinPE firewall off, starts the servers and answers the
    // "find rescue PCs" search that the Remote access window sends from another PC.
    internal sealed class RemoteSettings
    {
        public bool Enabled;
        public bool Vnc = true;
        public bool Ssh = true;
        public string Name = "RESCUE-PC";
        public string Password = "";

        public static RemoteSettings Load(string folder)
        {
            RemoteSettings s = new RemoteSettings();
            try
            {
                string f = Path.Combine(folder, RemoteAccess.IniName);
                if (!File.Exists(f)) return s;
                foreach (string raw in File.ReadAllLines(f))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0 || raw.TrimStart().StartsWith(";")) continue;
                    string k = raw.Substring(0, eq).Trim().ToLowerInvariant(), v = raw.Substring(eq + 1).Trim();
                    if (k == "enabled") s.Enabled = v == "1";
                    else if (k == "vnc") s.Vnc = v == "1";
                    else if (k == "ssh") s.Ssh = v == "1";
                    else if (k == "name") s.Name = v;
                    else if (k == "password64")
                    {
                        try { s.Password = Encoding.UTF8.GetString(Convert.FromBase64String(v)); } catch (Exception) { }
                    }
                }
            }
            catch (Exception) { }
            return s;
        }

        public void Save(string folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, RemoteAccess.IniName),
                "; DriveCloner rescue USB - remote access. Change it in DriveCloner: Boot USB > Remote access...\r\n" +
                "; The password is only encoded, not encrypted: it ends up on the USB stick, so use one just for this.\r\n" +
                "enabled=" + (Enabled ? "1" : "0") + "\r\n" +
                "vnc=" + (Vnc ? "1" : "0") + "\r\n" +
                "ssh=" + (Ssh ? "1" : "0") + "\r\n" +
                "name=" + (Name ?? "") + "\r\n" +
                "password64=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(Password ?? "")) + "\r\n", Encoding.ASCII);
        }
    }

    // One rescue PC that answered the search.
    internal sealed class RescuePc
    {
        public string Name = "", Model = "", From = "";
        public List<string> Ips = new List<string>();
        public bool Vnc, Ssh;
        public DateTime Seen;
        public string Ip { get { return Ips.Count > 0 ? Ips[0] : From; } }
    }

    internal static class RemoteAccess
    {
        public const string FolderName = "remote-tools";
        public const string IniName = "remote-access.ini";
        public const string ScriptName = "rescue-remote.ps1";
        public const int DiscoveryPort = 47123;
        public const string SshUser = "administrator";

        // TightVNC 2.x is GPL; 4.x changed to its own licence, so stay on the 2.8 line.
        public const string TightVncVersion = "2.8.91";
        public static string TightVncUrl { get { return "https://www.tightvnc.com/download/" + TightVncVersion + "/tightvnc-" + TightVncVersion + "-gpl-setup-64bit.msi"; } }
        public const string OpenSshUrl = "https://github.com/PowerShell/Win32-OpenSSH/releases/latest/download/OpenSSH-Win64.zip";

        public static string FolderFor(string appExe) { return Path.Combine(Path.GetDirectoryName(appExe) ?? ".", FolderName); }
        public static string AppFolder { get { return FolderFor(Application.ExecutablePath); } }

        public static bool HasVnc(string folder) { return File.Exists(Path.Combine(folder, @"TightVNC\tvnserver.exe")); }
        public static bool HasSsh(string folder) { return File.Exists(Path.Combine(folder, @"OpenSSH\sshd.exe")); }

        public static void WriteScript(string folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, ScriptName), BootScript.Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(true));
        }

        // Downloads whatever the settings need and the folder lacks. log gets one line per step.
        public static void EnsureTools(string folder, RemoteSettings s, Action<string> log)
        {
            Directory.CreateDirectory(folder);
            WriteScript(folder);
            string tmp = Path.Combine(Path.GetTempPath(), "DriveCloner-remote-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(tmp);
            try
            {
                if (s.Vnc && !HasVnc(folder))
                {
                    log("Downloading TightVNC " + TightVncVersion + " (GPL) for the screen...");
                    string msi = Path.Combine(tmp, "tightvnc.msi");
                    Fetch(TightVncUrl, msi);
                    // An administrative install only unpacks the MSI's files; nothing is installed on this PC.
                    string unpack = Path.Combine(tmp, "tightvnc");
                    log("Unpacking TightVNC...");
                    int rc = Proc.Run(Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                                      "/a \"" + msi + "\" /qn TARGETDIR=\"" + unpack + "\"", null, null, new StringBuilder());
                    string server = FindFile(unpack, "tvnserver.exe");
                    if (server == null) throw new IOException("TightVNC could not be unpacked (msiexec exit " + rc + ").");
                    CopyFolder(Path.GetDirectoryName(server), Path.Combine(folder, "TightVNC"));
                }
                if (s.Ssh && !HasSsh(folder))
                {
                    log("Downloading OpenSSH for Windows (Microsoft, free) for cmd and PowerShell...");
                    string zip = Path.Combine(tmp, "openssh.zip");
                    Fetch(OpenSshUrl, zip);
                    string unpack = Path.Combine(tmp, "openssh");
                    System.IO.Compression.ZipFile.ExtractToDirectory(zip, unpack);
                    string sshd = FindFile(unpack, "sshd.exe");
                    if (sshd == null) throw new IOException("The OpenSSH download did not contain sshd.exe.");
                    CopyFolder(Path.GetDirectoryName(sshd), Path.Combine(folder, "OpenSSH"));
                }
                File.WriteAllText(Path.Combine(folder, "SOURCES.txt"),
                    "Third-party programs in this folder (downloaded by DriveCloner from their official sites, unmodified):\r\n\r\n" +
                    "TightVNC " + TightVncVersion + " - GNU GPL v2. Source code: https://www.tightvnc.com/download.php\r\n" +
                    "OpenSSH for Windows (Win32-OpenSSH) - OpenSSH licence (BSD-style). Source: https://github.com/PowerShell/Win32-OpenSSH\r\n\r\n" +
                    "Optional: put SSH public keys (one per line) in a file named authorized_keys here to log in with a key.\r\n");
            }
            finally { try { Directory.Delete(tmp, true); } catch (Exception) { } }
        }

        private static void Fetch(string url, string dest)
        {
            using (WebClient wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "DriveCloner";
                wc.DownloadFile(url, dest);
            }
            if (!File.Exists(dest) || new FileInfo(dest).Length < 10000) throw new IOException("Could not download " + url);
        }

        private static string FindFile(string root, string name)
        {
            try { foreach (string f in Directory.GetFiles(root, name, SearchOption.AllDirectories)) return f; } catch (Exception) { }
            return null;
        }

        private static void CopyFolder(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
            foreach (string d in Directory.GetDirectories(src)) CopyFolder(d, Path.Combine(dst, Path.GetFileName(d)));
        }

        // Called by WinPeBuilder.Build after startnet.cmd is written, with boot.wim still mounted at mnt. Never fatal:
        // a problem here builds the image without remote access and says so in the log.
        public static void AddToImage(Job job, string mnt, string appExe)
        {
            string folder = FolderFor(appExe);
            RemoteSettings s = RemoteSettings.Load(folder);
            if (!s.Enabled) { job.Log("Remote access is off (turn it on under Boot USB > Remote access...)."); return; }
            try
            {
                job.Log("Adding remote access (" + (s.Vnc ? "screen over VNC" : "") + (s.Vnc && s.Ssh ? " + " : "") +
                        (s.Ssh ? "cmd/PowerShell over SSH" : "") + ")...");
                EnsureTools(folder, s, delegate(string line) { job.Log("  " + line); });
                string dst = Path.Combine(mnt, @"DriveCloner\remote");
                try { if (Directory.Exists(dst)) Directory.Delete(dst, true); } catch (Exception) { }
                CopyFolder(folder, dst);
                StringBuilder o = new StringBuilder();
                int rc = Proc.Run(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                                  "-NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(folder, ScriptName) + "\" -Prepare \"" + mnt + "\"",
                                  job, null, o);
                if (rc != 0 || o.ToString().IndexOf("REMOTE_PREPARED", StringComparison.Ordinal) < 0)
                    throw new IOException("the start-up hook could not be added (exit " + rc + "): " + Proc.Tail(o, 4));
                job.Log("  remote access will start by itself at boot - PC name " + s.Name +
                        (s.Vnc ? ", screen on port 5900" : "") + (s.Ssh ? ", SSH on port 22 (user " + SshUser + ")" : "") + ".");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { job.Log("Remote access could not be added (building without it): " + ex.Message.Split('\r')[0]); }
        }

        // ---- finding rescue PCs on the network -------------------------------------------------------------------

        // Sends the search to every local network and collects the answers until stop is set. found is called on the
        // background thread for each answer.
        public static void Search(Func<bool> stop, Action<RescuePc> found)
        {
            using (UdpClient udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)))
            {
                udp.EnableBroadcast = true;
                udp.Client.ReceiveTimeout = 500;
                byte[] ask = Encoding.ASCII.GetBytes("DCRESCUE?");
                DateTime next = DateTime.MinValue;
                while (!stop())
                {
                    if (DateTime.UtcNow >= next)
                    {
                        foreach (IPAddress b in BroadcastAddresses())
                            try { udp.Send(ask, ask.Length, new IPEndPoint(b, DiscoveryPort)); } catch (Exception) { }
                        next = DateTime.UtcNow.AddSeconds(3);
                    }
                    try
                    {
                        IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                        byte[] data = udp.Receive(ref from);
                        RescuePc pc = Parse(Encoding.UTF8.GetString(data), from.Address.ToString());
                        if (pc != null) found(pc);
                    }
                    catch (SocketException) { }
                }
            }
        }

        // "DCRESCUE1|NAME|ip1,ip2|vnc=5900|ssh=22|Maker Model"
        public static RescuePc Parse(string answer, string from)
        {
            if (answer == null || !answer.StartsWith("DCRESCUE1|")) return null;
            string[] p = answer.Split('|');
            if (p.Length < 5) return null;
            RescuePc pc = new RescuePc();
            pc.Name = p[1]; pc.From = from; pc.Seen = DateTime.Now;
            foreach (string ip in p[2].Split(',')) if (ip.Trim().Length > 0) pc.Ips.Add(ip.Trim());
            if (pc.Ips.Remove(from)) pc.Ips.Insert(0, from);   // the address that answered is the one that works from here
            pc.Vnc = p[3] != "vnc=off";
            pc.Ssh = p[4] != "ssh=off";
            if (p.Length > 5) pc.Model = p[5];
            return pc;
        }

        private static List<IPAddress> BroadcastAddresses()
        {
            List<IPAddress> list = new List<IPAddress> { IPAddress.Broadcast };
            try
            {
                foreach (System.Net.NetworkInformation.NetworkInterface n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    foreach (System.Net.NetworkInformation.UnicastIPAddressInformation u in n.GetIPProperties().UnicastAddresses)
                    {
                        if (u.Address.AddressFamily != AddressFamily.InterNetwork || u.IPv4Mask == null) continue;
                        byte[] a = u.Address.GetAddressBytes(), m = u.IPv4Mask.GetAddressBytes();
                        if (a[0] == 127) continue;
                        byte[] b = new byte[4];
                        for (int i = 0; i < 4; i++) b[i] = (byte)(a[i] | ~m[i]);
                        IPAddress ba = new IPAddress(b);
                        if (!list.Contains(ba)) list.Add(ba);
                    }
                }
            }
            catch (Exception) { }
            return list;
        }

        // ---- connecting from this PC -----------------------------------------------------------------------------

        public static string FindVncViewer()
        {
            List<string> c = new List<string>();
            c.Add(Path.Combine(AppFolder, @"TightVNC\tvnviewer.exe"));
            foreach (string pf in new string[] { Environment.GetEnvironmentVariable("ProgramW6432"), Environment.GetEnvironmentVariable("ProgramFiles"),
                                                  Environment.GetEnvironmentVariable("ProgramFiles(x86)") })
            {
                if (string.IsNullOrEmpty(pf)) continue;
                c.Add(Path.Combine(pf, @"TightVNC\tvnviewer.exe"));
                c.Add(Path.Combine(pf, @"uvnc bvba\UltraVNC\vncviewer.exe"));
                c.Add(Path.Combine(pf, @"RealVNC\VNC Viewer\vncviewer.exe"));
                c.Add(Path.Combine(pf, @"TigerVNC\vncviewer.exe"));
            }
            foreach (string f in c) if (File.Exists(f)) return f;
            return null;
        }

        public static string FindSshClient()
        {
            string[] c = { Path.Combine(Environment.SystemDirectory, @"OpenSSH\ssh.exe"),
                           Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Sysnative\OpenSSH\ssh.exe"),
                           Path.Combine(AppFolder, @"OpenSSH\ssh.exe") };
            foreach (string f in c) if (File.Exists(f)) return f;
            return null;
        }

        // Opens the rescue PC's screen. TightVNC's viewer takes the password on its command line; other viewers ask.
        public static string OpenScreen(string ip, string password)
        {
            string viewer = FindVncViewer();
            if (viewer == null)
                return "No VNC viewer was found on this PC. Press Save once with \"See the screen\" ticked - that downloads TightVNC, " +
                       "which includes a viewer - or install any VNC viewer and connect to " + ip + " (port 5900).";
            bool tight = Path.GetFileName(viewer).Equals("tvnviewer.exe", StringComparison.OrdinalIgnoreCase);
            string args = tight ? "-host=" + ip + " -port=5900" + (string.IsNullOrEmpty(password) ? "" : " -password=" + password) : ip + "::5900";
            Process.Start(new ProcessStartInfo(viewer, args) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(viewer) });
            return null;
        }

        // Opens a command prompt on the rescue PC (cmd; type powershell for PowerShell). The rescue PC makes new host keys
        // at every boot, so the client is told not to store or check them - otherwise the 2nd boot looks like an attack.
        public static string OpenCommandLine(string ip)
        {
            string ssh = FindSshClient();
            if (ssh == null)
                return "This PC has no SSH client. Windows 10 and 11 include one (Settings > Apps > Optional features > OpenSSH Client), " +
                       "or press Save once with \"Command line\" ticked, which downloads it.";
            string cmd = "/k title Rescue PC " + ip + " & \"" + ssh + "\" -o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL " + SshUser + "@" + ip;
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), cmd) { UseShellExecute = true });
            return null;
        }

        // ---- the script that runs in the rescue environment (written to remote-tools\rescue-remote.ps1) ----------
        private const string BootScript = @"# DriveCloner rescue USB - remote access: the screen over VNC (TightVNC) and cmd / PowerShell over SSH (OpenSSH).
# DriveCloner writes this file into the ""remote-tools"" folder next to the app. Both rescue builders copy that folder into
# the image as X:\DriveCloner\remote and run this script with -Prepare, which hooks it into startnet.cmd. At boot it
# then runs hidden, with no screen needed: firewall off, servers on, and it answers the ""find rescue PCs"" search.
#   -Prepare <mounted image folder>   build time, on the building PC
#   (no arguments)                    boot time, inside the rescue environment
param([string]$Prepare)

$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$DiscoveryPort = 47123

function Read-Settings {
    $s = @{ enabled = '0'; vnc = '1'; ssh = '1'; name = ''; password = '' }
    $f = Join-Path $Here 'remote-access.ini'
    if (Test-Path -LiteralPath $f) {
        foreach ($line in (Get-Content -LiteralPath $f)) {
            if ($line -match '^\s*([A-Za-z0-9]+)\s*=\s*(.*)$') { $s[$Matches[1].ToLower()] = $Matches[2].Trim() }
        }
    }
    if ($s['password64']) {
        try { $s['password'] = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($s['password64'])) } catch { }
    }
    return $s
}

$Set = Read-Settings

# ---------------------------------------------------------------- build time ---------------------------------------------
if ($Prepare) {
    $startnet = Join-Path $Prepare 'Windows\System32\startnet.cmd'
    $hook = 'start ""DriveCloner remote access"" /min powershell -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""%SystemDrive%\DriveCloner\remote\rescue-remote.ps1""'
    $lines = @()
    if (Test-Path -LiteralPath $startnet) { $lines = @(Get-Content -LiteralPath $startnet) }
    $lines = @($lines | Where-Object { $_ -notmatch 'rescue-remote\.ps1' })
    if ($Set.enabled -eq '1') {
        # right after wpeinit (which starts networking), before the app, so it runs even if the app never opens
        $at = 0
        for ($i = 0; $i -lt $lines.Count; $i++) { if ($lines[$i] -match '^\s*wpeinit') { $at = $i + 1; break } }
        if ($at -eq 0) { $lines = @('wpeinit') + $lines; $at = 1 }
        $lines = @($lines[0..($at - 1)]) + @($hook) + @(if ($at -lt $lines.Count) { $lines[$at..($lines.Count - 1)] })
    }
    Set-Content -LiteralPath $startnet -Value $lines -Encoding Ascii

    # A fixed PC name, so the rescue PC shows up under that name in the router's list and on the network.
    $name = ($Set.name -replace '[^A-Za-z0-9-]', '')
    if ($Set.enabled -eq '1' -and $name) {
        if ($name.Length -gt 15) { $name = $name.Substring(0, 15) }
        $hive = Join-Path $Prepare 'Windows\System32\config\SYSTEM'
        & reg.exe load 'HKLM\DCRemotePE' $hive | Out-Null
        try {
            $cs = 'HKLM\DCRemotePE\ControlSet001'
            & reg.exe add ""$cs\Control\ComputerName\ComputerName"" /v ComputerName /t REG_SZ /d $name /f | Out-Null
            & reg.exe add ""$cs\Control\ComputerName\ActiveComputerName"" /v ComputerName /t REG_SZ /d $name /f | Out-Null
            & reg.exe add ""$cs\Services\Tcpip\Parameters"" /v Hostname /t REG_SZ /d $name.ToLower() /f | Out-Null
            & reg.exe add ""$cs\Services\Tcpip\Parameters"" /v 'NV Hostname' /t REG_SZ /d $name.ToLower() /f | Out-Null
        }
        finally {
            [GC]::Collect(); [GC]::WaitForPendingFinalizers()
            & reg.exe unload 'HKLM\DCRemotePE' | Out-Null
        }
    }
    if ($Set.enabled -eq '1') { Write-Output 'REMOTE_PREPARED' } else { Write-Output 'REMOTE_OFF' }
    exit 0
}

# ---------------------------------------------------------------- boot time ----------------------------------------------
# Only inside the rescue environment (WinPE): it turns the firewall off, which must never happen on a normal Windows.
if (-not (Test-Path 'HKLM:\SYSTEM\CurrentControlSet\Control\MiniNT')) { exit 0 }
if ($Set.enabled -ne '1') { exit 0 }

$Log = Join-Path $env:SystemRoot 'Temp\DriveCloner-remote.log'
function Log([string]$m) { try { Add-Content -LiteralPath $Log -Value ((Get-Date -Format 'HH:mm:ss') + '  ' + $m) } catch { } }
function Run([string]$exe, [string[]]$arguments, [string]$shown) {
    if (-not $shown) { $shown = $arguments -join ' ' }
    try { $out = & $exe @arguments 2>&1 | Out-String; Log (""$exe $shown -> "" + $LASTEXITCODE + '  ' + $out.Trim()) }
    catch { Log (""$exe failed: "" + $_.Exception.Message) }
}
Log 'Remote access starting'
$Password = [string]$Set.password

# 1. Let other PCs in: the WinPE firewall blocks everything that comes in.
Run 'wpeutil.exe' @('DisableFirewall')

# 2. Command line: OpenSSH server. Log in as ""administrator"" with the password, or with a key in authorized_keys.
function Start-Ssh {
    $dir = Join-Path $Here 'OpenSSH'
    $sshd = Join-Path $dir 'sshd.exe'
    if (-not (Test-Path -LiteralPath $sshd)) { Log 'SSH: sshd.exe is missing'; return }
    if ($Password) { Run 'net.exe' @('user', 'Administrator', $Password, '/active:yes') 'user Administrator ******** /active:yes' }
    else { Run 'net.exe' @('user', 'Administrator', '/active:yes') }

    $pd = $env:ProgramData
    if (-not $pd) { $pd = Join-Path $env:SystemDrive 'ProgramData'; $env:ProgramData = $pd }
    $cfgDir = Join-Path $pd 'ssh'
    New-Item -ItemType Directory -Force -Path $cfgDir | Out-Null
    $keys = Join-Path $cfgDir 'administrators_authorized_keys'
    $ownKeys = Join-Path $Here 'authorized_keys'
    if (Test-Path -LiteralPath $ownKeys) { Copy-Item -LiteralPath $ownKeys -Destination $keys -Force }
    $pwAuth = 'no'
    if ($Password) { $pwAuth = 'yes' }
    @(
        'Port 22',
        ""PasswordAuthentication $pwAuth"",
        'PubkeyAuthentication yes',
        ('AuthorizedKeysFile ' + ($keys -replace '\\', '/')),
        'StrictModes no',
        'Subsystem sftp sftp-server.exe'
    ) | Set-Content -LiteralPath (Join-Path $cfgDir 'sshd_config') -Encoding Ascii

    # Fresh host keys every boot (the image is read-only RAM). The finder tells the SSH client not to remember them.
    if (-not (Test-Path -LiteralPath (Join-Path $cfgDir 'ssh_host_ed25519_key'))) { Run (Join-Path $dir 'ssh-keygen.exe') @('-A') }
    # sshd refuses key files that others can read: SYSTEM and Administrators only (by SID, so any language works).
    foreach ($f in @(Get-ChildItem -LiteralPath $cfgDir -Filter 'ssh_host_*' -ErrorAction SilentlyContinue) + @(Get-Item -LiteralPath $keys -ErrorAction SilentlyContinue)) {
        if ($f) { Run 'icacls.exe' @($f.FullName, '/inheritance:r', '/grant', '*S-1-5-18:F', '/grant', '*S-1-5-32-544:F') }
    }

    Run 'sc.exe' @('create', 'sshd', 'binPath=', $sshd, 'start=', 'demand', 'obj=', 'LocalSystem', 'DisplayName=', 'OpenSSH SSH Server')
    Run 'sc.exe' @('start', 'sshd')
    Start-Sleep -Seconds 3
    if (-not (Get-Process -Name sshd -ErrorAction SilentlyContinue)) {
        Log 'SSH: the service did not start - running sshd.exe directly'
        try { Start-Process -FilePath $sshd -WorkingDirectory $dir -WindowStyle Hidden } catch { Log ('SSH: ' + $_.Exception.Message) }
    }
}

# 3. Screen: TightVNC server, password protected. The VNC password is DES-scrambled with VNC's fixed key, as TightVNC stores it.
function VncPassword([string]$p) {
    $plain = New-Object byte[] 8
    $src = [Text.Encoding]::ASCII.GetBytes($p)
    [Array]::Copy($src, $plain, [Math]::Min(8, $src.Length))
    $des = New-Object Security.Cryptography.DESCryptoServiceProvider
    $des.Mode = [Security.Cryptography.CipherMode]::ECB
    $des.Padding = [Security.Cryptography.PaddingMode]::None
    $key = [byte[]](0xE8, 0x4A, 0xD6, 0x60, 0xC4, 0x72, 0x1A, 0xE0)
    $enc = $des.CreateEncryptor($key, (New-Object byte[] 8))
    return $enc.TransformFinalBlock($plain, 0, 8)
}

function Start-Vnc {
    $dir = Join-Path $Here 'TightVNC'
    $tvn = Join-Path $dir 'tvnserver.exe'
    if (-not (Test-Path -LiteralPath $tvn)) { Log 'VNC: tvnserver.exe is missing'; return }
    foreach ($root in @([Microsoft.Win32.Registry]::LocalMachine, [Microsoft.Win32.Registry]::CurrentUser)) {
        try {
            $k = $root.CreateSubKey('SOFTWARE\TightVNC\Server')
            if ($Password) {
                $k.SetValue('Password', [byte[]](VncPassword $Password), [Microsoft.Win32.RegistryValueKind]::Binary)
                $k.SetValue('UseVncAuthentication', 1, [Microsoft.Win32.RegistryValueKind]::DWord)
            } else {
                $k.SetValue('UseVncAuthentication', 0, [Microsoft.Win32.RegistryValueKind]::DWord)
            }
            $k.SetValue('AcceptRfbConnections', 1, [Microsoft.Win32.RegistryValueKind]::DWord)
            $k.SetValue('RfbPort', 5900, [Microsoft.Win32.RegistryValueKind]::DWord)
            $k.SetValue('LoopbackOnly', 0, [Microsoft.Win32.RegistryValueKind]::DWord)
            $k.SetValue('QueryAcceptOnTimeout', 1, [Microsoft.Win32.RegistryValueKind]::DWord)
            $k.SetValue('RunControlInterface', 0, [Microsoft.Win32.RegistryValueKind]::DWord)
            $k.SetValue('RemoveWallpaper', 0, [Microsoft.Win32.RegistryValueKind]::DWord)
            $k.Close()
        } catch { Log ('VNC settings: ' + $_.Exception.Message) }
    }
    # Service mode is what is known to work in WinPE; the plain application mode is the fallback.
    Run $tvn @('-install', '-silent')
    Run $tvn @('-start', '-silent')
    Start-Sleep -Seconds 3
    if (-not (Get-Process -Name tvnserver -ErrorAction SilentlyContinue)) {
        Log 'VNC: the service did not start - running tvnserver in application mode'
        try { Start-Process -FilePath $tvn -ArgumentList '-run' -WorkingDirectory $dir -WindowStyle Hidden } catch { Log ('VNC: ' + $_.Exception.Message) }
    }
}

if ($Set.ssh -eq '1') { try { Start-Ssh } catch { Log ('SSH: ' + $_.Exception.Message) } }
if ($Set.vnc -eq '1') { try { Start-Vnc } catch { Log ('VNC: ' + $_.Exception.Message) } }

function Get-Ips {
    $ips = @()
    try {
        foreach ($n in [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
            if ($n.OperationalStatus -ne 'Up' -or $n.NetworkInterfaceType -eq 'Loopback') { continue }
            foreach ($u in $n.GetIPProperties().UnicastAddresses) {
                $a = $u.Address
                if ($a.AddressFamily -eq 'InterNetwork' -and -not $a.ToString().StartsWith('169.254.')) { $ips += $a.ToString() }
            }
        }
    } catch { }
    return $ips
}

# 4. The network normally comes up by itself (wpeinit, then DriveCloner loads the PC's own network drivers). If there is
#    still no address after a while - e.g. the app could not open - load the bundled network drivers here.
$waited = 0
while (-not (Get-Ips) -and $waited -lt 90) { Start-Sleep -Seconds 5; $waited += 5 }
if (-not (Get-Ips)) {
    $nd = Join-Path (Split-Path -Parent $Here) 'net-drivers'
    if (Test-Path -LiteralPath $nd) {
        Log 'No network address yet - loading the bundled network drivers'
        foreach ($inf in @(Get-ChildItem -LiteralPath $nd -Recurse -Filter '*.inf' -ErrorAction SilentlyContinue)) { Run 'drvload.exe' @($inf.FullName) }
    }
    Run 'wpeutil.exe' @('InitializeNetwork')
    Run 'ipconfig.exe' @('/renew')
}
Log ('Addresses: ' + ((Get-Ips) -join ', ') + '   name: ' + $env:COMPUTERNAME)

# 5. Answer the ""find rescue PCs"" search (DriveCloner > Boot USB > Remote access on another PC). It sends a small UDP
#    broadcast; each rescue PC answers with its name, addresses and which servers run, so nobody needs this PC's screen.
$model = ''
try { $c = Get-WmiObject Win32_ComputerSystem; $model = ($c.Manufacturer + ' ' + $c.Model).Trim() } catch { }
$udp = $null
while ($true) {
    try {
        if (-not $udp) { $udp = New-Object Net.Sockets.UdpClient($DiscoveryPort); $udp.EnableBroadcast = $true }
        $from = New-Object Net.IPEndPoint([Net.IPAddress]::Any, 0)
        $data = $udp.Receive([ref]$from)
        $ask = [Text.Encoding]::ASCII.GetString($data)
        if ($ask.StartsWith('DCRESCUE?')) {
            $vnc = 'off'; if (Get-Process -Name tvnserver -ErrorAction SilentlyContinue) { $vnc = '5900' }
            $ssh = 'off'; if (Get-Process -Name sshd -ErrorAction SilentlyContinue) { $ssh = '22' }
            $answer = 'DCRESCUE1|' + $env:COMPUTERNAME + '|' + ((Get-Ips) -join ',') + '|vnc=' + $vnc + '|ssh=' + $ssh + '|' + ($model -replace '\|', '/')
            $bytes = [Text.Encoding]::UTF8.GetBytes($answer)
            [void]$udp.Send($bytes, $bytes.Length, $from)
        }
    }
    catch {
        Log ('Finder: ' + $_.Exception.Message)
        try { if ($udp) { $udp.Close() } } catch { }
        $udp = $null
        Start-Sleep -Seconds 2
    }
}
";
    }
}
