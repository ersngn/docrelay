import { existsSync, readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { pass, warn, fail } from "./report.mjs";

const APPS = ["apps/portal", "apps/marketing"];
const REQUIRED = ["infra/docker/compose.yaml", "infra/db/bootstrap-roles.sql", ...APPS.map((app) => `${app}/package.json`),
  ...["Api", "Worker", "Migrator"].map((host) => `src/Hosts/DocRelay.${host}/DocRelay.${host}.csproj`)];

// Settings that would silently override what the development environment sets for its own processes.
const OVERRIDES = /^(((ASPNETCORE|DOTNET)_)?((ConnectionStrings|Identity|Api|Automation|Email|Workspaces|Templates|Admission|Kestrel)__\w+|(ENVIRONMENT|URLS|HTTPS?_PORTS))|(DOCRELAY|COMPOSE)_\w+|NODE_TLS_REJECT_UNAUTHORIZED)$/i;

export function checkDependencies(root) {
  const install = "Run pnpm install --frozen-lockfile.";
  const missing = APPS.filter((app) => !existsSync(join(root, app, "node_modules/next/package.json")));
  if (missing.length > 0) return fail("Dependencies", `not installed for ${missing.join(", ")}`, install);
  const read = (path) => { try { return readFileSync(join(root, path), "utf8"); } catch { return null; } };
  const wanted = read("pnpm-lock.yaml");
  if (wanted === null || wanted !== read("node_modules/.pnpm/lock.yaml")) {
    return { ...warn("Dependencies", "installed packages may not match pnpm-lock.yaml", install), blocksStart: true };
  }
  return pass("Dependencies", "installed and matching pnpm-lock.yaml");
}

/** Names only: values and file contents are never read into a result. */
export function checkConfiguration(root, env) {
  const missing = REQUIRED.filter((path) => !existsSync(join(root, path)));
  const results = [missing.length > 0
    ? fail("Configuration", `missing repository files: ${missing.join(", ")}`, "Restore them from Git; this checkout is incomplete or outdated.")
    : pass("Configuration", "required repository files are present")];
  const names = Object.keys(env).filter((name) => OVERRIDES.test(name)).sort();
  if (names.length > 0) {
    results.push(warn("Shell variables", `may override development settings: ${names.join(", ")}`, "Unset them in this shell unless you set them on purpose."));
  }
  const files = ["", ...APPS].flatMap((dir) => {
    try { return readdirSync(join(root, dir)).filter((f) => /^\.env(\.|$)/.test(f) && f !== ".env.example").map((f) => join(dir, f)); } catch { return []; }
  });
  if (files.length > 0) {
    results.push(warn("Env files", `may override development settings: ${files.join(", ")}`, "Check whether you still need them. The Doctor did not read them."));
  }
  return results;
}
