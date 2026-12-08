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
| `Vault.cs`, `MainFormVault.cs` | Encrypted vault backups/restores through restic. |
