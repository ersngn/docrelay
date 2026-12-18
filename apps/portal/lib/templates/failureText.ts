import { fillText } from "../contacts/text.ts";
import type { TemplateMessages } from "../i18n/messages/templates.ts";
import type { TemplateFailure } from "./templateApi.ts";

/*
 * From a Templates failure to the portal's own words (T02-T02). API text, codes and identifiers never reach the page.
 * `context` distinguishes a creation (idempotent: the same request may be retried) from a save of an existing template
 * (no key: a retry after an unknown outcome may meet 412, which then asks for a reload).
 */
export function templateFailureText(failure: TemplateFailure, context: "load" | "create" | "save", copy: TemplateMessages["failures"]): string {
  switch (failure.kind) {
    case "versionMismatch":
    case "preconditionRequired":
      return copy.versionMismatch;
    case "stateConflict":
      return copy.stateConflict;
    case "forbidden":
      return copy.forbidden;
    case "notFound":
      return copy.notFound;
    case "sessionExpired":
    case "unauthenticated":
      return copy.sessionExpired;
    case "rateLimited":
      if (failure.retryAfterSeconds === null) return copy.rateLimitedSoon;
      return failure.retryAfterSeconds === 1 ? copy.rateLimitedOne : fillText(copy.rateLimited, { seconds: failure.retryAfterSeconds });
    case "inProgress":
      return copy.inProgress;
    case "idempotencyConflict":
      return copy.idempotencyConflict;
    case "tooLarge":
      return copy.tooLarge;
    case "incomplete":
      return context === "load" ? copy.incomplete : context === "create" ? copy.ambiguousCreate : copy.ambiguousSave;
    case "network":
    case "unavailable":
    case "unexpected":
      return context === "load" ? (failure.kind === "network" ? copy.network : failure.kind === "unavailable" ? copy.unavailable : copy.loadFailed) : context === "create" ? copy.ambiguousCreate : copy.ambiguousSave;
    case "validation":
    case "domain":
    case "invalidCredentials":
    case "invalidCursor":
      return copy.unexpected;
    default: {
      const exhaustive: never = failure;
      return String(exhaustive);
    }
  }
}
