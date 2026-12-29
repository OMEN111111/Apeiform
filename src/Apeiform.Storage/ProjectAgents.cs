using System.Globalization;
using Apeiform.Contracts;

namespace Apeiform.Storage;

public sealed partial class ProjectStore
{
    private static void CreateAgentTables(SqliteDatabase database) => database.Execute("""
        CREATE TABLE IF NOT EXISTS agent_session(
            id TEXT PRIMARY KEY,
            title TEXT NOT NULL,
            canvas_id TEXT REFERENCES canvas(id) ON DELETE SET NULL,
            channel_id TEXT NOT NULL,
            channel_kind TEXT NOT NULL,
            channel_name TEXT NOT NULL,
            model_id TEXT NOT NULL,
            permission_mode TEXT NOT NULL,
            external_session_id TEXT,
            status TEXT NOT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        ) STRICT;
        CREATE INDEX IF NOT EXISTS agent_session_updated ON agent_session(updated_at DESC);
        CREATE TABLE IF NOT EXISTS agent_message(
            id TEXT PRIMARY KEY,
            session_id TEXT NOT NULL REFERENCES agent_session(id) ON DELETE CASCADE,
            turn_id TEXT NOT NULL,
            seq INTEGER NOT NULL,
            role TEXT NOT NULL,
            content_markdown TEXT NOT NULL,
            thinking_text TEXT,
            attached_context_json TEXT,
            status TEXT NOT NULL,
            error_code TEXT,
            error_message TEXT,
            created_at TEXT NOT NULL,
            channel_id TEXT,
            channel_name TEXT,
            model_id TEXT,
            UNIQUE(session_id, seq)
        ) STRICT;
        CREATE TABLE IF NOT EXISTS agent_session_channel_anchor(
            session_id TEXT NOT NULL REFERENCES agent_session(id) ON DELETE CASCADE,
            channel_id TEXT NOT NULL,
            external_session_id TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            PRIMARY KEY(session_id, channel_id)
        ) STRICT;
        """);

    private static void MigrateAgentChannelAnchors(SqliteDatabase database)
    {
        database.Execute("""
            CREATE TABLE IF NOT EXISTS agent_session_channel_anchor(
                session_id TEXT NOT NULL REFERENCES agent_session(id) ON DELETE CASCADE,
                channel_id TEXT NOT NULL,
                external_session_id TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY(session_id, channel_id)
            ) STRICT;
            INSERT OR IGNORE INTO agent_session_channel_anchor(session_id, channel_id, external_session_id, updated_at)
            SELECT id, channel_id, external_session_id, updated_at
            FROM agent_session
            WHERE external_session_id IS NOT NULL AND length(trim(external_session_id)) > 0;
            """);
    }

    private const string ReadAgentSessionSql =
        "SELECT id, title, canvas_id, channel_id, channel_kind, channel_name, model_id, permission_mode, external_session_id, status, created_at, updated_at FROM agent_session";

    private const string ReadAgentMessageSql =
        "SELECT id, session_id, turn_id, seq, role, content_markdown, thinking_text, attached_context_json, status, error_code, error_message, created_at, channel_id, channel_name, model_id FROM agent_message";

    public AgentSession[] ListAgentSessions() => InProject(() =>
        database.Query(ReadAgentSessionSql + " ORDER BY updated_at DESC, rowid DESC", ReadAgentSessionRow).ToArray());

    public AgentSession? GetAgentSession(Guid sessionId) => InProject(() =>
    {
        if (sessionId == Guid.Empty)
            return null;
        return database.Query(ReadAgentSessionSql + " WHERE id=?", ReadAgentSessionRow, Id(sessionId)).SingleOrDefault();
    });

    public AgentSession CreateAgentSession(
        string title,
        Guid? canvasId,
        string channelId,
        string channelKind,
        string channelName,
        string modelId,
        string permissionMode = "ask") => InProject(() =>
    {
        string cleanTitle = NormalizeName(title);
        string cleanChannelId = RequireAgentField(channelId, "Channel ID");
        string cleanChannelKind = RequireAgentField(channelKind, "Channel kind");
        string cleanChannelName = RequireAgentField(channelName, "Channel name");
        string cleanModelId = (modelId ?? string.Empty).Trim();
        if (cleanModelId.Length > 200 || cleanModelId.Any(char.IsControl))
            throw InvalidAgent("Model ID contains unsupported characters.");
        string cleanMode = NormalizePermissionMode(permissionMode);
        if (canvasId is Guid cid)
            RequireTaskCanvas(cid);

        Guid sessionId = Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowText = FormatTimestamp(now);
        database.Transaction(() =>
        {
            database.Execute(
                """
                INSERT INTO agent_session(
                    id, title, canvas_id, channel_id, channel_kind, channel_name,
                    model_id, permission_mode, external_session_id, status, created_at, updated_at
                ) VALUES(?, ?, ?, ?, ?, ?, ?, ?, NULL, 'active', ?, ?)
                """,
                Id(sessionId), cleanTitle, canvasId is Guid c ? Id(c) : null,
                cleanChannelId, cleanChannelKind, cleanChannelName,
                cleanModelId, cleanMode, nowText, nowText);
        });

        return new AgentSession(
            sessionId, cleanTitle, canvasId, cleanChannelId, cleanChannelKind, cleanChannelName,
            cleanModelId, cleanMode, null, "active", now, now);
    });

    public void UpdateAgentSessionExternalId(Guid sessionId, string? externalSessionId, string? channelId = null) => InProject(() =>
    {
        RequireAgentSessionExists(sessionId);
        string? trimmed = string.IsNullOrWhiteSpace(externalSessionId) ? null : externalSessionId.Trim();
        if (trimmed is { Length: > 256 } || (trimmed is not null && trimmed.Any(char.IsControl)))
            throw InvalidAgent("External session ID is invalid.");
        string nowText = FormatTimestamp(DateTimeOffset.UtcNow);
        database.Transaction(() =>
        {
            string activeChannel = !string.IsNullOrWhiteSpace(channelId)
                ? RequireAgentField(channelId, "Channel ID")
                : database.Query("SELECT channel_id FROM agent_session WHERE id=?", row => row.Text(0), Id(sessionId)).Single();

            if (trimmed is not null)
            {
                database.Execute(
                    """
                    INSERT INTO agent_session_channel_anchor(session_id, channel_id, external_session_id, updated_at)
                    VALUES(?, ?, ?, ?)
                    ON CONFLICT(session_id, channel_id)
                    DO UPDATE SET external_session_id=excluded.external_session_id, updated_at=excluded.updated_at
                    """,
                    Id(sessionId), activeChannel, trimmed, nowText);
            }
            else
            {
                database.Execute(
                    "DELETE FROM agent_session_channel_anchor WHERE session_id=? AND channel_id=?",
                    Id(sessionId), activeChannel);
            }

            database.Execute(
                "UPDATE agent_session SET external_session_id=?, updated_at=? WHERE id=?",
                trimmed, nowText, Id(sessionId));
        });
        return true;
    });

    public string? GetAgentSessionExternalIdForChannel(Guid sessionId, string channelId) => InProject(() =>
    {
        if (sessionId == Guid.Empty || string.IsNullOrWhiteSpace(channelId))
            return null;
        string cleanChannel = RequireAgentField(channelId, "Channel ID");
        return database.Query(
            "SELECT external_session_id FROM agent_session_channel_anchor WHERE session_id=? AND channel_id=?",
            row => row.Text(0), Id(sessionId), cleanChannel).SingleOrDefault();
    });

    public AgentSession UpdateAgentSessionSettings(
        Guid sessionId,
        string modelId,
        string permissionMode,
        string? channelId = null,
        string? channelKind = null,
        string? channelName = null,
        bool clearExternalSessionId = false) => InProject(() =>
    {
        RequireAgentSessionExists(sessionId);
        string cleanModelId = (modelId ?? string.Empty).Trim();
        if (cleanModelId.Length > 200 || cleanModelId.Any(char.IsControl))
            throw InvalidAgent("Model ID contains unsupported characters.");
        string cleanMode = NormalizePermissionMode(permissionMode);
        string nowText = FormatTimestamp(DateTimeOffset.UtcNow);
        database.Transaction(() =>
        {
            if (!string.IsNullOrWhiteSpace(channelId))
            {
                string cleanChannelId = RequireAgentField(channelId, "Channel ID");
                string cleanChannelKind = RequireAgentField(channelKind ?? cleanChannelId, "Channel kind");
                string cleanChannelName = RequireAgentField(channelName ?? cleanChannelId, "Channel name");

                // Preserve previous channel's resume anchor in agent_session_channel_anchor,
                // and restore target channel's saved anchor (if any) when switching back!
                (string prevChannelId, string? prevExtId) = database.Query(
                    "SELECT channel_id, external_session_id FROM agent_session WHERE id=?",
                    row => (row.Text(0), row.TextOrNull(1)), Id(sessionId)).Single();
                if (!string.IsNullOrWhiteSpace(prevExtId))
                {
                    database.Execute(
                        """
                        INSERT INTO agent_session_channel_anchor(session_id, channel_id, external_session_id, updated_at)
                        VALUES(?, ?, ?, ?)
                        ON CONFLICT(session_id, channel_id)
                        DO UPDATE SET external_session_id=excluded.external_session_id, updated_at=excluded.updated_at
                        """,
                        Id(sessionId), prevChannelId, prevExtId.Trim(), nowText);
                }

                string? restoredAnchor = clearExternalSessionId
                    ? database.Query(
                        "SELECT external_session_id FROM agent_session_channel_anchor WHERE session_id=? AND channel_id=?",
                        row => row.Text(0), Id(sessionId), cleanChannelId).SingleOrDefault()
                    : prevExtId;

                database.Execute(
                    "UPDATE agent_session SET channel_id=?, channel_kind=?, channel_name=?, model_id=?, permission_mode=?, external_session_id=?, updated_at=? WHERE id=?",
                    cleanChannelId, cleanChannelKind, cleanChannelName, cleanModelId, cleanMode, restoredAnchor, nowText, Id(sessionId));
            }
            else if (clearExternalSessionId)
            {
                database.Execute(
                    "UPDATE agent_session SET model_id=?, permission_mode=?, external_session_id=NULL, updated_at=? WHERE id=?",
                    cleanModelId, cleanMode, nowText, Id(sessionId));
            }
            else
            {
                database.Execute(
                    "UPDATE agent_session SET model_id=?, permission_mode=?, updated_at=? WHERE id=?",
                    cleanModelId, cleanMode, nowText, Id(sessionId));
            }
        });
        return GetAgentSession(sessionId)!;
    });

    public AgentMessage AppendAgentMessage(
        Guid sessionId,
        Guid turnId,
        string role,
        string contentMarkdown,
        string status = "completed",
        string? thinkingText = null,
        string? attachedContextJson = null,
        string? errorCode = null,
        string? errorMessage = null,
        string? channelId = null,
        string? channelName = null,
        string? modelId = null) => InProject(() =>
    {
        if (turnId == Guid.Empty)
            throw InvalidAgent("A valid turn ID is required.");
        string cleanRole = NormalizeAgentRole(role);
        string cleanStatus = NormalizeAgentMessageStatus(status);
        string content = contentMarkdown ?? string.Empty;
        string? cleanChannelId = string.IsNullOrWhiteSpace(channelId) ? null : RequireAgentField(channelId, "Channel ID");
        string? cleanChannelName = string.IsNullOrWhiteSpace(channelName) ? null : RequireAgentField(channelName, "Channel name");
        string? cleanModelId = string.IsNullOrWhiteSpace(modelId) ? null : modelId.Trim();
        if (cleanModelId is { Length: > 200 } || (cleanModelId is not null && cleanModelId.Any(char.IsControl)))
            throw InvalidAgent("Model ID contains unsupported characters.");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowText = FormatTimestamp(now);
        Guid messageId = Guid.NewGuid();
        long seq = 0;

        database.Transaction(() =>
        {
            RequireAgentSessionExists(sessionId);
            seq = database.Query(
                "SELECT COALESCE(MAX(seq), 0) + 1 FROM agent_message WHERE session_id=?",
                row => row.Integer(0), Id(sessionId)).Single();
            database.Execute(
                """
                INSERT INTO agent_message(
                    id, session_id, turn_id, seq, role, content_markdown, thinking_text,
                    attached_context_json, status, error_code, error_message, created_at,
                    channel_id, channel_name, model_id
                ) VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                Id(messageId), Id(sessionId), Id(turnId), seq, cleanRole, content,
                thinkingText, attachedContextJson, cleanStatus, errorCode, errorMessage, nowText,
                cleanChannelId, cleanChannelName, cleanModelId);
            database.Execute("UPDATE agent_session SET updated_at=? WHERE id=?", nowText, Id(sessionId));
        });

        return new AgentMessage(
            messageId, sessionId, turnId, seq, cleanRole, content,
            thinkingText, attachedContextJson, cleanStatus, errorCode, errorMessage, now,
            cleanChannelId, cleanChannelName, cleanModelId);
    });

    public void UpdateAgentMessage(
        Guid messageId,
        string contentMarkdown,
        string status,
        string? thinkingText = null,
        string? errorCode = null,
        string? errorMessage = null) => InProject(() =>
    {
        if (messageId == Guid.Empty)
            throw InvalidAgent("A valid message ID is required.");
        string cleanStatus = NormalizeAgentMessageStatus(status);
        string content = contentMarkdown ?? string.Empty;
        string nowText = FormatTimestamp(DateTimeOffset.UtcNow);

        database.Transaction(() =>
        {
            string? sessionIdText = database.Query(
                "SELECT session_id FROM agent_message WHERE id=?",
                row => row.Text(0), Id(messageId)).SingleOrDefault();
            if (sessionIdText is null)
                throw new ProjectException("agent_message_missing", "The selected agent message no longer exists.");
            database.Execute(
                """
                UPDATE agent_message
                SET content_markdown=?, thinking_text=?, status=?, error_code=?, error_message=?
                WHERE id=?
                """,
                content, thinkingText, cleanStatus, errorCode, errorMessage, Id(messageId));
            database.Execute("UPDATE agent_session SET updated_at=? WHERE id=?", nowText, sessionIdText);
        });
        return true;
    });

    public AgentSessionHistory GetAgentSessionHistory(Guid sessionId) => InProject(() =>
    {
        if (sessionId == Guid.Empty)
            throw new ProjectException("agent_session_missing", "The selected agent session does not exist.");
        AgentSession session = database.Query(
            ReadAgentSessionSql + " WHERE id=?",
            ReadAgentSessionRow, Id(sessionId)).SingleOrDefault()
            ?? throw new ProjectException("agent_session_missing", "The selected agent session does not exist.");
        AgentMessage[] messages = database.Query(
            ReadAgentMessageSql + " WHERE session_id=? ORDER BY seq ASC",
            ReadAgentMessageRow, Id(sessionId)).ToArray();
        return new AgentSessionHistory(session, messages);
    });

    public bool DeleteAgentSession(Guid sessionId) => InProject(() =>
    {
        if (sessionId == Guid.Empty)
            return false;
        bool existed = false;
        database.Transaction(() =>
        {
            existed = database.Query("SELECT 1 FROM agent_session WHERE id=?", row => row.Integer(0), Id(sessionId)).Count > 0;
            if (existed)
                database.Execute("DELETE FROM agent_session WHERE id=?", Id(sessionId));
        });
        return existed;
    });

    public AgentSession RenameAgentSession(Guid sessionId, string title) => InProject(() =>
    {
        string cleanTitle = NormalizeName(title);
        string nowText = FormatTimestamp(DateTimeOffset.UtcNow);
        AgentSession? updated = null;
        database.Transaction(() =>
        {
            RequireAgentSessionExists(sessionId);
            database.Execute(
                "UPDATE agent_session SET title=?, updated_at=? WHERE id=?",
                cleanTitle, nowText, Id(sessionId));
            updated = database.Query(
                ReadAgentSessionSql + " WHERE id=?",
                ReadAgentSessionRow, Id(sessionId)).Single();
        });
        return updated!;
    });

    private void RequireAgentSessionExists(Guid sessionId)
    {
        if (sessionId == Guid.Empty ||
            database.Query("SELECT 1 FROM agent_session WHERE id=?", row => row.Integer(0), Id(sessionId)).Count == 0)
        {
            throw new ProjectException("agent_session_missing", "The selected agent session does not exist.");
        }
    }

    private static AgentSession ReadAgentSessionRow(SqliteDatabase.Statement row)
    {
        Guid id = ReadId(row.Text(0));
        string title = row.Text(1);
        Guid? canvasId = row.TextOrNull(2) is { Length: > 0 } cid ? ReadId(cid) : null;
        string channelId = row.Text(3);
        string channelKind = row.Text(4);
        string channelName = row.Text(5);
        string modelId = row.Text(6);
        string permissionMode = row.Text(7);
        string? externalSessionId = row.TextOrNull(8);
        string status = row.Text(9);
        DateTimeOffset createdAt = ParseTimestamp(row.Text(10));
        DateTimeOffset updatedAt = ParseTimestamp(row.Text(11));
        return new AgentSession(
            id, title, canvasId, channelId, channelKind, channelName,
            modelId, permissionMode, externalSessionId, status, createdAt, updatedAt);
    }

    private static AgentMessage ReadAgentMessageRow(SqliteDatabase.Statement row)
    {
        Guid id = ReadId(row.Text(0));
        Guid sessionId = ReadId(row.Text(1));
        Guid turnId = ReadId(row.Text(2));
        long seq = row.Integer(3);
        string role = row.Text(4);
        string content = row.Text(5);
        string? thinking = row.TextOrNull(6);
        string? contextJson = row.TextOrNull(7);
        string status = row.Text(8);
        string? errorCode = row.TextOrNull(9);
        string? errorMessage = row.TextOrNull(10);
        DateTimeOffset createdAt = ParseTimestamp(row.Text(11));
        string? channelId = row.TextOrNull(12);
        string? channelName = row.TextOrNull(13);
        string? modelId = row.TextOrNull(14);
        return new AgentMessage(
            id, sessionId, turnId, seq, role, content,
            thinking, contextJson, status, errorCode, errorMessage, createdAt,
            channelId, channelName, modelId);
    }

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
            ? parsed
            : throw Corrupt("An agent timestamp in the project index is invalid.");

    private static string RequireAgentField(string value, string label)
    {
        string clean = (value ?? string.Empty).Trim();
        if (clean.Length is 0 or > 160 || clean.Any(char.IsControl))
            throw InvalidAgent($"{label} must be between 1 and 160 characters without control characters.");
        return clean;
    }

    private static string NormalizePermissionMode(string? mode) => (mode ?? "ask").Trim().ToLowerInvariant() switch
    {
        "plan" => "plan",
        "ask" => "ask",
        "auto-safe" => "auto-safe",
        _ => throw InvalidAgent("Permission mode must be plan, ask, or auto-safe."),
    };

    private static string NormalizeAgentRole(string role) => (role ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "user" => "user",
        "assistant" => "assistant",
        "system" => "system",
        _ => throw InvalidAgent("Message role must be user, assistant, or system."),
    };

    private static string NormalizeAgentMessageStatus(string status) => (status ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "streaming" => "streaming",
        "completed" => "completed",
        "cancelled" => "cancelled",
        "error" => "error",
        "waiting" => "waiting",
        "partial" => "partial",
        _ => throw InvalidAgent("Message status must be streaming, completed, cancelled, error, waiting, or partial."),
    };

    private static ProjectException InvalidAgent(string message) => new("invalid_agent_data", message);
}
