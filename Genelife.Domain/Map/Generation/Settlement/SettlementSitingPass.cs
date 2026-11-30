namespace Genelife.Map.Generation.Settlement;

/// <summary>
/// P6 "settlement siting" — the chunk-tier pass that materialises the world-scale
/// <see cref="SettlementSitingModel"/> as a per-tile layer: each tile carries the index+1 of the
/// settlement whose built-up disc contains it, or 0 for open country.
///
/// <para>
/// The siting solve itself (scoring, greedy ranked placement, footprint descriptors) runs once in
/// <see cref="SettlementSitingBuilder"/>; this pass is the sampling step, exactly as
/// <c>TerrainSamplePass</c> samples the coarse terrain model. It reads only the immutable model and the
/// tile's own coordinate, so its output cannot depend on chunk size or chunk order.
/// </para>
/// </summary>
public sealed class SettlementSitingPass : IChunkPass
{
    public PassId Id => PassIds.SettlementSiting;

    public int Version => 1;

    public int ReadRadius => 0;

    public LayerId Output => LayerIds.SettlementId;

    public void Apply(PassContext context, ChunkLayers layers)
    {
        var siting = context.Settlements ?? throw new InvalidOperationException(
            "SettlementSitingPass needs a settlement context; build one with PassContext.ForZonedWorld.");

        var dst = layers.GetOrAdd(Output);
        var settlements = siting.Settlements;

        for (var y = dst.Bounds.MinY; y <= dst.Bounds.MaxY; y++)
        {
            for (var x = dst.Bounds.MinX; x <= dst.Bounds.MaxX; x++)
                dst[x, y] = SettlementOf(settlements, x, y);
        }
    }

    /// <summary>
    /// The id of the settlement whose disc contains a tile. When discs overlap (they should not, by the
    /// §3.2 separation belt) the higher-ranked one wins, so a boundary tile belongs to the town rather
    /// than the hamlet inside its fringe.
    /// </summary>
    internal static byte SettlementOf(Settlement[] settlements, int x, int y)
    {
        var best = 0;
        var bestRank = -1;
        var bestDistance = long.MaxValue;

        for (var i = 0; i < settlements.Length && i < 254; i++)
        {
            var s = settlements[i];
            var dx = (long)x - s.X;
            var dy = (long)y - s.Y;
            var dist2 = dx * dx + dy * dy;
            var r = (long)s.Radius;
            if (dist2 > r * r)
                continue;

            var rank = (int)s.Rank;
            if (rank > bestRank || (rank == bestRank && dist2 < bestDistance))
            {
                bestRank = rank;
                bestDistance = dist2;
                best = i + 1;
            }
        }

        return (byte)best;
    }
}
