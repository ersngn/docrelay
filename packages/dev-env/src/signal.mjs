// The only module that signals processes.
import { groupMembers, isAlive } from "./identity.mjs";

const send = (target, signal) => { try { process.kill(target, signal); return true; } catch { return false; } };

/** A direct, not yet reaped child of this process that leads its own group: the id cannot have been reused. */
export const signalOwnChild = (child, signal) => child.exitCode === null && child.signalCode === null && child.pid > 1 && send(-child.pid, signal);

/**
 * What is left of a direct child's group right after the child ended. A group id is not reused while a member lives; a process
 * with that id would be a new leader, and then nothing is signalled.
 */
export function signalOrphans(pgid, table, uid, signal) {
  const members = pgid > 1 && !table.has(pgid) ? groupMembers(pgid, table).filter((p) => p.uid === uid) : [];
  return members.length > 0 && send(-pgid, signal);
}

/** One recorded process, only if it is still exactly that process. */
export const signalRecorded = (recorded, table, signal) => recorded.pid > 1 && isAlive(recorded, table) && send(recorded.pid, signal);

/**
 * A recorded application after a crash. If its leader is proven, the whole group is ours, including members started after the
 * last refresh; recorded members elsewhere, or without a proven leader, are signalled one by one if they still match. Returns whether
 * anything was signalled.
 */
export function signalApplication({ leader, members }, table, signal) {
  const proven = leader.pid > 1 && isAlive(leader, table) && table.get(leader.pid).pgid === leader.pid, group = proven && send(-leader.pid, signal);
  return members.filter((m) => !proven || table.get(m.pid)?.pgid !== leader.pid).map((m) => signalRecorded(m, table, signal)).some(Boolean) || group;
}
