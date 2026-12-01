// Runs after `next build`: checks the scaffold's security/indexing baseline and token wiring.
import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

import nextConfig from "../next.config.mjs";

const built = (p) => fileURLToPath(new URL(`../.next/${p}`, import.meta.url));
const builtEntry = (locale) => built(`server/app/${locale}.html`);

async function catchAllHeaders() {
  const rules = await nextConfig.headers();
  const rule = rules.find((r) => r.source === "/:path*");
  assert.ok(rule, "a catch-all header rule must exist");
  return Object.fromEntries(rule.headers.map((h) => [h.key.toLowerCase(), h.value]));
}

test("portal is never indexed and never framed", async () => {
  const headers = await catchAllHeaders();
  assert.equal(headers["x-robots-tag"], "noindex, nofollow");
  assert.equal(headers["x-frame-options"], "DENY");
  assert.equal(headers["x-content-type-options"], "nosniff");
  assert.equal(headers["referrer-policy"], "no-referrer");
  assert.equal(nextConfig.poweredByHeader, false);
});

test("e2e error fixture pages are only compiled when explicitly requested at build time", () => {
  assert.ok(!nextConfig.pageExtensions.some((e) => e.includes("e2e")), "default build has no e2e page extension");
});

// Checks the build output itself (security review L2): CI's frontend job builds without the fixture
// flag, so a fixture route in this manifest means a fixture build leaked into the normal pipeline.
test("the built route manifest contains no e2e fixture route", () => {
  const manifest = JSON.parse(readFileSync(built("app-path-routes-manifest.json"), "utf8"));
  const routes = [...Object.keys(manifest), ...Object.values(manifest)];
  assert.ok(routes.length > 0);
  assert.deepEqual(routes.filter((r) => r.includes("e2e-fixtures")), [], "rebuild without DOCRELAY_PORTAL_E2E_FIXTURES before `pnpm test`");
});

test("built locale entry pages carry noindex metadata, lang and approved tokens", () => {
  for (const locale of ["tr", "en"]) {
    assert.ok(existsSync(builtEntry(locale)), "run `pnpm build` before `pnpm test`");
    const page = readFileSync(builtEntry(locale), "utf8");
    assert.match(page, /<meta name="robots" content="noindex, nofollow"\/>/);
    assert.match(page, new RegExp(`<html lang="${locale}"`));
  }
  const html = readFileSync(builtEntry("en"), "utf8");
  assert.match(html, /DocRelay portal/);

  const stylesheets = [...html.matchAll(/href="\/_next\/(static\/[^"]+\.css)"/g)].map((m) => m[1]);
  assert.ok(stylesheets.length > 0, "home page links a stylesheet");
  const css = stylesheets.map((s) => readFileSync(built(s), "utf8")).join("\n");
  assert.match(css, /--dr-primary:#2459d9/i, "light primary is Relay Blue");
  assert.match(css, /\.text-dr-text\{color:var\(--dr-text\)\}/, "Tailwind theme exposes dr-* tokens");
});
