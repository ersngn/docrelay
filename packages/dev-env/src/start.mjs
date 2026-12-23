// `pnpm dev`: the supervisor. One heavy step at a time; "ready" only after every check; whatever goes wrong ends in the same
// orderly stop. It never sets a password, removes a volume or signals a process it did not start.
import { randomBytes } from "node:crypto";
import { join } from "node:path";
import { Interrupted, Stop } from "./failure.mjs";
import { startHost } from "./host-client.mjs";
import { newInstanceId } from "./infrastructure.mjs";
import { endOpenRuns, NOT_CLOSED } from "./ending.mjs";
import { acquireLock, settleRun, updateRecord } from "./lock.mjs";
import { describeEnd, findProcesses } from "./outcome.mjs";
import { prove, waitFor } from "./readiness.mjs";
import { recoverAll } from "./recovery.mjs";
import { sanitize } from "./report.mjs";
import { readJson } from "./runs.mjs";
import { directoryProblem } from "./safety.mjs";
import { generateSecrets, readSecrets, secretValues, writeConfiguration } from "./secrets.mjs";
import { belongs, GUIDE, locations } from "./settings.mjs";
import { findKeyFiles, KEY_DIRECTORIES, newKeyDirectories } from "./state.mjs";
import { status } from "./status.mjs";
import { createDirectoryAtomically, isWriteProblem, makeDirectory, removeAbandoned, removeDisposable, removeFinderFile, replaceFile, writeAdvice, writeNew } from "./write.mjs";

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const seconds = (ms) => `${(ms / 1000).toFixed(1)} s`;

/** Prints without ever printing a known secret; a closed terminal is no error. */
export function createOutput(ctx) {
  const known = new Set();
  const forms = (value) => [value, Buffer.from(value).toString("base64"), encodeURIComponent(value)];
  const cleanLine = (text) => { let out = text; for (const value of known) for (const form of forms(value)) out = out.replaceAll(form, "***"); return sanitize(out, ctx.home); };
  const clean = (text) => String(text).split("\n").map(cleanLine).join("\n");
  return { clean, protect: (values) => { for (const value of values) known.add(value); }, line: (text = "") => ctx.write(`${text === "" ? "" : clean(text)}\n`) };
}

/** Waits for the lock, or explains why this start does not happen. Returns { lock } or { code }. */
async function takeLock({ ctx, places, engine, output, cancelled }) {
  let waited = false;
  for (const end = Date.now() + engine.limits.otherRun; ;) {
    const lock = await acquireLock({ places, table: engine.table, checkout: ctx.root });
    if (!lock.busy) return { lock };
    const { state, lock: other, info } = lock.busy;
    if (state === "running" && other.kind !== "stop") {
      if (other.checkout !== ctx.root) { output.line(`The environment already runs from another checkout: ${other.checkout}\nStop it there first: pnpm dev:stop`); return { code: 1 }; }
      if (info?.phase !== "ready") { output.line(`The environment is ${info?.phase === "stopping" ? "stopping" : "already starting"}. Follow it with: pnpm dev:status`); return { code: 1 }; }
      output.line("The environment already runs.\n");
      return { code: await status(ctx) };
    }
    if (state === "unknown") { output.line(`Another run cannot be identified. Nothing was started or stopped. Try again; if it continues, see "Recovery" in ${GUIDE}.`); return { code: 1 }; }
    if (cancelled()) { output.line("Cancelled. Nothing was started, and the previous run is still stopping: pnpm dev:status"); return { code: 1 }; }
    if (!waited) output.line("Waiting for the previous run to finish stopping ...");
    waited = true;
    if (Date.now() >= end) { output.line("The previous run is still stopping. Try again in a moment, or run pnpm dev:stop."); return { code: 1 }; }
    await sleep(500);
  }
}

class Session {
  constructor({ ctx, engine, places, lock, output }) {
    Object.assign(this, { ctx, engine, places, lock, output, instance: ctx.instance });
    this.info = { phase: "starting", step: "", checkout: ctx.root, startedAt: Date.now(), monitorAt: 0, issues: [], killed: [] };
    this.record = lock.record;
    this.expected = new Set();
    this.orphans = new Set(); // applications of which a remaining process had to be killed
    this.abort = new AbortController();
    this.over = new Promise((resolve) => { this.end = (reason) => { this.reason ??= reason; this.abort.abort(); resolve(); }; });
    this.runId = `dev-${randomBytes(8).toString("hex")}`;
    this.configuration = join(lock.directory, "config");
    this.times = [];
  }

  /** For display only (`dev:status`): a failed write never stops anything. */
  save(change = {}) {
    if (this.closed) return;
    Object.assign(this.info, change);
    try { replaceFile(join(this.lock.directory, "run.json"), JSON.stringify(this.info)); this.unsaved = false; } catch (error) {
      if (!this.unsaved) this.output.line(`The status cannot be saved (${error.code ?? error.name}). Is the disk full?`);
      this.unsaved = true;
    }
  }

  /** Changes this run's own record. What is about to be created must be in it first, so a failed write stops the start. */
  own(change) { if (this.closed) throw this.reason; this.record = updateRecord(this.places, this.record, change); }

  /** One step of the start. A stop request or a failed process ends it at once. */
  async step(name, action) {
    if (this.reason) throw this.reason;
    this.save({ step: name });
    const began = Date.now(), work = action();
    work.catch(() => {}); // when it was interrupted, its own end does not matter any more
    const value = await Promise.race([work, this.over.then(() => { throw this.reason; })]);
    this.times.push([name, Date.now() - began]);
    this.output.line(`  ${name.padEnd(28)} ${seconds(Date.now() - began).padStart(8)}${typeof value === "string" ? `  ${value}` : ""}`);
    return value;
  }

  ended = () => Boolean(this.reason);
  log = (name) => this.engine.logs(this.lock.directory, name);

  async launch(name, service) {
    if (this.reason) throw this.reason; // an interrupted step must not start anything any more
    const { exited } = await this.host.start({ name, ...service });
    exited.then(({ killed }) => { if (killed) this.orphans.add(name); if (!this.expected.has(name)) this.end(new Stop(`${name} ended unexpectedly.`, "See the log file.", this.log(name))); });
  }

  /** A program that ends by itself. Returns its exit code, or null when it was stopped or too slow. */
  async job(name, service, limit) {
    if (this.reason) throw this.reason;
    this.expected.add(name);
    const { exited } = await this.host.start({ name, ...service });
    const result = await Promise.race([exited, sleep(limit).then(() => null)]);
    if (!result) await this.host.stop([name], this.engine.limits.stop.hosts).catch(() => {});
    return result?.code ?? null;
  }

  // ---- saved state

  saveManifest(change) {
    if (this.closed) return; // the lock is released
    this.manifest = { ...this.manifest, ...change };
    replaceFile(join(this.places.state, "manifest.json"), JSON.stringify(this.manifest, null, 2));
  }

  /** Records key files the API created; recorded names are never dropped. */
  updateInventory() {
    const found = findKeyFiles(this.places.state), recorded = this.manifest.keyFiles;
    const keyFiles = Object.fromEntries(KEY_DIRECTORIES.filter((dir) => recorded[dir] || found[dir]).map((dir) => [dir, [...new Set([...recorded[dir] ?? [], ...found[dir] ?? []])].sort()]));
    if (JSON.stringify(keyFiles) !== JSON.stringify(this.manifest.keyFiles)) this.saveManifest({ keyFiles });
    return found;
  }

  // ---- the stop: always the same order, also after a failure and when no file can be written

  /** Ends what this run and earlier open runs own. Returns the conclusion of outcome.mjs. */
  async shutdown() {
    const { engine, engine: { limits }, output, places, instance, host } = this, failed = this.reason instanceof Stop, killed = [...this.killedBefore ?? []];
    clearTimeout(this.guardTimer);
    this.save({ phase: "stopping" });
    if (this.leaseFile) setLease(this, 0);
    if (host) {
      // A host that does not answer within its limits is ended; the recovery below then works from the record.
      const within = async (work, limit) => { const late = Symbol("late"), result = await Promise.race([work.catch(() => []), sleep(limit).then(() => late)]); if (result === late) host.kill(); return result === late ? [] : result; };
      const stop = async (names, limit) => {
        for (const name of names) this.expected.add(name);
        if (!host.ended) killed.push(...await within(host.stop(names, limit), limit + limits.hostAnswer));
      };
      await stop(["edge"], limits.stop.edge);
      await stop(["marketing", "portal"], limits.stop.web);
      await stop(["api", "worker", "migrator", "build-api", "build-worker", "build-migrator"], limits.stop.hosts);
      await within(host.close(), limits.hostAnswer);
    }
    killed.push(...this.orphans);
    await this.infrastructure?.idle(); // an interrupted Docker command ends within its own limit
    if (this.manifest) try { this.updateInventory(); } catch { output.line("The key files could not be checked while stopping."); }
    let removed = true;
    try { removeDisposable(this.configuration, places.run); } catch { removed = false; output.line("This run's configuration files could not be removed; the next command tries again."); }
    // A request to stop ends the containers, too. After a failure, containers that ran before this start stay as they were.
    const end = await endOpenRuns({ engine, places, instance, uid: this.ctx.uid, run: this.lock.number, keepContainers: failed && !this.startedContainers, failed, killed, close: removed });
    this.save({ phase: failed ? "failed" : end.state });
    this.closed = true;
    return end;
  }
}

/** Every reason to end that is not a plain Stop or a request. */
function asStop(error) {
  if (error instanceof Stop || error instanceof Interrupted) return error;
  if (isWriteProblem(error)) return new Stop(`A file could not be written (${error.code}).`, `${writeAdvice(error)} Then run pnpm dev again. Your data stays.`);
  return new Stop(`Unexpected ${error?.name ?? "error"}.`, "Run pnpm dev:doctor.");
}

async function bringUp(session) {
  const { ctx, engine, places, instance, output } = session, { limits, database: db, checks } = engine;

  const report = await session.step("Checks", async () => {
    const found = await engine.diagnose();
    // Containers of an open run belong to its own Docker engine; a second environment beside it on another engine would share its ports and keys.
    if (found.docker.engineId && session.lock.previous.some(({ lock }) => lock?.docker && lock.docker.engineId !== found.docker.engineId)) {
      throw new Stop("An earlier run is still open on another Docker engine than the one Docker selects now.", "Run pnpm dev:stop: it uses the earlier engine by itself. Then check \"docker context ls\".");
    }
    const blocking = found.results.filter((r) => r.status === "FAIL" || r.blocksStart);
    if (blocking.length > 0) throw new Stop(blocking.map((r) => `${r.label}: ${r.detail}\n      Fix: ${r.fix}`).join("\n"), "Then run pnpm dev again. All checks: pnpm dev:doctor");
    return found;
  });
  const warnings = report.results.filter((r) => r.status === "WARN" && r !== report.state.result);
  for (const w of warnings) output.line(`  Note: ${w.label}: ${w.detail}`);
  // Ports and database sessions are checked, but a leftover without either would stay unnoticed.
  if (report.state.manifest && !session.record.reference) output.line(`  Note: The records of earlier runs are missing. Whether processes of them still run is not known; see "Recovery" in ${GUIDE}.`);

  const certificate = await session.step("Certificate", async () => {
    // The Doctor's exit code is not enough: this needs a certificate that is certainly trusted (no HTTP fallback).
    if (!report.certificate.fingerprint) throw new Stop("No trusted development certificate was identified.", report.certificate.fix ?? "Run pnpm dev:doctor.");
    const file = engine.certificateFile(report.certificate.fingerprint);
    if (file.problem) throw new Stop(`HTTPS certificate: ${file.problem[0]}`, file.problem[1]);
    return { certificate: file.path, fingerprint: report.certificate.fingerprint };
  });

  const infrastructure = session.infrastructure = engine.infrastructure(report.docker.endpoint, report.docker.engineId);
  session.manifest = report.state.kind === "stop" ? undefined : report.state.manifest ?? undefined;

  await session.step("Saved state", async () => {
    const { kind, manifest } = report.state;
    if (kind === "stop") throw new Stop(report.state.result.detail, report.state.result.fix);
    const { endpoint, engineId, volume } = report.docker, { reference } = session.record;
    if (kind === "resume" && volume.state === "absent" && reference?.instanceId === manifest.instanceId && reference.volume === "present" && reference.engineId !== engineId) {
      throw new Stop("The interrupted setup belongs to another Docker engine than the one Docker selects now.", "Switch back (\"docker context ls\", \"docker context use\"), then run pnpm dev again.");
    }
    const instanceId = kind === "first" ? newInstanceId() : manifest.instanceId, docker = { endpoint, engineId, instanceId, volume: volume.state === "present" ? "present" : "intended" };
    // From here on this run owns something: first the record, then the resources.
    for (const name of ["processes.json", "commands.json"]) replaceFile(join(session.lock.directory, name), JSON.stringify({ children: {} }));
    session.own({ docker, processes: true });
    // Earlier runs: their processes are gone, and their containers, on the same engine, are this run's from now on.
    for (const run of session.lock.previous) settleRun(places, run);
    removeAbandoned(places.state, ctx.uid);
    if (kind === "first") {
      removeFinderFile(places.state);
      createDirectoryAtomically(places.state, {
        "secrets.json": JSON.stringify(generateSecrets(), null, 2),
        "manifest.json": JSON.stringify({ schemaVersion: 2, instance: instance.name, instanceId, phase: "initializing", volume: instance.volume, bootstrapSha256: null, keyFiles: Object.fromEntries(KEY_DIRECTORIES.map((d) => [d, []])) }, null, 2),
      }, KEY_DIRECTORIES);
    }
    session.manifest = kind === "first" ? readJson(join(places.state, "manifest.json")) : manifest;
    session.secrets = readSecrets(places.state);
    if (!session.secrets) throw new Stop("The saved secrets cannot be read.", `Do not delete anything. See "Recovery" in ${GUIDE}.`);
    output.protect(secretValues(session.secrets));
    if (kind !== "existing" && volume.state === "absent") {
      await infrastructure.createVolume(instanceId);
      session.own({ docker: { ...docker, volume: "present" } });
    }
    for (const dir of newKeyDirectories(session.manifest)) makeDirectory(join(places.state, dir)); // an environment from before it; the inventory records it now
    session.updateInventory();
    return { first: "first-time setup", resume: "resuming an interrupted setup", existing: "existing" }[kind];
  });
  const { secrets, manifest: { instanceId } } = session, initializing = session.manifest.phase === "initializing";

  await session.step("PostgreSQL and Mailpit", async () => {
    writeConfiguration({ directory: session.configuration, root: ctx.root, secrets, instance, instanceId, settings: engine.hostSettings({ runId: session.runId, state: places.state, secrets }) });
    const commands = join(session.lock.directory, "commands.json");
    const record = (leader) => replaceFile(commands, JSON.stringify({ children: leader ? { "docker compose": { leader, members: [leader] } } : {} }));
    session.startedContainers = ![...report.docker.services.values()].some((c) => c.running);
    await infrastructure.up(session.configuration, limits.firstUp, { signal: session.abort.signal, record });
    let missing = false; // the very first start of the image runs a temporary server without our database, so only the limit decides then
    // Only the server's own answer proves that the database is missing; a failed query never does.
    const exists = await waitFor(async () => {
      const found = await infrastructure.databaseExists();
      if (found === false) missing = true;
      return found === true || (found === false && !initializing) ? found : undefined;
    }, { limit: limits.sessions, ended: session.ended });
    if (exists === undefined && !missing) throw new Stop("PostgreSQL did not answer.", "Do not delete anything: this says nothing about your data. Run pnpm dev again; if it continues, restart Docker.");
    if (!exists && initializing) throw new Stop("The first setup of the database was interrupted before it was created.", `See "Recovery" in ${GUIDE}.`);
    if (!exists) throw new Stop("PostgreSQL runs, but the volume no longer contains the database docrelay.", `Do not delete anything. See "Recovery" in ${GUIDE}.`);
  });

  const refuseForeignUse = async () => {
    const quiet = await waitFor(async () => ((await db.sessions(infrastructure)).length === 0 ? true : undefined), { limit: limits.sessions, ended: session.ended });
    if (!quiet) throw new Stop(`Another process uses this database (${(await db.sessions(infrastructure)).map((s) => s.role).join(", ")}).`, "Find and stop it yourself; no process was stopped.");
    const unknown = await db.unknownMigrations(infrastructure, ctx.root);
    if (unknown.length > 0) throw new Stop(`The database is newer than this checkout (${unknown.length} unknown migration(s), for example ${unknown[0]}).`, "Switch to the branch that created them, or update this one. No migration was run.");
  };

  await session.step("Database checks", async () => {
    // Everything that can refuse this database comes before anything that changes it.
    await refuseForeignUse();
    if (findKeyFiles(places.state)["outbound-keys"].length === 0 && await db.outboundMessages(infrastructure) > 0) {
      throw new Stop("The database holds queued emails, but the key that protects them is missing.", `Do not delete anything. See "Recovery" in ${GUIDE}.`);
    }
    if (!initializing) await db.verifyRoles(infrastructure, secrets, { onlyExisting: true });
  });

  await session.step("Database roles", async () => {
    const hash = db.sha256(db.bootstrapScript(ctx.root));
    if (initializing) await db.createRoles(infrastructure, ctx.root, secrets);
    else if (session.manifest.bootstrapSha256 !== hash) await db.repeatBootstrap(infrastructure, ctx.root);
    await db.verifyRoles(infrastructure, secrets);
    if (session.manifest.bootstrapSha256 !== hash) session.saveManifest({ bootstrapSha256: hash });
  });

  try { session.host = await startHost({ directory: session.lock.directory, limits: limits.stop }); } catch (error) { throw isWriteProblem(error) ? error : new Stop("The process host did not start.", "Is the disk full? See the log file.", session.log("process-host")); }
  session.host.over.then(() => { if (session.info.phase !== "stopping") session.end(new Stop("The process host ended unexpectedly.", "Run pnpm dev again.", session.log("process-host"))); });

  const directory = engine.build.directory(places);
  await session.step(".NET build", async () => {
    makeDirectory(directory);
    const stamp = await engine.build.stamp(), stampFile = join(directory, "stamp"); // before the build: an edit during it is not missed
    if (engine.build.isBuilt(directory, stamp)) return "unchanged, reused";
    removeDisposable(stampFile, places.build);
    for (const job of engine.build.jobs(directory)) {
      if (await session.job(job.name, job, limits.build) !== 0) {
        if (!session.reason) for (const line of engine.build.errors(session.log(job.name))) output.line(`      ${line}`);
        throw new Stop("The .NET build failed.", "Fix the error, then run pnpm dev again.", session.log(job.name));
      }
    }
    writeNew(stampFile, stamp);
    return undefined;
  });

  const keyFile = join(session.configuration, "edge-key"), leaseFile = session.leaseFile = join(session.configuration, "edge-lease"), edgeKey = session.edgeKey = randomBytes(32).toString("hex");
  output.protect([edgeKey]);
  const services = engine.services({ build: directory, configuration: session.configuration, keyFile, leaseFile, runId: session.runId, certificate });

  await session.step("Migrations", async () => {
    await refuseForeignUse(); // again: the build in between can take minutes
    const code = await session.job("migrator", services.migrator, limits.migrate);
    if (code !== 0) throw new Stop(`The Migrator failed (exit code ${code ?? "none"}).`, "The applications were not started.", session.log("migrator"));
  });

  await session.step("API", async () => {
    await session.launch("api", services.api);
    await prove(() => checks.api({ runId: session.runId, db: infrastructure }), { limit: limits.api, ended: session.ended, log: session.log("api"), what: "The API" });
    if (session.updateInventory()["api-keys"].length === 0) throw new Stop("The API created no key file.", "See the log file.", session.log("api"));
  });

  await session.step("Worker", async () => {
    const hasEmailKey = findKeyFiles(places.state)["outbound-keys"].length > 0;
    await session.launch("worker", services.worker);
    await prove(() => checks.worker({ runId: session.runId, db: infrastructure, directory: session.lock.directory, hasEmailKey }), { limit: limits.worker, ended: session.ended, log: session.log("worker"), what: "The Worker" });
    if (initializing) session.saveManifest({ phase: "ready" });
  });

  const authority = await session.step("Portal and HTTPS", async () => {
    writeNew(keyFile, edgeKey);
    await session.launch("portal", services.portal);
    // First the refusal: the edge opens only when the internal port provably answers nobody else.
    const state = await waitFor(async () => { const found = await checks.internalPort(); return found === "silent" ? undefined : found; }, { limit: limits.web, ended: session.ended });
    if (state === "open") throw new Stop("The Portal's internal port answers without the edge key, so HTTPS was not opened.", "The guard does not work with this Node.js or Next.js version. Report it.", session.log("portal"));
    if (state !== "closed" || !await waitFor(async () => await checks.portalAnswers(edgeKey) || undefined, { limit: limits.web, ended: session.ended })) throw new Stop("The Portal did not start.", "See the log file.", session.log("portal"));
    await verifyGuard(session);
    keepVerifying(session).catch((error) => session.end(asStop(error))); // from here on, also during the rest of the start
    await session.launch("edge", services.edge);
    const found = await waitFor(() => checks.authority(certificate.fingerprint), { limit: limits.edge, ended: session.ended });
    if (!found) throw new Stop("The HTTPS edge did not start with the trusted certificate.", "See the log file.", session.log("edge"));
    await prove(() => checks.portal({ authority: found }), { limit: limits.web, ended: session.ended, log: session.log("portal"), what: "The Portal" });
    return { found };
  });

  await session.step("Marketing", async () => {
    await session.launch("marketing", services.marketing);
    await prove(checks.marketing, { limit: limits.web, ended: session.ended, log: session.log("marketing"), what: "Marketing" });
  });

  session.authority = authority.found;
  await session.step("Final check", async () => {
    await session.host.refresh();
    const ok = await waitFor(async () => { await verifyGuard(session); return (await checkHealth(session)).length === 0 ? true : undefined; }, { limit: limits.edge, ended: session.ended });
    if (!ok) throw new Stop(`Not everything is healthy: ${session.info.issues.join(", ")}.`, "See the log files.", join(session.lock.directory, "logs"));
  });
}

/** Lets the edge forward for a while, or not at all (0). Returns false when a permission could not be saved; without a file the edge does not forward. */
function setLease(session, until) {
  session.permit = until;
  try { replaceFile(session.leaseFile, String(until)); return true; } catch { try { removeDisposable(session.leaseFile, session.places.run); } catch { /* the last one ends by itself within seconds */ } return until === 0; }
}

/**
 * Proves both sides of the internal port's guard: without the key it refuses, with the key the Portal answers. Only then the edge may
 * forward, for a short time. An answer without the key ends the environment at once. Without a proof the environment is degraded, forwarding
 * is suspended, and after the recovery window the environment stops.
 */
function verifyGuard(session) {
  session.verifying ??= proveGuard(session).finally(() => { session.verifying = undefined; }); // one at a time: an old answer never replaces a newer one
  return session.verifying;
}

async function proveGuard(session) {
  const { engine, engine: { limits }, output } = session, began = Date.now(), found = await engine.checks.internalPort().catch(() => "silent");
  if (session.reason) return;
  if (found === "open") {
    setLease(session, 0);
    session.end(new Stop("The Portal's internal port answers without the edge key.", "The environment was stopped. Report this.", session.log("portal")));
    return;
  }
  const proven = found === "closed" && await engine.checks.portalAnswers(session.edgeKey).catch(() => false);
  if (session.reason) return;
  // The permission counts from the start of the proof. When it cannot be saved, the edge does not forward, and that is the same as no proof.
  if (proven && setLease(session, began + limits.lease)) {
    if (session.unprovenSince) output.line("The Portal's protection is verified again. HTTPS forwarding resumed.");
    session.unprovenSince = 0;
    clearTimeout(session.guardTimer);
    session.save({ guard: "verified" });
    return;
  }
  if (!session.unprovenSince) {
    session.unprovenSince = Date.now();
    setLease(session, 0);
    session.save({ guard: "unverified" });
    output.line(`Degraded: the Portal's internal port does not answer as it should or the result cannot be saved, so its protection is not verified. HTTPS forwarding is suspended (at most ${Math.round(limits.guardWindow / 1000)} s, then everything stops).`);
    session.guardTimer = setTimeout(() => session.end(new Stop(`The protection of the Portal's internal port could not be verified for ${Math.round(limits.guardWindow / 1000)} seconds.`, "Start again: pnpm dev", session.log("portal"))), limits.guardWindow);
  }
}

async function keepVerifying(session) {
  const { limits } = session.engine;
  while (!session.reason) {
    await Promise.race([sleep(session.unprovenSince || session.permit - Date.now() < 2 * limits.guard ? limits.guardRetry : limits.guard), session.over]);
    if (!session.reason) await verifyGuard(session);
  }
}

/** One round of the other checks, with the latest result of the guard check. Everything it finds is reported as degraded. */
async function checkHealth(session) {
  const { engine, infrastructure, instance } = session, issues = [];
  const [page, docker] = await Promise.all([engine.checks.edge(session.authority).catch(() => false), infrastructure.inspect().catch(() => null)]);
  if (session.unprovenSince || !page) issues.push("portal");
  for (const [name, label] of [[instance.containers[0], "postgres"], [instance.containers[1], "mailpit"]]) { const found = docker?.services.get(name); if (!found?.healthy || !belongs(found, session.manifest)) issues.push(label); }
  try { session.updateInventory(); } catch { issues.push("key files"); }
  if (!session.reason) session.save({ monitorAt: Date.now(), issues });
  return issues;
}

/** Repeats the health checks. The guard has its own loop: a hanging Docker must not delay it. */
async function keepWatch(session) {
  let before = "";
  while (!session.reason) {
    await Promise.race([sleep(session.engine.limits.monitor), session.over]);
    if (session.reason) return;
    const issues = (await Promise.race([checkHealth(session), session.over]))?.join(", ");
    if (session.reason) return;
    if (issues !== before) session.output.line(issues ? `Degraded: ${issues}` : "Everything is healthy again.");
    before = issues;
  }
}

export async function start(ctx) {
  const { instance, engine } = ctx, places = locations(ctx.stateHome ?? ctx.home, instance), output = createOutput(ctx);
  const unsafe = directoryProblem(places, { home: ctx.stateHome ?? ctx.home, uid: ctx.uid });
  if (unsafe) { output.line(`pnpm dev did not start: ${unsafe[0]}\n  Fix: ${unsafe[1]}`); return 1; }

  let session, asked = 0, announced = 0;
  const onSignal = (signal) => {
    const now = Date.now();
    if (now - asked < engine.limits.signals) return; // one Ctrl+C arrives twice when pnpm forwards it as well
    if (!session) { asked = now; return; } // acted on as soon as the lock is ours
    if (!session.reason) { asked = now; session.end(new Interrupted()); return; }
    if (signal === "SIGINT" && announced && now - announced >= engine.limits.signals && !session.force) { asked = now; session.force = true; output.line("Not waiting any longer for the applications."); session.host?.hurry(); }
  };
  for (const signal of ["SIGINT", "SIGTERM", "SIGHUP"]) process.on(signal, () => onSignal(signal));

  let taken;
  try {
    for (const path of [places.root, places.dev, places.run, places.build]) makeDirectory(path);
    taken = await takeLock({ ctx, places, engine, output, cancelled: () => asked > 0 });
  } catch (error) {
    if (!isWriteProblem(error)) throw error;
    output.line(`pnpm dev did not start: its folder cannot be written (${error.code}). ${writeAdvice(error)} Nothing was changed.`);
    return 1;
  }
  const { lock, code } = taken;
  if (!lock) return code;
  session = new Session({ ctx, engine, places, lock, output });
  session.save();
  if (asked) session.end(new Interrupted());

  try {
    if (lock.previous.length > 0) {
      if (lock.previous.some((run) => run.damaged)) throw new Stop("The record of an earlier run is damaged, so it is not known what of it still runs.", `See "Recovery" in ${GUIDE}.`);
      const { stopped, killed } = await recoverAll(lock.previous, { table: engine.table, uid: ctx.uid, limit: engine.limits.recovery });
      session.killedBefore = killed;
      if (stopped.length > 0) output.line(`Stopped what a crashed run left behind: ${stopped.join(", ")}${killed.length > 0 ? ` (killed: ${killed.join(", ")})` : ""}`);
      const now = await engine.table(), left = now ? findProcesses(lock.previous, now) : null;
      if (!left) throw new Stop("The processes of this computer could not be listed.", "Try again.");
      if (left.active.length + left.unproven.length > 0) throw new Stop(`Processes of an earlier run are still there: ${[...left.active, ...left.unproven].map((p) => `${p.name} (PID ${p.pid})`).join(", ")}.`, "Look at them; run pnpm dev:stop, or stop them yourself if they could not be proven to be ours.");
    }
    output.line("Starting the DocRelay development environment\n");
    await bringUp(session);
    session.killedBefore = []; // part of the result of a start that fails or is cancelled, not of a later stop
    session.save({ phase: "ready", step: "", readyAt: Date.now(), times: session.times });
    output.line(`\nReady after ${seconds(Date.now() - session.info.startedAt)}.\n\n  Portal      ${instance.portal}\n  Marketing   ${instance.marketing}\n  Emails      ${instance.mailpit}\n  API         ${instance.api}`);
    output.line(`  Logs        ${join(lock.directory, "logs")}\n\nStop with Ctrl+C or pnpm dev:stop. Your data stays.`);
    await keepWatch(session);
  } catch (error) {
    session.end(asStop(error));
  }
  const failure = session.reason instanceof Stop ? session.reason : null;
  if (failure) output.line(`\nThe environment stops: ${failure.message}\n  Fix: ${failure.fix}${failure.log ? `\n  Log: ${failure.log}` : ""}`);
  output.line("\nStopping ...");
  announced = Date.now();
  try {
    const end = await session.shutdown();
    for (const line of describeEnd(end)) output.line(line);
    if (end.state !== "stopped" || end.closed) return end.code;
    output.line(NOT_CLOSED);
    return 1;
  } catch (error) { output.line(`The stop did not finish (${error?.name ?? "error"}), so it is not known what still runs. Run pnpm dev:stop.`); return 1; }
}
