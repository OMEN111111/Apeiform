using System.Globalization;
using System.Text.Json;
using Apeiform.Contracts;

namespace Apeiform.Storage;

public sealed partial class ProjectStore
{
    private static void CreateBlenderModelingTables(SqliteDatabase database) => database.Execute("""
        CREATE TABLE IF NOT EXISTS blender_modeling_task(
            id TEXT PRIMARY KEY,
            canvas_id TEXT,
            stage_node_id TEXT,
            manifest_id TEXT,
            manifest_item_id TEXT,
            item_code TEXT NOT NULL,
            item_name TEXT NOT NULL,
            template_type TEXT NOT NULL,
            parameters_json TEXT NOT NULL,
            status TEXT NOT NULL,
            execution_backend TEXT NOT NULL,
            blend_rel_path TEXT NOT NULL,
            backup_rel_path TEXT,
            backup_sha256 TEXT,
            export_rel_path TEXT,
            export_format TEXT NOT NULL,
            preview_rel_path TEXT,
            exported_asset_id TEXT,
            preview_asset_id TEXT,
            measured_length REAL,
            measured_width REAL,
            measured_height REAL,
            measured_pivot_json TEXT,
            triangle_count INTEGER,
            material_slots_json TEXT NOT NULL,
            dimensions_ok INTEGER NOT NULL DEFAULT 0 CHECK(dimensions_ok IN (0, 1)),
            pivot_ok INTEGER NOT NULL DEFAULT 0 CHECK(pivot_ok IN (0, 1)),
            error_code TEXT,
            error_message TEXT,
            actor_source TEXT NOT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        ) STRICT;
        CREATE INDEX IF NOT EXISTS blender_modeling_task_updated ON blender_modeling_task(updated_at DESC);
        CREATE INDEX IF NOT EXISTS blender_modeling_task_manifest ON blender_modeling_task(manifest_id, updated_at DESC);
        CREATE INDEX IF NOT EXISTS blender_modeling_task_stage ON blender_modeling_task(stage_node_id, updated_at DESC);

        CREATE TABLE IF NOT EXISTS blender_modeling_audit(
            id TEXT PRIMARY KEY,
            canvas_id TEXT,
            task_id TEXT,
            manifest_id TEXT,
            item_code TEXT,
            action TEXT NOT NULL,
            actor_source TEXT NOT NULL,
            execution_backend TEXT NOT NULL,
            target_path TEXT,
            backup_path TEXT,
            backup_sha256 TEXT,
            outcome TEXT NOT NULL,
            summary TEXT,
            created_at TEXT NOT NULL
        ) STRICT;
        CREATE INDEX IF NOT EXISTS blender_modeling_audit_created ON blender_modeling_audit(created_at DESC);
        CREATE INDEX IF NOT EXISTS blender_modeling_audit_canvas ON blender_modeling_audit(canvas_id, created_at DESC);
        """);

    private static void MigrateBlenderAuditCanvasColumn(SqliteDatabase database)
    {
        if (!HasColumn(database, "blender_modeling_audit", "canvas_id"))
        {
            database.Execute("ALTER TABLE blender_modeling_audit ADD COLUMN canvas_id TEXT");
            database.Execute("""
                UPDATE blender_modeling_audit
                SET canvas_id = (
                    SELECT t.canvas_id FROM blender_modeling_task AS t
                    WHERE t.id = blender_modeling_audit.task_id
                )
                WHERE canvas_id IS NULL AND task_id IS NOT NULL
                """);
            database.Execute("""
                UPDATE blender_modeling_audit
                SET canvas_id = (
                    SELECT m.canvas_id FROM modular_manifest AS m
                    WHERE m.id = blender_modeling_audit.manifest_id
                )
                WHERE canvas_id IS NULL AND manifest_id IS NOT NULL
                """);
        }
        database.Execute("CREATE INDEX IF NOT EXISTS blender_modeling_audit_canvas ON blender_modeling_audit(canvas_id, created_at DESC)");
    }

    public string ValidateRelativeProjectFilePath(string relativePath) =>
        StoragePaths.ValidateProjectRelativeFileRef(root, relativePath);

    public string ResolveValidatedRelativeProjectFilePath(string relativePath)
    {
        string clean = StoragePaths.ValidateProjectRelativeFileRef(root, relativePath);
        return Path.GetFullPath(Path.Combine(root, clean.Replace('/', Path.DirectorySeparatorChar)));
    }

    public BlenderModelingTaskRecord SaveBlenderModelingTask(BlenderModelingTaskRecord task) => InProject(() =>
    {
        ArgumentNullException.ThrowIfNull(task);
        string createdText = task.CreatedAt.ToString("O", CultureInfo.InvariantCulture);
        string updatedText = task.UpdatedAt.ToString("O", CultureInfo.InvariantCulture);
        string pivotJson = task.MeasuredPivot is null ? "[]" : JsonSerializer.Serialize(task.MeasuredPivot, Json);
        string slotsJson = JsonSerializer.Serialize(task.MaterialSlots ?? [], Json);

        WriteTransaction(() =>
        {
            database.Execute(
                """
                INSERT INTO blender_modeling_task(
                    id, canvas_id, stage_node_id, manifest_id, manifest_item_id, item_code, item_name,
                    template_type, parameters_json, status, execution_backend,
                    blend_rel_path, backup_rel_path, backup_sha256, export_rel_path, export_format, preview_rel_path,
                    exported_asset_id, preview_asset_id,
                    measured_length, measured_width, measured_height, measured_pivot_json, triangle_count, material_slots_json,
                    dimensions_ok, pivot_ok, error_code, error_message, actor_source, created_at, updated_at
                ) VALUES(
                    ?, ?, ?, ?, ?, ?, ?,
                    ?, ?, ?, ?,
                    ?, ?, ?, ?, ?, ?,
                    ?, ?,
                    ?, ?, ?, ?, ?, ?,
                    ?, ?, ?, ?, ?, ?, ?
                )
                ON CONFLICT(id) DO UPDATE SET
                    status=excluded.status,
                    execution_backend=excluded.execution_backend,
                    blend_rel_path=excluded.blend_rel_path,
                    backup_rel_path=excluded.backup_rel_path,
                    backup_sha256=excluded.backup_sha256,
                    export_rel_path=excluded.export_rel_path,
                    export_format=excluded.export_format,
                    preview_rel_path=excluded.preview_rel_path,
                    exported_asset_id=excluded.exported_asset_id,
                    preview_asset_id=excluded.preview_asset_id,
                    measured_length=excluded.measured_length,
                    measured_width=excluded.measured_width,
                    measured_height=excluded.measured_height,
                    measured_pivot_json=excluded.measured_pivot_json,
                    triangle_count=excluded.triangle_count,
                    material_slots_json=excluded.material_slots_json,
                    dimensions_ok=excluded.dimensions_ok,
                    pivot_ok=excluded.pivot_ok,
                    error_code=excluded.error_code,
                    error_message=excluded.error_message,
                    updated_at=excluded.updated_at
                """,
                Id(task.TaskId),
                task.CanvasId is Guid cid ? Id(cid) : null,
                task.StageNodeId is Guid sid ? Id(sid) : null,
                task.ManifestId is Guid mid ? Id(mid) : null,
                task.ManifestItemId is Guid iid ? Id(iid) : null,
                task.ItemCode,
                task.ItemName,
                task.TemplateType,
                task.ParametersJson,
                task.Status,
                task.ExecutionBackend,
                task.BlendRelativePath,
                task.BackupRelativePath,
                task.BackupSha256,
                task.ExportRelativePath,
                task.ExportFormat,
                task.PreviewRelativePath,
                task.ExportedAssetId is Guid eaid ? Id(eaid) : null,
                task.PreviewAssetId is Guid paid ? Id(paid) : null,
                task.MeasuredLength,
                task.MeasuredWidth,
                task.MeasuredHeight,
                pivotJson,
                task.TriangleCount,
                slotsJson,
                task.DimensionsWithinTolerance ? 1 : 0,
                task.PivotVerified ? 1 : 0,
                task.ErrorCode,
                task.ErrorMessage,
                task.ActorSource,
                createdText,
                updatedText);
        });
        return task;
    });

    public BlenderModelingAuditEntry AppendBlenderModelingAudit(
        Guid? taskId,
        Guid? manifestId,
        string? itemCode,
        string action,
        string actorSource,
        string executionBackend,
        string? targetPath,
        string? backupPath,
        string? backupSha256,
        string outcome,
        string? summary,
        Guid? canvasId = null) => InProject(() =>
    {
        Guid auditId = Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowText = now.ToString("O", CultureInfo.InvariantCulture);
        WriteTransaction(() =>
        {
            database.Execute(
                """
                INSERT INTO blender_modeling_audit(
                    id, canvas_id, task_id, manifest_id, item_code, action, actor_source, execution_backend,
                    target_path, backup_path, backup_sha256, outcome, summary, created_at
                ) VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                Id(auditId),
                canvasId is Guid cid ? Id(cid) : null,
                taskId is Guid tid ? Id(tid) : null,
                manifestId is Guid mid ? Id(mid) : null,
                itemCode,
                action,
                actorSource,
                executionBackend,
                targetPath,
                backupPath,
                backupSha256,
                outcome,
                summary is { Length: > 1000 } ? summary[..1000] : summary,
                nowText);
        });
        return new BlenderModelingAuditEntry(
            auditId, taskId, manifestId, itemCode, action, actorSource, executionBackend,
            targetPath, backupPath, backupSha256, outcome, summary, now, canvasId);
    });

    /// <summary>
    /// Reads a single Blender modeling task by ID inside the project lock (used by journal recovery
    /// to verify task existence, identity, and current status before reconciling).
    /// </summary>
    public BlenderModelingTaskRecord? GetBlenderModelingTask(Guid taskId) => InProject(() =>
    {
        if (taskId == Guid.Empty) return null;
        return database.Query(
            """
            SELECT id, canvas_id, stage_node_id, manifest_id, manifest_item_id, item_code, item_name,
                   template_type, parameters_json, status, execution_backend,
                   blend_rel_path, backup_rel_path, backup_sha256, export_rel_path, export_format, preview_rel_path,
                   exported_asset_id, preview_asset_id,
                   measured_length, measured_width, measured_height, measured_pivot_json, triangle_count, material_slots_json,
                   dimensions_ok, pivot_ok, error_code, error_message, actor_source, created_at, updated_at
            FROM blender_modeling_task
            WHERE id=?
            """,
            ReadBlenderTaskRow,
            Id(taskId)).SingleOrDefault();
    });

    /// <summary>
    /// Conditionally reconciles a Blender task's terminal state ONLY when the row's current status
    /// is in <paramref name="allowedCurrentStatuses"/> AND its task identity (`manifest_id`, `item_code`,
    /// `blend_rel_path`) matches. Never overwrites a newer/finalized terminal state (e.g. `succeeded`).
    /// </summary>
    public bool TryReconcileBlenderModelingTaskTerminalState(
        Guid taskId,
        Guid? expectedManifestId,
        string expectedItemCode,
        string expectedBlendRelPath,
        string[] allowedCurrentStatuses,
        string nextStatus,
        string? errorCode,
        string? errorMessage,
        string? backupRelPath = null,
        string? backupSha256 = null) => InProject(() =>
    {
        if (taskId == Guid.Empty || allowedCurrentStatuses is null || allowedCurrentStatuses.Length == 0)
            return false;

        string placeholders = string.Join(", ", Enumerable.Repeat("?", allowedCurrentStatuses.Length));
        string updatedText = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var args = new List<object?>
        {
            nextStatus,
            errorCode,
            errorMessage,
            backupRelPath,
            backupSha256,
            updatedText,
            Id(taskId),
            expectedManifestId is Guid mid ? Id(mid) : null,
            expectedItemCode,
            expectedBlendRelPath,
        };
        foreach (string st in allowedCurrentStatuses)
            args.Add(st);

        int changed = 0;
        WriteTransaction(() =>
        {
            changed = database.ExecuteChanges(
                $"""
                UPDATE blender_modeling_task
                SET status=?,
                    error_code=?,
                    error_message=?,
                    backup_rel_path=COALESCE(?, backup_rel_path),
                    backup_sha256=COALESCE(?, backup_sha256),
                    updated_at=?
                WHERE id=?
                  AND COALESCE(manifest_id, '')=COALESCE(?, '')
                  AND item_code=?
                  AND blend_rel_path=?
                  AND status IN ({placeholders})
                """,
                [.. args]);
        });
        return changed == 1;
    });

    /// <summary>
    /// Idempotently appends an audit entry keyed by a deterministic <paramref name="auditId"/>
    /// (e.g., derived from journal ID + generation + action + outcome) using `INSERT OR IGNORE`.
    /// Returns true if inserted, false if already recorded.
    /// </summary>
    public bool AppendBlenderModelingAuditIdempotent(
        Guid auditId,
        Guid? taskId,
        Guid? manifestId,
        string? itemCode,
        string action,
        string actorSource,
        string executionBackend,
        string? targetPath,
        string? backupPath,
        string? backupSha256,
        string outcome,
        string? summary,
        Guid? canvasId = null) => InProject(() =>
    {
        if (auditId == Guid.Empty) auditId = Guid.NewGuid();
        string nowText = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        int inserted = 0;
        WriteTransaction(() =>
        {
            inserted = database.ExecuteChanges(
                """
                INSERT OR IGNORE INTO blender_modeling_audit(
                    id, canvas_id, task_id, manifest_id, item_code, action, actor_source, execution_backend,
                    target_path, backup_path, backup_sha256, outcome, summary, created_at
                ) VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                Id(auditId),
                canvasId is Guid cid ? Id(cid) : null,
                taskId is Guid tid ? Id(tid) : null,
                manifestId is Guid mid ? Id(mid) : null,
                itemCode,
                action,
                actorSource,
                executionBackend,
                targetPath,
                backupPath,
                backupSha256,
                outcome,
                summary is { Length: > 1000 } ? summary[..1000] : summary,
                nowText);
        });
        return inserted == 1;
    });

    public BlenderTaskListResult ListBlenderModelingTasks(
        Guid? canvasId = null,
        Guid? manifestId = null,
        Guid? stageNodeId = null,
        int limit = 50) => InProject(() =>
    {
        int clamped = Math.Clamp(limit, 1, 200);
        var where = new List<string>();
        var args = new List<object?>();
        if (canvasId is Guid cid && cid != Guid.Empty)
        {
            where.Add("canvas_id=?");
            args.Add(Id(cid));
        }
        if (manifestId is Guid mid && mid != Guid.Empty)
        {
            where.Add("manifest_id=?");
            args.Add(Id(mid));
        }
        if (stageNodeId is Guid sid && sid != Guid.Empty)
        {
            where.Add("stage_node_id=?");
            args.Add(Id(sid));
        }
        string whereClause = where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : string.Empty;
        args.Add(clamped);

        BlenderModelingTaskRecord[] tasks = database.Query(
            $"""
            SELECT id, canvas_id, stage_node_id, manifest_id, manifest_item_id, item_code, item_name,
                   template_type, parameters_json, status, execution_backend,
                   blend_rel_path, backup_rel_path, backup_sha256, export_rel_path, export_format, preview_rel_path,
                   exported_asset_id, preview_asset_id,
                   measured_length, measured_width, measured_height, measured_pivot_json, triangle_count, material_slots_json,
                   dimensions_ok, pivot_ok, error_code, error_message, actor_source, created_at, updated_at
            FROM blender_modeling_task
            {whereClause}
            ORDER BY updated_at DESC, rowid DESC
            LIMIT ?
            """,
            ReadBlenderTaskRow,
            [.. args]).ToArray();

        // Filter audits strictly by canvas (and manifest/stage when requested) so cross-canvas audits NEVER leak.
        var auditWhere = new List<string>();
        var auditArgs = new List<object?>();
        if (canvasId is Guid acid && acid != Guid.Empty)
        {
            auditWhere.Add("canvas_id=?");
            auditArgs.Add(Id(acid));
        }
        if (manifestId is Guid amid && amid != Guid.Empty)
        {
            auditWhere.Add("manifest_id=?");
            auditArgs.Add(Id(amid));
        }
        if (stageNodeId is Guid asid && asid != Guid.Empty)
        {
            auditWhere.Add("task_id IN (SELECT id FROM blender_modeling_task WHERE stage_node_id=?)");
            auditArgs.Add(Id(asid));
        }
        string auditWhereClause = auditWhere.Count > 0 ? "WHERE " + string.Join(" AND ", auditWhere) : string.Empty;
        auditArgs.Add(clamped);

        BlenderModelingAuditEntry[] audits = database.Query(
            $"""
            SELECT id, canvas_id, task_id, manifest_id, item_code, action, actor_source, execution_backend,
                   target_path, backup_path, backup_sha256, outcome, summary, created_at
            FROM blender_modeling_audit
            {auditWhereClause}
            ORDER BY created_at DESC, rowid DESC
            LIMIT ?
            """,
            ReadBlenderAuditRow,
            [.. auditArgs]).ToArray();

        return new BlenderTaskListResult(tasks, audits);
    });

    private static BlenderModelingTaskRecord ReadBlenderTaskRow(SqliteDatabase.Statement row)
    {
        double[]? pivot = null;
        string? pivotJson = row.TextOrNull("measured_pivot_json");
        if (!string.IsNullOrWhiteSpace(pivotJson))
        {
            try { pivot = JsonSerializer.Deserialize<double[]>(pivotJson, Json); }
            catch (JsonException) { pivot = null; }
        }

        string[] slots = [];
        string slotsJson = row.Text("material_slots_json");
        if (!string.IsNullOrWhiteSpace(slotsJson))
        {
            try { slots = JsonSerializer.Deserialize<string[]>(slotsJson, Json) ?? []; }
            catch (JsonException) { slots = []; }
        }

        return new BlenderModelingTaskRecord(
            TaskId: ReadId(row.Text("id")),
            CanvasId: row.TextOrNull("canvas_id") is { } cid ? ReadId(cid) : null,
            StageNodeId: row.TextOrNull("stage_node_id") is { } sid ? ReadId(sid) : null,
            ManifestId: row.TextOrNull("manifest_id") is { } mid ? ReadId(mid) : null,
            ManifestItemId: row.TextOrNull("manifest_item_id") is { } iid ? ReadId(iid) : null,
            ItemCode: row.Text("item_code"),
            ItemName: row.Text("item_name"),
            TemplateType: row.Text("template_type"),
            ParametersJson: row.Text("parameters_json"),
            Status: row.Text("status"),
            ExecutionBackend: row.Text("execution_backend"),
            BlendRelativePath: row.Text("blend_rel_path"),
            BackupRelativePath: row.TextOrNull("backup_rel_path"),
            BackupSha256: row.TextOrNull("backup_sha256"),
            ExportRelativePath: row.TextOrNull("export_rel_path"),
            ExportFormat: row.Text("export_format"),
            PreviewRelativePath: row.TextOrNull("preview_rel_path"),
            ExportedAssetId: row.TextOrNull("exported_asset_id") is { } eaid ? ReadId(eaid) : null,
            PreviewAssetId: row.TextOrNull("preview_asset_id") is { } paid ? ReadId(paid) : null,
            MeasuredLength: row.RealOrNull("measured_length"),
            MeasuredWidth: row.RealOrNull("measured_width"),
            MeasuredHeight: row.RealOrNull("measured_height"),
            MeasuredPivot: pivot,
            TriangleCount: row.IntegerOrNull("triangle_count") is long tc ? (int)tc : null,
            MaterialSlots: slots,
            DimensionsWithinTolerance: row.Integer("dimensions_ok") != 0,
            PivotVerified: row.Integer("pivot_ok") != 0,
            ErrorCode: row.TextOrNull("error_code"),
            ErrorMessage: row.TextOrNull("error_message"),
            ActorSource: row.Text("actor_source"),
            CreatedAt: ParseTimestamp(row.Text("created_at")),
            UpdatedAt: ParseTimestamp(row.Text("updated_at")));
    }

    private static BlenderModelingAuditEntry ReadBlenderAuditRow(SqliteDatabase.Statement row) => new(
        AuditId: ReadId(row.Text("id")),
        TaskId: row.TextOrNull("task_id") is { } tid ? ReadId(tid) : null,
        ManifestId: row.TextOrNull("manifest_id") is { } mid ? ReadId(mid) : null,
        ItemCode: row.TextOrNull("item_code"),
        Action: row.Text("action"),
        ActorSource: row.Text("actor_source"),
        ExecutionBackend: row.Text("execution_backend"),
        TargetPath: row.TextOrNull("target_path"),
        BackupPath: row.TextOrNull("backup_path"),
        BackupSha256: row.TextOrNull("backup_sha256"),
        Outcome: row.Text("outcome"),
        Summary: row.TextOrNull("summary"),
        CreatedAt: ParseTimestamp(row.Text("created_at")),
        CanvasId: row.TextOrNull("canvas_id") is { } cid ? ReadId(cid) : null);
}
