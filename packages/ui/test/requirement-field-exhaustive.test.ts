// T01-T03, TM-32: a seventh requirement type added to a disposable copy of openapi.yaml must be rejected at compile time
// by the exhaustive `never` checks of the actual UI sources. The real specification is never modified (byte-for-byte
// checked); a control run against the unmodified copy proves the scratch setup itself type-checks.
import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const ui = fileURLToPath(new URL("..", import.meta.url));
const specPath = join(ui, "../../docs/api/openapi.yaml");
const openapiTs = join(ui, "../api-types/node_modules/.bin/openapi-typescript");
const tsc = join(ui, "node_modules/.bin/tsc");

/** Adds "seventh" to RequirementType and a SeventhField variant (a copy of DateField) to FieldInput. */
export function addSeventhType(yaml: string): string {
  const out = yaml
    .replace(/(\n    RequirementType:\n      type: string\n      enum:\n(?:      - [a-z_]+\n)+)/, "$1      - seventh\n")
    .replace(/(\n    FieldInput:\n      oneOf:\n(?:      - \$ref: '#\/components\/schemas\/[A-Za-z]+'\n)+)/, "$1      - $ref: '#/components/schemas/SeventhField'\n")
    .replace(/(\n          single_choice: '#\/components\/schemas\/SingleChoiceField'\n)/, "$1          seventh: '#/components/schemas/SeventhField'\n");
  const date = /\n    DateField:\n(?:      .*\n|        .*\n|          .*\n|            .*\n)+/.exec(out)![0];
  const seventh = date.replace("    DateField:", "    SeventhField:").replace(/const: date/, "const: seventh");
  return out.replace(date, date + seventh.slice(1));
}

function typecheck(yaml: string): { status: number; output: string } {
  const dir = mkdtempSync(join(tmpdir(), "docrelay-tm32-"));
  try {
    writeFileSync(join(dir, "openapi.yaml"), yaml);
    execFileSync(openapiTs, [join(dir, "openapi.yaml"), "--output", join(dir, "schema.d.ts")], { stdio: "pipe" });
    writeFileSync(join(dir, "tsconfig.json"), JSON.stringify({
      extends: join(ui, "tsconfig.json"),
      compilerOptions: { paths: { "@docrelay/api-types": [join(dir, "schema.d.ts")] }, typeRoots: [join(ui, "node_modules/@types")], noEmit: true },
      include: [join(ui, "src/requirement-fields/*.ts"), join(ui, "src/components/forms/FieldConfigEditor.tsx")],
    }));
    const r = spawnSync(tsc, ["-p", join(dir, "tsconfig.json")], { encoding: "utf8" });
    return { status: r.status ?? -1, output: r.stdout + r.stderr };
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}

test("TM-32: a seventh type fails the exhaustive checks; the unmodified scratch copy type-checks", { timeout: 180_000 }, () => {
  const original = readFileSync(specPath, "utf8");
  const before = createHash("sha256").update(original).digest("hex");
  const mutated = addSeventhType(original);
  assert.ok(mutated.includes("- seventh") && mutated.includes("SeventhField:") && mutated !== original);

  const control = typecheck(original);
  assert.equal(control.status, 0, control.output);

  const seventh = typecheck(mutated);
  assert.notEqual(seventh.status, 0, "a seventh type must not compile");
  assert.match(seventh.output, /src\/requirement-fields\/draft\.ts.*TS2322.*'never'/s);

  assert.equal(createHash("sha256").update(readFileSync(specPath, "utf8")).digest("hex"), before, "openapi.yaml unchanged");
});
