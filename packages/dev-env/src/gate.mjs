// Starts a program behind a gate: it runs only after open(). If the starter ends before that, the pipe closes and the shell exits
// without ever running the program. `exec` keeps the process id, so no extra process stays.
import { spawn } from "node:child_process";

export function spawnGated(file, args, { cwd, env, log }) {
  return gated('IFS= read -r go && [ "$go" = go ] && exec "$@" </dev/null', file, args, { cwd, env, stdio: ["pipe", log, log] });
}

/** The same for a command that reads its standard input: open(input) passes it on. Its error output is dropped. */
export const spawnGatedCommand = (file, args, { cwd, env }) => gated('IFS= read -r go && [ "$go" = go ] && exec "$@"', file, args, { cwd, env, stdio: ["pipe", "pipe", "ignore"] });

function gated(script, file, args, options) {
  const child = spawn("/bin/sh", ["-c", script, "gate", file, ...args], { ...options, detached: true });
  child.stdin.on("error", () => {}); // the program ended before it read everything; its result says so
  return { child, open: (input = "") => child.stdin.end(`go\n${input}`), abandon: () => child.stdin.destroy() };
}
