# DriveCloner

A Windows drive **clone / backup / restore** tool that can also build its own bootable **WinPE
"rescue USB"**, so you can image and restore a machine even when its Windows won't boot.

It is a single self-contained `DriveCloner.exe` (a .NET Framework 4 WinForms app). The same exe runs
both on a normal Windows desktop and inside the WinPE rescue environment it builds.

---

## Building

You need Windows — the build uses the C# compiler (`csc.exe`) that ships with the .NET Framework 4,
so there is nothing to install.

```cmd
Build.cmd
```

This compiles `DriveCloner.cs` plus the helper files (`ImageHiveReader.cs`, `HiveHashExtractor.cs`,
`PasswordCracker.cs`, `ImagingHelpers.cs`) into `DriveCloner.exe`, using `app.manifest` and `app.ico`.

The built exe is **not** committed to the repo — it is produced by the build. See
[Releases](#releases) for prebuilt binaries.

---

## Encrypted vault backups

On the **Back up a drive** tab, choose *Exact copy of the drive* and tick **Encrypt with a password, only store what
changed (vault)**. *Save to* becomes a folder (a USB drive, second disk or network share). The backup is made by
[restic](https://restic.net) (BSD-2-Clause, free to redistribute):

- **Encrypted** with AES-256 under your password. DriveCloner never stores the password; without it the vault cannot
  be opened by anyone.
- **Compressed** (zstd) and **incremental**: each run reads the whole drive again, but only chunks that changed are
  stored, so many dated versions fit in little space.
- **Restore**: *Restore a backup* tab, Browse..., open the vault folder and pick its `config` file, press Restore,
  type the password and pick a dated version. **Check this backup** reads back and decrypts everything in the vault.

`restic.exe` is looked for next to `DriveCloner.exe`; when it is missing DriveCloner downloads the latest release for
the PC's processor (amd64 / arm64) from GitHub, checks its SHA-256 and saves it there. The rescue USB builders (in-app
and `build-winpe.cmd`) copy a `restic.exe` that sits next to them into the image, so vaults work offline in WinPE.
For an ARM64 rescue USB, put the arm64 `restic.exe` there.

---

## The rescue USB (WinPE)

The rescue USB is a minimal bootable WinPE that auto-launches DriveCloner, so you can back up or
restore a drive on a PC that can't boot its own Windows. It's designed to be dropped onto a
[Ventoy](https://www.ventoy.net) USB drive.

### Building the ISO

Two ways, both producing `DriveClonerPE.iso`:

- **From the app:** *Build rescue ISO* — answer the prompts (capture this PC's network drivers,
  add Wi-Fi, etc.).
- **From the command line:** run `build-winpe.cmd` as Administrator.

Either way needs the **Windows ADK** and the **Windows PE add-on**; they're downloaded and installed
silently the first time (a couple of GB) and reused afterwards. ~8 GB free is recommended.

Then copy `DriveClonerPE.iso` onto your Ventoy drive and boot it. It starts to a Windows 11-style desktop
(desktop icons, taskbar, a Start menu with the tools by category, Restart / Shut down) with DriveCloner
open on it. **This PC** opens [Explorer++](https://explorerplusplus.com) (free, GPL v3), which
`build-winpe.cmd` downloads; set `NOEXPLORERPP=1` to leave it out. Every CI build also boots the ISO in a
virtual machine and saves screenshots (the `boot-screenshots` artifact).

### Windows-desktop rescue USB (Win10XPE)

The normal ISO above already has DriveCloner's own Windows-style desktop. For Microsoft's real Explorer instead
(taskbar, Start menu,
Wi-Fi, sound, browser and your tools, in the spirit of Sergei Strelec's WinPE), build it with
**[Win10XPE](https://win10xpe.sourceforge.io)** and add DriveCloner as a plugin. Win10XPE is a free,
long-running PE builder that supports Windows 11; it builds from **your own** Windows ISO, so nothing
unlicensed is shipped.

1. Download Win10XPE and unpack it (e.g. `C:\Win10XPE`). For extra tools also unpack the
   **Win10XPE Addon** pack into it.
2. Run `pe-builder\Win10XPE\install-plugin.cmd "C:\Win10XPE"`. It copies the plugin
   (`DriveCloner_XPE.Script`), `DriveCloner.exe` and `net-drivers` into `Projects\Win10XPE\Apps\Backup`.
3. Open `Win10XPE.exe`, point **Source** at a mounted Windows 11 ISO.
4. Tick **Apps > Backup > DriveCloner** (desktop icon, Start, taskbar pin, opens at startup; it adds
   .NET by itself) and **Components > MS PowerShell** (from the Addon pack; DriveCloner needs it).
5. Recommended free plugins from the Addon pack: **Snappy Driver Installer** (driver packs for
   almost any PC), **TestDisk** (lost partitions / PhotoRec), **Notepad++**, **WinDirStat**, **HxD**,
   **Process Explorer**, **BGInfo**. The Addon pack also has plugins for commercial programs; only
   tick those if you own a licence.
6. Press **Build**, then copy the ISO onto your Ventoy USB.

**Tools menu.** At boot, `DriveCloner.exe /startmenu` fills Start with category folders (Backup & Restore,
Disk Tools, Passwords & Accounts, Network & Remote, Boot & Recovery, Drivers, Utilities) holding DriveCloner's
own features and every free tool it finds. The app has the same list on its **All tools** page (on full
Windows too). Add your own tools by putting them in `extra-tools\<Category>\` or listing them in
`tools-menu.txt` next to `DriveCloner.exe` (`Category | Name | program | arguments | hint`).

**Generalize for imaging** (All tools > Backup & Restore) runs Sysprep on a Windows and shuts it down. Boot
the USB again and DriveCloner offers to capture it into a `.wim` on a USB stick or network share.

The plain ADK rescue ISO (above) still works and stays the quick option.
### ARM laptops (experimental)

Windows-on-ARM laptops (Snapdragon HP, Lenovo, Surface ...) cannot boot the normal x64 rescue image.
In normal Windows on such a laptop `DriveCloner.exe` runs as it is. For the rescue USB, build a
separate ARM64 image from the command line (on any PC, x64 is fine):

```
build-winpe.cmd arm64
```

This produces `DriveClonerPE-arm64.iso`. **It has not been tested on real ARM hardware yet.**

- **ADK:** needs a recent Windows ADK + WinPE add-on (early 2025 or newer). Older ones lack
  the `WinPE-x64-Support` component (x64 emulation inside ARM64 WinPE); the script warns and builds
  without it.
- **Drivers:** ARM laptops need their maker's **ARM64** drivers for the disk, network and USB ports.
  Put them (unpacked, `.inf`-based) in `drivers-arm64` next to the script, and network drivers in
  `net-drivers-arm64`. The x64 `drivers` / `net-drivers` folders are not used for this image.
- **Booting:** Ventoy's ARM64 support is experimental and does not work with Secure Boot, which
  these laptops ship with enabled. Write the ISO to its own USB stick (e.g. with Rufus) instead.
- **If the app does not start:** run `Build.cmd x64` to make `DriveCloner-x64.exe`, keep it next to
  the script and rebuild. The image then also tries that x64-only exe under emulation.
- **Not included yet:** Wi-Fi (use Ethernet or a USB network adapter with an ARM64 driver), and the
  in-app *Build rescue ISO* button, which still makes the x64 image only.

### Wired networking

WinPE needs a driver for the PC's network card before the "internet line" (wired Ethernet) or an
SMB network backup/restore will work. DriveCloner handles this in layers:

1. **WinPE's built-in drivers** cover many common Ethernet chipsets, so `wpeinit` often brings the
   line up at boot with nothing extra.
2. **Borrowed drivers** — on boot the app loads the booted machine's own network drivers from an
   installed Windows (including a `Windows.old`) on any attached disk.
3. **The `net-drivers` folder** (see below) — a fallback for machines with no installed Windows to
   borrow from, e.g. a bare-metal restore onto an erased disk.

After loading drivers it verifies the adapter actually got an IP and reports either
`Network ready (wired x.x.x.x)` or exactly what to try next (cable/link light, `net-drivers`,
USB-Ethernet / phone tether).

### The `net-drivers` folder

To guarantee wired networking on hardware whose NIC isn't covered above, drop your network card's
driver (its `.inf` tree, any subfolders) into a folder named **`net-drivers`** next to
`DriveCloner.exe` / `build-winpe.cmd` **before building the ISO**. Those drivers are:

- **injected into WinPE**, so `wpeinit` brings the line up at boot, and
- **copied into the ISO** for the app to load as a runtime fallback.

(You can export a PC's drivers from the app and point this folder at them.)

### Full driver pack (Snappy Driver Installer Origin)

**Tools → Driver pack** puts [Snappy Driver Installer Origin](https://www.glenn.delahoy.com/snappy-driver-installer-origin/)
(free, GPL) and its driver packs on the USB stick, in `DriveCloner-tools\SDIO` — nothing is committed
to git or baked into the ISO, so it works with the app's own ISO and the Win10XPE build alike. Pick
*Network, disk and chipset drivers* (tick LAN, WLAN-WiFi, MassStorage, Chipset, USB, CardReader and
Touchpad in SDIO's update list; a few GB) or *Every driver pack* (tens of GB). DriveCloner then reads
the packs once and writes a small hardware-ID index next to them.

At start-up the rescue USB lists the devices that have **no driver**, looks their hardware IDs up in
that index, unpacks only the matching drivers and loads them with `drvload` — disk controllers
(Intel RST/VMD, RAID), network and Wi-Fi cards, chipset, USB and input. Graphics, sound and printer
drivers are never loaded. The restore-to-different-PC step also adds the matching drivers to the
restored Windows.

### Adding Wi-Fi (experimental)

WinPE has **no Wi-Fi support by default** — wired Ethernet or USB tethering is always the reliable
option. DriveCloner can *graft* a WLAN stack into the rescue image so the app's **Connect to Wi-Fi**
button can work, but it's hardware-dependent and best-effort.

To add it, choose **Build rescue ISO → Add Wi-Fi support**. For Wi-Fi that loads on *every* PC, the
rescue needs WLAN files matching its own build (Windows 11 24H2); when asked, point it at a
Windows 11 24H2 installation ISO and it extracts the Wi-Fi-capable recovery image (WinRE) once and
reuses it. Supported: open and WPA2-Personal networks. Not supported here: WPA3-only, enterprise
(802.1X), captive portals and hidden SSIDs — use a cable or tether for those.

If a rescue USB was built without Wi-Fi, the app says so plainly instead of failing cryptically.

### Remote access (when the screen doesn't work)

The rescue USB can be reached over the network from another PC: **see and control its screen** and
open **cmd or PowerShell** on it. It starts by itself at boot, so a broken screen or no keyboard
doesn't matter. Real Remote Desktop (RDP) doesn't exist inside WinPE, so it uses two proven free tools:

| What | Tool | Licence |
|------|------|---------|
| Screen | [TightVNC](https://www.tightvnc.com/) 2.8 server (port 5900) | GPL v2 |
| cmd / PowerShell (and file copy over SFTP) | [OpenSSH for Windows](https://github.com/PowerShell/Win32-OpenSSH) (port 22) | BSD-style |

**Turn it on:** in the app, **Boot USB → Remote access...** → tick *Start remote access*, pick a PC
name and a password → **Save**. That downloads TightVNC and OpenSSH from their official sites into a
`remote-tools` folder next to `DriveCloner.exe`. Then build the rescue ISO (in the app, or with
`build-winpe.cmd`, which picks up the same folder).

**At boot** (no screen needed) the rescue PC turns the WinPE firewall off, starts both servers, sets
the password for the `administrator` account, and waits to be found. If no network address appears
within ~90 seconds it also loads the bundled `net-drivers`. Its log is `X:\Windows\Temp\DriveCloner-remote.log`.

**Connect from another PC** on the same network: open **Boot USB → Remote access...** there. It lists
every rescue PC that answers (name, IP, model) with buttons for **See screen** (TightVNC viewer) and
**Command line** (`ssh administrator@<ip>`; type `powershell` for PowerShell). Any VNC viewer or SSH
client works too, using the IP the list or your router shows.

Notes: the screen password uses only its first 8 characters (a VNC limit), and the password is
stored on the USB stick, so use one just for this. Optional: put SSH public keys in
`remote-tools\authorized_keys` to log in with a key. Use it on a network you trust: VNC itself is not
encrypted (SSH is). Not added to ARM64 images built without x64 emulation.
### Network boot (PXE)

Boot USB > **Network boot (PXE)...** starts other PCs on the same network from the rescue ISO with no USB stick. Pick the ISO (ours or a Win10XPE build), press Start, then pick network/PXE boot in the other PC's boot menu. This PC only answers PCs that ask to network boot (proxyDHCP, like pixiecore and dnsmasq's proxy mode), and the router keeps handing out addresses. The boot itself uses [iPXE](https://ipxe.org)'s Microsoft-signed build and [wimboot](https://ipxe.org/wimboot), downloaded the first time, so it works on UEFI with Secure Boot on and on legacy BIOS. It needs a normal Windows PC as the server, a cable on the PC that boots, and the window kept open.

## New machine SID (without Sysprep)

**Recovery & Accounts > New Machine SID...** gives a cloned Windows its own machine SID while it is not
running (boot the rescue USB). Since the 2025 updates, PCs with the same SID can't sign in to each other.
It works like the old NewSID: the SID is rewritten in the registry (SAM, SECURITY, SYSTEM, SOFTWARE, every
user's hives, keys named after the SID) and in the permissions of every file, so programs, accounts, the
computer name and the domain stay as they are. Not supported by Microsoft. Each user loses saved passwords
(Credential Manager, browser logins, EFS) and the Windows Hello PIN. The registry is copied to
`DriveCloner-SidBackup` on that drive first, and the dialog offers **Undo**. A Windows that is hibernated
or was shut down with Fast Startup is refused.

## Restoring single files and folders

On the *Restore a backup* page pick the backup and press **Restore files...**. The backup is opened
read-only with Windows' own tools (DISM mounts a `.wim`; diskpart attaches a `.vhd` or Hyper-V
`.vhdx` through a throw-away child disk, so the backup file never changes). A built-in browser
(folders, ticked files, search by name) then copies what you tick with **robocopy** (backup mode,
timestamps kept). It works the same in the rescue USB, which has no Explorer, and in normal Windows,
where *Open in Explorer* is also offered. Raw `.img` backups open in 7-Zip File Manager when
`7zFM.exe` is in a `7-Zip` folder next to `DriveCloner.exe` or in `\Tools\7-Zip` on the USB.

## Recovering deleted files

**Start > Backup & Restore > Recover deleted files** finds files deleted from a drive or USB stick and copies them to
another drive. Pick the drive, press **Scan**, tick the files (filter by Pictures, Documents, Videos, ... or search),
look at the preview, and press **Recover**. The files go into a "Recovered from D: <date>" folder, in their old
folders. The scanned drive is only read: nothing on it changes.

- **NTFS**: every file record in the master file table that is no longer in use, with its folder rebuilt from the
  parent records. Small files (under about 700 bytes) live in the record itself.
- **FAT32 / FAT16 and exFAT** (USB sticks, SD cards): deleted folder entries. On FAT a name that had no long name
  loses its first letter (`_ideo.mp4`); this is how FAT deletes.
- The **Chance** column says whether the file's space was reused since: *Good* (nothing written over it),
  *Partly overwritten* (some of it), *Overwritten*. **Hide overwritten files** is on by default.
- Files still in the drive's **Recycle Bin** are listed too, under their old folder.
- Not covered: files deleted with Shift+Delete long ago on a busy drive, files on an SSD after TRIM has wiped them,
  compressed or EFS-encrypted NTFS files, and a drive that was formatted. PhotoRec (if found) is listed in the Start
  menu for carving files out of a formatted drive.
- Recover to another drive. Saving to the same drive can overwrite the files you are trying to get back, so the
  window warns first.

CI checks it on real Windows: an NTFS, a FAT32 and an exFAT drive get files that are then deleted, and
`DriveCloner.exe /undelete-selftest <drive> <expected> <log>` must find each one and get it back byte for byte.

## Restoring to a different PC (driver swap)

A Windows restored or cloned from another PC often stops with **INACCESSIBLE_BOOT_DEVICE** on new
hardware. Tick **"Going into a different PC"** on the *Restore a backup* page (works for `.wim`,
`.vhd` and `.img` restores), or use **Tools → Make Windows bootable on new hardware** for a Windows
that is already on a drive. It uses Windows' own tools, in the rescue USB and in normal Windows:

- **DISM `/Add-Driver`** adds, offline: the model's pack from `DriverPacks\<Manufacturer>\<Model>`,
  a shared `DriverPacks\Common` pack (good place for Intel RST/VMD), the third-party drivers the
  running system loaded for this PC, and any folders you pick.
- **reg.exe** sets Windows' own disk controller drivers (AHCI, NVMe, Intel RST/VMD, RAID, IDE,
  Hyper-V) to start at boot and removes their `StartOverride` — Microsoft's fix for switching a PC
  between IDE/RAID/AHCI. Only drivers whose `.sys` is present are touched.

`DriverPacks` is looked for next to `DriveCloner.exe`, next to the image, and in the root of every
drive. *Tools → Save this PC's drivers as a driver pack* fills it from a running PC.

## Repairing Windows startup

**Tools → Repair Windows startup** (best from the rescue USB) finds every Windows on every drive,
checks each disk's EFI or active partition and boot menu, and shows the exact steps before it runs.
It uses Windows' own tools: `chkdsk /f`, `diskpart` (re-format a damaged EFI partition, or re-create
a missing one in free space or 300 MB shrunk off Windows, only after you tick a box), `bcdboot` for
every Windows found (the chosen one becomes the default), `bootsect /nt60 /mbr` on Legacy disks, and
optionally DISM `/RevertPendingActions` and offline `sfc`. The old boot menu is saved first to
`DriveCloner-BootBackup` on the Windows drive. The rescue USB build adds the ADK's `bootsect.exe`.

## Registry, Group Policy and services of the installed Windows

From the rescue USB, **Start → Registry & Settings** (or All tools) edits the Windows on the PC's drive while it is
not running. One window, seven pages:

- **Quick fixes**: one switch each for common repairs and settings: detailed startup messages, Fast Startup,
  hibernation, restart after a crash, clearing stuck "pending file operations", UAC, automatic device encryption,
  Remote Desktop (and its firewall rules), the Windows 11 upgrade on unsupported PCs, update restarts and driver
  updates, suggested apps, diagnostic data, OneDrive, file extensions, hidden files and the classic right-click menu.
- **Group Policy**: the Local Group Policy Editor (gpedit) for that Windows, built from its own
  `Windows\PolicyDefinitions` (`.admx` / `.adml`), so it lists exactly what gpedit would, with search, a "set only"
  filter, every option type and Microsoft's help text. Settings are stored the way gpedit stores them
  (`Registry.pol`, `gpt.ini`), so they show in gpedit later, and computer settings also go straight into the
  registry. Works on Windows Home, which has the definitions but no gpedit.
- **Services**: every service and driver with its startup type and publisher; set Automatic / Delayed / Manual /
  Disabled (Boot / System for drivers). Disabling a driver Windows needs asks first.
- **Startup apps**: Run / RunOnce keys and Startup folders of all accounts, enabled and disabled the way Task
  Manager does it, plus a warning for the places malware hides: a changed Winlogon shell or Userinit, and
  "debugger" redirects (the `sethc.exe` / `utilman.exe` trick).
- **Registry editor**: SYSTEM, SOFTWARE, .DEFAULT and every account's NTUSER.DAT and UsrClass.dat; edit, add,
  rename and delete keys and values, an address box that takes `HKLM\SYSTEM\CurrentControlSet\...` paths, and
  `.reg` export / import. Search goes through every hive and lists all keys, value names and text data that match;
  select a result to open it.
- **Network**: the hosts file (entries that block or redirect Microsoft, Windows Update or antivirus sites are
  flagged), the proxy of every account and of Windows services (WinHTTP), and each adapter's fixed address, gateway
  and DNS. Remove one, reset the hosts file, or reset all of it in one step (hosts as Windows comes, no proxy,
  automatic address and DNS), which fixes most "connected, no internet" problems left by malware.
- **Changes**: every change can be undone while the window is open. Before the first change to a hive, the whole
  hive is saved to `DriveCloner-RegBackup\<date>` on that Windows drive. A saved copy can be compared with the
  registry now (every key and value added, removed or changed since, by you, Windows or a program) and single
  differences put back, or the whole copy put back.

The hives are loaded with `RegLoadKey` and unloaded when the window closes. CI runs
`DriveCloner.exe /offreg-selftest <folder> <log>` against a copy of the build machine's registry, and the VM boot
test opens the window in the rescue USB on a disk with that copy.

## Fix a bad update, and why it crashed

**Start → Boot & Recovery → Fix a bad update** (or "Why did it crash?") looks at the Windows on the PC's drive
while it is not running, and nothing changes until you choose a fix. Four pages:

- **What happened**: the last 30 days in one list: updates and drivers installed, crashes, unexpected shutdowns,
  failed updates, services and drivers that failed at startup, drive errors. Above it, the likely cause and its fix:
  an update left half installed (roll it back), problems that started right after an update or driver was installed
  (remove it), crash dumps that keep naming the same non-Microsoft driver (turn it off), or drive errors.
- **Updates**: installed updates from Component Based Servicing, newest first, named from Windows Update's own log
  where it has the title. Remove one (DISM `/Remove-Package`), roll back unfinished updates
  (`/Cleanup-Image /RevertPendingActions`), clear Windows Update's download folder (renamed, not deleted), and
  pause updates for 5 weeks so a removed update does not come straight back.
- **Drivers**: drivers added after Windows was installed (`Windows\INF\oem*.inf`), with maker, type, version and
  date; remove one (DISM `/Remove-Driver`) and Windows goes back to the driver it had before.
- **Crashes**: every dump in `Windows\Minidump` (and `MEMORY.DMP`): stop code, what it means in plain words, and
  the driver it points to, found like BlueScreenView does from the dump's driver list, bug check parameters and
  stack.

Events are read from the `.evtx` files with their own data, so no message files of that Windows are needed. CI runs
`DriveCloner.exe /updatefix-selftest <folder> <log>` on a copy of the build machine (registry, added drivers,
filtered event logs and a kernel triage dump that Windows writes without crashing), and the VM boot test opens the
window in the rescue USB.

---

## Partition manager

Tools > **Partition manager** shows every drive's partitions as a map and a list, and can create, format, resize (shrink / grow), re-letter and delete partitions, erase or initialize a disk, and switch a disk between MBR and GPT. Windows' own `diskpart` does every change, each only after you confirm it (deleting, formatting and erasing ask you to type a word). The disk is read again just before a change and nothing happens if it was swapped. Partitions of the running Windows and the drive DriveCloner runs from can't be deleted or formatted. MBR to GPT keeping the files uses `mbr2gpt` (disks with Windows on them only); any other conversion erases the disk, because Windows has no tool that keeps the data.
## RAM test

Boot USB > **RAM test...** puts [MemTest86+](https://memtest.org/) (free, GPL v2) on the Ventoy boot USB as an ISO, after checking it against memtest.org's SHA-256 list. Boot any PC from the USB and pick it from the menu. It works in UEFI and Legacy mode, though you may need to turn Secure Boot off for the test. On a normal Windows the same window starts Windows Memory Diagnostic (`mdsched`) and shows its last result.
## BitLocker drives

*Tools → Unlock BitLocker drives* lists every BitLocker drive (with the **Key ID** to look up the
right recovery key) and unlocks it with its 48-digit recovery key, its password, or its `.BEK` key
file. Nothing gets around the encryption: without one of those the drive stays locked. A drive stays
unlocked until the PC restarts. Before a backup or a drive copy reads a disk with a locked drive on it,
DriveCloner offers to unlock it (file-level backups need it; exact copies work either way).

It uses Windows' own BitLocker WMI provider. On the rescue USB that needs the `WinPE-SecureStartup`
package, which *Build rescue ISO* and `build-winpe.cmd` add when the ADK has it.

---
## Virus scan

Tools > **Scan a drive for viruses...** checks a Windows drive while that Windows is not running, so its malware cannot hide or stop the scan. It uses [ClamAV](https://www.clamav.net) (free, GPL; works on the rescue USB) or, on a normal Windows, that PC's own Microsoft Defender. The first time, **Download** fetches ClamAV and its definitions (about 500 MB) into a `DriveCloner-tools` folder on the drive you pick: pick the USB stick and the rescue USB finds it too. Nothing is deleted: found files are listed, and only the ones you tick are moved to `\DriveCloner-Quarantine` on that drive, with a list of where each came from.

## Backups

### Resume after a failure

Exact-copy backups (`.vhd` / `.img`) and their restores survive a dropped connection:

- **Same run:** if the USB drive or network share holding the image drops out, the job pauses and waits (up to
  30 minutes) for it to come back. Plug it back in or reconnect the network and it carries on from the last point
  that was safely flushed (at most ~30 s of work is redone).
- **Later run:** every ~30 s the copy saves a small resume file next to the image (`<image>.resume`, or
  `<image>.restore-resume` for a restore). Start the same backup (same drive, same file) or the same restore (same
  image, same drive) again and DriveCloner offers to continue from there. An unfinished backup is refused by Restore.
- A backup taken from a running Windows (through a snapshot) always starts over, because a new snapshot would not
  match the part saved earlier. "Just the files" backups already skip files copied before. `.wim` backups are made
  by DISM, which cannot continue a half-written file; a failed *add to existing .wim* leaves the earlier images intact.

Works the same in full Windows and in the rescue USB (plain Win32 file I/O, no extra tools).

---

## Scheduled backups

The **Scheduled backups** page backs up a drive automatically every day, week or month. Each schedule
is registered with the built-in **Windows Task Scheduler** and runs as the system account, so nobody
has to be signed in. It can wake the PC from sleep and catch up a run the PC was off for.

- **What:** an exact copy of the whole drive (`.vhd`/`.img`, uses a shadow copy, so it works for the
  running Windows) or one partition as `.wim`.
- **Where:** a folder on another drive, or a network share (`\\server\share`, with a user and password
  stored encrypted for this PC). The backup drive is found by its volume serial number, so it still
  works when its drive letter changes. The source drive is found by its serial number.
- **How many:** keeps the newest N backups (`<name> yyyy-MM-dd HHmm.vhd`) and deletes older ones, only
  after the new backup has succeeded.
- **Result:** the page shows the last run (OK / failed) and the next run; each run leaves a report in
  `%ProgramData%\DriveCloner\reports`.

Schedules live in `%ProgramData%\DriveCloner\Schedules` (Administrators and SYSTEM only), and the task
runs a copy of the exe at `%ProgramData%\DriveCloner\DriveCloner.exe`, so moving or deleting the
downloaded exe does not break it.

**In the rescue USB** there is no Task Scheduler, so schedules cannot start by themselves. The page
lists the schedules saved in the PC's Windows and **Run now** runs one. The command line works the
same in both places, for example from a startup script:

```cmd
DriveCloner.exe /backup /disk:0 /to:E:\Backups /keep:3          exact copy of disk 0
DriveCloner.exe /backup /disk:S5GXNF0R123456 /to:E:\Backups /wim:D   partition D: as .wim (disk by serial)
DriveCloner.exe /schedule "Windows drive"                          run a saved schedule now
DriveCloner.exe /schedules                                         list saved schedules
```

Exit codes: 0 OK, 1 failed, 2 bad command, 3 not administrator, 4 another scheduled backup is
running, 5 cancelled. From the command line the report is also saved next to the backup. In a
batch file use `start /wait "" DriveCloner.exe /backup ...` so the script waits and `%ERRORLEVEL%` is set.

---

## Speed test

Tools > **Speed test...** measures a drive and the processor with proven free tools: Microsoft [DiskSpd](https://github.com/microsoft/diskspd) (the engine behind CrystalDiskMark) for sequential and 4 KB random read/write, and 7-Zip's built-in benchmark for one core and all cores (in MIPS, comparable with 7-Zip's published results). A drive letter is tested with a 1 GB file that is deleted afterwards; a whole disk is tested read-only, so nothing is written to a drive you want to recover data from. Both tools are downloaded the first time into a `DriveCloner-tools` folder and work on the rescue USB too.

## Disk health

*Tools → Disk health* shows what a drive reports about itself (SMART): a Good / Caution / Bad verdict,
temperature, hours powered on, SSD life left, and the sector and error counters that predict a dying
drive. Before a drive copy or a backup the same check runs on the drives involved. A failing source
gets a warning and the "keep going past unreadable sectors" option. *Surface scan* reads every sector
(it writes nothing) and lists the unreadable ones.

It uses `smartctl` from [smartmontools](https://www.smartmontools.org) (GPL-2.0). When it is not next to
`DriveCloner.exe`, the official 7.5 installer is downloaded once, checked against its SHA-256, and only
`smartctl.exe` + `drivedb.h` are unpacked. The rescue USB builders copy them along with a notice that
says where the source is. Without smartctl, Windows' own storage health is used, with fewer details.

## Releases

Every merge to `main` triggers a GitHub Actions workflow
([`.github/workflows/build.yml`](.github/workflows/build.yml)) that builds `DriveCloner.exe` on a
Windows runner and publishes it as a **GitHub Release** tagged `build-<date>-<run#>`, with the exe
attached (and uploaded as a build artifact on every run). The workflow can also be run on demand
from the Actions tab.

Grab the latest build from the repo's **Releases** page.

---

## Incremental backups

On the **Back up a drive** tab, choose *Windows only (.wim)* and tick **Only save what changed since last time**.
The file gets a fixed name (`<drive>-incremental.wim`) so every run finds it: the first run saves everything, each
later run adds a new dated version with DISM `/Append-Image`. WIM stores each file's data once, so a new version only
takes space for files that changed, and every version stays restorable (pick it by date in the *Edition* list on the
Restore tab). DISM ships with both full Windows and WinPE, so this works the same on the rescue USB.

---

## Repository layout

| File | Purpose |
|------|---------|
| `DriveCloner.cs` | Main application (UI, backup/restore/clone, WinPE builder, Wi-Fi, drivers). |
| `ImagingHelpers.cs` | Disk imaging / capture / apply helpers. |
| `Schedule.cs` | Scheduled backups (Task Scheduler), the `/backup` and `/schedule` command line. |
| `DriverPack.cs`, `DriverPackForm.cs` | Full driver pack: SDIO download, hardware-ID index, load-at-boot, Tools → Driver pack. |
| `Resume.cs` | Resume after failure: reconnect-and-continue file I/O and resume journals for image backups/restores. |
| `ImageHiveReader.cs`, `HiveHashExtractor.cs`, `PasswordCracker.cs` | Offline registry-hive reading and local-account tools. |
| `Build.cmd` | Builds `DriveCloner.exe` with the in-box .NET Framework compiler. |
| `build-winpe.cmd` | Builds the WinPE rescue ISO from the command line. |
| `pe-builder/Win10XPE/` | DriveCloner plugin + installer for a Win10XPE (real Explorer) rescue USB. |
| `app.manifest`, `app.ico` | Application manifest and icon. |
| `PartitionManager.cs`, `PartitionManagerForm.cs` | Partition manager: disk layout from Storage WMI, changes through diskpart. |
| `MemTest.cs` | RAM test: MemTest86+ on the boot USB, Windows Memory Diagnostic. |
| `Vault.cs`, `MainFormVault.cs` | Encrypted vault backups/restores through restic. |
| `OfflineRegistry.cs`, `RegFile.cs` | Offline registry: hive loading, journaled writes with undo, hive backups, `.reg` files. |
| `GroupPolicy.cs` | ADMX/ADML reader, `Registry.pol` / `gpt.ini`, policy state and apply (offline gpedit). |
| `OfflineTweaks.cs` | Quick fixes, services and drivers, startup apps for an offline Windows. |
| `OfflineEditorForm.cs`, `OfflineEditorControls.cs`, `OfflineEditorDialogs.cs` | The Registry & policies window. |
| `OfflineNetwork.cs`, `RegCompare.cs`, `OfflineEditorNetwork.cs` | Network page (hosts, proxy, adapters), comparing a saved registry copy with now, search results. |
| `OfflineSelfTest.cs` | `/offreg-selftest`, the end-to-end check CI runs on a real registry copy. |
| `UpdateFix.cs`, `UpdateFixForm.cs` | Fix a bad update: installed updates, added drivers, crash dumps, event logs, fixes. |
| `UpdateFixSelfTest.cs` | `/updatefix-selftest`, the check CI runs on a copy of the build machine. |
| `Undelete.cs`, `UndeleteForm.cs` | Recover deleted files: NTFS / FAT / exFAT readers, Recycle Bin, the window. |
| `UndeleteSelfTest.cs` | `/undelete-selftest`, the check CI runs on NTFS, FAT32 and exFAT drives. |
