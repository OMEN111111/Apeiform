using System.Text.Json;
using System.Text.Json.Nodes;
using Apeiform.Contracts;

namespace Apeiform.Backend;

internal sealed class CustomJsonApi(ProviderHttp http, JsonApiMapping mapping)
{
    internal static void Validate(JsonApiMapping? api)
    {
        if (api is null || !Route(api.SubmitPath) || !Pointer(api.ResultPath) || !ExtensionAllowed(api.ResultExtension) ||
            (api.ModelsPath is not null && (!Route(api.ModelsPath) || !Pointer(api.ModelListPath))) ||
            (api.ActualCostPath is not null && (!Pointer(api.ActualCostPath) || !CurrencyCode(api.Currency))) ||
            (api.BalancePath is not null && (!Route(api.BalancePath) || !Pointer(api.BalanceValuePath) || !CurrencyCode(api.Currency))) ||
            api.LowBalanceThreshold < 0 || api.ResultDataKey is { Length: > 100 } || api.ResultUrlKey is { Length: > 100 })
            throw ProviderRegistry.Invalid("Configure a request route, JSON result path, supported extension and any optional discovery or cost mappings.");
        if (api.JobIdPath is not null && (!Pointer(api.JobIdPath) || !JobRoute(api.StatusPath) || !Pointer(api.StatePath) ||
            string.IsNullOrEmpty(api.SuccessState) || string.IsNullOrEmpty(api.FailureState) || api.SuccessState == api.FailureState ||
            (api.CancelPath is not null && !JobRoute(api.CancelPath))))
            throw ProviderRegistry.Invalid("Configure the complete asynchronous job mapping.");
        if (api.JobIdPath is null && (api.StatusPath is not null || api.CancelPath is not null))
            throw ProviderRegistry.Invalid("Asynchronous status and cancellation require a job ID mapping.");
        _ = ParseTemplate(api.RequestTemplate);
    }

    private static JsonObject ParseTemplate(string text)
    {
        if (text is not { Length: > 0 and <= 65536 }) throw ProviderRegistry.Invalid("Enter a JSON object request template up to 64 KB.");
        try
        {
            if (JsonNode.Parse(text) is JsonObject template && SafeTemplate(template)) return template;
        }
        catch (JsonException) { }
        throw ProviderRegistry.Invalid("The request template must be a JSON object without embedded authentication fields.");
    }

    private static bool SafeTemplate(JsonNode? node) => node switch
    {
        JsonObject obj => obj.All(field => !ComfyWorkflow.IsCredentialField(field.Key) && SafeTemplate(field.Value)),
        JsonArray array => array.All(SafeTemplate),
        _ => true
    };

    internal async Task<ProviderDiagnostic> Diagnose(CancellationToken token)
    {
        if (mapping.ModelsPath is null && mapping.BalancePath is null)
            throw new BackendException("diagnostic-unavailable", "Set an official read-only model-list or balance route to test this connection.");
        DiscoveredModel[] models = [];
        if (mapping.ModelsPath is { } modelsPath)
        {
            var response = await http.Json(modelsPath, token: token).ConfigureAwait(false);
            if (At(response, mapping.ModelListPath!) is not JsonArray items)
                throw new BackendException("invalid-provider-response", "The model list did not match its configured JSON path.");
            models = items.Select(item => item is JsonObject obj
                ? new DiscoveredModel(ProviderHttp.String(obj["id"]) ?? "", ProviderHttp.String(obj["name"]) ?? ProviderHttp.String(obj["id"]) ?? "")
                : new DiscoveredModel(ProviderHttp.String(item) ?? "", ProviderHttp.String(item) ?? ""))
                .Where(item => item.Id.Length is > 0 and <= 160 && item.Name.Length <= 160 && !item.Id.Any(char.IsControl))
                .DistinctBy(item => item.Id).Take(128).ToArray();
        }
        ProviderBalance? balance = null;
        if (mapping.BalancePath is { } balancePath)
        {
            var response = await http.Json(balancePath, token: token).ConfigureAwait(false);
            if (At(response, mapping.BalanceValuePath!) is JsonValue value && value.TryGetValue<decimal>(out decimal amount))
                balance = new(amount, mapping.Currency!, DateTimeOffset.UtcNow, mapping.LowBalanceThreshold is decimal threshold && amount < threshold);
            else throw new BackendException("invalid-provider-response", "The balance response did not match the configured numeric field.");
        }
        return new(true, null, models, balance);
    }

    internal JsonObject Prepare(GenerationTask task, Func<FrozenInput, CancellationToken, ProviderSource> open, CancellationToken token)
    {
        var values = new Dictionary<string, JsonNode>(StringComparer.Ordinal)
        {
            ["{{model}}"] = JsonValue.Create(task.Settings.Model!),
            ["{{count}}"] = JsonValue.Create(task.Settings.Count),
            ["{{requestId}}"] = JsonValue.Create(task.TaskId.ToString("D"))
        };
        string[] text = task.Inputs.Where(input => input.Text is not null).Select(input => input.Text!).ToArray();
        if (text.Length > 0) values["{{prompt}}"] = JsonValue.Create(string.Join("\n", text));
        var template = ParseTemplate(mapping.RequestTemplate);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var assets = task.Inputs.Where(input => input.AssetId.HasValue).ToArray();
        long inputBytes = 0;
        JsonNode? Expand(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                var expanded = new JsonObject();
                foreach (var (key, child) in obj) expanded[key] = Expand(child);
                return expanded;
            }
            if (node is JsonArray list) return new JsonArray(list.Select(Expand).ToArray());
            if (ProviderHttp.String(node) is not { } keyName || !keyName.StartsWith("{{", StringComparison.Ordinal) || !keyName.EndsWith("}}", StringComparison.Ordinal))
                return node?.DeepClone();
            bool first = used.Add(keyName);
            if (values.TryGetValue(keyName, out JsonNode? value)) return value.DeepClone();
            if (keyName.StartsWith("{{asset:", StringComparison.Ordinal) && int.TryParse(keyName.AsSpan(8, keyName.Length - 10), out int index) &&
                index >= 1 && index <= assets.Length)
            {
                var asset = open(assets[index - 1], token);
                if (!first || (inputBytes += asset.Bytes.Length) > ProviderHttp.AssetLimit)
                    throw new BackendException("input-too-large", "Use each file placeholder once and keep total reference data within 48 MiB.");
                return JsonValue.Create(Convert.ToBase64String(asset.Bytes));
            }
            throw new BackendException("api-input-missing", "The template references an unavailable input or parameter.");
        }
        var request = (JsonObject)Expand(template)!;
        if ((text.Length != 0 && !used.Contains("{{prompt}}")) ||
            Enumerable.Range(1, assets.Length).Any(index => !used.Contains($"{{{{asset:{index}}}}}")))
            throw new BackendException("api-input-unmapped", "Map all selected inputs to the request template.");
        return request;
    }

    internal async Task<(string? Id, ProviderResult? Result)> Submit(JsonObject body, CancellationToken token)
    {
        var response = await http.Json(mapping.SubmitPath, HttpMethod.Post, body, token).ConfigureAwait(false);
        return mapping.JobIdPath is null
            ? (null, await GetResults(response, token).ConfigureAwait(false))
            : (ProviderHttp.RequiredString(At(response, mapping.JobIdPath)), null);
    }

    internal async Task<ProviderResult> Poll(string id, CancellationToken token)
    {
        var response = await http.Json(FillJobRoute(mapping.StatusPath!, id), token: token).ConfigureAwait(false);
        string state = ProviderHttp.RequiredString(At(response, mapping.StatePath!));
        if (state == mapping.FailureState) return new(false, [], ActualCost(response), "provider-execution-failed");
        return state == mapping.SuccessState ? await GetResults(response, token).ConfigureAwait(false) : new(true, []);
    }

    internal async Task<bool> Cancel(string id, CancellationToken token)
    {
        if (mapping.CancelPath is null) return false;
        await http.Command(FillJobRoute(mapping.CancelPath, id), new JsonObject(), token).ConfigureAwait(false);
        return true;
    }

    internal bool CanCancel => mapping.CancelPath is not null;

    private async Task<ProviderResult> GetResults(JsonNode response, CancellationToken token)
    {
        JsonNode? result = At(response, mapping.ResultPath);
        var values = result is JsonArray list ? list.ToArray() : new[] { result };
        if (values.Length > 8)
            throw new BackendException("provider-output-count", "The endpoint returned more than eight outputs.");
        var files = new List<ProviderAsset>();
        foreach (var item in values)
        {
            string? encoded = ProviderHttp.String(item is JsonObject file ? file[mapping.ResultDataKey ?? "base64"] : item);
            string? url = item is JsonObject value ? ProviderHttp.String(value[mapping.ResultUrlKey ?? "url"]) : null;
            if (encoded is null && url is null) continue;
            byte[] bytes;
            if (url is not null) bytes = await http.Asset(url, token).ConfigureAwait(false);
            else
            {
                try { bytes = Convert.FromBase64String(encoded!); }
                catch (FormatException) { throw new BackendException("invalid-provider-response", "The result is not a valid base64 file."); }
                if (bytes.Length > ProviderHttp.AssetLimit) throw new BackendException("provider-content-too-large", "The result exceeds 48 MiB.");
            }
            files.Add(new ProviderAsset(mapping.ResultExtension, bytes));
            if (files.Sum(file => (long)file.Bytes.Length) > ProviderHttp.AssetLimit)
                throw new BackendException("provider-content-too-large", "The combined results exceed 48 MiB.");
        }
        return new(false, [.. files], ActualCost(response));
    }

    private decimal? ActualCost(JsonNode response) => mapping.ActualCostPath is { } path && At(response, path) is JsonValue value &&
        value.TryGetValue<decimal>(out var amount) && amount >= 0 ? amount : null;

    private static JsonNode? At(JsonNode? node, string pointer)
    {
        foreach (string part in pointer.Split('/').Skip(1))
        {
            string key = part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            node = node switch
            {
                JsonObject obj => obj[key],
                JsonArray array when int.TryParse(key, out int index) && index >= 0 && index < array.Count => array[index],
                _ => null
            };
        }
        return node;
    }

    private static bool Pointer(string? path) => path is { Length: <= 256 } && (path.Length == 0 || path.StartsWith('/'));
    private static bool Route(string? path) => path is { Length: > 0 and <= 512 } && path[0] != '/' && !path.Contains('\\') &&
        !path.Contains(':') && !path.Contains('#') && !path.Any(char.IsControl) && !path.Split('/', '?').Contains("..");
    private static bool JobRoute(string? path) => Route(path) && path!.Contains("{jobId}", StringComparison.Ordinal);
    private static string FillJobRoute(string path, string id) => path.Replace("{jobId}", Uri.EscapeDataString(id), StringComparison.Ordinal);
    internal static bool CurrencyCode(string? currency) => currency is { Length: 3 } && currency.All(c => c is >= 'A' and <= 'Z');
    internal static bool ExtensionAllowed(string? extension) => extension?.ToLowerInvariant() is
        ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".tiff" or ".bmp" or ".glb" or ".obj" or ".fbx" or ".stl" or ".usd" or ".usdz" or
        ".mp4" or ".webm" or ".mov" or ".mkv" or ".avi" or ".wav" or ".mp3" or ".flac";
}
