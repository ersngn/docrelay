// What this environment owns, what of it really runs, and how a start or stop ended. The only place that decides what start, stop and
// status say about the end and with which exit code.
//   Where to look comes from the run records: Docker's current context may have changed, and a process list alone proves no ownership.
//   What runs comes from fresh answers of that Docker engine and of the system, never from a record.
// Whatever cannot be established is said to be unknown.
import { readdirSync } from "node:fs";
import { groupMembers, isAlive } from "./identity.mjs";
import { describeRun, lockNumbers, ownProcessIds } from "./runs.mjs";
import { readManifest } from "./state.mjs";

const ask = async (question) => { try { return await question(); } catch { return null; } };
const hasState = (places) => { try { return readdirSync(places.state).some((name) => name !== ".DS_Store"); } catch (error) { return error.code !== "ENOENT"; } };

/**
 * From the records only.
 * @param run the number of the own run, which is open although its supervisor lives
 * @returns { runs, targets, unknown }: every run that is not closed; the Docker engines that may hold containers of ours, each
 *          { endpoint, engineId, instanceId, volume }; and what the records cannot tell
 */
export function resolveOwnership({ places, instance, table, run = 0 }) {
  const manifest = readManifest(places.state, instance), saved = hasState(places), unknown = [];
  const views = lockNumbers(places).map((n) => describeRun(places, n, table));
  const ownsSomething = (v) => !v.lock || Boolean(v.lock.docker) || v.lock.processes === true || v.damaged;
  const runs = views.filter((v) => v.number === run || (["dead", "unknown"].includes(v.state) && table !== null && ownsSomething(v)));
  if (runs.some((v) => v.damaged)) unknown.push("The record of a run is damaged or incomplete, so its processes are not all known.");
  const reference = views.map((v) => v.lock?.docker ?? v.lock?.reference).find(Boolean); // every run that ever got as far as a saved state left one
  if (saved && !reference) unknown.push("The records of earlier runs are missing, so it is not known whether processes of them still run.");

  const targets = [], add = (d) => { const same = targets.find((t) => t.endpoint === d.endpoint && t.engineId === d.engineId && t.instanceId === d.instanceId); if (!same) targets.push({ ...d }); else if (d.volume === "present") same.volume = "present"; };
  for (const { lock } of runs) if (lock?.docker) add(lock.docker);
  if (targets.length === 0) {
    if (reference && saved && (!manifest || manifest.instanceId === reference.instanceId)) add({ ...reference, volume: "closed" }); // an ended run: its volume may have been removed since
    else add({ endpoint: undefined, engineId: null, instanceId: manifest?.instanceId ?? null, volume: saved ? "required" : "none" });
  }
  return { runs, targets, unknown };
}

/** One engine, looked at now. `own` holds running containers only when the engine is the recorded one. */
export async function lookAtTarget(engine, target) {
  const docker = await ask(() => engine.inspectDocker(target.endpoint));
  if (!docker || docker.volume.state === "unknown") return { target, docker: null, own: [], other: [], unknown: target.volume === "none" ? null : "Docker does not answer, so whether PostgreSQL and Mailpit run is unknown." };
  if (target.engineId !== null && docker.engineId !== target.engineId) return { target, docker: null, own: [], other: [], unknown: "Another Docker engine answers at the address this environment used. It was left alone, and whether PostgreSQL and Mailpit run is unknown." };
  const running = [...docker.services].filter(([, c]) => c.running), ours = ([, c]) => target.instanceId !== null && c.instanceId === target.instanceId;
  const volumeOk = !["present", "required"].includes(target.volume) || (docker.volume.state === "present" && docker.volume.instanceId === target.instanceId);
  return { target, docker, own: running.filter(ours).map(([name]) => name), other: running.filter((c) => !ours(c)).map(([name]) => name),
    unknown: volumeOk ? null : "The database volume of this environment is not on this Docker engine, or it belongs to something else. Whether everything was found is unknown." };
}

/** What still runs of the given runs, by identity; `unproven` may be ours or not. */
export function findProcesses(runs, table) {
  const found = { active: [], unproven: [] };
  for (const view of runs) {
    if (view.host && isAlive(view.host, table)) found.active.push({ name: "process host", pid: view.host.pid });
    for (const [name, app] of Object.entries(view.children)) {
      const own = ownProcessIds({ children: { [name]: app } }, table);
      for (const pid of own) found.active.push({ name, pid });
      // Members of a recorded group whose leader is gone may be ours, but nothing proves it.
      if (!table.has(app.leader.pid)) for (const p of groupMembers(app.leader.pid, table)) if (!own.has(p.pid)) found.unproven.push({ name, pid: p.pid });
    }
  }
  return found;
}

/** Records and fresh answers together: { processes: { active, unproven }, containers: { own, other }, unknown, runs, looks }. */
export async function observe({ engine, places, instance, run = 0 }) {
  const table = await ask(engine.table), { runs, targets, unknown } = resolveOwnership({ places, instance, table, run });
  const looks = await Promise.all(targets.map((target) => lookAtTarget(engine, target)));
  if (!table) unknown.push("The processes of this computer could not be listed.");
  const processes = table ? findProcesses(runs, table) : { active: [], unproven: [] };
  for (const { unknown: text } of looks) if (text && !unknown.includes(text)) unknown.push(text);
  const all = (key) => [...new Set(looks.flatMap((look) => look[key]))];
  const own = all("own"); // two open runs can belong to two instances: a container of one is no stranger for the other
  return { processes, containers: { own, other: all("other").filter((name) => !own.includes(name)) }, unknown, runs, looks };
}

/**
 * @param failed the operation itself failed (a request to stop is no failure)
 * @param killed names of applications that had to be killed
 * @returns { state: "stopped" | "incomplete" | "unknown", code, killed, title, details }
 */
export function conclude({ processes, containers, unknown }, { failed = false, killed = [] } = {}) {
  const left = [], names = [...new Set(processes.active.map((p) => p.name))], all = [...new Set(killed)];
  if (names.length > 0) left.push(`Still running: ${names.map((name) => `${name} (PID ${processes.active.filter((p) => p.name === name).map((p) => p.pid).join(", ")})`).join(", ")}. Run pnpm dev:stop.`);
  for (const { name, pid } of processes.unproven) left.push(`A process that may belong to ${name} (PID ${pid}) could not be proven to be ours and was left alone. Look at it yourself.`);
  if (containers.own.length > 0) left.push(`Containers still running: ${containers.own.join(", ")}. Run pnpm dev:stop.`);
  if (containers.other.length > 0) left.push(`Containers that do not belong to the saved state were left alone: ${containers.other.join(", ")}. Run pnpm dev:doctor.`);
  const state = left.length > 0 ? "incomplete" : unknown.length > 0 ? "unknown" : "stopped";
  const title = { stopped: "Stopped.", incomplete: "Not everything is stopped.", unknown: "It is not known whether everything is stopped." }[state];
  return { state, code: state !== "stopped" || failed || all.length > 0 ? 1 : 0, killed: all, title: `${title} Your data stays.`, details: [...left, ...unknown] };
}

/** The lines for the terminal. */
export const describeEnd = ({ killed, title, details }) => [...(killed.length > 0 ? [`Had to be killed after the time limit: ${killed.join(", ")}`] : []), title, ...details.map((line) => `  ${line}`)];
