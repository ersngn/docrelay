// TM-33 (UI half of TM-48 and TM-51): the UI rule copy over the shared fixtures of tests/contracts/requirement-fields.
// Every fixture whose surfaces include "ui" must get exactly the expected outcome: valid fixtures produce the expected
// canonical FieldInput, invalid ones the expected errors. L (lexeme-only) fixtures are .NET-only and never reach the UI.
// The server is authoritative: T01-T03 runs the same fixtures through the .NET codec and ajv.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";

import { fromFieldInput, toFieldInputList, type FieldInput } from "../src/requirement-fields/draft.ts";

interface Fixture {
  id: string;
  category: "S" | "N" | "L";
  surfaces: string[];
  fields?: FieldInput[];
  expect: { outcome: "valid"; canonical: FieldInput[] } | { outcome: 400 | 422; errors: { path: string; code: string }[] };
}

const file = JSON.parse(readFileSync(new URL("../../../tests/contracts/requirement-fields/fixtures.json", import.meta.url), "utf8")) as { version: number; fixtures: Fixture[] };

test("the fixture file is well-formed and categorised", () => {
  assert.equal(file.version, 1);
  const ids = file.fixtures.map((f) => f.id);
  assert.equal(new Set(ids).size, ids.length);
  for (const f of file.fixtures) {
    assert.ok(["S", "N", "L"].includes(f.category), f.id);
    if (f.category === "L") assert.ok(!f.surfaces.includes("ui") && !f.surfaces.includes("ajv"), f.id);
  }
  assert.ok(file.fixtures.filter((f) => f.surfaces.includes("ui")).length >= 40);
});

for (const fixture of file.fixtures.filter((f) => f.surfaces.includes("ui"))) {
  test(`${fixture.category} ${fixture.id}`, () => {
    const result = toFieldInputList(fixture.fields!.map((field) => fromFieldInput(field)), fixture.fields!.map((field) => field.position));
    if (fixture.expect.outcome === "valid") {
      assert.deepEqual(result.ok ? result.value : result.errors, fixture.expect.canonical);
      // Canonical member order (T01 design section 8): the contract's property order, at every level.
      const order = (v: unknown): unknown => (Array.isArray(v) ? v.map(order) : v && typeof v === "object" ? Object.entries(v).map(([k, x]) => [k, order(x)]) : null);
      if (result.ok) assert.deepEqual(order(result.value), order(fixture.expect.canonical));
      for (const c of fixture.expect.canonical) assert.equal(JSON.stringify(JSON.parse(JSON.stringify(c))), JSON.stringify(c));
      return;
    }

    assert.equal(result.ok, false);
    if (!result.ok) {
      assert.equal(result.status, fixture.expect.outcome);
      assert.deepEqual(result.errors.map(({ path, code }) => ({ path, code })), fixture.expect.errors);
    }
  });
}
