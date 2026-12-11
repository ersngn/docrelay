import { REQUIREMENT_FIELD_BOUNDS as bounds } from "@docrelay/api-types/requirement-field-bounds";

/*
 * The UI copy of the ADR-020 text policy (C-4, C-6, C-7; MA-1 option A). The server (T01 RequirementFieldCodec) is
 * authoritative; this copy exists so the editor reports the same first failure early and never rejects what the
 * server accepts. Lengths are Unicode code points, never UTF-16 units. No platform trim: the explicit W set.
 */
export type TextMember = "fieldKey" | "label" | "helpText" | "optionLabel" | "optionValue";
export type FieldErrorCode = "REQUIRED" | "TOO_LONG" | "TOO_SHORT" | "OUT_OF_RANGE" | "INVALID_FORMAT" | "INVALID";
export type TextResult = { ok: true; canonical: string } | { ok: false; code: FieldErrorCode };

const LIMITS: Record<TextMember, { min: number; max: number }> = {
  fieldKey: { min: bounds.field.fieldKey.minLength, max: bounds.field.fieldKey.maxLength },
  label: { min: bounds.field.label.minLength, max: bounds.field.label.maxLength },
  helpText: { min: bounds.field.helpText.minLength, max: bounds.field.helpText.maxLength },
  optionLabel: { min: bounds.config.single_choice.label.minLength, max: bounds.config.single_choice.label.maxLength },
  optionValue: { min: bounds.config.single_choice.value.minLength, max: bounds.config.single_choice.value.maxLength },
};

/** The explicit Unicode White_Space set W of ADR-020 C-6. */
export function isW(c: number): boolean {
  return (c >= 0x09 && c <= 0x0d) || c === 0x20 || c === 0x85 || c === 0xa0 || c === 0x1680 || (c >= 0x2000 && c <= 0x200a)
    || c === 0x2028 || c === 0x2029 || c === 0x202f || c === 0x205f || c === 0x3000;
}

const isControl = (c: number) => c <= 0x1f || (c >= 0x7f && c <= 0x9f);

export function codePoints(text: string): number {
  return Array.from(text).length;
}

export function trimW(text: string): string {
  const cps = Array.from(text);
  let start = 0;
  let end = cps.length;
  while (start < end && isW(cps[start]!.codePointAt(0)!)) start++;
  while (end > start && isW(cps[end - 1]!.codePointAt(0)!)) end--;
  return cps.slice(start, end).join("");
}

function hasUnpairedSurrogate(text: string): boolean {
  for (let i = 0; i < text.length; i++) {
    const c = text.charCodeAt(i);
    if (c >= 0xdc00 && c <= 0xdfff) return true;
    if (c >= 0xd800 && c <= 0xdbff) {
      const next = text.charCodeAt(i + 1);
      if (!(next >= 0xdc00 && next <= 0xdfff)) return true;
      i++;
    }
  }
  return false;
}

const some = (text: string, predicate: (c: number) => boolean) => Array.from(text).some((ch) => predicate(ch.codePointAt(0)!));

/** `^[a-z][a-z0-9_]*$` as a full-string match (no trailing-LF tolerance). */
export function isFieldKey(text: string): boolean {
  if (text.length === 0 || !(text[0]! >= "a" && text[0]! <= "z")) return false;
  for (const ch of text) if (!((ch >= "a" && ch <= "z") || (ch >= "0" && ch <= "9") || ch === "_")) return false;
  return true;
}

/** ADR-020 C-6 steps 2–5 for one received string; the first failure, or the canonical text. */
export function checkText(member: TextMember, received: string): TextResult {
  const { min, max } = LIMITS[member];
  // Steps 1–2: an unpaired surrogate fails decoding on the server (INVALID_FORMAT) before the NUL check (INVALID).
  if (hasUnpairedSurrogate(received)) return { ok: false, code: "INVALID_FORMAT" };
  if (received.includes("\u0000")) return { ok: false, code: "INVALID" };
  // Step 3: received length.
  const receivedLength = codePoints(received);
  if (receivedLength === 0 && min >= 1) return { ok: false, code: "REQUIRED" };
  if (receivedLength > max) return { ok: false, code: "TOO_LONG" };
  // Step 4: the member's permitted normalization only.
  const text =
    member === "helpText" ? trimW(received.replace(/\r\n/g, "\n").replace(/\r/g, "\n")).normalize("NFC")
      : member === "label" || member === "optionLabel" ? trimW(received).normalize("NFC")
        : received;
  // Step 5: canonical length, then required (minimum 1 only), then member rules.
  if (codePoints(text) > max) return { ok: false, code: "TOO_LONG" };
  if (min >= 1 && (text.length === 0 || !some(text, (c) => !isW(c)))) return { ok: false, code: "REQUIRED" };
  switch (member) {
    case "fieldKey":
      if (!isFieldKey(text)) return { ok: false, code: "INVALID_FORMAT" };
      break;
    case "optionValue": {
      const cps = Array.from(text);
      if (isW(cps[0]!.codePointAt(0)!) || isW(cps[cps.length - 1]!.codePointAt(0)!)) return { ok: false, code: "INVALID_FORMAT" };
      if (some(text, isControl)) return { ok: false, code: "INVALID" };
      break;
    }
    case "label":
    case "optionLabel":
      if (some(text, (c) => isControl(c) || c === 0x2028 || c === 0x2029)) return { ok: false, code: "INVALID" };
      break;
    case "helpText":
      if (some(text, (c) => isControl(c) && c !== 0x0a && c !== 0x09)) return { ok: false, code: "INVALID" };
      break;
  }

  return { ok: true, canonical: text };
}
