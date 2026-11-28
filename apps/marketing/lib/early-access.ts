// Early-access interest form: validation and a MOCK-ONLY submission handler.
//
// Real lead collection is blocked until the `check-leads` gates pass (privacy notice, processor,
// retention, consent storage, security review). Until then nothing typed into the form may leave the
// browser: submitPreview() never calls the network, never persists and reports that explicitly.
// Replacing it needs MKT-04/MKT-05 and owner approval; do not wire a provider here.

export type EarlyAccessInput = {
  email: string;
  organization: string;
  country: string;
  role: string;
  useCase: string;
  /** Separate, optional opt-in for product update emails. Never pre-ticked, never required. */
  marketingConsent: boolean;
  /** Honeypot. Hidden from people and assistive technology; bots tend to fill it. */
  website: string;
};

export type FieldName = "email" | "organization" | "country" | "role" | "useCase";
export type FieldError = "required" | "invalidEmail" | "tooLong";
export type ValidationResult = {
  ok: boolean;
  errors: Partial<Record<FieldName, FieldError>> & { form?: "rejected" };
};

export const LIMITS = {
  email: 254,
  organization: 120,
  country: 80,
  role: 80,
  useCase: 500,
} as const satisfies Record<FieldName, number>;

// Pragmatic check, not RFC 5322: one "@", no whitespace, a dotted domain without empty labels.
// Unicode letters are allowed (e.g. "ayşe@örnek.com.tr").
const EMAIL = /^[^\s@]+@(?:[^\s@.]+\.)+[^\s@.]{2,}$/u;

export function validateEarlyAccess(input: EarlyAccessInput): ValidationResult {
  const errors: ValidationResult["errors"] = {};

  const email = input.email.trim();
  if (!email) errors.email = "required";
  else if (email.length > LIMITS.email) errors.email = "tooLong";
  else if (!EMAIL.test(email)) errors.email = "invalidEmail";

  for (const field of ["organization", "country", "role", "useCase"] as const) {
    if (input[field].trim().length > LIMITS[field]) errors[field] = "tooLong";
  }

  if (input.website.trim()) errors.form = "rejected";

  return { ok: Object.keys(errors).length === 0, errors };
}

export type PreviewOutcome = { kind: "preview"; sent: false; stored: false };

/**
 * Mock handler. Resolves after validating locally; the input is discarded. It deliberately has no
 * provider, storage, logging or analytics, and must not gain any until lead gates are approved.
 */
export async function submitPreview(input: EarlyAccessInput): Promise<PreviewOutcome> {
  if (!validateEarlyAccess(input).ok) throw new Error("invalid early-access input");
  await new Promise((resolve) => setTimeout(resolve, 350));
  return { kind: "preview", sent: false, stored: false };
}
