// Starts and stops the application processes of one run. Runs in its own session without a terminal. When the supervisor's
// channel closes for any reason, it stops everything it started and ends, so a killed supervisor leaves nothing behind.
import { openSync } from "node:fs";
import { join } from "node:path";
import { spawnGated } from "./gate.mjs";
import { groupMembers, processTable } from "./identity.mjs";
import { run } from "./run.mjs";
import { signalOrphans, signalOwnChild } from "./signal.mjs";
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
  children: Object.fromEntries([...children].filter(([, c]) => c.record).map(([name, c]) => [name, c.record])) }));

async function refreshMembers() {
  const now = await table();
  if (!now) return;
  for (const { record } of children.values()) if (record) record.members = groupMembers(record.leader.pid, now);
  saveRecord();
}

/** The child waits at a gate until its record is on disk; if this process ends before that, the child never runs the program. */
async function start({ name, file, args, cwd, env }) {
  if (closing) throw new Error("closing");
  const log = openSync(join(directory, "logs", `${name}.log`), "a", 0o600);
  const { child, open, abandon } = spawnGated(file, args, { cwd, env, log });
  const entry = { child, record: null };
  entry.done = new Promise((resolve) => {
    child.once("error", () => resolve({ code: null, signal: null }));
    child.once("exit", (code, signal) => resolve({ code, signal }));
  });
  children.set(name, entry);
  entry.ended = entry.done.then(async (result) => {
    // Next.js leaves its server behind when only its parent ends.
    if (child.pid && await stopGroup(entry, limits.orphans)) entry.killed = true;
    children.delete(name);
    if (!closing) saveRecord();
    say({ event: "exited", name, killed: entry.killed === true, ...result });
  });
  const leader = child.pid && (await table())?.get(child.pid);
  if (!leader || leader.pgid !== child.pid) { abandon(); throw new Error("not identified"); }
  entry.record = { leader, members: [leader] };
  saveRecord();
  open();
  return leader;
}

/** Ends a group: SIGTERM, then SIGKILL after the limit. Returns whether it had to be killed. */
async function stopGroup({ child }, limit) {
  const signal = async (name) => { signalOwnChild(child, name); const now = await table(); if (now) signalOrphans(child.pid, now, uid, name); };
  const gone = async () => { const now = await table(); return now !== null && groupMembers(child.pid, now).length === 0; };
  await signal("SIGTERM");
  for (const end = Date.now() + limit; Date.now() < end && !hurried; await sleep(100)) if (await gone()) return false;
  if (await gone()) return false;
  await signal("SIGKILL");
  for (let i = 0; i < 50 && !(await gone()); i++) await sleep(100);
  return true;
}

async function stop(names, limit) {
  const running = names.filter((name) => children.has(name)).map(async (name) => {
    const entry = children.get(name);
    if (await stopGroup(entry, limit)) entry.killed = true;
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
  } catch (error) { say({ id, error: error.message }); }
});

const self = (await table())?.get(process.pid);
if (!self) process.exit(1);
replaceFile(join(directory, "host.json"), JSON.stringify(self));
saveRecord();
setInterval(() => { if (!closing) refreshMembers().catch(() => {}); }, 15_000).unref();
say({ event: "ready" });
