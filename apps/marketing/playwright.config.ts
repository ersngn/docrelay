import { defineConfig, devices } from "@playwright/test";

// Browser smoke tests against the production build (`pnpm build` first). Runs locally via
// `pnpm test:e2e` and in CI as the isolated `marketing-e2e` job. All form input is synthetic.
export default defineConfig({
  testDir: "./e2e",
  fullyParallel: true,
  forbidOnly: !!process.env.CI,
  retries: 0,
  reporter: process.env.CI ? [["list"], ["html", { open: "never" }]] : [["list"]],
  use: {
    baseURL: "http://127.0.0.1:3101",
    trace: "retain-on-failure",
    screenshot: "only-on-failure",
  },
  projects: [{ name: "chromium", use: { ...devices["Desktop Chrome"] } }],
  webServer: {
    command: "pnpm exec next start --hostname 127.0.0.1 --port 3101",
    url: "http://127.0.0.1:3101/en",
    reuseExistingServer: false,
    timeout: 60_000,
  },
});
