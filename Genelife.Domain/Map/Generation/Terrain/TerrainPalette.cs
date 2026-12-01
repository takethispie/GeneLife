namespace Genelife.Map.Generation.Terrain;

/// <summary>
/// The terrain palette: biome → render colour, taken verbatim from
/// <c>01-terrain-and-climate/README.md</c> §8.1, plus the two credibility checks
/// §11 states (<c>ΔE₇₆ ≥ 10</c> between any two classes; <c>water L* &lt; 45</c> with
/// water darker than the §8.4 shore band it meets — the row was amended 2026-11-30,
/// PO ruling t_a4781f81 point 1).
///
/// <para>
/// The palette is <b>not</b> this card's deliverable — card 6/6 owns land-use
/// colouring and may replace it. It is carried here so the §11 criteria that name
/// it can be measured alongside the terrain fields, and because the colour table is
/// the same table the terrain's material mapping needs. One tile is one colour and
/// there is no colour budget (PO ruling 2026-11-30): several biomes deliberately
/// share a role, and that many-to-one is a design choice, not a cap.
/// </para>
/// </summary>
public static class TerrainPalette
{
    /// <summary>One palette role: its sRGB hex and its CIELAB coordinates (§8.1).</summary>
    public readonly record struct Role(string Name, string Hex, double L, double A, double B);

    public static readonly Role WaterDeep = new("water_deep", "#0C2A3E", 15.9, -3.1, -15.9);
    public static readonly Role WaterMid = new("water_mid", "#00476A", 28.2, -5.2, -25.7);
    public static readonly Role WaterShallow = new("water_shallow", "#00668A", 40.1, -11.3, -26.9);
    public static readonly Role Marsh = new("marsh", "#3E5C5D", 36.9, -10.7, -4.1);
    public static readonly Role Forest = new("forest", "#465835", 35.1, -14.1, 18.1);
    public static readonly Role Grass = new("grass", "#677843", 47.9, -15.7, 27.0);
    public static readonly Role Meadow = new("meadow", "#7F9050", 57.1, -16.9, 31.9);
    public static readonly Role DryGrass = new("dry_grass", "#ADA167", 66.0, -4.2, 31.8);
    public static readonly Role Steppe = new("steppe", "#CCAF82", 73.0, 4.1, 27.0);
    public static readonly Role Desert = new("desert", "#ECBE8B", 79.9, 9.9, 32.0);
    public static readonly Role Sand = new("sand", "#F0DAB7", 88.0, 2.3, 20.0);
    public static readonly Role Rock = new("rock", "#888683", 56.0, 0.2, 1.9);
    public static readonly Role Scree = new("scree", "#ABA8A3", 69.0, 0.2, 2.9);
    public static readonly Role Snow = new("snow", "#F3F4F5", 96.1, -0.1, -0.6);
    public static readonly Role Mud = new("mud", "#67493C", 33.9, 10.9, 12.8);

    /// <summary>Every role, in the order §8.1 lists them (top = dark water to bottom = mud).</summary>
    public static readonly Role[] All =
    [
        WaterDeep, WaterMid, WaterShallow, Marsh, Forest, Grass, Meadow,
        DryGrass, Steppe, Desert, Sand, Rock, Scree, Snow, Mud
    ];

    /// <summary>The role a biome renders as. Many-to-one by design (§7.3).</summary>
    public static Role RoleFor(BiomeId biome) => biome switch
    {
        BiomeId.Lake => WaterMid,
        BiomeId.River => WaterShallow,
        BiomeId.Marsh => Marsh,
        BiomeId.Alpine => Scree,
        BiomeId.Cliff => Rock,
        BiomeId.Tundra => DryGrass,
        BiomeId.BorealForest => Forest,
        BiomeId.TemperateForest => Forest,
        BiomeId.Grassland => Grass,
        BiomeId.DryGrass => DryGrass,
        BiomeId.Steppe => Steppe,
        BiomeId.Shrubland => DryGrass,
        BiomeId.Desert => Desert,
        BiomeId.Savanna => Meadow,
        _ => Grass
    };

    /// <summary>CIELAB ΔE₇₆ between two roles.</summary>
    public static double DeltaE(Role a, Role b)
    {
        var dl = a.L - b.L;
        var da = a.A - b.A;
        var db = a.B - b.B;
        return Math.Sqrt(dl * dl + da * da + db * db);
    }

    /// <summary>The smallest ΔE₇₆ over every unordered pair of roles — the §11 palette floor.</summary>
    public static double MinPairwiseDeltaE(out Role a, out Role b)
    {
        var min = double.MaxValue;
        a = All[0];
        b = All[1];

        for (var i = 0; i < All.Length; i++)
        {
            for (var j = i + 1; j < All.Length; j++)
            {
                var d = DeltaE(All[i], All[j]);
                if (d < min)
                {
                    min = d;
                    a = All[i];
                    b = All[j];
                }
            }
        }

        return min;
    }

    /// <summary>
    /// The palette's greyscale separation: the lightest water role and the darkest
    /// land role. The §11 check (amended 2026-11-30, PO ruling t_a4781f81 point 1)
    /// is <c>water L* &lt; 45</c> plus water darker than the §8.4 shore band it meets;
    /// the old <c>land L* &gt; 45</c> half was dropped as unsatisfiable (§8.2's ground
    /// band is 35–88). §8.2's per-contact form is the render gate's, not this tier's.
    /// </summary>
    public static (double LightestWaterL, double DarkestLandL) Greyscale(out Role lightestWater, out Role darkestLand)
    {
        Role[] water = [WaterDeep, WaterMid, WaterShallow, Marsh];
        Role[] land = [Forest, Grass, Meadow, DryGrass, Steppe, Desert, Sand, Rock, Scree, Snow, Mud];

        lightestWater = water[0];
        foreach (var role in water)
            if (role.L > lightestWater.L)
                lightestWater = role;

        darkestLand = land[0];
        foreach (var role in land)
            if (role.L < darkestLand.L)
                darkestLand = role;

        return (lightestWater.L, darkestLand.L);
    }
}
