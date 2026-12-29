using Apeiform.Contracts;

namespace Apeiform.Backend.Agents;

/// <summary>
/// Antigravity channel presented independently in Settings (with live account picker from `t3 usage limits`),
/// backed strictly by the official T3 Code CLI/server provider instances.
/// Never touches Antigravity private `language_server.exe` protocols or credential files, never fabricates
/// fallback account IDs, and never declares unsupported remote cancel.
/// </summary>
public sealed class AntigravityAdapter : IAgentAdapter
{
    public string ProviderId => "antigravity";

    public string DisplayName => "Antigravity";

    public AgentProviderKind Kind => AgentProviderKind.AntigravityViaT3;

    public bool IsImplemented => true;

    public AgentPermissionModeSupport PermissionModeSupport { get; } = new(
        Plan: false,
        Ask: true,
        AutoSafe: false,
        AskNote: "Antigravity 经 T3 Code 官方 provider 触达，审批由 T3 Code 桌面端托管；官方 CLI 不支持远端取消回合。",
        PlanNote: "Antigravity（经 T3 Code）暂不单独提供 Apeiform 侧 Plan 沙箱开关。",
        AutoSafeNote: "Antigravity（经 T3 Code）暂不单独提供 Apeiform 侧 Auto-Safe 沙箱开关。");

    public async Task<AgentProviderInfo> DetectAsync(CancellationToken ct = default)
    {
        T3ProbeSnapshot t3 = await T3CodeAdapter.ProbeStatusAsync(projectRoot: null, ct).ConfigureAwait(false);
        var caps = new AgentCapabilities(
            SupportsAcp: false,
            SupportsResume: true,
            SupportsCancel: false, // Official t3 CLI v0.1.18 has no remote cancel/interrupt subcommand.
            SupportsMcpInjection: false,
            SupportsImageInput: false,
            SupportsThinkingStream: false);

        var warnings = new List<string>();
        if (!t3.CliInstalled)
        {
            warnings.Add("Antigravity 依赖本机 T3 Code 渠道（无独立 agy CLI）；请先安装并添加 T3 Code。");
            return new AgentProviderInfo(
                Id: ProviderId,
                Name: DisplayName,
                Kind: Kind,
                Installed: false,
                Implemented: true,
                ExecutablePath: null,
                Version: null,
                AuthState: AgentAuthState.Unknown,
                LoginCommandHint: "请先安装并启动 T3 Code 桌面版，并在 T3 Code 内登录 Antigravity 账号",
                InstallCommandHint: "依赖 T3 Code 桌面版（https://t3.codes）",
                Capabilities: caps,
                Warnings: [.. warnings],
                PermissionModes: PermissionModeSupport);
        }

        if (!t3.ServerRunning || !t3.LimitsApiVerified)
        {
            warnings.Add("T3 Code 桌面版服务（端口 3773）未运行或未通过官方 CLI 校验；请先添加并启动 T3 Code 桌面版。");
            return new AgentProviderInfo(
                Id: ProviderId,
                Name: DisplayName,
                Kind: Kind,
                Installed: true,
                Implemented: true,
                ExecutablePath: t3.CliPath,
                Version: t3.Version is not null ? $"via {t3.Version}" : "via T3 Code",
                AuthState: AgentAuthState.Unknown,
                LoginCommandHint: "启动 T3 Code 桌面版并确认 Antigravity 账号已登录",
                InstallCommandHint: "t3 update --yes",
                Capabilities: caps,
                Warnings: [.. warnings],
                PermissionModes: PermissionModeSupport);
        }

        if (t3.AntigravityAccounts.Length == 0)
            warnings.Add("T3 Code 运行中，但未读取到已登录的 Antigravity 账号。请在 T3 Code 设置中登录 Antigravity 账号后重新检测。");

        return new AgentProviderInfo(
            Id: ProviderId,
            Name: DisplayName,
            Kind: Kind,
            Installed: true,
            Implemented: true,
            ExecutablePath: t3.CliPath,
            Version: t3.Version is not null ? $"via {t3.Version}" : "via T3 Code",
            AuthState: t3.AntigravityAccounts.Length > 0 ? AgentAuthState.LoggedIn : AgentAuthState.LoggedOut,
            LoginCommandHint: "在 T3 Code 桌面版设置中管理 Antigravity 账号登录",
            InstallCommandHint: "t3 update --yes",
            Capabilities: caps,
            Warnings: [.. warnings],
            PermissionModes: PermissionModeSupport);
    }

    public Task<AgentModelListResult> ListModelsAsync(CancellationToken ct = default) =>
        ListModelsForAccountAsync(accountId: null, projectRoot: null, confirmedEntries: null, ct: ct);

    public async Task<AgentModelListResult> ListModelsForAccountAsync(
        string? accountId,
        string? projectRoot = null,
        IReadOnlyCollection<AgentConfirmedCatalogModel>? confirmedEntries = null,
        CancellationToken ct = default)
    {
        T3ProbeSnapshot t3 = await T3CodeAdapter.ProbeStatusAsync(projectRoot, ct, confirmedEntries).ConfigureAwait(false);
        if (!t3.CliInstalled)
            return new AgentModelListResult(ProviderId, [], "未检测到 T3 Code，Antigravity 渠道依赖 T3 Code 桌面版。");
        if (!t3.ServerRunning || !t3.LimitsApiVerified)
            return new AgentModelListResult(ProviderId, [], "T3 Code 桌面版服务（端口 3773）未运行或校验未通过，请先启动 T3 Code。");
        if (t3.AntigravityAccounts.Length == 0)
            return new AgentModelListResult(ProviderId, [], "未在 T3 Code 中检测到已登录的 Antigravity 账号。");

        string? chosenAccount = !string.IsNullOrWhiteSpace(accountId) &&
            t3.AntigravityAccounts.Any(a => string.Equals(a.AccountId, accountId.Trim(), StringComparison.OrdinalIgnoreCase))
            ? accountId.Trim()
            : t3.AntigravityAccounts[0].AccountId;

        AgentModelInfo[] models = t3.ModelsByAccount.TryGetValue(chosenAccount, out AgentModelInfo[]? list)
            ? list
            : [];
        string? warning = !models.Any(m => m.Verified || m.UserConfirmed)
            ? "该 Antigravity 账号在当前项目无实时观测到的模型记录；未确认的参考目录项禁止发送，可在设置页显式确认启用。"
            : null;
        return new AgentModelListResult(ProviderId, models, warning);
    }

    public async Task<IAgentRuntimeSession> OpenSessionAsync(
        string projectRoot,
        string? modelId,
        Func<AgentStreamEvent, Task> onEvent,
        Func<AgentPermissionRequestInfo, CancellationToken, Task<AcpPermissionReply>> onPermission,
        AgentSessionOpenOptions? options = null,
        CancellationToken ct = default)
    {
        T3ProbeSnapshot t3 = await T3CodeAdapter.ProbeStatusAsync(projectRoot, ct, options?.ConfirmedModels).ConfigureAwait(false);
        if (!t3.CliInstalled)
            throw new BackendException("agent-dependency-missing", "Antigravity 渠道依赖 T3 Code，请先在设置页安装并添加 T3 Code。");
        if (!t3.ServerRunning || !t3.LimitsApiVerified)
            throw new BackendException("t3-server-not-running", "T3 Code 桌面版服务（端口 3773）未运行或校验未通过，请先启动 T3 Code 桌面版。", retryable: true);
        if (t3.AntigravityAccounts.Length == 0)
            throw new BackendException("antigravity-account-unavailable", "T3 Code 中未检测到已登录的 Antigravity 账号，请先在 T3 Code 完成账号登录。");

        // Never fabricate a fallback account ID! Must strictly match a live account from `t3 usage limits`.
        string requestedAccount = (options?.AccountId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(requestedAccount))
            throw new BackendException("antigravity-account-unavailable", "尚未在设置页选择有效的 Antigravity 账号，已拒绝发送。");

        AgentAccountOption? matched = t3.AntigravityAccounts.FirstOrDefault(a =>
            string.Equals(a.AccountId, requestedAccount, StringComparison.OrdinalIgnoreCase));
        if (matched is null)
        {
            throw new BackendException(
                "antigravity-account-unavailable",
                $"所选 Antigravity 账号 '{requestedAccount}' 未在当前 T3 Code 中登录或已失效，请在设置页重新选择有效账号。");
        }

        return await T3CodeAdapter.OpenForProviderAsync(
            projectRoot,
            callingChannelId: ProviderId,
            forcedProviderInstanceId: matched.AccountId,
            modelId,
            onEvent,
            options,
            ct).ConfigureAwait(false);
    }
}
