import test from "node:test";
import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { readdirSync, readFileSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { join } from "node:path";
import { main } from "../src/doctor.mjs";
import { isAllowed, childEnvironment, run } from "../src/run.mjs";
import { render, sanitize } from "../src/report.mjs";
import { checkout, fakeRun, fail, reply, saveState, snapshot, tempDir, volumeListed, NOW, SECRET, write } from "./helpers.mjs";

const TRUSTED = JSON.stringify([{ Thumbprint: "A".repeat(40), X509SubjectAlternativeNameExtension: ["localhost"], ValidityNotBefore: "2026-03-31T00:00:00Z",
  ValidityNotAfter: "2027-10-31T00:00:00Z", IsHttpsDevelopmentCertificate: true, IsExportable: true, TrustLevel: "Full" }]);

function setup(t, overrides = {}, context = {}) {
  const root = checkout(t), home = tempDir(t), sdk = tempDir(t);
  write(sdk, "10.0.405/DotnetTools/dotnet-dev-certs/10.0.16/tools/net10.0/any/dotnet-dev-certs.dll");
  const f = fakeRun({ "dotnet /": reply(TRUSTED), "dotnet --list-sdks": reply(`10.0.405 [${sdk}]\n`), ...overrides });
  let output = "";
  const ctx = { root, home, env: { npm_config_user_agent: "pnpm/9.15.9 npm/?" }, platform: "linux", nodeVersion: "26.13.1", now: NOW,
    uid: process.getuid(), run: f.run, probe: async () => "free", write: (s) => { output += s; }, ...context };
  return { root, home, calls: f.calls, start: async (args = []) => ({ code: await main(args, ctx), output }) };
}

test("healthy first-time machine: ready, exit 0", async (t) => {
  const { code, output } = await setup(t).start();
  assert.equal(code, 0, output);
  assert.match(output, /Environment: first-time setup/);
  assert.match(output, /Result: READY/);
  assert.doesNotMatch(output, /FAIL|WARN/);
});

test("healthy existing environment: ready, exit 0, nothing changed, no secret printed", async (t) => {
  const s = setup(t, volumeListed);
  saveState(s.home);
  const before = [snapshot(s.root), snapshot(s.home)];
  const { code, output } = await s.start();
  assert.equal(code, 0, output);
  assert.match(output, /Environment: existing/);
  assert.deepEqual([snapshot(s.root), snapshot(s.home)], before);
  assert.ok(!output.includes(SECRET) && !output.includes(s.home));
});

test("warnings alone do not block", async (t) => {
  const s = setup(t);
  write(s.root, "pnpm-lock.yaml", "changed");
  const { code, output } = await s.start();
  assert.equal(code, 0);
  assert.match(output, /Result: READY with 1 warning/);
});

test("blocking issues: exit 1, each listed with a fix", async (t) => {
  const s = setup(t, { "docker version": fail(), "dotnet --list-sdks": reply("10.0.404 [/x/sdk]\n") });
  const { code, output } = await s.start();
  assert.equal(code, 1);
  assert.match(output, /Result: NOT READY/);
  assert.match(output, /Blocking: \.NET SDK, Docker Engine\n/);
  for (const line of output.split("\n").map((l, i, all) => [l, all[i + 1]]).filter(([l]) => l.startsWith("FAIL"))) assert.match(line[1], /^\s+Fix: /);
});

test("a database volume that Docker lists but cannot describe never ends as ready", async (t) => {
  for (const saved of [false, true]) {
    const s = setup(t, { ...volumeListed, "docker volume inspect": fail("timeout", null) });
    if (saved) saveState(s.home);
    const { code, output } = await s.start();
    assert.equal(code, 1);
    assert.doesNotMatch(output, /Result: READY/);
    assert.match(output, saved ? /Environment: unknown/ : /Environment: damaged/);
  }
});

test("every command the Doctor issues is on the read-only allowlist", async (t) => {
  for (const platform of ["linux", "darwin"]) {
    const s = setup(t, volumeListed, { platform, probe: async () => "busy", env: {} });
    saveState(s.home);
    await s.start();
    assert.ok(s.calls.length > 8);
    for (const c of s.calls) assert.ok(isAllowed(c.file, c.args), `${c.file} ${c.args.join(" ")}`);
  }
});

test("the runner refuses anything else", async () => {
  for (const [file, ...args] of [["docker", "compose", "up"], ["docker", "volume", "rm", "x"], ["docker", "ps"], ["docker", "inspect", "x"],
    ["dotnet", "dev-certs", "https", "--trust"], ["dotnet", "dev-certs", "https"], ["dotnet", "/x/other.dll", "https", "--check-trust-machine-readable"],
    ["/usr/bin/security", "add-trusted-cert"], ["security", "find-identity"], ["pnpm", "install"], ["sh", "-c", "true"], ["kill", "1"],
    ["docker", "context", "inspect", "--format", "{{json .}}"], ["docker", "volume", "inspect", "--format", "{{.CreatedAt}}", "other"]]) {
    assert.equal(isAllowed(file, args), false, `${file} ${args.join(" ")}`);
  }
  // A program that does not exist: if the guard ever broke, this test must not execute a real command.
  await assert.rejects(run("/nonexistent/docrelay-doctor-test", []), /not on the read-only allowlist/);
});

test("child processes do not inherit unrelated variables", () => {
  const env = childEnvironment({ PATH: "/bin", HOME: "/h", ConnectionStrings__DocRelayRuntime: SECRET, NODE_OPTIONS: "--x", DOCKER_HOST: "tcp://x" });
  assert.deepEqual(env, { PATH: "/bin", HOME: "/h" });
  // A dependency's program must not stand in for docker or dotnet.
  assert.equal(childEnvironment({ PATH: "/repo/node_modules/.bin:/usr/bin:.:relative::/bin" }).PATH, "/usr/bin:/bin");
});

test("a started program really sees only that environment, and its error output is dropped", async (t) => {
  const bin = tempDir(t);
  write(bin, "pnpm", "#!/bin/sh\n/usr/bin/env\necho leaked-error >&2\n", 0o700);
  write(bin, "docker", `#!/bin/sh\necho ${SECRET} >&2\nexit 3\n`, 0o700);
  process.env.DOCRELAY_DOCTOR_TEST = SECRET;
  t.after(() => { delete process.env.DOCRELAY_DOCTOR_TEST; });
  const reply = await run("pnpm", ["--version"], { env: { PATH: bin } });
  assert.match(reply.stdout, /^PATH=/m);
  assert.ok(!reply.stdout.includes(SECRET) && !reply.stdout.includes("leaked-error"));
  assert.deepEqual(await run("docker", ["compose", "version", "--short"], { env: { PATH: bin } }), { ok: false, code: 3, reason: "failed", stdout: "" });
});

test("output is sanitized", () => {
  assert.equal(sanitize("/h/me/x", "/h/me"), "~/x");
  assert.equal(sanitize("a\u001b[31mb\u0007\nc", "/h"), "a[31mb c");
  assert.equal(sanitize("a\u200e\u202eb\u2028c", "/h"), "abc");
  assert.equal(sanitize("https://user:pw@host/x", "/h"), "https://***@host/x");
  const pair = (value) => ["Host=x;Password", value].join("=");
  assert.equal(sanitize(`${pair(SECRET)};a`, "/h"), `${pair("***")};a`);
  assert.ok(!render({ results: [{ label: "X", status: "FAIL", detail: `token=${SECRET}`, fix: "y" }], environment: "unknown", home: "/h" }).includes(SECRET));
});

test("the source can only read files, start allowlisted commands and probe loopback ports", () => {
  const allowed = {
    "node:fs": ["existsSync", "lstatSync", "readdirSync", "readFileSync"], "node:path": ["join"], "node:crypto": ["X509Certificate"],
    "node:child_process": ["execFile"], "node:net": ["net"], "node:os": ["homedir"], "node:url": ["fileURLToPath"],
  };
  const src = fileURLToPath(new URL("../src/", import.meta.url));
  for (const name of readdirSync(src)) {
    const text = readFileSync(join(src, name), "utf8");
    assert.equal(text.match(/^\s*import\b/gm)?.length ?? 0, text.match(/^import (.+) from "([^"]+)";$/gm)?.length ?? 0, `${name}: import form`);
    for (const [, names, module] of text.matchAll(/^import (.+) from "([^"]+)";$/gm)) {
      if (module.startsWith("./")) continue;
      for (const imported of names.replace(/[{}]/g, "").split(",").map((n) => n.trim())) {
        assert.ok(allowed[module]?.includes(imported), `${name} imports ${imported} from ${module}`);
      }
      if (module === "node:child_process") assert.equal(name, "run.mjs");
      if (module === "node:net") assert.equal(name, "ports.mjs");
    }
    assert.doesNotMatch(text, /\bimport\(|\brequire\(|process\.kill|shell:|\bfetch\(/, name);
  }
});

test("usage and internal errors use exit code 2", async (t) => {
  assert.equal((await setup(t).start(["--fix"])).code, 2);
  const help = await setup(t).start(["--help"]);
  assert.equal(help.code, 0);
  assert.match(help.output, /Exit codes/);
  const broken = setup(t);
  rmSync(join(broken.root, "global.json"));
  assert.equal((await broken.start()).code, 2);
  const crash = await setup(t, {}, { probe: async () => { throw new Error(SECRET); } }).start();
  assert.equal(crash.code, 2);
  assert.ok(!crash.output.includes(SECRET));
});

test("the real command line works without any tool installed and exits 1", async (t) => {
  const home = tempDir(t), empty = tempDir(t);
  const cli = fileURLToPath(new URL("../src/cli.mjs", import.meta.url));
  const { code, stdout } = await new Promise((resolve) => execFile(process.execPath, [cli], { env: { PATH: empty, HOME: home }, timeout: 60_000 },
    (error, out) => resolve({ code: error?.code ?? 0, stdout: out })));
  assert.equal(code, 1, stdout);
  assert.match(stdout, /FAIL {2}Docker context/);
  assert.match(stdout, /Result: NOT READY/);
  assert.deepEqual(readdirSync(home), []);
});
