// F05-T03 keyboard and focus across the portal frames (skip link, tab order, visible focus, Shift+Tab).
// Drawer focus trap/restoration and the collapsible rail live in the shared shells and are covered by
// packages/ui/visual/shell.spec.ts (allowed shells cannot render here until Identity exists).
import { expect, test, type Page } from "@playwright/test";

import { open, THEMES, WS } from "./support";

async function focusedInfo(page: Page) {
  return page.evaluate(() => {
    const el = document.activeElement as HTMLElement | null;
    const s = el ? getComputedStyle(el) : null;
    return { tag: el?.tagName.toLowerCase(), text: el?.innerText?.trim() ?? "", outline: s?.outlineStyle, width: s ? parseFloat(s.outlineWidth) : 0 };
  });
}

for (const [name, path, skip] of [
  ["business", `/tr/w/${WS}`, "Ana içeriğe geç"],
  ["recipient", "/en/r/request", "Skip to main content"],
  ["ops", "/en/ops", "Skip to main content"],
  ["not-found", "/tr/w/not-a-uuid", "Ana içeriğe geç"],
] as const) {
  test(`${name}: the skip link is the first tab stop, is visible and moves focus to main`, async ({ page }) => {
    await open(page, path, { width: 390, businessCookie: name === "business" });
    await page.keyboard.press("Tab");
    const link = page.getByRole("link", { name: skip });
    await expect(link).toBeFocused();
    await expect(link).toBeVisible();
    const box = await link.boundingBox();
    expect(box!.height).toBeGreaterThanOrEqual(44);
    await page.keyboard.press("Enter");
    await expect(page.getByRole("main")).toBeFocused();
  });
}

for (const theme of THEMES) {
  test(`${theme}: Tab and Shift+Tab walk the frame in order with a visible focus indicator`, async ({ page }) => {
    await open(page, "/en/ops", { theme });
    const forward: string[] = [];
    for (let i = 0; i < 2; i++) {
      await page.keyboard.press("Tab");
      const info = await focusedInfo(page);
      forward.push(info.text);
      expect(info.outline, `${info.text} has a focus outline`).not.toBe("none");
      expect(info.width).toBeGreaterThanOrEqual(2);
    }
    expect(forward).toEqual(["Skip to main content", "Türkçe"]);
    await page.keyboard.press("Shift+Tab");
    expect((await focusedInfo(page)).text).toBe("Skip to main content");
  });
}

test("the language switch is not hidden under the header and keeps a 44 px target at 320 px", async ({ page }) => {
  await open(page, `/tr/w/${WS}`, { width: 320, businessCookie: true });
  const button = page.getByRole("button", { name: "English" });
  await expect(button).toBeInViewport();
  const box = await button.boundingBox();
  expect(box!.height).toBeGreaterThanOrEqual(44);
  expect(box!.width).toBeGreaterThanOrEqual(44);
});

for (const width of [320, 768, 1440] as const) {
  test(`${width}px: the language switch keeps its icon and label on one line`, async ({ page }) => {
    await open(page, "/tr/ops", { width });
    const button = page.getByRole("button", { name: "English" });
    const [btn, icon] = [await button.boundingBox(), await button.locator("svg").boundingBox()];
    expect(btn!.height, "single-line control (sm 32 px, 44 px hit area on mobile)").toBeLessThanOrEqual(44);
    expect(icon!.x + icon!.width, "label sits beside the icon").toBeLessThan(btn!.x + btn!.width - 20);
  });
}
