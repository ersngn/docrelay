import tokens from "@docrelay/design-tokens/tokens.json";
import type { Metadata, Viewport } from "next";
import { Inter } from "next/font/google";
import { notFound } from "next/navigation";

import { getDictionary } from "../../content/index.ts";
import { LOCALES, isLocale } from "../../lib/routes.ts";
import { INDEXING_APPROVED, siteUrl } from "../../lib/seo.ts";
import "../globals.css";

// Self-hosted at build time by next/font: no request to Google from visitors' browsers.
const inter = Inter({ subsets: ["latin", "latin-ext"], display: "swap", variable: "--font-inter" });

export const dynamicParams = false;

export function generateStaticParams() {
  return LOCALES.map((locale) => ({ locale }));
}

export async function generateMetadata({ params }: LayoutProps<"/[locale]">): Promise<Metadata> {
  const { locale } = await params;
  if (!isLocale(locale)) return {};
  const dict = getDictionary(locale);
  return {
    metadataBase: siteUrl(),
    title: { default: dict.pages.home.title, template: `%s · ${dict.meta.siteName}` },
    applicationName: dict.meta.siteName,
    formatDetection: { email: false, telephone: false, address: false },
    robots: INDEXING_APPROVED ? undefined : { index: false, follow: false },
  };
}

export const viewport: Viewport = {
  themeColor: tokens.brand.navy,
  colorScheme: "light",
};

export default async function LocaleLayout({ children, params }: LayoutProps<"/[locale]">) {
  const { locale } = await params;
  if (!isLocale(locale)) notFound();
  return (
    <html lang={locale} data-theme="light" className={inter.variable}>
      <body>{children}</body>
    </html>
  );
}
