namespace Genelife.Map.Store;

/// <summary>
/// The address of one chunk in the world's chunk grid.
///
/// <para>
/// <c>cx</c>/<c>cy</c> are chunk coordinates relative to the world's <b>min corner</b>
/// (<c>MapOptions.Bounds.MinX/MinY</c>), exactly as <c>MapChunkProtocol.TileToChunk</c> defines
/// them, so a chunk key never carries a tile coordinate and never depends on the world's size.
/// Growing the world adds keys; it never renumbers one (<c>docs/research/grid-map-mutation.md</c>
/// §3, §9).
/// </para>
///
/// <para>
/// A record struct so it is a usable dictionary key and carries no allocation in the journal's
/// hot path.
/// </para>
/// </summary>
public readonly record struct ChunkKey(int Cx, int Cy)
{
    public override string ToString() => $"({Cx},{Cy})";
}
