param(
    [switch]$RunBlenderSynthetic
)

$ErrorActionPreference = 'Stop'
if (-not $RunBlenderSynthetic) {
    Write-Host 'Refusing to run v0.7.0 Blender synthetic verification without explicit confirmation.'
    Write-Host 'Run: pwsh -File scripts/verify-v070-blender.ps1 -RunBlenderSynthetic'
    exit 2
}

$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
try {
    dotnet run --project scripts/verify-v070-blender/VerifyV070Blender.csproj -c Release -- --confirm-synthetic-blender
    exit $LASTEXITCODE
}
finally {
    Pop-Location
}
