// I02: return-path validation (open redirects), the server-side session check and the sign-in/sign-out client.
// Synthetic values only; the API is a stand-in fetch.
import assert from "node:assert/strict";
import { test } from "node:test";

import { BUSINESS_COOKIE } from "../lib/api/identityGateway.ts";
import { createIdentityApi } from "../lib/auth/identityApi.ts";
import { safeReturnPath, signInDestination, signInUrl } from "../lib/auth/returnTo.ts";
import { readBusinessSession } from "../lib/auth/sessionCheck.ts";

const API = "http://api.internal.test:5080";
const ID = "0f8fad5b-d9cb-469f-a165-70867728950e";
const USER = "01937a4f-0c3e-7d55-8a9a-2f1d6c0b9e11";

test("only the locale root, workspace selection, onboarding, account security and workspace routes are accepted as a return path", () => {
  assert.equal(safeReturnPath("/tr"), "/tr");
  assert.equal(safeReturnPath("/tr/workspaces"), "/tr/workspaces");
  assert.equal(safeReturnPath("/en/onboarding/"), "/en/onboarding");
  assert.equal(safeReturnPath("/en/account"), "/en/account"); // I04 account security
  assert.equal(safeReturnPath("/en/"), "/en");
  assert.equal(safeReturnPath(`/en/w/${ID}`), `/en/w/${ID}`);
  assert.equal(safeReturnPath(`/tr/w/${ID.toUpperCase()}/collections`), `/tr/w/${ID}/collections`);
  for (const unsafe of [
    undefined, null, 42, ["/tr"], "", "tr", "https://evil.test/tr", "//evil.test", "///evil.test", "/\\evil.test", "\\\\evil.test",
    "/%2F%2Fevil.test", "/tr/%2e%2e", "/tr/w/../../x", `/tr/w/${ID}/..`, `/tr/w/${ID}/.`, "/de", "/tr/login", "/tr/signup",
    "/tr/r/request", "/tr/ops", "/tr/w", "/tr/w/not-a-uuid", "/tr/workspaces/x", `/tr/onboarding/${ID}`, "/tr/account/x", "/tr/workspaces?x=1", `/tr/w/${ID}?x=1`, `/tr/w/${ID}#x`, `/tr/w/${ID}/a b`,
    `/tr/w/${ID}/\u0000`, `/tr/w/${ID}/\n`, "/javascript:alert(1)", `/tr/w/${ID}/${"a".repeat(600)}`, `/tr/w/${ID}//x`,
  ]) {
    assert.equal(safeReturnPath(unsafe), null, String(unsafe));
  }
  // W01 D-12: without a valid returnTo, sign-in continues to the workspace list.
  assert.equal(signInDestination("https://evil.test", "en"), "/en/workspaces");
  assert.equal(signInDestination(`/tr/w/${ID}`, "en"), `/tr/w/${ID}`);
});

test("the sign-in URL carries only a safe return path and a known reason", () => {
  assert.equal(signInUrl("tr"), "/tr/login");
  assert.equal(signInUrl("tr", "/tr"), "/tr/login?returnTo=%2Ftr");
  assert.equal(signInUrl("tr", "/tr/workspaces"), "/tr/login");
  assert.equal(signInUrl("en", `/en/w/${ID}`, "expired"), `/en/login?returnTo=%2Fen%2Fw%2F${ID}&reason=expired`);
  assert.equal(signInUrl("en", "//evil.test", "expired"), "/en/login?reason=expired");
});

function api(answer: () => Response | Promise<Response>) {
  const sent: { url: string; init: RequestInit }[] = [];
  const send = (async (input: RequestInfo | URL, init?: RequestInit) => {
    sent.push({ url: String(input), init: init ?? {} });
    return answer();
  }) as typeof fetch;
  return { send, sent };
}
const json = (status: number, body: unknown) => new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });

test("no cookie or a malformed one is signed out without calling the API", async () => {
  const { send, sent } = api(() => json(200, { userId: USER, expiresAt: "2026-12-08T20:00:00Z" }));
  assert.deepEqual(await readBusinessSession(undefined, new Headers(), API, send), { status: "signedOut", cookiePresented: false });
  assert.deepEqual(await readBusinessSession("", new Headers(), API, send), { status: "signedOut", cookiePresented: false });
  assert.deepEqual(await readBusinessSession("a b;c", new Headers(), API, send), { status: "signedOut", cookiePresented: true });
  assert.equal(sent.length, 0);
});

test("the session check forwards only the session cookie and the edge's client headers, and trusts only a well-formed 200", async () => {
  const incoming = new Headers({ "x-forwarded-for": "203.0.113.9", "x-forwarded-proto": "https", cookie: "other=1", authorization: "Bearer no", "accept-language": "tr" });
  const ok = api(() => json(200, { userId: USER, expiresAt: "2026-12-08T20:00:00Z" }));
  assert.deepEqual(await readBusinessSession("CfDJ8_session", incoming, API, ok.send), { status: "signedIn", userId: USER, expiresAt: "2026-12-08T20:00:00Z" });
  assert.equal(ok.sent[0]!.url, `${API}/api/v1/auth/session`);
  const headers = new Headers(ok.sent[0]!.init.headers);
  assert.deepEqual([...headers.keys()].sort(), ["accept", "accept-language", "cookie", "x-forwarded-for", "x-forwarded-proto"]);
  assert.equal(headers.get("cookie"), `${BUSINESS_COOKIE}=CfDJ8_session`);
  assert.equal(ok.sent[0]!.init.redirect, "manual");

  const cases: [() => Response | Promise<Response>, string][] = [
    [() => json(401, { code: "AUTH_REQUIRED" }), "signedOut"],
    [() => json(403, { code: "FORBIDDEN" }), "unavailable"],
    [() => json(503, {}), "unavailable"],
    [() => new Response(null, { status: 302, headers: { location: "/x" } }), "unavailable"],
    [() => json(200, { userId: "not-a-uuid", expiresAt: "x" }), "unavailable"],
    [() => json(200, { expiresAt: "x" }), "unavailable"],
    [() => new Response("not json", { status: 200 }), "unavailable"],
    [() => Promise.reject(new TypeError("network")), "unavailable"],
  ];
  for (const [answer, expected] of cases) {
    assert.equal((await readBusinessSession("CfDJ8_session", new Headers(), API, api(answer).send)).status, expected);
  }
  assert.equal((await readBusinessSession("CfDJ8_session", new Headers(), undefined, ok.send)).status, "unavailable");
});

test("sign-in sends the credentials once in the body, and the CSRF token is fetched again afterwards", async () => {
  const calls: { method: string; path: string; body: string | null; token: string | null }[] = [];
  let tokens = 0;
  const send = (async (input: RequestInfo | URL) => {
    const request = input as Request;
    calls.push({ method: request.method, path: new URL(request.url).pathname, body: request.body ? await request.text() : null, token: request.headers.get("x-csrf-token") });
    if (request.url.endsWith("/auth/csrf")) return json(200, { token: `token-${++tokens}` });
    if (request.method === "POST") return json(200, { state: "authenticated" });
    return new Response(null, { status: 204 });
  }) as typeof fetch;
  const client = createIdentityApi(send, "https://portal.test");

  assert.deepEqual(await client.signIn("owner@example.test", "synthetic passphrase", true, "en"), { ok: true, next: "session" });
  assert.deepEqual(await client.signOut("en"), { ok: true });

  assert.deepEqual(calls.map(({ method, path, token }) => `${method} ${path} ${token}`), [
    "GET /api/v1/auth/csrf null",
    "POST /api/v1/auth/session token-1",
    "GET /api/v1/auth/csrf null",
    "DELETE /api/v1/auth/session token-2",
  ]);
  assert.deepEqual(JSON.parse(calls[1]!.body!), { email: "owner@example.test", password: "synthetic passphrase", rememberMe: true });
  assert.ok(calls.every(({ path }) => !path.includes("owner") && !path.includes("passphrase")));
});

test("sign-in refusals map by status and code: invalid credentials, rate limit, unavailable, session expired; never retried", async () => {
  const answers: [Response, string][] = [
    [json(401, { code: "INVALID_CREDENTIALS" }), "invalidCredentials"],
    [new Response(JSON.stringify({ code: "RATE_LIMITED" }), { status: 429, headers: { "retry-after": "60" } }), "rateLimited"],
    [json(503, { code: "SERVICE_UNAVAILABLE" }), "unavailable"],
    [json(403, { code: "CSRF_INVALID" }), "sessionExpired"],
    [json(401, { code: "AUTH_REQUIRED" }), "unauthenticated"],
  ];
  for (const [answer, kind] of answers) {
    let posts = 0;
    const send = (async (input: RequestInfo | URL) => {
      const request = input as Request;
      if (request.url.endsWith("/auth/csrf")) return json(200, { token: "t" });
      posts += 1;
      return answer.clone();
    }) as typeof fetch;
    const result = await createIdentityApi(send, "https://portal.test").signIn("owner@example.test", "synthetic passphrase", false, "tr");
    assert.equal(result.ok, false);
    assert.equal(!result.ok && result.failure.kind, kind);
    assert.equal(posts, 1);
  }
});

// ---------- I04-T02: the second sign-in step ----------

test("an MFA sign-in opens a challenge: no session, the CSRF token is kept for the second step and dropped after it", async () => {
  const calls: { method: string; path: string; body: string | null; token: string | null }[] = [];
  let tokens = 0;
  const send = (async (input: RequestInfo | URL) => {
    const request = input as Request;
    const path = new URL(request.url).pathname;
    calls.push({ method: request.method, path, body: request.body ? await request.text() : null, token: request.headers.get("x-csrf-token") });
    if (path.endsWith("/auth/csrf")) return json(200, { token: `token-${++tokens}` });
    if (path.endsWith("/auth/session")) return json(200, { state: "mfa_required", challengeId: "0f8fad5b-d9cb-469f-a165-70867728950e" });
    if (path.endsWith("/auth/mfa/verify")) return json(200, { state: "authenticated" });
    return new Response(null, { status: 204 });
  }) as typeof fetch;
  const client = createIdentityApi(send, "https://portal.test");

  assert.deepEqual(await client.signIn("owner@example.test", "synthetic passphrase", false, "en"), {
    ok: true,
    next: "secondFactor",
    challengeId: "0f8fad5b-d9cb-469f-a165-70867728950e",
  });
  assert.deepEqual(await client.verifySecondFactor("0f8fad5b-d9cb-469f-a165-70867728950e", "123456", "en"), { ok: true });
  assert.deepEqual(await client.signOut("en"), { ok: true });

  assert.deepEqual(calls.map(({ method, path, token }) => `${method} ${path} ${token}`), [
    "GET /api/v1/auth/csrf null",
    "POST /api/v1/auth/session token-1",
    "POST /api/v1/auth/mfa/verify token-1",
    "GET /api/v1/auth/csrf null",
    "DELETE /api/v1/auth/session token-2",
  ]);
  assert.deepEqual(JSON.parse(calls[2]!.body!), { challengeId: "0f8fad5b-d9cb-469f-a165-70867728950e", code: "123456" });
  assert.ok(calls.every(({ path }) => !path.includes("123456")));
});

test("a malformed sign-in answer is unexpected; second-step refusals map by status and are never retried", async () => {
  for (const body of [{ state: "mfa_required" }, { state: "mfa_required", challengeId: "x" }, { state: "verification_required" }]) {
    const send = (async (input: RequestInfo | URL) =>
      (input as Request).url.endsWith("/auth/csrf") ? json(200, { token: "t" }) : json(200, body)) as typeof fetch;
    const result = await createIdentityApi(send, "https://portal.test").signIn("owner@example.test", "synthetic passphrase", false, "en");
    assert.deepEqual(result, { ok: false, failure: { kind: "unexpected" }, requestSent: true }, JSON.stringify(body));
  }
  for (const [answer, kind] of [
    [json(401, { code: "INVALID_CREDENTIALS" }), "invalidCredentials"],
    [new Response(JSON.stringify({ code: "RATE_LIMITED" }), { status: 429, headers: { "retry-after": "7200" } }), "rateLimited"],
    [json(403, { code: "CSRF_INVALID" }), "sessionExpired"],
  ] as const) {
    let posts = 0;
    const send = (async (input: RequestInfo | URL) => {
      if ((input as Request).url.endsWith("/auth/csrf")) return json(200, { token: "t" });
      posts += 1;
      return answer.clone();
    }) as typeof fetch;
    const result = await createIdentityApi(send, "https://portal.test").verifySecondFactor("0f8fad5b-d9cb-469f-a165-70867728950e", "AbCdEfGh_-12", "tr");
    assert.equal(!result.ok && result.failure.kind, kind);
    assert.equal(posts, 1);
  }
});
