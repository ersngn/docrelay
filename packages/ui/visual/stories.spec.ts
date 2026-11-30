import { existsSync, readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { fileURLToPath } from "node:url";

import { expect, test, type Page } from "@playwright/test";

import { DOCRELAY_WIDTHS } from "../.storybook/viewports";

const require = createRequire(import.meta.url);
const AXE = require.resolve("axe-core/axe.min.js");

const THEMES = ["light", "dark"] as const;
const LOCALES = ["tr", "en"] as const;
const WCAG_TAGS = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"];

type IndexEntry = { id: string; type: string; title: string; name: string; tags?: string[] };

/**
 * Story list from the built Storybook's index.json, read at collection time so every
 * story × theme × locale × width becomes its own independently reported, bounded test.
 */
function loadStories(): IndexEntry[] {
  const indexPath = fileURLToPath(new URL("../storybook-static/index.json", import.meta.url));
  if (!existsSync(indexPath)) {
    throw new Error("storybook-static/index.json is missing: run `pnpm --filter @docrelay/ui build-storybook` first.");
  }
  const index = JSON.parse(readFileSync(indexPath, "utf8")) as { entries: Record<string, IndexEntry> };
  const stories = Object.values(index.entries).filter((e) => e.type === "story" && !e.tags?.includes("no-visual"));
  if (stories.length === 0) throw new Error("The Storybook index contains no stories.");
  return stories;
}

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

async function openStory(page: Page, id: string, theme: string, locale: string, width: number) {
  await page.setViewportSize({ width, height: width < 768 ? 844 : 900 });
  await page.goto(`/iframe.html?id=${id}&viewMode=story&globals=theme:${theme};locale:${locale}`);
  await page.locator("#storybook-root > *").first().waitFor();
  await page.evaluate(() => document.fonts.ready);
  await expect(page.locator("html")).toHaveAttribute("data-theme", theme);
  await expect(page.locator("html")).toHaveAttribute("lang", locale);
}

for (const story of loadStories()) {
  test.describe(`${story.title} / ${story.name}`, () => {
    for (const theme of THEMES) {
      for (const locale of LOCALES) {
        for (const width of DOCRELAY_WIDTHS) {
          test(`${theme} ${locale} ${width}px: renders, no overflow, axe clean, matches baseline`, async ({ page }) => {
            await openStory(page, story.id, theme, locale, width);

            // No horizontal overflow at any approved width (F05: 320px mobile overflow).
            const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
            expect(overflow, "horizontal overflow (px)").toBeLessThanOrEqual(0);

            expect(await runAxe(page), "axe violations").toEqual([]);

            await expect(page).toHaveScreenshot(`${story.id}--${theme}-${locale}-${width}.png`, { fullPage: true });
          });
        }
      }
    }
  });
}

test.describe("keyboard focus", () => {
  for (const theme of THEMES) {
    for (const locale of LOCALES) {
      test(`${theme} ${locale}: focus sample shows a visible focus indicator`, async ({ page }) => {
        await openStory(page, "foundations-tokens--default", theme, locale, 390);
        await page.keyboard.press("Tab");
        const focused = page.getByRole("button");
        await expect(focused).toBeFocused();
        const style = await focused.evaluate((el) => {
          const s = getComputedStyle(el);
          return { outline: s.outlineStyle, width: parseFloat(s.outlineWidth) };
        });
        expect(style.outline).not.toBe("none");
        expect(style.width).toBeGreaterThanOrEqual(2);
      });
    }
  }
});
