using System.Text.RegularExpressions;
using Apeiform.Contracts;

namespace Apeiform.Backend.Agents;

public static partial class AgentCliDetector
{
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(4);

    public static async Task<AgentProviderInfo[]> DetectAllAsync(CancellationToken ct = default)
    {
        Task<AgentProviderInfo> openCode = DetectOpenCodeAsync(ct);
        Task<AgentProviderInfo> codex = DetectCodexAsync(ct);
        Task<AgentProviderInfo> claude = DetectClaudeAsync(ct);
        return await Task.WhenAll(openCode, codex, claude).ConfigureAwait(false);
    }

    public static async Task<AgentProviderInfo> DetectOpenCodeAsync(CancellationToken ct = default)
    {
        var capabilities = new AgentCapabilities(
            SupportsAcp: true,
            SupportsResume: true,
            SupportsCancel: true,
            SupportsMcpInjection: true,
            SupportsImageInput: true,
            SupportsThinkingStream: true);

        string? exe = await ResolveExecutableAsync("opencode", GetOpenCodeCandidates(), null, ct).ConfigureAwait(false);
        if (exe is null)
        {
            return new AgentProviderInfo(
                Id: "opencode",
                Name: "OpenCode",
                Kind: AgentProviderKind.OpenCodeAcp,
                Installed: false,
                Implemented: true,
                ExecutablePath: null,
                Version: null,
                AuthState: AgentAuthState.Unknown,
                LoginCommandHint: "opencode auth login",
                InstallCommandHint: "npm i -g opencode-ai",
                Capabilities: capabilities,
                Warnings: ["未在本机检测到 opencode CLI。"]);
        }

        var warnings = new List<string>();
        (string? version, bool versionTimedOut) = await ProbeVersionAsync(exe, ["--version"], ct).ConfigureAwait(false);
        if (versionTimedOut)
            warnings.Add("获取 opencode 版本超时（≤4s）。");

        // Zero-quota rule: do not read auth.json and do not send model requests.
        warnings.Add("登录态无法通过零额度命令直接确认，发起会话前请确保已运行 opencode auth login。");

        return new AgentProviderInfo(
            Id: "opencode",
            Name: "OpenCode",
            Kind: AgentProviderKind.OpenCodeAcp,
            Installed: true,
            Implemented: true,
            ExecutablePath: exe,
            Version: version,
            AuthState: AgentAuthState.Unknown,
            LoginCommandHint: "opencode auth login",
            InstallCommandHint: "npm i -g opencode-ai",
            Capabilities: capabilities,
            Warnings: [.. warnings]);
    }

    public static async Task<AgentProviderInfo> DetectCodexAsync(CancellationToken ct = default)
    {
        var capabilities = new AgentCapabilities(
            SupportsAcp: false,
            SupportsResume: true,
            SupportsCancel: true,
            SupportsMcpInjection: false,
            SupportsImageInput: true,
            SupportsThinkingStream: true);

        string? exe = await ResolveExecutableAsync("codex", GetCodexCandidates(), EnumerateCodexWindowsAppsCandidates, ct).ConfigureAwait(false);
        if (exe is null)
        {
            return new AgentProviderInfo(
                Id: "codex",
                Name: "ChatGPT / Codex",
                Kind: AgentProviderKind.CodexAppServer,
                Installed: false,
                Implemented: false,
                ExecutablePath: null,
                Version: null,
                AuthState: AgentAuthState.Unknown,
                LoginCommandHint: "codex login",
                InstallCommandHint: "npm i -g @openai/codex",
                Capabilities: capabilities,
                PermissionModes: null,
                Warnings: ["未在本机检测到 codex CLI。"]);
        }

        var warnings = new List<string>();
        Task<(string? Version, bool TimedOut)> versionTask = ProbeVersionAsync(exe, ["--version"], ct);
        Task<(AgentAuthState State, bool TimedOut)> authTask = ProbeCodexAuthStateAsync(exe, ct);
        await Task.WhenAll(versionTask, authTask).ConfigureAwait(false);

        (string? version, bool versionTimedOut) = versionTask.Result;
        (AgentAuthState authState, bool authTimedOut) = authTask.Result;
        if (versionTimedOut)
            warnings.Add("获取 codex 版本超时（≤4s）。");
        if (authTimedOut)
            warnings.Add("查询 codex 登录态超时（≤4s），已回退为 Unknown。");

        return new AgentProviderInfo(
            Id: "codex",
            Name: "ChatGPT / Codex",
            Kind: AgentProviderKind.CodexAppServer,
            Installed: true,
            Implemented: false,
            ExecutablePath: exe,
            Version: version,
            AuthState: authState,
            LoginCommandHint: "codex login",
            InstallCommandHint: "npm i -g @openai/codex",
            Capabilities: capabilities,
            PermissionModes: null,
            Warnings: [.. warnings]);
    }

    public static async Task<AgentProviderInfo> DetectClaudeAsync(CancellationToken ct = default)
    {
        // Verified in Design_Docs/20_ACP_SPIKE.md §2.4: claude 2.1.x has no ACP subcommand; headless
        // `-p --output-format stream-json --input-format stream-json` is the only machine interface.
        var capabilities = new AgentCapabilities(
            SupportsAcp: false,
            SupportsResume: false,
            SupportsCancel: false,
            SupportsMcpInjection: false,
            SupportsImageInput: false,
            SupportsThinkingStream: false);

        string? exe = await ResolveExecutableAsync("claude", GetClaudeCandidates(), EnumerateClaudeWinGetCandidates, ct).ConfigureAwait(false);
        if (exe is null)
        {
            return new AgentProviderInfo(
                Id: "claude",
                Name: "Claude Code",
                Kind: AgentProviderKind.ClaudeCodeCli,
                Installed: false,
                Implemented: false,
                ExecutablePath: null,
                Version: null,
                AuthState: AgentAuthState.Unknown,
                LoginCommandHint: "claude login",
                InstallCommandHint: "winget install Anthropic.ClaudeCode",
                Capabilities: capabilities,
                PermissionModes: null,
                Warnings: ["未在本机检测到 claude CLI。"]);
        }

        bool hasStreamJson = await ProbeClaudeStreamJsonSupportAsync(exe, ct).ConfigureAwait(false);
        var warnings = new List<string>
        {
            hasStreamJson
                ? "Claude Code 已安装且 CLI 支持 stream-json 无头模式，但渠道尚未接入（本机未订阅）。"
                : "Claude Code 已安装，但 CLI 未提供 stream-json 无头模式，渠道不可接入。",
        };
        (string? version, bool versionTimedOut) = await ProbeVersionAsync(exe, ["--version"], ct).ConfigureAwait(false);
        if (versionTimedOut)
            warnings.Add("获取 claude 版本超时（≤4s）。");

        // Do not run interactive auth commands or read credential files.
        return new AgentProviderInfo(
            Id: "claude",
            Name: "Claude Code",
            Kind: AgentProviderKind.ClaudeCodeCli,
            Installed: true,
            Implemented: false,
            ExecutablePath: exe,
            Version: version,
            AuthState: AgentAuthState.Unknown,
            LoginCommandHint: "claude login",
            InstallCommandHint: "winget install Anthropic.ClaudeCode",
            Capabilities: capabilities,
            PermissionModes: null,
            Warnings: [.. warnings]);
    }

    /// <summary>Zero-quota: `claude --help` is parsed for the stream-json flags observed in the spike (no auth, no model call).</summary>
    private static async Task<bool> ProbeClaudeStreamJsonSupportAsync(string exe, CancellationToken ct)
    {
        CliRunResult run = await AgentProcessLauncher.RunCommandAsync(exe, ["--help"], ProbeTimeout, ct).ConfigureAwait(false);
        if (run.TimedOut || run.ExitCode != 0)
            return false;
        string combined = $"{run.StdOut}\n{run.StdErr}";
        return combined.Contains("--output-format", StringComparison.Ordinal) &&
               combined.Contains("stream-json", StringComparison.Ordinal) &&
               combined.Contains("--input-format", StringComparison.Ordinal);
    }

    private static async Task<(string? Version, bool TimedOut)> ProbeVersionAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        CliRunResult run = await AgentProcessLauncher.RunCommandAsync(exe, args, ProbeTimeout, ct).ConfigureAwait(false);
        if (run.TimedOut)
            return (null, true);
        string combined = string.IsNullOrWhiteSpace(run.StdOut) ? run.StdErr : run.StdOut;
        string? line = FirstNonEmptyLine(StripAnsi(combined));
        return (line, false);
    }

    private static async Task<(AgentAuthState State, bool TimedOut)> ProbeCodexAuthStateAsync(string exe, CancellationToken ct)
    {
        // Verified zero-quota command: `codex login status` reports status on stdout/stderr without consuming quota.
        CliRunResult run = await AgentProcessLauncher.RunCommandAsync(exe, ["login", "status"], ProbeTimeout, ct).ConfigureAwait(false);
        if (run.TimedOut)
            return (AgentAuthState.Unknown, true);

        string combined = StripAnsi($"{run.StdOut}\n{run.StdErr}").Trim();
        if (combined.Length == 0)
            return (AgentAuthState.Unknown, false);

        if (combined.Contains("not logged in", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("logged out", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("unauthenticated", StringComparison.OrdinalIgnoreCase))
        {
            return (AgentAuthState.LoggedOut, false);
        }

        if (run.ExitCode == 0 && combined.Contains("logged in", StringComparison.OrdinalIgnoreCase))
            return (AgentAuthState.LoggedIn, false);

        return (AgentAuthState.Unknown, false);
    }

    private static async Task<string?> ResolveExecutableAsync(
        string commandName,
        IEnumerable<string> knownCandidates,
        Func<IEnumerable<string>>? dynamicCandidates,
        CancellationToken ct)
    {
        if (FindOnPath(commandName) is { } fromPath)
            return fromPath;

        foreach (string candidate in knownCandidates)
        {
            if (IsExistingFile(candidate))
                return Path.GetFullPath(candidate);
        }

        if (dynamicCandidates is not null)
        {
            foreach (string candidate in dynamicCandidates())
            {
                if (IsExistingFile(candidate))
                    return Path.GetFullPath(candidate);
            }
        }

        if (OperatingSystem.IsWindows())
        {
            string whereExe = Path.Combine(Environment.SystemDirectory, "where.exe");
            if (File.Exists(whereExe))
            {
                CliRunResult whereResult = await AgentProcessLauncher.RunCommandAsync(
                    whereExe, [commandName], TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                if (!whereResult.TimedOut && whereResult.ExitCode == 0)
                {
                    string[] matches = whereResult.StdOut
                        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Where(IsExistingFile)
                        .ToArray();
                    string? preferred = PickPreferredExecutable(matches);
                    if (preferred is not null)
                        return Path.GetFullPath(preferred);
                }
            }
        }

        return null;
    }

    private static string? FindOnPath(string commandName)
    {
        string? rawPath = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(rawPath))
            return null;

        string[] extensions = OperatingSystem.IsWindows()
            ? [".exe", ".cmd", ".bat", ".com"]
            : [string.Empty];

        foreach (string rawDir in rawPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string dir = rawDir.Trim('"');
            if (string.IsNullOrWhiteSpace(dir))
                continue;
            try
            {
                if (!Directory.Exists(dir))
                    continue;
                foreach (string ext in extensions)
                {
                    string candidate = Path.Combine(dir, commandName + ext);
                    if (IsExistingFile(candidate))
                        return Path.GetFullPath(candidate);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException)
            {
            }
        }
        return null;
    }

    private static string? PickPreferredExecutable(string[] matches)
    {
        if (matches.Length == 0)
            return null;
        if (!OperatingSystem.IsWindows())
            return matches[0];

        string[] priority = [".exe", ".cmd", ".bat", ".com"];
        foreach (string ext in priority)
        {
            string? hit = matches.FirstOrDefault(m => m.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
            if (hit is not null)
                return hit;
        }
        return null;
    }

    private static IEnumerable<string> GetOpenCodeCandidates()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return
        [
            Path.Combine(appData, "npm", "opencode.cmd"),
            Path.Combine(appData, "npm", "opencode.exe"),
            Path.Combine(localAppData, "pnpm", "opencode.cmd"),
            Path.Combine(localAppData, "pnpm", "opencode.exe"),
            Path.Combine(userProfile, ".opencode", "bin", "opencode.exe"),
            Path.Combine(localAppData, "Programs", "opencode", "opencode.exe"),
            Path.Combine(userProfile, "scoop", "shims", "opencode.exe"),
            Path.Combine(userProfile, "scoop", "shims", "opencode.cmd"),
        ];
    }

    private static IEnumerable<string> GetCodexCandidates()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return
        [
            Path.Combine(localAppData, "Programs", "OpenAI", "Codex", "bin", "codex.exe"),
            Path.Combine(localAppData, "Microsoft", "WindowsApps", "codex.exe"),
            Path.Combine(appData, "npm", "codex.cmd"),
            Path.Combine(appData, "npm", "codex.exe"),
            Path.Combine(localAppData, "pnpm", "codex.cmd"),
            Path.Combine(userProfile, ".cargo", "bin", "codex.exe"),
            Path.Combine(userProfile, "scoop", "shims", "codex.exe"),
        ];
    }

    private static IEnumerable<string> EnumerateCodexWindowsAppsCandidates()
    {
        if (!OperatingSystem.IsWindows())
            return [];

        var results = new List<string>();
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string windowsApps = Path.Combine(programFiles, "WindowsApps");
        try
        {
            if (!Directory.Exists(windowsApps))
                return results;
            foreach (string packageDir in Directory.EnumerateDirectories(windowsApps, "OpenAI.Codex_*")
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
            {
                results.Add(Path.Combine(packageDir, "app", "resources", "codex.exe"));
                results.Add(Path.Combine(packageDir, "codex.exe"));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
        {
            // %ProgramFiles%\WindowsApps is ACL-restricted on many Windows setups; fall back safely without crashing.
        }
        return results;
    }

    private static IEnumerable<string> GetClaudeCandidates()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return
        [
            Path.Combine(localAppData, "Microsoft", "WinGet", "Links", "claude.exe"),
            Path.Combine(userProfile, ".claude", "local", "claude.exe"),
            Path.Combine(localAppData, "Programs", "claude-code", "claude.exe"),
            Path.Combine(appData, "npm", "claude.cmd"),
            Path.Combine(appData, "npm", "claude.exe"),
            Path.Combine(localAppData, "pnpm", "claude.cmd"),
            Path.Combine(userProfile, "scoop", "shims", "claude.exe"),
        ];
    }

    private static IEnumerable<string> EnumerateClaudeWinGetCandidates()
    {
        if (!OperatingSystem.IsWindows())
            return [];

        var results = new List<string>();
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string wingetPackages = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
        try
        {
            if (!Directory.Exists(wingetPackages))
                return results;
            foreach (string pkgDir in Directory.EnumerateDirectories(wingetPackages, "Anthropic.ClaudeCode_*")
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
            {
                results.Add(Path.Combine(pkgDir, "claude.exe"));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
        {
        }
        return results;
    }

    private static bool IsExistingFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            return File.Exists(path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? FirstNonEmptyLine(string text)
    {
        foreach (string line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.Length > 0)
                return line.Length > 120 ? line[..120] : line;
        }
        return null;
    }

    private static string StripAnsi(string text) => AnsiEscapePattern().Replace(text, string.Empty);

    internal static Task<string?> ResolveT3CliAsync(CancellationToken ct) =>
        ResolveExecutableAsync("t3", GetT3CliCandidates(), null, ct);

    internal static string? ResolveT3DesktopExecutable(string? t3CliPath = null)
    {
        if (!string.IsNullOrWhiteSpace(t3CliPath) && IsExistingFile(t3CliPath))
        {
            try
            {
                string content = File.ReadAllText(t3CliPath);
                Match m = T3DesktopExeInCmdPattern().Match(content);
                if (m.Success)
                {
                    string candidate = m.Groups[1].Value.Trim();
                    if (IsExistingFile(candidate))
                        return Path.GetFullPath(candidate);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates =
        [
            Path.Combine(localAppData, "Programs", "t3code", "T3 Code (Beta).exe"),
            Path.Combine(localAppData, "Programs", "t3code", "T3 Code.exe"),
            Path.Combine(localAppData, "Programs", "T3 Code", "T3 Code.exe"),
        ];
        foreach (string c in candidates)
        {
            if (IsExistingFile(c))
                return Path.GetFullPath(c);
        }
        return null;
    }

    internal static Task<string?> ResolveDshCliAsync(CancellationToken ct) =>
        ResolveExecutableAsync("dsh", GetDshCliCandidates(), null, ct);

    internal static async Task<(string? Version, bool TimedOut)> ProbeVersionPublicAsync(string exe, IReadOnlyList<string> args, CancellationToken ct) =>
        await ProbeVersionAsync(exe, args, ct).ConfigureAwait(false);

    private static IEnumerable<string> GetT3CliCandidates()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return
        [
            Path.Combine(userProfile, ".t3", "bin", "t3.cmd"),
            Path.Combine(userProfile, ".t3", "bin", "t3.exe"),
            Path.Combine(localAppData, "Programs", "t3code", "resources", "bin", "t3.cmd"),
        ];
    }

    private static IEnumerable<string> GetDshCliCandidates()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var list = new List<string>
        {
            @"D:\Software\05_AI\DSH\resources\runtime\cli\bin\dsh.cmd",
            Path.Combine(localAppData, "Programs", "DSH", "resources", "runtime", "cli", "bin", "dsh.cmd"),
            Path.Combine(localAppData, "Programs", "DeepSeek Harness", "resources", "runtime", "cli", "bin", "dsh.cmd"),
            Path.Combine(programFiles, "DeepSeek Harness", "resources", "runtime", "cli", "bin", "dsh.cmd"),
            Path.Combine(userProfile, ".dsh", "bin", "dsh.cmd"),
        };
        if (Environment.GetEnvironmentVariable("DSH_CLI_PATH") is { Length: > 0 } envPath)
            list.Insert(0, envPath.Trim());
        return list;
    }

    [GeneratedRegex(@"""([^""\r\n]+T3 Code[^""\r\n]*\.exe)""", RegexOptions.IgnoreCase)]
    private static partial Regex T3DesktopExeInCmdPattern();

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex AnsiEscapePattern();
}
