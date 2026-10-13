# Shared functions for publish-helper.ps1 (unelevated), install-helper.ps1 and uninstall-helper.ps1 (elevated).
# Windows PowerShell 5.1. No function here runs dotnet or MSBuild.
#
# Trust model (see README "Windows device names"):
# - Only publish-helper.ps1 builds, and it refuses to run elevated. The elevated scripts never run repository code other
#   than themselves and this module, and never run dotnet/MSBuild.
# - Paths come from the known-folder API ([Environment]::GetFolderPath), never from $env:ProgramFiles / $env:ProgramData,
#   which a user can override through HKCU\Environment.
# - A folder is "trusted" when no folder on its path is a reparse point, its owner is SYSTEM, Administrators or
#   TrustedInstaller, and no allow entry lets anyone else write, delete, change permissions or take ownership
#   (%ProgramData% is checked with -AllowUserCreate: Users may create there, but not delete or re-permission).
# - The installer never deletes a folder it did not create. An existing folder that is not trusted stops the install.
Set-StrictMode -Version 3

$script:SidSystem = 'S-1-5-18'
$script:SidAdministrators = 'S-1-5-32-544'
$script:SidTrustedInstaller = 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'
$script:ManifestName = 'manifest.json'
$script:ManifestVersion = 1

function Test-IsElevated {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-CurrentUserSid { [Security.Principal.WindowsIdentity]::GetCurrent().User.Value }

function Get-CurrentSessionId { [Diagnostics.Process]::GetCurrentProcess().SessionId }

function Get-BootTimeUtc { (Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime() }

<#
.SYNOPSIS
Resolves a known folder through the shell API (HKLM-backed for the machine folders), not through environment variables.
#>
function Get-KnownFolder {
    param([Parameter(Mandatory)][ValidateSet('ProgramFiles', 'CommonApplicationData', 'LocalApplicationData')][string]$Name)
    if ($Name -eq 'ProgramFiles' -and -not [Environment]::Is64BitProcess) {
        throw 'Run this script from 64-bit Windows PowerShell: a 32-bit process resolves Program Files to "Program Files (x86)".'
    }
    $path = [Environment]::GetFolderPath([Environment+SpecialFolder]$Name)
    if ([string]::IsNullOrEmpty($path) -or -not [IO.Path]::IsPathRooted($path) -or $path.StartsWith('\\')) {
        throw "Known folder $Name resolved to '$path', which is not a local absolute path."
    }
    return [IO.Path]::GetFullPath($path).TrimEnd('\')
}

function Get-DefaultPublishDir { Join-Path (Get-KnownFolder LocalApplicationData) 'audiomixer\helper-publish' }

function Test-TrustedSid([string]$Sid) { return ($Sid -eq $script:SidSystem -or $Sid -eq $script:SidAdministrators -or $Sid -eq $script:SidTrustedInstaller) }

<#
.SYNOPSIS
Owner and DACL problems of a file-system security descriptor (nothing when trusted).
#>
function Get-AclProblems {
    param(
        [Parameter(Mandatory)][Security.AccessControl.FileSystemSecurity]$Acl,
        [switch]$AllowUserCreate
    )
    $owner = $Acl.GetOwner([Security.Principal.SecurityIdentifier])
    if ($null -eq $owner -or -not (Test-TrustedSid $owner.Value)) {
        "owner is $(if ($owner) { $owner.Value } else { 'unknown' }), not SYSTEM, Administrators or TrustedInstaller"
    }
    $R = [Security.AccessControl.FileSystemRights]
    $takeover = [int]($R::Delete -bor $R::DeleteSubdirectoriesAndFiles -bor $R::ChangePermissions -bor $R::TakeOwnership)
    $write = [int]($R::WriteData -bor $R::AppendData -bor $R::WriteExtendedAttributes -bor $R::WriteAttributes)
    $forbidden = if ($AllowUserCreate) { $takeover } else { $takeover -bor $write }
    foreach ($rule in $Acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow) { continue }
        if (($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -ne 0) { continue }
        $sid = $rule.IdentityReference.Value
        if (Test-TrustedSid $sid) { continue }
        $rights = [int]$rule.FileSystemRights
        if (($rights -band 0x10000000) -ne 0) { $rights = $rights -bor $takeover -bor $write }  # GENERIC_ALL
        if (($rights -band 0x40000000) -ne 0) { $rights = $rights -bor $write }                 # GENERIC_WRITE
        $bad = $rights -band $forbidden
        if ($bad -ne 0) { "$sid may $([Security.AccessControl.FileSystemRights]$bad)" }
    }
}

<#
.SYNOPSIS
The path itself or the first ancestor that is a reparse point (junction, symlink, mount point), or $null.
#>
function Get-ReparsePointOnPath([Parameter(Mandatory)][string]$Path) {
    $d = New-Object IO.DirectoryInfo ([IO.Path]::GetFullPath($Path))
    while ($null -ne $d) {
        $d.Refresh()
        if ($d.Exists -and (($d.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)) { return $d.FullName }
        $d = $d.Parent
    }
    return $null
}

function Get-FolderProblems {
    param([Parameter(Mandatory)][string]$Path, [switch]$AllowUserCreate)
    if (-not [IO.Directory]::Exists($Path)) { return "$Path does not exist (or is not a folder)" }
    $reparse = Get-ReparsePointOnPath $Path
    if ($reparse) { "$reparse is a reparse point (junction or link)" }
    $acl = (New-Object IO.DirectoryInfo $Path).GetAccessControl([Security.AccessControl.AccessControlSections]'Owner, Access')
    Get-AclProblems -Acl $acl -AllowUserCreate:$AllowUserCreate
}

function Assert-TrustedFolder {
    param([Parameter(Mandatory)][string]$Path, [switch]$AllowUserCreate)
    $problems = @(Get-FolderProblems -Path $Path -AllowUserCreate:$AllowUserCreate)
    if ($problems.Count -gt 0) { throw "$Path is not a trusted folder: $($problems -join '; ')." }
}

<#
.SYNOPSIS
Protected DACL: SYSTEM and Administrators full control (inherited by everything inside); optionally Users read/execute.
#>
function New-ProtectedDirectorySecurity([switch]$UsersRead) {
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $inherit = [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    $none = [Security.AccessControl.PropagationFlags]::None
    $allow = [Security.AccessControl.AccessControlType]::Allow
    foreach ($sid in @($script:SidSystem, $script:SidAdministrators)) {
        $id = New-Object Security.Principal.SecurityIdentifier($sid)
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($id, 'FullControl', $inherit, $none, $allow)))
    }
    if ($UsersRead) {
        $users = New-Object Security.Principal.SecurityIdentifier('S-1-5-32-545')
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($users, 'ReadAndExecute', $inherit, $none, $allow)))
    }
    return $acl
}

<#
.SYNOPSIS
Creates a folder with the protected DACL applied at creation, or adopts an existing folder only if it is already trusted.
Never deletes anything. Verifies owner, DACL and reparse points afterwards, which also catches a folder someone created
between the existence check and the create (Directory.CreateDirectory does not fail on an existing folder).
#>
function New-TrustedFolder {
    param([Parameter(Mandatory)][string]$Path, [switch]$UsersRead)
    if ([IO.Directory]::Exists($Path) -or [IO.File]::Exists($Path)) {
        $problems = @(Get-FolderProblems -Path $Path)
        if ($problems.Count -gt 0) {
            throw "$Path already exists and is not trusted ($($problems -join '; ')). The installer did not create it, so it does not touch it. Inspect it, remove it yourself if it is not needed, and run the installer again."
        }
        (New-Object IO.DirectoryInfo $Path).SetAccessControl((New-ProtectedDirectorySecurity -UsersRead:$UsersRead))
    }
    else {
        [void][IO.Directory]::CreateDirectory($Path, (New-ProtectedDirectorySecurity -UsersRead:$UsersRead))
    }
    $problems = @(Get-FolderProblems -Path $Path)
    if ($problems.Count -gt 0) {
        throw "$Path is not trusted after creating it ($($problems -join '; ')). Something else created or changed it; nothing was written into it."
    }
}

<#
.SYNOPSIS
Recursively deletes a folder this installer created inside a trusted, admin-only tree. Refuses anything that is not trusted.
#>
function Remove-TrustedTree([Parameter(Mandatory)][string]$Path) {
    Assert-TrustedFolder $Path
    Remove-Item -LiteralPath $Path -Recurse -Force
}

function Get-BytesSha256([byte[]]$Bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return (-join ($sha.ComputeHash($Bytes) | ForEach-Object { $_.ToString('x2') })) }
    finally { $sha.Dispose() }
}

function Get-FileSha256([Parameter(Mandatory)][string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Test-SafeRelativePath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return $false }
    if ([IO.Path]::IsPathRooted($Path) -or $Path.StartsWith('\') -or $Path.StartsWith('/')) { return $false }
    if ($Path -match '(^|[\\/])\.{1,2}([\\/]|$)') { return $false }   # . or .. segments
    if ($Path -match '[:*?"<>|]') { return $false }                    # drive letters, alternate data streams, wildcards
    if ($Path.IndexOfAny([IO.Path]::GetInvalidPathChars()) -ge 0) { return $false }
    return $true
}

<#
.SYNOPSIS
Writes manifest.json (every published file with size and SHA-256, plus who built it, in which session, and when) and
returns the SHA-256 of the manifest bytes.
#>
function New-PublishManifest {
    param(
        [Parameter(Mandatory)][string]$Dir,
        [Parameter(Mandatory)][string]$UserSid,
        [Parameter(Mandatory)][int]$SessionId,
        [datetime]$NowUtc = [datetime]::UtcNow
    )
    $root = [IO.Path]::GetFullPath($Dir).TrimEnd('\')
    $files = @(Get-ChildItem -LiteralPath $root -Recurse -File -Force | Where-Object { $_.FullName -ne (Join-Path $root $script:ManifestName) } |
        Sort-Object FullName | ForEach-Object {
            [ordered]@{ path = $_.FullName.Substring($root.Length + 1); size = $_.Length; sha256 = (Get-FileSha256 $_.FullName) }
        })
    $manifest = [ordered]@{
        version    = $script:ManifestVersion
        userSid    = $UserSid
        sessionId  = $SessionId
        createdUtc = $NowUtc.ToUniversalTime().ToString('o')
        files      = $files
    }
    $bytes = (New-Object Text.UTF8Encoding($false)).GetBytes(($manifest | ConvertTo-Json -Depth 5))
    [IO.File]::WriteAllBytes((Join-Path $root $script:ManifestName), $bytes)
    return (Get-BytesSha256 $bytes)
}

<#
.SYNOPSIS
Reads manifest.json once, checks its SHA-256 against the value publish-helper.ps1 printed, and parses those same bytes.
#>
function Read-PublishManifest {
    param([Parameter(Mandatory)][string]$Dir, [Parameter(Mandatory)][string]$ExpectedSha256)
    $path = Join-Path $Dir $script:ManifestName
    if (-not [IO.File]::Exists($path)) { throw "No $script:ManifestName in $Dir. Run scripts\publish-helper.ps1 (not elevated) first." }
    $bytes = [IO.File]::ReadAllBytes($path)
    $actual = Get-BytesSha256 $bytes
    if ($actual -ne $ExpectedSha256.ToLowerInvariant()) {
        throw "The manifest's SHA-256 is $actual, not the $ExpectedSha256 that publish-helper.ps1 printed. It changed after publishing; run publish-helper.ps1 again."
    }
    return ((New-Object Text.UTF8Encoding($false)).GetString($bytes) | ConvertFrom-Json)
}

function ConvertTo-UtcDate($Value) {
    if ($Value -is [datetime]) { return $Value.ToUniversalTime() }
    return [datetime]::Parse([string]$Value, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime()
}

<#
.SYNOPSIS
Problems with a parsed manifest: wrong version, built by another account or in another session, too old, from before the
last boot, from the future, unsafe or duplicate paths, malformed hashes. Nothing when it is acceptable.
#>
function Test-PublishManifest {
    param(
        [Parameter(Mandatory)]$Manifest,
        [Parameter(Mandatory)][int]$SessionId,
        [Parameter(Mandatory)][datetime]$NowUtc,
        [Parameter(Mandatory)][datetime]$BootUtc,
        [int]$MaxAgeMinutes = 60
    )
    $names = @($Manifest.PSObject.Properties.Name)
    foreach ($required in 'version', 'userSid', 'sessionId', 'createdUtc', 'files') {
        if ($names -notcontains $required) { "the manifest has no '$required'"; return }
    }
    if ($Manifest.version -ne $script:ManifestVersion) { "manifest version $($Manifest.version) is not $script:ManifestVersion" }
    if ([string]$Manifest.userSid -notmatch '^S-1-(5-21|12-1)(-\d+)+$') { "the manifest's userSid '$($Manifest.userSid)' is not a user account SID" }
    if ([int]$Manifest.sessionId -ne $SessionId) { "the manifest was written in Windows session $($Manifest.sessionId), this is session $SessionId" }
    try {
        $created = ConvertTo-UtcDate $Manifest.createdUtc
        if ($created -gt $NowUtc.AddMinutes(5)) { "the manifest is dated in the future ($($created.ToString('o')))" }
        elseif ($created -lt $NowUtc.AddMinutes(-$MaxAgeMinutes)) { "the manifest is older than $MaxAgeMinutes minutes; run publish-helper.ps1 again" }
        if ($created -lt $BootUtc) { 'the manifest was written before the last restart; run publish-helper.ps1 again' }
    }
    catch { "the manifest's createdUtc '$($Manifest.createdUtc)' is not a date" }
    $files = @($Manifest.files)
    if ($files.Count -eq 0) { 'the manifest lists no files' }
    $seen = @{}
    foreach ($f in $files) {
        if (-not (Test-SafeRelativePath ([string]$f.path))) { "'$($f.path)' is not a plain relative path"; continue }
        if ([string]$f.sha256 -notmatch '^[0-9a-fA-F]{64}$') { "'$($f.path)' has no valid SHA-256" }
        $key = ([string]$f.path).ToLowerInvariant()
        if ($seen.ContainsKey($key)) { "'$($f.path)' is listed twice" }
        $seen[$key] = $true
    }
}

<#
.SYNOPSIS
Which account the service will serve. publish-helper.ps1 recorded the SID of the user who ran it (a normal, unelevated
PowerShell). With UAC "admin approval" (the usual case) the elevated token of the same logon has the same user SID, so
the two must match. If they differ (elevated with another account's credentials), the elevated admin must confirm the
account explicitly with -AllowedUserSid.
#>
function Resolve-AllowedUserSid {
    param([Parameter(Mandatory)][string]$ManifestSid, [Parameter(Mandatory)][string]$ElevatedSid, [string]$Explicit)
    if ($ManifestSid -notmatch '^S-1-(5-21|12-1)(-\d+)+$') { throw "'$ManifestSid' is not a user account SID." }
    if ($Explicit) {
        if ($Explicit -ne $ManifestSid) { throw "-AllowedUserSid $Explicit does not match the account that ran publish-helper.ps1 ($ManifestSid)." }
        return $Explicit
    }
    if ($ManifestSid -ne $ElevatedSid) {
        throw "publish-helper.ps1 ran as $ManifestSid, but this elevated PowerShell runs as $ElevatedSid (elevated with another account's credentials?). To let $ManifestSid use the helper, pass -AllowedUserSid $ManifestSid."
    }
    return $ManifestSid
}

<#
.SYNOPSIS
Copies exactly the files in the manifest from the (user-writable) publish folder into a protected staging folder, then
hashes each copy there and compares it with the manifest. Hashing the copy, not the source, means nothing can be swapped
between the check and the install. Links are refused, so the elevated copy cannot be pointed at a file the user cannot read.
#>
function Copy-VerifiedFiles {
    param([Parameter(Mandatory)][string]$SourceDir, [Parameter(Mandatory)]$Manifest, [Parameter(Mandatory)][string]$DestDir)
    $src = [IO.Path]::GetFullPath($SourceDir).TrimEnd('\')
    $reparse = Get-ReparsePointOnPath $src
    if ($reparse) { throw "$reparse is a reparse point; refusing to copy from it." }
    foreach ($f in @($Manifest.files)) {
        $rel = [string]$f.path
        if (-not (Test-SafeRelativePath $rel)) { throw "Manifest entry '$rel' is not a plain relative path." }
        $from = [IO.Path]::GetFullPath((Join-Path $src $rel))
        if (-not $from.StartsWith($src + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "Manifest entry '$rel' points outside $src." }
        if (-not [IO.File]::Exists($from)) { throw "$from is listed in the manifest but missing." }
        if (([IO.File]::GetAttributes($from) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "$from is a link; refusing to copy it." }
        $reparse = Get-ReparsePointOnPath (Split-Path -Parent $from)
        if ($reparse) { throw "$reparse is a reparse point; refusing to copy from it." }
        $to = Join-Path $DestDir $rel
        $toDir = Split-Path -Parent $to
        if (-not [IO.Directory]::Exists($toDir)) { [void][IO.Directory]::CreateDirectory($toDir) }  # inherits the staging DACL
        [IO.File]::Copy($from, $to, $false)
        $hash = Get-FileSha256 $to
        if ($hash -ne ([string]$f.sha256).ToLowerInvariant()) {
            throw "SHA-256 of $rel is $hash, the manifest says $($f.sha256). The publish output changed after publishing; nothing was installed."
        }
    }
}

<#
.SYNOPSIS
Removes DOTNET_*, COMPlus_* and CORECLR_* variables from this process, so the helper exe started from an elevated script
cannot be redirected to another runtime (DOTNET_ROOT), given startup hooks or a profiler from the user's environment.
#>
function Clear-DotnetEnvironment {
    Get-ChildItem Env: | Where-Object { $_.Name -match '^(DOTNET_|COMPlus_|CORECLR_)' } | ForEach-Object { Remove-Item -LiteralPath ("Env:" + $_.Name) }
}

<#
.SYNOPSIS
originals.json as a hashtable: endpoint id -> original name. Empty when the file does not exist.
#>
function Read-OriginalsSnapshot([Parameter(Mandatory)][string]$Path) {
    $map = @{}
    if (-not [IO.File]::Exists($Path)) { return $map }
    $json = [IO.File]::ReadAllText($Path, (New-Object Text.UTF8Encoding($false)))
    if ([string]::IsNullOrWhiteSpace($json)) { return $map }
    $obj = $json | ConvertFrom-Json
    foreach ($p in $obj.PSObject.Properties) { $map[$p.Name] = [string]$p.Value.name }
    return $map
}

<#
.SYNOPSIS
Checks that every endpoint in the snapshot now has its original name again. $ReadName is called with an endpoint id and
returns an object with 'found' and 'name' (from AudioMixer.Helper.exe --read-name), or $null when it could not read.
An endpoint that no longer exists counts as restored (the driver was removed). Returns the problems; nothing when verified.
#>
function Test-RestoreVerified {
    param([Parameter(Mandatory)][hashtable]$Snapshot, [Parameter(Mandatory)][scriptblock]$ReadName)
    foreach ($id in $Snapshot.Keys) {
        $r = & $ReadName $id
        if ($null -eq $r) { "${id}: could not read its name"; continue }
        if (-not $r.found) { continue }
        if ([string]$r.name -cne $Snapshot[$id]) { "${id}: is '$($r.name)', expected '$($Snapshot[$id])'" }
    }
}

function Invoke-HelperReadName([Parameter(Mandatory)][string]$Exe, [Parameter(Mandatory)][string]$EndpointId) {
    $out = & $Exe --read-name $EndpointId
    if ($LASTEXITCODE -ne 0) { return $null }
    return (($out | Out-String) | ConvertFrom-Json)
}

<#
.SYNOPSIS
Quotes one argument for a native program that splits its command line with the Microsoft C runtime rules (sc.exe does).
Plain tokens stay as they are; anything with whitespace or a double quote is wrapped in quotes, with embedded quotes
written as \" and backslashes doubled only where they precede a quote.
#>
function ConvertTo-NativeArgument([AllowEmptyString()][string]$Value) {
    if ($Value.Length -gt 0 -and $Value -notmatch '[\s"]') { return $Value }
    $sb = New-Object Text.StringBuilder
    [void]$sb.Append('"')
    $backslashes = 0
    foreach ($c in $Value.ToCharArray()) {
        if ($c -eq [char]'\') { $backslashes++; continue }
        if ($c -eq [char]'"') { [void]$sb.Append([char]'\', 2 * $backslashes + 1).Append('"') }
        else { [void]$sb.Append([char]'\', $backslashes).Append($c) }
        $backslashes = 0
    }
    [void]$sb.Append([char]'\', 2 * $backslashes).Append('"')
    return $sb.ToString()
}

<#
.SYNOPSIS
One command line from separate argument tokens, each quoted with ConvertTo-NativeArgument.
#>
function Join-NativeArguments([Parameter(Mandatory)][string[]]$Arguments) {
    return (($Arguments | ForEach-Object { ConvertTo-NativeArgument $_ }) -join ' ')
}

<#
.SYNOPSIS
Runs %SystemRoot%\System32\sc.exe with the given argument tokens and returns its exit code.
The command line is built here and handed to Start-Process as ONE pre-quoted string, which Windows PowerShell 5.1 and
PowerShell 7 both pass through unchanged. (Passing a token such as '\"C:\Program Files\...\"' directly, as
`sc.exe ... binPath= $x`, does not survive 5.1: it sees the quotes as already quoting the space, so sc.exe gets the path
split in two and fails with 1639, ERROR_INVALID_COMMAND_LINE.)
#>
function Invoke-Sc([Parameter(Mandatory)][string[]]$Arguments) {
    $sc = Join-Path ([Environment]::SystemDirectory) 'sc.exe'
    $p = Start-Process -FilePath $sc -ArgumentList (Join-NativeArguments $Arguments) -Wait -PassThru -NoNewWindow
    return [int]$p.ExitCode
}

function Get-QuotedImagePath([Parameter(Mandatory)][string]$Exe) { return '"' + $Exe + '"' }

<#
.SYNOPSIS
Creates the service (New-Service: quoted image path, automatic start, LocalSystem), or, when a service of that name already
exists (an update, or a re-run after a partial install), reconfigures it in place with sc.exe config.
#>
function Register-HelperService {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$Exe,
        [Parameter(Mandatory)][string]$DisplayName,
        [Parameter(Mandatory)][string]$Description
    )
    $image = Get-QuotedImagePath $Exe
    if (Get-Service -Name $Name -ErrorAction SilentlyContinue) {
        $code = Invoke-Sc @('config', $Name, 'binPath=', $image, 'start=', 'auto', 'obj=', 'LocalSystem', 'DisplayName=', $DisplayName)
        if ($code -ne 0) { throw "sc.exe config $Name failed ($code)." }
        $code = Invoke-Sc @('description', $Name, $Description)
        if ($code -ne 0) { throw "sc.exe description $Name failed ($code)." }
    }
    else {
        # New-Service without -Credential registers the service as LocalSystem.
        New-Service -Name $Name -BinaryPathName $image -DisplayName $DisplayName -Description $Description -StartupType Automatic | Out-Null
    }
}

<#
.SYNOPSIS
Fails closed unless the registered service runs exactly the quoted path (no unquoted-service-path ambiguity) as LocalSystem.
#>
function Assert-HelperServiceRegistration([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][string]$Exe) {
    $svc = Get-CimInstance Win32_Service -Filter "Name='$Name'"
    if ($null -eq $svc) { throw "Service $Name is not registered." }
    $expected = Get-QuotedImagePath $Exe
    if ($svc.PathName -ne $expected) { throw "Service image path is [$($svc.PathName)], expected [$expected]. Not starting it." }
    if ($svc.StartName -ne 'LocalSystem') { throw "Service $Name runs as [$($svc.StartName)], expected LocalSystem. Not starting it." }
}

<#
.SYNOPSIS
Restart after 5 s, 5 s, then 60 s; reset the failure count after one day. Every sc.exe option and value is its own token.
#>
function Set-HelperServiceRecovery([Parameter(Mandatory)][string]$Name) {
    $code = Invoke-Sc @('failure', $Name, 'reset=', '86400', 'actions=', 'restart/5000/restart/5000/restart/60000')
    if ($code -ne 0) { throw "sc.exe failure $Name failed ($code)." }
}

<#
.SYNOPSIS
Removes helper.staging-* / helper.old-* folders an interrupted install left in the app folder, but only those that are
trusted (admin-only, no links). Anything else is reported and left alone.
#>
function Remove-StaleInstallFolders([Parameter(Mandatory)][string]$AppRoot) {
    if (-not [IO.Directory]::Exists($AppRoot)) { return }
    foreach ($d in @(Get-ChildItem -LiteralPath $AppRoot -Directory -Force | Where-Object { $_.Name -like 'helper.staging-*' -or $_.Name -like 'helper.old-*' })) {
        $problems = @(Get-FolderProblems -Path $d.FullName)
        if ($problems.Count -eq 0) { Write-Host "Removing leftover $($d.FullName) ..."; Remove-TrustedTree $d.FullName }
        else { Write-Warning "$($d.FullName) is left over from an earlier install but is not trusted ($($problems -join '; ')); left in place." }
    }
}

# Turns the exit code of "AudioMixer.Helper.exe --ping" (run by install-helper.ps1 as the installing account) into a verdict.
# Exit codes: 0 ok, 1 refused for another reason, 3 unreachable, 4 untrusted server, 5 forbidden (not the served account).
# Returns @{ Ok; Message }. Ok is true only when the service answered AND its identity check accepted the caller, which
# proves the check works for the served account. When the installer is another account (-AllowedUserSid), "forbidden" is
# the expected answer and also proves the service is up and checking.
function Get-PingVerdict([int]$ExitCode, [Parameter(Mandatory)][string]$AllowedSid, [Parameter(Mandatory)][string]$CallerSid) {
    $sameUser = $AllowedSid -eq $CallerSid
    switch ($ExitCode) {
        0 { return @{ Ok = $true; Message = 'The service answered the ping and accepted this account.' } }
        5 {
            if (-not $sameUser) { return @{ Ok = $true; Message = 'The service answered and, as expected, refused this account (it serves only the allowed user).' } }
            return @{ Ok = $false; Message = 'The service answered but refused the account it is meant to serve: its client identity check is failing. See Event Viewer > Application, source "audiomixer helper".' }
        }
        3 { return @{ Ok = $false; Message = 'The service is running but its pipe is not reachable. See Event Viewer > Application, source "audiomixer helper".' } }
        4 { return @{ Ok = $false; Message = 'The pipe is not served by the installed helper service as LocalSystem. Do not use it; check for another process holding the pipe name.' } }
        default { return @{ Ok = $false; Message = "The service answered the ping with an error (exit code $ExitCode). See Event Viewer > Application, source ""audiomixer helper""." } }
    }
}

Export-ModuleMember -Function *
