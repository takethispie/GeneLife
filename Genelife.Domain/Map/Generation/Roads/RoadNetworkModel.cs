namespace Genelife.Map.Generation.Roads;

/// <summary>
/// A junction rectangle painted <b>last</b>, as the higher of the two meeting classes (§4). By
/// construction it is exactly <c>wVertical × wHorizontal</c> — the study's <c>wA × wB</c> junction box
/// (§2.1, §4.1). A tile inside a box is road even if it is a boulevard median, which is the §5
/// exception that stops a crossing road being severed.
/// </summary>
public readonly record struct JunctionBox(
    int MinX,
    int MinY,
    int MaxX,
    int MaxY,
    RoadClass VerticalClass,
    RoadClass HorizontalClass)
{
    public int Width => MaxX - MinX + 1;

    public int Height => MaxY - MinY + 1;

    /// <summary>The box is painted as the <b>higher</b> of the two classes (§4).</summary>
    public RoadClass Class => VerticalClass >= HorizontalClass ? VerticalClass : HorizontalClass;

    public bool Contains(int x, int y) => x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;
}

/// <summary>
/// The world-scale road network of pass 8: the road <b>graph</b> (the authority) plus the band
/// projection the chunk tier samples and the validator measures.
///
/// <para>
/// Every decision that shapes the mask is fixed here, once, from <c>(terrain, land use, seed)</c> — so
/// a chunk can be generated on demand and be byte-identical regardless of chunk size or chunk order.
/// <see cref="ClassAt"/> is the single per-tile classifier: the chunk pass and <see cref="Render"/>
/// both call it, so the on-demand world and the rendered mask cannot drift.
/// </para>
///
/// <para>
/// <b>Band union, then junction boxes.</b> A tile's class is the <c>max</c> of every band covering it;
/// a junction box is the <c>wA × wB</c> rectangle of a vertical/horizontal band pair, painted last as
/// the higher class, and is why the study calls band union "correct by construction" (§2.1, §4).
/// <b>Median exception.</b> Tiles inside a boulevard median are non-road unless they are inside a
/// junction box or covered by a perpendicular band (§5) — omitting the exception is the silent
/// boulevard-severing bug measured at 2 components.
/// </para>
/// </summary>
public sealed class RoadNetworkModel
{
    /// <summary>The chunk edge the band/junction index is bucketed by; mirrors the legacy road network's bucket.</summary>
    internal const int BucketChunkSize = 64;

    private const int ChunkShift = 6;

    private readonly Dictionary<int, List<int>> bandsByChunk = new();
    private readonly Dictionary<int, List<int>> junctionsByChunk = new();
    private readonly int chunkCols;
    private readonly int chunkRows;

    internal RoadNetworkModel(
        MapBounds bounds,
        RoadGraph graph,
        IReadOnlyList<RoadBand> bands,
        IReadOnlyList<JunctionBox> junctions)
    {
        Bounds = bounds;
        Graph = graph;
        Bands = bands;
        Junctions = junctions;

        chunkCols = (bounds.Width + BucketChunkSize - 1) / BucketChunkSize;
        chunkRows = (bounds.Height + BucketChunkSize - 1) / BucketChunkSize;

        for (var i = 0; i < bands.Count; i++)
            Bucket(bandsByChunk, bands[i].MinX, bands[i].MinY, bands[i].MaxX, bands[i].MaxY, i);

        for (var i = 0; i < junctions.Count; i++)
            Bucket(junctionsByChunk, junctions[i].MinX, junctions[i].MinY, junctions[i].MaxX, junctions[i].MaxY, i);
    }

    public MapBounds Bounds { get; }

    public RoadGraph Graph { get; }

    public IReadOnlyList<RoadBand> Bands { get; }

    public IReadOnlyList<JunctionBox> Junctions { get; }

    /// <summary>
    /// The road class at a tile, or null when the tile is not road. This is the one classifier: the
    /// chunk pass writes it and <see cref="Render"/> paints it, so the two cannot drift.
    /// </summary>
    public RoadClass? ClassAt(int x, int y)
    {
        if (!Bounds.Contains(new TileCoord(x, y)))
            return null;

        // Junction boxes are painted last, as the higher class — they win over band cover and over
        // the median exception (§4, §5).
        var boxIndices = BucketAt(junctionsByChunk, x, y);
        for (var i = 0; i < boxIndices.Count; i++)
        {
            var box = Junctions[boxIndices[i]];
            if (box.Contains(x, y))
                return box.Class;
        }

        var candidates = BucketAt(bandsByChunk, x, y);
        byte best = 0;
        for (var i = 0; i < candidates.Count; i++)
        {
            var band = Bands[candidates[i]];
            if (!band.Contains(x, y))
                continue;
            var value = (byte)((int)band.Class + 1);
            if (value > best)
                best = value;
        }

        if (best == 0)
            return null;

        return MedianExcluded(candidates, x, y) ? null : (RoadClass)(best - 1);
    }

    public bool IsRoadAt(int x, int y) => ClassAt(x, y) is not null;

    /// <summary>
    /// Whether any band or junction box overlaps <paramref name="region"/>. It deliberately
    /// ignores the median exception and the band union — a band merely overlapping the region is
    /// enough — so it is a cheap over-approximation of "a road tile may touch this region", with
    /// no tile reads. The lot placement search uses it to rule out a lot that cannot have road
    /// frontage in O(bands in the bucket) instead of reading ~200 footprint tiles: without it a
    /// product-extent population generation takes 344 s instead of a few seconds.
    /// </summary>
    public bool AnyRoadIn(MapBounds region)
    {
        if (region.Area <= 0 || !region.Intersects(Bounds))
            return false;

        var cxMin = Math.Clamp((region.MinX - Bounds.MinX) >> ChunkShift, 0, chunkCols - 1);
        var cxMax = Math.Clamp((region.MaxX - Bounds.MinX) >> ChunkShift, 0, chunkCols - 1);
        var cyMin = Math.Clamp((region.MinY - Bounds.MinY) >> ChunkShift, 0, chunkRows - 1);
        var cyMax = Math.Clamp((region.MaxY - Bounds.MinY) >> ChunkShift, 0, chunkRows - 1);

        for (var cy = cyMin; cy <= cyMax; cy++)
        {
            for (var cx = cxMin; cx <= cxMax; cx++)
            {
                var key = cy * chunkCols + cx;
                if (bandsByChunk.TryGetValue(key, out var bands))
                {
                    for (var i = 0; i < bands.Count; i++)
                        if (Overlaps(Bands[bands[i]], region))
                            return true;
                }

                if (junctionsByChunk.TryGetValue(key, out var boxes))
                {
                    for (var i = 0; i < boxes.Count; i++)
                        if (Overlaps(Junctions[boxes[i]], region))
                            return true;
                }
            }
        }

        return false;
    }

    private static bool Overlaps(RoadBand band, MapBounds region) =>
        band.MinX <= region.MaxX && band.MaxX >= region.MinX &&
        band.MinY <= region.MaxY && band.MaxY >= region.MinY;

    private static bool Overlaps(JunctionBox box, MapBounds region) =>
        box.MinX <= region.MaxX && box.MaxX >= region.MinX &&
        box.MinY <= region.MaxY && box.MaxY >= region.MinY;

    /// <summary>Renders the region into a dense mask by projecting every tile through <see cref="ClassAt"/>.</summary>
    public RoadMask Render(MapBounds region)
    {
        var mask = new RoadMask(region);
        for (var y = region.MinY; y <= region.MaxY; y++)
        {
            for (var x = region.MinX; x <= region.MaxX; x++)
            {
                var cls = ClassAt(x, y);
                mask[x, y] = cls is null ? (byte)0 : (byte)((int)cls.Value + 1);
            }
        }

        return mask;
    }

    /// <summary>Renders the whole world extent — used by the measurement harness on a bounded world.</summary>
    public RoadMask RenderWorld() => Render(Bounds);

    /// <summary>
    /// An upper bound on the number of road tiles in <paramref name="region"/>: the sum of the
    /// areas of every band and junction box clipped to the region. Bands and boxes are
    /// axis-aligned rectangles, so each clip is O(1); the union is not counted twice, so the
    /// sum is a bound rather than the exact footprint. The bucket index keeps the cost to the
    /// rectangles overlapping the region's buckets, not the whole world.
    ///
    /// <para>
    /// This is the pipeline's replacement for the legacy lattice's closed-form per-chunk count:
    /// <see cref="Genelife.Map.ChunkTerrain"/> uses it to keep the first map overview O(chunks)
    /// instead of re-introducing the O(world area) scan that stalled the tick loop.
    /// </para>
    /// </summary>
    public long BuiltUpperBound(MapBounds region)
    {
        if (region.Area <= 0 || !region.Intersects(Bounds))
            return 0;

        long total = 0;
        foreach (var index in BucketIndices(bandsByChunk, region))
            total += ClipArea(Bands[index], region);
        foreach (var index in BucketIndices(junctionsByChunk, region))
            total += ClipArea(Junctions[index], region);
        return total;
    }

    private static long ClipArea(RoadBand band, MapBounds region)
    {
        var minX = Math.Max(band.MinX, region.MinX);
        var maxX = Math.Min(band.MaxX, region.MaxX);
        var minY = Math.Max(band.MinY, region.MinY);
        var maxY = Math.Min(band.MaxY, region.MaxY);
        return minX > maxX || minY > maxY ? 0 : (long)(maxX - minX + 1) * (maxY - minY + 1);
    }

    private static long ClipArea(JunctionBox box, MapBounds region)
    {
        var minX = Math.Max(box.MinX, region.MinX);
        var maxX = Math.Min(box.MaxX, region.MaxX);
        var minY = Math.Max(box.MinY, region.MinY);
        var maxY = Math.Min(box.MaxY, region.MaxY);
        return minX > maxX || minY > maxY ? 0 : (long)(maxX - minX + 1) * (maxY - minY + 1);
    }

    private IEnumerable<int> BucketIndices(Dictionary<int, List<int>> map, MapBounds region)
    {
        var cxMin = Math.Clamp((region.MinX - Bounds.MinX) >> ChunkShift, 0, chunkCols - 1);
        var cxMax = Math.Clamp((region.MaxX - Bounds.MinX) >> ChunkShift, 0, chunkCols - 1);
        var cyMin = Math.Clamp((region.MinY - Bounds.MinY) >> ChunkShift, 0, chunkRows - 1);
        var cyMax = Math.Clamp((region.MaxY - Bounds.MinY) >> ChunkShift, 0, chunkRows - 1);

        var seen = new HashSet<int>();
        for (var cy = cyMin; cy <= cyMax; cy++)
        {
            for (var cx = cxMin; cx <= cxMax; cx++)
            {
                if (!map.TryGetValue(cy * chunkCols + cx, out var list))
                    continue;
                foreach (var index in list)
                {
                    if (seen.Add(index))
                        yield return index;
                }
            }
        }
    }

    private bool MedianExcluded(List<int> candidates, int x, int y)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            var band = Bands[candidates[i]];
            if (!band.HasMedian || !band.MedianBand().Contains(x, y))
                continue;

            // The median is reopened inside any junction box — expressed as "some perpendicular
            // band covers this tile" (§5). Without this, a crossing road is severed by the median.
            var reopened = false;
            for (var j = 0; j < candidates.Count; j++)
            {
                var other = Bands[candidates[j]];
                if (other.Orientation != band.Orientation && other.Contains(x, y))
                {
                    reopened = true;
                    break;
                }
            }

            if (!reopened)
                return true;
        }

        return false;
    }

    private void Bucket(Dictionary<int, List<int>> map, int minX, int minY, int maxX, int maxY, int index)
    {
        var cxMin = Math.Clamp((minX - Bounds.MinX) >> ChunkShift, 0, chunkCols - 1);
        var cxMax = Math.Clamp((maxX - Bounds.MinX) >> ChunkShift, 0, chunkCols - 1);
        var cyMin = Math.Clamp((minY - Bounds.MinY) >> ChunkShift, 0, chunkRows - 1);
        var cyMax = Math.Clamp((maxY - Bounds.MinY) >> ChunkShift, 0, chunkRows - 1);

        for (var cy = cyMin; cy <= cyMax; cy++)
        {
            for (var cx = cxMin; cx <= cxMax; cx++)
            {
                var key = cy * chunkCols + cx;
                if (!map.TryGetValue(key, out var list))
                {
                    list = new List<int>(2);
                    map[key] = list;
                }

                list.Add(index);
            }
        }
    }

    private List<int> BucketAt(Dictionary<int, List<int>> map, int x, int y)
    {
        var cx = (x - Bounds.MinX) >> ChunkShift;
        var cy = (y - Bounds.MinY) >> ChunkShift;
        if (cx < 0 || cy < 0 || cx >= chunkCols || cy >= chunkRows)
            return Empty;

        return map.TryGetValue(cy * chunkCols + cx, out var list) ? list : Empty;
    }

    private static readonly List<int> Empty = new();
}
