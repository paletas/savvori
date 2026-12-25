using Microsoft.Extensions.Options;

namespace Savvori.WebApi.Modeling;

/// <summary>
/// The translator with a daily-cap fallback. A cap signal from the primary model (a Quota throttle) puts it in
/// cooldown until the cap has reset, a long Retry-After for that long (never past the reset); meanwhile the fallback model is used, paced by
/// <see cref="FallbackPacer"/>. Everything it refuses is a <see cref="ModelThrottledException"/>, so the queue
/// defers the job without spending an attempt. A failing fallback is also turned into one, so it never costs a job
/// or reaches the breaker: after a rejected or unusable answer it is off until the cap has reset, after an
/// unavailable one for 10 minutes. Errors from the primary pass through unchanged.
/// </summary>
public sealed class FallbackProductTranslator(
    IProductTranslator primary, IProductTranslator? fallback, ModelCooldown cooldown, FallbackPacer pacer,
    IOptions<ModelOptions> options, TimeProvider time,
    ILogger<FallbackProductTranslator>? logger = null) : IProductTranslator
{
    /// <summary>A throttle at least this long cools the primary down, instead of being a passing rate limit.
    /// An unavailable fallback is left alone for the same time.</summary>
    private static readonly TimeSpan CooldownMinRetryAfter = TimeSpan.FromMinutes(10);

    public async Task<IReadOnlyList<TranslateResult>> TranslateAsync(
        IReadOnlyList<TranslateItem> items, CancellationToken ct = default)
    {
        if (items.Count == 0) return [];
        var model = options.Value.TranslatorModel;
        if (cooldown.Remaining(model) is { } left)
        {
            if (fallback is null)
                throw new ModelThrottledException(left, ThrottleKind.Quota, "Translator primary in cap cooldown.");
        }
        else
        {
            try
            {
                return await primary.TranslateAsync(items, ct);
            }
            catch (ModelThrottledException ex) when (ex.Kind == ThrottleKind.Quota || ex.RetryAfter >= CooldownMinRetryAfter)
            {
                var now = time.GetUtcNow();
                var untilReset = ModelCooldown.UntilCapReset(now);
                var length = ex.Kind == ThrottleKind.Quota || ex.RetryAfter > untilReset ? untilReset : ex.RetryAfter;
                cooldown.Set(model, now + length);
                if (fallback is null) throw;
            }
        }

        var fb = options.Value.Aliases.FallbackModel;
        var primaryLeft = cooldown.Remaining(model) ?? ModelCooldown.UntilCapReset(time.GetUtcNow());
        if (cooldown.Remaining(fb) is { } fbLeft)
        {
            // Wait for whichever comes back first.
            var primaryFirst = fbLeft >= primaryLeft;
            throw new ModelThrottledException(primaryFirst ? primaryLeft : fbLeft,
                primaryFirst ? ThrottleKind.Quota : ThrottleKind.Routing, "Translator fallback off.");
        }

        if (!pacer.TryAcquire(out var wait, out var kind))
            throw new ModelThrottledException(wait, kind, "Fallback pacing.");
        try
        {
            return await fallback.TranslateAsync(items, ct);
        }
        catch (ModelResponseException ex)
        {
            var now = time.GetUtcNow();
            var until = now + ModelCooldown.UntilCapReset(now);
            cooldown.Set(fb, until);
            logger?.LogWarning("translate fallback off until {Until}: {Reason}", until, ex.Message);
            throw new ModelThrottledException(primaryLeft, ThrottleKind.Quota,
                "Fallback rejected the request; waiting for the primary.", ex);
        }
        catch (ModelUnavailableException ex)
        {
            cooldown.Set(fb, time.GetUtcNow() + CooldownMinRetryAfter);
            throw new ModelThrottledException(primaryLeft < CooldownMinRetryAfter ? primaryLeft : CooldownMinRetryAfter,
                ThrottleKind.Routing, "Fallback unavailable.", ex);
        }
    }
}
