"use client";

import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { Dialog, DialogContent } from "@docrelay/ui/dialog";
import { useRef, useState } from "react";

import type { Locale } from "../../lib/i18n/locales.ts";
import type { ContactMessages } from "../../lib/i18n/messages/contacts.ts";
import { isAmbiguous, type ContactApi, type ContactFailure, type LoadedContact } from "../../lib/contacts/contactApi.ts";
import { failureText } from "../../lib/contacts/failureText.ts";
import { OperationKeys } from "../../lib/contacts/operationKeys.ts";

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
  return (
    <Dialog open={open} onOpenChange={(next) => (next ? undefined : onClose())}>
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
    setWorking(true);
    setFailure(null);
    const key = keys.current.keyFor(`${action}:${loaded.contact.id}`, loaded.etag);
    const result = await api.changeState(loaded.contact.id, action, loaded.etag, key, locale);
    inFlight.current = false;
    setWorking(false);
    if (result.ok) {
      keys.current.settle();
      onDone(result.value, action);
      return;
    }
    const failed = result.failure;
    if (!isAmbiguous(failed)) keys.current.settle();
    if (failed.kind === "unauthenticated") {
      // A full load on purpose (as in W01): the sign-in page starts a fresh session.
      // eslint-disable-next-line @next/next/no-location-assign-relative-destination
      window.location.assign(`/${locale}/login?reason=expired&returnTo=${encodeURIComponent(window.location.pathname)}`);
      return;
    }
    if (failed.kind === "forbidden") onForbidden();
    setFailure(failed);
  }

  const ambiguous = failure !== null && isAmbiguous(failure);
  const stale = failure !== null && (failure.kind === "versionMismatch" || failure.kind === "stateConflict" || failure.kind === "notFound" || failure.kind === "preconditionRequired");

  return (
    <DialogContent
      size="sm"
      title={(action === "archive" ? d.archiveTitle : d.restoreTitle).replace("{name}", name)}
      description={action === "archive" ? d.archiveBody : d.restoreBody}
      closeLabel={closeLabel}
      footer={
        <>
          <Button type="button" intent="secondary" onClick={onClose} disabled={working} data-state-cancel>
            {d.cancel}
          </Button>
          {stale ? (
            <Button type="button" intent="primary" onClick={onStale} data-load-latest>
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
