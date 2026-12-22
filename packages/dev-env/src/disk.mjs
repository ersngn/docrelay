// Free disk space. A full disk does not only stop this environment: it can crash Docker's virtual machine and every container in it.
import { statfsSync } from "node:fs";
import { fail, pass, warn } from "./report.mjs";

const GB = 1e9;
export const BLOCK_BELOW = 3 * GB, WARN_BELOW = 10 * GB;

export function checkDisk(path, free = freeBytes(path)) {
  if (free === null) return warn("Disk space", "could not be determined", "Check it yourself; about 10 GB should be free.");
  const shown = `${(free / GB).toFixed(1)} GB free`;
  if (free < BLOCK_BELOW) return fail("Disk space", `only ${shown}`, "Free some space first. A full disk can crash Docker and all its containers.");
  return free < WARN_BELOW ? warn("Disk space", `only ${shown}`, "Free some space soon. A full disk can crash Docker and all its containers.") : pass("Disk space", shown);
}

export function freeBytes(path) { try { const s = statfsSync(path); return s.bavail * s.bsize; } catch { return null; } }
