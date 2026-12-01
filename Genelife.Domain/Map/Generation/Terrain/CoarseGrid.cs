namespace Genelife.Map.Generation.Terrain;

/// <summary>
/// The coarse scalar grid a world's terrain fields live on: one cell per
/// <see cref="CellTiles"/> tiles (16 by default). This is the "resolution-independent"
/// tier of <c>docs/research/world-generation/00-architecture.md</c> §3 — passes 1–5
/// are solved here, once, and sampled per tile by the chunk tier.
///
/// <para>
/// The grid is anchored at the world origin: cell (0,0) covers tiles
/// <c>[0, CellTiles-1]</c>. A world centred on the origin therefore has negative
/// cell indices, so every lookup goes through <see cref="CellOfTile"/> and
/// <see cref="Index"/> rather than assuming a zero-based array.
/// </para>
/// </summary>
public sealed class CoarseGrid
{
    public CoarseGrid(MapBounds world, int cellTiles)
    {
        if (cellTiles <= 0)
            throw new ArgumentOutOfRangeException(nameof(cellTiles), cellTiles, "A coarse cell needs a positive tile edge.");

        CellTiles = cellTiles;
        World = world;
        MinCellX = FloorDiv(world.MinX, cellTiles);
        MinCellY = FloorDiv(world.MinY, cellTiles);
        Columns = FloorDiv(world.MaxX, cellTiles) - MinCellX + 1;
        Rows = FloorDiv(world.MaxY, cellTiles) - MinCellY + 1;
    }

    public MapBounds World { get; }

    public int CellTiles { get; }

    public int MinCellX { get; }
    public int MinCellY { get; }
    public int Columns { get; }
    public int Rows { get; }

    public int CellCount => Columns * Rows;

    /// <summary>The coarse cell containing a tile coordinate (floor division, so negatives are correct).</summary>
    public int CellOfTile(int tileX, int tileY)
    {
        var cx = FloorDiv(tileX, CellTiles);
        var cy = FloorDiv(tileY, CellTiles);
        return Index(cx, cy);
    }

    /// <summary>The cell (cx, cy) containing a tile coordinate.</summary>
    public (int X, int Y) CellCoordOfTile(int tileX, int tileY) =>
        (FloorDiv(tileX, CellTiles), FloorDiv(tileY, CellTiles));

    public int Index(int cellX, int cellY) => (cellY - MinCellY) * Columns + (cellX - MinCellX);

    public int CellXOf(int index) => MinCellX + index % Columns;

    public int CellYOf(int index) => MinCellY + index / Columns;

    /// <summary>The tile at a cell's centre — the coordinate the coarse fields are sampled at.</summary>
    public int CentreTileX(int cellX) => cellX * CellTiles + CellTiles / 2;

    public int CentreTileY(int cellY) => cellY * CellTiles + CellTiles / 2;

    public bool ContainsCell(int cellX, int cellY) =>
        cellX >= MinCellX && cellX < MinCellX + Columns &&
        cellY >= MinCellY && cellY < MinCellY + Rows;

    /// <summary>True for a cell on the grid's outer ring — the boundary priority-flood seeds from.</summary>
    public bool IsBoundaryCell(int cellX, int cellY) =>
        cellX == MinCellX || cellX == MinCellX + Columns - 1 ||
        cellY == MinCellY || cellY == MinCellY + Rows - 1;

    public static int FloorDiv(int value, int divisor)
    {
        var q = value / divisor;
        if (value % divisor != 0 && (value < 0) != (divisor < 0))
            q--;
        return q;
    }
}
