using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Savvori.WebApi.Diagnostics;
using Savvori.WebApi.Modeling;

namespace Savvori.Web.Tests.Modeling;

public class ModelDiagnosticsTests
{
    private sealed record Entry(LogLevel Level, string Message, Exception? Error);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<Entry> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add(new(logLevel, formatter(state, exception), exception));
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private static IConfiguration Config(params (string, string)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Item1, v.Item2))).Build();

    [Fact]
    public void Tracker_logs_start_and_finish_and_counts_active_jobs()
    {
        var log = new CapturingLogger<ModelRunTracker>();
        var tracker = new ModelRunTracker(log);

        tracker.Started("matching");
        Assert.Equal(1, tracker.ActiveJobs);
        tracker.Finished("matching", TimeSpan.FromMilliseconds(1500), null);

        Assert.Equal(0, tracker.ActiveJobs);
        Assert.Equal("Model job matching started", log.Entries[0].Message);
        Assert.Equal(LogLevel.Information, log.Entries[1].Level);
        Assert.Equal("Model job matching finished in 1500 ms", log.Entries[1].Message);
    }

    [Fact]
    public void Tracker_logs_failure_as_error_with_exception()
    {
        var log = new CapturingLogger<ModelRunTracker>();
        var tracker = new ModelRunTracker(log);
        var boom = new InvalidOperationException("boom");

        tracker.Started("candidate-generation");
        tracker.Finished("candidate-generation", TimeSpan.FromSeconds(2), boom);

        Assert.Equal(0, tracker.ActiveJobs);
        var failed = log.Entries[1];
        Assert.Equal(LogLevel.Error, failed.Level);
        Assert.Equal("Model job candidate-generation failed after 2000 ms", failed.Message);
        Assert.Same(boom, failed.Error);
    }

    [Fact]
    public void Heartbeat_logs_only_while_a_job_is_active()
    {
        var tracker = new ModelRunTracker(NullLogger<ModelRunTracker>.Instance);
        var log = new CapturingLogger<ModelRuntimeHeartbeat>();
        using var heartbeat = new ModelRuntimeHeartbeat(tracker, Config(), log);

        Assert.False(heartbeat.TryBeat());
        Assert.Empty(log.Entries);

        tracker.Started("category-classifier");
        Assert.True(heartbeat.TryBeat());
        var line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.StartsWith("Runtime heartbeat: pool queue ", line.Message);
        Assert.EndsWith("active jobs 1", line.Message);
    }

    [Fact]
    public async Task Slow_request_is_logged_as_warning_with_path_only()
    {
        var time = new ManualTime();
        var log = new CapturingLogger<SlowRequestLoggingMiddleware>();
        var mw = new SlowRequestLoggingMiddleware(ctx => { time.Advance(TimeSpan.FromMilliseconds(2500)); ctx.Response.StatusCode = 200; return Task.CompletedTask; },
            log, Config(), time);
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/api/stores";
        ctx.Request.QueryString = new QueryString("?secret=1");

        await mw.InvokeAsync(ctx);

        var line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Equal("Slow request GET /api/stores answered 200 in 2500 ms", line.Message);
        Assert.DoesNotContain("secret", line.Message);
    }

    [Fact]
    public async Task Fast_request_is_not_logged_and_threshold_is_configurable()
    {
        var time = new ManualTime();
        var log = new CapturingLogger<SlowRequestLoggingMiddleware>();
        var mw = new SlowRequestLoggingMiddleware(ctx => { time.Advance(TimeSpan.FromMilliseconds(500)); return Task.CompletedTask; },
            log, Config(("Diagnostics:SlowRequestMs", "400")), time);
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = "/x";
        await mw.InvokeAsync(ctx);
        Assert.Single(log.Entries);

        log.Entries.Clear();
        var fast = new SlowRequestLoggingMiddleware(ctx2 => { time.Advance(TimeSpan.FromMilliseconds(500)); return Task.CompletedTask; },
            log, Config(), time);
        await fast.InvokeAsync(ctx);
        Assert.Empty(log.Entries);
    }
}
