using System.Diagnostics;
using System.Globalization;
using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Palette;
using Genelife.Map.Generation.Zoning;
using MeasurePalette;

// ─────────────────────────────────────────────────────────────────────────────
// Measurement harness for card t_f3efec37 — palette / land-use colouring, no colour cap
// (world-generation card 6/6, docs/research/world-generation/06-colored-tile-style/ and
//  12-visual-target.md + visual-target.html).
//
// It builds a ZONED world (passes 1–7, roads deliberately absent), applies the palette to it, and
// prints the palette's structure and the world's coverage as measured numbers, plus an ASCII family
// map and PNGs the reviewer can compare against visual-target.html:
//
//   MEASURE_EXTENT=16000 dotnet run -c Release --project tools/measure-t_f3efec37
//
// Env: MEASURE_EXTENT (16000), MEASURE_SEED (20261130), MEASURE_IMAGES (dir for PNGs).
// ─────────────────────────────────────────────────────────────────────────────

var extent = EnvInt("MEASURE_EXTENT", 16000);
var seed = EnvInt("MEASURE_SEED", 20261130);
var imagesArg = args.FirstOrDefault(Directory.Exists);
var invariant = CultureInfo.InvariantCulture;

Console.WriteLine(string.Create(invariant,
    $"harness t_f3efec37 · zoned world {extent}x{extent} seed={seed} " +
    $"({(long)extent * extent / 1_000_000.0:F0} M tiles) · palette = visual-target.html (no cap)"));

var options = new MapOptions { Seed = seed, Width = extent, Height = extent };
var stopwatch = Stopwatch.StartNew();
var context = PassContext.ForZonedWorld(options);
stopwatch.Stop();

var landUse = context.LandUse!;
var report = PaletteValidation.Measure(landUse, context.Seed);

Console.WriteLine(string.Create(invariant, $"built in {stopwatch.Elapsed.TotalSeconds:F1}s"));
Console.WriteLine();

Console.WriteLine("── the palette (visual target, verbatim) ───────────────────────────────");
Line($"fills {report.Fills} in {report.Families} families — no colour budget (PO ruling 2026-11-30)");
foreach (var family in PaletteFamilies.All)
    Line($"  {PaletteFamilies.Name(family),-11} {report.FamilyVariants[PaletteFamilies.Name(family)],2} fills   {PaletteFamilies.Role(family)}");
Console.WriteLine();
Console.WriteLine("── measured structure (§4.5 contrast budget, §8.2 ladder, §9.1 greyscale) ──");
Line($"min ΔE between two families        {report.MinInterFamilyDeltaE:F1}  ({report.MinInterFamilyPair})");
Line($"max ΔE inside one family           {report.MaxWithinFamilyDeltaE:F1}  ({report.MaxWithinFamily})");
Line($"lightest water fill L*             {report.LightestWaterL:F1}");
Line($"darkest land family base L*        {report.DarkestLandL:F1}");
Console.WriteLine();

Console.WriteLine("── coverage of the generated world (one sample per shipped block) ──────");
Line($"blocks sampled {report.SampledTiles:N0}");
Line($"distinct fills emitted {report.DistinctFillsEmitted}/{report.Fills} · distinct families emitted {report.DistinctFamiliesEmitted}/{report.Families}");
Console.WriteLine("family shares (ordered by area):");
foreach (var (name, share) in report.FamilyShares.OrderByDescending(kv => kv.Value))
{
    if (share <= 0)
        continue;
    Line($"  {name,-11} {share * 100,6:F2} %");
}

Console.WriteLine();
Console.WriteLine("fills actually emitted:");
foreach (var (name, count) in report.FillCounts.OrderByDescending(kv => kv.Value))
{
    if (count <= 0)
        continue;
    var fill = LandUsePalette.All.First(f => f.Name == name);
    Line($"  {fill.Hex}  {name,-16} {count,7:N0}  L*={fill.L:F1}  ls={PaletteFamilies.Name(fill.Family)}");
}

Console.WriteLine();
PrintAsciiMap(landUse);

var images = ImagesDir();
if (images is not null)
{
    var world = Path.Combine(images, $"palette-world-{extent}-seed{seed}.png");
    RenderWorld(landUse, context.Seed, world, 1200);
    Console.WriteLine($"image: {world}");

    var thumb = Path.Combine(images, $"palette-world-{extent}-seed{seed}-thumb200.png");
    RenderWorld(landUse, context.Seed, thumb, 200);
    Console.WriteLine($"image: {thumb}");

    var swatches = Path.Combine(images, "palette-49-fills.png");
    RenderSwatches(swatches);
    Console.WriteLine($"image: {swatches}");
}

return;

static void Line(string s) => Console.WriteLine(s);

static void PrintAsciiMap(LandUseModel model)
{
    var terrain = model.Siting.Terrain;
    var world = terrain.Grid.World;
    const int cols = 104;
    const int rows = 46;

    Console.WriteLine("── family map (legend: ~ water F forest . grass p pasture a arable d dry");
    Console.WriteLine("                    R rock S snow U urban I industrial P park V plaza o orchard)");
    for (var r = 0; r < rows; r++)
    {
        var line = new char[cols];
        for (var c = 0; c < cols; c++)
        {
            var x = world.MinX + (int)((long)c * world.Width / cols);
            var y = world.MaxY - (int)((long)r * world.Height / rows);
            var zone = model.ClassifyAt(x, y);
            var family = LandUsePalette.FamilyFor(zone, terrain.BiomeAt(x, y), terrain.MaterialAt(x, y));
            line[c] = PaletteFamilies.Glyph(family);
        }

        Console.WriteLine("  " + new string(line));
    }
}

static void RenderWorld(LandUseModel model, ulong seed, string path, int maxDim)
{
    var terrain = model.Siting.Terrain;
    var world = terrain.Grid.World;
    var scale = Math.Max(1, Math.Max(world.Width, world.Height) / maxDim);
    var width = Math.Max(1, world.Width / scale);
    var height = Math.Max(1, world.Height / scale);
    var rgb = new byte[width * height * 3];

    for (var py = 0; py < height; py++)
    {
        for (var px = 0; px < width; px++)
        {
            var x = world.MinX + px * scale;
            var y = world.MaxY - py * scale;
            var fill = LandUsePalette.FillAt(seed, x, y, model.ClassifyAt(x, y), terrain.BiomeAt(x, y), terrain.MaterialAt(x, y));
            var o = (py * width + px) * 3;
            rgb[o] = fill.R;
            rgb[o + 1] = fill.G;
            rgb[o + 2] = fill.B;
        }
    }

    Png.Write(path, width, height, rgb);
}

// The palette sheet: one row per family, one block per fill, in the order of the visual target's
// legend, so the reviewer can compare it to the page's swatch table directly.
static void RenderSwatches(string path)
{
    const int cell = 48;
    const int pad = 12;
    var rows = PaletteFamilies.All.Length;
    var maxVariants = PaletteFamilies.All.Max(f => LandUsePalette.VariantCount(f));
    var width = pad + maxVariants * cell + pad;
    var height = pad + rows * cell + pad;
    var rgb = new byte[width * height * 3];

    // warm-paper background
    for (var i = 0; i < width * height; i++)
    {
        rgb[i * 3] = 0xf4;
        rgb[i * 3 + 1] = 0xef;
        rgb[i * 3 + 2] = 0xe3;
    }

    for (var r = 0; r < rows; r++)
    {
        var family = PaletteFamilies.All[r];
        var fills = LandUsePalette.FillsOf(family);
        for (var v = 0; v < fills.Length; v++)
        {
            var fill = fills[v];
            for (var dy = 0; dy < cell - 2; dy++)
            {
                for (var dx = 0; dx < cell - 2; dx++)
                {
                    var px = pad + v * cell + dx;
                    var py = pad + r * cell + dy;
                    var o = (py * width + px) * 3;
                    rgb[o] = fill.R;
                    rgb[o + 1] = fill.G;
                    rgb[o + 2] = fill.B;
                }
            }
        }
    }

    Png.Write(path, width, height, rgb);
}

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
