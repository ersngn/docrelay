"use client";

import { Badge } from "@docrelay/ui/badge";
import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { useState } from "react";

import type { AccountApi, SessionView } from "../../lib/account/accountApi.ts";
import { failureText } from "../../lib/auth/failureText.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { AccountMessages } from "../../lib/i18n/messages/account.ts";
import type { AuthMessages } from "../../lib/i18n/messages/auth.ts";

/*
 * BUS-17 sessions (I04-T02; design note I04 §5.12): the caller's own valid business sessions, newest first, the current
 * one marked. "Sign out" revokes one: revoking this device's session ends it (the API cleared the cookie) and the page
 * loads sign-in; a 404 means it had already ended — said so, and the list reloads. Only dates are shown: the API keeps no
 * device, address or location data (privacy by design).
 */
export function SessionList({
  locale,
  api,
  items,
  nextCursor,
  loadingMore,
  copy,
  formError,
  onReload,
  onLoadMore,
  onSessionEnded,
}: {
  locale: Locale;
  api: AccountApi;
  items: SessionView[];
  nextCursor: string | null;
  loadingMore: boolean;
  copy: AccountMessages;
  formError: AuthMessages["formError"];
  onReload: (announcement: string | null) => void;
  onLoadMore: () => void;
  onSessionEnded: () => void;
}) {
  const [pending, setPending] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const date = new Intl.DateTimeFormat(locale === "tr" ? "tr-TR" : "en-GB", { dateStyle: "medium", timeStyle: "short" });

  async function revoke(session: SessionView) {
    if (pending !== null) return;
    setPending(session.id);
    setError(null);
    const result = await api.revokeSession(session.id, locale);
    setPending(null);
    if (result.ok) {
      if (session.current) return onSessionEnded();
      return onReload(copy.sessions.signedOut);
    }
    const failure = result.failure;
    if (failure.kind === "unauthenticated") return onSessionEnded();
    if (failure.kind === "notFound") return onReload(copy.sessions.alreadyGone);
    setError(failure.kind === "validation" || failure.kind === "forbidden" || failure.kind === "conflict" || failure.kind === "wrongFactor" ? formError.unexpected : failureText(failure, formError));
  }

  return (
    <section aria-labelledby="sessions-heading" className="flex flex-col gap-4 rounded-dr-lg border border-dr-border bg-dr-surface p-4 tablet:p-6" data-session-list>
      <div className="flex flex-col gap-1">
        <h2 id="sessions-heading" className="type-section">
          {copy.sessions.heading}
        </h2>
        <p className="type-body text-dr-muted">{copy.sessions.intro}</p>
      </div>
      {error !== null && (
        <Banner tone="error" title={formError.title}>
          {error}
        </Banner>
      )}
      <ul className="flex flex-col divide-y divide-dr-border">
        {items.map((session) => {
          const started = date.format(new Date(session.createdAt));
          return (
            <li key={session.id} className="flex flex-wrap items-center justify-between gap-3 py-3" data-session={session.current ? "current" : "other"}>
              <div className="flex flex-col gap-1">
                <span className="type-body">
                  {copy.sessions.started.replace("{date}", started)} {session.current && <Badge tone="info">{copy.sessions.current}</Badge>}
                </span>
                <span className="type-caption text-dr-muted">{copy.sessions.ends.replace("{date}", date.format(new Date(session.expiresAt)))}</span>
              </div>
              <Button
                type="button"
                intent="secondary"
                size="sm"
                loading={pending === session.id}
                disabled={pending !== null && pending !== session.id}
                aria-label={copy.sessions.signOutLabel.replace("{date}", started)}
                onClick={() => void revoke(session)}
              >
                {copy.sessions.signOut}
              </Button>
            </li>
          );
        })}
      </ul>
      {items.length <= 1 && nextCursor === null && <p className="type-caption text-dr-muted">{copy.sessions.empty}</p>}
      {nextCursor !== null && (
        <div>
          <Button type="button" intent="ghost" size="sm" loading={loadingMore} onClick={onLoadMore}>
            {copy.sessions.loadMore}
          </Button>
        </div>
      )}
    </section>
  );
}
