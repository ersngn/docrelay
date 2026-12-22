// Helpers around fake-engine.mjs: a temporary world, commands as real processes, and waiting for events instead of guessing times.
import assert from "node:assert/strict";
import { execFileSync, spawn } from "node:child_process";
import { chmodSync, existsSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { groupMembers, processTable } from "../src/identity.mjs";
import { run } from "../src/run.mjs";
import { ownProcessIds } from "../src/runs.mjs";
import { locations } from "../src/settings.mjs";
import { replaceFile } from "../src/write.mjs";
import { INSTANCE } from "./fake-engine.mjs";

const ENGINE = fileURLToPath(new URL("./fake-engine.mjs", import.meta.url));
export const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
export const table = () => processTable({ platform: process.platform, run });

export async function until(check, what, limit = 20_000) {
  for (const end = Date.now() + limit; Date.now() < end; await sleep(25)) { const value = await check(); if (value) return value; }
  return assert.fail(`not in time: ${what}`);
}

export function createWorld(t, initial = {}) {
  const dir = realpathSync(mkdtempSync(join(tmpdir(), "docrelay-world-")));
  chmodSync(dir, 0o700);
  const set = (change) => replaceFile(join(dir, "world.json"), JSON.stringify({ ...JSON.parse(existsSync(join(dir, "world.json")) ? readFileSync(join(dir, "world.json"), "utf8") : "{}"), ...change }));
  set(initial);
  writeFileSync(join(dir, "events.log"), "");
  const places = locations(dir, INSTANCE), started = [];
  const world = {
    dir, places, set,
    read: () => JSON.parse(readFileSync(join(dir, "world.json"), "utf8")),
    events: () => readFileSync(join(dir, "events.log"), "utf8").trim().split("\n").filter(Boolean),
    fullDisk: (full) => (full ? writeFileSync(join(dir, "disk-full"), String(full)) : rmSync(join(dir, "disk-full"), { force: true })),
    clear: () => writeFileSync(join(dir, "events.log"), ""),
    json: (path) => { try { return JSON.parse(readFileSync(path, "utf8")); } catch { return null; } },
    current: () => { const n = Math.max(0, ...["1", "2", "3", "4", "5", "6", "7", "8", "9"].filter((x) => existsSync(join(places.run, `lock.${x}`))).map(Number)); return n; },
    record: (n = world.current()) => Object.fromEntries(Object.entries(world.json(join(places.run, String(n), "processes.json"))?.children ?? {}).filter(([, app]) => app.leader)), // an intended start has no identity yet
    host: (n = world.current()) => world.json(join(places.run, String(n), "host.json")),
    info: (n = world.current()) => world.json(join(places.run, String(n), "run.json")) ?? {},
    /** Runs a command as its own process, like a terminal does. */
    command(name, { root, env } = {}) {
      const child = spawn(process.execPath, [ENGINE, name, dir, ...(root ? [root] : [])], { stdio: ["ignore", "pipe", "pipe"], env: { ...process.env, ...env } });
      const it = { child, pid: child.pid, output: "" };
      child.stdout.on("data", (d) => { it.output += d; });
      child.stderr.on("data", (d) => { it.output += d; });
      it.exit = new Promise((resolve) => child.once("close", (code, signal) => resolve(code ?? signal))); // "close", not "exit": only then all output was read
      started.push(it);
      return it;
    },
    async ready(options) {
      const it = world.command("start", options);
      await until(() => /Ready after/.test(it.output) || it.child.exitCode !== null, "ready");
      assert.match(it.output, /Ready after/);
      // The stand-in checks do not wait for the stand-in applications, which may still be starting on a busy computer.
      const leaders = Object.entries(world.record()).filter(([name]) => ["api", "worker", "portal", "marketing", "edge"].includes(name));
      await until(() => leaders.every(([name, { leader }]) => world.events().includes(`${name} ran ${leader.pid}`)), "applications running");
      return it;
    },
    /** Every process of the recorded groups, plus stand-in applications of this world anywhere. */
    async alive({ assertOnly = true } = {}) {
      // `assertOnly` also counts members of a recorded group whose leader is gone: they may be ours, so they are never signalled here.
      // By identity, or by a command line that names this temporary world: a reused id must never be killed by the clean-up.
      const now = await table(), ids = new Set();
      for (let n = 1; n < 10; n++) for (const pid of ownProcessIds({ children: world.record(n) }, now)) ids.add(pid);
      const named = (pid) => { try { return execFileSync("ps", ["-o", "command=", "-p", String(pid)], { encoding: "utf8" }).includes(dir); } catch { return false; } };
      for (const e of world.events()) { const pid = Number(/ ran (\d+)$/.exec(e)?.[1]); if (pid && now.has(pid) && !ids.has(pid) && named(pid)) ids.add(pid); }
      if (assertOnly) for (let n = 1; n < 10; n++) for (const { leader } of Object.values(world.record(n))) if (!now.has(leader.pid)) for (const p of groupMembers(leader.pid, now)) ids.add(p.pid);
      return [...ids];
    },
  };
  t.after(async () => {
    for (const it of started) if (it.child.exitCode === null && it.child.signalCode === null) it.child.kill("SIGKILL");
    await sleep(50);
    for (let i = 0; i < 100 && world.host() && (await table())?.get(world.host().pid)?.start === world.host().start; i++) await sleep(50);
    for (const pid of await world.alive({ assertOnly: false })) try { process.kill(pid, "SIGKILL"); } catch { /* gone */ }
    rmSync(dir, { recursive: true, force: true });
  });
  return world;
}
