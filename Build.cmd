@echo off
rem Builds DriveCloner.exe from DriveCloner.cs with the C# compiler that is part of Windows.
setlocal
cd /d "%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
set "ICON="
if exist app.ico set "ICON=/win32icon:app.ico"
"%CSC%" /nologo /target:winexe /optimize+ %ICON% /win32manifest:app.manifest /out:DriveCloner.exe /r:System.Management.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.ServiceProcess.dll DriveCloner.cs ImageHiveReader.cs HiveHashExtractor.cs PasswordCracker.cs ImagingHelpers.cs
if errorlevel 1 (echo Build failed.) else (echo Built DriveCloner.exe)
pause



