// At most one start or stop acts at a time. A run holds the lock while its supervisor or its process host lives.
import { join } from "node:path";
import { allRuns, describeRun, latestRun, lockNumbers, runDirectory, runNumbers } from "./runs.mjs";
import { createExclusively, makeDirectory, removeDisposable, replaceFile } from "./write.mjs";

const HISTORY = 5; // folders of ended runs that keep their logs

/**
 * Takes the next lock number, or returns the run that is in the way. The number is created with its full content, and the holder
 * is whoever has the highest number afterwards; released numbers stay, so a slow starter cannot take an old one.
 * `previous` lists every run that is not closed yet; each keeps its record until settleRun.
 */
export async function acquireLock({ places, table, checkout, kind = "start" }) {
  for (;;) {
    const current = await table();
    const self = current?.get(process.pid);
    const latest = latestRun(places, current);
    if (!self) return { busy: { ...latest, state: "unknown" } };
    if (["running", "host", "unknown"].includes(latest.state)) return { busy: latest };
    const number = latest.number + 1, path = join(places.run, `lock.${number}`), before = allRuns(places, current);
    const reference = before.map((v) => v.lock?.docker ?? v.lock?.reference).find(Boolean) ?? null;
    const record = { run: number, kind, supervisor: self, checkout, docker: null, processes: false, reference, released: false };
    if (!createExclusively(path, JSON.stringify(record))) continue;
    if (lockNumbers(places)[0] !== number) { removeDisposable(path, places.run); continue; }
    const directory = runDirectory(places, number), previous = allRuns(places, current).filter((run) => run.number < number && run.state !== "released"), kept = new Set(previous.map((run) => run.number));
    try { makeDirectory(directory); } catch (error) { removeDisposable(path, places.run); throw error; } // for example a full disk: leave no half-taken lock
    for (const old of lockNumbers(places)) if (old < number && !kept.has(old)) removeDisposable(join(places.run, `lock.${old}`), places.run);
    for (const old of runNumbers(places)) if (old <= number - HISTORY && !kept.has(old)) removeDisposable(runDirectory(places, old), places.run);
    return { number, directory, previous, record };
  }
}

/** Changes the own record in one atomic step. Returns the new record. */
export function updateRecord(places, record, change) {
  const next = { ...record, ...change };
  replaceFile(join(places.run, `lock.${record.run}`), JSON.stringify(next));
  return next;
}

/** Closes the own record. Its reference to Docker stays for later commands. */
export function releaseLock(places, number, change = {}) {
  const { lock } = describeRun(places, number, null);
  if (!lock) throw new Error("The own record is damaged.");
  updateRecord(places, lock, { ...change, released: true });
}

/** An open run is dealt with: nothing of it runs any more. Removes its secret files, then its record; its logs stay. */
export function settleRun(places, run) {
  removeDisposable(join(run.directory, "config"), places.run);
  removeDisposable(join(places.run, `lock.${run.number}`), places.run);
}
