"use client";

import { Badge } from "@docrelay/ui/badge";
import { Button } from "@docrelay/ui/button";
import { EmptyState } from "@docrelay/ui/empty-state";
import { ErrorState } from "@docrelay/ui/error-state";
import { LoadingState } from "@docrelay/ui/loading-state";
import { PageHeader } from "@docrelay/ui/page-header";
import { Tab, TabList, TabPanel, Tabs } from "@docrelay/ui/tabs";
import { TextField } from "@docrelay/ui/text-field";
import { Pencil, Plus, RefreshCw } from "lucide-react";
import Link from "next/link";
import { useCallback, useEffect, useRef, useState } from "react";

import { fillText, goToSignIn } from "../../lib/contacts/text.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { TemplateMessages } from "../../lib/i18n/messages/templates.ts";
import { templateFailureText } from "../../lib/templates/failureText.ts";
import { acceptFailure, acceptPage, initialLibrary, LIBRARY_PAGE_SIZE, startMore, startQuery, statusFilter, type LibraryQuery, type LibraryState } from "../../lib/templates/library.ts";
import { createTemplateApi, type TemplateView } from "../../lib/templates/templateApi.ts";

const SEARCH_DELAY_MS = 300;
const VISIBLE_PANEL = "[data-template-library] [role=tabpanel]:not([hidden])";

/*
 * BUS-11 template library (T02-T02; T02 design §13). The server is the only source of what is listed: search and the
 * archived view are API parameters (never client-side filters), no total is shown, and pages are merged by id with a
 * generation guard (lib/templates/library.ts). Cards show the name, description and status; writers (Owner, Admin,
 * Member) get "New template" and "Edit". Not shown (CF-9, OD-T02-12): categories, sorting, requirement counts, dates,
 * starter templates, "Use template", duplicate, archive. Keyed by workspace in page.tsx.
 */
export function TemplateLibrary({ locale, workspaceId, canWrite, copy }: { locale: Locale; workspaceId: string; canWrite: boolean; copy: TemplateMessages }) {
  const [api] = useState(() => createTemplateApi(workspaceId));
  const [state, setState] = useState<LibraryState>(() => initialLibrary());
  const [searchText, setSearchText] = useState("");
  const controller = useRef<AbortController | null>(null);
  const focusFrom = useRef<number | null>(null);
  const generationRef = useRef(state.generation);
  const stateRef = useRef(state);
  useEffect(() => {
    stateRef.current = state;
  }, [state]);

  const load = useCallback(
    async (generation: number, query: LibraryQuery, cursor: string | null) => {
      controller.current?.abort();
      const abort = new AbortController();
      controller.current = abort;
      const result = await api.page({ search: query.search, status: statusFilter(query) }, cursor, LIBRARY_PAGE_SIZE, locale, abort.signal);
      if (abort.signal.aborted) return;
      if (result.ok) setState((current) => acceptPage(current, generation, result.value, cursor !== null));
      else if (result.failure.kind === "unauthenticated") goToSignIn(locale);
      else setState((current) => acceptFailure(current, generation, cursor !== null, result.failure));
    },
    [api, locale],
  );

  const run = useCallback(
    (query: LibraryQuery) => {
      focusFrom.current = null;
      const generation = ++generationRef.current;
      setState((current) => startQuery(current, query, generation));
      void load(generation, query, null);
    },
    [load],
  );

  useEffect(() => {
    void load(stateRef.current.generation, stateRef.current.query, null);
    return () => controller.current?.abort();
  }, [load]);

  useEffect(() => {
    if (searchText === stateRef.current.query.search) return;
    const timer = setTimeout(() => run({ ...stateRef.current.query, search: searchText }), SEARCH_DELAY_MS);
    return () => clearTimeout(timer);
  }, [searchText, run]);

  // "Show more": focus moves to the first newly shown card (the button disappears on the last page), or to the retry.
  useEffect(() => {
    const index = focusFrom.current;
    if (index === null || state.status === "loadingMore") return;
    focusFrom.current = null;
    if (state.status === "failedMore") {
      document.querySelector<HTMLElement>("[data-template-library] [data-retry-more]")?.focus();
      return;
    }
    if (state.status !== "ready") return;
    const headings = [...document.querySelectorAll<HTMLElement>(`${VISIBLE_PANEL} [data-template-card] [data-template-name]`)];
    headings[index]?.focus();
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
  const base = `/${locale}/w/${workspaceId}/templates`;
  const status = state.status !== "ready" ? "" : state.items.length === 1 ? copy.list.shownOne : fillText(copy.list.shown, { count: state.items.length });

  return (
    <div className="flex flex-col gap-6" data-template-library>
      <PageHeader
        title={copy.title}
        description={copy.description}
        actions={
          canWrite ? (
            <Button asChild>
              <Link href={`${base}/new`} data-new-template>
                <Plus aria-hidden className="size-4" />
                {copy.add}
              </Link>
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
              data-template-search
            />
          </form>
          <Button type="button" intent="secondary" iconStart={<RefreshCw aria-hidden />} onClick={() => run(state.query)} data-refresh>
            {copy.list.refresh}
          </Button>
        </div>
        <p className="sr-only" role="status" aria-live="polite">
          {status}
        </p>
        {(["active", "archived"] as const).map((value) => (
          <TabPanel key={value} value={value}>
            <LibraryBody state={state} copy={copy} base={base} canWrite={canWrite} onRetry={() => run(state.query)} onMore={loadMore} />
          </TabPanel>
        ))}
      </Tabs>
    </div>
  );
}

function LibraryBody({ state, copy, base, canWrite, onRetry, onMore }: { state: LibraryState; copy: TemplateMessages; base: string; canWrite: boolean; onRetry: () => void; onMore: () => void }) {
  if (state.status === "loading") return <LoadingState label={copy.list.loading} />;
  if (state.status === "failed") {
    return (
      <ErrorState
        variant="error"
        live
        title={listFailureText(state, copy, copy.failures.listFailed)}
        action={
          <Button type="button" intent="secondary" onClick={onRetry} data-retry>
            {copy.failures.retry}
          </Button>
        }
      />
    );
  }
  if (state.items.length === 0) {
    if (state.query.search.trim() !== "") return <EmptyState variant="no-results" title={copy.empty.noResultsTitle} description={copy.empty.noResultsBody} />;
    if (state.query.archived) return <EmptyState variant="no-results" title={copy.empty.archivedTitle} description={copy.empty.archivedBody} />;
    return <EmptyState variant="first-use" title={copy.empty.firstTitle} description={canWrite ? copy.empty.firstBody : copy.empty.firstBodyReadOnly} />;
  }
  return (
    <div className="flex flex-col gap-4">
      <ul className="grid gap-4 tablet:grid-cols-2 desktop:grid-cols-3" aria-label={copy.list.label}>
        {state.items.map((template) => (
          <TemplateCard key={template.id} template={template} copy={copy} href={`${base}/${template.id}/edit`} canWrite={canWrite} />
        ))}
      </ul>
      {state.status === "failedMore" && (
        <ErrorState
          variant="error"
          live
          title={listFailureText(state, copy, copy.failures.loadMoreFailed)}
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

/** A list failure in list words; only the outcomes that tell the user what to do are worded specifically. */
function listFailureText(state: LibraryState, copy: TemplateMessages, generic: string): string {
  const kind = state.failure?.kind;
  return state.failure !== undefined && (kind === "rateLimited" || kind === "unavailable" || kind === "sessionExpired") ? templateFailureText(state.failure, "load", copy.failures) : generic;
}

const TONE = { draft: "info", published: "success", archived: "neutral" } as const;

function TemplateCard({ template, copy, href, canWrite }: { template: TemplateView; copy: TemplateMessages; href: string; canWrite: boolean }) {
  const editable = canWrite && template.status !== "archived";
  return (
    <li className="flex min-w-0 flex-col gap-3 rounded-dr-lg border border-dr-border bg-dr-surface p-4 tablet:p-5" data-template-card={template.id}>
      <div className="flex flex-wrap items-start justify-between gap-2">
        <h2 className="min-w-0 type-section [overflow-wrap:anywhere]" dir="auto" tabIndex={-1} data-template-name>
          {template.name}
        </h2>
        <Badge tone={TONE[template.status]}>{copy.status[template.status]}</Badge>
      </div>
      <p className={template.description ? "[overflow-wrap:anywhere] line-clamp-3" : "text-dr-muted"} dir="auto">
        {template.description ?? copy.list.noDescription}
      </p>
      {editable && (
        <div className="mt-auto">
          <Button asChild intent="secondary">
            <Link href={href} data-template-edit>
              <Pencil aria-hidden className="size-4" />
              {copy.list.edit}
              <span className="sr-only">: <bdi>{template.name}</bdi></span>
            </Link>
          </Button>
        </div>
      )}
    </li>
  );
}
