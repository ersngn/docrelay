import test from "node:test";
import assert from "node:assert/strict";
import { createInfrastructure, newInstanceId } from "../src/infrastructure.mjs";
import { createChange } from "../src/change.mjs";
import { chmodSync, existsSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { DEFAULT } from "../src/settings.mjs";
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

test("a stopped command ends together with its helpers", async (t) => {
  const dir = tempDir(t), mark = join(dir, "late"), before = process.env.PATH;
  // Like Docker, which runs Compose as a separate process.
  writeFileSync(join(dir, "docker"), `#!/bin/sh\n(sleep 1; touch "${mark}") &\nwait\n`);
  chmodSync(join(dir, "docker"), 0o700);
  process.env.PATH = `${dir}:${before}`;
  t.after(() => { process.env.PATH = before; });
  const abort = new AbortController(), change = createChange(DEFAULT), began = Date.now();
  setTimeout(() => abort.abort(), 200);
  const result = await change("docker", ["stop", "-t", "30", DEFAULT.containers[0]], { signal: abort.signal });
  assert.deepEqual([result.ok, result.reason], [false, "aborted"]);
  assert.ok(Date.now() - began < 900);
  await new Promise((r) => setTimeout(r, 1200));
  assert.equal(existsSync(mark), false);
});

test("a failing query never repeats its text", async () => {
  await assert.rejects(setup("x", async () => fail()).sql("SET x = 'SECRET-TEXT'"), (error) => !JSON.stringify([error.message, error.fix]).includes("SECRET-TEXT"));
});
