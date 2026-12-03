namespace Apeiform.Contracts;

public sealed record CanvasViewport(double X, double Y, double Zoom);

public sealed record MultiViewSlot(string View, Guid? AssetId = null, Guid? TaskId = null);

public sealed record MultiViewData(string Mode, MultiViewSlot[] Slots);

public sealed record MultiViewGenData(string Mode, string[] Views, Guid? TargetNodeId = null);

public sealed record CanvasNode(Guid Id, string Kind, double X, double Y, double Width, double Height,
    string? Title = null, string? Text = null, Guid? AssetId = null, Guid? GroupId = null,
    bool Collapsed = false, GeneratorSettings? Generator = null, Guid? TaskId = null, string? TextRole = null,
    MultiViewData? MultiView = null, MultiViewGenData? MultiViewGen = null);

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

    public static string[] ViewsForMode(string? mode) => mode switch
    {
        "mode1" => Mode1Views,
        "mode2" => Mode2Views,
        _ => [],
    };

    public static bool IsValidView(string? view) => view is not null && Mode2Views.Contains(view, StringComparer.Ordinal);
}
