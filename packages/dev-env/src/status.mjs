// `pnpm dev:status`. Reads only. "Ready" needs living processes with their recorded identity, healthy containers and a recent monitor
// round; the saved phase alone never counts.
import { isAlive } from "./identity.mjs";
import { sanitize } from "./report.mjs";
import { isForwardingAllowed } from "./lease.mjs";
import { conclude, observe } from "./outcome.mjs";
import { latestRun, readJson } from "./runs.mjs";
import { APPLICATIONS, belongs, GUIDE, locations } from "./settings.mjs";
import { join } from "node:path";
import { readManifest } from "./state.mjs";

export const FRESH = 45_000;
const ago = (ms) => { const s = Math.max(0, Math.round(ms / 1000)); return s < 90 ? `${s} s` : s < 5400 ? `${Math.round(s / 60)} min` : `${(s / 3600).toFixed(1)} h`; };

/** @returns { code, state, services: [{ name, up, detail }], notes } */
export async function readStatus({ instance, engine, places, uid }) {
  const table = await engine.table(), run = latestRun(places, table), manifest = readManifest(places.state, instance), notes = [];
  // The same look as at the end of a start or stop: the recorded Docker engine, whatever Docker's current context is.
  const own = run.state === "running" || run.state === "host" ? run.number : 0, seen = await observe({ engine, places, instance, run: own });
  const report = seen.looks.map((look) => look.docker).find(Boolean) ?? { services: new Map() }, answered = seen.looks.every((look) => look.docker !== null);
  const container = (name) => { const found = report.services.get(name); return belongs(found, manifest) ? found : undefined; };
  const services = [["PostgreSQL", instance.containers[0], `127.0.0.1:${instance.ports.postgres}`], ["Mailpit", instance.containers[1], instance.mailpit]]
    .map(([label, name, address]) => ({ name: label, up: Boolean(container(name)?.healthy), detail: address, running: Boolean(report.services.get(name)?.running), unknown: !answered }));
  const alive = (name) => { const app = run.children?.[name]; return Boolean(table && app && isAlive(app.leader, table)); };
  const addresses = { edge: null, portal: instance.portal, marketing: instance.marketing, api: instance.api, worker: "no address" };
  for (const name of ["api", "worker", "portal", "marketing"]) {
    const up = name === "portal" ? alive("portal") && alive("edge") : alive(name);
    services.push({ name: { api: "API", worker: "Worker", portal: "Portal", marketing: "Marketing" }[name], up, detail: addresses[name], log: name });
  }
  if (["none", "released", "dead"].includes(run.state)) {
    const end = conclude(seen), open = seen.runs.length > 0;
    notes.push(...end.details);
    if (seen.processes.active.length > 0) notes.push("Processes of a crashed run are still there. Run pnpm dev:stop.");
    else if (open) notes.push("An earlier run was not cleaned up yet. Run pnpm dev:stop.");
    if (end.state === "stopped" && !open) return { code: 3, state: "stopped", run, manifest, services, notes, uid };
    return { code: 1, state: end.state === "unknown" ? "unknown" : "stopped, with leftovers", run, manifest, services, notes, uid };
  }
  notes.push(...seen.unknown);
  if (run.state === "unknown") notes.push(table ? `The record of the latest run is damaged. See "Recovery" in ${GUIDE}.` : "Nothing is known about the applications.");
  if (run.state !== "running") return { code: 1, state: run.state === "host" ? "stopping" : "unknown", run, manifest, services, notes, uid };
  const { phase = "starting", issues = [], monitorAt = 0, guard, step } = run.info ?? {};
  if (phase !== "ready") return { code: 1, state: phase === "starting" && step ? `starting (${step})` : phase, run, manifest, services, notes, uid };
  const missing = [...APPLICATIONS.filter((name) => !alive(name)), ...(isAlive(run.host, table) ? [] : ["process host"]), ...services.filter((s) => !s.up).map((s) => s.name)];
  const proven = guard === "verified" && isForwardingAllowed(join(run.directory, "config", "edge-lease")), stale = Date.now() - monitorAt > FRESH;
  if (!proven) notes.push("The protection of the Portal's internal port is not verified right now, so HTTPS forwarding is suspended.");
  if (stale) notes.push("The last health check is too old.");
  if (issues.length > 0) notes.push(`Degraded: ${issues.join(", ")}`);
  const ready = missing.length === 0 && seen.unknown.length === 0 && proven && !stale && issues.length === 0;
  return { code: ready ? 0 : 1, state: ready ? "ready" : "degraded", run, manifest, services, notes, uid };
}

export async function status(ctx) {
  const { instance, engine } = ctx, home = ctx.stateHome ?? ctx.home, places = locations(home, instance);
  const s = await readStatus({ instance, engine, places, uid: ctx.uid });
  const show = (text) => ctx.write(`${sanitize(text, home)}\n`);
  show(`DocRelay development environment: ${s.state}`);
  if (s.run.lock && !["none", "released"].includes(s.run.state)) show(`Checkout: ${s.run.lock.checkout}${s.run.info?.readyAt ? `, ready for ${ago(Date.now() - s.run.info.readyAt)}` : ""}`);
  ctx.write("\n");
  for (const { name, up, unknown, detail } of s.services) show(`  ${up ? "up  " : unknown ? "?   " : "down"}  ${name.padEnd(11)}${detail}`);
  if (s.run.directory && readJson(join(s.run.directory, "host.json"))) ctx.write(`\n  Logs: ${sanitize(join(s.run.directory, "logs"), home)}\n`);
  if (s.notes.length > 0) ctx.write(`\n${s.notes.map((n) => sanitize(n, home)).join("\n")}\n`);
  return s.code;
}
