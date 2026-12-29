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

internal sealed record LaunchOptions(string DataDirectory, string? ManifestPath, bool Service, bool UiAuthStdin = false)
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

        var defaultDirectory = File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.txt"))
            ? Path.Combine(AppContext.BaseDirectory, "UserData")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Apeiform");
        return new LaunchOptions(Path.GetFullPath(data ?? defaultDirectory), project, service, uiAuthStdin);
    }
}
