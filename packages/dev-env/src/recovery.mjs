// Ends what a crashed run left behind, by the signal rule: only processes that are provably the recorded ones.
import { groupMembers, isAlive } from "./identity.mjs";
import { signalApplication } from "./signal.mjs";

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/**
 * Returns { stopped, killed, left, foreign }. `left`: members of a recorded group whose leader is gone and that are not recorded; they
 * may be ours, so they are reported and block. `foreign`: ids that now belong to another program (for example after a restart of the
 * computer); a group id is not reused while a member lives, so nothing of ours is there.
 */
export async function recoverRun({ children }, { table, uid, limit }) {
  const names = Object.keys(children), stopped = [], killed = [];
  const ours = ({ leader, members }, now) => (isAlive(leader, now) && now.get(leader.pid).pgid === leader.pid ? groupMembers(leader.pid, now) : members.filter((m) => isAlive(m, now)));
  let now = await table();
  if (!now) return { stopped, killed, foreign: [], left: names.map((name) => ({ name, pid: children[name].leader.pid })) };
  const foreign = names.filter((name) => now.has(children[name].leader.pid) && !isAlive(children[name].leader, now)).map((name) => ({ name, pid: children[name].leader.pid }));
  for (const name of names) if (signalApplication(children[name], now, "SIGTERM")) stopped.push(name);
  // Members started after the last refresh are only provable through their leader: keep them once they were proven.
  const proven = new Map(names.map((name) => [name, { leader: children[name].leader, members: ours(children[name], now) }]));
  for (const end = Date.now() + limit; Date.now() < end; await sleep(100)) {
    now = await table();
    if (now && ![...proven.values()].some((app) => app.members.some((m) => isAlive(m, now)))) break;
  }
  now = await table() ?? now;
  for (const [name, app] of proven) if (app.members.some((m) => isAlive(m, now)) && signalApplication(app, now, "SIGKILL")) killed.push(name);
  if (killed.length > 0) await sleep(300);
  now = await table() ?? now;
  const left = names.filter((name) => !now.has(children[name].leader.pid) || isAlive(children[name].leader, now))
    .flatMap((name) => groupMembers(children[name].leader.pid, now).filter((p) => p.uid === uid).map((p) => ({ name, pid: p.pid })));
  return { stopped, killed, left, foreign };
}

/** Recovers every crashed run. A run is settled only when nothing of it is left; otherwise the next command looks at it again. */
export async function recoverAll(runs, options, settle) {
  const all = { stopped: [], killed: [], left: [], foreign: [] };
  for (const run of runs) {
    const result = await recoverRun(run, options);
    for (const key of Object.keys(all)) all[key].push(...result[key]);
    if (result.left.length === 0) settle(run);
  }
  return all;
}
