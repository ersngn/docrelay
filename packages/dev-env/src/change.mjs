// The commands that change something, each bound to one instance's project, volume and container. Only the start and stop
// modules may import this one (enforced by a test). There is no command that removes a volume, container or network.
import { spawn } from "node:child_process";
import { accepts, childEnvironment } from "./execute.mjs";
import { INSTANCE_LABEL } from "./settings.mjs";
import { signalOwnChild } from "./signal.mjs";

const UUID = "[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}";
export const PSQL = ["psql", "-X", "-q", "-At", "-v", "ON_ERROR_STOP=1", "-U", "docrelay_admin", "-d", "docrelay", "-f", "-"];

const allowed = ({ project, volume, containers }) => [
  ["docker", "volume", "create", "--label", new RegExp(`^${INSTANCE_LABEL.replaceAll(".", "\\.")}=${UUID}$`), volume],
  ["docker", "compose", "-p", project, "-f", /^\/.+\/infra\/docker\/compose\.yaml$/, "-f", /^\/.+\/packages\/dev-env\/compose\.dev\.yaml$/,
    "--env-file", /^\/.+\/compose\.env$/, "up", "-d", "--wait", "--wait-timeout", /^\d{1,4}$/, "postgres", "mailpit"],
  // By name, after its label was compared with the saved state: other containers of the project are not touched.
  ...containers.map((name) => ["docker", "stop", "-t", /^\d{1,3}$/, name]),
  ["docker", "exec", "-i", containers[0], ...PSQL],
];

export const isChangeAllowed = (instance, file, args) => accepts(allowed(instance), file, args);

export const createChange = (instance) => async (file, args, options) => {
  if (!isChangeAllowed(instance, file, args)) throw new Error("This command is not on the allowlist for changes.");
  return executeInGroup(file, args, options);
};

/**
 * Like execute(), but in an own process group: Ctrl+C in the terminal does not reach the command, and stopping it also ends its
 * helpers (Docker runs Compose as a separate process). Error output is dropped.
 */
function executeInGroup(file, args, { env = {}, timeout = 15_000, input, signal } = {}) {
  return new Promise((resolve) => {
    const child = spawn(file, args, { cwd: "/", env: { ...childEnvironment(process.env), ...env }, detached: true, stdio: ["pipe", "pipe", "ignore"] });
    let stdout = "", why = null, killer;
    const end = (reason) => { if (why) return; why = reason; signalOwnChild(child, "SIGTERM"); killer = setTimeout(() => signalOwnChild(child, "SIGKILL"), 5_000); };
    const timer = setTimeout(() => end("timeout"), timeout), abort = () => end("aborted");
    if (signal?.aborted) abort(); else signal?.addEventListener("abort", abort, { once: true });
    const done = (result) => { clearTimeout(timer); clearTimeout(killer); signal?.removeEventListener("abort", abort); resolve(result); };
    child.stdout.setEncoding("utf8").on("data", (chunk) => { if (stdout.length < 8 << 20) stdout += chunk; });
    child.stdin.on("error", () => {}); // the command ended before it read everything; its result says so
    child.stdin.end(input ?? "");
    child.once("error", () => done({ ok: false, code: null, reason: "missing", stdout: "" }));
    child.once("close", (code) => done(code === 0 && !why ? { ok: true, code: 0, reason: "ok", stdout } : { ok: false, code, reason: why ?? "failed", stdout: "" }));
  });
}
