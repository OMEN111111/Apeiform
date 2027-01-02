using System.Security.Cryptography;
using Apeiform.Contracts;

namespace Apeiform.Storage;

public sealed partial class ProjectStore
{
    private static CanvasGraph LegacyGraph(Guid canvasId, Guid[] assets) =>
        new(new CanvasViewport(0, 0, 1), assets.Select((asset, index) => LegacyNode(canvasId, asset, index, 48)).ToArray(), []);

    private static CanvasGraph SyncLegacyAssets(Guid canvasId, CanvasGraph graph, Guid[] previousAssets, Guid[] assets)
    {
        if (previousAssets.SequenceEqual(assets))
            return graph;

        var requested = assets.ToHashSet();
        var previous = previousAssets.ToHashSet();
        var nodes = graph.Nodes.Where(node => node.Kind != "asset" || node.AssetId is not Guid assetId ||
            !previous.Contains(assetId) || requested.Contains(assetId)).ToList();
        var represented = nodes.Select(node => node.AssetId).ToHashSet();
        var bottom = nodes.Count == 0 ? 48 : nodes.Max(node => node.Y + node.Height) + 24;
        nodes.AddRange(assets.Where(assetId => !represented.Contains(assetId))
            .Select((assetId, index) => LegacyNode(canvasId, assetId, index, bottom)));
        return graph with { Nodes = nodes.ToArray() };
    }

    private static CanvasNode LegacyNode(Guid canvasId, Guid assetId, int index, double top)
    {
        Span<byte> key = stackalloc byte[32];
        canvasId.TryWriteBytes(key);
        assetId.TryWriteBytes(key[16..]);
        var id = new Guid(SHA256.HashData(key).AsSpan(0, 16));
        return new CanvasNode(id, "asset", 48 + 216 * (index % 4), top + 160 * (index / 4), 184, 128, AssetId: assetId);
    }

    private static bool GraphEquals(CanvasGraph current, CanvasGraph next) =>
        current.Viewport == next.Viewport && current.EdgeFilter == next.EdgeFilter &&
        current.Nodes.SequenceEqual(next.Nodes) && current.HiddenOutputIds.SequenceEqual(next.HiddenOutputIds) &&
        (current.Edges ?? []).SequenceEqual(next.Edges ?? []);

    private static void ValidateStoredGraph(CanvasGraph graph, Guid[] assets)
    {
        try
        {
            ValidateGraph(graph);
            var indexed = assets.ToHashSet();
            if (indexed.Count != assets.Length || indexed.Contains(Guid.Empty) ||
                graph.Nodes.Any(node => node.AssetId is Guid id && !indexed.Contains(id)) ||
                graph.Nodes.Any(node => node.MultiView?.Slots?.Any(slot => slot?.AssetId is Guid mvId && !indexed.Contains(mvId)) == true) ||
                graph.Nodes.Any(node => node.AgentResult?.PreviewAssetId is Guid previewId && !indexed.Contains(previewId)) ||
                graph.Nodes.Any(node => node.Keyframes is { } kf &&
                    ((kf.FirstAssetId is Guid fId && !indexed.Contains(fId)) ||
                     (kf.LastAssetId is Guid lId && !indexed.Contains(lId)))))
            {
                throw InvalidGraph("The canvas references an asset outside its index.");
            }
        }
        catch (ProjectException)
        {
            throw Corrupt("The stored canvas graph is invalid.");
        }
    }

    private static void ValidateGraph(CanvasGraph graph)
    {
        if (graph.Viewport is not { } viewport || !BoundedCoordinate(viewport.X) || !BoundedCoordinate(viewport.Y) ||
            !double.IsFinite(viewport.Zoom) || viewport.Zoom is < 0.0001 or > 1000 ||
            graph.EdgeFilter is not ("all" or "none" or "selected" or "text" or "reference") ||
            graph.Nodes is null || graph.HiddenOutputIds is null ||
            graph.HiddenOutputIds.Distinct().Count() != graph.HiddenOutputIds.Length ||
            graph.HiddenOutputIds.Contains(Guid.Empty))
        {
            throw InvalidGraph("Invalid canvas viewport or source-line settings.");
        }

        var nodes = new Dictionary<Guid, CanvasNode>();
        foreach (var node in graph.Nodes)
        {
            if (node is null || node.Id == Guid.Empty || !nodes.TryAdd(node.Id, node) ||
                node.Kind is not ("text" or "asset" or "generator" or "group" or "multiview" or "keyframe-pair" or "director" or "task-output" or "agent" or "manifest" or "stage" or "gate") ||
                !BoundedCoordinate(node.X) || !BoundedCoordinate(node.Y) ||
                !BoundedCoordinate(node.Width) || node.Width <= 0 || !BoundedCoordinate(node.Height) || node.Height <= 0 ||
                node.AssetId == Guid.Empty ||
                (node.Kind == "task-output" && node.TaskId is null) || node.TaskId == Guid.Empty ||
                (node.Kind != "generator" && node.Generator is not null) ||
                node.TextRole is not (null or "normal" or "positive" or "negative") ||
                (node.Kind != "text" && node.TextRole is not null) ||
                (node.Kind != "multiview" && node.MultiView is not null) ||
                (node.Kind != "keyframe-pair" && node.Keyframes is not null) ||
                (node.Kind != "manifest" && node.Manifest is not null) ||
                (node.Kind != "stage" && node.Stage is not null) ||
                (node.Kind != "gate" && node.Gate is not null) ||
                (node.Kind != "agent" && node.Agent is not null) ||
                (node.Kind == "agent" && node.Agent is null) ||
                (node.AgentResult is not null && node.Kind is not ("asset" or "task-output")) ||
                (node.Manifest is { } mf && mf.ManifestId == Guid.Empty) ||
                (node.Stage is { } st && (!ManifestCatalog.IsValidStageType(st.StageType) ||
                    !ManifestCatalog.IsValidStageStatus(st.Status) || st.ManifestId == Guid.Empty || st.TemplateInstanceId == Guid.Empty)) ||
                (node.Gate is { } gt && (!ManifestCatalog.GateCodes.Contains(gt.GateCode, StringComparer.Ordinal) ||
                    !ManifestCatalog.IsValidGateStatus(gt.Status) || gt.ManifestId == Guid.Empty || gt.TemplateInstanceId == Guid.Empty)) ||
                (node.Agent is { } agent && (!AgentTaskCatalog.IsValidTaskType(agent.TaskType) ||
                    !AgentTaskCatalog.IsValidStatus(agent.Status) ||
                    agent.Progress is < 0 or > 100 ||
                    agent.Instructions.Length > 16000 ||
                    agent.ChannelId.Length > 128 || agent.ModelId.Length > 256 ||
                    agent.ReasoningEffort is { Length: > 32 } ||
                    agent.Summary is { Length: > 4000 } || agent.Error is { Length: > 4000 } ||
                    agent.SessionId == Guid.Empty || agent.TurnId == Guid.Empty ||
                    agent.InternalManifestId == Guid.Empty || agent.RunId == Guid.Empty || agent.RunCount < 0 ||
                    agent.BatchItems is { Length: > 8 } ||
                    agent.BatchItems?.Any(item => item is null || string.IsNullOrWhiteSpace(item.Code) ||
                        item.Code.Length > 16 || string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 120 ||
                        !BlenderModelingCatalog.IsValidTemplateType(item.TemplateType) ||
                        !double.IsFinite(item.Length) || !double.IsFinite(item.Width) || !double.IsFinite(item.Height) ||
                        item.Length <= 0 || item.Width <= 0 || item.Height <= 0 ||
                        item.Instructions is { Length: > 4000 } || !AgentTaskCatalog.IsValidBatchStatus(item.Status) ||
                        item.Attempts is < 0 or > 100 || item.ItemId == Guid.Empty || item.TaskId == Guid.Empty ||
                        item.ExportedAssetId == Guid.Empty || item.PreviewAssetId == Guid.Empty ||
                        item.ExportRelativePath is { Length: > 512 } || item.Error is { Length: > 2000 }) == true)) ||
                (node.AgentResult is { } agentResult && (!AgentTaskCatalog.IsValidTaskType(agentResult.TaskType) ||
                    agentResult.PreviewAssetId == Guid.Empty ||
                    agentResult.ExportRelativePath is { Length: > 512 } ||
                    agentResult.BlendRelativePath is { Length: > 512 } ||
                    agentResult.GlbRelativePath is { Length: > 512 } ||
                    agentResult.FbxRelativePath is { Length: > 512 } ||
                    agentResult.Summary is { Length: > 4000 } ||
                    agentResult.MeasuredLength is double length && (!double.IsFinite(length) || length <= 0) ||
                    agentResult.MeasuredWidth is double width && (!double.IsFinite(width) || width <= 0) ||
                    agentResult.MeasuredHeight is double height && (!double.IsFinite(height) || height <= 0))) ||
                (node.StageTag is { Length: > 48 }) ||
                (node.Keyframes is { } kf && (kf.FirstAssetId == Guid.Empty || kf.LastAssetId == Guid.Empty)) ||
                (node.MultiView is { } mv && (mv.Mode is not ("mode1" or "mode2" or "all") || mv.Slots is null ||
                    mv.Slots.Any(slot => slot is null || !MultiViewCatalog.IsValidView(slot.View) ||
                        slot.AssetId == Guid.Empty || slot.TaskId == Guid.Empty) ||
                    mv.Slots.Select(slot => slot.View).Distinct(StringComparer.Ordinal).Count() != mv.Slots.Length)) ||
                (node.MultiViewGen is not null && (node.Kind != "generator" || node.Generator?.Category != "image")) ||
                (node.MultiViewGen is { } mvGen && (mvGen.Mode is not ("mode1" or "mode2" or "all") || mvGen.Views is null ||
                    mvGen.Views.Any(view => !MultiViewCatalog.IsValidView(view)) ||
                    mvGen.Views.Distinct(StringComparer.Ordinal).Count() != mvGen.Views.Length ||
                    mvGen.TargetNodeId == Guid.Empty)) ||
                (node.Generator is { } generator && (generator.Category is not ("image" or "model" or "video") ||
                    string.IsNullOrWhiteSpace(generator.Channel) || generator.Count < 1)))
            {
                throw InvalidGraph("A canvas node has invalid coordinates, type, or references.");
            }
        }

        if (graph.Edges is { } edges)
        {
            var seenEdges = new HashSet<(Guid From, Guid To, string Kind)>();
            foreach (var edge in edges)
            {
                if (edge is null || edge.From == Guid.Empty || edge.To == Guid.Empty || edge.From == edge.To ||
                    edge.Kind is not ("workflow" or "gate" or "reference" or "text" or "generator") ||
                    !nodes.ContainsKey(edge.From) || !nodes.ContainsKey(edge.To) ||
                    !seenEdges.Add((edge.From, edge.To, edge.Kind)))
                {
                    throw InvalidGraph("A canvas edge has invalid endpoints, kind, or duplicates.");
                }
            }
        }

        var checkedGroups = new HashSet<Guid>();
        foreach (var node in graph.Nodes)
        {
            if (node.GroupId is not Guid firstGroup || checkedGroups.Contains(firstGroup))
                continue;
            var ancestors = new HashSet<Guid>();
            for (Guid? id = firstGroup; id is Guid groupId && !checkedGroups.Contains(groupId); id = nodes[groupId].GroupId)
            {
                if (!nodes.TryGetValue(groupId, out var parent) || parent.Kind != "group" || !ancestors.Add(groupId))
                    throw InvalidGraph("A node references a missing group or would create a circular group.");
            }
            checkedGroups.UnionWith(ancestors);
        }
    }

    private void ValidateTaskGraphReferences(Guid canvasId, CanvasGraph graph)
    {
        var linked = graph.Nodes.Where(node => node.TaskId.HasValue).ToArray();
        if (linked.Length == 0 && graph.HiddenOutputIds.Length == 0)
            return;
        var outputs = database.Query("SELECT o.node_id, o.task_id FROM generation_output_node AS o JOIN generation_task AS t ON t.id=o.task_id WHERE t.canvas_id=?",
            row => (NodeId: ReadId(row.Text(0)), TaskId: ReadId(row.Text(1))), Id(canvasId)).ToDictionary(row => row.NodeId, row => row.TaskId);
        if (linked.Any(node => !outputs.TryGetValue(node.Id, out var taskId) || taskId != node.TaskId) ||
            !graph.HiddenOutputIds.All(outputs.ContainsKey))
        {
            throw InvalidGraph("A placeholder points to an output outside this canvas.");
        }
    }

    private static bool BoundedCoordinate(double value) => double.IsFinite(value) && Math.Abs(value) <= 1_000_000_000;

    private static ProjectException InvalidGraph(string message) => new("invalid_graph", message);
}
