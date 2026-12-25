using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Savvori.Shared;
using Savvori.WebApi;
using Savvori.WebApi.Modeling;

namespace Savvori.Web.Tests.Modeling;

/// <summary>A translate group stopped part-way resumes with only the products that are not stored yet.</summary>
public sealed class TranslateResumeTests
{
    private const string FallbackId = "groq:openai/gpt-oss-120b";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Records the product names of every call it answers; <paramref name="fail"/> may refuse the n-th call.</summary>
    private sealed class RecordingTranslator(Func<int, Exception?>? fail = null) : IProductTranslator
    {
        private readonly FakeProductTranslator _inner = new();
        private int _calls;

        public List<string[]> Answered { get; } = [];

        public async Task<IReadOnlyList<TranslateResult>> TranslateAsync(
            IReadOnlyList<TranslateItem> items, CancellationToken ct = default)
        {
            if (fail?.Invoke(++_calls) is { } error) throw error;
            Answered.Add(items.Select(i => i.Name).ToArray());
            return await _inner.TranslateAsync(items, ct);
        }
    }

    private static PipelineHost Host(IProductTranslator translator, int products)
    {
        var h = new PipelineHost(_ => translator);
        h.Options.BatchSize = 32;
        h.Options.Aliases.ProductsPerRequest = 8;
        for (var i = 0; i < products; i++) h.AddListed(h.ChainA, $"Produto {i:000}");
        return h;
    }

    private static List<ModelJob> Jobs(PipelineHost h) =>
        h.Query(db => db.ModelJobs.AsNoTracking().Where(j => j.Type == ModelJobType.Translate).ToList());

    private static int StoredProducts(PipelineHost h) =>
        h.Query(db => db.ProductSearchAliases.Select(a => a.ProductId).Distinct().Count());

    private static void AssertNoProductSentTwice(IEnumerable<string[]> answered)
    {
        var names = answered.SelectMany(n => n).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
    }

    private static void AddRows(PipelineHost h, Guid product, string? hash, string source, params string[] languages) =>
        h.With(db => db.ProductSearchAliases.AddRange(languages.Select(l => new ProductSearchAlias
        {
            ProductId = product, Language = l, Source = source, InputHash = hash, CreatedAt = h.Time.GetUtcNow().UtcDateTime
        })));

    [Fact]
    public async Task ThrottledOnTheThirdCall_ResumesWithOnlyTheMissingProducts()
    {
        var translator = new RecordingTranslator(call => call == 3
            ? new ModelThrottledException(TimeSpan.FromSeconds(60), ThrottleKind.Routing, "slow down")
            : null);
        using var h = Host(translator, 32);
        await h.ScanAsyncAliases();

        await h.DrainAsync();

        Assert.Equal(16, StoredProducts(h));
        var jobs = Jobs(h);
        Assert.Equal(32, jobs.Count);
        Assert.All(jobs, j =>
        {
            Assert.Equal(ModelJobStatus.Pending, j.Status);
            Assert.Equal(0, j.Attempts);
        });

        h.Time.Advance(jobs.Max(j => j.NextAttemptAt) - h.Time.GetUtcNow().UtcDateTime + TimeSpan.FromSeconds(1));
        await h.DrainAsync();

        Assert.All(Jobs(h), j => Assert.Equal(ModelJobStatus.Done, j.Status));
        Assert.Equal(4, translator.Answered.Count);
        AssertNoProductSentTwice(translator.Answered);
    }

    [Fact]
    public async Task CrashBetweenStoringAndCompleting_CompletesWithoutACall()
    {
        var translator = new RecordingTranslator();
        using var h = Host(translator, 32);
        await h.ScanAsyncAliases();
        foreach (var job in Jobs(h))
            AddRows(h, job.SubjectId, job.PayloadHash, AliasInputs.ModelSource, ProductTranslation.Languages);
        h.With(db =>
        {
            foreach (var job in db.ModelJobs)
            {
                job.Status = ModelJobStatus.Running;
                job.Attempts = 1;
                job.LeaseExpiresAt = h.Time.GetUtcNow().UtcDateTime.AddSeconds(-1);
            }
        });

        await h.DrainAsync();

        Assert.Empty(translator.Answered);
        var jobs = Jobs(h);
        Assert.Equal(32, jobs.Count);
        Assert.All(jobs, j => Assert.Equal(ModelJobStatus.Done, j.Status));
    }

    [Fact]
    public async Task OlderHashRowsAreTranslatedAgain_ManualPlusStoredIsSkipped()
    {
        var translator = new RecordingTranslator();
        using var h = Host(translator, 2);
        await h.ScanAsyncAliases();
        var byName = h.Query(db => db.Products.ToDictionary(p => p.Name, p => p.Id));
        var hashes = Jobs(h).ToDictionary(j => j.SubjectId, j => j.PayloadHash);
        var changed = byName["Produto 000"];
        var mixed = byName["Produto 001"];
        AddRows(h, changed, "older-hash", AliasInputs.ModelSource, ProductTranslation.Languages);
        AddRows(h, mixed, null, AliasInputs.ManualSource, "pt");
        AddRows(h, mixed, hashes[mixed], AliasInputs.ModelSource, "en", "es", "fr");

        await h.DrainAsync();

        Assert.Equal(["Produto 000"], Assert.Single(translator.Answered));
        Assert.All(Jobs(h), j => Assert.Equal(ModelJobStatus.Done, j.Status));
    }

    /// <summary>
    /// The gateway on a day with little Cloudflare left: on the first UTC day the primary model answers 10 calls, then
    /// the near-cap 400; from the next day it has no limit. The fallback model always answers. Thread safe, because
    /// two groups run in parallel.
    /// </summary>
    private sealed class CappedGateway(TimeProvider time) : HttpMessageHandler
    {
        public sealed record Call(DateTime At, bool Primary, bool Answered, string[] Names);

        private readonly object _gate = new();
        private readonly DateTime _cappedDay = time.GetUtcNow().UtcDateTime.Date;
        private int _primaryOnCappedDay;

        public List<Call> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var primary = body.RootElement.GetProperty("model").GetString() == "primary";
            var names = body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!
                .Split('\n').Select(line => line[(line.IndexOf(':') + 2)..line.IndexOf(" |", StringComparison.Ordinal)]).ToArray();

            var answered = true;
            lock (_gate)
            {
                var now = time.GetUtcNow().UtcDateTime;
                if (primary && now.Date == _cappedDay) answered = ++_primaryOnCappedDay <= 10;
                Calls.Add(new Call(now, primary, answered, names));
            }

            if (!answered)
                return StubHttpHandler.Json(
                    """{"error":{"type":"invalid_request_error","code":"provider_rejected_request","message":"Last error: Cloudflare neuron budget: this call may use up to 119 neurons and 103 are left under today's cap."}}""",
                    HttpStatusCode.BadRequest);

            var answer = JsonSerializer.Serialize(new
            {
                products = names.Select((_, i) => new { index = i, pt = new[] { "arroz" }, en = new[] { "rice" }, es = new[] { "arroz" }, fr = new[] { "riz" } })
            });
            return StubHttpHandler.Json(JsonSerializer.Serialize(
                new { choices = new[] { new { message = new { role = "assistant", content = answer } } } }));
        }
    }

    [Fact]
    public async Task FullCapDay_EveryCallStoresNewProducts()
    {
        ModelOptions? options = null;
        CappedGateway? gateway = null;
        using var h = new PipelineHost(sp =>
        {
            var time = sp.GetRequiredService<TimeProvider>();
            var o = Options.Create(options!);
            gateway = new CappedGateway(time);
            var throttle = new GatewayThrottle(o, time, (_, _) => Task.CompletedTask);
            var http = new HttpClient(gateway) { BaseAddress = new Uri("http://gateway.test/v1/") };
            return new FallbackProductTranslator(
                new GatewayProductTranslator(http, o, throttle, time),
                new GatewayProductTranslator(http, o, throttle, time, null, FallbackId, options!.Aliases.FallbackMaxTokens),
                new ModelCooldown(time),
                new FallbackPacer(o, time, sp.GetRequiredService<IServiceScopeFactory>()),
                o, time);
        });
        options = h.Options;
        h.Time.Advance(TimeSpan.FromHours(12)); // 00:00 UTC, before anything resolves the translator
        h.Options.TranslatorModel = "primary";
        h.Options.BatchSize = 32;
        h.Options.MaxConcurrency = 2;
        h.Options.Queue = new() { MaxAttempts = 8, BaseDelaySeconds = 30, MaxDelaySeconds = 3600, LeaseSeconds = 120, MaxBatchesPerRun = 50 };
        h.Options.Aliases.ProductsPerRequest = 8;
        h.Options.Aliases.FallbackModel = FallbackId;
        h.Options.Aliases.FallbackMaxRequestsPerMinute = 1;
        h.Options.Aliases.FallbackMaxRequestsPerDay = 15;
        for (var i = 0; i < 400; i++) h.AddListed(h.ChainA, $"Produto {i:000}");
        h.Options.Aliases.MaxJobsPerScan = 1000;
        h.Options.Aliases.MaxJobsPerDay = 1000;
        await h.ScanAsyncAliases();

        var day1 = h.Time.GetUtcNow().UtcDateTime;
        var day2 = day1.AddDays(1);
        (int Stored, List<ModelJob> Jobs)? endOfDay1 = null, beforeRequeue = null;
        while (h.Time.GetUtcNow().UtcDateTime < day1.AddHours(26))
        {
            if (h.Time.GetUtcNow().UtcDateTime == day2.AddMinutes(3)) beforeRequeue = (StoredProducts(h), Jobs(h));
            await h.DrainAsync();
            if (h.Time.GetUtcNow().UtcDateTime == day2.AddMinutes(-1)) endOfDay1 = (StoredProducts(h), Jobs(h));
            h.Time.Advance(TimeSpan.FromSeconds(60));
        }

        var calls = gateway!.Calls;
        var primaryDay1 = calls.Where(c => c.Primary && c.At < day2).ToList();
        Assert.Equal(10, primaryDay1.Count(c => c.Answered));
        var rejected = primaryDay1.Where(c => !c.Answered).ToList();
        Assert.InRange(rejected.Count, 1, 2);
        Assert.DoesNotContain(calls, c => c.Primary && c.At > rejected.Max(r => r.At) && c.At < day2.AddMinutes(2));
        Assert.Equal(15, calls.Count(c => !c.Primary && c.At < day2));
        Assert.DoesNotContain(calls, c => c.At >= day2 && c.At < day2.AddMinutes(2));

        // 10 primary and 15 fallback calls of 8 products. Jobs done by now is not asserted: never-tried jobs are
        // claimed first, so the paced calls spread over groups and a group completes only when all of it is stored.
        Assert.Equal(200, endOfDay1!.Value.Stored);
        Assert.All(endOfDay1.Value.Jobs.Where(j => j.Status == ModelJobStatus.Pending), j =>
        {
            Assert.Equal(0, j.Attempts);
            Assert.True(j.NextAttemptAt <= day2.AddMinutes(2), $"next attempt {j.NextAttemptAt:O}");
        });

        // Everything is done after the 00:02 run, before the 00:10 requeue, and stays done.
        foreach (var (stored, jobs) in new[] { beforeRequeue!.Value, (StoredProducts(h), Jobs(h)) })
        {
            Assert.Equal(400, jobs.Count(j => j.Status == ModelJobStatus.Done));
            Assert.DoesNotContain(jobs, j => j.Status is ModelJobStatus.Pending or ModelJobStatus.DeadLetter);
            Assert.Equal(400, stored);
        }

        AssertNoProductSentTwice(calls.Where(c => c.Answered).Select(c => c.Names));
    }

    [Fact]
    public async Task LongRateLimit_CoolsForItsRetryAfter_AndACappedFallbackWaitsForTheReset()
    {
        var time = new ManualTimeProvider(); // 12:00 UTC
        var retryAfter = TimeSpan.FromMinutes(15);
        var primaryCalls = 0;
        var primary = new RecordingTranslator(_ =>
        {
            primaryCalls++;
            return new ModelThrottledException(retryAfter, ThrottleKind.Routing, "rate_limit_exceeded");
        });
        var fallback = new RecordingTranslator();
        var options = Options.Create(new ModelOptions
        {
            TranslatorModel = "primary",
            Aliases = { FallbackModel = FallbackId, FallbackMaxRequestsPerMinute = 100, FallbackMaxRequestsPerDay = 4 }
        });
        using var services = new ServiceCollection()
            .AddDbContext<SavvoriDbContext>(o => o.UseInMemoryDatabase($"Resume_{Guid.NewGuid()}"))
            .BuildServiceProvider();
        var translator = new FallbackProductTranslator(primary, fallback, new ModelCooldown(time),
            new FallbackPacer(options, time, services.GetRequiredService<IServiceScopeFactory>()), options, time);
        TranslateItem[] items = [new("Arroz", null, null)];

        await translator.TranslateAsync(items, Ct);
        time.Advance(TimeSpan.FromMinutes(14));
        await translator.TranslateAsync(items, Ct);
        Assert.Equal(1, primaryCalls);

        time.Advance(TimeSpan.FromMinutes(1));
        retryAfter = TimeSpan.FromHours(24); // never past 00:02
        await translator.TranslateAsync(items, Ct);
        Assert.Equal(2, primaryCalls);

        time.Advance(TimeSpan.FromHours(11) + TimeSpan.FromMinutes(46)); // 00:01 UTC, the fallback's new day
        await translator.TranslateAsync(items, Ct);
        Assert.Equal(2, primaryCalls);
        time.Advance(TimeSpan.FromMinutes(1));
        await translator.TranslateAsync(items, Ct);
        Assert.Equal(3, primaryCalls);

        await translator.TranslateAsync(items, Ct);
        await translator.TranslateAsync(items, Ct);
        var ex = await Assert.ThrowsAsync<ModelThrottledException>(() => translator.TranslateAsync(items, Ct));
        Assert.Equal(ThrottleKind.Quota, ex.Kind);
        Assert.Equal(TimeSpan.FromDays(1), ex.RetryAfter); // 00:02 today to 00:02 tomorrow
    }
}
