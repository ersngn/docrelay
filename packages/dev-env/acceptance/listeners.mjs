// Which listeners accept connections from outside loopback, as seen by this computer itself. No evidence counts as a finding.
import { execFileSync } from "node:child_process";
import { readdirSync, readFileSync, readlinkSync } from "node:fs";

const LOOPBACK = new Set(["127.0.0.1", "[::1]", "0100007F", "00000000000000000000000001000000"]);

/** All listening sockets as { pid, port, loopback }. Throws when the system does not answer. */
function listeningSockets() {
  if (process.platform === "linux") {
    const owner = new Map();
    for (const pid of readdirSync("/proc").filter((n) => /^\d+$/.test(n))) try { for (const fd of readdirSync(`/proc/${pid}/fd`)) try { owner.set(readlinkSync(`/proc/${pid}/fd/${fd}`), Number(pid)); } catch { /* closed */ } } catch { /* not ours */ }
    return ["tcp", "tcp6"].flatMap((name) => readFileSync(`/proc/net/${name}`, "utf8").split("\n").slice(1).map((l) => l.trim().split(/\s+/)).filter((f) => f[3] === "0A")
      .map((f) => { const [address, port] = f[1].split(":"); return { pid: owner.get(`socket:[${f[9]}]`) ?? 0, port: parseInt(port, 16), loopback: LOOPBACK.has(address) }; }));
  }
  const sockets = [];
  let pid = 0;
  for (const line of execFileSync("lsof", ["-nP", "-iTCP", "-sTCP:LISTEN", "-Fpn"], { encoding: "utf8", stdio: ["ignore", "pipe", "ignore"] }).split("\n")) {
    if (line[0] === "p") pid = Number(line.slice(1));
    const [, address, port] = /^n(.+):(\d+)$/.exec(line) ?? [];
    if (port) sockets.push({ pid, port: Number(port), loopback: LOOPBACK.has(address) });
  }
  return sockets;
}

/** Findings for the expected ports (each needs a listener) and for every socket of the given processes. */
export function exposedListeners(ports, pids) {
  const sockets = listeningSockets(), own = new Set(pids), findings = [];
  for (const port of ports) {
    const found = sockets.filter((s) => s.port === port);
    if (found.length === 0) findings.push(`port ${port}: no listener found`);
    else if (found.some((s) => !s.loopback)) findings.push(`port ${port}: exposed`);
  }
  for (const s of sockets) if (own.has(s.pid) && !s.loopback && !ports.includes(s.port)) findings.push(`process ${s.pid} listens on ${s.port}: exposed`);
  return findings;
}
