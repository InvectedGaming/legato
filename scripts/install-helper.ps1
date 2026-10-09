# Installs (or updates) the audiomixer device-rename helper as a Windows service.
#
#   WARNING: the helper runs as LocalSystem (SYSTEM). It accepts exactly one kind of change over a local named pipe:
#   the Windows name (device description) of a Virtual Audio Cable line endpoint. See README "Windows device names".
#
# Run from an elevated Windows PowerShell 5.1 (Run as administrator):
#   powershell -ExecutionPolicy Bypass -File scripts\install-helper.ps1
#
# What it does:
#   1. dotnet publish src\AudioMixer.Helper (Release, framework-dependent .NET 8) to a temp folder.
#   2. Stops the service if it exists, copies the files to %ProgramFiles%\audiomixer\helper.
#   3. Creates %ProgramData%\audiomixer\helper (SYSTEM + Administrators only) for originals.json.
#   4. Registers the event log source "audiomixer helper" (Application log).
#   5. sc.exe create (or config) AudioMixerHelper: start= auto, obj= LocalSystem, quoted binPath.
#   6. sc.exe failure: restart after 5 s, 5 s, then 60 s; reset the count after one day.
#   7. Starts the service and pings it.
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'audiomixer\helper')
)
$ErrorActionPreference = 'Stop'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated PowerShell (Run as administrator).'
}

$ServiceName = 'AudioMixerHelper'
$EventSource = 'audiomixer helper'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\AudioMixer.Helper\AudioMixer.Helper.csproj'
if (-not (Test-Path $project)) { throw "Helper project not found: $project" }

function Set-AdminOnlyAcl([string]$Path, [bool]$UsersRead) {
    # Protected DACL: SYSTEM + Administrators full control (inherited); optionally Users read/execute.
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $inherit = [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    $none = [Security.AccessControl.PropagationFlags]::None
    $allow = [Security.AccessControl.AccessControlType]::Allow
    $system = New-Object Security.Principal.SecurityIdentifier('S-1-5-18')
    $admins = New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')
    $users = New-Object Security.Principal.SecurityIdentifier('S-1-5-32-545')
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($system, 'FullControl', $inherit, $none, $allow)))
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($admins, 'FullControl', $inherit, $none, $allow)))
    if ($UsersRead) {
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($users, 'ReadAndExecute', $inherit, $none, $allow)))
    }
    $acl.SetOwner($admins)
    Set-Acl -Path $Path -AclObject $acl
}

function New-TrustedFolder([string]$Path, [bool]$UsersRead) {
    # %ProgramData% lets users create folders; a folder a user made (or a junction) is replaced by one we own.
    if (Test-Path $Path) {
        $item = Get-Item $Path -Force
        $owner = (Get-Acl $Path).Owner
        $isReparse = ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0
        if ($isReparse -or ($owner -notmatch '^(BUILTIN\\Administrators|NT AUTHORITY\\SYSTEM)$')) {
            Write-Warning "$Path is owned by '$owner'$(if ($isReparse) { ' and is a reparse point' }); recreating it."
            if ($isReparse) { [IO.Directory]::Delete($Path) } else { Remove-Item $Path -Recurse -Force }
        }
    }
    if (-not (Test-Path $Path)) { New-Item -ItemType Directory -Path $Path | Out-Null }
    Set-AdminOnlyAcl $Path $UsersRead
}

# 1. Publish.
$staging = Join-Path ([IO.Path]::GetTempPath()) ('audiomixer-helper-' + [Guid]::NewGuid().ToString('n'))
Write-Host "Publishing the helper to $staging ..."
dotnet publish $project -c Release -r win-x64 --self-contained false -o $staging --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

try {
    # 2. Stop an existing service, then copy.
    $existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($existing -and $existing.Status -ne 'Stopped') {
        Write-Host "Stopping $ServiceName ..."
        Stop-Service -Name $ServiceName -Force
        $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
    if (-not (Test-Path $InstallDir)) { New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null }
    # Program Files: only SYSTEM and Administrators may change the binaries the service runs.
    Set-AdminOnlyAcl $InstallDir $true
    Get-ChildItem $InstallDir -Force | Remove-Item -Recurse -Force
    Copy-Item (Join-Path $staging '*') $InstallDir -Recurse -Force
}
finally {
    Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue
}
$exe = Join-Path $InstallDir 'AudioMixer.Helper.exe'
if (-not (Test-Path $exe)) { throw "Publish output has no AudioMixer.Helper.exe in $InstallDir." }

# 3. State folder for originals.json.
$dataRoot = Join-Path $env:ProgramData 'audiomixer'
New-TrustedFolder $dataRoot $true
New-TrustedFolder (Join-Path $dataRoot 'helper') $false

# 4. Event log source.
if (-not [Diagnostics.EventLog]::SourceExists($EventSource)) {
    New-EventLog -LogName Application -Source $EventSource
}

# 5. Service registration (quoted path, explicit start mode and account).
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
sc.exe description $ServiceName 'Renames Virtual Audio Cable line endpoints for audiomixer (local named pipe, interactive users only).' | Out-Null

# 6. Recovery: restart on failure.
sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/restart/60000 | Out-Host
if ($LASTEXITCODE -ne 0) { throw "sc.exe failure failed ($LASTEXITCODE)." }

# 7. Start and check.
sc.exe start $ServiceName | Out-Null
(Get-Service -Name $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
& $exe --ping
if ($LASTEXITCODE -ne 0) { Write-Warning 'The service is running but did not answer the ping. See Event Viewer > Application, source "audiomixer helper".' }
Write-Host "Installed. The service runs as SYSTEM from $InstallDir. Remove it with scripts\uninstall-helper.ps1."
