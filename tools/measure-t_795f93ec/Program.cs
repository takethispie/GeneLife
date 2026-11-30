using System.Diagnostics;
using System.Globalization;
using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Roads;
using Genelife.Map.Generation.Zoning;
using MeasureRoads;
using RoadClass = Genelife.Map.Generation.Roads.RoadClass;

// ─────────────────────────────────────────────────────────────────────────────
// Measurement harness for card t_795f93ec — road hierarchy (world-generation pass 8,
// docs/research/world-generation/03-roads-rectilinear/).
//
//   MEASURE_EXTENT=16000 MEASURE_SEED=20261130 dotnet run -c Release --project tools/measure-t_795f93ec
//
// It builds a ROAD world (passes 1–8), measures the study's five junction invariants on a window
// around the largest settlement, and reports the §1/§2/§7 criteria (coverage, width distribution,
// staircase thickness, the junction-case table, and the four measured failure modes) as measured
// numbers, not claims. MEASURE_IMAGES names a directory for the PNG.
// ─────────────────────────────────────────────────────────────────────────────

var extent = EnvInt("MEASURE_EXTENT", 16000);
var windowSize = EnvInt("MEASURE_WINDOW", 2048);
var seed = EnvInt("MEASURE_SEED", 20261130);
var invariant = CultureInfo.InvariantCulture;

Console.WriteLine(string.Create(invariant,
    $"harness t_795f93ec · road world {extent}x{extent} ({(long)extent * extent / 1_000_000.0:F0} M tiles) seed={seed}"));

var options = new MapOptions { Seed = seed, Width = extent, Height = extent };
var stopwatch = Stopwatch.StartNew();
var context = PassContext.ForRoadWorld(options);
stopwatch.Stop();

var roads = context.Roads!;
var world = roads.Bounds;
Console.WriteLine(string.Create(invariant,
    $"built in {stopwatch.Elapsed.TotalSeconds:F1}s · {roads.Bands.Count:N0} bands · {roads.Junctions.Count:N0} junction boxes · graph {roads.Graph.Nodes.Count:N0} nodes / {roads.Graph.Edges.Count:N0} edges"));

// ── world-level criteria (sampled, so the full extent stays cheap) ────────────
var window = WindowAroundLargestSettlement(context, roads, windowSize);
var mask = roads.Render(window);
var area = (long)window.Width * window.Height;

var byClass = new int[RoadWidths.Tiles.Length];
foreach (var band in roads.Bands)
    byClass[(int)band.Class]++;
Console.WriteLine(string.Create(invariant,
    $"bands by class: lane {byClass[0]}, local {byClass[1]}, collector {byClass[2]}, arterial {byClass[3]}, boulevard {byClass[4]} · settlements {context.Settlements!.Settlements.Length}"));
var first = context.Settlements!.Settlements.Length > 0 ? context.Settlements.Settlements[0] : null;
if (first is not null)
    Console.WriteLine(string.Create(invariant, $"largest settlement {first.Rank} at ({first.X},{first.Y}) r={first.Radius:F0} · window {window}"));

Console.WriteLine();
Console.WriteLine(string.Create(invariant, $"── the network, measured on the {window.Width}x{window.Height} window around the largest settlement ───"));
var components = RoadValidation.ComponentCount(mask);
var sizes = RoadValidation.ComponentSizes(mask);
var roadTiles = mask.RoadTileCount();
var dominantShare = sizes.Count == 0 ? 0 : 100.0 * sizes[0] / Math.Max(1, roadTiles);
Console.WriteLine(string.Create(invariant, $"coverage            {100.0 * roadTiles / area:F1} % of the window is road (study urban fabric 20–30 %; Scheme B local layer ≈ 12 %, union ≈ 17 %)"));
Console.WriteLine(string.Create(invariant, $"W1 components       {components} (4-connected) · dominant {dominantShare:F1} % of road tiles · sizes {(sizes.Count > 0 ? string.Join(',', sizes.Take(8)) : "none")}"));
Console.WriteLine(string.Create(invariant, $"W2 tiles w/o 2×2    {RoadValidation.TilesWithout2x2(mask)} (target 0)"));
Console.WriteLine(string.Create(invariant, $"W4 throat cuts      {RoadValidation.ThroatCuts(mask)} (target 0 — the only metric that catches a 1-tile stem offset)"));
var voids = RoadValidation.EnclosedVoids(mask);
var longest = voids.OrderByDescending(v => v.Area).FirstOrDefault();
Console.WriteLine(string.Create(invariant, $"W3 enclosed voids   {voids.Count} · largest {longest.Area} tiles · median voids are legitimate, a stray hole is not"));
Console.WriteLine(string.Create(invariant, $"W5 junctions        {roads.Junctions.Count} boxes · widths consistent with the class table: {RoadValidation.JunctionWidthsConsistent(roads.Junctions)}"));

PrintWidthDistribution(mask);

// grid confinement (§6.2 measurement 2): road tiles should sit inside settled classes.
PrintGridConfinement(roads, context, window);

// block-area histogram (§6.2 measurement 3): must be broad, not a spike at pitch².
PrintBlockHistogram(voids);

// ── §2.1 the junction-case table ─────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── §2.1 junction cases (band union, measured) ──────────────────────────────");
PrintJunctionTable();

// ── §2.4 the four measured failure modes ─────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── §2.4 failure catalogue (each must be reproduced, then fixed) ────────────");
PrintFailureCatalogue();

// ── §7 staircase thickness ───────────────────────────────────────────────────
Console.WriteLine();
Console.WriteLine("── §7 staircase (the only oblique line) ───────────────────────────────────");
PrintStaircase();

var images = ImagesDir();
if (images is not null)
{
    var path = Path.Combine(images, $"roads-{extent}-seed{seed}.png");
    RenderPng(roads, window, path);
    Console.WriteLine($"image: {path}");
}

return;

// ═════════════════════════════════════════════════════════════════════════════
static void PrintWidthDistribution(RoadMask mask)
{
    var counts = mask.RoadTileCountByClass();
    var total = 0;
    foreach (var c in counts)
        total += c;

    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"width distribution  ({total:N0} road tiles)"));
    var present = new List<int>();
    for (var i = 0; i < counts.Length; i++)
    {
        var cls = (RoadClass)i;
        var share = total == 0 ? 0 : 100.0 * counts[i] / total;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  {cls,-10} w={RoadWidths.Of(cls),2}  {counts[i],9:N0} tiles  {share,5:F2} %"));
        if (counts[i] > 0 && cls != RoadClass.Lane)
            present.Add(counts[i]);
    }

    var monotone = true;
    for (var i = 1; i < present.Count; i++)
    {
        if (present[i] > present[i - 1])
            monotone = false;
    }

    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"monotone by class, widest→narrowest non-increasing (locals majority, boulevards rare): {monotone}"));
}

static void PrintGridConfinement(RoadNetworkModel roads, PassContext context, MapBounds window)
{
    var landUse = context.LandUse!;
    var inside = 0;
    var total = 0;
    var stride = Math.Max(1, window.Width / 512);

    for (var y = window.MinY; y <= window.MaxY; y += stride)
    {
        for (var x = window.MinX; x <= window.MaxX; x += stride)
        {
            if (!roads.IsRoadAt(x, y))
                continue;
            total++;
            if (Zones.IsUrban(landUse.ClassifyAt(x, y)))
                inside++;
        }
    }

    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"grid confinement    {100.0 * inside / Math.Max(1, total):F1} % of sampled road tiles inside a settled class (target: essentially all)"));
}

static void PrintBlockHistogram(List<VoidRegion> voids)
{
    var big = voids.Where(v => v.Area > 4).Select(v => v.Area).OrderBy(a => a).ToArray();
    if (big.Length == 0)
    {
        Console.WriteLine("block histogram     none (no enclosed blocks in the window)");
        return;
    }

    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"block histogram     {big.Length} blocks · min {big[0]} · median {big[big.Length / 2]} · max {big[^1]} tiles (broad, not a spike at pitch²)"));
}

static void PrintJunctionTable()
{
    var inv = CultureInfo.InvariantCulture;

    void Row(string name, RoadMask mask)
    {
        Console.WriteLine(string.Create(inv,
            $"  {name,-28} components {RoadValidation.ComponentCount(mask)} · voids {RoadValidation.EnclosedVoids(mask).Count} · throats {RoadValidation.ThroatCuts(mask)}"));
    }

    // A 2-wide lane through an 8-wide avenue.
    var a = NewMask(20, 20);
    RoadMaskPainter.FillBand(a, RoadBand.Between(4, 10, 16, 10, RoadClass.Lane));           // horizontal 2-wide
    RoadMaskPainter.FillBand(a, RoadBand.Between(10, 4, 10, 16, RoadClass.Collector));      // vertical 8-wide? collector is 12
    Row("2-wide lane × 12-wide", a);

    var b = NewMask(24, 24);
    RoadMaskPainter.FillBand(b, RoadBand.Between(4, 12, 20, 12, RoadClass.Arterial));       // horizontal 20-wide
    RoadMaskPainter.FillBand(b, RoadBand.Between(12, 4, 12, 20, RoadClass.Arterial));
    Row("20-wide × 20-wide cross", b);

    var c = NewMask(16, 16);
    RoadMaskPainter.FillBand(c, RoadBand.Between(3, 8, 13, 8, RoadClass.Local));            // horizontal 6-wide
    RoadMaskPainter.FillBand(c, RoadBand.Between(8, 3, 8, 13, RoadClass.Local));
    Row("6-wide × 6-wide cross", c);
}

static void PrintFailureCatalogue()
{
    var inv = CultureInfo.InvariantCulture;

    // (a) Thickening a centre line on a diagonal: 2x2 blocks at diagonal steps are corner-touching.
    var a = NewMask(24, 24);
    for (var i = 0; i < 6; i++)
        RoadMaskPainter.FillRect(a, 3 + i * 2, 3 + i * 2, 4 + i * 2, 4 + i * 2, RoadClass.Lane);
    Console.WriteLine(string.Create(inv,
        $"  (a) thickened diagonal       components {RoadValidation.ComponentCount(a)} (study: 3 — corner-touching, not 4-connected)"));

    // (b) Partial overlap: a T-junction whose stem is offset by one tile, so only one of its two
    //     columns falls under the crossbar. W1/W2 pass; only W4 (the cut-plane scan) catches it.
    var b = NewMask(28, 28);
    RoadMaskPainter.FillBand(b, RoadBand.Between(3, 8, 16, 8, RoadClass.Local));            // crossbar, rows 5..10
    RoadMaskPainter.FillBand(b, RoadBand.Between(17, 11, 17, 20, RoadClass.Lane));          // stem 2-wide, one column short
    Console.WriteLine(string.Create(inv,
        $"  (b) offset T                 components {RoadValidation.ComponentCount(b)} · without-2×2 {RoadValidation.TilesWithout2x2(b)} · throats {RoadValidation.ThroatCuts(b)} (W1/W2 pass; W4 earns its keep)"));

    // (c) Median painted across a crossing: a 32-wide boulevard (12 + 8 median + 12) severed by
    //     painting the median over the junction box — the order the study calls out (§5).
    var c = NewMask(40, 40);
    var boulevard = RoadBand.Between(2, 20, 37, 20, RoadClass.Boulevard, 8);                // rows 4..35, median rows 16..23
    RoadMaskPainter.FillBand(c, boulevard);
    RoadMaskPainter.FillBand(c, RoadBand.Between(20, 2, 20, 37, RoadClass.Local));          // crossing road, then...
    RoadMaskPainter.ClearRect(c, boulevard.MinX, 16, boulevard.MaxX, 23);                   // ...the median painted over it, no exception
    Console.WriteLine(string.Create(inv,
        $"  (c) median no exception      components {RoadValidation.ComponentCount(c)} (study: 2 — the crossing road is severed)"));
    var c2 = NewMask(40, 40);
    RoadMaskPainter.FillBand(c2, boulevard);
    RoadMaskPainter.FillBand(c2, RoadBand.Between(20, 2, 20, 37, RoadClass.Local));
    RoadMaskPainter.ClearRect(c2, boulevard.MinX, 16, boulevard.MaxX, 23);
    RoadMaskPainter.FillRect(c2, 17, 16, 22, 23, RoadClass.Local);                          // junction-box exception reopens the median
    Console.WriteLine(string.Create(inv,
        $"  (c) median + exception       components {RoadValidation.ComponentCount(c2)} (study: 1)"));

    // (d) Two parallel corridors one tile apart.
    var d = NewMask(20, 20);
    RoadMaskPainter.FillBand(d, RoadBand.Between(2, 6, 17, 6, RoadClass.Lane));
    RoadMaskPainter.FillBand(d, RoadBand.Between(2, 9, 17, 9, RoadClass.Lane));             // 1 free row (7..8) between band rows 5..6 and 8..9
    Console.WriteLine(string.Create(inv,
        $"  (d) 1-tile parallel slot     components {RoadValidation.ComponentCount(d)} (study: 2 — a 2 m slot nothing fits)"));
}

static void PrintStaircase()
{
    var bands = Staircase.Plan(4, 4, 44, 44, RoadClass.Lane, 2);
    var mask = NewMask(64, 64);
    RoadMaskPainter.FillBands(mask, bands);

    // Perpendicular thickness: walk the 45° centreline and, at each sample, count the road tiles
    // crossed along the normal (1, -1) — the quantity the study gives as w·(|cos θ| + |sin θ|).
    var thicknesses = new List<int>();
    for (var t = 12; t <= 36; t += 2)
    {
        var count = 0;
        for (var d = -6; d <= 6; d++)
        {
            var x = t + d;
            var y = t - d;
            if (x >= 0 && x < 64 && y >= 0 && y < 64 && mask.IsRoad(x, y))
                count++;
            else if (count > 0)
                break;
        }

        if (count > 0)
            thicknesses.Add(count);
    }

    thicknesses.Sort();
    var median = thicknesses.Count == 0 ? 0 : thicknesses[thicknesses.Count / 2];
    var max = thicknesses.Count == 0 ? 0 : thicknesses[^1];

    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"45° 2-wide staircase: runs {bands.Count}, perpendicular thickness median {median} / max {max} tiles (study: ≈ 2.83 = 2·√2), throats {RoadValidation.ThroatCuts(mask)}, components {RoadValidation.ComponentCount(mask)}"));
}

static RoadMask NewMask(int w, int h) => new(new MapBounds(0, 0, w - 1, h - 1));

static MapBounds WindowAroundLargestSettlement(PassContext context, RoadNetworkModel roads, int size)
{
    var world = roads.Bounds;
    var settlements = context.Settlements!.Settlements;
    var cx = (world.MinX + world.MaxX) / 2;
    var cy = (world.MinY + world.MaxY) / 2;
    foreach (var s in settlements)
    {
        if (s.Radius <= 0)
            continue;
        cx = s.X;
        cy = s.Y;
        break;
    }

    var half = Math.Min(size, Math.Min(world.Width, world.Height)) / 2;
    var minX = Math.Clamp(cx - half, world.MinX, Math.Max(world.MinX, world.MaxX - size + 1));
    var minY = Math.Clamp(cy - half, world.MinY, Math.Max(world.MinY, world.MaxY - size + 1));
    var w = Math.Min(size, world.Width);
    var h = Math.Min(size, world.Height);
    return new MapBounds(minX, minY, Math.Min(minX + w - 1, world.MaxX), Math.Min(minY + h - 1, world.MaxY));
}

static void RenderPng(RoadNetworkModel roads, MapBounds window, string path)
{
    var maxDim = 1200;
    var scale = Math.Max(1, Math.Max(window.Width, window.Height) / maxDim);
    var width = window.Width / scale;
    var height = window.Height / scale;
    var rgb = new byte[width * height * 3];

    for (var py = 0; py < height; py++)
    {
        for (var px = 0; px < width; px++)
        {
            var x = window.MinX + px * scale;
            var y = window.MaxY - py * scale;
            var (r, g, b) = Colour(roads.ClassAt(x, y));
            var o = (py * width + px) * 3;
            rgb[o] = r;
            rgb[o + 1] = g;
            rgb[o + 2] = b;
        }
    }

    Png.Write(path, width, height, rgb);
}

static (byte R, byte G, byte B) Colour(RoadClass? cls) => cls switch
{
    null => (58, 74, 52),
    RoadClass.Lane => (150, 146, 138),
    RoadClass.Local => (176, 172, 164),
    RoadClass.Collector => (196, 192, 184),
    RoadClass.Arterial => (214, 210, 202),
    RoadClass.Boulevard => (232, 228, 220),
    _ => (0, 0, 0)
};

string? ImagesDir()
{
    var env = Environment.GetEnvironmentVariable("MEASURE_IMAGES");
    return !string.IsNullOrWhiteSpace(env) && Directory.Exists(env) ? env : args.FirstOrDefault(Directory.Exists);
}

static int EnvInt(string name, int fallback) =>
    int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
        ? value
        : fallback;
