using Genelife.Map.Generation.Settlement;
using Genelife.Map.Generation.Zoning;
using SettlementRecord = Genelife.Map.Generation.Settlement.Settlement;

namespace Genelife.Map.Generation.Roads;

/// <summary>
/// Pass 8 — the road network of a real region, not a lattice and not a bullseye.
///
/// <para>
/// This generator implements §12 of <c>docs/research/road-network-zoning.md</c> (the amendment
/// that supersedes §6's "ring collectors + arterials radiating from the centre"): the higher
/// classes are <b>trees</b>, the hierarchy lives in the <b>length distribution</b>, and nothing is
/// chosen by distance from a centre. In order of prominence:
/// </para>
/// <list type="number">
/// <item><description><b>Highways</b> (<see cref="RoadClass.Highway"/>) — a sparse near-planar graph
/// over the largest settlements: a minimum spanning tree plus a bounded number of extra long,
/// non-crossing links. The fewest, longest, thickest, most continuous lines.</description></item>
/// <item><description><b>Boulevards</b> (<see cref="RoadClass.Boulevard"/>, two carriageways with an
/// excepted median, §5) — a rare tree over <b>districts and landmarks</b> (settlement nuclei and
/// Core/Civic/Port block-cluster centroids), not merely settlement-to-settlement pairs.</description></item>
/// <item><description><b>Arterials</b> — short connectors from every settlement / landmark not
/// already on the trunk to its nearest <b>trunk node</b> (a highway or boulevard endpoint).</description></item>
/// <item><description><b>Collectors</b> — a grid, confined to settled land (<see cref="Zones.IsUrban"/>).</description></item>
/// <item><description><b>Locals</b> — a fine grid <b>only inside the residential fabric</b>: a grid in
/// the residential districts is desirable (§12.8); a grid everywhere is not.</description></item>
/// </list>
///
/// <para>
/// <b>No rings, by construction.</b> Highways are an MST (plus a bounded number of chords);
/// boulevards are a tree over the landmarks; arterials are leaf connectors. So the sub-graph of
/// every class at or above <see cref="RoadClass.Arterial"/> is (near-)acyclic — no ring collector
/// and no radial fan can be generated, because neither is a tree edge. <b>No centre, by
/// construction.</b> The builder reads only the settlement list, the land-use <b>class</b> at a
/// probe tile (<see cref="LandUseModel.ClassifyAt"/> returns a <see cref="Zone"/>), the seed and the
/// options — never a distance-to-centre scalar. Every random draw is the positional hash
/// <c>WorldRandom.Positional(seed, P8, salt, …)</c>, so the network is a pure function of
/// <c>(land use, seed, options)</c> and reproduces byte-identically.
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
        // grid, so a grid corridor never lands a tile away from a trunk band.
        var vertical = new List<(int Pos, int Width)>();
        var horizontal = new List<(int Pos, int Width)>();

        // Every settlement or landmark that already carries a highway or boulevard edge. Arterials are
        // the short connectors that tie the remaining settlements / landmarks to this skeleton.
        var trunkNodes = new List<(int X, int Y)>();

        BuildHighways(options, ordered, bands, vertical, horizontal, trunkNodes);

        var landmarks = CollectLandmarks(landUse, options, ordered);
        BuildBoulevards(options, landmarks, bands, vertical, horizontal, trunkNodes);

        BuildArterials(options, ordered, landmarks, trunkNodes, bands, vertical, horizontal);

        BuildGrid(landUse, seed, options, world, bands, vertical, horizontal);
        BuildStaircases(landUse, seed, options, world, ordered, bands);

        bands = Clip(bands, world);
        var (junctions, vOf, hOf) = BuildJunctions(bands, world);
        var graph = BuildGraph(bands, junctions, vOf, hOf);

        return new RoadNetworkModel(world, graph, bands, junctions);
    }

    // ── 1. Highways: a sparse near-planar graph over the largest settlements ─

    /// <summary>
    /// Builds the settlement skeleton of §12.4: a minimum spanning tree over the
    /// <see cref="RoadOptions.TrunkSettlementCount"/> largest settlements (Prim, Euclidean,
    /// tie-broken by node index), the <see cref="RoadOptions.HighwayCount"/> longest MST edges
    /// promoted to <see cref="RoadClass.Highway"/>, then
    /// <see cref="RoadOptions.HighwayExtraLinks"/> extra long, non-crossing links kept as chords.
    /// Every remaining MST edge becomes an <see cref="RoadClass.Arterial"/> settlement connector.
    /// </summary>
    private static void BuildHighways(
        RoadOptions options,
        SettlementRecord[] ordered,
        List<RoadBand> bands,
        List<(int Pos, int Width)> vertical,
        List<(int Pos, int Width)> horizontal,
        List<(int X, int Y)> trunkNodes)
    {
        var count = Math.Min(options.TrunkSettlementCount, ordered.Length);
        if (count < 2)
            return;

        var points = new (int X, int Y)[count];
        for (var i = 0; i < count; i++)
            points[i] = (ordered[i].X, ordered[i].Y);

        var mst = MinimumSpanningTree(points);
        SortByLengthDescending(mst);

        var kept = new List<(int A, int B, double Length)>();
        var highways = Math.Min(options.HighwayCount, mst.Count);
        for (var i = 0; i < highways; i++)
            kept.Add(mst[i]);

        var minKept = kept.Count > 0 ? kept[^1].Length : 0.0;

        if (options.HighwayExtraLinks > 0 && kept.Count > 0)
        {
            // Extra links are drawn as BRANCHES of the highway tree rather than chords: a candidate
            // must have exactly one endpoint already on the highway graph, so it grows the tree
            // without closing a cycle. That keeps the highway sub-graph both acyclic (§12.7a) and a
            // single connected component (§12.13 M7) — a bare chord would satisfy neither.
            var inTree = new HashSet<(int, int)>();
            var highwayNodes = new HashSet<int>();
            foreach (var edge in mst)
                inTree.Add(Key(edge.A, edge.B));
            foreach (var edge in kept)
            {
                highwayNodes.Add(edge.A);
                highwayNodes.Add(edge.B);
            }

            var candidates = new List<(int A, int B, double Length)>();
            for (var i = 0; i < count; i++)
            {
                for (var j = i + 1; j < count; j++)
                {
                    if (inTree.Contains(Key(i, j)))
                        continue;
                    if (highwayNodes.Contains(i) == highwayNodes.Contains(j))
                        continue;
                    candidates.Add((i, j, Distance(points[i], points[j])));
                }
            }

            SortByLengthDescending(candidates);

            var added = 0;
            foreach (var candidate in candidates)
            {
                if (added >= options.HighwayExtraLinks)
                    break;
                // Sorted longest-first: once a candidate is below the shortest kept highway, so is
                // every later one.
                if (candidate.Length < minKept)
                    break;
                if (CrossesAny(candidate, kept, points))
                    continue;

                kept.Add(candidate);
                highwayNodes.Add(candidate.A);
                highwayNodes.Add(candidate.B);
                added++;
            }
        }

        foreach (var edge in kept)
        {
            Route(points[edge.A], points[edge.B], RoadClass.Highway, 0, bands, vertical, horizontal, options.MinClearanceTiles);
            trunkNodes.Add(points[edge.A]);
            trunkNodes.Add(points[edge.B]);
        }
    }

    // ── 2. Landmarks: districts and landmarks (NOT settlement pairs) ─────────

    /// <summary>
    /// The landmark set of §12.5, extracted from what the world already knows: every nucleus of the
    /// primary (largest) settlement with weight at or above
    /// <see cref="RoadOptions.LandmarkNucleusMinWeight"/>, plus the centroid of every Core / Civic /
    /// Port block cluster inside the settlement belt with at least
    /// <see cref="RoadOptions.LandmarkClusterMinBlocks"/> blocks. These are the boulevard endpoints
    /// — "districts and landmarks", never settlements.
    /// </summary>
    private static List<(int X, int Y)> CollectLandmarks(LandUseModel landUse, RoadOptions options, SettlementRecord[] ordered)
    {
        var landmarks = new List<(int X, int Y)>();
        var count = Math.Min(options.TrunkSettlementCount, ordered.Length);
        for (var s = 0; s < count; s++)
        {
            var settlement = ordered[s];

            foreach (var nucleus in settlement.Nuclei)
            {
                if (nucleus.Weight >= options.LandmarkNucleusMinWeight)
                    landmarks.Add((settlement.X + nucleus.OffsetX, settlement.Y + nucleus.OffsetY));
            }

            landmarks.AddRange(DistrictCentroids(landUse, options, settlement));
        }

        return Distinct(landmarks);
    }

    /// <summary>
    /// The centroids of the connected Core / Civic / Port block clusters inside the primary
    /// settlement's belt (§12.5). Union-find over the block grid, four-connected: this is what makes
    /// a boulevard run <i>between districts</i>. Deterministic: blocks are visited in index order and
    /// the emitting roots are sorted.
    /// </summary>
    private static List<(int X, int Y)> DistrictCentroids(LandUseModel landUse, RoadOptions options, SettlementRecord primary)
    {
        var blocks = landUse.Blocks;
        var cols = landUse.BlocksX;
        var rows = landUse.BlocksY;
        var result = new List<(int X, int Y)>();
        if (cols <= 0 || rows <= 0 || blocks.Length < cols * rows)
            return result;

        var belt = (double)primary.Belt;
        var beltSq = belt * belt;

        bool IsDistrict(int index)
        {
            var zone = blocks[index];
            if (zone is not (Zone.Core or Zone.Civic or Zone.Port))
                return false;
            var cx = landUse.BlockCentreTileX(landUse.BlockXOf(index));
            var cy = landUse.BlockCentreTileY(landUse.BlockYOf(index));
            var dx = (double)cx - primary.X;
            var dy = (double)cy - primary.Y;
            return dx * dx + dy * dy <= beltSq;
        }

        var parent = new int[blocks.Length];
        for (var i = 0; i < parent.Length; i++)
            parent[i] = i;

        int Find(int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }

            return i;
        }

        void Union(int a, int b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (ra != rb)
                parent[ra] = rb;
        }

        for (var y = 0; y < rows; y++)
        {
            for (var x = 0; x < cols; x++)
            {
                var index = y * cols + x;
                if (!IsDistrict(index))
                    continue;
                if (x > 0 && IsDistrict(index - 1))
                    Union(index, index - 1);
                if (y > 0 && IsDistrict(index - cols))
                    Union(index, index - cols);
            }
        }

        var counts = new Dictionary<int, int>();
        var sumX = new Dictionary<int, long>();
        var sumY = new Dictionary<int, long>();
        for (var index = 0; index < parent.Length; index++)
        {
            if (!IsDistrict(index))
                continue;
            var root = Find(index);
            counts[root] = counts.TryGetValue(root, out var c) ? c + 1 : 1;
            var cx = landUse.BlockCentreTileX(landUse.BlockXOf(index));
            var cy = landUse.BlockCentreTileY(landUse.BlockYOf(index));
            sumX[root] = sumX.TryGetValue(root, out var sx) ? sx + cx : cx;
            sumY[root] = sumY.TryGetValue(root, out var sy) ? sy + cy : cy;
        }

        var roots = counts.Keys.ToList();
        roots.Sort();
        foreach (var root in roots)
        {
            if (counts[root] < options.LandmarkClusterMinBlocks)
                continue;
            result.Add(((int)(sumX[root] / counts[root]), (int)(sumY[root] / counts[root])));
        }

        return result;
    }

    // ── 3. Boulevards: a rare spanning tree over the landmark set ────────────

    /// <summary>
    /// §12.5: a minimum spanning tree over the landmark set, the
    /// <see cref="RoadOptions.BoulevardMax"/> longest edges kept when they span at least
    /// <see cref="RoadOptions.BoulevardMinLengthTiles"/>, each drawn as a
    /// <see cref="RoadClass.Boulevard"/> with the planted median. The length floor is what keeps a
    /// boulevard a <i>prominent</i> line rather than a stub.
    /// </summary>
    private static void BuildBoulevards(
        RoadOptions options,
        List<(int X, int Y)> landmarks,
        List<RoadBand> bands,
        List<(int Pos, int Width)> vertical,
        List<(int Pos, int Width)> horizontal,
        List<(int X, int Y)> trunkNodes)
    {
        if (landmarks.Count < 2)
            return;

        var points = landmarks.ToArray();
        var tree = MinimumSpanningTree(points);
        SortByLengthDescending(tree);

        var limit = Math.Min(options.BoulevardMax, tree.Count);
        for (var i = 0; i < limit; i++)
        {
            var edge = tree[i];
            if (edge.Length < options.BoulevardMinLengthTiles)
                continue;

            Route(points[edge.A], points[edge.B], RoadClass.Boulevard, options.BoulevardMedianWidth,
                bands, vertical, horizontal, options.MinClearanceTiles);
            trunkNodes.Add(points[edge.A]);
            trunkNodes.Add(points[edge.B]);
        }
    }

    // ── 4. Arterials: short connectors to the nearest trunk node ─────────────

    /// <summary>
    /// §12.6(b)-(c): every settlement (of the trunk set) and every landmark not already a trunk node
    /// is connected to its nearest trunk node — a highway or boulevard endpoint — by a short
    /// <see cref="RoadClass.Arterial"/> connector. Each is an independent leaf connector, not a
    /// spoke from a centre, so no radial fan is produced.
    /// </summary>
    private static void BuildArterials(
        RoadOptions options,
        SettlementRecord[] ordered,
        List<(int X, int Y)> landmarks,
        List<(int X, int Y)> trunkNodes,
        List<RoadBand> bands,
        List<(int Pos, int Width)> vertical,
        List<(int Pos, int Width)> horizontal)
    {
        var trunk = Distinct(trunkNodes);
        if (trunk.Count == 0)
            return;

        var count = Math.Min(options.TrunkSettlementCount, ordered.Length);
        var sources = new List<(int X, int Y)>(count + landmarks.Count);
        for (var i = 0; i < count; i++)
            sources.Add((ordered[i].X, ordered[i].Y));
        sources.AddRange(landmarks);

        foreach (var source in sources)
        {
            if (trunk.Contains(source))
                continue;

            var nearest = Nearest(trunk, source);
            Route(source, nearest, RoadClass.Arterial, 0, bands, vertical, horizontal, options.MinClearanceTiles);
        }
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
        // Two confined layers. There is no arterial lattice and no ring: the arterial tier is the
        // trunk connectors above, and collectors exist only over settled land.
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
    /// The residential fabric: a grid here is desirable (§12.8, the study's own residential lattice).
    /// The hamlet class is included because it is the smallest residential settlement.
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

    // ── cardinal routing: an L-route that never staircases ───────────────────

    /// <summary>
    /// A cardinal L-route between two points: two bands that share the corner, so the corner is an
    /// exact junction box. A route already on one axis is a single straight band. Wide classes use
    /// this; only <see cref="RoadClass.Local"/> may staircase (§7).
    /// </summary>
    private static void Route(
        (int X, int Y) a,
        (int X, int Y) b,
        RoadClass roadClass,
        int median,
        List<RoadBand> bands,
        List<(int Pos, int Width)> vertical,
        List<(int Pos, int Width)> horizontal,
        int clearance)
    {
        if (a.X == b.X && a.Y == b.Y)
            return;

        if (a.X == b.X || a.Y == b.Y)
        {
            TryAddBand(RoadBand.Between(a.X, a.Y, b.X, b.Y, roadClass, median), roadClass, bands,
                a.X == b.X ? vertical : horizontal, clearance);
            return;
        }

        TryAddBand(RoadBand.Between(a.X, a.Y, b.X, a.Y, roadClass, median), roadClass, bands, horizontal, clearance);
        TryAddBand(RoadBand.Between(b.X, a.Y, b.X, b.Y, roadClass, median), roadClass, bands, vertical, clearance);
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

    /// <summary>
    /// Prim's minimum spanning tree over a point set: Euclidean, ties broken by node index, so the
    /// result is a pure deterministic function of the point order (the §3 determinism contract).
    /// </summary>
    private static List<(int A, int B, double Length)> MinimumSpanningTree(IReadOnlyList<(int X, int Y)> points)
    {
        var n = points.Count;
        var edges = new List<(int A, int B, double Length)>(n > 0 ? n - 1 : 0);
        if (n < 2)
            return edges;

        var inTree = new bool[n];
        var best = new double[n];
        var parent = new int[n];
        for (var i = 0; i < n; i++)
        {
            best[i] = double.PositiveInfinity;
            parent[i] = -1;
        }

        inTree[0] = true;
        for (var j = 1; j < n; j++)
        {
            best[j] = Distance(points[0], points[j]);
            parent[j] = 0;
        }

        for (var k = 1; k < n; k++)
        {
            var pick = -1;
            var bestCost = double.PositiveInfinity;
            for (var i = 0; i < n; i++)
            {
                if (inTree[i])
                    continue;
                if (best[i] < bestCost || (best[i] == bestCost && (pick < 0 || i < pick)))
                {
                    bestCost = best[i];
                    pick = i;
                }
            }

            if (pick < 0)
                break;

            inTree[pick] = true;
            edges.Add((parent[pick], pick, bestCost));

            for (var i = 0; i < n; i++)
            {
                if (inTree[i])
                    continue;
                var d = Distance(points[pick], points[i]);
                if (d < best[i])
                {
                    best[i] = d;
                    parent[i] = pick;
                }
            }
        }

        return edges;
    }

    /// <summary>Length descending, ties broken by (A, B) — a stable order independent of sort stability.</summary>
    private static void SortByLengthDescending(List<(int A, int B, double Length)> edges) =>
        edges.Sort((x, y) =>
        {
            var byLength = y.Length.CompareTo(x.Length);
            if (byLength != 0)
                return byLength;
            var byA = x.A.CompareTo(y.A);
            return byA != 0 ? byA : x.B.CompareTo(y.B);
        });

    private static bool CrossesAny(
        (int A, int B, double Length) candidate,
        List<(int A, int B, double Length)> edges,
        (int X, int Y)[] points)
    {
        var p1 = points[candidate.A];
        var p2 = points[candidate.B];
        foreach (var edge in edges)
        {
            if (SegmentsCross(p1, p2, points[edge.A], points[edge.B]))
                return true;
        }

        return false;
    }

    /// <summary>A proper intersection of two segments — the near-planarity test of §12.4 step 4.</summary>
    private static bool SegmentsCross((int X, int Y) p1, (int X, int Y) p2, (int X, int Y) p3, (int X, int Y) p4)
    {
        var d1 = Cross(p3, p4, p1);
        var d2 = Cross(p3, p4, p2);
        var d3 = Cross(p1, p2, p3);
        var d4 = Cross(p1, p2, p4);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0))
            && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    private static long Cross((int X, int Y) a, (int X, int Y) b, (int X, int Y) c) =>
        (long)(b.X - a.X) * (c.Y - a.Y) - (long)(b.Y - a.Y) * (c.X - a.X);

    private static double Distance((int X, int Y) a, (int X, int Y) b)
    {
        var dx = (double)a.X - b.X;
        var dy = (double)a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static (int X, int Y) Nearest(List<(int X, int Y)> nodes, (int X, int Y) point)
    {
        var best = nodes[0];
        var bestDistance = Distance(best, point);
        for (var i = 1; i < nodes.Count; i++)
        {
            var d = Distance(nodes[i], point);
            if (d < bestDistance)
            {
                bestDistance = d;
                best = nodes[i];
            }
        }

        return best;
    }

    private static List<(int X, int Y)> Distinct(List<(int X, int Y)> nodes)
    {
        var seen = new HashSet<(int X, int Y)>();
        var result = new List<(int X, int Y)>(nodes.Count);
        foreach (var node in nodes)
        {
            if (seen.Add(node))
                result.Add(node);
        }

        return result;
    }

    private static (int, int) Key(int a, int b) => a < b ? (a, b) : (b, a);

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
