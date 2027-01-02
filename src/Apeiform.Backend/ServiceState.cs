using System.Diagnostics;
using System.Text.Json;
using Apeiform.Backend.Agents;
using Apeiform.Backend.Blender;
using Apeiform.Backend.Manifests;
using Apeiform.Backend.Mcp;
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
    private readonly McpAuthManager _mcpAuth;
    private readonly AgentSessionManager _agents;
    private readonly ManifestManager _manifests;
    private readonly BlenderModelingService _blender;
    private readonly McpToolExecutor _mcpExecutor;
    private readonly CancellationToken _lifetime;
    private readonly string _stagingDirectory;
    private readonly Guid _instanceId = Guid.NewGuid();
    private readonly Queue<ServiceEvent> _events = new(EventLimit);
    private readonly object _eventsLock = new();
    private readonly SemaphoreSlim _mediaGate = new(2, 2);
    private readonly bool _uiAuthenticationAvailable;
    private string? _activeUiProjectPath;
    private string? _authorizedAgentProjectPath;
    private long _sequence;

    internal ServiceState(string dataDirectory, ManagedComfy managed, CancellationToken lifetime, string? authorizedAgentProjectPath = null, bool uiAuthenticationAvailable = false, McpAuthManager? mcpAuth = null)
    {
        _dataDirectory = dataDirectory;
        _recents = new(dataDirectory);
        _providers = new(dataDirectory);
        _managed = managed;
        _mcpAuth = mcpAuth ?? new McpAuthManager(initialEnabled: true);
        _agents = new(dataDirectory: dataDirectory, mcpAuth: _mcpAuth);
        _manifests = new();
        _lifetime = lifetime;
        _uiAuthenticationAvailable = uiAuthenticationAvailable;
        _authorizedAgentProjectPath = string.IsNullOrWhiteSpace(authorizedAgentProjectPath)
            ? null
            : Path.GetFullPath(authorizedAgentProjectPath.Trim());
        _stagingDirectory = Path.Combine(dataDirectory, "asset-staging");
        _generation = new(dataDirectory, _providers, managed, lifetime);
        _blender = new(dataDirectory, _agents.Registry, _agents, _generation);
        _mcpExecutor = new McpToolExecutor(_agents, _generation, _blender);
    }

    public async ValueTask DisposeAsync()
    {
        _blender.Dispose();
        _mcpAuth.Dispose();
        _manifests.Dispose();
        await _agents.DisposeAsync().ConfigureAwait(false);
    }

    internal McpSessionGrant? VerifyMcpRequest(WireRequest request) => _mcpAuth.VerifyRequest(request);

    internal WireResponse Dispatch(WireRequest request, bool isAuthenticatedUi = false)
    {
        if (request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.Method) || request.Method.Length > 80)
            return WireResponse.Failure(request.RequestId, "invalid-request", "A request ID and method are required.");
        if (request.Version != PipeProtocol.Version)
            return WireResponse.Failure(request.RequestId, "unsupported-version", $"Supported protocol version is {PipeProtocol.Version}.");

        try
        {
            object result = request.Method switch
            {
                "projects.create" => RequireUiChannel(isAuthenticatedUi, () => TrackUiProject(CreateProject(RequirePayload<CreateProjectRequest>(request)))),
                "projects.open" => RequireUiChannel(isAuthenticatedUi, () => TrackUiProject(OpenProject(RequirePayload<OpenProjectRequest>(request)))),
                "projects.recent" => WithoutPayload(request, _recents.Read),
                "projects.removeRecent" => RequireUiChannel(isAuthenticatedUi, () => _recents.Remove(RequireText(RequirePayload<OpenProjectRequest>(request).ManifestPath))),
                "canvases.create" => RequireUiChannel(isAuthenticatedUi, () => CreateCanvas(RequirePayload<CreateCanvasRequest>(request))),
                "canvases.save" => RequireUiChannel(isAuthenticatedUi, () => SaveCanvas(RequirePayload<SaveCanvasRequest>(request))),
                "assets.import" => RequireUiChannel(isAuthenticatedUi, () => ImportAsset(RequirePayload<ImportAssetRequest>(request))),
                "assets.importFile" => RequireUiChannel(isAuthenticatedUi, () => ImportAssetFile(RequirePayload<ImportAssetRequest>(request))),
                "assets.importBytes" => RequireUiChannel(isAuthenticatedUi, () => ImportAssetBytes(RequirePayload<ImportAssetBytesRequest>(request))),
                "assets.inspectDelete" => InspectDeleteAsset(RequirePayload<AssetDeleteInspectRequest>(request)),
                "assets.delete" => RequireUiChannel(isAuthenticatedUi, () => DeleteAsset(RequirePayload<DeleteAssetRequest>(request))),
                "images.encodeRgba" => RequireUiChannel(isAuthenticatedUi, () => EncodeImageRgba(RequirePayload<EncodeImageRequest>(request))),
                "models.inspect" => InspectModel(RequirePayload<ModelInspectRequest>(request)),
                "models.preview" => PreviewModel(RequirePayload<ModelPreviewRequest>(request)),
                "models.convert" => RequireUiChannel(isAuthenticatedUi, () => ConvertModel(RequirePayload<ConvertModelRequest>(request))),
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
                "service.status" => WithoutPayload(request, () => new ServiceStatus(_instanceId, _generation.PendingCount, _uiAuthenticationAvailable, isAuthenticatedUi)),
                "service.events" => GetEvents(RequirePayload<ServiceEventRequest>(request)),
                "service.shutdown" => RequireUiChannel(isAuthenticatedUi, () => WithoutPayload(request, () => true)),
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

    internal async Task<WireResponse> RunMediaAsync(WireRequest request, bool isAuthenticatedUi, CancellationToken token)
    {
        if (request.Version != PipeProtocol.Version || request.RequestId == Guid.Empty)
            return WireResponse.Failure(request.RequestId, "invalid-request", "A supported protocol version and request ID are required.");
        if (!isAuthenticatedUi && request.Method is not ("media.ffmpegStatus" or "media.inspect"))
            return WireResponse.Failure(request.RequestId, "ui-auth-required", "当前窗口与后台服务的连接已失效，无法处理媒体操作。请先切换到已打开的 Apeiform 窗口（可查看系统托盘），或完全退出 Apeiform 后重新打开。");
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

    private Task<AgentModelListResult> ListModelsForUiAsync(AgentListModelsRequest request, CancellationToken token)
    {
        string? projectPath = string.IsNullOrWhiteSpace(request.ProjectPath)
            ? Volatile.Read(ref _activeUiProjectPath)
            : request.ProjectPath;
        return _agents.ListModelsAsync(request.ProviderId, projectPath, token);
    }

    internal async Task<WireResponse> RunAgentAsync(WireRequest request, bool isAuthenticatedUi, CancellationToken token)
    {
        if (request.Version != PipeProtocol.Version || request.RequestId == Guid.Empty)
            return WireResponse.Failure(request.RequestId, "invalid-request", "A supported protocol version and request ID are required.");
        if (!isAuthenticatedUi)
            return WireResponse.Failure(request.RequestId, "ui-auth-required", "当前窗口与后台服务的连接已失效，无法访问 Agent 会话或审批。请先切换到已打开的 Apeiform 窗口（可查看系统托盘），或完全退出 Apeiform 后重新打开。");
        try
        {
            object result = request.Method switch
            {
                "agents.providers" => await WithoutPayloadAsync(request, () => _agents.ListProvidersAsync(token)).ConfigureAwait(false),
                "agents.models" => await ListModelsForUiAsync(RequirePayload<AgentListModelsRequest>(request), token).ConfigureAwait(false),
                "agents.channels.list" => await WithoutPayloadAsync(request, () => _agents.ListChannelsAsync(Volatile.Read(ref _activeUiProjectPath), token)).ConfigureAwait(false),
                "agents.channels.probe" => await _agents.ProbeChannelAsync(RequirePayload<AgentChannelProbeRequest>(request), token).ConfigureAwait(false),
                "agents.channels.verify" => await _agents.VerifyChannelAsync(RequirePayload<AgentChannelVerifyRequest>(request), token).ConfigureAwait(false),
                "agents.channels.models.save" => await _agents.UpdateChannelModelsAsync(RequirePayload<AgentChannelModelsUpdateRequest>(request), token).ConfigureAwait(false),
                "agents.channels.save" => await _agents.SaveChannelAsync(RequirePayload<AgentChannelSaveRequest>(request), token).ConfigureAwait(false),
                "agents.channels.delete" => await _agents.DeleteChannelAsync(RequirePayload<AgentChannelDeleteRequest>(request), token).ConfigureAwait(false),
                "agents.channels.setEnabled" => await _agents.SetChannelEnabledAsync(RequirePayload<AgentChannelToggleRequest>(request), token).ConfigureAwait(false),
                "agents.channels.setDefault" => await _agents.SetDefaultChannelAsync(RequirePayload<AgentChannelDefaultRequest>(request), token).ConfigureAwait(false),
                "agents.channels.launchHost" => await _agents.LaunchHostAsync(RequirePayload<AgentLaunchHostRequest>(request), token).ConfigureAwait(false),
                "agents.channels.catalog.plan" => await _agents.PlanCatalogConfirmAsync(RequirePayload<AgentCatalogConfirmPlanRequest>(request), token).ConfigureAwait(false),
                "agents.channels.catalog.issueTicket" => await _agents.IssueCatalogConfirmTicketAsync(RequirePayload<AgentCatalogIssueTicketRequest>(request), token).ConfigureAwait(false),
                "agents.channels.catalog.apply" => await _agents.ApplyCatalogConfirmAsync(RequirePayload<AgentCatalogApplyRequest>(request), token).ConfigureAwait(false),
                "agents.components.plan" => await _agents.PlanComponentAsync(RequirePayload<AgentComponentPlanRequest>(request), token).ConfigureAwait(false),
                "agents.components.issueTicket" => await _agents.IssueComponentTicketAsync(RequirePayload<AgentComponentIssueTicketRequest>(request), token).ConfigureAwait(false),
                "agents.components.execute" => await _agents.ExecuteComponentAsync(RequirePayload<AgentComponentExecuteRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.list" => await _agents.ListSessionsAsync(RequirePayload<AgentListSessionsRequest>(request).ManifestPath, token).ConfigureAwait(false),
                "agents.sessions.create" => await CreateAgentSessionAsync(RequirePayload<AgentCreateSessionRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.rename" => await RenameAgentSessionAsync(RequirePayload<AgentRenameSessionRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.mode" => await UpdateAgentSessionModeAsync(RequirePayload<AgentUpdateSessionModeRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.history" => await _agents.GetSessionHistoryAsync(RequirePayload<AgentSessionHistoryRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.delete.plan" => await _agents.PlanForceDeleteActiveRemoteAsync(RequirePayload<AgentDeleteRemotePlanRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.delete.issueTicket" => await _agents.IssueForceDeleteTicketAsync(RequirePayload<AgentDeleteRemoteIssueTicketRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.delete" => await DeleteAgentSessionAsync(RequirePayload<AgentDeleteSessionRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.send" => await _agents.SendPromptAsync(
                    RequirePayload<AgentSendPromptRequest>(request),
                    (eventType, manifestPath) => AppendEvent(eventType, manifestPath),
                    _lifetime).ConfigureAwait(false),
                "agents.sessions.cancel" => await _agents.CancelTurnAsync(RequirePayload<AgentCancelTurnRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.events" => await _agents.PollEventsAsync(RequirePayload<AgentPollEventsRequest>(request), token).ConfigureAwait(false),
                "agents.sessions.permission" => _agents.RespondPermission(RequirePayload<AgentPermissionDecisionRequest>(request)),
                "agents.canvas.history" => await _agents.GetCanvasHistoryAsync(RequirePayload<AgentCanvasHistoryRequest>(request), token).ConfigureAwait(false),
                "agents.canvas.undoTurn" => await _agents.UndoCanvasTurnAsync(
                    RequirePayload<AgentCanvasUndoTurnRequest>(request),
                    (eventType, manifestPath) => AppendEvent(eventType, manifestPath),
                    token).ConfigureAwait(false),
                "agents.canvas.selection" => UpdateAgentCanvasSelection(RequirePayload<AgentUpdateCanvasSelectionRequest>(request)),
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

    private bool UpdateAgentCanvasSelection(AgentUpdateCanvasSelectionRequest request)
    {
        _mcpExecutor.UpdateCanvasSelection(RequireText(request.ManifestPath), request.CanvasId, request.SelectedNodeIds);
        return true;
    }

    internal async Task<WireResponse> RunMcpAsync(WireRequest request, bool isAuthenticatedUi, McpSessionGrant? verifiedMcpGrant, CancellationToken token)
    {
        if (request.Version != PipeProtocol.Version || request.RequestId == Guid.Empty)
            return WireResponse.Failure(request.RequestId, "invalid-request", "A supported protocol version and request ID are required.");
        try
        {
            if (request.Method == "mcp.callTool")
            {
                if (verifiedMcpGrant is null)
                    return WireResponse.Failure(request.RequestId, "mcp-auth-required", "MCP 工具调用需要有效的短期会话授权令牌与 HMAC 证明。");
                McpToolCallRequest toolReq = RequirePayload<McpToolCallRequest>(request);
                McpToolCallResponse toolResp = await _mcpExecutor.ExecuteAsync(
                    verifiedMcpGrant,
                    toolReq,
                    (evType, manifestPath, canvasId) => AppendEvent(evType, manifestPath, canvasId),
                    token).ConfigureAwait(false);
                return WireResponse.Success(request.RequestId, toolResp);
            }

            if (!isAuthenticatedUi)
                return WireResponse.Failure(request.RequestId, "ui-auth-required", "当前窗口与后台服务的连接已失效，无法修改 MCP 设置。请先切换到已打开的 Apeiform 窗口（可查看系统托盘），或完全退出 Apeiform 后重新打开。");

            object result = request.Method switch
            {
                "mcp.status" => WithoutPayload(request, BuildMcpStatus),
                "mcp.setEnabled" => SetMcpEnabled(RequirePayload<McpSetEnabledRequest>(request).Enabled),
                "mcp.revokeGrant" => RevokeMcpGrant(RequirePayload<McpRevokeGrantRequest>(request).TokenId),
                "mcp.revokeAllGrants" => WithoutPayload(request, RevokeAllMcpGrants),
                _ => throw new BackendException("unknown-method", "Unknown MCP service method."),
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
        catch (Exception error)
        {
            Trace.WriteLine($"MCP background error: {error.GetType().Name}");
            return WireResponse.Failure(request.RequestId, "internal-error", "The background MCP operation could not be confirmed.");
        }
    }

    private McpServerStatusInfo BuildMcpStatus()
    {
        (string? exe, _) = AgentSessionManager.ResolveMcpServerBinary();
        return new McpServerStatusInfo(
            Enabled: _agents.GetMcpEnabled(),
            Transport: "stdio",
            NetworkPortOpened: false,
            ExecutablePath: exe,
            ExecutableAvailable: !string.IsNullOrWhiteSpace(exe),
            ActiveProjectPath: Volatile.Read(ref _activeUiProjectPath),
            ActiveGrants: _mcpAuth.ListActiveGrants(),
            ChannelSupport: AgentSessionManager.BuildChannelMcpSupportMatrix());
    }

    private McpServerStatusInfo SetMcpEnabled(bool enabled)
    {
        _agents.SetMcpEnabled(enabled);
        return BuildMcpStatus();
    }

    private McpServerStatusInfo RevokeMcpGrant(string tokenId)
    {
        if (_mcpAuth.RevokeGrant(tokenId))
            _ = _agents.ResetAllRuntimesAsync();
        return BuildMcpStatus();
    }

    private McpServerStatusInfo RevokeAllMcpGrants()
    {
        if (_mcpAuth.RevokeAll() > 0)
            _ = _agents.ResetAllRuntimesAsync();
        return BuildMcpStatus();
    }

    internal async Task<WireResponse> RunManifestAsync(WireRequest request, bool isAuthenticatedUi, CancellationToken token)
    {
        if (request.Version != PipeProtocol.Version || request.RequestId == Guid.Empty)
            return WireResponse.Failure(request.RequestId, "invalid-request", "A supported protocol version and request ID are required.");
        // Actor identity is assigned strictly by the server from channel authentication, never trusted from request payload.
        string verifiedActor = isAuthenticatedUi ? "ui" : "agent";
        try
        {
            object result = request.Method switch
            {
                "manifest.list" => await ExecuteManifestAsync(
                    RequirePayload<ManifestListRequest>(request), r => r.ManifestPath, isAuthenticatedUi,
                    r => _manifests.ListAsync(r, token)).ConfigureAwait(false),
                "manifest.get" => await ExecuteManifestAsync(
                    RequirePayload<ManifestGetRequest>(request), r => r.ManifestPath, isAuthenticatedUi,
                    r => _manifests.GetAsync(r, token)).ConfigureAwait(false),
                "manifest.create" => await ExecuteManifestChangeAsync(
                    RequirePayload<ManifestCreateRequest>(request), r => r.ManifestPath, isAuthenticatedUi,
                    r => _manifests.CreateAsync(r, verifiedActor, token)).ConfigureAwait(false),
                "manifest.update" => await ExecuteManifestChangeAsync(
                    RequirePayload<ManifestUpdateRequest>(request), r => r.ManifestPath, isAuthenticatedUi,
                    r => _manifests.UpdateAsync(r, verifiedActor, token)).ConfigureAwait(false),
                "manifest.delete" => await ExecuteManifestChangeAsync(
                    RequirePayload<ManifestDeleteRequest>(request), r => r.ManifestPath, isAuthenticatedUi,
                    r => _manifests.DeleteAsync(r, verifiedActor, token)).ConfigureAwait(false),
                "manifest.nextCode" => await ExecuteManifestAsync(
                    RequirePayload<ManifestNextCodeRequest>(request), r => r.ManifestPath, isAuthenticatedUi,
                    r => _manifests.NextCodeAsync(r, token)).ConfigureAwait(false),
                "manifest.item.get" => await ExecuteManifestAsync(
                    RequirePayload<ManifestItemGetRequest>(request), r => r.ManifestPath, isAuthenticatedUi,
                    r => _manifests.GetItemAsync(r, token)).ConfigureAwait(false),
                "manifest.item.create" => await ExecuteManifestChangeAsync(
                    RequirePayload<ManifestItemCreateRequest>(request), r => r.ManifestPath, isAuthenticatedUi,
                    r => _manifests.CreateItemAsync(r, verifiedActor, token)).ConfigureAwait(false),
                "manifest.item.update" => await ExecuteManifestChangeAsync(
                    RequirePayload<ManifestItemUpdateRequest>(request), r => r.ManifestPath, isAuthenticatedUi,
                    r => _manifests.UpdateItemAsync(r, verifiedActor, token)).ConfigureAwait(false),
                "manifest.item.delete" => await ExecuteManifestChangeAsync(
                    RequirePayload<ManifestItemDeleteRequest>(request), r => r.ManifestPath, isAuthenticatedUi,
                    r => _manifests.DeleteItemAsync(r, verifiedActor, token)).ConfigureAwait(false),
                "manifest.item.decide" => await ExecuteManifestChangeAsync(
                    RequirePayload<ManifestItemDecideRequest>(request), r => r.ManifestPath, isAuthenticatedUi,
                    r => _manifests.DecideItemAsync(r, verifiedActor, token)).ConfigureAwait(false),
                "manifest.exportJson" => await ExecuteManifestAsync(
                    RequirePayload<ManifestExportRequest>(request), r => r.ManifestPath, isAuthenticatedUi,
                    r => _manifests.ExportJsonAsync(r, token)).ConfigureAwait(false),
                "manifest.importJson" => await ExecuteManifestChangeAsync(
                    RequirePayload<ManifestImportRequest>(request), r => r.ManifestPath, isAuthenticatedUi,
                    r => _manifests.ImportJsonAsync(r, verifiedActor, token)).ConfigureAwait(false),
                "manifest.gate.decide" => await ExecuteManifestChangeAsync(
                    RequirePayload<ManifestGateDecideRequest>(request), r => r.ManifestPath, isAuthenticatedUi,
                    r => _manifests.DecideGateAsync(r, verifiedActor, token)).ConfigureAwait(false),
                "manifest.audit.list" => await ExecuteManifestAsync(
                    RequirePayload<ManifestAuditListRequest>(request), r => r.ManifestPath, isAuthenticatedUi,
                    r => _manifests.ListAuditAsync(r, token)).ConfigureAwait(false),
                _ => throw new BackendException("unknown-method", "Unknown manifest service method."),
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
            return WireResponse.Failure(request.RequestId, "access-denied", "The required manifest resource could not be accessed.");
        }
        catch (IOException)
        {
            return WireResponse.Failure(request.RequestId, "io-error", "A local manifest operation could not be confirmed.");
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Manifest background error: {error.GetType().Name}");
            return WireResponse.Failure(request.RequestId, "internal-error", "The background manifest operation could not be confirmed.");
        }
    }

    internal async Task<WireResponse> RunBlenderAsync(WireRequest request, bool isAuthenticatedUi, CancellationToken token)
    {
        if (request.Version != PipeProtocol.Version || request.RequestId == Guid.Empty)
            return WireResponse.Failure(request.RequestId, "invalid-request", "A supported protocol version and request ID are required.");
        if (!isAuthenticatedUi)
            return WireResponse.Failure(request.RequestId, "ui-auth-required", "当前窗口与后台服务的连接已失效，无法执行 Blender 桌面管理操作。请先切换到已打开的 Apeiform 窗口（可查看系统托盘），或完全退出 Apeiform 后重新打开。");
        try
        {
            object result = request.Method switch
            {
                "blender.status" => await WithoutPayloadAsync(request, () => _blender.DetectStatusAsync(token)).ConfigureAwait(false),
                "blender.config.save" => await _blender.SaveConfigAsync(RequirePayload<BlenderConfigSaveRequest>(request), token).ConfigureAwait(false),
                "blender.launch" => await WithoutPayloadAsync(request, () => _blender.LaunchInteractiveAsync(token)).ConfigureAwait(false),
                "blender.model.run" => await _blender.RunModelingAsync(
                    RequirePayload<BlenderRunModelingRequest>(request),
                    actorSource: "ui",
                    onProjectEvent: (evType, manifestPath, canvasId) => AppendEvent(evType, manifestPath, canvasId),
                    approval: null,
                    ct: token).ConfigureAwait(false),
                "blender.tasks.list" => await _blender.ListTasksAsync(RequirePayload<BlenderTaskListRequest>(request), token).ConfigureAwait(false),
                "blender.scene.inspect" => await _blender.InspectSceneAsync(RequirePayload<BlenderInspectSceneRequest>(request), token).ConfigureAwait(false),
                _ => throw new BackendException("unknown-method", "Unknown Blender service method."),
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
            return WireResponse.Failure(request.RequestId, "access-denied", "The required Blender project file could not be accessed.");
        }
        catch (IOException)
        {
            return WireResponse.Failure(request.RequestId, "io-error", "A local Blender file operation could not be confirmed.");
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Blender background error: {error.GetType().Name}");
            return WireResponse.Failure(request.RequestId, "internal-error", "The background Blender operation could not be confirmed.");
        }
    }

    private static T RequireUiChannel<T>(bool isAuthenticatedUi, Func<T> action)
    {
        if (!isAuthenticatedUi)
            throw new BackendException("ui-auth-required", "当前窗口与后台服务的连接已失效，无法完成此操作。请先切换到已打开的 Apeiform 窗口（可查看系统托盘），或完全退出 Apeiform 后重新打开。");
        return action();
    }

    private ProjectSnapshot TrackUiProject(ProjectSnapshot snapshot)
    {
        // UI active project is tracked strictly separate from explicit Agent authorization;
        // opening a project in UI never grants implicit Agent channel access.
        if (!string.IsNullOrWhiteSpace(snapshot.ManifestPath))
        {
            string full = Path.GetFullPath(snapshot.ManifestPath);
            Volatile.Write(ref _activeUiProjectPath, full);
            _ = Task.Run(() => _blender.RecoverPendingJournalsAsync(full));
        }
        return snapshot;
    }

    private void EnforceAgentProjectBinding(string requestedManifestPath, bool isAuthenticatedUi)
    {
        if (isAuthenticatedUi)
            return;
        string? boundAgentProject = Volatile.Read(ref _authorizedAgentProjectPath);
        // Fail-closed: unauthenticated/agent channels have ZERO Manifest access unless an explicit Agent project authorization exists.
        if (string.IsNullOrWhiteSpace(boundAgentProject))
            throw new BackendException("agent-project-unauthorized", "当前未建立 Agent 项目显式授权，已拒绝未认证通道访问 Manifest。");
        string normalized;
        try { normalized = Path.GetFullPath(RequireText(requestedManifestPath).Trim()); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new BackendException("invalid-payload", "项目清单路径格式无效。");
        }
        if (!string.Equals(normalized, boundAgentProject, StringComparison.OrdinalIgnoreCase))
            throw new BackendException("manifest-project-mismatch", "Agent 通道只能访问显式授权的项目，跨项目路径访问已拒绝。");
    }

    private Task<TResult> ExecuteManifestAsync<TRequest, TResult>(
        TRequest request,
        Func<TRequest, string> pathSelector,
        bool isAuthenticatedUi,
        Func<TRequest, Task<TResult>> action)
    {
        EnforceAgentProjectBinding(pathSelector(request), isAuthenticatedUi);
        return action(request);
    }

    private async Task<TResult> ExecuteManifestChangeAsync<TRequest, TResult>(
        TRequest request,
        Func<TRequest, string> pathSelector,
        bool isAuthenticatedUi,
        Func<TRequest, Task<TResult>> action)
    {
        string path = pathSelector(request);
        EnforceAgentProjectBinding(path, isAuthenticatedUi);
        TResult result = await action(request).ConfigureAwait(false);
        AppendEvent("manifest.updated", path);
        return result;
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
