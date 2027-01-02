using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Apeiform.Backend;
using Apeiform.Contracts;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Apeiform.Desktop;

internal sealed partial class MainWindow : Form
{
    private const int BridgeVersion = 1;
    private const int MaxBridgeMessageLength = 6_000_000;
    private const string AppOrigin = "https://apeiform.local.invalid";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { AllowDuplicateProperties = false, MaxDepth = 32 };
    private readonly WebView2 view = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(14, 15, 18) };
    private readonly NotifyIcon tray = new();
    private readonly Icon? ownedIcon;
    private readonly LaunchOptions launch;
    private readonly Preferences preferences;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim connectGate = new(1);
    private readonly object servicePipeLock = new();
    private readonly byte[] uiChannelKey = RandomNumberGenerator.GetBytes(32);
    private readonly HashSet<string> openable = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> authorizedDropPaths = new(StringComparer.OrdinalIgnoreCase);
    private BackendClient? backend;
    private BackendException? authConnectFailure;
    private Process? serviceProcess;
    private StreamWriter? serviceLifetimeStdin;
    private string? pickedDirectory;
    private string? pickedAsset;
    private string? activeManifest;
    private string? pendingActivationManifest;
    private bool frontendReady;
    private bool? closeRequest;
    private bool allowClose;
    private bool reloading;
    private bool uiAuthUnavailableShown;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    public MainWindow(LaunchOptions launch, SingleInstance? singleInstance = null)
    {
        this.launch = launch;
        preferences = new Preferences(launch.DataDirectory);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.None;
        UpdateFrameColor();
        ClientSize = new Size(1280, 820);
        MinimumSize = new Size(720, 540);
        StartPosition = FormStartPosition.CenterScreen;
        Text = "Apeiform";
        if (launch.ManifestPath is not null)
            openable.Add(launch.ManifestPath);
        Controls.Add(view);
        using (var iconStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Apeiform.AppIcon"))
        {
            if (iconStream is not null) ownedIcon = new Icon(iconStream);
        }
        var appIcon = ownedIcon ?? SystemIcons.Application;
        Icon = appIcon;
        tray.Icon = appIcon;
        tray.Text = "Apeiform";
        tray.DoubleClick += (_, _) => RestoreWindow();
        tray.BalloonTipClicked += (_, _) => LocateTaskFromTray();
        taskObserver.Tick += ObserveTaskEvents;
        UpdateTray();
        singleInstance?.StartActivationListener(ActivateFromSecondInstance);
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        try
        {
            var profile = Path.Combine(launch.DataDirectory, "WebView2");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            await view.EnsureCoreWebView2Async(environment);
            var web = view.CoreWebView2;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.AreDefaultScriptDialogsEnabled = false;
            web.Settings.AreBrowserAcceleratorKeysEnabled = false;
            web.Settings.IsStatusBarEnabled = false;
            web.Settings.IsZoomControlEnabled = false;
            web.Settings.IsGeneralAutofillEnabled = false;
            web.Settings.IsPasswordAutosaveEnabled = false;
            web.Settings.IsWebMessageEnabled = true;
            web.Settings.IsNonClientRegionSupportEnabled = true;
            web.SetVirtualHostNameToFolderMapping(new Uri(AppOrigin).Host, Path.Combine(AppContext.BaseDirectory, "Web"), CoreWebView2HostResourceAccessKind.Deny);
            web.NavigationStarting += (_, args) => args.Cancel = !IsAppPage(args.Uri);
            web.FrameNavigationStarting += (_, args) => args.Cancel = true;
            web.NewWindowRequested += (_, args) => args.Handled = true;
            web.DownloadStarting += (_, args) => { args.Cancel = true; args.Handled = true; };
            web.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            web.WebResourceRequested += (_, args) => ServeAppResource(environment, args);
            web.WebMessageReceived += ReceiveMessage;
            web.NavigationCompleted += (_, args) => { if (args.IsSuccess) reloading = false; };
            web.ProcessFailed += (_, args) =>
            {
                if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited && !reloading)
                {
                    frontendReady = false;
                    closeRequest = null;
                    reloading = true;
                    web.Reload();
                }
            };
            web.Navigate($"{AppOrigin}/index.html");
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"WebView2 could not start (0x{error.HResult:X8}).\nInstall the Microsoft Edge WebView2 Runtime, then reopen Apeiform.",
                "Apeiform", MessageBoxButtons.OK, MessageBoxIcon.Error);
            allowClose = true;
            Close();
        }
    }

    private async void ReceiveMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!IsAppPage(args.Source))
            return;

        BridgeMessage? call;
        try
        {
            var message = args.WebMessageAsJson;
            if (message.Length > MaxBridgeMessageLength)
                return;
            call = JsonSerializer.Deserialize<BridgeMessage>(message, Json);
        }
        catch (JsonException)
        {
            return;
        }

        if (call is null || !Guid.TryParse(call.Id, out _))
            return;
        try
        {
            if (call.Version != BridgeVersion)
                throw new BridgeException("protocol_version", "Unsupported desktop bridge version.");
            var result = await DispatchAsync(call, args.AdditionalObjects);
            Post(new { version = BridgeVersion, call.Id, ok = true, result });
        }
        catch (BridgeException error)
        {
            PostError(call.Id, error.Code, error.Message, false);
        }
        catch (BackendException error)
        {
            if (error.Code is "ui-auth-unavailable" or "ui-auth-mismatch")
            {
                PostError(call.Id, error.Code, error.Message, error.Retryable);
                if (!uiAuthUnavailableShown)
                {
                    uiAuthUnavailableShown = true;
                    string dialogText = error.Code == "ui-auth-mismatch"
                        ? NativeText(
                            "检测到后台服务正被另一个 Apeiform 窗口或残留进程占用，当前窗口无法连接。\n\n请切换到已打开的 Apeiform 窗口（可查看任务栏右下角系统托盘图标）；如果找不到窗口，请在任务管理器中结束残留的 Apeiform 进程后重新打开。",
                            "The background service is already owned by another Apeiform window or leftover process, so this window cannot connect.\n\nSwitch to the existing Apeiform window (check the system tray), or end any leftover Apeiform processes in Task Manager and reopen Apeiform.")
                        : NativeText(
                            "正在运行的 Apeiform 后台服务版本较旧，无法与当前窗口建立安全连接。\n\n请先从系统托盘完全退出 Apeiform（或结束旧进程）后重新打开。",
                            "The running Apeiform background service is from an older session and cannot connect securely to this window.\n\nExit Apeiform completely from the system tray (or close the old process) and reopen it.");
                    MessageBox.Show(this, dialogText, "Apeiform", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    allowClose = true;
                    if (!IsDisposed)
                        BeginInvoke(Close);
                }
                return;
            }
            PostError(call.Id, error.Code, error.Message, error.Retryable);
        }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            PostError(call.Id, "invalid_request", "The desktop request is invalid.", false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException)
        {
            PostError(call.Id, "local_io", "The local file or background service could not be reached. Check access and try again.", true);
        }
        catch (Exception)
        {
            PostError(call.Id, "desktop_error", "Apeiform could not complete this action.", false);
        }
    }

    private static bool IsAppOrigin(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == "https" && uri.Host == "apeiform.local.invalid" && uri.IsDefaultPort && uri.UserInfo.Length == 0;

    private static bool IsAppPage(string url) => IsAppOrigin(url) && new Uri(url).AbsolutePath == "/index.html";

    private void Post(object message)
    {
        if (IsDisposed || view.CoreWebView2 is null)
            return;
        view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json));
    }

    private void PostError(string id, string code, string message, bool retryable) =>
        Post(new { version = BridgeVersion, id, ok = false, error = new { code, message, retryable } });

    private async Task<BackendClient> ConnectAsync()
    {
        await connectGate.WaitAsync(lifetime.Token);
        try
        {
            if (authConnectFailure is not null)
                throw authConnectFailure;
            if (backend is null)
            {
                try
                {
                    backend = await BackendClient.ConnectAsync(launch.DataDirectory, StartService, lifetime.Token, uiChannelKey);
                }
                catch (BackendException error) when (error.Code is "ui-auth-unavailable" or "ui-auth-mismatch")
                {
                    authConnectFailure = error;
                    throw;
                }
                StartTaskObservation();
            }
            return backend;
        }
        finally
        {
            connectGate.Release();
        }
    }

    private void StartService()
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown executable path.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            StandardInputEncoding = Encoding.ASCII,
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--service");
        start.ArgumentList.Add("--data-dir");
        start.ArgumentList.Add(launch.DataDirectory);
        start.ArgumentList.Add("--ui-auth-stdin");
        start.ArgumentList.Add("--bind-parent-stdin");
        var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Apeiform service.");
        try
        {
            StreamWriter stdin = process.StandardInput;
            stdin.WriteLine(Convert.ToBase64String(uiChannelKey));
            stdin.Flush();
            lock (servicePipeLock)
            {
                DisposeServiceHandlesUnlocked();
                serviceProcess = process;
                serviceLifetimeStdin = stdin;
            }
        }
        catch
        {
            try { process.Dispose(); } catch { }
            throw;
        }
    }

    private void DisposeServiceHandles()
    {
        lock (servicePipeLock)
            DisposeServiceHandlesUnlocked();
    }

    private void DisposeServiceHandlesUnlocked()
    {
        try { serviceLifetimeStdin?.Dispose(); } catch { }
        serviceLifetimeStdin = null;
        try { serviceProcess?.Dispose(); } catch { }
        serviceProcess = null;
    }

    private void ActivateFromSecondInstance(string? manifestPath)
    {
        string? validated = TryValidateActivationManifest(manifestPath);
        if (validated is not null)
            Volatile.Write(ref pendingActivationManifest, validated);
        if (IsDisposed || !IsHandleCreated)
            return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed)
                    return;
                RestoreWindow();
                string? target = Interlocked.Exchange(ref pendingActivationManifest, null);
                if (target is not null)
                {
                    openable.Add(target);
                    if (frontendReady)
                        Post(new { version = BridgeVersion, @event = "openProject", manifestPath = target });
                    else
                        Volatile.Write(ref pendingActivationManifest, target);
                }
            });
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static string? TryValidateActivationManifest(string? manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath))
            return null;
        try
        {
            string full = Path.GetFullPath(manifestPath.Trim());
            if (!string.Equals(Path.GetExtension(full), ".apeiform", StringComparison.OrdinalIgnoreCase))
                return null;
            if (!File.Exists(full))
                return null;
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                return null;
            return full;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void UpdateTray()
    {
        var previous = tray.ContextMenuStrip;
        var menu = new ContextMenuStrip();
        menu.Items.Add(NativeText("打开 Apeiform", "Open Apeiform"), null, (_, _) => RestoreWindow());
        menu.Items.Add(NativeText("退出 Apeiform", "Exit Apeiform"), null, (_, _) => RequestClose(exit: true));
        tray.ContextMenuStrip = menu;
        previous?.Dispose();
    }

    private string NativeText(string chinese, string english) => preferences.Value.Language == "zh-CN" ? chinese : english;

    private void RestoreWindow()
    {
        Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        tray.Visible = false;
        BringToFront();
        Activate();
        if (IsHandleCreated)
            SetForegroundWindow(Handle);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (allowClose || e.CloseReason == CloseReason.WindowsShutDown)
            return;
        e.Cancel = true;
        RequestClose(exit: false);
    }

    private async void RequestClose(bool exit)
    {
        if (!frontendReady)
        {
            try { await CompleteCloseAsync(exit); }
            catch (Exception)
            {
                MessageBox.Show(this, NativeText("无法关闭后台服务，请再次尝试。", "Could not close the background service. Try again."),
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            return;
        }
        if (closeRequest is not null)
            return;
        closeRequest = exit;
        Post(new { version = BridgeVersion, @event = "prepareClose", exit });
    }

    private async Task<bool> CompleteCloseAsync(bool exit)
    {
        try
        {
            if (exit)
            {
                StopTaskObservation();
                if (backend is not null && !await backend.CallAsync<bool>("service.shutdown", token: lifetime.Token))
                    throw new BridgeException("pending_jobs", "Wait for the background work to finish before exiting.");
                allowClose = true;
                BeginInvoke(Close);
            }
            else
            {
                tray.Visible = true;
                Hide();
            }
            return true;
        }
        catch
        {
            if (exit && backend is not null)
                StartTaskObservation();
            throw;
        }
        finally
        {
            closeRequest = null;
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        lifetime.Cancel();
        StopTaskObservation();
        taskObserver.Dispose();
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        ownedIcon?.Dispose();
        if (backend is not null)
            _ = backend.DisposeAsync();
        DisposeServiceHandles();
        base.OnFormClosed(e);
    }

    private sealed record BridgeMessage(int Version, string Id, string Method, JsonElement? Payload);
    private sealed class BridgeException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }
}
