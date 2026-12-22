// At most one start or stop acts at a time. A run holds the lock while its supervisor or its process host lives.
import { join } from "node:path";
import { latestRun, lockNumbers, readJson, runDirectory } from "./runs.mjs";
import { createExclusively, makeDirectory, removeDisposable, replaceFile } from "./write.mjs";

const HISTORY = 5; // folders of ended runs that keep their logs

/**
 * Takes the next lock number, or returns the run that is in the way. The number is created with its full content, and the holder
 * is whoever has the highest number afterwards; released numbers stay, so a slow starter cannot take an old one.
 */
export async function acquireLock({ places, table, checkout, uid }) {
  for (;;) {
    const current = await table();
    const self = current?.get(process.pid);
    const latest = latestRun(places, current);
    if (!self) return { busy: { ...latest, state: "unknown" } };
    if (["running", "host", "unknown"].includes(latest.state)) return { busy: latest };
    const number = latest.number + 1, path = join(places.run, `lock.${number}`);
    if (!createExclusively(path, JSON.stringify({ run: number, supervisor: self, checkout, released: false }))) continue;
    if (lockNumbers(places)[0] !== number) { removeDisposable(path, places.run); continue; }
    const directory = runDirectory(places, number);
    makeDirectory(directory);
    for (const old of lockNumbers(places).filter((n) => n < number)) removeDisposable(join(places.run, `lock.${old}`), places.run);
    removeDisposable(runDirectory(places, number - HISTORY), places.run);
    return { number, directory, uid, previous: latest.state === "dead" ? latest : null };
  }
}

export function releaseLock(places, number) {
  const path = join(places.run, `lock.${number}`), lock = readJson(path);
  replaceFile(path, JSON.stringify({ ...lock, released: true }));
}
