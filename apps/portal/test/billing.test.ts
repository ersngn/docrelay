import assert from "node:assert/strict";
import { test } from "node:test";

import { readSubscription, readUsage, type Usage } from "../lib/billing/billingReads.ts";
import { billingState, canViewBilling, fillPercent, formatInstant, formatQuantity, meters } from "../lib/billing/usage.ts";
import { workspaceOperation } from "../lib/api/workspacesGateway.ts";

/*
 * B01-T03 portal units (design §5.9, OD-B01-8; UI-1..UI-5 with e2e-identity/billing.spec.ts): the server-side billing reads
 * (contract shapes only, every other answer unavailable), the usage view model (fixed order, committed + reserved, decimal
 * gigabytes, over the limit) and the role rule. Synthetic values only.
 */

const API = "https://api.docrelay.test";
const ID = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b";
const SESSION = "CfDJ8_session-value";

function recorder(answer: () => Response | Promise<Response>) {
  const sent: { url: string; init: RequestInit }[] = [];
  const send = (async (input: RequestInfo | URL, init?: RequestInit) => {
    sent.push({ url: String(input), init: init ?? {} });
    return answer();
  }) as typeof fetch;
  return { send, sent };
}

const json = (status: number, body: unknown) => new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });
const context = (send: typeof fetch) => ({ cookieValue: SESSION, incoming: new Headers({ "accept-language": "tr", authorization: "Bearer x" }), apiOrigin: API, send });

const SUBSCRIPTION = { id: ID, status: "trialing", priceId: ID, periodEnd: "2027-01-03T09:30:00.123456Z", cancelAtPeriodEnd: false, graceUntil: null, version: "1" };
const USAGE = {
  items: [
    { dimension: "storage_bytes", limit: 25_000_000_000, committed: 1_000_000_000, reserved: 500_000_000 },
    { dimension: "seats", limit: 3, committed: 1, reserved: 0 },
    { dimension: "active_collections", limit: 75, committed: 0, reserved: 2 },
  ],
  asOf: "2026-12-20T10:00:00.5Z",
};

test("readSubscription reads the contract shape through the session cookie only, and maps every other answer", async () => {
  const ok = recorder(() => json(200, SUBSCRIPTION));
  assert.deepEqual(await readSubscription(context(ok.send), ID.toUpperCase()), { status: "ok", value: { status: "trialing", periodEnd: SUBSCRIPTION.periodEnd } });
  assert.equal(ok.sent[0]!.url, `${API}/api/v1/workspaces/${ID}/billing/subscription`);
  const headers = new Headers(ok.sent[0]!.init.headers);
  assert.equal(headers.get("cookie"), `__Host-dr-business=${SESSION}`);
  assert.equal(headers.get("accept-language"), "tr");
  assert.equal(headers.get("authorization"), null, "no other incoming header is forwarded");
  assert.equal(ok.sent[0]!.init.cache, "no-store");

  const read = (status: number, body: unknown = {}) => readSubscription(context(recorder(() => json(status, body)).send), ID);
  assert.deepEqual(await read(404), { status: "none" }); // not provisioned yet
  assert.deepEqual(await read(403, { code: "FORBIDDEN" }), { status: "forbidden" });
  assert.deepEqual(await read(401), { status: "signedOut" });
  assert.deepEqual(await read(500), { status: "unavailable" });
  assert.deepEqual(await read(200, { ...SUBSCRIPTION, status: "free" }), { status: "unavailable" });
  assert.deepEqual(await read(200, { ...SUBSCRIPTION, periodEnd: "tomorrow" }), { status: "unavailable" });
  assert.deepEqual(await read(200, { ...SUBSCRIPTION, periodEnd: null, status: "expired" }), { status: "ok", value: { status: "expired", periodEnd: null } });
  assert.deepEqual(await readSubscription(context(recorder(() => json(200, SUBSCRIPTION)).send), "../usage"), { status: "none" });
  assert.deepEqual(await readSubscription({ ...context(recorder(() => json(200, SUBSCRIPTION)).send), cookieValue: undefined }, ID), { status: "signedOut" });
});

test("readUsage accepts exactly the UsageView shape; a malformed answer is unavailable, never zero usage", async () => {
  const read = (status: number, body: unknown = {}) => readUsage(context(recorder(() => json(status, body)).send), ID);
  assert.deepEqual(await read(200, USAGE), { status: "ok", value: USAGE });
  assert.deepEqual(await read(200, { items: [], asOf: USAGE.asOf }), { status: "ok", value: { items: [], asOf: USAGE.asOf } });
  assert.deepEqual(await read(403, { code: "FORBIDDEN" }), { status: "forbidden" });
  assert.deepEqual(await read(404), { status: "none" });
  const item = USAGE.items[1]!;
  for (const bad of [
    { ...USAGE, asOf: "now" },
    { ...USAGE, items: [...USAGE.items, item] }, // four items
    { ...USAGE, items: [item, item, USAGE.items[0]!] }, // a dimension twice
    { ...USAGE, items: [{ ...item, dimension: "pages" }] },
    { ...USAGE, items: [{ ...item, committed: -1 }] },
    { ...USAGE, items: [{ ...item, reserved: 1.5 }] },
    { ...USAGE, items: [{ ...item, limit: 2 ** 53 }] }, // beyond the exact integer range of a number
    { ...USAGE, items: [{ ...item, limit: "3" }] },
    { ...USAGE, items: [item] }, // a partial answer (security review L-1)
    { ...USAGE, items: USAGE.items.slice(0, 2) },
    { items: "none", asOf: USAGE.asOf },
    null,
  ]) {
    assert.deepEqual(await read(200, bad), { status: "unavailable" }, JSON.stringify(bad));
  }
});

test("UI-1/UI-2: meters come in one order, count committed + reserved, show decimal gigabytes and say when over the limit", () => {
  const en = meters(USAGE as Usage, "en");
  assert.deepEqual(en.map((m) => m.dimension), ["seats", "active_collections", "storage_bytes"]);
  assert.deepEqual(en.map((m) => [m.used, m.limit, m.over]), [[1, 3, false], [2, 75, false], [1_500_000_000, 25_000_000_000, false]]);
  assert.deepEqual(en.map((m) => [m.usedText, m.limitText, m.reservedText]), [["1", "3", "0"], ["2", "75", "2"], ["1.5 GB", "25 GB", "0.5 GB"]]);
  assert.deepEqual(meters(USAGE as Usage, "tr").map((m) => m.usedText), ["1", "2", "1,5 GB"]);

  // Above 100 %: only the bounded existing-delivery allowance can reach it (limit × 1.10 at most).
  const over = meters({ items: [{ dimension: "storage_bytes", limit: 25_000_000_000, committed: 26_000_000_000, reserved: 1_500_000_000 }], asOf: USAGE.asOf }, "en")[0]!;
  assert.equal(over.over, true);
  assert.equal(fillPercent(over), 100);
  assert.equal(over.usedText, "27.5 GB");
  const at = meters({ items: [{ dimension: "seats", limit: 3, committed: 2, reserved: 1 }], asOf: USAGE.asOf }, "en")[0]!;
  assert.deepEqual([at.over, fillPercent(at)], [false, 100]);
  const zero = meters({ items: [{ dimension: "active_collections", limit: 0, committed: 0, reserved: 0 }], asOf: USAGE.asOf }, "en")[0]!;
  assert.deepEqual([zero.over, fillPercent(zero)], [false, 0]);
  assert.equal(formatQuantity("storage_bytes", 1_234_567_890, "en"), "1.23 GB");
});

test("UI-3: billing states from the two reads; a failed or inconsistent read is unavailable", () => {
  const sub = { status: "ok" as const, value: { status: "trialing" as const, periodEnd: SUBSCRIPTION.periodEnd } };
  const usage = { status: "ok" as const, value: USAGE as Usage };
  const empty = { status: "ok" as const, value: { items: [], asOf: USAGE.asOf } };
  assert.equal(billingState(sub, usage).kind, "ready");
  assert.equal(billingState({ status: "none" }, empty).kind, "unprovisioned");
  assert.equal(billingState({ status: "forbidden" }, usage).kind, "forbidden");
  assert.equal(billingState(sub, { status: "forbidden" }).kind, "forbidden");
  for (const [s, u] of [[sub, empty], [{ status: "none" as const }, usage], [{ status: "unavailable" as const }, usage], [sub, { status: "unavailable" as const }], [sub, { status: "signedOut" as const }]] as const) {
    assert.equal(billingState(s, u).kind, "unavailable");
  }
});

test("UI-1: the trial end is shown in the workspace time zone with the zone, and in UTC if the zone is unknown", () => {
  assert.match(formatInstant("2027-01-03T09:30:00Z", "en", "Europe/Istanbul"), /Jan 3, 2027.*12:30.*GMT\+3/);
  assert.match(formatInstant("2027-01-03T09:30:00Z", "tr", "Europe/Istanbul"), /03\.01\.2027.*12:30/);
  assert.match(formatInstant("2027-01-03T09:30:00Z", "en", "Mars/Olympus"), /9:30.*UTC/);
});

test("UI-4: billing is shown to Owner and Admin only (presentation; the API answers others 403), and never through the browser gateway", () => {
  assert.deepEqual((["owner", "admin", "member", "viewer"] as const).map(canViewBilling), [true, true, false, false]);
  // The reads are server-side only: the browser's same-origin gateway does not forward any billing operation.
  for (const resource of ["subscription", "usage", "prices", "checkout"]) {
    assert.equal(workspaceOperation("GET", [ID, "billing", resource], new URLSearchParams()), null, resource);
  }
});
