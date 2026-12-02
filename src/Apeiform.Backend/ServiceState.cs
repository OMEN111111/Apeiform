using System.Diagnostics;
using System.Text.Json;
using Apeiform.Contracts;
using Apeiform.Storage;

namespace Apeiform.Backend;

internal sealed class ServiceState(string dataDirectory)
{
    private const int EventLimit = 256;
    private readonly RecentProjects _recents = new(dataDirectory);
    private readonly GenerationScheduler _generation = new(dataDirectory);
    private readonly Guid _instanceId = Guid.NewGuid();
    private readonly Queue<ServiceEvent> _events = new(EventLimit);
    private long _sequence;

    internal WireResponse Dispatch(WireRequest request)
    {
        if (request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.Method) || request.Method.Length > 80)
            return WireResponse.Failure(request.RequestId, "invalid-request", "A request ID and method are required.");
        if (request.Version != PipeProtocol.Version)
            return WireResponse.Failure(request.RequestId, "unsupported-version", $"Supported protocol version is {PipeProtocol.Version}.");

        try
        {
            object result = request.Method switch
            {
                "projects.create" => CreateProject(RequirePayload<CreateProjectRequest>(request)),
                "projects.open" => OpenProject(RequirePayload<OpenProjectRequest>(request)),
                "projects.recent" => WithoutPayload(request, _recents.Read),
                "canvases.create" => CreateCanvas(RequirePayload<CreateCanvasRequest>(request)),
                "canvases.save" => SaveCanvas(RequirePayload<SaveCanvasRequest>(request)),
                "assets.import" => ImportAsset(RequirePayload<ImportAssetRequest>(request)),
                "tasks.submit" => SubmitTasks(RequirePayload<SubmitGenerationRequest>(request)),
                "tasks.list" => _generation.List(RequirePayload<CanvasTaskRequest>(request)),
                "tasks.cancel" => _generation.Cancel(RequirePayload<GenerationTaskAction>(request), NotifyTask),
                "tasks.retry" => RetryTask(RequirePayload<GenerationTaskAction>(request)),
                "tasks.priority" => _generation.Reorder(RequirePayload<GenerationPriorityRequest>(request), NotifyTask),
                "tasks.pause" => PauseTasks(RequirePayload<CanvasPauseRequest>(request)),
                "service.status" => WithoutPayload(request, () => new ServiceStatus(_instanceId, _generation.PendingCount)),
                "service.events" => GetEvents(RequirePayload<ServiceEventRequest>(request)),
                "service.shutdown" => WithoutPayload(request, () => true),
                _ => throw new BackendException("unknown-method", "Unknown background service method.")
            };
            return WireResponse.Success(request.RequestId, result);
        }
        catch (BackendException error)
        {
            return WireResponse.Failure(request.RequestId, error.Code, error.Message, error.Retryable);
        }
        catch (ProjectException error)
        {
            return WireResponse.Failure(request.RequestId, error.Code, error.Message, error.Retryable);
        }
        catch (UnauthorizedAccessException)
        {
            return WireResponse.Failure(request.RequestId, "access-denied", "The required file or directory could not be accessed.");
        }
        catch (IOException)
        {
            return WireResponse.Failure(request.RequestId, "io-error", "A local file operation could not be confirmed. Refresh before retrying.");
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Background service error: {error.GetType().Name}");
            return WireResponse.Failure(request.RequestId, "internal-error", "The background operation could not be confirmed. Refresh before retrying.");
        }
    }

    private ProjectSnapshot CreateProject(CreateProjectRequest request)
    {
        using var project = ProjectStore.Create(RequireText(request.Directory), RequireText(request.Name));
        return RecordOpen(project.GetSnapshot(), "project.created");
    }

    private ProjectSnapshot OpenProject(OpenProjectRequest request)
    {
        using var project = ProjectStore.Open(RequireText(request.ManifestPath));
        return RecordOpen(project.GetSnapshot(), "project.opened");
    }

    private ProjectSnapshot CreateCanvas(CreateCanvasRequest request)
    {
        using var project = ProjectStore.Open(RequireText(request.ManifestPath));
        project.CreateCanvas(RequireText(request.Name));
        return RecordChange(project.GetSnapshot(), "canvas.created");
    }

    private ProjectSnapshot SaveCanvas(SaveCanvasRequest request)
    {
        if (request.CanvasId == Guid.Empty || request.ExpectedRevision < 0 || request.AssetIds.Contains(Guid.Empty))
            throw new BackendException("invalid-payload", "A canvas ID, valid revision and valid asset IDs are required.");
        using var project = ProjectStore.Open(RequireText(request.ManifestPath));
        project.SaveCanvas(request.CanvasId, request.ExpectedRevision, RequireText(request.Name), request.AssetIds, request.Graph);
        return RecordChange(project.GetSnapshot(), "canvas.saved");
    }

    private ProjectSnapshot ImportAsset(ImportAssetRequest request)
    {
        using var project = ProjectStore.Open(RequireText(request.ManifestPath));
        project.ImportAsset(RequireText(request.SourcePath), RequireText(request.Kind));
        return RecordChange(project.GetSnapshot(), "asset.imported");
    }

    internal void AdvanceTasks() => _generation.Advance(NotifyTask);

    private GenerationTask[] SubmitTasks(SubmitGenerationRequest request)
    {
        GenerationTask[] tasks = _generation.Submit(request);
        foreach (GenerationTask task in tasks.Where(GenerationScheduler.IsActive))
            NotifyTask(request.ManifestPath, task);
        return tasks;
    }

    private CanvasTaskQueue RetryTask(GenerationTaskAction request)
    {
        CanvasTaskQueue queue = _generation.Retry(request);
        GenerationTask? task = queue.Tasks.FirstOrDefault(candidate =>
            candidate.RequestId == request.RequestId && candidate.RetryOf == request.TaskId);
        if (task is not null && GenerationScheduler.IsActive(task))
            NotifyTask(request.ManifestPath, task);
        return queue;
    }

    private CanvasTaskQueue PauseTasks(CanvasPauseRequest request)
    {
        CanvasTaskQueue queue = _generation.Pause(request);
        AppendEvent("tasks.queue-changed", request.ManifestPath, request.CanvasId);
        return queue;
    }

    private void NotifyTask(string path, GenerationTask task) => AppendEvent(
        GenerationScheduler.IsActive(task) ? "task.changed" : "task.finished", path, task.CanvasId, task.TaskId);

    private ProjectSnapshot RecordOpen(ProjectSnapshot project, string eventType)
    {
        try
        {
            _recents.Record(project);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BackendException)
        {
            // The project has already opened. Let the caller refresh recent-list state separately.
            AppendEvent("recents.update-failed", project.ManifestPath);
        }
        return RecordChange(project, eventType);
    }

    private ProjectSnapshot RecordChange(ProjectSnapshot project, string eventType)
    {
        AppendEvent(eventType, project.ManifestPath);
        return project;
    }

    private void AppendEvent(string eventType, string manifestPath, Guid? canvasId = null, Guid? taskId = null)
    {
        if (_events.Count == EventLimit) _events.Dequeue();
        _events.Enqueue(new ServiceEvent(++_sequence, eventType, manifestPath, canvasId, taskId));
    }

    private ServiceEventBatch GetEvents(ServiceEventRequest request)
    {
        if (request.AfterSequence < 0) throw new BackendException("invalid-payload", "The event sequence cannot be negative.");
        long earliest = _events.TryPeek(out ServiceEvent? first) ? first.Sequence : _sequence + 1;
        bool reset = request.ServiceInstanceId is Guid id && id != _instanceId
            || request.AfterSequence > _sequence || request.AfterSequence < earliest - 1;
        ServiceEvent[] events = _events.Where(item => reset || item.Sequence > request.AfterSequence).ToArray();
        return new ServiceEventBatch(_instanceId, _sequence, reset, events);
    }

    private static T RequirePayload<T>(WireRequest request) where T : class
    {
        try
        {
            if (request.Payload is JsonElement { ValueKind: JsonValueKind.Object } payload
                && payload.Deserialize<T>(PipeProtocol.Json) is { } value)
                return value;
        }
        catch (JsonException)
        {
        }
        throw new BackendException("invalid-payload", "Missing or invalid method parameters.");
    }

    private static T WithoutPayload<T>(WireRequest request, Func<T> function)
    {
        if (request.Payload is not null) throw new BackendException("invalid-payload", "This method takes no parameters.");
        return function();
    }

    private static string RequireText(string value) => !string.IsNullOrWhiteSpace(value)
        ? value : throw new BackendException("invalid-payload", "A required text parameter is empty.");
}
