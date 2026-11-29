import assert from "node:assert/strict";
import { readFileSync, readdirSync, statSync } from "node:fs";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

// Approved tokens are the single source of colour (UI_Design_System §08 "token dışında hex yok").
// Source files must reference var(--dr-*) / dr-* utilities / tokens.json, never literal colours.
const root = fileURLToPath(new URL("../../", import.meta.url));
const DIRS = ["app", "components", "views", "lib", "content"];
const COLOR = /#[0-9a-f]{3,8}\b|\brgba?\(\s*\d|\bhsla?\(\s*\d/i;

function files(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const full = join(dir, name);
    return statSync(full).isDirectory() ? files(full) : /\.(tsx?|css)$/.test(name) ? [full] : [];
  });
}

test("no literal colours outside the design-token package", () => {
  const offenders: string[] = [];
  for (const dir of DIRS) {
    for (const file of files(join(root, dir))) {
      readFileSync(file, "utf8").split("\n").forEach((line, i) => {
        if (COLOR.test(line)) offenders.push(`${file.slice(root.length)}:${i + 1}: ${line.trim()}`);
      });
    }
  }
  assert.deepEqual(offenders, []);
});
