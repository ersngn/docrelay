import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";

import { forwardWorkspacesRequest, workspaceOperation, workspaceResponseHeaders } from "../lib/api/workspacesGateway.ts";
import { productionPorts } from "../lib/guards/ports.ts";
import { parseThemeCookie, resolvedTheme, themeCookie } from "../lib/theme.ts";
import { COUNTRY_CODES, TIME_ZONES } from "../lib/workspaces/referenceData.ts";
import { fingerprintOf, forgetOtherUsers, forgetRetry, keyFor, RETRY_WINDOW_MS } from "../lib/workspaces/retryMemory.ts";
import { readDirectory, readWorkspace } from "../lib/workspaces/workspaceReads.ts";

/* W01 portal units: the Workspaces BFF, the server reads, the reload-safe retry memory (D-19), the theme helpers (D-14). */

const API = "https://api.docrelay.test";
const ID = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b";
const SAMPLE_OPERATION = "w01-0123456789abcdef0123";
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

// ---------- BFF allow-list ----------

test("the workspaces gateway allow-lists exactly the W01 and W02 operations and their query shapes", () => {
  const q = (s = "") => new URLSearchParams(s);
  assert.deepEqual(workspaceOperation("GET", [], q()), { kind: "list", query: "" });
  assert.deepEqual(workspaceOperation("get", [], q("limit=25&cursor=abc_DEF-1")), { kind: "list", query: "limit=25&cursor=abc_DEF-1" });
  assert.deepEqual(workspaceOperation("POST", [], q()), { kind: "create" });
  assert.deepEqual(workspaceOperation("GET", [ID.toUpperCase()], q()), { kind: "get", id: ID });
  // W02 (ADR-023): updateWorkspace, getWorkspaceSettings, updateWorkspaceSettings.
  assert.deepEqual(workspaceOperation("PATCH", [ID.toUpperCase()], q()), { kind: "update", id: ID });
  assert.deepEqual(workspaceOperation("GET", [ID, "settings"], q()), { kind: "settings.get", id: ID });
  assert.deepEqual(workspaceOperation("patch", [ID, "settings"], q()), { kind: "settings.update", id: ID });
  for (const [method, segments, search] of [
    ["GET", [], "limit=0"], ["GET", [], "limit=101"], ["GET", [], "limit=1e2"], ["GET", [], "limit=25&limit=26"], ["GET", [], "cursor=a%2Fb"],
    ["GET", [], "other=1"], ["GET", [], "cursor="], ["POST", [], "x=1"], ["POST", [ID], ""], ["DELETE", [], ""], ["PATCH", [], ""], ["HEAD", [], ""],
    ["OPTIONS", [], ""], ["GET", ["not-a-uuid"], ""], ["GET", ["..", "auth", "session"], ""], ["GET", [ID], "x=1"],
    ["PATCH", [ID], "x=1"], ["PUT", [ID], ""], ["DELETE", [ID], ""], ["PATCH", ["not-a-uuid"], ""],
    ["GET", [ID, "settings"], "x=1"], ["PATCH", [ID, "settings"], "x=1"], ["PUT", [ID, "settings"], ""], ["POST", [ID, "settings"], ""],
    ["DELETE", [ID, "settings"], ""], ["GET", [ID, "settings", "data"], ""], ["PATCH", [ID, "settings", "x"], ""], ["GET", ["not-a-uuid", "settings"], ""],
    ["PUT", [ID, "retention"], ""], ["GET", [ID, "Settings"], ""],
  ] as const) {
    assert.equal(workspaceOperation(method, [...segments], q(search)), null, `${method} /${segments.join("/")}?${search}`);
  }
});

test("W02: the two PATCHes forward one strong If-Match and the JSON body, no Idempotency-Key and no Location; the settings read forwards neither", async () => {
  const etag = '"v1.AAAAAAAAAAAAAAAAAAAAAAAA"';
  for (const [segments, path] of [[[ID], `/api/v1/workspaces/${ID}`], [[ID, "settings"], `/api/v1/workspaces/${ID}/settings`]] as const) {
    const upstream = recorder(() => json(200, { id: ID }, { etag, location: `/api/v1/workspaces/${ID}` }));
    const request = new Request(`https://portal.test${path}`, {
      method: "PATCH",
      body: JSON.stringify({ name: "x" }),
      headers: { "content-type": "application/json", "if-match": etag, "idempotency-key": SAMPLE_OPERATION, "x-csrf-token": "t", origin: "https://portal.test" },
    });
    const response = await forwardWorkspacesRequest(request, [...segments], { apiOrigin: API, fetch: upstream.send });
    assert.equal(response.status, 200);
    assert.equal(upstream.sent.length, 1);
    assert.equal(upstream.sent[0]!.url, `${API}${path}`);
    assert.equal(upstream.sent[0]!.init.method, "PATCH");
    const sent = new Headers(upstream.sent[0]!.init.headers);
    assert.equal(sent.get("if-match"), etag);
    assert.equal(sent.get("idempotency-key"), null); // the contract takes none
    assert.equal(new TextDecoder().decode(upstream.sent[0]!.init.body as Uint8Array), JSON.stringify({ name: "x" }));
    assert.equal(response.headers.get("etag"), etag);
    assert.equal(response.headers.get("location"), null); // nothing is created
  }

  // A weak tag, a list or a wildcard is not forwarded: the API answers 428 itself.
  for (const tag of [`W/${etag}`, `${etag}, "b"`, "*"]) {
    const upstream = recorder(() => json(428, {}));
    await forwardWorkspacesRequest(new Request(`https://portal.test/api/v1/workspaces/${ID}/settings`, {
      method: "PATCH", body: "{}", headers: { "content-type": "application/json", "if-match": tag },
    }), [ID, "settings"], { apiOrigin: API, fetch: upstream.send });
    assert.equal(new Headers(upstream.sent[0]!.init.headers).get("if-match"), null, tag);
  }

  // The settings read: GET, no body, no If-Match, no content type.
  const upstream = recorder(() => json(200, {}, { etag }));
  const read = await forwardWorkspacesRequest(new Request(`https://portal.test/api/v1/workspaces/${ID}/settings`, { headers: { "if-match": etag, "content-type": "application/json" } }),
    [ID, "settings"], { apiOrigin: API, fetch: upstream.send });
  assert.equal(read.status, 200);
  assert.equal(upstream.sent[0]!.init.method, "GET");
  assert.equal(upstream.sent[0]!.init.body, undefined);
  const sent = new Headers(upstream.sent[0]!.init.headers);
  assert.equal(sent.get("if-match"), null);
  assert.equal(sent.get("content-type"), null);

  // A non-JSON body to a PATCH never reaches the API.
  const refused = recorder(() => json(200, {}));
  assert.equal((await forwardWorkspacesRequest(new Request(`https://portal.test/api/v1/workspaces/${ID}`, {
    method: "PATCH", body: "name=x", headers: { "content-type": "application/x-www-form-urlencoded", "if-match": etag },
  }), [ID], { apiOrigin: API, fetch: refused.send })).status, 415);
  assert.equal(refused.sent.length, 0);
});

test("a creation forwards only the reviewed headers, the two API cookies and a well-formed Idempotency-Key, once", async () => {
  const upstream = recorder(() => json(201, { id: ID }, { location: `/api/v1/workspaces/${ID}`, etag: '"e"', "set-cookie": "__Host-dr-business=evil; Path=/" }));
  const request = new Request("https://portal.test/api/v1/workspaces", {
    method: "POST",
    body: JSON.stringify({ name: "x" }),
    headers: {
      "content-type": "application/json", "idempotency-key": SAMPLE_OPERATION, "x-csrf-token": "t", origin: "https://portal.test", authorization: "Bearer no",
      host: "evil.test", cookie: `__Host-dr-business=${SESSION}; __Host-dr-csrf=csrf_1; tracking=1`,
    },
  });
  const response = await forwardWorkspacesRequest(request, [], { apiOrigin: API, fetch: upstream.send });
  assert.equal(response.status, 201);
  assert.equal(upstream.sent.length, 1);
  const sent = new Headers(upstream.sent[0]!.init.headers);
  assert.equal(upstream.sent[0]!.url, `${API}/api/v1/workspaces`);
  assert.equal(sent.get("idempotency-key"), SAMPLE_OPERATION);
  assert.equal(sent.get("cookie"), `__Host-dr-csrf=csrf_1; __Host-dr-business=${SESSION}`);
  assert.equal(sent.get("authorization"), null);
  assert.equal(sent.get("host"), null);
  assert.equal(response.headers.get("location"), `/api/v1/workspaces/${ID}`);
  assert.equal(response.headers.get("etag"), '"e"');
  assert.equal(response.headers.get("set-cookie"), null); // never from these routes
  assert.equal(response.headers.get("cache-control"), "no-store");
});

test("the gateway refuses a missing or malformed key, a wrong media type and an unknown route without calling the API", async () => {
  const upstream = recorder(() => json(201, {}));
  const post = (headers: Record<string, string>) => new Request("https://portal.test/api/v1/workspaces", { method: "POST", body: "{}", headers });
  assert.equal((await forwardWorkspacesRequest(post({ "content-type": "application/json" }), [], { apiOrigin: API, fetch: upstream.send })).status, 400);
  assert.equal((await forwardWorkspacesRequest(post({ "content-type": "application/json", "idempotency-key": "short" }), [], { apiOrigin: API, fetch: upstream.send })).status, 400);
  assert.equal((await forwardWorkspacesRequest(post({ "content-type": "application/json", "idempotency-key": "has space in it 0123" }), [], { apiOrigin: API, fetch: upstream.send })).status, 400);
  assert.equal((await forwardWorkspacesRequest(post({ "content-type": "text/plain", "idempotency-key": SAMPLE_OPERATION }), [], { apiOrigin: API, fetch: upstream.send })).status, 415);
  assert.equal((await forwardWorkspacesRequest(new Request("https://portal.test/api/v1/workspaces/x/members"), ["x", "members"], { apiOrigin: API, fetch: upstream.send })).status, 404);
  assert.equal((await forwardWorkspacesRequest(new Request("https://portal.test/api/v1/workspaces", { method: "OPTIONS" }), [], { apiOrigin: API, fetch: upstream.send })).status, 404);
  assert.equal((await forwardWorkspacesRequest(new Request("https://portal.test/api/v1/workspaces"), [], { apiOrigin: "not an origin", fetch: upstream.send })).status, 503);
  assert.equal(upstream.sent.length, 0);
});

test("an unreachable API is a 503 and a creation is never retried", async () => {
  let calls = 0;
  const failing = (async () => {
    calls++;
    throw new TypeError("network");
  }) as typeof fetch;
  const request = new Request("https://portal.test/api/v1/workspaces", { method: "POST", body: "{}", headers: { "content-type": "application/json", "idempotency-key": SAMPLE_OPERATION } });
  assert.equal((await forwardWorkspacesRequest(request, [], { apiOrigin: API, fetch: failing })).status, 503);
  assert.equal(calls, 1);
});

test("only a concrete workspace Location is forwarded", () => {
  assert.equal(workspaceResponseHeaders(new Headers({ location: "https://evil.test/x" })).get("location"), null);
  assert.equal(workspaceResponseHeaders(new Headers({ location: "/api/v1/workspaces/{workspaceId}" })).get("location"), null);
  assert.equal(workspaceResponseHeaders(new Headers({ location: `/api/v1/workspaces/${ID}`, "retry-after": "2" })).get("retry-after"), "2");
});

// ---------- server reads ----------

const context = (send: typeof fetch, cookieValue: string | undefined = SESSION) =>
  ({ cookieValue, incoming: new Headers({ "x-forwarded-for": "203.0.113.9", cookie: "other=1", authorization: "Bearer no", "accept-language": "tr" }), apiOrigin: API, send });

test("server reads send only the session cookie and the edge's client headers", async () => {
  const upstream = recorder(() => json(200, { items: [], nextCursor: null }));
  assert.deepEqual(await readDirectory(context(upstream.send), { limit: 25 }), { status: "ok", value: { items: [], nextCursor: null } });
  const sent = new Headers(upstream.sent[0]!.init.headers);
  assert.equal(upstream.sent[0]!.url, `${API}/api/v1/workspaces?limit=25`);
  assert.equal(sent.get("cookie"), `__Host-dr-business=${SESSION}`);
  assert.equal(sent.get("x-forwarded-for"), "203.0.113.9");
  assert.equal(sent.get("accept-language"), "tr");
  assert.equal(sent.get("authorization"), null);
  assert.equal(upstream.sent[0]!.init.cache, "no-store");
});

test("a failed or malformed directory read is unavailable, never an empty list", async () => {
  for (const answer of [() => json(503, {}), () => json(404, {}), () => json(200, { items: "x", nextCursor: null }), () => json(200, { items: [{ id: ID }], nextCursor: null }), () => new Response("not json", { status: 200 })]) {
    assert.deepEqual(await readDirectory(context(recorder(answer).send)), { status: "unavailable" });
  }
  assert.deepEqual(await readDirectory(context(recorder(() => json(401, {})).send)), { status: "signedOut" });
  assert.deepEqual(await readDirectory(context(recorder(() => json(200, {})).send, "")), { status: "signedOut" });
  const failing = (async () => {
    throw new TypeError("network");
  }) as typeof fetch;
  assert.deepEqual(await readDirectory(context(failing)), { status: "unavailable" });
});

test("a workspace read trusts only a well-formed active answer for the requested id", async () => {
  const good = { id: ID, name: "Acme", role: "owner", locale: "tr", status: "active", timeZone: "Europe/Istanbul" };
  assert.deepEqual(await readWorkspace(context(recorder(() => json(200, good)).send), ID), { status: "ok", value: { id: ID, name: "Acme", role: "owner", locale: "tr", timeZone: "Europe/Istanbul" } });
  assert.deepEqual(await readWorkspace(context(recorder(() => json(404, {})).send), ID), { status: "none" });
  assert.deepEqual(await readWorkspace(context(recorder(() => json(200, { ...good, id: "0193a1b2-c3d4-7e5f-8a9b-000000000000" })).send), ID), { status: "unavailable" });
  assert.deepEqual(await readWorkspace(context(recorder(() => json(200, { ...good, role: "root" })).send), ID), { status: "unavailable" });
  assert.deepEqual(await readWorkspace(context(recorder(() => json(200, { ...good, status: "suspended" })).send), ID), { status: "unavailable" });
  assert.deepEqual(await readWorkspace(context(recorder(() => json(200, { ...good, timeZone: undefined })).send), ID), { status: "unavailable" });
  assert.deepEqual(await readWorkspace(context(recorder(() => json(200, { ...good, timeZone: "Europe/<b>" })).send), ID), { status: "unavailable" });
  const upstream = recorder(() => json(200, good));
  assert.deepEqual(await readWorkspace(context(upstream.send), "../auth/session"), { status: "none" });
  assert.equal(upstream.sent.length, 0); // a malformed selector never reaches the API
});

test("the business membership port maps the API's answer and never invents a membership", async () => {
  const signedIn = async () => ({ status: "signedIn" as const, userId: ID, expiresAt: "x" });
  const ports = (read: Parameters<typeof productionPorts>[1]) => productionPorts(signedIn, read).business;
  assert.deepEqual(await ports(async () => ({ status: "ok", value: { id: ID, name: "Acme", role: "admin", locale: "en", timeZone: "UTC" } })).workspaceMembership(ID),
    { status: "ok", value: { workspaceId: ID, name: "Acme", role: "admin" } });
  assert.deepEqual(await ports(async () => ({ status: "none" })).workspaceMembership(ID), { status: "none" });
  assert.deepEqual(await ports(async () => ({ status: "signedOut" })).workspaceMembership(ID), { status: "unavailable" });
  assert.deepEqual(await ports(async () => ({ status: "unavailable" })).workspaceMembership(ID), { status: "unavailable" });
});

// ---------- reload-safe retry memory (D-19) ----------

function memoryStorage() {
  const values = new Map<string, string>();
  return {
    values,
    getItem: (k: string) => values.get(k) ?? null,
    setItem: (k: string, v: string) => void values.set(k, v),
    removeItem: (k: string) => void values.delete(k),
  };
}

test("the same user and payload reuse the key; another payload, user or an expired entry get a new one", async () => {
  const storage = memoryStorage();
  const fp = await fingerprintOf({ name: " Çağrı ", billingCountry: "TR", locale: "tr", timeZone: "Europe/Istanbul" });
  assert.equal(fp, await fingerprintOf({ name: "Çağrı", billingCountry: "TR", locale: "tr", timeZone: "Europe/Istanbul" })); // NFC-trimmed
  let n = 0;
  const next = () => `generated-key-${String(++n).padStart(8, "0")}`;
  const first = keyFor("user-a", fp, 1_000, storage, next);
  assert.equal(keyFor("user-a", fp, 2_000, storage, next), first); // reload, same payload
  const other = await fingerprintOf({ name: "Other", billingCountry: "TR", locale: "tr", timeZone: "Europe/Istanbul" });
  const changed = keyFor("user-a", other, 3_000, storage, next);
  assert.notEqual(changed, first); // a new logical operation
  assert.notEqual(keyFor("user-b", other, 4_000, storage, next), changed); // never another user's key
  const latest = keyFor("user-b", other, 5_000, storage, next);
  assert.notEqual(keyFor("user-b", other, 5_000 + RETRY_WINDOW_MS, storage, next), latest); // spent after the window
});

test("retry metadata holds no form text and is cleared on success, sign-out and a user change", async () => {
  const storage = memoryStorage();
  const fp = await fingerprintOf({ name: "Secret Clinic Name", billingCountry: "TR", locale: "tr", timeZone: "Europe/Istanbul" });
  keyFor("user-a", fp, 1_000, storage, () => "generated-key-00000001");
  const stored = [...storage.values.values()].join("");
  assert.doesNotMatch(stored, /Secret|Clinic|Europe|"TR"/);
  assert.deepEqual(Object.keys(JSON.parse(stored)).sort(), ["at", "fingerprint", "key", "user", "v"]);
  forgetOtherUsers("user-a", storage);
  assert.equal(storage.values.size, 1);
  forgetOtherUsers("user-b", storage);
  assert.equal(storage.values.size, 0);
  keyFor("user-a", fp, 1_000, storage, () => "generated-key-00000002");
  forgetRetry(storage);
  assert.equal(storage.values.size, 0);
});

test("missing, blocked or corrupt storage still yields a key and never throws", async () => {
  const fp = await fingerprintOf({ name: "x", billingCountry: "TR", locale: "tr", timeZone: "Etc/UTC" });
  assert.equal(keyFor("u", fp, 1, null, () => "generated-key-00000003"), "generated-key-00000003");
  const throwing = { getItem: () => { throw new Error("blocked"); }, setItem: () => { throw new Error("full"); }, removeItem: () => { throw new Error("x"); } };
  assert.equal(keyFor("u", fp, 1, throwing, () => "generated-key-00000004"), "generated-key-00000004");
  forgetRetry(throwing);
  const corrupt = memoryStorage();
  corrupt.setItem("dr-workspace-create", "{not json");
  assert.equal(keyFor("u", fp, 1, corrupt, () => "generated-key-00000005"), "generated-key-00000005");
});

// ---------- theme (D-14) ----------

test("the theme cookie holds only light or dark; anything else is System", () => {
  assert.equal(parseThemeCookie(""), "system");
  assert.equal(parseThemeCookie("dr-theme=dark"), "dark");
  assert.equal(parseThemeCookie("a=1; dr-theme=light; b=2"), "light");
  for (const invalid of ["dr-theme=DARK", "dr-theme=system", "dr-theme=dark;", "dr-theme=<script>", "xdr-theme=dark", "dr-theme="]) {
    assert.equal(parseThemeCookie(invalid), invalid === "dr-theme=dark;" ? "dark" : "system", invalid);
  }
  assert.equal(themeCookie("dark", true), "dr-theme=dark; Max-Age=31536000; Path=/; SameSite=Lax; Secure");
  assert.equal(themeCookie("system", false), "dr-theme=; Max-Age=0; Path=/; SameSite=Lax");
  assert.equal(resolvedTheme("system", true), "dark");
  assert.equal(resolvedTheme("system", false), "light");
  assert.equal(resolvedTheme("light", true), "light");
});

test("the before-paint script applies the same rule and reads nothing but the theme cookie", () => {
  const script = readFileSync(new URL("../public/theme-init.js", import.meta.url), "utf8");
  assert.match(script, /dr-theme=\(light\|dark\)/);
  assert.match(script, /prefers-color-scheme: dark/);
  assert.doesNotMatch(script, /localStorage|sessionStorage|fetch|XMLHttpRequest|eval|innerHTML/);
});

// ---------- reference data parity ----------

test("the portal's country and time-zone lists equal the server's pinned files exactly", () => {
  const read = (name: string) =>
    readFileSync(new URL(`../../../src/Modules/Workspaces/DocRelay.Workspaces.Domain/ReferenceData/${name}.txt`, import.meta.url), "utf8")
      .split("\n").map((line) => line.trim()).filter((line) => line !== "" && !line.startsWith("#"));
  assert.deepEqual([...COUNTRY_CODES], read("countries"));
  assert.deepEqual([...TIME_ZONES], read("time-zones"));
  assert.ok(COUNTRY_CODES.includes("TR") && TIME_ZONES.includes("Europe/Istanbul") && !TIME_ZONES.includes("Asia/Istanbul"));
});

test("every error boundary renders ErrorRecovery, which applies the stored theme itself (TH-15)", () => {
  // global-error replaces the root layout only when the root layout itself fails, which no fixture can trigger, and Next.js
  // renders it in the browser, where its <script> element never runs: like every boundary it relies on ErrorRecovery,
  // whose effect the browser test exercises on the runtime error page (e2e/theme.spec.ts).
  const recovery = readFileSync(new URL("../components/ErrorRecovery.tsx", import.meta.url), "utf8");
  assert.match(recovery, /applyTheme\(parseThemeCookie\(document\.cookie\)\)/);
  for (const file of ["../app/global-error.tsx", "../app/[locale]/error.tsx", "../app/[locale]/(business)/w/[workspaceId]/error.tsx",
    "../app/[locale]/(recipient)/r/(session)/error.tsx", "../app/[locale]/(platform)/ops/error.tsx"]) {
    assert.match(readFileSync(new URL(file, import.meta.url), "utf8"), /<ErrorRecovery\b/, file);
  }
});
