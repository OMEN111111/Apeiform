using System.Text;
using Apeiform.Backend;

namespace Apeiform.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            var launch = LaunchOptions.Parse(args);
            Directory.CreateDirectory(launch.DataDirectory);
            if (!launch.ExplicitDataDirectory)
            {
                LegacyDataMigrator.TryMigrateMissingData(launch.DataDirectory, launch.FallbackLegacyDataDirectory);
                if (LegacyDataMigrator.HasUnmigratedLegacyData(launch.DataDirectory, launch.FallbackLegacyDataDirectory))
                {
                    if (launch.Service)
                    {
                        Console.Error.WriteLine("Apeiform service: legacy data migration failed; refusing to start with an empty data directory.");
                        return 1;
                    }
                    DialogResult choice = MessageBox.Show(
                        $"检测到旧数据目录（{launch.FallbackLegacyDataDirectory}）中存在已有渠道或配置数据，但未能自动迁移到当前目录（{launch.DataDirectory}）。\n\n为避免进入空目录导致数据看似丢失，请选择：\n• 点击「是」直接回退并使用旧数据目录启动\n• 点击「否」退出程序，以便先修复目录权限或移除 portable.txt",
                        "Apeiform 数据迁移未完成",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button1);
                    if (choice == DialogResult.Yes && !string.IsNullOrWhiteSpace(launch.FallbackLegacyDataDirectory))
                    {
                        launch = launch with { DataDirectory = launch.FallbackLegacyDataDirectory };
                        Directory.CreateDirectory(launch.DataDirectory);
                    }
                    else
                    {
                        return 1;
                    }
                }
            }
            if (launch.Service)
            {
                using var serviceLifetime = new CancellationTokenSource();
                byte[]? uiAuthKey = launch.UiAuthStdin
                    ? ReadUiAuthKeyAndWatchParent(launch.BindParentStdin, serviceLifetime)
                    : null;
                BackendHost.RunAsync(launch.DataDirectory, token: serviceLifetime.Token, uiAuthKey: uiAuthKey).GetAwaiter().GetResult();
                return 0;
            }

            if (!SingleInstance.TryAcquire(launch.DataDirectory, launch.ManifestPath, out SingleInstance? singleInstance, out bool activatedExisting))
            {
                if (!activatedExisting)
                {
                    var prefs = new Preferences(launch.DataDirectory);
                    bool zh = prefs.Value.Language == "zh-CN";
                    MessageBox.Show(
                        zh
                            ? "Apeiform 已经在运行中，但现有窗口暂时没有响应。\n\n请先在任务栏或系统托盘中查看已打开的窗口；如果无法切换，请在任务管理器中结束残留的 Apeiform 进程后重新打开。"
                            : "Apeiform is already running, but the existing window did not respond.\n\nCheck the taskbar or system tray for the open window, or end any leftover Apeiform processes in Task Manager and reopen Apeiform.",
                        "Apeiform",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                return 0;
            }

            using (singleInstance)
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using var window = new MainWindow(launch, singleInstance!);
                Application.Run(window);
            }
            return 0;
        }
        catch (Exception exception)
        {
            if (args.Contains("--service", StringComparer.Ordinal))
                Console.Error.WriteLine($"Apeiform service: {exception.GetType().Name} (0x{exception.HResult:X8})");
            else
                MessageBox.Show(exception.Message, "Apeiform", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static byte[]? ReadUiAuthKeyAndWatchParent(bool bindParentStdin, CancellationTokenSource serviceLifetime)
    {
        if (!Console.IsInputRedirected)
            return null;
        var reader = new StreamReader(Console.OpenStandardInput(), Encoding.ASCII, detectEncodingFromByteOrderMarks: true, bufferSize: 128, leaveOpen: true);
        string? line = reader.ReadLine();
        byte[]? key = null;
        if (!string.IsNullOrWhiteSpace(line))
        {
            string trimmed = line.Trim().TrimStart('\uFEFF');
            try
            {
                byte[] decoded = Convert.FromBase64String(trimmed);
                if (decoded.Length == 32)
                    key = decoded;
            }
            catch (FormatException)
            {
            }
        }
        if (bindParentStdin)
        {
            if (line is null)
            {
                reader.Dispose();
                serviceLifetime.Cancel();
                return null;
            }
            _ = Task.Run(() =>
            {
                try
                {
                    char[] buffer = new char[16];
                    while (!serviceLifetime.IsCancellationRequested)
                    {
                        int read = reader.Read(buffer, 0, buffer.Length);
                        if (read <= 0)
                            break;
                    }
                }
                catch (IOException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                finally
                {
                    try { serviceLifetime.Cancel(); } catch (ObjectDisposedException) { }
                    reader.Dispose();
                }
            });
        }
        else
        {
            reader.Dispose();
        }
        return key;
    }
}

internal sealed record LaunchOptions(
    string DataDirectory,
    string? ManifestPath,
    bool Service,
    bool UiAuthStdin = false,
    bool BindParentStdin = false,
    bool ExplicitDataDirectory = false,
    string? FallbackLegacyDataDirectory = null)
{
    public static LaunchOptions Parse(string[] args)
    {
        string? data = null;
        string? project = null;
        var service = false;
        var uiAuthStdin = false;
        var bindParentStdin = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--service")
            {
                service = true;
            }
            else if (args[i] == "--ui-auth-stdin")
            {
                uiAuthStdin = true;
            }
            else if (args[i] == "--bind-parent-stdin")
            {
                bindParentStdin = true;
            }
            else if (args[i] == "--data-dir" && data is null && i + 1 < args.Length && !args[i + 1].StartsWith("--"))
            {
                data = args[++i];
            }
            else if (!args[i].StartsWith("--") && project is null)
            {
                project = Path.GetFullPath(args[i]);
            }
            else
            {
                throw new ArgumentException("Usage: Apeiform [--data-dir <directory>] [project.apeiform]");
            }
        }

        if (service && project is not null)
            throw new ArgumentException("A service launch cannot open a project from the command line.");
        if (uiAuthStdin && !service)
            throw new ArgumentException("--ui-auth-stdin is only valid with --service.");
        if (bindParentStdin && (!service || !uiAuthStdin))
            throw new ArgumentException("--bind-parent-stdin is only valid with --service --ui-auth-stdin.");

        string portableDirectory = Path.Combine(AppContext.BaseDirectory, "UserData");
        string localAppDataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Apeiform");
        bool isPortable = File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.txt"));
        string defaultDirectory = isPortable ? portableDirectory : localAppDataDirectory;
        string? fallbackLegacy = data is null ? (isPortable ? localAppDataDirectory : portableDirectory) : null;
        return new LaunchOptions(
            Path.GetFullPath(data ?? defaultDirectory),
            project,
            service,
            uiAuthStdin,
            bindParentStdin,
            ExplicitDataDirectory: data is not null,
            FallbackLegacyDataDirectory: fallbackLegacy is null ? null : Path.GetFullPath(fallbackLegacy));
    }
}
