// A stand-in application process for the process tests. Behaviour comes from the test's world file.
import { spawn } from "node:child_process";
import { appendFileSync, existsSync, readFileSync } from "node:fs";

const [name, dir] = process.argv.slice(2);
const world = () => JSON.parse(readFileSync(`${dir}/world.json`, "utf8"));
const behaviour = world().apps?.[name] ?? {};
appendFileSync(`${dir}/events.log`, `${name} ran ${process.pid}\n`);
if (behaviour.print) console.log(behaviour.print);
if (behaviour.grandchild) spawn(process.execPath, ["-e", behaviour.grandchild === "stubborn" ? "process.on('SIGTERM',()=>{});setInterval(()=>{},1e3)" : "setInterval(()=>{},1e3)"], { stdio: "ignore" });
if (behaviour.lateGrandchild) setTimeout(() => spawn(process.execPath, ["-e", "setInterval(()=>{},1e3)"], { stdio: "ignore" }), behaviour.lateGrandchild);
process.on("SIGTERM", () => { if (behaviour.ignoreTerm) return; appendFileSync(`${dir}/events.log`, `${name} stopped\n`); setTimeout(() => process.exit(0), behaviour.slow ?? 0); });
setInterval(() => { if (existsSync(`${dir}/exit-${name}`)) process.exit(3); }, 50);
