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

    private static readonly DiscoveredModel[] TripoCatalog =
    [
        new("v3.0-20250812", "Tripo v3.0 (H3.0)"),
        new("v2.5-20250123", "Tripo v2.5"),
        new("v2.0-20240919", "Tripo v2.0"),
        new("Turbo-v1.0-20250506", "Tripo Turbo v1.0"),
    ];

    private static readonly (string HostSuffix, DiscoveredModel[] Models)[] KnownCatalogs =
    [
        ("tripo3d.ai", TripoCatalog),
        ("tripo3d.com", TripoCatalog),
        ("tripo3d.cn", TripoCatalog),
        ("ai3d.tencentcloudapi.com", [
            new("hunyuan-3d-pro-3.1", "混元 3D Pro 3.1"),
            new("hunyuan-3d-pro-3.0", "混元 3D Pro 3.0"),
            new("hunyuan-3d-rapid", "混元 3D 极速版 (Rapid)"),
        ]),
        ("meshy.ai", [
            new("meshy-5", "Meshy 5"),
            new("meshy-4", "Meshy 4"),
            new("latest", "Meshy Latest"),
        ]),
        ("klingai.com", [
            new("kling-v2-master", "Kling v2 Master"),
            new("kling-v1-6", "Kling v1.6"),
            new("kling-v1-5", "Kling v1.5"),
        ]),
    ];

    private static bool HostMatches(string host, string suffix) =>
        host.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase);

    private static DiscoveredModel[] KnownCatalogFor(Uri endpoint)
    {
        string host = endpoint.IdnHost;
        foreach (var (suffix, models) in KnownCatalogs)
        {
            if (HostMatches(host, suffix))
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
        if (IsTencentHunyuanApi(http.Endpoint, mapping))
        {
            http.ValidateTencentCredentialIfPresent();
            return new(true, "ai3d 2025-05-13", catalog.Length > 0 ? catalog : KnownCatalogFor(new Uri("https://ai3d.tencentcloudapi.com/")), null);
        }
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
        ProviderBalance? balance = await QueryBalanceAsync(token).ConfigureAwait(false);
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
        ".mp4" or ".m4v" => "video/mp4",
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        ".mkv" => "video/x-matroska",
        ".avi" => "video/x-msvideo",
        ".mpeg" or ".mpg" => "video/mpeg",
        ".mp3" => "audio/mpeg",
        ".wav" => "audio/wav",
        ".ogg" or ".opus" => "audio/ogg",
        ".flac" => "audio/flac",
        ".m4a" => "audio/mp4",
        ".aac" => "audio/aac",
        ".glb" => "model/gltf-binary",
        _ => "application/octet-stream",
    };

    private static string ToDataUri(ProviderSource asset) =>
        $"data:{MimeTypeFor(asset.Extension)};base64,{Convert.ToBase64String(asset.Bytes)}";

    internal static string ResolveVideoTaskType(string? parametersText)
    {
        if (ParseParameters(parametersText) is not { } parameters) return "text_to_video";
        string? taskType = ProviderHttp.String(parameters["taskType"])?.Trim();
        if (string.IsNullOrEmpty(taskType) || string.Equals(taskType, "generate", StringComparison.OrdinalIgnoreCase))
            return "text_to_video";
        return taskType.ToLowerInvariant();
    }

    internal static string ResolveImageTaskType(string? parametersText)
    {
        if (ParseParameters(parametersText) is not { } parameters) return "text_to_image";
        string? taskType = ProviderHttp.String(parameters["taskType"])?.Trim();
        if (string.IsNullOrEmpty(taskType) || string.Equals(taskType, "generate", StringComparison.OrdinalIgnoreCase))
            return "text_to_image";
        return taskType.ToLowerInvariant();
    }

    internal static readonly string[] TripoSupportedViews = ["front", "left", "back", "right"];
    internal static readonly string[] TencentSupportedViews = ["front", "back", "left", "right", "top", "bottom", "left45", "right45"];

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
        return taskType.ToLowerInvariant();
    }

    internal static bool IsModelPostTask(string mode) =>
        mode is "texture" or "retopo" or "rig" or "animate" or "segment" or "smart_uv" or "highpoly" or "convert";

    internal static bool IsCreditsBalance(Uri endpoint, JsonApiMapping mapping)
    {
        if (IsTripoApi(endpoint, mapping) || IsMeshyApi(endpoint, mapping))
            return true;
        string cur = (mapping.Currency ?? "").Trim().ToUpperInvariant();
        return cur is "PTS" or "CRD" or "CRT" or "CR" or "CREDITS";
    }

    internal async Task<ProviderBalance?> QueryBalanceAsync(CancellationToken token)
    {
        if (mapping.BalancePath is not { } balancePath || mapping.BalanceValuePath is not { } balanceValuePath)
            return null;
        var response = await http.Json(balancePath, token: token).ConfigureAwait(false);
        if (At(response, balanceValuePath) is JsonValue value)
        {
            decimal amount;
            if (value.TryGetValue<decimal>(out decimal dec)) amount = dec;
            else if (value.TryGetValue<long>(out long lng)) amount = lng;
            else if (value.TryGetValue<double>(out double dbl) && double.IsFinite(dbl)) amount = (decimal)dbl;
            else if (value.TryGetValue<string>(out string? txt) && decimal.TryParse(txt, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed)) amount = parsed;
            else throw new BackendException("invalid-provider-response", "The balance response did not match the configured numeric field.");

            bool isCredits = IsCreditsBalance(http.Endpoint, mapping);
            string unit = isCredits ? "PTS" : (string.IsNullOrWhiteSpace(mapping.Currency) ? "USD" : mapping.Currency!);
            bool low = mapping.LowBalanceThreshold is decimal threshold && amount < threshold;
            return new ProviderBalance(amount, unit, DateTimeOffset.UtcNow, low, isCredits ? "credits" : "currency");
        }
        throw new BackendException("invalid-provider-response", "The balance response did not match the configured numeric field.");
    }

    internal static bool IsTripoProfile(ProviderProfile profile) =>
        profile.Kind == "json-api" && profile.Api is not null &&
        Uri.TryCreate(profile.Endpoint, UriKind.Absolute, out Uri? endpoint) && IsTripoApi(endpoint, profile.Api);

    internal static bool IsTripoApi(Uri endpoint, JsonApiMapping mapping)
    {
        string host = endpoint.IdnHost;
        if (HostMatches(host, "tripo3d.ai") || HostMatches(host, "tripo3d.com") || HostMatches(host, "tripo3d.cn"))
            return true;
        return endpoint.IsLoopback &&
            string.Equals(mapping.SubmitPath, "task", StringComparison.Ordinal) &&
            string.Equals(mapping.JobIdPath, "/data/task_id", StringComparison.Ordinal) &&
            mapping.RequestTemplate.Contains("model_version", StringComparison.Ordinal);
    }

    internal static bool IsTencentHunyuanProfile(ProviderProfile profile) =>
        profile.Kind == "json-api" && profile.Api is not null &&
        Uri.TryCreate(profile.Endpoint, UriKind.Absolute, out Uri? endpoint) && IsTencentHunyuanApi(endpoint, profile.Api);

    internal static bool IsTencentHunyuanApi(Uri endpoint, JsonApiMapping mapping) =>
        ProviderHttp.IsTencentAi3dEndpoint(endpoint) ||
        (endpoint.IsLoopback && (mapping.SubmitPath.StartsWith("SubmitHunyuan", StringComparison.Ordinal) ||
            string.Equals(mapping.JobIdPath, "/Response/JobId", StringComparison.Ordinal)));

    internal static bool IsMeshyProfile(ProviderProfile profile) =>
        profile.Kind == "json-api" && profile.Api is not null &&
        Uri.TryCreate(profile.Endpoint, UriKind.Absolute, out Uri? endpoint) && IsMeshyApi(endpoint, profile.Api);

    internal static bool IsMeshyApi(Uri endpoint, JsonApiMapping mapping) =>
        HostMatches(endpoint.IdnHost, "meshy.ai") ||
        (endpoint.IsLoopback && string.Equals(mapping.SubmitPath, "text-to-3d", StringComparison.Ordinal) &&
            string.Equals(mapping.ResultPath, "/model_urls", StringComparison.Ordinal));

    private static string TripoFileType(string extension) => extension.Trim().ToLowerInvariant() switch
    {
        ".png" => "png",
        ".webp" => "webp",
        ".glb" => "glb",
        ".gltf" => "gltf",
        ".obj" => "obj",
        ".fbx" => "fbx",
        ".stl" => "stl",
        ".usdz" => "usdz",
        _ => "jpg",
    };

    private static string MapTripoConvertFormat(string? targetFormat) => targetFormat?.Trim().ToLowerInvariant() switch
    {
        "obj" or ".obj" => "OBJ",
        "fbx" or ".fbx" => "FBX",
        "stl" or ".stl" => "STL",
        "usdz" or ".usdz" => "USDZ",
        "3mf" or ".3mf" => "3MF",
        _ => "GLTF",
    };

    private static FrozenInput[] FilterSupportedViews(FrozenInput[] nonImages, FrozenInput[] images, string[] supportedViews, int maxViews, string providerName)
    {
        var slotted = images.Where(i => !string.IsNullOrEmpty(i.Slot)).ToArray();
        var supportedBySlot = new Dictionary<string, FrozenInput>(StringComparer.Ordinal);
        foreach (var item in slotted)
        {
            if (supportedViews.Contains(item.Slot!, StringComparer.Ordinal) && !supportedBySlot.ContainsKey(item.Slot!))
                supportedBySlot[item.Slot!] = item;
        }
        var unslotted = images.Where(i => string.IsNullOrEmpty(i.Slot)).ToArray();
        var kept = new List<FrozenInput>(maxViews);
        foreach (string view in supportedViews)
        {
            if (supportedBySlot.TryGetValue(view, out var match))
                kept.Add(match);
        }
        foreach (var extra in unslotted)
        {
            if (kept.Count >= maxViews) break;
            kept.Add(extra);
        }
        if (kept.Count < 2 || (slotted.Length > 0 && !supportedBySlot.ContainsKey("front")))
            throw new BackendException("invalid-selection", $"{providerName} multi-view 3D requires at least 2 supported views ({string.Join('/', supportedViews)}), including front.");
        return [.. nonImages, .. kept];
    }

    internal static FrozenInput[] FilterModelInputs(GeneratorSettings settings, ProviderProfile? profile, FrozenInput[] inputs)
    {
        if (!string.Equals(settings.Category, "model", StringComparison.Ordinal)) return inputs;
        if (profile is not null && ProviderRegistry.IsWorkflow(profile.Kind)) return inputs;

        static bool IsImageInput(FrozenInput input) =>
            (input.AssetId.HasValue || input.DependencyTaskId.HasValue) &&
            (input.AssetKind is null or "image" or "mask");

        static bool IsModelInput(FrozenInput input) =>
            (input.AssetId.HasValue || input.DependencyTaskId.HasValue) &&
            string.Equals(input.AssetKind, "model", StringComparison.OrdinalIgnoreCase);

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
                return FilterSupportedViews(nonImages, images, TripoSupportedViews, 4, "Tripo");
            if (profile is not null && IsTencentHunyuanProfile(profile))
                return FilterSupportedViews(nonImages, images, TencentSupportedViews, 8, "Tencent HY");
            return inputs;
        }
        if (IsModelPostTask(mode))
        {
            FrozenInput modelInput = inputs.FirstOrDefault(IsModelInput)
                ?? throw new BackendException("invalid-selection", "This 3D task requires selecting a source 3D model node.");
            if (mode == "texture")
                return [modelInput, .. inputs.Where(i => i.Text is not null), .. inputs.Where(IsImageInput)];
            return [modelInput];
        }
        return inputs;
    }

    private sealed record ModelTaskOptions(
        string? TargetFormat, string? Topology, long? FaceLimit, bool TextureEnabled,
        int? TextureSize, bool HdTexture, string? RigType, string? RigSpec, string? Animation,
        bool BakeUv, bool StagedGeneration, bool PostProcess,
        string? SegmentGranularity, bool SplitByConnectivity);

    private static ModelTaskOptions ReadModelOptions(string? parametersText)
    {
        var p = ParseParameters(parametersText);
        if (p is null)
            return new(null, null, null, true, null, false, null, null, null, true, false, true, null, true);
        int? texSize = p["textureSize"] is JsonValue tsNum && tsNum.TryGetValue<long>(out long tsLong) && tsLong > 0 && tsLong <= int.MaxValue
            ? (int)tsLong
            : int.TryParse(ProviderHttp.String(p["textureSize"]), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tsParsed) && tsParsed > 0
                ? tsParsed
                : null;
        bool tex = !(p["texture"] is JsonValue tVal && tVal.TryGetValue<bool>(out bool tBool) && !tBool);
        bool hd = p["hdTexture"] is JsonValue hdVal && hdVal.TryGetValue<bool>(out bool hdBool) && hdBool;
        bool bake = !(p["bakeUv"] is JsonValue bVal && bVal.TryGetValue<bool>(out bool bBool) && !bBool);
        bool staged = p["stagedGeneration"] is JsonValue sgVal && sgVal.TryGetValue<bool>(out bool sgBool) && sgBool;
        bool post = !(p["postProcess"] is JsonValue ppVal && ppVal.TryGetValue<bool>(out bool ppBool) && !ppBool);
        bool splitConn = !(p["splitByConnectivity"] is JsonValue scVal && scVal.TryGetValue<bool>(out bool scBool) && !scBool);
        long? faceLimit = p["faceLimit"] is JsonValue flVal && flVal.TryGetValue<long>(out long fl) && fl > 0 ? fl : null;
        return new(
            ProviderHttp.String(p["targetFormat"])?.Trim(),
            ProviderHttp.String(p["topology"])?.Trim(),
            faceLimit,
            tex,
            texSize,
            hd,
            ProviderHttp.String(p["rigType"])?.Trim(),
            ProviderHttp.String(p["rigSpec"])?.Trim(),
            ProviderHttp.String(p["animation"])?.Trim(),
            bake,
            staged,
            post,
            ProviderHttp.String(p["segmentGranularity"])?.Trim(),
            splitConn);
    }

    internal async Task<JsonObject> PrepareAsync(GenerationTask task, Func<FrozenInput, CancellationToken, ProviderSource> open, CancellationToken token)
    {
        if (IsTripoApi(http.Endpoint, mapping))
            return await PrepareTripoAsync(task, open, token).ConfigureAwait(false);
        if (IsTencentHunyuanApi(http.Endpoint, mapping))
            return PrepareTencentHunyuan(task, open, token);
        if (IsMeshyApi(http.Endpoint, mapping))
            return PrepareMeshy(task, open, token);
        return Prepare(task, open, token);
    }

    private static void ApplyTripoGenerationOptions(JsonObject req, ModelTaskOptions opts)
    {
        if (!opts.TextureEnabled)
        {
            req["texture"] = false;
            req.Remove("pbr");
            req.Remove("texture_quality");
            req.Remove("texture_size");
        }
        else
        {
            req["texture"] = true;
            req["pbr"] = true;
            if (opts.HdTexture) req["texture_quality"] = "detailed";
            if (opts.TextureSize is > 0) req["texture_size"] = opts.TextureSize.Value;
        }
        if (string.Equals(opts.Topology, "quad", StringComparison.OrdinalIgnoreCase))
            req["quad"] = true;
        if (opts.FaceLimit is > 0)
            req["face_limit"] = opts.FaceLimit.Value;
    }

    private async Task<JsonObject> PrepareTripoAsync(GenerationTask task, Func<FrozenInput, CancellationToken, ProviderSource> open, CancellationToken token)
    {
        string mode = ResolveModelTaskType(task.Settings.Parameters);
        var opts = ReadModelOptions(task.Settings.Parameters);
        var assets = task.Inputs.Where(i => i.AssetId.HasValue).ToArray();
        long inputBytes = 0;

        async Task<(ProviderSource Source, string FileToken)> UploadAsync(FrozenInput input)
        {
            var src = open(input, token);
            if ((inputBytes += src.Bytes.Length) > ProviderHttp.AssetLimit)
                throw new BackendException("input-too-large", "Use each file placeholder once and keep total reference data within 48 MiB.");
            string fileToken = await UploadTripoAssetAsync(src, token).ConfigureAwait(false);
            return (src, fileToken);
        }

        if (mode == "text_to_model")
        {
            JsonObject req = PrepareCore(task, open, requireMappedAssets: false, token);
            req["type"] = "text_to_model";
            ApplyTripoGenerationOptions(req, opts);
            return req;
        }

        if (mode is "image_to_model" or "multiview_to_model")
        {
            JsonObject request = PrepareCore(task, open, requireMappedAssets: false, token);
            request.Remove("prompt");
            ApplyTripoGenerationOptions(request, opts);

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

        // Post-processing tasks
        FrozenInput modelInput = assets.FirstOrDefault(i => string.Equals(i.AssetKind, "model", StringComparison.OrdinalIgnoreCase))
            ?? throw new BackendException("invalid-selection", "This 3D task requires selecting a source 3D model node.");
        string? rawUpstreamId = !string.IsNullOrWhiteSpace(modelInput.RemoteTaskId) &&
            (modelInput.RemoteProviderId is null || modelInput.RemoteProviderId == task.Provider?.Id)
            ? modelInput.RemoteTaskId.Trim()
            : null;
        string? originalTaskId = rawUpstreamId is not null && rawUpstreamId.StartsWith("v3:", StringComparison.Ordinal)
            ? rawUpstreamId[3..]
            : rawUpstreamId;
        bool preferV3 = http.Endpoint.AbsolutePath.Contains("/v3", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(originalTaskId);

        async Task<(ProviderSource Source, string FileToken)> UploadV3Async(FrozenInput input)
        {
            var src = open(input, token);
            if ((inputBytes += src.Bytes.Length) > ProviderHttp.AssetLimit)
                throw new BackendException("input-too-large", "Use each file placeholder once and keep total reference data within 48 MiB.");
            string fileToken = await UploadTripoV3FileAsync(src, token).ConfigureAwait(false);
            return (src, fileToken);
        }

        async Task<string> ResolveTripoV3InputAsync()
        {
            if (!string.IsNullOrWhiteSpace(originalTaskId))
                return originalTaskId;
            var (_, fileToken) = await UploadV3Async(modelInput).ConfigureAwait(false);
            return fileToken;
        }

        async Task AttachModelSourceAsync(JsonObject target)
        {
            if (!string.IsNullOrWhiteSpace(originalTaskId))
            {
                target["original_model_task_id"] = originalTaskId;
                return;
            }
            var (src, fileToken) = await UploadAsync(modelInput).ConfigureAwait(false);
            target["file"] = new JsonObject
            {
                ["type"] = TripoFileType(src.Extension),
                ["file_token"] = fileToken,
            };
        }

        var postReq = new JsonObject();
        switch (mode)
        {
            case "texture":
            {
                string[] posTexts = task.Inputs.Where(i => i.Text is not null && i.TextRole != "negative").Select(i => i.Text!).ToArray();
                FrozenInput? refImg = assets.FirstOrDefault(i => i.AssetKind is null or "image" or "mask");
                if (preferV3)
                {
                    postReq["__tripoV3Path"] = "models/texture";
                    postReq["input"] = await ResolveTripoV3InputAsync().ConfigureAwait(false);
                    postReq["pbr"] = true;
                    postReq["texture_quality"] = opts.HdTexture ? "detailed" : "fast";
                    if (refImg is not null || posTexts.Length > 0)
                    {
                        var texPrompt = new JsonObject();
                        if (refImg is not null)
                        {
                            var (_, imgToken) = await UploadV3Async(refImg).ConfigureAwait(false);
                            texPrompt["image"] = imgToken;
                        }
                        else
                        {
                            texPrompt["text"] = string.Join("\n", posTexts);
                        }
                        postReq["texture_prompt"] = texPrompt;
                    }
                    return postReq;
                }
                postReq["type"] = "texture_model";
                await AttachModelSourceAsync(postReq).ConfigureAwait(false);
                postReq["pbr"] = true;
                postReq["texture_quality"] = opts.HdTexture ? "detailed" : "standard";
                if (opts.TextureSize is > 0) postReq["texture_size"] = opts.TextureSize.Value;
                if (posTexts.Length > 0 || refImg is not null)
                {
                    var texPrompt = new JsonObject();
                    if (posTexts.Length > 0) texPrompt["text"] = string.Join("\n", posTexts);
                    if (refImg is not null)
                    {
                        var (imgSrc, imgToken) = await UploadAsync(refImg).ConfigureAwait(false);
                        texPrompt["image"] = new JsonObject
                        {
                            ["type"] = TripoFileType(imgSrc.Extension),
                            ["file_token"] = imgToken,
                        };
                    }
                    postReq["texture_prompt"] = texPrompt;
                }
                return postReq;
            }
            case "retopo":
            {
                if (preferV3)
                {
                    postReq["__tripoV3Path"] = "models/convert";
                    postReq["input"] = await ResolveTripoV3InputAsync().ConfigureAwait(false);
                    postReq["format"] = MapTripoConvertFormat(opts.TargetFormat);
                    postReq["quad"] = string.Equals(opts.Topology, "quad", StringComparison.OrdinalIgnoreCase);
                    postReq["face_limit"] = opts.FaceLimit ?? 10000;
                    return postReq;
                }
                postReq["type"] = "convert_model";
                await AttachModelSourceAsync(postReq).ConfigureAwait(false);
                postReq["format"] = MapTripoConvertFormat(opts.TargetFormat);
                postReq["quad"] = string.Equals(opts.Topology, "quad", StringComparison.OrdinalIgnoreCase);
                postReq["face_limit"] = opts.FaceLimit ?? 10000;
                return postReq;
            }
            case "rig":
            {
                if (preferV3)
                {
                    postReq["__tripoV3Path"] = "animations/rig";
                    postReq["input"] = await ResolveTripoV3InputAsync().ConfigureAwait(false);
                    postReq["out_format"] = string.Equals(opts.TargetFormat, "fbx", StringComparison.OrdinalIgnoreCase) ? "fbx" : "glb";
                    postReq["rig_type"] = !string.IsNullOrWhiteSpace(opts.RigType) ? opts.RigType : "biped";
                    postReq["spec"] = !string.IsNullOrWhiteSpace(opts.RigSpec) ? opts.RigSpec : "tripo";
                    return postReq;
                }
                postReq["type"] = "animate_rig";
                await AttachModelSourceAsync(postReq).ConfigureAwait(false);
                postReq["out_format"] = string.Equals(opts.TargetFormat, "fbx", StringComparison.OrdinalIgnoreCase) ? "fbx" : "glb";
                postReq["rig_type"] = !string.IsNullOrWhiteSpace(opts.RigType) ? opts.RigType : "biped";
                postReq["spec"] = !string.IsNullOrWhiteSpace(opts.RigSpec) ? opts.RigSpec : "tripo";
                return postReq;
            }
            case "animate":
            {
                if (preferV3)
                {
                    postReq["__tripoV3Path"] = "animations/retarget";
                    postReq["input"] = await ResolveTripoV3InputAsync().ConfigureAwait(false);
                    postReq["animation"] = !string.IsNullOrWhiteSpace(opts.Animation) ? opts.Animation : "preset:walk";
                    return postReq;
                }
                postReq["type"] = "animate_retarget";
                await AttachModelSourceAsync(postReq).ConfigureAwait(false);
                postReq["out_format"] = string.Equals(opts.TargetFormat, "fbx", StringComparison.OrdinalIgnoreCase) ? "fbx" : "glb";
                postReq["animation"] = !string.IsNullOrWhiteSpace(opts.Animation) ? opts.Animation : "preset:walk";
                return postReq;
            }
            case "segment":
            {
                postReq["__tripoV3Path"] = "mesh/segment";
                postReq["input"] = await ResolveTripoV3InputAsync().ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(opts.SegmentGranularity))
                    postReq["segmentation_granularity"] = opts.SegmentGranularity;
                postReq["split_by_connectivity"] = opts.SplitByConnectivity;
                return postReq;
            }
            case "smart_uv":
            {
                postReq["__tripoV3Path"] = "mesh/uv";
                postReq["input"] = await ResolveTripoV3InputAsync().ConfigureAwait(false);
                postReq["model"] = "default";
                postReq["bake"] = opts.BakeUv;
                return postReq;
            }
            case "highpoly":
            {
                if (string.IsNullOrWhiteSpace(originalTaskId))
                    throw new BackendException("invalid-selection", "High-poly refine requires selecting a draft 3D model generated by the same Tripo3D channel.");
                postReq["type"] = "refine_model";
                postReq["draft_model_task_id"] = originalTaskId;
                return postReq;
            }
            case "convert":
            {
                if (preferV3)
                {
                    postReq["__tripoV3Path"] = "models/convert";
                    postReq["input"] = await ResolveTripoV3InputAsync().ConfigureAwait(false);
                    postReq["format"] = MapTripoConvertFormat(opts.TargetFormat);
                    if (!string.IsNullOrWhiteSpace(opts.Topology))
                        postReq["quad"] = string.Equals(opts.Topology, "quad", StringComparison.OrdinalIgnoreCase);
                    if (opts.FaceLimit is > 0) postReq["face_limit"] = opts.FaceLimit.Value;
                    if (opts.TextureSize is > 0) postReq["texture_size"] = opts.TextureSize.Value;
                    return postReq;
                }
                postReq["type"] = "convert_model";
                await AttachModelSourceAsync(postReq).ConfigureAwait(false);
                postReq["format"] = MapTripoConvertFormat(opts.TargetFormat);
                if (!string.IsNullOrWhiteSpace(opts.Topology))
                    postReq["quad"] = string.Equals(opts.Topology, "quad", StringComparison.OrdinalIgnoreCase);
                if (opts.FaceLimit is > 0) postReq["face_limit"] = opts.FaceLimit.Value;
                if (opts.TextureSize is > 0) postReq["texture_size"] = opts.TextureSize.Value;
                return postReq;
            }
            default:
                return Prepare(task, open, token);
        }
    }

    private JsonObject PrepareTencentHunyuan(GenerationTask task, Func<FrozenInput, CancellationToken, ProviderSource> open, CancellationToken token)
    {
        string mode = ResolveModelTaskType(task.Settings.Parameters);
        var opts = ReadModelOptions(task.Settings.Parameters);
        string rawModel = task.Settings.Model ?? "hunyuan-3d-pro-3.1";
        bool isRapid = rawModel.Contains("rapid", StringComparison.OrdinalIgnoreCase);
        string proVersion = rawModel.Contains("3.0", StringComparison.OrdinalIgnoreCase) ? "3.0" : "3.1";
        string[] posTexts = task.Inputs.Where(i => i.Text is not null && i.TextRole != "negative").Select(i => i.Text!).ToArray();
        var assets = task.Inputs.Where(i => i.AssetId.HasValue).ToArray();
        long inputBytes = 0;

        ProviderSource ReadChecked(FrozenInput input)
        {
            var src = open(input, token);
            if ((inputBytes += src.Bytes.Length) > ProviderHttp.AssetLimit)
                throw new BackendException("input-too-large", "Keep total reference data within 48 MiB.");
            return src;
        }

        var req = new JsonObject();
        if (mode is "text_to_model" or "image_to_model" or "multiview_to_model")
        {
            if (isRapid)
            {
                req["__tcSubmitAction"] = "SubmitHunyuanTo3DRapidJob";
                req["__tcQueryAction"] = "QueryHunyuanTo3DRapidJob";
                if (mode == "text_to_model")
                    req["Prompt"] = string.Join("\n", posTexts);
                else
                {
                    FrozenInput front = assets.FirstOrDefault(i => string.Equals(i.Slot, "front", StringComparison.Ordinal)) ?? assets[0];
                    req["ImageBase64"] = Convert.ToBase64String(ReadChecked(front).Bytes);
                }
                if (!string.IsNullOrWhiteSpace(opts.TargetFormat))
                    req["ResultFormat"] = opts.TargetFormat.ToUpperInvariant();
                if (opts.TextureEnabled && opts.HdTexture)
                    req["EnablePBR"] = true;
                return req;
            }

            req["__tcSubmitAction"] = "SubmitHunyuanTo3DProJob";
            req["__tcQueryAction"] = "QueryHunyuanTo3DProJob";
            req["Model"] = proVersion;
            req["EnablePBR"] = opts.TextureEnabled;
            req["GenerateType"] = opts.TextureEnabled ? "Normal" : "Geometry";
            if (!string.IsNullOrWhiteSpace(opts.Topology))
                req["PolygonType"] = string.Equals(opts.Topology, "quad", StringComparison.OrdinalIgnoreCase) ? "quadrilateral" : "triangle";
            if (opts.FaceLimit is > 0)
                req["FaceCount"] = opts.FaceLimit.Value;
            if (!string.IsNullOrWhiteSpace(opts.TargetFormat))
                req["ResultFormat"] = opts.TargetFormat.ToUpperInvariant();

            if (mode == "text_to_model")
            {
                req["Prompt"] = string.Join("\n", posTexts);
            }
            else if (mode == "image_to_model")
            {
                FrozenInput front = assets.FirstOrDefault(i => string.Equals(i.Slot, "front", StringComparison.Ordinal)) ?? assets[0];
                req["ImageBase64"] = Convert.ToBase64String(ReadChecked(front).Bytes);
            }
            else
            {
                FrozenInput front = assets.FirstOrDefault(i => string.Equals(i.Slot, "front", StringComparison.Ordinal)) ?? assets[0];
                req["ImageBase64"] = Convert.ToBase64String(ReadChecked(front).Bytes);
                var mvArr = new JsonArray();
                foreach (var item in assets)
                {
                    if (ReferenceEquals(item, front) || item.AssetId == front.AssetId && string.Equals(item.Slot, front.Slot, StringComparison.Ordinal)) continue;
                    string viewType = item.Slot switch
                    {
                        "left45" => "left_front",
                        "right45" => "right_front",
                        { Length: > 0 } s => s,
                        _ => "back",
                    };
                    mvArr.Add(new JsonObject
                    {
                        ["ViewType"] = viewType,
                        ["ViewImageBase64"] = Convert.ToBase64String(ReadChecked(item).Bytes),
                    });
                }
                if (mvArr.Count > 0) req["MultiViewImages"] = mvArr;
            }
            return req;
        }

        if (!http.Endpoint.IsLoopback)
            throw new BackendException("provider-validation", "Tencent Hunyuan 3D post-processing requires a hosted 3D file URL; local binary upload is not supported by ai3d.tencentcloudapi.com. Use Tripo3D or ComfyUI for local 3D post-processing.");

        FrozenInput modelInput = assets.FirstOrDefault(i => string.Equals(i.AssetKind, "model", StringComparison.OrdinalIgnoreCase))
            ?? throw new BackendException("invalid-selection", "This 3D task requires selecting a source 3D model node.");
        var modelSrc = ReadChecked(modelInput);
        var fileObj = new JsonObject
        {
            ["Type"] = modelSrc.Extension.TrimStart('.').ToUpperInvariant(),
            ["Url"] = ToDataUri(modelSrc),
        };
        switch (mode)
        {
            case "texture":
                req["__tcSubmitAction"] = "SubmitHunyuanTo3DTextureEditJob";
                req["__tcQueryAction"] = "DescribeHunyuanTo3DTextureEditJob";
                req["File3D"] = fileObj;
                if (posTexts.Length > 0) req["Prompt"] = string.Join("\n", posTexts);
                return req;
            case "retopo":
                req["__tcSubmitAction"] = "SubmitReduceFaceJob";
                req["__tcQueryAction"] = "DescribeReduceFaceJob";
                req["File3D"] = fileObj;
                req["PolygonType"] = string.Equals(opts.Topology, "quad", StringComparison.OrdinalIgnoreCase) ? "quadrilateral" : "triangle";
                req["FaceLevel"] = opts.FaceLimit switch { <= 10000 => "low", >= 100000 => "high", _ => "medium" };
                return req;
            case "segment":
                req["__tcSubmitAction"] = "SubmitHunyuan3DPartJob";
                req["__tcQueryAction"] = "QueryHunyuan3DPartJob";
                req["File"] = fileObj;
                req["Model"] = "1.5";
                req["EnableStagedGeneration"] = opts.StagedGeneration;
                req["EnablePostProcess"] = opts.PostProcess;
                return req;
            case "smart_uv":
                req["__tcSubmitAction"] = "SubmitHunyuanTo3DUVJob";
                req["__tcQueryAction"] = "DescribeHunyuanTo3DUVJob";
                req["File"] = fileObj;
                return req;
            default:
                throw new BackendException("provider-validation", $"Tencent Hunyuan 3D does not support task type '{mode}'.");
        }
    }

    private JsonObject PrepareMeshy(GenerationTask task, Func<FrozenInput, CancellationToken, ProviderSource> open, CancellationToken token)
    {
        string mode = ResolveModelTaskType(task.Settings.Parameters);
        if (mode == "text_to_model")
            return Prepare(task, open, token);

        var opts = ReadModelOptions(task.Settings.Parameters);
        string[] posTexts = task.Inputs.Where(i => i.Text is not null && i.TextRole != "negative").Select(i => i.Text!).ToArray();
        var assets = task.Inputs.Where(i => i.AssetId.HasValue).ToArray();
        long inputBytes = 0;

        ProviderSource ReadChecked(FrozenInput input)
        {
            var src = open(input, token);
            if ((inputBytes += src.Bytes.Length) > ProviderHttp.AssetLimit)
                throw new BackendException("input-too-large", "Keep total reference data within 48 MiB.");
            return src;
        }

        var req = new JsonObject();
        if (!string.IsNullOrWhiteSpace(task.Settings.Model) && !string.Equals(task.Settings.Model, "latest", StringComparison.OrdinalIgnoreCase))
            req["ai_model"] = task.Settings.Model;

        switch (mode)
        {
            case "image_to_model":
            {
                FrozenInput front = assets.FirstOrDefault(i => string.Equals(i.Slot, "front", StringComparison.Ordinal)) ?? assets[0];
                req["__submitPath"] = "image-to-3d";
                req["__statusPrefix"] = "image-to-3d";
                req["image_url"] = ToDataUri(ReadChecked(front));
                req["should_texture"] = opts.TextureEnabled;
                req["enable_pbr"] = opts.TextureEnabled && opts.HdTexture;
                if (!string.IsNullOrWhiteSpace(opts.Topology)) req["topology"] = opts.Topology;
                if (opts.FaceLimit is > 0) req["target_polycount"] = opts.FaceLimit.Value;
                return req;
            }
            case "multiview_to_model":
            {
                var arr = new JsonArray();
                foreach (var img in assets.Take(4))
                    arr.Add(ToDataUri(ReadChecked(img)));
                req["__submitPath"] = "multi-image-to-3d";
                req["__statusPrefix"] = "multi-image-to-3d";
                req["image_urls"] = arr;
                req["should_texture"] = opts.TextureEnabled;
                req["enable_pbr"] = opts.TextureEnabled && opts.HdTexture;
                if (!string.IsNullOrWhiteSpace(opts.Topology)) req["topology"] = opts.Topology;
                if (opts.FaceLimit is > 0) req["target_polycount"] = opts.FaceLimit.Value;
                return req;
            }
            default:
            {
                FrozenInput modelInput = assets.FirstOrDefault(i => string.Equals(i.AssetKind, "model", StringComparison.OrdinalIgnoreCase))
                    ?? throw new BackendException("invalid-selection", "This 3D task requires selecting a source 3D model node.");
                string? rawUpstreamId = !string.IsNullOrWhiteSpace(modelInput.RemoteTaskId) &&
                    (modelInput.RemoteProviderId is null || modelInput.RemoteProviderId == task.Provider?.Id)
                    ? modelInput.RemoteTaskId.Split(':').Last()
                    : null;

                void AttachSource(string taskField = "input_task_id")
                {
                    if (rawUpstreamId is not null) req[taskField] = rawUpstreamId;
                    else req["model_url"] = ToDataUri(ReadChecked(modelInput));
                }

                switch (mode)
                {
                    case "texture":
                        req["__submitPath"] = "retexture";
                        req["__statusPrefix"] = "retexture";
                        AttachSource();
                        if (posTexts.Length > 0) req["text_style_prompt"] = string.Join("\n", posTexts);
                        var refImg = assets.FirstOrDefault(i => i.AssetKind is null or "image" or "mask");
                        if (refImg is not null) req["image_style_url"] = ToDataUri(ReadChecked(refImg));
                        req["enable_pbr"] = opts.HdTexture;
                        return req;
                    case "retopo":
                        req["__submitPath"] = "remesh";
                        req["__statusPrefix"] = "remesh";
                        AttachSource();
                        if (!string.IsNullOrWhiteSpace(opts.Topology)) req["topology"] = opts.Topology;
                        if (opts.FaceLimit is > 0) req["target_polycount"] = opts.FaceLimit.Value;
                        if (!string.IsNullOrWhiteSpace(opts.TargetFormat))
                            req["target_formats"] = new JsonArray(opts.TargetFormat.ToLowerInvariant());
                        return req;
                    case "rig":
                        req["__submitPath"] = "rigging";
                        req["__statusPrefix"] = "rigging";
                        AttachSource();
                        return req;
                    case "animate":
                        if (rawUpstreamId is null)
                            throw new BackendException("invalid-selection", "Animation retargeting on Meshy requires selecting a rigged model from Meshy.");
                        req["__submitPath"] = "animations";
                        req["__statusPrefix"] = "animations";
                        req["rig_task_id"] = rawUpstreamId;
                        if (!string.IsNullOrWhiteSpace(opts.Animation)) req["animation"] = opts.Animation;
                        return req;
                    default:
                        throw new BackendException("provider-validation", $"Meshy 3D does not support task type '{mode}'.");
                }
            }
        }
    }

    private static MultipartFormDataContent BuildTripoFileForm(ProviderSource src)
    {
        var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(src.Bytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(MimeTypeFor(src.Extension));
        form.Add(fileContent, "file", $"input.{TripoFileType(src.Extension)}");
        return form;
    }

    private static string ExtractTripoFileToken(JsonNode uploadResp)
    {
        if (uploadResp is JsonObject uo && uo["code"] is JsonValue codeVal && codeVal.TryGetValue<long>(out long code) && code != 0)
            throw new BackendException("provider-validation", ProviderHttp.String(uo["message"]) ?? "Tripo upload failed.");
        string? fileToken = ProviderHttp.String(At(uploadResp, "/data/image_token"))
            ?? ProviderHttp.String(At(uploadResp, "/data/file_token"))
            ?? ProviderHttp.String(At(uploadResp, "/file_token"));
        if (string.IsNullOrWhiteSpace(fileToken))
            throw new BackendException("invalid-provider-response", "The Tripo upload response did not return a file token.");
        return fileToken;
    }

    private async Task<string> UploadTripoAssetAsync(ProviderSource src, CancellationToken token)
    {
        using var form = BuildTripoFileForm(src);
        JsonNode uploadResp = await http.ReadJson("upload", HttpMethod.Post, form, token).ConfigureAwait(false);
        return ExtractTripoFileToken(uploadResp);
    }

    private async Task<string> UploadTripoV3FileAsync(ProviderSource src, CancellationToken token)
    {
        using var form = BuildTripoFileForm(src);
        JsonNode uploadResp = await http.TripoV3ReadJson("files", HttpMethod.Post, form, token).ConfigureAwait(false);
        return ExtractTripoFileToken(uploadResp);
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
                : string.Equals(task.Settings.Category, "video", StringComparison.Ordinal)
                    ? ResolveVideoTaskType(task.Settings.Parameters)
                    : ProviderHttp.String(parameters["taskType"])?.Trim();
            if (!string.IsNullOrWhiteSpace(resolvedTaskType) &&
                !string.Equals(resolvedTaskType, "generate", StringComparison.OrdinalIgnoreCase))
                values["{{taskType}}"] = JsonValue.Create(resolvedTaskType);
            if (parameters["duration"] is JsonValue durNum && durNum.TryGetValue<double>(out double durSec) && durSec > 0)
                values["{{duration}}"] = JsonValue.Create(durSec);
            else if (double.TryParse(ProviderHttp.String(parameters["duration"]), NumberStyles.Float, CultureInfo.InvariantCulture, out double durParsed) && durParsed > 0)
                values["{{duration}}"] = JsonValue.Create(durParsed);
            if (parameters["fps"] is JsonValue fpsNum && fpsNum.TryGetValue<double>(out double fpsVal) && fpsVal > 0)
                values["{{fps}}"] = JsonValue.Create(fpsVal);
            else if (double.TryParse(ProviderHttp.String(parameters["fps"]), NumberStyles.Float, CultureInfo.InvariantCulture, out double fpsParsed) && fpsParsed > 0)
                values["{{fps}}"] = JsonValue.Create(fpsParsed);
            if (ProviderHttp.String(parameters["resolution"]) is { Length: > 0 } resolution)
                values["{{resolution}}"] = JsonValue.Create(resolution.Trim());
            if (parameters["withAudio"] is JsonValue waVal && waVal.TryGetValue<bool>(out bool withAudio))
                values["{{withAudio}}"] = JsonValue.Create(withAudio);
            if (parameters["motionStrength"] is JsonValue msNum && msNum.TryGetValue<double>(out double motionVal))
                values["{{motionStrength}}"] = JsonValue.Create(motionVal);
            if (ProviderHttp.String(parameters["extendDirection"]) is { Length: > 0 } extDir)
                values["{{extendDirection}}"] = JsonValue.Create(extDir.Trim());
            if (parameters["extendSeconds"] is JsonValue exSecNum && exSecNum.TryGetValue<double>(out double exSec) && exSec > 0)
                values["{{extendSeconds}}"] = JsonValue.Create(exSec);
            if (parameters["extendSegments"] is JsonValue exSegNum && exSegNum.TryGetValue<long>(out long exSeg) && exSeg > 0)
                values["{{extendSegments}}"] = JsonValue.Create(exSeg);
            if (parameters["upscaleScale"] is JsonValue upNum && upNum.TryGetValue<double>(out double upVal) && upVal > 0)
                values["{{upscaleScale}}"] = JsonValue.Create(upVal);
            if (parameters["targetFps"] is JsonValue tfNum && tfNum.TryGetValue<double>(out double tfVal) && tfVal > 0)
                values["{{targetFps}}"] = JsonValue.Create(tfVal);
            if (parameters["texture"] is JsonValue texVal && texVal.TryGetValue<bool>(out bool textureEnabled))
                values["{{texture}}"] = JsonValue.Create(textureEnabled);
            if (ProviderHttp.String(parameters["topology"]) is { Length: > 0 } topology)
                values["{{topology}}"] = JsonValue.Create(topology.Trim());
            if (parameters["faceLimit"] is JsonValue faceVal && faceVal.TryGetValue<long>(out long faceLimit) && faceLimit > 0)
                values["{{faceLimit}}"] = JsonValue.Create(faceLimit);
            if (ProviderHttp.String(parameters["targetFormat"]) is { Length: > 0 } targetFormat)
                values["{{targetFormat}}"] = JsonValue.Create(targetFormat.Trim().ToLowerInvariant());
            if (parameters["textureSize"] is JsonValue tsNum && tsNum.TryGetValue<long>(out long tsLong) && tsLong > 0)
                values["{{textureSize}}"] = JsonValue.Create(tsLong);
            else if (long.TryParse(ProviderHttp.String(parameters["textureSize"]), NumberStyles.Integer, CultureInfo.InvariantCulture, out long tsParsed) && tsParsed > 0)
                values["{{textureSize}}"] = JsonValue.Create(tsParsed);
            if (parameters["hdTexture"] is JsonValue hdVal && hdVal.TryGetValue<bool>(out bool hdTex))
                values["{{hdTexture}}"] = JsonValue.Create(hdTex);
            if (ProviderHttp.String(parameters["rigType"]) is { Length: > 0 } rigType)
                values["{{rigType}}"] = JsonValue.Create(rigType.Trim());
            if (ProviderHttp.String(parameters["rigSpec"]) is { Length: > 0 } rigSpec)
                values["{{rigSpec}}"] = JsonValue.Create(rigSpec.Trim());
            if (ProviderHttp.String(parameters["animation"]) is { Length: > 0 } animation)
                values["{{animation}}"] = JsonValue.Create(animation.Trim());
            if (parameters["bakeUv"] is JsonValue bakeVal && bakeVal.TryGetValue<bool>(out bool bakeUv))
                values["{{bakeUv}}"] = JsonValue.Create(bakeUv);
            if (parameters["stagedGeneration"] is JsonValue stagedVal && stagedVal.TryGetValue<bool>(out bool stagedGen))
                values["{{stagedGeneration}}"] = JsonValue.Create(stagedGen);
            if (parameters["postProcess"] is JsonValue postVal && postVal.TryGetValue<bool>(out bool postProc))
                values["{{postProcess}}"] = JsonValue.Create(postProc);
            if (ProviderHttp.String(parameters["segmentGranularity"]) is { Length: > 0 } segGran)
                values["{{segmentGranularity}}"] = JsonValue.Create(segGran.Trim());
            if (parameters["splitByConnectivity"] is JsonValue splitVal && splitVal.TryGetValue<bool>(out bool splitConn))
                values["{{splitByConnectivity}}"] = JsonValue.Create(splitConn);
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
                "taskType" or "texture" or "topology" or "faceLimit" or "targetFormat" or
                "textureSize" or "hdTexture" or "rigType" or "rigSpec" or "animation" or "bakeUv" or "stagedGeneration" or "postProcess" or
                "segmentGranularity" or "splitByConnectivity" or
                "duration" or "fps" or "resolution" or "withAudio" or "motionStrength" or "extendDirection" or "extendSeconds" or "extendSegments" or "upscaleScale" or "targetFps")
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
                bool optionalSlotAsset = baseName.EndsWith('?');
                string cleanSlotName = optionalSlotAsset ? baseName[..^1] : baseName;
                if (cleanSlotName is "firstFrame" or "lastFrame" or "video" or "audio" or "mask")
                {
                    int? matchedOneBased = cleanSlotName switch
                    {
                        "firstFrame" => FindAssetOneBased(assets, a => string.Equals(a.Slot, "first_frame", StringComparison.Ordinal))
                            ?? FindAssetOneBased(assets, a => (a.AssetKind is null or "image") && string.IsNullOrEmpty(a.Slot)),
                        "lastFrame" => FindAssetOneBased(assets, a => string.Equals(a.Slot, "last_frame", StringComparison.Ordinal))
                            ?? FindNthAssetOneBased(assets, a => (a.AssetKind is null or "image") && string.IsNullOrEmpty(a.Slot), 2),
                        "video" => FindAssetOneBased(assets, a => string.Equals(a.AssetKind, "video", StringComparison.OrdinalIgnoreCase)),
                        "audio" => FindAssetOneBased(assets, a => string.Equals(a.AssetKind, "audio", StringComparison.OrdinalIgnoreCase)),
                        "mask" => FindAssetOneBased(assets, a => string.Equals(a.AssetKind, "mask", StringComparison.OrdinalIgnoreCase)),
                        _ => null,
                    };
                    if (matchedOneBased is int idx)
                    {
                        if (!first)
                            throw new BackendException("input-too-large", "Use each file placeholder once and keep total reference data within 48 MiB.");
                        result = JsonValue.Create(ToDataUri(LoadAsset(idx)));
                        return true;
                    }
                    if (optionalSlotAsset)
                    {
                        result = null;
                        return false;
                    }
                    throw new BackendException("api-input-missing", $"The template requires a {cleanSlotName} reference.");
                }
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
            ("{{textureSize}}", "texture_size"),
            ("{{hdTexture}}", "hd_texture"),
            ("{{rigType}}", "rig_type"),
            ("{{rigSpec}}", "spec"),
            ("{{animation}}", "animation"),
            ("{{bakeUv}}", "bake"),
            ("{{stagedGeneration}}", "staged_generation"),
            ("{{postProcess}}", "post_process"),
            ("{{segmentGranularity}}", "segmentation_granularity"),
            ("{{splitByConnectivity}}", "split_by_connectivity"),
            ("{{duration}}", "duration"),
            ("{{fps}}", "fps"),
            ("{{resolution}}", "resolution"),
            ("{{withAudio}}", "with_audio"),
            ("{{motionStrength}}", "motion_strength"),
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

        if (string.Equals(task.Settings.Category, "model", StringComparison.Ordinal) &&
            assets.Length > 0 && mappedAssetIndices.Count == 0)
        {
            var extraImages = new List<string>();
            for (int i = 1; i <= assets.Length; i++)
            {
                FrozenInput inputItem = assets[i - 1];
                var loaded = LoadAsset(i);
                if (string.Equals(inputItem.AssetKind, "model", StringComparison.OrdinalIgnoreCase))
                {
                    if (!request.ContainsKey("model_file"))
                        request["model_file"] = JsonValue.Create(ToDataUri(loaded));
                    if (!string.IsNullOrWhiteSpace(inputItem.RemoteTaskId) && !request.ContainsKey("original_model_task_id"))
                        request["original_model_task_id"] = JsonValue.Create(inputItem.RemoteTaskId);
                }
                else
                {
                    extraImages.Add(ToDataUri(loaded));
                }
            }
            if (extraImages.Count == 1 && !request.ContainsKey("image"))
                request["image"] = JsonValue.Create(extraImages[0]);
            else if (extraImages.Count > 1 && !request.ContainsKey("images"))
            {
                var arr = new JsonArray();
                foreach (string uri in extraImages)
                    arr.Add(JsonValue.Create(uri));
                request["images"] = arr;
            }
        }

        if (string.Equals(task.Settings.Category, "video", StringComparison.Ordinal) &&
            assets.Length > 0 && mappedAssetIndices.Count == 0)
        {
            var refImages = new List<string>();
            for (int i = 1; i <= assets.Length; i++)
            {
                FrozenInput inputItem = assets[i - 1];
                var loaded = LoadAsset(i);
                string uri = ToDataUri(loaded);
                if (string.Equals(inputItem.Slot, "first_frame", StringComparison.Ordinal))
                {
                    if (!request.ContainsKey("first_frame")) request["first_frame"] = JsonValue.Create(uri);
                }
                else if (string.Equals(inputItem.Slot, "last_frame", StringComparison.Ordinal))
                {
                    if (!request.ContainsKey("last_frame")) request["last_frame"] = JsonValue.Create(uri);
                }
                else if (string.Equals(inputItem.AssetKind, "video", StringComparison.OrdinalIgnoreCase))
                {
                    if (!request.ContainsKey("video_url")) request["video_url"] = JsonValue.Create(uri);
                }
                else if (string.Equals(inputItem.AssetKind, "audio", StringComparison.OrdinalIgnoreCase))
                {
                    if (!request.ContainsKey("audio_url")) request["audio_url"] = JsonValue.Create(uri);
                }
                else if (string.Equals(inputItem.AssetKind, "mask", StringComparison.OrdinalIgnoreCase))
                {
                    if (!request.ContainsKey("mask_url")) request["mask_url"] = JsonValue.Create(uri);
                }
                else
                {
                    refImages.Add(uri);
                }
            }
            if (refImages.Count == 1 && !request.ContainsKey("image_url") && !request.ContainsKey("image"))
                request["image_url"] = JsonValue.Create(refImages[0]);
            else if (refImages.Count > 1 && !request.ContainsKey("images"))
            {
                var arr = new JsonArray();
                foreach (string u in refImages) arr.Add(JsonValue.Create(u));
                request["images"] = arr;
            }
        }

        bool allowUnmappedPrompt =
            (string.Equals(task.Settings.Category, "model", StringComparison.Ordinal) &&
                !string.Equals(ResolveModelTaskType(task.Settings.Parameters), "text_to_model", StringComparison.Ordinal)) ||
            (string.Equals(task.Settings.Category, "video", StringComparison.Ordinal) &&
                assets.Length > 0 &&
                !string.Equals(ResolveVideoTaskType(task.Settings.Parameters), "text_to_video", StringComparison.Ordinal));

        if (requireMappedAssets && ((positiveText.Length != 0 && !allowUnmappedPrompt && !used.Contains("{{prompt}}")) ||
            Enumerable.Range(1, assets.Length).Any(index => !mappedAssetIndices.Contains(index))))
            throw new BackendException("api-input-unmapped", "Map all selected inputs to the request template.");
        return request;
    }

    private static int? FindAssetOneBased(FrozenInput[] assets, Func<FrozenInput, bool> predicate)
    {
        for (int i = 0; i < assets.Length; i++)
            if (predicate(assets[i])) return i + 1;
        return null;
    }

    private static int? FindNthAssetOneBased(FrozenInput[] assets, Func<FrozenInput, bool> predicate, int nth)
    {
        int seen = 0;
        for (int i = 0; i < assets.Length; i++)
        {
            if (predicate(assets[i]) && ++seen == nth) return i + 1;
        }
        return null;
    }

    internal async Task<(string? Id, ProviderResult? Result)> Submit(JsonObject body, CancellationToken token, string? extensionOverride = null)
    {
        if (IsTencentHunyuanApi(http.Endpoint, mapping))
        {
            string submitAction = ProviderHttp.String(body["__tcSubmitAction"]) ?? mapping.SubmitPath;
            string queryAction = ProviderHttp.String(body["__tcQueryAction"]) ?? "QueryHunyuanTo3DProJob";
            var sendBody = (JsonObject)body.DeepClone();
            sendBody.Remove("__tcSubmitAction");
            sendBody.Remove("__tcQueryAction");
            JsonNode tcResp = await http.TencentAction(submitAction, sendBody, token).ConfigureAwait(false);
            string jobId = ProviderHttp.RequiredString(At(tcResp, mapping.JobIdPath ?? "/Response/JobId"));
            return ($"{queryAction}:{jobId}", null);
        }

        if (body.ContainsKey("__tripoV3Path"))
        {
            string v3Path = ProviderHttp.String(body["__tripoV3Path"])!;
            var payloadV3 = (JsonObject)body.DeepClone();
            payloadV3.Remove("__tripoV3Path");
            JsonNode responseV3 = await PostWithTransientRetryAsync(() => http.TripoV3Json(v3Path, HttpMethod.Post, payloadV3, token), token).ConfigureAwait(false);
            if (responseV3 is JsonObject ro && ro["code"] is JsonValue cv && cv.TryGetValue<long>(out long code) && code != 0)
                throw new BackendException("provider-validation", ProviderHttp.String(ro["message"]) ?? "Tripo3D rejected the request.");
            string issuedV3 = ProviderHttp.String(At(responseV3, "/data/task_id"))
                ?? ProviderHttp.RequiredString(At(responseV3, "/task_id"));
            return ($"v3:{issuedV3}", null);
        }

        string submitPath = mapping.SubmitPath;
        string? statusPrefix = null;
        JsonObject payload = body;
        if (body.ContainsKey("__submitPath") || body.ContainsKey("__statusPrefix"))
        {
            submitPath = ProviderHttp.String(body["__submitPath"]) ?? mapping.SubmitPath;
            statusPrefix = ProviderHttp.String(body["__statusPrefix"]);
            payload = (JsonObject)body.DeepClone();
            payload.Remove("__submitPath");
            payload.Remove("__statusPrefix");
        }

        JsonNode response = await PostWithTransientRetryAsync(() => http.Json(submitPath, HttpMethod.Post, payload, token), token).ConfigureAwait(false);
        if (mapping.JobIdPath is null)
            return (null, await GetResults(response, token, extensionOverride).ConfigureAwait(false));
        string issuedId = ProviderHttp.RequiredString(At(response, mapping.JobIdPath));
        return (!string.IsNullOrEmpty(statusPrefix) ? $"{statusPrefix}:{issuedId}" : issuedId, null);
    }

    private static async Task<JsonNode> PostWithTransientRetryAsync(Func<Task<JsonNode>> send, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await send().ConfigureAwait(false);
            }
            catch (ProviderHttpError err) when (attempt < 2 && err.Status is HttpStatusCode.NotFound or HttpStatusCode.TooManyRequests)
            {
                await Task.Delay(800 * (attempt + 1), token).ConfigureAwait(false);
            }
        }
    }

    internal async Task<ProviderResult> Poll(string id, CancellationToken token, string? extensionOverride = null, Guid? taskId = null)
    {
        if (IsTripoApi(http.Endpoint, mapping) && id.StartsWith("v3:", StringComparison.Ordinal))
        {
            string rawId = id[3..];
            var v3Resp = await http.TripoV3Json($"tasks/{Uri.EscapeDataString(rawId)}", HttpMethod.Get, null, token).ConfigureAwait(false);
            string v3State = ProviderHttp.String(At(v3Resp, "/data/status")) ?? ProviderHttp.RequiredString(At(v3Resp, "/status"));
            if (v3State is "failed" or "cancelled" or "banned" or "expired" || v3State == mapping.FailureState)
                return new(false, [], ActualCost(v3Resp), "provider-execution-failed");
            if (v3State is "success" or "succeeded" || v3State == mapping.SuccessState)
                return await GetResults(v3Resp, token, extensionOverride).ConfigureAwait(false);
            return new(true, [], Progress: BuildTaskProgress(v3Resp, v3State, taskId));
        }

        if (IsTencentHunyuanApi(http.Endpoint, mapping))
            return await PollTencentHunyuanAsync(id, token, extensionOverride, taskId).ConfigureAwait(false);

        string pollRoute = FillJobRoute(mapping.StatusPath!, id);
        if (IsMeshyApi(http.Endpoint, mapping) && id.Contains(':'))
        {
            string[] parts = id.Split(':', 2);
            pollRoute = $"{parts[0]}/{Uri.EscapeDataString(parts[1])}";
        }

        var response = await http.Json(pollRoute, token: token).ConfigureAwait(false);
        string state = ProviderHttp.RequiredString(At(response, mapping.StatePath!));
        if (state == mapping.FailureState) return new(false, [], ActualCost(response), "provider-execution-failed");
        if (state == mapping.SuccessState) return await GetResults(response, token, extensionOverride).ConfigureAwait(false);

        return new(true, [], Progress: BuildTaskProgress(response, state, taskId));
    }

    private static TaskProgress? BuildTaskProgress(JsonNode response, string state, Guid? taskId)
    {
        if (!taskId.HasValue) return null;
        long? pct = ReadInt64(At(response, "/data/progress")) ?? ReadInt64(At(response, "/progress"));
        long? left = ReadInt64(At(response, "/data/running_left_time")) ?? ReadInt64(At(response, "/running_left_time"));
        int? clampedPct = pct.HasValue ? (int)Math.Clamp(pct.Value, 0, 99) : null;
        return new TaskProgress(taskId.Value, null, clampedPct, clampedPct.HasValue ? 100 : null, null,
            Percent: clampedPct, EstimatedRemainingSeconds: left is > 0 ? left : null, Stage: state);
    }

    private async Task<ProviderResult> PollTencentHunyuanAsync(string id, CancellationToken token, string? extensionOverride, Guid? taskId)
    {
        string[] parts = id.Split(':', 2);
        string queryAction = parts.Length == 2 ? parts[0] : "QueryHunyuanTo3DProJob";
        string jobId = parts.Length == 2 ? parts[1] : id;
        JsonNode response = await http.TencentAction(queryAction, new JsonObject { ["JobId"] = jobId }, token).ConfigureAwait(false);
        string status = ProviderHttp.RequiredString(At(response, mapping.StatePath ?? "/Response/Status"));
        if (status == (mapping.FailureState ?? "FAIL"))
            return new(false, [], ActualCost(response), "provider-execution-failed");
        if (status == (mapping.SuccessState ?? "DONE"))
        {
            var files = new List<ProviderAsset>();
            if (At(response, mapping.ResultPath) is JsonArray arr && arr.Count > 0)
            {
                string desired = (extensionOverride ?? mapping.ResultExtension).TrimStart('.');
                JsonObject? chosen = arr.OfType<JsonObject>()
                    .FirstOrDefault(o => string.Equals(ProviderHttp.String(o["Type"]), desired, StringComparison.OrdinalIgnoreCase))
                    ?? arr.OfType<JsonObject>().FirstOrDefault(o => !string.IsNullOrWhiteSpace(ProviderHttp.String(o[mapping.ResultUrlKey ?? "Url"])));
                if (chosen is not null && ProviderHttp.String(chosen[mapping.ResultUrlKey ?? "Url"]) is { Length: > 0 } url)
                {
                    string? rawType = ProviderHttp.String(chosen["Type"]);
                    string ext = !string.IsNullOrWhiteSpace(rawType) ? "." + rawType.Trim().ToLowerInvariant() : (extensionOverride ?? mapping.ResultExtension);
                    if (!ExtensionAllowed(ext)) ext = extensionOverride ?? mapping.ResultExtension;
                    byte[] bytes = await http.ResultAsset(url, token).ConfigureAwait(false);
                    files.Add(new ProviderAsset(ext, bytes));
                }
            }
            return new(false, [.. files], ActualCost(response));
        }
        TaskProgress? prog = taskId.HasValue
            ? new TaskProgress(taskId.Value, null, null, null, null, Stage: status)
            : null;
        return new(true, [], Progress: prog);
    }

    private static long? ReadInt64(JsonNode? node) =>
        node is JsonValue v && (v.TryGetValue<long>(out long i) ? i : v.TryGetValue<double>(out double d) ? (long?)Math.Round(d) : null) is long res
            ? res
            : null;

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
        if (result is null && IsTripoApi(http.Endpoint, mapping))
            result = At(response, "/data/output");
        var values = result is JsonArray list ? list.ToArray() : new[] { result };
        if (values.Length > 8)
            throw new BackendException("provider-output-count", "The endpoint returned more than eight outputs.");
        string extension = extensionOverride ?? mapping.ResultExtension;
        var files = new List<ProviderAsset>();
        foreach (var item in values)
        {
            string? scalar = item is JsonObject ? null : ProviderHttp.String(item);
            bool scalarIsUrl = scalar is not null &&
                (scalar.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                 scalar.StartsWith("http://", StringComparison.OrdinalIgnoreCase));
            string? encoded = item is JsonObject file
                ? ProviderHttp.String(file[!string.IsNullOrWhiteSpace(mapping.ResultDataKey) ? mapping.ResultDataKey : "base64"])
                : (scalarIsUrl ? null : scalar);
            string? url = item is JsonObject value
                ? ResolveResultUrl(value, !string.IsNullOrWhiteSpace(mapping.ResultUrlKey) ? mapping.ResultUrlKey : "url") ??
                    (IsTripoApi(http.Endpoint, mapping) ? ResolveResultUrl(value, "model_url,pbr_model,model,base_model,rigged_model") : null)
                : (scalarIsUrl ? scalar : null);
            if (encoded is null && url is null) continue;
            byte[] bytes;
            int downloadLimit = IsVideoFileExtension(extension) ? ProviderHttp.VideoResultLimit : ProviderHttp.AssetLimit;
            if (encoded is not null)
            {
                try { bytes = Convert.FromBase64String(encoded); }
                catch (FormatException) { throw new BackendException("invalid-provider-response", "The result is not a valid base64 file."); }
                if (bytes.Length > downloadLimit) throw new BackendException("provider-content-too-large", "The result exceeds the supported download limit.");
            }
            else bytes = await http.ResultAsset(url!, token, downloadLimit).ConfigureAwait(false);
            files.Add(new ProviderAsset(extension, bytes));
            if (files.Sum(file => (long)file.Bytes.Length) > downloadLimit)
                throw new BackendException("provider-content-too-large", "The combined results exceed the supported download limit.");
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
    private static bool IsVideoFileExtension(string? ext) => ext?.ToLowerInvariant() is ".mp4" or ".webm" or ".mov" or ".mkv" or ".avi" or ".mpeg" or ".mpg";
    internal static bool ExtensionAllowed(string? extension) => extension?.ToLowerInvariant() is
        ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".tiff" or ".bmp" or ".glb" or ".obj" or ".fbx" or ".stl" or ".usd" or ".usdz" or
        ".mp4" or ".webm" or ".mov" or ".mkv" or ".avi" or ".wav" or ".mp3" or ".flac";
}
