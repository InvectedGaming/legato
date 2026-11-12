# Installs (or updates, or removes) the Legato desktop app for the current user. No administrator rights.
#
#   powershell -ExecutionPolicy Bypass -File scripts\install-legato.ps1             # build, then install or update
#   powershell -ExecutionPolicy Bypass -File scripts\install-legato.ps1 -NoBuild    # install the exe that is already built
#   powershell -ExecutionPolicy Bypass -File scripts\install-legato.ps1 -Uninstall  # remove the app (settings are kept)
#
# What it does:
#   1. Builds rust\target\release\legato-app.exe (cargo build --release -p legato-app) unless -NoBuild.
#   2. Asks a running Legato to quit (Legato.exe --quit: it saves the settings first) and waits for it.
#   3. Copies the exe to %LOCALAPPDATA%\Programs\Legato\Legato.exe.
#   4. Creates the Start Menu shortcut "Legato".
# It does not start Legato and does not turn on "Start with Windows": use the tray menu for that.
# Settings stay in %APPDATA%\audiomixer and are never touched here. The rename helper service is separate
# (scripts\install-helper.ps1).
#
# The console server (rust\target\release\legato.exe) and the .NET app use the same port. Close them before you start
# Legato: this script stops only the installed Legato.exe.
[CmdletBinding()]
param(
    [switch]$NoBuild,
    [switch]$Uninstall
)
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$built = Join-Path $repo 'rust\target\release\legato-app.exe'
$dir = Join-Path $env:LOCALAPPDATA 'Programs\Legato'
$exe = Join-Path $dir 'Legato.exe'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Legato.lnk'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'

function Stop-Legato {
    $running = @(Get-Process -Name 'Legato' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe })
    if ($running.Count -eq 0) { return }
    Write-Host 'Asking the running Legato to quit...'
    Start-Process -FilePath $exe -ArgumentList '--quit' | Out-Null
    foreach ($p in $running) {
        if (-not $p.WaitForExit(15000)) {
            throw "Legato (pid $($p.Id)) did not quit within 15 seconds. Quit it from the tray menu and run this again."
        }
    }
}

if ($Uninstall) {
    if (Test-Path $exe) { Stop-Legato }
    if (Test-Path $shortcut) { Remove-Item $shortcut }
    # "Start with Windows" writes this value; remove it only when it points at this install.
    $run = (Get-ItemProperty -Path $runKey -ErrorAction SilentlyContinue).Legato
    if ($run -and $run -like "*$exe*") { Remove-ItemProperty -Path $runKey -Name 'Legato' }
    if (Test-Path $exe) { Remove-Item $exe }
    if ((Test-Path $dir) -and -not (Get-ChildItem $dir -Force)) { Remove-Item $dir }
    Write-Host "Legato is removed. Settings are kept in $env:APPDATA\audiomixer."
    return
}

if (-not $NoBuild) {
    Push-Location (Join-Path $repo 'rust')
    try {
        cargo build --release -p legato-app
        if ($LASTEXITCODE -ne 0) { throw 'cargo build failed' }
    }
    finally {
        Pop-Location
    }
}
if (-not (Test-Path $built)) { throw "$built does not exist. Run without -NoBuild." }

New-Item -ItemType Directory -Force -Path $dir | Out-Null
if (Test-Path $exe) { Stop-Legato }
Copy-Item -Path $built -Destination $exe -Force

$shell = New-Object -ComObject WScript.Shell
$link = $shell.CreateShortcut($shortcut)
$link.TargetPath = $exe
$link.WorkingDirectory = $dir
$link.Description = 'Legato audio mixer'
$link.Save()

$version = (Get-Item $exe).VersionInfo.ProductVersion
Write-Host "Legato $version is installed: $exe"
Write-Host 'Start it from the Start Menu. Tray icon: left click opens the mixer, right click has Start with Windows and Quit.'
