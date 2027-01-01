using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Apeiform.Contracts;

namespace Apeiform.Backend.Agents;

/// <summary>
/// Strictly allowlisted official component installer/updater planner & executor.
/// Security guarantees:
/// - Never accepts raw commands/parameters from frontend; all commands are hardcoded official allowlists.
/// - `BuildPlanAsync` is strictly read-only preview (never mints or consumes tickets).
/// - Execution requires a single-use, 60s-TTL, digest-bound ConfirmationTicket minted ONLY by the
///   Desktop-native internal `IssueConfirmationTicketAsync` call AFTER WinForms user confirmation.
/// - Honest status reporting: reports only local `"installed"` / `"missing"` without claiming remote latest-version checks.
/// </summary>
public static class AgentComponentManager
{
    private static readonly TimeSpan ExecuteTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan TicketTtl = TimeSpan.FromSeconds(60);
    private const int MaxPendingTickets = 64;

    internal static int PendingTicketCount => PendingTickets.Count;

    private sealed record IssuedTicket(
        string ChannelId,
        string Action,
        string PlanDigestSha256,
        DateTimeOffset ExpiresAt);

    private static readonly ConcurrentDictionary<string, IssuedTicket> PendingTickets = new(StringComparer.Ordinal);

    private sealed record AllowlistedCommand(
        string ComponentName,
        string OfficialSource,
        bool CanExecuteAutomatically,
        string? CommandName,
        string[] Arguments,
        string DisplaySummary,
        string Note);

    public static async Task<AgentComponentPlan> BuildPlanAsync(
        string channelId,
        string action,
        IAgentAdapter? adapter,
        CancellationToken ct = default)
    {
        string cleanId = (channelId ?? string.Empty).Trim().ToLowerInvariant();
        string cleanAction = NormalizeAction(action);

        (bool installed, string? version, string? exePath) = await DetectComponentStateAsync(cleanId, adapter, ct).ConfigureAwait(false);
        string status = installed ? "installed" : "missing";

        AllowlistedCommand? cmd = ResolveAllowlistedCommand(cleanId, cleanAction, exePath);
        if (cmd is null)
        {
            return new AgentComponentPlan(
                ChannelId: cleanId,
                ComponentName: adapter?.DisplayName ?? cleanId,
                Action: cleanAction,
                Allowed: false,
                CanExecuteAutomatically: false,
                OfficialSource: "不支持的操作",
                CommandSummary: string.Empty,
                CurrentVersion: version,
                Status: status,
                Note: "该渠道或操作不在官方组件命令白名单内。");
        }

        string digest = ComputePlanDigest(cleanId, cleanAction, cmd.OfficialSource, cmd.DisplaySummary);

        // Preview-only: NEVER mint tickets during plan preview (prevents abandoned tickets and pool eviction).
        return new AgentComponentPlan(
            ChannelId: cleanId,
            ComponentName: cmd.ComponentName,
            Action: cleanAction,
            Allowed: true,
            CanExecuteAutomatically: cmd.CanExecuteAutomatically,
            OfficialSource: cmd.OfficialSource,
            CommandSummary: cmd.DisplaySummary,
            CurrentVersion: version,
            Status: status,
            Note: cmd.Note,
            PlanDigestSha256: digest);
    }

    /// <summary>
    /// Internal Desktop-only post-confirmation ticket issuer (never exposed to WebView2).
    /// Verifies the live allowlisted command still matches the exact digest the user approved,
    /// then mints a single-use 60s TTL confirmation ticket.
    /// </summary>
    public static async Task<AgentComponentTicket> IssueConfirmationTicketAsync(
        AgentComponentIssueTicketRequest request,
        IAgentAdapter? adapter,
        CancellationToken ct = default)
    {
        string cleanId = (request.ChannelId ?? string.Empty).Trim().ToLowerInvariant();
        string cleanAction = NormalizeAction(request.Action);
        string expectedDigest = (request.ExpectedPlanDigestSha256 ?? string.Empty).Trim();
        if (expectedDigest.Length == 0)
            throw new BackendException("component-digest-required", "签发组件确认票据必须提供待确认计划的 SHA-256 摘要。");

        (_, _, string? exePath) = await DetectComponentStateAsync(cleanId, adapter, ct).ConfigureAwait(false);
        AllowlistedCommand cmd = ResolveAllowlistedCommand(cleanId, cleanAction, exePath)
            ?? throw new BackendException("component-command-disallowed", $"渠道 '{cleanId}' 的 '{cleanAction}' 操作不在允许的白名单内。");
        if (!cmd.CanExecuteAutomatically || string.IsNullOrWhiteSpace(cmd.CommandName))
            throw new BackendException("component-command-disallowed", cmd.Note);

        string liveDigest = ComputePlanDigest(cleanId, cleanAction, cmd.OfficialSource, cmd.DisplaySummary);
        if (!FixedTimeEqualsAscii(liveDigest, expectedDigest))
            throw new BackendException("component-plan-drifted", "组件命令计划已发生变更，无法签发确认票据，请重新预览确认。");

        PruneExpiredTickets();
        string ticket = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        DateTimeOffset expiresAt = DateTimeOffset.UtcNow + TicketTtl;
        PendingTickets[ticket] = new IssuedTicket(cleanId, cleanAction, liveDigest, expiresAt);

        return new AgentComponentTicket(cleanId, cleanAction, liveDigest, ticket, expiresAt);
    }

    public static async Task<AgentComponentExecuteResult> ExecuteAsync(
        AgentComponentExecuteRequest request,
        IAgentAdapter? adapter,
        CancellationToken ct = default)
    {
        string cleanId = (request.ChannelId ?? string.Empty).Trim().ToLowerInvariant();
        string cleanAction = NormalizeAction(request.Action);
        string ticket = (request.ConfirmationTicket ?? string.Empty).Trim();
        string providedDigest = (request.PlanDigestSha256 ?? string.Empty).Trim();

        if (ticket.Length == 0 || providedDigest.Length == 0)
        {
            throw new BackendException(
                "component-ticket-required",
                "执行组件安装或更新必须携带桌面原生确认层签发的一次性确认票据与计划摘要哈希。");
        }

        // Atomically consume single-use ticket (prevents replay and race conditions).
        if (!PendingTickets.TryRemove(ticket, out IssuedTicket? issued))
        {
            throw new BackendException(
                "component-ticket-invalid",
                "组件确认票据无效、已被使用或已过期，请重新打开确认弹窗。");
        }

        if (DateTimeOffset.UtcNow > issued.ExpiresAt)
        {
            throw new BackendException(
                "component-ticket-expired",
                "组件确认票据已过期（有效期 60 秒），请重新确认。");
        }

        if (!string.Equals(issued.ChannelId, cleanId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(issued.Action, cleanAction, StringComparison.OrdinalIgnoreCase) ||
            !FixedTimeEqualsAscii(issued.PlanDigestSha256, providedDigest))
        {
            throw new BackendException(
                "component-ticket-mismatch",
                "组件确认票据与请求的渠道、动作或计划摘要不匹配，已拒绝执行。");
        }

        (_, string? version, string? exePath) = await DetectComponentStateAsync(cleanId, adapter, ct).ConfigureAwait(false);
        AllowlistedCommand cmd = ResolveAllowlistedCommand(cleanId, cleanAction, exePath)
            ?? throw new BackendException("component-command-disallowed", $"渠道 '{cleanId}' 的 '{cleanAction}' 操作不在允许的白名单内。");

        string liveDigest = ComputePlanDigest(cleanId, cleanAction, cmd.OfficialSource, cmd.DisplaySummary);
        if (!FixedTimeEqualsAscii(liveDigest, issued.PlanDigestSha256))
        {
            throw new BackendException(
                "component-plan-drifted",
                "组件命令计划已变更，确认票据失效，请重新确认。");
        }

        if (!cmd.CanExecuteAutomatically || string.IsNullOrWhiteSpace(cmd.CommandName))
        {
            return new AgentComponentExecuteResult(
                ChannelId: cleanId,
                Action: cleanAction,
                Succeeded: false,
                DryRun: request.DryRun,
                ExitCode: -1,
                CommandSummary: cmd.DisplaySummary,
                Log: $"[{DateTimeOffset.Now:HH:mm:ss}] 该组件不支持静默命令行安装/更新：{cmd.Note}",
                DetectedVersion: version,
                ErrorMessage: cmd.Note);
        }

        foreach (string arg in cmd.Arguments)
        {
            if (arg.Any(char.IsControl) || arg.IndexOfAny(['&', '|', ';', '`', '$', '<', '>']) >= 0)
                throw new BackendException("component-command-invalid", "白名单参数校验未通过。");
        }

        if (request.DryRun)
        {
            string log = string.Join('\n', [
                $"[{DateTimeOffset.Now:HH:mm:ss}] [DRY-RUN] 组件：{cmd.ComponentName}",
                $"[{DateTimeOffset.Now:HH:mm:ss}] [DRY-RUN] 官方来源：{cmd.OfficialSource}",
                $"[{DateTimeOffset.Now:HH:mm:ss}] [DRY-RUN] 白名单命令：{cmd.DisplaySummary}",
                $"[{DateTimeOffset.Now:HH:mm:ss}] [DRY-RUN] 计划摘要：{liveDigest[..16]}…（一次性票据核销成功）",
                $"[{DateTimeOffset.Now:HH:mm:ss}] [DRY-RUN] 当前已检测版本：{version ?? "未安装"}",
                $"[{DateTimeOffset.Now:HH:mm:ss}] [DRY-RUN] 参数安全校验通过；干跑校验未实际修改本机软件。",
            ]);
            return new AgentComponentExecuteResult(
                ChannelId: cleanId,
                Action: cleanAction,
                Succeeded: true,
                DryRun: true,
                ExitCode: 0,
                CommandSummary: cmd.DisplaySummary,
                Log: log,
                DetectedVersion: version);
        }

        string? resolvedExe = ResolveAllowedHostExecutable(cmd.CommandName, exePath);
        if (string.IsNullOrWhiteSpace(resolvedExe))
        {
            return new AgentComponentExecuteResult(
                ChannelId: cleanId,
                Action: cleanAction,
                Succeeded: false,
                DryRun: false,
                ExitCode: -1,
                CommandSummary: cmd.DisplaySummary,
                Log: $"[{DateTimeOffset.Now:HH:mm:ss}] 未在本机找到可执行工具 '{cmd.CommandName}'，请先安装对应包管理器或使用官方安装包。",
                DetectedVersion: version,
                ErrorMessage: $"未找到 {cmd.CommandName}。");
        }

        CliRunResult run = await AgentProcessLauncher.RunCommandAsync(
            resolvedExe,
            cmd.Arguments,
            ExecuteTimeout,
            ct).ConfigureAwait(false);

        string combinedLog = AgentProcessLauncher.RedactSecrets(
            $"[命令] {cmd.DisplaySummary}\n[STDOUT]\n{run.StdOut}\n[STDERR]\n{run.StdErr}".Trim());

        if (run.TimedOut)
        {
            return new AgentComponentExecuteResult(
                ChannelId: cleanId,
                Action: cleanAction,
                Succeeded: false,
                DryRun: false,
                ExitCode: -1,
                CommandSummary: cmd.DisplaySummary,
                Log: combinedLog,
                DetectedVersion: version,
                ErrorMessage: "组件安装/更新超时（3 分钟），可重试。");
        }

        (_, string? afterVersion, _) = await DetectComponentStateAsync(cleanId, adapter, ct).ConfigureAwait(false);
        bool ok = run.ExitCode == 0 && string.IsNullOrWhiteSpace(run.LaunchError);
        return new AgentComponentExecuteResult(
            ChannelId: cleanId,
            Action: cleanAction,
            Succeeded: ok,
            DryRun: false,
            ExitCode: run.ExitCode,
            CommandSummary: cmd.DisplaySummary,
            Log: combinedLog,
            DetectedVersion: afterVersion ?? version,
            ErrorMessage: ok ? null : AgentProcessLauncher.RedactSecrets(run.LaunchError ?? $"命令退出码 {run.ExitCode}"));
    }

    private static async Task<(bool Installed, string? Version, string? ExecutablePath)> DetectComponentStateAsync(
        string cleanId,
        IAgentAdapter? adapter,
        CancellationToken ct)
    {
        if (string.Equals(cleanId, "blender-mcp", StringComparison.Ordinal))
        {
            (bool installed, string? mcpPath, string? verifiedVersion) = await Blender.BlenderModelingService.DetectBlenderMcpInstalledAsync(ct).ConfigureAwait(false);
            return (installed, verifiedVersion, mcpPath);
        }

        if (adapter is null)
            throw new BackendException("component-command-disallowed", $"未知组件 '{cleanId}'。");
        AgentProviderInfo detected = await adapter.DetectAsync(ct).ConfigureAwait(false);
        return (detected.Installed, detected.Version, detected.ExecutablePath);
    }

    internal static string ComputePlanDigest(string channelId, string action, string officialSource, string commandSummary)
    {
        byte[] bytes = Encoding.UTF8.GetBytes($"v1|{channelId}|{action}|{officialSource}|{commandSummary}");
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private static bool FixedTimeEqualsAscii(string a, string b)
    {
        byte[] ba = Encoding.UTF8.GetBytes(a);
        byte[] bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private static void PruneExpiredTickets()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach ((string key, IssuedTicket val) in PendingTickets)
        {
            if (now > val.ExpiresAt)
                PendingTickets.TryRemove(key, out _);
        }
        if (PendingTickets.Count >= MaxPendingTickets)
        {
            foreach (string key in PendingTickets.OrderBy(kv => kv.Value.ExpiresAt).Take(PendingTickets.Count - MaxPendingTickets + 1).Select(kv => kv.Key))
                PendingTickets.TryRemove(key, out _);
        }
    }

    private static AllowlistedCommand? ResolveAllowlistedCommand(string channelId, string action, string? detectedExe) =>
        (channelId, action) switch
        {
            ("t3-code", "update") => new AllowlistedCommand(
                "T3 Code CLI / 桌面组件",
                "T3 Code 官方自更新通道（t3 update）",
                CanExecuteAutomatically: !string.IsNullOrWhiteSpace(detectedExe),
                CommandName: "t3",
                Arguments: ["update", "--yes"],
                DisplaySummary: "t3 update --yes",
                Note: "调用官方 t3 CLI 自更新（Apeiform 仅检测本地版本，不额外请求远端版本接口）。"),

            ("t3-code", "install") => new AllowlistedCommand(
                "T3 Code 桌面版",
                "T3 Code 官方网站（https://t3.codes）",
                CanExecuteAutomatically: false,
                CommandName: null,
                Arguments: [],
                DisplaySummary: "请通过官方安装器安装 T3 Code 桌面版（https://t3.codes）",
                Note: "遵循合规原则，禁止静默下载不明来源二进制；请使用官方安装器安装后点击「重新检测」。"),

            ("antigravity", _) => new AllowlistedCommand(
                "Antigravity（由 T3 Code 托管）",
                "T3 Code 官方组件",
                CanExecuteAutomatically: false,
                CommandName: null,
                Arguments: [],
                DisplaySummary: "由 T3 Code 组件统一维护（无独立 agy CLI）",
                Note: "Antigravity 渠道经 T3 Code 官方 provider 触达，请在 T3 Code 渠道执行更新。"),

            ("dsh", _) => new AllowlistedCommand(
                "DeepSeek Harness (DSH)",
                "DeepSeek Harness 官方桌面安装器",
                CanExecuteAutomatically: false,
                CommandName: null,
                Arguments: [],
                DisplaySummary: "请通过 DeepSeek Harness 官方安装器或应用内更新升级",
                Note: "DSH 随官方桌面端分发，禁止静默抓取未知安装包；升级完成后点击「重新检测」。"),

            ("codex", "install") or ("codex", "update") => new AllowlistedCommand(
                "OpenAI Codex CLI (ChatGPT / Codex)",
                "npm 官方源 (@openai/codex)",
                CanExecuteAutomatically: true,
                CommandName: "npm",
                Arguments: ["install", "-g", "@openai/codex@latest"],
                DisplaySummary: "npm install -g @openai/codex@latest",
                Note: "通过官方 npm 包安装或更新 Codex CLI，保留本机既有登录态（Apeiform 不预查远端最新版本号）。"),

            ("opencode", "install") or ("opencode", "update") => new AllowlistedCommand(
                "OpenCode CLI",
                "npm 官方源 (opencode-ai)",
                CanExecuteAutomatically: true,
                CommandName: "npm",
                Arguments: ["install", "-g", "opencode-ai@latest"],
                DisplaySummary: "npm install -g opencode-ai@latest",
                Note: "通过官方 npm 包安装或更新 OpenCode CLI，不读取或修改凭证文件。"),

            ("claude", "install") => new AllowlistedCommand(
                "Claude Code CLI",
                "Windows Package Manager 官方源 (Anthropic.ClaudeCode)",
                CanExecuteAutomatically: true,
                CommandName: "winget",
                Arguments: ["install", "--id", "Anthropic.ClaudeCode", "--exact", "--accept-package-agreements", "--accept-source-agreements"],
                DisplaySummary: "winget install --id Anthropic.ClaudeCode --exact",
                Note: "通过官方 WinGet 源安装 Claude Code CLI（需单独官方订阅）。"),

            ("claude", "update") => new AllowlistedCommand(
                "Claude Code CLI",
                "Windows Package Manager 官方源 (Anthropic.ClaudeCode)",
                CanExecuteAutomatically: true,
                CommandName: "winget",
                Arguments: ["upgrade", "--id", "Anthropic.ClaudeCode", "--exact", "--accept-package-agreements", "--accept-source-agreements"],
                DisplaySummary: "winget upgrade --id Anthropic.ClaudeCode --exact",
                Note: "通过官方 WinGet 源更新 Claude Code CLI（不预查远端最新版本号）。"),

            ("blender-mcp", "install") or ("blender-mcp", "update") => new AllowlistedCommand(
                "Blender Lab 官方 MCP 服务 (blender-mcp)",
                $"Blender Lab 官方仓库 ({BlenderModelingCatalog.OfficialMcpRepoUrl} @ {BlenderModelingCatalog.OfficialMcpPinnedTag})",
                CanExecuteAutomatically: true,
                CommandName: "uv",
                Arguments:
                [
                    "tool", "install", "--force", "--from",
                    $"git+{BlenderModelingCatalog.OfficialMcpRepoUrl}.git@{BlenderModelingCatalog.OfficialMcpPinnedTag}#subdirectory=mcp",
                    "blender-mcp",
                ],
                DisplaySummary: $"uv tool install --force --from git+{BlenderModelingCatalog.OfficialMcpRepoUrl}.git@{BlenderModelingCatalog.OfficialMcpPinnedTag}#subdirectory=mcp blender-mcp",
                Note: "仅通过 uv 安装 Blender Lab 官方 MCP stdio 服务，绝不修改您的 Blender 插件或偏好设置目录。"),

            _ => null,
        };

    private static string? ResolveAllowedHostExecutable(string commandName, string? detectedExe)
    {
        if (string.Equals(commandName, "t3", StringComparison.OrdinalIgnoreCase))
            return !string.IsNullOrWhiteSpace(detectedExe) && File.Exists(detectedExe) ? detectedExe : null;

        string? rawPath = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(rawPath))
            return null;

        string[] exts = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat"] : [string.Empty];
        foreach (string dir in rawPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string cleanDir = dir.Trim('"');
            if (!Directory.Exists(cleanDir)) continue;
            foreach (string ext in exts)
            {
                string candidate = Path.Combine(cleanDir, commandName + ext);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
        }
        return null;
    }

    private static string NormalizeAction(string action) => (action ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "install" => "install",
        "update" => "update",
        _ => throw new BackendException("invalid-payload", "Component action must be 'install' or 'update'."),
    };
}
