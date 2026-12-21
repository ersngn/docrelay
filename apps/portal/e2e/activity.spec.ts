import { expect, test } from "@playwright/test";

import { LOCALES, WS, open } from "./support.ts";

/*
 * U01-T02 BUS-14 in the stubbed suite (no API configured). The page needs a verified session and fails closed here; its
 * working states run against the real API in e2e-identity/activity.spec.ts. The gateway is exercised through the real
 * Next.js route: ListActivity reaches it (503 only because no API origin is configured); every other method or query shape
 * is a 404 decided before any upstream call. Synthetic identifiers only.
 */
const base = `/api/v1/workspaces/${WS}/activity`;

test("ListActivity reaches the gateway; other methods, collectionId and resourceId do not", async ({ request }) => {
  for (const path of [base, `${base}?limit=25&action=workspace.created&from=2026-11-30T21%3A00%3A00.000Z&to=2026-12-01T21%3A00%3A00.000Z`]) {
    const response = await request.get(path);
    expect(response.status(), path).toBe(503);
    expect(response.headers()["cache-control"]).toContain("no-store");
  }
  for (const path of [`${base}?collectionId=${WS}`, `${base}?resourceId=${WS}`, `${base}?action=Workspace`, `${base}/x`]) {
    expect((await request.get(path)).status(), path).toBe(404);
  }
  for (const method of ["POST", "PUT", "PATCH", "DELETE"]) expect((await request.fetch(base, { method })).status(), method).toBe(404);
});

for (const locale of LOCALES) {
  test(`[${locale}] the activity page fails closed without a verifiable session and shows no activity`, async ({ page }) => {
    await open(page, `/${locale}/w/${WS}/activity`, { businessCookie: true });
    await expect(page.locator("[data-access-state=unavailable]").first()).toBeVisible();
    await expect(page.locator("[data-activity-log]")).toHaveCount(0);
  });
}
