// `pnpm dev:status`. Reads only. "Ready" needs living processes with their recorded identity, healthy containers and a recent monitor
// round; the saved phase alone never counts.
import { isAlive } from "./identity.mjs";
import { sanitize } from "./report.mjs";
import { crashedRuns, latestRun, readJson, ownProcessIds } from "./runs.mjs";
import { APPLICATIONS, belongs, locations } from "./settings.mjs";
import { join } from "node:path";
import { readManifest } from "./state.mjs";

export const FRESH = 45_000, GUARD_FRESH = 20_000;
const ago = (ms) => { const s = Math.max(0, Math.round(ms / 1000)); return s < 90 ? `${s} s` : s < 5400 ? `${Math.round(s / 60)} min` : `${(s / 3600).toFixed(1)} h`; };

/** @returns { code, state, services: [{ name, up, detail }], notes } */
export async function readStatus({ instance, engine, places, uid }) {
  const [table, report] = await Promise.all([engine.table(), engine.inspectDocker()]);
  const run = latestRun(places, table), manifest = readManifest(places.state, instance), notes = [];
  const container = (name) => { const found = report.services.get(name); return belongs(found, manifest) ? found : undefined; }, answered = report.volume.state !== "unknown";
  const services = [["PostgreSQL", instance.containers[0], `127.0.0.1:${instance.ports.postgres}`], ["Mailpit", instance.containers[1], instance.mailpit]]
    .map(([label, name, address]) => ({ name: label, up: Boolean(container(name)?.healthy), detail: address, running: Boolean(report.services.get(name)?.running), unknown: !answered }));
  const alive = (name) => { const app = run.children?.[name]; return Boolean(table && app && isAlive(app.leader, table)); };
  const addresses = { edge: null, portal: instance.portal, marketing: instance.marketing, api: instance.api, worker: "no address" };
  for (const name of ["api", "worker", "portal", "marketing"]) {
    const up = name === "portal" ? alive("portal") && alive("edge") : alive(name);
    services.push({ name: { api: "API", worker: "Worker", portal: "Portal", marketing: "Marketing" }[name], up, detail: addresses[name], log: name });
  }
  if (report.volume.state === "present" && manifest && report.volume.instanceId !== manifest.instanceId) notes.push("The database volume does not belong to the saved state. Run pnpm dev:doctor.");
  if (!answered) notes.push("Docker does not answer, so the state of PostgreSQL and Mailpit is unknown.");
  if (["none", "released", "dead"].includes(run.state)) {
    const crashed = crashedRuns(places, table), left = crashed.reduce((sum, one) => sum + ownProcessIds(one, table).size, 0), containers = services.some((s) => s.running);
    if (left > 0) notes.push(`${left} process(es) of a crashed run are still there. Run pnpm dev:stop.`);
    else if (crashed.length > 0) notes.push("A crashed run was not cleaned up yet. Run pnpm dev:stop.");
    else if (containers) notes.push("The containers still run. Run pnpm dev:stop to stop them.");
    if (crashed.length === 0 && !containers && !answered && manifest) return { code: 1, state: "unknown", run, manifest, services, notes, uid };
    return { code: crashed.length > 0 || containers ? 1 : 3, state: crashed.length > 0 || containers ? "stopped, with leftovers" : "stopped", run, manifest, services, notes, uid };
  }
  if (run.state !== "running") return { code: 1, state: run.state === "host" ? "stopping" : "unknown", run, manifest, services, notes, uid };
  const { phase = "starting", issues = [], monitorAt = 0, guard, guardAt = 0, step } = run.info ?? {};
  if (phase !== "ready") return { code: 1, state: phase === "starting" && step ? `starting (${step})` : phase, run, manifest, services, notes, uid };
  const missing = [...APPLICATIONS.filter((name) => !alive(name)), ...(isAlive(run.host, table) ? [] : ["process host"]), ...services.filter((s) => !s.up).map((s) => s.name)];
  const proven = guard === "verified" && Date.now() - guardAt <= GUARD_FRESH, stale = Date.now() - monitorAt > FRESH;
  if (!proven) notes.push("The protection of the Portal's internal port is not verified right now, so HTTPS forwarding is suspended.");
  if (stale) notes.push("The last health check is too old.");
  if (issues.length > 0) notes.push(`Degraded: ${issues.join(", ")}`);
  const ready = missing.length === 0 && proven && !stale && issues.length === 0;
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
