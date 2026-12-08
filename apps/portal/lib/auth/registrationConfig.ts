import type { Locale } from "../i18n/locales.ts";

/*
 * Whether registration is open, and which documents the forms show (ADR-015 Amendment A5).
 *
 * Server-only configuration, default closed: the forms are rendered only when the terms version and the
 * addresses of the Terms and the Privacy Notice are configured. This is presentation, not enforcement: the
 * API decides (it refuses activation without a published terms version), and public registration stays a
 * deployment gate. A deployment sets these values only together with the published documents; development
 * and tests use visibly synthetic ones.
 *
 *   DOCRELAY_TERMS_VERSION              the published terms version (the API must be configured with the same value)
 *   DOCRELAY_TERMS_URL                  address template with {version} and {locale}
 *   DOCRELAY_PRIVACY_NOTICE_URL         address template with {locale}
 *   DOCRELAY_MARKETING_CONSENT_VERSION  optional; without it the marketing checkbox is not shown
 */
export interface RegistrationDocuments {
  termsVersion: string;
  termsUrl: string;
  privacyNoticeUrl: string;
  /** Null: marketing consent is closed and its checkbox is not rendered. */
  marketingConsentVersion: string | null;
}

export type RegistrationConfig = { open: false } | ({ open: true } & RegistrationDocuments);

type Environment = Readonly<Record<string, string | undefined>>;

const VERSION = /^[A-Za-z0-9._-]{1,40}$/;

/** An https address, or a path on the portal's own origin; never another scheme and never protocol-relative. */
function documentUrl(template: string | undefined, values: Record<string, string>): string | null {
  if (!template) return null;
  let address = template;
  for (const [name, value] of Object.entries(values)) address = address.replaceAll(`{${name}}`, encodeURIComponent(value));
  if (address.includes("{")) return null;
  // A same-origin path; browsers read "//" and "/\\" as another host.
  // Browsers drop tabs and line breaks from addresses, so "/\t/host" would become "//host".
  if (/[\s\u0000-\u001f\u007f]/.test(address)) return null;
  if (address.startsWith("/") && !address.startsWith("//") && !address.includes("\\")) return address;
  try {
    return new URL(address).protocol === "https:" ? address : null;
  } catch {
    return null;
  }
}

export function readRegistrationConfig(locale: Locale, env: Environment = process.env): RegistrationConfig {
  const termsVersion = env.DOCRELAY_TERMS_VERSION;
  if (!termsVersion || !VERSION.test(termsVersion)) return { open: false };

  const termsUrl = documentUrl(env.DOCRELAY_TERMS_URL, { version: termsVersion, locale });
  const privacyNoticeUrl = documentUrl(env.DOCRELAY_PRIVACY_NOTICE_URL, { locale });
  if (termsUrl === null || privacyNoticeUrl === null) return { open: false };

  const marketing = env.DOCRELAY_MARKETING_CONSENT_VERSION;
  return { open: true, termsVersion, termsUrl, privacyNoticeUrl, marketingConsentVersion: marketing && VERSION.test(marketing) ? marketing : null };
}
