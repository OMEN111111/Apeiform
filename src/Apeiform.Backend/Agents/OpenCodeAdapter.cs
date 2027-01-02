using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Nodes;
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
                "读取 OpenCode 模型列表超时，请确认本机 OpenCode 已配置模型后重试。");
        }

        if (run.ExitCode != 0 || !string.IsNullOrWhiteSpace(run.LaunchError))
        {
            return new AgentModelListResult(
                ProviderId,
                [],
                "未能读取 OpenCode 模型列表，请确认本机 OpenCode 已配置模型后重试。");
        }

        AgentModelInfo[] models = ParseModelList(run.StdOut);
        string? warning = models.Length == 0 ? "OpenCode 未返回可用模型，请先完成本机 OpenCode 的模型配置。" : null;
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
            models.Add(new AgentModelInfo(
                rawLine,
                rawLine,
                providerLabel,
                Description: "来自本机 OpenCode 模型列表",
                Source: "opencode-models"));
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
            onPermission,
            BuildEnvironment(modelId, options?.McpServer, options));
        try
        {
            client.Start();
            await client.InitializeAsync(ct).ConfigureAwait(false);
            string externalSessionId = await client.NewSessionAsync(projectRoot, ct).ConfigureAwait(false);
            return new OpenCodeRuntimeSession(client, externalSessionId, modelId);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static IReadOnlyDictionary<string, string>? BuildEnvironment(string? modelId, McpLaunchBinding? mcp, AgentSessionOpenOptions? options = null)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        string? configContent = BuildConfigContent(modelId, mcp, options);
        if (configContent is not null)
            environment["OPENCODE_CONFIG_CONTENT"] = configContent;
        if (mcp is not null)
        {
            foreach ((string key, string value) in mcp.EnvironmentVariables)
                environment[key] = value;
        }
        return environment.Count == 0 ? null : environment;
    }

    private static string? BuildConfigContent(string? modelId, McpLaunchBinding? mcp, AgentSessionOpenOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(modelId) && mcp is null)
            return null;

        JsonObject root = new();
        string? existing = Environment.GetEnvironmentVariable("OPENCODE_CONFIG_CONTENT");
        if (!string.IsNullOrWhiteSpace(existing))
        {
            try
            {
                if (JsonNode.Parse(existing) is JsonObject parsed)
                    root = parsed;
            }
            catch (JsonException)
            {
                root = new JsonObject();
            }
        }

        if (!string.IsNullOrWhiteSpace(modelId))
        {
            string trimmedModel = modelId.Trim();
            root["model"] = trimmedModel;

            int slash = trimmedModel.IndexOf('/');
            bool hasModelOverrides = options is not null && (
                options.ContextWindow.HasValue ||
                options.MaxOutputTokens.HasValue ||
                options.InputTypes is { Length: > 0 } ||
                !string.IsNullOrWhiteSpace(options.ReasoningEffort));
            if (slash > 0 && slash + 1 < trimmedModel.Length && hasModelOverrides)
            {
                string provKey = trimmedModel[..slash];
                string modelKey = trimmedModel[(slash + 1)..];
                JsonObject providers = root["provider"] as JsonObject ?? new JsonObject();
                root["provider"] = providers;
                JsonObject provObj = providers[provKey] as JsonObject ?? new JsonObject();
                providers[provKey] = provObj;
                JsonObject modelsObj = provObj["models"] as JsonObject ?? new JsonObject();
                provObj["models"] = modelsObj;
                JsonObject modelObj = modelsObj[modelKey] as JsonObject ?? new JsonObject();
                modelsObj[modelKey] = modelObj;

                if (options!.ContextWindow.HasValue || options.MaxOutputTokens.HasValue)
                {
                    JsonObject limitObj = modelObj["limit"] as JsonObject ?? new JsonObject();
                    if (options.ContextWindow.HasValue) limitObj["context"] = options.ContextWindow.Value;
                    if (options.MaxOutputTokens.HasValue) limitObj["output"] = options.MaxOutputTokens.Value;
                    modelObj["limit"] = limitObj;
                }
                if (options.InputTypes is { Length: > 0 })
                {
                    JsonObject modalities = modelObj["modalities"] as JsonObject ?? new JsonObject();
                    var inputArr = new JsonArray();
                    foreach (string t in options.InputTypes) inputArr.Add(t);
                    modalities["input"] = inputArr;
                    modelObj["modalities"] = modalities;
                }
                if (!string.IsNullOrWhiteSpace(options.ReasoningEffort))
                {
                    JsonObject modelOpts = modelObj["options"] as JsonObject ?? new JsonObject();
                    modelOpts["reasoningEffort"] = options.ReasoningEffort.Trim().ToLowerInvariant();
                    modelObj["options"] = modelOpts;
                }
            }
        }

        if (mcp is not null)
        {
            JsonObject servers = root["mcp"] as JsonObject ?? new JsonObject();
            root["mcp"] = servers;

            var command = new JsonArray();
            command.Add(mcp.ExecutablePath);
            foreach (string argument in mcp.Arguments)
                command.Add(argument);

            var serverEnv = new JsonObject();
            foreach (string key in mcp.EnvironmentVariables.Keys)
                serverEnv[key] = "{env:" + key + "}";

            servers[mcp.ServerName] = new JsonObject
            {
                ["type"] = "local",
                ["command"] = command,
                ["environment"] = serverEnv,
                ["enabled"] = true,
            };
        }

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex AnsiPattern();

    [GeneratedRegex(@"^[\w.\-@:]+(?:/[\w.\-@:]+)*$")]
    private static partial Regex ModelIdPattern();

    [GeneratedRegex(@"^[-_.]+$")]
    private static partial Regex AllDashPattern();

    private sealed class OpenCodeRuntimeSession(AcpClient client, string externalSessionId, string? modelId) : IAgentRuntimeSession
    {
        public string? ExternalSessionId => externalSessionId;

        public bool IsRunning => client.IsRunning;

        public string? ModelId => string.IsNullOrWhiteSpace(modelId) ? null : modelId.Trim();

        public Task<string> SendPromptAsync(Guid sessionId, Guid turnId, string prompt, CancellationToken ct = default) =>
            client.SendPromptAsync(sessionId, turnId, externalSessionId, prompt, ct);

        public Task CancelTurnAsync(CancellationToken ct = default) =>
            client.CancelSessionAsync(externalSessionId, ct);

        public Task CloseAsync(CancellationToken ct = default) =>
            client.CloseSessionAsync(externalSessionId, ct);

        public ValueTask DisposeAsync() => client.DisposeAsync();
    }
}
