param(
    [switch]$RunSynthetic
)

$ErrorActionPreference = 'Stop'
if (-not $RunSynthetic) {
    Write-Host 'Refusing to run v0.7.0 synthetic verification without explicit confirmation.'
    Write-Host 'Run: pwsh -File scripts/verify-v070.ps1 -RunSynthetic'
    exit 2
}

$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
try {
    dotnet build Apeiform.slnx -c Release --no-restore -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }

    $webFiles = Get-ChildItem -LiteralPath 'src/Apeiform.Desktop/Web' -Filter '*.mjs' -File
    foreach ($file in $webFiles) {
        node --check $file.FullName
        if ($LASTEXITCODE -ne 0) { throw "node --check failed: $($file.Name)" }
    }

    node scripts/verify-v070.mjs
    if ($LASTEXITCODE -ne 0) { throw 'verify-v070.mjs failed.' }
    node scripts/verify-v069.mjs
    if ($LASTEXITCODE -ne 0) { throw 'verify-v069.mjs regression failed.' }

    $contracts = Resolve-Path 'src/Apeiform.Contracts/bin/Release/net10.0/Apeiform.Contracts.dll'
    $storage = Resolve-Path 'src/Apeiform.Storage/bin/Release/net10.0/Apeiform.Storage.dll'
    $backend = Resolve-Path 'src/Apeiform.Backend/bin/Release/net10.0/Apeiform.Backend.dll'
    [System.Reflection.Assembly]::LoadFrom($contracts) | Out-Null
    [System.Reflection.Assembly]::LoadFrom($storage) | Out-Null
    [System.Reflection.Assembly]::LoadFrom($backend) | Out-Null

    $tools = [Apeiform.Backend.Mcp.McpToolCatalog]::All
    $names = @($tools | ForEach-Object { $_.Name })
    if ($names.Count -ne 18) { throw "Expected 18 MCP tools, found $($names.Count)." }
    foreach ($required in @(
        'apeiform_blender_model_item',
        'apeiform_blender_model_items',
        'apeiform_blender_assemble_models',
        'apeiform_blender_apply_materials',
        'apeiform_blender_acceptance_export'
    )) {
        if ($names -notcontains $required) { throw "Required MCP tool missing: $required" }
    }
    foreach ($retired in @(
        'apeiform_list_stages_and_gates',
        'apeiform_manifest_list',
        'apeiform_manifest_get',
        'apeiform_instantiate_workflow_template',
        'apeiform_manifest_write_item'
    )) {
        if ($names -contains $retired) { throw "Retired MCP tool is still reachable: $retired" }
    }
    $version = [Apeiform.Contracts.AgentTaskData].Assembly.GetName().Version?.ToString(3)
    if ($version -ne '0.7.0') { throw "Version metadata mismatch: $version" }
    $props = Get-Content -LiteralPath 'Directory.Build.props' -Raw
    if ($props -notmatch '<Version>0\.7\.0</Version>') { throw 'Directory.Build.props is not 0.7.0.' }

    Write-Output 'verify-v070.ps1: build, syntax, JS assertions, MCP catalog, legacy regression, and version checks passed.'
}
finally {
    Pop-Location
}

pwsh -File (Join-Path $PSScriptRoot 'verify-v070-blender.ps1') -RunBlenderSynthetic
if ($LASTEXITCODE -ne 0) { throw 'verify-v070-blender.ps1 failed.' }
