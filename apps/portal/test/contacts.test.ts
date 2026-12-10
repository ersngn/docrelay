import assert from "node:assert/strict";
import { test } from "node:test";

import { forwardWorkspacesRequest, workspaceOperation, workspaceResponseHeaders } from "../lib/api/workspacesGateway.ts";
import { contactFailureOf, createContactApi, isAmbiguous } from "../lib/contacts/contactApi.ts";
import { createBody, formValuesOf, payloadFingerprint, updateBody } from "../lib/contacts/contactBodies.ts";
import { canWriteContacts, displayNameProblem, emailProblem, externalRefProblem, formProblems, type ContactView } from "../lib/contacts/contactRules.ts";
import { acceptFailure, acceptPage, initialDirectory, listQuery, mergeById, reconcile, startMore, startQuery } from "../lib/contacts/directory.ts";
import { apiFieldProblems, failureText } from "../lib/contacts/failureText.ts";
import { OperationKeys } from "../lib/contacts/operationKeys.ts";
import { contacts } from "../lib/i18n/messages/contacts.ts";

/* C01-T02 portal units: the Contacts part of the Workspaces BFF and the contact client logic. Synthetic data only. */

const API = "https://api.docrelay.test";
const W = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b";
const OTHER = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5c";
const C = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a60";
const SAMPLE_OPERATION = "c01t02-0123456789abcdef";
const TAG = '"c1AbCdEfGhIjKlMnOpQrStUvWx"';
const SESSION = "CfDJ8_session-value";

function recorder(answer: () => Response | Promise<Response>) {
  const sent: { url: string; init: RequestInit }[] = [];
  const send = (async (input: RequestInfo | URL, init?: RequestInit) => {
    sent.push({ url: String(input), init: init ?? {} });
    return answer();
  }) as typeof fetch;
  return { send, sent };
}

const json = (status: number, body: unknown, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json", ...headers } });

const contact = (overrides: Partial<ContactView> = {}): ContactView => ({
  id: C,
  type: "person",
  displayName: "Ayşe Yılmaz",
  email: "ayse@example.test",
  locale: "tr",
  archived: false,
  version: "1",
  createdAt: "2026-12-10T10:00:00Z",
  ...overrides,
});

// ---------- AC-1 gateway: the allow-list ----------

test("the gateway allow-lists exactly the six Contacts operations under a workspace", () => {
  const q = (s = "") => new URLSearchParams(s);
  assert.deepEqual(workspaceOperation("GET", [W, "contacts"], q()), { kind: "contacts.list", workspaceId: W, query: "" });
  assert.deepEqual(workspaceOperation("POST", [W.toUpperCase(), "contacts"], q()), { kind: "contacts.create", workspaceId: W });
  assert.deepEqual(workspaceOperation("GET", [W, "contacts", C.toUpperCase()], q()), { kind: "contacts.get", workspaceId: W, contactId: C });
  assert.deepEqual(workspaceOperation("patch", [W, "contacts", C], q()), { kind: "contacts.update", workspaceId: W, contactId: C });
  assert.deepEqual(workspaceOperation("POST", [W, "contacts", C, "archive"], q()), { kind: "contacts.archive", workspaceId: W, contactId: C });
  assert.deepEqual(workspaceOperation("POST", [W, "contacts", C, "restore"], q()), { kind: "contacts.restore", workspaceId: W, contactId: C });
});

test("every other method, path or id shape is refused (404), including C02 and other modules", () => {
  const q = new URLSearchParams();
  for (const [method, segments] of [
    ["DELETE", [W, "contacts", C]], // no hard delete exists
    ["PUT", [W, "contacts", C]],
    ["POST", [W, "contacts", C]],
    ["GET", [W, "contacts", C, "archive"]],
    ["PATCH", [W, "contacts"]],
    ["POST", [W, "contacts", C, "delete"]],
    ["POST", [W, "contacts", C, "archive", "x"]],
    ["GET", [W, "contacts", "not-a-uuid"]],
    ["GET", ["not-a-uuid", "contacts"]],
    ["GET", [W, "contact-groups"]], // C02
    ["POST", [W, "contact-imports"]], // C02
    ["GET", [W, "collections"]],
    ["GET", [W, "Contacts"]],
    ["GET", [W, "contacts", `${C}x`]],
    ["OPTIONS", [W, "contacts"]],
  ] as const) {
    assert.equal(workspaceOperation(method, segments, q), null, `${method} ${segments.join("/")}`);
  }
});

test("ListContacts forwards only limit, cursor, search and archived, once each and well-formed; groupId is C02", () => {
  const list = (s: string) => workspaceOperation("GET", [W, "contacts"], new URLSearchParams(s));
  assert.deepEqual(list("limit=25&cursor=abc_DEF-1&search=ay%C5%9Fe&archived=true"), {
    kind: "contacts.list",
    workspaceId: W,
    query: "limit=25&cursor=abc_DEF-1&search=ay%C5%9Fe&archived=true",
  });
  assert.deepEqual(list("archived=false"), { kind: "contacts.list", workspaceId: W, query: "archived=false" });
  for (const bad of ["groupId=" + C, "limit=0", "limit=101", "archived=yes", "archived=1", "cursor=a%2Fb", "search=a&search=b", "sort=name", "search=" + "x".repeat(641)]) {
    assert.equal(list(bad), null, bad);
  }
  for (const op of ["POST", "PATCH"]) assert.equal(workspaceOperation(op, op === "POST" ? [W, "contacts"] : [W, "contacts", C], new URLSearchParams("x=1")), null);
});

// ---------- AC-1 gateway: forwarding ----------

function browserRequest(method: string, path: string, headers: Record<string, string> = {}, body?: string) {
  return new Request(`https://portal.docrelay.test/api/v1/workspaces/${path}`, {
    method,
    headers: { cookie: `__Host-dr-business=${SESSION}; tracking=1`, origin: "https://portal.docrelay.test", "x-csrf-token": "csrf", ...headers },
    body,
  });
}

const segmentsOf = (path: string) => path.split("?")[0]!.split("/");

test("create forwards the JSON body, the key, CSRF and the session cookie only; a missing or bad key is refused", async () => {
  const { send, sent } = recorder(() => json(201, contact(), { location: `/api/v1/workspaces/${W}/contacts/${C}`, etag: TAG, "set-cookie": "x=1" }));
  const path = `${W}/contacts`;
  const response = await forwardWorkspacesRequest(
    browserRequest("POST", path, { "content-type": "application/json", "idempotency-key": SAMPLE_OPERATION, "if-match": TAG }, '{"type":"person"}'),
    segmentsOf(path),
    { apiOrigin: API, fetch: send },
  );
  assert.equal(response.status, 201);
  assert.equal(sent.length, 1);
  assert.equal(sent[0]!.url, `${API}/api/v1/workspaces/${W}/contacts`);
  assert.equal(sent[0]!.init.method, "POST");
  const headers = new Headers(sent[0]!.init.headers);
  assert.equal(headers.get("idempotency-key"), SAMPLE_OPERATION);
  assert.equal(headers.get("x-csrf-token"), "csrf");
  assert.equal(headers.get("cookie"), `__Host-dr-business=${SESSION}`);
  assert.equal(headers.get("if-match"), null, "create takes no If-Match");
  assert.equal(new TextDecoder().decode(sent[0]!.init.body as Uint8Array), '{"type":"person"}');
  assert.equal(response.headers.get("location"), `/api/v1/workspaces/${W}/contacts/${C}`);
  assert.equal(response.headers.get("etag"), TAG);
  assert.equal(response.headers.get("set-cookie"), null);
  assert.equal(response.headers.get("cache-control"), "no-store");

  for (const key of [null, "short", "has space in it 0123456789"]) {
    const { send: send2, sent: sent2 } = recorder(() => json(201, {}));
    const extra: Record<string, string> = { "content-type": "application/json" };
    if (key !== null) extra["idempotency-key"] = key;
    const refused = await forwardWorkspacesRequest(browserRequest("POST", path, extra, "{}"), segmentsOf(path), { apiOrigin: API, fetch: send2 });
    assert.equal(refused.status, 400);
    assert.equal(sent2.length, 0);
  }
  const { send: send3, sent: sent3 } = recorder(() => json(201, {}));
  const plain = await forwardWorkspacesRequest(browserRequest("POST", path, { "content-type": "text/plain", "idempotency-key": SAMPLE_OPERATION }, "{}"), segmentsOf(path), { apiOrigin: API, fetch: send3 });
  assert.equal(plain.status, 415);
  assert.equal(sent3.length, 0);
});

test("update forwards PATCH, the body and one strong If-Match; a wildcard, weak tag or list is not forwarded (API answers 428)", async () => {
  const path = `${W}/contacts/${C}`;
  for (const [tag, forwarded] of [
    [TAG, TAG],
    ["*", null],
    [`W/${TAG}`, null],
    [`${TAG}, "other"`, null],
    [null, null],
  ] as const) {
    const { send, sent } = recorder(() => json(200, contact(), { etag: TAG }));
    const extra: Record<string, string> = { "content-type": "application/json" };
    if (tag !== null) extra["if-match"] = tag;
    const response = await forwardWorkspacesRequest(browserRequest("PATCH", path, extra, '{"locale":"en"}'), segmentsOf(path), { apiOrigin: API, fetch: send });
    assert.equal(response.status, 200);
    assert.equal(sent[0]!.init.method, "PATCH");
    assert.equal(sent[0]!.url, `${API}/api/v1/workspaces/${W}/contacts/${C}`);
    assert.equal(new Headers(sent[0]!.init.headers).get("if-match"), forwarded, String(tag));
    assert.equal(new Headers(sent[0]!.init.headers).get("idempotency-key"), null, "update takes no key");
    assert.equal(response.headers.get("location"), null);
  }
});

test("archive and restore forward If-Match and the key, never a body or a content type", async () => {
  for (const action of ["archive", "restore"]) {
    const path = `${W}/contacts/${C}/${action}`;
    const { send, sent } = recorder(() => json(200, contact({ archived: action === "archive" }), { etag: TAG }));
    const response = await forwardWorkspacesRequest(
      browserRequest("POST", path, { "if-match": TAG, "idempotency-key": SAMPLE_OPERATION, "content-type": "application/json" }, '{"smuggled":true}'),
      segmentsOf(path),
      { apiOrigin: API, fetch: send },
    );
    assert.equal(response.status, 200);
    assert.equal(sent[0]!.url, `${API}/api/v1/workspaces/${W}/contacts/${C}/${action}`);
    const headers = new Headers(sent[0]!.init.headers);
    assert.equal(headers.get("if-match"), TAG);
    assert.equal(headers.get("idempotency-key"), SAMPLE_OPERATION);
    assert.equal(headers.get("content-type"), null);
    assert.equal(sent[0]!.init.body, undefined);
    const missingKey = await forwardWorkspacesRequest(browserRequest("POST", path, { "if-match": TAG }), segmentsOf(path), { apiOrigin: API, fetch: recorder(() => json(200, {})).send });
    assert.equal(missingKey.status, 400);
  }
});

test("list and get forward the query and nothing else; the ETag comes back; no Location", async () => {
  const path = `${W}/contacts?search=ay%C5%9Fe&archived=true&limit=25`;
  const { send, sent } = recorder(() => json(200, { items: [], nextCursor: null }, { location: `/api/v1/workspaces/${W}/contacts/${C}` }));
  const response = await forwardWorkspacesRequest(browserRequest("GET", path, { "idempotency-key": SAMPLE_OPERATION, "if-match": TAG }), segmentsOf(path), { apiOrigin: API, fetch: send });
  assert.equal(sent[0]!.url, `${API}/api/v1/workspaces/${W}/contacts?search=ay%C5%9Fe&archived=true&limit=25`);
  assert.equal(new Headers(sent[0]!.init.headers).get("idempotency-key"), null);
  assert.equal(new Headers(sent[0]!.init.headers).get("if-match"), null);
  assert.equal(response.headers.get("location"), null);
  const { send: send2, sent: sent2 } = recorder(() => json(200, contact(), { etag: TAG }));
  const one = await forwardWorkspacesRequest(browserRequest("GET", `${W}/contacts/${C}`), [W, "contacts", C], { apiOrigin: API, fetch: send2 });
  assert.equal(sent2[0]!.url, `${API}/api/v1/workspaces/${W}/contacts/${C}`);
  assert.equal(one.headers.get("etag"), TAG);
});

test("a Location is forwarded only for the created contact under the requested workspace (no cross-workspace substitution)", () => {
  const created = workspaceOperation("POST", [W, "contacts"], new URLSearchParams())!;
  const location = (value: string, operation = created) => workspaceResponseHeaders(new Headers({ location: value }), operation).get("location");
  assert.equal(location(`/api/v1/workspaces/${W}/contacts/${C}`), `/api/v1/workspaces/${W}/contacts/${C}`);
  assert.equal(location(`/api/v1/workspaces/${OTHER}/contacts/${C}`), null, "another workspace");
  assert.equal(location(`/api/v1/workspaces/${W}`), null, "a workspace URI from a contact creation");
  assert.equal(location(`https://evil.test/api/v1/workspaces/${W}/contacts/${C}`), null);
  assert.equal(location(`/api/v1/workspaces/${W}/contacts/${C}/archive`), null);
  assert.equal(location(`/api/v1/workspaces/${W}/contacts/${C}`, workspaceOperation("GET", [W, "contacts", C], new URLSearchParams())!), null, "no Location from a read");
  // W01 behaviour is unchanged: a workspace creation still forwards its own URI only.
  assert.equal(workspaceResponseHeaders(new Headers({ location: `/api/v1/workspaces/${W}` }), workspaceOperation("POST", [], new URLSearchParams())).get("location"), `/api/v1/workspaces/${W}`);
});

test("a path workspace id is passed on only as the selector it is: the upstream URL is the requested workspace, lowercased", async () => {
  const { send, sent } = recorder(() => json(404, { code: "NOT_FOUND" }));
  const response = await forwardWorkspacesRequest(browserRequest("GET", `${OTHER.toUpperCase()}/contacts/${C}`), [OTHER.toUpperCase(), "contacts", C], { apiOrigin: API, fetch: send });
  assert.equal(sent[0]!.url, `${API}/api/v1/workspaces/${OTHER}/contacts/${C}`);
  assert.equal(response.status, 404, "the API decides membership; the gateway only forwards");
});

test("an unreachable API is a 503 and never a retry; an unconfigured origin fails closed", async () => {
  let calls = 0;
  const failing = (async () => {
    calls += 1;
    throw new TypeError("reset");
  }) as typeof fetch;
  const path = `${W}/contacts`;
  const response = await forwardWorkspacesRequest(browserRequest("POST", path, { "content-type": "application/json", "idempotency-key": SAMPLE_OPERATION }, "{}"), segmentsOf(path), { apiOrigin: API, fetch: failing });
  assert.equal(response.status, 503);
  assert.equal(calls, 1);
  const unconfigured = await forwardWorkspacesRequest(browserRequest("GET", path), segmentsOf(path), { apiOrigin: undefined, fetch: failing });
  assert.equal(unconfigured.status, 503);
  assert.equal(calls, 1);
});

// ---------- AC-4 validation (aid only) ----------

test("client checks mirror D01/D14 and decision A without changing any value", () => {
  assert.equal(displayNameProblem("  Ayşe Yılmaz "), null);
  assert.equal(displayNameProblem("   "), "required");
  assert.equal(displayNameProblem("\u200D"), "required");
  assert.equal(displayNameProblem("x".repeat(160)), null);
  assert.equal(displayNameProblem("x".repeat(161)), "tooLong");
  assert.equal(displayNameProblem("😀".repeat(160)), null, "code points, not UTF-16 units");
  assert.equal(displayNameProblem("a\u0007b"), "invalid");
  assert.equal(displayNameProblem("می\u200Cخواهم"), null, "ZWNJ stays valid in names");
  assert.equal(displayNameProblem("a\u202Eb"), "invalid");
  assert.equal(emailProblem("ayse@example.test"), null);
  assert.equal(emailProblem(" ayse@example.test "), null);
  for (const bad of ["ayse", "a@b@c", "@example.test", "ayse@", "ay se@example.test", "ayşe@example.test"]) assert.equal(emailProblem(bad), "invalid", bad);
  assert.equal(emailProblem(""), "required");
  assert.equal(emailProblem(`${"a".repeat(250)}@b.c`), null, "254 is allowed");
  assert.equal(emailProblem(`${"a".repeat(251)}@b.c`), "tooLong");
  assert.equal(externalRefProblem(""), null);
  assert.equal(externalRefProblem("MÜŞTERİ-ığüşöç-42"), null);
  assert.equal(externalRefProblem("x".repeat(120)), null);
  assert.equal(externalRefProblem("x".repeat(121)), "tooLong");
  for (const prohibited of ["\u202E", "\u2067", "\u200B", "\u200C", "\u200D", "\uFEFF", "\u00AD", "\u0000", "\u0085", "\u{E0041}"]) {
    assert.equal(externalRefProblem(`CRM${prohibited}42`), "invalid", prohibited.codePointAt(0)!.toString(16));
  }
  assert.equal(externalRefProblem("a\ud800b"), "invalid", "a lone surrogate");
  assert.deepEqual(formProblems({ type: "", displayName: "", email: "x", locale: "", externalRef: "a\u202Eb" }), {
    type: "required",
    displayName: "required",
    email: "invalid",
    locale: "required",
    externalRef: "invalid",
  });
});

test("bodies carry values as typed; a prohibited character is never stripped", () => {
  const values = { type: "organization" as const, displayName: " Nova Co. ", email: "ops@nova.example.test", locale: "en" as const, externalRef: "" };
  assert.deepEqual(createBody(values), { type: "organization", displayName: " Nova Co. ", email: "ops@nova.example.test", locale: "en" });
  assert.deepEqual(createBody({ ...values, externalRef: "CRM-7" }), { ...createBody(values), externalRef: "CRM-7" });
  assert.equal(createBody({ ...values, externalRef: "a\u202Eb" }).externalRef, "a\u202Eb", "sent as typed (validation stops it first)");
});

// ---------- AC-4 CR-C01-01 three-state update ----------

test("update sends only changed members, and externalRef in all three states without an accidental null", () => {
  const withRef = contact({ externalRef: "CRM-1" });
  const noRef = contact();
  assert.equal(updateBody(noRef, formValuesOf(noRef), false), null, "nothing changed");
  assert.equal(updateBody(noRef, { ...formValuesOf(noRef), externalRef: "   " }, false), null, "an empty field on a contact without a reference is omitted");
  assert.equal(updateBody(noRef, formValuesOf(noRef), true), null, "remove on a contact without a reference sends nothing");
  assert.deepEqual(updateBody(withRef, formValuesOf(withRef), false), null, "unchanged reference: omitted");
  assert.deepEqual(updateBody(withRef, { ...formValuesOf(withRef), externalRef: "CRM-2" }, false), { externalRef: "CRM-2" }, "replaced");
  assert.deepEqual(updateBody(withRef, formValuesOf(withRef), true), { externalRef: null }, "removed with the control");
  assert.deepEqual(updateBody(withRef, { ...formValuesOf(withRef), externalRef: "" }, false), { externalRef: null }, "removed by emptying");
  assert.deepEqual(updateBody(noRef, { ...formValuesOf(noRef), externalRef: "CRM-9" }, false), { externalRef: "CRM-9" }, "added");
  assert.deepEqual(updateBody(withRef, { ...formValuesOf(withRef), locale: "en", displayName: "Ayşe Y." }, false), { displayName: "Ayşe Y.", locale: "en" });
  assert.equal(JSON.stringify(updateBody(withRef, formValuesOf(withRef), true)), '{"externalRef":null}', "null survives serialization");
});

// ---------- AC-7 idempotency keys ----------

test("a key is reused only for the same scope and payload, and never after the outcome is known", () => {
  let n = 0;
  const keys = new OperationKeys(() => `key-${++n}-0123456789abcdef`);
  const a = keys.keyFor("create", payloadFingerprint({ email: "a@example.test" }));
  assert.equal(keys.keyFor("create", payloadFingerprint({ email: "a@example.test" })), a, "retry of the same operation");
  const b = keys.keyFor("create", payloadFingerprint({ email: "b@example.test" }));
  assert.notEqual(b, a, "a changed payload is a new operation");
  assert.notEqual(keys.keyFor("create", payloadFingerprint({ email: "a@example.test" })), a, "an old key is never revived");
  const archive = keys.keyFor(`archive:${C}`, TAG);
  assert.equal(keys.keyFor(`archive:${C}`, TAG), archive);
  assert.notEqual(keys.keyFor(`archive:${C}`, '"other-tag"'), archive, "a changed precondition is a new operation");
  const last = keys.keyFor(`restore:${C}`, TAG);
  keys.settle();
  assert.notEqual(keys.keyFor(`restore:${C}`, TAG), last, "settled: the next attempt is new");
  assert.ok(/^[\x21-\x7e]{16,120}$/.test(new OperationKeys().keyFor("x", "y")), "the default key is a valid Idempotency-Key");
});

// ---------- AC-2 directory state ----------

test("an answer for an older query never overwrites a newer one; a new query resets the cursor", () => {
  let state = initialDirectory();
  const first = state.generation;
  state = startQuery(state, { search: "ay", archived: false });
  const second = state.generation;
  state = startQuery(state, { search: "ayşe", archived: false });
  const third = state.generation;
  assert.ok(first < second && second < third);
  const slow = acceptPage(state, second, { items: [contact({ displayName: "Stale" })], nextCursor: "old" }, false);
  assert.equal(slow, state, "stale answer dropped");
  state = acceptPage(state, third, { items: [contact()], nextCursor: "next" }, false);
  assert.equal(state.items.length, 1);
  assert.equal(state.nextCursor, "next");
  assert.equal(acceptFailure(state, second, false), state, "stale failure dropped");
  state = startQuery(state, { search: "ayşe", archived: true });
  assert.deepEqual([state.items, state.nextCursor, state.status], [[], null, "loading"]);
});

test("pages merge by contact id: a contact that moved between pages is shown once, with its latest copy, in place", () => {
  const a = contact({ id: "0193a1b2-c3d4-7e5f-8a9b-000000000001", displayName: "A" });
  const b = contact({ id: "0193a1b2-c3d4-7e5f-8a9b-000000000002", displayName: "B" });
  const c = contact({ id: "0193a1b2-c3d4-7e5f-8a9b-000000000003", displayName: "C" });
  const merged = mergeById([a, b], [{ ...a, displayName: "A2" }, c]);
  assert.deepEqual(merged.map((x) => x.displayName), ["A2", "B", "C"]);
  let state = acceptPage(initialDirectory(), 1, { items: [a, b], nextCursor: "n" }, false);
  state = startMore(state);
  assert.equal(state.status, "loadingMore");
  assert.equal(startMore(state), state, "no second load while one is running");
  state = acceptPage(state, state.generation, { items: [b, c], nextCursor: null }, true);
  assert.deepEqual(state.items.map((x) => x.displayName), ["A", "B", "C"]);
  assert.equal(startMore(state), state, "no cursor, nothing more");
});

test("a mutation updates the row, or removes it when it leaves the current view; no client-side filtering", () => {
  const state = acceptPage(initialDirectory(), 1, { items: [contact()], nextCursor: null }, false);
  assert.equal(reconcile(state, contact({ displayName: "Ayşe Y." })).items[0]!.displayName, "Ayşe Y.");
  assert.equal(reconcile(state, contact({ archived: true })).items.length, 0, "archived leaves the active view");
  assert.equal(reconcile(state, contact({ id: OTHER })), state, "unknown contact: unchanged");
});

test("the list query sends only what the user asked for; groupId never", () => {
  assert.deepEqual(listQuery({ search: "", archived: false }, null), { limit: 25 });
  assert.deepEqual(listQuery({ search: "  ", archived: true }, "cur"), { limit: 25, cursor: "cur", archived: true });
  assert.deepEqual(listQuery({ search: " Ayşe ", archived: false }, null), { limit: 25, search: " Ayşe " }, "the server applies its own search rules");
});

// ---------- AC-6 permissions (presentation only) ----------

test("Owner, Admin and Member see write controls; Viewer does not", () => {
  assert.deepEqual((["owner", "admin", "member", "viewer"] as const).map(canWriteContacts), [true, true, true, false]);
});

// ---------- AC-7, AC-8 failures ----------

const problem = (status: number, code: string, headers: Record<string, string> = {}) => [new Response(null, { status, headers }), { code }] as const;

test("API answers map to failure kinds; nothing of the API's text is kept", () => {
  const kind = (status: number, code: string, headers: Record<string, string> = {}) => contactFailureOf(...problem(status, code, headers));
  assert.deepEqual(kind(409, "DUPLICATE_CONTACT"), { kind: "duplicate" });
  assert.deepEqual(kind(409, "STATE_CONFLICT"), { kind: "stateConflict" });
  assert.deepEqual(kind(409, "IDEMPOTENCY_CONFLICT"), { kind: "idempotencyConflict" });
  assert.deepEqual(kind(409, "OPERATION_IN_PROGRESS", { "retry-after": "3" }), { kind: "inProgress", retryAfterSeconds: 3 });
  assert.deepEqual(kind(412, "VERSION_MISMATCH"), { kind: "versionMismatch" });
  assert.deepEqual(kind(428, "PRECONDITION_REQUIRED"), { kind: "preconditionRequired" });
  assert.deepEqual(kind(403, "FORBIDDEN"), { kind: "forbidden" });
  assert.deepEqual(kind(403, "CSRF_INVALID"), { kind: "sessionExpired" });
  assert.deepEqual(kind(404, "NOT_FOUND"), { kind: "notFound" });
  assert.deepEqual(kind(401, "AUTH_REQUIRED"), { kind: "unauthenticated" });
  assert.deepEqual(kind(400, "INVALID_CURSOR"), { kind: "invalidCursor" });
  assert.deepEqual(kind(429, "RATE_LIMITED", { "retry-after": "7" }), { kind: "rateLimited", retryAfterSeconds: 7 });
  assert.deepEqual(kind(503, "SERVICE_UNAVAILABLE"), { kind: "unavailable" });
  assert.deepEqual(kind(500, "INTERNAL_ERROR"), { kind: "unexpected" });
  assert.deepEqual(kind(422, "DOMAIN_VALIDATION_FAILED"), { kind: "unexpected" });
  assert.equal(isAmbiguous({ kind: "network" }), true);
  assert.equal(isAmbiguous({ kind: "inProgress", retryAfterSeconds: null }), true);
  assert.equal(isAmbiguous({ kind: "versionMismatch" }), false);
  assert.equal(isAmbiguous({ kind: "duplicate" }), false);
});

test("every failure has TR and EN text; field errors map by field and code; unknown fields are ignored", () => {
  for (const locale of ["tr", "en"] as const) {
    const copy = contacts[locale].failures;
    for (const failure of [
      { kind: "duplicate" }, { kind: "versionMismatch" }, { kind: "stateConflict" }, { kind: "forbidden" }, { kind: "notFound" }, { kind: "sessionExpired" },
      { kind: "unauthenticated" }, { kind: "rateLimited", retryAfterSeconds: 5 }, { kind: "rateLimited", retryAfterSeconds: null }, { kind: "inProgress", retryAfterSeconds: null },
      { kind: "idempotencyConflict" }, { kind: "network" }, { kind: "unavailable" }, { kind: "unexpected" }, { kind: "preconditionRequired" }, { kind: "invalidCursor" },
    ] as const) {
      for (const context of ["load", "create", "update", "archive", "restore"] as const) {
        const text = failureText(failure, context, copy);
        assert.ok(text.length > 0, `${locale} ${failure.kind} ${context}`);
        assert.doesNotMatch(text, /[{}]/, `${locale} ${failure.kind} ${context}: no unfilled placeholder`);
      }
    }
    assert.equal(failureText({ kind: "duplicate" }, "restore", copy), copy.restoreDuplicate);
    assert.equal(failureText({ kind: "stateConflict" }, "update", copy), copy.stateConflictEdit);
    assert.equal(failureText({ kind: "network" }, "create", copy), copy.ambiguous);
  }
  assert.deepEqual(apiFieldProblems([{ field: "email", code: "INVALID_FORMAT" }, { field: "externalRef", code: "INVALID" }, { field: "displayName", code: "TOO_LONG" }, { field: "body", code: "INVALID" }, { field: "type", code: "REQUIRED" }]), {
    email: "invalid",
    externalRef: "invalid",
    displayName: "tooLong",
    type: "required",
  });
});

// ---------- AC-7 the client: ETag source, headers, one send ----------

test("the client returns the server ETag with each contact and sends If-Match and keys exactly as given, once", async () => {
  const calls: { url: string; method: string; headers: Headers; body: string | null }[] = [];
  const send = (async (input: RequestInfo | URL) => {
    const request = input as Request;
    calls.push({ url: request.url, method: request.method, headers: request.headers, body: request.body ? await request.text() : null });
    if (request.url.endsWith("/auth/csrf")) return json(200, { token: "csrf-token" });
    if (request.method === "GET") return json(200, contact(), { etag: TAG });
    if (request.url.endsWith("/archive")) return json(412, { code: "VERSION_MISMATCH" });
    return json(200, contact({ externalRef: undefined }), { etag: '"next-tag"' });
  }) as typeof fetch;
  const api = createContactApi(W, send, "https://portal.docrelay.test");
  const got = await api.get(C, "tr");
  assert.ok(got.ok);
  assert.equal(got.value.etag, TAG);
  const updated = await api.update(C, { externalRef: null }, got.value.etag, "tr");
  assert.ok(updated.ok);
  assert.equal(updated.value.etag, '"next-tag"');
  const patch = calls.find((c) => c.method === "PATCH")!;
  assert.equal(patch.headers.get("if-match"), TAG);
  assert.equal(patch.headers.get("x-csrf-token"), "csrf-token");
  assert.equal(patch.body, '{"externalRef":null}');
  const archived = await api.changeState(C, "archive", TAG, SAMPLE_OPERATION, "tr");
  assert.deepEqual(archived, { ok: false, failure: { kind: "versionMismatch" }, requestSent: true });
  const archive = calls.find((c) => c.url.endsWith("/archive"))!;
  assert.equal(archive.headers.get("idempotency-key"), SAMPLE_OPERATION);
  assert.equal(archive.headers.get("if-match"), TAG);
  assert.equal(calls.filter((c) => c.url.endsWith("/archive")).length, 1, "never retried");
  assert.equal(calls.filter((c) => c.url.endsWith("/auth/csrf")).length, 1, "CSRF token fetched once, memory only");
  const malformed = await api.get("not-a-uuid", "tr");
  assert.deepEqual(malformed, { ok: false, failure: { kind: "notFound" }, requestSent: false });
});

test("a contact answer without an ETag or with an unexpected shape is not trusted", async () => {
  const send = (async () => json(200, contact())) as typeof fetch;
  const api = createContactApi(W, send, "https://portal.docrelay.test");
  assert.deepEqual(await api.get(C, "en"), { ok: false, failure: { kind: "unexpected" }, requestSent: true });
  const odd = createContactApi(W, (async () => json(200, { ...contact(), type: "robot" }, { etag: TAG })) as typeof fetch, "https://portal.docrelay.test");
  assert.deepEqual(await odd.get(C, "en"), { ok: false, failure: { kind: "unexpected" }, requestSent: true });
});

// ---------- review fixes: literal placeholders, the sign-in URL ----------

test("placeholders are filled literally: $ patterns in a display name are never expanded", async () => {
  const { fillText, expiredSignInUrl } = await import("../lib/contacts/text.ts");
  assert.equal(fillText(contacts.en.stateDialog.archiveTitle, { name: "A$&B" }), "Archive A$&B?");
  assert.equal(fillText(contacts.en.stateDialog.archiveTitle, { name: "$'$`$$" }), "Archive $'$`$$?");
  assert.equal(fillText("{count} of {missing}", { count: 3 }), "3 of {missing}");
  assert.equal(expiredSignInUrl("en", `/en/w/${W}/contacts/${C}`), `/en/login?returnTo=%2Fen%2Fw%2F${W}%2Fcontacts%2F${C}&reason=expired`);
  assert.equal(expiredSignInUrl("tr", "//evil.test/x"), "/tr/login?reason=expired", "an unusable path falls back to the default");
});
