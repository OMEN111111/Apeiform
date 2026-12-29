using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using System.Text;
using System.Text.Json;
using Apeiform.Contracts;
using Microsoft.Win32.SafeHandles;

namespace Apeiform.Backend.Agents;

/// <summary>
/// Minimal JSON-RPC-over-stdio client for the official `codex app-server --listen stdio://` protocol
/// (verified against codex-cli 0.180.0 generated schema: initialize / thread/start / thread/resume /
/// turn/start / turn/interrupt / model/list and the item/* approval server-requests).
/// </summary>
public sealed class CodexAppServerClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int MaxStderrTailLines = 10;

    private readonly string _executablePath;
    private readonly string _workingDirectory;
    private readonly TimeSpan _initializeTimeout;
    private readonly McpLaunchBinding? _mcpBinding;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly object _stderrLock = new();
    private readonly List<string> _stderrTail = new(MaxStderrTailLines);

    private Process? _process;
    private SafeFileHandle? _job;
    private Task? _stdoutTask;
    private Task? _stderrTask;
    private long _nextRequestId;
    private readonly Channel<CodexInboundFrame> _orderedFrames = Channel.CreateUnbounded<CodexInboundFrame>(new UnboundedChannelOptions { SingleReader = true });
    private Task? _orderedConsumer;
    private volatile bool _closing;
    private int _exitNotified;

    public CodexAppServerClient(
        string executablePath,
        string workingDirectory,
        TimeSpan? initializeTimeout = null,
        McpLaunchBinding? mcpBinding = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        _executablePath = executablePath;
        _workingDirectory = workingDirectory;
        _initializeTimeout = initializeTimeout ?? TimeSpan.FromSeconds(15);
        _mcpBinding = mcpBinding;
    }

    /// <summary>One inbound message: a server notification, or a server-initiated request awaiting a response.</summary>
    public sealed record InboundMessage(bool IsRequest, JsonElement? RequestId, string Method, JsonElement Params);

    /// <summary>Frame routed to the ordered consumer (everything except approval requests, which block on the user).</summary>
    private sealed record CodexInboundFrame(InboundMessage Message);

    private Func<InboundMessage, Task>? _onMessage;

    /// <summary>Invoked for every inbound notification / server request. Must not throw.</summary>
    public Func<InboundMessage, Task>? OnMessage
    {
        get => _onMessage;
        set
        {
            _onMessage = value;
            if (value is not null)
                _handlerBound.TrySetResult();
            // The ordered consumer is started exactly once (Interlocked), only after a handler exists.
            if (value is not null && Interlocked.CompareExchange(ref _consumerStarted, 1, 0) == 0)
                _orderedConsumer = Task.Run(ConsumeOrderedFramesAsync);
        }
    }

    private int _consumerStarted;

    private readonly TaskCompletionSource _handlerBound = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsRunning => _process is { HasExited: false } && !_closing;

    public string ServerUserAgent { get; private set; } = string.Empty;

    public async Task StartAsync(CancellationToken ct)
    {
        if (_process is not null)
            return;
        if (!Directory.Exists(_workingDirectory))
            throw new BackendException("invalid-working-directory", "The project working directory for the Codex subprocess does not exist.");

        var launchArgs = new List<string> { "app-server", "--listen", "stdio://" };
        if (_mcpBinding is not null)
        {
            // Inject local stdio MCP server via official `-c mcp_servers.<name>.*` config overrides.
            // Secrets stay strictly in ProcessStartInfo.Environment (only env var NAMES appear in `env_vars`).
            string serverName = _mcpBinding.ServerName;
            launchArgs.Add("-c");
            launchArgs.Add($"mcp_servers.{serverName}.command={ToTomlString(_mcpBinding.ExecutablePath)}");
            launchArgs.Add("-c");
            launchArgs.Add($"mcp_servers.{serverName}.args=[{string.Join(",", _mcpBinding.Arguments.Select(ToTomlString))}]");
            launchArgs.Add("-c");
            launchArgs.Add($"mcp_servers.{serverName}.env_vars=[{string.Join(",", _mcpBinding.EnvironmentVariables.Keys.Select(ToTomlString))}]");
            launchArgs.Add("-c");
            launchArgs.Add($"mcp_servers.{serverName}.enabled=true");
            // Pre-approve tool invocation on Apeiform's own local stdio MCP server so calls reach
            // Apeiform.Backend's authoritative Plan/Ask/Auto-Safe permission gate (shell/file/3rd-party
            // MCP servers remain strictly under approvalPolicy="untrusted" + user review).
            launchArgs.Add("-c");
            launchArgs.Add($"mcp_servers.{serverName}.default_tools_approval_mode=\"approve\"");
        }

        ProcessStartInfo start = AgentProcessLauncher.CreateStartInfo(
            _executablePath,
            launchArgs,
            _workingDirectory);
        if (_mcpBinding is not null)
        {
            foreach (KeyValuePair<string, string> kv in _mcpBinding.EnvironmentVariables)
                start.Environment[kv.Key] = kv.Value;
        }
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new BackendException("agent-start-failed", "Failed to start the Codex app-server subprocess.");
        }
        catch (Exception ex) when (ex is not BackendException)
        {
            throw new BackendException("agent-start-failed", $"Failed to start the Codex app-server subprocess: {AgentProcessLauncher.RedactSecrets(ex.Message)}");
        }

        _process = process;
        _job = AgentProcessLauncher.TryOwnProcess(process);
        _stdoutTask = Task.Run(() => ReadStdoutLoopAsync(process));
        _stderrTask = Task.Run(() => DrainStderrLoopAsync(process));

        try
        {
            JsonElement init = await SendRequestAsync(
                "initialize",
                new
                {
                    clientInfo = new { name = "Apeiform", title = "Apeiform", version = AcpClientOptions.DefaultClientVersion },
                    capabilities = new { experimentalApi = false, requestAttestation = false },
                },
                _initializeTimeout,
                ct).ConfigureAwait(false);
            ServerUserAgent = TryGetString(init, "userAgent") ?? string.Empty;
            await SendNotificationAsync("initialized", new { }, ct).ConfigureAwait(false);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task<JsonElement> SendRequestAsync(string method, object? parameters, TimeSpan timeout, CancellationToken ct)
    {
        EnsureStarted();
        return SendRequestCoreAsync(method, parameters, timeout, ct);
    }

    public async Task SendNotificationAsync(string method, object? parameters, CancellationToken ct)
    {
        EnsureStarted();
        string line = JsonSerializer.Serialize(new { jsonrpc = "2.0", method, @params = parameters }, Json);
        await WriteLineAsync(line, ct).ConfigureAwait(false);
    }

    /// <summary>Responds to a server-initiated request (approval, user input, elicitation, etc.).</summary>
    public async Task RespondAsync(JsonElement rawId, object? result, object? error, CancellationToken ct)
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
                if (result is JsonElement element)
                    element.WriteTo(writer);
                else
                    JsonSerializer.Serialize(writer, result, Json);
            }
            writer.WriteEndObject();
        }
        await WriteLineAsync(Encoding.UTF8.GetString(stream.ToArray()), ct).ConfigureAwait(false);
    }

    /// <summary>Zero-quota version probe: `codex app-server --print-startup-config` reports `appServerVersion` without starting the server.</summary>
    public static async Task<(string? Version, string? Error)> ProbeStartupConfigAsync(string executablePath, CancellationToken ct)
    {
        CliRunResult run = await AgentProcessLauncher.RunCommandAsync(
            executablePath, ["app-server", "--print-startup-config"], TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
        if (run.TimedOut)
            return (null, "timeout");
        if (run.ExitCode != 0)
            return (null, string.IsNullOrWhiteSpace(run.StdErr) ? $"exit {run.ExitCode}" : AgentProcessLauncher.RedactSecrets(FirstLine(run.StdErr)));
        try
        {
            using JsonDocument doc = JsonDocument.Parse(run.StdOut);
            return (TryGetString(doc.RootElement, "appServerVersion"), null);
        }
        catch (JsonException)
        {
            return (null, "invalid-json");
        }
    }

    public string FormatStderrTail()
    {
        string[] lines;
        lock (_stderrLock)
            lines = [.. _stderrTail];
        if (lines.Length == 0)
            return string.Empty;
        string joined = string.Join(" | ", lines);
        return joined.Length > 400 ? joined[^400..] : joined;
    }

    private void EnsureStarted()
    {
        if (_process is null || _process.HasExited)
            throw new BackendException("agent-process-exited", "Codex app-server subprocess is not running.", retryable: true);
    }

    private async Task<JsonElement> SendRequestCoreAsync(string method, object? parameters, TimeSpan timeout, CancellationToken ct)
    {
        long id = Interlocked.Increment(ref _nextRequestId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        try
        {
            string line = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }, Json);
            await WriteLineAsync(line, ct).ConfigureAwait(false);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            try
            {
                return await tcs.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new BackendException("agent-request-timeout", $"Codex app-server request '{method}' timed out after {timeout.TotalSeconds:0.#}s.", retryable: true);
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task WriteLineAsync(string line, CancellationToken ct)
    {
        Process? process = _process;
        if (process is null || process.HasExited)
            throw new BackendException("agent-process-exited", "Codex app-server subprocess has exited.", retryable: true);

        try
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw new BackendException("agent-process-exited", "Codex app-server subprocess has been closed.", retryable: true);
        }
        try
        {
            if (_process is null || _process.HasExited)
                throw new BackendException("agent-process-exited", "Codex app-server subprocess has exited.", retryable: true);
            await _process.StandardInput.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw new BackendException("agent-process-exited", "Codex app-server stdin closed unexpectedly.", retryable: true);
        }
        finally
        {
            try { _writeLock.Release(); }
            catch (ObjectDisposedException) { }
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
                await HandleLineAsync(trimmed).ConfigureAwait(false);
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
                    if (_stderrTail.Count >= MaxStderrTailLines)
                        _stderrTail.RemoveAt(0);
                    _stderrTail.Add(trimmed);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private async Task HandleLineAsync(string line)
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
            JsonElement clonedParams = root.TryGetProperty("params", out JsonElement p) ? p.Clone() : default;

            if (hasId && !hasMethod)
            {
                HandleResponse(idElement, root);
                return;
            }

            if (!hasMethod)
                return;

            Func<InboundMessage, Task>? handler = OnMessage;
            string method = methodElement.GetString() ?? string.Empty;
            var message = new InboundMessage(hasId, hasId ? idElement.Clone() : null, method, clonedParams);
            if (IsApprovalMethod(message.Method))
            {
                // Approval before a handler is bound: default-deny so nothing is ever auto-approved.
                if (handler is null)
                {
                    if (message.RequestId is { } requestId)
                    {
                        // message.RequestId is already cloned; never touch idElement after the document is disposed.
                        _ = Task.Run(async () =>
                        {
                            try { await RespondAsync(requestId, null, new { code = -32601, message = "Apeiform 未就绪，已拒绝该审批请求。" }, CancellationToken.None).ConfigureAwait(false); }
                            catch (Exception ex) when (ex is BackendException or ObjectDisposedException or IOException or InvalidOperationException) { }
                        });
                    }

                    return;
                }

                // Approval blocks on the user for minutes; run it off the ordered chain so deltas keep streaming.
                _ = Task.Run(async () =>
                {
                    try { await handler(message).ConfigureAwait(false); }
                    catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"Codex inbound handler error: {ex.GetType().Name}"); }
                });
                return;
            }

            // Every other frame goes through the single-consumer channel regardless of whether a handler
            // is bound yet; frames are buffered (unbounded) until OnMessage is assigned, never dropped.
            _orderedFrames.Writer.TryWrite(new CodexInboundFrame(message));
        }
    }

    private static bool IsApprovalMethod(string method) =>
        method is "item/commandExecution/requestApproval"
            or "item/fileChange/requestApproval"
            or "mcpServer/elicitation/request";

    private async Task ConsumeOrderedFramesAsync()
    {
        // Resolve per frame; the consumer is only started once a handler is assigned.
        await _handlerBound.Task.ConfigureAwait(false);
        await foreach (CodexInboundFrame frame in _orderedFrames.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            Func<InboundMessage, Task>? handler = OnMessage;
            if (handler is null)
                continue; // unreachable: the consumer starts only after _handlerBound; kept for null-safety
            try { await handler(frame.Message).ConfigureAwait(false); }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"Codex inbound handler error: {ex.GetType().Name}"); }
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
            string message = AgentProcessLauncher.RedactSecrets(TryGetString(errorObj, "message") ?? "Codex app-server returned an error.");
            tcs.TrySetException(new BackendException($"codex-rpc-{code}", message));
            return;
        }

        if (root.TryGetProperty("result", out JsonElement result))
            tcs.TrySetResult(result.Clone());
        else
            tcs.TrySetResult(default);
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
            ? (stderr.Length == 0
                ? $"Codex app-server 子进程意外退出（退出码 {code}）。"
                : $"Codex app-server 子进程意外退出（退出码 {code}）：{stderr}")
            : "Codex app-server 通信中断。";

        var exitError = new BackendException("agent-process-exited", message, retryable: true);
        foreach (var pair in _pending)
        {
            if (_pending.TryRemove(pair.Key, out TaskCompletionSource<JsonElement>? tcs))
                tcs.TrySetException(exitError);
        }

        // Process exit joins the ordered channel behind any already-buffered frames, then the channel is
        // sealed so the consumer drains trailing deltas and exits cleanly (no orphaned reader).
        if (!_closing)
            _orderedFrames.Writer.TryWrite(new CodexInboundFrame(new InboundMessage(false, null, "apeiform/process-exited", default)));
        _orderedFrames.Writer.TryComplete();
        KillAndCleanup();
    }

    private static string ToTomlString(string value) => JsonSerializer.Serialize(value);

    private static string FirstLine(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is { Length: > 0 } lines
            ? lines[0]
            : string.Empty;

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

    private void KillAndCleanup()
    {
        Process? process = Interlocked.Exchange(ref _process, null);
        SafeFileHandle? job = Interlocked.Exchange(ref _job, null);
        AgentProcessLauncher.Terminate(process, job);
    }

    public async ValueTask DisposeAsync()
    {
        _closing = true;
        _orderedFrames.Writer.TryComplete();
        KillAndCleanup();
        await WaitForLoopAsync(_stdoutTask).ConfigureAwait(false);
        await WaitForLoopAsync(_stderrTask).ConfigureAwait(false);
        await WaitForLoopAsync(_orderedConsumer).ConfigureAwait(false);
        _writeLock.Dispose();
    }

    private static async Task WaitForLoopAsync(Task? task)
    {
        if (task is null)
            return;
        try { await task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
        catch (Exception) { }
    }
}
