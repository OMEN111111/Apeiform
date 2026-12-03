using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Apeiform.Contracts;

namespace Apeiform.Backend;

internal sealed class ProviderHttp(ProviderAccount account)
{
    private const int JsonLimit = 64 * 1024 * 1024;
    internal const int AssetLimit = 48 * 1024 * 1024;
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
        string? idempotencyKey = null) =>
        await ReadJson(path, method ?? HttpMethod.Get, body is null ? null : JsonContent.Create(body), token, idempotencyKey).ConfigureAwait(false);

    internal async Task<JsonNode> ReadJson(string path, HttpMethod method, HttpContent? body, CancellationToken token,
        string? idempotencyKey = null)
    {
        byte[] bytes = await Read(path, method, body, JsonLimit, token, idempotencyKey).ConfigureAwait(false);
        try { return JsonNode.Parse(bytes) ?? throw new JsonException(); }
        catch (JsonException) { throw new BackendException("invalid-provider-response", "The endpoint did not return a usable JSON object."); }
    }

    internal Task<byte[]> Asset(string path, CancellationToken token) => Read(path, HttpMethod.Get, null, AssetLimit, token);

    internal async Task<byte[]> ResultAsset(string path, CancellationToken token)
    {
        if (Uri.TryCreate(path, UriKind.Absolute, out Uri? abs) &&
            (abs.Scheme != endpoint.Scheme || abs.IdnHost != endpoint.IdnHost || abs.Port != endpoint.Port))
        {
            if (abs is not { IsAbsoluteUri: true, Scheme: "https", Port: 443, UserInfo.Length: 0, Fragment.Length: 0 } || !StorageHost(abs.IdnHost))
                throw new BackendException("provider-redirect", "The endpoint returned an unrecognized download location.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            using var download = await Client.GetAsync(abs, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            return await ReadResponse(download, AssetLimit, deadline.Token).ConfigureAwait(false);
        }
        return await Asset(path, token).ConfigureAwait(false);
    }

    internal Task<byte[]> CloudAsset(string path, CancellationToken token) => Read(path, HttpMethod.Get, null, AssetLimit, token, allowSignedRedirect: true);

    internal async Task Command(string path, JsonNode body, CancellationToken token) =>
        _ = await Read(path, HttpMethod.Post, JsonContent.Create(body), 32768, token).ConfigureAwait(false);

    private async Task<byte[]> Read(string path, HttpMethod method, HttpContent? body, int limit, CancellationToken token,
        string? idempotencyKey = null, bool allowSignedRedirect = false)
    {
        using var request = new HttpRequestMessage(method, Resolve(path)) { Content = body };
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
        return await ReadResponse(response, limit, deadline.Token).ConfigureAwait(false);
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
        host.EndsWith(".tripo3d.ai", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".meshy.ai", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".bcebos.com", StringComparison.OrdinalIgnoreCase);

    private static async Task<byte[]> ReadResponse(HttpResponseMessage response, int limit, CancellationToken token)
    {
        if (!response.IsSuccessStatusCode)
            throw new ProviderHttpError(response.StatusCode);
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

    internal static string? String(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out string? text) ? text : null;

    internal static string RequiredString(JsonNode? node) => String(node) is { Length: > 0 } text
        ? text : throw new BackendException("invalid-provider-response", "The endpoint omitted a required value.");

    internal static BackendException RequestError(Exception error) => error switch
    {
        ProviderHttpError { Status: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } =>
            new BackendException("provider-authentication", "The endpoint refused the account's authorization."),
        ProviderHttpError { Status: HttpStatusCode.TooManyRequests } =>
            new BackendException("rate-limit", "The endpoint reported a rate limit."),
        ProviderHttpError { Status: HttpStatusCode.PaymentRequired } =>
            new BackendException("balance-insufficient", "The endpoint reported that the account cannot pay for the request."),
        ProviderHttpError { Status: HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity } =>
            new BackendException("provider-validation", "The endpoint rejected the submitted parameters."),
        ProviderHttpError { Status: HttpStatusCode.NotFound } =>
            new BackendException("provider-not-found", "The endpoint or selected model was not found or is not activated on this account."),
        ProviderHttpError { Status: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError } =>
            new BackendException("provider-validation", "The endpoint rejected the request."),
        ProviderHttpError { Status: >= HttpStatusCode.InternalServerError } =>
            new BackendException("provider-server-error", "The provider service returned an error."),
        ProviderHttpError { Status: >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest } =>
            new BackendException("provider-redirect", "The endpoint redirected the request. Check the configured base URL."),
        BackendException known => known,
        _ => new BackendException("network-offline", "The service could not be reached or did not respond in time.")
    };
}

internal sealed class ProviderHttpError(HttpStatusCode status) : Exception
{
    internal HttpStatusCode Status { get; } = status;
}

internal sealed record ProviderAsset(string Extension, byte[] Bytes);
internal sealed record ProviderOutputItem(ProviderAsset? Asset, string? SourceNode = null, string? Label = null, int? OutputIndex = null, string? Error = null);
internal sealed record ProviderResult(bool Pending, ProviderAsset[] Assets, decimal? ActualCost = null, string? Error = null,
    bool Cancelled = false, TaskProgress? Progress = null, ProviderOutputItem[]? Items = null);
internal sealed record ProviderSource(string Extension, string Kind, byte[] Bytes);
