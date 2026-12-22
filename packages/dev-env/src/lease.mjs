// Whether the HTTPS edge may forward right now: a time in a file of the run's folder, renewed by the supervisor after each successful
// proof. A missing, unreadable, old or impossible value means no: also when the supervisor hangs or is gone, or the clock was set back.
import { readFileSync } from "node:fs";
import { LEASE } from "./settings.mjs";

export function isForwardingAllowed(path) {
  try { const left = Number(readFileSync(path, "utf8")) - Date.now(); return left > 0 && left <= LEASE; } catch { return false; }
}
