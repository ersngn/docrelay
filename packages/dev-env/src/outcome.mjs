// How a start or a stop ended. The one place that decides what is said and with which exit code: from fresh observations of Docker and
// the processes, never from what the command believes to have done. What cannot be observed is said to be unknown.
import { groupMembers, isAlive } from "./identity.mjs";
import { crashedRuns, describeRun, ownProcessIds } from "./runs.mjs";
import { belongs } from "./settings.mjs";
import { readManifest } from "./state.mjs";

const ask = async (question) => { try { return await question(); } catch { return null; } };

/**
 * Looks at everything that may still run.
 * @param run the number of the own run, whose applications count as well
 * @returns { processes: null | { active: [{ name, pid }], unproven: [{ name, pid }] }, containers: null | { own: [names], other: [names] } };
 *          null means that the system did not answer
 */
export async function observe({ engine, places, instance, run = 0 }) {
  const [table, docker] = await Promise.all([ask(engine.table), ask(engine.inspectDocker)]);
  let processes = null;
  if (table) {
    processes = { active: [], unproven: [] };
    for (const view of [...crashedRuns(places, table), ...(run > 0 ? [describeRun(places, run, table)] : [])]) {
      if (view.host && isAlive(view.host, table)) processes.active.push({ name: "process host", pid: view.host.pid });
      for (const [name, app] of Object.entries(view.children)) {
        const own = ownProcessIds({ children: { [name]: app } }, table);
        for (const pid of own) processes.active.push({ name, pid });
        if (!table.has(app.leader.pid)) for (const p of groupMembers(app.leader.pid, table)) if (!own.has(p.pid)) processes.unproven.push({ name, pid: p.pid });
      }
    }
  }
  const manifest = readManifest(places.state, instance), answered = docker && docker.volume.state !== "unknown";
  const running = answered ? [...docker.services].filter(([, c]) => c.running) : [];
  return { processes, containers: answered ? { own: running.filter(([, c]) => belongs(c, manifest)).map(([name]) => name), other: running.filter(([, c]) => !belongs(c, manifest)).map(([name]) => name) } : null };
}

/** Whether something of ours is known to be left. */
export const somethingLeft = ({ processes, containers }) => Boolean(processes?.active.length || processes?.unproven.length || containers?.own.length || containers?.other.length);

/**
 * @param failed the operation itself failed (a request to stop is no failure)
 * @param killed names of applications that had to be killed
 * @param existed whether this computer has any saved state; without it there are no containers of ours to ask about
 * @returns { state: "stopped" | "incomplete" | "unknown", code, lines }
 */
export function conclude(observation, { failed = false, killed = [], existed = true } = {}) {
  const { processes, containers } = observation, lines = [];
  if (killed.length > 0) lines.push(`Had to be killed after the time limit: ${[...new Set(killed)].join(", ")}`);
  const left = [], unknown = [];
  if (processes) {
    const names = [...new Set(processes.active.map((p) => p.name))];
    if (names.length > 0) left.push(`Still running: ${names.map((name) => `${name} (PID ${processes.active.filter((p) => p.name === name).map((p) => p.pid).join(", ")})`).join(", ")}. Run pnpm dev:stop.`);
    for (const { name, pid } of processes.unproven) left.push(`A process that may belong to ${name} (PID ${pid}) could not be proven to be ours and was left alone. Look at it yourself.`);
  } else unknown.push("The processes of this computer could not be listed.");
  if (containers) {
    if (containers.own.length > 0) left.push(`Containers still running: ${containers.own.join(", ")}. Run pnpm dev:stop.`);
    if (containers.other.length > 0) left.push(`Containers that do not belong to the saved state were left alone: ${containers.other.join(", ")}. Run pnpm dev:doctor.`);
  } else if (existed) unknown.push("Docker does not answer, so whether PostgreSQL and Mailpit run is unknown.");
  const state = left.length > 0 ? "incomplete" : unknown.length > 0 ? "unknown" : "stopped";
  const title = { stopped: "Stopped.", incomplete: "Not everything is stopped.", unknown: "It is not known whether everything is stopped." }[state];
  return { state, code: state !== "stopped" || failed || killed.length > 0 ? 1 : 0, lines: [...lines, `${title} Your data stays.`, ...left.map((l) => `  ${l}`), ...unknown.map((l) => `  ${l}`)] };
}
