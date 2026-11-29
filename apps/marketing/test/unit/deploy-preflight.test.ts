import assert from "node:assert/strict";
import { test } from "node:test";

import { assertPreflight, isHosted, preflight } from "../../lib/deploy-preflight.mjs";

test("local development and CI builds need no site URL", () => {
  assert.deepEqual(preflight({}), { hosted: false, errors: [] });
  assert.deepEqual(preflight({ CI: "true" }), { hosted: false, errors: [] });
  assert.doesNotThrow(() => assertPreflight({ CI: "true", NODE_ENV: "production" }));
});

test("hosted environments are detected from the platform or an explicit flag", () => {
  for (const env of [{ MARKETING_HOSTED: "1" }, { VERCEL: "1" }, { NETLIFY: "true" }, { CF_PAGES: "1" }]) {
    assert.equal(isHosted(env), true, JSON.stringify(env));
  }
  assert.equal(isHosted({ MARKETING_HOSTED: "0" }), false);
});

test("a hosted preview without MARKETING_SITE_URL is rejected", () => {
  const r = preflight({ VERCEL: "1" });
  assert.equal(r.hosted, true);
  assert.match(r.errors.join(" "), /MARKETING_SITE_URL is required/);
  assert.throws(() => assertPreflight({ VERCEL: "1" }), /MARKETING_SITE_URL is required/);
});

test("hosted previews reject localhost, loopback and non-https canonical origins", () => {
  for (const url of [
    "http://localhost:3001",
    "https://localhost",
    "https://127.0.0.1",
    "https://[::1]",
    "https://0.0.0.0",
    "https://preview.localhost",
    "https://docrelay.local",
    "http://preview.example.test",
    "not a url",
  ]) {
    const r = preflight({ MARKETING_HOSTED: "1", MARKETING_SITE_URL: url });
    assert.ok(r.errors.length > 0, url);
  }
});

test("a hosted preview with an https non-local origin passes", () => {
  assert.deepEqual(preflight({ MARKETING_HOSTED: "1", MARKETING_SITE_URL: "https://preview.example.test" }), {
    hosted: true,
    errors: [],
  });
});

test("a public launch is always refused until the blockers are resolved in a reviewed change", () => {
  for (const env of [{ MARKETING_PUBLIC_LAUNCH: "1" }, { MARKETING_PUBLIC_LAUNCH: "true", MARKETING_HOSTED: "1", MARKETING_SITE_URL: "https://example.test" }]) {
    const message = preflight(env).errors.join(" ");
    assert.match(message, /public launch is not authorized/i);
    assert.match(message, /unsafe-inline/);
    assert.match(message, /indexing/i);
  }
});
