// A disposable instance for the acceptance suite: own project, free ports, state in a temporary directory, and a throwaway copy of the
// checkout. The teardown removes only what carries this instance's random id.
import { execFileSync, spawn } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, realpathSync, rmSync, statSync, writeFileSync } from "node:fs";
import net from "node:net";
import { homedir, tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { freeBytes } from "../src/disk.mjs";
import { groupMembers, isAlive, processTable } from "../src/identity.mjs";
import { run } from "../src/run.mjs";
import { ownProcessIds } from "../src/runs.mjs";
import { describeInstance, INSTANCE_LABEL, locations } from "../src/settings.mjs";

export const CHECKOUT = fileURLToPath(new URL("../../../", import.meta.url)).replace(/\/$/, "");
export const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
export const docker = (...args) => execFileSync("docker", args, { encoding: "utf8", stdio: ["ignore", "pipe", "pipe"] }).trim();
export const table = () => processTable({ platform: process.platform, run });
const freePort = () => new Promise((resolve) => { const s = net.createServer().listen(0, "127.0.0.1", () => { const { port } = s.address(); s.close(() => resolve(port)); }); });

export async function until(check, what, limit = 60_000, every = 250) {
  for (const end = Date.now() + limit; Date.now() < end; await sleep(every)) { const value = await check(); if (value) return value; }
  throw new Error(`not in time: ${what}`);
}

/** Every file with size, time and hash. */
export function fingerprintTree(root, { hash = true } = {}) {
  if (!existsSync(root)) return "absent";
  const out = [];
  for (const path of readdirSync(root, { recursive: true }).sort()) {
    const info = statSync(join(root, path), { throwIfNoEntry: false });
    if (info) out.push(`${path} ${info.mode} ${info.mtimeMs} ${info.isFile() ? `${info.size} ${hash ? createHash("sha256").update(readFileSync(join(root, path))).digest("hex") : ""}` : ""}`);
  }
  return createHash("sha256").update(out.join("\n")).digest("hex");
}

/** Copies the checkout without local environment files; a copy-on-write clone where the file system supports it. pnpm's links are relative. */
function copyCheckout(root) {
  const flags = process.platform === "darwin" ? ["-cR"] : ["-R", "--reflink=auto"], skip = (name) => name === ".git" || name === ".next" || (/(^|\.)env(\.|$)/.test(name) && !name.endsWith(".example"));
  const copy = (from, to, nested) => {
    mkdirSync(to, { recursive: true });
    for (const name of readdirSync(from)) if (!skip(name)) { if (nested.includes(name)) copy(join(from, name), join(to, name), ["portal", "marketing", "docker"]); else execFileSync("cp", [...flags, join(from, name), join(to, name)]); }
  };
  copy(CHECKOUT, root, ["apps", "infra"]);
}

/** Enough room for the suite, so that it cannot be the one that fills the disk (which would crash Docker for everybody). */
export const NEEDED = 4e9;
export function assertRoom(least = NEEDED) { const free = freeBytes(tmpdir()); if (free === null || free < least) throw new Error(`Only ${((free ?? 0) / 1e9).toFixed(1)} GB of disk space are free; the suite needs ${(least / 1e9).toFixed(0)} GB.`); }

export async function createStage() {
  assertRoom();
  const id = randomBytes(4).toString("hex"), folder = realpathSync(mkdtempSync(join(tmpdir(), "docrelay-accept-"))), project = `docrelay-accept-${id}`;
  chmodSync(folder, 0o700);
  const root = join(folder, "checkout"), stateHome = join(folder, "home"), names = ["portal", "portalInternal", "marketing", "api", "postgres", "smtp", "mailpit"], ports = {};
  for (const name of names) do ports[name] = await freePort(); while (new Set(Object.values(ports)).size !== Object.keys(ports).length);
  mkdirSync(stateHome, { mode: 0o700 });
  const file = join(folder, "instance.json");
  writeFileSync(file, JSON.stringify({ name: "accept", project, ports, stateHome, root }));
  const instance = describeInstance({ name: "accept", project, ports }), places = locations(stateHome, instance), outputs = [];
  let instanceId = null;

  const stage = {
    prepare: () => copyCheckout(root),
    id, folder, root, instance, places, outputs, ports,
    manifest: () => { const m = JSON.parse(readFileSync(join(places.state, "manifest.json"), "utf8")); instanceId ??= m.instanceId; return m; },
    secrets: () => JSON.parse(readFileSync(join(places.state, "secrets.json"), "utf8")),
    number: () => Math.max(0, ...(existsSync(places.run) ? readdirSync(places.run) : []).map((n) => Number(/^lock\.(\d+)$/.exec(n)?.[1] ?? 0))),
    file: (name, n = stage.number()) => { try { return JSON.parse(readFileSync(join(places.run, String(n), name), "utf8")); } catch { return {}; } },
    /** Recorded applications; an intended start has no identity yet. */
    children: (n) => Object.fromEntries(Object.entries(stage.file("processes.json", n).children ?? {}).filter(([, app]) => app.leader)),
    command(name, env = {}) {
      // The suite's own package code runs against the copied checkout.
      const child = spawn(process.execPath, [fileURLToPath(new URL("./command.mjs", import.meta.url)), name, file], { stdio: ["ignore", "pipe", "pipe"], detached: true, env: { ...process.env, ...env } });
      const it = { child, output: "", began: Date.now() };
      for (const stream of [child.stdout, child.stderr]) stream.on("data", (d) => { it.output += d; });
      outputs.push(it);
      it.exit = new Promise((resolve) => child.once("exit", (code, signal) => resolve(code ?? signal)));
      return it;
    },
    async start() {
      const it = stage.command("start");
      await until(() => /Ready after/.test(it.output) || it.child.exitCode !== null, "ready", 400_000);
      if (!/Ready after/.test(it.output)) throw new Error(`start failed:\n${it.output}`);
      it.readyIn = Number(/Ready after ([\d.]+) s/.exec(it.output)[1]);
      return it;
    },
    async stop(it) { const s = stage.command("stop"), code = await s.exit; if (code !== 0) throw new Error(`stop exited ${code}: ${s.output}`); return it ? it.exit : null; },
    sql: (text) => docker("exec", instance.containers[0], "psql", "-X", "-q", "-At", "-U", "docrelay_admin", "-d", "docrelay", "-c", text),
    async processes() {
      // By identity: a reused id must never be measured, or killed by the clean-up.
      const now = await table(), ids = new Set();
      for (let n = 1; n <= stage.number(); n++) {
        for (const pid of ownProcessIds({ children: stage.children(n) }, now)) ids.add(pid);
        const host = stage.file("host.json", n);
        if (isAlive(host, now)) ids.add(host.pid);
      }
      return [...ids];
    },
    /** For assertions only: also members of a recorded group whose leader is gone. They may be ours, so they are never signalled here. */
    async remaining() {
      const now = await table(), ids = new Set(await stage.processes());
      for (let n = 1; n <= stage.number(); n++) for (const { leader } of Object.values(stage.children(n))) if (!now.has(leader.pid)) for (const p of groupMembers(leader.pid, now)) ids.add(p.pid);
      return [...ids];
    },
    async teardown() {
      const left = [];
      if (stage.number() > 0) await stage.command("stop").exit;
      for (const it of outputs) if (it.child.exitCode === null && it.child.signalCode === null) { it.child.kill("SIGKILL"); left.push("a command"); }
      for (const pid of await stage.processes()) { left.push(`process ${pid}`); try { process.kill(pid, "SIGKILL"); } catch { /* gone */ } }
      if (existsSync(join(places.state, "manifest.json"))) stage.manifest();
      for (const name of instance.containers) { let label = ""; try { label = docker("inspect", "-f", `{{index .Config.Labels "${INSTANCE_LABEL}"}}`, name); } catch { continue; } if (label === instanceId) docker("rm", "-f", name); }
      try { docker("network", "rm", instance.network); } catch { /* not created */ }
      try { if (docker("volume", "inspect", "-f", `{{index .Labels "${INSTANCE_LABEL}"}}`, instance.volume) === instanceId) docker("volume", "rm", instance.volume); } catch { /* not created */ }
      try { if (docker("ps", "-aq", "--filter", `name=${project}`) || docker("volume", "ls", "-q", "--filter", `name=${project}`)) left.push(`Docker resources of ${project}`); } catch { left.push(`Docker does not answer; look for ${project}`); }
      rmSync(folder, { recursive: true, force: true });
      return left;
    },
  };
  return stage;
}

/** Everything on this computer that the environment must leave alone, without the disposable instance itself. */
export async function surroundings(stage, ignore = []) {
  const own = (line) => line.includes(stage.instance.project) || ignore.some((x) => line.includes(x));
  const lines = (text) => text.split("\n").filter((l) => l && !own(l)).sort();
  const ownIds = new Set((await stage.processes()).map(String)), listeners = [];
  let out = "";
  try { out = execFileSync("lsof", ["-nP", "-iTCP", "-sTCP:LISTEN", "-Fpcn"], { encoding: "utf8", stdio: ["ignore", "pipe", "ignore"] }); } catch (error) { out = error.stdout ?? ""; }
  let pid = "", name = "";
  for (const line of out.split("\n")) { if (line[0] === "p") pid = line.slice(1); else if (line[0] === "c") name = line.slice(1); else if (line[0] === "n" && !ownIds.has(pid) && /^node$|dotnet|DocRelay|com\.docke/.test(name) && !Object.values(stage.ports).some((p) => line.endsWith(`:${p}`))) listeners.push(`${name} ${line.slice(1)}`); }
  return {
    containers: lines(docker("ps", "-a", "--no-trunc", "--format", "{{.ID}} {{.Names}} {{.State}}")),
    volumes: lines(docker("volume", "ls", "--format", "{{.Name}}")),
    networks: lines(docker("network", "ls", "--no-trunc", "--format", "{{.ID}} {{.Name}}")),
    context: docker("context", "show"),
    listeners: [...new Set(listeners)].filter((l) => !own(l)).sort(),
    manualState: fingerprintTree(join(homedir(), ".docrelay")),
    userSecrets: fingerprintTree(join(homedir(), ".microsoft/usersecrets")),
    certificates: fingerprintTree(join(homedir(), ".aspnet"), { hash: false }),
    keychains: readdirSync(tmpdir()).filter((n) => n.endsWith(".keychain")).sort(),
    checkout: execFileSync("git", ["status", "--porcelain"], { cwd: CHECKOUT, encoding: "utf8" }),
  };
}
