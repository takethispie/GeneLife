namespace Genelife.Map.Generation;

/// <summary>
/// The identity of one pass in the world-generation pipeline.
///
/// <para>
/// A <see cref="PassId"/> is ordered and part of the pass DAG contract: passes
/// execute in strictly ascending id order, so a dependency is always a lower id
/// and an order can never be ambiguous. It is also the salt half of the
/// positional hash (<see cref="WorldRandom.Positional"/>) and, once a pass is
/// cached, part of the cache key — see
/// <c>docs/research/world-generation/04-minecraft-style-pipeline/README.md</c>
/// §3.2 and §7.1.
/// </para>
/// </summary>
public readonly record struct PassId(byte Value)
{
    public override string ToString() => $"P{Value}";
}

/// <summary>
/// The identity of one per-tile data layer produced by a pass (for example the
/// final composite tiles, or a later pass's ground material). Bounded to a byte
/// so a layer id can never be confused with a tile value.
/// </summary>
public readonly record struct LayerId(byte Value)
{
    public override string ToString() => $"L{Value}";
}

/// <summary>
/// The pass ids this codebase assigns. The list is deliberately short today:
/// the walking skeleton pins the <b>existing</b> classifier as the final pass,
/// and later cards insert lower ids in front of it.
/// </summary>
public static class PassIds
{
    /// <summary>
    /// P1 "terrain sample": the chunk-tier pass that samples the coarse terrain model
    /// (world-generation passes 1–5) to a per-tile layer. It reads no neighbouring
    /// tile, so it is the pass the determinism harness exercises for the terrain work.
    /// </summary>
    public static readonly PassId TerrainSample = new(1);

    /// <summary>
    /// P6 "settlement siting": the chunk-tier pass that materialises the world-scale settlement model
    /// (world-generation pass 6, §12 step A) as a per-tile membership layer.
    /// </summary>
    public static readonly PassId SettlementSiting = new(6);

    /// <summary>
    /// P7 "land use": the chunk-tier pass that samples the world-scale land-use model — the argmax of
    /// the independent per-class score fields (world-generation pass 7, §12 steps E–G).
    /// </summary>
    public static readonly PassId LandUse = new(7);

    /// <summary>
    /// P8 "road network": the chunk-tier pass that samples the world-scale road model (world-generation
    /// pass 8, <c>03-roads-rectilinear</c>) as a per-tile road-class layer. It runs after land use (P7)
    /// because the network grows over the density field, and before the final composite.
    /// </summary>
    public static readonly PassId RoadNetwork = new(8);

    /// <summary>
    /// P9 "rasterise + dress": the per-tile pass that stamps the smoothed river
    /// banks and dresses the tile grid (biome, elevation, moisture, land use,
    /// slope, material and variant).
    /// </summary>
    public static readonly PassId Raster = new(9);

    /// <summary>
    /// P10 "finish": the composite pass that decides a tile's final
    /// <see cref="TileFlags"/>. It stays the FINAL pass (highest id); later world-generation cards
    /// insert lower ids in front of it. Today it is the historical classifier unchanged — see
    /// <see cref="TerrainClassifyPass"/>.
    ///
    /// <para>
    /// Renumbered 8 → 9 when pass 8 (roads) landed and 9 → 10 when pass 9 (rasterise + dress) landed,
    /// so the pipeline's ids read as the architecture's nine passes and the classifier stays last. It is
    /// not a positional-hash salt in the product path (the classifier is a pure function of the
    /// coordinate, water and the legacy network), so these renumberings move no golden digest.
    /// </para>
    /// </summary>
    public static readonly PassId Finish = new(10);
}

/// <summary>The layer ids this codebase assigns.</summary>
public static class LayerIds
{
    /// <summary>The final composite tile layer — the one the client contract serves.</summary>
    public static readonly LayerId Tiles = new(1);

    /// <summary>The per-tile terrain biome sampled from the coarse model (world-generation pass 1–5 output).</summary>
    public static readonly LayerId TerrainBiome = new(2);

    /// <summary>The per-tile settlement membership (world-generation pass 6 output): index+1, or 0 for open country.</summary>
    public static readonly LayerId SettlementId = new(3);

    /// <summary>The per-tile land-use class (world-generation pass 7 output) — the shipped zone map.</summary>
    public static readonly LayerId Zone = new(4);

    /// <summary>The per-tile road class (world-generation pass 8 output): <c>RoadClass+1</c>, or 0 for non-road.</summary>
    public static readonly LayerId Road = new(5);

    /// <summary>The composite tile layer produced by the rasteriser and dressing pass (world-generation pass 9).</summary>
    public static readonly LayerId RasterTiles = new(6);
}