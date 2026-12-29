using System.IO.Pipes;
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
    private readonly SemaphoreSlim _startup = new(1);
    private volatile bool _disposed;

    private BackendClient(string dataDirectory, Action startService)
    {
        ArgumentNullException.ThrowIfNull(startService);
        _pipeName = PipeProtocol.PipeName(dataDirectory);
        _startService = startService;
    }

    public static async Task<BackendClient> ConnectAsync(string dataDirectory, Action startService, CancellationToken token = default)
    {
        var client = new BackendClient(dataDirectory, startService);
        await client.CallAsync<ServiceStatus>("service.status", token: token).ConfigureAwait(false);
        return client;
    }

    public async Task<T> CallAsync<T>(string method, object? payload = null, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        token.ThrowIfCancellationRequested();
        var request = new WireRequest(PipeProtocol.Version, Guid.NewGuid(), method,
            payload is null ? null : JsonSerializer.SerializeToElement(payload, PipeProtocol.Json));
        byte[] requestBytes;
        try
        {
            requestBytes = PipeProtocol.Encode(request);
        }
        catch (InvalidDataException)
        {
            throw new BackendException("request-too-large", "The request exceeds the IPC size limit.");
        }

        bool readOnly = method is "projects.recent" or "service.status" or "service.events" or "tasks.list" or "tasks.costSummary" or
            "providers.list" or "providers.diagnose" or "providers.discoverModels" or "providers.balance" or "providers.detectComfy" or "providers.nodeInfo" or
            "models.inspect" or "models.preview" or "media.ffmpegStatus" or "media.inspect" or "videos.proxy" or "assets.inspectDelete" or
            "agents.providers" or "agents.models" or "agents.sessions.list" or "agents.sessions.history" or "agents.sessions.events";
        try
        {
            return await ExchangeAsync<T>(request, requestBytes, readOnly, token).ConfigureAwait(false);
        }
        catch (BackendException error) when (readOnly && error.Code == "service-disconnected")
        {
            // Windows can briefly accept connections to a pipe whose owning process has exited.
            await Task.Delay(TimeSpan.FromMilliseconds(100), token).ConfigureAwait(false);
            return await ExchangeAsync<T>(request, requestBytes, readOnly, token).ConfigureAwait(false);
        }
    }

    private async Task<T> ExchangeAsync<T>(WireRequest request, byte[] requestBytes, bool readOnly, CancellationToken token)
    {
        using NamedPipeClientStream pipe = await OpenPipeAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(request.Method == "agents.sessions.send" ? AgentSendTimeout : RequestTimeout);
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
}
