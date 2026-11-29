export const GAME_CONSTANTS = {
  /** Pixels per world unit at zoom 1. */
  pixelsPerTile: 32,
  minZoom: 12,
  maxZoom: 128,
  zoomStep: 1.15,
  keyboardPanPixelsPerSecond: 520,
  viewportDebounceMs: 200,
  viewportChangeThreshold: 1,
  localIntentIntervalMs: 90,
  intentTimeoutMs: 4000,
  hudUpdateHz: 10,
  notificationDedupeMs: 4000,
  defaultInterpolationDelayMs: 120,
  snapDistanceTiles: 3,
  maxFrameGapTicks: 3,
  /** Interaction and sign-in hint only; the server owns the real range check. */
  interactionHintRadius: 2,
  /** How long the client waits for an out-of-range interact walk to reach the entrance. */
  entranceWalkTimeoutMs: 15_000,
  /**
   * Chunks of look-ahead fetched around the camera rect. 1 chunk in every
   * direction keeps panning seamless without over-fetching at world scale.
   */
  streamPrefetchChunks: 1,
  /**
   * Below this rendered size a tile is sub-legible, so the tile tier is suppressed
   * and the Tier-A cartogram carries the whole-map view (world-scale-migration §2).
   */
  streamMinPixelsPerTile: 6
} as const;
