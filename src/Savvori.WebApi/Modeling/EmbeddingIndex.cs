using System.Diagnostics;
using System.Numerics;
using System.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Savvori.WebApi.Modeling;

/// <summary>float32 little-endian packing for the <c>Vector</c> column.</summary>
public static class VectorCodec
{
    public static byte[] ToBytes(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    public static float[] FromBytes(byte[] bytes)
    {
        var vector = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, vector, 0, vector.Length * sizeof(float));
        return vector;
    }

    /// <summary>Returns a unit-length copy, or null for a zero/invalid vector.</summary>
    public static float[]? Normalize(float[] vector)
    {
        double sum = 0;
        foreach (var x in vector) sum += (double)x * x;
        if (sum <= 0 || double.IsNaN(sum) || double.IsInfinity(sum)) return null;
        var inv = (float)(1.0 / Math.Sqrt(sum));
        var result = new float[vector.Length];
        for (var i = 0; i < vector.Length; i++) result[i] = vector[i] * inv;
        return result;
    }
}

public sealed record IndexEntry(Guid StoreProductId, Guid ChainId, float[] Vector);

public sealed record Neighbor(int Row, double Cosine);

/// <summary>An immutable view of the index: every vector comes from one model identity, so all are comparable.</summary>
public sealed class IndexSnapshot(IReadOnlyList<IndexEntry> entries, ModelInfo? identity, int dimension)
{
    public static readonly IndexSnapshot Empty = new([], null, 0);

    public IReadOnlyList<IndexEntry> Entries { get; } = entries;
    public ModelInfo? Identity { get; } = identity;
    public int Dimension { get; } = dimension;
    public int Count => Entries.Count;

    /// <summary>
    /// Brute-force top-<paramref name="k"/> neighbours of one row among entries of a DIFFERENT chain with
    /// cosine at least <paramref name="minCosine"/>, best first.
    /// </summary>
    public List<Neighbor> TopNeighbors(int row, int k, double minCosine)
    {
        var self = Entries[row];
        var best = new List<Neighbor>(k + 1);
        for (var j = 0; j < Entries.Count; j++)
        {
            if (Entries[j].ChainId == self.ChainId) continue;
            var cos = Dot(self.Vector, Entries[j].Vector);
            if (cos < minCosine) continue;
            if (best.Count == k && cos <= best[^1].Cosine) continue;

            var at = best.Count;
            while (at > 0 && best[at - 1].Cosine < cos) at--;
            best.Insert(at, new Neighbor(j, cos));
            if (best.Count > k) best.RemoveAt(best.Count - 1);
        }
        return best;
    }

    public static float Dot(float[] a, float[] b)
    {
        var width = Vector<float>.Count;
        var acc = Vector<float>.Zero;
        var i = 0;
        for (; i <= a.Length - width; i += width)
            acc += new Vector<float>(a, i) * new Vector<float>(b, i);
        var sum = Vector.Sum(acc);
        for (; i < a.Length; i++) sum += a[i] * b[i];
        return sum;
    }
}

/// <summary>
/// In-memory brute-force index over stored embeddings of active products (about 18k x 1024 floats). Built lazily
/// and refreshed incrementally from the database. Only vectors of ONE model identity (name + digest + dimension)
/// are ever served: the identity of the most recently embedded vector wins, and vectors from any other identity
/// are excluded until they are recomputed. No vector database; nothing here calls the model.
/// </summary>
public sealed class EmbeddingIndex(IServiceScopeFactory scopes, IOptions<ModelOptions> options, ILogger<EmbeddingIndex> logger)
{
    private sealed record Row(Guid Id, Guid ChainId, byte[] Vector, string Model, string Digest, int Dim, DateTime EmbeddedAt);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, (IndexEntry Entry, ModelInfo Identity, int Dim)> _entries = [];
    private readonly HashSet<Guid> _seen = [];
    private ModelInfo? _identity;
    private int _dimension;
    private DateTime _watermark = DateTime.MinValue;

    private int _users;

    public IndexSnapshot Current { get; private set; } = IndexSnapshot.Empty;

    /// <summary>
    /// Registers a run that uses the index. When the last lease is disposed the index is dropped and the memory is
    /// handed back; the next <see cref="RefreshAsync"/> rebuilds it. Dispose never throws.
    /// </summary>
    public IAsyncDisposable Acquire()
    {
        Interlocked.Increment(ref _users);
        return new Lease(this);
    }

    private sealed class Lease(EmbeddingIndex owner) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) await owner.ReleaseAsync();
        }
    }

    private async ValueTask ReleaseAsync()
    {
        var left = Interlocked.Decrement(ref _users);
        if (left > 0)
        {
            logger.LogInformation("Embedding index kept: {Users} other run(s) still using it", left);
            return;
        }

        try
        {
            // Let the finished job's stack unwind first, so it cannot keep the vectors alive through the collection.
            await Task.Yield();
            await _gate.WaitAsync(CancellationToken.None);
            try
            {
                if (Volatile.Read(ref _users) != 0) return;

                var wasEmpty = _entries.Count == 0 && _seen.Count == 0;
                var entries = _entries.Count;
                var workingBefore = Environment.WorkingSet;
                var heapBefore = GC.GetTotalMemory(false);
                var started = Stopwatch.GetTimestamp();

                // Before anything that can throw: the index must not stay referenced.
                Current = IndexSnapshot.Empty;
                Reset();
                if (wasEmpty) return;

                _entries.TrimExcess();
                _seen.TrimExcess();
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

                logger.LogInformation(
                    "Embedding index released: {Entries} entries, working set {BeforeMb} -> {AfterMb} MB, heap {HeapBeforeMb} -> {HeapAfterMb} MB, compaction {DurationMs} ms",
                    entries, workingBefore / 1_000_000, Environment.WorkingSet / 1_000_000,
                    heapBefore / 1_000_000, GC.GetTotalMemory(false) / 1_000_000,
                    (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Embedding index release failed");
        }
    }

    /// <summary>Brings the index up to date with the database and returns the fresh snapshot.</summary>
    public async Task<IndexSnapshot> RefreshAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SavvoriDbContext>();
            var model = options.Value.EmbeddingModel;

            var live = from e in db.StoreProductEmbeddings
                       join sp in db.StoreProducts on e.StoreProductId equals sp.Id
                       where sp.IsActive && e.ModelName == model
                       select new { e, sp.StoreChainId };

            // Rows can disappear (product deactivated/deleted) and an incremental read cannot see that: rebuild.
            var started = Stopwatch.GetTimestamp();
            var dbCount = await live.CountAsync(ct);
            if (dbCount < _seen.Count) Reset();
            var full = _watermark == DateTime.MinValue;
            var rowsRead = 0;

            // Rows changed since the last refresh. The newest one defines the identity; the rows themselves are read in
            // small pages so a full rebuild never holds the raw bytes, the floats and the normalised copy of the whole
            // catalogue at once (the API shares a 1 GB container with other services).
            var since = _watermark;
            var changed = live.Where(x => x.e.EmbeddedAt >= since);
            var newest = await changed.OrderByDescending(x => x.e.EmbeddedAt)
                .Select(x => new { x.e.EmbeddedAt, x.e.ModelName, x.e.ModelDigest, x.e.Dimension }).FirstOrDefaultAsync(ct);

            if (newest is not null)
            {
                var identity = new ModelInfo(newest.ModelName, newest.ModelDigest);
                if (_identity != identity || _dimension != newest.Dimension)
                {
                    _identity = identity;
                    _dimension = newest.Dimension;
                }

                // The changed ids are read once, then the rows by id chunk: Skip/Take paging re-read the table per page.
                const int pageSize = 500;
                var ids = await changed.Select(x => x.e.StoreProductId).OrderBy(id => id).ToListAsync(ct);
                for (var offset = 0; offset < ids.Count; offset += pageSize)
                {
                    var chunk = ids.GetRange(offset, Math.Min(pageSize, ids.Count - offset));
                    var page = await live.Where(x => chunk.Contains(x.e.StoreProductId))
                        .Select(x => new Row(x.e.StoreProductId, x.StoreChainId, x.e.Vector, x.e.ModelName,
                            x.e.ModelDigest, x.e.Dimension, x.e.EmbeddedAt))
                        .ToListAsync(ct);
                    rowsRead += page.Count;
                    foreach (var row in page)
                    {
                        _seen.Add(row.Id);
                        _entries.Remove(row.Id);
                        var rowIdentity = new ModelInfo(row.Model, row.Digest);
                        if (rowIdentity != _identity || row.Dim != _dimension || row.Vector.Length != row.Dim * sizeof(float))
                            continue;
                        if (VectorCodec.Normalize(VectorCodec.FromBytes(row.Vector)) is { } unit)
                            _entries[row.Id] = (new IndexEntry(row.Id, row.ChainId, unit), rowIdentity, row.Dim);
                    }
                }

                // A newer identity may have taken over: drop everything from any other model.
                foreach (var stale in _entries.Where(kv => kv.Value.Identity != _identity || kv.Value.Dim != _dimension)
                             .Select(kv => kv.Key).ToList())
                    _entries.Remove(stale);

                // Only now: an interrupted load leaves the watermark behind, so the next refresh reads everything again.
                _watermark = newest.EmbeddedAt;
            }

            Current = _entries.Count == 0
                ? IndexSnapshot.Empty
                : new IndexSnapshot(_entries.Values.Select(v => v.Entry).ToList(), _identity, _dimension);
            logger.LogInformation("Embedding index refreshed ({Mode}): {Read} rows read, {Entries} entries, {DurationMs} ms",
                full ? "full" : "incremental", rowsRead, _entries.Count, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return Current;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Reset()
    {
        _entries.Clear();
        _seen.Clear();
        _identity = null;
        _dimension = 0;
        _watermark = DateTime.MinValue;
    }
}
