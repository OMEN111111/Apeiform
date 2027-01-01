param(
    [switch]$ConfirmRealDemo,
    [ValidateSet('Setup', 'Overall', 'Images', 'Textures', 'Modeling', 'Material', 'Assembly', 'Acceptance', 'Finalize')]
    [string[]]$Stage = @('Setup', 'Overall', 'Images', 'Textures', 'Modeling', 'Material', 'Assembly', 'Acceptance', 'Finalize'),
    [switch]$ResetDemo,
    [int]$MaxPaidImages = 6,
    [int]$CdpPort = 9341
)

$ErrorActionPreference = 'Stop'
if (-not $ConfirmRealDemo) {
    Write-Host 'Refusing to run the real v0.7.0 demo without -ConfirmRealDemo.'
    Write-Host 'This script uses the configured Codex gpt-6-luna channel and up to 6 Seedream images; it never prints credentials.'
    exit 2
}

$repo = Split-Path -Parent $PSScriptRoot
$node = (Get-Command node -ErrorAction Stop).Source
$evidenceRoot = Join-Path $repo 'Design_Docs\ui-0.7.0'
$demoRoot = Join-Path $evidenceRoot 'demo-project'
$stateRoot = Join-Path $repo '.agent\temp\v070-demo'
$dataRoot = Join-Path ([System.IO.Path]::GetTempPath()) 'apeiform-v070-demo-data'
$mapFile = Join-Path $stateRoot 'map.json'
$pidFile = Join-Path $stateRoot 'pid.txt'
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
    if ($LASTEXITCODE -ne 0) {
        throw "CDP command failed: $($Arguments -join ' ')`n$($output -join "`n")"
    }
    $text = ($output | Out-String).Trim()
    if ($AsJson) {
        if (-not $text) { return $null }
        return ($text | ConvertFrom-Json -Depth 40)
    }
    return $text
}

function Invoke-Bridge([string]$Method, $Payload = $null) {
    $temp = Join-Path ([System.IO.Path]::GetTempPath()) ("apeiform-v070-bridge-" + [Guid]::NewGuid().ToString('N') + '.json')
    try {
        if ($null -eq $Payload) { [System.IO.File]::WriteAllText($temp, '{}') }
        else { [System.IO.File]::WriteAllText($temp, ($Payload | ConvertTo-Json -Depth 40 -Compress)) }
        return Invoke-Cdp @('call-bridge', $Method, $temp) -AsJson
    }
    finally {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force }
    }
}

function Read-Map { Get-Content -LiteralPath $mapFile -Raw | ConvertFrom-Json }

function Stop-DemoApp {
    if (Test-Path -LiteralPath $pidFile) {
        $demoPid = [int](Get-Content -LiteralPath $pidFile -Raw)
        $process = Get-Process -Id $demoPid -ErrorAction SilentlyContinue
        if ($null -ne $process) {
            try {
                $closePayload = Join-Path ([System.IO.Path]::GetTempPath()) ("apeiform-v070-close-" + [Guid]::NewGuid().ToString('N') + '.json')
                [System.IO.File]::WriteAllText($closePayload, '{"exit":true}')
                try { Invoke-Cdp @('call-bridge', 'desktop.requestClose', $closePayload) | Out-Null } finally { Remove-Item -LiteralPath $closePayload -Force -ErrorAction SilentlyContinue }
            }
            catch { }
            for ($attempt = 0; $attempt -lt 20; $attempt++) {
                if (-not (Get-Process -Id $demoPid -ErrorAction SilentlyContinue)) { break }
                Start-Sleep -Milliseconds 250
            }
            if (Get-Process -Id $demoPid -ErrorAction SilentlyContinue) {
                Stop-Process -Id $demoPid -Force
            }
        }
        Remove-Item -LiteralPath $pidFile -Force -ErrorAction SilentlyContinue
    }
    $demoProcesses = Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
        $_.Name -eq 'Apeiform.exe' -and $_.CommandLine -like "*$dataRoot*"
    }
    foreach ($demoProcess in @($demoProcesses)) {
        if ($demoProcess.ProcessId -ne $PID) {
            Stop-Process -Id $demoProcess.ProcessId -Force -ErrorAction SilentlyContinue
        }
    }
}

function Start-DemoApp {
    Stop-DemoApp
    $map = Read-Map
    New-Item -ItemType Directory -Path $stateRoot -Force | Out-Null
    $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = "--remote-debugging-port=$CdpPort --remote-allow-origins=*"
    $process = Start-Process -FilePath $appExe -ArgumentList @('--data-dir', $dataRoot, $map.manifestPath) -PassThru
    Set-Content -LiteralPath $pidFile -Value $process.Id
    Start-Sleep -Seconds 2
    $ready = Invoke-Cdp @('wait-ready') -AsJson
    if (-not $ready.hasCanvas -or -not $ready.hasBridge) { throw 'Desktop WebView2 did not become ready.' }
    $mode = Invoke-Cdp @('set-permission', 'auto-safe')
    if ($mode -ne 'auto-safe') { throw "Failed to select Auto-Safe permission mode (got '$mode')." }
    Start-Sleep -Milliseconds 600
    Invoke-Cdp @('fit') | Out-Null
    return $process
}

function Save-Project {
    Invoke-Cdp @('click', '#save-button') | Out-Null
    Start-Sleep -Milliseconds 700
}

function Screenshot([string]$Name) {
    Invoke-Cdp @('fit') | Out-Null
    Start-Sleep -Milliseconds 500
    $path = Join-Path $evidenceRoot $Name
    Invoke-Cdp @('screenshot-web', $path) | Out-Null
    Write-Output "SCREENSHOT=$path"
}

function Screenshot-Node([string]$NodeId, [string]$Name, [double]$TargetZoom = 0.95) {
    $map = Read-Map
    Invoke-Cdp @('fit') | Out-Null
    Start-Sleep -Milliseconds 400
    Invoke-Cdp @('focus-node', $map.manifestPath, $map.canvasId, $NodeId, [string]$TargetZoom) | Out-Null
    $path = Join-Path $evidenceRoot $Name
    Invoke-Cdp @('screenshot-web', $path) | Out-Null
    Invoke-Cdp @('fit') | Out-Null
    Write-Output "SCREENSHOT=$path"
}

function New-RequestId { [Guid]::NewGuid().ToString() }

function Assert-TasksSucceeded($Tasks, [string]$Label) {
    $items = @($Tasks)
    if (-not $items.Count) { throw "$Label returned no tasks." }
    foreach ($task in $items) {
        if ($task.status -ne 'succeeded') {
            throw "$Label task $($task.taskId) finished as $($task.status): $($task.errorCode) $($task.error)"
        }
    }
}

function Wait-TaskIds([string[]]$TaskIds, [string]$Label, [int]$TimeoutSeconds = 900) {
    $tasks = Invoke-Cdp @('wait-tasks', (Read-Map).manifestPath, (Read-Map).canvasId, ($TaskIds -join ','), [string]($TimeoutSeconds * 1000)) -AsJson
    Assert-TasksSucceeded $tasks $Label
    return @($tasks)
}

function Append-Operation([string]$Text) {
    Add-Content -LiteralPath $operationLog -Value ("- " + [DateTimeOffset]::Now.ToString('yyyy-MM-dd HH:mm:ss zzz') + " · " + $Text) -Encoding UTF8
}

function Write-JsonFile([string]$Path, $Value) {
    New-Item -ItemType Directory -Path (Split-Path -Parent $Path) -Force | Out-Null
    [System.IO.File]::WriteAllText($Path, ($Value | ConvertTo-Json -Depth 40))
}

New-Item -ItemType Directory -Path $stateRoot -Force | Out-Null

if ($Stage -contains 'Setup') {
    Stop-DemoApp
    $demoBase = Join-Path $evidenceRoot 'demo-project'
    Assert-PathWithin $demoRoot (Join-Path $repo 'Design_Docs\ui-0.7.0') 'demoRoot'
    $expectedData = [System.IO.Path]::GetFullPath((Join-Path ([System.IO.Path]::GetTempPath()) 'apeiform-v070-demo-data'))
    Assert-PathWithin $expectedData ([System.IO.Path]::GetTempPath()) 'dataRoot'
    if ((Test-Path -LiteralPath $demoRoot) -and -not $ResetDemo) {
        throw "Demo project already exists: $demoRoot. Pass -ResetDemo to recreate it."
    }
    if ($ResetDemo) {
        if (Test-Path -LiteralPath $demoRoot) { Remove-Item -LiteralPath $demoRoot -Recurse -Force }
        if (Test-Path -LiteralPath $dataRoot) { Remove-Item -LiteralPath $dataRoot -Recurse -Force }
    }
    if (Test-Path -LiteralPath $stateRoot) { Remove-Item -LiteralPath $stateRoot -Recurse -Force }
    New-Item -ItemType Directory -Path $demoRoot, $dataRoot, (Join-Path $dataRoot 'providers'), $evidenceRoot -Force | Out-Null

    $sourceData = Join-Path $env:LOCALAPPDATA 'Apeiform'
    Copy-Item -LiteralPath (Join-Path $sourceData 'providers\accounts.json') -Destination (Join-Path $dataRoot 'providers\accounts.json') -Force
    $copiedAccountsPath = Join-Path $dataRoot 'providers\accounts.json'
    $copiedAccounts = Get-Content -LiteralPath $copiedAccountsPath -Raw | ConvertFrom-Json
    $apiOnlyAccounts = @($copiedAccounts | Where-Object { $_.profile.kind -notin @('comfyui', 'comfy-v2') })
    [System.IO.File]::WriteAllText(
        $copiedAccountsPath,
        ($apiOnlyAccounts | ConvertTo-Json -Depth 100 -AsArray),
        [System.Text.UTF8Encoding]::new($false))
    foreach ($registryFile in @('agent-registry.sqlite', 'agent-registry.sqlite-wal', 'agent-registry.sqlite-shm')) {
        $sourceRegistry = Join-Path $sourceData $registryFile
        if (Test-Path -LiteralPath $sourceRegistry) {
            Copy-Item -LiteralPath $sourceRegistry -Destination (Join-Path $dataRoot $registryFile) -Force
        }
    }
    $seed = (@($apiOnlyAccounts) | Where-Object { $_.profile.name -eq 'Seed' } | Select-Object -First 1).profile
    if ($null -eq $seed) { throw 'Required Seed API image channel was not found.' }
    if (-not $seed.enabled -and $seed.enabled -ne $null) { throw 'Seed image channel is disabled.' }
    if (($Stage -contains 'Images') -and $MaxPaidImages -lt 6) {
        throw "This pipeline needs 6 Seedream reference-conditioned images; MaxPaidImages=$MaxPaidImages blocks it."
    }
    & dotnet build (Join-Path $repo 'Apeiform.slnx') -c Release --no-restore -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Solution build failed.' }
    & dotnet build $helperProject -c Release -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Demo helper build failed.' }
    $cheapestSeedModel = @($seed.models | Where-Object { $_.id -match 'flash' }) | Select-Object -First 1
    if ($null -eq $cheapestSeedModel) { $cheapestSeedModel = $seed.models[0] }
    $initOutput = & dotnet run --project $helperProject -c Release --no-build -- init $demoRoot $mapFile $seed.id $cheapestSeedModel.id
    if ($LASTEXITCODE -ne 0) { throw 'Demo project initialization failed.' }
    $header = @"
# Apeiform v0.7.0 全链路演示操作记录

- 项目：Design_Docs/ui-0.7.0/demo-project（隔离示例项目）
- 图片渠道：按 2027-01-01 16:25 用户测试策略，隔离数据目录已过滤本地 ComfyUI 渠道，全部图片生成只使用已添加 API 渠道 Seedream $($cheapestSeedModel.id)；整体 1 张、双视图 2 张、模块拆分 3 张，共 6 张，单张最小 1K/JPEG。
- Agent 渠道：产品内 Codex，模型 gpt-6-luna；计划 4 个真实回合（批量建模、材质、组装、验收导出）。
- 数据目录：系统临时目录，仅用于运行；完成后清理，不写入项目或仓库。

"@
    [System.IO.File]::WriteAllText($operationLog, $header, [System.Text.UTF8Encoding]::new($false))
    Append-Operation '初始化隔离画布、固定节点位置与连线；临时数据目录仅复制 API 渠道并过滤本地 ComfyUI 渠道（未输出任何凭证）。'
    $writtenMap = Read-Map
    Write-Output "DEMO_SETUP_READY manifest=$($writtenMap.manifestPath)"
}

if ($Stage -contains 'Overall') {
    if ($MaxPaidImages -lt 1) { throw "Overall image generation needs 1 paid Seedream image; MaxPaidImages=$MaxPaidImages blocks it." }
    $map = Read-Map
    $process = Start-DemoApp
    try {
        Screenshot '01-initial-canvas-REAL.png' | Out-Null

        $overallRequest = New-RequestId
        $overall = @(Invoke-Bridge 'tasks.submit' @{
            manifestPath = $map.manifestPath
            canvasId = $map.canvasId
            requestId = $overallRequest
            selectedNodeIds = @($map.overallGenId, $map.overallTextId)
        })
        if ($overall.Count -ne 1) { throw "Overall image submission created $($overall.Count) tasks instead of 1." }
        $overallDone = Wait-TaskIds @($overall[0].taskId) 'Overall image generation' 600
        $overallTaskId = $overallDone[0].taskId
        $overallOutputNodeId = $overallDone[0].outputs[0].nodeId
        $overallAssetId = $overallDone[0].outputs[0].assetId
        Write-JsonFile (Join-Path $stateRoot 'overall.json') @{ taskId = $overallTaskId; nodeId = $overallOutputNodeId; assetId = $overallAssetId; requestId = $overallRequest }
        Save-Project
        Screenshot '02-overall-image-REAL.png' | Out-Null
        Append-Operation "整体图生成：Seedream 渠道，任务 $overallTaskId，产物 $overallAssetId；累计付费图片 1 张。"
    }
    finally {
        Stop-DemoApp
    }
    $overall = Get-Content -LiteralPath (Join-Path $stateRoot 'overall.json') -Raw | ConvertFrom-Json
    & dotnet run --project $helperProject -c Release --no-build -- connect-outputs $map.manifestPath $map.canvasId $overall.taskId $map.mvGenId reference | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Failed to connect overall image to multi-view generator.' }
    Append-Operation '整体图结果节点已持久连接到多视图生成器。'
}

if ($Stage -contains 'Images') {
    if ($MaxPaidImages -lt 5) { throw "Multi-view + module split need 5 paid Seedream images; MaxPaidImages=$MaxPaidImages blocks it." }
    $map = Read-Map
    $overall = Get-Content -LiteralPath (Join-Path $stateRoot 'overall.json') -Raw | ConvertFrom-Json
    $overallOutputNodeId = $overall.nodeId
    $taskSnapshot = (& dotnet run --project $helperProject -c Release --no-build -- tasks $map.manifestPath | Out-String) | ConvertFrom-Json
    $existingTasks = @()
    foreach ($canvasTasks in @($taskSnapshot)) { $existingTasks += @($canvasTasks.tasks) }
    $process = Start-DemoApp
    try {

        $viewPrompts = @{
            front = 'single standalone orthographic front view of the exact same modular building facade, consistent proportions and materials, clean neutral studio background, one view only, not a collage, no grid, no split panels, no labels, no text, no watermark'
            left = 'single standalone orthographic left side view of the exact same modular building facade, consistent proportions and materials, clean neutral studio background, one view only, not a collage, no grid, no split panels, no labels, no text, no watermark'
        }
        $mvTasks = @()
        foreach ($view in @('front', 'left')) {
            $existingView = @($existingTasks | Where-Object {
                $_.generatorId -eq $map.mvGenId -and $_.status -in @('succeeded', 'running', 'waiting', 'queued') -and
                @($_.outputs).Count -gt 0 -and $_.outputs[0].targetSlot -eq $view
            }) | Select-Object -First 1
            if ($null -ne $existingView) {
                $mvTasks += [pscustomobject]@{ taskId = $existingView.taskId }
                continue
            }
            $issued = @(Invoke-Bridge 'tasks.submit' @{
                manifestPath = $map.manifestPath
                canvasId = $map.canvasId
                requestId = New-RequestId
                selectedNodeIds = @($map.mvGenId, $overallOutputNodeId, $map.mvTextId)
                targetMultiViewNodeId = $map.mvNodeId
                targetView = $view
                viewPrompt = $viewPrompts[$view]
            })
            if ($issued.Count -ne 1) { throw "Multi-view submission for $view created $($issued.Count) tasks." }
            $mvTasks += $issued[0]
        }
        $mvDone = Wait-TaskIds @($mvTasks | ForEach-Object { $_.taskId }) 'Multi-view generation' 900
        foreach ($task in $mvDone) {
            if (-not $task.outputs[0].assetId) { throw "Multi-view task $($task.taskId) has no image asset." }
        }
        Start-Sleep -Seconds 2
        Save-Project
        Screenshot '03-multiview-filled-REAL.png' | Out-Null
        Write-JsonFile (Join-Path $stateRoot 'mv-tasks.json') @($mvDone)
        Append-Operation "多视图生成：front/left 两个视角，任务 $((@($mvDone) | ForEach-Object { $_.taskId }) -join ', ')，已回填多视图节点；累计付费图片 3 张。"

        $moduleGroup = New-RequestId
        $existingModuleTasks = @($existingTasks | Where-Object { $_.generatorId -eq $map.moduleGenId })
        if ($existingModuleTasks.Count -gt 0) {
            throw "Found $($existingModuleTasks.Count) already submitted module-split tasks; refusing to create duplicate paid images."
        }
        $moduleIssued = @(Invoke-Bridge 'tasks.submit' @{
            manifestPath = $map.manifestPath
            canvasId = $map.canvasId
            requestId = $moduleGroup
            selectedNodeIds = @($map.moduleGenId, $map.mvNodeId, $map.moduleTextId)
        })
        if ($moduleIssued.Count -ne 3) { throw "Module split Count=3 produced $($moduleIssued.Count) tasks instead of 3." }
        $moduleDone = @(Invoke-Cdp @('wait-group', $map.manifestPath, $map.canvasId, $moduleGroup, '3', '1200000') -AsJson)
        Assert-TasksSucceeded $moduleDone 'Module split generation'
        $moduleTaskIds = @($moduleDone | ForEach-Object { $_.taskId })
        $moduleOutputNodeIds = @($moduleDone | ForEach-Object { $_.outputs[0].nodeId })
        $moduleAssetIds = @($moduleDone | ForEach-Object { $_.outputs[0].assetId })
        if (@($moduleAssetIds | Where-Object { $_ }).Count -ne 3) { throw 'Module split did not produce 3 image assets.' }
        Save-Project
        Screenshot '04-module-split-REAL.png' | Out-Null
        Write-JsonFile (Join-Path $stateRoot 'module-split.json') @{
            requestId = $moduleGroup
            taskIds = $moduleTaskIds
            outputNodeIds = $moduleOutputNodeIds
            assetIds = $moduleAssetIds
            tasks = @($moduleDone)
        }
        Append-Operation "模块拆分：一次提交扇出为 3 个真实 Seedream 图生图任务，按编号清单逐模块生成并落为 3 个图片结果节点；累计付费图片 6 张。"
    }
    finally {
        Stop-DemoApp
    }
    $module = Get-Content -LiteralPath (Join-Path $stateRoot 'module-split.json') -Raw | ConvertFrom-Json
    foreach ($taskId in $module.taskIds) {
        & dotnet run --project $helperProject -c Release --no-build -- connect-outputs $map.manifestPath $map.canvasId $taskId $map.batchAgentId reference | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Failed to connect module output $taskId to modeling Agent." }
    }
    Append-Operation '将多视图节点与 3 个模块拆分结果节点持久连接，链路在重开项目后保持。'
}

if ($Stage -contains 'Textures') {
    $map = Read-Map
    $textureDir = Join-Path $stateRoot 'pbr-textures'
    Assert-PathWithin $textureDir $stateRoot 'textureDir'
    if (Test-Path -LiteralPath $textureDir) { Remove-Item -LiteralPath $textureDir -Recurse -Force }
    New-Item -ItemType Directory -Path $textureDir -Force | Out-Null
    $python = (Get-Command python -ErrorAction Stop).Source
    $textureOutput = & $python (Join-Path $repo 'scripts\v070-procedural-stone.py') $textureDir --size 512 | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $null -eq $textureOutput.textures) { throw 'Procedural stone texture generation failed.' }
    $added = & dotnet run --project $helperProject -c Release --no-build -- add-textures $map.manifestPath $map.canvasId $map.materialAgentId $textureOutput.textures.baseColor $textureOutput.textures.normal $textureOutput.textures.roughness | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) { throw 'Failed to import and connect PBR texture nodes.' }
    Write-JsonFile (Join-Path $stateRoot 'textures.json') $added
    Append-Operation "程序化生成无缝石材 BaseColor/Normal/Roughness 三张 512×512 贴图并导入图片节点，连接到材质 Agent（0 元，无额外付费图片）。"
}

if ($Stage -contains 'Modeling') {
    $map = Read-Map
    $process = Start-DemoApp
    try {
        Screenshot '05-modeling-ready-REAL.png' | Out-Null
        Invoke-Cdp @('focus-node', $map.manifestPath, $map.canvasId, $map.batchAgentId, '0.95') | Out-Null
        $result = Invoke-Cdp @('run-agent-wait', $map.batchAgentId, '1800000') -AsJson
        if ($result.status -ne 'succeeded') { throw "Batch modeling Agent failed: $($result.error)" }
        Screenshot '06-modeling-results-REAL.png' | Out-Null
        Screenshot-Node $map.batchAgentId '07-batch-agent-queue-REAL.png' | Out-Null
        Write-JsonFile (Join-Path $stateRoot 'modeling-agent.json') $result
        Append-Operation "真实 Agent 回合 1/4：Codex gpt-6-luna 驱动 apeiform_blender_model_items，完成 A01/A02/A03 排队建模。"
    }
    finally {
        Stop-DemoApp
    }
    $sourceJson = & dotnet run --project $helperProject -c Release --no-build -- connect-agent-results $map.manifestPath $map.canvasId $map.batchAgentId $map.materialAgentId blender_model
    if ($LASTEXITCODE -ne 0) { throw 'Failed to connect modeled modules to material Agent.' }
    Write-JsonFile (Join-Path $stateRoot 'modeling-sources.json') ($sourceJson | ConvertFrom-Json)
    Append-Operation '3 个建模结果模型节点自动连接到材质 Agent。'
}

if ($Stage -contains 'Material') {
    $map = Read-Map
    $process = Start-DemoApp
    try {
        Invoke-Cdp @('focus-node', $map.manifestPath, $map.canvasId, $map.materialAgentId, '0.95') | Out-Null
        $result = Invoke-Cdp @('run-agent-wait', $map.materialAgentId, '2400000', 'apeiform_blender_apply_materials') -AsJson
        if ($result.status -ne 'succeeded') { throw "Material Agent failed: $($result.error)" }
        Screenshot '08-material-REAL.png' | Out-Null
        Screenshot-Node $map.materialAgentId '09-material-agent-REAL.png' | Out-Null
        Write-JsonFile (Join-Path $stateRoot 'material-agent.json') $result
        Append-Operation "真实 Agent 回合 2/4：Codex gpt-6-luna 驱动材质制作，复用已连入的 BaseColor/Normal/Roughness 贴图并绑定三个模块；材质 L2 权限卡点击 $(@($result.approved).Count) 次。"
    }
    finally {
        Stop-DemoApp
    }
    $sourceJson = & dotnet run --project $helperProject -c Release --no-build -- connect-agent-results $map.manifestPath $map.canvasId $map.materialAgentId $map.assemblyAgentId material
    if ($LASTEXITCODE -ne 0) { throw 'Failed to connect material models to assembly Agent.' }
    Write-JsonFile (Join-Path $stateRoot 'material-sources.json') ($sourceJson | ConvertFrom-Json)
    Append-Operation '材质结果模型节点连接到组装 Agent。'
}

if ($Stage -contains 'Assembly') {
    $map = Read-Map
    $process = Start-DemoApp
    try {
        Invoke-Cdp @('focus-node', $map.manifestPath, $map.canvasId, $map.assemblyAgentId, '0.95') | Out-Null
        $result = Invoke-Cdp @('run-agent-wait', $map.assemblyAgentId, '1800000') -AsJson
        if ($result.status -ne 'succeeded') { throw "Assembly Agent failed: $($result.error)" }
        Screenshot '10-assembly-REAL.png' | Out-Null
        Screenshot-Node $map.assemblyAgentId '11-assembly-agent-REAL.png' | Out-Null
        Write-JsonFile (Join-Path $stateRoot 'assembly-agent.json') $result
        Append-Operation '真实 Agent 回合 3/4：Codex gpt-6-luna 调用 apeiform_blender_assemble_models，按 0.25m 网格吸附并贴地组装 3 个模块。'
    }
    finally {
        Stop-DemoApp
    }
    $sourceJson = & dotnet run --project $helperProject -c Release --no-build -- connect-agent-results $map.manifestPath $map.canvasId $map.assemblyAgentId $map.acceptanceAgentId assembly
    if ($LASTEXITCODE -ne 0) { throw 'Failed to connect assembled model to acceptance Agent.' }
    Write-JsonFile (Join-Path $stateRoot 'assembly-sources.json') ($sourceJson | ConvertFrom-Json)
    Append-Operation '组装模型结果节点连接到验收导出 Agent。'
}

if ($Stage -contains 'Acceptance') {
    $map = Read-Map
    $process = Start-DemoApp
    try {
        Invoke-Cdp @('focus-node', $map.manifestPath, $map.canvasId, $map.acceptanceAgentId, '0.95') | Out-Null
        $result = Invoke-Cdp @('run-agent-wait', $map.acceptanceAgentId, '1800000') -AsJson
        if ($result.status -ne 'succeeded') { throw "Acceptance Agent failed: $($result.error)" }
        Screenshot '12-acceptance-REAL.png' | Out-Null
        Screenshot-Node $map.acceptanceAgentId '13-acceptance-agent-REAL.png' | Out-Null
        Write-JsonFile (Join-Path $stateRoot 'acceptance-agent.json') $result
        Append-Operation '真实 Agent 回合 4/4：Codex gpt-6-luna 调用 apeiform_blender_acceptance_export，生成 GLB、FBX、.blend 与预览图并回写节点。'
    }
    finally {
        Stop-DemoApp
    }
}

if ($Stage -contains 'Finalize') {
    $map = Read-Map
    & dotnet run --project $helperProject -c Release --no-build -- polish-layout $map.manifestPath $map.canvasId $mapFile | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Final canvas layout polish failed.' }
    $inspectFile = Join-Path $evidenceRoot 'final-project-inspect.json'
    & dotnet run --project $helperProject -c Release --no-build -- inspect $map.manifestPath $inspectFile | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Final project inspect failed.' }
    $inspect = Get-Content -LiteralPath $inspectFile -Raw | ConvertFrom-Json
    $canvas = @($inspect.canvases)[0]
    $nodes = @($canvas.nodes)
    $overall = Get-Content -LiteralPath (Join-Path $stateRoot 'overall.json') -Raw | ConvertFrom-Json
    $moduleSplit = Get-Content -LiteralPath (Join-Path $stateRoot 'module-split.json') -Raw | ConvertFrom-Json
    $modelModel = $nodes | Where-Object { $_.agentResult.taskType -eq 'blender_model' } | Select-Object -First 1
    $materialModel = $nodes | Where-Object { $_.agentResult.taskType -eq 'material' } | Select-Object -First 1
    $assemblyModel = $nodes | Where-Object { $_.agentResult.taskType -eq 'assembly' } | Select-Object -First 1
    $acceptanceModel = $nodes | Where-Object { $_.agentResult.taskType -eq 'acceptance' } | Select-Object -First 1
    $process = Start-DemoApp
    try {
        Screenshot '00-full-canvas-REAL.png' | Out-Null
        Screenshot-Node $overall.nodeId '17-overall-result-REAL.png' 0.95 | Out-Null
        Screenshot-Node $map.mvNodeId '18-multiview-node-REAL.png' 0.95 | Out-Null
        if (@($moduleSplit.outputNodeIds).Count) {
            Screenshot-Node $moduleSplit.outputNodeIds[0] '19-module-split-result-REAL.png' 0.82 | Out-Null
        }
        if ($modelModel) { Screenshot-Node $modelModel.id '20-modeling-result-REAL.png' 0.95 | Out-Null }
        if ($materialModel) { Screenshot-Node $materialModel.id '14-material-result-REAL.png' | Out-Null }
        if ($assemblyModel) { Screenshot-Node $assemblyModel.id '15-assembly-result-REAL.png' | Out-Null }
        if ($acceptanceModel) { Screenshot-Node $acceptanceModel.id '16-acceptance-result-REAL.png' | Out-Null }
    }
    finally {
        Stop-DemoApp
    }

    $fileLines = @('# v0.7.0 演示产物文件清单', '')
    $fileLines += '## 模型与 Blender 文件'
    $previewTasks = @($canvas.blenderTasks | Sort-Object { [DateTimeOffset]$_.createdAt })
    foreach ($blenderTask in $previewTasks) {
        if ($blenderTask.status -ne 'succeeded') { continue }
        $fileLines += "- ``$($blenderTask.itemCode)`` · $($blenderTask.itemName) · ``$($blenderTask.exportRelativePath)`` · ``$($blenderTask.blendRelativePath)``"
    }
    $fileLines += ''
    $fileLines += '## 图片/贴图资产'
    foreach ($asset in @($inspect.assets | Where-Object { $_.kind -eq 'image' })) {
        $fileLines += "- $($asset.name) · ``$($asset.relativePath)`` · $($asset.sizeBytes) bytes"
    }
    $fileLines += ''
    $fileLines += '## 验收节点回写'
    if ($acceptanceModel) {
        $fileLines += "- GLB：``$($acceptanceModel.agentResult.glbRelativePath)``"
        $fileLines += "- FBX：``$($acceptanceModel.agentResult.fbxRelativePath)``"
        $fileLines += "- .blend：``$($acceptanceModel.agentResult.blendRelativePath)``"
    }
    [System.IO.File]::WriteAllLines((Join-Path $evidenceRoot 'PRODUCT_FILES.md'), $fileLines, [System.Text.UTF8Encoding]::new($false))
    $previewDir = Join-Path $evidenceRoot 'blender-previews'
    if (Test-Path -LiteralPath $previewDir) { Remove-Item -LiteralPath $previewDir -Recurse -Force }
    New-Item -ItemType Directory -Path $previewDir -Force | Out-Null
    $assetById = @{}
    foreach ($asset in @($inspect.assets)) { $assetById[[Guid]$asset.assetId] = $asset }
    $projectRoot = Split-Path -Parent $map.manifestPath
    foreach ($blenderTask in $previewTasks) {
        if ($blenderTask.status -ne 'succeeded' -or -not $blenderTask.previewAssetId) { continue }
        $previewAsset = $assetById[[Guid]$blenderTask.previewAssetId]
        if ($null -eq $previewAsset) { continue }
        $previewName = if ($blenderTask.templateType -eq 'material') {
            if ($blenderTask.itemName -match '^(A\d+)') { "material-$($Matches[1])-preview.png" }
            else { "material-$($blenderTask.taskId.Substring(0, 6))-preview.png" }
        } elseif ($blenderTask.templateType -eq 'assembly') { 'assembly-preview.png' }
        elseif ($blenderTask.templateType -eq 'acceptance') { 'acceptance-preview.png' }
        else { "$($blenderTask.itemCode)-preview.png" }
        Copy-Item -LiteralPath (Join-Path $projectRoot $previewAsset.relativePath) -Destination (Join-Path $previewDir $previewName) -Force
    }
    Append-Operation '汇总最终项目 inspect JSON 与产物文件清单，完成隔离演示清理准备。'
    if (Test-Path -LiteralPath $dataRoot) {
        Assert-PathWithin $dataRoot ([System.IO.Path]::GetTempPath()) 'dataRoot'
        Remove-Item -LiteralPath $dataRoot -Recurse -Force
    }
    Write-Output 'DEMO_FINALIZE_READY'
}
