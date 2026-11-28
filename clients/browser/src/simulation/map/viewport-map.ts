import type { MapBuilding, MapManifest } from "../../contracts/hub";
import type { DecodedMap } from "./rle-decoder";
import type { MapSession } from "./map-session";
import type { MapViewport } from "./map-viewport";
import { chunkOrigin, tileToChunk } from "./chunk-protocol";

/**
 * A viewport-scoped `DecodedMap`: the window of the world the camera can see,
 * assembled from the resident chunks plus the buildings the server scoped to the
 * SAME rect. This is what downstream consumers (targeting, selection, the render
 * loop) read — a moving window, never the whole 32000² world. Tiles in chunks not
 * yet resident read as `0` (no flags) and are simply not drawn by the chunk tile
 * layer, so a missing chunk degrades to the cartogram instead of a wrong tile.
 */
export function buildViewportMap(session: MapSession, viewport: MapViewport): DecodedMap | null {
  const manifest = session.manifest;
  if (manifest === null || !manifest.hasMap) return null;

  const { minX, minY, maxX, maxY } = viewport.tiles;
  const width = maxX - minX + 1;
  const height = maxY - minY + 1;
  if (width <= 0 || height <= 0) return null;

  const flags = new Uint8Array(width * height);

  for (let y = minY; y <= maxY; y++) {
    for (let x = minX; x <= maxX; x++) {
      const address = tileToChunk(x, y, manifest.minX, manifest.minY, manifest.chunkSize);
      const chunk = session.cache.get(address.cx, address.cy);
      if (chunk === null) continue;
      const ox = chunkOrigin(manifest.minX, address.cx, manifest.chunkSize);
      const oy = chunkOrigin(manifest.minY, address.cy, manifest.chunkSize);
      const localX = x - ox;
      const localY = y - oy;
      if (localX < 0 || localY < 0 || localX >= chunk.chunkSize || localY >= chunk.chunkSize) continue;
      flags[(y - minY) * width + (x - minX)] = chunk.flags[localY * chunk.chunkSize + localX] ?? 0;
    }
  }

  return {
    mapId: manifest.specHash,
    version: 1,
    seed: seedFromSpec(manifest),
    width,
    height,
    tileSize: 1,
    minX,
    minY,
    maxX,
    maxY,
    flags,
    buildings: indexBuildings(session.buildings)
  };
}

function indexBuildings(buildings: readonly MapBuilding[]): Map<number, MapBuilding> {
  const byId = new Map<number, MapBuilding>();
  for (const building of buildings) byId.set(building.networkId, building);
  return byId;
}

/** A stable numeric seed derived from the spec hash, for the tile variant pass. */
export function seedFromSpec(manifest: Pick<MapManifest, "specHash">): number {
  let hash = 2166136261;
  for (let i = 0; i < manifest.specHash.length; i++) {
    hash ^= manifest.specHash.charCodeAt(i);
    hash = Math.imul(hash, 16777619);
  }
  return Math.abs(hash | 0);
}
