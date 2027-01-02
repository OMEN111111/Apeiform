using System.Text.Json;
using Apeiform.Contracts;

namespace Apeiform.Backend.Agents;

/// <summary>
/// Codex channel via the official `codex app-server --listen stdio://` JSON-RPC protocol.
/// Codex thread ids map to agent_session.external_session_id for resume; every Apeiform turn
/// maps to one `turn/start` + `turn/completed` pair.
/// </summary>
public sealed class CodexAdapter : IAgentAdapter
{
    internal static readonly TimeSpan ModelListTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan ThreadStartTimeout = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan TurnStartAckTimeout = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan InterruptTimeout = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan TurnHardTimeout = TimeSpan.FromMinutes(10);
    internal const string ApprovalAllowOnceKind = "allow_once";
    internal const string ApprovalAllowAlwaysKind = "allow_always";
    internal const string ApprovalRejectOnceKind = "reject_once";

    private readonly AcpClientOptions _options;

    public CodexAdapter(AcpClientOptions? options = null)
    {
        _options = options ?? new AcpClientOptions();
    }

    public string ProviderId => "codex";

    public string DisplayName => "ChatGPT / Codex";

    public AgentProviderKind Kind => AgentProviderKind.CodexAppServer;

    public bool IsImplemented => true;

    public AgentPermissionModeSupport PermissionModeSupport { get; } = new(
        Plan: true,
        Ask: true,
        AutoSafe: true,
        PlanNote: "只读沙箱 + MCP 只读：仅分析与规划，禁止写入画布、文件或执行命令。",
        AskNote: "画布改动与文件/命令均经权限卡逐批确认。",
        AutoSafeNote: "画布内建/改节点、连线、模板实例化自动放行并留痕可撤销；删已有用户节点、改已确认清单、命令与工作区外写入仍走权限卡。");

    /// <summary>
    /// Models verified on this machine (Design_Docs/20_ACP_SPIKE.md, real turn in the v0.6.4 smoke) as rejected by
    /// the logged-in Codex account even though `model/list` advertises them. Not account-specific prose; the
    /// error message always lists the usable alternatives taken live from `model/list`.
    /// </summary>
    internal static readonly string[] KnownIncompatibleModels = ["gpt-6.2-sol"];

    private readonly HashSet<string> _unusableModels = new(KnownIncompatibleModels, StringComparer.OrdinalIgnoreCase);

    public async Task<AgentProviderInfo> DetectAsync(CancellationToken ct = default)
    {
        AgentProviderInfo baseInfo = await AgentCliDetector.DetectCodexAsync(ct).ConfigureAwait(false);
        if (!baseInfo.Installed || string.IsNullOrWhiteSpace(baseInfo.ExecutablePath))
            return baseInfo;

        (string? appServerVersion, _) = await CodexAppServerClient.ProbeStartupConfigAsync(baseInfo.ExecutablePath, ct).ConfigureAwait(false);

        var warnings = new List<string>();
        warnings.Add(appServerVersion is not null
            ? $"已连接本机 Codex 服务（版本 {appServerVersion}）。"
            : $"无法确认本机 Codex 服务版本，将直接尝试连接。");
        if (baseInfo.AuthState != AgentAuthState.LoggedIn)
            warnings.Add("Codex 未登录或登录态未知，发消息前请先运行 codex login。");

        return baseInfo with
        {
            Implemented = true,
            Warnings = [.. warnings],
            PermissionModes = PermissionModeSupport,
            Capabilities = baseInfo.Capabilities with
            {
                SupportsResume = true,
                SupportsCancel = true,
                SupportsMcpInjection = true,
                SupportsThinkingStream = true,
                SupportsImageInput = true,
            },
        };
    }

    public async Task<AgentModelListResult> ListModelsAsync(CancellationToken ct = default)
    {
        AgentProviderInfo detected = await AgentCliDetector.DetectCodexAsync(ct).ConfigureAwait(false);
        if (!detected.Installed || string.IsNullOrWhiteSpace(detected.ExecutablePath))
            return new AgentModelListResult(ProviderId, [], "未检测到 codex CLI，无法获取模型列表。");

        // Models come straight from the app-server protocol (`model/list`), zero quota.
        string tempRoot = Path.Combine(Path.GetTempPath(), "apeiform-codex-models");
        Directory.CreateDirectory(tempRoot);
        var client = new CodexAppServerClient(detected.ExecutablePath, tempRoot);
        try
        {
            await client.StartAsync(ct).ConfigureAwait(false);
            JsonElement result = await client.SendRequestAsync("model/list", new { }, ModelListTimeout, ct).ConfigureAwait(false);
            List<AgentModelInfo> models = ParseModelList(result);
            string? warning = models.Count == 0 ? "Codex 未返回任何模型，请确认已登录（codex login）。" : null;
            return new AgentModelListResult(ProviderId, [.. models], warning);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new AgentModelListResult(ProviderId, [], $"获取 Codex 模型列表失败：{AgentProcessLauncher.RedactSecrets(ex.Message)}");
        }
        finally
        {
            await client.DisposeAsync().ConfigureAwait(false);
            TryCleanupTempDirectory(tempRoot);
        }
    }

    /// <summary>
    /// Builds the picker list from `model/list`. Hidden entries are dropped; models learned to be
    /// unusable with this account are excluded so the panel only offers working models.
    /// </summary>
    internal List<AgentModelInfo> ParseModelList(JsonElement result)
    {
        var models = new List<AgentModelInfo>();
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            return models;

        foreach (JsonElement item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            string? id = TryGetString(item, "id");
            string? model = TryGetString(item, "model") ?? id;
            if (string.IsNullOrWhiteSpace(model))
                continue;
            if (item.TryGetProperty("hidden", out JsonElement hidden) && hidden.ValueKind == JsonValueKind.True)
                continue;
            if (_unusableModels.Contains(model))
                continue;

            string[] efforts = [];
            if (item.TryGetProperty("supportedReasoningEfforts", out JsonElement effArr) && effArr.ValueKind == JsonValueKind.Array)
            {
                var effList = new List<string>();
                foreach (JsonElement el in effArr.EnumerateArray())
                {
                    string? rawEff = el.ValueKind == JsonValueKind.String
                        ? el.GetString()
                        : TryGetString(el, "reasoningEffort") ?? TryGetString(el, "effort") ?? TryGetString(el, "id");
                    string norm = (rawEff ?? string.Empty).Trim().ToLowerInvariant();
                    if (norm is "low" or "medium" or "high" or "xhigh" or "max" && !effList.Contains(norm, StringComparer.Ordinal))
                        effList.Add(norm);
                }
                efforts = [.. effList];
            }
            string? defEff = TryGetString(item, "defaultReasoningEffort");
            if (efforts.Length == 0 && !string.IsNullOrWhiteSpace(defEff))
                efforts = ["low", "medium", "high"];

            models.Add(new AgentModelInfo(
                model,
                TryGetString(item, "displayName") ?? model,
                ProviderLabel: "openai",
                Description: TryGetString(item, "description"),
                IsDefault: item.TryGetProperty("isDefault", out JsonElement isDefault) && isDefault.ValueKind == JsonValueKind.True,
                DefaultReasoningEffort: defEff,
                Verified: true,
                Source: "codex-app-server",
                InputTypes: ["text", "image"],
                ReasoningEfforts: efforts.Length > 0 ? efforts : null));
        }

        return models;
    }

    private static void TryCleanupTempDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && Directory.GetFileSystemEntries(path).Length == 0)
                Directory.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public async Task<IAgentRuntimeSession> OpenSessionAsync(
        string projectRoot,
        string? modelId,
        Func<AgentStreamEvent, Task> onEvent,
        Func<AgentPermissionRequestInfo, CancellationToken, Task<AcpPermissionReply>> onPermission,
        AgentSessionOpenOptions? options = null,
        CancellationToken ct = default)
    {
        AgentProviderInfo detected = await AgentCliDetector.DetectCodexAsync(ct).ConfigureAwait(false);
        if (!detected.Installed || string.IsNullOrWhiteSpace(detected.ExecutablePath))
        {
            throw new BackendException(
                "agent-not-installed",
                "未在本机检测到 codex CLI。请先安装（npm i -g @openai/codex）并执行 codex login。");
        }

        // Cheap O(1) guard against known-incompatible models; the full `model/list` check runs at session
        // creation / model change so turns never pay an extra app-server round trip.
        string? wanted = string.IsNullOrWhiteSpace(modelId) ? null : modelId.Trim();
        if (wanted is not null && _unusableModels.Contains(wanted))
            throw new BackendException("agent-model-unavailable", $"模型 {wanted} 在当前 Codex 登录账号下不可用，请改选模型列表中的可用模型。");

        return await CodexRuntimeSession.OpenAsync(
            detected.ExecutablePath,
            projectRoot,
            modelId,
            options ?? new AgentSessionOpenOptions(),
            onEvent,
            onPermission,
            ct,
            _options).ConfigureAwait(false);
    }

    private static string? TryGetString(JsonElement obj, params string[] path)
    {
        JsonElement current = obj;
        foreach (string property in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(property, out JsonElement next))
                return null;
            current = next;
        }

        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    /// <summary>
    /// Validates a model id against the live `model/list`. Raises <c>agent-model-unavailable</c> with the
    /// usable alternatives when the account cannot use it, before any turn is sent.
    /// </summary>
    public async Task ValidateModelAsync(string? modelId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return;
        string wanted = modelId.Trim();
        // Single `model/list` round trip serves both the known-incompatible check and the membership check.
        AgentModelListResult list = await ListModelsAsync(ct).ConfigureAwait(false);
        if (_unusableModels.Contains(wanted))
            throw new BackendException("agent-model-unavailable", FormatUnavailable(wanted, list));

        if (list.Models.Length == 0)
        {
            // Could not enumerate (offline / not logged in); do not block on an unverified list.
            return;
        }

        if (!list.Models.Any(m => string.Equals(m.ModelId, wanted, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BackendException(
                "agent-model-unavailable",
                FormatUnavailable(wanted, list));
        }
    }

    private static string FormatUnavailable(string model, AgentModelListResult list)
    {
        string alternatives = list.Models.Length > 0
            ? string.Join("、", list.Models.Select(m => m.ModelId))
            : "（未能读取模型列表）";
        return $"模型 {model} 在当前 Codex 登录账号下不可用。可选模型：{alternatives}";
    }

    /// <summary>Runtime session bound to one app-server process and one Codex thread.</summary>
    private sealed class CodexRuntimeSession : IAgentRuntimeSession
    {
        private const int MaxPayloadChars = 8000;
        private readonly CodexAppServerClient _client;
        private readonly string _projectRoot;
        private readonly string _permissionMode;
        private readonly bool _hasApeiformMcp;
        private readonly string? _reasoningEffort;
        private readonly bool _allowImageInput;
        private readonly string[] _attachedImagePaths;
        private readonly Func<AgentStreamEvent, Task> _onEvent;
        private readonly Func<AgentPermissionRequestInfo, CancellationToken, Task<AcpPermissionReply>> _onPermission;
        private readonly AcpClientOptions _options;
        private readonly SemaphoreSlim _inboundGate = new(1, 1);
        private readonly object _sync = new();
        private TaskCompletionSource<string>? _turnWaiter;
        private readonly Dictionary<string, string> _earlyCompletions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> _earlyErrors = new(StringComparer.Ordinal);
        private Guid _activeSessionId;
        private Guid _activeTurnId;
        private string? _activeTurnExternalId;
        private long _eventSeq;
        private volatile bool _closing;

        private CodexRuntimeSession(
            CodexAppServerClient client,
            string threadId,
            string projectRoot,
            string permissionMode,
            bool hasApeiformMcp,
            string? reasoningEffort,
            bool allowImageInput,
            string[] attachedImagePaths,
            Func<AgentStreamEvent, Task> onEvent,
            Func<AgentPermissionRequestInfo, CancellationToken, Task<AcpPermissionReply>> onPermission,
            AcpClientOptions options)
        {
            _client = client;
            ExternalSessionId = threadId;
            _projectRoot = projectRoot;
            _permissionMode = permissionMode;
            _hasApeiformMcp = hasApeiformMcp;
            _reasoningEffort = string.IsNullOrWhiteSpace(reasoningEffort) ? null : reasoningEffort.Trim().ToLowerInvariant();
            _allowImageInput = allowImageInput;
            _attachedImagePaths = attachedImagePaths;
            _onEvent = onEvent;
            _onPermission = onPermission;
            _options = options;
            _client.OnMessage = HandleInboundAsync;
        }

        public string? ExternalSessionId { get; }

        public bool IsRunning => _client.IsRunning;

        /// <summary>Model the thread was opened with; a different requested model requires a fresh thread.</summary>
        public string? ModelId { get; private set; }

        public static async Task<CodexRuntimeSession> OpenAsync(
            string executablePath,
            string projectRoot,
            string? modelId,
            AgentSessionOpenOptions options,
            Func<AgentStreamEvent, Task> onEvent,
            Func<AgentPermissionRequestInfo, CancellationToken, Task<AcpPermissionReply>> onPermission,
            CancellationToken ct,
            AcpClientOptions clientOptions)
        {
            string permissionMode = AgentPermissionModes.Normalize(options.PermissionMode);
            CodexPermissionGate.SandboxMapping mapping = CodexPermissionGate.MapMode(permissionMode);
            string model = (modelId ?? string.Empty).Trim();

            var client = new CodexAppServerClient(executablePath, projectRoot, mcpBinding: options.McpServer);
            bool hasMcp = options.McpServer is not null;
            string? devInstructions = hasMcp ? BuildMcpDeveloperInstructions(permissionMode) : null;
            try
            {
                await client.StartAsync(ct).ConfigureAwait(false);
                string threadId = string.IsNullOrWhiteSpace(options.ExternalSessionId)
                    ? await StartThreadAsync(client, projectRoot, mapping, model, devInstructions, ct).ConfigureAwait(false)
                    : await ResumeThreadAsync(client, options.ExternalSessionId.Trim(), projectRoot, mapping, model, devInstructions, ct).ConfigureAwait(false);
                bool allowImage = options.InputTypes is null || options.InputTypes.Contains("image", StringComparer.OrdinalIgnoreCase);
                return new CodexRuntimeSession(
                    client, threadId, projectRoot, permissionMode, hasMcp,
                    options.ReasoningEffort, allowImage, options.AttachedImagePaths ?? [],
                    onEvent, onPermission, clientOptions) { ModelId = model };
            }
            catch
            {
                await client.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private static string BuildMcpDeveloperInstructions(string permissionMode) =>
            $"You are connected to the local Apeiform MCP server (`apeiform`) bound strictly to the user's current Apeiform project and canvas. " +
            $"Always use `apeiform_*` MCP tools (e.g., `apeiform_get_canvas_overview`, `apeiform_list_nodes`, `apeiform_get_node_detail`, `apeiform_create_nodes`, `apeiform_update_node`, `apeiform_delete_nodes`, `apeiform_connect_edges`, `apeiform_disconnect_edges`, `apeiform_list_tasks`, `apeiform_blender_status`, `apeiform_blender_model_item`, `apeiform_blender_assemble_models`, `apeiform_blender_apply_materials`, `apeiform_blender_inspect_blend`, `apeiform_blender_list_tasks`) to inspect or build the canvas and work with Blender assets in the current project rather than editing project JSON/SQLite files on disk. " +
            $"Current permission mode is `{permissionMode}`. In `plan` mode, only read and propose a plan without calling mutating tools. Destructive actions and script execution still require the user to approve the permission card in Apeiform desktop UI.";

        private static async Task<string> StartThreadAsync(
            CodexAppServerClient client,
            string projectRoot,
            CodexPermissionGate.SandboxMapping mapping,
            string model,
            string? developerInstructions,
            CancellationToken ct)
        {
            JsonElement result = await client.SendRequestAsync(
                "thread/start",
                new
                {
                    cwd = projectRoot,
                    model = model.Length > 0 ? model : null,
                    approvalPolicy = mapping.ApprovalPolicy,
                    approvalsReviewer = mapping.Reviewer,
                    sandbox = mapping.SandboxMode,
                    developerInstructions,
                },
                ThreadStartTimeout,
                ct).ConfigureAwait(false);
            string? threadId = TryGetString(result, "thread", "id");
            return threadId ?? throw new BackendException("agent-session-failed", "Codex thread/start 未返回 thread.id。");
        }

        private static async Task<string> ResumeThreadAsync(
            CodexAppServerClient client,
            string threadId,
            string projectRoot,
            CodexPermissionGate.SandboxMapping mapping,
            string model,
            string? developerInstructions,
            CancellationToken ct)
        {
            try
            {
                await client.SendRequestAsync(
                    "thread/resume",
                    new
                    {
                        threadId,
                        cwd = projectRoot,
                        model = model.Length > 0 ? model : null,
                        approvalPolicy = mapping.ApprovalPolicy,
                        approvalsReviewer = mapping.Reviewer,
                        sandbox = mapping.SandboxMode,
                        developerInstructions,
                        excludeTurns = true,
                    },
                    ThreadStartTimeout,
                    ct).ConfigureAwait(false);
                return threadId;
            }
            catch (BackendException ex) when (ex.Code.StartsWith("codex-rpc-", StringComparison.Ordinal))
            {
                // Stale / deleted rollout: fall back to a fresh thread instead of failing the whole turn.
                return await StartThreadAsync(client, projectRoot, mapping, model, developerInstructions, ct).ConfigureAwait(false);
            }
        }

        public async Task<string> SendPromptAsync(Guid sessionId, Guid turnId, string prompt, CancellationToken ct = default)
        {
            if (!IsRunning)
                throw new BackendException("agent-process-exited", "Codex 本机服务进程已退出，请重新发送。", retryable: true);

            var waiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_sync)
            {
                _activeSessionId = sessionId;
                _activeTurnId = turnId;
                _activeTurnExternalId = null;
                _turnWaiter = waiter;
                _earlyCompletions.Clear();
                _earlyErrors.Clear();
            }

            try
            {
                var inputItems = new List<object>
                {
                    new { type = "text", text = prompt, text_elements = Array.Empty<object>() },
                };
                if (_allowImageInput && _attachedImagePaths.Length > 0)
                {
                    foreach (string imgPath in _attachedImagePaths.Take(4))
                    {
                        if (File.Exists(imgPath))
                            inputItems.Add(new { type = "localImage", path = imgPath });
                    }
                }
                object turnParams = string.IsNullOrWhiteSpace(_reasoningEffort)
                    ? new { threadId = ExternalSessionId, input = inputItems.ToArray() }
                    : new { threadId = ExternalSessionId, input = inputItems.ToArray(), effort = _reasoningEffort };
                JsonElement startResult = await _client.SendRequestAsync(
                    "turn/start",
                    turnParams,
                    TurnStartAckTimeout,
                    ct).ConfigureAwait(false);

                string? externalTurnId = TryGetString(startResult, "turn", "id");
                bool alreadyCompleted;
                string earlyStopReason = string.Empty;
                string? earlyError = null;
                lock (_sync)
                {
                    _activeTurnExternalId = externalTurnId;
                    alreadyCompleted = externalTurnId is not null && _earlyCompletions.ContainsKey(externalTurnId);
                    if (alreadyCompleted)
                    {
                        earlyStopReason = _earlyCompletions[externalTurnId!];
                        _earlyCompletions.Remove(externalTurnId!);
                        earlyError = _earlyErrors.TryGetValue(externalTurnId!, out string? parked) ? parked : null;
                        _earlyErrors.Remove(externalTurnId!);
                    }
                }

                // turn/completed can arrive before the turn/start response; release the waiter now if so.
                if (alreadyCompleted)
                {
                    (Guid sid, Guid tid) = Context();
                    string? failureMessage = earlyStopReason == "error"
                        ? AgentProcessLauncher.RedactSecrets(earlyError ?? "Codex 回合失败。")
                        : null;
                    await EmitAsync(new AgentStreamEvent(
                        NextSeq(), sid, tid, AgentEventKind.Completed, DateTimeOffset.UtcNow,
                        StopReason: earlyStopReason,
                        ErrorCode: earlyStopReason == "error" ? "codex-turn-error" : null,
                        ErrorMessage: failureMessage)).ConfigureAwait(false);
                    if (earlyStopReason == "error")
                        waiter.TrySetException(new BackendException("codex-turn-error", failureMessage ?? "Codex 回合失败。"));
                    else
                        waiter.TrySetResult(earlyStopReason);
                }

                // Hard turn timeout (10 min by default; AcpClientOptions.PromptTimeout can override for tests).
                TimeSpan hardTimeout = _options.PromptTimeout ?? TurnHardTimeout;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(hardTimeout);
                try
                {
                    return await waiter.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await InterruptTurnAsync(CancellationToken.None).ConfigureAwait(false);
                    if (ct.IsCancellationRequested)
                        throw;
                    throw new BackendException("agent-prompt-timeout", $"Codex 回合超时（{hardTimeout.TotalMinutes:0.#} 分钟），已发送中断。", retryable: true);
                }
            }
            finally
            {
                lock (_sync)
                    _turnWaiter = null;
            }
        }

        public async Task CancelTurnAsync(CancellationToken ct = default)
        {
            if (!IsRunning)
                return;
            await InterruptTurnAsync(ct).ConfigureAwait(false);
        }

        private async Task InterruptTurnAsync(CancellationToken ct)
        {
            string? externalTurnId;
            lock (_sync)
                externalTurnId = _activeTurnExternalId;
            if (string.IsNullOrWhiteSpace(externalTurnId)
                || string.IsNullOrWhiteSpace(ExternalSessionId))
                return;
            try
            {
                await _client.SendRequestAsync("turn/interrupt", new { threadId = ExternalSessionId, turnId = externalTurnId }, InterruptTimeout, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is BackendException or OperationCanceledException)
            {
                // Best effort: the turn waiter is released by the manager's cancellation token regardless.
            }
        }

        public async Task CloseAsync(CancellationToken ct = default)
        {
            _closing = true;
            await _client.DisposeAsync().ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => _client.DisposeAsync();

        private async Task EmitAsync(AgentStreamEvent evt)
        {
            try { await _onEvent(evt).ConfigureAwait(false); }
            catch (Exception) { }
        }

        /// <summary>Emits while holding the ordering gate, so approval events never interleave with deltas.</summary>
        private async Task EmitOrderedAsync(AgentStreamEvent evt)
        {
            await _inboundGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await EmitAsync(evt).ConfigureAwait(false);
            }
            finally
            {
                _inboundGate.Release();
            }
        }

        private (Guid SessionId, Guid TurnId) Context()
        {
            lock (_sync) return (_activeSessionId, _activeTurnId);
        }

        private async Task HandleInboundAsync(CodexAppServerClient.InboundMessage message)
        {
            if (_closing)
                return;

            // Approval requests block on the user for minutes; they run outside the ordering gate so
            // later deltas keep streaming. The gate is re-acquired only to emit each outcome.
            if (message.Method is "item/commandExecution/requestApproval" or "item/fileChange/requestApproval")
            {
                await HandleApprovalRequestAsync(message).ConfigureAwait(false);
                return;
            }

            if (message.Method == "mcpServer/elicitation/request")
            {
                await HandleMcpElicitationRequestAsync(message).ConfigureAwait(false);
                return;
            }

            await _inboundGate.WaitAsync().ConfigureAwait(false);
            try
            {
                switch (message.Method)
                {
                    case "item/agentMessage/delta":
                    {
                        string? delta = TryGetString(message.Params, "delta");
                        if (!string.IsNullOrEmpty(delta))
                            await EmitAsync(Text(AgentEventKind.TextDelta, delta)).ConfigureAwait(false);
                        break;
                    }
                    case "item/reasoning/summaryTextDelta":
                    case "item/reasoning/textDelta":
                    {
                        string? delta = TryGetString(message.Params, "delta");
                        if (!string.IsNullOrEmpty(delta))
                            await EmitAsync(Text(AgentEventKind.ThinkingDelta, delta)).ConfigureAwait(false);
                        break;
                    }
                    case "turn/plan/updated":
                    {
                        if (message.Params.TryGetProperty("plan", out JsonElement plan) && plan.ValueKind == JsonValueKind.Array)
                        {
                            var entries = new List<AgentPlanEntry>();
                            foreach (JsonElement step in plan.EnumerateArray())
                            {
                                string? content = TryGetString(step, "step");
                                if (string.IsNullOrWhiteSpace(content))
                                    continue;
                                entries.Add(new AgentPlanEntry(AgentProcessLauncher.RedactSecrets(content), TryGetString(step, "status")));
                            }

                            if (entries.Count > 0)
                            {
                                (Guid sid, Guid tid) = Context();
                                await EmitAsync(new AgentStreamEvent(NextSeq(), sid, tid, AgentEventKind.Plan, DateTimeOffset.UtcNow, Plan: [.. entries])).ConfigureAwait(false);
                            }
                        }

                        break;
                    }
                    case "item/started":
                    case "item/completed":
                        await HandleItemLifecycleAsync(message).ConfigureAwait(false);
                        break;
                    case "turn/completed":
                        await HandleTurnCompletedAsync(message).ConfigureAwait(false);
                        break;
                    case "apeiform/process-exited":
                    {
                        string tail = AgentProcessLauncher.RedactSecrets(_client.FormatStderrTail());
                        (Guid sid, Guid tid) = Context();
                        await EmitAsync(new AgentStreamEvent(
                            NextSeq(), sid, tid, AgentEventKind.Error, DateTimeOffset.UtcNow,
                            ErrorCode: "agent-process-exited",
                            ErrorMessage: tail.Length > 0 ? tail : "Codex 本机服务进程已退出。")).ConfigureAwait(false);
                        ReleaseWaiterAsFailure("agent-process-exited", tail.Length > 0 ? $"Codex 本机服务进程已退出：{tail}" : "Codex 本机服务进程已退出。");
                        break;
                    }
                    case "error":
                    {
                        bool willRetry = message.Params.TryGetProperty("willRetry", out JsonElement willRetryEl) && willRetryEl.ValueKind == JsonValueKind.True;
                        if (!willRetry)
                        {
                            string detail = AgentProcessLauncher.RedactSecrets(TryGetString(message.Params, "error", "message") ?? "Codex 返回错误。");
                            (Guid sid, Guid tid) = Context();
                            await EmitAsync(new AgentStreamEvent(
                                NextSeq(), sid, tid, AgentEventKind.Error, DateTimeOffset.UtcNow,
                                ErrorCode: "codex-turn-error",
                                ErrorMessage: detail)).ConfigureAwait(false);
                            ReleaseWaiterAsFailure("codex-turn-error", detail);
                        }

                        break;
                    }

                    default:
                        if (message.IsRequest)
                        {
                            // Unsupported interactive server requests are declined, never auto-answered.
                            await DeclineAsync(message, "Apeiform 不支持该 Codex 交互请求，已拒绝。").ConfigureAwait(false);
                        }

                        break;
                }
            }
            finally
            {
                _inboundGate.Release();
            }
        }

        private async Task HandleTurnCompletedAsync(CodexAppServerClient.InboundMessage message)
        {
            string? turnId = TryGetString(message.Params, "turn", "id");
            string stopReason = NormalizeStopReason(message.Params);
            string? errorDetail = TryGetString(message.Params, "turn", "error", "message");

            TaskCompletionSource<string>? waiter;
            string earlyStopReason;
            string? earlyError;
            lock (_sync)
            {
                if (turnId is not null && _activeTurnExternalId is null)
                {
                    // Completed before turn/start ack: park the outcome; SendPromptAsync releases it after the ack.
                    _earlyCompletions[turnId] = stopReason;
                    _earlyErrors[turnId] = errorDetail;
                    return;
                }
                if (turnId is not null && _activeTurnExternalId is not null && turnId != _activeTurnExternalId)
                    return; // belongs to a previous turn; ignore
                waiter = _turnWaiter;
                earlyStopReason = stopReason;
                earlyError = errorDetail;
            }

            (Guid sid, Guid tid) = Context();
            string? failureMessage = earlyStopReason == "error"
                ? AgentProcessLauncher.RedactSecrets(earlyError ?? "Codex 回合失败。")
                : null;
            await EmitAsync(new AgentStreamEvent(
                NextSeq(), sid, tid, AgentEventKind.Completed, DateTimeOffset.UtcNow,
                StopReason: earlyStopReason,
                ErrorCode: earlyStopReason == "error" ? "codex-turn-error" : null,
                ErrorMessage: failureMessage)).ConfigureAwait(false);

            if (earlyStopReason == "error")
                waiter?.TrySetException(new BackendException("codex-turn-error", failureMessage ?? "Codex 回合失败。"));
            else
                waiter?.TrySetResult(earlyStopReason);
        }

        private async Task HandleItemLifecycleAsync(CodexAppServerClient.InboundMessage message)
        {
            if (!message.Params.TryGetProperty("item", out JsonElement item) || item.ValueKind != JsonValueKind.Object)
                return;

            string? itemId = TryGetString(item, "id");
            string? type = TryGetString(item, "type");
            if (string.IsNullOrWhiteSpace(itemId) || type is null)
                return;

            bool completed = message.Method == "item/completed";
            switch (type)
            {
                case "commandExecution":
                {
                    string command = AgentProcessLauncher.RedactSecrets(TryGetString(item, "command") ?? "command");
                    string? output = TryGetString(item, "aggregatedOutput");
                    string status = !completed ? "running"
                        : item.TryGetProperty("exitCode", out JsonElement exitCode) && exitCode.ValueKind == JsonValueKind.Number && exitCode.TryGetInt32(out int code) && code == 0 ? "completed" : "failed";
                    await EmitAsync(Tool(itemId, "shell", "exec", command, status,
                        JsonSerializer.Serialize(new { command, cwd = TryGetString(item, "cwd") }),
                        output is null ? null : Truncate(output))).ConfigureAwait(false);
                    break;
                }

                case "fileChange":
                {
                    List<string> paths = item.TryGetProperty("changes", out JsonElement changes) && changes.ValueKind == JsonValueKind.Array
                        ? [.. changes.EnumerateArray().Select(c => TryGetString(c, "path") ?? string.Empty).Where(p => p.Length > 0)]
                        : [];
                    string title = paths.Count == 0 ? "file change" : string.Join(", ", paths);
                    await EmitAsync(Tool(itemId, "apply_patch", "edit", title, completed ? "completed" : "running",
                        JsonSerializer.Serialize(new { paths }),
                        completed ? JsonSerializer.Serialize(new { status = TryGetString(item, "status"), paths }) : null)).ConfigureAwait(false);
                    break;
                }

                case "mcpToolCall":
                {
                    string server = TryGetString(item, "server") ?? "mcp";
                    string tool = TryGetString(item, "tool") ?? "tool";
                    bool hasErr = item.TryGetProperty("error", out JsonElement e) && e.ValueKind == JsonValueKind.Object;
                    // For mutating `apeiform` MCP calls, McpToolExecutor already emits rich cards with CanvasChange.
                    // Keep L0 read calls and transport errors visible here so every MCP call shows in the panel.
                    if (_hasApeiformMcp && string.Equals(server, "apeiform", StringComparison.OrdinalIgnoreCase) && !hasErr)
                    {
                        Mcp.McpToolDefinition? def = Mcp.McpToolCatalog.Find(tool);
                        if (def is not null && def.DefaultRiskLevel != "L0")
                            break;
                    }
                    string? resultJson = item.TryGetProperty("result", out JsonElement r) && r.ValueKind == JsonValueKind.Object
                        ? Truncate(AgentProcessLauncher.RedactSecrets(r.GetRawText()))
                        : null;
                    string status = completed ? (hasErr ? "failed" : "completed") : "running";
                    await EmitAsync(Tool(itemId, $"{server}/{tool}", "mcp", tool, status,
                        item.TryGetProperty("arguments", out JsonElement a) ? Truncate(AgentProcessLauncher.RedactSecrets(a.GetRawText())) : null,
                        resultJson)).ConfigureAwait(false);
                    break;
                }
            }
        }

        /// <summary>
        /// Maps a Codex approval request to the Apeiform permission card. Every command execution and every
        /// file change reaches the gate; the request payload is hash-bound so the card can only approve
        /// exactly what was reviewed. Plan mode never reaches the card: the gate hard-denies first.
        /// Session-wide grants are only offered for verified in-workspace file changes (L1), never for
        /// commands (L3) or out-of-workspace writes.
        /// </summary>
        private async Task HandleApprovalRequestAsync(CodexAppServerClient.InboundMessage message)
        {
            if (!message.IsRequest || message.RequestId is null)
                return;

            JsonElement p = message.Params;
            bool isCommand = message.Method == "item/commandExecution/requestApproval";
            string rawCommand = TryGetString(p, "command") ?? string.Empty;
            string cwd = TryGetString(p, "cwd") ?? string.Empty;
            string rawGrantRoot = TryGetString(p, "grantRoot") ?? string.Empty;
            string reason = AgentProcessLauncher.RedactSecrets(TryGetString(p, "reason") ?? string.Empty);

            // Adjudicate on the raw value; redaction is for display only and must never alter path semantics.
            CodexGateVerdict verdict = CodexPermissionGate.Evaluate(_permissionMode, message.Method, rawGrantRoot, cwd, _projectRoot);
            bool targetInsideWorkspace = !isCommand && CodexPermissionGate.IsVerifiedWorkspaceTarget(rawGrantRoot, _projectRoot);
            string command = AgentProcessLauncher.RedactSecrets(rawCommand);
            string grantRoot = AgentProcessLauncher.RedactSecrets(rawGrantRoot);
            cwd = AgentProcessLauncher.RedactSecrets(cwd);
            (Guid sid, Guid tid) = Context();
            string toolName = isCommand ? "shell" : "apply_patch";
            string kind = isCommand ? "exec" : "edit";
            string title = isCommand ? (command.Length > 0 ? command : "command execution") : (grantRoot.Length > 0 ? grantRoot : (cwd.Length > 0 ? cwd : "file change"));

            string argumentsJson = BuildApprovalArgumentsJson(message.Method, command, cwd, grantRoot, reason, p);
            string argumentsSha256 = CodexPermissionGate.ComputeArgumentsSha256(p);

            if (verdict.HardDeny)
            {
                await EmitOrderedAsync(Tool(Guid.NewGuid().ToString("N"), toolName, kind, title, "denied", argumentsJson, JsonSerializer.Serialize(new { denied = true, reason = verdict.Reason }))).ConfigureAwait(false);
                await EmitOrderedAsync(new AgentStreamEvent(
                    NextSeq(), sid, tid, AgentEventKind.Status, DateTimeOffset.UtcNow,
                    DeltaText: "permission_denied_by_policy",
                    Permission: new AgentPermissionRequestInfo(Guid.NewGuid().ToString("N"), sid, toolName, title, argumentsJson, argumentsSha256),
                    ErrorMessage: verdict.Reason)).ConfigureAwait(false);
                await RespondDecisionAsync(message.RequestId.Value, AgentPermissionDecision.Deny).ConfigureAwait(false);
                return;
            }

            if (verdict.AutoAllow)
            {
                await EmitOrderedAsync(Tool(Guid.NewGuid().ToString("N"), toolName, kind, title, "completed", argumentsJson, JsonSerializer.Serialize(new { autoAllowed = true, reason = verdict.Reason }))).ConfigureAwait(false);
                await EmitOrderedAsync(new AgentStreamEvent(
                    NextSeq(), sid, tid, AgentEventKind.Status, DateTimeOffset.UtcNow,
                    DeltaText: "permission_auto_allowed",
                    Permission: new AgentPermissionRequestInfo(Guid.NewGuid().ToString("N"), sid, toolName, title, argumentsJson, argumentsSha256),
                    StopReason: "auto-safe")).ConfigureAwait(false);
                await RespondDecisionAsync(message.RequestId.Value, AgentPermissionDecision.AllowOnce).ConfigureAwait(false);
                return;
            }

            // Requires the user's explicit decision via the panel card.
            string requestId = Guid.NewGuid().ToString("N");
            var options = new List<AgentPermissionOption>
            {
                new("allow_once", "允许一次", ApprovalAllowOnceKind),
                new("reject_once", "拒绝", ApprovalRejectOnceKind),
            };
            if (CodexSessionGrantPolicy.MayOfferSessionGrant(_permissionMode, message.Method, targetInsideWorkspace))
                options.Insert(1, new AgentPermissionOption("allow_always", "本会话允许同类", ApprovalAllowAlwaysKind));

            var info = new AgentPermissionRequestInfo(
                requestId,
                sid,
                toolName,
                title,
                argumentsJson,
                argumentsSha256,
                [.. options],
                DateTimeOffset.UtcNow + _options.EffectivePermissionTimeout);

            await EmitOrderedAsync(new AgentStreamEvent(
                NextSeq(), sid, tid, AgentEventKind.PermissionRequest, DateTimeOffset.UtcNow, Permission: info)).ConfigureAwait(false);

            AcpPermissionReply reply = new(AgentPermissionDecision.Deny);
            bool timedOut = false;
            using var permCts = new CancellationTokenSource(_options.EffectivePermissionTimeout);
            try
            {
                reply = await _onPermission(info, permCts.Token).ConfigureAwait(false) ?? new(AgentPermissionDecision.Deny);
                timedOut = permCts.IsCancellationRequested;
            }
            catch (Exception)
            {
                reply = new(AgentPermissionDecision.Deny);
                timedOut = permCts.IsCancellationRequested;
            }

            // Default-deny: anything but an explicit, hash-matching allow is a decline.
            bool allow = Enum.IsDefined(reply.Decision) &&
                         reply.Decision is AgentPermissionDecision.AllowOnce or AgentPermissionDecision.AllowForSession &&
                         string.Equals(reply.ArgumentsSha256, argumentsSha256, StringComparison.OrdinalIgnoreCase);
            AgentPermissionDecision effective = allow ? reply.Decision : AgentPermissionDecision.Deny;

            // Never honor a session-wide grant for commands (L3) or out-of-workspace writes, even if one slips through.
            if (effective == AgentPermissionDecision.AllowForSession && !CodexSessionGrantPolicy.MayOfferSessionGrant(_permissionMode, message.Method, targetInsideWorkspace))
                effective = AgentPermissionDecision.AllowOnce;

            if (effective == AgentPermissionDecision.Deny)
            {
                await EmitOrderedAsync(new AgentStreamEvent(
                    NextSeq(), sid, tid, AgentEventKind.Status, DateTimeOffset.UtcNow,
                    DeltaText: timedOut ? "permission_timeout" : "permission_denied",
                    Permission: info,
                    StopReason: timedOut ? "timeout" : "denied")).ConfigureAwait(false);
                await RespondDecisionAsync(message.RequestId.Value, AgentPermissionDecision.Deny).ConfigureAwait(false);
                return;
            }

            bool forSession = effective == AgentPermissionDecision.AllowForSession;
            await EmitOrderedAsync(new AgentStreamEvent(
                NextSeq(), sid, tid, AgentEventKind.Status, DateTimeOffset.UtcNow,
                DeltaText: "permission_allowed",
                Permission: info,
                StopReason: forSession ? "allow_for_session" : "allow_once")).ConfigureAwait(false);
            await RespondDecisionAsync(message.RequestId.Value, forSession ? AgentPermissionDecision.AllowForSession : AgentPermissionDecision.AllowOnce).ConfigureAwait(false);
        }

        private async Task RespondDecisionAsync(JsonElement requestId, AgentPermissionDecision decision)
        {
            object result = decision switch
            {
                AgentPermissionDecision.AllowOnce => new { decision = "accept" },
                AgentPermissionDecision.AllowForSession => new { decision = "acceptForSession" },
                _ => new { decision = "decline" },
            };
            try
            {
                await _client.RespondAsync(requestId, result, null, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception) { }
        }

        private async Task HandleMcpElicitationRequestAsync(CodexAppServerClient.InboundMessage message)
        {
            if (!message.IsRequest || message.RequestId is null)
                return;

            string serverName = TryGetString(message.Params, "serverName") ?? string.Empty;
            string mode = TryGetString(message.Params, "mode") ?? string.Empty;

            // Only accept non-URL form elicitations originating from Apeiform's own bound local stdio MCP server,
            // because every tool call is adjudicated authoritatively inside Apeiform.Backend (Plan/Ask/Auto-Safe).
            // Third-party MCP servers and URL elicitations are always declined.
            if (_hasApeiformMcp &&
                string.Equals(serverName, "apeiform", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(mode, "url", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    await _client.RespondAsync(
                        message.RequestId.Value,
                        new { action = "accept", content = new Dictionary<string, object?>() },
                        null,
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception) { }
                return;
            }

            try
            {
                await _client.RespondAsync(
                    message.RequestId.Value,
                    new { action = "decline" },
                    null,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception) { }
        }

        private async Task DeclineAsync(CodexAppServerClient.InboundMessage message, string reason)
        {
            if (message.RequestId is null)
                return;
            try
            {
                await _client.RespondAsync(message.RequestId.Value, null, new { code = -32601, message = reason }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception) { }
        }

        private static string BuildApprovalArgumentsJson(
            string method,
            string? command,
            string? cwd,
            string? grantRoot,
            string reason,
            JsonElement rawParams)
        {
            var payload = new Dictionary<string, object?>
            {
                ["method"] = method,
                ["command"] = command,
                ["cwd"] = cwd,
                ["grantRoot"] = grantRoot,
                ["reason"] = string.IsNullOrWhiteSpace(reason) ? null : reason,
            };
            if (rawParams.ValueKind == JsonValueKind.Object &&
                rawParams.TryGetProperty("commandActions", out JsonElement actions) &&
                actions.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (JsonElement action in actions.EnumerateArray())
                {
                    string? name = TryGetString(action, "type") ?? TryGetString(action, "name");
                    if (!string.IsNullOrWhiteSpace(name))
                        names.Add(AgentProcessLauncher.RedactSecrets(name));
                }

                if (names.Count > 0)
                    payload["commandActions"] = names;
            }

            return AgentProcessLauncher.RedactSecrets(JsonSerializer.Serialize(payload));
        }

        private AgentStreamEvent Text(AgentEventKind kind, string delta) =>
            new(NextSeq(), Context().SessionId, Context().TurnId, kind, DateTimeOffset.UtcNow, DeltaText: delta);

        private AgentStreamEvent Tool(string callId, string toolName, string kind, string title, string status, string? argsJson, string? resultJson)
        {
            (Guid sid, Guid tid) = Context();
            return new AgentStreamEvent(
                NextSeq(), sid, tid,
                status is "completed" or "failed" ? AgentEventKind.ToolCallResult : AgentEventKind.ToolCallStart,
                DateTimeOffset.UtcNow,
                ToolCall: new AgentToolCallInfo(callId, toolName, kind, title, status, argsJson, resultJson));
        }

        private long NextSeq() => Interlocked.Increment(ref _eventSeq);

        private void ReleaseWaiterAsFailure(string code, string message)
        {
            TaskCompletionSource<string>? waiter;
            lock (_sync)
            {
                waiter = _turnWaiter;
                _turnWaiter = null;
            }

            waiter?.TrySetException(new BackendException(code, message));
        }

        private static string NormalizeStopReason(JsonElement turnCompletedParams) =>
            TryGetString(turnCompletedParams, "turn", "status") switch
            {
                "interrupted" => "cancelled",
                "failed" => "error",
                _ => "end_turn",
            };

        private static string Truncate(string value)
        {
            string cleaned = AgentProcessLauncher.RedactSecrets(value);
            return cleaned.Length <= MaxPayloadChars ? cleaned : cleaned[..MaxPayloadChars] + "…";
        }
    }
}
