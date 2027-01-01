using System.Reflection;
using System.Text.Json;
using Apeiform.Backend.Agents;
using Apeiform.Backend.Blender;
using Apeiform.Backend.Mcp;
using Apeiform.Contracts;
using Apeiform.Storage;

if (!args.Contains("--confirm-synthetic-blender", StringComparer.Ordinal))
{
    Console.Error.WriteLine("Refusing to run Blender synthetic verification without --confirm-synthetic-blender.");
    return 2;
}

string tempRoot = Path.Combine(Path.GetTempPath(), $"apeiform-v069-blender-{Guid.NewGuid():N}");
string projectDir = Path.Combine(tempRoot, "project");
string dataDir = Path.Combine(tempRoot, "data");
try
{
    Directory.CreateDirectory(tempRoot);
    Directory.CreateDirectory(dataDir);
    string manifestPath;
    Guid canvasId;
    Guid agentNodeId = Guid.NewGuid();
    Guid manifestId;
    ManifestItem itemA;
    ManifestItem itemB;

    using (ProjectStore store = ProjectStore.Create(projectDir, "v069-blender-synthetic"))
    {
        store.CreateCanvas("Blender Synthetic");
        ProjectSnapshot initial = store.GetSnapshot();
        CanvasSnapshot canvas = initial.Canvases.Single(item => item.Name == "Blender Synthetic");
        manifestPath = initial.ManifestPath;
        canvasId = canvas.CanvasId;
        ManifestDocument manifest = store.CreateManifest(
            "内部建模数据", canvasId, 0.25, "blender", "synthetic", "agent");
        manifestId = manifest.ManifestId;
        itemA = store.CreateManifestItem(manifestId, new ManifestItemInput(
            Code: "A01", Name: "Source A", Category: "A",
            Dimensions: new ManifestDimensions(0.5, 0.5, 0.5, "m"),
            Pivot: new ManifestPivot("bottom_center"),
            Source: new ManifestSourceInfo("custom_modeling", "synthetic"),
            Status: "modeling"), source: "agent", changeNote: "synthetic");
        itemB = store.CreateManifestItem(manifestId, new ManifestItemInput(
            Code: "B01", Name: "Source B", Category: "B",
            Dimensions: new ManifestDimensions(0.3, 0.3, 0.3, "m"),
            Pivot: new ManifestPivot("bottom_center"),
            Source: new ManifestSourceInfo("custom_modeling", "synthetic"),
            Status: "modeling"), source: "agent", changeNote: "synthetic");
    }

    var blender = new BlenderModelingService(dataDir);
    BlenderRunModelingResult modelA = await blender.RunModelingAsync(new BlenderRunModelingRequest(
        ManifestPath: manifestPath,
        ManifestId: manifestId,
        CanvasId: canvasId,
        ItemId: itemA.ItemId,
        TemplateType: "box_block",
        ExportFormat: "glb",
        WriteBackManifest: false), actorSource: "ui");
    BlenderRunModelingResult modelB = await blender.RunModelingAsync(new BlenderRunModelingRequest(
        ManifestPath: manifestPath,
        ManifestId: manifestId,
        CanvasId: canvasId,
        ItemId: itemB.ItemId,
        TemplateType: "box_block",
        ExportFormat: "glb",
        WriteBackManifest: false), actorSource: "ui");
    if (modelA.ExportedAsset is null || modelB.ExportedAsset is null)
        throw new InvalidOperationException("Synthetic source models were not imported.");

    string pngPath = Path.Combine(tempRoot, "synthetic-texture.png");
    File.WriteAllBytes(pngPath, Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
    AssetSnapshot baseColor;
    AssetSnapshot normal;
    AssetSnapshot roughness;
    using (ProjectStore store = ProjectStore.Open(manifestPath))
    {
        baseColor = store.ImportAssetWithMode(pngPath, "image");
        normal = store.ImportAssetWithMode(pngPath, "image");
        roughness = store.ImportAssetWithMode(pngPath, "image");
        ProjectSnapshot snap = store.GetSnapshot();
        CanvasSnapshot canvas = snap.Canvases.Single(item => item.CanvasId == canvasId);
        Guid agentRunId = Guid.NewGuid();
        var nodes = new[]
        {
            new CanvasNode(Guid.NewGuid(), "asset", 80, 100, 220, 170, Title: "源模型 A", AssetId: modelA.ExportedAsset.AssetId),
            new CanvasNode(Guid.NewGuid(), "asset", 80, 300, 220, 170, Title: "源模型 B", AssetId: modelB.ExportedAsset.AssetId),
            new CanvasNode(agentNodeId, "agent", 420, 160, 340, 376, Title: "合成 Agent",
                Agent: new AgentTaskData("assembly", "synthetic", "codex", "gpt-6-luna", "idle", 0, RunId: agentRunId)),
        };
        var graph = new CanvasGraph(
            new CanvasViewport(0, 0, 1),
            nodes,
            [],
            "all",
            [new CanvasEdge(nodes[0].Id, agentNodeId, "reference"), new CanvasEdge(nodes[1].Id, agentNodeId, "reference")]);
        store.SaveCanvas(canvasId, canvas.Revision, canvas.Name,
            [modelA.ExportedAsset.AssetId, modelB.ExportedAsset.AssetId], graph);
    }

    Guid sessionId;
    using (ProjectStore store = ProjectStore.Open(manifestPath))
        sessionId = store.CreateAgentSession("synthetic-agent", canvasId, "codex", "CodexAppServer", "Codex",
            "gpt-6-luna", "auto-safe").SessionId;

    await using var agents = new AgentSessionManager(dataDirectory: dataDir);
    var executorCtor = typeof(McpToolExecutor).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
        .Single(ctor => ctor.GetParameters().Length == 3);
    var executor = (McpToolExecutor)executorCtor.Invoke([agents, null, blender]);
    var grantCtor = typeof(McpSessionGrant).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
        .Single(ctor => ctor.GetParameters().Length == 10);
    var grant = (McpSessionGrant)grantCtor.Invoke([
        "synthetic-token", new byte[32], manifestPath, "v069-blender-synthetic", sessionId,
        "codex", (Guid?)canvasId, "auto-safe", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1),
    ]);

    Guid assemblyRunId = Guid.NewGuid();
    JsonElement assemblyArgs = JsonSerializer.SerializeToElement(new
    {
        canvasId,
        agentNodeId,
        agentRunId = assemblyRunId,
        parts = new[]
        {
            new { assetId = modelA.ExportedAsset.AssetId, position = new[] { 0.0, 0.0, 0.0 }, rotationDeg = new[] { 0.0, 0.0, 0.0 }, scale = new[] { 1.0, 1.0, 1.0 } },
            new { assetId = modelB.ExportedAsset.AssetId, position = new[] { 0.8, 0.0, 0.0 }, rotationDeg = new[] { 0.0, 0.0, 0.0 }, scale = new[] { 1.0, 1.0, 1.0 } },
        },
        referenceNote = "两个方块并排",
        exportFormat = "glb",
        resultTitle = "合成组装结果",
    });
    McpToolCallResponse assemblyResponse = await executor.ExecuteAsync(
        grant, new McpToolCallRequest("apeiform_blender_assemble_models", assemblyArgs), null, CancellationToken.None);
    if (!assemblyResponse.Ok)
        throw new InvalidOperationException($"Assembly tool failed: {assemblyResponse.ErrorCode} {assemblyResponse.ErrorMessage}");

    using (ProjectStore store = ProjectStore.Open(manifestPath))
    {
        CanvasGraph graph = store.GetSnapshot().Canvases.Single(c => c.CanvasId == canvasId).Graph!;
        CanvasNode? output = graph.Nodes.FirstOrDefault(node =>
            node.AgentResult?.TaskType == "assembly" && node.AssetId is not null);
        if (output is null || !(graph.Edges ?? []).Any(edge => edge.From == agentNodeId && edge.To == output.Id))
            throw new InvalidOperationException("Assembly result node or Agent edge was not created.");
        BlenderModelingTaskRecord task = store.ListBlenderModelingTasks(canvasId, null, null, 20).Tasks
            .Single(item => item.TemplateType == "assembly" && item.ItemCode == assemblyRunId.ToString("N"));
        if (task.Status != "succeeded" || task.ExportedAssetId is null)
            throw new InvalidOperationException("Assembly task record did not succeed.");
    }

    Guid materialRunId = Guid.NewGuid();
    JsonElement materialArgs = JsonSerializer.SerializeToElement(new
    {
        canvasId,
        agentNodeId,
        agentRunId = materialRunId,
        sourceModelAssetId = modelA.ExportedAsset.AssetId,
        prompt = "synthetic stone material",
        textureAssets = new[]
        {
            new { kind = "baseColor", assetId = baseColor.AssetId },
            new { kind = "normal", assetId = normal.AssetId },
            new { kind = "roughness", assetId = roughness.AssetId },
        },
        exportFormat = "glb",
        resultTitle = "合成材质结果",
    });
    McpToolCallResponse materialResponse = await executor.ExecuteAsync(
        grant, new McpToolCallRequest("apeiform_blender_apply_materials", materialArgs), null, CancellationToken.None);
    if (!materialResponse.Ok)
        throw new InvalidOperationException($"Material tool failed: {materialResponse.ErrorCode} {materialResponse.ErrorMessage}");

    using (ProjectStore store = ProjectStore.Open(manifestPath))
    {
        CanvasGraph graph = store.GetSnapshot().Canvases.Single(c => c.CanvasId == canvasId).Graph!;
        CanvasNode? modelNode = graph.Nodes.FirstOrDefault(node =>
            node.AgentResult?.TaskType == "material" && node.AssetId is not null);
        if (modelNode is null)
            throw new InvalidOperationException("Material result model node was not created.");
        CanvasNode[] textureNodes = graph.Nodes.Where(node =>
            node.Kind == "asset" && node.AssetId is Guid id &&
            (id == baseColor.AssetId || id == normal.AssetId || id == roughness.AssetId)).ToArray();
        if (textureNodes.Length != 3 ||
            !textureNodes.All(node => (graph.Edges ?? []).Any(edge => edge.From == agentNodeId && edge.To == node.Id)) ||
            !textureNodes.All(node => (graph.Edges ?? []).Any(edge => edge.From == node.Id && edge.To == modelNode.Id)))
            throw new InvalidOperationException("Material texture node group was not connected to Agent and model.");
        BlenderModelingTaskRecord task = store.ListBlenderModelingTasks(canvasId, null, null, 20).Tasks
            .Single(item => item.TemplateType == "material" && item.ItemCode == materialRunId.ToString("N"));
        if (task.Status != "succeeded" || task.ExportedAssetId is null)
            throw new InvalidOperationException("Material task record did not succeed.");
    }

    Console.WriteLine("BLENDER_SYNTHETIC_PASS");
    Console.WriteLine("assembly=2 real GLB sources -> Blender -> imported model asset -> Agent-linked model node");
    Console.WriteLine("material=3 synthetic texture assets -> Blender Principled BSDF -> imported model asset -> texture node group + Agent-linked model node");
    return 0;
}
finally
{
    if (Directory.Exists(tempRoot))
        Directory.Delete(tempRoot, recursive: true);
}
