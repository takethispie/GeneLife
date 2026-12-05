using System.Collections;

namespace Genelife.Map;

/// <summary>
/// The tile flags of one map: a dense, row-major <see cref="TileFlags"/> plane that a read
/// indexes directly.
///
/// <para>
/// <b>The reversal.</b> Rule 1 of <c>docs/archive/world-scale-migration-32000.md</c> (§4.1)
/// made generation a pure function of the coordinate and concluded that the world is never
/// held as a dense <c>TileFlags[width * height]</c> array — "at 32000×32000 that array is
/// ~1 GB and cannot exist". The owner reversed that rule: the generation pass pipeline runs
/// <b>once</b> at map creation into exactly that array, and 1 GB is an acceptable price on a
/// game server. The reversal is recorded as a dated decision in
/// <c>docs/decisions/2026-12-05-dense-tile-plane.md</c>; the archive is left verbatim.
/// </para>
///
/// <para>
/// <b>What a grid is now.</b> <see cref="FromArray"/> wraps the world's dense plane — the one
/// <see cref="Generation.BulkTileGenerator"/> produced at creation — and that plane is the
/// read path: <see cref="this[TileCoord]"/> is an index and a bounds check, with no chunk
/// cache, no renderer and no re-generation. The array is <b>live</b>: the world's
/// <see cref="Store.ChunkStore"/> patches it in place on a terrain edit (it is given the same
/// instance), so an edit is visible to every reader without an invalidation step.
/// <see cref="Lazy"/> is kept for synthetic grids — a test fixture, or a world too large for
/// the memory decision recorded in the ticket — where tiles still come from a pure classifier
/// and nothing is materialised.
/// </para>
///
/// <para>
/// Enumeration is row-major — <c>y</c> outer from <see cref="MapBounds.MinY"/>, <c>x</c>
/// inner from <see cref="MapBounds.MinX"/> — which is the order the historical dense array
/// used, and the order the chunk protocol and the RLE encoder walk.
/// </para>
/// </summary>
public sealed class TileGrid : IReadOnlyList<TileFlags>
{
    private readonly Func<TileCoord, TileFlags>? classify;
    private readonly TileFlags[]? plane;

    private TileGrid(MapBounds bounds, Func<TileCoord, TileFlags>? classify, TileFlags[]? plane)
    {
        Bounds = bounds;
        this.classify = classify;
        this.plane = plane;
    }

    /// <summary>An empty grid, used where no world has been generated yet.</summary>
    public static readonly TileGrid Empty = new(default, null, []);

    public MapBounds Bounds { get; }

    /// <summary>
    /// A grid whose tiles are computed on demand from a pure classifier. Kept for synthetic
    /// grids only: a generated world uses <see cref="FromArray"/> over its planned plane.
    /// </summary>
    public static TileGrid Lazy(MapBounds bounds, Func<TileCoord, TileFlags> classify)
    {
        ArgumentNullException.ThrowIfNull(classify);
        return new TileGrid(bounds, classify, null);
    }

    /// <summary>
    /// A grid over the world's already-materialised, row-major plane. <paramref name="flags"/>
    /// is <b>not copied</b>: it is the world's live tile plane, so whoever owns it (the world's
    /// <see cref="Store.ChunkStore"/>) writing an element makes that write visible here at once.
    /// </summary>
    public static TileGrid FromArray(TileFlags[] flags, MapBounds bounds)
    {
        ArgumentNullException.ThrowIfNull(flags);
        return new TileGrid(bounds, null, flags);
    }

    public TileFlags this[TileCoord tile]
    {
        get
        {
            if (!Bounds.Contains(tile))
                return TileFlags.None;
            if (plane is not null)
            {
                // The length guard matters only for the degenerate grids (`Empty` has one tile of bounds
                // and no plane): a world's plane covers its bounds exactly.
                var index = IndexOf(tile);
                return (uint)index < (uint)plane.Length ? plane[index] : TileFlags.None;
            }

            return classify!(tile);
        }
    }

    public TileFlags this[int x, int y] => this[new TileCoord(x, y)];

    public int Count => plane?.Length ?? Bounds.Area;

    public bool IsEmpty => Count == 0;

    public TileFlags this[int index]
    {
        get
        {
            if (plane is not null)
                return plane[index];

            var x = Bounds.MinX + (index % Bounds.Width);
            var y = Bounds.MinY + (index / Bounds.Width);
            return this[new TileCoord(x, y)];
        }
    }

    /// <summary>
    /// No-op, kept because the command layer calls it: with the dense plane as the read path
    /// there is no cached chunk to drop, and an edit made through the world's
    /// <see cref="Store.ChunkStore"/> is already visible. Returns false — nothing was cached.
    /// </summary>
    public bool InvalidateChunk(MapBounds chunk) => false;

    /// <summary>
    /// No-op, kept for P4's restore call site: a densified world has no chunk cache, so there
    /// is nothing to drop before (or after) a store rehydrate. Returns 0.
    /// </summary>
    public int InvalidateAll() => 0;

    /// <summary>Materialises the whole grid, row-major, as a copy.</summary>
    public TileFlags[] ToArray()
    {
        if (plane is not null)
            return (TileFlags[])plane.Clone();

        var array = new TileFlags[Count];
        for (var i = 0; i < array.Length; i++)
            array[i] = this[i];
        return array;
    }

    private int IndexOf(TileCoord tile) =>
        ((tile.Y - Bounds.MinY) * Bounds.Width) + (tile.X - Bounds.MinX);

    public IEnumerator<TileFlags> GetEnumerator()
    {
        var count = Count;
        for (var i = 0; i < count; i++)
            yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
