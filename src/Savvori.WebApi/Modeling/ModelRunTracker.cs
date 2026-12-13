namespace Savvori.WebApi.Modeling;

/// <summary>
/// Logs the start and end (with duration) of the long model jobs and counts how many are running, so the
/// runtime heartbeat only speaks while a job is active. Singleton; judge and queue-drain jobs are not tracked.
/// </summary>
public sealed class ModelRunTracker(ILogger<ModelRunTracker> logger)
{
    private int _active;

    /// <summary>Number of tracked jobs currently running.</summary>
    public int ActiveJobs => Volatile.Read(ref _active);

    public void Started(string job)
    {
        Interlocked.Increment(ref _active);
        logger.LogInformation("Model job {Job} started", job);
    }

    public void Finished(string job, TimeSpan elapsed, Exception? error)
    {
        Interlocked.Decrement(ref _active);
        if (error is null)
            logger.LogInformation("Model job {Job} finished in {DurationMs} ms", job, (long)elapsed.TotalMilliseconds);
        else
            logger.LogError(error, "Model job {Job} failed after {DurationMs} ms", job, (long)elapsed.TotalMilliseconds);
    }
}
