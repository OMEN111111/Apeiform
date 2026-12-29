using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Apeiform.Backend;
using Apeiform.Backend.Mcp;
using Apeiform.Contracts;

namespace Apeiform.Mcp;

/// <summary>
/// Standalone local-only stdio MCP server for Apeiform.
/// - Strictly stdio JSON-RPC 2.0 transport; opens ZERO network sockets or ports.
/// - Reads short-lived session token from process environment (`APEIFORM_MCP_TOKEN`) once at startup,
///   clears it from process env immediately, and authenticates every IPC frame to `Apeiform.Backend`
///   over the current-user-only Named Pipe with HMAC-SHA256 + monotonic sequence.
/// - Never writes tokens to disk, never accepts tokens on command line, never logs secrets.
/// </summary>
public static class Program
{
    private const string EnvTokenKey = "APEIFORM_MCP_TOKEN";
    private const string EnvDataDirKey = "APEIFORM_MCP_DATA_DIR";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<int> Main(string[] args)
    {
        // Reject any attempt to pass tokens via command line arguments.
        foreach (string arg in args)
        {
            if (arg.Contains("token", StringComparison.OrdinalIgnoreCase) ||
                arg.Contains("secret", StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine("Apeiform.Mcp: tokens must never be passed on the command line.");
                return 2;
            }
        }

        Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        string? rawToken = Environment.GetEnvironmentVariable(EnvTokenKey);
        string? dataDir = Environment.GetEnvironmentVariable(EnvDataDirKey);

        // Immediately clear secret token from process environment so child/diagnostic inspection cannot read it.
        Environment.SetEnvironmentVariable(EnvTokenKey, null);

        string tokenId = string.Empty;
        byte[] secretKey = [];
        bool hasAuth = McpAuthManager.TryParseCompositeToken(rawToken, out tokenId, out secretKey);
        rawToken = null;

        if (string.IsNullOrWhiteSpace(dataDir))
        {
            dataDir = File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.txt"))
                ? Path.Combine(AppContext.BaseDirectory, "UserData")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Apeiform");
        }

        BackendClient? client = hasAuth
            ? BackendClient.CreateMcpClient(dataDir, tokenId, secretKey)
            : null;
        if (secretKey.Length > 0)
            CryptographicOperations.ZeroMemory(secretKey);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        try
        {
            await RunStdioLoopAsync(Console.In, Console.Out, client, cts.Token).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        finally
        {
            if (client is not null)
                await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static async Task RunStdioLoopAsync(TextReader input, TextWriter output, BackendClient? client, CancellationToken ct)
    {
        var writeLock = new SemaphoreSlim(1, 1);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line = await input.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                    break;
                string trimmed = line.Trim();
                if (trimmed.Length == 0)
                    continue;
                if (!trimmed.StartsWith('{'))
                    continue;

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(trimmed, new JsonDocumentOptions { MaxDepth = 32 });
                }
                catch (JsonException)
                {
                    await WriteResponseAsync(output, writeLock, null, null, new { code = -32700, message = "Parse error" }, ct).ConfigureAwait(false);
                    continue;
                }

                using (doc)
                {
                    JsonElement root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                        continue;

                    bool hasId = root.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind != JsonValueKind.Null;
                    string? method = root.TryGetProperty("method", out JsonElement methodEl) && methodEl.ValueKind == JsonValueKind.String
                        ? methodEl.GetString()
                        : null;
                    JsonElement parameters = root.TryGetProperty("params", out JsonElement pEl) ? pEl : default;

                    if (string.IsNullOrWhiteSpace(method))
                        continue;

                    // Notifications have no id and expect no reply.
                    if (!hasId)
                        continue;

                    JsonElement idClone = idEl.Clone();
                    (object? result, object? error) = await DispatchAsync(method, parameters, client, ct).ConfigureAwait(false);
                    await WriteResponseAsync(output, writeLock, idClone, result, error, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            writeLock.Dispose();
        }
    }

    private static async Task<(object? Result, object? Error)> DispatchAsync(
        string method,
        JsonElement parameters,
        BackendClient? client,
        CancellationToken ct)
    {
        switch (method)
        {
            case "initialize":
            {
                string requestedVersion = parameters.ValueKind == JsonValueKind.Object &&
                    parameters.TryGetProperty("protocolVersion", out JsonElement pv) &&
                    pv.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(pv.GetString())
                    ? pv.GetString()!
                    : "2024-11-05";
                string version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.6.7";
                return (new
                {
                    protocolVersion = requestedVersion,
                    capabilities = new
                    {
                        tools = new { listChanged = false },
                    },
                    serverInfo = new
                    {
                        name = "apeiform",
                        title = "Apeiform Canvas & Manifest MCP",
                        version,
                    },
                    instructions = "Use apeiform_* tools to inspect and build canvas nodes, edges, workflow templates, and Manifest items for the bound Apeiform project. Confirmation gates can only be approved by the user in Apeiform desktop UI.",
                }, null);
            }

            case "ping":
                return (new { }, null);

            case "resources/list":
                return (new { resources = Array.Empty<object>() }, null);

            case "resources/templates/list":
                return (new { resourceTemplates = Array.Empty<object>() }, null);

            case "prompts/list":
                return (new { prompts = Array.Empty<object>() }, null);

            case "tools/list":
            {
                object[] tools = McpToolCatalog.All.Select(t => (object)new
                {
                    name = t.Name,
                    description = t.Description,
                    inputSchema = t.InputSchema,
                    annotations = new
                    {
                        readOnlyHint = string.Equals(t.DefaultRiskLevel, "L0", StringComparison.OrdinalIgnoreCase),
                        destructiveHint = string.Equals(t.DefaultRiskLevel, "L2", StringComparison.OrdinalIgnoreCase),
                        idempotentHint = string.Equals(t.DefaultRiskLevel, "L0", StringComparison.OrdinalIgnoreCase),
                        openWorldHint = false,
                    },
                }).ToArray();
                return (new { tools }, null);
            }

            case "tools/call":
            {
                if (parameters.ValueKind != JsonValueKind.Object ||
                    !parameters.TryGetProperty("name", out JsonElement nameEl) ||
                    nameEl.ValueKind != JsonValueKind.String)
                {
                    return (null, new { code = -32602, message = "tools/call requires string parameter 'name'." });
                }

                string toolName = nameEl.GetString()!.Trim();
                JsonElement toolArgs = parameters.TryGetProperty("arguments", out JsonElement argsEl) && argsEl.ValueKind == JsonValueKind.Object
                    ? argsEl.Clone()
                    : EmptyObject;

                // Client-side pre-validation using the exact same authoritative schema validator.
                McpValidationResult valid = McpToolCatalog.Validate(toolName, toolArgs);
                if (!valid.Valid)
                    return (ToolError(valid.ErrorCode ?? "mcp_invalid_schema", valid.ErrorMessage ?? "Invalid arguments."), null);

                if (client is null)
                    return (ToolError("mcp_auth_missing", "Apeiform MCP 缺少有效的短期会话令牌（APEIFORM_MCP_TOKEN），请通过 Apeiform 会话面板启动或检查设置页 MCP 开关。"), null);

                try
                {
                    McpToolCallResponse resp = await client.CallAsync<McpToolCallResponse>(
                        "mcp.callTool",
                        new McpToolCallRequest(toolName, toolArgs),
                        ct).ConfigureAwait(false);

                    if (!resp.Ok)
                        return (ToolError(resp.ErrorCode ?? "mcp_tool_failed", resp.ErrorMessage ?? "Tool call failed."), null);

                    string text = resp.Result is JsonElement res
                        ? JsonSerializer.Serialize(res, Json)
                        : "{}";
                    return (new
                    {
                        content = new object[] { new { type = "text", text } },
                        isError = false,
                    }, null);
                }
                catch (BackendException ex)
                {
                    return (ToolError(ex.Code, ex.Message), null);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return (ToolError("mcp_transport_error", $"连接 Apeiform 后台服务失败：{ex.GetType().Name}"), null);
                }
            }

            default:
                return (null, new { code = -32601, message = $"Method not found: {method}" });
        }
    }

    private static object ToolError(string code, string message) => new
    {
        content = new object[]
        {
            new
            {
                type = "text",
                text = JsonSerializer.Serialize(new { ok = false, errorCode = code, errorMessage = message }, Json),
            },
        },
        isError = true,
    };

    private static async Task WriteResponseAsync(
        TextWriter output,
        SemaphoreSlim writeLock,
        JsonElement? id,
        object? result,
        object? error,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            if (id is JsonElement idEl)
                idEl.WriteTo(writer);
            else
                writer.WriteNullValue();

            if (error is not null)
            {
                writer.WritePropertyName("error");
                JsonSerializer.Serialize(writer, error, Json);
            }
            else
            {
                writer.WritePropertyName("result");
                JsonSerializer.Serialize(writer, result ?? new { }, Json);
            }
            writer.WriteEndObject();
        }

        string line = Encoding.UTF8.GetString(ms.ToArray());
        await writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await output.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();
}
