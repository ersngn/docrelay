import type { SettingsMessages } from "../i18n/messages/settings.ts";
import { isAmbiguous, isStale, type SettingsFailure } from "./settingsApi.ts";

/* The wording of the settings page's outcomes (W02-T02): failure kinds in, portal text out; API text is never shown. */
export type Notice = { tone: "success" | "info" | "warning" | "error"; title?: string; text: string; reload?: boolean };

/**
 * The notice of a failed save. Stale → keep the input, offer the latest values. A request that may have been applied
 * (sent, then no definite answer) → "not confirmed", offer the latest values. Nothing sent (review m-1) → a plain error;
 * saving again is safe. A 400 without a highlighted field gets the generic text (review m-5).
 */
export function failureNotice(failure: SettingsFailure, requestSent: boolean, fieldShown: boolean, copy: SettingsMessages): Notice {
  if (isStale(failure)) return { tone: "warning", title: copy.failures.staleTitle, text: copy.failures.stale, reload: true };
  if (isAmbiguous(failure) && requestSent) return { tone: "warning", title: copy.failures.ambiguousTitle, text: copy.failures.ambiguous, reload: true };
  if (isAmbiguous(failure)) return { tone: "error", text: copy.failures.notSent };
  if (failure.kind === "validation" && !fieldShown) return { tone: "error", text: copy.failures.notSaved };
  return { tone: "error", text: failureText(failure, copy) };
}

export function failureText(failure: SettingsFailure, copy: SettingsMessages): string {
  switch (failure.kind) {
    case "validation":
      return copy.failures.validation;
    case "domainValidation":
      return copy.failures.reminder;
    case "forbidden":
      return copy.failures.forbidden;
    case "notFound":
      return copy.failures.notFound;
    case "versionMismatch":
    case "preconditionRequired":
      return copy.failures.stale;
    case "sessionExpired":
    case "unauthenticated": // review m-2: a session that ended while the form was open
      return copy.failures.sessionExpired;
    case "rateLimited":
      return copy.failures.rateLimited;
    case "unavailable":
      return copy.failures.unavailable;
    default:
      return copy.failures.unexpected;
  }
}
