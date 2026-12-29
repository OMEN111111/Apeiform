using System.Text.Json;
using Apeiform.Contracts;
using Apeiform.Storage;
using Microsoft.Web.WebView2.Core;

namespace Apeiform.Desktop;

internal sealed partial class MainWindow
{
    private async Task<object?> DispatchAsync(BridgeMessage call, IReadOnlyList<object>? additionalObjects = null)
    {
        switch (call.Method)
        {
            case "desktop.ready":
                frontendReady = true;
                if (activeManifest is not null)
                    openable.Add(activeManifest);
                return new { settings = preferences.Value, initialProject = activeManifest ?? launch.ManifestPath, maximized = WindowState == FormWindowState.Maximized };
            case "desktop.windowAction":
                switch (Payload<DesktopAction>(call).Action)
                {
                    case "minimize": WindowState = FormWindowState.Minimized; break;
                    case "toggleMaximize": ToggleMaximized(); break;
                    case "close": RequestClose(exit: false); break;
                    default: throw new BridgeException("invalid_request", "The window action is not supported.");
                }
                return true;
            case "desktop.openSubscription":
                var accountPage = Payload<DesktopAction>(call).Action switch
                {
                    "chatgpt" => "https://developers.openai.com/api/docs/guides/chatgpt-api-credits",
                    "antigravity" => "https://antigravity.google/docs/install",
                    _ => throw new BridgeException("invalid_request", "The provider page is not supported."),
                };
                using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(accountPage) { UseShellExecute = true })) { }
                return true;
            case "desktop.pickFolder":
                using (var dialog = new FolderBrowserDialog
                {
                    Description = NativeText("选择项目文件夹", "Choose a project folder"),
                    UseDescriptionForTitle = true,
                    ShowNewFolderButton = true,
                })
                {
                    pickedDirectory = dialog.ShowDialog(this) == DialogResult.OK ? Path.GetFullPath(dialog.SelectedPath) : null;
                    return pickedDirectory;
                }
            case "desktop.pickProject":
                using (var dialog = new OpenFileDialog
                {
                    Title = NativeText("打开 Apeiform 项目", "Open an Apeiform project"),
                    Filter = "Apeiform (*.apeiform)|*.apeiform",
                    CheckFileExists = true,
                    RestoreDirectory = true,
                })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK)
                        return null;
                    var path = Path.GetFullPath(dialog.FileName);
                    openable.Add(path);
                    return path;
                }
            case "desktop.pickFfmpeg":
                using (var dialog = new OpenFileDialog
                {
                    Title = NativeText("选择 FFmpeg 可执行文件", "Select FFmpeg executable"),
                    Filter = "ffmpeg.exe|ffmpeg.exe",
                    CheckFileExists = true,
                    RestoreDirectory = true,
                })
                {
                    return dialog.ShowDialog(this) == DialogResult.OK ? Path.GetFullPath(dialog.FileName) : null;
                }
            case "desktop.pickAsset":
                var requestedKind = Payload<AssetKind>(call).Kind;
                bool autoDetect = string.IsNullOrWhiteSpace(requestedKind) || string.Equals(requestedKind, "all", StringComparison.OrdinalIgnoreCase);
                using (var dialog = new OpenFileDialog
                {
                    Title = NativeText("导入项目资产", "Import a project asset"),
                    Filter = FilterFor(autoDetect ? "all" : requestedKind!),
                    CheckFileExists = true,
                    RestoreDirectory = true,
                })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK)
                    {
                        pickedAsset = null;
                        return null;
                    }
                    pickedAsset = Path.GetFullPath(dialog.FileName);
                    if (!autoDetect)
                        return pickedAsset;
                    var inferred = AssetFormats.InferKind(Path.GetExtension(pickedAsset))
                        ?? throw new BridgeException("unsupported_format", "The selected file format is not supported.");
                    return new PickedAssetResult(pickedAsset, inferred);
                }
            case "desktop.resolveDroppedFiles":
                return ResolveDroppedFiles(additionalObjects);
            case "desktop.revealAsset":
                var reveal = Payload<RevealAssetRequest>(call);
                RequireAuthorizedPath(reveal.ManifestPath, activeManifest);
                string assetFullPath;
                using (var project = ProjectStore.Open(reveal.ManifestPath))
                {
                    var asset = project.GetSnapshot().Assets.FirstOrDefault(a => a.AssetId == reveal.AssetId)
                        ?? throw new BridgeException("asset_missing", "The asset is unavailable.");
                    assetFullPath = !string.IsNullOrWhiteSpace(asset.ExternalPath)
                        ? Path.GetFullPath(asset.ExternalPath)
                        : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(reveal.ManifestPath)!, asset.RelativePath));
                }
                if (!File.Exists(assetFullPath))
                    throw new BridgeException("asset_missing", "The local file could not be found.");
                using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe")
                {
                    Arguments = $"/select,\"{assetFullPath.Replace("\"", "")}\"",
                    UseShellExecute = false,
                })) { }
                return true;
            case "desktop.savePreferences":
                var settings = preferences.Save(Payload<Settings>(call));
                UpdateFrameColor();
                UpdateTray();
                return settings;
            case "desktop.requestClose":
                RequestClose(Payload<CloseRequest>(call).Exit);
                return true;
            case "desktop.finishClose":
                if (closeRequest is not bool requestedExit)
                    throw new BridgeException("invalid_request", "No pending window close.");
                var choice = Payload<CloseRequest>(call);
                if (!choice.Approved)
                {
                    closeRequest = null;
                    return false;
                }
                return await CompleteCloseAsync(requestedExit);
            case "projects.recent":
                var recents = await BackendCall<RecentProject[]>(call.Method);
                foreach (var recent in recents)
                    openable.Add(recent.ManifestPath);
                return recents;
            case "projects.removeRecent":
                var rem = Payload<OpenProjectRequest>(call);
                var remaining = await BackendCall<RecentProject[]>(call.Method, rem);
                string remFull = Path.GetFullPath(rem.ManifestPath);
                if (!string.Equals(remFull, activeManifest, StringComparison.OrdinalIgnoreCase))
                    openable.Remove(remFull);
                return remaining;
            case "projects.create":
                var create = Payload<CreateProjectRequest>(call);
                RequireAuthorizedPath(create.Directory, pickedDirectory);
                return ActivateProject(await BackendCall<ProjectSnapshot>(call.Method, create));
            case "projects.open":
                var open = Payload<OpenProjectRequest>(call);
                if (!openable.Contains(Path.GetFullPath(open.ManifestPath)))
                    throw new BridgeException("access_denied", "Choose an Apeiform project through the desktop dialog.");
                return ActivateProject(await BackendCall<ProjectSnapshot>(call.Method, open));
            case "canvases.create":
                var add = Payload<CreateCanvasRequest>(call);
                RequireAuthorizedPath(add.ManifestPath, activeManifest);
                return await BackendCall<ProjectSnapshot>(call.Method, add);
            case "canvases.save":
                var save = Payload<SaveCanvasRequest>(call);
                RequireAuthorizedPath(save.ManifestPath, activeManifest);
                return await BackendCall<ProjectSnapshot>(call.Method, save);
            case "assets.import":
                var import = Payload<ImportAssetRequest>(call);
                RequireAuthorizedPath(import.ManifestPath, activeManifest);
                RequireAuthorizedAssetSource(import.SourcePath);
                return await BackendCall<ProjectSnapshot>(call.Method, import);
            case "assets.importFile":
                var importFile = Payload<ImportAssetRequest>(call);
                RequireAuthorizedPath(importFile.ManifestPath, activeManifest);
                RequireAuthorizedAssetSource(importFile.SourcePath);
                return await BackendCall<ImportAssetBytesResult>(call.Method, importFile);
            case "assets.importBytes":
                return await CanvasCommand<ImportAssetBytesRequest, ImportAssetBytesResult>(call, request => request.ManifestPath);
            case "assets.inspectDelete":
                return await CanvasCommand<AssetDeleteInspectRequest, AssetDeletePlan>(call, request => request.ManifestPath);
            case "assets.delete":
                return await CanvasCommand<DeleteAssetRequest, DeleteAssetResult>(call, request => request.ManifestPath);
            case "images.encodeRgba":
                return await CanvasCommand<EncodeImageRequest, ImportAssetBytesResult>(call, request => request.ManifestPath);
            case "models.inspect":
                return await CanvasCommand<ModelInspectRequest, ModelInspectResult>(call, request => request.ManifestPath);
            case "models.preview":
                return await CanvasCommand<ModelPreviewRequest, ModelPreviewResult>(call, request => request.ManifestPath);
            case "models.convert":
                return await CanvasCommand<ConvertModelRequest, ConvertModelResult>(call, request => request.ManifestPath);
            case "media.ffmpegStatus":
                return await BackendCall<FfmpegStatus>(call.Method);
            case "media.inspect":
                return await CanvasCommand<MediaInspectRequest, MediaInspectResult>(call, request => request.ManifestPath);
            case "videos.proxy":
                return await CanvasCommand<VideoProxyRequest, VideoProxyResult>(call, request => request.ManifestPath);
            case "videos.extractFrames":
                return await CanvasCommand<VideoExtractFramesRequest, VideoExtractFramesResult>(call, request => request.ManifestPath);
            case "videos.extractAudio":
                return await CanvasCommand<VideoExtractAudioRequest, MediaOperationResult>(call, request => request.ManifestPath);
            case "videos.convert":
                return await CanvasCommand<ConvertMediaRequest, MediaOperationResult>(call, request => request.ManifestPath);
            case "videos.roughCut":
                return await CanvasCommand<VideoRoughCutRequest, MediaOperationResult>(call, request => request.ManifestPath);
            case "videos.enhanceLocal":
                return await CanvasCommand<VideoEnhanceLocalRequest, MediaOperationResult>(call, request => request.ManifestPath);
            case "videos.trackMask":
                return await CanvasCommand<VideoTrackMaskRequest, VideoTrackMaskResult>(call, request => request.ManifestPath);
            case "providers.list":
                return await BackendCall<ProviderProfile[]>(call.Method);
            case "providers.detectComfy":
                return await BackendCall<DetectedComfyInstall>(call.Method);
            case "providers.nodeInfo":
                return await BackendCall<Dictionary<string, Dictionary<string, ComfyFieldSpec>>>(call.Method, Payload<ProviderNodeInfoRequest>(call));
            case "providers.save":
                return await BackendCall<ProviderProfile>(call.Method, Payload<SaveProviderRequest>(call));
            case "providers.delete":
                return await BackendCall<bool>(call.Method, Payload<ProviderRequest>(call));
            case "providers.diagnose":
                return await BackendCall<ProviderDiagnostic>(call.Method, Payload<ProviderRequest>(call));
            case "providers.balance":
                return await BackendCall<ProviderBalance?>(call.Method, Payload<ProviderRequest>(call));
            case "providers.discoverModels":
                return await BackendCall<ProviderDiagnostic>(call.Method, Payload<SaveProviderRequest>(call));
            case "providers.start":
            case "providers.stop":
                return await BackendCall<ManagedComfyStatus>(call.Method, Payload<ProviderRequest>(call));
            case "providers.workflowFiles":
                return await BackendCall<string[]>(call.Method, Payload<ProviderRequest>(call));
            case "providers.readWorkflow":
                return await BackendCall<ProviderWorkflowFile>(call.Method, Payload<ProviderWorkflowFileRequest>(call));
            case "tasks.submit":
                return await CanvasCommand<SubmitGenerationRequest, GenerationTask[]>(call, request => request.ManifestPath);
            case "tasks.list":
                return await CanvasCommand<CanvasTaskRequest, CanvasTaskQueue>(call, request => request.ManifestPath);
            case "tasks.cancel":
            case "tasks.retry":
            case "tasks.queryRemote":
                return await CanvasCommand<GenerationTaskAction, CanvasTaskQueue>(call, request => request.ManifestPath);
            case "tasks.priority":
                return await CanvasCommand<GenerationPriorityRequest, CanvasTaskQueue>(call, request => request.ManifestPath);
            case "tasks.pause":
                return await CanvasCommand<CanvasPauseRequest, CanvasTaskQueue>(call, request => request.ManifestPath);
            case "tasks.costSummary":
                return await CanvasCommand<OpenProjectRequest, TaskCostSummary[]>(call, request => request.ManifestPath);
            case "agents.providers":
                return await BackendCall<AgentProviderInfo[]>(call.Method);
            case "agents.models":
                return await BackendCall<AgentModelListResult>(call.Method, Payload<AgentListModelsRequest>(call));
            case "agents.sessions.list":
                return await CanvasCommand<AgentListSessionsRequest, AgentSession[]>(call, request => request.ManifestPath);
            case "agents.sessions.create":
                return await CanvasCommand<AgentCreateSessionRequest, AgentSession>(call, request => request.ManifestPath);
            case "agents.sessions.rename":
                return await CanvasCommand<AgentRenameSessionRequest, AgentSession>(call, request => request.ManifestPath);
            case "agents.sessions.mode":
                return await CanvasCommand<AgentUpdateSessionModeRequest, AgentSession>(call, request => request.ManifestPath);
            case "agents.sessions.history":
                return await CanvasCommand<AgentSessionHistoryRequest, AgentSessionHistory>(call, request => request.ManifestPath);
            case "agents.sessions.delete":
                return await CanvasCommand<AgentDeleteSessionRequest, bool>(call, request => request.ManifestPath);
            case "agents.sessions.send":
                return await CanvasCommand<AgentSendPromptRequest, AgentSendPromptResult>(call, request => request.ManifestPath);
            case "agents.sessions.cancel":
                return await CanvasCommand<AgentCancelTurnRequest, bool>(call, request => request.ManifestPath);
            case "agents.sessions.events":
                return await CanvasCommand<AgentPollEventsRequest, AgentEventBatch>(call, request => request.ManifestPath);
            case "agents.sessions.permission":
                return await CanvasCommand<AgentPermissionDecisionRequest, bool>(call, request => request.ManifestPath);
            case "manifest.list":
                return await CanvasCommand<ManifestListRequest, ManifestSummary[]>(call, request => request.ManifestPath);
            case "manifest.get":
                return await CanvasCommand<ManifestGetRequest, ManifestDocument>(call, request => request.ManifestPath);
            case "manifest.create":
                return await CanvasCommand<ManifestCreateRequest, ManifestDocument>(call, request => request.ManifestPath);
            case "manifest.update":
                return await CanvasCommand<ManifestUpdateRequest, ManifestDocument>(call, request => request.ManifestPath);
            case "manifest.delete":
                return await CanvasCommand<ManifestDeleteRequest, bool>(call, request => request.ManifestPath);
            case "manifest.nextCode":
                return await CanvasCommand<ManifestNextCodeRequest, ManifestNextCodeResult>(call, request => request.ManifestPath);
            case "manifest.item.get":
                return await CanvasCommand<ManifestItemGetRequest, ManifestItemDetail>(call, request => request.ManifestPath);
            case "manifest.item.create":
                return await CanvasCommand<ManifestItemCreateRequest, ManifestItem>(call, request => request.ManifestPath);
            case "manifest.item.update":
                return await CanvasCommand<ManifestItemUpdateRequest, ManifestItem>(call, request => request.ManifestPath);
            case "manifest.item.delete":
                return await CanvasCommand<ManifestItemDeleteRequest, ManifestItemDeleteResult>(call, request => request.ManifestPath);
            case "manifest.item.decide":
                return await CanvasCommand<ManifestItemDecideRequest, ManifestItem>(call, request => request.ManifestPath);
            case "manifest.exportJson":
                return await CanvasCommand<ManifestExportRequest, ManifestExportResult>(call, request => request.ManifestPath);
            case "manifest.importJson":
                return await CanvasCommand<ManifestImportRequest, ManifestImportResult>(call, request => request.ManifestPath);
            case "manifest.gate.decide":
                return await CanvasCommand<ManifestGateDecideRequest, ManifestGateDecideResult>(call, request => request.ManifestPath);
            case "manifest.audit.list":
                return await CanvasCommand<ManifestAuditListRequest, ManifestAuditEntry[]>(call, request => request.ManifestPath);
            case "service.status":
                return await BackendCall<ServiceStatus>(call.Method);
            default:
                throw new BridgeException("unknown_method", "The desktop bridge does not provide this action.");
        }
    }

    private async Task<T> BackendCall<T>(string method, object? payload = null) =>
        await (await ConnectAsync()).CallAsync<T>(method, payload, lifetime.Token);

    private Task<TResult> CanvasCommand<TRequest, TResult>(BridgeMessage call, Func<TRequest, string> projectPath)
        where TRequest : class
    {
        var request = Payload<TRequest>(call);
        RequireAuthorizedPath(projectPath(request), activeManifest);
        return BackendCall<TResult>(call.Method, request);
    }

    private ProjectSnapshot ActivateProject(ProjectSnapshot project)
    {
        activeManifest = project.ManifestPath;
        openable.Add(activeManifest);
        Text = $"{project.Name} — Apeiform";
        return project;
    }

    private static T Payload<T>(BridgeMessage call) where T : class =>
        call.Payload?.Deserialize<T>(Json) ?? throw new BridgeException("invalid_request", "The action needs valid input.");

    private static void RequireAuthorizedPath(string proposed, string? authorized)
    {
        if (authorized is null || !Path.GetFullPath(proposed).Equals(authorized, StringComparison.OrdinalIgnoreCase))
            throw new BridgeException("access_denied", "Use the project or file selected in Apeiform.");
    }

    private void RequireAuthorizedAssetSource(string proposed)
    {
        var full = Path.GetFullPath(proposed);
        if ((pickedAsset is not null && full.Equals(pickedAsset, StringComparison.OrdinalIgnoreCase)) ||
            authorizedDropPaths.Contains(full))
        {
            return;
        }
        throw new BridgeException("access_denied", "Use a file picked or dropped into Apeiform.");
    }

    private ResolvedDropFile[] ResolveDroppedFiles(IReadOnlyList<object>? additionalObjects)
    {
        if (additionalObjects is null || additionalObjects.Count == 0)
            return [];
        var projectDir = activeManifest is not null ? Path.GetDirectoryName(activeManifest) : null;
        var projectPrefix = projectDir is not null ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDir)) + Path.DirectorySeparatorChar : null;
        var results = new List<ResolvedDropFile>();
        foreach (var item in additionalObjects)
        {
            if (item is not CoreWebView2File file || string.IsNullOrWhiteSpace(file.Path))
                continue;
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(file.Path));
            if (!File.Exists(fullPath))
                continue;
            var name = Path.GetFileName(fullPath);
            var ext = Path.GetExtension(fullPath).ToLowerInvariant();
            var kind = AssetFormats.InferKind(ext);
            var insideProject = projectPrefix is not null && fullPath.StartsWith(projectPrefix, StringComparison.OrdinalIgnoreCase);
            if (kind is not null)
                authorizedDropPaths.Add(fullPath);
            results.Add(new ResolvedDropFile(fullPath, name, ext, kind, insideProject, kind is not null));
        }
        return [.. results];
    }

    private sealed record ResolvedDropFile(string Path, string Name, string Extension, string? Kind, bool InsideProject, bool Supported);

    private string FilterFor(string kind)
    {
        if (string.Equals(kind, "all", StringComparison.OrdinalIgnoreCase))
        {
            const string imgExts = "*.png;*.jpg;*.jpeg;*.webp;*.tif;*.tiff;*.exr;*.gif;*.bmp";
            const string mdlExts = "*.obj;*.glb;*.gltf;*.fbx;*.usd;*.usda;*.usdc;*.usdz;*.stl;*.3mf";
            const string vidExts = "*.mp4;*.mov;*.mkv;*.webm;*.avi;*.mpeg;*.mpg";
            const string audExts = "*.wav;*.mp3;*.flac;*.ogg;*.opus;*.m4a;*.aac";
            return string.Join('|',
                NativeText("所有支持的资产", "All supported assets"), $"{imgExts};{mdlExts};{vidExts};{audExts}",
                NativeText("图片", "Images"), imgExts,
                NativeText("模型", "Models"), mdlExts,
                NativeText("视频", "Video"), vidExts,
                NativeText("音频", "Audio"), audExts);
        }
        var (chinese, english, files) = kind switch
        {
            "image" => ("图片", "Images", "*.png;*.jpg;*.jpeg;*.webp;*.tif;*.tiff;*.exr;*.gif;*.bmp"),
            "mask" => ("遮罩", "Masks", "*.png;*.jpg;*.jpeg;*.webp;*.tif;*.tiff;*.exr;*.gif;*.bmp"),
            "model" => ("模型", "Models", "*.obj;*.glb;*.gltf;*.fbx;*.usd;*.usda;*.usdc;*.usdz;*.stl;*.3mf"),
            "video" => ("视频", "Video", "*.mp4;*.mov;*.mkv;*.webm;*.avi;*.mpeg;*.mpg"),
            "audio" => ("音频", "Audio", "*.wav;*.mp3;*.flac;*.ogg;*.opus;*.m4a;*.aac"),
            _ => throw new BridgeException("invalid_request", "Choose a supported asset kind."),
        };
        return $"{NativeText(chinese, english)}|{files}";
    }

    private sealed record CloseRequest(bool Exit, bool Approved);
    private sealed record AssetKind(string? Kind = null);
    private sealed record PickedAssetResult(string Path, string Kind);
    private sealed record RevealAssetRequest(string ManifestPath, Guid AssetId);
}
