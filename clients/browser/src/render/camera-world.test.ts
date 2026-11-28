import { describe, expect, it } from "vitest";
import { Camera } from "./camera";

/** The ruled 32000-tile world, origin-centred (±16000). */
const extent = { minX: -16000, minY: -16000, maxX: 15999, maxY: 15999 };

function worldCamera(): Camera {
  const camera = new Camera();
  camera.resize(1600, 900);
  camera.setWorldExtent(extent, 1);
  return camera;
}

describe("Camera world-scale zoom model", () => {
  it("frames the whole 32000-tile world without a decoded map", () => {
    const camera = worldCamera();
    expect(camera.worldExtent).toEqual(extent);
    // The whole-map fit is ~0.05 px/tile — unclamped, unlike the old min(32, …).
    const fit = Math.min(1600 / 32000, 900 / 32000);
    expect(camera.fitZoom()).toBeCloseTo(fit, 6);
    // The fit is a legal minimum: zooming all the way out lands exactly there.
    camera.setZoom(1e-9);
    expect(camera.zoom).toBeCloseTo(fit, 6);
  });

  it("fitWorld() puts the entire world on screen at the fit zoom", () => {
    const camera = worldCamera();
    camera.fitWorld();
    camera.snapToTarget();
    expect(camera.zoom).toBeCloseTo(camera.fitZoom(), 6);
    expect(camera.pixelsPerTile).toBeLessThan(0.1);

    const rect = camera.visibleTiles();
    expect(rect.minX).toBe(extent.minX);
    expect(rect.maxX).toBe(extent.maxX);
    expect(rect.minY).toBe(extent.minY);
    expect(rect.maxY).toBe(extent.maxY);
  });

  it("reports pixels per tile as zoom × tile size, for the streaming zoom gate", () => {
    const camera = worldCamera();
    camera.setZoom(32);
    expect(camera.pixelsPerTile).toBe(32);
    camera.setZoom(4);
    expect(camera.pixelsPerTile).toBe(4);
  });

  it("zooms from the whole-world cartogram down to a tile-legible window", () => {
    const camera = worldCamera();
    camera.fitWorld();
    camera.snapToTarget();
    // At the fit zoom a tile is sub-legible, so the tile tier is gated off.
    expect(camera.pixelsPerTile).toBeLessThan(1);

    camera.centerOnTile(0, 0);
    camera.setZoom(32);
    camera.snapToTarget();
    const rect = camera.visibleTiles();
    // A 1600×900 screen at 32 px/tile is ~50×28 tiles — a small local window.
    expect(rect.maxX - rect.minX).toBeLessThan(80);
    expect(rect.maxY - rect.minY).toBeLessThan(60);
    expect(rect.minX).toBeGreaterThanOrEqual(extent.minX);
  });

  it("clamps zoom-out no further than the world fit", () => {
    const camera = worldCamera();
    camera.setZoom(0.00001);
    expect(camera.zoom).toBeCloseTo(camera.fitZoom(), 6);
  });

  it("keeps the 256-tile fixture behaviour (fit reachable, extents clamped)", () => {
    const camera = new Camera();
    camera.resize(1280, 720);
    camera.setWorldExtent({ minX: -128, minY: -128, maxX: 127, maxY: 127 }, 1);
    camera.setZoom(64);
    camera.centerOnTile(0, 0);
    camera.snapToTarget();
    const rect = camera.visibleTiles();
    expect(rect.minX).toBeGreaterThanOrEqual(-128);
    expect(rect.maxX).toBeLessThanOrEqual(127);
  });
});
