using Savvori.WebApi.Modeling;

namespace Savvori.Web.Tests.Modeling;

public class BoundedParallelTests
{
    [Fact]
    public async Task Runs_every_index_exactly_once()
    {
        var hits = new int[200];
        await BoundedParallel.ForAsync(0, hits.Length, 4, i => Interlocked.Increment(ref hits[i]), TestContext.Current.CancellationToken);
        Assert.All(hits, h => Assert.Equal(1, h));
    }

    [Fact]
    public async Task Respects_a_from_offset_and_an_empty_range()
    {
        var seen = new List<int>();
        await BoundedParallel.ForAsync(10, 15, 1, i => seen.Add(i), TestContext.Current.CancellationToken);
        Assert.Equal([10, 11, 12, 13, 14], seen);

        await BoundedParallel.ForAsync(5, 5, 4, _ => throw new InvalidOperationException(), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Never_exceeds_the_parallelism_limit_and_uses_dedicated_threads()
    {
        var current = 0;
        var max = 0;
        var onPool = 0;
        await BoundedParallel.ForAsync(0, 60, 2, _ =>
        {
            if (Thread.CurrentThread.IsThreadPoolThread) Interlocked.Increment(ref onPool);
            var now = Interlocked.Increment(ref current);
            int seen;
            while ((seen = Volatile.Read(ref max)) < now && Interlocked.CompareExchange(ref max, now, seen) != seen) { }
            Thread.Sleep(2);
            Interlocked.Decrement(ref current);
        }, TestContext.Current.CancellationToken);

        Assert.InRange(max, 1, 2);
        Assert.Equal(0, onPool);
    }

    [Fact]
    public async Task Threads_are_named_background_threads()
    {
        string? name = null;
        var background = false;
        await BoundedParallel.ForAsync(0, 1, 3, _ =>
        {
            name = Thread.CurrentThread.Name;
            background = Thread.CurrentThread.IsBackground;
        }, TestContext.Current.CancellationToken);
        Assert.StartsWith("savvori-model-compute-", name);
        Assert.True(background);
    }

    [Fact]
    public async Task Exception_propagates_unwrapped_and_stops_the_loop()
    {
        var ran = 0;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => BoundedParallel.ForAsync(0, 10_000, 2, i =>
        {
            Interlocked.Increment(ref ran);
            if (i == 3) throw new InvalidOperationException("boom");
        }, TestContext.Current.CancellationToken));
        Assert.Equal("boom", ex.Message);
        Assert.True(ran < 10_000);
    }

    [Fact]
    public async Task Cancellation_throws_OperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BoundedParallel.ForAsync(0, 10_000, 2, i =>
        {
            if (i == 5) cts.Cancel();
        }, cts.Token));
    }
}
