import { GAME_CONSTANTS } from "../../config/constants";
import type { MapManifest, MapZoomTiers } from "../../contracts/hub";

/**
 * The zoom-tier thresholds, read from the world manifest.
 *
 * The RULE (the rendered tile size at which each detail tier takes over) has exactly one
 * home — the manifest — so the browser and the Godot client cannot drift on what a user
 * sees at a given zoom (docs/api/map-protocol.md in the server repo). The thresholds are
 * a contract field, nothing else: the cartogram asset stays client-side and deterministic.
 *
 * A newer client must not break on an older server, so an absent or non-finite value falls
 * back to {@link DEFAULT_ZOOM_TIERS}. Those defaults mirror the server's contract constants
 * `MapChunkProtocol.TilesToBlocksPixelsPerTile` / `BlocksToCartogramPixelsPerTile`; the
 * single literal lives in `GAME_CONSTANTS.streamMinPixelsPerTile`.
 */
export const DEFAULT_ZOOM_TIERS: MapZoomTiers = {
  tilesToBlocksPixelsPerTile: GAME_CONSTANTS.streamMinPixelsPerTile,
  blocksToCartogramPixelsPerTile: GAME_CONSTANTS.streamMinPixelsPerTile
};

/**
 * The manifest's zoom tiers with defaults applied. Never throws: a missing field, a `null`
 * manifest, or a nonsense value resolves to the contract default, so an older server can
 * never leave the zoom gate undefined.
 */
export function resolveZoomTiers(manifest?: Partial<MapManifest> | null): MapZoomTiers {
  const tiers = manifest?.zoomTiers;
  return {
    tilesToBlocksPixelsPerTile: positiveOr(
      tiers?.tilesToBlocksPixelsPerTile,
      DEFAULT_ZOOM_TIERS.tilesToBlocksPixelsPerTile
    ),
    blocksToCartogramPixelsPerTile: positiveOr(
      tiers?.blocksToCartogramPixelsPerTile,
      DEFAULT_ZOOM_TIERS.blocksToCartogramPixelsPerTile
    )
  };
}

/** The tile tier's zoom gate in rendered pixels per tile, for the current manifest. */
export function tilesMinPixelsPerTile(manifest?: Partial<MapManifest> | null): number {
  return resolveZoomTiers(manifest).tilesToBlocksPixelsPerTile;
}

function positiveOr(value: number | undefined | null, fallback: number): number {
  return typeof value === "number" && Number.isFinite(value) && value > 0 ? value : fallback;
}
