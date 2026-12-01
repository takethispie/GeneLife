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

        // Every street must reach the network. A district whose fabric grew up between two collector
        // lines, with no collector through it, is otherwise an island of streets that lead nowhere —
        // a road defect and, measured, the only thing that kept the window under W1's one-component
        // rule. One Local access road per orphan district fixes it at the source, not by relaxing the
        // check.
        ConnectOrphans(bands, vertical, horizontal, world, options);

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

    /// <summary>The lattice the §12.5 landmark-area threshold was tuned on, in tiles (see <see cref="ZoneOptions.BlockTiles"/>).</summary>
    private const int ReferenceLatticeTiles = 96;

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
        // The §12.5 threshold is an AREA ("a district, not a block"), and the zoning lattice moved
        // from 96 to 32 tiles (card t_1b1372b8). Counting blocks would silently make the bar nine
        // times easier and emit a landmark per district fragment; scaling by the lattice keeps the
        // same area — and so the same boulevard network — at any lattice.
        var referenceBlocks = ReferenceLatticeTiles * ReferenceLatticeTiles;
        var minBlocks = Math.Max(1,
            (int)Math.Ceiling(options.LandmarkClusterMinBlocks * (double)referenceBlocks
                              / (landUse.Options.BlockTiles * landUse.Options.BlockTiles)));
        foreach (var root in roots)
        {
            if (counts[root] < minBlocks)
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

    // ── the district grid: collectors over settled land, locals as neighbourhood plans ─

    private static void BuildGrid(
        LandUseModel landUse,
        ulong seed,
        RoadOptions options,
        MapBounds world,
        List<RoadBand> bands,
        List<(int Pos, int Width)> vertical,
        List<(int Pos, int Width)> horizontal)
    {
        // There is no arterial lattice and no ring: the arterial tier is the trunk connectors above,
        // and the collector frame exists only over settled land.
        //
        // The frame's spacing VARIES from corridor to corridor, and that is deliberate. A single pitch
        // held across the whole map is a lattice however much each line is jittered — the eye reads the
        // repetition, not the noise. Real arterial spacing differs by district, so the generator walks
        // the axis and draws the next corridor at a distance drawn from a distribution around
        // <see cref="RoadOptions.CollectorPitch"/>.
        var xs = CorridorPositions(seed, options, world.MinX, world.MaxX, CorridorPitchX, 0, options.CollectorPitch);
        var ys = CorridorPositions(seed, options, world.MinY, world.MaxY, CorridorPitchY, 1, options.CollectorPitch);

        // The ARTERIAL tier. The target (visual-target.html) puts arterial spacing at 768-800 m — two
        // collector gaps — and its "True scale" panel puts a 20 m arterial and a 32 m boulevard inside a
        // single 1 km square, next to the 6 m locals and the 12 m collector. Measured on a fresh
        // 16000^2 world before this pass, the arterial tier was ELEVEN bands over 425 km^2: one every
        // ~4.8 km, so no city-scale frame could contain it and the ladder read as
        // highway(40) → nothing for kilometres → local(6). These corridors are drawn at the target's
        // own interval, are confined to settled land like the collector frame, and are drawn FIRST so
        // the narrower collector pass yields to them.
        var axs = CorridorPositions(seed, options, world.MinX, world.MaxX, ArterialPitchX, 0, options.ArterialPitch);
        var ays = CorridorPositions(seed, options, world.MinY, world.MaxY, ArterialPitchY, 1, options.ArterialPitch);

        foreach (var x in axs)
            DrawCorridor(landUse, options, world, bands, vertical, x, RoadOrientation.Vertical, RoadClass.Arterial, Zones.IsUrban);

        foreach (var y in ays)
            DrawCorridor(landUse, options, world, bands, horizontal, y, RoadOrientation.Horizontal, RoadClass.Arterial, Zones.IsUrban);

        foreach (var x in xs)
            DrawCorridor(landUse, options, world, bands, vertical, x, RoadOrientation.Vertical, RoadClass.Collector, Zones.IsUrban);

        foreach (var y in ys)
            DrawCorridor(landUse, options, world, bands, horizontal, y, RoadOrientation.Horizontal, RoadClass.Collector, Zones.IsUrban);

        // Locals are NOT one world-spanning lattice. §12.8 keeps a grid in the residential districts,
        // but a single uniform-pitch lattice at every district is exactly what made the city read as
        // "an ugly grid": the same 96-tile pitch, in phase across the whole map, so every street ran in
        // a dead straight line for kilometres and every block was the same size. Each cell of the
        // (already uneven) collector frame now subdivides on its own terms — its own block size, its own
        // offsets, its own street extents — so neighbouring districts do not line up, block sizes vary,
        // and no lattice is legible across the city. A grid inside a district is still a grid.
        BuildNeighbourhoods(landUse, seed, options, world, xs, ys, bands, vertical, horizontal);
    }

    private const ushort CorridorPitchX = 0x31;
    private const ushort CorridorPitchY = 0x32;
    private const ushort ArterialPitchX = 0x41;
    private const ushort ArterialPitchY = 0x42;

    /// <summary>
    /// The corridor centrelines of one axis: the first at half a pitch from the edge, then each next one
    /// at a distance drawn around <paramref name="pitch"/> (±
    /// <see cref="RoadOptions.CollectorPitchVariationPerMille"/>) with a small positional jitter. The
    /// result is a frame whose cells are 300-500 tiles across rather than a perfect 384-tile lattice.
    /// </summary>
    private static List<int> CorridorPositions(ulong seed, RoadOptions options, int min, int max, ushort salt, int axis, int pitch)
    {
        var positions = new List<int>();
        var jitterRange = pitch * options.JitterPerMille / 1000.0;
        var variation = options.CollectorPitchVariationPerMille / 1000.0;
        var pos = min + pitch / 2;
        var index = 0;
        while (pos <= max - pitch / 2)
        {
            var jitter = (int)Math.Round(
                (WorldRandom.Positional01(seed, PassIds.RoadNetwork, salt, axis, index) - 0.5) * 2.0 * jitterRange);
            positions.Add(pos + jitter);

            var step = pitch * (1.0 + (WorldRandom.Positional01(seed, PassIds.RoadNetwork, salt, axis + 2, index) - 0.5) * 2.0 * variation);
            pos += Math.Max(options.CollectorPitchMinTiles, (int)Math.Round(step));
            index++;
        }

        return positions;
    }

    /// <summary>
    /// Draws one corridor at <paramref name="pos"/>, clipped to the land <paramref name="confine"/>
    /// accepts. Skips a corridor that would leave a slot narrower than
    /// <see cref="RoadOptions.MinClearanceTiles"/> against an already-placed parallel band.
    /// </summary>
    private static void DrawCorridor(
        LandUseModel landUse,
        RoadOptions options,
        MapBounds world,
        List<RoadBand> bands,
        List<(int Pos, int Width)> occupied,
        int pos,
        RoadOrientation orientation,
        RoadClass roadClass,
        Func<Zone, bool> confine)
    {
        var width = RoadWidths.Of(roadClass);
        if (orientation == RoadOrientation.Vertical && !FitsRange(pos, width, world.MinX, world.MaxX))
            return;
        if (orientation == RoadOrientation.Horizontal && !FitsRange(pos, width, world.MinY, world.MaxY))
            return;

        if (TooClose(pos, width, occupied, options.MinClearanceTiles))
            return;

        var runs = SettledRuns(landUse, orientation, pos, confine, options.UrbanProbeStride, world);
        if (runs.Count == 0)
            return;

        occupied.Add((pos, width));
        foreach (var (start, end) in runs)
            bands.Add(MakeBand(orientation, pos, width, roadClass, start, end, world));
    }

    // ── local streets: one plan per cell, not one lattice per world ──────────

    private const ushort NeighbourhoodOpen = 0x21;
    private const ushort NeighbourhoodBlocks = 0x22;
    private const ushort NeighbourhoodLine = 0x23;
    private const ushort NeighbourhoodSpan = 0x24;
    private const ushort NeighbourhoodSkip = 0x25;

    /// <summary>
    /// The residential street fabric of §12.8, planned per <b>cell</b> — the area framed by four
    /// collector centrelines. Each cell draws: whether it has streets at all (parks, yards and civic
    /// blocks do not), its own target block size (a dense core tight, the fringe loose), the offset of
    /// every internal street, and the extent of every internal street (most run collector to collector
    /// so blocks close; some die part way). Nothing is shared between cells, so no street lines up with
    /// a street in the next district and no lattice is legible across the city.
    ///
    /// <para>
    /// Determinism: every draw is <see cref="WorldRandom.Positional01"/> keyed by the cell index, so
    /// the fabric is a pure function of <c>(land use, seed, options)</c>.
    /// </para>
    /// </summary>
    private static void BuildNeighbourhoods(
        LandUseModel landUse,
        ulong seed,
        RoadOptions options,
        MapBounds world,
        List<int> xs,
        List<int> ys,
        List<RoadBand> bands,
        List<(int Pos, int Width)> vertical,
        List<(int Pos, int Width)> horizontal)
    {
        var width = RoadWidths.Of(RoadClass.Local);
        var clearance = options.MinClearanceTiles;
        var stride = options.UrbanProbeStride;

        for (var j = 0; j + 1 < ys.Count; j++)
        {
            for (var i = 0; i + 1 < xs.Count; i++)
            {
                var x0 = xs[i];
                var x1 = xs[i + 1];
                var y0 = ys[j];
                var y1 = ys[j + 1];
                var cellW = x1 - x0;
                var cellH = y1 - y0;
                if (cellW < 96 || cellH < 96)
                    continue;

                // Is this cell residential at all? Nine samples keep a park, a factory or a civic
                // block from sprouting a street grid, and pick the dominant density class.
                var hits = 0;
                var densest = Zone.Hamlet;
                for (var s = 0; s < 9; s++)
                {
                    var sx = x0 + cellW * (1 + s % 3) / 4;
                    var sy = y0 + cellH * (1 + s / 3) / 4;
                    var zone = landUse.ClassifyAt(sx, sy);
                    if (!IsResidentialFabric(zone))
                        continue;
                    hits++;
                    if (zone > densest)
                        densest = zone;
                }

                if (hits < 3)
                    continue;

                var open = WorldRandom.Positional01(seed, PassIds.RoadNetwork, NeighbourhoodOpen, i, j);
                if (open > options.NeighbourhoodOpenPerMille / 1000.0)
                    continue;

                // Blocks of roughly 70-190 tiles, tightest in the high-density fabric: this is the
                // residential grid §12.8 keeps, sized per cell instead of one pitch for the whole world.
                var density = densest switch
                {
                    Zone.ResidentialHigh => 0.70,
                    Zone.ResidentialMid => 0.85,
                    Zone.ResidentialLow => 1.00,
                    _ => 1.20
                };
                var blockTarget = options.LocalPitch * density
                                  * (0.80 + 0.40 * WorldRandom.Positional01(seed, PassIds.RoadNetwork, NeighbourhoodBlocks, i, j));

                // Lines are placed gap by gap, each gap drawn around the target, so block WIDTHS vary
                // inside a cell as well as between cells — a district of identical square blocks is
                // graph paper, not a town.
                var xPositions = CellLines(seed, x0, x1, blockTarget, i, j, 0);
                for (var k = 0; k < xPositions.Count; k++)
                {
                    if (WorldRandom.Positional01(seed, PassIds.RoadNetwork, NeighbourhoodSkip, i * 16 + k, j) < options.NeighbourhoodSkipPerMille / 1000.0)
                        continue;

                    AddNeighbourhoodStreet(landUse, options, world, bands, vertical, horizontal,
                        RoadOrientation.Vertical, xPositions[k], width, y0, y1, seed, i, j, k, stride, clearance);
                }

                var yPositions = CellLines(seed, y0, y1, blockTarget, i, j, 1);
                for (var k = 0; k < yPositions.Count; k++)
                {
                    if (WorldRandom.Positional01(seed, PassIds.RoadNetwork, NeighbourhoodSkip, i, j * 16 + k) < options.NeighbourhoodSkipPerMille / 1000.0)
                        continue;

                    AddNeighbourhoodStreet(landUse, options, world, bands, vertical, horizontal,
                        RoadOrientation.Horizontal, yPositions[k], width, x0, x1, seed, i, j, k + 1000, stride, clearance);
                }

                // A cell whose edge carries no collector would be an island of streets with no way
                // out (W1). Every cell that HAS streets therefore also gets its own edge streets where
                // the frame is missing — the cell boundary, drawn at local width. Adjacent cells share
                // an edge, so this closes the fabric into one network without reintroducing a lattice:
                // the edges it adds are the (uneven) cell boundaries, not a fixed pitch.
                EnsureCellEdge(landUse, options, world, bands, vertical, horizontal,
                    RoadOrientation.Vertical, x0, y0, y1, width, seed, i, j, 1, stride, clearance);
                EnsureCellEdge(landUse, options, world, bands, vertical, horizontal,
                    RoadOrientation.Vertical, x1, y0, y1, width, seed, i, j, 2, stride, clearance);
                EnsureCellEdge(landUse, options, world, bands, vertical, horizontal,
                    RoadOrientation.Horizontal, y0, x0, x1, width, seed, i, j, 3, stride, clearance);
                EnsureCellEdge(landUse, options, world, bands, vertical, horizontal,
                    RoadOrientation.Horizontal, y1, x0, x1, width, seed, i, j, 4, stride, clearance);
            }
        }
    }

    /// <summary>
    /// The internal street lines of one axis of a cell, placed gap by gap: each gap is a fresh draw
    /// around <paramref name="blockTarget"/>, so the block widths inside a cell vary too. Stops short of
    /// the far side by at least 45 tiles, so a line never lands on the collector frame.
    /// </summary>
    private static List<int> CellLines(ulong seed, int from, int to, double blockTarget, int i, int j, int axis)
    {
        var positions = new List<int>();
        var pos = from;
        var k = 0;
        var minGap = Math.Max(45, (int)(blockTarget * 0.70));
        while (true)
        {
            var gap = blockTarget * (0.70 + 0.60 * WorldRandom.Positional01(seed, PassIds.RoadNetwork, NeighbourhoodLine, i * 16 + k, j * 2 + axis));
            var step = Math.Max(minGap, (int)Math.Round(gap));
            pos += step;
            if (pos > to - minGap)
                break;

            positions.Add(pos);
            k++;
        }

        return positions;
    }

    /// <summary>
    /// Draws a street along a cell edge <b>if the collector frame is not already there</b>. This is what
    /// stops a neighbourhood surrounded by open land from being an isolated island of streets: its edge
    /// street is shared with the cell next door, so the fabric closes into a single network.
    /// </summary>
    private static void EnsureCellEdge(
        LandUseModel landUse,
        RoadOptions options,
        MapBounds world,
        List<RoadBand> bands,
        List<(int Pos, int Width)> vertical,
        List<(int Pos, int Width)> horizontal,
        RoadOrientation orientation,
        int pos,
        int alongFrom,
        int alongTo,
        int width,
        ulong seed,
        int cx,
        int cy,
        int edge,
        int stride,
        int clearance)
    {
        var occupied = orientation == RoadOrientation.Vertical ? vertical : horizontal;
        foreach (var (otherPos, otherWidth) in occupied)
        {
            if (Math.Abs(pos - otherPos) < (width + otherWidth) / 2 + clearance)
                return;   // the frame (or the neighbouring cell) already carries a street here
        }

        // The edge street is FORCED: it spans the cell edge whether or not the land-use mosaic
        // happens to be urban along that exact line. The cell itself is residential (it passed the
        // nine-sample test), and without an edge street the cell's fabric is an island — the defect
        // W1 measures.
        if (orientation == RoadOrientation.Vertical && !FitsRange(pos, width, world.MinX, world.MaxX))
            return;
        if (orientation == RoadOrientation.Horizontal && !FitsRange(pos, width, world.MinY, world.MaxY))
            return;

        occupied.Add((pos, width));
        bands.Add(MakeBand(orientation, pos, width, RoadClass.Local, alongFrom, alongTo, world));
    }

    /// <summary>
    /// Connects every disconnected piece of the network to the largest one with a short
    /// <see cref="RoadClass.Local"/> access road. Components are found with the same crossing rule the
    /// junction builder uses (a vertical and a horizontal band cross when each centreline lies inside
    /// the other band). Each pass joins the orphan nearest the main component; at most
    /// <c>maxPasses</c> passes, and each pass tries the next-nearest candidate if the first is refused
    /// by the parallel-band clearance.
    /// </summary>
    private static void ConnectOrphans(
        List<RoadBand> bands,
        List<(int Pos, int Width)> vertical,
        List<(int Pos, int Width)> horizontal,
        MapBounds world,
        RoadOptions options)
    {
        const int maxPasses = 24;
        for (var pass = 0; pass < maxPasses; pass++)
        {
            var comp = Components(bands);
            var sizes = new Dictionary<int, int>();
            foreach (var c in comp)
                sizes[c] = sizes.TryGetValue(c, out var n) ? n + 1 : 1;
            if (sizes.Count <= 1)
                return;

            var main = -1;
            var bestSize = 0;
            foreach (var pair in sizes)
            {
                if (pair.Value > bestSize)
                {
                    bestSize = pair.Value;
                    main = pair.Key;
                }
            }

            var candidates = new List<(long Dist, int From, int To)>();
            for (var a = 0; a < bands.Count; a++)
            {
                if (comp[a] == main)
                    continue;
                for (var b = 0; b < bands.Count; b++)
                {
                    if (comp[b] != main)
                        continue;
                    candidates.Add((BandDistanceSquared(bands[a], bands[b]), a, b));
                }
            }

            if (candidates.Count == 0)
                return;

            candidates.Sort((x, y) => x.Dist != y.Dist ? x.Dist.CompareTo(y.Dist) : x.From != y.From ? x.From.CompareTo(y.From) : x.To.CompareTo(y.To));

            var joined = false;
            var tried = 0;
            foreach (var candidate in candidates)
            {
                if (tried++ >= 64)
                    break;

                var orphan = bands[candidate.From];
                var target = bands[candidate.To];
                var (from, to) = NearestPoints(orphan, target);
                if (from == to)
                    continue;

                var before = bands.Count;
                // A 6-tile access lane can live with less elbow room than a trunk; two free tiles is
                // the study's hard floor (§2.4 d).
                Route(from, to, RoadClass.Local, 0, bands, vertical, horizontal, Math.Max(2, options.MinClearanceTiles / 2));
                if (bands.Count > before)
                {
                    joined = true;
                    break;
                }
            }

            if (!joined)
                return;   // nothing more can be reached without violating the clearance rules
        }
    }

    /// <summary>Union-find over band crossings: the connected components of the drawn network.</summary>
    private static int[] Components(List<RoadBand> bands)
    {
        var parent = new int[bands.Count];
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

        for (var i = 0; i < bands.Count; i++)
        {
            for (var j = i + 1; j < bands.Count; j++)
            {
                if (!BandsCross(bands[i], bands[j]))
                    continue;
                var a = Find(i);
                var b = Find(j);
                if (a != b)
                    parent[a] = b;
            }
        }

        var roots = new int[bands.Count];
        for (var i = 0; i < bands.Count; i++)
            roots[i] = Find(i);
        return roots;
    }

    /// <summary>Two bands meet when a vertical and a horizontal one cross, each centreline inside the other.</summary>
    private static bool BandsCross(RoadBand a, RoadBand b)
    {
        if (a.Orientation == b.Orientation)
            return false;

        var v = a.Orientation == RoadOrientation.Vertical ? a : b;
        var h = a.Orientation == RoadOrientation.Vertical ? b : a;
        var vcx = (v.MinX + v.MaxX) / 2;
        var hcy = (h.MinY + h.MaxY) / 2;
        return v.MinY <= hcy && v.MaxY >= hcy && h.MinX <= vcx && h.MaxX >= vcx;
    }

    /// <summary>Squared distance between two band rectangles (0 when they touch).</summary>
    private static long BandDistanceSquared(RoadBand a, RoadBand b)
    {
        var dx = Math.Max(0, Math.Max(a.MinX - b.MaxX, b.MinX - a.MaxX));
        var dy = Math.Max(0, Math.Max(a.MinY - b.MaxY, b.MinY - a.MaxY));
        return (long)dx * dx + (long)dy * dy;
    }

    /// <summary>The pair of points — one on each band's centreline — that a connector should join.</summary>
    private static ((int X, int Y) From, (int X, int Y) To) NearestPoints(RoadBand from, RoadBand to)
    {
        var fcx = (from.MinX + from.MaxX) / 2;
        var fcy = (from.MinY + from.MaxY) / 2;
        var tcx = (to.MinX + to.MaxX) / 2;
        var tcy = (to.MinY + to.MaxY) / 2;

        // A point on each band's own centreline, as close to the other band as the band reaches.
        var p = from.Orientation == RoadOrientation.Vertical
            ? (fcx, Math.Clamp(tcy, from.MinY, from.MaxY))
            : (Math.Clamp(tcx, from.MinX, from.MaxX), fcy);
        var q = to.Orientation == RoadOrientation.Vertical
            ? (tcx, Math.Clamp(p.Item2, to.MinY, to.MaxY))
            : (Math.Clamp(p.Item1, to.MinX, to.MaxX), tcy);

        return (p, q);
    }

    /// <summary>
    /// One internal street of a cell. Most run the whole cell and join the collector frame at both ends
    /// (that is what closes a block); a minority reach one edge and die part way, which is what keeps a
    /// district from reading as graph paper.
    /// </summary>
    private static void AddNeighbourhoodStreet(
        LandUseModel landUse,
        RoadOptions options,
        MapBounds world,
        List<RoadBand> bands,
        List<(int Pos, int Width)> vertical,
        List<(int Pos, int Width)> horizontal,
        RoadOrientation orientation,
        int pos,
        int width,
        int alongFrom,
        int alongTo,
        ulong seed,
        int cx,
        int cy,
        int line,
        int stride,
        int clearance)
    {
        if (orientation == RoadOrientation.Vertical && !FitsRange(pos, width, world.MinX, world.MaxX))
            return;
        if (orientation == RoadOrientation.Horizontal && !FitsRange(pos, width, world.MinY, world.MaxY))
            return;

        var occupied = orientation == RoadOrientation.Vertical ? vertical : horizontal;
        if (TooClose(pos, width, occupied, clearance))
            return;

        var span = alongTo - alongFrom;
        var draw = WorldRandom.Positional01(seed, PassIds.RoadNetwork, NeighbourhoodSpan, cx * 16 + line, cy);
        int start;
        int end;
        if (draw < 0.82)
        {
            start = alongFrom;
            end = alongTo;
        }
        else if (draw < 0.91)
        {
            start = alongFrom;
            end = alongFrom + (int)(span * (0.55 + 0.35 * (draw - 0.82) / 0.09));
        }
        else
        {
            start = alongTo - (int)(span * (0.55 + 0.35 * (draw - 0.91) / 0.09));
            end = alongTo;
        }

        var runs = SettledRuns(landUse, orientation, pos, Zones.IsUrban, stride, world, start, end);
        var added = false;
        var reach = options.NeighbourhoodReachTiles;   // a run this close to the cell edge is snapped onto it
        foreach (var (runStart, runEnd) in runs)
        {
            var lo = runStart - start <= reach ? start : runStart;
            var hi = end - runEnd <= reach ? end : runEnd;
            if (hi - lo < options.NeighbourhoodMinRunTiles)
                continue;
            bands.Add(MakeBand(orientation, pos, width, RoadClass.Local, lo, hi, world));
            added = true;
        }

        if (added)
            occupied.Add((pos, width));
    }

    /// <summary>Contiguous runs (along the perpendicular axis) where the corridor passes through land the predicate accepts.</summary>
    private static List<(int Start, int End)> SettledRuns(
        LandUseModel landUse,
        RoadOrientation orientation,
        int pos,
        Func<Zone, bool> confine,
        int stride,
        MapBounds world) =>
        SettledRuns(landUse, orientation, pos, confine, stride, world,
            orientation == RoadOrientation.Vertical ? world.MinY : world.MinX,
            orientation == RoadOrientation.Vertical ? world.MaxY : world.MaxX);

    /// <summary>Contiguous runs of accepted land, restricted to <paramref name="alongMin"/>..<paramref name="alongMax"/>.</summary>
    private static List<(int Start, int End)> SettledRuns(
        LandUseModel landUse,
        RoadOrientation orientation,
        int pos,
        Func<Zone, bool> confine,
        int stride,
        MapBounds world,
        int alongMin,
        int alongMax)
    {
        var runs = new List<(int Start, int End)>();
        var min = Math.Max(alongMin, orientation == RoadOrientation.Vertical ? world.MinY : world.MinX);
        var max = Math.Min(alongMax, orientation == RoadOrientation.Vertical ? world.MaxY : world.MaxX);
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

        // Bridge the small non-urban gaps the land-use mosaic leaves inside settled land: a street
        // does not stop at a 16-tile park, and bridging is what keeps the network one component
        // instead of a scatter of isolated strips (W1). The gap to bridge is a property of the
        // zoning lattice, not of the probe stride: a 32-tile lattice alternates settled/unsettled
        // every block, so a stride-sized bridge leaves the corridor chopped into strips.
        var merge = Math.Max(Math.Max(1, stride) * 2, landUse.Options.BlockTiles * 2);
        if (runs.Count > 1)
        {
            var merged = new List<(int Start, int End)>(runs.Count);
            var (curStart, curEnd) = runs[0];
            for (var i = 1; i < runs.Count; i++)
            {
                if (runs[i].Start - curEnd <= merge)
                {
                    curEnd = runs[i].End;
                    continue;
                }

                merged.Add((curStart, curEnd));
                (curStart, curEnd) = runs[i];
            }

            merged.Add((curStart, curEnd));
            return merged;
        }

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
