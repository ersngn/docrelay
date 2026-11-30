import { existsSync, readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { fileURLToPath } from "node:url";

import { expect, test, type Page } from "@playwright/test";

import { LOCALES, snapshotName, THEMES, visualStories, WIDTHS, type IndexEntry, type StorybookIndex } from "./matrix.ts";

const require = createRequire(import.meta.url);
const AXE = require.resolve("axe-core/axe.min.js");

const WCAG_TAGS = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"];
const BASELINE_DIR = fileURLToPath(new URL("../../../tests/fixtures/synthetic/ui-visual/", import.meta.url));

/**
 * UI_VISUAL_SCOPE=existing (normal CI): generate matrix tests only for baselines that exist. Missing
 * ones are reported, and fail the job, through the fast preflight (visual/check-baselines.ts), so a
 * bootstrap never renders the whole matrix just to fail on absent files. Unset (local runs, candidate
 * renders): every story × theme × locale × width.
 */
const ONLY_EXISTING = process.env.UI_VISUAL_SCOPE === "existing" && !process.env.UI_VISUAL_CANDIDATES_DIR;

/**
 * Story list from the built Storybook's index.json, read at collection time so every
 * story × theme × locale × width becomes its own independently reported, bounded test.
 */
function loadStories(): IndexEntry[] {
  const indexPath = fileURLToPath(new URL("../storybook-static/index.json", import.meta.url));
  if (!existsSync(indexPath)) {
    throw new Error("storybook-static/index.json is missing: run `pnpm --filter @docrelay/ui build-storybook` first.");
  }
  const stories = visualStories(JSON.parse(readFileSync(indexPath, "utf8")) as StorybookIndex);
  if (stories.length === 0) throw new Error("The Storybook index contains no stories.");
  return stories;
}

/**
 * Runs axe on the whole document (portalled Dialog/Drawer/Toast content lives outside the story
 * root), excluding only Storybook's own elements, the same context as the a11y addon. Storybook's
 * addon also runs axe in this window and axe refuses concurrent runs, so this waits and retries
 * (never skips).
 */
async function runAxe(page: Page): Promise<string[]> {
  if (!(await page.evaluate(() => "axe" in window))) {
    await page.addScriptTag({ path: AXE });
  }
  for (let attempt = 0; attempt < 50; attempt++) {
    const outcome = await page.evaluate(async (tags) => {
      try {
        // @ts-expect-error axe is provided by the addon or injected above
        const result = await window.axe.run({ include: [document.body], exclude: [[".sb-wrapper"], ["#storybook-docs"], ["#storybook-highlights-root"]] }, { runOnly: { type: "tag", values: tags } });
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
        for (const width of WIDTHS) {
          const name = snapshotName(story.id, theme, locale, width);
          if (ONLY_EXISTING && !existsSync(`${BASELINE_DIR}${name}`)) continue;
          test(`${theme} ${locale} ${width}px: renders, no overflow, axe clean, matches baseline`, async ({ page }) => {
            await openStory(page, story.id, theme, locale, width);

            // No horizontal overflow at any approved width (F05: 320px mobile overflow).
            const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
            expect(overflow, "horizontal overflow (px)").toBeLessThanOrEqual(0);

            expect(await runAxe(page), "axe violations").toEqual([]);

            await expect(page).toHaveScreenshot(name, { fullPage: true });
          });
        }
      }
    }
  });
}

/** Matrix stories carry the component checks below (one per component; interaction stories are no-visual). */
const MATRIX = loadStories().filter((s) => s.name === "Matrix");

/**
 * Interactive targets that are too small at mobile widths (UI_Design_System.md §03: hit area ≥ 44 px
 * below tablet). The target is the control plus its associated <label for>. Inline links in running
 * text are exempt (WCAG 2.5.8 inline exception); hidden form proxies and visually hidden skip links
 * (not focused) are not targets.
 */
async function smallTargets(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const selector = "button, a[href], input, select, textarea, [role=tab], [role=switch], [role=checkbox], [role=radio], [role=combobox]";
    const small: string[] = [];
    for (const el of document.querySelectorAll<HTMLElement>(selector)) {
      if (el.closest("[aria-hidden=true]") || el.getAttribute("aria-hidden") === "true") continue;
      if (el.closest("[data-link-variant=inline]")) continue;
      const r = el.getBoundingClientRect();
      if (r.width <= 1 || r.height <= 1) continue;
      let { left, top, right, bottom } = r;
      const label = el.id ? document.querySelector<HTMLElement>(`label[for="${CSS.escape(el.id)}"]`) : null;
      if (label) {
        const l = label.getBoundingClientRect();
        left = Math.min(left, l.left);
        top = Math.min(top, l.top);
        right = Math.max(right, l.right);
        bottom = Math.max(bottom, l.bottom);
      }
      if (right - left < 43.5 || bottom - top < 43.5) {
        const name = el.getAttribute("aria-label") ?? el.textContent?.trim().slice(0, 30) ?? el.tagName;
        small.push(`${el.tagName.toLowerCase()} "${name}" ${Math.round(right - left)}x${Math.round(bottom - top)}`);
      }
    }
    return small;
  });
}

for (const story of MATRIX) {
  test.describe(`${story.title} / component checks`, () => {
    for (const locale of LOCALES) {
      for (const width of [320, 390] as const) {
        test(`${locale} ${width}px: interactive targets are at least 44x44`, async ({ page }) => {
          await openStory(page, story.id, "light", locale, width);
          expect(await smallTargets(page), "targets under 44x44 px").toEqual([]);
        });
      }

      test(`${locale} 768px at 200% text: no horizontal overflow or clipped text`, async ({ page }) => {
        await openStory(page, story.id, "light", locale, 768);
        await page.evaluate(() => {
          document.documentElement.style.fontSize = "200%";
        });
        await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))));
        const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
        expect(overflow, "horizontal overflow (px) at 200% text").toBeLessThanOrEqual(0);
        const clipped = await page.evaluate(() =>
          [...document.querySelectorAll<HTMLElement>("body *")]
            .filter((el) => {
              const s = getComputedStyle(el);
              const clips = s.overflowX === "hidden" || s.overflowX === "clip" || s.textOverflow === "ellipsis";
              // Visually hidden text (sr-only, Radix VisuallyHidden: 1 px boxes) is clipped on purpose.
              const hidden = el.getBoundingClientRect().width <= 1 || el.closest(".sr-only:not([data-force-visible])");
              return clips && !hidden && el.textContent?.trim() && el.scrollWidth > el.clientWidth + 1;
            })
            .map((el) => `${el.tagName.toLowerCase()} "${el.textContent!.trim().slice(0, 30)}"`),
        );
        expect(clipped, "clipped text at 200%").toEqual([]);
      });
    }

    test("prefers-reduced-motion: no running animations or transitions", async ({ page }) => {
      await page.emulateMedia({ reducedMotion: "reduce" });
      await openStory(page, story.id, "light", "tr", 390);
      const moving = await page.evaluate(() => {
        const running = document.getAnimations().filter((a) => a.playState === "running").length;
        // Storybook's own preview chrome (.sb-loader etc.) is not part of the component under test.
        const ours = [...document.querySelectorAll<HTMLElement>("body *")].filter((el) => ![...el.classList].some((c) => c.startsWith("sb-")) && !el.closest("#storybook-docs"));
        const transitions = ours.filter((el) =>
          getComputedStyle(el)
            .transitionDuration.split(",")
            .some((d) => parseFloat(d) > 0),
        ).length;
        return { running, transitions };
      });
      expect(moving).toEqual({ running: 0, transitions: 0 });
    });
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
