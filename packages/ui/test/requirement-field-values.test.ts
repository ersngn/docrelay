// T01-T02: the UI copy of ADR-020 C-1 (numbers on the typed string, locale decimal input), C-2 (integers), C-3
// (date-only, no year 0000, no Date objects), C-8 (ordinal uniqueness), MIME as extensions and size in MB (10^6).
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { test } from "node:test";

import {
  bytesFromMegabytes, checkBounds, checkDate, compareDecimal, extensionsToMime, firstDuplicate, megabytesFromBytes,
  mimeToExtensions, parseDecimalInput, parseIntegerInput,
} from "../src/requirement-fields/values.ts";

test("TM-18, TM-34: typed decimals become canonical C-1 strings; TR comma accepted", () => {
  const cases: [string, string][] = [
    ["0.1", "0.1"], ["0,000001", "0.000001"], ["999999999.999999", "999999999.999999"], ["-0", "0"], ["1.50", "1.5"],
    ["1,5", "1.5"], ["-12,25", "-12.25"], ["007", "7"], ["100", "100"], [" 3 ", "3"],
  ];
  for (const [typed, canonical] of cases) assert.deepEqual(parseDecimalInput(typed), { ok: true, canonical }, typed);
});

test("TM-19: outside the envelope or not a plain decimal is INVALID_FORMAT, never rounded", () => {
  for (const typed of ["1234567890.123456", "1234567890123456", "1e15", "1e-7", "0.0000001", "1.2.3", "1,2,3", "1 000", "", "-", ".5", "5.", "+1", "abc", "\u0661"]) {
    assert.deepEqual(parseDecimalInput(typed), { ok: false, code: "INVALID_FORMAT" }, typed);
  }
  assert.deepEqual(parseDecimalInput("999999999999999"), { ok: true, canonical: "999999999999999" });
});

test("TM-21: every canonical envelope decimal survives JSON.parse/JSON.stringify unchanged", () => {
  for (const c of ["0.1", "0.000001", "999999999.999999", "999999999999999", "-123456789.123456", "0.3", "1.7", "100000000000000"]) {
    assert.equal(JSON.stringify(JSON.parse(c)), c);
  }
});

test("TM-20, TM-14: bound relations decided on decimal strings", () => {
  assert.deepEqual(checkBounds({ min: "1.25", scale: 1 }), [{ member: "min", code: "OUT_OF_RANGE" }]);
  assert.deepEqual(checkBounds({ min: "1.25", scale: 2 }), []);
  assert.deepEqual(checkBounds({ max: "999999999", scale: 6 }), []);
  assert.deepEqual(checkBounds({ max: "9999999999", scale: 6 }), [{ member: "max", code: "OUT_OF_RANGE" }]);
  assert.deepEqual(checkBounds({ min: "5", max: "-5", scale: 0 }), [{ member: "max", code: "OUT_OF_RANGE" }]);
  assert.deepEqual(checkBounds({ min: "-5", max: "-5", scale: 0 }), []);
  assert.equal(compareDecimal("0.000001", "0"), 1);
  assert.equal(compareDecimal("-12.25", "-12.3"), 1);
  assert.equal(compareDecimal("999999999999998", "999999999999999"), -1);
});

test("C-2, TM-06: integer inputs", () => {
  assert.deepEqual(parseIntegerInput("10", 1, 10), { ok: true, value: 10 });
  assert.deepEqual(parseIntegerInput("11", 1, 10), { ok: false, code: "OUT_OF_RANGE" });
  assert.deepEqual(parseIntegerInput("0", 1, 10), { ok: false, code: "OUT_OF_RANGE" });
  assert.deepEqual(parseIntegerInput("1.5", 1, 10), { ok: false, code: "INVALID" });
  assert.deepEqual(parseIntegerInput("", 1, 10), { ok: false, code: "REQUIRED" });
  assert.deepEqual(parseIntegerInput("99999999999999999999", 0, 5000), { ok: false, code: "OUT_OF_RANGE" });
});

test("size in MB uses 10^6 bytes and stays exact", () => {
  assert.deepEqual(bytesFromMegabytes("25"), { ok: true, value: 25_000_000 });
  assert.deepEqual(bytesFromMegabytes("0,5"), { ok: true, value: 500_000 });
  assert.deepEqual(bytesFromMegabytes("0.000001"), { ok: true, value: 1 });
  assert.deepEqual(bytesFromMegabytes("25.000001"), { ok: false, code: "OUT_OF_RANGE" });
  assert.deepEqual(bytesFromMegabytes("0"), { ok: false, code: "OUT_OF_RANGE" });
  assert.deepEqual(bytesFromMegabytes("0.0000001"), { ok: false, code: "INVALID_FORMAT" });
  assert.equal(megabytesFromBytes(25_000_000), "25");
  assert.equal(megabytesFromBytes(1), "0.000001");
});

test("TM-22: dates are strict YYYY-MM-DD strings, years 0001-9999", () => {
  for (const ok of ["0001-01-01", "9999-12-31", "2024-02-29"]) assert.deepEqual(checkDate(ok), { ok: true, canonical: ok });
  for (const bad of ["2023-02-29", "2026-13-01", "2026-1-1", "2026-01-01T00:00:00Z", "+002026-01-01", "0000-01-01", "2026-04-31", "\uff12\uff10\uff12\uff16-01-01"]) {
    assert.deepEqual(checkDate(bad), { ok: false, code: "INVALID_FORMAT" }, bad);
  }
});

test("TM-23: date handling is independent of the time zone", () => {
  const script = `import("${new URL("../src/requirement-fields/values.ts", import.meta.url).href}").then(m => process.stdout.write(JSON.stringify(["2026-03-29","2026-10-25","2024-02-29","0001-01-01"].map(m.checkDate))))`;
  const outputs = ["America/Los_Angeles", "Europe/Istanbul", "Pacific/Kiritimati", "UTC"].map((tz) =>
    execFileSync(process.execPath, ["--input-type=module", "-e", script], { env: { ...process.env, TZ: tz }, encoding: "utf8" }));
  assert.ok(outputs.every((o) => o === outputs[0]));
  assert.deepEqual(JSON.parse(outputs[0]!).map((r: { canonical: string }) => r.canonical), ["2026-03-29", "2026-10-25", "2024-02-29", "0001-01-01"]);
});

test("C-8: ordinal uniqueness without case folding", () => {
  assert.equal(firstDuplicate(["A", "a"]), -1);
  assert.equal(firstDuplicate(["k\u0131l", "kil"]), -1);
  assert.equal(firstDuplicate(["Evet", "evet"]), -1);
  assert.equal(firstDuplicate(["x", "y", "x"]), 2);
});

test("MIME types are shown and chosen as extensions", () => {
  assert.deepEqual(mimeToExtensions(["application/pdf", "image/jpeg", "image/png"]), ["PDF", "JPG", "PNG"]);
  assert.deepEqual(extensionsToMime(["PNG", "PDF"]), ["image/png", "application/pdf"]);
  assert.deepEqual(mimeToExtensions(["application/vnd.openxmlformats-officedocument.wordprocessingml.document", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "text/csv"]), ["DOCX", "XLSX", "CSV"]);
});

test("very long typed numbers are rejected in linear time (no quadratic regex)", () => {
  const huge = "0." + "0".repeat(200_000) + "1";
  const started = performance.now();
  for (const parse of [() => parseDecimalInput(huge), () => bytesFromMegabytes(huge), () => parseIntegerInput("1".repeat(200_000), 0, 10)]) {
    const r = parse();
    assert.equal(r.ok, false);
  }
  assert.ok(performance.now() - started < 200, "linear-time rejection");
  assert.deepEqual(parseDecimalInput("1" + "0".repeat(14)), { ok: true, canonical: "100000000000000" });
});
