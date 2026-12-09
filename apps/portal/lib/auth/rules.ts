import { z } from "zod";

/*
 * The request rules of the Identity contract (docs/api/openapi.yaml; AccountRules, VerificationRules and
 * AccountValidationRules in the Identity module), mirrored for early feedback. The API stays the authority: it
 * validates again, and its field errors are shown the same way.
 *
 * Issue messages are the keys of the `fieldError` texts (lib/i18n/messages/auth.ts), never display text.
 */
export const EMAIL_MAX_LENGTH = 254;
export const DISPLAY_NAME_MAX_LENGTH = 120;
export const PASSWORD_MIN_LENGTH = 12;
export const PASSWORD_MAX_LENGTH = 128;
export const TOKEN_MIN_LENGTH = 16;
export const TOKEN_MAX_LENGTH = 512;

const ASCII_ONLY = /^[\x00-\x7F]*$/;
/** One plain address: no whitespace, exactly one "@", something on both sides and a dot-separated domain. */
const PLAIN_ADDRESS = /^[^\s@]+@[^\s@.]+(\.[^\s@.]+)+$/;

/** A string field with ordered rules; only the first rule that fails is reported. */
function field(rules: readonly [fails: (value: string) => boolean, message: string][]) {
  return z.string().superRefine((value, context) => {
    const failed = rules.find(([fails]) => fails(value));
    if (failed) context.addIssue({ code: "custom", message: failed[1] });
  });
}

const email = z
  .string()
  .trim()
  .pipe(
    field([
      [(value) => value.length === 0, "emailRequired"],
      [(value) => value.length > EMAIL_MAX_LENGTH, "emailTooLong"],
      [(value) => !ASCII_ONLY.test(value), "emailNonAscii"],
      [(value) => !PLAIN_ADDRESS.test(value), "emailInvalid"],
    ]),
  );

export const registrationSchema = z.object({ email });
export type RegistrationValues = z.infer<typeof registrationSchema>;

/**
 * Account completion. The terms checkbox must be ticked; marketing consent is optional and independent.
 * The password is never trimmed.
 */
export const completionSchema = z.object({
  displayName: z
    .string()
    .trim()
    .pipe(
      field([
        [(value) => value.length === 0, "displayNameRequired"],
        [(value) => value.length > DISPLAY_NAME_MAX_LENGTH, "displayNameTooLong"],
      ]),
    ),
  password: field([
    [(value) => value.length === 0, "passwordRequired"],
    [(value) => value.length < PASSWORD_MIN_LENGTH, "passwordTooShort"],
    [(value) => value.length > PASSWORD_MAX_LENGTH, "passwordTooLong"],
  ]),
  acceptTerms: z.boolean().refine((accepted) => accepted, "termsRequired"),
  marketingConsent: z.boolean(),
});
export type CompletionValues = z.infer<typeof completionSchema>;

/**
 * Sign-in (AUTH-01): the address must be well formed; the password is only required and bounded. The password
 * policy is never applied here, so the form says nothing about an existing password beyond "incorrect".
 */
export const signInSchema = z.object({
  email,
  password: field([
    [(value) => value.length === 0, "passwordRequired"],
    [(value) => value.length > PASSWORD_MAX_LENGTH, "passwordTooLong"],
  ]),
  rememberMe: z.boolean(),
});
export type SignInValues = z.infer<typeof signInSchema>;
