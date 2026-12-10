"use client";

import { Button } from "@docrelay/ui/button";
import { useRef, useState } from "react";

import type { Locale } from "../../lib/i18n/locales.ts";
import type { MembershipRole } from "../../lib/guards/types.ts";
import type { WorkspaceMessages } from "../../lib/i18n/messages/workspaces.ts";
import { createWorkspaceApi } from "../../lib/workspaces/workspaceApi.ts";

export interface ListedWorkspace {
  id: string;
  name: string;
  role: MembershipRole;
}

/*
 * The caller's authorized workspaces (AUTH-04 selection). Entries come only from the API's directory (the server's first page,
 * then "show more" pages through the same-origin gateway). Each entry is a plain link: opening a workspace is a full document
 * load, so no client state of another workspace can carry over, and the workspace page authorizes again on the server.
 * Nothing is remembered (owner decision D-12).
 */
export function WorkspaceList({
  locale,
  initial,
  nextCursor,
  roleLabels,
  copy,
}: {
  locale: Locale;
  initial: readonly ListedWorkspace[];
  nextCursor: string | null;
  roleLabels: Record<MembershipRole, string>;
  copy: WorkspaceMessages["selection"];
}) {
  const [api] = useState(() => createWorkspaceApi());
  const [items, setItems] = useState<readonly ListedWorkspace[]>(initial);
  const [cursor, setCursor] = useState(nextCursor);
  const [loading, setLoading] = useState(false);
  const [failed, setFailed] = useState(false);
  const inFlight = useRef(false);

  async function loadMore() {
    if (cursor === null || inFlight.current) return;
    inFlight.current = true;
    setLoading(true);
    setFailed(false);
    const page = await api.page(cursor, locale);
    if ("items" in page) {
      const known = new Set(items.map((item) => item.id));
      setItems([...items, ...page.items.filter((item) => item.status === "active" && !known.has(item.id)).map(({ id, name, role }) => ({ id, name, role }))]);
      setCursor(page.nextCursor);
    } else if (page.kind === "unauthenticated") {
      // eslint-disable-next-line @next/next/no-location-assign-relative-destination
      window.location.assign(`/${locale}/login?reason=expired`);
      return;
    } else {
      setFailed(true);
    }
    inFlight.current = false;
    setLoading(false);
  }

  return (
    <div className="flex flex-col gap-4">
      <ul aria-label={copy.listLabel} className="flex flex-col divide-y divide-dr-border rounded-dr-lg border border-dr-border bg-dr-surface" data-workspace-list>
        {items.map((item) => (
          <li key={item.id} className="flex flex-wrap items-center justify-between gap-3 px-4 py-3">
            <span className="flex min-w-0 flex-col">
              <span className="type-label [overflow-wrap:anywhere]">{item.name}</span>
              <span className="type-caption text-dr-muted">{roleLabels[item.role]}</span>
            </span>
            {/* A plain link (full load, no prefetch): no state of one workspace survives into another. */}
            <a
              href={`/${locale}/w/${item.id}`}
              className="inline-flex min-h-11 items-center rounded-dr-md px-3 font-semibold text-dr-link underline-offset-4 hover:underline focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-dr-focus"
              data-open-workspace={item.id}
            >
              {copy.open}
              <span className="sr-only"> {item.name}</span>
            </a>
          </li>
        ))}
      </ul>
      {cursor !== null && (
        <Button type="button" intent="secondary" loading={loading} onClick={loadMore} data-load-more>
          {copy.loadMore}
        </Button>
      )}
      <p role="status" className="type-caption text-dr-error">
        {failed ? copy.loadFailed : ""}
      </p>
    </div>
  );
}
