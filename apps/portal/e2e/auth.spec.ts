// I01-T02 browser tests of registration (AUTH-02) and account completion (AUTH-03) on the production build.
// The Identity API is answered by the test at the browser's network layer, so every API outcome (success,
// field errors, a rejected link, rate limiting, unavailability, a lost connection) is reproducible. The same
// flows against the real API and PostgreSQL run in e2e-identity/. Synthetic addresses, names and tokens only.
import { expect, test, type Page, type Route } from "@playwright/test";

import { auth } from "../lib/i18n/messages/auth.ts";
import { horizontalOverflow, LOCALES, open, runAxe, THEMES, TOKEN } from "./support";

const ALL_WIDTHS = [320, 375, 768, 1024, 1440] as const;
const OWNER = "owner@example.test";
const PASSPHRASE = "a long synthetic passphrase";

type Sent = { method: string; path: string; headers: Record<string, string>; body: unknown };
type Answer = { status: number; body?: unknown; headers?: Record<string, string> } | "abort";

const problem = (status: number, code: string, errors?: { field: string; code: string }[]) => ({
  status,
  body: { type: `urn:docrelay:problem:${code.toLowerCase()}`, title: code, status, code, traceId: "synthetic", ...(errors ? { errors: errors.map((e) => ({ ...e, message: "server text that is never shown" })) } : {}) },
});

/** Answers the Identity operations; every request is recorded. Unlisted mutations fail the test loudly. */
async function identityApi(page: Page, answers: Partial<Record<"register" | "email/resend" | "email/verify", Answer | Answer[]>> = {}) {
  const sent: Sent[] = [];
  const queues = new Map(Object.entries(answers).map(([key, value]) => [key, Array.isArray(value) ? [...value] : [value]]));
  await page.route("**/api/v1/auth/**", async (route: Route) => {
    const request = route.request();
    const path = new URL(request.url()).pathname.replace("/api/v1/auth/", "");
    sent.push({ method: request.method(), path, headers: request.headers(), body: request.postData() ? JSON.parse(request.postData()!) : undefined });
    if (path === "csrf") return route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify({ token: "synthetic-csrf-token" }) });
    const queue = queues.get(path);
    const answer = queue && queue.length > 1 ? queue.shift()! : queue?.[0];
    if (answer === undefined) return route.fulfill({ status: 599, body: "unexpected call" });
    if (answer === "abort") return route.abort("connectionreset");
    return route.fulfill({
      status: answer.status,
      headers: answer.headers,
      contentType: answer.status >= 400 ? "application/problem+json" : "application/json",
      body: answer.body === undefined ? "" : JSON.stringify(answer.body),
    });
  });
  return { sent, mutations: () => sent.filter((s) => s.method === "POST") };
}

const ok = { status: 200, body: { message: "server text that is never shown" } } as const;
const activated = { status: 204 } as const;

async function fillCompletion(page: Page, locale: "tr" | "en" = "en", { marketing = false }: { marketing?: boolean } = {}) {
  const copy = auth[locale].completion;
  await page.getByRole("textbox", { name: copy.displayNameLabel }).fill("Synthetic Owner");
  await page.getByRole("textbox", { name: copy.passwordLabel, exact: true }).fill(PASSPHRASE);
  await page.getByRole("checkbox", { name: new RegExp(copy.termsLink) }).check();
  if (marketing) await page.getByRole("checkbox", { name: copy.marketingLabel }).check();
}

// ---------------------------------------------------------------- AUTH-02 registration

for (const locale of LOCALES) {
  const copy = auth[locale];

  test(`${locale}: registration asks for the email only; the language comes from the route and the Privacy Notice comes first`, async ({ page }) => {
    const api = await identityApi(page, { register: ok });
    await open(page, `/${locale}/signup`);
    const form = page.locator("form");
    await expect(form.getByRole("textbox")).toHaveCount(1);
    await expect(form.locator("select, input[type=radio], input[type=password]")).toHaveCount(0);
    const email = page.getByRole("textbox", { name: copy.signup.emailLabel });
    await expect(email).toHaveAttribute("autocomplete", "email");
    await expect(email).toHaveAttribute("type", "email");
    const privacy = page.getByRole("link", { name: new RegExp(copy.signup.privacyLink) });
    await expect(privacy).toHaveAttribute("href", `/${locale}/e2e-fixtures/privacy`);
    await expect(privacy).toHaveAttribute("rel", /noopener/);

    await email.fill(`  ${OWNER} `);
    await page.getByRole("button", { name: copy.signup.submit }).click();
    await expect(page.getByRole("heading", { level: 1, name: copy.acknowledgement.title })).toBeFocused();

    const [register] = api.mutations();
    expect(register).toMatchObject({ path: "register", body: { email: OWNER, locale } });
    expect(Object.keys(register!.body as object).sort()).toEqual(["email", "locale"]);
    expect(register!.headers["x-csrf-token"]).toBe("synthetic-csrf-token");
    expect(register!.headers["accept-language"]).toBe(locale);
  });

  test(`${locale}: the acknowledgement is one sentence for every address, and claims no delivery`, async ({ page }) => {
    await identityApi(page, { register: ok });
    const shown: string[] = [];
    for (const address of ["new-owner@example.test", "pending-owner@example.test", "confirmed-owner@example.test"]) {
      await open(page, `/${locale}/signup`);
      await page.getByRole("textbox", { name: copy.signup.emailLabel }).fill(address);
      await page.getByRole("button", { name: copy.signup.submit }).click();
      const status = page.getByRole("status").first();
      await expect(status).toContainText(address);
      shown.push((await status.innerText()).replace(address, "{email}"));
    }
    expect(new Set(shown).size).toBe(1);
    expect(shown[0]).toContain(copy.acknowledgement.body.split("{email}")[0]!.trim());
    // The API's own message is never displayed.
    await expect(page.getByText("server text that is never shown")).toHaveCount(0);
  });

  test(`${locale}: an invalid address is refused in place, tied to the field, and nothing is sent`, async ({ page }) => {
    const api = await identityApi(page, { register: ok });
    await open(page, `/${locale}/signup`);
    const email = page.getByRole("textbox", { name: copy.signup.emailLabel });
    for (const [value, message] of [
      ["", copy.fieldError.emailRequired],
      ["owner@", copy.fieldError.emailInvalid],
      ["ömer@şirket.com.tr", copy.fieldError.emailNonAscii],
    ] as const) {
      await email.fill(value);
      await page.getByRole("button", { name: copy.signup.submit }).click();
      await expect(email).toHaveAttribute("aria-invalid", "true");
      await expect(email).toBeFocused();
      const describedBy = (await email.getAttribute("aria-describedby"))!.split(" ")[0]!;
      await expect(page.locator(`[id="${describedBy}"]`)).toHaveText(message);
    }
    expect(api.mutations()).toEqual([]);
  });

  test(`${locale}: rate limiting, unavailability and a lost connection each have their own message, and nothing is retried`, async ({ page }) => {
    const api = await identityApi(page, {
      register: [{ ...problem(429, "RATE_LIMITED"), headers: { "retry-after": "840" } }, problem(503, "SERVICE_UNAVAILABLE"), "abort"],
    });
    await open(page, `/${locale}/signup`);
    await page.getByRole("textbox", { name: copy.signup.emailLabel }).fill(OWNER);
    const submit = page.getByRole("button", { name: copy.signup.submit });
    for (const expected of [copy.formError.rateLimitedMinutes.replace("{minutes}", "14"), copy.formError.unavailable, copy.formError.network]) {
      await submit.click();
      await expect(page.getByRole("main").getByRole("alert")).toContainText(expected);
      await expect(page.getByRole("heading", { level: 1, name: copy.signup.title })).toBeVisible();
    }
    expect(api.mutations()).toHaveLength(3); // one request per user action
  });
}

test("a double submit sends one registration", async ({ page }) => {
  const api = await identityApi(page, { register: ok });
  await page.route("**/api/v1/auth/register", async (route) => {
    await new Promise((resolve) => setTimeout(resolve, 500));
    await route.fallback();
  });
  await open(page, "/en/signup");
  await page.getByRole("textbox", { name: auth.en.signup.emailLabel }).fill(OWNER);
  const submit = page.getByRole("button", { name: auth.en.signup.submit });
  await submit.click();
  await submit.click({ force: true });
  await page.keyboard.press("Enter");
  await expect(page.getByRole("heading", { name: auth.en.acknowledgement.title })).toBeVisible();
  expect(api.mutations()).toHaveLength(1);
});

test("returning from the acknowledgement puts focus back into the email field, with the address kept", async ({ page }) => {
  await identityApi(page, { register: ok });
  await open(page, "/en/signup");
  await page.getByRole("textbox", { name: auth.en.signup.emailLabel }).fill(OWNER);
  await page.getByRole("button", { name: auth.en.signup.submit }).click();
  await page.getByRole("button", { name: auth.en.acknowledgement.changeEmail }).click();
  const email = page.getByRole("textbox", { name: auth.en.signup.emailLabel });
  await expect(email).toBeFocused();
  await expect(email).toHaveValue(OWNER);
});

test("a new link can be requested only after the API's 60-second interval, with the same email and route language", async ({ page }) => {
  await page.clock.install();
  const api = await identityApi(page, { register: ok, "email/resend": ok });
  await open(page, "/tr/signup");
  const copy = auth.tr.acknowledgement;
  await page.getByRole("textbox", { name: auth.tr.signup.emailLabel }).fill(OWNER);
  await page.getByRole("button", { name: auth.tr.signup.submit }).click();
  const resend = page.getByRole("button", { name: copy.resend });
  await expect(resend).toBeDisabled();
  await expect(page.getByText(copy.resendWait.replace("{seconds}", "60"))).toBeVisible();
  await page.clock.runFor(30_000);
  await expect(page.getByText(copy.resendWait.replace("{seconds}", "30"))).toBeVisible();
  await page.clock.runFor(31_000);
  await expect(resend).toBeEnabled();
  await resend.click();
  await expect(page.getByRole("status").filter({ hasText: copy.resent })).toBeVisible();
  await expect(resend).toBeDisabled();
  expect(api.mutations().map((m) => [m.path, m.body])).toEqual([
    ["register", { email: OWNER, locale: "tr" }],
    ["email/resend", { email: OWNER, locale: "tr" }],
  ]);
});

// ---------------------------------------------------------------- AUTH-03 account completion

test("opening the link changes nothing: the token leaves the address bar and is kept in memory only", async ({ page }) => {
  const api = await identityApi(page);
  await open(page, `/en/verify-email#token=${TOKEN}`);
  await expect(page.getByRole("heading", { level: 1, name: auth.en.completion.title })).toBeVisible();
  expect(page.url()).toBe(new URL("/en/verify-email", page.url()).href);
  expect(await page.evaluate(() => location.hash)).toBe("");
  expect(api.sent).toEqual([]); // not even the CSRF bootstrap: nothing happens until the form is submitted
  const stored = await page.evaluate(() => JSON.stringify({ local: { ...localStorage }, session: { ...sessionStorage }, cookies: document.cookie }));
  expect(stored).not.toContain(TOKEN);
  expect(await page.content()).not.toContain(TOKEN);
  await page.goBack().catch(() => undefined);
  expect(page.url()).not.toContain(TOKEN);
});

for (const locale of LOCALES) {
  const copy = auth[locale];

  test(`${locale}: completion sends the token, the profile and the displayed terms version; marketing only when chosen`, async ({ page }) => {
    const api = await identityApi(page, { "email/verify": activated });
    await open(page, `/${locale}/verify-email#token=${TOKEN}`);
    await expect(page.getByText(copy.completion.termsVersion.replace("{version}", "synthetic-terms-1"))).toBeVisible();
    await expect(page.getByRole("link", { name: new RegExp(copy.completion.termsLink) })).toHaveAttribute("href", `/${locale}/e2e-fixtures/terms/synthetic-terms-1`);
    await expect(page.getByRole("link", { name: new RegExp(copy.completion.privacyLink) })).toHaveAttribute("href", `/${locale}/e2e-fixtures/privacy`);
    const terms = page.getByRole("checkbox", { name: new RegExp(copy.completion.termsLink) });
    const marketing = page.getByRole("checkbox", { name: copy.completion.marketingLabel });
    await expect(terms).not.toBeChecked();
    await expect(marketing).not.toBeChecked();

    await fillCompletion(page, locale);
    await page.getByRole("button", { name: copy.completion.submit }).click();
    await expect(page.getByRole("heading", { level: 1, name: copy.activated.title })).toBeFocused();
    await expect(page.getByText(copy.activated.next)).toBeVisible();
    await expect(page.getByRole("link", { name: copy.activated.signIn })).toHaveAttribute("href", `/${locale}/login`);
    await expect(page.getByRole("textbox")).toHaveCount(0);

    const [verify] = api.mutations();
    expect(verify!.body).toEqual({ token: TOKEN, displayName: "Synthetic Owner", password: PASSPHRASE, acceptTerms: true, termsVersion: "synthetic-terms-1", locale });
    expect(verify!.headers["x-csrf-token"]).toBe("synthetic-csrf-token");
    expect(await page.context().cookies()).toEqual([]); // nothing signs the user in
  });
}

test("granted marketing consent is sent with its own version", async ({ page }) => {
  const api = await identityApi(page, { "email/verify": activated });
  await open(page, `/en/verify-email#token=${TOKEN}`);
  await fillCompletion(page, "en", { marketing: true });
  await page.getByRole("button", { name: auth.en.completion.submit }).click();
  await expect(page.getByRole("heading", { name: auth.en.activated.title })).toBeVisible();
  expect(api.mutations()[0]!.body).toMatchObject({ marketingConsent: true, marketingConsentVersion: "synthetic-marketing-1" });
});

test("the form refuses missing or short values in place and sends nothing; the first invalid field gets focus", async ({ page }) => {
  const api = await identityApi(page, { "email/verify": activated });
  await open(page, `/en/verify-email#token=${TOKEN}`, { width: 375 });
  const copy = auth.en;
  await page.getByRole("button", { name: copy.completion.submit }).click();
  const name = page.getByRole("textbox", { name: copy.completion.displayNameLabel });
  await expect(name).toBeFocused();
  await expect(page.getByText(copy.fieldError.displayNameRequired)).toBeVisible();
  await expect(page.getByText(copy.fieldError.passwordRequired)).toBeVisible();
  await expect(page.getByText(copy.fieldError.termsRequired)).toBeVisible();
  await name.fill("Synthetic Owner");
  await page.getByRole("textbox", { name: copy.completion.passwordLabel, exact: true }).fill("too short");
  await page.getByRole("button", { name: copy.completion.submit }).click();
  await expect(page.getByText(copy.fieldError.passwordTooShort)).toBeVisible();
  expect(api.mutations()).toEqual([]);
});

test("the password field, also when shown, is excluded from spelling and correction services", async ({ page }) => {
  await identityApi(page);
  await open(page, `/en/verify-email#token=${TOKEN}`);
  const field = page.getByRole("textbox", { name: auth.en.completion.passwordLabel, exact: true });
  for (const shown of [false, true]) {
    if (shown) await page.getByRole("button", { name: auth.en.completion.showPassword }).click();
    for (const [name, value] of [["spellcheck", "false"], ["autocorrect", "off"], ["autocapitalize", "none"]] as const) {
      await expect(field).toHaveAttribute(name, value);
    }
  }
});

test("the password visibility toggle changes only the input type and reports its state", async ({ page }) => {
  await identityApi(page);
  await open(page, `/en/verify-email#token=${TOKEN}`);
  const passwordField = page.getByRole("textbox", { name: auth.en.completion.passwordLabel, exact: true });
  const toggle = page.getByRole("button", { name: auth.en.completion.showPassword });
  await passwordField.fill(PASSPHRASE);
  await expect(passwordField).toHaveAttribute("type", "password");
  await expect(toggle).toHaveAttribute("aria-pressed", "false");
  await toggle.click();
  await expect(passwordField).toHaveAttribute("type", "text");
  await expect(page.getByRole("button", { name: auth.en.completion.hidePassword })).toHaveAttribute("aria-pressed", "true");
  await expect(passwordField).toHaveValue(PASSPHRASE);
  await expect(passwordField).toHaveAttribute("autocomplete", "new-password");
});

test("a rejected password keeps the link: the field says what to change and the next attempt uses the same token", async ({ page }) => {
  const api = await identityApi(page, { "email/verify": [problem(400, "VALIDATION_FAILED", [{ field: "password", code: "INVALID" }]), activated] });
  await open(page, `/en/verify-email#token=${TOKEN}`);
  await fillCompletion(page);
  await page.getByRole("button", { name: auth.en.completion.submit }).click();
  const passwordField = page.getByRole("textbox", { name: auth.en.completion.passwordLabel, exact: true });
  await expect(passwordField).toBeFocused();
  await expect(page.getByText(auth.en.fieldError.passwordRejected)).toBeVisible();
  await passwordField.fill(`${PASSPHRASE} two`);
  await page.getByRole("button", { name: auth.en.completion.submit }).click();
  await expect(page.getByRole("heading", { name: auth.en.activated.title })).toBeVisible();
  expect(api.mutations().map((m) => (m.body as { token: string }).token)).toEqual([TOKEN, TOKEN]);
});

for (const locale of LOCALES) {
  const copy = auth[locale];
  test(`${locale}: an invalid, expired or used link gets one message and a one-step request for a new link`, async ({ page }) => {
    const api = await identityApi(page, { "email/verify": problem(400, "VALIDATION_FAILED", [{ field: "token", code: "INVALID" }]), "email/resend": ok });
    await open(page, `/${locale}/verify-email#token=${TOKEN}`);
    await fillCompletion(page, locale);
    await page.getByRole("button", { name: copy.completion.submit }).click();
    await expect(page.getByRole("heading", { level: 1, name: copy.link.invalidTitle })).toBeFocused();
    await expect(page.getByText(copy.link.invalidBody)).toBeVisible();
    await page.getByRole("textbox", { name: copy.link.resendEmailLabel }).fill(OWNER);
    await page.getByRole("button", { name: copy.link.resendSubmit }).click();
    await expect(page.getByRole("status").filter({ hasText: copy.acknowledgement.resent })).toBeVisible();
    // The form the user was in is gone: focus moves to the acknowledgement.
    await expect.poll(() => page.evaluate(() => document.activeElement?.textContent ?? "")).toContain(copy.acknowledgement.resent);
    expect(api.mutations().map((m) => m.path)).toEqual(["email/verify", "email/resend"]);
    expect(api.mutations()[1]!.body).toEqual({ email: OWNER, locale });
    expect(await page.content()).not.toContain(TOKEN);
  });
}

test("a link opened again in the same tab starts a fresh form with the new token", async ({ page }) => {
  const second = "kX9-synthetic-second-token-8Rn3";
  const api = await identityApi(page, { "email/verify": [activated, activated] });
  await open(page, `/en/verify-email#token=${TOKEN}`);
  await fillCompletion(page);
  await page.getByRole("button", { name: auth.en.completion.submit }).click();
  await expect(page.getByRole("heading", { level: 1, name: auth.en.activated.title })).toBeVisible();

  // The address is now /en/verify-email, so this only changes the fragment: the page does not reload.
  await page.goto(`/en/verify-email#token=${second}`);
  await expect(page.getByRole("heading", { level: 1, name: auth.en.completion.title })).toBeVisible();
  expect(await page.evaluate(() => location.hash)).toBe("");
  await expect(page.getByRole("textbox", { name: auth.en.completion.displayNameLabel })).toHaveValue("");
  await fillCompletion(page);
  await page.getByRole("button", { name: auth.en.completion.submit }).click();
  await expect(page.getByRole("heading", { level: 1, name: auth.en.activated.title })).toBeVisible();
  expect(api.mutations().map((m) => (m.body as { token: string }).token)).toEqual([TOKEN, second]);
});

test("a page opened without a link explains where to find it and offers a new one", async ({ page }) => {
  const api = await identityApi(page);
  await open(page, "/en/verify-email");
  await expect(page.getByRole("heading", { level: 1, name: auth.en.link.missingTitle })).toBeVisible();
  await expect(page.getByRole("textbox", { name: auth.en.link.resendEmailLabel })).toBeVisible();
  await expect(page.getByRole("textbox", { name: auth.en.completion.passwordLabel })).toHaveCount(0);
  expect(api.sent).toEqual([]);
});

test("terms that changed while the page was open are reported; showing the current version keeps the link in memory only", async ({ page }) => {
  const api = await identityApi(page, { "email/verify": [problem(400, "VALIDATION_FAILED", [{ field: "termsVersion", code: "INVALID" }]), activated] });
  await open(page, `/en/verify-email#token=${TOKEN}`);
  await fillCompletion(page);
  await page.getByRole("button", { name: auth.en.completion.submit }).click();
  await expect(page.getByRole("main").getByRole("alert")).toContainText(auth.en.formError.termsChanged);
  await expect(page.getByRole("heading", { level: 1, name: auth.en.completion.title })).toBeVisible();
  const addresses: string[] = [];
  page.on("framenavigated", (frame) => addresses.push(frame.url()));
  const requests: { url: string; headers: Record<string, string>; body: string }[] = [];
  page.on("request", (request) => requests.push({ url: request.url(), headers: request.headers(), body: request.postData() ?? "" }));
  // The page's refresh (an RSC request) is held, to see the form while the current version is being fetched.
  let release: () => void = () => {};
  const held = new Promise<void>((resolve) => (release = resolve));
  await page.route("**/en/verify-email*", async (route) => {
    if (route.request().headers()["rsc"] === "1") await held;
    await route.continue();
  });

  await page.getByRole("button", { name: auth.en.formError.showCurrentTerms }).click();
  const terms = page.getByRole("checkbox", { name: new RegExp(auth.en.completion.termsLink) });
  const submit = page.getByRole("button", { name: auth.en.completion.submit });
  await expect(terms).not.toBeChecked(); // the previous acceptance no longer applies
  await expect(terms).toBeDisabled(); // nothing can be accepted before the current version is shown
  await expect(submit).toBeDisabled();
  await expect(page.getByRole("main").getByRole("alert")).toHaveCount(0);
  release();
  await expect(terms).toBeEnabled();
  await expect(terms).toBeFocused();
  await page.waitForLoadState("networkidle");
  expect(await page.evaluate(() => location.href + JSON.stringify(history.state))).not.toContain(TOKEN);
  expect(addresses.join(" ")).not.toContain(TOKEN);
  expect(requests.some((r) => r.headers["rsc"] === "1"), "the page's server part was rendered again").toBe(true);
  // The token only ever leaves the browser in the body of an activation request.
  for (const r of requests) {
    expect(r.url + JSON.stringify(r.headers)).not.toContain(TOKEN);
    if (r.body.includes(TOKEN)) expect(r.url).toContain("/api/v1/auth/email/verify");
  }

  await terms.check();
  await page.getByRole("button", { name: auth.en.completion.submit }).click();
  await expect(page.getByRole("heading", { level: 1, name: auth.en.activated.title })).toBeVisible();
  expect(api.mutations().map((m) => (m.body as { token: string }).token)).toEqual([TOKEN, TOKEN]);
});

test("an answer for an earlier link never discards a newer link opened meanwhile", async ({ page }) => {
  const second = "kX9-synthetic-newer-token-5Ws8";
  const api = await identityApi(page, { "email/verify": activated });
  let release: () => void = () => {};
  const held = new Promise<void>((resolve) => (release = resolve));
  let firstArrived = false;
  await page.route("**/api/v1/auth/email/verify", async (route) => {
    if (route.request().postData()?.includes(TOKEN)) {
      firstArrived = true;
      await held; // the answer for the first link is held back
    }
    await route.fallback();
  });
  await open(page, `/en/verify-email#token=${TOKEN}`);
  await fillCompletion(page);
  await page.getByRole("button", { name: auth.en.completion.submit }).click();
  await expect.poll(() => firstArrived).toBe(true);

  await page.goto(`/en/verify-email#token=${second}`); // only the fragment changes
  await expect(page.getByRole("textbox", { name: auth.en.completion.displayNameLabel })).toHaveValue("");
  release();
  await page.waitForLoadState("networkidle");
  await expect(page.getByRole("heading", { level: 1, name: auth.en.completion.title })).toBeVisible();

  await fillCompletion(page);
  await page.getByRole("button", { name: auth.en.completion.submit }).click();
  await expect(page.getByRole("heading", { level: 1, name: auth.en.activated.title })).toBeVisible();
  expect(api.mutations().map((m) => (m.body as { token: string }).token)).toEqual([TOKEN, second]);
});

test("when the CSRF bootstrap fails nothing was sent, so the activation is not reported as unconfirmed", async ({ page }) => {
  const api = await identityApi(page, { "email/verify": activated });
  await page.route("**/api/v1/auth/csrf", (route) => route.abort("connectionreset"));
  await open(page, `/en/verify-email#token=${TOKEN}`);
  await fillCompletion(page);
  await page.getByRole("button", { name: auth.en.completion.submit }).click();
  await expect(page.getByRole("main").getByRole("alert")).toContainText(auth.en.formError.network);
  await expect(page.getByText(auth.en.formError.activationUnconfirmed)).toHaveCount(0);
  expect(api.mutations()).toEqual([]);
});

test("an unaccepted terms box is the field that receives focus, with its error read from it", async ({ page }) => {
  const api = await identityApi(page, { "email/verify": activated });
  await open(page, `/en/verify-email#token=${TOKEN}`);
  await page.getByRole("textbox", { name: auth.en.completion.displayNameLabel }).fill("Synthetic Owner");
  await page.getByRole("textbox", { name: auth.en.completion.passwordLabel, exact: true }).fill(PASSPHRASE);
  await page.getByRole("button", { name: auth.en.completion.submit }).click();
  const terms = page.getByRole("checkbox", { name: new RegExp(auth.en.completion.termsLink) });
  await expect(terms).toBeFocused();
  await expect(terms).toHaveAttribute("aria-invalid", "true");
  const describedBy = (await terms.getAttribute("aria-describedby"))!.split(" ");
  const descriptions = await Promise.all(describedBy.map((id) => page.locator(`[id="${id}"]`).innerText()));
  expect(descriptions).toContain(auth.en.fieldError.termsRequired);
  expect(api.mutations()).toEqual([]);
});

test("the Terms and Privacy Notice links lead to the configured documents (placeholders in this build, not legal text)", async ({ page }) => {
  await identityApi(page);
  await open(page, `/en/verify-email#token=${TOKEN}`);
  for (const [name, heading] of [
    [auth.en.completion.termsLink, "Synthetic terms placeholder"],
    [auth.en.completion.privacyLink, "Synthetic privacy notice placeholder"],
  ] as const) {
    const href = await page.getByRole("link", { name: new RegExp(name) }).getAttribute("href");
    const document = await page.context().newPage();
    expect((await document.goto(href!))?.status()).toBe(200);
    await expect(document.getByRole("heading", { level: 1, name: heading })).toBeVisible();
    await expect(document.getByText("Not legal text", { exact: false })).toBeVisible();
    await document.close();
  }
});

test("a router refresh never writes the link back into the address", async ({ page }) => {
  await identityApi(page);
  await open(page, `/en/verify-email#token=${TOKEN}`);
  await expect(page.getByRole("heading", { level: 1, name: auth.en.completion.title })).toBeVisible();
  await expect.poll(() => page.evaluate(() => location.hash)).toBe("");
  await page.evaluate(() => (window as unknown as { next: { router: { refresh(): void } } }).next.router.refresh());
  await page.waitForLoadState("networkidle");
  await page.waitForTimeout(300);
  expect(await page.evaluate(() => location.hash)).toBe("");
  expect(page.url()).not.toContain(TOKEN);
  expect(await page.evaluate(() => JSON.stringify(history.state))).not.toContain(TOKEN);
});

test("a lost answer to the activation is reported as unconfirmed, never as success or failure", async ({ page }) => {
  const api = await identityApi(page, { "email/verify": "abort" });
  await open(page, `/en/verify-email#token=${TOKEN}`);
  await fillCompletion(page);
  await page.getByRole("button", { name: auth.en.completion.submit }).click();
  await expect(page.getByRole("main").getByRole("alert")).toContainText(auth.en.formError.activationUnconfirmed);
  expect(api.mutations()).toHaveLength(1);
});

test("switching language keeps the link in memory: the other language's form still activates with the same token", async ({ page }) => {
  const api = await identityApi(page, { "email/verify": activated });
  await open(page, `/en/verify-email#token=${TOKEN}`);
  await page.getByRole("button", { name: "Türkçe" }).click();
  await page.waitForURL("**/tr/verify-email");
  await expect(page.getByRole("heading", { level: 1, name: auth.tr.completion.title })).toBeVisible();
  expect(await page.evaluate(() => location.hash)).toBe("");
  await fillCompletion(page, "tr");
  await page.getByRole("button", { name: auth.tr.completion.submit }).click();
  await expect(page.getByRole("heading", { name: auth.tr.activated.title })).toBeVisible();
  expect(api.mutations()[0]!.body).toMatchObject({ token: TOKEN, locale: "tr" });
});

// ---------------------------------------------------------------- keyboard

test("keyboard only: register and complete the account without a pointer", async ({ page }) => {
  const api = await identityApi(page, { register: ok, "email/verify": activated });
  await open(page, "/en/signup", { width: 390 });
  await page.getByRole("textbox", { name: auth.en.signup.emailLabel }).focus();
  await page.keyboard.type(OWNER);
  await page.keyboard.press("Enter");
  await expect(page.getByRole("heading", { name: auth.en.acknowledgement.title })).toBeFocused();

  await open(page, `/en/verify-email#token=${TOKEN}`, { width: 390 });
  await page.getByRole("textbox", { name: auth.en.completion.displayNameLabel }).focus();
  await page.keyboard.type("Synthetic Owner");
  await page.keyboard.press("Tab");
  await page.keyboard.type(PASSPHRASE);
  await page.keyboard.press("Tab"); // the visibility toggle
  await expect(page.getByRole("button", { name: auth.en.completion.showPassword })).toBeFocused();
  await page.keyboard.press("Tab"); // the terms checkbox
  await page.keyboard.press("Space");
  await expect(page.getByRole("checkbox", { name: new RegExp(auth.en.completion.termsLink) })).toBeChecked();
  for (let i = 0; i < 6 && !(await page.getByRole("button", { name: auth.en.completion.submit }).evaluate((b) => b === document.activeElement)); i++) {
    await page.keyboard.press("Tab");
  }
  await page.keyboard.press("Enter");
  await expect(page.getByRole("heading", { name: auth.en.activated.title })).toBeFocused();
  expect(api.mutations().map((m) => m.path)).toEqual(["register", "email/verify"]);
});

// ---------------------------------------------------------------- every width, language and theme for the states after an action

const STATES = [
  {
    name: "acknowledgement",
    path: "/{locale}/signup",
    act: async (page: Page, locale: "tr" | "en") => {
      await page.getByRole("textbox", { name: auth[locale].signup.emailLabel }).fill(OWNER);
      await page.getByRole("button", { name: auth[locale].signup.submit }).click();
      await page.getByRole("heading", { name: auth[locale].acknowledgement.title }).waitFor();
    },
  },
  {
    name: "completion with errors",
    path: `/{locale}/verify-email#token=${TOKEN}`,
    act: async (page: Page, locale: "tr" | "en") => {
      await page.getByRole("button", { name: auth[locale].completion.submit }).click();
      await page.getByText(auth[locale].fieldError.termsRequired).waitFor();
    },
  },
  {
    name: "activated",
    path: `/{locale}/verify-email#token=${TOKEN}`,
    act: async (page: Page, locale: "tr" | "en") => {
      await fillCompletion(page, locale);
      await page.getByRole("button", { name: auth[locale].completion.submit }).click();
      await page.getByRole("heading", { name: auth[locale].activated.title }).waitFor();
    },
  },
] as const;

for (const state of STATES) {
  for (const locale of LOCALES) {
    for (const theme of THEMES) {
      test(`${state.name} ${locale} ${theme}: axe clean and no horizontal overflow at 320, 375, 768, 1024 and 1440 px`, async ({ page }) => {
        await identityApi(page, { register: ok, "email/verify": activated });
        for (const width of ALL_WIDTHS) {
          // A new document each time: from /verify-email, opening the link again would only change the fragment.
          await page.goto("about:blank");
          await open(page, state.path.replace("{locale}", locale), { width, theme });
          await state.act(page, locale);
          expect(await horizontalOverflow(page), `overflow at ${width}px`).toBeLessThanOrEqual(0);
          expect(await runAxe(page), `axe at ${width}px`).toEqual([]);
        }
      });
    }
  }
}

// ---------------------------------------------------------------- before hydration and without JavaScript (I02, owner Decision 2)
//
// Every authentication form is a POST form whose submit button is disabled until React has hydrated it, so a click
// or Enter before hydration, or without JavaScript, can never submit natively: no address, password or token reaches a
// URL and no mutation is sent. "Before hydration" is reproduced by refusing the page's JavaScript chunks: the server
// render stays exactly as a user sees it before the scripts arrive.

/** Every request the page makes (method and URL), so nothing is sent or navigated to unnoticed. */
function requests(page: Page) {
  const seen: { method: string; url: string; body: string | null }[] = [];
  page.on("request", (request) => seen.push({ method: request.method(), url: request.url(), body: request.postData() }));
  return seen;
}

const holdScripts = (page: Page) => page.route("**/_next/static/chunks/**", (route) => route.abort());

for (const mode of ["before hydration", "without JavaScript"] as const) {
  test.describe(mode, () => {
    if (mode === "without JavaScript") test.use({ javaScriptEnabled: false });

    test(`${mode}: registration cannot be submitted natively; the address never reaches a URL and nothing is registered`, async ({ page }) => {
      if (mode === "before hydration") await holdScripts(page);
      const seen = requests(page);
      await page.goto("/en/signup");
      const form = page.locator("[data-signup-form]");
      await expect(form).toHaveAttribute("method", "post");
      const submit = form.locator("button[type=submit]");
      await expect(submit).toBeDisabled();
      const email = page.getByRole("textbox", { name: auth.en.signup.emailLabel });
      await email.fill(OWNER);
      await email.press("Enter");
      await submit.click({ force: true });
      await page.waitForTimeout(500);

      expect(page.url()).toBe(new URL("/en/signup", page.url()).href);
      expect(seen.filter((r) => r.method !== "GET")).toEqual([]);
      expect(seen.filter((r) => r.url.includes("example.test") || r.url.includes("/api/v1/auth/"))).toEqual([]);
      await expect(email).toHaveValue(OWNER); // the page was not replaced by a native navigation
    });

    test(`${mode}: the completion link shows no form; the token stays in the fragment and is never sent`, async ({ page }) => {
      if (mode === "before hydration") await holdScripts(page);
      const seen = requests(page);
      await page.goto(`/en/verify-email#token=${TOKEN}`);
      await page.waitForTimeout(500);

      // No form and no field to type into. The theme selector's radios (W01 D-14) are not a form, carry no token and are
      // disabled before hydration; they are excluded by their own marker.
      await expect(page.locator("form, input:not([data-theme-option])")).toHaveCount(0);
      if (mode === "before hydration") await expect(page.locator("[data-theme-option]:enabled")).toHaveCount(0);
      expect(new URL(page.url()).search).toBe("");
      expect(seen.filter((r) => r.method !== "GET")).toEqual([]);
      expect(seen.filter((r) => r.url.includes(TOKEN) || (r.body ?? "").includes(TOKEN) || r.url.includes("/api/v1/auth/"))).toEqual([]);
    });

    test(`${mode}: a page without a link offers no submittable form before the scripts run`, async ({ page }) => {
      if (mode === "before hydration") await holdScripts(page);
      const seen = requests(page);
      await page.goto("/en/verify-email");
      await page.waitForTimeout(500);

      await expect(page.locator("form button[type=submit]:enabled")).toHaveCount(0);
      expect(seen.filter((r) => r.method !== "GET" || r.url.includes("/api/v1/auth/"))).toEqual([]);
    });
  });
}

test("the hydrated forms are enabled POST forms and submit only through the API", async ({ page }) => {
  const api = await identityApi(page, { register: ok, "email/verify": activated, "email/resend": ok });
  const seen = requests(page);
  await open(page, "/en/signup");
  await expect(page.locator("[data-signup-form] button[type=submit]")).toBeEnabled();
  await page.getByRole("textbox", { name: auth.en.signup.emailLabel }).fill(OWNER);
  await page.getByRole("button", { name: auth.en.signup.submit }).click();
  await expect(page.getByRole("heading", { level: 1, name: auth.en.acknowledgement.title })).toBeFocused();

  await open(page, `/en/verify-email#token=${TOKEN}`);
  await expect(page.locator("[data-completion-form]")).toHaveAttribute("method", "post");
  await fillCompletion(page);
  await page.getByRole("button", { name: auth.en.completion.submit }).click();
  await expect(page.getByRole("heading", { level: 1, name: auth.en.activated.title })).toBeFocused();

  await open(page, "/en/verify-email");
  const newLink = page.locator("[data-new-link-form]");
  await expect(newLink).toHaveAttribute("method", "post");
  await expect(newLink.locator("button[type=submit]")).toBeEnabled();

  expect(api.mutations().map((m) => m.path)).toEqual(["register", "email/verify"]);
  const navigations = seen.filter((r) => r.method !== "GET" && !r.url.includes("/api/v1/auth/"));
  expect(navigations).toEqual([]);
  expect(seen.filter((r) => r.url.includes("example.test") || r.url.includes(TOKEN) || r.url.includes("synthetic%20passphrase"))).toEqual([]);
});
