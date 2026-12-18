import { fromFieldInput, type FieldDraft } from "@docrelay/ui/requirement-field-draft";
import { groupProblems, toFieldList, type ListProblems } from "@docrelay/ui/requirement-field-list";

import type { Locale } from "../i18n/locales.ts";
import type { OperationKeys } from "../contacts/operationKeys.ts";
import { isAmbiguous, type FieldInput, type Loaded, type MetadataChange, type TemplateApi, type TemplateFailure, type TemplateResult, type TemplateVersionView, type TemplateView } from "./templateApi.ts";

/*
 * BUS-12 builder rules (T02-T02; T02 design §6.6, §6.7, §13). Pure apart from the API calls passed in, so they are
 * unit-tested:
 *  - a new template is ONE createTemplate request carrying its name, description and initial fields, with an
 *    Idempotency-Key bound to that exact body (the same key only for a retry of the same body after an ambiguous outcome);
 *  - an existing template saves the fields first (replaceTemplateFields, draft ETag, the whole list), then the metadata if
 *    it changed (updateTemplateMetadata, template ETag). A field failure sends no metadata; a metadata failure after saved
 *    fields is reported exactly as such ("partial"), keeping the unsaved details;
 *  - each ETag comes only from the server's answer for that resource; a metadata update does not change the draft tag
 *    and a field replacement does not change the template tag (§6.7);
 *  - the UI rules are a copy; the server stays authoritative.
 */
export const NAME_MAX = 160;
export const DESCRIPTION_MAX = 2000;

export interface Details {
  name: string;
  /** "" means no description. */
  description: string;
}

export interface Saved {
  details: Details;
  /** The saved fields as editor drafts, in position order. */
  drafts: FieldDraft[];
}

export type DetailMember = "name" | "description";
export type DetailProblems = Partial<Record<DetailMember, string>>;

const codePoints = (text: string) => Array.from(text).length;

export function draftsFrom(fields: readonly FieldInput[]): FieldDraft[] {
  return [...fields].sort((a, b) => a.position - b.position).map(fromFieldInput);
}

export function savedFrom(template: TemplateView, draft: TemplateVersionView): Saved {
  return { details: { name: template.name, description: template.description ?? "" }, drafts: draftsFrom(draft.fields) };
}

export function detailProblems(details: Details): DetailProblems {
  const problems: DetailProblems = {};
  if (details.name.trim() === "") problems.name = "REQUIRED";
  else if (codePoints(details.name) > NAME_MAX) problems.name = "TOO_LONG";
  if (codePoints(details.description) > DESCRIPTION_MAX) problems.description = "TOO_LONG";
  return problems;
}

const same = (a: unknown, b: unknown) => JSON.stringify(a) === JSON.stringify(b);

export function isDirty(details: Details, drafts: readonly FieldDraft[], saved: Saved): boolean {
  return details.name !== saved.details.name || details.description !== saved.details.description || !same(drafts, saved.drafts);
}

export type FieldProblemList = ListProblems["list"];

export interface Problems {
  /** Server problems per card, keyed by the fieldKey that was at index i of the submitted list (stable across moves). */
  byKey: Map<string, FieldProblemList>;
  /** Some cards break the UI rules (shown live by the editor; not stored here, so they never go stale). */
  fieldsInvalid: boolean;
  list: ListProblems["list"];
  other: ListProblems["other"];
  details: DetailProblems;
  /** Ten problems were reported, so more may exist (CF-12: never claimed as complete). */
  mayHaveMore: boolean;
}

export const noProblems = (): Problems => ({ byKey: new Map(), fieldsInvalid: false, list: [], other: [], details: {}, mayHaveMore: false });

function byKey(grouped: ListProblems, keys: readonly string[]): Map<string, FieldProblemList> {
  const map = new Map<string, FieldProblemList>();
  for (const [index, problems] of grouped.byField) {
    const key = keys[index];
    if (key !== undefined) map.set(key, [...(map.get(key) ?? []), ...problems]);
  }
  return map;
}

/**
 * The problems that still apply after an edit: a card's server problems go when that card changes or leaves, a detail's
 * problem goes when its input changes. Local rule problems are recomputed by the editor, so nothing stale remains.
 */
export function afterEdit(problems: Problems, before: { details: Details; drafts: readonly FieldDraft[] }, after: { details: Details; drafts: readonly FieldDraft[] }): Problems {
  const previous = new Map(before.drafts.map((d) => [d.fieldKey, d]));
  const kept = new Map([...problems.byKey].filter(([key]) => {
    const now = after.drafts.find((d) => d.fieldKey === key);
    return now !== undefined && previous.get(key) === now;
  }));
  const details: DetailProblems = { ...problems.details };
  if (before.details.name !== after.details.name) delete details.name;
  if (before.details.description !== after.details.description) delete details.description;
  const listChanged = before.drafts.length !== after.drafts.length;
  return { ...problems, byKey: kept, details, list: listChanged ? [] : problems.list };
}

export type SavePlan =
  | { kind: "invalid"; problems: Problems }
  | { kind: "none" }
  | { kind: "save"; fields: FieldInput[] | null; metadata: MetadataChange | null; all: FieldInput[] };

/** What a save would send: nothing, invalid local input, or the changed parts (fields whole, metadata as changed members). */
export function planSave(details: Details, drafts: readonly FieldDraft[], saved: Saved | null): SavePlan {
  const list = toFieldList(drafts);
  const detail = detailProblems(details);
  if (!list.ok || Object.keys(detail).length > 0) {
    const grouped = groupProblems(list.ok ? [] : list.errors, drafts.length);
    return {
      kind: "invalid",
      problems: { byKey: new Map(), fieldsInvalid: grouped.byField.size > 0, list: grouped.list, other: grouped.other, details: detail, mayHaveMore: !list.ok && (list.truncated || list.errors.length >= 10) },
    };
  }
  if (saved === null) return { kind: "save", fields: list.value, metadata: null, all: list.value };
  const metadata: MetadataChange = {};
  if (details.name !== saved.details.name) metadata.name = details.name;
  if (details.description !== saved.details.description) metadata.description = details.description;
  const fields = same(drafts, saved.drafts) ? null : list.value;
  const hasMetadata = Object.keys(metadata).length > 0;
  if (fields === null && !hasMetadata) return { kind: "none" };
  return { kind: "save", fields, metadata: hasMetadata ? metadata : null, all: list.value };
}

/** Server validation problems (400 / 422 `errors[]`); `fields[i]` is the card whose key was at index i of what was sent. */
export function serverProblems(failure: TemplateFailure, submittedKeys: readonly string[]): Problems | null {
  if (failure.kind !== "validation" && failure.kind !== "domain") return null;
  const grouped = groupProblems(failure.fields.map((f) => ({ path: f.field, code: f.code })), submittedKeys.length);
  const details: DetailProblems = {};
  const other = grouped.other.filter((p) => {
    if (p.path === "name" || p.path === "description") {
      details[p.path] ??= p.code;
      return false;
    }
    return true;
  });
  return { byKey: byKey(grouped, submittedKeys), fieldsInvalid: false, list: grouped.list, other, details, mayHaveMore: failure.fields.length >= 10 };
}

export type CreateOutcome = TemplateResult<Loaded<TemplateView>>;

/** One createTemplate with the initial fields; the key is reused only for the same body after an ambiguous outcome. */
export async function createTemplate(api: TemplateApi, details: Details, fields: FieldInput[], keys: OperationKeys, locale: Locale): Promise<CreateOutcome> {
  const body = { name: details.name, ...(details.description === "" ? {} : { description: details.description }), fields };
  const key = keys.keyFor("templates.create", JSON.stringify(body));
  const result = await api.create(body, key, locale);
  if (result.ok || !isAmbiguous(result.failure)) keys.settle();
  return result;
}

export type SaveOutcome =
  | { kind: "saved"; template: Loaded<TemplateView>; draft: Loaded<TemplateVersionView> }
  /** Nothing was saved. */
  | { kind: "failed"; failure: TemplateFailure; stage: "fields" | "metadata" }
  /** The fields were saved (the new draft is returned); the metadata was not. */
  | { kind: "partial"; failure: TemplateFailure; draft: Loaded<TemplateVersionView> };

export async function saveTemplate(
  api: TemplateApi,
  templateId: string,
  plan: Extract<SavePlan, { kind: "save" }>,
  template: Loaded<TemplateView>,
  draft: Loaded<TemplateVersionView>,
  locale: Locale,
): Promise<SaveOutcome> {
  let savedDraft = draft;
  if (plan.fields !== null) {
    const replaced = await api.replaceFields(templateId, plan.fields, draft.etag, locale);
    if (!replaced.ok) return { kind: "failed", failure: replaced.failure, stage: "fields" };
    savedDraft = replaced.value;
  }
  if (plan.metadata === null) return { kind: "saved", template, draft: savedDraft };
  const updated = await api.updateMetadata(templateId, plan.metadata, template.etag, locale);
  if (!updated.ok) {
    return plan.fields === null ? { kind: "failed", failure: updated.failure, stage: "metadata" } : { kind: "partial", failure: updated.failure, draft: savedDraft };
  }
  return { kind: "saved", template: updated.value, draft: savedDraft };
}
