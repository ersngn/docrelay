// D01-T02 real-browser CORS probe. Driven by BrowserCorsTests (.NET), which signs the grants with the spike code
// and verifies storage side effects. Runs real Chromium through the repository's pinned `playwright` package
// (resolved from PLAYWRIGHT_MODULE_ROOT, e.g. packages/ui); no new dependency. Synthetic origins and data only.
//
// Input (stdin, never a file): { storageOrigin, scenarios: [ { id, origin, url, method, headers?, credentials?,
//   bodyBase64?, form?: [[name, value]...], fileBase64?, cookies? } ] }.
// Output (stdout): JSON array of { id, outcome: "response" | "blocked", status?, readableHeaders?, error?,
//   sentRequests: [{ method, headers }], network: [{ method, preflight, status?, corsError?, failed }] }.
// `network` comes from Chromium's own DevTools Network events: it shows whether a preflight happened, whether
// the actual request received a response from storage, and which CORS error the browser recorded.
import { createServer } from "node:http";
import { createRequire } from "node:module";
import { join } from "node:path";

const root = process.env.PLAYWRIGHT_MODULE_ROOT;
if (!root) throw new Error("PLAYWRIGHT_MODULE_ROOT is not set");
const { chromium } = createRequire(join(root, "package.json"))("playwright");

let raw = "";
for await (const chunk of process.stdin) raw += chunk;
const input = JSON.parse(raw);

// Real loopback HTTP servers for the synthetic app origins. A page served by request interception has no
// network address, and Chromium's Local Network Access protection then blocks every request it makes to
// 127.0.0.1. Real loopback pages keep the test about CORS (cross-origin, same address space).
const servers = [];
for (const origin of new Set(input.scenarios.map((s) => s.origin))) {
  const { hostname, port } = new URL(origin);
  const server = createServer((_, res) => {
    res.writeHead(200, { "content-type": "text/html" });
    res.end("<!doctype html><title>synthetic app</title>");
  });
  await new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(Number(port), hostname, resolve);
  });
  servers.push(server);
}

const browser = await chromium.launch();
const results = [];
try {
  for (const s of input.scenarios) {
    const context = await browser.newContext();
    await context.addCookies((s.cookies ?? []).map((c) => ({ name: c.name, value: c.value, domain: c.domain, path: c.path ?? "/" })));
    const page = await context.newPage();

    const sent = [];
    page.on("request", async (request) => {
      if (request.url().startsWith(input.storageOrigin)) {
        sent.push({ method: request.method(), headers: await request.allHeaders() });
      }
    });

    // Engine-level evidence (DevTools protocol): preflights, responses and CORS errors per request.
    const cdp = await context.newCDPSession(page);
    await cdp.send("Network.enable");
    const byId = new Map();
    cdp.on("Network.requestWillBeSent", (e) => {
      if (e.request.url.startsWith(input.storageOrigin)) {
        byId.set(e.requestId, { method: e.request.method, preflight: e.type === "Preflight" || e.request.method === "OPTIONS", failed: false });
      }
    });
    cdp.on("Network.responseReceived", (e) => {
      const r = byId.get(e.requestId);
      if (r) r.status = e.response.status;
    });
    cdp.on("Network.loadingFailed", (e) => {
      const r = byId.get(e.requestId);
      if (r) {
        r.failed = true;
        r.corsError = e.corsErrorStatus?.corsError ?? null;
      }
    });

    await page.goto(`${s.origin}/`);
    const result = await page.evaluate(async (s) => {
      const bytes = (b64) => Uint8Array.from(atob(b64), (c) => c.charCodeAt(0));
      const init = { method: s.method, headers: s.headers ?? {}, credentials: s.credentials ?? "omit", mode: "cors" };
      if (s.form) {
        const form = new FormData();
        for (const [name, value] of s.form) form.append(name, value);
        form.append("file", new Blob([bytes(s.fileBase64)]), "upload.bin");
        init.body = form;
      } else if (s.bodyBase64 != null) {
        init.body = bytes(s.bodyBase64);
      }
      try {
        const response = await fetch(s.url, init);
        const readableHeaders = {};
        response.headers.forEach((value, name) => (readableHeaders[name] = value));
        return { outcome: "response", status: response.status, readableHeaders };
      } catch (error) {
        return { outcome: "blocked", error: String(error) };
      }
    }, s);
    await page.waitForTimeout(400); // let request and DevTools events settle
    results.push({ id: s.id, ...result, sentRequests: sent, network: [...byId.values()] });
    await context.close();
  }
} finally {
  await browser.close();
  for (const server of servers) server.close();
}
process.stdout.write(JSON.stringify(results));
