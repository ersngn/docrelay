// Who a process is: id, group, user and start time. An id alone can be reused by a foreign process.
import { lstatSync, readdirSync, readFileSync } from "node:fs";
import { PROCESS_COLUMNS } from "./run.mjs";

function linuxTable() {
  const boot = readFileSync("/proc/sys/kernel/random/boot_id", "utf8").trim(); // start ticks repeat after a restart
  const table = new Map();
  for (const name of readdirSync("/proc")) {
    if (!/^\d+$/.test(name)) continue;
    try {
      const stat = readFileSync(`/proc/${name}/stat`, "utf8");
      const field = stat.slice(stat.lastIndexOf(")") + 2).split(" "); // from field 3 (state) on
      if (field[0] === "Z" || field[0] === "X") continue;
      table.set(Number(name), { pid: Number(name), pgid: Number(field[2]), uid: lstatSync(`/proc/${name}`).uid, start: `${boot}:${field[19]}` });
    } catch { /* ended meanwhile */ }
  }
  return table;
}

/** All processes by id, without ended ones; null when the system cannot tell. */
export async function processTable({ platform, run }) {
  try {
    if (platform === "linux") return linuxTable();
    const reply = await run("ps", ["-axo", PROCESS_COLUMNS], { env: { LC_ALL: "C", TZ: "UTC" } });
    if (!reply.ok) return null;
    const table = new Map();
    for (const line of reply.stdout.split("\n")) {
      const [, pid, pgid, uid, state, start] = /^\s*(\d+)\s+(\d+)\s+(\d+)\s+(\S+)\s+(.+?)\s*$/.exec(line) ?? [];
      if (pid && !state.startsWith("Z")) table.set(Number(pid), { pid: Number(pid), pgid: Number(pgid), uid: Number(uid), start: start.replace(/\s+/g, " ") });
    }
    return table.size > 0 ? table : null;
  } catch { return null; }
}

/** Whether the recorded process still runs: same id, start time and user. */
export const isAlive = (recorded, table) => {
  const now = recorded && table.get(recorded.pid);
  return Boolean(now && now.start === recorded.start && now.uid === recorded.uid);
};

export const groupMembers = (pgid, table) => [...table.values()].filter((p) => p.pgid === pgid);

/**
 * The living processes of a recorded application that are provably ours: its whole group, but only while the leader is still that process,
 * because later the number can belong to a foreign group; and every recorded member that still matches, wherever it moved.
 */
export function provenMembers({ leader, members }, table) {
  const group = isAlive(leader, table) && table.get(leader.pid).pgid === leader.pid ? groupMembers(leader.pid, table) : [];
  return [...group, ...members.filter((m) => isAlive(m, table) && !group.some((p) => p.pid === m.pid))];
}
