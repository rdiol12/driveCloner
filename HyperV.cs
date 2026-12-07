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
    internal sealed class VmInfo
    {
        public string Name = "";
        public string State = "";
        public string Generation = "";
        public string DiskPath = "";

        public override string ToString()
        {
            return Name + "   -   " + State + "   (generation " + Generation + (DiskPath.Length > 0 ? ", " + Path.GetFileName(DiskPath) : ", no disk") + ")";
        }
    }

    internal static class HyperV
    {
        private const string Cred =
            "$pw = " + Ps.ReadSecret + "\r\n" +
            "$cred = New-Object System.Management.Automation.PSCredential({0}, (ConvertTo-SecureString $pw -AsPlainText -Force))\r\n";

        public static List<VmInfo> List()
        {
            string text = Ps.Must(
                "Get-VM | ForEach-Object {\r\n" +
                "  $d = Get-VMHardDiskDrive -VM $_ | Sort-Object ControllerType, ControllerNumber, ControllerLocation | Select-Object -First 1\r\n" +
                "  \"{0}`t{1}`t{2}`t{3}\" -f $_.Name, $_.State, $_.Generation, $(if ($d) { $d.Path } else { '' })\r\n" +
                "}\r\n", null, 60000, "Could not list the Hyper-V virtual machines.");
            List<VmInfo> list = new List<VmInfo>();
            foreach (string line in text.Replace("\r", "").Split('\n'))
            {
                string[] f = line.Split('\t');
                if (f.Length < 4) continue;
                VmInfo v = new VmInfo();
                v.Name = f[0];
                v.State = f[1];
                v.Generation = f[2];
                v.DiskPath = f[3];
                list.Add(v);
            }
            return list;
        }

        public static string State(string vm)
        {
            return Ps.Must("(Get-VM -Name " + Ps.Q(vm) + ").State.ToString()", null, 60000, "Could not read the state of VM " + vm + ".").Trim();
        }

        // Current CPU usage percent of a running VM (from the host - no sign-in needed), or -1 if it can't be read.
        public static int CpuUsage(string vm)
        {
            try
            {
                string s = Ps.Must("(Get-VM -Name " + Ps.Q(vm) + ").CPUUsage", null, 30000, "").Trim();
                int c;
                return int.TryParse(s, out c) ? c : -1;
            }
            catch (Exception) { return -1; }
        }

        public static string BootDiskPath(string vm)
        {
            string raw = Ps.Must("$d = Get-VMHardDiskDrive -VMName " + Ps.Q(vm) + " | Sort-Object ControllerType, ControllerNumber, ControllerLocation | " +
                           "Select-Object -First 1\r\nif ($d) { $d.Path }", null, 60000, "Could not find the disk of VM " + vm + ".").Trim();
            // Defensive: ignore any stray progress/CLIXML noise and return the line that is an actual disk path.
            foreach (string line in raw.Replace("\r", "").Split('\n'))
            {
                string t = line.Trim();
                if (t.Length > 3 && (t[1] == ':' || t.StartsWith("\\\\", StringComparison.Ordinal)) &&
                    (t.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase) || t.EndsWith(".avhdx", StringComparison.OrdinalIgnoreCase) ||
                     t.EndsWith(".vhd", StringComparison.OrdinalIgnoreCase)))
                    return t;
            }
            return "";   // no virtual-disk path in the output (no disk, a pass-through disk, or only noise) - never hand back raw text
        }

        public static void Checkpoint(string vm, string name)
        {
            Ps.Must("Checkpoint-VM -Name " + Ps.Q(vm) + " -SnapshotName " + Ps.Q(name), null, 600000,
                    "Could not take a checkpoint of VM " + vm + ".");
        }

        public static void StartAndSignIn(string vm, string user, string password)
        {
            Ps.Must(string.Format(Cred, Ps.Q(user)) +
                "if ((Get-VM -Name " + Ps.Q(vm) + ").State -ne 'Running') { Start-VM -Name " + Ps.Q(vm) + " }\r\n" +
                "$until = (Get-Date).AddMinutes(5)\r\n" +
                "while ($true) {\r\n" +
                "  try { Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock { 1 } | Out-Null; break }\r\n" +
                "  catch {\r\n" +
                "    if ($_.Exception.Message -match 'credential|password|user name') { throw 'The VM refused the user name or password: ' + $_.Exception.Message }\r\n" +
                "    if ((Get-Date) -gt $until) { throw 'Could not sign in to the VM within 5 minutes: ' + $_.Exception.Message }\r\n" +
                "    Start-Sleep -Seconds 5\r\n" +
                "  }\r\n" +
                "}\r\n", password, 420000, "Could not start or sign in to VM " + vm + ".");
        }

        public static void Start(string vm)
        {
            Ps.Must("if ((Get-VM -Name " + Ps.Q(vm) + ").State -ne 'Running') { Start-VM -Name " + Ps.Q(vm) + " }",
                    null, 120000, "Could not start VM " + vm + ".");
        }

        public static void Stop(string vm)
        {
            Ps.Must("Stop-VM -Name " + Ps.Q(vm) + " -TurnOff -Force -ErrorAction SilentlyContinue", null, 120000,
                    "Could not turn off VM " + vm + ".");
        }

        // Looks inside the VM for the usual reasons Sysprep fails, BEFORE running it: Store apps installed for one user
        // only (not provisioned for all users) and a pending restart. Returns one line per finding; empty = nothing found
        // or the check itself could not run (it never blocks Sysprep).
        public static List<string> SysprepPrecheck(string vm, string user, string password)
        {
            List<string> found = new List<string>();
            try
            {
                string text = Ps.Must(string.Format(Cred, Ps.Q(user)) +
                    "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock {\r\n" +
                    "  $ErrorActionPreference = 'SilentlyContinue'\r\n" +
                    "  $prov = @(Get-AppxProvisionedPackage -Online | ForEach-Object { $_.DisplayName })\r\n" +
                    "  Get-AppxPackage -AllUsers | Where-Object { -not $_.IsFramework -and $_.SignatureKind -ne 'System' -and -not $_.NonRemovable -and ($prov -notcontains $_.Name) } |\r\n" +
                    "    Select-Object -ExpandProperty Name -Unique | ForEach-Object { 'DCFIND APPX ' + $_ }\r\n" +
                    "  if (Test-Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Component Based Servicing\\RebootPending') { 'DCFIND PENDING a Windows servicing restart is pending' }\r\n" +
                    "  if (Test-Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\WindowsUpdate\\Auto Update\\RebootRequired') { 'DCFIND PENDING a Windows Update restart is pending' }\r\n" +
                    "  if (Get-BitLockerVolume | Where-Object { $_.VolumeType -eq 'OperatingSystem' -and $_.ProtectionStatus -eq 'On' }) { 'DCFIND BITLOCKER the Windows drive is BitLocker-protected (Sysprep refuses to run)' }\r\n" +
                    "}\r\n", password, 180000, "Could not check VM " + vm + " before Sysprep.");
                foreach (string raw in text.Replace("\r", "").Split('\n'))
                {
                    int i = raw.IndexOf("DCFIND ", StringComparison.Ordinal);
                    if (i >= 0) found.Add(raw.Substring(i + 7).Trim());
                }
            }
            catch (Exception) { }
            return found;
        }

        // Removes the per-user Store apps that block Sysprep (installed for a user but not provisioned for all users).
        // Provisioning them to keep them is not reliable - Windows refuses it (0x8051100f) and a failed attempt leaves
        // the AppX state corrupted (Sysprep then dies with 0x800703fa), so removal is the supported fix (it is what
        // Microsoft's own Sysprep guidance says). Removes the package for every user AND any provisioned copy, then
        // verifies it is gone. Returns one line per app ("OK <name>" removed / "FAILED <name> : why").
        public static List<string> RemoveBlockingAppx(string vm, string user, string password, List<string> names)
        {
            List<string> outList = new List<string>();
            if (names == null || names.Count == 0) return outList;
            StringBuilder arr = new StringBuilder();
            foreach (string n in names) { if (arr.Length > 0) arr.Append(','); arr.Append("'").Append(n.Replace("'", "''")).Append("'"); }
            try
            {
                string text = Ps.Must(string.Format(Cred, Ps.Q(user)) +
                    "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock {\r\n" +
                    "  $ErrorActionPreference='SilentlyContinue'\r\n" +
                    "  $names = @(" + arr + ")\r\n" +
                    "  foreach ($n in $names) {\r\n" +
                    "    Get-AppxPackage -AllUsers -Name $n | ForEach-Object { Remove-AppxPackage -Package $_.PackageFullName -AllUsers -ErrorAction SilentlyContinue }\r\n" +
                    "    Get-AppxProvisionedPackage -Online | Where-Object { $_.DisplayName -eq $n } | ForEach-Object { Remove-AppxProvisionedPackage -Online -PackageName $_.PackageName -ErrorAction SilentlyContinue }\r\n" +
                    "    if (Get-AppxPackage -AllUsers -Name $n) { 'DCRM FAILED ' + $n + ' : could not be removed' } else { 'DCRM OK ' + $n }\r\n" +
                    "  }\r\n" +
                    "}\r\n", password, 420000, "Could not remove the blocking apps in VM " + vm + ".");
                foreach (string raw in text.Replace("\r", "").Split('\n'))
                {
                    int i = raw.IndexOf("DCRM ", StringComparison.Ordinal);
                    if (i >= 0) outList.Add(raw.Substring(i + 5).Trim());
                }
            }
            catch (Exception ex) { outList.Add("FAILED : " + ex.Message.Split('\r', '\n')[0]); }
            return outList;
        }

        // KEEP the Sysprep-blocking apps instead of removing them: provisions each one for ALL users (current and future)
        // from its installed folder, so Sysprep no longer sees "installed for a user but not provisioned". Merely
        // installing it for every existing user would NOT help - Sysprep needs it provisioned. Best effort: Windows
        // refuses some packages (e.g. 0x8051100f, missing dependencies or license), so each one is verified afterwards.
        // Returns one line per app ("OK <name>" provisioned / "FAILED <name> : why"); the caller removes the failures.
        public static List<string> ProvisionBlockingAppx(string vm, string user, string password, List<string> names)
        {
            List<string> outList = new List<string>();
            if (names == null || names.Count == 0) return outList;
            StringBuilder arr = new StringBuilder();
            foreach (string n in names) { if (arr.Length > 0) arr.Append(','); arr.Append("'").Append(n.Replace("'", "''")).Append("'"); }
            try
            {
                string text = Ps.Must(string.Format(Cred, Ps.Q(user)) +
                    "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock {\r\n" +
                    "  $names = @(" + arr + ")\r\n" +
                    "  foreach ($n in $names) {\r\n" +
                    "    $p = Get-AppxPackage -AllUsers -Name $n -ErrorAction SilentlyContinue | Sort-Object Version -Descending | Select-Object -First 1\r\n" +
                    "    if (-not $p -or -not $p.InstallLocation) { 'DCPROV FAILED ' + $n + ' : not installed / no install folder'; continue }\r\n" +
                    "    try { Add-AppxProvisionedPackage -Online -FolderPath $p.InstallLocation -SkipLicense -ErrorAction Stop | Out-Null }\r\n" +
                    "    catch { 'DCPROV FAILED ' + $n + ' : ' + $_.Exception.Message.Split([char]10)[0].Trim(); continue }\r\n" +
                    "    if (Get-AppxProvisionedPackage -Online | Where-Object { $_.DisplayName -eq $n }) { 'DCPROV OK ' + $n }\r\n" +
                    "    else { 'DCPROV FAILED ' + $n + ' : Windows did not keep it provisioned' }\r\n" +
                    "  }\r\n" +
                    "}\r\n", password, 600000, "Could not provision the blocking apps in VM " + vm + ".");
                foreach (string raw in text.Replace("\r", "").Split('\n'))
                {
                    int i = raw.IndexOf("DCPROV ", StringComparison.Ordinal);
                    if (i >= 0) outList.Add(raw.Substring(i + 7).Trim());
                }
            }
            catch (Exception ex) { outList.Add("FAILED : " + ex.Message.Split('\r', '\n')[0]); }
            return outList;
        }

        public static void StartSysprep(string vm, string user, string password, bool quiet)
        {
            // /quiet hides Sysprep's window (and its error dialog) - good for an automated run, but a failure is then
            // invisible inside the VM. Unticking it lets Sysprep show its window and any error on the VM's console.
            string args = quiet
                ? "'/generalize','/oobe','/shutdown','/quiet'"
                : "'/generalize','/oobe','/shutdown'";
            Ps.Must(string.Format(Cred, Ps.Q(user)) +
                "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock {\r\n" +
                "  $exe = Join-Path $env:WINDIR 'System32\\Sysprep\\sysprep.exe'\r\n" +
                "  if (Get-Process sysprep -ErrorAction SilentlyContinue) { throw 'Sysprep is already open in the VM - close it there first.' }\r\n" +
                "  Start-Process -FilePath $exe -ArgumentList " + args + "\r\n" +
                "}\r\n", password, 120000, "Could not start Sysprep in VM " + vm + ".");
        }

        public static bool? SysprepRunning(string vm, string user, string password)
        {
            StringBuilder output = new StringBuilder();
            try
            {
                int code = Ps.Run(string.Format(Cred, Ps.Q(user)) +
                    "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock { [bool](Get-Process sysprep -ErrorAction SilentlyContinue) }\r\n",
                    password, 60000, output);
                if (code != 0) return null;
            }
            catch (Exception) { return null; }
            string text;
            lock (output) text = output.ToString();
            if (text.IndexOf("True", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (text.IndexOf("False", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return null;
        }

        // Reads the live Windows deployment state (ImageState) inside the RUNNING VM, so the caller can tell whether it is
        // ALREADY Sysprepped (generalized) before trying to Sysprep it again. ImageState is the reliable signal (the same
        // one ReadSysprep uses offline): "IMAGE_STATE_COMPLETE" = a normal/specialized install, anything containing
        // "GENERALIZE" = already generalized. Returns the raw ImageState string, or null if it could not be read.
        public static string LiveImageState(string vm, string user, string password)
        {
            StringBuilder output = new StringBuilder();
            try
            {
                int code = Ps.Run(string.Format(Cred, Ps.Q(user)) +
                    "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock {\r\n" +
                    "  $p = 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Setup\\State'\r\n" +
                    "  $v = (Get-ItemProperty -Path $p -Name ImageState -ErrorAction SilentlyContinue).ImageState\r\n" +
                    "  if ($v) { 'DCIMG ' + $v }\r\n" +
                    "}\r\n", password, 60000, output);
                if (code != 0) return null;
            }
            catch (Exception) { return null; }
            string text; lock (output) text = output.ToString();
            foreach (string raw in text.Replace("\r", "").Split('\n'))
            {
                int i = raw.IndexOf("DCIMG ", StringComparison.Ordinal);
                if (i >= 0) return raw.Substring(i + 6).Trim();
            }
            return null;
        }

        // Clears a stale "already generalized" marker INSIDE the running VM so Sysprep can run again: resets ImageState
        // to IMAGE_STATE_COMPLETE and GeneralizationState/CleanupState to their ready values (7 / 2), and deletes
        // Sysprep_succeeded.tag. Deleting the .tag alone does NOT unblock a re-run - ImageState is what Sysprep checks -
        // so all four are reset together. Use only when the reported generalized state is wrong/stale. Returns a status
        // line (never throws - a failure is reported to the log so the caller can still proceed).
        public static string ClearSysprepMarker(string vm, string user, string password)
        {
            try
            {
                string text = Ps.Must(string.Format(Cred, Ps.Q(user)) +
                    "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock {\r\n" +
                    "  $ErrorActionPreference='SilentlyContinue'\r\n" +
                    "  Set-ItemProperty -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Setup\\State' -Name ImageState -Value 'IMAGE_STATE_COMPLETE'\r\n" +
                    "  Set-ItemProperty -Path 'HKLM:\\SYSTEM\\Setup\\Status\\SysprepStatus' -Name GeneralizationState -Value 7 -Type DWord\r\n" +
                    "  Set-ItemProperty -Path 'HKLM:\\SYSTEM\\Setup\\Status\\SysprepStatus' -Name CleanupState -Value 2 -Type DWord\r\n" +
                    "  $tag = Join-Path $env:WINDIR 'System32\\Sysprep\\Sysprep_succeeded.tag'\r\n" +
                    "  if (Test-Path $tag) { Remove-Item $tag -Force }\r\n" +
                    "  $now = (Get-ItemProperty -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Setup\\State' -Name ImageState).ImageState\r\n" +
                    "  'DCCLR ImageState is now ' + $now\r\n" +
                    "}\r\n", password, 120000, "Could not clear the Sysprep marker in VM " + vm + ".");
                foreach (string raw in text.Replace("\r", "").Split('\n'))
                {
                    int i = raw.IndexOf("DCCLR ", StringComparison.Ordinal);
                    if (i >= 0) return "Marker cleared - " + raw.Substring(i + 6).Trim();
                }
                return "Marker cleared.";
            }
            catch (Exception ex) { return "WARNING: could not clear the marker (" + ex.Message.Split('\r', '\n')[0] + ") - Sysprep may refuse to run."; }
        }

        public static string SysprepErrors(string vm, string user, string password)
        {
            try
            {
                return Ps.Must(string.Format(Cred, Ps.Q(user)) +
                    "Invoke-Command -VMName " + Ps.Q(vm) + " -Credential $cred -ScriptBlock {\r\n" +
                    "  $log = Join-Path $env:WINDIR 'System32\\Sysprep\\Panther\\setuperr.log'\r\n" +
                    "  if (Test-Path $log) { Get-Content $log -Tail 12 }\r\n" +
                    "}\r\n", password, 60000, "");
            }
            catch (Exception) { return ""; }
        }
    }

    // ------------------------------------------------------------------------------------
    //  New Modules: UserAccountExtractor, UtilmanRecoveryManager, OfflineSamInspector, OfflineSamHashExtractor
    // ------------------------------------------------------------------------------------
}
