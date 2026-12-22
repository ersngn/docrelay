import test from "node:test";
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import http from "node:http";
import net from "node:net";
import tls from "node:tls";
import { mkdirSync, chmodSync, readFileSync, symlinkSync, writeFileSync, renameSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { certificateFile } from "../src/certificate.mjs";
import { createEdge, loadCertificate } from "../src/edge.mjs";
import { GUARD_HEADER } from "../src/settings.mjs";
import { edgeAuthority, edgeRequest, upgrade } from "../src/web.mjs";
import { tempDir } from "./helpers.mjs";
import { makeCertificate } from "./tls.mjs";

const KEY = "e".repeat(64);
const freePort = () => new Promise((resolve) => { const s = net.createServer().listen(0, "127.0.0.1", () => { const { port } = s.address(); s.close(() => resolve(port)); }); });

/** A real edge in front of a stub Portal that records what it receives. */
async function setup(t, { respond, idle, allowed, upstream = true } = {}) {
  const certificate = makeCertificate(t), seen = [], sockets = new Set();
  const portal = http.createServer((request, response) => {
    let body = "";
    request.on("data", (d) => { body += d; }).on("end", () => { seen.push({ method: request.method, url: request.url, headers: request.headers, raw: request.rawHeaders, body }); (respond ?? ((_, r) => r.end("page")))(request, response); }).on("error", () => {});
  });
  portal.on("upgrade", (request, socket) => {
    seen.push({ upgrade: true, url: request.url, headers: request.headers, raw: request.rawHeaders });
    sockets.add(socket.on("close", () => sockets.delete(socket)).on("end", () => socket.end()).on("error", () => {}));
    socket.write(`HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n${GUARD_HEADER}: ${KEY}\r\n\r\nhello`);
    socket.on("data", (d) => socket.write(`echo ${d}`));
  });
  const upstreamPort = upstream ? await new Promise((r) => portal.listen(0, "127.0.0.1", () => r(portal.address().port))) : await freePort();
  const port = await freePort(), servers = createEdge({ identity: { pfx: certificate.pfx }, key: KEY, port, upstreamPort, ...(idle ? { idle } : {}), ...(allowed ? { allowed } : {}) });
  for (const { host, server } of servers) { server.on("error", () => {}); await new Promise((r) => { server.once("listening", r).once("error", r); server.listen({ port, host, ipv6Only: host === "::1" }); }); }
  t.after(() => { portal.close(); portal.closeAllConnections(); for (const { server } of servers) { server.close(); server.closeAllConnections(); } for (const s of sockets) s.destroy(); });
  const get = (path, options) => edgeRequest(port, certificate.cert, path, options);
  const raw = (text) => new Promise((resolve) => { let out = ""; const s = tls.connect({ port, host: "127.0.0.1", servername: "localhost", ca: certificate.cert }, () => s.write(text)); s.on("data", (d) => { out += d; }).on("close", () => resolve(out)).on("error", () => {}); setTimeout(() => s.destroy(), 1500).unref(); });
  return { certificate, seen, port, upstreamPort, servers, sockets, get, raw, host: `localhost:${port}`, origin: `https://localhost:${port}` };
}
const count = (raw, name) => raw.filter((_, i) => i % 2 === 0).filter((n) => n.toLowerCase() === name).length;

test("T3, T4: TLS only, on both loopback addresses; plain HTTP gets no page and no redirect", async (t) => {
  const e = await setup(t);
  assert.equal((await e.get("/tr")).status, 200);
  assert.deepEqual(e.servers.map((s) => s.host), ["127.0.0.1", "::1"]);
  for (const { host, server } of e.servers) {
    if (!server.listening) continue; // no IPv6 on this computer
    assert.equal(server.address().address, host);
    const answer = await new Promise((resolve) => { let out = ""; const s = net.connect(e.port, host, () => s.write(`GET /tr HTTP/1.1\r\nHost: ${e.host}\r\n\r\n`)); s.on("data", (d) => { out += d; }).on("close", () => resolve(out)).on("error", () => {}); });
    assert.doesNotMatch(answer, /HTTP\/1|page|Location/i);
  }
  assert.ok(e.servers[0].server.listening);
  assert.equal(e.seen.length, 1);
  await assert.rejects(edgeRequest(e.port, makeCertificate(t).cert, "/tr"), /self-signed|unable/i); // another authority
  await assert.rejects(new Promise((r, j) => { tls.connect({ port: e.port, host: "127.0.0.1", servername: "example.test", ca: e.certificate.cert }, r).on("error", j); }), /altnames|does not match/i);
});

test("T5, T6, T7: the certificate's file is checked before and after reading, and never created", (t) => {
  const certificate = makeCertificate(t), home = tempDir(t), uid = process.getuid(), folder = join(home, ".aspnet/dev-certs/https"), id = certificate.fingerprint;
  const look = (user = uid) => certificateFile({ platform: "darwin", home, fingerprint: id, uid: user });
  assert.match(look().problem[0], /not found/); // T7
  assert.match(look().problem[1], /dotnet dev-certs https --trust/);
  mkdirSync(folder, { recursive: true, mode: 0o700 });
  const path = join(folder, `aspnetcore-localhost-${id}.pfx`);
  writeFileSync(path, certificate.pfx, { mode: 0o644 });
  assert.equal(look().path, path);
  assert.match(look(uid + 1).problem[0], /another user/);
  chmodSync(folder, 0o755);
  assert.deepEqual([/other users can open/.test(look().problem[0]), /chmod 700 ~\/\.aspnet/.test(look().problem[1])], [true, true]);
  chmodSync(folder, 0o700);
  renameSync(path, join(home, "moved"));
  symlinkSync(join(home, "moved"), path);
  assert.match(look().problem[0], /link/);
  assert.match(certificateFile({ platform: "linux", home, fingerprint: id, uid }).problem[1], /dev-certs/);

  assert.deepEqual(loadCertificate(certificate.pfxPath, id), certificate.pfx);
  assert.throws(() => loadCertificate(certificate.pfxPath, "0".repeat(40)), /another certificate/); // T6
  const broken = join(home, "broken");
  writeFileSync(broken, "SECRET-CONTENT");
  assert.throws(() => loadCertificate(broken, id), (error) => !error.message.includes("SECRET") && error.cause === undefined);
});

test("T6: the presented certificate must be the checked one", async (t) => {
  const e = await setup(t);
  assert.match(await edgeAuthority(e.port, e.certificate.fingerprint), /BEGIN CERTIFICATE/);
  await assert.rejects(edgeAuthority(e.port, "0".repeat(40)), /unexpected certificate/);
});

test("E1, GU5: forwarding headers and the edge key are always the edge's own", async (t) => {
  const e = await setup(t);
  const lines = ["Forwarded: for=9.9.9.9;proto=http", "X-Forwarded-For: 9.9.9.9", "x-forwarded-for: 8.8.8.8", "X-FORWARDED-PROTO: http", "X-Forwarded-Host: evil.test", "X-Forwarded-Port: 1", "X-Real-IP: 9.9.9.9",
    "X-DocRelay-Dev-Edge: guess", "x-docrelay-dev-edge: other", "Accept-Language: tr", "Cookie: a=1", "Cookie: b=2"].join("\r\n");
  await e.raw(`GET /x HTTP/1.1\r\nHost: ${e.host}\r\n${lines}\r\nConnection: close\r\n\r\n`);
  const [{ headers, raw }] = e.seen;
  assert.deepEqual([headers["x-forwarded-for"], headers["x-forwarded-proto"], headers["x-forwarded-host"], headers[GUARD_HEADER], headers.host], ["127.0.0.1", "https", e.host, KEY, e.host]);
  for (const name of ["x-forwarded-for", "x-forwarded-proto", "x-forwarded-host", GUARD_HEADER, "host"]) assert.equal(count(raw, name), 1, name);
  for (const name of ["forwarded", "x-forwarded-port", "x-real-ip"]) assert.equal(headers[name], undefined);
  assert.deepEqual([headers["accept-language"], headers.cookie], ["tr", "a=1; b=2"]);
});

test("E2: only the one host name is served", async (t) => {
  const e = await setup(t);
  for (const host of [`127.0.0.1:${e.port}`, "localhost", "evil.test", `localhost:${e.upstreamPort}`, `localhost.evil.test:${e.port}`]) assert.equal((await e.get("/", { headers: { host } })).status, 421, host);
  assert.equal(await upgrade({ port: e.port, authority: e.certificate.cert, host: "evil.test", origin: e.origin, path: "/_next/hmr" }), "421");
  assert.equal(e.seen.length, 0);
});

test("E7: connection headers cannot remove or double the edge's headers; a repeated host is refused", async (t) => {
  const e = await setup(t);
  await e.raw(`GET /x HTTP/1.1\r\nHost: ${e.host}\r\nConnection: close, x-forwarded-proto, ${GUARD_HEADER}, x-secret\r\nX-Secret: 1\r\n\r\n`);
  assert.deepEqual([e.seen[0].headers["x-forwarded-proto"], e.seen[0].headers[GUARD_HEADER], e.seen[0].headers["x-secret"]], ["https", KEY, undefined]);
  assert.match(await e.raw(`GET /x HTTP/1.1\r\nHost: ${e.host}\r\nHost: ${e.host}\r\nConnection: close\r\n\r\n`), /^(HTTP\/1\.1 400|$)/);
  assert.equal(e.seen.length, 1);
});

test("E3, GU5: only Next.js's channel is upgraded, only for the Portal's own origin", async (t) => {
  const e = await setup(t), ask = (options) => upgrade({ port: e.port, authority: e.certificate.cert, host: e.host, origin: e.origin, path: "/_next/hmr", ...options });
  assert.equal(await ask({ headers: "X-DocRelay-Dev-Edge: guess\r\nX-Forwarded-Proto: http\r\n" }), "101");
  assert.deepEqual([e.seen[0].headers[GUARD_HEADER], count(e.seen[0].raw, GUARD_HEADER), e.seen[0].headers["x-forwarded-proto"]], [KEY, 1, "https"]);
  assert.equal(await ask({ path: "/api/v1/x" }), "403");
  assert.equal(await ask({ origin: "https://evil.test" }), "403");
  assert.equal(await ask({ origin: `http://localhost:${e.port}` }), "403");
  assert.equal(e.seen.length, 1);

  // Data flows both ways, the key never reaches the client, and a client that leaves closes the other side.
  const output = await new Promise((resolve) => {
    let text = "";
    const s = tls.connect({ port: e.port, host: "127.0.0.1", servername: "localhost", ca: e.certificate.cert }, () => s.write(`GET /_next/hmr HTTP/1.1\r\nHost: ${e.host}\r\nOrigin: ${e.origin}\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n\r\n`));
    s.on("data", (d) => { text += d; if (/hello$/.test(text)) s.write("ping"); if (/echo ping/.test(text)) { s.destroy(); resolve(text); } });
  });
  assert.ok(!output.includes(KEY) && !output.toLowerCase().includes(GUARD_HEADER));
  for (let i = 0; i < 50 && e.sockets.size > 0; i++) await new Promise((r) => setTimeout(r, 20));
  assert.equal(e.sockets.size, 0);
});

test("GU13: while forwarding is suspended nothing reaches the Portal, open channels end, and it resumes by itself", async (t) => {
  let open = true;
  const e = await setup(t, { allowed: () => open, respond: (request, response) => { if (request.url === "/slow") response.write("a"); else response.end("page"); } }), channel = () => upgrade({ port: e.port, authority: e.certificate.cert, host: e.host, origin: e.origin, path: "/_next/hmr" });
  const long = tls.connect({ port: e.port, host: "127.0.0.1", servername: "localhost", ca: e.certificate.cert }, () => long.write(`GET /_next/hmr HTTP/1.1\r\nHost: ${e.host}\r\nOrigin: ${e.origin}\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n\r\n`));
  await new Promise((r) => long.once("data", r));
  const ended = new Promise((r) => long.on("error", () => {}).on("close", r)), slow = assert.rejects(e.get("/slow", { timeout: 4_000 }), (error) => error.code !== "TIMEOUT"); // a request under way
  await new Promise((r) => { const wait = setInterval(() => { if (e.seen.some((s) => s.url === "/slow")) { clearInterval(wait); r(); } }, 10); });
  const before = e.seen.length;
  open = false;
  const page = await e.get("/tr"), post = await e.get("/api/v1/x", { method: "POST", body: "{}" });
  assert.deepEqual([page.status, post.status, page.headers["retry-after"], page.headers["cache-control"], await channel()], [503, 503, "1", "no-store", "503"]);
  assert.ok(!JSON.stringify(page).includes(KEY));
  await ended;
  await slow;
  assert.equal(e.seen.length, before);
  open = true;
  assert.deepEqual([(await e.get("/tr")).status, await channel()], [200, "101"]);
});

test("GU13: the edge program forwards only with a current lease", async (t) => {
  const certificate = makeCertificate(t), dir = tempDir(t), keyFile = join(dir, "key"), leaseFile = join(dir, "lease"), port = await freePort();
  const portal = http.createServer((_, response) => response.end("page"));
  const upstreamPort = await new Promise((r) => portal.listen(0, "127.0.0.1", () => r(portal.address().port)));
  writeFileSync(keyFile, KEY);
  const child = spawn(process.execPath, [fileURLToPath(new URL("../src/edge.mjs", import.meta.url)), JSON.stringify({ port, upstreamPort, certificate: certificate.pfxPath, fingerprint: certificate.fingerprint, keyFile, leaseFile })], { stdio: "ignore" });
  t.after(() => { child.kill("SIGKILL"); portal.close(); portal.closeAllConnections(); });
  const get = async () => (await edgeRequest(port, certificate.cert, "/tr")).status;
  let first;
  for (let i = 0; i < 100 && !first; i++) { first = await get().catch(() => undefined); if (!first) await new Promise((r) => setTimeout(r, 50)); }
  assert.equal(first, 503); // no lease yet
  for (const [text, status] of [[String(Date.now() + 10_000), 200], ["0", 503], ["", 503], ["x", 503], [String(Date.now() - 1), 503], [String(Date.now() + 60_000), 503], [String(Date.now() + 10_000), 200]]) { writeFileSync(leaseFile, text); assert.equal(await get(), status, text); }
});

test("E4, GU10: a missing, slow or breaking Portal; a leaving client; no text contains the key", async (t) => {
  const down = await setup(t, { upstream: false });
  const reply = await down.get("/tr");
  assert.equal(reply.status, 502);
  assert.equal(await upgrade({ port: down.port, authority: down.certificate.cert, host: down.host, origin: down.origin, path: "/_next/hmr" }), "502");

  const slow = await setup(t, { idle: 200, respond: () => {} });
  assert.equal((await slow.get("/tr")).status, 502);

  let closed = 0;
  const breaking = await setup(t, { respond: (request, response) => { response.on("close", () => { closed += 1; }); if (request.url === "/hang") { response.write("a"); return; } response.writeHead(200, { "content-length": 10 }); response.write("abc"); setTimeout(() => response.destroy(), 20); } });
  await assert.rejects(breaking.get("/break"));
  await assert.rejects(breaking.get("/hang", { timeout: 200 }));
  for (let i = 0; i < 50 && closed < 2; i++) await new Promise((r) => setTimeout(r, 20));
  assert.equal(closed, 2); // the client left, so the Portal's side ended too
  const misdirected = await breaking.get("/", { headers: { host: "evil.test" } });
  for (const r of [reply, misdirected]) assert.ok(!JSON.stringify(r).includes(KEY) && !JSON.stringify(r).toLowerCase().includes(GUARD_HEADER));
});

test("E5, E6, GU10: HSTS and the key header are removed, everything else passes unchanged", async (t) => {
  const e = await setup(t, { respond: (request, response) => {
    if (request.url === "/") response.writeHead(307, { location: "/tr" });
    else response.writeHead(201, ["Strict-Transport-Security", "max-age=1", GUARD_HEADER, KEY, "Set-Cookie", "a=1; Secure", "Set-Cookie", "b=2", "X-Frame-Options", "DENY"]);
    response.end("ok");
  } });
  const redirect = await e.get("/");
  assert.deepEqual([redirect.status, redirect.headers.location], [307, "/tr"]);
  const page = await e.get("/page");
  assert.deepEqual([page.status, page.text, page.headers["set-cookie"], page.headers["x-frame-options"]], [201, "ok", ["a=1; Secure", "b=2"], "DENY"]);
  assert.equal(page.headers["strict-transport-security"], undefined);
  assert.equal(page.headers[GUARD_HEADER], undefined);
});

test("request bodies stay framed for every method, and odd targets cannot end the edge", async (t) => {
  // The bytes on the upstream connection, recorded without an HTTP parser.
  const e = await setup(t), bytes = [], recorder = net.createServer((s) => { let text = ""; s.on("data", (d) => { text += d; }).on("end", () => { bytes.push(text); s.end(); }).on("error", () => {}); setTimeout(() => s.end("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"), 150); });
  const recorderPort = await new Promise((r) => recorder.listen(0, "127.0.0.1", () => r(recorder.address().port)));
  t.after(() => recorder.close());
  const port = await freePort(), [{ server }] = createEdge({ identity: { pfx: e.certificate.pfx }, key: KEY, port, upstreamPort: recorderPort });
  await new Promise((r) => server.listen(port, "127.0.0.1", r));
  t.after(() => { server.close(); server.closeAllConnections(); });
  const inner = "GET /smuggled HTTP/1.1\r\nHost: x\r\n\r\n", chunk = `${inner.length.toString(16)}\r\n${inner}\r\n0\r\n\r\n`;
  const send = (text) => new Promise((resolve) => { const s = tls.connect({ port, host: "127.0.0.1", servername: "localhost", ca: e.certificate.cert }, () => s.write(text)); s.on("data", () => {}).on("close", resolve).on("error", () => {}); });
  for (const method of ["DELETE", "GET", "POST"]) {
    await send(`${method} /x HTTP/1.1\r\nHost: localhost:${port}\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n${chunk}`);
    await send(`${method} /x HTTP/1.1\r\nHost: localhost:${port}\r\nContent-Length: ${inner.length}\r\nConnection: content-length, close\r\n\r\n${inner}`);
  }
  assert.equal(bytes.length, 6);
  for (const [i, text] of bytes.entries()) {
    const [head, ...rest] = text.split("\r\n\r\n"), body = rest.join("\r\n\r\n");
    if (i % 2 === 0) { assert.match(head, /^transfer-encoding: chunked$/im); assert.ok(body.startsWith(`${inner.length.toString(16)}\r\n`), text); } else { assert.match(head, new RegExp(`^content-length: ${inner.length}$`, "im")); assert.equal(body, inner); }
  }
  await e.raw(`DELETE /x HTTP/1.1\r\nHost: ${e.host}\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n${chunk}`);
  assert.deepEqual(e.seen.map((s) => [s.url, s.body.length]), [["/x", inner.length]]); // one request, no second one inside

  for (const target of ["/a\tb", "/a\fb", "/a\x7fb", "/a\u00e9b", "http://other.test/", "*"]) assert.match(await e.raw(`GET ${target} HTTP/1.1\r\nHost: ${e.host}\r\nConnection: close\r\n\r\n`), /^(HTTP\/1\.1 (400|200)|$)/, JSON.stringify(target));
  assert.ok(!e.seen.some((s) => s.url.includes("other.test")));
  await e.get("/after", { headers: { constructor: "x" } });
  assert.deepEqual([e.seen.at(-1).url, e.seen.at(-1).headers.constructor], ["/after", "x"]);
});

test("bodies of every size and kind arrive unchanged", async (t) => {
  const e = await setup(t);
  const large = "x".repeat(300_000);
  await e.get("/api/v1/auth/session", { method: "POST", body: large });
  await e.get("/api/v1/auth/session", { method: "DELETE" });
  await e.raw(`POST /c HTTP/1.1\r\nHost: ${e.host}\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n3\r\nabc\r\n0\r\n\r\n`);
  assert.deepEqual(e.seen.map((s) => [s.method, s.body.length]), [["POST", 300_000], ["DELETE", 0], ["POST", 3]]);
  assert.equal(readFileSync(e.certificate.pfxPath).length, e.certificate.pfx.length);
});
