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
        if (model.Ignored is { } ignored && (ignored.Length > 1024 || ignored.Any(item => string.IsNullOrWhiteSpace(item) || item.Length > 200)))
            throw ProviderRegistry.Invalid("Ignored workflow entries must be valid node or input identifiers.");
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

    internal static void ValidateImportOutputs(ProviderModel model, JsonObject graph)
    {
        if (model.Outputs is { Length: > 0 }) return;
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

    internal async Task<JsonObject> Prepare(ProviderModel model, GenerationTask task,
        Func<FrozenInput, CancellationToken, ProviderSource> open, CancellationToken token)
    {
        JsonObject graph = Parse(model);
        ApplyParameters(graph, model.Bindings ?? [], task.Settings.Parameters);
        var formal = await OutputNodes(graph, model.Outputs, token).ConfigureAwait(false);
        await MapReferences(graph, model, task, open,
            async (asset, expected, id, index, cancellation) => JsonValue.Create(await Upload(asset, expected, id, index, cancellation).ConfigureAwait(false)), token).ConfigureAwait(false);
        return new JsonObject { ["graph"] = graph, ["outputs"] = JsonSerializer.SerializeToNode(formal) };
    }

    internal static async Task MapReferences(JsonObject graph, ProviderModel model, GenerationTask task,
        Func<FrozenInput, CancellationToken, ProviderSource> open,
        Func<ProviderSource, string, Guid, int, CancellationToken, Task<JsonNode?>> upload, CancellationToken token)
    {
        var used = new HashSet<Guid>();
        var uploaded = new Dictionary<(Guid, string), JsonNode?>();
        bool hasNegativeBinding = (model.Bindings ?? []).Any(b => b.Source == "negative");
        foreach (var binding in model.Bindings ?? [])
        {
            var inputs = binding.Source switch
            {
                "positive" => task.Inputs.Where(input => input.Text is not null && input.TextRole != "negative").ToArray(),
                "negative" => task.Inputs.Where(input => input.Text is not null && input.TextRole == "negative").ToArray(),
                "text" => task.Inputs.Where(input => input.Text is not null && (!hasNegativeBinding || input.TextRole != "negative")).ToArray(),
                _ => task.Inputs.Where(input => input.Text is null).ToArray(),
            };
            if (binding.Index >= inputs.Length)
                throw new BackendException("workflow-input-missing", $"Workflow node {binding.Node} requires reference {binding.Index + 1}.");
            var input = inputs[binding.Index];
            used.Add(input.NodeId);
            JsonNode? value;
            if (input.Text is { } prompt) value = JsonValue.Create(prompt);
            else if (!uploaded.TryGetValue((input.NodeId, binding.Source), out value))
            {
                value = await upload(open(input, token), binding.Source, task.TaskId, binding.Index, token).ConfigureAwait(false);
                uploaded.Add((input.NodeId, binding.Source), value);
            }
            graph[binding.Node]!["inputs"]![binding.Input] = value?.DeepClone();
        }
        if (task.Inputs.Any(input => !used.Contains(input.NodeId)))
            throw new BackendException("workflow-input-unmapped", "The selected workflow does not map every submitted reference.");
    }

    internal static void ApplyParameters(JsonObject graph, WorkflowBinding[] bindings, string? parameters)
    {
        if (parameters is null) return;
        if (parameters.Length > 48000) throw ProviderRegistry.Invalid("Workflow parameter changes exceed 48 KB.");
        JsonObject? selected;
        try { selected = JsonNode.Parse(parameters) as JsonObject; }
        catch (JsonException) { throw ProviderRegistry.Invalid("The workflow parameter changes are invalid."); }
        if (selected is null) throw ProviderRegistry.Invalid("The workflow parameter changes are invalid.");
        foreach (var (id, replacement) in selected)
        {
            if (graph[id]?["inputs"] is not JsonObject inputs || replacement is not JsonObject values)
                throw ProviderRegistry.Invalid("A workflow node no longer accepts the given parameter changes.");
            foreach (var (key, value) in values)
            {
                if (!inputs.ContainsKey(key) || IsCredentialField(key) || bindings.Any(binding => binding.Node == id && binding.Input == key) ||
                    inputs[key] is not JsonValue original || value is not JsonValue changed ||
                    (original.GetValueKind() != changed.GetValueKind() &&
                        (original.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False) || changed.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))))
                    throw ProviderRegistry.Invalid("Only unmapped workflow parameters of the original type may be changed.");
                inputs[key] = value.DeepClone();
            }
        }
    }

    private async Task<string[]> OutputNodes(JsonObject graph, string[]? configured, CancellationToken token)
    {
        var output = new List<string>();
        foreach (var group in graph.GroupBy(pair => ProviderHttp.RequiredString(pair.Value?["class_type"])))
        {
            var metadata = await http.Json("object_info/" + Uri.EscapeDataString(group.Key), token: token).ConfigureAwait(false);
            if (metadata[group.Key] is not JsonObject info)
                throw new BackendException("missing-workflow-node", $"The instance does not provide node type {group.Key}.");
            if (info["api_node"]?.GetValue<bool>() == true)
                throw new BackendException("partner-node-unavailable", "This workflow includes an externally billed API node.");
            if (info["output_node"]?.GetValue<bool>() == true && group.Key != "PreviewImage") output.AddRange(group.Select(pair => pair.Key));
        }
        if (configured is { Length: > 0 })
        {
            if (configured.Any(node => !output.Contains(node)))
                throw new BackendException("workflow-output-invalid", "A chosen formal output is not an output node on this instance.");
            return configured;
        }
        if (output.Count != 1)
            throw new BackendException("workflow-outputs-required", "Select the formal output nodes in the workflow settings before submitting.");
        return [.. output];
    }

    private async Task<string> Upload(ProviderSource source, string expected, Guid taskId, int index, CancellationToken token)
    {
        if (source.Kind != expected)
            throw new BackendException("workflow-input-type", "The selected reference does not match this workflow slot's asset type.");
        using var body = new MultipartFormDataContent();
        var contents = new ByteArrayContent(source.Bytes);
        contents.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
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

        var files = new List<ProviderAsset>();
        foreach (string node in snapshot["outputs"]!.Deserialize<string[]>()!)
        {
            if (entry["outputs"]?[node] is not JsonObject output) continue;
            foreach (JsonArray list in output.Select(item => item.Value).OfType<JsonArray>())
            {
                foreach (JsonObject descriptor in list.OfType<JsonObject>())
                {
                    if (ProviderHttp.String(descriptor["type"]) != "output") continue;
                    if (files.Count == expectedCount) throw new BackendException("workflow-output-count", "The workflow produced more formal outputs than the number reserved on the canvas.");
                    string name = ProviderHttp.RequiredString(descriptor["filename"]);
                    string folder = ProviderHttp.String(descriptor["subfolder"]) ?? "";
                    if (!SafeRelative(name) || name.Contains('/') || (folder.Length != 0 && !SafeRelative(folder)))
                        throw new BackendException("invalid-provider-response", "The instance returned an invalid result filename.");
                    string path = $"view?type=output&filename={Uri.EscapeDataString(name)}&subfolder={Uri.EscapeDataString(folder)}";
                    byte[] bytes = await http.Asset(path, token).ConfigureAwait(false);
                    files.Add(new ProviderAsset(Path.GetExtension(name), bytes));
                }
            }
        }
        return new(false, [.. files]);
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
