import test from "node:test";
import assert from "node:assert/strict";
import { existsSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { createWorld, until } from "./world.mjs";
import { ROOT } from "./fake-engine.mjs";

const manifest = (w) => w.json(join(w.places.state, "manifest.json"));
const secrets = (w) => readFileSync(join(w.places.state, "secrets.json"), "utf8");
const stopped = async (w, it) => { assert.equal(await w.command("stop").exit, 0); return it.exit; };
const failed = async (w, pattern, options) => { const it = w.command("start", options); assert.equal(await it.exit, 1, it.output); assert.match(it.output, pattern); assert.doesNotMatch(it.output, /Ready after/); return it; };
const CHANGING = /^(volume create|up|roles create|roles repeat|migrator ran|containers stop)$/;

test("S1: a first setup writes the complete state before the volume and ends as ready", async (t) => {
  const w = createWorld(t, { hold: ["volume create"] }), it = w.command("start");
  await until(() => w.events().includes("held volume create"), "volume step");
  assert.equal(manifest(w).phase, "initializing"); // complete before the volume exists
  assert.ok(secrets(w).length > 100);
  assert.deepEqual(readdirSync(w.places.state).sort(), ["api-keys", "manifest.json", "outbound-keys", "secrets.json"]);
  w.set({ hold: [] });
  await until(() => /Ready after/.test(it.output), "ready");
  assert.equal(manifest(w).phase, "ready");
  assert.deepEqual(manifest(w).keyFiles["api-keys"], ["key-1.xml"]);
  assert.equal(w.read().volume, manifest(w).instanceId);
  assert.equal(await stopped(w, it), 0);
});

test("S2: a crash in any step of the first setup resumes with the same secrets", async (t) => {
  for (const step of ["volume create", "up", "roles create", "roles verify", "stamp", "check api", "check worker"]) {
    const w = createWorld(t, { hold: [step] }), first = w.command("start");
    await until(() => w.events().includes(`held ${step}`), step);
    const before = secrets(w), id = manifest(w).instanceId;
    first.child.kill("SIGKILL");
    w.set({ hold: [] });
    const second = await w.ready();
    assert.equal(secrets(w), before, step);
    assert.equal(manifest(w).instanceId, id);
    assert.equal(manifest(w).phase, "ready");
    await stopped(w, second);
  }
});

test("S2: before the state is complete, nothing is left but an unused temporary directory", async (t) => {
  const w = createWorld(t);
  const it = await w.ready();
  await stopped(w, it);
  assert.deepEqual(readdirSync(w.places.dev).filter((n) => n.startsWith(".")), []);
});

test("S3, S4, S5, S8: a mismatch stops before any changing command", async (t) => {
  for (const [name, prepare] of [
    ["volume without state", (w) => w.set({ volume: "99999999-2222-3333-4444-555555555555" })],
    ["unknown", (w) => w.set({ volume: "unknown" })],
  ]) {
    const w = createWorld(t);
    prepare(w);
    await failed(w, /Saved local state/);
    assert.deepEqual(w.events().filter((e) => CHANGING.test(e)), [], name);
    assert.equal(existsSync(w.places.state), false);
  }
  const w = createWorld(t);
  await stopped(w, await w.ready());
  const kept = secrets(w), volume = w.read().volume;
  for (const other of [null, "99999999-2222-3333-4444-555555555555"]) {
    w.clear();
    w.set({ volume: other });
    await failed(w, /Saved local state/);
    assert.deepEqual(w.events().filter((e) => CHANGING.test(e)), []);
    assert.equal(secrets(w), kept);
  }
  w.set({ volume });
  await stopped(w, await w.ready());
});

test("S4: a volume that somebody creates between check and creation is not taken", async (t) => {
  const w = createWorld(t, { stolen: "99999999-2222-3333-4444-555555555555" });
  await failed(w, /not ours/);
  assert.ok(!w.events().includes("up"));
});

test("S7, K1, K2: key files are recorded at once; a lost key is never replaced", async (t) => {
  const w = createWorld(t);
  const it = await w.ready();
  writeFileSync(join(w.places.state, "api-keys", "key-2.xml"), "<key/>", { mode: 0o600 });
  await until(() => manifest(w).keyFiles["api-keys"].length === 2, "rotation recorded");
  await stopped(w, it);

  // K2: an email key that was created but not recorded before a crash, with queued emails: healthy.
  writeFileSync(join(w.places.state, "outbound-keys", "key-9.xml"), "<key/>", { mode: 0o600 });
  w.set({ messages: 3 });
  await stopped(w, await w.ready());
  assert.deepEqual(manifest(w).keyFiles["outbound-keys"], ["key-9.xml"]);

  // K1: a recorded API key is gone.
  rmSync(join(w.places.state, "api-keys", "key-1.xml"));
  w.clear();
  await failed(w, /recorded key file in "api-keys"/);
  assert.ok(!w.events().some((e) => /api key created|api ran/.test(e)));
});

test("K1: queued emails without any email key stop the start; the API key is recorded before the Portal starts", async (t) => {
  const w = createWorld(t);
  await stopped(w, await w.ready());
  w.set({ messages: 1 });
  w.clear();
  await failed(w, /queued emails, but the key/);
  assert.ok(!w.events().some((e) => /api ran/.test(e)));

  const early = createWorld(t, { hold: ["check portal"] }), it = early.command("start");
  await until(() => early.events().includes("held check portal"), "Portal step");
  assert.deepEqual(manifest(early).keyFiles["api-keys"], ["key-1.xml"]);
  assert.equal(manifest(early).phase, "ready");
  early.set({ hold: [] });
  await until(() => /Ready after/.test(it.output), "ready");
});

test("database roles: later starts only read; a changed script runs without passwords; a mismatch stops", async (t) => {
  const w = createWorld(t);
  await stopped(w, await w.ready());
  w.clear();
  await stopped(w, await w.ready());
  assert.ok(w.events().includes("roles verify") && !w.events().some((e) => /roles (create|repeat)/.test(e)));
  w.set({ script: "changed" });
  w.clear();
  await stopped(w, await w.ready());
  assert.ok(w.events().includes("roles repeat") && !w.events().includes("roles create"));
  w.set({ passwords: "other" });
  w.clear();
  await failed(w, /saved password of docrelay_app/);
  assert.ok(!w.events().includes("migrator ran"));
});

test("R1: every check must succeed; each failure ends without ready and leaves nothing running", async (t) => {
  for (const step of ["checks", "up", "sql", "roles verify", "check api", "check worker", "check portal", "check marketing"]) {
    const w = createWorld(t, { faults: { [step]: true }, limits: { api: 200, worker: 200, web: 200 } });
    await failed(w, step === "sql" ? /database is missing/ : /The environment stops/);
    assert.deepEqual(await w.alive(), [], step);
    assert.notEqual(w.info().phase, "ready");
    assert.equal(w.json(join(w.places.run, "lock.1")).released, true);
  }
});

test("T1: a warning about certificate trust or an unknown certificate stops the start", async (t) => {
  for (const certificate of [{ status: "WARN", detail: "only some programs trust it", fix: "x", blocksStart: true, fingerprint: "F" }, { status: "WARN", detail: "could not be checked", fix: "x", blocksStart: true }, { status: "FAIL", detail: "not trusted", fix: "x" }, { status: "PASS", detail: "?" }]) {
    const w = createWorld(t, { certificate: { label: "HTTPS certificate", ...certificate } });
    await failed(w, /certificate/i);
    assert.deepEqual(w.events().filter((e) => CHANGING.test(e)), []);
  }
});

test("R5, M1, M2: foreign sessions, a newer database and a failing Migrator stop before the applications", async (t) => {
  for (const [change, pattern, migrated] of [[{ sessions: [{ role: "docrelay_app", application: "old" }] }, /Another process uses this database \(docrelay_app\)/, false],
    [{ unknown: ["20990101000000_Newer"] }, /newer than this checkout/, false], [{ migratorExit: 1 }, /Migrator failed \(exit code 1\)/, true], [{ migratorExit: 2 }, /Migrator failed \(exit code 2\)/, true]]) {
    const w = createWorld(t, change);
    await failed(w, pattern);
    assert.equal(w.events().includes("migrator ran"), migrated);
    assert.ok(!w.events().some((e) => / ran \d+$/.test(e)));
  }
});

test("a failing build shows compiler errors only; a failure keeps containers that ran before", async (t) => {
  const w = createWorld(t, { buildExit: 1 });
  const it = await failed(w, /build failed/);
  assert.match(it.output, /error CS1002/);
  assert.ok(w.events().includes("containers stop"));
  const kept = createWorld(t);
  const first = await kept.ready();
  await stopped(kept, first);
  kept.set({ up: true, faults: { "check api": true }, limits: { api: 200 } });
  kept.clear();
  await failed(kept, /The environment stops/);
  assert.ok(!kept.events().includes("containers stop"));
});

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

test("GU12: a Portal that refuses everybody is degraded, never ready", async (t) => {
  const never = createWorld(t, { edgeAnswers: false, limits: { edge: 400 } });
  await failed(never, /Not everything is healthy: portal/);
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
  const { symlinkSync } = await import("node:fs");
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
  rmSync(join(w.places.run, "1", "config"), { recursive: true });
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
    assert.equal(w.events().filter((e) => e === "containers stop").length, step === "checks" ? 0 : 1, step); // nothing was started before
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
  const running = await w.ready();
  const third = w.command("start");
  assert.equal(await third.exit, 0, third.output);
  assert.match(third.output, /already runs[\s\S]*ready/);
  assert.equal(w.events().filter((e) => /^api ran/.test(e)).length, 2);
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
  writeFileSync(path, JSON.stringify({ ...info, monitorAt: Date.now() }));
  assert.equal(await w.command("status").exit, 0);
  for (const name of ["api", "worker", "portal", "marketing", "edge"]) {
    const record = join(w.places.run, "1", "processes.json"), saved = readFileSync(record, "utf8"), changed = JSON.parse(saved);
    changed.children[name].leader.start = "another start";
    writeFileSync(record, JSON.stringify(changed));
    const status = w.command("status");
    assert.equal(await status.exit, 1, name);
    writeFileSync(record, saved);
  }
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
