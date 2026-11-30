namespace Genelife.Map.Generation.Terrain;

/// <summary>
/// The terrain model's simulation biome for a tile. Two ids per tile are the
/// study's split (<c>01-terrain-and-climate/README.md</c> §7.3): this is the
/// <b>simulation</b> vocabulary (drives flora, fauna, crops, comfort); the render
/// colour is a separate many-to-one mapping (see <see cref="TerrainPalette"/>).
///
/// <para>
/// Water classes (lake, river, marsh) are biomes here because the simulation
/// cares about them, but the "no biome above 35 % of land" credibility check
/// (<c>01</c> §11) is measured over <b>land</b> biomes only — a river is not land.
/// Snow is deliberately <b>not</b> a biome: §8.3 makes it a material overlay so it
/// does not force a snowy variant of every alpine biome. Riparian is likewise not a
/// coarse biome: §7.2's rule is "within 2 tiles of a river", which at a 16-tile
/// cell is sub-cell, so it is a per-tile material the rasteriser (pass 9) applies,
/// not a coarse classification.
/// </para>
/// </summary>
public enum BiomeId : byte
{
    None = 0,

    // Water and wetland (hydrology, pass 3)
    Lake = 1,
    River = 2,
    Marsh = 3,

    // Terrain overrides (pass 5)
    Alpine = 4,
    Cliff = 5,

    // Whittaker climate grid (pass 5)
    Tundra = 6,
    BorealForest = 7,
    TemperateForest = 8,
    Grassland = 9,
    DryGrass = 10,
    Steppe = 11,
    Shrubland = 12,
    Desert = 13,
    Savanna = 14
}

/// <summary>Helpers over <see cref="BiomeId"/>.</summary>
public static class BiomeIds
{
    /// <summary>Every land biome the coarse classifier can produce, in ascending order.</summary>
    public static readonly BiomeId[] Land =
    [
        BiomeId.Alpine, BiomeId.Cliff,
        BiomeId.Tundra, BiomeId.BorealForest, BiomeId.TemperateForest,
        BiomeId.Grassland, BiomeId.DryGrass, BiomeId.Steppe,
        BiomeId.Shrubland, BiomeId.Desert, BiomeId.Savanna
    ];

    /// <summary>Every water biome, in ascending order.</summary>
    public static readonly BiomeId[] Water = [BiomeId.Lake, BiomeId.River, BiomeId.Marsh];

    /// <summary>Every biome id, in ascending order (iteration is over this array, never a dictionary).</summary>
    public static readonly BiomeId[] All = [.. Water, .. Land];

    /// <summary>True for a water or wetland biome — excluded from the "land biome area" check.</summary>
    public static bool IsWater(BiomeId biome) =>
        biome is BiomeId.Lake or BiomeId.River or BiomeId.Marsh;

    public static string Name(BiomeId biome) => biome.ToString();
}
