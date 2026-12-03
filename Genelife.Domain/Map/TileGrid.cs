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
        var key = ((long)chunk.MinY << 32) ^ (uint)chunk.MinX;

        TileFlags[] data;
        lock (chunkLock)
        {
            if (!chunks.TryGetValue(key, out data!))
            {
                data = chunkRenderer!(chunk);
                chunks[key] = data;
            }
        }

        var index = (tile.Y - chunk.MinY) * chunk.Width + (tile.X - chunk.MinX);
        return index >= 0 && index < data.Length ? data[index] : TileFlags.None;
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
        var key = ((long)chunk.MinY << 32) ^ (uint)chunk.MinX;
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
