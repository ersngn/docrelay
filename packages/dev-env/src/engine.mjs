// The real parts behind start, stop and status. Tests replace single functions; nothing else selects another engine.
import { join } from "node:path";
import { readFileSync } from "node:fs";
import { buildArguments, buildDirectory, compilerErrors, fingerprint, HOSTS, isBuilt } from "./build.mjs";
import { certificateFile } from "./certificate.mjs";
import { createChange } from "./change.mjs";
import * as database from "./database.mjs";
import { diagnose } from "./doctor.mjs";
import { processTable } from "./identity.mjs";
import { createInfrastructure } from "./infrastructure.mjs";
import * as readiness from "./readiness.mjs";
import { buildEnvironment, describeServices, hostSettings } from "./services.mjs";
import { LEASE } from "./settings.mjs";
import { edgeAuthority, edgeRequest } from "./web.mjs";

export const LIMITS = {
  otherRun: 90_000, firstUp: 600, build: 600_000, sessions: 10_000, migrate: 300_000, api: 60_000, worker: 60_000, web: 180_000, edge: 30_000,
  monitor: 15_000,
  // The guard of the internal port: checked every 5 s (every second while unproven); the edge forwards only for `lease` after a proof; after
  // `guardWindow` without a proof the environment stops (owner decision of 2026-12-22, design section 3.11).
  hostAnswer: 15_000, // how much longer than its own limits the process host may take to answer
  guard: 5_000, guardRetry: 1_000, lease: LEASE, guardWindow: 60_000,
  stop: { edge: 5_000, web: 10_000, hosts: 40_000, orphans: 3_000 }, recovery: 40_000, signals: 1_000,
};

export function createEngine(ctx) {
  const { instance, root, env, run } = ctx;
  return {
    limits: LIMITS,
    table: () => processTable(ctx),
    diagnose: () => diagnose(ctx),
    certificateFile: (fingerprintOfTrusted) => certificateFile({ platform: ctx.platform, home: ctx.home, fingerprint: fingerprintOfTrusted, uid: ctx.uid }),
    infrastructure: (endpoint, engineId) => createInfrastructure({ instance, root, run, change: createChange(instance, { table: () => processTable(ctx) }), endpoint, engineId }),
    database,
    build: {
      directory: (places) => buildDirectory(places, root),
      stamp: async () => fingerprint(root, (await run("dotnet", ["--version"], { cwd: root })).stdout.trim()),
      isBuilt,
      jobs: (directory) => HOSTS.map((host) => ({ name: `build-${host.toLowerCase()}`, file: "dotnet", args: buildArguments(directory, host), cwd: root, env: buildEnvironment(env) })),
      errors: (path) => compilerErrors(readFileSync(path, "utf8")),
    },
    services: (options) => describeServices({ instance, root, env, ...options }),
    hostSettings: (options) => hostSettings({ instance, ...options }),
    checks: {
      api: (options) => readiness.checkApi({ instance, ...options }),
      worker: readiness.checkWorker,
      internalPort: (options) => readiness.probeInternalPort(instance, options),
      portalAnswers: (key) => readiness.portalAnswers(instance, key),
      authority: (fingerprintOfTrusted) => edgeAuthority(instance.ports.portal, fingerprintOfTrusted),
      portal: (options) => readiness.checkPortal({ instance, ...options }),
      marketing: () => readiness.checkMarketing({ instance }),
      // The cheapest page through the edge: the language redirect of "/".
      edge: async (authority) => { const reply = await edgeRequest(instance.ports.portal, authority, "/"); return reply.status === 307 && /^\/(tr|en)$/.test(reply.headers.location ?? ""); },
    },
    logs: (directory, name) => join(directory, "logs", `${name}.log`),
  };
}
