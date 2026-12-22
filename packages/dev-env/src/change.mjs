// The commands that change something, each bound to one instance's project, volume and container. Only the start and stop
// modules may import this one (enforced by a test). There is no command that removes a volume, container or network.
import { accepts, childEnvironment } from "./execute.mjs";
import { spawnGatedCommand } from "./gate.mjs";
import { INSTANCE_LABEL } from "./settings.mjs";
import { groupMembers } from "./identity.mjs";
import { signalOrphans, signalOwnChild } from "./signal.mjs";

const UUID = "[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}";
const psql = (database) => ["psql", "-X", "-q", "-At", "-v", "ON_ERROR_STOP=1", "-U", "docrelay_admin", "-d", database, "-f", "-"];
export const PSQL = psql("docrelay");
export const PSQL_SERVER = psql("postgres"); // to ask the server itself whether the database exists

const allowed = ({ project, volume, containers }) => [
  ["docker", "volume", "create", "--label", new RegExp(`^${INSTANCE_LABEL.replaceAll(".", "\\.")}=${UUID}$`), volume],
  ["docker", "compose", "-p", project, "-f", /^\/.+\/infra\/docker\/compose\.yaml$/, "-f", /^\/.+\/packages\/dev-env\/compose\.dev\.yaml$/,
    "--env-file", /^\/.+\/compose\.env$/, "up", "-d", "--wait", "--wait-timeout", /^\d{1,4}$/, "postgres", "mailpit"],
  // By name, after its label was compared with the saved state: other containers of the project are not touched.
  ...containers.map((name) => ["docker", "stop", "-t", /^\d{1,3}$/, name]),
  ["docker", "exec", "-i", containers[0], ...PSQL],
  ["docker", "exec", "-i", containers[0], ...PSQL_SERVER],
];

export const isChangeAllowed = (instance, file, args) => accepts(allowed(instance), file, args);

/** @param table the process table; without it, helpers of a stopped command cannot be found */
export const createChange = (instance, { table = async () => null } = {}) => async (file, args, options) => {
  if (!isChangeAllowed(instance, file, args)) throw new Error("This command is not on the allowlist for changes.");
  return executeInGroup(file, args, { table, ...options });
};

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/**
 * Like execute(), but in an own process group: Ctrl+C in the terminal does not reach the command, and stopping it also ends its
 * helpers (Docker runs Compose as a separate process). Error output is dropped.
 * `record(identity)` is called before the command may run and with null after it ended, so that a crash cannot lose track of it.
 */
async function executeInGroup(file, args, { env = {}, timeout = 15_000, input = "", signal, table, record }) {
  const { child, open, abandon } = spawnGatedCommand(file, args, { cwd: "/", env: { ...childEnvironment(process.env), ...env } });
  const exit = new Promise((resolve) => { child.once("exit", (code) => resolve(code)); child.once("error", () => resolve(null)); });
  const closed = new Promise((resolve) => { child.once("close", resolve); child.once("error", resolve); });
  let stdout = "", why = null, killer, gaveUp;
  const stopped = new Promise((resolve) => { gaveUp = resolve; });
  child.stdout.setEncoding("utf8").on("data", (chunk) => { if (stdout.length < 8 << 20) stdout += chunk; });
  const end = (reason) => { if (why) return; why = reason; gaveUp(); signalOwnChild(child, "SIGTERM"); killer = setTimeout(() => signalOwnChild(child, "SIGKILL"), 5_000); };
  const timer = setTimeout(() => end("timeout"), timeout), abort = () => end("aborted");
  if (signal?.aborted) abort(); else signal?.addEventListener("abort", abort, { once: true });
  try {
    if (record) {
      const identity = (await table())?.get(child.pid);
      if (identity) try { record(identity); } catch (error) { abandon(); throw error; } // without a record it must not run
      else { abandon(); why ??= "failed"; }
    }
    if (!why) open(input);
    const code = await exit;
    if (!why) await Promise.race([closed, stopped]); // a helper may keep the output open; the limits still count
    if (why) { // the command was stopped: end helpers that outlived it, too
      for (let i = 0, silent = 0; i < 80 && silent < 10; i++) {
        const now = await table();
        if (now && !signalOrphans(child.pid, now, process.getuid(), i < 50 ? "SIGTERM" : "SIGKILL")) break;
        if (!now) silent += 1;
        await sleep(100);
      }
      await Promise.race([closed, sleep(500)]);
    }
    const reason = why ?? (code === 0 ? "ok" : code === 127 ? "missing" : "failed");
    return { ok: reason === "ok", code, reason, stdout: reason === "ok" ? stdout : "" };
  } finally {
    clearTimeout(timer);
    clearTimeout(killer);
    signal?.removeEventListener("abort", abort);
    // The entry goes only when the system confirms that nothing of the command is left; an entry that names too much is safe.
    const now = record ? await table() : null;
    if (now && (now.has(child.pid) || groupMembers(child.pid, now).length === 0)) try { record(null); } catch { /* the old entry stays */ }
  }
}
