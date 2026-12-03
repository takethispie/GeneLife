namespace Genelife.Map.Store;

/// <summary>
/// One appended edit: <b>where</b> (chunk key + chunk-local tile index), <b>what the tile became</b>
/// (the authoritative value), the <b>revision</b> it was appended under, and the <b>intent</b> it
/// carried.
///
/// <para>
/// <see cref="TileIndex"/> is <b>chunk-local</b> — <c>(y &amp; 63) * 64 + (x &amp; 63)</c> relative to
/// the chunk's min corner — never a world index, so a delta stays valid across a world grow
/// (<c>docs/research/grid-map-mutation.md</c> §3).
/// </para>
/// </summary>
public readonly record struct TileDelta(
    ChunkKey Chunk,
    ushort TileIndex,
    TileFlags Value,
    int Revision,
    TileEditIntent Intent);

/// <summary>
/// The append-only journal of tile deltas — the layer between the pure base and the baked chunks
/// (<c>docs/research/grid-map-mutation.md</c> §2).
///
/// <para>
/// <b>Append-only.</b> A record is never rewritten. Application order is append order, which is the only
/// ordering the world has: two edits to the same tile leave the later one winning because it was appended
/// later, not because of any sort key. That property is what the reload-equality fuzz test exists to
/// guard — reverse the order and a chunk with a re-edited tile decodes to a different world.
/// </para>
///
/// <para>
/// <b>Fenced by one monotonic <see cref="EditRevision"/>.</b> Every append takes <c>++EditRevision</c>,
/// so a revision is unique and increasing across the whole world, not per chunk — a client can ask
/// "what changed since R" later (the versions endpoint is its own card) without a per-chunk clock to
/// reconcile.
/// </para>
///
/// <para>
/// <b>Cost tracks what changed, never world area.</b> Memory is one record per edit, plus one list node
/// per touched chunk. <see cref="Drop"/> truncates one chunk's segment after that chunk is compacted —
/// per chunk, because a world-wide truncate would throw away deltas nobody has baked yet.
/// </para>
/// </summary>
public sealed class TileJournal
{
    /// <summary>Approximate bytes one delta costs in memory: 8 packed + revision + intent + list overhead.</summary>
    public const int EstimatedBytesPerDelta = 24;

    private readonly Dictionary<ChunkKey, List<TileDelta>> byChunk = new();
    private readonly List<ChunkKey> chunkOrder = new();

    /// <summary>
    /// The world's edit revision: one monotonic counter, bumped by every append. Zero means "no edits
    /// have ever been applied" — the state in which the store must reproduce today's world bit for bit.
    /// </summary>
    public int EditRevision { get; private set; }

    /// <summary>Number of live deltas (after any truncations).</summary>
    public int Count { get; private set; }

    /// <summary>
    /// Every live delta, grouped by chunk in first-touch order and in append order within a chunk — the
    /// order <see cref="ChunkStore.Materialise(ChunkKey)"/> applies.
    /// </summary>
    public IEnumerable<TileDelta> Records
    {
        get
        {
            foreach (var chunk in chunkOrder)
            {
                foreach (var delta in byChunk[chunk])
                    yield return delta;
            }
        }
    }

    /// <summary>The keys of the chunks that currently hold at least one delta, in first-touch order.</summary>
    public IEnumerable<ChunkKey> TouchedChunks => chunkOrder;

    /// <summary>Approximate resident bytes: deltas plus the per-chunk index.</summary>
    public long EstimatedBytes => (long)Count * EstimatedBytesPerDelta
                                  + (long)byChunk.Count * (2 * sizeof(int) + 8);

    /// <summary>The number of live deltas for one chunk.</summary>
    public int CountFor(ChunkKey chunk) => byChunk.TryGetValue(chunk, out var records) ? records.Count : 0;

    /// <summary>One chunk's deltas, in append order. Empty for an untouched chunk.</summary>
    public IReadOnlyList<TileDelta> ForChunk(ChunkKey chunk) =>
        byChunk.TryGetValue(chunk, out var records) ? records : Array.Empty<TileDelta>();

    /// <summary>
    /// Appends one delta under the next edit revision and returns the stored record. The caller owns
    /// validation (the store checks the tile is in the world); the journal never rejects a write, because
    /// a rejected command must append nothing — that is the command layer's contract, not the log's.
    /// </summary>
    public TileDelta Append(ChunkKey chunk, ushort tileIndex, TileFlags value, TileEditIntent intent)
    {
        if (tileIndex >= ChunkStore.TilesPerChunk)
            throw new ArgumentOutOfRangeException(nameof(tileIndex), tileIndex,
                $"a chunk-local tile index is 0..{ChunkStore.TilesPerChunk - 1}.");

        var revision = ++EditRevision;
        var delta = new TileDelta(chunk, tileIndex, value, revision, intent);

        if (!byChunk.TryGetValue(chunk, out var records))
        {
            records = new List<TileDelta>();
            byChunk[chunk] = records;
            chunkOrder.Add(chunk);
        }

        records.Add(delta);
        Count++;
        return delta;
    }

    /// <summary>
    /// Rebuilds the journal from a save (<c>docs/plans/worldgen-rewrite/README.md</c> §4 P4). Every
    /// record is re-appended <b>verbatim</b>, in the captured order, carrying its own
    /// <see cref="TileDelta.Revision"/> — restoring is not "replaying edits", so it must never mint new
    /// revisions or re-sort by anything. <paramref name="editRevision"/> is the world counter the save
    /// held, which can exceed the largest delta revision when the tail was baked away.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// The journal is not empty, the counter is behind a delta's revision, or a chunk's deltas are not in
    /// strictly increasing revision order (the append order the read path applies them in).
    /// </exception>
    public void Restore(IEnumerable<TileDelta> records, int editRevision)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (Count != 0 || EditRevision != 0)
            throw new InvalidOperationException("the journal already holds deltas; restore into an empty store.");
        if (editRevision < 0)
            throw new InvalidDataException($"edit revision {editRevision} cannot be negative.");

        var lastRevisionPerChunk = new Dictionary<ChunkKey, int>();
        foreach (var delta in records)
        {
            if (delta.TileIndex >= ChunkStore.TilesPerChunk)
                throw new InvalidDataException(
                    $"restored delta in chunk {delta.Chunk} names chunk-local tile {delta.TileIndex}; the maximum is {ChunkStore.TilesPerChunk - 1}.");

            if (delta.Revision <= 0 || delta.Revision > editRevision)
                throw new InvalidDataException(
                    $"restored delta in chunk {delta.Chunk} carries revision {delta.Revision}, outside 1..{editRevision}.");

            if (lastRevisionPerChunk.TryGetValue(delta.Chunk, out var previous))
            {
                if (delta.Revision <= previous)
                    throw new InvalidDataException(
                        $"restored deltas for chunk {delta.Chunk} are out of append order: revision {delta.Revision} follows {previous}.");
            }

            if (!byChunk.TryGetValue(delta.Chunk, out var recordsForChunk))
            {
                recordsForChunk = new List<TileDelta>();
                byChunk[delta.Chunk] = recordsForChunk;
                chunkOrder.Add(delta.Chunk);
            }

            recordsForChunk.Add(delta);
            lastRevisionPerChunk[delta.Chunk] = delta.Revision;
            Count++;
        }

        EditRevision = editRevision;
    }

    /// <summary>
    /// Truncates one chunk's segment — called only after that chunk has been baked, so the deltas are
    /// already represented in the chunk's record. Returns how many deltas were dropped. O(that chunk's
    /// deltas): no other chunk's segment is scanned or reordered.
    /// </summary>
    public int Drop(ChunkKey chunk)
    {
        if (!byChunk.TryGetValue(chunk, out var records))
            return 0;

        var dropped = records.Count;
        byChunk.Remove(chunk);
        chunkOrder.Remove(chunk);
        Count -= dropped;
        return dropped;
    }
}
