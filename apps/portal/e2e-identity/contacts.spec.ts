// C01-T02 real journeys (PostgreSQL, Migrator, API, Worker, Mailpit, the production portal build, Chromium): the BUS-09
// directory and detail against the real C01 API through the portal gateway — create, validation, Turkish-aware search,
// detail, refresh, back/forward, edit and reference removal (CR-C01-01), duplicate email, archive and restore (and restore
// blocked by a duplicate), a real 412 after a concurrent change, paging past one page, a Viewer, a member demoted while the
// page is open, another workspace's ids, 320 px reflow, keyboard focus, themes, and no contact data in storage or URLs.
// Every recorded state is an axe check. Synthetic example.test data only.
import { execFileSync } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";

import { expect, test, type BrowserContext, type Page, type TestInfo } from "@playwright/test";

import { auth } from "../lib/i18n/messages/auth.ts";
import { contacts } from "../lib/i18n/messages/contacts.ts";
import { shell } from "../lib/i18n/messages/shell.ts";
import { workspaces } from "../lib/i18n/messages/workspaces.ts";
import { runAxe } from "../e2e/support.ts";

const MAILPIT = process.env.DOCRELAY_E2E_MAILPIT_API ?? "";
const FIXTURES = process.env.DOCRELAY_E2E_FIXTURES ?? "";
const PASSPHRASE = "a long synthetic passphrase";
const UUID = "[0-9a-f]{8}-[0-9a-f]{4}-7[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}";
type Locale = "tr" | "en";

test.skip(!MAILPIT || !FIXTURES || !process.env.DOCRELAY_API_ORIGIN, "needs the identity-e2e job's API, Worker, Mailpit and fixtures tool");
test.use({ timezoneId: "Europe/Istanbul" });

/** Characters built from code points, so no invisible character is ever written literally in this file. */
const RLO = String.fromCodePoint(0x202e);
const ZWSP = String.fromCodePoint(0x200b);

const fixture = (...args: string[]) => execFileSync("dotnet", [FIXTURES, ...args], { encoding: "utf8" }).trim();

/** A new client partition per run, so repeated local runs never share the per-address rate limits. */
const RUN = randomUUID();

async function asClient(context: BrowserContext, testInfo: TestInfo, salt = "") {
  const digest = createHash("sha256").update("c01t02/" + RUN + "/" + testInfo.titlePath.join("/") + salt).digest();
  await context.setExtraHTTPHeaders({ "X-Forwarded-Proto": "https", "X-Forwarded-For": `198.21.${digest[0]}.${digest[1]}` });
}

async function deliveredLink(address: string): Promise<string> {
  let id = "";
  await expect
    .poll(async () => {
      const response = await fetch(`${MAILPIT}/api/v1/search?query=${encodeURIComponent(`to:"${address}"`)}`);
      return (id = ((await response.json()) as { messages: { ID: string }[] }).messages[0]?.ID ?? "");
    }, { timeout: 60_000, intervals: [500, 1_000, 2_000] })
    .not.toBe("");
  const text = ((await (await fetch(`${MAILPIT}/api/v1/message/${id}`)).json()) as { Text: string }).Text;
  const match = text.match(/https?:\/\/\S+\/verify-email#token=[A-Za-z0-9_-]+/);
  expect(match, "the email carries a verification link").not.toBeNull();
  return match![0];
}

async function activatedAccount(page: Page, locale: Locale): Promise<string> {
  const address = `e2e-c01t02-${randomUUID()}@example.test`;
  await page.goto(`/${locale}/signup`);
  await page.getByRole("textbox", { name: auth[locale].signup.emailLabel }).fill(address);
  await page.getByRole("button", { name: auth[locale].signup.submit }).click();
  await expect(page.getByRole("heading", { level: 1, name: auth[locale].acknowledgement.title })).toBeVisible();
  const completion = auth[locale].completion;
  await page.goto(await deliveredLink(address));
  await page.getByRole("textbox", { name: completion.displayNameLabel }).fill("Synthetic User");
  await page.getByRole("textbox", { name: completion.passwordLabel, exact: true }).fill(PASSPHRASE);
  await page.getByRole("checkbox", { name: new RegExp(completion.termsLink) }).check();
  await page.getByRole("button", { name: completion.submit }).click();
  await expect(page.getByRole("heading", { level: 1, name: auth[locale].activated.title })).toBeVisible();
  return address;
}

async function signIn(page: Page, locale: Locale, address: string) {
  await page.goto(`/${locale}/login`);
  const copy = auth[locale].signIn;
  await page.getByRole("textbox", { name: copy.emailLabel }).fill(address);
  await page.getByRole("textbox", { name: copy.passwordLabel, exact: true }).fill(PASSPHRASE);
  await page.getByRole("button", { name: copy.submit }).click();
}

async function select(page: Page, label: string, option: string) {
  await page.getByRole("combobox", { name: label }).click();
  await page.getByRole("option", { name: option, exact: true }).click();
}

/** A signed-in owner with one workspace; returns its id. */
async function ownerWithWorkspace(page: Page, locale: Locale, name: string): Promise<{ address: string; workspaceId: string }> {
  const address = await activatedAccount(page, locale);
  await signIn(page, locale, address);
  await page.waitForURL(new RegExp(`/${locale}/onboarding$`));
  const copy = workspaces[locale].onboarding;
  await page.getByRole("textbox", { name: copy.nameLabel }).fill(name);
  await select(page, copy.countryLabel, new Intl.DisplayNames([locale], { type: "region" }).of("TR")!);
  await select(page, copy.timeZoneLabel, "Europe/Istanbul");
  await page.getByRole("button", { name: copy.submit }).click();
  await page.waitForURL(new RegExp(`/${locale}/w/${UUID}$`));
  return { address, workspaceId: new URL(page.url()).pathname.split("/").at(-1)! };
}

async function shot(page: Page, testInfo: TestInfo, name: string) {
  await page.waitForFunction(() => document.getAnimations().every((a) => a.playState !== "running"));
  await page.screenshot({ path: testInfo.outputPath(`${name}.png`), fullPage: true });
  expect(await runAxe(page), `axe violations in ${name}`).toEqual([]);
}

/** One gateway call from the page itself (same origin, the page's cookies), with a fresh CSRF token. */
async function gateway(page: Page, method: string, path: string, init: { body?: unknown; key?: string; ifMatch?: string } = {}) {
  return page.evaluate(
    async ({ method, path, init }) => {
      // One token per page, kept in memory like the portal's own client.
      const holder = window as unknown as { __c01t02Csrf?: string };
      holder.__c01t02Csrf ??= ((await (await fetch("/api/v1/auth/csrf", { credentials: "same-origin" })).json()) as { token: string }).token;
      const csrf = holder.__c01t02Csrf;
      const headers: Record<string, string> = { "X-CSRF-Token": csrf, Accept: "application/json" };
      if (init.body !== undefined) headers["Content-Type"] = "application/json";
      if (init.key) headers["Idempotency-Key"] = init.key;
      if (init.ifMatch) headers["If-Match"] = init.ifMatch;
      const response = await fetch(path, { method, headers, credentials: "same-origin", body: init.body === undefined ? undefined : JSON.stringify(init.body) });
      const text = await response.text();
      return { status: response.status, etag: response.headers.get("etag"), location: response.headers.get("location"), body: text ? (JSON.parse(text) as Record<string, unknown>) : null };
    },
    { method, path, init },
  );
}

const key = () => `c01t02-${randomUUID()}`;

async function openForm(page: Page, locale: Locale) {
  await page.locator("[data-add-contact]").click();
  await expect(page.getByRole("dialog", { name: contacts[locale].form.createTitle })).toBeVisible();
}

async function fillContact(page: Page, locale: Locale, values: { type?: "person" | "organization"; name: string; email: string; contactLocale?: Locale; ref?: string }) {
  const f = contacts[locale].form;
  const dialog = page.getByRole("dialog");
  if (values.type) await dialog.getByRole("radio", { name: contacts[locale].types[values.type] }).check();
  await dialog.getByRole("textbox", { name: f.displayNameLabel, exact: true }).fill(values.name);
  await dialog.getByRole("textbox", { name: f.emailLabel, exact: true }).fill(values.email);
  if (values.contactLocale) await select(page, f.localeLabel, contacts[locale].locales[values.contactLocale]);
  if (values.ref !== undefined) await dialog.getByRole("textbox", { name: f.externalRefLabel }).fill(values.ref);
}

async function submitForm(page: Page) {
  await page.locator("[data-contact-submit]").click();
}

const noOverflow = (page: Page) => page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth);

for (const locale of ["tr", "en"] as const) {
  test(`CT1 ${locale}: empty directory → validation → create → search → detail → edit and remove the reference → duplicate → archive → restore`, async ({ page, context }, testInfo) => {
    await asClient(context, testInfo);
    const c = contacts[locale];
    const { workspaceId } = await ownerWithWorkspace(page, locale, locale === "tr" ? "Çağrı Danışmanlık" : "Northwind Advisory");

    // The navigation item exists now and leads to the empty directory.
    await page.getByRole("link", { name: shell[locale].nav.contacts }).click();
    await page.waitForURL(`**/${locale}/w/${workspaceId}/contacts`);
    await expect(page.getByRole("heading", { level: 1, name: c.title })).toBeVisible();
    await expect(page.getByText(c.empty.firstTitle)).toBeVisible();
    await shot(page, testInfo, `${locale}-contacts-empty`);

    // Validation (client aid): nothing is sent; a prohibited reference character is reported, not removed.
    await openForm(page, locale);
    await submitForm(page);
    await expect(page.getByText(c.form.errors.displayName.required)).toBeVisible();
    await expect(page.getByText(c.form.errors.email.required)).toBeVisible();
    await fillContact(page, locale, { name: "Ayşe Yılmaz", email: "ayse.yilmaz@example.test", ref: `CRM${RLO}42` });
    await submitForm(page);
    await expect(page.getByText(c.form.errors.externalRef.invalid)).toBeVisible();
    await expect(page.getByRole("dialog").getByRole("textbox", { name: c.form.externalRefLabel })).toHaveValue(`CRM${RLO}42`);
    await shot(page, testInfo, `${locale}-contacts-validation`);

    // Create: a person with a reference, then an organization with a long name.
    await page.getByRole("dialog").getByRole("textbox", { name: c.form.externalRefLabel }).fill("MÜŞTERİ-ığüşöç-42");
    await select(page, c.form.localeLabel, c.locales.tr);
    await submitForm(page);
    await expect(page.getByRole("status").filter({ hasText: c.toasts.created })).toBeVisible();
    await expect(page.locator("[data-contact-table]").getByRole("link", { name: "Ayşe Yılmaz" })).toBeVisible();
    const longName = "Anadolu Lojistik ve Uluslararası Taşımacılık Hizmetleri Anonim Şirketi — Merkez Satın Alma Departmanı";
    await openForm(page, locale);
    await fillContact(page, locale, { type: "organization", name: longName, email: "satin-alma.merkez.uluslararasi.lojistik@example.test", contactLocale: "en" });
    await submitForm(page);
    await expect(page.locator("[data-contact-table]").getByRole("link", { name: longName })).toBeVisible();
    await shot(page, testInfo, `${locale}-contacts-list`);

    // Duplicate active email: refused by the server, shown at the field, input kept.
    await openForm(page, locale);
    await fillContact(page, locale, { name: "Ayşe Y. (copy)", email: "AYSE.YILMAZ@example.test" });
    await submitForm(page);
    await expect(page.getByText(c.failures.duplicate).first()).toBeVisible();
    await expect(page.getByRole("dialog").getByRole("textbox", { name: c.form.displayNameLabel, exact: true })).toHaveValue("Ayşe Y. (copy)");
    await shot(page, testInfo, `${locale}-contacts-duplicate`);
    // Closing with unsaved input asks first.
    await page.keyboard.press("Escape");
    await expect(page.getByRole("alertdialog").or(page.getByRole("dialog", { name: c.form.discardTitle }))).toBeVisible();
    await page.locator("[data-discard]").click();
    await expect(page.getByRole("dialog")).toHaveCount(0);

    // Turkish-aware server search; the term never reaches the URL.
    await page.locator("[data-contact-search]").fill("yilmaz");
    await expect(page.locator("[data-contact-table] tbody tr")).toHaveCount(1);
    await expect(page.locator("[data-contact-table]").getByRole("link", { name: "Ayşe Yılmaz" })).toBeVisible();
    expect(page.url()).not.toContain("yilmaz");
    await page.locator("[data-contact-search]").fill("zzz-nothing");
    await expect(page.getByText(c.empty.noResultsTitle)).toBeVisible();
    await shot(page, testInfo, `${locale}-contacts-no-results`);
    await page.locator("[data-contact-search]").fill("");
    await expect(page.locator("[data-contact-table] tbody tr")).toHaveCount(2);

    // Detail: ContactView fields only (no version), the reference, refresh, back and forward.
    await page.locator("[data-contact-table]").getByRole("link", { name: "Ayşe Yılmaz" }).click();
    await page.waitForURL(new RegExp(`/${locale}/w/${workspaceId}/contacts/${UUID}$`));
    await expect(page.getByRole("heading", { level: 1, name: "Ayşe Yılmaz" })).toBeVisible();
    await expect(page.locator("[data-external-ref-value]")).toHaveText("MÜŞTERİ-ığüşöç-42");
    await expect(page.locator("[data-contact-fields]")).not.toContainText(/version|sürüm/i);
    await shot(page, testInfo, `${locale}-contact-detail`);
    await page.reload();
    await expect(page.locator("[data-external-ref-value]")).toHaveText("MÜŞTERİ-ığüşöç-42");
    await page.goBack();
    await expect(page.getByRole("heading", { level: 1, name: c.title })).toBeVisible();
    await page.goForward();
    await expect(page.getByRole("heading", { level: 1, name: "Ayşe Yılmaz" })).toBeVisible();

    // Edit: change the language and remove the reference (explicit null); nothing else is sent.
    await page.locator("[data-edit-contact]").click();
    await expect(page.getByRole("dialog", { name: c.form.editTitle })).toBeVisible();
    await select(page, c.form.localeLabel, c.locales.en);
    const removal = page.getByRole("dialog").getByRole("checkbox", { name: c.form.removeReference });
    await removal.check();
    await expect(removal).toBeChecked();
    await expect(page.locator("[data-form-notice]")).toHaveText(c.form.referenceWillBeRemoved);
    await shot(page, testInfo, `${locale}-contact-edit-remove-reference`);
    await submitForm(page);
    await expect(page.getByRole("status").filter({ hasText: c.toasts.updated })).toBeVisible();
    await expect(page.locator("[data-contact-fields]")).toContainText(c.detail.noReference);
    await expect(page.locator("[data-contact-fields]")).toContainText(c.locales.en);

    // Archive: the confirmation explains it; the contact leaves the active view and appears under Archived.
    await page.locator("[data-state-contact=archive]").click();
    await expect(page.getByRole("dialog")).toContainText(c.stateDialog.archiveBody);
    await shot(page, testInfo, `${locale}-contact-archive-confirm`);
    await page.locator("[data-state-confirm]").click();
    await expect(page.getByText(c.detail.archivedNotice)).toBeVisible();
    await expect(page.locator("[data-edit-contact]")).toHaveCount(0);
    await page.locator("[data-back-to-contacts]").click();
    await expect(page.locator("[data-contact-table] tbody tr")).toHaveCount(1);
    await page.locator("[data-view=archived]").click();
    await expect(page.locator("[data-contact-table]").getByRole("link", { name: "Ayşe Yılmaz" })).toBeVisible();
    await shot(page, testInfo, `${locale}-contacts-archived`);

    // Restore blocked by a new active contact with the same email; allowed once that one is archived.
    await page.locator("[data-view=active]").click();
    await openForm(page, locale);
    await fillContact(page, locale, { name: "Ayşe Yılmaz (new)", email: "ayse.yilmaz@example.test" });
    await submitForm(page);
    await expect(page.locator("[data-contact-table]").getByRole("link", { name: "Ayşe Yılmaz (new)" })).toBeVisible();
    await page.locator("[data-view=archived]").click();
    await page.locator("[data-contact-table] [data-row-state=restore]").click();
    await page.locator("[data-state-confirm]").click();
    await expect(page.getByRole("dialog").getByText(c.failures.restoreDuplicate)).toBeVisible();
    // Terminal: no confirm button; focus is on Close (accessibility review R2).
    await expect(page.locator("[data-state-confirm]")).toHaveCount(0);
    await expect(page.locator("[data-state-cancel]")).toHaveText(c.stateDialog.close);
    await expect(page.locator("[data-state-cancel]")).toBeFocused();
    await shot(page, testInfo, `${locale}-contact-restore-blocked`);
    await page.locator("[data-state-cancel]").click();
    await page.locator("[data-view=active]").click();
    const newRow = page.locator("[data-contact-table] tr", { has: page.getByRole("link", { name: "Ayşe Yılmaz (new)" }) });
    await newRow.locator("[data-row-state=archive]").click();
    await page.locator("[data-state-confirm]").click();
    await expect(page.getByRole("status").filter({ hasText: c.toasts.archived })).toBeVisible();
    await page.locator("[data-view=archived]").click();
    const oldRow = page.locator("[data-contact-table] tr", { has: page.getByRole("link", { name: "Ayşe Yılmaz", exact: true }) });
    await oldRow.locator("[data-row-state=restore]").click();
    await page.locator("[data-state-confirm]").click();
    await expect(page.getByRole("status").filter({ hasText: c.toasts.restored })).toBeVisible();

    // Privacy: no contact data in browser storage.
    const stored = await page.evaluate(() => JSON.stringify({ ...localStorage }) + JSON.stringify({ ...sessionStorage }));
    expect(stored).not.toContain("example.test");
    expect(stored).not.toContain("Ayşe");
  });
}

test("CT2: a concurrent change gives a real 412; nothing is overwritten; the latest version is loaded on request", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const c = contacts.en;
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Concurrency Studio");
  const created = await gateway(page, "POST", `/api/v1/workspaces/${workspaceId}/contacts`, { body: { type: "person", displayName: "Deniz Kaya", email: "deniz@example.test", locale: "tr" }, key: key() });
  expect(created.status).toBe(201);
  expect(created.location).toBe(`/api/v1/workspaces/${workspaceId}/contacts/${created.body!.id}`);
  await page.goto(`/en/w/${workspaceId}/contacts/${created.body!.id}`);
  await page.locator("[data-edit-contact]").click();
  await page.getByRole("dialog").getByRole("textbox", { name: c.form.displayNameLabel, exact: true }).fill("Deniz Kaya (mine)");

  // Another tab changes the contact meanwhile.
  const other = await context.newPage();
  await other.goto(`/en/w/${workspaceId}/contacts`);
  const fresh = await gateway(other, "GET", `/api/v1/workspaces/${workspaceId}/contacts/${created.body!.id}`);
  const theirs = await gateway(other, "PATCH", `/api/v1/workspaces/${workspaceId}/contacts/${created.body!.id}`, { body: { displayName: "Deniz Kaya (theirs)" }, ifMatch: fresh.etag! });
  expect(theirs.status).toBe(200);
  await other.close();

  await submitForm(page);
  await expect(page.getByText(c.failures.versionMismatch)).toBeVisible();
  await expect(page.getByRole("dialog").getByRole("textbox", { name: c.form.displayNameLabel, exact: true })).toHaveValue("Deniz Kaya (mine)");
  await shot(page, testInfo, "en-contact-412");
  await page.locator("[data-load-latest]").click();
  await expect(page.getByRole("dialog").getByRole("textbox", { name: c.form.displayNameLabel, exact: true })).toHaveValue("Deniz Kaya (theirs)");
  const after = await gateway(page, "GET", `/api/v1/workspaces/${workspaceId}/contacts/${created.body!.id}`);
  expect(after.body!.displayName).toBe("Deniz Kaya (theirs)");
});

test("CT3: more than one page loads with Show more, without duplicates; 320 px reflows; keyboard and focus; dark theme", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const c = contacts.tr;
  const { workspaceId } = await ownerWithWorkspace(page, "tr", "Sayfalama Atölyesi");
  for (let i = 0; i < 27; i++) {
    const answer = await gateway(page, "POST", `/api/v1/workspaces/${workspaceId}/contacts`, {
      body: { type: i % 2 === 0 ? "person" : "organization", displayName: `Kişi ${String(i).padStart(2, "0")} Çalışkan`, email: `kisi-${i}@example.test`, locale: "tr" },
      key: key(),
    });
    expect(answer.status, `create ${i}: ${JSON.stringify(answer.body)}`).toBe(201);
  }
  await page.goto(`/tr/w/${workspaceId}/contacts`);
  await expect(page.locator("[data-contact-table] tbody tr")).toHaveCount(25);
  // A failed page: focus moves to the retry control, and nothing pulls focus away afterwards (code review).
  let failOnce = true;
  await page.route("**/api/v1/workspaces/*/contacts?*cursor=*", async (route) => {
    if (failOnce) {
      failOnce = false;
      await route.abort("failed");
    } else await route.continue();
  });
  await page.locator("[data-load-more]").click();
  await expect(page.locator("[data-retry-more]")).toBeFocused();
  await page.locator("[data-contact-search]").click();
  await page.keyboard.type("Kişi 0");
  await expect(page.locator("[data-contact-table] tbody tr")).not.toHaveCount(25);
  await page.waitForTimeout(500);
  await expect(page.locator("[data-contact-search]")).toBeFocused();
  await page.locator("[data-contact-search]").fill("");
  await expect(page.locator("[data-contact-table] tbody tr")).toHaveCount(25);
  await page.unroute("**/api/v1/workspaces/*/contacts?*cursor=*");
  await page.locator("[data-load-more]").click();
  await expect(page.locator("[data-contact-table] tbody tr")).toHaveCount(27);
  await expect(page.locator("[data-load-more]")).toHaveCount(0);
  // The button is gone on the last page: focus is on the first newly shown contact, not on the page body.
  await expect(page.locator("[data-contact-table] [data-contact-link]").nth(25)).toBeFocused();
  const ids = await page.locator("[data-contact-row]").evaluateAll((rows) => rows.map((r) => r.getAttribute("data-contact-row")));
  expect(new Set(ids).size).toBe(27);

  // Keyboard: the drawer opens from the keyboard, traps focus, closes with Escape and returns focus to its trigger.
  await page.locator("[data-add-contact]").focus();
  await page.keyboard.press("Enter");
  const dialog = page.getByRole("dialog", { name: c.form.createTitle });
  await expect(dialog).toBeVisible();
  for (let i = 0; i < 12; i++) {
    await page.keyboard.press("Tab");
    expect(await page.evaluate(() => !!document.activeElement?.closest("[role=dialog]"))).toBe(true);
  }
  await page.keyboard.press("Escape");
  await expect(dialog).toHaveCount(0);
  await expect(page.locator("[data-add-contact]")).toBeFocused();

  // 320 px: stacked entries, no horizontal scrolling; the drawer still works.
  await page.setViewportSize({ width: 320, height: 720 });
  await expect(page.locator("[data-contact-cards]")).toBeVisible();
  expect(await noOverflow(page)).toBe(true);
  // The shell header wraps its controls instead of squeezing their labels one letter per line (WCAG 1.4.10).
  const signOut = await page.locator("[data-sign-out]").boundingBox();
  expect(signOut!.height).toBeLessThan(60);
  await shot(page, testInfo, "tr-contacts-320");
  await page.locator("[data-add-contact]").click();
  expect(await noOverflow(page)).toBe(true);
  await shot(page, testInfo, "tr-contacts-320-drawer");
  await page.keyboard.press("Escape");

  // Dark theme (the shell's control); System follows the browser.
  await page.setViewportSize({ width: 1280, height: 800 });
  await page.locator("[data-theme-option=dark]").first().check({ force: true });
  await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");
  await shot(page, testInfo, "tr-contacts-dark");
  await page.locator("[data-theme-option=system]").first().check({ force: true });
  await page.emulateMedia({ colorScheme: "dark" });
  await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");
  await page.emulateMedia({ colorScheme: "light" });
  await expect(page.locator("html")).toHaveAttribute("data-theme", "light");
});

test("CT4: a Viewer sees no write control and the API refuses a write; a member demoted while the page is open loses them", async ({ browser }, testInfo) => {
  const ownerContext = await browser.newContext();
  await asClient(ownerContext, testInfo, "owner");
  const owner = await ownerContext.newPage();
  const { workspaceId } = await ownerWithWorkspace(owner, "en", "Shared Directory Ltd");
  const created = await gateway(owner, "POST", `/api/v1/workspaces/${workspaceId}/contacts`, { body: { type: "organization", displayName: "Nova Co.", email: "ops@nova.example.test", locale: "en" }, key: key() });
  expect(created.status).toBe(201);

  const memberContext = await browser.newContext();
  await asClient(memberContext, testInfo, "member");
  const member = await memberContext.newPage();
  const memberAddress = await activatedAccount(member, "en");
  expect(fixture("add-member", memberAddress, workspaceId, "member")).toBe("1");
  await signIn(member, "en", memberAddress);
  await member.waitForURL(/\/en\/(w\/|workspaces)/);
  await member.goto(`/en/w/${workspaceId}/contacts`);
  await expect(member.locator("[data-add-contact]")).toBeVisible();

  // Demoted while the page is open: the next write is refused (403) and the page re-renders read-only.
  expect(fixture("add-member", memberAddress, workspaceId, "viewer")).toBe("1");
  await member.locator("[data-add-contact]").click();
  await fillContact(member, "en", { name: "Late Write", email: "late@example.test" });
  await submitForm(member);
  await expect(member.locator("[data-add-contact]")).toHaveCount(0);
  await expect(member.locator("[data-row-state]")).toHaveCount(0);

  // Viewer: read-only list and detail; hiding is not the guarantee — the API refuses a direct write.
  await member.goto(`/en/w/${workspaceId}/contacts/${created.body!.id}`);
  await expect(member.getByRole("heading", { level: 1, name: "Nova Co." })).toBeVisible();
  await expect(member.locator("[data-read-only]")).toBeVisible();
  await expect(member.locator("[data-edit-contact], [data-state-contact]")).toHaveCount(0);
  await shot(member, testInfo, "en-contact-viewer");
  const write = await gateway(member, "POST", `/api/v1/workspaces/${workspaceId}/contacts`, { body: { type: "person", displayName: "X", email: "x@example.test", locale: "en" }, key: key() });
  expect(write.status).toBe(403);
  expect(write.body!.code).toBe("FORBIDDEN");

  // Another workspace's ids: the member's own new workspace is unknown to the owner, and unknown contacts are not found.
  await owner.goto(`/en/w/${workspaceId}/contacts/${randomUUID()}`);
  await expect(owner.getByText(contacts.en.detail.notFoundTitle)).toBeVisible();
  const strangerContext = await browser.newContext();
  await asClient(strangerContext, testInfo, "stranger");
  const stranger = await strangerContext.newPage();
  const strangerWorkspace = await ownerWithWorkspace(stranger, "en", "Elsewhere Inc");
  const foreign = await gateway(owner, "GET", `/api/v1/workspaces/${strangerWorkspace.workspaceId}/contacts`);
  expect(foreign.status).toBe(404);
  const crossed = await gateway(stranger, "GET", `/api/v1/workspaces/${strangerWorkspace.workspaceId}/contacts/${created.body!.id}`);
  expect(crossed.status).toBe(404);
  const response = await owner.goto(`/en/w/${strangerWorkspace.workspaceId}/contacts`);
  expect(response?.status()).toBe(404);
  await Promise.all([ownerContext.close(), memberContext.close(), strangerContext.close()]);
});

test("CT5: a reference with a zero-width space is rejected by the server too, never stripped", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Reference Checks");
  const answer = await gateway(page, "POST", `/api/v1/workspaces/${workspaceId}/contacts`, {
    body: { type: "person", displayName: "Zero Width", email: "zw@example.test", locale: "en", externalRef: `A${ZWSP}B` },
    key: key(),
  });
  expect(answer.status).toBe(400);
  expect(answer.body!.code).toBe("VALIDATION_FAILED");
  expect(JSON.stringify(answer.body)).not.toContain(ZWSP);
});

test("CT6: component wiring against the real API — same key on a retry, 412 on archive, stale search, busy dialog, focus, search-aware create", async ({ page, context }, testInfo) => {
  test.setTimeout(120_000); // deliberate delays below
  await asClient(context, testInfo);
  const c = contacts.en;
  const { workspaceId } = await ownerWithWorkspace(page, "en", "Wiring Checks");
  const base = `/api/v1/workspaces/${workspaceId}/contacts`;
  for (const [name, email] of [["Ayşe Kaya", "ayse.kaya@example.test"], ["Ayla Demir", "ayla@example.test"]]) {
    expect((await gateway(page, "POST", base, { body: { type: "person", displayName: name, email, locale: "tr" }, key: key() })).status).toBe(201);
  }
  await page.goto(`/en/w/${workspaceId}/contacts`);
  await expect(page.locator("[data-contact-table] tbody tr")).toHaveCount(2);

  // (a) An ambiguous create (the request never got an answer) is retried by the user with the SAME key; a changed
  //     payload is a new operation with a NEW key. Keys never appear in the page URL.
  const createKeys: string[] = [];
  page.on("request", (request) => {
    if (request.method() === "POST" && request.url().endsWith(`/workspaces/${workspaceId}/contacts`)) createKeys.push(request.headers()["idempotency-key"] ?? "");
  });
  let dropped = false;
  await page.route(`**${base}`, async (route) => {
    if (route.request().method() === "POST" && !dropped) {
      dropped = true;
      await route.abort("failed");
      return;
    }
    await route.continue();
  });
  await openForm(page, "en");
  await fillContact(page, "en", { name: "Retry Person", email: "retry@example.test" });
  await submitForm(page);
  await expect(page.getByText(c.failures.ambiguous)).toBeVisible();
  await expect(page.locator("[data-contact-submit]")).toHaveText(c.failures.retry);
  await submitForm(page);
  await expect(page.getByRole("status").filter({ hasText: c.toasts.created })).toBeVisible();
  expect(createKeys).toHaveLength(2);
  expect(createKeys[1]).toBe(createKeys[0]);
  await openForm(page, "en");
  await fillContact(page, "en", { name: "Second Person", email: "second@example.test" });
  await submitForm(page);
  await expect(page.locator("[data-contact-table]").getByRole("link", { name: "Second Person" })).toBeVisible();
  expect(createKeys).toHaveLength(3);
  expect(createKeys[2]).not.toBe(createKeys[0]);
  expect(page.url()).not.toContain(createKeys[0]!);
  await page.unroute(`**${base}`);

  // (b) Archive from a row with a stale ETag: a real 412, nothing changed, "Load latest" takes focus.
  const row = page.locator("[data-contact-table] tbody tr", { has: page.getByRole("link", { name: "Ayla Demir" }) });
  const id = (await row.getAttribute("data-contact-row"))!;
  await row.locator("[data-row-state=archive]").click();
  await expect(page.getByRole("dialog")).toBeVisible();
  const fresh = await gateway(page, "GET", `${base}/${id}`);
  expect((await gateway(page, "PATCH", `${base}/${id}`, { body: { locale: "en" }, ifMatch: fresh.etag! })).status).toBe(200);
  await page.locator("[data-state-confirm]").click();
  await expect(page.getByRole("dialog").getByText(c.failures.versionMismatch)).toBeVisible();
  await expect(page.locator("[data-load-latest]")).toBeFocused();
  await page.locator("[data-load-latest]").click();
  await expect(page.getByRole("dialog")).toHaveCount(0);
  expect((await gateway(page, "GET", `${base}/${id}`)).body!.archived).toBe(false);

  // (c) The dialog cannot be dismissed while its request is in flight; (d) after the archived row leaves the view,
  //     focus lands on the list's tab panel instead of the page body.
  await page.route(`**${base}/*/archive`, async (route) => {
    await new Promise((resolve) => setTimeout(resolve, 1_500));
    await route.continue();
  });
  await row.locator("[data-row-state=archive]").click();
  await page.locator("[data-state-confirm]").click();
  await page.keyboard.press("Escape");
  await expect(page.getByRole("dialog")).toBeVisible();
  await expect(page.getByRole("status").filter({ hasText: c.toasts.archived })).toBeVisible();
  await expect(row).toHaveCount(0);
  await expect.poll(() => page.evaluate(() => document.activeElement?.getAttribute("role"))).toBe("tabpanel");
  await page.unroute(`**${base}/*/archive`);

  // (e) A slow answer to an earlier search never overwrites a newer one (the earlier request is aborted and ignored).
  await page.route(`**${base}?*`, async (route) => {
    if (new URL(route.request().url()).searchParams.get("search") === "Ay") await new Promise((resolve) => setTimeout(resolve, 2_000));
    await route.continue().catch(() => undefined);
  });
  const search = page.locator("[data-contact-search]");
  await search.fill("Ay");
  await page.waitForRequest((request) => new URL(request.url()).searchParams.get("search") === "Ay");
  await search.fill("ayşe");
  await expect(page.locator("[data-contact-table] tbody tr")).toHaveCount(1);
  await page.waitForTimeout(2_500);
  await expect(page.locator("[data-contact-table] tbody tr")).toHaveCount(1);
  await expect(page.locator("[data-contact-table]").getByRole("link", { name: "Ayşe Kaya" })).toBeVisible();
  await page.unroute(`**${base}?*`);

  // (f) Creating a contact while a search is active asks the server again instead of inserting it into the results.
  await openForm(page, "en");
  await fillContact(page, "en", { name: "Zeynep Arslan", email: "zeynep@example.test" });
  await submitForm(page);
  await expect(page.getByRole("status").filter({ hasText: c.toasts.created })).toBeVisible();
  await expect(page.locator("[data-contact-table] tbody tr")).toHaveCount(1);
  await expect(page.locator("[data-contact-table]").getByRole("link", { name: "Zeynep Arslan" })).toHaveCount(0);

  // (g) An edit while a search is active reloads the results from the server; focus then returns to that contact's row.
  const ayse = page.locator("[data-contact-table] tbody tr", { has: page.getByRole("link", { name: "Ayşe Kaya" }) });
  await ayse.locator("[data-row-edit]").click();
  await select(page, c.form.localeLabel, c.locales.en);
  await submitForm(page);
  await expect(page.getByRole("status").filter({ hasText: c.toasts.updated })).toBeVisible();
  await expect.poll(() => page.evaluate(() => !!document.activeElement?.closest("[data-contact-row]"))).toBe(true);
  expect(await page.evaluate(() => document.activeElement?.closest("[data-contact-row]")?.textContent ?? "")).toContain("Ayşe Kaya");
});
