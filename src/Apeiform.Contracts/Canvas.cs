namespace Apeiform.Contracts;

public sealed record CanvasViewport(double X, double Y, double Zoom);

public sealed record MultiViewSlot(string View, Guid? AssetId = null, Guid? TaskId = null);

public sealed record MultiViewData(string Mode, MultiViewSlot[] Slots);

public sealed record MultiViewGenData(string Mode, string[] Views, Guid? TargetNodeId = null);

public sealed record KeyframesData(Guid? FirstAssetId = null, Guid? LastAssetId = null);

public sealed record ManifestNodeData(Guid ManifestId);

public sealed record WorkflowStageData(
    string StageType,
    string Status = "pending",
    Guid? ManifestId = null,
    string? Notes = null,
    Guid? TemplateInstanceId = null);

public sealed record ConfirmationGateData(
    string GateCode,
    string Status = "pending",
    Guid? ManifestId = null,
    string? Notes = null,
    DateTimeOffset? LastDecidedAt = null,
    string? LastDecidedBy = null,
    Guid? TemplateInstanceId = null);

public sealed record AgentBatchItemData(
    string Code,
    string Name,
    string TemplateType,
    double Length,
    double Width,
    double Height,
    string Instructions = "",
    string Status = "pending",
    int Attempts = 0,
    Guid? ItemId = null,
    Guid? TaskId = null,
    Guid? ExportedAssetId = null,
    Guid? PreviewAssetId = null,
    string? ExportRelativePath = null,
    string? Error = null);

public sealed record AgentTaskData(
    string TaskType = "free",
    string Instructions = "",
    string ChannelId = "",
    string ModelId = "",
    string Status = "idle",
    int Progress = 0,
    string? Summary = null,
    string? Error = null,
    Guid? SessionId = null,
    Guid? TurnId = null,
    Guid? InternalManifestId = null,
    int RunCount = 0,
    Guid? RunId = null,
    AgentBatchItemData[]? BatchItems = null,
    string? ReasoningEffort = null);

public sealed record AgentResultData(
    string TaskType,
    Guid? PreviewAssetId = null,
    string? ExportRelativePath = null,
    double? MeasuredLength = null,
    double? MeasuredWidth = null,
    double? MeasuredHeight = null,
    string? Summary = null,
    string? BlendRelativePath = null,
    string? GlbRelativePath = null,
    string? FbxRelativePath = null);

public sealed record CanvasEdge(Guid From, Guid To, string Kind = "workflow");

public sealed record CanvasNode(Guid Id, string Kind, double X, double Y, double Width, double Height,
    string? Title = null, string? Text = null, Guid? AssetId = null, Guid? GroupId = null,
    bool Collapsed = false, GeneratorSettings? Generator = null, Guid? TaskId = null, string? TextRole = null,
    MultiViewData? MultiView = null, MultiViewGenData? MultiViewGen = null, KeyframesData? Keyframes = null,
    string? StageTag = null, ManifestNodeData? Manifest = null, WorkflowStageData? Stage = null,
    ConfirmationGateData? Gate = null, AgentTaskData? Agent = null, AgentResultData? AgentResult = null);

public sealed record CanvasGraph(CanvasViewport Viewport, CanvasNode[] Nodes, Guid[] HiddenOutputIds,
    string EdgeFilter = "all", CanvasEdge[]? Edges = null);

public static class MultiViewCatalog
{
    public static readonly string[] Mode1Views = ["front", "back", "left", "right", "top"];

    public static readonly string[] Mode2Views =
    [
        "front", "back", "left", "right", "top", "left45", "right45",
        "top45", "bottom", "bottom45",
    ];

    public static readonly string[] AllViews = Mode2Views;

    public static string[] ViewsForMode(string? mode) => mode switch
    {
        "mode1" or "mode2" or "all" => AllViews,
        _ => [],
    };

    public static bool IsValidView(string? view) => view is not null && AllViews.Contains(view, StringComparer.Ordinal);
}

public static class AgentTaskCatalog
{
    public static readonly string[] TaskTypes = ["blender_model", "blender_model_batch", "assembly", "material", "acceptance", "free"];
    public static readonly string[] Statuses = ["idle", "running", "succeeded", "failed", "cancelled"];

    public static bool IsValidTaskType(string? value) =>
        value is not null && TaskTypes.Contains(value, StringComparer.Ordinal);

    public static bool IsValidStatus(string? value) =>
        value is not null && Statuses.Contains(value, StringComparer.Ordinal);

    public static bool IsValidBatchStatus(string? value) =>
        value is "pending" or "queued" or "running" or "succeeded" or "failed" or "cancelled";
}
