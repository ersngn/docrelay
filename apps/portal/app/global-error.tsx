"use client";

import { useParams } from "next/navigation";

import { ErrorRecovery } from "../components/ErrorRecovery.tsx";
import { PortalFrame } from "../components/PortalFrame.tsx";
import { resolveLocale } from "../lib/i18n/locales.ts";
import { errors } from "../lib/i18n/messages/errors.ts";
import "./globals.css";
import { ThemeInitScript } from "../components/ThemeInitScript.tsx";

/*
 * Last-resort boundary for errors in the root layout. It replaces the document, so it renders its
 * own <html lang> and styles. Same rules as every boundary: no thrown value, no logging, no promise
 * that retrying succeeds.
 */
export default function GlobalError({ retry }: { error: unknown; retry: () => void }) {
  const locale = resolveLocale(useParams<{ locale?: string }>()?.locale);
  return (
    <html lang={locale} suppressHydrationWarning>
      <head>
        <ThemeInitScript />
      </head>
      <body>
        <title>{errors[locale].error.documentTitle}</title>
        <PortalFrame locale={locale}>
          <ErrorRecovery locale={locale} retry={retry} />
        </PortalFrame>
      </body>
    </html>
  );
}
