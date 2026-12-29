namespace Apeiform.Contracts;

public static class ManifestCatalog
{
    public static readonly string[] Categories = ["A", "B", "M"];

    public static readonly string[] Units = ["m", "cm", "mm"];

    public static readonly string[] PivotConventions =
    [
        "bottom_center",
        "bottom_left_back",
        "center",
        "origin",
        "custom",
    ];

    public static readonly string[] MaterialModes = ["tileable", "trim_sheet", "unique"];

    public static readonly string[] SourceRoutes =
    [
        "local_library",
        "online",
        "cc0",
        "custom_modeling",
        "image_to_3d",
    ];

    public static readonly string[] ItemStatuses =
    [
        "planned",
        "concept",
        "orthographic",
        "generating",
        "modeling",
        "review",
        "approved",
        "assembled",
        "exported",
    ];

    public static readonly string[] ConfirmedStatuses = ["approved", "assembled", "exported"];

    public static readonly string[] StageTypes =
    [
        "reference",
        "concept",
        "orthographic",
        "modular_split",
        "asset_production",
        "material",
        "assembly_preview",
    ];

    public static readonly string[] StageStatuses =
    [
        "pending",
        "in_progress",
        "awaiting_review",
        "completed",
        "blocked",
    ];

    public static readonly string[] GateStatuses = ["pending", "approved", "rejected"];

    public static readonly string[] GateCodes = ["G1", "G2", "G3", "G4", "G5", "G6", "G7", "G8"];

    public static readonly string[] CoordinatePresets = ["blender", "apeiform"];

    public static readonly string[] ImportConflictStrategies = ["reject", "skip", "overwrite", "rename"];

    public static readonly string[] CallerSources = ["ui", "agent"];

    public static bool IsConfirmedStatus(string? status) =>
        status is not null && ConfirmedStatuses.Contains(status, StringComparer.OrdinalIgnoreCase);

    public static bool IsValidStageType(string? stageType) =>
        stageType is not null && StageTypes.Contains(stageType, StringComparer.Ordinal);

    public static bool IsValidStageStatus(string? status) =>
        status is not null && StageStatuses.Contains(status, StringComparer.Ordinal);

    public static bool IsValidGateStatus(string? status) =>
        status is not null && GateStatuses.Contains(status, StringComparer.Ordinal);
}

public sealed record ManifestDimensions(double Length, double Width, double Height, string Unit = "m");

public sealed record ManifestPivot(string Convention = "bottom_center", double[]? Offset = null);

public sealed record ManifestMaterialSlot(
    string SlotName,
    string Mode = "tileable",
    string? LinkedCode = null,
    double? UvScaleMeters = null);

public sealed record ManifestSourceInfo(
    string Route = "custom_modeling",
    string? OriginNote = null,
    string? LicenseType = null,
    string? Author = null,
    string? LicenseUrl = null,
    string? SourceUrl = null);

public sealed record ManifestTransform(
    double[]? Position = null,
    double[]? RotationDeg = null,
    double[]? Scale = null);

public sealed record ManifestItem(
    Guid ItemId,
    Guid ManifestId,
    long Revision,
    string ContentSha256,
    string Code,
    string Name,
    string Category,
    string? SubCategory,
    ManifestDimensions Dimensions,
    ManifestPivot Pivot,
    ManifestMaterialSlot[] MaterialSlots,
    ManifestSourceInfo Source,
    string Status,
    string[] DependsOnCodes,
    ManifestTransform Transform,
    Guid[] LinkedNodeIds,
    Guid? AssetId,
    string[] FileRefs,
    string? Notes,
    string LastModifiedBy,
    bool PendingApproval,
    string? PreviousApprovedStatus,
    string? PendingApprovalNote,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record ManifestAuditEntry(
    Guid AuditId,
    Guid? ManifestId,
    string? ManifestNameSnapshot,
    Guid? ItemId,
    string? ItemCode,
    Guid? GateNodeId,
    string Action,
    string ActorSource,
    string? FromStatus,
    string? ToStatus,
    string? Note,
    DateTimeOffset CreatedAt);

public sealed record ManifestSummary(
    Guid ManifestId,
    Guid? CanvasId,
    string Name,
    long Revision,
    double GridUnitMeters,
    string CoordinatePreset,
    string? Notes,
    int TotalItems,
    Dictionary<string, int> CategoryCounts,
    Dictionary<string, int> StatusCounts,
    int PendingApprovalCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record ManifestDocument(
    Guid ManifestId,
    Guid? CanvasId,
    string Name,
    long Revision,
    double GridUnitMeters,
    string CoordinatePreset,
    string? Notes,
    ManifestItem[] Items,
    ManifestAuditEntry[] RecentAudit,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record ManifestItemDetail(
    ManifestItem Item,
    string[] DependentCodes,
    ManifestAuditEntry[] AuditEntries);

public sealed record ManifestItemInput(
    string? Code,
    string Name,
    string Category,
    string? SubCategory = null,
    ManifestDimensions? Dimensions = null,
    ManifestPivot? Pivot = null,
    ManifestMaterialSlot[]? MaterialSlots = null,
    ManifestSourceInfo? Source = null,
    string Status = "planned",
    string[]? DependsOnCodes = null,
    ManifestTransform? Transform = null,
    Guid[]? LinkedNodeIds = null,
    Guid? AssetId = null,
    string[]? FileRefs = null,
    string? Notes = null);

public sealed record ManifestListRequest(string ManifestPath);

public sealed record ManifestGetRequest(string ManifestPath, Guid ManifestId);

public sealed record ManifestCreateRequest(
    string ManifestPath,
    string Name,
    Guid? CanvasId = null,
    double GridUnitMeters = 0.25,
    string CoordinatePreset = "blender",
    string? Notes = null,
    string? Source = null);

public sealed record ManifestUpdateRequest(
    string ManifestPath,
    Guid ManifestId,
    long ExpectedRevision,
    string Name,
    double GridUnitMeters = 0.25,
    string CoordinatePreset = "blender",
    string? Notes = null,
    string? Source = null);

public sealed record ManifestDeleteRequest(string ManifestPath, Guid ManifestId, string? Source = null);

public sealed record ManifestNextCodeRequest(string ManifestPath, string Category);

public sealed record ManifestNextCodeResult(string Category, string Code);

public sealed record ManifestItemGetRequest(string ManifestPath, Guid ManifestId, Guid ItemId);

public sealed record ManifestItemCreateRequest(
    string ManifestPath,
    Guid ManifestId,
    ManifestItemInput Item,
    string? Source = null,
    string? ChangeNote = null);

public sealed record ManifestItemUpdateRequest(
    string ManifestPath,
    Guid ManifestId,
    Guid ItemId,
    long ExpectedRevision,
    ManifestItemInput Item,
    string? Source = null,
    string? ChangeNote = null);

public sealed record ManifestItemDeleteRequest(
    string ManifestPath,
    Guid ManifestId,
    Guid ItemId,
    long ExpectedRevision,
    bool DetachDependents = false,
    string? Source = null);

public sealed record ManifestItemDeleteResult(
    bool Deleted,
    string DeletedCode,
    string[] DetachedFromCodes);

public sealed record ManifestItemDecideRequest(
    string ManifestPath,
    Guid ManifestId,
    Guid ItemId,
    long ExpectedRevision,
    string ExpectedContentSha256,
    string Decision,
    string? Note = null,
    string? TargetStatus = null,
    string? Source = null);

public sealed record ManifestExportRequest(string ManifestPath, Guid ManifestId);

public sealed record ManifestExportResult(
    Guid ManifestId,
    string Name,
    int SchemaVersion,
    string Json);

public sealed record ManifestImportRequest(
    string ManifestPath,
    Guid? TargetManifestId,
    string Json,
    string ConflictStrategy = "reject",
    Guid? CanvasId = null,
    string? Source = null);

public sealed record ManifestImportResult(
    ManifestDocument Manifest,
    int ImportedCount,
    int UpdatedCount,
    int SkippedCount,
    int RenamedCount,
    Dictionary<string, string> CodeRemap);

public sealed record ManifestGateDecideRequest(
    string ManifestPath,
    Guid CanvasId,
    long ExpectedCanvasRevision,
    Guid RequestId,
    Guid GateNodeId,
    string GateCode,
    string Decision,
    string? Note = null,
    string? Source = null);

public sealed record ManifestGateDecideResult(
    ManifestAuditEntry Audit,
    ProjectSnapshot Project);

public sealed record ManifestAuditListRequest(
    string ManifestPath,
    Guid? ManifestId = null,
    Guid? GateNodeId = null,
    string? ItemCode = null,
    int Limit = 100);
