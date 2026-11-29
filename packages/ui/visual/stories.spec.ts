import { createRequire } from "node:module";

import { expect, test, type Page } from "@playwright/test";

import { DOCRELAY_WIDTHS } from "../.storybook/viewports";

const require = createRequire(import.meta.url);
const AXE = require.resolve("axe-core/axe.min.js");

type IndexEntry = { id: string; type: string; tags?: string[] };

const THEMES = ["light", "dark"] as const;
const WCAG_TAGS = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"];

/**
 * Runs axe on the story root. Storybook's a11y addon also runs axe in the same window, and axe
 * refuses concurrent runs, so this waits for that run to finish and retries (never skips).
 */
async function runAxe(page: Page): Promise<string[]> {
  if (!(await page.evaluate(() => "axe" in window))) {
    await page.addScriptTag({ path: AXE });
  }
  for (let attempt = 0; attempt < 50; attempt++) {
    const outcome = await page.evaluate(async (tags) => {
      try {
        // @ts-expect-error axe is provided by the addon or injected above
        const result = await window.axe.run("#storybook-root", { runOnly: { type: "tag", values: tags } });
        return { violations: result.violations.map((v: { id: string; nodes: unknown[] }) => `${v.id} (${v.nodes.length})`) };
      } catch (error) {
        return { busy: String(error).includes("already running"), error: String(error) };
      }
    }, WCAG_TAGS);
    if ("violations" in outcome) return outcome.violations as string[];
    if (!outcome.busy) throw new Error(outcome.error);
    await page.waitForTimeout(100);
  }
  throw new Error("axe stayed busy for 5 s");
}
const LOCALES = ["tr", "en"] as const;

test("every story renders, passes axe and matches its baseline at all approved widths", async ({ page, request }) => {
  const index = (await (await request.get("/index.json")).json()) as { entries: Record<string, IndexEntry> };
  const stories = Object.values(index.entries).filter((e) => e.type === "story" && !e.tags?.includes("no-visual"));
  expect(stories.length).toBeGreaterThan(0);

  for (const story of stories) {
    for (const theme of THEMES) {
      for (const locale of LOCALES) {
        for (const width of DOCRELAY_WIDTHS) {
          await page.setViewportSize({ width, height: width < 768 ? 844 : 900 });
          await page.goto(`/iframe.html?id=${story.id}&viewMode=story&globals=theme:${theme};locale:${locale}`);
          await page.locator("#storybook-root > *").first().waitFor();
          await page.evaluate(() => document.fonts.ready);
          await expect(page.locator("html")).toHaveAttribute("data-theme", theme);
          await expect(page.locator("html")).toHaveAttribute("lang", locale);

          // No horizontal overflow at any approved width (F05: 320px mobile overflow).
          const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
          expect(overflow, `${story.id} ${theme} ${locale} ${width}px overflow`).toBeLessThanOrEqual(0);

          const violations = await runAxe(page);
          expect(violations, `${story.id} ${theme} ${locale} ${width}px`).toEqual([]);

          // Soft: one run records every missing/changed image (for review), then the test still fails.
          await expect.soft(page).toHaveScreenshot(`${story.id}--${theme}-${locale}-${width}.png`, { fullPage: true });
        }
      }
    }
  }
});

test("keyboard focus is visible on the focus sample", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto("/iframe.html?id=foundations-tokens--default&viewMode=story&globals=theme:light;locale:en");
  await page.locator("#storybook-root > *").first().waitFor();
  await page.keyboard.press("Tab");
  const focused = page.getByRole("button", { name: "Focus sample" });
  await expect(focused).toBeFocused();
  const outline = await focused.evaluate((el) => getComputedStyle(el).outlineStyle);
  expect(outline).not.toBe("none");
});
