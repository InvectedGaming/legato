# Step 2 of 2 of installing (or updating) the audiomixer device-rename helper as a Windows service.
#
#   WARNING: the helper runs as LocalSystem (SYSTEM). It accepts exactly one kind of change over a local named pipe:
#   the Windows name (device description) of a Virtual Audio Cable line endpoint. See README "Windows device names".
#
# First run scripts\publish-helper.ps1 from a NORMAL PowerShell. It prints the command for this step, to be run from an
# ELEVATED Windows PowerShell 5.1 (Run as administrator), in the repo folder:
#   powershell -ExecutionPolicy Bypass -File scripts\install-helper.ps1 -ManifestSha256 <hash printed by publish-helper.ps1>
#
# This script never builds and never runs dotnet or MSBuild. What it does:
#   1. Resolves Program Files / ProgramData with the known-folder API (not $env:...), and checks both are trusted.
#   2. Reads the manifest written by publish-helper.ps1 once, checks its SHA-256 equals -ManifestSha256, and that it was
#      written by the same account (see -AllowedUserSid), in this Windows session, within 60 minutes, after the last boot.
#   3. Creates a staging folder under %ProgramFiles%\audiomixer with an Administrators/SYSTEM-only DACL, copies exactly the
#      listed files into it (no links), and checks the SHA-256 of every copy against the manifest.
#   4. Stops the service if it exists and swaps the staging folder in as %ProgramFiles%\audiomixer\helper.
#   5. Creates %ProgramData%\audiomixer\helper (SYSTEM + Administrators only) for originals.json. A folder that already
#      exists and is not trusted stops the install; it is never deleted.
#   6. Registers the event log source "audiomixer helper" (Application log).
#   7. sc.exe create (or config) AudioMixerHelper: start= auto, obj= LocalSystem, quoted binPath.
#   8. Records the one account the service serves in HKLM\SYSTEM\CurrentControlSet\Services\AudioMixerHelper\Parameters
#      (AllowedUserSid), with a SYSTEM/Administrators-only DACL.
#   9. sc.exe failure: restart after 5 s, 5 s, then 60 s; reset the count after one day.
#  10. Starts the service and pings it (the ping checks that the pipe is served by this service, as LocalSystem).
#
# Trust model: the elevated step trusts what YOUR unelevated session built. The manifest hash you pass ties this step to
# the publish you just ran; the copy-then-hash closes the window between checking and installing. It does not protect
# against malware already running as your user before you publish (it could change the output and the manifest together
# before the hash is printed). The scripts themselves live in your repo: review them before running this step elevated.
[CmdletBinding()]
param(
    # SHA-256 of manifest.json, as printed by publish-helper.ps1.
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ManifestSha256,
    # Where publish-helper.ps1 wrote its output (default %LOCALAPPDATA%\audiomixer\helper-publish).
    [string]$PublishDir,
    # Only needed when this PowerShell was elevated with another account's credentials: the SID of the account that ran
    # publish-helper.ps1 (it must match the manifest). That account is the only one the service will serve.
    [string]$AllowedUserSid
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'HelperInstall.psm1') -Force

if (-not (Test-IsElevated)) {
    throw 'Run install-helper.ps1 from an elevated PowerShell (Run as administrator). Build first, NOT elevated, with scripts\publish-helper.ps1.'
}
Clear-DotnetEnvironment

$ServiceName = 'AudioMixerHelper'
$EventSource = 'audiomixer helper'

# 1. Trusted roots.
$programFiles = Get-KnownFolder ProgramFiles
$programData = Get-KnownFolder CommonApplicationData
Assert-TrustedFolder $programFiles
Assert-TrustedFolder $programData -AllowUserCreate
if (-not $PublishDir) { $PublishDir = Get-DefaultPublishDir }
$PublishDir = [IO.Path]::GetFullPath($PublishDir)

# 2. Manifest.
$manifest = Read-PublishManifest -Dir $PublishDir -ExpectedSha256 $ManifestSha256
$problems = @(Test-PublishManifest -Manifest $manifest -SessionId (Get-CurrentSessionId) -NowUtc ([datetime]::UtcNow) -BootUtc (Get-BootTimeUtc))
if ($problems.Count -gt 0) { throw "The publish manifest is not acceptable: $($problems -join '; ')." }
$allowed = Resolve-AllowedUserSid -ManifestSid ([string]$manifest.userSid) -ElevatedSid (Get-CurrentUserSid) -Explicit $AllowedUserSid
$allowedName = try { (New-Object Security.Principal.SecurityIdentifier($allowed)).Translate([Security.Principal.NTAccount]).Value } catch { $allowed }
Write-Host "The helper will serve $allowedName ($allowed) only."

# 3. Stage and verify.
$appRoot = Join-Path $programFiles 'audiomixer'
New-TrustedFolder $appRoot
$installDir = Join-Path $appRoot 'helper'
$staging = Join-Path $appRoot ('helper.staging-' + [Guid]::NewGuid().ToString('n'))
New-TrustedFolder $staging
try {
    Write-Host "Copying and verifying $(@($manifest.files).Count) files ..."
    Copy-VerifiedFiles -SourceDir $PublishDir -Manifest $manifest -DestDir $staging
    if (-not [IO.File]::Exists((Join-Path $staging 'AudioMixer.Helper.exe'))) { throw 'The publish output has no AudioMixer.Helper.exe.' }

    # 4. Stop the old service, swap the folders.
    $existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($existing -and $existing.Status -ne 'Stopped') {
        Write-Host "Stopping $ServiceName ..."
        Stop-Service -Name $ServiceName -Force
        $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
    $old = $null
    if ([IO.Directory]::Exists($installDir)) {
        Assert-TrustedFolder $installDir
        $old = Join-Path $appRoot ('helper.old-' + [Guid]::NewGuid().ToString('n'))
        [IO.Directory]::Move($installDir, $old)
    }
    [IO.Directory]::Move($staging, $installDir)
    $staging = $null
    Assert-TrustedFolder $installDir
    if ($old) { Remove-TrustedTree $old }
}
finally {
    if ($staging -and [IO.Directory]::Exists($staging)) { Remove-TrustedTree $staging }
}
$exe = Join-Path $installDir 'AudioMixer.Helper.exe'

# 5. State folder for originals.json.
$dataRoot = Join-Path $programData 'audiomixer'
New-TrustedFolder $dataRoot -UsersRead
New-TrustedFolder (Join-Path $dataRoot 'helper')

# 6. Event log source.
if (-not [Diagnostics.EventLog]::SourceExists($EventSource)) {
    New-EventLog -LogName Application -Source $EventSource
}

# 7. Service registration (quoted path, explicit start mode and account).
# The image path must be quoted (it contains spaces). Windows PowerShell 5.1 passes embedded quotes to native programs
# only when they are written as \"; PowerShell 7.3+ passes them as they are.
$legacyArgs = ($PSVersionTable.PSVersion.Major -lt 7) -or ((Get-Variable PSNativeCommandArgumentPassing -ValueOnly -ErrorAction SilentlyContinue) -eq 'Legacy')
$binArg = if ($legacyArgs) { '\"' + $exe + '\"' } else { '"' + $exe + '"' }
if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    sc.exe config $ServiceName binPath= $binArg start= auto obj= LocalSystem DisplayName= 'audiomixer device-rename helper' | Out-Host
}
else {
    sc.exe create $ServiceName binPath= $binArg start= auto obj= LocalSystem DisplayName= 'audiomixer device-rename helper' | Out-Host
}
if ($LASTEXITCODE -ne 0) { throw "sc.exe create/config failed ($LASTEXITCODE)." }
$registered = (Get-CimInstance Win32_Service -Filter "Name='$ServiceName'").PathName
if ($registered -ne ('"' + $exe + '"')) { throw "Service image path is [$registered], expected the quoted path to $exe. Not starting it." }
sc.exe description $ServiceName 'Renames Virtual Audio Cable line endpoints for audiomixer (local named pipe, one user account only).' | Out-Null

# 8. The one account the service serves, in a key only SYSTEM and Administrators can change.
$params = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName\Parameters"
if (-not (Test-Path -LiteralPath $params)) { New-Item -Path $params | Out-Null }
$keyAcl = New-Object Security.AccessControl.RegistrySecurity
$keyAcl.SetAccessRuleProtection($true, $false)
foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {
    $id = New-Object Security.Principal.SecurityIdentifier($sid)
    $keyAcl.AddAccessRule((New-Object Security.AccessControl.RegistryAccessRule($id, 'FullControl', 'ContainerInherit', 'None', 'Allow')))
}
$keyAcl.SetOwner((New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')))
Set-Acl -LiteralPath $params -AclObject $keyAcl
Set-ItemProperty -LiteralPath $params -Name 'AllowedUserSid' -Value $allowed -Type String

# 9. Recovery: restart on failure.
sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/restart/60000 | Out-Host
if ($LASTEXITCODE -ne 0) { throw "sc.exe failure failed ($LASTEXITCODE)." }

# 10. Start and check.
sc.exe start $ServiceName | Out-Null
(Get-Service -Name $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
& $exe --ping
if ($LASTEXITCODE -ne 0) { Write-Warning 'The service is running but did not answer the ping. See Event Viewer > Application, source "audiomixer helper".' }
Write-Host "Installed. The service runs as SYSTEM from $installDir and serves $allowedName only. Remove it with scripts\uninstall-helper.ps1."
