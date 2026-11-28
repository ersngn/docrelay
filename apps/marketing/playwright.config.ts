import { defineConfig, devices } from "@playwright/test";

// Browser smoke tests against the production build (`pnpm build` first). Not part of `pnpm verify`
// yet: CI would need a browser download step, which is an owner/CI decision (see PR notes).
export default defineConfig({
  testDir: "./e2e",
  fullyParallel: true,
  forbidOnly: !!process.env.CI,
  retries: 0,
  reporter: [["list"]],
  use: {
    baseURL: "http://127.0.0.1:3101",
    trace: "off",
  },
  projects: [{ name: "chromium", use: { ...devices["Desktop Chrome"] } }],
  webServer: {
    command: "pnpm exec next start --hostname 127.0.0.1 --port 3101",
    url: "http://127.0.0.1:3101/en",
    reuseExistingServer: false,
    timeout: 60_000,
  },
});
