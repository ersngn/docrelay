/** Portal locales: route prefixes /tr and /en (owner decision; a cookie is only a preference fallback, F05-T03). */
export const LOCALES = ["tr", "en"] as const;
export type Locale = (typeof LOCALES)[number];

export function isLocale(value: string): value is Locale {
  return (LOCALES as readonly string[]).includes(value);
}
