import { Sprite, type Container } from "pixi.js";
import type { MapManifest } from "../../contracts/hub";
import type { Cartogram } from "../../simulation/map/map-tier-a";
import { cartogramTexture } from "./cartogram-texture";

/**
 * Tier A in the WORLD view: the whole-world cartogram, one texel per chunk,
 * drawn UNDER the tile-true layer and sized to the world extent.
 *
 * This is what makes the browser's whole-map view a cartogram rather than a
 * downsampled tile render (world-scale-migration-32000 §2): when the zoom gate
 * suppresses the tile tier, only this layer is drawn, and at the whole-map fit
 * zoom it fills the screen at one pixel per chunk. It is also the backdrop behind
 * the tile tier, so a chunk that has not streamed in yet shows the cartogram
 * underneath instead of a blank.
 */
export class OverviewLayer {
  private sprite: Sprite | null = null;
  private builtSpec = "";
  private readonly textureFn: (cartogram: Cartogram) => ReturnType<typeof cartogramTexture>;

  constructor(
    private readonly world: Container,
    textureFn: (cartogram: Cartogram) => ReturnType<typeof cartogramTexture> = cartogramTexture
  ) {
    this.textureFn = textureFn;
  }

  render(cartogram: Cartogram | null, manifest: MapManifest | null): void {
    if (cartogram === null || manifest === null || !manifest.hasMap) {
      if (this.sprite !== null) this.sprite.visible = false;
      return;
    }

    if (this.builtSpec !== manifest.specHash || this.sprite === null) {
      this.rebuild(cartogram, manifest);
    }
    if (this.sprite !== null) this.sprite.visible = true;
  }

  private rebuild(cartogram: Cartogram, manifest: MapManifest): void {
    const texture = this.textureFn(cartogram);
    if (this.sprite !== null) {
      this.world.removeChild(this.sprite);
      this.sprite.destroy();
      this.sprite = null;
    }
    if (texture === null) return;

    const sprite = new Sprite(texture);
    sprite.anchor.set(0, 0);
    sprite.position.set(manifest.minX, manifest.minY);
    sprite.width = cartogram.columns * manifest.chunkSize;
    sprite.height = cartogram.rows * manifest.chunkSize;
    this.world.addChildAt(sprite, 0);
    this.sprite = sprite;
    this.builtSpec = manifest.specHash;
  }

  destroy(): void {
    if (this.sprite !== null) {
      this.world.removeChild(this.sprite);
      this.sprite.destroy();
      this.sprite = null;
    }
    this.builtSpec = "";
  }
}
