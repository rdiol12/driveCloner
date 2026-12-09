# Downloads Explorer++ (free, open-source file manager, GPL v3, https://explorerplusplus.com) for the rescue image's
# desktop: WinPE has no Explorer, so "This PC" and the "Files" taskbar button open Explorer++.
# Usage: get-explorerpp.ps1 -Arch amd64|arm64 -Dest <folder>    (never fatal: prints a warning and exits 0 on failure)
param([string]$Arch = 'amd64', [Parameter(Mandatory = $true)][string]$Dest)
$ErrorActionPreference = 'Stop'
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072
    if (Test-Path -LiteralPath (Join-Path $Dest 'Explorer++.exe')) { Write-Host "Explorer++ already in $Dest"; exit 0 }
    $want = if ($Arch -eq 'arm64') { 'arm64' } else { 'x64' }
    $url = $null
    try {
        $rel = Invoke-RestMethod -UseBasicParsing -Headers @{ 'User-Agent' = 'drivecloner-build' } 'https://api.github.com/repos/derceg/explorerplusplus/releases/latest'
        $asset = $rel.assets | Where-Object { $_.name -match '\.zip$' -and $_.name -match $want } | Select-Object -First 1
        if ($asset) { $url = $asset.browser_download_url }
    } catch { Write-Host "Could not read the Explorer++ release list: $($_.Exception.Message)" }
    if (-not $url) { $url = "https://github.com/derceg/explorerplusplus/releases/download/version-1.4.0/explorerpp_$want.zip" }
    $zip = Join-Path $env:TEMP "explorerpp_$want.zip"
    Write-Host "Downloading Explorer++: $url"
    Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $zip
    $tmp = Join-Path $env:TEMP "explorerpp_$want"
    if (Test-Path -LiteralPath $tmp) { Remove-Item -Recurse -Force -LiteralPath $tmp }
    Expand-Archive -LiteralPath $zip -DestinationPath $tmp
    $exe = Get-ChildItem -LiteralPath $tmp -Recurse -Filter 'Explorer++.exe' | Select-Object -First 1
    if (-not $exe) { throw 'Explorer++.exe not found in the download' }
    New-Item -ItemType Directory -Force -Path $Dest | Out-Null
    Copy-Item -Force -Recurse -Path (Join-Path $exe.DirectoryName '*') -Destination $Dest
    # Portable mode: settings in config.xml next to the exe instead of the registry.
    if (-not (Test-Path -LiteralPath (Join-Path $Dest 'config.xml'))) {
        Set-Content -LiteralPath (Join-Path $Dest 'config.xml') -Encoding UTF8 -Value '<?xml version="1.0" encoding="utf-8"?><ExplorerPlusPlus></ExplorerPlusPlus>'
    }
    Set-Content -LiteralPath (Join-Path $Dest 'NOTICE.txt') -Encoding ASCII -Value @(
        'Explorer++ - free, open-source file manager by David Erceg and contributors.',
        'License: GNU General Public License v3. Source code: https://github.com/derceg/explorerplusplus',
        "Downloaded from: $url")
    Write-Host "Explorer++ copied to $Dest"
} catch {
    Write-Host "WARNING: Explorer++ could not be added ($($_.Exception.Message)). The desktop works without it, minus the file manager."
}
exit 0
