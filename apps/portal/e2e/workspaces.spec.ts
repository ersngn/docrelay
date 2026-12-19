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

const W = "0f8fad5b-d9cb-469f-a165-70867728950e";
const C = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a60";

// Controls for the denials below: the six Contacts operations reach the gateway, which answers 503 here only because this
// suite configures no API origin. A 404 below is therefore the allow-list's refusal, decided before any upstream call.
test("the six Contacts operations and the three W02 settings operations reach the gateway (503 without an API origin in this suite)", async ({ request }) => {
  for (const [method, path, headers] of [
    ["PATCH", `/api/v1/workspaces/${W}`, { "content-type": "application/json", "if-match": '"v1.AAAAAAAAAAAAAAAAAAAAAAAA"' }],
    ["GET", `/api/v1/workspaces/${W}/settings`, {}],
    ["PATCH", `/api/v1/workspaces/${W}/settings`, { "content-type": "application/json", "if-match": '"v1.AAAAAAAAAAAAAAAAAAAAAAAA"' }],
    ["GET", `/api/v1/workspaces/${W}/contacts?search=ay%C5%9Fe&archived=true&limit=25`, {}],
    ["GET", `/api/v1/workspaces/${W}/contacts/${C}`, {}],
    ["POST", `/api/v1/workspaces/${W}/contacts`, { "content-type": "application/json", "idempotency-key": "c01t02-control-0123456789" }],
    ["PATCH", `/api/v1/workspaces/${W}/contacts/${C}`, { "content-type": "application/json" }],
    ["POST", `/api/v1/workspaces/${W}/contacts/${C}/archive`, { "idempotency-key": "c01t02-control-0123456789" }],
    ["POST", `/api/v1/workspaces/${W}/contacts/${C}/restore`, { "idempotency-key": "c01t02-control-0123456789" }],
  ] as const) {
    const response = await request.fetch(path, { method, headers, data: method === "GET" ? undefined : "{}" });
    expect(response.status(), `${method} ${path}`).toBe(503);
    expect(response.headers()["cache-control"]).toContain("no-store");
  }
});

test("the workspaces gateway is an allow-list: other methods, paths and query keys are 404 without an upstream call", async ({ request }) => {
  for (const [method, path] of [
    ["DELETE", "/api/v1/workspaces"],
    ["OPTIONS", "/api/v1/workspaces"],
    ["GET", "/api/v1/workspaces?other=1"],
    ["GET", "/api/v1/workspaces?limit=1e2"],
    ["GET", "/api/v1/workspaces/not-a-uuid"],
    ["GET", "/api/v1/workspaces/0f8fad5b-d9cb-469f-a165-70867728950e/members"],
    ["GET", "/api/v1/workspaces/..%2Fauth%2Fsession"],
    // W02-T02 (ADR-023): only GET and PATCH of /settings and PATCH of the workspace; no query, no other method or sub-path.
    ["PUT", `/api/v1/workspaces/${W}`],
    ["PATCH", `/api/v1/workspaces/${W}?x=1`],
    ["PUT", `/api/v1/workspaces/${W}/settings`],
    ["POST", `/api/v1/workspaces/${W}/settings`],
    ["DELETE", `/api/v1/workspaces/${W}/settings`],
    ["GET", `/api/v1/workspaces/${W}/settings?x=1`],
    ["GET", `/api/v1/workspaces/${W}/settings/data`],
    ["GET", `/api/v1/workspaces/${W}/Settings`],
    ["PUT", `/api/v1/workspaces/${W}/retention`],
    ["GET", `/api/v1/workspaces/${W}/settings%2Fdata`],
    ["HEAD", `/api/v1/workspaces/${W}/settings`],
    ["OPTIONS", `/api/v1/workspaces/${W}/settings`],
    ["PATCH", `/api/v1/workspaces/${W}/settings?x=1`],
    // C01-T02 Contacts (security review R1/R2): only the six operations; encoded separators, dot segments, case, other
    // methods, a query on a mutation, groupId and HEAD all fail closed through the real Next.js route.
    ["GET", `/api/v1/workspaces/${W}/contacts/${C}%2Farchive`],
    ["POST", `/api/v1/workspaces/${W}/contacts/${C}%2Farchive`],
    ["GET", `/api/v1/workspaces/${W}/contacts/..%2F..%2Fmembers`],
    ["GET", `/api/v1/workspaces/${W}/Contacts`],
    ["DELETE", `/api/v1/workspaces/${W}/contacts/${C}`],
    ["PUT", `/api/v1/workspaces/${W}/contacts/${C}`],
    ["POST", `/api/v1/workspaces/${W}/contacts/${C}/archive?x=1`],
    ["GET", `/api/v1/workspaces/${W}/contacts?groupId=${C}`],
    ["HEAD", `/api/v1/workspaces/${W}/contacts`],
    ["HEAD", `/api/v1/workspaces/${W}/contacts/${C}`],
    ["OPTIONS", `/api/v1/workspaces/${W}/contacts`],
    ["GET", `/api/v1/workspaces/${W}/contact-groups`],
  ] as const) {
    const response = await request.fetch(path, { method });
    expect(response.status(), `${method} ${path}`).toBe(404);
    expect(response.headers()["cache-control"]).toContain("no-store");
    expect(response.headers()["set-cookie"]).toBeUndefined();
  }
  // An encoded dot segment is resolved by URL parsing before the route runs: ".../contacts/%2E%2E" becomes the allowed
  // GetWorkspace read of the same workspace (503 here, without an API), never another path.
  const dots = await request.fetch(`/api/v1/workspaces/${W}/contacts/%2E%2E`);
  const workspace = await request.fetch(`/api/v1/workspaces/${W}`);
  expect([dots.status(), workspace.status()]).toEqual([503, 503]);
});
