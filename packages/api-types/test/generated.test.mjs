// Drift check (ADR-014 §5): src/schema.d.ts must equal a fresh openapi-typescript run on the committed contract.
import { execFileSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { test } from "node:test";
import assert from "node:assert/strict";
import { fileURLToPath } from "node:url";

const root = join(dirname(fileURLToPath(import.meta.url)), "..");
const cli = join(root, "node_modules", ".bin", process.platform === "win32" ? "openapi-typescript.cmd" : "openapi-typescript");

test("generated types match docs/api/openapi.yaml", () => {
  const dir = mkdtempSync(join(tmpdir(), "docrelay-api-types-"));
  try {
    const out = join(dir, "schema.d.ts");
    execFileSync(cli, [join(root, "../../docs/api/openapi.yaml"), "--output", out], { stdio: "pipe" });
    const expected = readFileSync(out, "utf8");
    const committed = readFileSync(join(root, "src/schema.d.ts"), "utf8");
    assert.ok(committed === expected, "packages/api-types/src/schema.d.ts is stale: run `pnpm --filter @docrelay/api-types generate`");
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test("the generated module exposes paths, components and operations", () => {
  const committed = readFileSync(join(root, "src/schema.d.ts"), "utf8");
  for (const name of ["export interface paths", "export interface components", "export interface operations"]) {
    assert.ok(committed.includes(name), `missing: ${name}`);
  }
});
