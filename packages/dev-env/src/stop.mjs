// `pnpm dev:stop`. Asks the running supervisor to stop, or cleans up after a crash. Changes something only while it holds the lock.
// "Stopped" is printed only when it is certain; an unanswered question is a failure, not a success.
import { join } from "node:path";
import { acquireLock, releaseLock, settleRun } from "./lock.mjs";
import { recoverAll } from "./recovery.mjs";
import { sanitize } from "./report.mjs";
import { crashedRuns, latestRun, readJson } from "./runs.mjs";
import { directoryProblem, lookAt } from "./safety.mjs";
import { locations } from "./settings.mjs";
import { signalRecorded } from "./signal.mjs";
import { readManifest } from "./state.mjs";
import { makeDirectory, replaceFile } from "./write.mjs";

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const CONTAINERS = "PostgreSQL and Mailpit still run, or Docker does not answer, so they were not stopped. Look at: docker ps";

export async function stop(ctx) {
  const { instance, engine } = ctx, home = ctx.stateHome ?? ctx.home, places = locations(home, instance);
  const show = (text) => ctx.write(`${sanitize(text, home)}\n`);
  const report = ({ killed = [], left = [], foreign = [] }) => {
    if (killed.length > 0) show(`Had to be killed after the time limit: ${killed.join(", ")}`);
    for (const { name, pid } of left) show(`A process of ${name} (PID ${pid}) could not be proven to be ours and was left alone.`);
    for (const { pid } of foreign) show(`PID ${pid} now belongs to another program and was left alone.`);
    return killed.length + left.length > 0 ? 1 : 0;
  };
  const unsafe = directoryProblem(places, { home, uid: ctx.uid });
  if (unsafe) { show(`Nothing was stopped: ${unsafe[0]}`); show(`Fix: ${unsafe[1]}`); return 1; }

  let asked = 0, waited = false, code = 0;
  for (const end = Date.now() + engine.limits.otherRun + engine.limits.stop.hosts; ; await sleep(300)) {
    const table = await engine.table(), run = latestRun(places, table);
    if (run.state === "unknown") { show("The running environment cannot be identified. Nothing was stopped."); return 1; }
    if (run.state !== "running" && run.state !== "host") {
      if (asked && asked === run.number && run.state === "released") {
        const info = readJson(join(run.directory, "run.json")) ?? {};
        code = report(info);
        if (info.infrastructureStopped === true) { show("Stopped. Your data stays."); return code; }
      }
      break;
    }
    if (Date.now() >= end) { show("The environment is still stopping. Try again in a moment."); return 1; }
    if (run.state === "running" && run.lock.kind === "stop") { if (!waited) show("Another pnpm dev:stop is already at work; waiting for it ..."); waited = true; }
    else if (run.state === "running" && asked !== run.number) { asked = run.number; show("Stopping the DocRelay development environment ..."); signalRecorded(run.lock.supervisor, table, "SIGTERM"); }
    else if (run.state === "host") waited = true;
  }

  // Nobody runs: look for leftovers of a crash and for containers that still run.
  const docker = await engine.inspectDocker(), answered = docker.volume.state !== "unknown";
  const table = await engine.table();
  if (!table) { show("The processes of this computer could not be listed. Nothing was stopped."); return 1; }
  const crashed = crashedRuns(places, table), running = [...docker.services.values()].some((c) => c.running);
  if (crashed.length === 0 && !running) {
    if (answered) { show(asked || waited ? "Stopped. Your data stays." : "Nothing runs."); return code; }
    if (!asked && !waited && !lookAt(places.state)) { show("Nothing runs. Docker does not answer."); return 0; }
    show(`No application runs. ${CONTAINERS}`);
    return 1;
  }
  for (const path of [places.root, places.dev, places.run]) makeDirectory(path);
  const lock = await acquireLock({ places, table: engine.table, checkout: ctx.root, kind: "stop" });
  if (lock.busy) return stop(ctx); // another start or stop was faster: follow it
  // From here on an interruption would leave the clean-up half done. It is bounded, so it is finished first.
  const finish = () => show("Finishing the clean-up first ...");
  for (const signal of ["SIGINT", "SIGTERM", "SIGHUP"]) process.on(signal, finish);
  replaceFile(join(lock.directory, "run.json"), JSON.stringify({ phase: "stopping" }));
  try {
    const result = await recoverAll(lock.previous, { table: engine.table, uid: ctx.uid, limit: engine.limits.recovery }, (run) => settleRun(places, run));
    if (result.stopped.length > 0) show(`Stopped what a crashed run left behind: ${result.stopped.join(", ")}`);
    code = report(result) || code;
    const infrastructureStopped = answered && await engine.infrastructure(docker.endpoint).stop(readManifest(places.state, instance)?.instanceId); // looks again: the crashed run may have started some
    replaceFile(join(lock.directory, "run.json"), JSON.stringify({ phase: "stopped", ...result, infrastructureStopped }));
    if (!infrastructureStopped) { show(CONTAINERS); return 1; }
    show(result.left.length > 0 ? "Everything else is stopped. Your data stays." : "Stopped. Your data stays.");
    return code;
  } finally { releaseLock(places, lock.number); }
}
