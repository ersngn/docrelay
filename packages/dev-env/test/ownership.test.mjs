// The run record decides where start, stop and status look; Docker and the system decide what really runs. (Owner decision, round 4)
import test from "node:test";
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { chmodSync, existsSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { startHost } from "../src/host-client.mjs";
import { isAlive, processTable } from "../src/identity.mjs";
import { lookAtTarget, resolveOwnership } from "../src/outcome.mjs";
import { createReader } from "../src/reader.mjs";
import { allRuns } from "../src/runs.mjs";
import { isLastingWriteProblem, writeAdvice } from "../src/write.mjs";
import { run } from "../src/run.mjs";
import { INSTANCE } from "./fake-engine.mjs";
import { fail, fakeRun, reply } from "./helpers.mjs";
import { createWorld, sleep, table, until } from "./world.mjs";

const [POSTGRES] = INSTANCE.containers, SAYS_STOPPED = /(^|\n)(Stopped\.|Nothing runs\.)/, OTHER_ID = "99999999-2222-3333-4444-555555555555";
const record = (w, n = w.current()) => w.json(join(w.places.run, `lock.${n}`));
/** Supervisor and host end without a chance to react; the applications stay. */
async function crashBoth(w, it) {
  process.kill(w.host().pid, "SIGSTOP"); it.child.kill("SIGKILL"); process.kill(w.host().pid, "SIGKILL"); await it.exit;
}
/** Neither stop nor status may claim an end. Returns the output of stop. */
async function admits(w, pattern) {
  const stop = w.command("stop"), code = await stop.exit, status = w.command("status");
  assert.equal(code, 1, stop.output);
  assert.match(stop.output, pattern);
  assert.doesNotMatch(stop.output, SAYS_STOPPED);
  assert.equal(await status.exit, 1, status.output);
  assert.doesNotMatch(status.output, /environment: (stopped$|ready)/m);
  return stop.output;
}
const cleanEnd = async (w) => { const stop = w.command("stop"); assert.equal(await stop.exit, 0, stop.output); assert.equal(await w.command("status").exit, 3); assert.deepEqual([w.read().up ?? false, await w.alive()], [false, []]); };

test("the record names engine, instance and volume before anything is created, holds no secret, and is closed last", async (t) => {
  const w = createWorld(t, { hold: ["volume create"] }), it = w.command("start");
  await until(() => w.events().includes("held volume create"), "volume step");
  const { instanceId } = w.json(join(w.places.state, "manifest.json")), docker = { endpoint: "unix:///fake.sock", engineId: "ENGINE-A", instanceId, volume: "intended" };
  assert.deepEqual([record(w).docker, record(w).processes, record(w).released], [docker, true, false]);
  w.set({ hold: [] });
  await until(() => /Ready after/.test(it.output), "ready");
  assert.deepEqual(record(w).docker, { ...docker, volume: "present" });
  const secret = JSON.parse(readFileSync(join(w.places.state, "secrets.json"), "utf8")), all = ["lock.1", "1/processes.json", "1/commands.json", "1/host.json", "1/run.json"].map((f) => readFileSync(join(w.places.run, f), "utf8")).join();
  for (const value of [secret.postgresAdmin, ...Object.values(secret.roles), secret.verificationKey, readFileSync(join(w.places.run, "1/config/edge-key"), "utf8")]) assert.ok(!all.includes(value));
  w.set({ hold: ["containers stop"] });
  it.child.kill("SIGINT");
  await until(() => w.events().includes("held containers stop"), "last step");
  assert.equal(record(w).released, false);
  w.set({ hold: [] });
  assert.equal(await it.exit, 0);
  assert.equal(record(w).released, true);
});

test("the original engine does not answer: unknown, the applications end nevertheless, and the record waits for it", async (t) => {
  const w = createWorld(t), it = await w.ready();
  w.set({ context: "unix:///other.sock", others: [POSTGRES], gone: ["unix:///fake.sock"] });
  it.child.kill("SIGINT");
  assert.equal(await it.exit, 1);
  assert.match(it.output, /It is not known whether everything is stopped\.[\s\S]*Docker does not answer/);
  assert.deepEqual([await w.alive(), record(w).released], [[], false]);
  await admits(w, /Docker does not answer/);
  const start = w.command("start"); // the other engine is no way around it
  assert.equal(await start.exit, 1);
  assert.match(start.output, /still open on another Docker engine/);
  assert.ok(!w.events().some((e) => e.includes("other.sock")));
  w.set({ gone: [] }); // the context still points elsewhere
  await cleanEnd(w);
});

test("another engine at the same address: nothing on it is stopped, and nobody says stopped", async (t) => {
  for (const crash of [false, true]) {
    const w = createWorld(t), it = await w.ready();
    if (crash) await crashBoth(w, it);
    w.set({ engineId: "ENGINE-Z" });
    w.clear();
    if (!crash) { it.child.kill("SIGINT"); assert.equal(await it.exit, 1); assert.match(it.output, /Another Docker engine answers/); assert.doesNotMatch(it.output, SAYS_STOPPED); }
    await admits(w, /Another Docker engine answers at the address[\s\S]*left alone/);
    assert.ok(!w.events().includes("containers stop"));
    assert.equal(w.read().up, true);
    assert.equal(await w.command("start").exit, 1);
    w.set({ engineId: "ENGINE-A" });
    await cleanEnd(w);
  }
});

test("a missing or foreign volume on the right engine: our containers stop, but the end stays unknown", async (t) => {
  for (const volume of [null, OTHER_ID]) {
    const w = createWorld(t), it = await w.ready(), own = w.read().volume;
    w.set({ volume });
    it.child.kill("SIGINT");
    assert.equal(await it.exit, 1);
    assert.match(it.output, /not known whether everything[\s\S]*database volume of this environment is not on this Docker engine/);
    assert.equal(w.read().up, false);
    await admits(w, /database volume/);
    assert.equal(await w.command("start").exit, 1);
    assert.equal(w.read().volume, volume); // never created again or taken over
    w.set({ volume: own });
    await cleanEnd(w);
  }
});

test("an interrupted first setup is not repeated on another engine", async (t) => {
  const w = createWorld(t, { hold: ["up"] }), it = w.command("start");
  await until(() => w.events().includes("held up"), "container step");
  it.child.kill("SIGINT");
  w.set({ hold: [] });
  assert.equal(await it.exit, 0, it.output);
  w.set({ context: "unix:///other.sock" });
  w.clear();
  const start = w.command("start");
  assert.equal(await start.exit, 1);
  assert.match(start.output, /interrupted setup belongs to another Docker engine/);
  assert.ok(!w.events().some((e) => /volume create|up|stop at/.test(e)));
  w.set({ context: null });
  const again = await w.ready();
  again.child.kill("SIGINT");
  assert.equal(await again.exit, 0);
});

test("damaged or missing records after a crash: refused and said, nothing guessed, nothing foreign signalled", async (t) => {
  const garbage = '{"children":{"api":{"leader":{"pid":';
  const cases = [["processes.json", garbage], ["processes.json", "{}"], ["processes.json", '{"children":{"api":{"leader":{"pid":1},"members":[]}}}'], ["processes.json", null], ["commands.json", null], ["commands.json", "[]"], ["host.json", "x"], ["host.json", null], [".", null], ["lock", garbage], ["lock", "{}"], ["lock", "x-engine"]];
  for (let i = 0; i < cases.length; i += 4) await Promise.all(cases.slice(i, i + 4).map(async ([file, content]) => {
    const w = createWorld(t), it = await w.ready(), folder = join(w.places.run, "1"), path = file === "lock" ? join(w.places.run, "lock.1") : join(folder, file), what = `${file} ${content}`;
    await crashBoth(w, it);
    const alive = await w.alive(), kept = new Map(["processes.json", "commands.json", "host.json"].map((f) => [f, readFileSync(join(folder, f), "utf8")])), lock = readFileSync(join(w.places.run, "lock.1"), "utf8");
    assert.ok(alive.length >= 5);
    if (content === "x-engine") writeFileSync(path, JSON.stringify({ ...JSON.parse(lock), docker: { ...JSON.parse(lock).docker, endpoint: "tcp://10.0.0.1:2375" } })); // never contacted
    else if (content === null) rmSync(path, { recursive: true }); else writeFileSync(path, content);
    const said = await admits(w, /damaged or incomplete|is damaged/);
    assert.ok(!said.includes("10.0.0.1"));
    const start = w.command("start");
    assert.equal(await start.exit, 1, what);
    assert.match(start.output, /damaged|cannot be identified/, what);
    assert.doesNotMatch(start.output, /Ready after/);
    if (file === "lock") assert.deepEqual((await w.alive()).length, alive.length, what); // without the lock's content nothing is touched at all
    // The original content comes back: everything is found and ended.
    if (file === "lock") writeFileSync(path, lock);
    else { if (file === ".") return; for (const [f, text] of kept) writeFileSync(join(folder, f), text); }
    const stop = w.command("stop");
    assert.equal(await stop.exit, 0, `${what}\n${stop.output}`);
    assert.deepEqual([await w.alive(), w.read().up], [[], false], what);
  }));
});

test("a damaged record of an older run is not forgotten because a newer run ended well", async (t) => {
  const w = createWorld(t), it = await w.ready();
  it.child.kill("SIGINT");
  assert.equal(await it.exit, 0);
  writeFileSync(join(w.places.run, "lock.2"), readFileSync(join(w.places.run, "lock.1"), "utf8").replace('"run":1', '"run":2'));
  writeFileSync(join(w.places.run, "lock.1"), "{");
  await admits(w, /damaged or incomplete/);
  const start = w.command("start");
  assert.equal(await start.exit, 1);
  assert.match(start.output, /record of an earlier run is damaged/);
  assert.ok(existsSync(join(w.places.run, "lock.1")));
});

test("all records gone while a saved state exists: unknown instead of nothing, also at the second question", async (t) => {
  const w = createWorld(t), it = await w.ready();
  await crashBoth(w, it);
  const started = w.events().filter((e) => / ran \d+$/.test(e)).map((e) => Number(e.split(" ").at(-1)));
  rmSync(w.places.run, { recursive: true });
  for (let i = 0; i < 2; i++) await admits(w, /records of earlier runs are missing/);
  const now = await table();
  assert.ok(started.filter((pid) => now.has(pid)).length >= 5, "not one of them was signalled");
  for (const pid of started) try { process.kill(pid, "SIGKILL"); } catch { /* the Migrator ended itself */ }
});

test("an interrupted update of the record leaves the old one valid", async (t) => {
  const w = createWorld(t), it = await w.ready();
  for (const [dir, name] of [[w.places.run, ".lock.1.0123456789ab"], [join(w.places.run, "1"), ".processes.json.0123456789ab"], [join(w.places.run, "1"), ".commands.json.0123456789ab"]]) writeFileSync(join(dir, name), '{"children":{"x"');
  assert.equal(await w.command("status").exit, 0);
  await crashBoth(w, it);
  await cleanEnd(w);
});

test("a supervisor killed at any moment of a start: the next stop finds everything", async (t) => {
  const moments = [60, 90, 120, 150, 180, 210, 240, 280, 320, 380, 450, 550];
  for (let i = 0; i < moments.length; i += 6) await Promise.all(moments.slice(i, i + 6).map(async (moment) => {
    const w = createWorld(t), it = w.command("start");
    await sleep(moment);
    it.child.kill("SIGKILL");
    await it.exit;
    const stop = w.command("stop");
    assert.equal(await stop.exit, 0, `${moment} ms\n${stop.output}`);
    assert.deepEqual([await w.alive(), w.read().up ?? false], [[], false], `${moment} ms`);
    assert.equal(await w.command("status").exit, 3);
  }));
});

test("reused process ids: a foreign process with a recorded id, or in a group with a recorded number, is never signalled", async (t) => {
  const w = createWorld(t), it = await w.ready();
  await crashBoth(w, it);
  // A foreign group whose leader has ended: its number stands in the record, but nothing proves that it is ours.
  const leader = spawn(process.execPath, ["-e", "require('child_process').spawn(process.execPath,['-e','setInterval(()=>{},1e3)'],{stdio:'ignore'}).unref();setTimeout(()=>process.exit(),300)"], { detached: true, stdio: "ignore" });
  await new Promise((r) => leader.once("exit", r));
  const member = await until(async () => [...(await table()).values()].find((p) => p.pgid === leader.pid), "foreign member");
  const other = spawn(process.execPath, ["-e", "setInterval(()=>{},1e3)"], { detached: true, stdio: "ignore" });
  t.after(() => { for (const pid of [member.pid, other.pid]) try { process.kill(pid, "SIGKILL"); } catch { /* gone */ } });
  const file = join(w.places.run, "1", "processes.json"), saved = w.json(file), now = await table(), old = (pid, pgid) => ({ pid, pgid, uid: process.getuid(), start: "Mon Jan 1 00:00:00 2001" });
  writeFileSync(file, JSON.stringify({ children: { ...saved.children, "build-api": { leader: old(leader.pid, leader.pid), members: [old(leader.pid, leader.pid)] }, "build-worker": { leader: old(other.pid, other.pid), members: [old(other.pid, other.pid), old(member.pid, member.pgid)] } } }));
  await admits(w, new RegExp(`may belong to build-api \\(PID ${member.pid}\\) could not be proven`));
  const after = await table();
  for (const pid of [member.pid, other.pid]) assert.ok(isAlive(now.get(pid) ?? member, after), "untouched");
  process.kill(member.pid, "SIGKILL");
  await until(async () => !(await table()).has(member.pid), "gone");
  await cleanEnd(w);
  assert.ok((await table()).has(other.pid));
});

test("a process host that hangs is ended after its limit, and its applications are found through the record", async (t) => {
  const w = createWorld(t, { limits: { hostAnswer: 300, stop: { edge: 300, web: 300, hosts: 300, orphans: 300 } } }), it = await w.ready();
  process.kill(w.host().pid, "SIGSTOP");
  it.child.kill("SIGINT");
  assert.equal(await it.exit, 0, it.output);
  assert.match(it.output, SAYS_STOPPED);
  assert.deepEqual([await w.alive(), isAlive(w.host(), await table()), w.read().up], [[], false, false]);
});

test("a process host that hangs without its supervisor is ended by dev:stop, and its applications as well", async (t) => {
  const w = createWorld(t, { limits: { otherRun: 700, stop: { edge: 300, web: 300, hosts: 300, orphans: 300 } } }), it = await w.ready(), host = w.host();
  process.kill(host.pid, "SIGSTOP");
  it.child.kill("SIGKILL");
  await it.exit;
  const stop = w.command("stop");
  assert.equal(await stop.exit, 0, stop.output);
  assert.match(stop.output, new RegExp(`process host \\(PID ${host.pid}\\) does not answer any more and is ended[\\s\\S]*Stopped\\. Your data stays`));
  assert.deepEqual([await w.alive(), isAlive(host, await table()), w.read().up], [[], false, false]);
});

test("a record that another command closes while it is read is no damaged one", async (t) => {
  const w = createWorld(t), it = await w.ready();
  it.child.kill("SIGINT");
  await it.exit;
  const now = await table(), text = readFileSync(join(w.places.run, "lock.1"), "utf8");
  let reads = 0;
  writeFileSync(join(w.places.run, "lock.2"), text.replace('"run":1', '"run":2'));
  const racing = { ...w.places, get run() { reads += 1; if (reads === 2) rmSync(join(w.places.run, "lock.2")); return w.places.run; } }; // after the listing
  assert.deepEqual(allRuns(racing, now).map((run) => [run.number, run.damaged]), [[1, false]]);
});

test("a stop without its lock gives way to a start that began meanwhile, and then ends that one", async (t) => {
  const w = createWorld(t, { apps: { worker: { ignoreTerm: true } }, limits: { recovery: 2_500 } }), it = await w.ready();
  await crashBoth(w, it);
  w.fullDisk(true);
  const stop = w.command("stop");
  await until(() => /No file can be written/.test(stop.output) && w.events().includes("api stopped"), "stop at work without the lock");
  w.set({ apps: {} });
  w.fullDisk(false);
  const start = w.command("start");
  assert.equal(await stop.exit, 1, stop.output); // the Worker of the crashed run had to be killed, by one of the two
  await start.exit;
  assert.match(stop.output, /Stopping the DocRelay development environment/, stop.output); // it followed the new run
  assert.match(stop.output, SAYS_STOPPED);
  assert.deepEqual([await w.alive(), w.read().up], [[], false]); // true when it was said
  await cleanEnd(w);
});

test("a stop without its lock changes no container when it cannot see whether another run began", async (t) => {
  const w = createWorld(t, { apps: { worker: { ignoreTerm: true } }, limits: { recovery: 1_500 } }), it = await w.ready();
  await crashBoth(w, it);
  w.clear();
  w.fullDisk(true);
  const stop = w.command("stop");
  await until(() => w.events().includes("api stopped"), "stop at work without the lock");
  w.set({ noTable: true });
  assert.equal(await stop.exit, 1);
  assert.match(stop.output, /could not be listed[^\n]*Nothing more was stopped/);
  assert.deepEqual([w.events().includes("containers stop"), w.read().up], [false, true]);
  w.set({ noTable: false });
  w.fullDisk(false);
  const next = w.command("stop");
  await next.exit;
  await cleanEnd(w);
});

test("configuration files that cannot be removed keep the record open until they are", async (t) => {
  const w = createWorld(t), it = await w.ready(), folder = join(w.places.run, "1", "config");
  t.after(() => { if (existsSync(folder)) chmodSync(folder, 0o700); });
  chmodSync(folder, 0o500);
  it.child.kill("SIGINT");
  assert.equal(await it.exit, 1);
  assert.match(it.output, /could not be removed; the next command tries again[\s\S]*Stopped\.[^\n]*\nThe run's record could not be closed/);
  assert.equal(record(w).released, false);
  assert.equal(await w.command("stop").exit, 1); // still not possible
  chmodSync(folder, 0o700);
  await cleanEnd(w);
  assert.equal(existsSync(folder), false);
});

test("a start without the records of earlier runs says so", async (t) => {
  const w = createWorld(t), it = await w.ready();
  assert.doesNotMatch(it.output, /records of earlier runs/);
  it.child.kill("SIGINT");
  await it.exit;
  rmSync(w.places.run, { recursive: true });
  const again = await w.ready();
  assert.match(again.output, /Note: The records of earlier runs are missing/);
  again.child.kill("SIGINT");
  assert.equal(await again.exit, 0);
});

test("which write problems concern every start as well, and what helps", () => {
  assert.deepEqual(["ENOSPC", "EROFS", "EACCES", "EMFILE", "EIO"].map((code) => isLastingWriteProblem({ code })), [true, true, true, false, false]);
  assert.match(writeAdvice({ code: "ENOSPC" }), /disk space/);
  assert.match(writeAdvice({ code: "EACCES" }), /permissions/);
  assert.doesNotMatch(writeAdvice({ code: "EMFILE" }), /disk space|permissions/);
});

test("the recorded engine is asked directly; a remote or empty answer establishes nothing", async () => {
  const id = OTHER_ID, target = { endpoint: "unix:///recorded.sock", engineId: "ENGINE-1", instanceId: id, volume: "closed" };
  const look = async (overrides, change = {}) => {
    const fake = fakeRun({ "docker context inspect": reply('"unix:///recorded.sock"\n'), "docker ps": reply(`${POSTGRES}\t${INSTANCE.project}\t${id}\t\tUp 1 minute (healthy)\n`), ...overrides });
    return { ...await lookAtTarget(createReader({ env: { DOCKER_CONTEXT: "elsewhere" }, run: fake.run, instance: INSTANCE, platform: process.platform }), { ...target, ...change }), calls: fake.calls.filter((c) => c.file === "docker") };
  };
  const good = await look({});
  assert.deepEqual([good.own, good.unknown], [[POSTGRES], null]);
  assert.ok(good.calls.every((c) => c.env.DOCKER_HOST === "unix:///recorded.sock" && !("DOCKER_CONTEXT" in c.env)));
  for (const overrides of [{ "docker info": reply('"ENGINE-2"\n') }, { "docker info": reply('""\n') }, { "docker info": fail() }, { "docker version": fail() }, { "docker ps": fail() }]) { const bad = await look(overrides); assert.deepEqual(bad.own, []); assert.ok(bad.unknown); }
  const remote = await look({ "docker context inspect": reply('"tcp://10.0.0.1:2375"\n') });
  assert.ok(remote.unknown && remote.calls.length === 1);
});

// ---- a full disk

const FULL = /(ENOSPC|cannot be saved|could not be written|could not be closed)/;

test("full disk during the start: in every phase an orderly end, exit 1, and a record that the next stop closes", async (t) => {
  const phases = ["checks", "volume create", "up", "roles create", "stamp", "check api", "check worker", "check portal", "check marketing"];
  for (let i = 0; i < phases.length; i += 3) await Promise.all(phases.slice(i, i + 3).map(async (phase) => {
    const w = createWorld(t, { hold: [phase], limits: { edge: 600, guardWindow: 1_500 } }), it = w.command("start");
    await until(() => w.events().includes(`held ${phase}`), phase);
    w.fullDisk(true);
    w.set({ hold: [] });
    assert.equal(await it.exit, 1, `${phase}\n${it.output}`);
    assert.match(it.output, FULL, phase);
    assert.doesNotMatch(it.output, /Ready after|    at /);
    assert.deepEqual([await w.alive(), w.read().up ?? false], [[], false], phase);
    w.fullDisk(false);
    assert.equal(await w.command("stop").exit, 0, phase);
    assert.equal(await w.command("status").exit, 3, phase);
  }));
});

test("full disk while running: forwarding is suspended; it resumes with space again, or everything ends in order after the window", async (t) => {
  const w = createWorld(t, { limits: { lease: 400, guardWindow: 1_500 } }), it = await w.ready();
  w.fullDisk(true);
  await until(() => /HTTPS forwarding is suspended/.test(it.output), "suspended");
  assert.match(it.output, /status cannot be saved \(ENOSPC\)/);
  assert.equal(await w.command("status").exit, 1);
  w.fullDisk(false);
  await until(() => /forwarding resumed/.test(it.output), "resumed");
  await until(async () => await w.command("status").exit === 0, "ready again");
  const volume = w.read().volume, secrets = readFileSync(join(w.places.state, "secrets.json"), "utf8");
  w.fullDisk(true);
  assert.equal(await it.exit, 1);
  assert.match(it.output, /could not be verified for[\s\S]*Stopped\. Your data stays\.\nThe run's record could not be closed/);
  assert.deepEqual([await w.alive(), w.read().up, w.read().volume, readFileSync(join(w.places.state, "secrets.json"), "utf8") === secrets], [[], false, volume, true]);
});

test("full disk during the shutdown: everything stops, exit 1 until the record can be closed", async (t) => {
  const w = createWorld(t), it = await w.ready();
  w.fullDisk(true);
  it.child.kill("SIGINT");
  assert.equal(await it.exit, 1);
  assert.match(it.output, /Stopped\. Your data stays\.\nThe run's record could not be closed/);
  assert.deepEqual([await w.alive(), w.read().up, record(w).released], [[], false, false]);
  const again = w.command("stop");
  assert.equal(await again.exit, 1);
  assert.match(again.output, /No file can be written \(ENOSPC\)[\s\S]*could not be closed/);
  assert.equal(await w.command("status").exit, 1);
  w.fullDisk(false);
  await cleanEnd(w);
});

test("full disk after a crash: dev:stop still ends what is provably ours; a start refuses", async (t) => {
  const w = createWorld(t), it = await w.ready();
  await crashBoth(w, it);
  w.fullDisk(true);
  const start = w.command("start");
  assert.equal(await start.exit, 1);
  assert.match(start.output, /did not start: its folder cannot be written \(ENOSPC\)/);
  assert.ok((await w.alive()).length >= 5);
  const stop = w.command("stop");
  assert.equal(await stop.exit, 1);
  assert.match(stop.output, /Stopped what a crashed run left behind[\s\S]*Stopped\. Your data stays\.[\s\S]*could not be closed/);
  assert.deepEqual([await w.alive(), w.read().up, record(w, 1).released], [[], false, false]);
  assert.deepEqual(readdirSync(w.places.run).filter((n) => n.startsWith(".")), [], "no temporary files stay");
  w.fullDisk(false);
  await cleanEnd(w);
});

test("a run folder that cannot be written, for the process host as well, never prevents the end", async (t) => {
  const w = createWorld(t, { limits: { guardWindow: 800 } }), it = await w.ready(), folder = join(w.places.run, "1");
  t.after(() => { if (existsSync(folder)) chmodSync(folder, 0o700); });
  chmodSync(folder, 0o500);
  chmodSync(join(folder, "config"), 0o500);
  assert.equal(await it.exit, 1);
  assert.doesNotMatch(it.output, /    at /); // no stack trace
  assert.deepEqual([await w.alive(), w.read().up], [[], false]);
  chmodSync(folder, 0o700);
  chmodSync(join(folder, "config"), 0o700);
  await cleanEnd(w);
});

test("the process host: no program runs without a saved identity, and a failed write after an end is no obstacle", async (t) => {
  const w = createWorld(t), directory = join(w.dir, "host"), marker = join(w.dir, "disk-full"), mark = join(w.dir, "ran");
  mkdirSync(directory);
  const host = await startHost({ directory, limits: { edge: 500, web: 500, hosts: 500, orphans: 300 }, env: { NODE_OPTIONS: `--import=${pathToFileURL(fileURLToPath(new URL("./full-disk.mjs", import.meta.url)))}`, DOCRELAY_TEST_DISK_FULL: marker } });
  t.after(() => host.kill());
  const service = { file: process.execPath, args: ["-e", "setInterval(()=>{},1e3)"], cwd: "/", env: {} };
  const { leader, exited } = await host.start({ name: "one", ...service });
  assert.deepEqual(w.json(join(directory, "processes.json")).children.one.leader, leader);
  w.fullDisk(true);
  const second = { ...service, file: "/usr/bin/touch", args: [mark] };
  await assert.rejects(host.start({ name: "two", ...second }), (error) => error.code === "ENOSPC"); // the intention cannot be saved
  w.fullDisk(1);
  await assert.rejects(host.start({ name: "three", ...second }), (error) => error.code === "ENOSPC"); // the intention can, the identity cannot
  assert.deepEqual(await host.stop(["one"], 500), []); // still answers
  await exited;
  await sleep(200);
  assert.equal(existsSync(mark), false);
  assert.ok(!(await processTable({ platform: process.platform, run })).has(leader.pid));
  w.fullDisk(false);
  // One that ignores the request is killed by the host itself, and named.
  const stubborn = await host.start({ name: "four", ...service, args: ["-e", "process.on('SIGTERM',()=>{});setInterval(()=>{},1e3)"] });
  await sleep(300);
  assert.deepEqual(await host.stop(["four"], 400), ["four"]);
  assert.ok(!(await processTable({ platform: process.platform, run })).has(stubborn.leader.pid));
  assert.deepEqual(w.json(join(directory, "processes.json")).children, {});
  // A helper that was recorded and then moved to its own session is still ours.
  const helper = join(w.dir, "helper"), script = `import os,time,signal;signal.signal(signal.SIGTERM,signal.SIG_IGN);open(${JSON.stringify(helper)},"w").write(str(os.getpid()));time.sleep(1.2);os.setsid();open(${JSON.stringify(helper)}+"-moved","w");time.sleep(60)`;
  const wanderer = await host.start({ name: "five", ...service, env: { PATH: process.env.PATH }, args: ["-e", `require('child_process').spawn("python3",["-c",${JSON.stringify(script)}],{stdio:"ignore"});setInterval(()=>{},1e3)`] });
  const pid = Number(await until(() => existsSync(helper) && readFileSync(helper, "utf8"), "helper"));
  await host.refresh();
  assert.ok(w.json(join(directory, "processes.json")).children.five.members.some((m) => m.pid === pid));
  await until(() => existsSync(`${helper}-moved`), "moved");
  assert.notEqual((await table()).get(pid).pgid, wanderer.leader.pid);
  assert.deepEqual(await host.stop(["five"], 600), ["five"]); // it ignores the request, so it is waited for and killed
  assert.ok(!(await table()).has(pid));
  await host.close();
});

test("the process host: a group number is no proof any more once the clean-up after the end is over", { skip: process.platform === "linux" }, async (t) => {
  // The process list fails (a stand-in `ps`) while an application ends, so its entry stays. Afterwards only a recorded member is ended.
  for (const recorded of [false, true]) {
    const w = createWorld(t), directory = join(w.dir, "host"), bin = join(w.dir, "bin"), broken = join(w.dir, "ps-fails"), mark = join(w.dir, "pid");
    for (const dir of [directory, bin]) mkdirSync(dir);
    writeFileSync(join(bin, "ps"), `#!/bin/sh\n[ -e "${broken}" ] && exit 1\nexec /bin/ps "$@"\n`, { mode: 0o700 });
    const host = await startHost({ directory, limits: { edge: 300, web: 300, hosts: 300, orphans: 300 }, env: { PATH: `${bin}:${process.env.PATH}` } });
    t.after(() => host.kill());
    const child = `const c=require('child_process').spawn(process.execPath,['-e','setInterval(()=>{},1e3)'],{stdio:'ignore'});require('fs').writeFileSync(${JSON.stringify(mark)},String(c.pid));process.on('SIGUSR2',()=>process.exit(0));setInterval(()=>{},1e3)`;
    const { leader, exited } = await host.start({ name: "job", file: process.execPath, args: ["-e", child], cwd: "/", env: {} });
    const pid = Number(await until(() => existsSync(mark) && readFileSync(mark, "utf8"), "member"));
    t.after(() => { try { process.kill(pid, "SIGKILL"); } catch { /* gone */ } });
    if (recorded) await host.refresh();
    writeFileSync(broken, "");
    process.kill(leader.pid, "SIGUSR2");
    await exited;
    rmSync(broken);
    assert.ok(w.json(join(directory, "processes.json")).children.job, "the entry stays");
    await host.stop(["job"], 300);
    assert.equal((await table()).get(pid)?.pgid, recorded ? undefined : leader.pid, recorded ? "proven by its record: ended" : "left alone; the supervisor reports it");
    await host.close();
  }
});

test("ownership is read from the records only: open runs first, then the latest engine, then nothing", (t) => {
  const w = createWorld(t);
  assert.deepEqual(resolveOwnership({ places: w.places, instance: INSTANCE, table: new Map() }), { runs: [], targets: [{ endpoint: undefined, engineId: null, instanceId: null, volume: "none" }], unknown: [] });
});
