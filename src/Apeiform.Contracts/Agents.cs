using System.Text.Json.Serialization;

namespace Apeiform.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AgentAuthState
{
    LoggedIn,
    LoggedOut,
    Unknown,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AgentProviderKind
{
    OpenCodeAcp,
    CodexAppServer,
    ClaudeCodeCli,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AgentEventKind
{
    TextDelta,
    ThinkingDelta,
    ToolCallStart,
    ToolCallUpdate,
    ToolCallResult,
    Plan,
    PermissionRequest,
    Status,
    Completed,
    Error,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AgentPermissionDecision
{
    AllowOnce,
    AllowForSession,
    Deny,
}

public sealed record AgentCapabilities(
    bool SupportsAcp,
    bool SupportsResume,
    bool SupportsCancel,
    bool SupportsMcpInjection,
    bool SupportsImageInput,
    bool SupportsThinkingStream);

/// <summary>
/// Which Apeiform permission modes a channel genuinely enforces. Unsupported modes are disabled in the
/// panel with an explanation rather than presented as functional.
/// </summary>
public sealed record AgentPermissionModeSupport(
    bool Plan,
    bool Ask,
    bool AutoSafe,
    string? PlanNote = null,
    string? AskNote = null,
    string? AutoSafeNote = null)
{
    public bool Supports(string mode) => (mode ?? "ask").Trim().ToLowerInvariant() switch
    {
        "plan" => Plan,
        "auto-safe" => AutoSafe,
        _ => Ask,
    };
}

public sealed record AgentProviderInfo(
    string Id,
    string Name,
    AgentProviderKind Kind,
    bool Installed,
    bool Implemented,
    string? ExecutablePath,
    string? Version,
    AgentAuthState AuthState,
    string? LoginCommandHint,
    string? InstallCommandHint,
    AgentCapabilities Capabilities,
    string[] Warnings,
    AgentPermissionModeSupport? PermissionModes = null);

public sealed record AgentModelInfo(
    string ModelId,
    string DisplayName,
    string? ProviderLabel = null,
    string? Description = null,
    bool IsDefault = false,
    string? DefaultReasoningEffort = null);

public sealed record AgentModelListResult(
    string ProviderId,
    AgentModelInfo[] Models,
    string? Warning = null);

public sealed record AgentSession(
    Guid SessionId,
    string Title,
    Guid? CanvasId,
    string ChannelId,
    string ChannelKind,
    string ChannelName,
    string ModelId,
    string PermissionMode,
    string? ExternalSessionId,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record AgentMessage(
    Guid MessageId,
    Guid SessionId,
    Guid TurnId,
    long Sequence,
    string Role,
    string ContentMarkdown,
    string? ThinkingText = null,
    string? AttachedContextJson = null,
    string Status = "completed",
    string? ErrorCode = null,
    string? ErrorMessage = null,
    DateTimeOffset CreatedAt = default);

public sealed record AgentSessionHistory(
    AgentSession Session,
    AgentMessage[] Messages);

public sealed record AgentToolCallInfo(
    string CallId,
    string ToolName,
    string? Kind = null,
    string? Title = null,
    string? Status = null,
    string? ArgumentsJson = null,
    string? ResultJson = null);

public sealed record AgentPermissionOption(
    string OptionId,
    string Name,
    string? Kind = null);

public sealed record AgentPlanEntry(
    string Content,
    string? Status = null,
    string? Priority = null);

public sealed record AgentPermissionRequestInfo(
    string RequestId,
    Guid SessionId,
    string ToolName,
    string? Title = null,
    string? ArgumentsJson = null,
    string ArgumentsSha256 = "",
    AgentPermissionOption[]? Options = null,
    DateTimeOffset? ExpiresAt = null);

public sealed record AgentStreamEvent(
    long Sequence,
    Guid SessionId,
    Guid TurnId,
    AgentEventKind Kind,
    DateTimeOffset Timestamp,
    string? DeltaText = null,
    AgentToolCallInfo? ToolCall = null,
    AgentPermissionRequestInfo? Permission = null,
    string? StopReason = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    AgentPlanEntry[]? Plan = null);

public sealed record AgentListModelsRequest(string ProviderId);

public sealed record AgentUpdateSessionModeRequest(
    string ManifestPath,
    Guid SessionId,
    string PermissionMode,
    string? ModelId = null);

public sealed record AgentListSessionsRequest(string ManifestPath);

public sealed record AgentCreateSessionRequest(
    string ManifestPath,
    string ChannelId,
    string? Title = null,
    Guid? CanvasId = null,
    string? ModelId = null,
    string PermissionMode = "ask");

public sealed record AgentSessionHistoryRequest(string ManifestPath, Guid SessionId);

public sealed record AgentDeleteSessionRequest(string ManifestPath, Guid SessionId);

public sealed record AgentRenameSessionRequest(string ManifestPath, Guid SessionId, string Title);

public sealed record AgentSendPromptRequest(
    string ManifestPath,
    Guid SessionId,
    string Prompt,
    Guid? TurnId = null,
    string? ModelOverride = null,
    string? AttachedContextJson = null,
    bool WaitForCompletion = false);

public sealed record AgentSendPromptResult(
    Guid SessionId,
    Guid TurnId,
    Guid UserMessageId,
    Guid AssistantMessageId,
    string Status,
    string ContentMarkdown,
    string? ThinkingText,
    AgentStreamEvent[] Events,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record AgentCancelTurnRequest(string ManifestPath, Guid SessionId, Guid? TurnId = null);

public sealed record AgentPollEventsRequest(string ManifestPath, Guid SessionId, long AfterSequence = 0);

public sealed record AgentEventBatch(
    Guid SessionId,
    long LastSequence,
    bool Active,
    AgentStreamEvent[] Events);

public sealed record AgentPermissionDecisionRequest(
    string ManifestPath,
    Guid SessionId,
    string RequestId,
    AgentPermissionDecision Decision,
    string ArgumentsSha256,
    string? OptionId = null);
