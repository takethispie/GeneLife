import type {
  MapBuilding,
  MapChunkBatch,
  MapManifest,
  MapOverview
} from "../../contracts/hub";
import { MAP_TILE_ENCODING_VERSION } from "../../contracts/hub";
import type { ChunkRect, TileRect } from "./chunk-protocol";
import { chunkAddresses, chunkOrigin, tileToChunk } from "./chunk-protocol";
import { ChunkCache, type CachedChunk } from "./chunk-cache";
import { buildCartogram, type Cartogram } from "./map-tier-a";
import type { MapViewport } from "./map-viewport";

/**
 * The transport seam. `MapProtocolClient` satisfies this shape; tests pass a
 * scripted stand-in so the session can be exercised without a server.
 */
export interface MapTransport {
  fetchManifest(): Promise<MapManifest>;
  fetchOverview(specHash?: string): Promise<MapOverview>;
  fetchChunks(rect: ChunkRect, specHash?: string): Promise<MapChunkBatch>;
}

export interface MapSessionOptions {
  maxResidentChunks?: number;
  /** Injectable clock for deterministic backoff tests. */
  now?: () => number;
}

const BACKOFF_BASE_MS = 500;
const BACKOFF_MAX_MS = 8000;

interface BackoffEntry {
  attempts: number;
  untilMs: number;
}

/**
 * Drives the landed viewport snapshot protocol for the browser client: fetch the
 * world manifest ONCE, fetch the coarse overview ONCE at map open to build Tier A,
 * then fulfil the ONE viewport rect with a batched chunk request whose cache is
 * keyed `(cx, cy, specHash)`.
 *
 * Failure is graceful by construction (E-10, chunk-cache-design §8): a failed
 * chunk request never purges the cache and never blanks the map — already-loaded
 * chunks and the Tier-A cartogram keep rendering, the failed chunks back off, and
 * the camera never blocks on the network.
 */
export class MapSession {
  private readonly transport: MapTransport;
  private readonly backoff = new Map<string, BackoffEntry>();
  private readonly now: () => number;

  readonly cache: ChunkCache;

  private manifestValue: MapManifest | null = null;
  private overviewValue: MapOverview | null = null;
  private cartogramValue: Cartogram | null = null;
  private buildingsValue: MapBuilding[] = [];
  private lastViewportValue: MapViewport | null = null;
  private lastErrorValue: string | null = null;
  private specPurgeCountValue = 0;

  constructor(transport: MapTransport, options: MapSessionOptions = {}) {
    this.transport = transport;
    this.now = options.now ?? (() => Date.now());
    this.cache = new ChunkCache({ maxChunks: options.maxResidentChunks ?? 512 });
  }

  get manifest(): MapManifest | null {
    return this.manifestValue;
  }

  get overview(): MapOverview | null {
    return this.overviewValue;
  }

  get cartogram(): Cartogram | null {
    return this.cartogramValue;
  }

  get buildings(): readonly MapBuilding[] {
    return this.buildingsValue;
  }

  get lastViewport(): MapViewport | null {
    return this.lastViewportValue;
  }

  get lastError(): string | null {
    return this.lastErrorValue;
  }

  /** Chunks currently backing off after a failed request (never a blank map). */
  get degradedChunks(): number {
    return this.backoff.size;
  }

  /** How many times a spec-hash change has purged the whole chunk cache. */
  get specPurgeCount(): number {
    return this.specPurgeCountValue;
  }

  /** True once a usable, supported manifest and its overview are loaded. */
  get isOpen(): boolean {
    return this.manifestValue !== null && this.manifestValue.hasMap && this.cartogramValue !== null;
  }

  /**
   * Fetch the manifest and, at map open, the coarse overview (Tier A). Tier A is
   * built from the overview ALONE — never from tiles.
   */
  async open(): Promise<boolean> {
    try {
      const manifest = await this.transport.fetchManifest();
      this.manifestValue = manifest;
      if (!manifest.hasMap) {
        this.lastErrorValue = "The world manifest has no usable map.";
        return false;
      }
      if (manifest.tileEncodingVersion !== MAP_TILE_ENCODING_VERSION) {
        this.lastErrorValue = `Unsupported tile encoding version ${manifest.tileEncodingVersion}; refusing to mis-decode.`;
        return false;
      }
      this.observeSpec(manifest.specHash);

      const overview = await this.transport.fetchOverview(manifest.specHash);
      this.overviewValue = overview;
      this.cartogramValue = buildCartogram(overview);
      this.lastErrorValue = null;
      return true;
    } catch (error) {
      this.lastErrorValue = error instanceof Error ? error.message : "The map session could not open.";
      return false;
    }
  }

  /**
   * Fulfil ONE viewport rect: derive its chunk set (no round trip), fetch the
   * missing chunks in a single batch, decode into the cache. A failure backs off
   * and keeps whatever is already cached.
   */
  async loadViewport(viewport: MapViewport): Promise<void> {
    this.lastViewportValue = viewport;
    if (this.manifestValue === null || !this.manifestValue.hasMap) return;
    if (!viewport.showTiles) return; // zoom gate: Tier A carries the view

    const addresses = chunkAddresses(viewport.chunks);
    const specHash = this.manifestValue.specHash;
    const missing = this.cache.missing(addresses, specHash);
    if (missing.length === 0) return;

    const now = this.now();
    const pending = missing.filter((address) => {
      const entry = this.backoff.get(this.backoffKey(address.cx, address.cy));
      return entry === undefined || now >= entry.untilMs;
    });
    if (pending.length === 0) return;

    const batch = await this.fetchWithSpecRecovery(viewport.chunks, specHash);
    if (batch === null) return; // failure recorded; map not blanked

    try {
      this.cache.putBatch(batch);
    } catch (error) {
      this.lastErrorValue = error instanceof Error ? error.message : "Chunk payload was rejected.";
      this.recordFailure(addresses);
      return;
    }

    for (const address of addresses) this.backoff.delete(this.backoffKey(address.cx, address.cy));
    this.buildingsValue = batch.buildings;
    this.lastErrorValue = null;
  }

  /** Look up a decoded chunk's flag bits for a world tile, or null when the chunk is absent. */
  flagsAtWorldTile(tileX: number, tileY: number): number | null {
    const manifest = this.manifestValue;
    if (manifest === null) return null;
    const { cx, cy } = tileToChunk(tileX, tileY, manifest.minX, manifest.minY, manifest.chunkSize);
    const chunk = this.cache.get(cx, cy);
    if (chunk === null) return null;
    return chunkFlagsAt(chunk, manifest, tileX, tileY);
  }

  /** True when the chunk backing a world tile is resident. */
  hasChunkAt(tileX: number, tileY: number): boolean {
    const manifest = this.manifestValue;
    if (manifest === null) return false;
    const { cx, cy } = tileToChunk(tileX, tileY, manifest.minX, manifest.minY, manifest.chunkSize);
    return this.cache.has(cx, cy);
  }

  /** Replace the manifest + overview from an external fetch (e.g. a mid-session spec change). */
  adoptManifest(manifest: MapManifest, overview: MapOverview): void {
    this.manifestValue = manifest;
    this.observeSpec(manifest.specHash);
    this.overviewValue = overview;
    this.cartogramValue = buildCartogram(overview);
  }

  /**
   * Adopt a spec hash. The FIRST hash (from null) is not a "change" — it just
   * seeds the cache key; only a later hash that differs counts as a purge, because
   * that is when a world's worth of cached chunks actually becomes invalid.
   */
  private observeSpec(specHash: string): void {
    const changed = this.cache.currentSpecHash !== null && this.cache.currentSpecHash !== specHash;
    this.cache.observeSpecHash(specHash);
    if (changed) this.specPurgeCountValue++;
  }

  private async fetchWithSpecRecovery(rect: ChunkRect, specHash: string): Promise<MapChunkBatch | null> {
    try {
      return await this.transport.fetchChunks(rect, specHash);
    } catch (error) {
      if (isSpecMismatch(error)) {
        // The world was regenerated mid-session: re-open (manifest + overview) and
        // retry once with the new spec hash. observeSpecHash purges the whole cache.
        const reopened = await this.open();
        if (!reopened || this.manifestValue === null) {
          this.lastErrorValue = messageOf(error);
          return null;
        }
        try {
          return await this.transport.fetchChunks(rect, this.manifestValue.specHash);
        } catch (retryError) {
          this.lastErrorValue = messageOf(retryError);
          this.recordFailure(chunkAddresses(rect));
          return null;
        }
      }
      this.lastErrorValue = messageOf(error);
      this.recordFailure(chunkAddresses(rect));
      return null;
    }
  }

  private recordFailure(addresses: ReadonlyArray<{ cx: number; cy: number }>): void {
    const now = this.now();
    for (const address of addresses) {
      const key = this.backoffKey(address.cx, address.cy);
      const attempts = (this.backoff.get(key)?.attempts ?? 0) + 1;
      const wait = Math.min(BACKOFF_BASE_MS * (1 << Math.min(attempts, 5)), BACKOFF_MAX_MS);
      this.backoff.set(key, { attempts, untilMs: now + wait });
    }
  }

  private backoffKey(cx: number, cy: number): string {
    return `${cx},${cy}`;
  }

  /** One-line status for the debug overlay / boot log. */
  describe(): string {
    const manifest = this.manifestValue;
    if (manifest === null || !manifest.hasMap) {
      return `map: no world (${this.lastErrorValue ?? "unconfigured"})`;
    }
    const spec = manifest.specHash.slice(0, 8);
    return (
      `map: world=${manifest.width}x${manifest.height} chunk=${manifest.chunkSize} spec=${spec} ` +
      `tierA=${this.overviewValue?.columns ?? 0}x${this.overviewValue?.rows ?? 0} ` +
      `cache=${this.cache.size} degraded=${this.degradedChunks}`
    );
  }
}

/** Flag bits at a world tile within a resident chunk, or null for a tile outside it. */
export function chunkFlagsAt(chunk: CachedChunk, manifest: MapManifest, tileX: number, tileY: number): number | null {
  const ox = chunkOrigin(manifest.minX, chunk.cx, manifest.chunkSize);
  const oy = chunkOrigin(manifest.minY, chunk.cy, manifest.chunkSize);
  const localX = tileX - ox;
  const localY = tileY - oy;
  if (localX < 0 || localY < 0 || localX >= chunk.chunkSize || localY >= chunk.chunkSize) return null;
  return chunk.flags[localY * chunk.chunkSize + localX] ?? 0;
}

/** A spec-mismatch error (409 `spec-mismatch`) — the world was regenerated. */
export function isSpecMismatch(error: unknown): boolean {
  return (
    typeof error === "object" &&
    error !== null &&
    "code" in error &&
    (error as { code?: unknown }).code === "spec-mismatch"
  );
}

function messageOf(error: unknown): string {
  return error instanceof Error ? error.message : "Map request failed.";
}

/** The tile rect a chunk set covers, for entity fencing against the same rect. */
export function chunkRectToTileRect(rect: ChunkRect, manifest: MapManifest): TileRect {
  return {
    minX: chunkOrigin(manifest.minX, rect.cxMin, manifest.chunkSize),
    minY: chunkOrigin(manifest.minY, rect.cyMin, manifest.chunkSize),
    maxX: Math.min(chunkOrigin(manifest.minX, rect.cxMax + 1, manifest.chunkSize) - 1, manifest.maxX),
    maxY: Math.min(chunkOrigin(manifest.minY, rect.cyMax + 1, manifest.chunkSize) - 1, manifest.maxY)
  };
}
