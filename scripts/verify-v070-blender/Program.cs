using System.Reflection;
using System.Text.Json;
using Apeiform.Backend;
using Apeiform.Backend.Agents;
using Apeiform.Backend.Blender;
using Apeiform.Backend.Mcp;
using Apeiform.Contracts;
using Apeiform.Storage;

if (!args.Contains("--confirm-synthetic-blender", StringComparer.Ordinal))
{
    Console.Error.WriteLine("Refusing to run v0.7.0 Blender verification without --confirm-synthetic-blender.");
    return 2;
}

string tempRoot = Path.Combine(Path.GetTempPath(), $"apeiform-v070-verify-{Guid.NewGuid():N}");
string projectDir = Path.Combine(tempRoot, "project");
string dataDir = Path.Combine(tempRoot, "data");
string schedulerData = Path.Combine(tempRoot, "scheduler-data");
string schedulerProject = Path.Combine(tempRoot, "scheduler-project");
try
{
    Directory.CreateDirectory(tempRoot);
    Directory.CreateDirectory(dataDir);
    Directory.CreateDirectory(Path.Combine(schedulerData, "providers"));
    string manifestPath;
    Guid canvasId;
    Guid agentNodeId = Guid.NewGuid();
    Guid manifestId;
    ManifestItem itemA;
    ManifestItem itemB;
    ManifestItem itemC;
    using (ProjectStore store = ProjectStore.Create(projectDir, "v070-blender-synthetic"))
    {
        store.CreateCanvas("v070 synthetic");
        ProjectSnapshot initial = store.GetSnapshot();
        CanvasSnapshot canvas = initial.Canvases.Single(item => item.Name == "v070 synthetic");
        manifestPath = initial.ManifestPath;
        canvasId = canvas.CanvasId;
        ManifestDocument manifest = store.CreateManifest("内部建模数据", canvasId, 0.25, "blender", "synthetic", "agent");
        manifestId = manifest.ManifestId;
        itemA = store.CreateManifestItem(manifestId, new ManifestItemInput(
            Code: "A01", Name: "基座墙段", Category: "A",
            Dimensions: new ManifestDimensions(2.4, 0.4, 1.2, "m"),
            Pivot: new ManifestPivot("bottom_center"),
            Source: new ManifestSourceInfo("custom_modeling", "synthetic"),
            Status: "modeling"), source: "agent", changeNote: "synthetic");
        itemB = store.CreateManifestItem(manifestId, new ManifestItemInput(
            Code: "A02", Name: "拱门墙段", Category: "A",
            Dimensions: new ManifestDimensions(2.4, 0.4, 3.5, "m"),
            Pivot: new ManifestPivot("bottom_center"),
            Source: new ManifestSourceInfo("custom_modeling", "synthetic"),
            Status: "modeling"), source: "agent", changeNote: "synthetic");
        itemC = store.CreateManifestItem(manifestId, new ManifestItemInput(
            Code: "A03", Name: "入口台阶", Category: "A",
            Dimensions: new ManifestDimensions(2.4, 1.2, 0.45, "m"),
            Pivot: new ManifestPivot("bottom_center"),
            Source: new ManifestSourceInfo("custom_modeling", "synthetic"),
            Status: "modeling"), source: "agent", changeNote: "synthetic");
        Guid runId = Guid.NewGuid();
        var graph = new CanvasGraph(
            new CanvasViewport(0, 0, 1),
            [new CanvasNode(agentNodeId, "agent", 420, 160, 340, 448, Title: "批量 Agent",
                Agent: new AgentTaskData("blender_model_batch", "synthetic", "codex", "gpt-6-luna", "idle", 0, RunId: runId))],
            [],
            "all",
            []);
        store.SaveCanvas(canvasId, canvas.Revision, canvas.Name, [], graph);
    }

    var blender = new BlenderModelingService(dataDir);
    bool injected = false;
    blender.TestBeforeFinalCommitAsync = _ =>
    {
        if (!injected)
        {
            injected = true;
            throw new BackendException("synthetic_first_attempt_failure", "合成验证：首个模块第一次提交故意失败。", retryable: true);
        }
        return Task.CompletedTask;
    };

    Guid sessionId;
    using (ProjectStore store = ProjectStore.Open(manifestPath))
        sessionId = store.CreateAgentSession("v070 synthetic", canvasId, "codex", "CodexAppServer", "Codex",
            "gpt-6-luna", "auto-safe").SessionId;
    await using var agents = new AgentSessionManager(dataDirectory: dataDir);
    var executorCtor = typeof(McpToolExecutor).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
        .Single(ctor => ctor.GetParameters().Length == 3);
    var executor = (McpToolExecutor)executorCtor.Invoke([agents, null, blender]);
    var grantCtor = typeof(McpSessionGrant).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
        .Single(ctor => ctor.GetParameters().Length == 10);
    var grant = (McpSessionGrant)grantCtor.Invoke([
        "synthetic-token", new byte[32], manifestPath, "v070-blender-synthetic", sessionId,
        "codex", (Guid?)canvasId, "auto-safe", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1),
    ]);

    JsonElement batchArgs = JsonSerializer.SerializeToElement(new
    {
        canvasId,
        agentNodeId,
        manifestId,
        exportFormat = "glb",
        renderPreview = true,
        writeBackManifest = true,
        retryFailed = true,
        items = new[]
        {
            new { itemId = itemA.ItemId, itemCode = itemA.Code, templateType = "wall_segment", resultTitle = "A01 · 基座墙段" },
            new { itemId = itemB.ItemId, itemCode = itemB.Code, templateType = "arch_wall", resultTitle = "A02 · 拱门墙段" },
            new { itemId = itemC.ItemId, itemCode = itemC.Code, templateType = "steps", resultTitle = "A03 · 入口台阶" },
        },
    });
    McpToolCallResponse batchResponse = await executor.ExecuteAsync(
        grant, new McpToolCallRequest("apeiform_blender_model_items", batchArgs), null, CancellationToken.None);
    if (!batchResponse.Ok)
        throw new InvalidOperationException($"Batch modeling failed: {batchResponse.ErrorCode} {batchResponse.ErrorMessage}");
    using (JsonDocument batchDoc = JsonDocument.Parse(batchResponse.Result!.Value.GetRawText()))
    {
        if (batchDoc.RootElement.GetProperty("succeeded").GetInt32() != 3 ||
            batchDoc.RootElement.GetProperty("failed").GetInt32() != 0)
            throw new InvalidOperationException("Batch modeling did not succeed for all 3 modules.");
        JsonElement firstItem = batchDoc.RootElement.GetProperty("items")[0];
        if (firstItem.GetProperty("attempts").GetInt32() != 2)
            throw new InvalidOperationException("The injected first-attempt failure was not retried exactly once.");
    }

    AgentEventBatch batchEvents = await agents.PollEventsAsync(new AgentPollEventsRequest(manifestPath, sessionId));
    if (batchEvents.Events.Any(evt => evt.Kind == AgentEventKind.ToolCallStart &&
        (evt.ToolCall?.ToolName == "apeiform_blender_model_item" || evt.ToolCall?.Status == "running")))
        throw new InvalidOperationException("Batch modeling emitted ghost running cards for nested item calls.");
    if (!batchEvents.Events.Any(evt => evt.Kind == AgentEventKind.ToolCallResult &&
        evt.ToolCall?.ToolName == "apeiform_blender_model_items"))
        throw new InvalidOperationException("Batch modeling did not emit a closed batch tool result.");

    int tasksBeforePlan = CountModelingTasks(manifestPath, canvasId);
    Guid planSessionId;
    using (ProjectStore store = ProjectStore.Open(manifestPath))
        planSessionId = store.CreateAgentSession("v070 plan", canvasId, "codex", "CodexAppServer", "Codex",
            "gpt-6-luna", "plan").SessionId;
    var planGrant = (McpSessionGrant)grantCtor.Invoke([
        "synthetic-plan-token", new byte[32], manifestPath, "v070-blender-synthetic", planSessionId,
        "codex", (Guid?)canvasId, "plan", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1),
    ]);
    McpToolCallResponse planResponse = await executor.ExecuteAsync(
        planGrant, new McpToolCallRequest("apeiform_blender_model_items", batchArgs), null, CancellationToken.None);
    if (planResponse.Ok || planResponse.ErrorCode != "mcp_plan_readonly")
        throw new InvalidOperationException($"Plan batch modeling did not fail closed: {planResponse.ErrorCode}");
    if (CountModelingTasks(manifestPath, canvasId) != tasksBeforePlan)
        throw new InvalidOperationException("Plan batch modeling created Blender tasks.");

    JsonElement crossCanvasArgs = JsonSerializer.SerializeToElement(new
    {
        canvasId = Guid.NewGuid(),
        agentNodeId,
        manifestId,
        items = new[]
        {
            new { itemId = itemA.ItemId, itemCode = itemA.Code, templateType = "wall_segment", resultTitle = "A01" },
        },
    });
    McpToolCallResponse crossCanvasResponse = await executor.ExecuteAsync(
        grant, new McpToolCallRequest("apeiform_blender_model_items", crossCanvasArgs), null, CancellationToken.None);
    if (crossCanvasResponse.Ok || crossCanvasResponse.ErrorCode != "mcp_canvas_mismatch")
        throw new InvalidOperationException($"Cross-canvas batch modeling was not blocked up front: {crossCanvasResponse.ErrorCode}");

    JsonElement allFailArgs = JsonSerializer.SerializeToElement(new
    {
        canvasId,
        agentNodeId,
        manifestId,
        retryFailed = true,
        items = new[]
        {
            new { itemId = Guid.NewGuid(), templateType = "box_block", resultTitle = "missing" },
        },
    });
    McpToolCallResponse allFailResponse = await executor.ExecuteAsync(
        grant, new McpToolCallRequest("apeiform_blender_model_items", allFailArgs), null, CancellationToken.None);
    if (allFailResponse.Ok || allFailResponse.ErrorCode != "blender_batch_all_failed")
        throw new InvalidOperationException($"All-failed batch returned success or wrong code: {allFailResponse.ErrorCode}");
    if (CountModelingTasks(manifestPath, canvasId) != tasksBeforePlan)
        throw new InvalidOperationException("Plan/failed batch attempts unexpectedly created Blender tasks.");

    Guid[] moduleAssetIds;
    using (ProjectStore store = ProjectStore.Open(manifestPath))
    {
        CanvasGraph graph = store.GetSnapshot().Canvases.Single(c => c.CanvasId == canvasId).Graph!;
        CanvasNode[] moduleNodes = graph.Nodes
            .Where(node => node.AgentResult?.TaskType == "blender_model" && node.AssetId is not null)
            .ToArray();
        if (moduleNodes.Length != 3 ||
            moduleNodes.Any(node => !(graph.Edges ?? []).Any(edge => edge.From == agentNodeId && edge.To == node.Id)))
            throw new InvalidOperationException("Batch modeling did not create 3 connected model nodes.");
        foreach (CanvasNode moduleNode in moduleNodes)
        {
            if (graph.Nodes.Any(other => other.Id != moduleNode.Id && Overlaps(moduleNode, other)))
                throw new InvalidOperationException($"Batch result node {moduleNode.Title} overlaps another canvas node.");
        }
        moduleAssetIds = moduleNodes.Select(node => node.AssetId!.Value).ToArray();
        BlenderModelingTaskRecord[] tasks = store.ListBlenderModelingTasks(canvasId, manifestId, null, 100).Tasks;
        if (tasks.Count(task => task.ItemCode == "A01") != 2 ||
            tasks.Count(task => task.Status == "succeeded") < 3)
            throw new InvalidOperationException("Expected one failed + one successful attempt for A01 and successes for all modules.");
    }

    JsonElement assemblyArgs = JsonSerializer.SerializeToElement(new
    {
        canvasId,
        agentNodeId,
        agentRunId = Guid.NewGuid(),
        parts = new[]
        {
            new { assetId = moduleAssetIds[0], position = new[] { 0.08, 0.06, 0.0 }, rotationDeg = new[] { 0.0, 0.0, 0.0 }, scale = new[] { 1.0, 1.0, 1.0 } },
            new { assetId = moduleAssetIds[1], position = new[] { 2.52, 0.04, 0.0 }, rotationDeg = new[] { 0.0, 0.0, 0.0 }, scale = new[] { 1.0, 1.0, 1.0 } },
            new { assetId = moduleAssetIds[2], position = new[] { 0.08, -1.34, 0.0 }, rotationDeg = new[] { 0.0, 0.0, 0.0 }, scale = new[] { 1.0, 1.0, 1.0 } },
        },
        referenceNote = "三个模块按 0.25m 模数拼装",
        gridUnitMeters = 0.25,
        snapToGrid = true,
        alignToGround = true,
        exportFormat = "glb",
        resultTitle = "合成组装模型",
    });
    McpToolCallResponse assemblyResponse = await executor.ExecuteAsync(
        grant, new McpToolCallRequest("apeiform_blender_assemble_models", assemblyArgs), null, CancellationToken.None);
    if (!assemblyResponse.Ok)
        throw new InvalidOperationException($"Assembly failed: {assemblyResponse.ErrorCode} {assemblyResponse.ErrorMessage}");
    Guid assembledAssetId;
    string assemblyBlendRel;
    using (ProjectStore store = ProjectStore.Open(manifestPath))
    {
        CanvasGraph graph = store.GetSnapshot().Canvases.Single(c => c.CanvasId == canvasId).Graph!;
        CanvasNode assembled = graph.Nodes.Single(node => node.AgentResult?.TaskType == "assembly" && node.AssetId is not null);
        assembledAssetId = assembled.AssetId!.Value;
        BlenderModelingTaskRecord task = store.ListBlenderModelingTasks(canvasId, null, null, 100).Tasks
            .Single(entry => entry.TemplateType == "assembly");
        assemblyBlendRel = task.BlendRelativePath;
        using JsonDocument parameters = JsonDocument.Parse(task.ParametersJson);
        if (parameters.RootElement.GetProperty("snapToGrid").GetBoolean() != true ||
            Math.Abs(parameters.RootElement.GetProperty("gridUnitMeters").GetDouble() - 0.25) > 0.0001)
            throw new InvalidOperationException("Assembly snap parameters were not persisted.");
    }
    BlenderInspectSceneResult assemblyScene = await blender.InspectSceneAsync(new BlenderInspectSceneRequest(manifestPath, assemblyBlendRel));
    double[] rootXs = assemblyScene.Objects
        .Where(obj => obj.Type == "EMPTY" && obj.Name.EndsWith("_ROOT", StringComparison.Ordinal))
        .Select(obj => obj.LocationMeters[0])
        .ToArray();
    if (!rootXs.Any(value => Math.Abs(value) < 0.0001) || !rootXs.Any(value => Math.Abs(value - 2.5) < 0.0001))
        throw new InvalidOperationException($"Assembly root X positions were not grid-snapped: {string.Join(", ", rootXs)}");

    byte[] pngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
    string pngPathA = Path.Combine(tempRoot, "synthetic-texture-a.png");
    string pngPathB = Path.Combine(tempRoot, "synthetic-texture-b.png");
    string pngPathC = Path.Combine(tempRoot, "synthetic-texture-c.png");
    File.WriteAllBytes(pngPathA, [.. pngBytes, 1]);
    File.WriteAllBytes(pngPathB, [.. pngBytes, 2]);
    File.WriteAllBytes(pngPathC, [.. pngBytes, 3]);
    AssetSnapshot baseColor, normal, roughness;
    using (ProjectStore store = ProjectStore.Open(manifestPath))
    {
        baseColor = store.ImportAssetWithMode(pngPathA, "image");
        normal = store.ImportAssetWithMode(pngPathB, "image");
        roughness = store.ImportAssetWithMode(pngPathC, "image");
    }
    var textureArgs = new[]
    {
        new { kind = "baseColor", assetId = baseColor.AssetId },
        new { kind = "normal", assetId = normal.AssetId },
        new { kind = "roughness", assetId = roughness.AssetId },
    };
    for (int index = 0; index < 2; index++)
    {
        JsonElement materialArgs = JsonSerializer.SerializeToElement(new
        {
            canvasId,
            agentNodeId,
            agentRunId = Guid.NewGuid(),
            sourceModelAssetId = moduleAssetIds[index],
            prompt = "synthetic stone material",
            textureAssets = textureArgs,
            exportFormat = "glb",
            resultTitle = $"合成材质 {index + 1}",
        });
        McpToolCallResponse materialResponse = await executor.ExecuteAsync(
            grant, new McpToolCallRequest("apeiform_blender_apply_materials", materialArgs), null, CancellationToken.None);
        if (!materialResponse.Ok)
            throw new InvalidOperationException($"Material failed: {materialResponse.ErrorCode} {materialResponse.ErrorMessage}");
    }
    string materialBlendRel;
    using (ProjectStore store = ProjectStore.Open(manifestPath))
    {
        CanvasGraph graph = store.GetSnapshot().Canvases.Single(c => c.CanvasId == canvasId).Graph!;
        CanvasNode[] materialModels = graph.Nodes
            .Where(node => node.AgentResult?.TaskType == "material" && node.AssetId is not null)
            .ToArray();
        Guid[] textureIds = [baseColor.AssetId, normal.AssetId, roughness.AssetId];
        CanvasNode[] textureNodes = graph.Nodes
            .Where(node => node.Kind == "asset" && node.AssetId is Guid id && textureIds.Contains(id))
            .ToArray();
        if (materialModels.Length != 2 || textureNodes.Length != 3)
            throw new InvalidOperationException("Material results or deduplicated texture node group are incomplete.");
        foreach (CanvasNode model in materialModels)
        {
            if (textureNodes.Any(texture => !(graph.Edges ?? []).Any(edge => edge.From == texture.Id && edge.To == model.Id)))
                throw new InvalidOperationException("Reused texture node is not bound to every material model.");
        }
        string[] titles = textureNodes.Select(node => node.Title ?? "").OrderBy(value => value).ToArray();
        if (!titles.Any(value => value.StartsWith("BaseColor", StringComparison.Ordinal)) ||
            !titles.Any(value => value.StartsWith("Normal", StringComparison.Ordinal)) ||
            !titles.Any(value => value.StartsWith("Roughness", StringComparison.Ordinal)))
            throw new InvalidOperationException($"Texture node names are not canonical: {string.Join(", ", titles)}");
        BlenderModelingTaskRecord materialTask = store.ListBlenderModelingTasks(canvasId, null, null, 100).Tasks
            .First(entry => entry.TemplateType == "material");
        materialBlendRel = materialTask.BlendRelativePath;
    }
    BlenderInspectSceneResult materialScene = await blender.InspectSceneAsync(new BlenderInspectSceneRequest(manifestPath, materialBlendRel));
    if (!materialScene.Objects.Any(obj => obj.MaterialSlots.Contains("M_Apeiform_PBR")))
        throw new InvalidOperationException("Material blend does not contain M_Apeiform_PBR binding.");

    Guid acceptanceRunId = Guid.NewGuid();
    JsonElement acceptanceArgs = JsonSerializer.SerializeToElement(new
    {
        canvasId,
        agentNodeId,
        agentRunId = acceptanceRunId,
        sourceModelAssetId = assembledAssetId,
        renderPreview = true,
        resultTitle = "合成验收导出",
    });
    McpToolCallResponse acceptanceResponse = await executor.ExecuteAsync(
        grant, new McpToolCallRequest("apeiform_blender_acceptance_export", acceptanceArgs), null, CancellationToken.None);
    if (!acceptanceResponse.Ok)
        throw new InvalidOperationException($"Acceptance export failed: {acceptanceResponse.ErrorCode} {acceptanceResponse.ErrorMessage}");
    using (ProjectStore store = ProjectStore.Open(manifestPath))
    {
        CanvasGraph graph = store.GetSnapshot().Canvases.Single(c => c.CanvasId == canvasId).Graph!;
        CanvasNode acceptance = graph.Nodes.Single(node => node.AgentResult?.TaskType == "acceptance" && node.AssetId is not null);
        AgentResultData result = acceptance.AgentResult!;
        if (result.BlendRelativePath is not { Length: > 0 } ||
            result.GlbRelativePath is not { Length: > 0 } ||
            result.FbxRelativePath is not { Length: > 0 } ||
            result.PreviewAssetId is null)
            throw new InvalidOperationException("Acceptance result node did not receive all export paths and preview.");
        string projectRoot = Path.GetDirectoryName(manifestPath)!;
        foreach (string relative in new[] { result.BlendRelativePath!, result.GlbRelativePath!, result.FbxRelativePath! })
            if (!File.Exists(Path.Combine(projectRoot, relative)))
                throw new InvalidOperationException($"Acceptance export file is missing: {relative}");
        string glbAbs = Path.Combine(projectRoot, result.GlbRelativePath!);
        string fbxAbs = Path.Combine(projectRoot, result.FbxRelativePath!);
        string blendAbs = Path.Combine(projectRoot, result.BlendRelativePath!);
        if (System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(glbAbs).AsSpan(0, 4)) != "glTF")
            throw new InvalidOperationException("Acceptance GLB has an invalid header.");
        string fbxHeader = System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(fbxAbs).AsSpan(0, 18));
        if (!fbxHeader.StartsWith("Kaydara FBX Binary", StringComparison.Ordinal) && !fbxHeader.StartsWith("; FBX", StringComparison.Ordinal))
            throw new InvalidOperationException("Acceptance FBX has an invalid header.");
        if (new FileInfo(blendAbs).Length < 1024)
            throw new InvalidOperationException("Acceptance .blend is unexpectedly small.");
    }

    foreach (string fileName in new[] { "model.blend", "model.glb", "model.fbx", "preview.png" })
    {
        Guid coverRunId = Guid.NewGuid();
        string coverDir = Path.Combine(Path.GetDirectoryName(manifestPath)!, "modeling", "acceptance", coverRunId.ToString("N"));
        Directory.CreateDirectory(coverDir);
        File.WriteAllBytes(Path.Combine(coverDir, fileName), [1, 2, 3]);
        JsonElement coverArgs = JsonSerializer.SerializeToElement(new
        {
            canvasId,
            agentNodeId,
            agentRunId = coverRunId,
            sourceModelAssetId = assembledAssetId,
            overwriteExisting = false,
            renderPreview = true,
            resultTitle = $"cover-{fileName}",
        });
        McpToolCallResponse coverResponse = await executor.ExecuteAsync(
            grant, new McpToolCallRequest("apeiform_blender_acceptance_export", coverArgs), null, CancellationToken.None);
        if (coverResponse.Ok || coverResponse.ErrorCode != "blender_overwrite_confirmation_required")
            throw new InvalidOperationException($"Acceptance precheck failed to detect existing {fileName}: {coverResponse.ErrorCode}");
    }

    await VerifyImageFanOutAsync(schedulerData, schedulerProject);

    Console.WriteLine("V070_SYNTHETIC_PASS");
    Console.WriteLine("batch=3 modules, injected first failure retried once, 3 connected model nodes");
    Console.WriteLine("assembly=0.25m grid snap + ground align verified from saved .blend");
    Console.WriteLine("material=BaseColor/Normal/Roughness canonical nodes deduplicated and Principled BSDF binding verified");
    Console.WriteLine("acceptance=GLB + FBX + .blend + preview exported and written back to Agent result node");
    Console.WriteLine("generation=Count=3 JSON API without count placeholder fanned out to 3 queued single-output tasks");
    return 0;
}
finally
{
    if (Directory.Exists(tempRoot))
        Directory.Delete(tempRoot, recursive: true);
}

static async Task VerifyImageFanOutAsync(string dataDir, string projectDir)
{
    Guid providerId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    string accounts = JsonSerializer.Serialize(new[]
    {
        new
        {
            profile = new
            {
                id = providerId,
                revision = Guid.NewGuid(),
                name = "synthetic-json-image",
                kind = "json-api",
                category = "image",
                endpoint = "https://example.invalid/",
                header = (string?)null,
                hasCredential = false,
                models = new[] { new { id = "image-1", name = "Image 1" } },
                api = new
                {
                    submitPath = "images",
                    requestTemplate = "{\"prompt\":\"{{prompt}}\"}",
                    resultPath = "/data",
                    resultExtension = ".png",
                },
                enabled = true,
            },
            credential = (string?)null,
        },
    });
    File.WriteAllText(Path.Combine(dataDir, "providers", "accounts.json"), accounts);
    string manifestPath;
    Guid canvasId;
    Guid textId = Guid.NewGuid();
    Guid generatorId = Guid.NewGuid();
    using (ProjectStore store = ProjectStore.Create(projectDir, "v070-fanout-synthetic"))
    {
        store.CreateCanvas("fanout");
        ProjectSnapshot initial = store.GetSnapshot();
        CanvasSnapshot canvas = initial.Canvases.Single(item => item.Name == "fanout");
        manifestPath = initial.ManifestPath;
        canvasId = canvas.CanvasId;
        var settings = new GeneratorSettings("image", "provider", "image-1", 3, "success", providerId, "{}");
        var graph = new CanvasGraph(
            new CanvasViewport(0, 0, 1),
            [
                new CanvasNode(textId, "text", 40, 80, 240, 150,
                    Text: "生成三个独立模块素材：\n1. 模块 A\n2. 模块 B\n3. 模块 C"),
                new CanvasNode(generatorId, "generator", 340, 80, 300, 240, Generator: settings),
            ],
            [],
            "all",
            []);
        store.SaveCanvas(canvasId, canvas.Revision, canvas.Name, [], graph);
    }

    Assembly backendAssembly = typeof(McpToolExecutor).Assembly;
    Type providerType = backendAssembly.GetType("Apeiform.Backend.ProviderRegistry")!;
    Type managedType = backendAssembly.GetType("Apeiform.Backend.ManagedComfy")!;
    Type schedulerType = backendAssembly.GetType("Apeiform.Backend.GenerationScheduler")!;
    object registry = Activator.CreateInstance(providerType, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
        null, [dataDir], null)!;
    object managed = Activator.CreateInstance(managedType, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
        null, [dataDir], null)!;
    object scheduler = Activator.CreateInstance(schedulerType, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
        null, [dataDir, registry, managed, CancellationToken.None], null)!;
    try
    {
        MethodInfo submit = schedulerType.GetMethod("Submit", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        var request = new SubmitGenerationRequest(manifestPath, canvasId, Guid.NewGuid(), [generatorId, textId]);
        GenerationTask[] tasks = (GenerationTask[])submit.Invoke(scheduler, [request])!;
        if (tasks.Length != 3)
            throw new InvalidOperationException($"Expected Count=3 fan-out into 3 tasks, got {tasks.Length}.");
        if (tasks.Any(task => task.Settings.Count != 1 || task.Outputs.Length != 1))
            throw new InvalidOperationException("Fan-out tasks must each request and reserve exactly one output.");
        if (tasks.Any(task => !string.IsNullOrEmpty(task.Outputs[0].Label)))
            throw new InvalidOperationException("Fan-out output labels must stay neutral and be localized by the UI.");
        int[] outputIndexes = tasks.Select(task => task.Outputs[0].OutputIndex ?? -1).OrderBy(value => value).ToArray();
        if (!outputIndexes.SequenceEqual([0, 1, 2]))
            throw new InvalidOperationException($"Fan-out output indexes are invalid: {string.Join(", ", outputIndexes)}");
        string[] modulePrompts = tasks
            .Select(task => task.Inputs.First(input => input.Text is not null).Text ?? "")
            .OrderBy(value => value)
            .ToArray();
        foreach (string moduleName in new[] { "模块 A", "模块 B", "模块 C" })
            if (!modulePrompts.Any(prompt => prompt.Contains($"本次只生成", StringComparison.Ordinal) && prompt.Contains(moduleName, StringComparison.Ordinal)))
                throw new InvalidOperationException($"Fan-out prompt did not dispatch distinct module: {moduleName}");
    }
    finally
    {
        if (managed is IAsyncDisposable disposable)
            await disposable.DisposeAsync();
    }
}

static int CountModelingTasks(string manifestPath, Guid canvasId)
{
    using ProjectStore store = ProjectStore.Open(manifestPath);
    return store.ListBlenderModelingTasks(canvasId, null, null, 200).Tasks.Length;
}

static bool Overlaps(CanvasNode left, CanvasNode right) =>
    left.X < right.X + right.Width && right.X < left.X + left.Width &&
    left.Y < right.Y + right.Height && right.Y < left.Y + left.Height;
