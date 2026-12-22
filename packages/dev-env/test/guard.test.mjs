import test from "node:test";
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import http from "node:http";
import net from "node:net";
import { chmodSync, rmSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { pathToFileURL } from "node:url";
import { probeInternalPort } from "../src/readiness.mjs";
import { DEFAULT, describeInstance, GUARD_HEADER, GUARD_TEXT } from "../src/settings.mjs";
import { tempDir } from "./helpers.mjs";

const GUARD = pathToFileURL(join(import.meta.dirname, "../src/portal-guard.mjs")).href, KEY = "ab".repeat(32);
const SERVER = `const http = require("node:http"); const calls = [];
  const s = http.createServer((q, r) => { if (q.url === "/production") process.env.NODE_ENV = "production"; calls.push(q.url);
    r.end(JSON.stringify({ headers: q.headers, distinct: Object.keys(q.headersDistinct), raw: q.rawHeaders, calls })); });
  if (process.env.EXTRA) { s.on("checkContinue", (q, r) => { calls.push("continue"); r.end("handled"); }); s.on("checkExpectation", (q, r) => { calls.push("expect"); r.end("handled"); }); s.on("connect", (q, k) => { k.end("HTTP/1.1 200 OK\\r\\n\\r\\n"); }); }
  s.on("upgrade", (q, k) => { k.end("HTTP/1.1 101 Switching Protocols\\r\\nX-Names: " + Object.keys(q.headers).join(",") + "\\r\\n\\r\\n"); });
  s.listen(Number(process.env.PORT ?? 0), "127.0.0.1", () => console.log(s.address().port));`;

/** A Node.js server in its own process, with the guard loaded the way pnpm dev loads it. */
async function serve(t, { key = KEY, guard = true, env = {}, script = SERVER } = {}) {
  const dir = tempDir(t), file = join(dir, "edge-key");
  if (key !== null) writeFileSync(file, key, { mode: 0o600 });
  const child = spawn(process.execPath, ["-e", script], { env: { PATH: process.env.PATH, ...(guard ? { NODE_OPTIONS: `--import=${GUARD}`, DOCRELAY_DEV_EDGE_KEY_FILE: file } : {}), ...env }, stdio: ["ignore", "pipe", "pipe"] });
  t.after(() => child.kill("SIGKILL"));
  let errors = "";
  child.stderr.on("data", (d) => { errors += d; });
  const port = await new Promise((resolve) => { child.stdout.once("data", (d) => resolve(Number(d))); child.once("exit", () => resolve(null)); });
  const ask = (headers = {}, { method = "GET", path = "/x" } = {}) => new Promise((resolve) => {
    const q = http.request({ host: "127.0.0.1", port, method, path, headers, agent: false }, (r) => { let text = ""; r.on("data", (d) => { text += d; }).on("end", () => resolve({ status: r.statusCode, text, headers: r.headers })); });
    q.on("error", (e) => resolve({ status: e.code })).end();
  });
  const raw = (text) => new Promise((resolve) => { let out = ""; const s = net.connect(port, "127.0.0.1", () => s.write(text)); s.on("data", (d) => { out += d; }).on("close", () => resolve(out)).on("error", () => {}); });
  return { port, file, ask, raw, child, errors: () => errors };
}
const ok = { [GUARD_HEADER]: KEY };
const refused = (reply) => { assert.equal(reply.status, 403); assert.equal(reply.text, GUARD_TEXT); assert.equal(reply.headers.connection, "close"); };

test("GU1, GU10: anything but exactly the right key is refused with a constant text", async (t) => {
  const s = await serve(t);
  for (const headers of [{}, { [GUARD_HEADER]: "" }, { [GUARD_HEADER]: "0".repeat(64) }, { [GUARD_HEADER]: KEY.toUpperCase() }, { [GUARD_HEADER]: `${KEY} x` }, { [GUARD_HEADER]: [KEY, KEY] }, { [GUARD_HEADER]: [KEY, "x"] }]) {
    const reply = await s.ask(headers);
    refused(reply);
    assert.ok(!JSON.stringify(reply).includes(KEY));
  }
  const reply = await s.ask(ok);
  assert.equal(reply.status, 200);
  assert.deepEqual(JSON.parse(reply.text).calls, ["/x"]); // the handler never saw a refused request
});

test("GU2: forged forwarding headers do not help, for any kind of request", async (t) => {
  const s = await serve(t, { env: { EXTRA: "1" } });
  const forged = { "x-forwarded-proto": "https", "x-forwarded-for": "127.0.0.1", origin: "https://localhost:3443", host: "localhost:3443", cookie: "__Host-dr-csrf=x", "x-csrf-token": "x" };
  for (const [method, path] of [["GET", "/en/login"], ["POST", "/api/v1/auth/session"], ["DELETE", "/api/v1/auth/session"], ["GET", "/_next/static/a.js"]]) refused(await s.ask(forged, { method, path }));
  assert.equal((await s.ask(forged, { method: "HEAD" })).status, 403);
  for (const expect of ["100-continue", "something"]) {
    const answer = await s.raw(`POST /x HTTP/1.1\r\nHost: a\r\nExpect: ${expect}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n`);
    assert.match(answer, /^HTTP\/1\.1 403/, expect);
    assert.doesNotMatch(answer, /handled/);
  }
  assert.deepEqual(JSON.parse((await s.ask(ok)).text).calls, ["/x"]);
});

test("GU3: upgrades and CONNECT without the key are closed without an answer", async (t) => {
  const s = await serve(t, { env: { EXTRA: "1" } });
  const text = (first, key) => `${first} HTTP/1.1\r\nHost: a\r\n${key ? `X-DocRelay-Dev-Edge: ${key}\r\n` : ""}Connection: Upgrade\r\nUpgrade: websocket\r\n\r\n`;
  for (const first of ["GET /_next/hmr", "CONNECT a:1"]) {
    assert.equal(await s.raw(text(first)), "");
    assert.equal(await s.raw(text(first, "0".repeat(64))), "");
  }
  const answer = await s.raw(text("GET /_next/hmr", KEY));
  assert.match(answer, /^HTTP\/1\.1 101/);
  assert.doesNotMatch(answer, /docrelay/i);
});

test("GU4: the application never sees the key, and every other header is unchanged", async (t) => {
  const s = await serve(t);
  const { headers, distinct, raw } = JSON.parse((await s.ask({ ...ok, "X-Mixed": "Aa", "accept-language": "tr", cookie: "a=1" })).text);
  assert.ok(!JSON.stringify([headers, distinct, raw]).toLowerCase().includes(GUARD_HEADER) && !JSON.stringify(raw).includes(KEY));
  assert.deepEqual([headers["x-mixed"], headers["accept-language"], headers.cookie], ["Aa", "tr", "a=1"]);
  assert.ok(raw.includes("X-Mixed") && distinct.includes("x-mixed"));
});

test("GU6: without a usable key file everything is refused", async (t) => {
  for (const key of [null, "", "short", "zz".repeat(32)]) refused(await (await serve(t, { key })).ask({ [GUARD_HEADER]: key || KEY }));
  const unreadable = await serve(t);
  chmodSync(unreadable.file, 0o000);
  if (process.getuid() !== 0) refused(await unreadable.ask(ok));
  const removed = await serve(t);
  rmSync(removed.file);
  refused(await removed.ask(ok));
});

test("GU8: outside pnpm dev the guard does not load; in production it refuses everything", async (t) => {
  const alone = await serve(t, { env: { DOCRELAY_DEV_EDGE_KEY_FILE: "" } });
  assert.equal(alone.port, null);
  assert.match(alone.errors(), /outside pnpm dev/);
  refused(await (await serve(t, { env: { NODE_ENV: "production" } })).ask(ok));
  const later = await serve(t);
  assert.equal((await later.ask(ok, { path: "/production" })).status, 200); // like `next start`, which sets it after loading
  refused(await later.ask(ok));
});

test("GU7, GU13: the start check recognises the guard, not just any refusal", async (t) => {
  const probe = (port) => probeInternalPort(describeInstance({ ...DEFAULT, ports: { ...DEFAULT.ports, portalInternal: port } }));
  assert.equal(await probe((await serve(t)).port), "closed");
  assert.equal(await probe((await serve(t, { guard: false })).port), "open");
  const own403 = `const s = require("node:http").createServer((q, r) => { r.writeHead(403); r.end("forbidden"); }); s.on("upgrade", (q, k) => k.destroy()); s.listen(0, "127.0.0.1", () => console.log(s.address().port));`;
  assert.equal(await probe((await serve(t, { guard: false, script: own403 })).port), "open");
  // Same text, but the development channel is open: only the upgrade tells.
  const upgrades = `const s = require("node:http").createServer((q, r) => { r.writeHead(403); r.end(${JSON.stringify(GUARD_TEXT)}); }); s.on("upgrade", (q, k) => k.end(q.url === "/_next/hmr" ? "HTTP/1.1 101 Switching Protocols\\r\\n\\r\\n" : "")); s.listen(0, "127.0.0.1", () => console.log(s.address().port));`;
  assert.equal(await probe((await serve(t, { guard: false, script: upgrades })).port), "open");
  const slow = await serve(t, { guard: false, script: SERVER.replace("calls.push(q.url);", "return;") });
  assert.equal(await probeInternalPort(describeInstance({ ...DEFAULT, ports: { ...DEFAULT.ports, portalInternal: slow.port } }), { upgrades: false }), "silent");
  slow.child.kill("SIGKILL");
  await new Promise((r) => slow.child.once("exit", r));
  assert.equal(await probe(slow.port), "silent");
});
