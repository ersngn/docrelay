// What a start or stop says at its end, and with which exit code (outcome.mjs): always from what really still runs.
import test from "node:test";
import assert from "node:assert/strict";
import { existsSync, readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";
import { processTable } from "../src/identity.mjs";
import { conclude, observe } from "../src/outcome.mjs";
import { run } from "../src/run.mjs";
import { INSTANCE } from "./fake-engine.mjs";
import { createWorld, sleep, until } from "./world.mjs";

const [POSTGRES, MAILPIT] = INSTANCE.containers, SAYS_STOPPED = /(^|\n)Stopped\./;
const secrets = (w) => readFileSync(join(w.places.state, "secrets.json"), "utf8");
const stopped = async (w, it) => { assert.equal(await w.command("stop").exit, 0); return it.exit; };
const idle = { processes: { active: [], unproven: [] }, containers: { own: [], other: [] } };

test("the conclusion: every combination of observation and result", () => {
  const app = { name: "api", pid: 7 }, rows = [
    [idle, {}, "stopped", 0], [idle, { failed: true }, "stopped", 1], [idle, { killed: ["api", "api"] }, "stopped", 1],
    [{ ...idle, processes: { active: [app], unproven: [] } }, {}, "incomplete", 1, /Still running: api \(PID 7\)/],
    [{ ...idle, processes: { active: [], unproven: [app] } }, {}, "incomplete", 1, /may belong to api \(PID 7\)[\s\S]*left alone/],
    [{ ...idle, containers: { own: [POSTGRES], other: [] } }, {}, "incomplete", 1, /still running: docrelay-test-postgres-1\. Run pnpm dev:stop/],
    [{ ...idle, containers: { own: [], other: [MAILPIT] } }, {}, "incomplete", 1, /do not belong to the saved state were left alone: docrelay-test-mailpit-1/],
    [{ ...idle, processes: null }, {}, "unknown", 1, /could not be listed/], [{ ...idle, containers: null }, {}, "unknown", 1, /Docker does not answer/],
    [{ ...idle, containers: null }, { existed: false }, "stopped", 0], // without saved state there are no containers of ours
    [{ processes: null, containers: { own: [POSTGRES], other: [] } }, { failed: true }, "incomplete", 1, /could not be listed/],
  ];
  for (const [observation, options, state, code, text] of rows) {
    const end = conclude(observation, options), said = end.lines.join("\n");
    assert.deepEqual([end.state, end.code], [state, code], said);
    assert.equal(SAYS_STOPPED.test(said), state === "stopped", said);
    if (text) assert.match(said, text);
  }
  assert.match(conclude(idle, { killed: ["api", "api"] }).lines[0], /killed after the time limit: api$/);
});

test("the observation: a silent or throwing system is unknown, never empty", async (t) => {
  const w = createWorld(t), docker = { volume: { state: "absent" }, services: new Map() }, table = async () => processTable({ platform: process.platform, run });
  const look = (engine) => observe({ engine: { table, inspectDocker: async () => docker, ...engine }, places: w.places, instance: INSTANCE });
  assert.deepEqual(await look({}), idle);
  for (const inspectDocker of [async () => { throw new Error("x"); }, () => { throw new Error("x"); }, async () => ({ ...docker, volume: { state: "unknown" } })]) assert.equal((await look({ inspectDocker })).containers, null);
  for (const broken of [async () => null, () => { throw new Error("x"); }]) assert.equal((await look({ table: broken })).processes, null);
  // Without a saved state no container is ours.
  const services = new Map([[POSTGRES, { running: true, instanceId: "x" }], [MAILPIT, { running: false, instanceId: "x" }]]);
  assert.deepEqual((await look({ inspectDocker: async () => ({ ...docker, services }) })).containers, { own: [], other: [POSTGRES] });
});

test("C1: a stop request at any moment after the command was started", async (t) => {
  const moments = [0, 20, 40, 60, 80, 100, 120, 150, 180, 220, 300, 400];
  await Promise.all(moments.map(async (moment, i) => {
    const w = createWorld(t), it = w.command("start");
    await sleep(moment);
    it.child.kill(["SIGINT", "SIGTERM"][i % 2]);
    const code = await it.exit;
    // Before the program could react, the system ended it and nothing had been written; afterwards it is an orderly stop.
    if (typeof code === "string") assert.equal(existsSync(w.places.run) && readdirSync(w.places.run).length > 0, false, `${moment} ms`);
    else { assert.equal(code, 0, it.output); assert.match(it.output, SAYS_STOPPED); }
    assert.deepEqual([await w.alive(), w.read().up ?? false], [[], false]);
    assert.equal(await w.command("status").exit, 3);
  }));
});

const PHASES = ["checks", "up", "exists", "roles compare", "roles verify", "stamp", "check api", "check worker", "check portal", "check marketing"];
for (const [name, again] of [["with containers of an earlier run", true], ["on a first setup", false]]) {
  test(`C1: Ctrl+C in every phase, ${name}, ends with nothing running and says so`, async (t) => {
    const phases = again ? PHASES : ["checks", "volume create", "roles create", ...PHASES.filter((p) => !["checks", "roles compare"].includes(p))];
    for (let i = 0; i < phases.length; i += 4) await Promise.all(phases.slice(i, i + 4).map(async (phase) => {
      const w = createWorld(t);
      if (again) await stopped(w, await w.ready());
      const before = again ? [secrets(w), w.read().volume] : null;
      w.clear();
      w.set({ up: again, hold: [phase] });
      const it = w.command("start");
      await until(() => w.events().includes(`held ${phase}`), phase);
      it.child.kill("SIGINT");
      await until(() => /Stopping/.test(it.output), "stopping");
      w.set({ hold: [] });
      assert.equal(await it.exit, 0, `${phase}\n${it.output}`);
      assert.match(it.output, SAYS_STOPPED, phase);
      assert.deepEqual([w.read().up ?? false, await w.alive()], [false, []], phase); // also when the interrupted step was the start of the containers
      if (before) assert.deepEqual([secrets(w), w.read().volume], before);
      assert.equal(await w.command("status").exit, 3, phase);
    }));
  });
}

test("a failure before or after the containers were examined names those that still run", async (t) => {
  for (const [change, pattern] of [[{ faults: { checks: true } }, /fault in checks/], [{ certificate: { label: "HTTPS certificate", status: "FAIL", detail: "not trusted", fix: "x" } }, /not trusted/], [{ faults: { "check api": true }, limits: { api: 200 } }, /fault|API/]]) {
    const w = createWorld(t);
    await stopped(w, await w.ready());
    w.set({ up: true, ...change });
    const it = w.command("start");
    assert.equal(await it.exit, 1);
    assert.match(it.output, pattern);
    assert.match(it.output, /Not everything is stopped\. Your data stays\.\n {2}Containers still running: docrelay-test-postgres-1, docrelay-test-mailpit-1/);
    assert.doesNotMatch(it.output, SAYS_STOPPED);
    assert.deepEqual([w.read().up, await w.alive()], [true, []]);
  }
});

test("a failed start that cleaned up completely says stopped, but stays a failure", async (t) => {
  const w = createWorld(t, { faults: { "check worker": true }, limits: { worker: 200 } }), it = w.command("start");
  assert.equal(await it.exit, 1);
  assert.match(it.output, /The environment stops:[\s\S]*\nStopped\. Your data stays\./);
  assert.deepEqual([w.read().up, await w.alive(), w.info().phase], [false, [], "failed"]);
  assert.equal(await w.command("status").exit, 3);
});

test("a partial stop names exactly what is left, and the next stop finishes it", async (t) => {
  const w = createWorld(t), it = await w.ready();
  w.set({ stuck: [MAILPIT] });
  it.child.kill("SIGINT");
  assert.equal(await it.exit, 1);
  assert.match(it.output, /Not everything is stopped\.[^\n]*\n {2}Containers still running: docrelay-test-mailpit-1\./);
  const again = w.command("stop");
  assert.equal(await again.exit, 1);
  assert.match(again.output, /still running: docrelay-test-mailpit-1\./);
  w.set({ stuck: [] });
  assert.equal(await w.command("stop").exit, 0);
});

test("a partial start (one container only) is stopped completely", async (t) => {
  const w = createWorld(t);
  await stopped(w, await w.ready());
  w.set({ faults: { up: true }, limits: {} });
  const it = w.command("start");
  assert.equal(await it.exit, 1);
  assert.match(it.output, SAYS_STOPPED);
  w.set({ stuck: [POSTGRES] }); // it came up alone and does not stop
  const second = w.command("start");
  assert.equal(await second.exit, 1);
  assert.match(second.output, /still running: docrelay-test-postgres-1\./);
  assert.doesNotMatch(second.output, SAYS_STOPPED);
});

test("Docker that disappears during the stop leaves the result open", async (t) => {
  for (const change of [{ noDocker: true }, { dockerThrows: true }]) {
    const w = createWorld(t), it = await w.ready();
    w.set(change);
    it.child.kill("SIGINT");
    assert.equal(await it.exit, 1);
    assert.match(it.output, /It is not known whether everything is stopped\.[\s\S]*Docker does not answer/);
    assert.doesNotMatch(it.output, SAYS_STOPPED);
    assert.deepEqual(await w.alive(), []); // the applications were stopped nevertheless
    w.set({ noDocker: false, dockerThrows: false });
    assert.equal(await w.command("stop").exit, 0);
    assert.equal(w.read().up, false);
  }
});

test("processes that cannot be listed at the end leave the result open", async (t) => {
  const w = createWorld(t, { hold: ["containers stop"] }), it = await w.ready();
  it.child.kill("SIGINT");
  await until(() => w.events().includes("held containers stop"), "last step");
  w.set({ noTable: true, hold: [] });
  assert.equal(await it.exit, 1);
  assert.match(it.output, /not known whether everything is stopped\.[\s\S]*could not be listed/);
  assert.doesNotMatch(it.output, SAYS_STOPPED);
});

test("repeated and simultaneous stop requests agree and stop everything once", async (t) => {
  const w = createWorld(t), it = await w.ready();
  w.clear();
  w.set({ hold: ["containers stop"] });
  it.child.kill("SIGINT");
  const stops = [w.command("stop"), w.command("stop"), w.command("stop")];
  it.child.kill("SIGTERM");
  await until(() => w.events().includes("held containers stop"), "cleaning up");
  it.child.kill("SIGTERM");
  assert.ok(stops.every((s) => !SAYS_STOPPED.test(s.output) && !/Nothing runs/.test(s.output))); // nobody is ahead of the facts
  w.set({ hold: [] });
  assert.deepEqual(await Promise.all([it, ...stops].map((x) => x.exit)), [0, 0, 0, 0], stops.map((s) => s.output).join("\n"));
  assert.equal(w.events().filter((e) => e === "containers stop").length, 1);
  for (const app of ["api", "worker", "portal", "marketing", "edge"]) assert.equal(w.events().filter((e) => e === `${app} stopped`).length, 1, app);
  for (let i = 0; i < 2; i++) { const more = w.command("stop"); assert.equal(await more.exit, 0); assert.match(more.output, /Nothing runs\./); }
});

test("a request while a failed start cleans up keeps the failure", async (t) => {
  const w = createWorld(t, { faults: { "check api": true }, limits: { api: 200 }, hold: ["containers stop"] }), it = w.command("start");
  await until(() => w.events().includes("held containers stop"), "cleaning up");
  it.child.kill("SIGINT");
  const stop = w.command("stop");
  await sleep(300);
  w.set({ hold: [] });
  assert.equal(await it.exit, 1); // the original failure decides
  assert.match(it.output, /\nStopped\./);
  assert.equal(await stop.exit, 0);
  assert.deepEqual([w.read().up, await w.alive()], [false, []]);
});

test("a start that waits for another stop can be cancelled and claims nothing", async (t) => {
  const w = createWorld(t), it = await w.ready();
  it.child.kill("SIGKILL");
  await until(async () => (await w.alive()).length === 0, "applications gone");
  w.set({ hold: ["containers stop"] });
  const stop = w.command("stop");
  await until(() => w.events().includes("held containers stop"), "stop at work");
  const next = w.command("start");
  await until(() => /Waiting for the previous run/.test(next.output), "waiting");
  next.child.kill("SIGINT");
  assert.equal(await next.exit, 1);
  assert.match(next.output, /Cancelled\. Nothing was started/);
  assert.doesNotMatch(next.output, SAYS_STOPPED);
  w.set({ hold: [] });
  assert.equal(await stop.exit, 0);
});

test("dev:stop and dev:status work without free disk space for a new start", async (t) => {
  const w = createWorld(t), it = await w.ready();
  const full = { label: "Disk space", status: "FAIL", detail: "only 1.0 GB free; needs 3 GB, better 10 GB", fix: "Free some space first." };
  w.set({ results: [full] });
  assert.equal(await w.command("status").exit, 0);
  assert.equal(await stopped(w, it), 0);
  const refused = w.command("start");
  assert.equal(await refused.exit, 1);
  assert.match(refused.output, /Disk space: only 1\.0 GB free/);
  assert.equal(await w.command("status").exit, 3);
});
