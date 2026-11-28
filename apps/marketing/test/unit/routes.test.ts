import assert from "node:assert/strict";
import { test } from "node:test";

import {
  LOCALES,
  PAGE_KEYS,
  alternatePaths,
  isLocale,
  pageKeyFromSlug,
  pathFor,
  staticPageParams,
} from "../../lib/routes.ts";

test("supports exactly Turkish and English", () => {
  assert.deepEqual([...LOCALES], ["tr", "en"]);
  assert.equal(isLocale("tr"), true);
  assert.equal(isLocale("en"), true);
  assert.equal(isLocale("de"), false);
  assert.equal(isLocale("EN"), false);
});

test("maps every page to the approved localized URL", () => {
  const expected: Record<string, [string, string]> = {
    home: ["/tr", "/en"],
    features: ["/tr/ozellikler", "/en/features"],
    howItWorks: ["/tr/nasil-calisir", "/en/how-it-works"],
    useCases: ["/tr/kullanim-alanlari", "/en/use-cases"],
    security: ["/tr/guvenlik", "/en/security"],
    earlyAccess: ["/tr/erken-erisim", "/en/early-access"],
  };
  assert.deepEqual([...PAGE_KEYS].sort(), Object.keys(expected).sort());
  for (const key of PAGE_KEYS) {
    const [tr, en] = expected[key]!;
    assert.equal(pathFor("tr", key), tr);
    assert.equal(pathFor("en", key), en);
    assert.deepEqual(alternatePaths(key), { tr, en });
  }
});

test("resolves slugs only within their own locale", () => {
  assert.equal(pageKeyFromSlug("tr", "ozellikler"), "features");
  assert.equal(pageKeyFromSlug("en", "features"), "features");
  assert.equal(pageKeyFromSlug("en", "ozellikler"), undefined, "TR slug must not serve EN content");
  assert.equal(pageKeyFromSlug("tr", "features"), undefined, "EN slug must not serve TR content");
  assert.equal(pageKeyFromSlug("en", "pricing"), undefined, "pricing is not part of MKT-01");
  assert.equal(pageKeyFromSlug("en", ""), undefined);
});

test("pre-renders the five sub-pages per locale and nothing else", () => {
  const params = staticPageParams();
  assert.equal(params.length, 10);
  assert.ok(params.some((p) => p.locale === "tr" && p.page === "erken-erisim"));
  assert.ok(params.some((p) => p.locale === "en" && p.page === "how-it-works"));
  assert.ok(!params.some((p) => p.page === ""), "home is served by the locale index route");
});
