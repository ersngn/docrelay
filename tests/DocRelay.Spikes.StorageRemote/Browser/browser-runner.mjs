// D01 remote harness — browser runner (one request per process), driven by NodeBrowserBridge (.NET).
//
// Contract: ONE JSON request on stdin; ONE JSON result line on stdout; nothing else on stdout. The grant URL and
// body arrive only on stdin (never argv, env or files) and are never printed. Exit 0 with a result, or exit 1/2
// with no result (the bridge treats both as an unexpected response; stderr is discarded by the bridge).
//
// Design (offline-verified in origin-evaluation.mjs; owner-approved amendment, 2026-12-02):
//   * two isolated contexts / reserved origins: https://allowed.docrelay-test.invalid, https://disallowed.docrelay-test.invalid;
//   * ONLY the initial document is intercepted; ALL routes are removed (unrouteAll, waiting) BEFORE the
//     cross-origin request, so Chromium performs its real CORS preflight and the storage request is never
//     intercepted or mocked;
//   * TLS validation is never weakened; tracing, HAR, video and screenshots are off; console is not captured;
//   * remote mode: only https://<bucket>.s3.eu-central-1.amazonaws.com targets; local-network access is NEVER granted;
//   * offline-fixture mode: only http://127.0.0.1:<port> targets; local-network access is granted for the loopback
//     stand-in only.
// Uses the repository's already-approved @playwright/test (apps/portal); adds no dependency.

import { createRequire } from "node:module";
import { existsSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const ORIGINS = { allowed: "https://allowed.docrelay-test.invalid", disallowed: "https://disallowed.docrelay-test.invalid" };
const REMOTE_TARGET = /^https:\/\/[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]\.s3\.eu-central-1\.amazonaws\.com\//;
const FIXTURE_TARGET = /^http:\/\/127\.0\.0\.1:[0-9]{2,5}\//;
const ALLOWED_METHODS = new Set(["PUT", "GET", "DELETE"]);

function repositoryRoot() {
  let dir = dirname(fileURLToPath(import.meta.url));
  while (dir !== dirname(dir)) {
    if (existsSync(join(dir, "DocRelay.slnx"))) return dir;
    dir = dirname(dir);
  }
  throw new Error("repository root not found");
}

const PAGE = `<!doctype html><meta charset="utf-8"><title>docrelay test origin</title><body><script>
window.runRequest = async (r) => {
  const init = { method: r.method, headers: r.headers, mode: "cors", credentials: r.credentials };
  if (r.bodyBase64 !== null) {
    const bytes = Uint8Array.from(atob(r.bodyBase64), (c) => c.charCodeAt(0));
    init.body = r.fileType ? new File([bytes], "synthetic.bin", { type: r.fileType }) : new Blob([bytes]);
  }
  try {
    const response = await fetch(r.url, init);
    return { fetchSucceeded: true, status: response.status, errorName: null, secureContext: window.isSecureContext, exposedHeaderNames: [...response.headers.keys()] };
  } catch (e) {
    return { fetchSucceeded: false, status: null, errorName: String(e && e.name), secureContext: window.isSecureContext, exposedHeaderNames: [] };
  }
};
</script>`;

/** Validates the request; returns a reason or null. */
export function refuse(r) {
  if (!r || typeof r !== "object") return "malformed request";
  if (!(r.mode === "remote" || r.mode === "offline-fixture")) return "unknown mode";
  if (!(r.origin in ORIGINS)) return "unknown origin";
  if (!ALLOWED_METHODS.has(r.method)) return "method not allowed";
  if (r.mode === "remote" && !REMOTE_TARGET.test(r.url ?? "")) return "remote target is not an HTTPS S3 host in eu-central-1";
  if (r.mode === "offline-fixture" && !FIXTURE_TARGET.test(r.url ?? "")) return "offline-fixture target is not loopback";
  if (!(r.credentials === "omit" || r.credentials === "include")) return "invalid credentials mode";
  return null;
}

export async function runOne(r) {
  const require = createRequire(join(repositoryRoot(), "apps", "portal", "package.json"));
  const { chromium } = require("@playwright/test");
  const origin = ORIGINS[r.origin];
  const browser = await chromium.launch({ headless: true, args: [] });
  try {
    const context = await browser.newContext({ ignoreHTTPSErrors: false, serviceWorkers: "block" });
    if (r.mode === "offline-fixture") {
      await context.grantPermissions(["local-network-access"]); // loopback stand-in only; never in remote mode
    }

    if (r.setAppCookie) {
      await context.addCookies([{ name: "docrelay_app_session", value: "synthetic", domain: new URL(origin).hostname, path: "/", secure: true, sameSite: "Lax" }]);
    }

    await context.route((url) => url.origin === origin, (route) => route.fulfill({ status: 200, contentType: "text/html", body: PAGE }));
    const page = await context.newPage();
    await page.goto(`${origin}/`);
    await context.unrouteAll({ behavior: "wait" }); // from here on, nothing is intercepted

    const sent = [];
    page.on("request", async (request) => {
      if (request.url() === r.url) {
        try {
          sent.push(...Object.keys(await request.allHeaders()).map((n) => n.toLowerCase()));
        } catch {
          // header names unavailable: recorded as none
        }
      }
    });
    const result = await page.evaluate((req) => window.runRequest(req), {
      url: r.url, method: r.method, headers: r.headers ?? {}, credentials: r.credentials, bodyBase64: r.bodyBase64 ?? null, fileType: r.fileType ?? null,
    });
    await context.close();
    return { ...result, sentHeaderNames: [...new Set(sent)] };
  } finally {
    await browser.close();
  }
}

async function main() {
  const chunks = [];
  for await (const chunk of process.stdin) chunks.push(chunk);
  let request;
  try {
    request = JSON.parse(Buffer.concat(chunks).toString("utf8"));
  } catch {
    process.exit(2);
  }

  if (refuse(request) !== null) process.exit(2);
  try {
    const result = await runOne(request);
    process.stdout.write(JSON.stringify(result) + "\n");
    process.exit(0);
  } catch {
    process.exit(1);
  }
}

if (import.meta.url === `file://${process.argv[1]}`) {
  await main();
}
