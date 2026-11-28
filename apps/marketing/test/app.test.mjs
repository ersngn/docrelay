// Runs after `next build`: checks the scaffold's security/indexing baseline and token wiring.
import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

import nextConfig from "../next.config.mjs";

const built = (p) => fileURLToPath(new URL(`../.next/${p}`, import.meta.url));
const builtHome = built("server/app/index.html");

async function catchAllHeaders() {
  const rules = await nextConfig.headers();
  const rule = rules.find((r) => r.source === "/:path*");
  assert.ok(rule, "a catch-all header rule must exist");
  return Object.fromEntries(rule.headers.map((h) => [h.key.toLowerCase(), h.value]));
}

test("marketing preview is never indexed and never framed", async () => {
  const headers = await catchAllHeaders();
  assert.equal(headers["x-robots-tag"], "noindex, nofollow");
  assert.equal(headers["x-frame-options"], "DENY");
  assert.equal(headers["x-content-type-options"], "nosniff");
  assert.equal(headers["referrer-policy"], "strict-origin-when-cross-origin");
  assert.equal(nextConfig.poweredByHeader, false);
});

test("built home page carries noindex metadata and approved tokens", () => {
  assert.ok(existsSync(builtHome), "run `pnpm build` before `pnpm test`");
  const html = readFileSync(builtHome, "utf8");
  assert.match(html, /<meta name="robots" content="noindex, nofollow"\/>/);
  assert.match(html, /<html lang="en"/);
  assert.match(html, /DocRelay marketing preview/);

  const stylesheets = [...html.matchAll(/href="\/_next\/(static\/[^"]+\.css)"/g)].map((m) => m[1]);
  assert.ok(stylesheets.length > 0, "home page links a stylesheet");
  const css = stylesheets.map((s) => readFileSync(built(s), "utf8")).join("\n");
  assert.match(css, /--dr-primary:#2459d9/i, "light primary is Relay Blue");
  assert.match(css, /\.text-dr-text\{color:var\(--dr-text\)\}/, "Tailwind theme exposes dr-* tokens");
});
