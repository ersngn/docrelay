// Runs after `next build`: checks security/indexing headers and the built static HTML of every page.
import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

import nextConfig from "../next.config.mjs";

const built = (p) => fileURLToPath(new URL(`../.next/${p}`, import.meta.url));
const page = (p) => built(`server/app/${p}.html`);
const read = (p) => readFileSync(p, "utf8");

const PAGES = {
  tr: { home: "tr", features: "tr/ozellikler", howItWorks: "tr/nasil-calisir", useCases: "tr/kullanim-alanlari", security: "tr/guvenlik", earlyAccess: "tr/erken-erisim" },
  en: { home: "en", features: "en/features", howItWorks: "en/how-it-works", useCases: "en/use-cases", security: "en/security", earlyAccess: "en/early-access" },
};
const ALL = Object.entries(PAGES).flatMap(([locale, pages]) =>
  Object.entries(pages).map(([key, path]) => ({ locale, key, path, alt: PAGES[locale === "tr" ? "en" : "tr"][key] })),
);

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

test("content security policy forbids third-party scripts, frames and form targets", async () => {
  const csp = (await catchAllHeaders())["content-security-policy"];
  assert.ok(csp, "a CSP header must be set");
  assert.match(csp, /default-src 'self'/);
  assert.match(csp, /frame-ancestors 'none'/);
  assert.match(csp, /form-action 'none'/, "the mock form must not be able to post anywhere");
  assert.match(csp, /connect-src 'self'/);
  assert.doesNotMatch(csp, /https?:\/\//, "no third-party origins are allowed");
});

test("all twelve localized pages are pre-rendered", () => {
  assert.equal(ALL.length, 12);
  for (const { path } of ALL) assert.ok(existsSync(page(path)), `run \`pnpm build\` before \`pnpm test\` (missing ${path})`);
});

test("wrong-locale slugs are not generated", () => {
  for (const path of ["en/ozellikler", "tr/features", "en/pricing", "tr/fiyatlandirma", "en/founding-customers"]) {
    assert.equal(existsSync(page(path)), false, path);
  }
});

for (const { locale, key, path, alt } of ALL) {
  test(`${path}: lang, noindex, canonical, hreflang, landmarks and single h1`, () => {
    const html = read(page(path));
    assert.match(html, new RegExp(`<html lang="${locale}"`));
    assert.match(html, /<meta name="robots" content="noindex, nofollow"\/>/);
    assert.match(html, new RegExp(`<link rel="canonical" href="http://localhost:3001/${path}"/>`));
    assert.match(html, new RegExp(`<link rel="alternate" hrefLang="${locale}" href="http://localhost:3001/${path}"/>`));
    assert.match(html, new RegExp(`<link rel="alternate" hrefLang="${locale === "tr" ? "en" : "tr"}" href="http://localhost:3001/${alt}"/>`));
    assert.match(html, /<link rel="alternate" hrefLang="x-default" href="http:\/\/localhost:3001"\/>/);
    assert.match(html, new RegExp(`<meta property="og:locale" content="${locale === "tr" ? "tr_TR" : "en_US"}"/>`));
    assert.match(html, new RegExp(`<meta property="og:image" content="http://localhost:3001/${locale}/og-image"/>`));
    assert.match(html, new RegExp(`<meta property="og:image:alt" content="${locale === "tr" ? "DocRelay önizlemesi" : "DocRelay preview"}`));
    assert.match(html, /<meta name="description" content="[^"]{50,}"/);
    assert.equal((html.match(/<h1[\s>]/g) ?? []).length, 1, "exactly one h1");
    assert.match(html, /<a href="#main"/, "skip link");
    assert.match(html, /<main id="main"/);
    assert.match(html, /<header/);
    assert.match(html, /<footer/);
    // Language switch points at the same page in the other locale.
    assert.match(html, new RegExp(`href="/${alt}" hrefLang="${locale === "tr" ? "en" : "tr"}"`));
    assert.ok(key);
  });
}

test("early access pages render the mock form, its preview label and the founding disclaimer", () => {
  const en = read(page("en/early-access"));
  assert.match(en, /Preview form: entries are checked in your browser but not sent or stored\./);
  assert.match(en, /No payment is collected now\. Joining does not guarantee access or discounts\./);
  assert.match(en, /Explore our founding customer programme/);
  assert.match(en, /Registration is not open yet/);
  assert.doesNotMatch(en, /Join our founding customer list/);
  assert.match(en, />Preview the early-access form</, "header CTA is a preview, not a sign-up");
  assert.doesNotMatch(en, /Join the early access list|Get early access/);
  assert.doesNotMatch(en, /<form[^>]*action=/, "the mock form has no submission target");
  const tr = read(page("tr/erken-erisim"));
  assert.match(tr, /gönderilmez ve saklanmaz/);
  assert.match(tr, /Şu anda ödeme alınmıyor\./);
});

test("no page embeds third-party scripts, iframes or payment providers", () => {
  for (const { path } of ALL) {
    const html = read(page(path));
    assert.doesNotMatch(html, /<script[^>]+src="https?:\/\//, `${path}: external script`);
    assert.doesNotMatch(html, /<iframe/i, `${path}: iframe`);
    assert.doesNotMatch(html, /paddle|stripe|iyzico/i, `${path}: payment provider`);
    assert.doesNotMatch(html, /fonts\.googleapis\.com|fonts\.gstatic\.com/, `${path}: font must be self-hosted`);
  }
});

test("robots.txt disallows all crawling and the sitemap lists both locales", () => {
  assert.match(read(built("server/app/robots.txt.body")), /User-Agent: \*\nDisallow: \/\n/);
  const sitemap = read(built("server/app/sitemap.xml.body"));
  assert.equal((sitemap.match(/<url>/g) ?? []).length, 12);
  assert.match(sitemap, /hreflang="tr" href="http:\/\/localhost:3001\/tr\/guvenlik"/);
});

test("language chooser at / is noindex and links both locales", () => {
  const html = read(page("index"));
  assert.match(html, /<meta name="robots" content="noindex, nofollow"\/>/);
  assert.match(html, /href="\/tr" hrefLang="tr"/);
  assert.match(html, /href="\/en" hrefLang="en"/);
});

test("compiled CSS uses the approved tokens", () => {
  const html = read(page("en"));
  const stylesheets = [...html.matchAll(/href="\/_next\/(static\/[^"]+\.css)"/g)].map((m) => m[1]);
  assert.ok(stylesheets.length > 0, "home page links a stylesheet");
  const css = stylesheets.map((s) => read(built(s))).join("\n");
  assert.match(css, /--dr-primary:#2459d9/i, "light primary is Relay Blue");
  assert.match(css, /--dr-brand-navy:#101c35/i, "Midnight Navy");
  assert.match(css, /\.text-dr-text\{color:var\(--dr-text\)\}/, "Tailwind theme exposes dr-* tokens");
});
