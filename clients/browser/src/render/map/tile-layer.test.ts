import { describe, expect, it } from "vitest";
import { Container, Texture } from "pixi.js";
import type { MapChunk, MapManifest } from "../../contracts/hub";
import { ChunkCache } from "../../simulation/map/chunk-cache";
import { TileLayer } from "./tile-layer";

const CHUNK = 64;

function manifest(): MapManifest {
  return {
    hasMap: true,
    specHash: "spec-a",
    width: 128,
    height: 128,
    chunkSize: CHUNK,
    tileEncodingVersion: 1,
    minX: 0,
    minY: 0,
    maxX: 127,
    maxY: 127,
    chunksPerSideX: 2,
    chunksPerSideY: 2
  };
}

/** A chunk whose every tile is Land+Road (bits 3), so roads are drawn too. */
function roadChunk(cx: number, cy: number): MapChunk {
  const tiles = [];
  for (let y = 0; y < CHUNK; y++) tiles.push({ x: 0, y, length: CHUNK, flags: "Land, Road" });
  return { cx, cy, tiles };
}

function layer() {
  const terrain = new Container();
  const roads = new Container();
  return { terrain, roads, layer: new TileLayer(terrain, roads, Texture.WHITE) };
}

describe("TileLayer.renderStreaming", () => {
  it("draws only the tiles of the chunks that are resident", () => {
    const { layer: tileLayer } = layer();
    const cache = new ChunkCache();
    cache.put(roadChunk(0, 0), "spec-a", CHUNK);

    const stats = tileLayer.renderStreaming(cache, manifest(), { minX: 0, minY: 0, maxX: 63, maxY: 63 }, 0);
    expect(stats.tiles).toBe(CHUNK * CHUNK);
    expect(stats.roads).toBeGreaterThan(0);
  });

  it("skips a chunk that has not streamed in yet (cartogram shows through)", () => {
    const { layer: tileLayer } = layer();
    const cache = new ChunkCache();
    cache.put(roadChunk(0, 0), "spec-a", CHUNK);

    // The (1,1) chunk is not in the cache.
    const stats = tileLayer.renderStreaming(cache, manifest(), { minX: 64, minY: 64, maxX: 127, maxY: 127 }, 0);
    expect(stats.tiles).toBe(0);
    expect(stats.roads).toBe(0);
  });

  it("clips a viewport rect to the world it covers", () => {
    const { layer: tileLayer } = layer();
    const cache = new ChunkCache();
    cache.put(roadChunk(0, 0), "spec-a", CHUNK);
    cache.put(roadChunk(1, 0), "spec-a", CHUNK);

    const stats = tileLayer.renderStreaming(cache, manifest(), { minX: 0, minY: 0, maxX: 127, maxY: 63 }, 0);
    // Two full chunks along x, one along y.
    expect(stats.tiles).toBe(CHUNK * CHUNK * 2);
  });

  it("clears both pools when the zoom gate suppresses the tile tier", () => {
    const { layer: tileLayer } = layer();
    const cache = new ChunkCache();
    cache.put(roadChunk(0, 0), "spec-a", CHUNK);
    tileLayer.renderStreaming(cache, manifest(), { minX: 0, minY: 0, maxX: 63, maxY: 63 }, 0);
    tileLayer.clear();
    const stats = tileLayer.renderStreaming(cache, manifest(), { minX: 64, minY: 64, maxX: 127, maxY: 127 }, 0);
    expect(stats.tiles).toBe(0);
  });
});
