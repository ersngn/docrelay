// `pnpm dev:stop`. Asks the running supervisor to stop, or cleans up after a crash. Changes something only while it holds the lock.
import { join } from "node:path";
import { acquireLock, releaseLock } from "./lock.mjs";
import { recoverRun } from "./recovery.mjs";
import { sanitize } from "./report.mjs";
import { latestRun, readJson } from "./runs.mjs";
import { directoryProblem, lookAt } from "./safety.mjs";
import { locations } from "./settings.mjs";
import { signalRecorded } from "./signal.mjs";
import { makeDirectory, removeDisposable, replaceFile } from "./write.mjs";

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

export async function stop(ctx) {
  const { instance, engine } = ctx, home = ctx.stateHome ?? ctx.home, places = locations(home, instance);
  const show = (text) => ctx.write(`${sanitize(text, home)}\n`);
  const unsafe = directoryProblem(places, { home, uid: ctx.uid });
  if (unsafe) { show(`Nothing was stopped: ${unsafe[0]}`); show(`Fix: ${unsafe[1]}`); return 1; }

  let asked = null, code = 0;
  for (const end = Date.now() + engine.limits.otherRun + engine.limits.stop.hosts; ; await sleep(300)) {
    const table = await engine.table(), run = latestRun(places, table);
    if (run.state === "unknown") { show("The running environment cannot be identified. Nothing was stopped."); return 1; }
    if (run.state === "running") {
      if (Date.now() >= end) { show("The environment is still stopping. Try again in a moment."); return 1; }
      if (asked !== run.number) { asked = run.number; show("Stopping the DocRelay development environment ..."); signalRecorded(run.lock.supervisor, table, "SIGTERM"); }
      continue;
    }
    if (run.state === "host") {
      if (Date.now() >= end) { show("The previous run is still stopping. Try again in a moment."); return 1; }
      continue;
    }
    if (run.state === "released" && asked === run.number) {
      const { killed = [], left = [], infrastructureStopped } = readJson(join(run.directory, "run.json")) ?? {};
      if (killed.length > 0) show(`Had to be killed after the time limit: ${killed.join(", ")}`);
      for (const { name, pid } of left) show(`A process of ${name} (PID ${pid}) could not be proven to be ours and was left alone.`);
      code = killed.length + left.length > 0 ? 1 : 0;
      if (infrastructureStopped) { show("Stopped. Your data stays."); return code; }
    }
    break;
  }

  // Nobody runs: look for leftovers of a crash and for containers that still run.
  const docker = await engine.inspectDocker();
  const crashed = latestRun(places, await engine.table()).state === "dead", running = [...docker.services.values()].some((c) => c.running);
  if (!crashed && !running && asked) { show("Stopped. Your data stays."); return code; }
  if (!crashed && !running) { show(docker.volume.state === "unknown" ? "No application runs. Docker does not answer, so its containers were not checked." : "Nothing runs."); return docker.volume.state === "unknown" && lookAt(places.state) ? 1 : 0; }
  for (const path of [places.root, places.dev, places.run]) makeDirectory(path);
  const lock = await acquireLock({ places, table: engine.table, checkout: ctx.root, uid: ctx.uid });
  if (lock.busy) return stop(ctx); // another start or stop was faster: follow it
  replaceFile(join(lock.directory, "run.json"), JSON.stringify({ phase: "stopping" }));
  try {
    const { stopped, killed, left } = lock.previous ? await recoverRun(lock.previous, { table: engine.table, uid: ctx.uid, limit: engine.limits.recovery }) : { stopped: [], killed: [], left: [] };
    if (lock.previous) removeDisposable(join(lock.previous.directory, "config"), places.run);
    if (stopped.length > 0) show(`Stopped what a crashed run left behind: ${stopped.join(", ")}`);
    if (killed.length > 0) show(`Had to be killed after the time limit: ${killed.join(", ")}`);
    for (const { name, pid } of left) show(`A process of ${name} (PID ${pid}) could not be proven to be ours and was left alone.`);
    const infrastructureStopped = !running || await engine.infrastructure(docker.endpoint).stop();
    if (!infrastructureStopped) show("PostgreSQL and Mailpit could not be stopped.");
    replaceFile(join(lock.directory, "run.json"), JSON.stringify({ phase: "stopped", killed, left, infrastructureStopped }));
    if (infrastructureStopped) show("Stopped. Your data stays.");
    return code || killed.length + left.length > 0 || !infrastructureStopped ? 1 : 0;
  } finally { releaseLock(places, lock.number); }
}
