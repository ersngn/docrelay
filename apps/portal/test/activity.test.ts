// U01-T02 BUS-14 activity page (design U01 §5.5, §5.7; test matrix UI-1..3, CAT-1 portal half). Pure functions, the gateway
// allow-list and the browser client with a recording fetch. Synthetic identifiers only.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";

import { createActivityApi } from "../lib/activity/activityApi.ts";
import {
  acceptFailure, acceptPage, actorLabelKey, canViewActivity, dayOf, filterProblem, initialActivity, isActivityEntry, listQuery, mergeById,
  nextDay, NO_FILTER, shortId, startMore, startOfDay, startQuery, type ActivityEntry,
} from "../lib/activity/activityLog.ts";
import { AUDIT_ACTION_CODES, AUDIT_ACTIONS, AUDIT_ACTOR_TYPES, AUDIT_OUTCOMES, AUDIT_RESOURCE_TYPES } from "../lib/activity/catalog.ts";
import { forwardWorkspacesRequest, workspaceOperation } from "../lib/api/workspacesGateway.ts";
import { activity } from "../lib/i18n/messages/activity.ts";

const API = "https://api.docrelay.test";
const W = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b";
const ME = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4b01";
const OTHER = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4b02";
const SESSION = "CfDJ8_session-value";

const entry = (overrides: Partial<ActivityEntry> = {}): ActivityEntry => ({
  id: "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4c01",
  actorType: "user",
  actorId: ME,
  action: "workspace.updated",
  resourceType: "workspace",
  resourceId: W,
  occurredAt: "2026-12-21T10:15:30.123456Z",
  outcome: "success",
  correlationId: "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4d01",
  ...overrides,
});

function recorder(answer: () => Response | Promise<Response>) {
  const sent: { url: string; init: RequestInit }[] = [];
  const send = (async (input: RequestInfo | URL, init?: RequestInit) => {
    sent.push({ url: input instanceof Request ? input.url : String(input), init: init ?? {} });
    return answer();
  }) as typeof fetch;
  return { send, sent };
}

const json = (status: number, body: unknown) => new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });
const q = (query = "") => new URLSearchParams(query);

// ---------- CAT-1 (portal half) / §5.8 label coverage: the portal catalog equals the server's AuditCatalog ----------

const serverCatalog = readFileSync(new URL("../../../src/Modules/Audit/DocRelay.Audit.Domain/AuditCatalog.cs", import.meta.url), "utf8");

test("every AuditCatalog action is in the portal catalog with the same resource type, and nothing else is", () => {
  const pairs = [...serverCatalog.matchAll(/\("([a-z][a-z0-9_.]*)", "([a-z][a-z0-9_-]*)"\)/g)].map((m) => [m[1]!, m[2]!] as const);
  assert.equal(pairs.length, 14, "the server catalog's (action, resource type) list was not found as expected");
  assert.deepEqual(Object.entries(AUDIT_ACTIONS).sort(), [...pairs].sort());
  assert.deepEqual([...new Set(pairs.map(([, resource]) => resource))].sort(), [...AUDIT_RESOURCE_TYPES].sort());
});

test("the outcomes and actor types match the server's constants", () => {
  const constants = (type: string) => {
    const body = new RegExp(`public static class ${type}\\s*\\{([\\s\\S]*?)\\n\\}`).exec(serverCatalog)?.[1] ?? "";
    return [...body.matchAll(/public const string \w+ = "([^"]+)";/g)].map((m) => m[1]!);
  };
  assert.deepEqual(constants("AuditOutcomes").sort(), [...AUDIT_OUTCOMES].sort());
  const actorTypes = constants("AuditActorTypes");
  assert.ok(actorTypes.length > 0 && actorTypes.every((type) => (AUDIT_ACTOR_TYPES as readonly string[]).includes(type)));
});

test("every action, resource type, actor type and outcome has a TR and an EN label; the copy never claims membership (OD-U01-11)", () => {
  for (const locale of ["tr", "en"] as const) {
    const t = activity[locale];
    for (const code of AUDIT_ACTION_CODES) assert.ok(t.actions[code]?.length, `${locale} ${code}`);
    for (const type of AUDIT_RESOURCE_TYPES) assert.ok(t.resource.types[type]?.length, `${locale} ${type}`);
    for (const type of AUDIT_ACTOR_TYPES) assert.ok(t.actor.types[type]?.length, `${locale} ${type}`);
    for (const outcome of AUDIT_OUTCOMES) assert.ok(t.outcomes[outcome]?.length, `${locale} ${outcome}`);
    const all = JSON.stringify(t).toLowerCase();
    for (const word of ["member", "teammate", "üye", "ekip arkadaş"]) assert.ok(!all.includes(word), `${locale} mentions "${word}"`);
  }
});

// ---------- roles (presentation only) ----------

test("only Owner and Admin may open the page", () => {
  assert.deepEqual((["owner", "admin", "member", "viewer"] as const).map(canViewActivity), [true, true, false, false]);
});

// ---------- UI-3 date filter: calendar days in the workspace time zone become UTC instants ----------

test("a day starts at local midnight in the workspace zone and the range end is the start of the next day", () => {
  assert.equal(new Date(startOfDay("2026-12-01", "Europe/Istanbul")).toISOString(), "2026-11-30T21:00:00.000Z");
  assert.equal(new Date(startOfDay("2026-12-01", "UTC")).toISOString(), "2026-12-01T00:00:00.000Z");
  assert.equal(new Date(startOfDay("2026-12-01", "Asia/Kolkata")).toISOString(), "2026-11-30T18:30:00.000Z");
  // New York: the day daylight-saving time starts (23 hours) and the day after.
  assert.equal(new Date(startOfDay("2026-03-08", "America/New_York")).toISOString(), "2026-03-08T05:00:00.000Z");
  assert.equal(new Date(startOfDay("2026-03-09", "America/New_York")).toISOString(), "2026-03-09T04:00:00.000Z");
  assert.equal(nextDay("2026-12-31"), "2027-01-01");
  assert.equal(nextDay("2028-02-28"), "2028-02-29");
  assert.throws(() => startOfDay("2026-02-30", "UTC"), RangeError);
  assert.throws(() => startOfDay("2026-12-01", "Not/A_Zone"), RangeError);
});

test("in zones whose clocks change at midnight the day starts at its first existing instant", () => {
  for (const zone of ["America/Santiago", "America/Havana", "America/Asuncion", "Asia/Beirut", "Europe/Istanbul", "America/New_York", "Pacific/Chatham"]) {
    for (let day = "2026-01-01"; day <= "2026-12-31"; day = nextDay(day)) {
      const start = startOfDay(day, zone);
      assert.equal(dayOf(start, zone), day, `${zone} ${day}`);
      assert.ok(dayOf(start - 60_000, zone) < day, `${zone} ${day}: an earlier minute is already that day`);
    }
  }
});

test("the list query carries only the documented filters; never collectionId or resourceId", () => {
  assert.deepEqual(listQuery(NO_FILTER, null, "Europe/Istanbul"), { limit: 25 });
  assert.deepEqual(listQuery({ action: "contact.archived", fromDay: "2026-12-01", toDay: "2026-12-01" }, "c-1", "Europe/Istanbul"), {
    limit: 25, cursor: "c-1", action: "contact.archived", from: "2026-11-30T21:00:00.000Z", to: "2026-12-01T21:00:00.000Z",
  });
  assert.deepEqual(listQuery({ action: "", fromDay: "", toDay: "2026-12-01" }, null, "UTC"), { limit: 25, to: "2026-12-02T00:00:00.000Z" });
  assert.deepEqual(listQuery({ action: "not.allow_listed", fromDay: "", toDay: "" }, null, "UTC"), { limit: 25 });
});

test("invalid days and a start after the end are refused before any request", () => {
  assert.equal(filterProblem(NO_FILTER), null);
  assert.equal(filterProblem({ action: "", fromDay: "2026-12-01", toDay: "2026-12-01" }), null, "one day is a valid range");
  assert.deepEqual(filterProblem({ action: "", fromDay: "2026-12-02", toDay: "2026-12-01" }), { field: "toDay", kind: "invalidRange" });
  assert.deepEqual(filterProblem({ action: "", fromDay: "2026-13-01", toDay: "" }), { field: "fromDay", kind: "invalidDate" });
  assert.deepEqual(filterProblem({ action: "", fromDay: "", toDay: "1969-12-31" }), { field: "toDay", kind: "invalidDate" });
  // The day after the last accepted day still has four digits, so listQuery never throws for an accepted filter (review m5).
  assert.deepEqual(filterProblem({ action: "", fromDay: "", toDay: "9999-12-31" }), { field: "toDay", kind: "invalidDate" });
  assert.equal(listQuery({ action: "", fromDay: "", toDay: "9998-12-31" }, null, "UTC").to, "9999-01-01T00:00:00.000Z");
});

// ---------- OD-U01-11 actor labels ----------

test("the actor is 'you' only for the signed-in user's own entries; anyone else is a neutral type label", () => {
  assert.equal(actorLabelKey(entry(), ME), "you");
  assert.equal(actorLabelKey(entry({ actorId: ME.toUpperCase() }), ME), "you");
  assert.equal(actorLabelKey(entry({ actorId: OTHER }), ME), "user");
  assert.equal(actorLabelKey(entry({ actorType: "system", actorId: null }), ME), "system");
  assert.equal(actorLabelKey(entry({ actorType: "recipient", actorId: OTHER }), ME), "recipient");
  // Another identity plane with the same id value is never "You" (security review N-1).
  assert.equal(actorLabelKey(entry({ actorType: "recipient", actorId: ME }), ME), "recipient");
  assert.equal(actorLabelKey(entry({ actorType: "platform_admin", actorId: ME }), ME), "platform_admin");
  assert.equal(shortId(OTHER), "0193a1b2");
});

// ---------- list state ----------

test("an answer for an older query is dropped; pages merge by id without duplicates; a new query starts from the first page", () => {
  let state = initialActivity();
  const first = state.generation;
  state = startQuery(state, { action: "workspace.created", fromDay: "", toDay: "" });
  assert.equal(acceptPage(state, first, { items: [entry()], nextCursor: "x" }, false), state, "stale answer ignored");
  state = acceptPage(state, state.generation, { items: [entry()], nextCursor: "next" }, false);
  assert.equal(state.status, "ready");
  state = startMore(state);
  assert.equal(state.status, "loadingMore");
  assert.equal(startMore(state), state, "no second concurrent page");
  state = acceptPage(state, state.generation, { items: [entry(), entry({ id: "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4c02" })], nextCursor: null }, true);
  assert.deepEqual(state.items.map((e) => e.id.slice(-2)), ["01", "02"]);
  assert.equal(state.nextCursor, null);
  assert.equal(mergeById([entry()], [entry({ outcome: "failure" })])[0]!.outcome, "success", "the first copy of an immutable entry stays");
  assert.deepEqual([acceptFailure(state, state.generation, true).status, acceptFailure(state, state.generation, true).restart], ["failedMore", false]);
  // A transient failure of a later page keeps what was shown and offers a retry.
  const transient = acceptFailure(state, state.generation, true);
  assert.deepEqual([transient.items.length, transient.status], [2, "failedMore"]);
  // 403 and 404 fail closed for the first and for later pages alike: entries and cursor are dropped (U01-T02-R1).
  for (const kind of ["forbidden", "notFound"] as const) {
    for (const append of [false, true]) {
      const refused = acceptFailure({ ...state, nextCursor: "p2" }, state.generation, append, kind);
      assert.deepEqual([refused.status, refused.items, refused.nextCursor, refused.restart], ["forbidden", [], null, false], `${kind} append=${append}`);
    }
  }
  // A refused cursor: the retry restarts the query from the first page (review m1).
  const badCursor = acceptFailure(state, state.generation, true, "invalidCursor");
  assert.deepEqual([badCursor.status, badCursor.restart, badCursor.items.length], ["failedMore", true, 2]);
  assert.equal(startQuery(badCursor, NO_FILTER).restart, false);
  assert.equal(acceptFailure(state, state.generation - 1, false).status, "ready");
});

test("a 404 while paging after a successful first page hides every entry shown before (U01-T02-R1)", () => {
  let state = initialActivity();
  state = acceptPage(state, state.generation, { items: [entry()], nextCursor: "p2" }, false);
  assert.deepEqual([state.status, state.items.length], ["ready", 1]);
  state = startMore(state);
  state = acceptFailure(state, state.generation, true, "notFound");
  assert.equal(state.status, "forbidden");
  assert.deepEqual(state.items, [], "no earlier audit entry stays");
  assert.equal(state.nextCursor, null, "no cursor to page on with");
  assert.equal(startMore(state), state, "nothing more can be requested");
});

test("only well-formed AuditView rows are accepted", () => {
  assert.ok(isActivityEntry(entry()));
  assert.ok(isActivityEntry(entry({ actorId: null, resourceId: null, reasonCode: "quota_exceeded", outcome: "denied" })));
  for (const bad of [
    { outcome: "Success" }, { actorType: "member" }, { correlationId: "not-a-uuid" }, { occurredAt: "2026-12-21 10:15" }, { actorId: "x" },
    { action: "Workspace.Updated" }, { reasonCode: "" },
  ]) {
    assert.ok(!isActivityEntry({ ...entry(), ...bad }), JSON.stringify(bad));
  }
  const missing: Partial<ActivityEntry> = entry();
  delete missing.correlationId;
  assert.ok(!isActivityEntry(missing));
});

// ---------- gateway allow-list (only GET /workspaces/{id}/activity with its documented query) ----------

test("the gateway accepts ListActivity with its documented parameters only", () => {
  const query = "limit=25&cursor=abc_-1&action=contact.archived&from=2026-11-30T21%3A00%3A00.000Z&to=2026-12-01T21%3A00%3A00%2B03%3A00";
  assert.deepEqual(workspaceOperation("GET", [W.toUpperCase(), "activity"], q(query)), { kind: "activity.list", workspaceId: W, query: q(query).toString() });
  assert.deepEqual(workspaceOperation("get", [W, "activity"], q()), { kind: "activity.list", workspaceId: W, query: "" });
  for (const refused of [
    "collectionId=0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b", `resourceId=${W}`, "limit=0", "limit=101", "action=Contact.Archived", "action=contact",
    "from=2026-12-01", "to=2026-12-01T00:00:00", "limit=25&limit=25", "unknown=1", `action=a.${"b".repeat(99)}`,
  ]) {
    assert.equal(workspaceOperation("GET", [W, "activity"], q(refused)), null, refused);
  }
  for (const method of ["POST", "PUT", "PATCH", "DELETE"]) assert.equal(workspaceOperation(method, [W, "activity"], q()), null, method);
  assert.equal(workspaceOperation("GET", [W, "activity", "x"], q()), null);
  assert.equal(workspaceOperation("GET", ["not-a-uuid", "activity"], q()), null);
});

test("the gateway forwards ListActivity as one GET without a body and answers no-store", async () => {
  const { send, sent } = recorder(() => json(200, { items: [], nextCursor: null }));
  const path = `${W}/activity`;
  const request = new Request(`https://portal.docrelay.test/api/v1/workspaces/${path}?limit=25&action=workspace.created`, {
    headers: { cookie: `__Host-dr-business=${SESSION}; tracking=1`, "content-type": "application/json" },
  });
  const response = await forwardWorkspacesRequest(request, path.split("/"), { apiOrigin: API, fetch: send });
  assert.equal(response.status, 200);
  assert.equal(sent.length, 1);
  assert.equal(sent[0]!.url, `${API}/api/v1/workspaces/${W}/activity?limit=25&action=workspace.created`);
  assert.equal(sent[0]!.init.method, "GET");
  assert.equal(sent[0]!.init.body, undefined);
  const headers = new Headers(sent[0]!.init.headers);
  assert.equal(headers.get("cookie"), `__Host-dr-business=${SESSION}`);
  assert.equal(headers.get("content-type"), null);
  assert.equal(response.headers.get("cache-control"), "no-store");

  const { send: never, sent: none } = recorder(() => json(200, {}));
  const refused = await forwardWorkspacesRequest(new Request(`https://portal.docrelay.test/api/v1/workspaces/${path}?collectionId=${W}`), path.split("/"), { apiOrigin: API, fetch: never });
  assert.equal(refused.status, 404);
  assert.equal(none.length, 0, "refused before any upstream call");
});

// ---------- browser client ----------

test("the client sends the filters in the workspace zone and maps the answers to kinds", async () => {
  const page = { items: [entry()], nextCursor: "n-1" };
  const { send, sent } = recorder(() => json(200, page));
  const api = createActivityApi(W, "Europe/Istanbul", send, "https://portal.docrelay.test");
  const ok = await api.page({ action: "workspace.updated", fromDay: "2026-12-01", toDay: "2026-12-02" }, "c-0", "tr");
  assert.deepEqual(ok, { ok: true, value: page });
  const url = new URL(sent[0]!.url);
  assert.equal(url.pathname, `/api/v1/workspaces/${W}/activity`);
  assert.deepEqual(Object.fromEntries(url.searchParams), {
    limit: "25", cursor: "c-0", action: "workspace.updated", from: "2026-11-30T21:00:00.000Z", to: "2026-12-02T21:00:00.000Z",
  });

  const answer = async (response: Response) => createActivityApi(W, "UTC", recorder(() => response).send, "https://portal.docrelay.test").page(NO_FILTER, null, "en");
  assert.deepEqual(await answer(json(403, { code: "FORBIDDEN" })), { ok: false, failure: { kind: "forbidden" } });
  assert.deepEqual(await answer(json(404, { code: "NOT_FOUND" })), { ok: false, failure: { kind: "notFound" } });
  assert.deepEqual(await answer(json(400, { code: "INVALID_CURSOR" })), { ok: false, failure: { kind: "invalidCursor" } });
  assert.deepEqual(await answer(json(401, { code: "UNAUTHENTICATED" })), { ok: false, failure: { kind: "unauthenticated" } });
  assert.deepEqual(await answer(json(200, { items: [{ ...entry(), outcome: "granted" }], nextCursor: null })), { ok: false, failure: { kind: "unexpected" } });
  const failing = createActivityApi(W, "UTC", (async () => { throw new TypeError("offline"); }) as typeof fetch, "https://portal.docrelay.test");
  assert.deepEqual(await failing.page(NO_FILTER, null, "en"), { ok: false, failure: { kind: "network" } });
});
