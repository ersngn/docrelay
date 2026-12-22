import { JSON_BODY, UPSTREAM_TIMEOUT_MS, forwardedRequestHeaders, gatewayProblem, parseApiOrigin, readLimitedBody } from "./identityGateway.ts";
import {
  TEMPLATE_DEADLINES, TEMPLATE_FIELDS_BODY_MAX, acquireGatedRead, busyProblem, crossSiteOrNavigation, deadline, declaredLength, forwardedBody, limitedStream,
  releaseGatedRead, sessionKey, type TemplateDeadlines, type UploadOutcome,
} from "./templateTransport.ts";

/*
 * The portal's same-origin gateway to the W01 Workspaces operations (ListWorkspaces, CreateWorkspace, GetWorkspace), the
 * W02 workspace settings operations (UpdateWorkspace, GetWorkspaceSettings, UpdateWorkspaceSettings; ADR-023) and,
 * since C01-T02, the six C01 Contacts operations under a workspace (ListContacts, CreateContact, GetContact,
 * UpdateContact, ArchiveContact, RestoreContact). Server-only and deliberately not a proxy:
 *  - an explicit allow-list of exactly these operations; every other method, path or query shape is a 404;
 *  - lists take only their documented query parameters, each at most once and in its documented shape (contacts:
 *    `limit`, `cursor`, `search`, `archived`; `groupId` belongs to C02 and is not forwarded); nothing else is passed on;
 *  - every id must be a canonical UUID; it stays a selector — the API decides from the caller's current membership;
 *  - only the Identity gateway's reviewed request headers and two API cookies go upstream, plus a well-formed
 *    `Idempotency-Key` where the operation requires one and a single strong `If-Match` tag where the operation takes one
 *    (anything else is not forwarded, so the API answers 428 itself); no Set-Cookie ever comes back from these routes;
 *  - `Location` is forwarded only when it is the concrete URI of the created resource under the requested workspace,
 *    with `ETag` and `Retry-After`;
 *  - archive and restore forward no request body;
 *  - one forward, never a retry: a mutation is never repeated behind the user's back (an ambiguous outcome is a 503 and
 *    the client retries with the same key only when the user asks to);
 *  - every answer is `no-store`.
 * Since T02-T02 also the nine T02 Templates operations (ListTemplates, CreateTemplate, GetTemplate,
 * UpdateTemplateMetadata, ListTemplateVersions, GetTemplateVersion, CreateTemplateDraft, GetTemplateDraft,
 * ReplaceTemplateFields), with the same rules plus route-specific transport (lib/api/templateTransport.ts): field-list
 * bodies streamed up to 16 MiB, metadata bodies read up to 32 KiB, streamed responses with back-pressure, the API's
 * approved deadlines instead of 10 s, cancellation, and one gated read in flight per session.
 * Since U01-T02 also ListActivity (`GET /workspaces/{id}/activity`, BUS-14; design U01 §5.7): GET only, with `limit`,
 * `cursor`, `action`, `from` and `to` in their documented shapes. `collectionId` (K01) and `resourceId` (not used by the
 * page) are not forwarded, so such a query is a 404 here.
 */
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const UUID_TEXT = "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}";
const LIMIT = /^(?:[1-9]|[1-9][0-9]|100)$/;
const CURSOR = /^[A-Za-z0-9_-]{1,2048}$/;
/** The search term is bounded here only to keep the query small; the API applies its own rules (160 code points). */
const SEARCH_MAX_LENGTH = 640;
const ARCHIVED = /^(?:true|false)$/;
/** IdempotencyRequest.IsValidKey: 16–120 visible ASCII characters, no space. */
const IDEMPOTENCY_KEY = /^[\x21-\x7e]{16,120}$/;
/** One strong entity tag (RFC 9110 etagc): no wildcard, no weak tag, no list. */
const STRONG_ETAG = /^"[\x21\x23-\x7e]{1,128}"$/;
const WORKSPACE_LOCATION = new RegExp(`^/api/v1/workspaces/${UUID_TEXT}$`);
/** An action code as the API validates it (ListActivityValidator), bounded here only to keep the query small. */
const ACTION_CODE = /^[a-z][a-z0-9_]*(?:\.[a-z][a-z0-9_]*)+$/;
const ACTION_MAX_LENGTH = 100;
/** An RFC 3339 instant with an explicit offset, as the API accepts it. */
const INSTANT = /^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|[+-][0-9]{2}:[0-9]{2})$/;

export type WorkspaceOperation =
  | { kind: "list"; query: string }
  | { kind: "create" }
  | { kind: "get"; id: string }
  | { kind: "update"; id: string }
  | { kind: "settings.get"; id: string }
  | { kind: "settings.update"; id: string }
  | { kind: "activity.list"; workspaceId: string; query: string }
  | { kind: "contacts.list"; workspaceId: string; query: string }
  | { kind: "contacts.create"; workspaceId: string }
  | { kind: "contacts.get"; workspaceId: string; contactId: string }
  | { kind: "contacts.update"; workspaceId: string; contactId: string }
  | { kind: "contacts.archive"; workspaceId: string; contactId: string }
  | { kind: "contacts.restore"; workspaceId: string; contactId: string }
  | { kind: "templates.list"; workspaceId: string; query: string }
  | { kind: "templates.create"; workspaceId: string }
  | { kind: "templates.get"; workspaceId: string; templateId: string }
  | { kind: "templates.update"; workspaceId: string; templateId: string }
  | { kind: "templates.versions"; workspaceId: string; templateId: string; query: string }
  | { kind: "templates.version"; workspaceId: string; templateId: string; versionId: string }
  | { kind: "templates.createDraft"; workspaceId: string; templateId: string }
  | { kind: "templates.draft"; workspaceId: string; templateId: string }
  | { kind: "templates.replaceFields"; workspaceId: string; templateId: string }
  | { kind: "templates.publish"; workspaceId: string; templateId: string }
  | { kind: "templates.archive"; workspaceId: string; templateId: string }
  | { kind: "templates.duplicate"; workspaceId: string; templateId: string };

type TemplateKind = Extract<WorkspaceOperation["kind"], `templates.${string}`>;

/** The documented query of a list, or null when any parameter is unknown, repeated or malformed. */
function listQuery(search: URLSearchParams, accept: Readonly<Record<string, (value: string) => boolean>>): string | null {
  const forwarded = new URLSearchParams();
  for (const [name, value] of search) {
    const valid = Object.hasOwn(accept, name) ? accept[name]! : null;
    if (valid === null || forwarded.has(name) || !valid(value)) return null;
    forwarded.set(name, value);
  }
  return forwarded.toString();
}

const WORKSPACE_LIST = { limit: (v: string) => LIMIT.test(v), cursor: (v: string) => CURSOR.test(v) };
const CONTACT_LIST = {
  limit: (v: string) => LIMIT.test(v),
  cursor: (v: string) => CURSOR.test(v),
  search: (v: string) => v.length <= SEARCH_MAX_LENGTH,
  archived: (v: string) => ARCHIVED.test(v),
};

const ACTIVITY_LIST = {
  limit: (v: string) => LIMIT.test(v),
  cursor: (v: string) => CURSOR.test(v),
  action: (v: string) => v.length <= ACTION_MAX_LENGTH && ACTION_CODE.test(v),
  from: (v: string) => INSTANT.test(v),
  to: (v: string) => INSTANT.test(v),
};

function contactOperation(upper: string, workspaceId: string, rest: readonly string[], search: URLSearchParams): WorkspaceOperation | null {
  if (rest.length === 1 && upper === "GET") {
    const query = listQuery(search, CONTACT_LIST);
    return query === null ? null : { kind: "contacts.list", workspaceId, query };
  }
  if ([...search.keys()].length !== 0) return null;
  if (rest.length === 1 && upper === "POST") return { kind: "contacts.create", workspaceId };
  const contactId = rest[1];
  if (contactId === undefined || !UUID.test(contactId)) return null;
  const ids = { workspaceId, contactId: contactId.toLowerCase() };
  if (rest.length === 2 && upper === "GET") return { kind: "contacts.get", ...ids };
  if (rest.length === 2 && upper === "PATCH") return { kind: "contacts.update", ...ids };
  if (rest.length === 3 && upper === "POST" && rest[2] === "archive") return { kind: "contacts.archive", ...ids };
  if (rest.length === 3 && upper === "POST" && rest[2] === "restore") return { kind: "contacts.restore", ...ids };
  return null;
}

const TEMPLATE_STATUS = /^(?:draft|published|archived)$/;
const TEMPLATE_LIST = {
  limit: (v: string) => LIMIT.test(v),
  cursor: (v: string) => CURSOR.test(v),
  search: (v: string) => v.length <= SEARCH_MAX_LENGTH,
  status: (v: string) => TEMPLATE_STATUS.test(v),
};

function templateOperation(upper: string, workspaceId: string, rest: readonly string[], search: URLSearchParams): WorkspaceOperation | null {
  if (rest.length === 1 && upper === "GET") {
    const query = listQuery(search, TEMPLATE_LIST);
    return query === null ? null : { kind: "templates.list", workspaceId, query };
  }
  const templateId = rest[1];
  const ids = templateId !== undefined && UUID.test(templateId) ? { workspaceId, templateId: templateId.toLowerCase() } : null;
  if (ids !== null && rest.length === 3 && rest[2] === "versions" && upper === "GET") {
    const query = listQuery(search, WORKSPACE_LIST);
    return query === null ? null : { kind: "templates.versions", ...ids, query };
  }
  if ([...search.keys()].length !== 0) return null;
  if (rest.length === 1 && upper === "POST") return { kind: "templates.create", workspaceId };
  if (ids === null) return null;
  if (rest.length === 2 && upper === "GET") return { kind: "templates.get", ...ids };
  if (rest.length === 2 && upper === "PATCH") return { kind: "templates.update", ...ids };
  if (rest.length === 3 && rest[2] === "draft") {
    if (upper === "GET") return { kind: "templates.draft", ...ids };
    if (upper === "POST") return { kind: "templates.createDraft", ...ids };
    if (upper === "PUT") return { kind: "templates.replaceFields", ...ids };
  }
  // T03 (ADR-022): publish, archive and duplicate; POST only, no body forwarded.
  if (rest.length === 4 && rest[2] === "draft" && rest[3] === "publish" && upper === "POST") return { kind: "templates.publish", ...ids };
  if (rest.length === 3 && rest[2] === "archive" && upper === "POST") return { kind: "templates.archive", ...ids };
  if (rest.length === 3 && rest[2] === "duplicate" && upper === "POST") return { kind: "templates.duplicate", ...ids };
  const versionId = rest[3];
  if (rest.length === 4 && rest[2] === "versions" && upper === "GET" && versionId !== undefined && UUID.test(versionId)) {
    return { kind: "templates.version", ...ids, versionId: versionId.toLowerCase() };
  }
  return null;
}

/** The allow-listed operation for this method, path and query, or null (404). */
export function workspaceOperation(method: string, segments: readonly string[], search: URLSearchParams): WorkspaceOperation | null {
  const upper = method.toUpperCase();
  if (segments.length === 0 && upper === "GET") {
    const query = listQuery(search, WORKSPACE_LIST);
    return query === null ? null : { kind: "list", query };
  }
  if (segments.length === 0 && upper === "POST" && [...search.keys()].length === 0) return { kind: "create" };
  if (segments.length === 0 || !UUID.test(segments[0]!)) return null;
  const workspaceId = segments[0]!.toLowerCase();
  if (segments.length === 1 && upper === "GET" && [...search.keys()].length === 0) return { kind: "get", id: workspaceId };
  // W02 (ADR-023): updateWorkspace, getWorkspaceSettings, updateWorkspaceSettings; no query.
  if (segments.length === 1 && upper === "PATCH" && [...search.keys()].length === 0) return { kind: "update", id: workspaceId };
  if (segments.length === 2 && segments[1] === "settings" && [...search.keys()].length === 0) {
    if (upper === "GET") return { kind: "settings.get", id: workspaceId };
    if (upper === "PATCH") return { kind: "settings.update", id: workspaceId };
  }
  // U01-T02 (BUS-14): listActivity, read only.
  if (segments.length === 2 && segments[1] === "activity" && upper === "GET") {
    const query = listQuery(search, ACTIVITY_LIST);
    return query === null ? null : { kind: "activity.list", workspaceId, query };
  }
  if (segments.length >= 2 && segments[1] === "contacts") return contactOperation(upper, workspaceId, segments.slice(1), search);
  if (segments.length >= 2 && segments[1] === "templates") return templateOperation(upper, workspaceId, segments.slice(1), search);
  return null;
}

function upstreamPath(operation: WorkspaceOperation): string {
  const withQuery = (path: string, query: string) => (query === "" ? path : `${path}?${query}`);
  switch (operation.kind) {
    case "list":
      return withQuery("/api/v1/workspaces", operation.query);
    case "create":
      return "/api/v1/workspaces";
    case "get":
    case "update":
      return `/api/v1/workspaces/${operation.id}`;
    case "settings.get":
    case "settings.update":
      return `/api/v1/workspaces/${operation.id}/settings`;
    case "activity.list":
      return withQuery(`/api/v1/workspaces/${operation.workspaceId}/activity`, operation.query);
    case "contacts.list":
      return withQuery(`/api/v1/workspaces/${operation.workspaceId}/contacts`, operation.query);
    case "contacts.create":
      return `/api/v1/workspaces/${operation.workspaceId}/contacts`;
    case "contacts.get":
    case "contacts.update":
      return `/api/v1/workspaces/${operation.workspaceId}/contacts/${operation.contactId}`;
    case "contacts.archive":
      return `/api/v1/workspaces/${operation.workspaceId}/contacts/${operation.contactId}/archive`;
    case "contacts.restore":
      return `/api/v1/workspaces/${operation.workspaceId}/contacts/${operation.contactId}/restore`;
    case "templates.list":
      return withQuery(`/api/v1/workspaces/${operation.workspaceId}/templates`, operation.query);
    case "templates.create":
      return `/api/v1/workspaces/${operation.workspaceId}/templates`;
    case "templates.get":
    case "templates.update":
      return `/api/v1/workspaces/${operation.workspaceId}/templates/${operation.templateId}`;
    case "templates.versions":
      return withQuery(`/api/v1/workspaces/${operation.workspaceId}/templates/${operation.templateId}/versions`, operation.query);
    case "templates.version":
      return `/api/v1/workspaces/${operation.workspaceId}/templates/${operation.templateId}/versions/${operation.versionId}`;
    case "templates.createDraft":
    case "templates.draft":
    case "templates.replaceFields":
      return `/api/v1/workspaces/${operation.workspaceId}/templates/${operation.templateId}/draft`;
    case "templates.publish":
      return `/api/v1/workspaces/${operation.workspaceId}/templates/${operation.templateId}/draft/publish`;
    case "templates.archive":
      return `/api/v1/workspaces/${operation.workspaceId}/templates/${operation.templateId}/archive`;
    case "templates.duplicate":
      return `/api/v1/workspaces/${operation.workspaceId}/templates/${operation.templateId}/duplicate`;
  }
}

const METHOD: Record<WorkspaceOperation["kind"], string> = {
  list: "GET",
  create: "POST",
  get: "GET",
  update: "PATCH",
  "settings.get": "GET",
  "settings.update": "PATCH",
  "activity.list": "GET",
  "contacts.list": "GET",
  "contacts.create": "POST",
  "contacts.get": "GET",
  "contacts.update": "PATCH",
  "contacts.archive": "POST",
  "contacts.restore": "POST",
  "templates.list": "GET",
  "templates.create": "POST",
  "templates.get": "GET",
  "templates.update": "PATCH",
  "templates.versions": "GET",
  "templates.version": "GET",
  "templates.createDraft": "POST",
  "templates.draft": "GET",
  "templates.replaceFields": "PUT",
  "templates.publish": "POST",
  "templates.archive": "POST",
  "templates.duplicate": "POST",
};

/** The `Location` an operation may return: only the concrete URI of what it created, under the requested workspace. */
function locationPattern(operation: WorkspaceOperation | null): RegExp | null {
  if (operation === null || operation.kind === "create") return WORKSPACE_LOCATION;
  if (operation.kind === "contacts.create") return new RegExp(`^/api/v1/workspaces/${operation.workspaceId}/contacts/${UUID_TEXT}$`);
  if (operation.kind === "templates.create" || operation.kind === "templates.duplicate") {
    return new RegExp(`^/api/v1/workspaces/${operation.workspaceId}/templates/${UUID_TEXT}$`);
  }
  if (operation.kind === "templates.createDraft") return new RegExp(`^/api/v1/workspaces/${operation.workspaceId}/templates/${operation.templateId}/draft$`);
  return null;
}

/** Response headers for the browser; `operation` decides which `Location` is acceptable (none for non-creating ones). */
export function workspaceResponseHeaders(upstream: Headers, operation: WorkspaceOperation | null = null): Headers {
  const headers = new Headers({ "cache-control": "no-store" });
  for (const name of ["content-type", "content-language", "retry-after", "etag"]) {
    const value = upstream.get(name);
    if (value !== null) headers.set(name, value);
  }
  const location = upstream.get("location");
  const allowed = locationPattern(operation);
  if (location !== null && allowed !== null && allowed.test(location)) headers.set("location", location);
  return headers;
}

export interface WorkspacesGatewayOptions {
  apiOrigin: string | undefined;
  fetch?: typeof fetch;
  /** Tests only: shorter Templates deadlines. */
  templateDeadlines?: TemplateDeadlines;
}

const NEEDS_KEY: ReadonlySet<WorkspaceOperation["kind"]> = new Set([
  "create", "contacts.create", "contacts.archive", "contacts.restore", "templates.create", "templates.createDraft",
  "templates.publish", "templates.archive", "templates.duplicate",
]);
const TAKES_IF_MATCH: ReadonlySet<WorkspaceOperation["kind"]> = new Set([
  "update", "settings.update", "contacts.update", "contacts.archive", "contacts.restore", "templates.update", "templates.createDraft", "templates.replaceFields",
  "templates.publish", "templates.archive",
]);
const HAS_BODY: ReadonlySet<WorkspaceOperation["kind"]> = new Set(["create", "update", "settings.update", "contacts.create", "contacts.update", "templates.create", "templates.update", "templates.replaceFields"]);
/** Field-list writes: a declared body above the API's C-9 limit is refused here with the contract's 413. */
const FIELD_LIST_BODY: ReadonlySet<WorkspaceOperation["kind"]> = new Set(["templates.create", "templates.replaceFields"]);
/** Reads in the API's admission gate (T02 §10.7): one per session in flight (templateTransport.ts). */
const GATED_READ: ReadonlySet<WorkspaceOperation["kind"]> = new Set(["templates.draft", "templates.version", "templates.versions"]);

function isTemplate(operation: WorkspaceOperation): operation is Extract<WorkspaceOperation, { kind: TemplateKind }> {
  return operation.kind.startsWith("templates.");
}

/** Forwards one allow-listed Workspaces operation and returns the API's answer; fails closed otherwise. */
export async function forwardWorkspacesRequest(
  request: Request,
  segments: readonly string[],
  { apiOrigin, fetch: send = fetch, templateDeadlines = TEMPLATE_DEADLINES }: WorkspacesGatewayOptions,
): Promise<Response> {
  const operation = workspaceOperation(request.method, segments, new URL(request.url).searchParams);
  if (operation === null) return gatewayProblem(404, "NOT_FOUND");

  const origin = parseApiOrigin(apiOrigin);
  if (origin === null) return gatewayProblem(503, "SERVICE_UNAVAILABLE");

  const headers = forwardedRequestHeaders(request.headers);
  // Templates bodies go to the API whatever their media type: it answers 400 `body` INVALID_FORMAT in the contract's shape
  // (the Templates operations declare no 415).
  if (HAS_BODY.has(operation.kind) && !isTemplate(operation) && !JSON_BODY.test(request.headers.get("content-type") ?? "")) {
    return gatewayProblem(415, "UNSUPPORTED_MEDIA_TYPE");
  }
  if (!HAS_BODY.has(operation.kind)) headers.delete("content-type");
  if (NEEDS_KEY.has(operation.kind)) {
    const key = request.headers.get("idempotency-key");
    if (key === null || !IDEMPOTENCY_KEY.test(key)) return gatewayProblem(400, "VALIDATION_FAILED");
    headers.set("idempotency-key", key);
  }
  if (TAKES_IF_MATCH.has(operation.kind)) {
    const tag = request.headers.get("if-match");
    if (tag !== null && STRONG_ETAG.test(tag)) headers.set("if-match", tag);
  }
  // ADR-022: the template precondition is forwarded for publishTemplate only (never through the shared header list), as a
  // single strong tag like If-Match; anything else is dropped and the API answers 428.
  if (operation.kind === "templates.publish") {
    const tag = request.headers.get("x-template-if-match");
    if (tag !== null && STRONG_ETAG.test(tag)) headers.set("x-template-if-match", tag);
  }

  if (isTemplate(operation)) return forwardTemplate(request, operation, headers, origin, send, templateDeadlines);

  let body: Uint8Array<ArrayBuffer> | undefined;
  if (HAS_BODY.has(operation.kind)) {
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
      method: METHOD[operation.kind],
      headers,
      body,
      redirect: "manual",
      cache: "no-store",
      signal: AbortSignal.timeout(UPSTREAM_TIMEOUT_MS),
    });
  } catch {
    // Unreachable, timed out or reset: whether a mutation was applied is unknown. Never retried here.
    return gatewayProblem(503, "SERVICE_UNAVAILABLE");
  }

  return new Response(upstream.body, { status: upstream.status, headers: workspaceResponseHeaders(upstream.headers, operation) });
}

/**
 * One Templates operation (templateTransport.ts): streamed request body with the browser's declared length, the API's
 * deadlines, cancellation, a streamed response with back-pressure, and at most one gated read per session in flight.
 * Every timer, listener, reader and the session place are released on every path (`finish`). Never retried.
 */
async function forwardTemplate(
  request: Request,
  operation: Extract<WorkspaceOperation, { kind: TemplateKind }>,
  headers: Headers,
  origin: string,
  send: typeof fetch,
  deadlines: TemplateDeadlines,
): Promise<Response> {
  const gated = GATED_READ.has(operation.kind);
  // A cross-site page could otherwise open a gated read as a top-level navigation with the Lax session cookie and hold
  // the victim's single place (security review m-1). The portal's own client always reads same-origin with fetch.
  if (gated && crossSiteOrNavigation(request.headers)) return gatewayProblem(404, "NOT_FOUND");

  let body: ReadableStream<Uint8Array> | undefined;
  const upload: { outcome: UploadOutcome; bytes?: number } = { outcome: "complete" };
  let declaredBytes: number | null = null;
  if (HAS_BODY.has(operation.kind) && request.body !== null) {
    const declared = declaredLength(request.headers);
    if (declared === "invalid") return gatewayProblem(400, "VALIDATION_FAILED");
    if (declared !== null && declared > TEMPLATE_FIELDS_BODY_MAX && FIELD_LIST_BODY.has(operation.kind)) return gatewayProblem(413, "PAYLOAD_TOO_LARGE");
    // The declared length is forwarded so the API reserves R(Content-Length), not its unknown-length maximum (security
    // review M-1). undici then sends exactly that many bytes or fails the request; a mismatch never becomes a complete
    // body upstream. A metadata body above the cap is sent without a length and the API answers 400 TOO_LONG itself.
    if (declared !== null && declared <= TEMPLATE_FIELDS_BODY_MAX) {
      headers.set("content-length", String(declared));
      declaredBytes = declared;
    }
    upload.outcome = "pending";
  }

  let gatedKey: string | null = null;
  if (gated) {
    gatedKey = await sessionKey(request.headers);
    if (gatedKey !== null && !acquireGatedRead(gatedKey)) return busyProblem();
  }

  const abort = new AbortController();
  let clearPhase = () => {};
  let released = false;
  const finish = () => {
    if (released) return;
    released = true;
    clearPhase();
    request.signal?.removeEventListener("abort", onClientGone);
    abort.signal.removeEventListener("abort", finish);
    if (gatedKey !== null) releaseGatedRead(gatedKey);
  };
  const onClientGone = () => abort.abort(new Error("client gone"));
  request.signal?.addEventListener("abort", onClientGone, { once: true });
  // Any abort (deadline, client gone) releases everything at once, even if nobody reads the body again (review m-3).
  abort.signal.addEventListener("abort", finish, { once: true });
  const phase = (ms: number) => {
    if (released) return;
    clearPhase();
    clearPhase = deadline(abort, ms);
  };
  let headersArrived = false;
  if (upload.outcome === "pending") {
    body = limitedStream(request.body!, TEMPLATE_FIELDS_BODY_MAX, upload, () => {
      if (!headersArrived) phase(deadlines.preHeaderMs);
    });
    phase(deadlines.uploadMs);
  } else {
    phase(deadlines.preHeaderMs);
  }

  let upstream: Response;
  try {
    upstream = await send(new URL(upstreamPath(operation), origin), {
      method: METHOD[operation.kind],
      headers,
      body,
      redirect: "manual",
      cache: "no-store",
      signal: abort.signal,
      ...(body !== undefined ? { duplex: "half" } : {}),
    } as RequestInit);
  } catch (error) {
    finish();
    await body?.cancel().catch(() => {});
    if (upload.outcome === "tooLarge") return gatewayProblem(413, "PAYLOAD_TOO_LARGE");
    if (upload.outcome === "clientFailed") return gatewayProblem(400, "VALIDATION_FAILED");
    // A length mismatch is definite only when fewer bytes than declared were sent: the API never had a complete body. With
    // at least the declared length sent, the API may have processed it: unknown outcome (security confirmation N-1).
    if ((error as { cause?: { code?: string } })?.cause?.code === "UND_ERR_REQ_CONTENT_LENGTH_MISMATCH" && declaredBytes !== null && (upload.bytes ?? 0) < declaredBytes) {
      return gatewayProblem(400, "VALIDATION_FAILED");
    }
    // Unreachable, timed out or reset: whether a mutation was applied is unknown. Never retried here.
    return gatewayProblem(503, "SERVICE_UNAVAILABLE");
  }
  headersArrived = true;

  const responseHeaders = workspaceResponseHeaders(upstream.headers, operation);
  if (upstream.body === null || upstream.status === 204) {
    finish();
    return new Response(null, { status: upstream.status, headers: responseHeaders });
  }
  phase(deadlines.responseMs);
  return new Response(forwardedBody(upstream.body, finish), { status: upstream.status, headers: responseHeaders });
}
