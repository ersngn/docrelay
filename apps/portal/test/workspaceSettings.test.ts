import assert from "node:assert/strict";
import test from "node:test";

import { createSettingsApi, isSettingsView, isWorkspaceView, settingsFailureOf, type SettingsView, type WorkspaceView } from "../lib/workspaces/settingsApi.ts";
import { canManageSettings, defaultsChanges, fieldErrorKey, workspaceChanges } from "../lib/workspaces/settingsForm.ts";

/*
 * W02-T02 workspace settings (design W02.md §6, ADR-023): the client's requests and failure kinds, and the form rules that
 * decide what is sent. Synthetic values only.
 */
const ID = "01a28d6e-ffc2-7887-ae4c-6d374fb016ba";
const TAG = '"v1.AAAAAAAAAAAAAAAAAAAAAAAA"';
const WORKSPACE: WorkspaceView = { id: ID, name: "Synthetic Studio", status: "active", role: "owner", locale: "tr", timeZone: "Europe/Istanbul", billingCountry: "TR", currency: "TRY", version: "3" };
const SETTINGS: SettingsView = { workspaceId: ID, defaultAccessPolicy: "link_only", defaultReminderPolicyId: null, retentionDays: null, version: "1" };

const json = (status: number, body: unknown, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json", ...headers } });

function recorder(answer: (url: string, init: RequestInit) => Response) {
  const sent: { url: string; method: string; headers: Headers; body: string | null }[] = [];
  const send = (async (input: RequestInfo | URL, init?: RequestInit) => {
    const request = input instanceof Request ? input : new Request(input, init);
    sent.push({ url: request.url, method: request.method, headers: request.headers, body: request.body ? await request.clone().text() : null });
    return answer(request.url, init ?? {});
  }) as typeof fetch;
  return { send, sent };
}

test("only Owner and Admin manage settings (BUS-17 Rol: O/A)", () => {
  assert.deepEqual((["owner", "admin", "member", "viewer"] as const).map(canManageSettings), [true, true, false, false]);
});

test("the workspace form sends only changed members, never billing; NFC- and trim-equal names are no change", () => {
  assert.equal(workspaceChanges(WORKSPACE, { name: "Synthetic Studio", locale: "tr", timeZone: "Europe/Istanbul" }), null);
  assert.equal(workspaceChanges(WORKSPACE, { name: "  Synthetic Studio ", locale: "tr", timeZone: "Europe/Istanbul" }), null);
  const cafe = { ...WORKSPACE, name: "Café" };
  assert.equal(workspaceChanges(cafe, { name: "Café", locale: "tr", timeZone: "Europe/Istanbul" }), null);
  assert.deepEqual(workspaceChanges(WORKSPACE, { name: "Synthetic Studio", locale: "en", timeZone: "Europe/Istanbul" }), { locale: "en" });
  assert.deepEqual(workspaceChanges(WORKSPACE, { name: "New", locale: "tr", timeZone: "Asia/Tokyo" }), { name: "New", timeZone: "Asia/Tokyo" });
  for (const body of [workspaceChanges(WORKSPACE, { name: "New", locale: "en", timeZone: "Asia/Tokyo" })!]) {
    assert.deepEqual(Object.keys(body).sort(), ["locale", "name", "timeZone"]);
  }
});

test("the defaults form sends only the access policy; the reminder default and retention are never sent", () => {
  assert.equal(defaultsChanges(SETTINGS, { defaultAccessPolicy: "link_only" }), null);
  assert.deepEqual(defaultsChanges(SETTINGS, { defaultAccessPolicy: "email_otp" }), { defaultAccessPolicy: "email_otp" });
  assert.deepEqual(Object.keys(defaultsChanges({ ...SETTINGS, retentionDays: 30 }, { defaultAccessPolicy: "email_otp" })!), ["defaultAccessPolicy"]);
});

test("server field codes map to the form's message keys", () => {
  assert.deepEqual(["REQUIRED", "TOO_LONG", "INVALID", "INVALID_FORMAT", "OTHER"].map(fieldErrorKey), ["required", "tooLong", "invalid", "invalid", "invalid"]);
});

test("responses are validated: nullable retention and reminder, decimal versions, known enums", () => {
  assert.ok(isWorkspaceView(WORKSPACE));
  assert.ok(isSettingsView(SETTINGS));
  assert.ok(isSettingsView({ ...SETTINGS, retentionDays: 30, defaultReminderPolicyId: ID }));
  for (const bad of [{ ...SETTINGS, retentionDays: 0 }, { ...SETTINGS, defaultAccessPolicy: "public" }, { ...SETTINGS, version: "0" }, { ...SETTINGS, defaultReminderPolicyId: "x" }]) {
    assert.equal(isSettingsView(bad), false, JSON.stringify(bad));
  }
  assert.equal(isWorkspaceView({ ...WORKSPACE, currency: "EUR" }), false);
});

test("failure kinds come from status and code, never from text", () => {
  const kind = (status: number, body: unknown) => settingsFailureOf(new Response(null, { status }), body).kind;
  assert.equal(kind(403, { code: "FORBIDDEN" }), "forbidden");
  assert.equal(kind(403, { code: "CSRF_INVALID" }), "sessionExpired");
  assert.equal(kind(404, { code: "NOT_FOUND" }), "notFound");
  assert.equal(kind(412, { code: "VERSION_MISMATCH" }), "versionMismatch");
  assert.equal(kind(428, { code: "PRECONDITION_REQUIRED" }), "preconditionRequired");
  assert.deepEqual(settingsFailureOf(new Response(null, { status: 422 }), { code: "DOMAIN_VALIDATION_FAILED", errors: [{ field: "defaultReminderPolicyId", code: "INVALID" }] }),
    { kind: "domainValidation", fields: [{ field: "defaultReminderPolicyId", code: "INVALID" }] });
  assert.equal(kind(400, { code: "VALIDATION_FAILED", errors: [{ field: "timeZone", code: "INVALID" }] }), "validation");
  assert.equal(kind(503, {}), "unavailable");
});

test("a PATCH sends CSRF, the loaded tag as If-Match and only the given body; the answer's tag is returned", async () => {
  const upstream = recorder((url) => url.endsWith("/auth/csrf")
    ? json(200, { token: "csrf-token" })
    : json(200, url.endsWith("/settings") ? SETTINGS : WORKSPACE, { etag: '"v1.BBBBBBBBBBBBBBBBBBBBBBBB"' }));
  const api = createSettingsApi(ID, upstream.send, "https://portal.test");
  const workspace = await api.updateWorkspace({ name: "New" }, TAG, "en");
  assert.equal(workspace.ok, true);
  assert.equal(workspace.ok && workspace.etag, '"v1.BBBBBBBBBBBBBBBBBBBBBBBB"');
  const patch = upstream.sent.find((r) => r.method === "PATCH")!;
  assert.equal(patch.url, `https://portal.test/api/v1/workspaces/${ID}`);
  assert.equal(patch.headers.get("if-match"), TAG);
  assert.equal(patch.headers.get("x-csrf-token"), "csrf-token");
  assert.equal(patch.headers.get("idempotency-key"), null);
  assert.deepEqual(JSON.parse(patch.body!), { name: "New" });

  const settings = await api.updateSettings({ defaultAccessPolicy: "email_otp" }, TAG, "tr");
  assert.equal(settings.ok, true);
  const settingsPatch = upstream.sent.filter((r) => r.method === "PATCH")[1]!;
  assert.equal(settingsPatch.url, `https://portal.test/api/v1/workspaces/${ID}/settings`);
  assert.deepEqual(JSON.parse(settingsPatch.body!), { defaultAccessPolicy: "email_otp" });
  assert.equal(upstream.sent.filter((r) => r.url.endsWith("/auth/csrf")).length, 1); // one token per page
});

test("a 200 without a tag or with an unexpected body is not a success; a thrown fetch is a network failure", async () => {
  const noTag = createSettingsApi(ID, recorder(() => json(200, SETTINGS)).send, "https://portal.test");
  assert.deepEqual(await noTag.settings("en"), { ok: false, failure: { kind: "unexpected" }, requestSent: true });
  const badBody = createSettingsApi(ID, recorder(() => json(200, { ...SETTINGS, defaultAccessPolicy: "x" }, { etag: TAG })).send, "https://portal.test");
  assert.deepEqual(await badBody.settings("en"), { ok: false, failure: { kind: "unexpected" }, requestSent: true });
  const down = createSettingsApi(ID, (async () => { throw new TypeError("offline"); }) as typeof fetch, "https://portal.test");
  assert.deepEqual(await down.workspace("en"), { ok: false, failure: { kind: "network" }, requestSent: true });
  assert.deepEqual(await down.updateWorkspace({ name: "x" }, TAG, "en"), { ok: false, failure: { kind: "network" }, requestSent: false });
});
