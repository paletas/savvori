namespace Savvori.WebApi.Diagnostics;

/// <summary>
/// Logs a warning for every request that takes at least <c>Diagnostics:SlowRequestMs</c> (default 2000), so a
/// stalled API leaves a trace in the container log. Logs the path only: no query string, no headers.
/// </summary>
public sealed class SlowRequestLoggingMiddleware(
    RequestDelegate next, ILogger<SlowRequestLoggingMiddleware> logger, IConfiguration configuration, TimeProvider time)
{
    private readonly long _thresholdMs = Math.Max(1, configuration.GetValue("Diagnostics:SlowRequestMs", 2000));

    public async Task InvokeAsync(HttpContext context)
    {
        var start = time.GetTimestamp();
        try
        {
            await next(context);
        }
        finally
        {
            var elapsed = time.GetElapsedTime(start);
            if (elapsed.TotalMilliseconds >= _thresholdMs)
                logger.LogWarning("Slow request {Method} {Path} answered {StatusCode} in {DurationMs} ms",
                    context.Request.Method, context.Request.Path.Value, context.Response.StatusCode, (long)elapsed.TotalMilliseconds);
        }
    }
}
