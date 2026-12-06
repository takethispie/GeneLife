using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Palette;
using Genelife.Map.Generation.Terrain;
using Genelife.Map.Generation.Zoning;

namespace Genelife.UnitTests.Map.Generation.Palette;

/// <summary>
/// The acceptance gate for world-generation card 6/6 — land-use colouring with <b>no colour cap</b>
/// (<c>docs/archive/world-generation/06-colored-tile-style/README.md</c>, PO ruling 2026-11-30, and
/// the visual target <c>docs/archive/world-generation/visual-target.html</c>): the 49 fills across
/// 13 families are the palette, <b>every</b> fill is reachable from land use, one tile is one colour,
/// and the result is deterministic.
///
/// <para>
/// There is deliberately no assertion that the palette collapses to a handful of fills — that cap is
/// withdrawn, and a test that reimposed it would re-litigate a PO ruling. What is asserted is that the
/// palette <i>can reach</i> the whole visual-target set, which is the opposite of a cap.
/// </para>
/// </summary>
public class LandUsePaletteTests
{
    private const ulong Seed = 20261130;

    /// <summary>The visual target's per-family variant counts, verbatim from its legend.</summary>
    private static readonly Dictionary<PaletteFamily, int> ExpectedVariants = new()
    {
        [PaletteFamily.Water] = 4,
        [PaletteFamily.Forest] = 5,
        [PaletteFamily.Grass] = 5,
        [PaletteFamily.Pasture] = 3,
        [PaletteFamily.Arable] = 4,
        [PaletteFamily.Dry] = 4,
        [PaletteFamily.Rock] = 4,
        [PaletteFamily.Snow] = 2,
        [PaletteFamily.Urban] = 6,
        [PaletteFamily.Industrial] = 4,
        [PaletteFamily.Park] = 3,
        [PaletteFamily.Plaza] = 3,
        [PaletteFamily.Orchard] = 2
    };

    /// <summary>Every fill hex of the visual target, in family then variant order — the palette's whole point.</summary>
    private static readonly string[] ExpectedHexes =
    [
        "#17517a", "#1d5f8a", "#256b96", "#2f7aa5",
        "#2f5c3f", "#3a6a48", "#467553", "#527f5c", "#5f8f68",
        "#6b8455", "#7a915f", "#86996a", "#93a374", "#a0ad80",
        "#7d9455", "#8aa05e", "#97ab67",
        "#8f8a4e", "#9b9557", "#a7a061", "#b3ab6b",
        "#b8ae87", "#c2b894", "#ccc2a1", "#d6ccae",
        "#2c2d33", "#3a3b42", "#484950", "#565860",
        "#ebeff2", "#dfe4e8",
        "#f4efe3", "#efe9db", "#e9e2d2", "#e2dac7", "#dcd3bf", "#d6ccb9",
        "#8f8a86", "#9b968f", "#a7a29a", "#b3aea6",
        "#a8e0c4", "#b2e7cd", "#bcefda",
        "#d9d2c2", "#cfc7b5", "#c5bca8",
        "#7f9a55", "#8aa35e"
    ];

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_palette_carries_the_visual_targets_49_fills_across_13_families()
    {
        Assert.Equal(13, PaletteFamilies.Count);
        Assert.Equal(49, LandUsePalette.FillCount);
        Assert.Equal(49, LandUsePalette.All.Count);

        foreach (var family in PaletteFamilies.All)
            Assert.Equal(ExpectedVariants[family], LandUsePalette.VariantCount(family));

        Assert.Equal(ExpectedHexes, LandUsePalette.All.Select(f => f.Hex));
        Assert.Equal(49, LandUsePalette.All.Select(f => f.Hex).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_derived_lab_matches_the_colour_science_for_a_known_fill()
    {
        // The water anchor #17517a is the visual target's water base; its CIELAB coordinates are the
        // published ones (L* ≈ 33, b* ≈ −29). This guards the sRGB→LAB derivation, not the hex table.
        var water = LandUsePalette.FamilyBase(PaletteFamily.Water);
        Assert.Equal(0x17, water.R);
        Assert.Equal(0x51, water.G);
        Assert.Equal(0x7a, water.B);
        Assert.InRange(water.L, 30, 36);
        Assert.InRange(water.BStar, -32, -26);
    }

    // ── colour derives from land use, and there is no cap on what it can reach ──

    /// <summary>
    /// One representative land-use input (or several, where one class cannot pin the whole family) per
    /// family, such that the argmax world of pass 7 can actually produce each family.
    /// </summary>
    private static readonly Dictionary<PaletteFamily, (Zone Zone, BiomeId Biome, MaterialId Material)[]> Reachability = new()
    {
        [PaletteFamily.Water] = [(Zone.Nature, BiomeId.Lake, MaterialId.Soil), (Zone.Nature, BiomeId.River, MaterialId.Soil)],
        [PaletteFamily.Forest] = [(Zone.Forest, BiomeId.Grassland, MaterialId.Soil), (Zone.Nature, BiomeId.TemperateForest, MaterialId.Soil)],
        [PaletteFamily.Grass] = [(Zone.Nature, BiomeId.Grassland, MaterialId.Soil)],
        [PaletteFamily.Pasture] = [(Zone.Pasture, BiomeId.Grassland, MaterialId.Soil)],
        [PaletteFamily.Arable] = [(Zone.Arable, BiomeId.Grassland, MaterialId.Soil)],
        [PaletteFamily.Dry] = [(Zone.Scrub, BiomeId.Grassland, MaterialId.Soil), (Zone.Nature, BiomeId.Steppe, MaterialId.Soil)],
        [PaletteFamily.Rock] = [(Zone.Nature, BiomeId.Cliff, MaterialId.Soil), (Zone.Nature, BiomeId.Grassland, MaterialId.Rock)],
        [PaletteFamily.Snow] = [(Zone.Nature, BiomeId.Alpine, MaterialId.Snow)],
        [PaletteFamily.Urban] =
        [
            (Zone.Hamlet, BiomeId.Grassland, MaterialId.Soil),
            (Zone.ResidentialLow, BiomeId.Grassland, MaterialId.Soil),
            (Zone.ResidentialMid, BiomeId.Grassland, MaterialId.Soil),
            (Zone.ResidentialHigh, BiomeId.Grassland, MaterialId.Soil),
            (Zone.Core, BiomeId.Grassland, MaterialId.Soil)
        ],
        [PaletteFamily.Industrial] =
        [
            (Zone.IndustryHeavy, BiomeId.Grassland, MaterialId.Soil),
            (Zone.Quarry, BiomeId.Grassland, MaterialId.Soil),
            (Zone.IndustryLight, BiomeId.Grassland, MaterialId.Soil),
            (Zone.Port, BiomeId.Grassland, MaterialId.Soil)
        ],
        [PaletteFamily.Park] = [(Zone.Park, BiomeId.Grassland, MaterialId.Soil)],
        [PaletteFamily.Plaza] = [(Zone.Civic, BiomeId.Grassland, MaterialId.Soil)],
        [PaletteFamily.Orchard] = [(Zone.Orchard, BiomeId.Grassland, MaterialId.Soil)]
    };

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Every_family_and_every_variant_is_reachable_from_land_use()
    {
        var familiesReached = new HashSet<PaletteFamily>();

        foreach (var family in PaletteFamilies.All)
        {
            var produced = new HashSet<byte>();
            foreach (var (zone, biome, material) in Reachability[family])
            {
                Assert.Equal(family, LandUsePalette.FamilyFor(zone, biome, material));
                familiesReached.Add(family);

                for (var i = 0; i < 100; i++)
                    produced.Add(LandUsePalette.VariantFor(family, zone, biome, i / 100.0));
            }

            var expected = Enumerable.Range(0, LandUsePalette.VariantCount(family)).Select(v => (byte)v).ToArray();
            Assert.Equal(expected, produced.OrderBy(v => v).ToArray());
        }

        Assert.Equal(PaletteFamilies.All.OrderBy(f => f).ToArray(), familiesReached.OrderBy(f => f).ToArray());
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_land_use_vocabulary_maps_to_the_documented_families()
    {
        Assert.Equal(PaletteFamily.Grass, LandUsePalette.FamilyFor(Zone.Nature, BiomeId.Grassland, MaterialId.Soil));
        Assert.Equal(PaletteFamily.Dry, LandUsePalette.FamilyFor(Zone.Scrub, BiomeId.Grassland, MaterialId.Soil));
        Assert.Equal(PaletteFamily.Pasture, LandUsePalette.FamilyFor(Zone.Pasture, BiomeId.Grassland, MaterialId.Soil));
        Assert.Equal(PaletteFamily.Arable, LandUsePalette.FamilyFor(Zone.Arable, BiomeId.Grassland, MaterialId.Soil));
        Assert.Equal(PaletteFamily.Orchard, LandUsePalette.FamilyFor(Zone.Orchard, BiomeId.Grassland, MaterialId.Soil));
        Assert.Equal(PaletteFamily.Forest, LandUsePalette.FamilyFor(Zone.Forest, BiomeId.Grassland, MaterialId.Soil));
        Assert.Equal(PaletteFamily.Urban, LandUsePalette.FamilyFor(Zone.Core, BiomeId.Grassland, MaterialId.Soil));
        Assert.Equal(PaletteFamily.Park, LandUsePalette.FamilyFor(Zone.Park, BiomeId.Grassland, MaterialId.Soil));
        Assert.Equal(PaletteFamily.Plaza, LandUsePalette.FamilyFor(Zone.Civic, BiomeId.Grassland, MaterialId.Soil));
        Assert.Equal(PaletteFamily.Industrial, LandUsePalette.FamilyFor(Zone.IndustryHeavy, BiomeId.Grassland, MaterialId.Soil));

        // Snow and rock are material overlays (§6.3) and decide before the biome does.
        Assert.Equal(PaletteFamily.Snow, LandUsePalette.FamilyFor(Zone.Nature, BiomeId.Grassland, MaterialId.Snow));
        Assert.Equal(PaletteFamily.Rock, LandUsePalette.FamilyFor(Zone.Nature, BiomeId.TemperateForest, MaterialId.Rock));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void One_tile_is_one_colour()
    {
        foreach (var zone in Zones.All)
        {
            var fill = LandUsePalette.FillAt(Seed, 1234, 5678, zone, BiomeId.Grassland, MaterialId.Soil);
            var index = LandUsePalette.IndexOf(fill);

            Assert.InRange(index, 0, LandUsePalette.FillCount - 1);
            Assert.Equal(fill.Family, LandUsePalette.FamilyFor(zone, BiomeId.Grassland, MaterialId.Soil));
            Assert.Equal(LandUsePalette.All[index], fill);
        }
    }

    // ── determinism ─────────────────────────────────────────────────────────

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_same_inputs_always_produce_the_same_fill()
    {
        var a = LandUsePalette.FillAt(Seed, 4000, 9000, Zone.ResidentialMid, BiomeId.TemperateForest, MaterialId.Soil);
        var b = LandUsePalette.FillAt(Seed, 4000, 9000, Zone.ResidentialMid, BiomeId.TemperateForest, MaterialId.Soil);
        Assert.Equal(a, b);

        // A different seed may move the variation, but never the family: colour still derives from land use.
        var c = LandUsePalette.FillAt(Seed + 1, 4000, 9000, Zone.ResidentialMid, BiomeId.TemperateForest, MaterialId.Soil);
        Assert.Equal(a.Family, c.Family);
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(100)]
    public void The_rendered_palette_does_not_depend_on_the_chunk_size(int chunkSize)
    {
        var context = ZonedContext(1024);
        Assert.Equal(RenderPalette(context, 1024, ChunkOrder.RowMajor), RenderPalette(context, chunkSize, ChunkOrder.RowMajor));
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(ChunkOrder.ColumnMajor, 0UL)]
    [InlineData(ChunkOrder.Shuffled, 1UL)]
    [InlineData(ChunkOrder.Shuffled, 42UL)]
    public void The_rendered_palette_does_not_depend_on_the_chunk_order(ChunkOrder order, ulong shuffleSeed)
    {
        var context = ZonedContext(1024);
        Assert.Equal(
            RenderPalette(context, 32, ChunkOrder.RowMajor),
            RenderPalette(context, 32, order, shuffleSeed));
    }

    // ── the map still reads: the structure §8.2 and §9 depend on ─────────────

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_palette_has_a_dark_mass_a_mid_mass_and_a_light_mass()
    {
        var structure = PaletteValidation.Structure();
        Assert.Equal(49, structure.Fills);
        Assert.Equal(13, structure.Families);

        var bases = PaletteFamilies.All.Select(f => LandUsePalette.FamilyBase(f).RelativeLuminance).ToArray();

        // §8.2 / §9.1: a thumbnail must still show bones — something genuinely dark, something mid,
        // something genuinely pale — or the world collapses to one flat tone regardless of hue.
        Assert.True(bases.Min() < 0.10, $"no dark mass; darkest family base luminance {bases.Min():F3}");
        Assert.True(bases.Max() > 0.80, $"no light mass; lightest family base luminance {bases.Max():F3}");
        Assert.Contains(bases, y => y > 0.20 && y < 0.50);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Water_still_reads_apart_from_the_land_it_touches()
    {
        // §8.2's macro-structure claim, measured: the strongest natural boundary on the map is water
        // against land, and the derivation must keep them far apart.
        var water = LandUsePalette.FamilyBase(PaletteFamily.Water);
        Assert.True(LandUsePalette.DeltaE(water, LandUsePalette.FamilyBase(PaletteFamily.Grass)) > 40);
        Assert.True(LandUsePalette.DeltaE(water, LandUsePalette.FamilyBase(PaletteFamily.Urban)) > 40);
        Assert.True(LandUsePalette.DeltaE(water, LandUsePalette.FamilyBase(PaletteFamily.Snow)) > 40);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_generated_world_reaches_many_fills_and_families_not_a_handful()
    {
        var context = ZonedContext(2048);
        var report = PaletteValidation.Measure(context.LandUse!, context.Seed);

        Assert.True(report.SampledTiles > 0);
        Assert.True(
            report.DistinctFamiliesEmitted >= 4,
            $"the world emitted only {report.DistinctFamiliesEmitted} families: {string.Join(", ", report.FamilyShares.Where(kv => kv.Value > 0).Select(kv => kv.Key))}");
        Assert.True(
            report.DistinctFillsEmitted >= 8,
            $"the world emitted only {report.DistinctFillsEmitted} fills");
        Assert.True(report.DistinctFillsEmitted <= LandUsePalette.FillCount);
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private static PassContext ZonedContext(int extent) =>
        PassContext.ForZonedWorld(new MapOptions { Seed = (int)Seed, Width = extent, Height = extent });

    private static byte[] RenderPalette(PassContext context, int chunkSize, ChunkOrder order, ulong shuffleSeed = 0)
    {
        var world = context.Bounds;
        var bytes = new byte[world.Area];

        // Positional writes, so the array is the world regardless of the order the chunks are visited.
        foreach (var (chunkX, chunkY) in DeterminismHarness.ChunkOrigins(world, chunkSize, order, shuffleSeed))
        {
            var bounds = DeterminismHarness.ChunkBounds(world, chunkSize, chunkX, chunkY);
            for (var y = bounds.MinY; y <= bounds.MaxY; y++)
            {
                for (var x = bounds.MinX; x <= bounds.MaxX; x++)
                {
                    var zone = context.LandUse!.ClassifyAt(x, y);
                    var biome = context.Terrain!.NaturalCoverAt(x, y);
                    var material = context.Terrain!.MaterialAt(x, y);
                    var fill = LandUsePalette.FillAt(context.Seed, x, y, zone, biome, material);
                    bytes[(y - world.MinY) * world.Width + (x - world.MinX)] = (byte)LandUsePalette.IndexOf(fill);
                }
            }
        }

        return bytes;
    }
}
