// Shared helpers of the real-stack Contacts journeys (C01-T02 contacts.spec.ts, C01-T03 contacts-verification.spec.ts).
// Synthetic example.test data only; invisible characters are built from code points, never written literally.
import { execFileSync } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";

import { expect, type BrowserContext, type Page, type TestInfo } from "@playwright/test";

import { auth } from "../lib/i18n/messages/auth.ts";
import { contacts } from "../lib/i18n/messages/contacts.ts";
import { workspaces } from "../lib/i18n/messages/workspaces.ts";
import { runAxe } from "../e2e/support.ts";

export const MAILPIT = process.env.DOCRELAY_E2E_MAILPIT_API ?? "";
export const FIXTURES = process.env.DOCRELAY_E2E_FIXTURES ?? "";
export const PASSPHRASE = "a long synthetic passphrase";
export const UUID = "[0-9a-f]{8}-[0-9a-f]{4}-7[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}";
export type Locale = "tr" | "en";
export const NEEDS_STACK = !MAILPIT || !FIXTURES || !process.env.DOCRELAY_API_ORIGIN;

/** Characters built from code points, so no invisible character is ever written literally in this file. */
export const RLO = String.fromCodePoint(0x202e);
export const ZWSP = String.fromCodePoint(0x200b);

export const fixture = (...args: string[]) => execFileSync("dotnet", [FIXTURES, ...args], { encoding: "utf8" }).trim();

/** A new client partition per run, so repeated local runs never share the per-address rate limits. */
export const RUN = randomUUID();

export async function asClient(context: BrowserContext, testInfo: TestInfo, salt = "") {
  const digest = createHash("sha256").update("c01-contacts/" + RUN + "/" + testInfo.titlePath.join("/") + salt).digest();
  await context.setExtraHTTPHeaders({ "X-Forwarded-Proto": "https", "X-Forwarded-For": `198.21.${digest[0]}.${digest[1]}` });
}

export async function deliveredLink(address: string): Promise<string> {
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

export async function activatedAccount(page: Page, locale: Locale): Promise<string> {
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

export async function signIn(page: Page, locale: Locale, address: string) {
  await page.goto(`/${locale}/login`);
  const copy = auth[locale].signIn;
  await page.getByRole("textbox", { name: copy.emailLabel }).fill(address);
  await page.getByRole("textbox", { name: copy.passwordLabel, exact: true }).fill(PASSPHRASE);
  await page.getByRole("button", { name: copy.submit }).click();
}

export async function select(page: Page, label: string, option: string) {
  await page.getByRole("combobox", { name: label }).click();
  await page.getByRole("option", { name: option, exact: true }).click();
}

/** A signed-in owner with one workspace; returns its id. */
export async function ownerWithWorkspace(page: Page, locale: Locale, name: string): Promise<{ address: string; workspaceId: string }> {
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

export async function shot(page: Page, testInfo: TestInfo, name: string) {
  await page.waitForFunction(() => document.getAnimations().every((a) => a.playState !== "running"));
  await page.screenshot({ path: testInfo.outputPath(`${name}.png`), fullPage: true });
  expect(await runAxe(page), `axe violations in ${name}`).toEqual([]);
}

/** One gateway call from the page itself (same origin, the page's cookies), with a fresh CSRF token. */
export async function gateway(page: Page, method: string, path: string, init: { body?: unknown; key?: string; ifMatch?: string } = {}) {
  return page.evaluate(
    async ({ method, path, init }) => {
      // One token per page, kept in memory like the portal's own client.
      const holder = window as unknown as { __c01t02Csrf?: string };
      holder.__c01t02Csrf ??= ((await (await fetch("/api/v1/auth/csrf", { credentials: "same-origin" })).json()) as { token: string }).token;
      const csrf = holder.__c01t02Csrf;
      // X-E2E-Direct marks the test's own requests for the test's request recorders; the gateway never forwards it.
      const headers: Record<string, string> = { "X-CSRF-Token": csrf, Accept: "application/json", "X-E2E-Direct": "1" };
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

export const key = () => `c01t02-${randomUUID()}`;

export async function openForm(page: Page, locale: Locale) {
  await page.locator("[data-add-contact]").click();
  await expect(page.getByRole("dialog", { name: contacts[locale].form.createTitle })).toBeVisible();
}

export async function fillContact(page: Page, locale: Locale, values: { type?: "person" | "organization"; name: string; email: string; contactLocale?: Locale; ref?: string }) {
  const f = contacts[locale].form;
  const dialog = page.getByRole("dialog");
  if (values.type) await dialog.getByRole("radio", { name: contacts[locale].types[values.type] }).check();
  await dialog.getByRole("textbox", { name: f.displayNameLabel, exact: true }).fill(values.name);
  await dialog.getByRole("textbox", { name: f.emailLabel, exact: true }).fill(values.email);
  if (values.contactLocale) await select(page, f.localeLabel, contacts[locale].locales[values.contactLocale]);
  if (values.ref !== undefined) await dialog.getByRole("textbox", { name: f.externalRefLabel }).fill(values.ref);
}

export async function submitForm(page: Page) {
  await page.locator("[data-contact-submit]").click();
}

export const noOverflow = (page: Page) => page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth);

