import type { components } from "@docrelay/api-types";

import type { ContactFormValues, ContactLocale, ContactType, ContactView } from "./contactRules.ts";

/*
 * Request bodies from form values (ContactCreate, ContactUpdate). Values are sent as typed: the API trims and normalizes,
 * and a prohibited character is a field error before anything is sent, never removed here.
 *
 * CR-C01-01 three-state `externalRef` on update: omitted keeps the value, a string replaces it, `null` clears it. `null`
 * is sent only when the contact HAS a reference and the user removed it (the Remove control or an emptied field); an
 * empty field on a contact without a reference is simply omitted, never an accidental `null`.
 */
export type ContactCreate = components["schemas"]["ContactCreate"];
export type ContactUpdate = components["schemas"]["ContactUpdate"];

export function createBody(values: ContactFormValues): ContactCreate {
  const body: ContactCreate = {
    type: values.type as ContactType,
    displayName: values.displayName,
    email: values.email,
    locale: values.locale as ContactLocale,
  };
  if (values.externalRef.trim() !== "") body.externalRef = values.externalRef;
  return body;
}

/** The changed members only, or null when nothing changed (the API requires at least one member). */
export function updateBody(original: ContactView, values: ContactFormValues, removeReference: boolean): ContactUpdate | null {
  const body: ContactUpdate = {};
  if (values.type !== original.type) body.type = values.type as ContactType;
  if (values.displayName !== original.displayName) body.displayName = values.displayName;
  if (values.email !== original.email) body.email = values.email;
  if (values.locale !== original.locale) body.locale = values.locale as ContactLocale;

  const current = original.externalRef ?? null;
  const blank = values.externalRef.trim() === "";
  if (removeReference || blank) {
    if (current !== null) body.externalRef = null;
  } else if (values.externalRef !== current) {
    body.externalRef = values.externalRef;
  }
  return Object.keys(body).length === 0 ? null : body;
}

/** Form values of an existing contact. */
export function formValuesOf(contact: ContactView): ContactFormValues {
  return { type: contact.type, displayName: contact.displayName, email: contact.email, locale: contact.locale, externalRef: contact.externalRef ?? "" };
}

/** A stable string of a payload, used only to decide whether an idempotency key may be reused (memory only). */
export function payloadFingerprint(payload: unknown): string {
  return JSON.stringify(payload);
}
