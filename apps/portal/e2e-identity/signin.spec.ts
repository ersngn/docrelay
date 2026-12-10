// I02: the whole business journey against the real Identity API, PostgreSQL, the Worker and Mailpit — registration →
// the delivered email's link → activation → sign-in → the session on business routes → sign-out → the old cookie
// rejected — in TR and EN, plus the refusals, remember-me, two tabs, returnTo and CSRF. The link is only ever taken
// from the delivered email (no token is read from the database). Cookie and token values are never logged or
// printed: they are compared in memory only. Synthetic data only.
import { createHash, randomUUID } from "node:crypto";

import { expect, test, type BrowserContext, type Page, type TestInfo } from "@playwright/test";

import { access } from "../lib/i18n/messages/access.ts";
import { auth } from "../lib/i18n/messages/auth.ts";
import { errors } from "../lib/i18n/messages/errors.ts";

const MAILPIT = process.env.DOCRELAY_E2E_MAILPIT_API ?? "";
const PORTAL = "http://127.0.0.1:3202";
const PASSPHRASE = "a long synthetic passphrase";
const SESSION_COOKIE = "__Host-dr-business";
const WS = "0f8fad5b-d9cb-469f-a165-70867728950e";
type Locale = "tr" | "en";

test.skip(!MAILPIT || !process.env.DOCRELAY_API_ORIGIN, "needs the identity-e2e job's API, Worker and Mailpit");

/** One client address per test (the edge's X-Forwarded-For), so per-client limits never couple tests. */
async function asClient(context: BrowserContext, testInfo: TestInfo) {
  const digest = createHash("sha256").update("signin/" + testInfo.titlePath.join("/")).digest();
  await context.setExtraHTTPHeaders({ "X-Forwarded-Proto": "https", "X-Forwarded-For": `198.18.${digest[0]}.${digest[1]}` });
}

async function verificationLink(address: string): Promise<string> {
  let id = "";
  await expect
    .poll(
      async () => {
        const response = await fetch(`${MAILPIT}/api/v1/search?query=${encodeURIComponent(`to:"${address}"`)}`);
        const messages = ((await response.json()) as { messages: { ID: string }[] }).messages;
        return (id = messages[0]?.ID ?? "");
      },
      { timeout: 60_000, intervals: [500, 1_000, 2_000] },
    )
    .not.toBe("");
  const text = ((await (await fetch(`${MAILPIT}/api/v1/message/${id}`)).json()) as { Text: string }).Text;
  const match = text.match(/https?:\/\/\S+\/verify-email#token=[A-Za-z0-9_-]+/);
  expect(match, "the email carries a verification link").not.toBeNull();
  return match![0];
}

/** Registration and activation through the UI and the delivered email; returns the address. */
async function activatedAccount(page: Page, locale: Locale): Promise<string> {
  const address = `e2e-signin-${randomUUID()}@example.test`;
  await page.goto(`/${locale}/signup`);
  await page.getByRole("textbox", { name: auth[locale].signup.emailLabel }).fill(address);
  await page.getByRole("button", { name: auth[locale].signup.submit }).click();
  await expect(page.getByRole("heading", { level: 1, name: auth[locale].acknowledgement.title })).toBeVisible();
  const completion = auth[locale].completion;
  await page.goto(await verificationLink(address));
  await page.getByRole("textbox", { name: completion.displayNameLabel }).fill("Synthetic Owner");
  await page.getByRole("textbox", { name: completion.passwordLabel, exact: true }).fill(PASSPHRASE);
  await page.getByRole("checkbox", { name: new RegExp(completion.termsLink) }).check();
  await page.getByRole("button", { name: completion.submit }).click();
  await expect(page.getByRole("heading", { level: 1, name: auth[locale].activated.title })).toBeVisible();
  return address;
}

async function signIn(page: Page, locale: Locale, address: string, { passphrase = PASSPHRASE, remember = false } = {}) {
  const copy = auth[locale].signIn;
  await page.getByRole("textbox", { name: copy.emailLabel }).fill(address);
  await page.getByRole("textbox", { name: copy.passwordLabel, exact: true }).fill(passphrase);
  if (remember) await page.getByRole("checkbox", { name: copy.rememberMe }).check();
  const answered = page.waitForResponse((r) => r.request().method() === "POST" && new URL(r.url()).pathname === "/api/v1/auth/session");
  await page.getByRole("button", { name: copy.submit }).click();
  return (await answered).status();
}

const sessionCookie = async (context: BrowserContext) => (await context.cookies()).find((c) => c.name === SESSION_COOKIE);
const errorBanner = (page: Page) => page.locator("[role=alert][data-tone=error]");

for (const locale of ["tr", "en"] as const) {
  test(`J1 ${locale}: register → email → activate → sign in → session → sign out → the old cookie is rejected`, async ({ page, context }, testInfo) => {
    await asClient(context, testInfo);
    const address = await activatedAccount(page, locale);

    // The activation page links to sign-in.
    await page.getByRole("link", { name: auth[locale].activated.signIn }).click();
    await expect(page).toHaveURL(`${PORTAL}/${locale}/login`);
    await signIn(page, locale, address);

    // Signed in: a new user has no workspace yet, so the list sends them on to onboarding (W01 D-12); the entry page says
    // they are signed in. The cookie is a host-only, HttpOnly, Secure, Lax session cookie.
    await page.waitForURL(`${PORTAL}/${locale}/onboarding`);
    await page.goto(`/${locale}`);
    await expect(page.locator("[data-entry-state=signed-in]")).toBeVisible();
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(access[locale].entry.signedInTitle);
    const cookie = await sessionCookie(context);
    expect(cookie, "the session cookie is set").toBeDefined();
    expect({ httpOnly: cookie!.httpOnly, secure: cookie!.secure, sameSite: cookie!.sameSite, path: cookie!.path, expires: cookie!.expires }).toEqual({
      httpOnly: true, secure: true, sameSite: "Lax", path: "/", expires: -1,
    });
    expect(cookie!.domain).toBe("127.0.0.1"); // host-only (__Host- prefix)
    expect(await page.evaluate(() => document.cookie)).not.toContain(SESSION_COOKIE); // never readable by the page
    expect(await page.evaluate(() => [localStorage.length, sessionStorage.length])).toEqual([0, 0]);
    expect(page.url()).not.toContain("example.test");

    // The session is authentication only: a workspace needs a current membership (W01), so an unknown or foreign one is
    // the non-disclosing 404 — not a redirect to sign-in and never workspace data.
    const foreign = await page.goto(`/${locale}/w/${WS}`);
    expect(foreign?.status()).toBe(404);
    await expect(page.locator("[data-current-workspace]")).toHaveCount(0);
    expect(new URL(page.url()).pathname).toBe(`/${locale}/w/${WS}`);

    // Sign out from the entry page.
    await page.goto(`/${locale}`);
    await page.getByRole("button", { name: access[locale].entry.signOut }).click();
    await page.waitForURL(`${PORTAL}/${locale}/login?reason=signedOut`);
    await expect(page.getByRole("status").filter({ hasText: auth[locale].signIn.signedOut })).toBeVisible();
    expect(await sessionCookie(context)).toBeUndefined();

    // Replay: the revoked cookie, put back, is refused by the API and sends business routes to sign-in as expired.
    await context.addCookies([{ ...cookie! }]);
    const state = await page.request.get(`/api/v1/auth/session`);
    expect(state.status()).toBe(401);
    await page.goto(`/${locale}/w/${WS}`);
    await page.waitForURL((url) => url.pathname === `/${locale}/login`);
    expect(new URL(page.url()).searchParams.get("reason")).toBe("expired");
    expect(new URL(page.url()).searchParams.get("returnTo")).toBe(`/${locale}/w/${WS}`);
    await expect(page.getByText(auth[locale].signIn.sessionEnded)).toBeVisible();
  });
}

test("J2: unknown address, wrong password and an account that is not activated get the same single answer", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const address = await activatedAccount(page, "en");
  const pending = `e2e-signin-${randomUUID()}@example.test`;
  await page.goto("/en/signup");
  await page.getByRole("textbox", { name: auth.en.signup.emailLabel }).fill(pending);
  await page.getByRole("button", { name: auth.en.signup.submit }).click();
  await expect(page.getByRole("heading", { level: 1, name: auth.en.acknowledgement.title })).toBeVisible();

  for (const [who, passphrase] of [[address, "a wrong synthetic passphrase"], [`e2e-unknown-${randomUUID()}@example.test`, PASSPHRASE], [pending, PASSPHRASE]] as const) {
    await page.goto("/en/login");
    await signIn(page, "en", who, { passphrase });
    await expect(errorBanner(page)).toContainText(auth.en.signIn.invalidCredentials);
    expect(await sessionCookie(context)).toBeUndefined();
  }
});

test("J3: remember me makes the cookie persistent until the absolute lifetime (8 hours), never longer", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const address = await activatedAccount(page, "en");
  await page.goto("/en/login");
  const before = Date.now() / 1000;
  await signIn(page, "en", address, { remember: true });
  await page.waitForURL(`${PORTAL}/en/onboarding`); // W01 D-12: a user without a workspace
  const cookie = await sessionCookie(context);
  expect(cookie).toBeDefined();
  const eightHours = 8 * 60 * 60;
  expect(cookie!.expires).toBeGreaterThan(before + eightHours - 120);
  expect(cookie!.expires).toBeLessThan(Date.now() / 1000 + eightHours + 120);
});

test("J4: signing out in one tab ends the session in the other; returnTo brings the user back after signing in", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const address = await activatedAccount(page, "en");

  // returnTo: a business route without a session → sign-in → back to that route; W01 then decides membership: this
  // id is not the user's, so it is the non-disclosing not-found page, never workspace data.
  await page.goto(`/en/w/${WS}`);
  await page.waitForURL((url) => url.pathname === "/en/login");
  expect(new URL(page.url()).searchParams.get("reason")).toBeNull();
  await signIn(page, "en", address);
  await page.waitForURL(`${PORTAL}/en/w/${WS}`);
  await expect(page.getByRole("heading", { level: 1, name: errors.en.notFound.title })).toBeVisible();
  await expect(page.locator("[data-current-workspace]")).toHaveCount(0);

  const other = await context.newPage();
  await other.goto("/en");
  await expect(other.locator("[data-entry-state=signed-in]")).toBeVisible();
  await other.getByRole("button", { name: access.en.entry.signOut }).click();
  await other.waitForURL(`${PORTAL}/en/login?reason=signedOut`);

  await page.reload();
  await page.waitForURL((url) => url.pathname === "/en/login");
  expect(new URL(page.url()).searchParams.get("returnTo")).toBe(`/en/w/${WS}`);
});

test("J5: sign-in and sign-out need the session-bound CSRF token and the portal's origin", async ({ page, context }, testInfo) => {
  await asClient(context, testInfo);
  const address = await activatedAccount(page, "en");
  const body = { email: address, password: PASSPHRASE, rememberMe: false };

  // No token, or the right token from another origin: refused before anything else; no session.
  const noToken = await page.request.post("/api/v1/auth/session", { data: body, headers: { Origin: PORTAL } });
  expect(noToken.status()).toBe(403);
  expect((await noToken.json()).code).toBe("CSRF_INVALID");
  const token = ((await (await page.request.get("/api/v1/auth/csrf")).json()) as { token: string }).token;
  const foreign = await page.request.post("/api/v1/auth/session", { data: body, headers: { Origin: "https://evil.example.test", "X-CSRF-Token": token } });
  expect(foreign.status()).toBe(403);
  expect(await sessionCookie(context)).toBeUndefined();

  // Signed in through the UI, the anonymous token no longer works for sign-out (it is bound to the session).
  await page.goto("/en/login");
  await signIn(page, "en", address);
  await page.waitForURL(`${PORTAL}/en/onboarding`); // W01 D-12: a user without a workspace
  const stale = await page.request.delete("/api/v1/auth/session", { headers: { Origin: PORTAL, "X-CSRF-Token": token } });
  expect(stale.status()).toBe(403);
  expect((await page.request.get("/api/v1/auth/session")).status()).toBe(200);
});

test("J6: the per-account-and-client limit answers 429 after ten attempts, and the form says so", async ({ page, context }, testInfo) => {
  test.setTimeout(120_000);
  await asClient(context, testInfo);
  const address = await activatedAccount(page, "en");
  await page.goto("/en/login");
  for (let attempt = 1; attempt <= 10; attempt++) {
    expect(await signIn(page, "en", address, { passphrase: `a wrong synthetic passphrase ${attempt}` })).toBe(401);
    await expect(errorBanner(page)).toContainText(auth.en.signIn.invalidCredentials);
  }
  // Even the right passphrase is refused now: the limit applies before the password is checked.
  expect(await signIn(page, "en", address)).toBe(429);
  await expect(errorBanner(page)).toContainText(/Too many attempts/);
  expect(await sessionCookie(context)).toBeUndefined();
});

test("J7 (T20): the portal's server-side session checks are limited per forwarded client, never collectively", async ({ page, context }, testInfo) => {
  test.setTimeout(180_000);
  await asClient(context, testInfo);
  const address = await activatedAccount(page, "en");
  await page.goto("/en/login");
  await signIn(page, "en", address);
  await page.waitForURL(`${PORTAL}/en/onboarding`); // W01 D-12: a user without a workspace
  const cookie = (await sessionCookie(context))!;
  await page.getByRole("button", { name: access.en.entry.signOut }).click();
  await page.waitForURL(`${PORTAL}/en/login?reason=signedOut`);
  const header = { cookie: `${SESSION_COOKIE}=${cookie.value}`, "X-Forwarded-Proto": "https" };

  // 130 different users behind the portal (the API's session-state limit is 120 per client per minute): each check is
  // answered for its own client, so every one sees its revoked session and is sent to sign-in.
  const prefix = `198.18.${200 + testInfo.workerIndex}`;
  const outcomes = new Map<string, number>();
  for (let user = 0; user < 130; user++) {
    const response = await page.request.get(`/en/w/${WS}`, { headers: { ...header, "X-Forwarded-For": `${prefix}.${user}` }, maxRedirects: 0 });
    const key = String(response.status());
    outcomes.set(key, (outcomes.get(key) ?? 0) + 1);
  }
  expect(Object.fromEntries(outcomes)).toEqual({ "307": 130 });

  // The control: the same 130 checks from ONE client exceed its limit, and the portal fails closed ("unavailable",
  // never a redirect that would suggest the session state is known).
  let unavailable = 0;
  for (let attempt = 0; attempt < 130; attempt++) {
    const response = await page.request.get(`/en/w/${WS}`, { headers: { ...header, "X-Forwarded-For": "198.18.250.1" }, maxRedirects: 0 });
    if (response.status() === 200 && (await response.text()).includes('data-access-state="unavailable"')) unavailable += 1;
  }
  expect(unavailable).toBeGreaterThan(0);
});
