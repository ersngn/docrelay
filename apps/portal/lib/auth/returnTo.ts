import type { Locale } from "../i18n/locales.ts";

/*
 * Where sign-in may send the browser afterwards (I02, design note §5.3; W01 D-12). Only same-origin paths of an exact,
 * known shape are accepted: the locale root, workspace selection, onboarding or account security (/{tr|en}/workspaces,
 * /{tr|en}/onboarding, /{tr|en}/account; I04),
 * or a workspace route /{tr|en}/w/{uuid}[/segment…] (the workspace page decides whether the signed-in user may see it;
 * this only prevents open redirects). Everything else — absolute and protocol-relative
 * URLs, schemes, backslashes, encoded slashes, backslashes or dots, control characters, whitespace, "..", query or
 * fragment, the sign-in page itself — falls back to the default destination.
 */
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;
const SEGMENT = /^[a-z0-9][a-z0-9-]{0,63}$/;
const MAX_LENGTH = 512;

/** W01 D-12: after sign-in the workspace list, which sends a user without a workspace on to onboarding. */
export function defaultDestination(locale: Locale): string {
  return `/${locale}/workspaces`;
}

/** The validated return path, or null. */
export function safeReturnPath(value: unknown): string | null {
  if (typeof value !== "string" || value.length === 0 || value.length > MAX_LENGTH) return null;
  if (!value.startsWith("/") || value.startsWith("//")) return null;
  // Raw characters that browsers or servers might reinterpret, and any percent-encoding at all.
  if (/[\\\s%?#]/.test(value) || /[\u0000-\u001f\u007f]/.test(value)) return null;
  const segments = value.split("/").slice(1);
  if (segments.at(-1) === "") segments.pop(); // "/tr/" -> "/tr"
  const [locale, area, id, ...rest] = segments;
  if (locale !== "tr" && locale !== "en") return null;
  if (area === undefined) return `/${locale}`;
  if ((area === "workspaces" || area === "onboarding" || area === "account") && id === undefined && rest.length === 0) return `/${locale}/${area}`;
  if (area !== "w" || id === undefined || !UUID.test(id)) return null;
  if (!rest.every((segment) => SEGMENT.test(segment))) return null;
  return `/${[locale, area, id.toLowerCase(), ...rest].join("/")}`;
}

/** The destination after sign-in: the validated `returnTo`, or the workspace list. */
export function signInDestination(returnTo: unknown, locale: Locale): string {
  return safeReturnPath(returnTo) ?? defaultDestination(locale);
}

/** The sign-in URL that returns to `path` afterwards (only a safe path is carried). */
export function signInUrl(locale: Locale, path?: string, reason?: "expired" | "signedOut"): string {
  const query = new URLSearchParams();
  const safe = path === undefined ? null : safeReturnPath(path);
  if (safe !== null && safe !== defaultDestination(locale)) query.set("returnTo", safe);
  if (reason) query.set("reason", reason);
  const search = query.toString();
  return `/${locale}/login${search ? `?${search}` : ""}`;
}
