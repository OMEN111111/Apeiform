using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Apeiform.Backend.Blender;

/// <summary>
/// Loopback-only TCP client speaking the official Blender Lab MCP add-on wire protocol
/// (`addon/blender_mcp_addon/mcp_to_blender_server.py`: null-byte-delimited JSON requests).
/// Strictly refuses any non-loopback host to prevent remote unauthenticated code execution.
/// </summary>
public static class BlenderMcpBridgeClient
{
    public sealed record BridgeResponse(
        bool Ok,
        JsonElement? Result,
        string? StdOut,
        string? StdErr,
        string? ErrorMessage);

    public static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;
        string clean = host.Trim();
        if (string.Equals(clean, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        return IPAddress.TryParse(clean, out IPAddress? ip) && IPAddress.IsLoopback(ip);
    }

    public static string NormalizeLoopbackHost(string? host)
    {
        string clean = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        if (!IsLoopbackHost(clean))
            throw new BackendException("blender_non_loopback_forbidden", "Blender MCP 桥接仅允许连接本机回环地址（127.0.0.1 / localhost），禁止连接远端主机。");
        return clean;
    }

    public static int NormalizePort(int? port)
    {
        int p = port ?? 9876;
        if (p is < 1024 or > 65535)
            throw new BackendException("blender_invalid_port", "Blender MCP 桥接端口必须在 1024..65535 之间。");
        return p;
    }

    public static async Task<bool> ProbeReachableAsync(string host, int port, CancellationToken ct = default)
    {
        if (!IsLoopbackHost(host) || port is < 1024 or > 65535)
            return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(600));
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static async Task<BridgeResponse> ExecuteCodeAsync(
        string host,
        int port,
        string code,
        bool strictJson = true,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        string safeHost = NormalizeLoopbackHost(host);
        int safePort = NormalizePort(port);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(45));

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(safeHost, safePort, cts.Token).ConfigureAwait(false);
            using NetworkStream stream = client.GetStream();

            string payload = JsonSerializer.Serialize(new
            {
                type = "execute",
                code,
                strict_json = strictJson,
            });
            byte[] reqBytes = Encoding.UTF8.GetBytes(payload + "\0");
            await stream.WriteAsync(reqBytes, cts.Token).ConfigureAwait(false);
            await stream.FlushAsync(cts.Token).ConfigureAwait(false);

            using var ms = new MemoryStream();
            byte[] buf = new byte[16384];
            while (true)
            {
                int read = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false);
                if (read <= 0)
                    break;
                int zeroIdx = Array.IndexOf(buf, (byte)0, 0, read);
                if (zeroIdx >= 0)
                {
                    if (zeroIdx > 0)
                        ms.Write(buf, 0, zeroIdx);
                    break;
                }
                ms.Write(buf, 0, read);
                if (ms.Length > 16 * 1024 * 1024)
                    return new BridgeResponse(false, null, null, null, "Blender MCP 响应体积超过 16 MiB 上限。");
            }

            if (ms.Length == 0)
                return new BridgeResponse(false, null, null, null, "Blender MCP 桥接返回空响应。");

            using JsonDocument doc = JsonDocument.Parse(ms.ToArray());
            JsonElement root = doc.RootElement;
            string status = root.TryGetProperty("status", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String
                ? stEl.GetString() ?? "error"
                : "error";
            string? stdout = root.TryGetProperty("stdout", out JsonElement outEl) && outEl.ValueKind == JsonValueKind.String
                ? outEl.GetString()
                : null;
            string? stderr = root.TryGetProperty("stderr", out JsonElement errEl) && errEl.ValueKind == JsonValueKind.String
                ? errEl.GetString()
                : null;
            string? message = root.TryGetProperty("message", out JsonElement msgEl) && msgEl.ValueKind == JsonValueKind.String
                ? msgEl.GetString()
                : null;
            JsonElement? result = root.TryGetProperty("result", out JsonElement resEl)
                ? resEl.Clone()
                : null;

            return new BridgeResponse(
                Ok: string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase),
                Result: result,
                StdOut: stdout,
                StdErr: stderr,
                ErrorMessage: message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new BridgeResponse(false, null, null, null,
                $"连接本机 Blender MCP 桥接 ({safeHost}:{safePort}) 超时（注意：客户端等待超时不会撤销或中断已在交互式 Blender 进程中开始执行的 Python 代码）。");
        }
        catch (Exception ex) when (ex is SocketException or IOException or JsonException)
        {
            return new BridgeResponse(false, null, null, null, $"无法连接本机 Blender MCP 桥接 ({safeHost}:{safePort})：{ex.Message}");
        }
    }
}
