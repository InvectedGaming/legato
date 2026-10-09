# Removes the audiomixer device-rename helper service. Restores the original Windows names first.
#
# Run from an elevated Windows PowerShell 5.1 (Run as administrator):
#   powershell -ExecutionPolicy Bypass -File scripts\uninstall-helper.ps1
#
# Steps:
#   1. Asks the running service to restore every name it changed ("Line N"), via AudioMixer.Helper.exe --restore-all.
#      If that fails, the script stops (names and originals.json are kept) unless -Force is given.
#   2. Stops and deletes the service, removes %ProgramFiles%\audiomixer\helper and the event log source.
#   3. Deletes %ProgramData%\audiomixer\helper (originals.json) only when the restore succeeded.
# The app's own settings keep the names (windowsDeviceNames); with the helper gone they are simply not applied.
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'audiomixer\helper'),
    # Remove the service even if restoring the names failed.
    [switch]$Force
)
$ErrorActionPreference = 'Stop'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated PowerShell (Run as administrator).'
}

$ServiceName = 'AudioMixerHelper'
$EventSource = 'audiomixer helper'
$exe = Join-Path $InstallDir 'AudioMixer.Helper.exe'
$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue

# 1. Restore original names while the service still runs.
$restored = $false
if ($service) {
    if ($service.Status -ne 'Running') {
        Write-Host "Starting $ServiceName to restore the original names ..."
        Start-Service -Name $ServiceName
        $service.WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
    }
    if (Test-Path $exe) {
        & $exe --restore-all
        $restored = ($LASTEXITCODE -eq 0)
    }
    if (-not $restored) {
        $msg = 'Restoring the original device names failed (see above). The names stay as they are; originals.json is kept.'
        if (-not $Force) { throw "$msg Fix the problem and run again, or pass -Force to remove the service anyway." }
        Write-Warning $msg
    }
}
else {
    Write-Host "Service $ServiceName is not installed."
}

# 2. Stop and delete the service.
if ($service) {
    if ((Get-Service -Name $ServiceName).Status -ne 'Stopped') {
        Stop-Service -Name $ServiceName -Force
        (Get-Service -Name $ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
    sc.exe delete $ServiceName | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "sc.exe delete failed ($LASTEXITCODE)." }
}
if (Test-Path $InstallDir) { Remove-Item $InstallDir -Recurse -Force }
$parent = Split-Path -Parent $InstallDir
if ((Test-Path $parent) -and -not (Get-ChildItem $parent -Force)) { Remove-Item $parent -Force }
if ([Diagnostics.EventLog]::SourceExists($EventSource)) { Remove-EventLog -Source $EventSource }

# 3. State folder.
$state = Join-Path $env:ProgramData 'audiomixer\helper'
if ($restored -and (Test-Path $state)) {
    Remove-Item $state -Recurse -Force
    $dataRoot = Join-Path $env:ProgramData 'audiomixer'
    if ((Test-Path $dataRoot) -and -not (Get-ChildItem $dataRoot -Force)) { Remove-Item $dataRoot -Force }
}
elseif (Test-Path $state) {
    Write-Warning "Kept $state (original names). Reinstall the helper and run this script again to restore them."
}
Write-Host 'Uninstalled.'
