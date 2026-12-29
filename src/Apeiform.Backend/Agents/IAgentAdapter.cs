using Apeiform.Contracts;

namespace Apeiform.Backend.Agents;

public interface IAgentRuntimeSession : IAsyncDisposable
{
    string? ExternalSessionId { get; }

    bool IsRunning { get; }

    Task<string> SendPromptAsync(Guid sessionId, Guid turnId, string prompt, CancellationToken ct = default);

    Task CancelTurnAsync(CancellationToken ct = default);

    Task CloseAsync(CancellationToken ct = default);
}

public interface IAgentAdapter
{
    string ProviderId { get; }

    string DisplayName { get; }

    AgentProviderKind Kind { get; }

    bool IsImplemented { get; }

    Task<AgentProviderInfo> DetectAsync(CancellationToken ct = default);

    Task<AgentModelListResult> ListModelsAsync(CancellationToken ct = default);

    Task<IAgentRuntimeSession> OpenSessionAsync(
        string projectRoot,
        string? modelId,
        Func<AgentStreamEvent, Task> onEvent,
        Func<AgentPermissionRequestInfo, CancellationToken, Task<AcpPermissionReply>> onPermission,
        CancellationToken ct = default);
}
