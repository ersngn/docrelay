import type { AuthMessages } from "../i18n/messages/auth.ts";
import type { FieldFailure, IdentityFailure } from "./identityApi.ts";

type FieldErrorKey = keyof AuthMessages["fieldError"];

/*
 * From an API answer to a text key. The API's own messages are never shown: the portal decides by field and
 * code, so the wording stays in one catalog and nothing unexpected reaches the page.
 */
const FIELD_ERROR_KEYS: Record<string, Record<string, FieldErrorKey>> = {
  email: { REQUIRED: "emailRequired", TOO_SHORT: "emailInvalid", TOO_LONG: "emailTooLong", INVALID_FORMAT: "emailInvalid" },
  displayName: { REQUIRED: "displayNameRequired", TOO_LONG: "displayNameTooLong" },
  password: { REQUIRED: "passwordRequired", TOO_SHORT: "passwordTooShort", TOO_LONG: "passwordTooLong", INVALID: "passwordRejected" },
  acceptTerms: { REQUIRED: "termsRequired" },
};

/** The text key of an API field error; an unknown field or code gets the neutral text. */
export function fieldErrorKey({ field, code }: FieldFailure): FieldErrorKey {
  return FIELD_ERROR_KEYS[field]?.[code] ?? "invalid";
}

/** The published versions differ from the ones this page displayed (or marketing consent was closed meanwhile). */
export function isStaleConsent(fields: readonly FieldFailure[]): boolean {
  return fields.some(({ field }) => field === "termsVersion" || field === "marketingConsent" || field === "marketingConsentVersion");
}

/** The one answer for a link that is invalid, expired or already used. */
export function isRejectedLink(fields: readonly FieldFailure[]): boolean {
  return fields.some(({ field }) => field === "token");
}

/** Form-level text for a failure that is not about a field. */
export function failureText(failure: Exclude<IdentityFailure, { kind: "validation" }>, copy: AuthMessages["formError"]): string {
  switch (failure.kind) {
    case "rateLimited": {
      const seconds = failure.retryAfterSeconds;
      if (seconds === null) return copy.rateLimited;
      // I04 second-factor cooldowns run up to hours: past 90 minutes the wait is given in hours.
      if (seconds >= 5_400) return copy.rateLimitedHours.replace("{hours}", String(Math.ceil(seconds / 3_600)));
      return seconds >= 90 ? copy.rateLimitedMinutes.replace("{minutes}", String(Math.ceil(seconds / 60))) : copy.rateLimitedSeconds.replace("{seconds}", String(seconds));
    }
    case "unavailable":
      return copy.unavailable;
    case "network":
      return copy.network;
    case "sessionExpired":
      return copy.sessionExpired;
    case "invalidCredentials": // shown by the sign-in form itself (signIn.invalidCredentials)
    case "unauthenticated":
    case "unexpected":
      return copy.unexpected;
  }
}
