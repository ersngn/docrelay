import { isLocale, type Locale } from "./locales.ts";

/*
 * Same route in another locale. Only the locale prefix changes, so the destination re-runs every
 * server-side guard: switching language never grants access to anything. Returns null when no safe
 * target exists:
 *  - the path has no supported locale prefix (never builds a target from arbitrary input);
 *  - recipient token routes (/r/{token}): the opaque token is never copied into another URL. Only the
 *    token-free recipient routes below are switchable; unknown /r/ children are treated as tokens.
 */
const TOKEN_FREE_RECIPIENT_ROUTES = new Set(["request"]);

export function localeSwitchPath(pathname: string, target: Locale): string | null {
  if (!pathname.startsWith("/") || pathname.startsWith("//")) return null;
  const segments = pathname.split("/").slice(1);
  const [current, ...rest] = segments;
  if (!isLocale(current)) return null;
  if (rest[0] === "r" && rest[1] !== undefined && !TOKEN_FREE_RECIPIENT_ROUTES.has(rest[1])) return null;
  const tail = rest.length ? `/${rest.join("/")}` : "";
  return `/${target}${tail}`;
}
