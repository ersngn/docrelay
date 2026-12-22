import test from "node:test";
import assert from "node:assert/strict";
import { chmodSync, rmSync, symlinkSync, mkdirSync } from "node:fs";
import { join } from "node:path";
import { checkState } from "../src/state.mjs";
import { saveState, stateManifest, tempDir, CREATED, VOLUME, SECRET, write } from "./helpers.mjs";

const absent = { state: "absent" }, unknown = { state: "unknown" }, present = { state: "present", createdAt: CREATED };
const check = (home, volume) => { const s = checkState({ home, volume, uid: process.getuid() }); return [s.result.status, s.environment]; };

test("no saved state", (t) => {
  const home = tempDir(t);
  assert.deepEqual(check(home, absent), ["PASS", "first-time setup"]);
  assert.deepEqual(check(home, present), ["FAIL", "damaged"]);
  assert.deepEqual(check(home, unknown), ["WARN", "unknown"]);
  mkdirSync(join(home, ".docrelay/dev/default"), { recursive: true, mode: 0o700 });
  assert.deepEqual(check(home, absent), ["PASS", "first-time setup"]);
  assert.deepEqual(check(home, present), ["FAIL", "damaged"]);
});

test("complete state", (t) => {
  const home = tempDir(t);
  saveState(home);
  assert.deepEqual(check(home, present), ["PASS", "existing"]);
  assert.deepEqual(check(home, { state: "present", createdAt: "2026-12-20T13:00:00+03:00" }), ["PASS", "existing"]);
  assert.deepEqual(check(home, absent), ["FAIL", "damaged"]);
  assert.deepEqual(check(home, { state: "present", createdAt: "2026-12-21T10:00:00Z" }), ["FAIL", "damaged"]);
  assert.deepEqual(check(home, unknown), ["WARN", "unknown"]);
  assert.deepEqual(check(home, { state: "present" }), ["WARN", "unknown"]); // exists, but could not be compared
});

test("a volume known to exist without saved state is damaged, even when it could not be described", (t) => {
  assert.deepEqual(check(tempDir(t), { state: "present" }), ["FAIL", "damaged"]);
});

test("hidden files do not count as keys, and parents writable by others are refused", (t) => {
  const home = tempDir(t);
  const dir = saveState(home);
  rmSync(join(dir, "api-keys/key-1.xml"));
  write(dir, "api-keys/.DS_Store");
  assert.deepEqual(check(home, present), ["FAIL", "damaged"]);
  write(dir, "api-keys/key-2.xml");
  assert.equal(check(home, present)[0], "PASS");
  chmodSync(join(home, ".docrelay"), 0o775); // what a plain mkdir gives with umask 002
  const { result } = checkState({ home, volume: present, uid: process.getuid() });
  assert.equal(result.status, "FAIL");
  assert.match(result.detail, /~\/\.docrelay can be changed by other users/);
  assert.match(result.fix, /chmod/);
  assert.doesNotMatch(result.fix, /backup/);

  const moved = tempDir(t);
  symlinkSync(join(home, ".docrelay"), join(moved, ".docrelay"));
  assert.match(checkState({ home: moved, volume: present, uid: process.getuid() }).result.detail, /~\/\.docrelay is a link/);
});

test("interrupted first setup", (t) => {
  const home = tempDir(t);
  saveState(home, stateManifest({ phase: "initializing", volume: null }));
  assert.deepEqual(check(home, absent), ["WARN", "interrupted setup"]);
  assert.deepEqual(check(home, present), ["FAIL", "damaged"]); // the volume cannot be proven to be ours
  saveState(home, stateManifest({ phase: "initializing" }));
  assert.deepEqual(check(home, present), ["WARN", "interrupted setup"]);
  assert.deepEqual(check(home, absent), ["FAIL", "damaged"]);
});

test("partial state is damaged, whether or not Docker can be asked", (t) => {
  for (const lost of ["secrets.env", "api-keys/key-1.xml", "api-keys", "manifest.json"]) {
    const home = tempDir(t);
    rmSync(join(saveState(home), lost), { recursive: true });
    for (const volume of [present, absent, unknown]) assert.deepEqual(check(home, volume), ["FAIL", "damaged"], lost);
  }
  const home = tempDir(t);
  write(saveState(home), "secrets.env", "");
  assert.deepEqual(check(home, present), ["FAIL", "damaged"]);
});

test("an invalid manifest is damaged and its content is never repeated", (t) => {
  const bad = [`{ ${SECRET}`, "[]", "null", JSON.stringify(stateManifest({ schemaVersion: 2 })), JSON.stringify(stateManifest({ phase: SECRET })),
    JSON.stringify(stateManifest({ entries: [] })), JSON.stringify(stateManifest({ entries: ["../../x"] })), JSON.stringify(stateManifest({ entries: [".."] })),
    JSON.stringify(stateManifest({ entries: [7] })), JSON.stringify(stateManifest({ volume: { name: "other", createdAt: CREATED } })),
    JSON.stringify(stateManifest({ volume: { name: VOLUME, createdAt: "never" } })), JSON.stringify(stateManifest({ volume: null }))];
  for (const text of bad) {
    const home = tempDir(t);
    saveState(home, text);
    const s = checkState({ home, volume: present, uid: process.getuid() });
    assert.deepEqual([s.result.status, s.environment], ["FAIL", "damaged"], text);
    assert.ok(!JSON.stringify(s).includes(SECRET));
  }
});

test("permissions, ownership and links", (t) => {
  const home = tempDir(t);
  const dir = saveState(home);
  chmodSync(join(dir, "secrets.env"), 0o644);
  assert.equal(check(home, present)[0], "FAIL");
  chmodSync(join(dir, "secrets.env"), 0o600);
  chmodSync(dir, 0o755);
  assert.equal(check(home, present)[0], "FAIL");
  chmodSync(dir, 0o700);
  assert.equal(checkState({ home, volume: present, uid: process.getuid() + 1 }).result.status, "FAIL");
  rmSync(join(dir, "secrets.env"));
  symlinkSync("/etc/hosts", join(dir, "secrets.env"));
  assert.match(checkState({ home, volume: present, uid: process.getuid() }).result.detail, /not a regular file/);

  const linked = tempDir(t);
  mkdirSync(join(linked, ".docrelay/dev"), { recursive: true });
  symlinkSync(dir, join(linked, ".docrelay/dev/default"));
  assert.equal(check(linked, present)[0], "FAIL");
});

test("remediation never suggests deleting data", (t) => {
  const s = checkState({ home: tempDir(t), volume: present, uid: process.getuid() });
  assert.match(s.result.fix, /Do not delete/);
});
