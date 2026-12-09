import { EmptyState } from "@docrelay/ui/empty-state";
import { Link } from "@docrelay/ui/link";
import { SkipLink } from "@docrelay/ui/skip-link";
import type { Metadata } from "next";

import { LOCALES } from "../lib/i18n/locales.ts";
import { common } from "../lib/i18n/messages/common.ts";
import { errors } from "../lib/i18n/messages/errors.ts";
import "./globals.css";
import { ThemeInitScript } from "../components/ThemeInitScript.tsx";

/*
 * 404 for URLs that match no route, including unsupported locale prefixes (/de/…, /TR/…) and paths
 * without a prefix. The locale is unknown here, so the page is bilingual (TR section marked lang="tr")
 * and never redirects to a "nearest" locale. It reads nothing from the URL (Next.js
 * `experimental.globalNotFound`; it bypasses the [locale] root layout, so it brings its own document).
 */
export const metadata: Metadata = {
  title: `${errors.en.notFound.documentTitle} · ${errors.tr.notFound.documentTitle}`,
  robots: { index: false, follow: false },
};

export default function GlobalNotFound() {
  return (
    <html lang="en" suppressHydrationWarning>
      <head>
        <ThemeInitScript />
      </head>
      <body>
        <div className="flex min-h-dvh flex-col bg-dr-canvas text-dr-text">
          <SkipLink href="#main-content">{common.en.skip}</SkipLink>
          <header className="flex min-h-16 items-center border-b border-dr-border bg-dr-surface px-4 tablet:px-6">
            <span className="type-section">{common.en.brand}</span>
          </header>
          <main id="main-content" tabIndex={-1} className="mx-auto flex w-full max-w-[40rem] flex-1 flex-col gap-6 px-4 py-10 focus:outline-none" data-not-found="">
            {LOCALES.map((locale, i) => (
              <div key={locale} lang={locale}>
                <EmptyState
                  variant="no-access"
                  title={errors[locale].notFound.title}
                  description={errors[locale].notFound.body}
                  headingLevel={i === 0 ? 1 : 2}
                  action={
                    <Link variant="standalone" href={`/${locale}`}>
                      {errors[locale].notFound.home}
                    </Link>
                  }
                />
              </div>
            ))}
          </main>
        </div>
      </body>
    </html>
  );
}
