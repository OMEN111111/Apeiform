using System.Text.RegularExpressions;
using Apeiform.Contracts;

namespace Apeiform.Backend.Agents;

public sealed partial class OpenCodeAdapter : IAgentAdapter
{
    private static readonly TimeSpan ModelsTimeout = TimeSpan.FromSeconds(5);
    private static readonly HashSet<string> HeaderNoiseTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "models", "id", "name", "provider", "providers", "status"
    };

    private readonly AcpClientOptions _acpOptions;

    public OpenCodeAdapter(AcpClientOptions? acpOptions = null)
    {
        _acpOptions = acpOptions ?? new AcpClientOptions();
    }

    public string ProviderId => "opencode";

    public string DisplayName => "OpenCode";

    public AgentProviderKind Kind => AgentProviderKind.OpenCodeAcp;

    public bool IsImplemented => true;

    /// <summary>opencode ACP exposes no mode switch; every prompt is asked via session/request_permission (behaves as Ask).</summary>
    public AgentPermissionModeSupport PermissionModeSupport { get; } = new(
        Plan: false,
        Ask: true,
        AutoSafe: false,
        AskNote: "opencode ACP 无权限模式开关，所有工具调用逐次询问。",
        PlanNote: "opencode ACP 未提供只读模式。",
        AutoSafeNote: "opencode ACP 未提供受限自动模式。");

    public async Task<AgentProviderInfo> DetectAsync(CancellationToken ct = default)
    {
        AgentProviderInfo info = await AgentCliDetector.DetectOpenCodeAsync(ct).ConfigureAwait(false);
        return info with { PermissionModes = PermissionModeSupport };
    }

    public async Task<AgentModelListResult> ListModelsAsync(CancellationToken ct = default)
    {
        AgentProviderInfo detected = await DetectAsync(ct).ConfigureAwait(false);
        if (!detected.Installed || string.IsNullOrWhiteSpace(detected.ExecutablePath))
            return new AgentModelListResult(ProviderId, [], "未检测到 opencode CLI，无法获取模型列表。");

        // `opencode models` can block indefinitely when unauthenticated; enforce hard timeout and never fail fatally.
        CliRunResult run = await AgentProcessLauncher.RunCommandAsync(
            detected.ExecutablePath, ["models"], ModelsTimeout, ct).ConfigureAwait(false);
        if (run.TimedOut)
        {
            return new AgentModelListResult(
                ProviderId,
                [],
                "获取 opencode 模型列表超时（≤5s），可能尚未完成认证（请运行 opencode auth login）。");
        }

        if (run.ExitCode != 0 || !string.IsNullOrWhiteSpace(run.LaunchError))
        {
            return new AgentModelListResult(
                ProviderId,
                [],
                "未能获取 opencode 模型列表（命令返回异常，不阻塞会话配置）。");
        }

        AgentModelInfo[] models = ParseModelList(run.StdOut);
        string? warning = models.Length == 0 ? "opencode 未返回可用模型，请确认已完成模型渠道配置。" : null;
        return new AgentModelListResult(ProviderId, models, warning);
    }

    public static AgentModelInfo[] ParseModelList(string rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
            return [];

        var models = new List<AgentModelInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string cleaned = AnsiPattern().Replace(rawOutput, string.Empty);
        foreach (string rawLine in cleaned.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawLine.Length is 0 or > 160)
                continue;
            // Reject multi-column headers/prose lines and strictly validate model ID format.
            if (rawLine.Any(char.IsWhiteSpace) || !ModelIdPattern().IsMatch(rawLine) || AllDashPattern().IsMatch(rawLine))
                continue;
            if (HeaderNoiseTokens.Contains(rawLine) || !seen.Add(rawLine))
                continue;

            int slash = rawLine.IndexOf('/');
            string? providerLabel = slash > 0 ? rawLine[..slash] : null;
            models.Add(new AgentModelInfo(rawLine, rawLine, providerLabel));
        }

        return [.. models];
    }

    public async Task<IAgentRuntimeSession> OpenSessionAsync(
        string projectRoot,
        string? modelId,
        Func<AgentStreamEvent, Task> onEvent,
        Func<AgentPermissionRequestInfo, CancellationToken, Task<AcpPermissionReply>> onPermission,
        AgentSessionOpenOptions? options = null,
        CancellationToken ct = default)
    {
        AgentProviderInfo detected = await DetectAsync(ct).ConfigureAwait(false);
        if (!detected.Installed || string.IsNullOrWhiteSpace(detected.ExecutablePath))
        {
            throw new BackendException(
                "agent-not-installed",
                "未在本机检测到 opencode CLI。请先安装（例如 npm i -g opencode-ai）并执行 opencode auth login。");
        }

        if (!string.IsNullOrWhiteSpace(options?.PermissionMode) &&
            !AgentPermissionModes.Normalize(options.PermissionMode).Equals(AgentPermissionModes.Ask, StringComparison.Ordinal))
        {
            throw new BackendException(
                "agent-mode-unsupported",
                "opencode ACP 不支持该权限模式，请使用 Ask。");
        }

        var client = new AcpClient(
            detected.ExecutablePath,
            ["acp", "--cwd", projectRoot],
            projectRoot,
            _acpOptions,
            onEvent,
            onPermission);
        try
        {
            client.Start();
            await client.InitializeAsync(ct).ConfigureAwait(false);
            string externalSessionId = await client.NewSessionAsync(projectRoot, ct).ConfigureAwait(false);
            return new OpenCodeRuntimeSession(client, externalSessionId);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex AnsiPattern();

    [GeneratedRegex(@"^[\w.\-]+(/[\w.\-@:]+)?$")]
    private static partial Regex ModelIdPattern();

    [GeneratedRegex(@"^[-_.]+$")]
    private static partial Regex AllDashPattern();

    private sealed class OpenCodeRuntimeSession(AcpClient client, string externalSessionId) : IAgentRuntimeSession
    {
        public string? ExternalSessionId => externalSessionId;

        public bool IsRunning => client.IsRunning;

        public string? ModelId => null;

        public Task<string> SendPromptAsync(Guid sessionId, Guid turnId, string prompt, CancellationToken ct = default) =>
            client.SendPromptAsync(sessionId, turnId, externalSessionId, prompt, ct);

        public Task CancelTurnAsync(CancellationToken ct = default) =>
            client.CancelSessionAsync(externalSessionId, ct);

        public Task CloseAsync(CancellationToken ct = default) =>
            client.CloseSessionAsync(externalSessionId, ct);

        public ValueTask DisposeAsync() => client.DisposeAsync();
    }
}
