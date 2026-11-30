using Genelife.Map.Generation.Terrain;

namespace Genelife.Map.Generation.Settlement;

/// <summary>
/// The settlement layer of a world — the macro tier of
/// <c>docs/research/world-generation/02-settlements-and-zoning/README.md</c> §3,
/// solved once per world like the terrain model and sampled per tile by the chunk tier.
///
/// <para>
/// It holds the explicit <see cref="Settlement"/> list (world-generation pass 6, §12 step
/// A) plus the two derived fields every later pass reads: the per-coarse-cell
/// <see cref="SuitabilityPerMille"/> the sites were chosen from, and the
/// <see cref="WaterDistanceCells"/> field that gives the fresh-water and harbour terms a
/// number. Nothing here is per-tile storage.
/// </para>
/// </summary>
public sealed class SettlementSitingModel
{
    internal SettlementSitingModel(
        TerrainModel terrain,
        SettlementOptions options,
        Settlement[] settlements,
        int[] suitabilityPerMille,
        int[] waterDistanceCells,
        int bestScorePerMille)
    {
        Terrain = terrain;
        Options = options;
        Settlements = settlements;
        SuitabilityPerMille = suitabilityPerMille;
        WaterDistanceCells = waterDistanceCells;
        BestScorePerMille = bestScorePerMille;
    }

    public TerrainModel Terrain { get; }
    public SettlementOptions Options { get; }

    /// <summary>The accepted settlements, in placement order: highest rank first (§3.2).</summary>
    public Settlement[] Settlements { get; }

    /// <summary>The siting score per coarse cell, per mille of the term sum — the ranking the greedy walk consumes.</summary>
    public int[] SuitabilityPerMille { get; }

    /// <summary>Distance from each coarse cell to the nearest water cell, in coarse cells (0 on water).</summary>
    public int[] WaterDistanceCells { get; }

    /// <summary>The best siting score on the map, per mille.</summary>
    public int BestScorePerMille { get; }

    /// <summary>Fresh water is the source of every settlement in a coastless world (§10.1).</summary>
    public int WaterDistanceTilesAt(int tileX, int tileY) =>
        WaterDistanceCells[Terrain.Grid.CellOfTile(tileX, tileY)] * Terrain.Grid.CellTiles;

    /// <summary>The coarse cell's siting score, per mille.</summary>
    public int SuitabilityAt(int tileX, int tileY) =>
        SuitabilityPerMille[Terrain.Grid.CellOfTile(tileX, tileY)];

    /// <summary>True when any settlement's built-up disc contains the tile (rough test, §3.2 belt).</summary>
    public bool InsideAnyFootprint(int tileX, int tileY, int slackTiles = 0)
    {
        foreach (var s in Settlements)
        {
            var dx = (long)tileX - s.X;
            var dy = (long)tileY - s.Y;
            var reach = s.Radius + slackTiles;
            if (dx * dx + dy * dy <= (long)reach * reach)
                return true;
        }

        return false;
    }
}
