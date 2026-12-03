using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Apeiform.Contracts;
using Microsoft.Win32.SafeHandles;

namespace Apeiform.Backend;

internal sealed class ManagedComfy(string dataDirectory) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly ConcurrentDictionary<string, Instance> instances = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> retained = new(StringComparer.Ordinal);
    private readonly string root = Path.Combine(dataDirectory, "managed-comfy");
    private static readonly HashSet<string> SafeTuningFlags = new(StringComparer.Ordinal)
    {
        "--fp8_e4m3fn-text-enc", "--fp8_e5m2-text-enc", "--fp16-text-enc", "--fp32-text-enc",
        "--fp8_e4m3fn-unet", "--fp8_e5m2-unet", "--bf16-unet", "--fp16-unet",
        "--lowvram", "--normalvram", "--novram", "--highvram", "--gpu-only",
        "--disable-smart-memory", "--async-offload",
    };

    private static string[] ReadSafeTuningFlags(string entryPoint)
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string desktopInstalls = Path.Combine(appData, "Comfy Desktop", "installations.json");
        if (!IsSafeFile(desktopInstalls)) return [];
        try
        {
            if (JsonNode.Parse(File.ReadAllText(desktopInstalls)) is not JsonArray installs) return [];
            string normalizedEntry = Path.GetFullPath(entryPoint);
            foreach (var item in installs.OfType<JsonObject>()
                .Where(o => ProviderHttp.String(o["sourceId"]) != "cloud")
                .OrderByDescending(o => o["lastLaunchedAt"]?.GetValue<long>() ?? 0))
            {
                if (ProviderHttp.String(item["installPath"]) is not { Length: > 0 } rawInstall) continue;
                string normalizedInstall = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawInstall)) + Path.DirectorySeparatorChar;
                if (!normalizedEntry.StartsWith(normalizedInstall, StringComparison.OrdinalIgnoreCase)) continue;
                if (ProviderHttp.String(item["launchArgs"]) is not { Length: > 0 } launchArgs) continue;
                return launchArgs.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    .Where(SafeTuningFlags.Contains)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException) { }
        return [];
    }

    internal static DetectedComfyInstall DetectLocal()
    {
        var candidates = new List<string>();
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        string desktopInstalls = Path.Combine(appData, "Comfy Desktop", "installations.json");
        if (IsSafeFile(desktopInstalls))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(desktopInstalls)) is JsonArray installs)
                {
                    foreach (var item in installs.OfType<JsonObject>()
                        .Where(o => ProviderHttp.String(o["sourceId"]) != "cloud")
                        .OrderByDescending(o => o["lastLaunchedAt"]?.GetValue<long>() ?? 0))
                    {
                        if (ProviderHttp.String(item["installPath"]) is { Length: > 0 } p) candidates.Add(p);
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        }

        string desktopConfig = Path.Combine(appData, "ComfyUI", "config.json");
        if (IsSafeFile(desktopConfig))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(desktopConfig)) is JsonObject cfg)
                {
                    foreach (string key in new[] { "installPath", "basePath", "comfyPath" })
                        if (ProviderHttp.String(cfg[key]) is { Length: > 0 } p) candidates.Add(p);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }

        candidates.AddRange([
            @"D:\Software\05_AI\ComfyUI\ComfyUI",
            @"D:\Software\05_AI\ComfyUI",
            @"D:\ComfyUI",
            @"C:\ComfyUI",
            Path.Combine(localAppData, "Programs", "ComfyUI"),
            Path.Combine(userProfile, "ComfyUI"),
        ]);

        foreach (string rawRoot in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (TryResolveInstall(rawRoot, appData) is { } detected)
                return detected;
        }
        return new DetectedComfyInstall("http://127.0.0.1:8188/", null, null, null, null);
    }

    private static DetectedComfyInstall? TryResolveInstall(string rootPath, string appData)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Path.IsPathFullyQualified(rootPath) || !IsSafeDir(rootPath))
            return null;

        string? entry = new[] { Path.Combine(rootPath, "ComfyUI", "main.py"), Path.Combine(rootPath, "main.py") }
            .FirstOrDefault(IsSafeFile);
        if (entry is null) return null;

        string entryDir = Path.GetDirectoryName(entry)!;
        string? parentDir = Directory.GetParent(entryDir)?.FullName;
        string[] searchBases = new[] { rootPath, entryDir, parentDir }.OfType<string>()
            .Where(IsSafeDir).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        string? python = null;
        string? packages = null;
        var pyCandidates = new List<(string Python, string? Packages, bool HasTorch)>();
        foreach (string baseDir in searchBases)
        {
            string[] paths =
            [
                Path.Combine(baseDir, ".venv", "Scripts", "python.exe"),
                Path.Combine(baseDir, "venv", "Scripts", "python.exe"),
                Path.Combine(baseDir, "standalone-env", "python.exe"),
                Path.Combine(baseDir, "python_embeded", "python.exe"),
                Path.Combine(baseDir, "python_embedded", "python.exe"),
                Path.Combine(baseDir, "python", "python.exe"),
            ];
            foreach (string candidate in paths.Where(IsSafeFile))
            {
                string pyDir = Path.GetDirectoryName(candidate)!;
                string? pyRoot = Path.GetFileName(pyDir).Equals("Scripts", StringComparison.OrdinalIgnoreCase)
                    ? Directory.GetParent(pyDir)?.FullName : pyDir;
                string? sitePackages = pyRoot is not null && IsSafeDir(Path.Combine(pyRoot, "Lib", "site-packages"))
                    ? Path.Combine(pyRoot, "Lib", "site-packages") : null;
                bool hasTorch = sitePackages is not null && IsSafeDir(Path.Combine(sitePackages, "torch"));
                pyCandidates.Add((candidate, sitePackages, hasTorch));
            }
        }
        var chosen = pyCandidates.OrderByDescending(c => c.HasTorch).FirstOrDefault();
        python = chosen.Python;
        packages = chosen.Packages;

        string? modelsConfig = null;
        foreach (string dir in searchBases.Concat([Path.Combine(appData, "Comfy Desktop")]).Where(Directory.Exists))
        {
            modelsConfig = new[]
            {
                Path.Combine(dir, "extra_model_paths.yaml"),
                Path.Combine(dir, "extra_models_config.yaml"),
            }.FirstOrDefault(IsSafeFile);
            if (modelsConfig is not null) break;
        }

        return new DetectedComfyInstall("http://127.0.0.1:8188/", python, entry, packages, modelsConfig);
    }

    private static bool IsSafeDir(string path) => Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
    private static bool IsSafeFile(string path) => File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    internal void Retain(string endpoint) => retained.AddOrUpdate(endpoint, 1, (_, count) => count + 1);
    internal void Release(string endpoint)
    {
        retained.AddOrUpdate(endpoint, 0, (_, count) => Math.Max(0, count - 1));
        if (instances.TryGetValue(endpoint, out Instance? instance)) instance.Touch();
    }

    internal async Task<ManagedComfyStatus> Start(ProviderAccount account, CancellationToken token)
    {
        var settings = account.Profile.Managed ?? throw new BackendException("instance-external", "This ComfyUI instance is managed externally.");
        string endpoint = account.Profile.Endpoint;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (instances.TryGetValue(endpoint, out Instance? existing))
            {
                if (!existing.Process.HasExited)
                {
                    existing.Touch();
                    return new(true, true);
                }
                Close(endpoint, existing);
            }
            if (await Reachable(account, token).ConfigureAwait(false)) return new(true, false);
            string directory = EnsureTemporaryFolders(account.Profile.Id);
            string entryDir = Path.GetDirectoryName(settings.EntryPoint) ?? directory;
            var start = new ProcessStartInfo(settings.PythonPath)
            {
                UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = settings.Offline ? directory : entryDir,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            string scratch = Path.Combine(directory, "scratch");
            string port = new Uri(endpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (settings.Offline)
            {
                foreach (string argument in new[] { "-B", "-u", settings.EntryPoint, "--listen", "127.0.0.1", "--port", port,
                    "--base-directory", directory, "--database-url", "sqlite:///:memory:", "--temp-directory", scratch,
                    "--front-end-root", Path.Combine(directory, "frontend"), "--disable-auto-launch",
                    "--disable-partner-nodes", "--disable-metadata", "--disable-assets", "--offline", "--disable-all-custom-nodes" })
                    start.ArgumentList.Add(argument);
                foreach (string variable in new[] { "USERPROFILE", "APPDATA", "LOCALAPPDATA", "XDG_CACHE_HOME", "TORCH_HOME", "HF_HOME" })
                    start.Environment[variable] = directory;
                start.Environment["HF_HUB_OFFLINE"] = "1";
            }
            else
            {
                foreach (string argument in new[] { "-B", "-u", settings.EntryPoint, "--listen", "127.0.0.1", "--port", port,
                    "--input-directory", Path.Combine(directory, "input"),
                    "--output-directory", Path.Combine(directory, "output"),
                    "--temp-directory", scratch,
                    "--user-directory", Path.Combine(directory, "user"),
                    "--front-end-root", Path.Combine(directory, "frontend"),
                    "--database-url", "sqlite:///:memory:", "--disable-auto-launch",
                    "--disable-partner-nodes", "--disable-metadata", "--disable-assets" })
                    start.ArgumentList.Add(argument);
            }
            if (settings.Cpu) start.ArgumentList.Add("--cpu");
            else if (!settings.Offline)
            {
                foreach (string flag in ReadSafeTuningFlags(settings.EntryPoint))
                    start.ArgumentList.Add(flag);
            }
            if (settings.ModelsConfig is { } modelConfig)
            {
                start.ArgumentList.Add("--extra-model-paths-config");
                start.ArgumentList.Add(modelConfig);
            }
            foreach (string variable in new[] { "TEMP", "TMP" }) start.Environment[variable] = scratch;
            start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
            if (settings.PackagesDirectory is { } packages) start.Environment["PYTHONPATH"] = packages;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(120));
            var process = Process.Start(start) ?? throw new InvalidOperationException();
            var instance = new Instance(process, settings.IdleSeconds);
            var stderrTail = new List<string>(10);
            try
            {
                if (OperatingSystem.IsWindows()) instance.Job = ManagedProcessLifetime.Own(process);
                _ = Drain(process.StandardOutput, null);
                _ = Drain(process.StandardError, stderrTail);
                while (!process.HasExited)
                {
                    if (await Reachable(account, deadline.Token).ConfigureAwait(false))
                    {
                        instances[endpoint] = instance;
                        return new(true, true);
                    }
                    await Task.Delay(550, deadline.Token).ConfigureAwait(false);
                }
                string tail = FormatStderrTail(stderrTail);
                throw new BackendException("instance-start-failed",
                    string.IsNullOrEmpty(tail)
                        ? "The selected ComfyUI runtime exited before becoming ready. Check its Python, dependencies and port."
                        : $"The selected ComfyUI runtime exited before becoming ready: {tail}");
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
            {
                Close(endpoint, instance);
                throw new BackendException("instance-start-timeout",
                    "The local ComfyUI service did not become ready in time. Check its Python environment and custom nodes.");
            }
            catch
            {
                Close(endpoint, instance);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    internal async Task<ManagedComfyStatus> Stop(ProviderAccount account, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string endpoint = account.Profile.Endpoint;
            if (!instances.TryGetValue(endpoint, out Instance? instance))
                return new(await Reachable(account, token).ConfigureAwait(false), false);
            if (retained.GetValueOrDefault(endpoint) > 0)
                throw new BackendException("instance-busy", "This managed instance is in use by an Apeiform task.");
            Close(endpoint, instance);
            return new(false, false);
        }
        finally { gate.Release(); }
    }

    internal void Trim()
    {
        if (!gate.Wait(0)) return;
        try
        {
            foreach (var (endpoint, instance) in instances)
                if (instance.Process.HasExited || (instance.IdleSeconds > 0 && retained.GetValueOrDefault(endpoint) == 0 && instance.Idle.TotalSeconds >= instance.IdleSeconds))
                    Close(endpoint, instance);
        }
        finally { gate.Release(); }
    }

    private string EnsureTemporaryFolders(Guid id)
    {
        Directory.CreateDirectory(root);
        string directory = Path.Combine(root, id.ToString("N"));
        foreach (string path in new[] { root, directory, Path.Combine(directory, "scratch"), Path.Combine(directory, "frontend"),
            Path.Combine(directory, "input"), Path.Combine(directory, "output"), Path.Combine(directory, "user") })
        {
            Directory.CreateDirectory(path);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Managed instance storage uses a link.");
        }
        string index = Path.Combine(directory, "frontend", "index.html");
        if (!File.Exists(index)) File.WriteAllText(index, "<!doctype html><title>Apeiform managed ComfyUI</title>");
        return directory;
    }

    private static async Task<bool> Reachable(ProviderAccount account, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(900);
        try { return (await new ComfyWorkflow(new ProviderHttp(account)).Diagnose(deadline.Token).ConfigureAwait(false)).Reachable; }
        catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or ProviderHttpError or BackendException or OperationCanceledException or IOException)
        { return false; }
    }

    private static async Task Drain(StreamReader output, List<string>? tail)
    {
        try
        {
            if (tail is null)
            {
                while (await output.ReadAsync(new char[1024]).ConfigureAwait(false) != 0) { }
                return;
            }
            while (await output.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                lock (tail)
                {
                    if (tail.Count >= 10) tail.RemoveAt(0);
                    tail.Add(trimmed);
                }
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    private static string FormatStderrTail(List<string> tail)
    {
        string[] lines;
        lock (tail) { lines = [.. tail]; }
        if (lines.Length == 0) return "";
        string joined = string.Join(" | ", lines);
        return joined.Length > 600 ? joined[^600..] : joined;
    }

    private void Close(string endpoint, Instance instance)
    {
        instances.TryRemove(endpoint, out _);
        try
        {
            if (instance.Job is { } job) job.Dispose();
            else if (!instance.Process.HasExited) instance.Process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        finally { instance.Process.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { foreach (var (endpoint, instance) in instances) Close(endpoint, instance); }
        finally { gate.Release(); }
    }

    private sealed class Instance(Process process, int idleSeconds)
    {
        private long lastActivity = Stopwatch.GetTimestamp();
        internal Process Process { get; } = process;
        internal SafeFileHandle? Job { get; set; }
        internal int IdleSeconds { get; } = idleSeconds;
        internal TimeSpan Idle => Stopwatch.GetElapsedTime(Interlocked.Read(ref lastActivity));
        internal void Touch() => Interlocked.Exchange(ref lastActivity, Stopwatch.GetTimestamp());
    }
}
