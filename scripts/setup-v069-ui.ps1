param(
    [switch]$Reset
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$root = [System.IO.Path]::GetFullPath((Join-Path $repo '.agent\temp\v069-ui-real'))
$allowedRoot = [System.IO.Path]::GetFullPath((Join-Path $repo '.agent\temp'))
if (-not $root.StartsWith($allowedRoot + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw 'UI verification root escaped .agent/temp.'
}
if ($Reset -and (Test-Path -LiteralPath $root)) {
    Remove-Item -LiteralPath $root -Recurse -Force
}
if (Test-Path -LiteralPath $root) {
    throw "UI verification root already exists: $root. Run with -Reset to recreate it."
}

$projectRoot = Join-Path $root 'project'
$dataRoot = Join-Path $root 'data'
New-Item -ItemType Directory -Path $projectRoot, $dataRoot, (Join-Path $dataRoot 'providers') -Force | Out-Null

$contracts = Resolve-Path (Join-Path $repo 'src\Apeiform.Contracts\bin\Release\net10.0\Apeiform.Contracts.dll')
$storage = Resolve-Path (Join-Path $repo 'src\Apeiform.Storage\bin\Release\net10.0\Apeiform.Storage.dll')
[System.Reflection.Assembly]::LoadFrom($contracts) | Out-Null
[System.Reflection.Assembly]::LoadFrom($storage) | Out-Null

$sourcePng = Join-Path $root 'module-image.png'
[System.IO.File]::WriteAllBytes($sourcePng, [Convert]::FromBase64String(
    'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII='))

$store = [Apeiform.Storage.ProjectStore]::Create($projectRoot, 'v069-real-ui')
try {
    $image = $store.ImportAssetWithMode($sourcePng, 'image')
    $store.CreateCanvas('真实交互画布')
    $snapshot = $store.GetSnapshot()
    $canvas = $snapshot.Canvases | Where-Object { $_.Name -eq '真实交互画布' } | Select-Object -First 1
    $imageNodeId = [Guid]::NewGuid()
    $textNodeId = [Guid]::NewGuid()
    $agentNodeId = [Guid]::NewGuid()
    $agentData = [Apeiform.Contracts.AgentTaskData]::new(
        'blender_model', '拱门墙段，尺寸 2×0.4×3.5m，带檐口。', 'codex', 'gpt-6-luna', 'idle', 0,
        $null, $null, $null, $null, $null, 0, $null)
    $nodes = [Apeiform.Contracts.CanvasNode[]]@(
        [Apeiform.Contracts.CanvasNode]::new(
            $imageNodeId, 'asset', 80, 120, 220, 170, '模块图片', [NullString]::Value,
            [Guid]$image.AssetId, $null, $false, $null, $null, [NullString]::Value, $null, $null, $null,
            [NullString]::Value, $null, $null, $null, $null, $null),
        [Apeiform.Contracts.CanvasNode]::new(
            $textNodeId, 'text', 80, 340, 260, 150, '尺寸要求',
            '拱门墙段，尺寸 2×0.4×3.5m，带檐口。', $null, $null, $false, $null, $null,
            'normal', $null, $null, $null, [NullString]::Value, $null, $null, $null, $null, $null),
        [Apeiform.Contracts.CanvasNode]::new(
            $agentNodeId, 'agent', 520, 160, 340, 376, '模块建模', [NullString]::Value,
            $null, $null, $false, $null, $null, [NullString]::Value, $null, $null, $null,
            [NullString]::Value, $null, $null, $null, $agentData, $null)
    )
    $edges = [Apeiform.Contracts.CanvasEdge[]]@(
        [Apeiform.Contracts.CanvasEdge]::new($imageNodeId, $agentNodeId, 'reference'),
        [Apeiform.Contracts.CanvasEdge]::new($textNodeId, $agentNodeId, 'text')
    )
    $graph = [Apeiform.Contracts.CanvasGraph]::new(
        [Apeiform.Contracts.CanvasViewport]::new(0, 0, 0.9),
        $nodes,
        [Guid[]]@(),
        'all',
        $edges)
    $store.SaveCanvas($canvas.CanvasId, $canvas.Revision, $canvas.Name, [Guid[]]@($image.AssetId), $graph)
    $manifestPath = $snapshot.ManifestPath
}
finally {
    $store.Dispose()
}

$providerJson = @'
[
  {
    "profile": {
      "id": "11111111-1111-4111-8111-111111111111",
      "revision": "22222222-2222-4222-8222-222222222222",
      "name": "本地 ComfyUI（合成）",
      "kind": "comfyui",
      "category": "image",
      "endpoint": "http://127.0.0.1:8188/",
      "header": null,
      "hasCredential": false,
      "models": [],
      "api": null,
      "managed": null,
      "enabled": true
    },
    "credential": null
  },
  {
    "profile": {
      "id": "33333333-3333-4333-8333-333333333333",
      "revision": "44444444-4444-4444-8444-444444444444",
      "name": "备用图片 API（合成）",
      "kind": "json-api",
      "category": "image",
      "endpoint": "https://example.invalid/",
      "header": "Authorization",
      "hasCredential": false,
      "models": [],
      "api": {
        "submitPath": "v1/images/generations",
        "requestTemplate": "{\"prompt\":\"{{prompt}}\"}",
        "resultPath": "/data",
        "resultExtension": ".png"
      },
      "managed": null,
      "enabled": false
    },
    "credential": null
  }
]
'@
[System.IO.File]::WriteAllText((Join-Path $dataRoot 'providers\accounts.json'), $providerJson)

$userAgentRegistry = Join-Path $env:LOCALAPPDATA 'Apeiform\agent-registry.sqlite'
if (Test-Path -LiteralPath $userAgentRegistry) {
    Copy-Item -LiteralPath $userAgentRegistry -Destination (Join-Path $dataRoot 'agent-registry.sqlite') -Force
}

Write-Output "MANIFEST_PATH=$manifestPath"
Write-Output "DATA_DIR=$dataRoot"
Write-Output "ROOT=$root"
