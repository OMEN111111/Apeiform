using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using Apeiform.Contracts;

namespace Apeiform.Backend;

public sealed class BackendException(string code, string message, bool retryable = false) : Exception(message)
{
    public string Code { get; } = code;

    public bool Retryable { get; } = retryable;
}

public sealed class BackendClient : IAsyncDisposable
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AgentSendTimeout = TimeSpan.FromMinutes(6);
    private readonly string _pipeName;
    private readonly Action _startService;
    private readonly byte[]? _uiAuthKey;
    private readonly UiSequenceCounter? _uiSequenceCounter;
    private readonly string? _mcpTokenId;
    private readonly byte[]? _mcpSecretKey;
    private long _mcpSequence;
    private readonly SemaphoreSlim _startup = new(1);
    private volatile bool _disposed;

    private BackendClient(string dataDirectory, Action startService, byte[]? uiAuthKey, string? mcpTokenId = null, byte[]? mcpSecretKey = null)
    {
        ArgumentNullException.ThrowIfNull(startService);
        _pipeName = PipeProtocol.PipeName(dataDirectory);
        _startService = startService;
        _uiAuthKey = uiAuthKey is { Length: 32 } ? [.. uiAuthKey] : null;
        _uiSequenceCounter = _uiAuthKey is null ? null : UiSequenceCounters.ForKey(_uiAuthKey);
        _mcpTokenId = string.IsNullOrWhiteSpace(mcpTokenId) ? null : mcpTokenId.Trim();
        _mcpSecretKey = mcpSecretKey is { Length: 32 } ? [.. mcpSecretKey] : null;
    }

    public static async Task<BackendClient> ConnectAsync(string dataDirectory, Action startService, CancellationToken token = default, byte[]? uiAuthKey = null)
    {
        var client = new BackendClient(dataDirectory, startService, uiAuthKey);
        ServiceStatus status = await client.CallAsync<ServiceStatus>("service.status", token: token).ConfigureAwait(false);
        if (uiAuthKey is not null)
        {
            if (!status.UiAuthenticationAvailable)
            {
                await client.DisposeAsync().ConfigureAwait(false);
                throw new BackendException("ui-auth-unavailable",
                    "正在运行的后台服务版本较旧，无法与当前窗口建立安全连接。请完全退出所有 Apeiform 窗口与后台进程后重新打开。",
                    retryable: true);
            }
            if (!status.UiAuthenticated)
            {
                // A previous service owned by an exiting UI may still be releasing its pipe.
                // Retry once after a short pause; if the old pipe closed, OpenPipeAsync will start our own service.
                await Task.Delay(TimeSpan.FromMilliseconds(350), token).ConfigureAwait(false);
                status = await client.CallAsync<ServiceStatus>("service.status", token: token).ConfigureAwait(false);
                if (!status.UiAuthenticationAvailable)
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    throw new BackendException("ui-auth-unavailable",
                        "正在运行的后台服务版本较旧，无法与当前窗口建立安全连接。请完全退出所有 Apeiform 窗口与后台进程后重新打开。",
                        retryable: true);
                }
                if (!status.UiAuthenticated)
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    throw new BackendException("ui-auth-mismatch",
                        "检测到后台服务正被另一个 Apeiform 窗口或残留进程占用，当前窗口无法连接。请切换到已打开的 Apeiform 窗口（可查看系统托盘），或完全退出所有 Apeiform 进程后重新打开。",
                        retryable: true);
                }
            }
        }
        return client;
    }

    public static BackendClient CreateMcpClient(string dataDirectory, string mcpTokenId, byte[] mcpSecretKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mcpTokenId);
        if (mcpSecretKey is not { Length: 32 })
            throw new ArgumentException("MCP secret key must be 32 bytes.", nameof(mcpSecretKey));
        return new BackendClient(
            dataDirectory,
            static () => throw new BackendException("service-unavailable", "Apeiform 后台服务未运行，MCP 无法连接。"),
            uiAuthKey: null,
            mcpTokenId: mcpTokenId,
            mcpSecretKey: mcpSecretKey);
    }

    public async Task<T> CallAsync<T>(string method, object? payload = null, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        token.ThrowIfCancellationRequested();
        JsonElement? payloadElement = payload is null ? null : JsonSerializer.SerializeToElement(payload, PipeProtocol.Json);

        bool readOnly = method is "projects.recent" or "service.status" or "service.events" or "tasks.list" or "tasks.costSummary" or
            "providers.list" or "providers.diagnose" or "providers.discoverModels" or "providers.balance" or "providers.detectComfy" or "providers.nodeInfo" or
            "models.inspect" or "models.preview" or "media.ffmpegStatus" or "media.inspect" or "videos.proxy" or "assets.inspectDelete" or
            "agents.providers" or "agents.models" or "agents.channels.list" or "agents.channels.probe" or "agents.components.plan" or
            "agents.sessions.list" or "agents.sessions.history" or "agents.sessions.events" or "agents.canvas.history" or
            "mcp.status" or
            "blender.status" or "blender.tasks.list" or "blender.scene.inspect" or
            "manifest.list" or "manifest.get" or "manifest.nextCode" or "manifest.item.get" or "manifest.exportJson" or "manifest.audit.list";
        try
        {
            var (request, requestBytes) = BuildRequestFrame(method, payloadElement);
            return await ExchangeAsync<T>(request, requestBytes, readOnly, token).ConfigureAwait(false);
        }
        catch (BackendException error) when (readOnly && error.Code == "service-disconnected")
        {
            // Windows can briefly accept connections to a pipe whose owning process has exited.
            // Generate a fresh RequestId + monotonic UiSequence + HMAC proof for the retry so it never collides with replay protection.
            await Task.Delay(TimeSpan.FromMilliseconds(100), token).ConfigureAwait(false);
            var (retryRequest, retryBytes) = BuildRequestFrame(method, payloadElement);
            return await ExchangeAsync<T>(retryRequest, retryBytes, readOnly, token).ConfigureAwait(false);
        }
    }

    private (WireRequest Request, byte[] Bytes) BuildRequestFrame(string method, JsonElement? payloadElement)
    {
        Guid requestId = Guid.NewGuid();
        long? uiSequence = _uiSequenceCounter?.Next();
        string? uiProof = _uiAuthKey is not null && uiSequence is long seq
            ? PipeProtocol.ComputeUiProof(_uiAuthKey, PipeProtocol.Version, requestId, seq, method, payloadElement)
            : null;
        long? mcpSequence = _mcpSecretKey is not null && _mcpTokenId is not null
            ? Interlocked.Increment(ref _mcpSequence)
            : null;
        string? mcpProof = _mcpSecretKey is not null && _mcpTokenId is not null && mcpSequence is long mSeq
            ? PipeProtocol.ComputeMcpProof(_mcpSecretKey, PipeProtocol.Version, requestId, _mcpTokenId, mSeq, method, payloadElement)
            : null;
        var request = new WireRequest(
            PipeProtocol.Version, requestId, method, payloadElement, uiProof, uiSequence,
            mcpProof is not null ? _mcpTokenId : null, mcpProof, mcpSequence);
        try
        {
            return (request, PipeProtocol.Encode(request));
        }
        catch (InvalidDataException)
        {
            throw new BackendException("request-too-large", "The request exceeds the IPC size limit.");
        }
    }

    private async Task<T> ExchangeAsync<T>(WireRequest request, byte[] requestBytes, bool readOnly, CancellationToken token)
    {
        using NamedPipeClientStream pipe = await OpenPipeAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(request.Method is "agents.sessions.send" or "mcp.callTool" ? AgentSendTimeout : RequestTimeout);
        WireResponse response;
        try
        {
            // Connections may be retried before this point. Once a request is sent, its result must be reconciled by the caller.
            await PipeProtocol.WriteAsync(pipe, requestBytes, deadline.Token).ConfigureAwait(false);
            response = await PipeProtocol.ReadAsync<WireResponse>(pipe, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or JsonException or InvalidDataException)
        {
            if (readOnly) token.ThrowIfCancellationRequested();
            throw ResponseMissing(readOnly);
        }

        if (response.Version != PipeProtocol.Version || response.RequestId != request.RequestId) throw ResponseMissing(readOnly);
        if (response.Error is { } failure) throw new BackendException(failure.Code, failure.Message, failure.Retryable);
        if (response.Result is not JsonElement value) throw ResponseMissing(readOnly);
        try
        {
            return value.Deserialize<T>(PipeProtocol.Json) ?? throw ResponseMissing(readOnly);
        }
        catch (JsonException)
        {
            throw ResponseMissing(readOnly);
        }
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        if (_mcpSecretKey is not null)
            CryptographicOperations.ZeroMemory(_mcpSecretKey);
        return ValueTask.CompletedTask;
    }

    private async Task<NamedPipeClientStream> OpenPipeAsync(CancellationToken token)
    {
        NamedPipeClientStream? pipe = await TryConnectAsync(ProbeTimeout, token).ConfigureAwait(false);
        if (pipe is not null) return pipe;

        await _startup.WaitAsync(token).ConfigureAwait(false);
        try
        {
            pipe = await TryConnectAsync(ProbeTimeout, token).ConfigureAwait(false);
            if (pipe is not null) return pipe;
            try
            {
                _startService();
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                throw new BackendException("service-start-failed", "The background service could not be started.", retryable: true);
            }
            return await TryConnectAsync(StartTimeout, token).ConfigureAwait(false)
                ?? throw new BackendException("service-unavailable", "The background service did not become ready.", retryable: true);
        }
        finally
        {
            _startup.Release();
        }
    }

    private async Task<NamedPipeClientStream?> TryConnectAsync(TimeSpan timeout, CancellationToken token)
    {
        var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeProtocol.Options);
        bool connected = false;
        try
        {
            await pipe.ConnectAsync(timeout, token).ConfigureAwait(false);
            connected = true;
            return pipe;
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            throw new BackendException("service-access-denied", "The background service must run as the same user with the same elevation.");
        }
        catch (IOException)
        {
            throw new BackendException("service-unavailable", "Could not connect to the background service.", retryable: true);
        }
        finally
        {
            if (!connected) pipe.Dispose();
        }
    }

    private static BackendException ResponseMissing(bool readOnly) => readOnly
        ? new("service-disconnected", "The background service disconnected or returned an invalid response.", retryable: true)
        : new("outcome-unknown", "The background service did not confirm the result. Refresh the project before repeating the operation.");

    private static class UiSequenceCounters
    {
        private const int MaxEntries = 64;
        private static readonly object Sync = new();
        private static readonly Dictionary<string, LinkedListNode<(string KeyHash, UiSequenceCounter Counter)>> ByHash = new(StringComparer.Ordinal);
        private static readonly LinkedList<(string KeyHash, UiSequenceCounter Counter)> Lru = new();

        internal static UiSequenceCounter ForKey(byte[] key)
        {
            // Key by SHA-256 digest (never retain raw secret key material in static cache) and keep a bounded strong-ref LRU
            // so same-key reconnects across GC retain monotonic sequence without unbounded memory growth.
            string hash = Convert.ToHexString(SHA256.HashData(key));
            lock (Sync)
            {
                if (ByHash.TryGetValue(hash, out LinkedListNode<(string KeyHash, UiSequenceCounter Counter)>? existing))
                {
                    Lru.Remove(existing);
                    Lru.AddFirst(existing);
                    return existing.Value.Counter;
                }

                var counter = new UiSequenceCounter();
                var node = new LinkedListNode<(string, UiSequenceCounter)>((hash, counter));
                Lru.AddFirst(node);
                ByHash[hash] = node;
                while (Lru.Count > MaxEntries && Lru.Last is { } oldest)
                {
                    Lru.RemoveLast();
                    ByHash.Remove(oldest.Value.KeyHash);
                }
                return counter;
            }
        }
    }

    private sealed class UiSequenceCounter
    {
        private long _sequence;

        internal long Next() => Interlocked.Increment(ref _sequence);
    }
}
