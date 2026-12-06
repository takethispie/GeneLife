namespace Genelife.Map.Generation;

/// <summary>
/// P8 "finish" — the pinned final pass. It is the historical
/// <see cref="MapGenerator"/> classifier, moved behind
/// <see cref="IChunkPass"/> <b>without a single behavioural change</b>: the
/// walking skeleton landed the framework while the world stayed byte-identical,
/// and the golden digests that proved it (in the deleted
/// <c>MapGenerationGoldenTests</c> and <c>PassFrameworkTests</c>) went with the
/// map-generating unit tests, by owner decision — nothing pins this pass's output
/// bit-for-bit any more.
///
/// <para>
/// The single tile classifier. Terrain is land unless the tile is drawn by the
/// tiered road network, or is water, or falls on its region's lattice. The
/// historic carve order is preserved: water still beats the lattice (a water
/// tile on a road line stays water), but a stored SEGMENT beats water — a
/// segment tile over water is a <b>bridge</b>, which is how §6.3's "none across
/// water except at bridges" is expressed. The region lattice is the same
/// <c>RoadSpacing</c> grid the generator always used in the core and residential
/// bands, so a residential tile far from any segment classifies exactly as it
/// did before.
/// </para>
///
/// <para>
/// <b>Why this pass is the model for every later pass.</b> It is a pure function
/// of the coordinate and the world's geometry: no stream RNG, no iteration-order
/// dependence, no write outside its chunk. That is why the shuffle and
/// chunk-size independence tests pass on it, and it is the property every pass
/// that replaces part of it must keep.
/// </para>
/// </summary>
public sealed class TerrainClassifyPass : IChunkPass
{
    public PassId Id => PassIds.Finish;

    /// <summary>
    /// Version 1: the historical classifier, unchanged. Bump it when the
    /// classifier's output for the same inputs changes — never for a refactor
    /// that preserves output.
    /// </summary>
    public int Version => 1;

    /// <summary>Terrain is a per-tile predicate over world geometry; it reads no neighbouring tile.</summary>
    public int ReadRadius => 0;

    public LayerId Output => LayerIds.Tiles;

    /// <summary>
    /// Classifies one tile. <see cref="Apply"/> is this method over a chunk, and
    /// <see cref="MapGenerator"/>'s legacy dense plane is this method per tile — one
    /// implementation, so the classifier's chunked form and its world form cannot drift apart.
    /// </summary>
    public TileFlags Classify(PassContext context, TileCoord tile)
    {
        if (!context.Bounds.Contains(tile))
            return TileFlags.None;

        var network = context.Network;
        if (network is not null && network.IsSegmentRoad(tile.X, tile.Y))
            return TileFlags.Land | TileFlags.Road;

        if (context.Water.IsWater(tile))
            return TileFlags.Water;

        if (network is not null && network.IsLatticeRoad(tile.X, tile.Y))
            return TileFlags.Land | TileFlags.Road;

        return TileFlags.Land;
    }

    public void Apply(PassContext context, ChunkLayers layers)
    {
        var dst = layers.GetOrAdd(Output);

        for (var y = dst.Bounds.MinY; y <= dst.Bounds.MaxY; y++)
        {
            for (var x = dst.Bounds.MinX; x <= dst.Bounds.MaxX; x++)
                dst[x, y] = (byte)Classify(context, new TileCoord(x, y));
        }
    }
}