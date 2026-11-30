using Genelife.Map.Generation.Terrain;
using Genelife.Map.Generation.Zoning;

namespace Genelife.Map.Generation.Palette;

/// <summary>
/// The land-use palette: <b>one tile = one colour, and no cap on how many colours exist</b>
/// (PO ruling 2026-11-30). This is world-generation card 6/6 — the colouring of
/// <c>docs/research/world-generation/06-colored-tile-style/README.md</c>, and the palette the
/// visual target <c>docs/research/world-generation/visual-target.html</c> is drawn with.
///
/// <para>
/// <b>The table is the visual target's.</b> Forty-nine fills across thirteen families, taken
/// verbatim from <c>12-visual-target.md</c> and the target page's own legend (water 4, forest 5,
/// grass 5, pasture 3, arable 4, dry 4, rock 4, snow 2, urban 6, industrial 4, park 3, plaza 3,
/// orchard 2). There is no arithmetic ceiling here: the arrays below are data, families and
/// variants are appended rather than budgeted, and the withdrawn "≤ 8 fills" variant
/// (<c>visual-target-v1-8colour.html</c>) is deliberately <b>not</b> a target.
/// </para>
///
/// <para>
/// <b>Colour derives from land use.</b> <see cref="FamilyFor"/> maps a tile's land-use class and,
/// for unclaimed ground, its natural cover (<see cref="BiomeId"/> + <see cref="MaterialId"/>) to a
/// family; <see cref="FillFor"/> positions it in that family's ladder. A land-use class that fixes
/// a position in the ladder — settlement density, industry weight, water depth — pins the variant
/// (with the §8.5 "grain" nudging it by one rung <i>within</i> the family); every other family is
/// sampled across its rungs from the pinned low-frequency variation of §7. This is a pure function
/// of its inputs, so it is deterministic by construction; the cited form
/// <see cref="FillAt(ulong, int, int, Zone, BiomeId, MaterialId)"/> draws that variation from the
/// same integer lattice the terrain generator uses, never from ambient state.
/// </para>
///
/// <para>
/// <b>What this is not.</b> It places no structures and draws no roads — buildings are a separate,
/// later stream, and pass 9 (the rasteriser) owns the per-tile composite that will consume this
/// palette. The palette is <i>data</i>, per <c>06</c> §10, so the look can be retuned without
/// touching generation.
/// </para>
/// </summary>
public static class LandUsePalette
{
    // ── the table (visual target, verbatim) ─────────────────────────────────

    // Variant 0 is the family's anchor/base rung; later rungs are the lighter (or, where the
    // visual target orders them the other way, the denser) steps of the same material.
    private static readonly (PaletteFamily Family, string[] Hexes)[] Table =
    [
        (PaletteFamily.Water,      ["#17517a", "#1d5f8a", "#256b96", "#2f7aa5"]),
        (PaletteFamily.Forest,     ["#2f5c3f", "#3a6a48", "#467553", "#527f5c", "#5f8f68"]),
        (PaletteFamily.Grass,      ["#6b8455", "#7a915f", "#86996a", "#93a374", "#a0ad80"]),
        (PaletteFamily.Pasture,    ["#7d9455", "#8aa05e", "#97ab67"]),
        (PaletteFamily.Arable,     ["#8f8a4e", "#9b9557", "#a7a061", "#b3ab6b"]),
        (PaletteFamily.Dry,        ["#b8ae87", "#c2b894", "#ccc2a1", "#d6ccae"]),
        (PaletteFamily.Rock,       ["#2c2d33", "#3a3b42", "#484950", "#565860"]),
        (PaletteFamily.Snow,       ["#ebeff2", "#dfe4e8"]),
        (PaletteFamily.Urban,      ["#f4efe3", "#efe9db", "#e9e2d2", "#e2dac7", "#dcd3bf", "#d6ccb9"]),
        (PaletteFamily.Industrial, ["#8f8a86", "#9b968f", "#a7a29a", "#b3aea6"]),
        (PaletteFamily.Park,       ["#a8e0c4", "#b2e7cd", "#bcefda"]),
        (PaletteFamily.Plaza,      ["#d9d2c2", "#cfc7b5", "#c5bca8"]),
        (PaletteFamily.Orchard,    ["#7f9a55", "#8aa35e"])
    ];

    private static readonly PaletteFill[] all;
    private static readonly int[] offsets;

    static LandUsePalette()
    {
        var list = new List<PaletteFill>(49);
        offsets = new int[PaletteFamilies.Count + 1];

        for (var f = 0; f < PaletteFamilies.Count; f++)
        {
            offsets[f] = list.Count;
            var (family, hexes) = Table[f];
            for (var v = 0; v < hexes.Length; v++)
            {
                var hex = hexes[v];
                var r = (byte)Convert.ToInt32(hex.Substring(1, 2), 16);
                var g = (byte)Convert.ToInt32(hex.Substring(3, 2), 16);
                var b = (byte)Convert.ToInt32(hex.Substring(5, 2), 16);
                var (l, a, bStar) = PaletteFill.ToLab(r, g, b);
                list.Add(new PaletteFill(
                    family,
                    (byte)v,
                    $"{family.ToString().ToLowerInvariant()}_{v}",
                    hex, r, g, b, l, a, bStar));
            }
        }

        offsets[PaletteFamilies.Count] = list.Count;
        all = [.. list];
    }

    /// <summary>Every fill, in family order then variant order — the whole palette, uncapped.</summary>
    public static IReadOnlyList<PaletteFill> All => all;

    /// <summary>The total number of fills the palette carries (49 in the visual target).</summary>
    public static int FillCount => all.Length;

    /// <summary>The fills of one family, variant 0 first.</summary>
    public static ReadOnlySpan<PaletteFill> FillsOf(PaletteFamily family)
    {
        var f = (int)family;
        if (f < 1 || f > PaletteFamilies.Count)
            throw new ArgumentOutOfRangeException(nameof(family), family, "Unknown palette family.");
        return all.AsSpan(offsets[f - 1], offsets[f] - offsets[f - 1]);
    }

    /// <summary>How many variants one family carries.</summary>
    public static int VariantCount(PaletteFamily family) => FillsOf(family).Length;

    /// <summary>The family's base/anchor fill (variant 0).</summary>
    public static PaletteFill FamilyBase(PaletteFamily family) => FillsOf(family)[0];

    /// <summary>The one-based index of a fill in <see cref="All"/> — the byte a per-tile layer would carry.</summary>
    public static int IndexOf(PaletteFill fill)
    {
        var span = FillsOf(fill.Family);
        return offsets[(int)fill.Family - 1] + fill.Variant;
    }

    // ── colour derives from land use ────────────────────────────────────────

    /// <summary>
    /// The family a tile's ground belongs to. Land use decides; only unclaimed ground
    /// (<see cref="Zone.Nature"/> — §10's default matrix) falls through to its natural cover.
    /// </summary>
    public static PaletteFamily FamilyFor(Zone zone, BiomeId biome, MaterialId material)
    {
        switch (zone)
        {
            case Zone.Nature:
                return NaturalFamily(biome, material);

            case Zone.Scrub:
                return PaletteFamily.Dry;

            case Zone.Pasture:
                return PaletteFamily.Pasture;

            case Zone.Arable:
                return PaletteFamily.Arable;

            case Zone.Orchard:
                return PaletteFamily.Orchard;

            case Zone.Forest:
                return PaletteFamily.Forest;

            case Zone.Hamlet:
            case Zone.ResidentialLow:
            case Zone.ResidentialMid:
            case Zone.ResidentialHigh:
            case Zone.Core:
                return PaletteFamily.Urban;

            case Zone.Civic:
                return PaletteFamily.Plaza;

            case Zone.Park:
                return PaletteFamily.Park;

            case Zone.IndustryLight:
            case Zone.IndustryHeavy:
            case Zone.Port:
            case Zone.Quarry:
                return PaletteFamily.Industrial;

            default:
                return NaturalFamily(biome, material);
        }
    }

    /// <summary>
    /// The natural-cover family of an unclaimed tile. Materials are overlays (§6.3), so snow and
    /// rock decide before the biome does; marsh is wetland and reads with the grey-green dry
    /// family (§7 SCRUB covers heath and wetland), not with the blues.
    /// </summary>
    private static PaletteFamily NaturalFamily(BiomeId biome, MaterialId material) => material switch
    {
        MaterialId.Snow => PaletteFamily.Snow,
        MaterialId.Rock or MaterialId.Scree => PaletteFamily.Rock,
        MaterialId.Sand or MaterialId.Mud => PaletteFamily.Dry,
        _ => biome switch
        {
            BiomeId.Lake or BiomeId.River => PaletteFamily.Water,
            BiomeId.Marsh => PaletteFamily.Dry,
            BiomeId.Alpine or BiomeId.Cliff => PaletteFamily.Rock,
            BiomeId.BorealForest or BiomeId.TemperateForest => PaletteFamily.Forest,
            BiomeId.Grassland or BiomeId.Savanna => PaletteFamily.Grass,
            BiomeId.Tundra or BiomeId.DryGrass or BiomeId.Steppe or BiomeId.Shrubland or BiomeId.Desert => PaletteFamily.Dry,
            _ => PaletteFamily.Grass
        }
    };

    /// <summary>
    /// The rung of the family ladder the tile takes, from a variation sample in <c>[0, 1)</c>.
    /// A class that fixes a ladder position (density, industry weight, water depth) pins it and the
    /// sample only nudges by one rung — §8.5's in-region grain; every other family is sampled across
    /// its whole range, which is how the per-tile variation of §7 stays <b>lightness only</b>
    /// (the rungs of one family are a lightness ladder) and stays within the family.
    /// </summary>
    public static byte VariantFor(PaletteFamily family, Zone zone, BiomeId biome, double variation01)
    {
        var count = VariantCount(family);
        var v = variation01 - Math.Floor(variation01);

        var pinned = PinnedVariant(family, zone, biome);
        if (pinned < 0)
            return (byte)Math.Clamp((int)(v * count), 0, count - 1);

        var nudge = v < 0.20 ? -1 : v > 0.80 ? 1 : 0;
        return (byte)Math.Clamp(pinned + nudge, 0, count - 1);
    }

    /// <summary>The ladder position a land-use class pins, or <c>-1</c> when it pins none.</summary>
    private static int PinnedVariant(PaletteFamily family, Zone zone, BiomeId biome)
    {
        switch (family)
        {
            case PaletteFamily.Urban:
                // Lighter = sparser fabric; the core is the darkest settled ground.
                return zone switch
                {
                    Zone.Hamlet => 1,
                    Zone.ResidentialLow => 2,
                    Zone.ResidentialMid => 3,
                    Zone.ResidentialHigh => 4,
                    Zone.Core => 5,
                    _ => 3
                };

            case PaletteFamily.Industrial:
                // Variant 0 is the darkest rung: heavy works are the darkest ground.
                return zone switch
                {
                    Zone.IndustryHeavy => 0,
                    Zone.Quarry => 1,
                    Zone.IndustryLight => 2,
                    Zone.Port => 3,
                    _ => 2
                };

            case PaletteFamily.Plaza:
                return zone == Zone.Civic ? 1 : -1;

            case PaletteFamily.Water:
                // Depth bands (§9): a lake is deep, a river is mid, and the rest is sampled.
                return biome switch
                {
                    BiomeId.Lake => 0,
                    BiomeId.River => 2,
                    _ => -1
                };

            default:
                return -1;
        }
    }

    /// <summary>
    /// The fill of one tile, given its land use and natural cover and a variation sample in
    /// <c>[0, 1)</c>. <b>One tile, one colour.</b>
    /// </summary>
    public static PaletteFill FillFor(Zone zone, BiomeId biome, MaterialId material, double variation01)
    {
        var family = FamilyFor(zone, biome, material);
        var variant = VariantFor(family, zone, biome, variation01);
        return FillsOf(family)[variant];
    }

    /// <summary>
    /// The fill of one world tile: <see cref="FillFor"/> with the variation drawn from the same
    /// pinned integer lattice the terrain generator uses, keyed by <c>(seed, family, x, y)</c> —
    /// a pure function of the coordinate and the seed, so the same world looks the same on every
    /// machine (§10 determinism; §7.4 spatially correlated, 30–150-tile wavelength).
    /// </summary>
    public static PaletteFill FillAt(ulong seed, int x, int y, Zone zone, BiomeId biome, MaterialId material)
    {
        var family = FamilyFor(zone, biome, material);
        return FillFor(zone, biome, material, Noise01(seed, family, x, y));
    }

    /// <summary>The §7.4 "place" wavelength: patchiness that survives zoom-out, well above tile scale.</summary>
    public const int VariationWavelengthTiles = 64;

    private static double Noise01(ulong seed, PaletteFamily family, int x, int y)
    {
        var px = FixedNoise.ToNormalized(x, VariationWavelengthTiles);
        var py = FixedNoise.ToNormalized(y, VariationWavelengthTiles);
        var v = FixedNoise.Fbm(seed, ChannelOf(family), px, py, 2);
        return v / (double)FixedNoise.One;
    }

    /// <summary>A per-family noise channel, so two families' variation is uncorrelated.</summary>
    private static uint ChannelOf(PaletteFamily family) => 0x0C00u + (uint)family;

    // ── measurement ─────────────────────────────────────────────────────────

    /// <summary>CIE76 ΔE between two fills, from their stored CIELAB coordinates.</summary>
    public static double DeltaE(PaletteFill a, PaletteFill b)
    {
        var dl = a.L - b.L;
        var da = a.A - b.A;
        var db = a.BStar - b.BStar;
        return Math.Sqrt(dl * dl + da * da + db * db);
    }
}
