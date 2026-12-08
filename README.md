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

Then copy `DriveClonerPE.iso` onto your Ventoy drive and boot it — DriveCloner starts automatically
(close it to drop to a command prompt).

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

---

## Releases

Every merge to `main` triggers a GitHub Actions workflow
([`.github/workflows/build.yml`](.github/workflows/build.yml)) that builds `DriveCloner.exe` on a
Windows runner and publishes it as a **GitHub Release** tagged `build-<date>-<run#>`, with the exe
attached (and uploaded as a build artifact on every run). The workflow can also be run on demand
from the Actions tab.

Grab the latest build from the repo's **Releases** page.

---

## Repository layout

| File | Purpose |
|------|---------|
| `DriveCloner.cs` | Main application (UI, backup/restore/clone, WinPE builder, Wi-Fi, drivers). |
| `ImagingHelpers.cs` | Disk imaging / capture / apply helpers. |
| `ImageHiveReader.cs`, `HiveHashExtractor.cs`, `PasswordCracker.cs` | Offline registry-hive reading and local-account tools. |
| `Build.cmd` | Builds `DriveCloner.exe` with the in-box .NET Framework compiler. |
| `build-winpe.cmd` | Builds the WinPE rescue ISO from the command line. |
| `app.manifest`, `app.ico` | Application manifest and icon. |
