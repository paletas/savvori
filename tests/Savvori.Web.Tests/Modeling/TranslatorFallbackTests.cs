using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Savvori.Shared;
using Savvori.WebApi;
using Savvori.WebApi.Modeling;

namespace Savvori.Web.Tests.Modeling;

public sealed class TranslatorFallbackTests
{
    private const string FallbackId = "groq:openai/gpt-oss-120b";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TranslateItem[] Items = [new("Arroz Agulha", "Cigala", null)];

    /// <summary>A gateway whose primary model answers near-cap and whose fallback model translates one product.</summary>
    private static HttpResponseMessage Gateway(HttpRequestMessage request)
    {
        var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!body.Contains(FallbackId))
            return StubHttpHandler.Json(
                """{"error":{"type":"invalid_request_error","code":"provider_rejected_request","message":"Last error: Cloudflare neuron budget: this call may use up to 119 neurons and 103 are left under today's cap."}}""",
                HttpStatusCode.BadRequest);
        const string answer = """{"products":[{"index":0,"pt":["arroz"],"en":["rice"],"es":["arroz"],"fr":["riz"]}]}""";
        return StubHttpHandler.Json(JsonSerializer.Serialize(
            new { choices = new[] { new { message = new { role = "assistant", content = answer } } } }));
    }

    private sealed class Rig : IDisposable
    {
        public ManualTimeProvider Time { get; } = new();
        public ModelOptions Options { get; } = new() { TranslatorModel = "primary" };
        public StubHttpHandler Handler { get; } = new(Gateway);
        public ServiceProvider Services { get; }

        public Rig()
        {
            var dbName = $"Fallback_{Guid.NewGuid()}";
            var s = new ServiceCollection();
            s.AddDbContext<SavvoriDbContext>(o => o.UseInMemoryDatabase(dbName));
            Services = s.BuildServiceProvider();
            Options.Aliases.FallbackModel = FallbackId;
        }

        public FallbackPacer Pacer() =>
            new(Microsoft.Extensions.Options.Options.Create(Options), Time, Services.GetRequiredService<IServiceScopeFactory>());

        public FallbackProductTranslator Translator(bool withFallback = true) =>
            Build(Handler, Options, Time, Pacer(), withFallback);

        public void AddCalls(int count, string task, string model, DateTime at)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SavvoriDbContext>();
            for (var i = 0; i < count; i++)
                db.ModelCalls.Add(new ModelCall { Id = Guid.NewGuid(), At = at, Backend = "gateway", Task = task, Model = model });
            db.SaveChanges();
        }

        public List<string> Models => Handler.Requests
            .Select(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("model").GetString()!).ToList();

        public void Dispose() => Services.Dispose();
    }

    private static FallbackProductTranslator Build(
        StubHttpHandler handler, ModelOptions o, TimeProvider time, FallbackPacer pacer, bool withFallback = true)
    {
        var options = Microsoft.Extensions.Options.Options.Create(o);
        var throttle = new GatewayThrottle(options, time, (_, _) => Task.CompletedTask);
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://gateway.test/v1/") };
        GatewayProductTranslator Client(string? model = null, int? maxTokens = null) =>
            new(http, options, throttle, time, null, model, maxTokens);
        return new FallbackProductTranslator(
            Client(), withFallback ? Client(o.Aliases.FallbackModel, o.Aliases.FallbackMaxTokens) : null,
            new ModelCooldown(time), pacer, options, time);
    }

    private const string NearCapBody =
        """{"error":{"type":"invalid_request_error","code":"provider_rejected_request","message":"Last error: Cloudflare neuron budget: this call may use up to 119 neurons and 103 are left under today's cap."}}""";

    private const string SchemaRejectionBody =
        """{"error":{"message":"All routed providers rejected the request as invalid. Last error: Groq API error 400: invalid JSON schema for response_format: 'aliases': /properties/products/items: additionalProperties:false must be set on every object.","type":"invalid_request_error","code":"provider_rejected_request"}}""";

    private static HttpResponseMessage Answer(string content) => StubHttpHandler.Json(JsonSerializer.Serialize(
        new { choices = new[] { new { message = new { role = "assistant", content } } } }));

    /// <summary>A good answer for however many products the request lists.</summary>
    private static HttpResponseMessage Translated(string body)
    {
        using var request = JsonDocument.Parse(body);
        var count = request.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!.Split('\n').Length;
        return Answer(JsonSerializer.Serialize(new
        {
            products = Enumerable.Range(0, count).Select(i =>
                new { index = i, pt = new[] { "arroz" }, en = new[] { "rice" }, es = new[] { "arroz" }, fr = new[] { "riz" } })
        }));
    }

    private static HttpResponseMessage Failure(string mode) => mode switch
    {
        "rejected" => StubHttpHandler.Json(SchemaRejectionBody, HttpStatusCode.BadRequest),
        "unusable" => Answer("not json"),
        _ => StubHttpHandler.Json("""{"error":{"message":"down"}}""", HttpStatusCode.ServiceUnavailable)
    };

    /// <summary>
    /// 32 jobs from 10:00 UTC on a gateway whose primary is at the cap until midnight. <c>Fallback(n)</c> answers the
    /// n-th fallback call: a failure mode, or null for a good answer.
    /// </summary>
    private sealed class CapDay : IDisposable
    {
        public PipelineHost Host { get; }
        public List<(DateTime At, bool Fallback)> Calls { get; } = [];
        public DateTime Start { get; }
        public DateTime Midnight => Start.Date.AddDays(1);

        private CapDay(Func<int, string?> fallback)
        {
            ModelOptions? options = null;
            var handler = new StubHttpHandler(request =>
            {
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                var now = Host!.Time.GetUtcNow().UtcDateTime;
                var isFallback = body.Contains(FallbackId);
                Calls.Add((now, isFallback));
                if (isFallback)
                    return fallback(Calls.Count(c => c.Fallback)) is { } mode ? Failure(mode) : Translated(body);
                return now < Midnight ? StubHttpHandler.Json(NearCapBody, HttpStatusCode.BadRequest) : Translated(body);
            });
            Host = new PipelineHost(sp =>
            {
                var time = sp.GetRequiredService<TimeProvider>();
                var pacer = new FallbackPacer(Options.Create(options!), time, sp.GetRequiredService<IServiceScopeFactory>());
                return Build(handler, options!, time, pacer);
            });
            options = Host.Options;
            Host.Time.Advance(TimeSpan.FromHours(22)); // 10:00 UTC, before anything resolves the translator
            Start = Host.Time.GetUtcNow().UtcDateTime;
            Host.Options.TranslatorModel = "primary";
            Host.Options.BatchSize = 32;
            Host.Options.Queue.MaxDelaySeconds = 3600;
            Host.Options.Aliases.FallbackModel = FallbackId;
        }

        public static async Task<CapDay> StartAsync(Func<int, string?> fallback)
        {
            var day = new CapDay(fallback);
            for (var i = 0; i < 32; i++) day.Host.AddListed(day.Host.ChainA, $"Produto {i:000}");
            await day.Host.ScanAsyncAliases();
            return day;
        }

        public List<ModelJob> Jobs() =>
            Host.Query(db => db.ModelJobs.AsNoTracking().Where(j => j.Type == ModelJobType.Translate).ToList());

        /// <summary>One drain every 60 s up to <paramref name="end"/>; no run may cost a job or touch the breaker.</summary>
        public async Task DrainUntilAsync(DateTime end)
        {
            while (Host.Time.GetUtcNow().UtcDateTime <= end)
            {
                await Host.DrainAsync();
                Assert.All(Jobs(), j =>
                {
                    // A completed job keeps the count of the claim that completed it.
                    Assert.Equal(j.Status == ModelJobStatus.Done ? 1 : 0, j.Attempts);
                    Assert.NotEqual(ModelJobStatus.DeadLetter, j.Status);
                });
                Assert.True(Host.Breaker.IsClosed);
                Assert.Null(Host.Breaker.Snapshot().LastError);
                Host.Time.Advance(TimeSpan.FromSeconds(60));
            }
        }

        public void Dispose() => Host.Dispose();
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData("unusable")]
    [InlineData("unavailable")]
    public async Task CapDay_WithAFailingFallback_CostsNoAttempt_AndThePrimaryFinishesNextDay(string mode)
    {
        using var day = await CapDay.StartAsync(_ => mode);

        await day.DrainUntilAsync(day.Midnight.AddMinutes(-1));

        Assert.All(day.Jobs(), j => Assert.Equal(ModelJobStatus.Pending, j.Status));
        Assert.Single(day.Calls, c => !c.Fallback);
        var fallbackAt = day.Calls.Where(c => c.Fallback).Select(c => c.At).ToList();
        if (mode == "unavailable")
        {
            Assert.True(fallbackAt.Count > 1);
            Assert.All(fallbackAt.Zip(fallbackAt.Skip(1)), p => Assert.True(p.Second - p.First >= TimeSpan.FromMinutes(10)));
        }
        else
        {
            Assert.Single(fallbackAt);
            Assert.All(day.Jobs(), j => Assert.True(j.NextAttemptAt <= day.Midnight.AddMinutes(2)));
            await day.DrainUntilAsync(day.Midnight.AddMinutes(3));
            Assert.All(day.Jobs(), j => Assert.Equal(ModelJobStatus.Done, j.Status));
        }

        // An unavailable fallback defers with the routing back-off, so a job can be due up to an hour after the reset.
        await day.DrainUntilAsync(day.Midnight.AddMinutes(70));
        Assert.All(day.Jobs(), j => Assert.Equal(ModelJobStatus.Done, j.Status));
        Assert.DoesNotContain(day.Calls, c => c.Fallback && c.At >= day.Midnight);
    }

    [Fact]
    public async Task UnavailableFallback_IsLeftAloneForTenMinutes_ThenCompletesTheJobs()
    {
        using var day = await CapDay.StartAsync(n => n == 1 ? "unavailable" : null);

        await day.DrainUntilAsync(day.Start.AddHours(2));

        var fallbackAt = day.Calls.Where(c => c.Fallback).Select(c => c.At).ToList();
        Assert.True(fallbackAt[1] - fallbackAt[0] >= TimeSpan.FromMinutes(10));
        Assert.All(day.Jobs(), j => Assert.Equal(ModelJobStatus.Done, j.Status));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, typeof(ModelResponseException))]
    [InlineData(HttpStatusCode.ServiceUnavailable, typeof(ModelUnavailableException))]
    public async Task PrimaryError_PassesThroughUnchanged_AndTheFallbackIsNotCalled(HttpStatusCode status, Type error)
    {
        using var rig = new Rig();
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json(SchemaRejectionBody, status));
        var translator = Build(handler, rig.Options, rig.Time, rig.Pacer());

        await Assert.ThrowsAsync(error, () => translator.TranslateAsync(Items, Ct));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task NearCap_UsesTheFallback_AndLeavesThePrimaryAloneUntilTheCapResets()
    {
        using var rig = new Rig();
        var translator = rig.Translator();

        var first = await translator.TranslateAsync(Items, Ct);

        Assert.Equal(FallbackId, first[0].Model);
        Assert.Equal(["primary", FallbackId], rig.Models);
        Assert.Contains("\"max_tokens\":1500", rig.Handler.Requests[1].Body);

        rig.Time.Advance(TimeSpan.FromHours(12) + TimeSpan.FromMinutes(1)); // 00:01 UTC
        await translator.TranslateAsync(Items, Ct);
        Assert.Equal(["primary", FallbackId, FallbackId], rig.Models);

        rig.Time.Advance(TimeSpan.FromMinutes(1)); // 00:02 UTC
        await translator.TranslateAsync(Items, Ct);
        Assert.Equal(["primary", FallbackId, FallbackId, "primary", FallbackId], rig.Models);
    }

    [Fact]
    public async Task Cooldown_WithoutAFallback_DoesNotCallThePrimary()
    {
        using var rig = new Rig();
        var translator = rig.Translator(withFallback: false);
        await Assert.ThrowsAsync<ModelThrottledException>(() => translator.TranslateAsync(Items, Ct));

        rig.Time.Advance(TimeSpan.FromHours(1));
        var ex = await Assert.ThrowsAsync<ModelThrottledException>(() => translator.TranslateAsync(Items, Ct));

        Assert.Equal(ThrottleKind.Quota, ex.Kind);
        Assert.Equal(TimeSpan.FromHours(11) + TimeSpan.FromMinutes(2), ex.RetryAfter);
        Assert.Single(rig.Handler.Requests);
    }

    [Fact]
    public async Task FallbackOverItsMinuteCap_IsNotCalled()
    {
        using var rig = new Rig();
        var translator = rig.Translator();
        await translator.TranslateAsync(Items, Ct);

        var ex = await Assert.ThrowsAsync<ModelThrottledException>(() => translator.TranslateAsync(Items, Ct));

        Assert.Equal(ThrottleKind.Routing, ex.Kind);
        Assert.Equal(["primary", FallbackId], rig.Models);
    }

    [Fact]
    public void Pacer_RefusesTheThirdCallWithinAMinute_AtTwoPerMinute()
    {
        using var rig = new Rig();
        rig.Options.Aliases.FallbackMaxRequestsPerMinute = 2;
        var pacer = rig.Pacer();
        Assert.True(pacer.TryAcquire(out _, out _));
        rig.Time.Advance(TimeSpan.FromSeconds(30));
        Assert.True(pacer.TryAcquire(out _, out _));
        rig.Time.Advance(TimeSpan.FromSeconds(20));

        Assert.False(pacer.TryAcquire(out var wait, out var kind));
        Assert.Equal(ThrottleKind.Routing, kind);
        Assert.Equal(TimeSpan.FromSeconds(10), wait);

        rig.Time.Advance(wait);
        Assert.True(pacer.TryAcquire(out _, out _));
    }

    [Fact]
    public void Pacer_RefusesTheFourthCallOfTheDay_AndResetsAtMidnightUtc()
    {
        using var rig = new Rig();
        rig.Options.Aliases.FallbackMaxRequestsPerMinute = 100;
        rig.Options.Aliases.FallbackMaxRequestsPerDay = 3;
        var pacer = rig.Pacer();
        for (var i = 0; i < 3; i++) Assert.True(pacer.TryAcquire(out _, out _));

        Assert.False(pacer.TryAcquire(out var wait, out var kind));
        Assert.Equal(ThrottleKind.Quota, kind);
        Assert.Equal(TimeSpan.FromHours(12) + TimeSpan.FromMinutes(2), wait);

        rig.Time.Advance(wait);
        Assert.True(pacer.TryAcquire(out _, out _));
    }

    [Fact]
    public void Pacer_CountsTheCallsAlreadyRecordedToday()
    {
        using var rig = new Rig();
        rig.Options.Aliases.FallbackMaxRequestsPerDay = 3;
        var now = rig.Time.GetUtcNow().UtcDateTime;
        rig.AddCalls(3, "translate", "openai/gpt-oss-120b", now.AddHours(-1));

        Assert.False(rig.Pacer().TryAcquire(out _, out var kind));
        Assert.Equal(ThrottleKind.Quota, kind);
    }

    [Fact]
    public void Pacer_DoesNotCountOtherDaysTasksOrModels()
    {
        using var rig = new Rig();
        rig.Options.Aliases.FallbackMaxRequestsPerDay = 1;
        var now = rig.Time.GetUtcNow().UtcDateTime;
        rig.AddCalls(1, "translate", FallbackId, now.AddDays(-1));
        rig.AddCalls(1, "category", FallbackId, now);
        rig.AddCalls(1, "translate", "primary", now);

        Assert.True(rig.Pacer().TryAcquire(out _, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a fallback whose day is used up
    public async Task Drain_AtTheCap_NeverSpendsAttempts_NorDeadLetters(bool withCappedFallback)
    {
        var handler = new StubHttpHandler(Gateway);
        ModelOptions? options = null;
        using var h = new PipelineHost(sp =>
        {
            var time = sp.GetRequiredService<TimeProvider>();
            var pacer = new FallbackPacer(Options.Create(options!), time, sp.GetRequiredService<IServiceScopeFactory>());
            return Build(handler, options!, time, pacer, withCappedFallback);
        });
        options = h.Options;
        h.Options.Aliases.FallbackModel = FallbackId;
        h.Options.Aliases.FallbackMaxRequestsPerDay = 0;
        h.AddListed(h.ChainA, "Arroz Agulha Cigala");
        await h.ScanAsyncAliases();

        for (var i = 0; i < 20; i++)
        {
            await h.DrainAsync();
            var job = h.Query(db => db.ModelJobs.AsNoTracking().Single(j => j.Type == ModelJobType.Translate));
            Assert.Equal(ModelJobStatus.Pending, job.Status);
            Assert.Equal(0, job.Attempts);
            h.Time.Advance(job.NextAttemptAt - h.Time.GetUtcNow().UtcDateTime + TimeSpan.FromSeconds(1));
        }

        // Every run asks the primary: a capped fallback waits until 00:02 too, so it never wakes the job inside
        // the primary's cooldown. The capped fallback itself is never called.
        Assert.Equal(20, handler.Requests.Count);
        Assert.DoesNotContain(handler.Requests, r => r.Body.Contains(FallbackId));
        Assert.True(h.Breaker.IsClosed);
    }
}

internal static class PipelineHostAliasExtensions
{
    public static async Task ScanAsyncAliases(this PipelineHost host)
    {
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AliasScanner>().ScanAsync(TestContext.Current.CancellationToken);
    }
}
