#!/usr/bin/env node
// `pnpm dev`, `pnpm dev:stop`, `pnpm dev:status` and `pnpm dev:doctor` (the default).
import { homedir } from "node:os";
import { fileURLToPath } from "node:url";
import { main as doctor } from "./doctor.mjs";
import { probePort } from "./ports.mjs";
import { run } from "./run.mjs";
import { DEFAULT } from "./settings.mjs";

const HELP = `Usage:
  pnpm dev          start the local development environment and keep it running
  pnpm dev:stop     stop it (your data stays)
  pnpm dev:status   show what runs
  pnpm dev:doctor   check this computer

The commands take no options. Exit codes: dev and dev:stop 0 success, 1 failure, 2 usage or internal error;
dev:status 0 ready, 1 starting, stopping or degraded, 2 usage or internal error, 3 stopped.
`;

const ctx = {
  root: fileURLToPath(new URL("../../../", import.meta.url)).replace(/\/$/, ""),
  home: homedir(),
  env: process.env,
  platform: process.platform,
  nodeVersion: process.versions.node,
  now: Date.now(),
  uid: process.getuid?.(),
  instance: DEFAULT,
  run,
  probe: probePort,
  write: (text) => process.stdout.write(text),
};
process.stdout.on("error", () => {}); // a closed terminal must not interrupt an orderly stop
process.stderr.on("error", () => {});

const [command, ...rest] = process.argv.slice(2);
const load = {
  start: async () => (await import("./start.mjs")).start,
  stop: async () => (await import("./stop.mjs")).stop,
  status: async () => (await import("./status.mjs")).status,
}[command];

if (!load) process.exitCode = await doctor(process.argv.slice(2), ctx);
else if (rest.length > 0) { ctx.write(["--help", "-h"].includes(rest[0]) ? HELP : `This command takes no options.\n\n${HELP}`); process.exitCode = ["--help", "-h"].includes(rest[0]) ? 0 : 2; }
else {
  try {
    const { readRequirements } = await import("./requirements.mjs");
    readRequirements(ctx.root);
    // `dev:status` gets an engine that can only read.
    const { createReader } = await import("./reader.mjs");
    ctx.engine = command === "status" ? createReader(ctx) : { ...createReader(ctx), ...(await import("./engine.mjs")).createEngine(ctx) };
    process.exit(await (await load())(ctx));
  } catch (error) {
    ctx.write(`The command failed: unexpected ${error?.name ?? "error"}. Run pnpm dev:doctor.\n`);
    process.exit(2);
  }
}
