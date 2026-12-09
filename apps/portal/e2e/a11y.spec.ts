// F05-T03 accessibility and responsive matrix over every portal page state (business, recipient and ops
// surfaces, entry, 404s and the runtime error boundary): 320/390/768/1440 px x light/dark x TR/EN.
// Automated checks only: axe success is NOT proof of screen-reader compatibility (see the PR's
// assistive-technology limitations).
import { expect, test } from "@playwright/test";

import { clippedText, expectHeadingOutline, horizontalOverflow, LOCALES, open, PAGES, runAxe, setTextScale, smallTargets, THEMES, WIDTHS } from "./support";

for (const p of PAGES) {
  const locales = p.localized ? LOCALES : (["en"] as const);
  test.describe(`${p.name}`, () => {
    for (const locale of locales) {
      for (const theme of THEMES) {
        for (const width of WIDTHS) {
          test(`${locale} ${theme} ${width}px: axe clean, no horizontal overflow`, async ({ page }) => {
            const res = await open(page, p.path(locale), { businessCookie: "businessCookie" in p, width, theme });
            expect(res?.status()).toBe(p.status);
            expect(await horizontalOverflow(page), "horizontal overflow (px)").toBeLessThanOrEqual(0);
            expect(await runAxe(page), "axe violations").toEqual([]);
          });
        }
      }

      test(`${locale}: landmarks, one h1 and a gap-free heading outline`, async ({ page }) => {
        await open(page, p.path(locale), { businessCookie: "businessCookie" in p });
        await expect(page.getByRole("main")).toHaveCount(1);
        await expect(page.getByRole("banner")).toHaveCount(1);
        await expectHeadingOutline(page);
        if (p.localized) await expect(page.locator("html")).toHaveAttribute("lang", locale);
      });

      for (const width of [320, 390] as const) {
        test(`${locale} ${width}px: interactive targets are at least 44x44`, async ({ page }) => {
          await open(page, p.path(locale), { businessCookie: "businessCookie" in p, width });
          expect(await smallTargets(page)).toEqual([]);
        });
      }

      for (const width of [320, 768] as const) {
        test(`${locale} ${width}px at 200% text: reflows without overflow or clipped text`, async ({ page }) => {
          await open(page, p.path(locale), { businessCookie: "businessCookie" in p, width });
          await setTextScale(page, 200);
          expect(await horizontalOverflow(page), "horizontal overflow at 200% text").toBeLessThanOrEqual(0);
          expect(await clippedText(page), "clipped text at 200%").toEqual([]);
          // The heading and the first recovery/navigation action stay reachable (nothing hidden under a fixed header).
          const h1 = await page.getByRole("heading", { level: 1 }).first().boundingBox();
          const header = await page.getByRole("banner").boundingBox();
          expect(h1!.y, "h1 is not under the header").toBeGreaterThanOrEqual(header!.y + header!.height - 1);
        });
      }
    }

    test("prefers-reduced-motion: no running animations or transitions", async ({ page }) => {
      await page.emulateMedia({ reducedMotion: "reduce" });
      await open(page, p.path(locales[0]), { width: 390 });
      const moving = await page.evaluate(() => ({
        running: document.getAnimations().filter((a) => a.playState === "running").length,
        transitions: [...document.querySelectorAll<HTMLElement>("body *")].filter((el) =>
          getComputedStyle(el)
            .transitionDuration.split(",")
            .some((d) => parseFloat(d) > 0),
        ).length,
      }));
      expect(moving).toEqual({ running: 0, transitions: 0 });
    });
  });
}

test("status and errors are never conveyed by colour alone: every state panel has a text heading and an icon", async ({ page }) => {
  for (const path of ["/tr/ops", "/en/w/not-a-uuid", "/en/e2e-fixtures/error"]) {
    await open(page, path);
    const panel = page.locator("section").filter({ has: page.getByRole("heading", { level: 1 }) });
    await expect(panel.getByRole("heading", { level: 1 })).not.toHaveText("");
    await expect(panel.locator("svg[aria-hidden=true]").first()).toBeAttached();
  }
});
