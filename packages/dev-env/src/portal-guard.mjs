// Development only. Loaded into the Portal's `next dev` process by `pnpm dev`: the internal port answers only the HTTPS edge.
// Not an authentication system: one random key per run, no users, no options. It does not protect against programs that run
// as the same operating-system user (they can read the key file).
import http from "node:http";
import { createHash, timingSafeEqual } from "node:crypto";
import { readFileSync } from "node:fs";
import { GUARD_HEADER, GUARD_TEXT } from "./settings.mjs";

const file = process.env.DOCRELAY_DEV_EDGE_KEY_FILE;
if (!file) throw new Error("The DocRelay development guard was loaded outside pnpm dev.");

const production = () => process.env.NODE_ENV === "production"; // Next.js sets it after this module was loaded
const digest = (value) => createHash("sha256").update(value).digest();
let refuseAlways = production();
let expected = null;

function allowed(request) {
  // Node.js builds both lists lazily from rawHeaders, so they are read before rawHeaders changes.
  const { headers, headersDistinct } = request;
  const values = [], kept = [];
  for (let i = 0; i < request.rawHeaders.length; i += 2) {
    if (request.rawHeaders[i].toLowerCase() === GUARD_HEADER) values.push(request.rawHeaders[i + 1]);
    else kept.push(request.rawHeaders[i], request.rawHeaders[i + 1]);
  }
  request.rawHeaders = kept;
  delete headers[GUARD_HEADER];
  delete headersDistinct[GUARD_HEADER];
  refuseAlways ||= production();
  if (refuseAlways) return false;
  if (!expected) {
    try {
      const key = readFileSync(file, "utf8");
      if (!/^[0-9a-f]{64}$/.test(key)) return false;
      expected = digest(key);
    } catch { return false; }
  }
  return values.length === 1 && timingSafeEqual(digest(values[0]), expected);
}

const emit = http.Server.prototype.emit;
http.Server.prototype.emit = function guardedEmit(event, ...args) {
  if (event === "request" || event === "checkContinue" || event === "checkExpectation") {
    if (!allowed(args[0])) {
      args[1].writeHead(403, { "content-type": "text/plain; charset=utf-8", "cache-control": "no-store", connection: "close" });
      args[1].end(GUARD_TEXT);
      return true;
    }
  } else if (event === "upgrade" || event === "connect") {
    if (!allowed(args[0])) { args[1].destroy(); return true; }
  }
  return emit.call(this, event, ...args);
};
