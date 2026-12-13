using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Quartz;
using Savvori.Shared;

namespace Savvori.WebApi.Modeling;

/// <summary>Builds the (product text only) judge input for a candidate and a hash that identifies exactly that input.</summary>
public static class JudgeInputs
{
    public static (JudgeItem A, JudgeItem B, string Hash) Build(
        StoreProduct a, StoreProduct b, string judgeModel)
    {
        var ia = Item(a);
        var ib = Item(b);
        var hash = EmbeddingFreshness.HashText($"{judgeModel}|{ia}|{ib}");
        return (ia, ib, hash);
    }

    private static JudgeItem Item(StoreProduct p) =>
        new(p.Name, p.Brand, p.SizeValue is > 0 ? $"{p.SizeValue:0.###} {p.Unit}" : null, p.StoreChain.Name);
}

public sealed record MatchingRunResult(
    string? SkippedReason, int Evaluated, int Suggested, int JudgeQueued, int SentToReview, int Left);

/// <summary>
/// Sorts stored candidates into the review queue. It never links anything: Tier B pairs are queued as confident
/// suggestions (one click, or bulk apply), Tier C queues judge jobs, Tier D goes to the queue as is. It makes no model
/// call itself. In degraded mode (feature off or breaker not closed) it decides nothing at all.
/// </summary>
public sealed class MatchingService(
    SavvoriDbContext db, ModelJobQueue queue, ModelBreakers breakers,
    CurrentModelState state, IOptions<ModelOptions> options)
{
    public async Task<MatchingRunResult> RunAsync(CancellationToken ct = default)
    {
        var opts = options.Value;
        var o = opts.Matching;
        MatchingRunResult Skipped(string why) => new(why, 0, 0, 0, 0, 0);
        if (!opts.Enabled) return Skipped("Model features are disabled.");
        if (!breakers.For(ModelBackend.Gateway).IsClosed) return Skipped("Model unavailable (degraded mode): nothing model-dependent is decided.");

        var info = state.Info;
        var eligible = await db.MatchCandidates
            .Where(c => c.ModelName == opts.EmbeddingModel && (info == null || c.ModelDigest == info.ModelDigest) &&
                        (c.Status == CandidateStatus.Proposed || c.Status == CandidateStatus.PendingJudge))
            .ExcludingInactiveUndecided(db)
            .OrderByDescending(c => c.Cosine)
            .ToListAsync(ct);

        int suggested = 0, review = 0, left = 0;
        var toJudge = new List<MatchCandidate>();

        foreach (var c in eligible)
        {
            ct.ThrowIfCancellationRequested();
            switch (MatchPolicy.Decide(c.Cosine, c.SizeKnown, c.BrandCheck, o))
            {
                case MatchTier.Confident:
                    c.Status = CandidateStatus.NeedsReview;
                    c.Suggestion = "embedding-cosine";
                    suggested++;
                    break;
                case MatchTier.Judge:
                    if (toJudge.Count < o.MaxJudgeJobsPerRun) toJudge.Add(c); else left++;
                    break;
                case MatchTier.Review:
                    c.Status = CandidateStatus.NeedsReview;
                    review++;
                    break;
                default:
                    left++;
                    break;
            }
        }
        await db.SaveChangesAsync(ct);

        var queued = await QueueJudgeJobsAsync(toJudge, opts.PairJudgeModel, ct);
        return new(null, eligible.Count, suggested, queued, review, left);
    }

    private async Task<int> QueueJudgeJobsAsync(List<MatchCandidate> candidates, string judgeModel, CancellationToken ct)
    {
        if (candidates.Count == 0) return 0;
        var ids = candidates.SelectMany(c => new[] { c.StoreProductAId, c.StoreProductBId }).Distinct().ToList();
        var products = new Dictionary<Guid, StoreProduct>();
        foreach (var chunk in ids.Chunk(500))
            foreach (var p in await db.StoreProducts.AsNoTracking().Include(sp => sp.StoreChain)
                         .Where(sp => chunk.Contains(sp.Id)).ToListAsync(ct))
                products[p.Id] = p;

        var jobs = new List<(Guid, string)>();
        foreach (var c in candidates)
        {
            if (!products.TryGetValue(c.StoreProductAId, out var a) || !products.TryGetValue(c.StoreProductBId, out var b)) continue;
            if (!a.IsActive || !b.IsActive) continue; // inactive side: no model call
            c.Status = CandidateStatus.PendingJudge;
            jobs.Add((c.Id, JudgeInputs.Build(a, b, judgeModel).Hash));
        }
        await db.SaveChangesAsync(ct);
        return await queue.EnqueueManyAsync(ModelJobType.Judge, jobs, ct);
    }
}

/// <summary>
/// Tier C worker: asks the judge about one candidate pair. A failed or timed-out call throws, which leaves the
/// candidate PendingJudge and the job retried by the queue. It is never treated as a "no".
/// </summary>
public sealed class JudgeJobHandler(
    SavvoriDbContext db, IPairJudge judge, IOptions<ModelOptions> options, ModelTelemetry telemetry) : IModelJobHandler
{
    public ModelJobType Type => ModelJobType.Judge;

    public async Task HandleAsync(ModelJob job, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var activity = telemetry.StartRunActivity("judge");
        telemetry.RunsStarted.Add(1, new KeyValuePair<string, object?>("job.name", "judge"));
        try
        {
            var c = await db.MatchCandidates.FirstOrDefaultAsync(x => x.Id == job.SubjectId, ct);
            if (c is null || c.Status != CandidateStatus.PendingJudge) return; // decided or removed meanwhile

            var a = await db.StoreProducts.Include(sp => sp.StoreChain).FirstOrDefaultAsync(sp => sp.Id == c.StoreProductAId, ct);
            var b = await db.StoreProducts.Include(sp => sp.StoreChain).FirstOrDefaultAsync(sp => sp.Id == c.StoreProductBId, ct);
            if (a is null || b is null) return;
            if (!a.IsActive || !b.IsActive) return; // inactive side: complete as skipped, no model call, not dead-lettered
            var opts = options.Value;
            var (ia, ib, hash) = JudgeInputs.Build(a, b, opts.PairJudgeModel);
            if (hash != job.PayloadHash) return; // the listings changed since queueing; the next matching run re-queues

            var judgement = await judge.JudgeAsync(ia, ib, ct); // throws on failure: no decision, retried
            // Batch 5: judgement.Usage goes to ModelCalls here
            var verdict = judgement.Verdict;
            c.JudgeVerdict = verdict;
            c.JudgeScore = judgement.Score;
            c.JudgeModel = opts.PairJudgeModel;

            // Whatever the answer, a human decides: a "yes" is shown as a suggestion, "no" and "unclear" as a hint.
            c.Status = CandidateStatus.NeedsReview;
            if (verdict == JudgeVerdict.Yes) c.Suggestion = "embedding-judge";
            await db.SaveChangesAsync(ct);
            telemetry.MatchesDecided.Add(1, new KeyValuePair<string, object?>("outcome", "judge-" + verdict.ToString().ToLowerInvariant()));
            telemetry.RunsCompleted.Add(1, new KeyValuePair<string, object?>("job.name", "judge"));
        }
        catch
        {
            telemetry.RunsFailed.Add(1, new KeyValuePair<string, object?>("job.name", "judge"));
            throw;
        }
        finally
        {
            telemetry.RunDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("job.name", "judge"));
        }
    }
}

/// <summary>Nightly, after candidate generation: run the matching tiers. Skipped while the flag is off or in degraded mode.</summary>
[DisallowConcurrentExecution]
public sealed class MatchingJob(
    IOptions<ModelOptions> options, IServiceScopeFactory scopes, ModelTelemetry telemetry, ModelRunTracker tracker, ILogger<MatchingJob> logger) : IJob
{
    private const string JobName = "matching";

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled) return;
        using var activity = telemetry.StartRunActivity(JobName);
        telemetry.RunsStarted.Add(1, new KeyValuePair<string, object?>("job.name", JobName));
        tracker.Started(JobName);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Exception? error = null;
        try
        {
            using var scope = scopes.CreateScope();
            var r = await scope.ServiceProvider.GetRequiredService<MatchingService>().RunAsync(context.CancellationToken);
            logger.LogInformation(
                "Matching run: skipped={Skipped}, {Evaluated} evaluated, {Suggested} confident suggestions, " +
                "{Judge} judge jobs, {Review} to review, {Left} left.",
                r.SkippedReason, r.Evaluated, r.Suggested, r.JudgeQueued, r.SentToReview, r.Left);
            if (r.Suggested > 0) telemetry.MatchesDecided.Add(r.Suggested, new KeyValuePair<string, object?>("outcome", "confident"));
            if (r.JudgeQueued > 0) telemetry.MatchesDecided.Add(r.JudgeQueued, new KeyValuePair<string, object?>("outcome", "judge-queued"));
            if (r.SentToReview > 0) telemetry.MatchesDecided.Add(r.SentToReview, new KeyValuePair<string, object?>("outcome", "review"));
            if (r.Left > 0) telemetry.MatchesDecided.Add(r.Left, new KeyValuePair<string, object?>("outcome", "left"));
            telemetry.RunsCompleted.Add(1, new KeyValuePair<string, object?>("job.name", JobName));
        }
        catch (Exception ex)
        {
            error = ex;
            telemetry.RunsFailed.Add(1, new KeyValuePair<string, object?>("job.name", JobName));
            throw;
        }
        finally
        {
            tracker.Finished(JobName, sw.Elapsed, error);
            telemetry.RunDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("job.name", JobName));
        }
    }
}
