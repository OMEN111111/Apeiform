using Apeiform.Contracts;

namespace Apeiform.Backend.Agents;

public sealed class ClaudeCodeAdapter : IAgentAdapter
{
    public string ProviderId => "claude";

    public string DisplayName => "Claude Code";

    public AgentProviderKind Kind => AgentProviderKind.ClaudeCodeCli;

    public bool IsImplemented => false;

    /// <summary>Claude Code has no ACP; stream-json headless mode is not wired and the account is not subscribed.</summary>
    public AgentPermissionModeSupport PermissionModeSupport { get; } = new(
        Plan: false,
        Ask: false,
        AutoSafe: false,
        AskNote: "Claude Code 渠道尚未实现（本机未订阅，所需本机接口未接入）。",
        PlanNote: "Claude Code 渠道尚未实现。",
        AutoSafeNote: "Claude Code 渠道尚未实现。");

    public async Task<AgentProviderInfo> DetectAsync(CancellationToken ct = default)
    {
        AgentProviderInfo info = await AgentCliDetector.DetectClaudeAsync(ct).ConfigureAwait(false);
        return info with { PermissionModes = PermissionModeSupport };
    }

    public Task<AgentModelListResult> ListModelsAsync(CancellationToken ct = default) =>
        Task.FromResult(new AgentModelListResult(
            ProviderId,
            [],
            "Claude Code 渠道尚未接入：本机未订阅，且当前命令行工具不提供所需本机接口。"));

    public Task<IAgentRuntimeSession> OpenSessionAsync(
        string projectRoot,
        string? modelId,
        Func<AgentStreamEvent, Task> onEvent,
        Func<AgentPermissionRequestInfo, CancellationToken, Task<AcpPermissionReply>> onPermission,
        AgentSessionOpenOptions? options = null,
        CancellationToken ct = default) =>
        Task.FromException<IAgentRuntimeSession>(new BackendException(
            "agent-not-implemented",
            "Claude Code 渠道尚未实现：本机未订阅，且当前命令行工具不提供所需本机接口。"));
}
