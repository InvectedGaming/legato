# Tests for scripts\HelperInstall.psm1 and the install/uninstall entry checks. Runs unelevated, needs no Pester:
#   powershell -ExecutionPolicy Bypass -File scripts\tests\HelperInstall.Tests.ps1
# Exit code = number of failed tests. Creates and removes folders under %TEMP% only; installs nothing.
$ErrorActionPreference = 'Stop'
$scripts = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $scripts 'HelperInstall.psm1') -Force

$script:failed = 0
$script:passed = 0
function Test([string]$Name, [scriptblock]$Body) {
    try { & $Body; $script:passed++; Write-Host "  ok    $Name" }
    catch { $script:failed++; Write-Host "  FAIL  $Name : $($_.Exception.Message)" -ForegroundColor Red }
}
function Assert-True($Value, [string]$Message = 'expected true') { if (-not $Value) { throw $Message } }
function Assert-Equal($Expected, $Actual) { if ($Expected -ne $Actual) { throw "expected [$Expected], got [$Actual]" } }
function Assert-Throws([scriptblock]$Body, [string]$Like = '*') {
    try { & $Body } catch { if ($_.Exception.Message -notlike $Like) { throw "threw [$($_.Exception.Message)], expected like [$Like]" }; return }
    throw 'expected an exception'
}

$me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('audiomixer-ps-tests-' + [Guid]::NewGuid().ToString('n'))
[void][IO.Directory]::CreateDirectory($tempRoot)

function New-TempDir([string]$Name) { $p = Join-Path $tempRoot $Name; [void][IO.Directory]::CreateDirectory($p); return $p }
function New-ProtectedAcl([string[]]$Allow) {
    # $Allow: 'SID=Rights' pairs.
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($pair in $Allow) {
        $sid, $rights = $pair -split '=', 2
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier($sid)), $rights, 'ContainerInherit, ObjectInherit', 'None', 'Allow')))
    }
    return $acl
}

Write-Host 'Path resolution'
Test 'known folders ignore $env:ProgramFiles / $env:ProgramData overrides' {
    $savedPf = $env:ProgramFiles; $savedPd = $env:ProgramData
    try {
        $env:ProgramFiles = Join-Path $tempRoot 'evil-pf'
        $env:ProgramData = Join-Path $tempRoot 'evil-pd'
        $pf = Get-KnownFolder ProgramFiles
        $pd = Get-KnownFolder CommonApplicationData
        Assert-True ($pf -notlike "$tempRoot*") "ProgramFiles resolved to $pf"
        Assert-True ($pd -notlike "$tempRoot*") "ProgramData resolved to $pd"
        Assert-Equal ([Environment]::GetFolderPath('ProgramFiles').TrimEnd('\')) $pf
    }
    finally { $env:ProgramFiles = $savedPf; $env:ProgramData = $savedPd }
}
Test 'known folders are local absolute paths' {
    foreach ($n in 'ProgramFiles', 'CommonApplicationData', 'LocalApplicationData') {
        $p = Get-KnownFolder $n
        Assert-True ([IO.Path]::IsPathRooted($p) -and -not $p.StartsWith('\\')) "$n -> $p"
    }
}
Test 'default publish dir is under the user''s LocalAppData' {
    Assert-True ((Get-DefaultPublishDir) -like ((Get-KnownFolder LocalApplicationData) + '\audiomixer\*'))
}

Write-Host 'Trust checks'
Test 'Program Files is trusted; ProgramData only with -AllowUserCreate' {
    Assert-Equal 0 @(Get-FolderProblems -Path (Get-KnownFolder ProgramFiles)).Count
    Assert-True (@(Get-FolderProblems -Path (Get-KnownFolder CommonApplicationData)).Count -gt 0) 'ProgramData passed the strict check'
    Assert-Equal 0 @(Get-FolderProblems -Path (Get-KnownFolder CommonApplicationData) -AllowUserCreate).Count
}
Test 'a folder owned by the current user is not trusted' {
    $d = New-TempDir 'user-owned'
    $p = @(Get-FolderProblems -Path $d)
    Assert-True (($p -join ';') -like "*owner is $me*") ($p -join ';')
    Assert-Throws { Assert-TrustedFolder $d } '*not a trusted folder*'
}
Test 'DACL check flags user write/delete/permission rights and accepts read' {
    $users = 'S-1-5-32-545'
    foreach ($bad in 'Modify', 'WriteData', 'AppendData', 'Delete', 'DeleteSubdirectoriesAndFiles', 'ChangePermissions', 'TakeOwnership', 'FullControl') {
        $acl = New-ProtectedAcl @('S-1-5-18=FullControl', "$users=$bad")
        $acl.SetOwner((New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')))
        Assert-True (@(Get-AclProblems -Acl $acl).Count -gt 0) "Users $bad not flagged"
    }
    $ok = New-ProtectedAcl @('S-1-5-18=FullControl', 'S-1-5-32-544=FullControl', "$users=ReadAndExecute")
    $ok.SetOwner((New-Object Security.Principal.SecurityIdentifier('S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')))
    Assert-Equal 0 @(Get-AclProblems -Acl $ok).Count
    $create = New-ProtectedAcl @('S-1-5-18=FullControl', "$users=CreateDirectories, CreateFiles")
    $create.SetOwner((New-Object Security.Principal.SecurityIdentifier('S-1-5-18')))
    Assert-True (@(Get-AclProblems -Acl $create).Count -gt 0) 'create not flagged in strict mode'
    Assert-Equal 0 @(Get-AclProblems -Acl $create -AllowUserCreate).Count
}
Test 'DACL check on a real folder with a crafted ACL' {
    $d = New-TempDir 'crafted'
    (New-Object IO.DirectoryInfo $d).SetAccessControl((New-ProtectedAcl @('S-1-5-18=FullControl', "$me=FullControl", 'S-1-5-32-545=Write')))
    $p = @(Get-FolderProblems -Path $d)
    Assert-True (($p -join ';') -like '*S-1-5-32-545 may*') ($p -join ';')
    Assert-True (($p -join ';') -like "*$me may*") ($p -join ';')
}
Test 'a junction on the path is detected' {
    $target = New-TempDir 'jtarget'
    [void][IO.Directory]::CreateDirectory((Join-Path $target 'inner'))
    $link = Join-Path $tempRoot 'jlink'
    cmd.exe /c mklink /J "$link" "$target" | Out-Null
    Assert-True ([IO.Directory]::Exists($link)) 'mklink /J failed'
    Assert-Equal $link (Get-ReparsePointOnPath (Join-Path $link 'inner'))
    Assert-True ((@(Get-FolderProblems -Path (Join-Path $link 'inner')) -join ';') -like '*reparse point*')
    Assert-Equal $null (Get-ReparsePointOnPath $target)
    [IO.Directory]::Delete($link)
}
Test 'New-TrustedFolder refuses an existing untrusted folder and leaves it intact' {
    $d = New-TempDir 'planted'
    Set-Content -LiteralPath (Join-Path $d 'keep.txt') -Value 'user data'
    Assert-Throws { New-TrustedFolder $d } '*already exists and is not trusted*'
    Assert-True ([IO.File]::Exists((Join-Path $d 'keep.txt'))) 'the folder was modified'
}
Test 'New-TrustedFolder re-verifies after creating (an unelevated create is user-owned, so it fails closed)' {
    $d = Join-Path $tempRoot 'fresh'
    Assert-Throws { New-TrustedFolder $d } '*not trusted after creating it*'
}
Test 'Remove-TrustedTree refuses an untrusted folder' {
    $d = New-TempDir 'no-delete'
    Assert-Throws { Remove-TrustedTree $d } '*not a trusted folder*'
    Assert-True ([IO.Directory]::Exists($d))
}
Test 'protected DACL grants SYSTEM and Administrators only (plus optional Users read)' {
    Assert-Equal 'D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)' (New-ProtectedDirectorySecurity).GetSecurityDescriptorSddlForm('Access')
    Assert-Equal 'D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)' (New-ProtectedDirectorySecurity -UsersRead).GetSecurityDescriptorSddlForm('Access')
}

Write-Host 'Manifest'
$pub = New-TempDir 'publish'
[void][IO.Directory]::CreateDirectory((Join-Path $pub 'runtimes\win\lib'))
Set-Content -LiteralPath (Join-Path $pub 'AudioMixer.Helper.exe') -Value 'exe' -Encoding Ascii
Set-Content -LiteralPath (Join-Path $pub 'AudioMixer.Helper.dll') -Value 'dll' -Encoding Ascii
Set-Content -LiteralPath (Join-Path $pub 'runtimes\win\lib\x.dll') -Value 'x' -Encoding Ascii
$now = [datetime]::UtcNow
$session = Get-CurrentSessionId
$hash = New-PublishManifest -Dir $pub -UserSid $me -SessionId $session -NowUtc $now

Test 'manifest round-trips with the printed hash' {
    $m = Read-PublishManifest -Dir $pub -ExpectedSha256 $hash
    Assert-Equal 3 @($m.files).Count
    Assert-Equal $me $m.userSid
    Assert-Equal 0 @(Test-PublishManifest -Manifest $m -SessionId $session -NowUtc $now -BootUtc $now.AddHours(-1)).Count
}
Test 'a changed manifest does not match the printed hash' {
    Assert-Throws { Read-PublishManifest -Dir $pub -ExpectedSha256 ('0' * 64) } '*not the*publish-helper.ps1 printed*'
}
Test 'manifest from another session, too old, before boot or with unsafe paths is refused' {
    $m = Read-PublishManifest -Dir $pub -ExpectedSha256 $hash
    Assert-True (@(Test-PublishManifest -Manifest $m -SessionId ($session + 1) -NowUtc $now -BootUtc $now.AddHours(-1)).Count -gt 0) 'session'
    Assert-True (@(Test-PublishManifest -Manifest $m -SessionId $session -NowUtc $now.AddMinutes(61) -BootUtc $now.AddHours(-1)).Count -gt 0) 'age'
    Assert-True (@(Test-PublishManifest -Manifest $m -SessionId $session -NowUtc $now -BootUtc $now.AddMinutes(1)).Count -gt 0) 'boot'
    Assert-True (@(Test-PublishManifest -Manifest $m -SessionId $session -NowUtc $now.AddMinutes(-10) -BootUtc $now.AddHours(-1)).Count -gt 0) 'future'
    $bad = $m | ConvertTo-Json -Depth 5 | ConvertFrom-Json
    $bad.files[0].path = '..\..\Windows\System32\evil.dll'
    Assert-True (@(Test-PublishManifest -Manifest $bad -SessionId $session -NowUtc $now -BootUtc $now.AddHours(-1)) -join ';' -like '*not a plain relative path*') 'traversal'
}
Test 'safe relative paths' {
    foreach ($ok in 'a.dll', 'runtimes\win\lib\x.dll') { Assert-True (Test-SafeRelativePath $ok) $ok }
    foreach ($bad in '', '..\x', 'a\..\..\x', '.\x', 'C:\x', '\x', '\\server\share\x', 'a:stream', 'a*b') { Assert-True (-not (Test-SafeRelativePath $bad)) $bad }
}
Test 'allowed user: same SID required unless confirmed explicitly' {
    $other = 'S-1-5-21-1111111111-2222222222-3333333333-1002'
    Assert-Equal $me (Resolve-AllowedUserSid -ManifestSid $me -ElevatedSid $me)
    Assert-Throws { Resolve-AllowedUserSid -ManifestSid $me -ElevatedSid $other } '*-AllowedUserSid*'
    Assert-Equal $me (Resolve-AllowedUserSid -ManifestSid $me -ElevatedSid $other -Explicit $me)
    Assert-Throws { Resolve-AllowedUserSid -ManifestSid $me -ElevatedSid $other -Explicit $other } '*does not match*'
    Assert-Throws { Resolve-AllowedUserSid -ManifestSid 'S-1-1-0' -ElevatedSid 'S-1-1-0' } '*not a user account SID*'
}
Test 'verified copy: exact files, every hash checked' {
    $m = Read-PublishManifest -Dir $pub -ExpectedSha256 $hash
    $dest = New-TempDir 'stage-ok'
    Copy-VerifiedFiles -SourceDir $pub -Manifest $m -DestDir $dest
    Assert-True ([IO.File]::Exists((Join-Path $dest 'runtimes\win\lib\x.dll')))
    Assert-True (-not [IO.File]::Exists((Join-Path $dest 'manifest.json'))) 'manifest copied'
}
Test 'verified copy: a file changed after publishing is refused' {
    $m = Read-PublishManifest -Dir $pub -ExpectedSha256 $hash
    $src = New-TempDir 'publish-tampered'
    Copy-Item -Path (Join-Path $pub '*') -Destination $src -Recurse
    Set-Content -LiteralPath (Join-Path $src 'AudioMixer.Helper.dll') -Value 'evil' -Encoding Ascii
    Assert-Throws { Copy-VerifiedFiles -SourceDir $src -Manifest $m -DestDir (New-TempDir 'stage-bad') } '*SHA-256 of AudioMixer.Helper.dll*'
}
Test 'verified copy: traversal and junctions are refused' {
    $m = (Read-PublishManifest -Dir $pub -ExpectedSha256 $hash) | ConvertTo-Json -Depth 5 | ConvertFrom-Json
    $m.files[0].path = '..\outside.dll'
    Assert-Throws { Copy-VerifiedFiles -SourceDir $pub -Manifest $m -DestDir (New-TempDir 'stage-trav') } '*not a plain relative path*'
    $m2 = Read-PublishManifest -Dir $pub -ExpectedSha256 $hash
    $link = Join-Path $tempRoot 'publish-link'
    cmd.exe /c mklink /J "$link" "$pub" | Out-Null
    Assert-Throws { Copy-VerifiedFiles -SourceDir $link -Manifest $m2 -DestDir (New-TempDir 'stage-link') } '*reparse point*'
    [IO.Directory]::Delete($link)
}

Write-Host 'Uninstall verification'
$id1 = '{0.0.0.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}'
$id2 = '{0.0.1.00000000}.{a06c3ef7-4ae5-43b0-8c98-ba45773aa9ef}'
Test 'restore is verified only when every endpoint has its original name' {
    $snap = @{ $id1 = 'Line 1'; $id2 = 'Line 1' }
    $good = { param($id) [pscustomobject]@{ found = $true; name = 'Line 1' } }
    Assert-Equal 0 @(Test-RestoreVerified -Snapshot $snap -ReadName $good).Count
    $oneLeft = { param($id) if ($id -eq $id2) { [pscustomobject]@{ found = $true; name = 'Game' } } else { [pscustomobject]@{ found = $true; name = 'Line 1' } } }
    Assert-Equal 1 @(Test-RestoreVerified -Snapshot $snap -ReadName $oneLeft).Count
    $unreadable = { param($id) $null }
    Assert-Equal 2 @(Test-RestoreVerified -Snapshot $snap -ReadName $unreadable).Count
    $gone = { param($id) [pscustomobject]@{ found = $false; name = $null } }
    Assert-Equal 0 @(Test-RestoreVerified -Snapshot $snap -ReadName $gone).Count
    $caseOnly = { param($id) [pscustomobject]@{ found = $true; name = 'line 1' } }
    Assert-Equal 2 @(Test-RestoreVerified -Snapshot $snap -ReadName $caseOnly).Count
}
Test 'originals snapshot is read from originals.json' {
    $f = Join-Path (New-TempDir 'state') 'originals.json'
    [IO.File]::WriteAllText($f, "{`"$id1`":{`"name`":`"Line 1`",`"isRender`":true,`"savedUtc`":`"2026-01-01T00:00:00Z`"}}")
    $s = Read-OriginalsSnapshot $f
    Assert-Equal 'Line 1' $s[$id1]
    Assert-Equal 0 (Read-OriginalsSnapshot (Join-Path $tempRoot 'missing.json')).Count
}

Write-Host 'Service registration (sc.exe and New-Service are mocked; nothing is registered)'
$svcExe = 'C:\Program Files\audiomixer\helper\AudioMixer.Helper.exe'
$scPath = Join-Path ([Environment]::SystemDirectory) 'sc.exe'
$script:calls = New-Object Collections.ArrayList
$script:scExit = 0
$script:fakeService = $null
$script:fakeCim = $null
# Global functions shadow the cmdlets for the module's code too (functions are found before cmdlets).
function global:Start-Process {
    [CmdletBinding()] param($FilePath, $ArgumentList, [switch]$Wait, [switch]$PassThru, [switch]$NoNewWindow)
    [void]$script:calls.Add([pscustomobject]@{ Cmd = 'Start-Process'; FilePath = $FilePath; ArgumentList = $ArgumentList; Wait = [bool]$Wait; PassThru = [bool]$PassThru })
    [pscustomobject]@{ ExitCode = $script:scExit }
}
function global:New-Service {
    [CmdletBinding()] param($Name, $BinaryPathName, $DisplayName, $Description, $StartupType, $Credential)
    [void]$script:calls.Add([pscustomobject]@{ Cmd = 'New-Service'; Bound = $PSBoundParameters })
}
function global:Get-Service { [CmdletBinding()] param($Name) $script:fakeService }
function global:Get-CimInstance { [CmdletBinding()] param($ClassName, $Filter) $script:fakeCim }
function Reset-Mocks { $script:calls.Clear(); $script:scExit = 0; $script:fakeService = $null; $script:fakeCim = $null }
$desc = 'Renames Virtual Audio Cable line endpoints for audiomixer (local named pipe, one user account only).'
try {
    Test 'native argument quoting (C runtime rules)' {
        Assert-Equal 'auto' (ConvertTo-NativeArgument 'auto')
        Assert-Equal 'binPath=' (ConvertTo-NativeArgument 'binPath=')
        Assert-Equal '""' (ConvertTo-NativeArgument '')
        Assert-Equal '"a b"' (ConvertTo-NativeArgument 'a b')
        Assert-Equal '"\"C:\Program Files\x.exe\""' (ConvertTo-NativeArgument '"C:\Program Files\x.exe"')
        Assert-Equal '"C:\a b\\"' (ConvertTo-NativeArgument 'C:\a b\')
        Assert-Equal '"a\\\"b"' (ConvertTo-NativeArgument 'a\"b')
    }
    Test 'a new service is created with New-Service: quoted image path, automatic, LocalSystem (no credential)' {
        Reset-Mocks
        Register-HelperService -Name 'AudioMixerHelper' -Exe $svcExe -DisplayName 'audiomixer device-rename helper' -Description $desc
        Assert-Equal 1 $script:calls.Count
        $b = $script:calls[0].Bound
        Assert-Equal 'New-Service' $script:calls[0].Cmd
        Assert-Equal 'AudioMixerHelper' $b['Name']
        Assert-True ($b['BinaryPathName'] -ceq ('"' + $svcExe + '"')) "BinaryPathName was [$($b['BinaryPathName'])]"
        Assert-Equal 'Automatic' $b['StartupType']
        Assert-Equal 'audiomixer device-rename helper' $b['DisplayName']
        Assert-Equal $desc $b['Description']
        Assert-True (-not $b.ContainsKey('Credential')) 'a credential was passed (the service must run as LocalSystem)'
    }
    Test 'an existing service (update or re-run) is reconfigured with sc.exe config, binPath quoted as one token' {
        Reset-Mocks
        $script:fakeService = [pscustomobject]@{ Name = 'AudioMixerHelper'; Status = 'Stopped' }
        Register-HelperService -Name 'AudioMixerHelper' -Exe $svcExe -DisplayName 'audiomixer device-rename helper' -Description $desc
        Assert-Equal 2 $script:calls.Count
        foreach ($c in $script:calls) {
            Assert-Equal 'Start-Process' $c.Cmd
            Assert-Equal $scPath $c.FilePath
            Assert-True ($c.ArgumentList -is [string]) 'ArgumentList must be one pre-quoted string'
            Assert-True ($c.Wait -and $c.PassThru) 'must wait and read the exit code'
        }
        Assert-Equal ('config AudioMixerHelper binPath= "\"' + $svcExe + '\"" start= auto obj= LocalSystem DisplayName= "audiomixer device-rename helper"') $script:calls[0].ArgumentList
        Assert-Equal ('description AudioMixerHelper "' + $desc + '"') $script:calls[1].ArgumentList
    }
    Test 'sc.exe config failure stops the install' {
        Reset-Mocks
        $script:fakeService = [pscustomobject]@{ Name = 'AudioMixerHelper' }
        $script:scExit = 1639
        Assert-Throws { Register-HelperService -Name 'AudioMixerHelper' -Exe $svcExe -DisplayName 'd' -Description 'd' } '*sc.exe config*1639*'
    }
    Test 'recovery: every sc.exe option and value is its own token, none with quotes' {
        Reset-Mocks
        Set-HelperServiceRecovery -Name 'AudioMixerHelper'
        Assert-Equal 'failure AudioMixerHelper reset= 86400 actions= restart/5000/restart/5000/restart/60000' $script:calls[0].ArgumentList
        $script:scExit = 5
        Assert-Throws { Set-HelperServiceRecovery -Name 'AudioMixerHelper' } '*sc.exe failure*(5)*'
    }
    Test 'registration check fails closed unless the image path is exactly the quoted path, as LocalSystem' {
        Reset-Mocks
        $script:fakeCim = [pscustomobject]@{ PathName = '"' + $svcExe + '"'; StartName = 'LocalSystem' }
        Assert-HelperServiceRegistration -Name 'AudioMixerHelper' -Exe $svcExe
        $script:fakeCim = [pscustomobject]@{ PathName = $svcExe; StartName = 'LocalSystem' }
        Assert-Throws { Assert-HelperServiceRegistration -Name 'AudioMixerHelper' -Exe $svcExe } '*image path*Not starting it*'
        $script:fakeCim = [pscustomobject]@{ PathName = '"C:\Program"'; StartName = 'LocalSystem' }
        Assert-Throws { Assert-HelperServiceRegistration -Name 'AudioMixerHelper' -Exe $svcExe } '*image path*'
        $script:fakeCim = [pscustomobject]@{ PathName = '"' + $svcExe + '"'; StartName = '.\someone' }
        Assert-Throws { Assert-HelperServiceRegistration -Name 'AudioMixerHelper' -Exe $svcExe } '*expected LocalSystem*'
        $script:fakeCim = $null
        Assert-Throws { Assert-HelperServiceRegistration -Name 'AudioMixerHelper' -Exe $svcExe } '*not registered*'
    }
    Test 'install/uninstall scripts never call sc.exe directly (only through Invoke-Sc)' {
        foreach ($name in 'install-helper.ps1', 'uninstall-helper.ps1') {
            $direct = @(Get-Content -LiteralPath (Join-Path $scripts $name) | Where-Object { $_ -notmatch '^\s*#' -and $_ -match '(^|[\s;&(|])sc(\.exe)?\s' })
            Assert-Equal 0 $direct.Count
        }
    }
}
finally {
    foreach ($f in 'Start-Process', 'New-Service', 'Get-Service', 'Get-CimInstance') { Remove-Item -LiteralPath "Function:\global:$f" -ErrorAction SilentlyContinue }
}
Test 'the sc.exe command line splits into exactly the intended tokens (real argv parser)' {
    # A tiny console exe that prints each argv element on its own line, parsed by the same C runtime rules sc.exe uses.
    $echoExe = Join-Path $tempRoot 'argv-echo.exe'
    try {
        Add-Type -OutputType ConsoleApplication -OutputAssembly $echoExe -TypeDefinition 'public static class P { public static void Main(string[] a) { foreach (var s in a) System.Console.WriteLine("[" + s + "]"); } }'
    }
    catch { Write-Host "        (skipped: cannot compile a console exe here: $($_.Exception.Message))"; return }
    $tokens = @('config', 'AudioMixerHelper', 'binPath=', ('"' + $svcExe + '"'), 'start=', 'auto', 'obj=', 'LocalSystem', 'DisplayName=', 'audiomixer device-rename helper')
    $out = Join-Path $tempRoot 'argv-echo.txt'
    $p = Microsoft.PowerShell.Management\Start-Process -FilePath $echoExe -ArgumentList (Join-NativeArguments $tokens) -Wait -PassThru -NoNewWindow -RedirectStandardOutput $out
    Assert-Equal 0 $p.ExitCode
    $got = @(Get-Content -LiteralPath $out)
    Assert-Equal $tokens.Count $got.Count
    for ($i = 0; $i -lt $tokens.Count; $i++) { Assert-True ($got[$i] -ceq "[$($tokens[$i])]") "token $i is $($got[$i]), expected [$($tokens[$i])]" }
}
Test 'leftover staging/old folders that are not trusted are left in place' {
    $app = New-TempDir 'app-root'
    $left = New-TempDir 'app-root\helper.staging-0123'
    $other = New-TempDir 'app-root\unrelated'
    Remove-StaleInstallFolders $app 3>$null
    Assert-True ([IO.Directory]::Exists($left)) 'an untrusted leftover was deleted'
    Assert-True ([IO.Directory]::Exists($other))
}

Write-Host 'Entry points (unelevated)'
Test 'install-helper.ps1 refuses to run unelevated, before doing anything' {
    if (Test-IsElevated) { Write-Host '        (skipped: this shell is elevated)'; return }
    Assert-Throws { & (Join-Path $scripts 'install-helper.ps1') -ManifestSha256 ('0' * 64) } '*elevated PowerShell*'
}
Test 'uninstall-helper.ps1 refuses to run unelevated' {
    if (Test-IsElevated) { Write-Host '        (skipped: this shell is elevated)'; return }
    Assert-Throws { & (Join-Path $scripts 'uninstall-helper.ps1') } '*elevated PowerShell*'
}
Test 'Clear-DotnetEnvironment removes runtime redirection variables' {
    $env:DOTNET_ROOT = 'C:\x'; $env:DOTNET_STARTUP_HOOKS = 'C:\x\hook.dll'; $env:COMPlus_EnableDiagnostics = '1'; $env:CORECLR_ENABLE_PROFILING = '1'
    Clear-DotnetEnvironment
    foreach ($n in 'DOTNET_ROOT', 'DOTNET_STARTUP_HOOKS', 'COMPlus_EnableDiagnostics', 'CORECLR_ENABLE_PROFILING') {
        Assert-True (-not (Test-Path "Env:$n")) "$n still set"
    }
}

Write-Host 'Install ping verdict'
Test 'ping ok for the served account is a pass' {
    Assert-True (Get-PingVerdict -ExitCode 0 -AllowedSid $me -CallerSid $me).Ok
}
Test 'forbidden for the served account is a failure that names the identity check (regression 2026-10-12)' {
    $v = Get-PingVerdict -ExitCode 5 -AllowedSid $me -CallerSid $me
    Assert-True (-not $v.Ok)
    Assert-True ($v.Message -like '*identity check*') $v.Message
}
Test 'forbidden for another installing account is expected' {
    Assert-True (Get-PingVerdict -ExitCode 5 -AllowedSid 'S-1-5-21-1-2-3-1001' -CallerSid $me).Ok
}
Test 'unreachable, untrusted and other errors fail with distinct messages' {
    $m = foreach ($code in 3, 4, 1) { $v = Get-PingVerdict -ExitCode $code -AllowedSid $me -CallerSid $me; Assert-True (-not $v.Ok); $v.Message }
    Assert-Equal 3 @($m | Select-Object -Unique).Count
}
# Cleanup: we own everything under $tempRoot; reset DACLs we changed, then delete.
Get-ChildItem -LiteralPath $tempRoot -Directory -Force | ForEach-Object {
    if (($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { [IO.Directory]::Delete($_.FullName); return }
    try { $_.SetAccessControl((New-ProtectedAcl @("$me=FullControl"))) } catch { }
}
Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ''
Write-Host "$script:passed passed, $script:failed failed"
exit $script:failed
