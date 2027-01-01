using System.Text.Json;
using Apeiform.Contracts;

namespace Apeiform.Storage;

public sealed partial class ProjectStore : IDisposable
{
    public const string ManifestFileName = "project.apeiform";
    private const int ManifestSchemaVersion = 1;
    private const int LegacySchemaVersion = 1;
    private const int CanvasSchemaVersion = 2;
    private const int AssetRefSchemaVersion = 3;
    private const int AgentSchemaVersion = 4;
    private const int ManifestV5SchemaVersion = 5;
    private const int ManifestV6SchemaVersion = 6;
    private const int ManifestV7SchemaVersion = 7;
    private const int AgentChannelV8SchemaVersion = 8;
    private const int AgentAnchorV9SchemaVersion = 9;
    private const int AgentCanvasHistoryV10SchemaVersion = 10;
    private const int AgentCanvasHistoryV11SchemaVersion = 11;
    private const int BlenderV12SchemaVersion = 12;
    private const int SchemaVersion = 13;
    private const int ApplicationId = 0x41504549;
    private const string SystemDirectoryName = ".apeiform";
    private const string IndexName = "project.sqlite";
    private const string LockName = "project.lock";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object gate = new();
    private readonly FileStream ownership;
    private readonly SqliteDatabase database;
    private readonly Manifest manifest;
    private readonly string root;
    private bool disposed;

    private ProjectStore(string root, Manifest manifest, FileStream ownership, SqliteDatabase database)
    {
        this.root = root;
        this.manifest = manifest;
        this.ownership = ownership;
        this.database = database;
    }

    public string ManifestPath => Path.Combine(root, ManifestFileName);

    public static ProjectStore Create(string directory, string name) => WithFileErrors(() =>
    {
        var root = StoragePaths.AbsoluteProjectPath(directory);
        var projectName = NormalizeName(name);
        var manifestPath = Path.Combine(root, ManifestFileName);
        if (StoragePaths.FileExists(manifestPath))
            throw new ProjectException("project_exists", "This location already has an Apeiform project.");
        StoragePaths.EnsureDirectory(root);
        var system = Path.Combine(root, SystemDirectoryName);
        StoragePaths.EnsureDirectory(system);
        var ownership = Acquire(Path.Combine(system, LockName), create: true);
        SqliteDatabase? database = null;
        try
        {
            if (StoragePaths.FileExists(manifestPath))
                throw new ProjectException("project_exists", "This location already has an Apeiform project.");
            StoragePaths.ClearOwnedTemps(system, StoragePaths.DocumentTempPrefix);
            var marker = Path.Combine(system, "initializing.json");
            var markerBytes = StoragePaths.ReadDocument(marker);
            Manifest manifest;
            if (markerBytes is null)
            {
                if (StoragePaths.Check(Path.Combine(root, "assets")) is not null ||
                    StoragePaths.Check(Path.Combine(root, "canvases")) is not null ||
                    Directory.EnumerateFileSystemEntries(system).Any(entry => !Path.GetFileName(entry).Equals(LockName, StringComparison.OrdinalIgnoreCase)))
                {
                    throw Conflict("The selected location contains existing Apeiform storage.");
                }
                manifest = new Manifest(ManifestSchemaVersion, Guid.NewGuid(), projectName);
                StoragePaths.WriteDocument(marker, Encode(manifest), () => RequireAbsent(marker), overwrite: false);
            }
            else
            {
                manifest = ReadManifest(markerBytes);
                if (manifest.Name != projectName)
                    throw Conflict("An earlier creation is incomplete. Reuse the original project name to finish it.");
            }

            database = OpenDatabase(system, create: true);
            if (ReadPragma(database, "PRAGMA user_version") == 0 && ReadPragma(database, "PRAGMA application_id") == 0)
                InitializeDatabase(database, manifest);
            CheckDatabase(database, manifest);
            database.EnableDurableWal();
            MigrateDatabase(database);
            var store = new ProjectStore(root, manifest, ownership, database);
            StoragePaths.EnsureDirectory(Path.Combine(root, "canvases"));
            StoragePaths.EnsureDirectory(Path.Combine(root, "assets"));
            store.Recover();
            store.ClearAbandonedTemps();
            if (store.CanvasRows().Count == 0)
                store.AddCanvas("Canvas 1");
            StoragePaths.WriteDocument(manifestPath, Encode(manifest), () => RequireAbsent(manifestPath), overwrite: false);
            StoragePaths.TryDelete(marker);
            return store;
        }
        catch
        {
            database?.Dispose();
            ownership.Dispose();
            throw;
        }
    });

    public static ProjectStore Open(string manifestPath) => WithFileErrors(() =>
    {
        var path = StoragePaths.AbsoluteProjectPath(manifestPath);
        if (!Path.GetFileName(path).Equals(ManifestFileName, StringComparison.OrdinalIgnoreCase))
            throw new ProjectException("invalid_path", $"Select the {ManifestFileName} file inside a project.");
        var manifest = ReadManifest(StoragePaths.ReadDocument(path)
            ?? throw new ProjectException("file_missing", "The selected project file is missing."));
        var root = Path.GetDirectoryName(path)!;
        var system = Path.Combine(root, SystemDirectoryName);
        var ownership = Acquire(Path.Combine(system, LockName), create: false);
        SqliteDatabase? database = null;
        try
        {
            database = OpenDatabase(system, create: false);
            CheckDatabase(database, manifest);
            database.EnableDurableWal();
            MigrateDatabase(database);
            var store = new ProjectStore(root, manifest, ownership, database);
            store.Recover();
            store.ClearAbandonedTemps();
            return store;
        }
        catch
        {
            database?.Dispose();
            ownership.Dispose();
            throw;
        }
    });

    public ProjectSnapshot GetSnapshot() => InProject(() =>
    {
        Recover();
        var canvases = CanvasRows().Select(row => ReadIndexedCanvas(row).ToSnapshot()).ToArray();
        return new ProjectSnapshot(manifest.ProjectId, manifest.Name, ManifestPath, canvases, AssetSnapshots());
    });

    public void CreateCanvas(string name) => InProject(() =>
    {
        Recover();
        AddCanvas(NormalizeName(name));
        return true;
    });

    public void SaveCanvas(Guid canvasId, long expectedRevision, string name, Guid[] assetIds, CanvasGraph? graph = null) => InProject(() =>
    {
        Recover();
        var canvas = database.Query(
            "SELECT id, revision, document_sha FROM canvas WHERE id=?",
            ReadCanvasRow, Id(canvasId)).SingleOrDefault()
            ?? throw new ProjectException("canvas_missing", "The selected canvas no longer exists.");
        if (canvas.Revision != expectedRevision)
            throw new ProjectException("revision_conflict", "This canvas has a newer revision. Reload the project before saving.", true);
        var current = ReadIndexedCanvas(canvas);
        var canvasName = NormalizeName(name);
        CheckAssetIds(assetIds);
        var currentGraph = current.Graph ?? LegacyGraph(canvasId, current.AssetIds);
        var nextGraph = graph ?? SyncLegacyAssets(canvasId, currentGraph, current.AssetIds, assetIds);
        ValidateGraph(nextGraph);
        var nextAssetIds = assetIds
            .Concat(CollectGraphAssetIds(nextGraph))
            .Distinct()
            .ToArray();
        if (!nextAssetIds.SequenceEqual(assetIds))
            CheckAssetIds(nextAssetIds);
        ValidateTaskGraphReferences(canvasId, nextGraph);
        if (current.Name == canvasName && current.AssetIds.SequenceEqual(nextAssetIds) && GraphEquals(currentGraph, nextGraph))
            return true;

        WriteCanvas(new CanvasDocument(CanvasSchemaVersion, canvasId, checked(expectedRevision + 1), canvasName, nextAssetIds, nextGraph), canvas);
        return true;
    });

    private static IEnumerable<Guid> CollectGraphAssetIds(CanvasGraph graph)
    {
        foreach (var node in graph.Nodes)
        {
            if (node.AssetId is Guid assetId) yield return assetId;
            if (node.AgentResult?.PreviewAssetId is Guid previewId) yield return previewId;
            if (node.MultiView?.Slots is { } slots)
            {
                foreach (var slot in slots)
                {
                    if (slot?.AssetId is Guid slotAssetId) yield return slotAssetId;
                }
            }
            if (node.Keyframes?.FirstAssetId is Guid firstId) yield return firstId;
            if (node.Keyframes?.LastAssetId is Guid lastId) yield return lastId;
        }
    }

    private void AddCanvas(string name)
    {
        WriteCanvas(new CanvasDocument(CanvasSchemaVersion, Guid.NewGuid(), 0, name, [], new CanvasGraph(new(0, 0, 1), [], [])), previous: null);
    }

    private void WriteCanvas(CanvasDocument document, CanvasRow? previous, PendingGateAudit? gateAudit = null, PendingAgentJournal? agentJournal = null)
    {
        // Writers respect a claimed in-flight undo (its intent is pending): refuse instead of being clobbered by the restore.
        RequireNoPendingUndoInProject();
        var payload = System.Text.Encoding.UTF8.GetString(Encode(document));
        string? auditJson = gateAudit is null ? null : JsonSerializer.Serialize(gateAudit, Json);
        string? agentJournalJson = agentJournal is null ? null : JsonSerializer.Serialize(agentJournal, Json);
        var intent = new CanvasIntent(
            document.CanvasId,
            previous?.Revision ?? -1,
            previous?.Sha,
            StoragePaths.Digest(System.Text.Encoding.UTF8.GetBytes(payload)),
            payload,
            auditJson,
            agentJournalJson);
        database.Transaction(() => database.Execute(
            "INSERT INTO canvas_intent(id, previous_revision, previous_sha, next_sha, document, audit_json, agent_journal_json) VALUES(?, ?, ?, ?, ?, ?, ?)",
            Id(intent.Id), intent.PreviousRevision, intent.PreviousSha, intent.NextSha, intent.Document, intent.AuditJson, intent.AgentJournalJson));
        ApplyCanvasIntent(intent, retryableSave: true);
    }

    private void ApplyCanvasIntent(CanvasIntent intent, bool retryableSave)
    {
        var payload = System.Text.Encoding.UTF8.GetBytes(intent.Document);
        var document = Decode<CanvasDocument>(payload);
        if (intent.NextSha != StoragePaths.Digest(payload) || document.CanvasId != intent.Id ||
            document.Revision != intent.PreviousRevision + 1 || !IsCanvasSchemaSupported(document) || document.AssetIds is null)
        {
            throw Corrupt("The canvas journal has an invalid revision or checksum.");
        }
        if (document.Graph is { } graph)
            ValidateStoredGraph(graph, document.AssetIds);

        var indexed = database.Query("SELECT id, revision, document_sha FROM canvas WHERE id=?", ReadCanvasRow, Id(intent.Id)).SingleOrDefault();
        if ((indexed?.Revision ?? -1) != intent.PreviousRevision || indexed?.Sha != intent.PreviousSha)
            throw Corrupt("The canvas journal and database revision do not agree.");
        var location = CanvasPath(intent.Id);
        byte[]? previousBytes = null;
        bool wroteFile = false;
        try
        {
            var onDisk = DocumentHash(location);
            if (onDisk != intent.NextSha)
            {
                // Always keep the previous bytes so BOTH the interactive rollback and the recovery-time
                // abandonment of a conflicted undo can put the canvas file back.
                if (intent.PreviousSha is not null)
                    previousBytes = StoragePaths.ReadDocument(location);
                StoragePaths.WriteDocument(location, payload, () =>
                {
                    if (DocumentHash(location) != intent.PreviousSha)
                        throw Conflict("A canvas was changed by another program. Its contents were preserved.");
                }, overwrite: intent.PreviousSha is not null);
                wroteFile = true;
            }
        }
        catch (Exception ex) when (retryableSave &&
            (ex is ProjectException projectError && projectError.Code is "save_locked" or "project_conflict" ||
             ex is IOException or UnauthorizedAccessException))
        {
            // Replacement never completed. An unsuccessful interactive save must not apply later.
            try
            {
                database.Execute("DELETE FROM canvas_intent WHERE id=?", Id(intent.Id));
            }
            catch (ProjectException)
            {
                throw new ProjectException("save_in_doubt", "The save was interrupted. Reload the project to check the recovered revision.", true);
            }
            throw;
        }

        try
        {
            database.Transaction(() =>
            {
                if (intent.PreviousRevision == -1)
                    database.Execute("INSERT INTO canvas(id, position, revision, document_sha) VALUES(?, (SELECT COALESCE(MAX(position), -1) + 1 FROM canvas), ?, ?)",
                        Id(intent.Id), document.Revision, intent.NextSha);
                else
                    database.Execute("UPDATE canvas SET revision=?, document_sha=? WHERE id=?", document.Revision, intent.NextSha, Id(intent.Id));
                database.Execute("DELETE FROM canvas_ref WHERE canvas_id=?", Id(intent.Id));
                for (var index = 0; index < document.AssetIds.Length; index++)
                    database.Execute("INSERT INTO canvas_ref(canvas_id, position, asset_id) VALUES(?, ?, ?)", Id(intent.Id), index, Id(document.AssetIds[index]));
                if (!string.IsNullOrWhiteSpace(intent.AuditJson))
                {
                    PendingGateAudit? pendingAudit = JsonSerializer.Deserialize<PendingGateAudit>(intent.AuditJson, Json);
                    if (pendingAudit is not null)
                        InsertAuditRowIdempotent(pendingAudit);
                }
                if (!string.IsNullOrWhiteSpace(intent.AgentJournalJson))
                {
                    PendingAgentJournal? pendingJournal = JsonSerializer.Deserialize<PendingAgentJournal>(intent.AgentJournalJson, Json);
                    if (pendingJournal is not null)
                        ApplyPendingAgentJournalInTransaction(pendingJournal);
                }
                database.Execute("DELETE FROM canvas_intent WHERE id=?", Id(intent.Id));
            });
        }
        catch (ProjectException ex) when (!retryableSave && ex.Code is "agent_undo_conflict" &&
                                           !string.IsNullOrWhiteSpace(intent.AgentJournalJson) &&
                                           intent.AgentJournalJson.Contains("\"undo\"", StringComparison.Ordinal))
        {
            // Recovery-time re-verification refused to overwrite a Manifest write that was committed after the undo was
            // claimed. The claim is therefore abandoned for good (not retried forever): restore the canvas file, drop the
            // intent, release the claim and leave an audit row, so the project stays openable and the state is diagnosable.
            if (wroteFile && previousBytes is not null)
                StoragePaths.WriteDocument(location, previousBytes, () => { }, overwrite: true);
            AbandonConflictedUndoInTransaction(intent, ex);
            return;
        }
        catch when (retryableSave)
        {
            // Single-transaction commit failed interactively: SQLite has already rolled back every table
            // (canvas, canvas_ref, manifests, snapshot, op_log). Restore the canvas JSON file on disk and
            // drop the intent so neither disk nor DB contains a partial write. If the file rollback itself
            // cannot complete (or the file had ALREADY been advanced by an earlier attempt whose bytes we do
            // not hold), leave canvas_intent intact so Recover() finishes atomically on next open.
            bool fileAlreadyAdvanced = !wroteFile && intent.NextSha is not null && DocumentHash(location) == intent.NextSha;
            bool fileRestored = !wroteFile && !fileAlreadyAdvanced;
            if (wroteFile)
            {
                try
                {
                    if (previousBytes is not null)
                    {
                        StoragePaths.WriteDocument(location, previousBytes, () => { }, overwrite: true);
                        fileRestored = true;
                    }
                    else if (intent.PreviousSha is null)
                    {
                        // A first-ever canvas save must be removed on rollback. If the delete fails the intent is kept
                        // so Recover() re-applies it atomically instead of leaving disk/DB disagreeing.
                        fileRestored = StoragePaths.TryDelete(location);
                    }
                }
                catch
                {
                    fileRestored = false;
                }
            }
            if (fileRestored)
            {
                try { database.Execute("DELETE FROM canvas_intent WHERE id=?", Id(intent.Id)); }
                catch { }
            }
            else if (fileAlreadyAdvanced)
            {
                throw new ProjectException("save_in_doubt", "The save was interrupted after the canvas file was written. Reload the project to let recovery finish atomically.", true);
            }
            throw;
        }
    }

    private static string? DocumentHash(string path)
    {
        var bytes = StoragePaths.ReadDocument(path);
        return bytes is null ? null : StoragePaths.Digest(bytes);
    }

    private List<CanvasRow> CanvasRows() =>
        database.Query("SELECT id, revision, document_sha FROM canvas ORDER BY position", ReadCanvasRow);

    private static CanvasRow ReadCanvasRow(SqliteDatabase.Statement row) => new(ReadId(row.Text(0)), row.Integer(1), row.Text(2));

    private CanvasDocument ReadIndexedCanvas(CanvasRow row)
    {
        var bytes = StoragePaths.ReadDocument(CanvasPath(row.Id));
        if (bytes is null || StoragePaths.Digest(bytes) != row.Sha)
            throw Conflict("A canvas file is missing or was changed by another program. Its contents were preserved.");
        var document = Decode<CanvasDocument>(bytes);
        if (!IsCanvasSchemaSupported(document) || document.CanvasId != row.Id || document.Revision != row.Revision ||
            string.IsNullOrWhiteSpace(document.Name) || document.AssetIds is null)
        {
            throw Corrupt("Canvas metadata does not match the project index.");
        }
        if (document.Graph is { } graph)
            ValidateStoredGraph(graph, document.AssetIds);
        return document;
    }

    private void CheckAssetIds(Guid[] assetIds)
    {
        if (assetIds is null || assetIds.Distinct().Count() != assetIds.Length)
            throw new ProjectException("invalid_assets", "Canvas references must contain distinct assets.");
        if (assetIds.Length == 0)
            return;
        var available = database.Query("SELECT id FROM asset", row => ReadId(row.Text(0))).ToHashSet();
        if (!assetIds.All(available.Contains))
            throw new ProjectException("invalid_assets", "A canvas reference points to an asset outside this project.");
    }

    private void Recover()
    {
        foreach (var intent in database.Query("SELECT id, previous_revision, previous_sha, next_sha, document, audit_json, agent_journal_json FROM canvas_intent ORDER BY rowid",
            row => new CanvasIntent(ReadId(row.Text(0)), row.Integer(1), row.TextOrNull(2), row.Text(3), row.Text(4), row.TextOrNull(5), row.TextOrNull(6))))
        {
            ApplyCanvasIntent(intent, retryableSave: false);
        }
        RecoverAssets();
    }

    private void ClearAbandonedTemps()
    {
        StoragePaths.ClearOwnedTemps(root, StoragePaths.DocumentTempPrefix);
        StoragePaths.ClearOwnedTemps(Path.Combine(root, "canvases"), StoragePaths.DocumentTempPrefix);
        StoragePaths.ClearOwnedTemps(Path.Combine(root, SystemDirectoryName, "incoming"), "");
    }

    private static SqliteDatabase OpenDatabase(string system, bool create)
    {
        var index = Path.Combine(system, IndexName);
        if (!StoragePaths.FileExists(index) && !create)
            throw Corrupt("The project index is missing.");
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            StoragePaths.FileExists(index + suffix);
        return new SqliteDatabase(index, create);
    }

    private static void InitializeDatabase(SqliteDatabase database, Manifest manifest)
    {
        if (database.Query("SELECT name FROM sqlite_schema WHERE type='table'", row => row.Text(0)).Count != 0)
            throw new ProjectException("unsupported_schema", "The existing project index has an unsupported version.");
        database.EnableDurableWal();
        database.Transaction(() =>
        {
            database.Execute($"PRAGMA application_id={ApplicationId}; PRAGMA user_version={SchemaVersion}");
            database.Execute("""
                CREATE TABLE project(id TEXT PRIMARY KEY, name TEXT NOT NULL) STRICT;
                CREATE TABLE canvas(
                    id TEXT PRIMARY KEY, position INTEGER NOT NULL UNIQUE, revision INTEGER NOT NULL CHECK(revision>=0),
                    document_sha TEXT NOT NULL
                ) STRICT;
                CREATE TABLE asset(
                    id TEXT PRIMARY KEY, kind TEXT NOT NULL, name TEXT NOT NULL, relative_path TEXT NOT NULL UNIQUE,
                    imported_sha TEXT NOT NULL, imported_size INTEGER NOT NULL CHECK(imported_size>0),
                    external_path TEXT
                ) STRICT;
                CREATE TABLE canvas_ref(
                    canvas_id TEXT NOT NULL REFERENCES canvas(id) ON DELETE CASCADE,
                    position INTEGER NOT NULL, asset_id TEXT NOT NULL REFERENCES asset(id) ON DELETE RESTRICT,
                    PRIMARY KEY(canvas_id, position), UNIQUE(canvas_id, asset_id)
                ) STRICT;
                CREATE TABLE history_asset_ref(
                    task_id TEXT NOT NULL, position INTEGER NOT NULL,
                    asset_id TEXT NOT NULL REFERENCES asset(id) ON DELETE RESTRICT,
                    execution_sha TEXT NOT NULL, PRIMARY KEY(task_id, position)
                ) STRICT;
                CREATE TABLE canvas_intent(
                    id TEXT PRIMARY KEY, previous_revision INTEGER NOT NULL, previous_sha TEXT,
                    next_sha TEXT NOT NULL, document TEXT NOT NULL, audit_json TEXT, agent_journal_json TEXT
                ) STRICT;
                CREATE TABLE asset_intent(
                    id TEXT PRIMARY KEY, kind TEXT NOT NULL, name TEXT NOT NULL, relative_path TEXT NOT NULL UNIQUE,
                    imported_sha TEXT NOT NULL, imported_size INTEGER NOT NULL CHECK(imported_size>0),
                    external_path TEXT
                ) STRICT;
                """);
            database.Execute("INSERT INTO project(id, name) VALUES(?, ?)", Id(manifest.ProjectId), manifest.Name);
            CreateTaskTables(database);
            CreateAgentTables(database);
            CreateManifestTables(database);
            CreateAgentCanvasHistoryTables(database);
            CreateBlenderModelingTables(database);
        });
    }

    private static long ReadPragma(SqliteDatabase database, string pragma) => database.Query(pragma, row => row.Integer(0)).Single();

    private static void CheckDatabase(SqliteDatabase database, Manifest manifest)
    {
        var version = ReadPragma(database, "PRAGMA user_version");
        if (version is not (LegacySchemaVersion or CanvasSchemaVersion or AssetRefSchemaVersion or AgentSchemaVersion or ManifestV5SchemaVersion or ManifestV6SchemaVersion or ManifestV7SchemaVersion or AgentChannelV8SchemaVersion or AgentAnchorV9SchemaVersion or AgentCanvasHistoryV10SchemaVersion or AgentCanvasHistoryV11SchemaVersion or BlenderV12SchemaVersion or SchemaVersion))
            throw new ProjectException("unsupported_schema", "This project index version is unsupported. Its files were preserved.");
        if (ReadPragma(database, "PRAGMA application_id") != ApplicationId ||
            database.Query("SELECT name FROM project WHERE id=?", row => row.Text(0), Id(manifest.ProjectId)).SingleOrDefault() != manifest.Name)
        {
            throw Corrupt("The project file does not match its index.");
        }
    }

    private static void MigrateDatabase(SqliteDatabase database)
    {
        long version = ReadPragma(database, "PRAGMA user_version");
        bool needsVersionUpgrade = version != SchemaVersion;
        bool needsAssetColumn = !HasColumn(database, "asset", "external_path");
        bool needsIntentColumn = !HasColumn(database, "asset_intent", "external_path");
        bool needsCanvasIntentAuditColumn = !HasColumn(database, "canvas_intent", "audit_json");
        bool needsCanvasIntentAgentJournalColumn = !HasColumn(database, "canvas_intent", "agent_journal_json");
        bool needsAgentTables = !HasTable(database, "agent_session") || !HasTable(database, "agent_message");
        bool needsAgentAnchorTable = !HasTable(database, "agent_session_channel_anchor");
        bool needsAgentMessageChannelCols = HasTable(database, "agent_message") &&
            (!HasColumn(database, "agent_message", "channel_id") ||
             !HasColumn(database, "agent_message", "channel_name") ||
             !HasColumn(database, "agent_message", "model_id"));
        bool needsManifestTables = !HasTable(database, "modular_manifest") || !HasTable(database, "manifest_item") || !HasTable(database, "manifest_audit_log");
        bool needsItemRevision = HasTable(database, "manifest_item") && !HasColumn(database, "manifest_item", "revision");
        bool needsAuditAppendOnly = HasTable(database, "manifest_audit_log") && !HasColumn(database, "manifest_audit_log", "manifest_name_snapshot");
        bool needsAuditRequestDigest = HasTable(database, "manifest_audit_log") && !needsAuditAppendOnly && !HasColumn(database, "manifest_audit_log", "request_digest");
        bool needsCanvasHistoryTables = !HasTable(database, "agent_canvas_turn_snapshot") || !HasTable(database, "agent_canvas_op_log");
        bool needsCanvasHistoryV11Migration = !needsCanvasHistoryTables && NeedsAgentCanvasHistoryV11Migration(database);
        bool needsDeleteBudgetTable = !HasTable(database, "agent_canvas_delete_budget");
        bool needsBlenderModelingTables = !HasTable(database, "blender_modeling_task") || !HasTable(database, "blender_modeling_audit");
        bool needsBlenderAuditCanvasColumn = !needsBlenderModelingTables && !HasColumn(database, "blender_modeling_audit", "canvas_id");
        if (!needsVersionUpgrade && !needsAssetColumn && !needsIntentColumn && !needsCanvasIntentAuditColumn && !needsCanvasIntentAgentJournalColumn &&
            !needsAgentTables && !needsAgentAnchorTable && !needsAgentMessageChannelCols && !needsManifestTables && !needsItemRevision &&
            !needsAuditAppendOnly && !needsAuditRequestDigest && !needsCanvasHistoryTables && !needsCanvasHistoryV11Migration && !needsDeleteBudgetTable &&
            !needsBlenderModelingTables && !needsBlenderAuditCanvasColumn)
            return;
        database.Transaction(() =>
        {
            if (version == LegacySchemaVersion) CreateTaskTables(database);
            if (needsAssetColumn) database.Execute("ALTER TABLE asset ADD COLUMN external_path TEXT");
            if (needsIntentColumn) database.Execute("ALTER TABLE asset_intent ADD COLUMN external_path TEXT");
            if (needsCanvasIntentAuditColumn) database.Execute("ALTER TABLE canvas_intent ADD COLUMN audit_json TEXT");
            if (needsCanvasIntentAgentJournalColumn) database.Execute("ALTER TABLE canvas_intent ADD COLUMN agent_journal_json TEXT");
            if (needsAgentTables) CreateAgentTables(database);
            if (needsAgentAnchorTable) MigrateAgentChannelAnchors(database);
            if (needsAgentMessageChannelCols)
            {
                if (!HasColumn(database, "agent_message", "channel_id"))
                    database.Execute("ALTER TABLE agent_message ADD COLUMN channel_id TEXT");
                if (!HasColumn(database, "agent_message", "channel_name"))
                    database.Execute("ALTER TABLE agent_message ADD COLUMN channel_name TEXT");
                if (!HasColumn(database, "agent_message", "model_id"))
                    database.Execute("ALTER TABLE agent_message ADD COLUMN model_id TEXT");
            }
            if (needsManifestTables) CreateManifestTables(database);
            if (needsItemRevision) database.Execute("ALTER TABLE manifest_item ADD COLUMN revision INTEGER NOT NULL DEFAULT 0");
            if (needsAuditAppendOnly) MigrateAuditLogToAppendOnly(database);
            if (needsAuditRequestDigest) database.Execute("ALTER TABLE manifest_audit_log ADD COLUMN request_digest TEXT");
            if (needsCanvasHistoryTables) CreateAgentCanvasHistoryTables(database);
            if (needsCanvasHistoryV11Migration) MigrateAgentCanvasHistoryToV11(database);
            if (needsDeleteBudgetTable) CreateAgentCanvasHistoryTables(database);
            if (needsBlenderModelingTables) CreateBlenderModelingTables(database);
            if (needsBlenderAuditCanvasColumn) MigrateBlenderAuditCanvasColumn(database);
            if (needsVersionUpgrade) database.Execute($"PRAGMA user_version={SchemaVersion}");
        });
    }

    private static bool HasTable(SqliteDatabase database, string table) =>
        database.Query("SELECT 1 FROM sqlite_schema WHERE type='table' AND name=?", row => row.Integer(0), table).Count > 0;

    private static bool HasColumn(SqliteDatabase database, string table, string column) =>
        database.Query($"PRAGMA table_info({table})", row => row.Text(1))
            .Any(name => string.Equals(name, column, StringComparison.OrdinalIgnoreCase));

    private static FileStream Acquire(string path, bool create)
    {
        if (!StoragePaths.FileExists(path) && !create)
            throw Corrupt("The project lock metadata is missing.");
        try
        {
            return new FileStream(path, create ? FileMode.OpenOrCreate : FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when (StoragePaths.IsSharingViolation(ex))
        {
            throw new ProjectException("project_busy", "Another process has this project open. Try again shortly.", true);
        }
    }

    private static Manifest ReadManifest(byte[] bytes)
    {
        var manifest = Decode<Manifest>(bytes);
        if (manifest.SchemaVersion != ManifestSchemaVersion)
            throw new ProjectException("unsupported_schema", "This project file version is unsupported. Its files were preserved.");
        if (manifest.ProjectId == Guid.Empty || string.IsNullOrWhiteSpace(manifest.Name))
            throw Corrupt("The project file is missing its identifier or name.");
        return manifest;
    }

    private static byte[] Encode<T>(T document) => JsonSerializer.SerializeToUtf8Bytes(document, Json);

    private static T Decode<T>(byte[] bytes) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw Corrupt("The project document is empty.");
        }
        catch (JsonException)
        {
            throw Corrupt("A project document contains invalid JSON.");
        }
    }

    private static Guid ReadId(string value) => Guid.TryParseExact(value, "N", out var result) && result != Guid.Empty
        ? result : throw Corrupt("A project identifier is invalid.");

    private static string Id(Guid value) => value.ToString("N");

    private static void RequireAbsent(string path)
    {
        if (StoragePaths.Check(path) is not null)
            throw Conflict("An existing file occupies a project path.");
    }

    private static ProjectException Corrupt(string detail) => new("project_corrupt", detail);

    private static ProjectException Conflict(string detail) => new("project_conflict", detail, true);

    private static string NormalizeName(string name)
    {
        var clean = name?.Trim();
        if (string.IsNullOrEmpty(clean) || clean.Length > 160 || clean.Any(char.IsControl))
            throw new ProjectException("invalid_name", "Enter a name between 1 and 160 characters, without control characters.");
        return clean;
    }

    private string CanvasPath(Guid id) => Path.Combine(root, "canvases", Id(id) + ".json");

    private T InProject<T>(Func<T> action)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return WithFileErrors(action);
        }
    }

    private static T WithFileErrors<T>(Func<T> action)
    {
        try { return action(); }
        catch (IOException ex) when (StoragePaths.IsSharingViolation(ex))
        {
            throw new ProjectException("project_busy", "A project file is in use. Try again shortly.", true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ProjectException("storage_io", "A file could not be read or written. Check location, space and access.", true);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            database.Dispose();
            ownership.Dispose();
        }
    }

    private sealed record Manifest(int SchemaVersion, Guid ProjectId, string Name);

    private sealed record CanvasRow(Guid Id, long Revision, string Sha);

    private sealed record CanvasIntent(Guid Id, long PreviousRevision, string? PreviousSha, string NextSha, string Document, string? AuditJson = null, string? AgentJournalJson = null);

    private static bool IsCanvasSchemaSupported(CanvasDocument document) =>
        document.SchemaVersion == LegacySchemaVersion && document.Graph is null ||
        document.SchemaVersion == CanvasSchemaVersion && document.Graph is not null;

    private sealed record CanvasDocument(int SchemaVersion, Guid CanvasId, long Revision, string Name, Guid[] AssetIds, CanvasGraph? Graph = null)
    {
        internal CanvasSnapshot ToSnapshot() => new(CanvasId, Name, Revision, AssetIds, Graph ?? LegacyGraph(CanvasId, AssetIds));
    }
}
