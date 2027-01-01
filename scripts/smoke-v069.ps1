param(
    [Parameter(Mandatory = $true)]
    [string]$ManifestPath,
    [string]$AgentNodeId = '',
    [switch]$ConfirmValidation
)

$ErrorActionPreference = 'Stop'
if (-not $ConfirmValidation) {
    Write-Host 'Refusing to validate a real smoke project without explicit confirmation.'
    Write-Host 'Run after a UI-driven Agent turn: pwsh -File scripts/smoke-v069.ps1 -ManifestPath <project.apeiform> -ConfirmValidation'
    exit 2
}
if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
    throw "Manifest does not exist: $ManifestPath"
}

$repo = Split-Path -Parent $PSScriptRoot
$contracts = Resolve-Path (Join-Path $repo 'src\Apeiform.Contracts\bin\Release\net10.0\Apeiform.Contracts.dll')
$storage = Resolve-Path (Join-Path $repo 'src\Apeiform.Storage\bin\Release\net10.0\Apeiform.Storage.dll')
[System.Reflection.Assembly]::LoadFrom($contracts) | Out-Null
[System.Reflection.Assembly]::LoadFrom($storage) | Out-Null

$store = [Apeiform.Storage.ProjectStore]::Open([System.IO.Path]::GetFullPath($ManifestPath))
try {
    $snapshot = $store.GetSnapshot()
    $agent = $null
    if (-not [string]::IsNullOrWhiteSpace($AgentNodeId)) {
        $agentId = [Guid]::Parse($AgentNodeId)
        $agent = $snapshot.Canvases.Graph.Nodes | Where-Object { $_.Id -eq $agentId -and $_.Kind -eq 'agent' } | Select-Object -First 1
    }
    if ($null -eq $agent) {
        foreach ($canvas in $snapshot.Canvases) {
            $candidate = $canvas.Graph.Nodes | Where-Object { $_.Kind -eq 'agent' } | Select-Object -First 1
            if ($null -ne $candidate) {
                $agent = $candidate
                $agentCanvas = $canvas
                break
            }
        }
    } else {
        $agentCanvas = $snapshot.Canvases | Where-Object { $_.Graph.Nodes.Id -contains $agent.Id } | Select-Object -First 1
    }
    if ($null -eq $agent -or $null -eq $agentCanvas) {
        throw 'No Agent node was found in the project.'
    }

    $graph = $agentCanvas.Graph
    $output = $null
    foreach ($node in $graph.Nodes) {
        if ($node.Kind -ne 'asset' -or $null -eq $node.AgentResult -or $node.AgentResult.TaskType -ne 'blender_model') {
            continue
        }
        if ($null -eq $node.AssetId) { continue }
        $connected = @($graph.Edges | Where-Object { $_.From -eq $agent.Id -and $_.To -eq $node.Id })
        if ($connected.Count -gt 0) {
            $output = $node
            break
        }
    }
    if ($null -eq $output) {
        throw 'No MCP-created model node with AgentResult is connected from the Agent node. The validator never creates nodes.'
    }
    if ($null -eq $output.AgentResult.PreviewAssetId) {
        throw 'The model result node is missing its preview asset.'
    }
    $preview = $snapshot.Assets | Where-Object { $_.AssetId -eq $output.AgentResult.PreviewAssetId } | Select-Object -First 1
    if ($null -eq $preview -or $preview.Missing) {
        throw 'The preview asset referenced by the model result node is missing.'
    }
    if ([string]::IsNullOrWhiteSpace($output.AgentResult.ExportRelativePath)) {
        throw 'The model result node is missing its export path.'
    }
    $projectRoot = Split-Path -Parent ([System.IO.Path]::GetFullPath($ManifestPath))
    $exportPath = Join-Path $projectRoot $output.AgentResult.ExportRelativePath
    if (-not (Test-Path -LiteralPath $exportPath -PathType Leaf)) {
        throw "The exported model file does not exist: $exportPath"
    }
    $length = $output.AgentResult.MeasuredLength
    $width = $output.AgentResult.MeasuredWidth
    $height = $output.AgentResult.MeasuredHeight
    if ($null -eq $length -or $null -eq $width -or $null -eq $height) {
        throw 'The model result node is missing measured dimensions.'
    }

    Write-Output 'SMOKE_VALIDATION_PASS'
    Write-Output "agent_node=$($agent.Id)"
    Write-Output "result_node=$($output.Id)"
    Write-Output "export=$($output.AgentResult.ExportRelativePath)"
    Write-Output ("dimensions={0:0.##}x{1:0.##}x{2:0.##}m" -f $length, $width, $height)
}
finally {
    $store.Dispose()
}
