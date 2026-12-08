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

### Windows-desktop rescue USB (Win10XPE)

For a rescue USB that looks and works like a small Windows (real Explorer, taskbar, Start menu,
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

The plain ADK rescue ISO (above) still works and stays the quick option.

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
| `pe-builder/Win10XPE/` | DriveCloner plugin + installer for a Win10XPE (real Explorer) rescue USB. |
| `app.manifest`, `app.ico` | Application manifest and icon. |
