// The shared state of a test world: one file per field, each replaced in one step. The test and the stand-in Docker change different
// fields at the same moment. With one common file, "read, change, write back" let the slower writer bring back old values of the other.
// There is no lock on purpose: these tests kill processes, and a killed holder would block everybody else for good.
import { existsSync, mkdirSync, readdirSync, readFileSync, renameSync, writeFileSync } from "node:fs";
import { join } from "node:path";

const folder = (dir) => join(dir, "world");
const HOLD = "hold";
export const createWorldFolder = (dir) => mkdirSync(folder(dir));

/**
 * `hold` releases a waiting step. It is written last and read first, even before the other fields are listed: who sees the release also sees
 * every other field of the same change. A killed writer may leave a temporary file; it does not end in ".json" and is ignored.
 */
export function readWorld(dir) {
  const read = (name) => JSON.parse(readFileSync(join(folder(dir), `${name}.json`), "utf8")).value, first = existsSync(join(folder(dir), `${HOLD}.json`)) ? { [HOLD]: read(HOLD) } : {};
  const names = readdirSync(folder(dir)).filter((name) => name.endsWith(".json")).map((name) => name.slice(0, -5)).filter((name) => name !== HOLD);
  return { ...first, ...Object.fromEntries(names.map((name) => [name, read(name)])) };
}

let count = 0;
/** Writes only the given fields, each in one step and in their order. Apart from `hold`, several fields do not arrive together. */
export function writeWorld(dir, change) {
  for (const [name, value] of Object.entries(change).sort(([a], [b]) => (a === HOLD) - (b === HOLD))) {
    const next = join(folder(dir), `${name}.${process.pid}.${count++}`);
    writeFileSync(next, JSON.stringify({ value }));
    renameSync(next, join(folder(dir), `${name}.json`));
  }
}

/** Edits a copy and writes only the fields that the edit really changed. Writers of the SAME field still race: no test may depend on such an overlap. */
export function editWorld(dir, edit) {
  const before = readWorld(dir), after = structuredClone(before);
  edit(after);
  writeWorld(dir, Object.fromEntries(Object.entries(after).filter(([name, value]) => JSON.stringify(value) !== JSON.stringify(before[name]))));
}
