import type { components } from "@docrelay/api-types";
import { REQUIREMENT_FIELD_BOUNDS as bounds } from "@docrelay/api-types/requirement-field-bounds";

import { generateFieldKey, generateOptionValue } from "./keys.ts";
import { checkText, trimW, type FieldErrorCode, type TextMember } from "./text.ts";
import {
  ALLOWED_MIME, bytesFromMegabytes, checkBounds, checkDate, firstDuplicate, megabytesFromBytes, parseDecimalInput,
  parseIntegerInput,
} from "./values.ts";

/*
 * The FieldConfigEditor draft model (T01-T02). The draft keeps what the user typed (strings); `toFieldInput` applies the
 * UI copy of the ADR-020 rules and produces the generated FieldInput contract, or problems on the server's paths
 * (relative to the field), 400-class value problems first and 422-class relations only without them (C-5). The server
 * stays authoritative.
 */
export type FieldInput = components["schemas"]["FieldInput"];
export type RequirementType = components["schemas"]["RequirementType"];

export interface ChoiceOptionDraft { value: string; label: string }

export type ConfigDraft =
  | { type: "file"; maxFiles: string; maxMegabytes: string; allowedMime: string[] }
  | { type: "short_text" | "long_text"; minLength: string; maxLength: string }
  | { type: "number"; min: string; max: string; scale: string }
  | { type: "date"; min: string; max: string }
  | { type: "single_choice"; options: ChoiceOptionDraft[] };

export interface FieldDraft {
  type: RequirementType;
  fieldKey: string;
  label: string;
  /** Absent means the optional member is omitted; "" is an explicitly empty help text (both round-trip unchanged). */
  helpText?: string;
  isRequired: boolean;
  config: ConfigDraft;
}

/**
 * A native <input type="date"> reports "" both when empty and when the typed date is incomplete or invalid
 * (validity.badInput). The editor stores this marker for the latter so the bound is reported, never silently dropped.
 */
export const INVALID_DATE_INPUT = "invalid-date";

export function dateInputValue(input: { value: string; validity: { badInput: boolean } }): string {
  return input.validity.badInput ? INVALID_DATE_INPUT : input.value;
}

export interface FieldProblem { path: string; code: FieldErrorCode; class: 400 | 422 }
export type FieldInputResult = { ok: true; value: FieldInput } | { ok: false; errors: FieldProblem[] };

export function defaultConfig(type: RequirementType): ConfigDraft {
  switch (type) {
    case "file":
      return { type, maxFiles: "1", maxMegabytes: megabytesFromBytes(bounds.config.file.maxBytes.maximum), allowedMime: [ALLOWED_MIME[0]!] };
    case "short_text":
      return { type, minLength: "0", maxLength: String(bounds.config.short_text.maxLength.maximum) };
    case "long_text":
      return { type, minLength: "0", maxLength: String(bounds.config.long_text.maxLength.maximum) };
    case "number":
      return { type, min: "", max: "", scale: "0" };
    case "date":
      return { type, min: "", max: "" };
    case "single_choice":
      return { type, options: [] };
    default: {
      const exhaustive: never = type;
      throw new Error(`Unknown requirement type ${String(exhaustive)}`);
    }
  }
}

/** A new field; its fieldKey is generated once from the label (n is the 1-based field number for the fallback). */
export function createFieldDraft(type: RequirementType, label: string, existingKeys: readonly string[], n: number): FieldDraft {
  return { type, fieldKey: generateFieldKey(label, existingKeys, n), label, isRequired: true, config: defaultConfig(type) };
}

/**
 * Label, help text and required edits; the fieldKey is never derived again. Help text as typed in the editor: an empty
 * box omits the optional member (clearing removes it); any other text, including whitespace only, is kept and
 * canonicalized by `toFieldInput` (whitespace-only becomes "").
 */
export const setField = (draft: FieldDraft, patch: Partial<Pick<FieldDraft, "label" | "helpText" | "isRequired">>): FieldDraft => {
  const next = { ...draft, ...patch };
  if ("helpText" in patch && (patch.helpText === undefined || patch.helpText === "")) delete next.helpText;
  return next;
};

export const changeType = (draft: FieldDraft, type: RequirementType): FieldDraft =>
  draft.type === type ? draft : { ...draft, type, config: defaultConfig(type) };

const options = (draft: FieldDraft) => (draft.config.type === "single_choice" ? draft.config.options : []);
const withOptions = (draft: FieldDraft, next: ChoiceOptionDraft[]): FieldDraft => ({ ...draft, config: { type: "single_choice", options: next } });

export const addOption = (draft: FieldDraft, label: string): FieldDraft => {
  const current = options(draft);
  return withOptions(draft, [...current, { value: generateOptionValue(label, current.map((o) => o.value), current.length + 1), label }]);
};

/** Renames an option; its value (the stable option identity) never changes. */
export const setOptionLabel = (draft: FieldDraft, index: number, label: string): FieldDraft =>
  withOptions(draft, options(draft).map((o, i) => (i === index ? { ...o, label } : o)));

export const removeOption = (draft: FieldDraft, index: number): FieldDraft => withOptions(draft, options(draft).filter((_, i) => i !== index));

/** Moves an option one place up (-1) or down (+1); a move past either end leaves the list unchanged. */
export const moveOption = (draft: FieldDraft, index: number, direction: -1 | 1): FieldDraft => {
  const next = [...options(draft)];
  const target = index + direction;
  if (index < 0 || index >= next.length || target < 0 || target >= next.length) return draft;
  [next[index], next[target]] = [next[target]!, next[index]!];
  return withOptions(draft, next);
};

/** Adds or removes a MIME type; additions keep the contract order. */
export const toggleMime = (draft: FieldDraft, mime: string): FieldDraft => {
  if (draft.config.type !== "file") return draft;
  const selected = draft.config.allowedMime.includes(mime)
    ? draft.config.allowedMime.filter((m) => m !== mime)
    : ALLOWED_MIME.filter((m) => m === mime || (draft.config.type === "file" && draft.config.allowedMime.includes(m)));
  return { ...draft, config: { ...draft.config, allowedMime: selected } };
};

/** An existing field (for example from a template version) as an editable draft. */
export function fromFieldInput(input: FieldInput): FieldDraft {
  const base = { type: input.type, fieldKey: input.fieldKey, label: input.label, ...(input.helpText !== undefined ? { helpText: input.helpText } : {}), isRequired: input.isRequired };
  const c = input.config as Record<string, unknown>;
  const str = (v: unknown) => (v === undefined ? "" : String(v));
  switch (input.type) {
    case "file":
      return { ...base, config: { type: "file", maxFiles: str(c.maxFiles), maxMegabytes: megabytesFromBytes(c.maxBytes as number), allowedMime: [...(c.allowedMime as string[])] } };
    case "short_text":
    case "long_text":
      return { ...base, config: { type: input.type, minLength: str(c.minLength), maxLength: str(c.maxLength) } };
    case "number":
      return { ...base, config: { type: "number", min: str(c.min), max: str(c.max), scale: str(c.scale) } };
    case "date":
      return { ...base, config: { type: "date", min: str(c.min), max: str(c.max) } };
    case "single_choice":
      return { ...base, config: { type: "single_choice", options: (c.options as ChoiceOptionDraft[]).map((o) => ({ ...o })) } };
    default: {
      const exhaustive: never = input;
      throw new Error(`Unknown requirement type ${String(exhaustive)}`);
    }
  }
}

/** The draft as a FieldInput at `position`, or every first problem per member (paths relative to the field). */
export function toFieldInput(draft: FieldDraft, position: number): FieldInputResult {
  const errors: FieldProblem[] = [];
  const text = (member: TextMember, path: string, value: string) => {
    const r = checkText(member, value);
    if (!r.ok) errors.push({ path, code: r.code, class: 400 });
    return r.ok ? r.canonical : undefined;
  };
  const integer = (path: string, value: string, range: { minimum: number; maximum: number }) => {
    const r = parseIntegerInput(value, range.minimum, range.maximum);
    if (!r.ok) errors.push({ path, code: r.code, class: 400 });
    return r.ok ? r.value : undefined;
  };

  const fieldKey = text("fieldKey", "fieldKey", draft.fieldKey);
  const label = text("label", "label", draft.label);
  const helpText = draft.helpText === undefined ? undefined : text("helpText", "helpText", draft.helpText);
  // The caller owns positions; each must still satisfy the contract (C-2: non-integral INVALID, otherwise OUT_OF_RANGE).
  const { minimum: minPosition, maximum: maxPosition } = bounds.field.position;
  if (!Number.isInteger(position)) errors.push({ path: "position", code: "INVALID", class: 400 });
  else if (position < minPosition || position > maxPosition) errors.push({ path: "position", code: "OUT_OF_RANGE", class: 400 });
  const relations: FieldProblem[] = [];
  let config: Record<string, unknown> | undefined;
  const c = draft.config;

  switch (c.type) {
    case "file": {
      const maxFiles = integer("config.maxFiles", c.maxFiles, bounds.config.file.maxFiles);
      const bytes = bytesFromMegabytes(c.maxMegabytes);
      if (!bytes.ok) errors.push({ path: "config.maxBytes", code: bytes.code, class: 400 });
      const { minItems, maxItems } = bounds.config.file.allowedMime;
      if (c.allowedMime.length < minItems || c.allowedMime.length > maxItems) errors.push({ path: "config.allowedMime", code: "OUT_OF_RANGE", class: 400 });
      else c.allowedMime.forEach((m, i) => { if (!ALLOWED_MIME.includes(m)) errors.push({ path: `config.allowedMime[${i}]`, code: "INVALID", class: 400 }); });
      const duplicate = firstDuplicate(c.allowedMime);
      if (duplicate >= 0) relations.push({ path: `config.allowedMime[${duplicate}]`, code: "INVALID", class: 422 });
      config = { schemaVersion: 1, maxFiles, maxBytes: bytes.ok ? bytes.value : undefined, allowedMime: [...c.allowedMime] };
      break;
    }
    case "short_text":
    case "long_text": {
      const b = bounds.config[c.type];
      const minLength = integer("config.minLength", c.minLength, b.minLength);
      const maxLength = integer("config.maxLength", c.maxLength, b.maxLength);
      if (minLength !== undefined && maxLength !== undefined && minLength > maxLength) relations.push({ path: "config.maxLength", code: "OUT_OF_RANGE", class: 422 });
      config = { schemaVersion: 1, minLength, maxLength };
      break;
    }
    case "number": {
      const bound = (path: string, value: string) => {
        if (trimW(value) === "") return undefined;
        const r = parseDecimalInput(value);
        if (!r.ok) errors.push({ path, code: r.code, class: 400 });
        return r.ok ? r.canonical : null;
      };
      const min = bound("config.min", c.min);
      const max = bound("config.max", c.max);
      const scale = integer("config.scale", c.scale, bounds.config.number.scale);
      if (min !== null && max !== null && scale !== undefined) {
        for (const p of checkBounds({ min, max, scale })) relations.push({ path: `config.${p.member}`, code: p.code, class: 422 });
      }
      config = { schemaVersion: 1, ...(min ? { min: Number(min) } : {}), ...(max ? { max: Number(max) } : {}), scale };
      break;
    }
    case "date": {
      const bound = (path: string, value: string) => {
        if (value === "") return undefined;
        const r = checkDate(value);
        if (!r.ok) errors.push({ path, code: r.code, class: 400 });
        return r.ok ? r.canonical : null;
      };
      const min = bound("config.min", c.min);
      const max = bound("config.max", c.max);
      if (min && max && min > max) relations.push({ path: "config.max", code: "OUT_OF_RANGE", class: 422 });
      config = { schemaVersion: 1, ...(min ? { min } : {}), ...(max ? { max } : {}) };
      break;
    }
    case "single_choice": {
      const { minItems, maxItems } = bounds.config.single_choice.options;
      const opts: { value?: string; label?: string }[] = [];
      if (c.options.length < minItems || c.options.length > maxItems) errors.push({ path: "config.options", code: "OUT_OF_RANGE", class: 400 });
      else c.options.forEach((o, i) => opts.push({ value: text("optionValue", `config.options[${i}].value`, o.value), label: text("optionLabel", `config.options[${i}].label`, o.label) }));
      const values = new Set<string>();
      const labels = new Set<string>();
      opts.forEach((o, i) => {
        if (o.value !== undefined && values.has(o.value)) relations.push({ path: `config.options[${i}].value`, code: "INVALID", class: 422 });
        if (o.label !== undefined && labels.has(o.label)) relations.push({ path: `config.options[${i}].label`, code: "INVALID", class: 422 });
        if (o.value !== undefined) values.add(o.value);
        if (o.label !== undefined) labels.add(o.label);
      });
      config = { schemaVersion: 1, options: opts };
      break;
    }
    default: {
      const exhaustive: never = c;
      throw new Error(`Unknown config ${String(exhaustive)}`);
    }
  }

  if (errors.length > 0) return { ok: false, errors };
  if (relations.length > 0) return { ok: false, errors: relations };
  const value = {
    fieldKey: fieldKey!, label: label!, ...(helpText !== undefined ? { helpText } : {}), isRequired: draft.isRequired, position, type: draft.type, config,
  } as FieldInput;
  return { ok: true, value };
}

export const MAX_LISTED_PROBLEMS = 10;

export type FieldListResult =
  | { ok: true; value: FieldInput[] }
  | { ok: false; status: 400 | 422; truncated: boolean; errors: FieldProblem[] };

/**
 * A list of drafts as FieldInput values (positions are the list index unless given). C-5 across the whole list: any
 * 400-class problem suppresses every 422-class one; at most 10 problems, in field order (paths `fields[i].…`). List
 * rules owned by consumers (unique fieldKey, contiguous positions; O-T02-2) are not applied here.
 */
export function toFieldInputList(drafts: readonly FieldDraft[], positions?: readonly number[]): FieldListResult {
  if (drafts.length > bounds.fieldsMaxItems) return { ok: false, status: 400, truncated: false, errors: [{ path: "fields", code: "OUT_OF_RANGE", class: 400 }] };
  const results = drafts.map((d, i) => toFieldInput(d, positions?.[i] ?? i));
  if (results.every((r) => r.ok)) return { ok: true, value: results.map((r) => (r as { ok: true; value: FieldInput }).value) };
  // As the server codec: the 400 stage over the whole list first, the 422 stage only without any 400 problem; within a
  // stage whole fields are collected and collection stops at a field boundary once 10 problems exist.
  const status = results.some((r) => !r.ok && r.errors.some((e) => e.class === 400)) ? 400 : 422;
  const listed: FieldProblem[] = [];
  let next = 0;
  for (; next < results.length && listed.length < MAX_LISTED_PROBLEMS; next++) {
    const r = results[next]!;
    if (!r.ok && r.errors[0]!.class === status) listed.push(...r.errors.map((e) => ({ ...e, path: `fields[${next}].${e.path}` })));
  }
  return { ok: false, status, truncated: next < results.length || listed.length > MAX_LISTED_PROBLEMS, errors: listed.slice(0, MAX_LISTED_PROBLEMS) };
}
