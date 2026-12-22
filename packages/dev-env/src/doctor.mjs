import { checkCertificate } from "./certificate.mjs";
import { checkDisk, diskPlaces } from "./disk.mjs";
import { inspectDocker } from "./docker.mjs";
import { processTable } from "./identity.mjs";
import { checkPorts } from "./ports.mjs";
import { fail, render } from "./report.mjs";
import { readRequirements, RequirementError } from "./requirements.mjs";
import { crashedRuns, latestRun, ownProcessIds } from "./runs.mjs";
import { DEFAULT, locations } from "./settings.mjs";
import { checkState } from "./state.mjs";
import { checkDotnet, checkNode, checkPnpm } from "./toolchain.mjs";
import { checkConfiguration, checkDependencies } from "./workspace.mjs";

const HELP = `Usage: pnpm dev:doctor

Checks whether this computer can run the local development environment. Read-only: it never starts, stops, installs,
creates, changes or deletes anything.

Exit codes: 0 ready (warnings allowed), 1 at least one blocking issue, 2 usage error or the Doctor itself failed.
`;

/** All checks; `pnpm dev` uses the same ones. Starts nothing and changes nothing. */
export async function diagnose(ctx) {
  const instance = ctx.instance ?? DEFAULT, stateHome = ctx.stateHome ?? ctx.home, places = locations(stateHome, instance);
  const requirements = readRequirements(ctx.root);
  const [pnpm, dotnet, docker, table] = await Promise.all([
    checkPnpm(requirements, ctx.env, ctx.run, ctx.root),
    checkDotnet(requirements, ctx.run),
    inspectDocker({ env: ctx.env, run: ctx.run, instance }),
    processTable(ctx),
  ]);
  const run = latestRun(places, table);
  const own = new Set(table && run.state !== "none" ? [run, ...crashedRuns(places, table)].flatMap((r) => [...ownProcessIds(r, table)]) : []);
  const [ports, certificate] = await Promise.all([
    checkPorts({ probe: ctx.probe, publishers: docker.publishers, run: ctx.run, platform: ctx.platform, own, instance }),
    checkCertificate({ platform: ctx.platform, run: ctx.run, now: ctx.now, sdks: dotnet.sdks }),
  ]);
  const state = checkState({ home: stateHome, volume: docker.volume, uid: ctx.uid, instance });
  const strangers = [...docker.services].filter(([, c]) => c.instanceId !== state.manifest?.instanceId).map(([name]) => name);
  const containers = strangers.length > 0 && state.kind !== "stop" ? [fail("Docker resources", `containers of another saved state: ${strangers.join(", ")}`, `Look at them, then remove them yourself (the volume is not affected): docker stop ${strangers.join(" ")}, then docker rm ${strangers.join(" ")}`)] : [];
  return {
    environment: state.environment, docker, certificate, state, run,
    results: [checkNode(requirements, ctx.nodeVersion), pnpm, dotnet.result, checkDependencies(ctx.root), ...checkConfiguration(ctx.root, ctx.env),
      (ctx.checkDisk ?? checkDisk)(diskPlaces({ ...ctx, stateHome })), ...docker.results, ...containers, ...ports, certificate, state.result],
  };
}

/** Returns the exit code. */
export async function main(args, ctx) {
  if (args.length === 1 && ["--help", "-h"].includes(args[0])) { ctx.write(HELP); return 0; }
  if (args.length > 0) { ctx.write(`The Doctor takes no options.\n\n${HELP}`); return 2; }
  try {
    const report = await diagnose(ctx);
    ctx.write(render({ ...report, home: ctx.home }));
    return report.results.some((r) => r.status === "FAIL") ? 1 : 0;
  } catch (error) {
    // The message of an unexpected error may contain anything, so only its type is shown.
    ctx.write(`The Doctor failed: ${error instanceof RequirementError ? error.message : `unexpected ${error?.name ?? "error"}`}\n`);
    return 2;
  }
}
