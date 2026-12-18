"use client";

import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { Dialog, DialogContent } from "@docrelay/ui/dialog";
import { useCallback, useEffect, useRef, useState } from "react";

import { OperationKeys } from "../../lib/contacts/operationKeys.ts";
import { fillText, goToSignIn } from "../../lib/contacts/text.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { TemplateMessages } from "../../lib/i18n/messages/templates.ts";
import { runTemplateAction, type ActionOutcome, type Reviewed, type TemplateAction } from "../../lib/templates/actions.ts";
import { templateFailureText } from "../../lib/templates/failureText.ts";
import type { TemplateApi } from "../../lib/templates/templateApi.ts";

/*
 * T03-T02 confirmation of publish, archive and duplicate (BUS-11, BUS-12; T03 design §7, §14; ADR-022), on the Contacts
 * archive/restore pattern (ContactStateDialog). One open dialog is one logical operation on what the user reviewed
 * (lib/templates/actions.ts): the publish dialog shows the name and description that will be published; refreshed tags
 * are never accepted silently ("changed" offers "Load latest version"); "Try again" after an ambiguous outcome resends
 * the identical request. While a request is in flight, Escape and outside clicks do nothing.
 */
export function TemplateActionDialog({
  action,
  reviewed,
  api,
  locale,
  copy,
  onClose,
  onDone,
  onStale,
}: {
  action: TemplateAction | null;
  reviewed: Reviewed | null;
  api: TemplateApi;
  locale: Locale;
  copy: TemplateMessages;
  onClose: () => void;
  onDone: (outcome: Extract<ActionOutcome, { kind: "published" | "archived" | "duplicated" }>) => void;
  /** The reviewed content is no longer current: the caller reloads what is current for a new review. */
  onStale: () => void;
}) {
  const open = action !== null && reviewed !== null;
  const busy = useRef(false);
  const reportBusy = useCallback((value: boolean) => {
    busy.current = value;
  }, []);
  return (
    <Dialog open={open} onOpenChange={(next) => (next || busy.current ? undefined : onClose())}>
      {open && (
        <ActionBody
          key={`${action}:${reviewed.template.value.id}:${reviewed.template.etag}:${reviewed.draftTag ?? ""}`}
          action={action}
          reviewed={reviewed}
          api={api}
          locale={locale}
          copy={copy}
          onClose={onClose}
          onDone={onDone}
          onStale={onStale}
          onBusy={reportBusy}
        />
      )}
    </Dialog>
  );
}

function ActionBody({
  action,
  reviewed,
  api,
  locale,
  copy,
  onClose,
  onDone,
  onStale,
  onBusy,
}: {
  action: TemplateAction;
  reviewed: Reviewed;
  api: TemplateApi;
  locale: Locale;
  copy: TemplateMessages;
  onClose: () => void;
  onDone: (outcome: Extract<ActionOutcome, { kind: "published" | "archived" | "duplicated" }>) => void;
  onStale: () => void;
  onBusy: (busy: boolean) => void;
}) {
  const a = copy.actions;
  const keys = useRef(new OperationKeys());
  const inFlight = useRef(false);
  const sent = useRef(false);
  const [working, setWorking] = useState(false);
  const [outcome, setOutcome] = useState<ActionOutcome | null>(null);
  const template = reviewed.template.value;

  async function confirm() {
    if (inFlight.current) return;
    inFlight.current = true;
    onBusy(true);
    setWorking(true);
    setOutcome(null);
    const resend = sent.current;
    const result = await runTemplateAction(api, action, reviewed, keys.current, locale, resend);
    inFlight.current = false;
    onBusy(false);
    setWorking(false);
    if (result.kind === "published" || result.kind === "archived" || result.kind === "duplicated") {
      onDone(result);
      return;
    }

    if (result.kind === "failed" && result.failure.kind === "unauthenticated") {
      goToSignIn(locale);
      return;
    }

    // Only an ambiguous answer to the action request itself keeps the same operation open (a resend without the
    // pre-check). A failed pre-check read sent nothing: the next attempt checks the reviewed tags again (code review m-1).
    sent.current = result.kind === "failed" && result.ambiguous && result.sent;
    setOutcome(result);
  }

  const ambiguous = outcome?.kind === "failed" && outcome.ambiguous;
  const stale = outcome?.kind === "changed";
  const terminal = outcome?.kind === "failed" && !outcome.ambiguous;
  const closeButton = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    if (terminal) closeButton.current?.focus();
  }, [terminal]);

  const title = fillText(action === "publish" ? a.publishTitle : action === "archive" ? a.archiveTitle : a.duplicateTitle, { name: template.name });
  const body = action === "publish" ? a.publishBody : action === "archive" ? a.archiveBody : a.duplicateBody;
  const confirmLabel = action === "publish" ? a.publishConfirm : action === "archive" ? a.archiveConfirm : a.duplicateConfirm;

  return (
    <DialogContent
      size="sm"
      title={title}
      description={body}
      closeLabel={a.close}
      footer={
        <>
          <Button ref={closeButton} type="button" intent="secondary" onClick={onClose} disabled={working} data-action-cancel>
            {terminal ? a.close : a.cancel}
          </Button>
          {terminal ? null : stale ? (
            <Button type="button" intent="primary" onClick={onStale} autoFocus data-load-latest>
              {a.loadLatest}
            </Button>
          ) : (
            <Button type="button" intent={action === "archive" ? "danger" : "primary"} loading={working} onClick={() => void confirm()} data-action-confirm={action}>
              {working ? a.working : ambiguous ? a.retry : confirmLabel}
            </Button>
          )}
        </>
      }
    >
      {action === "publish" && (
        <dl className="flex flex-col gap-2" data-publish-review>
          <div>
            <dt className="type-label text-dr-muted">{a.publishNameLabel}</dt>
            <dd className="[overflow-wrap:anywhere]" dir="auto">
              {template.name}
            </dd>
          </div>
          <div>
            <dt className="type-label text-dr-muted">{a.publishDescriptionLabel}</dt>
            <dd className={template.description ? "[overflow-wrap:anywhere]" : "text-dr-muted"} dir="auto">
              {template.description ?? copy.list.noDescription}
            </dd>
          </div>
        </dl>
      )}
      {outcome !== null && <Banner tone={ambiguous ? "warning" : stale ? "warning" : "error"} title={outcomeText(outcome, action, copy)} live="assertive" />}
    </DialogContent>
  );
}

/** The portal's own words for an outcome (API text, codes and identifiers never reach the page). */
export function outcomeText(outcome: ActionOutcome, action: TemplateAction, copy: TemplateMessages): string {
  const a = copy.actions;
  if (outcome.kind === "changed") return a.changed;
  if (outcome.kind !== "failed") return "";
  const failure = outcome.failure;
  if (outcome.ambiguous && outcome.sent) return action === "publish" ? a.ambiguousPublish : action === "archive" ? a.ambiguousArchive : a.ambiguousDuplicate;
  if (failure.kind === "domain" && action === "publish") return a.needsRequired;
  if (failure.kind === "stateConflict") return a.archivedConflict;
  return templateFailureText(failure, "load", copy.failures);
}
