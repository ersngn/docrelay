import { NextResponse, type NextRequest } from "next/server.js";

import { isLocale, LOCALE_COOKIE } from "./lib/i18n/locales.ts";
import { negotiateLocale } from "./lib/i18n/negotiation.ts";

/*
 * Locale handling before routing (F05-T03). Not an authorization boundary: guards run in the route
 * segments. Registered only for "/" and the dynamic guarded areas; static assets and any future API
 * routes never reach it.
 *
 *  - "/": negotiate (saved preference > Accept-Language > en) and redirect to one of two fixed
 *    paths. Nothing from the request is echoed.
 *  - /{unsupported}/(w|r|ops)/…, /{unsupported}/login (I02), /{unsupported}/(workspaces|onboarding) (W01) and
 *    /{unsupported}/account (I04; per-request pages): stays a 404 and is never redirected to a "nearest" locale. It is
 *    rewritten to a path that matches no route, so the bilingual app/global-not-found.tsx renders
 *    (otherwise the [locale] root layout's notFound() has no boundary above it and Next.js shows its
 *    unstyled default page without a lang attribute). The URL in the address bar is unchanged.
 */
const UNSUPPORTED_LOCALE_PATH = "/unsupported-locale";
const GUARDED_AREAS = new Set(["w", "r", "ops"]);
/** Areas whose unsupported-locale URLs are rewritten to the bilingual 404 (I02 adds sign-in; W01 selection and onboarding). */
const REWRITTEN_AREAS = new Set([...GUARDED_AREAS, "login", "workspaces", "onboarding", "account"]);

export function proxy(request: NextRequest) {
  const { pathname } = request.nextUrl;
  if (pathname === "/") {
    const locale = negotiateLocale({
      cookie: request.cookies.get(LOCALE_COOKIE)?.value,
      acceptLanguage: request.headers.get("accept-language"),
    });
    // Fixed path on the request's own origin; Next.js relativizes same-origin redirect locations.
    const response = NextResponse.redirect(new URL(`/${locale}`, request.nextUrl.origin), 307);
    response.headers.set("Cache-Control", "no-store");
    response.headers.set("Vary", "Accept-Language, Cookie");
    return response;
  }
  const [, locale, area] = pathname.split("/");
  if (!isLocale(locale) && REWRITTEN_AREAS.has(area ?? "")) {
    return NextResponse.rewrite(new URL(UNSUPPORTED_LOCALE_PATH, request.nextUrl.origin));
  }
  return NextResponse.next();
}

export const config = { matcher: ["/", "/:locale/:area(w|r|ops)/:path*", "/:locale/login", "/:locale/workspaces", "/:locale/onboarding", "/:locale/account"] };
