using System.Diagnostics;
using System.Globalization;
using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Settlement;
using Genelife.Map.Generation.Zoning;
using MeasureZoning;

// ─────────────────────────────────────────────────────────────────────────────
// Measurement harness for card t_70007ebe — settlement siting and the argmax density fix
// (world-generation passes 6–7, docs/research/world-generation/02-settlements-and-zoning/).
//
// It builds a ZONED terrain world (passes 1–7, roads deliberately absent) at a chosen extent and
// prints the §14 "ring test" as measured numbers, not claims, plus an ASCII map and a PNG:
//
//   MEASURE_EXTENT=16000 dotnet run -c Release --project tools/measure-t_70007ebe
//
// Env: MEASURE_EXTENT (16000), MEASURE_SEED (20261130), MEASURE_IMAGES (dir for PNGs),
//      MEASURE_RINGBASE (1600 — extent of the synthetic concentric "before" baseline).
// ─────────────────────────────────────────────────────────────────────────────

var extent = EnvInt("MEASURE_EXTENT", 16000);
var seed = EnvInt("MEASURE_SEED", 20261130);
var ringBaseExtent = EnvInt("MEASURE_RINGBASE", 1600);
var imagesArg = args.FirstOrDefault(Directory.Exists);
var invariant = CultureInfo.InvariantCulture;

Console.WriteLine(string.Create(invariant,
    $"harness t_70007ebe · zoned world {extent}x{extent} seed={seed} " +
    $"({(long)extent * extent / 1_000_000.0:F0} M tiles, {extent / ZoneOptions.Default.BlockTiles}^2 blocks of {ZoneOptions.Default.BlockTiles} tiles)"));

var options = new MapOptions { Seed = seed, Width = extent, Height = extent };
var zoneOptions = ZoneOptions.Default with
{
    NatureBaselinePerMille = EnvInt("MEASURE_NATURE", ZoneOptions.Default.NatureBaselinePerMille),
    UrbanMaskJitterPerMille = EnvInt("MEASURE_JITTER", ZoneOptions.Default.UrbanMaskJitterPerMille)
};
var stopwatch = Stopwatch.StartNew();
var context = PassContext.ForZonedWorld(options, zoneOptions: zoneOptions);
stopwatch.Stop();

var siting = context.Settlements!;
var landUse = context.LandUse!;
var report = ZoneValidation.Measure(landUse);

Console.WriteLine(string.Create(invariant,
    $"built in {stopwatch.Elapsed.TotalSeconds:F1}s · {siting.Settlements.Length} settlements · anchors {siting.Terrain.Anchors}"));

PrintSettlements(siting);
Console.WriteLine();
Console.WriteLine("── §14 the ring test, measured on the shipped block map ──────────────────");
PrintReport(report);
Console.WriteLine();
Console.WriteLine("── the concentric \"before\" (§2's ring generator), same §14.1 metric ────");
PrintRingBaseline(ringBaseExtent, seed);
Console.WriteLine();
PrintAsciiMap(landUse);

var images = ImagesDir();
if (images is not null)
{
    var path = Path.Combine(images, $"zoning-{extent}-seed{seed}.png");
    RenderPng(landUse, path);
    Console.WriteLine($"image: {path}");
}

return;

static void PrintSettlements(SettlementSitingModel siting)
{
    Console.WriteLine();
    Console.WriteLine("── settlement siting (§3.2 ladder) ──────────────────────────────────────");
    Console.WriteLine("rank        count   radius range   min spacing");
    foreach (var rank in Ranks.All)
    {
        var of = siting.Settlements.Where(s => s.Rank == rank).ToArray();
        if (of.Length == 0)
            continue;

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{Ranks.Name(rank),-11} {of.Length,5}   {of.Min(s => s.Radius),5:F0}–{of.Max(s => s.Radius),-5:F0}   {Ranks.MinSpacing(rank),6}"));
    }

    var biggest = siting.Settlements.OrderByDescending(s => s.Radius).FirstOrDefault();
    if (biggest is not null)
    {
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"largest: {Ranks.Name(biggest.Rank)} at ({biggest.X},{biggest.Y}) r={biggest.Radius:F0} aspect={biggest.Aspect:F2} " +
            $"angle={biggest.Angle:F2} nuclei={biggest.Nuclei.Length} archetype={biggest.Archetype}"));
    }
}

static void PrintReport(ZoneReport r)
{
    var c = CultureInfo.InvariantCulture;
    Line($"blocks              {r.Blocks:N0} · nature {r.NatureFraction * 100:F1} % of the map (unclaimed country)");
    Line($"14.1 radial entropy mean {r.MeanRadialEntropy:F3} (target > 0.45) · worst low-entropy radii {r.WorstLowEntropyRadii}/24 (target ≤ 8) · failing settlements {r.FailingSettlements}/{r.SettlementsMeasured}");
    Line($"14.2 anisotropy     {r.AnisotropicAreaFraction * 100:F1} % of RES-*/IND-*/PORT area in districts with axis ratio > 1.6 (target ≥ 40 %) · {r.TrackedDistricts} districts");
    Line($"14.3 occupancy      {r.ClassesWithTwoOrMoreDistricts} urban classes in ≥ 2 disjoint districts in the city (Harris–Ullman) · {r.CityDistricts} city districts");
    Line($"14.4 edge fractal   {r.BoundaryFractalDimension:F3} (target 1.2–1.5; ≈1.0 = watercolour blob, > 1.6 = confetti) · boxes {string.Join('/', r.BoundaryBoxCounts)}");
    Line($"14.5 coincident     max pairwise boundary Jaccard {r.MaxCoincidentBoundaryJaccard:F3} ({r.MaxCoincidentPair}) · pairs over 0.6: {r.PairsOverThreshold} (target 0)");
    Line("zone shares:");
    foreach (var (name, share) in r.ZoneShares.OrderByDescending(kv => kv.Value))
        Line($"  {name,-16} {share * 100,6:F2} %");

    void Line(string s) => Console.WriteLine(s);
}

// The study's own "ring generator" (§2): nested thresholds on ONE distance scalar. Measured with the
// same radial-entropy metric, it is the "before" that proves the complaint is real and that the argmax
// world is not accidentally still a ring system.
static void PrintRingBaseline(int extent, int seed)
{
    var options = new MapOptions { Seed = seed, Width = extent, Height = extent };
    var terrain = Genelife.Map.Generation.Terrain.TerrainModelBuilder.Build(options.Bounds, unchecked((ulong)(uint)seed), null);
    var siting = SettlementSitingBuilder.Build(terrain, unchecked((ulong)(uint)seed));
    var (mean, worstLow) = ZoneValidation.RingBaseline(siting);

    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"ring baseline mean radial entropy {mean:F3} (study target > 0.45) · worst low-entropy radii {worstLow}/24 (target ≤ 8)"));
    Console.WriteLine("  (a nested-threshold classifier scores near 0: every radius is one class — the bullseye)");
}

static void PrintAsciiMap(LandUseModel model)
{
    var world = model.Siting.Terrain.Grid.World;
    var cols = 96;
    var rows = 42;
    Console.WriteLine("── zone map (legend: . nature s scrub p pasture a arable o orchard F forest");
    Console.WriteLine("                 h hamlet l res-low m res-mid H res-high C core V civic");
    Console.WriteLine("                 P park i ind-light I ind-heavy T port Q quarry)");
    for (var r = 0; r < rows; r++)
    {
        var line = new char[cols];
        for (var c = 0; c < cols; c++)
        {
            var x = world.MinX + (int)((long)c * world.Width / cols);
            var y = world.MaxY - (int)((long)r * world.Height / rows);
            line[c] = Zones.Glyph(model.ClassifyAt(x, y));
        }

        Console.WriteLine("  " + new string(line));
    }
}

static void RenderPng(LandUseModel model, string path)
{
    var world = model.Siting.Terrain.Grid.World;
    var maxDim = 1200;
    var scale = Math.Max(1, Math.Max(world.Width, world.Height) / maxDim);
    var width = world.Width / scale;
    var height = world.Height / scale;
    var rgb = new byte[width * height * 3];

    for (var py = 0; py < height; py++)
    {
        for (var px = 0; px < width; px++)
        {
            var x = world.MinX + px * scale;
            var y = world.MaxY - py * scale;
            var (r, g, b) = Colour(model.ClassifyAt(x, y));
            var o = (py * width + px) * 3;
            rgb[o] = r;
            rgb[o + 1] = g;
            rgb[o + 2] = b;
        }
    }

    Png.Write(path, width, height, rgb);
}

static (byte R, byte G, byte B) Colour(Zone zone) => zone switch
{
    Zone.Nature => (58, 74, 52),
    Zone.Scrub => (124, 126, 92),
    Zone.Pasture => (138, 168, 96),
    Zone.Arable => (206, 198, 108),
    Zone.Orchard => (150, 170, 88),
    Zone.Forest => (54, 96, 66),
    Zone.Hamlet => (196, 176, 150),
    Zone.ResidentialLow => (222, 202, 168),
    Zone.ResidentialMid => (214, 178, 140),
    Zone.ResidentialHigh => (200, 150, 112),
    Zone.Core => (176, 92, 74),
    Zone.Civic => (206, 132, 196),
    Zone.Park => (110, 190, 118),
    Zone.IndustryLight => (172, 168, 150),
    Zone.IndustryHeavy => (118, 116, 112),
    Zone.Port => (120, 150, 180),
    Zone.Quarry => (168, 152, 132),
    _ => (0, 0, 0)
};

string? ImagesDir()
{
    var env = Environment.GetEnvironmentVariable("MEASURE_IMAGES");
    if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env))
        return env;

    return imagesArg;
}

static int EnvInt(string name, int fallback) =>
    int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
        ? value
        : fallback;
