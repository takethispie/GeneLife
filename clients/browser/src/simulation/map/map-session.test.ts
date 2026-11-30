import { describe, expect, it } from "vitest";
import type {
  MapBuilding,
  MapChunk,
  MapChunkBatch,
  MapManifest,
  MapOverview
} from "../../contracts/hub";
import { MAP_OVERVIEW_ENCODING_VERSION } from "../../contracts/hub";
import { CHUNK_SIZE, type ChunkRect } from "./chunk-protocol";
import { computeViewport } from "./map-viewport";
import { MapSession, type MapTransport } from "./map-session";

function manifest(specHash = "spec-a"): MapManifest {
  return {
    hasMap: true,
    specHash,
    width: 32000,
    height: 32000,
    chunkSize: CHUNK_SIZE,
    tileEncodingVersion: 1,
    minX: -16000,
    minY: -16000,
    maxX: 15999,
    maxY: 15999,
    chunksPerSideX: 500,
    chunksPerSideY: 500
  };
}

function overview(specHash = "spec-a"): MapOverview {
  return {
    specHash,
    overviewEncodingVersion: MAP_OVERVIEW_ENCODING_VERSION,
    chunkSize: CHUNK_SIZE,
    width: 32000,
    height: 32000,
    columns: 2,
    rows: 2,
    cells: [
      { row: 0, start: 0, length: 2, class: "Settled" },
      { row: 1, start: 0, length: 2, class: "Settled" }
    ]
  };
}

function landChunk(cx: number, cy: number): MapChunk {
  const tiles = [];
  for (let y = 0; y < CHUNK_SIZE; y++) tiles.push({ x: 0, y, length: CHUNK_SIZE, flags: "Land" });
  return { cx, cy, tiles };
}

function batchFor(rect: ChunkRect, specHash: string): MapChunkBatch {
  const chunks: MapChunk[] = [];
  for (let cy = rect.cyMin; cy <= rect.cyMax; cy++) {
    for (let cx = rect.cxMin; cx <= rect.cxMax; cx++) chunks.push(landChunk(cx, cy));
  }
  return {
    specHash,
    tileEncodingVersion: 1,
    chunkSize: CHUNK_SIZE,
    minX: -16000,
    minY: -16000,
    maxX: 15999,
    maxY: 15999,
    chunks,
    buildings: []
  };
}

class StubTransport implements MapTransport {
  manifests: MapManifest[] = [manifest()];
  overviews: MapOverview[] = [overview()];
  chunkCalls = 0;
  manifestCalls = 0;
  overviewCalls = 0;
  fetchChunksImpl: (rect: ChunkRect, specHash?: string) => Promise<MapChunkBatch> = (rect, specHash) =>
    Promise.resolve(batchFor(rect, specHash ?? "spec-a"));

  fetchManifest(): Promise<MapManifest> {
    const value = this.manifests[Math.min(this.manifestCalls, this.manifests.length - 1)]!;
    this.manifestCalls++;
    return Promise.resolve(value);
  }

  fetchOverview(specHash?: string): Promise<MapOverview> {
    const value = this.overviews[Math.min(this.overviewCalls, this.overviews.length - 1)]!;
    this.overviewCalls++;
    void specHash;
    return Promise.resolve(value);
  }

  fetchChunks(rect: ChunkRect, specHash?: string): Promise<MapChunkBatch> {
    this.chunkCalls++;
    return this.fetchChunksImpl(rect, specHash);
  }
}

const camera = { centerX: 0, centerY: 0, pixelsPerTile: 32, screenWidth: 1280, screenHeight: 720 };

describe("MapSession", () => {
  it("opens with the manifest + overview and builds Tier A from the overview alone", async () => {
    const session = new MapSession(new StubTransport());
    expect(await session.open()).toBe(true);
    expect(session.isOpen).toBe(true);
    expect(session.manifest?.width).toBe(32000);
    expect(session.cartogram?.columns).toBe(2);
    expect(session.cache.currentSpecHash).toBe("spec-a");
  });

  it("refuses a manifest with an unsupported tile encoding", async () => {
    const transport = new StubTransport();
    transport.manifests = [{ ...manifest(), tileEncodingVersion: 99 }];
    const session = new MapSession(transport);
    expect(await session.open()).toBe(false);
    expect(session.lastError).toMatch(/encoding/);
  });

  it("fetches the missing chunks for a viewport in ONE batch and fills the cache", async () => {
    const transport = new StubTransport();
    const session = new MapSession(transport);
    await session.open();
    transport.chunkCalls = 0;

    const view = computeViewport(camera, manifest(), 1);
    await session.loadViewport(view);

    expect(transport.chunkCalls).toBe(1);
    const expected = (view.chunks.cxMax - view.chunks.cxMin + 1) * (view.chunks.cyMax - view.chunks.cyMin + 1);
    expect(session.cache.size).toBe(expected);
  });

  it("does not re-request chunks that are already resident", async () => {
    const transport = new StubTransport();
    const session = new MapSession(transport);
    await session.open();
    const view = computeViewport(camera, manifest(), 1);
    await session.loadViewport(view);
    transport.chunkCalls = 0;

    await session.loadViewport(view);
    expect(transport.chunkCalls).toBe(0);
  });

  it("returns early on the zoom gate: below the threshold no chunk is requested", async () => {
    const transport = new StubTransport();
    const session = new MapSession(transport);
    await session.open();
    transport.chunkCalls = 0;

    const fit = Math.min(camera.screenWidth / 32000, camera.screenHeight / 32000);
    const view = computeViewport({ ...camera, pixelsPerTile: fit }, manifest(), 1);
    expect(view.showTiles).toBe(false);
    await session.loadViewport(view);

    expect(transport.chunkCalls).toBe(0);
    expect(session.cache.size).toBe(0);
    // The cartogram is still there to carry the whole-map view.
    expect(session.cartogram).not.toBeNull();
  });

  it("keeps the last good map on failure and backs off instead of blanking", async () => {
    let clock = 0;
    const transport = new StubTransport();
    const session = new MapSession(transport, { now: () => clock });
    await session.open();
    const view = computeViewport(camera, manifest(), 1);

    transport.fetchChunksImpl = () => Promise.reject(new Error("network down"));
    await session.loadViewport(view);

    expect(session.cache.size).toBe(0);
    expect(session.degradedChunks).toBeGreaterThan(0);
    expect(session.lastError).toMatch(/network down/);
    expect(session.cartogram).not.toBeNull();

    // A second attempt within the backoff window is skipped entirely.
    transport.chunkCalls = 0;
    clock = 100;
    await session.loadViewport(view);
    expect(transport.chunkCalls).toBe(0);

    // Past the backoff window it retries.
    transport.fetchChunksImpl = (rect, specHash) => Promise.resolve(batchFor(rect, specHash ?? "spec-a"));
    clock = 10_000;
    await session.loadViewport(view);
    expect(transport.chunkCalls).toBe(1);
    expect(session.degradedChunks).toBe(0);
    expect(session.cache.size).toBeGreaterThan(0);
  });

  it("recovers from a mid-session spec change: re-open, purge, retry once", async () => {
    const transport = new StubTransport();
    const session = new MapSession(transport);
    await session.open();
    expect(session.cache.currentSpecHash).toBe("spec-a");

    // Prime the cache, then flip the spec hash on the server side.
    const view = computeViewport(camera, manifest(), 1);
    await session.loadViewport(view);
    expect(session.cache.size).toBeGreaterThan(0);

    transport.manifests = [manifest("spec-a"), manifest("spec-b")];
    transport.overviews = [overview("spec-a"), overview("spec-b")];
    const mismatch = { code: "spec-mismatch", message: "regenerated" };
    transport.fetchChunksImpl = (rect, specHash) =>
      specHash === "spec-b" ? Promise.resolve(batchFor(rect, "spec-b")) : Promise.reject(mismatch);

    // A new area, so chunks are missing and a request is actually issued.
    const view2 = computeViewport({ ...camera, centerX: 5000, centerY: 5000 }, manifest(), 1);
    await session.loadViewport(view2);

    expect(session.specPurgeCount).toBe(1);
    expect(session.cache.currentSpecHash).toBe("spec-b");
    expect(session.lastError).toBeNull();
  });

  it("reads flag bits from a resident chunk and reports absent chunks", async () => {
    const transport = new StubTransport();
    const session = new MapSession(transport);
    await session.open();
    const view = computeViewport(camera, manifest(), 1);
    await session.loadViewport(view);

    // A tile at the min corner of the first requested chunk is Land (bit 1).
    const cx0 = -16000 + view.chunks.cxMin * CHUNK_SIZE;
    const cy0 = -16000 + view.chunks.cyMin * CHUNK_SIZE;
    expect(session.flagsAtWorldTile(cx0, cy0)).toBe(1);
    expect(session.hasChunkAt(cx0, cy0)).toBe(true);
    // Far away, the chunk is not resident.
    expect(session.flagsAtWorldTile(15000, 15000)).toBeNull();
  });

  it("scopes buildings to the viewport batch", async () => {
    const building: MapBuilding = {
      networkId: 7,
      kind: "house",
      name: "Home",
      district: "A",
      x: 0,
      y: 0,
      width: 2,
      height: 2,
      entryX: 0,
      entryY: 2
    };
    const transport = new StubTransport();
    const session = new MapSession(transport);
    await session.open();
    transport.fetchChunksImpl = (rect, specHash) =>
      Promise.resolve({ ...batchFor(rect, specHash ?? "spec-a"), buildings: [building] });

    await session.loadViewport(computeViewport(camera, manifest(), 1));
    expect(session.buildings).toEqual([building]);
  });
});
