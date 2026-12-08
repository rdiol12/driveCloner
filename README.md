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

Then copy `DriveClonerPE.iso` onto your Ventoy drive and boot it. It opens a Windows-style desktop
(see below) and starts DriveCloner on it.

### The rescue desktop

WinPE has no Explorer, so DriveCloner brings its own desktop (`DriveCloner.exe /shell`), in the same
Windows 11 look as the app, light or dark:

- **Desktop icons** for This PC, DriveCloner, File Explorer, Command Prompt, Wi-Fi and your tools.
- **Taskbar** with Start, pinned apps, every open window (click to switch / minimise, right-click to
  close), the network status (click for the same panel as in the app) and a clock.
- **Start** with search, WinPE's own tools (Command Prompt, PowerShell, Notepad, Registry Editor,
  Task Manager, DiskPart), Wi-Fi and network drivers, your extra tools, and Restart / Shut down.
- **Keys:** Windows key opens Start, Win+E File Explorer, Win+D show desktop, Win+R Run.
- `wallpaper.jpg` / `.png` in the extra tools folder replaces the drawn wallpaper.
- Closing the desktop (Start > power > Close the desktop) leaves a command prompt; get it back with
  `X:\DriveCloner\DriveCloner.exe /shell`.

### Extra tools

Anything in an **`extra-tools`** folder next to `DriveCloner.exe` (or `build-winpe.cmd`) is copied into
the USB and listed on the desktop and in Start. A **`DriveCloner-tools`** folder on the root of any
drive (for example the Ventoy USB itself) is listed too, with no rebuild. Rules:

- every `.exe` / `.cmd` / `.bat` directly in the folder is one entry;
- every sub-folder is one tool (its `<folder name>.exe`, the 64-bit one, or the only program in it);
- a `menu.txt` (in the folder or in a tool's sub-folder) lists exactly what to show, one per line:
  `Name | path\to\program.exe | arguments | Category`.

When building from the app, *Build rescue ISO* offers to download proven free, open-source tools
from each project's own site into `extra-tools` (once, reused after): **Explorer++** (used as File
Explorer), **Notepad++**, **7-Zip** and **TestDisk / PhotoRec**. No commercial tools are downloaded.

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
