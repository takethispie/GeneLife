import { Sprite, Texture, type Container } from "pixi.js";
import type { Camera } from "../camera";
import type { MapManifest } from "../../contracts/hub";
import type { DecodedMap } from "../../simulation/map/rle-decoder";
import type { ChunkCache } from "../../simulation/map/chunk-cache";
import type { TileRect } from "../../simulation/map/chunk-protocol";
import { chunkOrigin, tileToChunk } from "../../simulation/map/chunk-protocol";
import { tileVisualAt } from "./tileset";
import { TileVisualCache } from "./tile-visual-cache";
import { DisplayPool } from "../pools";

export interface TileLayerStats {
  tiles: number;
  roads: number;
}

/**
 * Batched terrain and road sprites. Only visible tiles acquire pool objects, so
 * panning reuses sprites instead of rebuilding the world.
 */
export class TileLayer {
  private readonly terrainPool: DisplayPool<Sprite>;
  private readonly roadPool: DisplayPool<Sprite>;
  private readonly visualCache = new TileVisualCache();

  constructor(
    terrain: Container,
    roads: Container,
    texture: Texture = Texture.WHITE
  ) {
    this.terrainPool = new DisplayPool(() => {
      const sprite = new Sprite(texture);
      sprite.anchor.set(0.5);
      terrain.addChild(sprite);
      return sprite;
    });
    this.roadPool = new DisplayPool(() => {
      const sprite = new Sprite(texture);
      sprite.anchor.set(0.5);
      roads.addChild(sprite);
      return sprite;
    });
  }

  render(map: DecodedMap, camera: Camera): TileLayerStats {
    const rect = camera.visibleTileRect(map);
    const tileSize = map.tileSize;
    const cache = this.visualCache;
    cache.ensure(map);
    let roadCount = 0;

    this.terrainPool.begin();
    this.roadPool.begin();

    for (let y = rect.minY; y <= rect.maxY; y++) {
      for (let x = rect.minX; x <= rect.maxX; x++) {
        const index = cache.indexOf(map, x, y);
        const worldX = x * tileSize;
        const worldY = y * tileSize;

        const ground = this.terrainPool.acquire();
        ground.position.set(worldX, worldY);
        ground.width = tileSize;
        ground.height = tileSize;
        ground.tint = cache.terrain[index] ?? 0x2f5d3a;
        ground.alpha = 1;

        if (cache.road[index] === 1) {
          const road = this.roadPool.acquire();
          road.position.set(worldX, worldY);
          road.width = tileSize * ((cache.scaleX[index] ?? 100) / 100);
          road.height = tileSize * ((cache.scaleY[index] ?? 100) / 100);
          road.tint = cache.roadColor[index] ?? 0x4c5158;
          road.alpha = 0.95;
          roadCount++;
        }
      }
    }

    this.terrainPool.end();
    this.roadPool.end();

    return {
      tiles: this.terrainPool.activeCount,
      roads: roadCount
    };
  }

  /**
   * The streamed tier: draw only the tiles of chunks that are RESIDENT for the
   * current viewport rect. A chunk that is not loaded yet is simply skipped, so a
   * slow or failed request leaves the cartogram showing underneath instead of a
   * wrong or blank tile. Iterating per chunk (not per tile) makes the residency
   * test one lookup per 64×64 block rather than one per tile.
   */
  renderStreaming(
    cache: ChunkCache,
    manifest: MapManifest,
    viewportTiles: TileRect,
    seed: number
  ): TileLayerStats {
    const tileSize = 1;
    const readFlags = (x: number, y: number): number => {
      const address = tileToChunk(x, y, manifest.minX, manifest.minY, manifest.chunkSize);
      const chunk = cache.get(address.cx, address.cy);
      if (chunk === null) return 0;
      const lx = x - chunkOrigin(manifest.minX, address.cx, manifest.chunkSize);
      const ly = y - chunkOrigin(manifest.minY, address.cy, manifest.chunkSize);
      if (lx < 0 || ly < 0 || lx >= chunk.chunkSize || ly >= chunk.chunkSize) return 0;
      return chunk.flags[ly * chunk.chunkSize + lx] ?? 0;
    };

    const start = tileToChunk(viewportTiles.minX, viewportTiles.minY, manifest.minX, manifest.minY, manifest.chunkSize);
    const end = tileToChunk(viewportTiles.maxX, viewportTiles.maxY, manifest.minX, manifest.minY, manifest.chunkSize);

    this.terrainPool.begin();
    this.roadPool.begin();
    let roadCount = 0;

    for (let cy = start.cy; cy <= end.cy; cy++) {
      for (let cx = start.cx; cx <= end.cx; cx++) {
        const chunk = cache.get(cx, cy);
        if (chunk === null) continue;
        const ox = chunkOrigin(manifest.minX, cx, manifest.chunkSize);
        const oy = chunkOrigin(manifest.minY, cy, manifest.chunkSize);
        for (let ly = 0; ly < chunk.chunkSize; ly++) {
          const y = oy + ly;
          if (y < viewportTiles.minY || y > viewportTiles.maxY) continue;
          for (let lx = 0; lx < chunk.chunkSize; lx++) {
            const x = ox + lx;
            if (x < viewportTiles.minX || x > viewportTiles.maxX) continue;
            const visual = tileVisualAt(readFlags, x, y, seed);
            const worldX = x * tileSize;
            const worldY = y * tileSize;

            const ground = this.terrainPool.acquire();
            ground.position.set(worldX, worldY);
            ground.width = tileSize;
            ground.height = tileSize;
            ground.tint = visual.terrainColor;
            ground.alpha = visual.terrainAlpha;

            if (visual.road) {
              const road = this.roadPool.acquire();
              road.position.set(worldX, worldY);
              road.width = tileSize * visual.roadScaleX;
              road.height = tileSize * visual.roadScaleY;
              road.tint = visual.roadColor;
              road.alpha = 0.95;
              roadCount++;
            }
          }
        }
      }
    }

    this.terrainPool.end();
    this.roadPool.end();

    return { tiles: this.terrainPool.activeCount, roads: roadCount };
  }

  /** Clears both pools: used when the zoom gate suppresses the tile tier. */
  clear(): void {
    this.terrainPool.begin();
    this.terrainPool.end();
    this.roadPool.begin();
    this.roadPool.end();
  }

  destroy(): void {
    this.terrainPool.destroy();
    this.roadPool.destroy();
  }
}
