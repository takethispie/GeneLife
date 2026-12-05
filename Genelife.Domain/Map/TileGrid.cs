using System.Collections;

namespace Genelife.Map;

/// <summary>
/// A lazy, read-only view of the tile flags of one map.
///
/// Rule 1 of <c>docs/archive/world-scale-migration-32000.md</c> (§4.1) makes
/// generation a pure function of the coordinate, so the world is never held as
/// a dense <c>TileFlags[width * height]</c> array — at 32000×32000 that array
/// is ~1 GB and cannot exist. A grid is therefore normally classified on demand
/// (<see cref="Lazy"/>), and only falls back to wrapping an already-materialised
/// array when terrain arrives from elsewhere (a restored world, whose terrain is
/// persisted as bytes).
///
/// Enumeration is row-major — <c>y</c> outer from <see cref="MapBounds.MinY"/>,
/// <c>x</c> inner from <see cref="MapBounds.MinX"/> — which is the order the
/// historical dense array used, so a <see cref="ToArray"/> round-trips a
/// previously persisted world byte-for-byte.
/// </summary>
public sealed class TileGrid : IReadOnlyList<TileFlags>
{
    private readonly Func<TileCoord, TileFlags>? classify;
    private readonly TileFlags[]? materialised;
    private readonly Func<MapBounds, TileFlags[]>? chunkRenderer;
    private readonly int chunkSize;
    private readonly Dictionary<long, TileFlags[]> chunks = new();
    private readonly object chunkLock = new();

    // Prime cursor (row-major, chunk granularity) and how many chunks it has rendered so far.
    // Only touched by PrimeAll, which its caller runs as one writer (the engine's write lock).
    private int primeCx;
    private int primeCy;
    private int primedChunks;

    private TileGrid(
        MapBounds bounds,
        Func<TileCoord, TileFlags>? classify,
        TileFlags[]? materialised,
        Func<MapBounds, TileFlags[]>? chunkRenderer = null,
        int chunkSize = 0)
    {
        Bounds = bounds;
        this.classify = classify;
        this.materialised = materialised;
        this.chunkRenderer = chunkRenderer;
        this.chunkSize = chunkSize;
    }

    /// <summary>An empty grid, used where no world has been generated yet.</summary>
    public static readonly TileGrid Empty = new(default, null, []);

    public MapBounds Bounds { get; }

    /// <summary>A grid whose tiles are computed on demand from a pure classifier.</summary>
    public static TileGrid Lazy(MapBounds bounds, Func<TileCoord, TileFlags> classify) =>
        new(bounds, classify, null);

    /// <summary>A grid backed by an already-materialised, row-major array (a restored world).</summary>
    public static TileGrid FromArray(TileFlags[] flags, MapBounds bounds) =>
        new(bounds, null, flags);

    /// <summary>
    /// A grid whose tiles are rendered a chunk at a time. The renderer runs once per chunk and the
    /// result is cached, so a chunk-on-demand world executes the pass pipeline once per chunk
    /// instead of once per tile. The renderer must return a row-major array of exactly
    /// <c>chunk.Area</c> flags; edge chunks are clipped to the world bounds.
    /// </summary>
    public static TileGrid FromChunkRenderer(MapBounds bounds, int chunkSize, Func<MapBounds, TileFlags[]> render)
    {
        ArgumentNullException.ThrowIfNull(render);
        if (chunkSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "The chunk size must be positive.");
        return new TileGrid(bounds, null, null, render, chunkSize);
    }

    public TileFlags this[TileCoord tile]
    {
        get
        {
            if (!Bounds.Contains(tile))
                return TileFlags.None;
            if (materialised is not null)
            {
                var index = IndexOf(tile);
                return index >= 0 && index < materialised.Length ? materialised[index] : TileFlags.None;
            }
            if (chunkRenderer is not null)
                return ChunkTile(tile);
            return classify!(tile);
        }
    }

    public TileFlags this[int x, int y] => this[new TileCoord(x, y)];

    public int Count => materialised?.Length ?? Bounds.Area;

    public bool IsEmpty => Count == 0;

    public TileFlags this[int index]
    {
        get
        {
            if (materialised is not null)
                return materialised[index];

            var x = Bounds.MinX + index % Bounds.Width;
            var y = Bounds.MinY + index / Bounds.Width;
            return this[new TileCoord(x, y)];
        }
    }

    private TileFlags ChunkTile(TileCoord tile)
    {
        var chunk = ChunkBounds(tile);
        var data = ChunkData(chunk);

        var index = (tile.Y - chunk.MinY) * chunk.Width + (tile.X - chunk.MinX);
        return index >= 0 && index < data.Length ? data[index] : TileFlags.None;
    }

    /// <summary>
    /// The chunk's tiles, rendered through <c>chunkRenderer</c> on first access and cached from then on.
    /// This is the ONE place a chunk is rendered, so <see cref="ChunkTile"/> (the request path) and
    /// <see cref="PrimeAll"/> (the startup prime) cannot drift into two caches.
    /// </summary>
    private TileFlags[] ChunkData(MapBounds chunk)
    {
        var key = ChunkKey(chunk);

        lock (chunkLock)
        {
            if (!chunks.TryGetValue(key, out var data))
            {
                data = chunkRenderer!(chunk);
                chunks[key] = data;
            }

            return data;
        }
    }

    private static long ChunkKey(MapBounds chunk) => ((long)chunk.MinY << 32) ^ (uint)chunk.MinX;

    /// <summary>
    /// Renders up to <paramref name="maxChunks"/> more chunks of the world, row-major
    /// (<c>y</c> outer from <see cref="MapBounds.MinY"/>, <c>x</c> inner), into the same cache
    /// <see cref="ChunkTile"/> reads, and resumes where the previous call stopped.
    ///
    /// <para>
    /// The prime exists so a viewport request never pays the cold per-chunk render cost: a chunk is
    /// ~11–20 ms cold and ~0.5 ms once cached, and 1 640 chunks are ~33 s cold against a whole-map
    /// world (see <c>docs/tickets/0005-prime-the-tile-cache-at-startup.md</c>). It goes through
    /// <see cref="ChunkData"/>, i.e. the same <c>chunkRenderer</c> and dictionary as the request path,
    /// and it only reads — a primed tile is the tile the request path would have rendered itself.
    /// </para>
    ///
    /// <para>
    /// The slice is the caller's: the engine takes its world write lock around each call and drops it
    /// between calls, so slicing is what keeps a running tick loop inside its 50 ms budget. Memory is
    /// not a constraint (4 KB of flags per chunk, ~250 MB for a 62 500-chunk world), so there is no cap
    /// on how much is cached — the whole map is the target.
    /// </para>
    /// </summary>
    public TilePrimeStep PrimeAll(int maxChunks)
    {
        if (maxChunks <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxChunks), "A prime slice must render at least one chunk.");

        // Nothing to prime: a materialised (restored) world has no renderer, and a lazy grid renders
        // a tile, not a chunk, so neither has a chunk cache for a request to read.
        if (chunkRenderer is null || chunkSize <= 0)
            return new TilePrimeStep(0, 0, 0, true);

        var perSideX = ChunksPerSideX;
        var perSideY = ChunksPerSideY;
        var total = perSideX * perSideY;

        var primed = 0;
        while (primed < maxChunks && primedChunks < total)
        {
            var minX = Bounds.MinX + primeCx * chunkSize;
            var minY = Bounds.MinY + primeCy * chunkSize;
            ChunkData(new MapBounds(
                minX,
                minY,
                Math.Min(minX + chunkSize - 1, Bounds.MaxX),
                Math.Min(minY + chunkSize - 1, Bounds.MaxY)));

            primed++;
            primedChunks++;
            if (++primeCx >= perSideX)
            {
                primeCx = 0;
                primeCy++;
            }
        }

        return new TilePrimeStep(primed, primedChunks, total, primedChunks >= total);
    }

    /// <summary>Chunks across the world's width, at this grid's chunk size. 0 without a chunk renderer.</summary>
    public int ChunksPerSideX => chunkRenderer is null || chunkSize <= 0 ? 0 : (Bounds.Width + chunkSize - 1) / chunkSize;

    /// <summary>Chunks across the world's height, at this grid's chunk size. 0 without a chunk renderer.</summary>
    public int ChunksPerSideY => chunkRenderer is null || chunkSize <= 0 ? 0 : (Bounds.Height + chunkSize - 1) / chunkSize;

    /// <summary>How many chunks the cache holds right now — the cache the request path reads.</summary>
    public int CachedChunks
    {
        get
        {
            lock (chunkLock)
                return chunks.Count;
        }
    }

    /// <summary>
    /// Drops the cached tiles of one chunk rectangle so the next read re-renders it.
    ///
    /// <para>
    /// A terrain edit writes through the <see cref="Genelife.Map.Store.ChunkStore"/>, which is this
    /// grid's renderer: the store is then correct, but this cache would keep serving the pre-edit chunk
    /// to every reader that goes through <see cref="GeneratedMap.FlagsAt"/>. The command layer calls this
    /// for each chunk it touched. Returns false when the chunk was not cached.
    /// </para>
    /// </summary>
    public bool InvalidateChunk(MapBounds chunk)
    {
        var key = ChunkKey(chunk);
        lock (chunkLock)
            return chunks.Remove(key);
    }

    /// <summary>
    /// Drops every cached chunk so the next read re-renders from the renderer.
    ///
    /// <para>
    /// Used by P4's restore: the world is regenerated from its spec (which materialises a few chunks while
    /// building spawn points) and the saved store state is then rehydrated behind the same grid. Every
    /// chunk cached before that rehydrate came from the un-edited base, so it must not survive it.
    /// Returns the number of cached chunks dropped.
    /// </para>
    /// </summary>
    public int InvalidateAll()
    {
        lock (chunkLock)
        {
            var dropped = chunks.Count;
            chunks.Clear();
            // The cache is gone, so the prime's progress is too: restart the cursor at chunk (0,0)
            // rather than resuming past chunks that are no longer cached.
            primeCx = 0;
            primeCy = 0;
            primedChunks = 0;
            return dropped;
        }
    }

    private MapBounds ChunkBounds(TileCoord tile)
    {
        var minX = Bounds.MinX + ((tile.X - Bounds.MinX) / chunkSize) * chunkSize;
        var minY = Bounds.MinY + ((tile.Y - Bounds.MinY) / chunkSize) * chunkSize;
        return new MapBounds(
            minX,
            minY,
            Math.Min(minX + chunkSize - 1, Bounds.MaxX),
            Math.Min(minY + chunkSize - 1, Bounds.MaxY));
    }

    /// <summary>Materialises the whole grid, row-major. O(area) — callers that hold a world-sized copy are the reason Phase 2 exists.</summary>
    public TileFlags[] ToArray()
    {
        if (materialised is not null)
            return (TileFlags[])materialised.Clone();

        var array = new TileFlags[Count];
        for (var i = 0; i < array.Length; i++)
            array[i] = this[i];
        return array;
    }

    private int IndexOf(TileCoord tile) =>
        (tile.Y - Bounds.MinY) * Bounds.Width + (tile.X - Bounds.MinX);

    public IEnumerator<TileFlags> GetEnumerator()
    {
        var count = Count;
        for (var i = 0; i < count; i++)
            yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// One bounded step of a tile-cache prime (<see cref="TileGrid.PrimeAll"/>): how many chunks this step
/// rendered, how many the cache now holds of the world's total, and whether the prime is finished.
/// The prime renders the whole map, so the total is every chunk — there is no budget to reach.
/// </summary>
public readonly record struct TilePrimeStep(int Primed, int PrimedTotal, int TotalChunks, bool Complete);
