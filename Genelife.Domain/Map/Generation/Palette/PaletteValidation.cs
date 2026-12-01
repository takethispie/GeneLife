using Genelife.Map.Generation.Terrain;
using Genelife.Map.Generation.Zoning;

namespace Genelife.Map.Generation.Palette;

/// <summary>
/// The measured colour criteria of <c>docs/research/world-generation/06-colored-tile-style/README.md</c>
/// (§4.5 contrast budget, §8.2 the shared ladder, §9 acceptance tests) plus the card's own acceptance
/// ("the 49 fills / 13 families of the visual target are reachable"), reported as numbers so the
/// claims are gates and not adjectives.
///
/// <para>
/// The report deliberately separates two things that are easy to confuse: the palette's
/// <b>structure</b> (how far apart its fills are — a property of the table alone) and the
/// <b>coverage</b> a generated world actually reaches (how many fills and families the shipped map
/// emits). Both are measured, neither is asserted.
/// </para>
/// </summary>
public sealed record PaletteReport
{
    // ── palette structure (the table) ───────────────────────────────────────
    public required int Fills { get; init; }
    public required int Families { get; init; }
    public required IReadOnlyDictionary<string, int> FamilyVariants { get; init; }

    /// <summary>Smallest ΔE between two <i>different</i> families over all their fills (§4.5 wants the confusable pairs watched).</summary>
    public required double MinInterFamilyDeltaE { get; init; }
    public required string MinInterFamilyPair { get; init; }

    /// <summary>Largest ΔE inside one family — §4.5's "same stuff, slightly different" (target 5–9).</summary>
    public required double MaxWithinFamilyDeltaE { get; init; }
    public required string MaxWithinFamily { get; init; }

    /// <summary>The lightest water fill's L* and the darkest land family's base L* — §8.2's adjacency anchor.</summary>
    public required double LightestWaterL { get; init; }
    public required double DarkestLandL { get; init; }

    // ── coverage (a generated world) ────────────────────────────────────────
    public required int SampledTiles { get; init; }
    public required int DistinctFillsEmitted { get; init; }
    public required int DistinctFamiliesEmitted { get; init; }
    public required IReadOnlyDictionary<string, double> FamilyShares { get; init; }
    public required IReadOnlyDictionary<string, int> FillCounts { get; init; }
}

/// <summary>Measures the palette's structure and a zoned world's coverage of it.</summary>
public static class PaletteValidation
{
    /// <summary>The palette's own structure — no world required.</summary>
    public static PaletteReport Structure()
    {
        var variants = new Dictionary<string, int>();
        foreach (var family in PaletteFamilies.All)
            variants[PaletteFamilies.Name(family)] = LandUsePalette.VariantCount(family);

        var (min, pair) = MinInterFamilyDeltaE();
        var (max, familyName) = MaxWithinFamilyDeltaE();
        var (lightestWater, darkestLand) = Greyscale();

        return new PaletteReport
        {
            Fills = LandUsePalette.FillCount,
            Families = PaletteFamilies.Count,
            FamilyVariants = variants,
            MinInterFamilyDeltaE = min,
            MinInterFamilyPair = pair,
            MaxWithinFamilyDeltaE = max,
            MaxWithinFamily = familyName,
            LightestWaterL = lightestWater,
            DarkestLandL = darkestLand,
            SampledTiles = 0,
            DistinctFillsEmitted = 0,
            DistinctFamiliesEmitted = 0,
            FamilyShares = new Dictionary<string, double>(),
            FillCounts = new Dictionary<string, int>()
        };
    }

    /// <summary>
    /// Structure plus the coverage of a generated world. Coverage is sampled on the shipped block
    /// map (one sample per block centre), the same unit the zoning itself ships at (§8.1: a zone
    /// decision at tile resolution inside a block is invisible), so the histogram is of what the map
    /// actually is, not of a resampling of it.
    /// </summary>
    public static PaletteReport Measure(LandUseModel model, ulong seed)
    {
        var baseReport = Structure();

        var familyCounts = new Dictionary<string, int>();
        foreach (var family in PaletteFamilies.All)
            familyCounts[PaletteFamilies.Name(family)] = 0;

        var fillCounts = new Dictionary<string, int>();
        foreach (var fill in LandUsePalette.All)
            fillCounts[fill.Name] = 0;

        var terrain = model.Siting.Terrain;
        var world = terrain.Grid.World;
        var samples = 0;
        var distinctFamilies = new HashSet<PaletteFamily>();

        for (var by = 0; by < model.BlocksY; by++)
        {
            for (var bx = 0; bx < model.BlocksX; bx++)
            {
                var x = model.BlockCentreTileX(model.MinBlockX + bx);
                var y = model.BlockCentreTileY(model.MinBlockY + by);
                if (!world.Contains(new TileCoord(x, y)))
                    continue;

                var zone = model.Blocks[by * model.BlocksX + bx];
                var biome = terrain.NaturalCoverAt(x, y);
                var material = terrain.MaterialAt(x, y);

                var fill = LandUsePalette.FillAt(seed, x, y, zone, biome, material);
                familyCounts[PaletteFamilies.Name(fill.Family)]++;
                fillCounts[fill.Name]++;
                distinctFamilies.Add(fill.Family);
                samples++;
            }
        }

        var shares = new Dictionary<string, double>();
        foreach (var family in PaletteFamilies.All)
            shares[PaletteFamilies.Name(family)] = samples == 0 ? 0 : (double)familyCounts[PaletteFamilies.Name(family)] / samples;

        var distinctFills = 0;
        foreach (var fill in LandUsePalette.All)
            if (fillCounts[fill.Name] > 0)
                distinctFills++;

        return baseReport with
        {
            SampledTiles = samples,
            DistinctFillsEmitted = distinctFills,
            DistinctFamiliesEmitted = distinctFamilies.Count,
            FamilyShares = shares,
            FillCounts = fillCounts
        };
    }

    // ── palette structure ────────────────────────────────────────────────────

    private static (double Min, string Pair) MinInterFamilyDeltaE()
    {
        var min = double.MaxValue;
        var pair = string.Empty;

        for (var i = 0; i < PaletteFamilies.All.Length; i++)
        {
            for (var j = i + 1; j < PaletteFamilies.All.Length; j++)
            {
                var a = PaletteFamilies.All[i];
                var b = PaletteFamilies.All[j];
                foreach (var fa in LandUsePalette.FillsOf(a))
                {
                    foreach (var fb in LandUsePalette.FillsOf(b))
                    {
                        var d = LandUsePalette.DeltaE(fa, fb);
                        if (d < min)
                        {
                            min = d;
                            pair = $"{PaletteFamilies.Name(a)}/{PaletteFamilies.Name(b)}";
                        }
                    }
                }
            }
        }

        return (min, pair);
    }

    private static (double Max, string Family) MaxWithinFamilyDeltaE()
    {
        var max = 0.0;
        var name = string.Empty;

        foreach (var family in PaletteFamilies.All)
        {
            var fills = LandUsePalette.FillsOf(family);
            for (var i = 0; i < fills.Length; i++)
            {
                for (var j = i + 1; j < fills.Length; j++)
                {
                    var d = LandUsePalette.DeltaE(fills[i], fills[j]);
                    if (d > max)
                    {
                        max = d;
                        name = PaletteFamilies.Name(family);
                    }
                }
            }
        }

        return (max, name);
    }

    private static (double LightestWater, double DarkestLand) Greyscale()
    {
        var lightest = 0.0;
        foreach (var fill in LandUsePalette.FillsOf(PaletteFamily.Water))
            lightest = Math.Max(lightest, fill.L);

        var darkest = double.MaxValue;
        foreach (var family in PaletteFamilies.All)
        {
            if (family == PaletteFamily.Water)
                continue;
            darkest = Math.Min(darkest, LandUsePalette.FamilyBase(family).L);
        }

        return (lightest, darkest);
    }
}
