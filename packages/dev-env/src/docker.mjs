import { join } from "node:path";
import { NETWORK, PROJECT, VOLUME } from "./settings.mjs";
import { FORMATS } from "./run.mjs";
import { pass, warn, fail } from "./report.mjs";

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
 * A volume that is listed but cannot be described is "present" without `createdAt`.
 */
export async function inspectDocker({ env, run, root }) {
  const results = [];
  const publishers = new Map();
  const done = (volume = { state: "unknown" }) => ({ results, volume, publishers });

  const selection = Object.fromEntries(["DOCKER_HOST", "DOCKER_CONTEXT"].filter((n) => env[n]).map((n) => [n, env[n]]));
  const context = await run("docker", ["context", "inspect", "--format", FORMATS.endpoint], { env: selection });
  if (!context.ok) {
    const missing = context.reason === "missing";
    results.push(fail("Docker context", missing ? "the docker command was not found" : "the selected Docker context cannot be read",
      missing ? "Install Docker Desktop or Docker Engine with Compose v2." : 'Check "docker context ls" and the DOCKER_CONTEXT variable.'));
    return done();
  }
  let endpoint;
  try { endpoint = JSON.parse(context.stdout); } catch { /* handled as not local */ }
  if (typeof endpoint !== "string" || !/^unix:\/\/\/./.test(endpoint)) {
    results.push(fail("Docker context", "the selected Docker endpoint is not a local socket; it was not contacted",
      "Unset DOCKER_HOST and DOCKER_CONTEXT, or select a local context with \"docker context use\"."));
    return done();
  }
  results.push(pass("Docker context", "local socket"));

  const docker = (...args) => run("docker", args, { env: { DOCKER_HOST: endpoint } });
  const [engine, compose] = await Promise.all([docker("version", "--format", FORMATS.server), docker("compose", "version", "--short")]);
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

  const [containers, volumes, networks] = await Promise.all([
    docker("ps", "--all", "--no-trunc", "--format", FORMATS.containers),
    docker("volume", "ls", "--format", FORMATS.named),
    docker("network", "ls", "--format", FORMATS.named),
  ]);
  if (!containers.ok || !volumes.ok || !networks.ok) {
    results.push(fail("Docker resources", "the containers, volumes or networks could not be listed", "Run the Doctor again; restart Docker if this continues."));
    return done();
  }

  const conflicts = [], exposed = [];
  let own = 0, otherCheckout = false;
  for (const [name, project, configFiles, ports = ""] of rows(containers)) {
    const ours = project === PROJECT;
    if (ours) {
      own += 1;
      otherCheckout ||= !configFiles.split(",").every((file) => file.startsWith(join(root, "/")));
    } else if (name.startsWith(`${PROJECT}-`)) conflicts.push(`container ${name}`);
    for (const [address, port] of published(ports)) {
      publishers.set(port, { name, own: ours });
      if (ours && !["127.0.0.1", "[::1]", "::1"].includes(address)) exposed.push(name);
    }
  }
  for (const [list, kind, wanted] of [[volumes, "volume", VOLUME], [networks, "network", NETWORK]]) {
    const found = rows(list).find(([name]) => name === wanted);
    if (found && found[1] !== PROJECT) conflicts.push(`${kind} ${wanted}`);
  }
  const exists = rows(volumes).some(([name]) => name === VOLUME);
  const createdAt = exists ? (await docker("volume", "inspect", "--format", FORMATS.created, VOLUME)).stdout.trim() : null;
  if (conflicts.length > 0) {
    results.push(fail("Docker resources", `not created by the ${PROJECT} project but using its names: ${conflicts.join(", ")}`,
      "Do not delete them: a volume may hold your only copy of its data. Find out what created them first."));
  } else if (exposed.length > 0) {
    results.push(fail("Docker resources", `reachable from other computers, not only from this one: ${[...new Set(exposed)].join(", ")}`,
      "Publish these containers' ports on 127.0.0.1 only."));
  } else if (exists && !createdAt) {
    results.push(fail("Docker resources", "the database volume exists, but Docker could not describe it", "Run the Doctor again; restart Docker if this continues."));
  } else if (otherCheckout) {
    results.push(warn("Docker resources", `the ${PROJECT} containers were created from another checkout`, "Use that checkout, or stop its environment there first."));
  } else {
    results.push(pass("Docker resources", own > 0 ? `${own} ${PROJECT} container(s), no conflicts` : "no conflicts"));
  }

  if (!exists) return done({ state: "absent" });
  return done(createdAt ? { state: "present", createdAt } : { state: "present" });
}
