// F05-T03: locale negotiation proxy for "/". Exercises the real proxy function with NextRequest.
import assert from "node:assert/strict";
import { test } from "node:test";

import { NextRequest } from "next/server.js";

import { config, proxy } from "../proxy.ts";

const call = (path: string, headers: Record<string, string> = {}) => proxy(new NextRequest(new URL(path, "http://portal.test"), { headers }));
/** Redirect target as origin-relative path; it must stay on the request's own origin. */
const target = (res: Response) => {
  const location = res.headers.get("location");
  if (location === null) return null;
  const url = new URL(location, "http://portal.test");
  assert.equal(url.origin, "http://portal.test", "redirect stays on the request origin");
  return url.pathname + url.search + url.hash;
};

test("'/' redirects (307, never cached) to the negotiated locale", () => {
  const res = call("/", { "accept-language": "tr-TR,tr;q=0.9,en;q=0.8" });
  assert.equal(res.status, 307);
  assert.equal(target(res), "/tr");
  assert.match(res.headers.get("cache-control") ?? "", /no-store/);
  assert.match(res.headers.get("vary") ?? "", /Accept-Language/i);
  assert.match(res.headers.get("vary") ?? "", /Cookie/i);
});

test("a valid saved preference wins over Accept-Language; an invalid one is ignored", () => {
  assert.equal(target(call("/", { cookie: "dr_locale=en", "accept-language": "tr" })), "/en");
  assert.equal(target(call("/", { cookie: "dr_locale=de", "accept-language": "tr" })), "/tr");
});

test("no usable preference falls back to the approved default (en)", () => {
  assert.equal(target(call("/")), "/en");
  assert.equal(target(call("/", { "accept-language": "de,fr;q=0.8" })), "/en");
});

test("the redirect target is a fixed path: no query or input echoed (no open redirect)", () => {
  assert.equal(target(call("/?next=https://evil.example&redirect=//evil.example")), "/en");
});

test("any other path passes through untouched (prefixed routes, unknown locales, assets)", () => {
  for (const path of ["/tr/ops", "/en/w/x", "/en/r/request", "/en/login", "/w/x", "/_next/static/chunk.js", "/favicon.ico", "/api/v1/me"]) {
    const res = call(path, { "accept-language": "tr" });
    assert.equal(res.headers.get("location"), null, path);
    assert.equal(res.headers.get("x-middleware-next"), "1", path);
  }
});

test("unsupported locales on guarded areas are rewritten (not redirected) to the bilingual 404", () => {
  for (const path of ["/de/w/0f8fad5b-d9cb-469f-a165-70867728950e", "/xx/ops", "/TR/r/request", "/de/r/kX9-synthetic-opaque-token-7Qm2", "/de/login", "/de/account"]) {
    const res = call(path, { "accept-language": "tr", cookie: "dr_locale=tr" });
    assert.equal(res.headers.get("location"), null, `${path}: never redirected to a valid locale`);
    const rewrite = new URL(res.headers.get("x-middleware-rewrite") ?? "", "http://portal.test");
    assert.equal(rewrite.pathname, "/unsupported-locale", path);
    assert.equal(rewrite.search, "", `${path}: nothing from the request is carried over`);
  }
});

test("the proxy is only registered for '/', the guarded areas, the sign-in page, workspace selection, onboarding and account security", () => {
  assert.deepEqual(config.matcher, ["/", "/:locale/:area(w|r|ops)/:path*", "/:locale/login", "/:locale/workspaces", "/:locale/onboarding", "/:locale/account"]);
});
