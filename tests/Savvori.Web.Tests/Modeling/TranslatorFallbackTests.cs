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
        Assert.Equal(TimeSpan.FromHours(12), wait);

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

        // Every run asks the primary, except where the capped fallback's 00:00 reset wakes the job inside the
        // primary's cooldown (which ends at 00:02). The capped fallback itself is never called.
        Assert.Equal(withCappedFallback ? 10 : 20, handler.Requests.Count);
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
