using System.Text.Json;
using Apeiform.Contracts;
using Apeiform.Storage;

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
if (args.Length == 0)
{
    Console.Error.WriteLine("Usage: v070-demo <init|tasks|connect-outputs|connect-agent-results|inspect> ...");
    return 2;
}

try
{
    switch (args[0])
    {
        case "init":
            return Init(args);
        case "tasks":
            return Tasks(args);
        case "connect-outputs":
            return ConnectTaskOutputs(args);
        case "connect-agent-results":
            return ConnectAgentResults(args);
        case "add-textures":
            return AddTextures(args);
        case "set-text":
            return SetText(args);
        case "set-agent-instructions":
            return SetAgentInstructions(args);
        case "reset-agent-session":
            return ResetAgentSession(args);
        case "set-generator-count":
            return SetGeneratorCount(args);
        case "set-generator-model":
            return SetGeneratorModel(args);
        case "replace-textures":
            return ReplaceTextures(args);
        case "remove-agent-results":
            return RemoveAgentResults(args);
        case "replace-task-output":
            return ReplaceTaskOutput(args);
        case "polish-layout":
            return PolishLayout(args);
        case "inspect":
            return Inspect(args);
        default:
            Console.Error.WriteLine($"Unknown command: {args[0]}");
            return 2;
    }
}
catch (Exception error)
{
    Console.Error.WriteLine($"{error.GetType().Name}: {error.Message}");
    return 1;
}

int Init(string[] arguments)
{
    if (arguments.Length < 5)
        throw new ArgumentException("init requires projectDir, mapFile, seedProviderId, seedModel.");
    string projectDir = Path.GetFullPath(arguments[1]);
    string mapFile = Path.GetFullPath(arguments[2]);
    Guid seedProviderId = Guid.Parse(arguments[3]);
    string seedModel = arguments[4];
    Directory.CreateDirectory(projectDir);
    Guid overallTextId = Guid.NewGuid();
    Guid overallGenId = Guid.NewGuid();
    Guid mvTextId = Guid.NewGuid();
    Guid mvGenId = Guid.NewGuid();
    Guid mvNodeId = Guid.NewGuid();
    Guid moduleTextId = Guid.NewGuid();
    Guid moduleGenId = Guid.NewGuid();
    Guid batchAgentId = Guid.NewGuid();
    Guid materialAgentId = Guid.NewGuid();
    Guid assemblyAgentId = Guid.NewGuid();
    Guid acceptanceAgentId = Guid.NewGuid();
    string manifestPath;
    Guid canvasId;
    using (ProjectStore store = ProjectStore.Create(projectDir, "Apeiform v0.7.0 全链路示例"))
    {
        ProjectSnapshot snapshot = store.GetSnapshot();
        CanvasSnapshot canvas = snapshot.Canvases.First();
        manifestPath = snapshot.ManifestPath;
        canvasId = canvas.CanvasId;
        string seedParameters = JsonSerializer.Serialize(new
        {
            size = "1K",
            outputFormat = "jpeg",
            quality = "standard",
            watermark = false,
        }, json);
        string moduleSplitPrompt = "严格拆分为三张独立模块素材图，保持同一套小型模块化建筑立面设计语言、同一视角、比例一致、纯色中性背景：\n"
            + "1. 基座墙段：长 2.4m、厚 0.4m、高 1.2m，浅灰石材，顶部平整，底部有基脚。\n"
            + "2. 拱门墙段：长 2.4m、厚 0.4m、高 3.5m，中央拱门，顶部有简洁檐口。\n"
            + "3. 入口台阶：长 2.4m、宽 1.2m、高 0.45m，三级台阶，与墙体同材质。\n"
            + "每张图只出现对应模块且必须是单张完整图片，禁止四宫格、拼图、分镜、分屏、多视角拼版、尺寸线、文字、标签、标尺或水印。";
        string batchInstructions = "A01 | 基座墙段 | wall_segment | 2.4x0.4x1.2m | 浅灰石材基座，顶部平整，带基脚\n"
            + "A02 | 拱门墙段 | arch_wall | 2.4x0.4x3.5m | 中央拱门与简洁檐口\n"
            + "A03 | 入口台阶 | steps | 2.4x1.2x0.45m | 三级入口台阶";
        CanvasNode[] nodes =
        [
            new(overallTextId, "text", 40, 60, 300, 160, Title: "整体建筑提示词",
                Text: "为一个小型模块化建筑入口立面生成整体概念图：由基座墙段、中央拱门墙段和三级入口台阶组成，浅灰石材与现代清水混凝土细节，正交正视，比例清晰，中性深灰摄影棚背景，无文字无水印。",
                TextRole: "positive"),
            new(overallGenId, "generator", 380, 40, 316, 252, Title: "整体图生成",
                Generator: new GeneratorSettings("image", "provider", seedModel, 1, "success", seedProviderId, seedParameters)),
            new(mvTextId, "text", 40, 360, 300, 155, Title: "多视图提示词",
                Text: "保持整体图的建筑结构、材质与比例一致，输出可用于模块拆分的干净单视角参考；每张图只含一个视角，必须是单张完整图片，禁止拼图、四宫格、分屏、多视角拼版、标签、文字和水印。",
                TextRole: "positive"),
            new(mvGenId, "generator", 380, 310, 368, 392, Title: "多视图生成器",
                Generator: new GeneratorSettings("image", "provider", seedModel, 1, "success", seedProviderId, seedParameters),
                MultiViewGen: new MultiViewGenData("mode2", ["front", "left"], mvNodeId)),
            new(mvNodeId, "multiview", 800, 320, 480, 372, Title: "建筑多视图",
                MultiView: new MultiViewData("mode2", MultiViewCatalog.Mode2Views
                    .Select(view => new MultiViewSlot(view)).ToArray())),
            new(moduleTextId, "text", 40, 760, 320, 240, Title: "模块拆分清单", Text: moduleSplitPrompt, TextRole: "positive"),
            new(moduleGenId, "generator", 390, 720, 316, 252, Title: "模块拆分图生成",
                Generator: new GeneratorSettings("image", "provider", seedModel, 3, "success", seedProviderId, seedParameters)),
            new(batchAgentId, "agent", 1680, 700, 340, 600, Title: "逐模块 Blender 建模",
                Agent: new AgentTaskData(TaskType: "blender_model_batch", Instructions: batchInstructions,
                    ChannelId: "codex", ModelId: "gpt-6-luna")),
            new(materialAgentId, "agent", 40, 1380, 340, 600, Title: "Agent 材质制作",
                Agent: new AgentTaskData(TaskType: "material",
                    Instructions: "为三个模块复用已连入的程序化无缝浅灰石材 BaseColor、Normal、Roughness 贴图，完成真实 Principled BSDF 材质绑定并导出。",
                    ChannelId: "codex", ModelId: "gpt-6-luna")),
            new(assemblyAgentId, "agent", 40, 2020, 340, 600, Title: "Agent 模块组装",
                Agent: new AgentTaskData(TaskType: "assembly",
                    Instructions: "按 0.1m 网格无缝组装：A01 位于 (0,0,0)，A02 位于 (2.4,0,0)，A03 位于 (2.4,-0.8,0)；A02 拱门与 A03 台阶左右居中，台阶后缘紧贴拱门墙前表面，模块正立、贴地且不穿插。",
                    ChannelId: "codex", ModelId: "gpt-6-luna")),
            new(acceptanceAgentId, "agent", 900, 2020, 340, 600, Title: "Agent 验收导出",
                Agent: new AgentTaskData(TaskType: "acceptance",
                    Instructions: "对最终组装模型执行 Blender 验收导出，生成 GLB、FBX、.blend 工程与预览图，并把三条路径回写到结果节点。",
                    ChannelId: "codex", ModelId: "gpt-6-luna")),
        ];
        CanvasEdge[] edges =
        [
            new(overallTextId, overallGenId, "text"),
            new(mvTextId, mvGenId, "text"),
            new(mvGenId, mvNodeId, "generator"),
            new(mvNodeId, moduleGenId, "reference"),
            new(moduleTextId, moduleGenId, "text"),
            new(moduleGenId, batchAgentId, "generator"),
            new(batchAgentId, materialAgentId, "workflow"),
            new(materialAgentId, assemblyAgentId, "workflow"),
            new(assemblyAgentId, acceptanceAgentId, "workflow"),
        ];
        var graph = new CanvasGraph(new CanvasViewport(0, 0, 0.27), nodes, [], "all", edges);
        store.SaveCanvas(canvasId, canvas.Revision, "模块化建筑 · 全链路", [], graph);
    }
    var map = new
    {
        manifestPath,
        canvasId,
        overallTextId,
        overallGenId,
        mvTextId,
        mvGenId,
        mvNodeId,
        moduleTextId,
        moduleGenId,
        batchAgentId,
        materialAgentId,
        assemblyAgentId,
        acceptanceAgentId,
        seedProviderId,
        seedModel,
    };
    Directory.CreateDirectory(Path.GetDirectoryName(mapFile)!);
    File.WriteAllText(mapFile, JsonSerializer.Serialize(map, json));
    Console.WriteLine(JsonSerializer.Serialize(map, json));
    return 0;
}

int Tasks(string[] arguments)
{
    if (arguments.Length < 2) throw new ArgumentException("tasks requires manifestPath.");
    using ProjectStore store = ProjectStore.Open(Path.GetFullPath(arguments[1]));
    ProjectSnapshot snapshot = store.GetSnapshot();
    var result = snapshot.Canvases.Select(canvas => new
    {
        canvasId = canvas.CanvasId,
        canvasName = canvas.Name,
        tasks = store.GetGenerationTasks(canvas.CanvasId).Select(task => new
        {
            taskId = task.TaskId,
            requestId = task.RequestId,
            submissionGroupId = task.SubmissionGroupId,
            generatorId = task.GeneratorId,
            status = task.Status,
            settings = task.Settings,
            errorCode = task.ErrorCode,
            error = task.Error,
            outputs = task.Outputs.Select(output => new
            {
                nodeId = output.NodeId,
                assetId = output.AssetId,
                status = output.Status,
                error = output.Error,
                x = output.X,
                y = output.Y,
                width = output.Width,
                height = output.Height,
                label = output.Label,
                outputIndex = output.OutputIndex,
                targetNodeId = output.TargetNodeId,
                targetSlot = output.TargetSlot,
            }),
        }).ToArray(),
    }).ToArray();
    Console.WriteLine(JsonSerializer.Serialize(result, json));
    return 0;
}

int ConnectTaskOutputs(string[] arguments)
{
    if (arguments.Length < 5)
        throw new ArgumentException("connect-outputs requires manifestPath, canvasId, taskId, targetNodeId [kind].");
    string manifestPath = Path.GetFullPath(arguments[1]);
    Guid canvasId = Guid.Parse(arguments[2]);
    Guid taskId = Guid.Parse(arguments[3]);
    Guid targetNodeId = Guid.Parse(arguments[4]);
    string kind = arguments.Length > 5 ? arguments[5] : "reference";
    using ProjectStore store = ProjectStore.Open(manifestPath);
    ProjectSnapshot snapshot = store.GetSnapshot();
    CanvasSnapshot canvas = snapshot.Canvases.Single(item => item.CanvasId == canvasId);
    CanvasGraph graph = canvas.Graph ?? throw new InvalidOperationException("Canvas graph is missing.");
    GenerationTask task = store.GetGenerationTasks(canvasId).Single(item => item.TaskId == taskId);
    var nodes = graph.Nodes.ToList();
    var nodeIds = nodes.Select(node => node.Id).ToHashSet();
    var edges = (graph.Edges ?? []).ToList();
    var edgeKeys = edges.Select(edge => (edge.From, edge.To, edge.Kind)).ToHashSet();
    var assets = canvas.AssetIds.ToList();
    int addedNodes = 0, addedEdges = 0;
    foreach (GenerationOutput output in task.Outputs)
    {
        if (!nodeIds.Contains(output.NodeId))
        {
            nodes.Add(new CanvasNode(
                output.NodeId, "task-output", output.X, output.Y, output.Width, output.Height,
                Title: output.Label, TaskId: task.TaskId));
            nodeIds.Add(output.NodeId);
            addedNodes++;
        }
        if (output.AssetId is Guid assetId && !assets.Contains(assetId)) assets.Add(assetId);
        if (edgeKeys.Add((output.NodeId, targetNodeId, kind)))
        {
            edges.Add(new CanvasEdge(output.NodeId, targetNodeId, kind));
            addedEdges++;
        }
    }
    var next = graph with { Nodes = [.. nodes], Edges = [.. edges] };
    store.SaveCanvas(canvasId, canvas.Revision, canvas.Name, [.. assets], next);
    Console.WriteLine(JsonSerializer.Serialize(new { addedNodes, addedEdges, outputCount = task.Outputs.Length }, json));
    return 0;
}

int ConnectAgentResults(string[] arguments)
{
    if (arguments.Length < 5)
        throw new ArgumentException("connect-agent-results requires manifestPath, canvasId, sourceAgentId, targetAgentId [taskType].");
    string manifestPath = Path.GetFullPath(arguments[1]);
    Guid canvasId = Guid.Parse(arguments[2]);
    Guid sourceAgentId = Guid.Parse(arguments[3]);
    Guid targetAgentId = Guid.Parse(arguments[4]);
    string? taskType = arguments.Length > 5 ? arguments[5] : null;
    using ProjectStore store = ProjectStore.Open(manifestPath);
    ProjectSnapshot snapshot = store.GetSnapshot();
    CanvasSnapshot canvas = snapshot.Canvases.Single(item => item.CanvasId == canvasId);
    CanvasGraph graph = canvas.Graph ?? throw new InvalidOperationException("Canvas graph is missing.");
    var edges = (graph.Edges ?? []).ToList();
    var edgeKeys = edges.Select(edge => (edge.From, edge.To, edge.Kind)).ToHashSet();
    var connected = (graph.Edges ?? [])
        .Where(edge => edge.From == sourceAgentId)
        .Select(edge => edge.To)
        .ToHashSet();
    var sources = graph.Nodes
        .Where(node => connected.Contains(node.Id) && node.AgentResult is not null &&
            (taskType is null || string.Equals(node.AgentResult.TaskType, taskType, StringComparison.Ordinal)))
        .ToArray();
    int added = 0;
    foreach (CanvasNode node in sources)
    {
        if (edgeKeys.Add((node.Id, targetAgentId, "reference")))
        {
            edges.Add(new CanvasEdge(node.Id, targetAgentId, "reference"));
            added++;
        }
    }
    store.SaveCanvas(canvasId, canvas.Revision, canvas.Name, canvas.AssetIds, graph with { Edges = [.. edges] });
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        added,
        sources = sources.Select(node => new
        {
            nodeId = node.Id,
            node.Title,
            taskType = node.AgentResult?.TaskType,
            node.AssetId,
            exportPath = node.AgentResult?.ExportRelativePath,
        }).ToArray(),
    }, json));
    return 0;
}

int AddTextures(string[] arguments)
{
    if (arguments.Length < 7)
        throw new ArgumentException("add-textures requires manifestPath, canvasId, targetAgentId, baseColorPng, normalPng, roughnessPng.");
    string manifestPath = Path.GetFullPath(arguments[1]);
    Guid canvasId = Guid.Parse(arguments[2]);
    Guid targetAgentId = Guid.Parse(arguments[3]);
    (string Kind, string Path)[] inputs =
    [
        ("BaseColor", Path.GetFullPath(arguments[4])),
        ("Normal", Path.GetFullPath(arguments[5])),
        ("Roughness", Path.GetFullPath(arguments[6])),
    ];
    using ProjectStore store = ProjectStore.Open(manifestPath);
    ProjectSnapshot snapshot = store.GetSnapshot();
    CanvasSnapshot canvas = snapshot.Canvases.Single(item => item.CanvasId == canvasId);
    CanvasGraph graph = canvas.Graph ?? throw new InvalidOperationException("Canvas graph is missing.");
    CanvasNode target = graph.Nodes.Single(node => node.Id == targetAgentId && node.Kind == "agent");
    var nodes = graph.Nodes.ToList();
    var edges = (graph.Edges ?? []).ToList();
    var edgeKeys = edges.Select(edge => (edge.From, edge.To, edge.Kind)).ToHashSet();
    var assets = canvas.AssetIds.ToList();
    var created = new List<object>();
    for (int index = 0; index < inputs.Length; index++)
    {
        (string kind, string path) = inputs[index];
        AssetSnapshot asset = store.ImportAssetWithMode(path, "image", "clone");
        Guid nodeId = Guid.NewGuid();
        nodes.Add(new CanvasNode(
            nodeId, "asset", target.X + index * 260, target.Y - 260, 220, 170,
            Title: $"{kind} 贴图", AssetId: asset.AssetId));
        if (edgeKeys.Add((nodeId, targetAgentId, "reference")))
            edges.Add(new CanvasEdge(nodeId, targetAgentId, "reference"));
        if (!assets.Contains(asset.AssetId)) assets.Add(asset.AssetId);
        created.Add(new
        {
            kind,
            nodeId,
            assetId = asset.AssetId,
            asset.Name,
            asset.RelativePath,
            asset.SizeBytes,
        });
    }
    store.SaveCanvas(canvasId, canvas.Revision, canvas.Name, [.. assets], graph with { Nodes = [.. nodes], Edges = [.. edges] });
    Console.WriteLine(JsonSerializer.Serialize(new { textures = created }, json));
    return 0;
}

int SetText(string[] arguments)
{
    if (arguments.Length < 5) throw new ArgumentException("set-text requires manifestPath, canvasId, nodeId, text.");
    using ProjectStore store = ProjectStore.Open(Path.GetFullPath(arguments[1]));
    Guid canvasId = Guid.Parse(arguments[2]);
    Guid nodeId = Guid.Parse(arguments[3]);
    string text = arguments[4];
    ProjectSnapshot snapshot = store.GetSnapshot();
    CanvasSnapshot canvas = snapshot.Canvases.Single(item => item.CanvasId == canvasId);
    CanvasGraph graph = canvas.Graph ?? throw new InvalidOperationException("Canvas graph is missing.");
    CanvasNode node = graph.Nodes.Single(item => item.Id == nodeId && item.Kind == "text");
    store.SaveCanvas(canvasId, canvas.Revision, canvas.Name, canvas.AssetIds,
        graph with { Nodes = graph.Nodes.Select(item => item.Id == nodeId ? node with { Text = text } : item).ToArray() });
    Console.WriteLine(JsonSerializer.Serialize(new { nodeId, text }, json));
    return 0;
}

int SetAgentInstructions(string[] arguments)
{
    if (arguments.Length < 5) throw new ArgumentException("set-agent-instructions requires manifestPath, canvasId, agentId, instructions.");
    using ProjectStore store = ProjectStore.Open(Path.GetFullPath(arguments[1]));
    Guid canvasId = Guid.Parse(arguments[2]);
    Guid agentId = Guid.Parse(arguments[3]);
    string instructions = arguments[4];
    ProjectSnapshot snapshot = store.GetSnapshot();
    CanvasSnapshot canvas = snapshot.Canvases.Single(item => item.CanvasId == canvasId);
    CanvasGraph graph = canvas.Graph ?? throw new InvalidOperationException("Canvas graph is missing.");
    CanvasNode node = graph.Nodes.Single(item => item.Id == agentId && item.Kind == "agent" && item.Agent is not null);
    CanvasNode updated = node with
    {
        Height = Math.Max(node.Height, 600),
        Agent = node.Agent! with { Instructions = instructions },
    };
    store.SaveCanvas(canvasId, canvas.Revision, canvas.Name, canvas.AssetIds,
        graph with { Nodes = graph.Nodes.Select(item => item.Id == agentId ? updated : item).ToArray() });
    Console.WriteLine(JsonSerializer.Serialize(new { agentId, instructions, height = updated.Height }, json));
    return 0;
}

int ResetAgentSession(string[] arguments)
{
    if (arguments.Length < 4) throw new ArgumentException("reset-agent-session requires manifestPath, canvasId, agentId.");
    using ProjectStore store = ProjectStore.Open(Path.GetFullPath(arguments[1]));
    Guid canvasId = Guid.Parse(arguments[2]);
    Guid agentId = Guid.Parse(arguments[3]);
    ProjectSnapshot snapshot = store.GetSnapshot();
    CanvasSnapshot canvas = snapshot.Canvases.Single(item => item.CanvasId == canvasId);
    CanvasGraph graph = canvas.Graph ?? throw new InvalidOperationException("Canvas graph is missing.");
    CanvasNode node = graph.Nodes.Single(item => item.Id == agentId && item.Kind == "agent" && item.Agent is not null);
    CanvasNode updated = node with
    {
        Agent = node.Agent! with
        {
            Status = "idle",
            Summary = null,
            Error = null,
            SessionId = null,
            TurnId = null,
            RunId = null,
        },
    };
    store.SaveCanvas(canvasId, canvas.Revision, canvas.Name, canvas.AssetIds,
        graph with { Nodes = graph.Nodes.Select(item => item.Id == agentId ? updated : item).ToArray() });
    Console.WriteLine(JsonSerializer.Serialize(new { agentId, sessionReset = true }, json));
    return 0;
}

int SetGeneratorCount(string[] arguments)
{
    if (arguments.Length < 5) throw new ArgumentException("set-generator-count requires manifestPath, canvasId, generatorId, count.");
    using ProjectStore store = ProjectStore.Open(Path.GetFullPath(arguments[1]));
    Guid canvasId = Guid.Parse(arguments[2]);
    Guid generatorId = Guid.Parse(arguments[3]);
    int count = int.Parse(arguments[4]);
    if (count is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(arguments), "count must be 1..8");
    ProjectSnapshot snapshot = store.GetSnapshot();
    CanvasSnapshot canvas = snapshot.Canvases.Single(item => item.CanvasId == canvasId);
    CanvasGraph graph = canvas.Graph ?? throw new InvalidOperationException("Canvas graph is missing.");
    CanvasNode node = graph.Nodes.Single(item => item.Id == generatorId && item.Kind == "generator" && item.Generator is not null);
    CanvasNode updated = node with { Generator = node.Generator! with { Count = count } };
    store.SaveCanvas(canvasId, canvas.Revision, canvas.Name, canvas.AssetIds,
        graph with { Nodes = graph.Nodes.Select(item => item.Id == generatorId ? updated : item).ToArray() });
    Console.WriteLine(JsonSerializer.Serialize(new { generatorId, count }, json));
    return 0;
}

int SetGeneratorModel(string[] arguments)
{
    if (arguments.Length < 5) throw new ArgumentException("set-generator-model requires manifestPath, canvasId, generatorId, model.");
    using ProjectStore store = ProjectStore.Open(Path.GetFullPath(arguments[1]));
    Guid canvasId = Guid.Parse(arguments[2]);
    Guid generatorId = Guid.Parse(arguments[3]);
    string model = arguments[4];
    ProjectSnapshot snapshot = store.GetSnapshot();
    CanvasSnapshot canvas = snapshot.Canvases.Single(item => item.CanvasId == canvasId);
    CanvasGraph graph = canvas.Graph ?? throw new InvalidOperationException("Canvas graph is missing.");
    CanvasNode node = graph.Nodes.Single(item => item.Id == generatorId && item.Kind == "generator" && item.Generator is not null);
    CanvasNode updated = node with { Generator = node.Generator! with { Model = model } };
    store.SaveCanvas(canvasId, canvas.Revision, canvas.Name, canvas.AssetIds,
        graph with { Nodes = graph.Nodes.Select(item => item.Id == generatorId ? updated : item).ToArray() });
    Console.WriteLine(JsonSerializer.Serialize(new { generatorId, model }, json));
    return 0;
}

int ReplaceTextures(string[] arguments)
{
    if (arguments.Length < 6)
        throw new ArgumentException("replace-textures requires manifestPath, canvasId, baseColorPng, normalPng, roughnessPng.");
    using ProjectStore store = ProjectStore.Open(Path.GetFullPath(arguments[1]));
    Guid canvasId = Guid.Parse(arguments[2]);
    (string Kind, string Path)[] inputs =
    [
        ("BaseColor", Path.GetFullPath(arguments[3])),
        ("Normal", Path.GetFullPath(arguments[4])),
        ("Roughness", Path.GetFullPath(arguments[5])),
    ];
    ProjectSnapshot snapshot = store.GetSnapshot();
    CanvasSnapshot canvas = snapshot.Canvases.Single(item => item.CanvasId == canvasId);
    CanvasGraph graph = canvas.Graph ?? throw new InvalidOperationException("Canvas graph is missing.");
    var nodes = graph.Nodes.ToList();
    var assets = canvas.AssetIds.ToList();
    var replaced = new List<object>();
    foreach ((string kind, string path) in inputs)
    {
        CanvasNode node = nodes.FirstOrDefault(item => item.Kind == "asset" &&
            string.Equals(item.Title, $"{kind} 贴图", StringComparison.OrdinalIgnoreCase))!;
        if (node is null) throw new InvalidOperationException($"{kind} texture node was not found.");
        AssetSnapshot asset = store.ImportAssetWithMode(path, "image", "clone");
        int index = nodes.FindIndex(item => item.Id == node.Id);
        nodes[index] = node with { AssetId = asset.AssetId, Title = $"{kind} 贴图" };
        if (!assets.Contains(asset.AssetId)) assets.Add(asset.AssetId);
        replaced.Add(new { kind, nodeId = node.Id, assetId = asset.AssetId, asset.Name, asset.RelativePath, asset.SizeBytes });
    }
    store.SaveCanvas(canvasId, canvas.Revision, canvas.Name, [.. assets], graph with { Nodes = [.. nodes] });
    Console.WriteLine(JsonSerializer.Serialize(new { textures = replaced }, json));
    return 0;
}

int RemoveAgentResults(string[] arguments)
{
    if (arguments.Length < 4)
        throw new ArgumentException("remove-agent-results requires manifestPath, canvasId, agentId [taskType].");
    using ProjectStore store = ProjectStore.Open(Path.GetFullPath(arguments[1]));
    Guid canvasId = Guid.Parse(arguments[2]);
    Guid agentId = Guid.Parse(arguments[3]);
    string? taskType = arguments.Length > 4 ? arguments[4] : null;
    ProjectSnapshot snapshot = store.GetSnapshot();
    CanvasSnapshot canvas = snapshot.Canvases.Single(item => item.CanvasId == canvasId);
    CanvasGraph graph = canvas.Graph ?? throw new InvalidOperationException("Canvas graph is missing.");
    var connected = (graph.Edges ?? []).Where(edge => edge.From == agentId).Select(edge => edge.To).ToHashSet();
    CanvasNode[] removed = graph.Nodes.Where(node => connected.Contains(node.Id) &&
        node.AgentResult is not null &&
        (taskType is null || string.Equals(node.AgentResult.TaskType, taskType, StringComparison.Ordinal))).ToArray();
    var removedIds = removed.Select(node => node.Id).ToHashSet();
    CanvasGraph next = graph with
    {
        Nodes = graph.Nodes.Where(node => !removedIds.Contains(node.Id)).ToArray(),
        Edges = (graph.Edges ?? []).Where(edge => !removedIds.Contains(edge.From) && !removedIds.Contains(edge.To)).ToArray(),
    };
    store.SaveCanvas(canvasId, canvas.Revision, canvas.Name, canvas.AssetIds, next);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        removed = removed.Select(node => new { node.Id, node.Title, taskType = node.AgentResult?.TaskType }).ToArray(),
    }, json));
    return 0;
}

int ReplaceTaskOutput(string[] arguments)
{
    if (arguments.Length < 7)
        throw new ArgumentException("replace-task-output requires manifestPath, canvasId, oldNodeId, newTaskId, targetAgentId, title.");
    using ProjectStore store = ProjectStore.Open(Path.GetFullPath(arguments[1]));
    Guid canvasId = Guid.Parse(arguments[2]);
    Guid oldNodeId = Guid.Parse(arguments[3]);
    Guid newTaskId = Guid.Parse(arguments[4]);
    Guid targetAgentId = Guid.Parse(arguments[5]);
    string title = arguments[6];
    ProjectSnapshot snapshot = store.GetSnapshot();
    CanvasSnapshot canvas = snapshot.Canvases.Single(item => item.CanvasId == canvasId);
    CanvasGraph graph = canvas.Graph ?? throw new InvalidOperationException("Canvas graph is missing.");
    GenerationTask task = store.GetGenerationTasks(canvasId).Single(item => item.TaskId == newTaskId);
    GenerationOutput output = task.Outputs.FirstOrDefault(item => item.AssetId is not null)
        ?? throw new InvalidOperationException("Replacement task has no successful output.");
    Guid newNodeId = output.NodeId;
    var nodes = graph.Nodes.Where(node => node.Id != oldNodeId && node.Id != newNodeId).ToList();
    var edges = (graph.Edges ?? []).Where(edge => edge.From != oldNodeId && edge.To != oldNodeId &&
        edge.From != newNodeId && edge.To != newNodeId).ToList();
    nodes.Add(new CanvasNode(
        newNodeId, "task-output", output.X, output.Y, 260, 280,
        Title: title, TaskId: task.TaskId));
    if (!edges.Any(edge => edge.From == newNodeId && edge.To == targetAgentId && edge.Kind == "reference"))
        edges.Add(new CanvasEdge(newNodeId, targetAgentId, "reference"));
    var assets = canvas.AssetIds.ToList();
    if (output.AssetId is Guid assetId && !assets.Contains(assetId)) assets.Add(assetId);
    Guid[] hiddenOutputIds = graph.HiddenOutputIds
        .Append(oldNodeId)
        .Where(id => id != newNodeId)
        .Distinct()
        .ToArray();
    store.SaveCanvas(canvasId, canvas.Revision, canvas.Name, [.. assets], graph with
    {
        Nodes = [.. nodes],
        Edges = [.. edges],
        HiddenOutputIds = hiddenOutputIds,
    });
    Console.WriteLine(JsonSerializer.Serialize(new { oldNodeId, newNodeId, taskId = task.TaskId, assetId = output.AssetId, title }, json));
    return 0;
}

int PolishLayout(string[] arguments)
{
    if (arguments.Length < 4)
        throw new ArgumentException("polish-layout requires manifestPath, canvasId, mapFile.");
    using ProjectStore store = ProjectStore.Open(Path.GetFullPath(arguments[1]));
    Guid canvasId = Guid.Parse(arguments[2]);
    var map = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.GetFullPath(arguments[3])));
    Guid Id(string name) => map.GetProperty(name).GetGuid();
    ProjectSnapshot snapshot = store.GetSnapshot();
    CanvasSnapshot canvas = snapshot.Canvases.Single(item => item.CanvasId == canvasId);
    CanvasGraph graph = canvas.Graph ?? throw new InvalidOperationException("Canvas graph is missing.");
    var tasksByOutput = store.GetGenerationTasks(canvasId)
        .SelectMany(task => task.Outputs.Select(output => (Task: task, Output: output)))
        .GroupBy(entry => entry.Output.NodeId)
        .ToDictionary(group => group.Key, group => group.First());
    CanvasNode batchAgent = graph.Nodes.FirstOrDefault(node => node.Id == Id("batchAgentId"))!;
    var batchNames = (batchAgent?.Agent?.BatchItems ?? [])
        .GroupBy(item => item.Code, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.OrdinalIgnoreCase);
    var nodes = graph.Nodes.ToList();
    var moduleNodes = nodes
        .Where(node => node.Kind == "task-output" && tasksByOutput.TryGetValue(node.Id, out var entry) &&
            entry.Task.GeneratorId == Id("moduleGenId"))
        .Select(node =>
        {
            int slot = ModuleSlot(node, tasksByOutput[node.Id].Output);
            return (Node: node, Slot: slot, Output: tasksByOutput[node.Id].Output);
        })
        .OrderBy(item => item.Slot)
        .ToArray();
    foreach (var module in moduleNodes)
    {
        string code = $"A{module.Slot + 1:00}";
        string name = batchNames.TryGetValue(code, out string? known) ? known : $"模块 {module.Slot + 1}";
        Set(module.Node, 760 + module.Slot * 286, 720, 260, 280, title: $"{code} {name}图");
    }
    var overallNodes = nodes
        .Where(node => node.Kind == "task-output" && tasksByOutput.TryGetValue(node.Id, out var entry) &&
            entry.Task.GeneratorId == Id("overallGenId") && entry.Output.AssetId is not null)
        .OrderByDescending(node => tasksByOutput[node.Id].Task.UpdatedAt)
        .ToArray();
    foreach (CanvasNode node in overallNodes)
        Set(node, 760, 20, 260, 280, title: "整体建筑图");
    foreach (CanvasNode node in nodes.Where(node => node.Kind == "task-output" &&
        tasksByOutput.TryGetValue(node.Id, out var entry) && entry.Task.GeneratorId == Id("mvGenId")).ToArray())
        Set(node, -5000, -5000, node.Width, node.Height);
    int textureIndex = 0;
    foreach (CanvasNode node in nodes.Where(node => node.Kind == "asset" && node.Title is not null &&
        (node.Title.StartsWith("BaseColor", StringComparison.OrdinalIgnoreCase) ||
         node.Title.StartsWith("Normal", StringComparison.OrdinalIgnoreCase) ||
         node.Title.StartsWith("Roughness", StringComparison.OrdinalIgnoreCase))).ToArray())
        Set(node, 40 + textureIndex++ * 260, 1120, 220, 170);
    int batchResultIndex = 0;
    foreach (CanvasNode node in nodes.Where(node => node.AgentResult?.TaskType == "blender_model")
        .OrderBy(node => node.Title, StringComparer.OrdinalIgnoreCase).ToArray())
        Set(node, 2092, 700 + batchResultIndex++ * 384, 260, 360);
    int materialResultIndex = 0;
    foreach (CanvasNode node in nodes.Where(node => node.AgentResult?.TaskType == "material")
        .OrderBy(node => node.Title, StringComparer.OrdinalIgnoreCase).ToArray())
        Set(node, 452 + materialResultIndex++ * 284, 1380, 260, 360);
    foreach (CanvasNode node in nodes.Where(node => node.AgentResult?.TaskType == "assembly").ToArray())
        Set(node, 452, 2020, 260, 360);
    foreach (CanvasNode node in nodes.Where(node => node.AgentResult?.TaskType == "acceptance").ToArray())
        Set(node, 1312, 2020, 276, 460);
    SetKnown(Id("overallTextId"), 40, 60, 300, 160);
    SetKnown(Id("overallGenId"), 380, 40, 316, 252);
    SetKnown(Id("mvTextId"), 40, 360, 300, 155);
    SetKnown(Id("mvGenId"), 380, 310, 368, 392);
    SetKnown(Id("mvNodeId"), 800, 330, 480, 372);
    SetKnown(Id("moduleTextId"), 40, 760, 320, 240);
    SetKnown(Id("moduleGenId"), 400, 720, 316, 252);
    SetKnown(Id("batchAgentId"), 1680, 700, 340, 600);
    SetKnown(Id("materialAgentId"), 40, 1380, 340, 600);
    SetKnown(Id("assemblyAgentId"), 40, 2020, 340, 600);
    SetKnown(Id("acceptanceAgentId"), 900, 2020, 340, 600);
    store.SaveCanvas(canvasId, canvas.Revision, canvas.Name, canvas.AssetIds, graph with
    {
        Viewport = new CanvasViewport(0, 0, 0.28),
        Nodes = [.. nodes],
    });
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        modules = moduleNodes.Select(item => new { nodeId = item.Node.Id, slot = item.Slot }).ToArray(),
        viewport = new { x = 0, y = 0, zoom = 0.28 },
    }, json));
    return 0;

    void SetKnown(Guid id, double x, double y, double width, double height)
    {
        CanvasNode? node = nodes.FirstOrDefault(item => item.Id == id);
        if (node is not null) Set(node, x, y, width, height);
    }

    void Set(CanvasNode node, double x, double y, double width, double height, string? title = null)
    {
        int index = nodes.FindIndex(item => item.Id == node.Id);
        if (index < 0) return;
        nodes[index] = node with
        {
            X = x,
            Y = y,
            Width = width,
            Height = height,
            Title = title ?? node.Title,
        };
    }

    static int ModuleSlot(CanvasNode node, GenerationOutput output)
    {
        string? title = node.Title;
        if (!string.IsNullOrWhiteSpace(title))
        {
            var direct = System.Text.RegularExpressions.Regex.Match(title, @"^A(\d{2,4})\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (direct.Success && int.TryParse(direct.Groups[1].Value, out int code)) return Math.Max(0, code - 1);
            var legacy = System.Text.RegularExpressions.Regex.Match(title, @"(\d+)$");
            if (legacy.Success && int.TryParse(legacy.Groups[1].Value, out int legacyIndex)) return Math.Max(0, legacyIndex - 1);
        }
        return Math.Clamp(output.OutputIndex ?? 0, 0, 7);
    }
}

int Inspect(string[] arguments)
{
    if (arguments.Length < 2) throw new ArgumentException("inspect requires manifestPath [outputFile].");
    string manifestPath = Path.GetFullPath(arguments[1]);
    string? outputFile = arguments.Length > 2 ? Path.GetFullPath(arguments[2]) : null;
    using ProjectStore store = ProjectStore.Open(manifestPath);
    ProjectSnapshot snapshot = store.GetSnapshot();
    var result = new
    {
        project = new { snapshot.ProjectId, snapshot.Name, snapshot.ManifestPath },
        canvases = snapshot.Canvases.Select(canvas => new
        {
            canvas.CanvasId,
            canvas.Name,
            canvas.Revision,
            nodes = (canvas.Graph?.Nodes ?? []).Select(node => new
            {
                id = node.Id,
                kind = node.Kind,
                title = node.Title,
                x = node.X,
                y = node.Y,
                width = node.Width,
                height = node.Height,
                text = node.Text,
                assetId = node.AssetId,
                taskId = node.TaskId,
                multiView = node.MultiView,
                generator = node.Generator,
                agent = node.Agent is null ? null : new
                {
                    taskType = node.Agent.TaskType,
                    status = node.Agent.Status,
                    channelId = node.Agent.ChannelId,
                    modelId = node.Agent.ModelId,
                    instructions = node.Agent.Instructions,
                    summary = node.Agent.Summary,
                    runId = node.Agent.RunId,
                    internalManifestId = node.Agent.InternalManifestId,
                    batchItems = node.Agent.BatchItems,
                },
                agentResult = node.AgentResult,
            }).ToArray(),
            edges = canvas.Graph?.Edges ?? [],
            tasks = store.GetGenerationTasks(canvas.CanvasId).Select(task => new
            {
                taskId = task.TaskId,
                status = task.Status,
                category = task.Settings.Category,
                model = task.Settings.Model,
                provider = task.Provider?.Name,
                estimatedCost = task.EstimatedCost,
                actualCost = task.ActualCost,
                outputs = task.Outputs.Select(output => new
                {
                    nodeId = output.NodeId,
                    assetId = output.AssetId,
                    status = output.Status,
                    label = output.Label,
                    targetSlot = output.TargetSlot,
                }),
            }).ToArray(),
            blenderTasks = store.ListBlenderModelingTasks(canvas.CanvasId, null, null, 200).Tasks,
        }).ToArray(),
        assets = snapshot.Assets,
    };
    string text = JsonSerializer.Serialize(result, json);
    if (outputFile is not null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputFile)!);
        File.WriteAllText(outputFile, text);
    }
    Console.WriteLine(text);
    return 0;
}
