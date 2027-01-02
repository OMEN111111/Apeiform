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
    T3CodeCli,
    AntigravityViaT3,
    DshHeadless,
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

public sealed record AgentModelParamCapabilities(
    bool SupportsContextWindow = true,
    bool SupportsMaxOutputTokens = false,
    bool SupportsImageInput = false,
    bool SupportsReasoningEffort = false);

public sealed record AgentModelConfig(
    string ModelId,
    string? DisplayName = null,
    bool IsUserAdded = false,
    int? ContextWindow = null,
    int? MaxOutputTokens = null,
    string[]? InputTypes = null,
    string[]? ReasoningEfforts = null,
    string? DefaultReasoningEffort = null,
    bool? LastVerifiedOk = null,
    string? LastVerifiedReason = null,
    DateTimeOffset? LastVerifiedAt = null);

public sealed record AgentModelInfo(
    string ModelId,
    string DisplayName,
    string? ProviderLabel = null,
    string? Description = null,
    bool IsDefault = false,
    string? DefaultReasoningEffort = null,
    bool Verified = true,
    string? Source = null,
    bool UserConfirmed = false,
    bool IsUserAdded = false,
    int? ContextWindow = null,
    int? MaxOutputTokens = null,
    string[]? InputTypes = null,
    string[]? ReasoningEfforts = null,
    bool? LastVerifiedOk = null,
    string? LastVerifiedReason = null,
    DateTimeOffset? LastVerifiedAt = null);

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
    DateTimeOffset CreatedAt = default,
    string? ChannelId = null,
    string? ChannelName = null,
    string? ModelId = null);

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
    AgentPlanEntry[]? Plan = null,
    AgentCanvasMutationSummary? CanvasChange = null);

public sealed record AgentListModelsRequest(string ProviderId, string? ProjectPath = null);

public sealed record AgentUpdateSessionModeRequest(
    string ManifestPath,
    Guid SessionId,
    string PermissionMode,
    string? ModelId = null,
    string? ChannelId = null);

public sealed record AgentListSessionsRequest(string ManifestPath);

public sealed record AgentCreateSessionRequest(
    string ManifestPath,
    string ChannelId,
    string? Title = null,
    Guid? CanvasId = null,
    string? ModelId = null,
    string PermissionMode = "ask");

public sealed record AgentSessionHistoryRequest(string ManifestPath, Guid SessionId);

public sealed record AgentConfirmedCatalogModel(
    string ChannelId,
    string AccountId,
    string ModelSlug);

public sealed record AgentDeleteSessionRequest(
    string ManifestPath,
    Guid SessionId,
    string? ForceDeleteTicket = null,
    string? ForceDeleteDigestSha256 = null);

public sealed record AgentDeleteRemotePlanRequest(
    string ManifestPath,
    Guid SessionId);

public sealed record AgentDeleteRemotePlan(
    string ManifestPath,
    Guid SessionId,
    string ChannelId,
    string ChannelName,
    Guid ActiveTurnId,
    string? ExternalSessionId,
    string PlanDigestSha256,
    string WarningMessage);

public sealed record AgentDeleteRemoteIssueTicketRequest(
    string ManifestPath,
    Guid SessionId,
    string ExpectedPlanDigestSha256);

public sealed record AgentDeleteRemoteTicket(
    string ManifestPath,
    Guid SessionId,
    Guid ActiveTurnId,
    string PlanDigestSha256,
    string ConfirmationTicket,
    DateTimeOffset ExpiresAt);

public sealed record AgentRenameSessionRequest(string ManifestPath, Guid SessionId, string Title);

public sealed record AgentSendPromptRequest(
    string ManifestPath,
    Guid SessionId,
    string Prompt,
    Guid? TurnId = null,
    string? ModelOverride = null,
    string? AttachedContextJson = null,
    bool WaitForCompletion = false,
    string? ChannelOverride = null,
    string? ReasoningEffort = null);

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

public sealed record AgentAccountOption(
    string AccountId,
    string DisplayName,
    string? Driver = null,
    string? Plan = null,
    string? Summary = null);

public sealed record AgentChannelRecord(
    string Id,
    AgentProviderKind Kind,
    string DisplayName,
    bool Added,
    bool Enabled,
    bool IsDefault,
    string? AccountId,
    string? DefaultModelId,
    string Status,
    string? ComponentVersion,
    string UpdateStatus,
    string? ExecutablePath,
    AgentAuthState AuthState,
    bool Installed,
    bool Implemented,
    bool HostRunning,
    string? DependencyChannelId,
    bool DependencyReady,
    AgentModelInfo[] Models,
    AgentAccountOption[] Accounts,
    string[] Warnings,
    AgentPermissionModeSupport? PermissionModes,
    string? LoginCommandHint,
    string? InstallSourceHint,
    DateTimeOffset UpdatedAt,
    bool SupportsCancel = true,
    string? ModelsSource = null,
    DateTimeOffset? ModelsCachedAt = null,
    AgentConfirmedCatalogModel[]? ConfirmedModels = null,
    bool SupportsMcpInjection = false,
    string? ManualModelId = null,
    bool Available = false,
    string? UnavailableReason = null,
    DateTimeOffset? LastVerifiedAt = null,
    AgentModelParamCapabilities? ModelParamCapabilities = null,
    bool SupportsRealVerify = false);

public sealed record AgentChannelProbeRequest(string ChannelId, string? AccountId = null, string? ProjectPath = null);

public sealed record AgentChannelProbeResult(
    AgentChannelRecord Channel,
    bool Reachable,
    string? Message = null);

public sealed record AgentChannelVerifyRequest(
    string ChannelId,
    string? ModelId = null,
    string? AccountId = null,
    string? ProjectPath = null);

public sealed record AgentChannelVerifyResult(
    AgentChannelRecord Channel,
    bool Available,
    string? ModelId,
    string Message,
    long ElapsedMs,
    string CostNote);

public sealed record AgentChannelModelsUpdateRequest(
    string ChannelId,
    AgentModelConfig[] Models,
    string? DefaultModelId = null,
    string? ProjectPath = null);

public sealed record AgentChannelSaveRequest(
    string Id,
    string? DisplayName = null,
    bool Enabled = true,
    bool Added = true,
    bool SetAsDefault = false,
    string? AccountId = null,
    string? DefaultModelId = null,
    string? ManualModelId = null,
    string? ProjectPath = null);

public sealed record AgentCatalogConfirmPlanRequest(
    string ChannelId,
    string? AccountId = null,
    bool Revoke = false,
    string? ProjectPath = null);

public sealed record AgentCatalogConfirmPlan(
    string ChannelId,
    string? AccountId,
    bool Revoke,
    bool Allowed,
    AgentConfirmedCatalogModel[] TargetModels,
    string Summary,
    string? PlanDigestSha256 = null,
    string? Note = null);

public sealed record AgentCatalogIssueTicketRequest(
    string ChannelId,
    string? AccountId,
    bool Revoke,
    string ExpectedPlanDigestSha256,
    string? ProjectPath = null);

public sealed record AgentCatalogConfirmTicket(
    string ChannelId,
    string? AccountId,
    bool Revoke,
    string PlanDigestSha256,
    string ConfirmationTicket,
    DateTimeOffset ExpiresAt);

public sealed record AgentCatalogApplyRequest(
    string ChannelId,
    string? AccountId,
    bool Revoke,
    string ConfirmationTicket,
    string PlanDigestSha256,
    string? ProjectPath = null);

public sealed record AgentChannelDeleteRequest(string Id);

public sealed record AgentChannelToggleRequest(string Id, bool Enabled);

public sealed record AgentChannelDefaultRequest(string Id, string? DefaultModelId = null);

public sealed record AgentLaunchHostRequest(string ChannelId);

public sealed record AgentLaunchHostResult(
    string ChannelId,
    bool Launched,
    bool Running,
    string Method,
    string Message);

public sealed record AgentComponentPlanRequest(string ChannelId, string Action);

public sealed record AgentComponentPlan(
    string ChannelId,
    string ComponentName,
    string Action,
    bool Allowed,
    bool CanExecuteAutomatically,
    string OfficialSource,
    string CommandSummary,
    string? CurrentVersion,
    string Status,
    string Note,
    string? PlanDigestSha256 = null);

public sealed record AgentComponentIssueTicketRequest(
    string ChannelId,
    string Action,
    string ExpectedPlanDigestSha256);

public sealed record AgentComponentTicket(
    string ChannelId,
    string Action,
    string PlanDigestSha256,
    string ConfirmationTicket,
    DateTimeOffset ExpiresAt);

public sealed record AgentComponentExecuteRequest(
    string ChannelId,
    string Action,
    string ConfirmationTicket,
    string PlanDigestSha256,
    bool DryRun = false);

public sealed record AgentComponentExecuteResult(
    string ChannelId,
    string Action,
    bool Succeeded,
    bool DryRun,
    int ExitCode,
    string CommandSummary,
    string Log,
    string? DetectedVersion = null,
    string? ErrorMessage = null);
