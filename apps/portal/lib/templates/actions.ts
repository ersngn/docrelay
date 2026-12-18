import type { OperationKeys } from "../contacts/operationKeys.ts";
import type { Locale } from "../i18n/locales.ts";
import { isAmbiguous, type Loaded, type TemplateApi, type TemplateFailure, type TemplateVersionView, type TemplateView } from "./templateApi.ts";

/*
 * T03-T02: publish, archive and duplicate as one confirmed logical operation each (T03 design §7, §14; ADR-022). The user
 * confirms what they reviewed: the template representation (its ETag) and, for publish, the open draft (its ETag).
 *  - Refreshed tags are never accepted silently: before the first publish request the current template and draft tags are
 *    read and must equal the reviewed ones (OD-T03-1 mitigation); any difference, a 412 or a 428 is "changed", and the
 *    caller reloads so the user reviews again. Nothing is sent with a tag the user has not reviewed.
 *  - The Idempotency-Key is bound to the action, the template and the reviewed tags (C01-T02 D-2). After an ambiguous
 *    outcome "Try again" resends the identical request (same key, same tags, no pre-check), so the API replays it.
 *  - A definitive outcome settles the key: the next attempt is a new logical operation.
 */
export type TemplateAction = "publish" | "archive" | "duplicate";

/** What the user reviewed: the template as loaded (with its tag) and, for publish, the open draft's tag. */
export interface Reviewed {
  template: Loaded<TemplateView>;
  draftTag?: string;
}

export type ActionOutcome =
  | { kind: "published"; version: Loaded<TemplateVersionView> }
  | { kind: "archived"; template: Loaded<TemplateView> }
  | { kind: "duplicated"; copy: Loaded<TemplateView> }
  /** The reviewed content is no longer current (pre-check, 412, 428, a missing draft or template): reload and review. */
  | { kind: "changed" }
  /**
   * `ambiguous`: retrying may succeed (no answer, 503, cut off, in progress). `sent`: the action request itself went out
   * (false when a pre-check read failed), so only then is the outcome of the operation unknown and a retry a resend.
   */
  | { kind: "failed"; failure: TemplateFailure; ambiguous: boolean; sent: boolean };

/** The idempotency scope and fingerprint of one confirmed action (never shown or logged). */
export function actionKey(action: TemplateAction, reviewed: Reviewed): { scope: string; fingerprint: string } {
  const id = reviewed.template.value.id;
  if (action === "publish") return { scope: `templates.publish:${id}`, fingerprint: `${reviewed.draftTag ?? ""}|${reviewed.template.etag}` };
  if (action === "archive") return { scope: `templates.archive:${id}`, fingerprint: reviewed.template.etag };
  return { scope: `templates.duplicate:${id}`, fingerprint: id };
}

/**
 * Runs one attempt. `resend` is true after an ambiguous outcome of the same operation: the identical request is sent again
 * without the pre-check (the first request may have succeeded, so the current state may already differ).
 */
export async function runTemplateAction(api: TemplateApi, action: TemplateAction, reviewed: Reviewed, keys: OperationKeys, locale: Locale, resend: boolean): Promise<ActionOutcome> {
  const id = reviewed.template.value.id;
  if (action === "publish") {
    const draftTag = reviewed.draftTag;
    if (draftTag === undefined) return { kind: "changed" };
    if (!resend) {
      const current = await api.get(id, locale);
      if (!current.ok) return stale(current.failure) ? { kind: "changed" } : failed(current.failure, false);
      const draft = await api.draft(id, locale);
      if (!draft.ok) return stale(draft.failure) ? { kind: "changed" } : failed(draft.failure, false);
      if (current.value.etag !== reviewed.template.etag || draft.value.etag !== draftTag) return { kind: "changed" };
    }
    const { scope, fingerprint } = actionKey(action, reviewed);
    const result = await api.publish(id, draftTag, reviewed.template.etag, keys.keyFor(scope, fingerprint), locale);
    if (result.ok || !isAmbiguous(result.failure)) keys.settle();
    if (result.ok) return { kind: "published", version: result.value };
    return stale(result.failure) ? { kind: "changed" } : failed(result.failure, true);
  }

  const { scope, fingerprint } = actionKey(action, reviewed);
  const key = keys.keyFor(scope, fingerprint);
  const result = action === "archive" ? await api.archive(id, reviewed.template.etag, key, locale) : await api.duplicate(id, key, locale);
  if (result.ok || !isAmbiguous(result.failure)) keys.settle();
  if (result.ok) return action === "archive" ? { kind: "archived", template: result.value } : { kind: "duplicated", copy: result.value };
  return stale(result.failure) ? { kind: "changed" } : failed(result.failure, true);
}

/**
 * The representation the user reviewed in a list, made confirmable: the current template is read and accepted only if its
 * `version` is the one shown (a list item carries no ETag). Otherwise "changed": the list is refreshed for a new review.
 */
export async function reviewListed(api: TemplateApi, listed: TemplateView, locale: Locale): Promise<{ ok: true; reviewed: Reviewed } | { ok: false; outcome: ActionOutcome }> {
  const current = await api.get(listed.id, locale);
  if (!current.ok) return { ok: false, outcome: stale(current.failure) ? { kind: "changed" } : failed(current.failure, false) };
  return current.value.value.version === listed.version ? { ok: true, reviewed: { template: current.value } } : { ok: false, outcome: { kind: "changed" } };
}

function stale(failure: TemplateFailure): boolean {
  return failure.kind === "versionMismatch" || failure.kind === "preconditionRequired" || failure.kind === "notFound";
}

function failed(failure: TemplateFailure, sent: boolean): ActionOutcome {
  return { kind: "failed", failure, ambiguous: isAmbiguous(failure), sent };
}
