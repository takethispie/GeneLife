import type {
  MapChunk,
  MapChunkBatch,
  MapManifest,
  MapOverview,
  MapOverviewRun,
  MapTileRun,
  OverviewClass
} from "../../contracts/hub";
import { MAP_OVERVIEW_ENCODING_VERSION } from "../../contracts/hub";
import type { ChunkRect } from "../../simulation/map/chunk-protocol";
import type { MapTransport } from "../../simulation/map/map-session";

const CHUNK = 64;
const DEFAULT_SIZE = 1024;
const SPEC_HASH = "fixture-stream";

type FixtureTerrain = "Land" | "Road" | "Water";

/**
 * A deterministic, procedural, chunk-streamed world used ONLY by fixture mode
 * (`?fixtures=1&streaming=1`). It lets the two-tier viewport be driven end to end
 * in a browser with no server: the manifest, the coarse overview and the chunks
 * are all synthesised from one pure terrain function, exactly the shape the server
 * serves — never a materialised whole-map array.
 *
 * It is deliberately larger than one chunk so the streaming path (multi-chunk
 * requests, the zoom gate, the cartogram) is actually exercised.
 */
export function createFixtureMapTransport(size = DEFAULT_SIZE): MapTransport {
  const half = size / 2;
  const chunksPerSide = size / CHUNK;

  const manifest: MapManifest = {
    hasMap: true,
    specHash: SPEC_HASH,
    width: size,
    height: size,
    chunkSize: CHUNK,
    tileEncodingVersion: 1,
    minX: -half,
    minY: -half,
    maxX: half - 1,
    maxY: half - 1,
    chunksPerSideX: chunksPerSide,
    chunksPerSideY: chunksPerSide
  };

  return {
    fetchManifest: () => Promise.resolve(manifest),
    fetchOverview: () => Promise.resolve(buildOverview(size, chunksPerSide)),
    fetchChunks: (rect: ChunkRect, specHash?: string) =>
      Promise.resolve(buildBatch(rect, size, specHash ?? SPEC_HASH))
  };
}

function terrainAt(x: number, y: number, size: number): FixtureTerrain {
  const half = size / 2;
  // A lake in the upper-right quadrant.
  const lx = x - half * 0.45;
  const ly = y - half * 0.45;
  const lakeRadius = size * 0.14;
  if (lx * lx + ly * ly < lakeRadius * lakeRadius) return "Water";
  // A road grid every 16 tiles.
  if (mod(x, 16) === 0 || mod(y, 16) === 0) return "Road";
  return "Land";
}

function flagString(terrain: FixtureTerrain): string {
  if (terrain === "Water") return "Water";
  if (terrain === "Road") return "Land, Road";
  return "Land";
}

function buildOverview(size: number, chunksPerSide: number): MapOverview {
  const cells: MapOverviewRun[] = [];
  for (let row = 0; row < chunksPerSide; row++) {
    // One built-density class per chunk, sampled on a 5×5 grid inside the chunk.
    const classes: OverviewClass[] = [];
    for (let col = 0; col < chunksPerSide; col++) {
      const baseX = -size / 2 + col * CHUNK;
      const baseY = -size / 2 + row * CHUNK;
      classes.push(chunkClass(baseX, baseY, size));
    }
    // RLE the row of classes.
    let start = 0;
    for (let col = 1; col <= classes.length; col++) {
      if (col === classes.length || classes[col] !== classes[start]) {
        cells.push({ row, start, length: col - start, class: classes[start]! });
        start = col;
      }
    }
  }
  return {
    specHash: SPEC_HASH,
    overviewEncodingVersion: MAP_OVERVIEW_ENCODING_VERSION,
    chunkSize: CHUNK,
    width: size,
    height: size,
    columns: chunksPerSide,
    rows: chunksPerSide,
    cells
  };
}

function chunkClass(baseX: number, baseY: number, size: number): OverviewClass {
  let built = 0;
  for (let sy = 0; sy < 5; sy++) {
    for (let sx = 0; sx < 5; sx++) {
      const x = baseX + Math.floor(((sx + 0.5) / 5) * CHUNK);
      const y = baseY + Math.floor(((sy + 0.5) / 5) * CHUNK);
      if (terrainAt(x, y, size) !== "Land") built++;
    }
  }
  const fraction = built / 25;
  if (fraction <= 0) return "Wild";
  if (fraction <= 0.055) return "Sparse";
  if (fraction <= 0.095) return "Settled";
  return "Dense";
}

function buildBatch(rect: ChunkRect, size: number, specHash: string): MapChunkBatch {
  const chunks: MapChunk[] = [];
  for (let cy = rect.cyMin; cy <= rect.cyMax; cy++) {
    for (let cx = rect.cxMin; cx <= rect.cxMax; cx++) {
      chunks.push(buildChunk(cx, cy, size));
    }
  }
  return {
    specHash,
    tileEncodingVersion: 1,
    chunkSize: CHUNK,
    minX: -size / 2,
    minY: -size / 2,
    maxX: size / 2 - 1,
    maxY: size / 2 - 1,
    chunks,
    buildings: []
  };
}

function buildChunk(cx: number, cy: number, size: number): MapChunk {
  const baseX = -size / 2 + cx * CHUNK;
  const baseY = -size / 2 + cy * CHUNK;
  const tiles: MapTileRun[] = [];
  for (let ly = 0; ly < CHUNK; ly++) {
    let runStart = 0;
    let runTerrain = terrainAt(baseX, baseY + ly, size);
    for (let lx = 1; lx <= CHUNK; lx++) {
      const terrain = lx === CHUNK ? runTerrain : terrainAt(baseX + lx, baseY + ly, size);
      if (lx === CHUNK || terrain !== runTerrain) {
        tiles.push({ x: runStart, y: ly, length: lx - runStart, flags: flagString(runTerrain) });
        runStart = lx;
        runTerrain = terrain;
      }
    }
  }
  return { cx, cy, tiles };
}

function mod(value: number, m: number): number {
  return ((value % m) + m) % m;
}
