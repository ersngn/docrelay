import test from "node:test";
import assert from "node:assert/strict";
import { createInfrastructure, newInstanceId } from "../src/infrastructure.mjs";
import { createChange, PSQL } from "../src/change.mjs";
import { chmodSync, existsSync, rmSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { DEFAULT } from "../src/settings.mjs";
import { table } from "./world.mjs";
import { fail, fakeRun, reply, tempDir, VOLUME } from "./helpers.mjs";

const setup = (label, change = async () => reply("")) => createInfrastructure({ instance: DEFAULT, root: "/r", endpoint: "unix:///s", change, run: fakeRun({ "docker volume ls": reply(label === null ? "" : `${VOLUME}\t${label}\n`) }).run });

test("S4: createVolume trusts only the label it reads back", async () => {
  const id = newInstanceId();
  await setup(id).createVolume(id);
  for (const label of ["", newInstanceId(), null]) await assert.rejects(setup(label).createVolume(id), /could not be created as ours/);
  await assert.rejects(setup(id, async () => fail()).createVolume(id), /could not be created as ours/);
});

test("Q1: only containers with the saved id are stopped, by name and without a file, and only a confirmed stop counts", async () => {
  const id = newInstanceId(), other = newInstanceId(), [postgres, mailpit] = DEFAULT.containers;
  const attempt = async (labels, { effective = true, answers = true } = {}) => {
    const up = new Map(Object.entries(labels)), calls = [];
    const run = async (file, args) => (args[0] === "ps" ? (answers ? reply([...up].map(([name, label]) => `${name}\tdocrelay-dev\t${label}\t\tUp 1 second (healthy)\n`).join("")) : fail()) : fakeRun().run(file, args));
    const infrastructure = createInfrastructure({ instance: DEFAULT, root: "/r", endpoint: "unix:///s", run, change: async (file, args, options) => { calls.push(args.join(" ")); assert.equal(options.env.DOCKER_HOST, "unix:///s"); if (effective) up.delete(args.at(-1)); return reply(""); } });
    return [await infrastructure.stop(id), calls];
  };
  assert.deepEqual(await attempt({ [postgres]: id, [mailpit]: id }), [true, [`stop -t 30 ${postgres}`, `stop -t 30 ${mailpit}`]]);
  assert.deepEqual(await attempt({}), [true, []]);
  assert.deepEqual(await attempt({ [postgres]: id, [mailpit]: other }), [false, [`stop -t 30 ${postgres}`]]);
  assert.deepEqual((await attempt({ [postgres]: id }, { effective: false }))[0], false);
  assert.deepEqual(await attempt({ [postgres]: id }, { answers: false }), [false, []]);
});

/** A stand-in `docker` on PATH. */
function fakeDocker(t, script) {
  const dir = tempDir(t), before = process.env.PATH;
  writeFileSync(join(dir, "docker"), `#!/bin/sh\n${script(dir)}`);
  chmodSync(join(dir, "docker"), 0o700);
  process.env.PATH = `${dir}:${before}`;
  t.after(() => { process.env.PATH = before; });
  return dir;
}
const pause = (ms) => new Promise((r) => setTimeout(r, ms)), STOP = ["stop", "-t", "30", DEFAULT.containers[0]];

test("a stopped command ends together with its helpers, also with one that ignores the request", async (t) => {
  // Like Docker, which runs Compose as a separate process. The helper keeps the output open and outlives its parent.
  const dir = fakeDocker(t, (d) => `(trap '' TERM; i=0; while [ $i -lt 90 ]; do sleep 0.1; i=$((i+1)); done; touch "${d}/late") &\nexec sleep 60\n`);
  const abort = new AbortController(), change = createChange(DEFAULT, { table }), began = Date.now();
  setTimeout(() => abort.abort(), 300);
  const result = await change("docker", STOP, { signal: abort.signal });
  assert.deepEqual([result.ok, result.reason], [false, "aborted"]);
  assert.ok(Date.now() - began < 8_500, "does not wait for the helper's own end");
  await pause(10_000 - (Date.now() - began));
  assert.equal(existsSync(join(dir, "late")), false);
});

test("a helper that keeps the output open cannot outlast the time limit, also after its command ended", async (t) => {
  fakeDocker(t, () => "sleep 20 &\nexit 0\n");
  const began = Date.now(), result = await createChange(DEFAULT, { table })("docker", STOP, { timeout: 500 });
  assert.deepEqual([result.ok, result.reason], [false, "timeout"]);
  assert.ok(Date.now() - began < 6_000);
});

test("results of changing commands: output, input, failure, missing program, time limit", async (t) => {
  fakeDocker(t, () => 'case "$1" in exec) cat; exit 0;; stop) exit 7;; *) sleep 30;; esac\n');
  const change = createChange(DEFAULT, { table }), sql = ["exec", "-i", DEFAULT.containers[0], ...PSQL];
  assert.deepEqual(await change("docker", sql, { input: "SELECT 1;\nSELECT 2;" }), { ok: true, code: 0, reason: "ok", stdout: "SELECT 1;\nSELECT 2;" });
  assert.deepEqual(await change("docker", STOP), { ok: false, code: 7, reason: "failed", stdout: "" });
  const create = ["volume", "create", "--label", `com.docrelay.dev.instance=${newInstanceId()}`, VOLUME];
  assert.equal((await change("docker", create, { timeout: 200 })).reason, "timeout");
  process.env.PATH = tempDir(t);
  assert.equal((await change("docker", STOP)).reason, "missing");
});

test("a command that must be recorded runs only after its record exists", async (t) => {
  const dir = fakeDocker(t, (d) => `touch "${d}/ran"\n`), records = [], create = ["volume", "create", "--label", `com.docrelay.dev.instance=${newInstanceId()}`, VOLUME];
  const recorded = createChange(DEFAULT, { table });
  await recorded("docker", create, { record: (identity) => records.push([identity?.pid > 0, existsSync(join(dir, "ran"))]) });
  assert.deepEqual(records, [[true, false], [false, true]]);
  rmSync(join(dir, "ran"));
  const unknown = await createChange(DEFAULT)("docker", create, { record: () => {} }); // no process table
  assert.deepEqual([unknown.ok, existsSync(join(dir, "ran"))], [false, false]);
  // A record that cannot be written, for example on a full disk.
  await assert.rejects(recorded("docker", create, { record: () => { throw Object.assign(new Error("x"), { code: "ENOSPC" }); } }), (error) => error.code === "ENOSPC");
  await pause(200);
  assert.equal(existsSync(join(dir, "ran")), false);
});

test("a recorded command stays recorded until the system confirms that it is gone", async (t) => {
  fakeDocker(t, () => "sleep 30\n");
  const records = [], create = ["volume", "create", "--label", `com.docrelay.dev.instance=${newInstanceId()}`, VOLUME];
  let answers = true;
  const silent = createChange(DEFAULT, { table: async () => (answers ? table() : null) });
  const result = await silent("docker", create, { timeout: 400, record: (identity) => { records.push(identity?.pid ?? null); answers = false; } });
  assert.equal(result.reason, "timeout");
  assert.equal(records.length, 1); // not cleared
  assert.ok(records[0] > 0);
});

test("nothing is created on another engine than the checked one, also when it takes over the address in between", async () => {
  const id = newInstanceId();
  for (const answers of [['"ENGINE-2"\n'], ['"ENGINE-1"\n', '"ENGINE-2"\n'], ['""\n']]) {
    let asked = 0;
    const calls = [], fake = fakeRun({ "docker volume ls": reply(`${VOLUME}\t${id}\n`) }).run;
    const run = async (file, args, options) => (args[0] === "info" ? reply(answers[Math.min(asked++, answers.length - 1)]) : fake(file, args, options));
    const on = createInfrastructure({ instance: DEFAULT, root: "/r", endpoint: "unix:///s", engineId: "ENGINE-1", run, change: async (_, args) => { calls.push(args[0]); return reply(""); } });
    await assert.rejects(on.createVolume(id), /not answer as the engine/);
    assert.equal(calls.length, answers.length - 1); // refused before it, or at the check right after it
    asked = 0; calls.length = 0;
    await assert.rejects(on.up("/c", 5), /not answer as the engine/);
    assert.equal(calls.length, answers.length - 1);
    assert.equal(await on.stop(id), false);
  }
});

test("whether the database exists: only the server's answer counts", async () => {
  const ask = (answer) => setup("x", async (file, args) => { assert.ok(args.includes("postgres")); return answer; }).databaseExists();
  assert.deepEqual([await ask(reply("1\n")), await ask(reply("0\n")), await ask(fail()), await ask(fail("timeout", null)), await ask(reply(""))], [true, false, null, null, null]);
});

test("a failing query never repeats its text", async () => {
  await assert.rejects(setup("x", async () => fail()).sql("SET x = 'SECRET-TEXT'"), (error) => !JSON.stringify([error.message, error.fix]).includes("SECRET-TEXT"));
});
