namespace Genelife.Map.Generation.Terrain;

/// <summary>The hydrological class of a coarse cell.</summary>
public enum WaterClass : byte
{
    Dry = 0,
    River = 1,
    Lake = 2,
    Marsh = 3
}

/// <summary>
/// The substrate a tile sits on — the material overlay of
/// <c>01-terrain-and-climate/README.md</c> §6.3/§8.3. Snow is a material, never a
/// biome, so a snowy peak keeps its underlying biome.
/// </summary>
public enum MaterialId : byte
{
    Soil = 0,
    Rock = 1,
    Sand = 2,
    Mud = 3,
    Snow = 4,
    Scree = 5
}

/// <summary>
/// The coarse terrain model produced by world-generation passes 1–5
/// (<c>docs/research/world-generation/00-architecture.md</c> §3): macro landform,
/// elevation, hydrology, climate and biomes, one value per <see cref="CoarseGrid"/>
/// cell.
///
/// <para>
/// This is the "Tier G" artefact — solved once per world, small (a few MB at the
/// product extent), inspectable and diffable. The chunk tier samples it per tile;
/// it is never stored as a dense per-tile array.
/// </para>
/// </summary>
public sealed class TerrainModel
{
    internal TerrainModel(CoarseGrid grid, TerrainOptions options, ulong seed, EdgeAnchor anchors)
    {
        Grid = grid;
        Options = options;
        Seed = seed;
        Anchors = anchors;

        var n = grid.CellCount;
        ReliefMetres = new short[n];
        EdgeDistanceTiles = new int[n];
        ElevationDm = new short[n];
        FilledDm = new short[n];
        SlopePercent = new byte[n];
        FlowAccumulation = new int[n];
        Downstream = new int[n];
        PopOrder = new int[n];
        Water = new WaterClass[n];
        LakeId = new int[n];
        RiverWidthTiles = new ushort[n];
        TemperatureDeciC = new short[n];
        PrecipitationMm = new ushort[n];
        TemperaturePercentile = new byte[n];
        PrecipitationPercentile = new byte[n];
        Biome = new byte[n];
        Material = new byte[n];
    }

    public CoarseGrid Grid { get; }
    public TerrainOptions Options { get; }
    public ulong Seed { get; }

    /// <summary>Which map edges relief is anchored on (pass 1) — the drainage orientation.</summary>
    public EdgeAnchor Anchors { get; }

    // Pass 1 — macro landform.
    public short[] ReliefMetres { get; }
    public int[] EdgeDistanceTiles { get; }

    // Pass 2 — elevation.
    public short[] ElevationDm { get; }
    public byte[] SlopePercent { get; }

    // Pass 3 — hydrology.
    public short[] FilledDm { get; }
    public int[] FlowAccumulation { get; }
    public int[] Downstream { get; }
    public int[] PopOrder { get; }
    public WaterClass[] Water { get; }
    public int[] LakeId { get; }
    public ushort[] RiverWidthTiles { get; }

    // Pass 4 — climate.
    public short[] TemperatureDeciC { get; }
    public ushort[] PrecipitationMm { get; }

    // Pass 5 — biomes and material.
    public byte[] Biome { get; }
    public byte[] Material { get; }

    /// <summary>
    /// Pass 4's rank-normalised climate, per coarse cell (<c>[0, 255]</c>, ranked over land
    /// cells only — the study's §7.1 step that keeps biome proportions stable across seeds).
    /// Kept because <see cref="NaturalCoverAt"/> resolves the same classification at a tile,
    /// and a percentile is what the Whittaker table consumes.
    /// </summary>
    internal byte[] TemperaturePercentile { get; }
    internal byte[] PrecipitationPercentile { get; }

    /// <summary>
    /// The declared land biomes the §8.3 cleanup merged away: present immediately after
    /// classification, absent after <c>CleanupBiomes</c> folded their land into a neighbour.
    /// Recorded so the report can name them — each one reads 0 % of land and would otherwise
    /// trip §11's "none &lt; 0.5 %" row on a world that behaved exactly as designed.
    /// </summary>
    public int[] MergedAwayBiomeIds { get; internal set; } = [];

    /// <summary>Lakes that are deliberately closed basins (no outlet to the map edge).</summary>
    public int[] EndorheicLakes { get; internal set; } = [];

    // ── Per-tile sampling (Tier C reads these; no per-tile storage) ──────────

    /// <summary>Bilinearly sampled elevation at a tile, in decimetres. This is the field card 5 rasterises.</summary>
    public short ElevationDmAt(int tileX, int tileY) =>
        (short)Math.Round(SampleBilinear(ElevationDm, tileX, tileY));

    public short TemperatureDeciCAt(int tileX, int tileY) =>
        (short)Math.Round(SampleBilinear(TemperatureDeciC, tileX, tileY));

    public ushort PrecipitationMmAt(int tileX, int tileY) =>
        (ushort)Math.Clamp(Math.Round(SampleBilinear(PrecipitationMm, tileX, tileY)), 0, ushort.MaxValue);

    /// <summary>The nearest coarse cell's biome — the region map, not a per-tile cover; use <see cref="NaturalCoverAt"/> for a tile's ground.</summary>
    public BiomeId BiomeAt(int tileX, int tileY) =>
        (BiomeId)Biome[Grid.CellOfTile(tileX, tileY)];

    /// <summary>
    /// The natural cover <b>at a tile</b>: the same Whittaker classification as the region map
    /// (<see cref="BiomeAt"/>), but resolved from the climate sampled at the tile instead of from
    /// the coarse cell, through a domain warp that gives a band edge an organic contour.
    ///
    /// <para>
    /// This exists because the region map cannot colour individual tiles: pass 4 builds temperature
    /// as a <i>linear</i> ramp along one cardinal axis (base + regional gradient + lapse +
    /// continentality, no noise term), so its rank-normalised percentile is a linear function of
    /// position and every Whittaker band edge is a straight line across the whole map. Sampling that
    /// at 16-tile cells keeps the edges straight, so a ground colour read from it reads as huge
    /// axis-aligned rectangles no matter how finely the land-use field itself varies.
    /// </para>
    ///
    /// <para>
    /// The edge is moved, not the climate: the sample point is displaced by a correlated vector
    /// (a domain warp, the same trick <c>LandUseModel</c> uses on settlement kernels) rather than the
    /// percentile being perturbed, so the band areas — and therefore the biome and palette shares —
    /// are preserved while the boundary follows the warp's contour. A small value jitter on top
    /// roughens the edge at tile scale. Every term is a pure function of <c>(seed, x, y)</c>, so the
    /// cover stays deterministic and chunk-order independent.
    /// </para>
    ///
    /// <para>
    /// Water, marsh, cliff and alpine stay the region map's decisions: they are landform features
    /// (a river is a line, a massif is a region) and the region map has already merged the small
    /// fragments away, which is what the material overlay was derived from.
    /// </para>
    /// </summary>
    public BiomeId NaturalCoverAt(int tileX, int tileY)
    {
        // Water bodies are cell data and a river is a line, not a contour: keep the region map's
        // answer. Cliff and alpine are deliberately NOT special-cased here — their family comes from
        // the (warped) substrate, because the alpine/snow thresholds sit on pass 1's linear relief
        // ramp and would otherwise hand back a straight contour again.
        switch (BiomeAt(tileX, tileY))
        {
            case BiomeId.Lake or BiomeId.River or BiomeId.Marsh:
                return BiomeAt(tileX, tileY);
        }

        var warpX = (NaturalCoverNoise(tileX, tileY, 0x51E0, Options.NaturalCoverWarpTiles) - 0.5) * 2.0 * Options.NaturalCoverWarpTiles;
        var warpY = (NaturalCoverNoise(tileX, tileY, 0x51E1, Options.NaturalCoverWarpTiles) - 0.5) * 2.0 * Options.NaturalCoverWarpTiles;
        var sampleX = (int)Math.Round(tileX + warpX);
        var sampleY = (int)Math.Round(tileY + warpY);

        var raggedness = Options.NaturalCoverJitterWavelengthTiles;
        var amplitude = Options.NaturalCoverJitterPerMille * 255.0 / 1000.0;
        var temperature = SampleBilinear(TemperaturePercentile, sampleX, sampleY)
                        + (NaturalCoverNoise(tileX, tileY, 0x51E2, raggedness) - 0.5) * 2.0 * amplitude;
        var precipitation = SampleBilinear(PrecipitationPercentile, sampleX, sampleY)
                          + (NaturalCoverNoise(tileX, tileY, 0x51E3, raggedness) - 0.5) * 2.0 * amplitude;

        return Whittaker(ToPercentile(temperature), ToPercentile(precipitation));
    }

    /// <summary>
    /// The Whittaker grid (pass 5): the (cold→hot, arid→wet) percentile pair a land tile's biome
    /// falls in. Shared with the region map so a tile and its region can never disagree about the
    /// table, only about which cell of it they land in.
    /// </summary>
    internal static BiomeId Whittaker(byte temperaturePct, byte precipitationPct)
    {
        var t = temperaturePct * 5 / 256; // 0..4 cold→hot
        var p = precipitationPct * 5 / 256; // 0..4 arid→wet

        return (t, p) switch
        {
            (0, _) => BiomeId.Tundra,
            (1, 0) => BiomeId.Steppe,
            (1, 1) => BiomeId.DryGrass,
            (1, _) => BiomeId.BorealForest,
            (2, 0) => BiomeId.Steppe,
            (2, 1) => BiomeId.DryGrass,
            (2, 2) => BiomeId.Grassland,
            (2, _) => BiomeId.TemperateForest,
            (3, 0) => BiomeId.Desert,
            (3, 1) => BiomeId.Steppe,
            (3, 2) => BiomeId.Grassland,
            (3, _) => BiomeId.TemperateForest,
            (4, 0) => BiomeId.Desert,
            (4, 1) => BiomeId.Shrubland,
            (4, 2) => BiomeId.Savanna,
            (4, _) => BiomeId.Savanna,
            _ => BiomeId.Grassland
        };
    }

    /// <summary>The natural-cover noise, 0..1, at a given wavelength — one channel per warp axis.</summary>
    private double NaturalCoverNoise(int tileX, int tileY, uint channel, int wavelength)
    {
        wavelength = Math.Max(1, wavelength);
        return FixedNoise.Fbm(
            Seed,
            channel,
            FixedNoise.ToNormalized(tileX, wavelength),
            FixedNoise.ToNormalized(tileY, wavelength),
            Options.NaturalCoverNoiseOctaves) / (double)FixedNoise.One;
    }

    private static byte ToPercentile(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);

    public WaterClass WaterAt(int tileX, int tileY) =>
        Water[Grid.CellOfTile(tileX, tileY)];

    public MaterialId MaterialAt(int tileX, int tileY) =>
        (MaterialId)Material[Grid.CellOfTile(tileX, tileY)];

    /// <summary>
    /// The substrate <b>at a tile</b>: <see cref="MaterialAt"/> sampled through the same kind of
    /// domain warp as <see cref="NaturalCoverAt"/>. Pass 1's relief is a ramp from the anchored map
    /// edge, so a threshold on it (the alpine line, the snow line) is a straight contour parallel to
    /// that edge — and the material is derived from exactly those thresholds. Warping the sample
    /// point is what turns a massif's straight cut into a ragged outcrop edge without moving where
    /// the massif is.
    /// </summary>
    public MaterialId NaturalSubstrateAt(int tileX, int tileY)
    {
        var warp = Options.NaturalSubstrateWarpTiles;
        if (warp <= 0)
            return MaterialAt(tileX, tileY);

        var warpX = (NaturalCoverNoise(tileX, tileY, 0x51E4, warp) - 0.5) * 2.0 * warp;
        var warpY = (NaturalCoverNoise(tileX, tileY, 0x51E5, warp) - 0.5) * 2.0 * warp;
        var world = Grid.World;
        return MaterialAt(
            Math.Clamp((int)Math.Round(tileX + warpX), world.MinX, world.MaxX),
            Math.Clamp((int)Math.Round(tileY + warpY), world.MinY, world.MaxY));
    }

    /// <summary>True when the tile's coarse cell is a river, lake or marsh.</summary>
    public bool IsWaterAt(int tileX, int tileY) => WaterAt(tileX, tileY) != WaterClass.Dry;

    /// <summary>
    /// Bilinear reconstruction of a field defined at cell centres. A tile maps to
    /// the continuous cell coordinate <c>(tile − CellTiles/2) / CellTiles</c>, so a
    /// cell's centre tile maps exactly to that cell. Edges clamp.
    /// </summary>
    private double SampleBilinear(short[] field, int tileX, int tileY)
    {
        var (c0x, c1x, tx) = Interp(Grid.Columns, Grid.MinCellX, tileX);
        var (c0y, c1y, ty) = Interp(Grid.Rows, Grid.MinCellY, tileY);

        var v00 = field[c0y * Grid.Columns + c0x];
        var v10 = field[c0y * Grid.Columns + c1x];
        var v01 = field[c1y * Grid.Columns + c0x];
        var v11 = field[c1y * Grid.Columns + c1x];

        var top = v00 + (v10 - v00) * tx;
        var bottom = v01 + (v11 - v01) * tx;
        return top + (bottom - top) * ty;
    }

    private double SampleBilinear(ushort[] field, int tileX, int tileY)
    {
        var (c0x, c1x, tx) = Interp(Grid.Columns, Grid.MinCellX, tileX);
        var (c0y, c1y, ty) = Interp(Grid.Rows, Grid.MinCellY, tileY);

        var v00 = field[c0y * Grid.Columns + c0x];
        var v10 = field[c0y * Grid.Columns + c1x];
        var v01 = field[c1y * Grid.Columns + c0x];
        var v11 = field[c1y * Grid.Columns + c1x];

        var top = v00 + (v10 - v00) * tx;
        var bottom = v01 + (v11 - v01) * tx;
        return top + (bottom - top) * ty;
    }

    /// <summary>The same reconstruction for a per-cell percentile (<see cref="TemperaturePercentile"/>).</summary>
    private double SampleBilinear(byte[] field, int tileX, int tileY)
    {
        var (c0x, c1x, tx) = Interp(Grid.Columns, Grid.MinCellX, tileX);
        var (c0y, c1y, ty) = Interp(Grid.Rows, Grid.MinCellY, tileY);

        var v00 = field[c0y * Grid.Columns + c0x];
        var v10 = field[c0y * Grid.Columns + c1x];
        var v01 = field[c1y * Grid.Columns + c0x];
        var v11 = field[c1y * Grid.Columns + c1x];

        var top = v00 + (v10 - v00) * tx;
        var bottom = v01 + (v11 - v01) * tx;
        return top + (bottom - top) * ty;
    }

    private (int Low, int High, double T) Interp(int count, int minCell, int tile)
    {
        var f = (tile - Grid.CellTiles / 2.0) / Grid.CellTiles;
        var c0 = (int)Math.Floor(f);
        var t = f - c0;
        var local0 = c0 - minCell;
        var local1 = local0 + 1;

        if (local0 < 0)
            return (0, 0, 0d);
        if (local1 >= count)
            return (count - 1, count - 1, 0d);

        return (local0, local1, t);
    }
}

/// <summary>Which map edges relief is anchored on. The opposite edges are the low, drainage-outlet sides.</summary>
public readonly record struct EdgeAnchor(bool North, bool South, bool East, bool West)
{
    public bool IsHigh(int edgeX, int edgeY, int minX, int minY, int maxX, int maxY) =>
        (North && edgeY == maxY) || (South && edgeY == minY) ||
        (East && edgeX == maxX) || (West && edgeX == minX);

    public override string ToString()
    {
        var parts = new List<string>(2);
        if (North) parts.Add("N");
        if (South) parts.Add("S");
        if (East) parts.Add("E");
        if (West) parts.Add("W");
        return string.Join("+", parts);
    }
}
