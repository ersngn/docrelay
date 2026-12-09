// F05-T03 locale negotiation and switching in a real browser, across business, recipient and ops routes.
import { expect, test } from "@playwright/test";

import { open, TOKEN, waitForHydration, WS } from "./support";

test.describe("negotiation for '/'", () => {
  // Chromium derives Accept-Language from the browser locale (tr-TR -> "tr-TR,tr;q=0.9").
  test.use({ locale: "tr-TR" });

  test("Accept-Language chooses the locale when nothing is saved", async ({ page }) => {
    await page.goto("/");
    await expect(page).toHaveURL(/\/tr$/);
    await expect(page.locator("html")).toHaveAttribute("lang", "tr");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText("DocRelay portalı");
  });

  test("a saved choice wins over Accept-Language", async ({ page, context }) => {
    await context.addCookies([{ name: "dr_locale", value: "en", url: "http://127.0.0.1:3201" }]);
    await page.goto("/");
    await expect(page).toHaveURL(/\/en$/);
  });
});

test.describe("negotiation fallback", () => {
  test.use({ locale: "de-DE" });
  test("unsupported preferences fall back to en", async ({ page }) => {
    await page.goto("/");
    await expect(page).toHaveURL(/\/en$/);
  });
});

const SWITCHABLE = [
  { surface: "business", from: `/tr/w/${WS}`, to: `/en/w/${WS}`, heading: "Access can't be verified right now", businessCookie: true },
  { surface: "recipient session", from: "/tr/r/request", to: "/en/r/request", heading: "Access can't be verified right now" },
  { surface: "ops", from: "/tr/ops", to: "/en/ops", heading: "Access can't be verified right now" },
  { surface: "entry", from: "/tr", to: "/en", heading: "DocRelay portal" },
];

for (const s of SWITCHABLE) {
  test(`${s.surface}: the keyboard-operable switch keeps the route, updates lang and stores the choice`, async ({ page, context }) => {
    await open(page, s.from, { businessCookie: "businessCookie" in s });
    const button = page.getByRole("button", { name: "English" });
    await expect(button).toHaveAttribute("lang", "en");
    await expect(button).toHaveAccessibleDescription("Change the interface language to English");
    await button.focus();
    await page.keyboard.press("Enter");
    await expect(page).toHaveURL(new RegExp(`${s.to.replace(/[/-]/g, "\\$&")}$`));
    await expect(page.locator("html")).toHaveAttribute("lang", "en");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(s.heading);
    const cookie = (await context.cookies()).find((c) => c.name === "dr_locale");
    expect(cookie?.value).toBe("en");
    expect(cookie?.sameSite).toBe("Lax");
    // And back with Space.
    await waitForHydration(page);
    await page.getByRole("button", { name: "Türkçe" }).focus();
    await page.keyboard.press("Space");
    await expect(page).toHaveURL(new RegExp(`${s.from.replace(/[/-]/g, "\\$&")}$`));
    await expect(page.locator("html")).toHaveAttribute("lang", "tr");
  });
}

test("switching keeps the query and hash of the current route", async ({ page }) => {
  await open(page, "/tr/ops?view=compact#jobs");
  await page.getByRole("button", { name: "English" }).click();
  await expect(page).toHaveURL(/\/en\/ops\?view=compact#jobs$/);
});

test("switching never grants access: the destination re-runs its guard and still fails closed", async ({ page }) => {
  await open(page, `/tr/w/${WS}`, { businessCookie: true });
  await page.getByRole("button", { name: "English" }).click();
  await expect(page.locator("[data-access-state=unavailable]")).toBeVisible();
  await expect(page.getByRole("navigation")).toHaveCount(0);
});

test("recipient token routes offer no switch and never put the token into the page", async ({ page }) => {
  await open(page, `/tr/r/${TOKEN}`);
  await expect(page.locator("[data-locale-switch]")).toHaveCount(0);
  const attrs = await page.evaluate((t) => [...document.querySelectorAll("*")].flatMap((el) => [...el.attributes].filter((a) => a.value.includes(t)).map((a) => `${el.tagName}.${a.name}`)), TOKEN);
  expect(attrs).toEqual([]);
  expect(await page.locator("body").innerText()).not.toContain(TOKEN);
});

test("no switch renders a workspace id into the page", async ({ page }) => {
  await open(page, `/en/w/${WS}`, { businessCookie: true });
  const attrs = await page.evaluate((id) => [...document.querySelectorAll("*")].flatMap((el) => [...el.attributes].filter((a) => a.value.includes(id)).map((a) => `${el.tagName}.${a.name}`)), WS);
  expect(attrs).toEqual([]);
});

test("unknown locale segments are a bilingual 404, never redirected", async ({ page }) => {
  for (const path of ["/de", `/de/w/${WS}`, "/xx/ops", `/fr/r/${TOKEN}`]) {
    const res = await page.goto(path);
    expect(res?.status(), path).toBe(404);
    await expect(page).toHaveURL(new RegExp(`${path.replace(/[/-]/g, "\\$&")}$`));
    await expect(page.getByRole("heading", { level: 1 })).toHaveText("Bu sayfa bulunamadı");
    await expect(page.getByRole("heading", { level: 2 })).toHaveText("This page can't be found");
    await expect(page.locator("[lang=tr]").first()).toContainText("Bu sayfa bulunamadı");
  }
});

test("on recipient routes the switch drops query and hash (security review L1)", async ({ page }) => {
  await open(page, "/tr/r/request?grant=synthetic#t=synthetic");
  await page.getByRole("button", { name: "English" }).click();
  await expect(page).toHaveURL(/\/en\/r\/request$/);
});
