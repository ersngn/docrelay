// At most one start or stop acts at a time. A run holds the lock while its supervisor or its process host lives.
import { join } from "node:path";
import { crashedRuns, latestRun, lockNumbers, readJson, runDirectory, runNumbers } from "./runs.mjs";
import { createExclusively, makeDirectory, removeDisposable, replaceFile } from "./write.mjs";

const HISTORY = 5; // folders of ended runs that keep their logs

/**
 * Takes the next lock number, or returns the run that is in the way. The number is created with its full content, and the holder
 * is whoever has the highest number afterwards; released numbers stay, so a slow starter cannot take an old one.
 * `previous` lists every crashed run that nobody has dealt with yet; each keeps its lock file until settleRun.
 */
export async function acquireLock({ places, table, checkout, kind = "start" }) {
  for (;;) {
    const current = await table();
    const self = current?.get(process.pid);
    const latest = latestRun(places, current);
    if (!self) return { busy: { ...latest, state: "unknown" } };
    if (["running", "host", "unknown"].includes(latest.state)) return { busy: latest };
    const number = latest.number + 1, path = join(places.run, `lock.${number}`);
    if (!createExclusively(path, JSON.stringify({ run: number, kind, supervisor: self, checkout, released: false }))) continue;
    if (lockNumbers(places)[0] !== number) { removeDisposable(path, places.run); continue; }
    const directory = runDirectory(places, number), previous = crashedRuns(places, current).filter((run) => run.number < number), kept = new Set(previous.map((run) => run.number));
    makeDirectory(directory);
    for (const old of lockNumbers(places)) if (old < number && !kept.has(old)) removeDisposable(join(places.run, `lock.${old}`), places.run);
    for (const old of runNumbers(places)) if (old <= number - HISTORY && !kept.has(old)) removeDisposable(runDirectory(places, old), places.run);
    return { number, directory, previous };
  }
}

export function releaseLock(places, number) {
  const path = join(places.run, `lock.${number}`), lock = readJson(path);
  replaceFile(path, JSON.stringify({ ...lock, released: true }));
}

/** A crashed run is dealt with: nothing of it runs any more. Removes its secret files, then its lock file; its logs stay. */
export function settleRun(places, run) {
  removeDisposable(join(run.directory, "config"), places.run);
  removeDisposable(join(places.run, `lock.${run.number}`), places.run);
}
