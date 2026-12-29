using Apeiform.Contracts;

namespace Apeiform.Backend.Agents;

public sealed class CodexAdapter : IAgentAdapter
{
    public string ProviderId => "codex";

    public string DisplayName => "Codex";

    public AgentProviderKind Kind => AgentProviderKind.CodexAppServer;

    public bool IsImplemented => false;

    public Task<AgentProviderInfo> DetectAsync(CancellationToken ct = default) =>
        AgentCliDetector.DetectCodexAsync(ct);

    public Task<AgentModelListResult> ListModelsAsync(CancellationToken ct = default) =>
        Task.FromResult(new AgentModelListResult(
            ProviderId,
            [],
            "Codex 适配器在 v0.6.1 仅做 CLI 探测与接口预留，尚未接入模型列表与会话执行。"));

    public Task<IAgentRuntimeSession> OpenSessionAsync(
        string projectRoot,
        string? modelId,
        Func<AgentStreamEvent, Task> onEvent,
        Func<AgentPermissionRequestInfo, CancellationToken, Task<AcpPermissionReply>> onPermission,
        CancellationToken ct = default) =>
        Task.FromException<IAgentRuntimeSession>(new BackendException(
            "agent-not-implemented",
            "Codex 适配器尚未实现（v0.6.1 仅完成本机探测与接口预留，计划后续通过 codex app-server 接入）。"));
}
