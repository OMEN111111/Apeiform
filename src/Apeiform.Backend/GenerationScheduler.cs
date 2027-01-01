using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Apeiform.Contracts;
using Apeiform.Storage;

namespace Apeiform.Backend;

internal sealed partial class GenerationScheduler
{
    private const int GlobalLimit = 2;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly string _catalogPath;
    private readonly SimulationArtifacts _artifacts;
    private readonly Dictionary<Job, InFlight> _running = [];
    private readonly Dictionary<string, int> _pending = new(PathComparer);
    private readonly TimeProvider _clock = TimeProvider.System;
    private HashSet<string> _projects = new(PathComparer);
    private BackendException? _catalogError;

    internal GenerationScheduler(string directory, ProviderRegistry providers, ManagedComfy managed, CancellationToken lifetime)
    {
        _catalogPath = Path.Combine(directory, "task-projects.json");
        _artifacts = new(directory);
        this.providers = providers;
        this.managed = managed;
        providerExecution = new(directory, providers, managed, lifetime);
        ReadCatalog();
    }

    internal int PendingCount => _pending.Values.Sum();

    internal CanvasTaskQueue List(CanvasTaskRequest request)
    {
        using ProjectStore store = ProjectStore.Open(request.ManifestPath);
        CanvasTaskQueue queue = ReadQueue(store, request.CanvasId);
        if (queue.Tasks.Any(IsActive))
            Register(store.ManifestPath);
        return queue;
    }

    internal GenerationTask[] Submit(SubmitGenerationRequest request)
    {
        if (request.RequestId == Guid.Empty)
            throw Error("request-id-required", "A submission requires a stable request ID.");
        if (request.SelectedNodeIds.Length < 1 ||
            request.SelectedNodeIds.Contains(Guid.Empty) ||
            request.SelectedNodeIds.Distinct().Count() != request.SelectedNodeIds.Length)
            throw Error("invalid-selection", "Select a generator and any required reference or text nodes without duplicates.");

        using ProjectStore store = ProjectStore.Open(request.ManifestPath);
        GenerationTask[] all = store.GetGenerationTasks();
        GenerationTask[] previous = all
            .Where(task => task.RequestId == request.RequestId || task.SubmissionGroupId == request.RequestId)
            .OrderBy(task => task.CreatedAt)
            .ToArray();
        if (previous.Length > 0)
        {
            if (previous.Any(task => task.CanvasId != request.CanvasId || task.RetryOf is not null))
                throw Error("request-id-in-use", "This request ID was already used for a different submission.");
            if (previous.Any(IsActive))
                Register(store.ManifestPath);
            return previous;
        }

        ProjectSnapshot project = store.GetSnapshot();
        CanvasGraph graph = RequireCanvas(project, request.CanvasId).Graph
            ?? throw Error("invalid-selection", "Save the canvas with its generators and references before submitting.");
        bool targetedMultiView = request.TargetMultiViewNodeId is not null || !string.IsNullOrWhiteSpace(request.TargetView);
        if (targetedMultiView)
        {
            if (request.TargetMultiViewNodeId is not Guid mvId || mvId == Guid.Empty ||
                !MultiViewCatalog.IsValidView(request.TargetView) ||
                graph.Nodes.FirstOrDefault(n => n.Id == mvId)?.Kind != "multiview")
            {
                throw Error("invalid-selection", "Target multi-view node or slot is invalid.");
            }
        }
        GenerationTask[] canvasesTasks = all.Where(task => task.CanvasId == request.CanvasId).ToArray();
        var (generators, inputs) = FreezeSelection(project, graph, request.SelectedNodeIds, canvasesTasks);
        if (targetedMultiView)
        {
            generators = generators.Select(g => g with { Generator = g.Generator! with { Count = 1 } }).ToArray();
            if (!string.IsNullOrWhiteSpace(request.ViewPrompt))
            {
                string vp = request.ViewPrompt.Trim();
                int posIdx = Array.FindIndex(inputs, i => i.Text is not null && i.TextRole != "negative");
                if (posIdx >= 0)
                {
                    inputs[posIdx] = inputs[posIdx] with { Text = $"{inputs[posIdx].Text}, {vp}" };
                }
                else
                {
                    inputs = [new FrozenInput(generators[0].Id, "text", vp, TextRole: "positive", Slot: "view-prompt"), .. inputs];
                }
            }
        }
        var perGenInputs = new FrozenInput[generators.Length][];
        var bindings = new FrozenProvider?[generators.Length];
        for (int order = 0; order < generators.Length; order++)
        {
            var gen = generators[order].Generator!;
            ProviderProfile? prof = gen.Channel == "provider" && gen.ProviderId is Guid pid ? providers.Require(pid).Profile : null;
            FrozenInput[] genInputs = (prof is null || !ProviderRegistry.IsWorkflow(prof.Kind))
                ? CustomJsonApi.FilterModelInputs(gen, prof, inputs)
                : inputs;
            perGenInputs[order] = genInputs;
            bindings[order] = ValidateSettings(gen, genInputs, requireAnyInput: true);
        }
        if (generators.Select(node => node.Generator!.Category).Distinct().Count() != 1)
            throw Error("mixed-generators", "Select generators of one category for a submission.");

        List<GenerationPlacement.Area> occupied = GenerationPlacement.Occupied(graph, canvasesTasks);
        var now = _clock.GetUtcNow();
        var tasks = new List<GenerationTask>();
        int taskOrder = 0;
        for (int order = 0; order < generators.Length; order++)
        {
            CanvasNode node = generators[order];
            FrozenProvider? binding = bindings[order];
            string status = perGenInputs[order].Any(input => input.DependencyTaskId is not null && input.AssetId is null) ? "waiting" : "queued";
            int requestedCount = Math.Clamp(node.Generator!.Count, 1, 8);
            bool fanOutSingleOutputRequests = requestedCount > 1 && binding is { Kind: "json-api" } &&
                !(binding.Workflow?.Contains("{{count}}", StringComparison.Ordinal) ?? false);
            int requestCount = fanOutSingleOutputRequests ? requestedCount : 1;
            for (int requestIndex = 0; requestIndex < requestCount; requestIndex++)
            {
                GeneratorSettings effective = fanOutSingleOutputRequests
                    ? node.Generator with { Count = 1 }
                    : node.Generator;
                CanvasNode reserveNode = fanOutSingleOutputRequests ? node with { Generator = effective } : node;
                GenerationOutput[] reserved = ReserveForNode(reserveNode, status, occupied);
                if (fanOutSingleOutputRequests && reserved.Length > 0)
                {
                    reserved[0] = reserved[0] with
                    {
                        OutputIndex = requestIndex,
                    };
                }
                if (targetedMultiView && reserved.Length > 0)
                {
                    reserved[0] = reserved[0] with
                    {
                        TargetNodeId = request.TargetMultiViewNodeId,
                        TargetSlot = request.TargetView,
                        Label = request.TargetView,
                    };
                }
                GeneratorSettings settings = binding is { } b && ProviderRegistry.IsWorkflow(b.Kind)
                    ? effective with { Count = reserved.Length } : effective;
                Guid taskRequestId = fanOutSingleOutputRequests
                    ? DeriveFanOutRequestId(request.RequestId, node.Id, requestIndex)
                    : request.RequestId;
                Guid? submissionGroupId = fanOutSingleOutputRequests ? request.RequestId : null;
                FrozenInput[] taskInputs = fanOutSingleOutputRequests
                    ? BuildFanOutInputs(perGenInputs[order], requestIndex, requestedCount)
                    : perGenInputs[order];
                tasks.Add(new GenerationTask(Guid.NewGuid(), taskRequestId, project.ProjectId, request.CanvasId, node.Id,
                    settings, taskInputs, reserved, status, 0, now.AddTicks(taskOrder), now.AddTicks(taskOrder),
                    EstimatedCost: binding is null ? 0m : binding.Price?.PerOutput * settings.Count,
                    ActualCost: binding is null ? 0m : null,
                    Provider: binding,
                    SubmissionGroupId: submissionGroupId));
                taskOrder++;
            }
        }
        GenerationTask[] sealedTasks = tasks
            .Select(task => task.Provider is null ? task : providerExecution.Seal(store.ManifestPath, task))
            .ToArray();
        Register(store.ManifestPath);
        store.WriteGenerationTasks(sealedTasks);
        _pending[store.ManifestPath] = all.Count(IsActive) + sealedTasks.Length;
        return sealedTasks;
    }

    internal CanvasTaskQueue Cancel(GenerationTaskAction request, Action<string, GenerationTask> notify)
    {
        using ProjectStore store = ProjectStore.Open(request.ManifestPath);
        GenerationTask task = RequireTask(store, request.CanvasId, request.TaskId);
        if (task.Status == "cancelled") return ReadQueue(store, request.CanvasId);
        if (!IsActive(task))
            throw Error("task-not-cancellable", "Only queued, waiting, or running tasks can be cancelled.");
        if (task.Status == "running" && task.Provider is not null)
            return CancelProvider(store, task);
        if (task.Status == "running" && task.Settings.Scenario == "cancel-failed")
            throw Error("cancel-rejected", "The simulation declined cancellation. The running task will continue.");

        GenerationTask cancelled = ChangeStatus(task, "cancelled");
        store.WriteGenerationTasks([cancelled]);
        _running.Remove(new Job(store.ManifestPath, task.TaskId));
        RefreshPending(store);
        notify(store.ManifestPath, cancelled);
        return ReadQueue(store, request.CanvasId);
    }

    internal CanvasTaskQueue Retry(GenerationTaskAction request)
    {
        if (request.RequestId is not Guid requestId || requestId == Guid.Empty)
            throw Error("request-id-required", "A retry requires a new stable request ID.");
        using ProjectStore store = ProjectStore.Open(request.ManifestPath);
        GenerationTask[] all = store.GetGenerationTasks();
        GenerationTask? previous = all.FirstOrDefault(task => task.TaskId == request.TaskId && task.CanvasId == request.CanvasId);
        if (previous is null)
            throw Error("task-not-found", "The task does not belong to this canvas.");
        GenerationTask[] used = all.Where(task => task.RequestId == requestId).ToArray();
        if (used.Length > 0)
        {
            if (used.Any(task => task.RetryOf != previous.TaskId))
                throw Error("request-id-in-use", "This request ID was already used for a different submission.");
            if (used.Any(IsActive))
                Register(store.ManifestPath);
            return ReadQueue(store, request.CanvasId);
        }
        if (IsActive(previous))
            throw Error("task-not-retryable", "Only tasks with a recorded outcome can be rerun.");
        if (previous.Provider is { } binding) _ = providers.Require(binding);
        else ValidateSettings(previous.Settings);
        ProjectSnapshot project = store.GetSnapshot();
        CanvasGraph graph = RequireCanvas(project, request.CanvasId).Graph
            ?? throw Error("canvas-not-found", "The canvas does not have saved generator data.");
        if (!TryResolveInputs(previous, all.ToDictionary(task => task.TaskId), project.Assets, out FrozenInput[] inputs, out string? reason))
            throw Error("retry-input-unavailable", reason ?? "An upstream output is still pending.");

        GenerationOutput first = previous.Outputs[0];
        CanvasNode anchor = graph.Nodes.FirstOrDefault(node => node.Id == previous.GeneratorId)
            ?? new CanvasNode(previous.GeneratorId, "generator", first.X - 224, first.Y, 200, 136);
        var occupied = GenerationPlacement.Occupied(graph, all.Where(task => task.CanvasId == request.CanvasId));
        DateTimeOffset now = _clock.GetUtcNow();
        var outputs = previous.Provider is { } prov && ProviderRegistry.IsWorkflow(prov.Kind) &&
            providers.Require(prov).Profile is { } prof
            ? GenerationPlacement.ReserveWorkflow(anchor,
                ComfyWorkflow.ResolveEndpoints(ProviderExecution.SelectModel(prof, previous.Settings.Model)), "queued", occupied)
            : GenerationPlacement.Reserve(anchor, previous.Settings.Count, "queued", occupied);
        var retrySettings = previous.Provider is { } wfProv && ProviderRegistry.IsWorkflow(wfProv.Kind)
            ? previous.Settings with { Count = outputs.Length } : previous.Settings;
        var retry = previous with
        {
            TaskId = Guid.NewGuid(), RequestId = requestId, Settings = retrySettings, Inputs = inputs, Status = "queued",
            Outputs = outputs,
            CreatedAt = now, UpdatedAt = now, RetryOf = previous.TaskId, ErrorCode = null, Error = null,
            ActualCost = previous.Provider is null ? 0m : null, RemoteTaskId = null, ExecutionWorkflow = null, DispatchProof = null,
            SubmissionGroupId = null
        };
        if (retry.Provider is not null) retry = providerExecution.Seal(store.ManifestPath, retry);
        Register(store.ManifestPath);
        store.WriteGenerationTasks([retry]);
        _pending[store.ManifestPath] = all.Count(IsActive) + 1;
        return ReadQueue(store, request.CanvasId);
    }

    internal CanvasTaskQueue Reorder(GenerationPriorityRequest request, Action<string, GenerationTask> notify)
    {
        using ProjectStore store = ProjectStore.Open(request.ManifestPath);
        GenerationTask task = RequireTask(store, request.CanvasId, request.TaskId);
        if (task.Status is not ("waiting" or "queued"))
            throw Error("task-not-reorderable", "Only queued or waiting tasks can be reordered.");
        Register(store.ManifestPath);
        if (request.Priority != task.Priority)
        {
            var changed = task with { Priority = request.Priority, UpdatedAt = UpdateTime(task) };
            store.WriteGenerationTasks([changed]);
            notify(store.ManifestPath, changed);
        }
        return ReadQueue(store, request.CanvasId);
    }

    internal CanvasTaskQueue Pause(CanvasPauseRequest request)
    {
        using ProjectStore store = ProjectStore.Open(request.ManifestPath);
        CanvasTaskQueue queue = ReadQueue(store, request.CanvasId);
        if (queue.Tasks.Any(IsActive))
            Register(store.ManifestPath);
        store.SetCanvasQueuePaused(request.CanvasId, request.Paused);
        return queue with { Paused = request.Paused };
    }

    internal void Advance(Action<string, GenerationTask> notify)
    {
        managed.Trim();
        var candidates = new List<(string Path, GenerationTask Task)>();
        var completedProjects = new List<string>();
        foreach (string path in _projects)
        {
            try
            {
                using ProjectStore store = ProjectStore.Open(path);
                var all = store.GetGenerationTasks().ToDictionary(task => task.TaskId);
                foreach (GenerationTask task in all.Values.Where(task => task.Status == "running").ToArray())
                {
                    var job = new Job(path, task.TaskId);
                    if (task.Provider is not null)
                    {
                        all[task.TaskId] = AdvanceProvider(store, task, job, notify);
                        continue;
                    }
                    if (_running.TryGetValue(job, out InFlight entry) && _clock.GetElapsedTime(entry.Started) < entry.Delay)
                        continue;
                    GenerationTask complete;
                    if (_running.Remove(job))
                    {
                        complete = Complete(store, task);
                    }
                    else
                    {
                        const string reason = "The service stopped before confirming this task. It was not submitted again.";
                        complete = ChangeStatus(task, "unknown", "interrupted", reason);
                        _artifacts.RemoveInterrupted(task);
                    }
                    store.WriteGenerationTasks([complete]);
                    all[task.TaskId] = complete;
                    notify(path, complete);
                }

                var paused = new Dictionary<Guid, bool>();
                foreach (GenerationTask task in all.Values.Where(task => task.Status is "queued" or "waiting").ToArray())
                {
                    if (!TryResolveInputs(task, all, null, out _, out string? reason))
                    {
                        string status = reason is null ? "waiting" : "blocked";
                        if (task.Status != status)
                        {
                            GenerationTask changed = ChangeStatus(task, status, reason is null ? null : "dependency-unavailable", reason);
                            store.WriteGenerationTasks([changed]);
                            all[task.TaskId] = changed;
                            notify(path, changed);
                        }
                        continue;
                    }
                    if (!paused.TryGetValue(task.CanvasId, out bool isPaused))
                        paused.Add(task.CanvasId, isPaused = store.IsCanvasQueuePaused(task.CanvasId));
                    if (!isPaused) candidates.Add((path, task));
                }
                _pending[path] = all.Values.Count(IsActive);
                if (_pending[path] == 0) completedProjects.Add(path);
            }
            catch (Exception error) when (IsProjectFailure(error))
            {
                foreach (Job job in _running.Keys.Where(job => PathComparer.Equals(job.Path, path)).ToArray())
                    _running.Remove(job);
                Trace.WriteLine($"Simulation queue temporarily unavailable: {error.GetType().Name}");
            }
        }

        foreach (var candidate in candidates.OrderByDescending(item => item.Task.Priority).ThenBy(item => item.Task.CreatedAt).ThenBy(item => item.Task.TaskId))
        {
            if (_running.Count + providerJobs.Count >= GlobalLimit) break;
            if (_running.Values.Any(entry => entry.Category == candidate.Task.Settings.Category && entry.Model == candidate.Task.Settings.Model))
                continue;
            Start(candidate.Path, candidate.Task, notify);
        }
        PruneCompleted(completedProjects);
    }

    private void Start(string path, GenerationTask candidate, Action<string, GenerationTask> notify)
    {
        try
        {
            using ProjectStore store = ProjectStore.Open(path);
            if (store.IsCanvasQueuePaused(candidate.CanvasId)) return;
            var tasks = store.GetGenerationTasks(candidate.CanvasId).ToDictionary(item => item.TaskId);
            if (!tasks.TryGetValue(candidate.TaskId, out GenerationTask? task) || task.Status is not ("waiting" or "queued"))
                return;
            AssetSnapshot[]? assets = task.Inputs.Any(input => input.AssetId is not null || input.DependencyTaskId is not null)
                ? store.GetSnapshot().Assets
                : null;
            if (!TryResolveInputs(task, tasks, assets, out FrozenInput[] inputs, out string? failure))
            {
                if (failure is null) return;
                GenerationTask blocked = ChangeStatus(task, "blocked", "input-unavailable", failure);
                store.WriteGenerationTasks([blocked]);
                RefreshPending(store);
                notify(path, blocked);
                return;
            }
            GenerationTask active = ChangeStatus(task with { Inputs = inputs }, "running");
            if (active.Provider is not null)
            {
                StartProvider(store, active, notify);
                return;
            }
            store.WriteGenerationTasks([active]);
            TimeSpan duration = TimeSpan.FromMilliseconds(task.Settings.Scenario == "cancel-failed" ? 2200 :
                task.Settings.Model == "sim-fast" ? 650 : 1250);
            _running.Add(new Job(path, task.TaskId), new InFlight(task.Settings.Category, task.Settings.Model!, _clock.GetTimestamp(), duration));
            notify(path, active);
        }
        catch (Exception error) when (IsProjectFailure(error))
        {
            Trace.WriteLine($"Could not start a queued simulation: {error.GetType().Name}");
        }
    }

    private GenerationTask Complete(ProjectStore store, GenerationTask task)
    {
        switch (task.Settings.Scenario)
        {
            case "offline":
                return ChangeStatus(task, "failed", "network-offline", "The simulation reported a disconnected network.");
            case "rate-limit":
                return ChangeStatus(task, "failed", "rate-limit", "The simulation reported a rate limit.");
            case "low-balance":
                return ChangeStatus(task, "failed", "balance-insufficient", "The simulation reported insufficient balance. No fee was incurred.");
            case "unknown":
                return ChangeStatus(task, "unknown", "outcome-unknown", "The simulation did not confirm the outcome.");
        }

        var results = new GenerationOutput[task.Outputs.Length];
        for (int i = 0; i < results.Length; i++)
        {
            GenerationOutput output = task.Outputs[i];
            if (i >= (results.Length + 1) / 2 && task.Settings.Scenario == "partial")
            {
                results[i] = output with { Status = "failed", Error = "The simulation returned no result for this item." };
                continue;
            }
            try
            {
                AssetSnapshot asset = _artifacts.Import(store, task.Settings.Category, output.NodeId);
                results[i] = output with { Status = "succeeded", AssetId = asset.AssetId };
            }
            catch (Exception error) when (IsProjectFailure(error) || error is InvalidDataException)
            {
                results[i] = output with { Status = "failed", Error = "The simulation result could not be stored." };
            }
        }
        int successes = results.Count(output => output.Status == "succeeded");
        return task with
        {
            Outputs = results, UpdatedAt = UpdateTime(task),
            Status = successes == results.Length ? "succeeded" : successes == 0 ? "failed" : "partial",
            ErrorCode = successes == results.Length ? null : "output-incomplete",
            Error = successes == results.Length ? null : "One or more results are unavailable. Completed results are retained."
        };
    }

    private static (CanvasNode[], FrozenInput[]) FreezeSelection(ProjectSnapshot project, CanvasGraph graph, Guid[] selected, GenerationTask[] tasks)
    {
        var graphNodes = graph.Nodes.ToDictionary(node => node.Id);
        var taskOutputs = tasks.SelectMany(task => task.Outputs.Select(output => (task, output))).ToDictionary(entry => entry.output.NodeId);
        var hidden = graph.HiddenOutputIds.ToHashSet();
        var assets = project.Assets.ToDictionary(asset => asset.AssetId);
        var generators = new List<CanvasNode>();
        var inputs = new List<FrozenInput>();
        foreach (Guid id in selected)
        {
            graphNodes.TryGetValue(id, out CanvasNode? node);
            if (node?.Kind == "generator")
            {
                generators.Add(node);
                continue;
            }
            if (hidden.Contains(id))
                throw Error("invalid-selection", "One of the selected references is hidden.");
            if (taskOutputs.TryGetValue(id, out var reservation))
            {
                GenerationOutput output = reservation.output;
                AssetSnapshot? asset = output.AssetId is Guid assetId ? RequireAsset(assets, assetId) : null;
                inputs.Add(new FrozenInput(id, "task-output", AssetId: asset?.AssetId, AssetHash: asset?.Sha256,
                    DependencyTaskId: reservation.task.TaskId, AssetKind: asset?.Kind ?? reservation.task.Settings.Category,
                    RemoteTaskId: reservation.task.RemoteTaskId, RemoteProviderId: reservation.task.Provider?.Id));
                continue;
            }
            switch (node?.Kind)
            {
                case "text" when !string.IsNullOrWhiteSpace(node.Text):
                    inputs.Add(new FrozenInput(id, "text", node.Text, TextRole: node.TextRole));
                    break;
                case "asset" when node.AssetId is Guid assetId:
                    AssetSnapshot asset = RequireAsset(assets, assetId);
                    GenerationTask? sourceTask = tasks
                        .Where(t => t.RemoteTaskId is not null && t.Outputs.Any(o => o.AssetId == assetId))
                        .OrderByDescending(t => t.UpdatedAt)
                        .FirstOrDefault();
                    inputs.Add(new FrozenInput(id, "asset", AssetId: assetId, AssetHash: asset.Sha256, AssetKind: asset.Kind,
                        RemoteTaskId: sourceTask?.RemoteTaskId, RemoteProviderId: sourceTask?.Provider?.Id));
                    break;
                case "multiview" when node.MultiView is { } mv:
                    var byView = mv.Slots.ToDictionary(s => s.View, StringComparer.Ordinal);
                    int mvAdded = 0;
                    foreach (string viewKey in MultiViewCatalog.ViewsForMode(mv.Mode))
                    {
                        if (!byView.TryGetValue(viewKey, out var mvSlot) || mvSlot.AssetId is not Guid mvAssetId) continue;
                        AssetSnapshot mvAsset = RequireAsset(assets, mvAssetId);
                        inputs.Add(new FrozenInput(id, "asset", AssetId: mvAssetId, AssetHash: mvAsset.Sha256, AssetKind: mvAsset.Kind, Slot: viewKey));
                        mvAdded++;
                    }
                    if (mvAdded == 0)
                        throw Error("invalid-selection", "The selected multi-view node has no images in its slots.");
                    break;
                case "keyframe-pair" when node.Keyframes is { } kf:
                    int kfAdded = 0;
                    if (kf.FirstAssetId is Guid firstAssetId)
                    {
                        AssetSnapshot firstAsset = RequireAsset(assets, firstAssetId);
                        inputs.Add(new FrozenInput(id, "asset", AssetId: firstAssetId, AssetHash: firstAsset.Sha256, AssetKind: firstAsset.Kind, Slot: "first_frame"));
                        kfAdded++;
                    }
                    if (kf.LastAssetId is Guid lastAssetId)
                    {
                        AssetSnapshot lastAsset = RequireAsset(assets, lastAssetId);
                        inputs.Add(new FrozenInput(id, "asset", AssetId: lastAssetId, AssetHash: lastAsset.Sha256, AssetKind: lastAsset.Kind, Slot: "last_frame"));
                        kfAdded++;
                    }
                    if (kfAdded == 0)
                        throw Error("invalid-selection", "The selected keyframe-pair node has no images in its slots.");
                    break;
                case "director" when node.AssetId is Guid dirAssetId:
                    AssetSnapshot dirAsset = RequireAsset(assets, dirAssetId);
                    inputs.Add(new FrozenInput(id, "asset", AssetId: dirAssetId, AssetHash: dirAsset.Sha256, AssetKind: dirAsset.Kind, Slot: "director"));
                    break;
                case "group":
                    break;
                default:
                    throw Error("invalid-selection", "A selected reference is empty, unavailable, or does not belong to the saved canvas.");
            }
        }
        if (generators.Count == 0)
            throw Error("invalid-selection", "Select a generator and at least one nonempty text or reference node.");
        return ([.. generators], [.. inputs]);
    }

    private static AssetSnapshot RequireAsset(Dictionary<Guid, AssetSnapshot> assets, Guid id) =>
        assets.TryGetValue(id, out AssetSnapshot? asset) && !asset.Missing
            ? asset : throw Error("input-unavailable", "An input asset is missing.");

    private static bool TryResolveInputs(GenerationTask task, IReadOnlyDictionary<Guid, GenerationTask> tasks,
        AssetSnapshot[]? assets, out FrozenInput[] inputs, out string? reason)
    {
        inputs = [.. task.Inputs];
        reason = null;
        var files = assets?.ToDictionary(asset => asset.AssetId);
        bool pending = false;
        for (int i = 0; i < inputs.Length; i++)
        {
            FrozenInput input = inputs[i];
            Guid? assetId = input.AssetId;
            GenerationTask? source = null;
            if (input.DependencyTaskId is Guid upstream)
            {
                GenerationOutput? output = tasks.TryGetValue(upstream, out source)
                    ? source.Outputs.FirstOrDefault(item => item.NodeId == input.NodeId) : null;
                if (output?.Status is "queued" or "waiting" or "running")
                {
                    pending = true;
                    continue;
                }
                if (output?.Status != "succeeded" || output.AssetId is not Guid outputAssetId ||
                    (assetId is Guid frozenId && frozenId != outputAssetId))
                {
                    reason = "An upstream result failed, was cancelled, or could not be confirmed.";
                    return false;
                }
                assetId = outputAssetId;
            }
            if (files is null || assetId is not Guid id) continue;
            if (!files.TryGetValue(id, out AssetSnapshot? file) || file.Missing ||
                (input.AssetHash is string sha && !string.Equals(sha, file.Sha256, StringComparison.OrdinalIgnoreCase)))
            {
                reason = "An input file is missing or its contents changed since submission.";
                return false;
            }
            if (input.AssetId is null || (input.RemoteTaskId is null && source?.RemoteTaskId is not null))
            {
                inputs[i] = input with
                {
                    AssetId = id,
                    AssetHash = file.Sha256,
                    RemoteTaskId = input.RemoteTaskId ?? source?.RemoteTaskId,
                    RemoteProviderId = input.RemoteProviderId ?? source?.Provider?.Id,
                };
            }
        }
        return !pending;
    }

    private FrozenProvider? ValidateSettings(GeneratorSettings? settings, FrozenInput[]? inputs = null, bool requireAnyInput = false)
    {
        if (settings is null || settings.Category is not ("image" or "model" or "video") || settings.Count is < 1 or > 8)
            throw Error("invalid-task-settings", "Choose a generator and a supported output quantity.");
        if (settings.Channel == "provider")
        {
            if (settings.ProviderId is not Guid providerId)
                throw Error("invalid-task-settings", "Select an available generation channel.");
            ProviderAccount account = providers.Require(providerId);
            if (account.Profile.Enabled != true)
                throw Error("provider-disabled", "This generation channel is disabled. Enable it in Settings before running.");
            var frozen = providerExecution.Freeze(settings);
            if (inputs is not null)
            {
                if (ProviderRegistry.IsWorkflow(frozen.Kind))
                {
                    var profile = providers.Require(settings.ProviderId!.Value).Profile;
                    var model = ProviderExecution.SelectModel(profile, settings.Model);
                    ComfyWorkflow.PlanBindings(model, inputs);
                }
                else if (requireAnyInput && inputs.Length == 0)
                {
                    throw Error("invalid-selection", "Select a generator and at least one nonempty text or reference node.");
                }
            }
            return frozen;
        }
        if (requireAnyInput && inputs is { Length: 0 })
            throw Error("invalid-selection", "Select a generator and at least one nonempty text or reference node.");
        if (settings.Channel != "local-simulation" || settings.ProviderId is not null ||
            settings.Scenario is not ("success" or "offline" or "rate-limit" or "low-balance" or "partial" or "cancel-failed" or "unknown") ||
            (settings.Scenario == "partial" && settings.Count == 1))
            throw Error("invalid-task-settings", "Choose a supported local simulation and output quantity. Partial success requires at least two outputs.");
        if (settings.Model is not ("sim-standard" or "sim-fast"))
            throw Error("model-required", "Select a compatible simulation model on each generator.");
        return null;
    }

    private GenerationOutput[] ReserveForNode(CanvasNode node, string status, List<GenerationPlacement.Area> occupied)
    {
        if (node.Generator?.Channel == "provider" && node.Generator.ProviderId is Guid pid)
        {
            var profile = providers.Require(pid).Profile;
            if (ProviderRegistry.IsWorkflow(profile.Kind))
            {
                var model = ProviderExecution.SelectModel(profile, node.Generator.Model);
                var endpoints = ComfyWorkflow.ResolveEndpoints(model);
                if (endpoints.Length > 0) return GenerationPlacement.ReserveWorkflow(node, endpoints, status, occupied);
            }
        }
        return GenerationPlacement.Reserve(node, node.Generator!.Count, status, occupied);
    }

    internal static bool IsActive(GenerationTask task) => task.Status is "waiting" or "queued" or "running";

    private GenerationTask ChangeStatus(GenerationTask task, string status, string? code = null, string? error = null) =>
        task with
        {
            Status = status, UpdatedAt = UpdateTime(task), ErrorCode = code, Error = error,
            Outputs = task.Outputs.Select(output => output.AssetId.HasValue ? output : output with { Status = status, Error = error }).ToArray()
        };

    private static CanvasSnapshot RequireCanvas(ProjectSnapshot project, Guid canvasId) =>
        project.Canvases.FirstOrDefault(canvas => canvas.CanvasId == canvasId)
            ?? throw Error("canvas-not-found", "The canvas does not belong to this project.");

    private static Guid DeriveFanOutRequestId(Guid submissionGroupId, Guid generatorId, int index)
    {
        byte[] material = new byte[37];
        submissionGroupId.TryWriteBytes(material.AsSpan(0, 16));
        generatorId.TryWriteBytes(material.AsSpan(16, 16));
        material[32] = checked((byte)index);
        BitConverter.TryWriteBytes(material.AsSpan(33, 4), 0x46303730);
        byte[] hash = SHA256.HashData(material);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16));
    }

    private static FrozenInput[] BuildFanOutInputs(FrozenInput[] source, int index, int total)
    {
        int textIndex = Array.FindIndex(source, input => input.Text is not null && input.TextRole != "negative");
        if (textIndex < 0 || total <= 1) return source;
        string text = source[textIndex].Text!;
        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var numbered = new List<(int Number, string Text)>();
        var context = new List<string>();
        foreach (string raw in lines)
        {
            string trimmed = raw.Trim();
            var match = System.Text.RegularExpressions.Regex.Match(trimmed, @"^(\d+)[.)、]\s*(.+)$");
            if (match.Success && int.TryParse(match.Groups[1].Value, out int number))
                numbered.Add((number, match.Groups[2].Value.Trim()));
            else if (trimmed.Length > 0)
                context.Add(trimmed);
        }
        var selected = numbered.FirstOrDefault(item => item.Number == index + 1);
        string fanOutPrompt;
        if (numbered.Count == total && selected.Text is not null)
        {
            string prefix = context.Count > 0 ? string.Join("\n", context) + "\n" : string.Empty;
            fanOutPrompt = $"{prefix}本次只生成第 {index + 1} 项：{selected.Text}\n"
                + "只输出这一项的单张完整图像，禁止四宫格、拼图、分镜、分屏、多视角拼版、文字、标签和水印。";
        }
        else
        {
            fanOutPrompt = $"{text.Trim()}\n输出序号：{index + 1}/{total}，本次只表现一个独立结果。"
                + "只输出单张完整图像，禁止四宫格、拼图、分镜、分屏、拼版、文字、标签和水印。";
        }
        FrozenInput[] result = [.. source];
        result[textIndex] = result[textIndex] with { Text = fanOutPrompt };
        return result;
    }

    private static GenerationTask RequireTask(ProjectStore store, Guid canvasId, Guid id) =>
        store.GetGenerationTasks(canvasId).FirstOrDefault(task => task.TaskId == id)
            ?? throw Error("task-not-found", "The task does not belong to this canvas.");

    private CanvasTaskQueue ReadQueue(ProjectStore store, Guid canvasId)
    {
        var tasks = store.GetGenerationTasks(canvasId);
        var durationStats = BuildDurationBaselines(store.GetGenerationTasks());
        var now = _clock.GetUtcNow();
        var progress = new List<TaskProgress>();
        foreach (var task in tasks)
        {
            if (task.Status != "running") continue;
            var job = new Job(store.ManifestPath, task.TaskId);
            if (task.Provider is not null && providerJobs.TryGetValue(job, out var run))
            {
                long elapsed = (long)Math.Max(0, (now - run.Started).TotalSeconds);
                TaskProgress? baseProg = task.RemoteTaskId is not null
                    ? run.Monitor?.Snapshot(task.RemoteTaskId) ?? run.Progress
                    : run.Progress;
                int? pct = baseProg?.Percent;
                if (!pct.HasValue && baseProg is { Maximum: > 0, Value: not null })
                    pct = (int)Math.Clamp(Math.Round(baseProg.Value.Value * 100.0 / baseProg.Maximum.Value), 0, 99);
                long baseline = LookupBaselineSeconds(durationStats, task.Settings);
                long? eta = baseProg?.EstimatedRemainingSeconds is > 0
                    ? baseProg.EstimatedRemainingSeconds
                    : pct is >= 1 and <= 99 && elapsed >= 2
                        ? (long)Math.Max(1, Math.Round(elapsed * (100.0 - pct.Value) / pct.Value))
                        : (long)Math.Max(1, baseline - elapsed);
                string stage = baseProg?.Stage ?? (task.RemoteTaskId is null ? "preparing" : "running");
                progress.Add(new TaskProgress(
                    task.TaskId,
                    baseProg?.Node,
                    baseProg?.Value ?? pct,
                    baseProg?.Maximum ?? (pct.HasValue ? 100 : null),
                    baseProg?.Preview,
                    pct,
                    elapsed,
                    eta,
                    stage));
            }
            else if (_running.TryGetValue(job, out var sim))
            {
                var elapsedSpan = _clock.GetElapsedTime(sim.Started);
                long elapsed = (long)Math.Max(0, Math.Floor(elapsedSpan.TotalSeconds));
                double totalSec = Math.Max(0.1, sim.Delay.TotalSeconds);
                int pct = (int)Math.Clamp(Math.Round(elapsedSpan.TotalSeconds * 100.0 / totalSec), 0, 99);
                long eta = (long)Math.Max(1, Math.Ceiling((sim.Delay - elapsedSpan).TotalSeconds));
                progress.Add(new TaskProgress(task.TaskId, null, pct, 100, null, pct, elapsed, eta, "running"));
            }
        }
        return new(tasks, store.IsCanvasQueuePaused(canvasId), [.. progress]);
    }

    private static Dictionary<(string Category, string Model, string TaskType), long> BuildDurationBaselines(GenerationTask[] allTasks)
    {
        var map = new Dictionary<(string Category, string Model, string TaskType), (long Sum, int Count)>();
        foreach (var t in allTasks)
        {
            if (t.Status != "succeeded") continue;
            double secs = (t.UpdatedAt - t.CreatedAt).TotalSeconds;
            if (secs is <= 0 or > 7200) continue;
            var key = TaskDurationKey(t.Settings);
            long rounded = (long)Math.Max(1, Math.Round(secs));
            map[key] = map.TryGetValue(key, out var prev) ? (prev.Sum + rounded, prev.Count + 1) : (rounded, 1);
        }
        return map.ToDictionary(kv => kv.Key, kv => (long)Math.Max(1, Math.Round((double)kv.Value.Sum / kv.Value.Count)));
    }

    private static (string Category, string Model, string TaskType) TaskDurationKey(GeneratorSettings settings) =>
        (settings.Category, settings.Model ?? "",
            string.Equals(settings.Category, "model", StringComparison.Ordinal) ? CustomJsonApi.ResolveModelTaskType(settings.Parameters) :
            string.Equals(settings.Category, "video", StringComparison.Ordinal) ? CustomJsonApi.ResolveVideoTaskType(settings.Parameters) : "");

    private static long LookupBaselineSeconds(Dictionary<(string Category, string Model, string TaskType), long> stats, GeneratorSettings settings)
    {
        var exact = TaskDurationKey(settings);
        if (stats.TryGetValue(exact, out long exactAvg)) return exactAvg;
        var byCategory = stats.Where(kv => kv.Key.Category == settings.Category).Select(kv => kv.Value).ToArray();
        if (byCategory.Length > 0) return (long)Math.Round(byCategory.Average());
        if (string.Equals(settings.Category, "model", StringComparison.Ordinal))
        {
            string mode = CustomJsonApi.ResolveModelTaskType(settings.Parameters);
            return mode is "text_to_model" or "image_to_model" or "multiview_to_model" ? 60 : 35;
        }
        if (string.Equals(settings.Category, "video", StringComparison.Ordinal))
        {
            string vMode = CustomJsonApi.ResolveVideoTaskType(settings.Parameters);
            return vMode is "video_extend" or "video_upscale" or "video_interpolate" ? 75 : 90;
        }
        return 18;
    }

    private DateTimeOffset UpdateTime(GenerationTask task)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        return now >= task.UpdatedAt ? now : task.UpdatedAt;
    }

    private void RefreshPending(ProjectStore store) => _pending[store.ManifestPath] = store.GetGenerationTasks().Count(IsActive);

    private void Register(string path)
    {
        if (_catalogError is not null) throw _catalogError;
        if (_projects.Contains(path)) return;
        var updated = new HashSet<string>(_projects, PathComparer) { path };
        WriteCatalog(updated);
    }

    private void ReadCatalog()
    {
        try
        {
            using var file = File.OpenRead(_catalogPath);
            if (file.Length > 4 * 1024 * 1024) throw new InvalidDataException("Task catalog is too large.");
            string[] entries = JsonSerializer.Deserialize<string[]>(file, PipeProtocol.Json) ?? throw new JsonException();
            if (entries.Any(path => string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
                !PathComparer.Equals(Path.GetFileName(path), ProjectStore.ManifestFileName)))
                throw new JsonException();
            _projects = new HashSet<string>(entries, PathComparer);
        }
        catch (FileNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            _catalogError = Error("task-catalog-unavailable", "The background service could not read its active project catalog.");
        }
    }

    private void WriteCatalog(HashSet<string> updated)
    {
        string temporary = _catalogPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, updated, PipeProtocol.Json);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, _catalogPath, overwrite: true);
            _projects = updated;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private void PruneCompleted(List<string> completed)
    {
        if (completed.Count == 0) return;
        var updated = new HashSet<string>(_projects, PathComparer);
        updated.ExceptWith(completed);
        try
        {
            WriteCatalog(updated);
            foreach (string path in completed) _pending.Remove(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine("The simulation project catalog could not be pruned.");
        }
    }

    private static bool IsProjectFailure(Exception error) => error is ProjectException or IOException or UnauthorizedAccessException or BackendException;

    private static BackendException Error(string code, string detail) => new(code, detail);

    private readonly record struct Job(string Path, Guid TaskId);
    private readonly record struct InFlight(string Category, string Model, long Started, TimeSpan Delay);
}
