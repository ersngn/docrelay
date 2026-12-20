// I04-T02 (design note I04 §5.13; matrix UI-1, UI-2, UI-3, CS-1): two-step verification in the portal against the real
// Identity API, PostgreSQL, the Worker and Mailpit, in TR and EN. Enrolment from the account page (step-up, the QR code,
// the setup key, the first code, the recovery codes once), sign-in with a TOTP code and with a recovery code, a dead
// challenge, the session list and revocation, and turning MFA off. TOTP codes are computed here from the setup key the
// page shows (RFC 6238, HMAC-SHA1, 6 digits, 30 s); each test uses at most the current and the next step (the API's
// ±1 tolerance), and recovery codes after that, so nothing waits for the clock. Secrets, codes and cookies are compared
// in memory only and never logged or printed. Synthetic data only.
import { createHash, createHmac, randomUUID } from "node:crypto";

import { expect, test, type Browser, type BrowserContext, type Page, type TestInfo } from "@playwright/test";

import { runAxe } from "../e2e/support.ts";
import { account } from "../lib/i18n/messages/account.ts";
import { auth } from "../lib/i18n/messages/auth.ts";
import { shell } from "../lib/i18n/messages/shell.ts";

const MAILPIT = process.env.DOCRELAY_E2E_MAILPIT_API ?? "";
const PORTAL = "http://127.0.0.1:3202";
const PASSPHRASE = "a long synthetic passphrase";
const SESSION_COOKIE = "__Host-dr-business";
const CHALLENGE_COOKIE = "__Host-dr-mfa";
type Locale = "tr" | "en";

test.skip(!MAILPIT || !process.env.DOCRELAY_API_ORIGIN, "needs the identity-e2e job's API, Worker and Mailpit");

/** One client address per test and device (the edge's X-Forwarded-For), so per-client limits never couple tests. */
async function asClient(context: BrowserContext, testInfo: TestInfo, device = "a") {
  const digest = createHash("sha256").update(`mfa/${device}/` + testInfo.titlePath.join("/")).digest();
  await context.setExtraHTTPHeaders({ "X-Forwarded-Proto": "https", "X-Forwarded-For": `198.19.${digest[0]}.${digest[1]}` });
}

async function verificationLink(address: string): Promise<string> {
  let id = "";
  await expect
    .poll(
      async () => {
        const response = await fetch(`${MAILPIT}/api/v1/search?query=${encodeURIComponent(`to:"${address}"`)}`);
        return (id = ((await response.json()) as { messages: { ID: string }[] }).messages[0]?.ID ?? "");
      },
      { timeout: 60_000, intervals: [500, 1_000, 2_000] },
    )
    .not.toBe("");
  const text = ((await (await fetch(`${MAILPIT}/api/v1/message/${id}`)).json()) as { Text: string }).Text;
  const match = text.match(/https?:\/\/\S+\/verify-email#token=[A-Za-z0-9_-]+/);
  expect(match, "the email carries a verification link").not.toBeNull();
  return match![0];
}

async function activatedAccount(page: Page, locale: Locale): Promise<string> {
  const address = `e2e-mfa-${randomUUID()}@example.test`;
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

/** The password step; returns the API's status. */
async function passwordStep(page: Page, locale: Locale, address: string) {
  const copy = auth[locale].signIn;
  if (!new URL(page.url()).pathname.endsWith("/login")) await page.goto(`/${locale}/login`);
  await page.getByRole("textbox", { name: copy.emailLabel }).fill(address);
  await page.getByRole("textbox", { name: copy.passwordLabel, exact: true }).fill(PASSPHRASE);
  const answered = page.waitForResponse((r) => r.request().method() === "POST" && new URL(r.url()).pathname === "/api/v1/auth/session");
  await page.getByRole("button", { name: copy.submit }).click();
  return (await answered).status();
}

async function secondStep(page: Page, locale: Locale, code: string, { recovery = false } = {}) {
  const copy = auth[locale].secondFactor;
  await expect(page.getByRole("heading", { level: 1, name: copy.title })).toBeFocused();
  if (recovery) await page.getByRole("button", { name: copy.useRecovery }).click();
  await page.getByRole("textbox", { name: recovery ? copy.recoveryLabel : copy.codeLabel }).fill(code);
  const answered = page.waitForResponse((r) => r.request().method() === "POST" && new URL(r.url()).pathname === "/api/v1/auth/mfa/verify");
  await page.getByRole("button", { name: copy.submit }).click();
  return (await answered).status();
}

function base32(text: string): Buffer {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  const bytes: number[] = [];
  let buffer = 0;
  let bits = 0;
  for (const character of text.replace(/=+$/, "").toUpperCase()) {
    buffer = (buffer << 5) | alphabet.indexOf(character);
    bits += 5;
    if (bits >= 8) {
      bytes.push((buffer >> (bits - 8)) & 0xff);
      bits -= 8;
    }
  }
  return Buffer.from(bytes);
}

/** RFC 6238 (HMAC-SHA1, 6 digits) for a 30-second step. */
function totp(secret: string, step: number): string {
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(step));
  const digest = createHmac("sha1", base32(secret)).update(counter).digest();
  const offset = digest[digest.length - 1]! & 0x0f;
  return String((digest.readUInt32BE(offset) & 0x7fffffff) % 1_000_000).padStart(6, "0");
}

const nowStep = () => Math.floor(Date.now() / 30_000);
const mfaState = (page: Page, state: "on" | "off") => page.locator(`[data-mfa-settings] [data-mfa-state=${state}]`);

async function stepUp(page: Page, locale: Locale) {
  const copy = account[locale].stepUp;
  const dialog = page.getByRole("dialog", { name: copy.title });
  await dialog.getByRole("textbox", { name: copy.passwordLabel, exact: true }).fill(PASSPHRASE);
  await dialog.getByRole("button", { name: copy.submit }).click();
}

/** Enrolment from the account page; returns the setup key, the recovery codes and the TOTP step used. */
async function enrol(page: Page, locale: Locale, testInfo: TestInfo, { failReload = false, leave = false } = {}) {
  const copy = account[locale];
  await expect(mfaState(page, "off")).toBeVisible();
  await page.getByRole("button", { name: copy.mfa.setUp }).click();
  await stepUp(page, locale);
  const setup = page.getByRole("dialog", { name: copy.setup.title });
  await expect(setup.getByRole("img", { name: copy.setup.qrLabel })).toBeVisible();
  await expect(setup.locator("[data-qr-code] path")).toHaveCount(1);
  expect(await runAxe(page), `axe: setup dialog ${locale}`).toEqual([]);
  await page.screenshot({ path: testInfo.outputPath(`setup-${locale}.png`) }); // synthetic QR and key only (not published)
  const secret = (await setup.locator("[data-setup-key]").innerText()).replace(/\s+/g, "");
  expect(/^[A-Z2-7]{16,}$/.test(secret), "the setup key is Base32").toBe(true); // never print the key

  // A wrong first code is refused and nothing is enabled; the right one turns MFA on.
  const step = nowStep();
  const wrong = totp(secret, step + 5);
  await setup.getByRole("textbox", { name: copy.setup.codeLabel }).fill(wrong);
  await setup.getByRole("button", { name: copy.setup.confirm }).click();
  await expect(setup.getByText(copy.setup.wrongCode)).toBeVisible();
  if (failReload) {
    // The status reload right after the confirmation fails once: the codes must survive it (review F2).
    let failed = false;
    await page.route("**/api/v1/me/mfa", async (route) => {
      if (failed) return route.continue();
      failed = true;
      await route.fulfill({ status: 503, contentType: "application/problem+json", body: '{"code":"SERVICE_UNAVAILABLE"}' });
    });
  }
  await setup.getByRole("textbox", { name: copy.setup.codeLabel }).fill(totp(secret, step));
  await setup.getByRole("button", { name: copy.setup.confirm }).click();

  const codesDialog = page.getByRole("dialog", { name: copy.codes.title });
  await expect(codesDialog.locator("[data-recovery-codes] li")).toHaveCount(10);
  const codes = (await codesDialog.locator("[data-recovery-codes] li").allInnerTexts()).map((code) => code.trim());
  expect(codes).toHaveLength(10);
  expect(codes.every((code) => /^[A-Za-z0-9_-]{12}$/.test(code)), "recovery code shape").toBe(true); // never print a code
  expect(await runAxe(page), `axe: recovery codes ${locale}`).toEqual([]);
  const done = codesDialog.getByRole("button", { name: copy.codes.done });
  await expect(done).toBeDisabled();
  // Before the acknowledgement nothing closes the dialog: Escape, the overlay, the close button (review F1).
  await page.keyboard.press("Escape");
  await page.mouse.click(5, 5);
  await codesDialog.getByRole("button", { name: copy.close }).click();
  await expect(codesDialog).toBeVisible();
  await expect(codesDialog.getByText(copy.codes.closeBlocked)).toBeVisible();
  await expect(codesDialog.locator("[data-recovery-codes] li")).toHaveCount(10);
  if (leave) {
    // Leaving and coming back (back/forward cache or a reload) never shows the codes again (security review L-1).
    await page.goto("/en/workspaces");
    await page.goBack();
    await expect(page.locator("[data-mfa-settings]")).toBeVisible();
    await expect(page.locator("[data-recovery-codes]")).toHaveCount(0);
    await expect(page.locator("[data-setup-key]")).toHaveCount(0);
    expect((await page.content()).includes(codes[0]!), "no code in the restored page").toBe(false);
    return { secret, codes, step };
  }
  const download = page.waitForEvent("download");
  await codesDialog.getByRole("button", { name: copy.codes.download }).click();
  const file = await download;
  expect(file.suggestedFilename()).toBe(copy.codes.fileName);
  expect(file.url()).toMatch(/^blob:/);
  await codesDialog.getByRole("checkbox", { name: copy.codes.acknowledge }).click();
  await done.click();
  if (failReload) {
    await page.unroute("**/api/v1/me/mfa");
    await page.getByRole("button", { name: copy.retry }).click();
  }
  await expect(mfaState(page, "on")).toBeVisible();
  if (!failReload) await expect(page.locator("[data-account-security] [role=status]")).toHaveText(copy.mfa.enabled);
  return { secret, codes, step };
}

async function device(browser: Browser, testInfo: TestInfo, name: string) {
  const context = await browser.newContext({ baseURL: PORTAL });
  await asClient(context, testInfo, name);
  return { context, page: await context.newPage() };
}

for (const locale of ["tr", "en"] as const) {
  test(`M1 ${locale}: enrol with QR and key → codes once → TOTP and recovery sign-in → sessions → turn off`, async ({ page, context, browser }, testInfo) => {
    test.setTimeout(120_000);
    await asClient(context, testInfo);
    const copy = account[locale];
    const requests: string[] = [];
    page.on("request", (request) => requests.push(`${request.url()}\n${request.postData() ?? ""}`));

    const address = await activatedAccount(page, locale);
    expect(await passwordStep(page, locale, address)).toBe(200);
    await page.waitForURL(new RegExp(`/${locale}/(workspaces|onboarding)$`));
    await page.getByRole("link", { name: shell[locale].account }).click();
    await page.waitForURL(`${PORTAL}/${locale}/account`);
    const reload = await page.reload();
    expect(reload?.headers()["cache-control"] ?? "").toMatch(/no-store/);
    await expect(page.getByRole("heading", { level: 1, name: copy.title })).toBeVisible();
    await expect(page.locator("[data-session-list] [data-session=current]")).toHaveCount(1);
    expect(await runAxe(page), `axe: account ${locale}`).toEqual([]);

    const { secret, codes, step } = await enrol(page, locale, testInfo, { failReload: locale === "en" });

    // UI-2/UI-3: the URI, the key and the codes never left the page in a request, a URL or web storage, and are gone
    // from the DOM once the dialogs closed.
    for (const value of [secret, ...codes, "otpauth://"]) {
      expect(requests.some((text) => text.includes(value)), "no request carries the URI, the key or a code").toBe(false);
    }
    expect(page.url().includes(secret), "the page URL holds no key").toBe(false);
    const storage = await page.evaluate(() => JSON.stringify([Object.entries(localStorage), Object.entries(sessionStorage)]));
    for (const value of [secret, codes[0]!, "otpauth"]) expect(storage.includes(value)).toBe(false);
    const html = await page.content();
    for (const value of [secret, codes[0]!, "otpauth"]) expect(html.includes(value)).toBe(false);

    // UI-1: another device signs in with the password and the next TOTP step.
    const second = await device(browser, testInfo, "b");
    expect(await passwordStep(second.page, locale, address)).toBe(200);
    expect(await second.context.cookies()).toContainEqual(expect.objectContaining({ name: CHALLENGE_COOKIE, httpOnly: true, sameSite: "Strict" }));
    expect((await second.context.cookies()).some((c) => c.name === SESSION_COOKIE)).toBe(false);
    expect(await runAxe(second.page), `axe: second step ${locale}`).toEqual([]);
    expect(await secondStep(second.page, locale, totp(secret, step + 1))).toBe(200);
    await second.page.waitForURL(new RegExp(`/${locale}/(workspaces|onboarding)$`));
    expect((await second.context.cookies()).some((c) => c.name === CHALLENGE_COOKIE)).toBe(false);

    // UI-1: a third device with a recovery code (case-sensitive, spaces removed).
    const third = await device(browser, testInfo, "c");
    expect(await passwordStep(third.page, locale, address)).toBe(200);
    expect(await secondStep(third.page, locale, ` ${codes[0]!.slice(0, 6)} ${codes[0]!.slice(6)} `, { recovery: true })).toBe(200);
    await third.page.waitForURL(new RegExp(`/${locale}/(workspaces|onboarding)$`));

    // Sessions: three, this one marked; revoking the third device ends its session there.
    await page.reload();
    await expect(page.locator("[data-session-list] [data-session]")).toHaveCount(3);
    await expect(page.locator("[data-session-list] [data-session=current]")).toHaveCount(1);
    // Newest first: the third device's session is the first of the others.
    const others = page.locator("[data-session-list] [data-session=other]");
    await others.first().getByRole("button", { name: copy.sessions.signOut }).click();
    await expect(page.locator("[data-account-security] [role=status]")).toHaveText(copy.sessions.signedOut);
    await expect(page.locator("[data-session-list] [data-session]")).toHaveCount(2);
    await third.page.goto(`/${locale}/account`);
    await third.page.waitForURL(new RegExp(`/${locale}/login\\?`));

    // Turn off with a recovery code (CS-1: the session rotated at enrolment; a fresh CSRF token is used without a reload
    // of the page's client). Other devices are signed out.
    await page.getByRole("button", { name: copy.mfa.turnOff }).click();
    await stepUp(page, locale);
    const disable = page.getByRole("dialog", { name: copy.disable.title });
    await disable.getByRole("textbox", { name: copy.disable.codeLabel }).fill("AAAAAAAAAAAA");
    await disable.getByRole("button", { name: copy.disable.submit }).click();
    await expect(disable.getByText(copy.disable.wrong)).toBeVisible();
    await disable.getByRole("textbox", { name: copy.disable.codeLabel }).fill(codes[1]!);
    await disable.getByRole("button", { name: copy.disable.submit }).click();
    await expect(mfaState(page, "off")).toBeVisible();
    await expect(page.locator("[data-account-security] [role=status]")).toHaveText(copy.mfa.disabled);
    await expect(page.locator("[data-session-list] [data-session]")).toHaveCount(1);
    await second.page.goto(`/${locale}/account`);
    await second.page.waitForURL(new RegExp(`/${locale}/login\\?`));

    // Without MFA the password alone signs in again; signing out of this device from the list ends it here.
    const fourth = await device(browser, testInfo, "d");
    expect(await passwordStep(fourth.page, locale, address)).toBe(200);
    await fourth.page.waitForURL(new RegExp(`/${locale}/(workspaces|onboarding)$`));
    await page.locator("[data-session-list] [data-session=current]").getByRole("button", { name: copy.sessions.signOut }).click();
    await page.waitForURL(new RegExp(`/${locale}/login\\?`));
    expect((await context.cookies()).some((c) => c.name === SESSION_COOKIE)).toBe(false);

    for (const other of [second, third, fourth]) await other.context.close();
  });
}

test("M2: a dead challenge returns to the password step; a refused code keeps the step and says so", async ({ page, context, browser }, testInfo) => {
  test.setTimeout(120_000);
  await asClient(context, testInfo);
  const address = await activatedAccount(page, "en");
  expect(await passwordStep(page, "en", address)).toBe(200);
  await page.waitForURL(/\/en\/(workspaces|onboarding)$/);
  await page.goto("/en/account");
  await enrol(page, "en", testInfo, { leave: true });

  const other = await device(browser, testInfo, "b");
  expect(await passwordStep(other.page, "en", address)).toBe(200);
  const copy = auth.en.secondFactor;
  await other.page.getByRole("button", { name: copy.useRecovery }).click();
  const field = other.page.getByRole("textbox", { name: copy.recoveryLabel });
  await expect(field).toBeFocused(); // the switched field takes the focus (review F7)
  for (let attempt = 0; attempt < 4; attempt += 1) {
    await field.fill(`AAAAAAAAAAA${attempt}`);
    await other.page.getByRole("button", { name: copy.submit }).click();
    await expect(other.page.getByText(copy.invalidCode)).toBeVisible();
    await expect(field).toHaveValue("");
  }
  await field.fill("AAAAAAAAAAA4");
  await other.page.getByRole("button", { name: copy.submit }).click();
  await expect(other.page.getByText(copy.restarted)).toBeVisible();
  await expect(other.page.getByRole("textbox", { name: auth.en.signIn.passwordLabel, exact: true })).toHaveValue("");
  expect((await other.context.cookies()).some((c) => c.name === CHALLENGE_COOKIE), "the terminal failure deleted the challenge cookie").toBe(false);
  expect((await other.context.cookies()).some((c) => c.name === SESSION_COOKIE)).toBe(false);
  await other.context.close();
});
