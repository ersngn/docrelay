// T01 §10.1 / TM-58: every FieldInput bound comes from docs/api/openapi.yaml; the committed file never drifts.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";

import { extractRequirementFieldBounds, renderRequirementFieldBounds, OPENAPI_PATH, BOUNDS_PATH } from "../scripts/requirement-field-bounds.mjs";
import { REQUIREMENT_FIELD_BOUNDS as committed } from "../src/requirement-field-bounds.ts";

test("the committed bounds equal a fresh extraction from openapi.yaml (no drift)", () => {
  const fresh = extractRequirementFieldBounds(readFileSync(OPENAPI_PATH, "utf8"));
  assert.deepEqual(committed, fresh);
  assert.equal(readFileSync(BOUNDS_PATH, "utf8"), renderRequirementFieldBounds(fresh));
});

test("the bounds carry the contract values the UI rules rely on", () => {
  assert.deepEqual(committed.types, ["file", "short_text", "long_text", "number", "date", "single_choice"]);
  assert.deepEqual(committed.field, {
    fieldKey: { minLength: 1, maxLength: 80, pattern: "^[a-z][a-z0-9_]*$" },
    label: { minLength: 1, maxLength: 160 },
    helpText: { minLength: 0, maxLength: 2000 },
    position: { minimum: 0, maximum: 99 },
  });
  assert.deepEqual(committed.config.file, {
    maxFiles: { minimum: 1, maximum: 10 },
    maxBytes: { minimum: 1, maximum: 25000000 },
    allowedMime: {
      minItems: 1,
      maxItems: 6,
      enum: [
        "application/pdf", "image/jpeg", "image/png",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "text/csv",
      ],
    },
  });
  assert.deepEqual(committed.config.short_text, { minLength: { minimum: 0, maximum: 200 }, maxLength: { minimum: 1, maximum: 200 } });
  assert.deepEqual(committed.config.long_text, { minLength: { minimum: 0, maximum: 5000 }, maxLength: { minimum: 1, maximum: 5000 } });
  assert.deepEqual(committed.config.number, { scale: { minimum: 0, maximum: 6 } });
  assert.deepEqual(committed.config.single_choice, {
    options: { minItems: 1, maxItems: 100 },
    value: { minLength: 1, maxLength: 80 },
    label: { minLength: 1, maxLength: 160 },
  });
  assert.equal(committed.fieldsMaxItems, 100);
});

test("a changed bound in the specification is detected as drift", () => {
  const spec = readFileSync(OPENAPI_PATH, "utf8");
  const mutated = spec.replace(/(ShortTextConfig:[\s\S]*?maxLength:[\s\S]*?maximum: )200/, "$1201");
  assert.notEqual(mutated, spec);
  assert.notDeepEqual(extractRequirementFieldBounds(mutated), committed);
});
