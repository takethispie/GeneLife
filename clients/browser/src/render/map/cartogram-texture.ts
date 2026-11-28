import { Texture } from "pixi.js";
import type { Cartogram } from "../../simulation/map/map-tier-a";

/**
 * Uploads a Tier-A cartogram (one RGBA texel per chunk) as a Pixi texture.
 *
 * Returns null when no 2D canvas is available (e.g. a headless unit-test
 * environment) so the cartogram layer degrades to "hidden" rather than throwing —
 * the cartogram is a view aid, never a hard dependency of the session.
 */
export function cartogramTexture(cartogram: Cartogram): Texture | null {
  if (typeof document === "undefined") return null;
  const canvas = document.createElement("canvas");
  canvas.width = cartogram.columns;
  canvas.height = cartogram.rows;
  const context = canvas.getContext("2d");
  if (context === null) return null;
  const imageData = context.createImageData(cartogram.columns, cartogram.rows);
  imageData.data.set(cartogram.rgba);
  context.putImageData(imageData, 0, 0);
  return Texture.from(canvas);
}
