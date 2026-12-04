import { expect, test as base, type Page } from "@playwright/test";
import { socialAdminOverview } from "./social-fixtures";

const test = base.extend<{ pageErrors: string[] }>({
  pageErrors: async ({ page }, use) => {
    const errors: string[] = [];
    page.on("pageerror", (error) => errors.push(error.message));
    await use(errors);
  }
});

test.afterEach(({ pageErrors }) => {
  expect(pageErrors).toEqual([]);
});


async function mockSocialApi(page: Page): Promise<void> {
  await page.route("**/appsettings*.json", async (route) => {
    const origin = new URL(route.request().url()).origin;
    await route.fulfill({ json: { AdminPlayerId: "admin-ui", ApiBaseUrl: origin } });
  });

  await page.route("**/api/**", async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    if (request.method() === "OPTIONS") {
      await route.fulfill({ status: 204 });
      return;
    }
    if (request.method() === "POST" && url.pathname === "/api/auth/local-admin") {
      await route.fulfill({
        json: { accessToken: "e2e-admin-token", expiresAt: "2099-01-01T00:00:00+00:00" }
      });
      return;
    }
    if (request.method() === "GET" && url.pathname === "/api/social/admin/overview") {
      await route.fulfill({ json: socialAdminOverview });
      return;
    }
    await route.fulfill({
      status: 404,
      contentType: "application/json",
      body: JSON.stringify({ error: "unmocked", pathname: url.pathname })
    });
  });
}

test("renders the social moderation overview", async ({ page }) => {
  await mockSocialApi(page);
  await page.goto("/social");
  await expect(page.getByRole("heading", { name: "Social", level: 1 })).toBeVisible({
    timeout: 30_000
  });
  await expect(page).toHaveTitle("Social");
  await expect(page.locator(".alert.alert-danger")).toHaveCount(0);

  await expect(page.getByText("Central Cafe (#900)")).toBeVisible();
  await expect(page.getByText("evidenced message")).toBeVisible();
  await expect(page.getByText("first warning")).toBeVisible();
  await expect(page.getByText("alice", { exact: true }).first()).toBeVisible();
  await expect(page.getByText("12", { exact: true })).toBeVisible();
  await expect(page.getByText("30 day retention")).toBeVisible();
});
