// C01-T03 real journeys (the same stack as contacts.spec.ts): the gaps found in the C01-T03 evidence record, §4.
//  CT7 conflicts — a real 409 STATE_CONFLICT (dialog and drawer), IDEMPOTENCY_CONFLICT and OPERATION_IN_PROGRESS reach the
//      UI and its localized recovery. The UI cannot cause the first two itself (it offers only state-valid actions with
//      current ETags and binds a key to its payload), so the UI's own request is redirected onto a state-invalid target
//      (Playwright route), or the user's key is first used by a direct request; every 409 comes from the real API.
//      OPERATION_IN_PROGRESS is synchronized on a held membership row lock (fixtures tool hold-membership) and observed
//      lock waits, never on sleeps.
//  CT8 a duplicate through the edit drawer; email vs Turkish name search; switching workspace while a search is active.
//  CT9 focus after save, restore and discard; 320×256 (focus never under the sticky header); the toast never hides the
//      focused control; TR/EN × light/dark/System with axe.
import { spawn } from "node:child_process";

import { expect, test, type Page } from "@playwright/test";

import { contacts } from "../lib/i18n/messages/contacts.ts";
import { shell } from "../lib/i18n/messages/shell.ts";
import { workspaces } from "../lib/i18n/messages/workspaces.ts";
import {
  FIXTURES,
  NEEDS_STACK,
  UUID,
  asClient,
  fillContact,
  gateway,
  key,
  openForm,
  ownerWithWorkspace,
  select,
  shot,
  submitForm,
} from "./contacts-support.ts";

test.skip(NEEDS_STACK, "needs the identity-e2e job's API, Worker, Mailpit and fixtures tool");
test.use({ timezoneId: "Europe/Istanbul" });

/**
 * Runs `hold-membership` and follows its stdout line by line (explicit synchronization). `reached` rejects as soon as the
 * tool reports "no-waiter" or exits, so a broken fixture fails the test at once instead of hanging; `release` ends the hold
 * when the test has observed what it waits for (the tool's cap is only a safety net).
 */
function holdMembership(email: string, workspaceId: string, capSeconds: number) {
  const child = spawn("dotnet", [FIXTURES, "hold-membership", email, workspaceId, String(capSeconds)], { stdio: ["pipe", "pipe", "inherit"] });
  const lines: string[] = [];
  const waiters: { line: string; resolve: () => void; reject: (error: Error) => void }[] = [];
  let ended: string | null = null;
  const failAll = (reason: string) => {
    ended = reason;
    for (const waiter of waiters.splice(0)) waiter.reject(new Error(`hold-membership: ${reason} before "${waiter.line}"`));
  };
  child.stdout.setEncoding("utf8");
  child.stdout.on("data", (chunk: string) => {
    for (const line of chunk.split("\n").map((l) => l.trim()).filter(Boolean)) {
      lines.push(line);
      if (line === "no-waiter") failAll("no-waiter");
      for (const waiter of waiters.filter((w) => w.line === line)) {
        waiters.splice(waiters.indexOf(waiter), 1);
        waiter.resolve();
      }
    }
  });
  const exited = new Promise<number>((resolve) =>
    child.on("exit", (code) => {
      if (ended === null) failAll(`exited with ${code}`);
      resolve(code ?? -1);
    }),
  );
  const reached = (line: string) =>
    lines.includes(line)
      ? Promise.resolve()
      : ended !== null
        ? Promise.reject(new Error(`hold-membership: ${ended} before "${line}"`))
        : new Promise<void>((resolve, reject) => waiters.push({ line, resolve, reject }));
  const release = () => child.stdin.end("release\n");
  return { reached, exited, release };
}

const createKeysOf = (page: Page, workspaceId: string) => {
  const keys: string[] = [];
  page.on("request", (request) => {
    // Only the UI's own requests: the test's direct requests carry X-E2E-Direct.
    if (request.method() === "POST" && request.url().endsWith(`/workspaces/${workspaceId}/contacts`) && request.headers()["x-e2e-direct"] !== "1") {
      keys.push(request.headers()["idempotency-key"] ?? "");
    }
  });
  return keys;
};

async function dropNextCreate(page: Page, base: string) {
  let dropped = false;
  await page.route(`**${base}`, async (route) => {
    if (route.request().method() === "POST" && !dropped) {
      dropped = true;
      await route.abort("failed");
    } else await route.continue();
  });
}

test("CT7: real STATE_CONFLICT, IDEMPOTENCY_CONFLICT and OPERATION_IN_PROGRESS reach the UI and recover", async ({ page, context }, testInfo) => {
  test.setTimeout(120_000);
  await asClient(context, testInfo);
  const c = contacts.en;
  const { address, workspaceId } = await ownerWithWorkspace(page, "en", "Conflict Lab");
  const base = `/api/v1/workspaces/${workspaceId}/contacts`;
  const make = async (displayName: string, email: string) => {
    const created = await gateway(page, "POST", base, { body: { type: "person", displayName, email, locale: "en" }, key: key() });
    expect(created.status).toBe(201);
    return created.body!.id as string;
  };
  const x = await make("Xavier Archived", "xavier@example.test");
  const y = await make("Yusuf Active", "yusuf@example.test");
  const xNow = await gateway(page, "GET", `${base}/${x}`);
  expect((await gateway(page, "POST", `${base}/${x}/archive`, { ifMatch: xNow.etag!, key: key() })).status).toBe(200);
  const xArchived = await gateway(page, "GET", `${base}/${x}`);

  // (a) Dialog: the UI's restore of X is redirected to "archive X" with X's real ETag: the API answers 409 STATE_CONFLICT.
  await page.goto(`/en/w/${workspaceId}/contacts`);
  await page.locator("[data-view=archived]").click();
  await page.route(`**${base}/${x}/restore`, (route) => route.continue({ url: route.request().url().replace(/\/restore$/, "/archive") }));
  await page.locator(`[data-contact-row="${x}"] [data-row-state=restore]`).click();
  const stateAnswer = page.waitForResponse((response) => response.url().endsWith(`/${x}/archive`));
  await page.locator("[data-state-confirm]").click();
  const answered = await stateAnswer;
  expect(answered.status()).toBe(409);
  expect(((await answered.json()) as { code: string }).code).toBe("STATE_CONFLICT");
  await expect(page.getByRole("dialog").getByText(c.failures.stateConflictState)).toBeVisible();
  await expect(page.locator("[data-load-latest]")).toBeFocused();
  await shot(page, testInfo, "en-ct7-state-conflict-dialog");
  await page.locator("[data-load-latest]").click();
  await expect(page.getByRole("dialog")).toHaveCount(0);
  // The row is still in the Archived view: focus returns to its first control (accessibility review m4).
  await expect.poll(() => page.evaluate((id) => !!document.activeElement?.closest(`[data-contact-row="${id}"]`), x)).toBe(true);
  await page.unroute(`**${base}/${x}/restore`);
  expect((await gateway(page, "GET", `${base}/${x}`)).etag).toBe(xArchived.etag); // nothing changed

  // (b) Drawer: the UI's update of Y is redirected to archived X with X's real ETag: 409 STATE_CONFLICT (no edits to archived).
  await page.locator("[data-view=active]").click();
  await page.route(`**${base}/${y}`, async (route) => {
    if (route.request().method() !== "PATCH") return route.continue();
    return route.continue({ url: route.request().url().replace(y, x), headers: { ...(await route.request().allHeaders()), "if-match": xArchived.etag! } });
  });
  await page.locator(`[data-contact-row="${y}"] [data-row-edit]`).click();
  await page.getByRole("dialog").getByRole("textbox", { name: c.form.displayNameLabel, exact: true }).fill("Yusuf Changed");
  const patchAnswer = page.waitForResponse((response) => response.request().method() === "PATCH");
  await submitForm(page);
  const patched = await patchAnswer;
  expect(patched.status()).toBe(409);
  expect(((await patched.json()) as { code: string }).code).toBe("STATE_CONFLICT");
  await expect(page.getByRole("dialog").getByText(c.failures.stateConflictEdit)).toBeVisible();
  await expect(page.getByRole("dialog").getByRole("textbox", { name: c.form.displayNameLabel, exact: true })).toHaveValue("Yusuf Changed"); // input kept
  await shot(page, testInfo, "en-ct7-state-conflict-drawer");
  await page.keyboard.press("Escape");
  await expect(page.locator("[data-discard]")).toBeVisible();
  await page.locator("[data-discard]").click();
  await page.unroute(`**${base}/${y}`);
  expect((await gateway(page, "GET", `${base}/${y}`)).body!.displayName).toBe("Yusuf Active");
  expect((await gateway(page, "GET", `${base}/${x}`)).etag).toBe(xArchived.etag);

  // (c) IDEMPOTENCY_CONFLICT: the user's attempt is lost; the same key is then used with another payload; the retry is refused.
  const keys = createKeysOf(page, workspaceId);
  await dropNextCreate(page, base);
  await openForm(page, "en");
  await fillContact(page, "en", { name: "Ida Conflict", email: "ida@example.test" });
  await submitForm(page);
  await expect(page.getByText(c.failures.ambiguous)).toBeVisible();
  await page.unroute(`**${base}`);
  const other = await gateway(page, "POST", base, { body: { type: "person", displayName: "Other Payload", email: "other@example.test", locale: "en" }, key: keys[0] });
  expect(other.status).toBe(201);
  const conflictAnswer = page.waitForResponse((response) => response.request().method() === "POST" && response.url().endsWith(base));
  await submitForm(page);
  const conflicted = await conflictAnswer;
  expect(conflicted.status()).toBe(409);
  expect(((await conflicted.json()) as { code: string }).code).toBe("IDEMPOTENCY_CONFLICT");
  await expect(page.getByRole("dialog").getByText(c.failures.idempotencyConflict)).toBeVisible();
  expect(keys[1]).toBe(keys[0]); // the user's retry carried the same key
  await shot(page, testInfo, "en-ct7-idempotency-conflict");
  // A new logical operation (a new key) then succeeds.
  await submitForm(page);
  await expect(page.getByRole("status").filter({ hasText: c.toasts.created })).toBeVisible();
  expect(keys[2]).not.toBe(keys[0]);

  // (d) OPERATION_IN_PROGRESS, synchronized on a held lock: the first request with the user's key waits in the membership
  //     guard; the user's retry with the same key meets the idempotency lock timeout; after release a retry replays.
  const progressKeys = createKeysOf(page, workspaceId);
  await dropNextCreate(page, base);
  await openForm(page, "en");
  await fillContact(page, "en", { name: "Ines Progress", email: "ines@example.test" });
  await submitForm(page);
  await expect(page.getByText(c.failures.ambiguous)).toBeVisible();
  await page.unroute(`**${base}`);
  const hold = holdMembership(address, workspaceId, 12);
  await hold.reached("locked");
  const first = gateway(page, "POST", base, { body: { type: "person", displayName: "Ines Progress", email: "ines@example.test", locale: "en" }, key: progressKeys[0] });
  first.catch(() => undefined); // awaited below; never an unhandled rejection meanwhile
  await hold.reached("waiter");
  const progressAnswer = page.waitForResponse((response) => response.request().method() === "POST" && response.url().endsWith(base));
  await submitForm(page);
  const inProgress = await progressAnswer;
  expect(inProgress.status()).toBe(409);
  expect(((await inProgress.json()) as { code: string }).code).toBe("OPERATION_IN_PROGRESS");
  await expect(page.getByRole("dialog").getByText(c.failures.inProgress)).toBeVisible();
  await expect(page.locator("[data-contact-submit]")).toHaveText(c.failures.retry);
  await shot(page, testInfo, "en-ct7-in-progress");
  // Released only now, after the 409 was observed: no timing window decides the outcome (code review M1).
  hold.release();
  await hold.reached("released");
  expect(await hold.exited).toBe(0);
  expect((await first).status).toBe(201);
  await submitForm(page);
  await expect(page.getByRole("status").filter({ hasText: c.toasts.created })).toBeVisible();
  expect(progressKeys).toHaveLength(3);
  expect(new Set(progressKeys).size).toBe(1); // lost attempt, in-progress retry and replay: one key
  const ines = await gateway(page, "GET", `${base}?search=ines&limit=10`);
  expect((ines.body!.items as unknown[]).length).toBe(1); // exactly one effect
});

test("CT8: a duplicate through the edit drawer; email vs Turkish name search; switching workspace while a search is active", async ({ page, context }, testInfo) => {
  test.setTimeout(90_000);
  await asClient(context, testInfo);
  const c = contacts.tr;
  const { workspaceId } = await ownerWithWorkspace(page, "tr", "Alfa Danışmanlık");
  const base = `/api/v1/workspaces/${workspaceId}/contacts`;
  for (const [displayName, email] of [["Ali Veli", "ali.veli@example.test"], ["Berk Kaya", "berk@example.test"], ["Işıl Çelik", "isil@example.test"], ["İpek Şahin", "ipek@example.test"]]) {
    expect((await gateway(page, "POST", base, { body: { type: "person", displayName, email, locale: "tr" }, key: key() })).status).toBe(201);
  }
  await page.goto(`/tr/w/${workspaceId}/contacts`);

  // A duplicate active email introduced by an edit: refused by the API, shown at the field, input kept.
  const berk = page.locator("[data-contact-table] tbody tr", { has: page.getByRole("link", { name: "Berk Kaya" }) });
  await berk.locator("[data-row-edit]").click();
  const email = page.getByRole("dialog").getByRole("textbox", { name: c.form.emailLabel, exact: true });
  await email.fill("ALI.VELI@example.test");
  await submitForm(page);
  await expect(page.getByRole("dialog").getByText(c.failures.duplicate)).toBeVisible();
  await expect(email).toHaveValue("ALI.VELI@example.test");
  await expect(email).toBeFocused();
  await shot(page, testInfo, "tr-ct8-duplicate-edit");
  await page.keyboard.press("Escape");
  await page.locator("[data-discard]").click();

  // Email search is an ASCII case-insensitive substring; names fold Turkish letters both ways.
  const search = page.locator("[data-contact-search]");
  const rows = page.locator("[data-contact-table] tbody tr");
  for (const [term, expected] of [["ALI.VELI@EXAMPLE", ["Ali Veli"]], ["isil celik", ["Işıl Çelik"]], ["ıŞıL", ["Işıl Çelik"]], ["ipek", ["İpek Şahin"]], ["İPEK", ["İpek Şahin"]]] as const) {
    await search.fill(term);
    await expect(rows).toHaveCount(expected.length);
    for (const name of expected) await expect(page.locator("[data-contact-table]").getByRole("link", { name })).toBeVisible();
  }

  // A second workspace; then switch from A (with a search active) to B: nothing of A is shown in B, and B starts clean.
  await page.goto("/tr/onboarding");
  const onboarding = workspaces.tr.onboarding;
  await page.getByRole("textbox", { name: onboarding.nameLabel }).fill("Beta Atölye");
  await select(page, onboarding.countryLabel, new Intl.DisplayNames(["tr"], { type: "region" }).of("TR")!);
  await select(page, onboarding.timeZoneLabel, "Europe/Istanbul");
  await page.getByRole("button", { name: onboarding.submit }).click();
  await page.waitForURL(new RegExp(`/tr/w/${UUID}$`));
  const workspaceB = new URL(page.url()).pathname.split("/").at(-1)!;
  expect((await gateway(page, "POST", `/api/v1/workspaces/${workspaceB}/contacts`, { body: { type: "organization", displayName: "Beta Tedarik", email: "beta@example.test", locale: "en" }, key: key() })).status).toBe(201);

  await page.goto(`/tr/w/${workspaceId}/contacts`);
  await page.locator("[data-contact-search]").fill("ali");
  await expect(rows).toHaveCount(1);
  // Every request to B's contacts during and after the switch is recorded: none may carry A's search (security m-3).
  const toB: string[] = [];
  page.on("request", (request) => {
    if (request.url().includes(`/workspaces/${workspaceB}/contacts`)) toB.push(request.url());
  });
  await page.locator("[data-workspace-switcher]").getByRole("button").click();
  await page.locator(`[data-switch-to="${workspaceB}"]`).click();
  await page.waitForURL(`**/tr/w/${workspaceB}`);
  const firstList = page.waitForResponse((response) => response.url().includes(`/workspaces/${workspaceB}/contacts?`));
  await page.getByRole("link", { name: shell.tr.nav.contacts }).click();
  await page.waitForURL(`**/tr/w/${workspaceB}/contacts`);
  const answered = await firstList;
  expect(new URL(answered.url()).searchParams.has("search")).toBe(false);
  expect(((await answered.json()) as { items: { displayName: string }[] }).items.map((item) => item.displayName)).toEqual(["Beta Tedarik"]);
  await expect(page.locator("[data-contact-search]")).toHaveValue("");
  await expect(rows).toHaveCount(1);
  await expect(page.locator("[data-contact-table]").getByRole("link", { name: "Beta Tedarik" })).toBeVisible();
  await expect(page.locator("[data-contact-directory]")).not.toContainText("Ali Veli");
  expect(page.url()).not.toContain("ali");
  expect(toB.some((url) => new URL(url).searchParams.has("search"))).toBe(false);
  // Back in A: A's directory, fresh (the search of A is not restored from any cache or storage).
  await page.goto(`/tr/w/${workspaceId}/contacts`);
  await expect(page.locator("[data-contact-search]")).toHaveValue("");
  await expect(page.locator("[data-contact-directory]")).not.toContainText("Beta Tedarik");
});

/**
 * Whether the focused control can be seen: its visible centre is hit-tested with elementFromPoint, which returns the
 * topmost painted element (stacking order respected; pointer-events:none layers such as an empty toast region skipped).
 * Hidden means another element (the sticky header, a toast) is on top of it there (WCAG 2.4.11), or it is off screen.
 */
async function focusUnobscured(page: Page): Promise<{ ok: boolean; detail: string }> {
  return page.evaluate(() => {
    const active = document.activeElement as HTMLElement | null;
    if (!active || active === document.body) return { ok: false, detail: "no focus" };
    const box = active.getBoundingClientRect();
    const top = Math.max(box.top, 0);
    const bottom = Math.min(box.bottom, window.innerHeight);
    if (bottom <= top) return { ok: false, detail: `${active.tagName} off screen ${Math.round(box.top)}-${Math.round(box.bottom)}` };
    const x = Math.min(Math.max((box.left + box.right) / 2, 0), window.innerWidth - 1);
    const y = (top + bottom) / 2;
    const hit = document.elementFromPoint(x, y);
    // A visually hidden input (the theme control's radios) is drawn by its own label.
    const drawnBy = active.closest("label") ?? active;
    // An ancestor hit counts only if it is not a scroll container that could be clipping the control (accessibility m1).
    const scrolls = (element: Element) => {
      const style = getComputedStyle(element);
      return /(auto|scroll)/.test(style.overflowY + style.overflowX) && (element.scrollHeight > element.clientHeight || element.scrollWidth > element.clientWidth);
    };
    const visible = hit !== null && (hit === active || drawnBy.contains(hit) || (hit.contains(active) && !scrolls(hit)));
    return { ok: visible, detail: visible ? "visible" : `${active.tagName} at ${Math.round(y)} under ${hit?.closest("header") ? "header" : hit?.tagName ?? "nothing"}` };
  });
}

/**
 * Walks the page with Tab (or Shift+Tab) and returns every stop whose focused control is hidden, and how many distinct
 * controls were visited, so a walk that never moved cannot pass (code review m3, accessibility m2). "no focus" stops
 * (the walk wrapping past the document) are counted separately.
 */
async function walk(page: Page, key: "Tab" | "Shift+Tab", steps: number) {
  await page.evaluate(() => document.querySelectorAll("[data-ct9-seen]").forEach((element) => element.removeAttribute("data-ct9-seen")));
  const hidden: string[] = [];
  let wraps = 0;
  for (let i = 0; i < steps; i++) {
    await page.keyboard.press(key);
    const state = await focusUnobscured(page);
    if (state.detail === "no focus") wraps += 1;
    else if (!state.ok) hidden.push(`${key} ${i}: ${state.detail}`);
    await page.evaluate(() => (document.activeElement as HTMLElement | null)?.setAttribute("data-ct9-seen", ""));
  }
  const distinct = await page.evaluate(() => document.querySelectorAll("[data-ct9-seen]").length);
  return { hidden, distinct, wraps };
}

test("CT9: focus after save, restore and discard; 320×256 and the sticky header; toasts; TR/EN × light/dark/System", async ({ page, context }, testInfo) => {
  test.setTimeout(120_000);
  await asClient(context, testInfo);
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Focus Studio");
  const base = `/api/v1/workspaces/${workspaceId}/contacts`;
  for (let i = 0; i < 8; i++) {
    const long = i === 0 ? "Uluslararası Lojistik ve Danışmanlık Hizmetleri Anonim Şirketi — Kuzey Bölge Satın Alma Müdürlüğü" : `Focus Person ${i}`;
    expect((await gateway(page, "POST", base, { body: { type: i % 2 ? "person" : "organization", displayName: long, email: `focus-${i}@example.test`, locale: i % 2 ? "en" : "tr" }, key: key() })).status).toBe(201);
  }
  const c = contacts.en;
  await page.goto(`/en/w/${workspaceId}/contacts`);
  const row = (name: string) => page.locator("[data-contact-table] tbody tr", { has: page.getByRole("link", { name, exact: true }) });

  // Focus after save: back on the row's Edit control. After discard: back on the opener.
  await row("Focus Person 3").locator("[data-row-edit]").click();
  await select(page, c.form.localeLabel, c.locales.tr);
  await submitForm(page);
  await expect(page.getByRole("status").filter({ hasText: c.toasts.updated })).toBeVisible();
  await expect(row("Focus Person 3").locator("[data-row-edit]")).toBeFocused();
  expect(await focusUnobscured(page), "the toast does not hide the focused control after a save").toEqual({ ok: true, detail: "visible" });
  // A phone viewport with the edited row near the bottom edge, where the full-width toast appears (accessibility M1).
  await page.setViewportSize({ width: 390, height: 640 });
  await page.reload();
  const card = page.locator("[data-contact-cards] li", { has: page.getByRole("link", { name: "Focus Person 6", exact: true }) });
  const edit = card.locator("[data-row-edit]");
  await edit.evaluate((element) => window.scrollBy(0, element.getBoundingClientRect().bottom - window.innerHeight + 12));
  expect(await edit.evaluate((element) => window.innerHeight - element.getBoundingClientRect().bottom)).toBeLessThan(40);
  await edit.click();
  await select(page, c.form.localeLabel, c.locales.en); // "Focus Person 6" is Turkish: a real change
  await submitForm(page);
  await expect(page.getByRole("status").filter({ hasText: c.toasts.updated })).toBeVisible();
  await expect(edit).toBeFocused();
  expect(await focusUnobscured(page), "the toast does not hide the focused control on a phone").toEqual({ ok: true, detail: "visible" });
  await shot(page, testInfo, "en-ct9-phone-toast");
  await page.setViewportSize({ width: 1280, height: 800 });
  await page.reload();

  await page.locator("[data-add-contact]").click();
  await page.getByRole("dialog").getByRole("textbox", { name: c.form.displayNameLabel, exact: true }).fill("Not kept");
  await page.keyboard.press("Escape");
  await expect(page.locator("[data-discard]")).toBeVisible();
  await page.locator("[data-discard]").click();
  await expect(page.locator("[data-add-contact]")).toBeFocused();

  // Focus after restore: the row leaves the archived view, so focus moves to the list panel.
  await row("Focus Person 5").locator("[data-row-state=archive]").click();
  await page.locator("[data-state-confirm]").click();
  await expect(page.getByRole("status").filter({ hasText: c.toasts.archived })).toBeVisible();
  await page.locator("[data-view=archived]").click();
  await row("Focus Person 5").locator("[data-row-state=restore]").click();
  await page.locator("[data-state-confirm]").click();
  await expect(page.getByRole("status").filter({ hasText: c.toasts.restored })).toBeVisible();
  await expect.poll(() => page.evaluate(() => document.activeElement?.getAttribute("role"))).toBe("tabpanel");
  await page.locator("[data-view=active]").click();

  // 320×256 (reflow at 400 %): no horizontal scrolling; walking forwards and backwards, in EN and TR, on the list, the
  // detail page and inside the drawer, no focused control is ever hidden (WCAG 1.4.10, 2.4.11).
  await page.setViewportSize({ width: 320, height: 256 });
  for (const locale of ["en", "tr"] as const) {
    await page.goto(`/${locale}/w/${workspaceId}/contacts`);
    await expect(page.locator("[data-contact-cards]")).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
    for (const key of ["Tab", "Shift+Tab"] as const) {
      const result = await walk(page, key, 45);
      expect(result.hidden, `${locale} list ${key} at 320×256`).toEqual([]);
      expect(result.distinct, `${locale} list ${key}: controls visited`).toBeGreaterThanOrEqual(25);
      expect(result.wraps).toBeLessThanOrEqual(2);
    }
  }
  await shot(page, testInfo, "tr-ct9-320x256");
  await page.goto(`/en/w/${workspaceId}/contacts`);
  await page.locator("[data-contact-cards] [data-contact-link]").first().click();
  await expect(page.locator("[data-contact-fields]")).toBeVisible();
  const detail = await walk(page, "Tab", 20);
  expect(detail.hidden, "detail at 320×256").toEqual([]);
  expect(detail.distinct).toBeGreaterThanOrEqual(8);
  await shot(page, testInfo, "en-ct9-320x256-detail");
  await page.goto(`/en/w/${workspaceId}/contacts`);
  await page.locator("[data-add-contact]").focus();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("dialog")).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  const drawer = await walk(page, "Tab", 16);
  expect(drawer.hidden, "drawer at 320×256").toEqual([]);
  expect(drawer.distinct).toBeGreaterThanOrEqual(6);
  expect(await page.evaluate(() => !!document.activeElement?.closest("[role=dialog]"))).toBe(true);
  await shot(page, testInfo, "en-ct9-320x256-drawer");
  await page.keyboard.press("Escape");

  // Tablet width and up, where the header is sticky: a short window, walking backwards up the list (code review m4).
  await page.setViewportSize({ width: 1280, height: 400 });
  await page.goto(`/en/w/${workspaceId}/contacts`);
  await page.locator("[data-contact-table] [data-contact-row]").last().locator("button").last().focus();
  const upward = await walk(page, "Shift+Tab", 30);
  expect(upward.hidden, "Shift+Tab at 1280×400 under the sticky header").toEqual([]);
  expect(upward.distinct).toBeGreaterThanOrEqual(20);

  // TR/EN × light/dark/System: the directory and the drawer, each checked with axe.
  await page.setViewportSize({ width: 1280, height: 800 });
  for (const locale of ["tr", "en"] as const) {
    for (const theme of ["light", "dark", "system"] as const) {
      await page.goto(`/${locale}/w/${workspaceId}/contacts`);
      await page.locator(`[data-theme-option=${theme}]`).first().check({ force: true });
      if (theme === "system") await page.emulateMedia({ colorScheme: "dark" });
      await expect(page.locator("html")).toHaveAttribute("data-theme", theme === "light" ? "light" : "dark");
      await expect(page.locator("[data-contact-table] tbody tr")).toHaveCount(8);
      await shot(page, testInfo, `${locale}-ct9-${theme}-list`);
      await page.locator("[data-add-contact]").click();
      await expect(page.getByRole("dialog", { name: contacts[locale].form.createTitle })).toBeVisible();
      await shot(page, testInfo, `${locale}-ct9-${theme}-drawer`);
      await page.keyboard.press("Escape");
      await page.emulateMedia({ colorScheme: "light" });
    }
  }
});
