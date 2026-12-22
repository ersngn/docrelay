// Runs start, stop, status or doctor for a disposable instance that the acceptance suite described in a file. `pnpm dev` has no way to do this.
import { readFileSync } from "node:fs";
import { homedir } from "node:os";
import { fileURLToPath } from "node:url";
import { createEngine } from "../src/engine.mjs";
import { main as doctor } from "../src/doctor.mjs";
import { probePort } from "../src/ports.mjs";
import { createReader } from "../src/reader.mjs";
import { run } from "../src/run.mjs";
import { describeInstance } from "../src/settings.mjs";

const [command, file] = process.argv.slice(2);
const { stateHome, root, ...description } = JSON.parse(readFileSync(file, "utf8"));
if (!/^docrelay-accept-[0-9a-f]{8}$/.test(description.project)) throw new Error("Not a disposable instance.");
const ctx = { root: root ?? fileURLToPath(new URL("../../../", import.meta.url)).replace(/\/$/, ""), home: homedir(), stateHome, env: process.env, platform: process.platform,
  nodeVersion: process.versions.node, now: Date.now(), uid: process.getuid(), instance: describeInstance(description), run, probe: probePort, write: (text) => process.stdout.write(text) };
process.stdout.on("error", () => {});
ctx.engine = { ...createReader(ctx), ...createEngine(ctx) };
process.exit(command === "doctor" ? await doctor([], ctx) : await (await import(`../src/${command}.mjs`))[command](ctx));
