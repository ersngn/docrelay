// W02 workspace settings (BUS-17 workspace part; design W02.md §6, §8, ADR-023) against the real API, PostgreSQL and the
// portal gateway (the identity-e2e stack). W02-T02: the page's working states, its role restriction and its ETag conflict
// handling (SET1–SET4); W02-T03: an invalid time zone through the real page (SET5) and a stale defaults save (SET6). Every
// screenshot runs axe through shot(). Synthetic data only.
import { expect, test, type Browser, type Page, type TestInfo } from "@playwright/test";

import { settings } from "../lib/i18n/messages/settings.ts";
import { shell } from "../lib/i18n/messages/shell.ts";
import { NEEDS_STACK, activatedAccount, asClient, fixture, gateway, key, noOverflow, ownerWithWorkspace, select, shot, signIn, type Locale } from "./contacts-support.ts";

test.skip(NEEDS_STACK, "needs the identity-e2e job's API, Worker, Mailpit and fixtures tool");
test.use({ timezoneId: "Europe/Istanbul" });

const path = (locale: Locale, workspaceId: string) => `/${locale}/w/${workspaceId}/settings`;

async function openSettings(page: Page, locale: Locale, workspaceId: string) {
  await page.goto(path(locale, workspaceId));
  await expect(page.locator("[data-settings-form=workspace]")).toBeVisible();
  await expect(page.locator("[data-settings-name]")).not.toHaveValue("");
}

async function member(browser: Browser, testInfo: TestInfo, workspaceId: string, role: "admin" | "member" | "viewer", locale: Locale) {
  const context = await browser.newContext();
  await asClient(context, testInfo, role);
  const page = await context.newPage();
  const address = await activatedAccount(page, locale);
  expect(fixture("add-member", address, workspaceId, role)).toBe("1");
  await signIn(page, locale, address);
  await page.waitForURL(new RegExp(`/${locale}/(w/|workspaces)`));
  return { context, page };
}

const notice = (page: Page, name: "workspace" | "defaults") => page.locator(`[data-settings-notice=${name}]`);

for (const locale of ["tr", "en"] as const) {
  test(`SET1 [${locale}] an owner changes the workspace and the defaults; billing and retention stay read-only; the page fits a phone`, async ({ page, context }, testInfo) => {
    await asClient(context, testInfo);
    const t = settings[locale];
    const { workspaceId } = await ownerWithWorkspace(page, locale, locale === "tr" ? "Ayar Atölyesi" : "Settings Studio");

    // The Settings entry is in the workspace navigation for an owner.
    await expect(page.getByRole("link", { name: shell[locale].nav.settings })).toBeVisible();
    await page.getByRole("link", { name: shell[locale].nav.settings }).click();
    await page.waitForURL(new RegExp(`${path(locale, workspaceId)}$`));
    await expect(page.locator("[data-settings-name]")).not.toHaveValue("");
    await expect(page.locator("[data-settings-billing-country]")).toHaveText("TR");
    await expect(page.locator("[data-settings-currency]")).toHaveText("TRY");
    await expect(page.locator("[data-settings-retention]")).toContainText(t.defaults.retentionNotConfigured);
    await expect(page.locator("[data-settings-reminder]")).toContainText(t.defaults.reminderNone);
    await expect(page.locator("[data-settings-note=locale]")).toHaveText(t.workspace.localeNote);
    await expect(page.locator("[data-settings-note=timeZone]")).toHaveText(t.workspace.timeZoneNote);
    await expect(page.locator("[data-settings-note=prospective]")).toHaveText(t.defaults.intro);
    // Nothing billing-related is editable.
    await expect(page.locator("[data-settings-billing] input, [data-settings-billing] button, [data-settings-billing] [role=combobox]")).toHaveCount(0);
    await shot(page, testInfo, `${locale}-settings-loaded`);

    // Nothing changed: no request.
    const patches: string[] = [];
    page.on("request", (r) => { if (r.method() === "PATCH") patches.push(new URL(r.url()).pathname); });
    await page.locator("[data-settings-save=workspace]").click();
    await expect(notice(page, "workspace")).toContainText(t.workspace.noChanges);
    expect(patches).toEqual([]);

    // The workspace form: name and time zone; only the changed members are sent.
    await page.locator("[data-settings-name]").fill(locale === "tr" ? "Yeni Atölye" : "New Studio");
    await select(page, t.workspace.timeZoneLabel, "Asia/Tokyo");
    const saved = page.waitForRequest((r) => r.method() === "PATCH" && new URL(r.url()).pathname === `/api/v1/workspaces/${workspaceId}`);
    await page.locator("[data-settings-save=workspace]").click();
    expect(JSON.parse((await saved).postData()!)).toEqual({ name: locale === "tr" ? "Yeni Atölye" : "New Studio", timeZone: "Asia/Tokyo" });
    await expect(notice(page, "workspace")).toContainText(t.workspace.saved);
    await expect(page.locator("[data-workspace-switcher]").first()).toContainText(locale === "tr" ? "Yeni Atölye" : "New Studio"); // the shell refreshed
    const stored = (await gateway(page, "GET", `/api/v1/workspaces/${workspaceId}`)).body!;
    expect([stored.name, stored.timeZone, stored.billingCountry, stored.currency]).toEqual([locale === "tr" ? "Yeni Atölye" : "New Studio", "Asia/Tokyo", "TR", "TRY"]);

    // The defaults form: the access policy only (no reminder, no retention in the body).
    await page.getByRole("radio", { name: t.defaults.accessOptions.email_otp.label }).check();
    const defaults = page.waitForRequest((r) => r.method() === "PATCH" && new URL(r.url()).pathname === `/api/v1/workspaces/${workspaceId}/settings`);
    await page.locator("[data-settings-save=defaults]").click();
    expect(JSON.parse((await defaults).postData()!)).toEqual({ defaultAccessPolicy: "email_otp" });
    await expect(notice(page, "defaults")).toContainText(t.defaults.saved);
    await shot(page, testInfo, `${locale}-settings-saved`);
    const settingsView = (await gateway(page, "GET", `/api/v1/workspaces/${workspaceId}/settings`)).body!;
    expect([settingsView.defaultAccessPolicy, settingsView.defaultReminderPolicyId, settingsView.retentionDays]).toEqual(["email_otp", null, null]);

    await page.setViewportSize({ width: 390, height: 844 });
    await openSettings(page, locale, workspaceId);
    expect(await noOverflow(page)).toBe(true);
    await shot(page, testInfo, `${locale}-settings-390`);
  });
}

test("SET2 [en] a member and a viewer have no Settings entry, get the not-found page, and the API refuses their writes", async ({ page, context, browser }, testInfo) => {
  await asClient(context, testInfo, "owner");
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Restricted Studio");
  const workspaceTag = (await gateway(page, "GET", `/api/v1/workspaces/${workspaceId}`)).etag!;
  for (const role of ["member", "viewer"] as const) {
    const other = await member(browser, testInfo, workspaceId, role, "en");
    await other.page.goto(`/en/w/${workspaceId}`);
    await expect(other.page.getByRole("link", { name: shell.en.nav.contacts })).toBeVisible(); // positive control: the nav rendered
    await expect(other.page.getByRole("link", { name: shell.en.nav.settings })).toHaveCount(0);
    const response = await other.page.goto(path("en", workspaceId));
    expect(response?.status()).toBe(404);
    await expect(other.page.locator("[data-workspace-settings]")).toHaveCount(0);
    if (role === "member") await shot(other.page, testInfo, "en-settings-member-not-found");
    const write = await gateway(other.page, "PATCH", `/api/v1/workspaces/${workspaceId}`, { body: { name: "Taken" }, ifMatch: workspaceTag });
    expect(`${write.status} ${String(write.body?.code)}`).toBe("403 FORBIDDEN");
    const settingsTag = (await gateway(other.page, "GET", `/api/v1/workspaces/${workspaceId}/settings`)).etag!; // workspace.read
    const defaults = await gateway(other.page, "PATCH", `/api/v1/workspaces/${workspaceId}/settings`, { body: { defaultAccessPolicy: "email_otp" }, ifMatch: settingsTag });
    expect(`${defaults.status} ${String(defaults.body?.code)}`).toBe("403 FORBIDDEN");
    await other.context.close();
  }
  expect((await gateway(page, "GET", `/api/v1/workspaces/${workspaceId}`)).body!.name).toBe("Restricted Studio");
  expect((await gateway(page, "GET", `/api/v1/workspaces/${workspaceId}/settings`)).body!.defaultAccessPolicy).toBe("link_only");
});

test("SET3 [tr] a change made elsewhere: the stale save keeps the user's input, nothing is overwritten, Load latest shows the new values", async ({ page, context, browser }, testInfo) => {
  await asClient(context, testInfo, "owner");
  const t = settings.tr;
  const { workspaceId } = await ownerWithWorkspace(page, "tr", "Eşzamanlı Atölye");
  await openSettings(page, "tr", workspaceId);

  // An admin renames the workspace in another session after the owner loaded the page.
  const admin = await member(browser, testInfo, workspaceId, "admin", "tr");
  const tag = (await gateway(admin.page, "GET", `/api/v1/workspaces/${workspaceId}`)).etag!;
  expect((await gateway(admin.page, "PATCH", `/api/v1/workspaces/${workspaceId}`, { body: { name: "Yöneticinin adı" }, ifMatch: tag })).status).toBe(200);
  await admin.context.close();

  await page.locator("[data-settings-name]").fill("Sahibin adı");
  await page.locator("[data-settings-save=workspace]").click();
  await expect(notice(page, "workspace")).toContainText(t.failures.stale);
  await expect(page.locator("[data-settings-name]")).toHaveValue("Sahibin adı"); // the input is kept
  await shot(page, testInfo, "tr-settings-stale");
  expect((await gateway(page, "GET", `/api/v1/workspaces/${workspaceId}`)).body!.name).toBe("Yöneticinin adı"); // not overwritten

  await page.locator("[data-settings-load-latest=workspace]").click();
  await expect(page.locator("[data-settings-name]")).toHaveValue("Yöneticinin adı");
  await expect(notice(page, "workspace")).toHaveCount(0);

  // The defaults form's tag is independent: it still saves.
  await page.getByRole("radio", { name: t.defaults.accessOptions.email_otp.label }).check();
  await page.locator("[data-settings-save=defaults]").click();
  await expect(notice(page, "defaults")).toContainText(t.defaults.saved);
});

test("SET4 [en] an admin uses the page; an unsent change and an unconfirmed one are never shown as saved", async ({ page, context, browser }, testInfo) => {
  await asClient(context, testInfo, "owner");
  const t = settings.en;
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Admin Studio");
  const admin = await member(browser, testInfo, workspaceId, "admin", "en");
  await admin.page.goto(`/en/w/${workspaceId}`);
  await admin.page.getByRole("link", { name: shell.en.nav.settings }).click();
  await expect(admin.page.locator("[data-settings-name]")).toHaveValue("Admin Studio");

  // Not sent (the CSRF read fails before the PATCH): a plain error, no "Load latest", the input kept.
  await admin.page.route("**/api/v1/auth/csrf", (route) => route.abort());
  await admin.page.getByRole("radio", { name: t.defaults.accessOptions.email_otp.label }).check();
  await admin.page.locator("[data-settings-save=defaults]").click();
  await expect(notice(admin.page, "defaults")).toContainText(t.failures.notSent);
  await expect(admin.page.locator("[data-settings-load-latest=defaults]")).toHaveCount(0);
  await expect(admin.page.getByRole("radio", { name: t.defaults.accessOptions.email_otp.label })).toBeChecked();
  await admin.page.unroute("**/api/v1/auth/csrf");

  // Sent without a definite answer (the browser sees a 503 although the API applied it): "not confirmed", never "saved".
  await admin.page.route(`**/api/v1/workspaces/${workspaceId}/settings`, async (route) => {
    if (route.request().method() !== "PATCH") return route.fallback();
    await route.fetch(); // the API applies the change
    await route.fulfill({ status: 503, contentType: "application/problem+json", body: JSON.stringify({ code: "SERVICE_UNAVAILABLE", status: 503 }) });
  });
  await admin.page.locator("[data-settings-save=defaults]").click();
  await expect(notice(admin.page, "defaults")).toContainText(t.failures.ambiguous);
  await expect(admin.page.locator("[data-settings-notice=defaults]")).not.toContainText(t.defaults.saved);
  await shot(admin.page, testInfo, "en-settings-not-confirmed");
  await admin.page.unroute(`**/api/v1/workspaces/${workspaceId}/settings`);
  await admin.page.locator("[data-settings-load-latest=defaults]").click();
  await expect(admin.page.getByRole("radio", { name: t.defaults.accessOptions.email_otp.label })).toBeChecked(); // it had been applied

  // The admin saves the workspace form normally.
  await admin.page.locator("[data-settings-name]").fill("Admin Renamed");
  await admin.page.locator("[data-settings-save=workspace]").click();
  await expect(notice(admin.page, "workspace")).toContainText(t.workspace.saved);
  await admin.context.close();
});

// ---------- W02-T03: the remaining acceptance scenarios (design W02.md §8 UJ rows) ----------

test("SET5 [en] an invalid time zone reaches the real API and its 400 is shown on the field; nothing is stored; a valid zone then saves", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const t = settings.en;
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Zone Studio");
  // A stored instant to watch (BUS-17: a new time zone never shifts existing dates): a contact's creation time.
  const contact = await gateway(page, "POST", `/api/v1/workspaces/${workspaceId}/contacts`, {
    body: { type: "person", displayName: "Zone Probe", email: "zone.probe@example.test", locale: "en" }, key: key(),
  });
  expect(contact.status).toBe(201);
  const createdAt = contact.body!.createdAt as string;
  await openSettings(page, "en", workspaceId);
  // The page offers only the pinned IANA list, so the browser rewrites its own request (as TJ3 does) to send a zone the
  // server must refuse: an alias the operating system knows but the pinned list does not.
  const rewrite = `**/api/v1/workspaces/${workspaceId}`;
  await page.route(rewrite, (route) => route.request().method() === "PATCH" && !route.request().headers()["x-e2e-direct"]
    ? route.continue({ postData: JSON.stringify({ timeZone: "Turkey" }) })
    : route.fallback());
  await select(page, t.workspace.timeZoneLabel, "Asia/Tokyo");
  const refused = page.waitForResponse((r) => r.request().method() === "PATCH" && new URL(r.url()).pathname === `/api/v1/workspaces/${workspaceId}`);
  await page.locator("[data-settings-save=workspace]").click();
  const response = await refused;
  expect(response.status()).toBe(400);
  expect((await response.json()).errors.map((e: { field: string; code: string }) => `${e.field}:${e.code}`)).toEqual(["timeZone:INVALID"]);
  await expect(page.getByText(t.errors.timeZone.invalid)).toBeVisible();
  await expect(notice(page, "workspace")).toContainText(t.failures.validation);
  await shot(page, testInfo, "en-settings-invalid-zone");
  expect((await gateway(page, "GET", `/api/v1/workspaces/${workspaceId}`)).body!.timeZone).toBe("Europe/Istanbul"); // nothing stored

  await page.unroute(rewrite);
  await page.locator("[data-settings-save=workspace]").click();
  await expect(notice(page, "workspace")).toContainText(t.workspace.saved);
  expect((await gateway(page, "GET", `/api/v1/workspaces/${workspaceId}`)).body!.timeZone).toBe("Asia/Tokyo");
  // The stored instant is unchanged by the new time zone (UJ row: "stored instants unchanged").
  expect((await gateway(page, "GET", `/api/v1/workspaces/${workspaceId}/contacts/${contact.body!.id as string}`)).body!.createdAt).toBe(createdAt);
});

test("SET6 [tr] a stale defaults save keeps the choice, never overwrites the newer value, Load latest shows it; the workspace form's tag is unaffected", async ({ page, context, browser }, testInfo) => {
  await asClient(context, testInfo, "owner");
  const t = settings.tr;
  const { workspaceId } = await ownerWithWorkspace(page, "tr", "Varsayılan Atölyesi");
  await openSettings(page, "tr", workspaceId);

  // An admin changes the default access policy in another session after the owner loaded the page, and changes it back:
  // the newer server value (link only, version 3) differs from the choice the owner is about to make, so keeping the
  // choice and silently reloading are distinguishable.
  const admin = await member(browser, testInfo, workspaceId, "admin", "tr");
  for (const value of ["email_otp", "link_only"]) {
    const tag = (await gateway(admin.page, "GET", `/api/v1/workspaces/${workspaceId}/settings`)).etag!;
    expect((await gateway(admin.page, "PATCH", `/api/v1/workspaces/${workspaceId}/settings`, { body: { defaultAccessPolicy: value }, ifMatch: tag })).status).toBe(200);
  }
  await admin.context.close();

  const otp = page.getByRole("radio", { name: t.defaults.accessOptions.email_otp.label });
  await otp.check();
  const stale = page.waitForResponse((r) => r.request().method() === "PATCH" && new URL(r.url()).pathname.endsWith("/settings"));
  await page.locator("[data-settings-save=defaults]").click();
  const staleResponse = await stale;
  expect(`${staleResponse.status()} ${(await staleResponse.json()).code}`).toBe("412 VERSION_MISMATCH");
  await expect(notice(page, "defaults")).toContainText(t.failures.stale);
  await expect(otp).toBeChecked(); // the choice is kept, not replaced by the server's value
  await shot(page, testInfo, "tr-settings-defaults-stale");
  const server = (await gateway(page, "GET", `/api/v1/workspaces/${workspaceId}/settings`)).body!;
  expect([server.defaultAccessPolicy, server.version]).toEqual(["link_only", "3"]); // the newer value was not overwritten

  // The workspace form's tag is independent: it still saves while the defaults form is stale.
  await page.locator("[data-settings-name]").fill("Yeni Varsayılan Atölyesi");
  await page.locator("[data-settings-save=workspace]").click();
  await expect(notice(page, "workspace")).toContainText(t.workspace.saved);

  await page.locator("[data-settings-load-latest=defaults]").click();
  await expect(page.getByRole("radio", { name: t.defaults.accessOptions.link_only.label })).toBeChecked(); // the newer value, from the server
  await expect(notice(page, "defaults")).toHaveCount(0);
  await otp.check();
  await page.locator("[data-settings-save=defaults]").click();
  await expect(notice(page, "defaults")).toContainText(t.defaults.saved);
  expect((await gateway(page, "GET", `/api/v1/workspaces/${workspaceId}/settings`)).body!.defaultAccessPolicy).toBe("email_otp");
});
