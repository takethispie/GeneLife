namespace Genelife.Api.DTOs;

/// <summary>
/// The world manifest: fetched once per session and cached by the client.
///
/// It is the client's single source for the world extent and the encoding
/// version — the client must not keep its own extent or chunk-size literal. A
/// change in <see cref="SpecHash"/> means the world was regenerated, and the
/// client treats it as a full chunk-cache purge (its cache key is
/// <c>(cx, cy, specHash)</c>).
/// </summary>
public sealed class MapManifest
{
    /// <summary>False until a world has been generated; every other field is then meaningless.</summary>
    public bool HasMap { get; set; }

    /// <summary>
    /// Signature of the generator SPEC (seed + options), not a hash of the tiles.
    /// Stable across processes and machines for the same inputs, so it identifies
    /// the world in a few dozen bytes where hashing 1.02e9 tiles could not.
    /// </summary>
    public string SpecHash { get; set; } = string.Empty;

    /// <summary>World extent in TILES.</summary>
    public int Width { get; set; }
    public int Height { get; set; }

    /// <summary>Tiles per chunk — <see cref="MapChunkProtocol.ChunkSize"/>.</summary>
    public int ChunkSize { get; set; } = MapChunkProtocol.ChunkSize;

    /// <summary>Version of the RLE tile encoding — <see cref="MapChunkProtocol.TileEncodingVersion"/>.</summary>
    public int TileEncodingVersion { get; set; } = MapChunkProtocol.TileEncodingVersion;

    /// <summary>The world's inclusive tile bounds (origin-centred, so <c>MinX</c> is negative for a centred world).</summary>
    public int MinX { get; set; }
    public int MinY { get; set; }
    public int MaxX { get; set; }
    public int MaxY { get; set; }

    /// <summary>Chunk-grid dimensions; a chunk address is valid while <c>0 &lt;= cx &lt; ChunksPerSideX</c>.</summary>
    public int ChunksPerSideX { get; set; }
    public int ChunksPerSideY { get; set; }

    /// <summary>
    /// The zoom-tier thresholds — the rendered tile size (pixels per tile) at which each
    /// detail tier takes over. Both clients read this ONE source, so the browser and Godot
    /// clients cannot drift on what a user sees at a given zoom (see
    /// <see cref="MapZoomTiers"/> and docs/api/map-protocol.md). Additive and optional: a
    /// client that predates it ignores it, and a newer client falls back to the contract
    /// defaults (<see cref="MapChunkProtocol"/>) when an older server omits it.
    /// </summary>
    public MapZoomTiers ZoomTiers { get; set; } = new();

    /// <summary>
    /// The generator's <b>land-use palette</b>: one fill per (family, variant), the colour the
    /// SIMULATION gives every tile (PO ruling 2026-11-30 — <b>one tile = one colour, no cap</b>).
    /// A client renders this instead of inventing a palette of its own, so the map on every
    /// screen is the generator's map. It is a property of the generator VERSION, not of a seed,
    /// so it is identical for every world the same generator produces.
    ///
    /// <para><b>Additive and optional.</b> A client that predates the field simply ignores it,
    /// and a client that expects it and gets <c>null</c> (an older server) MUST render a stated
    /// no-data fallback rather than a client-side copy of these colours. Never null after
    /// deserialising a manifest the current server produced.</para>
    /// </summary>
    public MapPalette? Palette { get; set; }
}

/// <summary>
/// The generator's land-use palette on the wire: <see cref="FillCount"/> fills, each a family,
/// its rung in that family's ladder, and the sRGB colour (hex + packed <see cref="MapPaletteFill.Rgb"/>).
///
/// <para>There is <b>no colour cap</b> (PO ruling 2026-11-30): the list is data, families and
/// variants are appended rather than budgeted. <see cref="Version"/> identifies the table so a
/// client can tell two palettes apart without hashing the fills.</para>
/// </summary>
public sealed class MapPalette
{
    /// <summary>Version of the palette table; bump when a fill's colour or the family set changes.</summary>
    public int Version { get; set; }

    /// <summary>Number of fills — <c>Fills.Count</c>, published so a client binds the count too.</summary>
    public int FillCount { get; set; }

    /// <summary>Every fill, in family order then variant order (the order <c>LandUsePalette.All</c> carries).</summary>
    public List<MapPaletteFill> Fills { get; set; } = new();
}

/// <summary>
/// One land-use fill on the wire: the family it belongs to, its rung in that family's ladder,
/// its authored hex, and the packed <c>0xRRGGBB</c> a renderer uploads.
/// </summary>
public sealed class MapPaletteFill
{
    /// <summary>The fill's one-based position in the whole palette (family order then variant order).</summary>
    public int Index { get; set; }

    /// <summary>The family name (the generator's <c>PaletteFamily</c> name, e.g. <c>Urban</c>).</summary>
    public string Family { get; set; } = string.Empty;

    /// <summary>The rung within the family (0 = the family's anchor/base rung).</summary>
    public int Variant { get; set; }

    /// <summary>The fill's stable name (e.g. <c>urban_3</c>).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The authored sRGB hex (the single source of truth, e.g. <c>#e2dac7</c>).</summary>
    public string Hex { get; set; } = string.Empty;

    /// <summary>The colour packed as <c>0xRRGGBB</c> — the form a renderer uploads.</summary>
    public int Rgb { get; set; }
}

/// <summary>
/// The zoom-tier thresholds the world manifest publishes: the rendered size of one tile
/// (<b>pixels per tile</b>, the unit both clients already compute) at which each detail
/// tier takes over. Tiers run coarse-to-fine — <b>cartogram</b> (whole-world overview),
/// <b>block</b> (coarse tileset), <b>tile</b> (1:1) — and a client draws the finest tier
/// whose boundary the current rendered tile size meets or exceeds.
///
/// <para>
/// The values default to the contract constants in <see cref="MapChunkProtocol"/>; a server
/// may override them, and a client MUST accept their absence (an older server) by falling
/// back to those same defaults. This is a contract field only — it changes no map geometry,
/// no tile content and no cartogram generation.
/// </para>
/// </summary>
public sealed class MapZoomTiers
{
    /// <summary>Pixels per tile at or above which the 1:1 tile tier is drawn.</summary>
    public double TilesToBlocksPixelsPerTile { get; set; } = MapChunkProtocol.TilesToBlocksPixelsPerTile;

    /// <summary>Pixels per tile below which the block tier gives way to the cartogram.</summary>
    public double BlocksToCartogramPixelsPerTile { get; set; } = MapChunkProtocol.BlocksToCartogramPixelsPerTile;
}

/// <summary>
/// One chunk of tiles, addressed by <see cref="Cx"/>, <see cref="Cy"/>.
///
/// <see cref="Tiles"/> are run-length encoded with the same per-row run format as
/// the whole-map snapshot, but in <em>chunk-local</em> tile coordinates
/// (<c>0 .. ChunkSize-1</c>) so a payload is self-contained and its bytes are a
/// pure function of <c>(specHash, cx, cy)</c>. Convert a run tile back to a world
/// tile with <c>worldX = MinX + Cx*ChunkSize + run.X</c>.
/// </summary>
public sealed class MapChunk
{
    public int Cx { get; set; }
    public int Cy { get; set; }
    public List<MapTileRun> Tiles { get; set; } = new();

    /// <summary>
    /// LAYER A's sparse <b>building-id plane</b> for this chunk: one entry per BUILDING whose
    /// anchor tile lies in the chunk, carrying the building's network id and the chunk-local
    /// row-major index of that anchor tile (<c>y * ChunkSize + x</c>).
    ///
    /// <para><b>Sparse, never dense.</b> A dense grid would be <c>ChunkSize²</c> entries (16 KB
    /// at 64×64) for a chunk that may hold forty buildings; this costs one entry per building
    /// (~36 B of verbose JSON), so it can ride the long-lived chunk cache.</para>
    ///
    /// <para><b>NULL means "this server does not publish a plane"</b> (an older server); an
    /// <b>EMPTY list means "this chunk holds no buildings"</b>, which is authoritative. A client
    /// must not conflate the two: an empty plane says the ground is empty, an absent plane falls
    /// back to the placement list. The current server always publishes the plane, so a chunk with
    /// no buildings carries an empty list — never null.</para>
    /// </summary>
    public List<MapBuildingTileRef>? BuildingIds { get; set; }

    /// <summary>
    /// The chunk's current <b>revision</b> (<see cref="Genelife.Map.Store.ChunkStore.RevisionOf"/>
    /// equivalent): the world edit revision its most recent tile write was appended under, or 0 for a
    /// chunk that has never been edited. <b>Additive</b> — the tile bytes and the encoding version are
    /// unchanged, so a client that predates the field ignores it and the cache key
    /// <c>(specHash, cx, cy, revision)</c> still works.
    ///
    /// <para>One int per chunk is what makes a per-chunk cache possible without a full purge: a
    /// building placement moves the revisions of only the chunks it touched, and
    /// <c>GET /api/map/chunks/versions?since=&lt;prev&gt;</c> reports exactly those.</para>
    /// </summary>
    public int Revision { get; set; }
}

/// <summary>
/// The answer to <c>GET /api/map/chunks/versions</c>: the per-chunk revisions of one chunk rectangle,
/// either as a dense grid (a cold client) or as the deltas since a revision the client already has.
///
/// <para>
/// The client fetches this on its viewport cadence, cheaper than another <c>/chunks</c> round trip:
/// the server compares one int per chunk and answers <see cref="Unchanged"/> when nothing in range
/// moved, so a parked viewport costs a few hundred bytes and a handful of seconds of nothing.
/// <see cref="Now"/> is the world's current global edit revision — the value to send back as the next
/// <c>since</c>.
/// </para>
///
/// <para>
/// <b>Exactly one of <see cref="Grid"/> and <see cref="Changed"/> is populated</b> (plus
/// <see cref="Unchanged"/> when the diff is empty). The ranges are inclusive and 2D: floors are a
/// building property, not a map axis.
/// </para>
/// </summary>
public sealed class MapChunkVersions
{
    /// <summary>The generator-spec signature; a mismatch is a 409 that tells the client to re-fetch the manifest.</summary>
    public string SpecHash { get; set; } = string.Empty;

    /// <summary>The map layout version (<c>MapOptions.Version</c>) the revisions address.</summary>
    public int LayoutVersion { get; set; }

    /// <summary>The world's current global edit revision — feed this back as the next <c>since</c>.</summary>
    public int Now { get; set; }

    /// <summary>Inclusive chunk rectangle this payload answers.</summary>
    public int X0 { get; set; }
    public int Y0 { get; set; }
    public int X1 { get; set; }
    public int Y1 { get; set; }

    /// <summary>
    /// <b>Dense</b> revisions for the range — one inner row per chunk row, <c>Y0..Y1</c> outer and
    /// <c>X0..X1</c> inner (the client's own row-major order). Populated only when <c>since</c> was
    /// omitted or 0; <c>grid[cy - Y0][cx - X0]</c> is that chunk's revision.
    /// </summary>
    public List<List<int>>? Grid { get; set; }

    /// <summary>
    /// <b>Deltas</b> only — each entry is <c>[cx, cy, revision]</c> for a chunk whose revision is
    /// greater than the <c>since</c> the client sent. Populated only for a positive <c>since</c> with at
    /// least one change; an empty diff sets <see cref="Unchanged"/> instead of an empty list.
    /// </summary>
    public List<int[]>? Changed { get; set; }

    /// <summary>
    /// <b>True means "nothing in this range changed since your <c>since</c>"</b> and is the entire
    /// body's meaning: no <see cref="Grid"/>, no <see cref="Changed"/>. The client keeps its cache.
    /// </summary>
    public bool Unchanged { get; set; }
}

/// <summary>
/// One entry of a chunk's sparse building-id plane: the network id of a building and the
/// CHUNK-LOCAL row-major index (<c>y * ChunkSize + x</c>) of its anchor tile.
///
/// <para>The anchor tile is what addresses the building to the chunk — the footprint (a
/// <see cref="MapBuildingStatus"/>) answers "is this tile inside the building". A footprint that
/// straddles a chunk edge is therefore listed in the chunk that holds its anchor, never in the
/// neighbour, and two buildings never share an anchor tile.</para>
/// </summary>
public sealed class MapBuildingTileRef
{
    /// <summary>Chunk-local row-major anchor tile index, <c>0 .. ChunkSize²-1</c>.</summary>
    public int TileIndex { get; set; }

    /// <summary>The building's network id; never 0.</summary>
    public ulong BuildingId { get; set; }
}

/// <summary>
/// One viewport's worth of chunks: the answer to a single batched request.
///
/// A viewport spans many chunks, so the protocol answers a chunk SET per request
/// rather than one message per chunk. <see cref="MinX"/>..<see cref="MaxY"/> are
/// the world tile bounds the client asked for; the tiles and
/// <see cref="Buildings"/> are scoped by that one rect, so the client never sees
/// a building whose tile is missing or a tile whose occupant is missing (E-7).
///
/// <see cref="SpecHash"/> is repeated on every response so a mid-session
/// regeneration is detectable without a manifest round trip; the client drops
/// its cache when it changes.
/// </summary>
public sealed class MapChunkBatch
{
    public string SpecHash { get; set; } = string.Empty;
    public int TileEncodingVersion { get; set; } = MapChunkProtocol.TileEncodingVersion;
    public int ChunkSize { get; set; } = MapChunkProtocol.ChunkSize;
    public int MinX { get; set; }
    public int MinY { get; set; }
    public int MaxX { get; set; }
    public int MaxY { get; set; }
    public List<MapChunk> Chunks { get; set; } = new();
    public List<MapBuildingStatus> Buildings { get; set; } = new();
}

/// <summary>
/// The coarse world overview (Tier A): one quantised built-density class per chunk,
/// delivered by its own endpoint and fetched once when the map opens.
///
/// A client cannot derive a cartogram from 1.02e9 tiles, so this is a protocol
/// requirement, not a nicety. <see cref="Cells"/> is the chunk-grid raster in
/// row-major RLE - one <see cref="MapOverviewRun"/> covers a horizontal span of
/// chunks on one <see cref="MapOverviewRun.Row"/>.
///
/// <para>
/// <b>v2 (see <see cref="MapChunkProtocol.OverviewEncodingVersion"/>).</b> A cell used
/// to be the DOMINANT terrain of its 64x64-tile chunk, which is degenerate: roads are
/// ~3.5% of tiles and water ~2%, so neither can ever be the majority of 4,096 tiles and
/// every cell collapsed to "Land". The cell now carries the quantised fraction of tiles
/// that are NOT plain land (the road lattice plus the stored segments; water rides the
/// lattice), so a chunk that contains any significant road is distinguishable from empty
/// country. The class is data; the palette is the client's.
/// </para>
///
/// Uncompressed it is <c>ChunksPerSideX x ChunksPerSideY</c> bytes (about 61 KB at
/// 16 000x16 000, 0.02% of the map).
///
/// It is stable for a given <see cref="SpecHash"/>: it is derived from the static
/// terrain, not from building occupancy.
/// </summary>
public sealed class MapOverview
{
    public string SpecHash { get; set; } = string.Empty;

    /// <summary>Version of the per-cell encoding - <see cref="MapChunkProtocol.OverviewEncodingVersion"/>.</summary>
    public int OverviewEncodingVersion { get; set; } = MapChunkProtocol.OverviewEncodingVersion;

    public int ChunkSize { get; set; } = MapChunkProtocol.ChunkSize;
    public int Width { get; set; }
    public int Height { get; set; }
    public int Columns { get; set; }
    public int Rows { get; set; }

    /// <summary>The chunk-grid raster in row-major RLE - one run per horizontal span of equal class.</summary>
    public List<MapOverviewRun> Cells { get; set; } = new();
}

/// <summary>One horizontal run of equal built-density class on the chunk grid.</summary>
public sealed class MapOverviewRun
{
    /// <summary>Chunk row (<c>cy</c>).</summary>
    public int Row { get; set; }

    /// <summary>Starting chunk column (<c>cx</c>).</summary>
    public int Start { get; set; }

    /// <summary>Number of chunks covered.</summary>
    public int Length { get; set; }

    /// <summary>
    /// Built-density class of the span, from the fraction of the cell that is not plain
    /// land: <c>None</c> (outside the world), <c>Wild</c> (no roads), <c>Sparse</c>
    /// (&lt;=3%), <c>Settled</c> (&lt;=6%) or <c>Dense</c> (&gt;6%). The palette for these
    /// is the client's, not the protocol's.
    /// </summary>
    public string Class { get; set; } = string.Empty;
}

/// <summary>
/// The world <b>land-use</b> raster (Tier A ground colour): one land-use fill index per
/// raster cell, delivered by its own endpoint (<c>GET /api/map/landuse</c>) and fetched once
/// when the map opens.
///
/// <para>
/// The overview publishes a built-<b>density</b> class — <i>where the town is</i>. This
/// publishes the generator's <b>land use</b> — <i>what the ground is</i> — so a client can
/// colour the whole-world cartogram with the generator's own ~50-fill palette
/// (<see cref="MapManifest.Palette"/>) instead of a handful of client-invented classes. One
/// cell per <see cref="TilesPerPixel"/>-tile square in row-major RLE. The grid is anchored at
/// the world's min corner and is NOT the chunk grid: <see cref="Columns"/> is
/// <c>ceil(Width / TilesPerPixel)</c>, and a client places a chunk's ground by dividing the
/// chunk's min corner by <see cref="TilesPerPixel"/> — it must never infer the pitch from
/// <see cref="ChunkSize"/>.
/// </para>
///
/// <para>
/// A cell's fill (the second integer of each run pair) is the 0-based index into
/// <see cref="MapPalette.Fills"/>:
/// <c>colour[cell] = palette.Fills[cell.Fill].Rgb</c>. The fill is the generator's own
/// <c>LandUsePalette.FillAt</c> for the cell's centre tile — the pass-7 zone, the terrain
/// model's biome and material, and the palette's own positional noise — so the client invents
/// nothing and the coarse raster and the eventual per-tile ground cannot disagree.
/// </para>
///
/// <para>
/// It is stable for a given <see cref="SpecHash"/> and derived from the static terrain and
/// land-use model, not from building occupancy. Uncompressed it is
/// <c>Columns x Rows</c> indices (1e6 cells = 2 MB at 16 tiles/cell for the 16 000² world).
/// </para>
/// </summary>
public sealed class MapLandUse
{
    public string SpecHash { get; set; } = string.Empty;

    /// <summary>Version of the per-cell encoding - <see cref="MapChunkProtocol.LandUseEncodingVersion"/>.</summary>
    public int LandUseEncodingVersion { get; set; } = MapChunkProtocol.LandUseEncodingVersion;

    public int ChunkSize { get; set; } = MapChunkProtocol.ChunkSize;

    /// <summary>
    /// World tiles per side of one raster cell — the raster's pitch, authoritative for the
    /// client. Separate from <see cref="ChunkSize"/>: chunks stream at 64 tiles, the ground
    /// raster is sampled finer (see <see cref="MapChunkProtocol.LandUseTilesPerPixel"/>).
    /// </summary>
    public int TilesPerPixel { get; set; } = MapChunkProtocol.LandUseTilesPerPixel;

    public int Width { get; set; }
    public int Height { get; set; }
    public int Columns { get; set; }
    public int Rows { get; set; }

    /// <summary>
    /// The land-use raster in row-major RLE: a flat array of <c>(length, fill)</c> integer pairs —
    /// <c>[length0, fill0, length1, fill1, …]</c> — read left to right, top to bottom.
    ///
    /// <para>
    /// Runs never span a row: the lengths in each row sum exactly to <see cref="Columns"/>, so a
    /// client that walks the stream and starts a new row every <see cref="Columns"/> cells rebuilds
    /// the grid without a per-run row/start field. This is the SAME run-length encoding as v1, with
    /// the per-run JSON object (<c>{"row":…,"start":…,"length":…,"fill":…}</c>, ~43 bytes) replaced
    /// by two integers (~5 bytes): at 16 tiles per cell the raster is 1e6 cells and 351 541 runs,
    /// which is 15.7 MB as objects — a one-time download nobody would wait for — against 1.7 MB
    /// here (less than the 250×250 chunk raster's 1.8 MB was).
    /// </para>
    /// </summary>
    public List<int> Runs { get; set; } = new();
}
