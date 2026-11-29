namespace Genelife.Map;

/// <summary>
/// The dominant terrain of one chunk, decided in <c>O(1)</c> rather than by
/// scanning every tile of the chunk.
///
/// <para>
/// <see cref="MapGenerator"/>'s classifier puts a tile into exactly one of three
/// buckets: a tile on the road grid (<c>x % spacing == 0</c> or
/// <c>y % spacing == 0</c>) is <see cref="TileFlags.Road"/> — or
/// <see cref="TileFlags.Water"/> where the water predicate fires, which can only
/// happen on the road grid — and every other tile is <see cref="TileFlags.Land"/>.
/// So <c>land = area - roadGrid</c> and the road grid is countable in closed form,
/// which means Land alone is a strict majority exactly when
/// <c>area - roadGrid &gt; roadGrid</c>; then neither Road nor Water can tie it and
/// the answer needs no per-tile work.
/// </para>
///
/// <para>
/// Only a chunk whose road grid covers half its tiles — a sliver at a world edge, or
/// a world whose road pitch is the 4-tile floor — falls back to the exact per-tile
/// scan, which also handles out-of-bounds "None" tiles. This exists because the
/// per-tile scan is <c>O(world area)</c>: at 32000² the overview is 250000 chunks ×
/// 4096 tiles ≈ 1.02e9 classifications, which is why the first overview request
/// stalled for over a minute and, holding the world write lock, stalled the tick
/// loop with it.
/// </para>
/// </summary>
public static class ChunkTerrain
{
    /// <summary>
    /// The terrain covering the most tiles of <paramref name="chunk"/>, using the
    /// same tie-break as the historical scan: Water &gt; Road &gt; Land, so a water
    /// body is never hidden by a road that ties it. "None" is only reachable for a
    /// chunk entirely outside the world.
    /// </summary>
    public static string Dominant(GeneratedMap layout, MapBounds chunk)
    {
        var area = chunk.Area;
        if (area <= 0)
            return "None";

        var spacing = Math.Max(4, layout.RoadSpacing);
        var roadX = CountMultiples(chunk.MinX, chunk.MaxX, spacing);
        var roadY = CountMultiples(chunk.MinY, chunk.MaxY, spacing);
        var roadGrid = (long)roadX * chunk.Height + (long)roadY * chunk.Width - (long)roadX * roadY;

        // land = area - roadGrid is a strict majority (and Road ≤ roadGrid and
        // Water ≤ roadGrid can therefore not tie it) exactly when this holds. The
        // chunk must also lie wholly inside the world, or the out-of-bounds tiles
        // the shortcut does not count could change the winner.
        if (layout.Options.Bounds.Contains(chunk) && 2 * roadGrid < area)
            return "Land";

        return ScanDominant(layout, chunk);
    }

    /// <summary>
    /// Exact per-tile counts, kept for the chunks the O(1) path cannot decide. This
    /// is the pre-existing scan, so the two paths agree by construction.
    /// </summary>
    private static string ScanDominant(GeneratedMap layout, MapBounds chunk)
    {
        long land = 0, road = 0, water = 0, none = 0;
        for (var y = chunk.MinY; y <= chunk.MaxY; y++)
        {
            for (var x = chunk.MinX; x <= chunk.MaxX; x++)
            {
                var flags = layout.FlagsAt(new TileCoord(x, y));
                if ((flags & TileFlags.Water) != 0)
                    water++;
                else if ((flags & TileFlags.Road) != 0)
                    road++;
                else if ((flags & TileFlags.Land) != 0)
                    land++;
                else
                    none++;
            }
        }

        if (water >= road && water >= land && water >= none)
            return "Water";
        if (road >= land && road >= none)
            return "Road";
        if (land >= none)
            return "Land";
        return "None";
    }

    /// <summary>Inclusive count of multiples of <paramref name="spacing"/> in <c>[from, to]</c>.</summary>
    private static int CountMultiples(int from, int to, int spacing)
    {
        if (to < from)
            return 0;

        var lower = CeilDiv(from, spacing);
        var upper = FloorDiv(to, spacing);
        return upper < lower ? 0 : upper - lower + 1;
    }

    private static int FloorDiv(int value, int divisor)
    {
        var q = value / divisor;
        if (value % divisor != 0 && (value < 0) != (divisor < 0))
            q--;
        return q;
    }

    private static int CeilDiv(int value, int divisor) => -FloorDiv(-value, divisor);
}
