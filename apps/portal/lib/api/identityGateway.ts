/*
 * The portal's same-origin gateway to the Identity API (SAD §3: "Next.js Web / BFF ── /api/v1 ── ASP.NET
 * Core API"). The browser only ever talks to the portal's own origin, so the API's cookies stay
 * first-party and its CSRF check (HTTPS, exact Origin, X-CSRF-Token) applies unchanged.
 *
 * Server-only. Nothing here is a general proxy:
 *  - only the operations below are forwarded (the four I01 pre-authentication operations, since I02 sign-in, sign-out
 *    and the session state, and since I04 the second sign-in step); anything else under /api/v1/auth is a 404;
 *  - only the request headers the API needs are passed on, and only its two cookies (CSRF and business session),
 *    each only when its value has the API's shape; Set-Cookie comes back only for those two names;
 *  - the I04 challenge cookie (`__Host-dr-mfa`) has a narrower audience: it goes upstream only with the second sign-in
 *    step, and it is accepted back only from sign-in (which sets it) and the second step (which deletes it);
 *  - the API origin comes from server configuration and is never sent to the browser;
 *  - a request is forwarded once: no retry, so a mutation is never repeated behind the user's back.
 *
 * Deployment requirement: the edge in front of the portal terminates TLS and overwrites
 * X-Forwarded-For and X-Forwarded-Proto. The portal passes them on, and the API trusts them only from
 * the portal's address (Api:ForwardedHeaders:KnownProxies). Without such an edge the client chooses
 * both headers, and with them its rate-limit partition and the API's HTTPS check: never deploy the
 * portal reachable without it.
 */
const IDENTITY_OPERATIONS: ReadonlyMap<string, string> = new Map([
  ["GET csrf", "/api/v1/auth/csrf"],
  ["POST register", "/api/v1/auth/register"],
  ["POST email/verify", "/api/v1/auth/email/verify"],
  ["POST email/resend", "/api/v1/auth/email/resend"],
  ["POST session", "/api/v1/auth/session"],
  ["DELETE session", "/api/v1/auth/session"],
  ["GET session", "/api/v1/auth/session"],
  ["POST mfa/verify", "/api/v1/auth/mfa/verify"],
]);

/** The API's antiforgery cookie (ApiSecurity.cs). */
export const CSRF_COOKIE = "__Host-dr-csrf";

/** The API's business session cookie (I02, ADR-015 A8.1): HttpOnly, never readable by the page. */
export const BUSINESS_COOKIE = "__Host-dr-business";

/**
 * The API's sign-in challenge cookie (I04, design §5.6): binds a second-factor challenge to the browser that passed the
 * password. HttpOnly; its value is the API's Data Protection output in Base64, percent-escaped by ASP.NET Core.
 */
export const MFA_COOKIE = "__Host-dr-mfa";

/** The cookies the gateway forwards by default, in both directions; no other browser cookie reaches the API. */
export const API_COOKIES: readonly string[] = [CSRF_COOKIE, BUSINESS_COOKIE];

/** The challenge cookie travels only with the operations that set, read or delete it. */
const MFA_COOKIE_UPSTREAM = new Set(["POST mfa/verify"]);
const MFA_COOKIE_DOWNSTREAM = new Set(["POST session", "POST mfa/verify"]);

const REQUEST_HEADERS = ["accept", "accept-language", "content-type", "origin", "x-csrf-token", "x-forwarded-for", "x-forwarded-proto"];
const RESPONSE_HEADERS = ["content-type", "content-language", "retry-after"];
const MAX_BODY_BYTES = 8 * 1024;
export const UPSTREAM_TIMEOUT_MS = 10_000;
export const JSON_BODY = /^application\/json(?:\s*;.*)?$/i;
/** The API cookies' values (Data Protection base64url text); anything else — chunked cookies included — is not forwarded. */
const API_COOKIE_VALUE = /^[A-Za-z0-9_-]{1,4096}$/;
/** The challenge cookie's value: Base64 with `+`, `/` and `=` percent-escaped (the API reads at most 1024 characters). */
const MFA_COOKIE_VALUE = /^(?:[A-Za-z0-9]|%2B|%2F|%3D){1,1024}$/;

const cookieValueValid = (name: string, value: string) => (name === MFA_COOKIE ? MFA_COOKIE_VALUE : API_COOKIE_VALUE).test(value);

/** The upstream path of an allow-listed operation, or null. */
export function identityOperationPath(method: string, segments: readonly string[]): string | null {
  return IDENTITY_OPERATIONS.get(`${method.toUpperCase()} ${segments.join("/")}`) ?? null;
}

/** The configured API origin (scheme, host and port only), or null when it is missing or malformed. */
export function parseApiOrigin(value: string | undefined): string | null {
  if (!value) return null;
  let url: URL;
  try {
    url = new URL(value);
  } catch {
    return null;
  }
  // Exactly an origin: no path, query, fragment or credentials.
  const isOriginOnly = url.href === `${url.origin}/`;
  return (url.protocol === "http:" || url.protocol === "https:") && isOriginOnly ? url.origin : null;
}

export function forwardedRequestHeaders(incoming: Headers, cookieNames: readonly string[] = API_COOKIES): Headers {
  const headers = new Headers();
  for (const name of REQUEST_HEADERS) {
    const value = incoming.get(name);
    if (value !== null) headers.set(name, value);
  }
  const pairs = (incoming.get("cookie") ?? "").split(";").map((pair) => pair.trim());
  const forwarded = cookieNames.flatMap((name) => {
    const pair = pairs.find((candidate) => candidate.startsWith(`${name}=`));
    return pair !== undefined && cookieValueValid(name, pair.slice(name.length + 1)) ? [pair] : [];
  });
  if (forwarded.length > 0) headers.set("cookie", forwarded.join("; "));
  return headers;
}

export function forwardedResponseHeaders(upstream: Headers, cookieNames: readonly string[] = API_COOKIES): Headers {
  const headers = new Headers({ "cache-control": "no-store" });
  for (const name of RESPONSE_HEADERS) {
    const value = upstream.get(name);
    if (value !== null) headers.set(name, value);
  }
  for (const cookie of upstream.getSetCookie()) {
    if (cookieNames.some((name) => cookie.startsWith(`${name}=`))) headers.append("set-cookie", cookie);
  }
  return headers;
}

/** A Problem Details answer of the gateway itself, in the API's shape (docs/api/openapi.yaml `Problem`). */
export function gatewayProblem(
  status: 400 | 404 | 413 | 415 | 503,
  code: "VALIDATION_FAILED" | "NOT_FOUND" | "PAYLOAD_TOO_LARGE" | "UNSUPPORTED_MEDIA_TYPE" | "SERVICE_UNAVAILABLE",
): Response {
  const body = { type: `urn:docrelay:problem:${code.toLowerCase().replaceAll("_", "-")}`, title: code, status, code, traceId: crypto.randomUUID() };
  return new Response(JSON.stringify(body), { status, headers: { "content-type": "application/problem+json", "cache-control": "no-store" } });
}

/**
 * The request body as received, up to MAX_BODY_BYTES; null when it is larger. A declared larger length is refused
 * before anything is read, and a streamed body is cancelled as soon as it passes the limit, so the portal never holds
 * more than the limit (plus one chunk) of a request in memory. The bytes are forwarded unchanged (never re-encoded).
 * Under the Node server the cancellation may end the connection instead of letting the 413 reach the client; either
 * way nothing is forwarded.
 */
export async function readLimitedBody(request: Request): Promise<Uint8Array<ArrayBuffer> | null> {
  if (Number(request.headers.get("content-length") ?? "0") > MAX_BODY_BYTES) return null;
  if (request.body === null) return new Uint8Array(0);
  const reader = request.body.getReader();
  const chunks: Uint8Array[] = [];
  let size = 0;
  for (let next = await reader.read(); !next.done; next = await reader.read()) {
    size += next.value.byteLength;
    if (size > MAX_BODY_BYTES) {
      await reader.cancel();
      return null;
    }
    chunks.push(next.value);
  }
  const bytes = new Uint8Array(size);
  let offset = 0;
  for (const chunk of chunks) {
    bytes.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return bytes;
}

export interface GatewayOptions {
  apiOrigin: string | undefined;
  fetch?: typeof fetch;
}

/** Forwards one allow-listed Identity operation and returns the API's answer; fails closed otherwise. */
export async function forwardIdentityRequest(request: Request, segments: readonly string[], { apiOrigin, fetch: send = fetch }: GatewayOptions): Promise<Response> {
  const path = identityOperationPath(request.method, segments);
  if (path === null) return gatewayProblem(404, "NOT_FOUND");
  const operation = `${request.method.toUpperCase()} ${segments.join("/")}`;
  const upstreamCookies = MFA_COOKIE_UPSTREAM.has(operation) ? [...API_COOKIES, MFA_COOKIE] : API_COOKIES;
  const downstreamCookies = MFA_COOKIE_DOWNSTREAM.has(operation) ? [...API_COOKIES, MFA_COOKIE] : API_COOKIES;

  const origin = parseApiOrigin(apiOrigin);
  if (origin === null) return gatewayProblem(503, "SERVICE_UNAVAILABLE");

  let body: Uint8Array<ArrayBuffer> | undefined;
  if (request.method === "POST") {
    if (!JSON_BODY.test(request.headers.get("content-type") ?? "")) return gatewayProblem(415, "UNSUPPORTED_MEDIA_TYPE");
    let read: Uint8Array<ArrayBuffer> | null;
    try {
      read = await readLimitedBody(request);
    } catch {
      return gatewayProblem(400, "VALIDATION_FAILED"); // the client stopped sending its body
    }
    if (read === null) return gatewayProblem(413, "PAYLOAD_TOO_LARGE");
    body = read;
  }

  let upstream: Response;
  try {
    upstream = await send(new URL(path, origin), {
      method: request.method,
      headers: forwardedRequestHeaders(request.headers, upstreamCookies),
      body,
      redirect: "manual",
      cache: "no-store",
      signal: AbortSignal.timeout(UPSTREAM_TIMEOUT_MS),
    });
  } catch {
    // Unreachable, timed out or reset. Whether the API applied a mutation is unknown; the caller is
    // told the service is unavailable and decides, and nothing is retried here.
    return gatewayProblem(503, "SERVICE_UNAVAILABLE");
  }

  return new Response(upstream.status === 204 ? null : upstream.body, {
    status: upstream.status,
    headers: forwardedResponseHeaders(upstream.headers, downstreamCookies),
  });
}
