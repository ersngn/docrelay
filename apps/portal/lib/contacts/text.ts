import { signInUrl } from "../auth/returnTo.ts";
import type { Locale } from "../i18n/locales.ts";

/**
 * Fills `{name}`-style placeholders with literal values. A function replacer, so a value such as a display name holding
 * `$&` or `$'` is inserted as written, never expanded as a replacement pattern (security review Nit-1).
 */
export function fillText(template: string, values: Readonly<Record<string, string | number>>): string {
  return template.replace(/\{(\w+)\}/g, (match, key: string) => (Object.hasOwn(values, key) ? String(values[key]) : match));
}

/**
 * The expired-session sign-in URL for the current page, through the shared validator (lib/auth/returnTo.ts): an
 * unusable path simply falls back to the default destination (security review Nit-2).
 */
export function expiredSignInUrl(locale: Locale, pathname: string): string {
  return signInUrl(locale, pathname, "expired");
}

/** A full document load to sign in again (as in W01): the sign-in page starts a fresh session. */
export function goToSignIn(locale: Locale): void {
  window.location.assign(expiredSignInUrl(locale, window.location.pathname));
}
