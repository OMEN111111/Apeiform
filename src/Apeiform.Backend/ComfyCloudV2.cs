using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Apeiform.Contracts;

namespace Apeiform.Backend;

internal sealed class ComfyCloudV2(ProviderHttp http)
{
    internal async Task<ProviderDiagnostic> Diagnose(CancellationToken token)
    {
        // A sentinel asset cannot expose another job. A routed 404 means only that this read succeeded at the HTTP layer.
        try { await http.Json("api/v2/assets/00000000-0000-4000-8000-000000000000", token: token).ConfigureAwait(false); }
        catch (ProviderHttpError error) when (error.Status == HttpStatusCode.NotFound) { }
        return new(true, "Comfy API v2", []);
    }

    internal async Task<JsonObject> Prepare(ProviderModel model, GenerationTask task,
        Func<FrozenInput, CancellationToken, ProviderSource> open, CancellationToken token)
    {
        var graph = ComfyWorkflow.Parse(model);
        var endpoints = ComfyWorkflow.ResolveEndpoints(model);
        string[] outputs = endpoints.Select(ep => ep.Node).ToArray();
        if (outputs.Length == 0 || outputs.Any(node => ProviderHttp.String(graph[node]?["class_type"]) == "PreviewImage"))
            throw new BackendException("workflow-outputs-required", "Choose the workflow's formal output nodes before submitting to the v2 API.");
        ComfyWorkflow.ApplyParameters(graph, model, task.Settings.Parameters);
        await ComfyWorkflow.MapReferences(graph, model, task, open, Upload, token).ConfigureAwait(false);
        return new JsonObject { ["graph"] = graph, ["outputs"] = JsonSerializer.SerializeToNode(outputs) };
    }

    private async Task<JsonNode?> Upload(ProviderSource source, string category, Guid taskId, int index, CancellationToken token)
    {
        if (source.Kind != category) throw new BackendException("workflow-input-type", "The selected reference is not the mapped asset type.");
        string extension = source.Extension.ToLowerInvariant();
        string mime = extension switch
        {
            ".png" => "image/png", ".jpeg" or ".jpg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif",
            ".mp4" => "video/mp4", ".webm" => "video/webm", ".wav" => "audio/wav", ".mp3" => "audio/mpeg",
            ".glb" => "model/gltf-binary", _ => "application/octet-stream"
        };
        string filename = $"apeiform-{taskId:N}-{index}-{category}{extension}";
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent(mime), "content_type");
        multipart.Add(new StringContent(filename), "file_path");
        multipart.Add(new StringContent("input"), "tags");
        var bytes = new ByteArrayContent(source.Bytes);
        bytes.Headers.ContentType = new MediaTypeHeaderValue(mime);
        multipart.Add(bytes, "file", filename);
        var reply = await http.ReadJson("api/v2/assets", HttpMethod.Post, multipart, token, $"asset-{taskId:N}-{index}-{category}").ConfigureAwait(false);
        var info = new JsonObject
        {
            ["id"] = Id(reply["id"]), ["hash"] = ProviderHttp.String(reply["hash"]),
            ["file_path"] = ProviderHttp.String(reply["file_path"]) ?? filename,
        };
        return new JsonObject { ["__type__"] = "core/ASSET", ["info"] = info };
    }

    internal async Task<string> Submit(JsonObject snapshot, Guid taskId, CancellationToken token)
    {
        var response = await http.Json("api/v2/jobs", HttpMethod.Post,
            new JsonObject { ["workflow"] = snapshot["graph"]!.DeepClone() }, token, $"apeiform-{taskId:N}").ConfigureAwait(false);
        return Id(response["id"]);
    }

    internal async Task<ProviderResult> Poll(GenerationTask task, CancellationToken token)
    {
        string id = task.RemoteTaskId!;
        var job = await http.Json("api/v2/jobs/" + id, token: token).ConfigureAwait(false);
        if (Id(job["id"]) != id) throw new BackendException("invalid-remote-id", "The response did not match the original task ID.");
        switch (ProviderHttp.String(job["status"]))
        {
            case "queued":
            case "running":
            case "canceling":
                return new(true, [], Progress: Progress(task.TaskId, job["progress"]));
            case "canceled": return new(false, [], Cancelled: true);
            case "expired": return new(false, [], Error: "provider-job-expired");
            case "failed": return new(false, [], Error: "workflow-execution-failed");
            case "succeeded": break;
            default: throw new BackendException("invalid-provider-response", "Comfy API v2 returned an unrecognized job state.");
        }
        var formal = JsonNode.Parse(task.ExecutionWorkflow!)!["outputs"]!.Deserialize<string[]>()!;
        if (job["outputs"] is not JsonArray list) throw new BackendException("invalid-provider-response", "The job did not include its committed outputs.");
        var assets = new List<ProviderAsset>();
        foreach (string node in formal)
        {
            foreach (JsonObject item in list.OfType<JsonObject>().Where(item => ProviderHttp.String(item["node_id"]) == node))
            {
                string extension = Path.GetExtension(ProviderHttp.RequiredString(item["name"]));
                if (!CustomJsonApi.ExtensionAllowed(extension)) continue;
                if (assets.Count == task.Settings.Count)
                    throw new BackendException("workflow-output-count", "The workflow supplied more formal results than the number reserved on canvas.");
                string assetId = Id(item["id"]);
                string url = ProviderHttp.RequiredString(item["url"]);
                if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || !address.AbsolutePath.EndsWith($"/api/v2/assets/{assetId}/content", StringComparison.Ordinal))
                    throw new BackendException("invalid-provider-response", "The provider's download link did not match the result asset.");
                byte[] bytes = await http.CloudAsset(url, token).ConfigureAwait(false);
                assets.Add(new ProviderAsset(extension, bytes));
                if (assets.Sum(asset => (long)asset.Bytes.Length) > ProviderHttp.AssetLimit)
                    throw new BackendException("provider-content-too-large", "The combined results exceed 48 MiB.");
            }
        }
        return new(false, [.. assets]);
    }

    internal async Task<string?> Cancel(string id, CancellationToken token)
    {
        var response = await http.Json($"api/v2/jobs/{id}/cancel", HttpMethod.Post, token: token).ConfigureAwait(false);
        if (Id(response["id"]) != id) return null;
        return ProviderHttp.String(response["status"]);
    }

    private static string Id(JsonNode? node) => Guid.TryParse(ProviderHttp.String(node), out var id) && id != Guid.Empty
        ? id.ToString("D") : throw new BackendException("invalid-remote-id", "Comfy API v2 did not return a valid ID.");

    private static TaskProgress? Progress(Guid task, JsonNode? node) => node is JsonObject fields
        ? new(task, ProviderHttp.String(fields["current_node"]) is { Length: <= 100 } name ? name : null,
            Number(fields["nodes_done"]), Number(fields["nodes_total"]), null) : null;

    private static long? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var count) && count is >= 0 and <= 1_000_000 ? count : null;
}
