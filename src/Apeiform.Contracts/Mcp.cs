using System.Text.Json;

namespace Apeiform.Contracts;

public sealed record McpChannelSupportInfo(
    string ChannelId,
    string DisplayName,
    bool Supported,
    string Transport,
    string StatusLabel,
    string Note);

public sealed record McpGrantInfo(
    string TokenId,
    string ManifestPath,
    string ProjectName,
    Guid SessionId,
    string ChannelId,
    Guid? CanvasId,
    string PermissionMode,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    bool Revoked);

public sealed record McpServerStatusInfo(
    bool Enabled,
    string Transport,
    bool NetworkPortOpened,
    string? ExecutablePath,
    bool ExecutableAvailable,
    string? ActiveProjectPath,
    McpGrantInfo[] ActiveGrants,
    McpChannelSupportInfo[] ChannelSupport);

public sealed record McpSetEnabledRequest(bool Enabled);

public sealed record McpRevokeGrantRequest(string TokenId);

public sealed record McpToolCallRequest(
    string ToolName,
    JsonElement Arguments);

public sealed record AgentCanvasMutationSummary(
    Guid CanvasId,
    Guid TurnId,
    Guid[] AddedNodeIds,
    Guid[] ModifiedNodeIds,
    Guid[] DeletedNodeIds,
    int AddedEdges,
    int RemovedEdges,
    int ManifestItemsChanged,
    string SummaryText,
    long? NewCanvasRevision = null);

public sealed record McpToolCallResponse(
    bool Ok,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    JsonElement? Result = null,
    AgentCanvasMutationSummary? CanvasChange = null);

public sealed record AgentCanvasOpLogEntry(
    Guid OpId,
    Guid SessionId,
    Guid TurnId,
    Guid? CanvasId,
    string ToolName,
    string RiskLevel,
    string Decision,
    string Summary,
    string? DetailsJson,
    DateTimeOffset CreatedAt);

public sealed record AgentTurnCanvasChangeRecord(
    Guid SnapshotId,
    Guid SessionId,
    Guid TurnId,
    Guid CanvasId,
    long BeforeRevision,
    long AfterRevision,
    Guid[] CreatedNodeIds,
    Guid[] ModifiedNodeIds,
    Guid[] DeletedNodeIds,
    int AddedEdgesCount,
    int RemovedEdgesCount,
    int ManifestItemsChangedCount,
    Guid[] CreatedManifestIds,
    Guid[] AffectedManifestIds,
    bool Undone,
    DateTimeOffset? UndoneAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool Invalidated = false,
    DateTimeOffset? InvalidatedAt = null);

public sealed record AgentCanvasHistoryRequest(
    string ManifestPath,
    Guid SessionId,
    Guid? TurnId = null,
    int Limit = 50);

public sealed record AgentCanvasHistoryResult(
    AgentTurnCanvasChangeRecord[] Turns,
    AgentCanvasOpLogEntry[] Operations);

public sealed record AgentCanvasUndoTurnRequest(
    string ManifestPath,
    Guid SessionId,
    Guid TurnId,
    bool ForceIfModified = false);

public sealed record AgentCanvasUndoTurnResult(
    bool Undone,
    Guid CanvasId,
    long RestoredRevision,
    ProjectSnapshot Project,
    AgentTurnCanvasChangeRecord TurnSummary);

public sealed record AgentUpdateCanvasSelectionRequest(
    string ManifestPath,
    Guid CanvasId,
    Guid[] SelectedNodeIds);
