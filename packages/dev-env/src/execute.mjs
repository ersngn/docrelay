// Runs one command that an allowlist accepted. Only run.mjs and change.mjs may import this module (enforced by a test).
import { execFile } from "node:child_process";

const INHERITED = ["PATH", "HOME", "USER", "LOGNAME", "TMPDIR", "LANG", "LC_ALL", "DOTNET_ROOT", "SSL_CERT_DIR", "DOCKER_CONFIG",
  "COREPACK_HOME", "XDG_CONFIG_HOME", "XDG_RUNTIME_DIR"];

export function childEnvironment(env) {
  const result = Object.fromEntries(INHERITED.filter((name) => env[name] !== undefined).map((name) => [name, env[name]]));
  // pnpm puts node_modules/.bin first on PATH; a dependency must not be able to stand in for docker or dotnet.
  if (result.PATH) result.PATH = result.PATH.split(":").filter((dir) => dir.startsWith("/") && !/\/node_modules\/\.bin\/?$/.test(dir)).join(":");
  return result;
}

export const accepts = (list, file, args) => list.some((entry) => entry.length === args.length + 1
  && entry.every((part, i) => { const value = i === 0 ? file : args[i - 1]; return part instanceof RegExp ? part.test(value) : part === value; }));

/**
 * Error output is never returned, because it can contain endpoints and paths.
 * @returns {Promise<{ok: boolean, code: number|null, reason: "ok"|"missing"|"timeout"|"denied"|"failed", stdout: string}>}
 */
export function execute(file, args, { env = {}, cwd = "/", timeout = 15_000, input, signal } = {}) {
  return new Promise((resolve) => {
    // cwd "/" by default: no project file (global.json, .env) can change what the tool does.
    const options = { cwd, env: { ...childEnvironment(process.env), ...env }, timeout, killSignal: "SIGKILL", maxBuffer: 8 << 20, signal };
    const child = execFile(file, args, options, (error, stdout, stderr) => {
      if (!error) return resolve({ ok: true, code: 0, reason: "ok", stdout });
      const reason = error.code === "ENOENT" ? "missing" : error.killed ? "timeout" : /permission denied/i.test(stderr) ? "denied" : "failed";
      resolve({ ok: false, code: typeof error.code === "number" ? error.code : null, reason, stdout: "" });
    });
    child.stdin?.on("error", () => {}); // the command ended before it read everything; its result says so
    child.stdin?.end(input ?? "");
  });
}
