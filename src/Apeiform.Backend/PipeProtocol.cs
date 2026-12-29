using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Apeiform.Backend;

internal static class PipeProtocol
{
    internal const int Version = 3;
    internal const int MaximumFrameBytes = 16 * 1024 * 1024;
    internal const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 32
    };

    internal static string DataDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    internal static string PipeName(string dataDirectory)
    {
        var path = DataDirectory(dataDirectory);
        if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
        return $"apeiform-v{Version}-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..32];
    }

    internal static byte[] Encode<T>(T message)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        if (bytes.Length > MaximumFrameBytes) throw new InvalidDataException("The IPC frame is too large.");
        return bytes;
    }

    internal static async Task WriteAsync(Stream stream, byte[] bytes, CancellationToken token)
    {
        byte[] header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(bytes, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    internal static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token)
    {
        byte[] header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaximumFrameBytes) throw new InvalidDataException("Invalid IPC frame size.");
        byte[] bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new JsonException("An IPC object is required.");
    }
    internal static string ComputeUiProof(byte[] uiAuthKey, int version, Guid requestId, long uiSequence, string method, JsonElement? payload)
    {
        byte[] payloadBytes = payload is JsonElement elem
            ? JsonSerializer.SerializeToUtf8Bytes(elem, Json)
            : [];
        string payloadHash = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));
        byte[] canonical = Encoding.UTF8.GetBytes($"v{version}|{requestId:N}|{uiSequence}|{method}|{payloadHash}");
        byte[] mac = HMACSHA256.HashData(uiAuthKey, canonical);
        return Convert.ToBase64String(mac);
    }

    internal static bool VerifyUiProof(byte[]? uiAuthKey, WireRequest request)
    {
        if (uiAuthKey is not { Length: 32 } ||
            string.IsNullOrWhiteSpace(request.UiProof) ||
            request.RequestId == Guid.Empty ||
            request.UiSequence is not long seq ||
            seq <= 0)
        {
            return false;
        }
        byte[] provided;
        try { provided = Convert.FromBase64String(request.UiProof); }
        catch (FormatException) { return false; }
        if (provided.Length != 32)
            return false;
        byte[] payloadBytes = request.Payload is JsonElement elem
            ? JsonSerializer.SerializeToUtf8Bytes(elem, Json)
            : [];
        string payloadHash = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));
        byte[] canonical = Encoding.UTF8.GetBytes($"v{request.Version}|{request.RequestId:N}|{seq}|{request.Method}|{payloadHash}");
        byte[] expected = HMACSHA256.HashData(uiAuthKey, canonical);
        return CryptographicOperations.FixedTimeEquals(provided, expected);
    }

    internal static string ComputeMcpProof(ReadOnlySpan<byte> mcpSecretKey, int version, Guid requestId, string tokenId, long mcpSequence, string method, JsonElement? payload)
    {
        byte[] payloadBytes = payload is JsonElement elem
            ? JsonSerializer.SerializeToUtf8Bytes(elem, Json)
            : [];
        string payloadHash = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));
        byte[] canonical = Encoding.UTF8.GetBytes($"mcp-v{version}|{requestId:N}|{tokenId}|{mcpSequence}|{method}|{payloadHash}");
        byte[] mac = HMACSHA256.HashData(mcpSecretKey, canonical);
        return Convert.ToBase64String(mac);
    }

    internal static bool VerifyMcpProof(ReadOnlySpan<byte> mcpSecretKey, string expectedTokenId, WireRequest request)
    {
        if (mcpSecretKey.Length != 32 ||
            string.IsNullOrWhiteSpace(expectedTokenId) ||
            !string.Equals(request.McpTokenId, expectedTokenId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(request.McpProof) ||
            request.RequestId == Guid.Empty ||
            request.McpSequence is not long seq ||
            seq <= 0)
        {
            return false;
        }
        byte[] provided;
        try { provided = Convert.FromBase64String(request.McpProof); }
        catch (FormatException) { return false; }
        if (provided.Length != 32)
            return false;
        byte[] payloadBytes = request.Payload is JsonElement elem
            ? JsonSerializer.SerializeToUtf8Bytes(elem, Json)
            : [];
        string payloadHash = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));
        byte[] canonical = Encoding.UTF8.GetBytes($"mcp-v{request.Version}|{request.RequestId:N}|{expectedTokenId}|{seq}|{request.Method}|{payloadHash}");
        byte[] expected = HMACSHA256.HashData(mcpSecretKey, canonical);
        return CryptographicOperations.FixedTimeEquals(provided, expected);
    }
}

internal sealed record WireRequest(
    int Version,
    Guid RequestId,
    string Method,
    JsonElement? Payload = null,
    string? UiProof = null,
    long? UiSequence = null,
    string? McpTokenId = null,
    string? McpProof = null,
    long? McpSequence = null);

internal sealed record WireError(string Code, string Message, bool Retryable = false);

internal sealed record WireResponse(int Version, Guid RequestId, JsonElement? Result = null, WireError? Error = null)
{
    internal static WireResponse Success(Guid requestId, object? value) =>
        new(PipeProtocol.Version, requestId, JsonSerializer.SerializeToElement(value, PipeProtocol.Json));

    internal static WireResponse Failure(Guid requestId, string code, string message, bool retryable = false) =>
        new(PipeProtocol.Version, requestId, Error: new WireError(code, message, retryable));
}
