using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Apeiform.Contracts;

namespace Apeiform.Backend;

internal sealed class ComfyMonitor : IDisposable
{
    private static readonly HttpMessageInvoker Transport = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(4)
    });
    private const int Limit = 512 * 1024;
    private readonly Guid taskId;
    private readonly ProviderAccount account;
    private readonly CancellationTokenSource stop;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object gate = new();
    private TaskProgress? latest;
    private string? promptId;
    private bool disposed;

    internal ComfyMonitor(Guid taskId, ProviderAccount account, CancellationToken lifetime)
    {
        this.taskId = taskId;
        this.account = account;
        stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _ = Listen(stop.Token);
    }

    internal Task Connected => ready.Task;

    internal TaskProgress? Snapshot(string remoteId)
    {
        lock (gate) return promptId == remoteId ? latest : null;
    }

    private async Task Listen(CancellationToken token)
    {
        var baseUri = new Uri(account.Profile.Endpoint);
        var address = new UriBuilder(new Uri(baseUri, $"ws?clientId={taskId:D}")) { Scheme = baseUri.Scheme == "https" ? "wss" : "ws" }.Uri;
        var buffer = new byte[Limit];
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var socket = new ClientWebSocket();
                if (account.Credential is { } value && account.Profile.Header is { } name) socket.Options.SetRequestHeader(name, value);
                try
                {
                    await socket.ConnectAsync(address, Transport, token).ConfigureAwait(false);
                    ready.TrySetResult();
                    await Receive(socket, buffer, token).ConfigureAwait(false);
                }
                catch (Exception error) when (!token.IsCancellationRequested && error is WebSocketException or HttpRequestException or IOException)
                {
                    // Progress is advisory. HTTP history remains the source of truth.
                }
                await Task.Delay(1200, token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (token.IsCancellationRequested && error is OperationCanceledException or WebSocketException or IOException) { }
        catch (ArgumentException) { }
        finally { ready.TrySetResult(); }
    }

    private async Task Receive(ClientWebSocket socket, byte[] bytes, CancellationToken token)
    {
        int length = 0;
        while (socket.State == WebSocketState.Open)
        {
            ValueWebSocketReceiveResult packet = await socket.ReceiveAsync(bytes.AsMemory(length), token).ConfigureAwait(false);
            if (packet.MessageType == WebSocketMessageType.Close) return;
            length += packet.Count;
            if (length == bytes.Length && !packet.EndOfMessage) return;
            if (!packet.EndOfMessage) continue;
            try
            {
                if (packet.MessageType == WebSocketMessageType.Text) ReadEvent(bytes.AsSpan(0, length));
                else ReadPreview(bytes.AsSpan(0, length));
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException) { }
            length = 0;
        }
    }

    private void ReadEvent(ReadOnlySpan<byte> bytes)
    {
        var message = JsonNode.Parse(bytes);
        if (message is not JsonObject obj || obj["data"] is not JsonObject data ||
            ProviderHttp.String(data["prompt_id"]) is not { Length: > 0 and <= 160 } id) return;
        var kind = ProviderHttp.String(obj["type"]);
        if (kind is not ("executing" or "execution_start" or "progress")) return;
        string? node = ProviderHttp.String(data["node"]);
        if (node?.Length > 100 || node?.Any(char.IsControl) == true) node = null;
        lock (gate)
        {
            string? preview = promptId == id ? latest?.Preview : null;
            promptId = id;
            latest = new TaskProgress(taskId, node, Number(data["value"]), Number(data["max"]), preview);
        }
    }

    private void ReadPreview(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12) return;
        int type = BinaryPrimitives.ReadInt32BigEndian(bytes);
        string? id = null;
        if (type == 4)
        {
            int metadataLength = BinaryPrimitives.ReadInt32BigEndian(bytes[4..]);
            if (metadataLength <= 0 || metadataLength >= bytes.Length - 8) return;
            var metadata = JsonNode.Parse(bytes.Slice(8, metadataLength));
            id = ProviderHttp.String(metadata?["prompt_id"]);
            bytes = bytes[(8 + metadataLength)..];
        }
        else if (type == 1) bytes = bytes[8..];
        else return;
        string? mime = bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ? "image/png" :
            bytes.StartsWith(new byte[] { 255, 216, 255 }) ? "image/jpeg" : null;
        if (mime is null) return;
        lock (gate)
        {
            if (latest is null || (id is not null && id != promptId)) return;
            latest = latest with { Preview = $"data:{mime};base64,{Convert.ToBase64String(bytes)}" };
        }
    }

    private static long? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out long count) && count is >= 0 and <= 1_000_000 ? count : null;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stop.Cancel();
        stop.Dispose();
    }
}
