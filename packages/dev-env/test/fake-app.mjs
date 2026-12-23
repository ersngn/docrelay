// A stand-in application process for the process tests. Behaviour comes from the test's world.
import { spawn } from "node:child_process";
import { appendFileSync, existsSync } from "node:fs";
import { readWorld } from "./world-file.mjs";

const [name, dir] = process.argv.slice(2);
const behaviour = readWorld(dir).apps?.[name] ?? {};
appendFileSync(`${dir}/events.log`, `${name} ran ${process.pid}\n`);
if (behaviour.print) console.log(behaviour.print);
if (behaviour.grandchild) spawn(process.execPath, ["-e", behaviour.grandchild === "stubborn" ? "process.on('SIGTERM',()=>{});setInterval(()=>{},1e3)" : "setInterval(()=>{},1e3)"], { stdio: "ignore" });
if (behaviour.lateGrandchild) setTimeout(() => spawn(process.execPath, ["-e", "setInterval(()=>{},1e3)"], { stdio: "ignore" }), behaviour.lateGrandchild);
process.on("SIGTERM", () => { if (behaviour.ignoreTerm) return; appendFileSync(`${dir}/events.log`, `${name} stopped\n`); setTimeout(() => process.exit(0), behaviour.slow ?? 0); });
setInterval(() => { if (existsSync(`${dir}/exit-${name}`)) process.exit(3); }, 50);
