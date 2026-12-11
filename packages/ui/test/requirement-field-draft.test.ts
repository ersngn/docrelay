// T01-T02: the FieldConfigEditor draft model. Stable identity (labels never change fieldKey or option values),
// deterministic option editing, and conversion to the generated FieldInput contract with server-shaped error paths
// (400-class value problems before 422-class relations, one problem per member, contract member order).
import assert from "node:assert/strict";
import { test } from "node:test";

import {
  addOption, changeType, createFieldDraft, fromFieldInput, moveOption, removeOption, setField, setOptionLabel,
  toFieldInput, toFieldInputList, toggleMime, type FieldDraft, type FieldInput,
} from "../src/requirement-fields/draft.ts";

const TYPES = ["file", "short_text", "long_text", "number", "date", "single_choice"] as const;

test("a new field of every type has a generated key and converts to a valid FieldInput", () => {
  for (const [i, type] of TYPES.entries()) {
    let draft = createFieldDraft(type, "Vergi Levhas\u0131", [], i + 1);
    if (type === "single_choice") draft = addOption(draft, "Evet");
    const result = toFieldInput(draft, i);
    assert.equal(result.ok, true, type);
    if (result.ok) {
      assert.equal(result.value.type, type);
      assert.equal(result.value.fieldKey, "vergi_levhasi");
      assert.equal(result.value.position, i);
      assert.equal(result.value.config.schemaVersion, 1);
    }
  }
});

test("label edits never change the fieldKey or option values", () => {
  let draft = createFieldDraft("single_choice", "\u015eirket", [], 1);
  draft = addOption(draft, "Evet");
  draft = setField(draft, { label: "Firma" });
  draft = setOptionLabel(draft, 0, "Kabul");
  assert.equal(draft.fieldKey, "sirket");
  assert.equal(draft.config.type === "single_choice" && draft.config.options[0]!.value, "evet");
});

test("option editing is deterministic and values stay unique", () => {
  let draft = createFieldDraft("single_choice", "Se\u00e7im", [], 1);
  for (const label of ["Evet", "Evet", "Hay\u0131r"]) draft = addOption(draft, label);
  const values = () => (draft.config.type === "single_choice" ? draft.config.options.map((o) => o.value) : []);
  assert.deepEqual(values(), ["evet", "evet_2", "hayir"]);
  draft = moveOption(draft, 2, -1);
  assert.deepEqual(values(), ["evet", "hayir", "evet_2"]);
  draft = moveOption(draft, 0, -1);
  assert.deepEqual(values(), ["evet", "hayir", "evet_2"]);
  draft = removeOption(draft, 0);
  draft = addOption(draft, "Evet");
  assert.deepEqual(values(), ["hayir", "evet_2", "evet"]);
});

test("changing the type keeps key, label, help text and required, and resets the config", () => {
  let draft = createFieldDraft("number", "Tutar", [], 1);
  draft = setField(draft, { helpText: "TL", isRequired: false });
  draft = changeType(draft, "date");
  assert.deepEqual([draft.type, draft.fieldKey, draft.label, draft.helpText, draft.isRequired], ["date", "tutar", "Tutar", "TL", false]);
  assert.deepEqual(draft.config, { type: "date", min: "", max: "" });
});

test("value problems are reported per member, in contract order, on server paths", () => {
  const draft: FieldDraft = { ...createFieldDraft("file", "", [], 1), fieldKey: "Bad" };
  const withConfig: FieldDraft = { ...draft, config: { type: "file", maxFiles: "11", maxMegabytes: "26", allowedMime: [] } };
  const result = toFieldInput(withConfig, 0);
  assert.deepEqual(result, {
    ok: false,
    errors: [
      { path: "fieldKey", code: "INVALID_FORMAT", class: 400 },
      { path: "label", code: "REQUIRED", class: 400 },
      { path: "config.maxFiles", code: "OUT_OF_RANGE", class: 400 },
      { path: "config.maxBytes", code: "OUT_OF_RANGE", class: 400 },
      { path: "config.allowedMime", code: "OUT_OF_RANGE", class: 400 },
    ],
  });
});

test("relation problems appear only when no value problem exists (C-5 stage order)", () => {
  let draft = createFieldDraft("short_text", "Ad", [], 1);
  draft = { ...draft, config: { type: "short_text", minLength: "10", maxLength: "5" } };
  assert.deepEqual(toFieldInput(draft, 0), { ok: false, errors: [{ path: "config.maxLength", code: "OUT_OF_RANGE", class: 422 }] });
  assert.deepEqual(toFieldInput({ ...draft, label: "" }, 0), { ok: false, errors: [{ path: "label", code: "REQUIRED", class: 400 }] });

  let number = createFieldDraft("number", "Tutar", [], 1);
  number = { ...number, config: { type: "number", min: "1,25", max: "1", scale: "1" } };
  assert.deepEqual(toFieldInput(number, 0), {
    ok: false,
    errors: [{ path: "config.min", code: "OUT_OF_RANGE", class: 422 }, { path: "config.max", code: "OUT_OF_RANGE", class: 422 }],
  });

  let choice = createFieldDraft("single_choice", "Se\u00e7", [], 1);
  choice = addOption(addOption(choice, "Evet"), "Evet ");
  assert.deepEqual(toFieldInput(choice, 0), { ok: false, errors: [{ path: "config.options[1].label", code: "INVALID", class: 422 }] });
});

test("canonical output: help text normalized or omitted, numbers canonical, MB to bytes, MIME order preserved", () => {
  let draft = createFieldDraft("number", "  Tutar\u3000", [], 1);
  draft = setField(draft, { helpText: "a\r\nb" });
  draft = { ...draft, config: { type: "number", min: "-0", max: "1,50", scale: "2" } };
  const number = toFieldInput(draft, 4);
  assert.deepEqual(number.ok && number.value, {
    fieldKey: "tutar", label: "Tutar", helpText: "a\nb", isRequired: true, position: 4, type: "number",
    config: { schemaVersion: 1, min: 0, max: 1.5, scale: 2 },
  });

  let file = createFieldDraft("file", "Belge", [], 1);
  file = setField(file, { helpText: "   " });
  file = { ...file, config: { type: "file", maxFiles: "2", maxMegabytes: "0,5", allowedMime: ["image/png", "application/pdf"] } };
  const fileResult = toFieldInput(file, 0);
  assert.deepEqual(fileResult.ok && fileResult.value, {
    fieldKey: "belge", label: "Belge", isRequired: true, position: 0, type: "file",
    config: { schemaVersion: 1, maxFiles: 2, maxBytes: 500000, allowedMime: ["image/png", "application/pdf"] },
  });
});

test("toggling MIME types keeps the contract order and never duplicates", () => {
  let file = createFieldDraft("file", "Belge", [], 1);
  file = toggleMime(toggleMime(file, "text/csv"), "image/png"); // the default selection is PDF
  assert.deepEqual(file.config.type === "file" && file.config.allowedMime, ["application/pdf", "image/png", "text/csv"]);
  file = toggleMime(file, "application/pdf");
  assert.deepEqual(file.config.type === "file" && file.config.allowedMime, ["image/png", "text/csv"]);
});

test("an existing FieldInput round-trips through the draft unchanged", () => {
  const inputs = [
    { fieldKey: "a", label: "A", helpText: "h", isRequired: false, position: 3, type: "file", config: { schemaVersion: 1, maxFiles: 10, maxBytes: 25000000, allowedMime: ["text/csv"] } },
    { fieldKey: "n", label: "N", isRequired: true, position: 0, type: "number", config: { schemaVersion: 1, min: -12.25, max: 999999999.999999, scale: 6 } },
    { fieldKey: "d", label: "D", isRequired: true, position: 1, type: "date", config: { schemaVersion: 1, min: "0001-01-01" } },
    { fieldKey: "c", label: "C", isRequired: true, position: 2, type: "single_choice", config: { schemaVersion: 1, options: [{ value: "A", label: "x" }, { value: "a", label: "y" }] } },
    { fieldKey: "s", label: "S", isRequired: true, position: 5, type: "short_text", config: { schemaVersion: 1, minLength: 0, maxLength: 200 } },
    { fieldKey: "l", label: "L", isRequired: true, position: 6, type: "long_text", config: { schemaVersion: 1, minLength: 5, maxLength: 5 } },
  ] satisfies FieldInput[];
  for (const input of inputs) {
    const result = toFieldInput(fromFieldInput(input), input.position);
    assert.deepEqual(result.ok && result.value, input);
  }
});

test("a field list applies the C-5 stage order across fields, positions by index, and caps at 10", () => {
  let relation = createFieldDraft("short_text", "A", [], 1);
  relation = { ...relation, config: { type: "short_text", minLength: "10", maxLength: "5" } };
  const missing = { ...createFieldDraft("date", "", ["a"], 2) };
  assert.deepEqual(toFieldInputList([relation, missing]), { ok: false, status: 400, truncated: false, errors: [{ path: "fields[1].label", code: "REQUIRED", class: 400 }] });
  assert.deepEqual(toFieldInputList([relation]), { ok: false, status: 422, truncated: false, errors: [{ path: "fields[0].config.maxLength", code: "OUT_OF_RANGE", class: 422 }] });
  const many = Array.from({ length: 12 }, (_, i) => ({ ...createFieldDraft("date", "", [], i + 1) }));
  const capped = toFieldInputList(many);
  assert.equal(capped.ok, false);
  if (!capped.ok) assert.deepEqual([capped.errors.length, capped.truncated, capped.errors[9]!.path], [10, true, "fields[9].label"]);
  const ok = toFieldInputList([createFieldDraft("date", "X", [], 1), createFieldDraft("date", "Y", [], 2)]);
  assert.deepEqual(ok.ok && ok.value.map((f) => f.position), [0, 1]);
});
