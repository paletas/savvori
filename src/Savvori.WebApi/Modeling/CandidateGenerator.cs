using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Quartz;
using Savvori.Shared;

namespace Savvori.WebApi.Modeling;

public sealed record CandidateRunResult(
    int Indexed, int Considered, int RejectedSize, int RejectedBrand, int AlreadySameCanonical,
    int Added, int Updated, int Removed, int RejectedTags = 0)
{
    public int Kept => Added + Updated;
}

/// <summary>
/// Turns stored embeddings into stored, unapplied match proposals. Needs no model call, so it also works in
/// degraded mode. A partially embedded catalogue simply yields fewer (still correct) candidates: only pairs
/// where BOTH products have a current-model embedding are considered.
/// </summary>
public sealed class CandidateGenerator(
    SavvoriDbContext db, EmbeddingIndex index, IOptions<ModelOptions> options, TimeProvider time)
{
    public async Task<CandidateRunResult> GenerateAsync(CancellationToken ct = default)
    {
        await using var lease = index.Acquire();
        return await GenerateCoreAsync(ct);
    }

    private async Task<CandidateRunResult> GenerateCoreAsync(CancellationToken ct)
    {
        var opts = options.Value.Candidates;
        var snapshot = await index.RefreshAsync(ct);
        // Nothing embedded (yet, or the index could not be built): leave existing proposals alone rather than wipe them.
        if (snapshot.Count == 0 || snapshot.Identity is null) return new(0, 0, 0, 0, 0, 0, 0, 0);

        var facts = await db.StoreProducts.AsNoTracking().Where(sp => sp.IsActive)
            .Select(sp => new ListingFacts(sp.Id, sp.StoreChainId, sp.CanonicalProductId, sp.Name, sp.Brand, sp.SizeValue, sp.Unit))
            .ToDictionaryAsync(f => f.Id, ct);

        // Top-K per product from the other chains (brute force, on dedicated threads), THEN the hard filters. Done one
        // block of rows at a time so only that block's neighbour lists are alive; results stay in row order.
        var found = new Dictionary<(Guid, Guid), (double Cosine, bool SizeKnown, CandidateBrandCheck Brand)>();
        var seen = new HashSet<(Guid, Guid)>();
        int considered = 0, rejSize = 0, rejBrand = 0, same = 0, rejTags = 0;
        var dop = options.Value.Compute.EffectiveParallelism;
        var blockSize = Math.Max(1, options.Value.Compute.BlockSize);
        for (var start = 0; start < snapshot.Count; start += blockSize)
        {
            var end = Math.Min(start + blockSize, snapshot.Count);
            var block = new List<Neighbor>[end - start];
            await BoundedParallel.ForAsync(start, end, dop,
                row => block[row - start] = snapshot.TopNeighbors(row, opts.TopK, opts.MinCosine), ct);

            for (var row = start; row < end; row++)
            {
                if (!facts.TryGetValue(snapshot.Entries[row].StoreProductId, out var a)) continue;
                foreach (var n in block[row - start])
                {
                    if (!facts.TryGetValue(snapshot.Entries[n.Row].StoreProductId, out var b)) continue;
                    var key = a.Id.CompareTo(b.Id) < 0 ? (a.Id, b.Id) : (b.Id, a.Id);
                    if (!seen.Add(key)) continue; // already seen from the other side
                    considered++;

                    if (a.CanonicalProductId is not null && a.CanonicalProductId == b.CanonicalProductId) { same++; continue; }
                    var size = CandidateRules.CompareSizes(a, b, opts.SizeTolerance);
                    if (size == SizeVerdict.Conflict) { rejSize++; continue; }
                    var brand = CandidateRules.CompareBrands(a, b);
                    if (brand == BrandVerdict.Conflict) { rejBrand++; continue; }
                    if (CandidateRules.TagsConflict(a, b)) { rejTags++; continue; }

                    found[key] = (n.Cosine, size == SizeVerdict.Compatible,
                        brand == BrandVerdict.Ok ? CandidateBrandCheck.Ok : CandidateBrandCheck.Unknown);
                }
            }
        }

        var now = time.GetUtcNow().UtcDateTime;
        var identity = snapshot.Identity;
        var existing = (await db.MatchCandidates.AsNoTracking()
            .Select(c => new ExistingCandidate(c.Id, c.StoreProductAId, c.StoreProductBId, c.Status)).ToListAsync(ct))
            .ToDictionary(c => (c.StoreProductAId, c.StoreProductBId));
        var updates = new List<(Guid Id, (double Cosine, bool SizeKnown, CandidateBrandCheck Brand) V)>();
        var adds = new List<((Guid, Guid) Key, (double Cosine, bool SizeKnown, CandidateBrandCheck Brand) V)>();
        foreach (var (key, v) in found)
        {
            if (existing.Remove(key, out var row))
            {
                // Decided pairs (applied, rejected, different variant) are history: never touched, never re-proposed.
                if (row.Status is CandidateStatus.Applied or CandidateStatus.Rejected or CandidateStatus.DifferentVariant)
                    continue;
                updates.Add((row.Id, v));
            }
            else adds.Add((key, v));
        }
        // Whatever is left no longer qualifies (text/size/brand/embedding changed, or already merged). Only undecided
        // proposals are removed: decisions (and above all rejections) must survive so a pair is never proposed again.
        // Leftovers with an inactive side (not in `facts`) are kept for the "inactive" review filter.
        var staleIds = existing.Values.Where(c =>
            c.Status is CandidateStatus.Proposed or CandidateStatus.PendingJudge or CandidateStatus.NeedsReview &&
            facts.ContainsKey(c.StoreProductAId) && facts.ContainsKey(c.StoreProductBId)).Select(c => c.Id).ToList();

        // Saved in batches (bounded change tracker) but inside ONE transaction, so readers see either the old set or the
        // new one, never a half-saved mix. Providers without transactions (EF in-memory) just save batch by batch.
        var batch = Math.Max(1, options.Value.Compute.SaveBatchSize);
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        foreach (var chunk in updates.Chunk(batch))
        {
            var byId = chunk.ToDictionary(u => u.Id, u => u.V);
            var ids = byId.Keys.ToList();
            foreach (var row in await db.MatchCandidates.Where(c => ids.Contains(c.Id)).ToListAsync(ct))
            {
                var v = byId[row.Id];
                row.Cosine = v.Cosine; row.SizeKnown = v.SizeKnown; row.BrandCheck = v.Brand;
                row.ModelName = identity.ModelName; row.ModelDigest = identity.ModelDigest;
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
        foreach (var chunk in staleIds.Chunk(batch))
        {
            var ids = chunk.ToList();
            db.MatchCandidates.RemoveRange(await db.MatchCandidates.Where(c => ids.Contains(c.Id)).ToListAsync(ct));
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
        foreach (var chunk in adds.Chunk(batch))
        {
            foreach (var (key, v) in chunk)
                db.MatchCandidates.Add(new MatchCandidate
                {
                    Id = Guid.NewGuid(), StoreProductAId = key.Item1, StoreProductBId = key.Item2,
                    Cosine = v.Cosine, SizeKnown = v.SizeKnown, BrandCheck = v.Brand,
                    ModelName = identity.ModelName, ModelDigest = identity.ModelDigest, CreatedAt = now
                });
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
        if (tx is not null) await tx.CommitAsync(ct);

        return new(snapshot.Count, considered, rejSize, rejBrand, same, adds.Count, updates.Count, staleIds.Count, rejTags);
    }

    private sealed record ExistingCandidate(Guid Id, Guid StoreProductAId, Guid StoreProductBId, CandidateStatus Status);
}

/// <summary>Nightly: regenerate match proposals from stored embeddings. Skipped while the feature flag is off.</summary>
[DisallowConcurrentExecution]
public sealed class CandidateGenerationJob(
    IOptions<ModelOptions> options, IServiceScopeFactory scopes, ModelTelemetry telemetry, ModelRunTracker tracker, ILogger<CandidateGenerationJob> logger) : IJob
{
    private const string JobName = "candidate-generation";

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
            var r = await scope.ServiceProvider.GetRequiredService<CandidateGenerator>().GenerateAsync(context.CancellationToken);
            logger.LogInformation(
                "Candidate generation: {Indexed} embedded products, {Considered} pairs considered, {Size} rejected on size, " +
                "{Brand} on brand, {Tags} on dietary tags, {Same} already same canonical; {Added} added, {Updated} updated, {Removed} removed.",
                r.Indexed, r.Considered, r.RejectedSize, r.RejectedBrand, r.RejectedTags, r.AlreadySameCanonical, r.Added, r.Updated, r.Removed);
            if (r.Added > 0) telemetry.CandidatesChanged.Add(r.Added, new KeyValuePair<string, object?>("change", "added"));
            if (r.Updated > 0) telemetry.CandidatesChanged.Add(r.Updated, new KeyValuePair<string, object?>("change", "updated"));
            if (r.Removed > 0) telemetry.CandidatesChanged.Add(r.Removed, new KeyValuePair<string, object?>("change", "removed"));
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
