// Starts a program behind a gate: it runs only after open(). If the starter ends before that, the pipe closes and the shell exits
// without ever running the program. `exec` keeps the process id, so no extra process stays.
import { spawn } from "node:child_process";

export function spawnGated(file, args, { cwd, env, log }) {
  const child = spawn("/bin/sh", ["-c", 'IFS= read -r go && [ "$go" = go ] && exec "$@" </dev/null', "gate", file, ...args],
    { cwd, env, detached: true, stdio: ["pipe", log, log] });
  child.stdin.on("error", () => {});
  return { child, open: () => child.stdin.end("go\n"), abandon: () => child.stdin.destroy() };
}
