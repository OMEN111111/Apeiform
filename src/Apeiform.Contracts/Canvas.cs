namespace Apeiform.Contracts;

public sealed record CanvasViewport(double X, double Y, double Zoom);

public sealed record CanvasNode(Guid Id, string Kind, double X, double Y, double Width, double Height,
    string? Title = null, string? Text = null, Guid? AssetId = null, Guid? GroupId = null,
    bool Collapsed = false, GeneratorSettings? Generator = null, Guid? TaskId = null, string? TextRole = null);

public sealed record CanvasGraph(CanvasViewport Viewport, CanvasNode[] Nodes, Guid[] HiddenOutputIds,
    string EdgeFilter = "all");
