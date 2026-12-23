// Saved state against the database volume (owner decision: fail safely, never regenerate or reset anything). Reads only.
//
//   ~/.docrelay/dev/default/      0700
//     manifest.json               { schemaVersion: 2, instance, instanceId, phase: "initializing" | "ready", volume, bootstrapSha256,
//                                   keyFiles: { "api-keys": [names], "outbound-keys": [names], "notification-keys": [names] } }; holds no secret
//     secrets.json                0600, one source of all generated secrets
//     api-keys/, outbound-keys/, notification-keys/   0700, ASP.NET Core Data Protection rings
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { DEFAULT, GUIDE, locations } from "./settings.mjs";
import { pass, warn, fail } from "./report.mjs";
import { directoryProblem, lookAt } from "./safety.mjs";

const LABEL = "Saved local state";
export const KEY_DIRECTORIES = ["api-keys", "outbound-keys", "notification-keys"];
/** Directories that environments from before them do not have (notification-keys: N01). Such a state stays valid; the next start creates them. */
const ADDED_LATER = ["notification-keys"];
/** The key directories this state has never had: neither recorded nor needed yet. */
export const newKeyDirectories = (manifest) => ADDED_LATER.filter((dir) => manifest.keyFiles[dir] === undefined);
const NAME = /^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/;
const UUID = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/;

export function readManifest(state, instance) {
  const path = join(state, "manifest.json"), info = lookAt(path);
  if (!info?.isFile() || info.size > 1 << 20) return null;
  let m;
  try { m = JSON.parse(readFileSync(path, "utf8")); } catch { return null; }
  const recorded = (names) => Array.isArray(names) && names.every((n) => typeof n === "string" && NAME.test(n));
  const keysOk = KEY_DIRECTORIES.every((dir) => recorded(m?.keyFiles?.[dir]) || (ADDED_LATER.includes(dir) && m?.keyFiles?.[dir] === undefined));
  const ok = m?.schemaVersion === 2 && m.instance === instance.name && UUID.test(m.instanceId) && ["initializing", "ready"].includes(m.phase)
    && m.volume === instance.volume && keysOk && (m.bootstrapSha256 === null || /^[0-9a-f]{64}$/.test(m.bootstrapSha256))
    && (m.phase === "initializing" || m.keyFiles["api-keys"].length > 0);
  return ok ? m : null;
}

const usable = (path) => { const info = lookAt(path); return Boolean(info?.isFile() && info.size > 0); };

/** Usable key files on disk, by directory; a directory that was added later and is not there yet is left out. Hidden files (editors, Finder) do not count. */
export const findKeyFiles = (state) => Object.fromEntries(KEY_DIRECTORIES.filter((dir) => !ADDED_LATER.includes(dir) || lookAt(join(state, dir))).map((dir) => [dir,
  readdirSync(join(state, dir)).filter((name) => NAME.test(name) && usable(join(state, dir, name))).sort()]));

function contentProblem(state, manifest, uid) {
  if (!manifest) return "its manifest is missing or invalid";
  const isPrivate = (info) => (info.mode & 0o077) === 0 && (uid === undefined || info.uid === uid);
  const secrets = lookAt(join(state, "secrets.json"));
  if (!secrets?.isFile() || secrets.size === 0) return '"secrets.json" is missing, empty or not a regular file';
  if (!isPrivate(secrets)) return '"secrets.json" is accessible to other users';
  for (const dir of KEY_DIRECTORIES) {
    const info = lookAt(join(state, dir));
    if (!info && newKeyDirectories(manifest).includes(dir)) continue;
    if (!info?.isDirectory()) return `"${dir}" is missing or not a directory`;
    if (!isPrivate(info)) return `"${dir}" is accessible to other users`;
    if (manifest.keyFiles[dir]?.some((name) => !usable(join(state, dir, name)))) return `a recorded key file in "${dir}" is missing or empty`;
  }
  return null;
}

/**
 * @param volume { state: "absent" } | { state: "present", instanceId } | { state: "unknown" }
 * @returns { kind: "first"|"resume"|"existing"|"stop", environment, result, manifest }
 */
export function checkState({ home, volume, uid, instance = DEFAULT }) {
  const places = locations(home, instance);
  const recover = `Do not delete anything. First check that Docker uses the same context as before ("docker context ls"). Then see "Recovery" in ${GUIDE}.`;
  const answer = (kind, environment, result, manifest = null) => ({ kind, environment, result, manifest });
  const damaged = (detail, fix = recover) => answer("stop", "damaged", fail(LABEL, detail, fix));
  const undecided = (detail) => answer("stop", "unknown", { ...warn(LABEL, detail, "Resolve the Docker findings, then try again."), blocksStart: true });
  try {
    const unsafe = directoryProblem(places, { home, uid });
    if (unsafe) return damaged(`unsafe: ${unsafe[0]}`, unsafe[1]);
    if (!lookAt(places.state) || readdirSync(places.state).every((name) => name === ".DS_Store")) {
      if (volume.state === "absent") return answer("first", "first-time setup", pass(LABEL, "none, and no database volume: ready for a first-time setup"));
      if (volume.state === "present") return damaged("a database volume exists, but its saved secrets are missing");
      return undecided("none; whether a database volume exists is unknown");
    }
    const manifest = readManifest(places.state, instance);
    const problem = contentProblem(places.state, manifest, uid);
    if (problem) return damaged(`incomplete or unsafe: ${problem}`);
    if (volume.state === "unknown") return undecided("complete, but the database volume could not be compared");
    if (volume.state === "present" && volume.instanceId !== manifest.instanceId) return damaged("the database volume is not the one these secrets were saved for");
    if (manifest.phase === "initializing") {
      return answer("resume", "interrupted setup", warn(LABEL, "a first-time setup was interrupted and can resume with its saved secrets", "Keep the state directory as it is; the next pnpm dev resumes the setup."), manifest);
    }
    if (volume.state === "absent") return damaged("saved secrets exist, but their database volume is missing");
    return answer("existing", "existing", pass(LABEL, "complete and matching the database volume"), manifest);
  } catch {
    return damaged("the state directory cannot be read");
  }
}
