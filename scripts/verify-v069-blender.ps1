param(
    [switch]$RunBlenderSynthetic
)

$ErrorActionPreference = 'Stop'
if (-not $RunBlenderSynthetic) {
    Write-Host 'Refusing to run Blender synthetic verification without explicit confirmation.'
    Write-Host 'Run: pwsh -File scripts/verify-v069-blender.ps1 -RunBlenderSynthetic'
    exit 2
}

$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
try {
    dotnet run --project scripts/verify-v069-blender/VerifyBlender.csproj -c Release -- --confirm-synthetic-blender
    exit $LASTEXITCODE
}
finally {
    Pop-Location
}
