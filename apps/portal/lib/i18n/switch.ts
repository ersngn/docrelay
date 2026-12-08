import { safeReturnPath } from "../auth/returnTo.ts";
import { isLocale, type Locale } from "./locales.ts";

/*
 * Same route in another locale. Only the locale prefix changes, so the destination re-runs every
 * server-side guard: switching language never grants access to anything. Returns null (no switch is
 * offered) unless the path has an exact, known shape:
 *  - no locale prefix, empty segments ("//") or an unknown area: never builds a target from
 *    arbitrary input;
 *  - recipient routes: only the allow-listed token-free routes, exactly /{locale}/r/{route}. The
 *    opaque token route /r/{token} and anything deeper are never switched, so a token is never copied
 *    into another URL;
 *  - pre-authentication pages: exactly /{locale}/signup, /{locale}/verify-email and /{locale}/login, nothing deeper.
 */
const TOKEN_FREE_RECIPIENT_ROUTES = new Set(["request"]);
const AREAS = new Set(["w", "r", "ops"]);
const AUTH_PAGES = new Set(["signup", "verify-email", "login"]);

export function localeSwitchPath(pathname: string, target: Locale): string | null {
  if (!pathname.startsWith("/")) return null;
  const [current, ...rest] = pathname.split("/").slice(1);
  if (!isLocale(current)) return null;
  if (rest.length === 1 && rest[0] === "") rest.pop(); // "/tr/" -> "/tr"
  if (rest.some((segment) => segment === "")) return null;
  const [area] = rest;
  if (area !== undefined && AUTH_PAGES.has(area)) return rest.length === 1 ? `/${target}/${area}` : null;
  if (area !== undefined && !AREAS.has(area)) return null;
  if (area === "r" && !(rest.length === 2 && TOKEN_FREE_RECIPIENT_ROUTES.has(rest[1]!))) return null;
  return `/${target}${rest.length ? `/${rest.join("/")}` : ""}`;
}

/**
 * Full switch target. Query and hash are kept for business and ops views (filters, anchors) but
 * dropped on recipient routes, where a future exchange flow might carry secrets in them.
 *
 * Pre-authentication pages never copy the address bar's query or hash. The verification page keeps
 * its link token in memory after removing it from the address; it passes the token as
 * `carriedFragment`, so the same page in the other language can read it again. A fragment stays in
 * the browser: it is never sent to a server.
 *
 * The sign-in page keeps only its validated `returnTo`, moved to the target language; never `reason`, and never what
 * was typed into the form (owner decision Q12: the address is not carried over a language switch).
 */
export function localeSwitchUrl(location: { pathname: string; search: string; hash: string }, target: Locale, carriedFragment?: string): string | null {
  const path = localeSwitchPath(location.pathname, target);
  if (path === null) return null;
  const area = path.split("/")[2];
  if (area === "r") return path;
  if (area === "login") {
    const returnTo = safeReturnPath(new URLSearchParams(location.search).get("returnTo"));
    const moved = returnTo === null ? null : `/${target}${returnTo.slice(3)}`;
    return moved !== null && moved !== `/${target}` ? `${path}?${new URLSearchParams({ returnTo: moved })}` : path;
  }
  if (area !== undefined && AUTH_PAGES.has(area)) return carriedFragment ? `${path}#${carriedFragment}` : path;
  return path + location.search + location.hash;
}
