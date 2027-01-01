using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Apeiform.Backend.Agents;
using Apeiform.Backend.Blender;
using Apeiform.Contracts;
using Apeiform.Storage;

namespace Apeiform.Backend.Mcp;

/// <summary>
/// Server-side executor for Apeiform MCP tool calls authenticated via <see cref="McpSessionGrant"/>.
/// Enforces:
/// - Strict 4-tuple binding `(project, session, channel, canvas)`: cross-project, cross-channel, and cross-canvas attempts fail closed.
/// - Strict schema validation via <see cref="McpToolCatalog"/>.
/// - Permission grading aligned with Plan / Ask / Auto-Safe:
///   * Plan: read-only (all mutations hard-denied before touching storage).
///   * Ask: every mutating batch requires user permission card (`allow_once` / `reject_once` only; no cross-batch `allow_always`).
///   * Auto-Safe: L1 canvas writes & template instantiation auto-allowed (audited + undoable); L2 (deleting existing user nodes,
///     deleting manifest/approved gate nodes, modifying already confirmed Manifest items) still requires user permission card.
/// - Anti-gate-tampering, cumulative per-turn bulk-delete budget, and post-approval atomic re-validation.
/// - Single-transaction canvas + manifest + snapshot + operation log commits & real-time UI event emission.
/// </summary>
public sealed class McpToolExecutor
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly AgentSessionManager _agents;
    private readonly GenerationScheduler _generation;
    private readonly BlenderModelingService? _blender;
    private readonly ConcurrentDictionary<string, Guid[]> _selectedNodesByCanvas = new(StringComparer.OrdinalIgnoreCase);

    internal McpToolExecutor(AgentSessionManager agents, GenerationScheduler generation, BlenderModelingService? blender = null)
    {
        _agents = agents;
        _generation = generation;
        _blender = blender;
    }

    public void UpdateCanvasSelection(string manifestPath, Guid canvasId, Guid[] selectedNodeIds)
    {
        if (string.IsNullOrWhiteSpace(manifestPath) || canvasId == Guid.Empty)
            return;
        string key = SelectionKey(Path.GetFullPath(manifestPath.Trim()), canvasId);
        _selectedNodesByCanvas[key] = (selectedNodeIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
    }

    public Guid[] GetSelectedNodeIds(string manifestPath, Guid canvasId)
    {
        string key = SelectionKey(Path.GetFullPath(manifestPath.Trim()), canvasId);
        return _selectedNodesByCanvas.TryGetValue(key, out Guid[]? ids) ? ids : [];
    }

    public async Task<McpToolCallResponse> ExecuteAsync(
        McpSessionGrant grant,
        McpToolCallRequest request,
        Action<string, string, Guid?>? onProjectEvent,
        CancellationToken ct)
    {
        McpValidationResult validation = McpToolCatalog.Validate(request.ToolName, request.Arguments);
        if (!validation.Valid)
            return McpFailure(validation.ErrorCode ?? "mcp_invalid_schema", validation.ErrorMessage ?? "参数校验失败。");

        JsonElement args = request.Arguments.ValueKind == JsonValueKind.Object
            ? request.Arguments
            : EmptyObject;

        // Cross-project guard: if caller passes manifestPath, it MUST match the grant's exact bound project.
        if (args.TryGetProperty("manifestPath", out JsonElement mpEl) && mpEl.ValueKind == JsonValueKind.String)
        {
            string requestedPath;
            try { requestedPath = Path.GetFullPath(mpEl.GetString()!.Trim()); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return McpFailure("mcp_path_traversal_blocked", "manifestPath 路径格式无效。");
            }
            if (!string.Equals(requestedPath, grant.ManifestPath, StringComparison.OrdinalIgnoreCase))
            {
                return McpFailure("mcp_project_mismatch", "MCP 令牌已严格绑定当前授权项目，跨项目路径访问已拒绝。");
            }
        }

        // Resolve authoritative session, channel & permission mode from SQLite (never trust client-supplied mode/channel).
        AgentSession? session = await _agents.GetSessionDirectAsync(grant.ManifestPath, grant.SessionId, ct).ConfigureAwait(false);
        if (session is null)
            return McpFailure("mcp_session_missing", "MCP 令牌绑定的会话已不存在，请重新发起会话。");

        string sessionChannel = session.ChannelId;
        if (!string.Equals(sessionChannel, grant.ChannelId, StringComparison.OrdinalIgnoreCase))
            return McpFailure("mcp_channel_mismatch", $"MCP 令牌绑定渠道为 {grant.ChannelId}，与当前会话渠道 {sessionChannel} 不匹配，已拒绝访问。");

        string mode = AgentPermissionModes.Normalize(session.PermissionMode);
        grant.UpdateMode(mode);

        Guid turnId = _agents.GetActiveTurnIdOrFallback(grant.ManifestPath, grant.SessionId);
        string callId = $"mcp-{Guid.NewGuid():N}"[..20];
        string redactedArgs = AgentProcessLauncher.RedactSecrets(args.GetRawText());

        try
        {
            return request.ToolName switch
            {
                "apeiform_get_canvas_overview" => await HandleGetCanvasOverviewAsync(grant, session, turnId, callId, args, ct).ConfigureAwait(false),
                "apeiform_list_nodes" => await HandleListNodesAsync(grant, session, turnId, callId, args, ct).ConfigureAwait(false),
                "apeiform_get_node_detail" => await HandleGetNodeDetailAsync(grant, session, turnId, callId, args, ct).ConfigureAwait(false),
                "apeiform_list_tasks" => await HandleListTasksAsync(grant, session, turnId, callId, args, ct).ConfigureAwait(false),
                "apeiform_create_nodes" => await HandleCreateNodesAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_update_node" => await HandleUpdateNodeAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_delete_nodes" => await HandleDeleteNodesAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_connect_edges" => await HandleConnectEdgesAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_disconnect_edges" => await HandleDisconnectEdgesAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_blender_status" => await HandleBlenderStatusAsync(ct).ConfigureAwait(false),
                "apeiform_blender_inspect_blend" => await HandleBlenderInspectAsync(grant, args, ct).ConfigureAwait(false),
                "apeiform_blender_list_tasks" => await HandleBlenderListTasksAsync(grant, session, args, ct).ConfigureAwait(false),
                "apeiform_blender_model_item" => await HandleBlenderModelItemAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_blender_model_items" => await HandleBlenderModelItemsAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_blender_assemble_models" => await HandleBlenderAssembleModelsAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_blender_apply_materials" => await HandleBlenderApplyMaterialsAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_blender_acceptance_export" => await HandleBlenderAcceptanceExportAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_blender_execute_python" => await HandleBlenderExecutePythonAsync(grant, session, mode, turnId, callId, redactedArgs, args, ct).ConfigureAwait(false),
                _ => McpFailure("mcp_unknown_tool", $"未知工具：{request.ToolName}"),
            };
        }
        catch (ProjectException ex)
        {
            EmitToolResult(grant, turnId, callId, request.ToolName, "failed", redactedArgs, JsonSerializer.Serialize(new { error = ex.Code, message = ex.Message }, Json));
            return McpFailure(ex.Code, ex.Message);
        }
        catch (BackendException ex)
        {
            EmitToolResult(grant, turnId, callId, request.ToolName, "failed", redactedArgs, JsonSerializer.Serialize(new { error = ex.Code, message = ex.Message }, Json));
            return McpFailure(ex.Code, ex.Message);
        }
    }

    // ---- L0 Read-Only Tools ----

    private async Task<McpToolCallResponse> HandleGetCanvasOverviewAsync(
        McpSessionGrant grant, AgentSession session, Guid turnId, string callId, JsonElement args, CancellationToken ct)
    {
        object payload = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot target = ResolveBoundCanvas(snap, args, grant, session);
            Guid[] selectedIds = GetSelectedNodeIds(grant.ManifestPath, target.CanvasId);
            return new
            {
                projectName = snap.Name,
                activeCanvasId = target.CanvasId,
                activeCanvasName = target.Name,
                activeCanvasRevision = target.Revision,
                nodeCount = target.Graph?.Nodes.Length ?? 0,
                edgeCount = target.Graph?.Edges?.Length ?? 0,
                selectedNodeIds = selectedIds,
                canvases = new[]
                {
                    new
                    {
                        canvasId = target.CanvasId,
                        name = target.Name,
                        revision = target.Revision,
                        nodeCount = target.Graph?.Nodes.Length ?? 0,
                        bound = true,
                    },
                },
            };
        }, ct).ConfigureAwait(false);

        return McpSuccess(payload);
    }

    private async Task<McpToolCallResponse> HandleListNodesAsync(
        McpSessionGrant grant, AgentSession session, Guid turnId, string callId, JsonElement args, CancellationToken ct)
    {
        string? filterKind = TryString(args, "kind");
        bool selectedOnly = TryBool(args, "selectedOnly") == true;
        int limit = TryInt(args, "limit") ?? 200;

        object payload = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            HashSet<Guid> selectedSet = GetSelectedNodeIds(grant.ManifestPath, canvas.CanvasId).ToHashSet();
            HashSet<Guid> agentOwned = store.GetAgentCreatedNodeIdsForSession(grant.SessionId);
            CanvasNode[] allNodes = canvas.Graph?.Nodes ?? [];
            CanvasEdge[] allEdges = canvas.Graph?.Edges ?? [];

            IEnumerable<CanvasNode> query = allNodes;
            if (!string.IsNullOrWhiteSpace(filterKind))
                query = query.Where(n => string.Equals(n.Kind, filterKind, StringComparison.Ordinal));
            if (selectedOnly)
                query = query.Where(n => selectedSet.Contains(n.Id));

            var nodes = query.Take(limit).Select(n => new
            {
                nodeId = n.Id,
                kind = n.Kind,
                title = n.Title,
                x = n.X,
                y = n.Y,
                width = n.Width,
                height = n.Height,
                groupId = n.GroupId,
                selected = selectedSet.Contains(n.Id),
                owner = agentOwned.Contains(n.Id) ? "agent" : "user",
                textRole = n.TextRole,
                textPreview = n.Text is { Length: > 160 } ? n.Text[..160] + "…" : n.Text,
                generator = n.Generator is null ? null : new { n.Generator.Category, n.Generator.Channel, n.Generator.Model, n.Generator.Count },
                agent = n.Agent,
                agentResult = n.AgentResult,
            }).ToArray();

            return new
            {
                canvasId = canvas.CanvasId,
                canvasName = canvas.Name,
                revision = canvas.Revision,
                totalNodes = allNodes.Length,
                nodes,
                edges = allEdges.Select(e => new { from = e.From, to = e.To, kind = e.Kind }).ToArray(),
            };
        }, ct).ConfigureAwait(false);

        return McpSuccess(payload);
    }

    private async Task<McpToolCallResponse> HandleGetNodeDetailAsync(
        McpSessionGrant grant, AgentSession session, Guid turnId, string callId, JsonElement args, CancellationToken ct)
    {
        Guid nodeId = Guid.Parse(args.GetProperty("nodeId").GetString()!);
        object payload = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            CanvasNode node = (canvas.Graph?.Nodes ?? []).FirstOrDefault(n => n.Id == nodeId)
                ?? throw new ProjectException("node_missing", $"画布上未找到节点 {nodeId:D}。");
            CanvasEdge[] edges = canvas.Graph?.Edges ?? [];
            HashSet<Guid> agentOwned = store.GetAgentCreatedNodeIdsForSession(grant.SessionId);
            return new
            {
                canvasId = canvas.CanvasId,
                revision = canvas.Revision,
                owner = agentOwned.Contains(node.Id) ? "agent" : "user",
                node,
                incomingEdges = edges.Where(e => e.To == nodeId).ToArray(),
                outgoingEdges = edges.Where(e => e.From == nodeId).ToArray(),
            };
        }, ct).ConfigureAwait(false);

        return McpSuccess(payload);
    }

    private async Task<McpToolCallResponse> HandleListTasksAsync(
        McpSessionGrant grant, AgentSession session, Guid turnId, string callId, JsonElement args, CancellationToken ct)
    {
        Guid boundCanvasId = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            return ResolveBoundCanvas(snap, args, grant, session).CanvasId;
        }, ct).ConfigureAwait(false);
        CanvasTaskQueue queue = _generation.List(new CanvasTaskRequest(grant.ManifestPath, boundCanvasId));
        bool includeHistory = TryBool(args, "includeHistory") == true;
        GenerationTask[] list = includeHistory
            ? queue.Tasks
            : queue.Tasks.Where(t => t.Status is "queued" or "running" or "waiting").ToArray();
        return McpSuccess(new
        {
            canvasId = boundCanvasId,
            paused = queue.Paused,
            totalCount = queue.Tasks.Length,
            activeCount = queue.Tasks.Count(t => t.Status is "queued" or "running" or "waiting"),
            tasks = list.Select(t => new
            {
                taskId = t.TaskId,
                status = t.Status,
                category = t.Settings.Category,
                channel = t.Settings.Channel,
                model = t.Settings.Model,
                count = t.Settings.Count,
                createdAt = t.CreatedAt,
                updatedAt = t.UpdatedAt,
                error = AgentProcessLauncher.RedactSecrets(t.Error),
                outputs = t.Outputs.Select(o => new { o.NodeId, o.Status, o.AssetId, o.Label }).ToArray(),
            }).ToArray(),
        });
    }

    // ---- L1 / L2 Mutating Tools ----

    private async Task<McpToolCallResponse> HandleCreateNodesAsync(
        McpSessionGrant grant, AgentSession session, string mode, Guid turnId, string callId,
        string redactedArgs, JsonElement args, Action<string, string, Guid?>? onProjectEvent, CancellationToken ct)
    {
        int nodeCount = args.GetProperty("nodes").GetArrayLength();
        int edgeCount = args.TryGetProperty("edges", out JsonElement eEl) && eEl.ValueKind == JsonValueKind.Array ? eEl.GetArrayLength() : 0;
        string summaryLabel = $"新增 {nodeCount} 个节点" + (edgeCount > 0 ? $"、{edgeCount} 条连线" : string.Empty);

        // Validate canvas binding up-front before prompting user in Ask mode.
        await VerifyBoundCanvasUpFrontAsync(grant, session, args, ct).ConfigureAwait(false);

        (bool allowed, string decision, string? denyCode, string? denyMsg) = await AuthorizeMutationAsync(
            grant, mode, turnId, callId, "apeiform_create_nodes", "L1", summaryLabel, redactedArgs, args, ct).ConfigureAwait(false);
        if (!allowed)
            return McpFailure(denyCode!, denyMsg!);

        (object payload, AgentCanvasMutationSummary change, Guid canvasId) = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            CanvasGraph graph = canvas.Graph ?? new CanvasGraph(new CanvasViewport(0, 0, 1), [], []);
            var nodesList = graph.Nodes.ToList();
            var edgesList = (graph.Edges ?? []).ToList();
            var refToId = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            var createdNodes = new List<CanvasNode>();

            // Pre-assign IDs for refKeys so groupRefKey & edges can link within the same batch.
            JsonElement nodesArr = args.GetProperty("nodes");
            var preIds = new List<Guid>(nodesArr.GetArrayLength());
            foreach (JsonElement item in nodesArr.EnumerateArray())
            {
                Guid id = Guid.NewGuid();
                preIds.Add(id);
                if (item.TryGetProperty("refKey", out JsonElement rk) && rk.ValueKind == JsonValueKind.String)
                    refToId[rk.GetString()!.Trim()] = id;
            }

            // Compute non-overlapping baseline Y below existing nodes when x/y omitted.
            double autoCursorX = 80;
            double autoCursorY = nodesList.Count == 0 ? 96 : Math.Round(nodesList.Max(n => n.Y + n.Height) + 90);
            int autoIdx = 0;

            for (int i = 0; i < nodesArr.GetArrayLength(); i++)
            {
                JsonElement item = nodesArr[i];
                Guid id = preIds[i];
                string kind = item.GetProperty("kind").GetString()!;
                (double defW, double defH) = DefaultSizeForKind(kind);
                double w = TryDouble(item, "width") ?? defW;
                double h = TryDouble(item, "height") ?? defH;
                double x = TryDouble(item, "x") ?? Math.Round(autoCursorX + (autoIdx % 4) * (defW + 44));
                double y = TryDouble(item, "y") ?? Math.Round(autoCursorY + (autoIdx / 4) * (defH + 64));
                if (TryDouble(item, "x") is null && TryDouble(item, "y") is null)
                    autoIdx++;

                Guid? groupId = TryGuid(item, "groupId");
                if (groupId is null && TryString(item, "groupRefKey") is { } grk && refToId.TryGetValue(grk, out Guid mappedGroup))
                    groupId = mappedGroup;

                string? title = TryString(item, "title") is { } rawTitle ? AgentProcessLauncher.RedactSecrets(rawTitle) : null;
                string? textVal = TryString(item, "text") is { } rawText ? AgentProcessLauncher.RedactSecrets(rawText) : null;
                string? textRole = kind == "text" ? (TryString(item, "textRole") ?? "normal") : null;
                Guid? assetId = kind == "asset" ? TryGuid(item, "assetId") : null;
                GeneratorSettings? gen = kind == "generator" ? ParseGenerator(item, existing: null) : null;
                MultiViewData? mv = kind == "multiview"
                    ? new MultiViewData("mode1", MultiViewCatalog.Mode1Views.Select(v => new MultiViewSlot(v)).ToArray())
                    : null;
                KeyframesData? kf = kind == "keyframe-pair" ? new KeyframesData(null, null) : null;

                var node = new CanvasNode(
                    id, kind, x, y, w, h,
                    Title: title,
                    Text: kind == "text" ? (textVal ?? string.Empty) : null,
                    AssetId: assetId,
                    GroupId: groupId,
                    Collapsed: false,
                    Generator: gen,
                    TaskId: null,
                    TextRole: textRole,
                    MultiView: mv,
                    MultiViewGen: null,
                    Keyframes: kf);
                nodesList.Add(node);
                createdNodes.Add(node);
            }

            int addedEdges = 0;
            if (args.TryGetProperty("edges", out JsonElement edgesArr) && edgesArr.ValueKind == JsonValueKind.Array)
            {
                var existingKeys = edgesList.Select(e => (e.From, e.To, e.Kind)).ToHashSet();
                foreach (JsonElement edgeEl in edgesArr.EnumerateArray())
                {
                    Guid fromId = ResolveNodeRef(edgeEl.GetProperty("from").GetString()!, refToId);
                    Guid toId = ResolveNodeRef(edgeEl.GetProperty("to").GetString()!, refToId);
                    string eKind = TryString(edgeEl, "kind") ?? "workflow";
                    if (fromId != toId && existingKeys.Add((fromId, toId, eKind)))
                    {
                        edgesList.Add(new CanvasEdge(fromId, toId, eKind));
                        addedEdges++;
                    }
                }
            }

            CanvasGraph nextGraph = graph with { Nodes = [.. nodesList], Edges = [.. edgesList] };
            Guid[] addedIds = createdNodes.Select(n => n.Id).ToArray();
            string summary = $"新增 {createdNodes.Count} 个节点" + (addedEdges > 0 ? $"、{addedEdges} 条连线" : string.Empty);
            (CanvasSnapshot updatedCanvas, _) = store.SaveAgentCanvasMutation(
                grant.SessionId, turnId, canvas.CanvasId, canvas.Revision, canvas.Name, canvas.AssetIds, nextGraph,
                addedNodeIds: addedIds, modifiedNodeIds: [], deletedNodeIds: [],
                addedEdgesDelta: addedEdges, removedEdgesDelta: 0,
                opToolName: "apeiform_create_nodes", opRiskLevel: "L1", opDecision: decision, opSummary: summary,
                opDetailsJson: JsonSerializer.Serialize(new { addedNodeIds = addedIds, addedEdges }, Json));

            var mutation = new AgentCanvasMutationSummary(
                canvas.CanvasId, turnId, addedIds, [], [], addedEdges, 0, 0, summary, updatedCanvas.Revision);
            object resObj = new
            {
                canvasId = updatedCanvas.CanvasId,
                revision = updatedCanvas.Revision,
                createdNodes = createdNodes.Select(n => new { nodeId = n.Id, kind = n.Kind, title = n.Title, x = n.X, y = n.Y }).ToArray(),
                addedEdges,
                summary,
            };
            return (resObj, mutation, updatedCanvas.CanvasId);
        }, ct).ConfigureAwait(false);

        EmitToolResult(grant, turnId, callId, "apeiform_create_nodes", "completed", redactedArgs, JsonSerializer.Serialize(payload, Json), change);
        onProjectEvent?.Invoke("canvas.saved", grant.ManifestPath, canvasId);
        return McpSuccess(payload, change);
    }

    private async Task<McpToolCallResponse> HandleUpdateNodeAsync(
        McpSessionGrant grant, AgentSession session, string mode, Guid turnId, string callId,
        string redactedArgs, JsonElement args, Action<string, string, Guid?>? onProjectEvent, CancellationToken ct)
    {
        Guid nodeId = Guid.Parse(args.GetProperty("nodeId").GetString()!);
        string summaryLabel = $"修改节点 {nodeId.ToString("N")[..8]}";

        await VerifyBoundCanvasUpFrontAsync(grant, session, args, ct).ConfigureAwait(false);
        bool legacyNode = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            CanvasNode? node = (canvas.Graph?.Nodes ?? []).FirstOrDefault(item => item.Id == nodeId);
            return node?.Kind is "manifest" or "stage" or "gate";
        }, ct).ConfigureAwait(false);
        if (legacyNode)
            return McpFailure("legacy_node_read_only", "旧版节点仅保留只读数据，Agent 不能再修改或重命名。");

        (bool allowed, string decision, string? denyCode, string? denyMsg) = await AuthorizeMutationAsync(
            grant, mode, turnId, callId, "apeiform_update_node", "L1", summaryLabel, redactedArgs, args, ct).ConfigureAwait(false);
        if (!allowed)
            return McpFailure(denyCode!, denyMsg!);

        (object payload, AgentCanvasMutationSummary change, Guid canvasId) = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            CanvasGraph graph = canvas.Graph ?? new CanvasGraph(new CanvasViewport(0, 0, 1), [], []);
            List<CanvasNode> list = graph.Nodes.ToList();
            int idx = list.FindIndex(n => n.Id == nodeId);
            if (idx < 0)
                throw new ProjectException("node_missing", $"画布上未找到节点 {nodeId:D}。");

            CanvasNode cur = list[idx];
            string? nextTitle = args.TryGetProperty("title", out _) ? (TryString(args, "title") is { } rt ? AgentProcessLauncher.RedactSecrets(rt) : null) : cur.Title;
            string? nextText = cur.Kind == "text" && args.TryGetProperty("text", out _) ? AgentProcessLauncher.RedactSecrets(TryString(args, "text") ?? string.Empty) : cur.Text;
            string? nextTextRole = cur.Kind == "text" && args.TryGetProperty("textRole", out _) ? (TryString(args, "textRole") ?? "normal") : cur.TextRole;
            double nextX = TryDouble(args, "x") ?? cur.X;
            double nextY = TryDouble(args, "y") ?? cur.Y;
            double nextW = TryDouble(args, "width") ?? cur.Width;
            double nextH = TryDouble(args, "height") ?? cur.Height;
            Guid? nextGroupId = args.TryGetProperty("groupId", out JsonElement gEl)
                ? (gEl.ValueKind == JsonValueKind.Null ? null : TryGuid(args, "groupId"))
                : cur.GroupId;
            bool nextCollapsed = TryBool(args, "collapsed") ?? cur.Collapsed;

            GeneratorSettings? nextGen = cur.Kind == "generator" && args.TryGetProperty("generator", out JsonElement genEl) && genEl.ValueKind == JsonValueKind.Object
                ? ParseGenerator(args, cur.Generator)
                : cur.Generator;

            CanvasNode updatedNode = cur with
            {
                Title = nextTitle,
                Text = nextText,
                TextRole = nextTextRole,
                X = nextX,
                Y = nextY,
                Width = nextW,
                Height = nextH,
                GroupId = nextGroupId,
                Collapsed = nextCollapsed,
                Generator = nextGen,
            };
            list[idx] = updatedNode;

            CanvasGraph nextGraph = graph with { Nodes = [.. list] };
            string summary = $"修改节点「{updatedNode.Title ?? updatedNode.Kind}」";
            (CanvasSnapshot updatedCanvas, _) = store.SaveAgentCanvasMutation(
                grant.SessionId, turnId, canvas.CanvasId, canvas.Revision, canvas.Name, canvas.AssetIds, nextGraph,
                addedNodeIds: [], modifiedNodeIds: [nodeId], deletedNodeIds: [],
                addedEdgesDelta: 0, removedEdgesDelta: 0,
                opToolName: "apeiform_update_node", opRiskLevel: "L1", opDecision: decision, opSummary: summary,
                opDetailsJson: JsonSerializer.Serialize(new { modifiedNodeIds = new[] { nodeId } }, Json));

            var mutation = new AgentCanvasMutationSummary(
                canvas.CanvasId, turnId, [], [nodeId], [], 0, 0, 0, summary, updatedCanvas.Revision);
            object resObj = new
            {
                canvasId = updatedCanvas.CanvasId,
                revision = updatedCanvas.Revision,
                node = updatedNode,
                summary,
            };
            return (resObj, mutation, updatedCanvas.CanvasId);
        }, ct).ConfigureAwait(false);

        EmitToolResult(grant, turnId, callId, "apeiform_update_node", "completed", redactedArgs, JsonSerializer.Serialize(payload, Json), change);
        onProjectEvent?.Invoke("canvas.saved", grant.ManifestPath, canvasId);
        return McpSuccess(payload, change);
    }

    private async Task<McpToolCallResponse> HandleDeleteNodesAsync(
        McpSessionGrant grant, AgentSession session, string mode, Guid turnId, string callId,
        string redactedArgs, JsonElement args, Action<string, string, Guid?>? onProjectEvent, CancellationToken ct)
    {
        Guid[] targetIds = args.GetProperty("nodeIds").EnumerateArray()
            .Select(e => Guid.Parse(e.GetString()!))
            .Distinct()
            .ToArray();

        // Pre-inspect target nodes: enforce bound canvas, cumulative session+canvas delete budget, and classify L1 vs L2 risk.
        (bool bulkBlocked, string? bulkMsg, bool touchesProtected, string[] targetLabels, Guid checkedCanvasId, int budgetCumulative) = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            CanvasNode[] allNodes = canvas.Graph?.Nodes ?? [];
            Dictionary<Guid, CanvasNode> byId = allNodes.ToDictionary(n => n.Id);
            HashSet<Guid> agentOwned = store.GetAgentCreatedNodeIdsForSession(grant.SessionId);

            AgentTurnDeleteBudgetResult budget = store.CheckAgentTurnDeleteBudget(
                grant.SessionId, turnId, canvas.CanvasId, targetIds.Length, McpToolCatalog.MaxDeleteNodesPerCall);
            if (!budget.Allowed)
            {
                return (true, budget.DenyReason, true, Array.Empty<string>(), canvas.CanvasId, budget.CumulativeDeletedCount);
            }

            bool isProtected = false;
            var labels = new List<string>();
            foreach (Guid id in targetIds)
            {
                if (!byId.TryGetValue(id, out CanvasNode? node))
                    throw new ProjectException("node_missing", $"画布上未找到节点 {id:D}。");
                labels.Add($"{node.Kind}:{node.Title ?? id.ToString("N")[..8]}");
                if (IsProtectedCanvasNode(node, agentOwned))
                    isProtected = true;
            }
            return (false, (string?)null, isProtected, labels.ToArray(), canvas.CanvasId, budget.CumulativeDeletedCount);
        }, ct).ConfigureAwait(false);

        if (bulkBlocked)
        {
            EmitToolResult(grant, turnId, callId, "apeiform_delete_nodes", "denied", redactedArgs, JsonSerializer.Serialize(new { error = "bulk_delete_blocked", message = bulkMsg }, Json));
            await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
                store.AppendAgentCanvasOpLog(grant.SessionId, turnId, checkedCanvasId, "apeiform_delete_nodes", "L2", "policy_deny", bulkMsg!, redactedArgs), ct).ConfigureAwait(false);
            return McpFailure("bulk_delete_blocked", bulkMsg!);
        }

        string risk = touchesProtected ? "L2" : "L1";
        string label = touchesProtected
            ? $"删除已有用户/受保护节点 ({targetIds.Length} 个：{string.Join("、", targetLabels)}；本会话累计删除 {budgetCumulative} 个，上限 {McpToolCatalog.MaxDeleteNodesPerCall} 个，撤销不重置)"
            : $"删除本会话新增节点 ({targetIds.Length} 个；本会话累计删除 {budgetCumulative} 个，上限 {McpToolCatalog.MaxDeleteNodesPerCall} 个，撤销不重置)";

        (bool allowed, string decision, string? denyCode, string? denyMsg) = await AuthorizeMutationAsync(
            grant, mode, turnId, callId, "apeiform_delete_nodes", risk, label, redactedArgs, args, ct).ConfigureAwait(false);
        if (!allowed)
            return McpFailure(denyCode!, denyMsg!);

        (object payload, AgentCanvasMutationSummary change, Guid canvasId) = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            CanvasGraph graph = canvas.Graph ?? new CanvasGraph(new CanvasViewport(0, 0, 1), [], []);
            HashSet<Guid> toRemove = targetIds.ToHashSet();
            Dictionary<Guid, CanvasNode> byId = graph.Nodes.ToDictionary(n => n.Id);
            HashSet<Guid> agentOwned = store.GetAgentCreatedNodeIdsForSession(grant.SessionId);

            // Re-verify existence, ownership & protected status inside the final project lock (防审批到执行间并发漂移).
            bool nowProtected = false;
            foreach (Guid id in targetIds)
            {
                if (!byId.TryGetValue(id, out CanvasNode? node))
                    throw new ProjectException("node_missing", $"画布上未找到节点 {id:D}。");
                if (IsProtectedCanvasNode(node, agentOwned))
                    nowProtected = true;
            }
            if (nowProtected && string.Equals(decision, "auto", StringComparison.Ordinal))
            {
                throw new ProjectException("mcp_approval_stale", "审批与执行期间目标节点归属或受保护状态发生变更，需重新经 L2 权限卡确认。");
            }

            var hidden = new HashSet<Guid>(graph.HiddenOutputIds);
            foreach (Guid id in toRemove)
            {
                if (byId.TryGetValue(id, out CanvasNode? n) && n.Kind == "task-output")
                    hidden.Add(id);
            }

            var remainingNodes = new List<CanvasNode>();
            foreach (CanvasNode node in graph.Nodes)
            {
                if (toRemove.Contains(node.Id)) continue;
                Guid? nextGroup = node.GroupId;
                while (nextGroup is Guid gid && toRemove.Contains(gid))
                    nextGroup = byId.TryGetValue(gid, out CanvasNode? parent) ? parent.GroupId : null;
                remainingNodes.Add(nextGroup == node.GroupId ? node : node with { GroupId = nextGroup });
            }

            CanvasEdge[] prevEdges = graph.Edges ?? [];
            CanvasEdge[] nextEdges = prevEdges.Where(e => !toRemove.Contains(e.From) && !toRemove.Contains(e.To)).ToArray();
            int removedEdges = prevEdges.Length - nextEdges.Length;

            CanvasGraph nextGraph = graph with
            {
                Nodes = [.. remainingNodes],
                HiddenOutputIds = [.. hidden],
                Edges = nextEdges,
            };

            string effectiveRisk = nowProtected ? "L2" : risk;
            string summary = $"删除 {targetIds.Length} 个节点" + (removedEdges > 0 ? $"、移除 {removedEdges} 条关联连线" : string.Empty);
            // SaveAgentCanvasMutation also re-enforces cumulative turn delete budget inside InProject!
            (CanvasSnapshot updatedCanvas, _) = store.SaveAgentCanvasMutation(
                grant.SessionId, turnId, canvas.CanvasId, canvas.Revision, canvas.Name, canvas.AssetIds, nextGraph,
                addedNodeIds: [], modifiedNodeIds: [], deletedNodeIds: targetIds,
                addedEdgesDelta: 0, removedEdgesDelta: removedEdges,
                opToolName: "apeiform_delete_nodes", opRiskLevel: effectiveRisk, opDecision: decision, opSummary: summary,
                opDetailsJson: JsonSerializer.Serialize(new { deletedNodeIds = targetIds, removedEdges }, Json),
                maxDeleteNodesPerTurn: McpToolCatalog.MaxDeleteNodesPerCall);

            var mutation = new AgentCanvasMutationSummary(
                canvas.CanvasId, turnId, [], [], targetIds, 0, removedEdges, 0, summary, updatedCanvas.Revision);
            object resObj = new
            {
                canvasId = updatedCanvas.CanvasId,
                revision = updatedCanvas.Revision,
                deletedNodeIds = targetIds,
                removedEdges,
                summary,
            };
            return (resObj, mutation, updatedCanvas.CanvasId);
        }, ct).ConfigureAwait(false);

        EmitToolResult(grant, turnId, callId, "apeiform_delete_nodes", "completed", redactedArgs, JsonSerializer.Serialize(payload, Json), change);
        onProjectEvent?.Invoke("canvas.saved", grant.ManifestPath, canvasId);
        return McpSuccess(payload, change);
    }

    private async Task<McpToolCallResponse> HandleConnectEdgesAsync(
        McpSessionGrant grant, AgentSession session, string mode, Guid turnId, string callId,
        string redactedArgs, JsonElement args, Action<string, string, Guid?>? onProjectEvent, CancellationToken ct)
    {
        int count = args.GetProperty("edges").GetArrayLength();
        string label = $"新增 {count} 条画布连线";

        await VerifyBoundCanvasUpFrontAsync(grant, session, args, ct).ConfigureAwait(false);

        (bool allowed, string decision, string? denyCode, string? denyMsg) = await AuthorizeMutationAsync(
            grant, mode, turnId, callId, "apeiform_connect_edges", "L1", label, redactedArgs, args, ct).ConfigureAwait(false);
        if (!allowed)
            return McpFailure(denyCode!, denyMsg!);

        (object payload, AgentCanvasMutationSummary change, Guid canvasId) = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            CanvasGraph graph = canvas.Graph ?? new CanvasGraph(new CanvasViewport(0, 0, 1), [], []);
            HashSet<Guid> validIds = graph.Nodes.Select(n => n.Id).ToHashSet();
            var edgesList = (graph.Edges ?? []).ToList();
            var seen = edgesList.Select(e => (e.From, e.To, e.Kind)).ToHashSet();

            int added = 0;
            foreach (JsonElement edgeEl in args.GetProperty("edges").EnumerateArray())
            {
                Guid fromId = Guid.Parse(edgeEl.GetProperty("from").GetString()!);
                Guid toId = Guid.Parse(edgeEl.GetProperty("to").GetString()!);
                string kind = TryString(edgeEl, "kind") ?? "workflow";
                if (!validIds.Contains(fromId) || !validIds.Contains(toId))
                    throw new ProjectException("node_missing", "连线的起点或终点节点不存在于当前画布。");
                if (seen.Add((fromId, toId, kind)))
                {
                    edgesList.Add(new CanvasEdge(fromId, toId, kind));
                    added++;
                }
            }

            CanvasGraph nextGraph = graph with { Edges = [.. edgesList] };
            string summary = $"新增 {added} 条连线";
            (CanvasSnapshot updatedCanvas, _) = store.SaveAgentCanvasMutation(
                grant.SessionId, turnId, canvas.CanvasId, canvas.Revision, canvas.Name, canvas.AssetIds, nextGraph,
                addedNodeIds: [], modifiedNodeIds: [], deletedNodeIds: [],
                addedEdgesDelta: added, removedEdgesDelta: 0,
                opToolName: "apeiform_connect_edges", opRiskLevel: "L1", opDecision: decision, opSummary: summary,
                opDetailsJson: JsonSerializer.Serialize(new { addedEdges = added }, Json));

            var mutation = new AgentCanvasMutationSummary(
                canvas.CanvasId, turnId, [], [], [], added, 0, 0, summary, updatedCanvas.Revision);
            return (new { canvasId = updatedCanvas.CanvasId, revision = updatedCanvas.Revision, addedEdges = added, summary }, mutation, updatedCanvas.CanvasId);
        }, ct).ConfigureAwait(false);

        EmitToolResult(grant, turnId, callId, "apeiform_connect_edges", "completed", redactedArgs, JsonSerializer.Serialize(payload, Json), change);
        onProjectEvent?.Invoke("canvas.saved", grant.ManifestPath, canvasId);
        return McpSuccess(payload, change);
    }

    private async Task<McpToolCallResponse> HandleDisconnectEdgesAsync(
        McpSessionGrant grant, AgentSession session, string mode, Guid turnId, string callId,
        string redactedArgs, JsonElement args, Action<string, string, Guid?>? onProjectEvent, CancellationToken ct)
    {
        var reqEdges = args.GetProperty("edges").EnumerateArray().Select(e => (
            From: Guid.Parse(e.GetProperty("from").GetString()!),
            To: Guid.Parse(e.GetProperty("to").GetString()!),
            Kind: TryString(e, "kind")
        )).ToArray();

        bool touchesUserNode = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            _ = ResolveBoundCanvas(snap, args, grant, session);
            HashSet<Guid> agentOwned = store.GetAgentCreatedNodeIdsForSession(grant.SessionId);
            return reqEdges.Any(e => !agentOwned.Contains(e.From) || !agentOwned.Contains(e.To));
        }, ct).ConfigureAwait(false);

        string risk = touchesUserNode ? "L2" : "L1";
        string label = $"断开 {reqEdges.Length} 条画布连线";

        (bool allowed, string decision, string? denyCode, string? denyMsg) = await AuthorizeMutationAsync(
            grant, mode, turnId, callId, "apeiform_disconnect_edges", risk, label, redactedArgs, args, ct).ConfigureAwait(false);
        if (!allowed)
            return McpFailure(denyCode!, denyMsg!);

        (object payload, AgentCanvasMutationSummary change, Guid canvasId) = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            HashSet<Guid> agentOwned = store.GetAgentCreatedNodeIdsForSession(grant.SessionId);
            bool nowTouchesUser = reqEdges.Any(e => !agentOwned.Contains(e.From) || !agentOwned.Contains(e.To));
            if (nowTouchesUser && string.Equals(decision, "auto", StringComparison.Ordinal))
                throw new ProjectException("mcp_approval_stale", "审批与执行期间连线端点归属状态发生变更，需重新经 L2 权限卡确认。");

            CanvasGraph graph = canvas.Graph ?? new CanvasGraph(new CanvasViewport(0, 0, 1), [], []);
            CanvasEdge[] prev = graph.Edges ?? [];
            CanvasEdge[] next = prev.Where(existing => !reqEdges.Any(r =>
                r.From == existing.From && r.To == existing.To &&
                (r.Kind is null || string.Equals(r.Kind, existing.Kind, StringComparison.Ordinal)))).ToArray();
            int removed = prev.Length - next.Length;

            CanvasGraph nextGraph = graph with { Edges = next };
            string effectiveRisk = nowTouchesUser ? "L2" : risk;
            string summary = $"移除 {removed} 条连线";
            (CanvasSnapshot updatedCanvas, _) = store.SaveAgentCanvasMutation(
                grant.SessionId, turnId, canvas.CanvasId, canvas.Revision, canvas.Name, canvas.AssetIds, nextGraph,
                addedNodeIds: [], modifiedNodeIds: [], deletedNodeIds: [],
                addedEdgesDelta: 0, removedEdgesDelta: removed,
                opToolName: "apeiform_disconnect_edges", opRiskLevel: effectiveRisk, opDecision: decision, opSummary: summary,
                opDetailsJson: JsonSerializer.Serialize(new { removedEdges = removed }, Json));

            var mutation = new AgentCanvasMutationSummary(
                canvas.CanvasId, turnId, [], [], [], 0, removed, 0, summary, updatedCanvas.Revision);
            return (new { canvasId = updatedCanvas.CanvasId, revision = updatedCanvas.Revision, removedEdges = removed, summary }, mutation, updatedCanvas.CanvasId);
        }, ct).ConfigureAwait(false);

        EmitToolResult(grant, turnId, callId, "apeiform_disconnect_edges", "completed", redactedArgs, JsonSerializer.Serialize(payload, Json), change);
        onProjectEvent?.Invoke("canvas.saved", grant.ManifestPath, canvasId);
        return McpSuccess(payload, change);
    }

    // ---- Blender 5.2 Modeling & Official MCP Tools ----

    private BlenderModelingService RequireBlenderService() =>
        _blender ?? throw new BackendException("blender_service_unavailable", "当前后台实例未启用 Blender 建模服务。");

    private async Task<McpToolCallResponse> HandleBlenderStatusAsync(CancellationToken ct)
    {
        BlenderStatusInfo status = await RequireBlenderService().DetectStatusAsync(ct).ConfigureAwait(false);
        return McpSuccess(status);
    }

    private async Task<McpToolCallResponse> HandleBlenderInspectAsync(McpSessionGrant grant, JsonElement args, CancellationToken ct)
    {
        string? blendRel = TryString(args, "blendRelativePath");
        bool useLive = TryBool(args, "useLiveBridge") == true;
        BlenderInspectSceneResult res = await RequireBlenderService().InspectSceneAsync(
            new BlenderInspectSceneRequest(grant.ManifestPath, blendRel, useLive), ct).ConfigureAwait(false);
        return McpSuccess(res);
    }

    private async Task<McpToolCallResponse> HandleBlenderListTasksAsync(
        McpSessionGrant grant, AgentSession session, JsonElement args, CancellationToken ct)
    {
        Guid? requestedManifestId = TryGuid(args, "manifestId");
        Guid? stageNodeId = TryGuid(args, "stageNodeId");
        int limit = TryInt(args, "limit") ?? 50;

        Guid boundCanvasId = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            if (requestedManifestId is Guid mid)
                store.RequireManifestOwnedByCanvas(mid, canvas.CanvasId);
            if (stageNodeId is Guid sid && sid != Guid.Empty)
                BlenderModelingService.ValidateStageNodeOwnership(store, canvas.CanvasId, sid, requestedManifestId);
            return canvas.CanvasId;
        }, ct).ConfigureAwait(false);

        BlenderTaskListResult list = await RequireBlenderService().ListTasksAsync(
            new BlenderTaskListRequest(grant.ManifestPath, boundCanvasId, requestedManifestId, stageNodeId, limit), ct).ConfigureAwait(false);
        return McpSuccess(list);
    }

    private async Task<McpToolCallResponse> HandleBlenderModelItemAsync(
        McpSessionGrant grant, AgentSession session, string mode, Guid turnId, string callId,
        string redactedArgs, JsonElement args, Action<string, string, Guid?>? onProjectEvent, CancellationToken ct,
        bool emitResult = true, bool emitEvents = true)
    {
        BlenderModelingService blender = RequireBlenderService();
        Guid manifestId = Guid.Parse(args.GetProperty("manifestId").GetString()!);
        Guid? stageNodeId = TryGuid(args, "stageNodeId");
        Guid? agentNodeId = TryGuid(args, "agentNodeId");
        string? resultTitle = TryString(args, "resultTitle");
        Guid? itemId = TryGuid(args, "itemId");
        string? itemCode = TryString(args, "itemCode");
        string templateType = args.GetProperty("templateType").GetString()!;
        string exportFormat = (TryString(args, "exportFormat") ?? "glb").Trim().ToLowerInvariant();
        string? blendRelArg = TryString(args, "blendRelativePath");
        string? exportRelArg = TryString(args, "exportRelativePath");
        bool overwriteRequested = TryBool(args, "overwriteExisting") == true;
        bool renderPreview = TryBool(args, "renderPreview") ?? true;
        bool writeBackManifest = TryBool(args, "writeBackManifest") ?? true;
        BlenderModelingParameters? tplParams = ParseBlenderParameters(args);

        // Pre-verify bound canvas ownership, stageNodeId ownership, Manifest item existence, template parameter bounds,
        // and capture authoritative pre-approval snapshot (item revision/hash/confirmed + ALL target file fingerprints including preview PNG).
        (Guid boundCanvasId, ManifestItem targetItem, string blendRel, string exportRel, string previewRel,
            BlenderFileFingerprint preBlendFp, BlenderFileFingerprint preExportFp, BlenderFileFingerprint? prePreviewFp,
            bool targetExists, bool touchesConfirmed) =
            await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
            {
                ProjectSnapshot snap = store.GetSnapshot();
                CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
                store.RequireManifestOwnedByCanvas(manifestId, canvas.CanvasId);
                if (stageNodeId is Guid sid && sid != Guid.Empty)
                    BlenderModelingService.ValidateStageNodeOwnership(store, canvas.CanvasId, sid, manifestId);
                ManifestDocument doc = store.GetManifestForCanvas(manifestId, canvas.CanvasId)
                    ?? throw new ProjectException("manifest_missing", "指定的资产清单不存在。");

                ManifestItem? item = itemId is Guid iid
                    ? doc.Items.FirstOrDefault(i => i.ItemId == iid)
                    : doc.Items.FirstOrDefault(i => string.Equals(i.Code, (itemCode ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase));
                if (item is null)
                    throw new ProjectException("manifest_item_missing", "资产清单中未找到指定的建模条目。");

                (double l, double w, double h) = BlenderModelingService.ConvertDimensionsToMeters(item.Dimensions);
                BlenderModelingService.ValidateModelingParameters(templateType, l, w, h, tplParams);

                (string defBlend, string defExport, string defPreview) = BlenderModelingService.ComputeDefaultArtifactPaths(item.Code, exportFormat);
                string cleanBlend = store.ValidateRelativeProjectFilePath(string.IsNullOrWhiteSpace(blendRelArg) ? defBlend : blendRelArg);
                string cleanExport = store.ValidateRelativeProjectFilePath(string.IsNullOrWhiteSpace(exportRelArg) ? defExport : exportRelArg);
                string cleanPreview = store.ValidateRelativeProjectFilePath(defPreview);
                string absBlend = store.ResolveValidatedRelativeProjectFilePath(cleanBlend);
                string absExport = store.ResolveValidatedRelativeProjectFilePath(cleanExport);
                string absPreview = store.ResolveValidatedRelativeProjectFilePath(cleanPreview);

                BlenderFileFingerprint blendFp = BlenderFileFingerprint.Capture(absBlend);
                BlenderFileFingerprint exportFp = BlenderFileFingerprint.Capture(absExport);
                BlenderFileFingerprint? previewFp = renderPreview ? BlenderFileFingerprint.Capture(absPreview) : null;

                bool exists = blendFp.Exists || exportFp.Exists || (previewFp?.Exists == true);
                bool confirmed = writeBackManifest && ManifestCatalog.IsConfirmedStatus(item.Status);
                return (canvas.CanvasId, item, cleanBlend, cleanExport, cleanPreview, blendFp, exportFp, previewFp, exists, confirmed);
            }, ct).ConfigureAwait(false);

        if (targetExists && !overwriteRequested)
        {
            var existingPaths = new List<string>(3);
            if (preBlendFp.Exists) existingPaths.Add(blendRel);
            if (preExportFp.Exists) existingPaths.Add(exportRel);
            if (prePreviewFp?.Exists == true) existingPaths.Add(previewRel);
            return McpFailure(
                "blender_overwrite_confirmation_required",
                $"目标建模文件已存在（{string.Join(", ", existingPaths)}），覆盖已有资产（含 .blend / 导出模型 / 预览 PNG）需要显式设置 overwriteExisting=true 并经 L2 权限卡确认。");
        }

        // Overwriting ANY existing target (.blend / export / preview PNG) OR touching a confirmed Manifest item escalates to L2 (ALWAYS requires user Permission Card).
        string risk = (targetExists || touchesConfirmed) ? "L2" : "L1";
        string label = targetExists
            ? $"Blender 覆盖建模 {targetItem.Code}「{targetItem.Name}」({templateType}，改前自动备份已有 .blend/导出/预览)"
            : touchesConfirmed
                ? $"Blender 建模并回写已确认条目 {targetItem.Code}「{targetItem.Name}」（回写后转为待确认）"
                : $"Blender 参数化建模 {targetItem.Code}「{targetItem.Name}」({templateType} → {exportRel})";

        (bool allowed, string decision, string? denyCode, string? denyMsg) = await AuthorizeMutationAsync(
            grant, mode, turnId, callId, "apeiform_blender_model_item", risk, label, redactedArgs, args, ct,
            emitEvents).ConfigureAwait(false);
        if (!allowed)
            return McpFailure(denyCode!, denyMsg!);

        var approvalSnapshot = new BlenderModelingApprovalSnapshot(
            ExpectedItemRevision: targetItem.Revision,
            ExpectedItemContentSha256: targetItem.ContentSha256,
            ApprovedForConfirmedItem: touchesConfirmed,
            ApprovedForOverwrite: targetExists && overwriteRequested,
            BlendFingerprint: preBlendFp,
            ExportFingerprint: preExportFp,
            PreviewFingerprint: prePreviewFp);

        BlenderRunModelingResult result = await blender.RunModelingAsync(
            new BlenderRunModelingRequest(
                ManifestPath: grant.ManifestPath,
                ManifestId: manifestId,
                CanvasId: boundCanvasId,
                StageNodeId: stageNodeId,
                ItemId: targetItem.ItemId,
                ItemCode: targetItem.Code,
                TemplateType: templateType,
                Parameters: tplParams,
                ExportFormat: exportFormat,
                BlendRelativePath: blendRel,
                ExportRelativePath: exportRel,
                OverwriteExisting: targetExists && overwriteRequested,
                RenderPreview: renderPreview,
                WriteBackManifest: writeBackManifest),
            actorSource: "agent",
            onProjectEvent: onProjectEvent,
            approval: approvalSnapshot,
            ct: ct).ConfigureAwait(false);

        Guid[] addedNodeIds = [];
        int addedEdges = 0;
        CanvasSnapshot? updatedCanvas = null;
        bool nodeCreated = false;
        if (agentNodeId is Guid aidNode && aidNode != Guid.Empty && result.ExportedAsset is { } exportedAsset)
        {
            (updatedCanvas, addedNodeIds, addedEdges, nodeCreated) = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
            {
                ProjectSnapshot snap = store.GetSnapshot();
                CanvasSnapshot canvas = snap.Canvases.First(c => c.CanvasId == boundCanvasId);
                CanvasGraph graph = canvas.Graph ?? new CanvasGraph(new CanvasViewport(0, 0, 1), [], []);
                CanvasNode? agentNode = graph.Nodes.FirstOrDefault(n => n.Id == aidNode && n.Kind == "agent");
                if (agentNode is null)
                    return (canvas, [], 0, false);
                Guid resultNodeId = Guid.NewGuid();
                int priorResultCount = graph.Nodes.Count(candidate =>
                    candidate.AgentResult is not null &&
                    (graph.Edges ?? []).Any(edge => edge.From == aidNode && edge.To == candidate.Id));
                (double resultX, double resultY) = FindFreeNodePosition(
                    graph.Nodes,
                    agentNode.X + agentNode.Width + 72,
                    agentNode.Y + priorResultCount * 384,
                    260,
                    360);
                var resultNode = new CanvasNode(
                    resultNodeId,
                    "asset",
                    resultX,
                    resultY,
                    260,
                    360,
                    Title: string.IsNullOrWhiteSpace(resultTitle) ? $"{agentNode.Title ?? "Agent"} · 模型" : resultTitle!.Trim(),
                    AssetId: exportedAsset.AssetId,
                    AgentResult: new AgentResultData(
                        TaskType: "blender_model",
                        PreviewAssetId: result.PreviewAsset?.AssetId,
                        ExportRelativePath: result.Task.ExportRelativePath,
                        MeasuredLength: result.Task.MeasuredLength,
                        MeasuredWidth: result.Task.MeasuredWidth,
                        MeasuredHeight: result.Task.MeasuredHeight,
                        Summary: result.Summary));
                var edges = (graph.Edges ?? []).ToList();
                if (!edges.Any(e => e.From == aidNode && e.To == resultNodeId))
                    edges.Add(new CanvasEdge(aidNode, resultNodeId, "workflow"));
                CanvasGraph nextGraph = graph with { Nodes = [.. graph.Nodes, resultNode], Edges = [.. edges] };
                Guid[] ids = canvas.AssetIds
                    .Concat([exportedAsset.AssetId])
                    .Concat(result.PreviewAsset is { } preview ? [preview.AssetId] : [])
                    .Distinct()
                    .ToArray();
                (CanvasSnapshot saved, _) = store.SaveAgentCanvasMutation(
                    grant.SessionId, turnId, canvas.CanvasId, canvas.Revision, canvas.Name, ids, nextGraph,
                    addedNodeIds: [resultNodeId], modifiedNodeIds: [], deletedNodeIds: [],
                    addedEdgesDelta: 1, removedEdgesDelta: 0,
                    opToolName: "apeiform_blender_model_item", opRiskLevel: risk, opDecision: decision,
                    opSummary: "新建并连接建模结果节点",
                    opDetailsJson: JsonSerializer.Serialize(new { agentNodeId = aidNode, resultNodeId }, Json),
                    manifestItemsDelta: 0);
                return (saved, new[] { resultNodeId }, 1, true);
            }, ct).ConfigureAwait(false);
            if (nodeCreated)
                onProjectEvent?.Invoke("canvas.saved", grant.ManifestPath, boundCanvasId);
        }

        if (!nodeCreated)
        {
            await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
                store.AppendAgentCanvasOpLog(
                    grant.SessionId, turnId, boundCanvasId, "apeiform_blender_model_item", risk, decision, result.Summary,
                    JsonSerializer.Serialize(new
                    {
                        taskId = result.Task.TaskId,
                        itemCode = result.Task.ItemCode,
                        blend = result.Task.BlendRelativePath,
                        backup = result.Task.BackupRelativePath,
                        export = result.Task.ExportRelativePath,
                        previewAssetId = result.Task.PreviewAssetId,
                        exportedAssetId = result.Task.ExportedAssetId,
                    }, Json)), ct).ConfigureAwait(false);
        }

        var mutation = new AgentCanvasMutationSummary(
            boundCanvasId, turnId, addedNodeIds, [], [], addedEdges, 0,
            result.UpdatedManifestItem is not null ? 1 : 0,
            addedNodeIds.Length > 0 ? $"{result.Summary}；已新建并连接模型节点。" : result.Summary,
            updatedCanvas?.Revision);
        if (emitResult)
            EmitToolResult(grant, turnId, callId, "apeiform_blender_model_item", "completed", redactedArgs, JsonSerializer.Serialize(result, Json), mutation);
        return McpSuccess(result, mutation);
    }

    private async Task<McpToolCallResponse> HandleBlenderModelItemsAsync(
        McpSessionGrant grant, AgentSession session, string mode, Guid turnId, string callId,
        string redactedArgs, JsonElement args, Action<string, string, Guid?>? onProjectEvent, CancellationToken ct)
    {
        Guid manifestId = Guid.Parse(args.GetProperty("manifestId").GetString()!);
        Guid? agentNodeId = TryGuid(args, "agentNodeId");
        string exportFormat = (TryString(args, "exportFormat") ?? "glb").Trim().ToLowerInvariant();
        bool overwriteRequested = TryBool(args, "overwriteExisting") == true;
        bool renderPreview = TryBool(args, "renderPreview") ?? true;
        bool writeBackManifest = TryBool(args, "writeBackManifest") ?? true;
        bool retryFailed = TryBool(args, "retryFailed") ?? true;
        JsonElement items = args.GetProperty("items");
        Guid boundCanvasId = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            store.RequireManifestOwnedByCanvas(manifestId, canvas.CanvasId);
            return canvas.CanvasId;
        }, ct).ConfigureAwait(false);
        if (mode == AgentPermissionModes.Plan)
        {
            const string planMessage = "Plan 模式为只读规划模式，批量建模不会入队或写入画布/Manifest。";
            EmitToolResult(grant, turnId, callId, "apeiform_blender_model_items", "denied", redactedArgs,
                JsonSerializer.Serialize(new { denied = true, reason = planMessage }, Json));
            await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
                store.AppendAgentCanvasOpLog(grant.SessionId, turnId, boundCanvasId, "apeiform_blender_model_items",
                    "L1", "policy_deny", "[Plan只读拦截] 批量 Blender 建模", redactedArgs), ct).ConfigureAwait(false);
            return McpFailure("mcp_plan_readonly", planMessage);
        }
        Dictionary<Guid, string> manifestNames = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ManifestDocument? document = store.GetManifest(manifestId);
            return document is null
                ? new Dictionary<Guid, string>()
                : document.Items.ToDictionary(item => item.ItemId, item => item.Name);
        }, ct).ConfigureAwait(false);
        var results = new List<object>();
        var addedNodeIds = new List<Guid>();
        var modifiedNodeIds = new List<Guid>();
        var deletedNodeIds = new List<Guid>();
        int addedEdges = 0;
        int removedEdges = 0;
        int manifestItemsChanged = 0;
        long? latestRevision = null;
        Guid canvasId = boundCanvasId;
        int succeeded = 0;
        int failed = 0;
        int index = 0;
        foreach (JsonElement item in items.EnumerateArray())
        {
            index++;
            var itemArgs = new JsonObject
            {
                ["manifestPath"] = grant.ManifestPath,
                ["manifestId"] = manifestId,
                ["agentNodeId"] = agentNodeId,
                ["exportFormat"] = exportFormat,
                ["overwriteExisting"] = overwriteRequested,
                ["renderPreview"] = renderPreview,
                ["writeBackManifest"] = writeBackManifest,
            };
            if (TryGuid(args, "canvasId") is Guid requestedCanvas)
                itemArgs["canvasId"] = requestedCanvas;
            foreach (string key in new[] { "itemId", "itemCode", "templateType", "parameters", "resultTitle" })
            {
                if (!item.TryGetProperty(key, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
                    continue;
                itemArgs[key] = JsonNode.Parse(value.GetRawText());
            }
            if (!itemArgs.ContainsKey("resultTitle"))
            {
                Guid? itemId = TryGuid(item, "itemId");
                string? code = TryString(item, "itemCode");
                string? name = itemId is Guid knownId && manifestNames.TryGetValue(knownId, out string? knownName)
                    ? knownName
                    : null;
                itemArgs["resultTitle"] = $"{code ?? "模块"} · {name ?? "模型"}";
            }
            JsonElement itemArguments = JsonSerializer.SerializeToElement(itemArgs, Json);
            string itemCallId = $"{callId}-{index}";
            string label = $"{TryString(item, "itemCode") ?? $"#{index}"} / {TryString(item, "templateType") ?? "model"}";
            async Task<McpToolCallResponse> InvokeItemAsync(string callIdForItem)
            {
                try
                {
                    return await HandleBlenderModelItemAsync(
                        grant, session, mode, turnId, callIdForItem, redactedArgs, itemArguments, onProjectEvent, ct,
                        emitResult: false, emitEvents: false).ConfigureAwait(false);
                }
                catch (ProjectException ex)
                {
                    return McpFailure(ex.Code, ex.Message);
                }
                catch (BackendException ex)
                {
                    return McpFailure(ex.Code, ex.Message);
                }
            }
            McpToolCallResponse response = await InvokeItemAsync(itemCallId);
            int attempts = 1;
            bool retryable = response.ErrorCode is not (
                "mcp_plan_readonly" or
                "mcp_permission_denied" or
                "mcp_canvas_mismatch" or
                "manifest_missing" or
                "manifest_item_missing" or
                "node_missing" or
                "blender_overwrite_confirmation_required");
            if (!response.Ok && retryFailed && retryable)
            {
                attempts++;
                response = await InvokeItemAsync($"{itemCallId}-retry");
            }
            if (response.Ok)
            {
                succeeded++;
                if (response.CanvasChange is { } change)
                {
                    canvasId = change.CanvasId;
                    latestRevision = change.NewCanvasRevision ?? latestRevision;
                    addedNodeIds.AddRange(change.AddedNodeIds);
                    modifiedNodeIds.AddRange(change.ModifiedNodeIds);
                    deletedNodeIds.AddRange(change.DeletedNodeIds);
                    addedEdges += change.AddedEdges;
                    removedEdges += change.RemovedEdges;
                    manifestItemsChanged += change.ManifestItemsChanged;
                }
            }
            else
            {
                failed++;
            }
            Guid? exportedAssetId = null;
            Guid? taskId = null;
            string? exportPath = null;
            if (response.Result is { } result &&
                result.TryGetProperty("task", out JsonElement taskNode) &&
                taskNode.ValueKind == JsonValueKind.Object)
            {
                if (TryGuid(taskNode, "taskId") is Guid parsedTaskId) taskId = parsedTaskId;
                if (TryGuid(taskNode, "exportedAssetId") is Guid parsedAssetId) exportedAssetId = parsedAssetId;
                exportPath = TryString(taskNode, "exportRelativePath");
            }
            results.Add(new
            {
                label,
                itemId = TryGuid(item, "itemId"),
                itemCode = TryString(item, "itemCode"),
                attempts,
                ok = response.Ok,
                errorCode = response.ErrorCode,
                errorMessage = response.ErrorMessage,
                taskId,
                exportedAssetId,
                exportPath,
            });
            if (!response.Ok && (response.ErrorCode is "mcp_plan_readonly" or "mcp_permission_denied"))
            {
                var deniedSummary = new
                {
                    succeeded,
                    failed,
                    retryFailed,
                    items = results,
                };
                var deniedSummaryJson = JsonSerializer.SerializeToElement(deniedSummary, Json);
                EmitToolResult(grant, turnId, callId, "apeiform_blender_model_items", "denied",
                    redactedArgs, JsonSerializer.Serialize(deniedSummary, Json));
                return new McpToolCallResponse(
                    false,
                    response.ErrorCode,
                    response.ErrorMessage ?? "批量建模被权限策略拒绝。",
                    deniedSummaryJson);
            }
        }
        var aggregated = new AgentCanvasMutationSummary(
            canvasId, turnId, [.. addedNodeIds], [.. modifiedNodeIds], [.. deletedNodeIds],
            addedEdges, removedEdges, manifestItemsChanged,
            $"批量建模完成 {succeeded} 个，失败 {failed} 个；每个失败模块最多自动重试 1 次。",
            latestRevision);
        var summary = new
        {
            succeeded,
            failed,
            retryFailed,
            items = results,
        };
        EmitToolResult(grant, turnId, callId, "apeiform_blender_model_items", failed == 0 ? "completed" : "failed",
            redactedArgs, JsonSerializer.Serialize(summary, Json), aggregated);
        if (succeeded == 0 && failed > 0)
        {
            return new McpToolCallResponse(
                false,
                "blender_batch_all_failed",
                $"批量建模全部失败（{failed} 个）；失败详情见逐项结果。",
                JsonSerializer.SerializeToElement(summary, Json),
                aggregated);
        }
        return McpSuccess(summary, aggregated);
    }

    private async Task<(Guid[] AddedNodeIds, int AddedEdges, CanvasSnapshot? UpdatedCanvas, bool Created)> AttachAgentResultNodesAsync(
        McpSessionGrant grant,
        Guid turnId,
        Guid canvasId,
        Guid? agentNodeId,
        string opToolName,
        string risk,
        string decision,
        string summary,
        Func<CanvasNode, (CanvasNode[] Nodes, CanvasEdge[] ExtraEdges)> build,
        Action<string, string, Guid?>? onProjectEvent,
        CancellationToken ct)
    {
        if (agentNodeId is not Guid aid || aid == Guid.Empty)
            return ([], 0, null, false);
        var attached = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = snap.Canvases.First(c => c.CanvasId == canvasId);
            CanvasGraph graph = canvas.Graph ?? new CanvasGraph(new CanvasViewport(0, 0, 1), [], []);
            CanvasNode? agentNode = graph.Nodes.FirstOrDefault(node => node.Id == aid && node.Kind == "agent");
            if (agentNode is null)
                return ([], 0, (CanvasSnapshot?)canvas, false);

            (CanvasNode[] builtNodes, CanvasEdge[] extraEdges) = build(agentNode);
            if (builtNodes.Length == 0)
                return ([], 0, (CanvasSnapshot?)canvas, false);
            var reusedAssetNodes = new Dictionary<Guid, Guid>();
            var uniqueBuiltNodes = new List<CanvasNode>(builtNodes.Length);
            foreach (CanvasNode built in builtNodes)
            {
                CanvasNode? existingAsset = built.AgentResult is null && built.AssetId is Guid assetId
                    ? graph.Nodes.FirstOrDefault(node => node.Kind == "asset" && node.AssetId == assetId)
                    : null;
                if (existingAsset is not null)
                    reusedAssetNodes[built.Id] = existingAsset.Id;
                else
                    uniqueBuiltNodes.Add(built);
            }
            builtNodes = [.. uniqueBuiltNodes];
            if (reusedAssetNodes.Count > 0)
            {
                extraEdges = extraEdges
                    .Select(edge => edge with
                    {
                        From = reusedAssetNodes.GetValueOrDefault(edge.From, edge.From),
                        To = reusedAssetNodes.GetValueOrDefault(edge.To, edge.To),
                    })
                    .Where(edge => edge.From != edge.To)
                    .ToArray();
            }
            if (builtNodes.Length == 0)
                return ([], 0, (CanvasSnapshot?)canvas, false);
            var occupied = graph.Nodes.ToList();
            for (int builtIndex = 0; builtIndex < builtNodes.Length; builtIndex++)
            {
                CanvasNode built = builtNodes[builtIndex];
                (double x, double y) = FindFreeNodePosition(
                    occupied, built.X, built.Y, built.Width, built.Height);
                built = built with { X = x, Y = y };
                builtNodes[builtIndex] = built;
                occupied.Add(built);
            }
            Guid[] addedIds = builtNodes.Select(node => node.Id).ToArray();
            var edges = (graph.Edges ?? []).ToList();
            var edgeKeys = edges.Select(edge => (edge.From, edge.To, edge.Kind)).ToHashSet();
            int addedEdges = 0;
            foreach (Guid id in addedIds)
            {
                var edge = new CanvasEdge(aid, id, "workflow");
                if (edgeKeys.Add((edge.From, edge.To, edge.Kind)))
                {
                    edges.Add(edge);
                    addedEdges++;
                }
            }
            foreach (CanvasEdge edge in extraEdges)
            {
                if (edgeKeys.Add((edge.From, edge.To, edge.Kind)))
                {
                    edges.Add(edge);
                    addedEdges++;
                }
            }
            CanvasGraph nextGraph = graph with { Nodes = [.. graph.Nodes, .. builtNodes], Edges = [.. edges] };
            Guid[] assets = canvas.AssetIds
                .Concat(builtNodes.Select(node => node.AssetId).OfType<Guid>())
                .Concat(builtNodes.Select(node => node.AgentResult?.PreviewAssetId).OfType<Guid>())
                .Distinct()
                .ToArray();
            (CanvasSnapshot saved, _) = store.SaveAgentCanvasMutation(
                grant.SessionId, turnId, canvas.CanvasId, canvas.Revision, canvas.Name, assets, nextGraph,
                addedNodeIds: addedIds, modifiedNodeIds: [], deletedNodeIds: [],
                addedEdgesDelta: addedEdges, removedEdgesDelta: 0,
                opToolName: opToolName, opRiskLevel: risk, opDecision: decision, opSummary: summary,
                opDetailsJson: JsonSerializer.Serialize(new { agentNodeId = aid, addedNodeIds = addedIds, addedEdges }, Json));
            return (addedIds, addedEdges, (CanvasSnapshot?)saved, true);
        }, ct).ConfigureAwait(false);
        if (attached.Item4)
            onProjectEvent?.Invoke("canvas.saved", grant.ManifestPath, canvasId);
        return attached;
    }

    private async Task<McpToolCallResponse> HandleBlenderAssembleModelsAsync(
        McpSessionGrant grant, AgentSession session, string mode, Guid turnId, string callId,
        string redactedArgs, JsonElement args, Action<string, string, Guid?>? onProjectEvent, CancellationToken ct)
    {
        BlenderModelingService blender = RequireBlenderService();
        Guid? agentNodeId = TryGuid(args, "agentNodeId");
        Guid? agentRunId = TryGuid(args, "agentRunId");
        bool overwriteRequested = TryBool(args, "overwriteExisting") == true;
        bool renderPreview = TryBool(args, "renderPreview") ?? true;
        string exportFormat = (TryString(args, "exportFormat") ?? "glb").Trim().ToLowerInvariant();
        string? blendArg = TryString(args, "blendRelativePath");
        string? exportArg = TryString(args, "exportRelativePath");
        string? referenceNote = TryString(args, "referenceNote");
        string? resultTitle = TryString(args, "resultTitle");
        double gridUnitMeters = TryDouble(args, "gridUnitMeters") ?? 0.25;
        bool snapToGrid = TryBool(args, "snapToGrid") ?? true;
        bool alignToGround = TryBool(args, "alignToGround") ?? true;
        BlenderAssemblyPart[] parts = args.GetProperty("parts").EnumerateArray().Select(part => new BlenderAssemblyPart(
            Guid.Parse(part.GetProperty("assetId").GetString()!),
            ReadTriple(part.GetProperty("position")),
            ReadTriple(part.GetProperty("rotationDeg")),
            ReadTriple(part.GetProperty("scale")))).ToArray();

        (Guid boundCanvasId, bool targetExists) = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            bool exists = false;
            if (!string.IsNullOrWhiteSpace(blendArg))
                exists |= File.Exists(store.ResolveValidatedRelativeProjectFilePath(store.ValidateRelativeProjectFilePath(blendArg)));
            if (!string.IsNullOrWhiteSpace(exportArg))
                exists |= File.Exists(store.ResolveValidatedRelativeProjectFilePath(store.ValidateRelativeProjectFilePath(exportArg)));
            return (canvas.CanvasId, exists);
        }, ct).ConfigureAwait(false);
        if (targetExists && !overwriteRequested)
            return McpFailure("blender_overwrite_confirmation_required", "目标组装模型文件已存在，覆盖已有资产需要显式确认并经 L2 权限卡确认。");
        string risk = targetExists || overwriteRequested ? "L2" : "L1";
        string label = targetExists || overwriteRequested
            ? $"Blender 模块组装覆盖已有模型（{parts.Length} 个源模型 → {exportFormat.ToUpperInvariant()}）"
            : $"Blender 模块组装（{parts.Length} 个源模型 → {exportFormat.ToUpperInvariant()}）";
        (bool allowed, string decision, string? denyCode, string? denyMsg) = await AuthorizeMutationAsync(
            grant, mode, turnId, callId, "apeiform_blender_assemble_models", risk, label, redactedArgs, args, ct).ConfigureAwait(false);
        if (!allowed) return McpFailure(denyCode!, denyMsg!);

        BlenderRunAssemblyResult result = await blender.RunAssemblyAsync(
            new BlenderRunAssemblyRequest(
                ManifestPath: grant.ManifestPath,
                CanvasId: boundCanvasId,
                Parts: parts,
                AgentNodeId: agentNodeId,
                AgentRunId: agentRunId,
                ReferenceNote: referenceNote,
                ExportFormat: exportFormat,
                BlendRelativePath: blendArg,
                ExportRelativePath: exportArg,
                OverwriteExisting: overwriteRequested,
                RenderPreview: renderPreview,
                ResultTitle: resultTitle,
                GridUnitMeters: gridUnitMeters,
                SnapToGrid: snapToGrid,
                AlignToGround: alignToGround),
            actorSource: "agent",
            onProjectEvent: onProjectEvent,
            ct: ct).ConfigureAwait(false);

        var attached = await AttachAgentResultNodesAsync(
            grant, turnId, boundCanvasId, agentNodeId, "apeiform_blender_assemble_models", risk, decision,
            "新建并连接模块组装模型节点",
            agentNode => (new[]
            {
                new CanvasNode(
                    Guid.NewGuid(), "asset", agentNode.X + agentNode.Width + 72, agentNode.Y, 260, 360,
                    Title: string.IsNullOrWhiteSpace(resultTitle) ? $"{agentNode.Title ?? "Agent"} · 组装模型" : resultTitle!.Trim(),
                    AssetId: result.ExportedAsset.AssetId,
                    AgentResult: new AgentResultData(
                        TaskType: "assembly",
                        PreviewAssetId: result.PreviewAsset?.AssetId,
                        ExportRelativePath: result.Task.ExportRelativePath,
                        MeasuredLength: result.Task.MeasuredLength,
                        MeasuredWidth: result.Task.MeasuredWidth,
                        MeasuredHeight: result.Task.MeasuredHeight,
                        Summary: result.Summary)),
            }, []),
            onProjectEvent,
            ct).ConfigureAwait(false);
        if (!attached.Created)
        {
            await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
                store.AppendAgentCanvasOpLog(grant.SessionId, turnId, boundCanvasId, "apeiform_blender_assemble_models",
                    risk, decision, result.Summary, JsonSerializer.Serialize(new
                    {
                        taskId = result.Task.TaskId,
                        export = result.Task.ExportRelativePath,
                        exportedAssetId = result.ExportedAsset.AssetId,
                    }, Json)), ct).ConfigureAwait(false);
        }
        var mutation = new AgentCanvasMutationSummary(
            boundCanvasId, turnId, attached.AddedNodeIds, [], [], attached.AddedEdges, 0, 0,
            attached.Created ? $"{result.Summary}；已新建并连接模型节点。" : result.Summary,
            attached.UpdatedCanvas?.Revision);
        EmitToolResult(grant, turnId, callId, "apeiform_blender_assemble_models", "completed", redactedArgs,
            JsonSerializer.Serialize(result, Json), mutation);
        return McpSuccess(result, mutation);
    }

    private async Task<McpToolCallResponse> HandleBlenderApplyMaterialsAsync(
        McpSessionGrant grant, AgentSession session, string mode, Guid turnId, string callId,
        string redactedArgs, JsonElement args, Action<string, string, Guid?>? onProjectEvent, CancellationToken ct)
    {
        BlenderModelingService blender = RequireBlenderService();
        Guid? agentNodeId = TryGuid(args, "agentNodeId");
        Guid? agentRunId = TryGuid(args, "agentRunId");
        Guid? providerId = TryGuid(args, "providerId");
        Guid sourceModelAssetId = Guid.Parse(args.GetProperty("sourceModelAssetId").GetString()!);
        string prompt = args.GetProperty("prompt").GetString()!;
        string? modelId = TryString(args, "modelId");
        string[]? textureKinds = args.TryGetProperty("textureKinds", out JsonElement kindsEl)
            ? kindsEl.EnumerateArray().Select(item => item.GetString()!).ToArray()
            : null;
        Guid[]? referenceAssetIds = args.TryGetProperty("referenceAssetIds", out JsonElement refsEl)
            ? refsEl.EnumerateArray().Select(item => Guid.Parse(item.GetString()!)).ToArray()
            : null;
        BlenderMaterialTextureInput[]? textureAssets = args.TryGetProperty("textureAssets", out JsonElement texturesEl)
            ? texturesEl.EnumerateArray().Select(item => new BlenderMaterialTextureInput(
                item.GetProperty("kind").GetString()!,
                Guid.Parse(item.GetProperty("assetId").GetString()!))).ToArray()
            : null;
        bool overwriteRequested = TryBool(args, "overwriteExisting") == true;
        bool renderPreview = TryBool(args, "renderPreview") ?? true;
        string exportFormat = (TryString(args, "exportFormat") ?? "glb").Trim().ToLowerInvariant();
        string? blendArg = TryString(args, "blendRelativePath");
        string? exportArg = TryString(args, "exportRelativePath");
        string? resultTitle = TryString(args, "resultTitle");

        (Guid boundCanvasId, bool targetExists) = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            bool exists = false;
            if (!string.IsNullOrWhiteSpace(blendArg))
                exists |= File.Exists(store.ResolveValidatedRelativeProjectFilePath(store.ValidateRelativeProjectFilePath(blendArg)));
            if (!string.IsNullOrWhiteSpace(exportArg))
                exists |= File.Exists(store.ResolveValidatedRelativeProjectFilePath(store.ValidateRelativeProjectFilePath(exportArg)));
            return (canvas.CanvasId, exists);
        }, ct).ConfigureAwait(false);
        if (targetExists && !overwriteRequested)
            return McpFailure("blender_overwrite_confirmation_required", "目标材质模型文件已存在，覆盖已有资产需要显式确认并经 L2 权限卡确认。");
        bool generatesTextures = textureAssets is not { Length: > 0 };
        string risk = targetExists || overwriteRequested || generatesTextures ? "L2" : "L1";
        string label = generatesTextures
            ? "生成 PBR 贴图并绑定到源模型（复用现有图片生成渠道）"
            : targetExists || overwriteRequested
                ? $"覆盖已有产物：使用 {textureAssets!.Length} 张已有贴图绑定源模型"
                : $"使用 {textureAssets!.Length} 张已有贴图绑定源模型";
        (bool allowed, string decision, string? denyCode, string? denyMsg) = await AuthorizeMutationAsync(
            grant, mode, turnId, callId, "apeiform_blender_apply_materials", risk, label, redactedArgs, args, ct).ConfigureAwait(false);
        if (!allowed) return McpFailure(denyCode!, denyMsg!);

        BlenderRunMaterialResult result = await blender.RunMaterialAsync(
            new BlenderRunMaterialRequest(
                ManifestPath: grant.ManifestPath,
                CanvasId: boundCanvasId,
                SourceModelAssetId: sourceModelAssetId,
                Prompt: prompt,
                AgentNodeId: agentNodeId,
                AgentRunId: agentRunId,
                ProviderId: providerId,
                ModelId: modelId,
                TextureKinds: textureKinds,
                ReferenceAssetIds: referenceAssetIds,
                TextureAssets: textureAssets,
                ExportFormat: exportFormat,
                BlendRelativePath: blendArg,
                ExportRelativePath: exportArg,
                OverwriteExisting: overwriteRequested,
                RenderPreview: renderPreview,
                ResultTitle: resultTitle),
            actorSource: "agent",
            onProjectEvent: onProjectEvent,
            ct: ct).ConfigureAwait(false);

        var attached = await AttachAgentResultNodesAsync(
            grant, turnId, boundCanvasId, agentNodeId, "apeiform_blender_apply_materials", risk, decision,
            "新建并连接材质贴图节点组与模型结果节点",
            agentNode =>
            {
                Guid modelNodeId = Guid.NewGuid();
                var textureNodes = result.TextureAssets.Select((asset, index) => new CanvasNode(
                    Guid.NewGuid(), "asset",
                    agentNode.X,
                    agentNode.Y + agentNode.Height + 64 + index * 180,
                    220,
                    170,
                    Title: $"{(result.Task.MaterialSlots.ElementAtOrDefault(index) switch
                    {
                        "baseColor" => "BaseColor",
                        "normal" => "Normal",
                        "roughness" => "Roughness",
                        var other => other ?? "PBR",
                    })} 贴图",
                    AssetId: asset.AssetId)).ToArray();
                var modelNode = new CanvasNode(
                    modelNodeId, "asset", agentNode.X + agentNode.Width + 72, agentNode.Y, 260, 360,
                    Title: string.IsNullOrWhiteSpace(resultTitle) ? $"{agentNode.Title ?? "Agent"} · 材质模型" : resultTitle!.Trim(),
                    AssetId: result.ExportedAsset.AssetId,
                    AgentResult: new AgentResultData(
                        TaskType: "material",
                        PreviewAssetId: result.PreviewAsset?.AssetId,
                        ExportRelativePath: result.Task.ExportRelativePath,
                        MeasuredLength: result.Task.MeasuredLength,
                        MeasuredWidth: result.Task.MeasuredWidth,
                        MeasuredHeight: result.Task.MeasuredHeight,
                        Summary: result.Summary));
                var extraEdges = textureNodes.Select(node => new CanvasEdge(node.Id, modelNodeId, "reference")).ToArray();
                return ([.. textureNodes, modelNode], extraEdges);
            },
            onProjectEvent,
            ct).ConfigureAwait(false);
        if (!attached.Created)
        {
            await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
                store.AppendAgentCanvasOpLog(grant.SessionId, turnId, boundCanvasId, "apeiform_blender_apply_materials",
                    risk, decision, result.Summary, JsonSerializer.Serialize(new
                    {
                        taskId = result.Task.TaskId,
                        export = result.Task.ExportRelativePath,
                        exportedAssetId = result.ExportedAsset.AssetId,
                        textureAssetIds = result.TextureAssets.Select(asset => asset.AssetId).ToArray(),
                    }, Json)), ct).ConfigureAwait(false);
        }
        var mutation = new AgentCanvasMutationSummary(
            boundCanvasId, turnId, attached.AddedNodeIds, [], [], attached.AddedEdges, 0, 0,
            attached.Created ? $"{result.Summary}；已新建并连接贴图节点组与模型节点。" : result.Summary,
            attached.UpdatedCanvas?.Revision);
        EmitToolResult(grant, turnId, callId, "apeiform_blender_apply_materials", "completed", redactedArgs,
            JsonSerializer.Serialize(result, Json), mutation);
        return McpSuccess(result, mutation);
    }

    private async Task<McpToolCallResponse> HandleBlenderAcceptanceExportAsync(
        McpSessionGrant grant, AgentSession session, string mode, Guid turnId, string callId,
        string redactedArgs, JsonElement args, Action<string, string, Guid?>? onProjectEvent, CancellationToken ct)
    {
        BlenderModelingService blender = RequireBlenderService();
        Guid sourceModelAssetId = Guid.Parse(args.GetProperty("sourceModelAssetId").GetString()!);
        Guid? agentNodeId = TryGuid(args, "agentNodeId");
        Guid? agentRunId = TryGuid(args, "agentRunId");
        bool overwriteRequested = TryBool(args, "overwriteExisting") == true;
        bool renderPreview = TryBool(args, "renderPreview") ?? true;
        string? resultTitle = TryString(args, "resultTitle");
        (Guid boundCanvasId, bool targetExists) = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            bool exists = false;
            if (agentRunId is Guid runId && runId != Guid.Empty)
            {
                string prefix = $"modeling/acceptance/{runId:N}";
                foreach (string target in new[]
                {
                    $"{prefix}/model.blend",
                    $"{prefix}/model.glb",
                    $"{prefix}/model.fbx",
                    $"{prefix}/preview.png",
                })
                {
                    string clean = store.ValidateRelativeProjectFilePath(target);
                    exists |= File.Exists(store.ResolveValidatedRelativeProjectFilePath(clean));
                }
            }
            return (canvas.CanvasId, exists);
        }, ct).ConfigureAwait(false);
        if (targetExists && !overwriteRequested)
            return McpFailure("blender_overwrite_confirmation_required", "验收导出目标已存在，覆盖需要显式确认并经 L2 权限卡确认。");
        string risk = targetExists || overwriteRequested ? "L2" : "L1";
        string label = targetExists || overwriteRequested
            ? "Blender 验收导出覆盖已有产物（GLB + FBX + .blend + 预览图）"
            : "Blender 验收导出（GLB + FBX + .blend + 预览图）";
        (bool allowed, string decision, string? denyCode, string? denyMsg) = await AuthorizeMutationAsync(
            grant, mode, turnId, callId, "apeiform_blender_acceptance_export", risk, label, redactedArgs, args, ct).ConfigureAwait(false);
        if (!allowed) return McpFailure(denyCode!, denyMsg!);

        BlenderRunAcceptanceResult result = await blender.RunAcceptanceExportAsync(
            new BlenderRunAcceptanceRequest(
                ManifestPath: grant.ManifestPath,
                CanvasId: boundCanvasId,
                SourceModelAssetId: sourceModelAssetId,
                AgentNodeId: agentNodeId,
                AgentRunId: agentRunId,
                OverwriteExisting: overwriteRequested,
                RenderPreview: renderPreview,
                ResultTitle: resultTitle),
            actorSource: "agent",
            onProjectEvent: onProjectEvent,
            ct: ct).ConfigureAwait(false);

        var attached = await AttachAgentResultNodesAsync(
            grant, turnId, boundCanvasId, agentNodeId, "apeiform_blender_acceptance_export", risk, decision,
            "新建并连接验收导出模型节点",
            agentNode => (new[]
            {
                new CanvasNode(
                    Guid.NewGuid(), "asset", agentNode.X + agentNode.Width + 72, agentNode.Y, 276, 460,
                    Title: string.IsNullOrWhiteSpace(resultTitle) ? $"{agentNode.Title ?? "Agent"} · 验收导出" : resultTitle!.Trim(),
                    AssetId: result.ExportedAsset.AssetId,
                    AgentResult: new AgentResultData(
                        TaskType: "acceptance",
                        PreviewAssetId: result.PreviewAsset?.AssetId,
                        ExportRelativePath: result.GlbRelativePath,
                        MeasuredLength: result.Task.MeasuredLength,
                        MeasuredWidth: result.Task.MeasuredWidth,
                        MeasuredHeight: result.Task.MeasuredHeight,
                        Summary: result.Summary,
                        BlendRelativePath: result.BlendRelativePath,
                        GlbRelativePath: result.GlbRelativePath,
                        FbxRelativePath: result.FbxRelativePath)),
            }, []),
            onProjectEvent,
            ct).ConfigureAwait(false);
        if (!attached.Created)
        {
            await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
                store.AppendAgentCanvasOpLog(grant.SessionId, turnId, boundCanvasId, "apeiform_blender_acceptance_export",
                    risk, decision, result.Summary, JsonSerializer.Serialize(new
                    {
                        taskId = result.Task.TaskId,
                        blend = result.BlendRelativePath,
                        glb = result.GlbRelativePath,
                        fbx = result.FbxRelativePath,
                        preview = result.PreviewRelativePath,
                        exportedAssetId = result.ExportedAsset.AssetId,
                    }, Json)), ct).ConfigureAwait(false);
        }
        var mutation = new AgentCanvasMutationSummary(
            boundCanvasId, turnId, attached.AddedNodeIds, [], [], attached.AddedEdges, 0, 0,
            attached.Created ? $"{result.Summary}；已新建并连接验收导出节点。" : result.Summary,
            attached.UpdatedCanvas?.Revision);
        EmitToolResult(grant, turnId, callId, "apeiform_blender_acceptance_export", "completed", redactedArgs,
            JsonSerializer.Serialize(result, Json), mutation);
        return McpSuccess(result, mutation);
    }

    private static double[] ReadTriple(JsonElement array) =>
        array.EnumerateArray().Select(value => value.GetDouble()).ToArray();

    private async Task<McpToolCallResponse> HandleBlenderExecutePythonAsync(
        McpSessionGrant grant, AgentSession session, string mode, Guid turnId, string callId,
        string redactedArgs, JsonElement args, CancellationToken ct)
    {
        BlenderModelingService blender = RequireBlenderService();
        string code = args.GetProperty("code").GetString()!;
        string? blendRel = TryString(args, "blendRelativePath");
        bool useLive = TryBool(args, "useLiveBridge") == true;
        bool saveAfter = TryBool(args, "saveBlendAfter") == true;
        string? reason = TryString(args, "reason");

        (Guid boundCanvasId, string? validatedBlendRel, BlenderFileFingerprint? preBlendFp) =
            await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
            {
                ProjectSnapshot snap = store.GetSnapshot();
                CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
                string? cleanBlend = null;
                BlenderFileFingerprint? fp = null;
                if (!string.IsNullOrWhiteSpace(blendRel))
                {
                    cleanBlend = store.ValidateRelativeProjectFilePath(blendRel);
                    if (!cleanBlend.EndsWith(".blend", StringComparison.OrdinalIgnoreCase))
                        throw new BackendException("blender_invalid_path", "目标文件必须以 .blend 结尾。");
                    string abs = store.ResolveValidatedRelativeProjectFilePath(cleanBlend);
                    fp = BlenderFileFingerprint.Capture(abs);
                }
                return (canvas.CanvasId, cleanBlend, fp);
            }, ct).ConfigureAwait(false);
        blendRel = validatedBlendRel;

        string[] warnings = BlenderTemplateScripts.ScanPythonDanger(code);
        string warnSummary = warnings.Length > 0 ? $" [高危命中：{string.Join("；", warnings)}]" : string.Empty;
        string liveCaveat = useLive ? " [实时桥接：无法绑定交互窗口内当前打开场景，不提供审批前后场景一致性保证]" : string.Empty;
        string label = $"[L3 等同本机不受限代码执行·无 OS 沙箱] 目标：{blendRel ?? (useLive ? "实时 Blender 桥接" : "内存场景")}（修改已有 .blend 前自动备份）{liveCaveat}{warnSummary}";

        // Display FULL Python code, explicit privilege boundary, target snapshot / live-bridge caveat, and advisory static risk warnings on the Permission Card.
        // Note: ArgumentsSha256 is still bound strictly to `args` (the original tool payload).
        string cardArgsJson = JsonSerializer.Serialize(new
        {
            privilegeBoundary = "等同本机当前桌面用户完整权限执行不受限 Python 代码（无 OS 沙箱隔离，可读写本机用户有权限的文件与进程）",
            staticScanNotice = "以下静态风险扫描仅作审批提示，不构成安全防护边界，请逐行审查下方完整脚本后再决定是否放行",
            liveBridgeTimeoutNotice = useLive
                ? "注意：实时桥接模式下后端无法绑定或核验交互式 Blender 窗口内当前打开的场景状态，不能提供目标场景审批前后一致性保证；且客户端超时不会撤销已在 Blender 中启动执行的代码"
                : null,
            targetBlendSnapshot = preBlendFp is null ? null : new
            {
                relativePath = blendRel,
                exists = preBlendFp.Exists,
                sizeBytes = preBlendFp.SizeBytes,
                sha256 = preBlendFp.Sha256,
            },
            staticRiskWarnings = warnings,
            blendRelativePath = blendRel,
            useLiveBridge = useLive,
            saveBlendAfter = saveAfter,
            reason,
            code,
        }, Json);

        // Strictly L3: blocked in Plan mode; ALWAYS requires user Permission Card even in Auto-Safe!
        (bool allowed, string decision, string? denyCode, string? denyMsg) = await AuthorizeMutationAsync(
            grant, mode, turnId, callId, "apeiform_blender_execute_python", "L3", label, cardArgsJson, args, ct).ConfigureAwait(false);
        if (!allowed)
            return McpFailure(denyCode!, denyMsg!);

        var pyApproval = new BlenderPythonApprovalSnapshot(blendRel, preBlendFp, useLive);

        BlenderExecutePythonResult result = await blender.ExecutePythonAsync(
            new BlenderExecutePythonRequest(grant.ManifestPath, code, blendRel, useLive, saveAfter),
            actorSource: "agent",
            canvasId: boundCanvasId,
            approval: pyApproval,
            ct: ct).ConfigureAwait(false);

        await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
            store.AppendAgentCanvasOpLog(
                grant.SessionId, turnId, boundCanvasId, "apeiform_blender_execute_python", "L3", decision,
                result.Ok
                    ? $"Blender L3 任意 Python 执行成功（等同本机桌面用户完整权限，无 OS 沙箱，目标 {blendRel ?? (useLive ? "live" : "memory")}）"
                    : $"Blender L3 任意 Python 执行失败：{result.ErrorMessage}",
                JsonSerializer.Serialize(new { blend = result.BlendRelativePath, backup = result.BackupRelativePath, ok = result.Ok, warnings }, Json)), ct).ConfigureAwait(false);

        EmitToolResult(grant, turnId, callId, "apeiform_blender_execute_python", result.Ok ? "completed" : "failed", redactedArgs, JsonSerializer.Serialize(result, Json));
        return result.Ok ? McpSuccess(result) : McpFailure("blender_python_failed", result.ErrorMessage ?? "Blender Python 执行失败。");
    }

    private static BlenderModelingParameters? ParseBlenderParameters(JsonElement parent)
    {
        if (!parent.TryGetProperty("parameters", out JsonElement p) || p.ValueKind != JsonValueKind.Object)
            return null;
        return new BlenderModelingParameters(
            ArchWidth: TryDouble(p, "archWidth"),
            ArchHeight: TryDouble(p, "archHeight"),
            ArchSegments: TryInt(p, "archSegments"),
            BevelWidth: TryDouble(p, "bevelWidth"),
            BaseboardHeight: TryDouble(p, "baseboardHeight"),
            CorniceHeight: TryDouble(p, "corniceHeight"),
            Sides: TryInt(p, "sides"),
            BaseHeight: TryDouble(p, "baseHeight"),
            CapitalHeight: TryDouble(p, "capitalHeight"),
            Fluted: TryBool(p, "fluted"),
            StepCount: TryInt(p, "stepCount"),
            NosingDepth: TryDouble(p, "nosingDepth"),
            WindowWidth: TryDouble(p, "windowWidth"),
            WindowHeight: TryDouble(p, "windowHeight"),
            SillHeight: TryDouble(p, "sillHeight"),
            FrameThickness: TryDouble(p, "frameThickness"));
    }

    // ---- Permission Gate Coordinator ----

    private async Task<(bool Allowed, string Decision, string? ErrorCode, string? ErrorMessage)> AuthorizeMutationAsync(
        McpSessionGrant grant,
        string permissionMode,
        Guid turnId,
        string callId,
        string toolName,
        string riskLevel,
        string title,
        string redactedArgs,
        JsonElement rawArgs,
        CancellationToken ct,
        bool emitEvents = true)
    {
        if (permissionMode == AgentPermissionModes.Plan)
        {
            const string msg = "Plan 模式为只读规划模式，禁止写入画布或 Manifest。请仅输出方案，或由用户切换到 Ask / Auto-Safe 模式。";
            if (emitEvents)
                EmitToolResult(grant, turnId, callId, toolName, "denied", redactedArgs, JsonSerializer.Serialize(new { denied = true, reason = msg }, Json));
            await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
                store.AppendAgentCanvasOpLog(grant.SessionId, turnId, grant.CanvasId, toolName, riskLevel, "policy_deny", $"[Plan只读拦截] {title}", redactedArgs), ct).ConfigureAwait(false);
            return (false, "policy_deny", "mcp_plan_readonly", msg);
        }

        if (permissionMode == AgentPermissionModes.AutoSafe && riskLevel == "L1")
        {
            if (emitEvents)
                EmitToolStart(grant, turnId, callId, toolName, title, redactedArgs, "running");
            return (true, "auto", null, null);
        }

        // Ask mode (all mutations, strictly per-batch) & Auto-Safe L2: ALWAYS require explicit UI Permission Card.
        // No `allow_always` option is offered: Ask mode is strictly batch-by-batch, and L2 never allows session grants.
        if (emitEvents)
            EmitToolStart(grant, turnId, callId, toolName, title, redactedArgs, "pending_approval");
        string requestId = Guid.NewGuid().ToString("N");
        string sha256 = CodexPermissionGate.ComputeArgumentsSha256(rawArgs);
        AgentPermissionOption[] options =
        [
            new("allow_once", "允许此批", "allow_once"),
            new("reject_once", "拒绝", "reject_once"),
        ];

        var permInfo = new AgentPermissionRequestInfo(
            requestId,
            grant.SessionId,
            toolName,
            title,
            redactedArgs,
            sha256,
            options,
            DateTimeOffset.UtcNow.AddSeconds(120));

        AcpPermissionReply reply = await _agents.RequestMcpPermissionAsync(
            grant.ManifestPath, grant.SessionId, turnId, permInfo, ct).ConfigureAwait(false);

        if (reply.Decision == AgentPermissionDecision.AllowOnce)
            return (true, "allow_once", null, null);

        string denyReason = $"用户拒绝或审批超时，已拦截 {toolName}（{title}）。";
        if (emitEvents)
            EmitToolResult(grant, turnId, callId, toolName, "denied", redactedArgs, JsonSerializer.Serialize(new { denied = true, reason = denyReason }, Json));
        await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
            store.AppendAgentCanvasOpLog(grant.SessionId, turnId, grant.CanvasId, toolName, riskLevel, "deny", $"[用户拒绝] {title}", redactedArgs), ct).ConfigureAwait(false);
        return (false, "deny", "mcp_permission_denied", denyReason);
    }

    private void EmitToolStart(McpSessionGrant grant, Guid turnId, string callId, string toolName, string title, string argsJson, string status)
    {
        _agents.RecordMcpStreamEvent(grant.ManifestPath, grant.SessionId, new AgentStreamEvent(
            0, grant.SessionId, turnId, AgentEventKind.ToolCallStart, DateTimeOffset.UtcNow,
            ToolCall: new AgentToolCallInfo(callId, toolName, Kind: "mcp", Title: title, Status: status, ArgumentsJson: argsJson)));
    }

    private void EmitToolResult(McpSessionGrant grant, Guid turnId, string callId, string toolName, string status, string argsJson, string resultJson, AgentCanvasMutationSummary? canvasChange = null)
    {
        _agents.RecordMcpStreamEvent(grant.ManifestPath, grant.SessionId, new AgentStreamEvent(
            0, grant.SessionId, turnId, AgentEventKind.ToolCallResult, DateTimeOffset.UtcNow,
            ToolCall: new AgentToolCallInfo(callId, toolName, Kind: "mcp", Title: canvasChange?.SummaryText ?? toolName, Status: status, ArgumentsJson: argsJson, ResultJson: resultJson),
            CanvasChange: canvasChange));
    }

    private static (double X, double Y) FindFreeNodePosition(
        IReadOnlyCollection<CanvasNode> occupied,
        double preferredX,
        double preferredY,
        double width,
        double height)
    {
        const double gap = 24;
        const int columns = 8;
        const int rows = 24;
        bool IsFree(double x, double y) => occupied.All(node =>
            x + width + gap <= node.X || node.X + node.Width + gap <= x ||
            y + height + gap <= node.Y || node.Y + node.Height + gap <= y);
        for (int row = 0; row < rows; row++)
        {
            for (int column = 0; column < columns; column++)
            {
                double x = preferredX + column * (width + gap);
                double y = preferredY + row * (height + gap);
                if (IsFree(x, y))
                    return (Math.Round(x, 2), Math.Round(y, 2));
            }
        }
        double fallbackX = roundedCoordinate(preferredX + columns * (width + gap));
        double fallbackY = roundedCoordinate(preferredY + rows * (height + gap));
        return (fallbackX, fallbackY);

        static double roundedCoordinate(double value) => Math.Round(value, 2);
    }

    // ---- Helpers ----

    private Task VerifyBoundCanvasUpFrontAsync(McpSessionGrant grant, AgentSession session, JsonElement args, CancellationToken ct) =>
        _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            // Up-front Manifest ownership check for node payloads (manifest nodes, stage.manifestId, gate.manifestId):
            // a cross-canvas / unowned reference is rejected BEFORE any permission card is shown. The storage layer
            // re-verifies the same rule inside the final transaction.
            foreach (JsonElement node in EnumerateNodePayloads(args))
            {
                if (node.TryGetProperty("manifest", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.Object && TryGuid(mEl, "manifestId") is Guid mid)
                    store.RequireManifestOwnedByCanvas(mid, canvas.CanvasId);
                if (node.TryGetProperty("stage", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.Object && TryGuid(sEl, "manifestId") is Guid sid)
                    store.RequireManifestOwnedByCanvas(sid, canvas.CanvasId);
                if (node.TryGetProperty("gate", out JsonElement gEl) && gEl.ValueKind == JsonValueKind.Object && TryGuid(gEl, "manifestId") is Guid gid)
                    store.RequireManifestOwnedByCanvas(gid, canvas.CanvasId);
            }
            return true;
        }, ct);

    private static IEnumerable<JsonElement> EnumerateNodePayloads(JsonElement args)
    {
        if (args.TryGetProperty("nodes", out JsonElement nodesEl) && nodesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement node in nodesEl.EnumerateArray())
                yield return node;
        }
        // apeiform_update_node carries its node payload at the top level (stage / gate objects are siblings of nodeId).
        if (args.TryGetProperty("stage", out _) || args.TryGetProperty("gate", out _))
            yield return args;
    }

    private static bool IsProtectedCanvasNode(CanvasNode node, HashSet<Guid> agentOwned) =>
        !agentOwned.Contains(node.Id) ||
        node.Kind == "manifest" ||
        (node.Kind == "gate" && string.Equals(node.Gate?.Status, "approved", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Enforces strict canvas binding:
    /// - If the grant or session is bound to a canvas, any explicit `canvasId` argument that differs is rejected (`mcp_canvas_mismatch`).
    /// - If neither grant nor session has a bound canvas yet, the server selects the project's primary canvas and pins it onto the grant;
    ///   an explicit caller `canvasId` differing from that pinned canvas is still rejected.
    /// </summary>
    private static CanvasSnapshot ResolveBoundCanvas(ProjectSnapshot snap, JsonElement args, McpSessionGrant grant, AgentSession session)
    {
        Guid? requested = TryGuid(args, "canvasId");
        Guid? existingBound = grant.CanvasId ?? session.CanvasId;

        Guid pinnedCanvasId;
        if (existingBound is Guid bid && bid != Guid.Empty)
        {
            pinnedCanvasId = grant.PinCanvasIfUnset(bid);
        }
        else
        {
            CanvasSnapshot primary = snap.Canvases.FirstOrDefault()
                ?? throw new ProjectException("canvas_missing", "项目中没有任何画布。");
            pinnedCanvasId = grant.PinCanvasIfUnset(primary.CanvasId);
        }

        if (requested is Guid req && req != pinnedCanvasId)
        {
            throw new ProjectException(
                "mcp_canvas_mismatch",
                $"MCP 令牌已严格绑定画布 {pinnedCanvasId:D}，禁止跨画布访问 {req:D}。");
        }

        return snap.Canvases.FirstOrDefault(c => c.CanvasId == pinnedCanvasId)
            ?? throw new ProjectException("canvas_missing", $"绑定的画布 {pinnedCanvasId:D} 已不存在。");
    }

    private static Guid ResolveNodeRef(string raw, Dictionary<string, Guid> refToId)
    {
        string trimmed = raw.Trim();
        if (refToId.TryGetValue(trimmed, out Guid mapped))
            return mapped;
        if (Guid.TryParse(trimmed, out Guid parsed) && parsed != Guid.Empty)
            return parsed;
        throw new ProjectException("node_missing", $"无法解析节点引用：{trimmed}。");
    }

    private static (double Width, double Height) DefaultSizeForKind(string kind) => kind switch
    {
        "multiview" => (480, 372),
        "manifest" => (336, 252),
        "stage" => (248, 186),
        "gate" => (256, 214),
        "keyframe-pair" => (300, 210),
        "generator" => (316, 252),
        "text" => (256, 156),
        "group" => (420, 280),
        _ => (224, 164),
    };

    private static GeneratorSettings ParseGenerator(JsonElement parent, GeneratorSettings? existing)
    {
        if (!parent.TryGetProperty("generator", out JsonElement g) || g.ValueKind != JsonValueKind.Object)
            return existing ?? new GeneratorSettings("image", "local-simulation", null, 1, "success", null, null);

        string category = TryString(g, "category") ?? existing?.Category ?? "image";
        string channel = TryString(g, "channel") ?? existing?.Channel ?? "local-simulation";
        Guid? providerId = g.TryGetProperty("providerId", out _) ? TryGuid(g, "providerId") : existing?.ProviderId;
        string? model = g.TryGetProperty("model", out _) ? TryString(g, "model") : existing?.Model;
        int count = TryInt(g, "count") ?? existing?.Count ?? 1;
        string? parameters = g.TryGetProperty("parameters", out _)
            ? (TryString(g, "parameters") is { } rp ? AgentProcessLauncher.RedactSecrets(rp) : null)
            : existing?.Parameters;
        string scenario = g.TryGetProperty("scenario", out _) ? (TryString(g, "scenario") ?? "success") : (existing?.Scenario ?? "success");
        return new GeneratorSettings(category, channel, model, Math.Clamp(count, 1, 8), scenario, providerId, parameters);
    }

    private static McpToolCallResponse McpSuccess(object value, AgentCanvasMutationSummary? change = null) =>
        new(Ok: true, Result: JsonSerializer.SerializeToElement(value, Json), CanvasChange: change);

    private static McpToolCallResponse McpFailure(string code, string message) =>
        new(Ok: false, ErrorCode: code, ErrorMessage: message);

    private static string SelectionKey(string manifestPath, Guid canvasId) => $"{manifestPath}|{canvasId:N}";

    private static string? TryString(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static Guid? TryGuid(JsonElement obj, string prop) =>
        TryString(obj, prop) is { } s && Guid.TryParse(s, out Guid g) && g != Guid.Empty ? g : null;

    private static int? TryInt(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)
            ? v
            : null;

    private static double? TryDouble(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v)
            ? v
            : null;

    private static bool? TryBool(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : null;

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();
}
