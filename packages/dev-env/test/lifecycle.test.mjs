import test from "node:test";
import assert from "node:assert/strict";
import { chmodSync, existsSync, mkdirSync, readFileSync, readdirSync, rmSync, symlinkSync, writeFileSync } from "node:fs";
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

test("S2: an abandoned, incomplete state directory is never used; other hidden files stay", async (t) => {
  const w = createWorld(t);
  mkdirSync(w.places.dev, { recursive: true, mode: 0o700 });
  mkdirSync(join(w.places.dev, ".test.new-0123456789ab"), { mode: 0o700 }); // a crash while the state was written
  writeFileSync(join(w.places.dev, ".test.new-0123456789ab", "secrets.json"), "half");
  mkdirSync(join(w.places.dev, ".test.new-mine"), { mode: 0o700 });
  await stopped(w, await w.ready());
  assert.deepEqual(readdirSync(w.places.dev).filter((n) => n.startsWith(".")), [".test.new-mine"]);
  assert.ok(!secrets(w).includes("half"));
});

test("S9, S10, S11: an unsafe directory stops start and stop before anything is written", async (t) => {
  for (const [name, spoil] of [["link", (w) => { mkdirSync(join(w.dir, "real"), { mode: 0o700 }); symlinkSync(join(w.dir, "real"), w.places.state); }], ["readable", (w) => { mkdirSync(w.places.state, { mode: 0o755 }); chmodSync(w.places.state, 0o755); }],
    ["parent", (w) => chmodSync(w.places.root, 0o775)], ["build", (w) => { mkdirSync(w.places.build); chmodSync(w.places.build, 0o755); }]]) {
    const w = createWorld(t);
    mkdirSync(w.places.dev, { recursive: true, mode: 0o700 });
    spoil(w);
    const before = readdirSync(w.dir, { recursive: true }).sort();
    for (const command of ["start", "stop"]) { const it = w.command(command); assert.equal(await it.exit, 1, name); assert.match(it.output, /Fix: /); }
    assert.deepEqual(readdirSync(w.dir, { recursive: true }).sort(), before, name);
    assert.deepEqual(w.events(), []);
  }
});

test("a state directory that only Finder has touched is still a first setup", async (t) => {
  const w = createWorld(t);
  mkdirSync(w.places.state, { recursive: true, mode: 0o700 });
  for (const p of [w.places.root, w.places.dev]) chmodSync(p, 0o700);
  writeFileSync(join(w.places.state, ".DS_Store"), "x");
  await stopped(w, await w.ready());
  assert.ok(existsSync(join(w.places.state, "secrets.json")));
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
  for (const step of ["checks", "up", "exists", "roles verify", "check api", "check worker", "check portal", "check marketing"]) {
    const w = createWorld(t, { faults: { [step]: true }, limits: { api: 200, worker: 200, web: 200 } });
    await failed(w, step === "exists" ? /did not answer/ : /The environment stops/);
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

test("an existing database is changed only after every check that can refuse it", async (t) => {
  const w = createWorld(t);
  await stopped(w, await w.ready());
  for (const refusal of [{ messages: 1 }, { sessions: [{ role: "docrelay_app", application: "old" }] }, { unknown: ["20990101000000_Newer"] }, { passwords: "other" }]) {
    const saved = w.read();
    w.set({ script: "changed", ...refusal });
    w.clear();
    await failed(w, /The environment stops/);
    assert.ok(!w.events().some((e) => /roles (repeat|create)|migrator/.test(e)), JSON.stringify(refusal));
    w.set({ messages: 0, sessions: [], unknown: [], passwords: saved.passwords });
  }
  w.clear();
  await stopped(w, await w.ready());
  const order = ["roles compare", "roles repeat", "roles verify"].map((e) => w.events().indexOf(e));
  assert.ok(order[0] >= 0 && order[0] < order[1] && order[1] < order[2]);
});

test("only the server's own answer means a missing database, and an existing one is never called unfinished", async (t) => {
  const w = createWorld(t);
  await stopped(w, await w.ready());
  for (const [exists, pattern] of [[null, /PostgreSQL did not answer/], [false, /no longer contains the database/]]) {
    w.set({ exists });
    const it = await failed(w, pattern);
    assert.match(it.output, /Do not delete anything/);
    assert.doesNotMatch(it.output, /interrupted/);
  }
  const fresh = createWorld(t, { exists: false });
  assert.match((await failed(fresh, /first setup of the database was interrupted/)).output, /Recovery/);
  // The image's first start runs a temporary server without the database for a moment.
  const late = createWorld(t, { existsAfter: 1 });
  await stopped(late, await late.ready());
});

test("R5: a process that connects during the build is noticed before the migrations", async (t) => {
  const w = createWorld(t, { hold: ["stamp"] }), it = w.command("start");
  await until(() => w.events().includes("held stamp"), "build");
  w.set({ sessions: [{ role: "docrelay_app", application: "old" }], hold: [] });
  assert.equal(await it.exit, 1);
  assert.match(it.output, /Another process uses this database/);
  assert.ok(!w.events().includes("migrator ran"));
});

test("B2: when Docker does not answer or refuses, nobody says stopped", async (t) => {
  // The supervisor could not stop the containers.
  const w = createWorld(t), it = await w.ready();
  w.set({ faults: { containersStop: true } });
  const first = w.command("stop");
  assert.equal(await first.exit, 1);
  assert.doesNotMatch(first.output, /Stopped\. Your data/);
  assert.equal(await it.exit, 1);
  assert.match(it.output, /Containers still running: docrelay-test-postgres-1, docrelay-test-mailpit-1/);
  assert.match(it.output, /Not everything is stopped/);
  assert.doesNotMatch(it.output, /\nStopped\./);
  // Then Docker does not answer at all: neither dev:stop nor dev:status may claim anything.
  w.set({ noDocker: true });
  const second = w.command("stop"), status = w.command("status");
  assert.equal(await second.exit, 1);
  assert.match(second.output, /Docker does not answer/);
  assert.doesNotMatch(second.output, /Stopped\.|Nothing runs/);
  assert.equal(await status.exit, 1);
  assert.match(status.output, /unknown/);
  w.set({ noDocker: false, faults: {} });
  assert.equal(await w.command("stop").exit, 0);
  assert.equal(w.read().up, false);

  // Without any saved state there is nothing to claim about.
  const fresh = createWorld(t, { noDocker: true });
  assert.equal(await fresh.command("stop").exit, 0);
});

test("B2: after a crash, a silent Docker is no success either", async (t) => {
  const w = createWorld(t), it = await w.ready();
  it.child.kill("SIGKILL");
  await until(async () => (await w.alive()).length === 0, "applications gone");
  w.set({ noDocker: true });
  const stop = w.command("stop");
  assert.equal(await stop.exit, 1);
  assert.doesNotMatch(stop.output, /Stopped\. Your data/);
});

test("a Docker command of a killed start is ended too, so nothing appears after Stopped", async (t) => {
  const w = createWorld(t, { slowUp: 2_500 }), it = w.command("start");
  await until(() => w.events().includes("compose works"), "Docker command");
  it.child.kill("SIGKILL");
  await it.exit;
  const status = w.command("status");
  assert.equal(await status.exit, 1);
  const stop = w.command("stop");
  assert.equal(await stop.exit, 0, stop.output);
  assert.match(stop.output, /left behind: docker compose/);
  await new Promise((r) => setTimeout(r, 2_800));
  assert.notEqual(w.read().up, true);
  assert.equal(await w.command("status").exit, 3);
});

test("containers of another saved state are neither stopped nor counted as ours", async (t) => {
  const w = createWorld(t);
  await stopped(w, await w.ready());
  const own = w.read().containers;
  w.set({ up: true, containers: "99999999-2222-3333-4444-555555555555" });
  const stop = w.command("stop"), status = w.command("status");
  assert.equal(await stop.exit, 1);
  assert.equal(w.read().up, true);
  assert.equal(await status.exit, 1);
  assert.doesNotMatch(status.output, /up {4}PostgreSQL/);
  w.set({ containers: own });
  assert.equal(await w.command("stop").exit, 0);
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
    assert.equal(w.events().filter((e) => e === "containers stop").length, 1, step);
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
