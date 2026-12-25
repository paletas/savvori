using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Savvori.WebApi.Modeling;

/// <summary>
/// Caps the calls to the translator's fallback model: a sliding 60 s window and a count per UTC day. The day count
/// is read from <c>ModelCalls</c> on first use, so a restart does not give the day's allowance again.
/// </summary>
public sealed class FallbackPacer(IOptions<ModelOptions> options, TimeProvider time, IServiceScopeFactory scopes)
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly Queue<DateTimeOffset> _recent = new();
    private DateTime? _day;
    private int _today;

    /// <summary>
    /// Takes one call slot. When refused, <paramref name="wait"/> says how long until one is free:
    /// Routing for a full minute window, Quota (until 00:02 UTC, when the primary is tried again) for a full day.
    /// </summary>
    public bool TryAcquire(out TimeSpan wait, out ThrottleKind kind)
    {
        var aliases = options.Value.Aliases;
        lock (_gate)
        {
            var now = time.GetUtcNow();
            var today = now.UtcDateTime.Date;
            if (_day is null) _today = CountCalls(today, aliases.FallbackModel);
            else if (_day != today) _today = 0;
            _day = today;

            if (_today >= aliases.FallbackMaxRequestsPerDay)
            {
                (wait, kind) = (ModelCooldown.UntilCapReset(now), ThrottleKind.Quota);
                return false;
            }

            while (_recent.TryPeek(out var oldest) && now - oldest >= Window) _recent.Dequeue();
            if (_recent.Count >= aliases.FallbackMaxRequestsPerMinute)
            {
                (wait, kind) = (_recent.TryPeek(out var first) ? first + Window - now : Window, ThrottleKind.Routing);
                return false;
            }

            _recent.Enqueue(now);
            _today++;
            (wait, kind) = (TimeSpan.Zero, ThrottleKind.Routing);
            return true;
        }
    }

    private int CountCalls(DateTime since, string model)
    {
        // Recorded model names may carry the provider prefix or not.
        var name = model.StartsWith("groq:", StringComparison.Ordinal) ? model["groq:".Length..] : model;
        using var scope = scopes.CreateScope();
        return scope.ServiceProvider.GetRequiredService<SavvoriDbContext>().ModelCalls
            .Count(c => c.At >= since && c.Task == "translate" && c.Model.Contains(name));
    }
}
