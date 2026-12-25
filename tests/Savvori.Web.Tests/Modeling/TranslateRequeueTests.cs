using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Quartz;
using Savvori.Shared;
using Savvori.WebApi.Modeling;

namespace Savvori.Web.Tests.Modeling;

/// <summary>The daily requeue job, one test per branch. The queue method itself is in <see cref="ModelQueueTests"/>.</summary>
public sealed class TranslateRequeueTests : IDisposable
{
    private readonly ModelTestHost _host = new();
    private readonly ModelTelemetry _telemetry;
    private readonly List<(long Value, string Outcome)> _counted = [];
    private readonly MeterListener _listener = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private DateTime Now => _host.Time.GetUtcNow().UtcDateTime;

    public TranslateRequeueTests()
    {
        _telemetry = _host.Services.GetRequiredService<ModelTelemetry>();
        _host.Options.Requeue.TranslateDailyLimit = 3;
        _host.Options.Requeue.DeadBefore = Now.AddDays(-2);
        _listener.InstrumentPublished = (i, l) =>
        {
            if (i == _telemetry.Requeue) l.EnableMeasurementEvents(i);
        };
        _listener.SetMeasurementEventCallback<long>((_, value, tags, _) => _counted.Add((value, (string)tags[0].Value!)));
        _listener.Start();
    }

    public void Dispose()
    {
        _listener.Dispose();
        _host.Dispose();
    }

    private async Task Add(int count, ModelJobStatus status, TimeSpan age) =>
        await _host.WithDb(async (db, _) =>
        {
            for (var i = 0; i < count; i++)
                db.ModelJobs.Add(new ModelJob
                {
                    Id = Guid.NewGuid(), Type = ModelJobType.Translate, SubjectId = Guid.NewGuid(), PayloadHash = "h",
                    Status = status, Attempts = 3, CreatedAt = Now - age, UpdatedAt = Now - age, NextAttemptAt = Now - age
                });
            return await db.SaveChangesAsync(Ct);
        });

    private Task<int> CountOf(ModelJobStatus status) =>
        _host.WithDb((db, _) => db.ModelJobs.CountAsync(j => j.Status == status, Ct));

    private async Task RunAsync()
    {
        var context = Substitute.For<IJobExecutionContext>();
        context.CancellationToken.Returns(Ct);
        var job = new TranslateRequeueJob(Options.Create(_host.Options),
            _host.Services.GetRequiredService<IServiceScopeFactory>(), _telemetry, _host.Time,
            NullLogger<TranslateRequeueJob>.Instance);
        await job.Execute(context, Ct);
    }

    [Theory]
    [InlineData(false, 3, true)]
    [InlineData(true, 0, true)]
    [InlineData(true, 3, false)]
    public async Task Off_DoesNothing(bool enabled, int limit, bool hasCutoff)
    {
        await Add(2, ModelJobStatus.DeadLetter, TimeSpan.FromDays(10));
        _host.Options.Enabled = enabled;
        _host.Options.Requeue.TranslateDailyLimit = limit;
        if (!hasCutoff) _host.Options.Requeue.DeadBefore = null;

        await RunAsync();

        Assert.Equal(2, await CountOf(ModelJobStatus.DeadLetter));
        Assert.Empty(_counted);
    }

    [Fact]
    public async Task RecentDeadLetters_SkipTheDay()
    {
        await Add(2, ModelJobStatus.DeadLetter, TimeSpan.FromDays(10));
        await Add(6, ModelJobStatus.DeadLetter, TimeSpan.FromHours(1));

        await RunAsync();

        Assert.Equal(8, await CountOf(ModelJobStatus.DeadLetter));
        Assert.Equal([(1L, "skipped-recent")], _counted);
    }

    [Fact]
    public async Task AFullBacklog_SkipsTheDay()
    {
        await Add(2, ModelJobStatus.DeadLetter, TimeSpan.FromDays(10));
        await Add(3, ModelJobStatus.Pending, TimeSpan.FromHours(1));

        await RunAsync();

        Assert.Equal(2, await CountOf(ModelJobStatus.DeadLetter));
        Assert.Equal([(1L, "skipped-backlog")], _counted);
    }

    [Fact]
    public async Task Requeues_UpToTheDailyLimit()
    {
        await Add(5, ModelJobStatus.DeadLetter, TimeSpan.FromDays(10));
        await Add(5, ModelJobStatus.DeadLetter, TimeSpan.FromHours(1)); // at the limit of recent ones, past the cutoff

        await RunAsync();

        Assert.Equal(3, await CountOf(ModelJobStatus.Pending));
        Assert.Equal(7, await CountOf(ModelJobStatus.DeadLetter));
        Assert.Equal([(3L, "requeued")], _counted);
    }

    [Fact]
    public async Task NothingOldEnough_IsCountedAsNoneLeft()
    {
        await Add(2, ModelJobStatus.DeadLetter, TimeSpan.FromHours(30));

        await RunAsync();

        Assert.Equal(2, await CountOf(ModelJobStatus.DeadLetter));
        Assert.Equal([(1L, "none-left")], _counted);
    }
}
