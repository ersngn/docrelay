// The only module that writes files (besides the build output of the .NET SDK and the logs of the process host).
import { closeSync, fsyncSync, linkSync, mkdirSync, openSync, readdirSync, renameSync, rmSync, writeFileSync } from "node:fs";
import { randomBytes } from "node:crypto";
import { basename, dirname, join } from "node:path";
import { lookAt } from "./safety.mjs";

const suffix = () => randomBytes(6).toString("hex");

export function writeNew(path, content) {
  const fd = openSync(path, "wx", 0o600);
  try { writeFileSync(fd, content); fsyncSync(fd); } finally { closeSync(fd); }
}

/** Readers see the old or the new content, never a part. */
export function replaceFile(path, content) {
  const temporary = join(dirname(path), `.${basename(path)}.${suffix()}`);
  try { writeNew(temporary, content); renameSync(temporary, path); } catch (error) { rmSync(temporary, { force: true }); throw error; }
}

/** Creates `path` with its full content, or returns false because it exists. */
export function createExclusively(path, content) {
  const temporary = join(dirname(path), `.${basename(path)}.${suffix()}`);
  writeNew(temporary, content);
  try { linkSync(temporary, path); return true; } catch (error) { if (error.code === "EEXIST") return false; throw error; } finally { rmSync(temporary, { force: true }); }
}

export const makeDirectory = (path) => { if (!lookAt(path)) mkdirSync(path, { mode: 0o700 }); };

/** Removes a disposable file or folder below one of the environment's own disposable directories; refuses anything else. */
export function removeDisposable(path, disposable) {
  if (!path.startsWith(`${disposable}/`) || path.includes("/../")) throw new Error("Not a disposable path.");
  rmSync(path, { recursive: true, force: true });
}

/**
 * Creates a complete directory in one step: everything is written to a temporary sibling, which is then renamed. A crash
 * leaves either nothing or the complete directory.
 */
export function createDirectoryAtomically(path, files, directories) {
  const temporary = join(dirname(path), `.${basename(path)}.new-${suffix()}`);
  mkdirSync(temporary, { mode: 0o700 });
  for (const dir of directories) mkdirSync(join(temporary, dir), { mode: 0o700 });
  for (const [name, content] of Object.entries(files)) writeNew(join(temporary, name), content);
  renameSync(temporary, path);
}

/** An otherwise empty state directory that Finder has opened. */
export function removeFinderFile(directory) {
  if (lookAt(directory)?.isDirectory() && readdirSync(directory).join() === ".DS_Store") rmSync(join(directory, ".DS_Store"));
}

/** Temporary siblings of an interrupted createDirectoryAtomically: never used by any database. */
export function removeAbandoned(path, uid) {
  const parent = dirname(path), pattern = new RegExp(`^\\.${basename(path)}\\.new-[0-9a-f]{12}$`);
  for (const name of readdirSync(parent)) {
    const info = pattern.test(name) && lookAt(join(parent, name));
    if (info && info.isDirectory() && info.uid === uid) rmSync(join(parent, name), { recursive: true, force: true });
  }
}
