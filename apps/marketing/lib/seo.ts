// Per-locale metadata, canonical/hreflang, robots and sitemap for the marketing preview.
import type { Metadata, MetadataRoute } from "next";

import { getDictionary } from "../content/index.ts";
import { LOCALES, PAGE_KEYS, alternatePaths, pathFor, type Locale, type PageKey } from "./routes.ts";

/**
 * Public indexing requires explicit owner approval (marketing rules, MARKETING_PRD). Changing this
 * is a reviewed decision, not a configuration toggle; tests and the X-Robots-Tag header enforce it.
 */
export const INDEXING_APPROVED = false as const;

const OG_LOCALE: Record<Locale, string> = { tr: "tr_TR", en: "en_US" };

/** Absolute base URL for canonical links. The domain is provisional, so it comes from the environment. */
export function siteUrl(env: Record<string, string | undefined> = process.env): URL {
  const url = new URL(env.MARKETING_SITE_URL || "http://localhost:3001");
  if (url.protocol !== "https:" && url.protocol !== "http:") {
    throw new Error("MARKETING_SITE_URL must be an http(s) URL");
  }
  return url;
}

const NO_INDEX = { index: false, follow: false, googleBot: { index: false, follow: false } };

export function pageMetadata(locale: Locale, key: PageKey): Metadata {
  const dict = getDictionary(locale);
  const page = dict.pages[key];
  const path = pathFor(locale, key);
  return {
    // The home title already contains the brand; sub-pages use the layout's "%s · DocRelay" template.
    title: key === "home" ? { absolute: page.title } : page.title,
    description: page.description,
    alternates: {
      canonical: path,
      languages: { ...alternatePaths(key), "x-default": "/" },
    },
    openGraph: {
      type: "website",
      siteName: dict.meta.siteName,
      locale: OG_LOCALE[locale],
      alternateLocale: LOCALES.filter((l) => l !== locale).map((l) => OG_LOCALE[l]),
      url: path,
      title: page.title,
      description: page.description,
      // Explicit, because a page-level openGraph object replaces the one inherited from the layout.
      images: [{ url: `/${locale}/og-image`, width: 1200, height: 630, alt: dict.meta.ogAlt }],
    },
    twitter: {
      card: "summary_large_image",
      title: page.title,
      description: page.description,
      images: [`/${locale}/og-image`],
    },
    robots: INDEXING_APPROVED ? undefined : NO_INDEX,
  };
}

export function robotsPolicy(): MetadataRoute.Robots {
  // Preview: disallow everything. A public policy needs owner approval first.
  return { rules: [{ userAgent: "*", disallow: "/" }] };
}

export function sitemapEntries(): MetadataRoute.Sitemap {
  const base = siteUrl();
  const abs = (p: string) => new URL(p, base).href;
  return LOCALES.flatMap((locale) =>
    PAGE_KEYS.map((key) => {
      const alt = alternatePaths(key);
      return {
        url: abs(pathFor(locale, key)),
        changeFrequency: "monthly" as const,
        priority: key === "home" ? 1 : 0.7,
        alternates: { languages: { tr: abs(alt.tr), en: abs(alt.en) } },
      };
    }),
  );
}
