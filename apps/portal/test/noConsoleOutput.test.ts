// I01-T03 (design §7, A11): the portal's production code never writes to the console (no analytics or logging of
// request bodies, tokens, cookies or addresses). Scans the source directories that ship and the shipped root files
// (proxy.ts, next.config.mjs); tests, test configurations and tooling configurations are exempt.
import assert from "node:assert/strict";
import { readdirSync, readFileSync, statSync } from "node:fs";
import { join } from "node:path";
import { test } from "node:test";

const root = new URL("..", import.meta.url).pathname;
const shipped = ["app", "lib", "components"];
const shippedRootFiles = ["proxy.ts", "next.config.mjs"];

function sources(directory: string): string[] {
  return readdirSync(directory).flatMap((name) => {
    const path = join(directory, name);
    if (statSync(path).isDirectory()) return sources(path);
    return /\.(ts|tsx|js|jsx|mjs)$/.test(name) ? [path] : [];
  });
}

test("no shipped portal source calls console", () => {
  const offenders = [...shipped.flatMap((directory) => sources(join(root, directory))), ...shippedRootFiles.map((name) => join(root, name))]
    .filter((path) => /\bconsole\s*\.\s*[a-z]+\s*\(/.test(readFileSync(path, "utf8")))
    .map((path) => path.slice(root.length));
  assert.deepEqual(offenders, []);
});
