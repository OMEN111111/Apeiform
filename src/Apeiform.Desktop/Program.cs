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
                byte[]? uiAuthKey = launch.UiAuthStdin ? ReadUiAuthKeyFromStdin() : null;
                BackendHost.RunAsync(launch.DataDirectory, uiAuthKey: uiAuthKey).GetAwaiter().GetResult();
                return 0;
            }

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using var window = new MainWindow(launch);
            Application.Run(window);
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
    private static byte[]? ReadUiAuthKeyFromStdin()
    {
        if (!Console.IsInputRedirected)
            return null;
        string? line = Console.In.ReadLine();
        if (string.IsNullOrWhiteSpace(line))
            return null;
        try
        {
            byte[] decoded = Convert.FromBase64String(line.Trim());
            return decoded.Length == 32 ? decoded : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

internal sealed record LaunchOptions(
    string DataDirectory,
    string? ManifestPath,
    bool Service,
    bool UiAuthStdin = false,
    bool ExplicitDataDirectory = false,
    string? FallbackLegacyDataDirectory = null)
{
    public static LaunchOptions Parse(string[] args)
    {
        string? data = null;
        string? project = null;
        var service = false;
        var uiAuthStdin = false;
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
            ExplicitDataDirectory: data is not null,
            FallbackLegacyDataDirectory: fallbackLegacy is null ? null : Path.GetFullPath(fallbackLegacy));
    }
}
