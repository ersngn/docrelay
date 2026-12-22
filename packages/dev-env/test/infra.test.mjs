import test from "node:test";
import assert from "node:assert/strict";
import { createInfrastructure, newInstanceId } from "../src/infrastructure.mjs";
import { DEFAULT } from "../src/settings.mjs";
import { fail, fakeRun, reply, VOLUME } from "./helpers.mjs";

const setup = (label, change = async () => reply("")) => createInfrastructure({ instance: DEFAULT, root: "/r", endpoint: "unix:///s", change, run: fakeRun({ "docker volume ls": reply(label === null ? "" : `${VOLUME}\t${label}\n`) }).run });

test("S4: createVolume trusts only the label it reads back", async () => {
  const id = newInstanceId();
  await setup(id).createVolume(id);
  for (const label of ["", newInstanceId(), null]) await assert.rejects(setup(label).createVolume(id), /could not be created as ours/);
  await assert.rejects(setup(id, async () => fail()).createVolume(id), /could not be created as ours/);
});

test("Q1: every command is pinned to the checked socket; stopping needs no file", async () => {
  const calls = [], infrastructure = setup("x", async (file, args, options) => { calls.push({ args, options }); return reply(""); });
  assert.equal(await infrastructure.stop(), true);
  assert.deepEqual(calls[0].args, ["compose", "-p", "docrelay-dev", "stop", "--timeout", "30"]);
  await infrastructure.sql("SELECT 1");
  assert.equal(calls[1].options.input, "SELECT 1");
  assert.ok(calls.every((c) => c.options.env.DOCKER_HOST === "unix:///s"));
});

test("a failing query never repeats its text", async () => {
  await assert.rejects(setup("x", async () => fail()).sql("SET x = 'SECRET-TEXT'"), (error) => !JSON.stringify([error.message, error.fix]).includes("SECRET-TEXT"));
});
