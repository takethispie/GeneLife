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

    /// <summary>The nearest coarse cell's biome — the per-tile classification card 5 will refine to a bilinear edge.</summary>
    public BiomeId BiomeAt(int tileX, int tileY) =>
        (BiomeId)Biome[Grid.CellOfTile(tileX, tileY)];

    public WaterClass WaterAt(int tileX, int tileY) =>
        Water[Grid.CellOfTile(tileX, tileY)];

    public MaterialId MaterialAt(int tileX, int tileY) =>
        (MaterialId)Material[Grid.CellOfTile(tileX, tileY)];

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
