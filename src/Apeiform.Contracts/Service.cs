namespace Apeiform.Contracts;

public sealed record ServiceStatus(Guid ServiceInstanceId, int PendingJobs);

public sealed record ServiceEventRequest(long AfterSequence, Guid? ServiceInstanceId = null);

public sealed record ServiceEvent(long Sequence, string Type, string? ManifestPath, Guid? CanvasId = null, Guid? TaskId = null);

public sealed record ServiceEventBatch(Guid ServiceInstanceId, long LastSequence, bool Reset, ServiceEvent[] Events);
