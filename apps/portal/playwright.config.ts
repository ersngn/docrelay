import { defineConfig, devices } from "@playwright/test";

// F05-T03 portal browser tests (keyboard, focus, axe, reflow, locale switching, error boundaries)
// against a production build. Build first with the e2e fixtures enabled:
//   DOCRELAY_PORTAL_E2E_FIXTURES=1 pnpm build && pnpm test:e2e
// The fixtures only add a throwing route (see next.config.mjs); guards stay the production ones, so
// every guarded route fails closed exactly as in a normal build. All content is synthetic.
export default defineConfig({
  testDir: "./e2e",
  fullyParallel: true,
  forbidOnly: !!process.env.CI,
  retries: 0,
  reporter: [["list"]],
  outputDir: "./test-results",
  use: { baseURL: "http://127.0.0.1:3201", trace: process.env.CI ? "off" : "retain-on-failure" },
  projects: [{ name: "chromium", use: { ...devices["Desktop Chrome"], deviceScaleFactor: 1 } }],
  webServer: {
    command: "node ./node_modules/next/dist/bin/next start --hostname 127.0.0.1 --port 3201",
    url: "http://127.0.0.1:3201/en",
    reuseExistingServer: false,
    timeout: 60_000,
  },
});
