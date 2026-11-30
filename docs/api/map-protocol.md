# The map protocol - manifest, chunks and overview

The world map is served over three idempotent HTTP GET endpoints. Nothing viewport-shaped is
streamed as pixels: the server publishes the **world** and the **rule** for what to draw; the
client owns the pixels.

| Endpoint | Returns |
|---|---|
| `GET /api/map/manifest` | `MapManifest` - the world extent, the tile-encoding version, the chunk grid and the zoom-tier thresholds. Fetched once per session. |
| `GET /api/map/chunks?cxMin&cyMin&cxMax&cyMax[&specHash]` | `MapChunkBatch` - the RLE tiles (and the buildings) for one viewport's chunk rect. |
| `GET /api/map/overview[?specHash]` | `MapOverview` - the coarse whole-world raster, one built-density class per chunk (Tier A, encoding v2). |

The shared constants and the chunk<->tile transform live in
`Genelife.Contracts/Dtos/MapChunkProtocol.cs`; the wire DTOs live in
`Genelife.Contracts/Dtos/MapChunkDtos.cs`. Failure semantics are defined: `400` out-of-range,
`409` no-map, `409` `spec-mismatch` (the client re-fetches the manifest).

## `MapManifest` fields

| Field | Unit | Meaning |
|---|---|---|
| `hasMap` | bool | False until a world is generated; every other field is then meaningless. |
| `specHash` | string | Signature of the generator SPEC (seed + options), not a hash of the tiles. A change is a full client cache purge. |
| `width`, `height` | tiles | World extent. |
| `chunkSize` | tiles | Tiles per chunk (`MapChunkProtocol.ChunkSize` = 64). |
| `tileEncodingVersion` | int | Version of the RLE tile encoding. |
| `minX`, `minY`, `maxX`, `maxY` | tiles | Inclusive world bounds (origin-centred, so `minX` is negative). |
| `chunksPerSideX`, `chunksPerSideY` | chunks | Chunk-grid dimensions. |
| `zoomTiers` | object | The zoom-tier thresholds - see below. |

## Zoom-tier thresholds (`zoomTiers`)

A client shows the world at several levels of detail as the camera zooms out. Which level is
shown at a given zoom is a **rule**, and the rule has exactly one home: this manifest field.
Both clients - the browser and the Godot desktop client - read it, so they cannot drift on what
a user sees at a given zoom (drift that would otherwise be invisible until someone compared
screenshots). The thresholds are a contract field only: the cartogram **asset** stays
client-side and deterministic (CityGen is deterministic and already client-side), so nothing is
streamed and the cost of the rule is one manifest field.

Tiers run **coarse to fine**: `cartogram` (the whole-world overview), `block` (a coarse
tileset), `tile` (1:1). A client draws the finest tier whose boundary the current rendered tile
size meets or exceeds.

| Field | Unit | Meaning | Default |
|---|---|---|---|
| `tilesToBlocksPixelsPerTile` | rendered pixels per tile | At or above this size the 1:1 **tile** tier is drawn; below it the tile tier gives way to the next-coarser tier (`block` if the client implements one, otherwise `cartogram`). | `6` |
| `blocksToCartogramPixelsPerTile` | rendered pixels per tile | Below this size the **block** tier gives way to the whole-world **cartogram**. | `6` |

**Unit.** *Rendered pixels per tile* - the on-screen size of one world tile at the current
camera zoom: the browser's `pixelsPerTile` (camera zoom x tile size) and the Godot client's
`TilePx x zoom`. It is viewport- and resolution-independent, so the same value means the same
thing on both clients.

**Current effective values.** The `block` tier is not implemented in either client yet, so its
boundary currently coincides with the tile boundary (`6`): a client with no block tier
transitions tiles -> cartogram at a single boundary, which is exactly the browser client's
behaviour today (a tile below 6 px is sub-legible). When a block tier lands, only
`blocksToCartogramPixelsPerTile` moves; the tiers above and below are unchanged. The Godot
client's previous chunk-based gate (`ChunkWorldPx x zoom >= 1`, effectively any non-zero tile
size) is superseded by this shared rule.

**Backward compatibility.** Both clients treat a manifest value as authoritative and fall back
to the defaults above only when the server omits `zoomTiers` (an older server) or sends a
non-positive / non-finite value. The defaults mirror the contract constants
`MapChunkProtocol.TilesToBlocksPixelsPerTile` / `BlocksToCartogramPixelsPerTile`.

## `MapOverview` (Tier A) and its encoding version

The overview is a **protocol requirement, not a convenience**: at far zoom a client cannot see
tiles, so the overview *is* the data. It is one cell per chunk (64 tiles) in row-major RLE
(`cells`: horizontal `{ row, start, length, class }` runs), fetched once when the map opens and
stable for a given `specHash`.

**Encoding v2 (`overviewEncodingVersion`, `MapChunkProtocol.OverviewEncodingVersion`).** A cell
used to be the single **dominant terrain** of its 64×64-tile chunk. That is degenerate at the
generator's densities: roads are ~3.5% of tiles and water ~2%, so neither can ever be the
majority of 4,096 tiles, and every cell collapsed to `Land` — the whole map rendered as one flat
rectangle below the cartogram threshold. A cell now carries the **quantised fraction of the
chunk that is road infrastructure** (the region lattice plus the stored road segments), which
survives downsampling:

| `class` | Built fraction | Reads as |
|---|---|---|
| `Wild` | `0` | unbuilt country |
| `Sparse` | `<= 5.5%` | the coarse industrial lattice |
| `Settled` | `<= 9.5%` | the dense residential lattice |
| `Dense` | `> 9.5%` | the core's arterials and ring collectors |
| `None` | — | outside the world |

The thresholds are calibrated to the default `RoadSpacing` = 24 (a dense-grid chunk carries
6.15%-9.16% lattice). The **palette is the client's**, not the protocol's. Water is not a class
of its own: it rides the lattice, so it is already inside the built fraction, and it also
speckles roadless nature at ~2%, which cannot form a distinguishable class at this resolution.

A client that does not recognise `overviewEncodingVersion` refuses the raster cleanly. The chunk
payload is unchanged by this version, so a client's chunk cache is **not** purged by it — only the
overview needs re-fetching.
