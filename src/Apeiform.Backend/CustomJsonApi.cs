using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Apeiform.Contracts;

namespace Apeiform.Backend;

internal sealed partial class CustomJsonApi(ProviderHttp http, JsonApiMapping mapping)
{
    private static readonly Dictionary<string, (string K1, string K2, string K4)> RatioSizes = new(StringComparer.Ordinal)
    {
        ["1:1"] = ("1024x1024", "2048x2048", "4096x4096"),
        ["16:9"] = ("1280x720", "2560x1440", "3840x2160"),
        ["9:16"] = ("720x1280", "1440x2560", "2160x3840"),
        ["4:3"] = ("1152x864", "2304x1728", "3456x2592"),
        ["3:4"] = ("864x1152", "1728x2304", "2592x3456"),
        ["3:2"] = ("1248x832", "2496x1664", "3744x2496"),
        ["2:3"] = ("832x1248", "1664x2496", "2496x3744"),
        ["21:9"] = ("1536x640", "3072x1280", "4096x1728"),
    };

    [GeneratedRegex(@"^\d+x\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex PixelSizePattern();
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

    private static readonly (string HostSuffix, DiscoveredModel[] Models)[] KnownCatalogs =
    [
        ("tripo3d.ai", [
            new("v3.0-20250812", "Tripo v3.0 (H3.0)"),
            new("v2.5-20250123", "Tripo v2.5"),
            new("v2.0-20240919", "Tripo v2.0"),
            new("Turbo-v1.0-20250506", "Tripo Turbo v1.0"),
        ]),
        ("meshy.ai", [
            new("meshy-5", "Meshy 5"),
            new("meshy-4", "Meshy 4"),
            new("latest", "Meshy Latest"),
        ]),
    ];

    private static DiscoveredModel[] KnownCatalogFor(Uri endpoint)
    {
        string host = endpoint.IdnHost;
        foreach (var (suffix, models) in KnownCatalogs)
        {
            if (host.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))
                return models;
        }
        return [];
    }

    private static DiscoveredModel[] ExtractModels(JsonNode response, string preferredPointer)
    {
        JsonArray? items = At(response, preferredPointer) as JsonArray
            ?? response as JsonArray
            ?? At(response, "/data") as JsonArray
            ?? At(response, "/models") as JsonArray;
        if (items is null)
            throw new BackendException("invalid-provider-response", "The model list did not match its configured JSON path.");
        return items.Select(item =>
        {
            if (item is JsonObject obj)
            {
                string rawId = ProviderHttp.String(obj["id"])
                    ?? ProviderHttp.String(obj["model"])
                    ?? ProviderHttp.String(obj["name"]) ?? "";
                string cleanId = rawId.StartsWith("models/", StringComparison.Ordinal) ? rawId[7..] : rawId;
                string label = ProviderHttp.String(obj["display_name"])
                    ?? ProviderHttp.String(obj["displayName"])
                    ?? (obj["id"] is not null ? ProviderHttp.String(obj["name"]) : null)
                    ?? cleanId;
                return new DiscoveredModel(cleanId, string.IsNullOrWhiteSpace(label) ? cleanId : label);
            }
            string scalar = ProviderHttp.String(item) ?? "";
            string cleanScalar = scalar.StartsWith("models/", StringComparison.Ordinal) ? scalar[7..] : scalar;
            return new DiscoveredModel(cleanScalar, cleanScalar);
        })
        .Where(item => item.Id.Length is > 0 and <= 160 && item.Name.Length <= 160 && !item.Id.Any(char.IsControl))
        .DistinctBy(item => item.Id).Take(128).ToArray();
    }

    internal async Task<ProviderDiagnostic> Diagnose(CancellationToken token)
    {
        DiscoveredModel[] catalog = KnownCatalogFor(http.Endpoint);
        if (mapping.ModelsPath is null && mapping.BalancePath is null && catalog.Length == 0)
        {
            foreach (string probe in new[] { "models", "v1/models" })
            {
                try
                {
                    var probeResp = await http.Json(probe, token: token).ConfigureAwait(false);
                    var probed = ExtractModels(probeResp, mapping.ModelListPath ?? "/data");
                    return new(true, null, probed, null);
                }
                catch (ProviderHttpError err) when (err.Status is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed)
                {
                }
            }
            throw new BackendException("diagnostic-unavailable", "Set an official read-only model-list or balance route to test this connection.");
        }

        DiscoveredModel[] models = [];
        if (mapping.ModelsPath is { } modelsPath)
        {
            var response = await http.Json(modelsPath, token: token).ConfigureAwait(false);
            models = ExtractModels(response, mapping.ModelListPath!);
        }
        ProviderBalance? balance = null;
        if (mapping.BalancePath is { } balancePath)
        {
            var response = await http.Json(balancePath, token: token).ConfigureAwait(false);
            if (At(response, mapping.BalanceValuePath!) is JsonValue value && value.TryGetValue<decimal>(out decimal amount))
                balance = new(amount, mapping.Currency!, DateTimeOffset.UtcNow, mapping.LowBalanceThreshold is decimal threshold && amount < threshold);
            else throw new BackendException("invalid-provider-response", "The balance response did not match the configured numeric field.");
        }
        if (models.Length == 0 && mapping.ModelsPath is null && catalog.Length == 0)
        {
            try
            {
                var probeResp = await http.Json("models", token: token).ConfigureAwait(false);
                models = ExtractModels(probeResp, mapping.ModelListPath ?? "/data");
            }
            catch (ProviderHttpError)
            {
            }
            catch (BackendException ex) when (ex.Code == "invalid-provider-response")
            {
            }
        }
        if (models.Length == 0 && catalog.Length > 0)
            models = catalog;
        return new(true, null, models, balance);
    }

    internal static JsonObject? ParseParameters(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (text.Length > 16384)
            throw new BackendException("invalid-task-settings", "The generator parameters exceed 16 KB.");
        try
        {
            if (JsonNode.Parse(text) is JsonObject parameters && SafeTemplate(parameters)) return parameters;
        }
        catch (JsonException) { }
        throw new BackendException("invalid-task-settings", "The generator parameters must be a valid JSON object without credential fields.");
    }

    internal static string? ResolveOutputExtension(string? parametersText, string configuredExtension)
    {
        string lower = configuredExtension.ToLowerInvariant();
        var parameters = ParseParameters(parametersText);
        if (parameters is null) return null;
        if (lower is ".png" or ".jpg" or ".jpeg" or ".webp" &&
            ProviderHttp.String(parameters["outputFormat"]) is { Length: > 0 } imgFmt)
        {
            return imgFmt.Trim().ToLowerInvariant() switch
            {
                "png" => ".png",
                "jpeg" or "jpg" => ".jpeg",
                "webp" => ".webp",
                _ => null,
            };
        }
        if (lower is ".glb" or ".obj" or ".fbx" or ".usdz" or ".stl")
        {
            string? mFmt = ProviderHttp.String(parameters["targetFormat"]) ?? ProviderHttp.String(parameters["outputFormat"]);
            if (!string.IsNullOrWhiteSpace(mFmt))
            {
                return mFmt.Trim().ToLowerInvariant() switch
                {
                    "glb" or ".glb" => ".glb",
                    "obj" or ".obj" => ".obj",
                    "fbx" or ".fbx" => ".fbx",
                    "usdz" or ".usdz" => ".usdz",
                    "stl" or ".stl" => ".stl",
                    _ => null,
                };
            }
        }
        return null;
    }

    private static string? ResolveSize(string? size, string? aspectRatio)
    {
        string? cleanSize = string.IsNullOrWhiteSpace(size) ? null : size.Trim();
        string? cleanRatio = string.IsNullOrWhiteSpace(aspectRatio) ? null : aspectRatio.Trim();
        if (cleanSize is not null && PixelSizePattern().IsMatch(cleanSize)) return cleanSize;
        if (cleanRatio is not null && RatioSizes.TryGetValue(cleanRatio, out var tier) &&
            (cleanSize is null || cleanSize is "1K" or "2K" or "4K"))
        {
            return cleanSize switch
            {
                "2K" => tier.K2,
                "4K" => tier.K4,
                _ => tier.K1,
            };
        }
        return cleanSize;
    }

    private static JsonValue ParseDefaultValue(string text)
    {
        if (string.Equals(text, "true", StringComparison.Ordinal)) return JsonValue.Create(true);
        if (string.Equals(text, "false", StringComparison.Ordinal)) return JsonValue.Create(false);
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long number))
            return JsonValue.Create(number);
        return JsonValue.Create(text);
    }

    private static string MimeTypeFor(string extension) => extension.Trim().ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".mp3" => "audio/mpeg",
        ".wav" => "audio/wav",
        ".glb" => "model/gltf-binary",
        _ => "application/octet-stream",
    };

    private static string ToDataUri(ProviderSource asset) =>
        $"data:{MimeTypeFor(asset.Extension)};base64,{Convert.ToBase64String(asset.Bytes)}";

    internal static readonly string[] TripoSupportedViews = ["front", "left", "back", "right"];

    internal static string ResolveModelTaskType(string? parametersText)
    {
        if (ParseParameters(parametersText) is not { } parameters) return "text_to_model";
        string? taskType = ProviderHttp.String(parameters["taskType"])?.Trim();
        bool multiView = parameters["multiView"] is JsonValue mvVal && mvVal.TryGetValue<bool>(out bool mv) && mv;
        if (string.Equals(taskType, "multiview_to_model", StringComparison.OrdinalIgnoreCase) ||
            (string.Equals(taskType, "image_to_model", StringComparison.OrdinalIgnoreCase) && multiView))
            return "multiview_to_model";
        if (string.Equals(taskType, "image_to_model", StringComparison.OrdinalIgnoreCase))
            return "image_to_model";
        if (string.IsNullOrEmpty(taskType) || string.Equals(taskType, "generate", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(taskType, "text_to_model", StringComparison.OrdinalIgnoreCase))
            return "text_to_model";
        return taskType;
    }

    internal static bool IsTripoProfile(ProviderProfile profile)
    {
        if (profile.Kind != "json-api" || profile.Api is null) return false;
        return Uri.TryCreate(profile.Endpoint, UriKind.Absolute, out Uri? endpoint) && IsTripoApi(endpoint, profile.Api);
    }

    internal static bool IsTripoApi(Uri endpoint, JsonApiMapping mapping)
    {
        string host = endpoint.IdnHost;
        if (host.Equals("tripo3d.ai", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".tripo3d.ai", StringComparison.OrdinalIgnoreCase))
            return true;
        return endpoint.IsLoopback &&
            string.Equals(mapping.SubmitPath, "task", StringComparison.Ordinal) &&
            string.Equals(mapping.JobIdPath, "/data/task_id", StringComparison.Ordinal) &&
            mapping.RequestTemplate.Contains("model_version", StringComparison.Ordinal);
    }

    private static string TripoFileType(string extension) => extension.Trim().ToLowerInvariant() switch
    {
        ".png" => "png",
        ".webp" => "webp",
        _ => "jpg",
    };

    internal static FrozenInput[] FilterModelInputs(GeneratorSettings settings, ProviderProfile? profile, FrozenInput[] inputs)
    {
        if (!string.Equals(settings.Category, "model", StringComparison.Ordinal)) return inputs;
        if (profile is not null && ProviderRegistry.IsWorkflow(profile.Kind)) return inputs;

        static bool IsImageInput(FrozenInput input) =>
            (input.AssetId.HasValue || input.DependencyTaskId.HasValue) &&
            (input.AssetKind is null or "image" or "mask");

        string mode = ResolveModelTaskType(settings.Parameters);
        if (mode == "text_to_model")
        {
            if (inputs.Any(IsImageInput))
                throw new BackendException("invalid-selection", "Current 3D task type is Text to 3D and cannot use image or multi-view references. Switch task type to Image to 3D (and check Multi-view generation for multi-view input).");
            var texts = inputs.Where(i => i.Text is not null).ToArray();
            if (!texts.Any(i => i.TextRole != "negative"))
                throw new BackendException("invalid-selection", "Text to 3D requires a text prompt. Switch task type to Image to 3D to generate from images.");
            return texts;
        }
        if (mode == "image_to_model")
        {
            var nonImages = inputs.Where(i => !IsImageInput(i)).ToArray();
            var images = inputs.Where(IsImageInput).ToArray();
            if (images.Length == 0)
                throw new BackendException("invalid-selection", "Image to 3D requires a reference image or multi-view node.");
            FrozenInput chosen = images.FirstOrDefault(i => string.Equals(i.Slot, "front", StringComparison.Ordinal)) ?? images[0];
            return [.. nonImages, chosen];
        }
        if (mode == "multiview_to_model")
        {
            var nonImages = inputs.Where(i => !IsImageInput(i)).ToArray();
            var images = inputs.Where(IsImageInput).ToArray();
            if (images.Length == 0)
                throw new BackendException("invalid-selection", "Multi-view 3D requires reference images or a multi-view node.");
            if (profile is not null && IsTripoProfile(profile))
            {
                var slotted = images.Where(i => !string.IsNullOrEmpty(i.Slot)).ToArray();
                var supportedBySlot = new Dictionary<string, FrozenInput>(StringComparer.Ordinal);
                foreach (var item in slotted)
                {
                    if (TripoSupportedViews.Contains(item.Slot!, StringComparer.Ordinal) && !supportedBySlot.ContainsKey(item.Slot!))
                        supportedBySlot[item.Slot!] = item;
                }
                var unslotted = images.Where(i => string.IsNullOrEmpty(i.Slot)).ToArray();
                var kept = new List<FrozenInput>(4);
                foreach (string view in TripoSupportedViews)
                {
                    if (supportedBySlot.TryGetValue(view, out var match))
                        kept.Add(match);
                }
                foreach (var extra in unslotted)
                {
                    if (kept.Count >= 4) break;
                    kept.Add(extra);
                }
                if (kept.Count < 2 || (slotted.Length > 0 && !supportedBySlot.ContainsKey("front")))
                    throw new BackendException("invalid-selection", "Tripo multi-view 3D requires at least 2 supported views (front/left/back/right), including front.");
                return [.. nonImages, .. kept];
            }
            return inputs;
        }
        return inputs;
    }

    internal async Task<JsonObject> PrepareAsync(GenerationTask task, Func<FrozenInput, CancellationToken, ProviderSource> open, CancellationToken token)
    {
        if (!IsTripoApi(http.Endpoint, mapping))
            return Prepare(task, open, token);
        string mode = ResolveModelTaskType(task.Settings.Parameters);
        if (mode is not ("image_to_model" or "multiview_to_model"))
            return Prepare(task, open, token);

        JsonObject request = PrepareCore(task, open, requireMappedAssets: false, token);
        request.Remove("prompt");

        var assets = task.Inputs.Where(i => i.AssetId.HasValue).ToArray();
        long inputBytes = 0;

        async Task<(ProviderSource Source, string FileToken)> UploadAsync(FrozenInput input)
        {
            var src = open(input, token);
            if ((inputBytes += src.Bytes.Length) > ProviderHttp.AssetLimit)
                throw new BackendException("input-too-large", "Use each file placeholder once and keep total reference data within 48 MiB.");
            string fileToken = await UploadTripoImageAsync(src, token).ConfigureAwait(false);
            return (src, fileToken);
        }

        if (mode == "image_to_model")
        {
            if (assets.Length == 0)
                throw new BackendException("invalid-selection", "Image to 3D requires a reference image or multi-view node.");
            FrozenInput picked = assets.FirstOrDefault(i => string.Equals(i.Slot, "front", StringComparison.Ordinal)) ?? assets[0];
            var (src, fileToken) = await UploadAsync(picked).ConfigureAwait(false);
            request["type"] = "image_to_model";
            request["file"] = new JsonObject
            {
                ["type"] = TripoFileType(src.Extension),
                ["file_token"] = fileToken,
            };
            return request;
        }

        var slotInputs = new FrozenInput?[4];
        var unslotted = new Queue<FrozenInput>();
        foreach (var item in assets)
        {
            if (!string.IsNullOrEmpty(item.Slot))
            {
                int slotIdx = Array.IndexOf(TripoSupportedViews, item.Slot);
                if (slotIdx >= 0 && slotInputs[slotIdx] is null)
                    slotInputs[slotIdx] = item;
            }
            else
            {
                unslotted.Enqueue(item);
            }
        }
        for (int i = 0; i < 4 && unslotted.Count > 0; i++)
        {
            if (slotInputs[i] is null)
                slotInputs[i] = unslotted.Dequeue();
        }

        int filledCount = slotInputs.Count(s => s is not null);
        if (slotInputs[0] is null || filledCount < 2)
            throw new BackendException("invalid-selection", "Tripo multi-view 3D requires at least 2 supported views (front/left/back/right), including front.");

        var files = new JsonArray();
        for (int i = 0; i < 4; i++)
        {
            if (slotInputs[i] is null)
            {
                files.Add(new JsonObject { ["type"] = "jpg" });
                continue;
            }
            var (src, fileToken) = await UploadAsync(slotInputs[i]!).ConfigureAwait(false);
            files.Add(new JsonObject
            {
                ["type"] = TripoFileType(src.Extension),
                ["file_token"] = fileToken,
            });
        }
        request["type"] = "multiview_to_model";
        request["files"] = files;
        return request;
    }

    private async Task<string> UploadTripoImageAsync(ProviderSource src, CancellationToken token)
    {
        using var form = new MultipartFormDataContent();
        using var fileContent = new ByteArrayContent(src.Bytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(MimeTypeFor(src.Extension));
        form.Add(fileContent, "file", $"input.{TripoFileType(src.Extension)}");
        JsonNode uploadResp = await http.ReadJson("upload", HttpMethod.Post, form, token).ConfigureAwait(false);
        if (uploadResp is JsonObject uo && uo["code"] is JsonValue codeVal && codeVal.TryGetValue<long>(out long code) && code != 0)
            throw new BackendException("provider-validation", ProviderHttp.String(uo["message"]) ?? "Tripo upload failed.");
        string? fileToken = ProviderHttp.String(At(uploadResp, "/data/image_token")) ?? ProviderHttp.String(At(uploadResp, "/data/file_token"));
        if (string.IsNullOrWhiteSpace(fileToken))
            throw new BackendException("invalid-provider-response", "The Tripo upload response did not return a file token.");
        return fileToken;
    }

    internal JsonObject Prepare(GenerationTask task, Func<FrozenInput, CancellationToken, ProviderSource> open, CancellationToken token) =>
        PrepareCore(task, open, requireMappedAssets: true, token);

    private JsonObject PrepareCore(GenerationTask task, Func<FrozenInput, CancellationToken, ProviderSource> open, bool requireMappedAssets, CancellationToken token)
    {
        var values = new Dictionary<string, JsonNode>(StringComparer.Ordinal)
        {
            ["{{model}}"] = JsonValue.Create(task.Settings.Model!),
            ["{{count}}"] = JsonValue.Create(task.Settings.Count),
            ["{{requestId}}"] = JsonValue.Create(task.TaskId.ToString("D"))
        };
        string[] positiveText = task.Inputs.Where(input => input.Text is not null && input.TextRole != "negative").Select(input => input.Text!).ToArray();
        string[] negativeText = task.Inputs.Where(input => input.Text is not null && input.TextRole == "negative").Select(input => input.Text!).ToArray();
        if (positiveText.Length > 0) values["{{prompt}}"] = JsonValue.Create(string.Join("\n", positiveText));
        if (negativeText.Length > 0) values["{{negativePrompt}}"] = JsonValue.Create(string.Join("\n", negativeText));

        if (ParseParameters(task.Settings.Parameters) is { } parameters)
        {
            string? aspectRatio = ProviderHttp.String(parameters["aspectRatio"]);
            string? size = ResolveSize(ProviderHttp.String(parameters["size"]), aspectRatio);
            if (!string.IsNullOrWhiteSpace(size)) values["{{size}}"] = JsonValue.Create(size);
            if (!string.IsNullOrWhiteSpace(aspectRatio)) values["{{aspectRatio}}"] = JsonValue.Create(aspectRatio.Trim());
            if (ProviderHttp.String(parameters["outputFormat"]) is { Length: > 0 } outputFormat)
                values["{{outputFormat}}"] = JsonValue.Create(outputFormat.Trim().ToLowerInvariant());
            if (ProviderHttp.String(parameters["quality"]) is { Length: > 0 } quality)
                values["{{quality}}"] = JsonValue.Create(quality.Trim());
            if (parameters["seed"] is JsonValue seedVal && seedVal.TryGetValue<long>(out long seed))
                values["{{seed}}"] = JsonValue.Create(seed);
            if (parameters["watermark"] is JsonValue wmVal && wmVal.TryGetValue<bool>(out bool watermark))
                values["{{watermark}}"] = JsonValue.Create(watermark);
            string? resolvedTaskType = string.Equals(task.Settings.Category, "model", StringComparison.Ordinal)
                ? ResolveModelTaskType(task.Settings.Parameters)
                : ProviderHttp.String(parameters["taskType"])?.Trim();
            if (!string.IsNullOrWhiteSpace(resolvedTaskType) &&
                !string.Equals(resolvedTaskType, "generate", StringComparison.OrdinalIgnoreCase))
                values["{{taskType}}"] = JsonValue.Create(resolvedTaskType);
            if (parameters["texture"] is JsonValue texVal && texVal.TryGetValue<bool>(out bool textureEnabled))
                values["{{texture}}"] = JsonValue.Create(textureEnabled);
            if (ProviderHttp.String(parameters["topology"]) is { Length: > 0 } topology)
                values["{{topology}}"] = JsonValue.Create(topology.Trim());
            if (parameters["faceLimit"] is JsonValue faceVal && faceVal.TryGetValue<long>(out long faceLimit) && faceLimit > 0)
                values["{{faceLimit}}"] = JsonValue.Create(faceLimit);
            if (ProviderHttp.String(parameters["targetFormat"]) is { Length: > 0 } targetFormat)
                values["{{targetFormat}}"] = JsonValue.Create(targetFormat.Trim().ToLowerInvariant());
        }

        var template = ParseTemplate(mapping.RequestTemplate);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var assets = task.Inputs.Where(input => input.AssetId.HasValue).ToArray();
        var loadedAssets = new Dictionary<int, ProviderSource>();
        var mappedAssetIndices = new HashSet<int>();
        long inputBytes = 0;

        ProviderSource LoadAsset(int index)
        {
            if (!mappedAssetIndices.Add(index) || loadedAssets.ContainsKey(index))
                throw new BackendException("input-too-large", "Use each file placeholder once and keep total reference data within 48 MiB.");
            var asset = open(assets[index - 1], token);
            if ((inputBytes += asset.Bytes.Length) > ProviderHttp.AssetLimit)
                throw new BackendException("input-too-large", "Use each file placeholder once and keep total reference data within 48 MiB.");
            loadedAssets[index] = asset;
            return asset;
        }

        bool TryExpand(JsonNode? node, out JsonNode? result)
        {
            if (node is JsonObject obj)
            {
                var expanded = new JsonObject();
                foreach (var (key, child) in obj)
                {
                    if (TryExpand(child, out JsonNode? expandedChild))
                        expanded[key] = expandedChild;
                }
                result = expanded;
                return true;
            }
            if (node is JsonArray list)
            {
                var expanded = new JsonArray();
                foreach (var item in list)
                {
                    if (TryExpand(item, out JsonNode? expandedItem))
                        expanded.Add(expandedItem);
                }
                result = expanded;
                return true;
            }
            if (ProviderHttp.String(node) is not { } raw || !raw.StartsWith("{{", StringComparison.Ordinal) || !raw.EndsWith("}}", StringComparison.Ordinal))
            {
                result = node?.DeepClone();
                return true;
            }

            string inner = raw[2..^2];
            int pipe = inner.IndexOf('|');
            string baseName = pipe >= 0 ? inner[..pipe] : inner;
            string? defaultText = pipe >= 0 ? inner[(pipe + 1)..] : null;
            string keyName = "{{" + baseName + "}}";
            bool first = used.Add(keyName);

            if (values.TryGetValue(keyName, out JsonNode? value))
            {
                result = value.DeepClone();
                return true;
            }
            if (baseName == "prompt" && assets.Length > 0)
            {
                if (defaultText is not null)
                {
                    result = ParseDefaultValue(defaultText);
                    return true;
                }
                result = null;
                return false;
            }
            if (baseName is "size" or "aspectRatio" or "outputFormat" or "quality" or "seed" or "watermark" or "negativePrompt" or
                "taskType" or "texture" or "topology" or "faceLimit" or "targetFormat")
            {
                if (defaultText is not null)
                {
                    result = ParseDefaultValue(defaultText);
                    return true;
                }
                result = null;
                return false;
            }
            if (defaultText is null)
            {
                if (baseName is "image" or "images" or "assets")
                {
                    if (assets.Length == 0)
                    {
                        result = null;
                        return false;
                    }
                    if (!first)
                        throw new BackendException("input-too-large", "Use each file placeholder once and keep total reference data within 48 MiB.");
                    if (baseName == "image" && assets.Length == 1)
                    {
                        result = JsonValue.Create(ToDataUri(LoadAsset(1)));
                        return true;
                    }
                    var arr = new JsonArray();
                    bool asUri = baseName != "assets";
                    for (int i = 1; i <= assets.Length; i++)
                    {
                        var loaded = LoadAsset(i);
                        arr.Add(JsonValue.Create(asUri ? ToDataUri(loaded) : Convert.ToBase64String(loaded.Bytes)));
                    }
                    result = arr;
                    return true;
                }

                bool optionalAsset = baseName.EndsWith('?');
                string cleanName = optionalAsset ? baseName[..^1] : baseName;
                bool isAssetUri = cleanName.StartsWith("assetUri:", StringComparison.Ordinal);
                bool isAssetRaw = !isAssetUri && cleanName.StartsWith("asset:", StringComparison.Ordinal);
                if (isAssetUri || isAssetRaw)
                {
                    string numPart = cleanName[(isAssetUri ? 9 : 6)..];
                    if (int.TryParse(numPart, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index >= 1)
                    {
                        if (index <= assets.Length)
                        {
                            if (!first)
                                throw new BackendException("input-too-large", "Use each file placeholder once and keep total reference data within 48 MiB.");
                            var asset = LoadAsset(index);
                            result = JsonValue.Create(isAssetUri ? ToDataUri(asset) : Convert.ToBase64String(asset.Bytes));
                            return true;
                        }
                        if (optionalAsset)
                        {
                            result = null;
                            return false;
                        }
                    }
                }
            }
            throw new BackendException("api-input-missing", "The template references an unavailable input or parameter.");
        }

        _ = TryExpand(template, out JsonNode? expandedRoot);
        var request = (JsonObject)expandedRoot!;

        // Override matching top-level literal keys in existing templates when user explicitly supplied parameters.
        (string Placeholder, string Field)[] overrides =
        [
            ("{{size}}", "size"),
            ("{{aspectRatio}}", "aspect_ratio"),
            ("{{outputFormat}}", "output_format"),
            ("{{quality}}", "quality"),
            ("{{seed}}", "seed"),
            ("{{watermark}}", "watermark"),
            ("{{negativePrompt}}", "negative_prompt"),
            ("{{taskType}}", "type"),
            ("{{texture}}", "texture"),
            ("{{topology}}", "topology"),
            ("{{faceLimit}}", "face_limit"),
            ("{{targetFormat}}", "format"),
        ];
        foreach (var (placeholder, field) in overrides)
        {
            if (!used.Contains(placeholder) && values.TryGetValue(placeholder, out JsonNode? val) && request.ContainsKey(field))
                request[field] = val.DeepClone();
        }

        if (string.Equals(task.Settings.Category, "image", StringComparison.Ordinal) &&
            assets.Length > 0 && mappedAssetIndices.Count == 0 &&
            !request.ContainsKey("image") && !request.ContainsKey("images"))
        {
            if (assets.Length == 1)
            {
                request["image"] = JsonValue.Create(ToDataUri(LoadAsset(1)));
            }
            else
            {
                var arr = new JsonArray();
                for (int i = 1; i <= assets.Length; i++)
                    arr.Add(JsonValue.Create(ToDataUri(LoadAsset(i))));
                request["image"] = arr;
            }
        }

        if (requireMappedAssets && ((positiveText.Length != 0 && !used.Contains("{{prompt}}")) ||
            Enumerable.Range(1, assets.Length).Any(index => !mappedAssetIndices.Contains(index))))
            throw new BackendException("api-input-unmapped", "Map all selected inputs to the request template.");
        return request;
    }

    internal async Task<(string? Id, ProviderResult? Result)> Submit(JsonObject body, CancellationToken token, string? extensionOverride = null)
    {
        JsonNode response;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                response = await http.Json(mapping.SubmitPath, HttpMethod.Post, body, token).ConfigureAwait(false);
                break;
            }
            catch (ProviderHttpError err) when (attempt < 2 && err.Status is HttpStatusCode.NotFound or HttpStatusCode.TooManyRequests)
            {
                await Task.Delay(800 * (attempt + 1), token).ConfigureAwait(false);
            }
        }
        return mapping.JobIdPath is null
            ? (null, await GetResults(response, token, extensionOverride).ConfigureAwait(false))
            : (ProviderHttp.RequiredString(At(response, mapping.JobIdPath)), null);
    }

    internal async Task<ProviderResult> Poll(string id, CancellationToken token, string? extensionOverride = null)
    {
        var response = await http.Json(FillJobRoute(mapping.StatusPath!, id), token: token).ConfigureAwait(false);
        string state = ProviderHttp.RequiredString(At(response, mapping.StatePath!));
        if (state == mapping.FailureState) return new(false, [], ActualCost(response), "provider-execution-failed");
        return state == mapping.SuccessState ? await GetResults(response, token, extensionOverride).ConfigureAwait(false) : new(true, []);
    }

    internal async Task<bool> Cancel(string id, CancellationToken token)
    {
        if (mapping.CancelPath is null) return false;
        await http.Command(FillJobRoute(mapping.CancelPath, id), new JsonObject(), token).ConfigureAwait(false);
        return true;
    }

    internal bool CanCancel => mapping.CancelPath is not null;

    private async Task<ProviderResult> GetResults(JsonNode response, CancellationToken token, string? extensionOverride = null)
    {
        JsonNode? result = At(response, mapping.ResultPath);
        var values = result is JsonArray list ? list.ToArray() : new[] { result };
        if (values.Length > 8)
            throw new BackendException("provider-output-count", "The endpoint returned more than eight outputs.");
        string extension = extensionOverride ?? mapping.ResultExtension;
        var files = new List<ProviderAsset>();
        foreach (var item in values)
        {
            string? encoded = ProviderHttp.String(item is JsonObject file ? file[mapping.ResultDataKey ?? "base64"] : item);
            string? url = item is JsonObject value ? ResolveResultUrl(value, mapping.ResultUrlKey ?? "url") : null;
            if (encoded is null && url is null) continue;
            byte[] bytes;
            if (encoded is not null)
            {
                try { bytes = Convert.FromBase64String(encoded); }
                catch (FormatException) { throw new BackendException("invalid-provider-response", "The result is not a valid base64 file."); }
                if (bytes.Length > ProviderHttp.AssetLimit) throw new BackendException("provider-content-too-large", "The result exceeds 48 MiB.");
            }
            else bytes = await http.ResultAsset(url!, token).ConfigureAwait(false);
            files.Add(new ProviderAsset(extension, bytes));
            if (files.Sum(file => (long)file.Bytes.Length) > ProviderHttp.AssetLimit)
                throw new BackendException("provider-content-too-large", "The combined results exceed 48 MiB.");
        }
        return new(false, [.. files], ActualCost(response));
    }

    private decimal? ActualCost(JsonNode response) => mapping.ActualCostPath is { } path && At(response, path) is JsonValue value &&
        value.TryGetValue<decimal>(out var amount) && amount >= 0 ? amount : null;

    private static string? ResolveResultUrl(JsonObject value, string keySpec)
    {
        foreach (string rawKey in keySpec.Split(','))
        {
            string key = rawKey.Trim();
            if (key.Length > 0 && ProviderHttp.String(value[key]) is { Length: > 0 } url)
                return url;
        }
        return null;
    }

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
