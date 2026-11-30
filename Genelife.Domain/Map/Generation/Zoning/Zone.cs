namespace Genelife.Map.Generation.Zoning;

/// <summary>
/// The land-use vocabulary of
/// <c>docs/research/world-generation/02-settlements-and-zoning/README.md</c> §12 (the study's own
/// C# shape). One value per zone tile; <see cref="Zone.Nature"/> is the <b>default class</b>, never
/// a fill (§10): a tile is nature because no other field claimed it, which is what makes the
/// countryside continuous and the settlements carved out of it.
///
/// <para>
/// The numeric values are part of the shipped map (the layer is a byte per tile), so the order is
/// fixed and new classes are appended.
/// </para>
/// </summary>
public enum Zone : byte
{
    Nature = 0,

    // Rural matrix (§7 bottom half, §9) — chosen when the shared urban-extent field is low.
    Scrub = 1,
    Pasture = 2,
    Arable = 3,
    Orchard = 4,
    Forest = 5,

    // Urban fabric (§7 top half) — chosen when the shared urban-extent field is high.
    Hamlet = 6,
    ResidentialLow = 7,
    ResidentialMid = 8,
    ResidentialHigh = 9,
    Core = 10,
    Civic = 11,
    Park = 12,
    IndustryLight = 13,
    IndustryHeavy = 14,
    Port = 15,
    Quarry = 16
}

/// <summary>Helpers and the two candidate sets the argmax swaps between (§0: "same argmax, class set swapped").</summary>
public static class Zones
{
    /// <summary>
    /// The rural candidate set (§9): the peri-urban / countryside mosaic. <see cref="Zone.Nature"/>
    /// is included so an unclaimed tile genuinely stays nature — the mosaic classes have to beat it.
    /// </summary>
    public static readonly Zone[] Rural =
    [
        Zone.Nature, Zone.Scrub, Zone.Pasture, Zone.Arable, Zone.Orchard, Zone.Forest
    ];

    /// <summary>The urban candidate set (§7 top half): the built-up fabric of a settlement.</summary>
    public static readonly Zone[] Urban =
    [
        Zone.Hamlet, Zone.ResidentialLow, Zone.ResidentialMid, Zone.ResidentialHigh,
        Zone.Core, Zone.Civic, Zone.Park,
        Zone.IndustryLight, Zone.IndustryHeavy, Zone.Port, Zone.Quarry
    ];

    /// <summary>Every zone, in ascending value order — always iterated over this array, never a dictionary.</summary>
    public static readonly Zone[] All =
    [
        Zone.Nature, Zone.Scrub, Zone.Pasture, Zone.Arable, Zone.Orchard, Zone.Forest,
        Zone.Hamlet, Zone.ResidentialLow, Zone.ResidentialMid, Zone.ResidentialHigh,
        Zone.Core, Zone.Civic, Zone.Park, Zone.IndustryLight, Zone.IndustryHeavy, Zone.Port, Zone.Quarry
    ];

    /// <summary>True for the built-up classes — used by the §14 urban-mask boundary test.</summary>
    public static bool IsUrban(Zone zone) => zone >= Zone.Hamlet;

    /// <summary>True for the residential classes of §14's anisotropy row.</summary>
    public static bool IsResidential(Zone zone) =>
        zone is Zone.ResidentialLow or Zone.ResidentialMid or Zone.ResidentialHigh;

    /// <summary>True for the industry classes of §14's anisotropy row.</summary>
    public static bool IsIndustry(Zone zone) => zone is Zone.IndustryLight or Zone.IndustryHeavy;

    /// <summary>§14 row 2: the classes whose anisotropy (wedge vs ring) is measured.</summary>
    public static bool IsAnisotropyTracked(Zone zone) =>
        IsResidential(zone) || IsIndustry(zone) || zone is Zone.Port;

    /// <summary>A one-letter label for the ASCII map the measurement harness prints.</summary>
    public static char Glyph(Zone zone) => zone switch
    {
        Zone.Nature => '.',
        Zone.Scrub => 's',
        Zone.Pasture => 'p',
        Zone.Arable => 'a',
        Zone.Orchard => 'o',
        Zone.Forest => 'F',
        Zone.Hamlet => 'h',
        Zone.ResidentialLow => 'l',
        Zone.ResidentialMid => 'm',
        Zone.ResidentialHigh => 'H',
        Zone.Core => 'C',
        Zone.Civic => 'V',
        Zone.Park => 'P',
        Zone.IndustryLight => 'i',
        Zone.IndustryHeavy => 'I',
        Zone.Port => 'T',
        Zone.Quarry => 'Q',
        _ => '?'
    };

    public static string Name(Zone zone) => zone.ToString();
}
