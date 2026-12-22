// A world for the lifecycle tests: the real supervisor, lock, state, process host and recovery with a stand-in Docker, database and
// applications. The world is a file, so several processes share it like they share a real Docker.
import { spawn } from "node:child_process";
import { failWritesWhile } from "./full-disk.mjs";
import { appendFileSync, existsSync, readFileSync, renameSync, writeFileSync } from "node:fs";
import { homedir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { sha256 } from "../src/database.mjs";
import { Stop } from "../src/failure.mjs";
import { trackOperations } from "../src/infrastructure.mjs";
import { processTable } from "../src/identity.mjs";
import { run } from "../src/run.mjs";
import { describeInstance, locations } from "../src/settings.mjs";
import { checkState, findKeyFiles } from "../src/state.mjs";

export const ROOT = fileURLToPath(new URL("../../../", import.meta.url)).replace(/\/$/, "");
export const INSTANCE = describeInstance({ name: "test", project: "docrelay-test", ports: { portal: 1, portalInternal: 2, marketing: 3, api: 4, postgres: 5, smtp: 6, mailpit: 7 } });
const HERE = "unix:///fake.sock";
const APP = fileURLToPath(new URL("./fake-app.mjs", import.meta.url));
export const LIMITS = { otherRun: 15_000, firstUp: 5, build: 10_000, sessions: 300, migrate: 5_000, api: 3_000, worker: 3_000, web: 3_000, edge: 3_000, monitor: 150, hostAnswer: 3_000, guard: 60, guardRetry: 40, lease: 1_000, guardWindow: 10_000,
  stop: { edge: 2_000, web: 2_000, hosts: 2_000, orphans: 600 }, recovery: 1_500, signals: 300 };

export function fakeContext(dir, { root = ROOT } = {}) {
  const world = () => JSON.parse(readFileSync(join(dir, "world.json"), "utf8"));
  const change = (edit) => { const w = world(); edit(w); const next = join(dir, `world.${process.pid}`); writeFileSync(next, JSON.stringify(w)); renameSync(next, join(dir, "world.json")); };
  const event = (text) => appendFileSync(join(dir, "events.log"), `${text}\n`);
  const barrier = async (name) => { if (!world().hold?.includes(name)) return; event(`held ${name}`); while (world().hold?.includes(name)) await new Promise((r) => setTimeout(r, 20)); };
  const fault = (name) => { const f = world().faults?.[name]; if (f) throw new Stop(typeof f === "string" ? f : `fault in ${name}`, "fix it"); };
  const uid = process.getuid(), places = locations(dir, INSTANCE), table = () => (world().noTable ? null : processTable({ platform: process.platform, run }));
  const volume = () => { const v = world().volume; return v === "unknown" ? { state: "unknown" } : v ? { state: "present", instanceId: v } : { state: "absent" }; };
  // Two engines: HERE holds everything of this world; any other address is another local Docker that knows nothing of it.
  const docker = async (asked) => {
    await barrier("docker");
    if (world().dockerThrows) throw new Error("no answer");
    if (world().noDocker) return { endpoint: null, volume: { state: "unknown" }, publishers: new Map(), results: [], services: new Map() };
    const { up = false, unhealthy = [], gone = [] } = world(), endpoint = asked ?? world().context ?? HERE;
    if (gone.includes(endpoint)) return { endpoint, engineId: null, volume: { state: "unknown" }, publishers: new Map(), results: [], services: new Map() };
    if (endpoint !== HERE) return { endpoint, engineId: "ENGINE-B", volume: { state: "absent" }, publishers: new Map(), results: [], services: new Map((world().others ?? []).map((name) => [name, { instanceId: "99999999-2222-3333-4444-555555555555", running: true, healthy: true }])) };
    return { endpoint, engineId: world().engineId ?? "ENGINE-A", volume: volume(), publishers: new Map(), results: [],
      services: new Map(world().containers ? INSTANCE.containers.map((name) => [name, { instanceId: world().strange?.[name] ?? world().containers, running: up || Boolean(world().stuck?.includes(name)), healthy: up && !unhealthy.includes(name) }]) : []) };
  };
  const step = async (name) => { event(name); await barrier(name); fault(name); };
  const engine = {
    limits: { ...LIMITS, ...world().limits }, table: async () => { await barrier("table"); return table(); }, inspectDocker: docker,
    diagnose: async () => {
      await step("checks");
      const state = checkState({ home: dir, volume: volume(), uid, instance: INSTANCE }), certificate = world().certificate ?? { label: "HTTPS certificate", status: "PASS", detail: "trusted", fingerprint: "F".repeat(40) };
      return { docker: await docker(), certificate, state, results: [...(world().results ?? []), certificate, state.result] };
    },
    certificateFile: () => ({ path: "/fake.pfx" }),
    infrastructure: (endpoint) => trackOperations({
      inspect: () => docker(endpoint),
      createVolume: async (id) => { await step("volume create"); change((w) => { w.volume ??= w.stolen ?? id; }); if (volume().instanceId !== id) throw new Stop("not ours", "look"); },
      up: async (_, __, { record } = {}) => {
        await step("up");
        if (world().slowUp) { // a Docker command that works on by itself and starts the containers late
          const code = `setTimeout(()=>{const f=require('fs'),p=${JSON.stringify(join(dir, "world.json"))},w=JSON.parse(f.readFileSync(p));w.up=true;w.containers=w.volume;f.writeFileSync(p,JSON.stringify(w))},${world().slowUp})`;
          const child = spawn(process.execPath, ["-e", code], { detached: true, stdio: "ignore" });
          record((await table()).get(child.pid));
          event("compose works");
          await new Promise((r) => child.once("exit", r));
          record(null);
        } else change((w) => { w.up = true; w.containers = w.volume; });
      },
      databaseExists: async () => { await step("exists"); const { exists = true, existsAfter } = world(); if (existsAfter) change((w) => { w.existsAfter -= 1; }); return existsAfter ? false : exists; },
      stop: async (id) => { if (endpoint !== HERE) { event(`containers stop at ${endpoint}`); return true; } event("containers stop"); if (world().faults?.containersStop || world().noDocker) return false; if (!world().containers) return true; if (world().containers !== id) return false; await barrier("containers stop"); change((w) => { w.up = false; }); return !world().stuck?.length; },
      sql: async () => [],
    }),
    database: {
      bootstrapScript: () => world().script ?? "script", sha256,
      createRoles: async (_, __, secrets) => { await step("roles create"); change((w) => { w.passwords ??= sha256(JSON.stringify(secrets.roles)); }); },
      repeatBootstrap: () => step("roles repeat"),
      verifyRoles: async (_, secrets, { onlyExisting } = {}) => { await step(onlyExisting ? "roles compare" : "roles verify"); if (world().passwords !== sha256(JSON.stringify(secrets.roles))) throw new Stop("The saved password of docrelay_app is not the one in the database.", "see Recovery"); },
      outboundMessages: async () => world().messages ?? 0,
      sessions: async () => world().sessions ?? [],
      unknownMigrations: async () => world().unknown ?? [],
    },
    build: {
      directory: (p) => join(p.build, "b"), stamp: async () => { await step("stamp"); return "s"; }, isBuilt: (d) => existsSync(join(d, "stamp")),
      jobs: () => [{ name: "build-api", file: process.execPath, args: ["-e", `process.exit(${world().buildExit ?? 0})`], cwd: "/", env: {} }], errors: () => ["x.cs(1,1): error CS1002: ; expected"],
    },
    hostSettings: () => ({}),
    services: () => ({
      migrator: { file: process.execPath, args: ["-e", `require('fs').appendFileSync(${JSON.stringify(join(dir, "events.log"))},'migrator ran\\n');process.exit(${world().migratorExit ?? 0})`], cwd: "/", env: {} },
      ...Object.fromEntries(["api", "worker", "portal", "marketing", "edge"].map((name) => [name, { file: process.execPath, args: [APP, name, dir], cwd: "/", env: { PATH: process.env.PATH } }])),
    }),
    checks: {
      api: async () => { await step("check api"); if (!world().noKey && findKeyFiles(places.state)["api-keys"].length === 0) { event("api key created"); writeFileSync(join(places.state, "api-keys", "key-1.xml"), "<key/>", { mode: 0o600 }); } return null; },
      worker: async () => { await step("check worker"); return null; },
      internalPort: async () => { await barrier("guard"); const found = world().internalPort ?? "closed"; if (found !== "closed") event(`internal ${found}`); return found; },
      portalAnswers: async (key) => /^[0-9a-f]{64}$/.test(key) && world().keyAnswers !== false,
      authority: async () => "authority",
      portal: async () => { await step("check portal"); return null; },
      marketing: async () => { await step("check marketing"); return null; },
      edge: async () => world().edgeAnswers !== false,
    },
    logs: (directory, name) => join(directory, "logs", `${name}.log`),
  };
  return { root, home: homedir(), stateHome: dir, env: process.env, platform: process.platform, uid, instance: INSTANCE, run, engine, write: (text) => process.stdout.write(text) };
}

if (process.argv[1] === import.meta.filename) {
  const [command, dir, root] = process.argv.slice(2);
  failWritesWhile(join(dir, "disk-full"));
  process.exit(await (await import(`../src/${command}.mjs`))[command](fakeContext(dir, { root })));
}
