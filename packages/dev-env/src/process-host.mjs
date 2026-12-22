// Starts and stops the application processes of one run. Runs in its own session without a terminal. When the supervisor's
// channel closes for any reason, it stops everything it started and ends, so a killed supervisor leaves nothing behind.
import { openSync } from "node:fs";
import { join } from "node:path";
import { spawnGated } from "./gate.mjs";
import { groupMembers, isAlive, processTable, provenMembers } from "./identity.mjs";
import { run } from "./run.mjs";
import { signalOrphans, signalOwnChild, signalRecorded } from "./signal.mjs";
import { replaceFile } from "./write.mjs";

const { directory, limits } = JSON.parse(process.argv[2]);
const uid = process.getuid();
const children = new Map(); // name -> { child, record, done }
const table = () => processTable({ platform: process.platform, run });
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const say = (message) => { if (process.connected) process.send(message, () => {}); };
let closing = false, hurried = false;

process.umask(0o077);

const saveRecord = () => replaceFile(join(directory, "processes.json"), JSON.stringify({
  children: Object.fromEntries([...children].map(([name, c]) => [name, c.record ?? { intended: true }])) }));
/** After an end: a record that names too much is safe, one that cannot be written is no reason to stop working. */
const trySave = () => { try { saveRecord(); } catch { /* for example a full disk */ } };

async function refreshMembers() {
  const now = await table();
  if (!now) return;
  for (const { record } of children.values()) if (record) record.members = provenMembers(record, now);
  saveRecord();
}

/**
 * The intention is recorded before the start and the identity right after it. The child waits at a gate until its identity is on disk; if
 * this process ends before that or the record cannot be written, the child never runs the program.
 */
async function start({ name, file, args, cwd, env }) {
  if (closing) throw new Error("closing");
  const log = openSync(join(directory, "logs", `${name}.log`), "a", 0o600);
  const entry = { child: null, record: null };
  children.set(name, entry);
  try { saveRecord(); } catch (error) { children.delete(name); throw error; }
  const { child, open, abandon } = spawnGated(file, args, { cwd, env, log });
  entry.child = child;
  entry.done = new Promise((resolve) => {
    child.once("error", () => resolve({ code: null, signal: null }));
    child.once("exit", (code, signal) => resolve({ code, signal }));
  });
  entry.ended = entry.done.then(async (result) => {
    // Next.js leaves its server behind when only its parent ends.
    const { killed, gone } = child.pid ? await stopGroup(entry, limits.orphans) : { killed: false, gone: true };
    if (killed) entry.killed = true;
    entry.cleaned = true;
    if (gone) children.delete(name); // otherwise it stays recorded, and the supervisor reports it
    if (!closing) trySave();
    say({ event: "exited", name, killed: entry.killed === true, ...result });
  });
  const leader = child.pid && (await table())?.get(child.pid);
  if (!leader || leader.pgid !== child.pid) { abandon(); throw new Error("not identified"); }
  entry.record = { leader, members: [leader] };
  try { saveRecord(); } catch (error) { abandon(); throw error; }
  open();
  return leader;
}

/**
 * Ends an application: SIGTERM, then SIGKILL after the limit. Returns whether it had to be killed and whether it is really gone.
 * Its group without the leader counts as ours only until the first clean-up after the child's end is over: until then the group was never
 * seen empty, so its number cannot have been reused. Later only members that match their record are signalled, one by one.
 */
async function stopGroup(entry, limit) {
  const { child, record } = entry;
  // Recorded members that moved to another group, and all of them after that clean-up, are proven one by one.
  const elsewhere = (now) => (record?.members ?? []).filter((m) => isAlive(m, now) && (entry.cleaned || now.get(m.pid).pgid !== child.pid));
  const signal = async (name) => { signalOwnChild(child, name); const now = await table(); if (now) { if (!entry.cleaned) signalOrphans(child.pid, now, uid, name); for (const m of elsewhere(now)) signalRecorded(m, now, name); } };
  const gone = async () => { const now = await table(); return now !== null && (entry.cleaned || groupMembers(child.pid, now).length === 0) && elsewhere(now).length === 0; };
  await signal("SIGTERM");
  for (const end = Date.now() + limit; Date.now() < end && !hurried; await sleep(100)) if (await gone()) return { killed: false, gone: true };
  if (await gone()) return { killed: false, gone: true };
  await signal("SIGKILL");
  for (let i = 0; i < 50; i++) { if (await gone()) return { killed: true, gone: true }; await sleep(100); }
  return { killed: true, gone: false };
}

async function stop(names, limit) {
  const running = names.filter((name) => children.get(name)?.child).map(async (name) => {
    const entry = children.get(name);
    if ((await stopGroup(entry, limit)).killed) entry.killed = true;
    await entry.ended;
    return entry.killed ? name : null;
  });
  return (await Promise.all(running)).filter(Boolean);
}

async function close() {
  if (closing) return;
  closing = true;
  await stop(["edge"], limits.edge);
  await stop(["marketing", "portal"], limits.web);
  await stop([...children.keys()], limits.hosts);
  process.exit(0);
}

process.on("disconnect", close);
for (const signal of ["SIGTERM", "SIGINT"]) process.on(signal, close);
process.on("SIGHUP", () => {});

process.on("message", async ({ id, type, ...message }) => {
  try {
    const value = type === "start" ? await start(message) : type === "stop" ? await stop(message.names, message.limit)
      : type === "hurry" ? (hurried = true) : await refreshMembers();
    say({ id, value: value ?? null });
  } catch (error) { say({ id, error: error.message, code: error.code }); }
});

const self = (await table())?.get(process.pid);
if (!self) process.exit(1);
replaceFile(join(directory, "host.json"), JSON.stringify(self));
saveRecord();
setInterval(() => { if (!closing) refreshMembers().catch(() => {}); }, 15_000).unref();
say({ event: "ready" });
