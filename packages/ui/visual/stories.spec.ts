import { createRequire } from "node:module";

import { expect, test } from "@playwright/test";

import { DOCRELAY_WIDTHS } from "../.storybook/viewports";

const require = createRequire(import.meta.url);
const AXE = require.resolve("axe-core/axe.min.js");

type IndexEntry = { id: string; type: string; tags?: string[] };

const THEMES = ["light", "dark"] as const;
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

          await page.addScriptTag({ path: AXE });
          const violations = await page.evaluate(async () => {
            // @ts-expect-error axe is injected above
            const result = await window.axe.run("#storybook-root", { runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"] } });
            return result.violations.map((v: { id: string; nodes: unknown[] }) => `${v.id} (${v.nodes.length})`);
          });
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
