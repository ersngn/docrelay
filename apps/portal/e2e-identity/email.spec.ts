// I01-T04: registration → the Worker's email relay → SMTP (Mailpit, development and tests only) → the link taken from
// the received email → account completion. Nothing here reads a token from the database: the only way to the link is
// the delivered message (stopping the Worker makes these tests fail — the negative control). Synthetic data only;
// Mailpit relays nothing.
import { randomUUID, createHash } from "node:crypto";

import { expect, test, type Page, type TestInfo } from "@playwright/test";

import { auth } from "../lib/i18n/messages/auth.ts";

const MAILPIT = process.env.DOCRELAY_E2E_MAILPIT_API ?? "";
const PORTAL = "http://127.0.0.1:3202";
const PASSPHRASE = "a long synthetic passphrase";
type Locale = "tr" | "en";

test.skip(!MAILPIT || !process.env.DOCRELAY_API_ORIGIN, "needs the identity-e2e job's API, Worker and Mailpit");

type Summary = { ID: string; MessageID: string; Subject: string; To: { Address: string }[] };

async function messagesFor(email: string): Promise<Summary[]> {
  const response = await fetch(`${MAILPIT}/api/v1/search?query=${encodeURIComponent(`to:"${email}"`)}`);
  expect(response.ok).toBe(true);
  return ((await response.json()) as { messages: Summary[] }).messages;
}

/** Waits for the address's n-th email (the relay polls every few seconds) and returns its text body and summary. */
async function email(addressee: string, count = 1): Promise<{ summary: Summary; text: string; html: string }> {
  let found: Summary[] = [];
  await expect
    .poll(async () => (found = await messagesFor(addressee)).length, { timeout: 60_000, intervals: [500, 1_000, 2_000] })
    .toBeGreaterThanOrEqual(count);
  const newest = found[0];
  if (!newest) throw new Error("no email arrived");
  const body = (await (await fetch(`${MAILPIT}/api/v1/message/${newest.ID}`)).json()) as { Text: string; HTML: string };
  return { summary: newest, text: body.Text, html: body.HTML };
}

function linkIn(text: string, locale: Locale): string {
  const match = text.match(/https?:\/\/\S+\/verify-email#token=[A-Za-z0-9_-]+/);
  expect(match, "the email carries a verification link").not.toBeNull();
  const link = new URL(match![0]);
  expect(link.origin).toBe(PORTAL); // the configured origin, never a request's host
  expect(link.pathname).toBe(`/${locale}/verify-email`);
  expect(link.search).toBe("");
  return match![0];
}

async function asClient(page: Page, testInfo: TestInfo) {
  const digest = createHash("sha256").update("email/" + testInfo.titlePath.join("/")).digest();
  await page.setExtraHTTPHeaders({ "X-Forwarded-Proto": "https", "X-Forwarded-For": `198.19.${digest[0]}.${digest[1]}` });
}

async function register(page: Page, address: string, locale: Locale) {
  await page.goto(`/${locale}/signup`);
  await page.getByRole("textbox", { name: auth[locale].signup.emailLabel }).fill(address);
  await page.getByRole("button", { name: auth[locale].signup.submit }).click();
  await expect(page.getByRole("heading", { level: 1, name: auth[locale].acknowledgement.title })).toBeVisible();
}

async function complete(page: Page, link: string, locale: Locale) {
  const copy = auth[locale].completion;
  await page.goto(link);
  await page.getByRole("textbox", { name: copy.displayNameLabel }).fill("Synthetic Owner");
  await page.getByRole("textbox", { name: copy.passwordLabel, exact: true }).fill(PASSPHRASE);
  await page.getByRole("checkbox", { name: new RegExp(copy.termsLink) }).check();
  await page.getByRole("button", { name: copy.submit }).click();
}

const subjects: Record<Locale, string> = {
  en: "Confirm your email address for DocRelay",
  tr: "DocRelay için e-posta adresinizi doğrulayın",
};

for (const locale of ["en", "tr"] as const) {
  test(`E1 ${locale}: the link from the delivered email completes the account and signs nobody in`, async ({ page }, testInfo) => {
    await asClient(page, testInfo);
    const address = `e2e-mail-${randomUUID()}@example.test`;
    await register(page, address, locale);

    const { summary, text, html } = await email(address);
    expect(summary.Subject).toBe(subjects[locale]);
    expect(summary.To.map((to) => to.Address)).toEqual([address]);
    expect(summary.MessageID).toMatch(/^[0-9a-f-]{36}@/);
    const link = linkIn(text, locale);
    expect(html).toContain(`href="${link}"`);

    await complete(page, link, locale);
    await expect(page.getByRole("heading", { level: 1, name: auth[locale].activated.title })).toBeVisible();
    expect((await page.context().cookies()).map((c) => c.name)).toEqual(["__Host-dr-csrf"]);
    expect(await messagesFor(address)).toHaveLength(1); // delivered once
  });
}

test("E2: after a resend the newest emailed link works and the older one, or a used one, gets the one safe state", async ({ page }, testInfo) => {
  await asClient(page, testInfo);
  await page.clock.install();
  const address = `e2e-mail-${randomUUID()}@example.test`;
  await register(page, address, "en");
  const first = linkIn((await email(address, 1)).text, "en");

  // The API's reissue interval is one second in this environment; the page's own wait is fast-forwarded.
  await new Promise((resolve) => setTimeout(resolve, 1_500));
  await page.clock.runFor(61_000);
  await page.getByRole("button", { name: auth.en.acknowledgement.resend }).click();
  await expect(page.getByRole("status").filter({ hasText: auth.en.acknowledgement.resent })).toBeVisible();
  const second = linkIn((await email(address, 2)).text, "en");
  expect(second).not.toBe(first);

  await complete(page, first, "en");
  await expect(page.getByRole("heading", { level: 1, name: auth.en.link.invalidTitle })).toBeVisible();
  await complete(page, second, "en");
  await expect(page.getByRole("heading", { level: 1, name: auth.en.activated.title })).toBeVisible();
  await complete(page, second, "en");
  await expect(page.getByRole("heading", { level: 1, name: auth.en.link.invalidTitle })).toBeVisible();
});
