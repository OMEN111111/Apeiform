using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Apeiform.Desktop;

internal sealed class SingleInstance : IDisposable
{
    private const int MaxActivationMessageBytes = 4096;
    private const int AsfwAny = -1;
    private readonly Mutex _mutex;

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);
    private readonly string _pipeName;
    private readonly CancellationTokenSource _stop = new();
    private bool _disposed;

    private SingleInstance(Mutex mutex, string pipeName)
    {
        _mutex = mutex;
        _pipeName = pipeName;
    }

    internal static bool TryAcquire(string dataDirectory, string? manifestPath, out SingleInstance? instance, out bool activatedExisting)
    {
        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        if (OperatingSystem.IsWindows())
            normalized = normalized.ToUpperInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..32];
        string mutexName = $"Local\\Apeiform-UI-v1-{hash}";
        string pipeName = $"apeiform-ui-activate-v1-{hash}";

        Mutex mutex = new(initiallyOwned: false, mutexName);
        bool acquired = TryWaitOne(mutex, 0);
        if (acquired)
        {
            instance = new SingleInstance(mutex, pipeName);
            activatedExisting = false;
            return true;
        }

        if (TrySignalExisting(pipeName, manifestPath, timeoutMs: 1200))
        {
            mutex.Dispose();
            instance = null;
            activatedExisting = true;
            return false;
        }

        // The previous instance might be exiting right now or still initializing its activation listener.
        for (int attempt = 0; attempt < 6; attempt++)
        {
            if (TryWaitOne(mutex, 250))
            {
                instance = new SingleInstance(mutex, pipeName);
                activatedExisting = false;
                return true;
            }
            if (TrySignalExisting(pipeName, manifestPath, timeoutMs: 600))
            {
                mutex.Dispose();
                instance = null;
                activatedExisting = true;
                return false;
            }
        }

        mutex.Dispose();
        instance = null;
        activatedExisting = false;
        return false;
    }

    internal void StartActivationListener(Action<string?> onActivate)
    {
        ArgumentNullException.ThrowIfNull(onActivate);
        _ = Task.Run(() => ListenLoopAsync(onActivate, _stop.Token));
    }

    private async Task ListenLoopAsync(Action<string?> onActivate, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 2,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);

                string? manifestPath = null;
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(2));
                    byte[] buffer = new byte[MaxActivationMessageBytes];
                    int read = await server.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
                    if (read > 0)
                    {
                        string text = Encoding.UTF8.GetString(buffer, 0, read).Trim();
                        int nl = text.IndexOfAny(['\r', '\n']);
                        if (nl >= 0)
                            text = text[..nl].Trim();
                        if (!string.IsNullOrWhiteSpace(text))
                            manifestPath = text;
                    }
                    byte[] ack = Encoding.ASCII.GetBytes("OK\n");
                    await server.WriteAsync(ack, deadline.Token).ConfigureAwait(false);
                    await server.FlushAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or OperationCanceledException)
                {
                    continue;
                }

                try
                {
                    onActivate(manifestPath);
                }
                catch
                {
                    // Never terminate the activation listener on a UI callback error.
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                try { await Task.Delay(150, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private static bool TrySignalExisting(string pipeName, string? manifestPath, int timeoutMs)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                AllowSetForegroundWindow(AsfwAny);
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            client.Connect(timeoutMs);
            string line = (manifestPath ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty) + "\n";
            byte[] payload = Encoding.UTF8.GetBytes(line);
            if (payload.Length > MaxActivationMessageBytes)
                payload = Encoding.ASCII.GetBytes("\n");
            client.Write(payload, 0, payload.Length);
            client.Flush();

            using var cts = new CancellationTokenSource(timeoutMs);
            byte[] reply = new byte[16];
            int n = client.ReadAsync(reply, cts.Token).AsTask().GetAwaiter().GetResult();
            return n >= 2 && reply[0] == (byte)'O' && reply[1] == (byte)'K';
        }
        catch (Exception error) when (error is TimeoutException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return false;
        }
    }

    private static bool TryWaitOne(Mutex mutex, int timeoutMs)
    {
        try
        {
            return mutex.WaitOne(timeoutMs);
        }
        catch (AbandonedMutexException)
        {
            // Previous UI exited abnormally while owning the mutex; this process now owns it.
            return true;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        _stop.Dispose();
        try { _mutex.ReleaseMutex(); } catch (ApplicationException) { } catch (ObjectDisposedException) { }
        _mutex.Dispose();
    }
}
