using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Apeiform.Backend.Mcp;
using Apeiform.Contracts;
using Apeiform.Storage;

namespace Apeiform.Backend.Agents;

public sealed class AgentSessionManager : IAsyncDisposable
{
    private const int EventBufferLimit = 512;
    private const int MaxAttachedContextUtf8Bytes = 16 * 1024;
    private const int MaxAttachedContextItems = 12;
    private const int MaxAttachedNodeIdChars = 128;
    private const int MaxAttachedKindChars = 40;
    private const int MaxAttachedTitleChars = 80;
    private const int MaxAttachedSummaryChars = 300;
    private const int ProjectBusyMaxRetries = 3;
    private const int MaxPendingTickets = 64;
    private static readonly TimeSpan ProjectBusyRetryDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan ConfirmationTicketTtl = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions ContextJsonOptions = new(JsonSerializerDefaults.Web);

    private sealed record IssuedCatalogTicket(
        string ChannelId,
        string? AccountId,
        bool Revoke,
        string PlanDigestSha256,
        DateTimeOffset ExpiresAt);

    private sealed record IssuedForceDeleteTicket(
        string ManifestPath,
        Guid SessionId,
        string ChannelId,
        Guid ActiveTurnId,
        string PlanDigestSha256,
        DateTimeOffset ExpiresAt);

    private readonly Dictionary<string, IAgentAdapter> _adapters;
    private readonly AgentChannelRegistryStore? _registry;
    private readonly McpAuthManager? _mcpAuth;
    private readonly string? _dataDirectory;
    private readonly ConcurrentDictionary<SessionKey, ActiveSessionState> _sessions = new();
    private readonly ConcurrentDictionary<SessionKey, byte> _verifiedSessions = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _projectGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IssuedCatalogTicket> _pendingCatalogTickets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IssuedForceDeleteTicket> _pendingForceDeleteTickets = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _disposeLock = new();
    private volatile bool _disposed;

    internal int PendingCatalogTicketCount => _pendingCatalogTickets.Count;
    internal int PendingForceDeleteTicketCount => _pendingForceDeleteTickets.Count;
    internal AgentChannelRegistryStore? Registry => _registry;

    public AgentSessionManager(IEnumerable<IAgentAdapter>? adapters = null, string? dataDirectory = null, McpAuthManager? mcpAuth = null)
    {
        IEnumerable<IAgentAdapter> source = adapters ??
        [
            new T3CodeAdapter(),
            new AntigravityAdapter(),
            new DshAdapter(),
            new CodexAdapter(),
            new OpenCodeAdapter(),
            new ClaudeCodeAdapter(),
        ];
        _adapters = source.ToDictionary(a => a.ProviderId, StringComparer.OrdinalIgnoreCase);
        _dataDirectory = string.IsNullOrWhiteSpace(dataDirectory) ? null : Path.GetFullPath(dataDirectory);
        _mcpAuth = mcpAuth;
        if (!string.IsNullOrWhiteSpace(_dataDirectory))
        {
            _registry = new AgentChannelRegistryStore(_dataDirectory);
            _mcpAuth?.SetEnabled(_registry.GetMcpEnabled());
        }
    }

    public async Task<AgentProviderInfo[]> ListProvidersAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Task<AgentProviderInfo>[] probes = _adapters.Values.Select(a => a.DetectAsync(ct)).ToArray();
        return await Task.WhenAll(probes).ConfigureAwait(false);
    }

    public async Task<AgentModelListResult> ListModelsAsync(string providerId, string? projectPath = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        IAgentAdapter adapter = RequireAdapter(providerId);
        string? projectRoot = ResolveProjectDirectory(projectPath);
        if (adapter is AntigravityAdapter agy)
        {
            StoredAgentChannel? agyRow = _registry?.Get("antigravity");
            return await agy.ListModelsForAccountAsync(agyRow?.AccountId, projectRoot, confirmedEntries: GetConfirmedModels("antigravity"), ct: ct).ConfigureAwait(false);
        }
        if (adapter is T3CodeAdapter t3)
            return await t3.ListModelsAsync(projectRoot, ct).ConfigureAwait(false);
        return await adapter.ListModelsAsync(ct).ConfigureAwait(false);
    }

    public async Task<AgentChannelRecord[]> ListChannelsAsync(string? projectPath = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        StoredAgentChannel[] stored = _registry?.List() ?? [];
        var storedById = stored.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);

        string? projectRoot = ResolveProjectDirectory(projectPath);
        // Single shared T3 probe avoids running duplicate t3 CLI calls for t3-code + antigravity.
        T3ProbeSnapshot t3Snap = await T3CodeAdapter.ProbeStatusAsync(projectRoot, ct).ConfigureAwait(false);
        StoredAgentChannel? t3Stored = storedById.TryGetValue("t3-code", out StoredAgentChannel? t3Row) ? t3Row : null;
        bool t3Ready = t3Snap.CliInstalled && t3Snap.ServerRunning && t3Snap.LimitsApiVerified &&
            (t3Stored is null || (t3Stored.Added && t3Stored.Enabled));

        string[] orderedIds = ["t3-code", "antigravity", "dsh", "codex", "opencode", "claude"];
        IEnumerable<string> allIds = orderedIds
            .Concat(_adapters.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(_adapters.ContainsKey);

        Task<AgentChannelRecord>[] tasks = allIds.Select(id =>
            BuildChannelRecordAsync(id, storedById.TryGetValue(id, out StoredAgentChannel? s) ? s : null, t3Snap, t3Ready, accountOverride: null, includeModels: true, ct)).ToArray();
        AgentChannelRecord[] records = await Task.WhenAll(tasks).ConfigureAwait(false);
        return records;
    }

    public async Task<AgentChannelProbeResult> ProbeChannelAsync(AgentChannelProbeRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        IAgentAdapter adapter = RequireAdapter(request.ChannelId);
        StoredAgentChannel? stored = _registry?.Get(adapter.ProviderId);
        string? projectRoot = ResolveProjectDirectory(request.ProjectPath);
        T3ProbeSnapshot t3Snap = await T3CodeAdapter.ProbeStatusAsync(projectRoot, ct).ConfigureAwait(false);
        StoredAgentChannel? t3Stored = _registry?.Get("t3-code");
        bool t3Ready = t3Snap.CliInstalled && t3Snap.ServerRunning && t3Snap.LimitsApiVerified &&
            (t3Stored is null || (t3Stored.Added && t3Stored.Enabled));

        AgentChannelRecord record = await BuildChannelRecordAsync(
            adapter.ProviderId,
            stored,
            t3Snap,
            t3Ready,
            accountOverride: request.AccountId,
            includeModels: true,
            ct).ConfigureAwait(false);

        bool reachable = record.Available;
        string message = record.Available
            ? $"{record.DisplayName} 当前可用，已读取 {record.Models.Length} 个模型。"
            : $"{record.DisplayName} 不可用：{record.UnavailableReason ?? "请检查渠道配置"}";
        return new AgentChannelProbeResult(record, reachable, message);
    }

    /// <summary>
    /// Real availability verification for a channel or a specific model.
    /// Executes one minimal single-turn request ("Reply with OK only.") in an isolated scratch directory
    /// with all tool permissions denied (zero workspace mutation), then persists the exact pass/fail result.
    /// </summary>
    public async Task<AgentChannelVerifyResult> VerifyChannelAsync(AgentChannelVerifyRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        IAgentAdapter adapter = RequireAdapter(request.ChannelId);
        AgentChannelRegistryStore registry = RequireRegistry();
        var sw = Stopwatch.StartNew();

        if (!adapter.IsImplemented)
        {
            const string reason = "当前版本暂未接入该渠道，无法验证。";
            registry.RecordVerificationResult(adapter.ProviderId, request.ModelId, ok: false, reason, updateChannelResult: true);
            AgentChannelProbeResult unimpl = await ProbeChannelAsync(new AgentChannelProbeRequest(adapter.ProviderId, request.AccountId, request.ProjectPath), ct).ConfigureAwait(false);
            return new AgentChannelVerifyResult(unimpl.Channel, false, request.ModelId, $"{adapter.DisplayName} 不可用：{reason}", sw.ElapsedMilliseconds, "未发送测试消息");
        }

        AgentChannelProbeResult preProbe = await ProbeChannelAsync(
            new AgentChannelProbeRequest(adapter.ProviderId, request.AccountId, request.ProjectPath), ct).ConfigureAwait(false);
        AgentChannelRecord ch = preProbe.Channel;

        string? localFailReason = null;
        if (!ch.Installed) localFailReason = "本机未安装该渠道组件";
        else if (!ch.DependencyReady) localFailReason = "请先在设置页添加并启动 T3 Code";
        else if (!ch.HostRunning) localFailReason = "T3 Code 桌面版服务未启动";
        else if (ch.AuthState == AgentAuthState.LoggedOut) localFailReason = "尚未登录账号";
        else if (adapter.Kind == AgentProviderKind.AntigravityViaT3 && string.IsNullOrWhiteSpace(ch.AccountId)) localFailReason = "未选择已登录的 Antigravity 账号";

        string? targetModel = !string.IsNullOrWhiteSpace(request.ModelId)
            ? request.ModelId.Trim()
            : (!string.IsNullOrWhiteSpace(ch.DefaultModelId)
                ? ch.DefaultModelId.Trim()
                : ch.Models.FirstOrDefault()?.ModelId);
        bool verifyingChannelDefault = string.IsNullOrWhiteSpace(request.ModelId) ||
            string.Equals(targetModel, ch.DefaultModelId, StringComparison.OrdinalIgnoreCase);

        if (localFailReason is null && string.IsNullOrWhiteSpace(targetModel))
            localFailReason = "尚未添加或获取到可用模型，请先添加模型或点击「获取可用模型」";

        if (localFailReason is not null)
        {
            registry.RecordVerificationResult(adapter.ProviderId, targetModel, ok: false, localFailReason, updateChannelResult: verifyingChannelDefault);
            AgentChannelProbeResult failedProbe = await ProbeChannelAsync(new AgentChannelProbeRequest(adapter.ProviderId, request.AccountId, request.ProjectPath), ct).ConfigureAwait(false);
            return new AgentChannelVerifyResult(failedProbe.Channel, false, targetModel, $"{ch.DisplayName} 不可用：{localFailReason}", sw.ElapsedMilliseconds, "本地预检未通过，未消耗额度");
        }

        string scratchDir = Path.Combine(_dataDirectory ?? Path.GetTempPath(), "agent-verify-scratch");
        Directory.CreateDirectory(scratchDir);
        string verifyPermMode = adapter.PermissionModeSupport.Plan ? AgentPermissionModes.Plan : AgentPermissionModes.Ask;
        AgentModelConfig? modelCfg = (registry.Get(adapter.ProviderId)?.ModelConfigs ?? [])
            .FirstOrDefault(m => string.Equals(m.ModelId, targetModel, StringComparison.OrdinalIgnoreCase));

        using var verifyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        verifyCts.CancelAfter(TimeSpan.FromSeconds(30));

        var replyText = new StringBuilder();
        string? streamError = null;
        IAgentRuntimeSession? runtime = null;
        bool ok = false;
        string? failReason = null;
        try
        {
            runtime = await adapter.OpenSessionAsync(
                scratchDir,
                targetModel,
                evt =>
                {
                    if (evt.Kind == AgentEventKind.TextDelta && !string.IsNullOrEmpty(evt.DeltaText))
                        replyText.Append(evt.DeltaText);
                    else if (evt.Kind == AgentEventKind.Error && !string.IsNullOrWhiteSpace(evt.ErrorMessage))
                        streamError ??= evt.ErrorMessage;
                    return Task.CompletedTask;
                },
                (perm, _) => Task.FromResult(new AcpPermissionReply(AgentPermissionDecision.Deny, null)),
                new AgentSessionOpenOptions(
                    ExternalSessionId: null,
                    PermissionMode: verifyPermMode,
                    AccountId: ch.AccountId,
                    ConfirmedModels: GetConfirmedModels(adapter.ProviderId),
                    McpServer: null,
                    ManualModelId: targetModel,
                    ReasoningEffort: modelCfg?.DefaultReasoningEffort,
                    ContextWindow: modelCfg?.ContextWindow,
                    MaxOutputTokens: modelCfg?.MaxOutputTokens,
                    InputTypes: modelCfg?.InputTypes,
                    AllowUnverifiedProbe: true),
                verifyCts.Token).ConfigureAwait(false);

            string stopReason = await runtime.SendPromptAsync(Guid.NewGuid(), Guid.NewGuid(), "Reply with OK only.", verifyCts.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(streamError))
            {
                ok = false;
                failReason = AgentProcessLauncher.RedactSecrets(streamError);
            }
            else if (string.Equals(stopReason, "waiting", StringComparison.OrdinalIgnoreCase))
            {
                ok = false;
                failReason = "远端线程等待桌面端审批，未能自动完成验证";
            }
            else if (stopReason.StartsWith("partial:", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(stopReason, "error", StringComparison.OrdinalIgnoreCase))
            {
                ok = false;
                failReason = AgentProcessLauncher.RedactSecrets(stopReason);
            }
            else if (string.IsNullOrWhiteSpace(replyText.ToString()))
            {
                ok = false;
                failReason = "模型未返回任何有效回复内容";
            }
            else
            {
                ok = true;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            ok = false;
            failReason = "验证超时（30 秒内未收到模型回复）";
        }
        catch (BackendException ex)
        {
            ok = false;
            failReason = AgentProcessLauncher.RedactSecrets(ex.Message);
        }
        catch (Exception ex)
        {
            ok = false;
            failReason = AgentProcessLauncher.RedactSecrets(ex.Message);
        }
        finally
        {
            if (runtime is not null)
            {
                try { await runtime.DisposeAsync().ConfigureAwait(false); }
                catch (Exception) { }
            }
        }

        sw.Stop();
        registry.RecordVerificationResult(
            adapter.ProviderId,
            targetModel,
            ok,
            failReason,
            updateChannelResult: verifyingChannelDefault || ok);

        AgentChannelProbeResult refreshed = await ProbeChannelAsync(
            new AgentChannelProbeRequest(adapter.ProviderId, request.AccountId, request.ProjectPath), ct).ConfigureAwait(false);
        string modelLabel = string.IsNullOrWhiteSpace(targetModel) ? string.Empty : $"（{targetModel}）";
        string message = ok
            ? $"{ch.DisplayName}{modelLabel} 验证通过，可用（耗时 {sw.ElapsedMilliseconds / 1000.0:0.0}s）"
            : $"{ch.DisplayName}{modelLabel} 不可用：{failReason ?? "验证未通过"}";
        string costNote = "已发送 1 条极短测试消息（约数十 tokens）";
        return new AgentChannelVerifyResult(refreshed.Channel, ok, targetModel, message, sw.ElapsedMilliseconds, costNote);
    }

    public async Task<AgentChannelRecord> UpdateChannelModelsAsync(AgentChannelModelsUpdateRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AgentChannelRegistryStore registry = RequireRegistry();
        IAgentAdapter adapter = RequireAdapter(request.ChannelId);
        registry.SaveModelConfigs(
            adapter.ProviderId,
            request.Models ?? [],
            request.DefaultModelId,
            updateDefaultModel: request.DefaultModelId is not null);
        AgentChannelProbeResult refreshed = await ProbeChannelAsync(
            new AgentChannelProbeRequest(adapter.ProviderId, AccountId: null, ProjectPath: request.ProjectPath), ct).ConfigureAwait(false);
        return refreshed.Channel;
    }

    public async Task<AgentChannelRecord> SaveChannelAsync(AgentChannelSaveRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AgentChannelRegistryStore registry = RequireRegistry();
        IAgentAdapter adapter = RequireAdapter(request.Id);

        if (adapter.Kind == AgentProviderKind.AntigravityViaT3 && request.Added)
        {
            StoredAgentChannel? t3Row = registry.Get("t3-code");
            if (t3Row is null || !t3Row.Added)
            {
                throw new BackendException(
                    "agent-dependency-missing",
                    "Antigravity 渠道依赖 T3 Code。请先在设置页添加并启用 T3 Code 渠道，再添加 Antigravity。");
            }
        }

        if (request.ManualModelId is not null && adapter.Kind != AgentProviderKind.T3CodeCli)
            throw new BackendException("agent-manual-model-unsupported", "仅 T3 Code 渠道支持手动填写模型 ID。");
        bool updateManualModel = adapter.Kind == AgentProviderKind.T3CodeCli && request.ManualModelId is not null;
        string? manualModel = updateManualModel ? request.ManualModelId!.Trim() : null;
        if (manualModel is { Length: > 200 } || manualModel?.Any(char.IsControl) == true)
            throw new BackendException("agent-manual-model-invalid", "模型 ID 不能超过 200 个字符，且不能包含控制字符。");

        AgentChannelProbeResult probed = await ProbeChannelAsync(
            new AgentChannelProbeRequest(adapter.ProviderId, request.AccountId, request.ProjectPath), ct).ConfigureAwait(false);
        string displayName = string.IsNullOrWhiteSpace(request.DisplayName) ? adapter.DisplayName : request.DisplayName.Trim();
        AgentModelInfo[] usableModels = probed.Channel.Models.Where(m => m.Verified || m.UserConfirmed).ToArray();
        string? defaultModel = !string.IsNullOrWhiteSpace(request.DefaultModelId)
            ? request.DefaultModelId.Trim()
            : probed.Channel.DefaultModelId
              ?? usableModels.FirstOrDefault(m => m.IsDefault)?.ModelId
              ?? usableModels.FirstOrDefault()?.ModelId;
        if (updateManualModel && !string.IsNullOrWhiteSpace(manualModel)) defaultModel = manualModel;
        string? accountId = !string.IsNullOrWhiteSpace(request.AccountId)
            ? request.AccountId.Trim()
            : probed.Channel.AccountId ?? probed.Channel.Accounts.FirstOrDefault()?.AccountId;

        registry.Save(
            adapter.ProviderId,
            adapter.Kind,
            displayName,
            added: request.Added,
            enabled: request.Added && request.Enabled,
            setAsDefault: request.SetAsDefault,
            accountId: accountId,
            defaultModelId: defaultModel,
            status: probed.Channel.Status,
            componentVersion: probed.Channel.ComponentVersion,
            executablePath: probed.Channel.ExecutablePath,
            cachedModels: probed.Channel.Models.Where(m => m.Verified).ToArray(),
            cachedWarnings: probed.Channel.Warnings,
            updateManualModel: updateManualModel,
            manualModelId: manualModel);

        AgentChannelProbeResult refreshed = await ProbeChannelAsync(
            new AgentChannelProbeRequest(adapter.ProviderId, accountId, request.ProjectPath), ct).ConfigureAwait(false);
        return refreshed.Channel;
    }

    // ---- B3: Dedicated Server-Computed Catalog Confirmation Plan / Ticket / Apply ----

    public async Task<AgentCatalogConfirmPlan> PlanCatalogConfirmAsync(
        AgentCatalogConfirmPlanRequest request,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        IAgentAdapter adapter = RequireAdapter(request.ChannelId);
        if (adapter.Kind is not (AgentProviderKind.T3CodeCli or AgentProviderKind.AntigravityViaT3))
        {
            return new AgentCatalogConfirmPlan(
                adapter.ProviderId, null, request.Revoke, Allowed: false, [],
                Summary: string.Empty, PlanDigestSha256: null,
                Note: $"渠道「{adapter.DisplayName}」无需单独确认参考模型。");
        }

        AgentChannelRegistryStore registry = RequireRegistry();
        StoredAgentChannel? stored = registry.Get(adapter.ProviderId);
        string? projectRoot = ResolveProjectDirectory(request.ProjectPath);
        T3ProbeSnapshot t3Snap = await T3CodeAdapter.ProbeStatusAsync(projectRoot, ct).ConfigureAwait(false);

        if (!t3Snap.CliInstalled || !t3Snap.ServerRunning || !t3Snap.LimitsApiVerified)
        {
            return new AgentCatalogConfirmPlan(
                adapter.ProviderId, request.AccountId, request.Revoke, Allowed: false, [],
                Summary: string.Empty, PlanDigestSha256: null,
                Note: "T3 Code 桌面版服务（端口 3773）未运行或官方 CLI 校验未通过，无法计算可确认目录。");
        }

        string? scopeAccountId = null;
        if (adapter.Kind == AgentProviderKind.AntigravityViaT3)
        {
            string requestedAcc = (!string.IsNullOrWhiteSpace(request.AccountId) ? request.AccountId : stored?.AccountId ?? string.Empty).Trim();
            AgentAccountOption? matchedAcc = t3Snap.AntigravityAccounts.FirstOrDefault(a =>
                string.Equals(a.AccountId, requestedAcc, StringComparison.OrdinalIgnoreCase));
            if (matchedAcc is null)
            {
                return new AgentCatalogConfirmPlan(
                    adapter.ProviderId, requestedAcc.Length > 0 ? requestedAcc : null, request.Revoke, Allowed: false, [],
                    Summary: string.Empty, PlanDigestSha256: null,
                    Note: "Antigravity 目录确认必须绑定当前实时登录的特定账号；未找到匹配的已登录账号。");
            }
            scopeAccountId = matchedAcc.AccountId;
        }
        else if (!string.IsNullOrWhiteSpace(request.AccountId))
        {
            string requestedAcc = request.AccountId.Trim();
            AgentAccountOption? matchedAcc = t3Snap.AntigravityAccounts.FirstOrDefault(a =>
                string.Equals(a.AccountId, requestedAcc, StringComparison.OrdinalIgnoreCase));
            if (matchedAcc is null)
            {
                return new AgentCatalogConfirmPlan(
                    adapter.ProviderId, requestedAcc, request.Revoke, Allowed: false, [],
                    Summary: string.Empty, PlanDigestSha256: null,
                    Note: $"账号 '{requestedAcc}' 未在当前 T3 Code 服务中登录，已拒绝。");
            }
            scopeAccountId = matchedAcc.AccountId;
        }

        AgentConfirmedCatalogModel[] targets;
        if (request.Revoke)
        {
            AgentConfirmedCatalogModel[] existing = stored?.ConfirmedModels ?? [];
            targets = (scopeAccountId is not null
                ? existing.Where(e => string.Equals(e.AccountId, scopeAccountId, StringComparison.OrdinalIgnoreCase))
                : existing)
                .OrderBy(e => e.AccountId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.ModelSlug, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (targets.Length == 0)
            {
                return new AgentCatalogConfirmPlan(
                    adapter.ProviderId, scopeAccountId, Revoke: true, Allowed: false, [],
                    Summary: string.Empty, PlanDigestSha256: null,
                    Note: "当前账号/渠道下没有已确认的目录模型可撤销。");
            }
        }
        else
        {
            // Server-computed strictly from live T3 accounts & fixed catalog — NEVER trusts client-supplied model lists.
            targets = T3CodeAdapter.ComputeCatalogTargets(t3Snap, adapter.ProviderId, scopeAccountId);
            if (targets.Length == 0)
            {
                return new AgentCatalogConfirmPlan(
                    adapter.ProviderId, scopeAccountId, Revoke: false, Allowed: false, [],
                    Summary: string.Empty, PlanDigestSha256: null,
                    Note: "当前账号下没有待确认的参考模型。");
            }
        }

        string digest = ComputeCatalogPlanDigest(adapter.ProviderId, scopeAccountId, request.Revoke, targets);
        string summary = string.Join(", ", targets.Select(t => $"{t.AccountId}::{t.ModelSlug}"));
        string note = request.Revoke
            ? "撤销后，上述账号绑定目录模型将恢复为未确认状态并禁止发送（不影响其他账号）。"
            : "仅对当前账号下已选模型生效，首次验证通过后变为可用，不跨账号共享。";

        // Preview ONLY: strictly 0 tickets minted.
        return new AgentCatalogConfirmPlan(
            adapter.ProviderId, scopeAccountId, request.Revoke, Allowed: true, targets, summary, digest, note);
    }

    public async Task<AgentCatalogConfirmTicket> IssueCatalogConfirmTicketAsync(
        AgentCatalogIssueTicketRequest request,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string expectedDigest = (request.ExpectedPlanDigestSha256 ?? string.Empty).Trim();
        if (expectedDigest.Length == 0)
            throw new BackendException("catalog-digest-required", "签发目录确认票据必须提供待确认计划的 SHA-256 摘要。");

        AgentCatalogConfirmPlan livePlan = await PlanCatalogConfirmAsync(
            new AgentCatalogConfirmPlanRequest(request.ChannelId, request.AccountId, request.Revoke, request.ProjectPath),
            ct).ConfigureAwait(false);
        if (!livePlan.Allowed || string.IsNullOrWhiteSpace(livePlan.PlanDigestSha256))
            throw new BackendException("catalog-confirm-disallowed", livePlan.Note ?? "当前状态不允许执行目录确认操作。");
        if (!FixedTimeEqualsAscii(livePlan.PlanDigestSha256, expectedDigest))
            throw new BackendException("catalog-plan-drifted", "目录确认计划已变化，票据签发已中止，请重新预览确认。");

        PruneExpiredTickets(_pendingCatalogTickets, t => t.ExpiresAt);
        string ticket = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        DateTimeOffset expiresAt = DateTimeOffset.UtcNow + ConfirmationTicketTtl;
        _pendingCatalogTickets[ticket] = new IssuedCatalogTicket(
            livePlan.ChannelId, livePlan.AccountId, livePlan.Revoke, livePlan.PlanDigestSha256, expiresAt);

        return new AgentCatalogConfirmTicket(
            livePlan.ChannelId, livePlan.AccountId, livePlan.Revoke, livePlan.PlanDigestSha256, ticket, expiresAt);
    }

    public async Task<AgentChannelRecord> ApplyCatalogConfirmAsync(
        AgentCatalogApplyRequest request,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string ticket = (request.ConfirmationTicket ?? string.Empty).Trim();
        string providedDigest = (request.PlanDigestSha256 ?? string.Empty).Trim();
        if (ticket.Length == 0 || providedDigest.Length == 0)
            throw new BackendException("catalog-ticket-required", "修改目录模型确认状态必须携带桌面原生确认层签发的一次性票据与计划摘要。");

        if (!_pendingCatalogTickets.TryRemove(ticket, out IssuedCatalogTicket? issued))
            throw new BackendException("catalog-ticket-invalid", "目录确认票据无效、已使用或已过期，请重新打开原生确认弹窗。");

        if (DateTimeOffset.UtcNow > issued.ExpiresAt)
            throw new BackendException("catalog-ticket-expired", "目录确认票据已过期（有效期 60 秒），请重新确认。");

        string cleanChannel = RequireAdapter(request.ChannelId).ProviderId;
        string? cleanAcc = string.IsNullOrWhiteSpace(request.AccountId) ? null : request.AccountId.Trim();
        if (!string.Equals(issued.ChannelId, cleanChannel, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(issued.AccountId, cleanAcc, StringComparison.OrdinalIgnoreCase) ||
            issued.Revoke != request.Revoke ||
            !FixedTimeEqualsAscii(issued.PlanDigestSha256, providedDigest))
        {
            throw new BackendException("catalog-ticket-mismatch", "目录确认票据与请求的渠道、账号、操作或计划摘要不匹配，已拒绝。");
        }

        AgentCatalogConfirmPlan livePlan = await PlanCatalogConfirmAsync(
            new AgentCatalogConfirmPlanRequest(cleanChannel, issued.AccountId, issued.Revoke, request.ProjectPath),
            ct).ConfigureAwait(false);
        if (!livePlan.Allowed || string.IsNullOrWhiteSpace(livePlan.PlanDigestSha256) ||
            !FixedTimeEqualsAscii(livePlan.PlanDigestSha256, issued.PlanDigestSha256))
        {
            throw new BackendException("catalog-plan-drifted", "目录确认目标已在确认后发生变更，已拒绝写入，请重新确认。");
        }

        AgentChannelRegistryStore registry = RequireRegistry();
        AgentConfirmedCatalogModel[] replacement = issued.Revoke ? [] : livePlan.TargetModels;
        registry.SetConfirmedCatalogModels(cleanChannel, issued.AccountId, replacement);

        AgentChannelProbeResult refreshed = await ProbeChannelAsync(
            new AgentChannelProbeRequest(cleanChannel, issued.AccountId, request.ProjectPath), ct).ConfigureAwait(false);
        return refreshed.Channel;
    }

    // ---- B2: Dedicated Active-Remote Force-Delete Plan / Ticket ----

    public async Task<AgentDeleteRemotePlan> PlanForceDeleteActiveRemoteAsync(
        AgentDeleteRemotePlanRequest request,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = NormalizeManifestPath(request.ManifestPath);
        if (request.SessionId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid agent session ID is required.");

        var key = new SessionKey(normalized, request.SessionId);
        bool existsInProject = await VerifySessionInProjectAsync(key, "session-project-mismatch", "无权操作其他项目的会话。", ct).ConfigureAwait(false);
        if (!existsInProject)
            throw new BackendException("agent_session_missing", "指定的会话不存在。");

        AgentSession sess = await WithProjectAsync(normalized, project => project.GetAgentSession(request.SessionId), ct).ConfigureAwait(false)
            ?? throw new BackendException("agent_session_missing", "指定的会话不存在。");

        bool nonCancellableRemote = _adapters.TryGetValue(sess.ChannelId, out IAgentAdapter? sessAdapter) &&
            sessAdapter.Kind is AgentProviderKind.T3CodeCli or AgentProviderKind.AntigravityViaT3;
        if (!nonCancellableRemote)
            throw new BackendException("delete-remote-not-applicable", "该会话不是不可远端中断的 T3/Antigravity 会话，可直接常规删除。");

        if (!_sessions.TryGetValue(key, out ActiveSessionState? active) || active.ActiveTurnId is not Guid activeTurnId)
            throw new BackendException("delete-remote-not-active", "该会话当前没有活跃的远端回合，可直接常规删除。");

        string digest = ComputeForceDeletePlanDigest(normalized, sess.SessionId, sess.ChannelId, activeTurnId, sess.ExternalSessionId);
        string warn = "该 T3 Code / Antigravity 会话的远端回合仍在运行，官方 CLI 不支持远端中断；继续删除仅移除 Apeiform 本地记录，远端线程将继续执行且不会取消。";
        // Preview ONLY: strictly 0 tickets minted.
        return new AgentDeleteRemotePlan(
            normalized, sess.SessionId, sess.ChannelId, sess.ChannelName, activeTurnId, sess.ExternalSessionId, digest, warn);
    }

    public async Task<AgentDeleteRemoteTicket> IssueForceDeleteTicketAsync(
        AgentDeleteRemoteIssueTicketRequest request,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string expectedDigest = (request.ExpectedPlanDigestSha256 ?? string.Empty).Trim();
        if (expectedDigest.Length == 0)
            throw new BackendException("delete-digest-required", "签发强制删除票据必须提供计划 SHA-256 摘要。");

        AgentDeleteRemotePlan livePlan = await PlanForceDeleteActiveRemoteAsync(
            new AgentDeleteRemotePlanRequest(request.ManifestPath, request.SessionId), ct).ConfigureAwait(false);
        if (!FixedTimeEqualsAscii(livePlan.PlanDigestSha256, expectedDigest))
            throw new BackendException("delete-plan-drifted", "会话活跃回合状态已变化，强制删除票据签发已中止，请重试。");

        PruneExpiredTickets(_pendingForceDeleteTickets, t => t.ExpiresAt);
        string ticket = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        DateTimeOffset expiresAt = DateTimeOffset.UtcNow + ConfirmationTicketTtl;
        _pendingForceDeleteTickets[ticket] = new IssuedForceDeleteTicket(
            livePlan.ManifestPath, livePlan.SessionId, livePlan.ChannelId, livePlan.ActiveTurnId, livePlan.PlanDigestSha256, expiresAt);

        return new AgentDeleteRemoteTicket(
            livePlan.ManifestPath, livePlan.SessionId, livePlan.ActiveTurnId, livePlan.PlanDigestSha256, ticket, expiresAt);
    }

    private static string ComputeCatalogPlanDigest(
        string channelId,
        string? accountId,
        bool revoke,
        AgentConfirmedCatalogModel[] targets)
    {
        var sb = new StringBuilder();
        sb.Append("catalog-v1|").Append(channelId.ToLowerInvariant())
          .Append('|').Append(accountId ?? "*")
          .Append('|').Append(revoke ? "revoke" : "confirm");
        foreach (AgentConfirmedCatalogModel t in targets.OrderBy(x => x.AccountId, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.ModelSlug, StringComparer.OrdinalIgnoreCase))
            sb.Append('|').Append(t.ChannelId.ToLowerInvariant()).Append(':').Append(t.AccountId).Append(':').Append(t.ModelSlug);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static string ComputeForceDeletePlanDigest(
        string normalizedManifestPath,
        Guid sessionId,
        string channelId,
        Guid activeTurnId,
        string? externalSessionId)
    {
        string canonical = $"delete-remote-v1|{normalizedManifestPath.ToLowerInvariant()}|{sessionId:D}|{channelId.ToLowerInvariant()}|{activeTurnId:D}|{externalSessionId ?? ""}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static bool FixedTimeEqualsAscii(string a, string b)
    {
        byte[] ba = Encoding.ASCII.GetBytes(a);
        byte[] bb = Encoding.ASCII.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private static void PruneExpiredTickets<T>(ConcurrentDictionary<string, T> map, Func<T, DateTimeOffset> getExpiry)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (KeyValuePair<string, T> kv in map)
        {
            if (now > getExpiry(kv.Value))
                map.TryRemove(kv.Key, out _);
        }
        while (map.Count >= MaxPendingTickets)
        {
            KeyValuePair<string, T> oldest = map.OrderBy(kv => getExpiry(kv.Value)).FirstOrDefault();
            if (string.IsNullOrEmpty(oldest.Key)) break;
            map.TryRemove(oldest.Key, out _);
        }
    }

    public Task<bool> DeleteChannelAsync(AgentChannelDeleteRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AgentChannelRegistryStore registry = RequireRegistry();
        IAgentAdapter adapter = RequireAdapter(request.Id);
        return Task.FromResult(registry.Remove(adapter.ProviderId));
    }

    public async Task<AgentChannelRecord> SetChannelEnabledAsync(AgentChannelToggleRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AgentChannelRegistryStore registry = RequireRegistry();
        IAgentAdapter adapter = RequireAdapter(request.Id);
        registry.SetEnabled(adapter.ProviderId, request.Enabled);
        AgentChannelProbeResult refreshed = await ProbeChannelAsync(new AgentChannelProbeRequest(adapter.ProviderId), ct).ConfigureAwait(false);
        return refreshed.Channel;
    }

    public async Task<AgentChannelRecord[]> SetDefaultChannelAsync(AgentChannelDefaultRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AgentChannelRegistryStore registry = RequireRegistry();
        IAgentAdapter adapter = RequireAdapter(request.Id);
        registry.SetDefault(adapter.ProviderId, request.DefaultModelId);
        return await ListChannelsAsync(projectPath: null, ct: ct).ConfigureAwait(false);
    }

    public async Task<AgentLaunchHostResult> LaunchHostAsync(AgentLaunchHostRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string cleanId = RequireText(request.ChannelId).Trim().ToLowerInvariant();
        if (cleanId is "t3-code" or "antigravity")
            return await T3CodeAdapter.LaunchDesktopHostAsync(ct).ConfigureAwait(false);
        throw new BackendException("invalid-payload", $"渠道 '{cleanId}' 不支持启动桌面宿主服务。");
    }

    public Task<AgentComponentPlan> PlanComponentAsync(AgentComponentPlanRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string cleanId = (request.ChannelId ?? string.Empty).Trim().ToLowerInvariant();
        IAgentAdapter? adapter = string.Equals(cleanId, "blender-mcp", StringComparison.Ordinal) ? null : RequireAdapter(cleanId);
        return AgentComponentManager.BuildPlanAsync(cleanId, request.Action, adapter, ct);
    }

    public Task<AgentComponentTicket> IssueComponentTicketAsync(AgentComponentIssueTicketRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string cleanId = (request.ChannelId ?? string.Empty).Trim().ToLowerInvariant();
        IAgentAdapter? adapter = string.Equals(cleanId, "blender-mcp", StringComparison.Ordinal) ? null : RequireAdapter(cleanId);
        return AgentComponentManager.IssueConfirmationTicketAsync(request, adapter, ct);
    }

    public Task<AgentComponentExecuteResult> ExecuteComponentAsync(AgentComponentExecuteRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string cleanId = (request.ChannelId ?? string.Empty).Trim().ToLowerInvariant();
        IAgentAdapter? adapter = string.Equals(cleanId, "blender-mcp", StringComparison.Ordinal) ? null : RequireAdapter(cleanId);
        return AgentComponentManager.ExecuteAsync(request, adapter, ct);
    }

    private async Task<AgentChannelRecord> BuildChannelRecordAsync(
        string channelId,
        StoredAgentChannel? stored,
        T3ProbeSnapshot t3Snap,
        bool t3Ready,
        string? accountOverride,
        bool includeModels,
        CancellationToken ct)
    {
        IAgentAdapter adapter = RequireAdapter(channelId);
        bool added = stored?.Added ?? (channelId is "codex" or "opencode" or "claude");
        bool enabled = stored?.Enabled ?? (channelId == "codex");
        bool isDefault = stored?.IsDefault ?? false;
        string displayName = stored?.DisplayName ?? adapter.DisplayName;
        string? accountId = !string.IsNullOrWhiteSpace(accountOverride) ? accountOverride.Trim() : stored?.AccountId;
        string? defaultModelId = stored?.DefaultModelId;

        AgentProviderInfo info;
        AgentModelInfo[] models = [];
        AgentAccountOption[] accounts = [];
        bool hostRunning = true;
        string? dependencyChannelId = null;
        bool dependencyReady = true;
        string? modelsSource = null;
        DateTimeOffset? modelsCachedAt = null;
        var warnings = new List<string>();

        AgentConfirmedCatalogModel[] confirmedList = stored?.ConfirmedModels ?? [];

        if (adapter.Kind == AgentProviderKind.T3CodeCli)
        {
            info = await adapter.DetectAsync(ct).ConfigureAwait(false);
            hostRunning = t3Snap.ServerRunning && t3Snap.LimitsApiVerified;
            accounts = t3Snap.AntigravityAccounts;
            models = includeModels && hostRunning ? ApplyUserConfirmedCatalog(adapter.ProviderId, t3Snap.AllModels, confirmedList) : [];
            if (includeModels && hostRunning && !string.IsNullOrWhiteSpace(stored?.ManualModelId))
            {
                string manualId = stored!.ManualModelId!;
                int existingIndex = Array.FindIndex(models, m => string.Equals(m.ModelId, manualId, StringComparison.OrdinalIgnoreCase));
                AgentModelInfo manualModel = new(
                    ModelId: manualId,
                    DisplayName: manualId,
                    Description: null,
                    IsDefault: models.Length == 0,
                    Verified: false,
                    Source: "manual-model",
                    UserConfirmed: true,
                    IsUserAdded: true,
                    InputTypes: ["text"],
                    ReasoningEfforts: ["low", "medium", "high"]);
                if (existingIndex >= 0 && !models[existingIndex].Verified)
                    models[existingIndex] = manualModel;
                else if (existingIndex < 0)
                    models = [.. models, manualModel];
            }
            modelsSource = hostRunning ? ComputeT3ModelsSource(models) : null;
            modelsCachedAt = hostRunning ? t3Snap.ProbedAt : null;
            warnings.AddRange(t3Snap.Warnings);
        }
        else if (adapter.Kind == AgentProviderKind.AntigravityViaT3)
        {
            info = await adapter.DetectAsync(ct).ConfigureAwait(false);
            dependencyChannelId = "t3-code";
            dependencyReady = t3Ready;
            hostRunning = t3Snap.ServerRunning && t3Snap.LimitsApiVerified;
            accounts = t3Snap.AntigravityAccounts;
            if (!string.IsNullOrWhiteSpace(accountId) &&
                !accounts.Any(a => string.Equals(a.AccountId, accountId, StringComparison.OrdinalIgnoreCase)))
            {
                // Saved account ID no longer present in live T3 accounts; keep saved ID for honest error reporting.
                warnings.Add($"已保存的 Antigravity 账号 '{accountId}' 未在当前 T3 Code 中登录，请重新选择有效账号。");
            }
            else if (string.IsNullOrWhiteSpace(accountId) && accounts.Length > 0)
            {
                accountId = accounts[0].AccountId;
            }

            if (includeModels && hostRunning && !string.IsNullOrWhiteSpace(accountId) &&
                t3Snap.ModelsByAccount.TryGetValue(accountId, out AgentModelInfo[]? accModels))
            {
                models = ApplyUserConfirmedCatalog(adapter.ProviderId, accModels, confirmedList);
                modelsSource = ComputeT3ModelsSource(models);
                modelsCachedAt = t3Snap.ProbedAt;
            }
            else
            {
                models = [];
            }

            if (!t3Ready)
                warnings.Add("依赖 T3 Code 渠道：请先在设置页添加并启动 T3 Code 桌面版（端口 3773）。");
            warnings.AddRange(info.Warnings.Where(w => !warnings.Contains(w, StringComparer.Ordinal)));
        }
        else
        {
            info = await adapter.DetectAsync(ct).ConfigureAwait(false);
            warnings.AddRange(info.Warnings);
            if (includeModels && info.Installed && info.Implemented)
            {
                if (adapter.Kind is AgentProviderKind.DshHeadless or AgentProviderKind.CodexAppServer or AgentProviderKind.OpenCodeAcp)
                {
                    AgentModelListResult modelRes = await adapter.ListModelsAsync(ct).ConfigureAwait(false);
                    models = modelRes.Models;
                    modelsSource = adapter.Kind switch
                    {
                        AgentProviderKind.DshHeadless => "dsh-dump-config",
                        AgentProviderKind.CodexAppServer => "codex-app-server",
                        AgentProviderKind.OpenCodeAcp => "opencode-models",
                        _ => null,
                    };
                    modelsCachedAt = DateTimeOffset.UtcNow;
                    if (!string.IsNullOrWhiteSpace(modelRes.Warning))
                        warnings.Add(modelRes.Warning);
                }
                else
                {
                    models = stored?.CachedModels ?? [];
                    modelsSource = models.Length > 0 ? "registry-cache" : null;
                    modelsCachedAt = stored?.UpdatedAt;
                }
            }
        }

        AgentModelParamCapabilities paramCaps = ComputeModelParamCapabilities(adapter.Kind);
        models = MergeModelConfigs(models, stored?.ModelConfigs ?? [], paramCaps);

        string status = ComputeChannelStatus(adapter.Kind, info, hostRunning, dependencyReady, accounts, models, accountId, stored);
        (bool available, string? unavailableReason) = ComputeAvailability(
            adapter.Kind, info, hostRunning, dependencyReady, accounts, models, accountId, stored);
        // Honest local installation state only (no remote latest-version check claimed).
        string updateStatus = info.Installed ? "installed" : "missing";

        AgentModelInfo[] verifiedModels = models.Where(m => m.Verified || m.LastVerifiedOk == true).ToArray();
        AgentModelInfo[] usableModels = models.Where(m => m.Verified || m.LastVerifiedOk == true || m.IsUserAdded).ToArray();
        if (string.IsNullOrWhiteSpace(defaultModelId) && usableModels.Length > 0)
            defaultModelId = usableModels.FirstOrDefault(m => m.IsDefault)?.ModelId ?? usableModels[0].ModelId;

        if (_registry is not null && stored is not null)
        {
            try
            {
                // Persist only verified live models (and zero PII/email/displayName).
                AgentModelInfo[] cacheableModels = adapter.Kind is AgentProviderKind.T3CodeCli or AgentProviderKind.AntigravityViaT3
                    ? verifiedModels
                    : models;
                _registry.UpdateProbeCache(
                    channelId,
                    status,
                    info.Version,
                    info.ExecutablePath,
                    cacheableModels.Length > 0 ? cacheableModels : [],
                    [.. warnings]);
            }
            catch (Exception)
            {
            }
        }

        return new AgentChannelRecord(
            Id: channelId,
            Kind: adapter.Kind,
            DisplayName: displayName,
            Added: added,
            Enabled: enabled,
            IsDefault: isDefault,
            AccountId: accountId,
            DefaultModelId: defaultModelId,
            Status: status,
            ComponentVersion: info.Version,
            UpdateStatus: updateStatus,
            ExecutablePath: info.ExecutablePath,
            AuthState: info.AuthState,
            Installed: info.Installed,
            Implemented: info.Implemented,
            HostRunning: hostRunning,
            DependencyChannelId: dependencyChannelId,
            DependencyReady: dependencyReady,
            Models: models,
            Accounts: accounts,
            Warnings: [.. warnings.Distinct(StringComparer.Ordinal)],
            PermissionModes: adapter.PermissionModeSupport,
            LoginCommandHint: info.LoginCommandHint,
            InstallSourceHint: info.InstallCommandHint,
            UpdatedAt: stored?.UpdatedAt ?? DateTimeOffset.UtcNow,
            SupportsCancel: info.Capabilities.SupportsCancel,
            ModelsSource: modelsSource,
            ModelsCachedAt: modelsCachedAt,
            ConfirmedModels: confirmedList,
            SupportsMcpInjection: info.Capabilities.SupportsMcpInjection,
            ManualModelId: stored?.ManualModelId,
            Available: available,
            UnavailableReason: unavailableReason,
            LastVerifiedAt: stored?.VerifiedAt,
            ModelParamCapabilities: paramCaps,
            SupportsRealVerify: info.Implemented);
    }

    internal static AgentModelParamCapabilities ComputeModelParamCapabilities(AgentProviderKind kind) => kind switch
    {
        AgentProviderKind.CodexAppServer => new AgentModelParamCapabilities(
            SupportsContextWindow: true, SupportsMaxOutputTokens: false, SupportsImageInput: true, SupportsReasoningEffort: true),
        AgentProviderKind.OpenCodeAcp => new AgentModelParamCapabilities(
            SupportsContextWindow: true, SupportsMaxOutputTokens: true, SupportsImageInput: true, SupportsReasoningEffort: true),
        AgentProviderKind.T3CodeCli or AgentProviderKind.AntigravityViaT3 => new AgentModelParamCapabilities(
            SupportsContextWindow: true, SupportsMaxOutputTokens: false, SupportsImageInput: false, SupportsReasoningEffort: true),
        AgentProviderKind.DshHeadless => new AgentModelParamCapabilities(
            SupportsContextWindow: true, SupportsMaxOutputTokens: false, SupportsImageInput: false, SupportsReasoningEffort: false),
        _ => new AgentModelParamCapabilities(
            SupportsContextWindow: false, SupportsMaxOutputTokens: false, SupportsImageInput: false, SupportsReasoningEffort: false),
    };

    private static AgentModelInfo[] MergeModelConfigs(
        AgentModelInfo[] discovered,
        AgentModelConfig[] storedConfigs,
        AgentModelParamCapabilities caps)
    {
        var configById = storedConfigs.ToDictionary(c => c.ModelId, StringComparer.OrdinalIgnoreCase);
        var result = new List<AgentModelInfo>(discovered.Length + storedConfigs.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (AgentModelInfo item in discovered)
        {
            if (!seen.Add(item.ModelId)) continue;
            configById.TryGetValue(item.ModelId, out AgentModelConfig? cfg);
            bool verified = cfg?.LastVerifiedOk ?? item.Verified;
            string[]? inputTypes = cfg?.InputTypes ?? item.InputTypes ?? (caps.SupportsImageInput ? ["text", "image"] : ["text"]);
            string[]? efforts = caps.SupportsReasoningEffort
                ? (cfg?.ReasoningEfforts ?? item.ReasoningEfforts ?? ["low", "medium", "high"])
                : null;
            string? defEffort = caps.SupportsReasoningEffort
                ? (cfg?.DefaultReasoningEffort ?? item.DefaultReasoningEffort ?? efforts?.FirstOrDefault())
                : null;
            result.Add(item with
            {
                DisplayName = !string.IsNullOrWhiteSpace(cfg?.DisplayName) ? cfg!.DisplayName! : item.DisplayName,
                Verified = verified,
                IsUserAdded = cfg?.IsUserAdded ?? item.IsUserAdded,
                ContextWindow = caps.SupportsContextWindow ? (cfg?.ContextWindow ?? item.ContextWindow) : null,
                MaxOutputTokens = caps.SupportsMaxOutputTokens ? (cfg?.MaxOutputTokens ?? item.MaxOutputTokens) : null,
                InputTypes = inputTypes,
                ReasoningEfforts = efforts,
                DefaultReasoningEffort = defEffort,
                LastVerifiedOk = cfg?.LastVerifiedOk,
                LastVerifiedReason = cfg?.LastVerifiedReason,
                LastVerifiedAt = cfg?.LastVerifiedAt,
            });
        }

        foreach (AgentModelConfig cfg in storedConfigs)
        {
            if (!seen.Add(cfg.ModelId)) continue;
            if (!cfg.IsUserAdded && cfg.LastVerifiedOk is null) continue;
            bool verified = cfg.LastVerifiedOk == true;
            string[] inputTypes = cfg.InputTypes ?? (caps.SupportsImageInput ? ["text", "image"] : ["text"]);
            string[]? efforts = caps.SupportsReasoningEffort
                ? (cfg.ReasoningEfforts ?? ["low", "medium", "high"])
                : null;
            string? defEffort = caps.SupportsReasoningEffort
                ? (cfg.DefaultReasoningEffort ?? efforts?.FirstOrDefault())
                : null;
            result.Add(new AgentModelInfo(
                ModelId: cfg.ModelId,
                DisplayName: string.IsNullOrWhiteSpace(cfg.DisplayName) ? cfg.ModelId : cfg.DisplayName,
                ProviderLabel: null,
                Description: null,
                IsDefault: result.Count == 0,
                DefaultReasoningEffort: defEffort,
                Verified: verified,
                Source: cfg.IsUserAdded ? "user-added" : "verified-cache",
                UserConfirmed: cfg.IsUserAdded,
                IsUserAdded: cfg.IsUserAdded,
                ContextWindow: caps.SupportsContextWindow ? cfg.ContextWindow : null,
                MaxOutputTokens: caps.SupportsMaxOutputTokens ? cfg.MaxOutputTokens : null,
                InputTypes: inputTypes,
                ReasoningEfforts: efforts,
                LastVerifiedOk: cfg.LastVerifiedOk,
                LastVerifiedReason: cfg.LastVerifiedReason,
                LastVerifiedAt: cfg.LastVerifiedAt));
        }

        return [.. result];
    }

    private static (bool Available, string? Reason) ComputeAvailability(
        AgentProviderKind kind,
        AgentProviderInfo info,
        bool hostRunning,
        bool dependencyReady,
        AgentAccountOption[] accounts,
        AgentModelInfo[] models,
        string? selectedAccountId,
        StoredAgentChannel? stored)
    {
        if (!info.Installed) return (false, "本机未安装该渠道组件");
        if (!info.Implemented) return (false, "当前版本暂未接入该渠道");
        if (kind == AgentProviderKind.AntigravityViaT3)
        {
            if (!dependencyReady) return (false, "请先在设置页添加并启动 T3 Code");
            if (!hostRunning) return (false, "T3 Code 桌面版服务未启动");
            if (accounts.Length == 0) return (false, "未检测到已登录的 Antigravity 账号");
            if (string.IsNullOrWhiteSpace(selectedAccountId) ||
                !accounts.Any(a => string.Equals(a.AccountId, selectedAccountId, StringComparison.OrdinalIgnoreCase)))
                return (false, "所选 Antigravity 账号未登录或已失效");
        }
        else if (kind == AgentProviderKind.T3CodeCli)
        {
            if (!hostRunning) return (false, "T3 Code 桌面版服务未启动");
        }
        else if (info.AuthState == AgentAuthState.LoggedOut)
        {
            return (false, "尚未登录账号");
        }

        if (stored?.VerifiedOk == false)
            return (false, stored.VerifiedReason ?? "上次验证未通过，请重新点击「验证」");

        if (models.Length == 0)
            return (false, "尚未配置可用模型，请展开添加或获取模型");

        if (kind is AgentProviderKind.T3CodeCli or AgentProviderKind.AntigravityViaT3)
        {
            if (models.Any(m => m.Verified || m.LastVerifiedOk == true))
                return (true, null);
            return (false, "模型尚未验证，请点击「验证」确认真实可用性");
        }

        if (kind == AgentProviderKind.CodexAppServer && info.AuthState != AgentAuthState.LoggedIn)
            return (false, "尚未登录 Codex 账号");

        if (models.Any(m => m.Verified || m.LastVerifiedOk == true))
            return (true, null);

        return (false, "模型尚未通过验证，请点击「验证」测试");
    }

    private static AgentModelInfo[] ApplyUserConfirmedCatalog(
        string channelId,
        AgentModelInfo[] models,
        AgentConfirmedCatalogModel[] confirmedEntries)
    {
        if (models.Length == 0 || confirmedEntries.Length == 0)
            return models;
        string cleanChannel = channelId.Trim().ToLowerInvariant();
        var result = new AgentModelInfo[models.Length];
        for (int i = 0; i < models.Length; i++)
        {
            AgentModelInfo m = models[i];
            if (!m.Verified)
            {
                // Strictly require exact (channelId, accountId, modelSlug) triple match — ZERO bare-slug cross-account inheritance!
                string? accountId;
                string? modelSlug;
                if (string.Equals(cleanChannel, "t3-code", StringComparison.Ordinal))
                {
                    (accountId, modelSlug) = T3CodeAdapter.ParseCompositeModel(null, m.ModelId);
                }
                else
                {
                    accountId = string.IsNullOrWhiteSpace(m.ProviderLabel) ? null : m.ProviderLabel.Trim();
                    modelSlug = m.ModelId.Contains("::", StringComparison.Ordinal) ? null : m.ModelId.Trim();
                }

                if (!string.IsNullOrWhiteSpace(accountId) &&
                    !string.IsNullOrWhiteSpace(modelSlug) &&
                    T3CodeAdapter.HasExactTriple(confirmedEntries, cleanChannel, accountId, modelSlug))
                {
                    result[i] = m with
                    {
                        Verified = false,
                        UserConfirmed = true,
                        Source = "catalog-confirmed",
                        Description = null,
                    };
                    continue;
                }
            }
            result[i] = m;
        }
        return result;
    }

    private static string? ComputeT3ModelsSource(AgentModelInfo[] models) =>
        models.Any(m => m.Verified) ? "t3-thread-observed"
        : models.Any(m => string.Equals(m.Source, "manual-model", StringComparison.Ordinal)) ? "manual-model"
        : models.Any(m => m.UserConfirmed) ? "catalog-confirmed"
        : models.Length > 0 ? "catalog-unverified"
        : null;

    private AgentConfirmedCatalogModel[] GetConfirmedModels(string channelId) =>
        _registry?.Get(channelId)?.ConfirmedModels ?? [];

    private string? GetManualModelId(string channelId) =>
        _registry?.Get(channelId)?.ManualModelId;

    private static string ComputeChannelStatus(
        AgentProviderKind kind,
        AgentProviderInfo info,
        bool hostRunning,
        bool dependencyReady,
        AgentAccountOption[] accounts,
        AgentModelInfo[] models,
        string? selectedAccountId,
        StoredAgentChannel? stored = null)
    {
        if (!info.Installed) return "not_installed";
        if (!info.Implemented) return "not_implemented";
        if (stored?.VerifiedOk == false) return "unavailable";
        if (kind == AgentProviderKind.AntigravityViaT3)
        {
            if (!dependencyReady) return "dependency_missing";
            if (!hostRunning) return "not_running";
            if (accounts.Length == 0) return "logged_out";
            if (string.IsNullOrWhiteSpace(selectedAccountId) ||
                !accounts.Any(a => string.Equals(a.AccountId, selectedAccountId, StringComparison.OrdinalIgnoreCase)))
                return "logged_out";
            if (models.Any(m => m.Verified || m.LastVerifiedOk == true)) return "ready";
            return "unavailable";
        }
        if (kind == AgentProviderKind.T3CodeCli)
        {
            if (!hostRunning) return "not_running";
            if (models.Any(m => m.Verified || m.LastVerifiedOk == true)) return "ready";
            return "unavailable";
        }
        if (kind == AgentProviderKind.DshHeadless)
        {
            return models.Any(m => m.Verified || m.LastVerifiedOk == true) ? "ready" : "unavailable";
        }
        if (kind == AgentProviderKind.CodexAppServer)
        {
            if (info.AuthState == AgentAuthState.LoggedOut) return "logged_out";
            if (info.AuthState != AgentAuthState.LoggedIn) return "auth_unknown";
            // I1: Codex requires live non-empty `model/list` to be considered ready.
            return models.Any(m => m.Verified || m.LastVerifiedOk == true) ? "ready" : "auth_unknown";
        }
        if (kind == AgentProviderKind.OpenCodeAcp)
        {
            if (info.AuthState == AgentAuthState.LoggedOut) return "logged_out";
            // OpenCode does not expose a zero-quota auth probe; a successful `opencode models`
            // discovery is the live readiness signal for the configured local providers.
            return models.Any(m => m.Verified || m.LastVerifiedOk == true) ? "ready" : "auth_unknown";
        }
        return info.AuthState switch
        {
            AgentAuthState.LoggedIn => "ready",
            AgentAuthState.LoggedOut => "logged_out",
            _ => "auth_unknown",
        };
    }

    private static string? ResolveProjectDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            string full = Path.GetFullPath(path.Trim());
            if (Directory.Exists(full)) return full;
            string? dir = Path.GetDirectoryName(full);
            return !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) ? dir : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Unified fail-closed readiness gate executed before creating sessions, switching channel/model, or dispatching turns.
    /// Verifies registry enabled state, dependency, live probe status, account validity, and live verified (or T3 user-confirmed) model.
    /// Returns the authoritative channel record AND the exact validated model ID to persist/execute.
    /// </summary>
    private async Task<(AgentChannelRecord Channel, string ResolvedModelId)> ValidateChannelReadyForExecutionAsync(
        IAgentAdapter adapter,
        string projectRoot,
        string? requestedModelId,
        CancellationToken ct)
    {
        if (!adapter.IsImplemented)
        {
            throw new BackendException(
                "agent-not-implemented",
                $"{adapter.DisplayName} 渠道尚未实现，无法执行回合。");
        }

        if (_registry is not null)
        {
            StoredAgentChannel? regRow = _registry.Get(adapter.ProviderId);
            if (regRow is not null && (!regRow.Added || !regRow.Enabled))
            {
                throw new BackendException(
                    "agent-channel-disabled",
                    $"{regRow.DisplayName} 渠道未在设置页添加并启用，请先在「设置 → 本地 Agent 渠道」启用。");
            }
            if (adapter.Kind == AgentProviderKind.AntigravityViaT3)
            {
                StoredAgentChannel? t3Row = _registry.Get("t3-code");
                if (t3Row is null || !t3Row.Added || !t3Row.Enabled)
                {
                    throw new BackendException(
                        "agent-dependency-missing",
                        "Antigravity 依赖 T3 Code 渠道：请先在「设置 → 本地 Agent 渠道」添加并启用 T3 Code。");
                }
            }
        }

        // Additional adapter implementations validate against their own live detection and model enumeration.
        bool isBuiltIn = adapter is T3CodeAdapter or AntigravityAdapter or DshAdapter or CodexAdapter or OpenCodeAdapter or ClaudeCodeAdapter;
        if (!isBuiltIn)
        {
            AgentProviderInfo probeInfo = await adapter.DetectAsync(ct).ConfigureAwait(false);
            AgentModelListResult probeModels = await adapter.ListModelsAsync(ct).ConfigureAwait(false);
            string probeStatus = ComputeChannelStatus(adapter.Kind, probeInfo, hostRunning: true, dependencyReady: true, [], probeModels.Models, null);
            if (!probeInfo.Installed)
                throw new BackendException("agent-not-installed", $"{adapter.DisplayName} 未安装，无法发送。");
            if (probeStatus is not ("ready" or "catalog_confirmed"))
                throw new BackendException("agent-auth-unverified", $"{adapter.DisplayName} 当前状态为 {probeStatus}，未就绪，已拒绝。");
            string probeModel = !string.IsNullOrWhiteSpace(requestedModelId)
                ? requestedModelId.Trim()
                : (probeModels.Models.FirstOrDefault(m => m.Verified || m.UserConfirmed)?.ModelId ?? string.Empty);
            if (adapter.Kind is AgentProviderKind.T3CodeCli or AgentProviderKind.AntigravityViaT3 or AgentProviderKind.DshHeadless or AgentProviderKind.CodexAppServer)
            {
                bool allowConfirmed = adapter.Kind is AgentProviderKind.T3CodeCli or AgentProviderKind.AntigravityViaT3;
                AgentModelInfo? matchedModel = probeModels.Models.FirstOrDefault(m => string.Equals(m.ModelId, probeModel, StringComparison.OrdinalIgnoreCase));
                if (matchedModel is null || !(matchedModel.Verified || (allowConfirmed && matchedModel.UserConfirmed)))
                    throw new BackendException("agent-model-unverified", $"模型 '{probeModel}' 不在 {adapter.DisplayName} 的可用模型列表中，已拒绝。");
                probeModel = matchedModel.ModelId;
            }
            return (new AgentChannelRecord(
                adapter.ProviderId, adapter.Kind, adapter.DisplayName, true, true, false, null, probeModel,
                probeStatus, probeInfo.Version, "installed", probeInfo.ExecutablePath, probeInfo.AuthState, true, true, true, null, true,
                probeModels.Models, [], probeInfo.Warnings, adapter.PermissionModeSupport, probeInfo.LoginCommandHint, probeInfo.InstallCommandHint,
                DateTimeOffset.UtcNow, probeInfo.Capabilities.SupportsCancel), probeModel);
        }

        AgentChannelProbeResult probed = await ProbeChannelAsync(
            new AgentChannelProbeRequest(adapter.ProviderId, AccountId: null, ProjectPath: projectRoot), ct).ConfigureAwait(false);
        AgentChannelRecord ch = probed.Channel;

        if (!ch.Installed)
            throw new BackendException("agent-not-installed", $"{ch.DisplayName} 未在本机安装，无法发送。");
        if (!ch.DependencyReady)
            throw new BackendException("agent-dependency-missing", $"{ch.DisplayName} 缺少前置依赖（{ch.DependencyChannelId} 未添加或未运行）。");
        if (!ch.HostRunning)
            throw new BackendException("t3-server-not-running", $"{ch.DisplayName} 桌面宿主服务未运行，请先启动后重试。", retryable: true);

        bool isT3Family = adapter.Kind is AgentProviderKind.T3CodeCli or AgentProviderKind.AntigravityViaT3;
        bool statusAllowed = ch.Available || ch.Status == "ready";
        if (!statusAllowed)
        {
            string reason = ch.UnavailableReason ?? ch.Warnings.FirstOrDefault() ?? $"{ch.DisplayName} 当前不可用，请先在设置页验证。";
            string code = ch.Status switch
            {
                "logged_out" => "agent-not-logged-in",
                "auth_unknown" => "agent-auth-unverified",
                "not_running" => "t3-server-not-running",
                "dependency_missing" => "agent-dependency-missing",
                _ => "agent-channel-not-ready",
            };
            throw new BackendException(code, reason);
        }

        if (adapter.Kind == AgentProviderKind.AntigravityViaT3)
        {
            if (string.IsNullOrWhiteSpace(ch.AccountId) ||
                !ch.Accounts.Any(a => string.Equals(a.AccountId, ch.AccountId, StringComparison.OrdinalIgnoreCase)))
            {
                throw new BackendException("antigravity-account-unavailable", "Antigravity 未绑定有效的已登录账号，请在设置页重新选择。");
            }
        }

        string resolvedModel = (requestedModelId ?? string.Empty).Trim();
        // Enforce live verified (or user-verified) model check for all structured-model channels.
        if (adapter.Kind is AgentProviderKind.T3CodeCli or AgentProviderKind.AntigravityViaT3 or AgentProviderKind.DshHeadless
            or AgentProviderKind.CodexAppServer or AgentProviderKind.OpenCodeAcp)
        {
            if (string.IsNullOrWhiteSpace(resolvedModel))
            {
                AgentModelInfo? fallback = ch.Models.FirstOrDefault(m =>
                    !string.IsNullOrWhiteSpace(ch.DefaultModelId) &&
                    string.Equals(m.ModelId, ch.DefaultModelId, StringComparison.OrdinalIgnoreCase) &&
                    (m.Verified || m.LastVerifiedOk == true))
                    ?? ch.Models.FirstOrDefault(m => (m.Verified || m.LastVerifiedOk == true) && m.IsDefault)
                    ?? ch.Models.FirstOrDefault(m => m.Verified || m.LastVerifiedOk == true);
                resolvedModel = fallback?.ModelId ?? string.Empty;
            }

            if (string.IsNullOrWhiteSpace(resolvedModel))
                throw new BackendException("agent-model-missing", $"{ch.DisplayName} 尚未选择有效模型，无法发送。");

            AgentModelInfo? matched = ch.Models.FirstOrDefault(m =>
                string.Equals(m.ModelId, resolvedModel, StringComparison.OrdinalIgnoreCase));
            bool modelAllowed = matched is not null && (matched.Verified || matched.LastVerifiedOk == true || (isT3Family && matched.UserConfirmed));
            if (!modelAllowed)
            {
                throw new BackendException(
                    "agent-model-unverified",
                    $"模型 '{resolvedModel}' 尚未通过可用性验证，请先在设置页点击「验证」。");
            }
            resolvedModel = matched!.ModelId;
        }

        return (ch, resolvedModel);
    }

    private AgentChannelRegistryStore RequireRegistry() =>
        _registry ?? throw new BackendException("agent-registry-unavailable", "Agent channel registry store is not initialized.");

    private static string ChannelKindSlug(AgentProviderKind kind) => kind switch
    {
        AgentProviderKind.OpenCodeAcp => "opencode-acp",
        AgentProviderKind.CodexAppServer => "codex-app-server",
        AgentProviderKind.ClaudeCodeCli => "claude-cli",
        AgentProviderKind.T3CodeCli => "t3-code",
        AgentProviderKind.AntigravityViaT3 => "antigravity-t3",
        AgentProviderKind.DshHeadless => "dsh-headless",
        _ => kind.ToString(),
    };

    public async Task<AgentSession[]> ListSessionsAsync(string manifestPath, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = NormalizeManifestPath(manifestPath);
        AgentSession[] sessions = await WithProjectAsync(normalized, project => project.ListAgentSessions(), ct).ConfigureAwait(false);
        foreach (AgentSession s in sessions)
            _verifiedSessions[new SessionKey(normalized, s.SessionId)] = 0;
        return sessions;
    }

    public async Task<AgentSession> CreateSessionAsync(AgentCreateSessionRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        IAgentAdapter adapter = RequireAdapter(request.ChannelId);
        if (!adapter.IsImplemented)
        {
            throw new BackendException(
                "agent-not-implemented",
                $"{adapter.DisplayName} 渠道尚未实现，无法创建会话。");
        }

        string permissionMode = AgentPermissionModes.Normalize(request.PermissionMode);
        if (adapter.PermissionModeSupport is { } support && !support.Supports(permissionMode))
        {
            throw new BackendException(
                "agent-mode-unsupported",
                $"{adapter.DisplayName} 不支持 {permissionMode} 权限模式：{support.AskNote ?? "请选择其他模式。"}");
        }

        string normalized = NormalizeManifestPath(request.ManifestPath);
        string projectRoot = Path.GetDirectoryName(normalized)
            ?? throw new BackendException("invalid-payload", "Could not resolve project root directory.");

        (_, string resolvedModel) = await ValidateChannelReadyForExecutionAsync(adapter, projectRoot, request.ModelId, ct).ConfigureAwait(false);
        await ValidateModelIfSupportedAsync(adapter, resolvedModel, ct).ConfigureAwait(false);

        string title = string.IsNullOrWhiteSpace(request.Title)
            ? $"{adapter.DisplayName} 会话"
            : request.Title.Trim();
        string channelKind = ChannelKindSlug(adapter.Kind);
        string channelDisplayName = _registry?.Get(adapter.ProviderId)?.DisplayName ?? adapter.DisplayName;

        AgentSession created = await WithProjectAsync(
            normalized,
            project => project.CreateAgentSession(
                title,
                request.CanvasId,
                adapter.ProviderId,
                channelKind,
                channelDisplayName,
                resolvedModel,
                permissionMode),
            ct).ConfigureAwait(false);
        _verifiedSessions[new SessionKey(normalized, created.SessionId)] = 0;
        return created;
    }

    /// <summary>Persists a permission-mode (and optional model) change; the next turn re-opens the runtime so the new sandbox policy takes effect.</summary>
    public async Task<AgentSession> UpdateSessionModeAsync(AgentUpdateSessionModeRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.SessionId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid agent session ID is required.");

        string normalized = NormalizeManifestPath(request.ManifestPath);
        string mode = AgentPermissionModes.Normalize(request.PermissionMode);
        var key = new SessionKey(normalized, request.SessionId);

        // Exclusive with SendPromptAsync: refuse while a turn is active, BEFORE touching SQLite.
        // Loop until we hold a non-null reference; a concurrent DeleteSession can remove the entry
        // between TryAdd and TryGetValue, so never dereference a possibly-null state.
        ActiveSessionState state;
        bool createdHere;
        for (int attempt = 0; ; attempt++)
        {
            var candidate = new ActiveSessionState(request.SessionId, normalized);
            if (_sessions.TryGetValue(key, out ActiveSessionState? existing))
            {
                state = existing;
                createdHere = false;
                break;
            }

            if (_sessions.TryAdd(key, candidate))
            {
                state = candidate;
                createdHere = true;
                break;
            }

            if (attempt > 16)
                throw new BackendException("agent-session-busy", "会话状态正在被并发修改，请重试。", retryable: true);
        }

        if (!state.TryAcquireTurnSlot())
        {
            // We do not own the slot: never remove the entry, another thread may be mid-turn on it.
            // An entry we created that nobody verified is cleaned up by the owner when it releases.
            throw new BackendException(
                "agent_turn_busy",
                "该会话有正在进行的回合，无法切换权限模式或模型，请等待完成或先取消。",
                retryable: true);
        }

        try
        {
            AgentSession session = await WithProjectAsync(
                normalized,
                project => project.GetAgentSession(request.SessionId)
                    ?? throw new ProjectException("agent_session_missing", "The selected agent session does not exist."),
                ct).ConfigureAwait(false);

            string targetChannelId = !string.IsNullOrWhiteSpace(request.ChannelId) ? request.ChannelId.Trim() : session.ChannelId;
            bool channelChanged = !string.Equals(targetChannelId, session.ChannelId, StringComparison.OrdinalIgnoreCase);
            IAgentAdapter adapter = RequireAdapter(targetChannelId);
            if (!adapter.IsImplemented)
            {
                throw new BackendException(
                    "agent-not-implemented",
                    $"{adapter.DisplayName} 渠道尚未实现，无法切换。");
            }
            if (adapter.PermissionModeSupport is { } support && !support.Supports(mode))
            {
                // When switching channels, gracefully downgrade unsupported mode to Ask if Ask is supported.
                if (channelChanged && support.Supports(AgentPermissionModes.Ask))
                    mode = AgentPermissionModes.Ask;
                else
                    throw new BackendException(
                        "agent-mode-unsupported",
                        $"{adapter.DisplayName} 不支持 {mode} 权限模式：{NoteFor(support, mode)}");
            }

            string projectRoot = Path.GetDirectoryName(normalized)
                ?? throw new BackendException("invalid-payload", "Could not resolve project root directory.");
            string candidateModel = !string.IsNullOrWhiteSpace(request.ModelId)
                ? request.ModelId.Trim()
                : (channelChanged ? (_registry?.Get(adapter.ProviderId)?.DefaultModelId ?? string.Empty) : session.ModelId);

            // I3: Enforce unified fail-closed channel & model gate BEFORE persisting any switch into SQLite.
            (_, string resolvedModel) = await ValidateChannelReadyForExecutionAsync(adapter, projectRoot, candidateModel, ct).ConfigureAwait(false);
            await ValidateModelIfSupportedAsync(adapter, resolvedModel, ct).ConfigureAwait(false);

            string channelDisplayName = _registry?.Get(adapter.ProviderId)?.DisplayName ?? adapter.DisplayName;
            AgentSession updated = await WithProjectAsync(
                normalized,
                project => project.UpdateAgentSessionSettings(
                    request.SessionId,
                    resolvedModel,
                    mode,
                    channelId: channelChanged ? adapter.ProviderId : null,
                    channelKind: channelChanged ? ChannelKindSlug(adapter.Kind) : null,
                    channelName: channelChanged ? channelDisplayName : null,
                    clearExternalSessionId: channelChanged),
                ct).ConfigureAwait(false);
            _verifiedSessions[key] = 0;

            // Sandbox policy, channel, and model are bound at thread start, so any change drops the live runtime.
            if (channelChanged)
                _mcpAuth?.RevokeSessionGrants(request.SessionId);
            else
                _mcpAuth?.UpdateSessionMode(request.SessionId, mode);
            await state.ResetRuntimeAsync().ConfigureAwait(false);
            return updated;
        }
        finally
        {
            // While we still hold the slot, atomically remove an entry we created that was never verified
            // (session missing / validation failed), so no stray runtime state lingers.
            if (createdHere && !_verifiedSessions.ContainsKey(key))
                ((ICollection<KeyValuePair<SessionKey, ActiveSessionState>>)_sessions).Remove(new KeyValuePair<SessionKey, ActiveSessionState>(key, state));
            state.ReleaseTurnSlot();
        }
    }

    /// <summary>Validates the model against the channel's live list before persisting it (channels that cannot list skip this).</summary>
    private static async Task ValidateModelIfSupportedAsync(IAgentAdapter adapter, string? modelId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return;
        if (adapter is CodexAdapter codex)
            await codex.ValidateModelAsync(modelId, ct).ConfigureAwait(false);
    }

    private static string NoteFor(AgentPermissionModeSupport support, string mode) => mode switch
    {
        AgentPermissionModes.Plan => support.PlanNote ?? "该渠道不支持 Plan 模式。",
        AgentPermissionModes.AutoSafe => support.AutoSafeNote ?? "该渠道不支持 Auto-Safe 模式。",
        _ => support.AskNote ?? "该渠道不支持 Ask 模式。",
    };

    public async Task<AgentSessionHistory> GetSessionHistoryAsync(AgentSessionHistoryRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = NormalizeManifestPath(request.ManifestPath);
        AgentSessionHistory history = await WithProjectAsync(normalized, project => project.GetAgentSessionHistory(request.SessionId), ct).ConfigureAwait(false);
        _verifiedSessions[new SessionKey(normalized, history.Session.SessionId)] = 0;
        return history;
    }

    public async Task<bool> DeleteSessionAsync(AgentDeleteSessionRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = NormalizeManifestPath(request.ManifestPath);
        if (request.SessionId == Guid.Empty)
            return false;

        var key = new SessionKey(normalized, request.SessionId);
        // Verify ownership in the caller's project BEFORE touching runtime or DB.
        bool existsInProject = await VerifySessionInProjectAsync(key, "session-project-mismatch", "无权删除其他项目的会话。", ct).ConfigureAwait(false);
        if (!existsInProject)
            return false;

        AgentSession? sess = await WithProjectAsync(normalized, project => project.GetAgentSession(request.SessionId), ct).ConfigureAwait(false);
        bool nonCancellableRemote = sess is not null &&
            _adapters.TryGetValue(sess.ChannelId, out IAgentAdapter? sessAdapter) &&
            sessAdapter.Kind is AgentProviderKind.T3CodeCli or AgentProviderKind.AntigravityViaT3;

        // First handle any active turn BEFORE SQLite deletion.
        // B2: For active T3/Antigravity sessions (no remote cancel API), NEVER accept a forgeable boolean or fake local cancel.
        // Require a short-lived, single-use, (project, session, turn, digest)-bound ticket minted ONLY by Desktop native confirmation.
        if (_sessions.TryGetValue(key, out ActiveSessionState? active))
        {
            if (nonCancellableRemote && active.ActiveTurnId is Guid activeTurnId)
            {
                string ticket = (request.ForceDeleteTicket ?? string.Empty).Trim();
                string providedDigest = (request.ForceDeleteDigestSha256 ?? string.Empty).Trim();
                if (ticket.Length == 0 || providedDigest.Length == 0)
                {
                    throw new BackendException(
                        "agent-delete-active-remote-blocked",
                        "该 T3 Code / Antigravity 会话有正在远端执行的回合，官方 CLI 不支持远端中断。已阻止直接删除以避免伪造取消；如需仅删除 Apeiform 本地记录（远端任务将继续在 T3 Code 桌面端运行），必须通过桌面原生确认并核销一次性删除票据。");
                }

                if (!_pendingForceDeleteTickets.TryRemove(ticket, out IssuedForceDeleteTicket? issued))
                {
                    throw new BackendException(
                        "delete-ticket-invalid",
                        "强制删除确认票据无效、已被使用或已过期，请重新打开桌面原生确认弹窗。");
                }

                if (DateTimeOffset.UtcNow > issued.ExpiresAt)
                {
                    throw new BackendException(
                        "delete-ticket-expired",
                        "强制删除确认票据已过期（有效期 60 秒），请重新确认。");
                }

                if (!string.Equals(issued.ManifestPath, normalized, StringComparison.OrdinalIgnoreCase) ||
                    issued.SessionId != request.SessionId ||
                    issued.ActiveTurnId != activeTurnId ||
                    !string.Equals(issued.ChannelId, sess!.ChannelId, StringComparison.OrdinalIgnoreCase) ||
                    !FixedTimeEqualsAscii(issued.PlanDigestSha256, providedDigest))
                {
                    throw new BackendException(
                        "delete-ticket-mismatch",
                        "强制删除确认票据与当前项目、会话、活跃回合或计划摘要不匹配，已拒绝删除。");
                }

                string liveDigest = ComputeForceDeletePlanDigest(normalized, sess.SessionId, sess.ChannelId, activeTurnId, sess.ExternalSessionId);
                if (!FixedTimeEqualsAscii(liveDigest, issued.PlanDigestSha256))
                {
                    throw new BackendException(
                        "delete-plan-drifted",
                        "会话远端状态已在确认后变更，票据失效，请重新确认。");
                }

                await active.DetachForLocalDeleteOnlyAsync().ConfigureAwait(false);
            }
            else
            {
                await active.SealAndCancelForDeleteAsync(ct).ConfigureAwait(false);
            }
        }

        bool deleted = await WithProjectAsync(normalized, project => project.DeleteAgentSession(request.SessionId), ct)
            .ConfigureAwait(false);
        if (deleted)
        {
            _verifiedSessions.TryRemove(key, out _);
            _mcpAuth?.RevokeSessionGrants(request.SessionId);
            if (_sessions.TryRemove(key, out ActiveSessionState? removed))
            {
                if (nonCancellableRemote)
                    await removed.DisposeWithoutRemoteCancelAsync().ConfigureAwait(false);
                else
                    await removed.DisposeAsync().ConfigureAwait(false);
            }
        }
        return deleted;
    }

    public async Task<AgentSession> RenameSessionAsync(AgentRenameSessionRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.SessionId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid agent session ID is required.");
        string normalized = NormalizeManifestPath(request.ManifestPath);
        string title = RequireText(request.Title);
        AgentSession renamed = await WithProjectAsync(normalized, project => project.RenameAgentSession(request.SessionId, title), ct).ConfigureAwait(false);
        _verifiedSessions[new SessionKey(normalized, renamed.SessionId)] = 0;
        return renamed;
    }

    public async Task<AgentSendPromptResult> SendPromptAsync(
        AgentSendPromptRequest request,
        Action<string, string>? onProjectEvent = null,
        CancellationToken lifetimeToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string manifestPath = NormalizeManifestPath(request.ManifestPath);
        string prompt = RequireText(request.Prompt);
        if (request.SessionId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid agent session ID is required.");
        (string? attachedContextJson, NormalizedContextItem[] contextItems) = NormalizeAndValidateAttachedContext(request.AttachedContextJson);

        AgentSession session = await WithProjectAsync(
            manifestPath,
            project => project.GetAgentSession(request.SessionId)
                ?? throw new ProjectException("agent_session_missing", "The selected agent session does not exist."),
            lifetimeToken).ConfigureAwait(false);
        var key = new SessionKey(manifestPath, session.SessionId);
        _verifiedSessions[key] = 0;

        string targetChannelId = !string.IsNullOrWhiteSpace(request.ChannelOverride)
            ? request.ChannelOverride.Trim()
            : session.ChannelId;
        bool channelSwitched = !string.Equals(targetChannelId, session.ChannelId, StringComparison.OrdinalIgnoreCase);

        IAgentAdapter adapter = RequireAdapter(targetChannelId);
        string projectRoot = Path.GetDirectoryName(manifestPath)
            ?? throw new BackendException("invalid-payload", "Could not resolve project root directory.");

        string candidateModel = !string.IsNullOrWhiteSpace(request.ModelOverride)
            ? request.ModelOverride.Trim()
            : (channelSwitched ? (_registry?.Get(adapter.ProviderId)?.DefaultModelId ?? string.Empty) : session.ModelId);

        // Unified fail-closed gate: verify live availability, dependency, account, and actual effective model BEFORE writing messages or starting turn.
        (AgentChannelRecord verifiedChannel, string resolvedModel) = await ValidateChannelReadyForExecutionAsync(adapter, projectRoot, candidateModel, lifetimeToken).ConfigureAwait(false);

        ActiveSessionState state = _sessions.GetOrAdd(key, _ => new ActiveSessionState(session.SessionId, manifestPath));

        // Reject concurrent turns on the same session immediately before persisting any messages.
        if (!state.TryAcquireTurnSlot())
        {
            throw new BackendException(
                "agent_turn_busy",
                "该会话当前已有正在进行的回合，请等待完成或先取消后再发送。",
                retryable: true);
        }

        bool ownsTurnSlot = true;
        CancellationTokenSource? turnCts = null;
        try
        {
            turnCts = CreateTurnCancellation(lifetimeToken);
            string channelDisplayName = _registry?.Get(adapter.ProviderId)?.DisplayName ?? adapter.DisplayName;
            string effectiveModel = resolvedModel;
            string effectivePermissionMode = session.PermissionMode;
            string? effectiveExternalSessionId = session.ExternalSessionId;

            if (channelSwitched)
            {
                if (adapter.PermissionModeSupport is { } support && !support.Supports(effectivePermissionMode))
                    effectivePermissionMode = support.Supports(AgentPermissionModes.Plan) && adapter.Kind == AgentProviderKind.DshHeadless
                        ? AgentPermissionModes.Plan
                        : AgentPermissionModes.Ask;
                session = await WithProjectAsync(
                    manifestPath,
                    project => project.UpdateAgentSessionSettings(
                        session.SessionId,
                        effectiveModel,
                        effectivePermissionMode,
                        channelId: adapter.ProviderId,
                        channelKind: ChannelKindSlug(adapter.Kind),
                        channelName: channelDisplayName,
                        clearExternalSessionId: true),
                    turnCts.Token).ConfigureAwait(false);
                // Restores this channel's saved resume anchor from agent_session_channel_anchor (or null if first time).
                effectiveExternalSessionId = session.ExternalSessionId;
                await state.ResetRuntimeAsync().ConfigureAwait(false);
            }

            Guid turnId = request.TurnId is Guid tid && tid != Guid.Empty ? tid : Guid.NewGuid();
            (AgentMessage userMessage, AgentMessage assistantMessage) = await WithProjectAsync(
                manifestPath,
                project =>
                {
                    AgentMessage user = project.AppendAgentMessage(
                        session.SessionId,
                        turnId,
                        "user",
                        prompt,
                        status: "completed",
                        attachedContextJson: attachedContextJson,
                        channelId: adapter.ProviderId,
                        channelName: channelDisplayName,
                        modelId: effectiveModel);
                    AgentMessage assistant = project.AppendAgentMessage(
                        session.SessionId,
                        turnId,
                        "assistant",
                        string.Empty,
                        status: "streaming",
                        channelId: adapter.ProviderId,
                        channelName: channelDisplayName,
                        modelId: effectiveModel);
                    return (user, assistant);
                },
                turnCts.Token).ConfigureAwait(false);

            onProjectEvent?.Invoke("agent.updated", manifestPath);

            string? accountId = verifiedChannel.AccountId ?? _registry?.Get(adapter.ProviderId)?.AccountId;
            AgentModelInfo? resolvedModelInfo = verifiedChannel.Models.FirstOrDefault(m =>
                string.Equals(m.ModelId, effectiveModel, StringComparison.OrdinalIgnoreCase));
            AgentModelParamCapabilities paramCaps = verifiedChannel.ModelParamCapabilities ?? ComputeModelParamCapabilities(adapter.Kind);
            int? modelContextWindow = paramCaps.SupportsContextWindow ? resolvedModelInfo?.ContextWindow : null;
            int? modelMaxOutputTokens = paramCaps.SupportsMaxOutputTokens ? resolvedModelInfo?.MaxOutputTokens : null;
            string[]? modelInputTypes = resolvedModelInfo?.InputTypes;
            string? effectiveReasoningEffort = null;
            if (paramCaps.SupportsReasoningEffort)
            {
                string? requestedEffort = string.IsNullOrWhiteSpace(request.ReasoningEffort)
                    ? resolvedModelInfo?.DefaultReasoningEffort
                    : request.ReasoningEffort.Trim().ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(requestedEffort))
                {
                    if (resolvedModelInfo?.ReasoningEfforts is { Length: > 0 } allowedEfforts &&
                        !allowedEfforts.Contains(requestedEffort, StringComparer.OrdinalIgnoreCase))
                    {
                        requestedEffort = allowedEfforts[0];
                    }
                    effectiveReasoningEffort = requestedEffort;
                }
            }

            string effectivePrompt = BuildEffectivePrompt(prompt, contextItems, modelContextWindow, modelMaxOutputTokens);
            string[] attachedImages = ResolveAttachedImagePaths(projectRoot, contextItems, paramCaps.SupportsImageInput, modelInputTypes);

            // Transfer ownership of turnSlot and turnCts to RunTurnAsync.
            CancellationTokenSource ownedCts = turnCts;
            turnCts = null;
            ownsTurnSlot = false;

            Task<AgentSendPromptResult> turnTask = RunTurnAsync(
                state,
                adapter,
                manifestPath,
                projectRoot,
                session.SessionId,
                effectiveExternalSessionId,
                effectivePermissionMode,
                accountId,
                turnId,
                userMessage.MessageId,
                assistantMessage.MessageId,
                effectiveModel,
                effectivePrompt,
                effectiveReasoningEffort,
                modelContextWindow,
                modelMaxOutputTokens,
                modelInputTypes,
                attachedImages,
                ownedCts,
                onProjectEvent);

            if (request.WaitForCompletion)
                return await turnTask.ConfigureAwait(false);

            _ = ObserveBackgroundTurnAsync(turnTask);
            return new AgentSendPromptResult(
                session.SessionId,
                turnId,
                userMessage.MessageId,
                assistantMessage.MessageId,
                Status: "streaming",
                ContentMarkdown: string.Empty,
                ThinkingText: null,
                Events: []);
        }
        finally
        {
            turnCts?.Dispose();
            if (ownsTurnSlot)
                state.ReleaseTurnSlot();
        }
    }

    public async Task<bool> CancelTurnAsync(AgentCancelTurnRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = NormalizeManifestPath(request.ManifestPath);
        if (request.SessionId == Guid.Empty)
            return false;
        var key = new SessionKey(normalized, request.SessionId);
        bool existsInProject = await VerifySessionInProjectAsync(key, "session-project-mismatch", "无权取消其他项目的会话回合。", ct).ConfigureAwait(false);
        if (!existsInProject)
            return false;
        if (!_sessions.TryGetValue(key, out ActiveSessionState? state))
            return false;
        AgentSession? sess = await WithProjectAsync(normalized, project => project.GetAgentSession(request.SessionId), ct).ConfigureAwait(false);
        if (sess is not null && _adapters.TryGetValue(sess.ChannelId, out IAgentAdapter? activeAdapter) &&
            activeAdapter.Kind is AgentProviderKind.T3CodeCli or AgentProviderKind.AntigravityViaT3)
        {
            // Never fake local cancellation when the official remote CLI has no interrupt/cancel command.
            throw new BackendException(
                "agent-cancel-unsupported",
                "T3 Code / Antigravity 官方 CLI（v0.1.18）未提供远端中断接口，无法中止已在桌面端执行的回合；请直接在 T3 Code 桌面端中止该线程。");
        }
        return await state.CancelActiveTurnAsync(request.TurnId, ct).ConfigureAwait(false);
    }

    public async Task<AgentEventBatch> PollEventsAsync(AgentPollEventsRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = NormalizeManifestPath(request.ManifestPath);
        if (request.SessionId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid agent session ID is required.");
        var key = new SessionKey(normalized, request.SessionId);
        if (_sessions.TryGetValue(key, out ActiveSessionState? active))
            return active.ReadEvents(request.AfterSequence);

        bool existsInProject = await VerifySessionInProjectAsync(key, "session-project-mismatch", "无权读取其他项目的会话事件。", ct).ConfigureAwait(false);
        if (!existsInProject)
            return new AgentEventBatch(request.SessionId, 0, Active: false, []);

        return _sessions.TryGetValue(key, out ActiveSessionState? state)
            ? state.ReadEvents(request.AfterSequence)
            : new AgentEventBatch(request.SessionId, 0, Active: false, []);
    }

    public bool RespondPermission(AgentPermissionDecisionRequest request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = NormalizeManifestPath(request.ManifestPath);
        if (request.SessionId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid agent session ID is required.");
        if (string.IsNullOrWhiteSpace(request.RequestId))
            throw new BackendException("invalid-payload", "A permission request ID is required.");
        if (string.IsNullOrWhiteSpace(request.ArgumentsSha256))
            throw new BackendException("invalid-payload", "Permission payload hash (ArgumentsSha256) is required.");
        if (!Enum.IsDefined(request.Decision))
            throw new BackendException("invalid-permission-decision", "不支持的权限决策类型，已拒绝。");

        var key = new SessionKey(normalized, request.SessionId);
        if (!_sessions.TryGetValue(key, out ActiveSessionState? state))
        {
            ActiveSessionState? owner = _sessions.Values.FirstOrDefault(s => s.HasPendingPermission(request.RequestId));
            if (owner is not null)
            {
                if (!string.Equals(owner.ManifestPath, normalized, StringComparison.OrdinalIgnoreCase))
                    throw new BackendException("permission-project-mismatch", "权限请求不属于当前项目，已拒绝。");
                throw new BackendException("permission-session-mismatch", "权限请求不属于指定会话，已拒绝。");
            }
            if (HasSessionInOtherProject(key))
                throw new BackendException("permission-project-mismatch", "权限请求不属于当前项目，已拒绝。");
            return false;
        }

        if (!state.HasPendingPermission(request.RequestId))
        {
            ActiveSessionState? owner = _sessions.Values.FirstOrDefault(s => !ReferenceEquals(s, state) && s.HasPendingPermission(request.RequestId));
            if (owner is not null)
            {
                if (!string.Equals(owner.ManifestPath, normalized, StringComparison.OrdinalIgnoreCase))
                    throw new BackendException("permission-project-mismatch", "权限请求不属于当前项目，已拒绝。");
                throw new BackendException("permission-session-mismatch", "权限请求不属于指定会话，已拒绝。");
            }
            return false;
        }

        return state.ResolvePermission(
            normalized,
            request.SessionId,
            request.RequestId,
            request.Decision,
            request.ArgumentsSha256.Trim(),
            request.OptionId);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_disposeLock)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        try
        {
            await _disposeCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        ActiveSessionState[] states = _sessions.Values.ToArray();
        _sessions.Clear();
        foreach (ActiveSessionState state in states)
            await state.DisposeAsync().ConfigureAwait(false);

        lock (_disposeLock)
        {
            _disposeCts.Dispose();
        }
        _registry?.Dispose();
    }

    public async Task<AgentCanvasHistoryResult> GetCanvasHistoryAsync(AgentCanvasHistoryRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = NormalizeManifestPath(request.ManifestPath);
        if (request.SessionId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid agent session ID is required.");
        return await WithProjectAsync(
            normalized,
            project => project.GetAgentCanvasHistory(request.SessionId, request.TurnId, request.Limit),
            ct).ConfigureAwait(false);
    }

    public async Task<AgentCanvasUndoTurnResult> UndoCanvasTurnAsync(
        AgentCanvasUndoTurnRequest request,
        Action<string, string>? onProjectEvent = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = NormalizeManifestPath(request.ManifestPath);
        if (request.SessionId == Guid.Empty || request.TurnId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid session ID and turn ID are required.");
        AgentCanvasUndoTurnResult result = await WithProjectAsync(
            normalized,
            project => project.UndoAgentCanvasTurn(request.SessionId, request.TurnId, request.ForceIfModified),
            ct).ConfigureAwait(false);
        onProjectEvent?.Invoke("canvas.saved", normalized);
        return result;
    }

    internal bool GetMcpEnabled() => _registry?.GetMcpEnabled() ?? _mcpAuth?.Enabled ?? true;

    internal bool SetMcpEnabled(bool enabled)
    {
        bool saved = _registry?.SetMcpEnabled(enabled) ?? enabled;
        _mcpAuth?.SetEnabled(saved);
        if (!saved)
            _ = ResetAllRuntimesAsync();
        return saved;
    }

    internal async Task ResetAllRuntimesAsync()
    {
        foreach (ActiveSessionState state in _sessions.Values)
            await state.ResetRuntimeAsync().ConfigureAwait(false);
    }

    internal Task<T> WithProjectDirectAsync<T>(string manifestPath, Func<ProjectStore, T> action, CancellationToken ct) =>
        WithProjectAsync(NormalizeManifestPath(manifestPath), action, ct);

    internal Task<AgentSession?> GetSessionDirectAsync(string manifestPath, Guid sessionId, CancellationToken ct) =>
        WithProjectAsync(NormalizeManifestPath(manifestPath), project => project.GetAgentSession(sessionId), ct);

    internal Guid GetActiveTurnIdOrFallback(string manifestPath, Guid sessionId)
    {
        var key = new SessionKey(NormalizeManifestPath(manifestPath), sessionId);
        if (_sessions.TryGetValue(key, out ActiveSessionState? state) && state.ActiveTurnId is Guid tid && tid != Guid.Empty)
            return tid;
        return sessionId;
    }

    internal void RecordMcpStreamEvent(string manifestPath, Guid sessionId, AgentStreamEvent evt)
    {
        string normalized = NormalizeManifestPath(manifestPath);
        var key = new SessionKey(normalized, sessionId);
        ActiveSessionState state = _sessions.GetOrAdd(key, _ => new ActiveSessionState(sessionId, normalized));
        state.RecordAndCollectEvent(evt, force: true);
    }

    internal async Task<AcpPermissionReply> RequestMcpPermissionAsync(
        string manifestPath,
        Guid sessionId,
        Guid turnId,
        AgentPermissionRequestInfo info,
        CancellationToken ct)
    {
        string normalized = NormalizeManifestPath(manifestPath);
        var key = new SessionKey(normalized, sessionId);
        ActiveSessionState state = _sessions.GetOrAdd(key, _ => new ActiveSessionState(sessionId, normalized));
        state.RecordAndCollectEvent(new AgentStreamEvent(
            0, sessionId, turnId, AgentEventKind.PermissionRequest, DateTimeOffset.UtcNow, Permission: info), force: true);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));
        AcpPermissionReply reply = await state.HandleMcpPermissionRequestAsync(info, timeoutCts.Token).ConfigureAwait(false);
        if (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested && reply.Decision == AgentPermissionDecision.Deny)
        {
            state.RecordAndCollectEvent(new AgentStreamEvent(
                0, sessionId, turnId, AgentEventKind.Status, DateTimeOffset.UtcNow,
                DeltaText: "permission_timeout",
                Permission: info,
                StopReason: "timeout"), force: true);
        }
        return reply;
    }

    public static (string? ExecutablePath, string[] PrefixArgs) ResolveMcpServerBinary()
    {
        string baseDir = AppContext.BaseDirectory;
        string exeCandidate = Path.Combine(baseDir, "Apeiform.Mcp.exe");
        if (File.Exists(exeCandidate))
            return (exeCandidate, []);
        string dllCandidate = Path.Combine(baseDir, "Apeiform.Mcp.dll");
        if (File.Exists(dllCandidate))
            return ("dotnet", [dllCandidate]);
        // Dev fallback: check sibling src/Apeiform.Mcp/bin/{Debug|Release}/net10.0/
        try
        {
            DirectoryInfo? dir = new DirectoryInfo(baseDir);
            for (int depth = 0; depth < 6 && dir is not null; depth++, dir = dir.Parent)
            {
                string srcMcp = Path.Combine(dir.FullName, "src", "Apeiform.Mcp", "bin");
                if (!Directory.Exists(srcMcp)) continue;
                foreach (string cfg in new[] { "Release", "Debug" })
                {
                    string devExe = Path.Combine(srcMcp, cfg, "net10.0", "Apeiform.Mcp.exe");
                    if (File.Exists(devExe)) return (devExe, []);
                    string devDll = Path.Combine(srcMcp, cfg, "net10.0", "Apeiform.Mcp.dll");
                    if (File.Exists(devDll)) return ("dotnet", [devDll]);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return (null, []);
    }

    public static McpChannelSupportInfo[] BuildChannelMcpSupportMatrix() =>
    [
        new("codex", "ChatGPT / Codex", Supported: true, Transport: "本机会话 stdio", StatusLabel: "已实测支持",
            Note: "通过官方本机会话注入 stdio MCP，令牌仅经内存环境变量传递（零命令行/磁盘明文），支持三种权限方式与实时工具卡。"),
        new("opencode", "OpenCode", Supported: true, Transport: "本机会话 stdio", StatusLabel: "支持本机 MCP",
            Note: "通过本机会话配置注入 Apeiform stdio 工具，令牌仅经内存环境变量传递；模型来自 OpenCode 本机模型列表。"),
        new("t3-code", "T3 Code", Supported: false, Transport: "官方 t3 CLI v0.1.18", StatusLabel: "暂不支持每会话工具接入",
            Note: "T3 Code 官方 CLI 未提供每会话 stdio MCP 注入参数，且无远端回合中断接口。"),
        new("antigravity", "Antigravity", Supported: false, Transport: "经 T3 Code 本机连接", StatusLabel: "暂不支持每会话工具接入",
            Note: "通过 T3 Code 本机连接，继承 T3 的限制（无每会话工具接入、无远端中断）。"),
        new("dsh", "DSH (DeepSeek Harness)", Supported: false, Transport: "独立本机沙箱", StatusLabel: "不支持（独立沙箱）",
            Note: "DeepSeek Harness 运行于独立沙箱，不提供 Apeiform 权限回调与每会话 Apeiform 工具注入。"),
        new("claude", "Claude Code", Supported: false, Transport: "未接入", StatusLabel: "暂未接入",
            Note: "当前版本尚未接入 Claude Code 适配器。"),
    ];

    private async Task<McpLaunchBinding?> TryBuildMcpBindingAsync(
        IAgentAdapter adapter,
        string manifestPath,
        Guid sessionId,
        string permissionMode,
        CancellationToken ct)
    {
        if (_mcpAuth is null || !_mcpAuth.Enabled || string.IsNullOrWhiteSpace(_dataDirectory))
            return null;
        if (adapter.Kind is not (AgentProviderKind.CodexAppServer or AgentProviderKind.OpenCodeAcp))
            return null;

        (string? exe, string[] prefixArgs) = ResolveMcpServerBinary();
        if (string.IsNullOrWhiteSpace(exe))
            return null;

        (string projectName, Guid? canvasId) = await WithProjectAsync(manifestPath, project =>
        {
            ProjectSnapshot snap = project.GetSnapshot();
            AgentSession? sess = project.GetAgentSession(sessionId);
            return (snap.Name, sess?.CanvasId ?? snap.Canvases.FirstOrDefault()?.CanvasId);
        }, ct).ConfigureAwait(false);

        _mcpAuth.RevokeSessionGrants(sessionId);
        (_, string compositeToken) = _mcpAuth.IssueGrant(manifestPath, projectName, sessionId, adapter.ProviderId, canvasId, permissionMode);

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["APEIFORM_MCP_TOKEN"] = compositeToken,
            ["APEIFORM_MCP_DATA_DIR"] = _dataDirectory,
        };
        return new McpLaunchBinding("apeiform", exe, prefixArgs, env);
    }

    private CancellationTokenSource CreateTurnCancellation(CancellationToken lifetimeToken)
    {
        lock (_disposeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken, _disposeCts.Token);
        }
    }

    private async Task<T> WithProjectAsync<T>(string manifestPath, Func<ProjectStore, T> action, CancellationToken ct)
    {
        string normalized = Path.GetFullPath(manifestPath);
        SemaphoreSlim gate = _projectGates.GetOrAdd(normalized, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using var project = ProjectStore.Open(normalized);
                    return action(project);
                }
                catch (ProjectException ex) when (ex.Code == "project_busy" && attempt < ProjectBusyMaxRetries)
                {
                    await Task.Delay(ProjectBusyRetryDelay, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<AgentSendPromptResult> RunTurnAsync(
        ActiveSessionState state,
        IAgentAdapter adapter,
        string manifestPath,
        string projectRoot,
        Guid sessionId,
        string? externalSessionId,
        string permissionMode,
        string? accountId,
        Guid turnId,
        Guid userMessageId,
        Guid assistantMessageId,
        string modelId,
        string prompt,
        string? reasoningEffort,
        int? contextWindow,
        int? maxOutputTokens,
        string[]? inputTypes,
        string[] attachedImagePaths,
        CancellationTokenSource turnCts,
        Action<string, string>? onProjectEvent)
    {
        var collector = new TurnCollector(turnId);
        string finalStatus = "completed";
        string? errorCode = null;
        string? errorMessage = null;

        state.BeginTurn(turnId, turnCts, collector);
        try
        {
            try
            {
                using (turnCts)
                {
                    // A live runtime opened with a different model cannot serve this turn (model binds at thread start).
                    IAgentRuntimeSession? existing = state.Runtime;
                    // A channel that reports ModelId == null has no model binding (e.g. opencode ACP); never treat
                    // that as a mismatch or every turn would rebuild the session and drop multi-turn context.
                    bool modelMismatch = existing?.ModelId is not null &&
                        !string.IsNullOrWhiteSpace(modelId) &&
                        !string.Equals(existing.ModelId, modelId, StringComparison.OrdinalIgnoreCase);
                    bool requiresFreshSessionForOptions = attachedImagePaths.Length > 0 || !string.IsNullOrWhiteSpace(reasoningEffort);
                    if (state.Runtime is null || !state.Runtime.IsRunning || modelMismatch || requiresFreshSessionForOptions)
                    {
                        await state.ResetRuntimeAsync().ConfigureAwait(false);
                        McpLaunchBinding? mcpBinding = await TryBuildMcpBindingAsync(
                            adapter, manifestPath, sessionId, permissionMode, turnCts.Token).ConfigureAwait(false);
                        IAgentRuntimeSession runtime = await adapter.OpenSessionAsync(
                            projectRoot,
                            modelId,
                            state.HandleStreamEventAsync,
                            state.HandlePermissionRequestAsync,
                            new AgentSessionOpenOptions(
                                externalSessionId,
                                permissionMode,
                                accountId,
                                GetConfirmedModels(adapter.ProviderId),
                                mcpBinding,
                                GetManualModelId(adapter.ProviderId),
                                reasoningEffort,
                                contextWindow,
                                maxOutputTokens,
                                inputTypes,
                                AllowUnverifiedProbe: false,
                                AttachedImagePaths: attachedImagePaths),
                            turnCts.Token).ConfigureAwait(false);

                        // Guard against DisposeAsync racing with handshake: never orphan a newly spawned subprocess.
                        await state.SetRuntimeOrDisposeAsync(runtime, () => _disposed).ConfigureAwait(false);

                        if (!string.IsNullOrWhiteSpace(runtime.ExternalSessionId))
                        {
                            try
                            {
                                await WithProjectAsync(
                                    manifestPath,
                                    project =>
                                    {
                                        project.UpdateAgentSessionExternalId(sessionId, runtime.ExternalSessionId, adapter.ProviderId);
                                        return true;
                                    },
                                    turnCts.Token).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                Trace.WriteLine($"Failed to persist external_session_id for session {sessionId}: {ex.GetType().Name} - {ex.Message}");
                            }
                        }
                    }

                    string stopReason = await state.Runtime!.SendPromptAsync(sessionId, turnId, prompt, turnCts.Token)
                        .ConfigureAwait(false);
                    if (string.Equals(stopReason, "cancelled", StringComparison.OrdinalIgnoreCase))
                    {
                        finalStatus = "cancelled";
                    }
                    else if (string.Equals(stopReason, "waiting", StringComparison.OrdinalIgnoreCase))
                    {
                        finalStatus = "waiting";
                        errorCode = "t3-waiting-for-input";
                        errorMessage = "T3 Code 线程正在等待桌面端交互确认或审批，本回合未完成；请先在 T3 Code 桌面端处理。";
                    }
                    else if (stopReason.StartsWith("partial:", StringComparison.OrdinalIgnoreCase))
                    {
                        // Non-zero exit with partial streamed text: preserve text, record explicit partial failure (never Completed).
                        string rest = stopReason["partial:".Length..];
                        int sep = rest.IndexOf(':');
                        finalStatus = "partial";
                        errorCode = sep > 0 ? rest[..sep] : "agent-partial-failure";
                        errorMessage = sep > 0 && sep + 1 < rest.Length ? rest[(sep + 1)..] : "子进程非零退出，仅回收了部分输出。";
                    }

                    // Channels like T3 Code and DSH assign externalSessionId during the first SendPromptAsync turn.
                    if (!string.IsNullOrWhiteSpace(state.Runtime.ExternalSessionId) &&
                        !string.Equals(state.Runtime.ExternalSessionId, externalSessionId, StringComparison.Ordinal))
                    {
                        try
                        {
                            string latestExternalId = state.Runtime.ExternalSessionId;
                            await WithProjectAsync(
                                manifestPath,
                                project =>
                                {
                                    project.UpdateAgentSessionExternalId(sessionId, latestExternalId, adapter.ProviderId);
                                    return true;
                                },
                                CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            Trace.WriteLine($"Failed to persist post-turn external_session_id for session {sessionId}: {ex.GetType().Name} - {ex.Message}");
                        }
                    }
                }
            }
            catch (ObjectDisposedException) when (_disposed || state.IsDisposed)
            {
                finalStatus = "cancelled";
                errorCode = "agent-service-disposed";
                errorMessage = "后台服务已停止，当前 Agent 回合已中止。";
                await state.ResetRuntimeAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (state.IsDetachedForLocalDelete)
            {
                // B2: Local record was explicitly detached/deleted without stopping remote T3 task.
                // NEVER write or emit a fake "cancelled" status!
                finalStatus = "detached_local_only";
                errorCode = "agent-local-record-deleted";
                errorMessage = "仅删除了 Apeiform 本地会话记录，远端任务未停止。";
                await state.ResetRuntimeAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (turnCts.IsCancellationRequested)
            {
                finalStatus = "cancelled";
                errorCode = "agent-cancelled";
                errorMessage = "当前 Agent 回合已取消。";
                // Drop the runtime so trailing deltas from the interrupted turn cannot leak into the next one.
                await state.ResetRuntimeAsync().ConfigureAwait(false);
                state.RecordAndCollectEvent(new AgentStreamEvent(
                    0, sessionId, turnId, AgentEventKind.Status, DateTimeOffset.UtcNow, DeltaText: "cancelled"), force: true);
            }
            catch (BackendException ex)
            {
                finalStatus = "error";
                errorCode = ex.Code;
                errorMessage = ex.Message;
                await state.ResetRuntimeAsync().ConfigureAwait(false);
                if (!collector.ErrorEventEmitted)
                {
                    state.RecordAndCollectEvent(new AgentStreamEvent(
                        0, sessionId, turnId, AgentEventKind.Error, DateTimeOffset.UtcNow,
                        ErrorCode: ex.Code, ErrorMessage: ex.Message), force: true);
                }
            }
            catch (Exception ex)
            {
                finalStatus = "error";
                errorCode = "agent-internal-error";
                errorMessage = AgentProcessLauncher.RedactSecrets(ex.Message);
                await state.ResetRuntimeAsync().ConfigureAwait(false);
                if (!collector.ErrorEventEmitted)
                {
                    state.RecordAndCollectEvent(new AgentStreamEvent(
                        0, sessionId, turnId, AgentEventKind.Error, DateTimeOffset.UtcNow,
                        ErrorCode: errorCode, ErrorMessage: errorMessage), force: true);
                }
            }

            // Seal runtime events and deny lingering permissions BEFORE DB writeback,
            // while keeping Active=true until final SQLite persistence finishes (prevents read-before-write race).
            state.SealTurnEvents(turnId);

            (string finalContent, string? finalThinking, _) = collector.Snapshot();

            // Skip DB writeback if local session was explicitly detached for deletion (never write fake cancelled).
            if (finalStatus != "detached_local_only")
            {
                try
                {
                    await WithProjectAsync(
                        manifestPath,
                        project =>
                        {
                            project.UpdateAgentMessage(assistantMessageId, finalContent, finalStatus, finalThinking, errorCode, errorMessage);
                            return true;
                        },
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    string persistError = $"回合结果写入项目数据库失败：{AgentProcessLauncher.RedactSecrets(ex.Message)}";
                    Trace.WriteLine($"AgentSessionManager writeback failure for session {sessionId}: {ex.GetType().Name} - {ex.Message}");
                    state.RecordAndCollectEvent(new AgentStreamEvent(
                        0, sessionId, turnId, AgentEventKind.Error, DateTimeOffset.UtcNow,
                        ErrorCode: "agent-persist-failed", ErrorMessage: persistError), force: true);
                    if (finalStatus == "completed")
                    {
                        finalStatus = "error";
                        errorCode = "agent-persist-failed";
                        errorMessage = persistError;
                    }
                    else if (string.IsNullOrWhiteSpace(errorMessage))
                    {
                        errorMessage = persistError;
                    }
                }
            }

            onProjectEvent?.Invoke("agent.updated", manifestPath);

            (_, _, AgentStreamEvent[] eventSnapshot) = collector.Snapshot();
            return new AgentSendPromptResult(
                sessionId,
                turnId,
                userMessageId,
                assistantMessageId,
                finalStatus,
                finalContent,
                finalThinking,
                eventSnapshot,
                errorCode,
                errorMessage);
        }
        finally
        {
            state.EndTurn(turnId);
            state.ReleaseTurnSlot();
        }
    }

    private static async Task ObserveBackgroundTurnAsync(Task<AgentSendPromptResult> turnTask)
    {
        try
        {
            await turnTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Background agent turn ended with unhandled exception: {ex.GetType().Name}");
        }
    }

    private IAgentAdapter RequireAdapter(string providerId)
    {
        string key = RequireText(providerId).Trim();
        if (_adapters.TryGetValue(key, out IAgentAdapter? adapter))
            return adapter;
        throw new BackendException("unknown-agent-provider", $"Unknown agent provider '{key}'.");
    }

    private static string RequireText(string value) =>
        !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new BackendException("invalid-payload", "A required text parameter is empty.");

    private static string NormalizeManifestPath(string manifestPath)
    {
        string raw = RequireText(manifestPath).Trim();
        try
        {
            return Path.GetFullPath(raw);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new BackendException("invalid-payload", "The project manifest path is invalid.");
        }
    }

    private async Task<bool> VerifySessionInProjectAsync(SessionKey key, string mismatchCode, string mismatchMessage, CancellationToken ct)
    {
        if (_sessions.ContainsKey(key) || _verifiedSessions.ContainsKey(key))
            return true;

        bool foundInCallerProject = await WithProjectAsync(
            key.ManifestPath,
            project => project.GetAgentSession(key.SessionId) is not null,
            ct).ConfigureAwait(false);
        if (foundInCallerProject)
        {
            _verifiedSessions[key] = 0;
            return true;
        }

        if (HasSessionInOtherProject(key))
            throw new BackendException(mismatchCode, mismatchMessage);

        return false;
    }

    private bool HasSessionInOtherProject(SessionKey callerKey)
    {
        foreach (SessionKey k in _sessions.Keys)
        {
            if (k.SessionId == callerKey.SessionId && !string.Equals(k.ManifestPath, callerKey.ManifestPath, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        foreach (SessionKey k in _verifiedSessions.Keys)
        {
            if (k.SessionId == callerKey.SessionId && !string.Equals(k.ManifestPath, callerKey.ManifestPath, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private readonly struct SessionKey(string manifestPath, Guid sessionId) : IEquatable<SessionKey>
    {
        public string ManifestPath { get; } = manifestPath;
        public Guid SessionId { get; } = sessionId;

        public bool Equals(SessionKey other) =>
            SessionId == other.SessionId &&
            string.Equals(ManifestPath, other.ManifestPath, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is SessionKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(ManifestPath), SessionId);
    }

    internal sealed record NormalizedContextItem(string NodeId, string Kind, string Title, string Summary);

    internal static (string? NormalizedJson, NormalizedContextItem[] Items) NormalizeAndValidateAttachedContext(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return (null, []);

        string trimmed = rawJson.Trim();
        if (Encoding.UTF8.GetByteCount(trimmed) > MaxAttachedContextUtf8Bytes)
            throw new BackendException("invalid-payload", "附带画布上下文超出 16 KB（UTF-8）大小限制。");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(trimmed, new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (JsonException)
        {
            throw new BackendException("invalid-payload", "附带画布上下文必须是合法的 JSON 数组。");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new BackendException("invalid-payload", "附带画布上下文必须是 JSON 数组。");

            int count = doc.RootElement.GetArrayLength();
            if (count == 0)
                return (null, []);
            if (count > MaxAttachedContextItems)
                throw new BackendException("invalid-payload", $"单次最多附带 {MaxAttachedContextItems} 个画布节点上下文。");

            var items = new List<NormalizedContextItem>(count);
            foreach (JsonElement elem in doc.RootElement.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object)
                    throw new BackendException("invalid-payload", "附带画布上下文中的每一项必须是对象。");

                string nodeId = ReadOptionalStringField(elem, "nodeId", MaxAttachedNodeIdChars, stripControls: true);
                string rawKind = ReadOptionalStringField(elem, "kind", MaxAttachedKindChars * 2, stripControls: true);
                string cleanKind = TruncateAndClean(
                    AgentProcessLauncher.RedactSecrets(rawKind).Replace('[', ' ').Replace(']', ' '),
                    MaxAttachedKindChars);
                if (string.IsNullOrWhiteSpace(cleanKind))
                    cleanKind = "node";

                string rawTitle = ReadOptionalStringField(elem, "title", MaxAttachedTitleChars * 4, stripControls: false);
                string cleanTitle = TruncateAndClean(AgentProcessLauncher.RedactSecrets(rawTitle), MaxAttachedTitleChars);

                string rawSummary = ReadOptionalStringField(elem, "summary", MaxAttachedSummaryChars * 4, stripControls: false);
                string cleanSummary = TruncateAndClean(AgentProcessLauncher.RedactSecrets(rawSummary), MaxAttachedSummaryChars);

                items.Add(new NormalizedContextItem(nodeId, cleanKind, cleanTitle, cleanSummary));
            }

            string normalizedJson = JsonSerializer.Serialize(items, ContextJsonOptions);
            if (Encoding.UTF8.GetByteCount(normalizedJson) > MaxAttachedContextUtf8Bytes)
                throw new BackendException("invalid-payload", "规范化后的画布上下文超出 16 KB（UTF-8）大小限制。");

            return (normalizedJson, [.. items]);
        }
    }

    private static string ReadOptionalStringField(JsonElement obj, string propName, int hardInputCap, bool stripControls)
    {
        if (!obj.TryGetProperty(propName, out JsonElement val) || val.ValueKind == JsonValueKind.Null)
            return string.Empty;
        if (val.ValueKind != JsonValueKind.String)
            throw new BackendException("invalid-payload", $"附带上下文的字段 '{propName}' 必须是字符串。");
        string s = val.GetString() ?? string.Empty;
        if (s.Length > hardInputCap)
            s = s[..hardInputCap];
        if (stripControls)
            s = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return s;
    }

    private static string TruncateAndClean(string value, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var sb = new StringBuilder(Math.Min(value.Length, maxChars + 4));
        bool prevWs = false;
        foreach (char ch in value)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                if (!prevWs && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevWs = true;
                }
                continue;
            }
            sb.Append(ch);
            prevWs = false;
        }
        string cleaned = sb.ToString().Trim();
        if (cleaned.Length <= maxChars)
            return cleaned;
        return maxChars > 1 ? cleaned[..(maxChars - 1)] + "…" : cleaned[..maxChars];
    }

    private static string BuildEffectivePrompt(
        string prompt,
        NormalizedContextItem[] items,
        int? contextWindow = null,
        int? maxOutputTokens = null)
    {
        int? maxPromptChars = null;
        if (contextWindow is int cw && cw >= 1024)
        {
            int reserveTokens = Math.Min(cw / 3, maxOutputTokens ?? Math.Min(4096, cw / 4));
            int availableTokens = Math.Max(512, cw - reserveTokens);
            maxPromptChars = (int)Math.Min(int.MaxValue, (long)availableTokens * 3);
            if (prompt.Length > maxPromptChars.Value)
            {
                throw new BackendException(
                    "agent-context-exceeded",
                    $"当前提示词长度超出该模型设定的上下文窗口（{cw} tokens），请精简提示词或在设置页调大上下文窗口。");
            }
        }

        if (items.Length == 0)
            return prompt;
        var sb = new StringBuilder();
        sb.AppendLine("[Attached Canvas Nodes]");
        int contextBudget = maxPromptChars.HasValue ? Math.Max(0, maxPromptChars.Value - prompt.Length - 64) : int.MaxValue;
        for (int i = 0; i < items.Length; i++)
        {
            NormalizedContextItem item = items[i];
            var line = new StringBuilder();
            line.Append(i + 1).Append(". [").Append(item.Kind).Append(']');
            if (!string.IsNullOrWhiteSpace(item.Title))
                line.Append(' ').Append(item.Title);
            if (!string.IsNullOrWhiteSpace(item.Summary))
                line.Append(": ").Append(item.Summary);
            if (sb.Length + line.Length + 2 > contextBudget)
                break;
            sb.AppendLine(line.ToString());
        }
        sb.AppendLine();
        sb.Append(prompt);
        return sb.ToString();
    }

    private static string[] ResolveAttachedImagePaths(
        string projectRoot,
        NormalizedContextItem[] items,
        bool channelSupportsImages,
        string[]? inputTypes)
    {
        if (!channelSupportsImages || items.Length == 0)
            return [];
        if (inputTypes is { Length: > 0 } && !inputTypes.Contains("image", StringComparer.OrdinalIgnoreCase))
            return [];

        var paths = new List<string>();
        string rootPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot)) + Path.DirectorySeparatorChar;
        foreach (NormalizedContextItem item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Summary)) continue;
            if (!item.Summary.Contains("type=image", StringComparison.OrdinalIgnoreCase)) continue;
            int idx = item.Summary.IndexOf("path=", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;
            string rest = item.Summary[(idx + 5)..];
            int comma = rest.IndexOf(',');
            string rel = (comma >= 0 ? rest[..comma] : rest).Trim();
            if (string.IsNullOrWhiteSpace(rel) || Path.IsPathRooted(rel) || rel.Contains("..", StringComparison.Ordinal))
                continue;
            try
            {
                string full = Path.GetFullPath(Path.Combine(projectRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                    paths.Add(full);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
            if (paths.Count >= 4) break;
        }
        return [.. paths];
    }

    private sealed record PendingPermission(
        string ManifestPath,
        Guid SessionId,
        string ArgumentsSha256,
        AgentPermissionOption[] Options,
        TaskCompletionSource<AcpPermissionReply> Tcs);

    private sealed class TurnCollector(Guid turnId)
    {
        private readonly object _lock = new();
        private readonly List<AgentStreamEvent> _events = [];
        private readonly StringBuilder _content = new();
        private readonly StringBuilder _thinking = new();
        private bool _errorEmitted;

        internal Guid TurnId { get; } = turnId;

        internal bool ErrorEventEmitted
        {
            get { lock (_lock) return _errorEmitted; }
        }

        internal void Add(AgentStreamEvent evt)
        {
            lock (_lock)
            {
                _events.Add(evt);
                if (evt.Kind == AgentEventKind.TextDelta && !string.IsNullOrEmpty(evt.DeltaText))
                    _content.Append(evt.DeltaText);
                else if (evt.Kind == AgentEventKind.ThinkingDelta && !string.IsNullOrEmpty(evt.DeltaText))
                    _thinking.Append(evt.DeltaText);
                else if (evt.Kind == AgentEventKind.Error)
                    _errorEmitted = true;
            }
        }

        internal (string Content, string? Thinking, AgentStreamEvent[] Events) Snapshot()
        {
            lock (_lock)
            {
                return (_content.ToString(), _thinking.Length > 0 ? _thinking.ToString() : null, [.. _events]);
            }
        }
    }

    private sealed class ActiveSessionState(Guid sessionId, string manifestPath) : IAsyncDisposable
    {
        private readonly object _sync = new();
        private readonly Queue<AgentStreamEvent> _events = new(EventBufferLimit);
        private readonly Dictionary<string, PendingPermission> _pendingPermissions = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _turnLock = new(1, 1);
        private long _sequence;
        private Guid? _activeTurnId;
        private bool _acceptingRuntimeEvents;
        private CancellationTokenSource? _activeTurnCts;
        private TurnCollector? _activeCollector;
        private bool _detachedForLocalDelete;
        private volatile bool _disposed;

        internal Guid SessionId => sessionId;

        internal string ManifestPath => manifestPath;

        internal bool IsDisposed => _disposed;

        internal bool HasActiveTurn
        {
            get { lock (_sync) return _activeTurnId is not null; }
        }

        internal Guid? ActiveTurnId
        {
            get { lock (_sync) return _activeTurnId; }
        }

        internal bool IsDetachedForLocalDelete
        {
            get { lock (_sync) return _detachedForLocalDelete; }
        }

        internal IAgentRuntimeSession? Runtime { get; private set; }

        internal bool TryAcquireTurnSlot()
        {
            if (_disposed)
                return false;
            return _turnLock.Wait(0);
        }

        internal void ReleaseTurnSlot()
        {
            try { _turnLock.Release(); }
            catch (ObjectDisposedException) { }
        }

        internal async Task SetRuntimeOrDisposeAsync(IAgentRuntimeSession runtime, Func<bool> isManagerDisposed)
        {
            bool accepted;
            lock (_sync)
            {
                accepted = !_disposed && !isManagerDisposed();
                if (accepted)
                    Runtime = runtime;
            }

            if (!accepted)
            {
                try { await runtime.CloseAsync().ConfigureAwait(false); }
                catch (Exception) { }
                try { await runtime.DisposeAsync().ConfigureAwait(false); }
                catch (Exception) { }
                throw new ObjectDisposedException(nameof(AgentSessionManager));
            }
        }

        internal void BeginTurn(Guid turnId, CancellationTokenSource cts, TurnCollector collector)
        {
            lock (_sync)
            {
                _activeTurnId = turnId;
                _acceptingRuntimeEvents = true;
                _activeTurnCts = cts;
                _activeCollector = collector;
            }
        }

        internal void SealTurnEvents(Guid turnId)
        {
            List<PendingPermission> toDeny;
            lock (_sync)
            {
                if (_activeTurnId == turnId)
                    _acceptingRuntimeEvents = false;
                toDeny = DrainPendingPermissionsLocked();
            }
            DenyPermissions(toDeny);
        }

        internal void EndTurn(Guid turnId)
        {
            List<PendingPermission> toDeny;
            lock (_sync)
            {
                if (_activeTurnId == turnId)
                {
                    _activeTurnId = null;
                    _acceptingRuntimeEvents = false;
                    _activeTurnCts = null;
                    _activeCollector = null;
                }
                toDeny = DrainPendingPermissionsLocked();
            }
            DenyPermissions(toDeny);
        }

        internal Task HandleStreamEventAsync(AgentStreamEvent raw)
        {
            bool isPermissionTimeout = raw.Kind == AgentEventKind.Status &&
                raw.Permission is not null &&
                (string.Equals(raw.StopReason, "timeout", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(raw.DeltaText, "permission_timeout", StringComparison.OrdinalIgnoreCase));
            RecordAndCollectEvent(raw, force: isPermissionTimeout);
            return Task.CompletedTask;
        }

        internal AgentStreamEvent? RecordAndCollectEvent(AgentStreamEvent raw, bool force = false)
        {
            TurnCollector? collector;
            AgentStreamEvent stamped;
            lock (_sync)
            {
                if (!force)
                {
                    if (!_acceptingRuntimeEvents || _activeTurnId is null)
                        return null;
                    if (raw.TurnId != Guid.Empty && raw.TurnId != _activeTurnId.Value)
                        return null;
                }

                long seq = ++_sequence;
                Guid effectiveTurn = raw.TurnId != Guid.Empty ? raw.TurnId : (_activeTurnId ?? Guid.Empty);
                stamped = raw with { Sequence = seq, SessionId = sessionId, TurnId = effectiveTurn };
                if (_events.Count >= EventBufferLimit)
                    _events.Dequeue();
                _events.Enqueue(stamped);
                collector = _activeCollector;
            }
            collector?.Add(stamped);
            return stamped;
        }

        internal AgentEventBatch ReadEvents(long afterSequence)
        {
            lock (_sync)
            {
                AgentStreamEvent[] items = _events.Where(e => e.Sequence > afterSequence).ToArray();
                return new AgentEventBatch(sessionId, _sequence, _activeTurnId is not null, items);
            }
        }

        internal bool HasPendingPermission(string requestId)
        {
            lock (_sync)
                return _pendingPermissions.ContainsKey(requestId);
        }

        internal async Task<AcpPermissionReply> HandlePermissionRequestAsync(AgentPermissionRequestInfo info, CancellationToken ct)
        {
            Guid ownerSessionId = info.SessionId != Guid.Empty ? info.SessionId : sessionId;
            var tcs = new TaskCompletionSource<AcpPermissionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = new PendingPermission(manifestPath, ownerSessionId, info.ArgumentsSha256, info.Options ?? [], tcs);

            // Atomically check active turn & accepting state under _sync before registering,
            // closing the Seal/Cancel registration race completely.
            lock (_sync)
            {
                if (_disposed || !_acceptingRuntimeEvents || _activeTurnId is null)
                    return new AcpPermissionReply(AgentPermissionDecision.Deny);
                _pendingPermissions[info.RequestId] = pending;
            }

            try
            {
                using CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetResult(new AcpPermissionReply(AgentPermissionDecision.Deny)));
                return await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                lock (_sync)
                {
                    if (_pendingPermissions.TryGetValue(info.RequestId, out PendingPermission? current) && ReferenceEquals(current, pending))
                        _pendingPermissions.Remove(info.RequestId);
                }
            }
        }

        internal async Task<AcpPermissionReply> HandleMcpPermissionRequestAsync(AgentPermissionRequestInfo info, CancellationToken ct)
        {
            Guid ownerSessionId = info.SessionId != Guid.Empty ? info.SessionId : sessionId;
            var tcs = new TaskCompletionSource<AcpPermissionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = new PendingPermission(manifestPath, ownerSessionId, info.ArgumentsSha256, info.Options ?? [], tcs);

            lock (_sync)
            {
                if (_disposed)
                    return new AcpPermissionReply(AgentPermissionDecision.Deny);
                _pendingPermissions[info.RequestId] = pending;
            }

            try
            {
                using CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetResult(new AcpPermissionReply(AgentPermissionDecision.Deny)));
                return await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                lock (_sync)
                {
                    if (_pendingPermissions.TryGetValue(info.RequestId, out PendingPermission? current) && ReferenceEquals(current, pending))
                        _pendingPermissions.Remove(info.RequestId);
                }
            }
        }

        internal bool ResolvePermission(string callerManifestPath, Guid callerSessionId, string requestId, AgentPermissionDecision decision, string providedSha256, string? optionId)
        {
            if (!Enum.IsDefined(decision))
                throw new BackendException("invalid-permission-decision", "不支持的权限决策类型，已拒绝。");

            PendingPermission? pending;
            lock (_sync)
            {
                if (!_pendingPermissions.TryGetValue(requestId, out PendingPermission? peek))
                    return false;

                if (!string.Equals(peek.ManifestPath, callerManifestPath, StringComparison.OrdinalIgnoreCase))
                    throw new BackendException("permission-project-mismatch", "权限请求不属于当前项目，已拒绝。");

                _pendingPermissions.Remove(requestId);
                pending = peek;
            }

            if (pending.SessionId != callerSessionId)
            {
                pending.Tcs.TrySetResult(new AcpPermissionReply(AgentPermissionDecision.Deny));
                throw new BackendException("permission-session-mismatch", "权限请求不属于指定会话，已拒绝。");
            }

            if (!string.Equals(pending.ArgumentsSha256, providedSha256, StringComparison.OrdinalIgnoreCase))
            {
                pending.Tcs.TrySetResult(new AcpPermissionReply(AgentPermissionDecision.Deny));
                throw new BackendException("permission-hash-mismatch", "权限参数摘要不匹配，已拒绝本次授权。");
            }

            if (decision is AgentPermissionDecision.AllowOnce or AgentPermissionDecision.AllowForSession)
            {
                string requiredKind = decision == AgentPermissionDecision.AllowForSession ? "allow_always" : "allow_once";
                bool validOption = !string.IsNullOrWhiteSpace(optionId)
                    ? pending.Options.Any(o =>
                        string.Equals(o.OptionId, optionId, StringComparison.Ordinal) &&
                        string.Equals(o.Kind, requiredKind, StringComparison.OrdinalIgnoreCase))
                    : pending.Options.Any(o =>
                        string.Equals(o.Kind, requiredKind, StringComparison.OrdinalIgnoreCase));

                if (!validOption)
                {
                    pending.Tcs.TrySetResult(new AcpPermissionReply(AgentPermissionDecision.Deny));
                    throw new BackendException("permission-option-mismatch", "权限决策与 Agent 提供的选项类型不匹配（禁止权限持续时间升级），已拒绝。");
                }
            }

            return pending.Tcs.TrySetResult(new AcpPermissionReply(decision, providedSha256, optionId));
        }

        internal async Task<bool> CancelActiveTurnAsync(Guid? expectedTurnId, CancellationToken ct)
        {
            CancellationTokenSource? cts;
            IAgentRuntimeSession? runtime;
            List<PendingPermission> toDeny;
            lock (_sync)
            {
                if (_activeTurnId is null || (expectedTurnId is Guid tid && tid != Guid.Empty && _activeTurnId != tid))
                    return false;
                _acceptingRuntimeEvents = false;
                cts = _activeTurnCts;
                runtime = Runtime;
                toDeny = DrainPendingPermissionsLocked();
            }

            DenyPermissions(toDeny);
            if (runtime is not null)
            {
                try { await runtime.CancelTurnAsync(ct).ConfigureAwait(false); }
                catch (Exception) { }
            }
            if (cts is not null)
            {
                try { await cts.CancelAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
            }
            return true;
        }

        internal async Task DetachForLocalDeleteOnlyAsync()
        {
            CancellationTokenSource? cts;
            List<PendingPermission> toDeny;
            lock (_sync)
            {
                _detachedForLocalDelete = true;
                _acceptingRuntimeEvents = false;
                cts = _activeTurnCts;
                toDeny = DrainPendingPermissionsLocked();
            }

            DenyPermissions(toDeny);
            // Stop only local polling loop — NEVER call runtime.CancelTurnAsync (no fake remote cancel).
            if (cts is not null)
            {
                try { await cts.CancelAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
            }
            await ResetRuntimeAsync().ConfigureAwait(false);
        }

        internal async ValueTask DisposeWithoutRemoteCancelAsync()
        {
            List<PendingPermission> toDeny;
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _detachedForLocalDelete = true;
                _acceptingRuntimeEvents = false;
                toDeny = DrainPendingPermissionsLocked();
            }

            DenyPermissions(toDeny);
            await DetachForLocalDeleteOnlyAsync().ConfigureAwait(false);
        }

        internal async Task SealAndCancelForDeleteAsync(CancellationToken ct)
        {
            CancellationTokenSource? cts;
            IAgentRuntimeSession? runtime;
            List<PendingPermission> toDeny;
            lock (_sync)
            {
                _acceptingRuntimeEvents = false;
                cts = _activeTurnCts;
                runtime = Runtime;
                toDeny = DrainPendingPermissionsLocked();
            }

            DenyPermissions(toDeny);
            if (runtime is not null)
            {
                try { await runtime.CancelTurnAsync(ct).ConfigureAwait(false); }
                catch (Exception) { }
            }
            if (cts is not null)
            {
                try { await cts.CancelAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
            }
            await ResetRuntimeAsync().ConfigureAwait(false);
        }

        internal async Task ResetRuntimeAsync()
        {
            IAgentRuntimeSession? runtime;
            lock (_sync)
            {
                runtime = Runtime;
                Runtime = null;
            }

            if (runtime is not null)
            {
                try { await runtime.CloseAsync().ConfigureAwait(false); }
                catch (Exception) { }
                try { await runtime.DisposeAsync().ConfigureAwait(false); }
                catch (Exception) { }
            }
        }

        private List<PendingPermission> DrainPendingPermissionsLocked()
        {
            if (_pendingPermissions.Count == 0)
                return [];
            var drained = new List<PendingPermission>(_pendingPermissions.Values);
            _pendingPermissions.Clear();
            return drained;
        }

        private static void DenyPermissions(List<PendingPermission> items)
        {
            foreach (PendingPermission pending in items)
                pending.Tcs.TrySetResult(new AcpPermissionReply(AgentPermissionDecision.Deny));
        }

        public async ValueTask DisposeAsync()
        {
            List<PendingPermission> toDeny;
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _acceptingRuntimeEvents = false;
                toDeny = DrainPendingPermissionsLocked();
            }

            DenyPermissions(toDeny);
            await CancelActiveTurnAsync(null, CancellationToken.None).ConfigureAwait(false);
            await ResetRuntimeAsync().ConfigureAwait(false);
        }
    }
}
