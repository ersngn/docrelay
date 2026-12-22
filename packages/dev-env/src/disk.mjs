// Free disk space (owner-approved amendment). A full disk does not only stop this environment: it can crash Docker's virtual machine and
// every container in it. Reads figures only; nothing is ever deleted to make room.
import { statSync, statfsSync } from "node:fs";
import { tmpdir } from "node:os";
import { fail, pass, warn } from "./report.mjs";

const GB = 1e9;
export const BLOCK_BELOW = 3 * GB, WARN_BELOW = 10 * GB;

/**
 * Where the environment, its build, temporary files and Docker write. On macOS, Docker Desktop keeps its virtual disk in the home directory by
 * default; its folder belongs to another app and is not opened. How full that virtual disk is inside is not visible here.
 */
export const diskPlaces = ({ stateHome, root, platform }) => [
  { name: "home directory", path: stateHome }, { name: "checkout", path: root }, { name: "temporary files", path: tmpdir() },
  ...(platform === "linux" ? [{ name: "Docker", path: "/var/lib/docker" }] : []),
];

export function freeBytes(path) { try { const s = statfsSync(path); return s.bavail * s.bsize; } catch { return null; } }
const deviceOf = (path) => { try { return statSync(path).dev; } catch { return null; } };

/** Judges the file system with the least space. Places on the same file system count once; unreadable ones are skipped. */
export function checkDisk(places, { free = freeBytes, device = deviceOf } = {}) {
  const seen = new Set(), found = [];
  for (const { name, path } of places) {
    const id = device(path), bytes = id === null || seen.has(id) ? null : free(path);
    if (bytes === null) continue;
    seen.add(id);
    found.push({ name, bytes });
  }
  if (found.length === 0) return warn("Disk space", "could not be determined", "Check it yourself: 10 GB should be free, and less than 3 GB is too little.");
  const least = found.sort((a, b) => a.bytes - b.bytes)[0], where = found.length > 1 ? ` (${least.name})` : "";
  const shown = `${(Math.floor(least.bytes / (GB / 10)) / 10).toFixed(1)} GB free${where}; needs 3 GB, better 10 GB`; // rounded down: never shows more than there is
  const why = "Nothing is deleted for you. A full disk can crash Docker with all its containers.";
  if (least.bytes < BLOCK_BELOW) return fail("Disk space", `only ${shown}`, `Free some space first. ${why}`);
  return least.bytes < WARN_BELOW ? warn("Disk space", `only ${shown}`, `Free some space soon. ${why}`) : pass("Disk space", shown);
}
