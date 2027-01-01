using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Apeiform.Contracts;
using Apeiform.Storage;

namespace Apeiform.Backend;

internal sealed class ProviderExecution(string dataDirectory, ProviderRegistry registry, ManagedComfy managed, CancellationToken lifetime)
{
    private readonly string proofKey = Path.Combine(dataDirectory, "providers", "queue.key");
    private readonly string staging = Path.Combine(dataDirectory, "provider-staging");
    private byte[]? key;

    internal FrozenProvider Freeze(GeneratorSettings settings)
    {
        if (settings.Channel != "provider" || settings.ProviderId is not Guid accountId)
            throw new BackendException("invalid-task-settings", "Select an available channel for this generator.");
        var profile = registry.Require(accountId).Profile;
        if (profile.Enabled != true)
            throw new BackendException("provider-disabled", "This generation channel is disabled. Enable it in Settings before running.");
        if (profile.Category != settings.Category)
            throw new BackendException("provider-media-mismatch", "This account is configured for another media type.");
        var model = SelectModel(profile, settings.Model);
        string? definition = profile.Api?.RequestTemplate;
        if (ProviderRegistry.IsWorkflow(profile.Kind))
        {
            var graph = ComfyWorkflow.Parse(model);
            ComfyWorkflow.ApplyParameters(graph, model, settings.Parameters);
            definition = graph.ToJsonString();
        }
        else if (profile.Api is not null)
        {
            _ = CustomJsonApi.ParseParameters(settings.Parameters);
        }
        return new(profile.Id, profile.Revision, profile.Name, profile.Kind, model.Name, definition, profile.Api?.Currency ?? model.Price?.Currency, model.Price);
    }

    internal static ProviderModel SelectModel(ProviderProfile profile, string? model) => profile.Models.SingleOrDefault(item => item.Id == model)
        ?? throw new BackendException("model-required", "Choose a model or workflow available on this account.");

    internal GenerationTask Seal(string manifest, GenerationTask task) => task with
    {
        DispatchProof = Proof(manifest, task, create: true)
            ?? throw new BackendException("provider-dispatch-unavailable", "The local dispatch authorization could not be written.")
    };

    internal void RequireSealed(string manifest, GenerationTask task)
    {
        if (task.DispatchProof is not { Length: 64 } proof || !proof.All(Uri.IsHexDigit) ||
            Proof(manifest, task, create: false) is not { } original ||
            !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(proof), Convert.FromHexString(original)))
            throw new BackendException("provider-dispatch-unavailable", "Apeiform has no local authorization to send or resume this saved task. Submit it explicitly in this installation.");
    }

    private string? Proof(string manifest, GenerationTask task, bool create)
    {
        if (key is null)
        {
            string directory = Path.GetDirectoryName(proofKey)!;
            if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                return null;
            if (!File.Exists(proofKey))
            {
                if (!create) return null;
                using var file = new FileStream(proofKey, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                file.Write(RandomNumberGenerator.GetBytes(32));
                file.Flush(flushToDisk: true);
            }
            if ((File.GetAttributes(proofKey) & FileAttributes.ReparsePoint) != 0) return null;
            key = File.ReadAllBytes(proofKey);
            if (key.Length != 32)
            {
                key = null;
                throw new BackendException("provider-dispatch-unavailable", "The local dispatch authorization could not be read.");
            }
        }
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            manifest = OperatingSystem.IsWindows() ? manifest.ToUpperInvariant() : manifest,
            task.TaskId, task.RequestId, task.ProjectId, task.CanvasId, task.GeneratorId, task.Settings, task.Provider,
            inputs = task.Inputs.Select(input => input.DependencyTaskId is null ? input : input with { AssetId = null, AssetHash = null })
        }, PipeProtocol.Json);
        return Convert.ToHexString(HMACSHA256.HashData(key, body));
    }

    internal ComfyMonitor? Monitor(ProviderAccount account, Guid taskId) =>
        account.Profile.Kind == "comfyui" ? new ComfyMonitor(taskId, account, lifetime) : null;

    internal Task<ProviderOperationResult> Begin(ProviderOperation operation, ProviderAccount account, string path, GenerationTask task,
        JsonObject? request = null, ComfyMonitor? monitor = null) => Task.Run(async () =>
    {
        if (monitor is not null)
            await Task.WhenAny(monitor.Connected, Task.Delay(900, lifetime)).ConfigureAwait(false);
        return await Execute(operation, account, path, task, request).ConfigureAwait(false);
    }, CancellationToken.None);

    private async Task<ProviderOperationResult> Execute(ProviderOperation operation, ProviderAccount account, string path, GenerationTask task, JsonObject? request)
    {
        var http = new ProviderHttp(account);
        var comfy = account.Profile.Kind == "comfyui" ? new ComfyWorkflow(http) : null;
        var cloud = account.Profile.Kind == "comfy-v2" ? new ComfyCloudV2(http) : null;
        var api = account.Profile.Api is { } mapping ? new CustomJsonApi(http, mapping) : null;
        try
        {
            switch (operation)
            {
                case ProviderOperation.Prepare:
                    if (account.Profile.Managed?.StartOnDemand == true)
                        await managed.Start(account, lifetime).ConfigureAwait(false);
                    var model = SelectModel(account.Profile, task.Settings.Model);
                    ProviderSource Open(FrozenInput input, CancellationToken token) => ReadInput(path, input, token);
                    JsonObject body = comfy is not null ? await comfy.Prepare(model, task, Open, lifetime).ConfigureAwait(false) :
                        cloud is not null ? await cloud.Prepare(model, task, Open, lifetime).ConfigureAwait(false) :
                        await api!.PrepareAsync(task, Open, lifetime).ConfigureAwait(false);
                    return new(Request: body);
                case ProviderOperation.Submit when comfy is not null:
                    return new(Id: await comfy.Submit(request!, task.TaskId, lifetime).ConfigureAwait(false));
                case ProviderOperation.Submit when cloud is not null:
                    return new(Id: await cloud.Submit(request!, task.TaskId, lifetime).ConfigureAwait(false));
                case ProviderOperation.Submit:
                    string? submitExt = CustomJsonApi.ResolveOutputExtension(task.Settings.Parameters, account.Profile.Api!.ResultExtension);
                    var submission = await api!.Submit(request!, lifetime, submitExt).ConfigureAwait(false);
                    return new(Id: submission.Id, Result: submission.Result);
                case ProviderOperation.Poll:
                    var result = comfy is not null
                        ? await comfy.Poll(task.RemoteTaskId!, JsonNode.Parse(task.ExecutionWorkflow!)!, task.Settings.Count, lifetime).ConfigureAwait(false)
                        : cloud is not null ? await cloud.Poll(task, lifetime).ConfigureAwait(false)
                        : await api!.Poll(task.RemoteTaskId!, lifetime, CustomJsonApi.ResolveOutputExtension(task.Settings.Parameters, account.Profile.Api!.ResultExtension), task.TaskId).ConfigureAwait(false);
                    return new(Result: result);
                case ProviderOperation.Cancel when cloud is not null:
                    var status = await cloud.Cancel(task.RemoteTaskId!, lifetime).ConfigureAwait(false);
                    return new(Cancelled: status == "canceled", CancelPending: status == "canceling");
                case ProviderOperation.Cancel:
                    bool cancelled = comfy is not null ? await comfy.Cancel(task.RemoteTaskId!, lifetime).ConfigureAwait(false)
                        : await api!.Cancel(task.RemoteTaskId!, lifetime).ConfigureAwait(false);
                    return new(Cancelled: cancelled);
                default:
                    throw new InvalidOperationException();
            }
        }
        catch (Exception error)
        {
            BackendException mapped = error is ProjectException project
                ? new BackendException(project.Code, "A referenced project asset is unavailable.")
                : ProviderHttp.RequestError(error);
            bool rejected = error is ProviderHttpError { Status: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError };
            bool uncertain = operation == ProviderOperation.Submit && !rejected;
            bool temporaryPoll = operation == ProviderOperation.Poll &&
                (error is HttpRequestException or OperationCanceledException or IOException ||
                    error is ProviderHttpError { Status: >= HttpStatusCode.InternalServerError or HttpStatusCode.TooManyRequests });
            return new(ErrorCode: mapped.Code, Error: mapped.Message, Uncertain: uncertain, RetryPoll: temporaryPoll);
        }
    }

    private static ProviderSource ReadInput(string manifest, FrozenInput input, CancellationToken token)
    {
        if (input.AssetId is not Guid assetId) throw new BackendException("input-unavailable", "The reference is unavailable.");
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                Stream file;
                string extension, kind;
                using (var project = ProjectStore.Open(manifest)) file = project.OpenAssetRead(assetId, out extension, out kind);
                using (file)
                {
                    if (file.Length > ProviderHttp.AssetLimit) throw new BackendException("input-too-large", "The selected reference exceeds 48 MiB.");
                    byte[] bytes = new byte[file.Length];
                    file.ReadExactly(bytes);
                    if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(input.AssetHash, StringComparison.OrdinalIgnoreCase))
                        throw new BackendException("input-changed", "The selected reference changed since submission.");
                    return new(extension, kind, bytes);
                }
            }
            catch (ProjectException error) when (error.Code == "project_busy" && attempt < 5)
            {
                if (token.WaitHandle.WaitOne(40)) token.ThrowIfCancellationRequested();
            }
        }
    }

    internal AssetSnapshot Import(ProjectStore store, string category, ProviderAsset asset)
    {
        if (!CustomJsonApi.ExtensionAllowed(asset.Extension))
            throw new BackendException("provider-output-type", "The received file format does not match a supported asset format.");
        Directory.CreateDirectory(staging);
        if ((File.GetAttributes(staging) & FileAttributes.ReparsePoint) != 0) throw new IOException("Invalid result staging directory.");
        string file = Path.Combine(staging, $"{Guid.NewGuid():N}{asset.Extension.ToLowerInvariant()}");
        try
        {
            using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.Write(asset.Bytes);
            return store.ImportGeneratedAsset(file, category);
        }
        finally { File.Delete(file); }
    }
}

internal enum ProviderOperation { Prepare, Submit, Poll, Cancel }

internal sealed record ProviderOperationResult(JsonObject? Request = null, string? Id = null, ProviderResult? Result = null,
    bool Cancelled = false, string? ErrorCode = null, string? Error = null, bool Uncertain = false, bool RetryPoll = false, bool CancelPending = false);
