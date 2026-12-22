import test from "node:test";
import assert from "node:assert/strict";
import { existsSync, readFileSync, rmSync, symlinkSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { createWorld, until } from "./world.mjs";
import { ROOT } from "./fake-engine.mjs";

const secrets = (w) => readFileSync(join(w.places.state, "secrets.json"), "utf8");
const stopped = async (w, it) => { assert.equal(await w.command("stop").exit, 0); return it.exit; };
const failed = async (w, pattern, options) => { const it = w.command("start", options); assert.equal(await it.exit, 1, it.output); assert.match(it.output, pattern); assert.doesNotMatch(it.output, /Ready after/); return it; };

test("GU7, GU13: the edge opens only behind a proven refusal; losing it later ends the environment, silence does not", async (t) => {
  const open = createWorld(t, { internalPort: "open" });
  await failed(open, /answers without the edge key/);
  assert.ok(!open.events().some((e) => /^edge ran/.test(e)));

  const silent = createWorld(t, { internalPort: "silent", limits: { web: 400 } });
  await failed(silent, /Portal did not start/);
  assert.ok(!silent.events().some((e) => /^edge ran/.test(e)));

  const w = createWorld(t), it = await w.ready();
  w.set({ internalPort: "silent" });
  await until(() => /Degraded: portal/.test(it.output), "degraded");
  assert.equal(await w.command("status").exit, 1);
  w.set({ internalPort: "closed" });
  await until(() => /healthy again/.test(it.output), "healthy again");
  w.set({ internalPort: "open" });
  assert.equal(await it.exit, 1);
  assert.match(it.output, /answers without the edge key/);
  assert.deepEqual(await w.alive(), []);
});

test("GU7: an open internal port ends the environment at once, even while Docker hangs", async (t) => {
  const w = createWorld(t), it = await w.ready();
  w.set({ hold: ["docker"] });
  await until(() => w.events().includes("held docker"), "Docker hangs");
  w.set({ internalPort: "open" });
  await until(() => /answers without the edge key/.test(it.output), "stop", 5_000);
  w.set({ hold: [] });
  assert.equal(await it.exit, 1);
});

const lease = (w) => { try { return Number(readFileSync(join(w.places.run, String(w.current()), "config", "edge-lease"), "utf8")); } catch { return 0; } };

test("GU13: without a proof the edge is suspended at once; both proofs are needed to resume, and data stays", async (t) => {
  const w = createWorld(t), it = await w.ready();
  assert.ok(lease(w) > Date.now());
  for (const [lost, half, back] of [[{ internalPort: "silent" }, null, { internalPort: "closed" }], [{ keyAnswers: false }, null, { keyAnswers: true }], [{ internalPort: "silent", keyAnswers: false }, { internalPort: "closed" }, { keyAnswers: true }]]) {
    const from = it.output.length;
    w.set(lost);
    await until(() => /Degraded: the Portal's internal port[\s\S]*suspended/.test(it.output.slice(from)), "suspended");
    assert.equal(lease(w), 0);
    if (half) { w.set(half); await new Promise((r) => setTimeout(r, 300)); assert.equal(lease(w), 0); } // the refusal alone is not enough
    const status = w.command("status");
    assert.equal(await status.exit, 1);
    assert.match(status.output, /degraded[\s\S]*forwarding is suspended/);
    w.set(back);
    await until(() => /forwarding resumed/.test(it.output.slice(from)), "resumed");
    assert.ok(lease(w) > Date.now());
  }
  await until(async () => await w.command("status").exit === 0, "ready again");
  const volume = w.read().volume;
  await stopped(w, it);
  assert.equal(w.read().volume, volume);
});

test("GU13: after the recovery window everything stops with an error; an earlier recovery starts a new window", async (t) => {
  const w = createWorld(t, { limits: { guardWindow: 900 } }), it = await w.ready();
  for (const _ of [1, 2]) { w.set({ internalPort: "silent" }); await until(() => lease(w) === 0, "suspended"); await new Promise((r) => setTimeout(r, 500)); w.set({ internalPort: "closed" }); await until(() => lease(w) > 0, "resumed"); }
  assert.equal(it.child.exitCode, null);
  const volume = w.read().volume, saved = secrets(w);
  w.set({ internalPort: "silent" });
  assert.equal(await it.exit, 1);
  assert.match(it.output, /could not be verified for 1 seconds[\s\S]*Stopped\. Your data stays\./);
  assert.deepEqual([w.read().up, w.read().volume, secrets(w) === saved, await w.alive()], [false, volume, true, []]);
});

test("GU13: a hanging check cannot delay the end of the recovery window, and an old proof expires by itself", async (t) => {
  const w = createWorld(t, { limits: { guardWindow: 700, lease: 400 } }), it = await w.ready();
  w.set({ hold: ["guard"] });
  await until(() => w.events().includes("held guard"), "hanging check");
  await until(() => lease(w) < Date.now(), "expired");
  w.set({ internalPort: "silent", hold: [] });
  await until(() => lease(w) === 0, "suspended");
  w.set({ hold: ["guard"] });
  await until(() => /could not be verified/.test(it.output), "stop", 5_000);
  w.set({ hold: [] });
  assert.equal(await it.exit, 1);
});

test("GU9: every run has its own edge key", async (t) => {
  const w = createWorld(t), keys = [];
  for (const n of ["1", "2"]) { const it = await w.ready(); keys.push(readFileSync(join(w.places.run, n, "config", "edge-key"), "utf8")); await stopped(w, it); }
  assert.ok(keys.every((k) => /^[0-9a-f]{64}$/.test(k)) && keys[0] !== keys[1]);
});

test("GU12: a Portal that refuses everybody is degraded, never ready", async (t) => {
  const never = createWorld(t, { edgeAnswers: false, limits: { edge: 400 } });
  await failed(never, /Not everything is healthy: portal/);
  const keyless = createWorld(t, { keyAnswers: false, limits: { web: 400 } });
  await failed(keyless, /Portal did not start/);
  assert.ok(!keyless.events().some((e) => /^edge ran/.test(e)));
  const w = createWorld(t), it = await w.ready();
  w.set({ edgeAnswers: false });
  await until(() => /Degraded: portal/.test(it.output), "degraded");
  const status = w.command("status");
  assert.equal(await status.exit, 1);
  assert.match(status.output, /degraded/);
  await stopped(w, it);
});

test("C1: Ctrl+C, SIGTERM and a closed terminal stop cleanly and in order, in every step", async (t) => {
  const steps = ["checks", "up", "roles create", "stamp", "check api", "check worker", "check portal", "check marketing"];
  for (const [i, step] of steps.entries()) {
    const signal = ["SIGINT", "SIGTERM", "SIGHUP"][i % 3], w = createWorld(t, { hold: [step] }), it = w.command("start");
    await until(() => w.events().includes(`held ${step}`), step);
    it.child.kill(signal);
    await until(() => /Stopping/.test(it.output), "stopping");
    w.set({ hold: [] });
    assert.equal(await it.exit, 0, `${step} ${signal}\n${it.output}`);
    assert.deepEqual(await w.alive(), [], step);
    assert.equal(w.json(join(w.places.run, "lock.1")).released, true);
    assert.equal(existsSync(join(w.places.run, "1", "config")), false);
  }
  const w = createWorld(t), it = await w.ready();
  w.clear();
  it.child.kill("SIGINT");
  assert.equal(await it.exit, 0);
  const order = w.events().filter((e) => /stop/.test(e));
  assert.equal(order[0], "edge stopped");
  assert.deepEqual(order.slice(1, 3).sort(), ["marketing stopped", "portal stopped"]);
  assert.deepEqual(order.slice(3, 5).sort(), ["api stopped", "worker stopped"]);
  assert.equal(order[5], "containers stop");
});

test("C1: a second Ctrl+C skips the waiting for applications, not the database", async (t) => {
  const w = createWorld(t, { apps: { api: { ignoreTerm: true } }, limits: { stop: { edge: 2000, web: 2000, hosts: 60_000, orphans: 600 } } }), it = await w.ready();
  w.clear();
  it.child.kill("SIGINT");
  await until(() => w.events().includes("worker stopped"), "Worker stopped");
  await until(async () => { it.child.kill("SIGINT"); return /Not waiting any longer/.test(it.output); }, "second request");
  assert.equal(await it.exit, 1);
  assert.match(it.output, /Had to be killed after the time limit: api/);
  assert.equal(w.events().at(-1), "containers stop");
});

test("W1: a stopped environment of one checkout never blocks another; a running one does", async (t) => {
  const w = createWorld(t);
  const a = await w.ready();
  const other = `${w.dir}/other`; // same files through another path
  symlinkSync(ROOT, other);
  const refused = w.command("start", { root: other });
  assert.equal(await refused.exit, 1);
  assert.match(refused.output, /already runs from another checkout/);
  const volume = w.read().volume;
  await stopped(w, a);
  await stopped(w, await w.ready({ root: other }));
  assert.equal(w.read().volume, volume);
});

test("Q1: a stop works when the derived files are gone", async (t) => {
  const w = createWorld(t), it = await w.ready();
  rmSync(join(w.places.run, "1", "config"), { recursive: true, maxRetries: 5, retryDelay: 20 });
  assert.equal(await stopped(w, it), 0);
  assert.ok(w.events().includes("containers stop"));
});

test("L4: dev:stop in every step, twice at once, and when nothing runs", async (t) => {
  for (const step of ["checks", "up", "stamp", "check worker", "check marketing"]) {
    const w = createWorld(t, { hold: [step] }), it = w.command("start");
    await until(() => w.events().includes(`held ${step}`), step);
    const both = [w.command("stop"), w.command("stop")];
    await until(() => /Stopping/.test(it.output), "stopping");
    w.set({ hold: [] });
    assert.deepEqual(await Promise.all(both.map((b) => b.exit)), [0, 0], both.map((b) => b.output).join("\n"));
    await it.exit;
    assert.deepEqual(await w.alive(), []);
    assert.equal(w.events().filter((e) => e === "containers stop").length, step === "checks" ? 0 : 1, step); // nothing ran before
    const idle = w.command("stop");
    assert.equal(await idle.exit, 0);
    assert.match(idle.output, /Nothing runs/);
  }
});

test("L4: dev:stop during the first step also stops containers of an earlier run", async (t) => {
  const w = createWorld(t);
  await stopped(w, await w.ready());
  w.set({ up: true, hold: ["checks"] });
  w.clear();
  const it = w.command("start");
  await until(() => w.events().includes("held checks"), "checks");
  const stop = w.command("stop");
  await until(() => /Stopping/.test(it.output), "stopping");
  w.set({ hold: [] });
  assert.equal(await stop.exit, 0, stop.output);
  assert.equal(w.read().up, false);
});

test("L5: a second start is a success only when the environment is ready", async (t) => {
  const w = createWorld(t, { hold: ["check api"] }), first = w.command("start");
  await until(() => w.events().includes("held check api"), "starting");
  const second = w.command("start");
  assert.equal(await second.exit, 1);
  assert.match(second.output, /already starting/);
  w.set({ hold: [], faults: { "check api": true }, limits: { api: 200 } });
  first.child.kill("SIGTERM");
  await first.exit;
  w.set({ faults: {} });
  w.clear();
  const running = await w.ready();
  const third = w.command("start");
  assert.equal(await third.exit, 0, third.output);
  assert.match(third.output, /already runs[\s\S]*ready/);
  assert.equal(w.events().filter((e) => /^api ran/.test(e)).length, 1); // the third command started nothing
  await stopped(w, running);
});

test("ST1: status is ready only with living processes, healthy containers and a fresh monitor round", async (t) => {
  const w = createWorld(t);
  assert.equal(await w.command("status").exit, 3);
  const it = await w.ready();
  assert.equal(await w.command("status").exit, 0);
  w.set({ unhealthy: ["docrelay-test-postgres-1"] });
  assert.equal(await w.command("status").exit, 1);
  w.set({ unhealthy: [] });
  await until(async () => await w.command("status").exit === 0, "ready again");
  it.child.kill("SIGSTOP"); // the monitor freezes; every process still lives
  const path = join(w.places.run, "1", "run.json"), info = w.json(path);
  writeFileSync(path, JSON.stringify({ ...info, monitorAt: Date.now() - 46_000 }));
  const stale = w.command("status");
  assert.equal(await stale.exit, 1);
  assert.match(stale.output, /too old/);
  const permit = (until = Date.now() + 14_000) => writeFileSync(join(w.places.run, "1", "config", "edge-lease"), String(until));
  permit(Date.now() - 1);
  writeFileSync(path, JSON.stringify({ ...info, monitorAt: Date.now() }));
  const expired = w.command("status"); // the supervisor cannot renew the permission of the edge any more
  assert.equal(await expired.exit, 1);
  assert.match(expired.output, /forwarding is suspended/);
  permit();
  assert.equal(await w.command("status").exit, 0);
  for (const name of ["api", "worker", "portal", "marketing", "edge"]) {
    const record = join(w.places.run, "1", "processes.json"), saved = readFileSync(record, "utf8"), changed = JSON.parse(saved);
    changed.children[name].leader.start = "another start";
    writeFileSync(record, JSON.stringify(changed));
    const status = w.command("status");
    assert.equal(await status.exit, 1, name);
    writeFileSync(record, saved);
  }
  const hostFile = join(w.places.run, "1", "host.json"), host = readFileSync(hostFile, "utf8");
  writeFileSync(hostFile, JSON.stringify({ ...JSON.parse(host), start: "another start" }));
  assert.equal(await w.command("status").exit, 1);
  writeFileSync(hostFile, host);
  assert.equal(await w.command("status").exit, 0);
  it.child.kill("SIGCONT");
  await stopped(w, it);
  assert.equal(await w.command("status").exit, 3);
});

test("GU14, X1: output never shows the internal port or a secret", async (t) => {
  const w = createWorld(t), it = await w.ready();
  const s = JSON.parse(secrets(w)), key = readFileSync(join(w.places.run, "1", "config", "edge-key"), "utf8");
  const status = w.command("status");
  await status.exit;
  w.set({ faults: { x: 1 } });
  await stopped(w, it);
  const text = it.output + status.output;
  assert.match(key, /^[0-9a-f]{64}$/);
  for (const value of [s.postgresAdmin, ...Object.values(s.roles), s.verificationKey, key]) assert.ok(!text.includes(value));
  assert.doesNotMatch(text, /localhost:2\b|127\.0\.0\.1:2\b/);

  // Even a message that contains one is cleaned, in every form.
  const known = JSON.parse(secrets(w)).roles.app;
  w.set({ faults: { up: `plain ${known} base64 ${Buffer.from(known).toString("base64")} url ${encodeURIComponent(s.verificationKey)}` } });
  const bad = await failed(w, /plain \*\*\* base64 \*\*\* url \*\*\*/);
  assert.ok(!bad.output.includes(known));
});
