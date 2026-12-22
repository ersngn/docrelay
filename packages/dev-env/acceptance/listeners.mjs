// Which of the given ports accept connections from outside loopback, as seen by this computer itself.
import { execFileSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { parseProcNet } from "../src/ports.mjs";

export function exposedListeners(ports) {
  if (process.platform === "linux") return ports.filter((port) => ["tcp", "tcp6"].flatMap((f) => parseProcNet(readFileSync(`/proc/net/${f}`, "utf8"), port)).some((s) => !s.loopback));
  return ports.filter((port) => {
    let out = "";
    try { out = execFileSync("lsof", ["-nP", `-iTCP:${port}`, "-sTCP:LISTEN", "-Fn"], { encoding: "utf8" }); } catch { return false; }
    return [...out.matchAll(/^n(.+):\d+$/gm)].some(([, address]) => !["127.0.0.1", "[::1]"].includes(address));
  });
}
