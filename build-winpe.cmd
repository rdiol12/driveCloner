@echo off
rem ===========================================================================
rem  build-winpe.cmd  -  builds a minimal bootable WinPE that auto-runs DriveCloner,
rem  and outputs DriveClonerPE.iso to drop on a Ventoy drive.
rem
rem  Needs: run as Administrator, ~8 GB free, internet (to fetch the Windows ADK
rem  the first time). Re-running reuses an already-installed ADK.
rem ===========================================================================
setlocal EnableExtensions EnableDelayedExpansion
title Build DriveCloner WinPE

rem --- elevate ---
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting administrator rights...
    powershell -NoProfile -Command "Start-Process -Verb RunAs -FilePath '%~f0'"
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
set "OCS=%KIT%\Windows Preinstallation Environment\amd64\WinPE_OCs"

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
if not exist "%OCS%\WinPE-NetFx.cab" goto :adkmanual

rem --- set up ADK environment (copype, MakeWinPEMedia, dism on PATH) ---
call "%DT%\DandISetEnv.bat"

rem --- fresh WinPE working copy ---
if exist "%WORK%\pe" rmdir /s /q "%WORK%\pe"
call copype amd64 "%WORK%\pe" || (echo copype failed & pause & exit /b 1)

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

rem --- more scratch space (.NET GUI needs headroom) ---
dism /Image:"%MNT%" /Set-ScratchSpace:512

rem --- embed DriveCloner and start its Windows-style desktop (taskbar, Start, File Explorer, your tools) ---
if not exist "%MNT%\DriveCloner" mkdir "%MNT%\DriveCloner"
copy /y "%APP%" "%MNT%\DriveCloner\" >nul
rem  your own portable programs (and the free tools the app downloads) from an "extra-tools" folder next to this script
if exist "%HERE%extra-tools" xcopy /e /i /y /q "%HERE%extra-tools" "%MNT%\DriveCloner\extra-tools\" >nul

> "%MNT%\Windows\System32\startnet.cmd" echo wpeinit
>> "%MNT%\Windows\System32\startnet.cmd" echo start "DriveCloner" /wait "%%SystemDrive%%\DriveCloner\DriveCloner.exe" /shell
>> "%MNT%\Windows\System32\startnet.cmd" echo cmd.exe

rem --- inject drivers (NIC / storage) from a "drivers" folder next to this script, if present ---
rem  Put .inf-based drivers (any subfolders) in "%HERE%drivers" - e.g. from the app's
rem  "Export this PC's drivers..." button, or a vendor WinPE driver pack - and they get
rem  added so networking and disks work on more machines in WinPE.
if exist "%HERE%drivers" (
    echo.
    echo === Injecting drivers from "%HERE%drivers" ===
    dism /Image:"%MNT%" /Add-Driver /Driver:"%HERE%drivers" /Recurse /ForceUnsigned
)

rem --- bundled network (Ethernet) drivers from "net-drivers": injected so wpeinit brings the wired line up at boot,
rem  and copied next to DriveCloner.exe so the app can retry them (drvload) when no installed Windows is attached ---
if exist "%HERE%net-drivers" (
    echo.
    echo === Injecting bundled network drivers from "%HERE%net-drivers" ===
    dism /Image:"%MNT%" /Add-Driver /Driver:"%HERE%net-drivers" /Recurse /ForceUnsigned
    xcopy /e /i /y /q "%HERE%net-drivers" "%MNT%\DriveCloner\net-drivers\" >nul
)

rem --- commit and build the ISO ---
dism /Unmount-Image /MountDir:"%MNT%" /Commit || (echo unmount failed & pause & exit /b 1)
if exist "%HERE%DriveClonerPE.iso" del "%HERE%DriveClonerPE.iso"
call MakeWinPEMedia /ISO "%WORK%\pe" "%HERE%DriveClonerPE.iso" || (echo ISO build failed & pause & exit /b 1)

echo.
echo ===========================================================================
echo  DONE.  Created:  %HERE%DriveClonerPE.iso
echo  Copy that .iso onto your Ventoy drive and boot it - it opens a desktop
echo  with DriveCloner, File Explorer and your extra tools.
echo ===========================================================================
pause
exit /b 0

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
