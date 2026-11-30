namespace Genelife.Map.Generation.Terrain;

/// <summary>
/// The measured credibility report for a <see cref="TerrainModel"/>. Every field is
/// one row of the validation table in
/// <c>01-terrain-and-climate/README.md</c> §11 (plus the water invariants of §5.3),
/// measured rather than asserted — the terrain should prove it is credible.
/// </summary>
public sealed record TerrainReport
{
    public required int Cells { get; init; }
    public required double WorldKm2 { get; init; }

    // Land / water (§11 row 1 — the 0.45 target is WITHDRAWN; land is 100 % by construction)
    public required double LandFraction { get; init; }
    public required double WaterFraction { get; init; }

    // Elevation (§11 row 2)
    public required int HighestPointMetres { get; init; }
    public required int LowestPointMetres { get; init; }

    // Hydrology (§11 rows 3–7, §5.3)
    public required double LakeCoverPercent { get; init; }
    public required double MarshCoverPercent { get; init; }
    public required int Headwaters { get; init; }
    public required double HeadwatersPer1024Km2 { get; init; }
    public required int MinRiverWidthTiles { get; init; }
    public required int MaxRiverWidthTiles { get; init; }
    public required bool FlowGraphIsForest { get; init; }
    public required int Lakes { get; init; }
    public required int LakesWithOneOutlet { get; init; }
    public required int EndorheicLakes { get; init; }
    public required int LakesWithManyOutlets { get; init; }

    // Biomes (§11 rows 8–9)
    public required double MaxBiomeSharePercent { get; init; }
    public required double MinBiomeSharePercent { get; init; }
    public required string MaxBiome { get; init; }
    public required string MinBiome { get; init; }
    public required int MaxBiomeComponents { get; init; }
    public required int SpeckleBudget { get; init; }

    /// <summary>
    /// The §11 speckle row measured honestly. <see cref="MaxBiomeComponents"/> is the literal
    /// count; <see cref="MaxBiomeIslandComponents"/> is the part of it that is water-isolated
    /// land (a biome component whose only 4-neighbours are water — a river/lake meander cut a
    /// piece off, which reclassification cannot merge), and
    /// <see cref="MaxBiomeComponentsExcludingIslands"/> is the part the S8 cleanup can act on.
    /// </summary>
    public required int MaxBiomeComponentsExcludingIslands { get; init; }
    public required int MaxBiomeIslandComponents { get; init; }

    /// <summary>
    /// The §11 biome-area floor measured over <b>present</b> (emitted) biomes only: the smallest
    /// land share among the biomes the classifier actually emits. A biome §8.3 merged away reads
    /// 0 % land, so measuring it would fail a world that behaved exactly as designed — see
    /// <see cref="MergedAwayBiomes"/>.
    /// </summary>
    public required double MinPresentBiomeSharePercent { get; init; }
    public required string MinPresentBiome { get; init; }

    /// <summary>
    /// The declared land biomes the §8.3 cleanup merged away — emitted by the classifier, then
    /// folded into a neighbour because they fell below the floor. Reported so the §8.3 behaviour
    /// stays visible (each reads 0 % in <see cref="BiomeShares"/>) rather than silent.
    /// </summary>
    public required IReadOnlyList<string> MergedAwayBiomes { get; init; }

    public required IReadOnlyDictionary<string, double> BiomeShares { get; init; }
    public required IReadOnlyDictionary<string, int> BiomeComponents { get; init; }

    // Palette (§11 rows 10–11)
    public required double MinPairwiseDeltaE { get; init; }
    public required string MinDeltaEPair { get; init; }
    public required double LightestWaterL { get; init; }
    public required double DarkestLandL { get; init; }
}

/// <summary>Measures the §11 credibility criteria from a terrain model.</summary>
public static class TerrainValidation
{
    public static TerrainReport Measure(TerrainModel model)
    {
        var grid = model.Grid;
        var n = grid.CellCount;
        var worldKm2 = (double)grid.CellTiles * grid.CellTiles * n / 1_000_000.0;

        int lake = 0, river = 0, marsh = 0;
        for (var i = 0; i < n; i++)
        {
            switch (model.Water[i])
            {
                case WaterClass.Lake: lake++; break;
                case WaterClass.River: river++; break;
                case WaterClass.Marsh: marsh++; break;
            }
        }

        var water = lake + river + marsh;

        var highest = 0;
        var lowest = int.MaxValue;
        for (var i = 0; i < n; i++)
        {
            highest = Math.Max(highest, model.ElevationDm[i]);
            lowest = Math.Min(lowest, model.ElevationDm[i]);
        }

        var (headwaters, minWidth, maxWidth) = MeasureRivers(model);
        var (lakes, oneOutlet, endorheic, manyOutlets) = MeasureLakes(model);
        var (shares, maxShare, minShare, maxBiome, minBiome, maxComponents, maxIslands, maxNonIsland, components, minPresentShare, minPresentBiome) = MeasureBiomes(model);

        var minDeltaE = TerrainPalette.MinPairwiseDeltaE(out var roleA, out var roleB);
        var (lightestWater, darkestLand) = TerrainPalette.Greyscale(out var lw, out var dl);

        return new TerrainReport
        {
            Cells = n,
            WorldKm2 = worldKm2,
            LandFraction = (double)(n - water) / n,
            WaterFraction = (double)water / n,
            HighestPointMetres = highest / 10,
            LowestPointMetres = lowest / 10,
            LakeCoverPercent = 100.0 * lake / n,
            MarshCoverPercent = 100.0 * marsh / n,
            Headwaters = headwaters,
            HeadwatersPer1024Km2 = worldKm2 <= 0 ? 0 : headwaters * (1024.0 / worldKm2),
            MinRiverWidthTiles = minWidth,
            MaxRiverWidthTiles = maxWidth,
            FlowGraphIsForest = FlowGraphIsForest(model),
            Lakes = lakes,
            LakesWithOneOutlet = oneOutlet,
            EndorheicLakes = endorheic,
            LakesWithManyOutlets = manyOutlets,
            MaxBiomeSharePercent = maxShare,
            MinBiomeSharePercent = minShare,
            MaxBiome = maxBiome,
            MinBiome = minBiome,
            MaxBiomeComponents = maxComponents,
            SpeckleBudget = (int)Math.Floor(worldKm2 / 40.0),
            MaxBiomeComponentsExcludingIslands = maxNonIsland,
            MaxBiomeIslandComponents = maxIslands,
            MinPresentBiomeSharePercent = minPresentShare,
            MinPresentBiome = minPresentBiome,
            MergedAwayBiomes = model.MergedAwayBiomeIds.Select(id => ((BiomeId)id).ToString()).ToArray(),
            BiomeShares = shares,
            BiomeComponents = components,
            MinPairwiseDeltaE = minDeltaE,
            MinDeltaEPair = $"{roleA.Name}/{roleB.Name}",
            LightestWaterL = lightestWater,
            DarkestLandL = darkestLand
        };
    }

    /// <summary>
    /// A river headwater is a river cell no other river cell drains into — where the
    /// network starts. Returns the count and the min/max river width in tiles.
    /// </summary>
    private static (int Headwaters, int MinWidth, int MaxWidth) MeasureRivers(TerrainModel model)
    {
        var grid = model.Grid;
        var n = grid.CellCount;
        var hasRiverUpstream = new bool[n];

        for (var c = 0; c < n; c++)
        {
            var down = model.Downstream[c];
            if (down >= 0 && model.Water[c] == WaterClass.River && model.Water[down] == WaterClass.River)
                hasRiverUpstream[down] = true;
        }

        var headwaters = 0;
        var minWidth = int.MaxValue;
        var maxWidth = 0;
        for (var i = 0; i < n; i++)
        {
            if (model.Water[i] != WaterClass.River)
                continue;
            if (!hasRiverUpstream[i])
                headwaters++;
            minWidth = Math.Min(minWidth, model.RiverWidthTiles[i]);
            maxWidth = Math.Max(maxWidth, model.RiverWidthTiles[i]);
        }

        return (headwaters, minWidth == int.MaxValue ? 0 : minWidth, maxWidth);
    }

    /// <summary>
    /// Counts lakes and how many spill points each has. A spill is a connected group
    /// of outflow cells: a lake that drains across one weir has one outlet, and a lake
    /// that drains at two separated places is the half-outlet artefact §5.3 warns
    /// about. Zero outflow groups means the basin is deliberately endorheic.
    /// </summary>
    private static (int Lakes, int OneOutlet, int Endorheic, int ManyOutlets) MeasureLakes(TerrainModel model)
    {
        var grid = model.Grid;
        var n = grid.CellCount;
        var outflows = new Dictionary<int, List<int>>();
        var maxId = -1;

        for (var c = 0; c < n; c++)
        {
            var id = model.LakeId[c];
            if (id < 0)
                continue;
            maxId = Math.Max(maxId, id);

            var down = model.Downstream[c];
            // A cell with no downstream is a terminal outlet (the deliberate endorheic
            // case), not a spill: an endorheic basin must report zero outflow groups.
            if (down >= 0 && model.LakeId[down] != id)
            {
                if (!outflows.TryGetValue(id, out var list))
                    outflows[id] = list = [];
                list.Add(c);
            }
        }

        int one = 0, zero = 0, many = 0;
        for (var id = 0; id <= maxId; id++)
        {
            var groups = outflows.TryGetValue(id, out var list) ? CountGroups(grid, list) : 0;
            switch (groups)
            {
                case 0: zero++; break;
                case 1: one++; break;
                default: many++; break;
            }
        }

        return (maxId + 1, one, zero, many);
    }

    /// <summary>Number of 8-connected groups among a set of outflow cells.</summary>
    private static int CountGroups(CoarseGrid grid, List<int> cells)
    {
        var set = new HashSet<int>(cells);
        var seen = new HashSet<int>();
        var groups = 0;
        var stack = new Stack<int>();

        foreach (var start in cells)
        {
            if (!seen.Add(start))
                continue;

            groups++;
            stack.Push(start);
            while (stack.Count > 0)
            {
                var c = stack.Pop();
                var cx = c % grid.Columns;
                var cy = c / grid.Columns;
                for (var oy = -1; oy <= 1; oy++)
                {
                    for (var ox = -1; ox <= 1; ox++)
                    {
                        var nx = cx + ox;
                        var ny = cy + oy;
                        if (nx < 0 || ny < 0 || nx >= grid.Columns || ny >= grid.Rows)
                            continue;
                        var nb = ny * grid.Columns + nx;
                        if (set.Contains(nb) && seen.Add(nb))
                            stack.Push(nb);
                    }
                }
            }
        }

        return groups;
    }

    /// <summary>
    /// True when the flow graph is a forest: every cell has at most one downstream and there is
    /// no cycle. A cycle is a real infinite loop, so this walks the (functional) graph with the
    /// standard three-colour marking — an in-progress cell reached again is a cycle — rather
    /// than relying on the priority-flood pop order, which the single-outlet re-route rewrites.
    /// </summary>
    public static bool FlowGraphIsForest(TerrainModel model)
    {
        var n = model.Grid.CellCount;
        var downstream = model.Downstream;
        var state = new byte[n]; // 0 = unvisited, 1 = on the current path, 2 = proven acyclic
        var path = new List<int>();

        for (var start = 0; start < n; start++)
        {
            if (state[start] != 0)
                continue;

            path.Clear();
            var c = start;
            while (c >= 0 && state[c] == 0)
            {
                state[c] = 1;
                path.Add(c);
                c = downstream[c];
            }

            if (c >= 0 && state[c] == 1)
                return false; // reached a cell already on this path → cycle

            foreach (var cell in path)
                state[cell] = 2;
        }

        return true;
    }

    private static (IReadOnlyDictionary<string, double> Shares, double Max, double Min, string MaxBiome, string MinBiome, int MaxComponents, int MaxIslands, int MaxNonIsland, IReadOnlyDictionary<string, int> Components, double MinPresent, string MinPresentBiome)
        MeasureBiomes(TerrainModel model)
    {
        var grid = model.Grid;
        var n = grid.CellCount;

        var landCells = 0;
        var counts = new int[256];
        for (var i = 0; i < n; i++)
        {
            if (model.Water[i] != WaterClass.Dry)
                continue;
            landCells++;
            counts[model.Biome[i]]++;
        }

        var shares = new Dictionary<string, double>();
        var components = new Dictionary<string, int>();
        double max = 0, min = double.MaxValue;
        double minPresent = double.MaxValue;
        string maxBiome = "-", minBiome = "-", minPresentBiome = "-";
        var maxComponents = 0;
        var maxIslands = 0;
        var maxNonIsland = 0;
        foreach (var biome in BiomeIds.All)
        {
            if (BiomeIds.IsWater(biome))
                continue;
            var share = landCells == 0 ? 0 : 100.0 * counts[(byte)biome] / landCells;
            shares[biome.ToString()] = share;
            if (share > max) { max = share; maxBiome = biome.ToString(); }
            if (share < min) { min = share; minBiome = biome.ToString(); }
            // The §11 floor is measured over PRESENT biomes only — a merged-away biome reads 0 %.
            if (share > 0 && share < minPresent) { minPresent = share; minPresentBiome = biome.ToString(); }

            var (count, islands) = CountComponents(model, (byte)biome);
            components[biome.ToString()] = count;
            maxComponents = Math.Max(maxComponents, count);
            maxIslands = Math.Max(maxIslands, islands);
            maxNonIsland = Math.Max(maxNonIsland, count - islands);
        }

        return (shares, max, min == double.MaxValue ? 0 : min, maxBiome, minBiome, maxComponents, maxIslands, maxNonIsland, components, minPresent == double.MaxValue ? 0 : minPresent, minPresentBiome);
    }

    /// <summary>
    /// 4-connected components of one biome over land cells — the §11 speckle check. Also counts
    /// how many of them are water-isolated islands: a component with no 4-connected land
    /// neighbour of a different biome. An island cannot be merged by reclassification (whatever
    /// biome it became, it would still be a water-isolated component), so it is reported apart
    /// from the speckle the S8 cleanup can actually act on.
    /// </summary>
    private static (int Components, int Islands) CountComponents(TerrainModel model, byte biome)
    {
        var grid = model.Grid;
        var n = grid.CellCount;
        var seen = new bool[n];
        var components = 0;
        var islands = 0;
        var stack = new Stack<int>();

        for (var start = 0; start < n; start++)
        {
            if (seen[start] || model.Biome[start] != biome || model.Water[start] != WaterClass.Dry)
                continue;

            components++;
            seen[start] = true;
            stack.Push(start);
            var hasLandNeighbour = false;

            while (stack.Count > 0)
            {
                var c = stack.Pop();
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
                    if (model.Biome[nb] == biome)
                    {
                        if (!seen[nb])
                        {
                            seen[nb] = true;
                            stack.Push(nb);
                        }
                    }
                    else
                    {
                        hasLandNeighbour = true;
                    }
                }
            }

            if (!hasLandNeighbour)
                islands++;
        }

        return (components, islands);
    }
}
