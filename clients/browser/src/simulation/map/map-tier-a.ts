import type { MapOverview, OverviewClass } from "../../contracts/hub";
import { MAP_OVERVIEW_ENCODING_VERSION } from "../../contracts/hub";
import { ContractError } from "../../contracts/validate";

/**
 * Built-density class of one overview cell (Tier A). Codes are stable on the
 * wire-free side: they are what the cartogram raster is written with.
 */
export const TIER_A_CLASS = {
  None: 0,
  Wild: 1,
  Sparse: 2,
  Settled: 3,
  Dense: 4
} as const;

export type TierAClass = (typeof TIER_A_CLASS)[keyof typeof TIER_A_CLASS];

/**
 * Class colours for the cartogram and the minimap. Legible at one pixel per chunk
 * and ordered cool-to-warm with density, so the far zoom reads as "where the town
 * is". These are placeholder shades — the palette is the renderer's call, not the
 * protocol's.
 */
const CLASS_COLORS: Record<number, number> = {
  [TIER_A_CLASS.None]: 0x14161a,
  [TIER_A_CLASS.Wild]: 0x2f5d3a,
  [TIER_A_CLASS.Sparse]: 0x788c46,
  [TIER_A_CLASS.Settled]: 0xb4a050,
  [TIER_A_CLASS.Dense]: 0xdc6e3c
};

export function classColor(classCode: number): number {
  return CLASS_COLORS[classCode] ?? CLASS_COLORS[TIER_A_CLASS.None]!;
}

export function parseClass(classCode: OverviewClass): TierAClass {
  switch (classCode) {
    case "Wild":
      return TIER_A_CLASS.Wild;
    case "Sparse":
      return TIER_A_CLASS.Sparse;
    case "Settled":
      return TIER_A_CLASS.Settled;
    case "Dense":
      return TIER_A_CLASS.Dense;
    default:
      return TIER_A_CLASS.None;
  }
}

/**
 * Rasterise the overview's row-major RLE into a dense `columns × rows` class grid
 * (one cell per chunk). Fails closed on a malformed run or an unrecognised encoding
 * version rather than guessing, so a bad cartogram is refused instead of drawn wrong.
 */
export function rasterizeOverview(overview: MapOverview): Uint8Array {
  if (overview.overviewEncodingVersion !== MAP_OVERVIEW_ENCODING_VERSION) {
    throw new ContractError(
      `unsupported overview encoding version ${overview.overviewEncodingVersion}`,
      "mapOverview.overviewEncodingVersion"
    );
  }
  if (!Number.isInteger(overview.columns) || !Number.isInteger(overview.rows) || overview.columns <= 0 || overview.rows <= 0) {
    throw new ContractError(
      `overview dimensions must be positive integers (was ${overview.columns}×${overview.rows})`,
      "mapOverview"
    );
  }

  const total = overview.columns * overview.rows;
  const grid = new Uint8Array(total);
  const visited = new Uint8Array(total);

  for (let runIndex = 0; runIndex < overview.cells.length; runIndex++) {
    const run = overview.cells[runIndex];
    if (run === undefined) continue;
    const path = `mapOverview.cells[${runIndex}]`;

    if (!Number.isInteger(run.length) || run.length <= 0) {
      throw new ContractError("overview run length must be a positive integer", path);
    }
    if (
      !Number.isInteger(run.row) ||
      !Number.isInteger(run.start) ||
      run.row < 0 ||
      run.row >= overview.rows ||
      run.start < 0 ||
      run.start >= overview.columns
    ) {
      throw new ContractError(`overview run starts out of range (row ${run.row}, start ${run.start})`, path);
    }
    if (run.start + run.length - 1 >= overview.columns) {
      throw new ContractError("overview run extends past the right edge", path);
    }

    const code = parseClass(run.class);
    const rowStart = run.row * overview.columns;
    for (let offset = 0; offset < run.length; offset++) {
      const index = rowStart + run.start + offset;
      if (visited[index] === 1) {
        throw new ContractError(`overlapping overview runs at (row ${run.row}, col ${run.start + offset})`, path);
      }
      visited[index] = 1;
      grid[index] = code;
    }
  }

  for (let i = 0; i < total; i++) {
    if (visited[i] !== 1) {
      throw new ContractError(`overview coverage is incomplete (cell ${i})`, "mapOverview.cells");
    }
  }

  return grid;
}

export interface Cartogram {
  columns: number;
  rows: number;
  /** RGBA, 4 bytes per cell, row-major — directly uploadable as a texture. */
  rgba: Uint8ClampedArray;
}

/**
 * The whole-world cartogram: one output pixel per chunk, coloured by built-density
 * class, built from the overview raster ALONE.
 *
 * The signature is the design constraint made structural — this function cannot
 * see tiles, so Tier A can never be a downsampled tile render (chunk-cache-design
 * §2, §9.4; world-scale-migration-32000.md §2).
 */
export function buildCartogram(overview: MapOverview): Cartogram {
  const grid = rasterizeOverview(overview);
  const rgba = new Uint8ClampedArray(overview.columns * overview.rows * 4);
  for (let i = 0; i < grid.length; i++) {
    const color = classColor(grid[i] ?? TIER_A_CLASS.None);
    const offset = i * 4;
    rgba[offset] = (color >> 16) & 0xff;
    rgba[offset + 1] = (color >> 8) & 0xff;
    rgba[offset + 2] = color & 0xff;
    rgba[offset + 3] = 0xff;
  }
  return { columns: overview.columns, rows: overview.rows, rgba };
}
