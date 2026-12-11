// T01-T02 (design \u00a710.3): generated fieldKey and option values. Turkish transliteration, fallbacks field_<n> /
// option_<n>, at most 80 code points including a uniqueness suffix, and always valid under the C-6 rules.
import assert from "node:assert/strict";
import { test } from "node:test";

import { generateFieldKey, generateOptionValue, slugify } from "../src/requirement-fields/keys.ts";
import { checkText } from "../src/requirement-fields/text.ts";

test("Turkish letters are transliterated without locale-sensitive case mapping", () => {
  assert.equal(slugify("\u015eirket Unvan\u0131"), "sirket_unvani");
  assert.equal(slugify("\u0130\u015eLEM \u00c7\u0130Z\u0130\u011e\u0130 \u00d6\u011eE \u00dcR\u00dcN"), "islem_cizigi_oge_urun");
  assert.equal(slugify("Vergi Levhas\u0131 (PDF)"), "vergi_levhasi_pdf");
  assert.equal(slugify("Caf\u00e9 na\u00efve"), "cafe_naive");
  assert.equal(slugify("e\u0301"), "e");
});

test("empty or symbol-only labels fall back to field_<n> / option_<n>; a leading digit is prefixed", () => {
  assert.equal(generateFieldKey("", [], 3), "field_3");
  assert.equal(generateFieldKey("\u2600\u2601", [], 1), "field_1");
  assert.equal(generateFieldKey("2024 Bilan\u00e7o", [], 1), "field_2024_bilanco");
  assert.equal(generateOptionValue("  ", [], 2), "option_2");
});

test("keys are unique against existing ones with a numeric suffix", () => {
  assert.equal(generateFieldKey("Ad Soyad", ["ad_soyad"], 2), "ad_soyad_2");
  assert.equal(generateFieldKey("Ad Soyad", ["ad_soyad", "ad_soyad_2"], 3), "ad_soyad_3");
  assert.equal(generateOptionValue("Evet", ["evet"], 2), "evet_2");
});

test("at most 80 code points including the suffix, and always valid", () => {
  const long = "a".repeat(200);
  const first = generateFieldKey(long, [], 1);
  assert.equal(first.length, 80);
  const second = generateFieldKey(long, [first], 2);
  assert.equal(second.length, 80);
  assert.ok(second.endsWith("_2"));
  for (const label of [long, "\u015e\u00fc\u00e7\u00fck", "", "1", "_x_", "\u0130"]) {
    assert.equal(checkText("fieldKey", generateFieldKey(label, [], 7)).ok, true, label);
    assert.equal(checkText("optionValue", generateOptionValue(label, [], 7)).ok, true, label);
  }
});
