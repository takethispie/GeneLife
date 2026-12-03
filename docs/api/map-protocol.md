# The map protocol - manifest, chunks, overview and land use

The world map is served over seven idempotent HTTP GET endpoints. Nothing viewport-shaped is
streamed as pixels: the server publishes the **world** and the **rule** for what to draw; the
client owns the pixels.

| Endpoint | Returns |
|---|---|
| `GET /api/map/manifest` | `MapManifest` - the world extent, the tile-encoding version, the chunk grid, the zoom-tier thresholds and the generator's land-use **palette**. Fetched once per session. |
| `GET /api/map/chunks?cxMin&cyMin&cxMax&cyMax[&specHash]` | `MapChunkBatch` - the RLE tiles (and the buildings) for one viewport's chunk rect, plus Layer A's sparse **building-id plane** per chunk. Every chunk also carries its `revision` (additive). |
| `GET /api/map/chunks/versions?x0&y0&x1&y1[&since=R]&specHash` | `MapChunkVersions` - the per-chunk **revisions** of one chunk rect: the dense grid for a cold client, or the deltas since `R` (or `unchanged: true`). No tiles. |
| `GET /api/map/overview[?specHash]` | `MapOverview` - the coarse whole-world raster, one built-density class per chunk (Tier A, encoding v2). |
| `GET /api/map/landuse[?specHash]` | `MapLandUse` - the coarse whole-world **land-use** raster, one palette fill index per chunk (Tier A ground colour, encoding v1). |
| `GET /api/map/buildings[?ids=a,b,c][&since=N]` | The building **index** (no `ids`) or the **batch detail read** (with `ids`) — Layer B, fetched only for what the player is looking at. |
| `GET /api/map/buildings/{networkId}` | One building's **detail** — Layer B, carrying a per-building `revision`. |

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
| `palette` | object | The generator's land-use palette: 49 fills (`index`, `family`, `variant`, `name`, `hex`, `rgb`). The client's colour authority — the ground is coloured from this table, never a client-side copy. `null` only against a pre-palette server, which the client renders as a stated no-data fallback. |

## Per-chunk revisions (`GET /api/map/chunks/versions`)

A viewport's tiles are cheap to *read* and expensive to *re-send*: a 15×10-chunk rect is ~2.4 MB
of runs. A client that already has them only needs to know **which chunks moved**. Every world
keeps one revision counter per chunk, fed from a single monotonic world counter
(`ChunkStore.RevisionOf`), and `/chunks/versions` publishes exactly that — no tiles, no generator
run, no building scan.

| Query | Answer |
|---|---|
| `x0&y0&x1&y1` (inclusive chunk rect) | Required; same 400/409 semantics as `/chunks`. |
| *(no `since`, or `since=0`)* | `grid`: the **dense** revisions, one inner row per chunk row (`y0..y1` outer, `x0..x1` inner — the client's own row-major order). `grid[cy - y0][cx - x0]`. |
| `since=R` (positive) | The **deltas**: `changed: [[cx, cy, revision], ...]` for every chunk whose revision is greater than `R` — or `{ ..., unchanged: true }` (no `grid`, no `changed`) when none moved. |
| `specHash` | Optional; a mismatch is the same `409 spec-mismatch` as `/chunks` — the client re-fetches the manifest. |

The body always carries `specHash`, `layoutVersion` and `now` (the world's current global edit
revision). **`now` is the client's next `since`**: poll with the previous `now`, apply the deltas,
store the new `now`. `since = 0` deliberately means "no revision yet" (the dense grid) rather than
"everything changed", so a cold client can seed its cache in one round trip.

**The chunk payload's `revision`** (additive on `MapChunk`) is the same number, so a client that
fetches a chunk stores `(specHash, cx, cy, revision)` and re-fetches only chunks the diff names.
`tileEncodingVersion` is unchanged — the tile bytes are untouched, so no cache is invalidated by
this channel.

**Cost.** O(chunks in range) int reads: measured on a 1024×640 world, a 15×10 dense grid is 498 B
and ~0.24 ms end to end, an `unchanged` answer 180 B and ~0.23 ms, against ~2.46 MB and ~48 ms for
the same rect's `/chunks`. There is deliberately no aggregate (max-revision) tree: a viewport poll
is a few hundred int reads, and a hierarchy is only worth building the day a far-zoom request is
**measured** as too expensive. The grid is 2D only — floors are a building property, not a map axis.

## Terrain mutation (`POST /api/map/edits`)

The world's ground can change after generation, and there is exactly **one path** by which it does:
a terrain **command**. A command is validated first and appended second, so a refused command
appends nothing and the journal never holds half an edit. The tile primitives (`ChunkStore.Write`)
are deliberately not exposed on the wire — they reject only what they cannot address.

```json
{ "minX": -20, "minY": -20, "maxX": -16, "maxY": -16, "value": "pave" }
```

`minX`/`minY`/`maxX`/`maxY` are an **inclusive rectangle in world tile coordinates** (`-50`-style
origin-centred coordinates, the same space `/chunks` uses). `value` is the closed vocabulary
`soil` (bare land) | `pave` (a road surface over land) | `water` | `none` | `occupied` | `reserved`.

Answer `200` on acceptance:

```json
{ "accepted": true, "editRevision": 25, "tilesChanged": 25, "chunksTouched": 1, "refusal": null }
```

**Terraforming is ground covers only** (PO ruling 2026-12-03): only `soil` and `pave` are applied.
`water` is refused by name because the water level is world-owned, and elevation is not a tile value
at all, so no command can express it. `occupied`/`reserved` are the map's sparse overlays, not
ground, and `none` is an empty tile.

A refusal is `422` with a structured body — a stable `code`, a human sentence, and the offending
tile or count. Nothing was written, so `editRevision` in the refusal body is the world's unchanged
revision:

```json
{
  "accepted": false,
  "editRevision": 0,
  "tilesChanged": 0,
  "chunksTouched": 0,
  "refusal": {
    "code": "occupied",
    "message": "Tile (-12,40) is inside a building footprint; paving under a building is out of scope.",
    "x": -12, "y": 40, "count": null
  }
}
```

| `code` | meaning |
|---|---|
| `invalid-rect` | `maxX < minX` or `maxY < minY`. |
| `out-of-bounds` | the rectangle is not wholly inside the world; `x`/`y` name the first offending tile and `count` how many are outside. |
| `not-ground-cover` | `water`, `occupied`, `reserved` or `none` — the message names the family. |
| `occupied` | a tile of the rectangle is inside a building footprint (Layer A); `x`/`y` name it. |
| `area-too-large` | more than **64 × 64 = 4 096 tiles** (one chunk) in one command; `count` is the rectangle's area. |
| `unknown-value` | `value` is not in the vocabulary above. |

Validation order is fixed: bounds, ground-cover value, building occupancy, area cap.

**Read-back uses the shipped channels.** `editRevision` is the world's new global revision — send it
back as `since` to `GET /api/map/chunks/versions` and the diff names exactly the chunks this command
touched (only tiles whose value actually changed are appended, so a repaint of the same value is an
accepted no-op that moves no revision). The chunk payload then carries the new tiles and the bumped
per-chunk `revision`; `specHash` never changes, because an edit is a revision and not a
regeneration. Policy is the map-create one (`Admin`).

**Deviation, stated:** the call is synchronous and answers `200` with the applied result. The
`202 Accepted + /api/commands/{id}` shape is V7-T2's contract and does not exist in this codebase
yet; inventing it here would be a second, half-built command lifecycle.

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

## `MapLandUse` and its encoding version

The overview publishes a built-**density** class — *where the town is*. It is not a land-use
class, so a client rendering it cannot show the visual target's ~50-fill organic ground
(`docs/archive/world-generation/visual-target.png`): at whole-world zoom the cartogram is five
classes, mostly `Wild`. `GET /api/map/landuse` is the missing channel — the generator's own
**land use** (*what the ground is*), on the **same grid** as the overview (one cell per 64-tile
chunk, row-major RLE, fetched once when the map opens, stable for a `specHash`), so a client
indexes the two rasters identically.

**Encoding v1 (`landUseEncodingVersion`, `MapChunkProtocol.LandUseEncodingVersion`).** Each cell
carries `fill`, the **0-based index into the manifest's palette** (`MapManifest.palette.fills`,
published since t_41e218e0 / PR #210):

```
colour[cell] = manifest.palette.fills[cell.fill].rgb
```

The fill is the generator's own `LandUsePalette.FillAt` for the chunk's **centre tile** — the
pass-7 land-use zone, the terrain's **per-tile** natural cover and substrate (`NaturalCoverAt` /
`NaturalSubstrateAt`, card t_1b1372b8), and the palette's own positional noise — so the client
invents nothing and the coarse raster and the eventual per-tile ground cannot disagree. The
`< 3 %` water and `< 1 %` urban cells of the current production world
(16000², seed 1) do not vanish to a majority like the old dominant-terrain raster: **measured 43
of 49 fills across 12 of 13 families**, against the overview's five classes.

The cover is resolved at the tile, not read off the coarse biome region: a region's biome is a
band of the climate field, and pass 4's temperature is a linear ramp, so a band edge is a straight
line across the map. Sampling that edge into the raster is what made the whole canvas read as four
axis-aligned rectangles (the defect card t_1b1372b8 fixed); the per-tile cover moves the edge with
a domain warp, so the patch boundaries wander. Measured on the same world: adjacent 64-tile cells
whose family differs **19.2 % → 28.1 %**, longest dead-straight boundary **2112 → 960 tiles**.

The raster is **high-entropy** — the fill changes almost every chunk (the palette's grain is the
same 64-tile wavelength as a chunk), so unlike the mostly-`Wild` overview it does not
run-length-compress: measured **~1.6 MB** of JSON for the 250×250 grid, fetched once per session
(still 0.0002 % of the per-tile payload option 3 would re-ship, which stays rejected).

A client that does not recognise `landUseEncodingVersion` refuses the raster cleanly. Independent of
`overviewEncodingVersion` and `tileEncodingVersion`: neither a client's cartogram nor its chunk
cache is purged by this channel. Failure semantics match the overview (`409` no-map, `409`
`spec-mismatch`).

## The two layers, and why the seam is split

A client draws the map from two layers with deliberately different invalidation rates:

- **Layer A — occupancy.** *There is a building at this tile, and it is id X.* Immutable within a
  world revision, so a chunk can be cached for hours.
- **Layer B — detail.** *Everything else a building knows* — floors, owner, residents, condition.
  Changes while the player looks at it, so it is fetched per building on its own short TTL.

Putting a volatile field on the chunk DTO would put it in the streaming payload every time the map
moves; putting occupancy in the detail store would re-fetch geometry on every hover. The split is
what keeps both caches honest.

### `MapChunk.buildingIds` — the sparse occupancy plane

Each chunk carries **one entry per BUILDING whose anchor tile lies in the chunk** (never per tile,
never a dense grid):

```json
"buildingIds": [ { "tileIndex": 1234, "buildingId": 60431 }, ... ]
```

- `tileIndex` is the chunk-local row-major index of the building's anchor tile,
  `(anchorY - chunkMinY) * chunkSize + (anchorX - chunkMinX)` — `0 .. ChunkSize²-1`.
- The bound is the building count: a 40-building chunk is 40 entries (~1.4 KB of verbose JSON,
  measured **≤ 64 B/building**), against 16 KB for a dense `int[4096]`.
- Entries are sorted by `tileIndex`, so the payload is byte-stable for a given
  `(specHash, cx, cy)`.
- A footprint that straddles a chunk edge is listed only in the chunk that holds its ANCHOR —
  the anchor addresses the building to the chunk, the footprint answers "is this tile inside it".

**`null`/absent means "this server does not publish a plane"; an EMPTY array means "this chunk
holds no buildings".** The current server always publishes the plane, so a chunk with no buildings
carries an empty list, never `null`. The client distinguishes the two: an empty plane is
authoritative (the tile is empty ground), an absent plane falls back to the placement list
(`GET /api/map/buildings`).

The client decoder (`OccupancyPlane.Decode`) fails closed on an out-of-chunk anchor, a duplicate
anchor tile and a zero id — the same E-9 rule the tile RLE follows.

### `GET /api/map/buildings?ids=a,b,c[&since=N]` — the batch detail read

The index form (no `ids`) is unchanged: every placement in the world, fetched once at map open.

With `ids`, the endpoint answers the details of exactly those buildings in one call — the hovered +
selected + neighbour set — instead of one coalesced GET per id. Unknown ids are **skipped, never a
404** (a mixed known/unknown set answers the known subset), the request order is preserved and
duplicates are collapsed. With `since=N`, only buildings whose per-building `revision` is
**greater** than `N` are returned; the filter also applies to the index when `since` is sent
without `ids`, so a whole-screen read can use one number.

### Per-building `revision`

Every detail carries `revision`: one int per building, `1` when first observed and incremented by
the first read that sees an attribute change. `0` means "not published" (an older server) and is
never a real revision. It is the invalidation key for a client's detail cache: a payload with a
different revision than the cached record replaces that record even inside its TTL, without purging
the chunk cache.

The change detector fingerprints the building's **component** attributes, not merely the fields the
DTO carries today, so a write to a not-yet-published attribute (`condition` today;
`floors`/`residents` when they land) still moves the revision. Two reads of a quiet building return
the same int; two reads around an attribute write differ.
