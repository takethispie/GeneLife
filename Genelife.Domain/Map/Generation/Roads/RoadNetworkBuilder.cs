using Genelife.Map.Generation.Settlement;
using Genelife.Map.Generation.Zoning;
using SettlementRecord = Genelife.Map.Generation.Settlement.Settlement;

namespace Genelife.Map.Generation.Roads;

/// <summary>
/// Pass 8 — the road network of a real city, not a lattice.
///
/// <para>
/// The study's §6.1 <b>hierarchical jittered grid</b> was three interleaved full-span lattices with
/// noise on them; a viewer read graph paper, not a city, and no line was more important than another.
/// This generator is instead built the way a city reads, in order of prominence:
/// </para>
/// <list type="number">
/// <item><description><b>Highways</b> (<see cref="RoadClass.Highway"/>) — a very few, very long routes
/// that tie the settlements together: the thickest, most continuous lines on the map.</description></item>
/// <item><description><b>Boulevards</b> (<see cref="RoadClass.Boulevard"/>, two carriageways with an
/// excepted median, §5) — the next-longest trunk routes, rare and prominent.</description></item>
/// <item><description><b>Arterials</b> — the remaining trunk routes: each strictly shorter than the
/// boulevard above it.</description></item>
/// <item><description><b>Collectors</b> — a district grid, confined to settled land.</description></item>
/// <item><description><b>Locals</b> — a fine grid <b>only inside the residential fabric</b>: a grid in
/// the residential districts is desirable; a grid everywhere is not.</description></item>
/// </list>
///
/// <para>
/// The trunk network is a <b>tree over the largest settlements</b> (nearest-neighbour growth), so it is
/// long-range and connected <i>without</i> being a lattice and <i>without</i> a centre — a viewer cannot
/// find a city by following the roads, and there are no rings. District streets are drawn as
/// <b>bands</b> (§2.1), never as thickened centre lines; band union is what makes junctions correct by
/// construction. Every random draw is the positional hash <c>Hash(seed, P8, purpose, axis, position)</c>,
/// so the network is a pure function of <c>(land use, seed, options)</c>.
/// </para>
/// </summary>
public static class RoadNetworkBuilder
{
    private const ushort JitterCollector = 0x11;
    private const ushort JitterLocal = 0x12;

    public static RoadNetworkModel Build(LandUseModel landUse, ulong seed, RoadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(landUse);
        options ??= RoadOptions.Default;

        var world = landUse.Siting.Terrain.Grid.World;
        var bands = new List<RoadBand>();
        var ordered = OrderBySize(landUse.Siting.Settlements);

        // Parallel same-orientation bands already placed, so a new corridor cannot sit close enough to
        // leave a 1-tile slot between two parallel bands (§2.4 d). Shared by the trunk routes and the
        // district grid, so a grid corridor never lands a tile away from a trunk band.
        var vertical = new List<(int Pos, int Width)>();
        var horizontal = new List<(int Pos, int Width)>();

        BuildTrunkRoutes(landUse, seed, options, world, ordered, bands, vertical, horizontal);
        BuildGrid(landUse, seed, options, world, bands, vertical, horizontal);
        BuildStaircases(landUse, seed, options, world, ordered, bands);

        bands = Clip(bands, world);
        var (junctions, vOf, hOf) = BuildJunctions(bands, world);
        var graph = BuildGraph(bands, junctions, vOf, hOf);

        return new RoadNetworkModel(world, graph, bands, junctions);
    }

    // ── the trunk network: a tree over the largest settlements ───────────────

    /// <summary>
    /// Grows a tree over the <see cref="RoadOptions.TrunkSettlementCount"/> largest settlements, always
    /// adding the settlement nearest to the tree so far. The edges are long-range connectors, not a
    /// lattice: sorting them by length gives the prominence order — the longest are the
    /// <see cref="RoadClass.Highway"/> routes, the next the <see cref="RoadClass.Boulevard"/> routes,
    /// the rest <see cref="RoadClass.Arterial"/>.
    /// </summary>
    private static void BuildTrunkRoutes(
        LandUseModel landUse,
        ulong seed,
        RoadOptions options,
        MapBounds world,
        SettlementRecord[] ordered,
        List<RoadBand> bands,
        List<(int Pos, int Width)> vertical,
        List<(int Pos, int Width)> horizontal)
    {
        var count = Math.Min(options.TrunkSettlementCount, ordered.Length);
        if (count < 2)
            return;

        var inTree = new bool[count];
        inTree[0] = true;
        var tree = new List<int> { 0 };
        var edges = new List<(int A, int B, long Length)>(count - 1);

        for (var n = 1; n < count; n++)
        {
            long best = long.MaxValue;
            var from = -1;
            var to = -1;
            for (var i = 0; i < tree.Count; i++)
            {
                var a = ordered[tree[i]];
                for (var j = 0; j < count; j++)
                {
                    if (inTree[j])
                        continue;
                    var b = ordered[j];
                    var d = Math.Abs((long)a.X - b.X) + Math.Abs((long)a.Y - b.Y);
                    if (d < best)
                    {
                        best = d;
                        from = tree[i];
                        to = j;
                    }
                }
            }

            if (to < 0)
                break;

            inTree[to] = true;
            tree.Add(to);
            edges.Add((from, to, best));
        }

        // Prominence by length: the longest routes are the highways, then the boulevards, then arterials.
        edges.Sort((x, y) => y.Length.CompareTo(x.Length));
        var highways = Math.Min(options.HighwayCount, edges.Count);
        var boulevards = Math.Min(options.BoulevardCount, Math.Max(0, edges.Count - highways));

        for (var i = 0; i < edges.Count; i++)
        {
            var (a, b, _) = edges[i];
            var roadClass = i < highways ? RoadClass.Highway
                : i < highways + boulevards ? RoadClass.Boulevard
                : RoadClass.Arterial;
            var median = roadClass == RoadClass.Boulevard ? options.BoulevardMedianWidth : 0;
            Route(ordered[a].X, ordered[a].Y, ordered[b].X, ordered[b].Y, roadClass, median, bands, vertical, horizontal, options.MinClearanceTiles);
        }
    }

    /// <summary>
    /// A cardinal L-route between two points: two bands that share the corner, so the corner is an
    /// exact junction box. A route already on one axis is a single straight band.
    /// </summary>
    private static void Route(
        int x1, int y1, int x2, int y2,
        RoadClass roadClass, int median,
        List<RoadBand> bands,
        List<(int Pos, int Width)> vertical,
        List<(int Pos, int Width)> horizontal,
        int clearance)
    {
        if (x1 == x2 || y1 == y2)
        {
            TryAddBand(RoadBand.Between(x1, y1, x2, y2, roadClass, median), roadClass, bands,
                x1 == x2 ? vertical : horizontal, clearance);
            return;
        }

        TryAddBand(RoadBand.Between(x1, y1, x2, y1, roadClass, median), roadClass, bands, horizontal, clearance);
        TryAddBand(RoadBand.Between(x2, y1, x2, y2, roadClass, median), roadClass, bands, vertical, clearance);
    }

    private static bool TryAddBand(
        RoadBand band,
        RoadClass roadClass,
        List<RoadBand> bands,
        List<(int Pos, int Width)> occupied,
        int clearance)
    {
        var width = RoadWidths.Of(roadClass);
        var pos = band.Orientation == RoadOrientation.Vertical
            ? (band.MinX + band.MaxX) / 2
            : (band.MinY + band.MaxY) / 2;

        if (TooClose(pos, width, occupied, clearance))
            return false;

        occupied.Add((pos, width));
        bands.Add(band);
        return true;
    }

    // ── the district grid: collectors everywhere settled, locals in residential ─

    private static void BuildGrid(
        LandUseModel landUse,
        ulong seed,
        RoadOptions options,
        MapBounds world,
        List<RoadBand> bands,
        List<(int Pos, int Width)> vertical,
        List<(int Pos, int Width)> horizontal)
    {
        // Two confined layers. There is no arterial lattice: the arterial tier is the trunk routes.
        var layers = new (int Pitch, int Offset, RoadClass Class, ushort Salt, Func<Zone, bool> Confine)[]
        {
            (options.CollectorPitch, options.CollectorPitch / 2, RoadClass.Collector, JitterCollector, Zones.IsUrban),
            (options.LocalPitch, options.LocalPitch / 2, RoadClass.Local, JitterLocal, IsResidentialFabric)
        };

        foreach (var (pitch, offset, roadClass, salt, confine) in layers)
        {
            var width = RoadWidths.Of(roadClass);

            // Corridor positions run across the world's own coordinate range (bounds are centred, so
            // they start negative). The half-pitch offset interleaves the layers so a local never
            // lands exactly on a collector line.
            for (var c = world.MinX + offset; c <= world.MaxX; c += pitch)
            {
                var jitterRange = (int)Math.Round(pitch * options.JitterPerMille / 1000.0);

                foreach (var (orientation, occupied) in new[]
                         {
                             (RoadOrientation.Vertical, vertical),
                             (RoadOrientation.Horizontal, horizontal)
                         })
                {
                    var axis = orientation == RoadOrientation.Vertical ? 0 : 1;
                    var draw = (int)Math.Round(
                        (WorldRandom.Positional01(seed, PassIds.RoadNetwork, salt, axis, c) - 0.5) * 2.0 * jitterRange);
                    var pos = c + draw;
                    if (orientation == RoadOrientation.Vertical && !FitsRange(pos, width, world.MinX, world.MaxX))
                        continue;
                    if (orientation == RoadOrientation.Horizontal && !FitsRange(pos, width, world.MinY, world.MaxY))
                        continue;

                    if (TooClose(pos, width, occupied, options.MinClearanceTiles))
                        continue;

                    var runs = SettledRuns(landUse, orientation, pos, confine, options.UrbanProbeStride, world);
                    if (runs.Count == 0)
                        continue;

                    occupied.Add((pos, width));
                    foreach (var (start, end) in runs)
                        bands.Add(MakeBand(orientation, pos, width, roadClass, start, end, world));
                }
            }
        }
    }

    /// <summary>Contiguous runs (along the perpendicular axis) where the corridor passes through land the predicate accepts.</summary>
    private static List<(int Start, int End)> SettledRuns(
        LandUseModel landUse,
        RoadOrientation orientation,
        int pos,
        Func<Zone, bool> confine,
        int stride,
        MapBounds world)
    {
        var runs = new List<(int Start, int End)>();
        var min = orientation == RoadOrientation.Vertical ? world.MinY : world.MinX;
        var max = orientation == RoadOrientation.Vertical ? world.MaxY : world.MaxX;
        var step = Math.Max(1, stride);

        var runStart = int.MinValue;
        for (var a = min; a <= max; a += step)
        {
            var zone = orientation == RoadOrientation.Vertical
                ? landUse.ClassifyAt(pos, a)
                : landUse.ClassifyAt(a, pos);

            if (confine(zone))
            {
                if (runStart == int.MinValue)
                    runStart = a;
            }
            else if (runStart != int.MinValue)
            {
                runs.Add((runStart, Math.Min(a - 1, max)));
                runStart = int.MinValue;
            }
        }

        if (runStart != int.MinValue)
            runs.Add((runStart, max));

        return runs;
    }

    /// <summary>
    /// The residential fabric: a grid here is desirable (§8, the study's own residential lattice). The
    /// hamlet class is included because it is the smallest residential settlement.
    /// </summary>
    private static bool IsResidentialFabric(Zone zone) =>
        zone is Zone.Hamlet or Zone.ResidentialLow or Zone.ResidentialMid or Zone.ResidentialHigh;

    // ── §7 oblique intent as a staircase of cardinal runs ────────────────────

    private static void BuildStaircases(
        LandUseModel landUse,
        ulong seed,
        RoadOptions options,
        MapBounds world,
        SettlementRecord[] ordered,
        List<RoadBand> bands)
    {
        if (ordered.Length < 2 || options.StaircaseCount <= 0)
            return;

        // Skip the settlements already served by a trunk route; give the next few a staircase lane.
        var start = Math.Min(ordered.Length - 1, options.TrunkSettlementCount);
        var count = Math.Min(options.StaircaseCount, ordered.Length - start);

        for (var i = 0; i < count; i++)
        {
            var s = ordered[start + i];
            var target = FindGridTarget(bands, s.X, s.Y);
            if (target is null)
                continue;

            var (tx, ty) = target.Value;
            var plan = Staircase.Plan(s.X, s.Y, tx, ty, RoadClass.Local, options.StaircaseStepMultiplier);
            bands.AddRange(plan);
        }
    }

    /// <summary>The nearest point on an existing band's centreline — where a staircase merges into the network.</summary>
    private static (int X, int Y)? FindGridTarget(List<RoadBand> bands, int x, int y)
    {
        long best = long.MaxValue;
        (int X, int Y)? target = null;

        foreach (var band in bands)
        {
            var cx = (band.MinX + band.MaxX) / 2;
            var cy = (band.MinY + band.MaxY) / 2;
            var px = band.Orientation == RoadOrientation.Vertical ? cx : Math.Clamp(x, band.MinX, band.MaxX);
            var py = band.Orientation == RoadOrientation.Vertical ? Math.Clamp(y, band.MinY, band.MaxY) : cy;

            var d = (long)(px - x) * (px - x) + (long)(py - y) * (py - y);
            if (d < best)
            {
                best = d;
                target = (px, py);
            }
        }

        return target;
    }

    // ── geometry helpers ─────────────────────────────────────────────────────

    /// <summary>Sorts settlements largest-first, ties broken by coordinate — a deterministic total order.</summary>
    private static SettlementRecord[] OrderBySize(SettlementRecord[] settlements)
    {
        var copy = (SettlementRecord[])settlements.Clone();
        Array.Sort(copy, (a, b) =>
        {
            var byRadius = b.Radius.CompareTo(a.Radius);
            if (byRadius != 0)
                return byRadius;
            var byY = a.Y.CompareTo(b.Y);
            return byY != 0 ? byY : a.X.CompareTo(b.X);
        });
        return copy;
    }

    private static RoadBand MakeBand(
        RoadOrientation orientation,
        int pos,
        int width,
        RoadClass roadClass,
        int start,
        int end,
        MapBounds world)
    {
        var margin = width;
        var lo = Math.Max(start - margin, orientation == RoadOrientation.Vertical ? world.MinY : world.MinX);
        var hi = Math.Min(end + margin, orientation == RoadOrientation.Vertical ? world.MaxY : world.MaxX);

        if (orientation == RoadOrientation.Vertical)
            return new RoadBand(RoadOrientation.Vertical, roadClass, pos - width / 2, lo, pos - width / 2 + width - 1, hi);

        return new RoadBand(RoadOrientation.Horizontal, roadClass, lo, pos - width / 2, hi, pos - width / 2 + width - 1);
    }

    private static List<RoadBand> Clip(List<RoadBand> bands, MapBounds world)
    {
        var clipped = new List<RoadBand>(bands.Count);
        foreach (var band in bands)
        {
            var b = band with
            {
                MinX = Math.Max(band.MinX, world.MinX),
                MinY = Math.Max(band.MinY, world.MinY),
                MaxX = Math.Min(band.MaxX, world.MaxX),
                MaxY = Math.Min(band.MaxY, world.MaxY)
            };

            if (b.MaxX < b.MinX || b.MaxY < b.MinY)
                continue;
            if (b.Width < RoadWidths.MinimumTiles)
                continue;

            clipped.Add(b);
        }

        return clipped;
    }

    /// <summary>
    /// Every genuine crossing of a vertical and a horizontal band is a junction box of exactly
    /// <c>wVertical × wHorizontal</c> (§2.1). "Genuine" means each band's centreline falls inside the
    /// other band, so a band that merely passes nearby creates no junction.
    /// </summary>
    private static (List<JunctionBox> Boxes, List<int> V, List<int> H) BuildJunctions(List<RoadBand> bands, MapBounds world)
    {
        var boxes = new List<JunctionBox>();
        var vOf = new List<int>();
        var hOf = new List<int>();

        for (var vi = 0; vi < bands.Count; vi++)
        {
            var v = bands[vi];
            if (v.Orientation != RoadOrientation.Vertical)
                continue;

            var vcx = (v.MinX + v.MaxX) / 2;
            var wv = RoadWidths.Of(v.Class);

            for (var hi = 0; hi < bands.Count; hi++)
            {
                var h = bands[hi];
                if (h.Orientation != RoadOrientation.Horizontal)
                    continue;

                var hcy = (h.MinY + h.MaxY) / 2;
                var wh = RoadWidths.Of(h.Class);

                // The crossing must be real: each centreline inside the other band's span.
                if (v.MinY > hcy || v.MaxY < hcy || h.MinX > vcx || h.MaxX < vcx)
                    continue;

                var minX = vcx - wv / 2;
                var minY = hcy - wh / 2;
                boxes.Add(new JunctionBox(minX, minY, minX + wv - 1, minY + wh - 1, v.Class, h.Class));
                vOf.Add(vi);
                hOf.Add(hi);
            }
        }

        return (boxes, vOf, hOf);
    }

    private static RoadGraph BuildGraph(
        List<RoadBand> bands,
        List<JunctionBox> junctions,
        List<int> vOf,
        List<int> hOf)
    {
        var graph = new RoadGraph();
        var nodeId = new Dictionary<(int X, int Y), int>();
        var linked = new HashSet<(int A, int B)>();

        int NodeAt(int x, int y)
        {
            if (nodeId.TryGetValue((x, y), out var id))
                return id;
            id = graph.AddNode(x, y);
            nodeId[(x, y)] = id;
            return id;
        }

        // Each junction is a node at the crossing centre; record which bands meet there.
        var crossingsByBand = new Dictionary<int, List<(int Along, int X, int Y)>>();
        for (var i = 0; i < junctions.Count; i++)
        {
            var box = junctions[i];
            var cx = (box.MinX + box.MaxX) / 2;
            var cy = (box.MinY + box.MaxY) / 2;

            Add(crossingsByBand, vOf[i], (cy, cx, cy));
            Add(crossingsByBand, hOf[i], (cx, cx, cy));
        }

        for (var bi = 0; bi < bands.Count; bi++)
        {
            var band = bands[bi];
            if (!crossingsByBand.TryGetValue(bi, out var crossings))
                continue;

            crossings.Sort((a, b) => a.Along.CompareTo(b.Along));
            for (var i = 0; i + 1 < crossings.Count; i++)
            {
                var a = NodeAt(crossings[i].X, crossings[i].Y);
                var b = NodeAt(crossings[i + 1].X, crossings[i + 1].Y);
                if (a == b)
                    continue;

                var key = a < b ? (a, b) : (b, a);
                if (linked.Add(key))
                    graph.AddEdge(a, b, band.Class, band.MedianWidth);
            }
        }

        return graph;
    }

    private static void Add(Dictionary<int, List<(int Along, int X, int Y)>> map, int key, (int Along, int X, int Y) value)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = new List<(int, int, int)>();
            map[key] = list;
        }

        list.Add(value);
    }

    private static bool TooClose(int pos, int width, List<(int Pos, int Width)> occupied, int clearance)
    {
        foreach (var (otherPos, otherWidth) in occupied)
        {
            var minCentre = (width + otherWidth) / 2 + clearance;
            if (Math.Abs(pos - otherPos) < minCentre)
                return true;
        }

        return false;
    }

    private static bool FitsRange(int pos, int width, int min, int max)
    {
        var lo = pos - width / 2;
        var hi = lo + width - 1;
        return lo >= min && hi <= max;
    }
}
