# Rebuilds the web UI (ui/) into src/AudioMixer.App/wwwroot: install from the lockfile, type-check, unit-test, build.
# The built files are committed, so `dotnet run --project src/AudioMixer.App` works without running this.
# Needs Node 20.19+ (npm). Run from anywhere:  powershell -ExecutionPolicy Bypass -File scripts\build-ui.ps1
$ErrorActionPreference = 'Stop'
$ui = Join-Path $PSScriptRoot '..\ui'
Push-Location $ui
try {
    npm ci
    if ($LASTEXITCODE -ne 0) { throw 'npm ci failed' }
    npm run check
    if ($LASTEXITCODE -ne 0) { throw 'UI check failed (typecheck, tests or build)' }
}
finally {
    Pop-Location
}
