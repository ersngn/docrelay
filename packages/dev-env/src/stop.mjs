// `pnpm dev:stop`. Asks the running supervisor to stop, or cleans up after a crash. Changes something only while it holds the lock.
// What is said at the end comes from outcome.mjs, which looks again.
import { join } from "node:path";
import { acquireLock, releaseLock, settleRun } from "./lock.mjs";
import { conclude, observe, somethingLeft } from "./outcome.mjs";
import { recoverAll } from "./recovery.mjs";
import { sanitize } from "./report.mjs";
import { crashedRuns, latestRun, readJson } from "./runs.mjs";
import { directoryProblem, lookAt } from "./safety.mjs";
import { locations } from "./settings.mjs";
import { signalRecorded } from "./signal.mjs";
import { readManifest } from "./state.mjs";
import { makeDirectory, replaceFile } from "./write.mjs";

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

export async function stop(ctx) {
  const { instance, engine } = ctx, home = ctx.stateHome ?? ctx.home, places = locations(home, instance);
  const show = (text) => ctx.write(`${sanitize(text, home)}\n`);
  const finish = (observation, options) => { const end = conclude(observation, { existed: lookAt(places.state) !== null, ...options }); for (const line of end.lines) ctx.write(`${line.startsWith("  ") ? "  " : ""}${sanitize(line.trim(), home)}\n`); return end; };
  const unsafe = directoryProblem(places, { home, uid: ctx.uid });
  if (unsafe) { show(`Nothing was stopped: ${unsafe[0]}`); show(`Fix: ${unsafe[1]}`); return 1; }

  let asked = 0, waited = false;
  for (const end = Date.now() + engine.limits.otherRun + engine.limits.stop.hosts; ; await sleep(300)) {
    const table = await engine.table(), run = latestRun(places, table);
    if (run.state === "unknown" || !table) { show("The running environment cannot be identified. Nothing was stopped."); return 1; }
    if (run.state !== "running" && run.state !== "host") break;
    if (Date.now() >= end) { show("The environment is still stopping. Try again in a moment."); return 1; }
    if (run.state === "running" && run.lock.kind === "stop") { if (!waited) show("Another pnpm dev:stop is already at work; waiting for it ..."); waited = true; }
    else if (run.state === "running" && asked !== run.number) { asked = run.number; show("Stopping the DocRelay development environment ..."); signalRecorded(run.lock.supervisor, table, "SIGTERM"); }
    else if (run.state === "host") waited = true;
  }
  // Applications that the supervisor had to kill are part of this stop's result.
  const killed = asked ? readJson(join(places.run, String(asked), "run.json"))?.killed ?? [] : [];

  const first = await observe({ engine, places, instance });
  const crashed = crashedRuns(places, await engine.table());
  if (!somethingLeft(first) && crashed.length === 0) {
    if (!asked && !waited && first.processes && (first.containers || !lookAt(places.state))) { show("Nothing runs."); return 0; }
    return finish(first, { killed }).code;
  }
  for (const path of [places.root, places.dev, places.run]) makeDirectory(path);
  const lock = await acquireLock({ places, table: engine.table, checkout: ctx.root, kind: "stop" });
  if (lock.busy) return stop(ctx); // another start or stop was faster: follow it
  // From here on an interruption would leave the clean-up half done. It is bounded, so it is finished first.
  const notNow = () => show("Finishing the clean-up first ...");
  for (const signal of ["SIGINT", "SIGTERM", "SIGHUP"]) process.on(signal, notNow);
  replaceFile(join(lock.directory, "run.json"), JSON.stringify({ phase: "stopping" }));
  try {
    const result = await recoverAll(lock.previous, { table: engine.table, uid: ctx.uid, limit: engine.limits.recovery }, (run) => settleRun(places, run));
    if (result.stopped.length > 0) show(`Stopped what a crashed run left behind: ${result.stopped.join(", ")}`);
    for (const { pid } of result.foreign) show(`PID ${pid} now belongs to another program and was left alone.`);
    const { endpoint } = await engine.inspectDocker(); // the crashed run may have started containers meanwhile
    if (endpoint) await engine.infrastructure(endpoint).stop(readManifest(places.state, instance)?.instanceId);
    const end = finish(await observe({ engine, places, instance }), { killed: [...killed, ...result.killed] });
    replaceFile(join(lock.directory, "run.json"), JSON.stringify({ phase: end.state, killed: result.killed }));
    return end.code;
  } finally { releaseLock(places, lock.number); }
}
