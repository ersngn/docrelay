// F05-T02 shell behaviour per approved breakpoint (real viewports; no screenshots here — the Matrix
// stories cover rendering in visual/stories.spec.ts). Synthetic story content only.
import { expect, test, type Page } from "@playwright/test";

const STORY = "shell-appshell--matrix";
const NAV = "Çalışma alanı menüsü";

async function open(page: Page, width: number) {
  await page.setViewportSize({ width, height: width < 768 ? 844 : 900 });
  await page.goto(`/iframe.html?id=${STORY}&viewMode=story&globals=theme:light;locale:tr`);
  await page.getByRole("main").waitFor();
}

const visibleNav = (page: Page) => page.getByRole("navigation", { name: NAV });

test.describe("mobile (390 px): navigation is a drawer", () => {
  test("menu button opens a focus-trapped drawer; Escape restores focus", async ({ page }) => {
    await open(page, 390);
    await expect(visibleNav(page)).toHaveCount(0);
    const menu = page.getByRole("button", { name: "Menüyü aç" });
    await expect(menu).toHaveAttribute("aria-expanded", "false");
    await menu.focus();
    await page.keyboard.press("Enter");
    const drawer = page.getByRole("dialog", { name: NAV });
    await expect(drawer).toBeVisible();
    // The page behind a modal drawer is aria-hidden (correct), so check the trigger structurally.
    await expect(page.locator('header button[aria-haspopup="dialog"]')).toHaveAttribute("aria-expanded", "true");
    await expect(drawer.getByRole("navigation", { name: NAV }).getByRole("link")).toHaveCount(12);
    await expect.poll(() => page.evaluate(() => !!document.activeElement?.closest("[role=dialog]"))).toBe(true);
    for (let i = 0; i < 15; i++) {
      await page.keyboard.press("Tab");
      expect(await page.evaluate(() => !!document.activeElement?.closest("[role=dialog]")), "focus stays in the drawer").toBe(true);
    }
    await page.keyboard.press("Escape");
    await expect(drawer).toHaveCount(0);
    await expect(menu).toBeFocused();
  });

  test("choosing a destination closes the drawer", async ({ page }) => {
    await open(page, 390);
    await page.getByRole("button", { name: "Menüyü aç" }).click();
    const drawer = page.getByRole("dialog", { name: NAV });
    await drawer.getByRole("link", { name: "Kişiler" }).click();
    await expect(drawer).toHaveCount(0);
  });

  test("320 px: the open drawer fits without horizontal overflow", async ({ page }) => {
    await open(page, 320);
    await page.getByRole("button", { name: "Menüyü aç" }).click();
    await expect(page.getByRole("dialog", { name: NAV })).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);
  });

  test("growing to tablet width closes an open drawer (one navigation at a time)", async ({ page }) => {
    await open(page, 390);
    await page.getByRole("button", { name: "Menüyü aç" }).click();
    await expect(page.getByRole("dialog", { name: NAV })).toBeVisible();
    await page.setViewportSize({ width: 800, height: 900 });
    await expect(page.getByRole("dialog", { name: NAV })).toHaveCount(0);
    await expect(visibleNav(page)).toHaveCount(1);
  });
});

test.describe("tablet (768 px): collapsible sidebar", () => {
  test("sidebar is visible and collapses to an icon rail with accessible names", async ({ page }) => {
    await open(page, 768);
    await expect(page.getByRole("button", { name: "Menüyü aç" })).toBeHidden();
    const nav = visibleNav(page);
    await expect(nav).toBeVisible();
    const toggle = page.getByRole("button", { name: "Menüyü daralt" });
    await expect(toggle).toHaveAttribute("aria-expanded", "true");
    await expect(toggle).toHaveAttribute("aria-controls", /.+/);
    const label = nav.getByRole("link", { name: "Kişiler" }).locator("span");
    expect((await label.boundingBox())!.width).toBeGreaterThan(1);

    await toggle.focus();
    await page.keyboard.press("Enter");
    const expand = page.getByRole("button", { name: "Menüyü genişlet" });
    await expect(expand).toHaveAttribute("aria-expanded", "false");
    await expect(expand).toBeFocused();
    expect((await label.boundingBox())?.width ?? 0).toBeLessThanOrEqual(1);
    await expect(nav.getByRole("link", { name: "Kişiler" })).toBeVisible();
    const railWidth = (await page.locator("aside").boundingBox())!.width;
    expect(railWidth).toBeLessThanOrEqual(80);
  });
});

test.describe("desktop (1440 px): fixed sidebar", () => {
  test("240 px sidebar, no menu or collapse control, logical focus order", async ({ page }) => {
    await open(page, 1440);
    await expect(page.getByRole("button", { name: "Menüyü aç" })).toBeHidden();
    await expect(page.getByRole("button", { name: "Menüyü daralt" })).toBeHidden();
    expect(Math.round((await page.locator("aside").boundingBox())!.width)).toBe(240);
    await page.keyboard.press("Tab");
    await expect(page.getByRole("link", { name: "Ana içeriğe geç" })).toBeFocused();
    await page.keyboard.press("Tab");
    await expect(visibleNav(page).getByRole("link").first()).toBeFocused();
  });
});
