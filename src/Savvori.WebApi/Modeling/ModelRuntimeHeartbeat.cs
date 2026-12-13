namespace Savvori.WebApi.Modeling;

/// <summary>
/// While a tracked model job runs, logs a once-a-minute "Runtime heartbeat" line from its own thread (not the
/// thread pool), so a starved pool or a long GC pause shows up in the logs even when requests cannot be served.
/// </summary>
public sealed class ModelRuntimeHeartbeat(
    ModelRunTracker tracker, IConfiguration configuration, ILogger<ModelRuntimeHeartbeat> logger) : IHostedService, IDisposable
{
    private readonly ManualResetEventSlim _stop = new(false);
    private Thread? _thread;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var seconds = Math.Max(1, configuration.GetValue("Diagnostics:HeartbeatSeconds", 60));
        _thread = new Thread(() => Loop(TimeSpan.FromSeconds(seconds))) { IsBackground = true, Name = "savvori-heartbeat" };
        _thread.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Set();
        _thread?.Join(TimeSpan.FromSeconds(5));
        return Task.CompletedTask;
    }

    public void Dispose() => _stop.Dispose();

    private void Loop(TimeSpan interval)
    {
        while (!_stop.Wait(interval))
        {
            try { TryBeat(); }
            catch (Exception ex) { logger.LogWarning(ex, "Runtime heartbeat failed"); }
        }
    }

    /// <summary>Logs one heartbeat line when a tracked job is running; returns whether it logged.</summary>
    public bool TryBeat()
    {
        var active = tracker.ActiveJobs;
        if (active <= 0) return false;
        logger.LogInformation(
            "Runtime heartbeat: pool queue {QueueLength}, pool threads {ThreadCount}, gen2 {Gen2Count}, GC pause {GcPauseMs} ms, heap {HeapMb} MB, working set {WorkingSetMb} MB, active jobs {ActiveJobs}",
            ThreadPool.PendingWorkItemCount, ThreadPool.ThreadCount, GC.CollectionCount(2),
            (long)GC.GetTotalPauseDuration().TotalMilliseconds,
            GC.GetGCMemoryInfo().HeapSizeBytes / (1024 * 1024), Environment.WorkingSet / (1024 * 1024), active);
        return true;
    }
}
