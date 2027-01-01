using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Apeiform.Backend.Agents;
using Apeiform.Contracts;
using Apeiform.Storage;
using Microsoft.Win32.SafeHandles;

namespace Apeiform.Backend.Blender;

/// <summary>
/// Captures the exact on-disk identity of a target project file at approval / pre-run time
/// so post-approval TOCTOU drift (appearance, disappearance, or modification) is detected fail-closed.
/// </summary>
public sealed record BlenderFileFingerprint(bool Exists, long SizeBytes, string? Sha256)
{
    public static BlenderFileFingerprint Capture(string absPath)
    {
        if (!File.Exists(absPath))
            return new BlenderFileFingerprint(false, 0, null);
        byte[] bytes = File.ReadAllBytes(absPath);
        return new BlenderFileFingerprint(true, bytes.LongLength, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }
}

/// <summary>
/// Authoritative pre-approval snapshot passed from <see cref="Mcp.McpToolExecutor"/> into
/// <see cref="BlenderModelingService.RunModelingAsync"/> so both Step 1 (pre-Blender) and Step 3
/// (pre-promotion / pre-Manifest commit) re-verify item revision, content SHA-256, confirmed status,
/// and all target file fingerprints fail-closed (<c>mcp_approval_stale</c>).
/// </summary>
public sealed record BlenderModelingApprovalSnapshot(
    long ExpectedItemRevision,
    string ExpectedItemContentSha256,
    bool ApprovedForConfirmedItem,
    bool ApprovedForOverwrite,
    BlenderFileFingerprint BlendFingerprint,
    BlenderFileFingerprint ExportFingerprint,
    BlenderFileFingerprint? PreviewFingerprint);

/// <summary>
/// Authoritative pre-approval snapshot for `apeiform_blender_execute_python`.
/// Captures target `.blend` existence/size/SHA-256 inside the project lock before the L3 Permission Card
/// and re-verifies before backup/execution (`mcp_approval_stale` on drift).
/// When `UseLiveBridge == true`, the backend cannot bind the open scene inside interactive Blender and
/// explicitly discloses that no scene-consistency guarantee can be provided.
/// </summary>
public sealed record BlenderPythonApprovalSnapshot(
    string? ExpectedBlendRelativePath,
    BlenderFileFingerprint? BlendFingerprint,
    bool UseLiveBridge);

public sealed record BlenderUnrecoveredFile(
    string RelativePath,
    string? BackupRelativePath,
    string? ExpectedBackupSha256,
    string? ExpectedCurrentSha256,
    string ErrorMessage);

public sealed record BlenderRecoveryReport(
    int JournalsFound,
    int JournalsResolved,
    int FilesRestored,
    int TerminalStatesReconciled,
    int QuarantinedJournals,
    string[] RemainingUnrecoveredPaths,
    string[] ConflictPaths);

internal sealed record BlenderPendingRecoveryJournal(
    int SchemaVersion,
    Guid JournalId,
    long Generation,
    Guid ProjectId,
    Guid TaskId,
    string ManifestPath,
    string Kind,
    bool NeedsTerminalDbWrite,
    BlenderModelingTaskRecord TaskRecord,
    string AuditAction,
    string AuditOutcome,
    string AuditSummary,
    BlenderUnrecoveredFile[] UnrecoveredFiles,
    DateTimeOffset CreatedAt);

internal sealed class BlenderRollbackInDoubtException(
    Exception inner,
    Guid journalId,
    long journalGeneration,
    IReadOnlyList<BlenderUnrecoveredFile> unrecoveredFiles,
    string? recoveryJournalPath,
    string message)
    : Exception(message, inner)
{
    public Guid JournalId { get; } = journalId;
    public long JournalGeneration { get; } = journalGeneration;
    public IReadOnlyList<BlenderUnrecoveredFile> UnrecoveredFiles { get; } = unrecoveredFiles;
    public string? RecoveryJournalPath { get; } = recoveryJournalPath;
}

/// <summary>
/// Manages Blender 5.2 detection, Blender Lab Official MCP status/bridge integration,
/// controlled parametric modular modeling templates, isolated per-task staging & verification,
/// mandatory CreateNew `.blend` backups with dual SHA-256 verification, local EEVEE preview rendering,
/// GLB/FBX export, Manifest writeback, and canvas-scoped append-only auditing.
/// Strictly NEVER touches user Blender config/plugins silently and NEVER connects to UE5.
/// </summary>
public sealed partial class BlenderModelingService : IDisposable
{
    private const string SettingBlenderPath = "blender_executable_path";
    private const string SettingBridgeHost = "blender_mcp_host";
    private const string SettingBridgePort = "blender_mcp_port";
    private const string SettingExecMode = "blender_mcp_mode";
    private static readonly TimeSpan BlenderRunTimeout = TimeSpan.FromMinutes(3);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private const int RecoveryJournalSchemaVersion = 1;
    private readonly AgentChannelRegistryStore? _registry;
    private readonly AgentSessionManager? _agents;
    private readonly GenerationScheduler? _generation;
    private readonly string _dataDirectory;
    private readonly SemaphoreSlim _blenderGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _recoveryLocks = new(StringComparer.OrdinalIgnoreCase);

    private SemaphoreSlim GetProjectRecoveryLock(string normalizedManifestPath) =>
        _recoveryLocks.GetOrAdd(normalizedManifestPath, static _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// Deterministic test hook (null in production) invoked after Blender finishes staging artifacts
    /// and right before Step 3 atomic re-validation & promotion, allowing concurrency drift tests.
    /// </summary>
    public Func<Guid, Task>? TestBeforeFinalCommitAsync { get; set; }

    /// <summary>
    /// Deterministic test hook (null in production) invoked inside Step 3 after promoting artifacts
    /// to test rollback & terminal-state persistence on unexpected post-processing errors.
    /// </summary>
    public Action<Guid>? TestFaultInStep3 { get; set; }

    /// <summary>
    /// Deterministic test hook (null in production) invoked per relative path during Step 3 rollback
    /// or journal recovery when tests inject rollback I/O failures (`rollback_failed` / `blender_rollback_in_doubt`).
    /// </summary>
    public Action<string>? TestRollbackFault { get; set; }

    /// <summary>
    /// Deterministic test hook (null in production) invoked right before persisting a terminal failure/cancel
    /// state into SQLite, allowing deterministic verification of `terminal_persist_failed` & journal recovery.
    /// </summary>
    public Action<Guid>? TestTerminalPersistFault { get; set; }

    private static readonly BlenderTemplateSpec[] TemplateCatalog =
    [
        new("wall_segment", "标准墙段 (Wall Segment)", "基础模块化建筑墙段，支持踢脚线、檐口线脚与边缘倒角。", ["bevelWidth", "baseboardHeight", "corniceHeight"]),
        new("arch_wall", "拱门墙段 (Arch Wall)", "带半圆拱券门洞与线脚檐口的模块化墙段，适配欧式/古典立面。", ["archWidth", "archHeight", "archSegments", "bevelWidth", "corniceHeight"]),
        new("pillar", "柱体模块 (Pillar)", "含柱础、柱身（可选凹槽）与柱头的模块化结构柱。", ["sides", "baseHeight", "capitalHeight", "fluted", "bevelWidth"]),
        new("steps", "台阶模块 (Steps)", "等步高模块化阶梯，支持踏步数与挑沿深度控制。", ["stepCount", "nosingDepth", "bevelWidth"]),
        new("window_wall", "窗洞墙段 (Window Wall)", "含窗洞、窗台高度与内框线脚的建筑开窗墙段。", ["windowWidth", "windowHeight", "sillHeight", "frameThickness", "bevelWidth"]),
        new("box_block", "灰盒体块 (Box Block)", "精确尺寸的模块化体块占位或基础几何件。", ["bevelWidth"]),
    ];

    public BlenderModelingService(
        string dataDirectory,
        AgentChannelRegistryStore? sharedRegistry = null,
        AgentSessionManager? sharedAgents = null)
        : this(dataDirectory, sharedRegistry, sharedAgents, generation: null)
    {
    }

    internal BlenderModelingService(
        string dataDirectory,
        AgentChannelRegistryStore? sharedRegistry,
        AgentSessionManager? sharedAgents,
        GenerationScheduler? generation)
    {
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _registry = sharedRegistry;
        _agents = sharedAgents;
        _generation = generation;
    }

    private Task<T> WithProjectAsync<T>(string manifestPath, Func<ProjectStore, T> action, CancellationToken ct)
    {
        if (_agents is not null)
            return _agents.WithProjectDirectAsync(manifestPath, action, ct);
        return Task.Run(() =>
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using var store = ProjectStore.Open(manifestPath);
                    return action(store);
                }
                catch (ProjectException ex) when (ex.Code == "project_busy" && attempt < 10)
                {
                    Thread.Sleep(150);
                }
            }
        }, ct);
    }

    public void Dispose()
    {
        _blenderGate.Dispose();
        foreach (SemaphoreSlim sem in _recoveryLocks.Values)
            sem.Dispose();
        _recoveryLocks.Clear();
    }

    public static BlenderTemplateSpec[] GetTemplateSpecs() => TemplateCatalog;

    /// <summary>
    /// Honestly detects whether `blender-mcp` is installed and reads its actual package version
    /// from `uv tool list` or local `.dist-info/METADATA`. Never hardcodes a pinned tag as installed version.
    /// </summary>
    public static async Task<(bool Installed, string? ExecutablePath, string? VerifiedVersion)> DetectBlenderMcpInstalledAsync(CancellationToken ct = default)
    {
        string? mcpExe = FindBlenderMcpServerExecutable();
        bool mcpInstalled = !string.IsNullOrWhiteSpace(mcpExe);
        if (!mcpInstalled)
            return (false, null, null);

        string? uvExe = FindInPath("uv");
        if (!string.IsNullOrWhiteSpace(uvExe))
        {
            CliRunResult uvList = await AgentProcessLauncher.RunCommandAsync(uvExe, ["tool", "list"], TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            if (uvList.ExitCode == 0)
            {
                foreach (string line in uvList.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = line.Trim();
                    if (trimmed.StartsWith("blender-mcp ", StringComparison.OrdinalIgnoreCase))
                        return (true, mcpExe, trimmed);
                }
            }
        }

        // Fallback: inspect uv tool venv METADATA on disk (read-only)
        string? metadataVer = TryReadDistInfoVersionReadOnly("blender_mcp");
        if (!string.IsNullOrWhiteSpace(metadataVer))
            return (true, mcpExe, $"blender-mcp v{metadataVer}");

        return (true, mcpExe, "已安装（版本未核验）");
    }

    private static string? TryReadDistInfoVersionReadOnly(string normalizedPkgName)
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] roots =
            [
                Path.Combine(localAppData, "uv", "tools", "blender-mcp", "Lib", "site-packages"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "uv", "tools", "blender-mcp", "Lib", "site-packages"),
            ];
            foreach (string siteDir in roots)
            {
                if (!Directory.Exists(siteDir)) continue;
                foreach (string distDir in Directory.EnumerateDirectories(siteDir, "*.dist-info"))
                {
                    string dirName = Path.GetFileName(distDir);
                    if (!dirName.StartsWith(normalizedPkgName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    string metaPath = Path.Combine(distDir, "METADATA");
                    if (!File.Exists(metaPath)) continue;
                    foreach (string line in File.ReadLines(metaPath))
                    {
                        if (line.StartsWith("Version:", StringComparison.OrdinalIgnoreCase))
                        {
                            string ver = line["Version:".Length..].Trim();
                            if (ver.Length > 0 && ver.Length <= 64)
                                return ver;
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
        }
        return null;
    }

    public async Task<BlenderStatusInfo> DetectStatusAsync(CancellationToken ct = default)
    {
        string? customPath = _registry?.GetSetting(SettingBlenderPath);
        string host = _registry?.GetSetting(SettingBridgeHost) ?? BlenderModelingCatalog.DefaultBridgeHost;
        if (!BlenderMcpBridgeClient.IsLoopbackHost(host))
            host = BlenderModelingCatalog.DefaultBridgeHost;
        int port = int.TryParse(_registry?.GetSetting(SettingBridgePort), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) && p is >= 1024 and <= 65535
            ? p
            : BlenderModelingCatalog.DefaultBridgePort;
        string mode = _registry?.GetSetting(SettingExecMode) is { } m && BlenderModelingCatalog.IsValidExecutionMode(m)
            ? m
            : "auto";

        string? exePath = ResolveBlenderExecutable(customPath);
        bool installed = !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath);
        string? version = null;
        bool meetsMin = false;
        var warnings = new List<string>();

        if (installed)
        {
            CliRunResult verRun = await AgentProcessLauncher.RunCommandAsync(exePath!, ["--version"], TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            if (verRun.ExitCode == 0 && !string.IsNullOrWhiteSpace(verRun.StdOut))
            {
                string firstLine = verRun.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
                version = firstLine;
                Match match = VersionRegex().Match(firstLine);
                if (match.Success &&
                    int.TryParse(match.Groups[1].Value, out int major) &&
                    int.TryParse(match.Groups[2].Value, out int minor))
                {
                    meetsMin = major > 5 || (major == 5 && minor >= 1);
                    if (!meetsMin)
                        warnings.Add($"当前检测到的 Blender 版本为 {major}.{minor}，Blender Lab 官方 MCP 要求 Blender 5.1 及以上。");
                }
            }
            else
            {
                warnings.Add("检测到 Blender 路径但无法读取版本号，请核对可执行文件是否正确。");
            }
        }
        else
        {
            warnings.Add("未检测到 Blender 5.1+ 可执行文件，请在设置页手动指定 blender.exe 路径。");
        }

        string? uvExe = FindInPath("uv");
        bool uvAvailable = !string.IsNullOrWhiteSpace(uvExe);
        (bool mcpInstalled, string? mcpExe, string? mcpVersion) = await DetectBlenderMcpInstalledAsync(ct).ConfigureAwait(false);

        // Read-only check of user Blender extensions folder (NEVER writes or modifies user Blender config).
        bool addonDetected = DetectOfficialAddonReadOnly();
        bool liveBridge = await BlenderMcpBridgeClient.ProbeReachableAsync(host, port, ct).ConfigureAwait(false);

        if (!mcpInstalled)
            warnings.Add("官方 blender-mcp 尚未安装，请在下方点击安装。");
        if (!addonDetected && !liveBridge)
            warnings.Add("尚未检测到 Blender 官方 MCP 扩展；可在下方配置，Apeiform 不会静默修改扩展目录。");

        const string manualHint = "在 Blender 偏好设置 → System 开启 Allow Online Access，再到 Get Extensions 添加 https://lab.blender.org 并启用官方 MCP 扩展。";

        return new BlenderStatusInfo(
            Installed: installed,
            ExecutablePath: exePath,
            CustomExecutablePath: customPath,
            Version: version,
            MeetsMinVersion: meetsMin,
            UvAvailable: uvAvailable,
            McpServerInstalled: mcpInstalled,
            McpServerPath: mcpExe,
            McpServerVersion: mcpVersion,
            OfficialAddonDetectedInUserConfig: addonDetected,
            LiveBridgeReachable: liveBridge,
            BridgeHost: host,
            BridgePort: port,
            ExecutionMode: mode,
            OfficialRepoUrl: BlenderModelingCatalog.OfficialMcpRepoUrl,
            ManualAddonHint: manualHint,
            Warnings: [.. warnings],
            Templates: TemplateCatalog);
    }

    public async Task<BlenderStatusInfo> SaveConfigAsync(BlenderConfigSaveRequest request, CancellationToken ct = default)
    {
        if (_registry is null)
            throw new BackendException("blender_registry_unavailable", "当前后台实例未启用注册表存储，无法保存 Blender 配置。");

        if (request.ExecutablePath is not null)
        {
            string trimmed = request.ExecutablePath.Trim();
            if (trimmed.Length == 0)
            {
                _registry.SetSetting(SettingBlenderPath, null);
            }
            else
            {
                if (trimmed.Any(char.IsControl) || !Path.IsPathFullyQualified(trimmed))
                    throw new BackendException("blender_invalid_path", "Blender 路径必须是完整的本机绝对路径。");
                string full = Path.GetFullPath(trimmed);
                if (!string.Equals(Path.GetFileName(full), "blender.exe", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(Path.GetFileName(full), "blender", StringComparison.OrdinalIgnoreCase))
                {
                    throw new BackendException("blender_invalid_path", "请选择合法的 blender.exe 可执行文件。");
                }
                if (!File.Exists(full))
                    throw new BackendException("blender_path_missing", $"未找到指定的 Blender 可执行文件：{full}");
                _registry.SetSetting(SettingBlenderPath, full);
            }
        }

        if (request.BridgeHost is not null)
        {
            string safeHost = BlenderMcpBridgeClient.NormalizeLoopbackHost(request.BridgeHost);
            _registry.SetSetting(SettingBridgeHost, safeHost);
        }

        if (request.BridgePort is int portVal)
        {
            int safePort = BlenderMcpBridgeClient.NormalizePort(portVal);
            _registry.SetSetting(SettingBridgePort, safePort.ToString(CultureInfo.InvariantCulture));
        }

        if (request.ExecutionMode is not null)
        {
            string cleanMode = request.ExecutionMode.Trim().ToLowerInvariant();
            if (!BlenderModelingCatalog.IsValidExecutionMode(cleanMode))
                throw new BackendException("blender_invalid_mode", "Blender 执行模式仅支持 auto、headless 或 live_bridge。");
            _registry.SetSetting(SettingExecMode, cleanMode);
        }

        return await DetectStatusAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> LaunchInteractiveAsync(CancellationToken ct = default)
    {
        BlenderStatusInfo status = await DetectStatusAsync(ct).ConfigureAwait(false);
        if (!status.Installed || string.IsNullOrWhiteSpace(status.ExecutablePath))
            throw new BackendException("blender_not_installed", "未检测到 Blender，请先选择 blender.exe 路径。");
        try
        {
            using Process? process = Process.Start(new ProcessStartInfo
            {
                FileName = status.ExecutablePath,
                WorkingDirectory = Path.GetDirectoryName(status.ExecutablePath) ?? Environment.CurrentDirectory,
                UseShellExecute = true,
            });
            return process is not null;
        }
        catch (Exception error)
        {
            throw new BackendException("blender_launch_failed", $"无法启动 Blender：{error.Message}");
        }
    }

    public static void ValidateModelingParameters(string templateType, double lengthM, double widthM, double heightM, BlenderModelingParameters? p)
    {
        if (!BlenderModelingCatalog.IsValidTemplateType(templateType))
            throw new BackendException("blender_invalid_template", $"不支持的建模模板：{templateType}。仅支持：{string.Join(", ", BlenderModelingCatalog.TemplateTypes)}。");
        if (!double.IsFinite(lengthM) || !double.IsFinite(widthM) || !double.IsFinite(heightM) ||
            lengthM is <= 0.01 or > 500 || widthM is <= 0.01 or > 500 || heightM is <= 0.01 or > 500)
        {
            throw new BackendException("blender_invalid_dimensions", "建模尺寸换算为米后必须在 (0.01m, 500m] 范围内。");
        }
        if (p is null) return;

        void CheckRange(double? v, double min, double max, string name)
        {
            if (v is double d && (!double.IsFinite(d) || d < min || d > max))
                throw new BackendException("blender_invalid_param", $"模板参数 {name} 超出合法范围 [{min}, {max}]。");
        }
        void CheckIntRange(int? v, int min, int max, string name)
        {
            if (v is int i && (i < min || i > max))
                throw new BackendException("blender_invalid_param", $"模板参数 {name} 超出合法范围 [{min}, {max}]。");
        }

        CheckRange(p.BevelWidth, 0, 0.15, "bevelWidth");
        CheckRange(p.BaseboardHeight, 0, Math.Max(0.01, heightM * 0.4), "baseboardHeight");
        CheckRange(p.CorniceHeight, 0, Math.Max(0.01, heightM * 0.4), "corniceHeight");
        CheckRange(p.ArchWidth, 0.1, Math.Max(0.1, lengthM - 0.08), "archWidth");
        CheckRange(p.ArchHeight, 0.1, Math.Max(0.1, heightM - 0.08), "archHeight");
        CheckIntRange(p.ArchSegments, 6, 48, "archSegments");
        CheckIntRange(p.Sides, 4, 48, "sides");
        CheckRange(p.BaseHeight, 0, Math.Max(0.01, heightM * 0.45), "baseHeight");
        CheckRange(p.CapitalHeight, 0, Math.Max(0.01, heightM * 0.45), "capitalHeight");
        CheckIntRange(p.StepCount, 2, 40, "stepCount");
        CheckRange(p.NosingDepth, 0, 0.08, "nosingDepth");
        CheckRange(p.WindowWidth, 0.1, Math.Max(0.1, lengthM - 0.08), "windowWidth");
        CheckRange(p.WindowHeight, 0.1, Math.Max(0.1, heightM - 0.08), "windowHeight");
        CheckRange(p.SillHeight, 0.05, Math.Max(0.05, heightM - 0.2), "sillHeight");
        CheckRange(p.FrameThickness, 0.02, 0.25, "frameThickness");
    }

    public static (double LengthM, double WidthM, double HeightM) ConvertDimensionsToMeters(ManifestDimensions dims)
    {
        double factor = (dims.Unit ?? "m").Trim().ToLowerInvariant() switch
        {
            "m" => 1.0,
            "cm" => 0.01,
            "mm" => 0.001,
            _ => throw new BackendException("blender_invalid_dimensions", $"不支持的尺寸单位：{dims.Unit}"),
        };
        return (dims.Length * factor, dims.Width * factor, dims.Height * factor);
    }

    public static (string BlendRel, string ExportRel, string PreviewRel) ComputeDefaultArtifactPaths(string itemCode, string exportFormat)
    {
        string safe = Regex.Replace((itemCode ?? "ITEM").Trim(), @"[^A-Za-z0-9_\-]", "_");
        if (safe.Length == 0) safe = "ITEM";
        string ext = string.Equals(exportFormat, "fbx", StringComparison.OrdinalIgnoreCase) ? "fbx" : "glb";
        return (
            $"modeling/modules/{safe}/{safe}.blend",
            $"modeling/modules/{safe}/{safe}.{ext}",
            $"modeling/modules/{safe}/{safe}_preview.png");
    }

    /// <summary>
    /// Validates that <paramref name="stageNodeId"/> belongs to <paramref name="canvasId"/>,
    /// is an `asset_production` stage node, and has a non-empty `ManifestId` matching <paramref name="manifestId"/>.
    /// </summary>
    public static void ValidateStageNodeOwnership(ProjectStore store, Guid? canvasId, Guid? stageNodeId, Guid? manifestId)
    {
        if (stageNodeId is not Guid sid || sid == Guid.Empty)
            return;
        if (canvasId is not Guid cid || cid == Guid.Empty)
            throw new ProjectException("mcp_canvas_mismatch", "指定 stageNodeId 时必须绑定有效画布。");

        ProjectSnapshot snap = store.GetSnapshot();
        CanvasSnapshot? canvas = snap.Canvases.FirstOrDefault(c => c.CanvasId == cid);
        if (canvas is null)
            throw new ProjectException("canvas_missing", $"指定的画布 {cid:D} 不存在。");

        CanvasNode? node = (canvas.Graph?.Nodes ?? []).FirstOrDefault(n => n.Id == sid);
        if (node is null)
            throw new ProjectException("mcp_canvas_mismatch", $"阶段节点 {sid:D} 不属于当前画布 {cid:D}，跨画布节点引用已拒绝。");
        if (!string.Equals(node.Kind, "stage", StringComparison.Ordinal))
            throw new ProjectException("invalid_stage_node", $"节点 {sid:D} 类型为 '{node.Kind}'，不是生产阶段节点（stage）。");
        if (node.Stage is null || !string.Equals(node.Stage.StageType, "asset_production", StringComparison.Ordinal))
            throw new ProjectException("invalid_stage_node", $"阶段节点 {sid:D} 的阶段类型为 '{node.Stage?.StageType ?? "(none)"}'，Blender 建模仅允许绑定资产生产阶段节点（asset_production）。");
        if (node.Stage.ManifestId is not Guid nodeMid || nodeMid == Guid.Empty)
            throw new ProjectException("mcp_manifest_mismatch", $"阶段节点 {sid:D} 未绑定任何资产清单（ManifestId 为空），无法关联建模任务。");
        if (manifestId is Guid mid && mid != Guid.Empty && nodeMid != mid)
        {
            throw new ProjectException("mcp_manifest_mismatch", $"阶段节点 {sid:D} 绑定的清单 {nodeMid:D} 与请求清单 {mid:D} 不一致。");
        }
    }

    /// <summary>
    /// Creates a collision-proof, `FileMode.CreateNew` verified backup inside `modeling/backups/`
    /// before overwriting an existing project file. Verifies BOTH backup SHA-256 == pre-read SHA-256
    /// AND re-reads source file to ensure source did not mutate mid-backup.
    /// </summary>
    public static (string? BackupRelPath, string? BackupSha256) BackupFileCreateNew(
        ProjectStore store,
        string sourceRelPath,
        Guid? taskId = null)
    {
        string cleanSourceRel = store.ValidateRelativeProjectFilePath(sourceRelPath);
        string absSource = store.ResolveValidatedRelativeProjectFilePath(cleanSourceRel);
        if (!File.Exists(absSource))
            return (null, null);

        byte[] originalBytes = File.ReadAllBytes(absSource);
        string origSha = Convert.ToHexStringLower(SHA256.HashData(originalBytes));

        string baseName = Regex.Replace(Path.GetFileNameWithoutExtension(cleanSourceRel), @"[^A-Za-z0-9_\-]", "_");
        if (baseName.Length == 0) baseName = "asset";
        string ext = Path.GetExtension(cleanSourceRel);
        string taskTag = taskId is Guid tid && tid != Guid.Empty ? tid.ToString("N")[..8] : "manual";

        for (int attempt = 0; attempt < 8; attempt++)
        {
            string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
            string randHex = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
            string backupRel = $"modeling/backups/{baseName}_{stamp}_{taskTag}_{randHex}{ext}";
            string cleanBackupRel = store.ValidateRelativeProjectFilePath(backupRel);
            string absBackup = store.ResolveValidatedRelativeProjectFilePath(cleanBackupRel);
            Directory.CreateDirectory(Path.GetDirectoryName(absBackup)!);

            try
            {
                using (var fs = new FileStream(absBackup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(originalBytes);
                    fs.Flush(flushToDisk: true);
                }
            }
            catch (IOException) when (File.Exists(absBackup) && attempt < 7)
            {
                continue;
            }

            // Dual SHA-256 verification: verify written backup bytes AND verify source did not drift mid-copy.
            string backupSha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(absBackup)));
            string recheckSourceSha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(absSource)));
            if (!string.Equals(origSha, backupSha, StringComparison.Ordinal) ||
                !string.Equals(origSha, recheckSourceSha, StringComparison.Ordinal))
            {
                try { File.Delete(absBackup); } catch { }
                throw new BackendException("blender_backup_verify_failed", $"修改 {cleanSourceRel} 前自动备份校验失败（SHA-256 不一致或源文件并发变更），已中止写入。");
            }

            return (cleanBackupRel, backupSha);
        }

        throw new BackendException("blender_backup_collision", "无法为备份生成唯一文件名，已中止写入。");
    }

    public static (string? BackupRelPath, string? BackupSha256) BackupBlendBeforeModify(ProjectStore store, string projectRoot, string blendRelPath, Guid? taskId = null) =>
        BackupFileCreateNew(store, blendRelPath, taskId);

    private static void AtomicPromoteFile(string stagedAbsPath, string finalAbsPath)
    {
        string dir = Path.GetDirectoryName(finalAbsPath)!;
        Directory.CreateDirectory(dir);
        string tmpDest = Path.Combine(dir, $".apeiform-promote-{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(stagedAbsPath, tmpDest, overwrite: false);
            File.Move(tmpDest, finalAbsPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpDest))
            {
                try { File.Delete(tmpDest); } catch { }
            }
        }
    }

    public async Task<BlenderRunModelingResult> RunModelingAsync(
        BlenderRunModelingRequest request,
        string actorSource,
        Action<string, string, Guid?>? onProjectEvent = null,
        BlenderModelingApprovalSnapshot? approval = null,
        CancellationToken ct = default)
    {
        string cleanActor = string.Equals(actorSource, "agent", StringComparison.OrdinalIgnoreCase) ? "agent" : "ui";
        string exportFormat = string.IsNullOrWhiteSpace(request.ExportFormat) ? "glb" : request.ExportFormat.Trim().ToLowerInvariant();
        if (!BlenderModelingCatalog.IsValidExportFormat(exportFormat))
            throw new BackendException("blender_invalid_format", "导出格式仅支持 glb 或 fbx。");

        BlenderStatusInfo status = await DetectStatusAsync(ct).ConfigureAwait(false);
        if (!status.Installed || string.IsNullOrWhiteSpace(status.ExecutablePath))
            throw new BackendException("blender_not_installed", "未检测到本机 Blender 5.2，请先在设置页配置 blender.exe 路径。");

        string manifestPath = Path.GetFullPath(request.ManifestPath.Trim());
        // Replay any pending rollback/terminal recovery journals for this project before starting new work.
        await RecoverPendingJournalsAsync(manifestPath, ct).ConfigureAwait(false);

        ManifestItem targetItem = null!;
        Guid projectId = Guid.Empty;
        Guid? resolvedCanvasId = request.CanvasId;
        string blendRel = string.Empty;
        string exportRel = string.Empty;
        string previewRel = string.Empty;
        string absBlend = string.Empty;
        string absExport = string.Empty;
        string absPreview = string.Empty;
        BlenderFileFingerprint preBlendFp = null!;
        BlenderFileFingerprint preExportFp = null!;
        BlenderFileFingerprint? prePreviewFp = null;
        Guid taskId = Guid.NewGuid();
        Guid recoveryJournalId = Guid.NewGuid();
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        string paramsJson = JsonSerializer.Serialize(request.Parameters ?? new BlenderModelingParameters(), Json);
        string backendUsed = "blender_headless_controlled";
        bool taskPersisted = false;

        // Step 1: Load Manifest item, validate stageNodeId ownership, parameters, ALL target paths (including preview!),
        // re-verify post-approval snapshot (B1), and persist initial `running` record.
        await WithProjectAsync(manifestPath, store =>
        {
            projectId = store.GetSnapshot().ProjectId;
            ManifestDocument doc = store.GetManifest(request.ManifestId)
                ?? throw new ProjectException("manifest_missing", "指定的资产清单不存在。");
            resolvedCanvasId = request.CanvasId ?? doc.CanvasId;
            ValidateStageNodeOwnership(store, resolvedCanvasId, request.StageNodeId, doc.ManifestId);

            targetItem = ResolveManifestItem(doc, request.ItemId, request.ItemCode);
            (double lenM, double widM, double heiM) = ConvertDimensionsToMeters(targetItem.Dimensions);
            ValidateModelingParameters(request.TemplateType, lenM, widM, heiM, request.Parameters);

            (string defBlend, string defExport, string defPreview) = ComputeDefaultArtifactPaths(targetItem.Code, exportFormat);
            blendRel = store.ValidateRelativeProjectFilePath(string.IsNullOrWhiteSpace(request.BlendRelativePath) ? defBlend : request.BlendRelativePath);
            exportRel = store.ValidateRelativeProjectFilePath(string.IsNullOrWhiteSpace(request.ExportRelativePath) ? defExport : request.ExportRelativePath);
            previewRel = store.ValidateRelativeProjectFilePath(defPreview);

            if (!blendRel.EndsWith(".blend", StringComparison.OrdinalIgnoreCase))
                throw new BackendException("blender_invalid_path", "Blender 源文件必须以 .blend 结尾。");
            if (!exportRel.EndsWith("." + exportFormat, StringComparison.OrdinalIgnoreCase))
                throw new BackendException("blender_invalid_path", $"导出文件扩展名必须与导出格式 .{exportFormat} 匹配。");

            absBlend = store.ResolveValidatedRelativeProjectFilePath(blendRel);
            absExport = store.ResolveValidatedRelativeProjectFilePath(exportRel);
            absPreview = store.ResolveValidatedRelativeProjectFilePath(previewRel);

            preBlendFp = BlenderFileFingerprint.Capture(absBlend);
            preExportFp = BlenderFileFingerprint.Capture(absExport);
            prePreviewFp = request.RenderPreview ? BlenderFileFingerprint.Capture(absPreview) : null;

            bool anyTargetExists = preBlendFp.Exists || preExportFp.Exists || (prePreviewFp?.Exists == true);
            if (anyTargetExists && !request.OverwriteExisting)
            {
                throw new BackendException(
                    "blender_overwrite_confirmation_required",
                    $"目标建模文件已存在（.blend / 导出模型 / 预览截图），覆盖已有资产需要显式确认（overwriteExisting=true）。");
            }

            if (approval is not null)
                ValidateApprovalSnapshot(approval, targetItem, request.WriteBackManifest, preBlendFp, preExportFp, prePreviewFp);

            var runningRecord = new BlenderModelingTaskRecord(
                TaskId: taskId,
                CanvasId: resolvedCanvasId,
                StageNodeId: request.StageNodeId,
                ManifestId: doc.ManifestId,
                ManifestItemId: targetItem.ItemId,
                ItemCode: targetItem.Code,
                ItemName: targetItem.Name,
                TemplateType: request.TemplateType,
                ParametersJson: paramsJson,
                Status: "running",
                ExecutionBackend: backendUsed,
                BlendRelativePath: blendRel,
                BackupRelativePath: null,
                BackupSha256: null,
                ExportRelativePath: exportRel,
                ExportFormat: exportFormat,
                PreviewRelativePath: request.RenderPreview ? previewRel : null,
                ExportedAssetId: null,
                PreviewAssetId: null,
                MeasuredLength: null,
                MeasuredWidth: null,
                MeasuredHeight: null,
                MeasuredPivot: null,
                TriangleCount: null,
                MaterialSlots: [],
                DimensionsWithinTolerance: false,
                PivotVerified: false,
                ErrorCode: null,
                ErrorMessage: null,
                ActorSource: cleanActor,
                CreatedAt: startedAt,
                UpdatedAt: startedAt);
            store.SaveBlenderModelingTask(runningRecord);
            taskPersisted = true;
            return true;
        }, ct).ConfigureAwait(false);

        // Isolated per-task staging directory: Blender NEVER writes directly to final project paths!
        string stageDir = Path.Combine(_dataDirectory, "blender-temp", $"stage-{taskId:N}");
        string stagedBlend = Path.Combine(stageDir, $"{taskId:N}_model.blend");
        string stagedExport = Path.Combine(stageDir, $"{taskId:N}_export.{exportFormat}");
        string stagedPreview = Path.Combine(stageDir, $"{taskId:N}_preview.png");
        Directory.CreateDirectory(stageDir);

        string? backupRel = null;
        string? backupSha = null;
        bool terminalWritten = false;

        try
        {
            // Step 2: Run isolated Blender 5.2 parametric modeling into per-task staging directory
            (double lengthMeters, double widthMeters, double heightMeters) = ConvertDimensionsToMeters(targetItem.Dimensions);
            var scriptConfig = new
            {
                taskId = taskId.ToString("N"),
                itemCode = targetItem.Code,
                itemName = targetItem.Name,
                templateType = request.TemplateType,
                lengthMeters,
                widthMeters,
                heightMeters,
                pivotConvention = targetItem.Pivot.Convention,
                pivotOffset = targetItem.Pivot.Offset ?? [0.0, 0.0, 0.0],
                parameters = request.Parameters ?? new BlenderModelingParameters(),
                materialSlots = targetItem.MaterialSlots.Select(s => new { slotName = s.SlotName, mode = s.Mode, uvScaleMeters = s.UvScaleMeters ?? 1.0 }).ToArray(),
                blendPath = stagedBlend,
                exportPath = stagedExport,
                exportFormat,
                previewPath = request.RenderPreview ? stagedPreview : null,
            };

            JsonElement rep;
            await _blenderGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                (bool ok, JsonElement? report, string? errCode, string? errMsg) = await RunIsolatedBlenderScriptAsync(
                    status.ExecutablePath!,
                    BlenderTemplateScripts.ParametricModelingScript,
                    JsonSerializer.Serialize(scriptConfig, Json),
                    blendFileToOpen: null,
                    ct).ConfigureAwait(false);

                if (!ok || report is not JsonElement parsed)
                    throw new BackendException(errCode ?? "blender_execution_failed", errMsg ?? "Blender 建模脚本执行失败。");
                rep = parsed;
            }
            finally
            {
                _blenderGate.Release();
            }

            // B2: Strictly verify taskId and SHA-256 of EVERY staged artifact before touching project directory!
            string? reportedTaskId = rep.TryGetProperty("taskId", out JsonElement tidEl) && tidEl.ValueKind == JsonValueKind.String ? tidEl.GetString() : null;
            if (!string.Equals(reportedTaskId, taskId.ToString("N"), StringComparison.Ordinal))
                throw new BackendException("blender_artifact_mismatch", "Blender 返回的任务标识与本次运行不匹配，已拒绝导入任何产物。");

            string blendPromotedSha = VerifyStagedArtifact(stagedBlend, rep, "blendSha256", ".blend");
            string exportPromotedSha = VerifyStagedArtifact(stagedExport, rep, "exportSha256", $".{exportFormat}");
            string? previewPromotedSha = request.RenderPreview
                ? VerifyStagedArtifact(stagedPreview, rep, "previewSha256", "预览 PNG")
                : null;

            if (TestBeforeFinalCommitAsync is not null)
                await TestBeforeFinalCommitAsync(taskId).ConfigureAwait(false);

            // Step 3: Serialize with per-project recovery lock -> unified project lock!
            // Re-validate approval/drift (B1), back up existing files (I3), perform per-file atomic promotion
            // with best-effort rollback & relative-path-only recovery journal (B2), import assets, write back Manifest,
            // and persist terminal task + audit (I1/I4).
            SemaphoreSlim projRecoveryLock = GetProjectRecoveryLock(manifestPath);
            await projRecoveryLock.WaitAsync(ct).ConfigureAwait(false);
            BlenderRunModelingResult result;
            try
            {
                result = await WithProjectAsync(manifestPath, store =>
                {
                    // Re-read current Manifest item and current on-disk file fingerprints BEFORE modifying anything!
                    ManifestItemDetail latestDetail = store.GetManifestItemDetail(request.ManifestId, targetItem.ItemId);
                    ManifestItem cur = latestDetail.Item;
                    BlenderFileFingerprint nowBlendFp = BlenderFileFingerprint.Capture(absBlend);
                    BlenderFileFingerprint nowExportFp = BlenderFileFingerprint.Capture(absExport);
                    BlenderFileFingerprint? nowPreviewFp = request.RenderPreview ? BlenderFileFingerprint.Capture(absPreview) : null;

                    if (approval is not null)
                    {
                        ValidateApprovalSnapshot(approval, cur, request.WriteBackManifest, nowBlendFp, nowExportFp, nowPreviewFp);
                    }
                    else
                    {
                        bool drifted = !Equals(nowBlendFp, preBlendFp) || !Equals(nowExportFp, preExportFp) || !Equals(nowPreviewFp, prePreviewFp);
                        if (drifted && !request.OverwriteExisting)
                            throw new BackendException("blender_overwrite_confirmation_required", "建模期间目标文件已发生变化，为防止静默覆盖请重新确认。");
                        if (cur.Revision != targetItem.Revision || !string.Equals(cur.ContentSha256, targetItem.ContentSha256, StringComparison.Ordinal))
                            throw new ProjectException("revision_conflict", "建模期间 Manifest 条目已被并发修改，请刷新后重试。", true);
                    }

                    // Mandatory pre-modification CreateNew backup with dual SHA-256 verification for ALL overwritten files!
                    (backupRel, backupSha) = BackupFileCreateNew(store, blendRel, taskId);
                    (string? exportBackupRel, string? exportBackupSha) = nowExportFp.Exists
                        ? BackupFileCreateNew(store, exportRel, taskId)
                        : (null, null);
                    (string? previewBackupRel, string? previewBackupSha) = nowPreviewFp?.Exists == true
                        ? BackupFileCreateNew(store, previewRel, taskId)
                        : (null, null);

                    var promoted = new List<(string RelPath, string FinalAbs, string? BackupRel, string? BackupAbs, string? BackupSha, string PromotedSha)>(3);
                    try
                    {
                        // Per-file atomic promotion from isolated staging dir into final project paths (with fail-closed rollback reporting).
                        AtomicPromoteFile(stagedBlend, absBlend);
                        promoted.Add((blendRel, absBlend, backupRel, backupRel is null ? null : store.ResolveValidatedRelativeProjectFilePath(backupRel), backupSha, blendPromotedSha));
                        AtomicPromoteFile(stagedExport, absExport);
                        promoted.Add((exportRel, absExport, exportBackupRel, exportBackupRel is null ? null : store.ResolveValidatedRelativeProjectFilePath(exportBackupRel), exportBackupSha, exportPromotedSha));
                        if (request.RenderPreview)
                        {
                            AtomicPromoteFile(stagedPreview, absPreview);
                            promoted.Add((previewRel, absPreview, previewBackupRel, previewBackupRel is null ? null : store.ResolveValidatedRelativeProjectFilePath(previewBackupRel), previewBackupSha, previewPromotedSha!));
                        }

                        TestFaultInStep3?.Invoke(taskId);

                        double? measL = rep.TryGetProperty("measuredLength", out JsonElement ml) && ml.TryGetDouble(out double dL) ? dL : null;
                        double? measW = rep.TryGetProperty("measuredWidth", out JsonElement mw) && mw.TryGetDouble(out double dW) ? dW : null;
                        double? measH = rep.TryGetProperty("measuredHeight", out JsonElement mh) && mh.TryGetDouble(out double dH) ? dH : null;
                        double[]? measPivot = rep.TryGetProperty("measuredPivot", out JsonElement mp) && mp.ValueKind == JsonValueKind.Array
                            ? mp.EnumerateArray().Select(x => x.GetDouble()).ToArray()
                            : null;
                        int? triCount = rep.TryGetProperty("triangleCount", out JsonElement tc) && tc.TryGetInt32(out int ti) ? ti : null;
                        string[] slots = rep.TryGetProperty("materialSlots", out JsonElement ms) && ms.ValueKind == JsonValueKind.Array
                            ? ms.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
                            : [];
                        bool dimOk = rep.TryGetProperty("dimensionsWithinTolerance", out JsonElement dok) && dok.ValueKind == JsonValueKind.True;
                        bool pivOk = rep.TryGetProperty("pivotVerified", out JsonElement pok) && pok.ValueKind == JsonValueKind.True;

                        AssetSnapshot? exportedAsset = store.ImportAssetWithMode(absExport, "model", "clone");
                        AssetSnapshot? previewAsset = request.RenderPreview
                            ? store.ImportAssetWithMode(absPreview, "image", "clone")
                            : null;

                        ManifestItem? updatedItem = null;
                        if (request.WriteBackManifest)
                        {
                            var refs = new List<string>(cur.FileRefs ?? []);
                            void AddUniqueRef(string r)
                            {
                                if (!refs.Contains(r, StringComparer.OrdinalIgnoreCase))
                                    refs.Add(r);
                            }
                            AddUniqueRef(blendRel);
                            AddUniqueRef(exportRel);
                            if (previewAsset is not null) AddUniqueRef(previewRel);

                            string nextStatus = cur.Status is "planned" or "concept" or "orthographic" or "modeling" or "generating"
                                ? "review"
                                : cur.Status;

                            var input = new ManifestItemInput(
                                Code: cur.Code,
                                Name: cur.Name,
                                Category: cur.Category,
                                SubCategory: cur.SubCategory,
                                Dimensions: cur.Dimensions,
                                Pivot: cur.Pivot,
                                MaterialSlots: cur.MaterialSlots,
                                Source: cur.Source,
                                Status: nextStatus,
                                DependsOnCodes: cur.DependsOnCodes,
                                Transform: cur.Transform,
                                LinkedNodeIds: cur.LinkedNodeIds,
                                AssetId: exportedAsset?.AssetId ?? cur.AssetId,
                                FileRefs: [.. refs],
                                Notes: cur.Notes);

                            string note = $"Blender 5.2 建模完成（模板 {request.TemplateType}，实测 {measL:0.###}×{measW:0.###}×{measH:0.###}m，{triCount ?? 0} 三角面，导出 {exportRel}）";
                            updatedItem = store.UpdateManifestItem(request.ManifestId, cur.ItemId, cur.Revision, input, cleanActor, note);
                        }

                        var finalTask = new BlenderModelingTaskRecord(
                            TaskId: taskId,
                            CanvasId: resolvedCanvasId,
                            StageNodeId: request.StageNodeId,
                            ManifestId: request.ManifestId,
                            ManifestItemId: targetItem.ItemId,
                            ItemCode: targetItem.Code,
                            ItemName: targetItem.Name,
                            TemplateType: request.TemplateType,
                            ParametersJson: paramsJson,
                            Status: "succeeded",
                            ExecutionBackend: backendUsed,
                            BlendRelativePath: blendRel,
                            BackupRelativePath: backupRel,
                            BackupSha256: backupSha,
                            ExportRelativePath: exportRel,
                            ExportFormat: exportFormat,
                            PreviewRelativePath: previewAsset is not null ? previewRel : null,
                            ExportedAssetId: exportedAsset?.AssetId,
                            PreviewAssetId: previewAsset?.AssetId,
                            MeasuredLength: measL,
                            MeasuredWidth: measW,
                            MeasuredHeight: measH,
                            MeasuredPivot: measPivot,
                            TriangleCount: triCount,
                            MaterialSlots: slots,
                            DimensionsWithinTolerance: dimOk,
                            PivotVerified: pivOk,
                            ErrorCode: null,
                            ErrorMessage: null,
                            ActorSource: cleanActor,
                            CreatedAt: startedAt,
                            UpdatedAt: DateTimeOffset.UtcNow);

                        store.SaveBlenderModelingTask(finalTask);
                        string summary = $"Blender 5.2 完成 {targetItem.Code}「{targetItem.Name}」({request.TemplateType})：{measL:0.##}×{measW:0.##}×{measH:0.##}m，{triCount ?? 0} 面，导出 {exportRel}" +
                            (backupRel is not null ? $"（已备份 {backupRel}）" : string.Empty);
                        store.AppendBlenderModelingAudit(
                            taskId, request.ManifestId, targetItem.Code, "model_item", cleanActor, backendUsed,
                            blendRel, backupRel, backupSha, "succeeded", summary, resolvedCanvasId);
                        terminalWritten = true;

                        onProjectEvent?.Invoke("manifest.updated", manifestPath, finalTask.CanvasId);
                        onProjectEvent?.Invoke("asset.imported", manifestPath, finalTask.CanvasId);
                        onProjectEvent?.Invoke("blender.updated", manifestPath, finalTask.CanvasId);

                        return new BlenderRunModelingResult(finalTask, updatedItem, exportedAsset, previewAsset, summary);
                    }
                    catch (Exception step3Ex)
                    {
                        // Best-effort rollback of promoted files; NEVER swallow rollback failures!
                        // Recovery journal stores strictly project-relative paths, project/task identity,
                        // expected current & backup SHA-256 hashes, and monotonic generation (ZERO absolute paths).
                        var unrecovered = new List<BlenderUnrecoveredFile>();
                        foreach ((string relPath, string finalAbs, string? bkpRel, string? bkpAbs, string? bkpSha, string promotedSha) in promoted)
                        {
                            try
                            {
                                TestRollbackFault?.Invoke(relPath);
                                if (!string.IsNullOrWhiteSpace(bkpAbs) && File.Exists(bkpAbs))
                                    AtomicPromoteFile(bkpAbs, finalAbs);
                                else if (File.Exists(finalAbs))
                                    File.Delete(finalAbs);
                            }
                            catch (Exception rbEx)
                            {
                                unrecovered.Add(new BlenderUnrecoveredFile(
                                    RelativePath: relPath,
                                    BackupRelativePath: bkpRel,
                                    ExpectedBackupSha256: bkpSha,
                                    ExpectedCurrentSha256: promotedSha,
                                    ErrorMessage: AgentProcessLauncher.RedactSecrets(rbEx.Message)));
                            }
                        }

                        if (unrecovered.Count > 0)
                        {
                            string perFileReport = string.Join("；", unrecovered.Select(u =>
                                $"{u.RelativePath}（{(string.IsNullOrWhiteSpace(u.BackupRelativePath) ? "新建文件未删除" : $"备份 {u.BackupRelativePath} 未还原")}：{u.ErrorMessage}）"));
                            string inDoubtMsg = $"Step 3 提交失败（{AgentProcessLauncher.RedactSecrets(step3Ex.Message)}）且部分文件回滚失败（磁盘可能处于混合状态 / in_doubt）。未恢复路径：{perFileReport}。已保留待恢复日志供重启/后续自动恢复。";
                            var inDoubtTask = BuildTerminalTaskRecord(
                                taskId, resolvedCanvasId, request, targetItem, paramsJson, backendUsed,
                                blendRel, backupRel, backupSha, exportRel, exportFormat, previewRel, cleanActor, startedAt,
                                terminalStatus: "rollback_failed", errorCode: "blender_rollback_in_doubt", errorMessage: inDoubtMsg);
                            long gen = 1;
                            string? journalPath = TryWritePendingRecoveryJournal(new BlenderPendingRecoveryJournal(
                                SchemaVersion: RecoveryJournalSchemaVersion,
                                JournalId: recoveryJournalId,
                                Generation: gen,
                                ProjectId: projectId,
                                TaskId: taskId,
                                ManifestPath: manifestPath,
                                Kind: "rollback_in_doubt",
                                NeedsTerminalDbWrite: true,
                                TaskRecord: inDoubtTask,
                                AuditAction: "model_item",
                                AuditOutcome: "rollback_failed",
                                AuditSummary: inDoubtMsg,
                                UnrecoveredFiles: [.. unrecovered],
                                CreatedAt: DateTimeOffset.UtcNow));
                            throw new BlenderRollbackInDoubtException(step3Ex, recoveryJournalId, gen, unrecovered, journalPath, inDoubtMsg);
                        }
                        throw;
                    }
                }, ct).ConfigureAwait(false);
            }
            finally
            {
                projRecoveryLock.Release();
            }

            return result;
        }
        catch (BlenderRollbackInDoubtException rbEx) when (taskPersisted && !terminalWritten)
        {
            SemaphoreSlim projRecoveryLock = GetProjectRecoveryLock(manifestPath);
            await projRecoveryLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                long nextGen = rbEx.JournalGeneration + 1;
                (bool persisted, string? journalPath, string? persistErr) = await PersistTerminalFailureAsync(
                    manifestPath, projectId, rbEx.JournalId, nextGen, taskId, resolvedCanvasId, request, targetItem, paramsJson, backendUsed,
                    blendRel, backupRel, backupSha, exportRel, exportFormat, previewRel, cleanActor, startedAt,
                    terminalStatus: "rollback_failed",
                    errorCode: "blender_rollback_in_doubt",
                    errorMessage: rbEx.Message,
                    auditOutcome: "rollback_failed",
                    unrecoveredFiles: [.. rbEx.UnrecoveredFiles]).ConfigureAwait(false);
                terminalWritten = persisted;

                if (persisted)
                {
                    // Terminal rollback_failed state is in SQLite, but keep recovery journal on disk so unrecovered files are still reconciled!
                    var inDoubtTask = BuildTerminalTaskRecord(
                        taskId, resolvedCanvasId, request, targetItem, paramsJson, backendUsed,
                        blendRel, backupRel, backupSha, exportRel, exportFormat, previewRel, cleanActor, startedAt,
                        terminalStatus: "rollback_failed", errorCode: "blender_rollback_in_doubt", errorMessage: rbEx.Message);
                    TryWritePendingRecoveryJournal(new BlenderPendingRecoveryJournal(
                        SchemaVersion: RecoveryJournalSchemaVersion,
                        JournalId: rbEx.JournalId,
                        Generation: nextGen,
                        ProjectId: projectId,
                        TaskId: taskId,
                        ManifestPath: manifestPath,
                        Kind: "rollback_in_doubt",
                        NeedsTerminalDbWrite: false,
                        TaskRecord: inDoubtTask,
                        AuditAction: "model_item",
                        AuditOutcome: "rollback_failed",
                        AuditSummary: rbEx.Message,
                        UnrecoveredFiles: [.. rbEx.UnrecoveredFiles],
                        CreatedAt: DateTimeOffset.UtcNow));
                    throw new BackendException("blender_rollback_in_doubt", rbEx.Message);
                }

                throw new BackendException(
                    "terminal_persist_failed",
                    $"Blender 任务 {taskId:D} 回滚失败且终态（rollback_failed）持久化重试均失败（{persistErr}）；原回滚状态：{rbEx.Message}；待恢复日志：{journalPath ?? rbEx.RecoveryJournalPath ?? "(write_failed)"}");
            }
            finally
            {
                projRecoveryLock.Release();
            }
        }
        catch (OperationCanceledException) when (taskPersisted && !terminalWritten)
        {
            const string cancelMsg = "Blender 建模任务已取消。";
            SemaphoreSlim projRecoveryLock = GetProjectRecoveryLock(manifestPath);
            await projRecoveryLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                (bool persisted, string? journalPath, string? persistErr) = await PersistTerminalFailureAsync(
                    manifestPath, projectId, recoveryJournalId, 1, taskId, resolvedCanvasId, request, targetItem, paramsJson, backendUsed,
                    blendRel, backupRel, backupSha, exportRel, exportFormat, previewRel, cleanActor, startedAt,
                    terminalStatus: "cancelled",
                    errorCode: "blender_cancelled",
                    errorMessage: cancelMsg,
                    auditOutcome: "cancelled",
                    unrecoveredFiles: []).ConfigureAwait(false);
                terminalWritten = persisted;
                if (!persisted)
                {
                    throw new BackendException(
                        "terminal_persist_failed",
                        $"Blender 任务 {taskId:D} 已取消，但终态持久化重试均失败（{persistErr}）；已落盘待恢复日志 {journalPath ?? "(write_failed)"} 供重启/后续自动对账。");
                }
            }
            finally
            {
                projRecoveryLock.Release();
            }
            throw;
        }
        catch (Exception ex) when (taskPersisted && !terminalWritten)
        {
            string code = ex switch
            {
                BackendException be => be.Code,
                ProjectException pe => pe.Code,
                _ => "blender_postprocess_failed",
            };
            string msg = AgentProcessLauncher.RedactSecrets(ex.Message);
            SemaphoreSlim projRecoveryLock = GetProjectRecoveryLock(manifestPath);
            await projRecoveryLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                (bool persisted, string? journalPath, string? persistErr) = await PersistTerminalFailureAsync(
                    manifestPath, projectId, recoveryJournalId, 1, taskId, resolvedCanvasId, request, targetItem, paramsJson, backendUsed,
                    blendRel, backupRel, backupSha, exportRel, exportFormat, previewRel, cleanActor, startedAt,
                    terminalStatus: "failed",
                    errorCode: code,
                    errorMessage: msg,
                    auditOutcome: "failed",
                    unrecoveredFiles: []).ConfigureAwait(false);
                terminalWritten = persisted;
                if (!persisted)
                {
                    throw new BackendException(
                        "terminal_persist_failed",
                        $"Blender 任务 {taskId:D} 失败（{code}: {msg}）且终态持久化重试均失败（{persistErr}）；已落盘待恢复日志 {journalPath ?? "(write_failed)"} 供重启/后续自动对账。");
                }
            }
            finally
            {
                projRecoveryLock.Release();
            }
            throw;
        }
        finally
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void ValidateApprovalSnapshot(
        BlenderModelingApprovalSnapshot approval,
        ManifestItem liveItem,
        bool writeBackManifest,
        BlenderFileFingerprint liveBlendFp,
        BlenderFileFingerprint liveExportFp,
        BlenderFileFingerprint? livePreviewFp)
    {
        bool nowConfirmed = writeBackManifest && ManifestCatalog.IsConfirmedStatus(liveItem.Status);
        if (!approval.ApprovedForConfirmedItem && nowConfirmed)
        {
            throw new ProjectException(
                "mcp_approval_stale",
                $"审批与执行期间条目 {liveItem.Code} 已变为已确认状态（{liveItem.Status}），需重新经 L2 权限卡确认。");
        }

        if (liveItem.Revision != approval.ExpectedItemRevision ||
            !string.Equals(liveItem.ContentSha256, approval.ExpectedItemContentSha256, StringComparison.Ordinal))
        {
            throw new ProjectException(
                "mcp_approval_stale",
                $"审批与执行期间条目 {liveItem.Code} 已被并发修改（修订 {approval.ExpectedItemRevision} → {liveItem.Revision}），需重新审批。");
        }

        bool anyFileExistsNow = liveBlendFp.Exists || liveExportFp.Exists || (livePreviewFp?.Exists == true);
        if (!approval.ApprovedForOverwrite && anyFileExistsNow)
        {
            throw new ProjectException(
                "mcp_approval_stale",
                "审批与执行期间目标文件（.blend / 导出模型 / 预览截图）已在磁盘出现，覆盖已有资产需重新经 L2 权限卡确认。");
        }

        if (!Equals(liveBlendFp, approval.BlendFingerprint) ||
            !Equals(liveExportFp, approval.ExportFingerprint) ||
            !Equals(livePreviewFp, approval.PreviewFingerprint))
        {
            throw new ProjectException(
                "mcp_approval_stale",
                "审批与执行期间目标文件指纹已发生漂移，为防止静默覆盖未审查改动已中止，请重新发起确认。");
        }
    }

    private static string VerifyStagedArtifact(string stagedAbsPath, JsonElement report, string shaPropName, string label)
    {
        if (!File.Exists(stagedAbsPath))
            throw new BackendException("blender_artifact_missing", $"Blender 未在本次隔离临时目录生成预期的 {label} 产物。");
        var fi = new FileInfo(stagedAbsPath);
        if (fi.Length == 0)
            throw new BackendException("blender_artifact_empty", $"Blender 生成的 {label} 产物为空文件。");
        string? expectedSha = report.TryGetProperty(shaPropName, out JsonElement el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
        if (string.IsNullOrWhiteSpace(expectedSha))
            throw new BackendException("blender_artifact_unverified", $"Blender 报告缺少 {label} 的 SHA-256 校验值。");
        string actualSha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(stagedAbsPath)));
        if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            throw new BackendException("blender_artifact_corrupt", $"Blender 生成的 {label} 产物 SHA-256 校验不匹配。");
        return actualSha;
    }

    private string RecoveryJournalDirectory => Path.Combine(_dataDirectory, "blender-recovery");

    private string RecoveryQuarantineDirectory => Path.Combine(_dataDirectory, "blender-recovery", "quarantine");

    private static bool IsValidSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(static c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'));

    private static string ComputeFileSha256(string absPath) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(absPath)));

    private static Guid DeriveDeterministicAuditId(Guid journalId, long generation, string action, string outcome)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"apeiform-blender-recovery:{journalId:N}:{generation}:{action}:{outcome}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static bool ContainsForbiddenAbsolutePathFields(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in element.EnumerateObject())
            {
                if (prop.Name.Equals("finalAbsolutePath", StringComparison.OrdinalIgnoreCase) ||
                    prop.Name.Equals("backupAbsolutePath", StringComparison.OrdinalIgnoreCase) ||
                    prop.Name.Equals("absolutePath", StringComparison.OrdinalIgnoreCase) ||
                    prop.Name.Equals("absPath", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                if (ContainsForbiddenAbsolutePathFields(prop.Value))
                    return true;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (ContainsForbiddenAbsolutePathFields(item))
                    return true;
            }
        }
        return false;
    }

    private static void EnsureNoReparsePointWithinProject(string absPath, string projectRoot)
    {
        string normalizedRoot = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? cur = Path.GetFullPath(absPath);
        while (!string.IsNullOrWhiteSpace(cur))
        {
            if (File.Exists(cur) || Directory.Exists(cur))
            {
                FileAttributes attrs = File.GetAttributes(cur);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new ProjectException("invalid_path", $"恢复路径命中符号链接或联结目录（ReparsePoint），已拒绝操作：{cur}");
            }
            string trimmed = cur.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(trimmed, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                break;
            cur = Path.GetDirectoryName(trimmed);
        }
    }

    private string? QuarantineJournalFile(string filePath)
    {
        try
        {
            Directory.CreateDirectory(RecoveryQuarantineDirectory);
            string baseName = Path.GetFileNameWithoutExtension(filePath);
            string dest = Path.Combine(RecoveryQuarantineDirectory, $"{baseName}_{Guid.NewGuid():N}"[..Math.Min(baseName.Length + 1 + 8, 64)] + ".invalid.json");
            File.Move(filePath, dest, overwrite: false);
            return dest;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to quarantine invalid Blender recovery journal: {ex.GetType().Name}");
            return null;
        }
    }

    private bool MatchesOnDiskJournalGeneration(string filePath, Guid expectedJournalId, long expectedGeneration)
    {
        try
        {
            if (!File.Exists(filePath)) return false;
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(filePath, Encoding.UTF8));
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("journalId", out JsonElement jidEl) || jidEl.ValueKind != JsonValueKind.String ||
                !Guid.TryParse(jidEl.GetString(), out Guid diskJid) || diskJid != expectedJournalId)
                return false;
            if (!root.TryGetProperty("generation", out JsonElement genEl) || !genEl.TryGetInt64(out long diskGen) || diskGen != expectedGeneration)
                return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private string? TryWritePendingRecoveryJournal(BlenderPendingRecoveryJournal journal)
    {
        try
        {
            string dir = RecoveryJournalDirectory;
            Directory.CreateDirectory(dir);
            string finalPath = Path.Combine(dir, $"task-{journal.TaskId:N}.json");
            string tmpPath = Path.Combine(dir, $".task-{journal.TaskId:N}-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tmpPath, JsonSerializer.Serialize(journal, Json), new UTF8Encoding(false));
            File.Move(tmpPath, finalPath, overwrite: true);
            return finalPath;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to write Blender pending recovery journal: {ex.GetType().Name}");
            return null;
        }
    }

    private static BlenderModelingTaskRecord BuildTerminalTaskRecord(
        Guid taskId,
        Guid? canvasId,
        BlenderRunModelingRequest request,
        ManifestItem targetItem,
        string paramsJson,
        string backendUsed,
        string blendRel,
        string? backupRel,
        string? backupSha,
        string exportRel,
        string exportFormat,
        string previewRel,
        string cleanActor,
        DateTimeOffset startedAt,
        string terminalStatus,
        string errorCode,
        string errorMessage) =>
        new(
            TaskId: taskId,
            CanvasId: canvasId,
            StageNodeId: request.StageNodeId,
            ManifestId: request.ManifestId,
            ManifestItemId: targetItem.ItemId,
            ItemCode: targetItem.Code,
            ItemName: targetItem.Name,
            TemplateType: request.TemplateType,
            ParametersJson: paramsJson,
            Status: terminalStatus,
            ExecutionBackend: backendUsed,
            BlendRelativePath: blendRel,
            BackupRelativePath: backupRel,
            BackupSha256: backupSha,
            ExportRelativePath: exportRel,
            ExportFormat: exportFormat,
            PreviewRelativePath: request.RenderPreview ? previewRel : null,
            ExportedAssetId: null,
            PreviewAssetId: null,
            MeasuredLength: null,
            MeasuredWidth: null,
            MeasuredHeight: null,
            MeasuredPivot: null,
            TriangleCount: null,
            MaterialSlots: [],
            DimensionsWithinTolerance: false,
            PivotVerified: false,
            ErrorCode: errorCode,
            ErrorMessage: errorMessage,
            ActorSource: cleanActor,
            CreatedAt: startedAt,
            UpdatedAt: DateTimeOffset.UtcNow);

    private async Task<(bool Persisted, string? RecoveryJournalPath, string? PersistError)> PersistTerminalFailureAsync(
        string manifestPath,
        Guid projectId,
        Guid journalId,
        long journalGeneration,
        Guid taskId,
        Guid? canvasId,
        BlenderRunModelingRequest request,
        ManifestItem targetItem,
        string paramsJson,
        string backendUsed,
        string blendRel,
        string? backupRel,
        string? backupSha,
        string exportRel,
        string exportFormat,
        string previewRel,
        string cleanActor,
        DateTimeOffset startedAt,
        string terminalStatus,
        string errorCode,
        string errorMessage,
        string auditOutcome,
        BlenderUnrecoveredFile[] unrecoveredFiles)
    {
        BlenderModelingTaskRecord termTask = BuildTerminalTaskRecord(
            taskId, canvasId, request, targetItem, paramsJson, backendUsed,
            blendRel, backupRel, backupSha, exportRel, exportFormat, previewRel, cleanActor, startedAt,
            terminalStatus, errorCode, errorMessage);

        int[] backoffsMs = [0, 50, 150];
        Exception? lastError = null;
        for (int attempt = 0; attempt < backoffsMs.Length; attempt++)
        {
            if (backoffsMs[attempt] > 0)
                await Task.Delay(backoffsMs[attempt], CancellationToken.None).ConfigureAwait(false);
            try
            {
                TestTerminalPersistFault?.Invoke(taskId);
                await WithProjectAsync(manifestPath, store =>
                {
                    bool updated = store.TryReconcileBlenderModelingTaskTerminalState(
                        taskId,
                        request.ManifestId,
                        targetItem.Code,
                        blendRel,
                        allowedCurrentStatuses: ["running"],
                        nextStatus: terminalStatus,
                        errorCode: errorCode,
                        errorMessage: errorMessage,
                        backupRelPath: backupRel,
                        backupSha256: backupSha);
                    if (updated)
                    {
                        Guid auditId = DeriveDeterministicAuditId(journalId, journalGeneration, "model_item", auditOutcome);
                        store.AppendBlenderModelingAuditIdempotent(
                            auditId, taskId, request.ManifestId, targetItem.Code, "model_item", cleanActor, backendUsed,
                            blendRel, backupRel, backupSha, auditOutcome, errorMessage, canvasId);
                    }
                    return true;
                }, CancellationToken.None).ConfigureAwait(false);
                return (true, null, null);
            }
            catch (Exception ex)
            {
                lastError = ex;
                Trace.WriteLine($"PersistTerminalFailureAsync attempt {attempt + 1}/{backoffsMs.Length} failed: {ex.GetType().Name}");
            }
        }

        string errReason = AgentProcessLauncher.RedactSecrets(lastError?.Message ?? "unknown persistence error");
        string? journalPath = TryWritePendingRecoveryJournal(new BlenderPendingRecoveryJournal(
            SchemaVersion: RecoveryJournalSchemaVersion,
            JournalId: journalId,
            Generation: journalGeneration,
            ProjectId: projectId,
            TaskId: taskId,
            ManifestPath: manifestPath,
            Kind: unrecoveredFiles.Length > 0 ? "rollback_in_doubt" : "terminal_state_pending",
            NeedsTerminalDbWrite: true,
            TaskRecord: termTask,
            AuditAction: "model_item",
            AuditOutcome: auditOutcome,
            AuditSummary: errorMessage,
            UnrecoveredFiles: unrecoveredFiles,
            CreatedAt: DateTimeOffset.UtcNow));

        return (false, journalPath, errReason);
    }

    /// <summary>
    /// Serialized, idempotent, fail-closed recovery replay for <paramref name="manifestPath"/>:
    /// - Serialized per project via `_recoveryLocks[manifestPath]` AND unified project lock (`WithProjectAsync`).
    /// - Rejects &amp; quarantines any journal containing forbidden absolute path fields, invalid schema version,
    ///   project/task identity mismatch, path traversal / protected-dir / reparse-point violation, or missing hash metadata.
    /// - Re-resolves ALL relative paths inside the project lock, verifies backup SHA-256 and current on-disk SHA-256
    ///   before restoring/deleting (on hash mismatch reports conflict &amp; preserves newer file without overwriting).
    /// - Reconciles SQLite terminal state CONDITIONALLY (`WHERE status IN (...)` + task identity) so already-finalized
    ///   tasks (e.g. `succeeded`) are NEVER overwritten, with deterministic audit ID deduplication.
    /// - Verifies `(JournalId, Generation)` matches on disk before deleting a resolved journal.
    /// </summary>
    public async Task<BlenderRecoveryReport> RecoverPendingJournalsAsync(string manifestPath, CancellationToken ct = default)
    {
        string targetManifest = Path.GetFullPath(manifestPath.Trim());
        string dir = RecoveryJournalDirectory;
        if (!Directory.Exists(dir))
            return new BlenderRecoveryReport(0, 0, 0, 0, 0, [], []);

        SemaphoreSlim projRecoveryLock = GetProjectRecoveryLock(targetManifest);
        await projRecoveryLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(dir))
                return new BlenderRecoveryReport(0, 0, 0, 0, 0, [], []);

            string[] files = Directory.GetFiles(dir, "task-*.json");
            if (files.Length == 0)
                return new BlenderRecoveryReport(0, 0, 0, 0, 0, [], []);

            int found = 0;
            int resolved = 0;
            int filesRestored = 0;
            int terminalsReconciled = 0;
            int quarantined = 0;
            var remainingPaths = new List<string>();
            var conflictPaths = new List<string>();
            string projectRoot = Path.GetDirectoryName(targetManifest)!;

            foreach (string file in files)
            {
                if (!File.Exists(file))
                    continue;

                string rawJson;
                try { rawJson = File.ReadAllText(file, Encoding.UTF8); }
                catch { continue; }

                // Step A: Pre-parse JSON strictly, check target manifestPath & forbidden absolute path fields!
                JsonDocument? doc = null;
                BlenderPendingRecoveryJournal? journal = null;
                string? preInvalidReason = null;
                string? parsedManifestPath = null;
                try
                {
                    doc = JsonDocument.Parse(rawJson);
                    JsonElement root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        preInvalidReason = "恢复日志根节点非 JSON 对象";
                    }
                    else
                    {
                        if (root.TryGetProperty("manifestPath", out JsonElement mpEl) && mpEl.ValueKind == JsonValueKind.String)
                            parsedManifestPath = mpEl.GetString();

                        // If this journal clearly belongs to another project, skip without touching it.
                        if (!string.IsNullOrWhiteSpace(parsedManifestPath))
                        {
                            string normParsed;
                            try { normParsed = Path.GetFullPath(parsedManifestPath.Trim()); }
                            catch { normParsed = string.Empty; }
                            if (normParsed.Length > 0 && !string.Equals(normParsed, targetManifest, StringComparison.OrdinalIgnoreCase))
                                continue;
                        }

                        if (ContainsForbiddenAbsolutePathFields(root))
                        {
                            preInvalidReason = "恢复日志包含被禁止的绝对路径字段（finalAbsolutePath / backupAbsolutePath / absolutePath）";
                        }
                        else
                        {
                            journal = JsonSerializer.Deserialize<BlenderPendingRecoveryJournal>(rawJson, Json);
                            if (journal is null)
                                preInvalidReason = "恢复日志反序列化为空";
                            else if (journal.SchemaVersion != RecoveryJournalSchemaVersion)
                                preInvalidReason = $"不支持的恢复日志 schema 版本：{journal.SchemaVersion}";
                            else if (journal.JournalId == Guid.Empty || journal.TaskId == Guid.Empty || journal.ProjectId == Guid.Empty || journal.Generation <= 0)
                                preInvalidReason = "恢复日志缺少有效的 journalId / taskId / projectId / generation";
                            else if (journal.TaskRecord is null || journal.TaskRecord.TaskId != journal.TaskId)
                                preInvalidReason = "恢复日志 taskRecord 缺失或 taskId 不一致";
                        }
                    }
                }
                catch (Exception ex)
                {
                    preInvalidReason = $"恢复日志 JSON 格式无效：{ex.Message}";
                }
                finally
                {
                    doc?.Dispose();
                }

                if (preInvalidReason is not null || journal is null)
                {
                    found++;
                    QuarantineJournalFile(file);
                    quarantined++;
                    try
                    {
                        await WithProjectAsync(targetManifest, store =>
                        {
                            Guid qId = DeriveDeterministicAuditId(journal?.JournalId ?? Guid.NewGuid(), journal?.Generation ?? 0, "recovery_quarantine", "quarantined");
                            store.AppendBlenderModelingAuditIdempotent(
                                qId, journal?.TaskId, journal?.TaskRecord?.ManifestId, journal?.TaskRecord?.ItemCode,
                                "recovery_quarantine", "system", "blender_recovery",
                                Path.GetFileName(file), null, null, "quarantined",
                                $"已隔离无效/篡改恢复日志：{preInvalidReason}", journal?.TaskRecord?.CanvasId);
                            return true;
                        }, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch { }
                    continue;
                }

                found++;

                // Step B: Execute ALL validation, file restoration, and conditional SQLite reconciliation INSIDE the unified project lock!
                try
                {
                    TestTerminalPersistFault?.Invoke(journal.TaskId);
                    await WithProjectAsync(targetManifest, store =>
                    {
                        ProjectSnapshot snap = store.GetSnapshot();
                        if (journal.ProjectId != snap.ProjectId)
                        {
                            QuarantineJournalFile(file);
                            quarantined++;
                            Guid qId = DeriveDeterministicAuditId(journal.JournalId, journal.Generation, "recovery_quarantine", "project_mismatch");
                            store.AppendBlenderModelingAuditIdempotent(
                                qId, journal.TaskId, journal.TaskRecord.ManifestId, journal.TaskRecord.ItemCode,
                                "recovery_quarantine", "system", "blender_recovery",
                                Path.GetFileName(file), null, null, "quarantined",
                                $"已隔离跨项目篡改恢复日志（日志 projectId={journal.ProjectId:D} != 当前项目 {snap.ProjectId:D}）",
                                journal.TaskRecord.CanvasId);
                            return true;
                        }

                        BlenderModelingTaskRecord? dbTask = store.GetBlenderModelingTask(journal.TaskId);
                        if (dbTask is null ||
                            dbTask.ManifestId != journal.TaskRecord.ManifestId ||
                            !string.Equals(dbTask.ItemCode, journal.TaskRecord.ItemCode, StringComparison.Ordinal) ||
                            !string.Equals(dbTask.BlendRelativePath, journal.TaskRecord.BlendRelativePath, StringComparison.OrdinalIgnoreCase))
                        {
                            QuarantineJournalFile(file);
                            quarantined++;
                            Guid qId = DeriveDeterministicAuditId(journal.JournalId, journal.Generation, "recovery_quarantine", "task_mismatch");
                            store.AppendBlenderModelingAuditIdempotent(
                                qId, journal.TaskId, journal.TaskRecord.ManifestId, journal.TaskRecord.ItemCode,
                                "recovery_quarantine", "system", "blender_recovery",
                                Path.GetFileName(file), null, null, "quarantined",
                                "已隔离任务归属/身份不匹配的恢复日志（任务不存在或 manifestId/itemCode/blendPath 不一致）",
                                journal.TaskRecord.CanvasId);
                            return true;
                        }

                        // Pre-validate EVERY relative path & hash metadata BEFORE touching any file on disk!
                        var validatedOps = new List<(BlenderUnrecoveredFile Entry, string CleanRel, string FinalAbs, string? CleanBkpRel, string? BkpAbs)>();
                        foreach (BlenderUnrecoveredFile u in journal.UnrecoveredFiles ?? [])
                        {
                            try
                            {
                                if (string.IsNullOrWhiteSpace(u.RelativePath) || Path.IsPathRooted(u.RelativePath))
                                    throw new ProjectException("invalid_path", $"恢复目标路径非法或为绝对路径：{u.RelativePath}");
                                if (!IsValidSha256Hex(u.ExpectedCurrentSha256))
                                    throw new ProjectException("invalid_journal", $"恢复条目缺少有效的预期产物 SHA-256：{u.RelativePath}");

                                string cleanRel = store.ValidateRelativeProjectFilePath(u.RelativePath);
                                string finalAbs = store.ResolveValidatedRelativeProjectFilePath(cleanRel);
                                EnsureNoReparsePointWithinProject(finalAbs, projectRoot);

                                string? cleanBkpRel = null;
                                string? bkpAbs = null;
                                if (!string.IsNullOrWhiteSpace(u.BackupRelativePath))
                                {
                                    if (Path.IsPathRooted(u.BackupRelativePath))
                                        throw new ProjectException("invalid_path", $"恢复备份源路径非法或为绝对路径：{u.BackupRelativePath}");
                                    cleanBkpRel = store.ValidateRelativeProjectFilePath(u.BackupRelativePath);
                                    if (!cleanBkpRel.StartsWith("modeling/backups/", StringComparison.OrdinalIgnoreCase))
                                        throw new ProjectException("invalid_path", $"恢复备份源必须位于 modeling/backups/ 目录内：{cleanBkpRel}");
                                    if (!IsValidSha256Hex(u.ExpectedBackupSha256))
                                        throw new ProjectException("invalid_journal", $"恢复条目缺少有效的预期备份 SHA-256：{cleanBkpRel}");
                                    bkpAbs = store.ResolveValidatedRelativeProjectFilePath(cleanBkpRel);
                                    EnsureNoReparsePointWithinProject(bkpAbs, projectRoot);
                                }

                                validatedOps.Add((u, cleanRel, finalAbs, cleanBkpRel, bkpAbs));
                            }
                            catch (Exception valEx)
                            {
                                QuarantineJournalFile(file);
                                quarantined++;
                                Guid qId = DeriveDeterministicAuditId(journal.JournalId, journal.Generation, "recovery_quarantine", "path_or_hash_invalid");
                                store.AppendBlenderModelingAuditIdempotent(
                                    qId, journal.TaskId, dbTask.ManifestId, dbTask.ItemCode,
                                    "recovery_quarantine", "system", "blender_recovery",
                                    u.RelativePath, u.BackupRelativePath, null, "quarantined",
                                    $"已隔离非法恢复日志：{AgentProcessLauncher.RedactSecrets(valEx.Message)}",
                                    dbTask.CanvasId);
                                return true;
                            }
                        }

                        // Guard #3: If task is ALREADY finalized as `succeeded` (or another newer terminal state when only terminal write was pending),
                        // NEVER overwrite it or clobber its files!
                        if (string.Equals(dbTask.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
                        {
                            Guid skipId = DeriveDeterministicAuditId(journal.JournalId, journal.Generation, "recovery_skip", "already_succeeded");
                            store.AppendBlenderModelingAuditIdempotent(
                                skipId, journal.TaskId, dbTask.ManifestId, dbTask.ItemCode,
                                "recovery_skip", "system", dbTask.ExecutionBackend,
                                dbTask.BlendRelativePath, dbTask.BackupRelativePath, dbTask.BackupSha256,
                                "skipped_stale",
                                "任务已处于 succeeded 终态，已拒绝使用旧恢复日志覆盖终态或产物。",
                                dbTask.CanvasId);
                            if (MatchesOnDiskJournalGeneration(file, journal.JournalId, journal.Generation))
                            {
                                try { File.Delete(file); } catch { }
                            }
                            resolved++;
                            return true;
                        }

                        // Step B2: Process each validated file rollback INSIDE the project lock, verifying current & backup SHA-256!
                        var stillUnrecovered = new List<BlenderUnrecoveredFile>();
                        var conflictsForThis = new List<string>();
                        int restoredForThis = 0;

                        foreach ((BlenderUnrecoveredFile u, string cleanRel, string finalAbs, string? cleanBkpRel, string? bkpAbs) in validatedOps)
                        {
                            try
                            {
                                if (bkpAbs is not null && cleanBkpRel is not null)
                                {
                                    if (!File.Exists(bkpAbs))
                                        throw new IOException($"备份文件不存在：{cleanBkpRel}");
                                    string actualBkpSha = ComputeFileSha256(bkpAbs);
                                    if (!string.Equals(actualBkpSha, u.ExpectedBackupSha256, StringComparison.OrdinalIgnoreCase))
                                    {
                                        string msg = $"备份文件 SHA-256 与日志记录不一致（可能已损坏或被篡改），拒绝还原：{cleanBkpRel}";
                                        conflictsForThis.Add(cleanRel);
                                        conflictPaths.Add(cleanRel);
                                        stillUnrecovered.Add(u with { ErrorMessage = msg });
                                        remainingPaths.Add(cleanRel);
                                        continue;
                                    }

                                    if (!File.Exists(finalAbs))
                                    {
                                        string msg = $"目标路径文件已消失，与预期产物哈希不符（存在冲突），已保留日志不覆盖：{cleanRel}";
                                        conflictsForThis.Add(cleanRel);
                                        conflictPaths.Add(cleanRel);
                                        stillUnrecovered.Add(u with { ErrorMessage = msg });
                                        remainingPaths.Add(cleanRel);
                                        continue;
                                    }

                                    string curSha = ComputeFileSha256(finalAbs);
                                    if (string.Equals(curSha, u.ExpectedBackupSha256, StringComparison.OrdinalIgnoreCase))
                                    {
                                        // Already restored on an earlier pass (idempotent no-op)
                                        restoredForThis++;
                                        continue;
                                    }

                                    if (!string.Equals(curSha, u.ExpectedCurrentSha256, StringComparison.OrdinalIgnoreCase))
                                    {
                                        string msg = $"目标路径文件已被更新（当前 SHA-256 与日志预期产物不符），为防止覆盖新文件已停止回滚：{cleanRel}";
                                        conflictsForThis.Add(cleanRel);
                                        conflictPaths.Add(cleanRel);
                                        stillUnrecovered.Add(u with { ErrorMessage = msg });
                                        remainingPaths.Add(cleanRel);
                                        continue;
                                    }

                                    TestRollbackFault?.Invoke(cleanRel);
                                    AtomicPromoteFile(bkpAbs, finalAbs);
                                    string postSha = ComputeFileSha256(finalAbs);
                                    if (!string.Equals(postSha, u.ExpectedBackupSha256, StringComparison.OrdinalIgnoreCase))
                                        throw new IOException($"还原后 SHA-256 校验不一致：{cleanRel}");
                                    restoredForThis++;
                                    filesRestored++;
                                }
                                else
                                {
                                    // Newly created file that failed to delete on rollback
                                    if (!File.Exists(finalAbs))
                                    {
                                        restoredForThis++;
                                        continue;
                                    }

                                    string curSha = ComputeFileSha256(finalAbs);
                                    if (!string.Equals(curSha, u.ExpectedCurrentSha256, StringComparison.OrdinalIgnoreCase))
                                    {
                                        string msg = $"目标路径已存在不同内容的新文件（当前 SHA-256 与日志预期产物不符），为防止误删已保留文件：{cleanRel}";
                                        conflictsForThis.Add(cleanRel);
                                        conflictPaths.Add(cleanRel);
                                        stillUnrecovered.Add(u with { ErrorMessage = msg });
                                        remainingPaths.Add(cleanRel);
                                        continue;
                                    }

                                    TestRollbackFault?.Invoke(cleanRel);
                                    File.Delete(finalAbs);
                                    restoredForThis++;
                                    filesRestored++;
                                }
                            }
                            catch (Exception rbEx)
                            {
                                stillUnrecovered.Add(u with { ErrorMessage = AgentProcessLauncher.RedactSecrets(rbEx.Message) });
                                remainingPaths.Add(cleanRel);
                            }
                        }

                        if (conflictsForThis.Count > 0)
                        {
                            Guid cId = DeriveDeterministicAuditId(journal.JournalId, journal.Generation, "rollback_recovery", "rollback_conflict");
                            store.AppendBlenderModelingAuditIdempotent(
                                cId, journal.TaskId, dbTask.ManifestId, dbTask.ItemCode,
                                "rollback_recovery", "system", dbTask.ExecutionBackend,
                                dbTask.BlendRelativePath, dbTask.BackupRelativePath, dbTask.BackupSha256,
                                "rollback_conflict",
                                $"恢复检测到目标文件冲突，已停止回滚并保留新文件：{string.Join("，", conflictsForThis)}",
                                dbTask.CanvasId);
                        }

                        // Step B3: Conditional SQLite terminal state reconciliation (NEVER overwrites non-matching/newer terminal state!)
                        bool dbPending = journal.NeedsTerminalDbWrite;
                        if (dbPending)
                        {
                            bool reconciled = store.TryReconcileBlenderModelingTaskTerminalState(
                                journal.TaskId,
                                dbTask.ManifestId,
                                dbTask.ItemCode,
                                dbTask.BlendRelativePath,
                                allowedCurrentStatuses: ["running"],
                                nextStatus: journal.TaskRecord.Status,
                                errorCode: journal.TaskRecord.ErrorCode,
                                errorMessage: journal.TaskRecord.ErrorMessage,
                                backupRelPath: journal.TaskRecord.BackupRelativePath,
                                backupSha256: journal.TaskRecord.BackupSha256);
                            if (reconciled)
                            {
                                terminalsReconciled++;
                                Guid tAuditId = DeriveDeterministicAuditId(journal.JournalId, journal.Generation, journal.AuditAction, journal.AuditOutcome);
                                store.AppendBlenderModelingAuditIdempotent(
                                    tAuditId,
                                    journal.TaskId,
                                    dbTask.ManifestId,
                                    dbTask.ItemCode,
                                    journal.AuditAction,
                                    journal.TaskRecord.ActorSource,
                                    journal.TaskRecord.ExecutionBackend,
                                    dbTask.BlendRelativePath,
                                    journal.TaskRecord.BackupRelativePath,
                                    journal.TaskRecord.BackupSha256,
                                    journal.AuditOutcome,
                                    $"[恢复对账] {journal.AuditSummary}",
                                    dbTask.CanvasId);
                            }
                            else
                            {
                                Guid sAuditId = DeriveDeterministicAuditId(journal.JournalId, journal.Generation, "terminal_reconcile", "skipped_already_terminal");
                                store.AppendBlenderModelingAuditIdempotent(
                                    sAuditId,
                                    journal.TaskId,
                                    dbTask.ManifestId,
                                    dbTask.ItemCode,
                                    "terminal_reconcile",
                                    "system",
                                    dbTask.ExecutionBackend,
                                    dbTask.BlendRelativePath,
                                    dbTask.BackupRelativePath,
                                    dbTask.BackupSha256,
                                    "skipped_already_terminal",
                                    $"任务当前状态为 {dbTask.Status}，条件对账跳过写入以避免覆盖已有终态。",
                                    dbTask.CanvasId);
                            }
                            dbPending = false;
                        }

                        if (validatedOps.Count > 0 && stillUnrecovered.Count == 0 && conflictsForThis.Count == 0)
                        {
                            store.TryReconcileBlenderModelingTaskTerminalState(
                                journal.TaskId,
                                dbTask.ManifestId,
                                dbTask.ItemCode,
                                dbTask.BlendRelativePath,
                                allowedCurrentStatuses: ["rollback_failed", "running"],
                                nextStatus: "failed",
                                errorCode: "blender_rollback_recovered",
                                errorMessage: $"启动/后续恢复已校验并还原全部 {restoredForThis} 个未回滚文件，磁盘状态已对齐。");
                            Guid rAuditId = DeriveDeterministicAuditId(journal.JournalId, journal.Generation, "rollback_recovery", "rollback_recovered");
                            store.AppendBlenderModelingAuditIdempotent(
                                rAuditId,
                                journal.TaskId,
                                dbTask.ManifestId,
                                dbTask.ItemCode,
                                "rollback_recovery",
                                "system",
                                dbTask.ExecutionBackend,
                                dbTask.BlendRelativePath,
                                dbTask.BackupRelativePath,
                                dbTask.BackupSha256,
                                "rollback_recovered",
                                $"已自动恢复全部 {restoredForThis} 个回滚遗留文件。",
                                dbTask.CanvasId);
                        }

                        // Step B4: Generation-verified journal deletion or update (still inside recovery lock + project lock!)
                        if (stillUnrecovered.Count == 0 && conflictsForThis.Count == 0 && !dbPending)
                        {
                            if (MatchesOnDiskJournalGeneration(file, journal.JournalId, journal.Generation))
                            {
                                try { File.Delete(file); } catch { }
                            }
                            resolved++;
                        }
                        else
                        {
                            bool changed = journal.NeedsTerminalDbWrite != dbPending || stillUnrecovered.Count != (journal.UnrecoveredFiles?.Length ?? 0);
                            if (changed && MatchesOnDiskJournalGeneration(file, journal.JournalId, journal.Generation))
                            {
                                TryWritePendingRecoveryJournal(journal with
                                {
                                    Generation = journal.Generation + 1,
                                    NeedsTerminalDbWrite = dbPending,
                                    UnrecoveredFiles = [.. stillUnrecovered],
                                });
                            }
                        }

                        return true;
                    }, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"Blender recovery journal replay deferred: {ex.GetType().Name}");
                    foreach (BlenderUnrecoveredFile u in journal.UnrecoveredFiles ?? [])
                        remainingPaths.Add(u.RelativePath);
                }
            }

            return new BlenderRecoveryReport(found, resolved, filesRestored, terminalsReconciled, quarantined, [.. remainingPaths], [.. conflictPaths]);
        }
        finally
        {
            projRecoveryLock.Release();
        }
    }

    public async Task<BlenderInspectSceneResult> InspectSceneAsync(BlenderInspectSceneRequest request, CancellationToken ct = default)
    {
        BlenderStatusInfo status = await DetectStatusAsync(ct).ConfigureAwait(false);
        string manifestPath = Path.GetFullPath(request.ManifestPath.Trim());

        if (request.UseLiveBridge || (string.IsNullOrWhiteSpace(request.BlendRelativePath) && status.LiveBridgeReachable))
        {
            if (!status.LiveBridgeReachable)
                throw new BackendException("blender_bridge_unreachable", $"本机 Blender Lab 官方 MCP 桥接（{status.BridgeHost}:{status.BridgePort}）未运行。");
            BlenderMcpBridgeClient.BridgeResponse br = await BlenderMcpBridgeClient.ExecuteCodeAsync(
                status.BridgeHost, status.BridgePort, BlenderTemplateScripts.SceneInspectScript, strictJson: true, ct: ct).ConfigureAwait(false);
            if (!br.Ok || br.Result is not JsonElement res)
                throw new BackendException("blender_inspect_failed", br.ErrorMessage ?? "读取实时 Blender 场景失败。");
            return ParseInspectResult("blender_lab_mcp_bridge", null, res);
        }

        if (!status.Installed || string.IsNullOrWhiteSpace(status.ExecutablePath))
            throw new BackendException("blender_not_installed", "未检测到本机 Blender 5.2，请先在设置页配置路径。");
        if (string.IsNullOrWhiteSpace(request.BlendRelativePath))
            throw new BackendException("blender_path_required", "请提供项目内相对 .blend 路径，或启用本机 Blender Lab MCP 实时桥接。");

        (string cleanRel, string absBlend) = await WithProjectAsync(manifestPath, store =>
        {
            string cr = store.ValidateRelativeProjectFilePath(request.BlendRelativePath);
            string ab = store.ResolveValidatedRelativeProjectFilePath(cr);
            return (cr, ab);
        }, ct).ConfigureAwait(false);
        if (!File.Exists(absBlend))
            throw new BackendException("file_missing", $"未找到指定的 .blend 文件：{cleanRel}");

        await _blenderGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            (bool ok, JsonElement? res, string? errCode, string? errMsg) = await RunIsolatedBlenderScriptAsync(
                status.ExecutablePath!,
                BlenderTemplateScripts.SceneInspectScript,
                configJson: "{}",
                blendFileToOpen: absBlend,
                ct).ConfigureAwait(false);
            if (!ok || res is not JsonElement el)
                throw new BackendException(errCode ?? "blender_inspect_failed", errMsg ?? "读取 .blend 场景信息失败。");
            return ParseInspectResult("blender_headless_controlled", cleanRel, el);
        }
        finally
        {
            _blenderGate.Release();
        }
    }

    private static (string BlendRel, string ExportRel, string? PreviewRel) ComputeAgentArtifactPaths(
        string taskKind,
        Guid taskId,
        string exportFormat,
        bool renderPreview)
    {
        string folder = taskKind == "assembly" ? "assemblies" : "materials";
        string prefix = $"modeling/agent-tasks/{folder}/{taskId:N}";
        return (
            $"{prefix}/model.blend",
            $"{prefix}/model.{exportFormat}",
            renderPreview ? $"{prefix}/preview.png" : null);
    }

    private static void ValidateAgentTransform(double[] values, string label, bool positive = false)
    {
        if (values is not { Length: 3 } || values.Any(value => !double.IsFinite(value)) ||
            values.Any(value => Math.Abs(value) > 1_000_000) ||
            (positive && values.Any(value => value <= 0.0001 || value > 1000)))
        {
            throw new BackendException("blender_invalid_transform", $"{label} 必须是三个有限数值。");
        }
    }

    private static (string BlendRel, string ExportRel, string? PreviewRel, bool TargetExists) PrepareAgentArtifactTargets(
        ProjectStore store,
        string taskKind,
        Guid taskId,
        string exportFormat,
        string? blendArg,
        string? exportArg,
        bool renderPreview,
        bool overwriteExisting)
    {
        (string defBlend, string defExport, string? defPreview) = ComputeAgentArtifactPaths(taskKind, taskId, exportFormat, renderPreview);
        string blendRel = store.ValidateRelativeProjectFilePath(string.IsNullOrWhiteSpace(blendArg) ? defBlend : blendArg);
        string exportRel = store.ValidateRelativeProjectFilePath(string.IsNullOrWhiteSpace(exportArg) ? defExport : exportArg);
        if (!blendRel.EndsWith(".blend", StringComparison.OrdinalIgnoreCase))
            throw new BackendException("blender_invalid_path", "Blender 源文件必须以 .blend 结尾。");
        if (!exportRel.EndsWith("." + exportFormat, StringComparison.OrdinalIgnoreCase))
            throw new BackendException("blender_invalid_path", $"导出文件扩展名必须与导出格式 .{exportFormat} 匹配。");
        string? previewRel = renderPreview ? store.ValidateRelativeProjectFilePath(defPreview!) : null;
        bool exists = new[] { blendRel, exportRel, previewRel }
            .Where(path => path is not null)
            .Any(path => File.Exists(store.ResolveValidatedRelativeProjectFilePath(path!)));
        if (exists && !overwriteExisting)
        {
            throw new BackendException(
                "blender_overwrite_confirmation_required",
                "目标模型文件已存在，覆盖已有资产需要显式确认（overwriteExisting=true）并经权限卡确认。");
        }
        return (blendRel, exportRel, previewRel, exists);
    }

    private static void PromoteAgentArtifacts(
        ProjectStore store,
        Guid taskId,
        IEnumerable<(string StagedAbs, string FinalRel)> files)
    {
        var promoted = new List<(string FinalAbs, string? BackupRel)>();
        try
        {
            foreach ((string stagedAbs, string finalRel) in files)
            {
                string finalAbs = store.ResolveValidatedRelativeProjectFilePath(finalRel);
                string? backupRel = File.Exists(finalAbs)
                    ? BackupFileCreateNew(store, finalRel, taskId).BackupRelPath
                    : null;
                AtomicPromoteFile(stagedAbs, finalAbs);
                promoted.Add((finalAbs, backupRel));
            }
        }
        catch
        {
            foreach ((string finalAbs, string? backupRel) in promoted.AsEnumerable().Reverse())
            {
                try
                {
                    if (backupRel is not null)
                        File.Copy(store.ResolveValidatedRelativeProjectFilePath(backupRel), finalAbs, overwrite: true);
                    else if (File.Exists(finalAbs))
                        File.Delete(finalAbs);
                }
                catch
                {
                }
            }
            throw;
        }
    }

    private static AssetSnapshot RequireAssetSnapshot(ProjectSnapshot snapshot, Guid assetId, string? requiredKind, string label)
    {
        AssetSnapshot asset = snapshot.Assets.FirstOrDefault(item => item.AssetId == assetId)
            ?? throw new BackendException("blender_asset_missing", $"{label}不存在：{assetId:D}。");
        if (asset.Missing)
            throw new BackendException("blender_asset_missing", $"{label}文件缺失：{asset.Name}。");
        if (requiredKind is not null && !string.Equals(asset.Kind, requiredKind, StringComparison.OrdinalIgnoreCase))
            throw new BackendException("blender_asset_kind_mismatch", $"{label}必须是 {requiredKind} 资产。");
        return asset;
    }

    public async Task<BlenderRunAssemblyResult> RunAssemblyAsync(
        BlenderRunAssemblyRequest request,
        string actorSource,
        Action<string, string, Guid?>? onProjectEvent = null,
        CancellationToken ct = default)
    {
        if (request.Parts is not { Length: >= 2 and <= 32 })
            throw new BackendException("blender_assembly_parts", "模块组装需要 2 到 32 个源模型。");
        foreach (BlenderAssemblyPart part in request.Parts)
        {
            if (part.AssetId == Guid.Empty)
                throw new BackendException("blender_assembly_parts", "每个组装源都必须指定模型资产。");
            ValidateAgentTransform(part.Position, "位置");
            ValidateAgentTransform(part.RotationDeg, "旋转");
            ValidateAgentTransform(part.Scale, "缩放", positive: true);
        }
        string exportFormat = string.IsNullOrWhiteSpace(request.ExportFormat) ? "glb" : request.ExportFormat.Trim().ToLowerInvariant();
        if (!BlenderModelingCatalog.IsValidExportFormat(exportFormat))
            throw new BackendException("blender_invalid_format", "导出格式仅支持 glb 或 fbx。");
        if (!double.IsFinite(request.GridUnitMeters) || request.GridUnitMeters is <= 0 or > 100)
            throw new BackendException("blender_invalid_snap_grid", "组装吸附网格必须是 (0, 100] 米内的有限数值。");
        BlenderStatusInfo status = await DetectStatusAsync(ct).ConfigureAwait(false);
        if (!status.Installed || string.IsNullOrWhiteSpace(status.ExecutablePath))
            throw new BackendException("blender_not_installed", "未检测到本机 Blender 5.2。");

        string manifestPath = Path.GetFullPath(request.ManifestPath.Trim());
        await RecoverPendingJournalsAsync(manifestPath, ct).ConfigureAwait(false);
        string cleanActor = string.Equals(actorSource, "agent", StringComparison.OrdinalIgnoreCase) ? "agent" : "ui";
        Guid taskId = Guid.NewGuid();
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        string itemCode = request.AgentRunId is Guid runId && runId != Guid.Empty ? runId.ToString("N") : taskId.ToString("N");
        string itemName = string.IsNullOrWhiteSpace(request.ResultTitle) ? "模块组装" : request.ResultTitle.Trim();
        string blendRel = string.Empty, exportRel = string.Empty;
        string? previewRel = null;
        bool targetExists = false;
        string stagingDir = Path.Combine(_dataDirectory, "blender-temp", $"agent-assembly-{taskId:N}");
        string stagedBlend = Path.Combine(stagingDir, "model.blend");
        string stagedExport = Path.Combine(stagingDir, $"model.{exportFormat}");
        string? stagedPreview = request.RenderPreview ? Path.Combine(stagingDir, "preview.png") : null;
        var parametersJson = JsonSerializer.Serialize(new
        {
            parts = request.Parts,
            referenceNote = request.ReferenceNote,
            agentRunId = request.AgentRunId,
            gridUnitMeters = request.GridUnitMeters,
            snapToGrid = request.SnapToGrid,
            alignToGround = request.AlignToGround,
        }, Json);

        await WithProjectAsync(manifestPath, store =>
        {
            ProjectSnapshot snapshot = store.GetSnapshot();
            if (!snapshot.Canvases.Any(canvas => canvas.CanvasId == request.CanvasId))
                throw new BackendException("blender_canvas_missing", "组装目标画布不存在。");
            foreach (BlenderAssemblyPart part in request.Parts)
                RequireAssetSnapshot(snapshot, part.AssetId, "model", "组装源模型");
            (blendRel, exportRel, previewRel, targetExists) = PrepareAgentArtifactTargets(
                store, "assembly", taskId, exportFormat, request.BlendRelativePath, request.ExportRelativePath,
                request.RenderPreview, request.OverwriteExisting);
            store.SaveBlenderModelingTask(new BlenderModelingTaskRecord(
                TaskId: taskId,
                CanvasId: request.CanvasId,
                StageNodeId: null,
                ManifestId: null,
                ManifestItemId: null,
                ItemCode: itemCode,
                ItemName: itemName,
                TemplateType: "assembly",
                ParametersJson: parametersJson,
                Status: "running",
                ExecutionBackend: "blender_headless_assembly",
                BlendRelativePath: blendRel,
                BackupRelativePath: null,
                BackupSha256: null,
                ExportRelativePath: exportRel,
                ExportFormat: exportFormat,
                PreviewRelativePath: previewRel,
                ExportedAssetId: null,
                PreviewAssetId: null,
                MeasuredLength: null,
                MeasuredWidth: null,
                MeasuredHeight: null,
                MeasuredPivot: null,
                TriangleCount: null,
                MaterialSlots: [],
                DimensionsWithinTolerance: false,
                PivotVerified: false,
                ErrorCode: null,
                ErrorMessage: null,
                ActorSource: cleanActor,
                CreatedAt: startedAt,
                UpdatedAt: startedAt));
            return true;
        }, ct).ConfigureAwait(false);

        try
        {
            Directory.CreateDirectory(stagingDir);
            var sources = new List<object>();
            await WithProjectAsync(manifestPath, store =>
            {
                ProjectSnapshot snapshot = store.GetSnapshot();
                foreach (BlenderAssemblyPart part in request.Parts)
                {
                    AssetSnapshot asset = RequireAssetSnapshot(snapshot, part.AssetId, "model", "组装源模型");
                    string relative = store.ValidateRelativeProjectFilePath(asset.RelativePath);
                    sources.Add(new
                    {
                        path = store.ResolveValidatedRelativeProjectFilePath(relative),
                        name = asset.Name,
                        position = part.Position,
                        rotationDeg = part.RotationDeg,
                        scale = part.Scale,
                    });
                }
                return true;
            }, ct).ConfigureAwait(false);
            string configJson = JsonSerializer.Serialize(new
            {
                taskId = taskId.ToString("N"),
                sources,
                exportPath = stagedExport,
                blendPath = stagedBlend,
                previewPath = stagedPreview,
                exportFormat,
                snapToGrid = request.SnapToGrid,
                gridUnitMeters = request.GridUnitMeters,
                alignToGround = request.AlignToGround,
            }, Json);
            await _blenderGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                (bool ok, JsonElement? report, string? errorCode, string? errorMessage) =
                    await RunIsolatedBlenderScriptAsync(status.ExecutablePath!, BlenderTemplateScripts.AssemblyScript, configJson, null, ct).ConfigureAwait(false);
                bool scriptOk = ok && report is JsonElement r && r.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.True;
                if (!scriptOk)
                    throw new BackendException(errorCode ?? "blender_assembly_failed", errorMessage ?? "Blender 模块组装失败。");
                int triangleCount = report!.Value.TryGetProperty("triangleCount", out JsonElement triEl) && triEl.TryGetInt32(out int tri) ? tri : 0;
                double length = report.Value.TryGetProperty("measuredLength", out JsonElement lEl) ? lEl.GetDouble() : 0;
                double width = report.Value.TryGetProperty("measuredWidth", out JsonElement wEl) ? wEl.GetDouble() : 0;
                double height = report.Value.TryGetProperty("measuredHeight", out JsonElement hEl) ? hEl.GetDouble() : 0;

                BlenderRunAssemblyResult result = await WithProjectAsync(manifestPath, store =>
                {
                    var files = new List<(string, string)> { (stagedBlend, blendRel), (stagedExport, exportRel) };
                    if (previewRel is not null && stagedPreview is not null) files.Add((stagedPreview, previewRel));
                    PromoteAgentArtifacts(store, taskId, files);
                    AssetSnapshot exported = store.ImportAssetWithMode(store.ResolveValidatedRelativeProjectFilePath(exportRel), "model", "clone");
                    AssetSnapshot? preview = previewRel is null ? null : store.ImportAssetWithMode(store.ResolveValidatedRelativeProjectFilePath(previewRel), "image", "clone");
                    var finalTask = new BlenderModelingTaskRecord(
                        taskId, request.CanvasId, null, null, null, itemCode, itemName, "assembly", parametersJson,
                        "succeeded", "blender_headless_assembly", blendRel, null, null, exportRel, exportFormat, previewRel,
                        exported.AssetId, preview?.AssetId, length, width, height, [0, 0, 0], triangleCount, [],
                        true, true, null, null, cleanActor, startedAt, DateTimeOffset.UtcNow);
                    store.SaveBlenderModelingTask(finalTask);
                    store.AppendBlenderModelingAudit(taskId, null, itemCode, "assemble_models", cleanActor, "blender_headless_assembly",
                        exportRel, null, null, "succeeded", $"组装 {request.Parts.Length} 个源模型并导出 {exportRel}", request.CanvasId);
                    string snapSummary = request.SnapToGrid
                        ? $"按 {request.GridUnitMeters:0.###}m 网格吸附"
                        : "未启用网格吸附";
                    string groundSummary = request.AlignToGround ? "并贴地" : string.Empty;
                    return new BlenderRunAssemblyResult(finalTask, exported, preview,
                        $"已组装 {request.Parts.Length} 个源模型，{snapSummary}{groundSummary}，导出 {exportRel}。");
                }, ct).ConfigureAwait(false);
                onProjectEvent?.Invoke("canvas.saved", manifestPath, request.CanvasId);
                return result;
            }
            finally
            {
                _blenderGate.Release();
            }
        }
        catch (Exception error)
        {
            await PersistAgentBlenderFailureAsync(manifestPath, taskId, cleanActor, request.CanvasId, itemCode, itemName,
                "assembly", parametersJson, blendRel, exportRel, previewRel, exportFormat, "blender_headless_assembly",
                "assemble_models", error).ConfigureAwait(false);
            throw;
        }
        finally
        {
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public async Task<BlenderRunMaterialResult> RunMaterialAsync(
        BlenderRunMaterialRequest request,
        string actorSource,
        Action<string, string, Guid?>? onProjectEvent = null,
        CancellationToken ct = default)
    {
        string exportFormat = string.IsNullOrWhiteSpace(request.ExportFormat) ? "glb" : request.ExportFormat.Trim().ToLowerInvariant();
        if (!BlenderModelingCatalog.IsValidExportFormat(exportFormat))
            throw new BackendException("blender_invalid_format", "导出格式仅支持 glb 或 fbx。");
        if (string.IsNullOrWhiteSpace(request.Prompt))
            throw new BackendException("material_prompt_required", "材质制作需要说明贴图风格或材质要求。");
        BlenderStatusInfo status = await DetectStatusAsync(ct).ConfigureAwait(false);
        if (!status.Installed || string.IsNullOrWhiteSpace(status.ExecutablePath))
            throw new BackendException("blender_not_installed", "未检测到本机 Blender 5.2。");

        string manifestPath = Path.GetFullPath(request.ManifestPath.Trim());
        await RecoverPendingJournalsAsync(manifestPath, ct).ConfigureAwait(false);
        string cleanActor = string.Equals(actorSource, "agent", StringComparison.OrdinalIgnoreCase) ? "agent" : "ui";
        Guid taskId = Guid.NewGuid();
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        string itemCode = request.AgentRunId is Guid runId && runId != Guid.Empty ? runId.ToString("N") : taskId.ToString("N");
        string itemName = string.IsNullOrWhiteSpace(request.ResultTitle) ? "材质模型" : request.ResultTitle.Trim();
        BlenderMaterialTextureInput[] textureInputs;
        Guid? generatedProviderId = request.ProviderId;
        string? generatedModelId = request.ModelId;

        if (request.TextureAssets is { Length: > 0 })
        {
            textureInputs = request.TextureAssets;
            if (textureInputs.Any(item => item.AssetId == Guid.Empty ||
                item.Kind is not ("baseColor" or "normal" or "roughness")))
                throw new BackendException("material_texture_invalid", "贴图必须指定 baseColor、normal 或 roughness 以及有效资产。");
            if (!textureInputs.Any(item => item.Kind == "baseColor"))
                throw new BackendException("material_texture_basecolor_required", "材质制作至少需要一张 baseColor 贴图。");
        }
        else
        {
            if (_generation is null)
                throw new BackendException("material_image_provider_missing", "当前后台未启用图片生成服务，无法生成材质贴图。");
            (Guid providerId, string modelId) = _generation.ResolveImageProvider(request.ProviderId, request.ModelId);
            generatedProviderId = providerId;
            generatedModelId = modelId;
            string[] kinds = (request.TextureKinds is { Length: > 0 } ? request.TextureKinds : ["baseColor"])
                .Distinct(StringComparer.Ordinal).ToArray();
            if (kinds.Length == 0 || kinds.Any(kind => kind is not ("baseColor" or "normal" or "roughness")))
                throw new BackendException("material_texture_invalid", "贴图类型仅支持 baseColor、normal、roughness。");
            var generated = new List<BlenderMaterialTextureInput>();
            FrozenInput[] inputs = await BuildMaterialGenerationInputsAsync(manifestPath, request).ConfigureAwait(false);
            foreach (string kind in kinds)
            {
                GeneratorSettings settings = new("image", "provider", modelId, 1, providerId, null);
                string prompt = $"{request.Prompt.Trim()}\n生成用于三维模型的 PBR {kind} 贴图，无缝平铺、无文字、无边框、正面平铺。";
                GenerationTask generatedTask = await _generation.RunProviderImageTaskAsync(
                    manifestPath, request.CanvasId, settings,
                    [new FrozenInput(Guid.NewGuid(), "text", prompt, TextRole: "positive", Slot: "material-texture-prompt"), .. inputs],
                    ct).ConfigureAwait(false);
                if (generatedTask.Status != "succeeded" || generatedTask.Outputs.FirstOrDefault()?.AssetId is not Guid textureAssetId)
                {
                    throw new BackendException("material_image_generation_failed",
                        generatedTask.Error ?? "图片生成渠道未返回可用的材质贴图。");
                }
                generated.Add(new BlenderMaterialTextureInput(kind, textureAssetId));
            }
            textureInputs = [.. generated];
        }

        string blendRel = string.Empty, exportRel = string.Empty;
        string? previewRel = null;
        bool targetExists = false;
        string stagingDir = Path.Combine(_dataDirectory, "blender-temp", $"agent-material-{taskId:N}");
        string stagedBlend = Path.Combine(stagingDir, "model.blend");
        string stagedExport = Path.Combine(stagingDir, $"model.{exportFormat}");
        string? stagedPreview = request.RenderPreview ? Path.Combine(stagingDir, "preview.png") : null;
        string parametersJson = JsonSerializer.Serialize(new
        {
            textureAssets = textureInputs,
            providerId = generatedProviderId,
            modelId = generatedModelId,
            agentRunId = request.AgentRunId,
            prompt = request.Prompt,
        }, Json);

        await WithProjectAsync(manifestPath, store =>
        {
            ProjectSnapshot snapshot = store.GetSnapshot();
            RequireAssetSnapshot(snapshot, request.SourceModelAssetId, "model", "源模型");
            foreach (BlenderMaterialTextureInput texture in textureInputs)
                RequireAssetSnapshot(snapshot, texture.AssetId, "image", $"{texture.Kind} 贴图");
            (blendRel, exportRel, previewRel, targetExists) = PrepareAgentArtifactTargets(
                store, "material", taskId, exportFormat, request.BlendRelativePath, request.ExportRelativePath,
                request.RenderPreview, request.OverwriteExisting);
            store.SaveBlenderModelingTask(new BlenderModelingTaskRecord(
                taskId, request.CanvasId, null, null, null, itemCode, itemName, "material", parametersJson,
                "running", "blender_headless_material", blendRel, null, null, exportRel, exportFormat, previewRel,
                null, null, null, null, null, null, null, [], false, false, null, null, cleanActor, startedAt, startedAt));
            return true;
        }, ct).ConfigureAwait(false);

        try
        {
            Directory.CreateDirectory(stagingDir);
            (string modelAbs, Dictionary<string, string> textureMap) = await WithProjectAsync(manifestPath, store =>
            {
                ProjectSnapshot snapshot = store.GetSnapshot();
                AssetSnapshot source = RequireAssetSnapshot(snapshot, request.SourceModelAssetId, "model", "源模型");
                string sourceAbs = store.ResolveValidatedRelativeProjectFilePath(store.ValidateRelativeProjectFilePath(source.RelativePath));
                var paths = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (BlenderMaterialTextureInput texture in textureInputs)
                {
                    AssetSnapshot asset = RequireAssetSnapshot(snapshot, texture.AssetId, "image", $"{texture.Kind} 贴图");
                    paths[texture.Kind] = store.ResolveValidatedRelativeProjectFilePath(store.ValidateRelativeProjectFilePath(asset.RelativePath));
                }
                return (sourceAbs, paths);
            }, ct).ConfigureAwait(false);
            string configJson = JsonSerializer.Serialize(new
            {
                taskId = taskId.ToString("N"),
                modelPath = modelAbs,
                textures = textureMap,
                exportPath = stagedExport,
                blendPath = stagedBlend,
                previewPath = stagedPreview,
                exportFormat,
                materialName = "M_Apeiform_PBR",
            }, Json);
            await _blenderGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                (bool ok, JsonElement? report, string? errorCode, string? errorMessage) =
                    await RunIsolatedBlenderScriptAsync(status.ExecutablePath!, BlenderTemplateScripts.MaterialBindScript, configJson, null, ct).ConfigureAwait(false);
                bool scriptOk = ok && report is JsonElement r && r.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.True;
                if (!scriptOk)
                    throw new BackendException(errorCode ?? "blender_material_failed", errorMessage ?? "Blender 材质绑定失败。");
                int triangleCount = report!.Value.TryGetProperty("triangleCount", out JsonElement triEl) && triEl.TryGetInt32(out int tri) ? tri : 0;
                double length = report.Value.TryGetProperty("measuredLength", out JsonElement lEl) ? lEl.GetDouble() : 0;
                double width = report.Value.TryGetProperty("measuredWidth", out JsonElement wEl) ? wEl.GetDouble() : 0;
                double height = report.Value.TryGetProperty("measuredHeight", out JsonElement hEl) ? hEl.GetDouble() : 0;

                BlenderRunMaterialResult result = await WithProjectAsync(manifestPath, store =>
                {
                    var files = new List<(string, string)> { (stagedBlend, blendRel), (stagedExport, exportRel) };
                    if (previewRel is not null && stagedPreview is not null) files.Add((stagedPreview, previewRel));
                    PromoteAgentArtifacts(store, taskId, files);
                    AssetSnapshot exported = store.ImportAssetWithMode(store.ResolveValidatedRelativeProjectFilePath(exportRel), "model", "clone");
                    AssetSnapshot? preview = previewRel is null ? null : store.ImportAssetWithMode(store.ResolveValidatedRelativeProjectFilePath(previewRel), "image", "clone");
                    ProjectSnapshot snapshot = store.GetSnapshot();
                    AssetSnapshot[] textures = textureInputs
                        .Select(item => snapshot.Assets.First(asset => asset.AssetId == item.AssetId))
                        .ToArray();
                    var finalTask = new BlenderModelingTaskRecord(
                        taskId, request.CanvasId, null, null, null, itemCode, itemName, "material", parametersJson,
                        "succeeded", "blender_headless_material", blendRel, null, null, exportRel, exportFormat, previewRel,
                        exported.AssetId, preview?.AssetId, length, width, height, [0, 0, 0], triangleCount,
                        textureInputs.Select(item => item.Kind).ToArray(), true, true, null, null, cleanActor, startedAt, DateTimeOffset.UtcNow);
                    store.SaveBlenderModelingTask(finalTask);
                    store.AppendBlenderModelingAudit(taskId, null, itemCode, "bind_materials", cleanActor, "blender_headless_material",
                        exportRel, null, null, "succeeded", $"绑定 {textureInputs.Length} 张贴图并导出 {exportRel}", request.CanvasId);
                    return new BlenderRunMaterialResult(finalTask, exported, preview, textures,
                        $"已绑定 {textureInputs.Length} 张贴图并导出 {exportRel}。");
                }, ct).ConfigureAwait(false);
                onProjectEvent?.Invoke("canvas.saved", manifestPath, request.CanvasId);
                return result;
            }
            finally
            {
                _blenderGate.Release();
            }
        }
        catch (Exception error)
        {
            await PersistAgentBlenderFailureAsync(manifestPath, taskId, cleanActor, request.CanvasId, itemCode, itemName,
                "material", parametersJson, blendRel, exportRel, previewRel, exportFormat, "blender_headless_material",
                "bind_materials", error).ConfigureAwait(false);
            throw;
        }
        finally
        {
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public async Task<BlenderRunAcceptanceResult> RunAcceptanceExportAsync(
        BlenderRunAcceptanceRequest request,
        string actorSource,
        Action<string, string, Guid?>? onProjectEvent = null,
        CancellationToken ct = default)
    {
        if (request.SourceModelAssetId == Guid.Empty)
            throw new BackendException("blender_acceptance_source_required", "验收导出需要一个已入库的模型资产。");
        BlenderStatusInfo status = await DetectStatusAsync(ct).ConfigureAwait(false);
        if (!status.Installed || string.IsNullOrWhiteSpace(status.ExecutablePath))
            throw new BackendException("blender_not_installed", "未检测到本机 Blender 5.2。");

        string manifestPath = Path.GetFullPath(request.ManifestPath.Trim());
        await RecoverPendingJournalsAsync(manifestPath, ct).ConfigureAwait(false);
        string cleanActor = string.Equals(actorSource, "agent", StringComparison.OrdinalIgnoreCase) ? "agent" : "ui";
        Guid taskId = Guid.NewGuid();
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        string itemCode = request.AgentRunId is Guid runId && runId != Guid.Empty ? runId.ToString("N") : taskId.ToString("N");
        string itemName = string.IsNullOrWhiteSpace(request.ResultTitle) ? "验收导出模型" : request.ResultTitle.Trim();
        string baseRel = $"modeling/acceptance/{itemCode}/model";
        string blendRel = $"{baseRel}.blend";
        string glbRel = $"{baseRel}.glb";
        string fbxRel = $"{baseRel}.fbx";
        string? previewRel = request.RenderPreview ? $"modeling/acceptance/{itemCode}/preview.png" : null;
        string parametersJson = JsonSerializer.Serialize(new
        {
            sourceModelAssetId = request.SourceModelAssetId,
            agentRunId = request.AgentRunId,
            blendRelativePath = blendRel,
            glbRelativePath = glbRel,
            fbxRelativePath = fbxRel,
            previewRelativePath = previewRel,
        }, Json);
        string stagingDir = Path.Combine(_dataDirectory, "blender-temp", $"acceptance-{taskId:N}");
        string stagedBlend = Path.Combine(stagingDir, "model.blend");
        string stagedGlb = Path.Combine(stagingDir, "model.glb");
        string stagedFbx = Path.Combine(stagingDir, "model.fbx");
        string? stagedPreview = request.RenderPreview ? Path.Combine(stagingDir, "preview.png") : null;

        await WithProjectAsync(manifestPath, store =>
        {
            ProjectSnapshot snapshot = store.GetSnapshot();
            if (!snapshot.Canvases.Any(canvas => canvas.CanvasId == request.CanvasId))
                throw new BackendException("blender_canvas_missing", "验收导出目标画布不存在。");
            RequireAssetSnapshot(snapshot, request.SourceModelAssetId, "model", "验收导出源模型");
            blendRel = store.ValidateRelativeProjectFilePath(blendRel);
            glbRel = store.ValidateRelativeProjectFilePath(glbRel);
            fbxRel = store.ValidateRelativeProjectFilePath(fbxRel);
            previewRel = previewRel is null ? null : store.ValidateRelativeProjectFilePath(previewRel);
            bool exists = new[] { blendRel, glbRel, fbxRel, previewRel }
                .Where(path => path is not null)
                .Any(path => File.Exists(store.ResolveValidatedRelativeProjectFilePath(path!)));
            if (exists && !request.OverwriteExisting)
                throw new BackendException("blender_overwrite_confirmation_required", "验收导出目标已存在，覆盖需要显式确认并经过权限卡。");
            store.SaveBlenderModelingTask(new BlenderModelingTaskRecord(
                taskId, request.CanvasId, null, null, null, itemCode, itemName, "acceptance", parametersJson,
                "running", "blender_headless_acceptance", blendRel, null, null, glbRel, "glb", previewRel,
                null, null, null, null, null, null, null, [], false, false, null, null, cleanActor, startedAt, startedAt));
            return true;
        }, ct).ConfigureAwait(false);

        try
        {
            Directory.CreateDirectory(stagingDir);
            string modelAbs = await WithProjectAsync(manifestPath, store =>
            {
                ProjectSnapshot snapshot = store.GetSnapshot();
                AssetSnapshot source = RequireAssetSnapshot(snapshot, request.SourceModelAssetId, "model", "验收导出源模型");
                return store.ResolveValidatedRelativeProjectFilePath(store.ValidateRelativeProjectFilePath(source.RelativePath));
            }, ct).ConfigureAwait(false);
            string configJson = JsonSerializer.Serialize(new
            {
                taskId = taskId.ToString("N"),
                modelPath = modelAbs,
                glbPath = stagedGlb,
                fbxPath = stagedFbx,
                blendPath = stagedBlend,
                previewPath = stagedPreview,
            }, Json);
            await _blenderGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                (bool ok, JsonElement? report, string? errorCode, string? errorMessage) =
                    await RunIsolatedBlenderScriptAsync(status.ExecutablePath!, BlenderTemplateScripts.AcceptanceExportScript, configJson, null, ct).ConfigureAwait(false);
                bool scriptOk = ok && report is JsonElement r && r.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.True;
                if (!scriptOk)
                    throw new BackendException(errorCode ?? "blender_acceptance_failed", errorMessage ?? "Blender 验收导出失败。");
                JsonElement rep = report!.Value;
                string? reportedTaskId = rep.TryGetProperty("taskId", out JsonElement tidEl) && tidEl.ValueKind == JsonValueKind.String ? tidEl.GetString() : null;
                if (!string.Equals(reportedTaskId, taskId.ToString("N"), StringComparison.Ordinal))
                    throw new BackendException("blender_artifact_mismatch", "Blender 返回的验收任务标识不匹配。");
                _ = VerifyStagedArtifact(stagedBlend, rep, "blendSha256", ".blend");
                _ = VerifyStagedArtifact(stagedGlb, rep, "glbSha256", "GLB");
                _ = VerifyStagedArtifact(stagedFbx, rep, "fbxSha256", "FBX");
                if (request.RenderPreview)
                    _ = VerifyStagedArtifact(stagedPreview!, rep, "previewSha256", "预览 PNG");
                int triangleCount = rep.TryGetProperty("triangleCount", out JsonElement triEl) && triEl.TryGetInt32(out int tri) ? tri : 0;
                double length = rep.TryGetProperty("measuredLength", out JsonElement lEl) ? lEl.GetDouble() : 0;
                double width = rep.TryGetProperty("measuredWidth", out JsonElement wEl) ? wEl.GetDouble() : 0;
                double height = rep.TryGetProperty("measuredHeight", out JsonElement hEl) ? hEl.GetDouble() : 0;
                string[] materialNames = rep.TryGetProperty("materialNames", out JsonElement matsEl) && matsEl.ValueKind == JsonValueKind.Array
                    ? matsEl.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray()
                    : [];

                BlenderRunAcceptanceResult result = await WithProjectAsync(manifestPath, store =>
                {
                    var files = new List<(string, string)> { (stagedBlend, blendRel), (stagedGlb, glbRel), (stagedFbx, fbxRel) };
                    if (previewRel is not null && stagedPreview is not null) files.Add((stagedPreview, previewRel));
                    PromoteAgentArtifacts(store, taskId, files);
                    AssetSnapshot exported = store.ImportAssetWithMode(store.ResolveValidatedRelativeProjectFilePath(glbRel), "model", "clone");
                    AssetSnapshot? preview = previewRel is null ? null : store.ImportAssetWithMode(store.ResolveValidatedRelativeProjectFilePath(previewRel), "image", "clone");
                    string finalPreviewRel = preview is null ? string.Empty : previewRel!;
                    var finalTask = new BlenderModelingTaskRecord(
                        taskId, request.CanvasId, null, null, null, itemCode, itemName, "acceptance", parametersJson,
                        "succeeded", "blender_headless_acceptance", blendRel, null, null, glbRel, "glb", finalPreviewRel,
                        exported.AssetId, preview?.AssetId, length, width, height, [0, 0, 0], triangleCount, materialNames,
                        true, true, null, null, cleanActor, startedAt, DateTimeOffset.UtcNow);
                    store.SaveBlenderModelingTask(finalTask);
                    store.AppendBlenderModelingAudit(taskId, null, itemCode, "acceptance_export", cleanActor, "blender_headless_acceptance",
                        glbRel, null, null, "succeeded", $"验收导出 GLB/FBX/.blend：{glbRel}、{fbxRel}、{blendRel}", request.CanvasId);
                    return new BlenderRunAcceptanceResult(finalTask, exported, preview, blendRel, glbRel, fbxRel,
                        finalPreviewRel, $"已完成验收导出：GLB {glbRel}、FBX {fbxRel}、Blender 工程 {blendRel}。");
                }, ct).ConfigureAwait(false);
                onProjectEvent?.Invoke("canvas.saved", manifestPath, request.CanvasId);
                return result;
            }
            finally
            {
                _blenderGate.Release();
            }
        }
        catch (Exception error)
        {
            await PersistAgentBlenderFailureAsync(manifestPath, taskId, cleanActor, request.CanvasId, itemCode, itemName,
                "acceptance", parametersJson, blendRel, glbRel, previewRel, "glb", "blender_headless_acceptance",
                "acceptance_export", error).ConfigureAwait(false);
            throw;
        }
        finally
        {
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task<FrozenInput[]> BuildMaterialGenerationInputsAsync(string manifestPath, BlenderRunMaterialRequest request)
    {
        return await WithProjectAsync(manifestPath, store =>
        {
            ProjectSnapshot snapshot = store.GetSnapshot();
            var inputs = new List<FrozenInput>();
            if (request.ReferenceAssetIds is { Length: > 0 })
            {
                foreach (Guid assetId in request.ReferenceAssetIds.Distinct())
                {
                    AssetSnapshot asset = RequireAssetSnapshot(snapshot, assetId, null, "材质参考图");
                    inputs.Add(new FrozenInput(Guid.NewGuid(), "asset", AssetId: assetId, AssetHash: asset.Sha256,
                        AssetKind: asset.Kind, Slot: "material-reference"));
                }
            }
            return inputs.ToArray();
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task PersistAgentBlenderFailureAsync(
        string manifestPath,
        Guid taskId,
        string actor,
        Guid canvasId,
        string itemCode,
        string itemName,
        string taskType,
        string parametersJson,
        string blendRel,
        string exportRel,
        string? previewRel,
        string exportFormat,
        string backend,
        string action,
        Exception error)
    {
        try
        {
            await WithProjectAsync(manifestPath, store =>
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                store.SaveBlenderModelingTask(new BlenderModelingTaskRecord(
                    taskId, canvasId, null, null, null, itemCode, itemName, taskType, parametersJson,
                    "failed", backend, string.IsNullOrWhiteSpace(blendRel) ? "(none)" : blendRel, null, null,
                    exportRel, exportFormat, previewRel, null, null, null, null, null, null, null, [],
                    false, false, error is BackendException be ? be.Code : "blender_agent_tool_failed",
                    error.Message, actor, now, now));
                store.AppendBlenderModelingAudit(taskId, null, itemCode, action, actor, backend,
                    exportRel, null, null, "failed", error.Message, canvasId);
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public async Task<BlenderExecutePythonResult> ExecutePythonAsync(
        BlenderExecutePythonRequest request,
        string actorSource,
        Guid? canvasId = null,
        BlenderPythonApprovalSnapshot? approval = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Code))
            throw new BackendException("blender_empty_code", "Python 代码不能为空。");
        if (request.Code.Length > 32000)
            throw new BackendException("blender_code_too_large", "单次执行的 Python 脚本不能超过 32000 字符。");

        string cleanActor = string.Equals(actorSource, "agent", StringComparison.OrdinalIgnoreCase) ? "agent" : "ui";
        BlenderStatusInfo status = await DetectStatusAsync(ct).ConfigureAwait(false);
        string manifestPath = Path.GetFullPath(request.ManifestPath.Trim());

        string? cleanRel = null;
        string? absBlend = null;
        string? backupRel = null;
        string? backupSha = null;

        await WithProjectAsync(manifestPath, store =>
        {
            if (!string.IsNullOrWhiteSpace(request.BlendRelativePath))
            {
                cleanRel = store.ValidateRelativeProjectFilePath(request.BlendRelativePath);
                if (!cleanRel.EndsWith(".blend", StringComparison.OrdinalIgnoreCase))
                    throw new BackendException("blender_invalid_path", "目标文件必须以 .blend 结尾。");
                absBlend = store.ResolveValidatedRelativeProjectFilePath(cleanRel);
            }

            // B1: Re-verify pre-approval target .blend snapshot inside project lock BEFORE creating backup or running Python!
            if (approval is not null)
            {
                if (!string.Equals(approval.ExpectedBlendRelativePath, cleanRel, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ProjectException(
                        "mcp_approval_stale",
                        $"审批与执行期间目标 .blend 路径已变化（{approval.ExpectedBlendRelativePath ?? "(none)"} → {cleanRel ?? "(none)"}），请重新审批。");
                }
                if (!string.IsNullOrWhiteSpace(cleanRel) && absBlend is not null)
                {
                    BlenderFileFingerprint liveFp = BlenderFileFingerprint.Capture(absBlend);
                    if (!Equals(liveFp, approval.BlendFingerprint))
                    {
                        throw new ProjectException(
                            "mcp_approval_stale",
                            $"审批与执行期间目标 .blend 文件（{cleanRel}）已发生变更（存在性/大小/SHA-256 漂移），已中止执行，请重新发起 L3 权限卡审批。");
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(cleanRel))
                (backupRel, backupSha) = BackupFileCreateNew(store, cleanRel);
            return true;
        }, ct).ConfigureAwait(false);

        if (request.UseLiveBridge)
        {
            if (!status.LiveBridgeReachable)
                throw new BackendException("blender_bridge_unreachable", $"本机 Blender Lab 官方 MCP 桥接（{status.BridgeHost}:{status.BridgePort}）未运行。");
            BlenderMcpBridgeClient.BridgeResponse br = await BlenderMcpBridgeClient.ExecuteCodeAsync(
                status.BridgeHost, status.BridgePort, request.Code, strictJson: false, ct: ct).ConfigureAwait(false);
            await WithProjectAsync(manifestPath, store =>
            {
                store.AppendBlenderModelingAudit(
                    null, null, null, "execute_python", cleanActor, "blender_lab_mcp_bridge",
                    cleanRel ?? "(live)", backupRel, backupSha, br.Ok ? "succeeded" : "failed",
                    br.Ok ? "经本机 Blender Lab MCP 桥接以桌面用户完整权限执行任意 Python（无 OS 沙箱隔离）" : br.ErrorMessage,
                    canvasId);
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
            return new BlenderExecutePythonResult(
                br.Ok, "blender_lab_mcp_bridge", cleanRel, backupRel, backupSha,
                br.Result?.GetRawText(), br.StdOut, br.ErrorMessage);
        }

        if (!status.Installed || string.IsNullOrWhiteSpace(status.ExecutablePath))
            throw new BackendException("blender_not_installed", "未检测到本机 Blender 5.2。");

        string cfgJson = JsonSerializer.Serialize(new
        {
            code = request.Code,
            savePath = request.SaveBlendAfter && !string.IsNullOrWhiteSpace(absBlend) ? absBlend : null,
        }, Json);

        await _blenderGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            (bool ok, JsonElement? res, string? errCode, string? errMsg) = await RunIsolatedBlenderScriptAsync(
                status.ExecutablePath!,
                BlenderTemplateScripts.ControlledPythonRunnerScript,
                cfgJson,
                blendFileToOpen: absBlend is not null && File.Exists(absBlend) ? absBlend : null,
                ct).ConfigureAwait(false);

            bool scriptOk = ok && res is JsonElement el && el.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.True;
            string? resJson = res is JsonElement rEl && rEl.TryGetProperty("result", out JsonElement vEl) ? vEl.GetRawText() : null;
            string? stdout = res is JsonElement rEl2 && rEl2.TryGetProperty("stdout", out JsonElement sEl) ? sEl.GetString() : null;
            string? err = scriptOk ? null : (res is JsonElement rEl3 && rEl3.TryGetProperty("error", out JsonElement eEl) ? eEl.GetString() : errMsg);

            await WithProjectAsync(manifestPath, store =>
            {
                store.AppendBlenderModelingAudit(
                    null, null, null, "execute_python", cleanActor, "blender_headless_unrestricted_python",
                    cleanRel ?? "(memory)", backupRel, backupSha, scriptOk ? "succeeded" : "failed",
                    scriptOk ? "在当前桌面用户权限下执行本机不受限 Blender Python（仅隔离用户 Blender 配置，无 OS 沙箱隔离）" : err,
                    canvasId);
                return true;
            }, CancellationToken.None).ConfigureAwait(false);

            return new BlenderExecutePythonResult(scriptOk, "blender_headless_unrestricted_python", cleanRel, backupRel, backupSha, resJson, stdout, err);
        }
        finally
        {
            _blenderGate.Release();
        }
    }

    public async Task<BlenderTaskListResult> ListTasksAsync(BlenderTaskListRequest request, CancellationToken ct = default)
    {
        string manifestPath = Path.GetFullPath(request.ManifestPath.Trim());
        await RecoverPendingJournalsAsync(manifestPath, ct).ConfigureAwait(false);
        return await WithProjectAsync(
            manifestPath,
            store =>
            {
                if (request.StageNodeId is Guid sid && sid != Guid.Empty)
                    ValidateStageNodeOwnership(store, request.CanvasId, sid, request.ManifestId);
                return store.ListBlenderModelingTasks(request.CanvasId, request.ManifestId, request.StageNodeId, request.Limit);
            },
            ct).ConfigureAwait(false);
    }

    private static ManifestItem ResolveManifestItem(ManifestDocument doc, Guid? itemId, string? itemCode)
    {
        if (itemId is Guid id && id != Guid.Empty)
        {
            return doc.Items.FirstOrDefault(i => i.ItemId == id)
                ?? throw new ProjectException("manifest_item_missing", $"资产清单中未找到条目 {id:D}。");
        }
        if (!string.IsNullOrWhiteSpace(itemCode))
        {
            string code = itemCode.Trim().ToUpperInvariant();
            return doc.Items.FirstOrDefault(i => string.Equals(i.Code, code, StringComparison.OrdinalIgnoreCase))
                ?? throw new ProjectException("manifest_item_missing", $"资产清单中未找到编号为 {code} 的条目。");
        }
        throw new BackendException("blender_item_required", "必须指定 Manifest 条目 ID（itemId）或编号（itemCode）。");
    }

    private static BlenderInspectSceneResult ParseInspectResult(string source, string? blendRel, JsonElement el)
    {
        string sceneName = el.TryGetProperty("sceneName", out JsonElement sn) && sn.ValueKind == JsonValueKind.String ? sn.GetString()! : "Scene";
        string engine = el.TryGetProperty("renderEngine", out JsonElement re) && re.ValueKind == JsonValueKind.String ? re.GetString()! : "UNKNOWN";
        int objCount = el.TryGetProperty("objectCount", out JsonElement oc) && oc.TryGetInt32(out int oi) ? oi : 0;
        int meshCount = el.TryGetProperty("meshCount", out JsonElement mc) && mc.TryGetInt32(out int mi) ? mi : 0;
        var list = new List<BlenderSceneObjectInfo>();
        if (el.TryGetProperty("objects", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement o in arr.EnumerateArray())
            {
                string name = o.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
                string type = o.TryGetProperty("type", out JsonElement t) ? t.GetString() ?? "" : "";
                double[] dims = o.TryGetProperty("dimensionsMeters", out JsonElement d) && d.ValueKind == JsonValueKind.Array
                    ? d.EnumerateArray().Select(x => x.GetDouble()).ToArray()
                    : [0, 0, 0];
                double[] loc = o.TryGetProperty("locationMeters", out JsonElement l) && l.ValueKind == JsonValueKind.Array
                    ? l.EnumerateArray().Select(x => x.GetDouble()).ToArray()
                    : [0, 0, 0];
                int tris = o.TryGetProperty("triangleCount", out JsonElement tr) && tr.TryGetInt32(out int triVal) ? triVal : 0;
                string[] mats = o.TryGetProperty("materialSlots", out JsonElement ms) && ms.ValueKind == JsonValueKind.Array
                    ? ms.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
                    : [];
                list.Add(new BlenderSceneObjectInfo(name, type, dims, loc, tris, mats));
            }
        }
        return new BlenderInspectSceneResult(source, blendRel, sceneName, engine, objCount, meshCount, [.. list]);
    }

    private async Task<(bool Ok, JsonElement? Result, string? ErrorCode, string? ErrorMessage)> RunIsolatedBlenderScriptAsync(
        string blenderExe,
        string pythonSource,
        string configJson,
        string? blendFileToOpen,
        CancellationToken ct)
    {
        string tempWork = Path.Combine(_dataDirectory, "blender-temp", $"run-{Guid.NewGuid():N}");
        string isolatedUserDir = Path.Combine(tempWork, "user_resources");
        string scriptPath = Path.Combine(tempWork, "task_script.py");
        string cfgPath = Path.Combine(tempWork, "task_config.json");
        Directory.CreateDirectory(isolatedUserDir);
        Directory.CreateDirectory(Path.Combine(isolatedUserDir, "config"));
        Directory.CreateDirectory(Path.Combine(isolatedUserDir, "extensions"));
        Directory.CreateDirectory(Path.Combine(isolatedUserDir, "scripts"));

        try
        {
            await File.WriteAllTextAsync(scriptPath, pythonSource, new UTF8Encoding(false), ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(cfgPath, configJson, new UTF8Encoding(false), ct).ConfigureAwait(false);

            var psi = new ProcessStartInfo
            {
                FileName = blenderExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            // Strictly isolate user Blender config/plugins so Apeiform NEVER touches user's Blender setup.
            psi.Environment["BLENDER_USER_RESOURCES"] = isolatedUserDir;
            psi.Environment["BLENDER_USER_CONFIG"] = Path.Combine(isolatedUserDir, "config");
            psi.Environment["BLENDER_USER_EXTENSIONS"] = Path.Combine(isolatedUserDir, "extensions");
            psi.Environment["BLENDER_USER_SCRIPTS"] = Path.Combine(isolatedUserDir, "scripts");

            psi.ArgumentList.Add("--background");
            psi.ArgumentList.Add("--factory-startup");
            if (!string.IsNullOrWhiteSpace(blendFileToOpen))
                psi.ArgumentList.Add(blendFileToOpen);
            psi.ArgumentList.Add("--python-exit-code");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("--python");
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(cfgPath);

            using var proc = new Process { StartInfo = psi };
            if (!proc.Start())
                return (false, null, "blender_launch_failed", "无法启动 Blender 5.2 后台进程。");

            // I2: Hold JobObject handle explicitly for the entire lifetime of the process so cancel/timeout/exception
            // kills and reaps the entire process tree deterministically with zero orphans.
            using SafeFileHandle job = ManagedProcessLifetime.Own(proc);

            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(BlenderRunTimeout);
            try
            {
                await proc.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TerminateProcessTree(proc, job);
                if (ct.IsCancellationRequested)
                    throw;
                return (false, null, "blender_timeout", "Blender 后台进程超时（3 分钟），已强制终止整棵进程树。");
            }
            catch
            {
                TerminateProcessTree(proc, job);
                throw;
            }

            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);

            foreach (string line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                int markerIdx = line.IndexOf(BlenderTemplateScripts.ResultMarker, StringComparison.Ordinal);
                if (markerIdx >= 0)
                {
                    string jsonPart = line[(markerIdx + BlenderTemplateScripts.ResultMarker.Length)..].Trim();
                    using JsonDocument doc = JsonDocument.Parse(jsonPart);
                    return (true, doc.RootElement.Clone(), null, null);
                }
            }

            string errSummary = AgentProcessLauncher.RedactSecrets(
                !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout);
            if (errSummary.Length > 800) errSummary = errSummary[^800..];
            return (false, null, "blender_execution_failed", $"Blender 进程退出码 {proc.ExitCode}：{errSummary}");
        }
        finally
        {
            try { if (Directory.Exists(tempWork)) Directory.Delete(tempWork, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void TerminateProcessTree(Process proc, SafeFileHandle job)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch (Exception) { }
        try { job.Dispose(); } catch (Exception) { }
        try { proc.WaitForExit(3000); } catch (Exception) { }
    }

    public static string? ResolveBlenderExecutable(string? customPath)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
            return Path.GetFullPath(customPath);

        string? envPath = Environment.GetEnvironmentVariable("BLENDER_PATH");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            return Path.GetFullPath(envPath);

        string? inPath = FindInPath("blender");
        if (!string.IsNullOrWhiteSpace(inPath))
            return inPath;

        string[] knownCandidates =
        [
            @"C:\Program Files\Blender Foundation\Blender 5.2\blender.exe",
            @"C:\Program Files\Blender Foundation\Blender 5.1\blender.exe",
        ];
        foreach (string candidate in knownCandidates)
        {
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }
        return null;
    }

    public static string? FindBlenderMcpServerExecutable()
    {
        string? inPath = FindInPath("blender-mcp");
        if (!string.IsNullOrWhiteSpace(inPath))
            return inPath;
        string userLocal = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local", "bin", OperatingSystem.IsWindows() ? "blender-mcp.exe" : "blender-mcp");
        return File.Exists(userLocal) ? Path.GetFullPath(userLocal) : null;
    }

    private static bool DetectOfficialAddonReadOnly()
    {
        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(appData)) return false;
            string root = Path.Combine(appData, "Blender Foundation", "Blender");
            if (!Directory.Exists(root)) return false;
            foreach (string verDir in Directory.EnumerateDirectories(root))
            {
                string extRoot = Path.Combine(verDir, "extensions");
                if (!Directory.Exists(extRoot)) continue;
                foreach (string repoDir in Directory.EnumerateDirectories(extRoot))
                {
                    string manifest = Path.Combine(repoDir, "mcp", "blender_manifest.toml");
                    if (File.Exists(manifest))
                    {
                        string content = File.ReadAllText(manifest);
                        if (content.Contains("Blender Lab", StringComparison.OrdinalIgnoreCase) ||
                            content.Contains("blender.org/lab/mcp-server", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
        }
        return false;
    }

    private static string? FindInPath(string commandName)
    {
        string? rawPath = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(rawPath))
            return null;
        string[] exts = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat"] : [string.Empty];
        foreach (string dir in rawPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string cleanDir = dir.Trim('"');
            if (!Directory.Exists(cleanDir)) continue;
            foreach (string ext in exts)
            {
                string candidate = Path.Combine(cleanDir, commandName + ext);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
        }
        return null;
    }

    [GeneratedRegex(@"Blender\s+(\d+)\.(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionRegex();
}
