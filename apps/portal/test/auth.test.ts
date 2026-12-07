// I01-T02: registration and account-completion logic of the portal (request rules, link token, registration
// configuration, API client). Synthetic values only; the API is a stand-in fetch.
import assert from "node:assert/strict";
import { test } from "node:test";

import { createIdentityApi, failureOf, retryAfterSeconds } from "../lib/auth/identityApi.ts";
import { readRegistrationConfig } from "../lib/auth/registrationConfig.ts";
import { completionSchema, registrationSchema } from "../lib/auth/rules.ts";
import { linkFragment, readLinkToken } from "../lib/auth/verificationLink.ts";
import { auth } from "../lib/i18n/messages/auth.ts";

const issues = (result: { success: boolean; error?: { issues: { message: string }[] } }) => (result.success ? [] : result.error!.issues.map((i) => i.message));

// ---------------------------------------------------------------- request rules

test("an email is one plain ASCII address of at most 254 characters (the API's rule)", () => {
  const check = (email: string) => issues(registrationSchema.safeParse({ email }));
  assert.deepEqual(check("owner@example.test"), []);
  assert.deepEqual(check("  owner@example.test  "), [], "surrounding whitespace is trimmed, as the API does");
  assert.deepEqual(check(""), ["emailRequired"]);
  assert.deepEqual(check("   "), ["emailRequired"]);
  for (const invalid of ["owner", "owner@", "@example.test", "owner@example", "ow ner@example.test", "a@b@example.test", "Owner <owner@example.test>"]) {
    assert.ok(check(invalid).includes("emailInvalid"), invalid);
  }
  assert.ok(check("ömer@şirket.com.tr").includes("emailNonAscii"));
  assert.deepEqual(check(`${"a".repeat(254 - "@b.example".length)}@b.example`), []);
  assert.ok(check(`${"a".repeat(255 - "@b.example".length)}@b.example`).includes("emailTooLong"));
});

test("registration takes the email only: no name, password or locale field exists in its rules", () => {
  assert.deepEqual(Object.keys(registrationSchema.shape), ["email"]);
});

test("account completion: name 1 to 120, password 12 to 128 untrimmed, terms required, marketing optional", () => {
  const valid = { displayName: "Synthetic Owner", password: "a long passphrase", acceptTerms: true, marketingConsent: false };
  const check = (change: object) => issues(completionSchema.safeParse({ ...valid, ...change }));
  assert.deepEqual(check({}), []);
  assert.deepEqual(check({ marketingConsent: true }), []);
  assert.deepEqual(check({ displayName: "   " }), ["displayNameRequired"]);
  assert.deepEqual(check({ displayName: "n".repeat(121) }), ["displayNameTooLong"]);
  assert.deepEqual(check({ password: "" }), ["passwordRequired"]);
  assert.deepEqual(check({ password: "x".repeat(11) }), ["passwordTooShort"]);
  assert.deepEqual(check({ password: " ".repeat(12) }), [], "a password is never trimmed (the API has no composition rule)");
  assert.deepEqual(check({ password: "x".repeat(129) }), ["passwordTooLong"]);
  assert.deepEqual(check({ acceptTerms: false }), ["termsRequired"]);
});

test("every rule message is a key of the localized field errors", () => {
  const keys = new Set(Object.keys(auth.en.fieldError));
  const all = [
    ...issues(registrationSchema.safeParse({ email: "" })),
    ...issues(registrationSchema.safeParse({ email: "ö".repeat(300) })),
    ...issues(completionSchema.safeParse({ displayName: "", password: "", acceptTerms: false, marketingConsent: false })),
    ...issues(completionSchema.safeParse({ displayName: "n".repeat(121), password: "x".repeat(129), acceptTerms: true, marketingConsent: true })),
  ];
  assert.ok(all.length >= 6);
  for (const key of all) assert.ok(keys.has(key), key);
});

// ---------------------------------------------------------------- verification link

test("the link token is read from the fragment only when it can be a token", () => {
  const token = "kX9-synthetic.opaque_token~7Qm2";
  assert.equal(readLinkToken(`#token=${token}`), token);
  assert.equal(readLinkToken(`token=${token}`), token);
  assert.equal(readLinkToken(`#${linkFragment(token)}`), token);
  for (const bad of ["", "#", "#token=", "#token=short", `#other=${token}`, `#token=${"a".repeat(513)}`, "#token=has%20space-has%20space", "#token=<script>alert(1)</script>"]) {
    assert.equal(readLinkToken(bad), null, bad);
  }
});

// ---------------------------------------------------------------- registration configuration

const documents = {
  DOCRELAY_TERMS_VERSION: "synthetic-terms-1",
  DOCRELAY_TERMS_URL: "https://docs.example.test/terms/{version}/{locale}",
  DOCRELAY_PRIVACY_NOTICE_URL: "/{locale}/legal/privacy",
};

test("registration is closed unless the terms version and both document addresses are configured", () => {
  assert.deepEqual(readRegistrationConfig("en", {}), { open: false });
  for (const missing of Object.keys(documents)) {
    assert.deepEqual(readRegistrationConfig("en", { ...documents, [missing]: undefined }), { open: false }, missing);
  }
  for (const [name, value] of [
    ["DOCRELAY_TERMS_VERSION", "not a version"],
    ["DOCRELAY_TERMS_URL", "javascript:alert(1)"],
    ["DOCRELAY_TERMS_URL", "http://docs.example.test/terms"],
    ["DOCRELAY_PRIVACY_NOTICE_URL", "//evil.example/privacy"],
    ["DOCRELAY_PRIVACY_NOTICE_URL", "/\\evil.example/privacy"],
    ["DOCRELAY_PRIVACY_NOTICE_URL", "/\t/evil.example/privacy"],
    ["DOCRELAY_PRIVACY_NOTICE_URL", "https://docs.example.test/{unknown}"],
  ] as const) {
    assert.deepEqual(readRegistrationConfig("en", { ...documents, [name]: value }), { open: false }, `${name}=${value}`);
  }
});

test("an open configuration gives the documents of the page's language; marketing needs its own version", () => {
  assert.deepEqual(readRegistrationConfig("tr", documents), {
    open: true,
    termsVersion: "synthetic-terms-1",
    termsUrl: "https://docs.example.test/terms/synthetic-terms-1/tr",
    privacyNoticeUrl: "/tr/legal/privacy",
    marketingConsentVersion: null,
  });
  const withMarketing = readRegistrationConfig("en", { ...documents, DOCRELAY_MARKETING_CONSENT_VERSION: "synthetic-marketing-1" });
  assert.equal(withMarketing.open && withMarketing.marketingConsentVersion, "synthetic-marketing-1");
  const malformed = readRegistrationConfig("en", { ...documents, DOCRELAY_MARKETING_CONSENT_VERSION: "not a version" });
  assert.equal(malformed.open && malformed.marketingConsentVersion, null);
});

// ---------------------------------------------------------------- API client

type Call = { method: string; path: string; headers: Headers; body: unknown };

function apiStub(answers: Record<string, () => Response>) {
  const calls: Call[] = [];
  const send = (async (input: RequestInfo | URL, init?: RequestInit) => {
    const request = input instanceof Request ? input : new Request(new URL(String(input), "https://portal.test"), init);
    const path = new URL(request.url).pathname;
    const text = await request.text();
    calls.push({ method: request.method, path, headers: request.headers, body: text ? JSON.parse(text) : undefined });
    const answer = answers[`${request.method} ${path}`];
    if (!answer) throw new TypeError("fetch failed");
    return answer();
  }) as typeof fetch;
  return { send, calls };
}

const json = (status: number, body: unknown, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify(body), { status, headers: { "content-type": status >= 400 ? "application/problem+json" : "application/json", ...headers } });
const csrf = () => json(200, { token: "synthetic-csrf-token" });
const problem = (status: number, code: string, extra: object = {}) => json(status, { type: `urn:docrelay:problem:${code}`, title: code, status, code, traceId: "t", ...extra });

test("register bootstraps the CSRF token once, then posts the email and the route locale with it", async () => {
  const { send, calls } = apiStub({ "GET /api/v1/auth/csrf": csrf, "POST /api/v1/auth/register": () => json(200, { message: "ok" }) });
  const api = createIdentityApi(send, "https://portal.test");
  assert.deepEqual(await api.register("owner@example.test", "tr"), { ok: true });
  assert.deepEqual(await api.register("other@example.test", "tr"), { ok: true });
  assert.deepEqual(calls.map((c) => `${c.method} ${c.path}`), ["GET /api/v1/auth/csrf", "POST /api/v1/auth/register", "POST /api/v1/auth/register"]);
  assert.deepEqual(calls[1]!.body, { email: "owner@example.test", locale: "tr" });
  assert.equal(calls[1]!.headers.get("x-csrf-token"), "synthetic-csrf-token");
  assert.equal(calls[1]!.headers.get("accept-language"), "tr");
});

test("resend and account completion map to their operations; completion carries the consent fields and the locale", async () => {
  const { send, calls } = apiStub({
    "GET /api/v1/auth/csrf": csrf,
    "POST /api/v1/auth/email/resend": () => json(200, { message: "ok" }),
    "POST /api/v1/auth/email/verify": () => new Response(null, { status: 204 }),
  });
  const api = createIdentityApi(send, "https://portal.test");
  assert.deepEqual(await api.resendVerification("owner@example.test", "en"), { ok: true });
  const completion = { token: "kX9-synthetic-opaque-token-7Qm2", displayName: "Synthetic Owner", password: "a long passphrase", acceptTerms: true, termsVersion: "synthetic-terms-1" };
  assert.deepEqual(await api.completeAccount(completion, "en"), { ok: true });
  assert.deepEqual(calls[1]!.body, { email: "owner@example.test", locale: "en" });
  assert.deepEqual(calls[2]!.body, { ...completion, locale: "en" });
});

test("problem responses become failures by status and code, never by text", async () => {
  const cases: [() => Response, object][] = [
    [() => problem(400, "VALIDATION_FAILED", { errors: [{ field: "email", code: "INVALID_FORMAT", message: "x" }] }), { kind: "validation", fields: [{ field: "email", code: "INVALID_FORMAT" }] }],
    [() => problem(429, "RATE_LIMITED"), { kind: "rateLimited", retryAfterSeconds: null }],
    [() => json(429, { code: "RATE_LIMITED" }, { "retry-after": "120" }), { kind: "rateLimited", retryAfterSeconds: 120 }],
    [() => problem(503, "SERVICE_UNAVAILABLE"), { kind: "unavailable" }],
    [() => problem(500, "INTERNAL_ERROR"), { kind: "unexpected" }],
    [() => new Response("<html>bad gateway</html>", { status: 502, headers: { "content-type": "text/html" } }), { kind: "unexpected" }],
    [() => json(400, { unexpected: true }), { kind: "unexpected" }],
  ];
  for (const [answer, failure] of cases) {
    const { send } = apiStub({ "GET /api/v1/auth/csrf": csrf, "POST /api/v1/auth/register": answer });
    assert.deepEqual(await createIdentityApi(send, "https://portal.test").register("owner@example.test", "en"), { ok: false, failure, requestSent: true });
  }
});

test("a rejected CSRF token is dropped and reported; the mutation is not repeated automatically", async () => {
  let registers = 0;
  const { send, calls } = apiStub({
    "GET /api/v1/auth/csrf": csrf,
    "POST /api/v1/auth/register": () => (++registers === 1 ? problem(403, "CSRF_INVALID") : json(200, { message: "ok" })),
  });
  const api = createIdentityApi(send, "https://portal.test");
  assert.deepEqual(await api.register("owner@example.test", "en"), { ok: false, failure: { kind: "sessionExpired" }, requestSent: true });
  assert.equal(registers, 1, "no automatic second attempt");
  assert.deepEqual(await api.register("owner@example.test", "en"), { ok: true });
  assert.equal(calls.filter((c) => c.path.endsWith("/csrf")).length, 2, "a fresh token is fetched for the user's next attempt");
});

test("an unreachable API is a network failure, and a failing CSRF bootstrap never sends the mutation", async () => {
  assert.deepEqual(await createIdentityApi(apiStub({}).send, "https://portal.test").register("owner@example.test", "en"), {
    ok: false,
    failure: { kind: "network" },
    requestSent: false,
  });
  const limited = apiStub({ "GET /api/v1/auth/csrf": () => json(429, { code: "RATE_LIMITED" }, { "retry-after": "30" }) });
  assert.deepEqual(await createIdentityApi(limited.send, "https://portal.test").register("owner@example.test", "en"), {
    ok: false,
    failure: { kind: "rateLimited", retryAfterSeconds: 30 },
    requestSent: false,
  });
  const lost = apiStub({ "GET /api/v1/auth/csrf": csrf });
  assert.deepEqual(await createIdentityApi(lost.send, "https://portal.test").register("owner@example.test", "en"), {
    ok: false,
    failure: { kind: "network" },
    requestSent: true,
  });
  assert.deepEqual(limited.calls.map((c) => c.method), ["GET"]);
});

test("Retry-After is read as seconds or as a date; anything else is no guidance", () => {
  const now = Date.parse("2026-12-07T12:00:00Z");
  assert.equal(retryAfterSeconds("90", now), 90);
  assert.equal(retryAfterSeconds("Mon, 07 Dec 2026 12:02:00 GMT", now), 120);
  for (const none of [null, "", "0", "-5", "soon", "Mon, 07 Dec 2026 11:00:00 GMT"]) assert.equal(retryAfterSeconds(none, now), null, String(none));
  assert.deepEqual(failureOf(new Response(null, { status: 429, headers: { "retry-after": "5" } }), undefined), { kind: "rateLimited", retryAfterSeconds: 5 });
});
