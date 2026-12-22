import net from "node:net";
import { PORTS } from "./settings.mjs";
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

async function owner(port, run) {
  const reply = await run("lsof", ["-nP", `-iTCP:${port}`, "-sTCP:LISTEN", "-Fpc"]);
  const pid = /^p(\d+)$/m.exec(reply.stdout)?.[1];
  const name = /^c(.+)$/m.exec(reply.stdout)?.[1];
  return pid && name ? `process "${name}" (PID ${pid})` : "an unidentified process";
}

export async function checkPorts({ probe, publishers, run }) {
  const free = [], own = [], results = [];
  for (const { port, service, hosts } of PORTS) {
    const container = publishers.get(port);
    if (await probe(port, hosts) === "free") free.push(port);
    else if (container?.own) own.push(port);
    else {
      const holder = container ? `container ${container.name}` : await owner(port, run);
      results.push(fail(`Port ${port}`, `${port} (${service}) is in use by ${holder}`,
        "Decide whether it is still needed and stop it yourself. The Doctor never stops anything."));
    }
  }
  if (own.length > 0) results.unshift(pass("Ports", `in use by our own containers: ${own.join(", ")}`));
  if (free.length > 0) results.unshift(pass("Ports", `free: ${free.join(", ")}`));
  return results;
}
