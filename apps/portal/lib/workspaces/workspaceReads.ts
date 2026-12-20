import { BUSINESS_COOKIE, parseApiOrigin } from "../api/identityGateway.ts";
import type { MembershipRole } from "../guards/types.ts";

/*
 * Server-side reads of the W01 Workspaces API for pages, layouts and the business guard (W01 design §10.2). Like the
 * session check: only the business session cookie and the edge's client headers (X-Forwarded-For, X-Forwarded-Proto,
 * Accept-Language, so each user keeps their own rate-limit partition) are sent; no cache, no retry, a short timeout.
 * The API decides from the caller's current membership; a workspace id here is only a selector. Any answer that is not
 * understood is "unavailable", never "none": a failed read must not look like "no workspaces".
 */
export type WorkspaceRead<T> = { status: "ok"; value: T } | { status: "none" } | { status: "signedOut" } | { status: "unavailable" };

export interface DirectoryEntry {
  id: string;
  name: string;
  status: "active" | "suspended" | "deletion_pending" | "deleted";
  role: MembershipRole;
  locale: "tr" | "en";
}

export interface DirectoryPage {
  items: DirectoryEntry[];
  nextCursor: string | null;
}

export interface WorkspaceDetail {
  id: string;
  name: string;
  role: MembershipRole;
  locale: "tr" | "en";
  /** IANA time zone of the workspace (display of instants; B01-T03 trial end). */
  timeZone: string;
}

const COOKIE_VALUE = /^[A-Za-z0-9_-]{1,4096}$/;
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const ROLES: readonly string[] = ["owner", "admin", "member", "viewer"];
const STATUSES: readonly string[] = ["active", "suspended", "deletion_pending", "deleted"];
const TIMEOUT_MS = 5_000;
const TIME_ZONE = /^[A-Za-z0-9_+\/-]{1,64}$/;

export interface ReadContext {
  cookieValue: string | undefined;
  incoming: Headers;
  apiOrigin: string | undefined;
  send?: typeof fetch;
}

export async function getJson(path: string, { cookieValue, incoming, apiOrigin, send = fetch }: ReadContext): Promise<WorkspaceRead<unknown>> {
  if (cookieValue === undefined || cookieValue === "" || !COOKIE_VALUE.test(cookieValue)) return { status: "signedOut" };
  const origin = parseApiOrigin(apiOrigin);
  if (origin === null) return { status: "unavailable" };
  const headers = new Headers({ cookie: `${BUSINESS_COOKIE}=${cookieValue}`, accept: "application/json" });
  for (const name of ["x-forwarded-for", "x-forwarded-proto", "accept-language"]) {
    const value = incoming.get(name);
    if (value !== null) headers.set(name, value);
  }

  let response: Response;
  try {
    response = await send(new URL(path, origin), { headers, redirect: "manual", cache: "no-store", signal: AbortSignal.timeout(TIMEOUT_MS) });
  } catch {
    return { status: "unavailable" };
  }

  if (response.status === 401) return { status: "signedOut" };
  if (response.status === 404) return { status: "none" };
  if (response.status !== 200) return { status: "unavailable" };
  try {
    return { status: "ok", value: (await response.json()) as unknown };
  } catch {
    return { status: "unavailable" };
  }
}

function isEntry(value: unknown): value is DirectoryEntry {
  const e = value as Partial<DirectoryEntry> | null;
  return (
    typeof e === "object" && e !== null && typeof e.id === "string" && UUID.test(e.id) && typeof e.name === "string" && e.name.length > 0
    && typeof e.role === "string" && ROLES.includes(e.role) && typeof e.status === "string" && STATUSES.includes(e.status)
    && (e.locale === "tr" || e.locale === "en")
  );
}

/** One page of the caller's directory (GET /api/v1/workspaces). */
export async function readDirectory(context: ReadContext, page: { cursor?: string; limit?: number } = {}): Promise<WorkspaceRead<DirectoryPage>> {
  const query = new URLSearchParams();
  if (page.limit !== undefined) query.set("limit", String(page.limit));
  if (page.cursor !== undefined) query.set("cursor", page.cursor);
  const read = await getJson(`/api/v1/workspaces${query.size > 0 ? `?${query}` : ""}`, context);
  if (read.status !== "ok") return read.status === "none" ? { status: "unavailable" } : read;
  const body = read.value as { items?: unknown; nextCursor?: unknown };
  if (!Array.isArray(body.items) || !body.items.every(isEntry) || !(body.nextCursor === null || typeof body.nextCursor === "string")) {
    return { status: "unavailable" };
  }

  return { status: "ok", value: { items: body.items, nextCursor: body.nextCursor } };
}

/** The workspace and the caller's role in it (GET /api/v1/workspaces/{id}); `none` for unknown and non-member alike. */
export async function readWorkspace(context: ReadContext, workspaceId: string): Promise<WorkspaceRead<WorkspaceDetail>> {
  if (!UUID.test(workspaceId)) return { status: "none" };
  const read = await getJson(`/api/v1/workspaces/${workspaceId.toLowerCase()}`, context);
  if (read.status !== "ok") return read;
  const body = read.value as Partial<WorkspaceDetail> & { status?: unknown };
  return typeof body.id === "string" && body.id.toLowerCase() === workspaceId.toLowerCase() && typeof body.name === "string"
    && typeof body.role === "string" && ROLES.includes(body.role) && (body.locale === "tr" || body.locale === "en") && body.status === "active"
    && typeof body.timeZone === "string" && TIME_ZONE.test(body.timeZone)
    ? { status: "ok", value: { id: body.id, name: body.name, role: body.role, locale: body.locale, timeZone: body.timeZone } }
    : { status: "unavailable" };
}
