# Regenerates the committed API contract files from the code:
#   api/openapi.json, api/events.schema.json  (via the SpecDriftTests in update mode)
#   clients/ts/src/schema.d.ts                (via openapi-typescript; skipped if npm is missing)
# Builds into a temp folder so a running audiomixer (locked DLLs in bin/) does not break the build.
# Windows PowerShell 5.1 compatible.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path ([IO.Path]::GetTempPath()) 'audiomixer-regen'

$env:AUDIOMIXER_UPDATE_SPEC = '1'
try {
    dotnet test (Join-Path $root 'tests\AudioMixer.Tests') --artifacts-path $artifacts --filter 'FullyQualifiedName~SpecDriftTests' --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Spec generation failed.' }
}
finally {
    Remove-Item Env:AUDIOMIXER_UPDATE_SPEC -ErrorAction SilentlyContinue
}

if (Get-Command npm -ErrorAction SilentlyContinue) {
    Push-Location (Join-Path $root 'clients\ts')
    try {
        if (-not (Test-Path node_modules)) { npm ci --no-audit --no-fund; if ($LASTEXITCODE -ne 0) { throw 'npm ci failed.' } }
        npm run check
        if ($LASTEXITCODE -ne 0) { throw 'TypeScript client generation/typecheck failed.' }
    }
    finally { Pop-Location }
}
else {
    Write-Warning 'npm not found: clients/ts/src/schema.d.ts was not regenerated.'
}
Write-Host 'Contract files regenerated. Review with: git diff -- api clients'
