namespace Genelife.Map.Generation.Zoning;

/// <summary>
/// The per-class taste that makes the argmax of
/// <c>docs/research/world-generation/02-settlements-and-zoning/README.md</c> §2 produce
/// districts instead of rings — the direct analogue of Groenewegen's per-type coefficients.
///
/// <para>
/// Each class owns a band on the shared urban-extent field (<see cref="BandCenterPerMille"/>),
/// a set of terrain coefficients, its own nucleus layout inside a settlement, and its own
/// <b>noise salt</b> (<see cref="NoiseSalt"/>). The salt is non-negotiable (§2): if two class
/// fields share a noise field their boundaries coincide, and a set of coincident boundaries is a
/// ring system wearing a disguise.
/// </para>
/// </summary>
public readonly record struct ZoneClassProfile(
    int BandCenterPerMille,
    int BandWidthPerMille,
    int SiteWeightPerMille,
    int TerrainWeightPerMille,
    int GradWeightPerMille,
    int NoiseWeightPerMille,
    int FlatCoef,
    int WaterCoef,
    int RockCoef,
    int ForestCoef,
    int GrassCoef,
    int DryCoef,
    int NucleiCount,
    int NucleusRadiusPerMille,
    int ScalePerMille,
    int NoiseSalt)
{
    /// <summary>The per-class taste table. Indexed by <c>(int)Zone</c>; every entry is distinct.</summary>
    public static readonly ZoneClassProfile[] ByZone =
    [
        // Nature — the default class (§10): no taste, no nuclei, just a baseline the mosaic must beat.
        new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1),

        // Rural mosaic (§9): an independent low-frequency field per class, terrain-shaped.
        new(70, 320, 480, 420, 40, 60, -150, 250, 0, 250, -150, 700, 0, 0, 0, 113), // Scrub
        new(110, 320, 480, 420, 40, 60, 250, 350, 0, -250, 400, 250, 0, 0, 0, 107), // Pasture
        new(40, 200, 480, 420, 40, 60, 800, 600, 0, -500, 500, -300, 0, 0, 0, 101), // Arable
        new(120, 260, 480, 420, 40, 60, 600, 450, 0, 150, 350, -150, 0, 0, 0, 103), // Orchard
        new(90, 320, 480, 420, 40, 60, 50, 350, 0, 900, -300, -300, 0, 0, 0, 109),   // Forest

        // Urban fabric (§7) — nuclei of their own, at their own angle, with their own scale.
        new(560, 420, 520, 220, 120, 130, 550, 250, 0, 0, 0, 0, 1, 300, 500, 59),  // Hamlet
        new(250, 380, 500, 260, 110, 130, 400, 300, 0, 0, 200, 0, 3, 800, 620, 53), // ResidentialLow
        new(460, 360, 520, 250, 120, 110, 550, 200, 0, 0, 0, 0, 3, 600, 550, 41),  // ResidentialMid
        new(660, 300, 520, 240, 130, 110, 650, 150, 0, 0, 0, 0, 2, 450, 450, 37),  // ResidentialHigh
        new(850, 260, 560, 200, 160, 110, 700, 0, 0, 0, 0, 0, 1, 250, 420, 11),     // Core
        new(760, 300, 480, 240, 160, 120, 800, 0, 0, 0, 0, 0, 1, 300, 260, 23),     // Civic
        new(360, 420, 480, 300, 120, 140, 350, 500, 0, 400, 0, 0, 2, 550, 380, 67), // Park
        new(360, 340, 500, 300, 110, 110, 600, 300, 0, 0, 0, 0, 2, 600, 420, 71),   // IndustryLight
        new(300, 340, 500, 320, 100, 110, 380, 250, 350, 0, 0, 0, 1, 780, 420, 83), // IndustryHeavy
        new(460, 420, 560, 340, 60, 100, 250, 900, 0, 0, 0, 0, 1, 700, 300, 89),    // Port
        new(300, 420, 520, 380, 80, 110, -400, 0, 900, 0, 0, 0, 1, 850, 300, 97)    // Quarry
    ];

    public static ZoneClassProfile For(Zone zone) => ByZone[(int)zone];

    public static readonly ZoneClassProfile Nature = ByZone[(int)Zone.Nature];
}
