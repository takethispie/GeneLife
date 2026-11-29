import { expect, test } from "@playwright/test";
import { hudField, openWorld } from "./helpers";

/**
 * The streamed two-tier viewport, proven against a procedural chunk-streamed world
 * (`?fixtures=1&streaming=1`): the tile-true tier is drawn from chunks under the
 * camera, and the whole-map view is the Tier-A cartogram rather than a downsampled
 * tile render.
 */
function streamUrl(playerId: string): string {
  return `/?fixtures=1&streaming=1&playerId=${encodeURIComponent(playerId)}`;
}

test.describe("streamed two-tier viewport", () => {
  test("draws tiles when zoomed in and the cartogram when zoomed out", async ({ page }) => {
    const errors: string[] = [];
    page.on("pageerror", (error) => errors.push(error.message));
    page.on("console", (message) => {
      if (message.type() === "error") errors.push(message.text());
    });

    await openWorld(page, streamUrl("e2e-stream"));

    await expect(hudField(page, "connection")).toHaveText("Connected");
    await expect(hudField(page, "map")).toHaveText("fixture-stream");

    await page.keyboard.press("F3");
    const debug = page.locator(".debug-overlay");
    await expect(debug).toBeVisible();

    // Local view: the tile-true tier carries the view and chunks are resident.
    await expect(debug).toContainText("tier tiles", { timeout: 5_000 });
    await expect
      .poll(async () => debug.textContent(), { timeout: 5_000 })
      .toMatch(/resident chunks [1-9]/);

    // Zoom out to the whole-world view: the cartogram carries it, tiles stop.
    const box = await page.locator("#app canvas").boundingBox();
    if (box === null) throw new Error("canvas missing");
    await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
    for (let i = 0; i < 30; i++) await page.mouse.wheel(0, 240);

    await expect(debug).toContainText("tier cartogram", { timeout: 5_000 });

    // Zoom back in: per-tile detail returns.
    for (let i = 0; i < 40; i++) await page.mouse.wheel(0, -240);
    await expect(debug).toContainText("tier tiles", { timeout: 5_000 });

    expect(errors).toEqual([]);
  });

  test("hud map id reflects the streamed world's spec hash", async ({ page }) => {
    await openWorld(page, streamUrl("e2e-stream-2"));
    await expect(hudField(page, "map")).toHaveText("fixture-stream");
    await expect(hudField(page, "version")).toHaveText("1");
  });
});
