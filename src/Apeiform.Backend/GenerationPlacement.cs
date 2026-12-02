using Apeiform.Contracts;

namespace Apeiform.Backend;

internal static class GenerationPlacement
{
    private const double Width = 200, Height = 136, Gap = 24;

    internal static List<Area> Occupied(CanvasGraph graph, IEnumerable<GenerationTask> previous)
    {
        var nodes = graph.Nodes.Select(node => node.Id).ToHashSet();
        var hidden = graph.HiddenOutputIds.ToHashSet();
        var occupied = graph.Nodes.Select(node => new Area(node.X, node.Y, node.Width, node.Height)).ToList();
        foreach (GenerationOutput output in previous.SelectMany(task => task.Outputs))
            if (!nodes.Contains(output.NodeId) && !hidden.Contains(output.NodeId))
                occupied.Add(new Area(output.X, output.Y, output.Width, output.Height));
        return occupied;
    }

    internal static GenerationOutput[] Reserve(CanvasNode generator, int count, string status, List<Area> occupied)
    {
        int columns = Math.Min(count, 2), rows = (count + columns - 1) / columns;
        double x = generator.X + generator.Width + Gap, y = generator.Y;
        double footprintWidth = columns * Width + (columns - 1) * Gap;
        double footprintHeight = rows * Height + (rows - 1) * Gap;
        var footprint = new Area(x, y, footprintWidth, footprintHeight);
        if (occupied.Any(area => area.Overlaps(footprint)))
        {
            x = generator.X;
            y = generator.Y + generator.Height + Gap;
            foreach (Area area in occupied.OrderBy(area => area.Y))
                if (area.Overlaps(new Area(x, y, footprintWidth, footprintHeight)))
                    y = area.Y + area.Height + Gap;
        }

        return Enumerable.Range(0, count).Select(index =>
        {
            double left = x + (index % columns) * (Width + Gap);
            double top = y + (index / columns) * (Height + Gap);
            occupied.Add(new Area(left, top, Width, Height));
            return new GenerationOutput(Guid.NewGuid(), left, top, Width, Height, status);
        }).ToArray();
    }

    internal readonly record struct Area(double X, double Y, double Width, double Height)
    {
        internal bool Overlaps(Area other) => X < other.X + other.Width && other.X < X + Width &&
            Y < other.Y + other.Height && other.Y < Y + Height;
    }
}
