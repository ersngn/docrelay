// What "ready" means (design sections 3.8 and 3.11). Every check needs positive evidence from this run.
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { sessions } from "./database.mjs";
import { Stop } from "./failure.mjs";
import { GUARD_HEADER, GUARD_TEXT } from "./settings.mjs";
import { edgeRequest, plainRequest, upgrade } from "./web.mjs";

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/** Repeats a check until it returns a value other than undefined, the time is over, or `ended()` reports that it is pointless. */
export async function waitFor(check, { limit, ended = () => false, every = 250 }) {
  for (const end = Date.now() + limit; ;) {
    const value = await check().catch(() => undefined);
    if (value !== undefined) return value;
    if (Date.now() >= end || ended()) return undefined;
    await sleep(every);
  }
}

const json = (reply) => { try { return JSON.parse(reply.text); } catch { return null; } };

/** `__Host-` cookie, Secure and HttpOnly. */
export const isHostCookie = (cookie) => /^__Host-[\w-]+=/.test(cookie) && /;\s*secure\b/i.test(cookie) && /;\s*httponly\b/i.test(cookie) && /;\s*path=\/(;|$)/i.test(cookie) && !/;\s*domain=/i.test(cookie);

/**
 * API: key ring and database. The requests act as the known proxy 127.0.0.1, so they do not prove the HTTPS chain. A 400 alone proves
 * nothing, because a body that does not bind is refused without the database; so the session of this run is required too.
 */
export async function checkApi({ instance, runId, db }) {
  const forwarded = { "x-forwarded-proto": "https", "x-forwarded-for": "127.0.0.1", origin: instance.portal };
  const csrf = await plainRequest(instance.ports.api, "/api/v1/auth/csrf", { headers: forwarded, timeout: 15_000 });
  const cookie = csrf.headers["set-cookie"]?.find(isHostCookie), token = json(csrf)?.token;
  if (csrf.status !== 200 || !cookie || typeof token !== "string") return "the API does not issue CSRF tokens (key ring)";
  const probe = await plainRequest(instance.ports.api, "/api/v1/auth/email/verify", { method: "POST", timeout: 15_000, body: JSON.stringify({ token: "x" }),
    headers: { ...forwarded, "content-type": "application/json", "x-csrf-token": token, cookie: cookie.split(";")[0] } });
  if (probe.status !== 400 || json(probe)?.code !== "VALIDATION_FAILED") return "the API does not answer a request that needs the database";
  const found = (await sessions(db)).some((s) => s.role === "docrelay_control" && s.application === runId);
  return found ? null : "the API has no database session of this run";
}

const RELAY_EVENT = /\[(4300[12]|43012)\]\s*\n?\s*([^\n]*)/g;
/** The lane of invitation emails is closed (46101) or open (46102). Only the wait for a usable key is accepted: until the API has encrypted the first one there is none. */
const LANE_EVENT = /\[(4610[12])\]\s*\n?\s*([^\n]*)/g;

/**
 * Worker: its queue session, and proof that email delivery is configured. With an empty key ring that is the relay's own report that only
 * the key is missing (its last check); otherwise its database session. The lane of invitation emails reports its first state. Silence is not proof.
 * Returns null when proven, undefined while undecided, or the reason.
 */
export function judgeWorker({ log, found, runId, hasEmailKey }) {
  const events = [...log.matchAll(RELAY_EVENT)].map(([, id, text]) => ({ id, keyMissing: id === "43002" && /key_ring_unavailable/.test(text) }));
  const bad = events.find((event) => !event.keyMissing);
  if (bad) return `the Worker's email delivery is not ready (event ${bad.id})`;
  const lane = [...log.matchAll(LANE_EVENT)];
  if (lane.some(([, id, text]) => id === "46101" && !/KeyDirectory \(no usable key\)/.test(text))) return "the Worker's invitation emails are not configured (event 46101)";
  if (lane.length === 0) return undefined;
  const has = (role) => found.some((s) => s.role === role && s.application === runId);
  if (!has("docrelay_scheduler")) return undefined;
  if (hasEmailKey) return has("docrelay_mailer") ? null : undefined;
  return events.some((event) => event.keyMissing) ? null : undefined;
}

export async function checkWorker({ runId, db, directory, hasEmailKey }) {
  return judgeWorker({ log: readFileSync(join(directory, "logs", "worker.log"), "utf8"), found: await sessions(db), runId, hasEmailKey });
}

const FORGED = (instance) => ({ host: `localhost:${instance.ports.portal}`, "x-forwarded-proto": "https", "x-forwarded-for": "127.0.0.1", origin: instance.portal });
const quietly = (promise) => promise.catch((error) => ({ failure: error.code ?? "failed" }));

/**
 * The internal port without the key: "closed" (the guard refused, recognised by its exact text), "open" (anything else answered), or
 * "silent" (no listener or no answer in time).
 */
export async function probeInternalPort(instance, { upgrades = true } = {}) {
  const port = instance.ports.portalInternal, headers = FORGED(instance);
  const replies = await Promise.all([quietly(plainRequest(port, "/en/login", { headers: { host: headers.host } })), quietly(plainRequest(port, "/api/v1/auth/csrf", { headers }))]);
  // An unguarded server accepts exactly this upgrade, so "closed" means the guard. Other paths prove nothing.
  const channel = upgrades ? await upgrade({ port, host: headers.host, origin: instance.portal, path: "/_next/hmr" }) : "closed";
  if (replies.some((r) => !r.failure && !(r.status === 403 && r.text === GUARD_TEXT)) || /^\d|invalid/.test(channel)) return "open";
  return replies.some((r) => r.failure) || channel !== "closed" ? "silent" : "closed";
}

/** The positive counterpart: with the key, the Portal itself answers (the language redirect of "/", which compiles no page). */
export async function portalAnswers(instance, key) {
  const reply = await plainRequest(instance.ports.portalInternal, "/", { headers: { ...FORGED(instance), [GUARD_HEADER]: key } });
  return reply.status === 307 && /^\/(tr|en)$/.test(reply.headers.location ?? "");
}

/** The Portal through the edge: both languages, the CSRF chain and the development channel. */
export async function checkPortal({ instance, authority }) {
  const port = instance.ports.portal;
  for (const lang of ["tr", "en"]) {
    const page = await edgeRequest(port, authority, `/${lang}/login`, { timeout: 120_000 });
    if (page.status !== 200 || !new RegExp(`<html[^>]*\\slang="${lang}"`).test(page.text)) return `the Portal page /${lang}/login does not render`;
  }
  const csrf = await edgeRequest(port, authority, "/api/v1/auth/csrf", { timeout: 60_000 });
  if (csrf.status !== 200 || !csrf.headers["set-cookie"]?.some(isHostCookie)) return "the API is not reachable through the edge and the Portal";
  const channel = await upgrade({ port, authority, host: `localhost:${port}`, origin: instance.portal, path: "/_next/hmr" });
  return channel === "101" ? null : "the Portal's development channel does not work through the edge";
}

export async function checkMarketing({ instance }) {
  for (const lang of ["tr", "en"]) {
    const page = await plainRequest(instance.ports.marketing, `/${lang}`, { timeout: 120_000, headers: { host: `localhost:${instance.ports.marketing}` } });
    if (page.status !== 200 || !new RegExp(`<html[^>]*\\slang="${lang}"`).test(page.text)) return `the Marketing page /${lang} does not render`;
  }
  return null;
}

/** Turns a check that returns null, undefined or a reason into a step that succeeds or stops the start. */
export async function prove(check, { limit, ended, log, what }) {
  let last;
  const done = await waitFor(async () => { last = await check(); return last === null ? true : undefined; }, { limit, ended });
  if (!done) throw new Stop(last ?? `${what} did not become ready in time`, "See the log file.", log);
}
