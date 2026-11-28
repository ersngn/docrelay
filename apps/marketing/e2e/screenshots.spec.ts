import { test } from "@playwright/test";

import { ALL_PAGES, WIDTHS } from "./pages";

// Evidence capture, opt-in: SCREENSHOTS=1 pnpm test:e2e -g screenshots
// Output is gitignored (repo hygiene blocks committed images outside apps/*/public).
const OUT = "../../docs/evidence/MKT-01/screenshots";
test.skip(!process.env.SCREENSHOTS, "set SCREENSHOTS=1 to capture evidence");

for (const width of WIDTHS) {
  test(`screenshots at ${width}px`, async ({ page }) => {
    test.setTimeout(120_000);
    await page.setViewportSize({ width, height: 900 });
    const paths = width === 390 || width === 1440 ? ["/", ...ALL_PAGES] : ["/tr", "/en", "/en/early-access"];
    for (const path of paths) {
      await page.goto(path);
      await page.evaluate(() => document.fonts.ready);
      const name = (path === "/" ? "root" : path.slice(1).replace(/\//g, "_")) + `_${width}.png`;
      await page.screenshot({ path: `${OUT}/${name}`, fullPage: true });
    }
  });
}

test("screenshots of interactive states", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto("/en");
  await page.getByRole("button", { name: "Open menu" }).click();
  await page.screenshot({ path: `${OUT}/state_mobile-menu-open_390.png` });
  await page.setViewportSize({ width: 1200, height: 900 });
  await page.goto("/en/early-access");
  await page.getByRole("button", { name: "Check my entry (preview, nothing is sent)" }).click();
  await page.getByTestId("error-summary").scrollIntoViewIfNeeded();
  await page.screenshot({ path: `${OUT}/state_form-errors_1200.png`, fullPage: true });
  await page.getByLabel(/Work email/).fill("synthetic.person@example.com");
  await page.getByRole("button", { name: "Check my entry (preview, nothing is sent)" }).click();
  await page.getByTestId("preview-result").waitFor();
  await page.screenshot({ path: `${OUT}/state_form-preview-result_1200.png`, fullPage: true });
  await page.goto("/en/features");
  await page.keyboard.press("Tab");
  await page.screenshot({ path: `${OUT}/state_skip-link-focus_1200.png` });
});
