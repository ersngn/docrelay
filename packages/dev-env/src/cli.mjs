#!/usr/bin/env node
// `pnpm dev:doctor`: read-only diagnostics of the local development environment (DEVX-01-T01).
import { homedir } from "node:os";
import { fileURLToPath } from "node:url";
import { main } from "./doctor.mjs";
import { probePort } from "./ports.mjs";
import { run } from "./run.mjs";

process.exitCode = await main(process.argv.slice(2), {
  root: fileURLToPath(new URL("../../../", import.meta.url)),
  home: homedir(),
  env: process.env,
  platform: process.platform,
  nodeVersion: process.versions.node,
  now: Date.now(),
  uid: process.getuid?.(),
  run,
  probe: probePort,
  write: (text) => process.stdout.write(text),
});
