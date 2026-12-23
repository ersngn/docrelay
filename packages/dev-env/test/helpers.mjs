// Shared test doubles. Everything is synthetic: temporary directories, invented versions and answers.
import { mkdtempSync, mkdirSync, writeFileSync, chmodSync, rmSync, readdirSync, lstatSync, readFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, dirname } from "node:path";

export const VOLUME = "docrelay-dev_postgres-data";
export const ID = "11111111-2222-3333-4444-555555555555";
export const SECRET = "synthetic-Secret-value-93";
export const NOW = Date.parse("2026-12-22T12:00:00Z");

export function tempDir(t) {
  const dir = mkdtempSync(join(tmpdir(), "docrelay-doctor-"));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  return dir;
}

export function write(root, path, content = "x", mode = 0o600) {
  const file = join(root, path);
  mkdirSync(dirname(file), { recursive: true, mode: 0o700 });
  writeFileSync(file, content);
  chmodSync(file, mode);
}

/** A checkout with every canonical file the Doctor reads, and installed dependencies. */
export function checkout(t) {
  const root = tempDir(t);
  write(root, "global.json", JSON.stringify({ sdk: { version: "10.0.405", rollForward: "latestPatch", allowPrerelease: false } }));
  write(root, "package.json", JSON.stringify({ packageManager: "pnpm@9.15.9", engines: { node: ">=26.13.1", pnpm: "9.15.9" } }));
  write(root, ".nvmrc", "26.13.1\n");
  write(root, "pnpm-lock.yaml", "lock-a\n");
  write(root, "node_modules/.pnpm/lock.yaml", "lock-a\n");
  for (const file of ["infra/docker/compose.yaml", "infra/db/bootstrap-roles.sql", "src/Hosts/DocRelay.Api/DocRelay.Api.csproj", "src/Hosts/DocRelay.Worker/DocRelay.Worker.csproj",
    "src/Hosts/DocRelay.Migrator/DocRelay.Migrator.csproj"]) write(root, file);
  for (const app of ["portal", "marketing"]) {
    write(root, `apps/${app}/package.json`, "{}");
    write(root, `apps/${app}/node_modules/next/package.json`, "{}");
  }
  return root;
}

export function stateManifest(overrides = {}) {
  return { schemaVersion: 2, instance: "default", instanceId: ID, phase: "ready", volume: VOLUME, bootstrapSha256: "a".repeat(64),
    keyFiles: { "api-keys": ["key-1.xml"], "outbound-keys": [], "notification-keys": [] }, ...overrides };
}

/** Saved state as T02 writes it, with a secret value that must never reach the output. */
export function saveState(home, manifest = stateManifest()) {
  const base = ".docrelay/dev/default";
  for (const dir of ["outbound-keys", "notification-keys"]) mkdirSync(join(home, base, dir), { recursive: true, mode: 0o700 });
  write(home, `${base}/manifest.json`, typeof manifest === "string" ? manifest : JSON.stringify(manifest));
  write(home, `${base}/secrets.json`, `{"password":"${SECRET}"}`);
  write(home, `${base}/api-keys/key-1.xml`, `<key>${SECRET}</key>`);
  return join(home, base);
}

const ok = (stdout) => ({ ok: true, code: 0, reason: "ok", stdout });
export const fail = (reason = "failed", code = 1) => ({ ok: false, code, reason, stdout: "" });

/** Replies keyed by the command line without its --format text. Overrides win. */
export function fakeRun(overrides = {}) {
  const calls = [];
  const replies = {
    "dotnet --list-sdks": ok("8.0.419 [/opt/dotnet/sdk]\n10.0.405 [/opt/dotnet/sdk]\n"),
    "docker context inspect": ok('"unix:///var/run/docker.sock"\n'),
    "docker version": ok("29.3.1\n"),
    "docker info": ok('"ENGINE-1"\n'),
    "docker compose version": ok("5.1.1\n"),
    "docker ps": ok(""),
    "docker volume ls": ok(""),
    "docker network ls": ok(""),
    "pnpm --version": ok("9.15.9\n"),
    "ps": ok("  1  1  0 Ss  Mon Dec 21 10:00:00 2026\n"),
    ...overrides,
  };
  const run = async (file, args, options = {}) => {
    calls.push({ file, args, env: options.env ?? {}, cwd: options.cwd });
    const line = [file.split("/").pop(), ...args].join(" ");
    const key = Object.keys(replies).filter((k) => line.startsWith(k)).sort((a, b) => b.length - a.length)[0];
    return key ? replies[key] : fail("missing", null);
  };
  return { run, calls };
}

export const reply = ok;
export const volumeListed = { "docker volume ls": ok(`${VOLUME}\t${ID}\n`) };

/** Every path with its type, mode, size, mtime and content: proves that a run changed nothing. */
export function snapshot(root) {
  const out = {};
  const walk = (dir) => {
    for (const name of readdirSync(dir)) {
      const path = join(dir, name);
      const stat = lstatSync(path);
      out[path] = [stat.mode, stat.size, stat.mtimeMs, stat.isFile() ? readFileSync(path, "utf8") : ""];
      if (stat.isDirectory()) walk(path);
    }
  };
  walk(root);
  return out;
}
