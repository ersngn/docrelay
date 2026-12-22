// What is known about runs of the environment. Reads only, so the Doctor and `dev:status` can use it.
//
//   default.run/lock.<n>            the run's record; the highest number holds the lock. Replaced atomically, only by its holder:
//       run, kind                   "start" | "stop"
//       supervisor, checkout        identity of the process that holds it
//       docker                      null, or what this run owns in Docker, written before anything is created there:
//                                   { endpoint, engineId, instanceId, volume: "intended" | "present" }
//       processes                   true once this run may start processes: from then on the two files below must exist and be valid
//       reference                   the same as `docker`, from the latest run that had one: where to look when nothing is open
//       released                    true only after everything the run owns was seen to be stopped
//   default.run/<n>/host.json       identity of the process host
//   default.run/<n>/processes.json  { children: { name: { intended: true } | { leader, members } } }, written by the host before and
//                                   right after each start
//   default.run/<n>/commands.json   the same for a Docker command that is running, written by the supervisor
//   default.run/<n>/run.json        { phase, step, monitor, ... }: for display only, nothing is decided from it
//
// A record that is not released stays until everything it names is dealt with. It holds no secret.
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { groupMembers, isAlive } from "./identity.mjs";

export const readJson = (path) => { try { return JSON.parse(readFileSync(path, "utf8")); } catch { return null; } };
export const runDirectory = (places, number) => join(places.run, String(number));

const numbers = (places, pattern) => {
  let names;
  try { names = readdirSync(places.run); } catch (error) { if (error.code === "ENOENT") return []; throw error; }
  return names.map((name) => Number(pattern.exec(name)?.[1] ?? 0)).filter(Boolean).sort((a, b) => b - a);
};
export const lockNumbers = (places) => numbers(places, /^lock\.(\d{1,9})$/);
/** Runs that still have a folder. */
export const runNumbers = (places) => numbers(places, /^(\d{1,9})$/);

const isIdentity = (p) => Number.isInteger(p?.pid) && p.pid > 1 && Number.isInteger(p.pgid) && Number.isInteger(p.uid) && typeof p.start === "string" && p.start !== "";
const isOwnership = (d) => typeof d?.endpoint === "string" && /^unix:\/\/\/./.test(d.endpoint) && typeof d.engineId === "string" && d.engineId !== ""
  && typeof d.instanceId === "string" && d.instanceId !== "" && ["intended", "present"].includes(d.volume);
const isLock = (l) => isIdentity(l?.supervisor) && [l.docker, l.reference].every((d) => (d ?? null) === null || isOwnership(d));

/** Applications of a process record, or null when the file is missing or damaged. An intended start without identity never ran: see gate.mjs. */
function readChildren(path) {
  const children = readJson(path)?.children;
  if (!children || typeof children !== "object" || Array.isArray(children)) return null;
  const known = Object.entries(children).filter(([, app]) => app?.intended !== true);
  return known.every(([, app]) => isIdentity(app?.leader) && Array.isArray(app.members) && app.members.every(isIdentity)) ? Object.fromEntries(known) : null;
}

/**
 * The latest run. `state`: "none"; "released" after a clean end; "running" while its supervisor lives; "host" while only the process
 * host lives (it is stopping the applications); "dead" when both are gone; "unknown" when that cannot be determined.
 */
export function latestRun(places, table) {
  for (;;) {
    const number = lockNumbers(places)[0];
    if (!number) return { state: "none", number: 0 };
    const view = describeRun(places, number, table);
    if (view.lock || existsSync(join(places.run, `lock.${number}`))) return view; // otherwise a newer holder just removed it: look again
  }
}

/** Every run with a record, newest first. A record that another command closed and removed in this moment is none, not a damaged one. */
export const allRuns = (places, table) => lockNumbers(places).map((n) => describeRun(places, n, table)).filter((run) => run.lock || existsSync(join(places.run, `lock.${run.number}`)));

/** Runs that ended without releasing their record, newest first: something of them may still be there. */
export const crashedRuns = (places, table) => (table ? allRuns(places, table).filter((run) => run.state === "dead") : []);

/** `damaged`: the record cannot be trusted to name everything the run owns. */
export function describeRun(places, number, table) {
  const directory = runDirectory(places, number), file = (name) => join(directory, name), raw = readJson(join(places.run, `lock.${number}`)), lock = isLock(raw) ? raw : null;
  const processes = readChildren(file("processes.json")), commands = readChildren(file("commands.json")), host = readJson(file("host.json")), children = { ...processes, ...commands };
  const missing = (value, name) => value === null && (lock?.processes === true || existsSync(file(name)));
  const damaged = !lock || missing(processes, "processes.json") || missing(commands, "commands.json") || (host === null ? existsSync(file("host.json")) || Object.keys(processes ?? {}).length > 0 : !isIdentity(host));
  const view = { number, directory, lock, host: isIdentity(host) ? host : null, info: readJson(file("run.json")), children, damaged };
  if (lock?.released === true) return { ...view, state: "released" };
  if (!lock || !table) return { ...view, state: "unknown" };
  if (isAlive(lock.supervisor, table)) return { ...view, state: "running" };
  if (isAlive(view.host, table)) return { ...view, state: "host" };
  return { ...view, state: "dead" };
}

/** Ids of all processes that provably belong to a run's applications: proven groups, and recorded members that still match. */
export function ownProcessIds({ children }, table) {
  const ids = new Set();
  for (const { leader, members } of Object.values(children)) {
    if (isAlive(leader, table) && table.get(leader.pid).pgid === leader.pid) for (const p of groupMembers(leader.pid, table)) ids.add(p.pid);
    for (const m of members) if (isAlive(m, table)) ids.add(m.pid);
  }
  return ids;
}
