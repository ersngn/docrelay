// `pnpm dev`: the supervisor. One heavy step at a time; "ready" only after every check; whatever goes wrong ends in the same
// orderly stop. It never sets a password, removes a volume or signals a process it did not start.
import { randomBytes } from "node:crypto";
import { join } from "node:path";
import { Interrupted, Stop } from "./failure.mjs";
import { startHost } from "./host-client.mjs";
import { newInstanceId } from "./infrastructure.mjs";
import { acquireLock, releaseLock, settleRun } from "./lock.mjs";
import { prove, waitFor } from "./readiness.mjs";
import { recoverAll, recoverRun } from "./recovery.mjs";
import { sanitize } from "./report.mjs";
import { readJson } from "./runs.mjs";
import { directoryProblem } from "./safety.mjs";
import { generateSecrets, readSecrets, secretValues, writeConfiguration } from "./secrets.mjs";
import { belongs, GUIDE, locations } from "./settings.mjs";
import { findKeyFiles, KEY_DIRECTORIES } from "./state.mjs";
import { status } from "./status.mjs";
import { createDirectoryAtomically, makeDirectory, removeAbandoned, removeDisposable, removeFinderFile, replaceFile, writeNew } from "./write.mjs";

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
async function takeLock({ ctx, places, engine, output }) {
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
    if (state === "unknown") { output.line("Another run cannot be identified. Nothing was started or stopped. Try again, or restart this computer."); return { code: 1 }; }
    if (!waited) output.line("Waiting for the previous run to finish stopping ...");
    waited = true;
    if (Date.now() >= end) { output.line("The previous run is still stopping. Try again in a moment."); return { code: 1 }; }
    await sleep(500);
  }
}

class Session {
  constructor({ ctx, engine, places, lock, output }) {
    Object.assign(this, { ctx, engine, places, lock, output, instance: ctx.instance });
    this.info = { phase: "starting", step: "", checkout: ctx.root, startedAt: Date.now(), monitorAt: 0, issues: [], killed: [] };
    this.expected = new Set();
    this.orphans = new Set(); // applications of which a remaining process had to be killed
    this.abort = new AbortController();
    this.over = new Promise((resolve) => { this.end = (reason) => { this.reason ??= reason; this.abort.abort(); resolve(); }; });
    this.runId = `dev-${randomBytes(8).toString("hex")}`;
    this.configuration = join(lock.directory, "config");
    this.times = [];
  }

  save(change = {}) { Object.assign(this.info, change); replaceFile(join(this.lock.directory, "run.json"), JSON.stringify(this.info)); }

  /** One step of the start. A stop request or a failed process ends it at once. */
  async step(name, action) {
    if (this.reason) throw this.reason;
    this.save({ step: name });
    const began = Date.now(), work = action();
    this.current = work.catch(() => {});
    const value = await Promise.race([work, this.over.then(() => { throw this.reason; })]);
    this.times.push([name, Date.now() - began]);
    this.output.line(`  ${name.padEnd(28)} ${seconds(Date.now() - began).padStart(8)}${typeof value === "string" ? `  ${value}` : ""}`);
    return value;
  }

  ended = () => Boolean(this.reason);
  log = (name) => this.engine.logs(this.lock.directory, name);

  async launch(name, service) {
    const { exited } = await this.host.start({ name, ...service });
    exited.then(({ killed }) => { if (killed) this.orphans.add(name); if (!this.expected.has(name)) this.end(new Stop(`${name} ended unexpectedly.`, "See the log file.", this.log(name))); });
  }

  /** A program that ends by itself. Returns its exit code, or null when it was stopped or too slow. */
  async job(name, service, limit) {
    this.expected.add(name);
    const { exited } = await this.host.start({ name, ...service });
    const result = await Promise.race([exited, sleep(limit).then(() => null)]);
    if (!result) await this.host.stop([name], this.engine.limits.stop.hosts).catch(() => {});
    return result?.code ?? null;
  }

  // ---- saved state

  saveManifest(change) {
    this.manifest = { ...this.manifest, ...change };
    replaceFile(join(this.places.state, "manifest.json"), JSON.stringify(this.manifest, null, 2));
  }

  /** Records key files the API created; recorded names are never dropped. */
  updateInventory() {
    const found = findKeyFiles(this.places.state);
    const keyFiles = Object.fromEntries(KEY_DIRECTORIES.map((dir) => [dir, [...new Set([...this.manifest.keyFiles[dir], ...found[dir]])].sort()]));
    if (JSON.stringify(keyFiles) !== JSON.stringify(this.manifest.keyFiles)) this.saveManifest({ keyFiles });
    return found;
  }

  // ---- the stop: always the same order, also after a failure

  async shutdown() {
    const { engine: { limits }, output } = this, failed = this.reason instanceof Stop;
    this.save({ phase: "stopping" });
    await Promise.race([this.current, sleep(8_000)]); // a stopped Compose command ends within its own limit
    const killed = [], stop = async (names, limit) => {
      for (const name of names) this.expected.add(name);
      if (!this.host.ended) killed.push(...await this.host.stop(names, limit).catch(() => []));
    };
    if (this.host) {
      await stop(["edge"], limits.stop.edge);
      await stop(["marketing", "portal"], limits.stop.web);
      await stop(["api", "worker", "migrator", "build-api", "build-worker", "build-migrator"], limits.stop.hosts);
      if (this.host.ended) {
        const { children = {} } = readJson(join(this.lock.directory, "processes.json")) ?? {};
        const recovered = await recoverRun({ children }, { table: this.engine.table, uid: this.ctx.uid, limit: limits.recovery });
        killed.push(...recovered.killed);
        this.left = recovered.left;
      }
      await this.host.close();
    }
    if (this.manifest) try { this.updateInventory(); } catch { output.line("The key files could not be checked while stopping."); }
    let stopped = null; // null: containers were not this run's business (yet)
    if (this.infrastructure && !(failed && this.wereRunning)) stopped = await this.infrastructure.stop(this.manifest?.instanceId);
    removeDisposable(this.configuration, this.places.run);
    for (const name of this.orphans) if (!killed.includes(name)) killed.push(name);
    this.save({ phase: failed ? "failed" : "stopped", killed, left: this.left ?? [], infrastructureStopped: stopped });
    for (const { name, pid } of this.left ?? []) output.line(`A process of ${name} (PID ${pid}) could not be proven to be ours and was left alone.`);
    if (killed.length > 0) output.line(`Had to be killed after the time limit: ${killed.join(", ")}`);
    if (stopped === false) output.line("PostgreSQL and Mailpit still run, or Docker does not answer. Try: pnpm dev:stop");
    releaseLock(this.places, this.lock.number);
  }
}

async function bringUp(session) {
  const { ctx, engine, places, instance, output } = session, { limits, database: db, checks } = engine;

  const report = await session.step("Checks", async () => {
    const found = await engine.diagnose();
    const blocking = found.results.filter((r) => r.status === "FAIL" || r.blocksStart);
    if (blocking.length > 0) throw new Stop(blocking.map((r) => `${r.label}: ${r.detail}\n      Fix: ${r.fix}`).join("\n"), "Then run pnpm dev again. All checks: pnpm dev:doctor");
    return found;
  });
  const warnings = report.results.filter((r) => r.status === "WARN" && r !== report.state.result);
  for (const w of warnings) output.line(`  Note: ${w.label}: ${w.detail}`);

  const certificate = await session.step("Certificate", async () => {
    // The Doctor's exit code is not enough: this needs a certificate that is certainly trusted (no HTTP fallback).
    if (!report.certificate.fingerprint) throw new Stop("No trusted development certificate was identified.", report.certificate.fix ?? "Run pnpm dev:doctor.");
    const file = engine.certificateFile(report.certificate.fingerprint);
    if (file.problem) throw new Stop(`HTTPS certificate: ${file.problem[0]}`, file.problem[1]);
    return { certificate: file.path, fingerprint: report.certificate.fingerprint };
  });

  const infrastructure = session.infrastructure = engine.infrastructure(report.docker.endpoint);
  session.wereRunning = [...report.docker.services.values()].some((c) => c.running);
  session.manifest = report.state.kind === "stop" ? undefined : report.state.manifest ?? undefined;

  await session.step("Saved state", async () => {
    const { kind, manifest } = report.state;
    if (kind === "stop") throw new Stop(report.state.result.detail, report.state.result.fix);
    removeAbandoned(places.state, ctx.uid);
    if (kind === "first") removeFinderFile(places.state);
    if (kind === "first") {
      const instanceId = newInstanceId();
      createDirectoryAtomically(places.state, {
        "secrets.json": JSON.stringify(generateSecrets(), null, 2),
        "manifest.json": JSON.stringify({ schemaVersion: 2, instance: instance.name, instanceId, phase: "initializing", volume: instance.volume, bootstrapSha256: null, keyFiles: Object.fromEntries(KEY_DIRECTORIES.map((d) => [d, []])) }, null, 2),
      }, KEY_DIRECTORIES);
    }
    session.manifest = kind === "first" ? readJson(join(places.state, "manifest.json")) : manifest;
    session.secrets = readSecrets(places.state);
    if (!session.secrets) throw new Stop("The saved secrets cannot be read.", `Do not delete anything. See "Recovery" in ${GUIDE}.`);
    output.protect(secretValues(session.secrets));
    if (kind !== "existing" && report.docker.volume.state === "absent") await infrastructure.createVolume(session.manifest.instanceId);
    session.updateInventory();
    return { first: "first-time setup", resume: "resuming an interrupted setup", existing: "existing" }[kind];
  });
  const { secrets, manifest: { instanceId } } = session, initializing = session.manifest.phase === "initializing";

  await session.step("PostgreSQL and Mailpit", async () => {
    writeConfiguration({ directory: session.configuration, root: ctx.root, secrets, instance, instanceId, settings: engine.hostSettings({ runId: session.runId, state: places.state, secrets }) });
    const commands = join(session.lock.directory, "commands.json");
    const record = (leader) => replaceFile(commands, JSON.stringify({ children: leader ? { "docker compose": { leader, members: [leader] } } : {} }));
    await infrastructure.up(session.configuration, limits.firstUp, { signal: session.abort.signal, record });
    // Only the server's own answer proves that the database is missing; a failed query never does.
    const exists = await waitFor(async () => await infrastructure.databaseExists() ?? undefined, { limit: limits.sessions, ended: session.ended });
    if (exists === undefined) throw new Stop("PostgreSQL did not answer.", "Do not delete anything: this says nothing about your data. Run pnpm dev again; if it continues, restart Docker.");
    if (!exists && initializing) throw new Stop("The first setup of the database was interrupted before it was created.", `See "Recovery" in ${GUIDE}.`);
    if (!exists) throw new Stop("PostgreSQL runs, but the volume no longer contains the database docrelay.", `Do not delete anything. See "Recovery" in ${GUIDE}.`);
  });

  const refuseForeignUse = async () => {
    const quiet = await waitFor(async () => ((await db.sessions(infrastructure)).length === 0 ? true : undefined), { limit: limits.sessions, ended: session.ended });
    if (!quiet) throw new Stop(`Another process uses this database (${(await db.sessions(infrastructure)).map((s) => s.role).join(", ")}).`, "Find and stop it yourself; nothing was stopped or changed.");
    const unknown = await db.unknownMigrations(infrastructure, ctx.root);
    if (unknown.length > 0) throw new Stop(`The database is newer than this checkout (${unknown.length} unknown migration(s), for example ${unknown[0]}).`, "Switch to the branch that created them, or update this one. Nothing was changed.");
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

  session.host = await startHost({ directory: session.lock.directory, limits: limits.stop });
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

  const keyFile = join(session.lock.directory, "config", "edge-key"), edgeKey = randomBytes(32).toString("hex");
  output.protect([edgeKey]);
  const services = engine.services({ build: directory, configuration: session.configuration, keyFile, runId: session.runId, certificate });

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
    if (state !== "closed") throw new Stop("The Portal did not start.", "See the log file.", session.log("portal"));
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
    const ok = await waitFor(async () => { await checkGuard(session); return (await checkHealth(session)).length === 0 ? true : undefined; }, { limit: limits.edge, ended: session.ended });
    if (!ok) throw new Stop(`Not everything is healthy: ${session.info.issues.join(", ")}.`, "See the log files.", join(session.lock.directory, "logs"));
  });
}

/**
 * The internal port must keep refusing everybody but the edge. An answer without the key ends the environment at once; so does a port that
 * gives no answer for several rounds, because its protection can then no longer be verified.
 */
async function checkGuard(session) {
  const { engine } = session, found = await engine.checks.internalPort().catch(() => "silent");
  session.port = found;
  session.silent = found === "silent" ? (session.silent ?? 0) + 1 : 0;
  if (found === "open") session.end(new Stop("The Portal's internal port answers without the edge key.", "The environment was stopped. Report this.", session.log("portal")));
  else if (session.watching && session.silent >= engine.limits.silentRounds) session.end(new Stop("The Portal's internal port did not answer for too long, so its protection cannot be verified.", "Start again: pnpm dev", session.log("portal")));
}

/** One round of the other checks, with the latest result of the guard check. Everything it finds is reported as degraded. */
async function checkHealth(session) {
  const { engine, infrastructure, instance } = session, issues = [];
  const [page, docker] = await Promise.all([engine.checks.edge(session.authority).catch(() => false), infrastructure.inspect().catch(() => null)]);
  if (session.port !== "closed" || !page) issues.push("portal");
  for (const [name, label] of [[instance.containers[0], "postgres"], [instance.containers[1], "mailpit"]]) { const found = docker?.services.get(name); if (!found?.healthy || !belongs(found, session.manifest)) issues.push(label); }
  try { session.updateInventory(); } catch { issues.push("key files"); }
  if (!session.reason) session.save({ monitorAt: Date.now(), issues });
  return issues;
}

/** Both checks repeat independently: a hanging Docker must not delay the guard check. */
async function keepWatch(session) {
  const repeat = async (action) => { while (!session.reason) { await Promise.race([sleep(session.engine.limits.monitor), session.over]); if (!session.reason) await Promise.race([action(), session.over]); } };
  let before = "";
  session.watching = true;
  await Promise.all([repeat(() => checkGuard(session)), repeat(async () => {
    const issues = (await checkHealth(session)).join(", ");
    if (session.reason) return;
    if (issues !== before) session.output.line(issues ? `Degraded: ${issues}` : "Everything is healthy again.");
    before = issues;
  })]);
}

export async function start(ctx) {
  const { instance, engine } = ctx, places = locations(ctx.stateHome ?? ctx.home, instance), output = createOutput(ctx);
  const unsafe = directoryProblem(places, { home: ctx.stateHome ?? ctx.home, uid: ctx.uid });
  if (unsafe) { output.line(`pnpm dev did not start: ${unsafe[0]}\n  Fix: ${unsafe[1]}`); return 1; }
  for (const path of [places.root, places.dev, places.run, places.build]) makeDirectory(path);
  const { lock, code } = await takeLock({ ctx, places, engine, output });
  if (!lock) return code;

  const session = new Session({ ctx, engine, places, lock, output });
  session.save();
  let asked = 0, announced = 0;
  const onSignal = (signal) => {
    const now = Date.now();
    if (now - asked < engine.limits.signals) return; // one Ctrl+C arrives twice when pnpm forwards it as well
    if (!session.reason) { asked = now; session.end(new Interrupted()); return; }
    if (signal === "SIGINT" && announced && now - announced >= engine.limits.signals && !session.force) { asked = now; session.force = true; output.line("Not waiting any longer for the applications."); session.host?.hurry(); }
  };
  for (const signal of ["SIGINT", "SIGTERM", "SIGHUP"]) process.on(signal, () => onSignal(signal));

  try {
    if (lock.previous.length > 0) {
      const { stopped, killed, left } = await recoverAll(lock.previous, { table: engine.table, uid: ctx.uid, limit: engine.limits.recovery }, (run) => settleRun(places, run));
      if (stopped.length > 0) output.line(`Stopped what a crashed run left behind: ${stopped.join(", ")}${killed.length > 0 ? ` (killed: ${killed.join(", ")})` : ""}`);
      if (left.length > 0) throw new Stop(`Processes of a crashed run could not be proven to be ours: ${left.map((p) => `${p.name} (PID ${p.pid})`).join(", ")}.`, "Look at them and stop them yourself.");
    }
    output.line("Starting the DocRelay development environment\n");
    await bringUp(session);
    session.save({ phase: "ready", step: "", readyAt: Date.now(), times: session.times });
    output.line(`\nReady after ${seconds(Date.now() - session.info.startedAt)}.\n\n  Portal      ${instance.portal}\n  Marketing   ${instance.marketing}\n  Emails      ${instance.mailpit}\n  API         ${instance.api}`);
    output.line(`  Logs        ${join(lock.directory, "logs")}\n\nStop with Ctrl+C or pnpm dev:stop. Your data stays.`);
    await keepWatch(session);
  } catch (error) {
    session.end(error instanceof Stop || error instanceof Interrupted ? error : new Stop(`Unexpected ${error?.name ?? "error"}.`, "Run pnpm dev:doctor."));
  }
  const failure = session.reason instanceof Stop ? session.reason : null;
  if (failure) output.line(`\nThe environment stops: ${failure.message}\n  Fix: ${failure.fix}${failure.log ? `\n  Log: ${failure.log}` : ""}`);
  output.line("\nStopping ...");
  announced = Date.now();
  try { await session.shutdown(); } catch (error) { output.line(`The stop did not finish (${error?.name ?? "error"}). Run pnpm dev:stop.`); return 1; }
  const kept = session.info.infrastructureStopped === null && session.wereRunning;
  if (session.info.infrastructureStopped === false || session.left?.length > 0) output.line("Not everything is stopped. Your data stays.");
  else output.line(kept ? "The applications are stopped; PostgreSQL and Mailpit ran before and still run. Your data stays." : "Stopped. Your data stays.");
  return failure || session.info.killed.length > 0 || session.info.infrastructureStopped === false || session.left?.length > 0 ? 1 : 0;
}
