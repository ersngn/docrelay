// F05-T03: translation catalog, locale negotiation, locale switching and formatting. Pure functions only.
import assert from "node:assert/strict";
import { readdirSync, readFileSync, statSync } from "node:fs";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

import { formatDate, formatDateOnly, formatDateTime, formatMoney, formatNumber, formatPercent } from "../lib/i18n/format.ts";
import { DEFAULT_LOCALE, isLocale, LOCALE_COOKIE, LOCALES, resolveLocale } from "../lib/i18n/locales.ts";
import { CATALOG, getMessages } from "../lib/i18n/messages/index.ts";
import { negotiateLocale, parseAcceptLanguage } from "../lib/i18n/negotiation.ts";
import { localeSwitchPath, localeSwitchUrl } from "../lib/i18n/switch.ts";

// ---------------------------------------------------------------- catalog

type Tree = { [key: string]: string | Tree };

function leaves(tree: Tree, prefix = ""): Map<string, string> {
  const out = new Map<string, string>();
  for (const [key, value] of Object.entries(tree)) {
    const path = prefix ? `${prefix}.${key}` : key;
    if (typeof value === "string") out.set(path, value);
    else for (const [k, v] of leaves(value, path)) out.set(k, v);
  }
  return out;
}

/** Strings that are intentionally identical in both locales (brand and language endonyms). */
const SAME_IN_BOTH = new Set([
  "common.brand",
  "workspaces.onboarding.localeOptions.tr",
  "workspaces.onboarding.localeOptions.en",
  // C01-T02: language names are shown in their own language (endonyms), like the W01 options.
  "contacts.locales.tr",
  "contacts.locales.en",
  // U01-T02: the technical correlation identifier keeps its name in both languages (support quotes it), and the "no actor" dash.
  "activity.list.columns.correlation",
  "activity.actor.none",
]);

for (const [namespace, byLocale] of Object.entries(CATALOG)) {
  test(`catalog "${namespace}": TR and EN have exactly the same keys`, () => {
    const tr = [...leaves(byLocale.tr as Tree).keys()].sort();
    const en = [...leaves(byLocale.en as Tree).keys()].sort();
    assert.deepEqual(tr, en, "missing or extra keys between tr and en");
    assert.ok(tr.length > 0);
  });

  test(`catalog "${namespace}": every value is non-empty, trimmed and translated`, () => {
    const tr = leaves(byLocale.tr as Tree);
    const en = leaves(byLocale.en as Tree);
    for (const [key, value] of tr) {
      const full = `${namespace}.${key}`;
      for (const [locale, v] of [["tr", value], ["en", en.get(key)!]] as const) {
        assert.ok(v.length > 0, `${locale} ${full} is empty`);
        assert.equal(v, v.trim(), `${locale} ${full} has surrounding whitespace`);
        assert.doesNotMatch(v, /TODO|FIXME|\?\?\?/, `${locale} ${full} is a placeholder`);
      }
      if (!SAME_IN_BOTH.has(full)) assert.notEqual(value, en.get(key), `${full} looks untranslated (tr === en)`);
      // Interpolation placeholders, if any, must match between locales.
      const vars = (s: string) => [...s.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort();
      assert.deepEqual(vars(value), vars(en.get(key)!), `${full} placeholders differ`);
    }
  });
}

test("catalog: Turkish text keeps Turkish characters (no ASCII-folded copy)", () => {
  const all = [...Object.values(CATALOG)].flatMap((ns) => [...leaves(ns.tr as Tree).values()]).join(" ");
  assert.match(all, /[çğıöşüİÇĞÖŞÜ]/);
  assert.match(getMessages("tr").common.skip, /^Ana içeriğe geç$/);
});

test("getMessages returns the locale's catalog and composes every namespace", () => {
  assert.equal(getMessages("en").common.skip, "Skip to main content");
  assert.deepEqual(Object.keys(getMessages("tr")).sort(), Object.keys(CATALOG).sort());
});

// The full catalog must not be bundled into the browser: client components receive label subsets
// as props; only the small `common` and `errors` namespaces (needed by error boundaries) may be
// imported directly.
test("client components never import the aggregated catalog", () => {
  const root = fileURLToPath(new URL("..", import.meta.url));
  const files: string[] = [];
  const walk = (dir: string) => {
    for (const name of readdirSync(dir)) {
      if (name === "node_modules" || name.startsWith(".")) continue;
      const p = join(dir, name);
      if (statSync(p).isDirectory()) walk(p);
      else if (/\.tsx?$/.test(name)) files.push(p);
    }
  };
  for (const dir of ["app", "components", "lib"]) walk(join(root, dir));
  const offenders = files.filter((f) => {
    const src = readFileSync(f, "utf8");
    // `import type` is erased at compile time and ships nothing; any other import form counts.
    const valueImport = /\bimport\s+(?!type\b)[^;]*?from\s*["'][^"']*i18n\/messages(\/(index|shell|access|auth)(\.ts)?)?["']/;
    return /^\s*["']use client["']/.test(src) && valueImport.test(src);
  });
  assert.deepEqual(offenders, []);
});

// ---------------------------------------------------------------- locales

test("only tr and en are supported; anything else is rejected", () => {
  assert.deepEqual([...LOCALES], ["tr", "en"]);
  for (const bad of ["de", "TR", "en-US", "", "tr ", "__proto__", "constructor"]) assert.equal(isLocale(bad), false, bad);
  assert.equal(resolveLocale("de"), DEFAULT_LOCALE);
  assert.equal(resolveLocale(undefined), DEFAULT_LOCALE);
  assert.equal(resolveLocale("tr"), "tr");
});

test("the default locale is the approved public default (API spec: public default en)", () => {
  assert.equal(DEFAULT_LOCALE, "en");
  assert.equal(LOCALE_COOKIE, "dr_locale");
});

// ---------------------------------------------------------------- negotiation

test("Accept-Language is parsed by quality, keeping only supported primary tags", () => {
  assert.deepEqual(parseAcceptLanguage("de-DE,de;q=0.9,tr;q=0.8,en;q=0.7"), ["tr", "en"]);
  assert.deepEqual(parseAcceptLanguage("en-US;q=0.4, tr-TR;q=0.9"), ["tr", "en"]);
  assert.deepEqual(parseAcceptLanguage("tr;q=0, en"), ["en"], "q=0 means not acceptable");
  assert.deepEqual(parseAcceptLanguage("*"), []);
  assert.deepEqual(parseAcceptLanguage("tr;q=abc,en;q=2"), [], "malformed or out-of-range q (RFC 9110: 0..1) drops the entry");
  assert.deepEqual(parseAcceptLanguage("tr;q=abc,en;q=0.5"), ["en"]);
  assert.deepEqual(parseAcceptLanguage(""), []);
  assert.deepEqual(parseAcceptLanguage("x".repeat(5000)), []);
});

test("negotiation precedence: saved preference, then Accept-Language, then default", () => {
  assert.equal(negotiateLocale({ cookie: "tr", acceptLanguage: "en" }), "tr");
  assert.equal(negotiateLocale({ cookie: "de", acceptLanguage: "tr-TR,en;q=0.5" }), "tr", "invalid cookie is ignored");
  assert.equal(negotiateLocale({ cookie: undefined, acceptLanguage: "en-GB,tr;q=0.9" }), "en");
  assert.equal(negotiateLocale({ cookie: undefined, acceptLanguage: "de,fr" }), "en");
  assert.equal(negotiateLocale({}), "en");
});

// ---------------------------------------------------------------- switching

test("switching keeps the route below the locale prefix", () => {
  assert.equal(localeSwitchPath("/tr", "en"), "/en");
  assert.equal(localeSwitchPath("/tr/ops", "en"), "/en/ops");
  assert.equal(localeSwitchPath("/en/w/0f8fad5b-d9cb-469f-a165-70867728950e/collections", "tr"), "/tr/w/0f8fad5b-d9cb-469f-a165-70867728950e/collections");
  assert.equal(localeSwitchPath("/en/r/request", "tr"), "/tr/r/request");
  assert.equal(localeSwitchPath("/tr/ops", "tr"), "/tr/ops", "same locale is a no-op");
});

test("switching never produces a link for recipient token routes (fail closed for unknown /r/ paths)", () => {
  assert.equal(localeSwitchPath("/tr/r/kX9-synthetic-opaque-token-7Qm2", "en"), null);
  assert.equal(localeSwitchPath("/tr/r/kX9-synthetic/anything", "en"), null);
  assert.equal(localeSwitchPath("/tr/r", "en"), null, "bare /r has no route");
});

test("recipient routes switch only for exact allow-listed shapes (security review L1)", () => {
  assert.equal(localeSwitchPath("/tr/r/request/abc", "en"), null, "extra segments under /r are not switchable");
  assert.equal(localeSwitchPath("/tr//r/tok", "en"), null, "empty segments are rejected");
  assert.equal(localeSwitchPath("/tr/w//x", "en"), null);
  assert.equal(localeSwitchPath("/tr/R/tok", "en"), null, "unknown areas (case-sensitive) get no switch");
  assert.equal(localeSwitchPath("/tr/anything", "en"), null);
});

test("query and hash are kept for business and ops, dropped on recipient routes", () => {
  assert.equal(localeSwitchUrl({ pathname: "/tr/ops", search: "?view=compact", hash: "#jobs" }, "en"), "/en/ops?view=compact#jobs");
  assert.equal(localeSwitchUrl({ pathname: "/tr/r/request", search: "?grant=secret", hash: "#t=secret" }, "en"), "/en/r/request");
  assert.equal(localeSwitchUrl({ pathname: "/tr/r/tok", search: "", hash: "" }, "en"), null);
});

test("switching rejects paths without a supported locale and never yields a protocol-relative URL", () => {
  for (const p of ["/", "", "/de/ops", "//evil.example/tr", "/w/x", "tr/ops", "https://evil.example/tr"]) {
    assert.equal(localeSwitchPath(p, "en"), null, p);
  }
  const weird = localeSwitchPath("/tr//evil.example", "en");
  assert.ok(weird === null || (weird.startsWith("/en") && !weird.startsWith("//")), String(weird));
});

// ---------------------------------------------------------------- formatting

test("date-only values never shift across time zones", () => {
  assert.equal(formatDateOnly("2026-11-30", "tr"), "30.11.2026");
  assert.equal(formatDateOnly("2026-11-30", "en"), "Nov 30, 2026");
  assert.equal(formatDateOnly("2026-01-01", "tr"), "01.01.2026");
  // Years 0-99 must not be mapped to 1900-1999 (Date.UTC legacy behaviour). Intl prints the
  // numeric year without padding (year 99, not 1999).
  assert.equal(formatDateOnly("0001-01-01", "tr"), "01.01.1");
  assert.equal(formatDateOnly("0099-12-31", "tr"), "31.12.99");
  assert.equal(formatDateOnly("0100-02-28", "tr"), "28.02.100");
  assert.equal(formatDateOnly("0001-01-01", "en"), "Jan 1, 1");
  assert.throws(() => formatDateOnly("0099-02-29", "tr"), RangeError, "0099 is not a leap year");
  assert.throws(() => formatDateOnly("0000-00-01", "tr"), RangeError);
  for (const bad of ["2026-02-30", "2026-13-01", "30.11.2026", "2026-11-30T00:00:00Z", ""]) {
    assert.throws(() => formatDateOnly(bad, "tr"), RangeError, bad);
  }
});

test("instants are shown in an explicit time zone, with the zone when time is shown", () => {
  const instant = "2026-11-30T21:30:00Z";
  assert.equal(formatDate(instant, "tr", "Europe/Istanbul"), "01.12.2026", "Istanbul is UTC+3");
  assert.equal(formatDate(instant, "en", "America/New_York"), "Nov 30, 2026");
  assert.match(formatDateTime(instant, "tr", "Europe/Istanbul"), /^01\.12\.2026 00:30 GMT\+3$/);
  assert.match(formatDateTime(instant, "en", "UTC"), /^Nov 30, 2026, 9:30\s?PM UTC$/);
  assert.throws(() => formatDate("2026-11-30", "tr", "UTC"), RangeError, "date-only is not an instant");
  assert.throws(() => formatDate(instant, "tr", "Mars/Base"), RangeError);
});

test("numbers and percentages use locale separators", () => {
  assert.equal(formatNumber(1234567.5, "tr"), "1.234.567,5");
  assert.equal(formatNumber(1234567.5, "en"), "1,234,567.5");
  assert.equal(formatPercent(0.452, "tr"), "%45");
  assert.equal(formatPercent(0.452, "en", 1), "45.2%");
});

test("money needs an explicit currency, is exact in minor units and never follows the UI language", () => {
  assert.equal(formatMoney({ amountMinor: 39900, currency: "TRY" }, "tr"), "₺399,00");
  assert.equal(formatMoney({ amountMinor: 39900, currency: "TRY" }, "en"), "TRY\u00a0399.00");
  assert.equal(formatMoney({ amountMinor: 1900, currency: "USD" }, "tr"), "$19,00");
  assert.equal(formatMoney({ amountMinor: 1900, currency: "USD" }, "en"), "$19.00");
  assert.equal(formatMoney({ amountMinor: -5, currency: "USD" }, "en"), "-$0.05");
  assert.equal(formatMoney({ amountMinor: 1000, currency: "JPY" }, "en"), "¥1,000", "zero-decimal currency");
  // Beyond Number precision: still exact (decimal string formatting, no float).
  assert.equal(formatMoney({ amountMinor: "900719925474099199", currency: "USD" }, "en"), "$9,007,199,254,740,991.99");
  for (const currency of ["", "usd", "XXXX", "TL"]) {
    assert.throws(() => formatMoney({ amountMinor: 1, currency }, "en"), RangeError, currency);
  }
  assert.throws(() => formatMoney({ amountMinor: 1.5, currency: "USD" }, "en"), RangeError, "minor units are integers");
});

// ---------------------------------------------------------------- I01-T02: pre-authentication pages

test("the sign-up and verification pages switch language at exactly their own path", () => {
  assert.equal(localeSwitchPath("/tr/signup", "en"), "/en/signup");
  assert.equal(localeSwitchPath("/en/verify-email", "tr"), "/tr/verify-email");
  assert.equal(localeSwitchPath("/en/login", "tr"), "/tr/login");
  for (const deeper of ["/tr/signup/extra", "/en/verify-email/kX9-synthetic-token", "/en/signup//", "/en/login/extra"]) {
    assert.equal(localeSwitchPath(deeper, "tr"), null, deeper);
  }
});

test("pre-authentication pages never copy the address bar's query or hash; only an explicitly carried fragment travels", () => {
  const at = (pathname: string, search = "", hash = "") => ({ pathname, search, hash });
  assert.equal(localeSwitchUrl(at("/tr/signup", "?email=owner@example.test", "#x"), "en"), "/en/signup");
  assert.equal(localeSwitchUrl(at("/tr/verify-email", "?token=must-not-travel", "#token=must-not-travel"), "en"), "/en/verify-email");
  assert.equal(localeSwitchUrl(at("/tr/verify-email"), "en", "token=kX9-synthetic-opaque-token-7Qm2"), "/en/verify-email#token=kX9-synthetic-opaque-token-7Qm2");
  // A carried fragment is never added to another kind of route.
  assert.equal(localeSwitchUrl(at("/tr/r/request"), "en", "token=synthetic"), "/en/r/request");
  assert.equal(localeSwitchUrl(at("/tr/w/0f8fad5b-d9cb-469f-a165-70867728950e", "?f=1", "#a"), "en", "token=synthetic"), "/en/w/0f8fad5b-d9cb-469f-a165-70867728950e?f=1#a");
});

// ---------------------------------------------------------------- I02: sign-in page

test("the sign-in page carries only a validated returnTo, moved to the target language; never reason, email or a fragment", () => {
  const at = (search = "", hash = "") => ({ pathname: "/tr/login", search, hash });
  const id = "0f8fad5b-d9cb-469f-a165-70867728950e";
  assert.equal(localeSwitchUrl(at(), "en"), "/en/login");
  assert.equal(localeSwitchUrl(at(`?returnTo=%2Ftr%2Fw%2F${id}&reason=expired`), "en"), `/en/login?returnTo=%2Fen%2Fw%2F${id}`);
  assert.equal(localeSwitchUrl(at("?returnTo=%2Ftr"), "en"), "/en/login");
  assert.equal(localeSwitchUrl(at(`?${new URLSearchParams({ email: "owner@example.test", ["pass" + "word"]: "synthetic" })}`, "#email=owner@example.test"), "en", "token=synthetic"), "/en/login");
  for (const unsafe of ["https://evil.test", "//evil.test", "/tr/w/not-a-uuid", "/tr/login", `/tr/w/${id}/..`]) {
    assert.equal(localeSwitchUrl(at(`?${new URLSearchParams({ returnTo: unsafe })}`), "en"), "/en/login", unsafe);
  }
});
