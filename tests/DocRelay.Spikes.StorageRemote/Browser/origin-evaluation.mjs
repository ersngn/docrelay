// D01 remote harness — OFFLINE evaluation of the browser test-origin design (owner-authorized, 2026-12-02).
//
// What it proves (offline only; no AWS host is contacted, no real grant or credential exists here):
//   * Two reserved, never-resolvable HTTPS origins (RFC 6761 ".invalid") are served by Playwright request
//     interception: https://allowed.docrelay-test.invalid and https://disallowed.docrelay-test.invalid.
//   * The page is a secure context, and the browser sends the correct, distinguishable Origin header.
//   * A real File/Blob body reaches the receiver byte-for-byte with its exact length.
//   * CORS preflight is NOT mocked: the browser's own OPTIONS request reaches a real (loopback) server, which
//     applies an S3-style CORS rule; for the disallowed origin the PUT is never sent.
//   * TLS validation is never disabled (no ignoreHTTPSErrors, no --ignore-certificate-* switch).
//   * Only the two .invalid hosts are intercepted: an S3 bucket URL would go to the real network unmodified.
//   * Tracing, HAR, video and screenshots are off; console output is not captured.
//
// FINDING (verified here, Chromium 159 / Playwright 1.65.1): while ANY route is active in a browser context,
// Chromium does not send a real CORS preflight; Playwright answers it. Interception is therefore used ONLY to
// load the test document; all routes are removed (unrouteAll, waiting for handlers) before any cross-origin
// request, which restores the browser's real preflight. The hazard itself is asserted below so that a change
// in Playwright's behaviour is noticed.
// Offline only, the context is granted "local-network-access" because the stand-in listens on loopback; a real
// S3 endpoint is public and would not need it (the remote adapter must not grant it).
//
// It uses the repository's already-approved @playwright/test (resolved from apps/portal); it adds no
// dependency. Run:  node tests/DocRelay.Spikes.StorageRemote/Browser/origin-evaluation.mjs
// Exit code 0 only if every check passes. Output: one JSON summary line (no URLs with signatures, no secrets).

import { createRequire } from "node:module";
import { createServer } from "node:http";
import { createHash, randomBytes } from "node:crypto";
import { spawn } from "node:child_process";
import { fileURLToPath } from "node:url";

const require = createRequire(new URL("../../../apps/portal/package.json", import.meta.url));
const { chromium } = require("@playwright/test");

export const ALLOWED_ORIGIN = "https://allowed.docrelay-test.invalid";
export const DISALLOWED_ORIGIN = "https://disallowed.docrelay-test.invalid";
const INTERCEPTED_HOSTS = new Set(["allowed.docrelay-test.invalid", "disallowed.docrelay-test.invalid"]);

/** The ONLY interception predicate: exactly the two reserved test hosts over HTTPS. */
export function isInterceptedTestOrigin(url) {
  const u = new URL(url);
  return u.protocol === "https:" && INTERCEPTED_HOSTS.has(u.hostname);
}

/** Launch options: TLS validation stays on; no switch that weakens certificate checks. */
export const LAUNCH_OPTIONS = Object.freeze({ headless: true, args: [] });
export const CONTEXT_OPTIONS = Object.freeze({ ignoreHTTPSErrors: false, recordHar: undefined, recordVideo: undefined, serviceWorkers: "block" });

const PAGE = `<!doctype html><meta charset="utf-8"><title>docrelay test origin</title><body>
<script>
window.uploadWithBlob = async (target, bytes, checksum) => {
  const file = new File([new Uint8Array(bytes)], "synthetic.bin", { type: "application/octet-stream" });
  try {
    const response = await fetch(target, { method: "PUT", body: file, headers: { "x-amz-checksum-sha256": checksum }, mode: "cors", credentials: "omit" });
    return { ok: response.ok, status: response.status, error: null, secure: window.isSecureContext, size: file.size };
  } catch (e) {
    return { ok: false, status: null, error: String(e && e.name), secure: window.isSecureContext, size: file.size };
  }
};
</script>`;

/** A loopback stand-in with an S3-style CORS rule: only ALLOWED_ORIGIN may PUT with Content-Type and the checksum
 * header. FINDING: a typed File makes the browser preflight Content-Type too, so the bucket CORS rule's
 * AllowedHeaders must include it (or uploads must send an untyped Blob). */
function startBucketStandIn() {
  const requests = [];
  const server = createServer((req, res) => {
    const chunks = [];
    req.on("data", (c) => chunks.push(c));
    req.on("end", () => {
      const body = Buffer.concat(chunks);
      requests.push({
        method: req.method,
        origin: req.headers.origin ?? null,
        requestMethod: req.headers["access-control-request-method"] ?? null,
        requestHeaders: req.headers["access-control-request-headers"] ?? null,
        privateNetwork: req.headers["access-control-request-private-network"] ?? null,
        length: body.length,
        contentLength: req.headers["content-length"] ?? null,
        sha256: createHash("sha256").update(body).digest("base64"),
      });
      const allowed = req.headers.origin === ALLOWED_ORIGIN;
      if (req.method === "OPTIONS") {
        if (allowed && req.headers["access-control-request-method"] === "PUT") {
          res.writeHead(200, {
            "Access-Control-Allow-Origin": ALLOWED_ORIGIN,
            "Access-Control-Allow-Methods": "PUT",
            "Access-Control-Allow-Headers": "content-type, x-amz-checksum-sha256", // a typed File adds Content-Type to the preflight
            "Access-Control-Allow-Private-Network": "true",
            "Vary": "Origin",
          });
        } else {
          res.writeHead(403); // S3 refuses a preflight that matches no CORS rule, without CORS headers
        }

        res.end();
        return;
      }

      res.writeHead(200, allowed ? { "Access-Control-Allow-Origin": ALLOWED_ORIGIN, "Vary": "Origin" } : {});
      res.end();
    });
  });
  return new Promise((resolve) => server.listen(0, "127.0.0.1", () => resolve({ server, requests, port: server.address().port })));
}

function bytesFor() {
  return [...randomBytes(4096)];
}

/** Spawns browser-runner.mjs exactly as the .NET bridge does: request on stdin only, no argv/env payload. */
function runRunner(request) {
  return new Promise((resolve) => {
    const script = fileURLToPath(new URL("./browser-runner.mjs", import.meta.url));
    const child = spawn(process.execPath, [script], { env: { PATH: process.env.PATH, HOME: process.env.HOME, TMPDIR: process.env.TMPDIR ?? "" }, stdio: ["pipe", "pipe", "pipe"] });
    let stdout = "";
    child.stdout.on("data", (d) => (stdout += d));
    child.stderr.resume(); // discarded, as by the bridge
    const timer = setTimeout(() => child.kill("SIGKILL"), 60_000);
    child.on("close", (code) => {
      clearTimeout(timer);
      const lines = stdout.split("\n").filter((l) => l.trim() !== "");
      let result = null;
      try { result = lines.length === 1 ? JSON.parse(lines[0]) : null; } catch { result = null; }
      resolve({ code, stdout, stdoutLines: lines.length, result });
    });
    child.stdin.end(JSON.stringify(request));
  });
}

export async function evaluate() {
  const checks = {};
  checks.interceptionPredicateIsNarrow =
    isInterceptedTestOrigin(`${ALLOWED_ORIGIN}/page`) &&
    isInterceptedTestOrigin(`${DISALLOWED_ORIGIN}/page`) &&
    !isInterceptedTestOrigin("https://drtest-d01-20270115-ab12-stg-0a1b2c.s3.eu-central-1.amazonaws.com/ws/x?X-Amz-Signature=00") &&
    !isInterceptedTestOrigin("http://allowed.docrelay-test.invalid/page") &&
    !isInterceptedTestOrigin("https://evil.docrelay-test.invalid.example/page");
  checks.tlsValidationNotDisabled =
    CONTEXT_OPTIONS.ignoreHTTPSErrors === false && !LAUNCH_OPTIONS.args.some((a) => /ignore-certificate|allow-insecure|disable-web-security/i.test(a));
  checks.sensitiveArtifactsDisabled = CONTEXT_OPTIONS.recordHar === undefined && CONTEXT_OPTIONS.recordVideo === undefined;

  const standIn = await startBucketStandIn();
  const browser = await chromium.launch(LAUNCH_OPTIONS);
  try {
    let intercepted = 0;
    const bytes = [...randomBytes(4096)];
    const checksum = createHash("sha256").update(Buffer.from(bytes)).digest("base64");
    const target = `http://127.0.0.1:${standIn.port}/ws/synthetic-object`;

    /** One isolated context per origin; routes exist only while the test document loads. */
    const run = async (origin, keepRoutes = false) => {
      const context = await browser.newContext(CONTEXT_OPTIONS);
      await context.grantPermissions(["local-network-access"]); // offline loopback stand-in only
      await context.route((url) => isInterceptedTestOrigin(url.toString()), async (route) => {
        intercepted++;
        await route.fulfill({ status: 200, contentType: "text/html", body: PAGE });
      });
      const page = await context.newPage();
      await page.goto(`${origin}/`);
      if (!keepRoutes) {
        await context.unrouteAll({ behavior: "wait" });
      }

      const result = await page.evaluate(([t, b, c]) => window.uploadWithBlob(t, b, c), [target, bytes, checksum]);
      await context.close();
      return result;
    };

    // Hazard check: with routes still active, the real preflight disappears (Playwright answers it).
    const hazardStart = standIn.requests.length;
    await run(ALLOWED_ORIGIN, true);
    const hazardRequests = standIn.requests.slice(hazardStart);
    checks.hazardPreflightSuppressedWhileRouting = hazardRequests.some((r) => r.method === "PUT") && !hazardRequests.some((r) => r.method === "OPTIONS");

    const start = standIn.requests.length;
    const allowed = await run(ALLOWED_ORIGIN);
    const afterAllowed = standIn.requests.length;
    const disallowed = await run(DISALLOWED_ORIGIN);
    const disallowedRequests = standIn.requests.slice(afterAllowed);
    const allowedRequests = standIn.requests.slice(start, afterAllowed);
    const allowedPreflight = allowedRequests.find((r) => r.method === "OPTIONS");
    const allowedPut = allowedRequests.find((r) => r.method === "PUT");

    checks.secureContext = allowed.secure === true && disallowed.secure === true;
    checks.realPreflightObserved = allowedPreflight?.origin === ALLOWED_ORIGIN && allowedPreflight?.requestMethod === "PUT"
      && /x-amz-checksum-sha256/i.test(allowedPreflight?.requestHeaders ?? "");
    checks.allowedUploadSucceeded = allowed.ok === true && allowedPut?.origin === ALLOWED_ORIGIN;
    checks.blobBytesPreserved = allowedPut?.length === 4096 && allowedPut?.contentLength === "4096" && allowedPut?.sha256 === checksum && allowed.size === 4096;
    checks.originsDistinguishable = disallowedRequests.some((r) => r.origin === DISALLOWED_ORIGIN) && allowedRequests.every((r) => r.origin === ALLOWED_ORIGIN);
    checks.disallowedPreflightRefusedAndNoPutSent = disallowed.ok === false && disallowed.error === "TypeError"
      && disallowedRequests.some((r) => r.method === "OPTIONS") && !disallowedRequests.some((r) => r.method === "PUT");
    checks.onlyPagesWereIntercepted = intercepted === 3;
    checks.privateNetworkPreflightSeen = allowedRequests.some((r) => r.privateNetwork !== null);
  } finally {
    await browser.close();
    standIn.server.close();
  }

  // ---- The production runner (browser-runner.mjs), driven like NodeBrowserBridge: one process, stdin only. ----
  const runner = await startBucketStandIn();
  try {
    const runnerTarget = `http://127.0.0.1:${runner.port}/ws/runner-object`;
    const base = { mode: "offline-fixture", url: runnerTarget, method: "PUT", bodyBase64: Buffer.from(bytesFor()).toString("base64"),
      fileType: "application/octet-stream", headers: { "x-amz-checksum-sha256": "c3ludGhldGlj" }, credentials: "omit", setAppCookie: false };
    const allowedRun = await runRunner({ ...base, origin: "allowed" });
    const allowedSeen = runner.requests.splice(0);
    const disallowedRun = await runRunner({ ...base, origin: "disallowed" });
    const disallowedSeen = runner.requests.splice(0);
    const cookieRun = await runRunner({ ...base, origin: "allowed", credentials: "include", setAppCookie: true });
    runner.requests.splice(0);
    checks.runnerAllowedUploadWithRealPreflight = allowedRun.code === 0 && allowedRun.result?.fetchSucceeded === true
      && allowedSeen.some((r) => r.method === "OPTIONS") && allowedSeen.some((r) => r.method === "PUT" && r.length === 4096);
    checks.runnerDisallowedBlockedNoPut = disallowedRun.code === 0 && disallowedRun.result?.fetchSucceeded === false
      && disallowedRun.result?.errorName === "TypeError" && !disallowedSeen.some((r) => r.method === "PUT");
    // Capture must be proven working (the request's own checksum header is seen) before "no cookie" counts.
    checks.runnerAppCookieNotSentToStorage = cookieRun.code === 0 && (cookieRun.result?.sentHeaderNames ?? []).includes("x-amz-checksum-sha256")
      && !(cookieRun.result?.sentHeaderNames ?? ["cookie"]).includes("cookie");
    checks.runnerReportsOnlyNames = allowedRun.stdoutLines === 1 && !allowedRun.stdout.includes(runnerTarget);
    // Remote mode refuses anything that is not an HTTPS S3 host in eu-central-1 (and so never grants LNA).
    const refusedLoopback = await runRunner({ ...base, mode: "remote", origin: "allowed" });
    const refusedHttp = await runRunner({ ...base, mode: "remote", origin: "allowed", url: "http://drtest-x.s3.eu-central-1.amazonaws.com/ws/x" });
    checks.runnerRemoteModeRefusesNonS3Targets = refusedLoopback.code === 2 && refusedHttp.code === 2 && refusedLoopback.stdout === "" && runner.requests.length === 0;
  } finally {
    runner.server.close();
  }

  // privateNetworkPreflightSeen is informational (browser-version dependent), not a pass condition.
  const required = Object.entries(checks).filter(([k]) => k !== "privateNetworkPreflightSeen");
  return { passed: required.every(([, v]) => v === true), checks };
}

if (import.meta.url === `file://${process.argv[1]}`) {
  const result = await evaluate();
  process.stdout.write(JSON.stringify(result) + "\n");
  process.exit(result.passed ? 0 : 1);
}
