import { describe, expect, it } from "vitest";
import type { MapBuilding, MapChunk, MapChunkBatch, MapManifest, MapOverview } from "../../contracts/hub";
import { MAP_OVERVIEW_ENCODING_VERSION } from "../../contracts/hub";
import { CHUNK_SIZE } from "./chunk-protocol";
import { computeViewport } from "./map-viewport";
import { MapSession, type MapTransport } from "./map-session";
import { buildViewportMap, seedFromSpec } from "./viewport-map";

function manifest(): MapManifest {
  return {
    hasMap: true,
    specHash: "spec-a",
    width: 32000,
    height: 32000,
    chunkSize: CHUNK_SIZE,
    tileEncodingVersion: 1,
    minX: -16000,
    minY: -16000,
    maxX: 15999,
    maxY: 15999,
    chunksPerSideX: 500,
    chunksPerSideY: 500
  };
}

function overview(): MapOverview {
  return {
    specHash: "spec-a",
    overviewEncodingVersion: MAP_OVERVIEW_ENCODING_VERSION,
    chunkSize: CHUNK_SIZE,
    width: 32000,
    height: 32000,
    columns: 2,
    rows: 2,
    cells: [
      { row: 0, start: 0, length: 2, class: "Settled" },
      { row: 1, start: 0, length: 2, class: "Wild" }
    ]
  };
}

class StubTransport implements MapTransport {
  fetchManifest() {
    return Promise.resolve(manifest());
  }
  fetchOverview() {
    return Promise.resolve(overview());
  }
  fetchChunks(rect: { cxMin: number; cyMin: number; cxMax: number; cyMax: number }, specHash?: string) {
    const chunks: MapChunk[] = [];
    for (let cy = rect.cyMin; cy <= rect.cyMax; cy++) {
      for (let cx = rect.cxMin; cx <= rect.cxMax; cx++) {
        const tiles = [];
        for (let y = 0; y < CHUNK_SIZE; y++) tiles.push({ x: 0, y, length: CHUNK_SIZE, flags: "Land, Road" });
        chunks.push({ cx, cy, tiles });
      }
    }
    const buildings: MapBuilding[] = [
      { networkId: 1, kind: "house", name: "A", district: "A", x: 0, y: 0, width: 2, height: 2, entryX: 0, entryY: 2 }
    ];
    const batch: MapChunkBatch = {
      specHash: specHash ?? "spec-a",
      tileEncodingVersion: 1,
      chunkSize: CHUNK_SIZE,
      minX: -16000,
      minY: -16000,
      maxX: 15999,
      maxY: 15999,
      chunks,
      buildings
    };
    return Promise.resolve(batch);
  }
}

describe("buildViewportMap", () => {
  it("assembles a moving window from the resident chunks only", async () => {
    const session = new MapSession(new StubTransport());
    await session.open();
    const view = computeViewport(
      { centerX: 0, centerY: 0, pixelsPerTile: 32, screenWidth: 1280, screenHeight: 720 },
      manifest(),
      1
    );
    await session.loadViewport(view);

    const map = buildViewportMap(session, view);
    expect(map).not.toBeNull();
    if (map === null) return;

    // The window is exactly the viewport rect, never the whole world.
    expect(map.minX).toBe(view.tiles.minX);
    expect(map.maxX).toBe(view.tiles.maxX);
    expect(map.width).toBe(view.tiles.maxX - view.tiles.minX + 1);

    // A tile inside the first chunk carries Land|Road (1 | 2 = 3).
    expect(map.flags[0]).toBe(3);
    // Buildings from the batch are indexed by network id.
    expect(map.buildings.get(1)?.name).toBe("A");
    expect(map.tileSize).toBe(1);
  });

  it("returns null when no manifest is open", () => {
    const session = new MapSession(new StubTransport());
    const view = computeViewport(
      { centerX: 0, centerY: 0, pixelsPerTile: 32, screenWidth: 1280, screenHeight: 720 },
      manifest(),
      1
    );
    expect(buildViewportMap(session, view)).toBeNull();
  });

  it("derives a stable numeric seed from the spec hash", () => {
    expect(seedFromSpec({ specHash: "spec-a" })).toBe(seedFromSpec({ specHash: "spec-a" }));
    expect(seedFromSpec({ specHash: "spec-a" })).not.toBe(seedFromSpec({ specHash: "spec-b" }));
  });
});
