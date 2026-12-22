import { DEFAULT } from "./settings.mjs";
import { FORMATS } from "./run.mjs";
import { pass, fail } from "./report.mjs";

const rows = (reply) => reply.stdout.split("\n").filter(Boolean).map((line) => line.split("\t"));

/** Published ports as [address, port]; "0.0.0.0:80->80/tcp, 5432/tcp" gives [["0.0.0.0", 80]]. */
function published(ports) {
  return ports.split(", ").flatMap((entry) => {
    const [, address, first, last = first] = /^(.*):(\d+)(?:-(\d+))?->/.exec(entry) ?? [];
    return address === undefined ? [] : Array.from({ length: last - first + 1 }, (_, i) => [address, Number(first) + i]);
  });
}

/**
 * Checks the endpoint first and contacts an engine only when it is a local socket. All later commands are pinned to
 * that endpoint, so a context switch during the run cannot redirect them.
 * `volume.state` is "unknown" whenever Docker could not answer; it is never guessed to be absent.
 * The volume belongs to this environment only through its instance label, which checkState compares with the saved state.
 */
export async function inspectDocker({ env, run, instance = DEFAULT }) {
  const { project, volume: volumeName, network, containers: names } = instance;
  const results = [];
  const publishers = new Map();
  const services = new Map(); // our containers by name: { running, healthy, instanceId }
  let endpoint = null, engineId = null; // the engine's own id: an address can be reused by another engine
  const done = (volume = { state: "unknown" }) => ({ results, volume, publishers, services, endpoint, engineId });

  const selection = Object.fromEntries(["DOCKER_HOST", "DOCKER_CONTEXT"].filter((n) => env[n]).map((n) => [n, env[n]]));
  const context = await run("docker", ["context", "inspect", "--format", FORMATS.endpoint], { env: selection });
  if (!context.ok) {
    const missing = context.reason === "missing";
    results.push(fail("Docker context", missing ? "the docker command was not found" : "the selected Docker context cannot be read",
      missing ? "Install Docker Desktop or Docker Engine with Compose v2." : 'Check "docker context ls" and the DOCKER_CONTEXT variable.'));
    return done();
  }
  let selected;
  try { selected = JSON.parse(context.stdout); } catch { /* handled as not local */ }
  if (typeof selected !== "string" || !/^unix:\/\/\/./.test(selected)) {
    results.push(fail("Docker context", "the selected Docker endpoint is not a local socket; it was not contacted",
      "Unset DOCKER_HOST and DOCKER_CONTEXT, or select a local context with \"docker context use\"."));
    return done();
  }
  endpoint = selected;
  results.push(pass("Docker context", "local socket"));

  const docker = (...args) => run("docker", args, { env: { DOCKER_HOST: endpoint } });
  const [engine, info, compose] = await Promise.all([docker("version", "--format", FORMATS.server), docker("info", "--format", FORMATS.engine), docker("compose", "version", "--short")]);
  if (engine.ok) results.push(pass("Docker Engine", engine.stdout.trim()));
  else if (engine.reason === "denied") {
    results.push(fail("Docker Engine", "access to the Docker socket is denied", "Give your user access to Docker (on Linux, usually the docker group)."));
  } else {
    results.push(fail("Docker Engine", engine.reason === "timeout" ? "not responding" : "not running", "Start Docker Desktop or the Docker service, then run the Doctor again."));
  }
  const composeVersion = compose.stdout.trim().replace(/^v/, "");
  const major = Number(/^(\d+)\./.exec(composeVersion)?.[1] ?? 0);
  results.push(major >= 2 ? pass("Docker Compose", composeVersion)
    : fail("Docker Compose", major ? `${composeVersion} is too old` : "not available", "Install the Docker Compose v2 plugin (or later)."));
  if (!engine.ok) return done();
  try { engineId = JSON.parse(info.stdout) || null; } catch { /* handled below */ }
  if (typeof engineId !== "string") { engineId = null; results.push(fail("Docker Engine", "it does not say which engine it is", "Run the Doctor again; restart Docker if this continues.")); return done(); }

  const [containers, volumes, networks] = await Promise.all([
    docker("ps", "--all", "--no-trunc", "--format", FORMATS.containers),
    docker("volume", "ls", "--format", FORMATS.volumes),
    docker("network", "ls", "--format", FORMATS.networks),
  ]);
  if (!containers.ok || !volumes.ok || !networks.ok) {
    results.push(fail("Docker resources", "the containers, volumes or networks could not be listed", "Run the Doctor again; restart Docker if this continues."));
    return done();
  }

  const conflicts = [], exposed = [];
  for (const [name, owner, instanceId = "", ports = "", status = ""] of rows(containers)) {
    const ours = owner === project && names.includes(name) && instanceId !== "";
    if (ours) services.set(name, { instanceId, running: /^Up\b/.test(status), healthy: /\(healthy\)/.test(status) });
    else if (owner === project || name.startsWith(`${project}-`)) conflicts.push(`container ${name}`);
    for (const [address, port] of published(ports)) {
      publishers.set(port, { name, own: ours });
      if (ours && !["127.0.0.1", "[::1]", "::1"].includes(address)) exposed.push(name);
    }
  }
  const foundVolume = rows(volumes).find(([name]) => name === volumeName);
  if (foundVolume && !foundVolume[1]) conflicts.push(`volume ${volumeName}`);
  const foundNetwork = rows(networks).find(([name]) => name === network);
  if (foundNetwork && foundNetwork[1] !== project) conflicts.push(`network ${network}`);
  if (conflicts.length > 0) {
    results.push(fail("Docker resources", `not created by pnpm dev but using its names: ${conflicts.join(", ")}`,
      "Do not delete them: a volume may hold your only copy of its data. Find out what created them first."));
  } else if (exposed.length > 0) {
    results.push(fail("Docker resources", `reachable from other computers, not only from this one: ${[...new Set(exposed)].join(", ")}`,
      "Publish these containers' ports on 127.0.0.1 only."));
  } else {
    const running = [...services.values()].filter((c) => c.running).length;
    results.push(pass("Docker resources", services.size > 0 ? `${services.size} own container(s), ${running} running, no conflicts` : "no conflicts"));
  }
  return done(foundVolume ? { state: "present", instanceId: foundVolume[1] ?? "" } : { state: "absent" });
}
