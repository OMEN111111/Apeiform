using Apeiform.Contracts;

namespace Apeiform.Backend.Agents;

public interface IAgentRuntimeSession : IAsyncDisposable
{
    string? ExternalSessionId { get; }

    bool IsRunning { get; }

    /// <summary>Model the live runtime thread was opened with (null when the channel has no model binding).</summary>
    string? ModelId { get; }

    Task<string> SendPromptAsync(Guid sessionId, Guid turnId, string prompt, CancellationToken ct = default);

    Task CancelTurnAsync(CancellationToken ct = default);

    Task CloseAsync(CancellationToken ct = default);
}

/// <summary>In-memory stdio MCP launch binding injected into supported Agent channels (secrets stay in EnvironmentVariables only).</summary>
public sealed record McpLaunchBinding(
    string ServerName,
    string ExecutablePath,
    string[] Arguments,
    IReadOnlyDictionary<string, string> EnvironmentVariables);

/// <summary>Options that the session manager passes when opening a runtime session.</summary>
public sealed record AgentSessionOpenOptions(
    string? ExternalSessionId = null,
    string? PermissionMode = null,
    string? AccountId = null,
    IReadOnlyCollection<AgentConfirmedCatalogModel>? ConfirmedModels = null,
    McpLaunchBinding? McpServer = null,
    string? ManualModelId = null,
    string? ReasoningEffort = null,
    int? ContextWindow = null,
    int? MaxOutputTokens = null,
    string[]? InputTypes = null,
    bool AllowUnverifiedProbe = false,
    string[]? AttachedImagePaths = null);

public interface IAgentAdapter
{
    string ProviderId { get; }

    string DisplayName { get; }

    AgentProviderKind Kind { get; }

    bool IsImplemented { get; }

    /// <summary>Permission modes this channel genuinely supports (used by the panel to disable unsupported options honestly).</summary>
    AgentPermissionModeSupport PermissionModeSupport { get; }

    Task<AgentProviderInfo> DetectAsync(CancellationToken ct = default);

    Task<AgentModelListResult> ListModelsAsync(CancellationToken ct = default);

    Task<IAgentRuntimeSession> OpenSessionAsync(
        string projectRoot,
        string? modelId,
        Func<AgentStreamEvent, Task> onEvent,
        Func<AgentPermissionRequestInfo, CancellationToken, Task<AcpPermissionReply>> onPermission,
        AgentSessionOpenOptions? options = null,
        CancellationToken ct = default);
}
