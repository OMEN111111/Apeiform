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
        ["text", "asset", "generator", "group", "multiview", "keyframe-pair"];

    private static readonly string[] AllowedEdgeKinds =
        ["workflow", "reference", "text", "generator"];

    private static readonly string[] AllowedTextRoles =
        ["normal", "positive", "negative"];

    private static readonly string[] AllowedGeneratorCategories =
        ["image", "model", "video"];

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
            "apeiform_list_tasks" => ValidateListTasks(obj),
            "apeiform_create_nodes" => ValidateCreateNodes(obj),
            "apeiform_update_node" => ValidateUpdateNode(obj),
            "apeiform_delete_nodes" => ValidateDeleteNodes(obj),
            "apeiform_connect_edges" => ValidateConnectEdges(obj),
            "apeiform_disconnect_edges" => ValidateDisconnectEdges(obj),
            "apeiform_blender_status" => ValidateKeys(obj, ["manifestPath"], ValidateCommonIds),
            "apeiform_blender_inspect_blend" => ValidateBlenderInspect(obj),
            "apeiform_blender_list_tasks" => ValidateBlenderListTasks(obj),
            "apeiform_blender_model_item" => ValidateBlenderModelItem(obj),
            "apeiform_blender_model_items" => ValidateBlenderModelItems(obj),
            "apeiform_blender_assemble_models" => ValidateBlenderAssembly(obj),
            "apeiform_blender_apply_materials" => ValidateBlenderApplyMaterials(obj),
            "apeiform_blender_acceptance_export" => ValidateBlenderAcceptanceExport(obj),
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
        McpValidationResult keyCheck = ValidateKeys(obj, ["canvasId", "manifestPath", "kind", "selectedOnly", "limit"], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (TryProp(obj, "kind", out JsonElement kindEl))
        {
            if (kindEl.ValueKind != JsonValueKind.String || !AllowedCreateNodeKinds.Append("agent").Append("task-output").Append("director").Contains(kindEl.GetString(), StringComparer.Ordinal))
                return McpValidationResult.Fail("mcp_invalid_schema", "kind 必须是合法的画布节点类型。");
        }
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
                "groupId", "groupRefKey", "generator", "assetId",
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
            "x", "y", "width", "height", "groupId", "collapsed", "generator",
        ], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (!TryRequiredGuid(obj, "nodeId", out _))
            return McpValidationResult.Fail("mcp_invalid_schema", "nodeId 必须是有效的非空 GUID。");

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
        McpValidationResult keyCheck = ValidateKeys(obj, ["canvasId", "manifestPath", "manifestId", "limit"], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (TryProp(obj, "manifestId", out JsonElement midEl) && !IsOptionalGuid(midEl))
            return McpValidationResult.Fail("mcp_invalid_schema", "manifestId 必须是有效 GUID 或 null。");
        if (TryProp(obj, "limit", out JsonElement limEl) && (!TryInt(limEl, out int lim) || lim is < 1 or > 200))
            return McpValidationResult.Fail("mcp_invalid_schema", "limit 必须是 1..200 的整数。");
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateBlenderModelItem(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, [
            "canvasId", "manifestPath", "manifestId", "itemId", "itemCode",
            "templateType", "parameters", "exportFormat", "blendRelativePath", "exportRelativePath",
            "overwriteExisting", "renderPreview", "writeBackManifest", "agentNodeId", "resultTitle",
        ], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (!TryRequiredGuid(obj, "manifestId", out _))
            return McpValidationResult.Fail("mcp_invalid_schema", "manifestId 必须是有效的非空 GUID。");
        if (TryProp(obj, "agentNodeId", out JsonElement aidEl) && !IsOptionalGuid(aidEl))
            return McpValidationResult.Fail("mcp_invalid_schema", "agentNodeId 必须是有效 GUID 或 null。");
        if (TryProp(obj, "resultTitle", out JsonElement titleEl) &&
            (titleEl.ValueKind != JsonValueKind.String || !IsSafeShortText(titleEl.GetString(), 100)))
            return McpValidationResult.Fail("mcp_invalid_schema", "resultTitle 格式无效。");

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
            McpValidationResult parameters = ValidateBlenderParameterObject(pEl);
            if (!parameters.Valid) return parameters;
        }

        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateBlenderParameterObject(JsonElement pEl)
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
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateBlenderModelItems(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, [
            "canvasId", "manifestPath", "manifestId", "agentNodeId", "items", "exportFormat",
            "overwriteExisting", "renderPreview", "writeBackManifest", "retryFailed",
        ], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (!TryRequiredGuid(obj, "manifestId", out _))
            return McpValidationResult.Fail("mcp_invalid_schema", "manifestId 必须是有效的非空 GUID。");
        if (TryProp(obj, "agentNodeId", out JsonElement agentEl) && !IsOptionalGuid(agentEl))
            return McpValidationResult.Fail("mcp_invalid_schema", "agentNodeId 必须是有效 GUID 或 null。");
        if (TryProp(obj, "exportFormat", out JsonElement fmtEl) &&
            (fmtEl.ValueKind != JsonValueKind.String || !BlenderModelingCatalog.IsValidExportFormat(fmtEl.GetString())))
            return McpValidationResult.Fail("mcp_invalid_schema", "exportFormat 必须是 glb 或 fbx。");
        foreach (string key in new[] { "overwriteExisting", "renderPreview", "writeBackManifest", "retryFailed" })
        {
            if (TryProp(obj, key, out JsonElement flag) && flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return McpValidationResult.Fail("mcp_invalid_schema", $"{key} 必须是布尔值。");
        }
        if (!TryProp(obj, "items", out JsonElement itemsEl) || itemsEl.ValueKind != JsonValueKind.Array ||
            itemsEl.GetArrayLength() is < 1 or > 8)
            return McpValidationResult.Fail("mcp_invalid_schema", "items 必须包含 1 到 8 个模块。");
        int index = 0;
        foreach (JsonElement item in itemsEl.EnumerateArray())
        {
            index++;
            if (item.ValueKind != JsonValueKind.Object)
                return McpValidationResult.Fail("mcp_invalid_schema", $"items[{index - 1}] 必须是对象。");
            McpValidationResult itemKeys = ValidateKeys(item, ["itemId", "itemCode", "templateType", "parameters", "resultTitle"]);
            if (!itemKeys.Valid) return itemKeys;
            bool hasId = TryProp(item, "itemId", out JsonElement idEl) && idEl.ValueKind != JsonValueKind.Null;
            bool hasCode = TryProp(item, "itemCode", out JsonElement codeEl) && codeEl.ValueKind != JsonValueKind.Null;
            if (!hasId && !hasCode)
                return McpValidationResult.Fail("mcp_invalid_schema", $"items[{index - 1}] 必须提供 itemId 或 itemCode。");
            if (hasId && !IsOptionalGuid(idEl))
                return McpValidationResult.Fail("mcp_invalid_schema", $"items[{index - 1}].itemId 必须是有效 GUID。");
            if (hasCode && (codeEl.ValueKind != JsonValueKind.String || !IsSafeShortText(codeEl.GetString(), 16)))
                return McpValidationResult.Fail("mcp_invalid_schema", $"items[{index - 1}].itemCode 格式无效。");
            if (!TryProp(item, "templateType", out JsonElement tplEl) || tplEl.ValueKind != JsonValueKind.String ||
                !BlenderModelingCatalog.IsValidTemplateType(tplEl.GetString()))
                return McpValidationResult.Fail("mcp_invalid_schema", $"items[{index - 1}].templateType 不合法。");
            if (TryProp(item, "parameters", out JsonElement pEl) && pEl.ValueKind != JsonValueKind.Null)
            {
                McpValidationResult parameters = ValidateBlenderParameterObject(pEl);
                if (!parameters.Valid) return parameters;
            }
            if (TryProp(item, "resultTitle", out JsonElement titleEl) &&
                (titleEl.ValueKind != JsonValueKind.String || !IsSafeShortText(titleEl.GetString(), 100)))
                return McpValidationResult.Fail("mcp_invalid_schema", $"items[{index - 1}].resultTitle 格式无效。");
        }
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateBlenderAcceptanceExport(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, [
            "canvasId", "manifestPath", "agentNodeId", "agentRunId", "sourceModelAssetId",
            "overwriteExisting", "renderPreview", "resultTitle",
        ], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (!TryRequiredGuid(obj, "sourceModelAssetId", out _))
            return McpValidationResult.Fail("mcp_invalid_schema", "sourceModelAssetId 必须是有效 GUID。");
        foreach (string key in new[] { "agentNodeId", "agentRunId" })
        {
            if (TryProp(obj, key, out JsonElement guidEl) && !IsOptionalGuid(guidEl))
                return McpValidationResult.Fail("mcp_invalid_schema", $"{key} 必须是有效 GUID 或 null。");
        }
        foreach (string key in new[] { "overwriteExisting", "renderPreview" })
        {
            if (TryProp(obj, key, out JsonElement flag) && flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return McpValidationResult.Fail("mcp_invalid_schema", $"{key} 必须是布尔值。");
        }
        if (TryProp(obj, "resultTitle", out JsonElement titleEl) &&
            (titleEl.ValueKind != JsonValueKind.String || !IsSafeShortText(titleEl.GetString(), 100)))
            return McpValidationResult.Fail("mcp_invalid_schema", "resultTitle 格式无效。");
        return McpValidationResult.Ok;
    }

    private static McpValidationResult ValidateBlenderAssembly(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, [
            "canvasId", "manifestPath", "agentNodeId", "agentRunId", "parts", "referenceNote",
            "exportFormat", "blendRelativePath", "exportRelativePath", "overwriteExisting",
            "renderPreview", "resultTitle", "gridUnitMeters", "snapToGrid", "alignToGround",
        ], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        foreach (string key in new[] { "agentNodeId", "agentRunId" })
        {
            if (TryProp(obj, key, out JsonElement guidEl) && !IsOptionalGuid(guidEl))
                return McpValidationResult.Fail("mcp_invalid_schema", $"{key} 必须是有效 GUID 或 null。");
        }
        if (!TryProp(obj, "parts", out JsonElement partsEl) || partsEl.ValueKind != JsonValueKind.Array ||
            partsEl.GetArrayLength() is < 2 or > 32)
            return McpValidationResult.Fail("mcp_invalid_schema", "parts 必须包含 2 到 32 个源模型。");
        int index = 0;
        foreach (JsonElement part in partsEl.EnumerateArray())
        {
            index++;
            if (part.ValueKind != JsonValueKind.Object)
                return McpValidationResult.Fail("mcp_invalid_schema", $"parts[{index - 1}] 必须是对象。");
            McpValidationResult pKeys = ValidateKeys(part, ["assetId", "position", "rotationDeg", "scale"]);
            if (!pKeys.Valid) return pKeys;
            if (!TryRequiredGuid(part, "assetId", out _))
                return McpValidationResult.Fail("mcp_invalid_schema", $"parts[{index - 1}].assetId 必须是有效 GUID。");
            foreach ((string field, bool positive) in new[] { ("position", false), ("rotationDeg", false), ("scale", true) })
            {
                if (!TryProp(part, field, out JsonElement triple) || !IsFiniteTriple(triple, positive))
                    return McpValidationResult.Fail("mcp_invalid_schema", $"parts[{index - 1}].{field} 必须是三个有限数值。");
            }
        }
        if (TryProp(obj, "referenceNote", out JsonElement noteEl) &&
            (noteEl.ValueKind != JsonValueKind.String || !IsOptionalLongText(noteEl, 2000)))
            return McpValidationResult.Fail("mcp_invalid_schema", "referenceNote 格式或长度无效。");
        if (TryProp(obj, "gridUnitMeters", out JsonElement gridEl) &&
            (!TryDouble(gridEl, out double grid) || !double.IsFinite(grid) || grid is <= 0 or > 100))
            return McpValidationResult.Fail("mcp_invalid_schema", "gridUnitMeters 必须在 (0, 100] 范围内。");
        foreach (string key in new[] { "snapToGrid", "alignToGround" })
        {
            if (TryProp(obj, key, out JsonElement flag) && flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return McpValidationResult.Fail("mcp_invalid_schema", $"{key} 必须是布尔值。");
        }
        McpValidationResult common = ValidateBlenderOutputOptions(obj);
        return common.Valid ? McpValidationResult.Ok : common;
    }

    private static McpValidationResult ValidateBlenderApplyMaterials(JsonElement obj)
    {
        McpValidationResult keyCheck = ValidateKeys(obj, [
            "canvasId", "manifestPath", "agentNodeId", "agentRunId", "sourceModelAssetId", "prompt",
            "providerId", "modelId", "textureKinds", "referenceAssetIds", "textureAssets",
            "exportFormat", "blendRelativePath", "exportRelativePath", "overwriteExisting",
            "renderPreview", "resultTitle",
        ], ValidateCommonIds);
        if (!keyCheck.Valid) return keyCheck;
        if (!TryRequiredGuid(obj, "sourceModelAssetId", out _))
            return McpValidationResult.Fail("mcp_invalid_schema", "sourceModelAssetId 必须是有效 GUID。");
        if (!TryProp(obj, "prompt", out JsonElement promptEl) || promptEl.ValueKind != JsonValueKind.String ||
            !IsOptionalLongText(promptEl, 4000) || string.IsNullOrWhiteSpace(promptEl.GetString()))
            return McpValidationResult.Fail("mcp_invalid_schema", "prompt 必须是 1..4000 字符。");
        foreach (string key in new[] { "agentNodeId", "agentRunId", "providerId" })
        {
            if (TryProp(obj, key, out JsonElement guidEl) && !IsOptionalGuid(guidEl))
                return McpValidationResult.Fail("mcp_invalid_schema", $"{key} 必须是有效 GUID 或 null。");
        }
        if (TryProp(obj, "modelId", out JsonElement modelEl) &&
            (modelEl.ValueKind != JsonValueKind.String || !IsSafeShortText(modelEl.GetString(), 160, allowEmpty: true)))
            return McpValidationResult.Fail("mcp_invalid_schema", "modelId 格式无效。");
        if (TryProp(obj, "textureKinds", out JsonElement kindsEl))
        {
            if (kindsEl.ValueKind != JsonValueKind.Array || kindsEl.GetArrayLength() is < 1 or > 3 ||
                kindsEl.EnumerateArray().Any(kind => kind.ValueKind != JsonValueKind.String ||
                    kind.GetString() is not ("baseColor" or "normal" or "roughness")))
                return McpValidationResult.Fail("mcp_invalid_schema", "textureKinds 仅支持 baseColor、normal、roughness。");
        }
        if (TryProp(obj, "referenceAssetIds", out JsonElement refsEl))
        {
            if (refsEl.ValueKind != JsonValueKind.Array || refsEl.GetArrayLength() > 8 ||
                refsEl.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out Guid id) || id == Guid.Empty))
                return McpValidationResult.Fail("mcp_invalid_schema", "referenceAssetIds 必须是最多 8 个有效 GUID。");
        }
        if (TryProp(obj, "textureAssets", out JsonElement texturesEl))
        {
            if (texturesEl.ValueKind != JsonValueKind.Array || texturesEl.GetArrayLength() is < 1 or > 3)
                return McpValidationResult.Fail("mcp_invalid_schema", "textureAssets 必须包含 1 到 3 张贴图。");
            foreach (JsonElement texture in texturesEl.EnumerateArray())
            {
                if (texture.ValueKind != JsonValueKind.Object)
                    return McpValidationResult.Fail("mcp_invalid_schema", "textureAssets 条目必须是对象。");
                McpValidationResult tKeys = ValidateKeys(texture, ["kind", "assetId"]);
                if (!tKeys.Valid) return tKeys;
                if (!TryProp(texture, "kind", out JsonElement kindEl) || kindEl.ValueKind != JsonValueKind.String ||
                    kindEl.GetString() is not ("baseColor" or "normal" or "roughness") ||
                    !TryRequiredGuid(texture, "assetId", out _))
                    return McpValidationResult.Fail("mcp_invalid_schema", "textureAssets 需要合法 kind 与 assetId。");
            }
        }
        McpValidationResult common = ValidateBlenderOutputOptions(obj);
        return common.Valid ? McpValidationResult.Ok : common;
    }

    private static McpValidationResult ValidateBlenderOutputOptions(JsonElement obj)
    {
        if (TryProp(obj, "exportFormat", out JsonElement fmtEl) &&
            (fmtEl.ValueKind != JsonValueKind.String || !BlenderModelingCatalog.IsValidExportFormat(fmtEl.GetString())))
            return McpValidationResult.Fail("mcp_invalid_schema", "exportFormat 必须是 glb 或 fbx。");
        foreach ((string key, string extension) in new[] { ("blendRelativePath", ".blend"), ("exportRelativePath", ".") })
        {
            if (!TryProp(obj, key, out JsonElement pathEl) || pathEl.ValueKind == JsonValueKind.Null) continue;
            if (pathEl.ValueKind != JsonValueKind.String || !IsSafeRelativeFileRef(pathEl.GetString()))
                return McpValidationResult.Fail("mcp_path_traversal_blocked", $"{key} 必须是项目内合法相对路径。");
            if (key == "blendRelativePath" && !pathEl.GetString()!.Trim().EndsWith(".blend", StringComparison.OrdinalIgnoreCase))
                return McpValidationResult.Fail("mcp_invalid_schema", "blendRelativePath 必须以 .blend 结尾。");
        }
        foreach (string key in new[] { "overwriteExisting", "renderPreview" })
        {
            if (TryProp(obj, key, out JsonElement flag) && flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return McpValidationResult.Fail("mcp_invalid_schema", $"{key} 必须是布尔值。");
        }
        if (TryProp(obj, "resultTitle", out JsonElement titleEl) &&
            (titleEl.ValueKind != JsonValueKind.String || !IsSafeShortText(titleEl.GetString(), 100)))
            return McpValidationResult.Fail("mcp_invalid_schema", "resultTitle 格式无效。");
        return McpValidationResult.Ok;
    }

    private static bool IsFiniteTriple(JsonElement el, bool positive) =>
        el.ValueKind == JsonValueKind.Array && el.GetArrayLength() == 3 &&
        el.EnumerateArray().All(value => TryDouble(value, out double number) && double.IsFinite(number) &&
            Math.Abs(number) <= 1_000_000 && (!positive || number is > 0.0001 and <= 1000));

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
            McpValidationResult gKeys = ValidateKeys(genEl, ["category", "channel", "providerId", "model", "count", "parameters"]);
            if (!gKeys.Valid) return gKeys;
            if (TryProp(genEl, "category", out JsonElement catEl) &&
                (catEl.ValueKind != JsonValueKind.String || !AllowedGeneratorCategories.Contains(catEl.GetString(), StringComparer.Ordinal)))
                return McpValidationResult.Fail("mcp_invalid_schema", "generator.category 必须是 image、model 或 video。");
            if (TryProp(genEl, "channel", out JsonElement chEl) &&
                (chEl.ValueKind != JsonValueKind.String || chEl.GetString() != "provider"))
                return McpValidationResult.Fail("mcp_invalid_schema", "generator.channel 只能使用 provider，本地模拟渠道已移除。");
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
            "Read the bound Apeiform project overview: canvases, active canvas revision, node/edge counts, and selected node IDs.",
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
            "List nodes on the bound project canvas with id, kind, title, coordinates, size, Agent task summary, and whether each node is user-owned or agent-created.",
            "L0",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "properties": {
                "canvasId": { "type": "string" },
                "kind": { "type": "string", "enum": ["text","asset","generator","group","multiview","keyframe-pair","agent","task-output","director"] },
                "selectedOnly": { "type": "boolean" },
                "limit": { "type": "integer", "minimum": 1, "maximum": 500 }
              }
            }
            """)),
        new(
            "apeiform_get_node_detail",
            "Get full details of one canvas node by nodeId, including text, generator parameters, Agent task fields, and connected edges.",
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
            "Create 1 to 24 nodes (text, image/model/video asset, generator, group, multiview, keyframe-pair) and optional edges in a single atomic batch. All changes are audited and one-click undoable.",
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
                      "kind": { "type": "string", "enum": ["text","asset","generator","group","multiview","keyframe-pair"] },
                      "title": { "type": "string", "maxLength": 160 },
                      "text": { "type": "string", "maxLength": 8000 },
                      "textRole": { "type": "string", "enum": ["normal","positive","negative"] },
                      "x": { "type": "number" },
                      "y": { "type": "number" },
                      "width": { "type": "number", "minimum": 80, "maximum": 4000 },
                      "height": { "type": "number", "minimum": 80, "maximum": 4000 },
                      "groupId": { "type": "string" },
                      "groupRefKey": { "type": "string" },
                      "assetId": { "type": "string" },
                      "generator": {
                        "type": "object",
                        "additionalProperties": false,
                        "properties": {
                          "category": { "type": "string", "enum": ["image","model","video"] },
                          "channel": { "type": "string", "enum": ["provider"] },
                          "providerId": { "type": "string" },
                          "model": { "type": "string" },
                          "count": { "type": "integer", "minimum": 1, "maximum": 8 },
                          "parameters": { "type": "string", "maxLength": 4000 }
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
                      "kind": { "type": "string", "enum": ["workflow","reference","text","generator"] }
                    }
                  }
                }
              }
            }
            """)),
        new(
            "apeiform_update_node",
            "Update an existing canvas node's title, text, position, size, or generator parameters.",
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
                "generator": {
                  "type": "object",
                  "additionalProperties": false,
                  "properties": {
                    "category": { "type": "string", "enum": ["image","model","video"] },
                    "channel": { "type": "string", "enum": ["provider"] },
                    "providerId": { "type": "string" },
                    "model": { "type": "string" },
                    "count": { "type": "integer", "minimum": 1, "maximum": 8 },
                    "parameters": { "type": "string", "maxLength": 4000 }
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
            "Add explicit edges (workflow/reference/text/generator) between existing canvas nodes.",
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
                      "kind": { "type": "string", "enum": ["workflow","reference","text","generator"] }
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
                      "kind": { "type": "string", "enum": ["workflow","reference","text","generator"] }
                    }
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
                "agentNodeId": { "type": ["string","null"], "description": "Optional Agent canvas node. When present, the generated model node is created and linked from this Agent node in the same undoable turn." },
                "resultTitle": { "type": ["string","null"], "maxLength": 100 },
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
            "apeiform_blender_model_items",
            "Queue and model 1 to 8 Manifest modules sequentially in Blender 5.2, one at a time, creating one connected model node per successful module. Each failed module is retried once by default without blocking the remaining queue; per-item success, attempts, errors, task IDs, exported asset IDs, and export paths are returned. Existing-file overwrites and confirmed items keep the same L2 permission-card boundary as single-item modeling.",
            "L1",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["manifestId","items"],
              "properties": {
                "canvasId": { "type": "string" },
                "manifestPath": { "type": "string" },
                "manifestId": { "type": "string" },
                "agentNodeId": { "type": ["string","null"] },
                "exportFormat": { "type": "string", "enum": ["glb","fbx"] },
                "overwriteExisting": { "type": "boolean" },
                "renderPreview": { "type": "boolean" },
                "writeBackManifest": { "type": "boolean" },
                "retryFailed": { "type": "boolean" },
                "items": {
                  "type": "array",
                  "minItems": 1,
                  "maxItems": 8,
                  "items": {
                    "type": "object",
                    "additionalProperties": false,
                    "required": ["templateType"],
                    "properties": {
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
                      "resultTitle": { "type": ["string","null"], "maxLength": 100 }
                    }
                  }
                }
              }
            }
            """)),
        new(
            "apeiform_blender_assemble_models",
            "Assemble multiple existing project model assets in isolated headless Blender using per-part position/rotation/scale transforms, preserve imported hierarchy, export GLB/FBX, render a preview, import the result into the project asset library, and optionally create and connect a model result node with AgentResult to an Agent node.",
            "L1",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["parts"],
              "properties": {
                "canvasId": { "type": "string" },
                "agentNodeId": { "type": ["string","null"] },
                "agentRunId": { "type": ["string","null"] },
                "parts": {
                  "type": "array",
                  "minItems": 2,
                  "maxItems": 32,
                  "items": {
                    "type": "object",
                    "additionalProperties": false,
                    "required": ["assetId","position","rotationDeg","scale"],
                    "properties": {
                      "assetId": { "type": "string" },
                      "position": { "type": "array", "minItems": 3, "maxItems": 3, "items": { "type": "number" } },
                      "rotationDeg": { "type": "array", "minItems": 3, "maxItems": 3, "items": { "type": "number" } },
                      "scale": { "type": "array", "minItems": 3, "maxItems": 3, "items": { "type": "number", "exclusiveMinimum": 0 } }
                    }
                  }
                },
                "referenceNote": { "type": ["string","null"], "maxLength": 2000 },
                "exportFormat": { "type": "string", "enum": ["glb","fbx"] },
                "blendRelativePath": { "type": ["string","null"] },
                "exportRelativePath": { "type": ["string","null"] },
                "overwriteExisting": { "type": "boolean" },
                "renderPreview": { "type": "boolean" },
                "resultTitle": { "type": ["string","null"], "maxLength": 100 },
                "gridUnitMeters": { "type": "number", "exclusiveMinimum": 0, "maximum": 100 },
                "snapToGrid": { "type": "boolean" },
                "alignToGround": { "type": "boolean" }
              }
            }
            """)),
        new(
            "apeiform_blender_apply_materials",
            "Create PBR material textures through the configured image generation provider when textureAssets are omitted (at least baseColor; normal/roughness optional), import texture assets, bind them to a source model in isolated headless Blender, export GLB/FBX, render a preview, import the result into the project asset library, create texture image nodes plus a model result node with AgentResult, and connect them to an Agent node.",
            "L2",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["sourceModelAssetId","prompt"],
              "properties": {
                "canvasId": { "type": "string" },
                "agentNodeId": { "type": ["string","null"] },
                "agentRunId": { "type": ["string","null"] },
                "sourceModelAssetId": { "type": "string" },
                "prompt": { "type": "string", "minLength": 1, "maxLength": 4000 },
                "providerId": { "type": ["string","null"] },
                "modelId": { "type": ["string","null"], "maxLength": 160 },
                "textureKinds": { "type": "array", "minItems": 1, "maxItems": 3, "items": { "type": "string", "enum": ["baseColor","normal","roughness"] } },
                "referenceAssetIds": { "type": "array", "maxItems": 8, "items": { "type": "string" } },
                "textureAssets": {
                  "type": "array",
                  "minItems": 1,
                  "maxItems": 3,
                  "items": {
                    "type": "object",
                    "additionalProperties": false,
                    "required": ["kind","assetId"],
                    "properties": {
                      "kind": { "type": "string", "enum": ["baseColor","normal","roughness"] },
                      "assetId": { "type": "string" }
                    }
                  }
                },
                "exportFormat": { "type": "string", "enum": ["glb","fbx"] },
                "blendRelativePath": { "type": ["string","null"] },
                "exportRelativePath": { "type": ["string","null"] },
                "overwriteExisting": { "type": "boolean" },
                "renderPreview": { "type": "boolean" },
                "resultTitle": { "type": ["string","null"], "maxLength": 100 }
              }
            }
            """)),
        new(
            "apeiform_blender_acceptance_export",
            "Import an assembled project model into isolated headless Blender, organize it in an Apeiform_Acceptance collection, export GLB and FBX, render a preview PNG, pack textures, save a .blend file, verify every staged artifact, import the GLB and preview into the project, and create a connected acceptance model node whose AgentResult records all export paths.",
            "L1",
            Schema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["sourceModelAssetId"],
              "properties": {
                "canvasId": { "type": "string" },
                "manifestPath": { "type": "string" },
                "agentNodeId": { "type": ["string","null"] },
                "agentRunId": { "type": ["string","null"] },
                "sourceModelAssetId": { "type": "string" },
                "overwriteExisting": { "type": "boolean" },
                "renderPreview": { "type": "boolean" },
                "resultTitle": { "type": ["string","null"], "maxLength": 100 }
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
