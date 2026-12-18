// T02-T02: requirement list editing (T02 design §6.6, §13, owner decision D3). Positions are the list index, keys are stable
// across moves, a duplicate gets a new key, the unique-key rule mirrors the server's (422 INVALID at the later occurrence)
// and server problems are grouped onto the card at the submitted index.
import assert from "node:assert/strict";
import { test } from "node:test";

import { addOption, createFieldDraft, type FieldDraft } from "../src/requirement-fields/draft.ts";
import { addField, duplicateField, groupProblems, MAX_FIELDS, moveField, removeField, toFieldList } from "../src/requirement-fields/list.ts";

const keys = (fields: readonly FieldDraft[]) => fields.map((f) => f.fieldKey);

function three(): FieldDraft[] {
  let fields: FieldDraft[] = [];
  fields = addField(fields, "file", "Vergi levhası");
  fields = addField(fields, "short_text", "Yetkili adı");
  fields = addField(fields, "single_choice", "Şirket türü");
  fields[2] = addOption(fields[2]!, "Anonim");
  return fields;
}

test("added fields get unique keys generated once from their labels", () => {
  const fields = addField(addField([], "short_text", "Ad"), "short_text", "Ad");
  assert.deepEqual(keys(fields), ["ad", "ad_2"]);
  assert.deepEqual(keys(addField([], "date", "")), ["field_1"]);
});

test("moves keep every key, recompute positions 0 … n−1 and clamp at the ends", () => {
  const fields = three();
  const moved = moveField(fields, 0, 2);
  assert.deepEqual(keys(moved), ["yetkili_adi", "sirket_turu", "vergi_levhasi"]);
  assert.deepEqual(keys(moveField(fields, 2, 0)), ["sirket_turu", "vergi_levhasi", "yetkili_adi"]);
  assert.deepEqual(keys(moveField(fields, 0, -1)), keys(fields));
  assert.deepEqual(keys(moveField(fields, 2, 9)), keys(fields));
  const result = toFieldList(moved);
  assert.equal(result.ok, true);
  if (result.ok) assert.deepEqual(result.value.map((f) => [f.fieldKey, f.position]), [["yetkili_adi", 0], ["sirket_turu", 1], ["vergi_levhasi", 2]]);
});

test("a duplicate is inserted after its source with a new key and an independent config", () => {
  const fields = three();
  const copy = duplicateField(fields, 2)!;
  assert.deepEqual(keys(copy), ["vergi_levhasi", "yetkili_adi", "sirket_turu", "sirket_turu_2"]);
  assert.deepEqual(copy[3]!.config, fields[2]!.config);
  assert.notEqual(copy[3]!.config, fields[2]!.config);
  assert.equal(duplicateField(fields, 7), null);
  assert.equal(toFieldList(copy).ok, true);
});

test("removing keeps the remaining order and contiguous positions", () => {
  const result = toFieldList(removeField(three(), 1));
  assert.equal(result.ok, true);
  if (result.ok) assert.deepEqual(result.value.map((f) => [f.fieldKey, f.position]), [["vergi_levhasi", 0], ["sirket_turu", 1]]);
});

test("the list is capped at the contract's maximum", () => {
  let fields: FieldDraft[] = [];
  for (let i = 0; i < MAX_FIELDS; i++) fields = addField(fields, "short_text", `F ${i}`);
  assert.equal(fields.length, 100);
  assert.equal(addField(fields, "short_text", "extra").length, 100);
  assert.equal(duplicateField(fields, 0), null);
});

test("a repeated key is a 422 INVALID at the later occurrence, only when every field is valid on its own", () => {
  const a = createFieldDraft("short_text", "Ad", [], 1);
  const b = { ...createFieldDraft("short_text", "Soyad", [], 2), fieldKey: "ad" };
  assert.deepEqual(toFieldList([a, b]), { ok: false, status: 422, truncated: false, errors: [{ path: "fields[1].fieldKey", code: "INVALID", class: 422 }] });
  const invalid = { ...b, label: "" };
  const result = toFieldList([a, invalid]);
  assert.equal(result.ok, false);
  if (!result.ok) assert.deepEqual(result.errors, [{ path: "fields[1].label", code: "REQUIRED", class: 400 }]);
});

test("server problems are grouped onto the card at the submitted index", () => {
  const grouped = groupProblems(
    [
      { path: "fields[1].config.maxLength", code: "OUT_OF_RANGE" },
      { path: "fields[1].label", code: "REQUIRED" },
      { path: "fields[0]", code: "INVALID" },
      { path: "fields[5].fieldKey", code: "INVALID" },
      { path: "fields", code: "OUT_OF_RANGE" },
      { path: "name", code: "TOO_LONG" },
      { path: "description", code: "SOMETHING_NEW" },
    ],
    3,
  );
  assert.deepEqual(grouped.byField.get(1), [{ path: "config.maxLength", code: "OUT_OF_RANGE" }, { path: "label", code: "REQUIRED" }]);
  assert.deepEqual(grouped.byField.get(0), [{ path: "", code: "INVALID" }]);
  assert.deepEqual(grouped.list, [{ path: "fields[5].fieldKey", code: "INVALID" }, { path: "fields", code: "OUT_OF_RANGE" }]);
  assert.deepEqual(grouped.other, [{ path: "name", code: "TOO_LONG" }, { path: "description", code: "INVALID" }]);
});
