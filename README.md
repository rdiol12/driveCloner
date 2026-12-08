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
| `Schedule.cs` | Scheduled backups (Task Scheduler), the `/backup` and `/schedule` command line. |
| `ImageHiveReader.cs`, `HiveHashExtractor.cs`, `PasswordCracker.cs` | Offline registry-hive reading and local-account tools. |
| `Build.cmd` | Builds `DriveCloner.exe` with the in-box .NET Framework compiler. |
| `build-winpe.cmd` | Builds the WinPE rescue ISO from the command line. |
| `app.manifest`, `app.ico` | Application manifest and icon. |
