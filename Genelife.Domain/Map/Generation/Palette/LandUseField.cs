using Genelife.Map.Generation.Terrain;
using Genelife.Map.Generation.Zoning;

namespace Genelife.Map.Generation.Palette;

/// <summary>
/// The per-tile land use of a generated world, read as the generator's OWN palette
/// fill.
///
/// <para>
/// The wire carries a tile's <c>TileFlags</c> (land/road/water) and the overview a
/// built-density class, but neither is a <b>land-use</b> class — the thing the
/// visual target's ~50-fill ground is coloured by. This type is the generator-side
/// bridge: it exposes a tile's land-use zone (world-generation pass 7) and its
/// natural cover (the terrain model's biome and material) and combines them through
/// <see cref="LandUsePalette"/> into the one fill that tile is drawn with, so the
/// server can publish a per-cell land-use index without re-deriving the palette on
/// the wire.
/// </para>
///
/// <para>
/// It is a thin, immutable view over the world's own model — it holds no per-tile
/// storage of its own, and every read is <c>O(1)</c>. It is deliberately the same
/// <see cref="LandUsePalette.FillAt"/> the measurement harness and the eventual
/// per-tile client colouring use, so the coarse raster the server publishes and the
/// per-tile ground cannot disagree.
/// </para>
/// </summary>
public sealed class LandUseField
{
    private readonly LandUseModel landUse;
    private readonly TerrainModel terrain;

    public LandUseField(LandUseModel landUse, TerrainModel terrain, ulong seed)
    {
        this.landUse = landUse ?? throw new ArgumentNullException(nameof(landUse));
        this.terrain = terrain ?? throw new ArgumentNullException(nameof(terrain));
        Seed = seed;
    }

    /// <summary>The world seed the palette's positional variation is keyed by.</summary>
    public ulong Seed { get; }

    /// <summary>The tile's land-use class — the pass-7 zone, sampled through the tile-scale edge warp.</summary>
    public Zone ZoneAt(int x, int y) => landUse.ClassifyAt(x, y);

    /// <summary>
    /// The tile's natural cover — the per-tile Whittaker resolution
    /// (<see cref="TerrainModel.NaturalCoverAt"/>), not the coarse region map. A region's biome is a
    /// band of the climate field; colouring tiles from the band would paint the band's straight edge
    /// onto the ground, which is exactly the blocky-rectangle look the whole-canvas view had.
    /// </summary>
    public BiomeId NaturalCoverAt(int x, int y) => terrain.NaturalCoverAt(x, y);

    /// <summary>The tile's substrate — warped per tile (<see cref="TerrainModel.NaturalSubstrateAt"/>), not the nearest cell's.</summary>
    public MaterialId MaterialAt(int x, int y) => terrain.NaturalSubstrateAt(x, y);

    /// <summary>The one palette fill a tile is drawn with — one tile, one colour.</summary>
    public PaletteFill FillAt(int x, int y) =>
        LandUsePalette.FillAt(Seed, x, y, ZoneAt(x, y), NaturalCoverAt(x, y), MaterialAt(x, y));

    /// <summary>
    /// The fill's 0-based index in <see cref="LandUsePalette.All"/> — the index space the
    /// world manifest's palette table publishes (<c>MapPaletteFill.Index</c>), and so the
    /// value the land-use raster carries per cell.
    /// </summary>
    public int FillIndexAt(int x, int y) => LandUsePalette.IndexOf(FillAt(x, y));
}
