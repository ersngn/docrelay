// I01-T02: registration and account completion against the real Identity API and PostgreSQL. Nothing is stubbed:
// the browser talks to the portal, the portal forwards to the API, and the API writes the database. Verification
// links are read with the test-only fixtures tool (tests/DocRelay.PortalE2E.Fixtures), the way the email relay
// will read them (I01-T04); no email is sent, and no production endpoint exposes a token. Synthetic data only.
import { execFileSync } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";

import { expect, test, type Page, type TestInfo } from "@playwright/test";

import { auth } from "../lib/i18n/messages/auth.ts";

const FIXTURES = process.env.DOCRELAY_E2E_FIXTURES ?? "";
const PASSPHRASE = "a long synthetic passphrase";
type Locale = "tr" | "en";

test.skip(!FIXTURES || !process.env.DOCRELAY_API_ORIGIN, "needs the identity-e2e job's API, database and fixtures tool");

function fixture(command: "latest-token" | "message-count" | "expired-token" | "account", email: string): string {
  return execFileSync("dotnet", [FIXTURES, command, email], { encoding: "utf8" }).trim();
}

type Account = { exists: boolean; confirmed?: boolean; hasPassword?: boolean; displayName?: string | null; consents?: string[] };
const account = (email: string) => JSON.parse(fixture("account", email)) as Account;
const newEmail = () => `e2e-${randomUUID()}@example.test`;

/**
 * Every test is its own client: the edge in front of the portal is played by the browser, which sends the scheme
 * (the API requires HTTPS) and a client address of its own, so the API's per-address rate limits never mix tests.
 */
async function asClient(page: Page, testInfo: TestInfo) {
  const digest = createHash("sha256").update(testInfo.titlePath.join("/")).digest();
  await page.setExtraHTTPHeaders({ "X-Forwarded-Proto": "https", "X-Forwarded-For": `198.18.${digest[0]}.${digest[1]}` });
}

async function register(page: Page, email: string, locale: Locale = "en") {
  await page.goto(`/${locale}/signup`);
  await page.getByRole("textbox", { name: auth[locale].signup.emailLabel }).fill(email);
  await page.getByRole("button", { name: auth[locale].signup.submit }).click();
  await expect(page.getByRole("heading", { level: 1, name: auth[locale].acknowledgement.title })).toBeVisible();
  return page.getByRole("status").first().innerText();
}

async function complete(page: Page, token: string, locale: Locale = "en", { marketing = false, passphrase = PASSPHRASE } = {}) {
  const copy = auth[locale].completion;
  await page.goto(`/${locale}/verify-email#token=${token}`);
  await page.getByRole("textbox", { name: copy.displayNameLabel }).fill("Synthetic Owner");
  await page.getByRole("textbox", { name: copy.passwordLabel, exact: true }).fill(passphrase);
  await page.getByRole("checkbox", { name: new RegExp(copy.termsLink) }).check();
  if (marketing) await page.getByRole("checkbox", { name: copy.marketingLabel }).check();
  await page.getByRole("button", { name: copy.submit }).click();
}

const linkRejected = (page: Page, locale: Locale = "en") => expect(page.getByRole("heading", { level: 1, name: auth[locale].link.invalidTitle })).toBeVisible();

test("register, open the link and complete the account: the database holds a confirmed account with its consent records, and nobody is signed in", async ({ page }, testInfo) => {
  await asClient(page, testInfo);
  const email = newEmail();
  await register(page, email);
  expect(account(email)).toMatchObject({ exists: true, confirmed: false, hasPassword: false, displayName: null, consents: [] });

  const token = fixture("latest-token", email);
  const calls: string[] = [];
  page.on("request", (request) => {
    if (request.url().includes("/api/")) calls.push(`${request.method()} ${new URL(request.url()).pathname}`);
  });
  await page.goto(`/en/verify-email#token=${token}`);
  await expect(page.getByRole("heading", { level: 1, name: auth.en.completion.title })).toBeVisible();
  expect(calls, "opening the link sends nothing").toEqual([]);
  expect(account(email)).toMatchObject({ confirmed: false });

  await complete(page, token, "en", { marketing: true });
  await expect(page.getByRole("heading", { level: 1, name: auth.en.activated.title })).toBeVisible();
  expect(calls).toEqual(["GET /api/v1/auth/csrf", "POST /api/v1/auth/email/verify"]);
  expect(account(email)).toEqual({
    exists: true,
    confirmed: true,
    hasPassword: true,
    displayName: "Synthetic Owner",
    consents: ["terms|synthetic-terms-1|accepted|en", "marketing|synthetic-marketing-1|granted|en"],
  });
  // The API's CSRF cookie is the only cookie: activation creates no session.
  expect((await page.context().cookies()).map((c) => c.name)).toEqual(["__Host-dr-csrf"]);
});

test("Turkish: the record carries the page's language, and declined marketing consent records nothing", async ({ page }, testInfo) => {
  await asClient(page, testInfo);
  const email = newEmail();
  await register(page, email, "tr");
  await complete(page, fixture("latest-token", email), "tr");
  await expect(page.getByRole("heading", { level: 1, name: auth.tr.activated.title })).toBeVisible();
  expect(account(email).consents).toEqual(["terms|synthetic-terms-1|accepted|tr"]);
});

test("a new, a pending and a confirmed address get the same acknowledgement, and a pending one gets no second link while the first is valid", async ({ page }, testInfo) => {
  await asClient(page, testInfo);
  const email = newEmail();
  const first = await register(page, email);
  const pending = await register(page, email);
  expect(fixture("message-count", email)).toBe("1");
  await complete(page, fixture("latest-token", email));
  await expect(page.getByRole("heading", { level: 1, name: auth.en.activated.title })).toBeVisible();
  const confirmed = await register(page, email);
  const unknown = (await register(page, newEmail())).replace(/e2e-[^\s,]+@example\.test/, email);
  expect(new Set([first, pending, confirmed, unknown]).size).toBe(1);
  expect(fixture("message-count", email)).toBe("1");
});

test("an invalid link and a used link each get the one safe state", async ({ page }, testInfo) => {
  await asClient(page, testInfo);
  await complete(page, "kX9-synthetic-invalid-token-000000000000000000000000000000000000");
  await linkRejected(page);

  const email = newEmail();
  await register(page, email);
  const token = fixture("latest-token", email);
  await complete(page, token);
  await expect(page.getByRole("heading", { level: 1, name: auth.en.activated.title })).toBeVisible();
  await complete(page, token);
  await linkRejected(page);
  expect(account(email)).toMatchObject({ confirmed: true, consents: ["terms|synthetic-terms-1|accepted|en"] });
});

test("an expired link gets the same safe state, and a new link requested from it completes the account", async ({ page }, testInfo) => {
  await asClient(page, testInfo);
  const email = newEmail();
  await register(page, email);
  const expired = fixture("expired-token", email);
  await complete(page, expired);
  await linkRejected(page);
  expect(account(email)).toMatchObject({ confirmed: false, consents: [] });

  await page.getByRole("textbox", { name: auth.en.link.resendEmailLabel }).fill(email);
  await page.getByRole("button", { name: auth.en.link.resendSubmit }).click();
  await expect(page.getByRole("status").filter({ hasText: auth.en.acknowledgement.resent })).toBeVisible();
  const renewed = fixture("latest-token", email);
  expect(renewed).not.toBe(expired);
  await complete(page, renewed);
  await expect(page.getByRole("heading", { level: 1, name: auth.en.activated.title })).toBeVisible();
  expect(account(email)).toMatchObject({ confirmed: true });
});

test("a password the rules refuse is stopped in the browser, and the link still completes the account", async ({ page }, testInfo) => {
  await asClient(page, testInfo);
  const email = newEmail();
  await register(page, email);
  const token = fixture("latest-token", email);
  const verifyCalls: string[] = [];
  page.on("request", (request) => {
    if (request.url().endsWith("/api/v1/auth/email/verify")) verifyCalls.push(request.method());
  });
  await complete(page, token, "en", { passphrase: "too short" });
  await expect(page.getByText(auth.en.fieldError.passwordTooShort)).toBeVisible();
  expect(verifyCalls).toEqual([]);
  expect(account(email)).toMatchObject({ confirmed: false });

  await page.getByRole("textbox", { name: auth.en.completion.passwordLabel, exact: true }).fill(PASSPHRASE);
  await page.getByRole("button", { name: auth.en.completion.submit }).click();
  await expect(page.getByRole("heading", { level: 1, name: auth.en.activated.title })).toBeVisible();
});

test("after the interval a new link is queued, and the newest link completes the account", async ({ page }, testInfo) => {
  await asClient(page, testInfo);
  await page.clock.install();
  const email = newEmail();
  await register(page, email);
  // The API's reissue interval is one second in this environment; the page's own wait is fast-forwarded.
  await new Promise((resolve) => setTimeout(resolve, 1_500));
  await page.clock.runFor(61_000);
  await page.getByRole("button", { name: auth.en.acknowledgement.resend }).click();
  await expect(page.getByRole("status").filter({ hasText: auth.en.acknowledgement.resent })).toBeVisible();
  expect(fixture("message-count", email)).toBe("2");
  await complete(page, fixture("latest-token", email));
  await expect(page.getByRole("heading", { level: 1, name: auth.en.activated.title })).toBeVisible();
});

test("switching language on the completion page keeps the link, and the record carries the new language", async ({ page }, testInfo) => {
  await asClient(page, testInfo);
  const email = newEmail();
  await register(page, email);
  await page.goto(`/en/verify-email#token=${fixture("latest-token", email)}`);
  await page.getByRole("button", { name: "Türkçe" }).click();
  await page.waitForURL("**/tr/verify-email");
  const copy = auth.tr.completion;
  await page.getByRole("textbox", { name: copy.displayNameLabel }).fill("Synthetic Owner");
  await page.getByRole("textbox", { name: copy.passwordLabel, exact: true }).fill(PASSPHRASE);
  await page.getByRole("checkbox", { name: new RegExp(copy.termsLink) }).check();
  await page.getByRole("button", { name: copy.submit }).click();
  await expect(page.getByRole("heading", { level: 1, name: auth.tr.activated.title })).toBeVisible();
  expect(account(email).consents).toEqual(["terms|synthetic-terms-1|accepted|tr"]);
});

test("the sixth registration from one client within the window is rate limited, with a time to wait", async ({ page }, testInfo) => {
  await asClient(page, testInfo);
  for (let attempt = 0; attempt < 5; attempt++) await register(page, newEmail());
  await page.goto("/en/signup");
  await page.getByRole("textbox", { name: auth.en.signup.emailLabel }).fill(newEmail());
  await page.getByRole("button", { name: auth.en.signup.submit }).click();
  const alert = page.getByRole("main").getByRole("alert");
  await expect(alert).toContainText(auth.en.formError.title);
  await expect(alert).toContainText(/Too many attempts\. Try again (in about \d+ minutes|in \d+ seconds|later)\./);
});
