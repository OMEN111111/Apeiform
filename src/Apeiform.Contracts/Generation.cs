namespace Apeiform.Contracts;

public sealed record GeneratorSettings(string Category, string Channel, string? Model, int Count,
    string Scenario = "success", Guid? ProviderId = null, string? Parameters = null);

public sealed record FrozenInput(Guid NodeId, string Kind, string? Text = null, Guid? AssetId = null,
    string? AssetHash = null, Guid? DependencyTaskId = null, string? TextRole = null, string? AssetKind = null,
    string? Slot = null, string? RemoteTaskId = null, Guid? RemoteProviderId = null);

public sealed record GenerationOutput(Guid NodeId, double X, double Y, double Width, double Height,
    string Status, Guid? AssetId = null, string? Error = null,
    string? SourceNode = null, string? Label = null, int? OutputIndex = null,
    Guid? TargetNodeId = null, string? TargetSlot = null);

public sealed record GenerationTask(Guid TaskId, Guid RequestId, Guid ProjectId, Guid CanvasId,
    Guid GeneratorId, GeneratorSettings Settings, FrozenInput[] Inputs, GenerationOutput[] Outputs,
    string Status, int Priority, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    string? ErrorCode = null, string? Error = null, Guid? RetryOf = null,
    decimal? EstimatedCost = 0m, decimal? ActualCost = 0m, FrozenProvider? Provider = null, string? RemoteTaskId = null,
    string? ExecutionWorkflow = null, string? DispatchProof = null, Guid? SubmissionGroupId = null);

public sealed record CanvasTaskQueue(GenerationTask[] Tasks, bool Paused, TaskProgress[]? Progress = null);

public sealed record TaskProgress(Guid TaskId, string? Node, long? Value, long? Maximum, string? Preview,
    int? Percent = null, long? ElapsedSeconds = null, long? EstimatedRemainingSeconds = null, string? Stage = null);

public sealed record SubmitGenerationRequest(string ManifestPath, Guid CanvasId, Guid RequestId, Guid[] SelectedNodeIds,
    Guid? TargetMultiViewNodeId = null, string? TargetView = null, string? ViewPrompt = null);

public sealed record CanvasTaskRequest(string ManifestPath, Guid CanvasId);

public sealed record GenerationTaskAction(string ManifestPath, Guid CanvasId, Guid TaskId, Guid? RequestId = null);

public sealed record GenerationPriorityRequest(string ManifestPath, Guid CanvasId, Guid TaskId, int Priority);

public sealed record CanvasPauseRequest(string ManifestPath, Guid CanvasId, bool Paused);
