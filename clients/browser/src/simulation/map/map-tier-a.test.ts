import { describe, expect, it } from "vitest";
import type { MapOverview, MapOverviewRun } from "../../contracts/hub";
import { buildCartogram, parseTerrain, rasterizeOverview, terrainColor, TIER_A_TERRAIN } from "./map-tier-a";

function overview(rows: MapOverviewRun[], columns = 2, rowCount = 2): MapOverview {
  return {
    specHash: "spec-a",
    chunkSize: 64,
    width: 128,
    height: 128,
    columns,
    rows: rowCount,
    dominant: rows
  };
}

/** A complete 2×2 overview: top row land, bottom row water. */
function complete(): MapOverview {
  return overview([
    { row: 0, start: 0, length: 2, terrain: "Land" },
    { row: 1, start: 0, length: 2, terrain: "Water" }
  ]);
}

describe("Tier A (the cartogram)", () => {
  it("rasterises the overview's row-major RLE into a dense terrain grid", () => {
    const grid = rasterizeOverview(complete());
    expect(Array.from(grid)).toEqual([
      TIER_A_TERRAIN.Land,
      TIER_A_TERRAIN.Land,
      TIER_A_TERRAIN.Water,
      TIER_A_TERRAIN.Water
    ]);
    expect(parseTerrain("Road")).toBe(TIER_A_TERRAIN.Road);
    expect(parseTerrain("None")).toBe(TIER_A_TERRAIN.None);
  });

  it("fails closed on an incomplete overview rather than guessing", () => {
    const gap = overview([{ row: 0, start: 0, length: 2, terrain: "Land" }]);
    expect(() => rasterizeOverview(gap)).toThrowError(/coverage/);
  });

  it("fails closed on overlapping and out-of-range runs", () => {
    const overlap = overview([
      { row: 0, start: 0, length: 2, terrain: "Land" },
      { row: 0, start: 1, length: 1, terrain: "Land" },
      { row: 1, start: 0, length: 2, terrain: "Water" }
    ]);
    expect(() => rasterizeOverview(overlap)).toThrowError(/overlapping/);

    const past = overview([
      { row: 0, start: 1, length: 5, terrain: "Land" },
      { row: 1, start: 0, length: 2, terrain: "Water" }
    ]);
    expect(() => rasterizeOverview(past)).toThrowError(/past the right edge/);

    const badSize = overview([{ row: 0, start: 0, length: 0, terrain: "Land" }]);
    expect(() => rasterizeOverview(badSize)).toThrowError(/positive integer/);
  });

  it("builds one RGBA texel per chunk, coloured by dominant terrain", () => {
    const cartogram = buildCartogram(complete());
    expect(cartogram.columns).toBe(2);
    expect(cartogram.rows).toBe(2);
    expect(cartogram.rgba).toHaveLength(2 * 2 * 4);
    // Alpha is opaque everywhere.
    for (let i = 3; i < cartogram.rgba.length; i += 4) expect(cartogram.rgba[i]).toBe(255);

    const land = terrainColor(TIER_A_TERRAIN.Land);
    expect(cartogram.rgba[0]).toBe((land >> 16) & 0xff);
    expect(cartogram.rgba[1]).toBe((land >> 8) & 0xff);
    expect(cartogram.rgba[2]).toBe(land & 0xff);

    const water = terrainColor(TIER_A_TERRAIN.Water);
    // Row 1 starts at texel index 2.
    expect(cartogram.rgba[8]).toBe((water >> 16) & 0xff);
  });

  it("never derives Tier A from tiles: its only input is the overview", () => {
    // Structurally true, asserted here so a future refactor cannot quietly pass
    // a tile source in: the signature accepts a MapOverview and nothing else.
    expect(buildCartogram.length).toBe(1);
  });
});
