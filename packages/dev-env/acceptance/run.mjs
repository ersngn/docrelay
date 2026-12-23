// The real-service acceptance suite of DEVX-01-T02 (design section 7, rows A1-A12 and GU11): real PostgreSQL, Mailpit, API, Worker,
// `next dev` and Chromium, synthetic data only, on a disposable instance. Runs only when asked: pnpm --filter @docrelay/dev-env acceptance
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { randomUUID } from "node:crypto";
import { chmodSync, existsSync, readdirSync, readFileSync, renameSync, statSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import http from "node:http";
import { createRequire } from "node:module";
import { join } from "node:path";
import { groupMembers } from "../src/identity.mjs";
import { plainRequest, upgrade } from "../src/web.mjs";
import { GUARD_HEADER, GUARD_TEXT } from "../src/settings.mjs";
import { secretValues } from "../src/secrets.mjs";
import { judgeUnsupportedLocale } from "./known.mjs";
import { exposedListeners } from "./listeners.mjs";
import { assertRoom, CHECKOUT, createStage, docker, fingerprintTree, sleep, surroundings, table, until } from "./stage.mjs";

const { chromium } = createRequire(join(CHECKOUT, "apps/portal/package.json"))("@playwright/test"); // the Portal's pinned version
const messages = async (name) => (await import(join(CHECKOUT, "apps/portal/lib/i18n/messages", `${name}.ts`)))[name];
const [auth, workspaces, access, activity] = await Promise.all(["auth", "workspaces", "access", "activity"].map(messages));
const PASSPHRASE = `synthetic ${randomUUID()}`, UUID = "[0-9a-f-]{36}";
let interrupted = false;
for (const signal of ["SIGINT", "SIGTERM", "SIGHUP"]) process.on(signal, () => { if (!interrupted) console.log("Interrupted: cleaning up ..."); interrupted = true; });
const results = [], measured = {}, observed = new Set([PASSPHRASE]); // values that must never appear in a log

class KnownDefect extends Error {}
async function check(id, title, action) {
  const began = Date.now();
  if (interrupted) return;
  try { assertRoom(1.5e9); const note = await action(); results.push([id, true]); console.log(`PASS  ${id.padEnd(5)}${title}${note ? `: ${note}` : ""}  (${((Date.now() - began) / 1000).toFixed(0)} s)`); }
  catch (error) {
    if (error instanceof KnownDefect) { results.push([id, "not met"]); console.log(`NOT MET  ${id}  ${title}: ${error.message}`); return; }
    results.push([id, false]); console.log(`FAIL  ${id.padEnd(5)}${title}\n      ${String(error.message).split("\n").slice(0, 12).join("\n      ")}`); }
}

const stage = await createStage(), { instance, ports } = stage, PORTAL = instance.portal, MAIL = instance.mailpit;
console.log(`Disposable instance ${instance.project}\n`);
// A stand-in for a developer's manual environment: a container with a volume, and a local server.
const manual = `docrelay-manualdummy-${stage.id}`, manualServer = http.createServer((_, r) => r.end("manual"));
await new Promise((r) => manualServer.listen(0, "127.0.0.1", r));
let before, browser, session, running;

const memory = { peak: 0, last: 0, stop: false, by: {} };
async function watchMemory() {
  while (!memory.stop) {
    const now = await stage.processes().catch(() => []);
    if (now.length > 0) try {
      const total = execFileSync("ps", ["-o", "rss=", "-p", now.join(",")], { encoding: "utf8" }).trim().split("\n").reduce((sum, x) => sum + Number(x), 0) / 1024;
      memory.last = total; memory.peak = Math.max(memory.peak, total);
    } catch { /* ended meanwhile */ }
    await sleep(1000);
  }
}
const marker = `Marker ${randomUUID().slice(0, 8)}`;
const markerThere = (name = marker) => stage.sql(`SELECT count(*) FROM workspace.workspaces WHERE name = '${name}'`) === "1";
const harvested = new Map(); // logs and edge keys of every run: old run folders are removed while the suite goes on
function harvest() {
  for (const run of readdirSync(stage.places.run)) {
    const folder = join(stage.places.run, run, "logs"), key = join(stage.places.run, run, "config", "edge-key");
    if (existsSync(key)) observed.add(readFileSync(key, "utf8"));
    if (existsSync(folder)) for (const file of readdirSync(folder)) harvested.set(`${run}/${file}`, readFileSync(join(folder, file), "utf8"));
  }
}
const inPage = (page, method, path, { body, csrf = true } = {}) => page.evaluate(async ({ method, path, body, csrf, key }) => {
  const token = csrf ? (await (await fetch("/api/v1/auth/csrf")).json()).token : null;
  const r = await fetch(path, { method, headers: { Accept: "application/json", ...(token ? { "X-CSRF-Token": token } : {}), ...(body ? { "Content-Type": "application/json", "Idempotency-Key": key } : {}) }, body: body ? JSON.stringify(body) : undefined });
  return { status: r.status, body: await r.json().catch(() => null) };
}, { method, path, body, csrf, key: randomUUID() });

async function verificationLink(address) {
  const id = await until(async () => (await (await fetch(`${MAIL}/api/v1/search?query=${encodeURIComponent(`to:"${address}"`)}`)).json()).messages[0]?.ID, "verification email", 90_000, 500);
  const link = /https?:\/\/\S+\/verify-email#token=([A-Za-z0-9_-]+)/.exec((await (await fetch(`${MAIL}/api/v1/message/${id}`)).json()).Text);
  observed.add(link[1]);
  return link[0];
}
const visible = (locator) => locator.first().waitFor({ state: "visible", timeout: 60_000 });

async function account(page, locale) {
  const address = `accept-${randomUUID()}@example.test`, copy = auth[locale];
  await page.goto(`${PORTAL}/${locale}/signup`);
  await page.getByRole("textbox", { name: copy.signup.emailLabel }).fill(address);
  await page.getByRole("button", { name: copy.signup.submit }).click();
  await visible(page.getByRole("heading", { level: 1, name: copy.acknowledgement.title }));
  const link = await verificationLink(address);
  assert.ok(link.startsWith(`${PORTAL}/${locale}/verify-email#`), "the link opens the Portal address");
  await page.goto(link);
  await page.getByRole("textbox", { name: copy.completion.displayNameLabel }).fill("Synthetic Owner");
  await page.getByRole("textbox", { name: copy.completion.passwordLabel, exact: true }).fill(PASSPHRASE);
  await page.getByRole("checkbox", { name: new RegExp(copy.completion.termsLink) }).check();
  await page.getByRole("button", { name: copy.completion.submit }).click();
  await visible(page.getByRole("heading", { level: 1, name: copy.activated.title }));
  return address;
}
async function signIn(page, locale, address) {
  const copy = auth[locale].signIn;
  await page.goto(`${PORTAL}/${locale}/login`);
  await page.getByRole("textbox", { name: copy.emailLabel }).fill(address);
  await page.getByRole("textbox", { name: copy.passwordLabel, exact: true }).fill(PASSPHRASE);
  await page.getByRole("button", { name: copy.submit }).click();
  await page.waitForURL((url) => !url.pathname.endsWith("/login"), { timeout: 60_000 });
}
async function createWorkspace(page, locale, name) {
  const copy = workspaces[locale].onboarding, choose = async (label, option) => { await page.getByRole("combobox", { name: label }).click(); await page.getByRole("option", { name: option, exact: true }).click(); };
  await page.waitForURL(`${PORTAL}/${locale}/onboarding`, { timeout: 60_000 });
  await page.getByRole("textbox", { name: copy.nameLabel }).fill(name);
  await choose(copy.countryLabel, new Intl.DisplayNames([locale], { type: "region" }).of("TR"));
  await choose(copy.timeZoneLabel, "Europe/Istanbul");
  await page.getByRole("button", { name: copy.submit }).click();
  await page.waitForURL(new RegExp(`/${locale}/w/${UUID}$`), { timeout: 60_000 });
  return new URL(page.url()).pathname.split("/").at(-1);
}
const cookiesOf = async (context) => (await context.cookies(PORTAL)).filter((c) => c.name.startsWith("__Host-"));
const direct = (method, path, headers = {}, body) => plainRequest(ports.portalInternal, path, { method, headers: { host: `localhost:${ports.portal}`, "x-forwarded-proto": "https", "x-forwarded-for": "127.0.0.1", origin: PORTAL, ...headers }, body });
const refused = (r) => { assert.equal(r.status, 403); assert.equal(r.text, GUARD_TEXT); };

try {
  stage.prepare();
  docker("volume", "create", manual);
  docker("run", "-d", "--name", manual, "-v", `${manual}:/data`, "axllent/mailpit@sha256:1c0beb8db617aa61841cfcbb166529a6c246f606059038e3b0bf08d609fbfb3d");
  before = await surroundings(stage);
  const temporary = new Set(readdirSync(tmpdir()));
  watchMemory();
  await check("C1", "Ctrl+C while the containers start: nothing starts afterwards", async () => {
    const it = stage.command("start");
    await until(() => stage.file("run.json").step === "PostgreSQL and Mailpit" && existsSync(join(stage.places.run, "1", "config", "compose.env")), "container step");
    await sleep(700);
    process.kill(it.child.pid, "SIGINT");
    assert.equal(await it.exit, 0, it.output);
    for (let i = 0; i < 10; i++) { assert.equal(docker("ps", "-q", "--filter", `label=com.docker.compose.project=${instance.project}`), "", "no container runs"); await sleep(1000); }
    assert.equal(stage.manifest().phase, "initializing"); // the next start resumes this setup
  });
  await check("A8", "status while stopped, starting and ready", async () => {
    const first = stage.command("status");
    assert.equal(await first.exit, 3);
    running = stage.command("start");
    const n = stage.number() + 1;
    await until(() => stage.number() === n && stage.file("run.json").step, "starting");
    assert.equal(await stage.command("status").exit, 1);
    await until(() => /Ready after/.test(running.output) || running.child.exitCode !== null, "ready", 400_000);
    assert.match(running.output, /Ready after/, running.output);
    assert.equal(await stage.command("status").exit, 0);
    const second = stage.command("start");
    assert.equal(await second.exit, 0);
    assert.match(second.output, /already runs/);
    const doctor = stage.command("doctor");
    assert.equal(await doctor.exit, 0, doctor.output);
    assert.match(doctor.output, new RegExp(`in use by this environment: ${ports.portal}, ${ports.portalInternal}, ${ports.marketing}, ${ports.api}, ${ports.postgres}, ${ports.smtp}, ${ports.mailpit}`));
  });
  if (!/Ready after/.test(running?.output ?? "")) throw new Error("The first start failed.");
  const registrations = String(stage.number()); // the run whose logs see the registrations
  measured.cold = /Ready after ([\d.]+) s/.exec(running.output)[1];
  measured.steps = [...running.output.matchAll(/^ {2}(\S.*?) {2,}([\d.]+) s/gm)].map((m) => `${m[1]} ${m[2]}`).join(", ");

  await check("A1", "every listener is on loopback only", async () => {
    const own = await stage.processes();
    assert.ok(own.length >= 9);
    assert.deepEqual(exposedListeners(Object.values(ports), own), []);
    assert.equal(stage.manifest().phase, "ready");
    return `cold start ${measured.cold} s`;
  });

  // No certificate override anywhere. An interruption is this suite's business: Playwright would end the process before the clean-up.
  browser = await chromium.launch({ handleSIGINT: false, handleSIGTERM: false, handleSIGHUP: false });
  await check("A2", "Portal and Marketing render in Turkish and English with the trusted certificate", async () => {
    const page = await browser.newPage();
    for (const url of [`${PORTAL}/tr/login`, `${PORTAL}/en/login`, `${instance.marketing}/tr`, `${instance.marketing}/en`]) {
      const response = await page.goto(url, { timeout: 120_000 });
      assert.equal(response.status(), 200, url);
      assert.equal(await page.locator("html").getAttribute("lang"), new URL(url).pathname.slice(1, 3));
      await visible(page.getByRole("heading", { level: 1 }));
    }
    assert.equal(new URL((await page.goto(`${PORTAL}/`)).url()).origin, PORTAL); // the redirect stays on the edge
    assert.equal((await page.goto(`${PORTAL}/en/no-such-page`)).status(), 404);
    await page.close();
  });
  await check("E6", "an unsupported language shows the 404 page", async () => {
    const page = await browser.newPage(), log = join(stage.places.run, String(stage.number()), "logs", "portal.log"), before = readFileSync(log, "utf8").length;
    const status = (await page.goto(`${PORTAL}/de/login`)).status(), lang = await page.locator("html").getAttribute("lang");
    await sleep(500);
    const verdict = judgeUnsupportedLocale({ path: "/de/login", status, lang, added: readFileSync(log, "utf8").slice(before) });
    await page.close();
    assert.notEqual(verdict, "failed", `answered ${status}`);
    if (verdict === "known defect") throw new KnownDefect("answers 500, an existing defect of the Portal (PORTAL-FIX-01)");
  });

  for (const locale of ["tr", "en"]) {
    const context = await browser.newContext({ timezoneId: "Europe/Istanbul" }), page = await context.newPage();
    let address, workspaceId;
    await check("A3", `registration, email, verification and sign-in (${locale})`, async () => { address = await account(page, locale); await signIn(page, locale, address); });
    await check("A4", `workspace, Worker processing and Templates (${locale})`, async () => {
      const name = locale === "tr" ? marker : `Studio ${randomUUID().slice(0, 8)}`;
      workspaceId = await createWorkspace(page, locale, name);
      const field = { fieldKey: "f_0123456789ab", position: 0, type: "short_text", label: "Tax number", isRequired: true, config: { schemaVersion: 1, minLength: 1, maxLength: 120 } };
      const created = await inPage(page, "POST", `/api/v1/workspaces/${workspaceId}/templates`, { body: { name: "Synthetic template", fields: [field] } });
      assert.equal(created.status, 201, "Templates needs the development configuration of the API"); // 503 without it
      const began = Date.now();
      await until(async () => { await page.goto(`${PORTAL}/${locale}/w/${workspaceId}/activity`); return page.locator('[data-activity-row][data-action="workspace.created"]').first().waitFor({ state: "visible", timeout: 3_000 }).then(() => true, () => false); }, "audit entry written by the Worker", 90_000, 1_000);
      return `audit entry visible after ${((Date.now() - began) / 1000).toFixed(0)} s, Templates ${created.status}`;
    });
    if (locale === "en") {
      await check("A5", "cookies, CSRF and origin rules, and no way in on the internal port", async () => {
        const cookies = await cookiesOf(context);
        assert.ok(cookies.some((c) => c.name === "__Host-dr-business"));
        for (const c of cookies) { assert.ok(c.secure && c.httpOnly && c.path === "/" && c.domain === "localhost", c.name); observed.add(c.value); }
        assert.doesNotMatch(await page.evaluate(() => document.cookie), /__Host-/);
        const body = { name: "Refused", billingCountry: "TR", locale: "en", timeZone: "Europe/Istanbul" };
        assert.equal((await inPage(page, "POST", "/api/v1/workspaces", { body, csrf: false })).status, 403); // no token
        const header = cookies.map((c) => `${c.name}=${c.value}`).join("; ");
        const good = await page.request.get(`${PORTAL}/api/v1/auth/csrf`), token = (await good.json()).token, now = (await cookiesOf(context)).map((c) => `${c.name}=${c.value}`).join("; ");
        observed.add(token);
        const viaEdge = (origin) => page.request.post(`${PORTAL}/api/v1/workspaces`, { data: body, headers: { origin, "x-csrf-token": token, "idempotency-key": randomUUID() } });
        assert.equal((await viaEdge("https://evil.test")).status(), 403);

        // The same requests directly on the internal port, with forged forwarding headers, real credentials, cookies and token.
        const forged = { cookie: now || header, "x-csrf-token": token, "content-type": "application/json", "idempotency-key": randomUUID() };
        const count = () => [stage.sql("SELECT count(*) FROM identity.sessions"), stage.sql("SELECT count(*) FROM workspace.workspaces"), stage.sql("SELECT count(*) FROM identity.users")].join();
        const state = count();
        refused(await direct("GET", "/en/login"));
        refused(await direct("GET", "/api/v1/auth/csrf"));
        refused(await direct("GET", "/api/v1/auth/session", forged));
        refused(await direct("POST", "/api/v1/auth/session", forged, JSON.stringify({ email: address, password: PASSPHRASE })));
        refused(await direct("POST", "/api/v1/auth/register", forged, JSON.stringify({ email: "x@example.test", locale: "en" })));
        refused(await direct("POST", "/api/v1/auth/email/verify", forged, "{}"));
        refused(await direct("POST", "/api/v1/workspaces", forged, JSON.stringify(body)));
        refused(await direct("DELETE", "/api/v1/auth/session", forged));
        refused(await direct("GET", "/en/login", { [GUARD_HEADER]: "0".repeat(64) }));
        assert.equal(await upgrade({ port: ports.portalInternal, host: `localhost:${ports.portal}`, origin: PORTAL, path: "/_next/hmr" }), "closed");
        assert.equal(count(), state, "nothing changed");
        const other = await browser.newPage(), response = await other.goto(`http://localhost:${ports.portalInternal}/en/login`);
        assert.equal(response.status(), 403);
        await other.close();
        assert.equal((await viaEdge(PORTAL)).status(), 201); // control: the same request through the edge works
      });
      await check("A6", "hot reload through the edge; the browser never sees the key", async () => {
        const source = join(stage.root, "apps/portal/lib/i18n/messages/auth.ts"), original = readFileSync(source, "utf8"), title = auth.en.signIn.title ?? auth.en.signIn.submit;
        const tab = await browser.newPage(), client = await tab.context().newCDPSession(tab), frames = [];
        await client.send("Network.enable");
        for (const event of ["Network.webSocketWillSendHandshakeRequest", "Network.webSocketHandshakeResponseReceived"]) client.on(event, (e) => frames.push(JSON.stringify(e)));
        await tab.goto(`${PORTAL}/en/login`);
        await visible(tab.getByText(title, { exact: true }));
        await until(() => frames.length >= 2, "WebSocket handshake", 20_000);
        await tab.evaluate(() => { window.__kept = true; });
        writeFileSync(source, original.replaceAll(`"${title}"`, '"Hot reloaded text"'));
        await visible(tab.getByText("Hot reloaded text", { exact: true }));
        writeFileSync(source, original);
        await visible(tab.getByText(title, { exact: true }));
        const key = readFileSync(join(stage.places.run, String(stage.number()), "config", "edge-key"), "utf8");
        assert.match(frames.join(), /"status":101/);
        assert.ok(!frames.join().includes(key) && !frames.join().toLowerCase().includes(GUARD_HEADER));
        await tab.close();
      });
      await check("A3", "sign-out ends the session; the old cookie is refused", async () => {
        const old = await cookiesOf(context), header = old.map((c) => `${c.name}=${c.value}`).join("; ");
        const ask = () => page.request.fetch(`${PORTAL}/api/v1/auth/session`, { headers: { cookie: header } }).then((r) => r.status());
        assert.equal(await ask(), 200); // control
        await page.goto(`${PORTAL}/en`);
        await page.getByRole("button", { name: access.en.entry.signOut }).click();
        await until(async () => !(await cookiesOf(context)).some((c) => c.name === "__Host-dr-business"), "signed out", 30_000);
        assert.equal(await ask(), 401);
      });
      await context.close();
    } else session = { context, page, address, workspaceId };
  }
  measured.steady = Math.round(memory.last);
  measured.steadyContainers = docker("stats", "--no-stream", "--format", "{{.Name}} {{.MemUsage}}", ...instance.containers).split("\n").map((l) => l.split(" / ")[0].replace(`${instance.project}-`, "")).join(", ");

  await check("GU11", "the guard survives a real restart of Next.js's server", async () => {
    const config = join(stage.root, "apps/portal/next.config.mjs"), original = readFileSync(config, "utf8"), leader = stage.file("processes.json").children.portal.leader.pid;
    const servers = async () => groupMembers(leader, await table()).map((p) => p.pid).sort().join();
    const old = await servers(), answers = [];
    writeFileSync(config, `${original}\n// restart\n`);
    let done = false;
    const watch = (async () => { while (!done) { answers.push(await direct("GET", "/api/v1/auth/csrf").then((r) => (r.status === 403 && r.text === GUARD_TEXT ? "refused" : `open ${r.status}`), () => "silent")); await sleep(20); } })();
    await until(async () => await servers() !== old, "new server process", 30_000);
    await until(async () => (await session.page.request.get(`${PORTAL}/en/login`).catch(() => null))?.status() === 200, "Portal through the edge", 60_000);
    done = true;
    await watch;
    writeFileSync(config, original);
    assert.ok(answers.includes("refused") && !answers.some((a) => a.startsWith("open")), [...new Set(answers)].join());
    await until(async () => await stage.command("status").exit === 0, "ready again", 90_000, 2_000);
    return `${answers.length} direct requests during the restart, none answered`;
  });

  const suspended = () => running.output.split("HTTPS forwarding is suspended").length - 1, portalGroup = () => -stage.file("processes.json").children.portal.leader.pid;
  await check("GU13", "a hanging Portal suspends forwarding at once and resumes after both proofs", async () => {
    const times = suspended(), from = running.output.length, viaEdge = async () => (await session.page.request.get(`${PORTAL}/en/login`, { timeout: 20_000 })).status();
    process.kill(portalGroup(), "SIGSTOP");
    try {
      await until(() => suspended() === times + 1, "suspended", 30_000);
      assert.equal(await viaEdge(), 503);
      const status = stage.command("status");
      assert.equal(await status.exit, 1);
      assert.match(status.output, /degraded/);
    } finally { process.kill(portalGroup(), "SIGCONT"); }
    await until(() => /forwarding resumed/.test(running.output.slice(from)), "resumed", 30_000);
    assert.equal(await viaEdge(), 200);
    await until(async () => await stage.command("status").exit === 0, "ready again", 60_000, 2_000);
    return `${times} suspension(s) before this check, during normal use and the restart`;
  });

  const kept = () => [fingerprintTree(join(stage.places.state, "api-keys")), fingerprintTree(join(stage.places.state, "outbound-keys")), fingerprintTree(join(stage.places.state, "notification-keys")), JSON.stringify(stage.secrets())].join();
  const signedIn = async () => (await session.page.request.get(`${PORTAL}/api/v1/auth/session`)).status();
  await check("A7", "stop and start: data, session, secrets and keys stay; the build is reused", async () => {
    harvest();
    assert.ok(markerThere() && !markerThere(`${marker} x`)); // the second is the control
    assert.equal(await signedIn(), 200);
    const saved = kept(), old = stage.file("run.json");
    assert.equal(await stage.stop(running), 0);
    assert.deepEqual(await stage.remaining(), []);
    running = await stage.start();
    measured.warm = running.readyIn;
    assert.match(running.output, /unchanged, reused/);
    assert.equal(kept(), saved);
    const file = join(stage.places.state, "api-keys", readdirSync(join(stage.places.state, "api-keys"))[0]), text = readFileSync(file, "utf8");
    writeFileSync(file, `${text} `); assert.notEqual(kept(), saved); writeFileSync(file, text); // control
    assert.ok(markerThere());
    assert.equal(await signedIn(), 200);
    const page = await (await browser.newContext()).newPage();
    await signIn(page, "tr", session.address);
    await until(() => page.url().includes(session.workspaceId) || page.url().includes("/workspaces"), "the same workspace", 60_000);
    const mailer = await until(() => stage.sql("SELECT application_name FROM pg_stat_activity WHERE usename = 'docrelay_mailer' LIMIT 1"), "mailer session", 30_000);
    assert.match(mailer, /^dev-[0-9a-f]{16}$/);
    assert.notEqual(old.startedAt, stage.file("run.json").startedAt);
    return `warm start ${measured.warm} s`;
  });

  await check("B3", "another Docker selection in the terminal: status and stop still use the recorded engine", async () => {
    const elsewhere = { DOCKER_HOST: `unix://${stage.folder}/another-engine.sock` }, status = stage.command("status", elsewhere);
    assert.equal(await status.exit, 0, status.output);
    const n = stage.number(), lock = JSON.parse(readFileSync(join(stage.places.run, `lock.${n}`), "utf8"));
    assert.equal(lock.docker.engineId, docker("info", "--format", "{{.ID}}"));
    running.child.kill("SIGKILL");
    await until(async () => (await stage.remaining()).length === 0, "all processes gone", 60_000);
    const stop = stage.command("stop", elsewhere);
    assert.equal(await stop.exit, 0, stop.output);
    assert.equal(docker("ps", "-q", "--filter", `label=com.docker.compose.project=${instance.project}`), "", "no container runs");
    running = await stage.start();
    assert.ok(markerThere());
  });

  const crash = async (title, action) => check("A9", title, async () => {
    const volume = docker("volume", "inspect", "-f", "{{.CreatedAt}} {{json .Labels}}", instance.volume), saved = kept();
    await action();
    harvest();
    assert.deepEqual(await stage.remaining(), []);
    running = await stage.start();
    assert.ok(markerThere());
    assert.equal(await signedIn(), 200);
    assert.equal(kept(), saved);
    assert.equal(docker("volume", "inspect", "-f", "{{.CreatedAt}} {{json .Labels}}", instance.volume), volume);
  });
  await crash("the supervisor is killed; data survives the recovery", async () => { running.child.kill("SIGKILL"); await until(async () => (await stage.remaining()).length === 0, "all processes gone", 60_000); });
  await crash("the process host is killed", async () => { process.kill(stage.file("host.json").pid, "SIGKILL"); assert.equal(await running.exit, 1); });
  await crash("both are killed at once", async () => {
    const host = stage.file("host.json").pid;
    process.kill(host, "SIGSTOP"); running.child.kill("SIGKILL"); process.kill(host, "SIGKILL"); await running.exit;
    assert.ok((await stage.processes()).length >= 5);
    await stage.command("stop").exit;
  });
  await crash("the Portal stays silent: everything stops after a minute with an error", async () => {
    const began = Date.now();
    process.kill(portalGroup(), "SIGSTOP");
    assert.equal(await running.exit, 1);
    const seconds = Math.round((Date.now() - began) / 1000);
    assert.ok(seconds >= 60 && seconds < 110, `${seconds} s`);
    assert.match(running.output, /could not be verified for 60 seconds/);
    assert.equal(docker("ps", "-q", "--filter", `label=com.docker.compose.project=${instance.project}`), "");
  });
  await crash("the database container stops while everything runs", async () => {
    docker("stop", instance.containers[0]);
    await until(async () => { const s = stage.command("status"); return await s.exit === 1 && /degraded/i.test(s.output); }, "degraded", 60_000, 1_000);
    assert.equal(await stage.stop(running), 0);
  });

  await check("A10", "broken states stop the start and change nothing", async () => {
    assert.equal(await stage.stop(running), 0);
    const { state } = stage.places, away = `${state}.away`, volume = () => docker("volume", "inspect", "-f", "{{.CreatedAt}} {{json .Labels}}", instance.volume), saved = volume();
    const refuse = async (pattern, env) => {
      const tree = fingerprintTree(state), it = stage.command("start", env);
      assert.equal(await it.exit, 1, it.output);
      assert.match(it.output, pattern);
      assert.equal(fingerprintTree(state), tree);
      assert.equal(volume(), saved);
      assert.deepEqual(await stage.remaining(), []);
    };
    renameSync(state, away);
    await refuse(/its saved secrets are missing/);
    renameSync(away, state);
    const edit = async (name, change, pattern) => { const path = join(state, name), text = readFileSync(path, "utf8"); writeFileSync(path, change(text)); await refuse(pattern); writeFileSync(path, text); };
    await edit("manifest.json", (t) => t.replace(stage.manifest().instanceId, randomUUID()), /not the one these secrets were saved for/);
    await edit("secrets.json", (t) => { const s = JSON.parse(t); s.roles.control = "0".repeat(48); return JSON.stringify(s); }, /saved password of docrelay_control/);
    await refuse(/Docker/, { DOCKER_HOST: `unix://${stage.folder}/no-docker.sock` });
    chmodSync(state, 0o755);
    await refuse(/accessible to other users/);
    chmodSync(state, 0o700);
    chmodSync(stage.places.dev, 0o775);
    const parent = stage.command("start");
    assert.equal(await parent.exit, 1);
    assert.match(parent.output, /can be changed by other users/);
    chmodSync(stage.places.dev, 0o700);
    const key = readdirSync(join(state, "api-keys"))[0];
    renameSync(join(state, "api-keys", key), `${state}.key`);
    await refuse(/recorded key file in "api-keys"/);
    renameSync(`${state}.key`, join(state, "api-keys", key));
    const email = readdirSync(join(state, "outbound-keys"))[0];
    assert.ok(email, "the email key exists after a registration");
    // Not recorded any more and lost: only the database knows that it existed.
    const manifest = readFileSync(join(state, "manifest.json"), "utf8");
    writeFileSync(join(state, "manifest.json"), JSON.stringify({ ...JSON.parse(manifest), keyFiles: { ...JSON.parse(manifest).keyFiles, "outbound-keys": [] } }));
    renameSync(join(state, "outbound-keys", email), `${state}.key`);
    await refuse(/queued emails, but the key/);
    renameSync(`${state}.key`, join(state, "outbound-keys", email));
    writeFileSync(join(state, "manifest.json"), manifest);
  });

  await check("A10", "the volume outlives destructive Compose commands (disposable instance only)", async () => {
    docker("compose", "-p", instance.project, "down", "-v"); // finds the project by its labels, like a developer without the files would
    assert.equal(docker("ps", "-aq", "--filter", `label=com.docker.compose.project=${instance.project}`), "");
    running = await stage.start();
    assert.ok(markerThere());
    assert.equal(await signedIn(), 200);
  });

  await check("A12", "no secret in output, logs, arguments, environments, pages or build files; no keychain file", async () => {
    harvest();
    const number = String(stage.number()), key = readFileSync(join(stage.places.run, number, "config", "edge-key"), "utf8"), values = [...secretValues(stage.secrets()), key, ...observed].filter((v) => v.length > 8);
    const forms = values.flatMap((v) => [v, encodeURIComponent(v), Buffer.from(v).toString("base64")]), leaks = [];
    const scan = (what, text) => { if (forms.some((f) => text.includes(f))) leaks.push(what); };
    for (const [i, it] of stage.outputs.entries()) scan(`output ${i}`, it.output);
    for (const [name, text] of harvested) scan(name, text);
    assert.ok([...harvested.keys()].some((name) => name.startsWith(`${registrations}/`)), "the logs of the registrations are included");
    let environments = 0;
    for (const pid of await stage.processes()) { const text = execFileSync("ps", ["eww", "-o", "command=", "-p", String(pid)], { encoding: "utf8" }); if (/ PATH=/.test(text)) environments += 1; scan(`process ${pid}`, text); }
    assert.ok(environments >= 5, "ps shows the environments, so the scan means something");
    for (const name of readdirSync(tmpdir()).filter((n) => !temporary.has(n))) { const path = join(tmpdir(), name), info = statSync(path, { throwIfNoEntry: false }); if (info?.isFile() && info.size < 5e6) try { scan(`temporary file ${name}`, readFileSync(path, "latin1")); } catch { /* not readable */ } }
    const page = await browser.newPage(), seen = [];
    page.on("response", async (r) => seen.push([r.url(), JSON.stringify(await r.allHeaders().catch(() => ({}))), await r.text().catch(() => "")]));
    await page.goto(`${PORTAL}/en/login`); await page.goto(`${PORTAL}/en/e2e-fixtures/error`).catch(() => {}); await page.waitForLoadState("networkidle");
    for (const [url, headers, text] of seen) { scan(url, headers + text); if (headers.toLowerCase().includes(GUARD_HEADER)) leaks.push(`${url} header`); }
    assert.ok(seen.some(([url]) => url.includes("/_next/")));
    let built = 0;
    for (const file of readdirSync(join(stage.root, "apps/portal/.next"), { recursive: true })) { const path = join(stage.root, "apps/portal/.next", file); if (statSync(path, { throwIfNoEntry: false })?.isFile()) { built += 1; if (readFileSync(path).includes(key)) leaks.push(`.next/${file}`); } }
    assert.deepEqual(leaks, []);
    scan("control", `x ${key} y`); assert.equal(leaks.length, 1); // control
    assert.deepEqual((await surroundings(stage, [manual])).keychains, before.keychains);
    await page.close();
    return `${harvested.size} logs, ${seen.length} responses, ${built} build files`;
  });

  await check("A8", "stop twice", async () => { assert.equal(await stage.stop(running), 0); assert.match(running.output, /\nStopped\. Your data stays\./); const again = stage.command("stop"); assert.equal(await again.exit, 0); assert.match(again.output, /Nothing runs/); assert.equal(await stage.command("status").exit, 3); });

  await check("A10", "a lost volume is reported, not replaced (disposable instance only)", async () => {
    for (const name of instance.containers) docker("rm", name);
    docker("volume", "rm", instance.volume);
    const it = stage.command("start");
    assert.equal(await it.exit, 1);
    assert.match(it.output, /their database volume is missing/);
    assert.equal(docker("volume", "ls", "-q", "--filter", `name=${instance.volume}`), "");
  });

  await check("A11", "everything else on this computer is unchanged", async () => {
    const after = await surroundings(stage);
    assert.deepEqual(after, before);
    assert.equal(await (await fetch(`http://127.0.0.1:${manualServer.address().port}`)).text(), "manual");
    docker("volume", "create", `${manual}-x`);
    const changed = await surroundings(stage);
    docker("volume", "rm", `${manual}-x`);
    assert.notDeepEqual(changed, before); // control
    return `${before.containers.length} containers, ${before.volumes.length} volumes, ${before.listeners.length} listeners compared`;
  });
} catch (error) { results.push(["suite", false]); console.log(`FAIL  suite: ${error.message}`); } finally {
  memory.stop = true;
  await browser?.close().catch(() => {});
  if (process.env.DOCRELAY_ACCEPTANCE_KEEP) console.log(`Kept: ${stage.folder}`);
  else { const left = await stage.teardown(); if (left.length > 0) { results.push(["teardown", false]); console.log(`FAIL  left behind: ${left.join(", ")}`); } }
  try { docker("rm", "-f", manual); docker("volume", "rm", manual); } catch { /* not created */ }
  manualServer.close();
}
console.log(`\nMeasured: cold start ${measured.cold} s (${measured.steps}); warm start ${measured.warm} s; application memory (sum of resident sizes) peak ${Math.round(memory.peak)} MB, steady ${measured.steady} MB; containers ${measured.steadyContainers}`);
if (interrupted) results.push(["interrupted", false]);
const failed = results.filter(([, ok]) => !ok), unmet = results.filter(([, ok]) => ok === "not met").map(([id]) => id);
console.log(`${results.filter(([, ok]) => ok === true).length} of ${results.length} checks passed, ${failed.length} failed${unmet.length > 0 ? `, not met because of a known Portal defect: ${unmet.join(", ")}` : ""}.`);
process.exit(failed.length === 0 ? 0 : 1);
