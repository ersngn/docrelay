// T01-T03 TM-84 (JavaScript half): the stored readers' canonical output parses in JavaScript. The expected outputs are
// the golden stored-reader text generated from the frozen reference of the merged codec (main 9e4f85c); the .NET golden
// test pins the production readers to the same text. Every canonical config and field must parse with JSON.parse to the
// same value as the stored input it was read from, including escaped C0/C1 controls, DEL, U+2028/U+2029 and CR.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";

const golden = JSON.parse(readFileSync(new URL("../../../tests/contracts/requirement-fields/golden/golden-stored-readers.json", import.meta.url), "utf8"));

test("the golden stored-reader text comes from the frozen reference", () => {
  assert.match(golden.reference, /9e4f85ccca3c9e4e1877406cc6a135a001b05f75/);
  assert.equal(golden.configs.length, 8);
});

test("TM-84: every canonical config parses to the stored value", () => {
  for (const entry of golden.configs) {
    assert.deepEqual(JSON.parse(entry.config), JSON.parse(entry.stored), entry.type);
  }
});

test("TM-84: stored control characters survive as escapes in every canonical field", () => {
  for (const entry of golden.configs) {
    const field = JSON.parse(entry.field);
    assert.equal(field.label, golden.row.label, entry.type);
    assert.equal(field.label, "L\u0001\r");
    assert.equal(field.helpText, "h\u001f\n");
    assert.ok(!/[\u0000-\u001f]/.test(entry.field), `${entry.type}: a raw control character in the canonical text`);
    assert.deepEqual(field.config, JSON.parse(entry.stored), entry.type);
  }

  const labels = JSON.parse(golden.configs[0].config).options.map((o) => o.label);
  assert.ok(labels.includes("a\u0001b") && labels.includes("a\u007fb") && labels.includes("a\u009fb") && labels.includes("\u2028\u2029"));
});

test("TM-84: the canonical snapshot fields parse and keep their order", () => {
  const stored = JSON.parse(golden.snapshot);
  assert.equal(golden.snapshotFields.length, stored.length);
  golden.snapshotFields.forEach((text, i) => {
    const field = JSON.parse(text);
    assert.equal(field.fieldKey, stored[i].fieldKey);
    assert.equal(field.label, "L\u0002");
    assert.deepEqual(field.config, stored[i].config);
  });
});
