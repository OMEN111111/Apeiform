using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Apeiform.Backend.Agents;

internal sealed record CliRunResult(int ExitCode, string StdOut, string StdErr, bool TimedOut, string? LaunchError = null);

internal static partial class AgentProcessLauncher
{
    private const int MaxCapturedChars = 64 * 1024;

    internal static ProcessStartInfo CreateStartInfo(string executablePath, IReadOnlyList<string> arguments, string? workingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        bool isBatchShim = OperatingSystem.IsWindows() &&
            (executablePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
             executablePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));

        ProcessStartInfo start;
        if (isBatchShim)
        {
            if (TryUnwrapBatchShim(executablePath) is { } unwrapped)
            {
                start = new ProcessStartInfo(unwrapped.Executable);
                foreach (string prefixArg in unwrapped.PrefixArguments)
                    start.ArgumentList.Add(prefixArg);
                foreach (string arg in arguments)
                    start.ArgumentList.Add(arg);
            }
            else
            {
                string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                if (!File.Exists(cmdExe)) cmdExe = "cmd.exe";
                var commandLine = new StringBuilder();
                commandLine.Append(EscapeCmdArgument(executablePath));
                foreach (string arg in arguments)
                {
                    commandLine.Append(' ');
                    commandLine.Append(EscapeCmdArgument(arg));
                }
                start = new ProcessStartInfo(cmdExe)
                {
                    Arguments = $"/d /s /c \"{commandLine}\"",
                };
            }
        }
        else
        {
            start = new ProcessStartInfo(executablePath);
            foreach (string arg in arguments)
                start.ArgumentList.Add(arg);
        }

        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        start.StandardOutputEncoding = Encoding.UTF8;
        start.StandardErrorEncoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(workingDirectory))
            start.WorkingDirectory = workingDirectory;
        return start;
    }

    internal static SafeFileHandle? TryOwnProcess(Process process)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            return ManagedProcessLifetime.Own(process);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ObjectDisposedException)
        {
            return null;
        }
    }

    internal static void Terminate(Process? process, SafeFileHandle? job)
    {
        try
        {
            job?.Dispose();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or Win32Exception)
        {
        }

        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or ObjectDisposedException)
        {
        }
        finally
        {
            try { process.Dispose(); }
            catch (ObjectDisposedException) { }
        }
    }

    internal static async Task<CliRunResult> RunCommandAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct,
        string? workingDirectory = null,
        string? stdinText = null)
    {
        ProcessStartInfo start;
        try
        {
            start = CreateStartInfo(executablePath, arguments, workingDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return new CliRunResult(-1, string.Empty, string.Empty, false, ex.Message);
        }

        Process? process = null;
        SafeFileHandle? job = null;
        try
        {
            process = Process.Start(start);
            if (process is null)
                return new CliRunResult(-1, string.Empty, string.Empty, false, "Process failed to start.");

            job = TryOwnProcess(process);
            try
            {
                if (stdinText is not null)
                    await process.StandardInput.WriteAsync(stdinText.AsMemory(), ct).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);

            Task<string> stdoutTask = ReadBoundedAsync(process.StandardOutput, deadline.Token);
            Task<string> stderrTask = ReadBoundedAsync(process.StandardError, deadline.Token);

            try
            {
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                string stdout = await stdoutTask.ConfigureAwait(false);
                string stderr = await stderrTask.ConfigureAwait(false);
                return new CliRunResult(process.ExitCode, stdout, stderr, TimedOut: false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                Terminate(process, job);
                process = null;
                job = null;
                return new CliRunResult(-1, string.Empty, string.Empty, TimedOut: true);
            }
            catch (OperationCanceledException)
            {
                Terminate(process, job);
                process = null;
                job = null;
                throw;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or FileNotFoundException)
        {
            return new CliRunResult(-1, string.Empty, string.Empty, TimedOut: false, LaunchError: ex.Message);
        }
        finally
        {
            Terminate(process, job);
        }
    }

    internal static string RedactSecrets(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        string cleaned = BearerPattern().Replace(text, "Bearer [redacted]");
        cleaned = McpTokenPattern().Replace(cleaned, "mcp-[redacted]");
        cleaned = TokenPrefixPattern().Replace(cleaned, "[redacted]");
        cleaned = KeyValueSecretPattern().Replace(cleaned, "$1=[redacted]");
        return cleaned;
    }

    private static (string Executable, string[] PrefixArguments)? TryUnwrapBatchShim(string batchPath)
    {
        try
        {
            var fileInfo = new FileInfo(batchPath);
            if (!fileInfo.Exists || fileInfo.Length is <= 0 or > 8192)
                return null;
            string? dir = Path.GetDirectoryName(Path.GetFullPath(batchPath));
            if (string.IsNullOrWhiteSpace(dir))
                return null;

            string content = File.ReadAllText(batchPath, Encoding.UTF8);

            // Standard npm native-binary shim: "%dp0%\node_modules\...\tool.exe" %*
            Match exeMatch = NpmExeShimPattern().Match(content);
            if (exeMatch.Success)
            {
                string relative = exeMatch.Groups[1].Value.TrimStart('\\', '/');
                string resolved = Path.GetFullPath(Path.Combine(dir, relative));
                if (File.Exists(resolved))
                    return (resolved, []);
            }

            // Standard npm node-script shim: "%_prog%" "%dp0%\node_modules\...\cli.js" %*
            Match nodeMatch = NpmNodeShimPattern().Match(content);
            if (nodeMatch.Success)
            {
                string relative = nodeMatch.Groups[1].Value.TrimStart('\\', '/');
                string scriptPath = Path.GetFullPath(Path.Combine(dir, relative));
                if (File.Exists(scriptPath))
                {
                    string localNode = Path.Combine(dir, "node.exe");
                    string nodeExe = File.Exists(localNode) ? localNode : "node";
                    return (nodeExe, [scriptPath]);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
        return null;
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken ct)
    {
        var sb = new StringBuilder();
        char[] buffer = new char[1024];
        try
        {
            while (true)
            {
                int count = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (count == 0)
                    break;
                if (sb.Length < MaxCapturedChars)
                {
                    int take = Math.Min(count, MaxCapturedChars - sb.Length);
                    sb.Append(buffer, 0, take);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        return sb.ToString();
    }

    private static string EscapeCmdArgument(string value)
    {
        if (value.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
            throw new ArgumentException("Command argument cannot contain control characters.");

        // Inside cmd.exe /d /s /c "...", double quotes protect ^ & | < > ( ) and spaces,
        // while % and ! (delayed expansion) must break out of quotes as "^%" / "^!" so cmd never expands them.
        var sb = new StringBuilder(value.Length + 8);
        sb.Append('"');
        int pendingBackslashes = 0;
        foreach (char ch in value)
        {
            if (ch == '\\')
            {
                pendingBackslashes++;
                continue;
            }

            if (ch == '"')
            {
                sb.Append('\\', pendingBackslashes * 2 + 1);
                sb.Append('"');
                pendingBackslashes = 0;
                continue;
            }

            if (pendingBackslashes > 0)
            {
                sb.Append('\\', pendingBackslashes);
                pendingBackslashes = 0;
            }

            if (ch == '%')
                sb.Append("\"^%\"");
            else if (ch == '!')
                sb.Append("\"^!\"");
            else
                sb.Append(ch);
        }

        if (pendingBackslashes > 0)
            sb.Append('\\', pendingBackslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    [GeneratedRegex(@"""%dp0%\\([^""\r\n]+\.exe)""\s+%\*", RegexOptions.IgnoreCase)]
    private static partial Regex NpmExeShimPattern();

    [GeneratedRegex(@"""%_prog%""\s+""%dp0%\\([^""\r\n]+\.(?:c|m)?js)""\s+%\*", RegexOptions.IgnoreCase)]
    private static partial Regex NpmNodeShimPattern();

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9._\-~+/=]+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerPattern();

    [GeneratedRegex(@"\bmcp-[0-9a-f]{8,}:[A-Za-z0-9+/=]{16,}", RegexOptions.IgnoreCase)]
    private static partial Regex McpTokenPattern();

    [GeneratedRegex(@"\b(?:sk-[A-Za-z0-9_\-]{12,}|AIza[0-9A-Za-z_\-]{20,})\b")]
    private static partial Regex TokenPrefixPattern();

    [GeneratedRegex(@"(?i)\b((?:[A-Za-z0-9]+[_\-])*(?:api[_-]?key|token|secret|authorization|access[_-]?key|private[_-]?key))\s*[:=]\s*[^\s,;""']+")]
    private static partial Regex KeyValueSecretPattern();
}
