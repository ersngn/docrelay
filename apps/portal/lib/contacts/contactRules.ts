import type { components } from "@docrelay/api-types";

/*
 * Client-side contact field checks (C01 D01/D14 and owner decision A, mirrored). They are a usability aid only: the API
 * validates every request again and its answer wins. Nothing here changes a value: a field is either sent as typed or
 * reported, never trimmed into something else or stripped of characters (owner decision A: reject, never remove).
 */
export type ContactView = components["schemas"]["ContactView"];
export type ContactType = components["schemas"]["ContactType"];
export type ContactLocale = ContactView["locale"];

export const CONTACT_TYPES: readonly ContactType[] = ["person", "organization"];
export const CONTACT_LOCALES: readonly ContactLocale[] = ["tr", "en"];

export const DISPLAY_NAME_MAX = 160;
export const EMAIL_MAX = 254;
export const EXTERNAL_REF_MAX = 120;

export type FieldProblem = "required" | "tooLong" | "invalid";
export type ContactField = "type" | "displayName" | "email" | "locale" | "externalRef";
export type FieldProblems = Partial<Record<ContactField, FieldProblem>>;

export interface ContactFormValues {
  type: ContactType | "";
  displayName: string;
  email: string;
  locale: ContactLocale | "";
  externalRef: string;
}

const codePoints = (value: string) => [...value].length;
/** Unicode control (Cc) or format (Cf) code points: owner decision A for `externalRef`. */
const CONTROL_OR_FORMAT = /[\p{Cc}\p{Cf}]/u;
/** Lone surrogates and private-use code points (W01 name rules, Cs/Co). */
const BROKEN_OR_PRIVATE = /[\p{Cs}\p{Co}]/u;
/** displayName: controls, format characters other than ZWNJ/ZWJ, line and paragraph separators. */
const NAME_FORBIDDEN = /[\p{Cc}\p{Zl}\p{Zp}]|(?![\u200C\u200D])\p{Cf}/u;
const NAME_BLANK = /^[\s\u200C\u200D]*$/u;
const EMAIL_SHAPE = /^[\x21-\x7e]+$/;

export function displayNameProblem(raw: string): FieldProblem | null {
  if (BROKEN_OR_PRIVATE.test(raw) || NAME_FORBIDDEN.test(raw)) return "invalid";
  const value = raw.normalize("NFC").trim();
  if (value === "" || NAME_BLANK.test(value)) return "required";
  return codePoints(value) > DISPLAY_NAME_MAX ? "tooLong" : null;
}

export function emailProblem(raw: string): FieldProblem | null {
  const value = raw.replace(/^[ \t\r\n]+|[ \t\r\n]+$/g, "");
  if (value === "") return "required";
  if (value.length > EMAIL_MAX) return "tooLong";
  const at = value.indexOf("@");
  const valid = value.length >= 3 && EMAIL_SHAPE.test(value) && at > 0 && at === value.lastIndexOf("@") && at < value.length - 1;
  return valid ? null : "invalid";
}

/** The reference as entered. Blank is the caller's decision (omitted on create, see `updateBody` on update). */
export function externalRefProblem(raw: string): FieldProblem | null {
  if (BROKEN_OR_PRIVATE.test(raw) || CONTROL_OR_FORMAT.test(raw)) return "invalid";
  const value = raw.trim();
  if (value === "") return null;
  return codePoints(value) > EXTERNAL_REF_MAX ? "tooLong" : null;
}

export function formProblems(values: ContactFormValues): FieldProblems {
  const problems: FieldProblems = {};
  if (!CONTACT_TYPES.includes(values.type as ContactType)) problems.type = "required";
  const name = displayNameProblem(values.displayName);
  if (name) problems.displayName = name;
  const email = emailProblem(values.email);
  if (email) problems.email = email;
  if (!CONTACT_LOCALES.includes(values.locale as ContactLocale)) problems.locale = "required";
  const reference = externalRefProblem(values.externalRef);
  if (reference) problems.externalRef = reference;
  return problems;
}

/** Owner, Admin and Member write; Viewer reads only (UX-D07 Contacts). Presentation only: the API decides. */
export function canWriteContacts(role: "owner" | "admin" | "member" | "viewer"): boolean {
  return role !== "viewer";
}
