"use client";

import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { ErrorState } from "@docrelay/ui/error-state";
import { FIELD_CONFIG_EDITOR_MESSAGES } from "@docrelay/ui/field-config-editor";
import { Link as DsLink } from "@docrelay/ui/link";
import { LoadingState } from "@docrelay/ui/loading-state";
import { PageHeader } from "@docrelay/ui/page-header";
import type { FieldDraft } from "@docrelay/ui/requirement-field-draft";
import { REQUIREMENT_LIST_EDITOR_MESSAGES, RequirementListEditor } from "@docrelay/ui/requirement-list-editor";
import { Textarea } from "@docrelay/ui/textarea";
import { TextField } from "@docrelay/ui/text-field";
import { Archive, ArrowLeft, Copy, Save, Send } from "lucide-react";
import Link from "next/link";
import { useRouter } from "next/navigation";
import { useCallback, useEffect, useRef, useState, type ReactNode } from "react";

import { OperationKeys } from "../../lib/contacts/operationKeys.ts";
import { expiredSignInUrl, goToSignIn } from "../../lib/contacts/text.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { TemplateMessages } from "../../lib/i18n/messages/templates.ts";
import {
  afterEdit, createTemplate, draftsFrom, isDirty, noProblems, planSave, saveTemplate, savedFrom, serverProblems, type Details, type Problems, type Saved,
} from "../../lib/templates/builder.ts";
import { templateFailureText } from "../../lib/templates/failureText.ts";
import { createTemplateApi, isAmbiguous, type Loaded, type TemplateFailure, type TemplateVersionView, type TemplateView } from "../../lib/templates/templateApi.ts";
import type { ActionOutcome, TemplateAction } from "../../lib/templates/actions.ts";
import { TemplateActionDialog } from "./TemplateActionDialog.tsx";
import { useUnsavedChanges } from "./useUnsavedChanges.tsx";

/*
 * BUS-12 template builder (T02-T02; T02 design §13, owner decisions D1–D3). Owner, Admin and Member only (page.tsx shows
 * the localized 403 state to a Viewer). No category (D1), no fulfilment badge (D2), accessible reordering (D3, in the
 * shared RequirementListEditor with the T01 FieldConfigEditor).
 *  - New: name, description and the initial list are sent as ONE createTemplate with an Idempotency-Key bound to that
 *    body; then the editor continues on the new template's edit address with its draft ETag.
 *  - Existing: getTemplate (template ETag) and getTemplateDraft (draft ETag); a template without a draft offers
 *    createTemplateDraft; an archived one is read-only. Save sends the fields first, then changed metadata, and says
 *    exactly what was saved (lib/templates/builder.ts).
 *  - 412: a non-destructive banner; the local content stays until the user reloads. 400/422 problems are shown on their
 *    card or field and summarized without claiming the list is complete. Unsaved changes are guarded.
 *  - T03-T02: publish (ready), duplicate and archive (any loaded, non-archived state; duplicate also when archived) open a
 *    confirmation of what the user sees (TemplateActionDialog); with unsaved changes the user saves first, so the confirmed
 *    tags are those of the shown content. After a publish or an archive the template is reloaded; a copy opens in its own
 *    builder with a notice.
 */
type Phase =
  | { kind: "loading" }
  | { kind: "loadFailed"; failure: TemplateFailure }
  | { kind: "archived"; template: Loaded<TemplateView> }
  | { kind: "noDraft"; template: Loaded<TemplateView> }
  | { kind: "ready" };

type Notice = { tone: "success" | "info" | "warning" | "error"; title?: string; text: string; reload?: boolean; signIn?: boolean } | null;

const EMPTY: Saved = { details: { name: "", description: "" }, drafts: [] };

export function TemplateBuilder({
  locale, workspaceId, templateId: initialId, copy, initialNotice,
}: { locale: Locale; workspaceId: string; templateId: string | null; copy: TemplateMessages; initialNotice?: "duplicated" }) {
  const [api] = useState(() => createTemplateApi(workspaceId));
  const router = useRouter();
  const [keys] = useState(() => new OperationKeys());
  const [templateId, setTemplateId] = useState(initialId);
  const [phase, setPhase] = useState<Phase>(initialId === null ? { kind: "ready" } : { kind: "loading" });
  const [template, setTemplate] = useState<Loaded<TemplateView> | null>(null);
  const [draft, setDraft] = useState<Loaded<TemplateVersionView> | null>(null);
  const [saved, setSaved] = useState<Saved | null>(null);
  const [details, setDetails] = useState<Details>(EMPTY.details);
  const [drafts, setDrafts] = useState<FieldDraft[]>([]);
  const [problems, setProblems] = useState<Problems>(noProblems);
  const [showValidation, setShowValidation] = useState(false);
  const [notice, setNotice] = useState<Notice>(null);
  const [busy, setBusy] = useState(false);
  const noticeRef = useRef<HTMLDivElement>(null);
  const [noticeTick, setNoticeTick] = useState(0);
  const [action, setAction] = useState<TemplateAction | null>(null);

  const base = `/${locale}/w/${workspaceId}/templates`;
  const dirty = phase.kind === "ready" && isDirty(details, drafts, saved ?? EMPTY);
  const guard = useUnsavedChanges(dirty, { title: copy.builder.unsavedTitle, body: copy.builder.unsavedBody, leave: copy.builder.leave, stay: copy.builder.stay, close: copy.close });

  const show = useCallback((next: Notice) => {
    setNotice(next);
    setNoticeTick((n) => n + 1);
  }, []);

  // A new notice takes focus once it is rendered, so keyboard and screen-reader users land on the outcome.
  useEffect(() => {
    if (noticeTick > 0) noticeRef.current?.focus();
  }, [noticeTick]);

  const accept = useCallback((loadedTemplate: Loaded<TemplateView>, loadedDraft: Loaded<TemplateVersionView>) => {
    const next = savedFrom(loadedTemplate.value, loadedDraft.value);
    setTemplate(loadedTemplate);
    setDraft(loadedDraft);
    setSaved(next);
    setDetails(next.details);
    setDrafts(next.drafts);
    setProblems(noProblems());
    setShowValidation(false);
    setPhase({ kind: "ready" });
  }, []);

  const load = useCallback(
    async (id: string, signal?: AbortSignal) => {
      setPhase({ kind: "loading" });
      setNotice(null);
      const loadedTemplate = await api.get(id, locale, signal);
      if (signal?.aborted) return;
      if (!loadedTemplate.ok) {
        if (loadedTemplate.failure.kind === "unauthenticated") goToSignIn(locale);
        else setPhase({ kind: "loadFailed", failure: loadedTemplate.failure });
        return;
      }
      if (loadedTemplate.value.value.status === "archived") {
        setTemplate(loadedTemplate.value);
        setPhase({ kind: "archived", template: loadedTemplate.value });
        return;
      }
      const loadedDraft = await api.draft(id, locale, signal);
      if (signal?.aborted) return;
      if (!loadedDraft.ok) {
        if (loadedDraft.failure.kind === "notFound") {
          setTemplate(loadedTemplate.value);
          setPhase({ kind: "noDraft", template: loadedTemplate.value });
        } else if (loadedDraft.failure.kind === "unauthenticated") goToSignIn(locale);
        else setPhase({ kind: "loadFailed", failure: loadedDraft.failure });
        return;
      }
      accept(loadedTemplate.value, loadedDraft.value);
    },
    [api, locale, accept],
  );

  useEffect(() => {
    if (initialId === null) return;
    const abort = new AbortController();
    // Loading on mount is the effect's purpose; its state updates are the asynchronous results.
    // eslint-disable-next-line react-hooks/set-state-in-effect
    void load(initialId, abort.signal).then(() => {
      if (!abort.signal.aborted && initialNotice === "duplicated") show({ tone: "info", text: copy.actions.duplicatedNotice });
    });
    return () => abort.abort();
  }, [initialId, load, initialNotice, show, copy.actions.duplicatedNotice]);

  function fail(failure: TemplateFailure, context: "create" | "save" | "createDraft", submittedKeys: readonly string[], title?: string) {
    const fromServer = serverProblems(failure, submittedKeys);
    if (fromServer !== null) {
      setProblems(fromServer);
      setShowValidation(true);
      show({ tone: "error", title: copy.problems.title, text: problemSummary(fromServer, copy) });
      return;
    }
    if (failure.kind === "versionMismatch" || failure.kind === "preconditionRequired") {
      show({ tone: "warning", title: title ?? copy.failures.versionMismatchTitle, text: copy.failures.versionMismatch, reload: true });
      return;
    }
    const signIn = failure.kind === "sessionExpired" || failure.kind === "unauthenticated";
    if (context === "createDraft" && !signIn) {
      // A draft may have been created meanwhile (another tab) or the outcome is unknown: reloading shows which.
      const text = failure.kind === "stateConflict" ? copy.failures.draftConflict : isAmbiguous(failure) ? copy.failures.ambiguousDraft : templateFailureText(failure, "save", copy.failures);
      show({ tone: "warning", text, reload: failure.kind === "stateConflict" || isAmbiguous(failure) });
      return;
    }
    show({ tone: "error", title, text: templateFailureText(failure, context === "createDraft" ? "save" : context, copy.failures), signIn });
  }

  async function save() {
    if (busy || phase.kind !== "ready") return;
    const plan = planSave(details, drafts, templateId === null ? null : saved);
    if (plan.kind === "invalid") {
      setProblems(plan.problems);
      setShowValidation(true);
      show({ tone: "error", title: copy.problems.title, text: problemSummary(plan.problems, copy) });
      return;
    }
    if (plan.kind === "none") {
      show({ tone: "info", text: copy.builder.noChanges });
      return;
    }
    setBusy(true);
    try {
      if (templateId === null) {
        const created = await createTemplate(api, details, plan.all, keys, locale);
        if (!created.ok) {
          fail(created.failure, "create", plan.all.map((f) => f.fieldKey));
          return;
        }
        const id = created.value.value.id;
        setTemplateId(id);
        window.history.replaceState(null, "", `${base}/${id}/edit`);
        const loadedDraft = await api.draft(id, locale);
        if (!loadedDraft.ok) {
          // The template exists (say so, so it is not created again); only its draft could not be read now.
          setTemplate(created.value);
          setPhase({ kind: "loadFailed", failure: loadedDraft.failure });
          show({ tone: "success", text: copy.builder.createdNotLoaded });
          return;
        }
        accept(created.value, loadedDraft.value);
        show({ tone: "success", text: copy.builder.created });
        return;
      }
      if (template === null || draft === null) return; // not reachable while the phase is "ready"
      const outcome = await saveTemplate(api, templateId, plan, template, draft, locale);
      if (outcome.kind === "saved") {
        accept(outcome.template, outcome.draft);
        show({ tone: "success", text: copy.builder.saved });
      } else if (outcome.kind === "partial") {
        // The fields are saved: take the server's list and draft ETag; keep the unsaved details and their problems.
        const savedDrafts = draftsFrom(outcome.draft.value.fields);
        setDraft(outcome.draft);
        setSaved((current) => ({ details: current?.details ?? EMPTY.details, drafts: savedDrafts }));
        setDrafts(savedDrafts);
        const fromServer = serverProblems(outcome.failure, []);
        if (fromServer !== null) setProblems({ ...noProblems(), details: fromServer.details });
        if (isAmbiguous(outcome.failure)) {
          // Whether the name or description were applied is unknown: never claim they were not (review m-1).
          show({ tone: "warning", title: copy.failures.partialUnknownTitle, text: copy.failures.partialUnknown, reload: true });
        } else {
          const reason = fromServer !== null ? problemSummary(fromServer, copy) : templateFailureText(outcome.failure, "save", copy.failures);
          show({ tone: "warning", title: copy.failures.partialTitle, text: `${copy.failures.partial} ${reason}`, reload: outcome.failure.kind === "versionMismatch" });
        }
      } else {
        fail(outcome.failure, "save", plan.all.map((f) => f.fieldKey));
      }
    } finally {
      setBusy(false);
    }
  }

  async function createDraft(current: Loaded<TemplateView>) {
    if (busy) return;
    setBusy(true);
    try {
      const key = keys.keyFor(`templates.createDraft:${current.value.id}`, current.etag);
      const created = await api.createDraft(current.value.id, current.etag, key, locale);
      if (created.ok || !isAmbiguous(created.failure)) keys.settle();
      if (created.ok) {
        accept(current, created.value);
        return;
      }
      fail(created.failure, "createDraft", []);
    } finally {
      setBusy(false);
    }
  }

  function reload() {
    if (templateId === null) return;
    guard.release();
    void load(templateId);
  }

  /** T03-T02: opens the confirmation of what is shown; unsaved changes must be saved first (never a tag the user did not see). */
  function startAction(next: TemplateAction) {
    if (busy || template === null) return;
    if (dirty) {
      show({ tone: "warning", text: copy.actions.saveFirst });
      return;
    }
    setAction(next);
  }

  async function actionDone(outcome: Extract<ActionOutcome, { kind: "published" | "archived" | "duplicated" }>) {
    setAction(null);
    if (outcome.kind === "duplicated") {
      guard.release();
      router.push(`${base}/${outcome.copy.value.id}/edit?copied=1`);
      return;
    }
    if (templateId === null) return;
    guard.release();
    await load(templateId);
    show({ tone: "success", text: outcome.kind === "published" ? copy.actions.published : copy.actions.archived });
  }

  function actionStale() {
    setAction(null);
    reload();
  }

  const detailError = (member: "name" | "description") => {
    const code = problems.details[member];
    if (code === undefined) return undefined;
    if (member === "name") return code === "REQUIRED" ? copy.problems.nameRequired : code === "TOO_LONG" ? copy.problems.nameTooLong : copy.problems.nameInvalid;
    return code === "TOO_LONG" ? copy.problems.descriptionTooLong : copy.problems.descriptionInvalid;
  };

  const title = templateId === null ? copy.builder.newTitle : copy.builder.editTitle;
  const ready = phase.kind === "ready";

  let body: ReactNode;
  if (phase.kind === "loading") body = <LoadingState label={copy.builder.loading} />;
  else if (phase.kind === "loadFailed") {
    body = (
      <ErrorState
        variant="error"
        live
        title={templateFailureText(phase.failure, "load", copy.failures)}
        action={
          templateId !== null && phase.failure.kind !== "forbidden" && phase.failure.kind !== "notFound" ? (
            <Button type="button" intent="secondary" onClick={() => void load(templateId)} data-retry>
              {copy.failures.retry}
            </Button>
          ) : undefined
        }
      />
    );
  } else if (phase.kind === "archived") {
    body = (
      <Banner
        tone="info"
        title={copy.builder.archivedTitle}
        action={
          <Button type="button" intent="secondary" iconStart={<Copy aria-hidden />} onClick={() => startAction("duplicate")} data-template-action="duplicate">
            {copy.actions.duplicate}
          </Button>
        }
      >
        {copy.builder.archivedBody}
      </Banner>
    );
  } else if (phase.kind === "noDraft") {
    body = (
      <Banner
        tone="info"
        title={copy.builder.noDraftTitle}
        action={
          <Button type="button" loading={busy} onClick={() => void createDraft(phase.template)} data-create-draft>
            {copy.builder.createDraft}
          </Button>
        }
      >
        {copy.builder.noDraftBody}
      </Banner>
    );
  } else {
    body = (
      <RequirementListEditor
        fields={drafts}
        onChange={(next) => {
          setProblems((current) => afterEdit(current, { details, drafts }, { details, drafts: next }));
          setDrafts(next);
        }}
        messages={REQUIREMENT_LIST_EDITOR_MESSAGES[locale]}
        editorMessages={FIELD_CONFIG_EDITOR_MESSAGES[locale]}
        problems={problems.byKey}
        showValidation={showValidation}
        disabled={busy}
        detailsTitle={copy.builder.detailsTitle}
        details={
          <div className="flex flex-col gap-4">
            <TextField
              label={copy.builder.name}
              required
              dir="auto"
              autoComplete="off"
              value={details.name}
              error={detailError("name")}
              disabled={busy}
              onChange={(event) => {
                const next = { ...details, name: event.target.value };
                setProblems((current) => afterEdit(current, { details, drafts }, { details: next, drafts }));
                setDetails(next);
              }}
              data-template-name-input
            />
            <Textarea
              label={copy.builder.descriptionLabel}
              hint={copy.builder.descriptionHint}
              dir="auto"
              rows={3}
              value={details.description}
              error={detailError("description")}
              disabled={busy}
              onChange={(event) => {
                const next = { ...details, description: event.target.value };
                setProblems((current) => afterEdit(current, { details, drafts }, { details: next, drafts }));
                setDetails(next);
              }}
              data-template-description-input
            />
          </div>
        }
      />
    );
  }

  return (
    <div className="flex flex-col gap-6" data-template-builder>
      <div>
        <DsLink asChild variant="standalone">
          <Link href={base} data-back>
            <ArrowLeft aria-hidden className="size-4" />
            {copy.builder.back}
          </Link>
        </DsLink>
      </div>
      <PageHeader
        title={title}
        description={copy.builder.intro}
        actions={
          ready || phase.kind === "noDraft" ? (
            <div className="flex flex-wrap gap-2" role="group" aria-label={copy.actions.actionsLabel}>
              {ready && (
                <Button type="button" iconStart={<Save aria-hidden />} loading={busy} onClick={() => void save()} data-save>
                  {templateId === null ? copy.builder.create : copy.builder.save}
                </Button>
              )}
              {ready && templateId !== null && (
                <Button type="button" intent="secondary" iconStart={<Send aria-hidden />} disabled={busy} onClick={() => startAction("publish")} data-template-action="publish">
                  {copy.actions.publish}
                </Button>
              )}
              {templateId !== null && template !== null && (
                <>
                  <Button type="button" intent="secondary" iconStart={<Copy aria-hidden />} disabled={busy} onClick={() => startAction("duplicate")} data-template-action="duplicate">
                    {copy.actions.duplicate}
                  </Button>
                  <Button type="button" intent="secondary" iconStart={<Archive aria-hidden />} disabled={busy} onClick={() => startAction("archive")} data-template-action="archive">
                    {copy.actions.archive}
                  </Button>
                </>
              )}
            </div>
          ) : undefined
        }
      />
      {notice !== null && (
        <div ref={noticeRef} tabIndex={-1} className="focus:outline-none" data-notice={notice.tone}>
          <Banner
            tone={notice.tone}
            title={notice.title}
            action={
              notice.reload ? (
                <Button type="button" intent="secondary" onClick={reload} disabled={busy} data-reload>
                  {copy.failures.reload}
                </Button>
              ) : notice.signIn ? (
                <Button asChild intent="secondary">
                  <a href={expiredSignInUrl(locale, typeof window === "undefined" ? base : window.location.pathname)}>{copy.failures.signIn}</a>
                </Button>
              ) : undefined
            }
          >
            {notice.text}
          </Banner>
        </div>
      )}
      {body}
      {guard.dialog}
      <TemplateActionDialog
        action={action}
        reviewed={action === null || template === null ? null : { template, draftTag: action === "publish" ? draft?.etag : undefined }}
        api={api}
        locale={locale}
        copy={copy}
        onClose={() => setAction(null)}
        onDone={(outcome) => void actionDone(outcome)}
        onStale={actionStale}
      />
    </div>
  );
}

function problemSummary(problems: Problems, copy: TemplateMessages): string {
  const parts: string[] = [];
  if (problems.details.name !== undefined) parts.push(copy.builder.name);
  if (problems.details.description !== undefined) parts.push(copy.builder.descriptionLabel);
  const lines = parts.length > 0 ? [parts.join(", ")] : [];
  if (problems.byKey.size > 0 || problems.fieldsInvalid) lines.push(copy.problems.requirements);
  if (problems.list.length > 0) lines.push(copy.problems.list);
  if (problems.other.length > 0) lines.push(copy.failures.unexpected);
  if (problems.mayHaveMore) lines.push(copy.problems.more);
  return lines.join(" ");
}
