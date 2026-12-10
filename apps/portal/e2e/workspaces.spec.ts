import { expect, test } from "@playwright/test";

import { LOCALES, presentBusinessCookie } from "./support.ts";

/*
 * W01 pages without an API (stubbed suite): they fail closed. Their working states (directory, creation, switching,
 * isolation) need a verified session and run against the real API in e2e-identity/workspaces.spec.ts.
 */
for (const locale of LOCALES) {
  test(`${locale}: workspace selection and onboarding redirect a signed-out browser to sign-in with a safe return path`, async ({ page }) => {
    await page.goto(`/${locale}/workspaces`);
    await expect(page).toHaveURL(`/${locale}/login`); // the default destination is not repeated as returnTo
    await page.goto(`/${locale}/onboarding`);
    await expect(page).toHaveURL(`/${locale}/login?returnTo=%2F${locale}%2Fonboarding`);
  });

  test(`${locale}: with an unverifiable session both pages show the unavailable state and no workspace data`, async ({ page }) => {
    await presentBusinessCookie(page);
    for (const path of [`/${locale}/workspaces`, `/${locale}/onboarding`]) {
      const response = await page.goto(path);
      expect(response?.headers()["cache-control"]).toContain("no-store");
      await expect(page.locator("[data-access-state]")).toBeVisible();
      await expect(page.locator("[data-onboarding-form], [data-workspace-list]")).toHaveCount(0);
    }
  });
}

test("the workspaces gateway is an allow-list: other methods, paths and query keys are 404 without an upstream call", async ({ request }) => {
  for (const [method, path] of [
    ["DELETE", "/api/v1/workspaces"],
    ["OPTIONS", "/api/v1/workspaces"],
    ["GET", "/api/v1/workspaces?other=1"],
    ["GET", "/api/v1/workspaces?limit=1e2"],
    ["GET", "/api/v1/workspaces/not-a-uuid"],
    ["GET", "/api/v1/workspaces/0f8fad5b-d9cb-469f-a165-70867728950e/members"],
    ["GET", "/api/v1/workspaces/..%2Fauth%2Fsession"],
    ["PATCH", "/api/v1/workspaces/0f8fad5b-d9cb-469f-a165-70867728950e"],
  ] as const) {
    const response = await request.fetch(path, { method });
    expect(response.status(), `${method} ${path}`).toBe(404);
    expect(response.headers()["cache-control"]).toContain("no-store");
    expect(response.headers()["set-cookie"]).toBeUndefined();
  }
});
