using System.Text.Json;
using Apeiform.Contracts;

namespace Apeiform.Backend.Mcp;

public sealed record McpToolDefinition(
    string Name,
    string Description,
    string DefaultRiskLevel,
    JsonElement InputSchema);

public sealed record McpValidationResult(bool Valid, string? ErrorCode = null, string? ErrorMessage = null)
{
    public static McpValidationResult Ok { get; } = new(true);

    public static McpValidationResult Fail(string code, string message) => new(false, code, message);
}

/// <summary>
/// Authoritative catalog and strict JSON-schema validator for Apeiform's built-in stdio MCP tools.
/// Enforces `additionalProperties: false`, type/enum/range bounds, injection filtering, path-traversal
/// blocking, bulk-delete limits, and anti-gate-approval guards before any backend mutation runs.
/// </summary>
public static class McpToolCatalog
{
    public const int MaxCreateNodesPerCall = 24;
    public const int MaxConnectEdgesPerCall = 48;
    public const int MaxDisconnectEdgesPerCall = 20;
    public const int MaxDeleteNodesPerCall = 5;
    public const int MaxStringChars = 8000;
    public const int MaxTitleChars = 160;

    private static readonly string[] AllowedCreateNodeKinds =
        ["text", "asset", "generator", "group", "multiview", "keyframe-pair", "manifest", "stage", "gate"];

    private static readonly string[] AllowedEdgeKinds =
        ["workflow", "gate", "reference", "text", "generator"];

    private static readonly string[] AllowedTextRoles =
        ["normal", "positive", "negative"];

    private static readonly string[] AllowedGeneratorCategories =
        ["image", "model", "video"];

    private static readonly string[] AllowedTemplatePresets =
        ["modular_full", "modular_mini"];

    private static readonly Lazy<McpToolDefinition[]> CatalogLazy = new(BuildCatalog);

    public static McpToolDefinition[] All => CatalogLazy.Value;

    public static McpToolDefinition? Find(string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? null
            : All.FirstOrDefault(t => string.Equals(t.Name, name.Trim(), StringComparison.Ordinal));

    public static McpValidationResult Validate(string? toolName, JsonElement arguments)
    {
        McpToolDefinition? def = Find(toolName);
        if (def is null)
            return McpValidationResult.Fail("mcp_unknown_tool", $"未知的 Apeiform MCP 工具：{toolName ?? "(empty)"}。");

        if (arguments.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined or JsonValueKind.Null))
            return McpValidationResult.Fail("mcp_invalid_schema", "工具参数必须是 JSON 对象。");

        JsonElement obj = arguments.ValueKind == JsonValueKind.Object
            ? arguments
            : EmptyObject;

        // Global defense: reject spoofed UI actor fields on any tool call.
        if (obj.TryGetProperty("source", out JsonElement topSource) &&
            topSource.ValueKind == JsonValueKind.String &&
            string.Equals(topSource.GetString()?.Trim(), "ui", StringComparison.OrdinalIgnoreCase))
        {
            return McpValidationResult.Fail("mcp_actor_spoof_forbidden", "MCP 工具调用严禁声明 source='ui' 冒充桌面 UI 操作。");
        }

        // Reject forbidden keys globally (prototype pollution / injection keys).
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (prop.Name is "__proto__" or "constructor" or "prototype" || prop.Name.Any(char.IsControl))
                return McpValidationResult.Fail("mcp_invalid_schema", $"参数包含非法字段名：{prop.Name}。");
        }

        return def.Name switch
        {
            "apeiform_get_canvas_overview" => ValidateKeys(obj, ["canvasId", "manifestPath"], ValidateCommonIds),
            "apeiform_list_nodes" => ValidateListNodes(obj),
            "apeiform_get_node_detail" => ValidateGetNodeDetail(obj),
            "apeiform_list_stages_and_gates" => ValidateKeys(obj, ["canvasId", "manifestPath"], ValidateCommonIds),
            "apeiform_manifest_list" => ValidateKeys(obj, ["manifestPath"], ValidateCommonIds),
            "apeiform_manifest_get" => ValidateManifestGet(obj),
            "apeiform_list_tasks" => ValidateListTasks(obj),
            "apeiform_create_nodes" => ValidateCreateNodes(obj),
            "apeiform_update_node" => ValidateUpdateNode(obj),
            "apeiform_delete_nodes" => ValidateDeleteNodes(obj),
            "apeiform_connect_edges" => ValidateConnectEdges(obj),
            "apeiform_disconnect_edges" => ValidateDisconnectEdges(obj),
            "apeiform_instantiate_workflow_template" => ValidateInstantiateTemplate(obj),
            "apeiform_manifest_write_item" => ValidateManifestWriteItem(obj),
            "apeiform_blender_status" => ValidateKeys(obj, ["manifestPath"], ValidateCommonIds),
            "apeiform_blender_inspect_blend" => ValidateBlenderInspect(obj),
            "apeiform_blender_list_tasks" => ValidateBlenderListTasks(obj),
            "apeiform_blender_model_item" => ValidateBlenderModelItem(obj),
            "apeiform_blender_execute_python" => ValidateBlenderExecutePython(obj),
            _ => McpValidationResult.Fail("mcp_unknown_tool", $"未支持的工具：{def.Name}。"),
        };
    }

    public static bool IsSafeRelativeFileRef(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        string raw = path.Trim();
        if (raw.Length > 260 || raw.Any(char.IsControl))
            return false;
        if (raw.StartsWith('/') || raw.StartsWith('\\') || raw.Contains(':') || raw.StartsWith("\\\\", StringComparison.Ordinal))
            return false;
        string[] segments = raw.Split(['/', '\\'], StringSplitOptions.None);
        if (segments.Length == 0)
            return false;
        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (seg.Length == 0 || seg is "." or ".." || seg.EndsWith('.') || seg.EndsWith(' '))
                return false;
            if (i == 0 && (seg.Equals(".apeiform", StringComparison.OrdinalIgnoreCase) || seg.Equals("outputs", StringComparison.OrdinalIgnoreCase)))
                return false;
        }
        return true;
    }

    private static McpValidationResult ValidateListNodes(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, ["canvasId", "manifestPath", "kind", "stageTag", "selectedOnly", "limit"], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (TryProp(obj, "kind", out JsonElement kindEl))
        {
            if (kindEl.ValueKind != JsonValueKind.String || !AllowedCreateNodeKinds.Append("task-output").Append("director").Contains(kindEl.GetString(), StringComparer.Ordinal))
                return McpValidationResult.Fail("mcp_invalid_schema", "kind 必须是合法的画布节点类型。");
        }
        if (TryProp(obj, "stageTag", out JsonElement tagEl) && (tagEl.ValueKind != JsonValueKind.String || !IsSafeShortText(tagEl.GetString(), 48)))
            return McpValidationResult.Fail("mcp_invalid_schema", "stageTag 长度或字符非法。");
        if (TryProp(obj, "selectedOnly", out JsonElement selEl) && selEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return McpValidationResult.Fail("mcp_invalid_schema", "selectedOnly 必须是布尔值。");
        if (TryProp(obj, "limit", out JsonElement limEl) && (!TryInt(limEl, out int lim) || lim is < 1 or > 500))
            return McpValidationResult.Fail("mcp_invalid_schema", "limit 必须是 1..500 的整数。");
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateGetNodeDetail(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, ["canvasId", "manifestPath", "nodeId"], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (!TryRequiredGuid(obj, "nodeId", out _))
            return McpValidationResult.Fail("mcp_invalid_schema", "nodeId 必须是有效的非空 GUID。");
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateManifestGet(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, ["manifestPath", "manifestId"], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (!TryRequiredGuid(obj, "manifestId", out _))
            return McpValidationResult.Fail("mcp_invalid_schema", "manifestId 必须是有效的非空 GUID。");
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateListTasks(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, ["canvasId", "manifestPath", "includeHistory"], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (TryProp(obj, "includeHistory", out JsonElement histEl) && histEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return McpValidationResult.Fail("mcp_invalid_schema", "includeHistory 必须是布尔值。");
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateCreateNodes(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, ["canvasId", "manifestPath", "nodes", "edges"], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (!TryProp(obj, "nodes", out JsonElement nodesEl) || nodesEl.ValueKind != JsonValueKind.Array)
            return McpValidationResult.Fail("mcp_invalid_schema", "nodes 必须是非空数组。");
        int count = nodesEl.GetArrayLength();
        if (count is < 1 or > MaxCreateNodesPerCall)
            return McpValidationResult.Fail("mcp_invalid_schema", $"nodes 数量必须在 1..{MaxCreateNodesPerCall} 之间。");

        var refKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int idx = 0;
        foreach (JsonElement node in nodesEl.EnumerateArray())
        {
            idx++;
            if (node.ValueKind != JsonValueKind.Object)
                return McpValidationResult.Fail("mcp_invalid_schema", $"nodes[{idx - 1}] 必须是对象。");
            McpValidationResult nKeys = ValidateKeys(node, [
                "refKey", "kind", "title", "text", "textRole", "x", "y", "width", "height",
                "groupId", "groupRefKey", "stageTag", "generator", "stage", "gate", "manifest", "assetId",
            ]);
            if (!nKeys.Valid) return nKeys;

            if (!TryProp(node, "kind", out JsonElement kindEl) || kindEl.ValueKind != JsonValueKind.String ||
                !AllowedCreateNodeKinds.Contains(kindEl.GetString(), StringComparer.Ordinal))
            {
                return McpValidationResult.Fail("mcp_invalid_schema", $"nodes[{idx - 1}].kind 无效，仅允许：{string.Join(", ", AllowedCreateNodeKinds)}。");
            }
            string kind = kindEl.GetString()!;

            if (TryProp(node, "refKey", out JsonElement refEl))
            {
                if (refEl.ValueKind != JsonValueKind.String || !IsSafeRefKey(refEl.GetString()))
                    return McpValidationResult.Fail("mcp_invalid_schema", $"nodes[{idx - 1}].refKey 仅允许 1..64 个字母数字/下划线/连字符。");
                if (!refKeys.Add(refEl.GetString()!))
                    return McpValidationResult.Fail("mcp_invalid_schema", $"nodes[{idx - 1}].refKey 重复：{refEl.GetString()}。");
            }

            McpValidationResult fieldCheck = ValidateNodeCommonFields(node, kind, isCreate: true);
            if (!fieldCheck.Valid) return fieldCheck;
        }

        if (TryProp(obj, "edges", out JsonElement edgesEl))
        {
            if (edgesEl.ValueKind != JsonValueKind.Array || edgesEl.GetArrayLength() > MaxConnectEdgesPerCall)
                return McpValidationResult.Fail("mcp_invalid_schema", $"edges 必须是长度不超过 {MaxConnectEdgesPerCall} 的数组。");
            foreach (JsonElement edge in edgesEl.EnumerateArray())
            {
                McpValidationResult eCheck = ValidateEdgeInput(edge, allowRefKeys: true);
                if (!eCheck.Valid) return eCheck;
            }
        }

        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateUpdateNode(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, [
            "canvasId", "manifestPath", "nodeId", "title", "text", "textRole",
            "x", "y", "width", "height", "groupId", "collapsed", "stageTag",
            "generator", "stage", "gate",
        ], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (!TryRequiredGuid(obj, "nodeId", out _))
            return McpValidationResult.Fail("mcp_invalid_schema", "nodeId 必须是有效的非空 GUID。");

        // Anti-gate-bypass guard: agent may only edit gate notes/manifestId, NEVER status / lastDecidedBy / lastDecidedAt.
        if (TryProp(obj, "gate", out JsonElement gateEl))
        {
            if (gateEl.ValueKind != JsonValueKind.Object)
                return McpValidationResult.Fail("mcp_invalid_schema", "gate 必须是对象。");
            if (gateEl.TryGetProperty("status", out JsonElement statusEl) && statusEl.ValueKind == JsonValueKind.String)
            {
                string s = statusEl.GetString()!.Trim();
                if (!string.Equals(s, "pending", StringComparison.OrdinalIgnoreCase))
                    return McpValidationResult.Fail("gate_approval_ui_only", "确认门批准/退回仅允许用户在 Apeiform 桌面 UI 中操作，Agent 严禁修改确认门审批状态。");
            }
            if (gateEl.TryGetProperty("lastDecidedBy", out _) || gateEl.TryGetProperty("lastDecidedAt", out _))
                return McpValidationResult.Fail("gate_approval_ui_only", "Agent 严禁伪造或修改确认门的审批人或审批时间。");
            McpValidationResult gKeys = ValidateKeys(gateEl, ["gateCode", "status", "manifestId", "notes"]);
            if (!gKeys.Valid) return gKeys;
            if (TryProp(gateEl, "gateCode", out JsonElement codeEl) &&
                (codeEl.ValueKind != JsonValueKind.String || !ManifestCatalog.GateCodes.Contains(codeEl.GetString(), StringComparer.Ordinal)))
                return McpValidationResult.Fail("mcp_invalid_schema", "gate.gateCode 必须是 G1..G8。");
            if (TryProp(gateEl, "manifestId", out JsonElement midEl) && !IsOptionalGuid(midEl))
                return McpValidationResult.Fail("mcp_invalid_schema", "gate.manifestId 必须是有效 GUID 或 null。");
            if (TryProp(gateEl, "notes", out JsonElement nEl) && !IsOptionalLongText(nEl, 2000))
                return McpValidationResult.Fail("mcp_invalid_schema", "gate.notes 格式或长度无效。");
        }

        return ValidateNodeCommonFields(obj, kind: null, isCreate: false);
    }

    private static McpValidationResult ValidateDeleteNodes(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, ["canvasId", "manifestPath", "nodeIds", "reason"], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (!TryProp(obj, "nodeIds", out JsonElement idsEl) || idsEl.ValueKind != JsonValueKind.Array)
            return McpValidationResult.Fail("mcp_invalid_schema", "nodeIds 必须是非空 GUID 数组。");
        int count = idsEl.GetArrayLength();
        if (count == 0)
            return McpValidationResult.Fail("mcp_invalid_schema", "nodeIds 不能为空。");
        if (count > MaxDeleteNodesPerCall)
            return McpValidationResult.Fail("bulk_delete_blocked", $"批量删除防护：单次最多删除 {MaxDeleteNodesPerCall} 个节点（本次请求 {count} 个），已拦截。");
        foreach (JsonElement item in idsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out Guid g) || g == Guid.Empty)
                return McpValidationResult.Fail("mcp_invalid_schema", "nodeIds 中的每一项必须是有效非空 GUID。");
        }
        if (TryProp(obj, "reason", out JsonElement rEl) && !IsOptionalLongText(rEl, 400))
            return McpValidationResult.Fail("mcp_invalid_schema", "reason 长度不能超过 400 字符。");
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateConnectEdges(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, ["canvasId", "manifestPath", "edges"], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (!TryProp(obj, "edges", out JsonElement edgesEl) || edgesEl.ValueKind != JsonValueKind.Array)
            return McpValidationResult.Fail("mcp_invalid_schema", "edges 必须是非空数组。");
        int count = edgesEl.GetArrayLength();
        if (count is < 1 or > MaxConnectEdgesPerCall)
            return McpValidationResult.Fail("mcp_invalid_schema", $"edges 数量必须在 1..{MaxConnectEdgesPerCall} 之间。");
        foreach (JsonElement edge in edgesEl.EnumerateArray())
        {
            McpValidationResult eCheck = ValidateEdgeInput(edge, allowRefKeys: false);
            if (!eCheck.Valid) return eCheck;
        }
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateDisconnectEdges(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, ["canvasId", "manifestPath", "edges"], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (!TryProp(obj, "edges", out JsonElement edgesEl) || edgesEl.ValueKind != JsonValueKind.Array)
            return McpValidationResult.Fail("mcp_invalid_schema", "edges 必须是非空数组。");
        int count = edgesEl.GetArrayLength();
        if (count is < 1 or > MaxDisconnectEdgesPerCall)
            return McpValidationResult.Fail("mcp_invalid_schema", $"单次最多断开 {MaxDisconnectEdgesPerCall} 条连线。");
        foreach (JsonElement edge in edgesEl.EnumerateArray())
        {
            McpValidationResult eCheck = ValidateEdgeInput(edge, allowRefKeys: false);
            if (!eCheck.Valid) return eCheck;
        }
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateInstantiateTemplate(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, [
            "canvasId", "manifestPath", "preset", "manifestName", "manifestId", "titlePrefix", "gridUnitMeters",
        ], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (TryProp(obj, "preset", out JsonElement pEl) &&
            (pEl.ValueKind != JsonValueKind.String || !AllowedTemplatePresets.Contains(pEl.GetString(), StringComparer.Ordinal)))
        {
            return McpValidationResult.Fail("mcp_invalid_schema", $"preset 仅支持：{string.Join(", ", AllowedTemplatePresets)}。");
        }
        if (TryProp(obj, "manifestName", out JsonElement nameEl) && (nameEl.ValueKind != JsonValueKind.String || !IsSafeShortText(nameEl.GetString(), MaxTitleChars)))
            return McpValidationResult.Fail("mcp_invalid_schema", "manifestName 格式或长度非法。");
        if (TryProp(obj, "titlePrefix", out JsonElement prefEl) && (prefEl.ValueKind != JsonValueKind.String || !IsSafeShortText(prefEl.GetString(), 80)))
            return McpValidationResult.Fail("mcp_invalid_schema", "titlePrefix 格式或长度非法。");
        if (TryProp(obj, "manifestId", out JsonElement midEl) && !IsOptionalGuid(midEl))
            return McpValidationResult.Fail("mcp_invalid_schema", "manifestId 必须是有效 GUID。");
        if (TryProp(obj, "gridUnitMeters", out JsonElement gridEl) &&
            (!TryDouble(gridEl, out double grid) || !double.IsFinite(grid) || grid is <= 0 or > 100))
        {
            return McpValidationResult.Fail("mcp_invalid_schema", "gridUnitMeters 必须是 (0, 100] 内的有限正数。");
        }
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateManifestWriteItem(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, [
            "manifestPath", "canvasId", "action", "manifestId", "itemId", "expectedRevision", "changeNote", "item",
        ], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;

        if (!TryProp(obj, "action", out JsonElement actEl) || actEl.ValueKind != JsonValueKind.String ||
            actEl.GetString() is not ("create" or "update"))
        {
            return McpValidationResult.Fail("mcp_invalid_schema", "action 必须为 'create' 或 'update'。");
        }
        if (!TryRequiredGuid(obj, "manifestId", out _))
            return McpValidationResult.Fail("mcp_invalid_schema", "manifestId 必须是有效的非空 GUID。");
        if (actEl.GetString() == "update")
        {
            if (!TryRequiredGuid(obj, "itemId", out _))
                return McpValidationResult.Fail("mcp_invalid_schema", "update 操作必须提供有效的 itemId。");
            if (!TryProp(obj, "expectedRevision", out JsonElement revEl) || !TryLong(revEl, out long rev) || rev < 0)
                return McpValidationResult.Fail("mcp_invalid_schema", "update 操作必须提供非负整数 expectedRevision。");
        }
        if (TryProp(obj, "changeNote", out JsonElement noteEl) && !IsOptionalLongText(noteEl, 800))
            return McpValidationResult.Fail("mcp_invalid_schema", "changeNote 长度不能超过 800 字符。");
        if (!TryProp(obj, "item", out JsonElement itemEl) || itemEl.ValueKind != JsonValueKind.Object)
            return McpValidationResult.Fail("mcp_invalid_schema", "必须提供 item 对象。");

        McpValidationResult itemKeys = ValidateKeys(itemEl, [
            "code", "name", "category", "subCategory", "dimensions", "pivot", "materialSlots",
            "source", "status", "dependsOnCodes", "transform", "linkedNodeIds", "assetId", "fileRefs", "notes",
        ]);
        if (!itemKeys.Valid) return itemKeys;

        if (!TryProp(itemEl, "name", out JsonElement nameEl) || nameEl.ValueKind != JsonValueKind.String || !IsSafeShortText(nameEl.GetString(), 160))
            return McpValidationResult.Fail("mcp_invalid_schema", "item.name 必填且长度 1..160 无控制字符。");
        if (!TryProp(itemEl, "category", out JsonElement catEl) || catEl.ValueKind != JsonValueKind.String ||
            !ManifestCatalog.Categories.Contains(catEl.GetString(), StringComparer.OrdinalIgnoreCase))
            return McpValidationResult.Fail("mcp_invalid_schema", "item.category 必须是 A、B 或 M。");
        if (TryProp(itemEl, "status", out JsonElement statusEl) &&
            (statusEl.ValueKind != JsonValueKind.String || !ManifestCatalog.ItemStatuses.Contains(statusEl.GetString(), StringComparer.OrdinalIgnoreCase)))
            return McpValidationResult.Fail("mcp_invalid_schema", "item.status 不是合法的清单条目状态。");

        if (TryProp(itemEl, "dimensions", out JsonElement dimEl) && dimEl.ValueKind != JsonValueKind.Null)
        {
            if (dimEl.ValueKind != JsonValueKind.Object)
                return McpValidationResult.Fail("mcp_invalid_schema", "item.dimensions 必须是对象。");
            McpValidationResult dKeys = ValidateKeys(dimEl, ["length", "width", "height", "unit"]);
            if (!dKeys.Valid) return dKeys;
            foreach (string axis in new[] { "length", "width", "height" })
            {
                if (!TryProp(dimEl, axis, out JsonElement v) || !TryDouble(v, out double d) || !double.IsFinite(d) || d is <= 0 or > 10000)
                    return McpValidationResult.Fail("mcp_invalid_schema", $"item.dimensions.{axis} 必须是 (0, 10000] 内的有限正数。");
            }
            if (TryProp(dimEl, "unit", out JsonElement uEl) &&
                (uEl.ValueKind != JsonValueKind.String || !ManifestCatalog.Units.Contains(uEl.GetString(), StringComparer.OrdinalIgnoreCase)))
                return McpValidationResult.Fail("mcp_invalid_schema", "item.dimensions.unit 必须是 m、cm 或 mm。");
        }

        if (TryProp(itemEl, "fileRefs", out JsonElement refsEl) && refsEl.ValueKind != JsonValueKind.Null)
        {
            if (refsEl.ValueKind != JsonValueKind.Array || refsEl.GetArrayLength() > 32)
                return McpValidationResult.Fail("mcp_invalid_schema", "item.fileRefs 必须是长度不超过 32 的相对路径数组。");
            foreach (JsonElement r in refsEl.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.String || !IsSafeRelativeFileRef(r.GetString()))
                    return McpValidationResult.Fail("mcp_path_traversal_blocked", $"检测到非法或越界文件路径引用：{r}（禁止绝对路径、.. 穿越、符号链接或 .apeiform/outputs 目录）。");
            }
        }

        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateBlenderInspect(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, ["manifestPath", "blendRelativePath", "useLiveBridge"], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        bool useLive = TryProp(obj, "useLiveBridge", out JsonElement ulEl) && ulEl.ValueKind == JsonValueKind.True;
        if (TryProp(obj, "useLiveBridge", out JsonElement ulCheck) && ulCheck.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return McpValidationResult.Fail("mcp_invalid_schema", "useLiveBridge 必须是布尔值。");
        if (TryProp(obj, "blendRelativePath", out JsonElement pEl) && pEl.ValueKind != JsonValueKind.Null)
        {
            if (pEl.ValueKind != JsonValueKind.String || !IsSafeRelativeFileRef(pEl.GetString()))
                return McpValidationResult.Fail("mcp_path_traversal_blocked", "blendRelativePath 必须是项目内合法相对路径（禁止 ..、绝对路径与 .apeiform/outputs 目录）。");
            if (!pEl.GetString()!.Trim().EndsWith(".blend", StringComparison.OrdinalIgnoreCase))
                return McpValidationResult.Fail("mcp_invalid_schema", "blendRelativePath 必须以 .blend 结尾。");
        }
        else if (!useLive)
        {
            return McpValidationResult.Fail("mcp_invalid_schema", "必须提供 blendRelativePath 或将 useLiveBridge 设为 true。");
        }
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateBlenderListTasks(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, ["canvasId", "manifestPath", "manifestId", "stageNodeId", "limit"], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (TryProp(obj, "manifestId", out JsonElement midEl) && !IsOptionalGuid(midEl))
            return McpValidationResult.Fail("mcp_invalid_schema", "manifestId 必须是有效 GUID 或 null。");
        if (TryProp(obj, "stageNodeId", out JsonElement sidEl) && !IsOptionalGuid(sidEl))
            return McpValidationResult.Fail("mcp_invalid_schema", "stageNodeId 必须是有效 GUID 或 null。");
        if (TryProp(obj, "limit", out JsonElement limEl) && (!TryInt(limEl, out int lim) || lim is < 1 or > 200))
            return McpValidationResult.Fail("mcp_invalid_schema", "limit 必须是 1..200 的整数。");
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateBlenderModelItem(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, [
            "canvasId", "manifestPath", "manifestId", "stageNodeId", "itemId", "itemCode",
            "templateType", "parameters", "exportFormat", "blendRelativePath", "exportRelativePath",
            "overwriteExisting", "renderPreview", "writeBackManifest",
        ], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (!TryRequiredGuid(obj, "manifestId", out _))
            return McpValidationResult.Fail("mcp_invalid_schema", "manifestId 必须是有效的非空 GUID。");
        if (TryProp(obj, "stageNodeId", out JsonElement sidEl) && !IsOptionalGuid(sidEl))
            return McpValidationResult.Fail("mcp_invalid_schema", "stageNodeId 必须是有效 GUID 或 null。");

        bool hasItemId = TryProp(obj, "itemId", out JsonElement iidEl) && iidEl.ValueKind != JsonValueKind.Null;
        bool hasItemCode = TryProp(obj, "itemCode", out JsonElement codeEl) && codeEl.ValueKind != JsonValueKind.Null;
        if (!hasItemId && !hasItemCode)
            return McpValidationResult.Fail("mcp_invalid_schema", "必须提供 itemId 或 itemCode 之一。");
        if (hasItemId && !IsOptionalGuid(iidEl))
            return McpValidationResult.Fail("mcp_invalid_schema", "itemId 必须是有效 GUID。");
        if (hasItemCode && (codeEl.ValueKind != JsonValueKind.String || !IsSafeShortText(codeEl.GetString(), 16)))
            return McpValidationResult.Fail("mcp_invalid_schema", "itemCode 格式无效。");

        if (!TryProp(obj, "templateType", out JsonElement tplEl) || tplEl.ValueKind != JsonValueKind.String ||
            !BlenderModelingCatalog.IsValidTemplateType(tplEl.GetString()))
        {
            return McpValidationResult.Fail("mcp_invalid_schema", $"templateType 必须是：{string.Join(", ", BlenderModelingCatalog.TemplateTypes)}。");
        }

        if (TryProp(obj, "exportFormat", out JsonElement fmtEl) &&
            (fmtEl.ValueKind != JsonValueKind.String || !BlenderModelingCatalog.IsValidExportFormat(fmtEl.GetString())))
        {
            return McpValidationResult.Fail("mcp_invalid_schema", "exportFormat 必须是 glb 或 fbx。");
        }

        if (TryProp(obj, "blendRelativePath", out JsonElement bEl) && bEl.ValueKind != JsonValueKind.Null)
        {
            if (bEl.ValueKind != JsonValueKind.String || !IsSafeRelativeFileRef(bEl.GetString()))
                return McpValidationResult.Fail("mcp_path_traversal_blocked", "blendRelativePath 必须是项目内合法相对路径（禁止越界与受保护目录）。");
            if (!bEl.GetString()!.Trim().EndsWith(".blend", StringComparison.OrdinalIgnoreCase))
                return McpValidationResult.Fail("mcp_invalid_schema", "blendRelativePath 必须以 .blend 结尾。");
        }

        if (TryProp(obj, "exportRelativePath", out JsonElement eEl) && eEl.ValueKind != JsonValueKind.Null)
        {
            if (eEl.ValueKind != JsonValueKind.String || !IsSafeRelativeFileRef(eEl.GetString()))
                return McpValidationResult.Fail("mcp_path_traversal_blocked", "exportRelativePath 必须是项目内合法相对路径（禁止越界与受保护目录）。");
        }

        foreach (string bKey in new[] { "overwriteExisting", "renderPreview", "writeBackManifest" })
        {
            if (TryProp(obj, bKey, out JsonElement flag) && flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return McpValidationResult.Fail("mcp_invalid_schema", $"{bKey} 必须是布尔值。");
        }

        if (TryProp(obj, "parameters", out JsonElement pEl) && pEl.ValueKind != JsonValueKind.Null)
        {
            if (pEl.ValueKind != JsonValueKind.Object)
                return McpValidationResult.Fail("mcp_invalid_schema", "parameters 必须是对象。");
            McpValidationResult pKeys = ValidateKeys(pEl, [
                "archWidth", "archHeight", "archSegments", "bevelWidth", "baseboardHeight", "corniceHeight",
                "sides", "baseHeight", "capitalHeight", "fluted", "stepCount", "nosingDepth",
                "windowWidth", "windowHeight", "sillHeight", "frameThickness",
            ]);
            if (!pKeys.Valid) return pKeys;
            foreach (JsonProperty prop in pEl.EnumerateObject())
            {
                if (prop.Name == "fluted")
                {
                    if (prop.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
                        return McpValidationResult.Fail("mcp_invalid_schema", "parameters.fluted 必须是布尔值。");
                }
                else if (prop.Value.ValueKind != JsonValueKind.Null)
                {
                    if (!TryDouble(prop.Value, out double d) || !double.IsFinite(d))
                        return McpValidationResult.Fail("mcp_invalid_schema", $"parameters.{prop.Name} 必须是有限数值。");
                }
            }
        }

        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateBlenderExecutePython(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, [
            "canvasId", "manifestPath", "code", "blendRelativePath", "useLiveBridge", "saveBlendAfter", "reason",
        ], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (!TryProp(obj, "code", out JsonElement codeEl) || codeEl.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(codeEl.GetString()) || codeEl.GetString()!.Length > 32000)
        {
            return McpValidationResult.Fail("mcp_invalid_schema", "code 必须为 1..32000 字符的非空 Python 脚本。");
        }
        if (TryProp(obj, "blendRelativePath", out JsonElement bEl) && bEl.ValueKind != JsonValueKind.Null)
        {
            if (bEl.ValueKind != JsonValueKind.String || !IsSafeRelativeFileRef(bEl.GetString()))
                return McpValidationResult.Fail("mcp_path_traversal_blocked", "blendRelativePath 必须是项目内合法相对路径（禁止越界与受保护目录）。");
            if (!bEl.GetString()!.Trim().EndsWith(".blend", StringComparison.OrdinalIgnoreCase))
                return McpValidationResult.Fail("mcp_invalid_schema", "blendRelativePath 必须以 .blend 结尾。");
        }
        foreach (string bKey in new[] { "useLiveBridge", "saveBlendAfter" })
        {
            if (TryProp(obj, bKey, out JsonElement flag) && flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return McpValidationResult.Fail("mcp_invalid_schema", $"{bKey} 必须是布尔值。");
        }
        if (TryProp(obj, "reason", out JsonElement rEl) && !IsOptionalLongText(rEl, 400))
            return McpValidationResult.Fail("mcp_invalid_schema", "reason 长度不能超过 400 字符。");
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateNodeCommonFields(JsonElement obj, string? kind, bool isCreate)
    {
        if (TryProp(obj, "title", out JsonElement tEl) && tEl.ValueKind != JsonValueKind.Null &&
            (tEl.ValueKind != JsonValueKind.String || !IsSafeShortText(tEl.GetString(), MaxTitleChars, allowEmpty: true)))
            return McpValidationResult.Fail("mcp_invalid_schema", $"title 长度不能超过 {MaxTitleChars} 且不能含控制字符。");

        if (TryProp(obj, "text", out JsonElement txtEl) && !IsOptionalLongText(txtEl, MaxStringChars))
            return McpValidationResult.Fail("mcp_invalid_schema", $"text 长度不能超过 {MaxStringChars} 字符。");

        if (TryProp(obj, "textRole", out JsonElement roleEl) && roleEl.ValueKind != JsonValueKind.Null &&
            (roleEl.ValueKind != JsonValueKind.String || !AllowedTextRoles.Contains(roleEl.GetString(), StringComparer.Ordinal)))
            return McpValidationResult.Fail("mcp_invalid_schema", "textRole 必须是 normal、positive 或 negative。");

        foreach (string coord in new[] { "x", "y" })
        {
            if (TryProp(obj, coord, out JsonElement cEl) && cEl.ValueKind != JsonValueKind.Null &&
                (!TryDouble(cEl, out double v) || !double.IsFinite(v) || Math.Abs(v) > 100_000))
                return McpValidationResult.Fail("mcp_invalid_schema", $"{coord} 必须是 [-100000, 100000] 内的有限数值。");
        }

        foreach (string dim in new[] { "width", "height" })
        {
            if (TryProp(obj, dim, out JsonElement dEl) && dEl.ValueKind != JsonValueKind.Null &&
                (!TryDouble(dEl, out double v) || !double.IsFinite(v) || v is < 80 or > 4000))
                return McpValidationResult.Fail("mcp_invalid_schema", $"{dim} 必须是 [80, 4000] 内的有限数值。");
        }

        if (TryProp(obj, "groupId", out JsonElement gEl) && !IsOptionalGuid(gEl))
            return McpValidationResult.Fail("mcp_invalid_schema", "groupId 必须是有效 GUID 或 null。");
        if (TryProp(obj, "groupRefKey", out JsonElement grEl) && grEl.ValueKind != JsonValueKind.Null &&
            (grEl.ValueKind != JsonValueKind.String || !IsSafeRefKey(grEl.GetString())))
            return McpValidationResult.Fail("mcp_invalid_schema", "groupRefKey 格式非法。");
        if (TryProp(obj, "assetId", out JsonElement aEl) && !IsOptionalGuid(aEl))
            return McpValidationResult.Fail("mcp_invalid_schema", "assetId 必须是有效 GUID 或 null。");
        if (TryProp(obj, "collapsed", out JsonElement colEl) && colEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return McpValidationResult.Fail("mcp_invalid_schema", "collapsed 必须是布尔值。");
        if (TryProp(obj, "stageTag", out JsonElement stTagEl) && stTagEl.ValueKind != JsonValueKind.Null &&
            (stTagEl.ValueKind != JsonValueKind.String || !IsSafeShortText(stTagEl.GetString(), 48, allowEmpty: true)))
            return McpValidationResult.Fail("mcp_invalid_schema", "stageTag 长度不能超过 48 且不能含控制字符。");

        if (TryProp(obj, "generator", out JsonElement genEl) && genEl.ValueKind != JsonValueKind.Null)
        {
            if (genEl.ValueKind != JsonValueKind.Object)
                return McpValidationResult.Fail("mcp_invalid_schema", "generator 必须是对象。");
            McpValidationResult gKeys = ValidateKeys(genEl, ["category", "channel", "providerId", "model", "count", "parameters", "scenario"]);
            if (!gKeys.Valid) return gKeys;
            if (TryProp(genEl, "category", out JsonElement catEl) &&
                (catEl.ValueKind != JsonValueKind.String || !AllowedGeneratorCategories.Contains(catEl.GetString(), StringComparer.Ordinal)))
                return McpValidationResult.Fail("mcp_invalid_schema", "generator.category 必须是 image、model 或 video。");
            if (TryProp(genEl, "count", out JsonElement cntEl) && (!TryInt(cntEl, out int cnt) || cnt is < 1 or > 8))
                return McpValidationResult.Fail("mcp_invalid_schema", "generator.count 必须是 1..8 的整数。");
            if (TryProp(genEl, "parameters", out JsonElement parEl) && !IsOptionalLongText(parEl, 4000))
                return McpValidationResult.Fail("mcp_invalid_schema", "generator.parameters 长度超限。");
        }

        if (TryProp(obj, "stage", out JsonElement stageEl) && stageEl.ValueKind != JsonValueKind.Null)
        {
            if (stageEl.ValueKind != JsonValueKind.Object)
                return McpValidationResult.Fail("mcp_invalid_schema", "stage 必须是对象。");
            McpValidationResult sKeys = ValidateKeys(stageEl, ["stageType", "status", "manifestId", "notes"]);
            if (!sKeys.Valid) return sKeys;
            if (TryProp(stageEl, "stageType", out JsonElement stTypeEl) &&
                (stTypeEl.ValueKind != JsonValueKind.String || !ManifestCatalog.IsValidStageType(stTypeEl.GetString())))
                return McpValidationResult.Fail("mcp_invalid_schema", "stage.stageType 不是合法的生产阶段类型。");
            if (TryProp(stageEl, "status", out JsonElement stStatusEl) &&
                (stStatusEl.ValueKind != JsonValueKind.String || !ManifestCatalog.IsValidStageStatus(stStatusEl.GetString())))
                return McpValidationResult.Fail("mcp_invalid_schema", "stage.status 不是合法的阶段状态。");
            if (TryProp(stageEl, "manifestId", out JsonElement stMidEl) && !IsOptionalGuid(stMidEl))
                return McpValidationResult.Fail("mcp_invalid_schema", "stage.manifestId 必须是有效 GUID 或 null。");
            if (TryProp(stageEl, "notes", out JsonElement stNotesEl) && !IsOptionalLongText(stNotesEl, 2000))
                return McpValidationResult.Fail("mcp_invalid_schema", "stage.notes 长度不能超过 2000 字符。");
        }

        if (isCreate && TryProp(obj, "gate", out JsonElement gateEl) && gateEl.ValueKind != JsonValueKind.Null)
        {
            if (gateEl.ValueKind != JsonValueKind.Object)
                return McpValidationResult.Fail("mcp_invalid_schema", "gate 必须是对象。");
            if (gateEl.TryGetProperty("status", out JsonElement gStatus) && gStatus.ValueKind == JsonValueKind.String &&
                !string.Equals(gStatus.GetString()!.Trim(), "pending", StringComparison.OrdinalIgnoreCase))
            {
                return McpValidationResult.Fail("gate_approval_ui_only", "Agent 创建的确认门必须为 pending 状态，严禁创建已审批确认门。");
            }
            if (gateEl.TryGetProperty("lastDecidedBy", out _) || gateEl.TryGetProperty("lastDecidedAt", out _))
                return McpValidationResult.Fail("gate_approval_ui_only", "Agent 创建确认门时严禁填写审批人或审批时间。");
            McpValidationResult gtKeys = ValidateKeys(gateEl, ["gateCode", "status", "manifestId", "notes"]);
            if (!gtKeys.Valid) return gtKeys;
            if (TryProp(gateEl, "gateCode", out JsonElement codeEl) &&
                (codeEl.ValueKind != JsonValueKind.String || !ManifestCatalog.GateCodes.Contains(codeEl.GetString(), StringComparer.Ordinal)))
                return McpValidationResult.Fail("mcp_invalid_schema", "gate.gateCode 必须是 G1..G8。");
            if (TryProp(gateEl, "manifestId", out JsonElement gMidEl) && !IsOptionalGuid(gMidEl))
                return McpValidationResult.Fail("mcp_invalid_schema", "gate.manifestId 必须是有效 GUID 或 null。");
            if (TryProp(gateEl, "notes", out JsonElement gNotesEl) && !IsOptionalLongText(gNotesEl, 2000))
                return McpValidationResult.Fail("mcp_invalid_schema", "gate.notes 长度不能超过 2000 字符。");
        }

        if (isCreate && TryProp(obj, "manifest", out JsonElement manEl) && manEl.ValueKind != JsonValueKind.Null)
        {
            if (manEl.ValueKind != JsonValueKind.Object)
                return McpValidationResult.Fail("mcp_invalid_schema", "manifest 必须是对象。");
            McpValidationResult mKeys = ValidateKeys(manEl, ["manifestId", "manifestName", "gridUnitMeters"]);
            if (!mKeys.Valid) return mKeys;
            if (TryProp(manEl, "manifestId", out JsonElement midEl) && !IsOptionalGuid(midEl))
                return McpValidationResult.Fail("mcp_invalid_schema", "manifest.manifestId 必须是有效 GUID。");
            if (TryProp(manEl, "manifestName", out JsonElement mNameEl) && (mNameEl.ValueKind != JsonValueKind.String || !IsSafeShortText(mNameEl.GetString(), 160)))
                return McpValidationResult.Fail("mcp_invalid_schema", "manifest.manifestName 格式非法。");
        }

        if (isCreate && kind == "manifest" && TryProp(obj, "gate", out _))
            return McpValidationResult.Fail("mcp_invalid_schema", "manifest 节点不能携带 gate 字段。");

        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateEdgeInput(JsonElement edge, bool allowRefKeys)
    {
        if (edge.ValueKind != JsonValueKind.Object)
            return McpValidationResult.Fail("mcp_invalid_schema", "每条连线必须是对象。");
        McpValidationResult keys = ValidateKeys(edge, ["from", "to", "kind"]);
        if (!keys.Valid) return keys;
        if (!TryProp(edge, "from", out JsonElement fromEl) || fromEl.ValueKind != JsonValueKind.String ||
            !TryProp(edge, "to", out JsonElement toEl) || toEl.ValueKind != JsonValueKind.String)
            return McpValidationResult.Fail("mcp_invalid_schema", "连线必须提供字符串 from 与 to。");
        string from = fromEl.GetString()!.Trim();
        string to = toEl.GetString()!.Trim();
        if (from.Length == 0 || to.Length == 0 || string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
            return McpValidationResult.Fail("mcp_invalid_schema", "连线起点与终点不能为空且不能相同（禁止自环）。");
        bool fromValid = Guid.TryParse(from, out Guid fg) && fg != Guid.Empty || (allowRefKeys && IsSafeRefKey(from));
        bool toValid = Guid.TryParse(to, out Guid tg) && tg != Guid.Empty || (allowRefKeys && IsSafeRefKey(to));
        if (!fromValid || !toValid)
            return McpValidationResult.Fail("mcp_invalid_schema", "连线端点必须是有效的节点 GUID 或当前批次 refKey。");
        if (TryProp(edge, "kind", out JsonElement kindEl) &&
            (kindEl.ValueKind != JsonValueKind.String || !AllowedEdgeKinds.Contains(kindEl.GetString(), StringComparer.Ordinal)))
            return McpValidationResult.Fail("mcp_invalid_schema", $"连线类型仅允许：{string.Join(", ", AllowedEdgeKinds)}。");
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateCommonIds(JsonElement obj)
    {
        if (TryProp(obj, "canvasId", out JsonElement cidEl) && !IsOptionalGuid(cidEl))
            return McpValidationResult.Fail("mcp_invalid_schema", "canvasId 必须是有效 GUID。");
        if (TryProp(obj, "manifestPath", out JsonElement mpEl) && mpEl.ValueKind != JsonValueKind.Null)
        {
            if (mpEl.ValueKind != JsonValueKind.String)
                return McpValidationResult.Fail("mcp_invalid_schema", "manifestPath 必须是字符串。");
            string p = mpEl.GetString() ?? string.Empty;
            if (p.Length > 500 || p.Any(char.IsControl) || p.Contains("..", StringComparison.Ordinal))
                return McpValidationResult.Fail("mcp_path_traversal_blocked", "manifestPath 包含非法字符或路径穿越片段。");
        }
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateKeys(JsonElement obj, string[] allowed, Func<JsonElement, McpValidationResult>? extra = null)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (!allowed.Contains(prop.Name, StringComparer.Ordinal))
                return McpValidationResult.Fail("mcp_invalid_schema", $"不允许的未知参数字段：{prop.Name}（已启用严格 Schema 校验）。");
        }
        return extra is null ? McpValidationResult.Ok : extra(obj);
    }

    private static bool TryProp(JsonElement obj, string name, out JsonElement value) =>
        obj.TryGetProperty(name, out value);

    private static bool TryRequiredGuid(JsonElement obj, string name, out Guid id)
    {
        id = Guid.Empty;
        return obj.TryGetProperty(name, out JsonElement el) &&
               el.ValueKind == JsonValueKind.String &&
               Guid.TryParse(el.GetString(), out id) &&
               id != Guid.Empty;
    }

    private static bool IsOptionalGuid(JsonElement el) =>
        el.ValueKind == JsonValueKind.Null ||
        (el.ValueKind == JsonValueKind.String && Guid.TryParse(el.GetString(), out Guid g) && g != Guid.Empty);

    private static bool TryInt(JsonElement el, out int value)
    {
        value = 0;
        return el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value);
    }

    private static bool TryLong(JsonElement el, out long value)
    {
        value = 0;
        return el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out value);
    }

    private static bool TryDouble(JsonElement el, out double value)
    {
        value = 0;
        return el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value);
    }

    private static bool IsSafeRefKey(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 64 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static bool IsSafeShortText(string? value, int maxLen, bool allowEmpty = false)
    {
        if (value is null) return allowEmpty;
        string trimmed = value.Trim();
        if (!allowEmpty && trimmed.Length == 0) return false;
        return trimmed.Length <= maxLen && !trimmed.Any(char.IsControl);
    }

    private static bool IsOptionalLongText(JsonElement el, int maxLen)
    {
        if (el.ValueKind == JsonValueKind.Null) return true;
        if (el.ValueKind != JsonValueKind.String) return false;
        string s = el.GetString() ?? string.Empty;
        if (s.Length > maxLen) return false;
        return !s.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'));
    }

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    private static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static McpToolDefinition[] BuildCatalog() =>
    [
        new(
            "apeiform_get_canvas_overview",
            "Read the bound Apeiform project overview: canvases, active canvas revision, node/edge counts, selected node IDs, and Manifest summaries.",
            "L0",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "properties": {
                "canvasId": { "type": "string", "description": "Optional target canvas UUID; defaults to active canvas." }
              }
            }
            """)),
        new(
            "apeiform_list_nodes",
            "List nodes on the bound project canvas with id, kind, title, coordinates, size, stage/gate/manifest summary, and whether each node is user-owned or agent-created.",
            "L0",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "properties": {
                "canvasId": { "type": "string" },
                "kind": { "type": "string", "enum": ["text","asset","generator","group","multiview","keyframe-pair","manifest","stage","gate","task-output","director"] },
                "stageTag": { "type": "string", "maxLength": 48 },
                "selectedOnly": { "type": "boolean" },
                "limit": { "type": "integer", "minimum": 1, "maximum": 500 }
              }
            }
            """)),
        new(
            "apeiform_get_node_detail",
            "Get full details of one canvas node by nodeId, including text, generator parameters, stage/gate/manifest payload, and connected edges.",
            "L0",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["nodeId"],
              "properties": {
                "canvasId": { "type": "string" },
                "nodeId": { "type": "string", "description": "Target node UUID." }
              }
            }
            """)),
        new(
            "apeiform_list_stages_and_gates",
            "Read all production stage nodes (reference/concept/orthographic/modular_split/asset_production/material/assembly_preview) and confirmation gate nodes (G1-G8) with their current statuses and recent audit entries.",
            "L0",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "properties": {
                "canvasId": { "type": "string" }
              }
            }
            """)),
        new(
            "apeiform_manifest_list",
            "List all modular asset Manifests in the bound project with A/B/M category counts and pending approval counts.",
            "L0",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "properties": {}
            }
            """)),
        new(
            "apeiform_manifest_get",
            "Read full details of a modular asset Manifest by manifestId, including all A/B/M items, revisions, dimensions, pivots, material slots, and approval flags.",
            "L0",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["manifestId"],
              "properties": {
                "manifestId": { "type": "string", "description": "Manifest UUID." }
              }
            }
            """)),
        new(
            "apeiform_list_tasks",
            "Query the generation task queue for a canvas (queued/running/completed/failed counts and redacted task summaries).",
            "L0",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "properties": {
                "canvasId": { "type": "string" },
                "includeHistory": { "type": "boolean" }
              }
            }
            """)),
        new(
            "apeiform_create_nodes",
            "Create 1 to 24 nodes (text, generator, stage, gate, manifest, group, multiview, keyframe-pair, asset) and optional edges in a single atomic batch. Gate nodes always start as pending (only desktop UI can approve gates). All changes are audited and one-click undoable.",
            "L1",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["nodes"],
              "properties": {
                "canvasId": { "type": "string" },
                "nodes": {
                  "type": "array",
                  "minItems": 1,
                  "maxItems": 24,
                  "items": {
                    "type": "object",
                    "additionalProperties": false,
                    "required": ["kind"],
                    "properties": {
                      "refKey": { "type": "string", "description": "Optional batch-local alias so edges in this call can reference this new node." },
                      "kind": { "type": "string", "enum": ["text","asset","generator","group","multiview","keyframe-pair","manifest","stage","gate"] },
                      "title": { "type": "string", "maxLength": 160 },
                      "text": { "type": "string", "maxLength": 8000 },
                      "textRole": { "type": "string", "enum": ["normal","positive","negative"] },
                      "x": { "type": "number" },
                      "y": { "type": "number" },
                      "width": { "type": "number", "minimum": 80, "maximum": 4000 },
                      "height": { "type": "number", "minimum": 80, "maximum": 4000 },
                      "groupId": { "type": "string" },
                      "groupRefKey": { "type": "string" },
                      "stageTag": { "type": "string", "maxLength": 48 },
                      "assetId": { "type": "string" },
                      "generator": {
                        "type": "object",
                        "additionalProperties": false,
                        "properties": {
                          "category": { "type": "string", "enum": ["image","model","video"] },
                          "channel": { "type": "string" },
                          "providerId": { "type": "string" },
                          "model": { "type": "string" },
                          "count": { "type": "integer", "minimum": 1, "maximum": 8 },
                          "parameters": { "type": "string", "maxLength": 4000 },
                          "scenario": { "type": "string" }
                        }
                      },
                      "stage": {
                        "type": "object",
                        "additionalProperties": false,
                        "properties": {
                          "stageType": { "type": "string", "enum": ["reference","concept","orthographic","modular_split","asset_production","material","assembly_preview"] },
                          "status": { "type": "string", "enum": ["pending","in_progress","awaiting_review","completed","blocked"] },
                          "manifestId": { "type": "string" },
                          "notes": { "type": "string", "maxLength": 2000 }
                        }
                      },
                      "gate": {
                        "type": "object",
                        "additionalProperties": false,
                        "properties": {
                          "gateCode": { "type": "string", "enum": ["G1","G2","G3","G4","G5","G6","G7","G8"] },
                          "status": { "type": "string", "enum": ["pending"] },
                          "manifestId": { "type": "string" },
                          "notes": { "type": "string", "maxLength": 2000 }
                        }
                      },
                      "manifest": {
                        "type": "object",
                        "additionalProperties": false,
                        "properties": {
                          "manifestId": { "type": "string" },
                          "manifestName": { "type": "string", "maxLength": 160 },
                          "gridUnitMeters": { "type": "number" }
                        }
                      }
                    }
                  }
                },
                "edges": {
                  "type": "array",
                  "maxItems": 48,
                  "items": {
                    "type": "object",
                    "additionalProperties": false,
                    "required": ["from","to"],
                    "properties": {
                      "from": { "type": "string" },
                      "to": { "type": "string" },
                      "kind": { "type": "string", "enum": ["workflow","gate","reference","text","generator"] }
                    }
                  }
                }
              }
            }
            """)),
        new(
            "apeiform_update_node",
            "Update an existing canvas node's title, text, position, size, stageTag, generator parameters, or stage notes/status. Cannot approve or reject confirmation gates (UI-only).",
            "L1",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["nodeId"],
              "properties": {
                "canvasId": { "type": "string" },
                "nodeId": { "type": "string" },
                "title": { "type": "string", "maxLength": 160 },
                "text": { "type": "string", "maxLength": 8000 },
                "textRole": { "type": "string", "enum": ["normal","positive","negative"] },
                "x": { "type": "number" },
                "y": { "type": "number" },
                "width": { "type": "number", "minimum": 80, "maximum": 4000 },
                "height": { "type": "number", "minimum": 80, "maximum": 4000 },
                "groupId": { "type": ["string","null"] },
                "collapsed": { "type": "boolean" },
                "stageTag": { "type": "string", "maxLength": 48 },
                "generator": {
                  "type": "object",
                  "additionalProperties": false,
                  "properties": {
                    "category": { "type": "string", "enum": ["image","model","video"] },
                    "channel": { "type": "string" },
                    "providerId": { "type": "string" },
                    "model": { "type": "string" },
                    "count": { "type": "integer", "minimum": 1, "maximum": 8 },
                    "parameters": { "type": "string", "maxLength": 4000 },
                    "scenario": { "type": "string" }
                  }
                },
                "stage": {
                  "type": "object",
                  "additionalProperties": false,
                  "properties": {
                    "stageType": { "type": "string", "enum": ["reference","concept","orthographic","modular_split","asset_production","material","assembly_preview"] },
                    "status": { "type": "string", "enum": ["pending","in_progress","awaiting_review","completed","blocked"] },
                    "manifestId": { "type": ["string","null"] },
                    "notes": { "type": "string", "maxLength": 2000 }
                  }
                },
                "gate": {
                  "type": "object",
                  "additionalProperties": false,
                  "properties": {
                    "gateCode": { "type": "string", "enum": ["G1","G2","G3","G4","G5","G6","G7","G8"] },
                    "manifestId": { "type": ["string","null"] },
                    "notes": { "type": "string", "maxLength": 2000 }
                  }
                }
              }
            }
            """)),
        new(
            "apeiform_delete_nodes",
            "Delete up to 5 nodes by nodeIds. Bulk deletion (>5 nodes or >=50% of canvas) is blocked. Deleting existing user-owned nodes always requires an explicit user permission card even in Auto-Safe mode.",
            "L2",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["nodeIds"],
              "properties": {
                "canvasId": { "type": "string" },
                "nodeIds": {
                  "type": "array",
                  "minItems": 1,
                  "maxItems": 5,
                  "items": { "type": "string" }
                },
                "reason": { "type": "string", "maxLength": 400 }
              }
            }
            """)),
        new(
            "apeiform_connect_edges",
            "Add explicit edges (workflow/gate/reference/text/generator) between existing canvas nodes.",
            "L1",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["edges"],
              "properties": {
                "canvasId": { "type": "string" },
                "edges": {
                  "type": "array",
                  "minItems": 1,
                  "maxItems": 48,
                  "items": {
                    "type": "object",
                    "additionalProperties": false,
                    "required": ["from","to"],
                    "properties": {
                      "from": { "type": "string" },
                      "to": { "type": "string" },
                      "kind": { "type": "string", "enum": ["workflow","gate","reference","text","generator"] }
                    }
                  }
                }
              }
            }
            """)),
        new(
            "apeiform_disconnect_edges",
            "Remove explicit edges from the canvas. Removing edges connected to existing user-owned nodes requires a permission card.",
            "L1",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["edges"],
              "properties": {
                "canvasId": { "type": "string" },
                "edges": {
                  "type": "array",
                  "minItems": 1,
                  "maxItems": 20,
                  "items": {
                    "type": "object",
                    "additionalProperties": false,
                    "required": ["from","to"],
                    "properties": {
                      "from": { "type": "string" },
                      "to": { "type": "string" },
                      "kind": { "type": "string", "enum": ["workflow","gate","reference","text","generator"] }
                    }
                  }
                }
              }
            }
            """)),
        new(
            "apeiform_instantiate_workflow_template",
            "Instantiate a complete modular workflow template on the canvas with non-overlapping layout, a linked Manifest, production stages, confirmation gates (all pending), and edges. Presets: modular_full (7 stages + G1/G2/G3/G4/G6/G7 + Manifest) or modular_mini (Reference -> Concept -> Manifest -> G4 gate).",
            "L1",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "properties": {
                "canvasId": { "type": "string" },
                "preset": { "type": "string", "enum": ["modular_full","modular_mini"] },
                "manifestName": { "type": "string", "maxLength": 160 },
                "manifestId": { "type": "string" },
                "titlePrefix": { "type": "string", "maxLength": 80 },
                "gridUnitMeters": { "type": "number", "exclusiveMinimum": 0, "maximum": 100 }
              }
            }
            """)),
        new(
            "apeiform_manifest_write_item",
            "Create or update an A/B/M item in a project Manifest. Modifying an already confirmed item requires a user permission card AND automatically transitions the item to pendingApproval (review) until a human confirms it in desktop UI.",
            "L1",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["action","manifestId","item"],
              "properties": {
                "canvasId": { "type": "string" },
                "action": { "type": "string", "enum": ["create","update"] },
                "manifestId": { "type": "string" },
                "itemId": { "type": "string" },
                "expectedRevision": { "type": "integer", "minimum": 0 },
                "changeNote": { "type": "string", "maxLength": 800 },
                "item": {
                  "type": "object",
                  "additionalProperties": false,
                  "required": ["name","category"],
                  "properties": {
                    "code": { "type": "string" },
                    "name": { "type": "string", "maxLength": 160 },
                    "category": { "type": "string", "enum": ["A","B","M"] },
                    "subCategory": { "type": "string" },
                    "dimensions": {
                      "type": "object",
                      "additionalProperties": false,
                      "required": ["length","width","height"],
                      "properties": {
                        "length": { "type": "number", "exclusiveMinimum": 0 },
                        "width": { "type": "number", "exclusiveMinimum": 0 },
                        "height": { "type": "number", "exclusiveMinimum": 0 },
                        "unit": { "type": "string", "enum": ["m","cm","mm"] }
                      }
                    },
                    "pivot": {
                      "type": "object",
                      "additionalProperties": false,
                      "properties": {
                        "convention": { "type": "string", "enum": ["bottom_center","bottom_left_back","center","origin","custom"] },
                        "offset": { "type": "array", "items": { "type": "number" }, "minItems": 3, "maxItems": 3 }
                      }
                    },
                    "materialSlots": {
                      "type": "array",
                      "items": {
                        "type": "object",
                        "additionalProperties": false,
                        "required": ["slotName"],
                        "properties": {
                          "slotName": { "type": "string" },
                          "mode": { "type": "string", "enum": ["tileable","trim_sheet","unique"] },
                          "linkedCode": { "type": ["string","null"] },
                          "uvScaleMeters": { "type": ["number","null"] }
                        }
                      }
                    },
                    "source": {
                      "type": "object",
                      "additionalProperties": false,
                      "properties": {
                        "route": { "type": "string", "enum": ["local_library","online","cc0","custom_modeling","image_to_3d"] },
                        "originNote": { "type": ["string","null"] },
                        "licenseType": { "type": ["string","null"] },
                        "author": { "type": ["string","null"] },
                        "licenseUrl": { "type": ["string","null"] },
                        "sourceUrl": { "type": ["string","null"] }
                      }
                    },
                    "status": { "type": "string", "enum": ["planned","concept","orthographic","generating","modeling","review","approved","assembled","exported"] },
                    "dependsOnCodes": { "type": "array", "items": { "type": "string" } },
                    "fileRefs": { "type": "array", "items": { "type": "string" } },
                    "notes": { "type": ["string","null"] }
                  }
                }
              }
            }
            """)),
        new(
            "apeiform_blender_status",
            "Read local Blender 5.2 detection, Blender Lab official MCP status, loopback bridge reachability, and supported parametric modular modeling templates.",
            "L0",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "properties": {}
            }
            """)),
        new(
            "apeiform_blender_inspect_blend",
            "Read-only inspection of a project .blend file (or live local Blender Lab MCP bridge): returns objects, world dimensions in meters, pivots/locations, triangle counts, and material slots.",
            "L0",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "properties": {
                "blendRelativePath": { "type": ["string","null"], "description": "Project-relative .blend path (e.g. modeling/modules/A01/A01.blend)." },
                "useLiveBridge": { "type": "boolean" }
              }
            }
            """)),
        new(
            "apeiform_blender_list_tasks",
            "List Blender modeling tasks and audit entries for the bound canvas/Manifest, including measured dimensions, pivot verification, backup paths, exported GLB/FBX paths, and preview asset IDs.",
            "L0",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "properties": {
                "canvasId": { "type": "string" },
                "manifestId": { "type": ["string","null"] },
                "stageNodeId": { "type": ["string","null"] },
                "limit": { "type": "integer", "minimum": 1, "maximum": 200 }
              }
            }
            """)),
        new(
            "apeiform_blender_model_item",
            "Model a Manifest item in Blender 5.2 using a parametric template (wall_segment, arch_wall, pillar, steps, window_wall, box_block) inside an isolated per-task staging directory. Automatically backs up any existing .blend/export/preview before replacement, renders a local preview PNG, exports GLB/FBX, verifies taskId & SHA-256, then performs per-file atomic promotion with best-effort rollback (rollback failures fail closed as rollback_failed / blender_rollback_in_doubt with a durable recovery journal). Overwriting ANY existing target file (.blend, export, or preview PNG) or touching a confirmed Manifest item requires overwriteExisting=true and an L2 permission card; post-approval state drift fails closed (mcp_approval_stale).",
            "L1",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["manifestId","templateType"],
              "properties": {
                "canvasId": { "type": "string" },
                "manifestId": { "type": "string" },
                "stageNodeId": { "type": ["string","null"] },
                "itemId": { "type": ["string","null"] },
                "itemCode": { "type": ["string","null"], "maxLength": 16 },
                "templateType": { "type": "string", "enum": ["wall_segment","arch_wall","pillar","steps","window_wall","box_block"] },
                "parameters": {
                  "type": ["object","null"],
                  "additionalProperties": false,
                  "properties": {
                    "archWidth": { "type": ["number","null"] },
                    "archHeight": { "type": ["number","null"] },
                    "archSegments": { "type": ["integer","null"] },
                    "bevelWidth": { "type": ["number","null"] },
                    "baseboardHeight": { "type": ["number","null"] },
                    "corniceHeight": { "type": ["number","null"] },
                    "sides": { "type": ["integer","null"] },
                    "baseHeight": { "type": ["number","null"] },
                    "capitalHeight": { "type": ["number","null"] },
                    "fluted": { "type": ["boolean","null"] },
                    "stepCount": { "type": ["integer","null"] },
                    "nosingDepth": { "type": ["number","null"] },
                    "windowWidth": { "type": ["number","null"] },
                    "windowHeight": { "type": ["number","null"] },
                    "sillHeight": { "type": ["number","null"] },
                    "frameThickness": { "type": ["number","null"] }
                  }
                },
                "exportFormat": { "type": "string", "enum": ["glb","fbx"] },
                "blendRelativePath": { "type": ["string","null"] },
                "exportRelativePath": { "type": ["string","null"] },
                "overwriteExisting": { "type": "boolean" },
                "renderPreview": { "type": "boolean" },
                "writeBackManifest": { "type": "boolean" }
              }
            }
            """)),
        new(
            "apeiform_blender_execute_python",
            "Execute unrestricted custom Blender bpy Python code with FULL current desktop user OS privileges (NO OS sandbox isolation; equivalent to arbitrary local code execution). Classified as L3: ALWAYS blocked in Plan mode and ALWAYS requires an explicit user permission card displaying the full script, privilege boundary, and advisory static risk warnings (static scanning is a warning hint only, NOT a security boundary). Captures target .blend existence/size/SHA-256 snapshot before approval and re-verifies before backup/execution (fails closed mcp_approval_stale on drift); automatically backs up an existing .blend before modification. Note: when useLiveBridge=true, the backend cannot bind or verify the currently open scene inside interactive Blender (NO pre/post-approval scene consistency guarantee) and client timeout does not cancel code already executing inside Blender.",
            "L3",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["code"],
              "properties": {
                "canvasId": { "type": "string" },
                "code": { "type": "string", "minLength": 1, "maxLength": 32000 },
                "blendRelativePath": { "type": ["string","null"] },
                "useLiveBridge": { "type": "boolean" },
                "saveBlendAfter": { "type": "boolean" },
                "reason": { "type": "string", "maxLength": 400 }
              }
            }
            """)),
    ];
}
