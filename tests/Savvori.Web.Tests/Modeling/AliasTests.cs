using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Savvori.Shared;
using Savvori.WebApi;
using Savvori.WebApi.Modeling;

namespace Savvori.Web.Tests.Modeling;

public sealed class AliasTests : IDisposable
{
    private readonly PipelineHost _h = new();
    public void Dispose() => _h.Dispose();

    private Guid AddProduct(string name, string? brand = null, bool active = true)
    {
        var (sp, canonical) = _h.AddListed(_h.ChainA, name, brand, active ? 1 : null);
        if (!active) _h.With(db => db.StoreProducts.Single(x => x.Id == sp).IsActive = false);
        return canonical;
    }

    private async Task<(int Products, int Todo, int Enqueued)> ScanAsync()
    {
        using var scope = _h.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AliasScanner>().ScanAsync(TestContext.Current.CancellationToken);
    }

    private List<Guid> QueuedSubjects() =>
        _h.Query(db => db.ModelJobs.Where(j => j.Status == ModelJobStatus.Pending).Select(j => j.SubjectId).ToList());

    private List<ProductSearchAlias> Aliases(Guid productId) =>
        _h.Query(db => db.ProductSearchAliases.AsNoTracking().Where(a => a.ProductId == productId).ToList());

    [Fact]
    public async Task ScanAndDrain_StoreOneRowPerLanguage_WithFoldedSearchText()
    {
        var arroz = AddProduct("Arroz Agulha Cigala", "Cigala");
        _h.Translator.Answers["Arroz Agulha Cigala"] = new()
        {
            ["pt"] = ["Arroz", "arroz agulha"], ["en"] = ["Rice", "long grain rice"],
            ["es"] = ["Arroz"], ["fr"] = ["Riz", "riz à grain long"]
        };

        Assert.Equal(1, (await ScanAsync()).Enqueued);
        await _h.DrainAsync();

        var rows = Aliases(arroz).ToDictionary(a => a.Language);
        Assert.Equal(4, rows.Count);
        Assert.Equal("Rice", rows["en"].Name);
        Assert.Equal("Rice, long grain rice", rows["en"].Keywords);
        Assert.Equal("rice long grain rice", rows["en"].SearchText);
        Assert.Equal("riz riz a grain long", rows["fr"].SearchText); // accent-free, like the search term
        Assert.All(rows.Values, r =>
        {
            Assert.Equal("model", r.Source);
            Assert.Equal("fake-translator", r.ModelName);
            Assert.False(string.IsNullOrEmpty(r.InputHash));
        });
    }

    [Fact]
    public async Task Scan_QueuesNothing_OnceDone_AndRequeuesWhenTheNameChanges()
    {
        var id = AddProduct("Leite Mimosa");
        await ScanAsync();
        await _h.DrainAsync();

        Assert.Equal(0, (await ScanAsync()).Enqueued);

        _h.With(db => db.Products.Single(p => p.Id == id).Name = "Leite Mimosa Magro");
        Assert.Equal(1, (await ScanAsync()).Enqueued);
    }

    [Fact]
    public async Task Scan_IgnoresProductsWithoutAnActiveListing()
    {
        AddProduct("Produto Descontinuado", active: false);
        var scan = await ScanAsync();
        Assert.Equal(0, scan.Products);
        Assert.Equal(0, scan.Enqueued);
    }

    [Fact]
    public async Task Handler_SkipsObsoleteJobs_WhenTheProductChangedSinceQueueing()
    {
        var id = AddProduct("Leite Mimosa");
        await ScanAsync();
        _h.With(db => db.Products.Single(p => p.Id == id).Name = "Leite Mimosa Magro"); // job hash is now stale

        await _h.DrainAsync();

        Assert.Equal(0, _h.Translator.Calls);
        Assert.Empty(Aliases(id));
        Assert.All(_h.Query(db => db.ModelJobs.ToList()), j => Assert.Equal(ModelJobStatus.Done, j.Status));
    }

    [Fact]
    public async Task Handler_NeverOverwritesAManualRow_ButFillsTheOtherLanguages()
    {
        var id = AddProduct("Arroz Agulha Cigala");
        _h.With(db => db.ProductSearchAliases.Add(new ProductSearchAlias
        {
            ProductId = id, Language = "en", Name = "Pilaf base", Keywords = "pilaf base", SearchText = "pilaf base",
            Source = "manual", CreatedAt = DateTime.UtcNow
        }));
        _h.Translator.Answers["Arroz Agulha Cigala"] = new() { ["en"] = ["Rice"], ["fr"] = ["Riz"] };

        await ScanAsync();
        await _h.DrainAsync();

        var rows = Aliases(id).ToDictionary(a => a.Language);
        Assert.Equal("manual", rows["en"].Source);
        Assert.Equal("pilaf base", rows["en"].SearchText);
        Assert.Equal("riz", rows["fr"].SearchText);
        Assert.Equal("model", rows["fr"].Source);
    }

    [Fact]
    public async Task Scan_SkipsAProductCorrectedInEveryLanguage()
    {
        var id = AddProduct("Arroz Agulha Cigala");
        _h.With(db =>
        {
            foreach (var lang in ProductTranslation.Languages)
                db.ProductSearchAliases.Add(new ProductSearchAlias
                    { ProductId = id, Language = lang, Source = "manual", CreatedAt = DateTime.UtcNow });
        });

        Assert.Equal(0, (await ScanAsync()).Enqueued);
    }

    [Fact]
    public async Task Scan_RequeuesAProductWhoseAliasWasReset()
    {
        var id = AddProduct("Arroz Agulha Cigala");
        await ScanAsync();
        await _h.DrainAsync();
        Assert.Equal(0, (await ScanAsync()).Enqueued);

        // What DELETE /aliases/{language} does: drop the row and mark the product's other model rows out of date.
        _h.With(db =>
        {
            db.ProductSearchAliases.RemoveRange(db.ProductSearchAliases.Where(a => a.ProductId == id && a.Language == "en"));
            foreach (var a in db.ProductSearchAliases.Where(a => a.ProductId == id)) a.InputHash = null;
        });

        Assert.Equal(1, (await ScanAsync()).Enqueued);
    }

    [Fact]
    public async Task Handler_BatchesSeveralProductsPerRequest()
    {
        _h.Options.Aliases.ProductsPerRequest = 3;
        for (var i = 0; i < 4; i++) AddProduct($"Produto {i}"); // the drain claims 4 jobs (BatchSize) per chunk

        await ScanAsync();
        await _h.DrainAsync();

        Assert.Equal([3, 1], _h.Translator.BatchSizes); // 4 products, 3 per request: 2 requests, not 4
    }

    [Fact]
    public async Task Scan_IsCappedPerRun()
    {
        _h.Options.Aliases.MaxJobsPerScan = 2;
        for (var i = 0; i < 5; i++) AddProduct($"Produto {i}");

        var scan = await ScanAsync();

        Assert.Equal(5, scan.Todo);
        Assert.Equal(2, scan.Enqueued);
    }

    [Fact]
    public async Task Scan_SkipsDeadLetteredProducts_InsteadOfStallingOnThem()
    {
        _h.Options.Aliases.MaxJobsPerScan = 2;
        var ids = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            ids.Add(AddProduct($"Produto {i}"));
            _h.Time.Advance(TimeSpan.FromMinutes(1));
        }
        var now = _h.Time.GetUtcNow().UtcDateTime;
        _h.With(db =>
        {
            foreach (var i in new[] { 0, 1, 4, 5 })
                db.ModelJobs.Add(new ModelJob
                {
                    Id = Guid.NewGuid(), Type = ModelJobType.Translate, SubjectId = ids[i],
                    PayloadHash = AliasInputs.Hash($"Produto {i}", null, null), Status = ModelJobStatus.DeadLetter,
                    Attempts = 3, CreatedAt = now, UpdatedAt = now, NextAttemptAt = now
                });
        });

        var scan = await ScanAsync();

        Assert.Equal(2, scan.Enqueued);
        Assert.Equal(new[] { ids[2], ids[3] }.Order(), QueuedSubjects().Order());
    }

    [Fact]
    public async Task Scan_QueuesTheNewestProductsFirst()
    {
        _h.Options.Aliases.MaxJobsPerScan = 1;
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            ids.Add(AddProduct($"Produto {i}"));
            _h.Time.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Equal(1, (await ScanAsync()).Enqueued);

        Assert.Equal([ids[2]], QueuedSubjects());
    }

    [Fact]
    public async Task Scan_StopsAtTheDailyLimit_AndResetsAtMidnightUtc()
    {
        _h.Options.Aliases.MaxJobsPerScan = 2;
        _h.Options.Aliases.MaxJobsPerDay = 3;
        for (var i = 0; i < 10; i++) AddProduct($"Produto {i}");

        Assert.Equal(2, (await ScanAsync()).Enqueued);
        Assert.Equal(1, (await ScanAsync()).Enqueued);
        Assert.Equal(0, (await ScanAsync()).Enqueued);

        _h.Time.Advance(TimeSpan.FromHours(12)); // the clock starts at 12:00 UTC
        Assert.Equal(2, (await ScanAsync()).Enqueued);
    }

    [Fact]
    public async Task Scan_NeverQueuesARequeuedJobTwice_AndDoesNotCountItToday()
    {
        var dead = AddProduct("Produto Antigo");
        var other = AddProduct("Produto Novo");
        var died = _h.Time.GetUtcNow().UtcDateTime.AddDays(-10);
        _h.With(db => db.ModelJobs.Add(new ModelJob
        {
            Id = Guid.NewGuid(), Type = ModelJobType.Translate, SubjectId = dead,
            PayloadHash = AliasInputs.Hash("Produto Antigo", null, null), Status = ModelJobStatus.DeadLetter,
            Attempts = 3, CreatedAt = died, UpdatedAt = died, NextAttemptAt = died
        }));
        using (var scope = _h.Services.CreateScope())
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<ModelJobQueue>().RequeueDeadLettersAsync(
                ModelJobType.Translate, died.AddDays(1), 10, TestContext.Current.CancellationToken));
        _h.Options.Aliases.MaxJobsPerDay = 1;

        Assert.Equal(1, (await ScanAsync()).Enqueued);

        Assert.Equal(new[] { dead, other }.Order(), QueuedSubjects().Order());
    }

    [Fact]
    public async Task Scan_PutsRenamedProductsBeforeTheBacklog()
    {
        var renamed = AddProduct("Leite Mimosa");
        await ScanAsync();
        await _h.DrainAsync();
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        for (var i = 0; i < 3; i++) AddProduct($"Produto {i}");
        _h.With(db => db.Products.Single(p => p.Id == renamed).Name = "Leite Mimosa Magro");
        _h.Options.Aliases.MaxJobsPerScan = 1;

        Assert.Equal(1, (await ScanAsync()).Enqueued);

        Assert.Equal([renamed], QueuedSubjects());
    }

    [Fact]
    public async Task ABadModelAnswer_StoresNothing_AndKeepsTheBreakerClosed()
    {
        var id = AddProduct("Arroz Agulha Cigala");
        await ScanAsync();
        _h.Faults.GoDown(FaultMode.BadResponse);

        await _h.DrainAsync();

        Assert.Empty(Aliases(id));
        Assert.True(_h.Breaker.IsClosed); // reachable but bad is not an outage
        Assert.Contains(_h.Query(db => db.ModelJobs.ToList()), j => j.Status != ModelJobStatus.Done);
    }

    [Fact]
    public void RealModelServiceRegistration_ResolvesTheAliasScannerAndTranslateHandler()
    {
        // The other tests build their own container; this one uses the registration the app really runs,
        // because a missing line there only shows up as a Quartz job failing in production.
        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<SavvoriDbContext>(o => o.UseInMemoryDatabase($"Reg_{Guid.NewGuid()}"));
        services.AddModelServices(config);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = false });
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<AliasScanner>());
        Assert.Contains(scope.ServiceProvider.GetServices<IModelJobHandler>(), h => h.Type == ModelJobType.Translate);
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IProductTranslator>());
    }

    [Fact]
    public void Clean_TrimsDedupesByFoldedFormAndCaps()
    {
        var cleaned = AliasInputs.Clean([" Rice ", "rice", "RÍCE", "", "  ", new string('x', 60), "a", "b", "c", "d", "e"]);
        Assert.Equal(["Rice", "a", "b", "c", "d"], cleaned);
    }

    [Fact]
    public void Parse_RequiresOneEntryPerIndex()
    {
        var ok = ProductTranslation.Parse(
            """{"products":[{"index":1,"pt":[],"en":["milk"],"es":[],"fr":[]},{"index":0,"pt":["arroz"],"en":[],"es":[],"fr":[]}]}""", 2);
        Assert.Equal(["arroz"], ok[0].Keywords["pt"]);
        Assert.Equal(["milk"], ok[1].Keywords["en"]);

        Assert.Throws<ModelResponseException>(() => ProductTranslation.Parse("""{"products":[]}""", 1));
        Assert.Throws<ModelResponseException>(() => ProductTranslation.Parse("not json", 1));
        Assert.Throws<ModelResponseException>(() => ProductTranslation.Parse(
            """{"products":[{"index":0,"pt":[]},{"index":0,"pt":[]}]}""", 2)); // duplicate index
    }
}
