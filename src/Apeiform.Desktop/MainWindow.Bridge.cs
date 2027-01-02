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
                string? activationManifest = Interlocked.Exchange(ref pendingActivationManifest, null);
                if (activationManifest is not null)
                    openable.Add(activationManifest);
                if (activeManifest is not null)
                    openable.Add(activeManifest);
                return new
                {
                    settings = preferences.Value,
                    initialProject = activationManifest ?? activeManifest ?? launch.ManifestPath,
                    maximized = WindowState == FormWindowState.Maximized,
                    appVersion = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "0.7.5",
                    dataDirectory = launch.DataDirectory,
                };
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
            case "desktop.pickBlender":
                using (var dialog = new OpenFileDialog
                {
                    Title = NativeText("选择 Blender 5.1+ 可执行文件", "Select Blender 5.1+ executable"),
                    Filter = "blender.exe|blender.exe",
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
            case "desktop.openDataFolder":
                {
                    string dir = Path.GetFullPath(launch.DataDirectory);
                    Directory.CreateDirectory(dir);
                    using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe")
                    {
                        Arguments = $"\"{dir}\"",
                        UseShellExecute = false,
                    })) { }
                    return true;
                }
            case "desktop.openProjectFolder":
                {
                    if (string.IsNullOrWhiteSpace(activeManifest))
                        throw new BridgeException("project_missing", NativeText("当前没有打开的项目。", "No project is open."));
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(activeManifest));
                    if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                        throw new BridgeException("project_missing", NativeText("当前项目目录不存在。", "The project folder no longer exists."));
                    using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe")
                    {
                        Arguments = $"\"{dir}\"",
                        UseShellExecute = false,
                    })) { }
                    return true;
                }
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
                {
                    AgentListModelsRequest modelsReq = Payload<AgentListModelsRequest>(call);
                    return await BackendCall<AgentModelListResult>(call.Method, modelsReq with { ProjectPath = modelsReq.ProjectPath ?? activeManifest });
                }
            case "agents.channels.list":
                return await BackendCall<AgentChannelRecord[]>(call.Method);
            case "agents.channels.probe":
            {
                var probeReq = Payload<AgentChannelProbeRequest>(call);
                return await BackendCall<AgentChannelProbeResult>(call.Method, probeReq with { ProjectPath = probeReq.ProjectPath ?? activeManifest });
            }
            case "agents.channels.verify":
            {
                var verifyReq = Payload<AgentChannelVerifyRequest>(call);
                return await BackendCall<AgentChannelVerifyResult>(call.Method, verifyReq with { ProjectPath = verifyReq.ProjectPath ?? activeManifest });
            }
            case "agents.channels.models.save":
            {
                var modelsSaveReq = Payload<AgentChannelModelsUpdateRequest>(call);
                return await BackendCall<AgentChannelRecord>(call.Method, modelsSaveReq with { ProjectPath = modelsSaveReq.ProjectPath ?? activeManifest });
            }
            case "agents.channels.save":
                {
                    AgentChannelSaveRequest saveReq = Payload<AgentChannelSaveRequest>(call);
                    return await BackendCall<AgentChannelRecord>(call.Method, saveReq with { ProjectPath = saveReq.ProjectPath ?? activeManifest });
                }
            case "agents.channels.delete":
                return await BackendCall<bool>(call.Method, Payload<AgentChannelDeleteRequest>(call));
            case "agents.channels.setEnabled":
                return await BackendCall<AgentChannelRecord>(call.Method, Payload<AgentChannelToggleRequest>(call));
            case "agents.channels.setDefault":
                return await BackendCall<AgentChannelRecord[]>(call.Method, Payload<AgentChannelDefaultRequest>(call));
            case "agents.channels.launchHost":
                return await BackendCall<AgentLaunchHostResult>(call.Method, Payload<AgentLaunchHostRequest>(call));
            case "agents.channels.catalog.apply":
            {
                // B3: Strictly server-computed catalog confirmation/revocation gated by Desktop native WinForms dialog + internal one-time ticket.
                var uiReq = Payload<UiCatalogApplyRequest>(call);
                AgentCatalogConfirmPlan plan = await BackendCall<AgentCatalogConfirmPlan>(
                    "agents.channels.catalog.plan",
                    new AgentCatalogConfirmPlanRequest(uiReq.ChannelId, uiReq.AccountId, uiReq.Revoke, activeManifest));
                if (!plan.Allowed || string.IsNullOrWhiteSpace(plan.PlanDigestSha256))
                    throw new BridgeException("catalog_disallowed", plan.Note ?? NativeText("当前无可确认或可撤销的目录模型。", "No catalog models eligible for this action."));

                string actionLabel = plan.Revoke
                    ? NativeText("撤销目录模型确认", "Revoke catalog model confirmation")
                    : NativeText("确认启用参考目录模型（仅对当前账号生效）", "Confirm reference catalog models (current account only)");
                string accountScope = string.IsNullOrWhiteSpace(plan.AccountId)
                    ? NativeText("当前实时已登录账号", "Live authenticated account(s)")
                    : plan.AccountId;
                string prompt = NativeText(
                    $"确认执行目录模型操作？\n\n操作：{actionLabel}\n渠道：{plan.ChannelId}\n绑定账号：{accountScope}\n目标三元组：{plan.Summary}\n计划摘要：{plan.PlanDigestSha256[..16]}…\n\n说明：{plan.Note}",
                    $"Confirm catalog model action?\n\nAction: {actionLabel}\nChannel: {plan.ChannelId}\nAccount scope: {accountScope}\nTarget triples: {plan.Summary}\nDigest: {plan.PlanDigestSha256[..16]}…\n\nNote: {plan.Note}");
                DialogResult answer = MessageBox.Show(
                    this,
                    prompt,
                    NativeText("Apeiform 目录模型原生确认", "Apeiform Catalog Model Confirmation"),
                    MessageBoxButtons.YesNo,
                    plan.Revoke ? MessageBoxIcon.Information : MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (answer != DialogResult.Yes)
                    throw new BridgeException("catalog_cancelled", NativeText("已取消目录模型确认操作。", "Catalog model confirmation cancelled."));

                AgentCatalogConfirmTicket ticket = await BackendCall<AgentCatalogConfirmTicket>(
                    "agents.channels.catalog.issueTicket",
                    new AgentCatalogIssueTicketRequest(plan.ChannelId, plan.AccountId, plan.Revoke, plan.PlanDigestSha256, activeManifest));

                return await BackendCall<AgentChannelRecord>(
                    "agents.channels.catalog.apply",
                    new AgentCatalogApplyRequest(
                        ticket.ChannelId,
                        ticket.AccountId,
                        ticket.Revoke,
                        ticket.ConfirmationTicket,
                        ticket.PlanDigestSha256,
                        activeManifest));
            }
            case "agents.components.plan":
                // I2: Plan is strictly read-only preview (0 tickets minted).
                return await BackendCall<AgentComponentPlan>(call.Method, Payload<AgentComponentPlanRequest>(call));
            case "agents.components.execute":
            {
                // I2: Preview first (0 tickets minted), confirm natively via WinForms, then mint a single-use ticket via internal-only IPC.
                var uiReq = Payload<UiComponentExecuteRequest>(call);
                AgentComponentPlan freshPlan = await BackendCall<AgentComponentPlan>(
                    "agents.components.plan",
                    new AgentComponentPlanRequest(uiReq.ChannelId, uiReq.Action));
                if (!freshPlan.Allowed || !freshPlan.CanExecuteAutomatically ||
                    string.IsNullOrWhiteSpace(freshPlan.PlanDigestSha256))
                {
                    throw new BridgeException("component_disallowed", freshPlan.Note);
                }

                string modeLabel = uiReq.DryRun
                    ? NativeText("干跑校验（不会修改本机已装软件）", "Dry-run validation (no local software modified)")
                    : NativeText("实际执行官方安装/更新命令", "Live execution of official install/update command");
                string prompt = NativeText(
                    $"确认执行组件操作？\n\n组件：{freshPlan.ComponentName}\n模式：{modeLabel}\n官方来源：{freshPlan.OfficialSource}\n白名单命令：{freshPlan.CommandSummary}\n计划摘要：{freshPlan.PlanDigestSha256[..16]}…",
                    $"Confirm component action?\n\nComponent: {freshPlan.ComponentName}\nMode: {modeLabel}\nSource: {freshPlan.OfficialSource}\nCommand: {freshPlan.CommandSummary}\nDigest: {freshPlan.PlanDigestSha256[..16]}…");
                DialogResult answer = MessageBox.Show(
                    this,
                    prompt,
                    NativeText("Apeiform 组件安全确认", "Apeiform Component Confirmation"),
                    MessageBoxButtons.YesNo,
                    uiReq.DryRun ? MessageBoxIcon.Information : MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (answer != DialogResult.Yes)
                    throw new BridgeException("component_cancelled", NativeText("已取消组件安装/更新操作。", "Component action cancelled."));

                AgentComponentTicket ticket = await BackendCall<AgentComponentTicket>(
                    "agents.components.issueTicket",
                    new AgentComponentIssueTicketRequest(freshPlan.ChannelId, freshPlan.Action, freshPlan.PlanDigestSha256));

                return await BackendCall<AgentComponentExecuteResult>(
                    call.Method,
                    new AgentComponentExecuteRequest(
                        ticket.ChannelId,
                        ticket.Action,
                        ticket.ConfirmationTicket,
                        ticket.PlanDigestSha256,
                        uiReq.DryRun));
            }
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
            {
                // B2: Strip any frontend ticket fields; require Desktop native confirmation + internal one-time delete ticket bound to (project, session, activeTurnId).
                AgentDeleteSessionRequest req = Payload<AgentDeleteSessionRequest>(call) with
                {
                    ForceDeleteTicket = null,
                    ForceDeleteDigestSha256 = null,
                };
                RequireAuthorizedPath(req.ManifestPath, activeManifest);
                try
                {
                    return await BackendCall<bool>(call.Method, req);
                }
                catch (Apeiform.Backend.BackendException ex) when (string.Equals(ex.Code, "agent-delete-active-remote-blocked", StringComparison.OrdinalIgnoreCase))
                {
                    AgentDeleteRemotePlan plan = await BackendCall<AgentDeleteRemotePlan>(
                        "agents.sessions.delete.plan",
                        new AgentDeleteRemotePlanRequest(req.ManifestPath, req.SessionId));

                    string warn = NativeText(
                        $"该 {plan.ChannelName} 会话的远端回合仍在运行，官方 CLI 无法中断远端任务。\n\n继续删除将仅移除 Apeiform 本地会话记录，远端线程将继续在 T3 Code 桌面端执行（不会取消）。\n\n活跃回合：{plan.ActiveTurnId:D}\n计划摘要：{plan.PlanDigestSha256[..16]}…\n\n确认仅删除本地记录？",
                        $"This {plan.ChannelName} session still has an active remote turn, and the official CLI cannot interrupt it.\n\nDeleting removes only the local Apeiform record; the remote thread will keep running in T3 Code (NOT cancelled).\n\nActive turn: {plan.ActiveTurnId:D}\nDigest: {plan.PlanDigestSha256[..16]}…\n\nDelete local record only?");
                    DialogResult confirm = MessageBox.Show(
                        this,
                        warn,
                        NativeText("仅删除本地会话记录确认", "Delete Local Session Record Only"),
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2);
                    if (confirm != DialogResult.Yes)
                        throw new BridgeException("delete_cancelled", NativeText("已取消删除活跃远端会话。", "Cancelled deleting active remote session."));

                    AgentDeleteRemoteTicket ticket = await BackendCall<AgentDeleteRemoteTicket>(
                        "agents.sessions.delete.issueTicket",
                        new AgentDeleteRemoteIssueTicketRequest(plan.ManifestPath, plan.SessionId, plan.PlanDigestSha256));

                    return await BackendCall<bool>(
                        call.Method,
                        req with
                        {
                            ForceDeleteTicket = ticket.ConfirmationTicket,
                            ForceDeleteDigestSha256 = ticket.PlanDigestSha256,
                        });
                }
            }
            case "agents.sessions.send":
                return await CanvasCommand<AgentSendPromptRequest, AgentSendPromptResult>(call, request => request.ManifestPath);
            case "agents.sessions.cancel":
                return await CanvasCommand<AgentCancelTurnRequest, bool>(call, request => request.ManifestPath);
            case "agents.sessions.events":
                return await CanvasCommand<AgentPollEventsRequest, AgentEventBatch>(call, request => request.ManifestPath);
            case "agents.sessions.permission":
                return await CanvasCommand<AgentPermissionDecisionRequest, bool>(call, request => request.ManifestPath);
            case "agents.canvas.history":
                return await CanvasCommand<AgentCanvasHistoryRequest, AgentCanvasHistoryResult>(call, request => request.ManifestPath);
            case "agents.canvas.undoTurn":
                return await CanvasCommand<AgentCanvasUndoTurnRequest, AgentCanvasUndoTurnResult>(call, request => request.ManifestPath);
            case "agents.canvas.selection":
                return await CanvasCommand<AgentUpdateCanvasSelectionRequest, bool>(call, request => request.ManifestPath);
            case "mcp.status":
                return await BackendCall<McpServerStatusInfo>(call.Method);
            case "mcp.setEnabled":
                return await BackendCall<McpServerStatusInfo>(call.Method, Payload<McpSetEnabledRequest>(call));
            case "mcp.revokeGrant":
                return await BackendCall<McpServerStatusInfo>(call.Method, Payload<McpRevokeGrantRequest>(call));
            case "mcp.revokeAllGrants":
                return await BackendCall<McpServerStatusInfo>(call.Method);
            case "blender.status":
                return await BackendCall<BlenderStatusInfo>(call.Method);
            case "blender.config.save":
                return await BackendCall<BlenderStatusInfo>(call.Method, Payload<BlenderConfigSaveRequest>(call));
            case "blender.launch":
                return await BackendCall<bool>(call.Method);
            case "blender.model.run":
                return await CanvasCommand<BlenderRunModelingRequest, BlenderRunModelingResult>(call, request => request.ManifestPath);
            case "blender.tasks.list":
                return await CanvasCommand<BlenderTaskListRequest, BlenderTaskListResult>(call, request => request.ManifestPath);
            case "blender.scene.inspect":
                return await CanvasCommand<BlenderInspectSceneRequest, BlenderInspectSceneResult>(call, request => request.ManifestPath);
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
    private sealed record UiComponentExecuteRequest(string ChannelId, string Action, bool DryRun = false);
    private sealed record UiCatalogApplyRequest(string ChannelId, string? AccountId = null, bool Revoke = false);
}
