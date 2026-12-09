import type { Metadata } from "next";
import { notFound } from "next/navigation";
import type { ReactNode } from "react";

import { isLocale, LOCALES } from "../../lib/i18n/locales.ts";
import "../globals.css";
import { ThemeInitScript } from "../../components/ThemeInitScript.tsx";

/*
 * Portal root for /tr and /en (SAD §5: app/[locale]/(business|recipient|platform)). Only the two
 * approved locales exist; anything else is a 404. Locale negotiation for "/" and switching are F05-T03.
 */
export const dynamicParams = false;

export function generateStaticParams() {
  return LOCALES.map((locale) => ({ locale }));
}

export const metadata: Metadata = {
  title: "DocRelay",
  robots: { index: false, follow: false },
};

export default async function LocaleLayout({ children, params }: { children: ReactNode; params: Promise<{ locale: string }> }) {
  const { locale } = await params;
  if (!isLocale(locale)) notFound();
  return (
    <html lang={locale} suppressHydrationWarning>
      <head>
        <ThemeInitScript />
      </head>
      <body>{children}</body>
    </html>
  );
}
