using System.Globalization;
using System.Text;
using System.Text.Json;
using Apeiform.Contracts;

namespace Apeiform.Storage;

public sealed record AgentManifestCreateSpec(
    Guid ManifestId,
    string Name,
    Guid? CanvasId,
    double GridUnitMeters = 0.25,
    string CoordinatePreset = "blender",
    string? Notes = null);

public sealed record AgentTurnDeleteBudgetResult(
    bool Allowed,
    int BaselineNodeCount,
    int AlreadyDeletedInTurn,
    int RequestedDeleteCount,
    int CumulativeDeletedCount,
    string? DenyReason,
    int AlreadyDeletedInSession = 0,
    int SessionCumulativeDeletedCount = 0);

public sealed partial class ProjectStore
{
    private const int MaxCanvasOpLogLimit = 200;
    public const int MaxAgentDeleteNodesPerTurn = 5;

    /// <summary>
    /// Writer-side respect for a claimed (in-flight) one-click undo. While a `canvas_intent` carrying an undo journal
    /// exists, the undo has already claimed its snapshot and is about to restore canvas + Manifests; any further
    /// canvas or Manifest write on this project would be overwritten by that restore, so it is refused (retryable)
    /// instead of being silently clobbered. Called at the start of every agent/UI write path.
    /// </summary>
    private void RequireNoPendingUndoInProject()
    {
        long pending = database.Query(
            "SELECT COUNT(1) FROM canvas_intent WHERE agent_journal_json IS NOT NULL AND json_extract(agent_journal_json, '$.kind')='undo'",
            r => r.Integer(0)).Single();
        if (pending > 0)
        {
            throw new ProjectException(
                "agent_undo_in_progress",
                "一键撤销正在进行中，画布与资产清单写入暂被排队拒绝；请稍后重试。",
                retryable: true);
        }
    }

    /// <summary>Write transaction that first refuses to run while a one-click undo is claimed and in flight.</summary>
    private void WriteTransaction(Action action)
    {
        RequireNoPendingUndoInProject();
        database.Transaction(action);
    }

    /// <summary>
    /// Creates append-only history and audit tables WITHOUT any ON DELETE CASCADE foreign keys,
    /// so deleting a session or canvas never destroys security audit trails or node ownership evidence.
    /// </summary>
    private static void CreateAgentCanvasHistoryTables(SqliteDatabase database) => database.Execute("""
        CREATE TABLE IF NOT EXISTS agent_canvas_turn_snapshot(
            id TEXT PRIMARY KEY,
            session_id TEXT NOT NULL,
            turn_id TEXT NOT NULL,
            canvas_id TEXT NOT NULL,
            before_revision INTEGER NOT NULL CHECK(before_revision >= 0),
            before_name TEXT NOT NULL,
            before_asset_ids_json TEXT NOT NULL,
            before_graph_json TEXT NOT NULL,
            before_manifests_json TEXT,
            after_revision INTEGER NOT NULL CHECK(after_revision >= 0),
            after_graph_json TEXT NOT NULL,
            after_manifest_digest TEXT,
            created_node_ids_json TEXT NOT NULL,
            modified_node_ids_json TEXT NOT NULL,
            deleted_node_ids_json TEXT NOT NULL,
            cumulative_deleted_count INTEGER NOT NULL DEFAULT 0 CHECK(cumulative_deleted_count >= 0),
            added_edges_count INTEGER NOT NULL DEFAULT 0,
            removed_edges_count INTEGER NOT NULL DEFAULT 0,
            manifest_items_changed_count INTEGER NOT NULL DEFAULT 0,
            created_manifest_ids_json TEXT NOT NULL,
            affected_manifest_ids_json TEXT NOT NULL DEFAULT '[]',
            after_manifest_digest_scope TEXT NOT NULL DEFAULT 'affected',
            undone INTEGER NOT NULL DEFAULT 0 CHECK(undone IN (0, 1)),
            undone_at TEXT,
            invalidated INTEGER NOT NULL DEFAULT 0 CHECK(invalidated IN (0, 1)),
            invalidated_at TEXT,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            UNIQUE(session_id, turn_id, canvas_id)
        ) STRICT;
        CREATE INDEX IF NOT EXISTS agent_canvas_turn_session ON agent_canvas_turn_snapshot(session_id, updated_at DESC);

        CREATE TABLE IF NOT EXISTS agent_canvas_op_log(
            id TEXT PRIMARY KEY,
            session_id TEXT NOT NULL,
            turn_id TEXT NOT NULL,
            canvas_id TEXT,
            tool_name TEXT NOT NULL,
            risk_level TEXT NOT NULL,
            decision TEXT NOT NULL,
            summary TEXT NOT NULL,
            details_json TEXT,
            created_at TEXT NOT NULL
        ) STRICT;
        CREATE INDEX IF NOT EXISTS agent_canvas_op_session ON agent_canvas_op_log(session_id, created_at DESC);

        -- Session + canvas scoped cumulative delete budget baseline (independent of turn snapshots, never reset by undo).
        CREATE TABLE IF NOT EXISTS agent_canvas_delete_budget(
            session_id TEXT NOT NULL,
            canvas_id TEXT NOT NULL,
            deleted_count INTEGER NOT NULL DEFAULT 0 CHECK(deleted_count >= 0),
            baseline_node_count INTEGER NOT NULL DEFAULT 0 CHECK(baseline_node_count >= 0),
            updated_at TEXT NOT NULL,
            PRIMARY KEY(session_id, canvas_id)
        ) STRICT;
        """);

    private static bool NeedsAgentCanvasHistoryV11Migration(SqliteDatabase database)
    {
        if (!HasColumn(database, "agent_canvas_turn_snapshot", "before_manifests_json") ||
            !HasColumn(database, "agent_canvas_turn_snapshot", "after_manifest_digest") ||
            !HasColumn(database, "agent_canvas_turn_snapshot", "cumulative_deleted_count") ||
            !HasColumn(database, "agent_canvas_turn_snapshot", "affected_manifest_ids_json") ||
            !HasColumn(database, "agent_canvas_turn_snapshot", "after_manifest_digest_scope") ||
            !HasColumn(database, "agent_canvas_turn_snapshot", "invalidated"))
        {
            return true;
        }
        return TableDdlContainsCascade(database, "agent_canvas_turn_snapshot") ||
               TableDdlContainsCascade(database, "agent_canvas_op_log");
    }

    private static bool TableDdlContainsCascade(SqliteDatabase database, string tableName)
    {
        string? sql = database.Query(
            "SELECT sql FROM sqlite_schema WHERE type='table' AND name=?",
            r => r.TextOrNull(0), tableName).SingleOrDefault();
        return sql is not null && sql.Contains("ON DELETE CASCADE", StringComparison.OrdinalIgnoreCase);
    }

    private static void MigrateAgentCanvasHistoryToV11(SqliteDatabase database)
    {
        bool hasBeforeManifests = HasColumn(database, "agent_canvas_turn_snapshot", "before_manifests_json");
        bool hasAfterDigest = HasColumn(database, "agent_canvas_turn_snapshot", "after_manifest_digest");
        bool hasCumDel = HasColumn(database, "agent_canvas_turn_snapshot", "cumulative_deleted_count");
        bool hasAffectedManifests = HasColumn(database, "agent_canvas_turn_snapshot", "affected_manifest_ids_json");
        bool hasInvalidated = HasColumn(database, "agent_canvas_turn_snapshot", "invalidated");
        bool hasDigestScope = HasColumn(database, "agent_canvas_turn_snapshot", "after_manifest_digest_scope");

        // SQLite keeps index names bound to the renamed table: a plain RENAME would make the subsequent
        // `CREATE INDEX IF NOT EXISTS agent_canvas_turn_session` a no-op (name already taken) and leave the
        // NEW table without its indexes. Drop the legacy indexes first so CreateAgentCanvasHistoryTables
        // recreates them on the new tables.
        database.Execute("DROP INDEX IF EXISTS agent_canvas_turn_session;");
        database.Execute("DROP INDEX IF EXISTS agent_canvas_op_session;");
        database.Execute("ALTER TABLE agent_canvas_turn_snapshot RENAME TO agent_canvas_turn_snapshot_v10;");
        database.Execute("ALTER TABLE agent_canvas_op_log RENAME TO agent_canvas_op_log_v10;");
        CreateAgentCanvasHistoryTables(database);

        string beforeManExpr = hasBeforeManifests ? "before_manifests_json" : "NULL";
        string afterDigExpr = hasAfterDigest ? "after_manifest_digest" : "NULL";
        string cumDelExpr = hasCumDel ? "cumulative_deleted_count" : "0";
        string affectedManExpr = hasAffectedManifests ? "affected_manifest_ids_json" : "'[]'";
        string invalidatedExpr = hasInvalidated ? "invalidated" : "0";
        string invalidatedAtExpr = hasInvalidated ? "invalidated_at" : "NULL";
        // Legacy snapshots stored a WHOLE-PROJECT digest; mark them so undo keeps comparing them the legacy way.
        string digestScopeExpr = hasDigestScope ? "after_manifest_digest_scope" : "'project'";

        database.Execute($"""
            INSERT INTO agent_canvas_turn_snapshot(
                id, session_id, turn_id, canvas_id, before_revision, before_name, before_asset_ids_json,
                before_graph_json, before_manifests_json, after_revision, after_graph_json, after_manifest_digest,
                created_node_ids_json, modified_node_ids_json, deleted_node_ids_json, cumulative_deleted_count,
                added_edges_count, removed_edges_count, manifest_items_changed_count, created_manifest_ids_json,
                affected_manifest_ids_json, after_manifest_digest_scope,
                undone, undone_at, invalidated, invalidated_at, created_at, updated_at
            )
            SELECT
                id, session_id, turn_id, canvas_id, before_revision, before_name, before_asset_ids_json,
                before_graph_json, {beforeManExpr}, after_revision, after_graph_json, {afterDigExpr},
                created_node_ids_json, modified_node_ids_json, deleted_node_ids_json, {cumDelExpr},
                added_edges_count, removed_edges_count, manifest_items_changed_count, created_manifest_ids_json,
                {affectedManExpr}, {digestScopeExpr},
                undone, undone_at, {invalidatedExpr}, {invalidatedAtExpr}, created_at, updated_at
            FROM agent_canvas_turn_snapshot_v10;

            INSERT INTO agent_canvas_op_log(
                id, session_id, turn_id, canvas_id, tool_name, risk_level, decision, summary, details_json, created_at
            )
            SELECT
                id, session_id, turn_id, canvas_id, tool_name, risk_level, decision, summary, details_json, created_at
            FROM agent_canvas_op_log_v10;

            DROP TABLE agent_canvas_turn_snapshot_v10;
            DROP TABLE agent_canvas_op_log_v10;
            """);

        // Defensive: guarantee every v11 index exists on the NEW tables (sqlite_master assertion, see S22).
        CreateAgentCanvasHistoryTables(database);
    }

    public AgentCanvasOpLogEntry AppendAgentCanvasOpLog(
        Guid sessionId,
        Guid turnId,
        Guid? canvasId,
        string toolName,
        string riskLevel,
        string decision,
        string summary,
        string? detailsJson = null) => InProject(() =>
    {
        RequireAgentSessionExists(sessionId);
        Guid opId = Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowText = FormatTimestamp(now);
        PendingOpLog op = BuildSanitizedOpLog(opId, sessionId, turnId, canvasId, toolName, riskLevel, decision, summary, detailsJson, nowText);

        database.Transaction(() => InsertAgentOpLogInTransaction(op));

        return new AgentCanvasOpLogEntry(op.OpId, op.SessionId, op.TurnId, op.CanvasId, op.ToolName, op.RiskLevel, op.Decision, op.Summary, op.DetailsJson, now);
    });

    /// <summary>
    /// Evaluates the cumulative SESSION + CANVAS deletion budget (preventing repeated small-batch deletes across turns,
    /// or after an undo, from wiping the canvas). The baseline is persisted independently of turn snapshots and is
    /// never reset by undo. Checked before permission prompts and re-checked inside the final atomic save path.
    /// </summary>
    public AgentTurnDeleteBudgetResult CheckAgentTurnDeleteBudget(
        Guid sessionId,
        Guid turnId,
        Guid canvasId,
        int requestedDeleteCount,
        int maxPerTurn = MaxAgentDeleteNodesPerTurn) => InProject(() =>
            EvaluateTurnDeleteBudgetCore(sessionId, turnId, canvasId, requestedDeleteCount, maxPerTurn));

    private sealed record DeleteBudgetRow(long DeletedCount, long BaselineNodeCount);

    private DeleteBudgetRow? ReadDeleteBudget(Guid sessionId, Guid canvasId) =>
        database.Query(
            "SELECT deleted_count, baseline_node_count FROM agent_canvas_delete_budget WHERE session_id=? AND canvas_id=?",
            row => new DeleteBudgetRow(row.Integer(0), row.Integer(1)), Id(sessionId), Id(canvasId)).SingleOrDefault();

    /// <summary>Consumes <paramref name="count"/> deletions against the persisted session+canvas budget. Must run inside the save transaction.</summary>
    private void ConsumeDeleteBudgetInTransaction(Guid sessionId, Guid canvasId, int count, int baselineNodeCount, string nowText)
    {
        if (count <= 0)
            return;
        DeleteBudgetRow? existing = ReadDeleteBudget(sessionId, canvasId);
        if (existing is null)
        {
            database.Execute(
                "INSERT INTO agent_canvas_delete_budget(session_id, canvas_id, deleted_count, baseline_node_count, updated_at) VALUES(?, ?, ?, ?, ?)",
                Id(sessionId), Id(canvasId), count, Math.Max(0, baselineNodeCount), nowText);
            return;
        }
        database.Execute(
            "UPDATE agent_canvas_delete_budget SET deleted_count=deleted_count+?, updated_at=? WHERE session_id=? AND canvas_id=?",
            count, nowText, Id(sessionId), Id(canvasId));
    }

    private AgentTurnDeleteBudgetResult EvaluateTurnDeleteBudgetCore(
        Guid sessionId,
        Guid turnId,
        Guid canvasId,
        int requestedDeleteCount,
        int maxPerTurn)
    {
        CanvasRow existingRow = database.Query(
            "SELECT id, revision, document_sha FROM canvas WHERE id=?",
            ReadCanvasRow, Id(canvasId)).SingleOrDefault()
            ?? throw new ProjectException("canvas_missing", "目标画布不存在。");
        CanvasDocument currentDoc = ReadIndexedCanvas(existingRow);
        CanvasGraph currentGraph = currentDoc.Graph ?? LegacyGraph(canvasId, currentDoc.AssetIds);
        return EvaluateDeleteBudgetAgainstBaseline(sessionId, canvasId, requestedDeleteCount, currentGraph.Nodes.Length, maxPerTurn);
    }

    private AgentTurnDeleteBudgetResult EvaluateDeleteBudgetAgainstBaseline(
        Guid sessionId,
        Guid canvasId,
        int requestedDeleteCount,
        int preDeleteNodeCount,
        int maxPerSession)
    {
        if (requestedDeleteCount > maxPerSession)
        {
            return new AgentTurnDeleteBudgetResult(
                false, preDeleteNodeCount, 0, requestedDeleteCount, requestedDeleteCount,
                $"批量删除防护：单次最多删除 {maxPerSession} 个节点（本次请求 {requestedDeleteCount} 个），已拦截。",
                0, requestedDeleteCount);
        }

        // Persisted session+canvas baseline: survives turn changes, process restarts and undo. Undo never refunds it.
        DeleteBudgetRow? budget = ReadDeleteBudget(sessionId, canvasId);
        int alreadyDeleted = (int)Math.Min(budget?.DeletedCount ?? 0, int.MaxValue);
        int baselineNodes = budget is { BaselineNodeCount: > 0 }
            ? (int)Math.Min(budget.BaselineNodeCount, int.MaxValue)
            : preDeleteNodeCount + alreadyDeleted;

        int cumulative = checked(alreadyDeleted + Math.Max(0, requestedDeleteCount));
        if (cumulative > maxPerSession)
        {
            return new AgentTurnDeleteBudgetResult(
                false, baselineNodes, alreadyDeleted, requestedDeleteCount, cumulative,
                $"批量删除防护：单会话累计删除上限为 {maxPerSession} 个节点（本会话已删 {alreadyDeleted} 个，本次请求 {requestedDeleteCount} 个，累计 {cumulative} 个）。撤销不会重置该额度，如需继续请另开会话。",
                alreadyDeleted, cumulative);
        }
        if (baselineNodes >= 4 && cumulative * 2 >= baselineNodes)
        {
            return new AgentTurnDeleteBudgetResult(
                false, baselineNodes, alreadyDeleted, requestedDeleteCount, cumulative,
                $"批量删除防护：禁止单会话累计删除达到或超过画布一半节点（基线 {baselineNodes} 个，已删 {alreadyDeleted} 个 + 本次 {requestedDeleteCount} 个 = {cumulative} 个）。",
                alreadyDeleted, cumulative);
        }
        return new AgentTurnDeleteBudgetResult(true, baselineNodes, alreadyDeleted, requestedDeleteCount, cumulative, null, alreadyDeleted, cumulative);
    }

    /// <summary>
    /// Atomically saves an agent canvas mutation TOGETHER WITH any bundled manifest creations,
    /// turn-level before/after snapshot (including pre-turn Manifest snapshot), and operation audit log
    /// inside ONE single SQLite commit transaction backed by `canvas_intent.agent_journal_json`.
    /// </summary>
    public (CanvasSnapshot UpdatedCanvas, AgentTurnCanvasChangeRecord TurnRecord) SaveAgentCanvasMutation(
        Guid sessionId,
        Guid turnId,
        Guid canvasId,
        long expectedRevision,
        string canvasName,
        Guid[] nextAssetIds,
        CanvasGraph nextGraph,
        Guid[] addedNodeIds,
        Guid[] modifiedNodeIds,
        Guid[] deletedNodeIds,
        int addedEdgesDelta,
        int removedEdgesDelta,
        string opToolName,
        string opRiskLevel,
        string opDecision,
        string opSummary,
        string? opDetailsJson = null,
        int manifestItemsDelta = 0,
        AgentManifestCreateSpec[]? manifestsToCreate = null,
        int maxDeleteNodesPerTurn = MaxAgentDeleteNodesPerTurn) => InProject(() =>
    {
        // Respect a claimed in-flight undo BEFORE recovering: a writer must not silently finish someone else's undo
        // and then layer its own write on top. The undo is finished by the next plain open / the undo path itself.
        RequireNoPendingUndoInProject();
        Recover();
        RequireAgentSessionExists(sessionId);

        CanvasRow existingRow = database.Query(
            "SELECT id, revision, document_sha FROM canvas WHERE id=?",
            ReadCanvasRow, Id(canvasId)).SingleOrDefault()
            ?? throw new ProjectException("canvas_missing", "The selected canvas no longer exists.");
        if (existingRow.Revision != expectedRevision)
            throw new ProjectException("revision_conflict", "This canvas has a newer revision. Reload before retrying.", true);

        CanvasDocument beforeDoc = ReadIndexedCanvas(existingRow);
        CanvasGraph beforeGraph = beforeDoc.Graph ?? LegacyGraph(canvasId, beforeDoc.AssetIds);
        string cleanName = NormalizeName(canvasName);
        ValidateGraph(nextGraph);
        Guid[] resolvedAssetIds = nextAssetIds
            .Concat(CollectGraphAssetIds(nextGraph))
            .Distinct()
            .ToArray();
        CheckAssetIds(resolvedAssetIds);
        ValidateTaskGraphReferences(canvasId, nextGraph);
        // Every Manifest reference in the resulting graph (manifest nodes / stages / gates) must belong to the bound canvas.
        // Manifests this same mutation is about to create on the bound canvas are allowed (they exist at commit time).
        ValidateGraphManifestOwnership(canvasId, nextGraph, (manifestsToCreate ?? []).Select(m => m.ManifestId));

        // Enforce server-side anti-gate-tampering invariant: agent canvas writes may NEVER approve/reject gates or forge decision metadata.
        VerifyAgentDidNotTamperGates(beforeGraph, nextGraph);

        // Re-enforce cumulative per-turn delete budget right before preparing the atomic journal.
        if (deletedNodeIds.Length > 0)
        {
            AgentTurnDeleteBudgetResult budget = EvaluateTurnDeleteBudgetCore(sessionId, turnId, canvasId, deletedNodeIds.Length, maxDeleteNodesPerTurn);
            if (!budget.Allowed)
                throw new ProjectException("bulk_delete_blocked", budget.DenyReason ?? "批量删除防护触发。");
        }

        // Validate bundled manifest creations up-front before touching disk.
        AgentManifestCreateSpec[] cleanManifestSpecs = (manifestsToCreate ?? []).Select(spec =>
        {
            string mName = NormalizeName(spec.Name);
            double mGrid = ValidateGridUnit(spec.GridUnitMeters);
            string mPreset = NormalizeCoordinatePreset(spec.CoordinatePreset);
            string? mNotes = NormalizeOptionalNote(spec.Notes, 2000);
            // Bundled manifests are ALWAYS owned by the canvas being mutated; a caller-supplied foreign canvas is rejected.
            if (spec.CanvasId is Guid cid && cid != canvasId)
                throw new ProjectException("mcp_canvas_mismatch", "新建清单必须归属于当前授权画布。");
            return spec with { CanvasId = canvasId, Name = mName, GridUnitMeters = mGrid, CoordinatePreset = mPreset, Notes = mNotes };
        }).ToArray();

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowText = FormatTimestamp(now);
        long nextRevision = checked(expectedRevision + 1);

        // Capture full pre-turn Manifest state before any mutation in this turn so one-click undo restores Manifests too!
        TurnSnapshotFull? existingActive = database.Query(
            ReadTurnSnapshotFullSql + " WHERE session_id=? AND turn_id=? AND canvas_id=?",
            ReadTurnSnapshotFullRow, Id(sessionId), Id(turnId), Id(canvasId)).SingleOrDefault();
        string? beforeManifestsJson = (existingActive is null || existingActive.Record.Undone)
            ? CaptureProjectManifestSnapshotJson()
            : null;

        Guid[] createdManifestIds = cleanManifestSpecs.Select(m => m.ManifestId).Distinct().ToArray();
        PendingOpLog opLog = BuildSanitizedOpLog(
            Guid.NewGuid(), sessionId, turnId, canvasId, opToolName, opRiskLevel, opDecision, opSummary, opDetailsJson, nowText);

        var journal = new PendingAgentJournal(
            Kind: "mutation",
            SessionId: sessionId,
            TurnId: turnId,
            CanvasId: canvasId,
            NowText: nowText,
            BeforeRevision: beforeDoc.Revision,
            BeforeName: beforeDoc.Name,
            BeforeAssetIds: beforeDoc.AssetIds,
            BeforeGraphJson: JsonSerializer.Serialize(beforeGraph, Json),
            BeforeManifestsJson: beforeManifestsJson,
            AfterRevision: nextRevision,
            AfterGraphJson: JsonSerializer.Serialize(nextGraph, Json),
            AddedNodeIds: addedNodeIds,
            ModifiedNodeIds: modifiedNodeIds,
            DeletedNodeIds: deletedNodeIds,
            CumulativeDeletedDelta: deletedNodeIds.Length,
            AddedEdgesDelta: addedEdgesDelta,
            RemovedEdgesDelta: removedEdgesDelta,
            ManifestItemsDelta: manifestItemsDelta,
            CreatedManifestIds: createdManifestIds,
            AffectedManifestIds: createdManifestIds,
            ManifestsToCreate: cleanManifestSpecs,
            UndoSnapshotId: null,
            RestoreManifestsJson: null,
            OpLog: opLog);

        // Single journaled commit: canvas JSON + canvas table + bundled manifests + turn snapshot + op log.
        WriteCanvas(
            new CanvasDocument(CanvasSchemaVersion, canvasId, nextRevision, cleanName, resolvedAssetIds, nextGraph),
            existingRow,
            agentJournal: journal);

        CanvasRow updatedRow = database.Query(
            "SELECT id, revision, document_sha FROM canvas WHERE id=?",
            ReadCanvasRow, Id(canvasId)).Single();
        AgentTurnCanvasChangeRecord record = database.Query(
            ReadTurnSnapshotSql + " WHERE session_id=? AND turn_id=? AND canvas_id=?",
            ReadTurnSnapshotRow, Id(sessionId), Id(turnId), Id(canvasId)).Single();
        return (ReadIndexedCanvas(updatedRow).ToSnapshot(), record);
    });

    /// <summary>
    /// Atomically executes an agent Manifest item create/update together with its manifest audit row,
    /// turn snapshot (capturing full pre-turn Manifest state if first write in turn), and agent_canvas_op_log
    /// in ONE single SQLite transaction. Also re-verifies confirmed status inside the transaction!
    /// </summary>
    public ManifestItem SaveAgentManifestItemMutation(
        Guid sessionId,
        Guid turnId,
        Guid canvasId,
        string action,
        Guid manifestId,
        Guid? itemId,
        long expectedRevision,
        ManifestItemInput input,
        string? changeNote,
        string opRiskLevel,
        string opDecision,
        bool requireExplicitApprovalIfConfirmed) => InProject(() =>
    {
        RequireNoPendingUndoInProject();
        Recover();
        RequireAgentSessionExists(sessionId);

        CanvasRow canvasRow = database.Query(
            "SELECT id, revision, document_sha FROM canvas WHERE id=?",
            ReadCanvasRow, Id(canvasId)).SingleOrDefault()
            ?? throw new ProjectException("canvas_missing", "目标画布不存在。");
        CanvasDocument canvasDoc = ReadIndexedCanvas(canvasRow);
        CanvasGraph canvasGraph = canvasDoc.Graph ?? LegacyGraph(canvasId, canvasDoc.AssetIds);
        string canvasGraphJson = JsonSerializer.Serialize(canvasGraph, Json);

        Guid savedItemId = itemId ?? Guid.Empty;
        WriteTransaction(() =>
        {
            // Transaction-boundary re-verification: the manifest must belong to the authorized canvas at commit time.
            RequireManifestOwnedByCanvas(manifestId, canvasId);

            TurnSnapshotFull? existingActive = database.Query(
                ReadTurnSnapshotFullSql + " WHERE session_id=? AND turn_id=? AND canvas_id=?",
                ReadTurnSnapshotFullRow, Id(sessionId), Id(turnId), Id(canvasId)).SingleOrDefault();
            string? beforeManifestsJson = (existingActive is null || existingActive.Record.Undone)
                ? CaptureProjectManifestSnapshotJson()
                : null;

            if (string.Equals(action, "create", StringComparison.Ordinal))
            {
                savedItemId = CreateManifestItemInTransaction(manifestId, input, actor: "agent", changeNote);
            }
            else if (string.Equals(action, "update", StringComparison.Ordinal) && itemId is Guid eid && eid != Guid.Empty)
            {
                UpdateManifestItemInTransaction(
                    manifestId, eid, expectedRevision, input, actor: "agent", changeNote,
                    requireExplicitApprovalIfConfirmed: requireExplicitApprovalIfConfirmed);
                savedItemId = eid;
            }
            else
            {
                throw new ProjectException("invalid_manifest", "不支持的 Manifest 条目写入动作。");
            }

            ManifestItem saved = RequireManifestItem(manifestId, savedItemId);
            string nowText = FormatTimestamp(DateTimeOffset.UtcNow);

            UpsertTurnSnapshotInTransaction(
                sessionId, turnId, canvasId,
                canvasDoc.Revision, canvasDoc.Name, canvasDoc.AssetIds, canvasGraphJson,
                beforeManifestsJson,
                canvasDoc.Revision, canvasGraphJson,
                addedNodeIds: [], modifiedNodeIds: [], deletedNodeIds: [],
                cumulativeDeletedDelta: 0, addedEdgesDelta: 0, removedEdgesDelta: 0,
                manifestItemsDelta: 1, createdManifestIds: [], affectedManifestIds: [manifestId], nowText);

            string opSummary = string.Equals(action, "create", StringComparison.Ordinal)
                ? $"新增 Manifest 条目 {saved.Code} {saved.Name}"
                : $"更新 Manifest 条目 {saved.Code} {saved.Name}" + (saved.PendingApproval ? "（已转待确认）" : string.Empty);
            PendingOpLog opLog = BuildSanitizedOpLog(
                Guid.NewGuid(), sessionId, turnId, canvasId, "apeiform_manifest_write_item", opRiskLevel, opDecision, opSummary,
                JsonSerializer.Serialize(new { manifestId, itemId = saved.ItemId, code = saved.Code, pendingApproval = saved.PendingApproval }, Json),
                nowText);
            InsertAgentOpLogInTransaction(opLog);
        });

        return RequireManifestItem(manifestId, savedItemId);
    });

    /// <summary>Returns all node IDs created by the agent within the specified session (used to distinguish agent-created vs existing user nodes).</summary>
    public HashSet<Guid> GetAgentCreatedNodeIdsForSession(Guid sessionId) => InProject(() =>
    {
        if (sessionId == Guid.Empty)
            return new HashSet<Guid>();
        List<string> rows = database.Query(
            "SELECT created_node_ids_json FROM agent_canvas_turn_snapshot WHERE session_id=? AND undone=0",
            row => row.Text(0), Id(sessionId));
        var result = new HashSet<Guid>();
        foreach (string json in rows)
        {
            foreach (Guid id in ParseGuidArray(json))
                result.Add(id);
        }
        return result;
    });

    /// <summary>
    /// Reads persisted turn snapshots and append-only op logs for a session.
    /// Does NOT require the session row to still exist so audit trails remain readable even after session deletion.
    /// </summary>
    public AgentCanvasHistoryResult GetAgentCanvasHistory(Guid sessionId, Guid? turnId = null, int limit = 50) => InProject(() =>
    {
        if (sessionId == Guid.Empty)
            return new AgentCanvasHistoryResult([], []);
        int safeLimit = Math.Clamp(limit, 1, MaxCanvasOpLogLimit);

        List<AgentTurnCanvasChangeRecord> turns = turnId is Guid tid && tid != Guid.Empty
            ? database.Query(
                ReadTurnSnapshotSql + " WHERE session_id=? AND turn_id=? ORDER BY updated_at DESC",
                ReadTurnSnapshotRow, Id(sessionId), Id(tid))
            : database.Query(
                ReadTurnSnapshotSql + " WHERE session_id=? ORDER BY updated_at DESC LIMIT ?",
                ReadTurnSnapshotRow, Id(sessionId), safeLimit);

        List<AgentCanvasOpLogEntry> ops = turnId is Guid opTid && opTid != Guid.Empty
            ? database.Query(
                ReadOpLogSql + " WHERE session_id=? AND turn_id=? ORDER BY created_at DESC, rowid DESC LIMIT ?",
                ReadOpLogRow, Id(sessionId), Id(opTid), safeLimit)
            : database.Query(
                ReadOpLogSql + " WHERE session_id=? ORDER BY created_at DESC, rowid DESC LIMIT ?",
                ReadOpLogRow, Id(sessionId), safeLimit);

        return new AgentCanvasHistoryResult([.. turns], [.. ops]);
    });

    /// <summary>
    /// Atomically restores BOTH the canvas graph AND the exact pre-turn Manifest state (manifests + items + deps)
    /// recorded before the agent's first mutation in this turn, while keeping `manifest_audit_log` strictly append-only
    /// (appending a `manifest_turn_undo` record instead of erasing history).
    /// </summary>
    public AgentCanvasUndoTurnResult UndoAgentCanvasTurn(
        Guid sessionId,
        Guid turnId,
        bool forceIfModified = false) => InProject(() =>
    {
        Recover();

        // ---------------------------------------------------------------------------
        // Phase 1 (BEGIN IMMEDIATE): re-read EVERYTHING inside the write transaction and re-verify it there, so a
        // concurrent agent Manifest write or a concurrent second undo can never slip between the checks and the
        // commit. The snapshot is then conditionally claimed (undone=0 AND invalidated=0 -> 1) with the affected-row
        // count asserted, and the undo journal is inserted as a recoverable canvas_intent in the SAME transaction.
        // ---------------------------------------------------------------------------
        // Code-collision pre-check runs in its own transaction so a blocked undo leaves an audit trail even though
        // nothing is claimed or restored.
        PrecheckUndoCodeCollisions(sessionId, turnId);

        (CanvasRow currentRow, CanvasGraph beforeGraph, Guid[] safeAssetIds, Guid[] affectedManifestIds, bool shouldRestoreManifests,
            long restoredRevision, DateTimeOffset now, string nowText, CanvasIntent intent) = PrepareUndoInTransaction(sessionId, turnId, forceIfModified);

        // ---------------------------------------------------------------------------
        // Phase 2: write the canvas file and apply the pre-committed intent (idempotent re-application of the journal:
        // undone=1 / invalidation / scoped restore are all idempotent). A crash here is finished by Recover().
        // ---------------------------------------------------------------------------
        try
        {
            ApplyCanvasIntent(intent, retryableSave: true);
        }
        catch
        {
            // The file could not be advanced and the intent was dropped by ApplyCanvasIntent's rollback: release the
            // claim so the user can retry. If the intent is still present (file rollback itself failed), leave the claim
            // alone: Recover() will finish the undo atomically on next open.
            string? releaseError = null;
            int? releasedRows = null;
            try
            {
                database.Transaction(() =>
                {
                    bool intentStillPresent = database.Query(
                        "SELECT 1 FROM canvas_intent WHERE id=?", r => r.Integer(0), Id(intent.Id)).Count > 0;
                    if (intentStillPresent)
                    {
                        releasedRows = 1;
                        return;
                    }
                    PendingAgentJournal? journal = string.IsNullOrWhiteSpace(intent.AgentJournalJson)
                        ? null
                        : JsonSerializer.Deserialize<PendingAgentJournal>(intent.AgentJournalJson, Json);
                    if (journal?.UndoSnapshotId is Guid snapId && snapId != Guid.Empty)
                    {
                        int released = database.ExecuteChanges(
                            "UPDATE agent_canvas_turn_snapshot SET undone=0, undone_at=NULL WHERE id=? AND undone=1 AND invalidated=0",
                            Id(snapId));
                        releasedRows = released;
                    }
                });
            }
            catch (ProjectException ex)
            {
                releaseError = ex.Code;
            }
            catch (Exception ex)
            {
                releaseError = ex.GetType().Name;
            }
            if (releaseError is not null)
            {
                // The intent is gone but the snapshot claim could not be released: surface an explicit, diagnosable
                // state (an audit row was appended when the conditional release missed) instead of silently leaving a
                // permanently-undone snapshot with no trace. No promise that reopening alone repairs it.
                throw new ProjectException(
                    "save_in_doubt",
                    $"撤销未能完成且预占释放失败（{releaseError}）。画布与清单可能处于不一致状态，请先备份项目并检查审计日志后再重试撤销。",
                    retryable: true);
            }
            if (releasedRows.HasValue && releasedRows.Value != 1)
            {
                // The conditional release must hit exactly one row; a miss is audited in its OWN transaction (the release
                // transaction itself committed nothing) and surfaced explicitly.
                database.Transaction(() => InsertAuditRow(
                    null, null, null, null, null, "manifest_turn_undo_release_failed", "ui", null, null,
                    $"撤销回合 {turnId:D} 失败后释放预占未命中（影响行数 {releasedRows}，预期 1）；快照可能已被并发操作改变。",
                    FormatTimestamp(DateTimeOffset.UtcNow)));
                throw new ProjectException(
                    "save_in_doubt",
                    $"撤销未能完成且预占释放未命中预期快照（影响行数 {releasedRows}，预期 1）。画布与清单可能处于不一致状态，请先备份项目并检查审计日志。",
                    retryable: true);
            }
            throw;
        }

        TurnSnapshotFull? fresh = database.Query(
            ReadTurnSnapshotFullSql + " WHERE session_id=? AND turn_id=? ORDER BY updated_at DESC LIMIT 1",
            ReadTurnSnapshotFullRow, Id(sessionId), Id(turnId)).SingleOrDefault();
        AgentTurnCanvasChangeRecord updatedSummary = (fresh?.Record ?? new AgentTurnCanvasChangeRecord(
            Guid.Empty, sessionId, turnId, currentRow.Id, 0, 0, [], [], [], 0, 0, 0, [], [], false, null, now, now)) with
        {
            Undone = true, UndoneAt = now, UpdatedAt = now,
        };
        ProjectSnapshot projectSnap = GetSnapshot();
        return new AgentCanvasUndoTurnResult(true, currentRow.Id, restoredRevision, projectSnap, updatedSummary);
    });

    /// <summary>
    /// Recovery-time abandonment of a conflicted undo: the restore was refused because a Manifest write landed after the
    /// claim. Releases the claim, drops the intent and appends an audit row in ONE transaction so the project reopens
    /// cleanly and the abandonment is traceable.
    /// </summary>
    private void AbandonConflictedUndoInTransaction(CanvasIntent intent, ProjectException reason)
    {
        PendingAgentJournal? journal = string.IsNullOrWhiteSpace(intent.AgentJournalJson)
            ? null
            : JsonSerializer.Deserialize<PendingAgentJournal>(intent.AgentJournalJson, Json);
        string nowText = FormatTimestamp(DateTimeOffset.UtcNow);
        database.Transaction(() =>
        {
            if (journal?.UndoSnapshotId is Guid snapId && snapId != Guid.Empty)
            {
                int released = database.ExecuteChanges(
                    "UPDATE agent_canvas_turn_snapshot SET undone=0, undone_at=NULL, updated_at=? WHERE id=? AND undone=1 AND invalidated=0",
                    nowText, Id(snapId));
                if (released != 1)
                {
                    InsertAuditRow(
                        null, null, null, null, null, "manifest_turn_undo_release_failed", "ui", null, null,
                        $"放弃冲突撤销回合 {journal.TurnId:D} 时释放预占未命中（影响行数 {released}，预期 1）；快照可能已被并发操作改变。",
                        nowText);
                }
            }
            Guid? manifestId = journal?.AffectedManifestIds is not { Length: > 0 } affected
                ? null
                : affected[0];
            InsertAuditRow(
                manifestId, null, null, null, null, "manifest_turn_undo_abandoned", "ui", null, null,
                $"撤销 Agent 回合 {(journal?.TurnId ?? Guid.Empty):D} 已放弃：恢复提交前检测到并发清单写入（{reason.Message}）。画布与清单保持当前状态，未做任何覆盖。",
                nowText);
            database.Execute("DELETE FROM canvas_intent WHERE id=?", Id(intent.Id));
        });
    }

    private sealed record UndoValidation(
        CanvasRow CurrentRow,
        CanvasGraph BeforeGraph,
        Guid[] SafeAssetIds,
        Guid[] AffectedManifestIds,
        bool ShouldRestoreManifests,
        long RestoredRevision,
        DateTimeOffset Now,
        string NowText,
        CanvasIntent Intent);

    /// <summary>
    /// Detects occupied item codes for the would-be restore and, on conflict, records an append-only audit row in a
    /// SEPARATE committed transaction before raising `agent_undo_conflict` (so the failure itself is auditable and the
    /// restore transaction never has to be the one that rolls back).
    /// </summary>
    private void PrecheckUndoCodeCollisions(Guid sessionId, Guid turnId)
    {
        TurnSnapshotFull? snap = database.Query(
            ReadTurnSnapshotFullSql + " WHERE session_id=? AND turn_id=? ORDER BY updated_at DESC LIMIT 1",
            ReadTurnSnapshotFullRow, Id(sessionId), Id(turnId)).SingleOrDefault();
        if (snap is null || snap.Record.Undone || snap.Record.Invalidated || string.IsNullOrWhiteSpace(snap.BeforeManifestsJson))
            return;
        Guid[] affected = snap.Record.AffectedManifestIds.Concat(snap.Record.CreatedManifestIds).Distinct().ToArray();
        if (affected.Length == 0)
            return;
        List<(string Code, string ManifestId)> collisions = FindRestoreCodeCollisions(snap.BeforeManifestsJson, affected);
        if (collisions.Count == 0)
            return;

        string nowText = FormatTimestamp(DateTimeOffset.UtcNow);
        string detail = string.Join("; ", collisions.Select(c => $"{c.Code} 现由清单 {c.ManifestId} 占用"));
        database.Transaction(() =>
        {
            foreach ((string code, string holder) in collisions.OrderBy(c => c.Code, StringComparer.Ordinal))
            {
                Guid? holderId = Guid.TryParseExact(holder, "N", out Guid h) ? h : null;
                string? holderName = database.Query(
                    "SELECT name FROM modular_manifest WHERE id=?", r => r.TextOrNull(0), holder).SingleOrDefault();
                InsertAuditRow(
                    holderId, holderName, null, code, null, "manifest_turn_undo_blocked", "ui", null, null,
                    $"撤销 Agent 回合 {turnId:D} 被阻止：编码 {code} 已被清单「{holderName ?? holder}」占用，未做任何还原。",
                    nowText);
            }
        });
        throw new ProjectException(
            "agent_undo_conflict",
            $"无法还原 Manifest：本回合之前的条目编码已被其他清单占用（{detail}）。请先在 UI 中处理编码冲突后再撤销。",
            retryable: true);
    }

    private List<(string Code, string ManifestId)> FindRestoreCodeCollisions(string snapshotJson, Guid[] affectedIds)
    {
        TurnManifestSnapshot snapshot = JsonSerializer.Deserialize<TurnManifestSnapshot>(snapshotJson, Json)
            ?? throw Corrupt("Agent undo manifest snapshot JSON is invalid.");
        HashSet<string> affected = affectedIds.Select(Id).ToHashSet(StringComparer.Ordinal);
        var collisions = new List<(string Code, string ManifestId)>();
        foreach (ManifestItemBackup it in snapshot.Items)
        {
            if (!affected.Contains(it.ManifestId))
                continue;
            string? holder = database.Query(
                "SELECT manifest_id FROM manifest_item WHERE code=? COLLATE NOCASE",
                r => r.TextOrNull(0), it.Code).SingleOrDefault();
            if (holder is not null && !affected.Contains(holder))
                collisions.Add((it.Code, holder));
        }
        return collisions;
    }

    private sealed record SnapshotScope(
        Guid[] AffectedManifestIds,
        string? AfterManifestDigest,
        bool ProjectScopeDigest);

    private SnapshotScope ReadSnapshotScope(TurnSnapshotFull snap) => new(
        snap.Record.AffectedManifestIds.Concat(snap.Record.CreatedManifestIds).Distinct().ToArray(),
        snap.AfterManifestDigest,
        snap.ProjectScopeDigest);

    /// <summary>
    /// Runs all undo checks INSIDE a BEGIN IMMEDIATE transaction and claims the snapshot. Returns the fully built
    /// canvas intent (journal) that has already been persisted so a crash after this point is recovered atomically.
    /// </summary>
    private UndoValidation PrepareUndoInTransaction(Guid sessionId, Guid turnId, bool forceIfModified)
    {
        UndoValidation? result = null;
        database.Transaction(() =>
        {
            TurnSnapshotFull? snap = database.Query(
                ReadTurnSnapshotFullSql + " WHERE session_id=? AND turn_id=? ORDER BY updated_at DESC LIMIT 1",
                ReadTurnSnapshotFullRow, Id(sessionId), Id(turnId)).SingleOrDefault()
                ?? throw new ProjectException("agent_undo_missing", "未找到该回合的画布改动快照，无法撤销。");

            if (snap.Record.Undone)
                throw new ProjectException("agent_undo_already_done", "该回合的改动已经撤销。");
            if (snap.Record.Invalidated)
            {
                throw new ProjectException(
                    "agent_undo_invalidated",
                    "该回合建立在已撤销的更早回合之上，其快照已失效，禁止链式回滚。",
                    retryable: false);
            }

            CanvasRow currentRow = database.Query(
                "SELECT id, revision, document_sha FROM canvas WHERE id=?",
                ReadCanvasRow, Id(snap.Record.CanvasId)).SingleOrDefault()
                ?? throw new ProjectException("canvas_missing", "目标画布已不存在，无法撤销。");

            // Canvas drift is content-based (a later undo only bumps the revision with identical content).
            CanvasDocument currentDoc = ReadIndexedCanvas(currentRow);
            CanvasGraph currentGraph = currentDoc.Graph ?? LegacyGraph(currentRow.Id, currentDoc.AssetIds);
            string currentGraphJson = JsonSerializer.Serialize(currentGraph, Json);
            if (!forceIfModified && currentRow.Revision != snap.Record.AfterRevision &&
                !string.Equals(currentGraphJson, snap.AfterGraphJson, StringComparison.Ordinal))
            {
                throw new ProjectException(
                    "agent_undo_conflict",
                    $"画布在 Agent 改动后已被再次修改（期望修订 {snap.Record.AfterRevision}，当前 {currentRow.Revision}，内容不一致）。请确认后再覆盖还原。",
                    retryable: true);
            }

            // ---- Manifest drift detection, scoped to the affected manifests only ----
            SnapshotScope scope = ReadSnapshotScope(snap);
            if (!forceIfModified && !string.IsNullOrWhiteSpace(scope.AfterManifestDigest))
            {
                string currentDigest = scope.ProjectScopeDigest
                    ? ComputeProjectManifestDigest()               // legacy snapshot: whole-project fingerprint
                    : ComputeAffectedManifestDigest(scope.AffectedManifestIds);
                if (!string.Equals(currentDigest, scope.AfterManifestDigest, StringComparison.Ordinal))
                {
                    throw new ProjectException(
                        "agent_undo_conflict",
                        "本回合涉及的资产清单在 Agent 改动后已被再次修改（摘要不一致）。请确认后再覆盖还原。",
                        retryable: true);
                }
            }

            // ---- Non-latest turn guard (later active turn on the same session+canvas touched Manifests) ----
            if (!forceIfModified && HasLaterManifestTouchingTurn(snap))
            {
                throw new ProjectException(
                    "agent_undo_conflict",
                    "存在更晚的未撤销回合且其中包含 Manifest 改动；撤销本回合将破坏后续回合。请先撤销最新回合，或在桌面 UI 中强制还原。",
                    retryable: true);
            }

            CanvasGraph beforeGraph = JsonSerializer.Deserialize<CanvasGraph>(snap.BeforeGraphJson, Json)
                ?? throw Corrupt("Agent undo snapshot graph JSON is invalid.");
            Guid[] beforeAssetIds = ParseGuidArray(snap.BeforeAssetIdsJson);

            HashSet<Guid> existingAssets = database.Query("SELECT id FROM asset", r => ReadId(r.Text(0))).ToHashSet();
            Guid[] safeAssetIds = beforeAssetIds.Where(existingAssets.Contains).ToArray();
            ValidateGraph(beforeGraph);
            CheckAssetIds(safeAssetIds);
            ValidateTaskGraphReferences(snap.Record.CanvasId, beforeGraph);
            // The restored graph must not re-introduce a foreign / unowned manifest reference either.
            ValidateGraphManifestOwnership(snap.Record.CanvasId, beforeGraph);

            long restoredRevision = checked(currentRow.Revision + 1);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            string nowText = FormatTimestamp(now);

            bool shouldRestoreManifests = !string.IsNullOrWhiteSpace(snap.BeforeManifestsJson) && scope.AffectedManifestIds.Length > 0;

            PendingOpLog opLog = BuildSanitizedOpLog(
                Guid.NewGuid(),
                sessionId,
                turnId,
                snap.Record.CanvasId,
                "ui_undo_turn",
                "L1",
                "ui",
                $"一键撤销 Agent 本回合全部改动（画布还原至修订 {snap.Record.BeforeRevision} 对应内容，新修订 {restoredRevision}" +
                    (shouldRestoreManifests ? "，同步精确恢复本回合涉及的 Manifest 清单及条目" : string.Empty) + "）",
                JsonSerializer.Serialize(new
                {
                    restoredFromRevision = snap.Record.BeforeRevision,
                    restoredRevision,
                    revertedCreatedNodes = snap.Record.CreatedNodeIds.Length,
                    revertedModifiedNodes = snap.Record.ModifiedNodeIds.Length,
                    revertedDeletedNodes = snap.Record.DeletedNodeIds.Length,
                    restoredManifestSnapshot = shouldRestoreManifests,
                    affectedManifestIds = scope.AffectedManifestIds,
                }, Json),
                nowText);

            var journal = new PendingAgentJournal(
                Kind: "undo",
                SessionId: sessionId,
                TurnId: turnId,
                CanvasId: snap.Record.CanvasId,
                NowText: nowText,
                BeforeRevision: snap.Record.BeforeRevision,
                BeforeName: snap.BeforeName,
                BeforeAssetIds: safeAssetIds,
                BeforeGraphJson: snap.BeforeGraphJson,
                BeforeManifestsJson: null,
                AfterRevision: restoredRevision,
                AfterGraphJson: snap.BeforeGraphJson,
                AddedNodeIds: [],
                ModifiedNodeIds: [],
                DeletedNodeIds: [],
                CumulativeDeletedDelta: 0,
                AddedEdgesDelta: 0,
                RemovedEdgesDelta: 0,
                ManifestItemsDelta: 0,
                CreatedManifestIds: snap.Record.CreatedManifestIds,
                AffectedManifestIds: scope.AffectedManifestIds,
                ManifestsToCreate: [],
                UndoSnapshotId: snap.Record.SnapshotId,
                RestoreManifestsJson: shouldRestoreManifests ? snap.BeforeManifestsJson : null,
                // Fingerprint only when there is something to protect; the pre-commit re-check recomputes with the same scope.
                ExpectedAffectedDigest: scope.AffectedManifestIds.Length == 0
                    ? null
                    : scope.ProjectScopeDigest ? ComputeProjectManifestDigest() : ComputeAffectedManifestDigest(scope.AffectedManifestIds),
                OpLog: opLog,
                ExpectedDigestProjectScope: scope.ProjectScopeDigest);

            // Conditional claim: exactly one row must flip. A concurrent undo that claimed it first makes this throw
            // (and the transaction rolls back), so two undos of the same turn can never both succeed.
            int claimed = database.ExecuteChanges(
                "UPDATE agent_canvas_turn_snapshot SET undone=1, undone_at=?, updated_at=? WHERE id=? AND undone=0 AND invalidated=0",
                nowText, nowText, Id(snap.Record.SnapshotId));
            if (claimed != 1)
                throw new ProjectException("agent_undo_already_done", "该回合的改动已经撤销。");

            // Recoverable journal: if the process dies before the canvas file is advanced, Recover() finishes the undo.
            var document = new CanvasDocument(CanvasSchemaVersion, snap.Record.CanvasId, restoredRevision, snap.BeforeName, safeAssetIds, beforeGraph);
            string payload = System.Text.Encoding.UTF8.GetString(Encode(document));
            var intent = new CanvasIntent(
                document.CanvasId,
                currentRow.Revision,
                currentRow.Sha,
                StoragePaths.Digest(System.Text.Encoding.UTF8.GetBytes(payload)),
                payload,
                null,
                JsonSerializer.Serialize(journal, Json));
            database.Execute(
                "INSERT INTO canvas_intent(id, previous_revision, previous_sha, next_sha, document, audit_json, agent_journal_json) VALUES(?, ?, ?, ?, ?, ?, ?)",
                Id(intent.Id), intent.PreviousRevision, intent.PreviousSha, intent.NextSha, intent.Document, intent.AuditJson, intent.AgentJournalJson);

            result = new UndoValidation(currentRow, beforeGraph, safeAssetIds, scope.AffectedManifestIds, shouldRestoreManifests, restoredRevision, now, nowText, intent);
        });
        return result ?? throw Corrupt("Undo preparation did not produce a journal.");
    }

    /// <summary>
    /// True when a later (higher rowid) snapshot on the same session+canvas is still active (not undone / not invalidated)
    /// and touched Manifests. Such a turn makes the current one non-latest for Manifest purposes.
    /// </summary>
    private bool HasLaterManifestTouchingTurn(TurnSnapshotFull snap) =>
        database.Query(
            ReadTurnSnapshotSql + " WHERE session_id=? AND canvas_id=? AND rowid > (SELECT rowid FROM agent_canvas_turn_snapshot WHERE id=?) AND undone=0 AND invalidated=0",
            ReadTurnSnapshotRow, Id(snap.Record.SessionId), Id(snap.Record.CanvasId), Id(snap.Record.SnapshotId))
        .Any(later => later.AffectedManifestIds.Length > 0 || later.CreatedManifestIds.Length > 0 || later.ManifestItemsChangedCount > 0);

    /// <summary>
    /// Executes the DB side of an agent mutation or turn-undo journal inside `ApplyCanvasIntent`'s single SQLite transaction.
    /// Idempotent under crash recovery (`Recover()`).
    /// </summary>
    private void ApplyPendingAgentJournalInTransaction(PendingAgentJournal journal)
    {
        if (string.Equals(journal.Kind, "mutation", StringComparison.Ordinal))
        {
            if (journal.DeletedNodeIds.Length > 0)
            {
                // Transaction-boundary re-check of the persisted session+canvas delete budget. Uses the journal's own
                // pre-deletion graph as the canvas baseline (the canvas row has already been advanced inside this
                // transaction). Idempotent under crash recovery: a rolled-back transaction never consumed budget.
                CanvasGraph preDeleteGraph = JsonSerializer.Deserialize<CanvasGraph>(journal.BeforeGraphJson, Json)
                    ?? throw Corrupt("Agent journal before-graph JSON is invalid.");
                AgentTurnDeleteBudgetResult budget = EvaluateDeleteBudgetAgainstBaseline(
                    journal.SessionId, journal.CanvasId, journal.DeletedNodeIds.Length, preDeleteGraph.Nodes.Length, MaxAgentDeleteNodesPerTurn);
                if (!budget.Allowed)
                    throw new ProjectException("bulk_delete_blocked", budget.DenyReason ?? "批量删除防护触发。");
                ConsumeDeleteBudgetInTransaction(journal.SessionId, journal.CanvasId, journal.DeletedNodeIds.Length, budget.BaselineNodeCount, journal.NowText);
            }

            foreach (AgentManifestCreateSpec spec in journal.ManifestsToCreate ?? [])
            {
                bool alreadyExists = database.Query(
                    "SELECT 1 FROM modular_manifest WHERE id=?",
                    r => r.Integer(0), Id(spec.ManifestId)).Count > 0;
                if (!alreadyExists)
                {
                    database.Execute(
                        """
                        INSERT INTO modular_manifest(
                            id, canvas_id, name, revision, grid_unit_meters, coordinate_preset, notes, created_at, updated_at
                        ) VALUES(?, ?, ?, 0, ?, ?, ?, ?, ?)
                        """,
                        Id(spec.ManifestId),
                        Id(journal.CanvasId),
                        spec.Name,
                        spec.GridUnitMeters,
                        spec.CoordinatePreset,
                        spec.Notes,
                        journal.NowText,
                        journal.NowText);

                    InsertAuditRow(spec.ManifestId, spec.Name, null, null, null, "manifest_create", "agent", null, null,
                        $"创建资产清单「{spec.Name}」", journal.NowText);
                }
            }

            // Transaction-boundary re-check: the graph actually being committed must not reference a foreign / unowned manifest
            // (e.g. a manifest re-bound or deleted between the pre-check and this commit).
            CanvasGraph committedGraph = JsonSerializer.Deserialize<CanvasGraph>(journal.AfterGraphJson, Json)
                ?? throw Corrupt("Agent journal after-graph JSON is invalid.");
            ValidateGraphManifestOwnership(journal.CanvasId, committedGraph);
            UpsertTurnSnapshotInTransaction(
                journal.SessionId,
                journal.TurnId,
                journal.CanvasId,
                journal.BeforeRevision,
                journal.BeforeName,
                journal.BeforeAssetIds,
                journal.BeforeGraphJson,
                journal.BeforeManifestsJson,
                journal.AfterRevision,
                journal.AfterGraphJson,
                journal.AddedNodeIds,
                journal.ModifiedNodeIds,
                journal.DeletedNodeIds,
                journal.CumulativeDeletedDelta,
                journal.AddedEdgesDelta,
                journal.RemovedEdgesDelta,
                journal.ManifestItemsDelta,
                journal.CreatedManifestIds,
                journal.AffectedManifestIds ?? [],
                journal.NowText);

            InsertAgentOpLogInTransaction(journal.OpLog);
        }
        else if (string.Equals(journal.Kind, "undo", StringComparison.Ordinal))
        {
            // ---- Final re-verification immediately before the restore is committed (same transaction) ----
            if (journal.UndoSnapshotId is not Guid claimedId || claimedId == Guid.Empty)
                throw Corrupt("Undo journal has no snapshot id.");
            long claimState = database.Query(
                "SELECT undone FROM agent_canvas_turn_snapshot WHERE id=?",
                r => r.Integer(0), Id(claimedId)).SingleOrDefault();
            if (claimState != 1)
                throw new ProjectException("agent_undo_already_done", "该回合的撤销预占已不存在，恢复已中止。");
            Guid[] affectedNow = journal.AffectedManifestIds ?? [];
            if (!string.IsNullOrWhiteSpace(journal.ExpectedAffectedDigest))
            {
                string liveDigest = journal.ExpectedDigestProjectScope
                    ? ComputeProjectManifestDigest()
                    : ComputeAffectedManifestDigest(affectedNow);
                if (!string.Equals(liveDigest, journal.ExpectedAffectedDigest, StringComparison.Ordinal))
                {
                    throw new ProjectException(
                        "agent_undo_conflict",
                        "本回合涉及的资产清单在撤销提交前再次被修改，已中止恢复以避免覆盖并发写入。",
                        retryable: true);
                }
            }

            if (!string.IsNullOrWhiteSpace(journal.RestoreManifestsJson))
            {
                RestoreManifestsScopedInTransaction(
                    journal.RestoreManifestsJson,
                    journal.AffectedManifestIds ?? [],
                    journal.TurnId,
                    journal.NowText);
            }
            else if (journal.CreatedManifestIds.Length > 0)
            {
                // Fallback for legacy v10 snapshots that lacked before_manifests_json: clean only empty created manifests.
                foreach (Guid mid in journal.CreatedManifestIds)
                {
                    long itemCount = database.Query(
                        "SELECT COUNT(1) FROM manifest_item WHERE manifest_id=?",
                        r => r.Integer(0), Id(mid)).SingleOrDefault();
                    if (itemCount == 0)
                    {
                        ManifestHeaderRow? header = database.Query(
                            ReadManifestHeaderSql + " WHERE id=?",
                            ReadManifestHeaderRow, Id(mid)).SingleOrDefault();
                        if (header is not null)
                        {
                            database.Execute("DELETE FROM modular_manifest WHERE id=?", Id(mid));
                            InsertAuditRow(mid, header.Name, null, null, null, "manifest_delete", "ui", null, null,
                                $"因撤销 Agent 回合 {journal.TurnId:D} 清理空模板清单「{header.Name}」", journal.NowText);
                        }
                    }
                }
            }

            if (journal.UndoSnapshotId is Guid snapId && snapId != Guid.Empty)
            {
                database.Execute(
                    "UPDATE agent_canvas_turn_snapshot SET undone=1, undone_at=?, updated_at=? WHERE id=?",
                    journal.NowText, journal.NowText, Id(snapId));
                // Chain-rollback guard: every later turn on this session+canvas was built on the undone turn.
                database.Execute(
                    """
                    UPDATE agent_canvas_turn_snapshot
                    SET invalidated=1, invalidated_at=?, updated_at=?
                    WHERE session_id=? AND canvas_id=? AND undone=0 AND invalidated=0
                      AND rowid > (SELECT rowid FROM agent_canvas_turn_snapshot WHERE id=?)
                    """,
                    journal.NowText, journal.NowText, Id(journal.SessionId), Id(journal.CanvasId), Id(snapId));
            }

            InsertAgentOpLogInTransaction(journal.OpLog);
        }
    }

    private void UpsertTurnSnapshotInTransaction(
        Guid sessionId,
        Guid turnId,
        Guid canvasId,
        long beforeRevision,
        string beforeName,
        Guid[] beforeAssetIds,
        string beforeGraphJson,
        string? beforeManifestsJson,
        long afterRevision,
        string afterGraphJson,
        Guid[] addedNodeIds,
        Guid[] modifiedNodeIds,
        Guid[] deletedNodeIds,
        int cumulativeDeletedDelta,
        int addedEdgesDelta,
        int removedEdgesDelta,
        int manifestItemsDelta,
        Guid[] createdManifestIds,
        Guid[] affectedManifestIds,
        string nowText)
    {
        TurnSnapshotFull? existing = database.Query(
            ReadTurnSnapshotFullSql + " WHERE session_id=? AND turn_id=? AND canvas_id=?",
            ReadTurnSnapshotFullRow, Id(sessionId), Id(turnId), Id(canvasId)).SingleOrDefault();

        if (existing is null || existing.Record.Undone)
        {
            Guid snapId = existing?.Record.SnapshotId ?? Guid.NewGuid();
            string beforeAssetJson = JsonSerializer.Serialize(beforeAssetIds, Json);
            Guid[] uniqCreated = addedNodeIds.Distinct().ToArray();
            Guid[] uniqModified = modifiedNodeIds.Where(id => !uniqCreated.Contains(id)).Distinct().ToArray();
            Guid[] uniqDeleted = deletedNodeIds.Distinct().ToArray();
            Guid[] uniqManifests = createdManifestIds.Distinct().ToArray();
            Guid[] uniqAffected = createdManifestIds.Concat(affectedManifestIds).Distinct().ToArray();
            int cumDeleted = Math.Max(0, cumulativeDeletedDelta);
            // Drift is scoped: only the manifests this turn touches are fingerprinted (legacy rows carry scope 'project').
            string scopedDigest = ComputeAffectedManifestDigest(uniqAffected);

            if (existing is null)
            {
                database.Execute(
                    """
                    INSERT INTO agent_canvas_turn_snapshot(
                        id, session_id, turn_id, canvas_id, before_revision, before_name, before_asset_ids_json,
                        before_graph_json, before_manifests_json, after_revision, after_graph_json, after_manifest_digest,
                        created_node_ids_json, modified_node_ids_json, deleted_node_ids_json, cumulative_deleted_count,
                        added_edges_count, removed_edges_count, manifest_items_changed_count,
                        created_manifest_ids_json, affected_manifest_ids_json, after_manifest_digest_scope,
                        undone, undone_at, invalidated, invalidated_at, created_at, updated_at
                    ) VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 'affected', 0, NULL, 0, NULL, ?, ?)
                    """,
                    Id(snapId), Id(sessionId), Id(turnId), Id(canvasId),
                    beforeRevision, beforeName, beforeAssetJson, beforeGraphJson, beforeManifestsJson,
                    afterRevision, afterGraphJson, scopedDigest,
                    JsonSerializer.Serialize(uniqCreated, Json),
                    JsonSerializer.Serialize(uniqModified, Json),
                    JsonSerializer.Serialize(uniqDeleted, Json),
                    cumDeleted,
                    Math.Max(0, addedEdgesDelta),
                    Math.Max(0, removedEdgesDelta),
                    Math.Max(0, manifestItemsDelta),
                    JsonSerializer.Serialize(uniqManifests, Json),
                    JsonSerializer.Serialize(uniqAffected, Json),
                    nowText, nowText);
            }
            else
            {
                database.Execute(
                    """
                    UPDATE agent_canvas_turn_snapshot
                    SET before_revision=?, before_name=?, before_asset_ids_json=?, before_graph_json=?, before_manifests_json=?,
                        after_revision=?, after_graph_json=?, after_manifest_digest=?, after_manifest_digest_scope='affected',
                        created_node_ids_json=?, modified_node_ids_json=?, deleted_node_ids_json=?, cumulative_deleted_count=?,
                        added_edges_count=?, removed_edges_count=?, manifest_items_changed_count=?,
                        created_manifest_ids_json=?, affected_manifest_ids_json=?, undone=0, undone_at=NULL, updated_at=?
                    WHERE id=?
                    """,
                    beforeRevision, beforeName, beforeAssetJson, beforeGraphJson, beforeManifestsJson,
                    afterRevision, afterGraphJson, scopedDigest,
                    JsonSerializer.Serialize(uniqCreated, Json),
                    JsonSerializer.Serialize(uniqModified, Json),
                    JsonSerializer.Serialize(uniqDeleted, Json),
                    cumDeleted,
                    Math.Max(0, addedEdgesDelta),
                    Math.Max(0, removedEdgesDelta),
                    Math.Max(0, manifestItemsDelta),
                    JsonSerializer.Serialize(uniqManifests, Json),
                    JsonSerializer.Serialize(uniqAffected, Json),
                    nowText, Id(snapId));
            }
        }
        else
        {
            var createdSet = new HashSet<Guid>(existing.Record.CreatedNodeIds);
            var modifiedSet = new HashSet<Guid>(existing.Record.ModifiedNodeIds);
            var deletedSet = new HashSet<Guid>(existing.Record.DeletedNodeIds);
            var manifestSet = new HashSet<Guid>(existing.Record.CreatedManifestIds);
            var affectedSet = new HashSet<Guid>(existing.Record.AffectedManifestIds);

            foreach (Guid id in addedNodeIds)
            {
                createdSet.Add(id);
                deletedSet.Remove(id);
            }
            foreach (Guid id in modifiedNodeIds)
            {
                if (!createdSet.Contains(id))
                    modifiedSet.Add(id);
            }
            foreach (Guid id in deletedNodeIds)
            {
                if (createdSet.Remove(id))
                {
                    modifiedSet.Remove(id);
                }
                else
                {
                    modifiedSet.Remove(id);
                    deletedSet.Add(id);
                }
            }
            foreach (Guid mid in createdManifestIds)
            {
                manifestSet.Add(mid);
                affectedSet.Add(mid);
            }
            foreach (Guid mid in affectedManifestIds)
                affectedSet.Add(mid);

            int nextCumDeleted = checked(existing.CumulativeDeletedCount + Math.Max(0, cumulativeDeletedDelta));
            int nextAddedEdges = Math.Max(0, existing.Record.AddedEdgesCount + Math.Max(0, addedEdgesDelta));
            int nextRemovedEdges = Math.Max(0, existing.Record.RemovedEdgesCount + Math.Max(0, removedEdgesDelta));
            int nextManifestItems = Math.Max(0, existing.Record.ManifestItemsChangedCount + Math.Max(0, manifestItemsDelta));
            string nextScopedDigest = ComputeAffectedManifestDigest(affectedSet.ToArray());

            database.Execute(
                """
                UPDATE agent_canvas_turn_snapshot
                SET after_revision=?, after_graph_json=?, after_manifest_digest=?, after_manifest_digest_scope='affected',
                    created_node_ids_json=?, modified_node_ids_json=?, deleted_node_ids_json=?, cumulative_deleted_count=?,
                    added_edges_count=?, removed_edges_count=?, manifest_items_changed_count=?,
                    created_manifest_ids_json=?, affected_manifest_ids_json=?, updated_at=?
                WHERE id=?
                """,
                afterRevision, afterGraphJson, nextScopedDigest,
                JsonSerializer.Serialize(createdSet.ToArray(), Json),
                JsonSerializer.Serialize(modifiedSet.ToArray(), Json),
                JsonSerializer.Serialize(deletedSet.ToArray(), Json),
                nextCumDeleted,
                nextAddedEdges, nextRemovedEdges, nextManifestItems,
                JsonSerializer.Serialize(manifestSet.ToArray(), Json),
                JsonSerializer.Serialize(affectedSet.ToArray(), Json),
                nowText, Id(existing.Record.SnapshotId));
        }
    }

    private void InsertAgentOpLogInTransaction(PendingOpLog op)
    {
        database.Execute(
            """
            INSERT OR IGNORE INTO agent_canvas_op_log(
                id, session_id, turn_id, canvas_id, tool_name, risk_level, decision, summary, details_json, created_at
            ) VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
            """,
            Id(op.OpId), Id(op.SessionId), Id(op.TurnId),
            op.CanvasId is Guid cid && cid != Guid.Empty ? Id(cid) : null,
            op.ToolName, op.RiskLevel, op.Decision, op.Summary, op.DetailsJson, op.CreatedAtText);
    }

    private static PendingOpLog BuildSanitizedOpLog(
        Guid opId,
        Guid sessionId,
        Guid turnId,
        Guid? canvasId,
        string toolName,
        string riskLevel,
        string decision,
        string summary,
        string? detailsJson,
        string nowText)
    {
        string cleanTool = RequireAgentField(toolName, "Tool name");
        string cleanRisk = string.IsNullOrWhiteSpace(riskLevel) ? "L0" : riskLevel.Trim();
        string cleanDecision = string.IsNullOrWhiteSpace(decision) ? "auto" : decision.Trim();
        string cleanSummary = RedactManifestSecrets((summary ?? string.Empty).Trim());
        if (cleanSummary.Length > 600) cleanSummary = cleanSummary[..600];
        string? cleanDetails = string.IsNullOrWhiteSpace(detailsJson) ? null : RedactManifestSecrets(detailsJson.Trim());
        if (cleanDetails is { Length: > 16_000 }) cleanDetails = cleanDetails[..16_000];
        return new PendingOpLog(opId, sessionId, turnId, canvasId, cleanTool, cleanRisk, cleanDecision, cleanSummary, cleanDetails, nowText);
    }

    // ---- Full Manifest Snapshot & Append-Only Audit Restoration ----

    private TurnManifestSnapshot CaptureProjectManifestSnapshot()
    {
        List<ManifestHeaderBackup> headers = database.Query(
            "SELECT id, canvas_id, name, revision, grid_unit_meters, coordinate_preset, notes, created_at, updated_at FROM modular_manifest ORDER BY id ASC",
            row => new ManifestHeaderBackup(
                row.Text(0),
                row.TextOrNull(1),
                row.Text(2),
                row.Integer(3),
                row.Real(4),
                row.Text(5),
                row.TextOrNull(6),
                row.Text(7),
                row.Text(8)));

        List<ManifestItemBackup> items = database.Query(
            """
            SELECT id, manifest_id, revision, code, name, category, sub_category,
                   dim_length, dim_width, dim_height, dim_unit,
                   pivot_json, material_slots_json, source_json, status,
                   depends_on_json, transform_json, linked_node_ids_json,
                   asset_id, file_refs_json, notes,
                   last_modified_by, pending_approval, previous_approved_status, pending_approval_note,
                   created_at, updated_at
            FROM manifest_item
            ORDER BY manifest_id ASC, id ASC
            """,
            row => new ManifestItemBackup(
                row.Text(0), row.Text(1), row.Integer(2), row.Text(3), row.Text(4), row.Text(5), row.TextOrNull(6),
                row.Real(7), row.Real(8), row.Real(9), row.Text(10),
                row.Text(11), row.Text(12), row.Text(13), row.Text(14),
                row.Text(15), row.Text(16), row.Text(17),
                row.TextOrNull(18), row.Text(19), row.TextOrNull(20),
                row.Text(21), row.Integer(22), row.TextOrNull(23), row.TextOrNull(24),
                row.Text(25), row.Text(26)));

        return new TurnManifestSnapshot([.. headers], [.. items]);
    }

    private string CaptureProjectManifestSnapshotJson() =>
        JsonSerializer.Serialize(CaptureProjectManifestSnapshot(), Json);

    private string ComputeProjectManifestDigest() =>
        StoragePaths.Digest(Encoding.UTF8.GetBytes(CaptureProjectManifestSnapshotJson()));

    /// <summary>
    /// Digest over ONLY the given manifests (header + items), in a stable id order. Used as the undo drift fingerprint
    /// so that unrelated manifest edits elsewhere in the project never block a legitimate undo.
    /// </summary>
    private string ComputeAffectedManifestDigest(Guid[] manifestIds)
    {
        Guid[] ids = manifestIds.Distinct().OrderBy(i => i).ToArray();
        if (ids.Length == 0)
            return StoragePaths.Digest([]);
        string idList = JsonSerializer.Serialize(ids.Select(Id).ToArray(), Json);
        List<ManifestHeaderBackup> headers = database.Query(
            "SELECT id, canvas_id, name, revision, grid_unit_meters, coordinate_preset, notes, created_at, updated_at FROM modular_manifest" +
            " WHERE id IN (SELECT value FROM json_each(?)) ORDER BY id ASC",
            row => new ManifestHeaderBackup(
                row.Text(0), row.TextOrNull(1), row.Text(2), row.Integer(3), row.Real(4), row.Text(5), row.TextOrNull(6), row.Text(7), row.Text(8)),
            idList);
        List<ManifestItemBackup> items = database.Query(
            """
            SELECT id, manifest_id, revision, code, name, category, sub_category,
                   dim_length, dim_width, dim_height, dim_unit,
                   pivot_json, material_slots_json, source_json, status,
                   depends_on_json, transform_json, linked_node_ids_json,
                   asset_id, file_refs_json, notes,
                   last_modified_by, pending_approval, previous_approved_status, pending_approval_note,
                   created_at, updated_at
            FROM manifest_item
            WHERE manifest_id IN (SELECT value FROM json_each(?))
            ORDER BY manifest_id ASC, id ASC
            """,
            row => new ManifestItemBackup(
                row.Text(0), row.Text(1), row.Integer(2), row.Text(3), row.Text(4), row.Text(5), row.TextOrNull(6),
                row.Real(7), row.Real(8), row.Real(9), row.Text(10),
                row.Text(11), row.Text(12), row.Text(13), row.Text(14),
                row.Text(15), row.Text(16), row.Text(17),
                row.TextOrNull(18), row.Text(19), row.TextOrNull(20),
                row.Text(21), row.Integer(22), row.TextOrNull(23), row.TextOrNull(24),
                row.Text(25), row.Text(26)),
            idList);
        return StoragePaths.Digest(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new TurnManifestSnapshot([.. headers], [.. items]), Json)));
    }

    /// <summary>
    /// Restores ONLY <paramref name="affectedManifestIds"/> to their exact pre-turn state. Manifests and items outside
    /// that set (other canvases, other sessions, later UI edits) are left completely untouched. For a manifest the
    /// turn CREATED (absent from the pre-turn snapshot) its rows are removed; for one it merely WROTE into, its rows
    /// and items are replaced by the snapshot. `manifest_audit_log` is never deleted or mutated (append-only).
    /// </summary>
    private void RestoreManifestsScopedInTransaction(string snapshotJson, Guid[] affectedManifestIds, Guid turnId, string nowText)
    {
        TurnManifestSnapshot snapshot = JsonSerializer.Deserialize<TurnManifestSnapshot>(snapshotJson, Json)
            ?? throw Corrupt("Agent undo manifest snapshot JSON is invalid.");

        HashSet<string> existingCanvasIds = database.Query("SELECT id FROM canvas", r => r.Text(0)).ToHashSet(StringComparer.Ordinal);
        HashSet<string> existingAssetIds = database.Query("SELECT id FROM asset", r => r.Text(0)).ToHashSet(StringComparer.Ordinal);
        HashSet<string> affected = affectedManifestIds.Select(Id).ToHashSet(StringComparer.Ordinal);
        if (affected.Count == 0)
            return;

        // Live rows currently belonging to the affected set (scoped: never the whole project).
        List<ManifestHeaderBackup> currentAffected = database.Query(
            "SELECT id, canvas_id, name, revision, grid_unit_meters, coordinate_preset, notes, created_at, updated_at FROM modular_manifest" +
            " WHERE id IN (SELECT value FROM json_each(?)) ORDER BY id ASC",
            row => new ManifestHeaderBackup(
                row.Text(0), row.TextOrNull(1), row.Text(2), row.Integer(3), row.Real(4), row.Text(5), row.TextOrNull(6), row.Text(7), row.Text(8)),
            JsonSerializer.Serialize(affected.ToArray(), Json));
        Dictionary<string, ManifestHeaderBackup> beforeHeaders = snapshot.Headers.ToDictionary(h => h.Id, StringComparer.Ordinal);
        int currentItemCount = database.Query(
            "SELECT COUNT(1) FROM manifest_item WHERE manifest_id IN (SELECT value FROM json_each(?))",
            r => r.Integer(0), JsonSerializer.Serialize(affected.ToArray(), Json)).Select(r => (int)r).Single();

        // Code-collision pre-check (manifest_item.code is globally UNIQUE). If a snapshot item's code is now held by an
        // item OUTSIDE the affected set (another manifest absorbed it after the turn), restoring would violate the
        // constraint; report an explicit, auditable conflict instead of surfacing a raw SQLite error.
        // Last-line defence (the pre-check in PrecheckUndoCodeCollisions normally catches this first, with its own audit).
        List<(string Code, string ManifestId)> collisions = FindRestoreCodeCollisions(snapshotJson, affectedManifestIds);
        if (collisions.Count > 0)
        {
            string detail = string.Join("; ", collisions.Select(c => $"{c.Code} 现由清单 {c.ManifestId} 占用"));
            throw new ProjectException(
                "agent_undo_conflict",
                $"无法还原 Manifest：本回合之前的条目编码已被其他清单占用（{detail}）。请先在 UI 中处理编码冲突后再撤销。",
                retryable: true);
        }

        // Remove current live state of the affected set only (items cascade with their manifest row).
        foreach (ManifestHeaderBackup current in currentAffected)
        {
            database.Execute("DELETE FROM manifest_item WHERE manifest_id=?", current.Id);
            database.Execute("DELETE FROM modular_manifest WHERE id=?", current.Id);
        }

        int restoredManifests = 0;
        int restoredItems = 0;
        foreach (ManifestHeaderBackup h in snapshot.Headers)
        {
            if (!affected.Contains(h.Id))
                continue;
            string? safeCanvasId = h.CanvasId is not null && existingCanvasIds.Contains(h.CanvasId) ? h.CanvasId : null;
            database.Execute(
                """
                INSERT INTO modular_manifest(
                    id, canvas_id, name, revision, grid_unit_meters, coordinate_preset, notes, created_at, updated_at
                ) VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                h.Id, safeCanvasId, h.Name, h.Revision, h.GridUnitMeters, h.CoordinatePreset, h.Notes, h.CreatedAt, h.UpdatedAt);
            restoredManifests++;
        }

        foreach (ManifestItemBackup it in snapshot.Items)
        {
            if (!affected.Contains(it.ManifestId))
                continue;
            string? safeAssetId = it.AssetId is not null && existingAssetIds.Contains(it.AssetId) ? it.AssetId : null;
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
                ) VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                it.Id, it.ManifestId, it.Revision, it.Code, it.Name, it.Category, it.SubCategory,
                it.DimLength, it.DimWidth, it.DimHeight, it.DimUnit,
                it.PivotJson, it.MaterialSlotsJson, it.SourceJson, it.Status,
                it.DependsOnJson, it.TransformJson, it.LinkedNodeIdsJson,
                safeAssetId, it.FileRefsJson, it.Notes,
                it.LastModifiedBy, it.PendingApproval, it.PreviousApprovedStatus, it.PendingApprovalNote,
                it.CreatedAt, it.UpdatedAt);
            restoredItems++;
        }

        // Append-only audit entry documenting the exact scoped rollback (history is preserved intact). One entry per
        // affected manifest so the audit trail names exactly which manifests were touched.
        foreach (string affectedId in affected.OrderBy(a => a, StringComparer.Ordinal))
        {
            Guid manifestId = Guid.TryParseExact(affectedId, "N", out Guid parsed) ? parsed : Guid.Empty;
            bool existedBefore = beforeHeaders.ContainsKey(affectedId);
            bool existedNow = currentAffected.Any(c => string.Equals(c.Id, affectedId, StringComparison.Ordinal));
            string? nameSnapshot = existedNow ? currentAffected.First(c => string.Equals(c.Id, affectedId, StringComparison.Ordinal)).Name
                : existedBefore ? beforeHeaders[affectedId].Name
                : null;
            InsertAuditRow(
                manifestId,
                nameSnapshot,
                null,
                null,
                null,
                "manifest_turn_undo",
                "ui",
                null,
                null,
                $"撤销 Agent 回合 {turnId:D}：清单 {nameSnapshot ?? affectedId} 精确还原至回合前快照（仅还原本回合受影响清单，共 {affected.Count} 个；原有审计历史完整保留）",
                nowText);
        }
    }

    private static void VerifyAgentDidNotTamperGates(CanvasGraph beforeGraph, CanvasGraph nextGraph)
    {
        Dictionary<Guid, CanvasNode> beforeGates = beforeGraph.Nodes
            .Where(n => n.Kind == "gate")
            .ToDictionary(n => n.Id);

        foreach (CanvasNode node in nextGraph.Nodes)
        {
            if (node.Kind != "gate") continue;
            ConfirmationGateData gt = node.Gate ?? new ConfirmationGateData("G4", "pending");

            if (!beforeGates.TryGetValue(node.Id, out CanvasNode? prev))
            {
                if (!string.Equals(gt.Status, "pending", StringComparison.Ordinal) ||
                    gt.LastDecidedAt is not null ||
                    !string.IsNullOrWhiteSpace(gt.LastDecidedBy))
                {
                    throw new ProjectException(
                        "gate_approval_ui_only",
                        "确认门批准/退回仅允许用户在 Apeiform 桌面 UI 中操作，Agent 不得创建非待确认状态或伪造审批记录的确认门。");
                }
            }
            else
            {
                ConfirmationGateData prevGt = prev.Gate ?? new ConfirmationGateData("G4", "pending");
                if (!string.Equals(gt.Status, prevGt.Status, StringComparison.Ordinal) ||
                    gt.LastDecidedAt != prevGt.LastDecidedAt ||
                    !string.Equals(gt.LastDecidedBy, prevGt.LastDecidedBy, StringComparison.Ordinal))
                {
                    throw new ProjectException(
                        "gate_approval_ui_only",
                        "确认门批准/退回仅允许用户在 Apeiform 桌面 UI 中操作，Agent 严禁修改确认门审批状态或冒充 UI 自批。");
                }
            }
        }
    }

    private const string ReadTurnSnapshotSql =
        """
        SELECT id, session_id, turn_id, canvas_id, before_revision, after_revision,
               created_node_ids_json, modified_node_ids_json, deleted_node_ids_json,
               added_edges_count, removed_edges_count, manifest_items_changed_count,
               created_manifest_ids_json, affected_manifest_ids_json, undone, undone_at, created_at, updated_at,
               invalidated, invalidated_at
        FROM agent_canvas_turn_snapshot
        """;

    private const string ReadTurnSnapshotFullSql =
        """
        SELECT id, session_id, turn_id, canvas_id, before_revision, after_revision,
               created_node_ids_json, modified_node_ids_json, deleted_node_ids_json,
               added_edges_count, removed_edges_count, manifest_items_changed_count,
               created_manifest_ids_json, affected_manifest_ids_json, undone, undone_at, created_at, updated_at,
               invalidated, invalidated_at,
               before_name, before_asset_ids_json, before_graph_json,
               before_manifests_json, after_manifest_digest, cumulative_deleted_count, after_graph_json, after_manifest_digest_scope
        FROM agent_canvas_turn_snapshot
        """;

    private const string ReadOpLogSql =
        "SELECT id, session_id, turn_id, canvas_id, tool_name, risk_level, decision, summary, details_json, created_at FROM agent_canvas_op_log";

    private static AgentTurnCanvasChangeRecord ReadTurnSnapshotRow(SqliteDatabase.Statement row) => new(
        SnapshotId: ReadId(row.Text("id")),
        SessionId: ReadId(row.Text("session_id")),
        TurnId: ReadId(row.Text("turn_id")),
        CanvasId: ReadId(row.Text("canvas_id")),
        BeforeRevision: row.Integer("before_revision"),
        AfterRevision: row.Integer("after_revision"),
        CreatedNodeIds: ParseGuidArray(row.Text("created_node_ids_json")),
        ModifiedNodeIds: ParseGuidArray(row.Text("modified_node_ids_json")),
        DeletedNodeIds: ParseGuidArray(row.Text("deleted_node_ids_json")),
        AddedEdgesCount: (int)row.Integer("added_edges_count"),
        RemovedEdgesCount: (int)row.Integer("removed_edges_count"),
        ManifestItemsChangedCount: (int)row.Integer("manifest_items_changed_count"),
        CreatedManifestIds: ParseGuidArray(row.Text("created_manifest_ids_json")),
        AffectedManifestIds: ParseGuidArray(row.Text("affected_manifest_ids_json")),
        Undone: row.Integer("undone") != 0,
        UndoneAt: row.TextOrNull("undone_at") is { } u ? ParseTs(u) : null,
        CreatedAt: ParseTs(row.Text("created_at")),
        UpdatedAt: ParseTs(row.Text("updated_at")),
        Invalidated: row.Integer("invalidated") != 0,
        InvalidatedAt: row.TextOrNull("invalidated_at") is { } inv ? ParseTs(inv) : null);

    private static TurnSnapshotFull ReadTurnSnapshotFullRow(SqliteDatabase.Statement row) => new(
        ReadTurnSnapshotRow(row),
        BeforeName: row.Text("before_name"),
        BeforeAssetIdsJson: row.Text("before_asset_ids_json"),
        BeforeGraphJson: row.Text("before_graph_json"),
        BeforeManifestsJson: row.TextOrNull("before_manifests_json"),
        AfterManifestDigest: row.TextOrNull("after_manifest_digest"),
        CumulativeDeletedCount: (int)row.Integer("cumulative_deleted_count"),
        AfterGraphJson: row.Text("after_graph_json"),
        ProjectScopeDigest: !string.Equals(row.TextOrNull("after_manifest_digest_scope") ?? "project", "affected", StringComparison.Ordinal));

    private static AgentCanvasOpLogEntry ReadOpLogRow(SqliteDatabase.Statement row) => new(
        OpId: ReadId(row.Text(0)),
        SessionId: ReadId(row.Text(1)),
        TurnId: ReadId(row.Text(2)),
        CanvasId: row.TextOrNull(3) is { } cid ? ReadId(cid) : null,
        ToolName: row.Text(4),
        RiskLevel: row.Text(5),
        Decision: row.Text(6),
        Summary: row.Text(7),
        DetailsJson: row.TextOrNull(8),
        CreatedAt: ParseTs(row.Text(9)));

    private static Guid[] ParseGuidArray(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<Guid[]>(json, Json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static DateTimeOffset ParseTs(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset ts)
            ? ts
            : DateTimeOffset.UtcNow;

    private sealed record TurnSnapshotFull(
        AgentTurnCanvasChangeRecord Record,
        string BeforeName,
        string BeforeAssetIdsJson,
        string BeforeGraphJson,
        string? BeforeManifestsJson,
        string? AfterManifestDigest,
        int CumulativeDeletedCount,
        string AfterGraphJson,
        bool ProjectScopeDigest);

    private sealed record PendingOpLog(
        Guid OpId,
        Guid SessionId,
        Guid TurnId,
        Guid? CanvasId,
        string ToolName,
        string RiskLevel,
        string Decision,
        string Summary,
        string? DetailsJson,
        string CreatedAtText);

    private sealed record PendingAgentJournal(
        string Kind,
        Guid SessionId,
        Guid TurnId,
        Guid CanvasId,
        string NowText,
        long BeforeRevision,
        string BeforeName,
        Guid[] BeforeAssetIds,
        string BeforeGraphJson,
        string? BeforeManifestsJson,
        long AfterRevision,
        string AfterGraphJson,
        Guid[] AddedNodeIds,
        Guid[] ModifiedNodeIds,
        Guid[] DeletedNodeIds,
        int CumulativeDeletedDelta,
        int AddedEdgesDelta,
        int RemovedEdgesDelta,
        int ManifestItemsDelta,
        Guid[] CreatedManifestIds,
        Guid[] AffectedManifestIds,
        AgentManifestCreateSpec[] ManifestsToCreate,
        Guid? UndoSnapshotId,
        string? RestoreManifestsJson,
        PendingOpLog OpLog,
        string? ExpectedAffectedDigest = null,
        bool ExpectedDigestProjectScope = false);

    private sealed record TurnManifestSnapshot(
        ManifestHeaderBackup[] Headers,
        ManifestItemBackup[] Items);

    private sealed record ManifestHeaderBackup(
        string Id,
        string? CanvasId,
        string Name,
        long Revision,
        double GridUnitMeters,
        string CoordinatePreset,
        string? Notes,
        string CreatedAt,
        string UpdatedAt);

    private sealed record ManifestItemBackup(
        string Id,
        string ManifestId,
        long Revision,
        string Code,
        string Name,
        string Category,
        string? SubCategory,
        double DimLength,
        double DimWidth,
        double DimHeight,
        string DimUnit,
        string PivotJson,
        string MaterialSlotsJson,
        string SourceJson,
        string Status,
        string DependsOnJson,
        string TransformJson,
        string LinkedNodeIdsJson,
        string? AssetId,
        string FileRefsJson,
        string? Notes,
        string LastModifiedBy,
        long PendingApproval,
        string? PreviousApprovedStatus,
        string? PendingApprovalNote,
        string CreatedAt,
        string UpdatedAt);
}
