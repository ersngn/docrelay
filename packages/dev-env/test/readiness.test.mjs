import test from "node:test";
import assert from "node:assert/strict";
import http from "node:http";
import { existsSync, mkdirSync, readdirSync, readFileSync, rmSync, statSync, utimesSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { buildArguments, compilerErrors, fingerprint, hostProgram, HOSTS, isBuilt } from "../src/build.mjs";
import { checkoutMigrations, unknownMigrations, verifyRoles } from "../src/database.mjs";
import { checkApi, isHostCookie, judgeWorker } from "../src/readiness.mjs";
import { generateSecrets, matchesVerifier, readSecrets, ROLES, scramVerifier, secretValues, writeConfiguration } from "../src/secrets.mjs";
import { buildEnvironment, describeServices, hostSettings } from "../src/services.mjs";
import { DEFAULT, describeInstance } from "../src/settings.mjs";
import { ROOT } from "./fake-engine.mjs";
import { tempDir, write } from "./helpers.mjs";

const RUN = "dev-0123456789abcdef";
const session = (role, application = RUN) => ({ role: `docrelay_${role}`, application });
const event = (id, text) => `warn: DocRelay.Worker.IdentityEmailRelayService[${id}]\n      ${text}\n`;
const KEY_MISSING = event(43002, "Identity email relay is not ready (key_ring_unavailable); nothing is claimed");
const closed = (reason) => `warn: DocRelay.Worker.JobLaneService[46101]\n      Job lane Email is closed (${reason}); its jobs stay queued and use no attempt\n`;
const OPEN = "info: DocRelay.Worker.JobLaneService[46102]\n      Job lane Email is open\n";
const judge = (log, found, hasEmailKey) => judgeWorker({ log, found, runId: RUN, hasEmailKey });

test("R2: with an email key the Worker needs both database sessions of this run and no complaint", () => {
  assert.equal(judge(OPEN, [session("scheduler"), session("mailer")], true), null);
  assert.equal(judge(OPEN, [session("scheduler")], true), undefined);
  assert.equal(judge(OPEN, [session("scheduler"), session("mailer", "dev-old")], true), undefined);
  assert.equal(judge(OPEN, [session("scheduler", "dev-old"), session("mailer")], true), undefined);
  for (const reason of ["sender_disabled (invalid_configuration: Email:Smtp:Host)", "mailer_connection_missing", "relay_configuration_invalid (x)"]) {
    assert.match(judge(event(43002, `Identity email relay is not ready (${reason}); nothing is claimed`), [session("scheduler"), session("mailer")], true), /43002/);
  }
});

test("R3: with an empty key ring only the relay's own report proves that everything else is configured", () => {
  const found = [session("scheduler")];
  assert.equal(judge(OPEN + KEY_MISSING, found, false), null);
  assert.equal(judge(OPEN, found, false), undefined); // silence of the relay
  assert.match(judge(event(43001, "Identity email delivery is disabled"), found, false), /43001/);
  assert.match(judge(event(43012, "Identity email cycle failed (X)"), found, false), /43012/);
  assert.match(judge(KEY_MISSING + event(43012, "Identity email cycle failed (X)"), found, false), /43012/);
  assert.equal(judge(OPEN + KEY_MISSING, [], false), undefined);
});

test("R3: the lane of invitation emails must report itself, and may be closed only while it waits for a usable key", () => {
  const found = [session("scheduler"), session("mailer")];
  assert.equal(judge("", found, true), undefined); // silence of the lane
  assert.equal(judge(OPEN, found, true), null);
  assert.equal(judge(closed("Automation:NotificationProtection:KeyDirectory (no usable key)"), found, true), null);
  for (const reason of ["Automation:EmailDelivery:Enabled (off)", "Email:Smtp (not_configured)", "Automation:EmailDelivery:RecipientOrigin (missing or not an origin)",
    "Automation:NotificationProtection:KeyDirectory (also configured for another key ring)", "Automation:NotificationProtection:KeyDirectory (missing or not an existing absolute path)"]) {
    assert.match(judge(closed(reason), found, true), /46101/, reason);
    assert.match(judge(OPEN + closed(reason), found, true), /46101/, reason);
  }
});

test("R4: an API that answers 400 without a database session of this run is not ready", async (t) => {
  let cookie = "__Host-dr-csrf=v; path=/; secure; samesite=strict; httponly", status = 400, code = "VALIDATION_FAILED", seen;
  const server = http.createServer((q, r) => {
    if (q.url === "/api/v1/auth/csrf") { r.writeHead(200, { "set-cookie": cookie, "content-type": "application/json" }); r.end('{"token":"tok"}'); return; }
    seen = q.headers;
    r.writeHead(status, { "content-type": "application/problem+json" });
    r.end(JSON.stringify({ code }));
  });
  await new Promise((r) => server.listen(0, "127.0.0.1", r));
  t.after(() => server.close());
  const instance = describeInstance({ ...DEFAULT, ports: { ...DEFAULT.ports, api: server.address().port } });
  const ask = (rows) => checkApi({ instance, runId: RUN, db: { sql: async () => rows } });
  const own = [["docrelay_control", RUN]];
  assert.equal(await ask(own), null);
  assert.deepEqual([seen["x-forwarded-proto"], seen.origin, seen["x-csrf-token"], seen.cookie], ["https", "https://localhost:3443", "tok", "__Host-dr-csrf=v"]);
  assert.match(await ask([]), /no database session/);
  assert.match(await ask([["docrelay_control", "dev-old"]]), /no database session/);
  assert.match(await ask([["docrelay_app", RUN]]), /no database session/);
  for (const [s, c] of [[500, "INTERNAL"], [503, "SERVICE_UNAVAILABLE"], [400, "OTHER"], [200, "VALIDATION_FAILED"]]) { status = s; code = c; assert.match(await ask(own), /needs the database/); }
  cookie = "dr-csrf=v; path=/";
  assert.match(await ask(own), /CSRF/);
});

test("host cookies: prefix, Secure, HttpOnly, path, no domain", () => {
  assert.ok(isHostCookie("__Host-dr-csrf=x; path=/; secure; httponly"));
  for (const bad of ["dr-csrf=x; path=/; secure; httponly", "__Host-a=x; path=/; httponly", "__Host-a=x; path=/; secure", "__Host-a=x; secure; httponly", "__Host-a=x; path=/; secure; httponly; domain=localhost"]) assert.equal(isHostCookie(bad), false, bad);
});

test("role passwords: SCRAM verifiers, comparison without a login, and no password in what is sent", async () => {
  const secrets = generateSecrets(), sent = [];
  // RFC 7677 test vector (user "user", password "pencil").
  assert.equal(scramVerifier("pencil", Buffer.from("W22ZaJ0SNY7soEsUEjb6gQ==", "base64"), 4096), "SCRAM-SHA-256$4096:W22ZaJ0SNY7soEsUEjb6gQ==$WG5d8oPm3OtcPnkdi4Uo7BkeZkBFzpcXkuLmtbsT4qY=:wfPLwcE6nTWhTAmQ7tl2KeoiWGPlZqQxSrmfPwDl2dU=");
  const row = (role, over = {}) => [`docrelay_${role}`, over.verifier ?? scramVerifier(secrets.roles[role]), over.restricted ?? "t"];
  const verify = (rows) => verifyRoles({ sql: async (text) => { sent.push(text); return rows; } }, secrets);
  await verify(ROLES.map((r) => row(r)));
  await assert.rejects(verify(ROLES.slice(1).map((r) => row(r))), /no role docrelay_migrator/);
  await assert.rejects(verify(ROLES.map((r) => row(r, r === "mailer" ? { verifier: scramVerifier("x") } : {}))), /password of docrelay_mailer/);
  await assert.rejects(verify(ROLES.map((r) => row(r, r === "app" ? { verifier: "" } : {}))), /docrelay_app has no password/);
  await assert.rejects(verify(ROLES.map((r) => row(r, r === "app" ? { restricted: "f" } : {}))), /more rights/);
  assert.ok(secretValues(secrets).every((v) => !sent.join().includes(v)));
  for (const bad of ["", null, "md5abc", "SCRAM-SHA-256$x"]) assert.equal(matchesVerifier("x", bad), false);
});

/** The few backend facts pnpm dev relies on, as a small synthetic checkout; the real ones are proven by the acceptance suite. */
function backend(t) {
  const root = tempDir(t);
  for (const host of ["Api", "Worker", "Migrator"]) write(root, `src/Hosts/DocRelay.${host}/DocRelay.${host}.csproj`, `<Project><PropertyGroup><UserSecretsId>docrelay-${host.toLowerCase()}-synthetic</UserSecretsId></PropertyGroup></Project>`);
  for (const file of ["20260101000000_First.cs", "20260101000000_First.Designer.cs", "20260102000000_Second.cs", "ModelSnapshot.cs"]) write(root, `src/Modules/A/A.Infrastructure/Persistence/Migrations/${file}`);
  write(root, "src/BuildingBlocks/Infrastructure/Messaging/Migrations/20260103000000_Third.cs");
  return root;
}

test("M1: a database with a migration this checkout does not know is refused", async (t) => {
  const root = backend(t), known = [...checkoutMigrations(root)].sort();
  assert.deepEqual(known, ["20260101000000_First", "20260102000000_Second", "20260103000000_Third"]);
  const db = (ids) => ({ sql: async (text) => (text.includes("pg_tables") ? (ids ? [["identity"], ["workspace"]] : []) : ids.map((id) => [id])) });
  assert.deepEqual(await unknownMigrations(db(null), root), []);
  assert.deepEqual(await unknownMigrations(db(known), root), []);
  assert.deepEqual(await unknownMigrations(db([...known, "20990101000000_Newer"]), root), ["20990101000000_Newer"]);
});

test("B1, B2: unchanged inputs are reused; every change, another SDK or a failed build is built", (t) => {
  const root = tempDir(t), out = tempDir(t);
  write(root, "global.json", "{}");
  write(root, "src/A/A.cs", "a");
  write(root, "src/A/bin/x.dll", "old");
  const stamp = () => fingerprint(root, "10.0.405"), first = stamp();
  write(root, "src/A/bin/x.dll", "new output"); // outputs are no inputs
  write(root, "src/A/obj/y", "z");
  write(root, "docs/x.md", "z");
  assert.equal(stamp(), first);
  assert.notEqual(fingerprint(root, "10.0.406"), first);
  write(root, "src/A/A.cs", "ab");
  const second = stamp();
  assert.notEqual(second, first);
  const { size } = statSync(join(root, "src/A/A.cs"));
  write(root, "src/A/A.cs", "cd"); // same size
  utimesSync(join(root, "src/A/A.cs"), new Date(), new Date(Date.now() + 5000));
  assert.equal(statSync(join(root, "src/A/A.cs")).size, size);
  assert.notEqual(stamp(), second);
  const third = stamp();
  write(root, "src/B.cs", "b");
  assert.notEqual(stamp(), third);
  rmSync(join(root, "src/B.cs"));
  assert.equal(stamp(), third);
  write(root, "Directory.Build.props", "<x/>");
  assert.notEqual(stamp(), third);

  assert.equal(isBuilt(out, "s"), false);
  writeFileSync(join(out, "stamp"), "s");
  assert.equal(isBuilt(out, "s"), false); // programs are missing
  for (const host of HOSTS) write(out, hostProgram("", host), "dll");
  assert.equal(isBuilt(out, "s"), true);
  assert.equal(isBuilt(out, "other"), false);
  const args = buildArguments("/out", "Api").join(" ");
  for (const part of ["--artifacts-path /out", "-p:RestoreLockedMode=true", "--disable-build-servers", "-nodeReuse:false"]) assert.ok(args.includes(part));
  assert.deepEqual(compilerErrors("a\n/x/A.cs(1,2): error CS1002: ; expected\n/x/A.cs(1,2): error CS1002: ; expected\npassword=1\n"), ["/x/A.cs(1,2): error CS1002: ; expected"]);
});

test("B2: the stamp is taken before the build and written after it", () => {
  const text = readFileSync(join(import.meta.dirname, "../src/start.mjs"), "utf8"), step = text.slice(text.indexOf('step(".NET build"'), text.indexOf('step("Migrations"'));
  const order = ["await engine.build.stamp()", "removeDisposable(stampFile", "session.job(job.name", "writeNew(stampFile, stamp)"].map((part) => step.indexOf(part));
  assert.ok(order.every((at, i) => at > 0 && (i === 0 || at > order[i - 1])), String(order));
});

test("CF1: exactly the designed configuration reaches each process, and no secret an environment or argument", (t) => {
  const secrets = generateSecrets(), directory = join(tempDir(t), "config"), state = "/state", root = backend(t);
  const settings = hostSettings({ instance: DEFAULT, runId: RUN, state, secrets });
  writeConfiguration({ directory, root, secrets, instance: DEFAULT, instanceId: "11111111-2222-3333-4444-555555555555", settings });
  const services = describeServices({ instance: DEFAULT, root: ROOT, build: "/build", configuration: directory, keyFile: join(directory, "edge-key"), leaseFile: join(directory, "edge-lease"), runId: RUN,
    certificate: { certificate: "/c.pfx", fingerprint: "F" }, env: { PATH: "/bin", HOME: "/h", NODE_OPTIONS: "--inherited", ConnectionStrings__DocRelayRuntime: "x", DOCRELAY_TERMS_URL: "x" } });
  assert.deepEqual(Object.keys(settings.Api).sort(), ["Api:Csrf:AllowedOrigins:0", "Api:DataProtection:GenerateKeys", "Api:DataProtection:KeyDirectory", "Api:ForwardedHeaders:KnownProxies:0",
    "Automation:NotificationProtection:GenerateKeys", "Automation:NotificationProtection:KeyDirectory", "ConnectionStrings:DocRelayControl", "ConnectionStrings:DocRelayRuntime",
    "Identity:Consent:MarketingVersion", "Identity:Consent:TermsVersion", "Identity:OutboundProtection:KeyDirectory", "Identity:VerificationTokens:ActiveKeyVersion", "Identity:VerificationTokens:Keys:1"]);
  assert.deepEqual([settings.Api["Api:Csrf:AllowedOrigins:0"], settings.Api["Api:ForwardedHeaders:KnownProxies:0"], settings.Worker["Identity:EmailDelivery:PortalOrigin"]], ["https://localhost:3443", "127.0.0.1", "https://localhost:3443"]);
  assert.deepEqual([settings.Worker["Email:Smtp:Host"], settings.Worker["Email:Smtp:Port"]], ["127.0.0.1", "11470"]);
  // Invitation emails (N01): one ring of their own, shared by both; only the API may create its key.
  const automation = (host) => Object.fromEntries(Object.entries(settings[host]).filter(([key]) => key.startsWith("Automation:")));
  assert.deepEqual(automation("Api"), { "Automation:NotificationProtection:KeyDirectory": "/state/notification-keys", "Automation:NotificationProtection:GenerateKeys": "true" });
  assert.deepEqual(automation("Worker"), { "Automation:NotificationProtection:KeyDirectory": "/state/notification-keys", "Automation:EmailDelivery:Enabled": "true", "Automation:EmailDelivery:RecipientOrigin": "https://localhost:3443" });
  const rings = Object.entries(settings.Api).filter(([key]) => key.endsWith(":KeyDirectory")).map(([, directory]) => directory);
  assert.equal(new Set(rings).size, 3);
  assert.equal(settings.Api["Identity:Consent:TermsVersion"], services.portal.env.DOCRELAY_TERMS_VERSION);
  assert.equal(settings.Api["Identity:Consent:MarketingVersion"], services.portal.env.DOCRELAY_MARKETING_CONSENT_VERSION);
  for (const text of Object.values({ ...settings.Api, ...settings.Worker })) if (/^Host=/.test(text)) assert.match(text, /^Host=127\.0\.0\.1;Port=55470;Database=docrelay;Username=docrelay_\w+;Application Name=dev-/);

  // The isolated user-secrets files hold exactly these settings.
  const file = (host, id) => JSON.parse(readFileSync(join(directory, host, "Microsoft/UserSecrets", id, "secrets.json"), "utf8"));
  const id = (host) => `docrelay-${host.toLowerCase()}-synthetic`;
  assert.deepEqual(file("api", id("Api")), settings.Api);
  assert.deepEqual(file("worker", id("Worker")), settings.Worker);
  assert.equal(services.api.env.APPDATA, join(directory, "api"));
  const roles = (name) => readFileSync(join(directory, name), "utf8").trim().split("\n").map((l) => l.split(":")[3]);
  assert.deepEqual([roles("migrator.pgpass"), roles("api.pgpass"), roles("worker.pgpass")], [["docrelay_migrator"], ["docrelay_control", "docrelay_app"], ["docrelay_app", "docrelay_scheduler", "docrelay_mailer"]]);

  // Working folders: .NET reads appsettings*.json from there.
  for (const [name, host] of [["api", "Api"], ["worker", "Worker"], ["migrator", "Migrator"]]) assert.equal(join(services[name].cwd, `DocRelay.${host}.dll`), services[name].args[0]);
  assert.equal(services.api.env.ASPNETCORE_ENVIRONMENT, "Development");
  assert.equal(services.worker.env.DOTNET_ENVIRONMENT, "Development");
  assert.deepEqual(["migrator", "api", "worker"].map((n) => services[n].env.PGPASSFILE), ["migrator.pgpass", "api.pgpass", "worker.pgpass"].map((f) => join(directory, f)));
  assert.deepEqual([services.api.env.ASPNETCORE_URLS, services.worker.env.APPDATA, services.portal.env.DOCRELAY_API_ORIGIN], ["http://127.0.0.1:5480", join(directory, "worker"), "http://127.0.0.1:5480"]);
  for (const n of ["api", "worker"]) assert.equal(services[n].env["Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command"], "Warning");
  for (const n of ["portal", "marketing"]) assert.deepEqual([services[n].env.NEXT_TELEMETRY_DISABLED, services[n].args.slice(1, 4).join(" ")], ["1", "dev --hostname 127.0.0.1"]);
  for (const env of [services.api.env, services.migrator.env, buildEnvironment({ PATH: "/bin", SECRET: "x" })]) assert.deepEqual([env.DOTNET_CLI_TELEMETRY_OPTOUT, env.DOTNET_GENERATE_ASPNET_CERTIFICATE, env.SECRET], ["1", "false", undefined]);

  const everything = JSON.stringify(services);
  for (const value of secretValues(secrets)) assert.ok(!everything.includes(value));
  assert.ok(!everything.includes("--inherited") && services.api.env.ConnectionStrings__DocRelayRuntime === undefined);
  assert.match(services.portal.env.NODE_OPTIONS, /^--import=file:\/\/.*\/portal-guard\.mjs$/);
  for (const name of ["marketing", "api", "worker", "edge", "migrator"]) assert.equal(services[name].env.NODE_OPTIONS, undefined);
  assert.ok(!existsSync(join(directory, "edge-key")));
});

test("CF1: every DOCRELAY_ variable the Portal reads is set, so no .env file can fill one", () => {
  const names = new Set();
  for (const folder of ["lib", "app", "components"]) for (const file of readdirSync(join(ROOT, "apps/portal", folder), { recursive: true })) {
    if (/\.(ts|tsx|mjs)$/.test(file)) for (const [name] of readFileSync(join(ROOT, "apps/portal", folder, file), "utf8").matchAll(/DOCRELAY_[A-Z0-9_]+/g)) names.add(name);
  }
  for (const [name] of readFileSync(join(ROOT, "apps/portal/next.config.mjs"), "utf8").matchAll(/DOCRELAY_[A-Z0-9_]+/g)) names.add(name);
  const { portal } = describeServices({ instance: DEFAULT, root: ROOT, build: "/b", configuration: "/c", keyFile: "/k", runId: RUN, certificate: {}, env: {} });
  assert.ok(names.size >= 6);
  for (const name of names) assert.ok(name in portal.env, name);
});

test("secrets: strong, different each time, and only the exact file is accepted", (t) => {
  const a = generateSecrets(), b = generateSecrets(), dir = tempDir(t);
  assert.equal(new Set([...secretValues(a), ...secretValues(b)]).size, 14);
  mkdirSync(join(dir, "x"));
  for (const [content, ok] of [[JSON.stringify(a), true], ["{}", false], ["", false], [JSON.stringify({ ...a, postgresAdmin: "short" }), false], [JSON.stringify({ ...a, roles: {} }), false]]) {
    write(dir, "secrets.json", content);
    assert.equal(readSecrets(dir) !== null, ok);
  }
});
