using System.Diagnostics;
using System.Globalization;
using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Terrain;

// ─────────────────────────────────────────────────────────────────────────────
// Measurement harness for card t_78ce706d — terrain, hydrology and climate
// (world-generation passes 1–5).
//
// It builds the coarse terrain model at a chosen extent and prints the §11
// credibility report, so every criterion can be read as a measured number rather
// than a claim. It also measures the CURRENT generator at a modest extent for the
// "before" side of the before/after: the legacy world has no elevation, no
// hydrology and no biomes, so most of its numbers are structurally zero.
//
//   MEASURE_EXTENT=16000 dotnet run -c Release --project tools/measure-t_78ce706d
//
// Env: MEASURE_EXTENT (16000), MEASURE_SEED (20261130), MEASURE_LEGACY (2048).
// ─────────────────────────────────────────────────────────────────────────────

var extent = EnvInt("MEASURE_EXTENT", 16000);
var seed = EnvInt("MEASURE_SEED", 20261130);
var legacyExtent = EnvInt("MEASURE_LEGACY", 2048);
var invariant = CultureInfo.InvariantCulture;

Console.WriteLine(string.Create(invariant,
    $"harness t_78ce706d · terrain model {extent}x{extent} seed={seed} " +
    $"({(long)extent * extent / 1_000_000.0:F1} M tiles, {(extent / 16) * (extent / 16) / 1000.0:F0} K coarse cells)"));

var options = new MapOptions { Seed = seed, Width = extent, Height = extent };
var terrainOptions = TerrainOptions.Default with
{
    LakeDepthDm = EnvInt("MEASURE_LAKEDEPTH", TerrainOptions.Default.LakeDepthDm),
    MinRiverAreaCells = EnvInt("MEASURE_MINRIVER", TerrainOptions.Default.MinRiverAreaCells),
    ReliefMaxMetres = EnvInt("MEASURE_RELIEFMAX", TerrainOptions.Default.ReliefMaxMetres),
    EndorheicBasins = EnvInt("MEASURE_ENDORHEIC", TerrainOptions.Default.EndorheicBasins),
    MinBiomeComponentPerMille = EnvInt("MEASURE_MINBIOMECOMP", TerrainOptions.Default.MinBiomeComponentPerMille),
    MinBiomeSharePerMille = EnvInt("MEASURE_MINBIOMESHARE", TerrainOptions.Default.MinBiomeSharePerMille),
    BiomeMajorityPasses = EnvInt("MEASURE_MAJORITYPASSES", TerrainOptions.Default.BiomeMajorityPasses),
    ClimateSmoothPasses = EnvInt("MEASURE_CLIMATESMOOTH", TerrainOptions.Default.ClimateSmoothPasses),
    CliffSlopePercent = EnvInt("MEASURE_CLIFFSLOPE", TerrainOptions.Default.CliffSlopePercent),
    AlpineElevationDm = EnvInt("MEASURE_ALPINEELEV", TerrainOptions.Default.AlpineElevationDm)
};
var stopwatch = Stopwatch.StartNew();
var model = TerrainModelBuilder.Build(options, terrainOptions);
stopwatch.Stop();
var report = TerrainValidation.Measure(model);

Console.WriteLine(string.Create(invariant, $"built in {stopwatch.Elapsed.TotalSeconds:F1}s · anchors {model.Anchors}"));
PrintDepthHistogram(model);
Console.WriteLine();
Console.WriteLine("── AFTER: coarse terrain model (passes 1–5) ─────────────────────────────");
Print(report);

// "Before": the current generator, measured on a smaller world it can actually render.
var legacy = new MapGenerator().Generate(
    new MapOptions { Seed = seed, Width = legacyExtent, Height = legacyExtent },
    new MapGenerationOptions { WaterFraction = 0.02f });
var bounds = legacy.Options.Bounds;
long tiles = 0, water = 0, road = 0;
for (var y = bounds.MinY; y <= bounds.MaxY; y++)
{
    for (var x = bounds.MinX; x <= bounds.MaxX; x++)
    {
        var flags = legacy.FlagsAt(new TileCoord(x, y));
        tiles++;
        if ((flags & TileFlags.Water) != 0) water++;
        else if ((flags & TileFlags.Road) != 0) road++;
    }
}

Console.WriteLine();
Console.WriteLine(string.Create(invariant,
    $"── BEFORE: current generator on {legacyExtent}x{legacyExtent} (seed {seed}) ────────────"));
Console.WriteLine(string.Create(invariant,
    $"land fraction       {1.0 - (double)water / tiles:F4}   (water speckle {(double)water / tiles:F4}, road lattice {(double)road / tiles:F4})"));
Console.WriteLine("highest point       0 m            (no elevation field exists)");
Console.WriteLine("lake cover          0.0 % of land  (no hydrology — water is a hashed speckle)");
Console.WriteLine("headwaters          0              (no flow network)");
Console.WriteLine("river width         n/a            (no rivers)");
Console.WriteLine("flow graph          n/a            (no flow graph)");
Console.WriteLine("lakes               0              (no lakes)");
Console.WriteLine("biomes              1 (land)       (no climate, no biome classification)");

return;

static void PrintDepthHistogram(TerrainModel model)
{
    int[] buckets = new int[8];
    long filled = 0;
    for (var i = 0; i < model.Grid.CellCount; i++)
    {
        var depth = model.FilledDm[i] - model.ElevationDm[i];
        if (depth <= 0) continue;
        filled++;
        var b = Math.Min(7, depth / 50); // 0-5m,5-10,10-15,15-20,20-25,25-30,30-35,35+
        buckets[b]++;
    }

    Console.WriteLine($"depth histogram (cells raised by priority-flood: {filled:N0} = {100.0 * filled / model.Grid.CellCount:F1} %)");
    for (var b = 0; b < buckets.Length; b++)
        Console.WriteLine($"  {b * 5}-{b * 5 + 5} m : {buckets[b]:N0}");

    // A crude ASCII map: '~' lake, '|' river, ':' marsh, '#' cliff/alpine, '.' land.
    var cols = 78;
    var rows = 32;
    var grid = model.Grid;
    var map = new char[rows][];
    for (var r = 0; r < rows; r++)
    {
        map[r] = new char[cols];
        for (var c = 0; c < cols; c++)
        {
            var cx = Math.Min(grid.Columns - 1, c * grid.Columns / cols);
            var cy = Math.Min(grid.Rows - 1, (rows - 1 - r) * grid.Rows / rows);
            var i = cy * grid.Columns + cx;
            map[r][c] = model.Water[i] switch
            {
                WaterClass.Lake => '~',
                WaterClass.River => '|',
                WaterClass.Marsh => ':',
                _ => (BiomeId)model.Biome[i] switch
                {
                    BiomeId.Cliff or BiomeId.Alpine => '#',
                    BiomeId.Tundra => 'T',
                    BiomeId.BorealForest => 'B',
                    BiomeId.TemperateForest => 'F',
                    BiomeId.Grassland => 'G',
                    BiomeId.DryGrass => 'd',
                    BiomeId.Steppe => 's',
                    BiomeId.Shrubland => 'S',
                    BiomeId.Desert => 'D',
                    BiomeId.Savanna => 'V',
                    _ => '?'
                }
            };
        }
    }

    Console.WriteLine("map (W=high anchor; ~ lake | river : marsh # cliff/T tundra B boreal F forest G grass d drygrass s steppe S shrub D desert V savanna r riparian):");
    foreach (var row in map)
        Console.WriteLine("  " + new string(row));

    // Elevation deciles (0 = lowest tenth of the world's height, 9 = highest).
    var maxElev = 1;
    for (var i = 0; i < grid.CellCount; i++)
        maxElev = Math.Max(maxElev, model.ElevationDm[i]);
    Console.WriteLine($"elevation (0-9 = decile of {maxElev / 10} m max):");    for (var r = 0; r < rows; r++)
    {
        var line = new char[cols];
        for (var c = 0; c < cols; c++)
        {
            var cx = Math.Min(grid.Columns - 1, c * grid.Columns / cols);
            var cy = Math.Min(grid.Rows - 1, (rows - 1 - r) * grid.Rows / rows);
            line[c] = (char)('0' + Math.Min(9, model.ElevationDm[cy * grid.Columns + cx] * 10 / maxElev));
        }

        Console.WriteLine("  " + new string(line));
    }

    Console.WriteLine("fill depth (space=0, digits=1-9 = 5 m steps; the big basin should be visible):");
    for (var r = 0; r < rows; r++)
    {
        var line = new char[cols];
        for (var c = 0; c < cols; c++)
        {
            var cx = Math.Min(grid.Columns - 1, c * grid.Columns / cols);
            var cy = Math.Min(grid.Rows - 1, (rows - 1 - r) * grid.Rows / rows);
            var i = cy * grid.Columns + cx;
            var depth = (model.FilledDm[i] - model.ElevationDm[i]) / 10; // metres
            line[c] = depth <= 0 ? ' ' : (char)('0' + Math.Min(9, (depth + 4) / 5));
        }

        Console.WriteLine("  " + new string(line));
    }
}

static void Print(TerrainReport r)
{
    var c = CultureInfo.InvariantCulture;
    Line($"cells               {r.Cells:N0}  ({r.WorldKm2:F0} km²)");
    Line($"land fraction       {r.LandFraction:F4}  (target 0.45 WITHDRAWN — land is 100 % by construction)");
    Line($"highest point       {r.HighestPointMetres} m  (target 1200–2200)");
    Line($"lowest point        {r.LowestPointMetres} m  (floor, no sea)");
    Line($"lake cover          {r.LakeCoverPercent:F2} % of land  (target 1–4 %)");
    Line($"marsh cover         {r.MarshCoverPercent:F2} % of land");
    Line($"headwaters          {r.Headwaters}  ({r.HeadwatersPer1024Km2:F0} per 1024 km²; target 300–900 ±25 %)");
    Line($"river width         {r.MinRiverWidthTiles}–{r.MaxRiverWidthTiles} tiles  (hard 3–200)");
    Line($"flow graph forest   {r.FlowGraphIsForest}  (hard true)");
    Line($"lakes               {r.Lakes} total · {r.LakesWithOneOutlet} one-outlet · {r.EndorheicLakes} endorheic · {r.LakesWithManyOutlets} many-outlet");
    Line($"biome share         max {r.MaxBiomeSharePercent:F1} % ({r.MaxBiome}, target ≤ 35 %) · min present {r.MinPresentBiomeSharePercent:F2} % ({r.MinPresentBiome}, target ≥ 0.5 %; all-declared min {r.MinBiomeSharePercent:F2} % [{r.MinBiome}])");
    Line($"  merged away       {(r.MergedAwayBiomes.Count == 0 ? "(none)" : string.Join(", ", r.MergedAwayBiomes))} (§8.3 folded a below-floor biome into a neighbour; still visible as 0 % below)");
    Line($"biome components    max {r.MaxBiomeComponents} (speckle budget ≤ {r.SpeckleBudget} per 40 km²)");
    Line($"  of which islands  max {r.MaxBiomeIslandComponents} (water-isolated land — a river/lake cut a piece off; reclassification cannot merge it)");
    Line($"  speckle proper    max {r.MaxBiomeComponentsExcludingIslands} (the part the S8 cleanup can act on)");
    Line($"palette ΔE₇₆         min {r.MinPairwiseDeltaE:F1} ({r.MinDeltaEPair}, hard ≥ 10)");
    Line($"greyscale           lightest water L* {r.LightestWaterL:F1} (< 45) · darkest land L* {r.DarkestLandL:F1} (> 45)");
    Line("biome shares:");
    foreach (var (name, share) in r.BiomeShares.OrderByDescending(kv => kv.Value))
        Line($"  {name,-16} {share,6:F2} %   {r.BiomeComponents[name],5} components");

    void Line(string s) => Console.WriteLine(s);
}

static int EnvInt(string name, int fallback) =>
    int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
        ? value
        : fallback;
