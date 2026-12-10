import { expect, test, type Page } from "@playwright/test";

import { LOCALES, waitForHydration } from "./support.ts";

/*
 * Theme management (W01 D-14; F05 follow-up), driven through the real selector: Light, Dark, System (the default), live
 * operating-system changes, persistence across reloads and locales, invalid cookies, the first paint before hydration,
 * keyboard use and TR/EN names. Setting data-theme by hand proves nothing here.
 */
const html = (page: Page) => page.locator("html");

async function choose(page: Page, option: "light" | "dark" | "system") {
  await page.locator(`[data-theme-option=${option}]`).first().check({ force: true });
}

test("System is the default and follows the operating system live", async ({ page }) => {
  await page.emulateMedia({ colorScheme: "dark" });
  await page.goto("/en/login");
  await waitForHydration(page);
  await expect(html(page)).toHaveAttribute("data-theme", "dark");
  await expect(html(page)).toHaveAttribute("data-theme-preference", "system");
  await expect(page.locator("[data-theme-option=system]").first()).toBeChecked();
  await page.emulateMedia({ colorScheme: "light" });
  await expect(html(page)).toHaveAttribute("data-theme", "light");
  expect((await page.context().cookies()).some((c) => c.name === "dr-theme")).toBe(false);
});

test("an explicit choice persists across reload and locale switch and is never overwritten by the system", async ({ page }) => {
  await page.emulateMedia({ colorScheme: "light" });
  await page.goto("/en/login");
  await waitForHydration(page);
  await choose(page, "dark");
  await expect(html(page)).toHaveAttribute("data-theme", "dark");
  const cookie = (await page.context().cookies()).find((c) => c.name === "dr-theme");
  expect(cookie?.value).toBe("dark");
  expect(cookie?.httpOnly).toBe(false);
  expect(cookie?.sameSite).toBe("Lax");

  await page.emulateMedia({ colorScheme: "light" });
  await expect(html(page)).toHaveAttribute("data-theme", "dark"); // explicit beats system

  await page.reload();
  await expect(html(page)).toHaveAttribute("data-theme", "dark");
  await page.goto("/tr/signup");
  await expect(html(page)).toHaveAttribute("data-theme", "dark");
  await waitForHydration(page);
  await expect(page.locator("[data-theme-option=dark]").first()).toBeChecked();

  await choose(page, "light");
  await page.emulateMedia({ colorScheme: "dark" });
  await expect(html(page)).toHaveAttribute("data-theme", "light");
  await choose(page, "system");
  await expect(html(page)).toHaveAttribute("data-theme", "dark");
  expect((await page.context().cookies()).some((c) => c.name === "dr-theme")).toBe(false); // System removes the cookie
});

test("the first paint already has the stored theme, before any application script runs", async ({ page }) => {
  await page.context().addCookies([{ name: "dr-theme", value: "dark", domain: "127.0.0.1", path: "/" }]);
  await page.route("**/_next/static/chunks/**", (route) => route.abort()); // no React, no hydration
  await page.goto("/en");
  await expect(html(page)).toHaveAttribute("data-theme", "dark");
  await expect(page.locator("[data-theme-option]").first()).toBeDisabled(); // nothing pretends to work before hydration
});

test("the global 404 document applies the theme too", async ({ page }) => {
  await page.context().addCookies([{ name: "dr-theme", value: "dark", domain: "127.0.0.1", path: "/" }]);
  const response = await page.goto("/de/w/0f8fad5b-d9cb-469f-a165-70867728950e");
  expect(response?.status()).toBe(404);
  await expect(html(page)).toHaveAttribute("data-theme", "dark");
});

for (const value of ["DARK", "system", "<script>", "1"]) {
  test(`an invalid stored value (${value}) is System`, async ({ page }) => {
    await page.context().addCookies([{ name: "dr-theme", value: encodeURIComponent(value), domain: "127.0.0.1", path: "/" }]);
    await page.emulateMedia({ colorScheme: "light" });
    await page.goto("/en");
    await expect(html(page)).toHaveAttribute("data-theme-preference", "system");
    await expect(html(page)).toHaveAttribute("data-theme", "light");
  });
}

test("the selector is a keyboard radio group with a visible focus", async ({ page }) => {
  await page.emulateMedia({ colorScheme: "light" });
  await page.goto("/en/login");
  await waitForHydration(page);
  const system = page.locator("[data-theme-option=system]").first();
  await system.focus();
  await expect(system).toBeFocused();
  await page.keyboard.press("ArrowLeft"); // native radio group: arrows move and select
  await expect(page.locator("[data-theme-option=dark]").first()).toBeChecked();
  await expect(html(page)).toHaveAttribute("data-theme", "dark");
  const outline = await page.locator("[data-theme-selector] label:has(input:focus-visible)").first().evaluate((el) => getComputedStyle(el).outlineStyle);
  expect(outline).not.toBe("none");
});

for (const locale of LOCALES) {
  test(`${locale}: the theme options have localized accessible names and fit 320 px`, async ({ page }) => {
    await page.setViewportSize({ width: 320, height: 844 });
    await page.goto(`/${locale}/login`);
    await waitForHydration(page);
    const names = locale === "tr" ? ["Açık", "Koyu", "Sistem"] : ["Light", "Dark", "System"];
    for (const name of names) await expect(page.getByRole("radio", { name, exact: true })).toHaveCount(1);
    await expect(page.getByRole("group", { name: locale === "tr" ? "Tema" : "Theme" })).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  });
}

// TH-15: a page served by the runtime error boundary keeps the stored theme (fixture builds only, as in CI's e2e job).
test("the runtime error boundary applies the stored theme", async ({ page }) => {
  await page.context().addCookies([{ name: "dr-theme", value: "dark", domain: "127.0.0.1", path: "/" }]);
  const response = await page.goto("/en/e2e-fixtures/error");
  expect(response?.status()).toBe(500);
  await expect(html(page)).toHaveAttribute("data-theme", "dark");
});

// TH-16: if the before-paint script cannot load, the page still renders, in the light default, without an error.
test("a missing theme script leaves the light default and raises no page error", async ({ page }) => {
  const errors: string[] = [];
  page.on("pageerror", (error) => errors.push(error.message));
  await page.context().addCookies([{ name: "dr-theme", value: "dark", domain: "127.0.0.1", path: "/" }]);
  await page.route("**/theme-init.js", (route) => route.abort());
  await page.goto("/en");
  await page.getByRole("heading", { level: 1 }).first().waitFor();
  expect(await html(page).getAttribute("data-theme")).not.toBe("dark"); // nothing applied the stored choice before paint
  expect(await page.evaluate(() => getComputedStyle(document.body).backgroundColor)).not.toBe("");
  expect(errors).toEqual([]);
});
