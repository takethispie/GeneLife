import type { MapManifest } from "../../contracts/hub";
import {
  chunksForTileRect,
  type ChunkRect,
  type TileRect,
  chunkOrigin
} from "./chunk-protocol";

/**
 * The world manifest geometry the viewport maths reads. Keeping this narrow means
 * the viewport never reaches for a manifest field it does not use, and the
 * functions stay pure and testable.
 */
export type ManifestGeometry = Pick<
  MapManifest,
  "minX" | "minY" | "maxX" | "maxY" | "chunkSize" | "chunksPerSideX" | "chunksPerSideY"
>;

/** The camera inputs the viewport derivation needs, in world units. */
export interface CameraViewInput {
  /** Camera centre in world units (1 world unit = 1 tile at `MapOptions.TileSize = 1`). */
  centerX: number;
  centerY: number;
  /** Rendered pixels per world unit (camera zoom × tile size). */
  pixelsPerTile: number;
  screenWidth: number;
  screenHeight: number;
}

/**
 * The ONE viewport rect, shared by the chunk request and the entity fence, so
 * entry/exit cannot tear at the viewport edge (chunk-cache-design.md §4, E-7).
 *
 * `tiles` is the camera rect expanded by a prefetch ring and snapped to the chunk
 * grid; `chunks` is derived from it with no round trip (E-6); `showTiles` is the
 * zoom gate — below the point where a tile is sub-legible the client stops
 * requesting Tier-B chunks and the cartogram carries the view (chunk-cache-design
 * §4.5).
 */
export interface MapViewport {
  tiles: TileRect;
  chunks: ChunkRect;
  /** False when zoomed out far enough that a tile would be sub-legible (Tier A only). */
  showTiles: boolean;
  /** Rendered pixels per tile at this zoom, for the debug overlay. */
  pixelsPerTile: number;
}

/**
 * Below this rendered size a tile is not legible, so the tile tier is suppressed
 * and the cartogram carries the whole-map view. A *tile*, not a chunk: gating on
 * the chunk (64×) would let a 32 000-tile world request the whole grid at the
 * whole-map fit zoom, which is exactly the failure the two-tier split removes.
 */
export const MIN_TILE_PIXELS = 6;

/**
 * Derive the viewport from the camera. The rect is snapped outward to the chunk
 * grid (so tile and entity scoping coincide), clamped to the world, and the chunk
 * set is computed without a network round trip.
 */
export function computeViewport(
  camera: CameraViewInput,
  manifest: ManifestGeometry,
  prefetchChunks = 1,
  minTilePixels = MIN_TILE_PIXELS
): MapViewport {
  const pixelsPerTile = camera.pixelsPerTile <= 0 ? 1 : camera.pixelsPerTile;
  const halfWorldX = camera.screenWidth / (2 * pixelsPerTile);
  const halfWorldY = camera.screenHeight / (2 * pixelsPerTile);

  // World units == tiles (TileSize 1), so the half-extent is also half a tile count.
  const ring = Math.max(0, prefetchChunks) * manifest.chunkSize;

  const minX = Math.floor(camera.centerX - halfWorldX) - ring;
  const minY = Math.floor(camera.centerY - halfWorldY) - ring;
  const maxX = Math.ceil(camera.centerX + halfWorldX) + ring;
  const maxY = Math.ceil(camera.centerY + halfWorldY) + ring;

  const tiles: TileRect = {
    minX: clamp(alignDownWorld(minX, manifest.minX, manifest.chunkSize), manifest.minX, manifest.maxX),
    minY: clamp(alignDownWorld(minY, manifest.minY, manifest.chunkSize), manifest.minY, manifest.maxY),
    maxX: clamp(alignUpWorld(maxX + 1, manifest.minX, manifest.chunkSize) - 1, manifest.minX, manifest.maxX),
    maxY: clamp(alignUpWorld(maxY + 1, manifest.minY, manifest.chunkSize) - 1, manifest.minY, manifest.maxY)
  };

  return {
    tiles,
    chunks: chunksForTileRect(tiles, manifest),
    showTiles: pixelsPerTile >= minTilePixels,
    pixelsPerTile
  };
}

/** True when a building intersects the viewport's tile rect (axis-aligned, inclusive). */
export function intersectsViewport<T extends { x: number; y: number; width: number; height: number }>(
  rect: TileRect,
  entity: T
): boolean {
  return (
    entity.x <= rect.maxX &&
    entity.x + entity.width - 1 >= rect.minX &&
    entity.y <= rect.maxY &&
    entity.y + entity.height - 1 >= rect.minY
  );
}

/** The subset of `entities` fenced to the viewport's rect — the SAME rect the tiles were scoped by. */
export function entitiesInViewport<T extends { x: number; y: number; width: number; height: number }>(
  rect: TileRect,
  entities: Iterable<T>
): T[] {
  const inside: T[] = [];
  for (const entity of entities) if (intersectsViewport(rect, entity)) inside.push(entity);
  return inside;
}

/** The world tile at the min corner of a chunk (re-exported convenience). */
export function viewportChunkOrigin(worldMin: number, chunk: number, chunkSize: number): number {
  return chunkOrigin(worldMin, chunk, chunkSize);
}

function alignDownWorld(value: number, worldMin: number, step: number): number {
  const relative = value - worldMin;
  return worldMin + relative - (((relative % step) + step) % step);
}

function alignUpWorld(value: number, worldMin: number, step: number): number {
  return alignDownWorld(value + step - 1, worldMin, step);
}

function clamp(value: number, min: number, max: number): number {
  return Math.min(Math.max(value, min), max);
}
