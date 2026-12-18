import assert from "node:assert/strict";
import { test } from "node:test";

import { addField } from "@docrelay/ui/requirement-field-list";

import { OperationKeys } from "../lib/contacts/operationKeys.ts";
import { createTemplate, draftsFrom, isDirty, planSave, saveTemplate, savedFrom, serverProblems, type Saved } from "../lib/templates/builder.ts";
import { createTemplateApi, GatedReads, isAmbiguous, type FieldInput, type TemplateVersionView, type TemplateView } from "../lib/templates/templateApi.ts";

/*
 * T02-T02 portal units: the Templates browser client (failure kinds, ETags, truncated answers, gated-read scheduling,
 * UI-R bounded version-page retries) and the builder rules (one createTemplate with fields and a body-bound key; fields
 * before metadata with exact partial-save outcomes). Synthetic values only.
 */

const ORIGIN = "https://portal.test";
const W = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b";
const T = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a60";
const V = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a61";

const template = (over: Partial<TemplateView> = {}): TemplateView => ({ id: T, name: "Tedarikçi kaydı", description: "Kayıt belgeleri", status: "draft", latestPublishedVersionId: null, version: "3", ...over });
const field = (fieldKey: string, position: number): FieldInput => ({ fieldKey, label: fieldKey, type: "short_text", isRequired: true, position, config: { schemaVersion: 1, minLength: 0, maxLength: 160 } } as FieldInput);
const draft = (fields: FieldInput[] = [field("ad", 0)], over: Partial<TemplateVersionView> = {}): TemplateVersionView => ({ id: V, templateId: T, revision: 1, published: false, fields, version: "5", ...over });

const json = (status: number, body: unknown, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json", ...headers } });
const problem = (status: number, code: string, extra: Record<string, unknown> = {}, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify({ type: "urn:x", title: code, status, code, traceId: "t", ...extra }), { status, headers: { "content-type": "application/problem+json", ...headers } });

/** A 200 whose body breaks off after a partial JSON prefix (an aborted stream). */
function truncated() {
  const encoder = new TextEncoder();
  let sent = false;
  return new Response(
    new ReadableStream<Uint8Array>({
      pull(controller) {
        if (!sent) {
          sent = true;
          controller.enqueue(encoder.encode('{"items":[{"id":"'));
        } else controller.error(new TypeError("terminated"));
      },
    }),
    { status: 200, headers: { "content-type": "application/json" } },
  );
}

type Call = { method: string; url: URL; headers: Headers; body: string | null };

function api(answer: (call: Call) => Response | Promise<Response>) {
  const calls: Call[] = [];
  const send = (async (input: RequestInfo | URL, init?: RequestInit) => {
    const request = input instanceof Request ? input : new Request(input, init);
    const call = { method: request.method, url: new URL(request.url), headers: request.headers, body: request.body === null ? null : await request.text() };
    calls.push(call);
    if (call.url.pathname === "/api/v1/auth/csrf") return json(200, { token: "csrf-synthetic" });
    return answer(call);
  }) as typeof fetch;
  return { client: createTemplateApi(W, send, ORIGIN), calls: () => calls.filter((c) => c.url.pathname !== "/api/v1/auth/csrf") };
}

test("loaded resources carry the server's ETag; failures are kinds decided by status and code", async () => {
  const { client } = api((call) => (call.url.pathname.endsWith("/draft") ? json(200, draft(), { etag: '"d5"' }) : json(200, template(), { etag: '"t3"' })));
  const loaded = await client.get(T, "tr");
  assert.ok(loaded.ok && loaded.value.etag === '"t3"');
  const d = await client.draft(T, "tr");
  assert.ok(d.ok && d.value.etag === '"d5"' && d.value.value.fields[0]!.fieldKey === "ad");

  const cases: [Response, string][] = [
    [problem(412, "VERSION_MISMATCH"), "versionMismatch"],
    [problem(428, "PRECONDITION_REQUIRED"), "preconditionRequired"],
    [problem(409, "STATE_CONFLICT"), "stateConflict"],
    [problem(409, "IDEMPOTENCY_CONFLICT"), "idempotencyConflict"],
    [problem(413, "PAYLOAD_TOO_LARGE"), "tooLarge"],
    [problem(403, "FORBIDDEN"), "forbidden"],
    [problem(404, "NOT_FOUND"), "notFound"],
    [problem(503, "SERVICE_UNAVAILABLE"), "unavailable"],
    [problem(401, "AUTH_REQUIRED"), "unauthenticated"],
    [json(200, { id: "not-a-template" }, { etag: '"x"' }), "incomplete"],
    [json(200, template()), "incomplete"], // no ETag: never usable for a later If-Match
  ];
  for (const [response, kind] of cases) {
    const one = api(() => response.clone());
    const result = await one.client.get(T, "en");
    assert.equal(result.ok ? "ok" : result.failure.kind, kind);
  }
  const limited = await api(() => problem(429, "RATE_LIMITED", {}, { "retry-after": "7" })).client.draft(T, "en");
  assert.deepEqual(limited.ok ? null : limited.failure, { kind: "rateLimited", retryAfterSeconds: 7 });
  const domain = await api(() => problem(422, "DOMAIN_VALIDATION_FAILED", { errors: [{ field: "fields[1].fieldKey", code: "INVALID", message: "x" }] })).client.replaceFields(T, [], '"d5"', "en");
  assert.deepEqual(domain.ok ? null : domain.failure, { kind: "domain", fields: [{ field: "fields[1].fieldKey", code: "INVALID" }] });
});

test("an answer that breaks off is 'incomplete', never a complete result; no answer at all is 'network'", async () => {
  const cut = await api(() => truncated()).client.draft(T, "en");
  assert.equal(cut.ok ? "ok" : cut.failure.kind, "incomplete");
  const down = await api(() => Promise.reject(new TypeError("Failed to fetch"))).client.draft(T, "en");
  assert.equal(down.ok ? "ok" : down.failure.kind, "network");
  assert.equal(isAmbiguous({ kind: "incomplete" }), true);
});

test("UI-R: an aborted version page is retried at most twice with a halved limit, then reported", async () => {
  const always = api(() => truncated());
  const failed = await always.client.versions(T, null, 100, "en");
  assert.equal(failed.ok ? "ok" : failed.failure.kind, "incomplete");
  assert.deepEqual(always.calls().map((c) => c.url.searchParams.get("limit")), ["100", "50", "25"]);

  let n = 0;
  const second = api(() => (n++ === 0 ? truncated() : json(200, { items: [draft([], { published: true })], nextCursor: null })));
  const recovered = await second.client.versions(T, "abc", 40, "en");
  assert.ok(recovered.ok && recovered.value.limit === 20 && recovered.value.items.length === 1);
  assert.deepEqual(second.calls().map((c) => [c.url.searchParams.get("limit"), c.url.searchParams.get("cursor")]), [["40", "abc"], ["20", "abc"]]);

  for (const response of [problem(429, "RATE_LIMITED", {}, { "retry-after": "3" }), problem(503, "SERVICE_UNAVAILABLE"), problem(400, "INVALID_CURSOR")]) {
    const once = api(() => response.clone());
    const result = await once.client.versions(T, null, 100, "en");
    assert.equal(result.ok, false);
    assert.equal(once.calls().length, 1, "only an incomplete page is retried");
  }
  const page = api(() => json(200, { items: [], nextCursor: null }));
  await page.client.versions(T, null, 30, "en");
  assert.deepEqual(page.calls().map((c) => c.url.searchParams.get("limit")), ["30"], "the limit is never changed otherwise");
});

test("gated reads run one at a time per client; ungated reads are not held", async () => {
  const order: string[] = [];
  let releaseFirst: () => void = () => {};
  const firstHeld = new Promise<void>((resolve) => (releaseFirst = resolve));
  let drafts = 0;
  const { client } = api(async (call) => {
    if (call.url.pathname.endsWith("/draft") || call.url.pathname.includes("/versions/")) {
      const n = ++drafts;
      order.push(`start gated ${n}`);
      if (n === 1) await firstHeld;
      order.push(`end gated ${n}`);
      return json(200, draft(), { etag: '"d"' });
    }
    order.push("get");
    return json(200, template(), { etag: '"t"' });
  });
  const a = client.draft(T, "en");
  const b = client.version(T, V, "en");
  const c = client.get(T, "en");
  await c;
  // The ungated read completed while the first gated read is still open; the second gated read has not started.
  assert.deepEqual([...order].sort(), ["get", "start gated 1"]);
  releaseFirst();
  await Promise.all([a, b]);
  assert.ok(order.indexOf("start gated 2") > order.indexOf("end gated 1"), order.join(" | "));

  const gate = new GatedReads();
  await assert.rejects(gate.run(() => Promise.reject(new Error("x"))));
  assert.equal(await gate.run(() => Promise.resolve(1)), 1, "a failed read never blocks the next");
});

test("a new template is ONE createTemplate with its fields; the key is reused only for the same body after an ambiguous outcome", async () => {
  let attempt = 0;
  const { client, calls } = api(() => (attempt++ === 0 ? problem(503, "SERVICE_UNAVAILABLE") : json(201, template(), { etag: '"t1"', location: `/api/v1/workspaces/${W}/templates/${T}` })));
  const keys = new OperationKeys(() => `key-${attempt}-synthetic-0123456789`);
  const fields = [field("ad", 0), field("soyad", 1)];
  const details = { name: "Tedarikçi kaydı", description: "" };
  const first = await createTemplate(client, details, fields, keys, "tr");
  assert.equal(first.ok, false);
  const second = await createTemplate(client, details, fields, keys, "tr");
  assert.ok(second.ok && second.value.etag === '"t1"');
  const sent = calls();
  assert.equal(sent.length, 2);
  assert.equal(sent[0]!.method, "POST");
  assert.equal(sent[0]!.headers.get("idempotency-key"), sent[1]!.headers.get("idempotency-key"));
  assert.equal(sent[0]!.headers.get("if-match"), null);
  assert.deepEqual(JSON.parse(sent[1]!.body!), { name: "Tedarikçi kaydı", fields });
  const third = await createTemplate(client, { ...details, name: "Başka" }, fields, keys, "tr");
  assert.ok(third.ok);
  assert.notEqual(calls()[2]!.headers.get("idempotency-key"), sent[1]!.headers.get("idempotency-key"));
});

function saved(): Saved {
  return savedFrom(template(), draft([field("ad", 0), field("soyad", 1)]));
}

test("the save plan sends only what changed: the whole field list, then changed metadata members", () => {
  const base = saved();
  assert.deepEqual(planSave(base.details, base.drafts, base), { kind: "none" });
  assert.equal(isDirty(base.details, base.drafts, base), false);

  const reordered = [base.drafts[1]!, base.drafts[0]!];
  const plan = planSave(base.details, reordered, base);
  assert.equal(plan.kind, "save");
  if (plan.kind === "save") {
    assert.deepEqual(plan.fields!.map((f) => [f.fieldKey, f.position]), [["soyad", 0], ["ad", 1]]);
    assert.equal(plan.metadata, null);
  }
  const cleared = planSave({ ...base.details, description: "" }, base.drafts, base);
  assert.deepEqual(cleared.kind === "save" ? [cleared.fields, cleared.metadata] : null, [null, { description: "" }]);

  const invalid = planSave({ name: " ", description: "x".repeat(2001) }, [...base.drafts, { ...base.drafts[0]!, label: "" }], base);
  assert.equal(invalid.kind, "invalid");
  if (invalid.kind === "invalid") {
    assert.deepEqual(invalid.problems.details, { name: "REQUIRED", description: "TOO_LONG" });
    assert.deepEqual(invalid.problems.fieldsInvalid, true);
  }
  const duplicateKey = planSave(base.details, addField(base.drafts, "date", "Tarih").map((d, i) => (i === 2 ? { ...d, fieldKey: "ad" } : d)), base);
  assert.ok(duplicateKey.kind === "invalid" && duplicateKey.problems.fieldsInvalid);
});

test("save: fields first with the draft ETag, then metadata with the template ETag; failures are reported exactly", async () => {
  const base = saved();
  const both = planSave({ ...base.details, name: "Yeni ad" }, [base.drafts[1]!, base.drafts[0]!], base);
  assert.equal(both.kind, "save");
  if (both.kind !== "save") return;
  const loadedTemplate = { value: template(), etag: '"t3"' };
  const loadedDraft = { value: draft(), etag: '"d5"' };

  const ok = api((call) => (call.method === "PUT" ? json(200, draft(), { etag: '"d6"' }) : json(200, template({ name: "Yeni ad" }), { etag: '"t4"' })));
  const done = await saveTemplate(ok.client, T, both, loadedTemplate, loadedDraft, "tr");
  assert.equal(done.kind, "saved");
  assert.deepEqual(ok.calls().map((c) => [c.method, c.headers.get("if-match")]), [["PUT", '"d5"'], ["PATCH", '"t3"']]);
  assert.deepEqual(JSON.parse(ok.calls()[1]!.body!), { name: "Yeni ad" });
  assert.ok(done.kind === "saved" && done.draft.etag === '"d6"' && done.template.etag === '"t4"');

  const fieldsFail = api(() => problem(412, "VERSION_MISMATCH"));
  const stale = await saveTemplate(fieldsFail.client, T, both, loadedTemplate, loadedDraft, "tr");
  assert.deepEqual([stale.kind, stale.kind === "failed" ? stale.stage : null], ["failed", "fields"]);
  assert.equal(fieldsFail.calls().length, 1, "no metadata is sent after a field failure");

  const metaFail = api((call) => (call.method === "PUT" ? json(200, draft(), { etag: '"d6"' }) : problem(412, "VERSION_MISMATCH")));
  const partial = await saveTemplate(metaFail.client, T, both, loadedTemplate, loadedDraft, "tr");
  assert.equal(partial.kind, "partial");
  assert.ok(partial.kind === "partial" && partial.draft.etag === '"d6"' && partial.failure.kind === "versionMismatch");

  const onlyMeta = planSave({ ...base.details, name: "Yalnız ad" }, base.drafts, base);
  if (onlyMeta.kind !== "save") throw new Error("expected a save");
  const metaOnly = api(() => problem(503, "SERVICE_UNAVAILABLE"));
  const failed = await saveTemplate(metaOnly.client, T, onlyMeta, loadedTemplate, loadedDraft, "tr");
  assert.deepEqual([failed.kind, failed.kind === "failed" ? failed.stage : null], ["failed", "metadata"]);
  assert.deepEqual(metaOnly.calls().map((c) => c.method), ["PATCH"]);
});

test("server problems map to the card at the submitted index and to the details", () => {
  const problems = serverProblems({ kind: "domain", fields: [{ field: "fields[1].fieldKey", code: "INVALID" }, { field: "name", code: "TOO_LONG" }, { field: "body", code: "INVALID" }] }, ["ad", "soyad"]);
  assert.deepEqual(problems?.byKey.get("soyad"), [{ path: "fieldKey", code: "INVALID" }]);
  assert.equal(problems?.byKey.has("ad"), false);
  assert.deepEqual(problems?.details, { name: "TOO_LONG" });
  assert.deepEqual(problems?.other, [{ path: "body", code: "INVALID" }]);
  assert.equal(serverProblems({ kind: "versionMismatch" }, ["ad", "soyad"]), null);
  assert.deepEqual(draftsFrom([field("b", 1), field("a", 0)]).map((d) => d.fieldKey), ["a", "b"]);
});

test("library: an older answer never overwrites a newer query; pages merge by id; the archived view is the status filter", async () => {
  const { acceptPage, acceptFailure, initialLibrary, startMore, startQuery, statusFilter } = await import("../lib/templates/library.ts");
  let state = initialLibrary();
  state = startQuery(state, { search: "ted", archived: false });
  assert.equal(acceptPage(state, 1, { items: [template()], nextCursor: null }, false), state, "generation 1 is stale");
  state = acceptPage(state, 2, { items: [template(), template({ id: "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a62" })], nextCursor: "c1" }, false);
  state = startMore(state);
  state = acceptPage(state, 2, { items: [template({ name: "Güncel" })], nextCursor: null }, true);
  assert.deepEqual(state.items.map((t) => t.name), ["Güncel", "Tedarikçi kaydı"]);
  assert.equal(acceptFailure(state, 1, true), state);
  assert.equal(statusFilter({ search: "", archived: true }), "archived");
  assert.equal(statusFilter({ search: "", archived: false }), null);
});

test("failures are worded by kind and context; unknown outcomes of writes say what may have happened", async () => {
  const { templateFailureText } = await import("../lib/templates/failureText.ts");
  const { templates } = await import("../lib/i18n/messages/templates.ts");
  const copy = templates.en.failures;
  assert.equal(templateFailureText({ kind: "network" }, "create", copy), copy.ambiguousCreate);
  assert.equal(templateFailureText({ kind: "unavailable" }, "save", copy), copy.ambiguousSave);
  assert.equal(templateFailureText({ kind: "incomplete" }, "load", copy), copy.incomplete);
  assert.equal(templateFailureText({ kind: "rateLimited", retryAfterSeconds: 9 }, "load", copy), "Too many requests at once. Try again in 9 seconds.");
  assert.equal(templateFailureText({ kind: "versionMismatch" }, "save", copy), copy.versionMismatch);
  const { canEditTemplates } = await import("../lib/templates/roles.ts");
  assert.deepEqual((["owner", "admin", "member", "viewer"] as const).map(canEditTemplates), [true, true, true, false]);
});

test("problems never outlive their input: an edited or removed card loses its server problems; an edited detail loses its own", async () => {
  const { afterEdit } = await import("../lib/templates/builder.ts");
  const base = saved();
  const problems = serverProblems(
    { kind: "domain", fields: [{ field: "fields[0].label", code: "TOO_LONG" }, { field: "fields[1].fieldKey", code: "INVALID" }, { field: "name", code: "TOO_LONG" }, { field: "description", code: "INVALID" }] },
    base.drafts.map((d) => d.fieldKey),
  )!;
  const before = { details: base.details, drafts: base.drafts };
  // Moving cards keeps every problem on its own card.
  const moved = afterEdit(problems, before, { details: base.details, drafts: [base.drafts[1]!, base.drafts[0]!] });
  assert.deepEqual([...moved.byKey.keys()].sort(), ["ad", "soyad"]);
  // Editing the first card drops only its problems.
  const edited = afterEdit(problems, before, { details: base.details, drafts: [{ ...base.drafts[0]!, label: "Ad" }, base.drafts[1]!] });
  assert.deepEqual([...edited.byKey.keys()], ["soyad"]);
  // Removing a card drops its problems; editing the name drops only the name's.
  const removed = afterEdit(problems, before, { details: { ...base.details, name: "Yeni" }, drafts: [base.drafts[0]!] });
  assert.deepEqual([...removed.byKey.keys()], ["ad"]);
  assert.deepEqual(removed.details, { description: "INVALID" });
});

