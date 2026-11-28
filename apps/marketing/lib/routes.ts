// Locale and localized-slug routing for the public marketing site (MARKETING_PRD page inventory).
// Pure data and functions only: imported by Server Components and by node:test unit tests.

export const LOCALES = ["tr", "en"] as const;
export type Locale = (typeof LOCALES)[number];

export const PAGE_KEYS = ["home", "features", "howItWorks", "useCases", "security", "earlyAccess"] as const;
export type PageKey = (typeof PAGE_KEYS)[number];

// "" is the locale index (/tr, /en). Sub-page slugs are localized and never shared across locales.
const SLUGS: Record<Locale, Record<PageKey, string>> = {
  tr: {
    home: "",
    features: "ozellikler",
    howItWorks: "nasil-calisir",
    useCases: "kullanim-alanlari",
    security: "guvenlik",
    earlyAccess: "erken-erisim",
  },
  en: {
    home: "",
    features: "features",
    howItWorks: "how-it-works",
    useCases: "use-cases",
    security: "security",
    earlyAccess: "early-access",
  },
};

export function isLocale(value: string): value is Locale {
  return (LOCALES as readonly string[]).includes(value);
}

export function pathFor(locale: Locale, key: PageKey): string {
  const slug = SLUGS[locale][key];
  return slug ? `/${locale}/${slug}` : `/${locale}`;
}

export function alternatePaths(key: PageKey): Record<Locale, string> {
  return { tr: pathFor("tr", key), en: pathFor("en", key) };
}

export function pageKeyFromSlug(locale: Locale, slug: string): PageKey | undefined {
  if (!slug) return undefined;
  return PAGE_KEYS.find((key) => key !== "home" && SLUGS[locale][key] === slug);
}

export function staticPageParams(): { locale: Locale; page: string }[] {
  return LOCALES.flatMap((locale) =>
    PAGE_KEYS.filter((key) => key !== "home").map((key) => ({ locale, page: SLUGS[locale][key] })),
  );
}

/** Pages shown in the primary navigation, in order. Early access is the separate primary CTA. */
export const NAV_KEYS = ["features", "howItWorks", "useCases", "security"] as const satisfies readonly PageKey[];
