using System.Collections.Concurrent;
using System.Text.Json;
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
                "apeiform_list_stages_and_gates" => await HandleListStagesAndGatesAsync(grant, session, turnId, callId, args, ct).ConfigureAwait(false),
                "apeiform_manifest_list" => await HandleManifestListAsync(grant, session, turnId, callId, args, ct).ConfigureAwait(false),
                "apeiform_manifest_get" => await HandleManifestGetAsync(grant, session, turnId, callId, args, ct).ConfigureAwait(false),
                "apeiform_list_tasks" => await HandleListTasksAsync(grant, session, turnId, callId, args, ct).ConfigureAwait(false),
                "apeiform_create_nodes" => await HandleCreateNodesAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_update_node" => await HandleUpdateNodeAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_delete_nodes" => await HandleDeleteNodesAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_connect_edges" => await HandleConnectEdgesAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_disconnect_edges" => await HandleDisconnectEdgesAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_instantiate_workflow_template" => await HandleInstantiateTemplateAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_manifest_write_item" => await HandleManifestWriteItemAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
                "apeiform_blender_status" => await HandleBlenderStatusAsync(ct).ConfigureAwait(false),
                "apeiform_blender_inspect_blend" => await HandleBlenderInspectAsync(grant, args, ct).ConfigureAwait(false),
                "apeiform_blender_list_tasks" => await HandleBlenderListTasksAsync(grant, session, args, ct).ConfigureAwait(false),
                "apeiform_blender_model_item" => await HandleBlenderModelItemAsync(grant, session, mode, turnId, callId, redactedArgs, args, onProjectEvent, ct).ConfigureAwait(false),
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
            ManifestSummary[] manifests = store.ListManifestsForCanvas(target.CanvasId);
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
                manifests = manifests.Select(m => new
                {
                    manifestId = m.ManifestId,
                    name = m.Name,
                    totalItems = m.TotalItems,
                    pendingApprovalCount = m.PendingApprovalCount,
                    categoryCounts = m.CategoryCounts,
                }).ToArray(),
            };
        }, ct).ConfigureAwait(false);

        return McpSuccess(payload);
    }

    private async Task<McpToolCallResponse> HandleListNodesAsync(
        McpSessionGrant grant, AgentSession session, Guid turnId, string callId, JsonElement args, CancellationToken ct)
    {
        string? filterKind = TryString(args, "kind");
        string? filterTag = TryString(args, "stageTag");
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
            if (!string.IsNullOrWhiteSpace(filterTag))
                query = query.Where(n => string.Equals(n.StageTag, filterTag, StringComparison.OrdinalIgnoreCase));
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
                stageTag = n.StageTag,
                selected = selectedSet.Contains(n.Id),
                owner = agentOwned.Contains(n.Id) ? "agent" : "user",
                textRole = n.TextRole,
                textPreview = n.Text is { Length: > 160 } ? n.Text[..160] + "…" : n.Text,
                generator = n.Generator is null ? null : new { n.Generator.Category, n.Generator.Channel, n.Generator.Model, n.Generator.Count },
                stage = n.Stage,
                gate = n.Gate,
                manifest = n.Manifest,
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

    private async Task<McpToolCallResponse> HandleListStagesAndGatesAsync(
        McpSessionGrant grant, AgentSession session, Guid turnId, string callId, JsonElement args, CancellationToken ct)
    {
        object payload = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            CanvasNode[] nodes = canvas.Graph?.Nodes ?? [];
            var stages = nodes.Where(n => n.Kind == "stage").Select(n => new
            {
                nodeId = n.Id,
                title = n.Title,
                stageType = n.Stage?.StageType,
                status = n.Stage?.Status,
                manifestId = n.Stage?.ManifestId,
                notes = n.Stage?.Notes,
                templateInstanceId = n.Stage?.TemplateInstanceId,
            }).ToArray();
            var gates = nodes.Where(n => n.Kind == "gate").Select(n => new
            {
                nodeId = n.Id,
                title = n.Title,
                gateCode = n.Gate?.GateCode,
                status = n.Gate?.Status,
                manifestId = n.Gate?.ManifestId,
                notes = n.Gate?.Notes,
                lastDecidedAt = n.Gate?.LastDecidedAt,
                lastDecidedBy = n.Gate?.LastDecidedBy,
                templateInstanceId = n.Gate?.TemplateInstanceId,
            }).ToArray();
            ManifestAuditEntry[] gateAudits = store.ListManifestAudit(limit: 30)
                .Where(a => a.GateNodeId is not null)
                .ToArray();
            return new
            {
                canvasId = canvas.CanvasId,
                revision = canvas.Revision,
                stages,
                gates,
                recentGateAudit = gateAudits,
            };
        }, ct).ConfigureAwait(false);

        return McpSuccess(payload);
    }

    private async Task<McpToolCallResponse> HandleManifestListAsync(
        McpSessionGrant grant, AgentSession session, Guid turnId, string callId, JsonElement args, CancellationToken ct)
    {
        (ManifestSummary[] list, Guid canvasId) = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            return (store.ListManifestsForCanvas(canvas.CanvasId), canvas.CanvasId);
        }, ct).ConfigureAwait(false);
        return McpSuccess(new { canvasId, manifests = list });
    }

    private async Task<McpToolCallResponse> HandleManifestGetAsync(
        McpSessionGrant grant, AgentSession session, Guid turnId, string callId, JsonElement args, CancellationToken ct)
    {
        Guid manifestId = Guid.Parse(args.GetProperty("manifestId").GetString()!);
        ManifestDocument doc = await _agents.WithProjectDirectAsync(
            grant.ManifestPath,
            store =>
            {
                ProjectSnapshot snap = store.GetSnapshot();
                CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
                // Fail closed: a manifest owned by another canvas (or without any canvas owner) is indistinguishable from "missing".
                return store.GetManifestForCanvas(manifestId, canvas.CanvasId)
                    ?? throw new ProjectException("manifest_missing", "指定的资产清单不存在。");
            },
            ct).ConfigureAwait(false);
        return McpSuccess(doc);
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
            var manifestsToCreate = new List<AgentManifestCreateSpec>();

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
                string? stageTag = TryString(item, "stageTag");
                GeneratorSettings? gen = kind == "generator" ? ParseGenerator(item, existing: null) : null;
                MultiViewData? mv = kind == "multiview"
                    ? new MultiViewData("mode1", MultiViewCatalog.Mode1Views.Select(v => new MultiViewSlot(v)).ToArray())
                    : null;
                KeyframesData? kf = kind == "keyframe-pair" ? new KeyframesData(null, null) : null;

                ManifestNodeData? manifestData = null;
                if (kind == "manifest")
                {
                    Guid? mid = item.TryGetProperty("manifest", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.Object
                        ? TryGuid(mEl, "manifestId")
                        : null;
                    if (mid is null)
                    {
                        string mName = (item.TryGetProperty("manifest", out JsonElement mEl2) && mEl2.ValueKind == JsonValueKind.Object ? TryString(mEl2, "manifestName") : null)
                            ?? title ?? "资产清单";
                        double grid = (item.TryGetProperty("manifest", out JsonElement mEl3) && mEl3.ValueKind == JsonValueKind.Object ? TryDouble(mEl3, "gridUnitMeters") : null) ?? 0.25;
                        Guid newMid = Guid.NewGuid();
                        manifestsToCreate.Add(new AgentManifestCreateSpec(newMid, mName, canvas.CanvasId, grid, "blender", null));
                        mid = newMid;
                        title ??= mName;
                    }
                    manifestData = new ManifestNodeData(mid.Value);
                }

                WorkflowStageData? stageData = null;
                if (kind == "stage")
                {
                    if (item.TryGetProperty("stage", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.Object)
                    {
                        stageData = new WorkflowStageData(
                            StageType: TryString(sEl, "stageType") ?? "reference",
                            Status: TryString(sEl, "status") ?? "pending",
                            ManifestId: TryGuid(sEl, "manifestId"),
                            Notes: TryString(sEl, "notes") is { } rawStNotes ? AgentProcessLauncher.RedactSecrets(rawStNotes) : null);
                    }
                    else
                    {
                        stageData = new WorkflowStageData("reference", "pending");
                    }
                    stageTag ??= stageData.StageType;
                }

                ConfirmationGateData? gateData = null;
                if (kind == "gate")
                {
                    string gateCode = "G4";
                    Guid? gMid = null;
                    string? gNotes = null;
                    if (item.TryGetProperty("gate", out JsonElement gEl) && gEl.ValueKind == JsonValueKind.Object)
                    {
                        gateCode = TryString(gEl, "gateCode") ?? "G4";
                        gMid = TryGuid(gEl, "manifestId");
                        gNotes = TryString(gEl, "notes") is { } rawGNotes ? AgentProcessLauncher.RedactSecrets(rawGNotes) : null;
                    }
                    // Strictly pending with zero decision metadata.
                    gateData = new ConfirmationGateData(gateCode, "pending", gMid, gNotes, null, null, null);
                    stageTag ??= $"gate-{gateCode.ToLowerInvariant()}";
                }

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
                    Keyframes: kf,
                    StageTag: stageTag,
                    Manifest: manifestData,
                    Stage: stageData,
                    Gate: gateData);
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
                opDetailsJson: JsonSerializer.Serialize(new { addedNodeIds = addedIds, addedEdges }, Json),
                manifestItemsDelta: 0, manifestsToCreate: [.. manifestsToCreate]);

            var mutation = new AgentCanvasMutationSummary(
                canvas.CanvasId, turnId, addedIds, [], [], addedEdges, 0, 0, summary, updatedCanvas.Revision);
            object resObj = new
            {
                canvasId = updatedCanvas.CanvasId,
                revision = updatedCanvas.Revision,
                createdNodes = createdNodes.Select(n => new { nodeId = n.Id, kind = n.Kind, title = n.Title, x = n.X, y = n.Y, manifestId = n.Manifest?.ManifestId }).ToArray(),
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
            string? nextStageTag = args.TryGetProperty("stageTag", out _) ? TryString(args, "stageTag") : cur.StageTag;

            GeneratorSettings? nextGen = cur.Kind == "generator" && args.TryGetProperty("generator", out JsonElement genEl) && genEl.ValueKind == JsonValueKind.Object
                ? ParseGenerator(args, cur.Generator)
                : cur.Generator;

            WorkflowStageData? nextStage = cur.Stage;
            if (cur.Kind == "stage" && args.TryGetProperty("stage", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.Object)
            {
                WorkflowStageData baseStage = cur.Stage ?? new WorkflowStageData("reference", "pending");
                nextStage = baseStage with
                {
                    StageType = TryString(stEl, "stageType") ?? baseStage.StageType,
                    Status = TryString(stEl, "status") ?? baseStage.Status,
                    ManifestId = stEl.TryGetProperty("manifestId", out JsonElement smEl)
                        ? (smEl.ValueKind == JsonValueKind.Null ? null : TryGuid(stEl, "manifestId"))
                        : baseStage.ManifestId,
                    Notes = stEl.TryGetProperty("notes", out _) ? TryString(stEl, "notes") : baseStage.Notes,
                };
            }

            ConfirmationGateData? nextGate = cur.Gate;
            if (cur.Kind == "gate" && args.TryGetProperty("gate", out JsonElement gtEl) && gtEl.ValueKind == JsonValueKind.Object)
            {
                ConfirmationGateData baseGate = cur.Gate ?? new ConfirmationGateData("G4", "pending");
                // Status, LastDecidedAt, LastDecidedBy remain strictly immutable for Agent writes!
                nextGate = baseGate with
                {
                    GateCode = TryString(gtEl, "gateCode") ?? baseGate.GateCode,
                    ManifestId = gtEl.TryGetProperty("manifestId", out JsonElement gmEl)
                        ? (gmEl.ValueKind == JsonValueKind.Null ? null : TryGuid(gtEl, "manifestId"))
                        : baseGate.ManifestId,
                    Notes = gtEl.TryGetProperty("notes", out _) ? TryString(gtEl, "notes") : baseGate.Notes,
                };
            }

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
                StageTag = nextStageTag,
                Generator = nextGen,
                Stage = nextStage,
                Gate = nextGate,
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

    private async Task<McpToolCallResponse> HandleInstantiateTemplateAsync(
        McpSessionGrant grant, AgentSession session, string mode, Guid turnId, string callId,
        string redactedArgs, JsonElement args, Action<string, string, Guid?>? onProjectEvent, CancellationToken ct)
    {
        string preset = TryString(args, "preset") ?? "modular_full";
        string label = preset == "modular_mini" ? "实例化精简模块化流程模板（参考图→概念图→Manifest→确认门）" : "实例化完整模块化建模流程模板（7阶段+确认门+Manifest）";

        await VerifyBoundCanvasUpFrontAsync(grant, session, args, ct).ConfigureAwait(false);

        (bool allowed, string decision, string? denyCode, string? denyMsg) = await AuthorizeMutationAsync(
            grant, mode, turnId, callId, "apeiform_instantiate_workflow_template", "L1", label, redactedArgs, args, ct).ConfigureAwait(false);
        if (!allowed)
            return McpFailure(denyCode!, denyMsg!);

        (object payload, AgentCanvasMutationSummary change, Guid canvasId) = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            CanvasGraph graph = canvas.Graph ?? new CanvasGraph(new CanvasViewport(0, 0, 1), [], []);
            CanvasNode[] existingNodes = graph.Nodes;

            Guid templateInstanceId = Guid.NewGuid();
            Guid groupId = Guid.NewGuid();
            int existingInstances = existingNodes
                .Select(n => n.Stage?.TemplateInstanceId ?? n.Gate?.TemplateInstanceId)
                .Where(id => id.HasValue)
                .Distinct()
                .Count();
            int instanceNum = existingInstances + 1;

            string manifestName = TryString(args, "manifestName") ?? $"模块化资产清单 #{instanceNum}";
            double gridUnit = TryDouble(args, "gridUnitMeters") ?? 0.25;
            Guid? providedManifestId = TryGuid(args, "manifestId");
            Guid manifestId;
            var manifestsToCreate = new List<AgentManifestCreateSpec>();
            if (providedManifestId is Guid existingMid)
            {
                ManifestDocument? existingMan = store.GetManifestForCanvas(existingMid, canvas.CanvasId);
                if (existingMan is null)
                {
                    // Fail closed: never attach a template to a manifest owned by another canvas (or by no canvas).
                    if (store.GetManifest(existingMid) is not null)
                        throw new ProjectException("mcp_canvas_mismatch", "指定的 Manifest 不属于当前授权画布，跨画布清单引用已拒绝。");
                    throw new ProjectException("manifest_missing", "指定的 Manifest 不存在。");
                }
                manifestId = existingMan.ManifestId;
                manifestName = existingMan.Name;
            }
            else
            {
                manifestId = Guid.NewGuid();
                manifestsToCreate.Add(new AgentManifestCreateSpec(manifestId, manifestName, canvas.CanvasId, gridUnit, "blender", null));
            }

            double baseX = existingNodes.Length > 0 ? Math.Max(60, Math.Round(existingNodes.Min(n => n.X))) : 80;
            double baseY = existingNodes.Length > 0 ? Math.Round(existingNodes.Max(n => n.Y + n.Height) + 110) : 96;
            string prefix = TryString(args, "titlePrefix") is { Length: > 0 } p ? p + " · " : string.Empty;

            var contentNodes = new List<CanvasNode>();
            var newEdges = new List<CanvasEdge>();

            const double stageW = 236, stageH = 180, gateW = 236, gateH = 204, manifestW = 320, manifestH = 248, gapX = 44, rowGapY = 86;
            double row1Y = baseY + 52;
            double step1 = stageW + gapX;
            double XAt(int col, double extra = 0) => Math.Round(baseX + 28 + col * step1 + extra);

            CanvasNode Stage(Guid id, double x, double y, string stType, string title, string notes) => new(
                id, "stage", x, y, stageW, stageH, Title: prefix + title, GroupId: groupId, StageTag: stType,
                Stage: new WorkflowStageData(stType, stType == "reference" ? "in_progress" : "pending", manifestId, notes, templateInstanceId));

            CanvasNode Gate(Guid id, double x, double y, string gateCode, string title) => new(
                id, "gate", x, y, gateW, gateH, Title: prefix + title, GroupId: groupId, StageTag: $"gate-{gateCode.ToLowerInvariant()}",
                Gate: new ConfirmationGateData(gateCode, "pending", manifestId, string.Empty, null, null, templateInstanceId));

            Guid manifestNodeId = Guid.NewGuid();
            if (preset == "modular_mini")
            {
                Guid idRef = Guid.NewGuid();
                Guid idConcept = Guid.NewGuid();
                Guid idG4 = Guid.NewGuid();
                contentNodes.Add(Stage(idRef, XAt(0), row1Y, "reference", "参考图阶段", "收集风格、比例与结构参考图"));
                contentNodes.Add(Stage(idConcept, XAt(1), row1Y, "concept", "概念图阶段", "确立主视觉与体块定稿"));
                contentNodes.Add(new CanvasNode(manifestNodeId, "manifest", XAt(2), row1Y, manifestW, manifestH,
                    Title: manifestName, GroupId: groupId, StageTag: "manifest", Manifest: new ManifestNodeData(manifestId)));
                contentNodes.Add(Gate(idG4, XAt(3, manifestW - stageW), row1Y, "G4", "G4 清单审批门"));
                newEdges.Add(new CanvasEdge(idRef, idConcept, "workflow"));
                newEdges.Add(new CanvasEdge(idConcept, manifestNodeId, "workflow"));
                newEdges.Add(new CanvasEdge(manifestNodeId, idG4, "gate"));
            }
            else
            {
                double row2Y = row1Y + Math.Max(stageH, gateH) + rowGapY;
                double mShift = manifestW - stageW;
                Guid idRef = Guid.NewGuid(), idG1 = Guid.NewGuid(), idConcept = Guid.NewGuid(), idG2 = Guid.NewGuid(),
                     idOrtho = Guid.NewGuid(), idG3 = Guid.NewGuid(), idSplit = Guid.NewGuid(),
                     idG4 = Guid.NewGuid(), idProd = Guid.NewGuid(), idG6 = Guid.NewGuid(),
                     idMat = Guid.NewGuid(), idAsm = Guid.NewGuid(), idG7 = Guid.NewGuid();

                contentNodes.AddRange([
                    Stage(idRef, XAt(0), row1Y, "reference", "参考图阶段", "整理风格与比例参考图"),
                    Gate(idG1, XAt(1), row1Y, "G1", "G1 参考锚定确认门"),
                    Stage(idConcept, XAt(2), row1Y, "concept", "概念图阶段", "生成并定稿主视觉概念图"),
                    Gate(idG2, XAt(3), row1Y, "G2", "G2 概念定稿确认门"),
                    Stage(idOrtho, XAt(4), row1Y, "orthographic", "三视图阶段", "正/侧/背/顶正交参考"),
                    Gate(idG3, XAt(5), row1Y, "G3", "G3 三视图审核门"),
                    Stage(idSplit, XAt(6), row1Y, "modular_split", "模块拆分阶段", "拆分 A/B/M 模块结构与模数"),
                    new CanvasNode(manifestNodeId, "manifest", XAt(0), row2Y, manifestW, manifestH,
                        Title: manifestName, GroupId: groupId, StageTag: "manifest", Manifest: new ManifestNodeData(manifestId)),
                    Gate(idG4, XAt(1, mShift), row2Y, "G4", "G4 资产清单审批门"),
                    Stage(idProd, XAt(2, mShift), row2Y, "asset_production", "资产生产阶段", "定制建模与图生 3D Prop"),
                    Gate(idG6, XAt(3, mShift), row2Y, "G6", "G6 单模块质检门"),
                    Stage(idMat, XAt(4, mShift), row2Y, "material", "材质与贴图阶段", "Tileable / Trim / Unique PBR"),
                    Stage(idAsm, XAt(5, mShift), row2Y, "assembly_preview", "拼装预览阶段", "验证模数对齐与整体结构"),
                    Gate(idG7, XAt(6, mShift), row2Y, "G7", "G7 拼装确认门"),
                ]);
                newEdges.AddRange([
                    new CanvasEdge(idRef, idG1, "gate"),
                    new CanvasEdge(idG1, idConcept, "workflow"),
                    new CanvasEdge(idConcept, idG2, "gate"),
                    new CanvasEdge(idG2, idOrtho, "workflow"),
                    new CanvasEdge(idOrtho, idG3, "gate"),
                    new CanvasEdge(idG3, idSplit, "workflow"),
                    new CanvasEdge(idSplit, manifestNodeId, "workflow"),
                    new CanvasEdge(manifestNodeId, idG4, "gate"),
                    new CanvasEdge(idG4, idProd, "workflow"),
                    new CanvasEdge(idProd, idG6, "gate"),
                    new CanvasEdge(idG6, idMat, "workflow"),
                    new CanvasEdge(idMat, idAsm, "workflow"),
                    new CanvasEdge(idAsm, idG7, "gate"),
                ]);
            }

            double minX = contentNodes.Min(n => n.X);
            double minY = contentNodes.Min(n => n.Y);
            double maxR = contentNodes.Max(n => n.X + n.Width);
            double maxB = contentNodes.Max(n => n.Y + n.Height);
            var groupNode = new CanvasNode(
                groupId, "group", minX - 28, minY - 56, (maxR - minX) + 56, (maxB - minY) + 84,
                Title: $"{prefix}模块化生产流程 #{instanceNum}", Collapsed: false);

            var addedNodes = new List<CanvasNode>(contentNodes.Count + 1) { groupNode };
            addedNodes.AddRange(contentNodes);

            CanvasGraph nextGraph = graph with
            {
                Nodes = [.. existingNodes, .. addedNodes],
                Edges = [.. (graph.Edges ?? []), .. newEdges],
            };
            Guid[] addedIds = addedNodes.Select(n => n.Id).ToArray();
            string summary = $"实例化流程模板（{preset}）：新增 {addedNodes.Count} 个节点、{newEdges.Count} 条连线";
            (CanvasSnapshot updatedCanvas, _) = store.SaveAgentCanvasMutation(
                grant.SessionId, turnId, canvas.CanvasId, canvas.Revision, canvas.Name, canvas.AssetIds, nextGraph,
                addedNodeIds: addedIds, modifiedNodeIds: [], deletedNodeIds: [],
                addedEdgesDelta: newEdges.Count, removedEdgesDelta: 0,
                opToolName: "apeiform_instantiate_workflow_template", opRiskLevel: "L1", opDecision: decision, opSummary: summary,
                opDetailsJson: JsonSerializer.Serialize(new { preset, manifestId, addedNodeIds = addedIds, addedEdges = newEdges.Count }, Json),
                manifestItemsDelta: 0, manifestsToCreate: [.. manifestsToCreate]);

            var mutation = new AgentCanvasMutationSummary(
                canvas.CanvasId, turnId, addedIds, [], [], newEdges.Count, 0, 0, summary, updatedCanvas.Revision);
            object resObj = new
            {
                canvasId = updatedCanvas.CanvasId,
                revision = updatedCanvas.Revision,
                preset,
                templateInstanceId,
                groupId,
                manifestId,
                manifestNodeId,
                createdNodeCount = addedNodes.Count,
                addedEdges = newEdges.Count,
                nodes = addedNodes.Select(n => new { nodeId = n.Id, kind = n.Kind, title = n.Title }).ToArray(),
                summary,
            };
            return (resObj, mutation, updatedCanvas.CanvasId);
        }, ct).ConfigureAwait(false);

        EmitToolResult(grant, turnId, callId, "apeiform_instantiate_workflow_template", "completed", redactedArgs, JsonSerializer.Serialize(payload, Json), change);
        onProjectEvent?.Invoke("canvas.saved", grant.ManifestPath, canvasId);
        onProjectEvent?.Invoke("manifest.updated", grant.ManifestPath, canvasId);
        return McpSuccess(payload, change);
    }

    private async Task<McpToolCallResponse> HandleManifestWriteItemAsync(
        McpSessionGrant grant, AgentSession session, string mode, Guid turnId, string callId,
        string redactedArgs, JsonElement args, Action<string, string, Guid?>? onProjectEvent, CancellationToken ct)
    {
        string action = args.GetProperty("action").GetString()!;
        Guid manifestId = Guid.Parse(args.GetProperty("manifestId").GetString()!);
        Guid? itemId = TryGuid(args, "itemId");
        long expectedRevision = args.TryGetProperty("expectedRevision", out JsonElement revEl) && revEl.TryGetInt64(out long r) ? r : 0;
        string? changeNote = TryString(args, "changeNote");
        ManifestItemInput itemInput = ParseManifestItemInput(args.GetProperty("item"));

        // Validate bound canvas and check whether updating an already-confirmed item (L2 — ALWAYS requires permission card).
        (bool touchesConfirmed, string? existingCode) = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            // Cross-canvas manifests (and manifests with no canvas owner) fail closed BEFORE any permission card is shown.
            store.RequireManifestOwnedByCanvas(manifestId, canvas.CanvasId);
            if (action == "update" && itemId is Guid eid)
            {
                ManifestItemDetail detail = store.GetManifestItemDetail(manifestId, eid);
                return (ManifestCatalog.IsConfirmedStatus(detail.Item.Status), detail.Item.Code);
            }
            return (false, (string?)null);
        }, ct).ConfigureAwait(false);

        string risk = touchesConfirmed ? "L2" : "L1";
        string label = touchesConfirmed
            ? $"修改已确认 Manifest 条目 {existingCode}（写入后将强制转为待确认）"
            : (action == "create" ? $"新增 Manifest 条目「{itemInput.Name}」({itemInput.Category})" : $"更新 Manifest 条目「{itemInput.Name}」");

        (bool allowed, string decision, string? denyCode, string? denyMsg) = await AuthorizeMutationAsync(
            grant, mode, turnId, callId, "apeiform_manifest_write_item", risk, label, redactedArgs, args, ct).ConfigureAwait(false);
        if (!allowed)
            return McpFailure(denyCode!, denyMsg!);

        (ManifestItem savedItem, Guid activeCanvasId) = await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
        {
            ProjectSnapshot snap = store.GetSnapshot();
            CanvasSnapshot canvas = ResolveBoundCanvas(snap, args, grant, session);
            // Single atomic transaction: re-checks confirmed status if decision == "auto", writes item + manifest audit +
            // captures pre-turn Manifest snapshot + updates turn snapshot + appends agent_canvas_op_log!
            ManifestItem result = store.SaveAgentManifestItemMutation(
                grant.SessionId,
                turnId,
                canvas.CanvasId,
                action,
                manifestId,
                itemId,
                expectedRevision,
                itemInput,
                changeNote,
                risk,
                decision,
                // Stale-approval guard: whenever the permission decision was issued on a NON-confirmed basis
                // (Auto-Safe auto L1, or an Ask card for an unconfirmed item), a target that became confirmed
                // between approval and commit must fail closed with mcp_approval_stale. Only a card that was
                // explicitly issued for a confirmed item (L2) may proceed.
                requireExplicitApprovalIfConfirmed: !touchesConfirmed);
            return (result, canvas.CanvasId);
        }, ct).ConfigureAwait(false);

        string summaryText = $"Manifest 条目 {savedItem.Code} {savedItem.Name}" + (savedItem.PendingApproval ? "（待人工确认）" : string.Empty);
        var mutation = new AgentCanvasMutationSummary(activeCanvasId, turnId, [], [], [], 0, 0, 1, summaryText);
        object payload = new
        {
            manifestId,
            item = savedItem,
            pendingApproval = savedItem.PendingApproval,
            summary = summaryText,
        };
        EmitToolResult(grant, turnId, callId, "apeiform_manifest_write_item", "completed", redactedArgs, JsonSerializer.Serialize(payload, Json), mutation);
        onProjectEvent?.Invoke("manifest.updated", grant.ManifestPath, activeCanvasId);
        return McpSuccess(payload, mutation);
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
        string redactedArgs, JsonElement args, Action<string, string, Guid?>? onProjectEvent, CancellationToken ct)
    {
        BlenderModelingService blender = RequireBlenderService();
        Guid manifestId = Guid.Parse(args.GetProperty("manifestId").GetString()!);
        Guid? stageNodeId = TryGuid(args, "stageNodeId");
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
            grant, mode, turnId, callId, "apeiform_blender_model_item", risk, label, redactedArgs, args, ct).ConfigureAwait(false);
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

        var mutation = new AgentCanvasMutationSummary(
            boundCanvasId, turnId, [], [], [], 0, 0, result.UpdatedManifestItem is not null ? 1 : 0, result.Summary);
        EmitToolResult(grant, turnId, callId, "apeiform_blender_model_item", "completed", redactedArgs, JsonSerializer.Serialize(result, Json), mutation);
        return McpSuccess(result, mutation);
    }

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
        CancellationToken ct)
    {
        if (permissionMode == AgentPermissionModes.Plan)
        {
            const string msg = "Plan 模式为只读规划模式，禁止写入画布或 Manifest。请仅输出方案，或由用户切换到 Ask / Auto-Safe 模式。";
            EmitToolResult(grant, turnId, callId, toolName, "denied", redactedArgs, JsonSerializer.Serialize(new { denied = true, reason = msg }, Json));
            await _agents.WithProjectDirectAsync(grant.ManifestPath, store =>
                store.AppendAgentCanvasOpLog(grant.SessionId, turnId, grant.CanvasId, toolName, riskLevel, "policy_deny", $"[Plan只读拦截] {title}", redactedArgs), ct).ConfigureAwait(false);
            return (false, "policy_deny", "mcp_plan_readonly", msg);
        }

        if (permissionMode == AgentPermissionModes.AutoSafe && riskLevel == "L1")
        {
            EmitToolStart(grant, turnId, callId, toolName, title, redactedArgs, "running");
            return (true, "auto", null, null);
        }

        // Ask mode (all mutations, strictly per-batch) & Auto-Safe L2: ALWAYS require explicit UI Permission Card.
        // No `allow_always` option is offered: Ask mode is strictly batch-by-batch, and L2 never allows session grants.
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

    private static ManifestItemInput ParseManifestItemInput(JsonElement el)
    {
        ManifestDimensions? dims = null;
        if (el.TryGetProperty("dimensions", out JsonElement d) && d.ValueKind == JsonValueKind.Object)
        {
            dims = new ManifestDimensions(
                d.GetProperty("length").GetDouble(),
                d.GetProperty("width").GetDouble(),
                d.GetProperty("height").GetDouble(),
                TryString(d, "unit") ?? "m");
        }

        ManifestPivot? pivot = null;
        if (el.TryGetProperty("pivot", out JsonElement p) && p.ValueKind == JsonValueKind.Object)
        {
            double[]? offset = p.TryGetProperty("offset", out JsonElement off) && off.ValueKind == JsonValueKind.Array
                ? off.EnumerateArray().Select(x => x.GetDouble()).ToArray()
                : null;
            pivot = new ManifestPivot(TryString(p, "convention") ?? "bottom_center", offset);
        }

        ManifestMaterialSlot[]? slots = null;
        if (el.TryGetProperty("materialSlots", out JsonElement ms) && ms.ValueKind == JsonValueKind.Array)
        {
            slots = ms.EnumerateArray().Select(s => new ManifestMaterialSlot(
                s.GetProperty("slotName").GetString()!,
                TryString(s, "mode") ?? "tileable",
                TryString(s, "linkedCode"),
                TryDouble(s, "uvScaleMeters"))).ToArray();
        }

        ManifestSourceInfo? src = null;
        if (el.TryGetProperty("source", out JsonElement sr) && sr.ValueKind == JsonValueKind.Object)
        {
            src = new ManifestSourceInfo(
                TryString(sr, "route") ?? "custom_modeling",
                TryString(sr, "originNote"),
                TryString(sr, "licenseType"),
                TryString(sr, "author"),
                TryString(sr, "licenseUrl"),
                TryString(sr, "sourceUrl"));
        }

        string[]? deps = el.TryGetProperty("dependsOnCodes", out JsonElement dp) && dp.ValueKind == JsonValueKind.Array
            ? dp.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
            : null;
        string[]? fileRefs = el.TryGetProperty("fileRefs", out JsonElement fr) && fr.ValueKind == JsonValueKind.Array
            ? fr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
            : null;

        return new ManifestItemInput(
            Code: TryString(el, "code"),
            Name: el.GetProperty("name").GetString()!,
            Category: el.GetProperty("category").GetString()!.Trim().ToUpperInvariant(),
            SubCategory: TryString(el, "subCategory"),
            Dimensions: dims,
            Pivot: pivot,
            MaterialSlots: slots,
            Source: src,
            Status: TryString(el, "status") ?? "planned",
            DependsOnCodes: deps,
            Transform: null,
            LinkedNodeIds: null,
            AssetId: TryGuid(el, "assetId"),
            FileRefs: fileRefs,
            Notes: TryString(el, "notes"));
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
