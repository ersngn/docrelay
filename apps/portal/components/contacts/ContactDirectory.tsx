"use client";

import { Badge } from "@docrelay/ui/badge";
import { Button } from "@docrelay/ui/button";
import { EmptyState } from "@docrelay/ui/empty-state";
import { ErrorState } from "@docrelay/ui/error-state";
import { LoadingState } from "@docrelay/ui/loading-state";
import { PageHeader } from "@docrelay/ui/page-header";
import { Tab, TabList, TabPanel, Tabs } from "@docrelay/ui/tabs";
import { TextField } from "@docrelay/ui/text-field";
import { Archive, ArchiveRestore, Pencil, Plus, RefreshCw } from "lucide-react";
import { Link as DsLink } from "@docrelay/ui/link";
import Link from "next/link";
import { useCallback, useEffect, useRef, useState } from "react";

import type { Locale } from "../../lib/i18n/locales.ts";
import type { ContactMessages } from "../../lib/i18n/messages/contacts.ts";
import { createContactApi, type LoadedContact } from "../../lib/contacts/contactApi.ts";
import type { ContactView } from "../../lib/contacts/contactRules.ts";
import { acceptFailure, acceptPage, initialDirectory, mergeById, reconcile, startMore, startQuery, type DirectoryQuery, type DirectoryState } from "../../lib/contacts/directory.ts";
import { focusCentered, useContactActions } from "./useContactActions.tsx";
import { fillText, goToSignIn } from "../../lib/contacts/text.ts";

const SEARCH_DELAY_MS = 300;
/**
 * The selected view's list panel. Radix renders every tab panel and hides the inactive ones, so the first panel in the
 * page is not necessarily the visible one; focusing a hidden panel silently does nothing (C01-T03 CT9).
 */
const VISIBLE_PANEL = "[data-contact-directory] [role=tabpanel]:not([hidden])";

/*
 * BUS-09 contact directory. The server is the only source of what is listed: search and the archived view are API
 * parameters, never client-side filters, and no total is shown (the API returns none). State follows lib/contacts/directory.ts:
 * every query has a generation, an older answer is dropped and its request aborted, pages are merged by contact id. The
 * search term stays in component state, never in the URL. The component is keyed by workspace (page.tsx), so nothing
 * survives a change of workspace.
 */
export function ContactDirectory({
  locale,
  workspaceId,
  canWrite,
  copy,
  closeLabel,
}: {
  locale: Locale;
  workspaceId: string;
  canWrite: boolean;
  copy: ContactMessages;
  closeLabel: string;
}) {
  const [api] = useState(() => createContactApi(workspaceId));
  const [state, setState] = useState<DirectoryState>(() => initialDirectory());
  const [searchText, setSearchText] = useState("");
  const controller = useRef<AbortController | null>(null);
  // The index of the first contact a "Show more" will add, while that request runs (see the focus effect below).
  const focusFrom = useRef<number | null>(null);
  // The contact an edit, archive or restore changed: after the list has committed (and, with a search, after the server
  // answered again), focus returns to that row's first control, or to the list panel when the row left the view
  // (accessibility review N2/N3: after the commit, never racing it).
  const refocusRow = useRef<string | null>(null);
  const generationRef = useRef(state.generation);
  // The latest committed state, for event handlers and the debounce (written after render, never during it).
  const stateRef = useRef(state);
  useEffect(() => {
    stateRef.current = state;
  }, [state]);

  const load = useCallback(
    async (generation: number, query: DirectoryQuery, cursor: string | null) => {
      controller.current?.abort();
      const abort = new AbortController();
      controller.current = abort;
      const result = await api.page(query, cursor, locale, abort.signal);
      if (abort.signal.aborted) return;
      if (result.ok) {
        setState((current) => acceptPage(current, generation, result.value, cursor !== null));
      } else if (result.failure.kind === "unauthenticated") {
        goToSignIn(locale);
      } else {
        setState((current) => acceptFailure(current, generation, cursor !== null));
      }
    },
    [api, locale],
  );

  const run = useCallback(
    (query: DirectoryQuery) => {
      focusFrom.current = null; // a new query never moves focus when its page arrives (code review, confirmation round)
      const generation = ++generationRef.current;
      setState((current) => startQuery(current, query, generation));
      void load(generation, query, null);
    },
    [load],
  );

  // First page; aborted on unmount (a change of workspace or page).
  useEffect(() => {
    void load(stateRef.current.generation, stateRef.current.query, null);
    return () => controller.current?.abort();
  }, [load]);

  // Debounced server search: a new term starts a new query from the first page.
  useEffect(() => {
    if (searchText === stateRef.current.query.search) return;
    const timer = setTimeout(() => run({ ...stateRef.current.query, search: searchText }), SEARCH_DELAY_MS);
    return () => clearTimeout(timer);
  }, [searchText, run]);


  const actions = useContactActions({
    api,
    locale,
    copy,
    closeLabel,
    onChanged: (changed: LoadedContact, how) => {
      const current = stateRef.current;
      if (how !== "created") refocusRow.current = changed.contact.id;
      // With a search active, or while the first page is still loading, only the server knows whether the contact belongs
      // in this view: ask it again instead of guessing (code review Minor-2; no client-side filtering).
      if (current.query.search.trim() !== "" || current.status === "loading") {
        run(current.query);
        return;
      }
      if (how === "created") {
        // Without a search, a new active contact belongs at the top of the active view; the server orders the rest.
        setState((latest) => (latest.query.archived ? latest : { ...latest, items: mergeById([changed.contact], latest.items) }));
        return;
      }
      setState((latest) => reconcile(latest, changed.contact));
    },
    onGone: (contactId) => setState((current) => ({ ...current, items: current.items.filter((item) => item.id !== contactId) })),
    // A row that left the view takes its buttons with it: focus moves to the list's tab panel instead.
    fallbackFocus: () => document.querySelector<HTMLElement>(VISIBLE_PANEL),
  });

  useEffect(() => {
    const id = refocusRow.current;
    if (id === null || state.status === "loading" || state.status === "loadingMore") return;
    refocusRow.current = null;
    const control = [...document.querySelectorAll<HTMLElement>(`[data-contact-row="${id}"] button, [data-contact-card="${id}"] button`)].find(
      (element) => element.offsetParent !== null,
    );
    const next = control ?? document.querySelector<HTMLElement>(VISIBLE_PANEL);
    if (next) focusCentered(next);
  }, [state]);

  // "Show more": focus moves to the first newly shown contact, because the button disappears on the last page; when the
  // page fails, to the retry button that replaced it. Any other outcome drops the target, so focus never jumps later.
  useEffect(() => {
    const index = focusFrom.current;
    if (index === null || state.status === "loadingMore") return;
    focusFrom.current = null;
    if (state.status === "failedMore") {
      document.querySelector<HTMLElement>("[data-contact-directory] [data-retry-more]")?.focus();
      return;
    }
    if (state.status !== "ready") return;
    const links = [...document.querySelectorAll<HTMLElement>("[data-contact-directory] [data-contact-link]")].filter((link) => link.offsetParent !== null);
    links[index]?.focus();
  }, [state.status, state.items.length]);

  function loadMore() {
    const current = stateRef.current;
    const next = startMore(current);
    if (next === current || current.nextCursor === null) return;
    focusFrom.current = document.activeElement?.closest("[data-load-more], [data-retry-more]") ? current.items.length : null;
    setState(next);
    void load(next.generation, next.query, current.nextCursor);
  }

  const view = state.query.archived ? "archived" : "active";
  const status = state.status === "ready" ? fillText(copy.list.shown, { count: state.items.length }) : "";
  const searching = state.query.search.trim() !== "";
  const base = `/${locale}/w/${workspaceId}/contacts`;
  const ToastProvider = actions.ToastProvider;

  return (
    <ToastProvider label={copy.toasts.region}>
      <div className="flex flex-col gap-6" data-contact-directory>
        <PageHeader
          title={copy.title}
          description={copy.description}
          actions={
            canWrite ? (
              <Button type="button" iconStart={<Plus aria-hidden />} onClick={actions.openCreate} data-add-contact>
                {copy.add}
              </Button>
            ) : undefined
          }
        />
        <Tabs value={view} onValueChange={(value) => run({ ...state.query, archived: value === "archived" })} activationMode="manual" className="flex flex-col gap-4">
          <TabList label={copy.views.label}>
            <Tab value="active" data-view="active">
              {copy.views.active}
            </Tab>
            <Tab value="archived" data-view="archived">
              {copy.views.archived}
            </Tab>
          </TabList>
          <div className="flex flex-wrap items-end gap-3">
            <form role="search" className="min-w-0 flex-1 basis-64" onSubmit={(event) => event.preventDefault()}>
              <TextField
                label={copy.search.label}
                hint={copy.search.hint}
                type="search"
                placeholder={copy.search.placeholder}
                autoComplete="off"
                spellCheck={false}
                maxLength={160}
                value={searchText}
                onChange={(event) => setSearchText(event.target.value)}
                data-contact-search
              />
            </form>
            <Button type="button" intent="secondary" iconStart={<RefreshCw aria-hidden />} onClick={() => run(state.query)} data-refresh>
              {copy.list.refresh}
            </Button>
          </div>
          {actions.elements}
          <p className="sr-only" role="status" aria-live="polite">
            {status}
          </p>
          {/* One panel per view. Radix keeps every panel element in the DOM (the inactive one hidden) and renders the content of the selected one only. */}
          {(["active", "archived"] as const).map((value) => (
            <TabPanel key={value} value={value}>
              <DirectoryBody
                state={state}
                copy={copy}
                base={base}
                canWrite={canWrite}
                searching={searching}
                busy={actions.busy}
                onRetry={() => run(state.query)}
                onMore={loadMore}
                onEdit={actions.openEdit}
                onState={actions.openState}
              />
            </TabPanel>
          ))}
        </Tabs>
      </div>
      {actions.toasts}
    </ToastProvider>
  );
}

function DirectoryBody({
  state,
  copy,
  base,
  canWrite,
  searching,
  busy,
  onRetry,
  onMore,
  onEdit,
  onState,
}: {
  state: DirectoryState;
  copy: ContactMessages;
  base: string;
  canWrite: boolean;
  searching: boolean;
  busy: string | null;
  onRetry: () => void;
  onMore: () => void;
  onEdit: (id: string) => void;
  onState: (id: string, action: "archive" | "restore") => void;
}) {
  if (state.status === "loading") return <LoadingState label={copy.list.loading} />;
  if (state.status === "failed") {
    return (
      <ErrorState
        variant="error"
        live
        title={copy.failures.loadFailed}
        action={
          <Button type="button" intent="secondary" onClick={onRetry} data-retry>
            {copy.failures.retry}
          </Button>
        }
      />
    );
  }
  if (state.items.length === 0) {
    if (searching) return <EmptyState variant="no-results" title={copy.empty.noResultsTitle} description={copy.empty.noResultsBody} />;
    if (state.query.archived) return <EmptyState variant="no-results" title={copy.empty.archivedTitle} description={copy.empty.archivedBody} />;
    return <EmptyState variant="first-use" title={copy.empty.firstTitle} description={canWrite ? copy.empty.firstBody : copy.empty.firstBodyReadOnly} />;
  }

  const rowActions = (contact: ContactView) =>
    canWrite ? (
      <div className="flex flex-wrap gap-1" role="group" aria-label={fillText(copy.list.rowActions, { name: contact.displayName })}>
        {!contact.archived && (
          <Button type="button" intent="ghost" size="sm" iconStart={<Pencil aria-hidden />} loading={busy === contact.id} onClick={() => onEdit(contact.id)} data-row-edit>
            {copy.detail.edit}
            <span className="sr-only">: {contact.displayName}</span>
          </Button>
        )}
        <Button
          type="button"
          intent="ghost"
          size="sm"
          iconStart={contact.archived ? <ArchiveRestore aria-hidden /> : <Archive aria-hidden />}
          loading={busy === contact.id}
          onClick={() => onState(contact.id, contact.archived ? "restore" : "archive")}
          data-row-state={contact.archived ? "restore" : "archive"}
        >
          {contact.archived ? copy.detail.restore : copy.detail.archive}
          <span className="sr-only">: {contact.displayName}</span>
        </Button>
      </div>
    ) : null;

  const stateBadge = (contact: ContactView) => <Badge tone={contact.archived ? "neutral" : "success"}>{contact.archived ? copy.states.archived : copy.states.active}</Badge>;
  const nameLink = (contact: ContactView) => (
    <DsLink asChild variant="standalone" className="font-semibold [overflow-wrap:anywhere]">
      <Link href={`${base}/${contact.id}`} data-contact-link>
        {contact.displayName}
      </Link>
    </DsLink>
  );

  return (
    <div className="flex flex-col gap-4">
      {/* Tablet and desktop: a table. Mobile: one stacked entry per contact (320 px reflow). */}
      <div className="hidden tablet:block overflow-x-auto rounded-dr-lg border border-dr-border">
        <table className="w-full border-collapse text-start" data-contact-table>
          <caption className="sr-only">{copy.list.label}</caption>
          <thead className="bg-dr-subtle">
            <tr>
              {[copy.list.columns.name, copy.list.columns.type, copy.list.columns.email, copy.list.columns.locale, copy.list.columns.state, ...(canWrite ? [copy.list.columns.actions] : [])].map((heading) => (
                <th key={heading} scope="col" className="px-4 py-2 text-start type-label text-dr-muted">
                  {heading}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {state.items.map((contact) => (
              <tr key={contact.id} className="border-t border-dr-border align-top" data-contact-row={contact.id}>
                <th scope="row" className="max-w-64 px-4 py-3 text-start font-normal">
                  {nameLink(contact)}
                </th>
                <td className="px-4 py-3">{copy.types[contact.type]}</td>
                <td className="max-w-72 px-4 py-3 [overflow-wrap:anywhere]">{contact.email}</td>
                <td className="px-4 py-3">{copy.locales[contact.locale]}</td>
                <td className="whitespace-nowrap px-4 py-3">{stateBadge(contact)}</td>
                {canWrite && <td className="whitespace-nowrap px-4 py-2">{rowActions(contact)}</td>}
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <ul className="flex flex-col gap-3 tablet:hidden" aria-label={copy.list.label} data-contact-cards>
        {state.items.map((contact) => (
          <li key={contact.id} className="flex flex-col gap-2 rounded-dr-lg border border-dr-border bg-dr-surface p-4" data-contact-card={contact.id}>
            <div className="flex flex-wrap items-start justify-between gap-2">
              <span className="min-w-0">{nameLink(contact)}</span>
              {stateBadge(contact)}
            </div>
            <span className="text-dr-muted [overflow-wrap:anywhere]">{contact.email}</span>
            <span className="text-dr-muted">
              {copy.types[contact.type]} · {copy.locales[contact.locale]}
            </span>
            {rowActions(contact)}
          </li>
        ))}
      </ul>
      {state.status === "failedMore" && (
        <ErrorState
          variant="error"
          live
          title={copy.failures.loadMoreFailed}
          action={
            <Button type="button" intent="secondary" onClick={onMore} data-retry-more>
              {copy.failures.retry}
            </Button>
          }
        />
      )}
      {state.nextCursor !== null && state.status !== "failedMore" && (
        <div>
          <Button type="button" intent="secondary" loading={state.status === "loadingMore"} onClick={onMore} data-load-more>
            {state.status === "loadingMore" ? copy.list.loadingMore : copy.list.loadMore}
          </Button>
        </div>
      )}
    </div>
  );
}
