using System.Collections.Concurrent;

namespace Savvori.WebApi.Modeling;

/// <summary>
/// Models that are not to be called for a while (a daily cap is used up), by model id. In memory only: a restart
/// costs one call to the capped model, which answers with the cap again.
/// </summary>
public sealed class ModelCooldown(TimeProvider time)
{
    private static readonly TimeSpan ResetMargin = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _until = new();

    public static DateTimeOffset NextUtcMidnight(DateTimeOffset now) => new(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);

    /// <summary>Time until a daily cap has reset: the next 00:00 UTC plus a margin for clock drift.</summary>
    public static TimeSpan UntilCapReset(DateTimeOffset now) => NextUtcMidnight(now) + ResetMargin - now;

    public void Set(string model, DateTimeOffset until) => _until[model] = until;

    /// <summary>How long the model is still cooling down; null when it can be called.</summary>
    public TimeSpan? Remaining(string model)
    {
        if (!_until.TryGetValue(model, out var until)) return null;
        var left = until - time.GetUtcNow();
        return left > TimeSpan.Zero ? left : null;
    }
}
