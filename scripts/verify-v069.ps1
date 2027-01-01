param(
    [switch]$RunSynthetic
)

$ErrorActionPreference = 'Stop'
if (-not $RunSynthetic) {
    Write-Host 'Refusing to run without explicit confirmation.'
    Write-Host 'Run: pwsh -File scripts/verify-v069.ps1 -RunSynthetic'
    exit 2
}

$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("apeiform-v069-verify-" + [Guid]::NewGuid().ToString('N'))

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw "ASSERTION FAILED: $Message" }
}

try {
    dotnet build Apeiform.slnx -c Release --no-restore -v:minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

    node scripts/verify-v069.mjs
    if ($LASTEXITCODE -ne 0) { throw "verify-v069.mjs failed with exit code $LASTEXITCODE" }

    $contracts = Resolve-Path 'src/Apeiform.Contracts/bin/Release/net10.0/Apeiform.Contracts.dll'
    $storage = Resolve-Path 'src/Apeiform.Storage/bin/Release/net10.0/Apeiform.Storage.dll'
    $backend = Resolve-Path 'src/Apeiform.Backend/bin/Release/net10.0/Apeiform.Backend.dll'
    [System.Reflection.Assembly]::LoadFrom($contracts) | Out-Null
    [System.Reflection.Assembly]::LoadFrom($storage) | Out-Null
    $backendAssembly = [System.Reflection.Assembly]::LoadFrom($backend)

    $tools = [Apeiform.Backend.Mcp.McpToolCatalog]::All
    $toolNames = @($tools | ForEach-Object { $_.Name })
    $retired = @(
        'apeiform_list_stages_and_gates',
        'apeiform_manifest_list',
        'apeiform_manifest_get',
        'apeiform_instantiate_workflow_template',
        'apeiform_manifest_write_item'
    )
    foreach ($name in $retired) {
        Assert-True (-not ($toolNames -contains $name)) "retired MCP tool remains reachable: $name"
    }
    foreach ($name in @('apeiform_blender_assemble_models', 'apeiform_blender_apply_materials')) {
        Assert-True ($toolNames -contains $name) "required MCP tool is missing: $name"
    }
    $createTool = $tools | Where-Object { $_.Name -eq 'apeiform_create_nodes' }
    Assert-True ($null -ne $createTool) 'apeiform_create_nodes must remain available'
    $createSchema = $createTool.InputSchema.GetRawText()
    Assert-True ($createSchema -notmatch '"stage"|"gate"|"manifest"') 'create_nodes schema still exposes legacy node kinds'

    New-Item -ItemType Directory -Path $tempRoot | Out-Null
    $providerRoot = [string](Join-Path $tempRoot 'provider-migration')
    New-Item -ItemType Directory -Path (Join-Path $providerRoot 'providers') -Force | Out-Null
    $legacyProviderJson = '[{"profile":{"id":"00000000-0000-0000-0000-000000000001","revision":"00000000-0000-0000-0000-000000000002","name":"old","kind":"json-api","category":"image","endpoint":"http://127.0.0.1:8188/","header":null,"hasCredential":false,"models":[],"api":null,"managed":null},"credential":null}]'
    [System.IO.File]::WriteAllText((Join-Path $providerRoot 'providers/accounts.json'), $legacyProviderJson)
    $providerType = $backendAssembly.GetType('Apeiform.Backend.ProviderRegistry')
    Assert-True ($null -ne $providerType) 'ProviderRegistry type was not found'
    $providerCtor = $providerType.GetConstructors([Reflection.BindingFlags]'Instance,NonPublic,Public')[0]
    $providerRegistry = $providerCtor.Invoke([object[]]@($providerRoot))
    $providerList = $providerType.GetMethod('List', [Reflection.BindingFlags]'Instance,NonPublic,Public').Invoke($providerRegistry, [object[]]@())
    Assert-True ($providerList.Count -eq 1 -and $providerList[0].Enabled -eq $true) 'legacy provider profile without enabled did not default to enabled'

    $projectDir = Join-Path $tempRoot 'legacy-project'
    $store = [Apeiform.Storage.ProjectStore]::Create($projectDir, 'v069-synthetic')
    try {
        $store.CreateCanvas('兼容画布')
        $snapshot = $store.GetSnapshot()
        $canvas = $snapshot.Canvases[0]
        $manifestId = [Guid]::NewGuid()
        $templateId = [Guid]::NewGuid()

        $manifestData = [Apeiform.Contracts.ManifestNodeData]::new($manifestId)
        $stageData = [Apeiform.Contracts.WorkflowStageData]::new(
            'asset_production', 'pending', $manifestId, 'legacy stage payload', $templateId)
        $gateData = [Apeiform.Contracts.ConfirmationGateData]::new(
            'G4', 'pending', $manifestId, 'legacy gate payload', $null, $null, $templateId)
        $agentData = [Apeiform.Contracts.AgentTaskData]::new(
            'blender_model', '2.4×0.4×3.5m', 'codex', 'gpt-6-luna', 'idle', 0, $null, $null, $null, $null, $null, 0, $null)

        $nodes = [Apeiform.Contracts.CanvasNode[]]@(
            [Apeiform.Contracts.CanvasNode]::new(
                [Guid]::NewGuid(), 'manifest', 80, 80, 320, 220, '旧清单', $null, $null, $null,
                $false, $null, $null, [NullString]::Value, $null, $null, $null, 'manifest', $manifestData, $null, $null, $null, $null),
            [Apeiform.Contracts.CanvasNode]::new(
                [Guid]::NewGuid(), 'stage', 440, 80, 260, 180, '旧阶段', $null, $null, $null,
                $false, $null, $null, [NullString]::Value, $null, $null, $null, 'asset_production', $null, $stageData, $null, $null, $null),
            [Apeiform.Contracts.CanvasNode]::new(
                [Guid]::NewGuid(), 'gate', 740, 80, 260, 200, '旧确认', $null, $null, $null,
                $false, $null, $null, [NullString]::Value, $null, $null, $null, 'gate-g4', $null, $null, $gateData, $null, $null),
            [Apeiform.Contracts.CanvasNode]::new(
                [Guid]::NewGuid(), 'agent', 1040, 80, 340, 376, 'Agent', $null, $null, $null,
                $false, $null, $null, [NullString]::Value, $null, $null, $null, $null, $null, $null, $null, $agentData, $null)
        )
        $graph = [Apeiform.Contracts.CanvasGraph]::new(
            [Apeiform.Contracts.CanvasViewport]::new(0, 0, 1),
            $nodes,
            [Guid[]]@(),
            'all',
            [Apeiform.Contracts.CanvasEdge[]]@())
        $store.SaveCanvas($canvas.CanvasId, $canvas.Revision, $canvas.Name, [Guid[]]@(), $graph)
        $manifestPath = $snapshot.ManifestPath
    }
    finally {
        $store.Dispose()
    }

    $reopened = [Apeiform.Storage.ProjectStore]::Open($manifestPath)
    try {
        $reopenedSnapshot = $reopened.GetSnapshot()
        $reopenedGraph = $reopenedSnapshot.Canvases[0].Graph
        Assert-True ($null -ne $reopenedGraph) 'reopened canvas graph is missing'
        Assert-True ($reopenedGraph.Nodes.Count -eq 4) 'legacy/agent node count changed after reopen'
        $byKind = @{}
        foreach ($node in $reopenedGraph.Nodes) { $byKind[$node.Kind] = $node }
        Assert-True ($byKind['manifest'].Manifest.ManifestId -eq $manifestId) 'manifest node data was not preserved'
        Assert-True ($byKind['stage'].Stage.Notes -eq 'legacy stage payload') 'stage node payload was not preserved'
        Assert-True ($byKind['gate'].Gate.Notes -eq 'legacy gate payload') 'gate node payload was not preserved'
        Assert-True ($byKind['agent'].Agent.TaskType -eq 'blender_model') 'agent node payload was not preserved'
    }
    finally {
        $reopened.Dispose()
    }

    Write-Output 'verify-v069.ps1: build, MCP catalog, legacy-project reopen, and Agent-node persistence passed.'
}
finally {
    Pop-Location
    if (Test-Path -LiteralPath $tempRoot) {
        $resolvedTemp = [System.IO.Path]::GetFullPath($tempRoot)
        $systemTemp = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath())
        if ($resolvedTemp.StartsWith($systemTemp, [System.StringComparison]::OrdinalIgnoreCase)) {
            Remove-Item -LiteralPath $resolvedTemp -Recurse -Force
        }
    }
}
