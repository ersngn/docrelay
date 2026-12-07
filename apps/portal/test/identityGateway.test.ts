// I01-T02: the portal's same-origin gateway to the Identity API. Exercises the real forwarding function
// with a stand-in for the API's fetch; synthetic values only.
import assert from "node:assert/strict";
import { test } from "node:test";

import { CSRF_COOKIE, forwardIdentityRequest, identityOperationPath, parseApiOrigin } from "../lib/api/identityGateway.ts";

const API = "http://api.internal.test:5080";
type Sent = { url: string; init: RequestInit };

function apiAnswering(response: () => Response, sent: Sent[] = []) {
  const send = (async (input: RequestInfo | URL, init?: RequestInit) => {
    sent.push({ url: String(input), init: init ?? {} });
    return response();
  }) as typeof fetch;
  return { send, sent };
}

const post = (operation: string, headers: Record<string, string> = {}, body = '{"email":"owner@example.test","locale":"en"}') =>
  new Request(`https://portal.test/api/v1/auth/${operation}`, { method: "POST", headers: { "content-type": "application/json", ...headers }, body });

test("only the four Identity operations are forwarded, each with its own method", () => {
  assert.equal(identityOperationPath("GET", ["csrf"]), "/api/v1/auth/csrf");
  assert.equal(identityOperationPath("POST", ["register"]), "/api/v1/auth/register");
  assert.equal(identityOperationPath("POST", ["email", "verify"]), "/api/v1/auth/email/verify");
  assert.equal(identityOperationPath("POST", ["email", "resend"]), "/api/v1/auth/email/resend");
  for (const [method, segments] of [
    ["POST", ["csrf"]],
    ["GET", ["register"]],
    ["POST", ["login"]],
    ["POST", ["email", "verify", "extra"]],
    ["POST", ["..", "health"]],
    ["DELETE", ["register"]],
    ["POST", []],
  ] as const) {
    assert.equal(identityOperationPath(method, segments), null, `${method} ${segments.join("/")}`);
  }
});

test("an operation outside the allow-list is a 404 and never reaches the API", async () => {
  const { send, sent } = apiAnswering(() => new Response(null, { status: 204 }));
  const res = await forwardIdentityRequest(post("login"), ["login"], { apiOrigin: API, fetch: send });
  assert.equal(res.status, 404);
  assert.equal((await res.json()).code, "NOT_FOUND");
  assert.equal(sent.length, 0);
});

test("without a valid API origin the gateway answers 503 (fail closed)", async () => {
  const { send, sent } = apiAnswering(() => new Response(null, { status: 204 }));
  for (const origin of [undefined, "", "not a url", "ftp://api.test", "http://api.test/path", "http://user:secret@api.test", "http://api.test?x=1"]) {
    const res = await forwardIdentityRequest(post("register"), ["register"], { apiOrigin: origin, fetch: send });
    assert.equal(res.status, 503, String(origin));
    assert.equal((await res.json()).code, "SERVICE_UNAVAILABLE");
  }
  assert.equal(sent.length, 0);
  assert.equal(parseApiOrigin("https://api.test:8443/"), "https://api.test:8443");
});

test("only the headers the API needs and only its CSRF cookie are forwarded", async () => {
  const { send, sent } = apiAnswering(() => new Response("{}", { status: 200, headers: { "content-type": "application/json" } }));
  await forwardIdentityRequest(
    post("register", {
      "accept-language": "tr",
      origin: "https://portal.test",
      "x-csrf-token": "synthetic-request-token",
      "x-forwarded-for": "203.0.113.7",
      "x-forwarded-proto": "https",
      cookie: `dr_locale=tr; ${CSRF_COOKIE}=synthetic-cookie-token; other=1`,
      authorization: "Bearer must-not-pass",
      "x-internal": "must-not-pass",
    }),
    ["register"],
    { apiOrigin: API, fetch: send },
  );
  assert.equal(sent.length, 1);
  assert.equal(sent[0]!.url, `${API}/api/v1/auth/register`);
  const headers = new Headers(sent[0]!.init.headers);
  assert.deepEqual(
    [...headers.keys()].sort(),
    ["accept-language", "content-type", "cookie", "origin", "x-csrf-token", "x-forwarded-for", "x-forwarded-proto"],
  );
  assert.equal(headers.get("cookie"), `${CSRF_COOKIE}=synthetic-cookie-token`);
  assert.equal(sent[0]!.init.method, "POST");
  assert.equal(sent[0]!.init.redirect, "manual");
  assert.equal(sent[0]!.init.body, '{"email":"owner@example.test","locale":"en"}');
});

test("the API's status, body, Retry-After and CSRF cookie come back; nothing else does; never cached", async () => {
  const { send } = apiAnswering(() => {
    const headers = new Headers({ "content-type": "application/problem+json", "retry-after": "120", "x-powered-by": "must-not-pass", "cache-control": "public, max-age=60" });
    headers.append("set-cookie", `${CSRF_COOKIE}=synthetic; Path=/; Secure; HttpOnly; SameSite=Strict`);
    headers.append("set-cookie", "other=1; Path=/");
    return new Response('{"code":"RATE_LIMITED"}', { status: 429, headers });
  });
  const res = await forwardIdentityRequest(post("register"), ["register"], { apiOrigin: API, fetch: send });
  assert.equal(res.status, 429);
  assert.equal(res.headers.get("retry-after"), "120");
  assert.equal(res.headers.get("cache-control"), "no-store");
  assert.equal(res.headers.get("x-powered-by"), null);
  assert.deepEqual(res.headers.getSetCookie(), [`${CSRF_COOKIE}=synthetic; Path=/; Secure; HttpOnly; SameSite=Strict`]);
  assert.equal((await res.json()).code, "RATE_LIMITED");
});

test("a 204 from the API stays a 204 without a body", async () => {
  const { send } = apiAnswering(() => new Response(null, { status: 204 }));
  const res = await forwardIdentityRequest(post("email/verify"), ["email", "verify"], { apiOrigin: API, fetch: send });
  assert.equal(res.status, 204);
  assert.equal(await res.text(), "");
});

test("a body that is not JSON or is too large is refused before the API is called", async () => {
  const { send, sent } = apiAnswering(() => new Response(null, { status: 204 }));
  const form = new Request("https://portal.test/api/v1/auth/register", { method: "POST", headers: { "content-type": "application/x-www-form-urlencoded" }, body: "email=a" });
  assert.equal((await forwardIdentityRequest(form, ["register"], { apiOrigin: API, fetch: send })).status, 415);
  const large = post("register", {}, JSON.stringify({ email: "a".repeat(9000) }));
  assert.equal((await forwardIdentityRequest(large, ["register"], { apiOrigin: API, fetch: send })).status, 413);
  assert.equal(sent.length, 0);
});

test("a large body is refused after at most the limit plus one chunk: the rest is never read", async () => {
  const api = apiAnswering(() => new Response("{}"));
  let pulled = 0;
  const chunk = new Uint8Array(1024 * 1024).fill(0x20);
  const stream = new ReadableStream<Uint8Array>({
    pull(controller) {
      pulled += 1;
      if (pulled > 64) controller.close();
      else controller.enqueue(chunk);
    },
  });
  const streamed = new Request("https://portal.test/api/v1/auth/register", {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: stream,
    duplex: "half",
  } as RequestInit);

  const res = await forwardIdentityRequest(streamed, ["register"], { apiOrigin: API, fetch: api.send });

  assert.equal(res.status, 413);
  assert.ok(pulled <= 3, `chunks pulled: ${pulled}`);
  assert.equal(api.sent.length, 0);

  const declared = post("register", { "content-length": String(64 * 1024 * 1024) });
  assert.equal((await forwardIdentityRequest(declared, ["register"], { apiOrigin: API, fetch: api.send })).status, 413);
  assert.equal(api.sent.length, 0);
});

test("a CSRF cookie whose value is not the API's token format is not forwarded", async () => {
  const api = apiAnswering(() => new Response("{}"));
  await forwardIdentityRequest(post("register", { cookie: `${CSRF_COOKIE}=abc,other=1` }), ["register"], { apiOrigin: API, fetch: api.send });
  await forwardIdentityRequest(post("register", { cookie: `${CSRF_COOKIE}=CfDJ8_synthetic-token` }), ["register"], { apiOrigin: API, fetch: api.send });
  assert.equal(new Headers(api.sent[0]!.init.headers).get("cookie"), null);
  assert.equal(new Headers(api.sent[1]!.init.headers).get("cookie"), `${CSRF_COOKIE}=CfDJ8_synthetic-token`);
});

test("an unreachable API is a 503, and the request is sent exactly once (no retry)", async () => {
  let calls = 0;
  const send = (async () => {
    calls++;
    throw new TypeError("fetch failed");
  }) as typeof fetch;
  const res = await forwardIdentityRequest(post("register"), ["register"], { apiOrigin: API, fetch: send });
  assert.equal(res.status, 503);
  assert.equal((await res.json()).code, "SERVICE_UNAVAILABLE");
  assert.equal(calls, 1);
});
