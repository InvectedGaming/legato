<#
.SYNOPSIS
  Runs the black-box /api/v1 conformance suite (conformance/) against an implementation.

.DESCRIPTION
  The suite starts the implementation itself, once per test file, as a subprocess on a free port with
    --port N --no-audio --fake-routing --no-browser --settings <fresh temp file> --token <random>
    --fixture-devices --no-rename-helper --sonar-db <fixture database>
  waits for GET /api/v1/health, runs the tests over HTTP and WebSocket, and stops only the processes it started.
  No real audio device, Windows routing or device name is touched. See conformance/README.md.

.PARAMETER Impl
  dotnet: build src/AudioMixer.App (into -ArtifactsPath, so a running mixer's locked bin folder does not matter) and test it.
  exe:    test the executable given with -Exe (for example the Rust engine). 'rust' is an alias.

.PARAMETER Exe
  Path of the implementation's executable (with -Impl exe/rust).

.PARAMETER ImplArgs
  Extra leading arguments for the executable (before the harness flags).

.PARAMETER ArtifactsPath
  dotnet build output folder. Default: $env:TEMP\am-conf-build.

.PARAMETER Filter
  Only run test files whose path contains this text (passed to vitest), e.g. -Filter eq.

.PARAMETER RealDevices
  Also run the real-enumeration smoke group (tests/real-devices.test.ts): one instance WITHOUT --fixture-devices that reads
  this machine's Windows devices and sessions (still --no-audio --fake-routing --no-rename-helper, read-only). Expects
  Virtual Audio Cable lines 1-6. Combine with -Filter real-devices to run only that group.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\conformance.ps1 -Impl dotnet
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\conformance.ps1 -Impl rust -Exe target\release\audiomixer.exe
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\conformance.ps1 -Impl rust -Exe rust\target\release\legato.exe -RealDevices -Filter real-devices
#>
param(
    [ValidateSet("dotnet", "exe", "rust")]
    [string]$Impl = "dotnet",
    [string]$Exe,
    [string[]]$ImplArgs = @(),
    [string]$ArtifactsPath = (Join-Path $env:TEMP "am-conf-build"),
    [string]$Filter,
    [switch]$SkipInstall,
    [switch]$RealDevices
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$suite = Join-Path $repo "conformance"

switch ($Impl) {
    "dotnet" {
        Write-Host "Building src/AudioMixer.App into $ArtifactsPath ..."
        & dotnet build (Join-Path $repo "src\AudioMixer.App") --artifacts-path $ArtifactsPath -v quiet -nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }
        $Exe = Join-Path $ArtifactsPath "bin\AudioMixer.App\debug\AudioMixer.App.exe"
    }
    default {
        if (-not $Exe) { throw "-Exe <path> is required with -Impl $Impl" }
    }
}
$Exe = (Resolve-Path $Exe).Path
if (-not (Test-Path $Exe)) { throw "Implementation not found: $Exe" }

if (-not $SkipInstall -and -not (Test-Path (Join-Path $suite "node_modules"))) {
    Push-Location $suite
    try {
        & npm ci --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) { throw "npm ci failed" }
    } finally { Pop-Location }
}

# The launch command as a JSON array: the suite appends the harness flags.
$env:AM_IMPL_CMD = ConvertTo-Json -Compress -InputObject (@($Exe) + $ImplArgs)
Remove-Item Env:AM_BASE_URL -ErrorAction SilentlyContinue
Remove-Item Env:AM_TOKEN -ErrorAction SilentlyContinue
Write-Host "Implementation: $env:AM_IMPL_CMD"

Push-Location $suite
try {
    $vitestArgs = @("vitest", "run")
    if ($Filter) { $vitestArgs += $Filter; $env:AM_CHECK_COVERAGE = "0" } else { $env:AM_CHECK_COVERAGE = "1" }
    if ($RealDevices) { $env:AM_REAL_DEVICES = "1" } else { Remove-Item Env:AM_REAL_DEVICES -ErrorAction SilentlyContinue }
    & npx @vitestArgs
    $code = $LASTEXITCODE
} finally {
    Pop-Location
    Remove-Item Env:AM_IMPL_CMD -ErrorAction SilentlyContinue
    Remove-Item Env:AM_CHECK_COVERAGE -ErrorAction SilentlyContinue
    Remove-Item Env:AM_REAL_DEVICES -ErrorAction SilentlyContinue
}
exit $code
