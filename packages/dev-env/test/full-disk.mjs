// A full disk without filling one: while the marker file exists, writing content and creating folders fail with ENOSPC, like on a real full
// disk. Reading, renaming and removing go on. A number in the marker file lets that many writes through first. Only for the process that calls it; as a preload (NODE_OPTIONS=--import) for the process host.
import fs from "node:fs";
import { syncBuiltinESMExports } from "node:module";

export function failWritesWhile(marker) {
  const { writeFileSync, readFileSync, mkdirSync, existsSync } = fs, refuse = () => { throw Object.assign(new Error("ENOSPC: no space left on device, write"), { code: "ENOSPC" }); };
  const full = () => { if (!existsSync(marker)) return false; const left = Number(readFileSync(marker, "utf8")); if (left > 0) writeFileSync(marker, String(left - 1)); return !(left > 0); };
  fs.writeFileSync = (target, ...rest) => (typeof target === "number" && full() ? refuse() : writeFileSync(target, ...rest)); // write.mjs writes to descriptors
  fs.mkdirSync = (...args) => (existsSync(marker) ? refuse() : mkdirSync(...args));
  syncBuiltinESMExports();
}
if (process.env.DOCRELAY_TEST_DISK_FULL) failWritesWhile(process.env.DOCRELAY_TEST_DISK_FULL);
