// I02-T02/T03 browser tests of sign-in (AUTH-01), the redirect of business routes and the sign-in page's language
// switch, on the production build. The Identity API is answered by the test at the browser's network layer; the
// same journey against the real API, PostgreSQL and Mailpit runs in e2e-identity/signin.spec.ts. Synthetic values only.
import { expect, test, type Page, type Route } from "@playwright/test";

import { access } from "../lib/i18n/messages/access.ts";
import { auth } from "../lib/i18n/messages/auth.ts";
import { horizontalOverflow, LOCALES, open, runAxe, THEMES, WS } from "./support";

const OWNER = "owner@example.test";
const PASSPHRASE = "a long synthetic passphrase";

type Answer = { status: number; body?: unknown; headers?: Record<string, string> } | "abort";
type Sent = { method: string; path: string; url: string; headers: Record<string, string>; body: unknown };

const problem = (status: number, code: string) => ({ status, body: { type: `urn:docrelay:problem:${code.toLowerCase()}`, title: code, status, code, traceId: "synthetic" } });

async function identityApi(page: Page, session: Answer | Answer[]) {
  const sent: Sent[] = [];
  const queue = Array.isArray(session) ? [...session] : [session];
  await page.route("**/api/v1/auth/**", async (route: Route) => {
    const request = route.request();
    const path = new URL(request.url()).pathname.replace("/api/v1/auth/", "");
    sent.push({ method: request.method(), path, url: request.url(), headers: request.headers(), body: request.postData() ? JSON.parse(request.postData()!) : undefined });
    if (path === "csrf") return route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify({ token: "synthetic-csrf-token" }) });
    const answer = queue.length > 1 ? queue.shift()! : queue[0];
    if (path !== "session" || answer === undefined) return route.fulfill({ status: 599, body: "unexpected call" });
    if (answer === "abort") return route.abort("connectionreset");
    return route.fulfill({
      status: answer.status,
      headers: answer.headers,
      contentType: answer.status >= 400 ? "application/problem+json" : "application/json",
      body: answer.body === undefined ? "" : JSON.stringify(answer.body),
    });
  });
  return { sent, signIns: () => sent.filter((s) => s.method === "POST" && s.path === "session") };
}

/** The form's error banner (Next.js also renders a route announcer with role=alert). */
const errorBanner = (page: Page) => page.locator("[role=alert][data-tone=error]");

const signedIn = { status: 200, body: { state: "authenticated" } } as const;

async function fill(page: Page, locale: "tr" | "en", { email = OWNER, remember = false } = {}) {
  const copy = auth[locale].signIn;
  await page.getByRole("textbox", { name: copy.emailLabel }).fill(email);
  await page.getByRole("textbox", { name: copy.passwordLabel, exact: true }).fill(PASSPHRASE);
  if (remember) await page.getByRole("checkbox", { name: copy.rememberMe }).check();
}

for (const locale of LOCALES) {
  const copy = auth[locale];

  test(`${locale}: the form has the right fields for password managers and no forgot-password link`, async ({ page }) => {
    await open(page, `/${locale}/login`);
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(copy.signIn.title);
    const email = page.getByRole("textbox", { name: copy.signIn.emailLabel });
    await expect(email).toHaveAttribute("type", "email");
    await expect(email).toHaveAttribute("autocomplete", "username");
    const secret = page.getByRole("textbox", { name: copy.signIn.passwordLabel, exact: true });
    await expect(secret).toHaveAttribute("type", "password");
    await expect(secret).toHaveAttribute("autocomplete", "current-password");
    await expect(page.getByRole("checkbox", { name: copy.signIn.rememberMe })).not.toBeChecked();
    await expect(page.getByRole("link", { name: copy.signIn.createAccount })).toHaveAttribute("href", `/${locale}/signup`);
    await expect(page.getByRole("link", { name: /forgot|unuttum/i })).toHaveCount(0);
    // The show/hide toggle changes only the input type.
    await secret.fill(PASSPHRASE);
    await page.getByRole("button", { name: copy.signIn.showPassword }).click();
    await expect(secret).toHaveAttribute("type", "text");
    await expect(page.getByRole("button", { name: copy.signIn.hidePassword })).toHaveAttribute("aria-pressed", "true");
  });

  test(`${locale}: a success sends the credentials once in the body and loads the validated destination`, async ({ page }) => {
    const api = await identityApi(page, signedIn);
    await open(page, `/${locale}/login?returnTo=%2F${locale}%2Fw%2F${WS}`);
    await fill(page, locale, { remember: true });
    // No API is configured for the portal server here, so the destination redirects back to sign-in: what matters
    // is that the browser loads the validated destination after the success.
    const destination = page.waitForRequest((r) => r.isNavigationRequest() && new URL(r.url()).pathname === `/${locale}/w/${WS}`);
    await page.getByRole("button", { name: copy.signIn.submit }).click();
    await destination;
    const [signIn] = api.signIns();
    expect(signIn!.body).toEqual({ email: OWNER, password: PASSPHRASE, rememberMe: true });
    expect(signIn!.headers["x-csrf-token"]).toBe("synthetic-csrf-token");
    expect(signIn!.url).not.toContain("owner");
    expect(api.signIns()).toHaveLength(1);
    expect(page.url()).not.toContain("owner");
    expect(page.url()).not.toContain("passphrase");
  });

  test(`${locale}: wrong credentials get one generic message, the password is cleared and the address kept`, async ({ page }) => {
    await identityApi(page, problem(401, "INVALID_CREDENTIALS"));
    await open(page, `/${locale}/login`);
    await fill(page, locale);
    await page.getByRole("button", { name: copy.signIn.submit }).click();
    await expect(errorBanner(page)).toContainText(copy.signIn.invalidCredentials);
    await expect(page.getByRole("textbox", { name: copy.signIn.passwordLabel, exact: true })).toHaveValue("");
    await expect(page.getByRole("textbox", { name: copy.signIn.passwordLabel, exact: true })).toBeFocused();
    await expect(page.getByRole("textbox", { name: copy.signIn.emailLabel })).toHaveValue(OWNER);
    expect(page.url()).toMatch(new RegExp(`/${locale}/login$`));
    expect(await page.evaluate(() => [localStorage.length, sessionStorage.length])).toEqual([0, 0]);
  });

  test(`${locale}: rate limiting, unavailability and a lost connection are stated; nothing is retried`, async ({ page }) => {
    const api = await identityApi(page, [problem(429, "RATE_LIMITED"), problem(503, "SERVICE_UNAVAILABLE"), "abort"]);
    await open(page, `/${locale}/login`);
    const submit = page.getByRole("button", { name: copy.signIn.submit });
    for (const text of [copy.formError.rateLimited, copy.formError.unavailable, copy.formError.network]) {
      await fill(page, locale);
      await submit.click();
      await expect(errorBanner(page)).toContainText(text);
    }
    expect(api.signIns()).toHaveLength(3);
  });

  test(`${locale}: field rules are checked before anything is sent`, async ({ page }) => {
    const api = await identityApi(page, signedIn);
    await open(page, `/${locale}/login`);
    await page.getByRole("button", { name: copy.signIn.submit }).click();
    await expect(page.getByText(copy.fieldError.emailRequired)).toBeVisible();
    await expect(page.getByText(copy.fieldError.passwordRequired)).toBeVisible();
    await page.getByRole("textbox", { name: copy.signIn.emailLabel }).fill("not-an-address");
    await page.getByRole("button", { name: copy.signIn.submit }).click();
    await expect(page.getByText(copy.fieldError.emailInvalid)).toBeVisible();
    expect(api.signIns()).toHaveLength(0);
  });

  test(`${locale}: a business route without a session redirects to sign-in and keeps only a safe return path`, async ({ page }) => {
    const res = await page.goto(`/${locale}/w/${WS}`);
    expect(res?.status()).toBe(200);
    expect(new URL(page.url()).pathname).toBe(`/${locale}/login`);
    expect(new URL(page.url()).searchParams.get("returnTo")).toBe(`/${locale}/w/${WS}`);
    expect(new URL(page.url()).searchParams.get("reason")).toBeNull();
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(copy.signIn.title);
  });

  test(`${locale}: the expiry and sign-out notices are shown from the reason alone`, async ({ page }) => {
    await open(page, `/${locale}/login?reason=expired`);
    await expect(page.getByText(copy.signIn.sessionEnded)).toBeVisible();
    await open(page, `/${locale}/login?reason=signedOut`);
    await expect(page.getByRole("status").filter({ hasText: copy.signIn.signedOut })).toBeVisible();
    await open(page, `/${locale}/login?reason=<script>`);
    await expect(page.getByText(copy.signIn.sessionEnded)).toHaveCount(0);
    await expect(page.getByText(copy.signIn.signedOut)).toHaveCount(0);
  });

  test(`${locale}: the entry page links to sign-in when signed out`, async ({ page }) => {
    await open(page, `/${locale}`);
    await expect(page.locator("[data-entry-state=signed-out]")).toBeVisible();
    await expect(page.getByRole("link", { name: access[locale].entry.signIn })).toHaveAttribute("href", `/${locale}/login`);
  });

  for (const theme of THEMES) {
    for (const width of [320, 1440] as const) {
      test(`${locale} ${theme} ${width}px: the error state is axe clean without overflow`, async ({ page }) => {
        await identityApi(page, problem(401, "INVALID_CREDENTIALS"));
        await open(page, `/${locale}/login?reason=expired`, { width, theme });
        await fill(page, locale);
        await page.getByRole("button", { name: copy.signIn.submit }).click();
        await expect(errorBanner(page)).toBeVisible();
        expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
        expect(await runAxe(page)).toEqual([]);
      });
    }
  }
}

test("an unsafe returnTo is never followed: the destination falls back to the workspace list (W01 D-12)", async ({ page }) => {
  for (const unsafe of ["https://evil.test/", "//evil.test", "/\\evil.test", "/en/w/../../evil", "javascript:alert(1)"]) {
    await identityApi(page, signedIn);
    await open(page, `/en/login?${new URLSearchParams({ returnTo: unsafe })}`);
    await fill(page, "en");
    // The sign-in is stubbed at the browser's network layer only, so the server-rendered list then (correctly) sends this
    // cookie-less browser back to sign-in; what matters is where the browser was sent: same origin, the workspace list.
    const navigation = page.waitForRequest((r) => r.isNavigationRequest() && new URL(r.url()).pathname !== "/en/login");
    await page.getByRole("button", { name: auth.en.signIn.submit }).click();
    const target = new URL((await navigation).url());
    expect(target.origin).toBe("http://127.0.0.1:3201");
    expect(target.pathname).toBe("/en/workspaces");
    await page.unrouteAll({ behavior: "ignoreErrors" });
  }
});

test("the language switch keeps a safe returnTo in the other language and never the typed address", async ({ page }) => {
  await open(page, `/tr/login?returnTo=%2Ftr%2Fw%2F${WS}&reason=expired`);
  await page.getByRole("textbox", { name: auth.tr.signIn.emailLabel }).fill(OWNER);
  await page.getByRole("button", { name: "English" }).click();
  await page.waitForURL((url) => url.pathname === "/en/login");
  expect(new URL(page.url()).search).toBe(`?returnTo=%2Fen%2Fw%2F${WS}`);
  await expect(page.getByRole("textbox", { name: auth.en.signIn.emailLabel })).toHaveValue("");
  expect(page.url()).not.toContain("owner");
});

test("a second click while signing in sends one request", async ({ page }) => {
  let release: () => void = () => {};
  const gate = new Promise<void>((resolve) => (release = resolve));
  let posts = 0;
  await page.route("**/api/v1/auth/**", async (route) => {
    if (route.request().url().endsWith("/csrf")) return route.fulfill({ status: 200, contentType: "application/json", body: '{"token":"t"}' });
    posts += 1;
    await gate;
    return route.fulfill({ status: 401, contentType: "application/problem+json", body: JSON.stringify(problem(401, "INVALID_CREDENTIALS").body) });
  });
  await open(page, "/en/login");
  await fill(page, "en");
  const submit = page.locator("[data-sign-in-form] button[type=submit]");
  await submit.click();
  await submit.click({ force: true });
  await page.waitForTimeout(200);
  release();
  await expect(errorBanner(page)).toBeVisible();
  expect(posts).toBe(1);
});

test.describe("without JavaScript (or before hydration)", () => {
  test.use({ javaScriptEnabled: false });

  test("the form cannot be submitted natively, so the address and password never reach a URL", async ({ page }) => {
    await page.goto("/en/login");
    await page.getByRole("textbox", { name: auth.en.signIn.emailLabel }).fill(OWNER);
    await page.locator("input[autocomplete=current-password]").fill(PASSPHRASE);
    await expect(page.locator("[data-sign-in-form] button[type=submit]")).toBeDisabled();
    await expect(page.locator("[data-sign-in-form]")).toHaveAttribute("method", "post");
    await page.locator("input[autocomplete=current-password]").press("Enter");
    await page.waitForTimeout(500);
    expect(new URL(page.url()).search).toBe("");
    expect(page.url()).not.toContain("example.test");
  });
});

test("before hydration (scripts not yet loaded) the sign-in form cannot be submitted and nothing is sent", async ({ page }) => {
  await page.route("**/_next/static/chunks/**", (route) => route.abort());
  const seen: { method: string; url: string }[] = [];
  page.on("request", (request) => seen.push({ method: request.method(), url: request.url() }));
  await page.goto("/en/login");
  const submit = page.locator("[data-sign-in-form] button[type=submit]");
  await expect(submit).toBeDisabled();
  await page.getByRole("textbox", { name: auth.en.signIn.emailLabel }).fill(OWNER);
  await page.locator("input[autocomplete=current-password]").fill(PASSPHRASE);
  await page.locator("input[autocomplete=current-password]").press("Enter");
  await submit.click({ force: true });
  await page.waitForTimeout(500);

  expect(page.url()).toBe(new URL("/en/login", page.url()).href);
  expect(seen.filter((r) => r.method !== "GET" || r.url.includes("example.test") || r.url.includes("/api/v1/auth/"))).toEqual([]);
});
