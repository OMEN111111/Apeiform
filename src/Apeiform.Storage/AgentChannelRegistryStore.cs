using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Apeiform.Contracts;

namespace Apeiform.Storage;

/// <summary>
/// Persisted configuration row for a local Agent channel in the global SQLite registry.
/// Strictly stores zero credentials, tokens, cookies, or secret headers.
/// </summary>
public sealed record StoredAgentChannel(
    string Id,
    AgentProviderKind Kind,
    string DisplayName,
    bool Added,
    bool Enabled,
    bool IsDefault,
    string? AccountId,
    string? DefaultModelId,
    string Status,
    string? ComponentVersion,
    string? ExecutablePath,
    AgentModelInfo[] CachedModels,
    string[] CachedWarnings,
    int SortOrder,
    DateTimeOffset UpdatedAt,
    AgentConfirmedCatalogModel[]? ConfirmedModels = null,
    string? ManualModelId = null);

/// <summary>
/// App-level SQLite WAL store (`agent-registry.sqlite`) for unified local Agent channels.
/// Losslessly seeds/migrates legacy Codex/opencode/Claude channels while allowing users to add,
/// configure, enable/disable, set default, and remove channels in Settings.
/// </summary>
public sealed partial class AgentChannelRegistryStore : IDisposable
{
    private const int SchemaVersion = 6;
    private const int ApplicationId = 0x41504143; // "APAC" (Apeiform Agent Channels)
    private const string DatabaseFileName = "agent-registry.sqlite";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly object _gate = new();
    private readonly SqliteDatabase _database;
    private bool _disposed;

    public AgentChannelRegistryStore(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        string dir = Path.GetFullPath(dataDirectory);
        StoragePaths.EnsureDirectory(dir);
        string dbPath = Path.Combine(dir, DatabaseFileName);
        _database = new SqliteDatabase(dbPath, create: true);
        try
        {
            InitializeOrMigrate();
        }
        catch
        {
            _database.Dispose();
            throw;
        }
    }

    public StoredAgentChannel[] List() => InLock(() =>
        _database.Query(
            """
            SELECT id, kind, display_name, added, enabled, is_default, account_id, default_model_id,
                   status, component_version, executable_path, models_json, warnings_json, sort_order, updated_at, confirmed_models_json, manual_model_id
            FROM agent_channel
            ORDER BY sort_order ASC, id ASC
            """,
            ReadRow).ToArray());

    public StoredAgentChannel? Get(string channelId) => InLock(() =>
    {
        if (string.IsNullOrWhiteSpace(channelId))
            return null;
        string clean = channelId.Trim().ToLowerInvariant();
        return _database.Query(
            """
            SELECT id, kind, display_name, added, enabled, is_default, account_id, default_model_id,
                   status, component_version, executable_path, models_json, warnings_json, sort_order, updated_at, confirmed_models_json, manual_model_id
            FROM agent_channel
            WHERE id=?
            """,
            ReadRow,
            clean).SingleOrDefault();
    });

    public StoredAgentChannel Save(
        string id,
        AgentProviderKind kind,
        string displayName,
        bool added,
        bool enabled,
        bool setAsDefault,
        string? accountId,
        string? defaultModelId,
        string? status = null,
        string? componentVersion = null,
        string? executablePath = null,
        AgentModelInfo[]? cachedModels = null,
        string[]? cachedWarnings = null,
        int? sortOrder = null,
        bool updateManualModel = false,
        string? manualModelId = null) => InLock(() =>
    {
        string cleanId = NormalizeChannelId(id);
        string cleanName = NormalizeDisplayName(displayName);
        string? cleanAccount = NormalizeOptionalField(accountId, 128, "Account ID");
        string? cleanModel = NormalizeOptionalField(defaultModelId, 200, "Default model ID");
        string? cleanVersion = NormalizeOptionalField(componentVersion, 160, "Component version");
        string? cleanExe = NormalizeOptionalField(executablePath, 512, "Executable path");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowText = now.ToString("O", CultureInfo.InvariantCulture);

        StoredAgentChannel? existing = GetUnlocked(cleanId);
        string? effectiveManual = updateManualModel
            ? NormalizeOptionalField(manualModelId, 200, "Manual model ID")
            : existing?.ManualModelId;
        bool effectiveEnabled = added && enabled;
        bool effectiveDefault = setAsDefault && effectiveEnabled;
        string effectiveStatus = !string.IsNullOrWhiteSpace(status)
            ? status.Trim()
            : existing?.Status ?? "unknown";
        int effectiveSort = sortOrder ?? existing?.SortOrder ?? DefaultSortOrder(cleanId);
        string modelsJson = JsonSerializer.Serialize(SanitizeModelsForStorage(cachedModels ?? existing?.CachedModels ?? []), Json);
        string warningsJson = JsonSerializer.Serialize(SanitizeWarningsForStorage(cachedWarnings ?? existing?.CachedWarnings ?? []), Json);
        // Ordinary channels.save MUST NEVER mutate confirmed catalog models; preserve existing strictly.
        AgentConfirmedCatalogModel[] preservedConfirmed = SanitizeConfirmedCatalogModels(cleanId, existing?.ConfirmedModels ?? []);
        string confirmedModelsJson = JsonSerializer.Serialize(preservedConfirmed, Json);

        _database.Transaction(() =>
        {
            if (effectiveDefault)
                _database.Execute("UPDATE agent_channel SET is_default=0 WHERE id<>?", cleanId);

            if (existing is null)
            {
                _database.Execute(
                    """
                    INSERT INTO agent_channel(
                        id, kind, display_name, added, enabled, is_default, account_id, default_model_id,
                        status, component_version, executable_path, models_json, warnings_json, sort_order, updated_at, confirmed_models_json, manual_model_id
                    ) VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                    """,
                    cleanId,
                    kind.ToString(),
                    cleanName,
                    added ? 1 : 0,
                    effectiveEnabled ? 1 : 0,
                    effectiveDefault ? 1 : 0,
                    cleanAccount,
                    cleanModel,
                    effectiveStatus,
                    cleanVersion,
                    cleanExe,
                    modelsJson,
                    warningsJson,
                    effectiveSort,
                    nowText,
                    confirmedModelsJson,
                    effectiveManual);
            }
            else
            {
                int keepDefault = setAsDefault ? (effectiveDefault ? 1 : 0) : (effectiveEnabled && existing.IsDefault ? 1 : 0);
                _database.Execute(
                    """
                    UPDATE agent_channel
                    SET kind=?, display_name=?, added=?, enabled=?, is_default=?, account_id=?, default_model_id=?,
                        status=?, component_version=?, executable_path=?, models_json=?, warnings_json=?, sort_order=?, updated_at=?, manual_model_id=?
                    WHERE id=?
                    """,
                    kind.ToString(),
                    cleanName,
                    added ? 1 : 0,
                    effectiveEnabled ? 1 : 0,
                    keepDefault,
                    cleanAccount ?? existing.AccountId,
                    cleanModel ?? existing.DefaultModelId,
                    effectiveStatus,
                    cleanVersion ?? existing.ComponentVersion,
                    cleanExe ?? existing.ExecutablePath,
                    modelsJson,
                    warningsJson,
                    effectiveSort,
                    nowText,
                    effectiveManual,
                    cleanId);
            }
        });

        return GetUnlocked(cleanId)!;
    });

    /// <summary>
    /// Dedicated backend-only mutator for account-bound catalog model confirmations.
    /// Called ONLY after Desktop native confirmation ticket validation; never reachable from ordinary channels.save.
    /// When <paramref name="scopeAccountId"/> is specified, only replaces entries belonging to that account.
    /// </summary>
    public StoredAgentChannel SetConfirmedCatalogModels(
        string id,
        string? scopeAccountId,
        AgentConfirmedCatalogModel[] replacementEntries) => InLock(() =>
    {
        string cleanId = NormalizeChannelId(id);
        StoredAgentChannel existing = GetUnlocked(cleanId)
            ?? throw new ProjectException("agent_channel_missing", $"Channel '{cleanId}' does not exist in registry.");

        string? cleanScopeAcc = NormalizeOptionalField(scopeAccountId, 128, "Account ID");
        AgentConfirmedCatalogModel[] sanitizedIncoming = SanitizeConfirmedCatalogModels(cleanId, replacementEntries);

        var merged = new List<AgentConfirmedCatalogModel>();
        if (cleanScopeAcc is not null)
        {
            foreach (AgentConfirmedCatalogModel kept in existing.ConfirmedModels ?? [])
            {
                if (!string.Equals(kept.AccountId, cleanScopeAcc, StringComparison.OrdinalIgnoreCase))
                    merged.Add(kept);
            }
            foreach (AgentConfirmedCatalogModel item in sanitizedIncoming)
            {
                if (string.Equals(item.AccountId, cleanScopeAcc, StringComparison.OrdinalIgnoreCase))
                    merged.Add(item);
            }
        }
        else
        {
            merged.AddRange(sanitizedIncoming);
        }

        AgentConfirmedCatalogModel[] finalEntries = SanitizeConfirmedCatalogModels(cleanId, [.. merged]);
        string nowText = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        _database.Transaction(() =>
        {
            _database.Execute(
                "UPDATE agent_channel SET confirmed_models_json=?, updated_at=? WHERE id=?",
                JsonSerializer.Serialize(finalEntries, Json),
                nowText,
                cleanId);
        });
        return GetUnlocked(cleanId)!;
    });

    public StoredAgentChannel SetEnabled(string id, bool enabled) => InLock(() =>
    {
        string cleanId = NormalizeChannelId(id);
        StoredAgentChannel existing = GetUnlocked(cleanId)
            ?? throw new ProjectException("agent_channel_missing", $"Channel '{cleanId}' does not exist in registry.");
        if (!existing.Added)
            throw new ProjectException("agent_channel_not_added", $"Channel '{cleanId}' has not been added yet.");

        string nowText = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        _database.Transaction(() =>
        {
            int nextDefault = enabled && existing.IsDefault ? 1 : 0;
            _database.Execute(
                "UPDATE agent_channel SET enabled=?, is_default=?, updated_at=? WHERE id=?",
                enabled ? 1 : 0,
                nextDefault,
                nowText,
                cleanId);
        });
        return GetUnlocked(cleanId)!;
    });

    public StoredAgentChannel[] SetDefault(string id, string? defaultModelId = null) => InLock(() =>
    {
        string cleanId = NormalizeChannelId(id);
        StoredAgentChannel existing = GetUnlocked(cleanId)
            ?? throw new ProjectException("agent_channel_missing", $"Channel '{cleanId}' does not exist in registry.");
        if (!existing.Added || !existing.Enabled)
            throw new ProjectException("agent_channel_disabled", $"Channel '{cleanId}' must be added and enabled before setting as default.");

        string? cleanModel = NormalizeOptionalField(defaultModelId, 200, "Default model ID");
        string nowText = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        _database.Transaction(() =>
        {
            _database.Execute("UPDATE agent_channel SET is_default=0");
            if (cleanModel is not null)
            {
                _database.Execute(
                    "UPDATE agent_channel SET is_default=1, default_model_id=?, updated_at=? WHERE id=?",
                    cleanModel,
                    nowText,
                    cleanId);
            }
            else
            {
                _database.Execute(
                    "UPDATE agent_channel SET is_default=1, updated_at=? WHERE id=?",
                    nowText,
                    cleanId);
            }
        });
        return ListUnlocked();
    });

    public bool Remove(string id) => InLock(() =>
    {
        string cleanId = NormalizeChannelId(id);
        StoredAgentChannel? existing = GetUnlocked(cleanId);
        if (existing is null)
            return false;

        string nowText = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        _database.Transaction(() =>
        {
            // Keep catalog entry with added=0, enabled=0, is_default=0 so built-in channels remain discoverable in the wizard
            // while cleanly disappearing from the active channel list and composer picker.
            _database.Execute(
                "UPDATE agent_channel SET added=0, enabled=0, is_default=0, updated_at=? WHERE id=?",
                nowText,
                cleanId);
        });
        return true;
    });

    public void UpdateProbeCache(
        string id,
        string status,
        string? componentVersion,
        string? executablePath,
        AgentModelInfo[]? models,
        string[]? warnings) => InLock(() =>
    {
        string cleanId = NormalizeChannelId(id);
        StoredAgentChannel? existing = GetUnlocked(cleanId);
        if (existing is null)
            return false;

        string nowText = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        string modelsJson = models is not null
            ? JsonSerializer.Serialize(SanitizeModelsForStorage(models), Json)
            : JsonSerializer.Serialize(SanitizeModelsForStorage(existing.CachedModels), Json);
        string warningsJson = warnings is not null
            ? JsonSerializer.Serialize(SanitizeWarningsForStorage(warnings), Json)
            : JsonSerializer.Serialize(SanitizeWarningsForStorage(existing.CachedWarnings), Json);

        _database.Transaction(() =>
        {
            _database.Execute(
                """
                UPDATE agent_channel
                SET status=?, component_version=?, executable_path=?, models_json=?, warnings_json=?, updated_at=?
                WHERE id=?
                """,
                string.IsNullOrWhiteSpace(status) ? existing.Status : status.Trim(),
                NormalizeOptionalField(componentVersion, 160, "Component version") ?? existing.ComponentVersion,
                NormalizeOptionalField(executablePath, 512, "Executable path") ?? existing.ExecutablePath,
                modelsJson,
                warningsJson,
                nowText,
                cleanId);
        });
        return true;
    });

    private void InitializeOrMigrate()
    {
        long appId = _database.Query("PRAGMA application_id", r => r.Integer(0)).Single();
        long userVersion = _database.Query("PRAGMA user_version", r => r.Integer(0)).Single();
        if (appId == 0 && userVersion == 0)
        {
            _database.EnableDurableWal();
            _database.Transaction(() =>
            {
                _database.Execute($"PRAGMA application_id={ApplicationId}; PRAGMA user_version={SchemaVersion}");
                CreateSchema();
                SeedInitialChannels();
            });
            return;
        }

        if (appId != ApplicationId || userVersion > SchemaVersion)
            throw new ProjectException("unsupported_schema", "The agent channel registry schema version is unsupported.");

        _database.EnableDurableWal();
        _database.Transaction(() =>
        {
            CreateSchema();
            EnsureColumnExists("agent_channel", "confirmed_models_json", "TEXT NOT NULL DEFAULT '[]'");
            EnsureColumnExists("agent_channel", "manual_model_id", "TEXT");
            EnsureBuiltInCatalogRows();
            if (userVersion < 2)
                MigrateV1ToV2ScrubCachedPii();
            if (userVersion < 4)
                MigrateV3ToV4InvalidateUnboundConfirmedModels();
            if (userVersion < SchemaVersion)
                _database.Execute($"PRAGMA user_version={SchemaVersion}");
        });
    }

    private void MigrateV3ToV4InvalidateUnboundConfirmedModels()
    {
        // Legacy v3 stored plain string[] slugs/composite IDs without strict (channelId, accountId, modelSlug) bindings.
        // Invalidate any entry that is not a valid structured triple and record an honest warning requiring re-confirmation.
        var rows = _database.Query(
            "SELECT id, confirmed_models_json, warnings_json FROM agent_channel",
            r => (Id: r.Text(0), ConfirmedJson: r.Text(1), WarningsJson: r.Text(2))).ToArray();

        foreach ((string id, string confirmedJson, string warningsJson) in rows)
        {
            if (string.IsNullOrWhiteSpace(confirmedJson) || confirmedJson.Trim() == "[]")
                continue;

            AgentConfirmedCatalogModel[] parsed = ParseConfirmedCatalogModels(id, confirmedJson, out bool droppedLegacy);
            if (!droppedLegacy)
                continue;

            var warnings = new List<string>(DeserializeOrEmpty<string[]>(warningsJson) ?? []);
            const string note = "旧版目录模型确认记录未绑定具体账号，升级后已作废；如需冷启动，请在设置页按账号重新确认。";
            if (!warnings.Contains(note, StringComparer.Ordinal))
                warnings.Insert(0, note);

            _database.Execute(
                "UPDATE agent_channel SET confirmed_models_json=?, warnings_json=? WHERE id=?",
                JsonSerializer.Serialize(parsed, Json),
                JsonSerializer.Serialize(SanitizeWarningsForStorage([.. warnings]), Json),
                id);
        }
    }

    private void EnsureColumnExists(string table, string column, string definition)
    {
        bool exists = _database.Query($"PRAGMA table_info({table})", r => r.Text(1))
            .Any(name => string.Equals(name, column, StringComparison.OrdinalIgnoreCase));
        if (!exists)
            _database.Execute($"ALTER TABLE {table} ADD COLUMN {column} {definition}");
    }

    private static AgentConfirmedCatalogModel[] ParseConfirmedCatalogModels(string channelId, string json, out bool droppedInvalid)
    {
        droppedInvalid = false;
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                droppedInvalid = true;
                return [];
            }

            var rawList = new List<AgentConfirmedCatalogModel>();
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    // Legacy v3 plain string entry (unbound bare slug) -> invalidate!
                    droppedInvalid = true;
                    continue;
                }
                string? c = item.TryGetProperty("channelId", out JsonElement cp) && cp.ValueKind == JsonValueKind.String ? cp.GetString() : null;
                string? a = item.TryGetProperty("accountId", out JsonElement ap) && ap.ValueKind == JsonValueKind.String ? ap.GetString() : null;
                string? m = item.TryGetProperty("modelSlug", out JsonElement mp) && mp.ValueKind == JsonValueKind.String ? mp.GetString() : null;
                if (string.IsNullOrWhiteSpace(c) || string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(m))
                {
                    droppedInvalid = true;
                    continue;
                }
                rawList.Add(new AgentConfirmedCatalogModel(c, a, m));
            }
            AgentConfirmedCatalogModel[] clean = SanitizeConfirmedCatalogModels(channelId, [.. rawList]);
            if (clean.Length != rawList.Count)
                droppedInvalid = true;
            return clean;
        }
        catch (JsonException)
        {
            droppedInvalid = true;
            return [];
        }
    }

    private static AgentConfirmedCatalogModel[] SanitizeConfirmedCatalogModels(string expectedChannelId, AgentConfirmedCatalogModel[] entries)
    {
        if (entries.Length == 0) return [];
        string cleanChannel = NormalizeChannelId(expectedChannelId);
        var list = new List<AgentConfirmedCatalogModel>(entries.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AgentConfirmedCatalogModel raw in entries)
        {
            if (raw is null) continue;
            string ch = (raw.ChannelId ?? string.Empty).Trim().ToLowerInvariant();
            string acc = (raw.AccountId ?? string.Empty).Trim();
            string slug = (raw.ModelSlug ?? string.Empty).Trim();
            if (!string.Equals(ch, cleanChannel, StringComparison.Ordinal))
                continue;
            if (acc.Length is 0 or > 128 || !acc.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                continue;
            if (slug.Length is 0 or > 160 || slug.Contains("::", StringComparison.Ordinal) || slug.Contains('@') ||
                slug.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
                continue;

            string key = $"{ch}|{acc}|{slug}";
            if (seen.Add(key))
                list.Add(new AgentConfirmedCatalogModel(ch, acc, slug));
            if (list.Count >= 64) break;
        }
        return [.. list];
    }

    private void MigrateV1ToV2ScrubCachedPii()
    {
        // Scrub any account display names or email-like identifiers that v1 may have cached into models_json / warnings_json.
        foreach (StoredAgentChannel row in ListUnlocked())
        {
            AgentModelInfo[] cleanedModels = row.Id is "t3-code" or "antigravity"
                ? []
                : SanitizeModelsForStorage(row.CachedModels);
            string[] cleanedWarnings = SanitizeWarningsForStorage(row.CachedWarnings);
            _database.Execute(
                "UPDATE agent_channel SET models_json=?, warnings_json=? WHERE id=?",
                JsonSerializer.Serialize(cleanedModels, Json),
                JsonSerializer.Serialize(cleanedWarnings, Json),
                row.Id);
        }
    }

    private static AgentModelInfo[] SanitizeModelsForStorage(AgentModelInfo[] models)
    {
        if (models.Length == 0) return [];
        var list = new List<AgentModelInfo>(models.Length);
        foreach (AgentModelInfo m in models)
        {
            list.Add(m with
            {
                DisplayName = ScrubEmails(m.DisplayName),
                ProviderLabel = m.ProviderLabel is null ? null : ScrubEmails(m.ProviderLabel),
                Description = m.Description is null ? null : ScrubEmails(m.Description),
            });
        }
        return [.. list];
    }

    private static string[] SanitizeWarningsForStorage(string[] warnings)
    {
        if (warnings.Length == 0) return [];
        return warnings.Select(ScrubEmails).ToArray();
    }

    private static string ScrubEmails(string text) =>
        string.IsNullOrEmpty(text) ? text : EmailPattern().Replace(text, "[redacted-email]");

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b")]
    private static partial Regex EmailPattern();

    public bool GetMcpEnabled() => InLock(() =>
    {
        string? raw = _database.Query(
            "SELECT value FROM registry_setting WHERE key='mcp_enabled'",
            r => r.Text(0)).SingleOrDefault();
        return raw is null || raw == "1" || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
    });

    public bool SetMcpEnabled(bool enabled) => InLock(() =>
    {
        string nowText = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        _database.Transaction(() =>
        {
            _database.Execute(
                """
                INSERT INTO registry_setting(key, value, updated_at) VALUES('mcp_enabled', ?, ?)
                ON CONFLICT(key) DO UPDATE SET value=excluded.value, updated_at=excluded.updated_at
                """,
                enabled ? "1" : "0",
                nowText);
        });
        return enabled;
    });

    public string? GetSetting(string key) => InLock(() =>
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;
        return _database.Query(
            "SELECT value FROM registry_setting WHERE key=?",
            r => r.Text(0),
            key.Trim()).SingleOrDefault();
    });

    public void SetSetting(string key, string? value) => InLock(() =>
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ProjectException("invalid_setting", "Setting key cannot be empty.");
        string cleanKey = key.Trim();
        _database.Transaction(() =>
        {
            if (value is null)
            {
                _database.Execute("DELETE FROM registry_setting WHERE key=?", cleanKey);
            }
            else
            {
                string nowText = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                _database.Execute(
                    """
                    INSERT INTO registry_setting(key, value, updated_at) VALUES(?, ?, ?)
                    ON CONFLICT(key) DO UPDATE SET value=excluded.value, updated_at=excluded.updated_at
                    """,
                    cleanKey,
                    value,
                    nowText);
            }
        });
        return true;
    });

    private void CreateSchema()
    {
        _database.Execute("""
            CREATE TABLE IF NOT EXISTS registry_setting(
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL,
                updated_at TEXT NOT NULL
            ) STRICT;
            CREATE TABLE IF NOT EXISTS agent_channel(
                id TEXT PRIMARY KEY,
                kind TEXT NOT NULL,
                display_name TEXT NOT NULL,
                added INTEGER NOT NULL CHECK(added IN (0, 1)),
                enabled INTEGER NOT NULL CHECK(enabled IN (0, 1)),
                is_default INTEGER NOT NULL CHECK(is_default IN (0, 1)),
                account_id TEXT,
                default_model_id TEXT,
                status TEXT NOT NULL,
                component_version TEXT,
                executable_path TEXT,
                models_json TEXT NOT NULL,
                warnings_json TEXT NOT NULL,
                sort_order INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL,
                confirmed_models_json TEXT NOT NULL DEFAULT '[]',
                manual_model_id TEXT
            ) STRICT;
            """);
    }

    private void SeedInitialChannels()
    {
        string now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        // Migrate legacy built-in channels cleanly so existing Codex / opencode / Claude sessions never lose metadata:
        // - codex ("ChatGPT / Codex"): migrated as added + enabled + default so existing Codex users keep working seamlessly.
        // - opencode & claude: preserved in registry as added (enabled=0), honestly annotated as pending login / unsubscribed.
        // - t3-code, antigravity, dsh: catalog entries ready for Settings wizard addition (added=0 until user adds them).
        InsertIfMissing("t3-code", AgentProviderKind.T3CodeCli, "T3 Code", added: false, enabled: false, isDefault: false, accountId: null, defaultModelId: null, status: "not_added", sortOrder: 10, now);
        InsertIfMissing("antigravity", AgentProviderKind.AntigravityViaT3, "Antigravity", added: false, enabled: false, isDefault: false, accountId: "antigravity", defaultModelId: null, status: "not_added", sortOrder: 20, now);
        InsertIfMissing("dsh", AgentProviderKind.DshHeadless, "DSH (DeepSeek Harness)", added: false, enabled: false, isDefault: false, accountId: null, defaultModelId: "group/glm-5.3-flash", status: "not_added", sortOrder: 30, now);
        InsertIfMissing("codex", AgentProviderKind.CodexAppServer, "ChatGPT / Codex", added: true, enabled: true, isDefault: true, accountId: null, defaultModelId: null, status: "unknown", sortOrder: 40, now);
        InsertIfMissing("opencode", AgentProviderKind.OpenCodeAcp, "OpenCode", added: true, enabled: false, isDefault: false, accountId: null, defaultModelId: null, status: "auth_unknown", sortOrder: 50, now);
        InsertIfMissing("claude", AgentProviderKind.ClaudeCodeCli, "Claude Code", added: true, enabled: false, isDefault: false, accountId: null, defaultModelId: null, status: "not_implemented", sortOrder: 60, now);
    }

    private void EnsureBuiltInCatalogRows()
    {
        string now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        InsertIfMissing("t3-code", AgentProviderKind.T3CodeCli, "T3 Code", added: false, enabled: false, isDefault: false, accountId: null, defaultModelId: null, status: "not_added", sortOrder: 10, now);
        InsertIfMissing("antigravity", AgentProviderKind.AntigravityViaT3, "Antigravity", added: false, enabled: false, isDefault: false, accountId: "antigravity", defaultModelId: null, status: "not_added", sortOrder: 20, now);
        InsertIfMissing("dsh", AgentProviderKind.DshHeadless, "DSH (DeepSeek Harness)", added: false, enabled: false, isDefault: false, accountId: null, defaultModelId: "group/glm-5.3-flash", status: "not_added", sortOrder: 30, now);
        InsertIfMissing("codex", AgentProviderKind.CodexAppServer, "ChatGPT / Codex", added: true, enabled: true, isDefault: false, accountId: null, defaultModelId: null, status: "unknown", sortOrder: 40, now);
        InsertIfMissing("opencode", AgentProviderKind.OpenCodeAcp, "OpenCode", added: true, enabled: false, isDefault: false, accountId: null, defaultModelId: null, status: "auth_unknown", sortOrder: 50, now);
        InsertIfMissing("claude", AgentProviderKind.ClaudeCodeCli, "Claude Code", added: true, enabled: false, isDefault: false, accountId: null, defaultModelId: null, status: "not_implemented", sortOrder: 60, now);
    }

    private void InsertIfMissing(
        string id,
        AgentProviderKind kind,
        string displayName,
        bool added,
        bool enabled,
        bool isDefault,
        string? accountId,
        string? defaultModelId,
        string status,
        int sortOrder,
        string now)
    {
        _database.Execute(
            """
            INSERT OR IGNORE INTO agent_channel(
                id, kind, display_name, added, enabled, is_default, account_id, default_model_id,
                status, component_version, executable_path, models_json, warnings_json, sort_order, updated_at
            ) VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?, NULL, NULL, '[]', '[]', ?, ?)
            """,
            id,
            kind.ToString(),
            displayName,
            added ? 1 : 0,
            enabled ? 1 : 0,
            isDefault ? 1 : 0,
            accountId,
            defaultModelId,
            status,
            sortOrder,
            now);
    }

    private StoredAgentChannel[] ListUnlocked() =>
        _database.Query(
            """
            SELECT id, kind, display_name, added, enabled, is_default, account_id, default_model_id,
                   status, component_version, executable_path, models_json, warnings_json, sort_order, updated_at, confirmed_models_json, manual_model_id
            FROM agent_channel
            ORDER BY sort_order ASC, id ASC
            """,
            ReadRow).ToArray();

    private StoredAgentChannel? GetUnlocked(string cleanId) =>
        _database.Query(
            """
            SELECT id, kind, display_name, added, enabled, is_default, account_id, default_model_id,
                   status, component_version, executable_path, models_json, warnings_json, sort_order, updated_at, confirmed_models_json, manual_model_id
            FROM agent_channel
            WHERE id=?
            """,
            ReadRow,
            cleanId).SingleOrDefault();

    private static StoredAgentChannel ReadRow(SqliteDatabase.Statement row)
    {
        string id = row.Text(0);
        AgentProviderKind kind = Enum.TryParse(row.Text(1), ignoreCase: true, out AgentProviderKind parsedKind)
            ? parsedKind
            : AgentProviderKind.OpenCodeAcp;
        string displayName = row.Text(2);
        bool added = row.Integer(3) != 0;
        bool enabled = row.Integer(4) != 0;
        bool isDefault = row.Integer(5) != 0;
        string? accountId = row.TextOrNull(6);
        string? defaultModelId = row.TextOrNull(7);
        string status = row.Text(8);
        string? componentVersion = row.TextOrNull(9);
        string? executablePath = row.TextOrNull(10);
        AgentModelInfo[] models = DeserializeOrEmpty<AgentModelInfo[]>(row.Text(11)) ?? [];
        string[] warnings = DeserializeOrEmpty<string[]>(row.Text(12)) ?? [];
        int sortOrder = (int)row.Integer(13);
        DateTimeOffset updatedAt = DateTimeOffset.TryParse(
            row.Text(14), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset ts)
            ? ts
            : DateTimeOffset.UtcNow;
        AgentConfirmedCatalogModel[] confirmedModels = ParseConfirmedCatalogModels(id, row.Text(15), out _);
        string? manualModelId = row.TextOrNull(16);

        return new StoredAgentChannel(
            id, kind, displayName, added, enabled, isDefault, accountId, defaultModelId,
            status, componentVersion, executablePath, models, warnings, sortOrder, updatedAt, confirmedModels, manualModelId);
    }

    private static T? DeserializeOrEmpty<T>(string json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(json, Json); }
        catch (JsonException) { return null; }
    }

    private static string NormalizeChannelId(string id)
    {
        string clean = (id ?? string.Empty).Trim().ToLowerInvariant();
        if (clean.Length is 0 or > 64 || !clean.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ProjectException("invalid_agent_channel", "Channel ID must contain only ASCII letters, digits, '-' or '_'.");
        return clean;
    }

    private static string NormalizeDisplayName(string name)
    {
        string clean = (name ?? string.Empty).Trim();
        if (clean.Length is 0 or > 120 || clean.Any(char.IsControl))
            throw new ProjectException("invalid_agent_channel", "Channel display name must be 1 to 120 characters without control characters.");
        return clean;
    }

    private static string? NormalizeOptionalField(string? value, int maxLen, string label)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        string clean = value.Trim();
        if (clean.Length > maxLen || clean.Any(char.IsControl))
            throw new ProjectException("invalid_agent_channel", $"{label} is invalid or exceeds {maxLen} characters.");
        return clean;
    }

    private static int DefaultSortOrder(string id) => id switch
    {
        "t3-code" => 10,
        "antigravity" => 20,
        "dsh" => 30,
        "codex" => 40,
        "opencode" => 50,
        "claude" => 60,
        _ => 100,
    };

    private T InLock<T>(Func<T> action)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return action();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _database.Dispose();
        }
    }
}
