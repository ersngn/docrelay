import net from "node:net";
import { readdirSync, readFileSync, readlinkSync } from "node:fs";
import { DEFAULT, reservedPorts } from "./settings.mjs";
import { pass, fail } from "./report.mjs";

const answers = (port, host) => new Promise((resolve) => {
  const socket = net.connect({ port, host });
  const finish = (value) => { socket.destroy(); resolve(value); };
  socket.setTimeout(1_000, () => finish(true)); // something swallows loopback traffic on this port
  socket.once("connect", () => finish(true));
  socket.once("error", () => finish(false));
});

const bindable = (port, host) => new Promise((resolve) => {
  const server = net.createServer();
  server.once("error", (error) => resolve(["EADDRNOTAVAIL", "EAFNOSUPPORT"].includes(error.code))); // no IPv6: nothing to block
  server.listen({ port, host, exclusive: true }, () => server.close(() => resolve(true)));
});

/**
 * "busy" or "free". Connecting finds listeners on all addresses, which macOS lets another socket bind beside; the short
 * bind (released at once, no data accepted) finds ports that are taken without answering.
 */
export async function probePort(port, hosts) {
  for (const host of hosts) if (await answers(port, host) || !(await bindable(port, host))) return "busy";
  return "free";
}

/** Listening sockets as { inode, loopback } from Linux's /proc/net/tcp or tcp6 text. */
export function parseProcNet(text, port) {
  return text.split("\n").slice(1).map((line) => line.trim().split(/\s+/)).flatMap((f) => {
    const [address, hex] = (f[1] ?? "").split(":");
    return f[3] === "0A" && parseInt(hex, 16) === port ? [{ inode: f[9], loopback: address === "0100007F" || address === "00000000000000000000000001000000" }] : [];
  });
}

/** Ids of the processes that listen on a port. On Linux only `candidates` are examined; without an answer the list is empty. */
export async function listeners(port, { run, platform, candidates = [] }) {
  if (platform === "linux") {
    const inodes = new Set(["tcp", "tcp6"].flatMap((name) => { try { return parseProcNet(readFileSync(`/proc/net/${name}`, "utf8"), port); } catch { return []; } }).map((s) => `socket:[${s.inode}]`));
    const own = [...candidates].filter((pid) => { try { return readdirSync(`/proc/${pid}/fd`).some((fd) => { try { return inodes.has(readlinkSync(`/proc/${pid}/fd/${fd}`)); } catch { return false; } }); } catch { return false; } });
    if (own.length > 0) return own.map((pid) => ({ pid, name: null }));
  }
  const reply = await run("lsof", ["-nP", `-iTCP:${port}`, "-sTCP:LISTEN", "-Fpc"]);
  return [...reply.stdout.matchAll(/^p(\d+)\nc(.+)$/gm)].map(([, pid, name]) => ({ pid: Number(pid), name }));
}

/** @param own ids of the processes that provably belong to the running environment */
export async function checkPorts({ probe, publishers, run, platform, own = new Set(), instance = DEFAULT }) {
  const free = [], ours = [], results = [];
  for (const { port, service, hosts } of reservedPorts(instance)) {
    const container = publishers.get(port);
    if (await probe(port, hosts) === "free") { free.push(port); continue; }
    if (container?.own) { ours.push(port); continue; }
    const holders = container ? [] : await listeners(port, { run, platform, candidates: own });
    if (holders.length > 0 && holders.every(({ pid }) => own.has(pid))) { ours.push(port); continue; }
    const foreign = holders.find(({ pid }) => !own.has(pid));
    const holder = container ? `container ${container.name}` : foreign?.name ? `process "${foreign.name}" (PID ${foreign.pid})` : "an unidentified process";
    results.push(fail(`Port ${port}`, `${port} (${service}) is in use by ${holder}`,
      "Decide whether it is still needed and stop it yourself. Nothing here ever stops a process of yours."));
  }
  if (ours.length > 0) results.unshift(pass("Ports", `in use by this environment: ${ours.join(", ")}`));
  if (free.length > 0) results.unshift(pass("Ports", `free: ${free.join(", ")}`));
  return results;
}
