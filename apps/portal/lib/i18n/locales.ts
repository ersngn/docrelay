/*
 * Portal locales. The URL prefix (/tr, /en) is authoritative (owner decision, F05). A saved cookie is
 * only a preference used when no prefix is present ("/"). The default is the approved public default
 * (API_Specification.md conventions: "public default en"). Language never changes tenant, billing
 * country, currency or authentication state.
 */
export const LOCALES = ["tr", "en"] as const;
export type Locale = (typeof LOCALES)[number];

export const DEFAULT_LOCALE: Locale = "en";

/** Preference cookie written by the language switch; not a secret, never an authority. */
export const LOCALE_COOKIE = "dr_locale";

/** BCP 47 tags passed to Intl. */
export const INTL_LOCALE: Record<Locale, string> = { tr: "tr-TR", en: "en-US" };

/** Endonyms: a language is always offered in its own name. */
export const LOCALE_NAME: Record<Locale, string> = { tr: "Türkçe", en: "English" };

export function isLocale(value: unknown): value is Locale {
  return typeof value === "string" && (LOCALES as readonly string[]).includes(value);
}

export function resolveLocale(value: unknown): Locale {
  return isLocale(value) ? value : DEFAULT_LOCALE;
}

export function otherLocale(locale: Locale): Locale {
  return locale === "tr" ? "en" : "tr";
}
