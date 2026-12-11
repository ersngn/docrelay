// T01-T03, TM-31 and TM-28: the shared requirement-field fixtures and canonical outputs against an independent JSON
// Schema validator (ajv 2020-12 with ajv-formats), compiled from the actual openapi.yaml schemas with their references.
// ajv sees parsed JSON values only: S (schema-representable) fixtures must get the expected verdict; N (normalization or
// semantic) fixtures must be schema-valid; L (lexeme-only) fixtures are never given to ajv. Every input ajv rejects must
// be an expected 400 (I-10: nothing schema-invalid is ever accepted).
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";

import Ajv2020 from "ajv/dist/2020.js";
import addFormats from "ajv-formats";
import { load } from "js-yaml";

const spec = load(readFileSync(new URL("../../../docs/api/openapi.yaml", import.meta.url), "utf8"));
const corpus = JSON.parse(readFileSync(new URL("../../../tests/contracts/requirement-fields/fixtures.json", import.meta.url), "utf8"));

const ajv = new Ajv2020({ strict: false, allErrors: true });
addFormats(ajv);
ajv.addSchema({ $id: "https://contracts.docrelay.test/openapi", components: { schemas: spec.components.schemas } });
const ref = (name) => ({ $ref: `https://contracts.docrelay.test/openapi#/components/schemas/${name}` });
const fieldList = ajv.compile({ ...spec.components.schemas.TemplateCreate.properties.fields, items: ref("FieldInput") });
const fieldInput = ajv.compile(ref("FieldInput"));

const withAjv = corpus.fixtures.filter((f) => f.surfaces.includes("ajv"));

test("the validator is compiled from the real contract (a FieldInput list of at most 100)", () => {
  assert.equal(spec.components.schemas.TemplateCreate.properties.fields.maxItems, 100);
  assert.equal(fieldList([]), true);
  assert.equal(fieldList([{}]), false);
  assert.ok(withAjv.length >= 60, `${withAjv.length} fixtures for ajv`);
});

test("L fixtures are never given to ajv; S and N fixtures carry parsed JSON", () => {
  for (const f of corpus.fixtures) {
    if (f.category === "L") assert.ok(!f.surfaces.includes("ajv") && f.raw !== undefined, f.id);
    else assert.ok(Array.isArray(f.fields), f.id);
  }
});

for (const f of withAjv) {
  test(`TM-31 ${f.category} ${f.id}`, () => {
    const valid = fieldList(f.fields);
    const detail = JSON.stringify(fieldList.errors ?? []);
    if (f.category === "S") {
      assert.equal(valid, f.expect.outcome === "valid", `ajv verdict for S fixture: ${detail}`);
    } else {
      assert.equal(valid, true, `N fixture must be schema-valid (decided by ${f.clarification ?? "a rule"}): ${detail}`);
    }

    if (!valid) assert.equal(f.expect.outcome, 400, "ajv rejects only expected-400 fixtures");
  });
}

test("TM-28: every expected canonical output is a valid FieldInput without null or extra members", () => {
  let count = 0;
  for (const f of corpus.fixtures.filter((x) => x.expect.outcome === "valid")) {
    for (const field of f.expect.canonical) {
      assert.equal(fieldInput(field), true, `${f.id}: ${JSON.stringify(fieldInput.errors)}`);
      assert.ok(!JSON.stringify(field).includes("null"), f.id);
      count++;
    }
  }
  assert.ok(count >= 25, `${count} canonical outputs`);
});
