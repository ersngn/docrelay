/*
 * The shapes of the second factors (I04 design §5.3, §5.5; contract MfaCode, MfaConfirm, DisableMfaRequest): a TOTP code
 * is exactly 6 digits; a recovery code is 12 Base64URL characters and case-sensitive. Whitespace a user may type or
 * paste (spaces, tabs, line breaks) is removed; nothing else is changed — never the case of a recovery code.
 */
export const TOTP_CODE = /^[0-9]{6}$/;
export const RECOVERY_CODE = /^[A-Za-z0-9_-]{12}$/;

export function normalizeCode(value: string): string {
  return value.replace(/\s+/g, "");
}

/** Either factor (disable and step-up accept both). */
export function isSecondFactor(value: string): boolean {
  return TOTP_CODE.test(value) || RECOVERY_CODE.test(value);
}
