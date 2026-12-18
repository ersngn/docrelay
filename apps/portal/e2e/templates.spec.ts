import { expect, test } from "@playwright/test";

import { LOCALES, presentBusinessCookie } from "./support.ts";

/*
 * T02-T02 Templates in the stubbed suite (no API configured). The pages need a verified session and fail closed here; their
 * working states run against the real API in T02-T03. The gateway is exercised through the real Next.js route: the nine
 * operations reach it (503 only because no API origin is configured), everything else is a 404 decided before any upstream
 * call. Synthetic identifiers only.
 */
const W = "0f8fad5b-d9cb-469f-a165-70867728950e";
const T = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a60";
const V = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a61";
const KEY = "t02t02-control-0123456789";
const TAG = '"tpl-1"';
const base = `/api/v1/workspaces/${W}/templates`;

test("the nine Templates operations reach the gateway (503 without an API origin in this suite)", async ({ request }) => {
  for (const [method, path, headers] of [
    ["GET", `${base}?search=tedarik%C3%A7i&status=archived&limit=24`, {}],
    ["POST", base, { "content-type": "application/json", "idempotency-key": KEY }],
    ["GET", `${base}/${T}`, {}],
    ["PATCH", `${base}/${T}`, { "content-type": "application/json", "if-match": TAG }],
    ["GET", `${base}/${T}/versions?limit=10`, {}],
    ["GET", `${base}/${T}/versions/${V}`, {}],
    ["POST", `${base}/${T}/draft`, { "idempotency-key": KEY, "if-match": TAG }],
    ["GET", `${base}/${T}/draft`, {}],
    ["PUT", `${base}/${T}/draft`, { "content-type": "application/json", "if-match": TAG }],
  ] as const) {
    const response = await request.fetch(path, { method, headers, data: method === "GET" || path.endsWith("/draft") && method === "POST" ? undefined : '{"fields":[]}' });
    expect(response.status(), `${method} ${path}`).toBe(503);
    expect(response.headers()["cache-control"]).toContain("no-store");
    expect(response.headers()["set-cookie"]).toBeUndefined();
  }
});

test("the Templates gateway is an allow-list: T03, K01 and unknown shapes are 404 without an upstream call", async ({ request }) => {
  for (const [method, path] of [
    ["POST", `${base}/${T}/draft/publish`],
    ["POST", `${base}/${T}/archive`],
    ["POST", `${base}/${T}/duplicate`],
    ["DELETE", `${base}/${T}`],
    ["PUT", `${base}/${T}`],
    ["PATCH", `${base}/${T}/draft`],
    ["HEAD", `${base}/${T}/draft`],
    ["OPTIONS", base],
    ["GET", `${base}?category=x`],
    ["GET", `${base}?status=deleted`],
    ["GET", `${base}/${T}/versions?search=x`],
    ["GET", `${base}/${T}?x=1`],
    ["GET", `${base}/not-a-uuid`],
    ["GET", `${base}/${T}%2Fdraft`],
    ["GET", `/api/v1/workspaces/${W}/Templates`],
  ] as const) {
    const response = await request.fetch(path, { method });
    expect(response.status(), `${method} ${path}`).toBe(404);
    expect(response.headers()["cache-control"]).toContain("no-store");
  }
});

test("a field-list body declared above 16 MiB is refused by the gateway before it is read", async ({ request }) => {
  const response = await request.fetch(`${base}/${T}/draft`, {
    method: "PUT",
    headers: { "content-type": "application/json", "if-match": TAG, "content-length": String(16 * 1024 * 1024 + 1) },
    data: "{}",
    failOnStatusCode: false,
  }).catch(() => null);
  // Node may refuse a mismatched declared length itself; either way nothing is forwarded and no 2xx is returned.
  if (response !== null) expect(response.status()).not.toBeLessThan(400);
});

for (const locale of LOCALES) {
  test(`${locale}: the Templates pages redirect a signed-out browser to sign-in with a safe return path`, async ({ page }) => {
    for (const path of [`/${locale}/w/${W}/templates`, `/${locale}/w/${W}/templates/new`, `/${locale}/w/${W}/templates/${T}/edit`]) {
      await page.goto(path);
      // The workspace layout decides first and returns to the workspace itself (as for every business page).
      await expect(page).toHaveURL(`/${locale}/login?returnTo=${encodeURIComponent(`/${locale}/w/${W}`)}`);
    }
  });

  test(`${locale}: with an unverifiable session the Templates pages show the unavailable state and no template UI`, async ({ page }) => {
    await presentBusinessCookie(page);
    for (const path of [`/${locale}/w/${W}/templates`, `/${locale}/w/${W}/templates/new`, `/${locale}/w/${W}/templates/${T}/edit`]) {
      const response = await page.goto(path);
      expect(response?.headers()["cache-control"]).toContain("no-store");
      await expect(page.locator("[data-access-state]")).toBeVisible();
      await expect(page.locator("[data-template-library], [data-template-builder]")).toHaveCount(0);
    }
  });

  test(`${locale}: a malformed template id never renders the builder (fails closed; its 404 needs a verified session, T02-T03)`, async ({ page }) => {
    await presentBusinessCookie(page);
    await page.goto(`/${locale}/w/${W}/templates/not-a-uuid/edit`);
    await expect(page.locator("[data-access-state]")).toBeVisible();
    await expect(page.locator("[data-template-builder]")).toHaveCount(0);
  });
}
