using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Apeiform.Contracts;

namespace Apeiform.Storage;

public sealed partial class ProjectStore
{
    private const int ManifestExportSchemaVersion = 1;
    private const int MaxImportJsonBytes = 2 * 1024 * 1024;
    private const int MaxManifestItemsPerImport = 500;
    private const int MaxAuditNoteChars = 1000;
    private static readonly Regex ItemCodeRegex = new("^[ABM][0-9]{2,4}$", RegexOptions.Compiled);
    private static readonly Regex RedactBearerRegex = new(@"Bearer\s+[A-Za-z0-9._\-~+/=]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RedactKeyTokenRegex = new(@"\b(?:sk-[A-Za-z0-9_\-]{12,}|AIza[0-9A-Za-z_\-]{20,})\b", RegexOptions.Compiled);
    private static readonly Regex RedactKeyValueRegex = new(@"(api[_-]?key|token|secret|authorization)\s*[:=]\s*[^\s,;""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static void CreateManifestTables(SqliteDatabase database) => database.Execute("""
        CREATE TABLE IF NOT EXISTS modular_manifest(
            id TEXT PRIMARY KEY,
            canvas_id TEXT REFERENCES canvas(id) ON DELETE SET NULL,
            name TEXT NOT NULL,
            revision INTEGER NOT NULL CHECK(revision >= 0),
            grid_unit_meters REAL NOT NULL DEFAULT 0.25,
            coordinate_preset TEXT NOT NULL DEFAULT 'blender',
            notes TEXT,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        ) STRICT;
        CREATE INDEX IF NOT EXISTS modular_manifest_updated ON modular_manifest(updated_at DESC);

        CREATE TABLE IF NOT EXISTS manifest_item(
            id TEXT PRIMARY KEY,
            manifest_id TEXT NOT NULL REFERENCES modular_manifest(id) ON DELETE CASCADE,
            revision INTEGER NOT NULL DEFAULT 0 CHECK(revision >= 0),
            code TEXT NOT NULL UNIQUE,
            name TEXT NOT NULL,
            category TEXT NOT NULL,
            sub_category TEXT,
            dim_length REAL NOT NULL,
            dim_width REAL NOT NULL,
            dim_height REAL NOT NULL,
            dim_unit TEXT NOT NULL,
            pivot_json TEXT NOT NULL,
            material_slots_json TEXT NOT NULL,
            source_json TEXT NOT NULL,
            status TEXT NOT NULL,
            depends_on_json TEXT NOT NULL,
            transform_json TEXT NOT NULL,
            linked_node_ids_json TEXT NOT NULL,
            asset_id TEXT REFERENCES asset(id) ON DELETE SET NULL,
            file_refs_json TEXT NOT NULL,
            notes TEXT,
            last_modified_by TEXT NOT NULL DEFAULT 'ui',
            pending_approval INTEGER NOT NULL DEFAULT 0,
            previous_approved_status TEXT,
            pending_approval_note TEXT,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        ) STRICT;
        CREATE INDEX IF NOT EXISTS manifest_item_manifest ON manifest_item(manifest_id, code);

        CREATE TABLE IF NOT EXISTS manifest_audit_log(
            id TEXT PRIMARY KEY,
            manifest_id TEXT,
            manifest_name_snapshot TEXT,
            item_id TEXT,
            item_code TEXT,
            gate_node_id TEXT,
            action TEXT NOT NULL,
            actor_source TEXT NOT NULL,
            from_status TEXT,
            to_status TEXT,
            note TEXT,
            request_digest TEXT,
            created_at TEXT NOT NULL
        ) STRICT;
        CREATE INDEX IF NOT EXISTS manifest_audit_manifest ON manifest_audit_log(manifest_id, created_at DESC);
        CREATE INDEX IF NOT EXISTS manifest_audit_gate ON manifest_audit_log(gate_node_id, created_at DESC);
        """);

    private static void MigrateAuditLogToAppendOnly(SqliteDatabase database)
    {
        database.Execute("""
            ALTER TABLE manifest_audit_log RENAME TO manifest_audit_log_v5;
            CREATE TABLE manifest_audit_log(
                id TEXT PRIMARY KEY,
                manifest_id TEXT,
                manifest_name_snapshot TEXT,
                item_id TEXT,
                item_code TEXT,
                gate_node_id TEXT,
                action TEXT NOT NULL,
                actor_source TEXT NOT NULL,
                from_status TEXT,
                to_status TEXT,
                note TEXT,
                request_digest TEXT,
                created_at TEXT NOT NULL
            ) STRICT;
            INSERT INTO manifest_audit_log(
                id, manifest_id, manifest_name_snapshot, item_id, item_code, gate_node_id,
                action, actor_source, from_status, to_status, note, request_digest, created_at
            )
            SELECT
                a.id, a.manifest_id, m.name, a.item_id, a.item_code, a.gate_node_id,
                a.action, a.actor_source, a.from_status, a.to_status, a.note, NULL, a.created_at
            FROM manifest_audit_log_v5 AS a
            LEFT JOIN modular_manifest AS m ON m.id = a.manifest_id;
            DROP TABLE manifest_audit_log_v5;
            CREATE INDEX IF NOT EXISTS manifest_audit_manifest ON manifest_audit_log(manifest_id, created_at DESC);
            CREATE INDEX IF NOT EXISTS manifest_audit_gate ON manifest_audit_log(gate_node_id, created_at DESC);
            """);
    }

    private const string ReadManifestHeaderSql =
        "SELECT id, canvas_id, name, revision, grid_unit_meters, coordinate_preset, notes, created_at, updated_at FROM modular_manifest";

    private const string ReadManifestItemSql =
        """
        SELECT id, manifest_id, revision, code, name, category, sub_category,
               dim_length, dim_width, dim_height, dim_unit,
               pivot_json, material_slots_json, source_json, status,
               depends_on_json, transform_json, linked_node_ids_json,
               asset_id, file_refs_json, notes,
               last_modified_by, pending_approval, previous_approved_status, pending_approval_note,
               created_at, updated_at
        FROM manifest_item
        """;

    private const string ReadManifestAuditSql =
        "SELECT id, manifest_id, manifest_name_snapshot, item_id, item_code, gate_node_id, action, actor_source, from_status, to_status, note, created_at FROM manifest_audit_log";

    public ManifestSummary[] ListManifests() => InProject(() =>
    {
        List<ManifestHeaderRow> headers = database.Query(
            ReadManifestHeaderSql + " ORDER BY updated_at DESC, rowid DESC",
            ReadManifestHeaderRow);
        if (headers.Count == 0)
            return [];

        List<ManifestItem> allItems = database.Query(ReadManifestItemSql + " ORDER BY code ASC", ReadManifestItemRow);
        Dictionary<Guid, List<ManifestItem>> byManifest = allItems
            .GroupBy(i => i.ManifestId)
            .ToDictionary(g => g.Key, g => g.ToList());

        return headers.Select(h => BuildManifestSummary(h, byManifest.GetValueOrDefault(h.Id) ?? [])).ToArray();
    });

    /// <summary>
    /// Lists only the manifests bound to <paramref name="canvasId"/>. Manifests without a canvas owner
    /// (legacy / orphaned rows) are NEVER returned to scoped (agent) callers: they fail closed.
    /// </summary>
    public ManifestSummary[] ListManifestsForCanvas(Guid canvasId) => InProject(() =>
    {
        RequireTaskCanvas(canvasId);
        List<ManifestHeaderRow> headers = database.Query(
            ReadManifestHeaderSql + " WHERE canvas_id=? ORDER BY updated_at DESC, rowid DESC",
            ReadManifestHeaderRow, Id(canvasId));
        if (headers.Count == 0)
            return [];

        List<ManifestItem> allItems = database.Query(
            ReadManifestItemSql + " WHERE manifest_id IN (SELECT id FROM modular_manifest WHERE canvas_id=?) ORDER BY code ASC",
            ReadManifestItemRow, Id(canvasId));
        Dictionary<Guid, List<ManifestItem>> byManifest = allItems
            .GroupBy(i => i.ManifestId)
            .ToDictionary(g => g.Key, g => g.ToList());

        return headers.Select(h => BuildManifestSummary(h, byManifest.GetValueOrDefault(h.Id) ?? [])).ToArray();
    });

    /// <summary>
    /// Returns the manifest only when it exists AND is bound to <paramref name="canvasId"/>.
    /// A manifest owned by another canvas (or with no canvas owner) is reported as missing to the caller.
    /// </summary>
    public ManifestDocument? GetManifestForCanvas(Guid manifestId, Guid canvasId) => InProject(() =>
    {
        if (manifestId == Guid.Empty)
            return null;
        RequireTaskCanvas(canvasId);
        ManifestHeaderRow? header = database.Query(
            ReadManifestHeaderSql + " WHERE id=? AND canvas_id=?",
            ReadManifestHeaderRow, Id(manifestId), Id(canvasId)).SingleOrDefault();
        if (header is null)
            return null;
        return BuildManifestDocument(header);
    });

    /// <summary>
    /// Throws unless <paramref name="manifestId"/> is owned by exactly <paramref name="canvasId"/>.
    /// Used by every agent-side manifest write path so a grant can never mutate another canvas' manifest.
    /// </summary>
    public void RequireManifestOwnedByCanvas(Guid manifestId, Guid canvasId) => InProject(() =>
    {
        RequireTaskCanvas(canvasId);
        if (manifestId != Guid.Empty &&
            database.Query(
                "SELECT 1 FROM modular_manifest WHERE id=? AND canvas_id=?",
                row => row.Integer(0), Id(manifestId), Id(canvasId)).Count == 1)
        {
            return true;
        }
        throw new ProjectException(
            "mcp_canvas_mismatch",
            "指定的资产清单不属于当前授权画布（或没有画布归属），跨画布清单访问已拒绝。");
    });

    /// <summary>
    /// Validates that EVERY Manifest reference carried by the graph (manifest nodes, workflow stages, confirmation
    /// gates) belongs to <paramref name="canvasId"/>. A reference to another canvas' manifest — or to a manifest with
    /// no canvas owner — is rejected with `mcp_canvas_mismatch`. Pre-existing references on the canvas that already
    /// violate the rule are reported too (fail closed), so an agent can never persist a cross-canvas reference.
    /// </summary>
    public void ValidateGraphManifestOwnership(Guid canvasId, CanvasGraph graph, IEnumerable<Guid>? pendingManifestIds = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        RequireTaskCanvas(canvasId);
        HashSet<Guid> pending = (pendingManifestIds ?? []).ToHashSet();
        var referenced = new Dictionary<Guid, string>();
        foreach (CanvasNode node in graph.Nodes)
        {
            if (node.Manifest is { } m && !pending.Contains(m.ManifestId))
                referenced[m.ManifestId] = $"清单节点 {node.Title ?? node.Id.ToString("N")[..8]}";
            if (node.Stage?.ManifestId is Guid sm && !pending.Contains(sm))
                referenced[sm] = $"阶段节点 {node.Title ?? node.Id.ToString("N")[..8]}";
            if (node.Gate?.ManifestId is Guid gm && !pending.Contains(gm))
                referenced[gm] = $"确认门 {node.Title ?? node.Id.ToString("N")[..8]}";
        }

        foreach ((Guid manifestId, string owner) in referenced)
        {
            bool owned = manifestId != Guid.Empty && database.Query(
                "SELECT 1 FROM modular_manifest WHERE id=? AND canvas_id=?",
                row => row.Integer(0), Id(manifestId), Id(canvasId)).Count == 1;
            if (!owned)
            {
                throw new ProjectException(
                    "mcp_canvas_mismatch",
                    $"{owner} 引用的资产清单 {manifestId:D} 不属于当前授权画布（或没有画布归属），跨画布清单引用已拒绝。");
            }
        }
    }

    public ManifestDocument? GetManifest(Guid manifestId) => InProject(() =>
    {
        if (manifestId == Guid.Empty)
            return null;
        ManifestHeaderRow? header = database.Query(
            ReadManifestHeaderSql + " WHERE id=?",
            ReadManifestHeaderRow, Id(manifestId)).SingleOrDefault();
        if (header is null)
            return null;
        return BuildManifestDocument(header);
    });

    public ManifestDocument CreateManifest(
        string name,
        Guid? canvasId = null,
        double gridUnitMeters = 0.25,
        string coordinatePreset = "blender",
        string? notes = null,
        string source = "ui") => InProject(() =>
    {
        string actor = NormalizeCallerSource(source);
        string cleanName = NormalizeName(name);
        double cleanGrid = ValidateGridUnit(gridUnitMeters);
        string cleanPreset = NormalizeCoordinatePreset(coordinatePreset);
        string? cleanNotes = NormalizeOptionalNote(notes, 2000);
        if (canvasId is Guid cid)
            RequireTaskCanvas(cid);

        Guid manifestId = Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowText = FormatTimestamp(now);

        WriteTransaction(() =>
        {
            database.Execute(
                """
                INSERT INTO modular_manifest(
                    id, canvas_id, name, revision, grid_unit_meters, coordinate_preset, notes, created_at, updated_at
                ) VALUES(?, ?, ?, 0, ?, ?, ?, ?, ?)
                """,
                Id(manifestId), canvasId is Guid c ? Id(c) : null, cleanName,
                cleanGrid, cleanPreset, cleanNotes, nowText, nowText);

            InsertAuditRow(manifestId, cleanName, null, null, null, "manifest_create", actor, null, null,
                $"创建资产清单「{cleanName}」", nowText);
        });

        return GetManifest(manifestId)!;
    });

    public ManifestDocument UpdateManifestMetadata(
        Guid manifestId,
        long expectedRevision,
        string name,
        double gridUnitMeters = 0.25,
        string coordinatePreset = "blender",
        string? notes = null,
        string source = "ui") => InProject(() =>
    {
        string actor = NormalizeCallerSource(source);
        string cleanName = NormalizeName(name);
        double cleanGrid = ValidateGridUnit(gridUnitMeters);
        string cleanPreset = NormalizeCoordinatePreset(coordinatePreset);
        string? cleanNotes = NormalizeOptionalNote(notes, 2000);

        WriteTransaction(() =>
        {
            ManifestHeaderRow current = RequireManifestHeader(manifestId);
            if (current.Revision != expectedRevision)
                throw new ProjectException("revision_conflict", "资产清单已有更新版本，请刷新后重试。", true);

            string nowText = FormatTimestamp(DateTimeOffset.UtcNow);
            int changed = database.ExecuteChanges(
                """
                UPDATE modular_manifest
                SET name=?, revision=revision+1, grid_unit_meters=?, coordinate_preset=?, notes=?, updated_at=?
                WHERE id=? AND revision=?
                """,
                cleanName, cleanGrid, cleanPreset, cleanNotes, nowText, Id(manifestId), expectedRevision);
            if (changed != 1)
                throw new ProjectException("revision_conflict", "资产清单已有更新版本，请刷新后重试。", true);

            InsertAuditRow(manifestId, cleanName, null, null, null, "manifest_update", actor, null, null,
                $"更新清单属性（{cleanName}，模数 {cleanGrid}m，预设 {cleanPreset}）", nowText);
        });

        return GetManifest(manifestId)!;
    });

    public bool DeleteManifest(Guid manifestId, string source = "ui") => InProject(() =>
    {
        string actor = NormalizeCallerSource(source);
        if (manifestId == Guid.Empty)
            return false;

        bool existed = false;
        WriteTransaction(() =>
        {
            ManifestHeaderRow? header = database.Query(
                ReadManifestHeaderSql + " WHERE id=?",
                ReadManifestHeaderRow, Id(manifestId)).SingleOrDefault();
            if (header is null)
                return;

            if (actor == "agent")
            {
                long confirmedCount = database.Query(
                    "SELECT COUNT(1) FROM manifest_item WHERE manifest_id=? AND status IN ('approved','assembled','exported')",
                    row => row.Integer(0), Id(manifestId)).Single();
                if (confirmedCount > 0)
                    throw new ProjectException("agent_delete_confirmed_forbidden", "Agent 不允许删除包含已确认条目的资产清单。");
            }

            long itemCount = database.Query(
                "SELECT COUNT(1) FROM manifest_item WHERE manifest_id=?",
                row => row.Integer(0), Id(manifestId)).Single();
            string nowText = FormatTimestamp(DateTimeOffset.UtcNow);

            existed = true;
            // Append-only audit log: manifest_audit_log has NO ON DELETE CASCADE, so deleting the manifest preserves full history.
            InsertAuditRow(manifestId, header.Name, null, null, null, "manifest_delete", actor, null, null,
                $"删除资产清单「{header.Name}」（共移除 {itemCount} 个条目，历史留痕已保留）", nowText);
            database.Execute("DELETE FROM modular_manifest WHERE id=?", Id(manifestId));
        });
        return existed;
    });

    public string GetNextManifestItemCode(string category) => InProject(() =>
    {
        string cleanCategory = NormalizeCategory(category);
        HashSet<string> allCodes = QueryAllProjectItemCodes();
        return ComputeNextCode(cleanCategory, allCodes);
    });

    public ManifestItemDetail GetManifestItemDetail(Guid manifestId, Guid itemId) => InProject(() =>
    {
        RequireManifestHeader(manifestId);
        ManifestItem item = RequireManifestItem(manifestId, itemId);
        List<ManifestItem> siblings = QueryManifestItems(manifestId);
        string[] dependents = FindDependentSiblings(siblings, item)
            .Select(s => s.Code)
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToArray();
        ManifestAuditEntry[] audit = database.Query(
            ReadManifestAuditSql + " WHERE manifest_id=? AND (item_id=? OR item_code=?) ORDER BY created_at DESC, rowid DESC LIMIT 50",
            ReadManifestAuditRow, Id(manifestId), Id(itemId), item.Code).ToArray();
        return new ManifestItemDetail(item, dependents, audit);
    });

    public ManifestItem CreateManifestItem(
        Guid manifestId,
        ManifestItemInput input,
        string source = "ui",
        string? changeNote = null) => InProject(() =>
    {
        ArgumentNullException.ThrowIfNull(input);
        string actor = NormalizeCallerSource(source);
        Guid newId = Guid.Empty;
        WriteTransaction(() =>
        {
            newId = CreateManifestItemInTransaction(manifestId, input, actor, changeNote);
        });
        return RequireManifestItem(manifestId, newId);
    });

    internal Guid CreateManifestItemInTransaction(
        Guid manifestId,
        ManifestItemInput input,
        string actor,
        string? changeNote = null)
    {
        Guid newId = Guid.NewGuid();
        ManifestHeaderRow header = RequireManifestHeader(manifestId);
        HashSet<string> projectCodes = QueryAllProjectItemCodes();
        List<ManifestItem> siblings = QueryManifestItems(manifestId);
        HashSet<Guid> validAssets = QueryAllProjectAssetIds();

        ValidatedItem validated = ValidateAndNormalizeItemInput(
            input,
            existingItem: null,
            projectCodes: projectCodes,
            validAssets: validAssets,
            allowAutoCode: true);

        ValidateManifestDependencies(siblings, candidateItemId: newId, candidateCode: validated.Code,
            candidateDependsOn: validated.DependsOnCodes, candidateMaterialSlots: validated.MaterialSlots);

        string effectiveStatus = validated.Status;
        bool pendingApproval = false;
        string? pendingNote = null;
        string auditAction = "item_create";
        string? auditNote = NormalizeOptionalNote(changeNote, MaxAuditNoteChars);

        if (actor == "agent" && ManifestCatalog.IsConfirmedStatus(effectiveStatus))
        {
            effectiveStatus = "review";
            pendingApproval = true;
            pendingNote = auditNote ?? $"Agent 请求创建状态为 {validated.Status} 的条目，已转为待确认等待人工审批。";
            auditAction = "agent_write_pending";
            auditNote = pendingNote;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowText = FormatTimestamp(now);

        InsertItemRow(newId, manifestId, validated, effectiveStatus, actor, pendingApproval, null, pendingNote, nowText, nowText);
        BumpManifestRevision(manifestId, header.Revision, nowText);
        InsertAuditRow(manifestId, header.Name, newId, validated.Code, null, auditAction, actor, null, effectiveStatus,
            auditNote ?? $"新增条目 {validated.Code} {validated.Name}", nowText);
        return newId;
    }

    public ManifestItem UpdateManifestItem(
        Guid manifestId,
        Guid itemId,
        long expectedRevision,
        ManifestItemInput input,
        string source = "ui",
        string? changeNote = null) => InProject(() =>
    {
        ArgumentNullException.ThrowIfNull(input);
        string actor = NormalizeCallerSource(source);
        if (expectedRevision < 0)
            throw new ProjectException("revision_conflict", "条目修订号无效，请刷新后重试。", true);

        WriteTransaction(() =>
        {
            UpdateManifestItemInTransaction(manifestId, itemId, expectedRevision, input, actor, changeNote, requireExplicitApprovalIfConfirmed: false);
        });

        return RequireManifestItem(manifestId, itemId);
    });

    internal void UpdateManifestItemInTransaction(
        Guid manifestId,
        Guid itemId,
        long expectedRevision,
        ManifestItemInput input,
        string actor,
        string? changeNote,
        bool requireExplicitApprovalIfConfirmed)
    {
        ManifestHeaderRow header = RequireManifestHeader(manifestId);
        ManifestItem existing = RequireManifestItem(manifestId, itemId);
        if (existing.Revision != expectedRevision)
            throw new ProjectException("revision_conflict", $"条目 {existing.Code} 已被其他操作修改（当前修订 {existing.Revision}，提交修订 {expectedRevision}），请刷新后重试。", true);

        if (requireExplicitApprovalIfConfirmed && ManifestCatalog.IsConfirmedStatus(existing.Status))
            throw new ProjectException("mcp_approval_stale", $"条目 {existing.Code} 已变更为已确认状态（{existing.Status}），需重新走 L2 权限卡审批。");

        HashSet<string> projectCodes = QueryAllProjectItemCodes();
        projectCodes.Remove(existing.Code);

        List<ManifestItem> siblings = QueryManifestItems(manifestId);
        HashSet<Guid> validAssets = QueryAllProjectAssetIds();

        ValidatedItem validated = ValidateAndNormalizeItemInput(
            input,
            existingItem: existing,
            projectCodes: projectCodes,
            validAssets: validAssets,
            allowAutoCode: false);

        bool codeRenamed = !string.Equals(existing.Code, validated.Code, StringComparison.OrdinalIgnoreCase);
        List<ManifestItem> effectiveSiblings = siblings;
        List<ManifestItem> siblingsToRemap = [];
        if (codeRenamed)
        {
            effectiveSiblings = new List<ManifestItem>(siblings.Count);
            foreach (ManifestItem sib in siblings)
            {
                if (sib.ItemId == existing.ItemId)
                {
                    effectiveSiblings.Add(sib);
                    continue;
                }
                bool hasDep = sib.DependsOnCodes.Contains(existing.Code, StringComparer.OrdinalIgnoreCase);
                bool hasSlotLink = sib.MaterialSlots.Any(s => string.Equals(s.LinkedCode, existing.Code, StringComparison.OrdinalIgnoreCase));
                if (!hasDep && !hasSlotLink)
                {
                    effectiveSiblings.Add(sib);
                    continue;
                }
                string[] remappedDeps = sib.DependsOnCodes
                    .Select(c => string.Equals(c, existing.Code, StringComparison.OrdinalIgnoreCase) ? validated.Code : c)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                ManifestMaterialSlot[] remappedSlots = sib.MaterialSlots
                    .Select(s => string.Equals(s.LinkedCode, existing.Code, StringComparison.OrdinalIgnoreCase)
                        ? s with { LinkedCode = validated.Code }
                        : s)
                    .ToArray();
                ManifestItem updatedSib = sib with { DependsOnCodes = remappedDeps, MaterialSlots = remappedSlots };
                effectiveSiblings.Add(updatedSib);
                siblingsToRemap.Add(updatedSib);
            }
        }

        ValidateManifestDependencies(effectiveSiblings, candidateItemId: existing.ItemId, candidateCode: validated.Code,
            candidateDependsOn: validated.DependsOnCodes, candidateMaterialSlots: validated.MaterialSlots);

        string effectiveStatus = validated.Status;
        bool pendingApproval = existing.PendingApproval;
        string? previousApprovedStatus = existing.PreviousApprovedStatus;
        string? pendingNote = existing.PendingApprovalNote;
        string auditAction = "item_update";
        string? cleanNote = NormalizeOptionalNote(changeNote, MaxAuditNoteChars);

        if (actor == "agent")
        {
            bool wasConfirmed = ManifestCatalog.IsConfirmedStatus(existing.Status);
            bool wantsConfirmed = ManifestCatalog.IsConfirmedStatus(effectiveStatus);
            if (wasConfirmed || wantsConfirmed)
            {
                effectiveStatus = "review";
                pendingApproval = true;
                if (wasConfirmed)
                    previousApprovedStatus = existing.Status;
                pendingNote = cleanNote ?? (wasConfirmed
                    ? $"Agent 修改了已确认条目（原状态：{existing.Status}），已自动转为待确认，等待人工确认门放行。"
                    : $"Agent 请求将条目状态置为 {validated.Status}，已自动转为待确认，等待人工确认。");
                auditAction = "agent_write_pending";
            }
        }
        else if (ManifestCatalog.IsConfirmedStatus(effectiveStatus))
        {
            pendingApproval = false;
            previousApprovedStatus = null;
            pendingNote = null;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowText = FormatTimestamp(now);

        int changed = UpdateItemRow(existing.ItemId, manifestId, expectedRevision, validated, effectiveStatus, actor,
            pendingApproval, previousApprovedStatus, pendingNote, nowText);
        if (changed != 1)
            throw new ProjectException("revision_conflict", $"条目 {existing.Code} 已被并发修改，请刷新后重试。", true);

        foreach (ManifestItem sib in siblingsToRemap)
        {
            int sibChanged = database.ExecuteChanges(
                "UPDATE manifest_item SET depends_on_json=?, material_slots_json=?, revision=revision+1, updated_at=? WHERE id=? AND revision=?",
                JsonSerializer.Serialize(sib.DependsOnCodes, Json),
                JsonSerializer.Serialize(sib.MaterialSlots, Json),
                nowText,
                Id(sib.ItemId),
                sib.Revision);
            if (sibChanged != 1)
                throw new ProjectException("revision_conflict", $"关联条目 {sib.Code} 发生并发冲突，请重试。", true);
        }

        BumpManifestRevision(manifestId, header.Revision, nowText);
        InsertAuditRow(manifestId, header.Name, existing.ItemId, validated.Code, null, auditAction, actor,
            existing.Status, effectiveStatus,
            cleanNote ?? pendingNote ?? $"更新条目 {validated.Code} {validated.Name}", nowText);
    }

    public ManifestItemDeleteResult DeleteManifestItem(
        Guid manifestId,
        Guid itemId,
        long expectedRevision,
        bool detachDependents = false,
        string source = "ui") => InProject(() =>
    {
        string actor = NormalizeCallerSource(source);
        if (expectedRevision < 0)
            throw new ProjectException("revision_conflict", "条目修订号无效，请刷新后重试。", true);

        string deletedCode = string.Empty;
        string[] detachedFrom = [];

        WriteTransaction(() =>
        {
            ManifestHeaderRow header = RequireManifestHeader(manifestId);
            ManifestItem existing = RequireManifestItem(manifestId, itemId);
            if (existing.Revision != expectedRevision)
                throw new ProjectException("revision_conflict", $"条目 {existing.Code} 已被修改（当前修订 {existing.Revision}），请刷新确认后再删除。", true);

            if (actor == "agent" && ManifestCatalog.IsConfirmedStatus(existing.Status))
            {
                throw new ProjectException(
                    "agent_delete_confirmed_forbidden",
                    $"Agent 不允许直接删除已确认条目 {existing.Code}（状态：{existing.Status}）。");
            }

            List<ManifestItem> siblings = QueryManifestItems(manifestId);
            List<ManifestItem> dependents = FindDependentSiblings(siblings, existing)
                .OrderBy(s => s.Code, StringComparer.Ordinal)
                .ToList();

            if (dependents.Count > 0 && !detachDependents)
            {
                string list = string.Join(", ", dependents.Select(d => d.Code));
                throw new ProjectException(
                    "manifest_item_has_dependents",
                    $"条目 {existing.Code} 正被以下条目通过依赖或材质槽引用：{list}。请先移除引用，或确认一并解除后再删除。");
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            string nowText = FormatTimestamp(now);

            if (dependents.Count > 0)
            {
                if (actor == "agent")
                {
                    List<ManifestItem> confirmedDeps = dependents
                        .Where(d => ManifestCatalog.IsConfirmedStatus(d.Status))
                        .ToList();
                    if (confirmedDeps.Count > 0)
                    {
                        string confirmedList = string.Join(", ", confirmedDeps.Select(d => d.Code));
                        throw new ProjectException(
                            "agent_detach_confirmed_forbidden",
                            $"Agent 不允许通过分离依赖/材质槽引用间接修改已确认条目：{confirmedList}。");
                    }
                }

                detachedFrom = dependents.Select(d => d.Code).ToArray();
                foreach (ManifestItem dep in dependents)
                {
                    string[] nextDeps = dep.DependsOnCodes
                        .Where(c => !string.Equals(c, existing.Code, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    ManifestMaterialSlot[] nextSlots = dep.MaterialSlots
                        .Select(s => string.Equals(s.LinkedCode, existing.Code, StringComparison.OrdinalIgnoreCase)
                            ? s with { LinkedCode = null }
                            : s)
                        .ToArray();
                    int depChanged = database.ExecuteChanges(
                        "UPDATE manifest_item SET depends_on_json=?, material_slots_json=?, revision=revision+1, updated_at=? WHERE id=? AND revision=?",
                        JsonSerializer.Serialize(nextDeps, Json),
                        JsonSerializer.Serialize(nextSlots, Json),
                        nowText,
                        Id(dep.ItemId),
                        dep.Revision);
                    if (depChanged != 1)
                        throw new ProjectException("revision_conflict", $"关联条目 {dep.Code} 发生并发修改，请重试。", true);

                    InsertAuditRow(
                        manifestId,
                        header.Name,
                        dep.ItemId,
                        dep.Code,
                        null,
                        "item_detach_ref",
                        actor,
                        dep.Status,
                        dep.Status,
                        $"因删除条目 {existing.Code}（{existing.Name}），已自动解除对 {existing.Code} 的依赖/材质槽引用",
                        nowText);
                }
            }

            int deletedRows = database.ExecuteChanges(
                "DELETE FROM manifest_item WHERE id=? AND manifest_id=? AND revision=?",
                Id(existing.ItemId), Id(manifestId), expectedRevision);
            if (deletedRows != 1)
                throw new ProjectException("revision_conflict", $"条目 {existing.Code} 发生并发冲突，删除已中止。", true);

            BumpManifestRevision(manifestId, header.Revision, nowText);

            string note = detachedFrom.Length > 0
                ? $"删除条目 {existing.Code}（{existing.Name}），并已从以下条目解除依赖/材质槽引用：{string.Join(", ", detachedFrom)}"
                : $"删除条目 {existing.Code}（{existing.Name}）";
            InsertAuditRow(manifestId, header.Name, existing.ItemId, existing.Code, null, "item_delete", actor, existing.Status, null, note, nowText);
            deletedCode = existing.Code;
        });

        return new ManifestItemDeleteResult(true, deletedCode, detachedFrom);
    });

    public ManifestItem DecideManifestItem(
        Guid manifestId,
        Guid itemId,
        long expectedRevision,
        string expectedContentSha256,
        string decision,
        string? note = null,
        string? targetStatus = null,
        string source = "ui") => InProject(() =>
    {
        string actor = NormalizeCallerSource(source);
        if (actor != "ui")
            throw new ProjectException("agent_approval_forbidden", "人工确认/退回只能由经验证的 UI 通道执行，不允许 Agent 自行审批。");

        string cleanDecision = (decision ?? string.Empty).Trim().ToLowerInvariant();
        if (cleanDecision is not ("approve" or "reject"))
            throw InvalidManifest("决策类型必须为 approve 或 reject。");
        if (expectedRevision < 0 || string.IsNullOrWhiteSpace(expectedContentSha256))
            throw new ProjectException("approval_stale", "审批请求缺少有效的条目修订号或内容哈希，请刷新后重新审阅。", true);

        string? cleanNote = NormalizeOptionalNote(note, MaxAuditNoteChars);

        WriteTransaction(() =>
        {
            ManifestHeaderRow header = RequireManifestHeader(manifestId);
            ManifestItem existing = RequireManifestItem(manifestId, itemId);

            if (existing.Revision != expectedRevision ||
                !string.Equals(existing.ContentSha256, expectedContentSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new ProjectException(
                    "approval_stale",
                    $"条目 {existing.Code} 在审批期间已被修改（当前修订 {existing.Revision}），审批已拒绝，请刷新重新审阅。",
                    true);
            }

            string nextStatus;
            string action;
            if (cleanDecision == "approve")
            {
                if (!string.IsNullOrWhiteSpace(targetStatus))
                {
                    nextStatus = NormalizeItemStatus(targetStatus);
                    if (!ManifestCatalog.IsConfirmedStatus(nextStatus))
                        throw InvalidManifest("确认通过的目标状态必须是已确认类状态（approved / assembled / exported）。");
                }
                else
                {
                    nextStatus = ManifestCatalog.IsConfirmedStatus(existing.PreviousApprovedStatus)
                        ? existing.PreviousApprovedStatus!
                        : "approved";
                }
                action = "item_approve";
            }
            else
            {
                nextStatus = string.IsNullOrWhiteSpace(targetStatus) ? "planned" : NormalizeItemStatus(targetStatus);
                if (ManifestCatalog.IsConfirmedStatus(nextStatus))
                    throw InvalidManifest("退回目标状态不能是已确认状态。");
                action = "item_reject";
            }

            string nowText = FormatTimestamp(DateTimeOffset.UtcNow);
            int changed = database.ExecuteChanges(
                """
                UPDATE manifest_item
                SET status=?, revision=revision+1, last_modified_by='ui', pending_approval=0,
                    previous_approved_status=NULL, pending_approval_note=NULL, updated_at=?
                WHERE id=? AND manifest_id=? AND revision=?
                """,
                nextStatus, nowText, Id(existing.ItemId), Id(manifestId), expectedRevision);
            if (changed != 1)
                throw new ProjectException("approval_stale", $"条目 {existing.Code} 发生并发修改，请刷新重新审阅。", true);

            BumpManifestRevision(manifestId, header.Revision, nowText);
            InsertAuditRow(manifestId, header.Name, existing.ItemId, existing.Code, null, action, "ui",
                existing.Status, nextStatus,
                cleanNote ?? (cleanDecision == "approve" ? $"人工确认通过 {existing.Code}" : $"人工退回 {existing.Code}"),
                nowText);
        });

        return RequireManifestItem(manifestId, itemId);
    });

    public ManifestGateDecideResult DecideConfirmationGate(
        Guid canvasId,
        long expectedCanvasRevision,
        Guid requestId,
        Guid gateNodeId,
        string gateCode,
        string decision,
        string? note = null,
        string source = "ui") => InProject(() =>
    {
        string actor = NormalizeCallerSource(source);
        if (actor != "ui")
            throw new ProjectException("agent_approval_forbidden", "人工确认门只能由经验证的 UI 通道操作，不允许 Agent 自行放行。");
        if (canvasId == Guid.Empty)
            throw InvalidManifest("需要有效的画布 ID。");
        if (requestId == Guid.Empty)
            throw InvalidManifest("需要有效的幂等请求 ID（requestId）。");
        if (gateNodeId == Guid.Empty)
            throw InvalidManifest("需要有效的确认门节点 ID。");

        string cleanGateCode = (gateCode ?? string.Empty).Trim().ToUpperInvariant();
        if (!ManifestCatalog.GateCodes.Contains(cleanGateCode, StringComparer.Ordinal))
            throw InvalidManifest($"不支持的确认门编号「{gateCode}」，必须为 G1–G8 之一。");

        string cleanDecision = (decision ?? string.Empty).Trim().ToLowerInvariant();
        if (cleanDecision is not ("approve" or "reject"))
            throw InvalidManifest("确认门决策必须为 approve 或 reject。");

        string toStatus = cleanDecision == "approve" ? "approved" : "rejected";
        string action = cleanDecision == "approve" ? "gate_approve" : "gate_reject";
        string? cleanNote = NormalizeOptionalNote(note, MaxAuditNoteChars);

        // Apply any incomplete canvas journal before checking idempotency or canvas state.
        Recover();

        // Check existing audit for this idempotency key FIRST, verifying full request digest (canvasId/gateNodeId/gateCode/decision/note/boundManifestId).
        List<(ManifestAuditEntry Entry, string? RequestDigest)> existingAuditRows = database.Query(
            "SELECT id, manifest_id, manifest_name_snapshot, item_id, item_code, gate_node_id, action, actor_source, from_status, to_status, note, created_at, request_digest FROM manifest_audit_log WHERE id=?",
            row => (ReadManifestAuditRow(row), row.TextOrNull(12)),
            Id(requestId));

        CanvasRow? canvasRow = database.Query(
            "SELECT id, revision, document_sha FROM canvas WHERE id=?",
            ReadCanvasRow, Id(canvasId)).SingleOrDefault();

        if (existingAuditRows.Count > 0)
        {
            var existingHit = existingAuditRows[0];
            if (canvasRow is null)
                throw new ProjectException("request_id_conflict", "相同的 requestId 无法跨画布复用。");
            CanvasDocument existingCanvasDoc = ReadIndexedCanvas(canvasRow);
            CanvasGraph existingCanvasGraph = existingCanvasDoc.Graph ?? LegacyGraph(canvasId, existingCanvasDoc.AssetIds);
            CanvasNode? existingGateNode = existingCanvasGraph.Nodes.FirstOrDefault(n => n.Id == gateNodeId);
            Guid? existingBoundManifest = existingGateNode?.Gate?.ManifestId;
            string expectedDigest = ComputeGateRequestDigest(canvasId, gateNodeId, cleanGateCode, cleanDecision, cleanNote, existingBoundManifest);

            if (existingGateNode is null ||
                existingGateNode.Kind != "gate" ||
                existingHit.Entry.GateNodeId != gateNodeId ||
                !string.Equals(existingHit.Entry.Action, action, StringComparison.Ordinal) ||
                !string.Equals(existingHit.RequestDigest, expectedDigest, StringComparison.OrdinalIgnoreCase))
            {
                throw new ProjectException("request_id_conflict", "相同的 requestId 与历史确认门请求参数（画布/确认门/决策/备注/绑定清单）不匹配，已拒绝复用。");
            }
            return new ManifestGateDecideResult(existingHit.Entry, GetSnapshotInternal());
        }

        if (canvasRow is null)
            throw new ProjectException("canvas_missing", "指定的画布不存在。");
        if (canvasRow.Revision != expectedCanvasRevision)
            throw new ProjectException("revision_conflict", "画布已有更新版本，请刷新后重试确认门操作。", true);

        CanvasDocument currentDoc = ReadIndexedCanvas(canvasRow);
        CanvasGraph currentGraph = currentDoc.Graph ?? LegacyGraph(canvasId, currentDoc.AssetIds);
        CanvasNode? gateNode = currentGraph.Nodes.FirstOrDefault(n => n.Id == gateNodeId);
        if (gateNode is null || gateNode.Kind != "gate" || gateNode.Gate is null)
            throw new ProjectException("gate_node_missing", "画布中未找到指定的人工确认门节点。");
        if (!string.Equals(gateNode.Gate.GateCode, cleanGateCode, StringComparison.Ordinal))
            throw new ProjectException("gate_code_mismatch", $"确认门编号不匹配：画布节点为 {gateNode.Gate.GateCode}，请求为 {cleanGateCode}。");

        // Verify bound manifest exists if specified on the canvas node.
        Guid? boundManifestId = gateNode.Gate.ManifestId;
        string? boundManifestName = null;
        if (boundManifestId is Guid mid)
        {
            ManifestHeaderRow? header = database.Query(
                ReadManifestHeaderSql + " WHERE id=?",
                ReadManifestHeaderRow, Id(mid)).SingleOrDefault();
            if (header is null)
                throw new ProjectException("manifest_missing", "确认门绑定的资产清单不存在或已被删除。");
            boundManifestName = header.Name;
        }

        string requestDigest = ComputeGateRequestDigest(canvasId, gateNodeId, cleanGateCode, cleanDecision, cleanNote, boundManifestId);

        // Authoritative fromStatus is read strictly from the server-side canvas node.
        string authoritativeFromStatus = gateNode.Gate.Status;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowText = FormatTimestamp(now);
        string effectiveAuditNote = cleanNote
            ?? (cleanDecision == "approve" ? $"确认门 {cleanGateCode} 人工确认通过" : $"确认门 {cleanGateCode} 人工退回修改");

        // Find directly connected upstream stage nodes to synchronize their status atomically.
        HashSet<Guid> upstreamIds = (currentGraph.Edges ?? [])
            .Where(e => e.To == gateNodeId)
            .Select(e => e.From)
            .ToHashSet();

        CanvasNode[] nextNodes = currentGraph.Nodes.Select(n =>
        {
            if (n.Id == gateNodeId && n.Gate is not null)
            {
                return n with
                {
                    Gate = n.Gate with
                    {
                        Status = toStatus,
                        Notes = cleanNote ?? n.Gate.Notes,
                        LastDecidedAt = now,
                        LastDecidedBy = "ui",
                    },
                };
            }
            if (upstreamIds.Contains(n.Id) && n.Kind == "stage" && n.Stage is not null)
            {
                return n with
                {
                    Stage = n.Stage with { Status = cleanDecision == "approve" ? "completed" : "blocked" },
                };
            }
            return n;
        }).ToArray();

        CanvasGraph nextGraph = currentGraph with { Nodes = nextNodes };
        ValidateGraph(nextGraph);
        ValidateTaskGraphReferences(canvasId, nextGraph);

        var pendingAudit = new PendingGateAudit(
            requestId,
            boundManifestId,
            boundManifestName,
            cleanGateCode,
            gateNodeId,
            action,
            "ui",
            authoritativeFromStatus,
            toStatus,
            RedactManifestSecrets(effectiveAuditNote),
            requestDigest,
            nowText);

        // Unified atomic commit: canvas_intent persists audit_json; ApplyCanvasIntent commits canvas + audit in one SQLite transaction.
        WriteCanvas(
            new CanvasDocument(CanvasSchemaVersion, canvasId, checked(expectedCanvasRevision + 1), currentDoc.Name, currentDoc.AssetIds, nextGraph),
            canvasRow,
            pendingAudit);

        ManifestAuditEntry persistedAudit = database.Query(
            ReadManifestAuditSql + " WHERE id=?",
            ReadManifestAuditRow, Id(requestId)).Single();

        return new ManifestGateDecideResult(persistedAudit, GetSnapshotInternal());
    });

    private ProjectSnapshot GetSnapshotInternal()
    {
        var canvases = CanvasRows().Select(row => ReadIndexedCanvas(row).ToSnapshot()).ToArray();
        return new ProjectSnapshot(manifest.ProjectId, manifest.Name, ManifestPath, canvases, AssetSnapshots());
    }

    public ManifestAuditEntry[] ListManifestAudit(
        Guid? manifestId = null,
        Guid? gateNodeId = null,
        string? itemCode = null,
        int limit = 100) => InProject(() =>
    {
        int safeLimit = Math.Clamp(limit, 1, 300);
        var clauses = new List<string>();
        var args = new List<object?>();
        if (manifestId is Guid mid && mid != Guid.Empty)
        {
            clauses.Add("manifest_id=?");
            args.Add(Id(mid));
        }
        if (gateNodeId is Guid gid && gid != Guid.Empty)
        {
            clauses.Add("gate_node_id=?");
            args.Add(Id(gid));
        }
        if (!string.IsNullOrWhiteSpace(itemCode))
        {
            clauses.Add("item_code=?");
            args.Add(itemCode.Trim().ToUpperInvariant());
        }

        string where = clauses.Count > 0 ? " WHERE " + string.Join(" AND ", clauses) : string.Empty;
        args.Add(safeLimit);
        return database.Query(
            ReadManifestAuditSql + where + " ORDER BY created_at DESC, rowid DESC LIMIT ?",
            ReadManifestAuditRow, [.. args]).ToArray();
    });

    public ManifestExportResult ExportManifestJson(Guid manifestId) => InProject(() =>
    {
        ManifestDocument doc = GetManifest(manifestId)
            ?? throw new ProjectException("manifest_missing", "指定的资产清单不存在。");

        var payload = new ManifestExportPayload(
            ManifestExportSchemaVersion,
            DateTimeOffset.UtcNow,
            new ManifestExportMeta(
                RedactManifestSecrets(doc.Name),
                doc.GridUnitMeters,
                doc.CoordinatePreset,
                doc.Notes is null ? null : RedactManifestSecrets(doc.Notes)),
            doc.Items.Select(item => new ManifestExportItem(
                item.Code,
                RedactManifestSecrets(item.Name),
                item.Category,
                item.SubCategory is null ? null : RedactManifestSecrets(item.SubCategory),
                item.Dimensions,
                item.Pivot,
                item.MaterialSlots.Select(s => s with { SlotName = RedactManifestSecrets(s.SlotName) }).ToArray(),
                new ManifestSourceInfo(
                    item.Source.Route,
                    item.Source.OriginNote is null ? null : RedactManifestSecrets(item.Source.OriginNote),
                    item.Source.LicenseType is null ? null : RedactManifestSecrets(item.Source.LicenseType),
                    item.Source.Author is null ? null : RedactManifestSecrets(item.Source.Author),
                    item.Source.LicenseUrl is null ? null : RedactManifestSecrets(item.Source.LicenseUrl),
                    item.Source.SourceUrl is null ? null : RedactManifestSecrets(item.Source.SourceUrl)),
                item.Status,
                item.DependsOnCodes,
                item.Transform,
                item.LinkedNodeIds,
                item.AssetId,
                item.FileRefs,
                item.Notes is null ? null : RedactManifestSecrets(item.Notes))).ToArray());

        string json = JsonSerializer.Serialize(payload, Json);
        return new ManifestExportResult(doc.ManifestId, doc.Name, ManifestExportSchemaVersion, json);
    });

    public ManifestImportResult ImportManifestJson(
        string json,
        Guid? targetManifestId = null,
        string conflictStrategy = "reject",
        Guid? canvasId = null,
        string source = "ui") => InProject(() =>
    {
        string actor = NormalizeCallerSource(source);
        string strategy = NormalizeConflictStrategy(conflictStrategy);
        if (actor == "agent" && strategy == "overwrite")
            throw new ProjectException("agent_overwrite_forbidden", "Agent 通道不允许使用覆盖（overwrite）策略导入清单，请由人工在 UI 操作或改用 reject/skip/rename。");

        if (string.IsNullOrWhiteSpace(json))
            throw InvalidManifest("导入 JSON 内容不能为空。");
        if (Encoding.UTF8.GetByteCount(json) > MaxImportJsonBytes)
            throw InvalidManifest("导入 JSON 超出 2 MiB 大小限制。");

        ManifestExportPayload payload;
        try
        {
            using JsonDocument probe = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 12 });
            if (probe.RootElement.ValueKind != JsonValueKind.Object)
                throw InvalidManifest("导入 JSON 根节点必须是对象。");
            payload = probe.RootElement.Deserialize<ManifestExportPayload>(Json)
                ?? throw InvalidManifest("无法解析资产清单 JSON。");
        }
        catch (JsonException ex)
        {
            throw InvalidManifest($"资产清单 JSON 格式无效：{ex.Message}");
        }

        if (payload.SchemaVersion != ManifestExportSchemaVersion)
            throw InvalidManifest($"不支持的资产清单 JSON schemaVersion：{payload.SchemaVersion}（仅支持 {ManifestExportSchemaVersion}）。");
        if (payload.Manifest is null)
            throw InvalidManifest("导入 JSON 缺少 manifest 元数据对象。");
        if (payload.Items is null)
            throw InvalidManifest("导入 JSON 缺少 items 数组。");
        if (payload.Items.Length > MaxManifestItemsPerImport)
            throw InvalidManifest($"单次导入条目数超出上限（{MaxManifestItemsPerImport}）。");

        string manifestName = NormalizeName(payload.Manifest.Name);
        double gridUnit = ValidateGridUnit(payload.Manifest.GridUnitMeters);
        string preset = NormalizeCoordinatePreset(payload.Manifest.CoordinatePreset);
        string? manifestNotes = NormalizeOptionalNote(payload.Manifest.Notes, 2000);
        if (targetManifestId is null && canvasId is Guid cid)
            RequireTaskCanvas(cid);

        Guid effectiveManifestId = Guid.Empty;
        int importedCount = 0;
        int updatedCount = 0;
        int skippedCount = 0;
        int renamedCount = 0;
        var codeRemap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        WriteTransaction(() =>
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            string nowText = FormatTimestamp(now);
            ManifestHeaderRow header;

            if (targetManifestId is Guid existingTarget && existingTarget != Guid.Empty)
            {
                header = RequireManifestHeader(existingTarget);
                effectiveManifestId = header.Id;
            }
            else
            {
                effectiveManifestId = Guid.NewGuid();
                database.Execute(
                    """
                    INSERT INTO modular_manifest(
                        id, canvas_id, name, revision, grid_unit_meters, coordinate_preset, notes, created_at, updated_at
                    ) VALUES(?, ?, ?, 0, ?, ?, ?, ?, ?)
                    """,
                    Id(effectiveManifestId), canvasId is Guid c ? Id(c) : null, manifestName,
                    gridUnit, preset, manifestNotes, nowText, nowText);
                header = new ManifestHeaderRow(effectiveManifestId, canvasId, manifestName, 0, gridUnit, preset, manifestNotes, now, now);
            }

            List<ManifestItem> existingInTarget = QueryManifestItems(effectiveManifestId);
            Dictionary<string, ManifestItem> targetByCode = existingInTarget.ToDictionary(i => i.Code, StringComparer.OrdinalIgnoreCase);
            HashSet<string> projectCodes = QueryAllProjectItemCodes();
            HashSet<Guid> validAssets = QueryAllProjectAssetIds();

            var seenInBatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rawNormalizedCodes = new List<(ManifestExportItem Raw, string Category, string RequestedCode)>(payload.Items.Length);
            var conflicts = new List<string>();

            foreach (ManifestExportItem raw in payload.Items)
            {
                if (raw is null)
                    throw InvalidManifest("导入 JSON 包含空的条目对象。");
                string cat = NormalizeCategory(raw.Category);
                string reqCode = string.IsNullOrWhiteSpace(raw.Code)
                    ? ComputeNextCode(cat, projectCodes.Union(seenInBatch, StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase))
                    : ValidateExplicitCode(raw.Code, cat);
                if (!seenInBatch.Add(reqCode))
                    throw new ProjectException("manifest_code_conflict", $"导入 JSON 内部存在重复编号：{reqCode}。");
                rawNormalizedCodes.Add((raw, cat, reqCode));
            }

            var occupiedCodes = new HashSet<string>(projectCodes, StringComparer.OrdinalIgnoreCase);
            var plannedOps = new List<(string Mode, ManifestExportItem Raw, string FinalCode, ManifestItem? ExistingTarget)>();

            foreach ((ManifestExportItem raw, string cat, string reqCode) in rawNormalizedCodes)
            {
                bool existsInProject = occupiedCodes.Contains(reqCode);
                bool existsInTarget = targetByCode.TryGetValue(reqCode, out ManifestItem? targetExisting);

                if (!existsInProject)
                {
                    occupiedCodes.Add(reqCode);
                    plannedOps.Add(("insert", raw, reqCode, null));
                    continue;
                }

                switch (strategy)
                {
                    case "reject":
                        conflicts.Add(reqCode);
                        break;
                    case "skip":
                        skippedCount++;
                        break;
                    case "overwrite":
                        if (!existsInTarget)
                            conflicts.Add($"{reqCode}（属于项目内其他清单，不能跨清单覆盖）");
                        else
                            plannedOps.Add(("update", raw, reqCode, targetExisting));
                        break;
                    case "rename":
                        string renamed = ComputeNextCode(cat, occupiedCodes);
                        occupiedCodes.Add(renamed);
                        codeRemap[reqCode] = renamed;
                        renamedCount++;
                        plannedOps.Add(("insert", raw, renamed, null));
                        break;
                }
            }

            if (conflicts.Count > 0)
            {
                throw new ProjectException(
                    "manifest_code_conflict",
                    $"导入存在编号冲突：{string.Join(", ", conflicts)}。请更换冲突处理策略或修正编号后重试。");
            }

            var validatedOps = new List<(string Mode, Guid ItemId, ValidatedItem Validated, ManifestItem? ExistingTarget)>(plannedOps.Count);
            var tempProjectCodes = new HashSet<string>(projectCodes, StringComparer.OrdinalIgnoreCase);

            foreach ((string mode, ManifestExportItem raw, string finalCode, ManifestItem? targetExisting) in plannedOps)
            {
                string[] remappedDeps = (raw.DependsOnCodes ?? [])
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Select(c =>
                    {
                        string upper = c.Trim().ToUpperInvariant();
                        return codeRemap.TryGetValue(upper, out string? mapped) ? mapped : upper;
                    })
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                ManifestMaterialSlot[] remappedSlots = (raw.MaterialSlots ?? [])
                    .Where(s => s is not null)
                    .Select(s =>
                    {
                        if (string.IsNullOrWhiteSpace(s.LinkedCode))
                            return s;
                        string upper = s.LinkedCode.Trim().ToUpperInvariant();
                        return codeRemap.TryGetValue(upper, out string? mapped) ? s with { LinkedCode = mapped } : s with { LinkedCode = upper };
                    })
                    .ToArray();

                Guid? safeAssetId = raw.AssetId is Guid aid && aid != Guid.Empty && validAssets.Contains(aid) ? aid : null;

                var itemInput = new ManifestItemInput(
                    finalCode,
                    raw.Name,
                    raw.Category,
                    raw.SubCategory,
                    raw.Dimensions,
                    raw.Pivot,
                    remappedSlots,
                    raw.Source,
                    string.IsNullOrWhiteSpace(raw.Status) ? "planned" : raw.Status,
                    remappedDeps,
                    raw.Transform,
                    raw.LinkedNodeIds,
                    safeAssetId,
                    raw.FileRefs,
                    raw.Notes);

                if (mode == "update" && targetExisting is not null)
                    tempProjectCodes.Remove(targetExisting.Code);

                ValidatedItem validated = ValidateAndNormalizeItemInput(
                    itemInput,
                    existingItem: targetExisting,
                    projectCodes: tempProjectCodes,
                    validAssets: validAssets,
                    allowAutoCode: false);

                tempProjectCodes.Add(validated.Code);
                Guid id = targetExisting?.ItemId ?? Guid.NewGuid();
                validatedOps.Add((mode, id, validated, targetExisting));
            }

            // Validate full dependency graph including BOTH dependsOnCodes AND materialSlots[].linkedCode!
            var mergedGraph = existingInTarget.ToDictionary(
                i => i.Code,
                i => CollectAllReferencedCodes(i.DependsOnCodes, i.MaterialSlots),
                StringComparer.OrdinalIgnoreCase);
            foreach ((_, _, ValidatedItem validated, _) in validatedOps)
                mergedGraph[validated.Code] = CollectAllReferencedCodes(validated.DependsOnCodes, validated.MaterialSlots);
            ValidateDependencyGraph(mergedGraph);

            foreach ((string mode, Guid id, ValidatedItem validated, ManifestItem? targetExisting) in validatedOps)
            {
                string effectiveStatus = validated.Status;
                bool pendingApproval = targetExisting?.PendingApproval ?? false;
                string? previousApproved = targetExisting?.PreviousApprovedStatus;
                string? pendingNote = targetExisting?.PendingApprovalNote;

                if (actor == "agent")
                {
                    bool wasConfirmed = targetExisting is not null && ManifestCatalog.IsConfirmedStatus(targetExisting.Status);
                    bool wantsConfirmed = ManifestCatalog.IsConfirmedStatus(effectiveStatus);
                    if (wasConfirmed || wantsConfirmed)
                    {
                        effectiveStatus = "review";
                        pendingApproval = true;
                        if (wasConfirmed)
                            previousApproved = targetExisting!.Status;
                        pendingNote = $"Agent 经 JSON 导入写入条目 {validated.Code}，已置为待确认等待人工审批。";
                    }
                }
                else if (ManifestCatalog.IsConfirmedStatus(effectiveStatus))
                {
                    pendingApproval = false;
                    previousApproved = null;
                    pendingNote = null;
                }

                if (mode == "insert")
                {
                    InsertItemRow(id, effectiveManifestId, validated, effectiveStatus, actor, pendingApproval, previousApproved, pendingNote, nowText, nowText);
                    importedCount++;
                }
                else
                {
                    int changed = UpdateItemRow(id, effectiveManifestId, targetExisting!.Revision, validated, effectiveStatus, actor,
                        pendingApproval, previousApproved, pendingNote, nowText);
                    if (changed != 1)
                        throw new ProjectException("revision_conflict", $"导入覆盖条目 {validated.Code} 时发生并发修改，请重试。", true);
                    updatedCount++;
                }
            }

            BumpManifestRevision(effectiveManifestId, header.Revision, nowText);
            InsertAuditRow(effectiveManifestId, header.Name, null, null, null, "manifest_import", actor, null, null,
                $"导入 JSON（策略：{strategy}，新增 {importedCount}，更新 {updatedCount}，跳过 {skippedCount}，重编号 {renamedCount}）",
                nowText);
        });

        ManifestDocument finalDoc = GetManifest(effectiveManifestId)!;
        return new ManifestImportResult(finalDoc, importedCount, updatedCount, skippedCount, renamedCount, codeRemap);
    });

    private static List<ManifestItem> FindDependentSiblings(List<ManifestItem> siblings, ManifestItem target) =>
        siblings.Where(s => s.ItemId != target.ItemId &&
            (s.DependsOnCodes.Contains(target.Code, StringComparer.OrdinalIgnoreCase) ||
             s.MaterialSlots.Any(slot => string.Equals(slot.LinkedCode, target.Code, StringComparison.OrdinalIgnoreCase))))
        .ToList();

    private static string[] CollectAllReferencedCodes(string[] dependsOnCodes, ManifestMaterialSlot[] materialSlots)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string code in dependsOnCodes)
            set.Add(code);
        foreach (ManifestMaterialSlot slot in materialSlots)
        {
            if (!string.IsNullOrWhiteSpace(slot.LinkedCode))
                set.Add(slot.LinkedCode);
        }
        return [.. set];
    }

    private ManifestHeaderRow RequireManifestHeader(Guid manifestId)
    {
        if (manifestId == Guid.Empty)
            throw new ProjectException("manifest_missing", "指定的资产清单不存在。");
        return database.Query(
            ReadManifestHeaderSql + " WHERE id=?",
            ReadManifestHeaderRow, Id(manifestId)).SingleOrDefault()
            ?? throw new ProjectException("manifest_missing", "指定的资产清单不存在。");
    }

    private ManifestItem RequireManifestItem(Guid manifestId, Guid itemId)
    {
        if (itemId == Guid.Empty)
            throw new ProjectException("manifest_item_missing", "指定的资产条目不存在。");
        return database.Query(
            ReadManifestItemSql + " WHERE id=? AND manifest_id=?",
            ReadManifestItemRow, Id(itemId), Id(manifestId)).SingleOrDefault()
            ?? throw new ProjectException("manifest_item_missing", "指定的资产条目不存在。");
    }

    private List<ManifestItem> QueryManifestItems(Guid manifestId) =>
        database.Query(ReadManifestItemSql + " WHERE manifest_id=? ORDER BY code ASC", ReadManifestItemRow, Id(manifestId));

    private HashSet<string> QueryAllProjectItemCodes() =>
        database.Query("SELECT code FROM manifest_item", row => row.Text(0))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private HashSet<Guid> QueryAllProjectAssetIds() =>
        database.Query("SELECT id FROM asset", row => ReadId(row.Text(0))).ToHashSet();

    private void BumpManifestRevision(Guid manifestId, long currentRevision, string nowText) =>
        database.Execute(
            "UPDATE modular_manifest SET revision=?, updated_at=? WHERE id=?",
            checked(currentRevision + 1), nowText, Id(manifestId));

    private void InsertItemRow(
        Guid itemId,
        Guid manifestId,
        ValidatedItem item,
        string status,
        string lastModifiedBy,
        bool pendingApproval,
        string? previousApprovedStatus,
        string? pendingApprovalNote,
        string createdAt,
        string updatedAt)
    {
        database.Execute(
            """
            INSERT INTO manifest_item(
                id, manifest_id, revision, code, name, category, sub_category,
                dim_length, dim_width, dim_height, dim_unit,
                pivot_json, material_slots_json, source_json, status,
                depends_on_json, transform_json, linked_node_ids_json,
                asset_id, file_refs_json, notes,
                last_modified_by, pending_approval, previous_approved_status, pending_approval_note,
                created_at, updated_at
            ) VALUES(?, ?, 0, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
            """,
            Id(itemId), Id(manifestId), item.Code, item.Name, item.Category, item.SubCategory,
            item.Dimensions.Length, item.Dimensions.Width, item.Dimensions.Height, item.Dimensions.Unit,
            JsonSerializer.Serialize(item.Pivot, Json),
            JsonSerializer.Serialize(item.MaterialSlots, Json),
            JsonSerializer.Serialize(item.Source, Json),
            status,
            JsonSerializer.Serialize(item.DependsOnCodes, Json),
            JsonSerializer.Serialize(item.Transform, Json),
            JsonSerializer.Serialize(item.LinkedNodeIds, Json),
            item.AssetId is Guid aid ? Id(aid) : null,
            JsonSerializer.Serialize(item.FileRefs, Json),
            item.Notes,
            lastModifiedBy,
            pendingApproval ? 1 : 0,
            previousApprovedStatus,
            pendingApprovalNote,
            createdAt,
            updatedAt);
    }

    private int UpdateItemRow(
        Guid itemId,
        Guid manifestId,
        long expectedRevision,
        ValidatedItem item,
        string status,
        string lastModifiedBy,
        bool pendingApproval,
        string? previousApprovedStatus,
        string? pendingApprovalNote,
        string updatedAt)
    {
        return database.ExecuteChanges(
            """
            UPDATE manifest_item
            SET revision=revision+1, code=?, name=?, category=?, sub_category=?,
                dim_length=?, dim_width=?, dim_height=?, dim_unit=?,
                pivot_json=?, material_slots_json=?, source_json=?, status=?,
                depends_on_json=?, transform_json=?, linked_node_ids_json=?,
                asset_id=?, file_refs_json=?, notes=?,
                last_modified_by=?, pending_approval=?, previous_approved_status=?, pending_approval_note=?,
                updated_at=?
            WHERE id=? AND manifest_id=? AND revision=?
            """,
            item.Code, item.Name, item.Category, item.SubCategory,
            item.Dimensions.Length, item.Dimensions.Width, item.Dimensions.Height, item.Dimensions.Unit,
            JsonSerializer.Serialize(item.Pivot, Json),
            JsonSerializer.Serialize(item.MaterialSlots, Json),
            JsonSerializer.Serialize(item.Source, Json),
            status,
            JsonSerializer.Serialize(item.DependsOnCodes, Json),
            JsonSerializer.Serialize(item.Transform, Json),
            JsonSerializer.Serialize(item.LinkedNodeIds, Json),
            item.AssetId is Guid aid ? Id(aid) : null,
            JsonSerializer.Serialize(item.FileRefs, Json),
            item.Notes,
            lastModifiedBy,
            pendingApproval ? 1 : 0,
            previousApprovedStatus,
            pendingApprovalNote,
            updatedAt,
            Id(itemId),
            Id(manifestId),
            expectedRevision);
    }

    private void InsertAuditRow(
        Guid? manifestId,
        string? manifestNameSnapshot,
        Guid? itemId,
        string? itemCode,
        Guid? gateNodeId,
        string action,
        string actorSource,
        string? fromStatus,
        string? toStatus,
        string? note,
        string createdAtText,
        Guid? explicitAuditId = null)
    {
        Guid auditId = explicitAuditId ?? Guid.NewGuid();
        string? safeNote = note is null ? null : RedactManifestSecrets(note);
        database.Execute(
            """
            INSERT INTO manifest_audit_log(
                id, manifest_id, manifest_name_snapshot, item_id, item_code, gate_node_id,
                action, actor_source, from_status, to_status, note, created_at
            ) VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
            """,
            Id(auditId),
            manifestId is Guid mid ? Id(mid) : null,
            manifestNameSnapshot,
            itemId is Guid iid ? Id(iid) : null,
            itemCode,
            gateNodeId is Guid gid ? Id(gid) : null,
            action,
            actorSource,
            fromStatus,
            toStatus,
            safeNote,
            createdAtText);
    }

    private void InsertAuditRowIdempotent(PendingGateAudit audit)
    {
        database.Execute(
            """
            INSERT OR IGNORE INTO manifest_audit_log(
                id, manifest_id, manifest_name_snapshot, item_id, item_code, gate_node_id,
                action, actor_source, from_status, to_status, note, request_digest, created_at
            ) VALUES(?, ?, ?, NULL, ?, ?, ?, ?, ?, ?, ?, ?, ?)
            """,
            Id(audit.AuditId),
            audit.ManifestId is Guid mid ? Id(mid) : null,
            audit.ManifestNameSnapshot,
            audit.GateCode,
            Id(audit.GateNodeId),
            audit.Action,
            audit.ActorSource,
            audit.FromStatus,
            audit.ToStatus,
            audit.Note,
            audit.RequestDigest,
            audit.CreatedAtText);
    }

    private static string ComputeGateRequestDigest(
        Guid canvasId,
        Guid gateNodeId,
        string gateCode,
        string decision,
        string? normalizedNote,
        Guid? boundManifestId)
    {
        byte[] canonical = JsonSerializer.SerializeToUtf8Bytes(new
        {
            canvasId = Id(canvasId),
            gateNodeId = Id(gateNodeId),
            gateCode,
            decision,
            note = normalizedNote ?? string.Empty,
            manifestId = boundManifestId is Guid mid ? Id(mid) : null,
        }, Json);
        return StoragePaths.Digest(canonical);
    }

    private ManifestDocument BuildManifestDocument(ManifestHeaderRow header)
    {
        ManifestItem[] items = QueryManifestItems(header.Id).ToArray();
        ManifestAuditEntry[] audit = database.Query(
            ReadManifestAuditSql + " WHERE manifest_id=? ORDER BY created_at DESC, rowid DESC LIMIT 60",
            ReadManifestAuditRow, Id(header.Id)).ToArray();
        return new ManifestDocument(
            header.Id, header.CanvasId, header.Name, header.Revision,
            header.GridUnitMeters, header.CoordinatePreset, header.Notes,
            items, audit, header.CreatedAt, header.UpdatedAt);
    }

    private static ManifestSummary BuildManifestSummary(ManifestHeaderRow header, List<ManifestItem> items)
    {
        var categoryCounts = new Dictionary<string, int>(StringComparer.Ordinal) { ["A"] = 0, ["B"] = 0, ["M"] = 0 };
        var statusCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string st in ManifestCatalog.ItemStatuses)
            statusCounts[st] = 0;

        int pendingApprovalCount = 0;
        foreach (ManifestItem item in items)
        {
            if (categoryCounts.ContainsKey(item.Category))
                categoryCounts[item.Category]++;
            else
                categoryCounts[item.Category] = 1;

            if (statusCounts.ContainsKey(item.Status))
                statusCounts[item.Status]++;
            else
                statusCounts[item.Status] = 1;

            if (item.PendingApproval)
                pendingApprovalCount++;
        }

        return new ManifestSummary(
            header.Id, header.CanvasId, header.Name, header.Revision,
            header.GridUnitMeters, header.CoordinatePreset, header.Notes,
            items.Count, categoryCounts, statusCounts, pendingApprovalCount,
            header.CreatedAt, header.UpdatedAt);
    }

    private ValidatedItem ValidateAndNormalizeItemInput(
        ManifestItemInput input,
        ManifestItem? existingItem,
        HashSet<string> projectCodes,
        HashSet<Guid> validAssets,
        bool allowAutoCode)
    {
        string category = NormalizeCategory(input.Category);
        string name = NormalizeName(input.Name);
        string? subCategory = NormalizeOptionalShortText(input.SubCategory, 80, "子类别");

        string code;
        if (string.IsNullOrWhiteSpace(input.Code))
        {
            if (allowAutoCode)
                code = ComputeNextCode(category, projectCodes);
            else if (existingItem is not null && string.Equals(existingItem.Category, category, StringComparison.OrdinalIgnoreCase))
                code = existingItem.Code;
            else
                throw new ProjectException("manifest_invalid_code", "条目编号不能为空，或需与当前类别（A/B/M）匹配。");
        }
        else
        {
            code = ValidateExplicitCode(input.Code, category);
        }

        if (projectCodes.Contains(code))
            throw new ProjectException("manifest_code_conflict", $"编号 {code} 已在当前项目中存在，项目内条目编号必须唯一。");

        ManifestDimensions dims = ValidateDimensions(input.Dimensions);
        ManifestPivot pivot = ValidatePivot(input.Pivot);
        ManifestMaterialSlot[] slots = ValidateMaterialSlots(input.MaterialSlots);
        ManifestSourceInfo source = ValidateSourceAndLicense(input.Source);
        string status = NormalizeItemStatus(input.Status);
        string[] dependsOn = NormalizeDependencyCodes(input.DependsOnCodes);
        ManifestTransform transform = ValidateTransform(input.Transform);
        Guid[] linkedNodeIds = (input.LinkedNodeIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();

        Guid? assetId = input.AssetId;
        if (assetId == Guid.Empty)
            assetId = null;
        if (assetId is Guid aid && !validAssets.Contains(aid))
            throw new ProjectException("manifest_invalid_asset", "引用的项目资产不存在或不属于当前项目。");

        string[] fileRefs = ValidateFileRefs(input.FileRefs);
        string? notes = NormalizeOptionalNote(input.Notes, 2000);

        return new ValidatedItem(
            code, name, category, subCategory, dims, pivot, slots, source,
            status, dependsOn, transform, linkedNodeIds, assetId, fileRefs, notes);
    }

    private static string ComputeNextCode(string category, HashSet<string> usedCodes)
    {
        int maxNum = 0;
        foreach (string code in usedCodes)
        {
            if (code.Length >= 2 && code[0] == category[0] &&
                int.TryParse(code.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int num) &&
                num > maxNum)
            {
                maxNum = num;
            }
        }
        int next = maxNum + 1;
        if (next > 9999)
            throw new ProjectException("manifest_code_exhausted", $"类别 {category} 的自动编号已达上限。");
        return $"{category}{next:D2}";
    }

    private static string ValidateExplicitCode(string rawCode, string category)
    {
        string clean = rawCode.Trim().ToUpperInvariant();
        if (!ItemCodeRegex.IsMatch(clean))
            throw new ProjectException("manifest_invalid_code", $"编号「{rawCode}」格式非法，必须为 A/B/M 加 2–4 位数字（如 A01、B02、M12）。");
        if (clean[0] != category[0])
            throw new ProjectException("manifest_invalid_code", $"编号「{clean}」前缀与类别「{category}」不匹配。");
        return clean;
    }

    private static string NormalizeCategory(string? category)
    {
        string clean = (category ?? string.Empty).Trim().ToUpperInvariant();
        if (!ManifestCatalog.Categories.Contains(clean, StringComparer.Ordinal))
            throw new ProjectException("manifest_invalid_category", "类别必须为 A（主结构）、B（次构件）或 M（道具/材质）。");
        return clean;
    }

    private static ManifestDimensions ValidateDimensions(ManifestDimensions? dims)
    {
        if (dims is null)
            throw new ProjectException("manifest_invalid_dimensions", "必须提供合法的正数尺寸（长、宽、高及单位）。");
        if (!IsValidPositiveDimension(dims.Length) ||
            !IsValidPositiveDimension(dims.Width) ||
            !IsValidPositiveDimension(dims.Height))
        {
            throw new ProjectException("manifest_invalid_dimensions", "尺寸（长、宽、高）必须为有限且大于 0 的数值（不允许 0、负数、NaN 或无穷大）。");
        }
        string unit = (dims.Unit ?? "m").Trim().ToLowerInvariant();
        if (!ManifestCatalog.Units.Contains(unit, StringComparer.Ordinal))
            throw new ProjectException("manifest_invalid_dimensions", "尺寸单位仅支持 m、cm 或 mm。");
        return new ManifestDimensions(dims.Length, dims.Width, dims.Height, unit);
    }

    private static bool IsValidPositiveDimension(double value) =>
        double.IsFinite(value) && value > 0 && value <= 1_000_000;

    private static ManifestPivot ValidatePivot(ManifestPivot? pivot)
    {
        if (pivot is null)
            return new ManifestPivot("bottom_center", [0, 0, 0]);
        string conv = string.IsNullOrWhiteSpace(pivot.Convention) ? "bottom_center" : pivot.Convention.Trim().ToLowerInvariant();
        if (!ManifestCatalog.PivotConventions.Contains(conv, StringComparer.Ordinal))
            throw InvalidManifest("枢轴约定不支持，请使用 bottom_center / bottom_left_back / center / origin / custom。");
        double[] offset = ValidateVector3(pivot.Offset ?? [0, 0, 0], "枢轴偏移", mustBePositive: false);
        return new ManifestPivot(conv, offset);
    }

    private static ManifestTransform ValidateTransform(ManifestTransform? transform)
    {
        if (transform is null)
            return new ManifestTransform([0, 0, 0], [0, 0, 0], [1, 1, 1]);
        double[] pos = ValidateVector3(transform.Position ?? [0, 0, 0], "变换位置", mustBePositive: false);
        double[] rot = ValidateVector3(transform.RotationDeg ?? [0, 0, 0], "变换旋转", mustBePositive: false);
        double[] scale = ValidateVector3(transform.Scale ?? [1, 1, 1], "变换缩放", mustBePositive: true);
        return new ManifestTransform(pos, rot, scale);
    }

    private static double[] ValidateVector3(double[] values, string label, bool mustBePositive)
    {
        if (values is null || values.Length != 3)
            throw InvalidManifest($"{label} 必须包含 3 个数值 [X, Y, Z]。");
        for (int i = 0; i < 3; i++)
        {
            double v = values[i];
            if (!double.IsFinite(v) || Math.Abs(v) > 1_000_000)
                throw InvalidManifest($"{label} 包含非法数值（NaN、无穷或越界）。");
            if (mustBePositive && v <= 0)
                throw InvalidManifest($"{label} 的各轴分量必须大于 0。");
        }
        return [values[0], values[1], values[2]];
    }

    private static ManifestMaterialSlot[] ValidateMaterialSlots(ManifestMaterialSlot[]? slots)
    {
        if (slots is null || slots.Length == 0)
            return [];
        if (slots.Length > 32)
            throw InvalidManifest("单个条目的材质槽不能超过 32 个。");
        var result = new List<ManifestMaterialSlot>(slots.Length);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ManifestMaterialSlot slot in slots)
        {
            if (slot is null)
                continue;
            string slotName = (slot.SlotName ?? string.Empty).Trim();
            if (slotName.Length is 0 or > 100 || slotName.Any(char.IsControl))
                throw InvalidManifest("材质槽名称必须为 1–100 个非控制字符。");
            if (!names.Add(slotName))
                throw InvalidManifest($"材质槽名称重复：{slotName}。");
            string mode = string.IsNullOrWhiteSpace(slot.Mode) ? "tileable" : slot.Mode.Trim().ToLowerInvariant();
            if (!ManifestCatalog.MaterialModes.Contains(mode, StringComparer.Ordinal))
                throw InvalidManifest($"不支持的材质槽模式：{slot.Mode}。");
            string? linkedCode = string.IsNullOrWhiteSpace(slot.LinkedCode) ? null : slot.LinkedCode.Trim().ToUpperInvariant();
            if (linkedCode is not null && !ItemCodeRegex.IsMatch(linkedCode))
                throw InvalidManifest($"材质槽关联编号格式非法：{linkedCode}。");
            if (slot.UvScaleMeters is double uv && (!double.IsFinite(uv) || uv <= 0 || uv > 10000))
                throw InvalidManifest("材质槽 UV 比例必须为大于 0 的有限数值。");
            result.Add(new ManifestMaterialSlot(slotName, mode, linkedCode, slot.UvScaleMeters));
        }
        return [.. result];
    }

    private static ManifestSourceInfo ValidateSourceAndLicense(ManifestSourceInfo? source)
    {
        source ??= new ManifestSourceInfo();
        string route = string.IsNullOrWhiteSpace(source.Route) ? "custom_modeling" : source.Route.Trim().ToLowerInvariant();
        if (!ManifestCatalog.SourceRoutes.Contains(route, StringComparer.Ordinal))
            throw InvalidManifest($"不支持的资产来源类型：{source.Route}。");

        string? originNote = NormalizeOptionalShortText(source.OriginNote, 240, "来源说明");
        string? licenseType = NormalizeOptionalShortText(source.LicenseType, 120, "许可类型");
        string? author = NormalizeOptionalShortText(source.Author, 120, "作者/归属");
        string? licenseUrl = ValidateOptionalHttpUrl(source.LicenseUrl, "许可链接");
        string? sourceUrl = ValidateOptionalHttpUrl(source.SourceUrl, "来源链接");

        if (route == "online")
        {
            if (string.IsNullOrWhiteSpace(licenseType) ||
                string.IsNullOrWhiteSpace(author) ||
                (string.IsNullOrWhiteSpace(sourceUrl) && string.IsNullOrWhiteSpace(licenseUrl)))
            {
                throw new ProjectException(
                    "manifest_missing_license",
                    "在线来源资产必须填写许可类型、作者/归属以及来源链接或许可链接。");
            }
        }
        else if (route == "cc0")
        {
            if (string.IsNullOrWhiteSpace(licenseType) ||
                (string.IsNullOrWhiteSpace(sourceUrl) && string.IsNullOrWhiteSpace(licenseUrl)))
            {
                throw new ProjectException(
                    "manifest_missing_license",
                    "CC0 来源资产必须填写许可类型（如 CC0-1.0）以及来源链接或许可链接。");
            }
        }

        return new ManifestSourceInfo(route, originNote, licenseType, author, licenseUrl, sourceUrl);
    }

    private static string? ValidateOptionalHttpUrl(string? raw, string label)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        string clean = raw.Trim();
        if (clean.Length > 512 || clean.Any(char.IsControl))
            throw new ProjectException("manifest_invalid_url", $"{label} 长度或字符非法。");
        if (!Uri.TryCreate(clean, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ProjectException("manifest_invalid_url", $"{label} 必须是合法的 http:// 或 https:// 链接且不含账号凭证。");
        }
        return clean;
    }

    private static string[] NormalizeDependencyCodes(string[]? rawCodes)
    {
        if (rawCodes is null || rawCodes.Length == 0)
            return [];
        var result = new List<string>(rawCodes.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in rawCodes)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            string clean = raw.Trim().ToUpperInvariant();
            if (!ItemCodeRegex.IsMatch(clean))
                throw new ProjectException("manifest_missing_dependency", $"依赖编号「{raw}」格式无效。");
            if (seen.Add(clean))
                result.Add(clean);
        }
        return [.. result];
    }

    private static void ValidateManifestDependencies(
        List<ManifestItem> siblings,
        Guid candidateItemId,
        string candidateCode,
        string[] candidateDependsOn,
        ManifestMaterialSlot[] candidateMaterialSlots)
    {
        var graph = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (ManifestItem sib in siblings)
        {
            if (sib.ItemId == candidateItemId)
                continue;
            graph[sib.Code] = CollectAllReferencedCodes(sib.DependsOnCodes, sib.MaterialSlots);
        }
        graph[candidateCode] = CollectAllReferencedCodes(candidateDependsOn, candidateMaterialSlots);
        ValidateDependencyGraph(graph);
    }

    private static void ValidateDependencyGraph(Dictionary<string, string[]> graph)
    {
        foreach ((string code, string[] deps) in graph)
        {
            foreach (string dep in deps)
            {
                if (string.Equals(code, dep, StringComparison.OrdinalIgnoreCase))
                    throw new ProjectException("manifest_cycle_dependency", $"检测到自依赖/自引用：{code} -> {code}。");
                if (!graph.ContainsKey(dep))
                    throw new ProjectException("manifest_missing_dependency", $"条目 {code} 引用的目标条目 {dep} 不存在于当前清单中。");
            }
        }

        var color = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var stack = new List<string>();
        var stackIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void Dfs(string node)
        {
            color[node] = 1;
            stackIndex[node] = stack.Count;
            stack.Add(node);

            foreach (string next in graph[node])
            {
                int state = color.GetValueOrDefault(next, 0);
                if (state == 1)
                {
                    int start = stackIndex[next];
                    IEnumerable<string> cycleNodes = stack.Skip(start).Append(next);
                    throw new ProjectException(
                        "manifest_cycle_dependency",
                        $"检测到循环依赖/材质槽环路：{string.Join(" -> ", cycleNodes)}。");
                }
                if (state == 0)
                    Dfs(next);
            }

            stack.RemoveAt(stack.Count - 1);
            stackIndex.Remove(node);
            color[node] = 2;
        }

        foreach (string node in graph.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (color.GetValueOrDefault(node, 0) == 0)
                Dfs(node);
        }
    }

    private string[] ValidateFileRefs(string[]? refs)
    {
        if (refs is null || refs.Length == 0)
            return [];
        if (refs.Length > 32)
            throw InvalidManifest("单个条目的文件引用不能超过 32 条。");
        var list = new List<string>(refs.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in refs)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            string clean = StoragePaths.ValidateProjectRelativeFileRef(root, raw);
            if (seen.Add(clean))
                list.Add(clean);
        }
        return [.. list];
    }

    private static double ValidateGridUnit(double gridUnitMeters)
    {
        if (!double.IsFinite(gridUnitMeters) || gridUnitMeters <= 0 || gridUnitMeters > 1000)
            throw InvalidManifest("网格模数必须为大于 0 且不超过 1000 米的有限数值。");
        return gridUnitMeters;
    }

    private static string NormalizeCoordinatePreset(string? preset)
    {
        string clean = string.IsNullOrWhiteSpace(preset) ? "blender" : preset.Trim().ToLowerInvariant();
        if (!ManifestCatalog.CoordinatePresets.Contains(clean, StringComparer.Ordinal))
            throw InvalidManifest("坐标预设仅支持 blender 或 apeiform。");
        return clean;
    }

    private static string NormalizeItemStatus(string? status)
    {
        string clean = string.IsNullOrWhiteSpace(status) ? "planned" : status.Trim().ToLowerInvariant();
        if (!ManifestCatalog.ItemStatuses.Contains(clean, StringComparer.Ordinal))
            throw InvalidManifest($"不支持的条目状态：{status}。");
        return clean;
    }

    private static string NormalizeConflictStrategy(string? strategy)
    {
        string clean = string.IsNullOrWhiteSpace(strategy) ? "reject" : strategy.Trim().ToLowerInvariant();
        if (!ManifestCatalog.ImportConflictStrategies.Contains(clean, StringComparer.Ordinal))
            throw InvalidManifest("导入冲突处理策略仅支持 reject / skip / overwrite / rename。");
        return clean;
    }

    private static string NormalizeCallerSource(string? source)
    {
        string clean = string.IsNullOrWhiteSpace(source) ? "agent" : source.Trim().ToLowerInvariant();
        if (!ManifestCatalog.CallerSources.Contains(clean, StringComparer.Ordinal))
            throw new ProjectException("invalid_manifest_source", "调用来源必须为 ui 或 agent。");
        return clean;
    }

    private static string? NormalizeOptionalShortText(string? value, int maxLen, string label)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        string clean = value.Trim();
        if (clean.Length > maxLen || clean.Any(char.IsControl))
            throw InvalidManifest($"{label} 长度不能超过 {maxLen} 且不能包含控制字符。");
        return clean;
    }

    private static string? NormalizeOptionalNote(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        string clean = value.Trim();
        if (clean.Length > maxLen)
            clean = clean[..maxLen];
        return RedactManifestSecrets(clean);
    }

    internal static string RedactManifestSecrets(string input)
    {
        if (string.IsNullOrEmpty(input))
            return input;
        string s = RedactBearerRegex.Replace(input, "Bearer [redacted]");
        s = RedactKeyTokenRegex.Replace(s, "[redacted]");
        s = RedactKeyValueRegex.Replace(s, "$1=[redacted]");
        return s;
    }

    private static string ComputeItemContentSha256(
        string code,
        string name,
        string category,
        string? subCategory,
        ManifestDimensions dims,
        ManifestPivot pivot,
        ManifestMaterialSlot[] slots,
        ManifestSourceInfo source,
        string status,
        string[] dependsOn,
        ManifestTransform transform,
        Guid[] linkedNodeIds,
        Guid? assetId,
        string[] fileRefs,
        string? notes)
    {
        byte[] canonical = JsonSerializer.SerializeToUtf8Bytes(new
        {
            code, name, category, subCategory, dims, pivot, slots, source,
            status, dependsOn, transform, linkedNodeIds, assetId, fileRefs, notes,
        }, Json);
        return StoragePaths.Digest(canonical);
    }

    private static ManifestHeaderRow ReadManifestHeaderRow(SqliteDatabase.Statement row) => new(
        ReadId(row.Text(0)),
        row.TextOrNull(1) is { Length: > 0 } cid ? ReadId(cid) : null,
        row.Text(2),
        row.Integer(3),
        row.Real(4),
        row.Text(5),
        row.TextOrNull(6),
        ParseTimestamp(row.Text(7)),
        ParseTimestamp(row.Text(8)));

    private static ManifestItem ReadManifestItemRow(SqliteDatabase.Statement row)
    {
        Guid itemId = ReadId(row.Text(0));
        Guid manifestId = ReadId(row.Text(1));
        long revision = row.Integer(2);
        string code = row.Text(3);
        string name = row.Text(4);
        string category = row.Text(5);
        string? subCategory = row.TextOrNull(6);
        var dims = new ManifestDimensions(row.Real(7), row.Real(8), row.Real(9), row.Text(10));
        ManifestPivot pivot = DeserializeJsonOrDefault(row.Text(11), new ManifestPivot("bottom_center", [0, 0, 0]));
        ManifestMaterialSlot[] slots = DeserializeJsonOrDefault(row.Text(12), Array.Empty<ManifestMaterialSlot>());
        ManifestSourceInfo source = DeserializeJsonOrDefault(row.Text(13), new ManifestSourceInfo());
        string status = row.Text(14);
        string[] dependsOn = DeserializeJsonOrDefault(row.Text(15), Array.Empty<string>());
        ManifestTransform transform = DeserializeJsonOrDefault(row.Text(16), new ManifestTransform([0, 0, 0], [0, 0, 0], [1, 1, 1]));
        Guid[] linkedNodeIds = DeserializeJsonOrDefault(row.Text(17), Array.Empty<Guid>());
        Guid? assetId = row.TextOrNull(18) is { Length: > 0 } aid ? ReadId(aid) : null;
        string[] fileRefs = DeserializeJsonOrDefault(row.Text(19), Array.Empty<string>());
        string? notes = row.TextOrNull(20);
        string lastModifiedBy = row.Text(21);
        bool pendingApproval = row.Integer(22) != 0;
        string? prevApproved = row.TextOrNull(23);
        string? pendingNote = row.TextOrNull(24);
        DateTimeOffset createdAt = ParseTimestamp(row.Text(25));
        DateTimeOffset updatedAt = ParseTimestamp(row.Text(26));

        string contentSha = ComputeItemContentSha256(
            code, name, category, subCategory, dims, pivot, slots, source,
            status, dependsOn, transform, linkedNodeIds, assetId, fileRefs, notes);

        return new ManifestItem(
            itemId, manifestId, revision, contentSha, code, name, category, subCategory,
            dims, pivot, slots, source, status, dependsOn, transform,
            linkedNodeIds, assetId, fileRefs, notes,
            lastModifiedBy, pendingApproval, prevApproved, pendingNote,
            createdAt, updatedAt);
    }

    private static ManifestAuditEntry ReadManifestAuditRow(SqliteDatabase.Statement row) => new(
        ReadId(row.Text(0)),
        row.TextOrNull(1) is { Length: > 0 } mid ? ReadId(mid) : null,
        row.TextOrNull(2),
        row.TextOrNull(3) is { Length: > 0 } iid ? ReadId(iid) : null,
        row.TextOrNull(4),
        row.TextOrNull(5) is { Length: > 0 } gid ? ReadId(gid) : null,
        row.Text(6),
        row.Text(7),
        row.TextOrNull(8),
        row.TextOrNull(9),
        row.TextOrNull(10),
        ParseTimestamp(row.Text(11)));

    private static T DeserializeJsonOrDefault<T>(string json, T fallback)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, Json) ?? fallback;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }

    private static ProjectException InvalidManifest(string message) => new("invalid_manifest_data", message);

    private sealed record ManifestHeaderRow(
        Guid Id,
        Guid? CanvasId,
        string Name,
        long Revision,
        double GridUnitMeters,
        string CoordinatePreset,
        string? Notes,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt);

    private sealed record ValidatedItem(
        string Code,
        string Name,
        string Category,
        string? SubCategory,
        ManifestDimensions Dimensions,
        ManifestPivot Pivot,
        ManifestMaterialSlot[] MaterialSlots,
        ManifestSourceInfo Source,
        string Status,
        string[] DependsOnCodes,
        ManifestTransform Transform,
        Guid[] LinkedNodeIds,
        Guid? AssetId,
        string[] FileRefs,
        string? Notes);

    private sealed record PendingGateAudit(
        Guid AuditId,
        Guid? ManifestId,
        string? ManifestNameSnapshot,
        string GateCode,
        Guid GateNodeId,
        string Action,
        string ActorSource,
        string FromStatus,
        string ToStatus,
        string Note,
        string RequestDigest,
        string CreatedAtText);

    private sealed record ManifestExportPayload(
        int SchemaVersion,
        DateTimeOffset ExportedAt,
        ManifestExportMeta Manifest,
        ManifestExportItem[] Items);

    private sealed record ManifestExportMeta(
        string Name,
        double GridUnitMeters,
        string CoordinatePreset,
        string? Notes);

    private sealed record ManifestExportItem(
        string? Code,
        string Name,
        string Category,
        string? SubCategory,
        ManifestDimensions? Dimensions,
        ManifestPivot? Pivot,
        ManifestMaterialSlot[]? MaterialSlots,
        ManifestSourceInfo? Source,
        string? Status,
        string[]? DependsOnCodes,
        ManifestTransform? Transform,
        Guid[]? LinkedNodeIds,
        Guid? AssetId,
        string[]? FileRefs,
        string? Notes);
}
