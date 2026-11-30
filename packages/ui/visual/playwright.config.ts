import { defineConfig, devices } from "@playwright/test";

// Visual and interaction regression for @docrelay/ui stories against the static Storybook build
// (`pnpm build-storybook` first). Baselines are Linux renders produced in the pinned Playwright
// container (see docs/development/FRONTEND_TOOLING.md) and live under tests/fixtures/synthetic, the
// only image location the repository hygiene guard allows. All content is synthetic.
export default defineConfig({
  testDir: ".",
  testMatch: "*.spec.ts",
  fullyParallel: true,
  // CI: use every runner core (Playwright's default is half). 448 matrix renders plus the component
  // checks otherwise approach the job timeout; nothing about the assertions changes.
  workers: process.env.CI ? "100%" : undefined,
  forbidOnly: !!process.env.CI,
  retries: 0,
  reporter: process.env.CI ? [["list"], ["html", { open: "never", outputFolder: "../playwright-report" }]] : [["list"]],
  outputDir: "../test-results",
  // UI_VISUAL_CANDIDATES_DIR (CI failure path only) redirects renders to a scratch directory outside
  // the repository for human review; committed baselines are never written by CI.
  snapshotPathTemplate: process.env.UI_VISUAL_CANDIDATES_DIR
    ? `${process.env.UI_VISUAL_CANDIDATES_DIR}/{arg}{ext}`
    : "{testDir}/../../../tests/fixtures/synthetic/ui-visual/{arg}{ext}",
  expect: { toHaveScreenshot: { maxDiffPixelRatio: 0.002, animations: "disabled", caret: "hide" } },
  use: { baseURL: "http://127.0.0.1:6106", trace: "retain-on-failure" },
  projects: [{ name: "chromium", use: { ...devices["Desktop Chrome"], deviceScaleFactor: 1 } }],
  webServer: {
    command: "node serve-static.mjs ../storybook-static 6106",
    url: "http://127.0.0.1:6106/index.json",
    reuseExistingServer: false,
    timeout: 30_000,
  },
});
