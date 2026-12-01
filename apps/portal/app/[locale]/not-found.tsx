"use client";

import { EmptyState } from "@docrelay/ui/empty-state";
import { Link } from "@docrelay/ui/link";
import NextLink from "next/link";
import { useParams, usePathname } from "next/navigation";

import { PortalFrame } from "../../components/PortalFrame.tsx";
import { resolveLocale } from "../../lib/i18n/locales.ts";
import { errors } from "../../lib/i18n/messages/errors.ts";
import { surfaceOf } from "../../lib/surface.ts";

/*
 * Localized 404 for notFound() inside a locale: malformed ids, unknown workspaces and workspaces the
 * caller is not a member of all render this same page (indistinguishable, UX §09 403/404). It echoes
 * nothing from the URL and offers no retry: a 404 is not a transient error.
 */
export default function LocaleNotFound() {
  const locale = resolveLocale(useParams<{ locale?: string }>().locale);
  const copy = errors[locale].notFound;
  return (
    <PortalFrame locale={locale} surface={surfaceOf(usePathname()) === "recipient" ? "recipient" : "business"}>
      <title>{copy.documentTitle}</title>
      <div data-not-found="">
        <EmptyState
          variant="no-access"
          title={copy.title}
          description={copy.body}
          headingLevel={1}
          action={
            <Link asChild variant="standalone">
              <NextLink href={`/${locale}`} prefetch={false}>
                {copy.home}
              </NextLink>
            </Link>
          }
        />
      </div>
    </PortalFrame>
  );
}
