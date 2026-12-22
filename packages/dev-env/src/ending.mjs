// Ends what the open runs still own, the same way for `pnpm dev` and `pnpm dev:stop`. Only provable processes are signalled, and only
// containers of the recorded instance on the recorded Docker engine are stopped. A record is closed only when a fresh look afterwards
// found nothing: otherwise it stays, and the next command continues with it.
import { releaseLock, settleRun } from "./lock.mjs";
import { conclude, lookAtTarget, observe, resolveOwnership } from "./outcome.mjs";
import { recoverRun } from "./recovery.mjs";

/**
 * @param run the number of the own open run, or 0
 * @param keepContainers after a failed start that did not start them
 * @param close false when this command could not take the lock, because nothing can be written
 * @returns the conclusion, with `stopped` and `foreign` for the report
 */
export async function endOpenRuns({ engine, places, instance, uid, run = 0, keepContainers = false, failed = false, killed = [], close = true }) {
  const { runs, targets } = resolveOwnership({ places, instance, table: await engine.table(), run }), all = [...killed], stopped = [], foreign = [];
  for (const view of runs) {
    const result = await recoverRun(view, { table: engine.table, uid, limit: engine.limits.recovery });
    all.push(...result.killed); stopped.push(...result.stopped); foreign.push(...result.foreign);
  }
  if (!keepContainers) for (const target of targets) {
    const look = await lookAtTarget(engine, target);
    if (look.own.length > 0) await engine.infrastructure(look.docker.endpoint).stop(target.instanceId, target.engineId).catch(() => false);
  }
  const end = conclude(await observe({ engine, places, instance, run }), { failed, killed: all });
  return { ...end, stopped, foreign, closed: end.state === "stopped" && (runs.length === 0 || (close && closeRuns(places, runs, run, end.killed))) };
}

/** Whether every record could be closed; on a full disk they stay, and a later command closes them. */
function closeRuns(places, runs, own, killed) {
  let closed = true;
  for (const view of runs) try { if (view.number === own) releaseLock(places, own, { killed }); else settleRun(places, view); } catch { closed = false; }
  return closed;
}
export const NOT_CLOSED = "The run's record could not be closed, because its file cannot be written. Free some disk space, then run pnpm dev:stop.";
