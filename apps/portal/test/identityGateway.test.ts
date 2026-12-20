// I01-T02 and I02: the portal's same-origin gateway to the Identity API. Exercises the real forwarding function
// with a stand-in for the API's fetch; synthetic values only.
import assert from "node:assert/strict";
import { test } from "node:test";

import { BUSINESS_COOKIE, CSRF_COOKIE, forwardIdentityRequest, identityOperationPath, parseApiOrigin } from "../lib/api/identityGateway.ts";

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

test("only the allow-listed Identity operations are forwarded, each with its own method", () => {
  assert.equal(identityOperationPath("GET", ["csrf"]), "/api/v1/auth/csrf");
  assert.equal(identityOperationPath("POST", ["session"]), "/api/v1/auth/session");
  assert.equal(identityOperationPath("DELETE", ["session"]), "/api/v1/auth/session");
  assert.equal(identityOperationPath("GET", ["session"]), "/api/v1/auth/session");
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
    ["PUT", ["session"]],
    ["POST", ["session", "x"]],
    ["GET", ["sessions"]],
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

test("only the headers the API needs and only its two cookies are forwarded", async () => {
  const { send, sent } = apiAnswering(() => new Response("{}", { status: 200, headers: { "content-type": "application/json" } }));
  await forwardIdentityRequest(
    post("register", {
      "accept-language": "tr",
      origin: "https://portal.test",
      "x-csrf-token": "synthetic-request-token",
      "x-forwarded-for": "203.0.113.7",
      "x-forwarded-proto": "https",
      cookie: `dr_locale=tr; ${CSRF_COOKIE}=synthetic-cookie-token; other=1; ${BUSINESS_COOKIE}=synthetic-session; __Host-dr-recipient=nope`,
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
  assert.equal(headers.get("cookie"), `${CSRF_COOKIE}=synthetic-cookie-token; ${BUSINESS_COOKIE}=synthetic-session`);
  assert.equal(sent[0]!.init.method, "POST");
  assert.equal(sent[0]!.init.redirect, "manual");
  assert.equal(new TextDecoder().decode(sent[0]!.init.body as Uint8Array), '{"email":"owner@example.test","locale":"en"}');
});

test("the API's status, body, Retry-After and its two cookies come back; nothing else does; never cached", async () => {
  const { send } = apiAnswering(() => {
    const headers = new Headers({ "content-type": "application/problem+json", "retry-after": "120", "x-powered-by": "must-not-pass", "cache-control": "public, max-age=60" });
    headers.append("set-cookie", `${CSRF_COOKIE}=synthetic; Path=/; Secure; HttpOnly; SameSite=Strict`);
    headers.append("set-cookie", "other=1; Path=/");
    headers.append("set-cookie", `${BUSINESS_COOKIE}=synthetic-session; path=/; secure; samesite=lax; httponly`);
    headers.append("set-cookie", "__Host-dr-recipient=nope; Path=/");
    return new Response('{"code":"RATE_LIMITED"}', { status: 429, headers });
  });
  const res = await forwardIdentityRequest(post("register"), ["register"], { apiOrigin: API, fetch: send });
  assert.equal(res.status, 429);
  assert.equal(res.headers.get("retry-after"), "120");
  assert.equal(res.headers.get("cache-control"), "no-store");
  assert.equal(res.headers.get("x-powered-by"), null);
  assert.deepEqual(res.headers.getSetCookie(), [
    `${CSRF_COOKIE}=synthetic; Path=/; Secure; HttpOnly; SameSite=Strict`,
    `${BUSINESS_COOKIE}=synthetic-session; path=/; secure; samesite=lax; httponly`,
  ]);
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

/** A JSON request whose body arrives as the given chunks; `failAt` makes the stream error at that chunk. */
function streamedPost(chunks: Uint8Array[], failAt?: number) {
  let index = 0;
  const stream = new ReadableStream<Uint8Array>({
    pull(controller) {
      if (index === failAt) controller.error(new Error("client went away"));
      else if (index < chunks.length) controller.enqueue(chunks[index]!);
      else controller.close();
      index += 1;
    },
  });
  return new Request("https://portal.test/api/v1/auth/register", {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: stream,
    duplex: "half",
  } as RequestInit);
}

test("the limit applies to the sum of small chunks, and a body of exactly 8 KiB is forwarded byte for byte", async () => {
  const kib = () => new Uint8Array(1024).fill(0x20);
  const api = apiAnswering(() => new Response("{}"));

  const over = await forwardIdentityRequest(streamedPost(Array.from({ length: 9 }, kib)), ["register"], { apiOrigin: API, fetch: api.send });
  assert.equal(over.status, 413);
  assert.equal(api.sent.length, 0);

  const exact = await forwardIdentityRequest(streamedPost(Array.from({ length: 8 }, kib)), ["register"], { apiOrigin: API, fetch: api.send });
  assert.equal(exact.status, 200);
  assert.equal((api.sent[0]!.init.body as Uint8Array).byteLength, 8192);
});

test("a character split across chunks arrives unchanged, and a body that breaks off is refused without a call", async () => {
  const api = apiAnswering(() => new Response("{}"));
  const json = new TextEncoder().encode('{"email":"ömer@example.test","locale":"tr"}');
  const split = json.indexOf(0xc3) + 1; // inside the two bytes of "ö"
  await forwardIdentityRequest(streamedPost([json.slice(0, split), json.slice(split)]), ["register"], { apiOrigin: API, fetch: api.send });
  assert.deepEqual([...(api.sent[0]!.init.body as Uint8Array)], [...json]);

  const broken = await forwardIdentityRequest(streamedPost([json.slice(0, 4), json.slice(4)], 1), ["register"], { apiOrigin: API, fetch: api.send });
  assert.equal(broken.status, 400);
  assert.equal(api.sent.length, 1);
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

// I01-T03 (design §7, A11): the gateway never writes to the console, whatever happens to the request, so no body,
// token, cookie or address can reach the portal's server logs through it. Synthetic sentinels only.
test("no gateway outcome writes anything to the console", async () => {
  const sentinel = "SentinelGatewayValue7c2e";
  const methods = ["log", "info", "warn", "error", "debug", "trace"] as const;
  const calls: string[] = [];
  const saved = methods.map((name) => [name, console[name]] as const);
  for (const name of methods) console[name] = (...args: unknown[]) => void calls.push(`${name}: ${args.length}`);
  try {
    const secretHeaders = { cookie: `${CSRF_COOKIE}=${sentinel}`, "x-csrf-token": sentinel, "x-forwarded-for": "203.0.113.177" };
    const body = JSON.stringify({ token: sentinel, password: sentinel, email: `${sentinel}@example.test` });
    const outcomes: Array<Promise<Response>> = [
      forwardIdentityRequest(post("email/verify", secretHeaders, body), ["email", "verify"], { apiOrigin: API, fetch: apiAnswering(() => new Response(null, { status: 204 })).send }),
      forwardIdentityRequest(post("register", secretHeaders, body), ["register"], {
        apiOrigin: API,
        fetch: (async () => { throw new Error(sentinel); }) as typeof fetch,
      }),
      forwardIdentityRequest(post("register", secretHeaders, body), ["register"], {
        apiOrigin: API,
        fetch: (async () => { throw new DOMException(sentinel, "TimeoutError"); }) as typeof fetch,
      }),
      forwardIdentityRequest(post("register", { ...secretHeaders, "content-type": "text/plain" }, body), ["register"], { apiOrigin: API }),
      forwardIdentityRequest(post("register", secretHeaders, "x".repeat(9000)), ["register"], { apiOrigin: API }),
      forwardIdentityRequest(post("login", secretHeaders, body), ["login"], { apiOrigin: API }),
      forwardIdentityRequest(post("register", secretHeaders, body), ["register"], { apiOrigin: `http://${sentinel}/path` }),
    ];
    const statuses = (await Promise.all(outcomes)).map((r) => r.status);
    assert.deepEqual(statuses, [204, 503, 503, 415, 413, 404, 503]);
  } finally {
    for (const [name, original] of saved) console[name] = original;
  }
  assert.deepEqual(calls, []);
});

test("sign-out is a DELETE without a body, and the session cookie's deletion comes back unchanged", async () => {
  const api = apiAnswering(() => {
    const headers = new Headers();
    headers.append("set-cookie", `${BUSINESS_COOKIE}=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/; secure; samesite=lax; httponly`);
    return new Response(null, { status: 204, headers });
  });
  const request = new Request("https://portal.test/api/v1/auth/session", {
    method: "DELETE",
    headers: { cookie: `${BUSINESS_COOKIE}=CfDJ8_session; ${CSRF_COOKIE}=CfDJ8_token`, "x-csrf-token": "t", origin: "https://portal.test" },
  });

  const res = await forwardIdentityRequest(request, ["session"], { apiOrigin: API, fetch: api.send });

  assert.equal(res.status, 204);
  assert.equal(api.sent[0]!.init.method, "DELETE");
  assert.equal(api.sent[0]!.init.body, undefined);
  assert.equal(new Headers(api.sent[0]!.init.headers).get("cookie"), `${CSRF_COOKIE}=CfDJ8_token; ${BUSINESS_COOKIE}=CfDJ8_session`);
  assert.deepEqual(res.headers.getSetCookie(), [`${BUSINESS_COOKIE}=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/; secure; samesite=lax; httponly`]);
});

test("a session cookie whose value is not the API's format (or is chunked) is not forwarded", async () => {
  const api = apiAnswering(() => new Response("{}"));
  for (const cookie of [`${BUSINESS_COOKIE}=chunks-2`, `${BUSINESS_COOKIE}=a b`, `${BUSINESS_COOKIE}=`, `${BUSINESS_COOKIE}C1=part`]) {
    await forwardIdentityRequest(new Request("https://portal.test/api/v1/auth/session", { headers: { cookie } }), ["session"], { apiOrigin: API, fetch: api.send });
  }
  assert.deepEqual(api.sent.map((s) => new Headers(s.init.headers).get("cookie")), [`${BUSINESS_COOKIE}=chunks-2`, null, null, null]);
});

// ---------- I04-T02: the second sign-in step and the challenge cookie's narrow audience ----------

const MFA = "__Host-dr-mfa";
const MFA_VALUE = "CfDJ8Synthetic%2BChallenge%2FValue%3D%3D";
const ALL_COOKIES = `${CSRF_COOKIE}=csrf-token-value; ${BUSINESS_COOKIE}=business-session-value; ${MFA}=${MFA_VALUE}; other=x`;

test("the second sign-in step is allow-listed as POST mfa/verify only", () => {
  assert.equal(identityOperationPath("POST", ["mfa", "verify"]), "/api/v1/auth/mfa/verify");
  for (const [method, segments] of [["GET", ["mfa", "verify"]], ["POST", ["mfa"]], ["POST", ["mfa", "verify", "x"]], ["DELETE", ["mfa", "verify"]]] as const) {
    assert.equal(identityOperationPath(method, segments), null, `${method} ${segments.join("/")}`);
  }
});

test("the challenge cookie goes upstream only with the second step; every other operation never carries it", async () => {
  const verify = apiAnswering(() => Response.json({ state: "authenticated" }));
  await forwardIdentityRequest(post("mfa/verify", { cookie: ALL_COOKIES }, '{"challengeId":"0f8fad5b-d9cb-469f-a165-70867728950e","code":"123456"}'), ["mfa", "verify"], {
    apiOrigin: API,
    fetch: verify.send,
  });
  assert.equal(new Headers(verify.sent[0]!.init.headers).get("cookie"), `${CSRF_COOKIE}=csrf-token-value; ${BUSINESS_COOKIE}=business-session-value; ${MFA}=${MFA_VALUE}`);

  for (const [operation, segments] of [["session", ["session"]], ["register", ["register"]]] as const) {
    const other = apiAnswering(() => Response.json({ state: "authenticated" }));
    await forwardIdentityRequest(post(operation, { cookie: ALL_COOKIES }), segments, { apiOrigin: API, fetch: other.send });
    assert.ok(!new Headers(other.sent[0]!.init.headers).get("cookie")!.includes(MFA), operation);
  }
});

test("a challenge cookie that is not the API's percent-escaped Base64 is not forwarded", async () => {
  for (const value of ["has space", "a+b", "a/b", "a=b", "%2Z", "%2b%2f", "x".repeat(1025), "", "plainé"]) {
    const { send, sent } = apiAnswering(() => new Response(null, { status: 401 }));
    await forwardIdentityRequest(post("mfa/verify", { cookie: `${MFA}=${value}` }, "{}"), ["mfa", "verify"], { apiOrigin: API, fetch: send });
    assert.equal(new Headers(sent[0]!.init.headers).get("cookie"), null, JSON.stringify(value.slice(0, 12)));
  }
});

test("the challenge cookie comes back only from sign-in (set) and the second step (delete)", async () => {
  const answer = () => {
    const headers = new Headers({ "content-type": "application/json" });
    headers.append("set-cookie", `${MFA}=${MFA_VALUE}; path=/; secure; samesite=strict; httponly; max-age=300`);
    headers.append("set-cookie", `${BUSINESS_COOKIE}=new; path=/; secure; samesite=lax; httponly`);
    return new Response('{"state":"mfa_required","challengeId":"0f8fad5b-d9cb-469f-a165-70867728950e"}', { status: 200, headers });
  };
  for (const [operation, segments, expected] of [
    ["session", ["session"], true],
    ["mfa/verify", ["mfa", "verify"], true],
    ["register", ["register"], false],
    ["email/verify", ["email", "verify"], false],
  ] as const) {
    const { send } = apiAnswering(answer);
    const res = await forwardIdentityRequest(post(operation, {}, "{}"), segments, { apiOrigin: API, fetch: send });
    const cookies = res.headers.getSetCookie();
    assert.equal(cookies.some((c) => c.startsWith(`${MFA}=`)), expected, operation);
    assert.ok(cookies.some((c) => c.startsWith(`${BUSINESS_COOKIE}=`)), operation);
  }
});
