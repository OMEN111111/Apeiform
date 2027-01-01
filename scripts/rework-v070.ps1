param(
    [switch]$ConfirmReviewRework,
    [ValidateSet('Prepare', 'Images', 'LeftFix', 'Textures', 'Material', 'Assembly', 'Acceptance', 'Finalize')]
    [string[]]$Stage = @('Prepare', 'Images', 'Textures', 'Material', 'Assembly', 'Acceptance', 'Finalize'),
    [int]$CdpPort = 9343
)

$ErrorActionPreference = 'Stop'
if (-not $ConfirmReviewRework) {
    Write-Host 'Refusing to run v0.7.0 review rework without -ConfirmReviewRework.'
    Write-Host 'This script uses API-only image channels, up to 3 Seedream images, and 3 additional real Agent rounds.'
    exit 2
}

$repo = Split-Path -Parent $PSScriptRoot
$node = (Get-Command node -ErrorAction Stop).Source
$evidenceRoot = Join-Path $repo 'Design_Docs\ui-0.7.0'
$stateRoot = Join-Path $repo '.agent\temp\v070-demo'
$mapFile = Join-Path $stateRoot 'map.json'
$dataRoot = Join-Path ([System.IO.Path]::GetTempPath()) 'apeiform-v070-demo-data'
$pidFile = Join-Path $stateRoot 'rework-pid.txt'
$operationLog = Join-Path $evidenceRoot 'OPERATION_LOG.md'
$cdp = Join-Path $repo 'scripts\v070-cdp.mjs'
$appExe = Join-Path $repo 'src\Apeiform.Desktop\bin\Release\net10.0-windows\Apeiform.exe'
$helperProject = Join-Path $repo 'scripts\v070-demo\V070Demo.csproj'

function Assert-PathWithin([string]$Path, [string]$Parent, [string]$Label) {
    $full = [System.IO.Path]::GetFullPath($Path)
    $base = [System.IO.Path]::GetFullPath($Parent).TrimEnd('\', '/')
    if ($full -ne $base -and -not $full.StartsWith($base + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "$Label escaped its allowed root: $full"
    }
}

function Invoke-Cdp([string[]]$Arguments, [switch]$AsJson) {
    $output = & $node $cdp $CdpPort @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "CDP command failed: $($Arguments -join ' ')`n$($output -join "`n")" }
    $text = ($output | Out-String).Trim()
    if (-not $AsJson) { return $text }
    if (-not $text) { return $null }
    return ($text | ConvertFrom-Json -Depth 40)
}

function Invoke-Bridge([string]$Method, $Payload = $null) {
    $temp = Join-Path ([System.IO.Path]::GetTempPath()) ("apeiform-v071-bridge-" + [Guid]::NewGuid().ToString('N') + '.json')
    try {
        if ($null -eq $Payload) { [System.IO.File]::WriteAllText($temp, '{}') }
        else { [System.IO.File]::WriteAllText($temp, ($Payload | ConvertTo-Json -Depth 40 -Compress)) }
        return Invoke-Cdp @('call-bridge', $Method, $temp) -AsJson
    }
    finally {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force }
    }
}

function Invoke-Helper([string[]]$Arguments) {
    $output = & dotnet run --project $helperProject -c Release --no-build -- @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Helper failed: $($Arguments -join ' ')" }
    return ($output | Out-String).Trim()
}

function Read-Map { Get-Content -LiteralPath $mapFile -Raw | ConvertFrom-Json }
function New-RequestId { [Guid]::NewGuid().ToString() }

function Wait-ReworkProject {
    $map = Read-Map
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    while ([DateTime]::UtcNow -lt $deadline) {
        try {
            Invoke-Bridge 'tasks.list' @{ manifestPath = $map.manifestPath; canvasId = $map.canvasId } | Out-Null
            return
        }
        catch {
            if ($_.Exception.Message -match 'Use the project or file selected') {
                try { Invoke-Bridge 'projects.open' @{ manifestPath = $map.manifestPath } | Out-Null; return } catch { }
            }
            Start-Sleep -Milliseconds 400
        }
    }
    throw 'Isolated rework project did not become active.'
}

function Wait-ReworkAgentChannels {
    Invoke-Cdp @('click', '#topbar-agent-button') | Out-Null
    Start-Sleep -Milliseconds 600
    $probe = Join-Path ([System.IO.Path]::GetTempPath()) ("apeiform-v071-channels-" + [Guid]::NewGuid().ToString('N') + '.js')
    try {
        [System.IO.File]::WriteAllText($probe, "[...document.querySelectorAll('#agent-composer-channel option')].filter(option => option.value).length")
        $deadline = [DateTime]::UtcNow.AddSeconds(20)
        do {
            $count = Invoke-Cdp @('eval-file', $probe)
            if ([int]$count -gt 0) {
                Invoke-Cdp @('click', '#agent-close-btn') | Out-Null
                return
            }
            Start-Sleep -Milliseconds 400
        } while ([DateTime]::UtcNow -lt $deadline)
    }
    finally {
        Remove-Item -LiteralPath $probe -Force -ErrorAction SilentlyContinue
    }
    throw 'Local Agent channels did not load.'
}

function Stop-ReworkApp {
    if (Test-Path -LiteralPath $pidFile) {
        $demoPid = [int](Get-Content -LiteralPath $pidFile -Raw)
        if (Get-Process -Id $demoPid -ErrorAction SilentlyContinue) {
            try {
                $payload = Join-Path ([System.IO.Path]::GetTempPath()) ("apeiform-v071-close-" + [Guid]::NewGuid().ToString('N') + '.json')
                [System.IO.File]::WriteAllText($payload, '{"exit":true}')
                try { Invoke-Cdp @('call-bridge', 'desktop.requestClose', $payload) | Out-Null } finally { Remove-Item -LiteralPath $payload -Force -ErrorAction SilentlyContinue }
            }
            catch { }
            Start-Sleep -Milliseconds 1200
            if (Get-Process -Id $demoPid -ErrorAction SilentlyContinue) { Stop-Process -Id $demoPid -Force }
        }
        Remove-Item -LiteralPath $pidFile -Force -ErrorAction SilentlyContinue
    }
    Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
        $_.Name -eq 'Apeiform.exe' -and $_.CommandLine -like "*$dataRoot*"
    } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
}

function Start-ReworkApp {
    Stop-ReworkApp
    $map = Read-Map
    $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = "--remote-debugging-port=$CdpPort --remote-allow-origins=*"
    $process = Start-Process -FilePath $appExe -ArgumentList @('--data-dir', $dataRoot, $map.manifestPath) -PassThru
    Set-Content -LiteralPath $pidFile -Value $process.Id
    Start-Sleep -Seconds 2
    $ready = Invoke-Cdp @('wait-ready') -AsJson
    if (-not $ready.hasCanvas -or -not $ready.hasBridge) { throw 'Desktop WebView2 did not become ready.' }
    Wait-ReworkProject
    Wait-ReworkAgentChannels
    $mode = Invoke-Cdp @('set-permission', 'auto-safe')
    if ($mode -ne 'auto-safe') { throw "Failed to select Auto-Safe mode (got '$mode')." }
    Invoke-Cdp @('fit') | Out-Null
}

function Save-Project {
    Invoke-Cdp @('click', '#save-button') | Out-Null
    Start-Sleep -Milliseconds 800
}

function Wait-TaskIds([string[]]$TaskIds, [string]$Label, [int]$TimeoutSeconds = 900) {
    $map = Read-Map
    $tasks = @(Invoke-Cdp @('wait-tasks', $map.manifestPath, $map.canvasId, ($TaskIds -join ','), [string]($TimeoutSeconds * 1000)) -AsJson)
    foreach ($task in $tasks) {
        if ($task.status -ne 'succeeded') { throw "$Label task $($task.taskId) finished as $($task.status): $($task.errorCode) $($task.error)" }
    }
    return $tasks
}

function Focus-And-Run([string]$NodeId, [int]$TimeoutSeconds, [string]$AllowedPermissionTool = '') {
    $map = Read-Map
    Invoke-Cdp @('fit') | Out-Null
    Invoke-Cdp @('focus-node', $map.manifestPath, $map.canvasId, $NodeId, '0.95') | Out-Null
    if ($AllowedPermissionTool) {
        return Invoke-Cdp @('run-agent-wait', $NodeId, [string]($TimeoutSeconds * 1000), $AllowedPermissionTool) -AsJson
    }
    return Invoke-Cdp @('run-agent-wait', $NodeId, [string]($TimeoutSeconds * 1000)) -AsJson
}

function Screenshot([string]$Name) {
    Invoke-Cdp @('fit') | Out-Null
    Start-Sleep -Milliseconds 450
    Invoke-Cdp @('screenshot-web', (Join-Path $evidenceRoot $Name)) | Out-Null
}

function Screenshot-Node([string]$NodeId, [string]$Name, [double]$Zoom = 0.95) {
    $map = Read-Map
    Invoke-Cdp @('fit') | Out-Null
    Invoke-Cdp @('focus-node', $map.manifestPath, $map.canvasId, $NodeId, [string]$Zoom) | Out-Null
    Invoke-Cdp @('screenshot-web', (Join-Path $evidenceRoot $Name)) | Out-Null
    Invoke-Cdp @('fit') | Out-Null
}

function Append-Operation([string]$Text) {
    Add-Content -LiteralPath $operationLog -Value ("- " + [DateTimeOffset]::Now.ToString('yyyy-MM-dd HH:mm:ss zzz') + " · " + $Text) -Encoding UTF8
}

function Prepare-ApiOnlyData {
    Assert-PathWithin $dataRoot ([System.IO.Path]::GetTempPath()) 'dataRoot'
    if (Test-Path -LiteralPath $dataRoot) { Remove-Item -LiteralPath $dataRoot -Recurse -Force }
    New-Item -ItemType Directory -Path $dataRoot, (Join-Path $dataRoot 'providers') -Force | Out-Null
    $sourceData = Join-Path $env:LOCALAPPDATA 'Apeiform'
    $accountsPath = Join-Path $dataRoot 'providers\accounts.json'
    Copy-Item -LiteralPath (Join-Path $sourceData 'providers\accounts.json') -Destination $accountsPath -Force
    $accounts = Get-Content -LiteralPath $accountsPath -Raw | ConvertFrom-Json
    $apiOnly = @($accounts | Where-Object { $_.profile.kind -notin @('comfyui', 'comfy-v2') })
    [System.IO.File]::WriteAllText($accountsPath, ($apiOnly | ConvertTo-Json -Depth 100 -AsArray), [System.Text.UTF8Encoding]::new($false))
    foreach ($name in @('agent-registry.sqlite', 'agent-registry.sqlite-wal', 'agent-registry.sqlite-shm')) {
        $src = Join-Path $sourceData $name
        if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination (Join-Path $dataRoot $name) -Force }
    }
}

New-Item -ItemType Directory -Path $stateRoot -Force | Out-Null

if ($Stage -contains 'Prepare') {
    Stop-ReworkApp
    Prepare-ApiOnlyData
    & dotnet build (Join-Path $repo 'Apeiform.slnx') -c Release --no-restore -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Solution build failed.' }
    & dotnet build $helperProject -c Release -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Demo helper build failed.' }
    Append-Operation '初审返工准备：临时数据目录过滤本地 ComfyUI，只保留已添加 API 渠道；未输出任何凭证。'
}

if ($Stage -contains 'Images') {
    $map = Read-Map
    $cheapestSeedModel = 'doubao-seedream-5-0-flash-260915'
    $overall = Get-Content -LiteralPath (Join-Path $stateRoot 'overall.json') -Raw | ConvertFrom-Json
    $moduleState = Get-Content -LiteralPath (Join-Path $stateRoot 'module-split.json') -Raw | ConvertFrom-Json
    $mvPrompt = '保持整体图的建筑结构、材质与比例一致，输出可用于模块拆分的干净单视角参考；每张图只含一个视角，必须是单张完整图片，禁止拼图、四宫格、分屏、多视角拼版、标签、文字和水印。'
    $modulePrompt = "严格拆分为三张独立模块素材图，保持同一套小型模块化建筑立面设计语言、同一视角、比例一致、纯色中性背景：`n1. 基座墙段：长 2.4m、厚 0.4m、高 1.2m，浅灰石材，顶部平整，底部有基脚。`n2. 拱门墙段：长 2.4m、厚 0.4m、高 3.5m，中央拱门，顶部有简洁檐口。`n3. 入口台阶：长 2.4m、宽 1.2m、高 0.45m，三级台阶，与墙体同材质。`n每张图只出现对应模块且必须是单张完整图片，禁止四宫格、拼图、分镜、分屏、多视角拼版、尺寸线、文字、标签、标尺或水印。"
    $module1Prompt = '只生成一个独立模块的单张完整素材图：A01 基座墙段，长 2.4m、厚 0.4m、高 1.2m，浅灰石材，顶部平整，底部有基脚，正交正视，纯色中性背景，单张完整图片，禁止四宫格、拼图、分镜、分屏、多视角拼版、其他模块、尺寸线、文字、标签、标尺或水印。'
    Invoke-Helper @('set-text', $map.manifestPath, $map.canvasId, $map.mvTextId, $mvPrompt) | Out-Null
    Invoke-Helper @('set-text', $map.manifestPath, $map.canvasId, $map.moduleTextId, $module1Prompt) | Out-Null
    Invoke-Helper @('set-generator-count', $map.manifestPath, $map.canvasId, $map.moduleGenId, '1') | Out-Null
    Invoke-Helper @('set-generator-model', $map.manifestPath, $map.canvasId, $map.mvGenId, $cheapestSeedModel) | Out-Null
    Invoke-Helper @('set-generator-model', $map.manifestPath, $map.canvasId, $map.moduleGenId, $cheapestSeedModel) | Out-Null
    Start-ReworkApp
    try {
        $views = @(
            @{ key = 'front'; prompt = 'single standalone orthographic front view of the exact same modular building facade, consistent proportions and materials, clean neutral studio background, one view only, not a collage, no grid, no split panels, no labels, no text, no watermark' },
            @{ key = 'left'; prompt = 'single standalone orthographic left side view of the exact same modular building facade, consistent proportions and materials, clean neutral studio background, one view only, not a collage, no grid, no split panels, no labels, no text, no watermark' }
        )
        $issuedViews = @()
        foreach ($view in $views) {
            $issued = @(Invoke-Bridge 'tasks.submit' @{
                manifestPath = $map.manifestPath
                canvasId = $map.canvasId
                requestId = New-RequestId
                selectedNodeIds = @($map.mvGenId, $overall.nodeId, $map.mvTextId)
                targetMultiViewNodeId = $map.mvNodeId
                targetView = $view.key
                viewPrompt = $view.prompt
            })
            if ($issued.Count -ne 1) { throw "Replacement $($view.key) view created $($issued.Count) tasks." }
            $issuedViews += $issued[0]
        }
        $doneViews = @(Wait-TaskIds @($issuedViews | ForEach-Object { $_.taskId }) 'Replacement multi-view images' 900)
        Start-Sleep -Seconds 2
        Save-Project
        $moduleTask = @(Invoke-Bridge 'tasks.submit' @{
            manifestPath = $map.manifestPath
            canvasId = $map.canvasId
            requestId = New-RequestId
            selectedNodeIds = @($map.moduleGenId, $map.mvNodeId, $map.moduleTextId)
        })
        if ($moduleTask.Count -ne 1) { throw "Replacement module 1 submission created $($moduleTask.Count) tasks." }
        $doneModule = @(Wait-TaskIds @($moduleTask[0].taskId) 'Replacement module 1 image' 600)
        Save-Project
    }
    finally {
        Stop-ReworkApp
    }
    Invoke-Helper @('set-generator-count', $map.manifestPath, $map.canvasId, $map.moduleGenId, '3') | Out-Null
    Invoke-Helper @('set-text', $map.manifestPath, $map.canvasId, $map.moduleTextId, $modulePrompt) | Out-Null
    $oldModuleNode = [string]($moduleState.outputNodeIds[0])
    $moduleReplacement = Invoke-Helper @('replace-task-output', $map.manifestPath, $map.canvasId, $oldModuleNode, $doneModule[0].taskId, $map.batchAgentId, 'A01 基座墙段图') | ConvertFrom-Json
    $moduleState.outputNodeIds[0] = [string]$moduleReplacement.newNodeId
    $moduleState.taskIds[0] = [string]$doneModule[0].taskId
    $moduleState.assetIds[0] = [string]$doneModule[0].outputs[0].assetId
    if (@($moduleState.tasks).Count -gt 0) { $moduleState.tasks[0] = $doneModule[0] }
    [System.IO.File]::WriteAllText(
        (Join-Path $stateRoot 'module-split.json'),
        ($moduleState | ConvertTo-Json -Depth 40),
        [System.Text.UTF8Encoding]::new($false))
    @{
        views = $doneViews
        module1 = $doneModule[0]
        replacement = $moduleReplacement
    } | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath (Join-Path $stateRoot 'rework-images.json') -Encoding UTF8
    Append-Operation "初审 B5 返工：使用最便宜可用 Seedream 5.0 Flash（$cheapestSeedModel）最小 1K/JPEG 重生 front、left 与 A01 模块图，共新增 3 张；原整体图保留，供应商未返回实际金额。"
}

if ($Stage -contains 'LeftFix') {
    $map = Read-Map
    $overall = Get-Content -LiteralPath (Join-Path $stateRoot 'overall.json') -Raw | ConvertFrom-Json
    $reworkImages = Get-Content -LiteralPath (Join-Path $stateRoot 'rework-images.json') -Raw | ConvertFrom-Json
    $leftPrompt = '把参考图中的同一栋模块化建筑精确旋转到左侧立面：生成 90° 左侧正交立面图，镜头正对建筑左侧，只能看到实心侧墙、墙体厚度和入口台阶的侧面；不得出现正面拱门、门扇或对称正立面。单张完整图片、单视角、深灰摄影棚背景；禁止正面视角、拼图、四宫格、分屏、文字、标签、水印。'
    Invoke-Helper @('set-text', $map.manifestPath, $map.canvasId, $map.mvTextId, $leftPrompt) | Out-Null
    Start-ReworkApp
    try {
        $issued = @(Invoke-Bridge 'tasks.submit' @{
            manifestPath = $map.manifestPath
            canvasId = $map.canvasId
            requestId = New-RequestId
            selectedNodeIds = @($map.mvGenId, $overall.nodeId, $map.mvTextId)
            targetMultiViewNodeId = $map.mvNodeId
            targetView = 'left'
            viewPrompt = 'strict 90-degree left side elevation of the same modular building, camera directly facing the solid left side wall, show only the side wall thickness and side of the steps, no front arch, no doorway, no symmetrical front facade, single full image, one view, dark gray studio background, no collage, no grid, no split panels, no text, no labels, no watermark'
        })
        if ($issued.Count -ne 1) { throw "Left-side correction created $($issued.Count) tasks." }
        $doneLeft = @(Wait-TaskIds @($issued[0].taskId) 'Left-side view correction' 600)
        Start-Sleep -Seconds 2
        Save-Project
    }
    finally {
        Stop-ReworkApp
    }
    $reworkImages.views[1] = $doneLeft[0]
    [System.IO.File]::WriteAllText(
        (Join-Path $stateRoot 'rework-images.json'),
        ($reworkImages | ConvertTo-Json -Depth 40),
        [System.Text.UTF8Encoding]::new($false))
    Append-Operation '初审 B5 追加返工：首次左侧图仍被模型生成成正立面，单独补生 1 张 90° 左侧立面（Seedream 5.0 Flash，1K/JPEG）；累计返工新增 4 张付费图片。'
}

if ($Stage -contains 'Textures') {
    $map = Read-Map
    $textureDir = Join-Path $stateRoot 'stone-textures'
    Assert-PathWithin $textureDir $stateRoot 'textureDir'
    if (Test-Path -LiteralPath $textureDir) { Remove-Item -LiteralPath $textureDir -Recurse -Force }
    New-Item -ItemType Directory -Path $textureDir -Force | Out-Null
    $python = (Get-Command python -ErrorAction Stop).Source
    $stone = & $python (Join-Path $repo 'scripts\v070-procedural-stone.py') $textureDir --size 512 | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $null -eq $stone.textures) { throw 'Procedural stone generation failed.' }
    $replaced = Invoke-Helper @('replace-textures', $map.manifestPath, $map.canvasId, $stone.textures.baseColor, $stone.textures.normal, $stone.textures.roughness) | ConvertFrom-Json
    $replaced | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $stateRoot 'stone-textures.json') -Encoding UTF8
    Append-Operation '初审 B4 返工：从 FFT 周期噪声与高度场程序化生成无缝石材 BaseColor/Normal/Roughness 三张 512×512 贴图并替换原贴图资产，0 元。'
}

if ($Stage -contains 'Material') {
    $map = Read-Map
    $stone = Get-Content -LiteralPath (Join-Path $stateRoot 'stone-textures.json') -Raw | ConvertFrom-Json
    $baseColorId = (@($stone.textures) | Where-Object { $_.kind -eq 'BaseColor' } | Select-Object -First 1).assetId
    $normalId = (@($stone.textures) | Where-Object { $_.kind -eq 'Normal' } | Select-Object -First 1).assetId
    $roughnessId = (@($stone.textures) | Where-Object { $_.kind -eq 'Roughness' } | Select-Object -First 1).assetId
    Invoke-Helper @('remove-agent-results', $map.manifestPath, $map.canvasId, $map.materialAgentId, 'material') | Out-Null
    Invoke-Helper @('reset-agent-session', $map.manifestPath, $map.canvasId, $map.materialAgentId) | Out-Null
    Invoke-Helper @('set-agent-instructions', $map.manifestPath, $map.canvasId, $map.materialAgentId,
        "为三个模块应用新生成的无缝浅灰石材贴图，必须且只能传这三项资源 ID：BaseColor=$baseColorId；Normal=$normalId；Roughness=$roughnessId。禁止复用旧贴图资源。完成真实 Principled BSDF 绑定并导出三个模型。") | Out-Null
    Start-ReworkApp
    try {
        $result = Focus-And-Run $map.materialAgentId 1800 ''
        if ($result.status -ne 'succeeded') { throw "Rework material Agent failed: $($result.error)" }
    }
    finally { Stop-ReworkApp }
    Invoke-Helper @('connect-agent-results', $map.manifestPath, $map.canvasId, $map.materialAgentId, $map.assemblyAgentId, 'material') | Out-Null
    Append-Operation '真实 Agent 返工回合 6/8（超原预算 2）：重置材质 Agent 会话并显式传入三张新石材贴图资源 ID，重新绑定并导出三个模块。'
}

if ($Stage -contains 'Assembly') {
    $map = Read-Map
    Invoke-Helper @('remove-agent-results', $map.manifestPath, $map.canvasId, $map.assemblyAgentId, 'assembly') | Out-Null
    Invoke-Helper @('reset-agent-session', $map.manifestPath, $map.canvasId, $map.assemblyAgentId) | Out-Null
    Invoke-Helper @('set-agent-instructions', $map.manifestPath, $map.canvasId, $map.assemblyAgentId,
        '按 0.1m 网格无缝组装：A01 位于 (0,0,0)，A02 位于 (2.4,0,0)，A03 位于 (2.4,-0.8,0)；A02 拱门与 A03 台阶左右居中，台阶后缘紧贴拱门墙前表面，模块正立、贴地且不穿插。') | Out-Null
    Start-ReworkApp
    try {
        $result = Focus-And-Run $map.assemblyAgentId 1800 ''
        if ($result.status -ne 'succeeded') { throw "Rework assembly Agent failed: $($result.error)" }
    }
    finally { Stop-ReworkApp }
    Invoke-Helper @('connect-agent-results', $map.manifestPath, $map.canvasId, $map.assemblyAgentId, $map.acceptanceAgentId, 'assembly') | Out-Null
    Append-Operation '真实 Agent 返工回合 7/8（超原预算 3）：组装 Agent 按 0.1m 网格完成无缝隙墙段并将台阶居中贴至拱门墙。'
}

if ($Stage -contains 'Acceptance') {
    $map = Read-Map
    Invoke-Helper @('remove-agent-results', $map.manifestPath, $map.canvasId, $map.acceptanceAgentId, 'acceptance') | Out-Null
    Invoke-Helper @('reset-agent-session', $map.manifestPath, $map.canvasId, $map.acceptanceAgentId) | Out-Null
    Invoke-Helper @('set-agent-instructions', $map.manifestPath, $map.canvasId, $map.acceptanceAgentId,
        '对最终组装模型执行 Blender 验收导出，生成 GLB、FBX、.blend 与预览图，并把三条路径回写到结果节点。') | Out-Null
    Start-ReworkApp
    try {
        $result = Focus-And-Run $map.acceptanceAgentId 1800 ''
        if ($result.status -ne 'succeeded') { throw "Rework acceptance Agent failed: $($result.error)" }
    }
    finally { Stop-ReworkApp }
    Append-Operation '真实 Agent 返工回合 8/8（超原预算 4）：验收导出 Agent 重新生成并回写 GLB/FBX/.blend/预览。'
}

if ($Stage -contains 'Finalize') {
    $map = Read-Map
    Invoke-Helper @('polish-layout', $map.manifestPath, $map.canvasId, $mapFile) | Out-Null
    $inspectPath = Join-Path $evidenceRoot 'final-project-inspect.json'
    Invoke-Helper @('inspect', $map.manifestPath, $inspectPath) | Out-Null
    $inspect = Get-Content -LiteralPath $inspectPath -Raw | ConvertFrom-Json
    $canvas = @($inspect.canvases)[0]
    $nodes = @($canvas.nodes)
    $overall = Get-Content -LiteralPath (Join-Path $stateRoot 'overall.json') -Raw | ConvertFrom-Json
    $moduleRework = Get-Content -LiteralPath (Join-Path $stateRoot 'rework-images.json') -Raw | ConvertFrom-Json
    $modelNode = $nodes | Where-Object { $_.agentResult.taskType -eq 'blender_model' } | Select-Object -First 1
    $materialNode = $nodes | Where-Object { $_.agentResult.taskType -eq 'material' } | Select-Object -First 1
    $assemblyNode = $nodes | Where-Object { $_.agentResult.taskType -eq 'assembly' } | Select-Object -First 1
    $acceptanceNode = $nodes | Where-Object { $_.agentResult.taskType -eq 'acceptance' } | Select-Object -First 1
    $accId = $null
    if ($acceptanceNode) { $accId = $acceptanceNode.id }
    Start-ReworkApp
    try {
        Screenshot-Node $overall.nodeId '02-overall-image-REAL.png' 0.55
        Screenshot-Node $map.mvNodeId '03-multiview-filled-REAL.png' 0.55
        Screenshot-Node $moduleRework.replacement.newNodeId '04-module-split-REAL.png' 0.55
        Screenshot-Node $map.batchAgentId '07-batch-agent-queue-REAL.png' 0.95
        Screenshot-Node $map.materialAgentId '09-material-agent-REAL.png' 0.95
        Screenshot-Node $map.assemblyAgentId '11-assembly-agent-REAL.png' 0.95
        Screenshot-Node $map.acceptanceAgentId '13-acceptance-agent-REAL.png' 0.95
        if ($modelNode) { Screenshot-Node $modelNode.id '20-modeling-result-REAL.png' 0.95 }
        if ($materialNode) { Screenshot-Node $materialNode.id '14-material-result-REAL.png' 0.95 }
        if ($assemblyNode) { Screenshot-Node $assemblyNode.id '15-assembly-result-REAL.png' 0.95 }
        if ($acceptanceNode) { Screenshot-Node $acceptanceNode.id '16-acceptance-result-REAL.png' 0.95 }
        Screenshot-Node $map.mvNodeId '18-multiview-node-REAL.png' 0.95
        Screenshot-Node $moduleRework.replacement.newNodeId '19-module-split-result-REAL.png' 0.82
        Screenshot-Node $overall.nodeId '17-overall-result-REAL.png' 0.95
    }
    finally { Stop-ReworkApp }
    Append-Operation '初审返工重拍：00 全景、02/03/04 步骤视图、07/09/11/13 Agent 节点与 14/15/16/17/18/19/20 结果节点均按最终布局重拍。'
    & pwsh -File (Join-Path $PSScriptRoot 'demo-v070.ps1') -ConfirmRealDemo -Stage Finalize
    if ($LASTEXITCODE -ne 0) { throw 'Final deterministic evidence pass failed.' }
}
