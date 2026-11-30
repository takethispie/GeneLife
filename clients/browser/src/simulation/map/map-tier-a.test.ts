import { describe, expect, it } from "vitest";
import type { MapOverview, MapOverviewRun } from "../../contracts/hub";
import { MAP_OVERVIEW_ENCODING_VERSION } from "../../contracts/hub";
import { buildCartogram, parseClass, rasterizeOverview, classColor, TIER_A_CLASS } from "./map-tier-a";

function overview(rows: MapOverviewRun[], columns = 2, rowCount = 2): MapOverview {
  return {
    specHash: "spec-a",
    overviewEncodingVersion: MAP_OVERVIEW_ENCODING_VERSION,
    chunkSize: 64,
    width: 128,
    height: 128,
    columns,
    rows: rowCount,
    cells: rows
  };
}

/** A complete 2×2 overview: top row wild, bottom row dense. */
function complete(): MapOverview {
  return overview([
    { row: 0, start: 0, length: 2, class: "Wild" },
    { row: 1, start: 0, length: 2, class: "Dense" }
  ]);
}

describe("Tier A (the cartogram)", () => {
  it("rasterises the overview's row-major RLE into a dense class grid", () => {
    const grid = rasterizeOverview(complete());
    expect(Array.from(grid)).toEqual([
      TIER_A_CLASS.Wild,
      TIER_A_CLASS.Wild,
      TIER_A_CLASS.Dense,
      TIER_A_CLASS.Dense
    ]);
    expect(parseClass("Settled")).toBe(TIER_A_CLASS.Settled);
    expect(parseClass("None")).toBe(TIER_A_CLASS.None);
  });

  it("refuses an overview whose encoding version it does not recognise", () => {
    const future = { ...complete(), overviewEncodingVersion: 99 };
    expect(() => rasterizeOverview(future)).toThrowError(/encoding version/);
  });

  it("fails closed on an incomplete overview rather than guessing", () => {
    const gap = overview([{ row: 0, start: 0, length: 2, class: "Wild" }]);
    expect(() => rasterizeOverview(gap)).toThrowError(/coverage/);
  });

  it("fails closed on overlapping and out-of-range runs", () => {
    const overlap = overview([
      { row: 0, start: 0, length: 2, class: "Wild" },
      { row: 0, start: 1, length: 1, class: "Wild" },
      { row: 1, start: 0, length: 2, class: "Dense" }
    ]);
    expect(() => rasterizeOverview(overlap)).toThrowError(/overlapping/);

    const past = overview([
      { row: 0, start: 1, length: 5, class: "Wild" },
      { row: 1, start: 0, length: 2, class: "Dense" }
    ]);
    expect(() => rasterizeOverview(past)).toThrowError(/past the right edge/);

    const badSize = overview([{ row: 0, start: 0, length: 0, class: "Wild" }]);
    expect(() => rasterizeOverview(badSize)).toThrowError(/positive integer/);
  });

  it("builds one RGBA texel per chunk, coloured by built-density class", () => {
    const cartogram = buildCartogram(complete());
    expect(cartogram.columns).toBe(2);
    expect(cartogram.rows).toBe(2);
    expect(cartogram.rgba).toHaveLength(2 * 2 * 4);
    // Alpha is opaque everywhere.
    for (let i = 3; i < cartogram.rgba.length; i += 4) expect(cartogram.rgba[i]).toBe(255);

    const wild = classColor(TIER_A_CLASS.Wild);
    expect(cartogram.rgba[0]).toBe((wild >> 16) & 0xff);
    expect(cartogram.rgba[1]).toBe((wild >> 8) & 0xff);
    expect(cartogram.rgba[2]).toBe(wild & 0xff);

    const dense = classColor(TIER_A_CLASS.Dense);
    // Row 1 starts at texel index 2.
    expect(cartogram.rgba[8]).toBe((dense >> 16) & 0xff);
  });

  it("never derives Tier A from tiles: its only input is the overview", () => {
    // Structurally true, asserted here so a future refactor cannot quietly pass
    // a tile source in: the signature accepts a MapOverview and nothing else.
    expect(buildCartogram.length).toBe(1);
  });
});
