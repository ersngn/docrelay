import { AUDIT_ACTOR_TYPES, AUDIT_OUTCOMES, isAuditActionCode, type AuditActorType, type AuditOutcome } from "./catalog.ts";

/*
 * BUS-14 activity list state and rules (U01-T02; design §5.5, §5.7). Pure functions, so every rule is unit-tested:
 *  - every query (filter set or refresh) gets a new generation; an answer for an older generation is dropped;
 *  - a new query starts from the first page (the cursor is bound to the filters that produced it, RD-4);
 *  - pages are merged by entry id. The list is not a snapshot: late rows with an older time may appear on later pages
 *    (design §5.5 "Ordering is not a snapshot"); an entry is never shown twice;
 *  - the date filter is entered as calendar days in the workspace time zone. `from` is the start of the first day and `to`
 *    the start of the day after the last one, both as UTC instants (architect m14); the API's `to` is exclusive;
 *  - the actor is "You" only when the row's actor id is the signed-in user's id; otherwise a neutral label by actor type
 *    (OD-U01-11: never imply current membership).
 */
export const PAGE_SIZE = 25;

export interface ActivityEntry {
  id: string;
  actorType: AuditActorType;
  actorId: string | null;
  action: string;
  resourceType: string;
  resourceId: string | null;
  occurredAt: string;
  outcome: AuditOutcome;
  reasonCode?: string;
  correlationId: string;
}

/** The applied filters. Empty strings mean "no filter"; days are `YYYY-MM-DD` in the workspace time zone. */
export interface ActivityFilter {
  action: string;
  fromDay: string;
  toDay: string;
}

export const NO_FILTER: ActivityFilter = { action: "", fromDay: "", toDay: "" };

export type ActivityStatus = "loading" | "ready" | "loadingMore" | "failed" | "failedMore" | "forbidden";

export interface ActivityState {
  generation: number;
  filter: ActivityFilter;
  items: ActivityEntry[];
  nextCursor: string | null;
  status: ActivityStatus;
  /** After a refused cursor ("Show more" answered INVALID_CURSOR) a retry starts the query again from the first page. */
  restart: boolean;
}

export function initialActivity(filter: ActivityFilter = NO_FILTER): ActivityState {
  return { generation: 1, filter, items: [], nextCursor: null, status: "loading", restart: false };
}

export function startQuery(state: ActivityState, filter: ActivityFilter, generation: number = state.generation + 1): ActivityState {
  return { generation, filter, items: [], nextCursor: null, status: "loading", restart: false };
}

export function startMore(state: ActivityState): ActivityState {
  return state.nextCursor === null || state.status === "loadingMore" ? state : { ...state, status: "loadingMore" };
}

export function mergeById(existing: readonly ActivityEntry[], incoming: readonly ActivityEntry[]): ActivityEntry[] {
  const order = new Map<string, ActivityEntry>();
  for (const entry of existing) order.set(entry.id, entry);
  for (const entry of incoming) if (!order.has(entry.id)) order.set(entry.id, entry);
  return [...order.values()];
}

export function acceptPage(state: ActivityState, generation: number, page: { items: readonly ActivityEntry[]; nextCursor: string | null }, append: boolean): ActivityState {
  if (generation !== state.generation) return state;
  return { ...state, items: mergeById(append ? state.items : [], page.items), nextCursor: page.nextCursor, status: "ready", restart: false };
}

export type ActivityFailureKind = "forbidden" | "notFound" | "invalidCursor" | "other";

/**
 * A failed page. 403 and 404 fail closed for the first page and for every later page alike (U01-T02-R1): the API answers
 * 404 when workspace access is lost, and the gateway's 404 for a refused shape cannot be told apart from it, so the loaded
 * entries and the cursor are dropped and the no-access state is shown. Any other failure keeps what was shown and offers a
 * retry; a refused cursor makes that retry restart the query from the first page.
 */
export function acceptFailure(state: ActivityState, generation: number, append: boolean, kind: ActivityFailureKind = "other"): ActivityState {
  if (generation !== state.generation) return state;
  if (kind === "forbidden" || kind === "notFound") return { ...state, items: [], nextCursor: null, status: "forbidden", restart: false };
  return { ...state, status: append ? "failedMore" : "failed", restart: append && kind === "invalidCursor" };
}

export function isFiltered(filter: ActivityFilter): boolean {
  return filter.action !== "" || filter.fromDay !== "" || filter.toDay !== "";
}

// ---------------------------------------------------------------- calendar days in a time zone

const DAY = /^(\d{4})-(\d{2})-(\d{2})$/;
const MINUTE_MS = 60_000;
const SEARCH_MINUTES = 6 * 60;

/** A calendar day `YYYY-MM-DD` (years 1970–9999), or null. */
export function parseDay(value: string): { y: number; m: number; d: number } | null {
  const match = DAY.exec(value);
  if (!match) return null;
  const [y, m, d] = [Number(match[1]), Number(match[2]), Number(match[3])];
  const date = new Date(Date.UTC(y, m - 1, d));
  if (y < 1970 || date.getUTCFullYear() !== y || date.getUTCMonth() !== m - 1 || date.getUTCDate() !== d) return null;
  return { y, m, d };
}

const partsFormatters = new Map<string, Intl.DateTimeFormat>();

function wallClock(instant: number, timeZone: string): { y: number; m: number; d: number; h: number; mi: number; s: number } {
  let format = partsFormatters.get(timeZone);
  if (format === undefined) {
    format = new Intl.DateTimeFormat("en-US", {
      timeZone, hourCycle: "h23", year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", second: "2-digit",
    });
    partsFormatters.set(timeZone, format);
  }
  const parts = Object.fromEntries(format.formatToParts(new Date(instant)).map((part) => [part.type, part.value]));
  return { y: Number(parts.year), m: Number(parts.month), d: Number(parts.day), h: Number(parts.hour), mi: Number(parts.minute), s: Number(parts.second) };
}

/** The calendar day of an instant in a time zone, as `YYYY-MM-DD`. */
export function dayOf(instant: number, timeZone: string): string {
  const { y, m, d } = wallClock(instant, timeZone);
  return `${String(y).padStart(4, "0")}-${String(m).padStart(2, "0")}-${String(d).padStart(2, "0")}`;
}

/** The zone's offset from UTC at an instant, in milliseconds (wall clock minus UTC). */
function offsetAt(instant: number, timeZone: string): number {
  const w = wallClock(instant, timeZone);
  return Date.UTC(w.y, w.m - 1, w.d, w.h, w.mi, w.s) - Math.floor(instant / 1000) * 1000;
}

/**
 * The first instant of a calendar day in a time zone (a UTC epoch in milliseconds). Usually local midnight; where a
 * daylight-saving change skips midnight it is the first wall-clock time that exists, and where midnight occurs twice it is
 * the earlier one. Throws RangeError for an invalid day or an unknown time zone.
 */
export function startOfDay(day: string, timeZone: string): number {
  const parsed = parseDay(day);
  if (parsed === null) throw new RangeError("Expected a YYYY-MM-DD day");
  const guess = Date.UTC(parsed.y, parsed.m - 1, parsed.d);
  let candidate = guess - offsetAt(guess, timeZone);
  candidate = guess - offsetAt(candidate, timeZone);
  // The first minute whose local day is `day`, searched within six hours of the estimate (day strings compare as dates).
  const within = dayOf(candidate, timeZone) >= day;
  const base = within ? candidate - SEARCH_MINUTES * MINUTE_MS : candidate;
  let [low, high] = [0, SEARCH_MINUTES];
  if (!within && dayOf(base + high * MINUTE_MS, timeZone) < day) throw new RangeError("Day start not found");
  while (low < high) {
    const middle = Math.floor((low + high) / 2);
    if (dayOf(base + middle * MINUTE_MS, timeZone) >= day) high = middle;
    else low = middle + 1;
  }
  return base + low * MINUTE_MS;
}

/** The calendar day after `day`. */
export function nextDay(day: string): string {
  const parsed = parseDay(day);
  if (parsed === null) throw new RangeError("Expected a YYYY-MM-DD day");
  return new Date(Date.UTC(parsed.y, parsed.m - 1, parsed.d + 1)).toISOString().slice(0, 10);
}

export type FilterProblem = { field: "fromDay" | "toDay"; kind: "invalidDate" | "invalidRange" };

/** Client-side checks before any request: valid days and `from` on or before `to` (the API would answer 400). */
export function filterProblem(filter: ActivityFilter): FilterProblem | null {
  // Up to 9998, so the day after the last one (the exclusive `to`) still has four digits and listQuery never throws.
  const usable = (day: string) => (parseDay(day)?.y ?? Number.POSITIVE_INFINITY) <= 9998;
  if (filter.fromDay !== "" && !usable(filter.fromDay)) return { field: "fromDay", kind: "invalidDate" };
  if (filter.toDay !== "" && !usable(filter.toDay)) return { field: "toDay", kind: "invalidDate" };
  if (filter.fromDay !== "" && filter.toDay !== "" && filter.fromDay > filter.toDay) return { field: "toDay", kind: "invalidRange" };
  return null;
}

export interface ActivityQuery {
  limit: number;
  cursor?: string;
  action?: string;
  from?: string;
  to?: string;
}

/** The ListActivity query for a page. `collectionId` (K01) and `resourceId` are never sent by this page. */
export function listQuery(filter: ActivityFilter, cursor: string | null, timeZone: string): ActivityQuery {
  const query: ActivityQuery = { limit: PAGE_SIZE };
  if (cursor !== null) query.cursor = cursor;
  if (filter.action !== "" && isAuditActionCode(filter.action)) query.action = filter.action;
  if (filter.fromDay !== "") query.from = new Date(startOfDay(filter.fromDay, timeZone)).toISOString();
  if (filter.toDay !== "") query.to = new Date(startOfDay(nextDay(filter.toDay), timeZone)).toISOString();
  return query;
}

// ---------------------------------------------------------------- presentation rules

/** "you" only for the signed-in user's own entries; otherwise the actor type (no membership claim, OD-U01-11). */
export function actorLabelKey(entry: Pick<ActivityEntry, "actorId" | "actorType">, currentUserId: string): "you" | AuditActorType {
  // Only a business user can be the signed-in business user: other identity planes never become "You".
  const own = entry.actorType === "user" && entry.actorId !== null && entry.actorId.toLowerCase() === currentUserId.toLowerCase();
  return own ? "you" : entry.actorType;
}

/** The first eight characters of an opaque id, for display; the full id is always available next to it. */
export function shortId(id: string): string {
  return id.slice(0, 8);
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const INSTANT = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d{1,9})?)?(Z|[+-]\d{2}:\d{2})$/;
const CODE = /^[a-z][a-z0-9_-]*(?:\.[a-z][a-z0-9_-]*)*$/;

/** A well-formed `AuditView` (anything else makes the page answer "could not be loaded"). */
export function isActivityEntry(value: unknown): value is ActivityEntry {
  const e = value as Partial<ActivityEntry> | null;
  return typeof e === "object" && e !== null
    && typeof e.id === "string" && UUID.test(e.id)
    && typeof e.actorType === "string" && (AUDIT_ACTOR_TYPES as readonly string[]).includes(e.actorType)
    && (e.actorId === null || (typeof e.actorId === "string" && UUID.test(e.actorId)))
    && typeof e.action === "string" && CODE.test(e.action)
    && typeof e.resourceType === "string" && CODE.test(e.resourceType)
    && (e.resourceId === null || (typeof e.resourceId === "string" && UUID.test(e.resourceId)))
    && typeof e.occurredAt === "string" && INSTANT.test(e.occurredAt) && !Number.isNaN(Date.parse(e.occurredAt))
    && typeof e.outcome === "string" && (AUDIT_OUTCOMES as readonly string[]).includes(e.outcome)
    && (e.reasonCode === undefined || (typeof e.reasonCode === "string" && CODE.test(e.reasonCode)))
    && typeof e.correlationId === "string" && UUID.test(e.correlationId);
}

/** BUS-14 is for Owner and Admin until K01 (OD-U01-2). Presentation only: the API answers Member and Viewer 403. */
export function canViewActivity(role: "owner" | "admin" | "member" | "viewer"): boolean {
  return role === "owner" || role === "admin";
}
