"use client";

import { useParams, usePathname } from "next/navigation";

import { ErrorRecovery } from "../../components/ErrorRecovery.tsx";
import { PortalFrame } from "../../components/PortalFrame.tsx";
import { resolveLocale } from "../../lib/i18n/locales.ts";
import { errors } from "../../lib/i18n/messages/errors.ts";
import { surfaceOf } from "../../lib/surface.ts";

/*
 * Full-page boundary for unexpected errors below the locale root, including a failing surface
 * layout (business, recipient session, ops), where no verified shell exists. Renders the neutral
 * frame for the surface (recipient keeps its pre-auth frame) and never the thrown value. Expected
 * authorization outcomes never get here: denials render AccessState and not-found renders the 404.
 */
export default function LocaleError({ retry }: { error: unknown; retry: () => void }) {
  const locale = resolveLocale(useParams<{ locale?: string }>().locale);
  return (
    <PortalFrame locale={locale} surface={surfaceOf(usePathname()) === "recipient" ? "recipient" : "business"}>
      <title>{errors[locale].error.documentTitle}</title>
      <ErrorRecovery locale={locale} retry={retry} />
    </PortalFrame>
  );
}
