import type { MapOverview, OverviewTerrain } from "../../contracts/hub";
import { ContractError } from "../../contracts/validate";

/**
 * Dominant terrain of one overview cell (Tier A). Codes are stable on the wire-
 * free side: they are what the cartogram raster is written with.
 */
export const TIER_A_TERRAIN = {
  None: 0,
  Land: 1,
  Road: 2,
  Water: 3
} as const;

export type TierATerrain = (typeof TIER_A_TERRAIN)[keyof typeof TIER_A_TERRAIN];

/**
 * Terrain colours for the cartogram and the minimap. Legible at one pixel per
 * chunk; kept muted so the tile-true view reads as the foreground.
 */
const TERRAIN_COLORS: Record<number, number> = {
  [TIER_A_TERRAIN.None]: 0x14161a,
  [TIER_A_TERRAIN.Land]: 0x4f8145,
  [TIER_A_TERRAIN.Road]: 0x565b64,
  [TIER_A_TERRAIN.Water]: 0x2f6ba3
};

export function terrainColor(terrain: number): number {
  return TERRAIN_COLORS[terrain] ?? TERRAIN_COLORS[TIER_A_TERRAIN.None]!;
}

export function parseTerrain(terrain: OverviewTerrain): TierATerrain {
  switch (terrain) {
    case "Land":
      return TIER_A_TERRAIN.Land;
    case "Road":
      return TIER_A_TERRAIN.Road;
    case "Water":
      return TIER_A_TERRAIN.Water;
    default:
      return TIER_A_TERRAIN.None;
  }
}

/**
 * Rasterise the overview's row-major RLE into a dense `columns × rows` terrain
 * grid (one cell per chunk). Fails closed on a malformed run rather than guessing,
 * so a bad cartogram is refused instead of drawn wrong.
 */
export function rasterizeOverview(overview: MapOverview): Uint8Array {
  if (!Number.isInteger(overview.columns) || !Number.isInteger(overview.rows) || overview.columns <= 0 || overview.rows <= 0) {
    throw new ContractError(
      `overview dimensions must be positive integers (was ${overview.columns}×${overview.rows})`,
      "mapOverview"
    );
  }

  const total = overview.columns * overview.rows;
  const grid = new Uint8Array(total);
  const visited = new Uint8Array(total);

  for (let runIndex = 0; runIndex < overview.dominant.length; runIndex++) {
    const run = overview.dominant[runIndex];
    if (run === undefined) continue;
    const path = `mapOverview.dominant[${runIndex}]`;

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

    const code = parseTerrain(run.terrain);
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
      throw new ContractError(`overview coverage is incomplete (cell ${i})`, "mapOverview.dominant");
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
 * The whole-world cartogram: one output pixel per chunk, coloured by dominant
 * terrain, built from the overview raster ALONE.
 *
 * The signature is the design constraint made structural — this function cannot
 * see tiles, so Tier A can never be a downsampled tile render (chunk-cache-design
 * §2, §9.4; world-scale-migration-32000.md §2).
 */
export function buildCartogram(overview: MapOverview): Cartogram {
  const grid = rasterizeOverview(overview);
  const rgba = new Uint8ClampedArray(overview.columns * overview.rows * 4);
  for (let i = 0; i < grid.length; i++) {
    const color = terrainColor(grid[i] ?? TIER_A_TERRAIN.None);
    const offset = i * 4;
    rgba[offset] = (color >> 16) & 0xff;
    rgba[offset + 1] = (color >> 8) & 0xff;
    rgba[offset + 2] = color & 0xff;
    rgba[offset + 3] = 0xff;
  }
  return { columns: overview.columns, rows: overview.rows, rgba };
}
