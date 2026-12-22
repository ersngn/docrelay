// Whether a directory is safe to keep secrets or executable output in. Never changes one it did not create.
import { lstatSync } from "node:fs";

export const lookAt = (path) => { try { return lstatSync(path); } catch (error) { if (error.code === "ENOENT") return null; throw error; } };

const shown = (path, home) => (path.startsWith(`${home}/`) ? `~${path.slice(home.length)}` : path);

/** The first problem as [detail, fix], or null. A directory that does not exist is no problem. */
export function directoryProblem(places, { home, uid }) {
  const { root, dev, state, run, build } = places;
  for (const path of [root, dev, state, run, build]) {
    const info = lookAt(path), name = shown(path, home);
    if (!info) continue;
    if (info.isSymbolicLink()) return [`${name} is a link`, "Do not delete anything. Use a real directory in its place, with the same content."];
    if (!info.isDirectory()) return [`${name} is not a directory`, "Find out what created it, then move it away."];
    if (uid !== undefined && info.uid !== uid) return [`${name} belongs to another user`, `Do not delete anything. Make yourself its owner: sudo chown "$(id -un)" ${name}`];
    if ((info.mode & 0o022) !== 0) return [`${name} can be changed by other users`, `Do not delete anything. Take access away from other users: chmod go-rwx ${name}`];
    if (path !== root && (info.mode & 0o077) !== 0) return [`${name} is accessible to other users`, `Do not delete anything. Take access away from other users: chmod go-rwx ${name}`];
  }
  return null;
}
