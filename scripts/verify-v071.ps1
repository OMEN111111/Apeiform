param(
    [switch]$RunSynthetic
)

$ErrorActionPreference = 'Stop'
if (-not $RunSynthetic) {
    Write-Host 'Refusing to run v0.7.1 synthetic verification without explicit confirmation.'
    Write-Host 'Run: pwsh -File scripts/verify-v071.ps1 -RunSynthetic'
    exit 2
}

$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
try {
    dotnet build Apeiform.slnx -c Release -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }

    foreach ($file in Get-ChildItem -LiteralPath 'src/Apeiform.Desktop/Web' -Filter '*.mjs' -File) {
        node --check $file.FullName
        if ($LASTEXITCODE -ne 0) { throw "node --check failed: $($file.Name)" }
    }
    foreach ($script in @('scripts/verify-v071.mjs', 'scripts/verify-v070.mjs', 'scripts/verify-v069.mjs')) {
        node $script
        if ($LASTEXITCODE -ne 0) { throw "$script failed." }
    }

    dotnet run --project scripts/verify-v071-legacy/VerifyV071Legacy.csproj -c Release --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'Legacy simulation-data compatibility verification failed.' }

    $contracts = (Resolve-Path 'src/Apeiform.Contracts/bin/Release/net10.0/Apeiform.Contracts.dll').Path
    $storage = (Resolve-Path 'src/Apeiform.Storage/bin/Release/net10.0/Apeiform.Storage.dll').Path
    $backend = (Resolve-Path 'src/Apeiform.Backend/bin/Release/net10.0/Apeiform.Backend.dll').Path
    [System.Reflection.Assembly]::LoadFrom($contracts) | Out-Null
    [System.Reflection.Assembly]::LoadFrom($storage) | Out-Null
    [System.Reflection.Assembly]::LoadFrom($backend) | Out-Null

    $tools = [Apeiform.Backend.Mcp.McpToolCatalog]::All
    if (@($tools).Count -ne 18) { throw "Expected 18 MCP tools, found $(@($tools).Count)." }
    $createSchema = ($tools | Where-Object { $_.Name -eq 'apeiform_create_nodes' }).InputSchema.GetRawText()
    if ($createSchema -match '"scenario"|"local-simulation"|"sim-standard"|"sim-fast"') {
        throw 'MCP create_nodes schema still exposes simulation fields or models.'
    }
    $updateSchema = ($tools | Where-Object { $_.Name -eq 'apeiform_update_node' }).InputSchema.GetRawText()
    if ($updateSchema -match '"scenario"|"local-simulation"|"sim-standard"|"sim-fast"') {
        throw 'MCP update_node schema still exposes simulation fields or models.'
    }

    $version = [Apeiform.Contracts.AgentTaskData].Assembly.GetName().Version?.ToString(3)
    if ($version -ne '0.7.1') { throw "Version metadata mismatch: $version" }
    $props = Get-Content -LiteralPath 'Directory.Build.props' -Raw
    if ($props -notmatch '<Version>0\.7\.1</Version>') { throw 'Directory.Build.props is not 0.7.1.' }

    Write-Output 'verify-v071.ps1: build, syntax, v0.7.1 assertions, legacy compatibility, MCP schema, and version checks passed.'
}
finally {
    Pop-Location
}
