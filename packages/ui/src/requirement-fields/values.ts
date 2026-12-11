import { REQUIREMENT_FIELD_BOUNDS as bounds } from "@docrelay/api-types/requirement-field-bounds";

import { trimW, type FieldErrorCode } from "./text.ts";

/*
 * The UI copy of ADR-020 C-1 (numbers decided on the typed string, never on a lossy Number), C-2 (integers), C-3
 * (date-only strings, years 0001-9999, no Date objects or time zones) and C-8 (ordinal uniqueness), plus the editor's
 * display conversions (MIME types as extensions, size in MB of 10^6 bytes). The server is authoritative.
 */
export type ValueResult<T> = { ok: true } & T | { ok: false; code: FieldErrorCode };

const MAX_FRACTION_DIGITS = 6;
const MAX_ENVELOPE_DIGITS = 15;

interface Decimal { negative: boolean; integer: string; fraction: string }

/** Longer typed numbers are never valid (15 significant digits); rejecting them first keeps parsing linear. */
const MAX_TYPED_NUMBER_LENGTH = 64;

const stripLeadingZeros = (digits: string) => {
  let i = 0;
  while (i < digits.length - 1 && digits[i] === "0") i++;
  return digits.slice(i);
};

const stripTrailingZeros = (digits: string) => {
  let end = digits.length;
  while (end > 0 && digits[end - 1] === "0") end--;
  return digits.slice(0, end);
};

/** A plain typed decimal: optional "-", ASCII digits, at most one "." or "," separator with digits on both sides. */
function readDecimal(typed: string): Decimal | null {
  const text = trimW(typed);
  if (text.length > MAX_TYPED_NUMBER_LENGTH) return null;
  const m = /^(-?)([0-9]+)(?:[.,]([0-9]+))?$/.exec(text);
  if (!m) return null;
  const integer = stripLeadingZeros(m[2]!);
  const fraction = stripTrailingZeros(m[3] ?? "");
  const zero = integer === "0" && fraction === "";
  return { negative: m[1] === "-" && !zero, integer, fraction };
}

const canonical = (d: Decimal) => (d.negative ? "-" : "") + d.integer + (d.fraction ? "." + d.fraction : "");

function span(d: Decimal): number {
  const digits = (d.integer === "0" ? "" : d.integer) + d.fraction;
  return digits.replace(/^0+/, "").length;
}

/** C-1: a typed bound (TR comma accepted) as its canonical decimal string, or INVALID_FORMAT outside the envelope. */
export function parseDecimalInput(typed: string): ValueResult<{ canonical: string }> {
  const d = readDecimal(typed);
  if (!d || d.fraction.length > MAX_FRACTION_DIGITS || span(d) > MAX_ENVELOPE_DIGITS) return { ok: false, code: "INVALID_FORMAT" };
  return { ok: true, canonical: canonical(d) };
}

/** Exact comparison of two canonical decimal strings (at most 6 fraction digits). */
export function compareDecimal(a: string, b: string): -1 | 0 | 1 {
  const scaled = (s: string) => {
    const d = readDecimal(s)!;
    const v = BigInt(d.integer + d.fraction.padEnd(MAX_FRACTION_DIGITS, "0"));
    return d.negative ? -v : v;
  };
  const x = scaled(a);
  const y = scaled(b);
  return x < y ? -1 : x > y ? 1 : 0;
}

/** C-1 relations (422 on the server): fraction digits <= scale; integer digits + scale <= 15; min <= max. */
export function checkBounds({ min, max, scale }: { min?: string; max?: string; scale: number }): { member: "min" | "max"; code: FieldErrorCode }[] {
  const fits = (bound: string) => {
    const d = readDecimal(bound)!;
    const integerDigits = d.integer === "0" ? 0 : d.integer.length;
    return d.fraction.length <= scale && integerDigits + scale <= MAX_ENVELOPE_DIGITS;
  };
  const problems: { member: "min" | "max"; code: FieldErrorCode }[] = [];
  if (min !== undefined && !fits(min)) problems.push({ member: "min", code: "OUT_OF_RANGE" });
  if (max !== undefined && (!fits(max) || (min !== undefined && compareDecimal(min, max) > 0))) problems.push({ member: "max", code: "OUT_OF_RANGE" });
  return problems;
}

/** C-2: a typed integer in [min, max]. */
export function parseIntegerInput(typed: string, min: number, max: number): ValueResult<{ value: number }> {
  const text = trimW(typed);
  if (text === "") return { ok: false, code: "REQUIRED" };
  if (text.length > MAX_TYPED_NUMBER_LENGTH && /^-?[0-9]+$/.test(text)) return { ok: false, code: "OUT_OF_RANGE" };
  const d = readDecimal(text);
  if (!d) return { ok: false, code: "INVALID" };
  if (d.fraction !== "") return { ok: false, code: "INVALID" };
  const value = BigInt(canonical(d));
  if (value < BigInt(min) || value > BigInt(max)) return { ok: false, code: "OUT_OF_RANGE" };
  return { ok: true, value: Number(value) };
}

/** Size in MB (10^6 bytes) to an exact byte count within the contract's maxBytes bounds. */
export function bytesFromMegabytes(typed: string): ValueResult<{ value: number }> {
  const d = readDecimal(typed);
  if (!d || d.negative || d.fraction.length > MAX_FRACTION_DIGITS) return { ok: false, code: "INVALID_FORMAT" };
  const bytes = BigInt(d.integer + d.fraction.padEnd(MAX_FRACTION_DIGITS, "0"));
  const { minimum, maximum } = bounds.config.file.maxBytes;
  if (bytes < BigInt(minimum) || bytes > BigInt(maximum)) return { ok: false, code: "OUT_OF_RANGE" };
  return { ok: true, value: Number(bytes) };
}

export function megabytesFromBytes(bytes: number): string {
  const digits = String(bytes).padStart(MAX_FRACTION_DIGITS + 1, "0");
  return canonical(readDecimal(digits.slice(0, -MAX_FRACTION_DIGITS) + "." + digits.slice(-MAX_FRACTION_DIGITS))!);
}

/** C-3: strict YYYY-MM-DD with years 0001-9999 and real calendar dates; decided on the string only. */
export function checkDate(text: string): ValueResult<{ canonical: string }> {
  const m = /^([0-9]{4})-([0-9]{2})-([0-9]{2})$/.exec(text);
  if (!m) return { ok: false, code: "INVALID_FORMAT" };
  const [year, month, day] = [Number(m[1]), Number(m[2]), Number(m[3])];
  const leap = (year % 4 === 0 && year % 100 !== 0) || year % 400 === 0;
  const days = [31, leap ? 29 : 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31][month - 1];
  if (year < 1 || days === undefined || day < 1 || day > days) return { ok: false, code: "INVALID_FORMAT" };
  return { ok: true, canonical: text };
}

/** C-8: index of the first repeated value (the second occurrence) by ordinal comparison, or -1. */
export function firstDuplicate(values: readonly string[]): number {
  const seen = new Set<string>();
  for (let i = 0; i < values.length; i++) {
    if (seen.has(values[i]!)) return i;
    seen.add(values[i]!);
  }
  return -1;
}

const EXTENSIONS: Record<string, string> = {
  "application/pdf": "PDF",
  "image/jpeg": "JPG",
  "image/png": "PNG",
  "application/vnd.openxmlformats-officedocument.wordprocessingml.document": "DOCX",
  "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet": "XLSX",
  "text/csv": "CSV",
};

/** The contract's MIME values in contract order. */
export const ALLOWED_MIME: readonly string[] = bounds.config.file.allowedMime.enum;

export const mimeToExtensions = (mime: readonly string[]) => mime.map((m) => EXTENSIONS[m] ?? m);
export const extensionsToMime = (extensions: readonly string[]) =>
  extensions.map((e) => Object.keys(EXTENSIONS).find((m) => EXTENSIONS[m] === e) ?? e);
