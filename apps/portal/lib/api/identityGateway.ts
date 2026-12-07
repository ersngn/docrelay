/*
 * The portal's same-origin gateway to the Identity API (SAD §3: "Next.js Web / BFF ── /api/v1 ── ASP.NET
 * Core API"). The browser only ever talks to the portal's own origin, so the API's cookies stay
 * first-party and its CSRF check (HTTPS, exact Origin, X-CSRF-Token) applies unchanged.
 *
 * Server-only. Nothing here is a general proxy:
 *  - only the four operations below are forwarded; anything else under /api/v1/auth is a 404;
 *  - only the request headers the API needs are passed on, and only its CSRF cookie;
 *  - the API origin comes from server configuration and is never sent to the browser;
 *  - a request is forwarded once: no retry, so a mutation is never repeated behind the user's back.
 *
 * Deployment requirement: the edge in front of the portal terminates TLS and overwrites
 * X-Forwarded-For and X-Forwarded-Proto. The portal passes them on, and the API trusts them only from
 * the portal's address (Api:ForwardedHeaders:KnownProxies).
 */
export const IDENTITY_OPERATIONS: ReadonlyMap<string, string> = new Map([
  ["GET csrf", "/api/v1/auth/csrf"],
  ["POST register", "/api/v1/auth/register"],
  ["POST email/verify", "/api/v1/auth/email/verify"],
  ["POST email/resend", "/api/v1/auth/email/resend"],
]);

/** The API's antiforgery cookie (ApiSecurity.cs); no other cookie is forwarded. */
export const CSRF_COOKIE = "__Host-dr-csrf";

const REQUEST_HEADERS = ["accept", "accept-language", "content-type", "origin", "x-csrf-token", "x-forwarded-for", "x-forwarded-proto"];
const RESPONSE_HEADERS = ["content-type", "content-language", "retry-after"];
const MAX_BODY_BYTES = 8 * 1024;
const UPSTREAM_TIMEOUT_MS = 10_000;
const JSON_BODY = /^application\/json(?:\s*;.*)?$/i;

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
  const isOriginOnly = url.pathname === "/" && url.search === "" && url.hash === "" && url.username === "" && url.password === "";
  return (url.protocol === "http:" || url.protocol === "https:") && isOriginOnly ? url.origin : null;
}

export function forwardedRequestHeaders(incoming: Headers): Headers {
  const headers = new Headers();
  for (const name of REQUEST_HEADERS) {
    const value = incoming.get(name);
    if (value !== null) headers.set(name, value);
  }
  const csrfCookie = (incoming.get("cookie") ?? "")
    .split(";")
    .map((pair) => pair.trim())
    .find((pair) => pair.startsWith(`${CSRF_COOKIE}=`));
  if (csrfCookie) headers.set("cookie", csrfCookie);
  return headers;
}

export function forwardedResponseHeaders(upstream: Headers): Headers {
  const headers = new Headers({ "cache-control": "no-store" });
  for (const name of RESPONSE_HEADERS) {
    const value = upstream.get(name);
    if (value !== null) headers.set(name, value);
  }
  for (const cookie of upstream.getSetCookie()) {
    if (cookie.startsWith(`${CSRF_COOKIE}=`)) headers.append("set-cookie", cookie);
  }
  return headers;
}

/** A Problem Details answer of the gateway itself, in the API's shape (docs/api/openapi.yaml `Problem`). */
export function gatewayProblem(status: 404 | 413 | 415 | 503, code: "NOT_FOUND" | "PAYLOAD_TOO_LARGE" | "UNSUPPORTED_MEDIA_TYPE" | "SERVICE_UNAVAILABLE"): Response {
  const body = { type: `urn:docrelay:problem:${code.toLowerCase().replaceAll("_", "-")}`, title: code, status, code, traceId: crypto.randomUUID() };
  return new Response(JSON.stringify(body), { status, headers: { "content-type": "application/problem+json", "cache-control": "no-store" } });
}

export interface GatewayOptions {
  apiOrigin: string | undefined;
  fetch?: typeof fetch;
}

/** Forwards one allow-listed Identity operation and returns the API's answer; fails closed otherwise. */
export async function forwardIdentityRequest(request: Request, segments: readonly string[], { apiOrigin, fetch: send = fetch }: GatewayOptions): Promise<Response> {
  const path = identityOperationPath(request.method, segments);
  if (path === null) return gatewayProblem(404, "NOT_FOUND");

  const origin = parseApiOrigin(apiOrigin);
  if (origin === null) return gatewayProblem(503, "SERVICE_UNAVAILABLE");

  let body: string | undefined;
  if (request.method === "POST") {
    if (!JSON_BODY.test(request.headers.get("content-type") ?? "")) return gatewayProblem(415, "UNSUPPORTED_MEDIA_TYPE");
    body = await request.text();
    if (new TextEncoder().encode(body).byteLength > MAX_BODY_BYTES) return gatewayProblem(413, "PAYLOAD_TOO_LARGE");
  }

  let upstream: Response;
  try {
    upstream = await send(new URL(path, origin), {
      method: request.method,
      headers: forwardedRequestHeaders(request.headers),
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

  return new Response(upstream.status === 204 ? null : upstream.body, { status: upstream.status, headers: forwardedResponseHeaders(upstream.headers) });
}
