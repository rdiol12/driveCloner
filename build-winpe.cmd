@echo off
rem ===========================================================================
rem  build-winpe.cmd  -  builds a minimal bootable WinPE that auto-runs DriveCloner,
rem  and outputs DriveClonerPE.iso to drop on a Ventoy drive.
rem
rem  Usage:  build-winpe.cmd          normal x64 PCs  -> DriveClonerPE.iso
rem          build-winpe.cmd arm64    ARM laptops (Snapdragon etc.) -> DriveClonerPE-arm64.iso
rem                                   EXPERIMENTAL - see "ARM laptops" in README.md
rem
rem  Needs: run as Administrator, ~8 GB free, internet (to fetch the Windows ADK
rem  the first time). Re-running reuses an already-installed ADK.
rem ===========================================================================
setlocal EnableExtensions EnableDelayedExpansion
title Build DriveCloner WinPE

rem --- target architecture: amd64 (default) or arm64 ---
set "ARCH=amd64"
if /i "%~1"=="arm64" set "ARCH=arm64"
if /i "%~1"=="amd64" set "ARCH=amd64"
if /i "%~1"=="x64" set "ARCH=amd64"
if not "%~1"=="" if /i not "%~1"=="arm64" if /i not "%~1"=="amd64" if /i not "%~1"=="x64" (
    echo Unknown option "%~1".  Use:  build-winpe.cmd [arm64]
    pause & exit /b 1
)

rem --- elevate ---
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting administrator rights...
    powershell -NoProfile -Command "Start-Process -Verb RunAs -FilePath '%~f0' -ArgumentList '%ARCH%'"
    exit /b
)

set "HERE=%~dp0"
set "APP=%HERE%DriveCloner.exe"
if not exist "%APP%" (
    echo ERROR: DriveCloner.exe not found next to this script.
    echo Build it first with Build.cmd, then run this again.
    pause & exit /b 1
)

set "WORK=%SystemDrive%\DriveClonerPE"
set "DL=%WORK%\dl"
if not exist "%DL%" mkdir "%DL%"

set "KIT=%ProgramFiles(x86)%\Windows Kits\10\Assessment and Deployment Kit"
set "DT=%KIT%\Deployment Tools"
set "OCS=%KIT%\Windows Preinstallation Environment\%ARCH%\WinPE_OCs"
set "ISO=%HERE%DriveClonerPE.iso"
set "DRV=%HERE%drivers"
set "NETDRV=%HERE%net-drivers"
if "%ARCH%"=="arm64" (
    rem An ARM image needs ARM64 drivers; x64 ones cannot load there, so they live in their own folders.
    set "ISO=%HERE%DriveClonerPE-arm64.iso"
    set "DRV=%HERE%drivers-arm64"
    set "NETDRV=%HERE%net-drivers-arm64"
)
echo === Building the %ARCH% rescue image ===

rem --- ADK: Deployment Tools ---
if not exist "%DT%\amd64\DISM\dism.exe" (
    echo.
    echo === Downloading the Windows ADK ^(Deployment Tools^) ... this is large ===
    powershell -NoProfile -Command "try{Invoke-WebRequest 'https://go.microsoft.com/fwlink/?linkid=2271337' -OutFile '%DL%\adksetup.exe'}catch{exit 1}"
    if not exist "%DL%\adksetup.exe" goto :adkmanual
    echo === Installing Deployment Tools ^(silent^) ... ===
    "%DL%\adksetup.exe" /quiet /norestart /features OptionId.DeploymentTools
)
if not exist "%DT%\amd64\DISM\dism.exe" goto :adkmanual

rem --- ADK: WinPE add-on ---
if not exist "%OCS%\WinPE-NetFx.cab" (
    echo.
    echo === Downloading the Windows PE add-on ... ===
    powershell -NoProfile -Command "try{Invoke-WebRequest 'https://go.microsoft.com/fwlink/?linkid=2271338' -OutFile '%DL%\adkwinpesetup.exe'}catch{exit 1}"
    if not exist "%DL%\adkwinpesetup.exe" goto :adkmanual
    echo === Installing Windows PE add-on ^(silent^) ... ===
    "%DL%\adkwinpesetup.exe" /quiet /norestart /features OptionId.WindowsPreinstallationEnvironment
)
if not exist "%OCS%\WinPE-NetFx.cab" (
    if "%ARCH%"=="arm64" goto :noarm
    goto :adkmanual
)

rem --- set up ADK environment (copype, MakeWinPEMedia, dism on PATH) ---
call "%DT%\DandISetEnv.bat"

rem --- fresh WinPE working copy ---
if exist "%WORK%\pe" rmdir /s /q "%WORK%\pe"
call copype %ARCH% "%WORK%\pe" || (echo copype failed & pause & exit /b 1)

set "MNT=%WORK%\mount"
if exist "%MNT%" rmdir /s /q "%MNT%"
mkdir "%MNT%"
dism /Mount-Image /ImageFile:"%WORK%\pe\media\sources\boot.wim" /Index:1 /MountDir:"%MNT%" || (echo mount failed & pause & exit /b 1)

rem --- add only what DriveCloner needs, in dependency order ---
for %%P in (WMI NetFx Scripting PowerShell StorageWMI DismCmdlets) do (
    echo Adding WinPE-%%P ...
    dism /Image:"%MNT%" /Add-Package /PackagePath:"%OCS%\WinPE-%%P.cab"
    if exist "%OCS%\en-us\WinPE-%%P_en-us.cab" dism /Image:"%MNT%" /Add-Package /PackagePath:"%OCS%\en-us\WinPE-%%P_en-us.cab"
)

rem --- optional: BitLocker support (unlocking an encrypted drive with its key / password); skipped when missing ---
for %%P in (EnhancedStorage SecureStartup) do (
    if exist "%OCS%\WinPE-%%P.cab" (
        echo Adding WinPE-%%P ^(BitLocker support^) ...
        dism /Image:"%MNT%" /Add-Package /PackagePath:"%OCS%\WinPE-%%P.cab"
        if exist "%OCS%\en-us\WinPE-%%P_en-us.cab" dism /Image:"%MNT%" /Add-Package /PackagePath:"%OCS%\en-us\WinPE-%%P_en-us.cab"
    )
)

rem --- ARM64 only: x64 emulation, so x64 programs (and x64 parts of .NET / PowerShell) can run in ARM64 WinPE.
rem  The component exists only in newer ADKs (Microsoft added it in early 2025).
if "%ARCH%"=="arm64" (
    if exist "%OCS%\WinPE-x64-Support.cab" (
        echo Adding WinPE-x64-Support ...
        dism /Image:"%MNT%" /Add-Package /PackagePath:"%OCS%\WinPE-x64-Support.cab"
        if exist "%OCS%\en-us\WinPE-x64-Support_en-us.cab" dism /Image:"%MNT%" /Add-Package /PackagePath:"%OCS%\en-us\WinPE-x64-Support_en-us.cab"
    ) else (
        echo.
        echo WARNING: this ADK has no WinPE-x64-Support component, so x64 programs will not run in
        echo          the ARM64 rescue image. Install the latest Windows ADK + WinPE add-on to get it.
        echo.
        set "NOX64=1"
    )
)

rem --- more scratch space (.NET GUI needs headroom) ---
dism /Image:"%MNT%" /Set-ScratchSpace:512

rem --- embed DriveCloner and auto-launch it ---
if not exist "%MNT%\DriveCloner" mkdir "%MNT%\DriveCloner"
copy /y "%APP%" "%MNT%\DriveCloner\" >nul
rem  restic.exe (encrypted vault backups), when it is next to this script, so vaults work offline on the USB.
if exist "%HERE%restic.exe" copy /y "%HERE%restic.exe" "%MNT%\DriveCloner\" >nul
rem  bootsect.exe (ADK) so "Repair Windows startup" can rewrite the MBR boot code of Legacy disks.
if exist "%DT%\%ARCH%\BCDBoot\bootsect.exe" copy /y "%DT%\%ARCH%\BCDBoot\bootsect.exe" "%MNT%\DriveCloner\" >nul
rem  smartctl.exe + drivedb.h (disk health, smartmontools GPL-2.0) when they are next to this script.
for %%F in (smartctl.exe drivedb.h smartctl-NOTICE.txt) do if exist "%HERE%%%F" copy /y "%HERE%%%F" "%MNT%\DriveCloner\" >nul

rem  Explorer++ (open-source file manager, GPL v3) for the desktop's "This PC" / "Files": WinPE has no Explorer.
rem  Downloaded once into "explorerpp-<arch>" next to this script; skipped without internet. Set NOEXPLORERPP=1 to leave it out.
if not defined NOEXPLORERPP (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%HERE%pe-builder\get-explorerpp.ps1" -Arch %ARCH% -Dest "%HERE%explorerpp-%ARCH%"
    if exist "%HERE%explorerpp-%ARCH%\Explorer++.exe" xcopy /e /i /y /q "%HERE%explorerpp-%ARCH%" "%MNT%\DriveCloner\ExplorerPP\" >nul
)

rem  wpeinit (networking), then the Windows-style desktop (DriveCloner.exe /desktop: taskbar, Start menu, icons; it opens
rem  DriveCloner itself). The desktop only ends if it fails: then DriveCloner alone, then a console.
> "%MNT%\Windows\System32\startnet.cmd" echo wpeinit
>> "%MNT%\Windows\System32\startnet.cmd" echo start "DriveCloner desktop" /wait "%%SystemDrive%%\DriveCloner\DriveCloner.exe" /desktop
rem  ARM64: if the normal exe could not start, try the x64-only build (runs under x64 emulation) when it was supplied.
if "%ARCH%"=="arm64" if exist "%HERE%DriveCloner-x64.exe" (
    copy /y "%HERE%DriveCloner-x64.exe" "%MNT%\DriveCloner\" >nul
    >> "%MNT%\Windows\System32\startnet.cmd" echo if errorlevel 1 start "DriveCloner desktop" /wait "%%SystemDrive%%\DriveCloner\DriveCloner-x64.exe" /desktop
)
>> "%MNT%\Windows\System32\startnet.cmd" echo start "DriveCloner" /wait "%%SystemDrive%%\DriveCloner\DriveCloner.exe"
>> "%MNT%\Windows\System32\startnet.cmd" echo cmd.exe

rem --- inject drivers (NIC / storage) from a "drivers" folder next to this script, if present ---
rem  (for an arm64 build the folders are "drivers-arm64" and "net-drivers-arm64", holding ARM64 drivers)
rem  Put .inf-based drivers (any subfolders) in "%HERE%drivers" - e.g. from the app's
rem  "Export this PC's drivers..." button, or a vendor WinPE driver pack - and they get
rem  added so networking and disks work on more machines in WinPE.
if exist "%DRV%" (
    echo.
    echo === Injecting drivers from "%DRV%" ===
    dism /Image:"%MNT%" /Add-Driver /Driver:"%DRV%" /Recurse /ForceUnsigned
)

rem --- bundled network (Ethernet) drivers from "net-drivers": injected so wpeinit brings the wired line up at boot,
rem  and copied next to DriveCloner.exe so the app can retry them (drvload) when no installed Windows is attached ---
if exist "%NETDRV%" (
    echo.
    echo === Injecting bundled network drivers from "%NETDRV%" ===
    dism /Image:"%MNT%" /Add-Driver /Driver:"%NETDRV%" /Recurse /ForceUnsigned
    xcopy /e /i /y /q "%NETDRV%" "%MNT%\DriveCloner\net-drivers\" >nul
)

rem --- remote access: the screen over VNC and cmd / PowerShell over SSH, started by itself at boot (no screen needed).
rem  Turn it on in the app (Boot USB tab, "Remote access...", Save), which fills the "remote-tools" folder next to this script
rem  with the settings and the downloaded TightVNC + OpenSSH. The script then hooks itself into startnet.cmd.
if exist "%HERE%remote-tools\rescue-remote.ps1" if exist "%HERE%remote-tools\remote-access.ini" if not defined NOX64 (
    echo.
    echo === Adding remote access from "%HERE%remote-tools" ===
    if exist "%MNT%\DriveCloner\remote" rmdir /s /q "%MNT%\DriveCloner\remote"
    xcopy /e /i /y /q "%HERE%remote-tools" "%MNT%\DriveCloner\remote\" >nul
    powershell -NoProfile -ExecutionPolicy Bypass -File "%HERE%remote-tools\rescue-remote.ps1" -Prepare "%MNT%"
)

rem --- fonts: the app's text is Segoe UI. Some WinPE images register only part of the Segoe UI family, and
rem  Windows then draws every regular-weight label with the italic face. List what the image has (shown in the
rem  build log) and register each Segoe UI file that is there but missing from the font list.
echo.
echo === Segoe UI fonts in the image ===
dir /b "%MNT%\Windows\Fonts\seg*.ttf" 2>nul
reg load HKLM\DC_PE_SOFT "%MNT%\Windows\System32\config\SOFTWARE" >nul && (
    reg query "HKLM\DC_PE_SOFT\Microsoft\Windows NT\CurrentVersion\Fonts" | findstr /i "segoe"
    for %%F in ("segoeui.ttf=Segoe UI (TrueType)" "segoeuib.ttf=Segoe UI Bold (TrueType)" "segoeuii.ttf=Segoe UI Italic (TrueType)" "segoeuiz.ttf=Segoe UI Bold Italic (TrueType)" "seguisb.ttf=Segoe UI Semibold (TrueType)" "segoeuisl.ttf=Segoe UI Semilight (TrueType)" "segoeuil.ttf=Segoe UI Light (TrueType)") do (
        for /f "tokens=1,* delims==" %%a in (%%F) do (
            if exist "%MNT%\Windows\Fonts\%%a" (
                reg query "HKLM\DC_PE_SOFT\Microsoft\Windows NT\CurrentVersion\Fonts" /v "%%b" >nul 2>&1 || (
                    echo Registering %%a as "%%b"
                    reg add "HKLM\DC_PE_SOFT\Microsoft\Windows NT\CurrentVersion\Fonts" /v "%%b" /t REG_SZ /d "%%a" /f >nul
                )
            ) else echo Not in the image: %%a
        )
    )
    reg unload HKLM\DC_PE_SOFT >nul
)

rem --- commit and build the ISO ---
dism /Unmount-Image /MountDir:"%MNT%" /Commit || (echo unmount failed & pause & exit /b 1)
if exist "%ISO%" del "%ISO%"
call MakeWinPEMedia /ISO "%WORK%\pe" "%ISO%" || (echo ISO build failed & pause & exit /b 1)

echo.
echo ===========================================================================
echo  DONE.  Created:  %ISO%
if "%ARCH%"=="arm64" goto :donearm
echo  Copy that .iso onto your Ventoy drive and boot it - DriveCloner starts
echo  automatically (close it to drop to a command prompt).
echo ===========================================================================
pause
exit /b 0

:donearm
echo  EXPERIMENTAL ARM64 image. Ventoy on ARM is experimental and does not work
echo  with Secure Boot, so write this .iso to its own USB stick instead (e.g. with
echo  Rufus), then boot the ARM laptop from it. Disks / network need the laptop
echo  maker's ARM64 drivers in "drivers-arm64" - see "ARM laptops" in README.md.
if defined NOX64 echo  NOTE: built WITHOUT x64 emulation (ADK too old) - see the warning above.
echo ===========================================================================
pause
exit /b 0

:noarm
echo.
echo ---------------------------------------------------------------------------
echo  The Windows PE add-on on this PC has no ARM64 files:
echo     %OCS%
echo  Install the latest "Windows PE add-on for the ADK" from
echo     https://learn.microsoft.com/windows-hardware/get-started/adk-install
echo  (it includes ARM64), then run:  build-winpe.cmd arm64
echo ---------------------------------------------------------------------------
pause
exit /b 1

:adkmanual
echo.
echo ---------------------------------------------------------------------------
echo  Could not download/install the Windows ADK automatically.
echo  Install it by hand from:
echo     https://learn.microsoft.com/windows-hardware/get-started/adk-install
echo  Install BOTH:  "Windows ADK"  (tick Deployment Tools)  and the
echo  "Windows PE add-on for the ADK".  Then run this script again.
echo ---------------------------------------------------------------------------
pause
exit /b 1
