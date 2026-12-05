namespace Genelife.Api.DTOs;

/// <summary>
/// The single shared definition of the viewport-snapshot chunk grid.
///
/// Both sides of the wire read their chunk size and their chunk→tile transform
/// from here: the server builds chunk payloads with <see cref="ChunkSize"/>, and
/// a second implementation (the Godot client, the browser client) mirrors the
/// same constant rather than keeping its own literal. If the server shipped
/// 64-tile chunks and a client cached 32-tile chunks, every load would be a
/// re-slice, so the value is owned by <c>Genelife.Contracts</c> and never
/// restated (docs/archive/world-scale-migration-32000.md §4.4).
///
/// The grid is anchored at the world's <em>min corner</em>, not the origin:
/// chunk <c>(0, 0)</c> starts at <c>(MapOptions.Bounds.MinX, MinY)</c>. The
/// world is origin-centred, so that corner is <c>(-Width/2, -Height/2)</c>.
///
/// <para><b>Wire encodings</b> (documented here because the client is a second
/// implementation — E-4):</para>
/// <list type="bullet">
/// <item><description>tile coordinates (<c>MapTileRun.X/Y</c>, <c>TileCoord</c>,
/// a chunk address, a manifest extent) are <c>int32</c>. ±16000 sits just inside
/// <c>int16</c>'s 32767 with no margin, so there is deliberately no
/// <c>short</c> packing.</description></item>
/// <item><description>world/pixel coordinates are <c>float32</c> (exact to
/// 2²⁴ ≈ 1.67e7, which covers ±1.02e6 px at 32 px/tile).</description></item>
/// <item><description>a tile run is <c>{ X, Y, Length, Flags }</c> — a horizontal
/// span of <c>Length</c> tiles starting at <c>(X, Y)</c>, <c>Flags</c> a
/// comma-separated list of <c>TileFlags</c> names (<c>Land</c>, <c>Road</c>,
/// <c>Occupied</c>, <c>Reserved</c>, <c>Water</c>). The run's origin is
/// world-tile for the whole-map snapshot and chunk-local inside a chunk.</description></item>
/// </list>
/// </summary>
public static class MapChunkProtocol
{
    /// <summary>Tiles per chunk on each axis, identical on both sides of the wire.</summary>
    public const int ChunkSize = 64;

    /// <summary>
    /// Version of the RLE tile encoding carried by a chunk payload. Bump it when
    /// the wire shape of a run changes; a client that does not recognise the
    /// value refuses the payload cleanly instead of mis-decoding it.
    /// </summary>
    public const int TileEncodingVersion = 1;

    /// <summary>
    /// Version of the coarse overview raster carried by <c>GET /api/map/overview</c>.
    /// Bump it when the per-cell MEANING changes — v2 publishes a quantised built
    /// (road-or-water) density class per cell instead of the single majority terrain
    /// of a 64×64-tile chunk, which is degenerate at the generator's densities (roads
    /// are ~3.5% of tiles and water ~2%, so neither can ever be a chunk's majority).
    /// A client that does not recognise the value refuses the raster cleanly instead
    /// of mis-colouring it. Independent of <see cref="TileEncodingVersion"/>: the chunk
    /// payload is unchanged by this, so a client's chunk cache is not purged.
    /// </summary>
    public const int OverviewEncodingVersion = 2;

    /// <summary>
    /// Version of the coarse <b>land-use</b> raster carried by <c>GET /api/map/landuse</c>.
    /// Bump it when the per-cell MEANING changes — a different fill-index space, or a different
    /// sampling rule. The raster is one <b>palette fill index</b> per coarse cell (the 0-based
    /// position in the manifest's <c>MapPalette.Fills</c>), so a client colours the ground with
    /// the generator's own ~50-fill palette instead of inventing classes. A client that does not
    /// recognise the value refuses the raster cleanly instead of mis-colouring it.
    ///
    /// <para>
    /// Independent of <see cref="OverviewEncodingVersion"/> and <see cref="TileEncodingVersion"/>:
    /// the built-density overview and the chunk payload are unchanged by this channel, so neither
    /// a client's chunk cache nor its cartogram is purged by a land-use version change.
    /// </para>
    ///
    /// <para>
    /// v2 changes the per-cell SAMPLING RESOLUTION: a cell is now
    /// <see cref="LandUseTilesPerPixel"/> tiles wide instead of one cell per
    /// <see cref="ChunkSize"/>-tile chunk, so a zone boundary that meanders a few tiles at tile
    /// scale lands between cells instead of being rounded to the chunk lattice. The cell MEANING
    /// (a palette fill index, sampled at the cell's centre tile) is unchanged; only the grid is
    /// finer. A client MUST read <see cref="MapLandUse.TilesPerPixel"/> rather than infer the
    /// pitch from the chunk size, or it draws a raster it cannot place.
    /// </para>
    /// </summary>
    public const int LandUseEncodingVersion = 2;

    /// <summary>
    /// Tiles per side of one <b>land-use</b> raster cell (<c>GET /api/map/landuse</c>).
    ///
    /// <para>
    /// The ground colour must be fine enough that a tile-scale edge warp — the generator's zone
    /// boundaries meander a few tiles — is VISIBLE. At one cell per <see cref="ChunkSize"/>-tile
    /// chunk a 3–7-tile meander is rounded onto a 64-tile lattice and the screen shows
    /// axis-aligned plates with dead-straight edges. 16 tiles per cell (1000×1000 for the
    /// 16 000-tile product world, against 250×250 before) costs ~1e6 O(1) samples once per world
    /// and keeps the RLE payload bounded by the palette's 64-tile variation wavelength.
    /// </para>
    ///
    /// <para>Independent of <see cref="ChunkSize"/>: chunks still stream at 64 tiles.</para>
    /// </summary>
    public const int LandUseTilesPerPixel = 16;

    /// <summary>
    /// Land-use raster cells needed to cover a world <paramref name="extent"/> tiles wide at
    /// <paramref name="tilesPerPixel"/> — the raster's <c>Columns</c>/<c>Rows</c>.
    /// </summary>
    public static int LandUseCellsPerSide(int extent, int tilesPerPixel = LandUseTilesPerPixel) =>
        extent <= 0 || tilesPerPixel <= 0 ? 0 : (extent + tilesPerPixel - 1) / tilesPerPixel;

    /// <summary>
    /// Rendered size of one tile, in <b>pixels per tile</b>, at or above which a client
    /// draws the 1:1 <b>tile</b> tier; below it the tile tier gives way to the next-coarser
    /// tier (the <b>block</b> tier when a client implements one, otherwise the whole-world
    /// <b>cartogram</b> — see <see cref="BlocksToCartogramPixelsPerTile"/>).
    ///
    /// <para>
    /// This is the shared zoom-tier RULE that both clients (browser and Godot) read from
    /// the world manifest, so what a user sees at a given zoom has exactly one home and the
    /// two clients cannot drift. The rule rides the manifest because the manifest is already
    /// fetched at boot; the <b>asset</b> (the cartogram) stays client-side and deterministic
    /// — CityGen is deterministic and client-side, so nothing is streamed
    /// (docs/api/map-protocol.md).
    /// </para>
    /// <para>
    /// <b>Unit:</b> rendered pixels per world tile at the current camera zoom — the browser's
    /// <c>pixelsPerTile</c> (camera zoom × tile size) and the Godot client's
    /// <c>TilePx × zoom</c>. <b>Default 6</b> is the value the browser client already used
    /// (a tile below 6 px is sub-legible). A client MUST treat a manifest value as
    /// authoritative and fall back to this default only when the server omits it.
    /// </para>
    /// </summary>
    public const double TilesToBlocksPixelsPerTile = 6;

    /// <summary>
    /// Rendered size of one tile, in <b>pixels per tile</b>, below which the <b>block</b>
    /// tier gives way to the whole-world <b>cartogram</b> (the coarse overview tier).
    ///
    /// <para>
    /// Reserved for the block tier (the coarse-tileset pyramid): neither client implements
    /// a block tier today, so this currently carries the same effective value as
    /// <see cref="TilesToBlocksPixelsPerTile"/> — a client with no block tier transitions
    /// tiles → cartogram at one boundary, which is exactly the browser's behaviour today.
    /// When a block tier lands only this value moves; the tiers above and below are
    /// unchanged. Unit and fallback semantics are as for
    /// <see cref="TilesToBlocksPixelsPerTile"/>.
    /// </para>
    /// </summary>
    public const double BlocksToCartogramPixelsPerTile = 6;

    /// <summary>
    /// Tile count above which the whole-map snapshot path (<c>MapSnapshot</c>,
    /// <c>GET /api/map/snapshot</c>, the <c>SendMapSnapshot</c> broadcast) is
    /// disabled.
    ///
    /// <para>
    /// The whole-map path is <c>O(area)</c>: it run-length encodes every row of
    /// the entire world into one payload. At 32000×32000 (1.024e9 tiles) that is
    /// ~11 GB of runs — a single cold build measured <b>128,975 ms and 4.69 GB</b>
    /// on the dev server, and the cached snapshot is what put the API heap in the
    /// tens of GB. It is retained only for the scale it was built for: the former
    /// 512-per-side world cap (<c>512² = 262,144</c> tiles), which covers the 256
    /// default, the fixtures and the legacy client. Above the budget the world is
    /// served exclusively by the chunk protocol
    /// (<c>/api/map/manifest</c> + <c>/api/map/chunks</c> + <c>/api/map/overview</c>),
    /// which the client already uses (docs/archive/world-scale-migration-32000.md §4.2).
    /// </para>
    /// </summary>
    public const long WholeMapSnapshotTileBudget = 512L * 512L;

    /// <summary>
    /// True when the whole-map snapshot path may be materialised for a
    /// <paramref name="width"/> × <paramref name="height"/> world. An empty world
    /// (either side non-positive) has no tiles to materialise, so it is trivially
    /// supported.
    /// </summary>
    public static bool WholeMapSnapshotSupported(int width, int height) =>
        width <= 0 || height <= 0 || (long)width * height <= WholeMapSnapshotTileBudget;

    /// <summary>Chunks needed to cover a world <paramref name="extent"/> tiles wide.</summary>
    public static int ChunksPerSide(int extent) =>
        extent <= 0 ? 0 : (extent + ChunkSize - 1) / ChunkSize;

    /// <summary>World tile coordinate of the chunk's min corner on one axis.</summary>
    public static int ChunkOrigin(int worldMin, int chunk) => worldMin + chunk * ChunkSize;

    /// <summary>
    /// The world tile at a chunk's min corner. <c>tileX = MinX + cx * ChunkSize</c>.
    /// The world's minimum corner is the grid's origin, so chunk <c>(0, 0)</c>
    /// starts at <c>MinX, MinY</c> — not at world tile <c>(0, 0)</c>.
    /// </summary>
    public static (int X, int Y) ChunkToTile(int cx, int cy, int worldMinX, int worldMinY) =>
        (ChunkOrigin(worldMinX, cx), ChunkOrigin(worldMinY, cy));

    /// <summary>The chunk address that contains a world tile. Floor division, so it is defined for negative tiles.</summary>
    public static (int Cx, int Cy) TileToChunk(int tileX, int tileY, int worldMinX, int worldMinY) =>
        (FloorDiv(tileX - worldMinX, ChunkSize), FloorDiv(tileY - worldMinY, ChunkSize));

    /// <summary>
    /// The world-tile bounds of one chunk, clamped to the world's own bounds so a
    /// partial chunk at the far edge never reports tiles outside the world.
    /// </summary>
    public static (int MinX, int MinY, int MaxX, int MaxY) ChunkTileBounds(
        int cx,
        int cy,
        int worldMinX,
        int worldMinY,
        int worldMaxX,
        int worldMaxY)
    {
        var minX = ChunkOrigin(worldMinX, cx);
        var minY = ChunkOrigin(worldMinY, cy);
        return (
            minX,
            minY,
            Math.Min(minX + ChunkSize - 1, worldMaxX),
            Math.Min(minY + ChunkSize - 1, worldMaxY));
    }

    private static int FloorDiv(int value, int divisor)
    {
        var quotient = value / divisor;
        if (value % divisor != 0 && (value < 0) != (divisor < 0))
            quotient--;
        return quotient;
    }
}
