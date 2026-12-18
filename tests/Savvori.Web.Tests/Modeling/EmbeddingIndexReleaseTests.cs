using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Savvori.Shared;
using Savvori.WebApi;
using Savvori.WebApi.Modeling;

namespace Savvori.Web.Tests.Modeling;

/// <summary>The embedding index is dropped when the last run using it ends, and rebuilt in full on next use.</summary>
public sealed class EmbeddingIndexReleaseTests : IDisposable
{
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    /// <summary>Cancels or throws after the first save, and can fail the Nth command.</summary>
    private sealed class Faulty : DbCommandInterceptor, ISaveChangesInterceptor
    {
        public CancellationTokenSource? CancelAfterSave;
        public bool ThrowAfterSave;
        public int FailCommandNumber;
        private int _commands;

        public ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
        {
            CancelAfterSave?.Cancel();
            if (ThrowAfterSave) throw new InvalidOperationException("save failed");
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (FailCommandNumber > 0 && ++_commands == FailCommandNumber)
                throw new InvalidOperationException("read interrupted");
            return ValueTask.FromResult(result);
        }
    }

    private readonly SqliteConnection _keeper = new($"Data Source=file:Release_{Guid.NewGuid():N}?mode=memory&cache=shared");
    private readonly Faulty _faulty = new();
    private readonly CapturingLogger<EmbeddingIndex> _log = new();
    private readonly ServiceProvider _sp;
    private readonly EmbeddingIndex _index;

    public EmbeddingIndexReleaseTests()
    {
        _keeper.Open();
        var options = new ModelOptions { Enabled = true, EmbeddingModel = "fake-embed", Compute = { MaxParallelism = 1 } };
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSingleton<ILogger<EmbeddingIndex>>(_log);
        s.AddSingleton<TimeProvider>(TimeProvider.System);
        s.AddSingleton(Options.Create(options));
        s.AddDbContext<SavvoriDbContext>(o => o.UseSqlite(_keeper.ConnectionString).AddInterceptors(_faulty));
        s.AddSingleton<EmbeddingIndex>();
        s.AddScoped<CandidateGenerator>();
        _sp = s.BuildServiceProvider();
        _index = _sp.GetRequiredService<EmbeddingIndex>();
    }

    public void Dispose()
    {
        _sp.Dispose();
        _keeper.Dispose();
    }

    private static float[] V(double deg)
    {
        var r = deg * Math.PI / 180;
        return [(float)Math.Cos(r), (float)Math.Sin(r), 0f, 0f];
    }

    /// <summary>Alternating chains, each row embedded one second after the previous, so the watermark matters.</summary>
    private void Seed(int total)
    {
        using var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SavvoriDbContext>();
        db.Database.EnsureCreated();
        var chains = new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var chain in chains)
            db.StoreChains.Add(new StoreChain { Id = chain, Name = chain.ToString("N"), Slug = chain.ToString("N"), BaseUrl = "https://x.test", IsActive = true });
        var start = DateTime.UtcNow.AddHours(-1);
        for (var i = 0; i < total; i++)
        {
            var id = Guid.NewGuid();
            db.StoreProducts.Add(new StoreProduct
            {
                Id = id, StoreChainId = chains[i % 2], ExternalId = id.ToString("N"), Name = $"P{i}", Brand = "Marca",
                SizeValue = 1, Unit = ProductUnit.L, IsActive = true, FirstSeen = DateTime.UtcNow, LastScraped = DateTime.UtcNow
            });
            db.StoreProductEmbeddings.Add(new StoreProductEmbedding
            {
                StoreProductId = id, Vector = VectorCodec.ToBytes(V(i % 2 == 0 ? i : i + 1.0)), ModelName = "fake-embed",
                ModelDigest = "digest-1", Dimension = 4, EmbeddedAt = start.AddSeconds(i), InputTextHash = $"P{i}"
            });
        }
        db.SaveChanges();
    }

    private async Task RunGeneratorAsync(CancellationToken ct)
    {
        using var scope = _sp.CreateScope();
        await scope.ServiceProvider.GetRequiredService<CandidateGenerator>().GenerateAsync(ct);
    }

    private int Count(string text) => _log.Messages.Count(m => m.Contains(text));

    [Fact]
    public async Task After_one_run_the_index_is_released_and_the_next_refresh_is_full()
    {
        Seed(6);

        await RunGeneratorAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, _index.Current.Count);
        Assert.Equal(1, Count("Embedding index released: 6 entries"));
        Assert.Contains(_log.Messages, m => m.StartsWith("Embedding index refreshed (full)") && m.Contains("6 entries"));

        var again = await _index.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(6, again.Count);
        Assert.Contains(_log.Messages.Where(m => m.StartsWith("Embedding index refreshed")).Skip(1),
            m => m.StartsWith("Embedding index refreshed (full)") && m.Contains("6 entries"));
    }

    [Fact]
    public async Task With_two_leases_only_the_last_dispose_releases()
    {
        Seed(6);
        var first = _index.Acquire();
        var second = _index.Acquire();
        await _index.RefreshAsync(TestContext.Current.CancellationToken);

        await first.DisposeAsync();
        Assert.Equal(6, _index.Current.Count);
        Assert.Equal(1, Count("Embedding index kept: 1 other run(s) still using it"));
        Assert.Equal(0, Count("Embedding index released"));

        await second.DisposeAsync();
        Assert.Equal(0, _index.Current.Count);
        Assert.Equal(1, Count("Embedding index released"));
    }

    [Fact]
    public async Task Disposing_a_lease_twice_counts_once()
    {
        Seed(6);
        var first = _index.Acquire();
        var second = _index.Acquire();
        await _index.RefreshAsync(TestContext.Current.CancellationToken);

        await first.DisposeAsync();
        await first.DisposeAsync();

        Assert.Equal(6, _index.Current.Count);
        Assert.Equal(0, Count("Embedding index released"));
        await second.DisposeAsync();
        Assert.Equal(0, _index.Current.Count);
    }

    [Fact]
    public async Task A_failed_run_releases_the_index()
    {
        Seed(6);
        _faulty.ThrowAfterSave = true;

        await Assert.ThrowsAnyAsync<Exception>(() => RunGeneratorAsync(TestContext.Current.CancellationToken));

        _faulty.ThrowAfterSave = false;
        Assert.Equal(0, _index.Current.Count);
        Assert.Equal(1, Count("Embedding index released: 6 entries"));
    }

    [Fact]
    public async Task A_cancelled_run_releases_the_index()
    {
        Seed(6);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _faulty.CancelAfterSave = cts;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunGeneratorAsync(cts.Token));

        _faulty.CancelAfterSave = null;
        Assert.Equal(0, _index.Current.Count);
        Assert.Equal(1, Count("Embedding index released: 6 entries"));
    }

    [Fact]
    public async Task A_refresh_interrupted_during_the_page_reads_is_completed_by_the_next_one()
    {
        const int total = 1200;
        Seed(total);
        await using var lease = _index.Acquire();

        // Commands: count, newest, ids, page 1, page 2 (fails).
        _faulty.FailCommandNumber = 5;
        await Assert.ThrowsAnyAsync<Exception>(() => _index.RefreshAsync(TestContext.Current.CancellationToken));
        _faulty.FailCommandNumber = 0;

        var snapshot = await _index.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.Equal(total, snapshot.Count);
    }
}
