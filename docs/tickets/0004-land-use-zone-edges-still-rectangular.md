# Land-use zone edges still read as rectangles on the client map

- **Status:** open
- **PR:** —

## Context

The PO looks at the running client and still sees the terrain as large axis-aligned rectangles
(a green plate, a tan plate, a grey plate), despite the land-use zone warp that shipped in #311
(generator 14) and the 16-tiles-per-cell ground raster that shipped in #324 / #178.

The cause is three numbers that do not line up:

| what | value | where |
|---|---|---|
| zone lattice | `BlockTiles = 32` | a whole 32x32-tile block shares **one** zone — `LandUseBuilder` (`bt = options.BlockTiles`), `LandUseModel.BlockIndexOf` |
| boundary warp | `ZoneWarpAmplitudeTiles = 7` (coarse, wavelength 128) + `ZoneWarpFineAmplitudeTiles = 3` (wavelength ~32) | `Genelife.Domain/Map/Generation/Zoning/ZoneOptions.cs` |
| ground raster the client draws | **16 tiles per cell** | `GET /api/map/landuse` → `tilesPerPixel: 16` |

**The warp is smaller than a raster pixel.** A boundary can only deviate ~3-7 tiles, while the
client quantises the ground to16-tile cells, so every deviation lands inside the same cell edge and
the edge renders dead straight at the pixel boundary. The rectangle is the **raster's pitch**, not
the zone's shape. Underneath that, a zone is a stack of whole 32-tile blocks by construction: the
class is decided per block (an argmax over the block score), so a district was never anything but a
rectangle — the warp was designed as "the lattice, deformed at the edges" and never had the
amplitude to reshape a region.

## Options

**A. Raise the warp above the raster pitch — the parameter dial, no new data. (recommended)**
Coarse amplitude `7 -> 24`, fine `3 -> 8`, coarse wavelength `128 -> 96`. Edges then bend by ~1.5
raster cells, so the zigzag is visible at 16 tiles/pixel and a district's outline stops reading as
a rectangle. Touches `ZoneOptions` only; every consumer (`Rasteriser`, `RoadNetworkBuilder`,
`LotZoningPass`) keeps working, but roads and lots shift with the zones, so it needs a generator
version bump. If the edges still read as rectangles afterwards, that result itself proves the
32-tile lattice (option C) is the cause and not the amplitude.

**B. Finer raster plus a smaller amplitude.**
8 tiles/cell *and* amplitude ~12. Sharper edges, but the wire payload roughly doubles again (the
16-tiles/cell raster is already ~1.68 MB with RLE).

**C. Drop the block lattice entirely.**
Classify per tile from continuous fields instead of a per-block argmax. This is the honest answer
for "no rectangles anywhere", and the largest change: it rewrites the authority `Blocks` array that
the manifest, the spec hash, roads and lots all derive from.

## Acceptance

Observable statements, judged by the PO's eye on a capture of the running client:

- At the opening zoom, a district boundary is visibly not an axis-aligned run of one raster cell:
  it deviates by at least one cell across a district's width, and no single straight edge spans
  more than ~20 cells without a step or bend.
- The ground still matches the palette (`--verify-map-colours` keeps passing) and the minimap is
  unchanged in character.
- Zones remain contiguous: isolated single-cell specs stay under the existing contiguity guard, and
  roads and lots still resolve to a zone.
- The client needs no rebuild for an amplitude-only change (option A): it reads a new raster and a
  new `specHash`.
- `GeneratorVersion` moves for options A/B/C, because the world genuinely changes; `specHash` must
  therefore change too, and that is expected rather than a defect.

## References

- `Genelife.Domain/Map/Generation/Zoning/ZoneOptions.cs` — `BlockTiles`, `ZoneWarpAmplitudeTiles`,
  `ZoneWarpFineAmplitudeTiles`, the two wavelengths
- `Genelife.Domain/Map/Generation/Zoning/LandUseModel.cs` — `ClassifyAt` (warped lookup),
  `ClassifyBlockAt` (the undeflected lattice), `ZoneWarp`
- `Genelife.Domain/Map/Generation/Zoning/LandUseBuilder.cs` — the per-block pass and its argmax
- `Genelife.Application/Services/SimulationEngine.cs` — `BuildMapLandUse`, the 16-tiles/cell raster
