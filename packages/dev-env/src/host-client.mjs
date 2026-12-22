// The supervisor's side of the process host.
import { fork } from "node:child_process";
import { openSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { childEnvironment } from "./execute.mjs";
import { signalOwnChild } from "./signal.mjs";
import { makeDirectory } from "./write.mjs";

export async function startHost({ directory, limits, env = {} }) {
  makeDirectory(join(directory, "logs"));
  const log = openSync(join(directory, "logs", "process-host.log"), "a", 0o600);
  // Detached: its own session, so closing the terminal does not reach it.
  const host = fork(fileURLToPath(new URL("process-host.mjs", import.meta.url)), [JSON.stringify({ directory, limits })],
    { detached: true, cwd: "/", execArgv: [], env: { ...childEnvironment(process.env), ...env }, stdio: ["ignore", log, log, "ipc"] });
  const waiting = new Map(), exits = new Map(), listeners = new Set();
  let next = 1, ended = false;
  const over = new Promise((resolve) => {
    const end = () => { ended = true; for (const { reject } of waiting.values()) reject(new Error("The process host ended.")); waiting.clear(); resolve(); };
    host.once("exit", end);
    host.once("error", end);
  });
  const ready = new Promise((resolve, reject) => {
    host.on("message", ({ id, event, value, error, ...rest }) => {
      if (event === "ready") return resolve();
      if (event === "exited") { exits.get(rest.name)?.(rest); for (const listener of listeners) listener(rest); return undefined; }
      const { resolve: done, reject: refuse } = waiting.get(id) ?? {};
      waiting.delete(id);
      return error ? refuse?.(Object.assign(new Error(error), { code: rest.code })) : done?.(value);
    });
    over.then(() => reject(new Error("The process host did not start.")));
  });
  const ask = (message) => new Promise((resolve, reject) => {
    if (ended) return reject(new Error("The process host ended."));
    const id = next++;
    waiting.set(id, { resolve, reject });
    host.send({ id, ...message }, (error) => { if (error && waiting.delete(id)) reject(error); });
    return undefined;
  });
  await ready;
  return {
    pid: host.pid, over,
    get ended() { return ended; },
    /** Resolves with the leader's identity; `exited` resolves when the process and its group are gone. */
    async start(spec) {
      const exited = new Promise((resolve) => exits.set(spec.name, resolve));
      return { leader: await ask({ type: "start", ...spec }), exited };
    },
    stop: (names, limit) => ask({ type: "stop", names, limit }),
    refresh: () => ask({ type: "refresh" }),
    /** Ends every current and later wait for a graceful end. */
    hurry: () => ask({ type: "hurry" }).catch(() => {}),
    /** For a host that does not answer any more. The recovery then ends its applications from their record. */
    kill: () => signalOwnChild(host, "SIGKILL"),
    onExit: (listener) => { listeners.add(listener); return () => listeners.delete(listener); },
    /** Everything was stopped before: ends the host itself. */
    async close() { if (!ended && host.connected) host.disconnect(); await over; },
  };
}
