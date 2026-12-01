namespace Genelife.Map.Generation.Terrain;

/// <summary>
/// Tuning for the coarse terrain model (world-generation passes 1–5 of
/// <c>docs/research/world-generation/00-architecture.md</c> §3).
///
/// <para>
/// Every field is a knob a designer may move; nothing here is derived from the
/// current implementation. The defaults are the reconciled values from
/// <c>docs/research/world-generation/README.md</c> §4, re-anchored for the two
/// withdrawn rulings (no coasts; relief anchored on the map edge) that
/// <c>01-terrain-and-climate/README.md</c> and <c>README.md</c> §10.1 record.
/// </para>
/// </summary>
public sealed record TerrainOptions
{
    public static readonly TerrainOptions Default = new();

    /// <summary>Edge of one coarse scalar cell, in tiles. The study's "16 m/cell" grid (§3 of the README).</summary>
    public int CellTiles { get; init; } = 16;

    // ── Pass 1: macro landform (edge-anchored relief) ───────────────────────
    /// <summary>Relief amplitude at the map edge (the drainage outlet side), metres.</summary>
    public int ReliefMinMetres { get; init; } = 40;

    /// <summary>Relief amplitude at the highest anchored edge, metres.</summary>
    public int ReliefMaxMetres { get; init; } = 1800;

    /// <summary>
    /// Distance over which relief ramps from min to max, as a per-mille of the map's
    /// maximum distance-to-edge. 1000 = the whole map: a ramp that saturates early
    /// leaves a flat far quadrant that noise fills into one huge shallow basin.
    /// </summary>
    public int ReliefRampFractionPerMille { get; init; } = 1000;

    /// <summary>Reference distance used for the climate's continentality term, in tiles.</summary>
    public int ReliefRampTiles { get; init; } = 4000;

    /// <summary>Ground floor: no tile may sit below this, because the world is inland (no sea).</summary>
    public int FloorMetres { get; init; } = 10;

    /// <summary>Chance (per mille) that the world anchors relief on a second, adjacent high edge (a corner).</summary>
    public int TwoEdgeChancePerMille { get; init; } = 500;

    // ── Pass 2: elevation (noise wavelengths in tiles) ──────────────────────
    public int ContinentalWavelength { get; init; } = 12000;
    public int HillsWavelength { get; init; } = 1200;
    public int MountainWavelength { get; init; } = 6000;
    public int BeltWavelength { get; init; } = 9000;

    /// <summary>Warp displacement as a fraction of the base wavelength, per mille (the study's ~5%).</summary>
    public int WarpPerMille { get; init; } = 50;

    // ── Pass 3: hydrology ───────────────────────────────────────────────────
    /// <summary>
    /// Drainage area above which a cell is a river, in cells. The study's shipped
    /// default is 0.3 km² (1172 cells here); this extent's terrain is denser-draining,
    /// so the tuned value that reproduces the study's stated drainage density
    /// (300–900 headwaters per 1024 km²) is 4000 cells ≈ 1.02 km².
    /// </summary>
    public int MinRiverAreaCells { get; init; } = 4000;

    /// <summary>Lake depth threshold in decimetres: <c>filled − elevation ≥ this</c> is a lake, less is a marsh.</summary>
    public int LakeDepthDm { get; init; } = 20;

    /// <summary>How many of the largest depressions are made deliberately endorheic (closed basins).</summary>
    public int EndorheicBasins { get; init; } = 2;

    // ── Pass 4: climate ─────────────────────────────────────────────────────
    /// <summary>Sea-level mean temperature, tenths of a degree C (12.0–20.0 °C seeded within this base).</summary>
    public int BaseTemperatureDeciC { get; init; } = 150;

    /// <summary>Lapse rate, tenths of a degree per metre, scaled by 1000 (65 = 6.5 °C/km).</summary>
    public int LapsePerMille { get; init; } = 65;

    /// <summary>Regional gradient across the map, tenths of a degree (≤ 30 = 3 °C).</summary>
    public int RegionalGradientDeciC { get; init; } = 30;

    /// <summary>Continentality cooling amplitude, tenths of a degree.</summary>
    public int ContinentalityDeciC { get; init; } = 4;

    // ── Pass 5: natural cover resolved at a tile ────────────────────────────

    /// <summary>
    /// Amplitude of the natural-cover domain warp, in tiles: how far a band edge may be displaced
    /// from its straight contour. At 16 km, a few hundred tiles is a lobe the eye reads as an
    /// organic patch edge; a warp of the map size would merely tilt the bands.
    /// </summary>
    public int NaturalCoverWarpTiles { get; init; } = 700;

    /// <summary>Octaves of the natural-cover warp; two is a smooth lobe with a ragged edge.</summary>
    public int NaturalCoverNoiseOctaves { get; init; } = 2;

    /// <summary>Wavelength of the tile-scale raggedness added along a warped band edge, in tiles.</summary>
    public int NaturalCoverJitterWavelengthTiles { get; init; } = 90;

    /// <summary>
    /// Amplitude of the substrate (material) warp, in tiles. Smaller than the cover warp on purpose:
    /// a massif should keep its shape and only its edge should raggle.
    /// </summary>
    public int NaturalSubstrateWarpTiles { get; init; } = 300;

    /// <summary>
    /// Value jitter added on top of the warp, per mille of the <c>0..255</c> percentile range —
    /// tile-scale raggedness along the edge the warp already moved. The Whittaker bands are ~51
    /// percentile units wide, so ~30 (≈8 units) roughens an edge without punching holes inside a band.
    /// </summary>
    public int NaturalCoverJitterPerMille { get; init; } = 30;

    /// <summary>Moisture units carried by the wind at the map edge (arbitrary but fixed).</summary>
    public int MoistureBase { get; init; } = 1000;

    /// <summary>Precipitation floor/ceiling, mm/year — the study's physical output range.</summary>
    public int PrecipitationMinMm { get; init; } = 200;
    public int PrecipitationMaxMm { get; init; } = 3500;

    // ── Pass 5: biomes ──────────────────────────────────────────────────────
    /// <summary>Slope above which a tile is bare rock / cliff, as a percentage gradient (20 = 0.20 at the 16-tile grid).</summary>
    public int CliffSlopePercent { get; init; } = 20;

    /// <summary>Elevation above which a tile is alpine (above the treeline), decimetres (9500 = 950 m).</summary>
    public int AlpineElevationDm { get; init; } = 9500;

    /// <summary>Temperature below which snow lies, tenths of a degree C (−20 = −2 °C).</summary>
    public int SnowTemperatureDeciC { get; init; } = -20;

    /// <summary>Connected components of a land biome smaller than this per-mille of land are merged away (§8.3).</summary>
    public int MinBiomeComponentPerMille { get; init; } = 10;

    /// <summary>
    /// The land share, in per-mille, a biome must keep before the S8 merge will take its remaining
    /// components. §11 says no biome may be under 0.5 % of land; without this floor the merge can
    /// erase a real but fragmented biome (every one of its components below the component minimum),
    /// which is a worse outcome than leaving a little speckle.
    /// </summary>
    public int MinBiomeSharePerMille { get; init; } = 5;

    /// <summary>Passes of the 3×3 majority filter that cleans biome speckle (§8.4, S8 cleanup).</summary>
    public int BiomeMajorityPasses { get; init; } = 2;

    /// <summary>3×3 smoothing passes over temperature and precipitation before they are rank-normalised.</summary>
    public int ClimateSmoothPasses { get; init; } = 8;
}
