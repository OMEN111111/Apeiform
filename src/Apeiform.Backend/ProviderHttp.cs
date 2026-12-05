using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Apeiform.Contracts;

namespace Apeiform.Backend;

internal sealed class ProviderHttp(ProviderAccount account)
{
    private const int JsonLimit = 64 * 1024 * 1024;
    internal const int AssetLimit = 48 * 1024 * 1024;
    internal const int VideoResultLimit = 256 * 1024 * 1024;
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Uri endpoint = new(account.Profile.Endpoint);
    internal Uri Endpoint => endpoint;

    internal async Task<JsonNode> Json(string path, HttpMethod? method = null, JsonNode? body = null, CancellationToken token = default,
        string? idempotencyKey = null)
    {
        using var content = body is null ? null : CreateJsonContent(body);
        return await ReadJson(path, method ?? HttpMethod.Get, content, token, idempotencyKey).ConfigureAwait(false);
    }

    private static ByteArrayContent CreateJsonContent(JsonNode body)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;
    }

    internal async Task<JsonNode> ReadJson(string path, HttpMethod method, HttpContent? body, CancellationToken token,
        string? idempotencyKey = null) =>
        ParseJsonResponse(await Read(path, method, body, JsonLimit, token, idempotencyKey).ConfigureAwait(false));

    internal async Task<JsonNode> TripoV3Json(string relativePath, HttpMethod? method = null, JsonNode? body = null, CancellationToken token = default)
    {
        using var content = body is null ? null : CreateJsonContent(body);
        return await TripoV3ReadJson(relativePath, method ?? HttpMethod.Get, content, token).ConfigureAwait(false);
    }

    internal async Task<JsonNode> TripoV3ReadJson(string relativePath, HttpMethod method, HttpContent? body, CancellationToken token = default) =>
        ParseJsonResponse(await ReadUri(ResolveTripoV3(relativePath), method, body, JsonLimit, token).ConfigureAwait(false));

    private static JsonNode ParseJsonResponse(byte[] bytes)
    {
        try { return JsonNode.Parse(bytes) ?? throw new JsonException(); }
        catch (JsonException) { throw new BackendException("invalid-provider-response", "The endpoint did not return a usable JSON object."); }
    }

    internal Task<byte[]> Asset(string path, CancellationToken token, int limit = AssetLimit) => Read(path, HttpMethod.Get, null, limit, token);

    internal async Task<byte[]> ResultAsset(string path, CancellationToken token, int limit = AssetLimit)
    {
        if (Uri.TryCreate(path, UriKind.Absolute, out Uri? abs) &&
            (abs.Scheme != endpoint.Scheme || abs.IdnHost != endpoint.IdnHost || abs.Port != endpoint.Port))
        {
            if (abs is not { IsAbsoluteUri: true, Scheme: "https", Port: 443, UserInfo.Length: 0, Fragment.Length: 0 } || !StorageHost(abs.IdnHost))
                throw new BackendException("provider-redirect", "The endpoint returned an unrecognized download location.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(limit > AssetLimit ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(45));
            using var download = await Client.GetAsync(abs, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            return await ReadResponse(download, limit, deadline.Token).ConfigureAwait(false);
        }
        return await Asset(path, token, limit).ConfigureAwait(false);
    }

    internal Task<byte[]> CloudAsset(string path, CancellationToken token) => Read(path, HttpMethod.Get, null, AssetLimit, token, allowSignedRedirect: true);

    internal static bool IsTencentAi3dEndpoint(Uri endpoint)
    {
        string host = endpoint.IdnHost;
        return host.Equals("ai3d.tencentcloudapi.com", StringComparison.OrdinalIgnoreCase) ||
            (host.StartsWith("ai3d.", StringComparison.OrdinalIgnoreCase) &&
             host.EndsWith(".tencentcloudapi.com", StringComparison.OrdinalIgnoreCase));
    }

    internal static (string SecretId, string SecretKey) ParseTencentCredential(string? credential)
    {
        string raw = (credential ?? "").Trim();
        if (raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            raw = raw[7..].Trim();
        if (raw.Length > 0)
        {
            string[] parts = raw.Contains(':')
                ? raw.Split(':', 2, StringSplitOptions.TrimEntries)
                : raw.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0)
                return (parts[0], parts[1]);
        }
        throw new BackendException("provider-authentication", "Tencent Cloud AI3D requires credentials in SecretId:SecretKey format.");
    }

    internal void ValidateTencentCredentialIfPresent()
    {
        if (!string.IsNullOrWhiteSpace(account.Credential))
            _ = ParseTencentCredential(account.Credential);
    }

    internal async Task<JsonNode> TencentAction(string action, JsonObject body, CancellationToken token,
        string version = "2025-05-13", string region = "ap-guangzhou")
    {
        const string service = "ai3d";
        const string contentType = "application/json; charset=utf-8";
        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(body);
        using var content = new ByteArrayContent(payloadBytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string date = DateTimeOffset.FromUnixTimeSeconds(timestamp).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        Uri target = Resolve("/");
        using var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = content };
        request.Headers.TryAddWithoutValidation("X-TC-Action", action);
        request.Headers.TryAddWithoutValidation("X-TC-Version", version);
        request.Headers.TryAddWithoutValidation("X-TC-Timestamp", timestamp.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(region))
            request.Headers.TryAddWithoutValidation("X-TC-Region", region);

        if (!endpoint.IsLoopback || !string.IsNullOrWhiteSpace(account.Credential))
        {
            var (secretId, secretKey) = ParseTencentCredential(account.Credential);
            string host = endpoint.Authority;
            string hashedPayload = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();
            string canonicalRequest = $"POST\n/\n\ncontent-type:{contentType}\nhost:{host}\nx-tc-action:{action.ToLowerInvariant()}\n\ncontent-type;host;x-tc-action\n{hashedPayload}";
            string credentialScope = $"{date}/{service}/tc3_request";
            string hashedCanonical = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest))).ToLowerInvariant();
            string stringToSign = $"TC3-HMAC-SHA256\n{timestamp}\n{credentialScope}\n{hashedCanonical}";
            byte[] kDate = HMACSHA256.HashData(Encoding.UTF8.GetBytes("TC3" + secretKey), Encoding.UTF8.GetBytes(date));
            byte[] kService = HMACSHA256.HashData(kDate, Encoding.UTF8.GetBytes(service));
            byte[] kSigning = HMACSHA256.HashData(kService, Encoding.UTF8.GetBytes("tc3_request"));
            string signature = Convert.ToHexString(HMACSHA256.HashData(kSigning, Encoding.UTF8.GetBytes(stringToSign))).ToLowerInvariant();
            string auth = $"TC3-HMAC-SHA256 Credential={secretId}/{credentialScope}, SignedHeaders=content-type;host;x-tc-action, Signature={signature}";
            request.Headers.TryAddWithoutValidation("Authorization", auth);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        byte[] bytes = await ReadResponse(response, JsonLimit, deadline.Token, account.Credential).ConfigureAwait(false);
        JsonNode parsed;
        try { parsed = JsonNode.Parse(bytes) ?? throw new JsonException(); }
        catch (JsonException) { throw new BackendException("invalid-provider-response", "The endpoint did not return a usable JSON object."); }

        if (parsed["Response"]?["Error"] is JsonObject errObj)
        {
            string? code = String(errObj["Code"]);
            string? message = String(errObj["Message"]);
            string detail = !string.IsNullOrWhiteSpace(code) && !string.IsNullOrWhiteSpace(message)
                ? $"{code}: {message}"
                : message ?? code ?? "Tencent AI3D rejected the request.";
            throw new BackendException("provider-validation", detail);
        }
        return parsed;
    }

    internal async Task Command(string path, JsonNode body, CancellationToken token)
    {
        using var content = CreateJsonContent(body);
        _ = await Read(path, HttpMethod.Post, content, 32768, token).ConfigureAwait(false);
    }

    private Task<byte[]> Read(string path, HttpMethod method, HttpContent? body, int limit, CancellationToken token,
        string? idempotencyKey = null, bool allowSignedRedirect = false) =>
        ReadUri(Resolve(path), method, body, limit, token, idempotencyKey, allowSignedRedirect);

    private async Task<byte[]> ReadUri(Uri target, HttpMethod method, HttpContent? body, int limit, CancellationToken token,
        string? idempotencyKey = null, bool allowSignedRedirect = false)
    {
        using var request = new HttpRequestMessage(method, target) { Content = body };
        if (account.Credential is { } value && account.Profile.Header is { } header && !request.Headers.TryAddWithoutValidation(header, value))
            throw ProviderRegistry.Invalid("The configured authentication header is unavailable.");
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        if (allowSignedRedirect && response.StatusCode is HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect)
        {
            Uri? signed = response.Headers.Location;
            if (signed is not { IsAbsoluteUri: true, Scheme: "https", Port: 443, UserInfo.Length: 0 } || !StorageHost(signed.IdnHost))
                throw new BackendException("provider-redirect", "Cloud storage returned an unrecognized download location.");
            // This is a new request. The provider's bearer token, headers and cookies stay on the API origin.
            using var download = await Client.GetAsync(signed, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            return await ReadResponse(download, limit, deadline.Token).ConfigureAwait(false);
        }
        return await ReadResponse(response, limit, deadline.Token, account.Credential).ConfigureAwait(false);
    }

    private static bool StorageHost(string host) => host.EndsWith(".amazonaws.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".cloudfront.net", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host, "storage.googleapis.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".storage.googleapis.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".r2.cloudflarestorage.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".aliyuncs.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".volces.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".byteimg.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".blob.core.windows.net", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".tripo3d.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".tripo3d.cn", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".tripo3d.ai", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".meshy.ai", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".myqcloud.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".tencentcos.cn", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".bcebos.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".klingai.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".kuaishou.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".kwimgs.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".runwayml.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".fal.media", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".replicate.delivery", StringComparison.OrdinalIgnoreCase);

    private static async Task<byte[]> ReadResponse(HttpResponseMessage response, int limit, CancellationToken token, string? redactCredential = null)
    {
        if (!response.IsSuccessStatusCode)
        {
            string? detail = null;
            try
            {
                await using Stream errStream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var errMem = new MemoryStream();
                var errBuf = new byte[4096];
                while (errMem.Length < 8192)
                {
                    int readBytes = await errStream.ReadAsync(errBuf.AsMemory(0, (int)Math.Min(errBuf.Length, 8192 - errMem.Length)), token).ConfigureAwait(false);
                    if (readBytes == 0) break;
                    errMem.Write(errBuf, 0, readBytes);
                }
                detail = ExtractErrorDetail(errMem.ToArray(), redactCredential);
            }
            catch { }
            throw new ProviderHttpError(response.StatusCode, detail);
        }
        if (response.Content.Headers.ContentLength > limit)
            throw new BackendException("provider-content-too-large", "The endpoint returned a file or response larger than supported.");
        await using Stream source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var destination = new MemoryStream();
        var buffer = new byte[32768];
        while (true)
        {
            int read = await source.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0) return destination.ToArray();
            if (destination.Length + read > limit)
                throw new BackendException("provider-content-too-large", "The endpoint returned a file or response larger than supported.");
            destination.Write(buffer, 0, read);
        }
    }

    private Uri Resolve(string path)
    {
        if (!Uri.TryCreate(endpoint, path, out Uri? target) || target.Scheme != endpoint.Scheme ||
            target.IdnHost != endpoint.IdnHost || target.Port != endpoint.Port ||
            target.UserInfo.Length != 0 || target.Fragment.Length != 0 ||
            !target.AbsolutePath.StartsWith(endpoint.AbsolutePath, StringComparison.Ordinal))
            throw new BackendException("invalid-provider-url", "The request must stay within the configured service URL.");
        return target;
    }

    internal Uri ResolveTripoV3(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.StartsWith('/') || relativePath.Contains('\\') ||
            relativePath.Contains(':') || relativePath.Contains('#') || relativePath.Any(char.IsControl) ||
            relativePath.Split('/', '?').Contains(".."))
            throw new BackendException("invalid-provider-url", "The request must stay within the configured service URL.");

        Uri baseUri;
        if (endpoint.IsLoopback)
        {
            baseUri = endpoint;
        }
        else if (endpoint.Scheme == Uri.UriSchemeHttps)
        {
            string host = endpoint.IdnHost;
            if (host.Equals("tripo3d.ai", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".tripo3d.ai", StringComparison.OrdinalIgnoreCase))
                baseUri = new Uri("https://openapi.tripo3d.ai/v3/");
            else if (host.Equals("tripo3d.com", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".tripo3d.com", StringComparison.OrdinalIgnoreCase) ||
                     host.Equals("tripo3d.cn", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".tripo3d.cn", StringComparison.OrdinalIgnoreCase))
                baseUri = new Uri("https://openapi.tripo3d.com/v3/");
            else
                throw new BackendException("invalid-provider-url", "The request must stay within the configured service URL.");
        }
        else
        {
            throw new BackendException("invalid-provider-url", "The request must stay within the configured service URL.");
        }

        if (!Uri.TryCreate(baseUri, relativePath, out Uri? target) || target.Scheme != baseUri.Scheme ||
            target.IdnHost != baseUri.IdnHost || target.Port != baseUri.Port ||
            target.UserInfo.Length != 0 || target.Fragment.Length != 0 ||
            !target.AbsolutePath.StartsWith(baseUri.AbsolutePath, StringComparison.Ordinal))
            throw new BackendException("invalid-provider-url", "The request must stay within the configured service URL.");
        return target;
    }

    internal static string? String(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out string? text) ? text : null;

    internal static string RequiredString(JsonNode? node) => String(node) is { Length: > 0 } text
        ? text : throw new BackendException("invalid-provider-response", "The endpoint omitted a required value.");

    private static string? ExtractErrorDetail(byte[] bytes, string? redactCredential)
    {
        if (bytes.Length == 0) return null;
        string? rawDetail = null;
        try
        {
            if (JsonNode.Parse(bytes) is JsonObject obj)
            {
                JsonObject? nested = obj["error"] as JsonObject;
                string? code = String(nested?["code"]) ?? String(obj["code"]);
                string? message = String(nested?["message"]) ?? String(nested?["detail"])
                    ?? String(obj["message"]) ?? String(obj["detail"]);
                if (!string.IsNullOrWhiteSpace(code) && !string.IsNullOrWhiteSpace(message))
                    rawDetail = $"{code}: {message}";
                else if (!string.IsNullOrWhiteSpace(message))
                    rawDetail = message;
                else if (!string.IsNullOrWhiteSpace(code))
                    rawDetail = code;
            }
        }
        catch (JsonException) { }

        if (rawDetail is null)
        {
            string plain = Encoding.UTF8.GetString(bytes).Trim();
            if (plain.Length == 0 || plain.StartsWith('<')) return null;
            rawDetail = plain;
        }

        if (!string.IsNullOrEmpty(redactCredential))
        {
            rawDetail = rawDetail.Replace(redactCredential, "[redacted]", StringComparison.Ordinal);
            string bare = redactCredential.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && redactCredential.Length > 7
                ? redactCredential[7..].Trim()
                : redactCredential;
            if (bare.Length > 0)
                rawDetail = rawDetail.Replace(bare, "[redacted]", StringComparison.Ordinal);
            if (bare.Contains(':'))
            {
                foreach (string part in bare.Split(':', StringSplitOptions.TrimEntries))
                {
                    if (part.Length >= 6)
                        rawDetail = rawDetail.Replace(part, "[redacted]", StringComparison.Ordinal);
                }
            }
        }

        var cleaned = new StringBuilder(Math.Min(rawDetail.Length, 300));
        bool prevSpace = false;
        foreach (char ch in rawDetail)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace && cleaned.Length > 0)
                {
                    cleaned.Append(' ');
                    prevSpace = true;
                }
            }
            else if (!char.IsControl(ch))
            {
                cleaned.Append(ch);
                prevSpace = false;
            }
            if (cleaned.Length >= 284) break;
        }
        string result = cleaned.ToString().Trim();
        if (result.Length == 0) return null;
        return result.Length > 280 ? result[..277] + "..." : result;
    }

    private static string WithDetail(string message, ProviderHttpError error) =>
        string.IsNullOrWhiteSpace(error.Detail) ? message : $"{message} ({error.Detail})";

    internal static BackendException RequestError(Exception error) => error switch
    {
        ProviderHttpError { Status: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } err =>
            new BackendException("provider-authentication", WithDetail("The endpoint refused the account's authorization.", err)),
        ProviderHttpError { Status: HttpStatusCode.TooManyRequests } err =>
            new BackendException("rate-limit", WithDetail("The endpoint reported a rate limit.", err)),
        ProviderHttpError { Status: HttpStatusCode.PaymentRequired } err =>
            new BackendException("balance-insufficient", WithDetail("The endpoint reported that the account cannot pay for the request.", err)),
        ProviderHttpError { Status: HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity } err =>
            new BackendException("provider-validation", WithDetail("The endpoint rejected the submitted parameters.", err)),
        ProviderHttpError { Status: HttpStatusCode.NotFound } err =>
            new BackendException("provider-not-found", WithDetail("The endpoint or selected model was not found or is not activated on this account.", err)),
        ProviderHttpError { Status: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError } err =>
            new BackendException("provider-validation", WithDetail("The endpoint rejected the request.", err)),
        ProviderHttpError { Status: >= HttpStatusCode.InternalServerError } err =>
            new BackendException("provider-server-error", WithDetail("The provider service returned an error.", err)),
        ProviderHttpError { Status: >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest } err =>
            new BackendException("provider-redirect", WithDetail("The endpoint redirected the request. Check the configured base URL.", err)),
        BackendException known => known,
        _ => new BackendException("network-offline", "The service could not be reached or did not respond in time.")
    };
}

internal sealed class ProviderHttpError(HttpStatusCode status, string? detail = null) : Exception
{
    internal HttpStatusCode Status { get; } = status;
    internal string? Detail { get; } = detail;
}

internal sealed record ProviderAsset(string Extension, byte[] Bytes);
internal sealed record ProviderOutputItem(ProviderAsset? Asset, string? SourceNode = null, string? Label = null, int? OutputIndex = null, string? Error = null);
internal sealed record ProviderResult(bool Pending, ProviderAsset[] Assets, decimal? ActualCost = null, string? Error = null,
    bool Cancelled = false, TaskProgress? Progress = null, ProviderOutputItem[]? Items = null);
internal sealed record ProviderSource(string Extension, string Kind, byte[] Bytes);
