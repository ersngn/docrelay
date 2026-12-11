// T01-T02: the UI copy of the ADR-020 C-4/C-6/C-7 text policy (MA-1 option A). Mirrors the backend rows TM-11, TM-12,
// TM-13, TM-48, TM-49, TM-50, TM-51, TM-72, TM-73, TM-74, TM-80, TM-83, TM-88. Code points, never UTF-16 units.
import assert from "node:assert/strict";
import { test } from "node:test";

import { checkText, codePoints, isW, trimW } from "../src/requirement-fields/text.ts";

const r = (n: number, s: string) => s.repeat(n);
const E = String.fromCodePoint(0x1f600);
const HIGH = String.fromCharCode(0xd800);
const LOW = String.fromCharCode(0xdc00);

test("W is exactly the explicit ADR-020 White_Space list", () => {
  const w = [0x09, 0x0a, 0x0b, 0x0c, 0x0d, 0x20, 0x85, 0xa0, 0x1680, ...Array.from({ length: 11 }, (_, i) => 0x2000 + i), 0x2028, 0x2029, 0x202f, 0x205f, 0x3000];
  for (let c = 0; c <= 0x3000; c++) assert.equal(isW(c), w.includes(c), `U+${c.toString(16)}`);
  assert.equal(isW(0xfeff), false);
  assert.equal(isW(0x200b), false);
  assert.equal(trimW(" \u00a0a b\u3000\u0085"), "a b");
  assert.equal(trimW("\ufeffa\ufeff"), "\ufeffa\ufeff");
});

test("code points count supplementary characters once", () => {
  assert.equal(codePoints(r(160, E)), 160);
  assert.equal(r(160, E).length, 320);
});

test("TM-50: label received and canonical limits", () => {
  assert.deepEqual(checkText("label", r(160, "a")), { ok: true, canonical: r(160, "a") });
  assert.deepEqual(checkText("label", r(160, "a") + " "), { ok: false, code: "TOO_LONG" });
  assert.deepEqual(checkText("label", r(158, "a") + "  "), { ok: true, canonical: r(158, "a") });
  assert.deepEqual(checkText("label", r(161, "a")), { ok: false, code: "TOO_LONG" });
  assert.deepEqual(checkText("label", r(160, E)), { ok: true, canonical: r(160, E) });
  assert.deepEqual(checkText("label", r(161, E)), { ok: false, code: "TOO_LONG" });
});

test("TM-72, TM-51: help text line endings counted before and after normalization", () => {
  assert.deepEqual(checkText("helpText", r(1000, "a") + "\r\n" + r(998, "a")), { ok: true, canonical: r(1000, "a") + "\n" + r(998, "a") });
  assert.deepEqual(checkText("helpText", r(1000, "a") + "\r\n" + r(999, "a")), { ok: false, code: "TOO_LONG" });
  assert.deepEqual(checkText("helpText", "a\r\nb\rc\nd\te"), { ok: true, canonical: "a\nb\nc\nd\te" });
  assert.deepEqual(checkText("helpText", "a\u0001b"), { ok: false, code: "INVALID" });
  assert.deepEqual(checkText("helpText", "   "), { ok: true, canonical: "" });
  assert.deepEqual(checkText("helpText", "\u3000"), { ok: true, canonical: "" });
});

test("TM-73, TM-83: NFC expansion and the step-5 order", () => {
  assert.deepEqual(checkText("label", r(160, "\u0958")), { ok: false, code: "TOO_LONG" });
  assert.deepEqual(checkText("optionLabel", r(160, "\ufb2c")), { ok: false, code: "TOO_LONG" });
  assert.deepEqual(checkText("label", r(159, "\u0958") + "\u0001"), { ok: false, code: "TOO_LONG" });
  assert.equal(checkText("label", r(80, "\u0958")).ok, true);
});

test("TM-74, TM-49, TM-11: required, controls and edge whitespace in order", () => {
  assert.deepEqual(checkText("label", "\u0085"), { ok: false, code: "REQUIRED" });
  assert.deepEqual(checkText("label", "\u3000 \t"), { ok: false, code: "REQUIRED" });
  assert.deepEqual(checkText("label", ""), { ok: false, code: "REQUIRED" });
  assert.deepEqual(checkText("label", "a\u0085b"), { ok: false, code: "INVALID" });
  assert.deepEqual(checkText("label", "a\u2028b"), { ok: false, code: "INVALID" });
  assert.deepEqual(checkText("optionValue", " \t"), { ok: false, code: "REQUIRED" });
  assert.deepEqual(checkText("optionValue", " a"), { ok: false, code: "INVALID_FORMAT" });
  assert.deepEqual(checkText("optionValue", "a\u00a0"), { ok: false, code: "INVALID_FORMAT" });
  assert.deepEqual(checkText("optionValue", "a\u0001"), { ok: false, code: "INVALID" });
  assert.deepEqual(checkText("label", "\u00a0 Label\u3000"), { ok: true, canonical: "Label" });
});

test("TM-12, TM-80: NUL and unpaired surrogates", () => {
  assert.deepEqual(checkText("label", "a\u0000"), { ok: false, code: "INVALID" });
  assert.deepEqual(checkText("fieldKey", "a\u0000"), { ok: false, code: "INVALID" });
  assert.deepEqual(checkText("label", r(160, "a") + "\u0000"), { ok: false, code: "INVALID" });
  assert.deepEqual(checkText("label", "a" + HIGH), { ok: false, code: "INVALID_FORMAT" });
  assert.deepEqual(checkText("helpText", LOW + "x"), { ok: false, code: "INVALID_FORMAT" });
  assert.deepEqual(checkText("optionValue", HIGH), { ok: false, code: "INVALID_FORMAT" });
  assert.deepEqual(checkText("label", "a\u0000" + HIGH), { ok: false, code: "INVALID_FORMAT" }); // the server decodes before the NUL check
});

test("TM-13: labels and help text NFC; option values and keys unchanged", () => {
  assert.deepEqual(checkText("helpText", "e\u0301"), { ok: true, canonical: "\u00e9" });
  assert.deepEqual(checkText("optionLabel", "e\u0301"), { ok: true, canonical: "\u00e9" });
  assert.deepEqual(checkText("optionValue", "e\u0301"), { ok: true, canonical: "e\u0301" });
});

test("TM-48: format characters are accepted", () => {
  assert.deepEqual(checkText("label", "\ufeff"), { ok: true, canonical: "\ufeff" });
  assert.deepEqual(checkText("label", "\u200b"), { ok: true, canonical: "\u200b" });
});

test("TM-88, TM-06: fieldKey full-string pattern and limits", () => {
  for (const bad of ["abc\n", "Abc", "1a", "a-b", "\u015f"]) assert.deepEqual(checkText("fieldKey", bad), { ok: false, code: "INVALID_FORMAT" });
  assert.deepEqual(checkText("fieldKey", "a_1"), { ok: true, canonical: "a_1" });
  assert.deepEqual(checkText("fieldKey", ""), { ok: false, code: "REQUIRED" });
  assert.deepEqual(checkText("fieldKey", r(80, "a")), { ok: true, canonical: r(80, "a") });
  assert.deepEqual(checkText("fieldKey", r(81, "a")), { ok: false, code: "TOO_LONG" });
  assert.deepEqual(checkText("optionValue", r(81, "v")), { ok: false, code: "TOO_LONG" });
  assert.deepEqual(checkText("helpText", r(2001, "a")), { ok: false, code: "TOO_LONG" });
});

test("TM-48 (UI half): a Unicode corpus the server accepts is never rejected by the UI", () => {
  const corpus = [
    "\u0627\u0644\u0639\u0631\u0628\u064a\u0629", "\u05e2\u05d1\u05e8\u05d9\u05ea", "\u4e2d\u6587\u6587\u672c", "\u0928\u092e\u0938\u094d\u0924\u0947",
    "\u0e20\u0e32\u0e29\u0e32\u0e44\u0e17\u0e22", "\ud83d\udc68\u200d\ud83d\udc69\u200d\ud83d\udc67", "\ud83c\uddf9\ud83c\uddf7", "a\u200db", "\u202eabc\u202c",
    "\u0130stanbul \u015ei\u015fli", "e\u0301\u0301", "\ufeff", "\u200b", "\u00a0x\u00a0", "\u{1d400}\u{1d401}", "\u{20000}",
  ];
  for (const text of corpus) {
    for (const member of ["label", "optionLabel", "helpText"] as const) assert.equal(checkText(member, text).ok, true, `${member} ${JSON.stringify(text)}`);
  }
});
