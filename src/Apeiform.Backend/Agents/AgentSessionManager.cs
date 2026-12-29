using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Apeiform.Contracts;
using Apeiform.Storage;

namespace Apeiform.Backend.Agents;

public sealed class AgentSessionManager : IAsyncDisposable
{
    private const int EventBufferLimit = 512;
    private const int ProjectBusyMaxRetries = 3;
    private static readonly TimeSpan ProjectBusyRetryDelay = TimeSpan.FromMilliseconds(200);

    private readonly Dictionary<string, IAgentAdapter> _adapters;
    private readonly ConcurrentDictionary<Guid, ActiveSessionState> _sessions = new();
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

    public Task<AgentSession[]> ListSessionsAsync(string manifestPath, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return WithProjectAsync(RequireText(manifestPath), project => project.ListAgentSessions(), ct);
    }

    public Task<AgentSession> CreateSessionAsync(AgentCreateSessionRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        IAgentAdapter adapter = RequireAdapter(request.ChannelId);
        if (!adapter.IsImplemented)
        {
            throw new BackendException(
                "agent-not-implemented",
                $"{adapter.DisplayName} 适配器尚未实现（v0.6.1 仅支持 opencode acp 创建与运行会话）。");
        }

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

        return WithProjectAsync(
            RequireText(request.ManifestPath),
            project => project.CreateAgentSession(
                title,
                request.CanvasId,
                adapter.ProviderId,
                channelKind,
                adapter.DisplayName,
                request.ModelId ?? string.Empty,
                request.PermissionMode),
            ct);
    }

    public Task<AgentSessionHistory> GetSessionHistoryAsync(AgentSessionHistoryRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return WithProjectAsync(RequireText(request.ManifestPath), project => project.GetAgentSessionHistory(request.SessionId), ct);
    }

    public async Task<bool> DeleteSessionAsync(AgentDeleteSessionRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_sessions.TryRemove(request.SessionId, out ActiveSessionState? active))
            await active.DisposeAsync().ConfigureAwait(false);

        return await WithProjectAsync(RequireText(request.ManifestPath), project => project.DeleteAgentSession(request.SessionId), ct)
            .ConfigureAwait(false);
    }

    public async Task<AgentSendPromptResult> SendPromptAsync(
        AgentSendPromptRequest request,
        Action<string, string>? onProjectEvent = null,
        CancellationToken lifetimeToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string manifestPath = RequireText(request.ManifestPath);
        string prompt = RequireText(request.Prompt);
        if (request.SessionId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid agent session ID is required.");

        AgentSession session = await WithProjectAsync(
            manifestPath,
            project => project.GetAgentSession(request.SessionId)
                ?? throw new ProjectException("agent_session_missing", "The selected agent session does not exist."),
            lifetimeToken).ConfigureAwait(false);

        IAgentAdapter adapter = RequireAdapter(session.ChannelId);
        if (!adapter.IsImplemented)
        {
            throw new BackendException(
                "agent-not-implemented",
                $"{adapter.DisplayName} 适配器尚未实现（v0.6.1 仅支持 opencode acp 会话执行）。");
        }

        string projectRoot = Path.GetDirectoryName(Path.GetFullPath(manifestPath))
            ?? throw new BackendException("invalid-payload", "Could not resolve project root directory.");

        ActiveSessionState state = _sessions.GetOrAdd(session.SessionId, _ => new ActiveSessionState(session.SessionId));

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
                        attachedContextJson: request.AttachedContextJson);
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
                turnId,
                userMessage.MessageId,
                assistantMessage.MessageId,
                effectiveModel,
                prompt,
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
        if (!_sessions.TryGetValue(request.SessionId, out ActiveSessionState? state))
            return false;
        return await state.CancelActiveTurnAsync(request.TurnId, ct).ConfigureAwait(false);
    }

    public AgentEventBatch PollEvents(AgentPollEventsRequest request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessions.TryGetValue(request.SessionId, out ActiveSessionState? state))
            return new AgentEventBatch(request.SessionId, 0, Active: false, []);
        return state.ReadEvents(request.AfterSequence);
    }

    public bool RespondPermission(AgentPermissionDecisionRequest request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.SessionId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid agent session ID is required.");
        if (string.IsNullOrWhiteSpace(request.RequestId))
            throw new BackendException("invalid-payload", "A permission request ID is required.");
        if (string.IsNullOrWhiteSpace(request.ArgumentsSha256))
            throw new BackendException("invalid-payload", "Permission payload hash (ArgumentsSha256) is required.");

        if (!_sessions.TryGetValue(request.SessionId, out ActiveSessionState? state))
        {
            if (_sessions.Values.Any(s => s.HasPendingPermission(request.RequestId)))
                throw new BackendException("permission-session-mismatch", "权限请求不属于指定会话，已拒绝。");
            return false;
        }

        if (!state.HasPendingPermission(request.RequestId))
        {
            if (_sessions.Values.Any(s => s.SessionId != request.SessionId && s.HasPendingPermission(request.RequestId)))
                throw new BackendException("permission-session-mismatch", "权限请求不属于指定会话，已拒绝。");
            return false;
        }

        return state.ResolvePermission(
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
            using (turnCts)
            {
                if (state.Runtime is null || !state.Runtime.IsRunning)
                {
                    await state.ResetRuntimeAsync().ConfigureAwait(false);
                    IAgentRuntimeSession runtime = await adapter.OpenSessionAsync(
                        projectRoot,
                        modelId,
                        state.HandleStreamEventAsync,
                        state.HandlePermissionRequestAsync,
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
            state.RecordAndCollectEvent(new AgentStreamEvent(
                0, sessionId, turnId, AgentEventKind.Status, DateTimeOffset.UtcNow, DeltaText: "cancelled"));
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
                    ErrorCode: ex.Code, ErrorMessage: ex.Message));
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
                    ErrorCode: errorCode, ErrorMessage: errorMessage));
            }
        }
        finally
        {
            state.EndTurn(turnId);
            state.ReleaseTurnSlot();
        }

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
                ErrorCode: "agent-persist-failed", ErrorMessage: persistError));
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

    private sealed record PendingPermission(
        Guid SessionId,
        string ArgumentsSha256,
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

    private sealed class ActiveSessionState(Guid sessionId) : IAsyncDisposable
    {
        private readonly object _sync = new();
        private readonly Queue<AgentStreamEvent> _events = new(EventBufferLimit);
        private readonly ConcurrentDictionary<string, PendingPermission> _pendingPermissions = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _turnLock = new(1, 1);
        private long _sequence;
        private Guid? _activeTurnId;
        private CancellationTokenSource? _activeTurnCts;
        private TurnCollector? _activeCollector;
        private volatile bool _disposed;

        internal Guid SessionId => sessionId;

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
                _activeTurnCts = cts;
                _activeCollector = collector;
            }
        }

        internal void EndTurn(Guid turnId)
        {
            lock (_sync)
            {
                if (_activeTurnId == turnId)
                {
                    _activeTurnId = null;
                    _activeTurnCts = null;
                    _activeCollector = null;
                }
            }
            DenyAllPendingPermissions();
        }

        internal Task HandleStreamEventAsync(AgentStreamEvent raw)
        {
            RecordAndCollectEvent(raw);
            return Task.CompletedTask;
        }

        internal AgentStreamEvent RecordAndCollectEvent(AgentStreamEvent raw)
        {
            TurnCollector? collector;
            AgentStreamEvent stamped;
            lock (_sync)
            {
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

        internal bool HasPendingPermission(string requestId) => _pendingPermissions.ContainsKey(requestId);

        internal async Task<AcpPermissionReply> HandlePermissionRequestAsync(AgentPermissionRequestInfo info, CancellationToken ct)
        {
            Guid ownerSessionId = info.SessionId != Guid.Empty ? info.SessionId : sessionId;
            var tcs = new TaskCompletionSource<AcpPermissionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = new PendingPermission(ownerSessionId, info.ArgumentsSha256, tcs);
            _pendingPermissions[info.RequestId] = pending;
            try
            {
                using CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetResult(new AcpPermissionReply(AgentPermissionDecision.Deny)));
                return await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                _pendingPermissions.TryRemove(info.RequestId, out _);
            }
        }

        internal bool ResolvePermission(Guid callerSessionId, string requestId, AgentPermissionDecision decision, string providedSha256, string? optionId)
        {
            if (!_pendingPermissions.TryRemove(requestId, out PendingPermission? pending))
                return false;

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

            return pending.Tcs.TrySetResult(new AcpPermissionReply(decision, providedSha256, optionId));
        }

        internal async Task<bool> CancelActiveTurnAsync(Guid? expectedTurnId, CancellationToken ct)
        {
            CancellationTokenSource? cts;
            IAgentRuntimeSession? runtime;
            lock (_sync)
            {
                if (_activeTurnId is null || (expectedTurnId is Guid tid && tid != Guid.Empty && _activeTurnId != tid))
                    return false;
                cts = _activeTurnCts;
                runtime = Runtime;
            }

            DenyAllPendingPermissions();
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

        private void DenyAllPendingPermissions()
        {
            foreach (var pair in _pendingPermissions)
            {
                if (_pendingPermissions.TryRemove(pair.Key, out PendingPermission? pending))
                    pending.Tcs.TrySetResult(new AcpPermissionReply(AgentPermissionDecision.Deny));
            }
        }

        public async ValueTask DisposeAsync()
        {
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
            }

            await CancelActiveTurnAsync(null, CancellationToken.None).ConfigureAwait(false);
            await ResetRuntimeAsync().ConfigureAwait(false);
        }
    }
}
