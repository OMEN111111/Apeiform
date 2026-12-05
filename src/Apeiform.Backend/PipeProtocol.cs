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
}

internal sealed record WireRequest(int Version, Guid RequestId, string Method, JsonElement? Payload = null);

internal sealed record WireError(string Code, string Message, bool Retryable = false);

internal sealed record WireResponse(int Version, Guid RequestId, JsonElement? Result = null, WireError? Error = null)
{
    internal static WireResponse Success(Guid requestId, object? value) =>
        new(PipeProtocol.Version, requestId, JsonSerializer.SerializeToElement(value, PipeProtocol.Json));

    internal static WireResponse Failure(Guid requestId, string code, string message, bool retryable = false) =>
        new(PipeProtocol.Version, requestId, Error: new WireError(code, message, retryable));
}
