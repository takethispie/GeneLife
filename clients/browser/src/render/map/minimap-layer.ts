import { Container, Graphics, Sprite, type Texture } from "pixi.js";
import type { MapManifest } from "../../contracts/hub";
import type { Cartogram } from "../../simulation/map/map-tier-a";
import { tileToChunk, type TileRect } from "../../simulation/map/chunk-protocol";
import { cartogramTexture } from "./cartogram-texture";

const MINIMAP_SIZE = 176;
const MINIMAP_MARGIN = 14;
const MINIMAP_PADDING = 4;

/**
 * The screen-space minimap. Its world layer IS the Tier-A cartogram (the server's
 * coarse overview, one texel per chunk), always resident and never derived from
 * tiles; its viewport rectangle is a PURE TRANSFORM of the camera rect, carrying
 * no data of its own (chunk-cache-design §7). Tier B is never shrunk into it.
 *
 * The minimap lives on the stage, outside the world container, so the camera
 * transform never scales it.
 */
export class MinimapLayer {
  private readonly background = new Graphics();
  private readonly marker = new Graphics();
  private mapSprite: Sprite | null = null;
  private builtSpec = "";
  private readonly textureFn: (cartogram: Cartogram) => Texture | null;

  constructor(
    private readonly overlay: Container,
    textureFn: (cartogram: Cartogram) => Texture | null = cartogramTexture
  ) {
    this.textureFn = textureFn;
    this.overlay.addChild(this.background);
    this.overlay.addChild(this.marker);
    this.background.visible = false;
    this.marker.visible = false;
  }

  render(
    cartogram: Cartogram | null,
    manifest: MapManifest | null,
    viewportTiles: TileRect | null,
    screenWidth: number,
    screenHeight: number
  ): void {
    if (cartogram === null || manifest === null || !manifest.hasMap) {
      this.background.visible = false;
      this.marker.visible = false;
      if (this.mapSprite !== null) this.mapSprite.visible = false;
      return;
    }

    const size = MINIMAP_SIZE;
    const x = Math.max(MINIMAP_MARGIN, screenWidth - size - MINIMAP_MARGIN);
    const y = Math.max(MINIMAP_MARGIN, screenHeight - size - MINIMAP_MARGIN);

    if (this.builtSpec !== manifest.specHash || this.mapSprite === null) {
      this.buildMapSprite(cartogram, manifest, size);
    }

    this.background.clear();
    this.background.roundRect(x, y, size, size, 4);
    this.background.fill({ color: 0x0b0e12, alpha: 0.82 });
    this.background.roundRect(x, y, size, size, 4);
    this.background.stroke({ width: 1, color: 0x44515f, alpha: 0.9 });
    this.background.visible = true;

    const inner = size - MINIMAP_PADDING * 2;
    if (this.mapSprite !== null) {
      this.mapSprite.position.set(x + MINIMAP_PADDING, y + MINIMAP_PADDING);
      this.mapSprite.width = inner;
      this.mapSprite.height = inner;
      this.mapSprite.visible = true;
    }

    this.marker.clear();
    if (viewportTiles !== null) {
      const pxPerChunkX = inner / Math.max(1, manifest.chunksPerSideX);
      const pxPerChunkY = inner / Math.max(1, manifest.chunksPerSideY);
      const start = tileToChunk(viewportTiles.minX, viewportTiles.minY, manifest.minX, manifest.minY, manifest.chunkSize);
      const end = tileToChunk(viewportTiles.maxX, viewportTiles.maxY, manifest.minX, manifest.minY, manifest.chunkSize);
      const rx = x + MINIMAP_PADDING + start.cx * pxPerChunkX;
      const ry = y + MINIMAP_PADDING + start.cy * pxPerChunkY;
      const rw = Math.max(2, (end.cx - start.cx + 1) * pxPerChunkX);
      const rh = Math.max(2, (end.cy - start.cy + 1) * pxPerChunkY);
      this.marker.rect(rx, ry, rw, rh);
      this.marker.stroke({ width: 1, color: 0xffe38a, alpha: 0.95 });
    }
    this.marker.visible = true;
  }

  private buildMapSprite(cartogram: Cartogram, manifest: MapManifest, size: number): void {
    if (this.mapSprite !== null) {
      this.overlay.removeChild(this.mapSprite);
      this.mapSprite.destroy();
      this.mapSprite = null;
    }
    const texture = this.textureFn(cartogram);
    if (texture === null) return;
    const sprite = new Sprite(texture);
    sprite.anchor.set(0, 0);
    // Insert beneath the marker so the viewport outline stays on top.
    this.overlay.addChildAt(sprite, this.overlay.getChildIndex(this.marker));
    sprite.width = size - MINIMAP_PADDING * 2;
    sprite.height = size - MINIMAP_PADDING * 2;
    this.mapSprite = sprite;
    this.builtSpec = manifest.specHash;
  }

  destroy(): void {
    if (this.mapSprite !== null) {
      this.overlay.removeChild(this.mapSprite);
      this.mapSprite.destroy();
      this.mapSprite = null;
    }
    this.background.destroy();
    this.marker.destroy();
  }
}
