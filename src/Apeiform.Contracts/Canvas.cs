namespace Apeiform.Contracts;

public sealed record CanvasViewport(double X, double Y, double Zoom);

public sealed record MultiViewSlot(string View, Guid? AssetId = null, Guid? TaskId = null);

public sealed record MultiViewData(string Mode, MultiViewSlot[] Slots);

public sealed record MultiViewGenData(string Mode, string[] Views, Guid? TargetNodeId = null);

public sealed record KeyframesData(Guid? FirstAssetId = null, Guid? LastAssetId = null);

public sealed record CanvasNode(Guid Id, string Kind, double X, double Y, double Width, double Height,
    string? Title = null, string? Text = null, Guid? AssetId = null, Guid? GroupId = null,
    bool Collapsed = false, GeneratorSettings? Generator = null, Guid? TaskId = null, string? TextRole = null,
    MultiViewData? MultiView = null, MultiViewGenData? MultiViewGen = null, KeyframesData? Keyframes = null);

public sealed record CanvasGraph(CanvasViewport Viewport, CanvasNode[] Nodes, Guid[] HiddenOutputIds,
    string EdgeFilter = "all");

public static class MultiViewCatalog
{
    public static readonly string[] Mode1Views = ["front", "top", "bottom", "left", "right"];

    public static readonly string[] Mode2Views =
    [
        "front", "top", "bottom", "left", "right",
        "back", "left45", "right45", "top45", "bottom45",
    ];

    public static readonly string[] AllViews = Mode2Views;

    public static string[] ViewsForMode(string? mode) => mode switch
    {
        "mode1" or "mode2" or "all" => AllViews,
        _ => [],
    };

    public static bool IsValidView(string? view) => view is not null && AllViews.Contains(view, StringComparer.Ordinal);
}
