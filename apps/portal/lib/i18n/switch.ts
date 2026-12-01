import { isLocale, type Locale } from "./locales.ts";

/*
 * Same route in another locale. Only the locale prefix changes, so the destination re-runs every
 * server-side guard: switching language never grants access to anything. Returns null (no switch is
 * offered) unless the path has an exact, known shape:
 *  - no locale prefix, empty segments ("//") or an unknown area: never builds a target from
 *    arbitrary input;
 *  - recipient routes: only the allow-listed token-free routes, exactly /{locale}/r/{route}. The
 *    opaque token route /r/{token} and anything deeper are never switched, so a token is never copied
 *    into another URL.
 */
const TOKEN_FREE_RECIPIENT_ROUTES = new Set(["request"]);
const AREAS = new Set(["w", "r", "ops"]);

export function localeSwitchPath(pathname: string, target: Locale): string | null {
  if (!pathname.startsWith("/")) return null;
  const [current, ...rest] = pathname.split("/").slice(1);
  if (!isLocale(current)) return null;
  if (rest.length === 1 && rest[0] === "") rest.pop(); // "/tr/" -> "/tr"
  if (rest.some((segment) => segment === "")) return null;
  const [area] = rest;
  if (area !== undefined && !AREAS.has(area)) return null;
  if (area === "r" && !(rest.length === 2 && TOKEN_FREE_RECIPIENT_ROUTES.has(rest[1]!))) return null;
  return `/${target}${rest.length ? `/${rest.join("/")}` : ""}`;
}

/**
 * Full switch target. Query and hash are kept for business and ops views (filters, anchors) but
 * dropped on recipient routes, where a future exchange flow might carry secrets in them.
 */
export function localeSwitchUrl(location: { pathname: string; search: string; hash: string }, target: Locale): string | null {
  const path = localeSwitchPath(location.pathname, target);
  if (path === null) return null;
  return path.split("/")[2] === "r" ? path : path + location.search + location.hash;
}
