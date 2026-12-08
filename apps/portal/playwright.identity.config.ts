import { defineConfig, devices } from "@playwright/test";

// I01-T02: registration and account completion against the real Identity API and PostgreSQL (CI job identity-e2e).
// The job starts the database, the Migrator and the API, and sets DOCRELAY_API_ORIGIN and the API's configuration;
// this file starts the production portal build in front of it. Synthetic document versions and addresses only.
export default defineConfig({
  testDir: "./e2e-identity",
  fullyParallel: true,
  forbidOnly: !!process.env.CI,
  retries: 0,
  reporter: [["list"]],
  outputDir: "./test-results-identity",
  use: { baseURL: "http://127.0.0.1:3202", trace: "off" },
  projects: [{ name: "chromium", use: { ...devices["Desktop Chrome"], deviceScaleFactor: 1 } }],
  webServer: {
    command: "node ./node_modules/next/dist/bin/next start --hostname 127.0.0.1 --port 3202",
    url: "http://127.0.0.1:3202/en/signup",
    reuseExistingServer: false,
    timeout: 60_000,
    env: {
      DOCRELAY_API_ORIGIN: process.env.DOCRELAY_API_ORIGIN ?? "",
      DOCRELAY_TERMS_VERSION: "synthetic-terms-1",
      DOCRELAY_TERMS_URL: "/{locale}/e2e-fixtures/terms/{version}",
      DOCRELAY_PRIVACY_NOTICE_URL: "/{locale}/e2e-fixtures/privacy",
      DOCRELAY_MARKETING_CONSENT_VERSION: "synthetic-marketing-1",
    },
  },
});
