namespace Genelife.Map.Generation.Palette;

/// <summary>
/// The <b>family</b> of a land-use fill — the hue axis of
/// <c>docs/research/world-generation/06-colored-tile-style/README.md</c> §4.1
/// ("hue = what kind of ground"), and the thirteen families the visual target draws
/// (<c>docs/research/world-generation/12-visual-target.md</c> §"Numbers behind the
/// picture"): water 4, forest 5, grass 5, pasture 3, arable 4, dry 4, rock 4, snow 2,
/// urban 6, industrial 4, park 3, plaza 3, orchard 2.
///
/// <para>
/// <b>There is no colour budget</b> (PO ruling 2026-11-30, carried on every 06 page and
/// in <c>world-generation/README.md</c> §3): one tile = one colour, and the number of
/// families and variants is whatever the ground needs. The withdrawn "8-colour art
/// budget" and <c>visual-target-v1-8colour.html</c> are the record of a variant that no
/// longer applies — this enum is data, not a cap.
/// </para>
///
/// <para>
/// The declaration order is the visual target's own table order (water → orchard), which
/// is also close to the ordered hue continuum of §4.4 — adjacent values are adjacent
/// kinds of ground, so a biome boundary is a short step, not a category border.
/// </para>
/// </summary>
public enum PaletteFamily : byte
{
    /// <summary>Rivers, lakes, canals — the map's highest-contrast natural feature.</summary>
    Water = 1,

    /// <summary>Woodland, by density.</summary>
    Forest = 2,

    /// <summary>Open ground — the unclaimed-matrix ground colour of a nature tile.</summary>
    Grass = 3,

    /// <summary>Grazed land.</summary>
    Pasture = 4,

    /// <summary>Crop fields.</summary>
    Arable = 5,

    /// <summary>Dry upland, steppe, scrub and wetland — the grey-green family.</summary>
    Dry = 6,

    /// <summary>High ground, cliffs, scree, extraction spoil — the neutral grey family.</summary>
    Rock = 7,

    /// <summary>The highest caps — snow and ice, a material overlay (§6.3), never a biome.</summary>
    Snow = 8,

    /// <summary>Settled ground — the built-up fabric as a pale warm composite (§4.6).</summary>
    Urban = 9,

    /// <summary>Works, yards, docks, quarries.</summary>
    Industrial = 10,

    /// <summary>Parks, squares, gardens inside a settlement.</summary>
    Park = 11,

    /// <summary>Paved public space — the civic accent.</summary>
    Plaza = 12,

    /// <summary>Groves and market gardens — the peri-urban green-gold band.</summary>
    Orchard = 13
}

/// <summary>Static metadata over <see cref="PaletteFamily"/>.</summary>
public static class PaletteFamilies
{
    /// <summary>Every family, in declaration (visual-target table) order — always iterated over this array, never a dictionary.</summary>
    public static readonly PaletteFamily[] All =
    [
        PaletteFamily.Water, PaletteFamily.Forest, PaletteFamily.Grass, PaletteFamily.Pasture,
        PaletteFamily.Arable, PaletteFamily.Dry, PaletteFamily.Rock, PaletteFamily.Snow,
        PaletteFamily.Urban, PaletteFamily.Industrial, PaletteFamily.Park, PaletteFamily.Plaza,
        PaletteFamily.Orchard
    ];

    /// <summary>The number of families the visual target draws — the structural count, not a cap.</summary>
    public static int Count => All.Length;

    /// <summary>The §7 role of a family, as the visual target labels it.</summary>
    public static string Role(PaletteFamily family) => family switch
    {
        PaletteFamily.Water => "rivers, lakes, canals",
        PaletteFamily.Forest => "woodland density",
        PaletteFamily.Grass => "open ground",
        PaletteFamily.Pasture => "grazed land",
        PaletteFamily.Arable => "crop fields",
        PaletteFamily.Dry => "dry upland",
        PaletteFamily.Rock => "high ground",
        PaletteFamily.Snow => "highest caps",
        PaletteFamily.Urban => "settled ground",
        PaletteFamily.Industrial => "works, yards",
        PaletteFamily.Park => "parks, squares",
        PaletteFamily.Plaza => "paved public space",
        PaletteFamily.Orchard => "groves, gardens",
        _ => "?"
    };

    /// <summary>A one-letter family glyph for the ASCII map the measurement harness prints.</summary>
    public static char Glyph(PaletteFamily family) => family switch
    {
        PaletteFamily.Water => '~',
        PaletteFamily.Forest => 'F',
        PaletteFamily.Grass => '.',
        PaletteFamily.Pasture => 'p',
        PaletteFamily.Arable => 'a',
        PaletteFamily.Dry => 'd',
        PaletteFamily.Rock => 'R',
        PaletteFamily.Snow => 'S',
        PaletteFamily.Urban => 'U',
        PaletteFamily.Industrial => 'I',
        PaletteFamily.Park => 'P',
        PaletteFamily.Plaza => 'V',
        PaletteFamily.Orchard => 'o',
        _ => '?'
    };

    public static string Name(PaletteFamily family) => family.ToString();
}
