import assert from "node:assert/strict";
import { test } from "node:test";

import { OperationKeys } from "../lib/contacts/operationKeys.ts";
import { actionKey, reviewListed, runTemplateAction, type Reviewed } from "../lib/templates/actions.ts";
import { createTemplateApi, type TemplateVersionView, type TemplateView } from "../lib/templates/templateApi.ts";

/*
 * T03-T02 portal units: publish, archive and duplicate as confirmed logical operations (lib/templates/actions.ts; T03
 * design §14.3, ADR-022). Refreshed tags are never accepted silently; both reviewed tags go out on publish; the
 * Idempotency-Key is bound to the action and the reviewed tags, resent unchanged after an ambiguous outcome, and new
 * after a definitive one. Synthetic values only.
 */

const ORIGIN = "https://portal.test";
const W = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b";
const T = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a60";
const V = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a61";
const C = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a62";
const TPL = '"tpl-3"';
const DRAFT = '"ver-5"';

const template = (over: Partial<TemplateView> = {}): TemplateView => ({ id: T, name: "Tedarikçi kaydı", status: "draft", latestPublishedVersionId: null, version: "3", ...over });
const version = (over: Partial<TemplateVersionView> = {}): TemplateVersionView => ({ id: V, templateId: T, revision: 1, published: false, fields: [], version: "5", ...over });
const json = (status: number, body: unknown, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json", ...headers } });
const problem = (status: number, code: string, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify({ type: "urn:x", title: code, status, code, traceId: "t" }), { status, headers: { "content-type": "application/problem+json", ...headers } });

type Call = { method: string; path: string; headers: Headers };

function fake(answer: (call: Call) => Response | Promise<Response>) {
  const calls: Call[] = [];
  const send = (async (input: RequestInfo | URL, init?: RequestInit) => {
    const request = input instanceof Request ? input : new Request(input, init);
    const call = { method: request.method, path: new URL(request.url).pathname, headers: request.headers };
    if (call.path === "/api/v1/auth/csrf") return json(200, { token: "csrf-synthetic" });
    calls.push(call);
    return answer(call);
  }) as typeof fetch;
  return { api: createTemplateApi(W, send, ORIGIN), calls };
}

const P = `/api/v1/workspaces/${W}/templates/${T}`;
const reviewed: Reviewed = { template: { value: template(), etag: TPL }, draftTag: DRAFT };
const keys = (prefix = "k") => {
  let n = 0;
  return new OperationKeys(() => `${prefix}-${++n}`);
};

/** The current state as the API reports it; `post` answers the action itself. */
function server(post: (call: Call) => Response, current: { tpl?: string; draft?: string } = {}) {
  return fake((call) => {
    if (call.method === "GET" && call.path === P) return json(200, template(), { etag: current.tpl ?? TPL });
    if (call.method === "GET" && call.path === `${P}/draft`) return json(200, version(), { etag: current.draft ?? DRAFT });
    return post(call);
  });
}

test("publish checks both reviewed tags first, then sends both preconditions with a key bound to them", async () => {
  const { api, calls } = server(() => json(200, version({ published: true, version: "6" }), { etag: '"ver-6"' }));
  const outcome = await runTemplateAction(api, "publish", reviewed, keys(), "en", false);
  assert.equal(outcome.kind, "published");
  assert.deepEqual(calls.map((c) => `${c.method} ${c.path}`), [`GET ${P}`, `GET ${P}/draft`, `POST ${P}/draft/publish`]);
  const sent = calls[2]!.headers;
  assert.equal(sent.get("if-match"), DRAFT);
  assert.equal(sent.get("x-template-if-match"), TPL);
  assert.equal(sent.get("idempotency-key"), "k-1");
  assert.equal(sent.get("x-csrf-token"), "csrf-synthetic");
});

test("a refreshed template or draft tag is never accepted silently: nothing is sent and the user reviews again", async () => {
  for (const current of [{ tpl: '"tpl-4"' }, { draft: '"ver-6"' }]) {
    const { api, calls } = server(() => assert.fail("no publish may be sent"), current);
    const outcome = await runTemplateAction(api, "publish", reviewed, keys(), "en", false);
    assert.equal(outcome.kind, "changed", JSON.stringify(current));
    assert.ok(calls.every((c) => c.method === "GET"));
  }
  // A missing draft (published meanwhile) or template is also "changed", not an error.
  const gone = fake((call) => (call.path === P ? json(200, template(), { etag: TPL }) : problem(404, "NOT_FOUND")));
  assert.equal((await runTemplateAction(gone.api, "publish", reviewed, keys(), "en", false)).kind, "changed");
  // Without a reviewed draft there is nothing to confirm.
  const none = fake(() => assert.fail("nothing may be sent"));
  assert.equal((await runTemplateAction(none.api, "publish", { template: reviewed.template }, keys(), "en", false)).kind, "changed");
});

test("412 and 428 on publish mean 'changed'; the next attempt is a new logical operation with a new key", async () => {
  for (const [status, code] of [[412, "VERSION_MISMATCH"], [428, "PRECONDITION_REQUIRED"]] as const) {
    const k = keys();
    const { api, calls } = server(() => problem(status, code));
    assert.equal((await runTemplateAction(api, "publish", reviewed, k, "en", false)).kind, "changed");
    await runTemplateAction(api, "publish", reviewed, k, "en", false);
    const posts = calls.filter((c) => c.method === "POST");
    assert.deepEqual(posts.map((c) => c.headers.get("idempotency-key")), ["k-1", "k-2"]);
  }
});

test("after an ambiguous outcome 'Try again' resends the identical request (same key and tags, no pre-check)", async () => {
  let attempt = 0;
  // The current template tag already differs (as if the first request had published): a resend must not look at it.
  const { api, calls } = server(() => (++attempt === 1 ? problem(503, "SERVICE_UNAVAILABLE") : json(200, version({ published: true }), { etag: '"ver-6"' })), { tpl: '"tpl-4"' });
  const k = keys();
  // The first attempt is checked against the reviewed tags (here: equal), sent, and its outcome is unknown.
  const sameState = server(() => problem(503, "SERVICE_UNAVAILABLE"));
  const ambiguous = await runTemplateAction(sameState.api, "publish", reviewed, k, "en", false);
  assert.deepEqual(ambiguous.kind === "failed" && ambiguous.ambiguous && ambiguous.sent, true);
  // The retry must not re-check: the first request may have published, so the current tags may already differ.
  const retried = await runTemplateAction(api, "publish", reviewed, k, "en", true);
  assert.equal(retried.kind, "failed");
  const again = await runTemplateAction(api, "publish", reviewed, k, "en", true);
  assert.equal(again.kind, "published");
  assert.ok(calls.every((c) => c.method === "POST"));
  const sentKeys = [...sameState.calls, ...calls].filter((c) => c.method === "POST").map((c) => c.headers.get("idempotency-key"));
  assert.deepEqual(sentKeys, ["k-1", "k-1", "k-1"]);
  for (const c of calls) {
    assert.equal(c.headers.get("if-match"), DRAFT);
    assert.equal(c.headers.get("x-template-if-match"), TPL);
  }
});

test("a failed pre-check read sent nothing: it is not a resend, and the next attempt checks the reviewed tags again", async () => {
  let reads = 0;
  const { api, calls } = fake((call) => {
    if (call.method === "GET" && call.path === P) return ++reads === 1 ? problem(503, "SERVICE_UNAVAILABLE") : json(200, template(), { etag: '"tpl-4"' });
    if (call.method === "GET") return json(200, version(), { etag: DRAFT });
    return assert.fail("no publish may be sent");
  });
  const first = await runTemplateAction(api, "publish", reviewed, keys(), "en", false);
  assert.ok(first.kind === "failed" && first.ambiguous && !first.sent);
  // The dialog resends only when the action request itself went out; here it checks again and finds the change.
  const second = await runTemplateAction(api, "publish", reviewed, keys(), "en", first.kind === "failed" && first.ambiguous && first.sent);
  assert.equal(second.kind, "changed");
  assert.ok(calls.every((c) => c.method === "GET"));
});

test("the key fingerprint binds both reviewed tags: either changing gives a new key", () => {
  const base = actionKey("publish", reviewed);
  assert.notEqual(actionKey("publish", { ...reviewed, draftTag: '"ver-6"' }).fingerprint, base.fingerprint);
  assert.notEqual(actionKey("publish", { ...reviewed, template: { ...reviewed.template, etag: '"tpl-4"' } }).fingerprint, base.fingerprint);
  assert.notEqual(actionKey("archive", reviewed).scope, base.scope);
  const k = keys();
  const first = k.keyFor(base.scope, base.fingerprint);
  const changed = actionKey("publish", { ...reviewed, draftTag: '"ver-6"' });
  assert.notEqual(k.keyFor(changed.scope, changed.fingerprint), first);
});

test("archive sends the reviewed template tag as If-Match; 409 is a definitive refusal, 412 is 'changed'", async () => {
  const ok = fake(() => json(200, template({ status: "archived", version: "4" }), { etag: '"tpl-4"' }));
  const archived = await runTemplateAction(ok.api, "archive", reviewed, keys(), "tr", false);
  assert.equal(archived.kind, "archived");
  assert.equal(ok.calls.length, 1);
  assert.equal(ok.calls[0]!.path, `${P}/archive`);
  assert.equal(ok.calls[0]!.headers.get("if-match"), TPL);
  assert.equal(ok.calls[0]!.headers.get("x-template-if-match"), null);

  const conflict = fake(() => problem(409, "STATE_CONFLICT"));
  const refused = await runTemplateAction(conflict.api, "archive", reviewed, keys(), "tr", false);
  assert.ok(refused.kind === "failed" && refused.failure.kind === "stateConflict" && !refused.ambiguous);
  const stale = fake(() => problem(412, "VERSION_MISMATCH"));
  assert.equal((await runTemplateAction(stale.api, "archive", reviewed, keys(), "tr", false)).kind, "changed");
});

test("duplicate sends no precondition and returns the new template; a retry after a lost answer reuses the key", async () => {
  let attempt = 0;
  const { api, calls } = fake(() => (++attempt === 1 ? Promise.reject(new TypeError("network")) : json(201, template({ id: C, version: "1" }), { etag: '"tpl-1"', location: `/api/v1/workspaces/${W}/templates/${C}` })));
  const k = keys();
  const lost = await runTemplateAction(api, "duplicate", reviewed, k, "en", false);
  assert.ok(lost.kind === "failed" && lost.ambiguous);
  const copy = await runTemplateAction(api, "duplicate", reviewed, k, "en", true);
  assert.ok(copy.kind === "duplicated" && copy.copy.value.id === C);
  assert.deepEqual(calls.map((c) => c.path), [`${P}/duplicate`, `${P}/duplicate`]);
  assert.deepEqual(calls.map((c) => c.headers.get("idempotency-key")), ["k-1", "k-1"]);
  for (const c of calls) {
    assert.equal(c.headers.get("if-match"), null);
    assert.equal(c.headers.get("x-template-if-match"), null);
  }
  // A definitive outcome settles the key: a later duplicate is a new copy.
  await runTemplateAction(api, "duplicate", reviewed, k, "en", false);
  assert.equal(calls.at(-1)!.headers.get("idempotency-key"), "k-2");
});

test("a list card is confirmable only while the template is still the version shown on it", async () => {
  const same = fake(() => json(200, template(), { etag: TPL }));
  const ok = await reviewListed(same.api, template(), "en");
  assert.ok(ok.ok && ok.reviewed.template.etag === TPL && ok.reviewed.draftTag === undefined);
  const newer = fake(() => json(200, template({ version: "4", name: "Yeni ad" }), { etag: '"tpl-4"' }));
  const changed = await reviewListed(newer.api, template(), "en");
  assert.ok(!changed.ok && changed.outcome.kind === "changed");
  const gone = fake(() => problem(404, "NOT_FOUND"));
  const missing = await reviewListed(gone.api, template(), "en");
  assert.ok(!missing.ok && missing.outcome.kind === "changed");
});
