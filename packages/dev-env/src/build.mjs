// Builds the three .NET hosts into a private folder per checkout, and skips that when nothing changed.
import { createHash } from "node:crypto";
import { existsSync, lstatSync, readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";

export const HOSTS = ["Api", "Worker", "Migrator"];
const ROOT_FILES = ["global.json", "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", ".editorconfig", "NuGet.config", "nuget.config"];

export const buildDirectory = (places, root) => join(places.build, createHash("sha256").update(root).digest("hex").slice(0, 16));
export const hostFolder = (directory, host) => join(directory, "bin", `DocRelay.${host}`, "debug");
export const hostProgram = (directory, host) => join(hostFolder(directory, host), `DocRelay.${host}.dll`);

export const buildArguments = (directory, host) => ["build", `src/Hosts/DocRelay.${host}`, "-c", "Debug", "--artifacts-path", directory,
  "-p:RestoreLockedMode=true", "--disable-build-servers", "-nodeReuse:false", "-v", "minimal"];

/** Path, size and modification time of every input, the SDK and the arguments. */
export function fingerprint(root, sdk) {
  const hash = createHash("sha256").update(JSON.stringify([root, sdk, buildArguments("", "")]));
  const add = (path) => { const info = lstatSync(join(root, path)); hash.update(`${path}\0${info.size}\0${info.mtimeMs}\n`); };
  for (const file of ROOT_FILES) if (existsSync(join(root, file))) add(file);
  const walk = (folder) => {
    for (const entry of readdirSync(join(root, folder), { withFileTypes: true }).sort((a, b) => (a.name < b.name ? -1 : 1))) {
      const path = `${folder}/${entry.name}`;
      if (entry.isDirectory()) { if (entry.name !== "bin" && entry.name !== "obj") walk(path); } else add(path);
    }
  };
  walk("src");
  return hash.digest("hex");
}

export function isBuilt(directory, stamp) {
  try { return readFileSync(join(directory, "stamp"), "utf8") === stamp && HOSTS.every((host) => existsSync(hostProgram(directory, host))); } catch { return false; }
}

/** Compiler errors only, without the rest of the log. */
export const compilerErrors = (log) => [...new Set(log.split("\n").filter((line) => /: error [A-Z]+\d+:/.test(line)).map((line) => line.trim()))].slice(0, 10);
