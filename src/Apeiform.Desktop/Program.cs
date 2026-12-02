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
                BackendHost.RunAsync(launch.DataDirectory).GetAwaiter().GetResult();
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
}

internal sealed record LaunchOptions(string DataDirectory, string? ManifestPath, bool Service)
{
    public static LaunchOptions Parse(string[] args)
    {
        string? data = null;
        string? project = null;
        var service = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--service")
            {
                service = true;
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

        var defaultDirectory = File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.txt"))
            ? Path.Combine(AppContext.BaseDirectory, "UserData")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Apeiform");
        return new LaunchOptions(Path.GetFullPath(data ?? defaultDirectory), project, service);
    }
}
