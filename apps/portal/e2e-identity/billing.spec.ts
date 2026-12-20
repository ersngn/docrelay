// B01-T03 BUS-18 Billing & usage and the workspace home usage card (design §5.9, OD-B01-8; UI-1..UI-5) against the real
// API, PostgreSQL and the Worker that provisions the trial (the identity-e2e stack). Read only: no checkout, price or plan
// choice exists. Every screenshot runs axe through shot(). Synthetic data only.
import { expect, test, type Browser, type Page, type TestInfo } from "@playwright/test";

import { billing } from "../lib/i18n/messages/billing.ts";
import { shell } from "../lib/i18n/messages/shell.ts";
import { NEEDS_STACK, activatedAccount, asClient, fixture, gateway, noOverflow, ownerWithWorkspace, shot, signIn, type Locale } from "./contacts-support.ts";

test.skip(NEEDS_STACK, "needs the identity-e2e job's API, Worker, Mailpit and fixtures tool");
test.use({ timezoneId: "Europe/Istanbul" });

const billingPath = (locale: Locale, workspaceId: string) => `/${locale}/w/${workspaceId}/billing`;

/** The Worker provisions the trial asynchronously (W01's event → billing.trial-provisioning): reload until it shows. */
async function provisioned(page: Page, path: string, ready: string) {
  await expect(async () => {
    await page.goto(path);
    await expect(page.locator(ready)).toBeVisible({ timeout: 1_000 });
  }).toPass({ timeout: 60_000, intervals: [500, 1_000, 2_000] });
}

async function member(browser: Browser, testInfo: TestInfo, workspaceId: string, role: "admin" | "member" | "viewer", locale: Locale) {
  const context = await browser.newContext({ timezoneId: "Europe/Istanbul" });
  await asClient(context, testInfo, role);
  const page = await context.newPage();
  const address = await activatedAccount(page, locale);
  expect(fixture("add-member", address, workspaceId, role)).toBe("1");
  await signIn(page, locale, address);
  await page.waitForURL(new RegExp(`/${locale}/(w/|workspaces)`));
  return { context, page };
}

for (const locale of ["tr", "en"] as const) {
  test(`BL1 [${locale}] an owner sees the trial and the three meters on the home card and on BUS-18; no checkout; fits a phone`, async ({ page, context }, testInfo) => {
    await asClient(context, testInfo);
    const t = billing[locale];
    const { workspaceId } = await ownerWithWorkspace(page, locale, locale === "tr" ? "Kota Atölyesi" : "Quota Studio");

    // UI-5: the home usage card, once the trial is provisioned.
    await provisioned(page, `/${locale}/w/${workspaceId}`, "[data-usage-card-status=trialing]");
    const card = page.locator("[data-usage-card]");
    await expect(card.getByRole("heading", { level: 2, name: t.card.heading })).toBeVisible();
    await expect(card.locator("[data-usage-card-status]")).toContainText(t.card.trialEnds.split("{date}")[0]!.trim());
    await expect(card.getByRole("meter")).toHaveCount(3);
    await shot(page, testInfo, `${locale}-home-usage-card`);

    // UI-1: BUS-18 through the navigation entry and the card's link.
    await expect(page.getByRole("link", { name: shell[locale].nav.billing, exact: true })).toBeVisible();
    await card.getByRole("link", { name: t.card.link }).click();
    await page.waitForURL(new RegExp(`${billingPath(locale, workspaceId)}$`));
    await expect(page.getByRole("heading", { level: 1, name: t.heading })).toBeVisible();
    // One current navigation entry: Billing & usage, not also Home (the workspace root is not a prefix match).
    await expect(page.locator("a[aria-current=page]")).toHaveCount(1);
    await expect(page.locator("a[aria-current=page]")).toHaveAccessibleName(shell[locale].nav.billing);
    await expect(page.locator("[data-billing-status-label]")).toHaveText(t.plan.statuses.trialing);
    await expect(page.locator("[data-billing-period-end] time")).toHaveAttribute("datetime", /^\d{4}-\d{2}-\d{2}T/);
    await expect(page.locator("[data-billing-period-end]")).toContainText("GMT+3"); // in the workspace time zone, with the zone shown
    const meters = page.locator("[data-billing-section=usage]").getByRole("meter");
    await expect(meters).toHaveCount(3);
    const names = [t.usage.dimensions.seats, t.usage.dimensions.active_collections, t.usage.dimensions.storage_bytes];
    for (const [index, name] of names.entries()) {
      await expect(meters.nth(index)).toHaveAccessibleName(name);
    }
    // The owner holds one of three seats (provisioning commits it); nothing else is used.
    const seats = t.usage.value.replace("{used}", "1").replace("{limit}", "3");
    await expect(page.locator("[data-usage-dimension=seats] [data-usage-value]")).toHaveText(seats);
    await expect(meters.nth(0)).toHaveAttribute("aria-valuetext", seats);
    await expect(meters.nth(0)).toHaveAttribute("aria-valuenow", "1");
    await expect(meters.nth(0)).toHaveAttribute("aria-valuemax", "3");
    await expect(page.locator("[data-usage-over=true]")).toHaveCount(0);
    await expect(page.locator("[data-billing-pricing]")).toHaveText(t.pricing.body);
    // No checkout, plan choice or payment control anywhere in the page content.
    await expect(page.locator("main button, main form, main input")).toHaveCount(0);
    await expect(page.locator("main a[href*='checkout'], main a[href*='portal-session']")).toHaveCount(0);
    await shot(page, testInfo, `${locale}-billing-trial`);
    await page.evaluate(() => document.documentElement.setAttribute("data-theme", "dark")); // tokens switch on <html data-theme>
    await shot(page, testInfo, `${locale}-billing-trial-dark`);
    await page.evaluate(() => document.documentElement.removeAttribute("data-theme"));

    await page.setViewportSize({ width: 320, height: 800 });
    await page.reload();
    await expect(page.locator("[data-billing-state=ready]")).toBeVisible();
    expect(await noOverflow(page), "no horizontal overflow at 320 px").toBe(true);
    await shot(page, testInfo, `${locale}-billing-320`);
  });
}

test("BL2 [en] billing reads are server-side only; an ended trial shows the expired state on BUS-18 and the card", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const t = billing.en;
  const { address, workspaceId } = await ownerWithWorkspace(page, "en", "Expiry Studio");
  await provisioned(page, billingPath("en", workspaceId), "[data-billing-status=trialing]");
  const usage = await gateway(page, "GET", `/api/v1/workspaces/${workspaceId}/billing/usage`);
  expect(usage.status).toBe(404); // the browser gateway does not forward billing reads: they are server-side only

  expect(fixture("end-trial", address)).toBe("1");
  await page.reload();
  await expect(page.locator("[data-billing-status=expired]")).toBeVisible();
  await expect(page.locator("[data-billing-expired]")).toContainText(t.plan.expiredTitle);
  await expect(page.locator("[data-billing-status-label]")).toHaveText(t.plan.statuses.expired);
  await expect(page.locator("[data-billing-section=usage]").getByRole("meter")).toHaveCount(3); // usage stays visible
  await shot(page, testInfo, "en-billing-expired");
  await page.goto(`/en/w/${workspaceId}`);
  await expect(page.locator("[data-usage-card-status=expired]")).toHaveText(t.card.expired);
});

test("BL3 [tr] an admin sees billing; a member and a viewer have no entry, no card and the not-found page (the API answers them 403: AZ-1)", async ({ page, context, browser }, testInfo) => {
  await asClient(context, testInfo, "owner");
  const { workspaceId } = await ownerWithWorkspace(page, "tr", "Rol Atölyesi");
  await provisioned(page, `/tr/w/${workspaceId}`, "[data-usage-card-status=trialing]");

  const admin = await member(browser, testInfo, workspaceId, "admin", "tr");
  await admin.page.goto(`/tr/w/${workspaceId}`);
  await expect(admin.page.locator("[data-usage-card]")).toBeVisible();
  await admin.page.getByRole("link", { name: shell.tr.nav.billing, exact: true }).click();
  await expect(admin.page.locator("[data-billing-status=trialing]")).toBeVisible();
  await admin.context.close();

  for (const role of ["member", "viewer"] as const) {
    const other = await member(browser, testInfo, workspaceId, role, "tr");
    await other.page.goto(`/tr/w/${workspaceId}`);
    await expect(other.page.getByRole("link", { name: shell.tr.nav.contacts })).toBeVisible(); // positive control: the nav rendered
    await expect(other.page.getByRole("link", { name: shell.tr.nav.billing, exact: true })).toHaveCount(0);
    await expect(other.page.locator("[data-usage-card]")).toHaveCount(0);
    const response = await other.page.goto(billingPath("tr", workspaceId));
    expect(response?.status()).toBe(404);
    await expect(other.page.locator("[data-billing-page]")).toHaveCount(0);
    if (role === "member") await shot(other.page, testInfo, "tr-billing-member-not-found");
    await other.context.close();
  }
});

test("BL4 [en] the over-limit, unavailable and not-set-up states through the real page and card (fixture states, never zero usage)", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const t = billing.en;
  const { address, workspaceId } = await ownerWithWorkspace(page, "en", "States Studio");
  await provisioned(page, billingPath("en", workspaceId), "[data-billing-status=trialing]");

  // Storage at the existing-delivery bound (limit + 10 %): said in text, the bar is full; the other meters are not over.
  expect(fixture("storage-over-limit", address)).toBe("1");
  await page.reload();
  const storage = page.locator("[data-usage-dimension=storage_bytes]");
  await expect(storage).toHaveAttribute("data-usage-over", "true");
  await expect(storage.locator("[data-usage-over-label]")).toHaveText(t.usage.overLimit);
  await expect(storage.locator("[data-usage-value]")).toHaveText(t.usage.value.replace("{used}", "27.5 GB").replace("{limit}", "25 GB"));
  await expect(storage.getByRole("meter")).toHaveAttribute("aria-valuetext", `${t.usage.value.replace("{used}", "27.5 GB").replace("{limit}", "25 GB")}, ${t.usage.overLimit}`);
  await expect(page.locator("[data-usage-over=true]")).toHaveCount(1);
  await shot(page, testInfo, "en-billing-over-limit");

  // A subscription without usage is inconsistent: unavailable on both, never zero usage.
  expect(Number(fixture("drop-usage", address))).toBeGreaterThan(0);
  await page.reload();
  await expect(page.locator("[data-billing-state=unavailable]")).toContainText(t.unavailable.title);
  await expect(page.getByRole("meter")).toHaveCount(0);
  await shot(page, testInfo, "en-billing-unavailable");
  await page.goto(`/en/w/${workspaceId}`);
  await expect(page.locator("[data-usage-card-state=unavailable]")).toHaveText(t.card.unavailable);
  await expect(page.getByRole("meter")).toHaveCount(0);

  // No billing rows at all: not set up yet, on both.
  expect(fixture("unprovision", address)).toBe("1");
  await page.reload();
  await expect(page.locator("[data-usage-card-state=unprovisioned]")).toHaveText(t.card.unprovisioned);
  await page.goto(billingPath("en", workspaceId));
  await expect(page.locator("[data-billing-state=unprovisioned]")).toContainText(t.unprovisioned.title);
  await expect(page.getByRole("meter")).toHaveCount(0);
  await shot(page, testInfo, "en-billing-unprovisioned");
});
