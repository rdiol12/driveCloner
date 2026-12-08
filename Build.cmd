@echo off
rem Builds DriveCloner.exe from all the .cs source files with the C# compiler that is part of Windows.
setlocal
cd /d "%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
set "ICON="
if exist app.ico set "ICON=/win32icon:app.ico"
rem "Build.cmd x64" builds DriveCloner-x64.exe instead: an x64-only exe, used as a fallback by "build-winpe.cmd arm64".
set "OUT=DriveCloner.exe"
set "PLAT="
if /i "%~1"=="x64" set "OUT=DriveCloner-x64.exe" & set "PLAT=/platform:x64"
"%CSC%" /nologo /target:winexe /optimize+ %PLAT% %ICON% /win32manifest:app.manifest /out:%OUT% /r:System.Management.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.ServiceProcess.dll *.cs
if errorlevel 1 (echo Build failed.) else (echo Built %OUT%)
pause



