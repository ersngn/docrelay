import {
  API_COOKIES, BUSINESS_COOKIE, JSON_BODY, UPSTREAM_TIMEOUT_MS, forwardedRequestHeaders, forwardedResponseHeaders, gatewayProblem, parseApiOrigin,
  readLimitedBody,
} from "./identityGateway.ts";

/*
 * The portal's same-origin gateway to the caller's own account operations (I04-T02; design note I04 §5.12–§5.13):
 * GetMfaStatus, ListSessions, RevokeSession, StepUp, BeginMfaSetup, ConfirmMfa and DisableMfa. Server-only and
 * deliberately not a proxy, with the Identity gateway's rules:
 *  - an explicit allow-list of exactly these operations; every other method, path or query shape is a 404;
 *  - the session list takes only `limit` and `cursor`, each at most once and in its documented shape; a session id must
 *    be a canonical UUID (a selector only: the API answers 404 for anything that is not the caller's own session);
 *  - only the reviewed request headers and the CSRF and business cookies go upstream — never the sign-in challenge
 *    cookie (its audience is the second sign-in step only);
 *  - Set-Cookie comes back only for the business session and only from the operations that replace or end it (confirm
 *    and disable rotate the session; revoking the current session clears it); every other answer carries none;
 *  - BeginMfaSetup forwards no body; every other POST takes a JSON body of at most 8 KiB;
 *  - one forward, never a retry: a mutation is never repeated behind the user's back;
 *  - every answer is `no-store`. The step-up password, the codes and the authenticator URI pass through as bytes and are
 *    never read, logged or stored here.
 */
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const LIMIT = /^(?:[1-9]|[1-9][0-9]|100)$/;
const CURSOR = /^[A-Za-z0-9_-]{1,2048}$/;

export type MeOperation = {
  /** The upstream path, under /api/v1/me. */
  path: string;
  /** Whether the operation takes a JSON body (POST only). */
  body: "json" | "none";
  /** Whether the API may set or clear the business session cookie in its answer. */
  setsSession: boolean;
};

/** The allow-listed operation for a method, path segments and query, or null. */
export function meOperation(method: string, segments: readonly string[], search: URLSearchParams): MeOperation | null {
  const verb = method.toUpperCase();
  const [first, second, ...rest] = segments;
  if (rest.length > 0) return null;
  const noQuery = [...search.keys()].length === 0;

  if (verb === "GET" && first === "mfa" && second === undefined && noQuery) return { path: "/api/v1/me/mfa", body: "none", setsSession: false };
  if (verb === "GET" && first === "sessions" && second === undefined) {
    const query = sessionsQuery(search);
    return query === null ? null : { path: `/api/v1/me/sessions${query === "" ? "" : `?${query}`}`, body: "none", setsSession: false };
  }
  if (verb === "DELETE" && first === "sessions" && second !== undefined && UUID.test(second) && noQuery) {
    return { path: `/api/v1/me/sessions/${second.toLowerCase()}`, body: "none", setsSession: true };
  }
  if (verb !== "POST" || !noQuery) return null;
  if (first === "step-up" && second === undefined) return { path: "/api/v1/me/step-up", body: "json", setsSession: false };
  if (first === "mfa" && second === "setup") return { path: "/api/v1/me/mfa/setup", body: "none", setsSession: false };
  if (first === "mfa" && second === "confirm") return { path: "/api/v1/me/mfa/confirm", body: "json", setsSession: true };
  if (first === "mfa" && second === "disable") return { path: "/api/v1/me/mfa/disable", body: "json", setsSession: true };
  return null;
}

/** The documented session-list query (`limit`, `cursor`, each at most once), re-encoded; null when anything else is present. */
function sessionsQuery(search: URLSearchParams): string | null {
  const forwarded = new URLSearchParams();
  for (const [name, value] of search) {
    const valid = name === "limit" ? LIMIT.test(value) : name === "cursor" ? CURSOR.test(value) : false;
    if (!valid || forwarded.has(name)) return null;
    forwarded.set(name, value);
  }
  return forwarded.toString();
}

export interface MeGatewayOptions {
  apiOrigin: string | undefined;
  fetch?: typeof fetch;
}

/** Forwards one allow-listed own-account operation and returns the API's answer; fails closed otherwise. */
export async function forwardMeRequest(request: Request, segments: readonly string[], { apiOrigin, fetch: send = fetch }: MeGatewayOptions): Promise<Response> {
  const operation = meOperation(request.method, segments, new URL(request.url).searchParams);
  if (operation === null) return gatewayProblem(404, "NOT_FOUND");

  const origin = parseApiOrigin(apiOrigin);
  if (origin === null) return gatewayProblem(503, "SERVICE_UNAVAILABLE");

  let body: Uint8Array<ArrayBuffer> | undefined;
  if (operation.body === "json") {
    if (!JSON_BODY.test(request.headers.get("content-type") ?? "")) return gatewayProblem(415, "UNSUPPORTED_MEDIA_TYPE");
    let read: Uint8Array<ArrayBuffer> | null;
    try {
      read = await readLimitedBody(request);
    } catch {
      return gatewayProblem(400, "VALIDATION_FAILED"); // the client stopped sending its body
    }
    if (read === null) return gatewayProblem(413, "PAYLOAD_TOO_LARGE");
    body = read;
  } else if (request.method.toUpperCase() === "POST") {
    // BeginMfaSetup takes no body: anything sent is refused rather than dropped silently.
    let read: Uint8Array<ArrayBuffer> | null;
    try {
      read = await readLimitedBody(request);
    } catch {
      return gatewayProblem(400, "VALIDATION_FAILED");
    }
    if (read === null || read.byteLength > 0) return gatewayProblem(400, "VALIDATION_FAILED");
  }

  const headers = forwardedRequestHeaders(request.headers, API_COOKIES);
  if (operation.body === "none") headers.delete("content-type");

  let upstream: Response;
  try {
    upstream = await send(new URL(operation.path, origin), {
      method: request.method.toUpperCase(),
      headers,
      body,
      redirect: "manual",
      cache: "no-store",
      signal: AbortSignal.timeout(UPSTREAM_TIMEOUT_MS),
    });
  } catch {
    // Unreachable, timed out or reset: whether a mutation was applied is unknown; nothing is retried here.
    return gatewayProblem(503, "SERVICE_UNAVAILABLE");
  }

  return new Response(upstream.status === 204 ? null : upstream.body, {
    status: upstream.status,
    headers: forwardedResponseHeaders(upstream.headers, operation.setsSession ? [BUSINESS_COOKIE] : []),
  });
}
