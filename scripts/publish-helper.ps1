# Step 1 of 2 of installing the audiomixer device-rename helper: build it as YOU, not as administrator.
#
# Run from a normal (NOT elevated) Windows PowerShell 5.1, in the repo folder:
#   powershell -ExecutionPolicy Bypass -File scripts\publish-helper.ps1
#
# What it does:
#   1. Refuses to run elevated: building runs code from the repository (MSBuild targets, NuGet packages), and that must
#      never run as administrator.
#   2. dotnet publish src\AudioMixer.Helper (Release, framework-dependent .NET 8, win-x64) to
#      %LOCALAPPDATA%\audiomixer\helper-publish (or -OutDir).
#   3. Writes manifest.json there: every file with its size and SHA-256, your account SID, your Windows session id and the time.
#   4. Prints the manifest's SHA-256 and the exact elevated command for step 2 (scripts\install-helper.ps1), which only
#      copies and verifies these files. Run step 2 within 60 minutes, in the same Windows session, without restarting.
[CmdletBinding()]
param(
    [string]$OutDir
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'HelperInstall.psm1') -Force

if (Test-IsElevated) {
    throw 'Run publish-helper.ps1 from a normal (not elevated) PowerShell. Building runs code from the repository, which must never run as administrator. Step 2, install-helper.ps1, is the only elevated step.'
}

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\AudioMixer.Helper\AudioMixer.Helper.csproj'
if (-not (Test-Path -LiteralPath $project)) { throw "Helper project not found: $project" }
if (-not $OutDir) { $OutDir = Get-DefaultPublishDir }
$OutDir = [IO.Path]::GetFullPath($OutDir)

if ([IO.Directory]::Exists($OutDir)) {
    $existing = @(Get-ChildItem -LiteralPath $OutDir -Force)
    if ($existing.Count -gt 0 -and -not (Test-Path -LiteralPath (Join-Path $OutDir 'manifest.json'))) {
        throw "$OutDir is not empty and is not a previous publish output (no manifest.json). Choose another -OutDir."
    }
    Remove-Item -LiteralPath $OutDir -Recurse -Force
}

Write-Host "Publishing the helper to $OutDir ..."
dotnet publish $project -c Release -r win-x64 --self-contained false -o $OutDir --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
if (-not (Test-Path -LiteralPath (Join-Path $OutDir 'AudioMixer.Helper.exe'))) { throw "Publish output has no AudioMixer.Helper.exe in $OutDir." }

$hash = New-PublishManifest -Dir $OutDir -UserSid (Get-CurrentUserSid) -SessionId (Get-CurrentSessionId)
$defaultDir = [IO.Path]::GetFullPath((Get-DefaultPublishDir))
$dirArg = if ($OutDir -ieq $defaultDir) { '' } else { " -PublishDir `"$OutDir`"" }

Write-Host ''
Write-Host "Published. Manifest SHA-256: $hash"
Write-Host 'Step 2: open an ELEVATED PowerShell (Run as administrator) in this folder and run, within 60 minutes:'
Write-Host ''
Write-Host "  powershell -ExecutionPolicy Bypass -File scripts\install-helper.ps1 -ManifestSha256 $hash$dirArg"
Write-Host ''
Write-Host 'The elevated step copies these files into a folder only administrators can write, checks every SHA-256 against'
Write-Host 'the manifest, and installs the service for your account only. It does not build or run dotnet.'
