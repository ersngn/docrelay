// What is known about runs of the environment. Reads only, so the Doctor and `dev:status` can use it.
//
//   default.run/lock.<n>          { run, supervisor, checkout, released }; the highest number counts
//   default.run/<n>/host.json     identity of the process host
//   default.run/<n>/processes.json  { children: { name: { leader, members } } }, written by the host
//   default.run/<n>/run.json      { phase, step, monitor, ... }, written by the supervisor
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { groupMembers, isAlive } from "./identity.mjs";

export const readJson = (path) => { try { return JSON.parse(readFileSync(path, "utf8")); } catch { return null; } };
export const runDirectory = (places, number) => join(places.run, String(number));

export function lockNumbers(places) {
  let names;
  try { names = readdirSync(places.run); } catch (error) { if (error.code === "ENOENT") return []; throw error; }
  return names.map((name) => Number(/^lock\.(\d{1,9})$/.exec(name)?.[1] ?? 0)).filter(Boolean).sort((a, b) => b - a);
}

/**
 * The latest run. `state`: "none"; "released" after a clean end; "running" while its supervisor lives; "host" while only the process
 * host lives (it is stopping the applications); "dead" when both are gone; "unknown" when that cannot be determined.
 */
export function latestRun(places, table) {
  const number = lockNumbers(places)[0];
  if (!number) return { state: "none", number: 0 };
  const directory = runDirectory(places, number), lock = readJson(join(places.run, `lock.${number}`));
  const view = { number, directory, lock, host: readJson(join(directory, "host.json")), info: readJson(join(directory, "run.json")), children: readJson(join(directory, "processes.json"))?.children ?? {} };
  if (lock?.released === true) return { ...view, state: "released" };
  if (!lock?.supervisor || !table) return { ...view, state: "unknown" };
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
