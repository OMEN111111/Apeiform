using System.Reflection;
using System.Text.Json;
using Apeiform.Backend;
using Apeiform.Contracts;
using Apeiform.Storage;

string projectRoot = Path.Combine(Path.GetTempPath(), $"apeiform-v071-legacy-{Guid.NewGuid():N}");
try
{
    const string legacyJson = """
        {
          "category": "image",
          "channel": "local-simulation",
          "model": "sim-standard",
          "count": 1,
          "scenario": "success",
          "providerId": null,
          "parameters": null
        }
        """;
    GeneratorSettings legacy = JsonSerializer.Deserialize<GeneratorSettings>(
        legacyJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        ?? throw new InvalidOperationException("Legacy generator JSON did not decode.");
    if (legacy.Channel != "local-simulation" || legacy.Model != "sim-standard")
        throw new InvalidOperationException("Legacy generator values changed while opening.");

    Guid canvasId;
    Guid taskId = Guid.NewGuid();
    Guid generatorId = Guid.NewGuid();
    string manifestPath;
    using (ProjectStore store = ProjectStore.Create(projectRoot, "v071 legacy compatibility"))
    {
        store.CreateCanvas("Legacy canvas");
        ProjectSnapshot initial = store.GetSnapshot();
        CanvasSnapshot canvas = initial.Canvases.Single(item => item.Name == "Legacy canvas");
        canvasId = canvas.CanvasId;
        manifestPath = initial.ManifestPath;
        CanvasGraph graph = new(
            new CanvasViewport(0, 0, 1),
            [
                new CanvasNode(generatorId, "generator", 40, 40, 316, 252, Title: "Old simulation", Generator: legacy),
            ],
            [],
            "all",
            []);
        store.SaveCanvas(canvasId, canvas.Revision, canvas.Name, [], graph);

        GenerationTask legacyTask = new(
            taskId, Guid.NewGuid(), initial.ProjectId, canvasId, generatorId, legacy,
            [new FrozenInput(Guid.NewGuid(), "text", "legacy prompt", TextRole: "positive")],
            [new GenerationOutput(Guid.NewGuid(), 360, 40, 224, 164, "queued")],
            "queued", 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        store.WriteGenerationTasks([legacyTask]);
    }

    using (ProjectStore reopened = ProjectStore.Open(manifestPath))
    {
        ProjectSnapshot snapshot = reopened.GetSnapshot();
        CanvasNode? node = snapshot.Canvases.Single(item => item.CanvasId == canvasId).Graph?.Nodes
            .SingleOrDefault(item => item.Kind == "generator");
        if (node?.Generator?.Channel != "local-simulation" || node.Generator.Model != "sim-standard")
            throw new InvalidOperationException("Legacy canvas generator was not preserved.");
        GenerationTask task = reopened.GetGenerationTasks(canvasId).Single(item => item.TaskId == taskId);
        if (task.Provider is not null || task.Settings.Channel != "local-simulation" || task.Status != "queued")
            throw new InvalidOperationException("Legacy task was not preserved.");
    }

    string dataDirectory = Path.Combine(projectRoot, "scheduler-data");
    Directory.CreateDirectory(Path.Combine(dataDirectory, "providers"));
    Assembly backendAssembly = typeof(BackendHost).Assembly;
    Type providerType = backendAssembly.GetType("Apeiform.Backend.ProviderRegistry")
        ?? throw new MissingMemberException("ProviderRegistry was not found.");
    Type managedType = backendAssembly.GetType("Apeiform.Backend.ManagedComfy")
        ?? throw new MissingMemberException("ManagedComfy was not found.");
    Type schedulerType = backendAssembly.GetType("Apeiform.Backend.GenerationScheduler")
        ?? throw new MissingMemberException("GenerationScheduler was not found.");
    const BindingFlags instanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    object providers = Activator.CreateInstance(providerType, instanceFlags, null, [dataDirectory], null)
        ?? throw new InvalidOperationException("ProviderRegistry could not be created.");
    object managed = Activator.CreateInstance(managedType, instanceFlags, null, [dataDirectory], null)
        ?? throw new InvalidOperationException("ManagedComfy could not be created.");
    object scheduler;
    try
    {
        scheduler = Activator.CreateInstance(schedulerType, instanceFlags, null,
            [dataDirectory, providers, managed, CancellationToken.None], null)
            ?? throw new InvalidOperationException("GenerationScheduler could not be created.");
        schedulerType.GetMethod("List", instanceFlags)!.Invoke(
            scheduler, [new CanvasTaskRequest(manifestPath, canvasId)]);
        Action<string, GenerationTask> notify = (_, _) => { };
        schedulerType.GetMethod("Advance", instanceFlags)!.Invoke(scheduler, [notify]);

        MethodInfo retryMethod = schedulerType.GetMethod("Retry", instanceFlags)
            ?? throw new MissingMemberException("GenerationScheduler.Retry was not found.");
        try
        {
            retryMethod.Invoke(scheduler, [new GenerationTaskAction(manifestPath, canvasId, taskId, Guid.NewGuid())]);
            throw new InvalidOperationException("Legacy task retry was not rejected.");
        }
        catch (TargetInvocationException error) when (error.InnerException is BackendException backend &&
            backend.Code == "legacy-channel-removed")
        {
        }

        MethodInfo submitMethod = schedulerType.GetMethod("Submit", instanceFlags)
            ?? throw new MissingMemberException("GenerationScheduler.Submit was not found.");
        try
        {
            submitMethod.Invoke(scheduler,
                [new SubmitGenerationRequest(manifestPath, canvasId, Guid.NewGuid(), [generatorId])]);
            throw new InvalidOperationException("Legacy local-simulation generator submission was not rejected.");
        }
        catch (TargetInvocationException error) when (error.InnerException is BackendException backend &&
            backend.Code == "invalid-task-settings")
        {
        }
    }
    finally
    {
        if (managed is IAsyncDisposable disposable)
            disposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    using (ProjectStore afterAdvance = ProjectStore.Open(manifestPath))
    {
        GenerationTask[] tasks = afterAdvance.GetGenerationTasks(canvasId);
        GenerationTask task = tasks.Single(item => item.TaskId == taskId);
        if (task.Status != "failed" || task.ErrorCode != "legacy-channel-removed" ||
            task.Outputs.Any(output => output.AssetId is not null))
        {
            throw new InvalidOperationException("Legacy task was not retired without producing assets.");
        }
        if (tasks.Length != 1)
            throw new InvalidOperationException($"Legacy retry/submit created extra tasks: {tasks.Length}.");
        if (afterAdvance.GetSnapshot().Assets.Length != 0)
            throw new InvalidOperationException("Legacy retry/submit produced project assets.");
    }

    Console.WriteLine("V071_LEGACY_PROJECT_PASS: old generator JSON, canvas node, and historical task reopen without crashing; queued simulation is retired without assets; legacy retry and submit are rejected without creating tasks or assets.");
}
finally
{
    if (Directory.Exists(projectRoot))
    {
        string resolved = Path.GetFullPath(projectRoot);
        string temp = Path.GetFullPath(Path.GetTempPath());
        if (resolved.StartsWith(temp, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            Directory.Delete(resolved, recursive: true);
    }
}
