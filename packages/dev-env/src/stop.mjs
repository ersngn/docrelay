// `pnpm dev:stop`. Asks the running supervisor to stop, or ends what earlier runs left. Changes something only while it holds the lock,
// with one exception: when no lock file can be written, for example on a full disk. What is said at the end comes from outcome.mjs.
import { join } from "node:path";
import { endOpenRuns, NOT_CLOSED } from "./ending.mjs";
import { acquireLock, releaseLock } from "./lock.mjs";
import { conclude, describeEnd, observe } from "./outcome.mjs";
import { sanitize } from "./report.mjs";
import { describeRun, latestRun } from "./runs.mjs";
import { directoryProblem } from "./safety.mjs";
import { GUIDE, locations } from "./settings.mjs";
import { signalRecorded } from "./signal.mjs";
import { isLastingWriteProblem, isWriteProblem, makeDirectory, replaceFile } from "./write.mjs";

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/** @param earlier names of applications that this command killed before another one got ahead of it; null at the first look */
export async function stop(ctx, earlier = null) {
  const { instance, engine } = ctx, home = ctx.stateHome ?? ctx.home, places = locations(home, instance);
  const show = (text) => ctx.write(`${sanitize(text, home)}\n`);
  const finish = (end, closed = true) => {
    for (const line of describeEnd(end)) ctx.write(`${line.startsWith("  ") ? "  " : ""}${sanitize(line.trim(), home)}\n`);
    if (end.state === "stopped" && !closed) { show(NOT_CLOSED); return 1; }
    return end.code;
  };
  const unsafe = directoryProblem(places, { home, uid: ctx.uid });
  if (unsafe) { show(`Nothing was stopped: ${unsafe[0]}`); show(`Fix: ${unsafe[1]}`); return 1; }

  const patience = engine.limits.otherRun + engine.limits.stop.hosts;
  let asked = 0, waited = false, hostAlone = false, hung = false;
  const nothing = () => (asked ? "The request to stop was sent; look with pnpm dev:status." : earlier ? "Nothing more was stopped." : "Nothing was stopped.");
  for (let end = Date.now() + patience; ; await sleep(300)) {
    const table = await engine.table(), run = latestRun(places, table);
    if (!table) { show(`The processes of this computer could not be listed, so a running environment cannot be identified. ${nothing()}`); return 1; }
    if (run.state === "unknown") { show(`The record of the latest run is damaged, so a running environment cannot be identified. ${nothing()} See "Recovery" in ${GUIDE}.`); return 1; }
    if (run.state !== "running" && run.state !== "host") break;
    if (run.state === "host" && !hostAlone) { hostAlone = true; end = Date.now() + patience; } // it begins to stop its applications only now
    if (Date.now() >= end) {
      const pid = (run.state === "host" ? run.host : run.lock.supervisor).pid;
      // A host stops everything within its own limits, which are shorter. One that still lives hangs; the record knows its applications.
      if (run.state === "host" && !hung) { hung = true; end += 5_000; show(`The process host (PID ${pid}) does not answer any more and is ended.`); signalRecorded(run.host, table, "SIGKILL"); continue; }
      show(`The environment is still stopping (PID ${pid}). Try again in a moment.`);
      return 1;
    }
    if (run.state === "running" && run.lock.kind === "stop") { if (!waited) show("Another pnpm dev:stop is already at work; waiting for it ..."); waited = true; }
    else if (run.state === "running" && asked !== run.number) { asked = run.number; show("Stopping the DocRelay development environment ..."); signalRecorded(run.lock.supervisor, table, "SIGTERM"); }
    else if (run.state === "host") waited = true;
  }
  // Applications that the supervisor had to kill are part of this stop's result.
  const killed = [...earlier ?? [], ...(asked ? describeRun(places, asked, null).lock?.killed ?? [] : [])];

  const first = await observe({ engine, places, instance });
  if (first.runs.length === 0 && first.containers.own.length === 0) {
    const end = conclude(first, { killed });
    if (end.state === "stopped" && !asked && !waited && end.code === 0) { show(`Nothing runs.${first.looks.some((look) => !look.docker) ? " (Docker does not answer; there is no saved state and no open record of this environment.)" : ""}`); return 0; }
    return finish(end);
  }
  let lock = null;
  try {
    for (const path of [places.root, places.dev, places.run]) makeDirectory(path);
    lock = await acquireLock({ places, table: engine.table, checkout: ctx.root, kind: "stop" });
  } catch (error) {
    if (!isWriteProblem(error)) throw error;
    if (!isLastingWriteProblem(error)) { show(`No file can be written (${error.code}). ${asked || earlier ? "The clean-up is not complete." : "Nothing was stopped."} Try again.`); return 1; }
    // As long as this lasts, no start can take the lock either; whether one did meanwhile is checked again below.
    show(`No file can be written (${error.code}). Stopping what can be stopped without it ...`);
  }
  if (lock?.busy) return stop(ctx, killed); // another start or stop was faster: follow it
  // From here on an interruption would leave the clean-up half done. It is bounded, so it is finished first.
  const notNow = () => show("Finishing the clean-up first ...");
  for (const signal of ["SIGINT", "SIGTERM", "SIGHUP"]) process.on(signal, notNow);
  try {
    if (lock) try { replaceFile(join(lock.directory, "run.json"), JSON.stringify({ phase: "stopping" })); } catch { /* for display only */ }
    const isFree = async () => { if (lock) return true; const run = latestRun(places, await engine.table()); return ["none", "released", "dead"].includes(run.state) || run.lock?.supervisor.pid === process.pid; }; // "unknown" is not free
    const end = await endOpenRuns({ engine, places, instance, uid: ctx.uid, killed, close: lock !== null, isFree });
    if (end.gaveWay) { for (const signal of ["SIGINT", "SIGTERM", "SIGHUP"]) process.off(signal, notNow); return stop(ctx, end.killed); }
    if (end.stopped.length > 0) show(`Stopped what a crashed run left behind: ${end.stopped.join(", ")}`);
    for (const { pid } of end.foreign) show(`PID ${pid} now belongs to another program and was left alone.`);
    return finish(end, end.closed);
  } finally { if (lock) try { releaseLock(places, lock.number); } catch { /* it owns nothing: a later command removes it */ } }
}
