using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using Apeiform.Contracts;

namespace Apeiform.Backend.Agents;

internal sealed record T3ProbeSnapshot(
    bool CliInstalled,
    string? CliPath,
    string? DesktopExePath,
    string? Version,
    bool ServerRunning,
    bool LimitsApiVerified,
    AgentAccountOption[] AntigravityAccounts,
    HashSet<string> LiveProviderIds,
    AgentModelInfo[] AllModels,
    IReadOnlyDictionary<string, AgentModelInfo[]> ModelsByAccount,
    string? ModelsSource,
    DateTimeOffset ProbedAt,
    string[] Warnings);

/// <summary>
/// Official T3 Code channel via `t3.cmd` CLI and local T3 Desktop server (loopback port 3773).
/// Security & honesty invariants:
/// - Zero credential file reads; never reads or persists user email or account displayName to SQLite.
/// - `SupportsCancel = false`: `t3` CLI v0.1.18 has no official remote thread interrupt/cancel command;
///   Apeiform refuses fake local cancellation so UI never misleads the user.
/// - `waitingForInput` maps to first-class `waiting` status (never `Completed`) and blocks subsequent
///   `t3 thread send` calls while the remote thread is running or awaiting approval.
/// - Models come strictly from official live `t3 thread list --json` observations (`Verified = true`);
///   when `t3` CLI provides no model list endpoint for an account, unverified catalog reference entries
///   are explicitly flagged `Verified = false` and blocked from selection/sending.
/// </summary>
public sealed class T3CodeAdapter : IAgentAdapter
{
    public const int DefaultServerPort = 3773;
    internal static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(450);
    internal static readonly TimeSpan TurnHardTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Reference-only catalog slugs used ONLY when `t3` CLI has no live thread observations for an
    /// authenticated Antigravity account. Always marked `Verified = false` (`catalog-unverified`)
    /// so UI disables them and backend rejects unverified sends.
    /// </summary>
    private static readonly (string Slug, string Label, bool Requires3p)[] UnverifiedAntigravityCatalog =
    [
        ("gemini-helium", "Gemini Helium", false),
        ("gemini-4-hydrogen", "Gemini Hydrogen", false),
        ("gemini-4-neon", "Gemini Neon", true),
        ("gemini-4-carbon", "Gemini Carbon", true),
    ];

    public string ProviderId => "t3-code";

    public string DisplayName => "T3 Code";

    public AgentProviderKind Kind => AgentProviderKind.T3CodeCli;

    public bool IsImplemented => true;

    public AgentPermissionModeSupport PermissionModeSupport { get; } = new(
        Plan: false,
        Ask: true,
        AutoSafe: false,
        AskNote: "T3 Code 经官方 CLI / 本地桌面服务派发，权限与审批由 T3 Code 桌面端托管；官方 CLI 不支持远端取消回合。",
        PlanNote: "T3 Code 官方 CLI 暂不单独暴露 Apeiform 侧 Plan 沙箱开关。",
        AutoSafeNote: "T3 Code 官方 CLI 暂不单独暴露 Apeiform 侧 Auto-Safe 沙箱开关。");

    public async Task<AgentProviderInfo> DetectAsync(CancellationToken ct = default)
    {
        T3ProbeSnapshot snap = await ProbeStatusAsync(projectRoot: null, ct).ConfigureAwait(false);
        var caps = new AgentCapabilities(
            SupportsAcp: false,
            SupportsResume: true,
            SupportsCancel: false, // Official t3 CLI v0.1.18 has no remote cancel/interrupt subcommand.
            SupportsMcpInjection: false,
            SupportsImageInput: false,
            SupportsThinkingStream: false);

        if (!snap.CliInstalled)
        {
            return new AgentProviderInfo(
                Id: ProviderId,
                Name: DisplayName,
                Kind: Kind,
                Installed: false,
                Implemented: true,
                ExecutablePath: null,
                Version: null,
                AuthState: AgentAuthState.Unknown,
                LoginCommandHint: "打开 T3 Code 桌面版并完成账号登录",
                InstallCommandHint: "通过官方安装器安装 T3 Code 桌面版（https://t3.codes）",
                Capabilities: caps,
                Warnings: snap.Warnings,
                PermissionModes: PermissionModeSupport);
        }

        // Port open alone NEVER proves login: require confirmed `t3 usage limits` accounts or live observed providers.
        AgentAuthState auth = snap.ServerRunning && snap.LimitsApiVerified && (snap.AntigravityAccounts.Length > 0 || snap.LiveProviderIds.Count > 0)
            ? AgentAuthState.LoggedIn
            : AgentAuthState.Unknown;

        return new AgentProviderInfo(
            Id: ProviderId,
            Name: DisplayName,
            Kind: Kind,
            Installed: true,
            Implemented: true,
            ExecutablePath: snap.CliPath,
            Version: snap.Version,
            AuthState: auth,
            LoginCommandHint: "启动 T3 Code 桌面版并在其设置中登录对应 Provider",
            InstallCommandHint: "t3 update --yes",
            Capabilities: caps,
            Warnings: snap.Warnings,
            PermissionModes: PermissionModeSupport);
    }

    public Task<AgentModelListResult> ListModelsAsync(CancellationToken ct = default) =>
        ListModelsAsync(projectRoot: null, ct);

    public async Task<AgentModelListResult> ListModelsAsync(string? projectRoot, CancellationToken ct = default)
    {
        T3ProbeSnapshot snap = await ProbeStatusAsync(projectRoot, ct).ConfigureAwait(false);
        if (!snap.CliInstalled)
            return new AgentModelListResult(ProviderId, [], "未检测到 T3 Code CLI（t3.cmd）。");
        if (!snap.ServerRunning)
            return new AgentModelListResult(ProviderId, [], "T3 Code 桌面版服务（端口 3773）未运行或未通过官方 CLI 握手校验。");

        int verifiedCount = snap.AllModels.Count(m => m.Verified);
        string? warning = verifiedCount == 0
            ? "未读取到历史可用模型，请展开渠道添加或获取模型后点击「验证」。"
            : null;
        return new AgentModelListResult(ProviderId, snap.AllModels, warning);
    }

    public Task<IAgentRuntimeSession> OpenSessionAsync(
        string projectRoot,
        string? modelId,
        Func<AgentStreamEvent, Task> onEvent,
        Func<AgentPermissionRequestInfo, CancellationToken, Task<AcpPermissionReply>> onPermission,
        AgentSessionOpenOptions? options = null,
        CancellationToken ct = default) =>
        OpenForProviderAsync(projectRoot, callingChannelId: ProviderId, forcedProviderInstanceId: null, modelId, onEvent, options, ct);

    internal static async Task<IAgentRuntimeSession> OpenForProviderAsync(
        string projectRoot,
        string callingChannelId,
        string? forcedProviderInstanceId,
        string? modelId,
        Func<AgentStreamEvent, Task> onEvent,
        AgentSessionOpenOptions? options,
        CancellationToken ct)
    {
        T3ProbeSnapshot snap = await ProbeStatusAsync(projectRoot, ct, options?.ConfirmedModels).ConfigureAwait(false);
        if (!snap.CliInstalled || string.IsNullOrWhiteSpace(snap.CliPath))
            throw new BackendException("agent-not-installed", "未在本机检测到 T3 Code CLI（t3.cmd），请先安装 T3 Code 桌面版。");

        if (!snap.ServerRunning || !snap.LimitsApiVerified)
        {
            throw new BackendException(
                "t3-server-not-running",
                "T3 Code 桌面版本地服务（端口 3773）未运行或未通过官方 CLI 校验。请在设置页启动 T3 Code 桌面版后重试。",
                retryable: true);
        }

        string cleanChannel = callingChannelId.Trim().ToLowerInvariant();
        string requestedModel = (modelId ?? string.Empty).Trim();
        bool isManualModel = string.Equals(cleanChannel, "t3-code", StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(options?.ManualModelId) &&
            string.Equals(options!.ManualModelId!.Trim(), requestedModel, StringComparison.OrdinalIgnoreCase);

        (string? providerInstanceId, string? modelSlug) = ParseCompositeModel(forcedProviderInstanceId, modelId);
        string? FindLiveProvider(string? candidate) =>
            string.IsNullOrWhiteSpace(candidate)
                ? null
                : snap.LiveProviderIds.FirstOrDefault(id => string.Equals(id, candidate.Trim(), StringComparison.OrdinalIgnoreCase));

        string? liveProvider = FindLiveProvider(providerInstanceId);
        if (liveProvider is not null)
        {
            providerInstanceId = liveProvider;
        }
        else if (isManualModel)
        {
            // A manual ID such as `vendor/model-name` contains a slash that is part of
            // the model slug, not a Provider instance. Only split on `/` when the prefix is a
            // live Provider; otherwise fall back to the single live Provider (or saved account).
            int slash = requestedModel.IndexOf('/');
            string? slashProvider = slash > 0 ? FindLiveProvider(requestedModel[..slash]) : null;
            if (string.IsNullOrWhiteSpace(providerInstanceId) && slashProvider is not null)
            {
                providerInstanceId = slashProvider;
                modelSlug = requestedModel[(slash + 1)..].Trim();
            }
            else
            {
                string? fallbackProvider = snap.LiveProviderIds.Count == 1
                    ? snap.LiveProviderIds.First()
                    : FindLiveProvider(options?.AccountId);
                if (fallbackProvider is not null)
                    providerInstanceId = fallbackProvider;
            }
        }
        if (string.IsNullOrWhiteSpace(providerInstanceId))
            throw new BackendException("agent-provider-missing", "T3 Code 发送前必须指定上游连接；有多个上游连接时请填写 provider::model。");
        if (string.IsNullOrWhiteSpace(modelSlug))
            throw new BackendException("agent-model-missing", "T3 Code 发送前必须指定已验证的模型 ID。");

        string? resolvedProvider = FindLiveProvider(providerInstanceId);
        if (resolvedProvider is null)
        {
            throw new BackendException(
                "t3-provider-unavailable",
                $"上游连接 '{providerInstanceId}' 未在当前运行中的 T3 Code 服务中检测到，已拒绝发送。");
        }
        providerInstanceId = resolvedProvider;

        // Strict triple check: (callingChannelId, providerInstanceId, modelSlug). ZERO bare-slug cross-account inheritance!
        string compositeKey = EncodeCompositeModel(providerInstanceId, modelSlug);
        AgentModelInfo? matchedModel = string.Equals(cleanChannel, "antigravity", StringComparison.Ordinal)
            ? (snap.ModelsByAccount.TryGetValue(providerInstanceId, out AgentModelInfo[]? accList)
                ? accList.FirstOrDefault(m => string.Equals(m.ModelId, modelSlug, StringComparison.OrdinalIgnoreCase))
                : null)
            : snap.AllModels.FirstOrDefault(m => string.Equals(m.ModelId, compositeKey, StringComparison.OrdinalIgnoreCase));

        bool liveVerified = matchedModel is { Verified: true };
        bool tripleConfirmed = matchedModel is { UserConfirmed: true } &&
            HasExactTriple(options?.ConfirmedModels, cleanChannel, providerInstanceId, modelSlug);
        bool allowProbe = options?.AllowUnverifiedProbe == true;
        if (!liveVerified && !tripleConfirmed && !isManualModel && !allowProbe)
        {
            throw new BackendException(
                "agent-model-unverified",
                $"模型 '{modelSlug}' 尚未通过可用性验证，请先在设置页点击「验证」。");
        }

        return new T3RuntimeSession(
            snap.CliPath,
            projectRoot,
            providerInstanceId,
            modelSlug,
            modelId,
            options?.ExternalSessionId,
            options?.ReasoningEffort,
            onEvent);
    }

    internal static bool HasExactTriple(
        IReadOnlyCollection<AgentConfirmedCatalogModel>? confirmed,
        string channelId,
        string accountId,
        string modelSlug)
    {
        if (confirmed is null || confirmed.Count == 0)
            return false;
        foreach (AgentConfirmedCatalogModel c in confirmed)
        {
            if (string.Equals(c.ChannelId, channelId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.AccountId, accountId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.ModelSlug, modelSlug, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Computes the server-authoritative allowlisted catalog target triples strictly from live T3 accounts
    /// and the fixed UnverifiedAntigravityCatalog (never trusts client-submitted model lists).
    /// </summary>
    internal static AgentConfirmedCatalogModel[] ComputeCatalogTargets(
        T3ProbeSnapshot snap,
        string channelId,
        string? scopeAccountId)
    {
        string cleanChannel = (channelId ?? string.Empty).Trim().ToLowerInvariant();
        if (cleanChannel is not ("t3-code" or "antigravity"))
            return [];
        if (!snap.ServerRunning || !snap.LimitsApiVerified || snap.AntigravityAccounts.Length == 0)
            return [];

        string? cleanAcc = string.IsNullOrWhiteSpace(scopeAccountId) ? null : scopeAccountId.Trim();
        var targets = new List<AgentConfirmedCatalogModel>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (AgentAccountOption acc in snap.AntigravityAccounts)
        {
            if (cleanAcc is not null && !string.Equals(acc.AccountId, cleanAcc, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!snap.ModelsByAccount.TryGetValue(acc.AccountId, out AgentModelInfo[]? accModels))
                continue;

            foreach (AgentModelInfo m in accModels)
            {
                if (m.Verified)
                    continue; // Already live-verified; does not need catalog confirmation.
                if (!UnverifiedAntigravityCatalog.Any(cat => string.Equals(cat.Slug, m.ModelId, StringComparison.OrdinalIgnoreCase)))
                    continue;
                string key = $"{cleanChannel}|{acc.AccountId}|{m.ModelId}";
                if (seen.Add(key))
                    targets.Add(new AgentConfirmedCatalogModel(cleanChannel, acc.AccountId, m.ModelId));
            }
        }

        return [.. targets.OrderBy(t => t.AccountId, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.ModelSlug, StringComparer.OrdinalIgnoreCase)];
    }

    internal static async Task<T3ProbeSnapshot> ProbeStatusAsync(
        string? projectRoot = null,
        CancellationToken ct = default,
        IReadOnlyCollection<AgentConfirmedCatalogModel>? confirmedEntries = null)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var warnings = new List<string>();
        var liveProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? cliPath = await AgentCliDetector.ResolveT3CliAsync(ct).ConfigureAwait(false);
        string? desktopExe = AgentCliDetector.ResolveT3DesktopExecutable(cliPath);
        if (string.IsNullOrWhiteSpace(cliPath))
        {
            warnings.Add("未在本机检测到 T3 Code CLI（%USERPROFILE%\\.t3\\bin\\t3.cmd 或 PATH）。");
            return new T3ProbeSnapshot(false, null, desktopExe, null, false, false, [], liveProviders, [], new Dictionary<string, AgentModelInfo[]>(), null, now, [.. warnings]);
        }

        Task<(string? Version, bool TimedOut)> versionTask = AgentCliDetector.ProbeVersionPublicAsync(cliPath, ["--version"], ct);
        Task<bool> portTask = IsServerListeningAsync(ct);
        await Task.WhenAll(versionTask, portTask).ConfigureAwait(false);

        (string? version, bool versionTimedOut) = versionTask.Result;
        bool portOpen = portTask.Result;
        if (versionTimedOut)
            warnings.Add("读取 t3 --version 超时（≤4s）。");

        if (!portOpen)
        {
            warnings.Add("T3 Code 桌面版服务未运行（127.0.0.1:3773 无监听）。可点击「启动 T3 Code 桌面版」或手动打开 T3 Code。");
            return new T3ProbeSnapshot(true, cliPath, desktopExe, version, false, false, [], liveProviders, [], new Dictionary<string, AgentModelInfo[]>(), null, now, [.. warnings]);
        }

        // Zero-quota official CLI verification:
        // 1) `t3 usage limits` confirms local T3 server responds & yields authenticated Antigravity accounts (no credentials/emails persisted).
        // 2) `t3 thread list --project <dir> --json` yields real live `(providerInstanceId, model)` pairs observed on the server.
        string probeDir = !string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot)
            ? projectRoot
            : Environment.CurrentDirectory;

        Task<CliRunResult> limitsTask = AgentProcessLauncher.RunCommandAsync(cliPath, ["usage", "limits"], TimeSpan.FromSeconds(5), ct);
        Task<CliRunResult> threadsTask = AgentProcessLauncher.RunCommandAsync(cliPath, ["thread", "list", "--project", probeDir, "--json"], TimeSpan.FromSeconds(5), ct);
        await Task.WhenAll(limitsTask, threadsTask).ConfigureAwait(false);

        CliRunResult limitsRun = limitsTask.Result;
        CliRunResult threadsRun = threadsTask.Result;

        var accounts = new List<AgentAccountOption>();
        var accountHas3p = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool limitsVerified = false;

        if (!limitsRun.TimedOut && limitsRun.ExitCode == 0 && !string.IsNullOrWhiteSpace(limitsRun.StdOut))
        {
            limitsVerified = ParseUsageLimits(limitsRun.StdOut, accounts, accountHas3p);
        }
        else if (limitsRun.TimedOut)
        {
            warnings.Add("读取 t3 usage limits 超时（≤5s），无法确认 T3 服务及登录态。");
        }
        else
        {
            string err = AgentProcessLauncher.RedactSecrets(FirstLine(limitsRun.StdErr) ?? $"exit {limitsRun.ExitCode}");
            warnings.Add($"t3 usage limits 校验未通过（{err}），端口 3773 不能视为已登录就绪。");
        }

        foreach (AgentAccountOption acc in accounts)
            liveProviders.Add(acc.AccountId);

        // Parse ONLY live `(providerInstanceId, model)` observations from `t3 thread list --json`.
        var observedModelsByProvider = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (!threadsRun.TimedOut && threadsRun.ExitCode == 0 && !string.IsNullOrWhiteSpace(threadsRun.StdOut))
        {
            ParseThreadListModels(threadsRun.StdOut, liveProviders, observedModelsByProvider);
        }

        var modelsByAccount = new Dictionary<string, AgentModelInfo[]>(StringComparer.OrdinalIgnoreCase);
        var allModels = new List<AgentModelInfo>();
        var seenComposite = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Live verified models observed from `t3 thread list --json` (strictly immutable providerInstanceId, zero PII/displayName).
        foreach ((string provId, List<string> slugs) in observedModelsByProvider)
        {
            var perProv = new List<AgentModelInfo>();
            var seenSlug = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string slug in slugs)
            {
                if (!seenSlug.Add(slug)) continue;
                var perModel = new AgentModelInfo(
                    ModelId: slug,
                    DisplayName: slug,
                    ProviderLabel: provId,
                    Description: "经 t3 thread list --json 实时观测验证",
                    IsDefault: perProv.Count == 0,
                    Verified: true,
                    Source: "t3-thread-observed");
                perProv.Add(perModel);

                string composite = EncodeCompositeModel(provId, slug);
                if (seenComposite.Add(composite))
                {
                    allModels.Add(new AgentModelInfo(
                        ModelId: composite,
                        DisplayName: $"{provId} · {slug}",
                        ProviderLabel: provId,
                        Description: "经 t3 thread list --json 实时观测验证",
                        IsDefault: allModels.Count == 0,
                        Verified: true,
                        Source: "t3-thread-observed"));
                }
            }
            modelsByAccount[provId] = [.. perProv];
        }

        // 2. For authenticated Antigravity accounts, append reference catalog entries not yet observed in this project.
        //    - Unconfirmed entries: Verified=false, UserConfirmed=false, Source="catalog-unverified" (disabled & blocked).
        //    - Explicitly confirmed by user in Settings (B3 cold-start escape): Verified=false, UserConfirmed=true,
        //      Source="catalog-confirmed" (honestly distinct from live verified; auto-upgrades once first thread runs).
        foreach (AgentAccountOption acc in accounts)
        {
            var existingList = modelsByAccount.TryGetValue(acc.AccountId, out AgentModelInfo[]? existing)
                ? new List<AgentModelInfo>(existing)
                : new List<AgentModelInfo>();
            var seenForAcc = new HashSet<string>(existingList.Select(m => m.ModelId), StringComparer.OrdinalIgnoreCase);

            bool has3p = accountHas3p.TryGetValue(acc.AccountId, out bool v) && v;
            foreach ((string slug, string label, bool req3p) in UnverifiedAntigravityCatalog)
            {
                if (req3p && !has3p) continue;
                if (!seenForAcc.Add(slug)) continue;

                string composite = EncodeCompositeModel(acc.AccountId, slug);
                // Strictly match exact (channelId, accountId, modelSlug) triples! ZERO bare-slug cross-account inheritance.
                bool agyConfirmed = HasExactTriple(confirmedEntries, "antigravity", acc.AccountId, slug);
                string agySource = agyConfirmed ? "catalog-confirmed" : "catalog-unverified";

                existingList.Add(new AgentModelInfo(
                    ModelId: slug,
                    DisplayName: label,
                    ProviderLabel: acc.AccountId,
                    Description: null,
                    IsDefault: false,
                    Verified: false,
                    Source: agySource,
                    UserConfirmed: agyConfirmed,
                    InputTypes: ["text"],
                    ReasoningEfforts: ["low", "medium", "high"]));

                if (seenComposite.Add(composite))
                {
                    bool t3Confirmed = HasExactTriple(confirmedEntries, "t3-code", acc.AccountId, slug);
                    string t3Source = t3Confirmed ? "catalog-confirmed" : "catalog-unverified";

                    allModels.Add(new AgentModelInfo(
                        ModelId: composite,
                        DisplayName: $"{acc.AccountId} · {label}",
                        ProviderLabel: acc.AccountId,
                        Description: null,
                        IsDefault: false,
                        Verified: false,
                        Source: t3Source,
                        UserConfirmed: t3Confirmed,
                        InputTypes: ["text"],
                        ReasoningEfforts: ["low", "medium", "high"]));
                }
            }
            modelsByAccount[acc.AccountId] = [.. existingList];
        }

        int verifiedCount = allModels.Count(m => m.Verified);
        int confirmedCount = allModels.Count(m => !m.Verified && m.UserConfirmed);
        if (limitsVerified && verifiedCount == 0 && allModels.Count == 0)
        {
            warnings.Add("未读取到模型，请展开渠道手动添加模型 ID 并点击「验证」。");
        }

        string? modelsSource = verifiedCount > 0 ? "t3-thread-observed"
            : confirmedCount > 0 ? "catalog-confirmed"
            : allModels.Count > 0 ? "catalog-unverified"
            : null;

        return new T3ProbeSnapshot(
            CliInstalled: true,
            CliPath: cliPath,
            DesktopExePath: desktopExe,
            Version: version,
            ServerRunning: portOpen && limitsVerified,
            LimitsApiVerified: limitsVerified,
            AntigravityAccounts: [.. accounts],
            LiveProviderIds: liveProviders,
            AllModels: [.. allModels],
            ModelsByAccount: modelsByAccount,
            ModelsSource: modelsSource,
            ProbedAt: now,
            Warnings: [.. warnings]);
    }

    internal static async Task<AgentLaunchHostResult> LaunchDesktopHostAsync(CancellationToken ct = default)
    {
        if (await IsServerListeningAsync(ct).ConfigureAwait(false))
        {
            return new AgentLaunchHostResult(
                ChannelId: "t3-code",
                Launched: false,
                Running: true,
                Method: "already-running",
                Message: "T3 Code 桌面版服务（端口 3773）已在运行。");
        }

        string? cliPath = await AgentCliDetector.ResolveT3CliAsync(ct).ConfigureAwait(false);
        string? desktopExe = AgentCliDetector.ResolveT3DesktopExecutable(cliPath);
        if (string.IsNullOrWhiteSpace(desktopExe) || !File.Exists(desktopExe))
        {
            return new AgentLaunchHostResult(
                ChannelId: "t3-code",
                Launched: false,
                Running: false,
                Method: "not-installed",
                Message: "未找到 T3 Code 桌面版可执行文件，请确认已安装 T3 Code 或手动启动。");
        }

        if (desktopExe.Any(char.IsControl) || !desktopExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return new AgentLaunchHostResult(
                ChannelId: "t3-code",
                Launched: false,
                Running: false,
                Method: "rejected",
                Message: "检测到的 T3 Code 启动路径异常，已拒绝自动拉起；请手动启动 T3 Code 桌面版。");
        }

        bool isInteractiveSession = OperatingSystem.IsWindows() &&
            Environment.UserInteractive &&
            GetCurrentSessionId() > 0;

        string method;
        bool launched = false;
        string? launchError = null;

        if (isInteractiveSession)
        {
            method = "interactive-shell";
            try
            {
                using Process? p = Process.Start(new ProcessStartInfo(desktopExe)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(desktopExe) ?? Environment.CurrentDirectory,
                });
                launched = p is not null;
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
            {
                launchError = ex.Message;
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            method = "scheduled-task-interactive";
            (launched, launchError) = await TryLaunchViaInteractiveScheduledTaskAsync(desktopExe, ct).ConfigureAwait(false);
        }
        else
        {
            method = "unsupported-os";
            launchError = "当前操作系统不支持自动启动 T3 Code Windows 桌面版。";
        }

        if (!launched)
        {
            return new AgentLaunchHostResult(
                ChannelId: "t3-code",
                Launched: false,
                Running: false,
                Method: method,
                Message: $"自动启动 T3 Code 桌面版失败（{AgentProcessLauncher.RedactSecrets(launchError ?? "未知原因")}）。请从桌面/开始菜单手动打开 T3 Code，启动后点击「重新检测」。");
        }

        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(8);
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (await IsServerListeningAsync(ct).ConfigureAwait(false))
            {
                return new AgentLaunchHostResult(
                    ChannelId: "t3-code",
                    Launched: true,
                    Running: true,
                    Method: method,
                    Message: "已启动 T3 Code 桌面版，本地服务（端口 3773）已就绪。");
            }
            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        return new AgentLaunchHostResult(
            ChannelId: "t3-code",
            Launched: true,
            Running: false,
            Method: method,
            Message: "已触发 T3 Code 启动，但 8 秒内未检测到 3773 端口就绪。若在远程/非交互会话下未弹出桌面窗口，请手动打开 T3 Code 桌面版后再点击「重新检测」。");
    }

    internal static async Task<bool> IsServerListeningAsync(CancellationToken ct = default)
    {
        try
        {
            using var client = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(500));
            await client.ConnectAsync("127.0.0.1", DefaultServerPort, timeoutCts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
    }

    internal static string EncodeCompositeModel(string providerInstanceId, string modelSlug) =>
        $"{providerInstanceId}::{modelSlug}";

    internal static (string? ProviderInstanceId, string? ModelSlug) ParseCompositeModel(string? forcedProvider, string? modelId)
    {
        string raw = (modelId ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(forcedProvider))
        {
            int sep = raw.IndexOf("::", StringComparison.Ordinal);
            string slug = sep >= 0 ? raw[(sep + 2)..].Trim() : raw;
            return (forcedProvider.Trim(), slug.Length > 0 ? slug : null);
        }

        int idx = raw.IndexOf("::", StringComparison.Ordinal);
        if (idx > 0)
        {
            string prov = raw[..idx].Trim();
            string slug = raw[(idx + 2)..].Trim();
            return (prov.Length > 0 ? prov : null, slug.Length > 0 ? slug : null);
        }

        return (null, raw.Length > 0 ? raw : null);
    }

    private static int GetCurrentSessionId()
    {
        try
        {
            using Process current = Process.GetCurrentProcess();
            return current.SessionId;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static async Task<(bool Launched, string? Error)> TryLaunchViaInteractiveScheduledTaskAsync(string exePath, CancellationToken ct)
    {
        string schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        if (!File.Exists(schtasks))
            return (false, "系统缺少 schtasks.exe。");

        string taskName = $"Apeiform_Launch_T3_{Guid.NewGuid():N}"[..32];
        string quotedExe = $"\"{exePath.Replace("\"", string.Empty)}\"";
        try
        {
            CliRunResult create = await AgentProcessLauncher.RunCommandAsync(
                schtasks,
                ["/Create", "/TN", taskName, "/TR", quotedExe, "/SC", "ONCE", "/ST", "00:00", "/IT", "/F"],
                TimeSpan.FromSeconds(5),
                ct).ConfigureAwait(false);
            if (create.TimedOut || create.ExitCode != 0)
                return (false, FirstLine(create.StdErr) ?? FirstLine(create.StdOut) ?? $"schtasks /Create exit {create.ExitCode}");

            CliRunResult run = await AgentProcessLauncher.RunCommandAsync(
                schtasks,
                ["/Run", "/TN", taskName],
                TimeSpan.FromSeconds(5),
                ct).ConfigureAwait(false);
            if (run.TimedOut || run.ExitCode != 0)
                return (false, FirstLine(run.StdErr) ?? FirstLine(run.StdOut) ?? $"schtasks /Run exit {run.ExitCode}");

            return (true, null);
        }
        finally
        {
            try
            {
                await AgentProcessLauncher.RunCommandAsync(
                    schtasks,
                    ["/Delete", "/TN", taskName, "/F"],
                    TimeSpan.FromSeconds(4),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>
    /// Parses `t3 usage limits` JSON. Deliberately ignores `email` completely; keeps `displayName`
    /// in memory ONLY (never written to SQLite). Returns true iff valid T3 limits envelope was parsed.
    /// </summary>
    internal static bool ParseUsageLimits(
        string json,
        List<AgentAccountOption> accounts,
        Dictionary<string, bool> accountHas3p)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("readAt", out _))
                return false;
            if (!root.TryGetProperty("accounts", out JsonElement accArr) || accArr.ValueKind != JsonValueKind.Array)
                return true;

            foreach (JsonElement acc in accArr.EnumerateArray())
            {
                if (acc.ValueKind != JsonValueKind.Object)
                    continue;
                string? rawId = TryGetString(acc, "id");
                string? driver = TryGetString(acc, "driver");
                if (string.IsNullOrWhiteSpace(rawId) || !string.Equals(driver, "antigravity", StringComparison.OrdinalIgnoreCase))
                    continue;

                int colon = rawId.LastIndexOf(':');
                string instanceId = colon >= 0 && colon + 1 < rawId.Length ? rawId[(colon + 1)..] : rawId;
                // DisplayName stays strictly in-memory for UI; email is NEVER read or persisted.
                string displayName = TryGetString(acc, "displayName") ?? instanceId;
                string? plan = TryGetString(acc, "plan");

                bool has3p = false;
                var summaryParts = new List<string>();
                if (acc.TryGetProperty("limits", out JsonElement limits) &&
                    limits.ValueKind == JsonValueKind.Object &&
                    limits.TryGetProperty("windows", out JsonElement windows) &&
                    windows.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement w in windows.EnumerateArray())
                    {
                        string? wid = TryGetString(w, "id");
                        if (wid is not null && wid.StartsWith("3p-", StringComparison.OrdinalIgnoreCase))
                            has3p = true;
                        string? label = TryGetString(w, "label");
                        if (w.TryGetProperty("remainingPercent", out JsonElement rem) && rem.ValueKind == JsonValueKind.Number && !string.IsNullOrWhiteSpace(label))
                            summaryParts.Add($"{label} 剩余 {rem.GetDouble():0}%");
                    }
                }

                accountHas3p[instanceId] = has3p;
                accounts.Add(new AgentAccountOption(
                    AccountId: instanceId,
                    DisplayName: displayName,
                    Driver: driver,
                    Plan: plan,
                    Summary: summaryParts.Count > 0 ? string.Join(" · ", summaryParts.Take(2)) : null));
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static void ParseThreadListModels(
        string json,
        HashSet<string> liveProviders,
        Dictionary<string, List<string>> observedModelsByProvider)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return;
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? prov = TryGetString(item, "providerInstanceId");
                string? model = TryGetString(item, "model");
                if (string.IsNullOrWhiteSpace(prov)) continue;
                liveProviders.Add(prov.Trim());
                if (string.IsNullOrWhiteSpace(model)) continue;
                if (!observedModelsByProvider.TryGetValue(prov.Trim(), out List<string>? list))
                {
                    list = [];
                    observedModelsByProvider[prov.Trim()] = list;
                }
                if (!list.Contains(model.Trim(), StringComparer.OrdinalIgnoreCase))
                    list.Add(model.Trim());
            }
        }
        catch (JsonException)
        {
        }
    }

    private static string? TryGetString(JsonElement obj, params string[] path)
    {
        JsonElement cur = obj;
        foreach (string key in path)
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(key, out JsonElement next))
                return null;
            cur = next;
        }
        return cur.ValueKind == JsonValueKind.String ? cur.GetString() : null;
    }

    private static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        foreach (string line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.Length > 0)
                return line.Length > 200 ? line[..200] : line;
        }
        return null;
    }

    private sealed class T3RuntimeSession : IAgentRuntimeSession
    {
        private readonly string _cliPath;
        private readonly string _projectRoot;
        private readonly string _providerInstanceId;
        private readonly string _modelSlug;
        private readonly string? _reasoningEffort;
        private readonly Func<AgentStreamEvent, Task> _onEvent;
        private long _eventSeq;
        private volatile bool _closed;

        public T3RuntimeSession(
            string cliPath,
            string projectRoot,
            string providerInstanceId,
            string modelSlug,
            string? rawModelId,
            string? existingThreadId,
            string? reasoningEffort,
            Func<AgentStreamEvent, Task> onEvent)
        {
            _cliPath = cliPath;
            _projectRoot = projectRoot;
            _providerInstanceId = providerInstanceId;
            _modelSlug = modelSlug;
            ModelId = rawModelId;
            ExternalSessionId = string.IsNullOrWhiteSpace(existingThreadId) ? null : existingThreadId.Trim();
            _reasoningEffort = string.IsNullOrWhiteSpace(reasoningEffort) ? null : reasoningEffort.Trim().ToLowerInvariant();
            _onEvent = onEvent;
        }

        public string? ExternalSessionId { get; private set; }

        public bool IsRunning => !_closed;

        public string? ModelId { get; }

        public async Task<string> SendPromptAsync(Guid sessionId, Guid turnId, string prompt, CancellationToken ct = default)
        {
            if (_closed)
                throw new BackendException("agent-process-exited", "T3 Code 会话已关闭。", retryable: true);

            using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            turnCts.CancelAfter(TurnHardTimeout);

            try
            {
                string? threadId = ExternalSessionId;
                int baselineAssistantCount = 0;
                string? baselineRunId = null;

                if (string.IsNullOrWhiteSpace(threadId))
                {
                    threadId = await StartNewThreadAsync(prompt, turnCts.Token).ConfigureAwait(false);
                    ExternalSessionId = threadId;
                }
                else
                {
                    // Guard against sending a new prompt into a thread still running, awaiting approval/input,
                    // OR whose remote state could not be verified (fail-closed: t3-state-unverified).
                    T3ShowState current = await InspectThreadAsync(threadId, turnCts.Token).ConfigureAwait(false);
                    ValidatePreSendState(current);

                    baselineRunId = current.LatestRunId;
                    baselineAssistantCount = current.TotalAssistantMessages;
                    await SendToExistingThreadAsync(threadId, prompt, turnCts.Token).ConfigureAwait(false);
                }

                await EmitAsync(new AgentStreamEvent(
                    NextSeq(), sessionId, turnId, AgentEventKind.Status, DateTimeOffset.UtcNow,
                    DeltaText: "running")).ConfigureAwait(false);

                string streamedText = string.Empty;
                bool sawRunning = false;
                int consecutiveShowErrors = 0;

                while (true)
                {
                    turnCts.Token.ThrowIfCancellationRequested();
                    await Task.Delay(PollInterval, turnCts.Token).ConfigureAwait(false);

                    CliRunResult show = await AgentProcessLauncher.RunCommandAsync(
                        _cliPath,
                        ["thread", "show", threadId, "--messages", "8", "--json"],
                        CommandTimeout,
                        turnCts.Token).ConfigureAwait(false);

                    if (show.TimedOut || show.ExitCode != 0)
                    {
                        consecutiveShowErrors++;
                        if (consecutiveShowErrors >= 6)
                        {
                            string detail = AgentProcessLauncher.RedactSecrets(FirstLine(show.StdErr) ?? "读取 T3 线程状态连续失败。");
                            throw new BackendException("t3-poll-failed", $"读取 T3 Code 线程状态失败：{detail}", retryable: true);
                        }
                        continue;
                    }
                    consecutiveShowErrors = 0;

                    T3ShowState parsed = ParseThreadShow(show.StdOut, baselineRunId, baselineAssistantCount);
                    if (parsed.AssistantText.Length > streamedText.Length &&
                        parsed.AssistantText.StartsWith(streamedText, StringComparison.Ordinal))
                    {
                        string delta = parsed.AssistantText[streamedText.Length..];
                        streamedText = parsed.AssistantText;
                        await EmitAsync(new AgentStreamEvent(
                            NextSeq(), sessionId, turnId, AgentEventKind.TextDelta, DateTimeOffset.UtcNow,
                            DeltaText: delta)).ConfigureAwait(false);
                    }
                    else if (!string.IsNullOrEmpty(parsed.AssistantText) && parsed.AssistantText != streamedText && streamedText.Length == 0)
                    {
                        streamedText = parsed.AssistantText;
                        await EmitAsync(new AgentStreamEvent(
                            NextSeq(), sessionId, turnId, AgentEventKind.TextDelta, DateTimeOffset.UtcNow,
                            DeltaText: streamedText)).ConfigureAwait(false);
                    }

                    if (string.Equals(parsed.Status, "running", StringComparison.OrdinalIgnoreCase) ||
                        !string.IsNullOrWhiteSpace(parsed.ActiveRunId))
                    {
                        sawRunning = true;
                    }

                    if (!string.IsNullOrWhiteSpace(parsed.ErrorMessage) ||
                        string.Equals(parsed.Status, "error", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(parsed.Status, "failed", StringComparison.OrdinalIgnoreCase))
                    {
                        string err = AgentProcessLauncher.RedactSecrets(parsed.ErrorMessage ?? "T3 Code 回合返回错误。");
                        await EmitAsync(new AgentStreamEvent(
                            NextSeq(), sessionId, turnId, AgentEventKind.Error, DateTimeOffset.UtcNow,
                            ErrorCode: "t3-turn-error", ErrorMessage: err)).ConfigureAwait(false);
                        throw new BackendException("t3-turn-error", err);
                    }

                    if (parsed.WaitingForInput)
                    {
                        // Do NOT emit Completed! Emit explicit waiting status so UI marks turn blocked/waiting.
                        string note = "T3 Code 线程正在等待交互确认或审批，请在 T3 Code 桌面端完成操作；本回合未完成，审批完成前禁止续发。";
                        await EmitAsync(new AgentStreamEvent(
                            NextSeq(), sessionId, turnId, AgentEventKind.Status, DateTimeOffset.UtcNow,
                            DeltaText: "waiting_for_input",
                            StopReason: "waiting_for_input",
                            ErrorCode: "t3-waiting-for-input",
                            ErrorMessage: note)).ConfigureAwait(false);
                        return "waiting";
                    }

                    bool hasNewRun = !string.IsNullOrWhiteSpace(parsed.LatestRunId) &&
                        !string.Equals(parsed.LatestRunId, baselineRunId, StringComparison.Ordinal);
                    bool finished = string.Equals(parsed.Status, "completed", StringComparison.OrdinalIgnoreCase) &&
                        string.IsNullOrWhiteSpace(parsed.ActiveRunId) &&
                        (hasNewRun || sawRunning || streamedText.Length > 0);
                    if (finished)
                    {
                        await EmitAsync(new AgentStreamEvent(
                            NextSeq(), sessionId, turnId, AgentEventKind.Completed, DateTimeOffset.UtcNow,
                            StopReason: "end_turn")).ConfigureAwait(false);
                        return "end_turn";
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new BackendException(
                    "agent-prompt-timeout",
                    $"T3 Code 回合轮询超时（{TurnHardTimeout.TotalMinutes:0.#} 分钟）；注意：T3 CLI 不支持远端中断，请到 T3 Code 桌面端确认该线程状态。",
                    retryable: true);
            }
        }

        public Task CancelTurnAsync(CancellationToken ct = default) =>
            Task.FromException(new BackendException(
                "agent-cancel-unsupported",
                "T3 Code 官方 CLI（v0.1.18）未提供远端中断命令，无法中止已在 T3 Code 桌面端运行的回合；请直接在 T3 Code 桌面端中止该线程。"));

        public Task CloseAsync(CancellationToken ct = default)
        {
            _closed = true;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _closed = true;
            return ValueTask.CompletedTask;
        }

        private async Task<T3ShowState> InspectThreadAsync(string threadId, CancellationToken ct)
        {
            CliRunResult show = await AgentProcessLauncher.RunCommandAsync(
                _cliPath, ["thread", "show", threadId, "--messages", "8", "--json"], CommandTimeout, ct).ConfigureAwait(false);
            if (show.TimedOut)
                return new T3ShowState("unknown", null, null, false, "读取 T3 线程状态超时", string.Empty, 0, StateVerified: false);
            if (show.ExitCode != 0 || string.IsNullOrWhiteSpace(show.StdOut))
            {
                string detail = AgentProcessLauncher.RedactSecrets(FirstLine(show.StdErr) ?? $"exit {show.ExitCode}");
                return new T3ShowState("unknown", null, null, false, detail, string.Empty, 0, StateVerified: false);
            }
            return ParseThreadShow(show.StdOut, null, 0);
        }

        private async Task<string> StartNewThreadAsync(string prompt, CancellationToken ct)
        {
            List<string> args = BuildStartArgs();
            CliRunResult run = await AgentProcessLauncher.RunCommandAsync(
                _cliPath, args, CommandTimeout, ct, workingDirectory: _projectRoot, stdinText: prompt).ConfigureAwait(false);

            if (!run.TimedOut && run.ExitCode != 0 && LooksLikeMissingProject(run.StdErr, run.StdOut))
            {
                await AgentProcessLauncher.RunCommandAsync(
                    _cliPath, ["project", "add", _projectRoot], CommandTimeout, ct).ConfigureAwait(false);
                run = await AgentProcessLauncher.RunCommandAsync(
                    _cliPath, args, CommandTimeout, ct, workingDirectory: _projectRoot, stdinText: prompt).ConfigureAwait(false);
            }

            if (run.TimedOut)
                throw new BackendException("agent-session-timeout", "启动 T3 Code 线程超时，请检查 T3 Code 桌面版是否响应。", retryable: true);
            if (run.ExitCode != 0)
            {
                string detail = AgentProcessLauncher.RedactSecrets(FirstLine(run.StdErr) ?? FirstLine(run.StdOut) ?? $"exit {run.ExitCode}");
                throw new BackendException("t3-start-failed", $"启动 T3 Code 线程失败：{detail}");
            }

            string? threadId = ExtractThreadId(run.StdOut);
            if (string.IsNullOrWhiteSpace(threadId))
                throw new BackendException("t3-start-failed", "T3 Code 未返回有效的 threadId。");
            return threadId;
        }

        private async Task SendToExistingThreadAsync(string threadId, string prompt, CancellationToken ct)
        {
            List<string> cfgArgs = ["thread", "configure", threadId, "--provider", _providerInstanceId, "--model", _modelSlug];
            if (!string.IsNullOrWhiteSpace(_reasoningEffort))
            {
                string optKey = _modelSlug.Contains("claude", StringComparison.OrdinalIgnoreCase) ? "effort" : "reasoningEffort";
                cfgArgs.Add("--option");
                cfgArgs.Add($"{optKey}={_reasoningEffort}");
            }
            cfgArgs.Add("--json");
            await AgentProcessLauncher.RunCommandAsync(
                _cliPath,
                cfgArgs,
                CommandTimeout,
                ct).ConfigureAwait(false);

            CliRunResult run = await AgentProcessLauncher.RunCommandAsync(
                _cliPath,
                ["thread", "send", threadId, "-", "--json"],
                CommandTimeout,
                ct,
                workingDirectory: _projectRoot,
                stdinText: prompt).ConfigureAwait(false);

            if (run.TimedOut)
                throw new BackendException("agent-prompt-timeout", "向 T3 Code 线程发送消息超时。", retryable: true);
            if (run.ExitCode != 0)
            {
                string detail = AgentProcessLauncher.RedactSecrets(FirstLine(run.StdErr) ?? FirstLine(run.StdOut) ?? $"exit {run.ExitCode}");
                throw new BackendException("t3-send-failed", $"向 T3 Code 线程发送消息失败：{detail}");
            }
        }

        private List<string> BuildStartArgs()
        {
            List<string> args =
            [
                "thread", "start",
                "--provider", _providerInstanceId,
                "--model", _modelSlug,
            ];
            if (!string.IsNullOrWhiteSpace(_reasoningEffort))
            {
                string optKey = _modelSlug.Contains("claude", StringComparison.OrdinalIgnoreCase) ? "effort" : "reasoningEffort";
                args.Add("--option");
                args.Add($"{optKey}={_reasoningEffort}");
            }
            args.Add("--json");
            args.Add(_projectRoot);
            args.Add("-");
            return args;
        }

        private static bool LooksLikeMissingProject(string stderr, string stdout)
        {
            string combined = $"{stderr}\n{stdout}";
            return combined.Contains("project", StringComparison.OrdinalIgnoreCase) &&
                   (combined.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                    combined.Contains("unknown", StringComparison.OrdinalIgnoreCase) ||
                    combined.Contains("no project", StringComparison.OrdinalIgnoreCase) ||
                    combined.Contains("project matches", StringComparison.OrdinalIgnoreCase) ||
                    combined.Contains("no t3 code project", StringComparison.OrdinalIgnoreCase));
        }

        private static string? ExtractThreadId(string stdout)
        {
            string trimmed = (stdout ?? string.Empty).Trim();
            if (trimmed.Length == 0) return null;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmed);
                JsonElement root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetString(root, "threadId") is { Length: > 0 } direct) return direct;
                    if (TryGetString(root, "thread", "threadId") is { Length: > 0 } nested) return nested;
                    if (TryGetString(root, "id") is { Length: > 0 } id) return id;
                }
            }
            catch (JsonException)
            {
                string? line = FirstLine(trimmed);
                if (line is not null && !line.Any(char.IsWhiteSpace) && line.Length <= 128)
                    return line;
            }
            return null;
        }

        private static readonly HashSet<string> RecognizedThreadStatuses = new(StringComparer.OrdinalIgnoreCase)
        {
            "idle", "completed", "ready", "running", "waiting", "waiting_for_input",
            "error", "failed", "interrupted", "cancelled", "canceled", "settled",
        };

        internal static void ValidatePreSendState(T3ShowState current)
        {
            if (current.WaitingForInput ||
                string.Equals(current.Status, "waiting", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(current.Status, "waiting_for_input", StringComparison.OrdinalIgnoreCase))
            {
                throw new BackendException(
                    "t3-thread-waiting",
                    "该 T3 Code 线程正在等待桌面端交互确认/审批，已阻止续发（防止将新消息误作审批答复）。请先在 T3 Code 桌面端完成审批，或新建会话。");
            }
            if (string.Equals(current.Status, "running", StringComparison.OrdinalIgnoreCase) ||
                !string.IsNullOrWhiteSpace(current.ActiveRunId))
            {
                throw new BackendException(
                    "t3-thread-busy",
                    "该 T3 Code 线程仍在远端执行中，无法并发派发新回合，请等待其完成或在 T3 Code 桌面端处理。",
                    retryable: true);
            }
            if (!current.StateVerified ||
                string.Equals(current.Status, "unknown", StringComparison.OrdinalIgnoreCase))
            {
                string reason = string.IsNullOrWhiteSpace(current.ErrorMessage)
                    ? "t3 thread show 超时、返回非零或输出未知状态"
                    : current.ErrorMessage;
                throw new BackendException(
                    "t3-state-unverified",
                    $"无法确认该 T3 Code 会话的当前状态（{reason}），已暂停继续发送，以免覆盖正在运行或等待确认的任务。请稍后重试，或在 T3 Code 桌面端查看。",
                    retryable: true);
            }
        }

        internal static T3ShowState ParseThreadShow(string stdout, string? baselineRunId, int baselineAssistantCount)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(stdout);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return new T3ShowState("unknown", null, null, false, "t3 thread show 返回非 JSON 对象", string.Empty, 0, StateVerified: false);
                JsonElement thread = root.TryGetProperty("thread", out JsonElement t) && t.ValueKind == JsonValueKind.Object
                    ? t
                    : root;

                string? rawStatus = TryGetString(thread, "status");
                string status = string.IsNullOrWhiteSpace(rawStatus) ? "unknown" : rawStatus.Trim();
                bool recognized = RecognizedThreadStatuses.Contains(status);
                if (!recognized)
                    status = "unknown";

                string? latestRunId = TryGetString(thread, "latestRunId");
                string? activeRunId = TryGetString(thread, "activeRunId");
                bool waiting = thread.TryGetProperty("waitingForInput", out JsonElement w) && w.ValueKind == JsonValueKind.True;
                string? errorMsg = TryGetString(root, "error") ?? TryGetString(root, "error", "message");

                string assistantText = string.Empty;
                int assistantCount = 0;
                if (root.TryGetProperty("messages", out JsonElement msgs) && msgs.ValueKind == JsonValueKind.Array)
                {
                    var assistantTexts = new List<(string? RunId, string Text)>();
                    foreach (JsonElement m in msgs.EnumerateArray())
                    {
                        if (m.ValueKind != JsonValueKind.Object) continue;
                        if (!string.Equals(TryGetString(m, "role"), "assistant", StringComparison.OrdinalIgnoreCase)) continue;
                        assistantCount++;
                        assistantTexts.Add((TryGetString(m, "runId"), TryGetString(m, "text") ?? string.Empty));
                    }

                    if (!string.IsNullOrWhiteSpace(latestRunId) &&
                        !string.Equals(latestRunId, baselineRunId, StringComparison.Ordinal))
                    {
                        string[] forRun = assistantTexts
                            .Where(x => string.Equals(x.RunId, latestRunId, StringComparison.Ordinal))
                            .Select(x => x.Text)
                            .Where(x => x.Length > 0)
                            .ToArray();
                        if (forRun.Length > 0)
                            assistantText = string.Join("\n\n", forRun);
                    }
                    else if (assistantCount > baselineAssistantCount && assistantTexts.Count > 0)
                    {
                        assistantText = assistantTexts[^1].Text;
                    }
                }

                return new T3ShowState(status, latestRunId, activeRunId, waiting, errorMsg, assistantText, assistantCount, StateVerified: recognized);
            }
            catch (JsonException)
            {
                return new T3ShowState("unknown", null, null, false, "t3 thread show 输出无效 JSON", string.Empty, 0, StateVerified: false);
            }
        }

        private long NextSeq() => Interlocked.Increment(ref _eventSeq);

        private async Task EmitAsync(AgentStreamEvent evt)
        {
            try { await _onEvent(evt).ConfigureAwait(false); }
            catch (Exception) { }
        }

        internal sealed record T3ShowState(
            string Status,
            string? LatestRunId,
            string? ActiveRunId,
            bool WaitingForInput,
            string? ErrorMessage,
            string AssistantText,
            int TotalAssistantMessages,
            bool StateVerified = true);
    }

    internal static void ValidateThreadShowPreSendForTest(string rawStdOut, bool timedOut = false, int exitCode = 0)
    {
        T3RuntimeSession.T3ShowState state = timedOut
            ? new T3RuntimeSession.T3ShowState("unknown", null, null, false, "timeout", string.Empty, 0, StateVerified: false)
            : exitCode != 0
                ? new T3RuntimeSession.T3ShowState("unknown", null, null, false, $"exit {exitCode}", string.Empty, 0, StateVerified: false)
                : T3RuntimeSession.ParseThreadShow(rawStdOut, null, 0);
        T3RuntimeSession.ValidatePreSendState(state);
    }
}
