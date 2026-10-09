# Removes the audiomixer device-rename helper service. Restores the original Windows names first.
#
# Run from an elevated Windows PowerShell 5.1 (Run as administrator), in the repo folder:
#   powershell -ExecutionPolicy Bypass -File scripts\uninstall-helper.ps1
#
# Steps:
#   1. Reads %ProgramData%\audiomixer\helper\originals.json (after checking the folder is trusted) as a snapshot.
#   2. Asks the running service to restore every name it changed, via AudioMixer.Helper.exe --restore-all. That client
#      first checks that the pipe is served by the installed service running as LocalSystem.
#   3. Verifies the restore: re-reads every endpoint in the snapshot (AudioMixer.Helper.exe --read-name, which reads
#      Windows directly) and compares it with the original name.
#      If the restore or the verification fails, the script stops (names and originals.json are kept) unless -Force is given.
#   4. Stops and deletes the service (which also removes its Parameters key), removes %ProgramFiles%\audiomixer\helper and
#      the event log source.
#   5. Deletes originals.json only when the restore was verified, and the state folders only when they are then empty.
# The app's own settings keep the names (windowsDeviceNames); with the helper gone they are simply not applied.
[CmdletBinding()]
param(
    # Remove the service even if restoring the names failed or could not be verified (originals.json is still kept).
    [switch]$Force
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'HelperInstall.psm1') -Force

if (-not (Test-IsElevated)) {
    throw 'Run this script from an elevated PowerShell (Run as administrator).'
}
Clear-DotnetEnvironment

$ServiceName = 'AudioMixerHelper'
$EventSource = 'audiomixer helper'
$programFiles = Get-KnownFolder ProgramFiles
$programData = Get-KnownFolder CommonApplicationData
$appRoot = Join-Path $programFiles 'audiomixer'
$installDir = Join-Path $appRoot 'helper'
$exe = Join-Path $installDir 'AudioMixer.Helper.exe'
$dataRoot = Join-Path $programData 'audiomixer'
$state = Join-Path $dataRoot 'helper'
$originals = Join-Path $state 'originals.json'
$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue

# Only run the helper exe from a trusted install folder.
$exeTrusted = [IO.File]::Exists($exe) -and (@(Get-FolderProblems -Path $installDir).Count -eq 0)
$stateTrusted = [IO.Directory]::Exists($state) -and (@(Get-FolderProblems -Path $state).Count -eq 0)
if ([IO.Directory]::Exists($state) -and -not $stateTrusted) {
    Write-Warning "$state is not trusted ($((@(Get-FolderProblems -Path $state)) -join '; ')); its contents are not read or deleted."
}

# 1. Snapshot of the originals, taken before the service removes entries as it restores them.
$snapshot = if ($stateTrusted) { Read-OriginalsSnapshot $originals } else { @{} }

# 2 + 3. Restore while the service still runs, then verify.
$verified = $false
if ($service -and $exeTrusted) {
    if ($service.Status -ne 'Running') {
        Write-Host "Starting $ServiceName to restore the original names ..."
        Start-Service -Name $ServiceName
        $service.WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
    }
    & $exe --restore-all
    if ($LASTEXITCODE -eq 0) {
        $problems = @(Test-RestoreVerified -Snapshot $snapshot -ReadName { param($id) Invoke-HelperReadName -Exe $exe -EndpointId $id })
        if ($problems.Count -eq 0) {
            # Verified only if the snapshot could be read (trusted state folder) or there is no state at all.
            $verified = $stateTrusted -or -not [IO.Directory]::Exists($state)
            Write-Host "Verified: $($snapshot.Count) endpoint(s) have their original names."
        }
        else {
            Write-Warning "The restore reported success, but: $($problems -join '; ')."
        }
    }
}
elseif ($service) {
    Write-Warning "$exe is missing or its folder is not trusted; cannot restore the names."
}
else {
    Write-Host "Service $ServiceName is not installed."
}
if ($service -and -not $verified) {
    $msg = 'Restoring the original device names failed or could not be verified (see above). The names stay as they are; originals.json is kept.'
    if (-not $Force) { throw "$msg Fix the problem and run again, or pass -Force to remove the service anyway." }
    Write-Warning $msg
}

# 4. Stop and delete the service, then its files.
if ($service) {
    if ((Get-Service -Name $ServiceName).Status -ne 'Stopped') {
        Stop-Service -Name $ServiceName -Force
        (Get-Service -Name $ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
    sc.exe delete $ServiceName | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "sc.exe delete failed ($LASTEXITCODE)." }
}
if ([IO.Directory]::Exists($installDir)) {
    if (@(Get-FolderProblems -Path $installDir).Count -eq 0) { Remove-TrustedTree $installDir }
    else { Write-Warning "$installDir is not trusted; left in place: $((@(Get-FolderProblems -Path $installDir)) -join '; ')." }
}
if ([IO.Directory]::Exists($appRoot) -and @(Get-ChildItem -LiteralPath $appRoot -Force).Count -eq 0 -and @(Get-FolderProblems -Path $appRoot).Count -eq 0) {
    [IO.Directory]::Delete($appRoot)
}
if ([Diagnostics.EventLog]::SourceExists($EventSource)) { Remove-EventLog -Source $EventSource }

# 5. State: delete only the files the helper writes, only after a verified restore, and the folders only when empty.
if ($verified) {
    foreach ($f in @($originals, ($originals + '.tmp'))) { if ([IO.File]::Exists($f)) { [IO.File]::Delete($f) } }
    if ([IO.Directory]::Exists($state)) {
        if (@(Get-ChildItem -LiteralPath $state -Force).Count -eq 0) { [IO.Directory]::Delete($state) }
        else { Write-Warning "$state has other files; left in place." }
    }
    if ([IO.Directory]::Exists($dataRoot) -and @(Get-ChildItem -LiteralPath $dataRoot -Force).Count -eq 0 -and @(Get-FolderProblems -Path $dataRoot).Count -eq 0) {
        [IO.Directory]::Delete($dataRoot)
    }
}
elseif ([IO.Directory]::Exists($state)) {
    Write-Warning "Kept $state (original names). Reinstall the helper and run this script again to restore them."
}
Write-Host 'Uninstalled.'
