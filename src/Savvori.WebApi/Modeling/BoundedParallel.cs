namespace Savvori.WebApi.Modeling;

/// <summary>
/// Runs a CPU-bound loop body on a few dedicated background threads, never on the shared thread pool, so a long
/// cosine loop cannot starve request handling.
/// </summary>
public static class BoundedParallel
{
    public static Task ForAsync(int fromInclusive, int toExclusive, int maxParallelism, Action<int> body, CancellationToken ct)
    {
        var count = toExclusive - fromInclusive;
        if (count <= 0) return Task.CompletedTask;

        var workers = Math.Min(Math.Max(1, maxParallelism), count);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = fromInclusive - 1;
        var remaining = workers;
        var stop = 0;
        Exception? error = null;

        void Work()
        {
            try
            {
                while (Volatile.Read(ref stop) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var i = Interlocked.Increment(ref next);
                    if (i >= toExclusive) break;
                    body(i);
                }
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref error, ex, null);
                Volatile.Write(ref stop, 1);
            }
            finally
            {
                if (Interlocked.Decrement(ref remaining) == 0)
                {
                    if (error is not null) tcs.SetException(error);
                    else tcs.SetResult();
                }
            }
        }

        for (var n = 0; n < workers; n++)
            new Thread(Work) { IsBackground = true, Name = $"savvori-model-compute-{n}" }.Start();

        return tcs.Task;
    }
}
