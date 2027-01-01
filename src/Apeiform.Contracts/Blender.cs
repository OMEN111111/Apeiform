namespace Apeiform.Contracts;

public static class BlenderModelingCatalog
{
    public const string OfficialMcpRepoUrl = "https://projects.blender.org/lab/blender_mcp";
    public const string OfficialMcpWebsiteUrl = "https://www.blender.org/lab/mcp-server/";
    public const string OfficialMcpPinnedTag = "v1.0.3";
    public const string DefaultBridgeHost = "127.0.0.1";
    public const int DefaultBridgePort = 9876;

    public static readonly string[] TemplateTypes =
    [
        "wall_segment",
        "arch_wall",
        "pillar",
        "steps",
        "window_wall",
        "box_block",
    ];

    public static readonly string[] ExportFormats = ["glb", "fbx"];

    public static readonly string[] ExecutionModes = ["auto", "headless", "live_bridge"];

    public static bool IsValidTemplateType(string? value) =>
        value is not null && TemplateTypes.Contains(value, StringComparer.Ordinal);

    public static bool IsValidExportFormat(string? value) =>
        value is not null && ExportFormats.Contains(value, StringComparer.OrdinalIgnoreCase);

    public static bool IsValidExecutionMode(string? value) =>
        value is not null && ExecutionModes.Contains(value, StringComparer.Ordinal);
}

public sealed record BlenderTemplateSpec(
    string TemplateType,
    string DisplayName,
    string Description,
    string[] SupportedParameters);

public sealed record BlenderStatusInfo(
    bool Installed,
    string? ExecutablePath,
    string? CustomExecutablePath,
    string? Version,
    bool MeetsMinVersion,
    bool UvAvailable,
    bool McpServerInstalled,
    string? McpServerPath,
    string? McpServerVersion,
    bool OfficialAddonDetectedInUserConfig,
    bool LiveBridgeReachable,
    string BridgeHost,
    int BridgePort,
    string ExecutionMode,
    string OfficialRepoUrl,
    string ManualAddonHint,
    string[] Warnings,
    BlenderTemplateSpec[] Templates);

public sealed record BlenderConfigSaveRequest(
    string? ExecutablePath = null,
    string? BridgeHost = null,
    int? BridgePort = null,
    string? ExecutionMode = null);

public sealed record BlenderModelingParameters(
    double? ArchWidth = null,
    double? ArchHeight = null,
    int? ArchSegments = null,
    double? BevelWidth = null,
    double? BaseboardHeight = null,
    double? CorniceHeight = null,
    int? Sides = null,
    double? BaseHeight = null,
    double? CapitalHeight = null,
    bool? Fluted = null,
    int? StepCount = null,
    double? NosingDepth = null,
    double? WindowWidth = null,
    double? WindowHeight = null,
    double? SillHeight = null,
    double? FrameThickness = null);

public sealed record BlenderModelingTaskRecord(
    Guid TaskId,
    Guid? CanvasId,
    Guid? StageNodeId,
    Guid? ManifestId,
    Guid? ManifestItemId,
    string ItemCode,
    string ItemName,
    string TemplateType,
    string ParametersJson,
    string Status,
    string ExecutionBackend,
    string BlendRelativePath,
    string? BackupRelativePath,
    string? BackupSha256,
    string? ExportRelativePath,
    string ExportFormat,
    string? PreviewRelativePath,
    Guid? ExportedAssetId,
    Guid? PreviewAssetId,
    double? MeasuredLength,
    double? MeasuredWidth,
    double? MeasuredHeight,
    double[]? MeasuredPivot,
    int? TriangleCount,
    string[] MaterialSlots,
    bool DimensionsWithinTolerance,
    bool PivotVerified,
    string? ErrorCode,
    string? ErrorMessage,
    string ActorSource,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record BlenderModelingAuditEntry(
    Guid AuditId,
    Guid? TaskId,
    Guid? ManifestId,
    string? ItemCode,
    string Action,
    string ActorSource,
    string ExecutionBackend,
    string? TargetPath,
    string? BackupPath,
    string? BackupSha256,
    string Outcome,
    string? Summary,
    DateTimeOffset CreatedAt,
    Guid? CanvasId = null);

public sealed record BlenderRunModelingRequest(
    string ManifestPath,
    Guid ManifestId,
    Guid? CanvasId = null,
    Guid? StageNodeId = null,
    Guid? ItemId = null,
    string? ItemCode = null,
    string TemplateType = "arch_wall",
    BlenderModelingParameters? Parameters = null,
    string ExportFormat = "glb",
    string? BlendRelativePath = null,
    string? ExportRelativePath = null,
    bool OverwriteExisting = false,
    bool RenderPreview = true,
    bool WriteBackManifest = true);

public sealed record BlenderRunModelingResult(
    BlenderModelingTaskRecord Task,
    ManifestItem? UpdatedManifestItem,
    AssetSnapshot? ExportedAsset,
    AssetSnapshot? PreviewAsset,
    string Summary);

public sealed record BlenderAssemblyPart(
    Guid AssetId,
    double[] Position,
    double[] RotationDeg,
    double[] Scale);

public sealed record BlenderRunAssemblyRequest(
    string ManifestPath,
    Guid CanvasId,
    BlenderAssemblyPart[] Parts,
    Guid? AgentNodeId = null,
    Guid? AgentRunId = null,
    string? ReferenceNote = null,
    string ExportFormat = "glb",
    string? BlendRelativePath = null,
    string? ExportRelativePath = null,
    bool OverwriteExisting = false,
    bool RenderPreview = true,
    string? ResultTitle = null,
    double GridUnitMeters = 0.25,
    bool SnapToGrid = true,
    bool AlignToGround = true);

public sealed record BlenderRunAssemblyResult(
    BlenderModelingTaskRecord Task,
    AssetSnapshot ExportedAsset,
    AssetSnapshot? PreviewAsset,
    string Summary);

public sealed record BlenderMaterialTextureInput(string Kind, Guid AssetId);

public sealed record BlenderRunMaterialRequest(
    string ManifestPath,
    Guid CanvasId,
    Guid SourceModelAssetId,
    string Prompt,
    Guid? AgentNodeId = null,
    Guid? AgentRunId = null,
    Guid? ProviderId = null,
    string? ModelId = null,
    string[]? TextureKinds = null,
    Guid[]? ReferenceAssetIds = null,
    BlenderMaterialTextureInput[]? TextureAssets = null,
    string ExportFormat = "glb",
    string? BlendRelativePath = null,
    string? ExportRelativePath = null,
    bool OverwriteExisting = false,
    bool RenderPreview = true,
    string? ResultTitle = null);

public sealed record BlenderRunMaterialResult(
    BlenderModelingTaskRecord Task,
    AssetSnapshot ExportedAsset,
    AssetSnapshot? PreviewAsset,
    AssetSnapshot[] TextureAssets,
    string Summary);

public sealed record BlenderRunAcceptanceRequest(
    string ManifestPath,
    Guid CanvasId,
    Guid SourceModelAssetId,
    Guid? AgentNodeId = null,
    Guid? AgentRunId = null,
    bool OverwriteExisting = false,
    bool RenderPreview = true,
    string? ResultTitle = null);

public sealed record BlenderRunAcceptanceResult(
    BlenderModelingTaskRecord Task,
    AssetSnapshot ExportedAsset,
    AssetSnapshot? PreviewAsset,
    string BlendRelativePath,
    string GlbRelativePath,
    string FbxRelativePath,
    string PreviewRelativePath,
    string Summary);

public sealed record BlenderTaskListRequest(
    string ManifestPath,
    Guid? CanvasId = null,
    Guid? ManifestId = null,
    Guid? StageNodeId = null,
    int Limit = 50);

public sealed record BlenderTaskListResult(
    BlenderModelingTaskRecord[] Tasks,
    BlenderModelingAuditEntry[] Audits);

public sealed record BlenderInspectSceneRequest(
    string ManifestPath,
    string? BlendRelativePath = null,
    bool UseLiveBridge = false);

public sealed record BlenderSceneObjectInfo(
    string Name,
    string Type,
    double[] DimensionsMeters,
    double[] LocationMeters,
    int TriangleCount,
    string[] MaterialSlots);

public sealed record BlenderInspectSceneResult(
    string Source,
    string? BlendRelativePath,
    string SceneName,
    string RenderEngine,
    int ObjectCount,
    int MeshCount,
    BlenderSceneObjectInfo[] Objects);

public sealed record BlenderExecutePythonRequest(
    string ManifestPath,
    string Code,
    string? BlendRelativePath = null,
    bool UseLiveBridge = false,
    bool SaveBlendAfter = false);

public sealed record BlenderExecutePythonResult(
    bool Ok,
    string ExecutionBackend,
    string? BlendRelativePath,
    string? BackupRelativePath,
    string? BackupSha256,
    string? ResultJson,
    string? StdOut,
    string? ErrorMessage);
