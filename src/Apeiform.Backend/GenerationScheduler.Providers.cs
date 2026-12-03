using Apeiform.Contracts;
using Apeiform.Storage;

namespace Apeiform.Backend;

internal sealed partial class GenerationScheduler
{
    private readonly ProviderRegistry providers;
    private readonly ProviderExecution providerExecution;
    private readonly ManagedComfy managed;
    private readonly Dictionary<Job, ProviderRun> providerJobs = [];

    private void StartProvider(ProjectStore store, GenerationTask task, Action<string, GenerationTask> notify)
    {
        string path = store.ManifestPath;
        ProviderAccount account;
        try
        {
            providerExecution.RequireSealed(path, task);
            account = providers.Require(task.Provider!);
        }
        catch (BackendException error)
        {
            var blocked = ChangeStatus(task, "blocked", error.Code, error.Message);
            store.WriteGenerationTasks([blocked]);
            notify(path, blocked);
            return;
        }
        if (providerJobs.Values.Any(job => job.Account.Profile.Id == account.Profile.Id ||
            (account.Profile.Kind == "comfyui" && job.Account.Profile.Kind == "comfyui" && job.Account.Profile.Endpoint == account.Profile.Endpoint)))
            return;

        store.WriteGenerationTasks([task]);
        var run = new ProviderRun(account, _clock.GetUtcNow());
        if (account.Profile.Managed is not null) managed.Retain(account.Profile.Endpoint);
        run.Operation = providerExecution.Begin(ProviderOperation.Prepare, account, path, task);
        providerJobs.Add(new Job(path, task.TaskId), run);
        notify(path, task);
    }

    private GenerationTask AdvanceProvider(ProjectStore store, GenerationTask task, Job job, Action<string, GenerationTask> notify)
    {
        if (!providerJobs.TryGetValue(job, out ProviderRun? run))
        {
            if (task.RemoteTaskId is null)
                return FinishProvider(store, task, job, notify, "unknown", "submission-interrupted", "The service did not record a remote task ID. It will not submit the request again.");
            if (providerJobs.Count + _running.Count >= GlobalLimit) return task;
            try
            {
                providerExecution.RequireSealed(store.ManifestPath, task);
                var account = providers.Require(task.Provider!);
                run = new ProviderRun(account, _clock.GetUtcNow()) { Monitor = providerExecution.Monitor(account, task.TaskId) };
                if (account.Profile.Managed is not null) managed.Retain(account.Profile.Endpoint);
            }
            catch (BackendException error)
            {
                return FinishProvider(store, task, job, notify, "unknown", error.Code, error.Message);
            }
            providerJobs.Add(job, run);
        }

        if (run.Operation is null)
        {
            if (_clock.GetUtcNow() - run.Started >= TimeSpan.FromHours(24))
                return FinishProvider(store, task, job, notify, "unknown", "provider-poll-expired", "The remote job has not confirmed a result. Query it again by the same ID.");
            if (_clock.GetUtcNow() >= run.NextPoll)
                run.Operation = providerExecution.Begin(ProviderOperation.Poll, run.Account, store.ManifestPath, task);
            return task;
        }
        if (!run.Operation.IsCompleted) return task;

        ProviderOperationResult progress = run.Operation.GetAwaiter().GetResult();
        if (run.Cancelling)
        {
            if (progress.Cancelled)
                return FinishProvider(store, task, job, notify, "cancelled", null, null);
            var restored = task with { ErrorCode = progress.ErrorCode ?? "cancel-rejected",
                Error = progress.Error ?? "The instance could not cancel this task without interrupting other work.", UpdatedAt = UpdateTime(task) };
            if (progress.CancelPending) restored = restored with { ErrorCode = null, Error = null };
            store.WriteGenerationTasks([restored]);
            notify(store.ManifestPath, restored);
            run.Cancelling = false;
            run.Operation = null;
            run.NextPoll = _clock.GetUtcNow();
            return restored;
        }

        if (progress is { ErrorCode: { } code })
        {
            if (progress.RetryPoll && ++run.PollFailures < 8)
            {
                run.Operation = null;
                run.NextPoll = _clock.GetUtcNow().AddSeconds(3);
                return task;
            }
            return FinishProvider(store, task, job, notify, progress.Uncertain || task.RemoteTaskId is not null ? "unknown" : "failed",
                code, progress.Error);
        }
        run.PollFailures = 0;

        if (progress.Request is { } request)
        {
            string? workflow = ProviderRegistry.IsWorkflow(task.Provider!.Kind) ? request.ToJsonString() : null;
            var prepared = task with { ExecutionWorkflow = workflow, UpdatedAt = UpdateTime(task) };
            store.WriteGenerationTasks([prepared]);
            run.Monitor ??= providerExecution.Monitor(run.Account, task.TaskId);
            run.Operation = providerExecution.Begin(ProviderOperation.Submit, run.Account, store.ManifestPath, prepared, request, run.Monitor);
            return prepared;
        }
        if (progress.Id is { } id)
        {
            if (id.Length is < 1 or > 160 || id.Any(value => !char.IsAsciiLetterOrDigit(value) && value is not ('-' or '_' or ':')) || id == run.Account.Credential)
                return FinishProvider(store, task, job, notify, "unknown", "invalid-remote-id", "The provider did not supply a usable task ID.");
            var issued = task with { RemoteTaskId = id, UpdatedAt = UpdateTime(task) };
            store.WriteGenerationTasks([issued]);
            run.NextPoll = _clock.GetUtcNow();
            run.Operation = null;
            notify(store.ManifestPath, issued);
            return issued;
        }

        if (progress.Result is not { } result)
            return FinishProvider(store, task, job, notify, "unknown", "provider-outcome-unknown", "The provider outcome could not be confirmed.");
        if (result.Pending)
        {
            run.Progress = result.Progress;
            run.NextPoll = _clock.GetUtcNow().AddSeconds(1);
            run.Operation = null;
            return task;
        }

        if (result.Cancelled) return FinishProvider(store, task with { ActualCost = result.ActualCost }, job, notify, "cancelled", null, null);

        if (result.Error is not null)
            return FinishProvider(store, task with { ActualCost = result.ActualCost }, job, notify, "failed", result.Error,
                result.Error == "workflow-output-count"
                    ? "The workflow produced more outputs than the maximum limit of 8."
                    : "The endpoint reported a task failure.");
        if (result.Items is { } items)
        {
            if (items.Length > 8)
                return FinishProvider(store, task with { ActualCost = result.ActualCost }, job, notify, "failed", "workflow-output-count",
                    $"The workflow produced {items.Length} formal outputs, exceeding the maximum limit of 8.");
            int targetCount = Math.Max(task.Outputs.Length, items.Length);
            var canvas = store.GetSnapshot().Canvases.FirstOrDefault(c => c.CanvasId == task.CanvasId)?.Graph;
            var occupied = canvas is not null ? GenerationPlacement.Occupied(canvas, store.GetGenerationTasks(task.CanvasId)) : [];
            var wfOutputs = GenerationPlacement.Append(task.Outputs, targetCount, "failed", occupied);
            var missingLabels = new List<string>();
            for (int index = 0; index < wfOutputs.Length; index++)
            {
                var output = wfOutputs[index];
                if (index >= items.Length)
                {
                    string epTag = output.Label ?? (output.SourceNode is { } sn ? $"#{sn}" : $"#{index + 1}");
                    wfOutputs[index] = output with { Status = "failed", Error = $"Endpoint {epTag} produced no formal output." };
                    missingLabels.Add(epTag);
                    continue;
                }
                var item = items[index];
                string itemTag = item.Label ?? (item.SourceNode is { } src ? $"#{src}" : $"#{index + 1}");
                if (item.Error is not null || item.Asset is null)
                {
                    wfOutputs[index] = output with
                    {
                        Status = "failed", Error = item.Error ?? $"Endpoint {itemTag} failed.",
                        SourceNode = item.SourceNode, Label = item.Label, OutputIndex = item.OutputIndex
                    };
                    missingLabels.Add(itemTag);
                    continue;
                }
                try
                {
                    var asset = providerExecution.Import(store, task.Settings.Category, item.Asset);
                    wfOutputs[index] = output with
                    {
                        Status = "succeeded", AssetId = asset.AssetId, Error = null,
                        SourceNode = item.SourceNode, Label = item.Label, OutputIndex = item.OutputIndex
                    };
                }
                catch (Exception error) when (IsProjectFailure(error) || error is BackendException or InvalidDataException)
                {
                    wfOutputs[index] = output with
                    {
                        Status = "failed", Error = $"Endpoint {itemTag}: {error.Message}",
                        SourceNode = item.SourceNode, Label = item.Label, OutputIndex = item.OutputIndex
                    };
                    missingLabels.Add(itemTag);
                }
            }
            int wfSuccess = wfOutputs.Count(o => o.AssetId.HasValue);
            bool wfComplete = wfSuccess == wfOutputs.Length;
            var wfUpdated = task with
            {
                Outputs = wfOutputs, UpdatedAt = UpdateTime(task), ActualCost = result.ActualCost,
                Status = wfComplete ? "succeeded" : wfSuccess > 0 ? "partial" : "failed",
                ErrorCode = wfComplete ? null : "output-incomplete",
                Error = wfComplete ? null : $"Missing or invalid outputs from: {string.Join(", ", missingLabels.Distinct())}."
            };
            SaveProviderProgress(store, wfUpdated, job, notify);
            return wfUpdated;
        }
        if (result.Assets.Length > task.Outputs.Length)
            return FinishProvider(store, task with { ActualCost = result.ActualCost }, job, notify, "failed", "provider-output-count", "More outputs arrived than the task reserved.");

        var outputs = new GenerationOutput[task.Outputs.Length];
        for (int index = 0; index < outputs.Length; index++)
        {
            var output = task.Outputs[index];
            if (index >= result.Assets.Length)
            {
                outputs[index] = output with { Status = "failed", Error = "The endpoint returned no formal output for this item." };
                continue;
            }
            try
            {
                var asset = providerExecution.Import(store, task.Settings.Category, result.Assets[index]);
                outputs[index] = output with { Status = "succeeded", AssetId = asset.AssetId, Error = null };
            }
            catch (Exception error) when (IsProjectFailure(error) || error is BackendException or InvalidDataException)
            {
                outputs[index] = output with { Status = "failed", Error = "The output did not pass project asset validation." };
            }
        }
        int success = outputs.Count(item => item.AssetId.HasValue);
        bool complete = success == outputs.Length;
        var updated = task with { Outputs = outputs, UpdatedAt = UpdateTime(task), ActualCost = result.ActualCost,
            Status = complete ? "succeeded" : success > 0 ? "partial" : "failed",
            ErrorCode = complete ? null : "output-incomplete", Error = complete ? null : "The endpoint did not produce all reserved results." };
        SaveProviderProgress(store, updated, job, notify);
        return updated;
    }

    private GenerationTask FinishProvider(ProjectStore store, GenerationTask task, Job job,
        Action<string, GenerationTask> notify, string status, string? code, string? error)
    {
        var updated = ChangeStatus(task, status, code, error);
        SaveProviderProgress(store, updated, job, notify);
        return updated;
    }

    private void SaveProviderProgress(ProjectStore store, GenerationTask task, Job job, Action<string, GenerationTask> notify)
    {
        store.WriteGenerationTasks([task]);
        if (providerJobs.Remove(job, out var run))
        {
            run.Monitor?.Dispose();
            if (run.Account.Profile.Managed is not null) managed.Release(run.Account.Profile.Endpoint);
        }
        notify(store.ManifestPath, task);
    }

    private CanvasTaskQueue CancelProvider(ProjectStore store, GenerationTask task)
    {
        var job = new Job(store.ManifestPath, task.TaskId);
        if (task.RemoteTaskId is null || !providerJobs.TryGetValue(job, out ProviderRun? run) ||
            (!ProviderRegistry.IsWorkflow(run.Account.Profile.Kind) && run.Account.Profile.Api?.CancelPath is null))
            throw Error("cancel-rejected", "This channel cannot confirm cancellation for the active task.");
        if (!run.Cancelling)
        {
            run.Operation = providerExecution.Begin(ProviderOperation.Cancel, run.Account, store.ManifestPath, task);
            run.Cancelling = true;
        }
        return ReadQueue(store, task.CanvasId);
    }

    internal CanvasTaskQueue QueryRemote(GenerationTaskAction request, Action<string, GenerationTask> notify)
    {
        using var store = ProjectStore.Open(request.ManifestPath);
        var task = RequireTask(store, request.CanvasId, request.TaskId);
        if (task.Provider is not { } binding || task.RemoteTaskId is null || task.Status != "unknown")
            throw Error("provider-query-unavailable", "Only an unknown task with a remote ID can be queried again.");
        providerExecution.RequireSealed(store.ManifestPath, task);
        _ = providers.Require(binding);
        var running = ChangeStatus(task, "running");
        Register(store.ManifestPath);
        store.WriteGenerationTasks([running]);
        RefreshPending(store);
        notify(store.ManifestPath, running);
        return ReadQueue(store, task.CanvasId);
    }

    internal TaskCostSummary[] CostSummary(OpenProjectRequest request)
    {
        using var store = ProjectStore.Open(request.ManifestPath);
        var canvases = store.GetSnapshot().Canvases.ToDictionary(canvas => canvas.CanvasId, canvas => canvas.Name);
        return store.GetGenerationTasks().GroupBy(task => (task.CanvasId, AccountId: task.Provider?.Id,
            task.Settings.Model, Currency: task.Provider?.Currency)).Select(group =>
        {
            var last = group.MaxBy(task => task.CreatedAt)!;
            return new TaskCostSummary(group.Key.CanvasId, canvases[group.Key.CanvasId], group.Key.AccountId,
                last.Provider?.Name ?? "", group.Key.Model ?? "", last.Provider?.ModelName ?? group.Key.Model ?? "", group.Key.Currency,
                group.Count(), group.Sum(task => task.EstimatedCost ?? 0m), group.Sum(task => task.ActualCost ?? 0m),
                group.Count(task => task.EstimatedCost is null), group.Count(task => task.ActualCost is null));
        }).ToArray();
    }

    private sealed class ProviderRun(ProviderAccount account, DateTimeOffset now)
    {
        internal ProviderAccount Account { get; } = account;
        internal DateTimeOffset Started { get; } = now;
        internal Task<ProviderOperationResult>? Operation { get; set; }
        internal ComfyMonitor? Monitor { get; set; }
        internal TaskProgress? Progress { get; set; }
        internal bool Cancelling { get; set; }
        internal int PollFailures { get; set; }
        internal DateTimeOffset NextPoll { get; set; } = now;
    }
}
