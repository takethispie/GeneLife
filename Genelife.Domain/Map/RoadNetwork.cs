using System.Runtime.CompilerServices;

namespace Genelife.Map;

/// <summary>
/// The tiered road network of <c>docs/research/road-network-zoning.md</c> §6.2–6.4:
/// a density/region field as a pure seeded function (no storage), plus a compact,
/// class-tagged <see cref="RoadSegment"/> list generated once per world and
/// bucketed by chunk so <see cref="MapGenerator"/>'s per-tile <c>Classify</c> stays
/// O(1)-amortised — region lookup → density → "near a segment?" → the existing
/// lot/building logic.
///
/// <para>
/// The four region classes and their road structure (§6.3):
/// </para>
/// <list type="bullet">
/// <item><description><b>Core</b> — arterials radiating from the centre to
/// landmarks, concentric ring collectors, and the dense local grid (the current
/// <see cref="MapGenerationOptions.RoadSpacing"/> lattice, kept deliberately — the
/// PO wants that regularity in the centre).</description></item>
/// <item><description><b>Residential</b> — the current lattice, unchanged at
/// <see cref="MapGenerationOptions.RoadSpacing"/>. This is why the performance
/// story does not regress: the bulk of the settled area keeps the regular structure
/// the RLE and the overview both like. No segments are placed here.</description></item>
/// <item><description><b>Industrial</b> — a coarser lattice (a larger pitch) plus a
/// few routing-driven links.</description></item>
/// <item><description><b>Nature</b> — no lattice at all; only least-cost routed
/// lanes connecting neighbouring settlements, zero roads inside large parks and none
/// across water except at a bridge.</description></item>
/// </list>
///
/// <para>
/// <b>Determinism (§3).</b> Every random draw comes from a named, seed-derived
/// stream (<see cref="Noise01"/> over <c>(x, y, seed ^ tag)</c>), the least-cost
/// router is a deterministic A* with a fixed neighbour order and a total-order
/// tie-break, and no floating-point accumulation order is observable — so the same
/// seed reproduces the same segments, chunk by chunk, cross-process.
/// </para>
/// </summary>
public sealed class RoadNetwork
{
    // Named, seed-derived noise streams (§3): a change to one region rule must never
    // silently move another's geometry.
    private const int SeedRegion = 0x52454720;  // 'REG '
    private const int SeedAngle = 0x414E4720;   // 'ANG '
    private const int SeedRadius = 0x52414420;  // 'RAD '
    private const int SeedAnchor = 0x414E4320;  // 'ANC '

    /// <summary>The chunk edge the segment list is bucketed by. Mirrors
    /// <c>MapChunkProtocol.ChunkSize</c> (which lives in <c>Genelife.Contracts</c>,
    /// a layer the Domain cannot reference); the chunk-cell test in the C# tests
    /// asserts the two stay equal.</summary>
    internal const int BucketChunkSize = 64;

    /// <summary><c>log2(BucketChunkSize)</c> — the chunk of a tile is a shift, not a
    /// division, on the hot path.</summary>
    private const int ChunkShift = 6;

    /// <summary>Longest straight piece a generated polyline is split into before it
    /// is stored, so one segment's chunk bounding box stays small and the by-chunk
    /// lookup stays cheap.</summary>
    private const int MaxSegmentLength = 48;

    /// <summary>Half-width (in tiles) of the road a segment draws — a tile is a
    /// segment tile when its centre lies within this of the segment.</summary>
    private const double SegmentTolerance = 0.5;

    private readonly MapOptions options;
    private readonly MapGenerationOptions generation;
    private readonly Func<int, int, bool> isWater;

    private readonly double centreX;
    private readonly double centreY;
    private readonly double halfWidth;
    private readonly double halfHeight;
    private readonly double invHalfWidth;
    private readonly double invHalfHeight;
    private readonly int spacing;
    private readonly int industrialSpacing;

    // Precomputed band bounds for the hash-free fast path: a tile whose squared
    // distance is inside [radius - jitterMax]² is in the band no matter what the
    // jitter is, and beyond [radius + jitterMax]² it is out no matter what. Only the
    // thin annuli between need the jitter hash (and so the coarse-cell division).
    private readonly double coreLoSq;
    private readonly double coreHiSq;
    private readonly double residentialLoSq;
    private readonly double residentialHiSq;
    private readonly double industrialLoSq;
    private readonly double industrialHiSq;

    private readonly List<RoadSegment> segments = new();
    private readonly Dictionary<int, List<int>> bucket = new();
    private readonly Dictionary<int, int> segmentTilesByChunk = new();
    private readonly Dictionary<int, int> segmentCountByChunk = new();
    private readonly int chunkCols;
    private readonly int chunkRows;

    // One bool per chunk: the fast reject that keeps the segment lookup off the
    // hot path for the ~99% of tiles whose chunk holds no segment. Indexed by
    // (chunkY * chunkCols + chunkX); BucketChunkSize is a power of two, so the
    // chunk of a tile is a shift, not a division.
    private readonly bool[] chunkHasSegments;

    private RoadNetwork(
        MapOptions options,
        MapGenerationOptions generation,
        Func<int, int, bool> isWater)
    {
        this.options = options;
        this.generation = generation;
        this.isWater = isWater;

        var bounds = options.Bounds;
        centreX = (bounds.MinX + bounds.MaxX) / 2.0;
        centreY = (bounds.MinY + bounds.MaxY) / 2.0;
        halfWidth = Math.Max(1.0, bounds.Width / 2.0);
        halfHeight = Math.Max(1.0, bounds.Height / 2.0);
        invHalfWidth = 1.0 / halfWidth;
        invHalfHeight = 1.0 / halfHeight;
        spacing = Math.Max(4, generation.RoadSpacing);
        industrialSpacing = Math.Max(spacing + 1, spacing * Math.Max(1, generation.IndustrialSpacingMultiplier));

        var jm = generation.RingJitter;
        coreLoSq = Sqr(Math.Max(0.0, generation.CoreRadius - jm));
        coreHiSq = Sqr(generation.CoreRadius + jm);
        residentialLoSq = Sqr(Math.Max(0.0, generation.ResidentialRadius - jm));
        residentialHiSq = Sqr(generation.ResidentialRadius + jm);
        industrialLoSq = Sqr(Math.Max(0.0, generation.IndustrialRadius - jm));
        industrialHiSq = Sqr(generation.IndustrialRadius + jm);

        chunkCols = (bounds.Width + BucketChunkSize - 1) / BucketChunkSize;
        chunkRows = (bounds.Height + BucketChunkSize - 1) / BucketChunkSize;
        chunkHasSegments = new bool[chunkCols * chunkRows];

        Build();
    }

    /// <summary>Builds the network once per world from the world's own seed and the
    /// pure water predicate (a delegate so this type stays independent of the
    /// generator's private <c>WaterField</c>).</summary>
    public static RoadNetwork Build(
        MapOptions options,
        MapGenerationOptions generation,
        Func<int, int, bool> isWater) =>
        new(options, generation, isWater);

    /// <summary>The generated segments, in creation order — exposed for the
    /// determinism assertion (§8 measurement 4) and diagnostics.</summary>
    public IReadOnlyList<RoadSegment> Segments => segments;

    public int IndustrialSpacing => industrialSpacing;

    // ---- region / density field (§6.2, §6.4) --------------------------------

    /// <summary>
    /// The road region of a coordinate — a pure function of <c>(x, y, seed)</c>:
    /// the normalised distance from the world centre, pushed in and out by the
    /// coarse-hash jitter so the band edges read as organic districts, then banded
    /// core → residential → industrial → nature. No storage.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public MapRegion RegionAt(int x, int y)
    {
        var nx = (x - centreX) * invHalfWidth;
        var ny = (y - centreY) * invHalfHeight;
        var d2 = nx * nx + ny * ny;

        // Hash-free fast path (the common case): far from every band boundary the
        // jitter cannot change the band, so the coarse-hash draw is skipped.
        if (d2 < coreLoSq)
            return MapRegion.Core;
        if (d2 > coreHiSq)
        {
            if (d2 < residentialLoSq)
                return MapRegion.Residential;
            if (d2 > residentialHiSq)
            {
                if (d2 < industrialLoSq)
                    return MapRegion.Industrial;
                if (d2 > industrialHiSq)
                    return MapRegion.Nature;
            }
        }

        // In a boundary annulus the jitter decides the band. Banded on the squared
        // distance so this path never calls sqrt either.
        var cell = Math.Max(1, generation.ZoneCellSize);
        var jitter = (Noise01(FloorDiv(x, cell), FloorDiv(y, cell), options.Seed ^ SeedRegion) - 0.5)
                     * 2.0 * generation.RingJitter;

        var core = generation.CoreRadius - jitter;
        if (core > 0 && d2 < core * core)
            return MapRegion.Core;
        var residential = generation.ResidentialRadius - jitter;
        if (residential > 0 && d2 < residential * residential)
            return MapRegion.Residential;
        var industrial = generation.IndustrialRadius - jitter;
        if (industrial > 0 && d2 < industrial * industrial)
            return MapRegion.Industrial;
        return MapRegion.Nature;
    }

    /// <summary>The region's regular lattice, if it has one: the dense
    /// <see cref="MapGenerationOptions.RoadSpacing"/> grid in the core and
    /// residential bands, a coarser pitch in the industrial band, and none in
    /// nature (§6.3).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsLatticeRoad(int x, int y)
    {
        switch (RegionAt(x, y))
        {
            case MapRegion.Core:
            case MapRegion.Residential:
                return Mod(x, spacing) == 0 || Mod(y, spacing) == 0;
            case MapRegion.Industrial:
                return Mod(x, industrialSpacing) == 0 || Mod(y, industrialSpacing) == 0;
            default:
                return false; // Nature — no lattice.
        }
    }

    /// <summary>
    /// Whether a tile is drawn by a stored segment. Segments win over water (a
    /// segment tile that is also water is a <b>bridge</b>), which is how "none
    /// across water except at bridges" is expressed — the routed lanes are told
    /// water is expensive, so they cross only where the cost allows.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsSegmentRoad(int x, int y)
    {
        var index = ChunkIndexAt(x, y);
        if (index < 0 || !chunkHasSegments[index])
            return false;

        if (!bucket.TryGetValue(index, out var list))
            return false;

        foreach (var segmentIndex in list)
        {
            var s = segments[segmentIndex];
            if (PointSegmentDistanceSquared(x, y, s) <= SegmentTolerance * SegmentTolerance)
                return true;
        }

        return false;
    }

    /// <summary>
    /// True when a whole chunk falls in one region with a uniform jitter cell, so
    /// the region lattice inside it is a single closed-form pitch. Used by
    /// <see cref="ChunkTerrain"/> to keep the overview O(1); a false return just
    /// means the chunk falls back to the exact scan.
    /// </summary>
    public bool TryUniformRegion(MapBounds chunk, out MapRegion region)
    {
        region = MapRegion.Core;
        if (chunk.Width <= 0 || chunk.Height <= 0)
            return false;

        var cell = Math.Max(1, generation.ZoneCellSize);
        var cellX = FloorDiv(chunk.MinX, cell);
        var cellY = FloorDiv(chunk.MinY, cell);
        if (cellX != FloorDiv(chunk.MaxX, cell) || cellY != FloorDiv(chunk.MaxY, cell))
            return false;

        var r = RegionAt(chunk.MinX, chunk.MinY);
        if (RegionAt(chunk.MaxX, chunk.MinY) != r ||
            RegionAt(chunk.MinX, chunk.MaxY) != r ||
            RegionAt(chunk.MaxX, chunk.MaxY) != r ||
            RegionAt((chunk.MinX + chunk.MaxX) / 2, (chunk.MinY + chunk.MaxY) / 2) != r)
        {
            return false;
        }

        region = r;
        return true;
    }

    /// <summary>
    /// True when <paramref name="chunk"/> is exactly one bucket chunk (the 64-tile
    /// chunk cell the segment list is bucketed by), aligned to the world's min
    /// corner — the shape <see cref="SegmentTileUpperBound"/> is keyed on.
    /// </summary>
    public bool IsBucketAligned(MapBounds chunk) =>
        chunk.Width == BucketChunkSize &&
        chunk.Height == BucketChunkSize &&
        (chunk.MinX - options.Bounds.MinX) % BucketChunkSize == 0 &&
        (chunk.MinY - options.Bounds.MinY) % BucketChunkSize == 0;

    /// <summary>
    /// A safe <b>upper bound</b> on the number of tiles a chunk's segments cover —
    /// the exact rasterised count plus a small per-segment margin for the tiles the
    /// distance test may add at a segment's ends. A safe over-count is what lets
    /// <see cref="ChunkTerrain"/>'s "Land is a strict majority" proof stay sound.
    /// </summary>
    public int SegmentTileUpperBound(int chunkMinX, int chunkMinY)
    {
        var key = ChunkIndexFromMin(chunkMinX, chunkMinY);
        var tiles = segmentTilesByChunk.TryGetValue(key, out var t) ? t : 0;
        var count = segmentCountByChunk.TryGetValue(key, out var c) ? c : 0;
        // A 1-tile segment band, with a margin for the tiles the distance test adds
        // at a segment's ends — a safe over-count, which is what keeps the
        // "Land is a strict majority" proof sound.
        return tiles * 2 + 2 * count;
    }

    /// <summary>
    /// The number of segment tiles the network rasterises inside the chunk whose min
    /// corner is <paramref name="chunkMinX"/>,<paramref name="chunkMinY"/> — the exact
    /// Bresenham count. <see cref="ChunkTerrain.BuiltTiles"/> adds it to a chunk's
    /// closed-form lattice count to get the chunk's built footprint. Only meaningful for
    /// a bucket-aligned chunk (see <see cref="IsBucketAligned"/>).
    /// </summary>
    public int SegmentTileCount(int chunkMinX, int chunkMinY)
    {
        var key = ChunkIndexFromMin(chunkMinX, chunkMinY);
        return segmentTilesByChunk.TryGetValue(key, out var tiles) ? tiles : 0;
    }

    // ---- generation ---------------------------------------------------------

    private void Build()
    {
        var bounds = options.Bounds;

        // Arterials: boulevards radiating from the centre to landmarks on the core
        // boundary (§6.3).
        var landmarks = new List<(double X, double Y)>();
        var landmarkCount = Math.Max(3, generation.ArterialCount);
        var coreRx = generation.CoreRadius * halfWidth;
        var coreRy = generation.CoreRadius * halfHeight;
        for (var i = 0; i < landmarkCount; i++)
        {
            var angle = Angle(i, landmarkCount, SeedAngle);
            var rn = 0.85 + 0.30 * Noise01(i, 2, options.Seed ^ SeedRadius);
            landmarks.Add((centreX + rn * coreRx * Math.Cos(angle), centreY + rn * coreRy * Math.Sin(angle)));
        }

        foreach (var (x, y) in landmarks)
            AddPolyline(new[] { (centreX, centreY), (x, y) }, RoadClass.Arterial);

        // Ring collectors: concentric distributors inside the core.
        var rings = Math.Max(0, generation.CollectorRings);
        for (var k = 1; k <= rings; k++)
        {
            var rf = k / (double)(rings + 1);
            AddRing(centreX, centreY, rf * coreRx, rf * coreRy, RoadClass.Collector);
        }

        // Settlement anchors: an inner (industrial) ring and an outer (nature) ring.
        // Lanes connect neighbouring settlements (§6.3) — a routed ring plus radial
        // links, classed by the region they run through.
        var outerCount = Math.Max(3, generation.OuterAnchorCount);
        var industrial = new List<(int X, int Y)>(outerCount);
        var nature = new List<(int X, int Y)>(outerCount);
        var industrialFactor = (generation.ResidentialRadius + generation.IndustrialRadius) / 2.0;
        for (var i = 0; i < outerCount; i++)
        {
            var angle = Angle(i, outerCount, SeedAngle ^ SeedAnchor);
            var rn = 0.95 + 0.10 * Noise01(i, 5, options.Seed ^ SeedAnchor);

            industrial.Add(ClampTile(
                centreX + rn * industrialFactor * halfWidth * Math.Cos(angle),
                centreY + rn * industrialFactor * halfHeight * Math.Sin(angle),
                bounds));

            nature.Add(ClampTile(
                centreX + rn * halfWidth * Math.Cos(angle),
                centreY + rn * halfHeight * Math.Sin(angle),
                bounds));
        }

        for (var i = 0; i < outerCount; i++)
        {
            var next = (i + 1) % outerCount;
            Route(industrial[i], industrial[next]);
            Route(nature[i], nature[next]);
            Route(industrial[i], nature[i]);
        }
    }

    private void AddRing(double cx, double cy, double rx, double ry, RoadClass cls)
    {
        const int samples = 32;
        var points = new (double X, double Y)[samples + 1];
        for (var j = 0; j <= samples; j++)
        {
            var theta = 2.0 * Math.PI * j / samples;
            points[j] = (cx + rx * Math.Cos(theta), cy + ry * Math.Sin(theta));
        }

        AddPolyline(points, cls);
    }

    /// <summary>Least-cost route between two settlement anchors, classed by the
    /// region at the midpoint, then stored as short segments.</summary>
    private void Route((int X, int Y) from, (int X, int Y) to)
    {
        var path = LeastCostPath(from, to);
        if (path.Count < 2)
            return;

        var mid = path[path.Count / 2];
        var cls = RegionAt(mid.X, mid.Y) == MapRegion.Nature ? RoadClass.NatureLane : RoadClass.IndustrialLink;
        AddPath(path, cls);
    }

    private void AddPath(IReadOnlyList<(int X, int Y)> points, RoadClass cls)
    {
        var converted = new (double X, double Y)[points.Count];
        for (var i = 0; i < points.Count; i++)
            converted[i] = (points[i].X, points[i].Y);
        AddPolyline(converted, cls);
    }

    /// <summary>
    /// A* over a coarse grid whose step scales with the world, so routing cost is
    /// bounded regardless of extent (§8 measurement 3 — no growth with world size).
    /// The step crosses water tiles at a high but finite cost, so a lane bends
    /// around water and only bridges it where the crossing is unavoidable.
    /// </summary>
    private List<(int X, int Y)> LeastCostPath((int X, int Y) from, (int X, int Y) to)
    {
        var bounds = options.Bounds;
        var step = Math.Max(4, (int)Math.Round(Math.Max(bounds.Width, bounds.Height) / 320.0));
        var gw = (bounds.Width + step - 1) / step + 1;
        var gh = (bounds.Height + step - 1) / step + 1;
        var total = gw * gh;

        int NodeX(int n) => n % gw;
        int NodeY(int n) => n / gw;
        int NodeOf(int x, int y) => y * gw + x;
        int TileX(int n) => bounds.MinX + NodeX(n) * step;
        int TileY(int n) => bounds.MinY + NodeY(n) * step;

        int Nearest(double x, double y)
        {
            var gx = (int)Math.Round((x - bounds.MinX) / step);
            var gy = (int)Math.Round((y - bounds.MinY) / step);
            gx = Math.Clamp(gx, 0, gw - 1);
            gy = Math.Clamp(gy, 0, gh - 1);
            return NodeOf(gx, gy);
        }

        var start = Nearest(from.X, from.Y);
        var goal = Nearest(to.X, to.Y);

        var gScore = new double[total];
        var cameFrom = new int[total];
        var closed = new bool[total];
        Array.Fill(gScore, double.PositiveInfinity);
        Array.Fill(cameFrom, -1);

        var heap = new MinHeap();
        gScore[start] = 0;
        heap.Push(Heuristic(start, goal, step, NodeX, NodeY), start);

        Span<int> dxs = stackalloc int[8] { 1, -1, 0, 0, 1, 1, -1, -1 };
        Span<int> dys = stackalloc int[8] { 0, 0, 1, -1, 1, -1, 1, -1 };

        while (heap.Count > 0)
        {
            var current = heap.Pop();
            if (current == goal)
                break;
            if (closed[current])
                continue;
            closed[current] = true;

            var cx = NodeX(current);
            var cy = NodeY(current);
            for (var d = 0; d < 8; d++)
            {
                var nx = cx + dxs[d];
                var ny = cy + dys[d];
                if (nx < 0 || ny < 0 || nx >= gw || ny >= gh)
                    continue;

                var neighbour = NodeOf(nx, ny);
                if (closed[neighbour])
                    continue;

                var tentative = gScore[current] + StepCost(TileX(current), TileY(current), TileX(neighbour), TileY(neighbour));
                if (tentative < gScore[neighbour])
                {
                    gScore[neighbour] = tentative;
                    cameFrom[neighbour] = current;
                    heap.Push(tentative + Heuristic(neighbour, goal, step, NodeX, NodeY), neighbour);
                }
            }
        }

        var result = new List<(int X, int Y)>();
        for (var n = goal; n != -1; n = cameFrom[n])
        {
            result.Add((TileX(n), TileY(n)));
            if (n == start)
                break;
        }

        if (result.Count == 0 || result[^1] != (TileX(start), TileY(start)))
            return new List<(int X, int Y)> { from, to };

        result.Reverse();
        if (result[0] != from)
            result.Insert(0, from);
        if (result[^1] != to)
            result.Add(to);
        return result;
    }

    private double StepCost(int ax, int ay, int bx, int by)
    {
        var dx = bx - ax;
        var dy = by - ay;
        var baseCost = Math.Sqrt((double)dx * dx + (double)dy * dy);

        var samples = Math.Max(2, (int)(baseCost / 4.0));
        var water = 0;
        for (var s = 1; s <= samples; s++)
        {
            var x = ax + (int)Math.Round(dx * (double)s / samples);
            var y = ay + (int)Math.Round(dy * (double)s / samples);
            if (isWater(x, y))
                water++;
        }

        var penalty = generation.LaneWaterPenalty * water / samples;
        return baseCost * (1.0 + penalty);
    }

    private static double Heuristic(int a, int b, int step, Func<int, int> nodeX, Func<int, int> nodeY)
    {
        var dx = Math.Abs(nodeX(a) - nodeX(b)) * (double)step;
        var dy = Math.Abs(nodeY(a) - nodeY(b)) * (double)step;
        var min = Math.Min(dx, dy);
        var max = Math.Max(dx, dy);
        return max + (Math.Sqrt(2.0) - 1.0) * min;
    }

    private void AddPolyline(IReadOnlyList<(double X, double Y)> points, RoadClass cls)
    {
        for (var i = 0; i + 1 < points.Count; i++)
        {
            var x1 = (int)Math.Round(points[i].X);
            var y1 = (int)Math.Round(points[i].Y);
            var x2 = (int)Math.Round(points[i + 1].X);
            var y2 = (int)Math.Round(points[i + 1].Y);

            var dx = x2 - x1;
            var dy = y2 - y1;
            var length = Math.Sqrt((double)dx * dx + (double)dy * dy);
            var pieces = Math.Max(1, (int)Math.Ceiling(length / MaxSegmentLength));
            var px = x1;
            var py = y1;
            for (var p = 1; p <= pieces; p++)
            {
                var nx = x1 + (int)Math.Round(dx * (double)p / pieces);
                var ny = y1 + (int)Math.Round(dy * (double)p / pieces);
                if (nx != px || ny != py)
                    AddSegment(px, py, nx, ny, cls);
                px = nx;
                py = ny;
            }
        }
    }

    private void AddSegment(int x1, int y1, int x2, int y2, RoadClass cls)
    {
        var index = segments.Count;
        segments.Add(new RoadSegment(x1, y1, x2, y2, cls));

        // Rasterise the segment (Bresenham) to count its tiles per chunk and to
        // bucket the segment into every chunk in its bounding box (a ±1 margin so a
        // tile in a neighbouring chunk whose nearest point is over the boundary
        // still finds it).
        var minX = Math.Min(x1, x2);
        var maxX = Math.Max(x1, x2);
        var minY = Math.Min(y1, y2);
        var maxY = Math.Max(y1, y2);

        var bounds = options.Bounds;
        var cxMin = Math.Max(0, (minX - 1 - bounds.MinX) >> ChunkShift);
        var cxMax = Math.Min(chunkCols - 1, (maxX + 1 - bounds.MinX) >> ChunkShift);
        var cyMin = Math.Max(0, (minY - 1 - bounds.MinY) >> ChunkShift);
        var cyMax = Math.Min(chunkRows - 1, (maxY + 1 - bounds.MinY) >> ChunkShift);
        for (var cy = cyMin; cy <= cyMax; cy++)
        {
            for (var cx = cxMin; cx <= cxMax; cx++)
            {
                var key = cy * chunkCols + cx;
                chunkHasSegments[key] = true;
                if (!bucket.TryGetValue(key, out var list))
                {
                    list = new List<int>(1);
                    bucket[key] = list;
                }
                list.Add(index);
                segmentCountByChunk[key] = segmentCountByChunk.TryGetValue(key, out var c) ? c + 1 : 1;
            }
        }

        var (tx, ty) = (x1, y1);
        var ddx = Math.Abs(x2 - x1);
        var ddy = Math.Abs(y2 - y1);
        var sx = x1 < x2 ? 1 : -1;
        var sy = y1 < y2 ? 1 : -1;
        var err = ddx - ddy;
        while (true)
        {
            var key = ChunkIndexAt(tx, ty);
            if (key >= 0)
                segmentTilesByChunk[key] = segmentTilesByChunk.TryGetValue(key, out var t) ? t + 1 : 1;
            if (tx == x2 && ty == y2)
                break;
            var e2 = 2 * err;
            if (e2 > -ddy)
            {
                err -= ddy;
                tx += sx;
            }
            if (e2 < ddx)
            {
                err += ddx;
                ty += sy;
            }
        }
    }

    // ---- helpers ------------------------------------------------------------

    private double Angle(int index, int count, int seed)
    {
        var baseAngle = 2.0 * Math.PI * index / count;
        var jitter = (Noise01(index, 7, options.Seed ^ seed) - 0.5) * (2.0 * Math.PI / count) * 0.6;
        return baseAngle + jitter;
    }

    private static (int X, int Y) ClampTile(double x, double y, MapBounds bounds) =>
        (Math.Clamp((int)Math.Round(x), bounds.MinX, bounds.MaxX),
         Math.Clamp((int)Math.Round(y), bounds.MinY, bounds.MaxY));

    private static double PointSegmentDistanceSquared(int px, int py, RoadSegment s)
    {
        double vx = s.X2 - s.X1;
        double vy = s.Y2 - s.Y1;
        double wx = px - s.X1;
        double wy = py - s.Y1;
        var lenSq = vx * vx + vy * vy;
        if (lenSq <= double.Epsilon)
        {
            var ex = px - s.X1;
            var ey = py - s.Y1;
            return ex * ex + ey * ey;
        }

        var t = (wx * vx + wy * vy) / lenSq;
        t = Math.Clamp(t, 0.0, 1.0);
        var projX = s.X1 + t * vx;
        var projY = s.Y1 + t * vy;
        var dx = px - projX;
        var dy = py - projY;
        return dx * dx + dy * dy;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ChunkIndexAt(int tileX, int tileY)
    {
        var bounds = options.Bounds;
        var cx = (tileX - bounds.MinX) >> ChunkShift;
        var cy = (tileY - bounds.MinY) >> ChunkShift;
        if (cx < 0 || cy < 0 || cx >= chunkCols || cy >= chunkRows)
            return -1;
        return cy * chunkCols + cx;
    }

    private int ChunkIndexFromMin(int chunkMinX, int chunkMinY)
    {
        var bounds = options.Bounds;
        var cx = (chunkMinX - bounds.MinX) >> ChunkShift;
        var cy = (chunkMinY - bounds.MinY) >> ChunkShift;
        return cy * chunkCols + cx;
    }

    private double Noise01(int x, int y, int seed)
    {
        var h = unchecked(
            (ulong)(uint)x * 0x9E3779B97F4A7C15UL ^
            (ulong)(uint)y * 0xC2B2AE3D27D4EB4FUL ^
            (ulong)(uint)seed * 0x165667B19E3779F9UL);
        h = Mix(h);
        return (h >> 11) * (1.0 / 9007199254740992.0);
    }

    private static ulong Mix(ulong z)
    {
        unchecked
        {
            z += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }

    private static int FloorDiv(int value, int divisor)
    {
        var q = value / divisor;
        if (value % divisor != 0 && (value < 0) != (divisor < 0))
            q--;
        return q;
    }

    private static int Mod(int value, int modulus)
    {
        var result = value % modulus;
        return result < 0 ? result + modulus : result;
    }

    private static double Sqr(double v) => v * v;

    /// <summary>A deterministic binary min-heap keyed by <c>(f, node)</c> — the node
    /// index is the tie-break, so equal-cost fronts expand in a fixed order (§3).</summary>
    private sealed class MinHeap
    {
        private double[] f = new double[64];
        private int[] node = new int[64];
        private int count;

        public int Count => count;

        public void Push(double priority, int value)
        {
            Ensure();
            f[count] = priority;
            node[count] = value;
            count++;
            SiftUp(count - 1);
        }

        public int Pop()
        {
            var top = node[0];
            count--;
            if (count > 0)
            {
                f[0] = f[count];
                node[0] = node[count];
                SiftDown(0);
            }
            return top;
        }

        private void Ensure()
        {
            if (count < f.Length)
                return;
            Array.Resize(ref f, f.Length * 2);
            Array.Resize(ref node, node.Length * 2);
        }

        private bool Less(int a, int b) => f[a] < f[b] || (f[a] == f[b] && node[a] < node[b]);

        private void SiftUp(int i)
        {
            while (i > 0)
            {
                var parent = (i - 1) / 2;
                if (!Less(i, parent))
                    break;
                Swap(i, parent);
                i = parent;
            }
        }

        private void SiftDown(int i)
        {
            while (true)
            {
                var left = 2 * i + 1;
                var right = left + 1;
                var smallest = i;
                if (left < count && Less(left, smallest))
                    smallest = left;
                if (right < count && Less(right, smallest))
                    smallest = right;
                if (smallest == i)
                    break;
                Swap(i, smallest);
                i = smallest;
            }
        }

        private void Swap(int a, int b)
        {
            (f[a], f[b]) = (f[b], f[a]);
            (node[a], node[b]) = (node[b], node[a]);
        }
    }
}
