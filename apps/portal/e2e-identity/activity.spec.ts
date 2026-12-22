// U01-T02 BUS-14 activity page (design U01 §5.7; test matrix UI-1..UI-3) against the real API, PostgreSQL and the Worker that
// records the audit intents (the identity-e2e stack). The workspace's own creation entry is real; paging, failure and the
// actor variants a single new workspace cannot produce are answered by the test for the page's own list requests (synthetic
// rows in the contract's shape). Every screenshot runs axe through shot(). Read only. Synthetic data only.
import { expect, test, type Browser, type Page, type Route, type TestInfo } from "@playwright/test";

import { dayOf, nextDay, startOfDay } from "../lib/activity/activityLog.ts";
import { activity } from "../lib/i18n/messages/activity.ts";
import { shell } from "../lib/i18n/messages/shell.ts";
import { NEEDS_STACK, activatedAccount, asClient, fixture, noOverflow, ownerWithWorkspace, select, shot, signIn, type Locale } from "./contacts-support.ts";

test.skip(NEEDS_STACK, "needs the identity-e2e job's API, Worker, Mailpit and fixtures tool");
test.use({ timezoneId: "Europe/Istanbul" });

const ZONE = "Europe/Istanbul"; // ownerWithWorkspace's workspace time zone
const activityPath = (locale: Locale, workspaceId: string) => `/${locale}/w/${workspaceId}/activity`;
const CREATED = '[data-activity-table] [data-activity-row][data-action="workspace.created"]';

/** The Worker records the creation asynchronously (outbox → audit.recorder): reload until the entry shows. */
async function recorded(page: Page, path: string) {
  await expect(async () => {
    await page.goto(path);
    await expect(page.locator(CREATED)).toBeVisible({ timeout: 1_000 });
  }).toPass({ timeout: 90_000, intervals: [500, 1_000, 2_000] });
}

async function member(browser: Browser, testInfo: TestInfo, workspaceId: string, role: "admin" | "member" | "viewer", locale: Locale) {
  const context = await browser.newContext({ timezoneId: ZONE });
  await asClient(context, testInfo, role);
  const page = await context.newPage();
  const address = await activatedAccount(page, locale);
  expect(fixture("add-member", address, workspaceId, role)).toBe("1");
  await signIn(page, locale, address);
  await page.waitForURL(new RegExp(`/${locale}/(w/|workspaces)`));
  return { context, page };
}

for (const locale of ["tr", "en"] as const) {
  test(`AC1 [${locale}] an owner opens Activity from the navigation and sees the workspace creation as their own, successful, in the workspace zone`, async ({ page, context }, testInfo) => {
    await asClient(context, testInfo);
    await context.grantPermissions(["clipboard-read", "clipboard-write"]);
    const t = activity[locale];
    const { workspaceId } = await ownerWithWorkspace(page, locale, locale === "tr" ? "Kayıt Atölyesi" : "Ledger Studio");

    await page.getByRole("link", { name: shell[locale].nav.activity, exact: true }).click();
    await page.waitForURL(new RegExp(`${activityPath(locale, workspaceId)}$`));
    await expect(page.getByRole("heading", { level: 1, name: t.heading })).toBeVisible();
    await expect(page.locator("a[aria-current=page]")).toHaveAccessibleName(shell[locale].nav.activity);
    await recorded(page, activityPath(locale, workspaceId));

    const row = page.locator(CREATED);
    await expect(row).toHaveCount(1);
    await expect(row.getByRole("rowheader")).toHaveText(t.actions["workspace.created"]);
    // "You", with the shortened actor id and its accessible full-id disclosure (U01-T02-R2).
    const you = row.locator("[data-actor=you]");
    await expect(you).toContainText(t.actor.you);
    await expect(row.locator("[data-id-disclosure]")).toHaveCount(2); // the actor id and the resource id
    await expect(you.locator("summary")).toContainText(t.actor.fullId);
    await you.locator("summary").click();
    await expect(you.locator("code")).toHaveText(/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/);
    await expect(you.locator("summary")).toContainText((await you.locator("code").textContent())!.slice(0, 8));
    await expect(row.locator("[data-outcome=success]")).toHaveText(t.outcomes.success);
    await expect(row).toContainText(t.resource.types.workspace);
    await expect(row.locator("time")).toHaveAttribute("datetime", /^\d{4}-\d{2}-\d{2}T/);
    await expect(row.locator("time")).toContainText("GMT+3"); // in the workspace time zone, with the zone shown
    await expect(page.locator("[data-filter-zone]")).toContainText("Europe/Istanbul");

    // The correlation id is copied exactly and the copy is announced.
    const copyButton = row.locator("[data-copy-correlation]");
    const correlationId = await copyButton.getAttribute("data-copy-correlation");
    expect(correlationId).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/);
    await copyButton.click();
    await expect(page.getByRole("status").filter({ hasText: t.correlation.copied })).toHaveCount(1);
    expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(correlationId);

    // Read only: the only buttons are the filters, refresh and copy; nothing changes an entry.
    const names = await page.locator("[data-activity-log] button").evaluateAll((buttons) => buttons.map((b) => b.getAttribute("data-filter-apply") !== null
      || b.getAttribute("data-filter-clear") !== null || b.getAttribute("data-refresh") !== null || b.getAttribute("data-copy-correlation") !== null
      || b.getAttribute("role") === "combobox"));
    expect(names.every(Boolean)).toBe(true);
    await shot(page, testInfo, `${locale}-activity`);

    await page.setViewportSize({ width: 320, height: 800 });
    await expect(page.locator('[data-activity-cards] [data-activity-card]')).toHaveCount(1);
    expect(await noOverflow(page)).toBe(true);
    await shot(page, testInfo, `${locale}-activity-320`);
  });
}

test("AC2 [en] filters: the action and the workspace-zone days are sent as API parameters; a reversed range is refused before any request", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const t = activity.en;
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Filter Studio");
  await recorded(page, activityPath("en", workspaceId));
  const listRequests: URL[] = [];
  page.on("request", (request) => {
    const url = new URL(request.url());
    if (url.pathname === `/api/v1/workspaces/${workspaceId}/activity`) listRequests.push(url);
  });

  // An action with no entries: the no-results state, through the API.
  await select(page, t.filters.action, t.actions["contact.archived"]);
  await page.locator("[data-filter-apply]").click();
  await expect(page.getByRole("heading", { name: t.empty.noResultsTitle })).toBeVisible();
  expect(listRequests.at(-1)!.searchParams.get("action")).toBe("contact.archived");

  // Today in the workspace zone: from = start of today, to = start of tomorrow, both UTC.
  const today = dayOf(Date.now(), ZONE);
  await select(page, t.filters.action, t.actions["workspace.created"]);
  await page.locator("[data-filter-from]").fill(today);
  await page.locator("[data-filter-to]").fill(today);
  await page.locator("[data-filter-apply]").click();
  await expect(page.locator(CREATED)).toBeVisible();
  const sent = listRequests.at(-1)!.searchParams;
  expect(sent.get("action")).toBe("workspace.created");
  expect(sent.get("from")).toBe(new Date(startOfDay(today, ZONE)).toISOString());
  expect(sent.get("to")).toBe(new Date(startOfDay(nextDay(today), ZONE)).toISOString());
  expect(sent.has("collectionId")).toBe(false);

  // A fixed past day, against literal instants (Istanbul is UTC+3 all year): nothing was recorded then.
  await page.locator("[data-filter-from]").fill("2026-12-01");
  await page.locator("[data-filter-to]").fill("2026-12-01");
  await page.locator("[data-filter-apply]").click();
  await expect(page.getByRole("heading", { name: t.empty.noResultsTitle })).toBeVisible();
  expect(listRequests.at(-1)!.searchParams.get("from")).toBe("2026-11-30T21:00:00.000Z");
  expect(listRequests.at(-1)!.searchParams.get("to")).toBe("2026-12-01T21:00:00.000Z");

  // A reversed range: an inline error, no request.
  const before = listRequests.length;
  await page.locator("[data-filter-from]").fill(nextDay(today));
  await page.locator("[data-filter-apply]").click();
  await expect(page.getByText(t.filters.invalidRange)).toBeVisible();
  expect(listRequests.length).toBe(before);
  await shot(page, testInfo, "en-activity-invalid-range");

  // Clearing returns to the unfiltered list.
  await page.locator("[data-filter-clear]").click();
  await expect(page.locator(CREATED)).toBeVisible();
  expect([...listRequests.at(-1)!.searchParams.keys()]).toEqual(["limit"]);
});

test("AC3 [tr] an admin sees Activity; a member and a viewer have no entry and the not-found page (the API answers them 403)", async ({ page, context, browser }, testInfo) => {
  await asClient(context, testInfo, "owner");
  const { workspaceId } = await ownerWithWorkspace(page, "tr", "Rol Kayıtları");
  await recorded(page, activityPath("tr", workspaceId));

  const admin = await member(browser, testInfo, workspaceId, "admin", "tr");
  await admin.page.goto(`/tr/w/${workspaceId}`);
  await admin.page.getByRole("link", { name: shell.tr.nav.activity, exact: true }).click();
  await expect(admin.page.locator(CREATED)).toBeVisible();
  // Someone else's entry: a neutral "User" label with the opaque id, never "You" or a membership word.
  await expect(admin.page.locator(`${CREATED} [data-actor=user]`)).toContainText(activity.tr.actor.types.user);
  await expect(admin.page.locator(`${CREATED} [data-actor=you]`)).toHaveCount(0);
  await admin.context.close();

  for (const role of ["member", "viewer"] as const) {
    const other = await member(browser, testInfo, workspaceId, role, "tr");
    await other.page.goto(`/tr/w/${workspaceId}`);
    await expect(other.page.getByRole("link", { name: shell.tr.nav.contacts })).toBeVisible(); // positive control: the nav rendered
    await expect(other.page.getByRole("link", { name: shell.tr.nav.activity, exact: true })).toHaveCount(0);
    const response = await other.page.goto(activityPath("tr", workspaceId));
    expect(response?.status()).toBe(404);
    await expect(other.page.locator("[data-activity-log]")).toHaveCount(0);
    const api = await other.page.evaluate(async (id) => (await fetch(`/api/v1/workspaces/${id}/activity`, { credentials: "same-origin" })).status, workspaceId);
    expect(api).toBe(403);
    if (role === "member") await shot(other.page, testInfo, "tr-activity-member-not-found");
    await other.context.close();
  }
});

// ---------- the page's states with synthetic list answers (the page shell, session and gateway are real) ----------

const uuid = (n: number) => `0193a1b2-c3d4-7e5f-8a9b-${n.toString(16).padStart(12, "0")}`;
const SYNTHETIC_USER = uuid(0xa11ce);

function syntheticEntry(n: number, overrides: Record<string, unknown> = {}) {
  return {
    id: uuid(n), actorType: "user", actorId: SYNTHETIC_USER, action: "contact.updated", resourceType: "contact", resourceId: uuid(0xc0000 + n),
    occurredAt: new Date(Date.UTC(2026, 11, 1, 9, 0) - n * 60_000).toISOString(), outcome: "success", correlationId: uuid(0xd0000 + n), ...overrides,
  };
}

test("AC4 [en] states: loading, neutral actors, an unknown action, a denied entry, show more with focus, failure and retry, first use, lost access", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const t = activity.en;
  const { workspaceId } = await ownerWithWorkspace(page, "en", "States Studio");
  const first = [
    syntheticEntry(1, { actorType: "system", actorId: null }),
    syntheticEntry(2, { action: "collection.created", resourceType: "collection" }),
    syntheticEntry(3, { outcome: "denied", reasonCode: "quota_exceeded" }),
    ...Array.from({ length: 22 }, (_, i) => syntheticEntry(4 + i)),
  ];
  const second = [syntheticEntry(26), syntheticEntry(27)];
  let mode: "list" | "fail" | "empty" | "forbidden" | "goneOnMore" = "list";
  let release: (() => void) | null = null;
  const held = new Promise<void>((resolve) => (release = resolve));
  let firstAnswer = true;
  await page.route(`**/api/v1/workspaces/${workspaceId}/activity**`, async (route: Route) => {
    if (firstAnswer) {
      firstAnswer = false;
      await held; // the loading state stays until the test has seen it
    }
    if (mode === "fail") {
      mode = "list";
      return route.fulfill({ status: 503, contentType: "application/problem+json", body: JSON.stringify({ code: "SERVICE_UNAVAILABLE" }) });
    }
    if (mode === "forbidden") return route.fulfill({ status: 403, contentType: "application/problem+json", body: JSON.stringify({ code: "FORBIDDEN" }) });
    if (mode === "empty") return route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify({ items: [], nextCursor: null }) });
    const cursor = new URL(route.request().url()).searchParams.get("cursor");
    if (mode === "goneOnMore" && cursor !== null) return route.fulfill({ status: 404, contentType: "application/problem+json", body: JSON.stringify({ code: "NOT_FOUND" }) });
    return route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(cursor === "p2" ? { items: second, nextCursor: null } : { items: first, nextCursor: "p2" }) });
  });

  await page.goto(activityPath("en", workspaceId));
  await expect(page.getByRole("status").filter({ hasText: t.list.loading })).toBeVisible();
  release!();
  const rows = page.locator("[data-activity-table] [data-activity-row]");
  await expect(rows).toHaveCount(25);
  await expect(rows.nth(0).locator("[data-actor=system]")).toContainText(t.actor.types.system);
  await expect(rows.nth(0).locator("[data-actor=system]")).toContainText(t.actor.none);
  await expect(rows.nth(1).getByRole("rowheader")).toHaveText(t.actionFallback);
  await expect(rows.nth(1)).toContainText(t.resource.fallback);
  await expect(rows.nth(2).locator("[data-outcome=denied]")).toHaveText(t.outcomes.denied);
  await expect(rows.nth(2)).toContainText("Reason: quota_exceeded");
  const other = rows.nth(3).locator("[data-actor=user]");
  await expect(other).toContainText(t.actor.types.user);
  await other.locator("summary").click(); // the accessible disclosure shows the full opaque id
  await expect(other.locator("code")).toHaveText(SYNTHETIC_USER);
  await shot(page, testInfo, "en-activity-states");

  // Show more by keyboard: focus moves to the first new entry's control; the button goes away on the last page.
  await page.locator("[data-load-more]").focus();
  await page.keyboard.press("Enter");
  await expect(rows).toHaveCount(27);
  await expect(page.locator("[data-activity-table] [data-copy-correlation]").nth(25)).toBeFocused();
  await expect(page.locator("[data-load-more]")).toHaveCount(0);

  // A failed refresh shows the error state; retry recovers and focus moves to the results, not to the page body.
  mode = "fail";
  await page.locator("[data-refresh]").click();
  await expect(page.getByRole("heading", { name: t.failures.loadFailed })).toBeVisible();
  await shot(page, testInfo, "en-activity-error");
  await page.locator("[data-retry]").click();
  await expect(rows).toHaveCount(25);
  await expect(page.locator("[data-activity-results]")).toBeFocused();

  // First use: no entries and no filter.
  mode = "empty";
  await page.locator("[data-refresh]").click();
  await expect(page.getByRole("heading", { name: t.empty.firstTitle })).toBeVisible();
  await shot(page, testInfo, "en-activity-first-use");

  // A successful first page, then a 404 while paging (access lost; the gateway's refusal looks the same): every entry
  // shown before is removed and the no-access state is shown (U01-T02-R1).
  mode = "goneOnMore";
  await page.locator("[data-refresh]").click();
  await expect(rows).toHaveCount(25);
  await page.locator("[data-load-more]").focus();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("heading", { name: t.failures.forbidden })).toBeVisible();
  await expect(page.locator("[data-activity-row], [data-activity-card]")).toHaveCount(0);
  await expect(page.locator("[data-load-more], [data-retry-more]")).toHaveCount(0);
  await expect(page.locator("[data-activity-results]")).toBeFocused();

  // Access lost meanwhile (the API answers 403): nothing shown before stays visible.
  mode = "list";
  await page.locator("[data-refresh]").click();
  await expect(rows).toHaveCount(25);
  mode = "forbidden";
  await page.locator("[data-refresh]").click();
  await expect(page.getByRole("heading", { name: t.failures.forbidden })).toBeVisible();
  await expect(rows).toHaveCount(0);
});
