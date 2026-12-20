// W01 real journeys (PostgreSQL, Migrator, API, Worker, Mailpit, the production portal build, Chromium): registration →
// the delivered email → activation → sign-in → no workspace → onboarding → workspace A → workspace B → the list and the
// switcher (A → B → A, refresh, back/forward, locale, theme) → sign-out → protected routes; a second user never sees,
// opens or replays the first user's workspaces; a membership removed while a page is open; a lost response retried
// after a reload with the same key; a double submit. The verification link is only ever taken from the delivered email.
// Synthetic data only; the screenshots show nothing but synthetic names.
import { execFileSync } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";

import { expect, test, type BrowserContext, type Page, type TestInfo } from "@playwright/test";

import { auth } from "../lib/i18n/messages/auth.ts";
import { shell } from "../lib/i18n/messages/shell.ts";
import { workspaces } from "../lib/i18n/messages/workspaces.ts";
import { runAxe } from "../e2e/support.ts";

const MAILPIT = process.env.DOCRELAY_E2E_MAILPIT_API ?? "";
const FIXTURES = process.env.DOCRELAY_E2E_FIXTURES ?? "";
const PORTAL = "http://127.0.0.1:3202";
const PASSPHRASE = "a long synthetic passphrase";
const UUID = "[0-9a-f]{8}-[0-9a-f]{4}-7[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}";
type Locale = "tr" | "en";

test.skip(!MAILPIT || !FIXTURES || !process.env.DOCRELAY_API_ORIGIN, "needs the identity-e2e job's API, Worker, Mailpit and fixtures tool");
test.use({ timezoneId: "Europe/Istanbul" });

const fixture = (command: string, email: string) => execFileSync("dotnet", [FIXTURES, command, email], { encoding: "utf8" }).trim();
const counts = (email: string) => JSON.parse(fixture("workspace-counts", email)) as Record<string, number>;

async function asClient(context: BrowserContext, testInfo: TestInfo, salt = "") {
  const digest = createHash("sha256").update("w01/" + testInfo.titlePath.join("/") + salt).digest();
  await context.setExtraHTTPHeaders({ "X-Forwarded-Proto": "https", "X-Forwarded-For": `198.20.${digest[0]}.${digest[1]}` });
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

/** Registration, the delivered email and activation through the UI; returns the address. */
async function activatedAccount(page: Page, locale: Locale): Promise<string> {
  const address = `e2e-w01-${randomUUID()}@example.test`;
  await page.goto(`/${locale}/signup`);
  await page.getByRole("textbox", { name: auth[locale].signup.emailLabel }).fill(address);
  await page.getByRole("button", { name: auth[locale].signup.submit }).click();
  await expect(page.getByRole("heading", { level: 1, name: auth[locale].acknowledgement.title })).toBeVisible();
  const completion = auth[locale].completion;
  await page.goto(await deliveredLink(address));
  await page.getByRole("textbox", { name: completion.displayNameLabel }).fill("Synthetic Owner");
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

const countryName = (locale: Locale, code: string) => new Intl.DisplayNames([locale], { type: "region" }).of(code)!;

async function fillOnboarding(page: Page, locale: Locale, name: string, country = "TR", timeZone = "Europe/Istanbul") {
  const copy = workspaces[locale].onboarding;
  await page.getByRole("textbox", { name: copy.nameLabel }).fill(name);
  await select(page, copy.countryLabel, countryName(locale, country));
  await select(page, copy.timeZoneLabel, timeZone.replaceAll("_", " "));
}

async function createWorkspace(page: Page, locale: Locale, name: string, country = "TR"): Promise<string> {
  await fillOnboarding(page, locale, name, country);
  await page.getByRole("button", { name: workspaces[locale].onboarding.submit }).click();
  await page.waitForURL(new RegExp(`/${locale}/w/${UUID}$`));
  await expect(page.getByRole("heading", { level: 1, name })).toBeVisible();
  return new URL(page.url()).pathname.split("/").at(-1)!;
}

// Every recorded state is also an accessibility check (WCAG 2.2 AA tags, the stubbed suite's axe configuration).
async function shot(page: Page, testInfo: TestInfo, name: string) {
  await page.waitForFunction(() => document.getAnimations().every((a) => a.playState !== "running"));
  await page.screenshot({ path: testInfo.outputPath(`${name}.png`), fullPage: true });
  expect(await runAxe(page), `axe violations in ${name}`).toEqual([]);
}

const switcher = (page: Page) => page.locator("[data-workspace-switcher]");

for (const locale of ["tr", "en"] as const) {
  test(`W1 ${locale}: registration → delivered email → sign-in → no workspace → onboarding → the first workspace`, async ({ page, context }, testInfo) => {
    await asClient(context, testInfo);
    const address = await activatedAccount(page, locale);
    await signIn(page, locale, address);

    // No workspace yet: the list sends the user on to onboarding (D-12).
    await page.waitForURL(`${PORTAL}/${locale}/onboarding`);
    const copy = workspaces[locale].onboarding;
    await expect(page.getByRole("heading", { level: 1, name: copy.title })).toBeVisible();
    await expect(page.locator("[data-currency-preview]")).toContainText(copy.currencyNone);
    await shot(page, testInfo, `${locale}-onboarding-empty`);

    // Validation errors: nothing is created.
    await page.getByRole("button", { name: copy.submit }).click();
    await expect(page.getByText(copy.errors.name.required)).toBeVisible();
    await expect(page.getByText(copy.errors.billingCountry.required)).toBeVisible();
    await shot(page, testInfo, `${locale}-onboarding-validation`);
    expect(counts(address)).toMatchObject({ workspaces: 0, reservations: 0 });

    await fillOnboarding(page, locale, locale === "tr" ? "Çağrı Mali Müşavirlik" : "Northwind Studio", "TR");
    await expect(page.locator("[data-currency-preview]")).toContainText("TRY");
    await shot(page, testInfo, `${locale}-onboarding-filled`);
    await page.setViewportSize({ width: 390, height: 844 });
    await shot(page, testInfo, `${locale}-onboarding-mobile`);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
    await page.setViewportSize({ width: 1280, height: 720 });
    await select(page, copy.countryLabel, countryName(locale, "US"));
    await expect(page.locator("[data-currency-preview]")).toContainText("USD");
    await select(page, copy.countryLabel, countryName(locale, "TR"));

    await page.getByRole("button", { name: copy.submit }).click();
    await page.waitForURL(new RegExp(`/${locale}/w/${UUID}$`));
    const name = locale === "tr" ? "Çağrı Mali Müşavirlik" : "Northwind Studio";
    await expect(page.getByRole("heading", { level: 1, name })).toBeVisible();
    await expect(page.locator("[data-workspace-role=owner]")).toContainText(shell[locale].roles.owner);
    await expect(switcher(page).locator("[data-current-workspace]")).toHaveText(name);
    // W01 makes no trial claim of its own (ADR-015 §7). Since B01-T03 the trial is shown only by the owner's usage card,
    // from Billing's own subscription read; any trial text must be inside that card.
    for (const text of await page.getByText(/trial|deneme/i).all()) {
      expect(await text.evaluate((node) => node.closest("[data-usage-card]") !== null), "trial text only in the usage card").toBe(true);
    }
    await shot(page, testInfo, `${locale}-workspace-home`);

    // Exactly one logical creation: registry, owner membership, settings, two outbox events, one reservation.
    expect(counts(address)).toEqual({ workspaces: 1, memberships: 1, settings: 1, events: 2, reservations: 1 });
  });
}

test("W2: a second workspace, the list, switching A → B → A, refresh, back/forward, locale, theme, sign-out and protected routes", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const address = await activatedAccount(page, "en");
  await signIn(page, "en", address);
  await page.waitForURL(`${PORTAL}/en/onboarding`);
  const a = await createWorkspace(page, "en", "Alpha Analytics");

  await switcher(page).getByRole("button").click();
  await shot(page, testInfo, "en-switcher-single");
  await switcher(page).locator("[data-switcher-create]").click();
  await page.waitForURL(`${PORTAL}/en/onboarding`);
  const b = await createWorkspace(page, "en", "Beta Bureau", "DE");
  expect(b).not.toBe(a);

  await page.goto("/en/workspaces");
  await expect(page.locator(`[data-open-workspace]`)).toHaveCount(2);
  await expect(page.locator("[data-workspace-list]")).toContainText("Alpha Analytics");
  await expect(page.locator("[data-workspace-list]")).toContainText("Beta Bureau");
  await shot(page, testInfo, "en-workspace-list");

  await page.locator(`[data-open-workspace="${b}"]`).click();
  await page.waitForURL(`${PORTAL}/en/w/${b}`);
  await switcher(page).getByRole("button").click();
  await expect(switcher(page).locator(`[data-switch-to="${a}"]`)).toBeVisible();
  await shot(page, testInfo, "en-switcher-open");
  await switcher(page).locator(`[data-switch-to="${a}"]`).click(); // B → A
  await page.waitForURL(`${PORTAL}/en/w/${a}`);
  await expect(page.getByRole("heading", { level: 1, name: "Alpha Analytics" })).toBeVisible();
  await expect(page.locator("main")).not.toContainText("Beta Bureau"); // B's content does not survive the switch (the switcher lists it)
  await switcher(page).getByRole("button").click();
  await switcher(page).locator(`[data-switch-to="${b}"]`).click(); // A → B
  await page.waitForURL(`${PORTAL}/en/w/${b}`);
  await expect(page.getByRole("heading", { level: 1, name: "Beta Bureau" })).toBeVisible();

  await page.reload();
  await expect(page.getByRole("heading", { level: 1, name: "Beta Bureau" })).toBeVisible();
  await page.goBack();
  await page.waitForURL(`${PORTAL}/en/w/${a}`);
  await expect(page.getByRole("heading", { level: 1, name: "Alpha Analytics" })).toBeVisible();
  await page.goForward();
  await page.waitForURL(`${PORTAL}/en/w/${b}`);
  await expect(page.getByRole("heading", { level: 1, name: "Beta Bureau" })).toBeVisible();

  // Locale: the same workspace, in Turkish.
  await page.locator("[data-locale-switch]").first().click();
  await page.waitForURL(`${PORTAL}/tr/w/${b}`);
  await expect(page.locator("[data-workspace-role=owner]")).toContainText(shell.tr.roles.owner);
  await shot(page, testInfo, "tr-workspace-home");

  // Theme: chosen in the shell, kept across a switch, a reload and sign-out.
  await page.locator("[data-theme-option=dark]").first().check({ force: true });
  await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");
  await shot(page, testInfo, "tr-workspace-home-dark");
  await switcher(page).getByRole("button").click();
  await switcher(page).locator(`[data-switch-to="${a}"]`).click();
  await page.waitForURL(`${PORTAL}/tr/w/${a}`);
  await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");
  await page.setViewportSize({ width: 320, height: 844 });
  await shot(page, testInfo, "tr-workspace-home-dark-320");
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  await page.setViewportSize({ width: 1440, height: 900 });

  await page.locator("[data-sign-out]").first().click();
  await page.waitForURL(`${PORTAL}/tr/login?reason=signedOut`);
  await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");

  // Protected routes after sign-out: sign-in, with only a safe return path; no workspace data on the way.
  await page.goto(`/tr/w/${a}`);
  await page.waitForURL((url) => url.pathname === "/tr/login");
  expect(new URL(page.url()).searchParams.get("returnTo")).toBe(`/tr/w/${a}`);
  await expect(page.getByText("Alpha Analytics")).toHaveCount(0);
  const api = await page.request.get(`/api/v1/workspaces/${a}`);
  expect(api.status()).toBe(401);
  expect(counts(address)).toEqual({ workspaces: 2, memberships: 2, settings: 2, events: 4, reservations: 2 });
});

test("W3: a second user never discovers, opens, reads or replays the first user's workspace, even in the same browser", async ({ browser, page, context }, testInfo) => {
  await asClient(context, testInfo);
  const first = await activatedAccount(page, "en");
  await signIn(page, "en", first);
  await page.waitForURL(`${PORTAL}/en/onboarding`);
  const a = await createWorkspace(page, "en", "Private Alpha");

  const otherContext = await browser.newContext({ timezoneId: "Europe/Istanbul" });
  await asClient(otherContext, testInfo, "/second");
  const other = await otherContext.newPage();
  const second = await activatedAccount(other, "en");
  await signIn(other, "en", second);
  await other.waitForURL(`${PORTAL}/en/onboarding`); // nothing of the first user is discoverable

  const direct = await other.goto(`/en/w/${a}`); // a copied URL
  expect(direct?.status()).toBe(404);
  await expect(other.getByText("Private Alpha")).toHaveCount(0);
  expect((await other.request.get(`/api/v1/workspaces/${a}`)).status()).toBe(404);
  const listed = await (await other.request.get("/api/v1/workspaces")).json();
  expect(listed).toEqual({ items: [], nextCursor: null });

  // The same idempotency key and payload as the first user's creation is the second user's own, new operation.
  const csrf = (await (await other.request.get("/api/v1/auth/csrf")).json()).token as string;
  const key = `shared-key-${randomUUID()}`;
  const body = { name: "Private Alpha", billingCountry: "TR", locale: "en", timeZone: "Europe/Istanbul" };
  const headers = { "Idempotency-Key": key, "X-CSRF-Token": csrf, Origin: PORTAL };
  const firstCsrf = (await (await page.request.get("/api/v1/auth/csrf")).json()).token as string;
  const ofFirst = await page.request.post("/api/v1/workspaces", { data: body, headers: { ...headers, "X-CSRF-Token": firstCsrf } });
  expect(ofFirst.status()).toBe(201);
  const ofSecond = await other.request.post("/api/v1/workspaces", { data: body, headers });
  expect(ofSecond.status()).toBe(201);
  expect((await ofSecond.json()).id).not.toBe((await ofFirst.json()).id);
  await otherContext.close();

  // The same browser: the first user signs out and the second signs in; history never shows the first user's data.
  await page.goto(`/en/w/${a}`);
  await page.locator("[data-sign-out]").first().click();
  await page.waitForURL(`${PORTAL}/en/login?reason=signedOut`);
  await signIn(page, "en", second);
  await page.waitForURL(`${PORTAL}/en/workspaces`);
  // Only the second user's own entry (it has the same name, created above, and a different id).
  await expect(page.locator("[data-open-workspace]")).toHaveCount(1);
  await expect(page.locator(`[data-open-workspace="${a}"]`)).toHaveCount(0);
  const back = await page.goto(`/en/w/${a}`);
  expect(back?.status()).toBe(404);
  await expect(page.locator("[data-current-workspace]")).toHaveCount(0);
});

test("W4: a membership removed while a page is open: the next navigation and request are denied", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const address = await activatedAccount(page, "en");
  await signIn(page, "en", address);
  await page.waitForURL(`${PORTAL}/en/onboarding`);
  const a = await createWorkspace(page, "en", "Revoked Rooms");

  expect(fixture("remove-memberships", address)).toBe("1");
  expect((await page.request.get(`/api/v1/workspaces/${a}`)).status()).toBe(404);
  const reloaded = await page.reload();
  expect(reloaded?.status()).toBe(404);
  await expect(page.getByText("Revoked Rooms")).toHaveCount(0);
  await page.goto("/en/workspaces");
  await page.waitForURL(`${PORTAL}/en/onboarding`); // the directory is empty again
});

test("W5: a lost response is retried after a reload with the same key and creates one workspace; a double submit sends once", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const address = await activatedAccount(page, "en");
  await signIn(page, "en", address);
  await page.waitForURL(`${PORTAL}/en/onboarding`);

  // The API commits, but the browser never sees the answer (an ambiguous outcome).
  let keyOfFirst = "";
  await page.route("**/api/v1/workspaces", async (route) => {
    if (route.request().method() !== "POST") return route.continue();
    keyOfFirst = route.request().headers()["idempotency-key"] ?? "";
    await route.fetch();
    await route.abort("connectionreset");
  });
  await fillOnboarding(page, "en", "Lost Response Labs");
  await page.getByRole("button", { name: workspaces.en.onboarding.submit }).click();
  await expect(page.getByText(workspaces.en.onboarding.failure.ambiguousTitle)).toBeVisible();
  await expect(page.getByRole("link", { name: workspaces.en.onboarding.checkWorkspaces })).toBeVisible();
  await shot(page, testInfo, "en-onboarding-ambiguous");
  await page.unroute("**/api/v1/workspaces");
  expect(counts(address)).toMatchObject({ workspaces: 1, reservations: 1 });

  // Reload, the same values: the stored key is reused, the API replays, nothing new is created.
  await page.reload();
  let keyOfRetry = "";
  page.on("request", (request) => {
    if (request.method() === "POST" && new URL(request.url()).pathname === "/api/v1/workspaces") keyOfRetry = request.headers()["idempotency-key"] ?? "";
  });
  const first = await createWorkspace(page, "en", "Lost Response Labs");
  expect(keyOfRetry).toBe(keyOfFirst);
  expect(counts(address)).toEqual({ workspaces: 1, memberships: 1, settings: 1, events: 2, reservations: 1 });
  expect(await page.evaluate(() => sessionStorage.getItem("dr-workspace-create"))).toBeNull(); // cleared after success

  // A double submit sends one request.
  await page.goto("/en/onboarding");
  let posts = 0;
  page.on("request", (request) => {
    if (request.method() === "POST" && new URL(request.url()).pathname === "/api/v1/workspaces") posts++;
  });
  await fillOnboarding(page, "en", "Double Click Works");
  await page.getByRole("button", { name: workspaces.en.onboarding.submit }).dblclick();
  await page.waitForURL(new RegExp(`/en/w/${UUID}$`));
  expect(posts).toBe(1);
  expect(new URL(page.url()).pathname).not.toContain(first);
  expect(counts(address)).toMatchObject({ workspaces: 2, reservations: 2 });
});
