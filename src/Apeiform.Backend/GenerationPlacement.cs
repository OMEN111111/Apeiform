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
        double footprintWidth = columns * Width + (columns - 1) * Gap;
        double footprintHeight = rows * Height + (rows - 1) * Gap;
        var candidates = new List<(double X, double Y)>
        {
            (generator.X + generator.Width + Gap, generator.Y),
            (generator.X, generator.Y + generator.Height + Gap),
            (generator.X - footprintWidth - Gap, generator.Y),
            (generator.X + generator.Width + Gap, generator.Y + Math.Max(generator.Height, Height) + Gap),
            (generator.X, generator.Y + Math.Max(generator.Height, Height) + Gap),
        };
        foreach (Area area in occupied.OrderBy(area => area.Y).ThenBy(area => area.X))
        {
            candidates.Add((area.X + area.Width + Gap, area.Y));
            candidates.Add((area.X, area.Y + area.Height + Gap));
            candidates.Add((area.X - footprintWidth - Gap, area.Y));
        }
        (double X, double Y) origin = (generator.X, generator.Y + generator.Height + Gap);
        bool found = false;
        foreach (var candidate in candidates)
        {
            if (occupied.Any(area => area.Overlaps(new Area(candidate.X, candidate.Y, footprintWidth, footprintHeight))))
                continue;
            origin = candidate;
            found = true;
            break;
        }
        if (!found)
        {
            double bottom = occupied.Count > 0
                ? occupied.Max(area => area.Y + area.Height) + Gap
                : generator.Y + generator.Height + Gap;
            origin = (generator.X, bottom);
            while (occupied.Any(area => area.Overlaps(new Area(origin.X, origin.Y, footprintWidth, footprintHeight))))
                origin.Y += footprintHeight + Gap;
        }

        return Enumerable.Range(0, count).Select(index =>
        {
            double left = origin.X + (index % columns) * (Width + Gap);
            double top = origin.Y + (index / columns) * (Height + Gap);
            occupied.Add(new Area(left, top, Width, Height));
            return new GenerationOutput(Guid.NewGuid(), left, top, Width, Height, status);
        }).ToArray();
    }

    internal static GenerationOutput[] ReserveWorkflow(CanvasNode generator, WorkflowOutputEndpoint[] endpoints, string status, List<Area> occupied)
    {
        if (endpoints.Length == 0) return Reserve(generator, Math.Clamp(generator.Generator?.Count ?? 1, 1, 8), status, occupied);
        var slots = new List<(string? SourceNode, string? Label, int OutputIndex)>();
        foreach (var ep in endpoints)
        {
            int count = Math.Clamp(ep.ExpectedCount ?? 1, 1, 8);
            for (int i = 0; i < count; i++)
            {
                if (slots.Count >= 8) break;
                slots.Add((ep.Node, ep.Label, i));
            }
            if (slots.Count >= 8) break;
        }
        var reserved = Reserve(generator, slots.Count, status, occupied);
        for (int i = 0; i < reserved.Length; i++)
        {
            reserved[i] = reserved[i] with { SourceNode = slots[i].SourceNode, Label = slots[i].Label, OutputIndex = slots[i].OutputIndex };
        }
        return reserved;
    }

    internal static GenerationOutput[] Append(GenerationOutput[] existing, int targetCount, string status, List<Area> occupied)
    {
        if (targetCount <= existing.Length) return existing;
        var list = new List<GenerationOutput>(existing);
        double anchorX = existing.Length > 0 ? existing.Min(o => o.X) : 0;
        double startY = existing.Length > 0 ? existing.Max(o => o.Y + o.Height) + Gap : 0;
        for (int idx = existing.Length; idx < targetCount; idx++)
        {
            double x = anchorX + ((idx - existing.Length) % 2) * (Width + Gap);
            double y = startY + ((idx - existing.Length) / 2) * (Height + Gap);
            while (occupied.Any(area => area.Overlaps(new Area(x, y, Width, Height))))
                y += Height + Gap;
            occupied.Add(new Area(x, y, Width, Height));
            list.Add(new GenerationOutput(Guid.NewGuid(), x, y, Width, Height, status));
        }
        return [.. list];
    }

    internal readonly record struct Area(double X, double Y, double Width, double Height)
    {
        internal bool Overlaps(Area other) => X < other.X + other.Width && other.X < X + Width &&
            Y < other.Y + other.Height && other.Y < Y + Height;
    }
}
