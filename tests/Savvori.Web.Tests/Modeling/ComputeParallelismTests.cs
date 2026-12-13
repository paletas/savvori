using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Savvori.Shared;
using Savvori.WebApi;
using Savvori.WebApi.Modeling;

namespace Savvori.Web.Tests.Modeling;

/// <summary>The cosine loops give the same output at any thread count and block size, and saving is atomic.</summary>
public sealed class ComputeParallelismTests
{
    private static float[] V(double deg)
    {
        var r = deg * Math.PI / 180;
        return [(float)Math.Cos(r), (float)Math.Sin(r), 0f, 0f];
    }

    private static readonly Guid CatX = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid CatY = Guid.Parse("00000000-0000-0000-0000-0000000000a2");

    // ---- candidate generation ---------------------------------------------------------------------

    private static async Task<(CandidateRunResult Run, List<(string A, string B, double Cosine)> Pairs)> CandidatesAsync(
        int parallelism, int blockSize)
    {
        using var h = new PipelineHost();
        h.Options.Compute.MaxParallelism = parallelism;
        h.Options.Compute.BlockSize = blockSize;
        var chains = new[] { h.ChainA, h.ChainB, h.ChainC };
        for (var i = 0; i < 12; i++)
        {
            var sp = h.AddProduct(chains[i % 3], $"Produto {i:00}", "Marca", 1, ProductUnit.L);
            h.SetEmbedding(sp, V(i * 4));
        }

        var run = await h.GenerateAsync();
        var names = h.Query(db => db.StoreProducts.AsNoTracking().ToDictionary(s => s.Id, s => s.Name));
        var pairs = h.Query(db => db.MatchCandidates.AsNoTracking().ToList())
            .Select(c => (A: names[c.StoreProductAId], B: names[c.StoreProductBId], c.Cosine))
            .Select(p => string.CompareOrdinal(p.A, p.B) <= 0 ? p : (A: p.B, B: p.A, p.Cosine))
            .OrderBy(p => p.A, StringComparer.Ordinal).ThenBy(p => p.B, StringComparer.Ordinal).ToList();
        return (run, pairs);
    }

    [Fact]
    public async Task CandidateGeneration_GivesTheSameResultAtAnyThreadCountAndBlockSize()
    {
        var one = await CandidatesAsync(1, 512);
        var four = await CandidatesAsync(4, 3);

        Assert.True(one.Run.Added > 0);
        Assert.Equal(one.Run, four.Run);
        Assert.Equal(one.Pairs, four.Pairs);
    }

    // ---- classifier -------------------------------------------------------------------------------

    private static async Task<(ClassifierRunResult Run, List<(string Name, Guid? Suggested, double Confidence, string Status)> Suggestions)>
        ClassifyAsync(int parallelism)
    {
        using var h = new PipelineHost();
        h.Options.Compute.MaxParallelism = parallelism;
        h.With(db =>
        {
            db.ProductCategories.Add(new ProductCategory { Id = CatX, Name = "Leite", Slug = "leite" });
            db.ProductCategories.Add(new ProductCategory { Id = CatY, Name = "Sumos", Slug = "sumos" });
        });
        for (var i = 0; i < 6; i++) Add(h, h.ChainA, $"Leite {i}", 0 + i, CatX, null);
        for (var i = 0; i < 6; i++) Add(h, h.ChainB, $"Sumo {i}", 90 + i, CatY, null);
        for (var i = 0; i < 4; i++) Add(h, h.ChainC, $"Novo leite {i}", 2 + i, null, i < 2 ? "Laticinios" : null);
        for (var i = 0; i < 4; i++) Add(h, h.ChainC, $"Novo sumo {i}", 92 + i, null, null);

        using var scope = h.Services.CreateScope();
        var run = await scope.ServiceProvider.GetRequiredService<CategoryClassifier>().RunAsync(TestContext.Current.CancellationToken);
        var names = h.Query(db => db.Products.AsNoTracking().ToDictionary(p => p.Id, p => p.Name));
        var sugg = h.Query(db => db.CategorySuggestions.AsNoTracking().ToList())
            .Select(s => (names[s.ProductId], (Guid?)s.SuggestedCategoryId, s.Confidence, s.Status.ToString()))
            .OrderBy(s => s.Item1, StringComparer.Ordinal).ToList();
        return (run, sugg);
    }

    private static void Add(PipelineHost h, Guid chain, string name, double deg, Guid? category, string? raw)
    {
        var (sp, canonical) = h.AddListed(chain, name);
        h.With(db =>
        {
            var p = db.Products.Single(x => x.Id == canonical);
            p.CategoryId = category;
            p.Category = raw;
        });
        h.SetEmbedding(sp, V(deg));
    }

    [Fact]
    public async Task Classifier_GivesTheSameResultAtAnyThreadCount()
    {
        var one = await ClassifyAsync(1);
        var four = await ClassifyAsync(4);

        Assert.Null(one.Run.SkippedReason);
        Assert.NotEmpty(one.Suggestions);
        Assert.Equal(one.Run, four.Run);
        Assert.Equal(one.Suggestions, four.Suggestions);
    }

    // ---- options ----------------------------------------------------------------------------------

    [Fact]
    public async Task MaxParallelism_IsHonoured()
    {
        var o = new ModelOptions { Compute = { MaxParallelism = 2 } };
        int active = 0, max = 0;

        await BoundedParallel.ForAsync(0, 40, o.Compute.EffectiveParallelism, _ =>
        {
            var now = Interlocked.Increment(ref active);
            int seen;
            while (now > (seen = Volatile.Read(ref max)) && Interlocked.CompareExchange(ref max, now, seen) != seen) { }
            Thread.Sleep(2);
            Interlocked.Decrement(ref active);
        }, TestContext.Current.CancellationToken);

        Assert.InRange(max, 1, 2);
    }

    // ---- atomic save (needs a relational provider for the transaction) -----------------------------

    private sealed class CancelAfterFirstSave : SaveChangesInterceptor
    {
        public CancellationTokenSource? Cts;
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
        {
            Cts?.Cancel();
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task CandidateSave_FailingMidway_LeavesTheStoredCandidatesUnchanged()
    {
        using var keeper = new SqliteConnection($"Data Source=file:Atomic_{Guid.NewGuid():N}?mode=memory&cache=shared");
        keeper.Open();
        var interceptor = new CancelAfterFirstSave();
        var options = new ModelOptions
        {
            Enabled = true, EmbeddingModel = "fake-embed",
            Compute = { MaxParallelism = 1, SaveBatchSize = 1 }
        };
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSingleton<TimeProvider>(TimeProvider.System);
        s.AddSingleton(Options.Create(options));
        s.AddDbContext<SavvoriDbContext>(o => o.UseSqlite(keeper.ConnectionString).AddInterceptors(interceptor));
        s.AddSingleton<EmbeddingIndex>();
        s.AddScoped<CandidateGenerator>();
        using var sp = s.BuildServiceProvider();

        var chainA = Guid.NewGuid();
        var chainB = Guid.NewGuid();
        Guid staleId;
        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SavvoriDbContext>();
            db.Database.EnsureCreated();
            foreach (var (id, slug) in new[] { (chainA, "a"), (chainB, "b") })
                db.StoreChains.Add(new StoreChain { Id = id, Name = slug, Slug = slug, BaseUrl = "https://x.test", IsActive = true });
            var ids = new List<Guid>();
            // Two pairs that qualify (new candidates) and one far-apart pair carrying a stale proposal.
            foreach (var (chain, name, deg) in new[]
            {
                (chainA, "A1", 0.0), (chainB, "B1", 5.0), (chainA, "A2", 40.0), (chainB, "B2", 45.0),
                (chainA, "S1", 120.0), (chainB, "S2", 200.0)
            })
            {
                var id = Guid.NewGuid();
                ids.Add(id);
                db.StoreProducts.Add(new StoreProduct
                {
                    Id = id, StoreChainId = chain, ExternalId = id.ToString("N"), Name = name, Brand = "Marca",
                    SizeValue = 1, Unit = ProductUnit.L, IsActive = true,
                    FirstSeen = DateTime.UtcNow, LastScraped = DateTime.UtcNow
                });
                db.StoreProductEmbeddings.Add(new StoreProductEmbedding
                {
                    StoreProductId = id, Vector = VectorCodec.ToBytes(V(deg)), ModelName = "fake-embed", ModelDigest = "digest-1",
                    Dimension = 4, EmbeddedAt = DateTime.UtcNow, InputTextHash = name
                });
            }
            staleId = Guid.NewGuid();
            var (x, y) = ids[4].CompareTo(ids[5]) < 0 ? (ids[4], ids[5]) : (ids[5], ids[4]);
            db.MatchCandidates.Add(new MatchCandidate
            {
                Id = staleId, StoreProductAId = x, StoreProductBId = y, Cosine = 0.9, SizeKnown = true,
                BrandCheck = CandidateBrandCheck.Ok, ModelName = "fake-embed", ModelDigest = "digest-1", CreatedAt = DateTime.UtcNow
            });
            db.SaveChanges();
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        interceptor.Cts = cts;
        using (var scope = sp.CreateScope())
        {
            var gen = scope.ServiceProvider.GetRequiredService<CandidateGenerator>();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gen.GenerateAsync(cts.Token));
        }
        interceptor.Cts = null;

        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SavvoriDbContext>();
            var stored = db.MatchCandidates.AsNoTracking().ToList();
            var only = Assert.Single(stored);
            Assert.Equal(staleId, only.Id);
        }
    }
}
