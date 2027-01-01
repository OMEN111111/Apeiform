namespace Apeiform.Contracts;

public sealed record WorkflowBinding(string Node, string Input, string Source, int Index, bool Required = true);

public sealed record WorkflowOutputEndpoint(string Node, string? Label = null, int? ExpectedCount = null);

public sealed record ComfyFieldSpec(string Type, string[]? Choices = null, double? Min = null, double? Max = null, double? Step = null,
    string? RawType = null);

public sealed record ProviderModel(string Id, string Name, string? Workflow = null,
    WorkflowBinding[]? Bindings = null, string[]? Outputs = null, ProviderPrice? Price = null,
    string[]? Ignored = null, Dictionary<string, Dictionary<string, ComfyFieldSpec>>? Schema = null,
    WorkflowOutputEndpoint[]? OutputEndpoints = null, string[]? Pinned = null, string[]? DefaultsOnly = null,
    int? BindingVersion = null);

public sealed record DetectedComfyInstall(string Endpoint, string? PythonPath = null, string? EntryPoint = null,
    string? PackagesDirectory = null, string? ModelsConfig = null, int IdleSeconds = 300, bool StartOnDemand = true,
    bool Cpu = false, bool Offline = false);

public sealed record ProviderNodeInfoRequest(Guid? Id = null, string? Endpoint = null, string[]? ClassTypes = null);

public sealed record ProviderPrice(decimal PerOutput, string Currency, string Version, string Source);

public sealed record JsonApiMapping(string SubmitPath, string RequestTemplate, string ResultPath, string ResultExtension,
    string? ModelsPath = null, string? ModelListPath = null, string? JobIdPath = null,
    string? StatusPath = null, string? StatePath = null, string? SuccessState = null,
    string? FailureState = null, string? CancelPath = null, string? ActualCostPath = null, string? Currency = null,
    string? ResultDataKey = null, string? ResultUrlKey = null, string? BalancePath = null,
    string? BalanceValuePath = null, decimal? LowBalanceThreshold = null);

public sealed record ProviderProfile(Guid Id, Guid Revision, string Name, string Kind, string Category, string Endpoint,
    string? Header, bool HasCredential, ProviderModel[] Models, JsonApiMapping? Api = null, ManagedComfySettings? Managed = null,
    bool? Enabled = null);

public sealed record ManagedComfySettings(string PythonPath, string EntryPoint, bool StartOnDemand, int IdleSeconds,
    bool Cpu = false, string? PackagesDirectory = null, string? ModelsConfig = null, bool Offline = false);

public sealed record ManagedComfyStatus(bool Reachable, bool Owned);

// Credentials are accepted only by the application settings operation. Profile responses never contain them.
public sealed record SaveProviderRequest(ProviderProfile Profile, string? Credential = null, bool ClearCredential = false);
public sealed record ProviderRequest(Guid Id);
public sealed record ProviderWorkflowFileRequest(Guid Id, string File);
public sealed record ProviderWorkflowFile(string Name, string Graph);
public sealed record DiscoveredModel(string Id, string Name);
public sealed record ProviderDiagnostic(bool Reachable, string? Version, DiscoveredModel[] Models, ProviderBalance? Balance = null);

public sealed record ProviderBalance(decimal Amount, string Currency, DateTimeOffset ObservedAt, bool Low, string BalanceKind = "currency");

public sealed record TaskCostSummary(Guid CanvasId, string CanvasName, Guid? AccountId, string AccountName, string ModelId,
    string ModelName, string? Currency, int Count, decimal Estimated, decimal Actual, int Unestimated, int Unconfirmed);

// This binding belongs to the immutable execution record. An active profile supplies the connection and authentication.
public sealed record FrozenProvider(Guid Id, Guid Revision, string Name, string Kind, string ModelName,
    string? Workflow = null, string? Currency = null, ProviderPrice? Price = null);
