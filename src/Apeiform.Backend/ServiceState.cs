using System.Diagnostics;
using System.Text.Json;
using Apeiform.Backend.Agents;
using Apeiform.Contracts;
using Apeiform.Storage;

namespace Apeiform.Backend;

internal sealed class ServiceState : IAsyncDisposable
{
    private const int EventLimit = 256;
    private readonly string _dataDirectory;
    private readonly RecentProjects _recents;
    private readonly GenerationScheduler _generation;
    private readonly ProviderRegistry _providers;
    private readonly ManagedComfy _managed;
    private readonly AgentSessionManager _agents;
    private readonly CancellationToken _lifetime;
    private readonly string _stagingDirectory;
    private readonly Guid _instanceId = Guid.NewGuid();
    private readonly Queue<ServiceEvent> _events = new(EventLimit);
    private readonly object _eventsLock = new();
    private readonly SemaphoreSlim _mediaGate = new(2, 2);
    private long _sequence;

    internal ServiceState(string dataDirectory, ManagedComfy managed, CancellationToken lifetime)
    {
        _dataDirectory = dataDirectory;
        _recents = new(dataDirectory);
        _providers = new(dataDirectory);
        _managed = managed;
        _agents = new();
        _lifetime = lifetime;
        _stagingDirectory = Path.Combine(dataDirectory, "asset-staging");
        _generation = new(dataDirectory, _providers, managed, lifetime);
    }

    public ValueTask DisposeAsync() => _agents.DisposeAsync();

    internal WireResponse Dispatch(WireRequest request)
    {
        if (request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.Method) || request.Method.Length > 80)
            return WireResponse.Failure(request.RequestId, "invalid-request", "A request ID and method are required.");
        if (request.Version != PipeProtocol.Version)
            return WireResponse.Failure(request.RequestId, "unsupported-version", $"Supported protocol version is {PipeProtocol.Version}.");

        try
        {
            object result = request.Method switch
            {
                "projects.create" => CreateProject(RequirePayload<CreateProjectRequest>(request)),
                "projects.open" => OpenProject(RequirePayload<OpenProjectRequest>(request)),
                "projects.recent" => WithoutPayload(request, _recents.Read),
                "projects.removeRecent" => _recents.Remove(RequireText(RequirePayload<OpenProjectRequest>(request).ManifestPath)),
                "canvases.create" => CreateCanvas(RequirePayload<CreateCanvasRequest>(request)),
                "canvases.save" => SaveCanvas(RequirePayload<SaveCanvasRequest>(request)),
                "assets.import" => ImportAsset(RequirePayload<ImportAssetRequest>(request)),
                "assets.importFile" => ImportAssetFile(RequirePayload<ImportAssetRequest>(request)),
                "assets.importBytes" => ImportAssetBytes(RequirePayload<ImportAssetBytesRequest>(request)),
                "assets.inspectDelete" => InspectDeleteAsset(RequirePayload<AssetDeleteInspectRequest>(request)),
                "assets.delete" => DeleteAsset(RequirePayload<DeleteAssetRequest>(request)),
                "images.encodeRgba" => EncodeImageRgba(RequirePayload<EncodeImageRequest>(request)),
                "models.inspect" => InspectModel(RequirePayload<ModelInspectRequest>(request)),
                "models.preview" => PreviewModel(RequirePayload<ModelPreviewRequest>(request)),
                "models.convert" => ConvertModel(RequirePayload<ConvertModelRequest>(request)),
                "providers.list" => WithoutPayload(request, _providers.List),
                "providers.detectComfy" => WithoutPayload(request, ManagedComfy.DetectLocal),
                "providers.save" => _providers.Save(RequirePayload<SaveProviderRequest>(request)),
                "providers.delete" => _providers.Delete(RequirePayload<ProviderRequest>(request).Id),
                "tasks.submit" => SubmitTasks(RequirePayload<SubmitGenerationRequest>(request)),
                "tasks.list" => _generation.List(RequirePayload<CanvasTaskRequest>(request)),
                "tasks.cancel" => _generation.Cancel(RequirePayload<GenerationTaskAction>(request), NotifyTask),
                "tasks.retry" => RetryTask(RequirePayload<GenerationTaskAction>(request)),
                "tasks.queryRemote" => _generation.QueryRemote(RequirePayload<GenerationTaskAction>(request), NotifyTask),
                "tasks.costSummary" => _generation.CostSummary(RequirePayload<OpenProjectRequest>(request)),
                "tasks.priority" => _generation.Reorder(RequirePayload<GenerationPriorityRequest>(request), NotifyTask),
                "tasks.pause" => PauseTasks(RequirePayload<CanvasPauseRequest>(request)),
                "service.status" => WithoutPayload(request, () => new ServiceStatus(_instanceId, _generation.PendingCount)),
                "service.events" => GetEvents(RequirePayload<ServiceEventRequest>(request)),
                "service.shutdown" => WithoutPayload(request, () => true),
                _ => throw new BackendException("unknown-method", "Unknown background service method.")
            };
            return WireResponse.Success(request.RequestId, result);
        }
        catch (BackendException error)
        {
            return WireResponse.Failure(request.RequestId, error.Code, error.Message, error.Retryable);
        }
        catch (ProjectException error)
        {
            return WireResponse.Failure(request.RequestId, error.Code, error.Message, error.Retryable);
        }
        catch (UnauthorizedAccessException)
        {
            return WireResponse.Failure(request.RequestId, "access-denied", "The required file or directory could not be accessed.");
        }
        catch (IOException)
        {
            return WireResponse.Failure(request.RequestId, "io-error", "A local file operation could not be confirmed. Refresh before retrying.");
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Background service error: {error.GetType().Name}");
            return WireResponse.Failure(request.RequestId, "internal-error", "The background operation could not be confirmed. Refresh before retrying.");
        }
    }

    internal async Task<WireResponse> Diagnose(WireRequest request, CancellationToken token)
    {
        if (request.Version != PipeProtocol.Version || request.RequestId == Guid.Empty)
            return WireResponse.Failure(request.RequestId, "invalid-request", "A supported protocol version and request ID are required.");
        try
        {
            if (request.Method == "providers.nodeInfo")
            {
                var nodeInfoReq = RequirePayload<ProviderNodeInfoRequest>(request);
                ProviderAccount nodeAccount;
                if (nodeInfoReq.Id is Guid accountId)
                    nodeAccount = _providers.Require(accountId);
                else if (nodeInfoReq.Endpoint is { Length: > 0 } ep && Uri.TryCreate(ep, UriKind.Absolute, out Uri? uri) &&
                    uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
                    (uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback)))
                    nodeAccount = new ProviderAccount(new ProviderProfile(Guid.Empty, Guid.Empty, "ComfyUI", "comfyui", "image",
                        uri.AbsoluteUri.TrimEnd('/') + "/", null, false, []), null);
                else
                    throw ProviderRegistry.Invalid("Enter a valid ComfyUI endpoint to read node options.");

                if (nodeAccount.Profile.Kind != "comfyui")
                    throw new BackendException("workflow-library-unavailable", "Use a local or HTTP ComfyUI instance to read node options.");
                bool retainedNodeInfo = nodeAccount.Profile.Managed?.StartOnDemand == true;
                if (retainedNodeInfo) _managed.Retain(nodeAccount.Profile.Endpoint);
                try
                {
                    if (retainedNodeInfo) await _managed.Start(nodeAccount, token).ConfigureAwait(false);
                    using var nodeDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    nodeDeadline.CancelAfter(TimeSpan.FromSeconds(12));
                    var specs = await new ComfyWorkflow(new ProviderHttp(nodeAccount)).ReadNodeInfo(nodeInfoReq.ClassTypes ?? [], nodeDeadline.Token).ConfigureAwait(false);
                    return WireResponse.Success(request.RequestId, specs);
                }
                finally
                {
                    if (retainedNodeInfo) _managed.Release(nodeAccount.Profile.Endpoint);
                }
            }
            var workflowFile = request.Method == "providers.readWorkflow" ? RequirePayload<ProviderWorkflowFileRequest>(request) : null;
            ProviderAccount account = request.Method == "providers.discoverModels"
                ? _providers.BuildTransient(RequirePayload<SaveProviderRequest>(request))
                : _providers.Require(workflowFile?.Id ?? RequirePayload<ProviderRequest>(request).Id);
            if (request.Method == "providers.start") return WireResponse.Success(request.RequestId, await _managed.Start(account, token).ConfigureAwait(false));
            if (request.Method == "providers.stop") return WireResponse.Success(request.RequestId, await _managed.Stop(account, token).ConfigureAwait(false));
            bool autoStartComfy = account.Profile.Kind == "comfyui" && account.Profile.Managed?.StartOnDemand == true &&
                request.Method is "providers.diagnose" or "providers.workflowFiles" or "providers.readWorkflow";
            if (autoStartComfy) _managed.Retain(account.Profile.Endpoint);
            try
            {
                if (autoStartComfy) await _managed.Start(account, token).ConfigureAwait(false);
                var http = new ProviderHttp(account);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(12));
                if (request.Method is "providers.workflowFiles" or "providers.readWorkflow")
                {
                    if (account.Profile.Kind != "comfyui") throw new BackendException("workflow-library-unavailable", "Use a connected ComfyUI instance to browse its workflow files.");
                    var workflow = new ComfyWorkflow(http);
                    return WireResponse.Success(request.RequestId, workflowFile is not null
                        ? await workflow.ReadWorkflow(workflowFile.File, deadline.Token).ConfigureAwait(false)
                        : await workflow.ListWorkflows(deadline.Token).ConfigureAwait(false));
                }
                if (request.Method == "providers.balance")
                {
                    ProviderBalance? bal = account.Profile.Kind == "json-api" && account.Profile.Api is { BalancePath: not null, BalanceValuePath: not null } balApi
                        ? await new CustomJsonApi(http, balApi).QueryBalanceAsync(deadline.Token).ConfigureAwait(false)
                        : null;
                    return WireResponse.Success(request.RequestId, bal);
                }
                ProviderDiagnostic diagnostic = account.Profile.Kind switch
                {
                    "comfyui" => await new ComfyWorkflow(http).Diagnose(deadline.Token).ConfigureAwait(false),
                    "comfy-v2" => await new ComfyCloudV2(http).Diagnose(deadline.Token).ConfigureAwait(false),
                    _ => await new CustomJsonApi(http, account.Profile.Api!).Diagnose(deadline.Token).ConfigureAwait(false)
                };
                return WireResponse.Success(request.RequestId, diagnostic);
            }
            finally
            {
                if (autoStartComfy) _managed.Release(account.Profile.Endpoint);
            }
        }
        catch (Exception error)
        {
            var mapped = ProviderHttp.RequestError(error);
            return WireResponse.Failure(request.RequestId, mapped.Code, mapped.Message);
        }
    }

    internal async Task<WireResponse> RunMediaAsync(WireRequest request, CancellationToken token)
    {
        if (request.Version != PipeProtocol.Version || request.RequestId == Guid.Empty)
            return WireResponse.Failure(request.RequestId, "invalid-request", "A supported protocol version and request ID are required.");
        if (request.Method == "media.ffmpegStatus")
        {
            try
            {
                var status = WithoutPayload(request, () => MediaCodec.GetFfmpegStatus(_dataDirectory));
                return WireResponse.Success(request.RequestId, status);
            }
            catch (BackendException error) { return WireResponse.Failure(request.RequestId, error.Code, error.Message, error.Retryable); }
            catch (Exception error)
            {
                Trace.WriteLine($"Media status error: {error.GetType().Name}");
                return WireResponse.Failure(request.RequestId, "internal-error", "Could not inspect FFmpeg status.");
            }
        }

        await _mediaGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            object result = request.Method switch
            {
                "media.inspect" => await MediaCodec.InspectAsync(RequirePayload<MediaInspectRequest>(request), _dataDirectory, token).ConfigureAwait(false),
                "videos.proxy" => await MediaCodec.EnsureProxyAsync(RequirePayload<VideoProxyRequest>(request), _dataDirectory, token).ConfigureAwait(false),
                "videos.extractFrames" => await TrackMediaImport(
                    RequirePayload<VideoExtractFramesRequest>(request).ManifestPath,
                    () => MediaCodec.ExtractFramesAsync(RequirePayload<VideoExtractFramesRequest>(request), _dataDirectory, token)).ConfigureAwait(false),
                "videos.extractAudio" => await TrackMediaImport(
                    RequirePayload<VideoExtractAudioRequest>(request).ManifestPath,
                    () => MediaCodec.ExtractAudioAsync(RequirePayload<VideoExtractAudioRequest>(request), _dataDirectory, token)).ConfigureAwait(false),
                "videos.convert" => await TrackMediaImport(
                    RequirePayload<ConvertMediaRequest>(request).ManifestPath,
                    () => MediaCodec.ConvertMediaAsync(RequirePayload<ConvertMediaRequest>(request), _dataDirectory, token)).ConfigureAwait(false),
                "videos.roughCut" => await TrackMediaImport(
                    RequirePayload<VideoRoughCutRequest>(request).ManifestPath,
                    () => MediaCodec.RoughCutAsync(RequirePayload<VideoRoughCutRequest>(request), _dataDirectory, token)).ConfigureAwait(false),
                "videos.enhanceLocal" => await TrackMediaImport(
                    RequirePayload<VideoEnhanceLocalRequest>(request).ManifestPath,
                    () => MediaCodec.EnhanceLocalAsync(RequirePayload<VideoEnhanceLocalRequest>(request), _dataDirectory, token)).ConfigureAwait(false),
                "videos.trackMask" => await TrackMediaImport(
                    RequirePayload<VideoTrackMaskRequest>(request).ManifestPath,
                    () => MediaCodec.TrackMaskAsync(RequirePayload<VideoTrackMaskRequest>(request), _dataDirectory, token)).ConfigureAwait(false),
                _ => throw new BackendException("unknown-method", "Unknown media service method."),
            };
            return WireResponse.Success(request.RequestId, result);
        }
        catch (BackendException error)
        {
            return WireResponse.Failure(request.RequestId, error.Code, error.Message, error.Retryable);
        }
        catch (ProjectException error)
        {
            return WireResponse.Failure(request.RequestId, error.Code, error.Message, error.Retryable);
        }
        catch (UnauthorizedAccessException)
        {
            return WireResponse.Failure(request.RequestId, "access-denied", "The required media file could not be accessed.");
        }
        catch (IOException)
        {
            return WireResponse.Failure(request.RequestId, "io-error", "A local media operation could not be confirmed.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return WireResponse.Failure(request.RequestId, "ffmpeg-timeout", "Media processing timed out.", retryable: true);
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Media background error: {error.GetType().Name}");
            return WireResponse.Failure(request.RequestId, "internal-error", "The background media operation could not be confirmed.");
        }
        finally
        {
            _mediaGate.Release();
        }
    }

    internal async Task<WireResponse> RunAgentAsync(WireRequest request, CancellationToken token)
    {
        if (request.Version != PipeProtocol.Version || request.RequestId == Guid.Empty)
            return WireResponse.Failure(request.RequestId, "invalid-request", "A supported protocol version and request ID are required.");
        try
        {
            object result = request.Method switch
            {
                "agents.providers" => await WithoutPayloadAsync(request, () => _agents.ListProvidersAsync(token)).ConfigureAwait(false),
                "agents.models" => await _agents.ListModelsAsync(RequirePayload<AgentListModelsRequest>(request).ProviderId, token).ConfigureAwait(false),
                "agents.sessions.list" => await _agents.ListSessionsAsync(RequirePayload<AgentListSessionsRequest>(request).ManifestPath, token).ConfigureAwait(false),
                "agents.sessions.create" => await CreateAgentSessionAsync(RequirePayload<AgentCreateSessionRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.rename" => await RenameAgentSessionAsync(RequirePayload<AgentRenameSessionRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.mode" => await UpdateAgentSessionModeAsync(RequirePayload<AgentUpdateSessionModeRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.history" => await _agents.GetSessionHistoryAsync(RequirePayload<AgentSessionHistoryRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.delete" => await DeleteAgentSessionAsync(RequirePayload<AgentDeleteSessionRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.send" => await _agents.SendPromptAsync(
                    RequirePayload<AgentSendPromptRequest>(request),
                    (eventType, manifestPath) => AppendEvent(eventType, manifestPath),
                    _lifetime).ConfigureAwait(false),
                "agents.sessions.cancel" => await _agents.CancelTurnAsync(RequirePayload<AgentCancelTurnRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.events" => await _agents.PollEventsAsync(RequirePayload<AgentPollEventsRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.permission" => _agents.RespondPermission(RequirePayload<AgentPermissionDecisionRequest>(request)),
                _ => throw new BackendException("unknown-method", "Unknown agent service method."),
            };
            return WireResponse.Success(request.RequestId, result);
        }
        catch (BackendException error)
        {
            return WireResponse.Failure(request.RequestId, error.Code, error.Message, error.Retryable);
        }
        catch (ProjectException error)
        {
            return WireResponse.Failure(request.RequestId, error.Code, error.Message, error.Retryable);
        }
        catch (UnauthorizedAccessException)
        {
            return WireResponse.Failure(request.RequestId, "access-denied", "The required agent resource could not be accessed.");
        }
        catch (IOException)
        {
            return WireResponse.Failure(request.RequestId, "io-error", "A local agent operation could not be confirmed.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return WireResponse.Failure(request.RequestId, "agent-cancelled", "The agent operation was cancelled.", retryable: true);
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Agent background error: {error.GetType().Name}");
            return WireResponse.Failure(request.RequestId, "internal-error", "The background agent operation could not be confirmed.");
        }
    }

    private async Task<AgentSession> CreateAgentSessionAsync(AgentCreateSessionRequest request, CancellationToken token)
    {
        AgentSession created = await _agents.CreateSessionAsync(request, token).ConfigureAwait(false);
        AppendEvent("agent.updated", request.ManifestPath);
        return created;
    }

    private async Task<AgentSession> RenameAgentSessionAsync(AgentRenameSessionRequest request, CancellationToken token)
    {
        AgentSession renamed = await _agents.RenameSessionAsync(request, token).ConfigureAwait(false);
        AppendEvent("agent.updated", request.ManifestPath);
        return renamed;
    }

    private async Task<AgentSession> UpdateAgentSessionModeAsync(AgentUpdateSessionModeRequest request, CancellationToken token)
    {
        AgentSession updated = await _agents.UpdateSessionModeAsync(request, token).ConfigureAwait(false);
        AppendEvent("agent.updated", request.ManifestPath);
        return updated;
    }

    private async Task<bool> DeleteAgentSessionAsync(AgentDeleteSessionRequest request, CancellationToken token)
    {
        bool deleted = await _agents.DeleteSessionAsync(request, token).ConfigureAwait(false);
        if (deleted)
            AppendEvent("agent.updated", request.ManifestPath);
        return deleted;
    }

    private static Task<T> WithoutPayloadAsync<T>(WireRequest request, Func<Task<T>> function)
    {
        if (request.Payload is not null) throw new BackendException("invalid-payload", "This method takes no parameters.");
        return function();
    }

    private async Task<T> TrackMediaImport<T>(string manifestPath, Func<Task<T>> action)
    {
        T res = await action().ConfigureAwait(false);
        AppendEvent("asset.imported", manifestPath);
        return res;
    }

    private AssetDeletePlan InspectDeleteAsset(AssetDeleteInspectRequest request)
    {
        using var project = ProjectStore.Open(RequireText(request.ManifestPath));
        return project.InspectDeleteAsset(request.AssetId);
    }

    private DeleteAssetResult DeleteAsset(DeleteAssetRequest request)
    {
        using var project = ProjectStore.Open(RequireText(request.ManifestPath));
        var result = project.DeleteAsset(request.AssetId, request.DetachCanvasRefs, request.DetachHistoryRefs, request.DeleteMode);
        AppendEvent("asset.deleted", request.ManifestPath);
        return result;
    }

    private ProjectSnapshot CreateProject(CreateProjectRequest request)
    {
        using var project = ProjectStore.Create(RequireText(request.Directory), RequireText(request.Name));
        return RecordOpen(project.GetSnapshot(), "project.created");
    }

    private ProjectSnapshot OpenProject(OpenProjectRequest request)
    {
        using var project = ProjectStore.Open(RequireText(request.ManifestPath));
        return RecordOpen(project.GetSnapshot(), "project.opened");
    }

    private ProjectSnapshot CreateCanvas(CreateCanvasRequest request)
    {
        using var project = ProjectStore.Open(RequireText(request.ManifestPath));
        project.CreateCanvas(RequireText(request.Name));
        return RecordChange(project.GetSnapshot(), "canvas.created");
    }

    private ProjectSnapshot SaveCanvas(SaveCanvasRequest request)
    {
        if (request.CanvasId == Guid.Empty || request.ExpectedRevision < 0 || request.AssetIds.Contains(Guid.Empty))
            throw new BackendException("invalid-payload", "A canvas ID, valid revision and valid asset IDs are required.");
        using var project = ProjectStore.Open(RequireText(request.ManifestPath));
        project.SaveCanvas(request.CanvasId, request.ExpectedRevision, RequireText(request.Name), request.AssetIds, request.Graph);
        return RecordChange(project.GetSnapshot(), "canvas.saved");
    }

    private ProjectSnapshot ImportAsset(ImportAssetRequest request)
    {
        using var project = ProjectStore.Open(RequireText(request.ManifestPath));
        var mode = string.IsNullOrWhiteSpace(request.Mode) ? "clone" : request.Mode.Trim().ToLowerInvariant();
        project.ImportAssetWithMode(RequireText(request.SourcePath), RequireText(request.Kind), mode);
        return RecordChange(project.GetSnapshot(), "asset.imported");
    }

    private ImportAssetBytesResult ImportAssetFile(ImportAssetRequest request)
    {
        using var project = ProjectStore.Open(RequireText(request.ManifestPath));
        var mode = string.IsNullOrWhiteSpace(request.Mode) ? "clone" : request.Mode.Trim().ToLowerInvariant();
        AssetSnapshot asset = project.ImportAssetWithMode(RequireText(request.SourcePath), RequireText(request.Kind), mode);
        return new ImportAssetBytesResult(RecordChange(project.GetSnapshot(), "asset.imported"), asset);
    }

    private ImportAssetBytesResult ImportAssetBytes(ImportAssetBytesRequest request)
    {
        byte[] bytes;
        try { bytes = Convert.FromBase64String(RequireText(request.DataBase64)); }
        catch (FormatException) { throw new BackendException("invalid-payload", "Asset image payload is not valid Base64."); }
        if (bytes.Length == 0 || bytes.Length > ProviderHttp.AssetLimit)
            throw new BackendException("invalid-payload", "Asset payload must be between 1 byte and 48 MiB.");
        string ext = Path.GetExtension(Path.GetFileName(RequireText(request.FileName))).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext))
            throw new BackendException("invalid-payload", "Asset file name must include a valid file extension.");
        return ImportStagedBytes(RequireText(request.ManifestPath), RequireText(request.Kind), ext, bytes);
    }

    private ImportAssetBytesResult EncodeImageRgba(EncodeImageRequest request)
    {
        byte[] rgba;
        try { rgba = Convert.FromBase64String(RequireText(request.RgbaBase64)); }
        catch (FormatException) { throw new BackendException("invalid-payload", "RGBA pixel payload is not valid Base64."); }
        string format = RequireText(request.Format).ToLowerInvariant();
        (string ext, byte[] encoded) = format switch
        {
            "tiff" or "tif" => (".tiff", ImageCodec.EncodeTiff(rgba, request.Width, request.Height)),
            "exr" => (".exr", ImageCodec.EncodeExr(rgba, request.Width, request.Height)),
            _ => throw new BackendException("invalid-payload", "Unsupported RGBA encode format."),
        };
        if (encoded.Length > ProviderHttp.AssetLimit)
            throw new BackendException("invalid-payload", "Encoded image exceeds 48 MiB.");
        return ImportStagedBytes(RequireText(request.ManifestPath), "image", ext, encoded);
    }

    private ImportAssetBytesResult ImportStagedBytes(string manifestPath, string kind, string extension, byte[] bytes)
    {
        Directory.CreateDirectory(_stagingDirectory);
        if ((File.GetAttributes(_stagingDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Invalid asset staging directory.");
        string staged = Path.Combine(_stagingDirectory, $"{Guid.NewGuid():N}{extension}");
        try
        {
            using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(bytes);
            using var project = ProjectStore.Open(manifestPath);
            AssetSnapshot asset = project.ImportGeneratedAsset(staged, kind);
            return new ImportAssetBytesResult(RecordChange(project.GetSnapshot(), "asset.imported"), asset);
        }
        finally
        {
            File.Delete(staged);
        }
    }

    private ModelInspectResult InspectModel(ModelInspectRequest request)
    {
        var (bytes, ext, asset) = ReadModelAsset(RequireText(request.ManifestPath), request.AssetId);
        return ModelCodec.Inspect(bytes, ext, asset);
    }

    private ModelPreviewResult PreviewModel(ModelPreviewRequest request)
    {
        var (bytes, ext, asset) = ReadModelAsset(RequireText(request.ManifestPath), request.AssetId);
        return ModelCodec.BuildPreview(bytes, ext, asset);
    }

    private ConvertModelResult ConvertModel(ConvertModelRequest request)
    {
        string manifestPath = RequireText(request.ManifestPath);
        var (bytes, ext, sourceAsset) = ReadModelAsset(manifestPath, request.AssetId);
        var (outExt, outBytes, preserved, dropped, warnings) = ModelCodec.ConvertAsset(
            bytes, ext, sourceAsset, RequireText(request.TargetFormat), request.DccPreset, request.AllowLossy);
        if (outBytes.Length > ProviderHttp.AssetLimit)
            throw new BackendException("invalid-payload", "Converted model exceeds 48 MiB.");

        string rawBase = string.IsNullOrWhiteSpace(request.OutputName)
            ? Path.GetFileNameWithoutExtension(sourceAsset.Name) + (request.DccPreset is not ("apeiform" or "") ? "_" + request.DccPreset : "")
            : Path.GetFileNameWithoutExtension(request.OutputName.Trim());
        string safeBase = string.Concat(rawBase.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_'));
        if (string.IsNullOrWhiteSpace(safeBase)) safeBase = "converted_model";
        if (safeBase.Length > 80) safeBase = safeBase[..80];

        Directory.CreateDirectory(_stagingDirectory);
        if ((File.GetAttributes(_stagingDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Invalid asset staging directory.");
        string jobDir = Path.Combine(_stagingDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(jobDir);
        string staged = Path.Combine(jobDir, safeBase + outExt);
        try
        {
            using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(outBytes);
            using var project = ProjectStore.Open(manifestPath);
            AssetSnapshot imported = project.ImportGeneratedAsset(staged, "model");
            return new ConvertModelResult(RecordChange(project.GetSnapshot(), "asset.imported"), imported,
                outExt.TrimStart('.'), request.DccPreset, preserved, dropped, warnings);
        }
        finally
        {
            if (Directory.Exists(jobDir)) Directory.Delete(jobDir, recursive: true);
        }
    }

    private static (byte[] Bytes, string Extension, AssetSnapshot Asset) ReadModelAsset(string manifestPath, Guid assetId)
    {
        if (assetId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid model asset ID is required.");
        using var project = ProjectStore.Open(manifestPath);
        AssetSnapshot asset = project.GetSnapshot().Assets.FirstOrDefault(a => a.AssetId == assetId)
            ?? throw new BackendException("asset_not_found", "The selected model asset was not found.");
        if (asset.Kind != "model")
            throw new BackendException("invalid-payload", "The selected asset is not a 3D model.");
        using Stream stream = project.OpenAssetRead(assetId, out string ext, out _);
        if (stream.Length <= 0 || stream.Length > ProviderHttp.AssetLimit)
            throw new BackendException("invalid-payload", "Model asset size exceeds supported range (48 MiB).");
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return (bytes, ext, asset);
    }

    internal void AdvanceTasks() => _generation.Advance(NotifyTask);

    private GenerationTask[] SubmitTasks(SubmitGenerationRequest request)
    {
        GenerationTask[] tasks = _generation.Submit(request);
        foreach (GenerationTask task in tasks.Where(GenerationScheduler.IsActive))
            NotifyTask(request.ManifestPath, task);
        return tasks;
    }

    private CanvasTaskQueue RetryTask(GenerationTaskAction request)
    {
        CanvasTaskQueue queue = _generation.Retry(request);
        GenerationTask? task = queue.Tasks.FirstOrDefault(candidate =>
            candidate.RequestId == request.RequestId && candidate.RetryOf == request.TaskId);
        if (task is not null && GenerationScheduler.IsActive(task))
            NotifyTask(request.ManifestPath, task);
        return queue;
    }

    private CanvasTaskQueue PauseTasks(CanvasPauseRequest request)
    {
        CanvasTaskQueue queue = _generation.Pause(request);
        AppendEvent("tasks.queue-changed", request.ManifestPath, request.CanvasId);
        return queue;
    }

    private void NotifyTask(string path, GenerationTask task) => AppendEvent(
        GenerationScheduler.IsActive(task) ? "task.changed" : "task.finished", path, task.CanvasId, task.TaskId);

    private ProjectSnapshot RecordOpen(ProjectSnapshot project, string eventType)
    {
        try
        {
            _recents.Record(project);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BackendException)
        {
            // The project has already opened. Let the caller refresh recent-list state separately.
            AppendEvent("recents.update-failed", project.ManifestPath);
        }
        return RecordChange(project, eventType);
    }

    private ProjectSnapshot RecordChange(ProjectSnapshot project, string eventType)
    {
        AppendEvent(eventType, project.ManifestPath);
        return project;
    }

    private void AppendEvent(string eventType, string manifestPath, Guid? canvasId = null, Guid? taskId = null)
    {
        lock (_eventsLock)
        {
            if (_events.Count == EventLimit) _events.Dequeue();
            _events.Enqueue(new ServiceEvent(++_sequence, eventType, manifestPath, canvasId, taskId));
        }
    }

    private ServiceEventBatch GetEvents(ServiceEventRequest request)
    {
        if (request.AfterSequence < 0) throw new BackendException("invalid-payload", "The event sequence cannot be negative.");
        lock (_eventsLock)
        {
            long earliest = _events.TryPeek(out ServiceEvent? first) ? first.Sequence : _sequence + 1;
            bool reset = request.ServiceInstanceId is Guid id && id != _instanceId
                || request.AfterSequence > _sequence || request.AfterSequence < earliest - 1;
            ServiceEvent[] events = _events.Where(item => reset || item.Sequence > request.AfterSequence).ToArray();
            return new ServiceEventBatch(_instanceId, _sequence, reset, events);
        }
    }

    private static T RequirePayload<T>(WireRequest request) where T : class
    {
        try
        {
            if (request.Payload is JsonElement { ValueKind: JsonValueKind.Object } payload
                && payload.Deserialize<T>(PipeProtocol.Json) is { } value)
                return value;
        }
        catch (JsonException)
        {
        }
        throw new BackendException("invalid-payload", "Missing or invalid method parameters.");
    }

    private static T WithoutPayload<T>(WireRequest request, Func<T> function)
    {
        if (request.Payload is not null) throw new BackendException("invalid-payload", "This method takes no parameters.");
        return function();
    }

    private static string RequireText(string value) => !string.IsNullOrWhiteSpace(value)
        ? value : throw new BackendException("invalid-payload", "A required text parameter is empty.");
}
