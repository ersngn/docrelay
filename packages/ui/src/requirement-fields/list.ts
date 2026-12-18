import { REQUIREMENT_FIELD_BOUNDS as bounds } from "@docrelay/api-types/requirement-field-bounds";

import { createFieldDraft, toFieldInputList, type FieldDraft, type FieldInput, type FieldProblem, type RequirementType } from "./draft.ts";
import type { FieldErrorCode } from "./text.ts";

/*
 * Requirement list editing (T02-T02; T02 design §6.6 and §13, owner decision D3). Pure functions over an ordered list of
 * FieldDraft values, so the rules are unit-tested and shared by every list editor (the BUS-12 template builder now, the
 * BUS-03 collection builder later):
 *  - the list order is the position: positions are always the array index, so they stay exactly 0 … n−1;
 *  - a fieldKey is the stable identity of a requirement; moving never changes it, and a duplicate gets a NEW key
 *    generated from its label (never a copy of the original's);
 *  - the UI copy of the list rules (unique fieldKey: 422 INVALID at the later occurrence) runs only when every field is
 *    valid on its own, as on the server; the server stays authoritative.
 */
export const MAX_FIELDS = bounds.fieldsMaxItems;

export type ListResult = { ok: true; value: FieldInput[] } | { ok: false; status: 400 | 422; truncated: boolean; errors: FieldProblem[] };

/** The list with the item at `from` moved to `to` (both clamped to the list); the same list when nothing moves. */
export function moveField<T>(items: readonly T[], from: number, to: number): T[] {
  const last = items.length - 1;
  const target = Math.max(0, Math.min(last, to));
  if (from < 0 || from > last || target === from) return [...items];
  const next = [...items];
  const [moved] = next.splice(from, 1);
  next.splice(target, 0, moved!);
  return next;
}

/** A new field appended to the list, its key generated once from its label and unique in the list. */
export function addField(fields: readonly FieldDraft[], type: RequirementType, label: string): FieldDraft[] {
  if (fields.length >= MAX_FIELDS) return [...fields];
  return [...fields, createFieldDraft(type, label, fields.map((f) => f.fieldKey), fields.length + 1)];
}

/** A copy of the field at `index`, inserted after it with a new key; null when the list is full or the index is wrong. */
export function duplicateField(fields: readonly FieldDraft[], index: number): FieldDraft[] | null {
  const source = fields[index];
  if (source === undefined || fields.length >= MAX_FIELDS) return null;
  const key = createFieldDraft(source.type, source.label, fields.map((f) => f.fieldKey), fields.length + 1).fieldKey;
  const copy: FieldDraft = structuredClone({ ...source, fieldKey: key });
  return [...fields.slice(0, index + 1), copy, ...fields.slice(index + 1)];
}

export function removeField(fields: readonly FieldDraft[], index: number): FieldDraft[] {
  return fields.filter((_, i) => i !== index);
}

/**
 * The list as the request's `fields`, or its problems on the server's paths: first the per-field rules over the whole
 * list (`toFieldInputList`, at most 10 problems), then, only without any, the unique-key rule.
 */
export function toFieldList(fields: readonly FieldDraft[]): ListResult {
  const converted = toFieldInputList(fields);
  if (!converted.ok) return converted;
  const seen = new Set<string>();
  const errors: FieldProblem[] = [];
  converted.value.forEach((field, i) => {
    if (seen.has(field.fieldKey)) errors.push({ path: `fields[${i}].fieldKey`, code: "INVALID", class: 422 });
    seen.add(field.fieldKey);
  });
  return errors.length === 0 ? converted : { ok: false, status: 422, truncated: false, errors: errors.slice(0, 10) };
}

export interface ListProblems {
  /** Problems per field index, paths relative to the field (as FieldConfigEditor takes them). */
  byField: Map<number, { path: string; code: FieldErrorCode }[]>;
  /** Problems of the list itself (`fields`) or of a field index outside the list. */
  list: { path: string; code: FieldErrorCode }[];
  /** Problems on other members of the request (for example `name`, `description`). */
  other: { path: string; code: FieldErrorCode }[];
}

const FIELD_PATH = /^fields\[(\d{1,3})\](?:\.(.+))?$/;
const CODES: ReadonlySet<string> = new Set(["REQUIRED", "TOO_LONG", "TOO_SHORT", "OUT_OF_RANGE", "INVALID_FORMAT", "INVALID"]);

/**
 * Server (or local) problems grouped for display. `fields[i].x` belongs to the card at array index i of the list that
 * was submitted (the caller passes the count of that list); an unknown code is shown as INVALID.
 */
export function groupProblems(problems: readonly { path: string; code: string }[], submittedCount: number): ListProblems {
  const result: ListProblems = { byField: new Map(), list: [], other: [] };
  for (const problem of problems) {
    const code = (CODES.has(problem.code) ? problem.code : "INVALID") as FieldErrorCode;
    const match = FIELD_PATH.exec(problem.path);
    if (match === null) {
      (problem.path === "fields" ? result.list : result.other).push({ path: problem.path, code });
      continue;
    }
    const index = Number(match[1]);
    if (index >= submittedCount) {
      result.list.push({ path: problem.path, code });
      continue;
    }
    const entry = result.byField.get(index) ?? [];
    entry.push({ path: match[2] ?? "", code });
    result.byField.set(index, entry);
  }
  return result;
}
