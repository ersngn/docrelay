import assert from "node:assert/strict";
import { test } from "node:test";

import { gatedReadsInFlight } from "../lib/api/templateTransport.ts";
import { forwardWorkspacesRequest, workspaceOperation, workspaceResponseHeaders } from "../lib/api/workspacesGateway.ts";

/*
 * T02-T02 gateway units: the Templates operations on the allow-list (nine; twelve with T03-T02), and the route-specific transport
 * (lib/api/templateTransport.ts). GW-1 and GW-2 are the T02 revision-7 rows (T02-T02.md §5); every stream here is
 * synthetic and generated lazily, so a test can tell how much the gateway pulled.
 */

const API = "https://api.docrelay.test";
const W = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b";
const T = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a60";
const V = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a61";
const KEY = "t02t02-sample-operation-01";
const TAG = '"tpl-7"';
const MiB = 1024 * 1024;
const CHUNK = 64 * 1024;
const FAST = { uploadMs: 2_000, preHeaderMs: 2_000, responseMs: 2_000 };

const base = `https://portal.test/api/v1/workspaces/${W}/templates`;
const segments = (url: string) => new URL(url).pathname.split("/").slice(4);
const cookie = (session: string) => ({ cookie: `__Host-dr-business=${session}` });

/** A lazily generated stream of `chunks` chunks; `pulls` counts how many the consumer asked for. */
function source(chunks: number, size = CHUNK, fail?: number) {
  const state = { pulls: 0, cancelled: false };
  const stream = new ReadableStream<Uint8Array>(
    {
      pull(controller) {
        state.pulls++;
        if (fail !== undefined && state.pulls > fail) controller.error(new Error("reset"));
        else if (state.pulls > chunks) controller.close();
        else controller.enqueue(new Uint8Array(size).fill(0x20));
      },
      cancel() {
        state.cancelled = true;
      },
    },
    { highWaterMark: 0 },
  );
  return { stream, state };
}

/** A stream that never produces data and errors when `signal` aborts (an upstream that stopped sending). */
function stalled(signal: AbortSignal | null | undefined) {
  return new ReadableStream<Uint8Array>({
    pull: (controller) =>
      new Promise<void>((resolve) => {
        signal?.addEventListener("abort", () => {
          controller.error(new Error("aborted"));
          resolve();
        });
      }),
  });
}

function recorder(answer: (init: RequestInit) => Response | Promise<Response>) {
  const sent: { url: string; init: RequestInit }[] = [];
  const send = (async (input: RequestInfo | URL, init?: RequestInit) => {
    sent.push({ url: String(input), init: init ?? {} });
    return answer(init ?? {});
  }) as typeof fetch;
  return { send, sent };
}

const forward = (request: Request, send: typeof fetch, deadlines = FAST) =>
  forwardWorkspacesRequest(request, segments(request.url), { apiOrigin: API, fetch: send, templateDeadlines: deadlines });

test("exactly the twelve Templates operations are allow-listed, with their documented query shapes", () => {
  const op = (method: string, url: string) => workspaceOperation(method, segments(url), new URL(url).searchParams)?.kind ?? null;
  assert.equal(op("GET", `${base}?limit=25&search=tedarik%C3%A7i&status=archived&cursor=abc_-1`), "templates.list");
  assert.equal(op("POST", base), "templates.create");
  assert.equal(op("GET", `${base}/${T}`), "templates.get");
  assert.equal(op("PATCH", `${base}/${T}`), "templates.update");
  assert.equal(op("GET", `${base}/${T}/versions?limit=10&cursor=abc`), "templates.versions");
  assert.equal(op("GET", `${base}/${T}/versions/${V}`), "templates.version");
  assert.equal(op("POST", `${base}/${T}/draft`), "templates.createDraft");
  assert.equal(op("GET", `${base}/${T}/draft`), "templates.draft");
  assert.equal(op("PUT", `${base}/${T}/draft`), "templates.replaceFields");
  assert.equal(op("POST", `${base}/${T}/draft/publish`), "templates.publish");
  assert.equal(op("POST", `${base}/${T}/archive`), "templates.archive");
  assert.equal(op("POST", `${base}/${T}/duplicate`), "templates.duplicate");
  for (const [method, url] of [
    ["GET", `${base}?status=deleted`],
    ["GET", `${base}?category=x`],
    ["GET", `${base}?limit=101`],
    ["GET", `${base}?limit=5&limit=6`],
    ["GET", `${base}/${T}/versions?search=x`],
    ["GET", `${base}/${T}?x=1`],
    ["POST", `${base}?x=1`],
    ["DELETE", `${base}/${T}`],
    ["PUT", `${base}/${T}`],
    ["GET", `${base}/${T}/draft/publish`],
    ["PUT", `${base}/${T}/draft/publish`],
    ["POST", `${base}/${T}/draft/publish?x=1`],
    ["POST", `${base}/${T}/publish`],
    ["POST", `${base}/${T}/versions/${V}/publish`],
    ["GET", `${base}/${T}/archive`],
    ["POST", `${base}/${T}/archive?x=1`],
    ["POST", `${base}/${T}/restore`],
    ["POST", `${base}/${T}/unarchive`],
    ["DELETE", `${base}/${T}/archive`],
    ["GET", `${base}/${T}/duplicate`],
    ["POST", `${base}/${T}/duplicate/x`],
    ["POST", `${base}/not-a-uuid/archive`],
    ["POST", `${base}/not-a-uuid/draft/publish`],
    ["GET", `${base}/not-a-uuid`],
    ["GET", `${base}/${T}/versions/not-a-uuid`],
    ["PATCH", `${base}/${T}/draft`],
  ] as const) {
    assert.equal(op(method, url), null, `${method} ${url}`);
  }
});

test("writes forward only a well-formed key and a single strong If-Match; Location only for what was created", async () => {
  const upstream = recorder(() => new Response("{}", { status: 201, headers: { location: `/api/v1/workspaces/${W}/templates/${T}/draft`, etag: TAG } }));
  const draft = new Request(`${base}/${T}/draft`, { method: "POST", headers: { "idempotency-key": KEY, "if-match": TAG, "content-type": "application/json" } });
  const answer = await forward(draft, upstream.send);
  assert.equal(answer.headers.get("location"), `/api/v1/workspaces/${W}/templates/${T}/draft`);
  assert.equal(answer.headers.get("etag"), TAG);
  assert.equal(answer.headers.get("cache-control"), "no-store");
  const sentHeaders = new Headers(upstream.sent[0]!.init.headers);
  assert.equal(sentHeaders.get("idempotency-key"), KEY);
  assert.equal(sentHeaders.get("if-match"), TAG);
  assert.equal(sentHeaders.get("content-type"), null); // createTemplateDraft has no body
  assert.equal(upstream.sent[0]!.init.body, undefined);

  const noKey = new Request(base, { method: "POST", body: "{}", headers: { "content-type": "application/json" } });
  assert.equal((await forward(noKey, upstream.send)).status, 400);
  assert.equal(upstream.sent.length, 1);
  // The Templates operations declare no 415: another media type goes to the API, which answers 400 `body` itself.
  const wrongType = new Request(base, { method: "POST", body: "{}", headers: { "content-type": "text/plain", "idempotency-key": KEY } });
  await forward(wrongType, upstream.send);
  assert.equal(new Headers(upstream.sent[1]!.init.headers).get("content-type"), "text/plain");

  const foreign = workspaceResponseHeaders(new Headers({ location: `/api/v1/workspaces/${W}/templates/${T}` }), { kind: "templates.createDraft", workspaceId: W, templateId: T });
  assert.equal(foreign.get("location"), null);
  const weak = recorder(() => new Response("{}", { status: 200 }));
  await forward(new Request(`${base}/${T}`, { method: "PATCH", body: "{}", headers: { "content-type": "application/json", "if-match": 'W/"x", "y"' } }), weak.send);
  assert.equal(new Headers(weak.sent[0]!.init.headers).get("if-match"), null); // the API answers 428 itself
});

test("T03-T02: X-Template-If-Match is forwarded for publish only, as one strong tag; never through the shared headers", async () => {
  const DRAFT = '"ver-3"';
  const upstream = recorder(() => new Response("{}", { status: 200, headers: { etag: DRAFT, "content-type": "application/json" } }));
  const send = (path: string, headers: Record<string, string>) =>
    forward(new Request(`${base}/${T}${path}`, { method: "POST", headers: { "idempotency-key": KEY, "content-type": "application/json", ...headers } }), upstream.send);

  await send("/draft/publish", { "if-match": DRAFT, "x-template-if-match": TAG });
  const publish = new Headers(upstream.sent[0]!.init.headers);
  assert.equal(upstream.sent[0]!.url, `${API}/api/v1/workspaces/${W}/templates/${T}/draft/publish`);
  assert.equal(upstream.sent[0]!.init.method, "POST");
  assert.equal(publish.get("if-match"), DRAFT);
  assert.equal(publish.get("x-template-if-match"), TAG);
  assert.equal(publish.get("idempotency-key"), KEY);
  assert.equal(publish.get("content-type"), null);
  assert.equal(upstream.sent[0]!.init.body, undefined);

  // A wildcard, a weak tag or a list is dropped, so the API answers 428 itself (never "any version").
  for (const bad of ["*", 'W/"tpl-7"', '"a", "b"', "tpl-7"]) {
    await send("/draft/publish", { "if-match": DRAFT, "x-template-if-match": bad });
    assert.equal(new Headers(upstream.sent.at(-1)!.init.headers).get("x-template-if-match"), null, bad);
  }

  // Archive takes the template tag as If-Match; neither archive nor duplicate (nor any other operation) forwards the header.
  await send("/archive", { "if-match": TAG, "x-template-if-match": TAG });
  const archive = new Headers(upstream.sent.at(-1)!.init.headers);
  assert.equal(upstream.sent.at(-1)!.url, `${API}/api/v1/workspaces/${W}/templates/${T}/archive`);
  assert.equal(archive.get("if-match"), TAG);
  assert.equal(archive.get("x-template-if-match"), null);
  await send("/duplicate", { "if-match": TAG, "x-template-if-match": TAG });
  const duplicate = new Headers(upstream.sent.at(-1)!.init.headers);
  assert.equal(upstream.sent.at(-1)!.url, `${API}/api/v1/workspaces/${W}/templates/${T}/duplicate`);
  assert.equal(duplicate.get("if-match"), null);
  assert.equal(duplicate.get("x-template-if-match"), null);
  await forward(new Request(`${base}/${T}/draft`, { method: "POST", headers: { "idempotency-key": KEY, "if-match": DRAFT, "x-template-if-match": TAG } }), upstream.send);
  assert.equal(new Headers(upstream.sent.at(-1)!.init.headers).get("x-template-if-match"), null);

  // All three need a well-formed Idempotency-Key; without one nothing is sent.
  const before = upstream.sent.length;
  for (const path of ["/draft/publish", "/archive", "/duplicate"]) {
    const answer = await forward(new Request(`${base}/${T}${path}`, { method: "POST", headers: { "if-match": DRAFT, "x-template-if-match": TAG } }), upstream.send);
    assert.equal(answer.status, 400, path);
  }
  assert.equal(upstream.sent.length, before);
});

test("T03-T02: duplicate may return the new template's Location; publish and archive return none", () => {
  const created = `/api/v1/workspaces/${W}/templates/${V}`;
  const at = (kind: "templates.publish" | "templates.archive" | "templates.duplicate", location: string) =>
    workspaceResponseHeaders(new Headers({ location }), { kind, workspaceId: W, templateId: T }).get("location");
  assert.equal(at("templates.duplicate", created), created);
  assert.equal(at("templates.duplicate", `/api/v1/workspaces/${V}/templates/${T}`), null);
  assert.equal(at("templates.duplicate", `https://evil.test${created}`), null);
  assert.equal(at("templates.publish", created), null);
  assert.equal(at("templates.archive", created), null);
});

test("GW-1: a version page is streamed with back-pressure, never buffered by the gateway", async () => {
  const page = source(1024); // 64 MiB if fully read
  const upstream = recorder(() => new Response(page.stream, { status: 200, headers: { "content-type": "application/json" } }));
  const answer = await forward(new Request(`${base}/${T}/versions?limit=100`, { headers: cookie("c2Vzc2lvbi1h") }), upstream.send);
  assert.equal(answer.status, 200);
  const reader = answer.body!.getReader();
  for (let i = 0; i < 3; i++) await reader.read();
  assert.ok(page.state.pulls <= 4, `the gateway pulled ${page.state.pulls} chunks for 3 delivered`);
  await reader.cancel();
  assert.equal(page.state.cancelled, true, "a browser that stops reading cancels the upstream body");
  assert.equal(gatedReadsInFlight(), 0);
});

test("GW-1: an upstream abort mid-page reaches the browser as a failed body, never as complete JSON", async () => {
  const page = source(10, CHUNK, 2);
  const upstream = recorder(() => new Response(page.stream, { status: 200, headers: { "content-type": "application/json" } }));
  const answer = await forward(new Request(`${base}/${T}/versions`, { headers: cookie("c2Vzc2lvbi1i") }), upstream.send);
  await assert.rejects(answer.text());
  assert.equal(gatedReadsInFlight(), 0);
});

test("GW-1: the response deadline aborts a stalled body; the pre-header deadline is a 503", async () => {
  const deadlines = { uploadMs: 1_000, preHeaderMs: 80, responseMs: 80 };
  const stalledBody = recorder((init) => new Response(stalled(init.signal), { status: 200 }));
  const started = Date.now();
  const answer = await forward(new Request(`${base}/${T}/draft`, { headers: cookie("c2Vzc2lvbi1j") }), stalledBody.send, deadlines);
  await assert.rejects(answer.text());
  assert.ok(Date.now() - started < 1_000);

  const noHeaders = recorder(
    (init) => new Promise<Response>((_, reject) => init.signal?.addEventListener("abort", () => reject(new Error("aborted")))),
  );
  assert.equal((await forward(new Request(`${base}/${T}`), noHeaders.send, deadlines)).status, 503);
  assert.equal(gatedReadsInFlight(), 0);
});

test("the Templates deadlines cover the API's approved bounds, not the general 10 s", async () => {
  const { TEMPLATE_DEADLINES } = await import("../lib/api/templateTransport.ts");
  assert.ok(TEMPLATE_DEADLINES.preHeaderMs > 120_000, "T_pre_max is 120 s");
  assert.ok(TEMPLATE_DEADLINES.responseMs > 300_000, "T_resp_max is 300 s");
});

test("a browser that goes away aborts the upstream request", async () => {
  const gone = new AbortController();
  let upstreamSignal: AbortSignal | undefined;
  const upstream = recorder((init) => {
    upstreamSignal = init.signal ?? undefined;
    return new Response(stalled(init.signal), { status: 200 });
  });
  const answer = await forward(new Request(`${base}/${T}/versions/${V}`, { headers: cookie("c2Vzc2lvbi1k"), signal: gone.signal }), upstream.send, { ...FAST, responseMs: 60_000 });
  gone.abort();
  assert.equal(upstreamSignal?.aborted, true);
  await assert.rejects(answer.text());
  assert.equal(gatedReadsInFlight(), 0);
});

test("GW-2: concurrent maximal field-list bodies are streamed as the API reads them, never read whole first", async () => {
  const count = 20;
  const bodies = Array.from({ length: count }, () => source((16 * MiB) / CHUNK));
  // Every upstream call reads one chunk, then all wait until each of the 20 has done so: at that moment the gateway
  // holds all 20 maximal requests at once, and each source must have been pulled only a chunk or two.
  let started = 0;
  let releaseAll: () => void = () => {};
  const allStarted = new Promise<void>((resolve) => (releaseAll = resolve));
  let snapshot: number[] = [];
  const upstream = recorder(async (init) => {
    const reader = (init.body as ReadableStream<Uint8Array>).getReader();
    await reader.read();
    if (++started === count) {
      snapshot = bodies.map((b) => b.state.pulls);
      releaseAll();
    }
    await allStarted;
    for (let next = await reader.read(); !next.done; next = await reader.read());
    return new Response("{}", { status: 201 });
  });
  const answers = await Promise.all(
    bodies.map((b) =>
      forward(new Request(base, { method: "POST", body: b.stream, duplex: "half", headers: { "content-type": "application/json", "idempotency-key": KEY } } as RequestInit), upstream.send),
    ),
  );
  assert.deepEqual(answers.map((a) => a.status), Array(count).fill(201));
  assert.equal(snapshot.length, count);
  assert.ok(snapshot.every((pulls) => pulls <= 2), `chunks pulled per body while all ${count} were in flight: ${snapshot.join(",")}`);
  assert.ok(bodies.every((b) => b.state.pulls === (16 * MiB) / CHUNK + 1), "each body was then forwarded completely");
  assert.equal((upstream.sent[0]!.init as { duplex?: string }).duplex, "half");
});

test("GW-2: a field-list body above 16 MiB is refused (declared: before reading; streamed: cancelled at the limit)", async () => {
  const unused = source(1);
  const neverCalled = recorder(() => new Response("{}", { status: 200 }));
  const declared = new Request(`${base}/${T}/draft`, {
    method: "PUT",
    body: unused.stream,
    duplex: "half",
    headers: { "content-type": "application/json", "if-match": TAG, "content-length": String(16 * MiB + 1) },
  } as RequestInit);
  assert.equal((await forward(declared, neverCalled.send)).status, 413);
  assert.equal(neverCalled.sent.length, 0);
  assert.equal(unused.state.pulls, 0);

  const big = source((16 * MiB) / CHUNK + 2);
  const draining = recorder(async (init) => {
    const reader = (init.body as ReadableStream<Uint8Array>).getReader();
    for (let next = await reader.read(); !next.done; next = await reader.read());
    return new Response("{}", { status: 200 });
  });
  const streamed = new Request(`${base}/${T}/draft`, { method: "PUT", body: big.stream, duplex: "half", headers: { "content-type": "application/json", "if-match": TAG } } as RequestInit);
  assert.equal((await forward(streamed, draining.send)).status, 413);
  assert.ok(big.state.pulls <= (16 * MiB) / CHUNK + 1);
});

test("M-1: every Templates body is streamed with the browser's declared length, so the API reserves for that size", async () => {
  const upstream = recorder(async (init) => {
    await new Response(init.body as ReadableStream).arrayBuffer();
    return new Response("{}", { status: 200 });
  });
  for (const [method, url, extra] of [
    ["POST", base, { "idempotency-key": KEY }],
    ["PUT", `${base}/${T}/draft`, { "if-match": TAG }],
    ["PATCH", `${base}/${T}`, { "if-match": TAG }],
  ] as const) {
    const body = '{"name":"Tedarikçi kaydı","fields":[]}';
    const bytes = new TextEncoder().encode(body).byteLength;
    await forward(new Request(url, { method, body, headers: { "content-type": "application/json", "content-length": String(bytes), ...extra } }), upstream.send);
    const sent = upstream.sent.at(-1)!;
    assert.equal(new Headers(sent.init.headers).get("content-length"), String(bytes), `${method} ${url}`);
    assert.ok(sent.init.body instanceof ReadableStream, "streamed, never buffered");
  }
  // The metadata rule (32 KiB) stays the API's: a larger body is forwarded and answered by the API (400 TOO_LONG), no 413.
  const large = "x".repeat(40 * 1024);
  const answer = await forward(new Request(`${base}/${T}`, { method: "PATCH", body: large, headers: { "content-type": "application/json", "content-length": String(large.length), "if-match": TAG } }), upstream.send);
  assert.equal(answer.status, 200);
  assert.equal(new Headers(upstream.sent.at(-1)!.init.headers).get("content-length"), String(large.length));
});

test("M-1: a malformed declared length is refused; a length mismatch reported by undici is a 400, never forwarded as complete", async () => {
  const never = recorder(() => new Response("{}", { status: 200 }));
  const bad = new Request(`${base}/${T}/draft`, { method: "PUT", body: "{}", headers: { "content-type": "application/json", "if-match": TAG } });
  const withBadLength = new Request(bad, { headers: { ...Object.fromEntries(bad.headers), "content-length": "12abc" } });
  assert.equal((await forward(withBadLength, never.send)).status, 400);
  assert.equal(never.sent.length, 0);
  // undici fails a stream that does not match the declared length. Fewer bytes than declared: the API never had a complete
  // body (400). At least the declared length sent: the API may have processed it, so the outcome is unknown (503).
  const mismatchAfter = (consume: number) =>
    recorder(async (init) => {
      const reader = (init.body as ReadableStream<Uint8Array>).getReader();
      for (let got = 0; got < consume; ) {
        const next = await reader.read();
        if (next.done) break;
        got += next.value.byteLength;
      }
      throw Object.assign(new TypeError("fetch failed"), { cause: { code: "UND_ERR_REQ_CONTENT_LENGTH_MISMATCH" } });
    });
  const put = (declared: number) =>
    new Request(`${base}/${T}/draft`, { method: "PUT", body: source(4, 1024).stream, duplex: "half", headers: { "content-type": "application/json", "if-match": TAG, "content-length": String(declared) } } as RequestInit);
  assert.equal((await forward(put(8192), mismatchAfter(4096).send)).status, 400, "declared more than was sent");
  assert.equal((await forward(put(2048), mismatchAfter(2048).send)).status, 503, "declared length fully sent: outcome unknown");
});

test("m-1: a cross-site or navigation request for a gated read is refused before it can take the session's place", async () => {
  const upstream = recorder(() => new Response(source(2).stream, { status: 200 }));
  for (const fetchMeta of [{ "sec-fetch-mode": "navigate", "sec-fetch-site": "none" }, { "sec-fetch-mode": "cors", "sec-fetch-site": "cross-site" }, { "sec-fetch-mode": "no-cors", "sec-fetch-site": "same-site" }]) {
    const answer = await forward(new Request(`${base}/${T}/versions`, { headers: { ...cookie("c2Vzc2lvbi1u"), ...fetchMeta } }), upstream.send);
    assert.equal(answer.status, 404, JSON.stringify(fetchMeta));
  }
  assert.equal(upstream.sent.length, 0);
  assert.equal(gatedReadsInFlight(), 0);
  const own = await forward(new Request(`${base}/${T}/draft`, { headers: { ...cookie("c2Vzc2lvbi1u"), "sec-fetch-mode": "cors", "sec-fetch-site": "same-origin" } }), upstream.send);
  assert.equal(own.status, 200);
  await own.text();
});

test("m-3: a deadline releases the session's place even when nobody reads the body again", async () => {
  let aborted: Promise<void> = Promise.resolve();
  const upstream = recorder((init) => {
    aborted = new Promise<void>((resolve) => init.signal?.addEventListener("abort", () => resolve(), { once: true }));
    return new Response(stalled(init.signal), { status: 200 });
  });
  const answer = await forward(new Request(`${base}/${T}/draft`, { headers: cookie("c2Vzc2lvbi1v") }), upstream.send, { uploadMs: 1_000, preHeaderMs: 1_000, responseMs: 50 });
  assert.equal(answer.status, 200);
  assert.equal(gatedReadsInFlight(), 1);
  await aborted; // the response deadline fires; no timing assumption in the test itself
  assert.equal(gatedReadsInFlight(), 0, "released by the abort itself, without a downstream read");
  await assert.rejects(answer.text());
});

test("one gated read in flight per session: a second is 429 with Retry-After; others and ungated reads are not held", async () => {
  const pages: ReturnType<typeof source>[] = [];
  const upstream = recorder(() => {
    const page = source(4);
    pages.push(page);
    return new Response(page.stream, { status: 200 });
  });
  const first = await forward(new Request(`${base}/${T}/draft`, { headers: cookie("c2Vzc2lvbi1l") }), upstream.send);
  const second = await forward(new Request(`${base}/${T}/versions/${V}`, { headers: cookie("c2Vzc2lvbi1l") }), upstream.send);
  assert.equal(second.status, 429);
  assert.equal(second.headers.get("retry-after"), "1");
  assert.equal((await second.json()).code, "RATE_LIMITED");
  const otherSession = await forward(new Request(`${base}/${T}/draft`, { headers: cookie("c2Vzc2lvbi1m") }), upstream.send);
  assert.equal(otherSession.status, 200);
  const ungated = await forward(new Request(`${base}/${T}`, { headers: cookie("c2Vzc2lvbi1l") }), upstream.send);
  assert.equal(ungated.status, 200);
  await Promise.all([first.text(), otherSession.text(), ungated.text()]);
  assert.equal(gatedReadsInFlight(), 0);
  const again = await forward(new Request(`${base}/${T}/draft`, { headers: cookie("c2Vzc2lvbi1l") }), upstream.send);
  assert.equal(again.status, 200);
  await again.text();

  const failing = recorder(() => Promise.reject(new Error("unreachable")));
  assert.equal((await forward(new Request(`${base}/${T}/draft`, { headers: cookie("c2Vzc2lvbi1l") }), failing.send)).status, 503);
  assert.equal(gatedReadsInFlight(), 0, "a failed upstream call releases the place");
});
