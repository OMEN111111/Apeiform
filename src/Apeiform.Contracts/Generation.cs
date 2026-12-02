namespace Apeiform.Contracts;

public sealed record GeneratorSettings(string Category, string Channel, string? Model, int Count,
    string Scenario = "success");

public sealed record FrozenInput(Guid NodeId, string Kind, string? Text = null, Guid? AssetId = null,
    string? AssetHash = null, Guid? DependencyTaskId = null);

public sealed record GenerationOutput(Guid NodeId, double X, double Y, double Width, double Height,
    string Status, Guid? AssetId = null, string? Error = null);

public sealed record GenerationTask(Guid TaskId, Guid RequestId, Guid ProjectId, Guid CanvasId,
    Guid GeneratorId, GeneratorSettings Settings, FrozenInput[] Inputs, GenerationOutput[] Outputs,
    string Status, int Priority, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    string? ErrorCode = null, string? Error = null, Guid? RetryOf = null,
    decimal EstimatedCost = 0m, decimal ActualCost = 0m);

public sealed record CanvasTaskQueue(GenerationTask[] Tasks, bool Paused);

public sealed record SubmitGenerationRequest(string ManifestPath, Guid CanvasId, Guid RequestId, Guid[] SelectedNodeIds);

public sealed record CanvasTaskRequest(string ManifestPath, Guid CanvasId);

public sealed record GenerationTaskAction(string ManifestPath, Guid CanvasId, Guid TaskId, Guid? RequestId = null);

public sealed record GenerationPriorityRequest(string ManifestPath, Guid CanvasId, Guid TaskId, int Priority);

public sealed record CanvasPauseRequest(string ManifestPath, Guid CanvasId, bool Paused);
