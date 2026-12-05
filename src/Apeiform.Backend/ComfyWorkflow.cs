using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Apeiform.Contracts;

namespace Apeiform.Backend;

internal sealed class ComfyWorkflow(ProviderHttp http)
{
    internal static JsonObject Parse(ProviderModel model)
    {
        if (model.Workflow is not { Length: > 0 and <= 300000 })
            throw ProviderRegistry.Invalid("Import a ComfyUI workflow exported in API format (up to 300 KB).");
        JsonObject? graph;
        try { graph = JsonNode.Parse(model.Workflow) as JsonObject; }
        catch (JsonException) { throw ProviderRegistry.Invalid("The imported workflow is not valid JSON."); }
        if (graph is null || graph.Count is < 1 or > 512 || graph.Any(pair => !IsNodeId(pair.Key) || pair.Value is not JsonObject node ||
            node["inputs"] is not JsonObject inputs || ProviderHttp.String(node["class_type"]) is not { Length: > 0 and <= 128 } || !SafeInputs(inputs)))
            throw ProviderRegistry.Invalid("Use an API workflow with valid nodes and no embedded authentication values.");
        if (model.Outputs is { } outputs && (outputs.Length > 64 || outputs.Any(node => node is null || !graph.ContainsKey(node)) ||
            outputs.Distinct(StringComparer.Ordinal).Count() != outputs.Length))
            throw ProviderRegistry.Invalid("Select distinct existing workflow nodes for formal results.");
        if (model.OutputEndpoints is { } endpoints)
        {
            if (endpoints.Length > 64 ||
                endpoints.Any(ep => ep is null || string.IsNullOrWhiteSpace(ep.Node) || !graph.ContainsKey(ep.Node) ||
                    ep.Label is { Length: > 120 } || ep.ExpectedCount is < 1 or > 8) ||
                endpoints.Select(ep => ep.Node).Distinct(StringComparer.Ordinal).Count() != endpoints.Length)
                throw ProviderRegistry.Invalid("Select distinct existing workflow nodes with valid display labels and counts for formal results.");
            if (endpoints.Sum(ep => ep.ExpectedCount ?? 1) > 8)
                throw ProviderRegistry.Invalid("Configured formal outputs across endpoints cannot exceed 8.");
        }
        if (model.Ignored is { } ignored && (ignored.Length > 1024 || ignored.Any(item => string.IsNullOrWhiteSpace(item) || item.Length > 200)))
            throw ProviderRegistry.Invalid("Ignored workflow entries must be valid node or input identifiers.");
        if (model.Pinned is { } pinned && (pinned.Length > 1024 || pinned.Any(item => string.IsNullOrWhiteSpace(item) || item.Length > 200)))
            throw ProviderRegistry.Invalid("Pinned workflow entries must be valid node input identifiers.");
        if (model.DefaultsOnly is { } defaultsOnly && (defaultsOnly.Length > 1024 || defaultsOnly.Any(item => string.IsNullOrWhiteSpace(item) || item.Length > 200)))
            throw ProviderRegistry.Invalid("Default-only workflow entries must be valid node input identifiers.");
        if (model.BindingVersion is not (null or 1 or 2))
            throw ProviderRegistry.Invalid("Workflow binding version must be 1 or 2.");
        var bindings = model.Bindings ?? [];
        if (bindings.Length > 128 || bindings.Any(binding => binding is null || binding.Index is < 0 or > 127 ||
            binding.Source is not ("text" or "positive" or "negative" or "image" or "mask" or "model" or "video" or "audio") ||
            binding.Node is null || binding.Input is null || IsCredentialField(binding.Input) ||
            graph[binding.Node]?["inputs"] is not JsonObject inputs || !inputs.ContainsKey(binding.Input) ||
            inputs[binding.Input] is JsonArray or JsonObject) || bindings.Select(binding => (binding.Node, binding.Input)).Distinct().Count() != bindings.Length)
            throw ProviderRegistry.Invalid("Map each text or asset reference to a separate literal workflow input.");

        // Preserve executable API fields. UI workflow metadata has no role in submission.
        foreach (var node in graph.Select(pair => pair.Value!.AsObject()))
            foreach (var key in node.Select(pair => pair.Key).Where(key => key is not ("class_type" or "inputs")).ToArray())
                node.Remove(key);
        return graph;
    }

    internal static WorkflowOutputEndpoint[] ResolveEndpoints(ProviderModel model) =>
        model.OutputEndpoints is { Length: > 0 } endpoints ? endpoints :
        model.Outputs is { Length: > 0 } outputs ? outputs.Select(node => new WorkflowOutputEndpoint(node)).ToArray() : [];

    internal static void ValidateImportOutputs(ProviderModel model, JsonObject graph)
    {
        if (ResolveEndpoints(model).Length > 0) return;
        var dependencies = graph.SelectMany(node => node.Value!["inputs"]!.AsObject().Select(input => input.Value))
            .OfType<JsonArray>().Where(link => link.Count == 2 && link[1] is JsonValue slot && slot.TryGetValue<int>(out _))
            .Select(link => ProviderHttp.String(link[0])).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (graph.Count(node => !dependencies.Contains(node.Key) && ProviderHttp.String(node.Value!["class_type"]) != "PreviewImage") > 1)
            throw new BackendException("workflow-outputs-required", "Choose one or more formal output nodes before saving the imported workflow.");
    }

    private static bool SafeInputs(JsonNode? node) => node switch
    {
        JsonObject obj => obj.All(field => !(IsCredentialField(field.Key) && field.Value is not null) && SafeInputs(field.Value)),
        JsonArray array => array.All(SafeInputs),
        _ => true
    };

    private static bool IsNodeId(string id) => id.Length is > 0 and <= 100 && id.All(value => char.IsAsciiLetterOrDigit(value) || value is ':' or '_' or '-');

    internal static bool IsCredentialField(string name)
    {
        string key = name.Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
        return key is "apikey" or "authorization" or "password" or "accesstoken" or "token" or "secret" or "credential" or "clientsecret";
    }

    internal async Task<Dictionary<string, Dictionary<string, ComfyFieldSpec>>> ReadNodeInfo(string[] classTypes, CancellationToken token)
    {
        var result = new Dictionary<string, Dictionary<string, ComfyFieldSpec>>(StringComparer.Ordinal);
        foreach (string classType in classTypes.Where(ct => !string.IsNullOrWhiteSpace(ct) && ct.Length <= 128 && !ct.Any(char.IsControl) && !ct.Contains('/') && !ct.Contains('\\'))
            .Distinct(StringComparer.Ordinal).Take(128))
        {
            JsonNode response;
            try { response = await http.Json("object_info/" + Uri.EscapeDataString(classType), token: token).ConfigureAwait(false); }
            catch (Exception error) when (error is ProviderHttpError or BackendException or HttpRequestException or OperationCanceledException or IOException)
            { continue; }
            if (response[classType]?["input"] is not JsonObject inputSection) continue;
            var fields = new Dictionary<string, ComfyFieldSpec>(StringComparer.Ordinal);
            foreach (string sectionName in new[] { "required", "optional" })
            {
                if (inputSection[sectionName] is not JsonObject section) continue;
                foreach (var (fieldName, rawSpec) in section)
                {
                    if (IsCredentialField(fieldName) || rawSpec is not JsonArray arr || arr.Count == 0) continue;
                    if (ParseFieldSpec(arr) is { } spec) fields[fieldName] = spec;
                }
            }
            if (fields.Count > 0) result[classType] = fields;
        }
        return result;
    }

    private static ComfyFieldSpec? ParseFieldSpec(JsonArray spec)
    {
        var meta = spec.Count > 1 ? spec[1] as JsonObject : null;
        if (spec[0] is JsonArray list)
        {
            string[] choices = list.Select(ReadChoice).OfType<string>().Distinct(StringComparer.Ordinal).Take(500).ToArray();
            return new ComfyFieldSpec("choice", choices);
        }
        string? kind = ProviderHttp.String(spec[0]);
        if (kind == "COMBO" && meta?["options"] is JsonArray comboOptions)
        {
            string[] choices = comboOptions.Select(ReadChoice).OfType<string>().Distinct(StringComparer.Ordinal).Take(500).ToArray();
            return new ComfyFieldSpec("choice", choices);
        }
        return kind switch
        {
            "INT" => new ComfyFieldSpec("int", null, Number(meta?["min"]), Number(meta?["max"]), Number(meta?["step"])),
            "FLOAT" => new ComfyFieldSpec("float", null, Number(meta?["min"]), Number(meta?["max"]), Number(meta?["step"])),
            "BOOLEAN" => new ComfyFieldSpec("boolean"),
            "STRING" => new ComfyFieldSpec("string"),
            { Length: > 0 } => new ComfyFieldSpec("unknown", RawType: kind),
            _ => null,
        };
    }

    private static string? ReadChoice(JsonNode? node)
    {
        if (node is not JsonValue val) return null;
        if (val.TryGetValue<string>(out var s)) return s;
        if (val.TryGetValue<long>(out var l)) return l.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (val.TryGetValue<double>(out var d)) return d.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return null;
    }

    private static double? Number(JsonNode? node) =>
        node is JsonValue val && val.TryGetValue<double>(out double d) && double.IsFinite(d) ? d : null;

    internal async Task<ProviderDiagnostic> Diagnose(CancellationToken token)
    {
        var system = await http.Json("system_stats", token: token).ConfigureAwait(false);
        if (system["system"] is not JsonObject) throw ProviderRegistry.Invalid("This endpoint did not identify itself as a ComfyUI instance.");
        return new(true, ProviderHttp.String(system["system"]?["comfyui_version"]), []);
    }

    internal async Task<string[]> ListWorkflows(CancellationToken token)
    {
        try
        {
            var listing = await http.Json("userdata?dir=workflows&recurse=true", token: token).ConfigureAwait(false);
            if (listing is not JsonArray files) throw ProviderRegistry.Invalid("The instance did not return a workflow file listing.");
            return files.Select(ProviderHttp.String).OfType<string>().Where(IsWorkflowFile)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).Take(500).ToArray();
        }
        catch (ProviderHttpError error) when (error.Status == System.Net.HttpStatusCode.NotFound) { return []; }
    }

    internal async Task<ProviderWorkflowFile> ReadWorkflow(string file, CancellationToken token)
    {
        if (!IsWorkflowFile(file)) throw ProviderRegistry.Invalid("Choose an API-format JSON file under the instance's workflows folder.");
        var fetched = await http.Json("userdata/" + Uri.EscapeDataString("workflows/" + file), token: token).ConfigureAwait(false);
        string name = Path.GetFileNameWithoutExtension(file);
        var model = new ProviderModel("import", name, fetched.ToJsonString());
        return new ProviderWorkflowFile(name, Parse(model).ToJsonString());
    }

    private static bool IsWorkflowFile(string? path) => path is not null && SafeRelative(path) &&
        path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !path.Contains(':') && Path.GetFileNameWithoutExtension(path).Length <= 160;

    internal sealed record SlotResolution(string Node, string Input, string Source, int Index, bool Required, bool UsedDefault,
        Guid? InputNodeId, string? InputLabel, int? InputIndex = null);

    internal static SlotResolution[] PlanBindings(ProviderModel model, FrozenInput[] inputs)
    {
        var bindings = model.Bindings ?? [];
        bool categorized = (model.BindingVersion ?? 1) >= 2;
        bool hasNegativeBinding = bindings.Any(b => b.Source == "negative");
        var indexed = inputs.Select((input, idx) => (Input: input, Index: idx)).ToArray();
        var consumed = new HashSet<int>();
        var planned = new List<SlotResolution>(bindings.Length);
        foreach (var binding in bindings)
        {
            var pool = binding.Source switch
            {
                "positive" => indexed.Where(item => item.Input.Text is not null && item.Input.TextRole != "negative").ToArray(),
                "negative" => indexed.Where(item => item.Input.Text is not null && item.Input.TextRole == "negative").ToArray(),
                "text" => indexed.Where(item => item.Input.Text is not null && (!hasNegativeBinding || item.Input.TextRole != "negative")).ToArray(),
                _ when categorized => indexed.Where(item => item.Input.Text is null && (item.Input.AssetKind ?? "image") == binding.Source).ToArray(),
                _ => indexed.Where(item => item.Input.Text is null).ToArray(),
            };
            if (binding.Index >= pool.Length)
            {
                if (!binding.Required)
                {
                    planned.Add(new(binding.Node, binding.Input, binding.Source, binding.Index, false, UsedDefault: true, null, null, null));
                    continue;
                }
                if (categorized && binding.Source is not ("text" or "positive" or "negative") &&
                    indexed.Any(item => !consumed.Contains(item.Index) && item.Input.Text is null && (item.Input.AssetKind ?? "image") != binding.Source &&
                        !bindings.Any(other => other.Source == (item.Input.AssetKind ?? "image"))))
                {
                    throw new BackendException("workflow-input-type",
                        $"Workflow slot #{binding.Node}.{binding.Input} expects {binding.Source} #{binding.Index + 1}, which does not match the selected reference type.");
                }
                throw new BackendException("workflow-input-missing",
                    $"Workflow slot #{binding.Node}.{binding.Input} requires {binding.Source} reference #{binding.Index + 1}.");
            }
            var (chosen, chosenIndex) = pool[binding.Index];
            if (binding.Source is not ("text" or "positive" or "negative") && chosen.AssetKind is { } ak && ak != binding.Source)
                throw new BackendException("workflow-input-type",
                    $"Workflow slot #{binding.Node}.{binding.Input} expects {binding.Source}, got {ak}.");
            consumed.Add(chosenIndex);
            planned.Add(new(binding.Node, binding.Input, binding.Source, binding.Index, binding.Required, UsedDefault: false,
                chosen.NodeId, chosen.Text is not null ? (chosen.TextRole ?? "normal") : chosen.AssetKind, chosenIndex));
        }
        var extraItem = indexed.FirstOrDefault(item => !consumed.Contains(item.Index));
        if (extraItem.Input is { } extra)
        {
            string kindDesc = extra.Text is not null ? $"text ({extra.TextRole ?? "normal"})" : (extra.AssetKind ?? extra.Kind);
            throw new BackendException("workflow-input-unmapped",
                $"Selected {kindDesc} input node ({extra.NodeId}) is not mapped to any slot in this workflow.");
        }
        return [.. planned];
    }

    internal async Task<JsonObject> Prepare(ProviderModel model, GenerationTask task,
        Func<FrozenInput, CancellationToken, ProviderSource> open, CancellationToken token)
    {
        JsonObject graph = Parse(model);
        ValidateLinks(graph);
        ApplyParameters(graph, model, task.Settings.Parameters);
        var endpoints = await ValidateAndSelectOutputs(graph, model, token).ConfigureAwait(false);
        var slots = await MapReferences(graph, model, task, open,
            async (asset, expected, id, index, cancellation) => JsonValue.Create(await Upload(asset, expected, id, index, cancellation).ConfigureAwait(false)), token).ConfigureAwait(false);
        return new JsonObject
        {
            ["graph"] = graph,
            ["outputs"] = JsonSerializer.SerializeToNode(endpoints.Select(ep => ep.Node).ToArray()),
            ["endpoints"] = JsonSerializer.SerializeToNode(endpoints, PipeProtocol.Json),
            ["slots"] = slots,
            ["parameters"] = task.Settings.Parameters is { Length: > 0 } p ? JsonNode.Parse(p) : null,
        };
    }

    private static void ValidateLinks(JsonObject graph)
    {
        foreach (var (nodeId, node) in graph)
        {
            if (node?["inputs"] is not JsonObject inputs) continue;
            foreach (var (inputName, raw) in inputs)
            {
                if (raw is JsonArray link && link.Count == 2 && ProviderHttp.String(link[0]) is { } sourceId &&
                    link[1] is JsonValue slot && slot.TryGetValue<int>(out _) && !graph.ContainsKey(sourceId))
                    throw new BackendException("workflow-link-missing",
                        $"Workflow node #{nodeId}.{inputName} references missing node #{sourceId}.");
            }
        }
    }

    internal static async Task<JsonArray> MapReferences(JsonObject graph, ProviderModel model, GenerationTask task,
        Func<FrozenInput, CancellationToken, ProviderSource> open,
        Func<ProviderSource, string, Guid, int, CancellationToken, Task<JsonNode?>> upload, CancellationToken token)
    {
        var planned = PlanBindings(model, task.Inputs);
        var uploaded = new Dictionary<(int, string), JsonNode?>();
        var slotTrace = new JsonArray();
        foreach (var slot in planned)
        {
            if (slot.UsedDefault || slot.InputIndex is not int inputIdx)
            {
                slotTrace.Add(new JsonObject
                {
                    ["node"] = slot.Node,
                    ["input"] = slot.Input,
                    ["source"] = slot.Source,
                    ["index"] = slot.Index,
                    ["required"] = slot.Required,
                    ["usedDefault"] = true,
                    ["value"] = graph[slot.Node]!["inputs"]![slot.Input]?.DeepClone(),
                });
                continue;
            }
            var input = task.Inputs[inputIdx];
            JsonNode? value;
            if (input.Text is { } prompt) value = JsonValue.Create(prompt);
            else if (!uploaded.TryGetValue((inputIdx, slot.Source), out value))
            {
                value = await upload(open(input, token), slot.Source, task.TaskId, slot.Index, token).ConfigureAwait(false);
                uploaded.Add((inputIdx, slot.Source), value);
            }
            graph[slot.Node]!["inputs"]![slot.Input] = value?.DeepClone();
            slotTrace.Add(new JsonObject
            {
                ["node"] = slot.Node,
                ["input"] = slot.Input,
                ["source"] = slot.Source,
                ["index"] = slot.Index,
                ["required"] = slot.Required,
                ["usedDefault"] = false,
                ["inputNodeId"] = input.NodeId.ToString("D"),
                ["value"] = value?.DeepClone(),
            });
        }
        return slotTrace;
    }

    internal static void ApplyParameters(JsonObject graph, WorkflowBinding[] bindings, string? parameters) =>
        ApplyParameters(graph, new ProviderModel("wf", "wf", Bindings: bindings), parameters);

    internal static void ApplyParameters(JsonObject graph, ProviderModel model, string? parameters)
    {
        if (parameters is null) return;
        if (parameters.Length > 48000) throw ProviderRegistry.Invalid("Workflow parameter changes exceed 48 KB.");
        JsonObject? selected;
        try { selected = JsonNode.Parse(parameters) as JsonObject; }
        catch (JsonException) { throw ProviderRegistry.Invalid("The workflow parameter changes are invalid."); }
        if (selected is null) throw ProviderRegistry.Invalid("The workflow parameter changes are invalid.");
        var bindings = model.Bindings ?? [];
        var ignored = (model.Ignored ?? []).ToHashSet(StringComparer.Ordinal);
        var defaultsOnly = (model.DefaultsOnly ?? []).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, replacement) in selected)
        {
            if (graph[id]?["inputs"] is not JsonObject inputs || replacement is not JsonObject values || ignored.Contains(id))
                throw ProviderRegistry.Invalid($"Workflow node #{id} does not accept parameter changes.");
            string? classType = ProviderHttp.String(graph[id]?["class_type"]);
            Dictionary<string, ComfyFieldSpec>? nodeSpecs = classType is not null && model.Schema is not null &&
                model.Schema.TryGetValue(classType, out var foundSpecs) ? foundSpecs : null;
            foreach (var (key, value) in values)
            {
                string fieldKey = $"{id}.{key}";
                if (!inputs.ContainsKey(key) || IsCredentialField(key) || ignored.Contains(fieldKey) || defaultsOnly.Contains(fieldKey) ||
                    bindings.Any(binding => binding.Node == id && binding.Input == key) ||
                    inputs[key] is not JsonValue original || value is not JsonValue changed)
                    throw ProviderRegistry.Invalid($"Parameter #{id}.{key} cannot be overridden on the canvas.");

                ComfyFieldSpec? spec = nodeSpecs is not null && nodeSpecs.TryGetValue(key, out var fs) ? fs : null;
                string origRaw = original.ToJsonString();
                bool origIsInteger = spec?.Type != "float" && original.GetValueKind() == JsonValueKind.Number &&
                    !origRaw.Contains('.') && !origRaw.Contains('e', StringComparison.OrdinalIgnoreCase);
                if (origIsInteger)
                {
                    if (changed.GetValueKind() == JsonValueKind.String && changed.TryGetValue<string>(out string? digits) &&
                        IsSignedIntegerToken(digits))
                    {
                        inputs[key] = JsonNode.Parse(digits)!;
                        continue;
                    }
                    if (changed.GetValueKind() == JsonValueKind.Number && IsSignedIntegerToken(changed.ToJsonString()))
                    {
                        inputs[key] = changed.DeepClone();
                        continue;
                    }
                    throw ProviderRegistry.Invalid($"Parameter #{id}.{key} requires an integer value.");
                }

                if (original.GetValueKind() != changed.GetValueKind() &&
                    (original.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False) ||
                     changed.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)))
                    throw ProviderRegistry.Invalid($"Parameter #{id}.{key} must match the original value type.");
                inputs[key] = value.DeepClone();
            }
        }
    }

    private static bool IsSignedIntegerToken(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 32) return false;
        int start = text[0] == '-' ? 1 : 0;
        if (start >= text.Length) return false;
        for (int i = start; i < text.Length; i++)
            if (!char.IsAsciiDigit(text[i])) return false;
        return text.Length - start == 1 || text[start] != '0';
    }

    private async Task<WorkflowOutputEndpoint[]> ValidateAndSelectOutputs(JsonObject graph, ProviderModel model, CancellationToken token)
    {
        var output = new List<string>();
        var bindings = model.Bindings ?? [];
        foreach (var group in graph.GroupBy(pair => ProviderHttp.RequiredString(pair.Value?["class_type"])))
        {
            var metadata = await http.Json("object_info/" + Uri.EscapeDataString(group.Key), token: token).ConfigureAwait(false);
            if (metadata[group.Key] is not JsonObject info)
            {
                string ids = string.Join(", ", group.Select(p => $"#{p.Key}"));
                throw new BackendException("missing-workflow-node", $"The ComfyUI instance does not provide node type {group.Key} (used by {ids}).");
            }
            if (info["api_node"]?.GetValue<bool>() == true)
                throw new BackendException("partner-node-unavailable", "This workflow includes an externally billed API node.");
            if (info["output_node"]?.GetValue<bool>() == true && group.Key != "PreviewImage") output.AddRange(group.Select(pair => pair.Key));

            var specs = ExtractFieldSpecs(info);
            foreach (var (nodeId, rawNode) in group)
            {
                if (rawNode?["inputs"] is not JsonObject nodeInputs) continue;
                foreach (var (inName, inValue) in nodeInputs)
                {
                    if (inValue is not JsonValue jv || bindings.Any(b => b.Node == nodeId && b.Input == inName)) continue;
                    if (!specs.TryGetValue(inName, out var spec) || spec.Type != "choice" || spec.Choices is not { } choices) continue;
                    if (ReadChoice(jv) is { } chosen && !choices.Contains(chosen, StringComparer.Ordinal) &&
                        (choices.Length > 0 || !string.IsNullOrEmpty(chosen)))
                    {
                        throw new BackendException("workflow-enum-missing",
                            $"Workflow node #{nodeId} ({group.Key}).{inName} value '{chosen}' is missing on this ComfyUI instance.");
                    }
                }
            }
        }
        var configured = ResolveEndpoints(model);
        if (configured.Length > 0)
        {
            var missingEp = configured.FirstOrDefault(ep => !output.Contains(ep.Node));
            if (missingEp is not null)
                throw new BackendException("workflow-output-invalid", $"Formal output endpoint #{missingEp.Node} ({missingEp.Label ?? missingEp.Node}) is not a valid output node on this instance.");
            return configured;
        }
        if (output.Count != 1)
            throw new BackendException("workflow-outputs-required", "Select the formal output nodes in the workflow settings before submitting.");
        return [new WorkflowOutputEndpoint(output[0])];
    }

    private static Dictionary<string, ComfyFieldSpec> ExtractFieldSpecs(JsonObject info)
    {
        var fields = new Dictionary<string, ComfyFieldSpec>(StringComparer.Ordinal);
        if (info["input"] is not JsonObject inputSection) return fields;
        foreach (string sectionName in new[] { "required", "optional" })
        {
            if (inputSection[sectionName] is not JsonObject section) continue;
            foreach (var (fieldName, rawSpec) in section)
            {
                if (IsCredentialField(fieldName) || rawSpec is not JsonArray arr || arr.Count == 0) continue;
                if (ParseFieldSpec(arr) is { } spec) fields[fieldName] = spec;
            }
        }
        return fields;
    }

    private async Task<string> Upload(ProviderSource source, string expected, Guid taskId, int index, CancellationToken token)
    {
        if (source.Kind != expected)
            throw new BackendException("workflow-input-type", "The selected reference does not match this workflow slot's asset type.");
        using var body = new MultipartFormDataContent();
        var contents = new ByteArrayContent(source.Bytes);
        string mime = source.Extension.ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".mp4" => "video/mp4",
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            ".wav" => "audio/wav",
            ".mp3" => "audio/mpeg",
            _ => "application/octet-stream",
        };
        contents.Headers.ContentType = new MediaTypeHeaderValue(mime);
        body.Add(contents, "image", $"apeiform-{taskId:N}-{index}{source.Extension}");
        body.Add(new StringContent("input"), "type");
        var response = await http.ReadJson("upload/image", HttpMethod.Post, body, token).ConfigureAwait(false);
        string filename = ProviderHttp.RequiredString(response["name"]);
        string subfolder = ProviderHttp.String(response["subfolder"]) ?? "";
        if (!SafeRelative(filename) || filename.Contains('/') || (subfolder.Length != 0 && !SafeRelative(subfolder)))
            throw new BackendException("invalid-provider-response", "The instance returned an invalid reference name.");
        return subfolder.Length == 0 ? filename : subfolder + "/" + filename;
    }

    internal async Task<string> Submit(JsonNode snapshot, Guid client, CancellationToken token)
    {
        var response = await http.Json("prompt", HttpMethod.Post, new JsonObject
        {
            ["prompt"] = snapshot["graph"]!.DeepClone(),
            ["client_id"] = client.ToString("D")
        }, token).ConfigureAwait(false);
        return ProviderHttp.RequiredString(response["prompt_id"]);
    }

    internal async Task<ProviderResult> Poll(string id, JsonNode snapshot, int expectedCount, CancellationToken token)
    {
        var response = await http.Json("history/" + Uri.EscapeDataString(id), token: token).ConfigureAwait(false);
        if (response[id] is not JsonObject entry) return new(true, []);
        if (ProviderHttp.String(entry["status"]?["status_str"]) == "error") return new(false, [], Error: "workflow-execution-failed");
        if (entry["status"]?["completed"]?.GetValue<bool>() != true) return new(true, []);

        WorkflowOutputEndpoint[] endpoints = snapshot["endpoints"]?.Deserialize<WorkflowOutputEndpoint[]>(PipeProtocol.Json)
            ?? snapshot["outputs"]!.Deserialize<string[]>()!.Select(node => new WorkflowOutputEndpoint(node)).ToArray();

        int totalOutputs = 0;
        var collected = new List<(WorkflowOutputEndpoint Endpoint, JsonObject[] Descriptors)>(endpoints.Length);
        foreach (var ep in endpoints)
        {
            var descriptors = new List<JsonObject>();
            if (entry["outputs"]?[ep.Node] is JsonObject output)
            {
                foreach (JsonArray list in output.Select(item => item.Value).OfType<JsonArray>())
                    foreach (JsonObject descriptor in list.OfType<JsonObject>())
                        if (ProviderHttp.String(descriptor["type"]) == "output") descriptors.Add(descriptor);
            }
            totalOutputs += descriptors.Count;
            collected.Add((ep, [.. descriptors]));
        }

        if (totalOutputs > 8)
            return new(false, [], Error: "workflow-output-count");

        var items = new List<ProviderOutputItem>(Math.Max(totalOutputs, endpoints.Length));
        var assets = new List<ProviderAsset>(totalOutputs);
        foreach (var (ep, descriptors) in collected)
        {
            if (descriptors.Length == 0)
            {
                items.Add(new ProviderOutputItem(null, ep.Node, ep.Label, 0,
                    $"Endpoint #{ep.Node} ({ep.Label ?? ep.Node}) produced no formal output."));
                continue;
            }
            for (int idx = 0; idx < descriptors.Length; idx++)
            {
                var descriptor = descriptors[idx];
                try
                {
                    string name = ProviderHttp.RequiredString(descriptor["filename"]);
                    string folder = ProviderHttp.String(descriptor["subfolder"]) ?? "";
                    if (!SafeRelative(name) || name.Contains('/') || (folder.Length != 0 && !SafeRelative(folder)))
                        throw new BackendException("invalid-provider-response", "The instance returned an invalid result filename.");
                    string path = $"view?type=output&filename={Uri.EscapeDataString(name)}&subfolder={Uri.EscapeDataString(folder)}";
                    string ext = Path.GetExtension(name);
                    int limit = ext.ToLowerInvariant() is ".mp4" or ".webm" or ".mov" or ".mkv" or ".avi"
                        ? ProviderHttp.VideoResultLimit : ProviderHttp.AssetLimit;
                    byte[] bytes = await http.Asset(path, token, limit).ConfigureAwait(false);
                    var asset = new ProviderAsset(ext, bytes);
                    assets.Add(asset);
                    items.Add(new ProviderOutputItem(asset, ep.Node, ep.Label, idx));
                }
                catch (Exception error) when (error is ProviderHttpError or BackendException or HttpRequestException or IOException)
                {
                    items.Add(new ProviderOutputItem(null, ep.Node, ep.Label, idx,
                        $"Endpoint #{ep.Node} ({ep.Label ?? ep.Node}) result #{idx + 1} failed: {ProviderHttp.RequestError(error).Message}"));
                }
            }
        }
        return new(false, [.. assets], Items: [.. items]);
    }

    private static bool SafeRelative(string name) => name.Length is > 0 and <= 512 && !name.Contains('\\') &&
        name.Split('/').All(part => part.Length != 0 && part is not ("." or "..") && !part.Any(char.IsControl));

    internal async Task<bool> Cancel(string id, CancellationToken token)
    {
        // Deleting a queued ID is scoped. A global interrupt may interrupt an unrelated external job.
        var queue = await http.Json("queue", token: token).ConfigureAwait(false);
        if (queue["queue_pending"] is not JsonArray pending ||
            !pending.OfType<JsonArray>().Any(task => task.Count > 1 && ProviderHttp.String(task[1]) == id))
            return false;
        await http.Command("queue", new JsonObject { ["delete"] = new JsonArray(JsonValue.Create(id)) }, token).ConfigureAwait(false);
        var after = await http.Json("queue", token: token).ConfigureAwait(false);
        var history = await http.Json("history/" + Uri.EscapeDataString(id), token: token).ConfigureAwait(false);
        return after["queue_pending"] is JsonArray waiting && after["queue_running"] is JsonArray running &&
            !waiting.Concat(running).OfType<JsonArray>().Any(task => task.Count > 1 && ProviderHttp.String(task[1]) == id) && history[id] is null;
    }
}
