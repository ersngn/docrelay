// I04-T02: the portal's same-origin gateway to the caller's own account operations (/api/v1/me). Exercises the real
// forwarding function with a stand-in for the API's fetch; synthetic values only.
import assert from "node:assert/strict";
import { test } from "node:test";

import { BUSINESS_COOKIE, CSRF_COOKIE } from "../lib/api/identityGateway.ts";
import { forwardMeRequest, meOperation } from "../lib/api/meGateway.ts";

const API = "http://api.internal.test:5080";
const SESSION = "0f8fad5b-d9cb-469f-a165-70867728950e";
const COOKIES = `${CSRF_COOKIE}=csrf-token-value; ${BUSINESS_COOKIE}=business-session-value; __Host-dr-mfa=CfDJ8Synthetic%2B; other=x`;
type Sent = { url: string; init: RequestInit };

function apiAnswering(response: () => Response, sent: Sent[] = []) {
  const send = (async (input: RequestInfo | URL, init?: RequestInit) => {
    sent.push({ url: String(input), init: init ?? {} });
    return response();
  }) as typeof fetch;
  return { send, sent };
}

function request(method: string, path: string, { body, headers = {} }: { body?: string; headers?: Record<string, string> } = {}) {
  return new Request(`https://portal.test/api/v1/me/${path}`, {
    method,
    headers: { cookie: COOKIES, "x-csrf-token": "t", ...(body === undefined ? {} : { "content-type": "application/json" }), ...headers },
    body,
  });
}

const segments = (path: string) => path.split("?")[0]!.split("/");

test("exactly the seven own-account operations are allow-listed, with their documented query", () => {
  const ok = (method: string, path: string) => meOperation(method, segments(path), new URL(`https://p.test/${path}`).searchParams)?.path ?? null;
  assert.equal(ok("GET", "mfa"), "/api/v1/me/mfa");
  assert.equal(ok("GET", "sessions"), "/api/v1/me/sessions");
  assert.equal(ok("GET", "sessions?limit=25&cursor=abc_-1"), "/api/v1/me/sessions?limit=25&cursor=abc_-1");
  assert.equal(ok("DELETE", `sessions/${SESSION.toUpperCase()}`), `/api/v1/me/sessions/${SESSION}`);
  assert.equal(ok("POST", "step-up"), "/api/v1/me/step-up");
  assert.equal(ok("POST", "mfa/setup"), "/api/v1/me/mfa/setup");
  assert.equal(ok("POST", "mfa/confirm"), "/api/v1/me/mfa/confirm");
  assert.equal(ok("POST", "mfa/disable"), "/api/v1/me/mfa/disable");
  for (const [method, path] of [
    ["GET", "sessions?limit=0"],
    ["GET", "sessions?limit=101"],
    ["GET", "sessions?limit=1&limit=2"],
    ["GET", "sessions?cursor=a%20b"],
    ["GET", "sessions?other=1"],
    ["GET", "mfa?x=1"],
    ["DELETE", "sessions/not-a-uuid"],
    ["DELETE", "sessions"],
    ["DELETE", `sessions/${SESSION}/x`],
    ["GET", `sessions/${SESSION}`],
    ["POST", "mfa"],
    ["POST", "mfa/enable"],
    ["GET", "mfa/setup"],
    ["PUT", "step-up"],
    ["POST", "step-up?x=1"],
    ["POST", "profile"],
    ["GET", "../auth/session"],
  ] as const) {
    assert.equal(ok(method, path), null, `${method} ${path}`);
  }
});

test("an operation outside the allow-list is a 404 and never reaches the API", async () => {
  const { send, sent } = apiAnswering(() => new Response(null, { status: 204 }));
  const res = await forwardMeRequest(request("POST", "profile", { body: "{}" }), ["profile"], { apiOrigin: API, fetch: send });
  assert.equal(res.status, 404);
  assert.equal(sent.length, 0);
  assert.equal((await forwardMeRequest(request("GET", "mfa"), ["mfa"], { apiOrigin: undefined, fetch: send })).status, 503);
});

test("only the CSRF and business cookies go upstream — never the sign-in challenge cookie", async () => {
  const { send, sent } = apiAnswering(() => Response.json({ enabled: false }));
  await forwardMeRequest(request("GET", "mfa"), ["mfa"], { apiOrigin: API, fetch: send });
  assert.equal(new Headers(sent[0]!.init.headers).get("cookie"), `${CSRF_COOKIE}=csrf-token-value; ${BUSINESS_COOKIE}=business-session-value`);
  assert.equal(sent[0]!.url, `${API}/api/v1/me/mfa`);
});

test("Set-Cookie comes back only for the business session and only from confirm, disable and revoke", async () => {
  const answer = () => {
    const headers = new Headers({ "content-type": "application/json" });
    headers.append("set-cookie", `${BUSINESS_COOKIE}=rotated; path=/; secure; httponly`);
    headers.append("set-cookie", `${CSRF_COOKIE}=x; path=/`);
    headers.append("set-cookie", "__Host-dr-mfa=x; path=/");
    return new Response("{}", { status: 200, headers });
  };
  for (const [method, path, body, expected] of [
    ["POST", "mfa/confirm", `{"setupId":"${SESSION}","code":"123456"}`, true],
    ["POST", "mfa/disable", '{"code":"123456"}', true],
    ["DELETE", `sessions/${SESSION}`, undefined, true],
    ["POST", "step-up", '{"action":"mfa.setup","password":"synthetic"}', false],
    ["POST", "mfa/setup", undefined, false],
    ["GET", "mfa", undefined, false],
    ["GET", "sessions", undefined, false],
  ] as const) {
    const { send } = apiAnswering(answer);
    const res = await forwardMeRequest(request(method, path, { body }), segments(path), { apiOrigin: API, fetch: send });
    const cookies = res.headers.getSetCookie();
    assert.deepEqual(cookies.map((c) => c.split("=")[0]), expected ? [BUSINESS_COOKIE] : [], `${method} ${path}`);
    assert.equal(res.headers.get("cache-control"), "no-store");
  }
});

test("setup forwards no body and refuses one; other POSTs need JSON within 8 KiB", async () => {
  const { send, sent } = apiAnswering(() => Response.json({ setupId: SESSION, otpAuthUri: "otpauth://totp/x?secret=AAAA", expiresAt: "2026-12-21T00:00:00Z" }));
  const ok = await forwardMeRequest(request("POST", "mfa/setup"), ["mfa", "setup"], { apiOrigin: API, fetch: send });
  assert.equal(ok.status, 200);
  assert.equal(sent[0]!.init.body, undefined);
  assert.equal(new Headers(sent[0]!.init.headers).get("content-type"), null);
  assert.equal((await forwardMeRequest(request("POST", "mfa/setup", { body: '{"x":1}' }), ["mfa", "setup"], { apiOrigin: API, fetch: send })).status, 400);
  assert.equal((await forwardMeRequest(request("POST", "step-up", { body: "x", headers: { "content-type": "text/plain" } }), ["step-up"], { apiOrigin: API, fetch: send })).status, 415);
  assert.equal((await forwardMeRequest(request("POST", "step-up", { body: "x".repeat(8 * 1024 + 1) }), ["step-up"], { apiOrigin: API, fetch: send })).status, 413);
  assert.equal(sent.length, 1);
});

test("the body passes through byte for byte; an unreachable API is a 503 and nothing is retried", async () => {
  const body = '{"action":"mfa.disable","password":"synthetic passphrase"}';
  const { send, sent } = apiAnswering(() => Response.json({ action: "mfa.disable", expiresAt: "2026-12-21T00:05:00Z" }));
  await forwardMeRequest(request("POST", "step-up", { body }), ["step-up"], { apiOrigin: API, fetch: send });
  assert.equal(new TextDecoder().decode(sent[0]!.init.body as Uint8Array), body);
  let calls = 0;
  const failing = (async () => {
    calls += 1;
    throw new TypeError("unreachable");
  }) as typeof fetch;
  const res = await forwardMeRequest(request("POST", "mfa/disable", { body: '{"code":"123456"}' }), ["mfa", "disable"], { apiOrigin: API, fetch: failing });
  assert.equal(res.status, 503);
  assert.equal(calls, 1);
});
