"use client";

import { Badge, type BadgeTone } from "@docrelay/ui/badge";
import { Button } from "@docrelay/ui/button";
import { IconButton } from "@docrelay/ui/icon-button";
import { EmptyState } from "@docrelay/ui/empty-state";
import { ErrorState } from "@docrelay/ui/error-state";
import { LoadingState } from "@docrelay/ui/loading-state";
import { PageHeader } from "@docrelay/ui/page-header";
import { Select } from "@docrelay/ui/select";
import { TextField } from "@docrelay/ui/text-field";
import { Ban, CircleAlert, CircleCheck, Copy, RefreshCw } from "lucide-react";
import { useCallback, useEffect, useRef, useState, type FormEvent, type ReactElement, type SVGProps } from "react";

import { createActivityApi } from "../../lib/activity/activityApi.ts";
import {
  acceptFailure, acceptPage, actorLabelKey, filterProblem, initialActivity, isFiltered, NO_FILTER, shortId, startMore, startQuery,
  type ActivityEntry, type ActivityFilter, type ActivityState,
} from "../../lib/activity/activityLog.ts";
import { AUDIT_ACTION_CODES, isAuditActionCode, isAuditResourceType, type AuditOutcome } from "../../lib/activity/catalog.ts";
import { fillText, goToSignIn } from "../../lib/contacts/text.ts";
import { formatDateTime } from "../../lib/i18n/format.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { ActivityMessages } from "../../lib/i18n/messages/activity.ts";

/** Radix Select needs a non-empty value for "every action". */
const ALL_ACTIONS = "all";

const OUTCOME: Record<AuditOutcome, { tone: BadgeTone; icon: ReactElement<SVGProps<SVGSVGElement>> }> = {
  success: { tone: "success", icon: <CircleCheck aria-hidden /> },
  denied: { tone: "warning", icon: <Ban aria-hidden /> },
  failure: { tone: "error", icon: <CircleAlert aria-hidden /> },
};

/*
 * BUS-14 activity log (U01-T02; design U01 §5.7). Read only: no control changes anything. The server is the only source of
 * what is listed: the action and the date range are API parameters, never client-side filters, and no total is shown.
 * State follows lib/activity/activityLog.ts: every query has a generation, an older answer is dropped and its request
 * aborted, pages are merged by entry id. Times are shown in the workspace time zone, and the date filter's days are that
 * zone's days. The component is keyed by workspace (page.tsx), so nothing survives a change of workspace.
 */
export function ActivityLog({
  locale,
  workspaceId,
  timeZone,
  currentUserId,
  copy,
}: {
  locale: Locale;
  workspaceId: string;
  timeZone: string;
  currentUserId: string;
  copy: ActivityMessages;
}) {
  const [api] = useState(() => createActivityApi(workspaceId, timeZone));
  const [state, setState] = useState<ActivityState>(() => initialActivity());
  const [draft, setDraft] = useState<ActivityFilter>(NO_FILTER);
  const [problem, setProblem] = useState<ReturnType<typeof filterProblem>>(null);
  const [notice, setNotice] = useState("");
  const controller = useRef<AbortController | null>(null);
  // The index of the first entry a "Show more" will add, while that request runs (focus moves there afterwards).
  const focusFrom = useRef<number | null>(null);
  // A "Try again" removes its own button: focus then moves to the results region once the answer is shown.
  const focusResults = useRef(false);
  const noticeTimer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const generationRef = useRef(state.generation);
  const stateRef = useRef(state);
  useEffect(() => {
    stateRef.current = state;
  }, [state]);

  const load = useCallback(
    async (generation: number, filter: ActivityFilter, cursor: string | null) => {
      controller.current?.abort();
      const abort = new AbortController();
      controller.current = abort;
      const result = await api.page(filter, cursor, locale, abort.signal);
      if (abort.signal.aborted) return;
      if (result.ok) {
        setState((current) => acceptPage(current, generation, result.value, cursor !== null));
      } else if (result.failure.kind === "unauthenticated") {
        goToSignIn(locale);
      } else {
        const failure = result.failure.kind;
        const kind = failure === "forbidden" || failure === "notFound" || failure === "invalidCursor" ? failure : "other";
        setState((current) => acceptFailure(current, generation, cursor !== null, kind));
      }
    },
    [api, locale],
  );

  const run = useCallback(
    (filter: ActivityFilter) => {
      focusFrom.current = null;
      announce("");
      const generation = ++generationRef.current;
      setState((current) => startQuery(current, filter, generation));
      void load(generation, filter, null);
    },
    [load],
  );

  // First page; aborted (and the pending announcement dropped) on unmount.
  useEffect(() => {
    void load(stateRef.current.generation, stateRef.current.filter, null);
    return () => {
      controller.current?.abort();
      if (noticeTimer.current !== null) clearTimeout(noticeTimer.current);
    };
  }, [load]);

  // After "Try again": focus moves to the results region when the answer (or the next failure) is shown.
  useEffect(() => {
    if (!focusResults.current || state.status === "loading") return;
    focusResults.current = false;
    document.querySelector<HTMLElement>("[data-activity-log] [data-activity-results]")?.focus();
  }, [state.status]);

  // "Show more": focus moves to the first newly shown entry (the button disappears on the last page); on failure, to retry;
  // when access is refused, to the results region (the list and the button are gone).
  useEffect(() => {
    const index = focusFrom.current;
    if (index === null || state.status === "loadingMore") return;
    focusFrom.current = null;
    if (state.status === "forbidden") {
      document.querySelector<HTMLElement>("[data-activity-log] [data-activity-results]")?.focus();
      return;
    }
    if (state.status === "failedMore") {
      document.querySelector<HTMLElement>("[data-activity-log] [data-retry-more]")?.focus();
      return;
    }
    if (state.status !== "ready") return;
    const entries = [...document.querySelectorAll<HTMLElement>("[data-activity-log] [data-entry-focus]")].filter((element) => element.offsetParent !== null);
    entries[index]?.focus();
  }, [state.status, state.items.length]);

  function apply(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    // A partly typed date has an empty value; the browser reports it as bad input, so it is never read as "no filter".
    const partial = (selector: string) => event.currentTarget.querySelector<HTMLInputElement>(selector)?.validity.badInput === true;
    const next: ReturnType<typeof filterProblem> = partial("[data-filter-from]")
      ? { field: "fromDay", kind: "invalidDate" }
      : partial("[data-filter-to]") ? { field: "toDay", kind: "invalidDate" } : filterProblem(draft);
    setProblem(next);
    if (next === null) run(draft);
  }

  function retry() {
    focusResults.current = true;
    run(stateRef.current.filter);
  }

  /** Polite announcements: cleared first, so the same message (a second copy) is announced again. */
  function announce(text: string) {
    if (noticeTimer.current !== null) clearTimeout(noticeTimer.current);
    setNotice("");
    if (text !== "") noticeTimer.current = setTimeout(() => setNotice(text), 100);
  }

  function editDay(field: "fromDay" | "toDay", value: string) {
    setDraft((current) => ({ ...current, [field]: value }));
    setProblem(null);
  }

  function clear() {
    setDraft(NO_FILTER);
    setProblem(null);
    run(NO_FILTER);
  }

  function loadMore() {
    const current = stateRef.current;
    const next = startMore(current);
    if (next === current || current.nextCursor === null) return;
    focusFrom.current = document.activeElement?.closest("[data-load-more], [data-retry-more]") ? current.items.length : null;
    setState(next);
    void load(next.generation, next.filter, current.nextCursor);
  }

  async function copyId(id: string) {
    try {
      await navigator.clipboard.writeText(id);
      announce(copy.correlation.copied);
    } catch {
      announce(copy.correlation.copyFailed);
    }
  }

  const plural = new Intl.PluralRules(locale).select(state.items.length) === "one" ? "one" : "other";
  const status = state.status === "ready" ? fillText(copy.list.shown[plural], { count: state.items.length }) : "";
  const problemText = problem === null ? undefined : copy.filters[problem.kind];

  return (
    <div className="flex flex-col gap-6" data-activity-log>
      <PageHeader title={copy.heading} description={copy.intro} />
      <form className="flex flex-col gap-3" aria-label={copy.filters.label} onSubmit={apply} noValidate data-activity-filters>
        <div className="flex flex-wrap items-start gap-3">
          <div className="min-w-0 flex-1 basis-56">
            <Select
              label={copy.filters.action}
              options={[
                { value: ALL_ACTIONS, label: copy.filters.allActions },
                ...AUDIT_ACTION_CODES.map((code) => ({ value: code, label: copy.actions[code] })),
              ]}
              value={draft.action === "" ? ALL_ACTIONS : draft.action}
              onValueChange={(value) => setDraft((current) => ({ ...current, action: value === ALL_ACTIONS ? "" : value }))}
            />
          </div>
          <div className="min-w-0 basis-40">
            <TextField
              label={copy.filters.from}
              type="date"
              value={draft.fromDay}
              error={problem?.field === "fromDay" ? problemText : undefined}
              onChange={(event) => editDay("fromDay", event.target.value)}
              data-filter-from
            />
          </div>
          <div className="min-w-0 basis-40">
            <TextField
              label={copy.filters.to}
              type="date"
              value={draft.toDay}
              error={problem?.field === "toDay" ? problemText : undefined}
              onChange={(event) => editDay("toDay", event.target.value)}
              data-filter-to
            />
          </div>
        </div>
        <p className="type-caption text-dr-muted" data-filter-zone>
          {fillText(copy.filters.datesHint, { timeZone: timeZone.replaceAll("_", " ") })}
        </p>
        <div className="flex flex-wrap gap-3">
          <Button type="submit" data-filter-apply>
            {copy.filters.apply}
          </Button>
          {(isFiltered(state.filter) || isFiltered(draft)) && (
            <Button type="button" intent="secondary" onClick={clear} data-filter-clear>
              {copy.filters.clear}
            </Button>
          )}
          <Button type="button" intent="ghost" iconStart={<RefreshCw aria-hidden />} onClick={() => run(state.filter)} data-refresh>
            {copy.list.refresh}
          </Button>
        </div>
      </form>
      <p className="sr-only" role="status" aria-live="polite" data-list-status>
        {status}
      </p>
      <p className="sr-only" role="status" aria-live="polite" data-copy-status>
        {notice}
      </p>
      <div tabIndex={-1} className="outline-none" data-activity-results>
        <ActivityBody
          state={state}
          copy={copy}
          locale={locale}
          timeZone={timeZone}
          currentUserId={currentUserId}
          onRetry={retry}
          onMore={state.restart ? retry : loadMore}
          onCopy={copyId}
        />
      </div>
    </div>
  );
}

function IdDisclosure({ id, label }: { id: string; label: string }) {
  return (
    <details className="inline-block align-top" data-id-disclosure>
      <summary className="cursor-pointer rounded-dr-sm font-mono text-dr-muted focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-dr-focus">
        {shortId(id)}…<span className="sr-only">, {label}</span>
      </summary>
      <code className="block font-mono text-sm [overflow-wrap:anywhere]">{id}</code>
    </details>
  );
}

function ActivityBody({
  state,
  copy,
  locale,
  timeZone,
  currentUserId,
  onRetry,
  onMore,
  onCopy,
}: {
  state: ActivityState;
  copy: ActivityMessages;
  locale: Locale;
  timeZone: string;
  currentUserId: string;
  onRetry: () => void;
  onMore: () => void;
  onCopy: (id: string) => void;
}) {
  if (state.status === "loading") return <LoadingState label={copy.list.loading} />;
  if (state.status === "forbidden") return <EmptyState variant="no-access" title={copy.failures.forbidden} />;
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
    return isFiltered(state.filter)
      ? <EmptyState variant="no-results" title={copy.empty.noResultsTitle} description={copy.empty.noResultsBody} />
      : <EmptyState variant="first-use" title={copy.empty.firstTitle} description={copy.empty.firstBody} />;
  }

  const time = (entry: ActivityEntry) => <time dateTime={entry.occurredAt}>{formatDateTime(entry.occurredAt, locale, timeZone)}</time>;
  const action = (entry: ActivityEntry) => (isAuditActionCode(entry.action) ? copy.actions[entry.action] : copy.actionFallback);
  const actor = (entry: ActivityEntry) => {
    const key = actorLabelKey(entry, currentUserId);
    return (
      <span className="flex flex-col gap-1" data-actor={key}>
        <span>{key === "you" ? copy.actor.you : copy.actor.types[key]}</span>
        {entry.actorId === null ? <span className="text-dr-muted">{copy.actor.none}</span> : <IdDisclosure id={entry.actorId} label={copy.actor.fullId} />}
      </span>
    );
  };
  const resource = (entry: ActivityEntry) => (
    <span className="flex flex-col gap-1">
      <span>{isAuditResourceType(entry.resourceType) ? copy.resource.types[entry.resourceType] : copy.resource.fallback}</span>
      {entry.resourceId === null ? <span className="text-dr-muted">{copy.actor.none}</span> : <IdDisclosure id={entry.resourceId} label={copy.resource.fullId} />}
    </span>
  );
  const outcome = (entry: ActivityEntry) => (
    <span className="flex flex-col items-start gap-1">
      <Badge tone={OUTCOME[entry.outcome].tone} icon={OUTCOME[entry.outcome].icon} data-outcome={entry.outcome}>
        {copy.outcomes[entry.outcome]}
      </Badge>
      {entry.reasonCode !== undefined && <span className="type-caption text-dr-muted">{fillText(copy.reason, { code: entry.reasonCode })}</span>}
    </span>
  );
  const correlation = (entry: ActivityEntry) => (
    <span className="flex items-center gap-1">
      <code className="font-mono text-sm text-dr-muted">{shortId(entry.correlationId)}…</code>
      <IconButton
        size="sm"
        icon={<Copy />}
        label={fillText(copy.correlation.copy, { id: entry.correlationId })}
        onClick={() => onCopy(entry.correlationId)}
        data-entry-focus
        data-copy-correlation={entry.correlationId}
      />
    </span>
  );

  return (
    <div className="flex flex-col gap-4">
      {/* Tablet and desktop: a table. Mobile: one stacked entry per row (320 px reflow). */}
      <div className="hidden tablet:block overflow-x-auto rounded-dr-lg border border-dr-border">
        <table className="w-full border-collapse text-start" data-activity-table>
          <caption className="sr-only">{copy.list.label}</caption>
          <thead className="bg-dr-subtle">
            <tr>
              {[copy.list.columns.time, copy.list.columns.action, copy.list.columns.actor, copy.list.columns.resource, copy.list.columns.outcome, copy.list.columns.correlation].map((heading) => (
                <th key={heading} scope="col" className="px-4 py-2 text-start type-label text-dr-muted">
                  {heading}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {state.items.map((entry) => (
              <tr key={entry.id} className="border-t border-dr-border align-top" data-activity-row={entry.id} data-action={entry.action}>
                <td className="whitespace-nowrap px-4 py-3">{time(entry)}</td>
                <th scope="row" className="px-4 py-3 text-start font-normal">
                  {action(entry)}
                </th>
                <td className="px-4 py-3">{actor(entry)}</td>
                <td className="px-4 py-3">{resource(entry)}</td>
                <td className="px-4 py-3">{outcome(entry)}</td>
                <td className="whitespace-nowrap px-4 py-2">{correlation(entry)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <ul className="flex flex-col gap-3 tablet:hidden" aria-label={copy.list.label} data-activity-cards>
        {state.items.map((entry) => (
          <li key={entry.id} className="flex flex-col gap-2 rounded-dr-lg border border-dr-border bg-dr-surface p-4" data-activity-card={entry.id}>
            <div className="flex flex-wrap items-start justify-between gap-2">
              <span className="font-semibold">{action(entry)}</span>
              {outcome(entry)}
            </div>
            <span className="text-dr-muted">{time(entry)}</span>
            <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1">
              <dt className="text-dr-muted">{copy.list.columns.actor}</dt>
              <dd className="min-w-0">{actor(entry)}</dd>
              <dt className="text-dr-muted">{copy.list.columns.resource}</dt>
              <dd className="min-w-0">{resource(entry)}</dd>
              <dt className="text-dr-muted">{copy.list.columns.correlation}</dt>
              <dd className="min-w-0">{correlation(entry)}</dd>
            </dl>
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
