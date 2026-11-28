import assert from "node:assert/strict";
import { afterEach, beforeEach, test } from "node:test";

import { LIMITS, submitPreview, validateEarlyAccess, type EarlyAccessInput } from "../../lib/early-access.ts";

const valid: EarlyAccessInput = {
  email: "person@example.com",
  organization: "",
  country: "",
  role: "",
  useCase: "",
  marketingConsent: false,
  website: "",
};

test("accepts a valid email with every optional field empty", () => {
  assert.deepEqual(validateEarlyAccess(valid), { ok: true, errors: {} });
});

test("requires an email", () => {
  const result = validateEarlyAccess({ ...valid, email: "   " });
  assert.equal(result.ok, false);
  assert.equal(result.errors.email, "required");
});

test("rejects malformed email addresses", () => {
  for (const email of ["person", "person@", "@example.com", "a b@example.com", "person@example", "x@y..com"]) {
    assert.equal(validateEarlyAccess({ ...valid, email }).errors.email, "invalidEmail", email);
  }
});

test("accepts internationalised but well-formed addresses", () => {
  for (const email of ["first.last+tag@sub.example.co.uk", "  trimmed@example.com  ", "ayşe@örnek.com.tr"]) {
    assert.equal(validateEarlyAccess({ ...valid, email }).ok, true, email);
  }
});

test("enforces length limits on every free-text field", () => {
  const long = (n: number) => "a".repeat(n + 1);
  const result = validateEarlyAccess({
    ...valid,
    email: `${long(LIMITS.email)}@example.com`,
    organization: long(LIMITS.organization),
    country: long(LIMITS.country),
    role: long(LIMITS.role),
    useCase: long(LIMITS.useCase),
  });
  assert.equal(result.ok, false);
  assert.equal(result.errors.email, "tooLong");
  assert.equal(result.errors.organization, "tooLong");
  assert.equal(result.errors.country, "tooLong");
  assert.equal(result.errors.role, "tooLong");
  assert.equal(result.errors.useCase, "tooLong");
});

test("marketing consent is optional and never required for validity", () => {
  assert.equal(validateEarlyAccess({ ...valid, marketingConsent: false }).ok, true);
  assert.equal(validateEarlyAccess({ ...valid, marketingConsent: true }).ok, true);
});

test("a filled honeypot field is rejected", () => {
  const result = validateEarlyAccess({ ...valid, website: "https://spam.example" });
  assert.equal(result.ok, false);
  assert.equal(result.errors.form, "rejected");
});

let originalFetch: typeof globalThis.fetch;
beforeEach(() => {
  originalFetch = globalThis.fetch;
  globalThis.fetch = (() => {
    throw new Error("preview submission must never use the network");
  }) as typeof fetch;
});
afterEach(() => {
  globalThis.fetch = originalFetch;
});

test("preview submission never sends or stores data and says so", async () => {
  const outcome = await submitPreview(valid);
  assert.deepEqual(outcome, { kind: "preview", sent: false, stored: false });
});

test("preview submission refuses invalid input", async () => {
  await assert.rejects(() => submitPreview({ ...valid, email: "" }), /invalid/);
});
