import { describe, expect, it } from "vitest";
import { GAME_CONSTANTS } from "../../config/constants";
import type { MapManifest } from "../../contracts/hub";
import { DEFAULT_ZOOM_TIERS, resolveZoomTiers, tilesMinPixelsPerTile } from "./zoom-tiers";

const manifestWith = (zoomTiers?: MapManifest["zoomTiers"]): MapManifest => ({
  hasMap: true,
  specHash: "spec",
  width: 32000,
  height: 32000,
  chunkSize: 64,
  tileEncodingVersion: 1,
  minX: -16000,
  minY: -16000,
  maxX: 15999,
  maxY: 15999,
  chunksPerSideX: 500,
  chunksPerSideY: 500,
  zoomTiers
});

describe("zoom tiers", () => {
  it("defaults to the contract constants when the manifest omits them (older server)", () => {
    expect(resolveZoomTiers(manifestWith())).toEqual(DEFAULT_ZOOM_TIERS);
    expect(resolveZoomTiers(null)).toEqual(DEFAULT_ZOOM_TIERS);
    expect(resolveZoomTiers(undefined)).toEqual(DEFAULT_ZOOM_TIERS);
    expect(DEFAULT_ZOOM_TIERS.tilesToBlocksPixelsPerTile).toBe(GAME_CONSTANTS.streamMinPixelsPerTile);
    expect(DEFAULT_ZOOM_TIERS.blocksToCartogramPixelsPerTile).toBe(GAME_CONSTANTS.streamMinPixelsPerTile);
  });

  it("reads the manifest's thresholds when the server publishes them", () => {
    const tiers = resolveZoomTiers(manifestWith({ tilesToBlocksPixelsPerTile: 8, blocksToCartogramPixelsPerTile: 2 }));
    expect(tiers).toEqual({ tilesToBlocksPixelsPerTile: 8, blocksToCartogramPixelsPerTile: 2 });
  });

  it("falls back for a non-positive or non-finite value rather than gating the view wrong", () => {
    const tiers = resolveZoomTiers(
      manifestWith({ tilesToBlocksPixelsPerTile: 0, blocksToCartogramPixelsPerTile: Number.NaN })
    );
    expect(tiers).toEqual(DEFAULT_ZOOM_TIERS);
  });

  it("exposes the tile tier's gate for the viewport", () => {
    expect(tilesMinPixelsPerTile(manifestWith({ tilesToBlocksPixelsPerTile: 7, blocksToCartogramPixelsPerTile: 3 }))).toBe(7);
    expect(tilesMinPixelsPerTile(manifestWith())).toBe(DEFAULT_ZOOM_TIERS.tilesToBlocksPixelsPerTile);
  });
});
