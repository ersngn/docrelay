import test from "node:test";
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { existsSync, readdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { groupMembers, isAlive, processTable, provenMembers } from "../src/identity.mjs";
import { acquireLock, releaseLock } from "../src/lock.mjs";
import { checkPorts, listeners, parseProcNet } from "../src/ports.mjs";
import { recoverRun } from "../src/recovery.mjs";
import { latestRun, lockNumbers, ownProcessIds } from "../src/runs.mjs";
import { signalApplication, signalRecorded } from "../src/signal.mjs";
import { createExclusively, makeDirectory, writeNew } from "../src/write.mjs";
import { run } from "../src/run.mjs";
import { createWorld, sleep, table, until } from "./world.mjs";

const uid = process.getuid();
const APPS = ["api", "worker", "portal", "marketing", "edge"];
const prepare = (w) => { for (const p of [w.places.root, w.places.dev, w.places.run]) makeDirectory(p); };
/** A process of the test itself in its own group. */
async function foreign(t, script = "setInterval(()=>{},1e3)") {
  const child = spawn(process.execPath, ["-e", script], { detached: true, stdio: ["ignore", "pipe", "ignore"] });
  t.after(() => { try { process.kill(-child.pid, "SIGKILL"); } catch { /* gone */ } });
  return until(async () => (await table()).get(child.pid), "foreign process");
}

test("L1: of many simultaneous starters exactly one holds the lock, 50 rounds", async (t) => {
  const w = createWorld(t), now = await table(), self = now.get(process.pid);
  prepare(w);
  for (let round = 0; round < 50; round++) {
    // Each starter is a separate identity; the real race is on the files, so all of them run interleaved here.
    const tables = Array.from({ length: 6 }, () => async () => { await sleep(Math.random() * 3); return now; });
    const locks = await Promise.all(tables.map((get) => acquireLock({ places: w.places, table: get, checkout: "x", uid })));
    const holders = locks.filter((l) => !l.busy);
    assert.equal(holders.length, 1, `round ${round}`);
    assert.equal(lockNumbers(w.places)[0], holders[0].number);
    assert.deepEqual(latestRun(w.places, now).lock.supervisor, self);
    releaseLock(w.places, holders[0].number);
  }
});

test("L1: five commands started together: one starts, the others refuse", async (t) => {
  const w = createWorld(t, { hold: ["checks"] }), all = Array.from({ length: 5 }, () => w.command("start"));
  const codes = Promise.all(all.map((it) => Promise.race([it.exit, until(() => w.events().includes("held checks") && all.filter((x) => x.child.exitCode !== null).length === 4, "four refused").then(() => it.child.exitCode)])));
  assert.deepEqual((await codes).sort(), [1, 1, 1, 1, null]);
  assert.equal(w.events().filter((e) => e === "checks").length, 1);
});

test("L1: a starter that was overtaken between looking and creating gives up its number", async (t) => {
  const w = createWorld(t), now = await table();
  prepare(w);
  let reads = 0;
  // The third use of the folder is the creation; at that moment others have already come and gone, and one of them runs.
  const overtaken = { ...w.places, get run() { reads += 1; if (reads === 3) writeNew(join(w.places.run, "lock.7"), JSON.stringify({ run: 7, supervisor: now.get(process.pid), checkout: "winner", released: false })); return w.places.run; } };
  assert.equal((await acquireLock({ places: overtaken, table, checkout: "late", uid })).busy.lock.checkout, "winner");
  assert.deepEqual(lockNumbers(w.places), [7]);
});

test("L1: a lock file is created exactly once, with its full content", (t) => {
  const w = createWorld(t), path = join(w.dir, "lock.1");
  assert.deepEqual([createExclusively(path, "first"), createExclusively(path, "second")], [true, false]);
  assert.equal(readFileSync(path, "utf8"), "first");
  assert.deepEqual(readdirSync(w.dir).filter((n) => n.startsWith(".lock")), []);
});

test("old run folders are removed, except those of crashed runs", async (t) => {
  const w = createWorld(t), now = await table();
  prepare(w);
  const gone = { ...now.get(process.pid), start: "another start" };
  for (let n = 1; n <= 9; n++) { makeDirectory(join(w.places.run, String(n))); if (n === 2 || n === 9) writeNew(join(w.places.run, `lock.${n}`), JSON.stringify({ run: n, supervisor: gone, checkout: "x", released: n === 9 })); }
  const lock = await acquireLock({ places: w.places, table, checkout: "x" });
  assert.deepEqual([lock.number, lock.previous.map((run) => run.number)], [10, [2]]);
  assert.deepEqual(readdirSync(w.places.run).filter((n) => /^\d+$/.test(n)).map(Number).sort((a, b) => a - b), [2, 6, 7, 8, 9, 10]);
});

test("L1: a slow starter cannot win with an old number", async (t) => {
  const w = createWorld(t), now = await table();
  prepare(w);
  let release;
  const slow = acquireLock({ places: w.places, checkout: "slow", uid, table: () => new Promise((r) => { release = () => r(now); }) });
  for (let i = 0; i < 3; i++) { const l = await acquireLock({ places: w.places, table, checkout: "fast", uid }); if (i < 2) releaseLock(w.places, l.number); }
  release();
  assert.equal((await slow).busy.state, "running");
  assert.equal(latestRun(w.places, now).lock.checkout, "fast");
});

test("L2, P4, P12: a reused process id is neither a holder nor a target", async (t) => {
  const w = createWorld(t), other = await foreign(t), stale = { ...other, start: "Mon Jan 1 00:00:00 2001" };
  prepare(w);
  writeNew(join(w.places.run, "lock.1"), JSON.stringify({ run: 1, supervisor: stale, checkout: "x", released: false }));
  assert.equal((await acquireLock({ places: w.places, table, checkout: "x", uid })).number, 2);
  const children = { api: { leader: stale, members: [stale] } };
  assert.equal(signalApplication(children.api, await table(), "SIGKILL"), false);
  assert.equal(signalRecorded(stale, await table(), "SIGKILL"), false);
  const { stopped, left, foreign: reused } = await recoverRun({ children }, { table, uid, limit: 200 });
  assert.deepEqual([stopped, left, reused], [[], [], [{ name: "api", pid: other.pid }]]); // reported, not signalled
  assert.ok(isAlive(other, await table()));
  assert.equal(isAlive({ ...other, uid: uid + 1 }, await table()), false);

  // After a restart of the computer the recorded ids belong to anybody: a normal start follows.
  const again = createWorld(t), it = await again.ready();
  it.child.kill("SIGTERM");
  await it.exit;
  writeFileSync(join(again.places.run, "lock.1"), JSON.stringify({ run: 1, kind: "start", supervisor: stale, checkout: "x", released: false }));
  writeFileSync(join(again.places.run, "1", "processes.json"), JSON.stringify({ children }));
  writeFileSync(join(again.places.run, "1", "host.json"), JSON.stringify(stale));
  const next = await again.ready();
  assert.ok(isAlive(other, await table()));
  next.child.kill("SIGTERM");
  assert.equal(await next.exit, 0);
});

test("P12: the identity does not depend on language or time zone; without one the lock counts as held", async (t) => {
  const before = { LANG: process.env.LANG, LC_ALL: process.env.LC_ALL, TZ: process.env.TZ };
  t.after(() => { for (const [k, v] of Object.entries(before)) if (v === undefined) delete process.env[k]; else process.env[k] = v; });
  const first = (await table()).get(process.pid);
  Object.assign(process.env, { LANG: "tr_TR.UTF-8", LC_ALL: "tr_TR.UTF-8", TZ: "Asia/Tokyo" });
  assert.deepEqual((await table()).get(process.pid), first);

  assert.equal(await processTable({ platform: "darwin", run: async () => ({ ok: false, stdout: "" }) }), null);
  const w = createWorld(t);
  prepare(w);
  writeNew(join(w.places.run, "lock.1"), JSON.stringify({ run: 1, supervisor: first, checkout: "x", released: false }));
  assert.equal(latestRun(w.places, null).state, "unknown");
  assert.equal((await acquireLock({ places: w.places, table: async () => null, checkout: "x", uid })).busy.state, "unknown");
  w.set({ noTable: true });
  for (const command of ["start", "stop"]) { const it = w.command(command); assert.equal(await it.exit, 1); assert.match(it.output, /cannot be identified/); }
  assert.deepEqual(w.events(), []);
});

test("P12: on Linux the start time includes the boot", { skip: process.platform !== "linux" }, async () => {
  const own = (await table()).get(process.pid), boot = readFileSync("/proc/sys/kernel/random/boot_id", "utf8").trim();
  assert.match(own.start, new RegExp(`^${boot}:\\d+$`));
  assert.equal(isAlive({ ...own, start: own.start.replace(boot, "other") }, await table()), false);
});

test("P1: a killed supervisor leaves no process, grandchildren included, and nothing outside the groups", async (t) => {
  const w = createWorld(t, { apps: { portal: { grandchild: true }, api: { grandchild: "stubborn" } } }), it = await w.ready();
  const groups = Object.values(w.record()).map((c) => c.leader.pid), before = await table();
  await until(async () => (await w.alive()).length >= 7, "grandchildren"); // five applications and two of their own
  it.child.kill("SIGKILL");
  await until(async () => (await w.alive()).length === 0 && !isAlive(w.host(), await table()), "everything gone");
  const now = await table(), started = [...now.values()].filter((p) => p.uid === uid && !before.has(p.pid) && groups.includes(p.pgid));
  assert.deepEqual(started, []);
  assert.equal(await w.command("stop").exit, 0);
  assert.equal(w.read().up, false);
});

test("P2: a killed process host: the supervisor stops all applications", async (t) => {
  const w = createWorld(t, { apps: { portal: { grandchild: true } } }), it = await w.ready();
  process.kill(w.host().pid, "SIGKILL");
  assert.equal(await it.exit, 1);
  assert.match(it.output, /process host ended unexpectedly/);
  assert.deepEqual(await w.alive(), []);
  assert.equal(w.events().at(-1), "containers stop");
});

test("P3: both killed: the next command recovers, also a member that started after the last refresh", async (t) => {
  for (const next of ["stop", "start"]) {
    const w = createWorld(t, { apps: { portal: { ignoreTerm: true, lateGrandchild: 1500 }, worker: { lateGrandchild: 1500 } } }), it = await w.ready();
    const portal = w.record().portal.leader.pid, worker = w.record().worker.leader.pid;
    await until(async () => { const now = await table(); return groupMembers(portal, now).length === 2 && groupMembers(worker, now).length === 2; }, "late members");
    assert.equal(w.record().portal.members.length, 1); // not recorded yet
    process.kill(w.host().pid, "SIGSTOP"); // both end without a chance to react
    it.child.kill("SIGKILL");
    process.kill(w.host().pid, "SIGKILL");
    await it.exit;
    assert.ok((await w.alive()).length >= 6);
    if (next === "stop") {
      const stop = w.command("stop");
      assert.equal(await stop.exit, 1, stop.output); // the Portal had to be killed
      assert.match(stop.output, /crashed run left behind[\s\S]*killed after the time limit: portal\n/); // the late member of the Worker was asked like its leader
      assert.doesNotMatch(stop.output, /killed[^\n]*worker/);
      assert.deepEqual(await w.alive(), []);
    } else {
      const again = await w.ready();
      assert.match(again.output, /crashed run left behind/);
      const now = await table(), current = Object.values(w.record(2)).map((c) => c.leader.pid);
      assert.equal(current.filter((pid) => now.has(pid)).length, 5);
      assert.equal(now.has(portal), false);
      again.child.kill("SIGTERM");
      await again.exit;
    }
  }
});

/** Supervisor and host end without a chance to react; the applications stay. */
async function crashBoth(w, it) {
  process.kill(w.host().pid, "SIGSTOP");
  it.child.kill("SIGKILL");
  process.kill(w.host().pid, "SIGKILL");
  await it.exit;
}

test("P3, B1: an interrupted recovery loses nothing: the next command still knows the crashed run", async (t) => {
  for (const command of ["stop", "start"]) {
    const w = createWorld(t, { apps: { worker: { ignoreTerm: true } }, limits: { recovery: 2_500 } }), it = await w.ready();
    await crashBoth(w, it);
    const first = w.command(command);
    await until(() => w.current() === 2 && w.events().includes("api stopped"), "recovery at work");
    first.child.kill("SIGKILL");
    await first.exit;
    assert.ok((await w.alive()).length > 0);
    const status = w.command("status");
    assert.equal(await status.exit, 1);
    assert.match(status.output, /crashed run are still there/);
    const next = w.command("stop");
    assert.equal(await next.exit, 1, next.output);
    assert.match(next.output, /killed after the time limit: worker/);
    assert.deepEqual(await w.alive(), []);
    assert.equal(existsSync(join(w.places.run, "1", "config")), false); // its secret files are gone too
    assert.equal(await w.command("stop").exit, 0);
    assert.equal(await w.command("status").exit, 3);
  }
});

test("P3, B1: Ctrl+C does not cut a recovery short, and a second dev:stop waits instead of ending the first", async (t) => {
  const w = createWorld(t, { apps: { worker: { ignoreTerm: true } }, limits: { recovery: 2_000 } }), it = await w.ready();
  await crashBoth(w, it);
  const first = w.command("stop");
  await until(() => w.current() === 2 && w.events().includes("api stopped"), "recovery at work");
  first.child.kill("SIGINT");
  const second = w.command("stop"), start = w.command("start");
  await until(() => /already at work/.test(second.output), "second waits");
  assert.equal(await first.exit, 1, first.output); // the Worker had to be killed
  assert.match(first.output, /Finishing the clean-up first[\s\S]*Stopped\. Your data stays/);
  assert.deepEqual((await w.alive()).filter((pid) => Object.values(w.record(1)).some((c) => c.leader.pid === pid)), []);
  await until(() => /Ready after/.test(start.output) || start.child.exitCode !== null, "the start waited for both");
  start.child.kill("SIGTERM");
  await Promise.all([second.exit, start.exit]);
  assert.equal(await w.command("stop").exit, 0);
  assert.deepEqual(await w.alive(), []);
});

test("L3: while an old host still stops applications, a new start waits and its files stay untouched", async (t) => {
  const w = createWorld(t, { apps: { api: { slow: 1200 } } }), it = await w.ready();
  it.child.kill("SIGKILL");
  await it.exit;
  const second = w.command("start");
  await until(() => /Waiting for the previous run/.test(second.output), "waiting");
  assert.equal(w.current(), 1);
  await until(() => /Ready after/.test(second.output), "ready");
  const record = readFileSync(join(w.places.run, "2", "processes.json"), "utf8");
  await sleep(300);
  assert.equal(readFileSync(join(w.places.run, "2", "processes.json"), "utf8"), record);
  second.child.kill("SIGTERM");
  assert.equal(await second.exit, 0);
});

test("P5: a foreign process on a reserved port is reported and stays alive", async (t) => {
  const child = spawn(process.execPath, ["-e", "require('net').createServer().listen(0,'127.0.0.1',function(){console.log(this.address().port)});setInterval(()=>{},1e3)"], { detached: true, stdio: ["ignore", "pipe", "ignore"] });
  t.after(() => child.kill("SIGKILL"));
  const port = Number(await new Promise((r) => child.stdout.once("data", r)));
  const holders = await listeners(port, { run, platform: process.platform, candidates: [child.pid] });
  assert.deepEqual(holders.map((h) => h.pid), [child.pid]);
  const results = await checkPorts({ probe: async (p) => (p === 3444 ? "busy" : "free"), publishers: new Map(), platform: "darwin", run: async () => ({ ok: true, stdout: `p${child.pid}\ncnode\n` }) });
  assert.match(results.find((r) => r.status === "FAIL").detail, new RegExp(`3444.*node.*${child.pid}`));
  await sleep(100);
  assert.ok((await table()).has(child.pid));
});

test("P6: ports of the running environment are ours, a foreign listener beside it is not", async () => {
  const own = new Set([10, 11]);
  const answer = (pid) => async () => ({ ok: true, stdout: `p${pid}\ncnode\n` });
  const ask = (reply) => checkPorts({ probe: async (p) => (p === 3443 ? "busy" : "free"), publishers: new Map(), own, platform: "darwin", run: reply });
  assert.ok((await ask(answer(10))).every((r) => r.status === "PASS"));
  assert.equal((await ask(answer(12))).filter((r) => r.status === "FAIL").length, 1);
  assert.equal((await ask(async () => ({ ok: true, stdout: "p10\ncnode\np12\ncother\n" }))).filter((r) => r.status === "FAIL").length, 1);
  assert.equal((await ask(async () => ({ ok: false, stdout: "" }))).filter((r) => r.status === "FAIL").length, 1); // unknown is a conflict
});

test("P6: Linux socket table", () => {
  const text = "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n"
    + "   0: 0100007F:0D73 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 111 1\n"
    + "   1: 00000000:0D73 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 222 1\n   2: 0100007F:0D73 00000000:0000 01 0:0 0:0 0 1000 0 333 1\n";
  assert.deepEqual(parseProcNet(text, 3443), [{ inode: "111", loopback: true }, { inode: "222", loopback: false }]);
});

test("P7: an application that ignores the request is killed after its limit and named", async (t) => {
  const w = createWorld(t, { apps: { worker: { ignoreTerm: true } }, limits: { stop: { edge: 500, web: 500, hosts: 500, orphans: 300 } } }), it = await w.ready();
  const stop = w.command("stop");
  assert.equal(await stop.exit, 1);
  assert.match(stop.output, /killed after the time limit: worker/);
  assert.equal(await it.exit, 1);
  assert.deepEqual(await w.alive(), []);
  assert.equal(w.events().at(-1), "containers stop");
});

test("P7: a remaining process that had to be killed is named, also when its parent ended in time", async (t) => {
  const w = createWorld(t, { apps: { api: { grandchild: "stubborn" } }, limits: { stop: { edge: 500, web: 500, hosts: 700, orphans: 300 } } }), it = await w.ready();
  await until(async () => groupMembers(w.record().api.leader.pid, await table()).length === 2, "grandchild");
  const stop = w.command("stop");
  assert.equal(await stop.exit, 1);
  assert.match(stop.output, /killed after the time limit: api/);
  await it.exit;
  assert.deepEqual(await w.alive(), []);
});

test("L1: a lock file that a new holder just removed is not an unknown run", async (t) => {
  const w = createWorld(t), now = await table();
  prepare(w);
  writeNew(join(w.places.run, "lock.1"), JSON.stringify({ run: 1, supervisor: now.get(process.pid), checkout: "x", released: true }));
  let reads = 0;
  const racing = { ...w.places, get run() { reads += 1; if (reads === 2) { rmSync(join(w.places.run, "lock.1")); writeNew(join(w.places.run, "lock.2"), JSON.stringify({ run: 2, supervisor: now.get(process.pid), checkout: "x", released: false })); } return w.places.run; } };
  assert.deepEqual([latestRun(racing, now).number, latestRun(w.places, now).state], [2, "running"]);
});

test("P8: if the starter ends before the record is saved, the program never runs", async (t) => {
  const w = createWorld(t), gate = fileURLToPath(new URL("../src/gate.mjs", import.meta.url)), mark = join(w.dir, "ran");
  const script = (open) => `import { spawnGated } from ${JSON.stringify(gate)};
    const g = spawnGated("/usr/bin/touch", [${JSON.stringify(mark)}], { cwd: "/", env: { PATH: process.env.PATH }, log: "ignore" });
    console.log(g.child.pid); ${open ? "g.open();" : ""} setInterval(() => {}, 1000);`;
  for (const open of [false, true]) {
    const starter = spawn(process.execPath, ["--input-type=module", "-e", script(open)], { stdio: ["ignore", "pipe", "inherit"] });
    const pid = Number(await new Promise((r) => starter.stdout.once("data", r)));
    if (open) await until(() => existsSync(mark), "program ran");
    else assert.ok((await table()).has(pid));
    starter.kill("SIGKILL");
    await until(async () => !(await table()).has(pid), "child gone");
    assert.equal(existsSync(mark), open);
  }
});

test("P9: only the parent of an application is killed: its group ends too and the run fails", async (t) => {
  const w = createWorld(t, { apps: { portal: { grandchild: "stubborn" } } }), it = await w.ready();
  const pid = w.record().portal.leader.pid;
  await until(async () => groupMembers(pid, await table()).length === 2, "grandchild");
  process.kill(pid, "SIGKILL");
  assert.equal(await it.exit, 1);
  assert.match(it.output, /portal ended unexpectedly/);
  assert.deepEqual(groupMembers(pid, await table()), []);
});

test("recovery: a recorded member that moved to another group is ended with its application, a foreign one is not", async (t) => {
  const leader = await foreign(t), moved = await foreign(t), other = await foreign(t);
  const children = { portal: { leader, members: [leader, moved, { ...other, start: "Mon Jan 1 00:00:00 2001" }] } };
  const { stopped, killed, left } = await recoverRun({ children }, { table, uid, limit: 3_000 });
  assert.deepEqual([stopped, killed, left], [["portal"], [], []]);
  const now = await table();
  assert.deepEqual([now.has(leader.pid), now.has(moved.pid), isAlive(other, now)], [false, false, true]);
});

test("recovery: when the process list fails meanwhile, nothing is killed and nothing is taken for ended", async (t) => {
  const stubborn = await foreign(t, "process.on('SIGTERM',()=>{});setInterval(()=>{},1e3)");
  await sleep(200);
  let asked = 0;
  const result = await recoverRun({ children: { api: { leader: stubborn, members: [stubborn] } } }, { table: async () => (asked++ === 0 ? table() : null), uid, limit: 300 });
  assert.deepEqual([result.killed, result.left], [[], [{ name: "api", pid: stubborn.pid }]]);
  assert.ok(isAlive(stubborn, await table()));
});

test("a group is ours only while its recorded leader lives: a reused number brings no new members", () => {
  const p = (pid, pgid, start = "s") => ({ pid, pgid, uid: 501, start }), app = { leader: p(10, 10), members: [p(10, 10), p(11, 10), p(12, 10)] }, pids = (...list) => provenMembers(app, new Map(list.map((x) => [x.pid, x]))).map((x) => x.pid);
  assert.deepEqual(pids(p(10, 10), p(11, 10), p(13, 10)), [10, 11, 13]); // a new member of a proven group
  assert.deepEqual(pids(p(10, 10), p(12, 77)), [10, 12]); // one that moved
  assert.deepEqual(pids(p(10, 10, "later"), p(13, 10)), []); // the number belongs to a foreign group now
  assert.deepEqual(pids(p(11, 10), p(13, 10)), [11]); // without the leader only what is recorded
  assert.deepEqual(pids(p(11, 10, "later")), []);
});

test("own process ids: proven groups and matching members only", async (t) => {
  const mine = await foreign(t), now = await table();
  assert.deepEqual([...ownProcessIds({ children: { a: { leader: mine, members: [mine] } } }, now)], [mine.pid]);
  assert.deepEqual([...ownProcessIds({ children: { a: { leader: { ...mine, start: "x" }, members: [{ ...mine, start: "x" }] } } }, now)], []);
});

// A real terminal: python3 is on every supported system (repository prerequisite).
const PTY = `
import os, pty, sys, time, select, signal
pid, fd = pty.fork()
if pid == 0: os.execvp(sys.argv[2], sys.argv[2:])
out = b""
def read(until, limit):
    global out
    end = time.time() + limit
    while time.time() < end:
        if select.select([fd], [], [], 0.05)[0]:
            try: data = os.read(fd, 4096)
            except OSError: return
            if not data: return
            out += data
            if until and until in out: return
read(b"Ready after", 20)
for _ in range(200): # the stand-in applications may still be starting
    if len([l for l in open(os.environ["EVENTS"]) if " ran " in l]) >= 5: break
    time.sleep(0.05)
if sys.argv[1] == "ctrl-c":
    os.write(fd, b"\\x03"); read(None, 15)
elif sys.argv[1] == "close": os.close(fd)
else:
    os.killpg(os.tcgetpgrp(fd), signal.SIGKILL)
    read(None, 1)
sys.stdout.write(out.decode(errors="replace"))
if sys.argv[1] == "ctrl-c":
    print("EXIT", os.waitstatus_to_exitcode(os.waitpid(pid, 0)[1]))
`;
function terminal(w, action, command) {
  const child = spawn("python3", ["-c", PTY, action, ...command], { stdio: ["ignore", "pipe", "inherit"], env: { ...process.env, EVENTS: join(w.dir, "events.log") } });
  let output = "";
  child.stdout.on("data", (d) => { output += d; });
  return new Promise((resolve) => child.once("close", () => resolve(output)));
}
const startCommand = (w) => [process.execPath, fileURLToPath(new URL("./fake-engine.mjs", import.meta.url)), "start", w.dir];

test("P10: closing the terminal or killing its whole foreground group leaves no process", async (t) => {
  for (const action of ["close", "kill-group"]) {
    const w = createWorld(t);
    const output = await terminal(w, action, startCommand(w));
    assert.match(output, /Ready after/);
    await until(async () => (await w.alive()).length === 0 && !isAlive(w.host(), await table()), action);
    assert.equal(await w.command("stop").exit, 0);
    assert.equal(w.read().up, false);
  }
});

test("P11: one Ctrl+C through pnpm is one request, even when it arrives twice", async (t) => {
  const w = createWorld(t, { apps: { api: { slow: 1500 } }, limits: { stop: { edge: 5000, web: 5000, hosts: 20_000, orphans: 600 } } });
  writeFileSync(join(w.dir, "package.json"), JSON.stringify({ name: "x", private: true, scripts: { go: startCommand(w).map((p) => JSON.stringify(p)).join(" ") } }));
  const output = await terminal(w, "ctrl-c", ["pnpm", "--dir", w.dir, "-s", "go"]);
  assert.match(output, /Stopped\. Your data stays\./, output);
  assert.doesNotMatch(output, /Not waiting any longer|Had to be killed/);
  assert.deepEqual(await w.alive(), []);
  assert.ok(w.events().includes("api stopped"));
});
