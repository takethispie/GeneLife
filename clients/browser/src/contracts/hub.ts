/**
 * Hub DTOs mirrored from `Genelife.Contracts`.
 *
 * SignalR payloads are not described by OpenAPI, so these types are maintained
 * by hand. The JSON fixtures under `src/test/fixtures` fail loudly when the
 * server contract changes shape.
 */

export type TileFlag = "Land" | "Road" | "Water" | "Occupied" | "Reserved";

export interface MapTileRun {
  x: number;
  y: number;
  length: number;
  /** Comma-separated flag list, for example `"Land, Road"`. */
  flags: string;
}

export interface MapBuilding {
  networkId: number;
  kind: string;
  name: string;
  district: string;
  x: number;
  y: number;
  width: number;
  height: number;
  entryX: number;
  entryY: number;
  ownerNetworkId?: number | null;
}

export interface MapSnapshot {
  mapId: string;
  version: number;
  seed: number;
  width: number;
  height: number;
  tileSize: number;
  minX: number;
  minY: number;
  maxX: number;
  maxY: number;
  tiles: MapTileRun[];
  buildings: MapBuilding[];
}

export interface MapDelta {
  mapId: string;
  fromVersion: number;
  toVersion: number;
  tick: number;
  added: MapBuilding[];
  updated: MapBuilding[];
  removed: number[];
}

/**
 * Viewport-snapshot protocol (Phase 3). Mirrors `Genelife.Api.DTOs`. The chunk
 * grid is ONE shared constant: this value must equal
 * `MapChunkProtocol.ChunkSize` on the server, never a second literal.
 */
export const MAP_CHUNK_SIZE = 64;
/** RLE tile encoding version - mirrors `MapChunkProtocol.TileEncodingVersion`. */
export const MAP_TILE_ENCODING_VERSION = 1;
/** Overview raster encoding version - mirrors `MapChunkProtocol.OverviewEncodingVersion`. */
export const MAP_OVERVIEW_ENCODING_VERSION = 2;

/**
 * The zoom-tier thresholds the world manifest publishes (mirrors
 * `Genelife.Api.DTOs.MapZoomTiers`): rendered pixels per tile at which each detail tier
 * takes over, coarse-to-fine (cartogram -> block -> tile). Optional — an older server omits
 * it, so a client must fall back to the contract defaults (`simulation/map/zoom-tiers.ts`).
 */
export interface MapZoomTiers {
  /** Pixels per tile at or above which the 1:1 tile tier is drawn. */
  tilesToBlocksPixelsPerTile: number;
  /** Pixels per tile below which the block tier gives way to the cartogram. */
  blocksToCartogramPixelsPerTile: number;
}

/** Fetched once per session; a `specHash` change is a full cache purge. */
export interface MapManifest {
  hasMap: boolean;
  specHash: string;
  width: number;
  height: number;
  chunkSize: number;
  tileEncodingVersion: number;
  minX: number;
  minY: number;
  maxX: number;
  maxY: number;
  chunksPerSideX: number;
  chunksPerSideY: number;
  /** Zoom-tier thresholds; absent (older server) -> the client uses its contract defaults. */
  zoomTiers?: MapZoomTiers | null;
}

/** One chunk of tiles; `tiles` are runs in CHUNK-LOCAL coordinates (0..chunkSize-1). */
export interface MapChunk {
  cx: number;
  cy: number;
  tiles: MapTileRun[];
}

/** One viewport's chunks, plus the buildings intersecting the same tile rect. */
export interface MapChunkBatch {
  specHash: string;
  tileEncodingVersion: number;
  chunkSize: number;
  minX: number;
  minY: number;
  maxX: number;
  maxY: number;
  chunks: MapChunk[];
  buildings: MapBuilding[];
}

/**
 * The built-density class of one overview cell (Tier A, encoding v2), from the fraction
 * of the cell that is road infrastructure (the road lattice plus the stored segments).
 * The single majority terrain it replaced was degenerate at the generator's densities:
 * roads are ~3.5% of tiles and water ~2%, so neither can ever dominate a 4096-tile cell.
 */
export type OverviewClass = "Wild" | "Sparse" | "Settled" | "Dense" | "None";

/** A horizontal run of equal built-density class on the chunk grid. */
export interface MapOverviewRun {
  row: number;
  start: number;
  length: number;
  class: OverviewClass;
}

/** Coarse world overview (Tier A): one built-density class per chunk, RLE per row. */
export interface MapOverview {
  specHash: string;
  /** Per-cell encoding version - `MAP_OVERVIEW_ENCODING_VERSION`; a mismatch is refused. */
  overviewEncodingVersion: number;
  chunkSize: number;
  width: number;
  height: number;
  columns: number;
  rows: number;
  cells: MapOverviewRun[];
}

/**
 * Sent after an admin world reset. The client must drop its cached map and
 * world state, then request a fresh Welcome, map snapshot and world snapshot.
 */
export interface WorldResetMessage {
  mapId: string;
  mapVersion: number;
  layoutVersion: number;
  seed: number;
  tick: number;
}

export interface AppearanceStatus {
  skinTone: number;
  faceShape: number;
  hairColor: number;
  hairStyle: number;
  eyeColor: number;
  bodyFrame: number;
  heightScale: number;
  ageBand: number;
  expression: number;
  appearanceVersion: number;
}

export interface GenosStatus {
  networkId: number;
  name: string;
  age: number;
  isPlayerControlled: boolean;
  hunger: number;
  energy: number;
  hygiene: number;
  bladder: number;
  currentAction: string;
  timeRemaining: number;
  x: number;
  y: number;
  tileX: number;
  tileY: number;
  hasMoveTarget: boolean;
  moveTargetX: number;
  moveTargetY: number;
  walletBalance: number;
  savingsBalance: number;
  unmetDemand: number;
  householdNetworkId?: number | null;
  housingUnitNetworkId?: number | null;
  /** Building the genos works in, or null when not employed. */
  workplaceBuildingNetworkId?: number | null;
  /** Building containing the genos' housing unit, or null when homeless. */
  housingBuildingNetworkId?: number | null;
  /** The housing unit's number, or null when the server does not send one. */
  housingUnitNumber?: string | null;
  /** The employee's position, or null when not employed. */
  jobPosition?: string | null;
  tenure: string;
  housingTier: string;
  homeless: boolean;
  stage: string;
  health: number;
  topSkill: string;
  seniority: string;
  isDead: boolean;
  appearance?: AppearanceStatus | null;
}

export interface CompanyStatus {
  networkId: number;
  name: string;
  employeeCount: number;
  officeCount: number;
  balance: number;
  reservedForPayroll: number;
  arrears: number;
  revenueLastCycle: number;
  wagesLastCycle: number;
  solvency: string;
}

export interface WorldSnapshot {
  tick: number;
  version: number;
  genoses: GenosStatus[];
  companies: CompanyStatus[];
}

export interface WorldSnapshotDelta {
  tick: number;
  sinceTick: number;
  version: number;
  full: boolean;
  genoses: GenosStatus[];
  companies: CompanyStatus[];
  removedGenoses: number[];
  removedCompanies: number[];
}

export interface WelcomeMessage {
  playerId: string;
  genosNetworkId: number;
  mapId: string;
  mapVersion: number;
  tick: number;
  tickIntervalMs: number;
  snapshotVersion: number;
  protocolVersion: number;
  awaitingRespawn?: boolean;
  lastGenosName?: string | null;
  lastGenosAge?: number;
}

export type PlayerLifecycleKind = "died" | "respawned";

export interface PlayerLifecycleNotice {
  playerId: string;
  kind: PlayerLifecycleKind;
  genosNetworkId: number;
  previousGenosNetworkId: number;
  name: string | null;
  age: number;
  cause: string | null;
  tick: number;
  canRespawn: boolean;
}

export interface IntentRejected {
  playerId: string;
  sequence: number;
  code: string;
  message: string;
}

export interface SnapshotRejected {
  error?: string;
  message?: string;
}

export interface SetViewportRequest {
  centerX: number;
  centerY: number;
  radius: number;
}

export interface ViewportResult {
  success: boolean;
  centerX: number;
  centerY: number;
  radius: number;
  error?: string | null;
}

export interface IntentResult {
  success: boolean;
  error?: string | null;
}

export interface MoveIntent {
  type: "move";
  playerId: string;
  sequence: number;
  genosNetworkId: number;
  targetTileX: number;
  targetTileY: number;
}

export interface UseBuildingIntent {
  type: "useBuilding";
  playerId: string;
  sequence: number;
  genosNetworkId: number;
  buildingNetworkId: number;
}

export interface PlayerActionIntent {
  type: "playerAction";
  playerId: string;
  sequence: number;
  genosNetworkId: number;
  kind: string;
  payload: Record<string, unknown>;
}

export type Intent = MoveIntent | UseBuildingIntent | PlayerActionIntent;
export type ChatChannel = "Say" | "Whisper" | "Venue" | "System";

export interface ChatMessage {
  id: string;
  playerId: string;
  displayName: string | null;
  channel: ChatChannel | number;
  text: string;
  tick: number;
  targetPlayerId: string | null;
  venueNetworkId: number | null;
}

export interface ChatSendRequest {
  text: string;
  channel: ChatChannel;
  targetPlayerId?: string | null;
}

export interface ChatSendResult {
  accepted: boolean;
  code: string | null;
  notice: string | null;
  message: ChatMessage | null;
  recipients: string[];
}

export type EmoteKind = "Wave" | "Nod" | "ShakeHead" | "Sit" | "Stand" | "Cheer" | "Point";

export interface ChatEmote {
  id: string;
  playerId: string;
  displayName: string | null;
  emote: EmoteKind | number;
  tick: number;
  venueNetworkId: number | null;
}

export interface EmoteSendRequest {
  emote: number;
}

export interface EmoteSendResult {
  accepted: boolean;
  code: string | null;
  notice: string | null;
  emote: ChatEmote | null;
  recipients: string[];
}
