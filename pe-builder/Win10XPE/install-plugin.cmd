@echo off
rem ===========================================================================
rem  install-plugin.cmd  -  adds DriveCloner to a Win10XPE builder folder, so the
rem  rescue USB Win10XPE builds (real Explorer desktop, from your own Windows ISO)
rem  has DriveCloner on its desktop, taskbar and Start menu.
rem
rem  Usage:  install-plugin.cmd "C:\Win10XPE"
rem  Finds DriveCloner.exe next to this script, or two folders up (the repo root).
rem ===========================================================================
setlocal EnableExtensions
set "HERE=%~dp0"
set "XPE=%~1"
if "%XPE%"=="" set /p "XPE=Win10XPE folder (the one with Win10XPE.exe): "
if not exist "%XPE%\Projects" (
    echo ERROR: "%XPE%" does not look like a Win10XPE folder ^(no Projects folder^).
    echo Download Win10XPE from https://win10xpe.sourceforge.io and unpack it first.
    pause & exit /b 1
)

set "SRC="
for %%D in ("%HERE%" "%HERE%..\..\") do if not defined SRC if exist "%%~D\DriveCloner.exe" set "SRC=%%~fD"
if not defined SRC (
    echo ERROR: DriveCloner.exe not found. Build it with Build.cmd, or put the released
    echo DriveCloner.exe next to this script, then run this again.
    pause & exit /b 1
)

set "DEST=%XPE%\Projects\Win10XPE\Apps\Backup"
if not exist "%DEST%\DriveCloner" mkdir "%DEST%\DriveCloner"
copy /y "%HERE%DriveCloner_XPE.Script" "%DEST%\" >nul || (echo copy failed & pause & exit /b 1)
copy /y "%SRC%\DriveCloner.exe" "%DEST%\DriveCloner\" >nul
if exist "%SRC%\chntpw.exe" copy /y "%SRC%\chntpw.exe" "%DEST%\DriveCloner\" >nul
for %%F in (smartctl.exe drivedb.h smartctl-NOTICE.txt) do if exist "%SRC%\%%F" copy /y "%SRC%\%%F" "%DEST%\DriveCloner\" >nul
if exist "%SRC%\net-drivers" xcopy /e /i /y /q "%SRC%\net-drivers" "%DEST%\DriveCloner\net-drivers\" >nul
if exist "%SRC%\extra-tools" xcopy /e /i /y /q "%SRC%\extra-tools" "%DEST%\DriveCloner\extra-tools\" >nul
if exist "%SRC%\tools-menu.txt" copy /y "%SRC%\tools-menu.txt" "%DEST%\DriveCloner\" >nul

echo.
echo  DriveCloner added to Win10XPE:  %DEST%
echo  Next: open Win10XPE.exe ^(PEBakery^), check Apps ^> Backup ^> DriveCloner is ticked,
echo  add Components ^> MS PowerShell from the Win10XPE Addon pack, then press Build.
echo  See README.md, "Windows-desktop rescue USB", for the recommended free tools.
pause
