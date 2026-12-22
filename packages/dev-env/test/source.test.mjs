// Guards on the source itself: which module may do what, and which commands exist.
import test from "node:test";
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { readdirSync, readFileSync } from "node:fs";
import net from "node:net";
import { join } from "node:path";
import { isChangeAllowed, PSQL } from "../src/change.mjs";
import { isAllowed } from "../src/run.mjs";
import { DEFAULT, INSTANCE_LABEL } from "../src/settings.mjs";
import { parseProcNet } from "../src/ports.mjs";
import { ROLES } from "../src/secrets.mjs";
import { judgeUnsupportedLocale } from "../acceptance/known.mjs";
import { exposedListeners } from "../acceptance/listeners.mjs";
import { ROOT } from "./fake-engine.mjs";

const SRC = join(import.meta.dirname, "../src"), files = readdirSync(SRC).filter((f) => f.endsWith(".mjs"));
const text = (file) => readFileSync(join(SRC, file), "utf8");
const imports = (file) => [...text(file).matchAll(/^import (?:(.+) from )?"([^"]+)";$/gm)].map(([, names = "", module]) => ({ module, names: names.replace(/[{}]/g, "").split(",").map((n) => n.trim()).filter(Boolean) }));
const closure = (file, seen = new Set()) => { if (!seen.has(file)) { seen.add(file); for (const { module } of imports(file)) if (module.startsWith("./")) closure(module.slice(2), seen); } return seen; };
const importers = (match) => files.filter((f) => imports(f).some(match)).sort();
const WRITING = /^(append|chmod|chown|copy|cp|create|link|mkdir|mkdtemp|open|rename|rm|rmdir|symlink|truncate|unlink|utimes|write|promises|default|\*|fs)/;

test("imports have one form, so these guards see all of them", () => {
  for (const file of files) assert.equal(text(file).match(/^\s*(import|export)\b.*\bfrom\b|^\s*import\s*["']/gm)?.length ?? 0, imports(file).length + (text(file).match(/^export .* from "\.\/execute\.mjs";$/gm)?.length ?? 0), file);
  for (const file of files) if (!["cli.mjs"].includes(file)) assert.doesNotMatch(text(file), /\bimport\(|\brequire\(|\beval\(/, file);
});

test("D3: the Doctor and dev:status can neither change, write, start nor signal anything", () => {
  for (const entry of ["doctor.mjs", "status.mjs", "reader.mjs"]) {
    const reachable = closure(entry);
    for (const forbidden of ["change.mjs", "write.mjs", "signal.mjs", "host-client.mjs", "gate.mjs", "start.mjs", "stop.mjs", "engine.mjs", "infrastructure.mjs"]) assert.ok(!reachable.has(forbidden), `${entry} reaches ${forbidden}`);
    for (const file of reachable) for (const { module, names } of imports(file)) {
      if (module === "node:fs") for (const name of names) assert.doesNotMatch(name, WRITING, `${file} imports ${name}`);
      if (module === "node:child_process") assert.deepEqual([file, names], ["execute.mjs", ["execFile"]]);
    }
  }
});

test("each dangerous ability lives in one place", () => {
  assert.deepEqual(files.filter((f) => /process\.kill\(/.test(text(f))), ["signal.mjs"]);
  assert.deepEqual(importers(({ module }) => module === "./execute.mjs"), ["change.mjs", "host-client.mjs", "run.mjs", "services.mjs"]);
  assert.deepEqual(files.filter((f) => imports(f).some(({ module, names }) => module === "./execute.mjs" && names.includes("execute"))), ["run.mjs"]); // the others use its pure parts
  assert.deepEqual(importers(({ module }) => module === "./change.mjs"), ["engine.mjs", "infrastructure.mjs"]);
  assert.deepEqual(importers(({ module }) => module === "node:child_process"), ["execute.mjs", "gate.mjs", "host-client.mjs"]);
  assert.deepEqual(importers(({ module, names }) => module === "node:fs" && names.some((n) => WRITING.test(n))), ["host-client.mjs", "process-host.mjs", "write.mjs"]);
  for (const f of ["host-client.mjs", "process-host.mjs"]) assert.deepEqual(imports(f).find((i) => i.module === "node:fs").names, ["openSync"]); // log files
});

test("G2, T8, GU8: the edge and the guard write nothing; no command exports or changes a certificate", () => {
  for (const entry of ["edge.mjs", "portal-guard.mjs"]) for (const file of closure(entry)) for (const { module, names } of imports(file)) {
    assert.ok(["node:fs", "node:http", "node:https", "node:tls", "node:crypto", "node:path"].includes(module) || module.startsWith("./"), `${file}: ${module}`);
    if (module === "node:fs") assert.deepEqual(names, ["readFileSync"], file);
  }
  const all = files.map(text).join("\n");
  assert.doesNotMatch(all, /--export-path|"--trust"|"--clean"|"--import"|add-trusted-cert|"-ep"/);
  assert.equal(all.match(/"--check-trust-machine-readable"/g).length, 2); // the allowlist entry and its one use on Linux
});

test("GU8: nothing outside this package refers to the guard", () => {
  const out = execFileSync("git", ["grep", "-lE", "portal-guard|DOCRELAY_DEV_EDGE_KEY_FILE|docrelay-dev-edge|@docrelay/dev-env"], { cwd: ROOT, encoding: "utf8" }).trim().split("\n");
  assert.deepEqual(out.filter((f) => !f.startsWith("packages/dev-env/") && !f.startsWith("docs/")), []);
});

test("G1: the changing commands name this project, and none removes anything", () => {
  const ok = (...line) => isChangeAllowed(DEFAULT, line[0], line.slice(1));
  const id = "11111111-2222-3333-4444-555555555555", up = ["docker", "compose", "-p", "docrelay-dev", "-f", "/r/infra/docker/compose.yaml", "-f", "/r/packages/dev-env/compose.dev.yaml", "--env-file", "/c/compose.env", "up", "-d", "--wait", "--wait-timeout", "600", "postgres", "mailpit"];
  assert.ok(ok(...up));
  for (const name of DEFAULT.containers) assert.ok(ok("docker", "stop", "-t", "30", name));
  assert.ok(ok("docker", "volume", "create", "--label", `${INSTANCE_LABEL}=${id}`, "docrelay-dev_postgres-data"));
  assert.ok(ok("docker", "exec", "-i", "docrelay-dev-postgres-1", ...PSQL));
  const other = (line, from, to) => line.map((x) => (x === from ? to : x));
  for (const bad of [other(up, "docrelay-dev", "docrelay-local"), other(up, "up", "down"), [...up, "-v"], other(up, "/c/compose.env", "/c/other"), other(up, "/r/infra/docker/compose.yaml", "evil.yaml"),
    ["docker", "compose", "-p", "docrelay-dev", "down"], ["docker", "compose", "-p", "docrelay-dev", "down", "-v"], ["docker", "compose", "-p", "docrelay-dev", "rm", "-f"], ["docker", "compose", "-p", "docrelay-local", "stop", "--timeout", "30"], ["docker", "compose", "-p", "docrelay-dev", "stop", "--timeout", "30"], ["docker", "stop", "-t", "30", "docrelay-local-postgres-1"], ["docker", "stop", "-t", "30", ...DEFAULT.containers],
    ["docker", "volume", "rm", "docrelay-dev_postgres-data"], ["docker", "volume", "prune", "-f"], ["docker", "system", "prune"], ["docker", "volume", "create", "docrelay-dev_postgres-data"], ["docker", "volume", "create", "--label", `${INSTANCE_LABEL}=${id}`, "other"],
    ["docker", "exec", "-i", "docrelay-local-postgres-1", ...PSQL], ["docker", "exec", "-i", "docrelay-dev-postgres-1", "sh"], ["docker", "rm", "-f", "x"], ["docker", "stop", "x"], ["kill", "1"], ["pnpm", "install"], ["dotnet", "dev-certs", "https", "--trust"]]) {
    assert.equal(ok(...bad), false, bad.join(" "));
    assert.equal(isAllowed(bad[0], bad.slice(1)), false, bad.join(" "));
  }
});

test("G3: a listener that is not on loopback is found", async (t) => {
  const open = (host) => new Promise((r) => { const s = net.createServer().listen(0, host, () => r(s)); t.after(() => s.close()); });
  const local = await open("127.0.0.1"), exposed = await open("0.0.0.0"), closed = await open("127.0.0.1"), port = (s) => s.address().port, free = port(closed);
  await new Promise((r) => closed.close(r));
  assert.deepEqual(exposedListeners([port(local)], []), []);
  assert.deepEqual(exposedListeners([port(local), port(exposed)], []), [`port ${port(exposed)}: exposed`]);
  assert.deepEqual(exposedListeners([free], []), [`port ${free}: no listener found`]); // no evidence is no success
  assert.deepEqual(exposedListeners([port(local)], [process.pid]), [`process ${process.pid} listens on ${port(exposed)}: exposed`]); // also on ports nobody asked about
  assert.equal(parseProcNet("h\n0: 0100007F:0D73 0:0 0A x x x 0 0 1", 3443)[0].loopback, true);
});

test("D2: the real Compose files and the role script still offer what pnpm dev uses", () => {
  const compose = readFileSync(join(ROOT, "infra/docker/compose.yaml"), "utf8"), dev = readFileSync(join(import.meta.dirname, "../compose.dev.yaml"), "utf8"), roles = readFileSync(join(ROOT, "infra/db/bootstrap-roles.sql"), "utf8");
  const service = (name) => compose.slice(compose.indexOf(`\n  ${name}:\n`), compose.indexOf(name === "postgres" ? "\n  mailpit:\n" : "\nvolumes:\n"));
  for (const name of ["postgres", "mailpit"]) assert.match(service(name), /healthcheck:/);
  for (const line of ["127.0.0.1:${DOCRELAY_PG_PORT:-5432}:5432", "POSTGRES_PASSWORD: ${DOCRELAY_PG_ADMIN_PASSWORD:?", "POSTGRES_USER: ${DOCRELAY_PG_ADMIN_USER:-docrelay_admin}", "POSTGRES_DB: ${DOCRELAY_PG_DATABASE:-docrelay}", "postgres-data:/var/lib/postgresql/data"]) assert.ok(service("postgres").includes(line), line);
  for (const line of ["127.0.0.1:${DOCRELAY_SMTP_PORT:-1025}:1025", "127.0.0.1:${DOCRELAY_MAILPIT_PORT:-8025}:8025"]) assert.ok(service("mailpit").includes(line), line);
  assert.equal(service("postgres").match(/^\s+- "[^"]*:\d+"$/gm).length + service("mailpit").match(/^\s+- "[^"]*:\d+"$/gm).length, 3); // no further port
  assert.match(dev, /external: true/);
  assert.equal(dev.match(/restart: "no"/g).length, 2);
  assert.equal(dev.match(/com\.docrelay\.dev\.instance: \$\{DOCRELAY_DEV_INSTANCE:\?\}/g).length, 2);
  for (const role of ROLES) { assert.ok(roles.includes(`current_setting('docrelay.${role}_password', true)`), role); assert.ok(roles.includes(`CREATE ROLE docrelay_${role} LOGIN`), role); }
  assert.deepEqual([...roles.matchAll(/CREATE ROLE (docrelay_\w+) LOGIN/g)].map((m) => m[1]).sort(), ROLES.map((r) => `docrelay_${r}`).sort());
});

test("PORTAL-FIX-01: the suite accepts exactly one known failure and never calls it passed", () => {
  const line = "Failed to proxy https://localhost:3443/unsupported-locale Error: write EPROTO 80B0:error:0A00010B:SSL routines:x:wrong version number:../x.c:78:\n";
  const known = { path: "/de/login", status: 500, lang: null, added: `GET\n${line}` };
  assert.equal(judgeUnsupportedLocale(known), "known defect");
  assert.equal(judgeUnsupportedLocale({ ...known, status: 404, lang: "en", added: "" }), "met");
  for (const other of [{ path: "/en/login" }, { path: "/de/w/x" }, { status: 502 }, { status: 403 }, { status: 503 }, { status: 200 }, { status: 404 }, { added: "" }, { added: "Error: something else\n" },
    { added: line + line }, { added: line.replace("unsupported-locale", "en/login") }, { added: line.replace("wrong version number", "x") }]) assert.equal(judgeUnsupportedLocale({ ...known, ...other }), "failed", JSON.stringify(other));
});
