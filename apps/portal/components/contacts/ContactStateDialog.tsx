"use client";

import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { Dialog, DialogContent } from "@docrelay/ui/dialog";
import { useCallback, useEffect, useRef, useState } from "react";

import type { Locale } from "../../lib/i18n/locales.ts";
import type { ContactMessages } from "../../lib/i18n/messages/contacts.ts";
import { isAmbiguous, type ContactApi, type ContactFailure, type LoadedContact } from "../../lib/contacts/contactApi.ts";
import { failureText } from "../../lib/contacts/failureText.ts";
import { OperationKeys } from "../../lib/contacts/operationKeys.ts";
import { fillText, goToSignIn } from "../../lib/contacts/text.ts";

/*
 * Archive and restore confirmation (BUS-09 "yetkili arşiv"; no hard delete exists). One open dialog = one logical
 * operation: the Idempotency-Key is bound to the action, the contact and the If-Match it was opened with (C01-T02 D-2), so
 * "Try again" after an ambiguous outcome replays it and the server answers with the current contact. A definitive refusal
 * (412, state conflict, duplicate on restore, 403, 404) ends it; the latest version is then loaded by the caller.
 */
export function ContactStateDialog({
  action,
  loaded,
  api,
  locale,
  copy,
  closeLabel,
  onClose,
  onDone,
  onStale,
  onForbidden,
}: {
  action: "archive" | "restore" | null;
  loaded: LoadedContact | null;
  api: ContactApi;
  locale: Locale;
  copy: ContactMessages;
  closeLabel: string;
  onClose: () => void;
  onDone: (changed: LoadedContact, action: "archive" | "restore") => void;
  /** The contact changed meanwhile (412, 409 state conflict, 404): the caller reloads what is current. */
  onStale: () => void;
  onForbidden: () => void;
}) {
  const open = action !== null && loaded !== null;
  // While a request is in flight, Escape and an outside click do nothing: the outcome (or the retry prompt after an
  // ambiguous one) must stay visible (code review Minor-1). Cancel is disabled meanwhile too.
  const busy = useRef(false);
  const reportBusy = useCallback((value: boolean) => {
    busy.current = value;
  }, []);
  return (
    <Dialog open={open} onOpenChange={(next) => (next || busy.current ? undefined : onClose())}>
      {open && (
        <StateBody
          key={`${action}:${loaded.contact.id}:${loaded.etag}`}
          action={action}
          loaded={loaded}
          api={api}
          locale={locale}
          copy={copy}
          closeLabel={closeLabel}
          onClose={onClose}
          onDone={onDone}
          onStale={onStale}
          onForbidden={onForbidden}
          onBusy={reportBusy}
        />
      )}
    </Dialog>
  );
}

function StateBody({
  action,
  loaded,
  api,
  locale,
  copy,
  closeLabel,
  onClose,
  onDone,
  onStale,
  onForbidden,
  onBusy,
}: {
  action: "archive" | "restore";
  loaded: LoadedContact;
  api: ContactApi;
  locale: Locale;
  copy: ContactMessages;
  closeLabel: string;
  onClose: () => void;
  onDone: (changed: LoadedContact, action: "archive" | "restore") => void;
  onStale: () => void;
  onForbidden: () => void;
  onBusy: (busy: boolean) => void;
}) {
  const d = copy.stateDialog;
  const keys = useRef(new OperationKeys());
  const inFlight = useRef(false);
  const [working, setWorking] = useState(false);
  const [failure, setFailure] = useState<ContactFailure | null>(null);
  const name = loaded.contact.displayName;

  async function confirm() {
    if (inFlight.current) return;
    inFlight.current = true;
    onBusy(true);
    setWorking(true);
    setFailure(null);
    const key = keys.current.keyFor(`${action}:${loaded.contact.id}`, loaded.etag);
    const result = await api.changeState(loaded.contact.id, action, loaded.etag, key, locale);
    inFlight.current = false;
    onBusy(false);
    setWorking(false);
    if (result.ok) {
      keys.current.settle();
      onDone(result.value, action);
      return;
    }
    const failed = result.failure;
    if (!isAmbiguous(failed)) keys.current.settle();
    if (failed.kind === "unauthenticated") {
      goToSignIn(locale);
      return;
    }
    if (failed.kind === "forbidden") onForbidden();
    setFailure(failed);
  }

  const ambiguous = failure !== null && isAmbiguous(failure);
  const stale = failure !== null && (failure.kind === "versionMismatch" || failure.kind === "stateConflict" || failure.kind === "notFound" || failure.kind === "preconditionRequired");
  // A restore refused because an active contact uses the email cannot succeed by retrying: only Close stays, and it
  // takes focus, because the focused confirm button has just been removed (accessibility review R2).
  const terminal = failure !== null && (failure.kind === "duplicate" || failure.kind === "forbidden" || failure.kind === "idempotencyConflict");
  const closeButton = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    if (terminal) closeButton.current?.focus();
  }, [terminal]);

  return (
    <DialogContent
      size="sm"
      title={fillText(action === "archive" ? d.archiveTitle : d.restoreTitle, { name })}
      description={action === "archive" ? d.archiveBody : d.restoreBody}
      closeLabel={closeLabel}
      footer={
        <>
          <Button ref={closeButton} type="button" intent="secondary" onClick={onClose} disabled={working} data-state-cancel>
            {terminal ? d.close : d.cancel}
          </Button>
          {terminal ? null : stale ? (
            // Replaces the focused confirm button, so it takes focus itself (accessibility review).
            <Button type="button" intent="primary" onClick={onStale} autoFocus data-load-latest>
              {copy.failures.loadLatest}
            </Button>
          ) : (
            <Button type="button" intent="primary" loading={working} onClick={confirm} data-state-confirm>
              {working ? d.working : ambiguous ? copy.failures.retry : action === "archive" ? d.archiveConfirm : d.restoreConfirm}
            </Button>
          )}
        </>
      }
    >
      {failure !== null && <Banner tone={ambiguous ? "warning" : "error"} title={failureText(failure, action, copy.failures)} live="assertive" />}
    </DialogContent>
  );
}
