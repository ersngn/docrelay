// I04-T02: the account-security client (CSRF per session, failure mapping, nothing in URLs), the second-factor shapes,
// the setup key and the QR matrix. Synthetic values only; nothing is printed.
import assert from "node:assert/strict";
import { test } from "node:test";

import { failureText } from "../lib/auth/failureText.ts";
import { createAccountApi } from "../lib/account/accountApi.ts";
import { isSecondFactor, normalizeCode, RECOVERY_CODE, TOTP_CODE } from "../lib/auth/secondFactor.ts";
import { auth } from "../lib/i18n/messages/auth.ts";

const json = (status: number, body: unknown) => new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });
const SETUP = "0f8fad5b-d9cb-469f-a165-70867728950e";

type Call = { method: string; path: string; body: string | null; token: string | null };

function recording(answer: (path: string, method: string) => Response) {
  const calls: Call[] = [];
  let tokens = 0;
  const send = (async (input: RequestInfo | URL) => {
    const request = input as Request;
    const url = new URL(request.url);
    calls.push({ method: request.method, path: url.pathname + url.search, body: request.body ? await request.text() : null, token: request.headers.get("x-csrf-token") });
    if (url.pathname.endsWith("/auth/csrf")) return json(200, { token: `token-${++tokens}` });
    return answer(url.pathname, request.method);
  }) as typeof fetch;
  return { calls, api: createAccountApi(send, "https://portal.test") };
}

test("step-up, setup and confirm: one CSRF token until the session rotates; nothing secret in a URL", async () => {
  const { calls, api } = recording((path) => {
    if (path.endsWith("/me/step-up")) return json(200, { action: "mfa.setup", expiresAt: "2026-12-21T10:05:00Z" });
    if (path.endsWith("/me/mfa/setup")) return json(200, { setupId: SETUP, otpAuthUri: "otpauth://totp/DocRelay:x?secret=JBSWY3DPEHPK3PXP&issuer=DocRelay", expiresAt: "2026-12-21T10:10:00Z" });
    if (path.endsWith("/me/mfa/confirm")) return json(200, { codes: ["AbCdEfGh_-12", "ZyXwVuTs-_98"] });
    return json(204, {});
  });

  assert.deepEqual(await api.stepUp("mfa.setup", "synthetic passphrase", null, "en"), { ok: true, value: null });
  const setup = await api.beginSetup("en");
  assert.ok(setup.ok && setup.value.setupId === SETUP);
  assert.deepEqual(await api.confirm(SETUP, "123456", "en"), { ok: true, value: { codes: ["AbCdEfGh_-12", "ZyXwVuTs-_98"] } });
  assert.deepEqual(await api.stepUp("mfa.disable", "synthetic passphrase", null, "en"), { ok: true, value: null });

  assert.deepEqual(calls.map(({ method, path, token }) => `${method} ${path} ${token}`), [
    "GET /api/v1/auth/csrf null",
    "POST /api/v1/me/step-up token-1",
    "POST /api/v1/me/mfa/setup token-1",
    "POST /api/v1/me/mfa/confirm token-1",
    "GET /api/v1/auth/csrf null", // the confirmed enrolment replaced the session: a fresh token (CS-1)
    "POST /api/v1/me/step-up token-2",
  ]);
  assert.deepEqual(JSON.parse(calls[1]!.body!), { action: "mfa.setup", password: "synthetic passphrase" });
  assert.equal(calls[2]!.body, null, "setup sends no body");
  assert.deepEqual(JSON.parse(calls[3]!.body!), { setupId: SETUP, code: "123456" });
  assert.ok(calls.every(({ path }) => !/passphrase|123456|secret|AbCd/.test(path)));
});

test("disable and revoking a session rotate the CSRF token; a rejected token or a 401 drops it too", async () => {
  let answerCode = 204;
  const { calls, api } = recording(() => (answerCode === 204 ? new Response(null, { status: 204 }) : json(answerCode, { code: answerCode === 403 ? "CSRF_INVALID" : "AUTH_REQUIRED" })));
  assert.deepEqual(await api.disable("123456", "en"), { ok: true, value: null });
  assert.deepEqual(await api.revokeSession(SETUP, "en"), { ok: true, value: null });
  answerCode = 403;
  assert.deepEqual(await api.disable("123456", "en"), { ok: false, failure: { kind: "sessionExpired" } });
  answerCode = 401;
  assert.deepEqual(await api.stepUp("mfa.disable", "synthetic passphrase", null, "en"), { ok: false, failure: { kind: "unauthenticated" } });
  answerCode = 204;
  await api.revokeSession(SETUP, "en");
  assert.equal(calls.filter(({ path }) => path.endsWith("/auth/csrf")).length, 5);
  assert.ok(calls.some(({ method, path }) => method === "DELETE" && path === `/api/v1/me/sessions/${SETUP}`));
});

test("account failures map by status and code; nothing is retried", async () => {
  for (const [answer, kind] of [
    [json(403, { code: "FORBIDDEN" }), "forbidden"],
    [json(404, { code: "NOT_FOUND" }), "notFound"],
    [json(409, { code: "STATE_CONFLICT" }), "conflict"],
    [json(422, { code: "INVALID_CREDENTIALS" }), "wrongFactor"],
    [new Response(JSON.stringify({ code: "RATE_LIMITED" }), { status: 429, headers: { "retry-after": "14400" } }), "rateLimited"],
    [json(503, { code: "SERVICE_UNAVAILABLE" }), "unavailable"],
    [json(500, { code: "INTERNAL" }), "unexpected"],
  ] as const) {
    let posts = 0;
    const { api } = recording(() => {
      posts += 1;
      return answer.clone();
    });
    const result = await api.disable("123456", "en");
    assert.equal(!result.ok && result.failure.kind, kind);
    assert.equal(posts, 1);
  }
});

test("reads: status and the session list with its cursor; a 401 is unauthenticated", async () => {
  const { calls, api } = recording((path) =>
    path.endsWith("/me/mfa")
      ? json(200, { enabled: true })
      : json(200, { items: [{ id: SETUP, createdAt: "2026-12-21T09:00:00Z", expiresAt: "2026-12-21T17:00:00Z", current: true }], nextCursor: "next_-1" }),
  );
  assert.deepEqual(await api.mfaStatus("tr"), { ok: true, value: { enabled: true } });
  const page = await api.sessions("tr", "abc_-1");
  assert.ok(page.ok && page.value.items.length === 1 && page.value.nextCursor === "next_-1");
  assert.deepEqual(calls.map(({ method, path }) => `${method} ${path}`), ["GET /api/v1/me/mfa", "GET /api/v1/me/sessions?cursor=abc_-1"]);
  const { api: ended } = recording(() => json(401, { code: "AUTH_REQUIRED" }));
  assert.deepEqual(await ended.mfaStatus("en"), { ok: false, failure: { kind: "unauthenticated" } });
});

test("second-factor shapes: whitespace removed, case kept; TOTP 6 digits; recovery 12 Base64URL characters", () => {
  assert.equal(normalizeCode(" 123 456\n"), "123456");
  assert.equal(normalizeCode("AbCd EfGh_-12"), "AbCdEfGh_-12");
  assert.ok(TOTP_CODE.test("123456") && !TOTP_CODE.test("12345") && !TOTP_CODE.test("1234567") && !TOTP_CODE.test("12345a"));
  assert.ok(RECOVERY_CODE.test("AbCdEfGh_-12") && !RECOVERY_CODE.test("AbCdEfGh_-1") && !RECOVERY_CODE.test("AbCdEfGh+/12"));
  assert.ok(isSecondFactor("123456") && isSecondFactor("AbCdEfGh_-12") && !isSecondFactor("12345678"));
});

test("long waits are given in hours (I04 cooldowns), shorter ones in minutes or seconds", () => {
  const copy = auth.en.formError;
  assert.equal(failureText({ kind: "rateLimited", retryAfterSeconds: 14_400 }, copy), "Too many attempts. Try again in about 4 hours.");
  assert.equal(failureText({ kind: "rateLimited", retryAfterSeconds: 900 }, copy), "Too many attempts. Try again in about 15 minutes.");
  assert.equal(failureText({ kind: "rateLimited", retryAfterSeconds: 30 }, copy), "Too many attempts. Try again in 30 seconds.");
});
