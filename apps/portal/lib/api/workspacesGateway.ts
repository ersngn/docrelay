import { JSON_BODY, UPSTREAM_TIMEOUT_MS, forwardedRequestHeaders, gatewayProblem, parseApiOrigin, readLimitedBody } from "./identityGateway.ts";

/*
 * The portal's same-origin gateway to the three W01 Workspaces operations (ListWorkspaces, CreateWorkspace,
 * GetWorkspace). Server-only and deliberately not a proxy:
 *  - an explicit allow-list of exactly three operations; every other method, path or query shape is a 404;
 *  - the list takes only `limit` (1–100) and `cursor` (the protected-cursor alphabet); nothing else is passed on;
 *  - a detail id must be a canonical UUID; it stays a selector — the API decides from the caller's current membership;
 *  - only the Identity gateway's reviewed request headers and two API cookies go upstream, plus a well-formed
 *    `Idempotency-Key` on creation; no Set-Cookie ever comes back from these routes;
 *  - `Location` is forwarded only when it is the concrete workspace URI, with `ETag` and `Retry-After`;
 *  - one forward, never a retry: a creation is never repeated behind the user's back (an ambiguous outcome is a 503 and
 *    the client retries with the same key only when the user asks to);
 *  - every answer is `no-store`.
 */
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const LIMIT = /^(?:[1-9]|[1-9][0-9]|100)$/;
const CURSOR = /^[A-Za-z0-9_-]{1,2048}$/;
/** IdempotencyRequest.IsValidKey: 16–120 visible ASCII characters, no space. */
const IDEMPOTENCY_KEY = /^[\x21-\x7e]{16,120}$/;
const LOCATION = /^\/api\/v1\/workspaces\/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

export type WorkspaceOperation = { kind: "list"; query: string } | { kind: "create" } | { kind: "get"; id: string };

/** The allow-listed operation for this method, path and query, or null (404). */
export function workspaceOperation(method: string, segments: readonly string[], search: URLSearchParams): WorkspaceOperation | null {
  const upper = method.toUpperCase();
  if (segments.length === 0 && upper === "GET") {
    const forwarded = new URLSearchParams();
    for (const [name, value] of search) {
      if (name === "limit" && LIMIT.test(value) && !forwarded.has("limit")) forwarded.set("limit", value);
      else if (name === "cursor" && CURSOR.test(value) && !forwarded.has("cursor")) forwarded.set("cursor", value);
      else return null;
    }
    return { kind: "list", query: forwarded.toString() };
  }
  if (segments.length === 0 && upper === "POST" && [...search.keys()].length === 0) return { kind: "create" };
  if (segments.length === 1 && upper === "GET" && UUID.test(segments[0]!) && [...search.keys()].length === 0) {
    return { kind: "get", id: segments[0]!.toLowerCase() };
  }
  return null;
}

function upstreamPath(operation: WorkspaceOperation): string {
  if (operation.kind === "get") return `/api/v1/workspaces/${operation.id}`;
  return operation.kind === "list" && operation.query !== "" ? `/api/v1/workspaces?${operation.query}` : "/api/v1/workspaces";
}

export function workspaceResponseHeaders(upstream: Headers): Headers {
  const headers = new Headers({ "cache-control": "no-store" });
  for (const name of ["content-type", "content-language", "retry-after", "etag"]) {
    const value = upstream.get(name);
    if (value !== null) headers.set(name, value);
  }
  const location = upstream.get("location");
  if (location !== null && LOCATION.test(location)) headers.set("location", location);
  return headers;
}

export interface WorkspacesGatewayOptions {
  apiOrigin: string | undefined;
  fetch?: typeof fetch;
}

/** Forwards one allow-listed Workspaces operation and returns the API's answer; fails closed otherwise. */
export async function forwardWorkspacesRequest(
  request: Request,
  segments: readonly string[],
  { apiOrigin, fetch: send = fetch }: WorkspacesGatewayOptions,
): Promise<Response> {
  const operation = workspaceOperation(request.method, segments, new URL(request.url).searchParams);
  if (operation === null) return gatewayProblem(404, "NOT_FOUND");

  const origin = parseApiOrigin(apiOrigin);
  if (origin === null) return gatewayProblem(503, "SERVICE_UNAVAILABLE");

  const headers = forwardedRequestHeaders(request.headers);
  let body: Uint8Array<ArrayBuffer> | undefined;
  if (operation.kind === "create") {
    if (!JSON_BODY.test(request.headers.get("content-type") ?? "")) return gatewayProblem(415, "UNSUPPORTED_MEDIA_TYPE");
    const key = request.headers.get("idempotency-key");
    if (key === null || !IDEMPOTENCY_KEY.test(key)) return gatewayProblem(400, "VALIDATION_FAILED");
    headers.set("idempotency-key", key);
    let read: Uint8Array<ArrayBuffer> | null;
    try {
      read = await readLimitedBody(request);
    } catch {
      return gatewayProblem(400, "VALIDATION_FAILED");
    }
    if (read === null) return gatewayProblem(413, "PAYLOAD_TOO_LARGE");
    body = read;
  }

  let upstream: Response;
  try {
    upstream = await send(new URL(upstreamPath(operation), origin), {
      method: operation.kind === "create" ? "POST" : "GET",
      headers,
      body,
      redirect: "manual",
      cache: "no-store",
      signal: AbortSignal.timeout(UPSTREAM_TIMEOUT_MS),
    });
  } catch {
    // Unreachable, timed out or reset: whether a creation was applied is unknown. Never retried here.
    return gatewayProblem(503, "SERVICE_UNAVAILABLE");
  }

  return new Response(upstream.body, { status: upstream.status, headers: workspaceResponseHeaders(upstream.headers) });
}
