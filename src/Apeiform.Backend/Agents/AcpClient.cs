using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Apeiform.Contracts;
using Microsoft.Win32.SafeHandles;

namespace Apeiform.Backend.Agents;

public sealed record AcpClientOptions(
    TimeSpan? InitializeTimeout = null,
    TimeSpan? SessionNewTimeout = null,
    TimeSpan? PromptTimeout = null,
    TimeSpan? CancelTimeout = null,
    TimeSpan? CloseTimeout = null,
    TimeSpan? PermissionTimeout = null,
    string ClientName = "Apeiform",
    string? ClientVersion = null)
{
    public static string DefaultClientVersion { get; } = ResolveAssemblyVersion();

    public TimeSpan EffectiveInitializeTimeout => ClampHandshakeTimeout(InitializeTimeout ?? TimeSpan.FromSeconds(12));
    public TimeSpan EffectiveSessionNewTimeout => ClampHandshakeTimeout(SessionNewTimeout ?? TimeSpan.FromSeconds(12));
    public TimeSpan EffectivePromptTimeout => PromptTimeout ?? TimeSpan.FromMinutes(4);
    public TimeSpan EffectiveCancelTimeout => CancelTimeout ?? TimeSpan.FromSeconds(5);
    public TimeSpan EffectiveCloseTimeout => CloseTimeout ?? TimeSpan.FromSeconds(5);
    public TimeSpan EffectivePermissionTimeout => PermissionTimeout ?? TimeSpan.FromMinutes(2);
    public string EffectiveClientVersion => string.IsNullOrWhiteSpace(ClientVersion) ? DefaultClientVersion : ClientVersion.Trim();

    private static TimeSpan ClampHandshakeTimeout(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
            return TimeSpan.FromSeconds(1);
        TimeSpan max = TimeSpan.FromSeconds(15);
        return timeout > max ? max : timeout;
    }

    private static string ResolveAssemblyVersion()
    {
        Assembly asm = typeof(AcpClient).Assembly;
        string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+');
            string cleaned = plus > 0 ? info[..plus] : info;
            if (!string.IsNullOrWhiteSpace(cleaned))
                return cleaned.Trim();
        }
        Version? version = asm.GetName().Version;
        return version is not null ? version.ToString(3) : "0.0.0";
    }
}

public sealed record AcpInitializeResult(
    int ProtocolVersion,
    string? AgentName,
    string? AgentVersion,
    bool SupportsClose,
    bool SupportsResume,
    string[] AuthMethodIds);

public sealed record AcpPermissionReply(
    AgentPermissionDecision Decision,
    string? ArgumentsSha256 = null,
    string? OptionId = null);

public sealed class AcpClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string _executablePath;
    private readonly IReadOnlyList<string> _arguments;
    private readonly string _workingDirectory;
    private readonly IReadOnlyDictionary<string, string>? _environment;
    private readonly AcpClientOptions _options;
    private readonly Func<AgentStreamEvent, Task>? _onEvent;
    private readonly Func<AgentPermissionRequestInfo, CancellationToken, Task<AcpPermissionReply>>? _onPermission;

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly List<string> _stderrTail = new(12);
    private readonly object _stderrLock = new();
    private readonly object _turnLock = new();

    private Process? _process;
    private SafeFileHandle? _job;
    private Task? _stdoutTask;
    private Task? _stderrTask;
    private long _nextRequestId;
    private long _nextEventSeq;
    private Guid _activeSessionId;
    private Guid _activeTurnId;
    private volatile bool _closing;
    private int _exitNotified;

    public AcpClient(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        AcpClientOptions? options = null,
        Func<AgentStreamEvent, Task>? onEvent = null,
        Func<AgentPermissionRequestInfo, CancellationToken, Task<AcpPermissionReply>>? onPermission = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        _executablePath = executablePath;
        _arguments = arguments;
        _workingDirectory = workingDirectory;
        _environment = environment;
        _options = options ?? new AcpClientOptions();
        _onEvent = onEvent;
        _onPermission = onPermission;
    }

    public bool IsRunning => _process is { HasExited: false } && !_closing;

    public AcpInitializeResult? InitializeResult { get; private set; }

    public void Start()
    {
        if (_process is not null)
            return;

        if (!Directory.Exists(_workingDirectory))
            throw new BackendException("invalid-working-directory", "The project working directory for the Agent subprocess does not exist.");

        ProcessStartInfo start = AgentProcessLauncher.CreateStartInfo(_executablePath, _arguments, _workingDirectory);
        if (_environment is not null)
        {
            foreach ((string key, string value) in _environment)
                start.Environment[key] = value;
        }
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new BackendException("acp-start-failed", "Failed to start the ACP subprocess.");
        }
        catch (BackendException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new BackendException("acp-start-failed", $"Failed to start ACP subprocess: {AgentProcessLauncher.RedactSecrets(ex.Message)}");
        }

        _process = process;
        _job = AgentProcessLauncher.TryOwnProcess(process);
        _stdoutTask = Task.Run(() => ReadStdoutLoopAsync(process));
        _stderrTask = Task.Run(() => DrainStderrLoopAsync(process));
    }

    public void BindTurnContext(Guid sessionId, Guid turnId)
    {
        lock (_turnLock)
        {
            _activeSessionId = sessionId;
            _activeTurnId = turnId;
        }
    }

    public async Task<AcpInitializeResult> InitializeAsync(CancellationToken ct = default)
    {
        EnsureStarted();
        var parameters = new
        {
            protocolVersion = 1,
            clientCapabilities = new { },
            clientInfo = new { name = _options.ClientName, version = _options.EffectiveClientVersion }
        };

        JsonElement result;
        try
        {
            result = await SendRequestAsync("initialize", parameters, _options.EffectiveInitializeTimeout, killOnTimeout: true, ct)
                .ConfigureAwait(false);
        }
        catch (BackendException ex) when (ex.Code == "acp-timeout")
        {
            throw new BackendException(
                "agent-handshake-timeout",
                "Agent 未登录或无响应（initialize 握手超时），已终止子进程。请先完成官方 CLI 登录配置后重试。",
                retryable: true);
        }

        int protocolVersion = TryGetInt(result, "protocolVersion") ?? 1;
        string? agentName = null;
        string? agentVersion = null;
        if (result.TryGetProperty("agentInfo", out JsonElement agentInfo) && agentInfo.ValueKind == JsonValueKind.Object)
        {
            agentName = TryGetString(agentInfo, "name");
            agentVersion = TryGetString(agentInfo, "version");
        }

        bool supportsClose = false;
        bool supportsResume = false;
        if (result.TryGetProperty("agentCapabilities", out JsonElement caps) && caps.ValueKind == JsonValueKind.Object &&
            caps.TryGetProperty("sessionCapabilities", out JsonElement sessionCaps) && sessionCaps.ValueKind == JsonValueKind.Object)
        {
            supportsClose = sessionCaps.TryGetProperty("close", out _);
            supportsResume = sessionCaps.TryGetProperty("resume", out _);
        }

        var authMethods = new List<string>();
        if (result.TryGetProperty("authMethods", out JsonElement authArr) && authArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in authArr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && TryGetString(item, "id") is { Length: > 0 } id)
                    authMethods.Add(id);
            }
        }

        var initResult = new AcpInitializeResult(protocolVersion, agentName, agentVersion, supportsClose, supportsResume, [.. authMethods]);
        InitializeResult = initResult;
        return initResult;
    }

    public async Task<string> NewSessionAsync(string? cwd = null, CancellationToken ct = default)
    {
        EnsureStarted();
        string sessionCwd = string.IsNullOrWhiteSpace(cwd) ? _workingDirectory : cwd;
        var parameters = new
        {
            cwd = sessionCwd,
            mcpServers = Array.Empty<object>(),
        };

        JsonElement result;
        try
        {
            result = await SendRequestAsync("session/new", parameters, _options.EffectiveSessionNewTimeout, killOnTimeout: true, ct)
                .ConfigureAwait(false);
        }
        catch (BackendException ex) when (ex.Code == "acp-timeout")
        {
            throw new BackendException(
                "agent-handshake-timeout",
                "Agent 未登录或无响应（session/new 握手超时），已终止子进程。请先运行对应 CLI 登录命令（如 opencode auth login）后重试。",
                retryable: true);
        }

        string? sessionId = TryGetString(result, "sessionId");
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new BackendException("acp-invalid-response", "ACP session/new did not return a valid sessionId.");
        return sessionId;
    }

    public async Task<string> SendPromptAsync(
        Guid apeiformSessionId,
        Guid turnId,
        string externalSessionId,
        string prompt,
        CancellationToken ct = default)
    {
        EnsureStarted();
        ArgumentException.ThrowIfNullOrWhiteSpace(externalSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        BindTurnContext(apeiformSessionId, turnId);

        var parameters = new
        {
            sessionId = externalSessionId,
            prompt = new object[]
            {
                new { type = "text", text = prompt }
            }
        };

        try
        {
            JsonElement result = await SendRequestAsync("session/prompt", parameters, _options.EffectivePromptTimeout, killOnTimeout: false, ct)
                .ConfigureAwait(false);
            string stopReason = TryGetString(result, "stopReason") ?? "end_turn";
            await EmitEventAsync(new AgentStreamEvent(
                Interlocked.Increment(ref _nextEventSeq),
                apeiformSessionId,
                turnId,
                AgentEventKind.Completed,
                DateTimeOffset.UtcNow,
                StopReason: stopReason)).ConfigureAwait(false);
            return stopReason;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await TryCancelBestEffortAsync(externalSessionId).ConfigureAwait(false);
            throw;
        }
        catch (BackendException ex) when (ex.Code == "acp-timeout")
        {
            await TryCancelBestEffortAsync(externalSessionId).ConfigureAwait(false);
            _closing = true;
            KillAndCleanup();
            throw new BackendException("agent-prompt-timeout", "Agent 响应超时，已终止当前回合子进程。", retryable: true);
        }
    }

    public async Task CancelSessionAsync(string externalSessionId, CancellationToken ct = default)
    {
        if (!IsRunning || string.IsNullOrWhiteSpace(externalSessionId))
            return;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_options.EffectiveCancelTimeout);
        await SendNotificationAsync("session/cancel", new { sessionId = externalSessionId }, deadline.Token)
            .ConfigureAwait(false);
    }

    public async Task CloseSessionAsync(string? externalSessionId, CancellationToken ct = default)
    {
        bool supportsClose = InitializeResult?.SupportsClose == true;
        if (supportsClose && _process is { HasExited: false } && !string.IsNullOrWhiteSpace(externalSessionId))
        {
            try
            {
                await SendRequestAsync(
                    "session/close",
                    new { sessionId = externalSessionId },
                    _options.EffectiveCloseTimeout,
                    killOnTimeout: false,
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is BackendException or OperationCanceledException or IOException or ObjectDisposedException)
            {
                // Best-effort graceful close before terminating the subprocess.
            }
        }
        _closing = true;
        KillAndCleanup();
    }

    public async ValueTask DisposeAsync()
    {
        _closing = true;
        KillAndCleanup();
        if (_stdoutTask is not null)
        {
            try { await _stdoutTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (Exception) { }
        }
        if (_stderrTask is not null)
        {
            try { await _stderrTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (Exception) { }
        }
        _writeLock.Dispose();
    }

    public static string ComputePayloadSha256(string? payload) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload ?? string.Empty)));

    private void EnsureStarted()
    {
        if (_process is null)
            Start();
        if (_process is null || _process.HasExited)
            throw new BackendException("acp-process-exited", "ACP subprocess is not running.", retryable: true);
    }

    private async Task<JsonElement> SendRequestAsync(
        string method,
        object? parameters,
        TimeSpan timeout,
        bool killOnTimeout,
        CancellationToken ct)
    {
        long id = Interlocked.Increment(ref _nextRequestId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        try
        {
            string line = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id,
                method,
                @params = parameters
            }, Json);

            await WriteLineAsync(line, ct).ConfigureAwait(false);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);

            try
            {
                return await tcs.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                if (killOnTimeout)
                {
                    _closing = true;
                    KillAndCleanup();
                }
                throw new BackendException("acp-timeout", $"ACP request '{method}' timed out after {timeout.TotalSeconds:0.#}s.", retryable: true);
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task SendNotificationAsync(string method, object? parameters, CancellationToken ct)
    {
        string line = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method,
            @params = parameters
        }, Json);
        await WriteLineAsync(line, ct).ConfigureAwait(false);
    }

    private async Task SendResponseAsync(JsonElement rawId, object? result, object? error, CancellationToken ct)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            rawId.WriteTo(writer);
            if (error is not null)
            {
                writer.WritePropertyName("error");
                JsonSerializer.Serialize(writer, error, Json);
            }
            else
            {
                writer.WritePropertyName("result");
                JsonSerializer.Serialize(writer, result, Json);
            }
            writer.WriteEndObject();
        }
        string line = Encoding.UTF8.GetString(stream.ToArray());
        await WriteLineAsync(line, ct).ConfigureAwait(false);
    }

    private async Task WriteLineAsync(string line, CancellationToken ct)
    {
        Process? process = _process;
        if (process is null || process.HasExited)
            throw new BackendException("acp-process-exited", "ACP subprocess has exited.", retryable: true);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_process is null || _process.HasExited)
                throw new BackendException("acp-process-exited", "ACP subprocess has exited.", retryable: true);
            await _process.StandardInput.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw new BackendException("acp-process-exited", "ACP subprocess stdin closed unexpectedly.", retryable: true);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadStdoutLoopAsync(Process process)
    {
        try
        {
            while (true)
            {
                string? line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                if (line is null)
                    break;
                string trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed[0] != '{')
                    continue;
                await HandleMessageLineAsync(trimmed).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            await HandleUnexpectedExitAsync(process).ConfigureAwait(false);
        }
    }

    private async Task DrainStderrLoopAsync(Process process)
    {
        try
        {
            while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                string trimmed = AgentProcessLauncher.RedactSecrets(line.Trim());
                if (trimmed.Length == 0)
                    continue;
                lock (_stderrLock)
                {
                    if (_stderrTail.Count >= 10)
                        _stderrTail.RemoveAt(0);
                    _stderrTail.Add(trimmed);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private async Task HandleMessageLineAsync(string line)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            bool hasId = root.TryGetProperty("id", out JsonElement idElement) && idElement.ValueKind != JsonValueKind.Null;
            bool hasMethod = root.TryGetProperty("method", out JsonElement methodElement) && methodElement.ValueKind == JsonValueKind.String;

            if (hasId && !hasMethod)
            {
                HandleResponse(idElement, root);
                return;
            }

            if (hasId && hasMethod)
            {
                string method = methodElement.GetString()!;
                JsonElement clonedId = idElement.Clone();
                JsonElement clonedParams = root.TryGetProperty("params", out JsonElement p) ? p.Clone() : default;
                // Dispatch off the stdout reader loop so permission waits do not block subsequent messages.
                _ = Task.Run(() => HandleServerRequestAsync(clonedId, method, clonedParams));
                return;
            }

            if (!hasId && hasMethod)
            {
                string method = methodElement.GetString()!;
                if (method == "session/update" && root.TryGetProperty("params", out JsonElement updateParams))
                    await HandleSessionUpdateAsync(updateParams).ConfigureAwait(false);
            }
        }
    }

    private void HandleResponse(JsonElement idElement, JsonElement root)
    {
        long id;
        if (idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt64(out long numId))
            id = numId;
        else if (idElement.ValueKind == JsonValueKind.String && long.TryParse(idElement.GetString(), out long strId))
            id = strId;
        else
            return;

        if (!_pending.TryRemove(id, out TaskCompletionSource<JsonElement>? tcs))
            return;

        if (root.TryGetProperty("error", out JsonElement errorObj) && errorObj.ValueKind == JsonValueKind.Object)
        {
            int code = TryGetInt(errorObj, "code") ?? -32000;
            string message = AgentProcessLauncher.RedactSecrets(TryGetString(errorObj, "message") ?? "ACP agent returned an error.");
            tcs.TrySetException(new BackendException($"acp-rpc-{code}", message));
            return;
        }

        if (root.TryGetProperty("result", out JsonElement result))
            tcs.TrySetResult(result.Clone());
        else
            tcs.TrySetResult(default);
    }

    private async Task HandleServerRequestAsync(JsonElement rawId, string method, JsonElement parameters)
    {
        if (method != "session/request_permission")
        {
            try
            {
                await SendResponseAsync(rawId, null, new { code = -32601, message = $"Method '{method}' is not supported by Apeiform." }, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception) { }
            return;
        }

        // Isolate external RequestId using a fresh GUID; keep raw JSON-RPC id internal to prevent reuse/collision.
        string requestId = Guid.NewGuid().ToString("N");
        string toolName = "tool";
        string? title = null;
        string? argsJson = null;
        if (parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty("toolCall", out JsonElement toolCall) &&
            toolCall.ValueKind == JsonValueKind.Object)
        {
            title = TryGetString(toolCall, "title");
            toolName = TryGetString(toolCall, "kind") ?? title ?? TryGetString(toolCall, "toolCallId") ?? "tool";
            if (toolCall.TryGetProperty("rawInput", out JsonElement rawInput) && rawInput.ValueKind != JsonValueKind.Null)
                argsJson = AgentProcessLauncher.RedactSecrets(rawInput.GetRawText());
        }

        string argumentsSha256 = ComputePayloadSha256(argsJson);

        var options = new List<AgentPermissionOption>();
        if (parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty("options", out JsonElement optionsArr) &&
            optionsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement opt in optionsArr.EnumerateArray())
            {
                if (opt.ValueKind != JsonValueKind.Object)
                    continue;
                string? optId = TryGetString(opt, "optionId");
                if (string.IsNullOrWhiteSpace(optId))
                    continue;
                string optName = TryGetString(opt, "name") ?? optId;
                string? optKind = TryGetString(opt, "kind");
                options.Add(new AgentPermissionOption(optId, optName, optKind));
            }
        }

        (Guid sessionId, Guid turnId) = GetTurnContext();
        DateTimeOffset expiresAt = DateTimeOffset.UtcNow + _options.EffectivePermissionTimeout;
        var permInfo = new AgentPermissionRequestInfo(requestId, sessionId, toolName, title, argsJson, argumentsSha256, [.. options], expiresAt);
        await EmitEventAsync(new AgentStreamEvent(
            Interlocked.Increment(ref _nextEventSeq),
            sessionId,
            turnId,
            AgentEventKind.PermissionRequest,
            DateTimeOffset.UtcNow,
            Permission: permInfo)).ConfigureAwait(false);

        // Default-deny policy: deny if no handler is registered, invalid enum, hash mismatches, or on timeout/error.
        AcpPermissionReply reply = new(AgentPermissionDecision.Deny);
        bool timedOut = false;
        if (_onPermission is not null)
        {
            using var permCts = new CancellationTokenSource(_options.EffectivePermissionTimeout);
            try
            {
                AcpPermissionReply candidate = await _onPermission(permInfo, permCts.Token).ConfigureAwait(false);
                if (permCts.IsCancellationRequested && candidate.Decision == AgentPermissionDecision.Deny)
                    timedOut = true;
                if (Enum.IsDefined(candidate.Decision) &&
                    (candidate.Decision == AgentPermissionDecision.Deny ||
                     string.Equals(candidate.ArgumentsSha256, argumentsSha256, StringComparison.OrdinalIgnoreCase)))
                {
                    reply = candidate;
                }
            }
            catch (Exception)
            {
                timedOut = permCts.IsCancellationRequested;
                reply = new(AgentPermissionDecision.Deny);
            }
        }

        if (timedOut)
        {
            await EmitEventAsync(new AgentStreamEvent(
                Interlocked.Increment(ref _nextEventSeq),
                sessionId,
                turnId,
                AgentEventKind.Status,
                DateTimeOffset.UtcNow,
                DeltaText: "permission_timeout",
                Permission: permInfo,
                StopReason: "timeout")).ConfigureAwait(false);
        }

        object outcome = BuildPermissionOutcome(reply, options);
        try
        {
            await SendResponseAsync(rawId, new { outcome }, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception) { }
    }

    internal static object BuildPermissionOutcome(AcpPermissionReply reply, IReadOnlyList<AgentPermissionOption> options)
    {
        if (reply.Decision == AgentPermissionDecision.Deny)
        {
            if (!string.IsNullOrWhiteSpace(reply.OptionId))
            {
                AgentPermissionOption? explicitReject = options.FirstOrDefault(o =>
                    string.Equals(o.OptionId, reply.OptionId, StringComparison.Ordinal) &&
                    (string.Equals(o.Kind, "reject_once", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(o.Kind, "reject_always", StringComparison.OrdinalIgnoreCase)));
                if (explicitReject is not null)
                    return new { outcome = "selected", optionId = explicitReject.OptionId };
            }

            string? rejectId = options.FirstOrDefault(o =>
                    string.Equals(o.Kind, "reject_once", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(o.Kind, "reject_always", StringComparison.OrdinalIgnoreCase))
                ?.OptionId;
            return rejectId is not null
                ? new { outcome = "selected", optionId = rejectId }
                : new { outcome = "cancelled" };
        }

        // Strict duration binding: AllowOnce MUST only match kind == "allow_once",
        // AllowForSession MUST only match kind == "allow_always". Unknown enum values ALWAYS cancel.
        string? requiredKind = reply.Decision switch
        {
            AgentPermissionDecision.AllowOnce => "allow_once",
            AgentPermissionDecision.AllowForSession => "allow_always",
            _ => null,
        };
        if (requiredKind is null)
            return new { outcome = "cancelled" };

        if (!string.IsNullOrWhiteSpace(reply.OptionId))
        {
            AgentPermissionOption? explicitMatch = options.FirstOrDefault(o =>
                string.Equals(o.OptionId, reply.OptionId, StringComparison.Ordinal) &&
                string.Equals(o.Kind, requiredKind, StringComparison.OrdinalIgnoreCase));
            return explicitMatch is not null
                ? new { outcome = "selected", optionId = explicitMatch.OptionId }
                : new { outcome = "cancelled" };
        }

        string? matchedId = options
            .FirstOrDefault(o => string.Equals(o.Kind, requiredKind, StringComparison.OrdinalIgnoreCase))
            ?.OptionId;

        return matchedId is not null
            ? new { outcome = "selected", optionId = matchedId }
            : new { outcome = "cancelled" };
    }

    private async Task HandleSessionUpdateAsync(JsonElement updateParams)
    {
        if (updateParams.ValueKind != JsonValueKind.Object)
            return;

        JsonElement update = updateParams.TryGetProperty("update", out JsonElement nested) && nested.ValueKind == JsonValueKind.Object
            ? nested
            : updateParams;

        string kindName = TryGetString(update, "sessionUpdate")
            ?? TryGetString(update, "type")
            ?? "status";

        (Guid sessionId, Guid turnId) = GetTurnContext();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        AgentStreamEvent? evt = kindName switch
        {
            "agent_message_chunk" => CreateTextEvent(sessionId, turnId, AgentEventKind.TextDelta, now, ExtractChunkText(update)),
            "agent_thought_chunk" => CreateTextEvent(sessionId, turnId, AgentEventKind.ThinkingDelta, now, ExtractChunkText(update)),
            "tool_call" => new AgentStreamEvent(
                Interlocked.Increment(ref _nextEventSeq),
                sessionId,
                turnId,
                AgentEventKind.ToolCallStart,
                now,
                ToolCall: ParseToolCall(update)),
            "tool_call_update" => CreateToolUpdateEvent(sessionId, turnId, now, update),
            "plan" => CreatePlanEvent(sessionId, turnId, now, update),
            _ => new AgentStreamEvent(
                Interlocked.Increment(ref _nextEventSeq),
                sessionId,
                turnId,
                AgentEventKind.Status,
                now,
                DeltaText: kindName)
        };

        if (evt is not null)
            await EmitEventAsync(evt).ConfigureAwait(false);
    }

    private AgentStreamEvent? CreateTextEvent(Guid sessionId, Guid turnId, AgentEventKind kind, DateTimeOffset now, string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        return new AgentStreamEvent(Interlocked.Increment(ref _nextEventSeq), sessionId, turnId, kind, now, DeltaText: text);
    }

    private AgentStreamEvent CreateToolUpdateEvent(Guid sessionId, Guid turnId, DateTimeOffset now, JsonElement update)
    {
        AgentToolCallInfo info = ParseToolCall(update);
        AgentEventKind kind = info.Status is "completed" or "failed" or "error"
            ? AgentEventKind.ToolCallResult
            : AgentEventKind.ToolCallUpdate;
        return new AgentStreamEvent(Interlocked.Increment(ref _nextEventSeq), sessionId, turnId, kind, now, ToolCall: info);
    }

    private AgentStreamEvent? CreatePlanEvent(Guid sessionId, Guid turnId, DateTimeOffset now, JsonElement update)
    {
        if (!update.TryGetProperty("entries", out JsonElement entriesEl) || entriesEl.ValueKind != JsonValueKind.Array)
            return null;
        var entries = new List<AgentPlanEntry>();
        foreach (JsonElement item in entriesEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            string? content = TryGetString(item, "content") ?? TryGetString(item, "title");
            if (string.IsNullOrWhiteSpace(content))
                continue;
            string cleanContent = AgentProcessLauncher.RedactSecrets(content.Trim());
            string? status = TryGetString(item, "status");
            string? priority = TryGetString(item, "priority");
            entries.Add(new AgentPlanEntry(cleanContent, status, priority));
        }
        if (entries.Count == 0)
            return null;
        return new AgentStreamEvent(
            Interlocked.Increment(ref _nextEventSeq),
            sessionId,
            turnId,
            AgentEventKind.Plan,
            now,
            Plan: [.. entries]);
    }

    private static AgentToolCallInfo ParseToolCall(JsonElement update)
    {
        string callId = TryGetString(update, "toolCallId") ?? TryGetString(update, "id") ?? Guid.NewGuid().ToString("N");
        string? title = TryGetString(update, "title");
        string? kind = TryGetString(update, "kind");
        string toolName = TryGetString(update, "name") ?? title ?? kind ?? callId;
        string? status = TryGetString(update, "status");
        string? argsJson = update.TryGetProperty("rawInput", out JsonElement rawIn) && rawIn.ValueKind != JsonValueKind.Null
            ? AgentProcessLauncher.RedactSecrets(rawIn.GetRawText())
            : null;
        string? resultJson = null;
        if (update.TryGetProperty("rawOutput", out JsonElement rawOut) && rawOut.ValueKind != JsonValueKind.Null)
            resultJson = AgentProcessLauncher.RedactSecrets(rawOut.GetRawText());
        else if (update.TryGetProperty("content", out JsonElement content) && content.ValueKind != JsonValueKind.Null)
            resultJson = AgentProcessLauncher.RedactSecrets(content.GetRawText());
        return new AgentToolCallInfo(callId, toolName, kind, title, status, argsJson, resultJson);
    }

    private static string? ExtractChunkText(JsonElement update)
    {
        if (update.TryGetProperty("content", out JsonElement content))
        {
            if (content.ValueKind == JsonValueKind.Object)
                return TryGetString(content, "text");
            if (content.ValueKind == JsonValueKind.String)
                return content.GetString();
        }
        return TryGetString(update, "text") ?? TryGetString(update, "delta");
    }

    private async Task TryCancelBestEffortAsync(string externalSessionId)
    {
        try
        {
            using var cancelCts = new CancellationTokenSource(_options.EffectiveCancelTimeout);
            await CancelSessionAsync(externalSessionId, cancelCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private async Task HandleUnexpectedExitAsync(Process process)
    {
        if (Interlocked.Exchange(ref _exitNotified, 1) != 0)
            return;

        int? exitCode = null;
        try
        {
            if (process.HasExited)
                exitCode = process.ExitCode;
        }
        catch (Exception) { }

        string stderr = FormatStderrTail();
        string message = exitCode is int code
            ? (string.IsNullOrEmpty(stderr)
                ? $"ACP 子进程意外退出（退出码 {code}）。"
                : $"ACP 子进程意外退出（退出码 {code}）：{stderr}")
            : (string.IsNullOrEmpty(stderr)
                ? "ACP 子进程通信中断。"
                : $"ACP 子进程通信中断：{stderr}");

        var exitError = new BackendException("acp-process-exited", message, retryable: true);
        foreach (var pair in _pending)
        {
            if (_pending.TryRemove(pair.Key, out TaskCompletionSource<JsonElement>? tcs))
                tcs.TrySetException(exitError);
        }

        if (!_closing)
        {
            (Guid sessionId, Guid turnId) = GetTurnContext();
            await EmitEventAsync(new AgentStreamEvent(
                Interlocked.Increment(ref _nextEventSeq),
                sessionId,
                turnId,
                AgentEventKind.Error,
                DateTimeOffset.UtcNow,
                ErrorCode: "acp-process-exited",
                ErrorMessage: message)).ConfigureAwait(false);
        }

        KillAndCleanup();
    }

    private async Task EmitEventAsync(AgentStreamEvent evt)
    {
        if (_onEvent is null)
            return;
        try
        {
            await _onEvent(evt).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private (Guid SessionId, Guid TurnId) GetTurnContext()
    {
        lock (_turnLock)
            return (_activeSessionId, _activeTurnId);
    }

    private string FormatStderrTail()
    {
        string[] lines;
        lock (_stderrLock)
            lines = [.. _stderrTail];
        if (lines.Length == 0)
            return string.Empty;
        string joined = string.Join(" | ", lines);
        return joined.Length > 400 ? joined[^400..] : joined;
    }

    private void KillAndCleanup()
    {
        Process? process = Interlocked.Exchange(ref _process, null);
        SafeFileHandle? job = Interlocked.Exchange(ref _job, null);
        AgentProcessLauncher.Terminate(process, job);
    }

    private static string? TryGetString(JsonElement obj, string property) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(property, out JsonElement value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? TryGetInt(JsonElement obj, string property) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(property, out JsonElement value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int num)
            ? num
            : null;
}
