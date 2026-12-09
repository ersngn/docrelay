// Owner review screenshots for the new F05-T03 visuals (entry, language switch, 404s, error boundary,
// denied states) and, since I02, the sign-in page, its error and the signed-in entry state. Not a baseline suite: nothing is compared or committed (the hygiene guard keeps
// images out of git). Run with SCREENSHOTS=1; output goes to test-results/review (CI uploads it).
// Ends with one contact sheet per theme so the whole set can be reviewed at a glance.
import { mkdirSync, readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";

import { test } from "@playwright/test";

import { LOCALES, open, PAGES, THEMES } from "./support";

const OUT = join(process.cwd(), "test-results", "review");
const WIDTHS = [320, 1440] as const;

test.describe.configure({ mode: "serial" });
test.skip(!process.env.SCREENSHOTS, "review screenshots only with SCREENSHOTS=1");

test("capture", async ({ page }) => {
  test.setTimeout(180_000);
  mkdirSync(OUT, { recursive: true });
  for (const p of PAGES) {
    for (const locale of p.localized ? LOCALES : (["en"] as const)) {
      for (const theme of THEMES) {
        for (const width of WIDTHS) {
          await open(page, p.path(locale), { businessCookie: "businessCookie" in p, width, theme });
          const slug = p.name.replace(/[^a-z0-9]+/gi, "-").replace(/-+$/, "");
          await page.screenshot({ path: join(OUT, `${slug}--${locale}-${theme}-${width}.png`), fullPage: true, animations: "disabled", caret: "hide" });
        }
      }
    }
  }
});

// I02: states that need an API answer (stubbed at the browser's network layer; synthetic values only).
test("capture sign-in states", async ({ page }) => {
  test.setTimeout(180_000);
  mkdirSync(OUT, { recursive: true });
  const problem = (status: number, code: string) => JSON.stringify({ type: `urn:docrelay:problem:${code.toLowerCase()}`, title: code, status, code, traceId: "synthetic" });
  await page.route("**/api/v1/auth/**", (route) => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith("/csrf")) return route.fulfill({ status: 200, contentType: "application/json", body: '{"token":"synthetic-csrf-token"}' });
    if (route.request().method() === "GET") return route.fulfill({ status: 200, contentType: "application/json", body: '{"userId":"01937a4f-0c3e-7d55-8a9a-2f1d6c0b9e11","expiresAt":"2026-12-08T20:00:00Z"}' });
    return route.fulfill({ status: 401, contentType: "application/problem+json", body: problem(401, "INVALID_CREDENTIALS") });
  });
  for (const locale of LOCALES) {
    for (const theme of THEMES) {
      for (const width of WIDTHS) {
        await open(page, `/${locale}/login`, { width, theme });
        await page.locator("input[type=email]").fill("owner@example.test");
        await page.locator("input[autocomplete=current-password]").fill("a long synthetic passphrase");
        await page.locator("[data-sign-in-form] button[type=submit]").click();
        await page.locator("[role=alert][data-tone=error]").waitFor();
        await page.screenshot({ path: join(OUT, `sign-in-invalid-credentials--${locale}-${theme}-${width}.png`), fullPage: true, animations: "disabled", caret: "hide" });
        await open(page, `/${locale}`, { width, theme });
        await page.locator("[data-entry-state=signed-in]").waitFor();
        await page.screenshot({ path: join(OUT, `entry-signed-in--${locale}-${theme}-${width}.png`), fullPage: true, animations: "disabled", caret: "hide" });
      }
    }
  }
});

test("contact sheets", async ({ page }) => {
  for (const theme of THEMES) {
    const files = readdirSync(OUT).filter((f) => f.endsWith(`-${theme}-320.png`) || f.endsWith(`-${theme}-1440.png`)).sort();
    const cells = files
      .map((f) => `<figure><img src="data:image/png;base64,${readFileSync(join(OUT, f)).toString("base64")}"><figcaption>${f.replace(".png", "")}</figcaption></figure>`)
      .join("");
    await page.setViewportSize({ width: 2400, height: 1200 });
    await page.setContent(
      `<style>body{margin:16px;font:12px system-ui;background:#eee}main{display:grid;grid-template-columns:repeat(4,1fr);gap:12px;align-items:start}figure{margin:0;background:#fff;padding:6px}img{width:100%;max-height:520px;object-fit:contain;object-position:top;border:1px solid #ccc}</style><h1>F05-T03 review · ${theme}</h1><main>${cells}</main>`,
    );
    await page.screenshot({ path: join(OUT, `_contact-sheet-${theme}.png`), fullPage: true });
  }
});
