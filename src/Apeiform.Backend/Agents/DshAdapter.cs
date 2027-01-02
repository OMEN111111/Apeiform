using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Apeiform.Contracts;
using Microsoft.Win32.SafeHandles;

namespace Apeiform.Backend.Agents;

internal sealed record DshConfigSnapshot(
    string DefaultProvider,
    string DefaultModel,
    AgentModelInfo[] Models);

/// <summary>
/// DeepSeek Harness (DSH) headless CLI adapter (`dsh --profile headless --json -`).
/// Discovers models zero-quota via `dsh --profile headless --dump-config` (line-by-line sanitized parser,
/// discarding any credential lines), switches models via temporary UTF-8 (no BOM) `--patch` overlay,
/// manages process lifecycle with Windows JobObject, and handles DSH internal pwsh tool faults gracefully.
/// </summary>
public sealed partial class DshAdapter : IAgentAdapter
{
    public const string FallbackDefaultProvider = "default";
    public const string FallbackDefaultModel = "";
    internal static readonly TimeSpan ConfigProbeTimeout = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan TurnHardTimeout = TimeSpan.FromMinutes(5);

    public string ProviderId => "dsh";

    public string DisplayName => "DSH (DeepSeek Harness)";

    public AgentProviderKind Kind => AgentProviderKind.DshHeadless;

    public bool IsImplemented => true;

    public AgentPermissionModeSupport PermissionModeSupport { get; } = new(
        Plan: true,
        Ask: true,
        AutoSafe: false,
        PlanNote: "DSH 只读模式：仅只读分析，不写入工作区（推荐默认）。",
        AskNote: "DSH 使用独立工作区策略：不支持逐次审批，Apeiform 无法在应用层隔离项目数据目录与输出目录。",
        AutoSafeNote: "DSH 暂不支持按路径细粒度审批，安全自动模式已禁用。");

    public async Task<AgentProviderInfo> DetectAsync(CancellationToken ct = default)
    {
        var caps = new AgentCapabilities(
            SupportsAcp: false,
            SupportsResume: true,
            SupportsCancel: true,
            SupportsMcpInjection: false,
            SupportsImageInput: false,
            SupportsThinkingStream: true);

        string? cliPath = await AgentCliDetector.ResolveDshCliAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(cliPath))
        {
            return new AgentProviderInfo(
                Id: ProviderId,
                Name: DisplayName,
                Kind: Kind,
                Installed: false,
                Implemented: true,
                ExecutablePath: null,
                Version: null,
                AuthState: AgentAuthState.Unknown,
                LoginCommandHint: "打开 DeepSeek Harness 桌面版完成配置与登录",
                InstallCommandHint: "安装 DeepSeek Harness 官方安装包",
                Capabilities: caps,
                Warnings: ["未在本机检测到 dsh CLI（dsh.cmd）。"],
                PermissionModes: PermissionModeSupport);
        }

        var warnings = new List<string>();
        Task<(string? Version, bool TimedOut)> versionTask = AgentCliDetector.ProbeVersionPublicAsync(cliPath, ["--version"], ct);
        Task<(DshConfigSnapshot? Config, string? Error)> configTask = ProbeHeadlessConfigAsync(cliPath, ct);
        await Task.WhenAll(versionTask, configTask).ConfigureAwait(false);

        (string? version, bool versionTimedOut) = versionTask.Result;
        (DshConfigSnapshot? config, string? configErr) = configTask.Result;
        if (versionTimedOut)
            warnings.Add("获取 dsh --version 超时（≤4s）。");
        if (!string.IsNullOrWhiteSpace(configErr))
            warnings.Add(configErr);

        AgentAuthState auth = config is { Models.Length: > 0 }
            ? AgentAuthState.LoggedIn
            : AgentAuthState.Unknown;

        return new AgentProviderInfo(
            Id: ProviderId,
            Name: DisplayName,
            Kind: Kind,
            Installed: true,
            Implemented: true,
            ExecutablePath: cliPath,
            Version: version,
            AuthState: auth,
            LoginCommandHint: "打开 DeepSeek Harness 配置模型渠道",
            InstallCommandHint: "通过 DeepSeek Harness 官方客户端更新",
            Capabilities: caps,
            Warnings: [.. warnings],
            PermissionModes: PermissionModeSupport);
    }

    public async Task<AgentModelListResult> ListModelsAsync(CancellationToken ct = default)
    {
        string? cliPath = await AgentCliDetector.ResolveDshCliAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(cliPath))
            return new AgentModelListResult(ProviderId, [], "未检测到 DeepSeek Harness，无法读取模型列表。");

        (DshConfigSnapshot? config, string? err) = await ProbeHeadlessConfigAsync(cliPath, ct).ConfigureAwait(false);
        if (config is null || config.Models.Length == 0)
            return new AgentModelListResult(ProviderId, [], err ?? "未能从 DeepSeek Harness 本机配置读取模型列表。");

        return new AgentModelListResult(ProviderId, config.Models, null);
    }

    public async Task<IAgentRuntimeSession> OpenSessionAsync(
        string projectRoot,
        string? modelId,
        Func<AgentStreamEvent, Task> onEvent,
        Func<AgentPermissionRequestInfo, CancellationToken, Task<AcpPermissionReply>> onPermission,
        AgentSessionOpenOptions? options = null,
        CancellationToken ct = default)
    {
        string? cliPath = await AgentCliDetector.ResolveDshCliAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(cliPath))
            throw new BackendException("agent-not-installed", "未在本机检测到 DeepSeek Harness。");

        string permMode = AgentPermissionModes.Normalize(options?.PermissionMode);
        if (permMode == AgentPermissionModes.AutoSafe)
            throw new BackendException("agent-mode-unsupported", "DSH 渠道不支持安全自动模式，请使用 Ask 或 Plan。");

        (DshConfigSnapshot? config, _) = await ProbeHeadlessConfigAsync(cliPath, ct).ConfigureAwait(false);
        string providerName = config?.DefaultProvider ?? FallbackDefaultProvider;
        string defaultModel = config?.DefaultModel ?? FallbackDefaultModel;
        string effectiveModel = string.IsNullOrWhiteSpace(modelId) ? defaultModel : modelId.Trim();

        if (string.IsNullOrWhiteSpace(effectiveModel))
            throw new BackendException("invalid-payload", "未指定 DSH 模型，请先在设置中检测或手动添加模型。");
        if (!SafeModelSlugPattern().IsMatch(effectiveModel))
            throw new BackendException("invalid-payload", "DSH 模型标识包含不受支持的字符。");
        if (!SafeProviderSlugPattern().IsMatch(providerName))
            providerName = FallbackDefaultProvider;

        return new DshRuntimeSession(
            cliPath,
            projectRoot,
            providerName,
            defaultModel,
            effectiveModel,
            permMode,
            options?.ExternalSessionId,
            onEvent);
    }

    internal static async Task<(DshConfigSnapshot? Config, string? Error)> ProbeHeadlessConfigAsync(string cliPath, CancellationToken ct)
    {
        CliRunResult run = await AgentProcessLauncher.RunCommandAsync(
            cliPath,
            ["--profile", "headless", "--dump-config"],
            ConfigProbeTimeout,
            ct).ConfigureAwait(false);

        if (run.TimedOut)
            return (null, "读取 DeepSeek Harness 本机配置超时（≤8s）。");
        if (run.ExitCode != 0 || string.IsNullOrWhiteSpace(run.StdOut))
            return (null, $"DeepSeek Harness 本机配置返回异常（exit {run.ExitCode}）。");

        DshConfigSnapshot parsed = ParseDumpConfigSanitized(run.StdOut);
        return (parsed, null);
    }

    /// <summary>
    /// Extracts ONLY `agent-default-model` (`provider`, `model`) and `llm-pi-ai` `models` (`id`, `name`)
    /// from `dsh --profile headless --dump-config`. Any credential-like lines are skipped immediately and
    /// never retained in memory or logs.
    /// </summary>
    internal static DshConfigSnapshot ParseDumpConfigSanitized(string yaml)
    {
        string defaultProvider = FallbackDefaultProvider;
        string defaultModel = FallbackDefaultModel;
        var models = new List<AgentModelInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string currentSection = string.Empty;
        bool inModelsBlock = false;
        int modelsIndent = -1;
        string? pendingId = null;
        string? pendingName = null;
        int? pendingContext = null;

        void FlushPendingModel()
        {
            if (!string.IsNullOrWhiteSpace(pendingId) && seen.Add(pendingId))
            {
                models.Add(new AgentModelInfo(
                    ModelId: pendingId,
                    DisplayName: string.IsNullOrWhiteSpace(pendingName) ? pendingId : pendingName,
                    ProviderLabel: "DSH",
                    IsDefault: string.Equals(pendingId, defaultModel, StringComparison.OrdinalIgnoreCase),
                    ContextWindow: pendingContext,
                    InputTypes: ["text"]));
            }
            pendingId = null;
            pendingName = null;
            pendingContext = null;
        }

        foreach (string rawLine in yaml.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            // Never inspect or retain any secret-bearing lines.
            if (SecretLinePattern().IsMatch(rawLine))
                continue;

            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;

            int indent = CountLeadingSpaces(rawLine);
            if (indent == 0 && trimmed.StartsWith("- id:", StringComparison.Ordinal))
            {
                FlushPendingModel();
                inModelsBlock = false;
                modelsIndent = -1;
                currentSection = StripQuotes(trimmed["- id:".Length..].Trim());
                continue;
            }

            if (string.Equals(currentSection, "agent-default-model", StringComparison.Ordinal))
            {
                if (trimmed.StartsWith("provider:", StringComparison.Ordinal))
                {
                    string val = StripQuotes(trimmed["provider:".Length..].Trim());
                    if (SafeProviderSlugPattern().IsMatch(val))
                        defaultProvider = val;
                }
                else if (trimmed.StartsWith("model:", StringComparison.Ordinal))
                {
                    string val = StripQuotes(trimmed["model:".Length..].Trim());
                    if (SafeModelSlugPattern().IsMatch(val))
                        defaultModel = val;
                }
                continue;
            }

            if (string.Equals(currentSection, "llm-pi-ai", StringComparison.Ordinal))
            {
                if (trimmed == "models:" || trimmed.StartsWith("models:", StringComparison.Ordinal))
                {
                    FlushPendingModel();
                    inModelsBlock = true;
                    modelsIndent = indent;
                    continue;
                }

                if (inModelsBlock)
                {
                    if (indent <= modelsIndent)
                    {
                        FlushPendingModel();
                        inModelsBlock = false;
                        continue;
                    }

                    if (trimmed.StartsWith("- id:", StringComparison.Ordinal))
                    {
                        FlushPendingModel();
                        string val = StripQuotes(trimmed["- id:".Length..].Trim());
                        if (SafeModelSlugPattern().IsMatch(val))
                            pendingId = val;
                    }
                    else if (trimmed.StartsWith("id:", StringComparison.Ordinal))
                    {
                        string val = StripQuotes(trimmed["id:".Length..].Trim());
                        if (SafeModelSlugPattern().IsMatch(val))
                            pendingId = val;
                    }
                    else if (trimmed.StartsWith("name:", StringComparison.Ordinal))
                    {
                        pendingName = StripQuotes(trimmed["name:".Length..].Trim());
                    }
                    else if (trimmed.StartsWith("contextWindow:", StringComparison.Ordinal))
                    {
                        string val = StripQuotes(trimmed["contextWindow:".Length..].Trim());
                        if (int.TryParse(val, out int cw) && cw >= 1024)
                            pendingContext = cw;
                    }
                }
            }
        }

        FlushPendingModel();

        // Update IsDefault flags now that both agent-default-model and models have been read.
        for (int i = 0; i < models.Count; i++)
        {
            models[i] = models[i] with
            {
                ProviderLabel = defaultProvider,
                IsDefault = string.Equals(models[i].ModelId, defaultModel, StringComparison.OrdinalIgnoreCase),
            };
        }

        // If default model wasn't listed explicitly in llm-pi-ai, ensure it appears first.
        if (models.Count == 0 && !string.IsNullOrWhiteSpace(defaultModel))
        {
            models.Add(new AgentModelInfo(defaultModel, defaultModel, defaultProvider, IsDefault: true));
        }

        return new DshConfigSnapshot(defaultProvider, defaultModel, [.. models]);
    }

    private static int CountLeadingSpaces(string line)
    {
        int n = 0;
        while (n < line.Length && line[n] == ' ') n++;
        return n;
    }

    private static string StripQuotes(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '\'' && value[^1] == '\'') || (value[0] == '"' && value[^1] == '"')))
        {
            return value[1..^1].Trim();
        }
        return value.Trim();
    }

    [GeneratedRegex(@"(?i)\b(api[_-]?key|token|secret|password|authorization|cookie|credential)\b")]
    private static partial Regex SecretLinePattern();

    [GeneratedRegex(@"^[A-Za-z0-9._/\-\[\]:]+$")]
    private static partial Regex SafeModelSlugPattern();

    [GeneratedRegex(@"^[A-Za-z0-9._\-]+$")]
    private static partial Regex SafeProviderSlugPattern();

    private sealed class DshRuntimeSession : IAgentRuntimeSession
    {
        private readonly string _cliPath;
        private readonly string _projectRoot;
        private readonly string _providerName;
        private readonly string _defaultModel;
        private readonly string _modelId;
        private readonly string _permissionMode;
        private readonly Func<AgentStreamEvent, Task> _onEvent;
        private readonly object _sync = new();
        private Process? _activeProcess;
        private SafeFileHandle? _activeJob;
        private long _eventSeq;
        private volatile bool _closed;

        public DshRuntimeSession(
            string cliPath,
            string projectRoot,
            string providerName,
            string defaultModel,
            string modelId,
            string permissionMode,
            string? externalSessionId,
            Func<AgentStreamEvent, Task> onEvent)
        {
            _cliPath = cliPath;
            _projectRoot = projectRoot;
            _providerName = providerName;
            _defaultModel = defaultModel;
            _modelId = modelId;
            _permissionMode = permissionMode;
            ExternalSessionId = string.IsNullOrWhiteSpace(externalSessionId) ? null : externalSessionId.Trim();
            _onEvent = onEvent;
        }

        public string? ExternalSessionId { get; private set; }

        public bool IsRunning => !_closed;

        public string? ModelId => _modelId;

        public async Task<string> SendPromptAsync(Guid sessionId, Guid turnId, string prompt, CancellationToken ct = default)
        {
            if (_closed)
                throw new BackendException("agent-process-exited", "DSH 会话已关闭。", retryable: true);

            string? tempPatchPath = null;
            Process? process = null;
            SafeFileHandle? job = null;

            try
            {
                var args = new List<string> { "--profile", "headless" };

                // Only generate a UTF-8 (no BOM) --patch overlay when switching away from the profile default model.
                if (!string.Equals(_modelId, _defaultModel, StringComparison.OrdinalIgnoreCase))
                {
                    tempPatchPath = Path.Combine(Path.GetTempPath(), $"apeiform-dsh-patch-{Guid.NewGuid():N}.yml");
                    string yaml = $"- id: agent-default-model\n  config:\n    provider: {_providerName}\n    model: {_modelId}\n";
                    await File.WriteAllTextAsync(tempPatchPath, yaml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct).ConfigureAwait(false);
                    args.Add("--patch");
                    args.Add(tempPatchPath);
                }

                if (!string.IsNullOrWhiteSpace(ExternalSessionId))
                {
                    args.Add("--session-id");
                    args.Add(ExternalSessionId);
                }

                string dshPerm = _permissionMode == AgentPermissionModes.Plan ? "read-only" : "workspace-write";
                string dshApproval = _permissionMode == AgentPermissionModes.Plan ? "never" : "ask";
                args.Add("--permission-mode");
                args.Add(dshPerm);
                args.Add("--approval-policy");
                args.Add(dshApproval);
                args.Add("--json");
                args.Add("-");

                ProcessStartInfo start = AgentProcessLauncher.CreateStartInfo(_cliPath, args, _projectRoot);
                process = Process.Start(start)
                    ?? throw new BackendException("dsh-launch-failed", "无法启动 DeepSeek Harness 本机进程。");
                job = AgentProcessLauncher.TryOwnProcess(process);

                lock (_sync)
                {
                    _activeProcess = process;
                    _activeJob = job;
                }

                // Deliver prompt via UTF-8 stdin and close stdin so headless runner starts immediately.
                await process.StandardInput.WriteAsync(prompt.AsMemory(), ct).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
                process.StandardInput.Close();

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TurnHardTimeout);

                var stderrTail = new Queue<string>();
                Task stderrTask = Task.Run(async () =>
                {
                    try
                    {
                        while (await process.StandardError.ReadLineAsync(deadline.Token).ConfigureAwait(false) is { } line)
                        {
                            if (stderrTail.Count >= 24) stderrTail.Dequeue();
                            stderrTail.Enqueue(AgentProcessLauncher.RedactSecrets(line));
                        }
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
                    {
                    }
                }, CancellationToken.None);

                var emittedText = new StringBuilder();
                bool sawPwshFault = false;
                string? reportedError = null;

                while (await process.StandardOutput.ReadLineAsync(deadline.Token).ConfigureAwait(false) is { } rawLine)
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0)
                        continue;

                    if (line.Contains("pwsh", StringComparison.OrdinalIgnoreCase) &&
                        (line.Contains("crash", StringComparison.OrdinalIgnoreCase) || line.Contains("error", StringComparison.OrdinalIgnoreCase)))
                    {
                        sawPwshFault = true;
                    }

                    await HandleJsonLineAsync(sessionId, turnId, line, emittedText, err => reportedError ??= err, () => sawPwshFault = true).ConfigureAwait(false);
                }

                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                await stderrTask.ConfigureAwait(false);

                string stderrSummary = string.Join(" | ", stderrTail.Where(s => !string.IsNullOrWhiteSpace(s)).TakeLast(4));
                if (stderrSummary.Contains("pwsh", StringComparison.OrdinalIgnoreCase))
                    sawPwshFault = true;

                // Non-zero exit MUST NEVER be reported as Completed, even when partial text was streamed.
                if (process.ExitCode != 0)
                {
                    string errCode = sawPwshFault ? "dsh-pwsh-tool-error" : "dsh-exit-nonzero";
                    string detail = reportedError
                        ?? (sawPwshFault
                            ? $"DSH 内部 pwsh 工具异常退出（exit {process.ExitCode}）。{stderrSummary}"
                            : $"DeepSeek Harness 进程异常退出（exit {process.ExitCode}）。{stderrSummary}");
                    detail = AgentProcessLauncher.RedactSecrets(detail.Trim());
                    await EmitAsync(new AgentStreamEvent(
                        NextSeq(), sessionId, turnId, AgentEventKind.Error, DateTimeOffset.UtcNow,
                        ErrorCode: errCode,
                        ErrorMessage: detail)).ConfigureAwait(false);

                    if (emittedText.Length > 0)
                    {
                        // Preserve streamed partial output with explicit partial-failure stop reason (never Completed!).
                        return $"partial:{errCode}:{detail}";
                    }
                    throw new BackendException(errCode, detail);
                }

                if (sawPwshFault)
                {
                    await EmitAsync(new AgentStreamEvent(
                        NextSeq(), sessionId, turnId, AgentEventKind.Status, DateTimeOffset.UtcNow,
                        DeltaText: "dsh_tool_warning",
                        ErrorMessage: "DSH 内部 pwsh 工具曾报告异常（进程退出码 0），请核对输出完整性。")).ConfigureAwait(false);
                }

                await EmitAsync(new AgentStreamEvent(
                    NextSeq(), sessionId, turnId, AgentEventKind.Completed, DateTimeOffset.UtcNow,
                    StopReason: "end_turn")).ConfigureAwait(false);
                return "end_turn";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new BackendException(
                    "agent-prompt-timeout",
                    $"DeepSeek Harness 回合超时（{TurnHardTimeout.TotalMinutes:0.#} 分钟），已中止子进程。",
                    retryable: true);
            }
            catch (Win32Exception ex)
            {
                throw new BackendException("dsh-launch-failed", $"启动 DSH 进程失败：{AgentProcessLauncher.RedactSecrets(ex.Message)}");
            }
            finally
            {
                lock (_sync)
                {
                    _activeProcess = null;
                    _activeJob = null;
                }
                AgentProcessLauncher.Terminate(process, job);
                TryDeleteFile(tempPatchPath);
            }
        }

        public Task CancelTurnAsync(CancellationToken ct = default)
        {
            Process? p;
            SafeFileHandle? j;
            lock (_sync)
            {
                p = _activeProcess;
                j = _activeJob;
                _activeProcess = null;
                _activeJob = null;
            }
            AgentProcessLauncher.Terminate(p, j);
            return Task.CompletedTask;
        }

        public Task CloseAsync(CancellationToken ct = default)
        {
            _closed = true;
            return CancelTurnAsync(ct);
        }

        public ValueTask DisposeAsync()
        {
            _closed = true;
            _ = CancelTurnAsync();
            return ValueTask.CompletedTask;
        }

        private async Task HandleJsonLineAsync(
            Guid sessionId,
            Guid turnId,
            string line,
            StringBuilder emittedText,
            Action<string> recordError,
            Action markPwshFault)
        {
            if (!line.StartsWith('{'))
            {
                // Non-JSON diagnostic or plain text output fallback (tolerated cleanly).
                return;
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                return;
            }

            using (doc)
            {
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return;

                // Capture session id from any event that carries it for multi-turn `--session-id` resume.
                string? sid = TryStr(root, "sessionId") ?? TryStr(root, "session_id") ?? TryStr(root, "session", "id");
                if (!string.IsNullOrWhiteSpace(sid) && sid.Length <= 200 && !sid.Any(char.IsControl))
                    ExternalSessionId = sid.Trim();

                string type = (TryStr(root, "type") ?? TryStr(root, "event") ?? TryStr(root, "kind") ?? string.Empty).ToLowerInvariant();

                // Thinking / reasoning deltas
                if (type.Contains("thinking", StringComparison.Ordinal) || type.Contains("reasoning", StringComparison.Ordinal))
                {
                    string? delta = ExtractTextField(root);
                    if (!string.IsNullOrEmpty(delta))
                    {
                        await EmitAsync(new AgentStreamEvent(
                            NextSeq(), sessionId, turnId, AgentEventKind.ThinkingDelta, DateTimeOffset.UtcNow,
                            DeltaText: delta)).ConfigureAwait(false);
                    }
                    return;
                }

                // Tool call lifecycle (with pwsh crash tolerance)
                if (type.Contains("tool", StringComparison.Ordinal))
                {
                    string callId = TryStr(root, "callId") ?? TryStr(root, "toolCallId") ?? TryStr(root, "id") ?? Guid.NewGuid().ToString("N");
                    string toolName = TryStr(root, "toolName") ?? TryStr(root, "name") ?? TryStr(root, "tool") ?? "tool";
                    bool isResult = type.Contains("result", StringComparison.Ordinal) || type.Contains("end", StringComparison.Ordinal) || type.Contains("complete", StringComparison.Ordinal);
                    bool isErr = type.Contains("error", StringComparison.Ordinal) ||
                        (root.TryGetProperty("isError", out JsonElement ie) && ie.ValueKind == JsonValueKind.True);
                    if (isErr && toolName.Contains("pwsh", StringComparison.OrdinalIgnoreCase))
                        markPwshFault();
                    string? argsJson = root.TryGetProperty("arguments", out JsonElement a) ? AgentProcessLauncher.RedactSecrets(a.GetRawText())
                        : root.TryGetProperty("input", out JsonElement inp) ? AgentProcessLauncher.RedactSecrets(inp.GetRawText()) : null;
                    string? resJson = root.TryGetProperty("result", out JsonElement r) ? AgentProcessLauncher.RedactSecrets(r.GetRawText())
                        : root.TryGetProperty("output", out JsonElement o) ? AgentProcessLauncher.RedactSecrets(o.GetRawText()) : null;

                    await EmitAsync(new AgentStreamEvent(
                        NextSeq(),
                        sessionId,
                        turnId,
                        isResult ? AgentEventKind.ToolCallResult : AgentEventKind.ToolCallStart,
                        DateTimeOffset.UtcNow,
                        ToolCall: new AgentToolCallInfo(
                            callId,
                            toolName,
                            Kind: "tool",
                            Title: toolName,
                            Status: isErr ? "failed" : isResult ? "completed" : "running",
                            ArgumentsJson: Truncate(argsJson),
                            ResultJson: Truncate(resJson)))).ConfigureAwait(false);
                    return;
                }

                // Error event
                if (type is "error" or "run_error" or "turn_error" or "failed" or "run.failed")
                {
                    string errMsg = TryStr(root, "message")
                        ?? TryStr(root, "error", "message")
                        ?? TryStr(root, "error")
                        ?? "DSH 返回错误。";
                    if (errMsg.Contains("pwsh", StringComparison.OrdinalIgnoreCase))
                        markPwshFault();
                    recordError(AgentProcessLauncher.RedactSecrets(errMsg));
                    return;
                }

                // Incremental text deltas
                if (type.Contains("delta", StringComparison.Ordinal) || type is "text" or "content" or "chunk" or "assistant_delta")
                {
                    string? delta = ExtractTextField(root);
                    if (!string.IsNullOrEmpty(delta))
                    {
                        emittedText.Append(delta);
                        await EmitAsync(new AgentStreamEvent(
                            NextSeq(), sessionId, turnId, AgentEventKind.TextDelta, DateTimeOffset.UtcNow,
                            DeltaText: delta)).ConfigureAwait(false);
                    }
                    return;
                }

                // Final message / result / done fallback (only emit missing suffix if not already streamed via deltas)
                if (type is "message" or "assistant" or "assistant_message" or "final" or "result" or "done" or "completed" or "run_completed" or "run.completed" or "turn.completed")
                {
                    string? role = TryStr(root, "role") ?? TryStr(root, "message", "role");
                    if (role is not null && !string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase))
                        return;
                    string? full = ExtractTextField(root);
                    if (!string.IsNullOrEmpty(full))
                    {
                        string existing = emittedText.ToString();
                        string? toEmit = existing.Length == 0
                            ? full
                            : (full.StartsWith(existing, StringComparison.Ordinal) && full.Length > existing.Length ? full[existing.Length..] : null);
                        if (!string.IsNullOrEmpty(toEmit))
                        {
                            emittedText.Append(toEmit);
                            await EmitAsync(new AgentStreamEvent(
                                NextSeq(), sessionId, turnId, AgentEventKind.TextDelta, DateTimeOffset.UtcNow,
                                DeltaText: toEmit)).ConfigureAwait(false);
                        }
                    }
                }
            }
        }

        private static string? ExtractTextField(JsonElement obj)
        {
            if (TryStr(obj, "delta") is { Length: > 0 } d) return d;
            if (TryStr(obj, "text") is { Length: > 0 } t) return t;
            if (TryStr(obj, "output") is { Length: > 0 } o) return o;
            if (TryStr(obj, "result") is { Length: > 0 } r) return r;
            if (TryStr(obj, "content") is { Length: > 0 } c) return c;
            if (TryStr(obj, "message", "content") is { Length: > 0 } mc) return mc;
            if (TryStr(obj, "message", "text") is { Length: > 0 } mt) return mt;
            if (TryStr(obj, "data", "delta") is { Length: > 0 } dd) return dd;
            if (TryStr(obj, "data", "text") is { Length: > 0 } dt) return dt;

            // Array content blocks: [{ type: "text", text: "..." }]
            if (obj.TryGetProperty("content", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                return JoinTextBlocks(arr);
            if (obj.TryGetProperty("message", out JsonElement msg) &&
                msg.ValueKind == JsonValueKind.Object &&
                msg.TryGetProperty("content", out JsonElement msgArr) &&
                msgArr.ValueKind == JsonValueKind.Array)
                return JoinTextBlocks(msgArr);

            return null;
        }

        private static string? JoinTextBlocks(JsonElement array)
        {
            var sb = new StringBuilder();
            foreach (JsonElement item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? bType = TryStr(item, "type");
                if (bType is null || string.Equals(bType, "text", StringComparison.OrdinalIgnoreCase) || string.Equals(bType, "output_text", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryStr(item, "text") is { Length: > 0 } txt)
                        sb.Append(txt);
                }
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }

        private static string? TryStr(JsonElement obj, params string[] path)
        {
            JsonElement cur = obj;
            foreach (string key in path)
            {
                if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(key, out JsonElement next))
                    return null;
                cur = next;
            }
            return cur.ValueKind == JsonValueKind.String ? cur.GetString() : null;
        }

        private static string? Truncate(string? value, int max = 4000)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= max) return value;
            return value[..max] + "…";
        }

        private static void TryDeleteFile(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private long NextSeq() => Interlocked.Increment(ref _eventSeq);

        private async Task EmitAsync(AgentStreamEvent evt)
        {
            try { await _onEvent(evt).ConfigureAwait(false); }
            catch (Exception) { }
        }
    }
}
