"use client";

import { Badge } from "@docrelay/ui/badge";
import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { EmptyState } from "@docrelay/ui/empty-state";
import { ErrorState } from "@docrelay/ui/error-state";
import { LoadingState } from "@docrelay/ui/loading-state";
import { PageHeader } from "@docrelay/ui/page-header";
import { Archive, ArchiveRestore, ArrowLeft, Pencil } from "lucide-react";
import Link from "next/link";
import { useCallback, useEffect, useState, useSyncExternalStore, type ReactNode } from "react";

import { formatDateTime } from "../../lib/i18n/format.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { ContactMessages } from "../../lib/i18n/messages/contacts.ts";
import { createContactApi, type ContactFailure, type ContactResult, type LoadedContact } from "../../lib/contacts/contactApi.ts";
import { useContactActions } from "./useContactActions.tsx";

const noSubscription = () => () => {};
/** The browser's own time zone after hydration; UTC in the server render (no mismatch, no effect). */
const useTimeZone = () => useSyncExternalStore(noSubscription, () => Intl.DateTimeFormat().resolvedOptions().timeZone || "UTC", () => "UTC");

type Load = { status: "loading" } | { status: "ready"; loaded: LoadedContact } | { status: "notFound" } | { status: "failed"; failure: ContactFailure };

/*
 * BUS-09 contact detail. Shows only what ContactView carries (never `version`, which is concurrency metadata; the ETag is
 * kept for If-Match only). Direct navigation, refresh and back/forward all load from the API; an unknown id, a contact of
 * another workspace and an id the caller can no longer open are the same "not found" (the API answers 404 alike). The
 * date is shown in the browser's own time zone with the zone named, in the page language.
 */
export function ContactDetailView({
  locale,
  workspaceId,
  contactId,
  canWrite,
  copy,
  closeLabel,
}: {
  locale: Locale;
  workspaceId: string;
  contactId: string;
  canWrite: boolean;
  copy: ContactMessages;
  closeLabel: string;
}) {
  const [api] = useState(() => createContactApi(workspaceId));
  const [load, setLoad] = useState<Load>({ status: "loading" });
  const timeZone = useTimeZone();
  const listHref = `/${locale}/w/${workspaceId}/contacts`;

  const apply = useCallback(
    (result: ContactResult<LoadedContact>) => {
      if (result.ok) setLoad({ status: "ready", loaded: result.value });
      else if (result.failure.kind === "notFound") setLoad({ status: "notFound" });
      else if (result.failure.kind === "unauthenticated") {
        // A full load on purpose (as in W01): the sign-in page starts a fresh session.
        // eslint-disable-next-line @next/next/no-location-assign-relative-destination
        window.location.assign(`/${locale}/login?reason=expired&returnTo=${encodeURIComponent(window.location.pathname)}`);
      } else setLoad({ status: "failed", failure: result.failure });
    },
    [locale],
  );

  useEffect(() => {
    const abort = new AbortController();
    void api.get(contactId, locale, abort.signal).then((result) => {
      if (!abort.signal.aborted) apply(result);
    });
    return () => abort.abort();
  }, [api, contactId, locale, apply]);

  function retry() {
    setLoad({ status: "loading" });
    void api.get(contactId, locale).then(apply);
  }

  const actions = useContactActions({
    api,
    locale,
    copy,
    closeLabel,
    onChanged: (changed) => setLoad({ status: "ready", loaded: changed }),
    onGone: () => setLoad({ status: "notFound" }),
  });
  const ToastProvider = actions.ToastProvider;
  const d = copy.detail;

  const back = (
    <Link href={listHref} className="inline-flex items-center gap-1 text-dr-link underline-offset-2 hover:underline" data-back-to-contacts>
      <ArrowLeft aria-hidden className="size-4" />
      {d.back}
    </Link>
  );

  let body;
  if (load.status === "loading") body = <LoadingState label={d.loading} />;
  else if (load.status === "notFound") body = <EmptyState variant="no-access" title={d.notFoundTitle} description={d.notFoundBody} headingLevel={1} action={back} />;
  else if (load.status === "failed") {
    body = (
      <ErrorState
        variant="error"
        live
        title={copy.failures.detailFailed}
        action={
          <Button type="button" intent="secondary" onClick={retry} data-retry>
            {copy.failures.retry}
          </Button>
        }
      />
    );
  } else {
    const { contact } = load.loaded;
    body = (
      <>
        <PageHeader
          breadcrumb={back}
          title={<span className="[overflow-wrap:anywhere]" data-contact-name>{contact.displayName}</span>}
          actions={
            canWrite ? (
              <div className="flex flex-wrap gap-2">
                {!contact.archived && (
                  <Button type="button" intent="secondary" iconStart={<Pencil aria-hidden />} onClick={() => actions.editLoaded(load.loaded)} data-edit-contact>
                    {d.edit}
                  </Button>
                )}
                <Button
                  type="button"
                  intent="secondary"
                  iconStart={contact.archived ? <ArchiveRestore aria-hidden /> : <Archive aria-hidden />}
                  onClick={() => actions.stateLoaded(load.loaded, contact.archived ? "restore" : "archive")}
                  data-state-contact={contact.archived ? "restore" : "archive"}
                >
                  {contact.archived ? d.restore : d.archive}
                </Button>
              </div>
            ) : undefined
          }
        />
        {contact.archived && <Banner tone="info" title={d.archivedNotice} />}
        {!canWrite && <p className="text-dr-muted" data-read-only>{d.readOnly}</p>}
        <dl className="grid gap-x-6 gap-y-4 tablet:grid-cols-[minmax(10rem,auto)_1fr]" data-contact-fields>
          <Row term={d.fields.type} value={copy.types[contact.type]} />
          <Row term={d.fields.email} value={<span className="[overflow-wrap:anywhere]">{contact.email}</span>} />
          <Row term={d.fields.locale} value={copy.locales[contact.locale]} />
          <Row term={d.fields.externalRef} value={contact.externalRef === undefined ? <span className="text-dr-muted">{d.noReference}</span> : <span className="[overflow-wrap:anywhere]" data-external-ref-value>{contact.externalRef}</span>} />
          <Row term={d.fields.createdAt} value={<time dateTime={contact.createdAt}>{formatDateTime(contact.createdAt, locale, timeZone)}</time>} />
          <Row term={d.fields.state} value={<Badge tone={contact.archived ? "neutral" : "success"}>{contact.archived ? copy.states.archived : copy.states.active}</Badge>} />
        </dl>
      </>
    );
  }

  return (
    <ToastProvider label={copy.toasts.region}>
      <div className="flex flex-col gap-6" data-contact-detail>
        {body}
        {actions.elements}
      </div>
      {actions.toasts}
    </ToastProvider>
  );
}

function Row({ term, value }: { term: string; value: ReactNode }) {
  return (
    <>
      <dt className="type-label text-dr-muted">{term}</dt>
      <dd className="min-w-0">{value}</dd>
    </>
  );
}
