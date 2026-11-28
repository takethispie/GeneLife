import type { MapBuilding, MapManifest } from "../contracts/hub";
import type { TileRect } from "../net/viewport-client";
import type { SimulationStore, RenderState } from "../simulation/store";
import type { ChunkCache } from "../simulation/map/chunk-cache";
import type { Cartogram } from "../simulation/map/map-tier-a";
import type { ClientSettings } from "../ui/settings";
import { Camera } from "./camera";
import type { DebugMetrics } from "./debug-overlay";
import type { PixiScene } from "./pixi-app";
import { TileLayer } from "./map/tile-layer";
import { OverviewLayer } from "./map/overview-layer";
import { MinimapLayer } from "./map/minimap-layer";
import { BuildingLayer } from "./map/building-layer";
import { GenosLayer } from "./genos-layer";
import { SelectionLayer } from "./selection-layer";
import { createSceneTextures, destroyTextures, type SceneTextures } from "./textures";
import type { RenderGenos } from "../simulation/interpolation";

/**
 * The streamed map view handed to the renderer each frame. When present, the
 * tile-true tier draws from the chunk cache for `viewportTiles` only, and the
 * Tier-A cartogram is the backdrop / whole-map view — the renderer never touches a
 * whole-world tile array.
 */
export interface MapStreamView {
  manifest: MapManifest;
  cartogram: Cartogram | null;
  cache: ChunkCache;
  /** The chunk-aligned viewport rect the tiles and entities are scoped by. */
  viewportTiles: TileRect;
  /** Zoom gate: when false, the cartogram alone carries the view. */
  showTiles: boolean;
  seed: number;
}

export interface SceneStats extends DebugMetrics {
  visibleRoads: number;
  visibleEntryMarkers: number;
  labelCount: number;
  genosLabels: number;
  localPlayerVisible: boolean;
}

export interface SceneRendererOptions {
  pixi: PixiScene;
  store: SimulationStore;
  camera: Camera;
  getSettings: () => ClientSettings;
  onStats: (stats: SceneStats) => void;
  onViewportRect: (rect: TileRect) => void;
  onMapChanged: () => void;
  /**
   * When provided and non-null, the renderer uses the streamed two-tier path
   * (cartogram + chunk-cache tiles) instead of the whole-map snapshot path.
   */
  getMapStream?: () => MapStreamView | null;
}

/**
 * Frame-oriented renderer. It reads the simulation store, never mutates network
 * state, and creates Pixi objects only from the render loop.
 */
export class SceneRenderer {
  private textures: SceneTextures | null = null;
  private tiles: TileLayer | null = null;
  private buildings: BuildingLayer | null = null;
  private genoses: GenosLayer | null = null;
  private selection: SelectionLayer | null = null;
  private lastMapKey = "";
  private lastScreenWidth = -1;
  private lastScreenHeight = -1;
  private tickIntervalMs = 40;
  private interpolationDelayMs = 120;
  private frameAverageMs = 16.7;
  private lastStatsAt = 0;
  private overview: OverviewLayer | null = null;
  private minimap: MinimapLayer | null = null;
  private selectedBuilding: MapBuilding | null = null;
  private hoverTile: { x: number; y: number; walkable: boolean } | null = null;
  private targetTile: { x: number; y: number } | null = null;
  /** The interpolated positions from the most recent frame, for pointer picking. */
  private lastRenderState: RenderState | null = null;
  private readonly options: SceneRendererOptions;
  /** Stable lookup so the genos layer reads names without a per-frame closure. */
  private readonly nameOf = (networkId: number): string =>
    this.options.store.genoses.get(networkId)?.name ?? "";

  constructor(options: SceneRendererOptions) {
    this.options = options;
  }

  init(): void {
    const { pixi } = this.options;
    if (pixi.layers === null) throw new Error("Pixi scene is not initialized");
    this.textures = createSceneTextures(pixi.app.renderer);
    this.tiles = new TileLayer(pixi.layers.terrain, pixi.layers.roads, this.textures.white);
    this.buildings = new BuildingLayer(pixi.layers.buildings, pixi.layers.effects, this.textures);
    this.genoses = new GenosLayer(pixi.layers.genoses, this.textures);
    this.selection = new SelectionLayer(pixi.layers.selection);
    this.overview = new OverviewLayer(pixi.world);
    this.minimap = new MinimapLayer(pixi.layers.overlay);
    pixi.onFrame((deltaMs) => this.frame(deltaMs));
  }

  setTickInterval(ms: number): void {
    if (Number.isFinite(ms) && ms > 0) this.tickIntervalMs = ms;
  }

  setInterpolationDelay(ms: number): void {
    if (Number.isFinite(ms) && ms >= 0) this.interpolationDelayMs = ms;
  }

  setHover(tile: { x: number; y: number } | null, walkable: boolean): void {
    this.hoverTile = tile === null ? null : { x: tile.x, y: tile.y, walkable };
  }

  setTarget(tile: { x: number; y: number } | null): void {
    this.targetTile = tile === null ? null : { x: tile.x, y: tile.y };
  }

  setSelectedBuilding(building: MapBuilding | null): void {
    this.selectedBuilding = building;
  }

  /**
   * The interpolated genos positions drawn in the last frame. Pointer picking
   * reads these so a click lands on the same place the sprite is drawn, not on
   * the older snapshot.
   */
  renderGenoses(): Iterable<RenderGenos> {
    return this.lastRenderState?.genoses.values() ?? [];
  }

  dispose(): void {
    this.tiles?.destroy();
    this.buildings?.destroy();
    this.genoses?.destroy();
    this.selection?.destroy();
    this.overview?.destroy();
    this.minimap?.destroy();
    if (this.textures !== null) destroyTextures(this.textures);
    this.tiles = null;
    this.buildings = null;
    this.genoses = null;
    this.selection = null;
    this.overview = null;
    this.minimap = null;
    this.textures = null;
  }

  private syncCameraViewport(): void {
    const width = this.options.pixi.screenWidth;
    const height = this.options.pixi.screenHeight;
    if (width === this.lastScreenWidth && height === this.lastScreenHeight) return;
    this.lastScreenWidth = width;
    this.lastScreenHeight = height;
    this.options.camera.resize(width, height);
  }

  private frame(deltaMs: number): void {
    const { pixi, store, camera } = this.options;
    const settings = this.options.getSettings();
    const frames = Math.max(1, deltaMs);
    this.frameAverageMs = this.frameAverageMs * 0.9 + frames * 0.1;
    this.syncCameraViewport();
    camera.update(deltaMs / 1000);
    pixi.applyCamera(camera.containerX(), camera.containerY(), camera.zoom);

    const stream = this.options.getMapStream?.() ?? null;
    const map = store.map;
    if (map === null && stream === null) {
      this.lastRenderState = null;
      this.genoses?.renderNoWorld();
      this.minimap?.render(null, null, null, pixi.screenWidth, pixi.screenHeight);
      this.lastStatsAt = 0;
      return;
    }

    // The camera extent is owned by the caller (the manifest for a streamed world,
    // the decoded map for a whole-map snapshot), so the renderer only reacts to a
    // change of WORLD IDENTITY here — not to a moving viewport window.
    if (map !== null) {
      const worldKey = map.mapId;
      if (worldKey !== this.lastMapKey) {
        this.lastMapKey = worldKey;
        this.options.onMapChanged();
      }
    }

    const renderState = store.getRenderState(performance.now(), {
      tickIntervalMs: this.tickIntervalMs,
      interpolationDelayMs: settings.reduceMotion ? 0 : this.interpolationDelayMs,
      snapDistance: 3,
      reducedMotion: settings.reduceMotion
    });
    this.lastRenderState = renderState;

    let tileStats = { tiles: 0, roads: 0 };
    if (stream !== null) {
      this.overview?.render(stream.cartogram, stream.manifest);
      if (stream.showTiles) {
        tileStats =
          this.tiles?.renderStreaming(stream.cache, stream.manifest, stream.viewportTiles, stream.seed) ??
          { tiles: 0, roads: 0 };
      } else {
        this.tiles?.clear();
      }
      this.minimap?.render(
        stream.cartogram,
        stream.manifest,
        stream.viewportTiles,
        pixi.screenWidth,
        pixi.screenHeight
      );
    } else {
      this.overview?.render(null, null);
      this.minimap?.render(null, null, null, pixi.screenWidth, pixi.screenHeight);
      if (map !== null) tileStats = this.tiles?.render(map, camera) ?? { tiles: 0, roads: 0 };
    }

    const tileSize = map?.tileSize ?? 1;
    const ownGenos = store.ownGenosId;
    const genosStats = this.genoses?.render(renderState, ownGenos, this.nameOf, camera, tileSize) ?? {
      visible: 0,
      total: 0,
      labels: 0,
      localVisible: false
    };

    let buildingStats = { buildings: 0, entries: 0, labels: 0 };
    if (map !== null) {
      buildingStats = this.buildings?.render(map, camera) ?? buildingStats;
      this.selection?.setHover(map, this.hoverTile, this.hoverTile?.walkable ?? false);
      this.selection?.setTarget(map, this.targetTile);
      this.selection?.setBuilding(map, this.selectedBuilding);
    }

    const rect = map !== null ? camera.visibleTileRect(map) : camera.visibleTiles();
    this.options.onViewportRect(rect);

    const now = performance.now();
    if (now - this.lastStatsAt >= 250) {
      this.lastStatsAt = now;
      const stats: SceneStats = {
        fps: 1000 / Math.max(1, this.frameAverageMs),
        frameTimeMs: this.frameAverageMs,
        mapId: map?.mapId ?? stream?.manifest.specHash ?? "",
        mapVersion: map?.version ?? 0,
        cameraX: camera.center.x,
        cameraY: camera.center.y,
        zoom: camera.zoom,
        visibleTiles: tileStats.tiles,
        visibleRoads: tileStats.roads,
        visibleBuildings: buildingStats.buildings,
        visibleEntryMarkers: buildingStats.entries,
        labelCount: buildingStats.labels,
        genosLabels: genosStats.labels,
        visibleGenoses: genosStats.visible,
        totalGenoses: genosStats.total,
        localPlayerVisible: genosStats.localVisible,
        tick: renderState?.tick ?? store.tick,
        bufferFrames: renderState?.frameCount ?? 0,
        interpolationDelayMs: renderState?.interpolationDelayMs ?? 0,
        inputAckP50Ms: 0,
        inputAckP95Ms: 0,
        bytesPerSecond: 0,
        reconnectCount: 0,
        renderer: pixi.rendererName,
        buildStamp: "dev",
        streamShowTiles: stream?.showTiles ?? false,
        residentChunks: stream?.cache.size ?? 0
      };
      this.options.onStats(stats);
    }
  }
}
