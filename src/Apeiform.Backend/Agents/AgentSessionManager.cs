using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Apeiform.Contracts;
using Apeiform.Storage;

namespace Apeiform.Backend.Agents;

public sealed class AgentSessionManager : IAsyncDisposable
{
    private const int EventBufferLimit = 512;
    private const int MaxAttachedContextUtf8Bytes = 16 * 1024;
    private const int MaxAttachedContextItems = 12;
    private const int MaxAttachedNodeIdChars = 128;
    private const int MaxAttachedKindChars = 40;
    private const int MaxAttachedTitleChars = 80;
    private const int MaxAttachedSummaryChars = 300;
    private const int ProjectBusyMaxRetries = 3;
    private static readonly TimeSpan ProjectBusyRetryDelay = TimeSpan.FromMilliseconds(200);
    private static readonly JsonSerializerOptions ContextJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly Dictionary<string, IAgentAdapter> _adapters;
    private readonly ConcurrentDictionary<SessionKey, ActiveSessionState> _sessions = new();
    private readonly ConcurrentDictionary<SessionKey, byte> _verifiedSessions = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _projectGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _disposeLock = new();
    private volatile bool _disposed;

    public AgentSessionManager(IEnumerable<IAgentAdapter>? adapters = null)
    {
        IEnumerable<IAgentAdapter> source = adapters ?? [new OpenCodeAdapter(), new CodexAdapter(), new ClaudeCodeAdapter()];
        _adapters = source.ToDictionary(a => a.ProviderId, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<AgentProviderInfo[]> ListProvidersAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Task<AgentProviderInfo>[] probes = _adapters.Values.Select(a => a.DetectAsync(ct)).ToArray();
        return await Task.WhenAll(probes).ConfigureAwait(false);
    }

    public Task<AgentModelListResult> ListModelsAsync(string providerId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        IAgentAdapter adapter = RequireAdapter(providerId);
        return adapter.ListModelsAsync(ct);
    }

    public async Task<AgentSession[]> ListSessionsAsync(string manifestPath, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = NormalizeManifestPath(manifestPath);
        AgentSession[] sessions = await WithProjectAsync(normalized, project => project.ListAgentSessions(), ct).ConfigureAwait(false);
        foreach (AgentSession s in sessions)
            _verifiedSessions[new SessionKey(normalized, s.SessionId)] = 0;
        return sessions;
    }

    public async Task<AgentSession> CreateSessionAsync(AgentCreateSessionRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        IAgentAdapter adapter = RequireAdapter(request.ChannelId);
        if (!adapter.IsImplemented)
        {
            throw new BackendException(
                "agent-not-implemented",
                $"{adapter.DisplayName} 渠道尚未实现，无法创建会话。");
        }

        string permissionMode = AgentPermissionModes.Normalize(request.PermissionMode);
        if (adapter.PermissionModeSupport is { } support && !support.Supports(permissionMode))
        {
            throw new BackendException(
                "agent-mode-unsupported",
                $"{adapter.DisplayName} 不支持 {permissionMode} 权限模式：{support.AskNote ?? "请选择其他模式。"}");
        }

        await ValidateModelIfSupportedAsync(adapter, request.ModelId, ct).ConfigureAwait(false);

        string title = string.IsNullOrWhiteSpace(request.Title)
            ? $"{adapter.DisplayName} 会话"
            : request.Title.Trim();
        string channelKind = adapter.Kind switch
        {
            AgentProviderKind.OpenCodeAcp => "opencode-acp",
            AgentProviderKind.CodexAppServer => "codex-app-server",
            AgentProviderKind.ClaudeCodeCli => "claude-cli",
            _ => adapter.Kind.ToString(),
        };

        string normalized = NormalizeManifestPath(request.ManifestPath);
        AgentSession created = await WithProjectAsync(
            normalized,
            project => project.CreateAgentSession(
                title,
                request.CanvasId,
                adapter.ProviderId,
                channelKind,
                adapter.DisplayName,
                request.ModelId ?? string.Empty,
                permissionMode),
            ct).ConfigureAwait(false);
        _verifiedSessions[new SessionKey(normalized, created.SessionId)] = 0;
        return created;
    }

    /// <summary>Persists a permission-mode (and optional model) change; the next turn re-opens the runtime so the new sandbox policy takes effect.</summary>
    public async Task<AgentSession> UpdateSessionModeAsync(AgentUpdateSessionModeRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.SessionId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid agent session ID is required.");

        string normalized = NormalizeManifestPath(request.ManifestPath);
        string mode = AgentPermissionModes.Normalize(request.PermissionMode);
        var key = new SessionKey(normalized, request.SessionId);

        // Exclusive with SendPromptAsync: refuse while a turn is active, BEFORE touching SQLite.
        // Loop until we hold a non-null reference; a concurrent DeleteSession can remove the entry
        // between TryAdd and TryGetValue, so never dereference a possibly-null state.
        ActiveSessionState state;
        bool createdHere;
        for (int attempt = 0; ; attempt++)
        {
            var candidate = new ActiveSessionState(request.SessionId, normalized);
            if (_sessions.TryGetValue(key, out ActiveSessionState? existing))
            {
                state = existing;
                createdHere = false;
                break;
            }

            if (_sessions.TryAdd(key, candidate))
            {
                state = candidate;
                createdHere = true;
                break;
            }

            if (attempt > 16)
                throw new BackendException("agent-session-busy", "会话状态正在被并发修改，请重试。", retryable: true);
        }

        if (!state.TryAcquireTurnSlot())
        {
            // We do not own the slot: never remove the entry, another thread may be mid-turn on it.
            // An entry we created that nobody verified is cleaned up by the owner when it releases.
            throw new BackendException(
                "agent_turn_busy",
                "该会话有正在进行的回合，无法切换权限模式或模型，请等待完成或先取消。",
                retryable: true);
        }

        try
        {
            AgentSession session = await WithProjectAsync(
                normalized,
                project => project.GetAgentSession(request.SessionId)
                    ?? throw new ProjectException("agent_session_missing", "The selected agent session does not exist."),
                ct).ConfigureAwait(false);

            IAgentAdapter adapter = RequireAdapter(session.ChannelId);
            if (adapter.PermissionModeSupport is { } support && !support.Supports(mode))
            {
                throw new BackendException(
                    "agent-mode-unsupported",
                    $"{adapter.DisplayName} 不支持 {mode} 权限模式：{NoteFor(support, mode)}");
            }

            string modelId = string.IsNullOrWhiteSpace(request.ModelId) ? session.ModelId : request.ModelId.Trim();
            await ValidateModelIfSupportedAsync(adapter, modelId, ct).ConfigureAwait(false);

            AgentSession updated = await WithProjectAsync(
                normalized,
                project => project.UpdateAgentSessionSettings(request.SessionId, modelId, mode),
                ct).ConfigureAwait(false);
            _verifiedSessions[key] = 0;

            // Sandbox policy and model are bound at thread start, so either change must drop the live runtime.
            await state.ResetRuntimeAsync().ConfigureAwait(false);
            return updated;
        }
        finally
        {
            // While we still hold the slot, atomically remove an entry we created that was never verified
            // (session missing / validation failed), so no stray runtime state lingers.
            if (createdHere && !_verifiedSessions.ContainsKey(key))
                ((ICollection<KeyValuePair<SessionKey, ActiveSessionState>>)_sessions).Remove(new KeyValuePair<SessionKey, ActiveSessionState>(key, state));
            state.ReleaseTurnSlot();
        }
    }

    /// <summary>Validates the model against the channel's live list before persisting it (channels that cannot list skip this).</summary>
    private static async Task ValidateModelIfSupportedAsync(IAgentAdapter adapter, string? modelId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return;
        if (adapter is CodexAdapter codex)
            await codex.ValidateModelAsync(modelId, ct).ConfigureAwait(false);
    }

    private static string NoteFor(AgentPermissionModeSupport support, string mode) => mode switch
    {
        AgentPermissionModes.Plan => support.PlanNote ?? "该渠道不支持 Plan 模式。",
        AgentPermissionModes.AutoSafe => support.AutoSafeNote ?? "该渠道不支持 Auto-Safe 模式。",
        _ => support.AskNote ?? "该渠道不支持 Ask 模式。",
    };

    public async Task<AgentSessionHistory> GetSessionHistoryAsync(AgentSessionHistoryRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = NormalizeManifestPath(request.ManifestPath);
        AgentSessionHistory history = await WithProjectAsync(normalized, project => project.GetAgentSessionHistory(request.SessionId), ct).ConfigureAwait(false);
        _verifiedSessions[new SessionKey(normalized, history.Session.SessionId)] = 0;
        return history;
    }

    public async Task<bool> DeleteSessionAsync(AgentDeleteSessionRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = NormalizeManifestPath(request.ManifestPath);
        if (request.SessionId == Guid.Empty)
            return false;

        var key = new SessionKey(normalized, request.SessionId);
        // Verify ownership in the caller's project BEFORE touching runtime or DB.
        bool existsInProject = await VerifySessionInProjectAsync(key, "session-project-mismatch", "无权删除其他项目的会话。", ct).ConfigureAwait(false);
        if (!existsInProject)
            return false;

        // First seal, deny pending permissions, and cancel any active turn BEFORE SQLite deletion,
        // so a project_busy/IO failure never leaves a runaway turn or approvable permission alive.
        if (_sessions.TryGetValue(key, out ActiveSessionState? active))
            await active.SealAndCancelForDeleteAsync(ct).ConfigureAwait(false);

        bool deleted = await WithProjectAsync(normalized, project => project.DeleteAgentSession(request.SessionId), ct)
            .ConfigureAwait(false);
        if (deleted)
        {
            _verifiedSessions.TryRemove(key, out _);
            if (_sessions.TryRemove(key, out ActiveSessionState? removed))
                await removed.DisposeAsync().ConfigureAwait(false);
        }
        return deleted;
    }

    public async Task<AgentSession> RenameSessionAsync(AgentRenameSessionRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.SessionId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid agent session ID is required.");
        string normalized = NormalizeManifestPath(request.ManifestPath);
        string title = RequireText(request.Title);
        AgentSession renamed = await WithProjectAsync(normalized, project => project.RenameAgentSession(request.SessionId, title), ct).ConfigureAwait(false);
        _verifiedSessions[new SessionKey(normalized, renamed.SessionId)] = 0;
        return renamed;
    }

    public async Task<AgentSendPromptResult> SendPromptAsync(
        AgentSendPromptRequest request,
        Action<string, string>? onProjectEvent = null,
        CancellationToken lifetimeToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string manifestPath = NormalizeManifestPath(request.ManifestPath);
        string prompt = RequireText(request.Prompt);
        if (request.SessionId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid agent session ID is required.");
        (string? attachedContextJson, NormalizedContextItem[] contextItems) = NormalizeAndValidateAttachedContext(request.AttachedContextJson);

        AgentSession session = await WithProjectAsync(
            manifestPath,
            project => project.GetAgentSession(request.SessionId)
                ?? throw new ProjectException("agent_session_missing", "The selected agent session does not exist."),
            lifetimeToken).ConfigureAwait(false);
        var key = new SessionKey(manifestPath, session.SessionId);
        _verifiedSessions[key] = 0;

        IAgentAdapter adapter = RequireAdapter(session.ChannelId);
        if (!adapter.IsImplemented)
        {
            throw new BackendException(
                "agent-not-implemented",
                $"{adapter.DisplayName} 渠道尚未实现，无法发送消息。");
        }

        string projectRoot = Path.GetDirectoryName(manifestPath)
            ?? throw new BackendException("invalid-payload", "Could not resolve project root directory.");

        ActiveSessionState state = _sessions.GetOrAdd(key, _ => new ActiveSessionState(session.SessionId, manifestPath));

        // Reject concurrent turns on the same session immediately before persisting any messages.
        if (!state.TryAcquireTurnSlot())
        {
            throw new BackendException(
                "agent_turn_busy",
                "该会话当前已有正在进行的回合，请等待完成或先取消后再发送。",
                retryable: true);
        }

        bool ownsTurnSlot = true;
        CancellationTokenSource? turnCts = null;
        try
        {
            turnCts = CreateTurnCancellation(lifetimeToken);
            Guid turnId = request.TurnId is Guid tid && tid != Guid.Empty ? tid : Guid.NewGuid();
            (AgentMessage userMessage, AgentMessage assistantMessage) = await WithProjectAsync(
                manifestPath,
                project =>
                {
                    AgentMessage user = project.AppendAgentMessage(
                        session.SessionId,
                        turnId,
                        "user",
                        prompt,
                        status: "completed",
                        attachedContextJson: attachedContextJson);
                    AgentMessage assistant = project.AppendAgentMessage(
                        session.SessionId,
                        turnId,
                        "assistant",
                        string.Empty,
                        status: "streaming");
                    return (user, assistant);
                },
                turnCts.Token).ConfigureAwait(false);

            onProjectEvent?.Invoke("agent.updated", manifestPath);

            string effectiveModel = !string.IsNullOrWhiteSpace(request.ModelOverride) ? request.ModelOverride.Trim() : session.ModelId;

            // Transfer ownership of turnSlot and turnCts to RunTurnAsync.
            CancellationTokenSource ownedCts = turnCts;
            turnCts = null;
            ownsTurnSlot = false;

            Task<AgentSendPromptResult> turnTask = RunTurnAsync(
                state,
                adapter,
                manifestPath,
                projectRoot,
                session.SessionId,
                session.ExternalSessionId,
                session.PermissionMode,
                turnId,
                userMessage.MessageId,
                assistantMessage.MessageId,
                effectiveModel,
                BuildEffectivePrompt(prompt, contextItems),
                ownedCts,
                onProjectEvent);

            if (request.WaitForCompletion)
                return await turnTask.ConfigureAwait(false);

            _ = ObserveBackgroundTurnAsync(turnTask);
            return new AgentSendPromptResult(
                session.SessionId,
                turnId,
                userMessage.MessageId,
                assistantMessage.MessageId,
                Status: "streaming",
                ContentMarkdown: string.Empty,
                ThinkingText: null,
                Events: []);
        }
        finally
        {
            turnCts?.Dispose();
            if (ownsTurnSlot)
                state.ReleaseTurnSlot();
        }
    }

    public async Task<bool> CancelTurnAsync(AgentCancelTurnRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = NormalizeManifestPath(request.ManifestPath);
        if (request.SessionId == Guid.Empty)
            return false;
        var key = new SessionKey(normalized, request.SessionId);
        bool existsInProject = await VerifySessionInProjectAsync(key, "session-project-mismatch", "无权取消其他项目的会话回合。", ct).ConfigureAwait(false);
        if (!existsInProject)
            return false;
        if (!_sessions.TryGetValue(key, out ActiveSessionState? state))
            return false;
        return await state.CancelActiveTurnAsync(request.TurnId, ct).ConfigureAwait(false);
    }

    public async Task<AgentEventBatch> PollEventsAsync(AgentPollEventsRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = NormalizeManifestPath(request.ManifestPath);
        if (request.SessionId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid agent session ID is required.");
        var key = new SessionKey(normalized, request.SessionId);
        if (_sessions.TryGetValue(key, out ActiveSessionState? active))
            return active.ReadEvents(request.AfterSequence);

        bool existsInProject = await VerifySessionInProjectAsync(key, "session-project-mismatch", "无权读取其他项目的会话事件。", ct).ConfigureAwait(false);
        if (!existsInProject)
            return new AgentEventBatch(request.SessionId, 0, Active: false, []);

        return _sessions.TryGetValue(key, out ActiveSessionState? state)
            ? state.ReadEvents(request.AfterSequence)
            : new AgentEventBatch(request.SessionId, 0, Active: false, []);
    }

    public bool RespondPermission(AgentPermissionDecisionRequest request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = NormalizeManifestPath(request.ManifestPath);
        if (request.SessionId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid agent session ID is required.");
        if (string.IsNullOrWhiteSpace(request.RequestId))
            throw new BackendException("invalid-payload", "A permission request ID is required.");
        if (string.IsNullOrWhiteSpace(request.ArgumentsSha256))
            throw new BackendException("invalid-payload", "Permission payload hash (ArgumentsSha256) is required.");
        if (!Enum.IsDefined(request.Decision))
            throw new BackendException("invalid-permission-decision", "不支持的权限决策类型，已拒绝。");

        var key = new SessionKey(normalized, request.SessionId);
        if (!_sessions.TryGetValue(key, out ActiveSessionState? state))
        {
            ActiveSessionState? owner = _sessions.Values.FirstOrDefault(s => s.HasPendingPermission(request.RequestId));
            if (owner is not null)
            {
                if (!string.Equals(owner.ManifestPath, normalized, StringComparison.OrdinalIgnoreCase))
                    throw new BackendException("permission-project-mismatch", "权限请求不属于当前项目，已拒绝。");
                throw new BackendException("permission-session-mismatch", "权限请求不属于指定会话，已拒绝。");
            }
            if (HasSessionInOtherProject(key))
                throw new BackendException("permission-project-mismatch", "权限请求不属于当前项目，已拒绝。");
            return false;
        }

        if (!state.HasPendingPermission(request.RequestId))
        {
            ActiveSessionState? owner = _sessions.Values.FirstOrDefault(s => !ReferenceEquals(s, state) && s.HasPendingPermission(request.RequestId));
            if (owner is not null)
            {
                if (!string.Equals(owner.ManifestPath, normalized, StringComparison.OrdinalIgnoreCase))
                    throw new BackendException("permission-project-mismatch", "权限请求不属于当前项目，已拒绝。");
                throw new BackendException("permission-session-mismatch", "权限请求不属于指定会话，已拒绝。");
            }
            return false;
        }

        return state.ResolvePermission(
            normalized,
            request.SessionId,
            request.RequestId,
            request.Decision,
            request.ArgumentsSha256.Trim(),
            request.OptionId);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_disposeLock)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        try
        {
            await _disposeCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        ActiveSessionState[] states = _sessions.Values.ToArray();
        _sessions.Clear();
        foreach (ActiveSessionState state in states)
            await state.DisposeAsync().ConfigureAwait(false);

        lock (_disposeLock)
        {
            _disposeCts.Dispose();
        }
    }

    private CancellationTokenSource CreateTurnCancellation(CancellationToken lifetimeToken)
    {
        lock (_disposeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken, _disposeCts.Token);
        }
    }

    private async Task<T> WithProjectAsync<T>(string manifestPath, Func<ProjectStore, T> action, CancellationToken ct)
    {
        string normalized = Path.GetFullPath(manifestPath);
        SemaphoreSlim gate = _projectGates.GetOrAdd(normalized, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using var project = ProjectStore.Open(normalized);
                    return action(project);
                }
                catch (ProjectException ex) when (ex.Code == "project_busy" && attempt < ProjectBusyMaxRetries)
                {
                    await Task.Delay(ProjectBusyRetryDelay, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<AgentSendPromptResult> RunTurnAsync(
        ActiveSessionState state,
        IAgentAdapter adapter,
        string manifestPath,
        string projectRoot,
        Guid sessionId,
        string? externalSessionId,
        string permissionMode,
        Guid turnId,
        Guid userMessageId,
        Guid assistantMessageId,
        string modelId,
        string prompt,
        CancellationTokenSource turnCts,
        Action<string, string>? onProjectEvent)
    {
        var collector = new TurnCollector(turnId);
        string finalStatus = "completed";
        string? errorCode = null;
        string? errorMessage = null;

        state.BeginTurn(turnId, turnCts, collector);
        try
        {
            try
            {
                using (turnCts)
                {
                    // A live runtime opened with a different model cannot serve this turn (model binds at thread start).
                    IAgentRuntimeSession? existing = state.Runtime;
                    // A channel that reports ModelId == null has no model binding (e.g. opencode ACP); never treat
                    // that as a mismatch or every turn would rebuild the session and drop multi-turn context.
                    bool modelMismatch = existing?.ModelId is not null &&
                        !string.IsNullOrWhiteSpace(modelId) &&
                        !string.Equals(existing.ModelId, modelId, StringComparison.OrdinalIgnoreCase);
                    if (state.Runtime is null || !state.Runtime.IsRunning || modelMismatch)
                    {
                        await state.ResetRuntimeAsync().ConfigureAwait(false);
                        IAgentRuntimeSession runtime = await adapter.OpenSessionAsync(
                            projectRoot,
                            modelId,
                            state.HandleStreamEventAsync,
                            state.HandlePermissionRequestAsync,
                            new AgentSessionOpenOptions(externalSessionId, permissionMode),
                            turnCts.Token).ConfigureAwait(false);

                        // Guard against DisposeAsync racing with handshake: never orphan a newly spawned subprocess.
                        await state.SetRuntimeOrDisposeAsync(runtime, () => _disposed).ConfigureAwait(false);

                        if (!string.IsNullOrWhiteSpace(runtime.ExternalSessionId))
                        {
                            try
                            {
                                await WithProjectAsync(
                                    manifestPath,
                                    project =>
                                    {
                                        project.UpdateAgentSessionExternalId(sessionId, runtime.ExternalSessionId);
                                        return true;
                                    },
                                    turnCts.Token).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                Trace.WriteLine($"Failed to persist external_session_id for session {sessionId}: {ex.GetType().Name} - {ex.Message}");
                            }
                        }
                    }

                    string stopReason = await state.Runtime!.SendPromptAsync(sessionId, turnId, prompt, turnCts.Token)
                        .ConfigureAwait(false);
                    if (string.Equals(stopReason, "cancelled", StringComparison.OrdinalIgnoreCase))
                        finalStatus = "cancelled";
                }
            }
            catch (ObjectDisposedException) when (_disposed || state.IsDisposed)
            {
                finalStatus = "cancelled";
                errorCode = "agent-service-disposed";
                errorMessage = "后台服务已停止，当前 Agent 回合已中止。";
                await state.ResetRuntimeAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (turnCts.IsCancellationRequested)
            {
                finalStatus = "cancelled";
                errorCode = "agent-cancelled";
                errorMessage = "当前 Agent 回合已取消。";
                // Drop the runtime so trailing deltas from the interrupted turn cannot leak into the next one.
                await state.ResetRuntimeAsync().ConfigureAwait(false);
                state.RecordAndCollectEvent(new AgentStreamEvent(
                    0, sessionId, turnId, AgentEventKind.Status, DateTimeOffset.UtcNow, DeltaText: "cancelled"), force: true);
            }
            catch (BackendException ex)
            {
                finalStatus = "error";
                errorCode = ex.Code;
                errorMessage = ex.Message;
                await state.ResetRuntimeAsync().ConfigureAwait(false);
                if (!collector.ErrorEventEmitted)
                {
                    state.RecordAndCollectEvent(new AgentStreamEvent(
                        0, sessionId, turnId, AgentEventKind.Error, DateTimeOffset.UtcNow,
                        ErrorCode: ex.Code, ErrorMessage: ex.Message), force: true);
                }
            }
            catch (Exception ex)
            {
                finalStatus = "error";
                errorCode = "agent-internal-error";
                errorMessage = AgentProcessLauncher.RedactSecrets(ex.Message);
                await state.ResetRuntimeAsync().ConfigureAwait(false);
                if (!collector.ErrorEventEmitted)
                {
                    state.RecordAndCollectEvent(new AgentStreamEvent(
                        0, sessionId, turnId, AgentEventKind.Error, DateTimeOffset.UtcNow,
                        ErrorCode: errorCode, ErrorMessage: errorMessage), force: true);
                }
            }

            // Seal runtime events and deny lingering permissions BEFORE DB writeback,
            // while keeping Active=true until final SQLite persistence finishes (prevents read-before-write race).
            state.SealTurnEvents(turnId);

            (string finalContent, string? finalThinking, _) = collector.Snapshot();

            // Persist final message with bounded project_busy retries; report failures instead of swallowing silently.
            try
            {
                await WithProjectAsync(
                    manifestPath,
                    project =>
                    {
                        project.UpdateAgentMessage(assistantMessageId, finalContent, finalStatus, finalThinking, errorCode, errorMessage);
                        return true;
                    },
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                string persistError = $"回合结果写入项目数据库失败：{AgentProcessLauncher.RedactSecrets(ex.Message)}";
                Trace.WriteLine($"AgentSessionManager writeback failure for session {sessionId}: {ex.GetType().Name} - {ex.Message}");
                state.RecordAndCollectEvent(new AgentStreamEvent(
                    0, sessionId, turnId, AgentEventKind.Error, DateTimeOffset.UtcNow,
                    ErrorCode: "agent-persist-failed", ErrorMessage: persistError), force: true);
                if (finalStatus == "completed")
                {
                    finalStatus = "error";
                    errorCode = "agent-persist-failed";
                    errorMessage = persistError;
                }
                else if (string.IsNullOrWhiteSpace(errorMessage))
                {
                    errorMessage = persistError;
                }
            }

            onProjectEvent?.Invoke("agent.updated", manifestPath);

            (_, _, AgentStreamEvent[] eventSnapshot) = collector.Snapshot();
            return new AgentSendPromptResult(
                sessionId,
                turnId,
                userMessageId,
                assistantMessageId,
                finalStatus,
                finalContent,
                finalThinking,
                eventSnapshot,
                errorCode,
                errorMessage);
        }
        finally
        {
            state.EndTurn(turnId);
            state.ReleaseTurnSlot();
        }
    }

    private static async Task ObserveBackgroundTurnAsync(Task<AgentSendPromptResult> turnTask)
    {
        try
        {
            await turnTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Background agent turn ended with unhandled exception: {ex.GetType().Name}");
        }
    }

    private IAgentAdapter RequireAdapter(string providerId)
    {
        string key = RequireText(providerId).Trim();
        if (_adapters.TryGetValue(key, out IAgentAdapter? adapter))
            return adapter;
        throw new BackendException("unknown-agent-provider", $"Unknown agent provider '{key}'.");
    }

    private static string RequireText(string value) =>
        !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new BackendException("invalid-payload", "A required text parameter is empty.");

    private static string NormalizeManifestPath(string manifestPath)
    {
        string raw = RequireText(manifestPath).Trim();
        try
        {
            return Path.GetFullPath(raw);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new BackendException("invalid-payload", "The project manifest path is invalid.");
        }
    }

    private async Task<bool> VerifySessionInProjectAsync(SessionKey key, string mismatchCode, string mismatchMessage, CancellationToken ct)
    {
        if (_sessions.ContainsKey(key) || _verifiedSessions.ContainsKey(key))
            return true;

        bool foundInCallerProject = await WithProjectAsync(
            key.ManifestPath,
            project => project.GetAgentSession(key.SessionId) is not null,
            ct).ConfigureAwait(false);
        if (foundInCallerProject)
        {
            _verifiedSessions[key] = 0;
            return true;
        }

        if (HasSessionInOtherProject(key))
            throw new BackendException(mismatchCode, mismatchMessage);

        return false;
    }

    private bool HasSessionInOtherProject(SessionKey callerKey)
    {
        foreach (SessionKey k in _sessions.Keys)
        {
            if (k.SessionId == callerKey.SessionId && !string.Equals(k.ManifestPath, callerKey.ManifestPath, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        foreach (SessionKey k in _verifiedSessions.Keys)
        {
            if (k.SessionId == callerKey.SessionId && !string.Equals(k.ManifestPath, callerKey.ManifestPath, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private readonly struct SessionKey(string manifestPath, Guid sessionId) : IEquatable<SessionKey>
    {
        public string ManifestPath { get; } = manifestPath;
        public Guid SessionId { get; } = sessionId;

        public bool Equals(SessionKey other) =>
            SessionId == other.SessionId &&
            string.Equals(ManifestPath, other.ManifestPath, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is SessionKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(ManifestPath), SessionId);
    }

    internal sealed record NormalizedContextItem(string NodeId, string Kind, string Title, string Summary);

    internal static (string? NormalizedJson, NormalizedContextItem[] Items) NormalizeAndValidateAttachedContext(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return (null, []);

        string trimmed = rawJson.Trim();
        if (Encoding.UTF8.GetByteCount(trimmed) > MaxAttachedContextUtf8Bytes)
            throw new BackendException("invalid-payload", "附带画布上下文超出 16 KB（UTF-8）大小限制。");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(trimmed, new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (JsonException)
        {
            throw new BackendException("invalid-payload", "附带画布上下文必须是合法的 JSON 数组。");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new BackendException("invalid-payload", "附带画布上下文必须是 JSON 数组。");

            int count = doc.RootElement.GetArrayLength();
            if (count == 0)
                return (null, []);
            if (count > MaxAttachedContextItems)
                throw new BackendException("invalid-payload", $"单次最多附带 {MaxAttachedContextItems} 个画布节点上下文。");

            var items = new List<NormalizedContextItem>(count);
            foreach (JsonElement elem in doc.RootElement.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object)
                    throw new BackendException("invalid-payload", "附带画布上下文中的每一项必须是对象。");

                string nodeId = ReadOptionalStringField(elem, "nodeId", MaxAttachedNodeIdChars, stripControls: true);
                string rawKind = ReadOptionalStringField(elem, "kind", MaxAttachedKindChars * 2, stripControls: true);
                string cleanKind = TruncateAndClean(
                    AgentProcessLauncher.RedactSecrets(rawKind).Replace('[', ' ').Replace(']', ' '),
                    MaxAttachedKindChars);
                if (string.IsNullOrWhiteSpace(cleanKind))
                    cleanKind = "node";

                string rawTitle = ReadOptionalStringField(elem, "title", MaxAttachedTitleChars * 4, stripControls: false);
                string cleanTitle = TruncateAndClean(AgentProcessLauncher.RedactSecrets(rawTitle), MaxAttachedTitleChars);

                string rawSummary = ReadOptionalStringField(elem, "summary", MaxAttachedSummaryChars * 4, stripControls: false);
                string cleanSummary = TruncateAndClean(AgentProcessLauncher.RedactSecrets(rawSummary), MaxAttachedSummaryChars);

                items.Add(new NormalizedContextItem(nodeId, cleanKind, cleanTitle, cleanSummary));
            }

            string normalizedJson = JsonSerializer.Serialize(items, ContextJsonOptions);
            if (Encoding.UTF8.GetByteCount(normalizedJson) > MaxAttachedContextUtf8Bytes)
                throw new BackendException("invalid-payload", "规范化后的画布上下文超出 16 KB（UTF-8）大小限制。");

            return (normalizedJson, [.. items]);
        }
    }

    private static string ReadOptionalStringField(JsonElement obj, string propName, int hardInputCap, bool stripControls)
    {
        if (!obj.TryGetProperty(propName, out JsonElement val) || val.ValueKind == JsonValueKind.Null)
            return string.Empty;
        if (val.ValueKind != JsonValueKind.String)
            throw new BackendException("invalid-payload", $"附带上下文的字段 '{propName}' 必须是字符串。");
        string s = val.GetString() ?? string.Empty;
        if (s.Length > hardInputCap)
            s = s[..hardInputCap];
        if (stripControls)
            s = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return s;
    }

    private static string TruncateAndClean(string value, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var sb = new StringBuilder(Math.Min(value.Length, maxChars + 4));
        bool prevWs = false;
        foreach (char ch in value)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                if (!prevWs && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevWs = true;
                }
                continue;
            }
            sb.Append(ch);
            prevWs = false;
        }
        string cleaned = sb.ToString().Trim();
        if (cleaned.Length <= maxChars)
            return cleaned;
        return maxChars > 1 ? cleaned[..(maxChars - 1)] + "…" : cleaned[..maxChars];
    }

    private static string BuildEffectivePrompt(string prompt, NormalizedContextItem[] items)
    {
        if (items.Length == 0)
            return prompt;
        var sb = new StringBuilder();
        sb.AppendLine("[Attached Canvas Nodes]");
        for (int i = 0; i < items.Length; i++)
        {
            NormalizedContextItem item = items[i];
            sb.Append(i + 1).Append(". [").Append(item.Kind).Append(']');
            if (!string.IsNullOrWhiteSpace(item.Title))
                sb.Append(' ').Append(item.Title);
            if (!string.IsNullOrWhiteSpace(item.Summary))
                sb.Append(": ").Append(item.Summary);
            sb.AppendLine();
        }
        sb.AppendLine();
        sb.Append(prompt);
        return sb.ToString();
    }

    private sealed record PendingPermission(
        string ManifestPath,
        Guid SessionId,
        string ArgumentsSha256,
        AgentPermissionOption[] Options,
        TaskCompletionSource<AcpPermissionReply> Tcs);

    private sealed class TurnCollector(Guid turnId)
    {
        private readonly object _lock = new();
        private readonly List<AgentStreamEvent> _events = [];
        private readonly StringBuilder _content = new();
        private readonly StringBuilder _thinking = new();
        private bool _errorEmitted;

        internal Guid TurnId { get; } = turnId;

        internal bool ErrorEventEmitted
        {
            get { lock (_lock) return _errorEmitted; }
        }

        internal void Add(AgentStreamEvent evt)
        {
            lock (_lock)
            {
                _events.Add(evt);
                if (evt.Kind == AgentEventKind.TextDelta && !string.IsNullOrEmpty(evt.DeltaText))
                    _content.Append(evt.DeltaText);
                else if (evt.Kind == AgentEventKind.ThinkingDelta && !string.IsNullOrEmpty(evt.DeltaText))
                    _thinking.Append(evt.DeltaText);
                else if (evt.Kind == AgentEventKind.Error)
                    _errorEmitted = true;
            }
        }

        internal (string Content, string? Thinking, AgentStreamEvent[] Events) Snapshot()
        {
            lock (_lock)
            {
                return (_content.ToString(), _thinking.Length > 0 ? _thinking.ToString() : null, [.. _events]);
            }
        }
    }

    private sealed class ActiveSessionState(Guid sessionId, string manifestPath) : IAsyncDisposable
    {
        private readonly object _sync = new();
        private readonly Queue<AgentStreamEvent> _events = new(EventBufferLimit);
        private readonly Dictionary<string, PendingPermission> _pendingPermissions = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _turnLock = new(1, 1);
        private long _sequence;
        private Guid? _activeTurnId;
        private bool _acceptingRuntimeEvents;
        private CancellationTokenSource? _activeTurnCts;
        private TurnCollector? _activeCollector;
        private volatile bool _disposed;

        internal Guid SessionId => sessionId;

        internal string ManifestPath => manifestPath;

        internal bool IsDisposed => _disposed;

        internal IAgentRuntimeSession? Runtime { get; private set; }

        internal bool TryAcquireTurnSlot()
        {
            if (_disposed)
                return false;
            return _turnLock.Wait(0);
        }

        internal void ReleaseTurnSlot()
        {
            try { _turnLock.Release(); }
            catch (ObjectDisposedException) { }
        }

        internal async Task SetRuntimeOrDisposeAsync(IAgentRuntimeSession runtime, Func<bool> isManagerDisposed)
        {
            bool accepted;
            lock (_sync)
            {
                accepted = !_disposed && !isManagerDisposed();
                if (accepted)
                    Runtime = runtime;
            }

            if (!accepted)
            {
                try { await runtime.CloseAsync().ConfigureAwait(false); }
                catch (Exception) { }
                try { await runtime.DisposeAsync().ConfigureAwait(false); }
                catch (Exception) { }
                throw new ObjectDisposedException(nameof(AgentSessionManager));
            }
        }

        internal void BeginTurn(Guid turnId, CancellationTokenSource cts, TurnCollector collector)
        {
            lock (_sync)
            {
                _activeTurnId = turnId;
                _acceptingRuntimeEvents = true;
                _activeTurnCts = cts;
                _activeCollector = collector;
            }
        }

        internal void SealTurnEvents(Guid turnId)
        {
            List<PendingPermission> toDeny;
            lock (_sync)
            {
                if (_activeTurnId == turnId)
                    _acceptingRuntimeEvents = false;
                toDeny = DrainPendingPermissionsLocked();
            }
            DenyPermissions(toDeny);
        }

        internal void EndTurn(Guid turnId)
        {
            List<PendingPermission> toDeny;
            lock (_sync)
            {
                if (_activeTurnId == turnId)
                {
                    _activeTurnId = null;
                    _acceptingRuntimeEvents = false;
                    _activeTurnCts = null;
                    _activeCollector = null;
                }
                toDeny = DrainPendingPermissionsLocked();
            }
            DenyPermissions(toDeny);
        }

        internal Task HandleStreamEventAsync(AgentStreamEvent raw)
        {
            bool isPermissionTimeout = raw.Kind == AgentEventKind.Status &&
                raw.Permission is not null &&
                (string.Equals(raw.StopReason, "timeout", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(raw.DeltaText, "permission_timeout", StringComparison.OrdinalIgnoreCase));
            RecordAndCollectEvent(raw, force: isPermissionTimeout);
            return Task.CompletedTask;
        }

        internal AgentStreamEvent? RecordAndCollectEvent(AgentStreamEvent raw, bool force = false)
        {
            TurnCollector? collector;
            AgentStreamEvent stamped;
            lock (_sync)
            {
                if (!force)
                {
                    if (!_acceptingRuntimeEvents || _activeTurnId is null)
                        return null;
                    if (raw.TurnId != Guid.Empty && raw.TurnId != _activeTurnId.Value)
                        return null;
                }

                long seq = ++_sequence;
                Guid effectiveTurn = raw.TurnId != Guid.Empty ? raw.TurnId : (_activeTurnId ?? Guid.Empty);
                stamped = raw with { Sequence = seq, SessionId = sessionId, TurnId = effectiveTurn };
                if (_events.Count >= EventBufferLimit)
                    _events.Dequeue();
                _events.Enqueue(stamped);
                collector = _activeCollector;
            }
            collector?.Add(stamped);
            return stamped;
        }

        internal AgentEventBatch ReadEvents(long afterSequence)
        {
            lock (_sync)
            {
                AgentStreamEvent[] items = _events.Where(e => e.Sequence > afterSequence).ToArray();
                return new AgentEventBatch(sessionId, _sequence, _activeTurnId is not null, items);
            }
        }

        internal bool HasPendingPermission(string requestId)
        {
            lock (_sync)
                return _pendingPermissions.ContainsKey(requestId);
        }

        internal async Task<AcpPermissionReply> HandlePermissionRequestAsync(AgentPermissionRequestInfo info, CancellationToken ct)
        {
            Guid ownerSessionId = info.SessionId != Guid.Empty ? info.SessionId : sessionId;
            var tcs = new TaskCompletionSource<AcpPermissionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = new PendingPermission(manifestPath, ownerSessionId, info.ArgumentsSha256, info.Options ?? [], tcs);

            // Atomically check active turn & accepting state under _sync before registering,
            // closing the Seal/Cancel registration race completely.
            lock (_sync)
            {
                if (_disposed || !_acceptingRuntimeEvents || _activeTurnId is null)
                    return new AcpPermissionReply(AgentPermissionDecision.Deny);
                _pendingPermissions[info.RequestId] = pending;
            }

            try
            {
                using CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetResult(new AcpPermissionReply(AgentPermissionDecision.Deny)));
                return await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                lock (_sync)
                {
                    if (_pendingPermissions.TryGetValue(info.RequestId, out PendingPermission? current) && ReferenceEquals(current, pending))
                        _pendingPermissions.Remove(info.RequestId);
                }
            }
        }

        internal bool ResolvePermission(string callerManifestPath, Guid callerSessionId, string requestId, AgentPermissionDecision decision, string providedSha256, string? optionId)
        {
            if (!Enum.IsDefined(decision))
                throw new BackendException("invalid-permission-decision", "不支持的权限决策类型，已拒绝。");

            PendingPermission? pending;
            lock (_sync)
            {
                if (!_pendingPermissions.TryGetValue(requestId, out PendingPermission? peek))
                    return false;

                if (!string.Equals(peek.ManifestPath, callerManifestPath, StringComparison.OrdinalIgnoreCase))
                    throw new BackendException("permission-project-mismatch", "权限请求不属于当前项目，已拒绝。");

                _pendingPermissions.Remove(requestId);
                pending = peek;
            }

            if (pending.SessionId != callerSessionId)
            {
                pending.Tcs.TrySetResult(new AcpPermissionReply(AgentPermissionDecision.Deny));
                throw new BackendException("permission-session-mismatch", "权限请求不属于指定会话，已拒绝。");
            }

            if (!string.Equals(pending.ArgumentsSha256, providedSha256, StringComparison.OrdinalIgnoreCase))
            {
                pending.Tcs.TrySetResult(new AcpPermissionReply(AgentPermissionDecision.Deny));
                throw new BackendException("permission-hash-mismatch", "权限参数摘要不匹配，已拒绝本次授权。");
            }

            if (decision is AgentPermissionDecision.AllowOnce or AgentPermissionDecision.AllowForSession)
            {
                string requiredKind = decision == AgentPermissionDecision.AllowForSession ? "allow_always" : "allow_once";
                bool validOption = !string.IsNullOrWhiteSpace(optionId)
                    ? pending.Options.Any(o =>
                        string.Equals(o.OptionId, optionId, StringComparison.Ordinal) &&
                        string.Equals(o.Kind, requiredKind, StringComparison.OrdinalIgnoreCase))
                    : pending.Options.Any(o =>
                        string.Equals(o.Kind, requiredKind, StringComparison.OrdinalIgnoreCase));

                if (!validOption)
                {
                    pending.Tcs.TrySetResult(new AcpPermissionReply(AgentPermissionDecision.Deny));
                    throw new BackendException("permission-option-mismatch", "权限决策与 Agent 提供的选项类型不匹配（禁止权限持续时间升级），已拒绝。");
                }
            }

            return pending.Tcs.TrySetResult(new AcpPermissionReply(decision, providedSha256, optionId));
        }

        internal async Task<bool> CancelActiveTurnAsync(Guid? expectedTurnId, CancellationToken ct)
        {
            CancellationTokenSource? cts;
            IAgentRuntimeSession? runtime;
            List<PendingPermission> toDeny;
            lock (_sync)
            {
                if (_activeTurnId is null || (expectedTurnId is Guid tid && tid != Guid.Empty && _activeTurnId != tid))
                    return false;
                _acceptingRuntimeEvents = false;
                cts = _activeTurnCts;
                runtime = Runtime;
                toDeny = DrainPendingPermissionsLocked();
            }

            DenyPermissions(toDeny);
            if (runtime is not null)
            {
                try { await runtime.CancelTurnAsync(ct).ConfigureAwait(false); }
                catch (Exception) { }
            }
            if (cts is not null)
            {
                try { await cts.CancelAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
            }
            return true;
        }

        internal async Task SealAndCancelForDeleteAsync(CancellationToken ct)
        {
            CancellationTokenSource? cts;
            IAgentRuntimeSession? runtime;
            List<PendingPermission> toDeny;
            lock (_sync)
            {
                _acceptingRuntimeEvents = false;
                cts = _activeTurnCts;
                runtime = Runtime;
                toDeny = DrainPendingPermissionsLocked();
            }

            DenyPermissions(toDeny);
            if (runtime is not null)
            {
                try { await runtime.CancelTurnAsync(ct).ConfigureAwait(false); }
                catch (Exception) { }
            }
            if (cts is not null)
            {
                try { await cts.CancelAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
            }
            await ResetRuntimeAsync().ConfigureAwait(false);
        }

        internal async Task ResetRuntimeAsync()
        {
            IAgentRuntimeSession? runtime;
            lock (_sync)
            {
                runtime = Runtime;
                Runtime = null;
            }

            if (runtime is not null)
            {
                try { await runtime.CloseAsync().ConfigureAwait(false); }
                catch (Exception) { }
                try { await runtime.DisposeAsync().ConfigureAwait(false); }
                catch (Exception) { }
            }
        }

        private List<PendingPermission> DrainPendingPermissionsLocked()
        {
            if (_pendingPermissions.Count == 0)
                return [];
            var drained = new List<PendingPermission>(_pendingPermissions.Values);
            _pendingPermissions.Clear();
            return drained;
        }

        private static void DenyPermissions(List<PendingPermission> items)
        {
            foreach (PendingPermission pending in items)
                pending.Tcs.TrySetResult(new AcpPermissionReply(AgentPermissionDecision.Deny));
        }

        public async ValueTask DisposeAsync()
        {
            List<PendingPermission> toDeny;
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _acceptingRuntimeEvents = false;
                toDeny = DrainPendingPermissionsLocked();
            }

            DenyPermissions(toDeny);
            await CancelActiveTurnAsync(null, CancellationToken.None).ConfigureAwait(false);
            await ResetRuntimeAsync().ConfigureAwait(false);
        }
    }
}
