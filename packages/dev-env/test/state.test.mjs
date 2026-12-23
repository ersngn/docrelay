import test from "node:test";
import assert from "node:assert/strict";
import { chmodSync, mkdirSync, readdirSync, rmdirSync, rmSync, symlinkSync } from "node:fs";
import { join } from "node:path";
import { checkState, findKeyFiles } from "../src/state.mjs";
import { directoryProblem } from "../src/safety.mjs";
import { DEFAULT, locations } from "../src/settings.mjs";
import { ID, saveState, SECRET, snapshot, stateManifest, tempDir, write } from "./helpers.mjs";

const absent = { state: "absent" }, unknown = { state: "unknown" }, present = { state: "present", instanceId: ID };
const uid = process.getuid();
const check = (home, volume, user = uid) => { const s = checkState({ home, volume, uid: user }); return [s.kind, s.environment, s.result.status]; };
const DAMAGED = ["stop", "damaged", "FAIL"];

test("S3, S5, S8: saved state against the volume", (t) => {
  const none = tempDir(t);
  assert.deepEqual(check(none, absent), ["first", "first-time setup", "PASS"]);
  assert.deepEqual(check(none, present), DAMAGED); // S3: secrets missing
  assert.deepEqual(check(none, unknown), ["stop", "unknown", "WARN"]); // S8
  const home = tempDir(t);
  saveState(home);
  assert.deepEqual(check(home, present), ["existing", "existing", "PASS"]);
  assert.deepEqual(check(home, absent), DAMAGED); // S5: database missing
  assert.deepEqual(check(home, unknown), ["stop", "unknown", "WARN"]);
  assert.equal(checkState({ home, volume: unknown, uid }).result.blocksStart, true);
});

test("S4: a volume counts only with the label of the saved state", (t) => {
  const home = tempDir(t);
  for (const phase of ["ready", "initializing"]) {
    saveState(home, stateManifest({ phase }));
    for (const instanceId of ["", "99999999-2222-3333-4444-555555555555"]) assert.deepEqual(check(home, { state: "present", instanceId }), DAMAGED);
  }
  saveState(home, stateManifest({ phase: "initializing" }));
  assert.equal(check(home, present)[0], "resume");
  assert.equal(check(home, absent)[0], "resume");
});

test("S6: a recorded file that is missing or empty stops the start", (t) => {
  for (const lost of ["secrets.json", "api-keys/key-1.xml", "api-keys", "outbound-keys", "notification-keys", "manifest.json"]) {
    const home = tempDir(t);
    rmSync(join(saveState(home), lost), { recursive: true });
    for (const volume of [present, absent, unknown]) assert.deepEqual(check(home, volume), DAMAGED, lost);
  }
  const home = tempDir(t), dir = saveState(home);
  write(dir, "api-keys/key-1.xml", "");
  write(dir, "api-keys/key-2.xml"); // another key does not replace the recorded one
  assert.deepEqual(check(home, present), DAMAGED);
});

test("S7: additional key files are fine; hidden files are no keys", (t) => {
  const home = tempDir(t), dir = saveState(home);
  write(dir, "api-keys/key-2.xml");
  write(dir, "outbound-keys/.DS_Store");
  assert.equal(check(home, present)[0], "existing");
  assert.deepEqual(findKeyFiles(dir), { "api-keys": ["key-1.xml", "key-2.xml"], "outbound-keys": [], "notification-keys": [] });
});

test("N01: a state from before notification-keys stays valid; one that lost it does not", (t) => {
  const before = { "api-keys": ["key-1.xml"], "outbound-keys": [] };
  const home = tempDir(t), dir = saveState(home, stateManifest({ keyFiles: before }));
  rmdirSync(join(dir, "notification-keys"));
  assert.equal(check(home, present)[0], "existing");
  assert.deepEqual(findKeyFiles(dir), { "api-keys": ["key-1.xml"], "outbound-keys": [] }); // nothing is said about a directory that never existed
  mkdirSync(join(dir, "notification-keys"), { mode: 0o755 }); // created but not recorded before a crash: it must still be private
  chmodSync(join(dir, "notification-keys"), 0o755);
  assert.deepEqual(check(home, present), DAMAGED);
  chmodSync(join(dir, "notification-keys"), 0o700);
  assert.equal(check(home, present)[0], "existing");
  for (const keyFiles of [{ ...before, "notification-keys": null }, { ...before, "notification-keys": ["../x"] }, { "api-keys": ["key-1.xml"], "notification-keys": [] }]) {
    const bad = tempDir(t);
    saveState(bad, stateManifest({ keyFiles }));
    assert.deepEqual(check(bad, present), DAMAGED, JSON.stringify(keyFiles));
  }
});

test("an invalid manifest is damaged and never repeated", (t) => {
  const bad = [`{ ${SECRET}`, "[]", "null", stateManifest({ schemaVersion: 1 }), stateManifest({ phase: SECRET }), stateManifest({ instance: "other" }), stateManifest({ instanceId: "x" }),
    stateManifest({ volume: "other" }), stateManifest({ keyFiles: {} }), stateManifest({ keyFiles: { "api-keys": ["../../x"], "outbound-keys": [] } }), stateManifest({ keyFiles: { "api-keys": [], "outbound-keys": [] } }), stateManifest({ bootstrapSha256: "x" })];
  for (const manifest of bad) {
    const home = tempDir(t);
    saveState(home, typeof manifest === "string" ? manifest : JSON.stringify(manifest));
    const s = checkState({ home, volume: present, uid });
    assert.equal(s.kind, "stop", JSON.stringify(manifest));
    assert.ok(!JSON.stringify(s).includes(SECRET));
  }
});

const PATHS = { root: ".docrelay", dev: ".docrelay/dev", state: ".docrelay/dev/default", run: ".docrelay/dev/default.run", build: ".docrelay/dev/default.build" };
const everything = (home) => { saveState(home); for (const p of ["run", "build"]) mkdirSync(join(home, PATHS[p]), { mode: 0o700 }); };
const unsafe = (home, user = uid) => directoryProblem(locations(home, DEFAULT), { home, uid: user });

test("S9: a link in place of any checked directory is refused", (t) => {
  for (const [name, path] of Object.entries(PATHS)) {
    const real = tempDir(t), home = tempDir(t);
    everything(real);
    if (name !== "root") mkdirSync(join(home, path, ".."), { recursive: true, mode: 0o700 });
    symlinkSync(join(real, path), join(home, path));
    assert.match(unsafe(home)?.[0] ?? "", /is a link/, name);
    assert.deepEqual(check(home, present), DAMAGED, name);
  }
});

test("S10: an empty state directory that others can read is refused", (t) => {
  const home = tempDir(t);
  mkdirSync(join(home, PATHS.state), { recursive: true, mode: 0o700 });
  assert.equal(check(home, absent)[0], "first");
  chmodSync(join(home, PATHS.state), 0o755);
  assert.deepEqual(check(home, absent), DAMAGED);
  assert.match(checkState({ home, volume: absent, uid }).result.fix, /chmod go-rwx ~\/\.docrelay\/dev\/default/);
});

test("S11: owner and write access of every directory, and nothing is changed", (t) => {
  const home = tempDir(t);
  everything(home);
  assert.equal(unsafe(home), null);
  assert.match(unsafe(home, uid + 1)[0], /belongs to another user/);
  assert.deepEqual(check(home, present, uid + 1), DAMAGED);
  for (const [name, path] of Object.entries(PATHS)) {
    chmodSync(join(home, path), 0o775);
    const before = snapshot(home);
    assert.match(unsafe(home)?.[0] ?? "", /can be changed by other users/, name);
    assert.deepEqual(snapshot(home), before);
    chmodSync(join(home, path), 0o755);
    assert.equal(unsafe(home) === null, name === "root", name); // ~/.docrelay itself may be readable
    chmodSync(join(home, path), 0o700);
  }
  chmodSync(join(home, PATHS.state, "secrets.json"), 0o640);
  assert.deepEqual(check(home, present), DAMAGED);
  assert.ok(readdirSync(join(home, PATHS.dev)).length === 3);
});

test("no recovery advice suggests deleting data", (t) => {
  assert.match(checkState({ home: tempDir(t), volume: present, uid }).result.fix, /Do not delete/);
});
