using Apeiform.Contracts;

namespace Apeiform.Backend.Agents;

public sealed class ClaudeCodeAdapter : IAgentAdapter
{
    public string ProviderId => "claude";

    public string DisplayName => "Claude Code";

    public AgentProviderKind Kind => AgentProviderKind.ClaudeCodeCli;

    public bool IsImplemented => false;

    /// <summary>Claude Code adapter is not yet implemented in this version.</summary>
    public AgentPermissionModeSupport PermissionModeSupport { get; } = new(
        Plan: false,
        Ask: false,
        AutoSafe: false,
        AskNote: "当前版本暂未接入 Claude Code 渠道。",
        PlanNote: "当前版本暂未接入 Claude Code 渠道。",
        AutoSafeNote: "当前版本暂未接入 Claude Code 渠道。");

    public async Task<AgentProviderInfo> DetectAsync(CancellationToken ct = default)
    {
        AgentProviderInfo info = await AgentCliDetector.DetectClaudeAsync(ct).ConfigureAwait(false);
        return info with { PermissionModes = PermissionModeSupport };
    }

    public Task<AgentModelListResult> ListModelsAsync(CancellationToken ct = default) =>
        Task.FromResult(new AgentModelListResult(
            ProviderId,
            [],
            "当前版本暂未接入 Claude Code 渠道。"));

    public Task<IAgentRuntimeSession> OpenSessionAsync(
        string projectRoot,
        string? modelId,
        Func<AgentStreamEvent, Task> onEvent,
        Func<AgentPermissionRequestInfo, CancellationToken, Task<AcpPermissionReply>> onPermission,
        AgentSessionOpenOptions? options = null,
        CancellationToken ct = default) =>
        Task.FromException<IAgentRuntimeSession>(new BackendException(
            "agent-not-implemented",
            "当前版本暂未接入 Claude Code 渠道。"));
}
