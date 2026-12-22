// Version requirements, read from the files that already define them.
import { readFileSync } from "node:fs";
import { join } from "node:path";

export class RequirementError extends Error {}

function read(root, name, parse) {
  try {
    const value = parse(readFileSync(join(root, name), "utf8"));
    if (value) return value;
  } catch { /* reported below, without the file's content */ }
  throw new RequirementError(`Cannot read the required version from ${name}.`);
}

export function readRequirements(root) {
  const manifest = (pick) => read(root, "package.json", (text) => pick(JSON.parse(text)));
  return {
    node: manifest((p) => /^>=(\d+\.\d+\.\d+)$/.exec(p.engines.node)?.[1]),
    nodeMajor: read(root, ".nvmrc", (text) => Number(/^v?(\d+)\./.exec(text.trim())?.[1])),
    pnpm: manifest((p) => /^pnpm@(\d+\.\d+\.\d+)/.exec(p.packageManager)?.[1]),
    sdk: read(root, "global.json", (text) => {
      const { version, rollForward = "latestPatch", allowPrerelease = false } = JSON.parse(text).sdk;
      return /^\d+\.\d+\.\d{3}/.test(version) && { version, rollForward, allowPrerelease };
    }),
  };
}
