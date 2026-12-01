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

        var network = layout.RoadNetwork;

        // O(1) fast path: the chunk is one full, aligned bucket chunk, wholly inside
        // the world, and its tiles lie in a single road region with a uniform jitter
        // cell — so the region's lattice is one closed-form pitch. Land is then a
        // strict majority of a provable bound: lattice roads plus the segment tiles
        // (a safe over-count) plus water (bounded by the RoadSpacing lattice, since
        // the water predicate only ever fires on it) cannot together reach half the
        // chunk. Only when that proof fails does the exact scan below run, which is
        // the pre-existing fallback (edge slivers, the 4-tile pitch floor, a chunk
        // straddling a region boundary, or a genuinely road-heavy chunk).
        if (network is not null &&
            layout.Options.Bounds.Contains(chunk) &&
            network.IsBucketAligned(chunk) &&
            network.TryUniformRegion(chunk, out var region))
        {
            var pitch = region switch
            {
                MapRegion.Core or MapRegion.Residential => Math.Max(4, layout.RoadSpacing),
                MapRegion.Industrial => network.IndustrialSpacing,
                _ => 0 // Nature — no lattice.
            };

            var latticeRoad = pitch == 0 ? 0L : LatticeCount(chunk, pitch);
            var segmentRoad = network.SegmentTileUpperBound(chunk.MinX, chunk.MinY);
            var waterMax = LatticeCount(chunk, Math.Max(4, layout.RoadSpacing));

            if (area > 2 * latticeRoad + 2 * segmentRoad + waterMax &&
                area > latticeRoad + segmentRoad + 2 * waterMax)
            {
                return "Land";
            }
        }

        return ScanDominant(layout, chunk);
    }

    /// <summary>
    /// The number of tiles of <paramref name="chunk"/> that are NOT plain land - the road
    /// lattice plus the stored road segments. Water rides the lattice, so it is already
    /// inside the lattice count. This is the summary the coarse overview publishes: a
    /// fraction that SURVIVES downsampling, where the majority terrain cannot (roads are
    /// ~3.5% of tiles, so they can never dominate a 4096-tile cell).
    ///
    /// <para>
    /// It uses the same O(1) fast path as <see cref="Dominant"/>: a uniform-region,
    /// bucket-aligned, in-bounds chunk's lattice is counted in closed form and its segment
    /// tiles come from the network's own per-chunk bucket, so the whole raster stays
    /// O(chunks) instead of O(world area). Only a chunk the closed form cannot describe
    /// (an edge sliver, the 4-tile pitch floor, a chunk straddling a region boundary)
    /// falls back to the exact per-tile scan. The fast-path result is an estimate within a
    /// few percent of the exact footprint (it double-counts a segment tile that also lies
    /// on the lattice, and the segment distance test reaches a tile or two past the
    /// rasterised span) - measured class agreement against the exact scan is 99.7% at
    /// 32000x32000 - which is harmless for a quantised density class.
    /// </para>
    /// </summary>
    public static long BuiltTiles(GeneratedMap layout, MapBounds chunk)
    {
        var area = chunk.Area;
        if (area <= 0)
            return 0;

        // The production pipeline's road model is axis-aligned bands and junction boxes, so its
        // clipped-area bound is the same O(bands in the bucket) summary the legacy lattice gave.
        // It counts road tiles only; water is a separate raster layer and is not included here.
        // That is deliberate: the overview's "built" fraction is a road-density summary, and water
        // is a small fraction of the pipeline world. The exact scan below still includes water.
        if (layout.PipelineRoads is not null && layout.Options.Bounds.Contains(chunk))
            return Math.Min(area, layout.PipelineRoads.BuiltUpperBound(chunk));

        var network = layout.RoadNetwork;

        if (network is not null &&
            layout.Options.Bounds.Contains(chunk) &&
            network.IsBucketAligned(chunk) &&
            network.TryUniformRegion(chunk, out var region))
        {
            var pitch = region switch
            {
                MapRegion.Core or MapRegion.Residential => Math.Max(4, layout.RoadSpacing),
                MapRegion.Industrial => network.IndustrialSpacing,
                _ => 0 // Nature - no lattice.
            };

            var lattice = pitch == 0 ? 0L : LatticeCount(chunk, pitch);
            var segments = network.SegmentTileCount(chunk.MinX, chunk.MinY);
            return Math.Min(area, lattice + segments);
        }

        return ScanBuilt(layout, chunk);
    }

    /// <summary>
    /// The quantised overview class of a cell, from the fraction of it that is built
    /// (the road lattice plus the stored segments). The thresholds are calibrated to the
    /// default <c>RoadSpacing</c> = 24: a 64-tile chunk wholly inside the dense grid
    /// carries 6.15%-9.16% lattice (two to three lattice lines per axis), so
    /// <c>Settled</c> covers the dense grid and <c>Dense</c> sits just above it, catching
    /// the core's arterials and ring collectors; the coarser industrial lattice lands in
    /// <c>Sparse</c>, and empty country is <c>Wild</c>. Pure data - the client owns the
    /// palette.
    /// </summary>
    public static string Classify(long built, long area) => area <= 0
        ? "None"
        : (built / (double)area) switch
        {
            <= 0.0 => "Wild",
            <= 0.055 => "Sparse",
            <= 0.095 => "Settled",
            _ => "Dense"
        };

    /// <summary>
    /// Exact count of the road-or-water tiles of <paramref name="chunk"/>, kept for the
    /// chunks the O(1) path cannot describe. The two paths agree by construction on the
    /// lattice; the fast path may over-count only where a segment tile also lies on the
    /// lattice.
    /// </summary>
    private static long ScanBuilt(GeneratedMap layout, MapBounds chunk)
    {
        long built = 0;
        for (var y = chunk.MinY; y <= chunk.MaxY; y++)
        {
            for (var x = chunk.MinX; x <= chunk.MaxX; x++)
            {
                var flags = layout.FlagsAt(new TileCoord(x, y));
                if ((flags & (TileFlags.Road | TileFlags.Water)) != 0)
                    built++;
            }
        }

        return built;
    }

    /// <summary>
    /// Closed-form count of the tiles of <paramref name="chunk"/> that lie on a
    /// <c>pitch</c> lattice (<c>x % pitch == 0 || y % pitch == 0</c>) — the same
    /// count the historic scan produced for a uniform lattice.
    /// </summary>
    private static long LatticeCount(MapBounds chunk, int pitch)
    {
        var columns = CountMultiples(chunk.MinX, chunk.MaxX, pitch);
        var rows = CountMultiples(chunk.MinY, chunk.MaxY, pitch);
        return (long)columns * chunk.Height + (long)rows * chunk.Width - (long)columns * rows;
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
