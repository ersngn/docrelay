import type { ContactMessages } from "../i18n/messages/contacts.ts";
import type { ContactFailure } from "./contactApi.ts";
import type { ContactField, FieldProblem, FieldProblems } from "./contactRules.ts";
import { fillText } from "./text.ts";

/*
 * From a failure to the portal's own words (C01-T02 AC-8). API text, codes and identifiers never reach the page. Field
 * errors from the API are mapped by field and code; an unknown field or code gets the field's "invalid" text, and a field
 * the form does not show is reported as a form-level summary only.
 */
type Context = "load" | "create" | "update" | "archive" | "restore";

const FIELDS: readonly ContactField[] = ["type", "displayName", "email", "locale", "externalRef"];

export function apiFieldProblems(fields: readonly { field: string; code: string }[]): FieldProblems {
  const problems: FieldProblems = {};
  for (const { field, code } of fields) {
    if (!FIELDS.includes(field as ContactField)) continue;
    const problem: FieldProblem = code === "REQUIRED" ? "required" : code === "TOO_LONG" ? "tooLong" : "invalid";
    problems[field as ContactField] ??= problem;
  }
  return problems;
}

export function failureText(failure: ContactFailure, context: Context, copy: ContactMessages["failures"]): string {
  switch (failure.kind) {
    case "duplicate":
      return context === "restore" ? copy.restoreDuplicate : copy.duplicate;
    case "versionMismatch":
      return copy.versionMismatch;
    case "stateConflict":
      return context === "update" ? copy.stateConflictEdit : copy.stateConflictState;
    case "forbidden":
      return copy.forbidden;
    case "notFound":
      return copy.notFound;
    case "sessionExpired":
    case "unauthenticated":
      return copy.sessionExpired;
    case "rateLimited":
      return failure.retryAfterSeconds === null ? copy.rateLimited : fillText(copy.rateLimitedSeconds, { seconds: failure.retryAfterSeconds });
    case "inProgress":
      return copy.inProgress;
    case "idempotencyConflict":
      return copy.idempotencyConflict;
    case "network":
    case "unavailable":
    case "unexpected":
      return context === "load" ? copy.loadFailed : copy.ambiguous;
    case "preconditionRequired":
      return copy.versionMismatch;
    case "invalidCursor":
    case "validation":
    case "invalidCredentials":
      return copy.unexpected;
  }
}
