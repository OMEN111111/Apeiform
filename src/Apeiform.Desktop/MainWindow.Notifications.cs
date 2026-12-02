using Apeiform.Backend;
using Apeiform.Contracts;

namespace Apeiform.Desktop;

internal sealed partial class MainWindow
{
    private readonly System.Windows.Forms.Timer taskObserver = new() { Interval = 1200 };
    private CancellationTokenSource? taskObservation;
    private Guid? observedService;
    private long observedTaskSequence;
    private bool observingTasks;
    private ServiceEvent? taskDestination;

    private void StartTaskObservation()
    {
        taskObservation ??= CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        taskObserver.Start();
    }

    private void StopTaskObservation()
    {
        taskObserver.Stop();
        taskObservation?.Cancel();
        taskObservation?.Dispose();
        taskObservation = null;
    }

    private async void ObserveTaskEvents(object? sender, EventArgs args)
    {
        if (observingTasks || backend is null || taskObservation is null)
            return;

        observingTasks = true;
        var token = taskObservation.Token;
        try
        {
            var batch = await backend.CallAsync<ServiceEventBatch>("service.events",
                new ServiceEventRequest(observedTaskSequence, observedService), token);
            if (token.IsCancellationRequested)
                return;

            var initial = observedService is null;
            observedService = batch.ServiceInstanceId;
            observedTaskSequence = batch.LastSequence;
            if (initial || !tray.Visible)
                return;

            taskDestination = batch.Events.LastOrDefault(item => item.Type == "task.finished" &&
                item.ManifestPath is not null && item.CanvasId.HasValue && item.TaskId.HasValue) ?? taskDestination;
            if (taskDestination is { } destination && batch.Events.Contains(destination))
                tray.ShowBalloonTip(4500, "Apeiform", NativeText("任务已结束。点击查看结果。", "A task finished. Click to see its result."), ToolTipIcon.Info);
        }
        catch (Exception error) when (error is BackendException or OperationCanceledException or ObjectDisposedException)
        {
            // The next tick can resume from the last acknowledged sequence.
        }
        finally
        {
            observingTasks = false;
        }
    }

    private void LocateTaskFromTray()
    {
        RestoreWindow();
        if (taskDestination is not { ManifestPath: { } manifest, CanvasId: { } canvas, TaskId: { } task })
            return;

        openable.Add(manifest);
        Post(new { version = BridgeVersion, @event = "locateTask", manifestPath = manifest, canvasId = canvas, taskId = task });
    }
}
