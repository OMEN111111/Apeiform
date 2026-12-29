using System.IO.Pipes;
using System.Text.Json;
using Apeiform.Backend.Mcp;

namespace Apeiform.Backend;

public static class BackendHost
{
    private const int ListenerCount = 4;
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TaskTick = TimeSpan.FromMilliseconds(200);

    public static async Task RunAsync(string dataDirectory, CancellationToken token = default, byte[]? uiAuthKey = null, string? authorizedAgentProjectPath = null, McpAuthManager? mcpAuth = null)
    {
        string fullPath = PipeProtocol.DataDirectory(dataDirectory);
        Directory.CreateDirectory(fullPath);
        using FileStream? lease = AcquireLease(fullPath);
        if (lease is null) return;

        byte[]? keyCopy = uiAuthKey is { Length: 32 } ? [.. uiAuthKey] : null;
        var uiReplayGuard = new UiReplayGuard();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var serializer = new SemaphoreSlim(1);
        await using var managed = new ManagedComfy(fullPath);
        await using var state = new ServiceState(fullPath, managed, stop.Token, authorizedAgentProjectPath, keyCopy is not null, mcpAuth);
        string pipeName = PipeProtocol.PipeName(fullPath);
        await Task.WhenAll(Enumerable.Range(0, ListenerCount).Select(_ => ListenAsync(pipeName, state, serializer, keyCopy, uiReplayGuard, stop))
            .Append(AdvanceTasksAsync(state, serializer, stop))).ConfigureAwait(false);
    }

    private static async Task AdvanceTasksAsync(ServiceState state, SemaphoreSlim serializer, CancellationTokenSource stop)
    {
        try
        {
            using var timer = new PeriodicTimer(TaskTick);
            do
            {
                await serializer.WaitAsync(stop.Token).ConfigureAwait(false);
                try { state.AdvanceTasks(); }
                finally { serializer.Release(); }
            }
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch
        {
            await stop.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static FileStream? AcquireLease(string directory)
    {
        try
        {
            return new FileStream(Path.Combine(directory, "service.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            // A second launcher can race the first before its pipe is available. The existing host owns the data directory.
            return null;
        }
    }

    private static async Task ListenAsync(string pipeName, ServiceState state, SemaphoreSlim serializer, byte[]? uiAuthKey, UiReplayGuard uiReplayGuard, CancellationTokenSource stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, ListenerCount, PipeTransmissionMode.Byte, PipeProtocol.Options);
                await pipe.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                try
                {
                    await ServeAsync(pipe, state, serializer, uiAuthKey, uiReplayGuard, stop).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or OperationCanceledException)
                {
                    // This client disconnected or missed its frame deadline. Keep serving other connections.
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch
        {
            await stop.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task ServeAsync(Stream pipe, ServiceState state, SemaphoreSlim serializer, byte[]? uiAuthKey, UiReplayGuard uiReplayGuard, CancellationTokenSource stop)
    {
        WireRequest request;
        using var inputDeadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        inputDeadline.CancelAfter(FrameTimeout);
        try
        {
            request = await PipeProtocol.ReadAsync<WireRequest>(pipe, inputDeadline.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            await ReplyAsync(pipe, WireResponse.Failure(Guid.Empty, "invalid-request", "Invalid IPC request envelope."), stop.Token).ConfigureAwait(false);
            return;
        }

        bool isAuthenticatedUi = PipeProtocol.VerifyUiProof(uiAuthKey, request) &&
            request.UiSequence is long seq &&
            uiReplayGuard.TryConsume(seq);
        McpSessionGrant? verifiedMcpGrant = isAuthenticatedUi ? null : state.VerifyMcpRequest(request);

        if (request.Method is "providers.diagnose" or "providers.discoverModels" or "providers.balance" or "providers.start" or "providers.stop" or "providers.workflowFiles" or "providers.readWorkflow" or "providers.nodeInfo")
        {
            WireResponse diagnostic = await state.Diagnose(request, stop.Token).ConfigureAwait(false);
            await ReplyAsync(pipe, diagnostic, stop.Token).ConfigureAwait(false);
            return;
        }
        if (request.Method is "media.ffmpegStatus" or "media.inspect" or "videos.proxy" or "videos.extractFrames" or "videos.extractAudio" or "videos.convert" or "videos.roughCut" or "videos.enhanceLocal" or "videos.trackMask")
        {
            WireResponse mediaResp = await state.RunMediaAsync(request, isAuthenticatedUi, stop.Token).ConfigureAwait(false);
            await ReplyAsync(pipe, mediaResp, stop.Token).ConfigureAwait(false);
            return;
        }
        if (request.Method.StartsWith("agents.", StringComparison.Ordinal))
        {
            WireResponse agentResp = await state.RunAgentAsync(request, isAuthenticatedUi, stop.Token).ConfigureAwait(false);
            await ReplyAsync(pipe, agentResp, stop.Token).ConfigureAwait(false);
            return;
        }
        if (request.Method.StartsWith("mcp.", StringComparison.Ordinal))
        {
            WireResponse mcpResp = await state.RunMcpAsync(request, isAuthenticatedUi, verifiedMcpGrant, stop.Token).ConfigureAwait(false);
            await ReplyAsync(pipe, mcpResp, stop.Token).ConfigureAwait(false);
            return;
        }
        if (request.Method.StartsWith("manifest.", StringComparison.Ordinal))
        {
            WireResponse manifestResp = await state.RunManifestAsync(request, isAuthenticatedUi, stop.Token).ConfigureAwait(false);
            await ReplyAsync(pipe, manifestResp, stop.Token).ConfigureAwait(false);
            return;
        }
        if (request.Method.StartsWith("blender.", StringComparison.Ordinal))
        {
            WireResponse blenderResp = await state.RunBlenderAsync(request, isAuthenticatedUi, stop.Token).ConfigureAwait(false);
            await ReplyAsync(pipe, blenderResp, stop.Token).ConfigureAwait(false);
            return;
        }

        await serializer.WaitAsync(stop.Token).ConfigureAwait(false);
        try
        {
            WireResponse response = state.Dispatch(request, isAuthenticatedUi);
            try
            {
                await ReplyAsync(pipe, response, stop.Token).ConfigureAwait(false);
            }
            finally
            {
                if (request.Method == "service.shutdown" && response.Error is null)
                    await stop.CancelAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            serializer.Release();
        }
    }

    private sealed class UiReplayGuard
    {
        // RFC 6479 style monotonic sliding window: tolerates up to WindowSize out-of-order concurrent UI listeners
        // while permanently rejecting EVERY sequence <= (_maxSeq - WindowSize) forever (zero eviction replay).
        private const int WindowSize = 256;
        private readonly object _lock = new();
        private readonly HashSet<long> _seenInWindow = [];
        private long _maxSeq;

        internal bool TryConsume(long sequence)
        {
            if (sequence <= 0)
                return false;
            lock (_lock)
            {
                if (sequence <= _maxSeq - WindowSize)
                    return false;
                if (sequence > _maxSeq)
                {
                    _maxSeq = sequence;
                    long floor = _maxSeq - WindowSize;
                    _seenInWindow.RemoveWhere(s => s <= floor);
                }
                return _seenInWindow.Add(sequence);
            }
        }
    }

    private static async Task ReplyAsync(Stream pipe, WireResponse response, CancellationToken token)
    {
        byte[] bytes;
        try
        {
            bytes = PipeProtocol.Encode(response);
        }
        catch (InvalidDataException)
        {
            bytes = PipeProtocol.Encode(WireResponse.Failure(response.RequestId, "response-too-large",
                "The result exceeds the IPC size limit. The operation may have completed."));
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(FrameTimeout);
        await PipeProtocol.WriteAsync(pipe, bytes, deadline.Token).ConfigureAwait(false);
    }
}
