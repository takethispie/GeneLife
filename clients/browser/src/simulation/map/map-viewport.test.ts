import { describe, expect, it } from "vitest";
import type { MapManifest } from "../../contracts/hub";
import { chunkAddresses, chunksPerSide } from "./chunk-protocol";
import { computeViewport, entitiesInViewport, MIN_TILE_PIXELS } from "./map-viewport";

/** The ruled 32000×32000 world: 500×500 chunks of 64. */
function bigManifest(): MapManifest {
  return {
    hasMap: true,
    specHash: "spec-big",
    width: 32000,
    height: 32000,
    chunkSize: 64,
    tileEncodingVersion: 1,
    minX: -16000,
    minY: -16000,
    maxX: 15999,
    maxY: 15999,
    chunksPerSideX: 500,
    chunksPerSideY: 500
  };
}

const screen = { screenWidth: 1280, screenHeight: 720 };

describe("computeViewport", () => {
  it("derives a chunk-aligned, in-world tile rect from the camera alone", () => {
    const view = computeViewport(
      { centerX: 0, centerY: 0, pixelsPerTile: 32, ...screen },
      bigManifest(),
      1
    );
    const m = bigManifest();
    // Both edges sit on the chunk grid anchored at the world's min corner.
    expect((view.tiles.minX - m.minX) % m.chunkSize).toBe(0);
    expect((view.tiles.maxX + 1 - m.minX) % m.chunkSize).toBe(0);
    expect((view.tiles.minY - m.minY) % m.chunkSize).toBe(0);
    expect(view.tiles.minX).toBeGreaterThanOrEqual(m.minX);
    expect(view.tiles.maxX).toBeLessThanOrEqual(m.maxX);
  });

  it("expands the rect by the prefetch ring (chunk-snapped, not tile-snapped)", () => {
    const camera = { centerX: 0, centerY: 0, pixelsPerTile: 64, ...screen };
    const none = computeViewport(camera, bigManifest(), 0);
    const ring = computeViewport(camera, bigManifest(), 1);
    expect(ring.tiles.minX).toBeLessThan(none.tiles.minX);
    expect(ring.tiles.maxX).toBeGreaterThan(none.tiles.maxX);
    // One chunk more on every side.
    expect(none.tiles.minX - ring.tiles.minX).toBe(64);
    expect(ring.tiles.maxX - none.tiles.maxX).toBe(64);
  });

  it("derives the chunk set from the rect with no round trip", () => {
    const view = computeViewport(
      { centerX: 0, centerY: 0, pixelsPerTile: 32, ...screen },
      bigManifest(),
      1
    );
    const addresses = chunkAddresses(view.chunks);
    expect(addresses.length).toBe(
      (view.chunks.cxMax - view.chunks.cxMin + 1) * (view.chunks.cyMax - view.chunks.cyMin + 1)
    );
    // A 1280×720 screen at 32 px/tile is 40×22.5 tiles, +1 chunk of ring each
    // side → 4×4 chunks. Small enough to fetch in one batch.
    expect(addresses.length).toBeGreaterThan(0);
    expect(addresses.length).toBeLessThanOrEqual(16);
  });

  it("gates the tile tier on rendered pixels per tile", () => {
    const manifest = bigManifest();
    const above = computeViewport({ centerX: 0, centerY: 0, pixelsPerTile: MIN_TILE_PIXELS, ...screen }, manifest);
    const below = computeViewport({ centerX: 0, centerY: 0, pixelsPerTile: MIN_TILE_PIXELS - 0.5, ...screen }, manifest);
    expect(above.showTiles).toBe(true);
    expect(below.showTiles).toBe(false);
  });

  it("keeps the whole-map fit of the 32000 world below the gate (cartogram, not tiles)", () => {
    // A whole-map fit is ~0.02 px/tile — 240× below the old 12 px/tile floor.
    const fit = Math.min(screen.screenWidth / 32000, screen.screenHeight / 32000);
    expect(fit).toBeLessThan(0.05);
    const view = computeViewport({ centerX: 0, centerY: 0, pixelsPerTile: fit, ...screen }, bigManifest(), 0);
    expect(view.showTiles).toBe(false);
    // Why the gate matters: at the fit zoom the camera rect IS the whole world, so
    // the derived chunk set is the full 500×500 grid — which the gate stops the
    // session from ever requesting (see map-session's zoom-gate test).
    expect(chunkAddresses(view.chunks).length).toBe(500 * 500);
  });

  it("clamps the rect to the world when the camera sits on the edge", () => {
    const m = bigManifest();
    const view = computeViewport(
      { centerX: m.minX, centerY: m.minY, pixelsPerTile: 32, ...screen },
      m,
      1
    );
    expect(view.tiles.minX).toBe(m.minX);
    expect(view.tiles.minY).toBe(m.minY);
    expect(view.chunks.cxMin).toBe(0);
    expect(view.chunks.cyMin).toBe(0);
    expect(chunksPerSide(32000)).toBe(500);
  });

  it("fences entities to the same rect the tiles are scoped by", () => {
    const view = computeViewport({ centerX: 0, centerY: 0, pixelsPerTile: 32, ...screen }, bigManifest(), 1);
    const inside = { x: 0, y: 0, width: 4, height: 4 };
    const outside = { x: 5000, y: 5000, width: 4, height: 4 };
    const onEdge = { x: view.tiles.maxX - 1, y: view.tiles.minY, width: 4, height: 4 };
    expect(entitiesInViewport(view.tiles, [inside, outside, onEdge])).toEqual([inside, onEdge]);
  });
});
