import { DEFAULT_LOCALE, isLocale, type Locale } from "./locales.ts";

/*
 * Locale negotiation for requests without a locale prefix ("/" only). Precedence:
 *   1. explicit URL locale (never reaches this function: prefixed routes are not negotiated)
 *   2. valid saved preference cookie
 *   3. supported Accept-Language preference
 *   4. approved default (en)
 * When Identity exists, an account language preference (FR-005) may be inserted before 2.
 */

const MAX_HEADER = 1024;

/** Supported locales from an Accept-Language header, best first. Malformed entries are skipped. */
export function parseAcceptLanguage(header: string): Locale[] {
  if (!header || header.length > MAX_HEADER) return [];
  const ranked: { locale: Locale; q: number; index: number }[] = [];
  header.split(",").forEach((part, index) => {
    const [range = "", ...params] = part.trim().split(";");
    const primary = range.trim().toLowerCase().split("-")[0];
    if (!isLocale(primary)) return;
    let q = 1;
    for (const param of params) {
      const [k, v] = param.trim().split("=");
      if (k?.trim() !== "q") continue;
      q = /^(0(\.\d{0,3})?|1(\.0{0,3})?)$/.test(v?.trim() ?? "") ? Number(v) : -1;
    }
    if (q <= 0) return;
    ranked.push({ locale: primary, q, index });
  });
  ranked.sort((a, b) => b.q - a.q || a.index - b.index);
  return [...new Set(ranked.map((r) => r.locale))];
}

export function negotiateLocale({ cookie, acceptLanguage }: { cookie?: string; acceptLanguage?: string | null }): Locale {
  if (isLocale(cookie)) return cookie;
  return parseAcceptLanguage(acceptLanguage ?? "")[0] ?? DEFAULT_LOCALE;
}
