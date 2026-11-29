import assert from "node:assert/strict";
import { test } from "node:test";

import { INDEXING_APPROVED, pageMetadata, robotsPolicy, siteUrl, sitemapEntries } from "../../lib/seo.ts";
import { LOCALES, PAGE_KEYS } from "../../lib/routes.ts";

test("indexing stays disabled until the owner approves it", () => {
  assert.equal(INDEXING_APPROVED, false);
  assert.deepEqual(robotsPolicy(), { rules: [{ userAgent: "*", disallow: "/" }] });
});

test("every page has a self canonical, both hreflang alternates and x-default", () => {
  for (const locale of LOCALES) {
    for (const key of PAGE_KEYS) {
      const meta = pageMetadata(locale, key);
      const languages = meta.alternates?.languages as Record<string, string>;
      assert.equal(meta.alternates?.canonical, languages[locale], `${locale}/${key} canonical is self`);
      assert.ok(languages.tr?.startsWith("/tr"), `${locale}/${key} tr alternate`);
      assert.ok(languages.en?.startsWith("/en"), `${locale}/${key} en alternate`);
      assert.equal(languages["x-default"], "/");
      assert.deepEqual(meta.robots, { index: false, follow: false, googleBot: { index: false, follow: false } });
      assert.ok(typeof meta.title === "object" || typeof meta.title === "string");
      assert.ok((meta.description ?? "").length >= 50, `${locale}/${key} description is meaningful`);
    }
  }
});

test("OpenGraph locale and URL follow the page locale", () => {
  const trMeta = pageMetadata("tr", "security");
  const og = trMeta.openGraph as Record<string, unknown>;
  assert.equal(og.locale, "tr_TR");
  assert.deepEqual(og.alternateLocale, ["en_US"]);
  assert.equal(og.url, "/tr/guvenlik");
  assert.equal(og.type, "website");
  assert.deepEqual((og.images as { url: string }[]).map((i) => i.url), ["/tr/og-image"]);
});

test("titles differ between locales and pages", () => {
  const titles = LOCALES.flatMap((l) => PAGE_KEYS.map((k) => JSON.stringify(pageMetadata(l, k).title)));
  assert.equal(new Set(titles).size, titles.length);
});

test("sitemap lists all twelve localized pages with alternates", () => {
  const entries = sitemapEntries();
  assert.equal(entries.length, 12);
  const base = siteUrl().origin;
  for (const entry of entries) {
    assert.ok(entry.url.startsWith(base));
    const langs = entry.alternates?.languages as Record<string, string>;
    assert.ok(langs.tr?.startsWith(`${base}/tr`) && langs.en?.startsWith(`${base}/en`));
  }
});

test("site URL defaults to the local preview and rejects non-http values", () => {
  assert.equal(siteUrl({}).href, "http://localhost:3001/");
  assert.equal(siteUrl({ MARKETING_SITE_URL: "https://preview.example.test" }).origin, "https://preview.example.test");
  assert.throws(() => siteUrl({ MARKETING_SITE_URL: "javascript:alert(1)" }));
});
