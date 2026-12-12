// T01-T03 cross-engine parity: the committed tests/contracts/requirement-fields/parity.json must equal a fresh
// computation by the UI rules on this Node runtime (the .NET side runs the same cases through the production codec).
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";

import { buildParityCorpus, PARITY_PATH } from "../scripts/requirement-field-parity.ts";

test("the committed parity corpus equals a fresh computation by the UI rules on Node", () => {
  const committed = JSON.parse(readFileSync(PARITY_PATH, "utf8"));
  const fresh = buildParityCorpus();
  assert.deepEqual(committed.text, fresh.text);
  assert.deepEqual(committed.numbers, fresh.numbers);
  assert.equal(committed.runtime.unicode, fresh.runtime.unicode, "regenerate when Node's Unicode version changes");
});
