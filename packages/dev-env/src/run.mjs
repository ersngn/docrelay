// The only place that starts another program. Every command line must match this read-only allowlist exactly.
import { execFile } from "node:child_process";
import { VOLUME } from "./settings.mjs";

export const FORMATS = {
  endpoint: "{{json .Endpoints.docker.Host}}",
  server: "{{.Server.Version}}",
  containers: '{{.Names}}\t{{.Label "com.docker.compose.project"}}\t{{.Label "com.docker.compose.project.config_files"}}\t{{.Ports}}',
  named: '{{.Name}}\t{{.Label "com.docker.compose.project"}}',
  created: "{{.CreatedAt}}",
};
export const SECURITY = "/usr/bin/security";

const ALLOWED = [
  ["dotnet", "--list-sdks"],
  // The tool itself, not `dotnet dev-certs`: the SDK's first run may create a certificate.
  ["dotnet", /^\/.+\/DotnetTools\/dotnet-dev-certs\/[^/]+\/tools\/[^/]+\/any\/dotnet-dev-certs\.dll$/, "https", "--check-trust-machine-readable"],
  ["docker", "context", "inspect", "--format", FORMATS.endpoint],
  ["docker", "version", "--format", FORMATS.server],
  ["docker", "compose", "version", "--short"],
  ["docker", "ps", "--all", "--no-trunc", "--format", FORMATS.containers],
  ["docker", "volume", "ls", "--format", FORMATS.named],
  ["docker", "volume", "inspect", "--format", FORMATS.created, VOLUME],
  ["docker", "network", "ls", "--format", FORMATS.named],
  ["pnpm", "--version"],
  ["lsof", "-nP", /^-iTCP:\d{1,5}$/, "-sTCP:LISTEN", "-Fpc"],
  // Public certificates and identity names only; neither query reads a private key.
  [SECURITY, "find-certificate", "-a", "-c", "localhost", "-p"],
  [SECURITY, "find-identity", "-p", "ssl-server", "-s", "localhost"],
];

export function isAllowed(file, args) {
  const line = [file, ...args];
  return ALLOWED.some((entry) => entry.length === line.length
    && entry.every((part, i) => (part instanceof RegExp ? part.test(line[i]) : part === line[i])));
}

const INHERITED = ["PATH", "HOME", "USER", "LOGNAME", "TMPDIR", "LANG", "LC_ALL", "DOTNET_ROOT", "SSL_CERT_DIR", "DOCKER_CONFIG",
  "COREPACK_HOME", "XDG_CONFIG_HOME", "XDG_RUNTIME_DIR"];

export function childEnvironment(env) {
  const result = Object.fromEntries(INHERITED.filter((name) => env[name] !== undefined).map((name) => [name, env[name]]));
  // pnpm puts node_modules/.bin first on PATH; a dependency must not be able to stand in for docker or dotnet.
  if (result.PATH) result.PATH = result.PATH.split(":").filter((dir) => dir.startsWith("/") && !/\/node_modules\/\.bin\/?$/.test(dir)).join(":");
  return result;
}

/**
 * Runs one allowlisted command. Error output is never returned, because it can contain endpoints and paths.
 * @returns {Promise<{ok: boolean, code: number|null, reason: "ok"|"missing"|"timeout"|"denied"|"failed", stdout: string}>}
 */
export async function run(file, args, { env = {}, cwd = "/", timeout = 15_000 } = {}) {
  if (!isAllowed(file, args)) throw new Error("This command is not on the read-only allowlist.");
  return new Promise((resolve) => {
    // cwd "/" by default: no project file (global.json, .env) can change what the tool does.
    const options = { cwd, env: { ...childEnvironment(process.env), ...env }, timeout, killSignal: "SIGKILL", maxBuffer: 8 << 20 };
    execFile(file, args, options, (error, stdout, stderr) => {
      if (!error) return resolve({ ok: true, code: 0, reason: "ok", stdout });
      const reason = error.code === "ENOENT" ? "missing" : error.killed ? "timeout" : /permission denied/i.test(stderr) ? "denied" : "failed";
      resolve({ ok: false, code: typeof error.code === "number" ? error.code : null, reason, stdout: "" });
    });
  });
}
