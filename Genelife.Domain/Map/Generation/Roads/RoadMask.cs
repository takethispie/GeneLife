namespace Genelife.Map.Generation.Roads;

/// <summary>
/// The road tile mask — the <b>derived cache</b> of §3 (Option C), a dense projection of the road
/// graph over one region. Value 0 means "no road"; any other value is <c>(byte)RoadClass + 1</c>.
///
/// <para>
/// The mask exists so the five junction invariants (§2.2) can be measured on the thing the player
/// actually sees, and so the measurement harness can render a screenshot. It is never the source of
/// truth: it is produced by <see cref="RoadProjector"/> from bands, and the chunk pass projects the
/// same bands per tile.
/// </para>
/// </summary>
public sealed class RoadMask
{
    private readonly byte[] values;

    public RoadMask(MapBounds bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(bounds), bounds, "A road mask needs a non-empty region.");

        Bounds = bounds;
        values = new byte[bounds.Area];
    }

    public MapBounds Bounds { get; }

    public byte this[int x, int y]
    {
        get => values[Index(x, y)];
        set => values[Index(x, y)] = value;
    }

    public bool IsRoad(int x, int y) => values[Index(x, y)] != 0;

    public bool IsRoad(TileCoord tile) => IsRoad(tile.X, tile.Y);

    /// <summary>The road class of a tile, or null when the tile is not road.</summary>
    public RoadClass? ClassAt(int x, int y)
    {
        var v = values[Index(x, y)];
        return v == 0 ? null : (RoadClass)(v - 1);
    }

    public int RoadTileCount()
    {
        var count = 0;
        foreach (var v in values)
        {
            if (v != 0)
                count++;
        }

        return count;
    }

    /// <summary>Road tiles per class, indexed by <see cref="RoadClass"/> — the width distribution of §7.</summary>
    public int[] RoadTileCountByClass()
    {
        var counts = new int[RoadWidths.Tiles.Length];
        foreach (var v in values)
        {
            if (v != 0)
                counts[v - 1]++;
        }

        return counts;
    }

    private int Index(int x, int y)
    {
        if (!Bounds.Contains(new TileCoord(x, y)))
            throw new ArgumentOutOfRangeException(nameof(x), $"({x},{y}) is outside the mask region {Bounds}.");

        return (y - Bounds.MinY) * Bounds.Width + (x - Bounds.MinX);
    }
}
