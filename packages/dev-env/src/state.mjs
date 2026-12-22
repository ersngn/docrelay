// Saved local state against the database volume (owner decision: fail safely, never regenerate or reset anything).
//
// DEVX-01-T02 creates the state and may refine this layout in its approved design:
//   ~/.docrelay/dev/default/            0700
//     manifest.json                     { schemaVersion: 1, instance, phase: "initializing" | "ready",
//                                         volume: null | { name, createdAt }, entries: [file or directory names] }
//     <entries>                         0600 files or 0700 directories
// The manifest holds no secret. The Doctor reads only the manifest; of every entry it looks at metadata alone.
import { lstatSync, readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { DOCS, STATE_DIRECTORY, VOLUME } from "./settings.mjs";
import { pass, warn, fail } from "./report.mjs";

const LABEL = "Saved local state";
const RECOVER = `Do not delete anything. First check that Docker uses the same context as before ("docker context ls"). Then restore ~/${STATE_DIRECTORY} from your backup, or see "Doctor" in ${DOCS}.`;

const RESTRICT = 'Do not delete anything. Take access away from other users with "chmod go-rwx" on the path named above.';

const stat = (path) => { try { return lstatSync(path); } catch (error) { if (error.code === "ENOENT") return null; throw error; } };

function readManifest(dir) {
  const path = join(dir, "manifest.json");
  const info = stat(path);
  if (!info?.isFile() || info.size > 65_536) return null;
  let m;
  try { m = JSON.parse(readFileSync(path, "utf8")); } catch { return null; }
  const volumeOk = m?.volume === null ? m.phase === "initializing"
    : m?.volume?.name === VOLUME && !Number.isNaN(Date.parse(m.volume.createdAt));
  const entriesOk = Array.isArray(m?.entries) && m.entries.length > 0
    && m.entries.every((name) => typeof name === "string" && /^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$/.test(name));
  return m?.schemaVersion === 1 && ["initializing", "ready"].includes(m.phase) && volumeOk && entriesOk ? m : null;
}

/** The first problem as [detail, fix], or null. Names come from the validated manifest only. */
function findProblem(dir, manifest, uid) {
  const isPrivate = (info) => (info.mode & 0o077) === 0 && (uid === undefined || info.uid === uid);
  for (const [parent, name] of [[join(dir, "../.."), "~/.docrelay"], [join(dir, ".."), "~/.docrelay/dev"]]) {
    const info = lstatSync(parent);
    if (info.isSymbolicLink()) return [`${name} is a link`, "Do not delete anything. Use a real directory in its place, with the same content."];
    if (info.mode & 0o022) return [`${name} can be changed by other users`, RESTRICT];
  }
  if (!isPrivate(lstatSync(dir))) return [`~/${STATE_DIRECTORY} is accessible to other users`, RESTRICT];
  if (!manifest) return ["its manifest is missing or invalid", RECOVER];
  for (const name of manifest.entries) {
    const path = join(dir, name);
    const info = stat(path);
    const usable = info?.isFile() ? info.size > 0 : info?.isDirectory() && isPrivate(info)
      && readdirSync(path).some((child) => { if (child.startsWith(".")) return false; const c = stat(join(path, child)); return c?.isFile() && c.size > 0; });
    if (info && !info.isSymbolicLink() && !isPrivate(info)) return [`~/${STATE_DIRECTORY}/${name} is accessible to other users`, RESTRICT];
    if (!usable) return [`"${name}" is missing, empty or not a regular file or directory`, RECOVER];
  }
  return null;
}

export function checkState({ home, volume, uid }) {
  const damaged = (detail, fix = RECOVER) => ({ environment: "damaged", result: fail(LABEL, detail, fix) });
  const undecided = (detail) => ({ environment: "unknown", result: warn(LABEL, detail, "Resolve the Docker findings, then run the Doctor again.") });
  const dir = join(home, STATE_DIRECTORY);
  try {
    const info = stat(dir);
    if (info && !info.isDirectory()) return damaged("the state path is not a directory");
    if (!info || readdirSync(dir).every((name) => name === ".DS_Store")) {
      if (volume.state === "absent") return { environment: "first-time setup", result: pass(LABEL, "none, and no database volume: ready for a first-time setup") };
      if (volume.state === "present") return damaged("a database volume exists, but its saved secrets are missing");
      return undecided("none; whether a database volume exists is unknown");
    }
    const manifest = readManifest(dir);
    const problem = findProblem(dir, manifest, uid);
    if (problem) return damaged(`incomplete or unsafe: ${problem[0]}`, problem[1]);

    const recorded = manifest.volume;
    if (volume.state === "unknown" || (volume.state === "present" && !volume.createdAt)) return undecided("complete, but the database volume could not be compared");
    if (volume.state === "absent" && recorded) return damaged("saved secrets exist, but their database volume is missing");
    if (volume.state === "present" && (!recorded || Date.parse(volume.createdAt) !== Date.parse(recorded.createdAt))) {
      return damaged("the database volume is not the one these secrets were saved for");
    }
    if (manifest.phase === "initializing") {
      return { environment: "interrupted setup", result: warn(LABEL, "a first-time setup was interrupted and can resume with its saved secrets", "Keep the state directory as it is; the next start resumes the setup.") };
    }
    return { environment: "existing", result: pass(LABEL, "complete and matching the database volume") };
  } catch {
    return damaged("the state directory cannot be read");
  }
}
