namespace Genelife.Map.Generation.Terrain;

/// <summary>
/// Builds the coarse terrain model — world-generation passes 1–5 of
/// <c>docs/research/world-generation/00-architecture.md</c> §3 — as a pure,
/// deterministic function of <c>(worldBounds, seed, options)</c>:
///
/// <list type="number">
/// <item><description><b>Macro landform.</b> Relief is anchored on 1–2 map edges; the
/// opposite edges are the low, drainage-outlet sides. There is no sea (PO ruling
/// 2026-11-30), so this replaces the withdrawn distance-to-coast ramp with a
/// distance-to-edge ramp — and it is what gives drainage a direction.</description></item>
/// <item><description><b>Elevation.</b> Domain-warped fBm hills and ridged mountains,
/// amplitude gated by the relief ramp.</description></item>
/// <item><description><b>Hydrology.</b> Priority-Flood depression fill, then a D8 flow
/// graph and accumulation — lakes, rivers and marshes fall out of the same pass.</description></item>
/// <item><description><b>Climate.</b> Temperature from lapse rate + a seeded regional
/// gradient + continentality; precipitation by wind-order moisture advection with
/// orographic lift (rain shadows emerge from the terrain).</description></item>
/// <item><description><b>Biomes.</b> Rank-normalised Whittaker (temperature × moisture)
/// with water, cliff, alpine and riparian overrides.</description></item>
/// </list>
///
/// <para>
/// The whole value path is integer fixed point (<see cref="FixedNoise"/>); the only
/// floating-point use is the river-width power curve and the per-tile bilinear
/// reconstruction, both quantised before they cross a boundary.
/// </para>
/// </summary>
public static class TerrainModelBuilder
{
    private const uint ChannelWarpX = 0x1001;
    private const uint ChannelWarpY = 0x1002;
    private const uint ChannelHills = 0x2001;
    private const uint ChannelMountains = 0x2002;
    private const uint ChannelBelt = 0x2003;

    public static TerrainModel Build(MapOptions options, TerrainOptions? terrainOptions = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Build(options.Bounds, unchecked((ulong)(uint)options.Seed), terrainOptions);
    }

    public static TerrainModel Build(MapBounds world, ulong seed, TerrainOptions? terrainOptions = null)
    {
        var options = terrainOptions ?? TerrainOptions.Default;
        var grid = new CoarseGrid(world, options.CellTiles);
        var anchors = ChooseAnchors(seed, options);
        var model = new TerrainModel(grid, options, seed, anchors);

        BuildLandform(model);
        BuildElevation(model);
        BuildHydrology(model);
        BuildClimate(model);
        BuildBiomes(model);

        return model;
    }

    // ── Pass 1 — macro landform ─────────────────────────────────────────────

    private static EdgeAnchor ChooseAnchors(ulong seed, TerrainOptions options)
    {
        var h = WorldRandom.Positional(seed, TerrainPasses.Landform, 0, 0, 0);
        var primary = (int)(h % 4);                       // 0=N 1=E 2=S 3=W
        var twoEdges = (int)((h >> 16) % 1000) < options.TwoEdgeChancePerMille;
        var secondary = (primary + 1) % 4;                // the adjacent edge, for a corner

        var high = new bool[4];
        high[primary] = true;
        if (twoEdges)
            high[secondary] = true;

        return new EdgeAnchor(high[0], high[2], high[1], high[3]);
    }

    private static void BuildLandform(TerrainModel model)
    {
        var grid = model.Grid;
        var world = grid.World;
        var options = model.Options;
        var anchors = model.Anchors;

        // The low (outlet) edges are the opposites of the high ones.
        var lowNorth = anchors.South;
        var lowSouth = anchors.North;
        var lowEast = anchors.West;
        var lowWest = anchors.East;

        // Distance from the low (outlet) edge, in tiles, for every cell.
        var maxDistance = 1;
        for (var cy = 0; cy < grid.Rows; cy++)
        {
            var ty = grid.CentreTileY(grid.MinCellY + cy);
            for (var cx = 0; cx < grid.Columns; cx++)
            {
                var tx = grid.CentreTileX(grid.MinCellX + cx);
                var index = cy * grid.Columns + cx;

                var distance = int.MaxValue;
                if (lowSouth) distance = Math.Min(distance, ty - world.MinY);
                if (lowNorth) distance = Math.Min(distance, world.MaxY - ty);
                if (lowWest) distance = Math.Min(distance, tx - world.MinX);
                if (lowEast) distance = Math.Min(distance, world.MaxX - tx);
                if (distance == int.MaxValue)
                    distance = 0;

                model.EdgeDistanceTiles[index] = distance;
                maxDistance = Math.Max(maxDistance, distance);
            }
        }

        // The ramp spans the whole map, not a fixed 4000 tiles: a ramp that saturates
        // leaves the far quadrant with no base gradient, and noise alone then fills a
        // single huge shallow basin there (the failure this re-anchoring exists to fix).
        var rampTiles = Math.Max(1, (int)((long)maxDistance * options.ReliefRampFractionPerMille / 1000));

        for (var index = 0; index < grid.CellCount; index++)
        {
            var t = Math.Min(FixedNoise.One, (int)((long)model.EdgeDistanceTiles[index] * FixedNoise.One / rampTiles));
            var relief = options.ReliefMinMetres +
                         (int)((long)(options.ReliefMaxMetres - options.ReliefMinMetres) * t >> 16);
            model.ReliefMetres[index] = (short)relief;
        }
    }

    // ── Pass 2 — elevation ──────────────────────────────────────────────────

    private static void BuildElevation(TerrainModel model)
    {
        var grid = model.Grid;
        var options = model.Options;
        var seed = model.Seed;
        var warpScale = 2 * options.WarpPerMille * FixedNoise.One / 1000;

        for (var cy = 0; cy < grid.Rows; cy++)
        {
            var ty = grid.CentreTileY(grid.MinCellY + cy);
            for (var cx = 0; cx < grid.Columns; cx++)
            {
                var tx = grid.CentreTileX(grid.MinCellX + cx);
                var index = cy * grid.Columns + cx;

                var wq0 = FixedNoise.Fbm(seed, ChannelWarpX,
                    FixedNoise.ToNormalized(tx, options.ContinentalWavelength),
                    FixedNoise.ToNormalized(ty, options.ContinentalWavelength), 2);
                var wq1 = FixedNoise.Fbm(seed, ChannelWarpY,
                    FixedNoise.ToNormalized(tx, options.ContinentalWavelength),
                    FixedNoise.ToNormalized(ty, options.ContinentalWavelength), 2);
                var dispX = FixedNoise.Mul(wq0 - FixedNoise.One / 2, warpScale);
                var dispY = FixedNoise.Mul(wq1 - FixedNoise.One / 2, warpScale);

                var hills = FixedNoise.Flatten(FixedNoise.Fbm(seed, ChannelHills,
                    FixedNoise.ToNormalized(tx, options.HillsWavelength) + dispX,
                    FixedNoise.ToNormalized(ty, options.HillsWavelength) + dispY, 5));

                var ridged = FixedNoise.Flatten(FixedNoise.Ridged(seed, ChannelMountains,
                    FixedNoise.ToNormalized(tx, options.MountainWavelength) + dispX,
                    FixedNoise.ToNormalized(ty, options.MountainWavelength) + dispY, 3));

                var belt = FixedNoise.RampSmooth(
                    (int)(0.55 * FixedNoise.One), (int)(0.75 * FixedNoise.One),
                    FixedNoise.Fbm(seed, ChannelBelt,
                        FixedNoise.ToNormalized(tx, options.BeltWavelength) + dispX,
                        FixedNoise.ToNormalized(ty, options.BeltWavelength) + dispY, 2));

                var mountains = FixedNoise.Mul(ridged, belt);
                var ramp = model.ReliefMetres[index];
                var shape = (35L * hills + 65L * mountains) / 100; // 0..One

                // A monotone base ramp (ramp/2) with the noise riding on top (up to
                // ramp/2 more), so drainage always has a direction and no broad flat
                // shelf is left for noise to fill.
                var metres = options.FloorMetres + (int)((long)ramp * (FixedNoise.One + shape) >> 17);
                model.ElevationDm[index] = (short)(metres * 10);
            }
        }

        BuildSlope(model);
    }

    private static void BuildSlope(TerrainModel model)
    {
        var grid = model.Grid;
        for (var cy = 0; cy < grid.Rows; cy++)
        {
            for (var cx = 0; cx < grid.Columns; cx++)
            {
                var x0 = Math.Max(0, cx - 1);
                var x1 = Math.Min(grid.Columns - 1, cx + 1);
                var y0 = Math.Max(0, cy - 1);
                var y1 = Math.Min(grid.Rows - 1, cy + 1);
                var index = cy * grid.Columns + cx;

                var dzdx = (model.ElevationDm[cy * grid.Columns + x1] - model.ElevationDm[cy * grid.Columns + x0]) / 10.0;
                var dzdy = (model.ElevationDm[y1 * grid.Columns + cx] - model.ElevationDm[y0 * grid.Columns + cx]) / 10.0;
                var run = (x1 - x0) * grid.CellTiles;
                var rise = (y1 - y0) * grid.CellTiles;

                var gx = run == 0 ? 0 : dzdx / run;
                var gy = rise == 0 ? 0 : dzdy / rise;
                var gradient = Math.Sqrt(gx * gx + gy * gy);
                model.SlopePercent[index] = (byte)Math.Clamp((int)Math.Round(gradient * 100), 0, 255);
            }
        }
    }

    // ── Pass 3 — hydrology (Priority-Flood then D8) ─────────────────────────

    private static void BuildHydrology(TerrainModel model)
    {
        var grid = model.Grid;
        var n = grid.CellCount;
        var elevation = model.ElevationDm;
        var filled = model.FilledDm;
        var downstream = model.Downstream;
        var popOrder = model.PopOrder;

        var visited = new bool[n];
        var order = new int[n];
        Array.Fill(order, -1);
        Array.Fill(downstream, -1);

        // Priority-Flood: seed every boundary cell, flood inward raising interior
        // cells to their spill point. Key = (filled << 20) | index is a total order,
        // so .NET's PriorityQueue (which is not stable) still dequeues deterministically.
        var queue = new PriorityQueue<int, long>();
        for (var cy = 0; cy < grid.Rows; cy++)
        {
            for (var cx = 0; cx < grid.Columns; cx++)
            {
                if (!grid.IsBoundaryCell(grid.MinCellX + cx, grid.MinCellY + cy))
                    continue;
                var index = cy * grid.Columns + cx;
                visited[index] = true;
                filled[index] = elevation[index];
                queue.Enqueue(index, Key(filled[index], index));
            }
        }

        var step = 0;
        while (queue.Count > 0)
        {
            var c = queue.Dequeue();
            order[c] = step++;
            var cx = c % grid.Columns;
            var cy = c / grid.Columns;

            for (var d = 0; d < Neighbours.Length; d++)
            {
                var nx = cx + Neighbours[d].X;
                var ny = cy + Neighbours[d].Y;
                if (nx < 0 || ny < 0 || nx >= grid.Columns || ny >= grid.Rows)
                    continue;

                var nb = ny * grid.Columns + nx;
                if (visited[nb])
                    continue;

                visited[nb] = true;
                filled[nb] = (short)Math.Max(elevation[nb], filled[c]);
                downstream[nb] = c;
                queue.Enqueue(nb, Key(filled[nb], nb));
            }
        }

        Array.Copy(order, popOrder, n);

        // Hydrology settles before accumulation: endorheic flagging and the single-outlet
        // resolution both rewrite `downstream`, so the flow graph the accumulation is measured
        // on is the final one.
        LabelLakes(model);
        ComputeAccumulation(model);

        ClassifyWater(model);
    }

    /// <summary>
    /// Flow accumulation over the final flow graph: <c>acc = 1 + Σ acc(upstream)</c>. The graph
    /// is a forest (out-degree ≤ 1), so a Kahn topological pass — leaves first — completes every
    /// cell's upstream total before it is added to its downstream neighbour. This does not rely
    /// on the priority-flood pop order, which the single-outlet re-route changes.
    /// </summary>
    private static void ComputeAccumulation(TerrainModel model)
    {
        var n = model.Grid.CellCount;
        var downstream = model.Downstream;
        var accumulation = model.FlowAccumulation;
        Array.Fill(accumulation, 1);

        var remainingUpstream = new int[n];
        for (var c = 0; c < n; c++)
        {
            var down = downstream[c];
            if (down >= 0)
                remainingUpstream[down]++;
        }

        var queue = new Queue<int>();
        for (var c = 0; c < n; c++)
            if (remainingUpstream[c] == 0)
                queue.Enqueue(c);

        while (queue.Count > 0)
        {
            var c = queue.Dequeue();
            var down = downstream[c];
            if (down < 0)
                continue;

            accumulation[down] += accumulation[c];
            if (--remainingUpstream[down] == 0)
                queue.Enqueue(down);
        }
    }

    // Key = (filled << 32) | index is a total order, so .NET's PriorityQueue (which is not
    // stable) still dequeues deterministically. The index gets the low 32 bits, so the key
    // stays a true total order for every world the study allows (32 000² = 4.0 M cells < 2³²);
    // a 20-bit shift would overflow into the filled bits at the 32 000 side.
    private static long Key(int filled, int index) => ((long)filled << 32) | (uint)index;

    private static void ClassifyWater(TerrainModel model)
    {
        var grid = model.Grid;
        var n = grid.CellCount;
        var options = model.Options;
        var cellAreaM2 = (long)grid.CellTiles * grid.CellTiles;

        for (var i = 0; i < n; i++)
        {
            var depth = model.FilledDm[i] - model.ElevationDm[i];
            if (depth >= options.LakeDepthDm)
                model.Water[i] = WaterClass.Lake;
            else if (depth > 0)
                model.Water[i] = WaterClass.Marsh;
            else if (model.FlowAccumulation[i] > options.MinRiverAreaCells)
                model.Water[i] = WaterClass.River;
            else
                model.Water[i] = WaterClass.Dry;

            if (model.Water[i] == WaterClass.River)
            {
                var areaKm2 = model.FlowAccumulation[i] * (double)cellAreaM2 / 1_000_000.0;
                var width = 1.5 * Math.Pow(areaKm2, 0.4);
                model.RiverWidthTiles[i] = (ushort)Math.Clamp((int)Math.Round(width), 3, 200);
            }
        }
    }

    private static void LabelLakes(TerrainModel model)
    {
        var grid = model.Grid;
        var n = grid.CellCount;
        Array.Fill(model.LakeId, -1);

        var componentArea = new List<int>();
        var componentCells = new List<List<int>>();
        var stack = new Stack<int>();

        // A water body is the whole filled basin (every cell priority-flood raised),
        // 8-connected to match the flow graph — not just its deep core — so the
        // component and the drainage share one connectivity.
        for (var seed = 0; seed < n; seed++)
        {
            if (model.FilledDm[seed] - model.ElevationDm[seed] <= 0 || model.LakeId[seed] >= 0)
                continue;

            var id = componentArea.Count;
            var cells = new List<int>();
            stack.Push(seed);
            model.LakeId[seed] = id;

            while (stack.Count > 0)
            {
                var c = stack.Pop();
                cells.Add(c);

                var cx = c % grid.Columns;
                var cy = c / grid.Columns;
                for (var d = 0; d < Neighbours.Length; d++)
                {
                    var nx = cx + Neighbours[d].X;
                    var ny = cy + Neighbours[d].Y;
                    if (nx < 0 || ny < 0 || nx >= grid.Columns || ny >= grid.Rows)
                        continue;
                    var nb = ny * grid.Columns + nx;
                    if (model.LakeId[nb] < 0 && model.FilledDm[nb] - model.ElevationDm[nb] > 0)
                    {
                        model.LakeId[nb] = id;
                        stack.Push(nb);
                    }
                }
            }

            componentArea.Add(cells.Count);
            componentCells.Add(cells);
        }

        // Endorheic basins are the largest depressions, chosen by area (independent of routing).
        // They are the second legal case §10.1 gives the "one lake outlet" assertion: a closed
        // basin that never reaches the map edge.
        var byArea = new int[componentArea.Count];
        for (var i = 0; i < byArea.Length; i++)
            byArea[i] = i;
        Array.Sort(byArea, (a, b) =>
        {
            var c = componentArea[b].CompareTo(componentArea[a]);
            return c != 0 ? c : a.CompareTo(b);
        });

        var endorheicCount = Math.Min(model.Options.EndorheicBasins, byArea.Length);
        var endorheic = new int[endorheicCount];
        for (var i = 0; i < endorheicCount; i++)
            endorheic[i] = byArea[i];

        ResolveFlatRegions(model);

        // A closed basin is terminal: cut every cell of it that would leave the basin, so it never
        // reaches the map edge.
        for (var i = 0; i < endorheicCount; i++)
        {
            var id = endorheic[i];
            foreach (var c in componentCells[id])
            {
                var down = model.Downstream[c];
                if (down < 0 || model.LakeId[down] != id)
                    model.Downstream[c] = -1;
            }
        }

        model.EndorheicLakes = endorheic;
    }

    /// <summary>
    /// Flat-resolution: gives every lake exactly one outlet. Priority-Flood leaves an arbitrary
    /// spanning tree inside every flat region — a maximal 8-connected set of cells at one filled
    /// level — and a lake surface and its flat rim are one such region, so the flood can cross the
    /// boundary at any rim cell and leave one lake draining at several separated points: the
    /// "half-outlet artefact" §5.3 names and §11 marks hard. This rebuilds each region that
    /// contains a lake as a single breadth-first tree rooted at one exit, then roots each lake in
    /// it at the single lake cell nearest that exit. The lake therefore leaves the region at
    /// exactly one cell, and the graph stays a forest: the region tree is rooted at a cell whose
    /// downstream is strictly lower, so no chain can climb back up into the flat level.
    /// </summary>
    private static void ResolveFlatRegions(TerrainModel model)
    {
        var grid = model.Grid;
        var n = grid.CellCount;

        var regionSeen = new bool[n];
        var bfsSeen = new bool[n];
        var lakeSeen = new bool[n];
        var parent = new int[n];
        var depth = new int[n];
        var region = new List<int>();
        var handledLakes = new HashSet<int>();
        var bestOutlet = new Dictionary<int, int>();
        var queue = new Queue<int>();

        for (var seed = 0; seed < n; seed++)
        {
            if (regionSeen[seed] || model.FilledDm[seed] - model.ElevationDm[seed] <= 0)
                continue; // only a region that contains a lake cell can have a lake outlet

            var level = model.FilledDm[seed];

            // The flat region: every cell 8-connected to the seed at the same filled level.
            region.Clear();
            regionSeen[seed] = true;
            region.Add(seed);
            queue.Clear();
            queue.Enqueue(seed);
            while (queue.Count > 0)
            {
                var c = queue.Dequeue();
                var cx = c % grid.Columns;
                var cy = c / grid.Columns;
                for (var d = 0; d < Neighbours.Length; d++)
                {
                    var nx = cx + Neighbours[d].X;
                    var ny = cy + Neighbours[d].Y;
                    if (nx < 0 || ny < 0 || nx >= grid.Columns || ny >= grid.Rows)
                        continue;
                    var nb = ny * grid.Columns + nx;
                    if (!regionSeen[nb] && model.FilledDm[nb] == level)
                    {
                        regionSeen[nb] = true;
                        region.Add(nb);
                        queue.Enqueue(nb);
                    }
                }
            }

            // The exit: the region cell next to the lowest cell outside the region (ties to the
            // lower index). A cell whose downstream already leaves the map edge also counts, so an
            // edge basin still drains.
            var exit = -1;
            var exitNeighbour = int.MaxValue;
            var terminal = -1;
            foreach (var c in region)
            {
                var cx = c % grid.Columns;
                var cy = c / grid.Columns;
                for (var d = 0; d < Neighbours.Length; d++)
                {
                    var nx = cx + Neighbours[d].X;
                    var ny = cy + Neighbours[d].Y;
                    if (nx < 0 || ny < 0 || nx >= grid.Columns || ny >= grid.Rows)
                        continue;
                    var nb = ny * grid.Columns + nx;
                    if (model.FilledDm[nb] >= level)
                        continue;
                    if (model.FilledDm[nb] < exitNeighbour || (model.FilledDm[nb] == exitNeighbour && (exit < 0 || c < exit)))
                    {
                        exitNeighbour = model.FilledDm[nb];
                        exit = c;
                    }
                }

                if (model.Downstream[c] < 0 && (terminal < 0 || c < terminal))
                    terminal = c;
            }

            if (exit < 0)
                exit = terminal; // no lower neighbour: drain to the map edge if the region touches it

            if (exit < 0)
                continue; // the region cannot drain at all; leave priority-flood's tree

            // Breadth-first tree of the whole region, rooted at the exit.
            bfsSeen[exit] = true;
            depth[exit] = 0;
            parent[exit] = -1;
            queue.Clear();
            queue.Enqueue(exit);
            while (queue.Count > 0)
            {
                var c = queue.Dequeue();
                var cx = c % grid.Columns;
                var cy = c / grid.Columns;
                for (var d = 0; d < Neighbours.Length; d++)
                {
                    var nx = cx + Neighbours[d].X;
                    var ny = cy + Neighbours[d].Y;
                    if (nx < 0 || ny < 0 || nx >= grid.Columns || ny >= grid.Rows)
                        continue;
                    var nb = ny * grid.Columns + nx;
                    if (bfsSeen[nb] || model.FilledDm[nb] != level)
                        continue;
                    bfsSeen[nb] = true;
                    depth[nb] = depth[c] + 1;
                    parent[nb] = c;
                    queue.Enqueue(nb);
                }
            }

            // Region cells drain along the tree; the exit keeps the downstream that already leaves
            // the region (a lower cell, or the map edge).
            foreach (var c in region)
                if (c != exit)
                    model.Downstream[c] = parent[c];

            // Each lake in the region leaves it at exactly one cell — the lake cell nearest the
            // exit — and every other lake cell is re-rooted onto it along an 8-connected tree, so
            // the whole lake drains through one outlet.
            bestOutlet.Clear();
            foreach (var c in region)
            {
                var id = model.LakeId[c];
                if (id < 0)
                    continue;
                if (!bestOutlet.TryGetValue(id, out var current) ||
                    depth[c] < depth[current] ||
                    (depth[c] == depth[current] && c < current))
                    bestOutlet[id] = c;
            }

            handledLakes.Clear();
            foreach (var c in region)
            {
                var id = model.LakeId[c];
                if (id < 0 || !handledLakes.Add(id))
                    continue;

                var outlet = bestOutlet[id];

                // The outlet is the lake cell nearest the exit, so the region tree already sends it
                // to a cell outside the lake — unless it is the exit itself, which keeps the
                // downstream that leaves the region.
                if (outlet != exit)
                    model.Downstream[outlet] = parent[outlet];

                lakeSeen[outlet] = true;
                queue.Clear();
                queue.Enqueue(outlet);
                while (queue.Count > 0)
                {
                    var p = queue.Dequeue();
                    var px = p % grid.Columns;
                    var py = p / grid.Columns;
                    for (var d = 0; d < Neighbours.Length; d++)
                    {
                        var nx = px + Neighbours[d].X;
                        var ny = py + Neighbours[d].Y;
                        if (nx < 0 || ny < 0 || nx >= grid.Columns || ny >= grid.Rows)
                            continue;
                        var nb = ny * grid.Columns + nx;
                        if (lakeSeen[nb] || model.LakeId[nb] != id)
                            continue;
                        lakeSeen[nb] = true;
                        model.Downstream[nb] = p;
                        queue.Enqueue(nb);
                    }
                }
            }

            foreach (var c in region)
            {
                bfsSeen[c] = false;
                lakeSeen[c] = false;
            }
        }
    }

    // ── Pass 4 — climate ────────────────────────────────────────────────────

    private static void BuildClimate(TerrainModel model)
    {
        BuildTemperature(model);
        BuildPrecipitation(model);

        // The wind sweep and the lapse term both carry cell-scale variation; smoothing
        // the climate fields before they are rank-normalised is what keeps the Whittaker
        // grid from producing salt-and-pepper biomes (§7.1, §8.4).
        for (var pass = 0; pass < model.Options.ClimateSmoothPasses; pass++)
        {
            Smooth(model.Grid, model.TemperatureDeciC);
            Smooth(model.Grid, model.PrecipitationMm);
        }
    }

    private static void Smooth(CoarseGrid grid, short[] field)
    {
        var copy = new short[field.Length];
        Array.Copy(field, copy, field.Length);

        for (var cy = 0; cy < grid.Rows; cy++)
        {
            for (var cx = 0; cx < grid.Columns; cx++)
            {
                var sum = 0;
                var count = 0;
                for (var oy = -1; oy <= 1; oy++)
                {
                    var ny = cy + oy;
                    if (ny < 0 || ny >= grid.Rows)
                        continue;
                    for (var ox = -1; ox <= 1; ox++)
                    {
                        var nx = cx + ox;
                        if (nx < 0 || nx >= grid.Columns)
                            continue;
                        sum += copy[ny * grid.Columns + nx];
                        count++;
                    }
                }

                field[cy * grid.Columns + cx] = (short)(sum / count);
            }
        }
    }

    private static void Smooth(CoarseGrid grid, ushort[] field)
    {
        var copy = new ushort[field.Length];
        Array.Copy(field, copy, field.Length);

        for (var cy = 0; cy < grid.Rows; cy++)
        {
            for (var cx = 0; cx < grid.Columns; cx++)
            {
                var sum = 0;
                var count = 0;
                for (var oy = -1; oy <= 1; oy++)
                {
                    var ny = cy + oy;
                    if (ny < 0 || ny >= grid.Rows)
                        continue;
                    for (var ox = -1; ox <= 1; ox++)
                    {
                        var nx = cx + ox;
                        if (nx < 0 || nx >= grid.Columns)
                            continue;
                        sum += copy[ny * grid.Columns + nx];
                        count++;
                    }
                }

                field[cy * grid.Columns + cx] = (ushort)(sum / count);
            }
        }
    }

    private static void BuildTemperature(TerrainModel model)
    {
        var grid = model.Grid;
        var options = model.Options;
        var h = WorldRandom.Positional(model.Seed, TerrainPasses.Climate, 0, 0, 0);

        var baseTemperature = 120 + (int)(h % 81);                 // 12.0–20.0 °C
        var gradient = -30 + (int)((h >> 8) % 61);                 // −3.0–+3.0 °C
        var axis = (int)((h >> 24) % 4);
        var (ax, ay) = Axis(axis);

        var centreX = (grid.World.MinX + grid.World.MaxX) / 2.0;
        var centreY = (grid.World.MinY + grid.World.MaxY) / 2.0;
        var half = Math.Max(1.0, Math.Max(grid.World.Width, grid.World.Height) / 2.0);

        for (var cy = 0; cy < grid.Rows; cy++)
        {
            var ty = grid.CentreTileY(grid.MinCellY + cy);
            for (var cx = 0; cx < grid.Columns; cx++)
            {
                var tx = grid.CentreTileX(grid.MinCellX + cx);
                var index = cy * grid.Columns + cx;

                var projection = (ax * (tx - centreX) + ay * (ty - centreY)) / half; // −1..1
                var continentality = Math.Clamp(model.EdgeDistanceTiles[index] / (double)options.ReliefRampTiles, 0, 1);

                var lapse = model.ElevationDm[index] * (long)options.LapsePerMille / 10000; // dm × 0.1 × °C/m
                var temperature = baseTemperature
                                  - (int)lapse
                                  + (int)(gradient * projection)
                                  - (int)(options.ContinentalityDeciC * continentality);

                model.TemperatureDeciC[index] = (short)temperature;
            }
        }
    }

    private static void BuildPrecipitation(TerrainModel model)
    {
        var grid = model.Grid;
        var options = model.Options;
        var n = grid.CellCount;
        var h = WorldRandom.Positional(model.Seed, TerrainPasses.Climate, 1, 0, 0);

        var wind = (int)(h % 8);
        var (dx, dy) = WindVector(wind);

        // Process cells upwind-first: sort by the projection onto the wind vector,
        // then by index, so the order is total and independent of the grid layout.
        var order = new int[n];
        for (var i = 0; i < n; i++)
            order[i] = i;
        Array.Sort(order, (a, b) =>
        {
            var ca = a % grid.Columns * dx + a / grid.Columns * dy;
            var cb = b % grid.Columns * dx + b / grid.Columns * dy;
            var c = ca.CompareTo(cb);
            return c != 0 ? c : a.CompareTo(b);
        });

        var moisture = new int[n];
        var precipitation = model.PrecipitationMm;

        for (var i = 0; i < n; i++)
        {
            var c = order[i];
            var cx = c % grid.Columns;
            var cy = c / grid.Columns;
            var ux = cx - dx;
            var uy = cy - dy;

            var hasUpwind = ux >= 0 && uy >= 0 && ux < grid.Columns && uy < grid.Rows;
            var upwind = hasUpwind ? uy * grid.Columns + ux : -1;

            // Water reloads moisture; a dry upwind cell passes its moisture on.
            if (!hasUpwind || model.Water[upwind] is WaterClass.Lake or WaterClass.River)
                moisture[c] = options.MoistureBase;
            else
                moisture[c] = moisture[upwind];

            var lift = hasUpwind ? Math.Max(0, (model.ElevationDm[c] - model.ElevationDm[upwind]) / 10) : 0;
            var rain = 12L * lift + 15L * moisture[c] / 10;   // 1.2 mm/m of lift + 1.5 mm per moisture unit
            rain = Math.Clamp(rain, options.PrecipitationMinMm, options.PrecipitationMaxMm);
            precipitation[c] = (ushort)rain;

            moisture[c] = (int)Math.Max(0, moisture[c] - rain * 8 / 10);
        }
    }

    // ── Pass 5 — biomes ─────────────────────────────────────────────────────

    private static void BuildBiomes(TerrainModel model)
    {
        var grid = model.Grid;
        var options = model.Options;
        var n = grid.CellCount;

        var temperaturePercentile = new byte[n];
        var precipitationPercentile = new byte[n];
        RankNormalise(model.Water, i => model.TemperatureDeciC[i], temperaturePercentile);
        RankNormalise(model.Water, i => model.PrecipitationMm[i], precipitationPercentile);

        for (var i = 0; i < n; i++)
            model.Biome[i] = (byte)Classify(model, i, temperaturePercentile[i], precipitationPercentile[i]);

        model.MergedAwayBiomeIds = CleanupBiomes(model);

        for (var i = 0; i < n; i++)
            model.Material[i] = (byte)MaterialFor(model, i);
    }

    /// <summary>
    /// The S8 cleanup for the biome layer (<c>00-architecture.md</c> §3): a 3×3 majority filter,
    /// then merge every connected component of a land biome below a minimum area into the
    /// surrounding majority. This is what turns a per-cell classification into regions rather than
    /// salt-and-pepper, and it is why the speckle check (§11) is measured on the cleaned map.
    ///
    /// <para>
    /// The merge runs to a fixed point rather than for a fixed number of iterations. It labels
    /// every land component each round and merges each one below <c>minArea</c> into its largest
    /// <b>4-connected</b> neighbour of a different biome, repeating until a round changes nothing.
    /// Merging into a 4-connected neighbour (rather than an 8-connected one) guarantees the
    /// merged cells join an existing component, so each merge strictly reduces the component
    /// count and the loop converges. An earlier 8-connected, fixed-32-iteration version oscillated
    /// between neighbours and left mergeable fragments behind.
    /// </para>
    ///
    /// <para>
    /// A component whose only 4-neighbours are water is a river/lake island. Reclassification
    /// cannot merge it — whatever biome it became, it would still be a water-isolated component —
    /// so it is left as the legitimate geography it is. The §11 speckle report separates those
    /// islands from the speckle this pass removes.
    /// </para>
    /// </summary>
    /// <returns>
    /// The ids of the declared land biomes this pass removed entirely — present right after
    /// classification and absent once the merge finished — so the §11 report can name them.
    /// </returns>
    private static int[] CleanupBiomes(TerrainModel model)
    {
        var grid = model.Grid;
        var n = grid.CellCount;

        // Snapshot the emitted biome set before any cleanup, so the report can name the biomes
        // §8.3 actually removed. Bookkeeping only — it reads no cell differently.
        var emittedBeforeCleanup = new bool[256];
        var landCells = 0;
        for (var i = 0; i < n; i++)
            if (model.Water[i] == WaterClass.Dry)
            {
                landCells++;
                emittedBeforeCleanup[model.Biome[i]] = true;
            }

        var minArea = Math.Max(1, (int)((long)landCells * model.Options.MinBiomeComponentPerMille / 1000));
        var minShare = Math.Max(1, (int)((long)landCells * model.Options.MinBiomeSharePerMille / 1000));

        // Smooth first: the majority filter erodes thin bands (a 1-cell riparian strip
        // disappears into its neighbours), and running it before the merge means the
        // merge has the last word, so the finished map has no mergeable component below minArea.
        for (var pass = 0; pass < model.Options.BiomeMajorityPasses; pass++)
            MajorityFilter(model);

        var seen = new bool[n];
        var biomeArea = new int[256];
        var component = new List<int>();
        var stack = new Stack<int>();

        for (var round = 0; round < MaxBiomeMergeRounds; round++)
        {
            Array.Clear(seen);
            Array.Clear(biomeArea);
            for (var i = 0; i < n; i++)
                if (model.Water[i] == WaterClass.Dry)
                    biomeArea[model.Biome[i]]++;
            var merged = false;

            for (var start = 0; start < n; start++)
            {
                if (seen[start] || model.Water[start] != WaterClass.Dry)
                    continue;

                var biome = model.Biome[start];
                component.Clear();
                stack.Push(start);
                seen[start] = true;

                while (stack.Count > 0)
                {
                    var c = stack.Pop();
                    component.Add(c);
                    var cx = c % grid.Columns;
                    var cy = c / grid.Columns;
                    for (var d = 0; d < 4; d++)
                    {
                        var nx = cx + (d == 0 ? 1 : d == 2 ? -1 : 0);
                        var ny = cy + (d == 1 ? 1 : d == 3 ? -1 : 0);
                        if (nx < 0 || ny < 0 || nx >= grid.Columns || ny >= grid.Rows)
                            continue;
                        var nb = ny * grid.Columns + nx;
                        if (!seen[nb] && model.Water[nb] == WaterClass.Dry && model.Biome[nb] == biome)
                        {
                            seen[nb] = true;
                            stack.Push(nb);
                        }
                    }
                }

                if (component.Count >= minArea)
                    continue;

                // Never take a biome below §11's 0.5 % floor: if this component is one of the last
                // the biome has, leave it rather than erase a real biome in the name of cleanup.
                if (biomeArea[biome] >= minShare && biomeArea[biome] - component.Count < minShare)
                    continue;

                var replacement = MajorityNeighbour(model, component, biome);
                if (replacement is not { } value)
                    continue; // water-isolated island: unmergeable, leave it

                foreach (var c in component)
                    model.Biome[c] = value;
                biomeArea[biome] -= component.Count;
                biomeArea[value] += component.Count;
                merged = true;
            }

            if (!merged)
                break;
        }

        var presentAfterCleanup = new bool[256];
        for (var i = 0; i < n; i++)
            if (model.Water[i] == WaterClass.Dry)
                presentAfterCleanup[model.Biome[i]] = true;

        var mergedAway = new List<int>();
        for (var b = 0; b < emittedBeforeCleanup.Length; b++)
            if (emittedBeforeCleanup[b] && !presentAfterCleanup[b])
                mergedAway.Add(b);

        return mergedAway.ToArray();
    }

    /// <summary>Safety cap for the fixed-point merge; the loop breaks as soon as a round changes nothing.</summary>
    private const int MaxBiomeMergeRounds = 64;

    /// <summary>
    /// The biome a component should merge into: the land biome sharing the longest 4-connected
    /// border with it, ignoring its own biome (merging into itself is a no-op). Returns null when
    /// every 4-neighbour is water — a water-isolated island that cannot be merged.
    /// </summary>
    private static byte? MajorityNeighbour(TerrainModel model, List<int> component, byte componentBiome)
    {
        var grid = model.Grid;
        var votes = new int[256];

        foreach (var c in component)
        {
            var cx = c % grid.Columns;
            var cy = c / grid.Columns;
            for (var d = 0; d < 4; d++)
            {
                var nx = cx + (d == 0 ? 1 : d == 2 ? -1 : 0);
                var ny = cy + (d == 1 ? 1 : d == 3 ? -1 : 0);
                if (nx < 0 || ny < 0 || nx >= grid.Columns || ny >= grid.Rows)
                    continue;
                var nb = ny * grid.Columns + nx;
                if (model.Water[nb] != WaterClass.Dry)
                    continue;
                // Merging into the same biome is a no-op, so it must not win the vote:
                // a band split into pieces by a one-cell river would otherwise never
                // consolidate, which is exactly the speckle the merge exists to remove.
                if (model.Biome[nb] == componentBiome)
                    continue;
                votes[model.Biome[nb]]++;
            }
        }

        var best = -1;
        var bestCount = 0;
        for (var b = 0; b < votes.Length; b++)
        {
            if (votes[b] > bestCount)
            {
                bestCount = votes[b];
                best = b;
            }
        }

        return best < 0 ? null : (byte)best;
    }

    private static void MajorityFilter(TerrainModel model)
    {
        var grid = model.Grid;
        var n = grid.CellCount;
        var copy = new byte[n];
        Array.Copy(model.Biome, copy, n);

        for (var cy = 0; cy < grid.Rows; cy++)
        {
            for (var cx = 0; cx < grid.Columns; cx++)
            {
                var index = cy * grid.Columns + cx;
                if (model.Water[index] != WaterClass.Dry)
                    continue;

                var votes = new int[256];
                var best = copy[index];
                for (var oy = -1; oy <= 1; oy++)
                {
                    var ny = cy + oy;
                    if (ny < 0 || ny >= grid.Rows)
                        continue;
                    for (var ox = -1; ox <= 1; ox++)
                    {
                        var nx = cx + ox;
                        if (nx < 0 || nx >= grid.Columns)
                            continue;
                        var nb = ny * grid.Columns + nx;
                        if (model.Water[nb] != WaterClass.Dry)
                            continue;
                        votes[copy[nb]]++;
                    }
                }

                // The current biome wins a tie, so a pass never flips a cell for no reason.
                var bestCount = votes[best];
                for (var b = 0; b < votes.Length; b++)
                {
                    if (votes[b] > bestCount)
                    {
                        bestCount = votes[b];
                        best = (byte)b;
                    }
                }

                model.Biome[index] = best;
            }
        }
    }

    private static BiomeId Classify(TerrainModel model, int index, byte temperaturePct, byte precipitationPct)
    {
        var options = model.Options;

        switch (model.Water[index])
        {
            case WaterClass.Lake:
                return BiomeId.Lake;
            case WaterClass.River:
                return BiomeId.River;
            case WaterClass.Marsh:
                return BiomeId.Marsh;
        }

        if (model.SlopePercent[index] > options.CliffSlopePercent)
            return BiomeId.Cliff;

        if (model.ElevationDm[index] >= options.AlpineElevationDm)
            return BiomeId.Alpine;

        return Whittaker(temperaturePct, precipitationPct);
    }

    private static BiomeId Whittaker(byte temperaturePct, byte precipitationPct)
    {
        var t = temperaturePct * 5 / 256; // 0..4 cold→hot
        var p = precipitationPct * 5 / 256; // 0..4 arid→wet

        return (t, p) switch
        {
            (0, _) => BiomeId.Tundra,
            (1, 0) => BiomeId.Steppe,
            (1, 1) => BiomeId.DryGrass,
            (1, _) => BiomeId.BorealForest,
            (2, 0) => BiomeId.Steppe,
            (2, 1) => BiomeId.DryGrass,
            (2, 2) => BiomeId.Grassland,
            (2, _) => BiomeId.TemperateForest,
            (3, 0) => BiomeId.Desert,
            (3, 1) => BiomeId.Steppe,
            (3, 2) => BiomeId.Grassland,
            (3, _) => BiomeId.TemperateForest,
            (4, 0) => BiomeId.Desert,
            (4, 1) => BiomeId.Shrubland,
            (4, 2) => BiomeId.Savanna,
            (4, _) => BiomeId.Savanna,
            _ => BiomeId.Grassland
        };
    }

    private static MaterialId MaterialFor(TerrainModel model, int index)
    {
        if (model.TemperatureDeciC[index] < 0)
            return MaterialId.Snow;

        return (BiomeId)model.Biome[index] switch
        {
            BiomeId.Cliff => MaterialId.Rock,
            BiomeId.Alpine => MaterialId.Scree,
            BiomeId.Desert => MaterialId.Sand,
            BiomeId.Marsh => MaterialId.Mud,
            _ => MaterialId.Soil
        };
    }

    /// <summary>
    /// Assigns each land cell a percentile in <c>[0, 255]</c> by rank over the land
    /// cells only — the study's "rank-normalise before thresholding" step (§7.1),
    /// which is what keeps biome proportions stable across seeds.
    /// </summary>
    private static void RankNormalise(WaterClass[] water, Func<int, int> value, byte[] destination)
    {
        var count = water.Length;
        var land = new List<int>();
        for (var i = 0; i < count; i++)
            if (water[i] == WaterClass.Dry)
                land.Add(i);

        land.Sort((a, b) =>
        {
            var c = value(a).CompareTo(value(b));
            return c != 0 ? c : a.CompareTo(b);
        });

        if (land.Count == 0)
            return;

        for (var rank = 0; rank < land.Count; rank++)
        {
            var percentile = land.Count == 1 ? 128 : (int)((long)rank * 255 / (land.Count - 1));
            destination[land[rank]] = (byte)percentile;
        }
    }

    // ── Shared helpers ──────────────────────────────────────────────────────

    private static readonly (int X, int Y)[] Neighbours =
    [
        (1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0), (-1, -1), (0, -1), (1, -1)
    ];

    private static (int X, int Y) Axis(int axis) => axis switch
    {
        0 => (1, 0),
        1 => (1, 1),
        2 => (0, 1),
        _ => (1, -1)
    };

    private static (int X, int Y) WindVector(int wind) => wind switch
    {
        0 => (1, 0),
        1 => (1, 1),
        2 => (0, 1),
        3 => (-1, 1),
        4 => (-1, 0),
        5 => (-1, -1),
        6 => (0, -1),
        _ => (1, -1)
    };
}

/// <summary>The pass identities of the coarse terrain stages, salted into their positional draws.</summary>
public static class TerrainPasses
{
    public static readonly PassId Landform = new(1);
    public static readonly PassId Elevation = new(2);
    public static readonly PassId Hydrology = new(3);
    public static readonly PassId Climate = new(4);
    public static readonly PassId Biome = new(5);
}
