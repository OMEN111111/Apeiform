namespace Apeiform.Contracts;

public sealed record ProjectSnapshot(Guid ProjectId, string Name, string ManifestPath,
    CanvasSnapshot[] Canvases, AssetSnapshot[] Assets);

public sealed record CanvasSnapshot(Guid CanvasId, string Name, long Revision, Guid[] AssetIds, CanvasGraph? Graph = null);

public sealed record AssetSnapshot(Guid AssetId, string Kind, string Name, string RelativePath,
    string Sha256, long SizeBytes, bool ChangedOnDisk = false, bool Missing = false);

public sealed record CreateProjectRequest(string Directory, string Name);

public sealed record OpenProjectRequest(string ManifestPath);

public sealed record CreateCanvasRequest(string ManifestPath, string Name);

public sealed record SaveCanvasRequest(string ManifestPath, Guid CanvasId, long ExpectedRevision,
    string Name, Guid[] AssetIds, CanvasGraph? Graph = null);

public sealed record ImportAssetRequest(string ManifestPath, string SourcePath, string Kind);

public sealed record RecentProject(string ManifestPath, string Name, DateTimeOffset OpenedAt);

public sealed class ProjectException(string code, string message, bool retryable = false) : Exception(message)
{
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
}
