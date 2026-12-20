"use client";

import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { useCallback, useEffect, useRef, useState } from "react";

import { createAccountApi, type SessionView } from "../../lib/account/accountApi.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { AccountMessages } from "../../lib/i18n/messages/account.ts";
import type { AuthMessages } from "../../lib/i18n/messages/auth.ts";
import { MfaSettings } from "./MfaSettings.tsx";
import { SessionList } from "./SessionList.tsx";

type State =
  | { kind: "loading" }
  | { kind: "unavailable" }
  | { kind: "ready"; enabled: boolean; sessions: SessionView[]; nextCursor: string | null };

/*
 * BUS-17 account security, the user part (I04-T02). Reads the MFA status and the first page of sessions in the browser
 * through the same-origin gateway (the page's server guard has already required a session). Every change reloads both,
 * and its result is announced once in a polite live region. When the API answers 401 — this browser's session was
 * revoked, rotated by another tab, idle or expired — the sign-in page is loaded in full, with this page to return to.
 */
export function AccountSecurity({ locale, copy, formError }: { locale: Locale; copy: AccountMessages; formError: AuthMessages["formError"] }) {
  const [api] = useState(() => createAccountApi());
  const [state, setState] = useState<State>({ kind: "loading" });
  const [announcement, setAnnouncement] = useState("");
  const generation = useRef(0);

  const sessionEnded = useCallback(() => {
    // A full load on purpose: nothing of the signed-in page stays in memory.
    // eslint-disable-next-line @next/next/no-location-assign-relative-destination
    window.location.assign(`/${locale}/login?reason=expired&returnTo=${encodeURIComponent(`/${locale}/account`)}`);
  }, [locale]);

  const fetchBoth = useCallback(() => Promise.all([api.mfaStatus(locale), api.sessions(locale)]), [api, locale]);

  const apply = useCallback(
    ([status, sessions]: Awaited<ReturnType<typeof fetchBoth>>, message: string | null) => {
      const failures = [status, sessions].flatMap((result) => (result.ok ? [] : [result.failure]));
      if (failures.some((failure) => failure.kind === "unauthenticated")) return sessionEnded();
      if (!status.ok || !sessions.ok) return setState({ kind: "unavailable" });
      setState({ kind: "ready", enabled: status.value.enabled, sessions: sessions.value.items, nextCursor: sessions.value.nextCursor });
      if (message !== null) setAnnouncement(message);
    },
    [sessionEnded],
  );

  /** Reloads both after a change (or a retry); an older reload that answers later is ignored. */
  function load(message: string | null) {
    const current = ++generation.current;
    void fetchBoth().then((results) => {
      if (current === generation.current) apply(results, message);
    });
  }

  useEffect(() => {
    const current = ++generation.current;
    void fetchBoth().then((results) => {
      if (current === generation.current) apply(results, null);
    });
    return () => {
      generation.current += 1; // unmounted: drop any answer still in flight
    };
  }, [fetchBoth, apply]);

  async function loadMore() {
    if (state.kind !== "ready" || state.nextCursor === null) return;
    const current = generation.current;
    const page = await api.sessions(locale, state.nextCursor);
    if (current !== generation.current) return;
    if (!page.ok) return page.failure.kind === "unauthenticated" ? sessionEnded() : setState({ kind: "unavailable" });
    setState({ ...state, sessions: [...state.sessions, ...page.value.items], nextCursor: page.value.nextCursor });
  }

  return (
    <div className="flex flex-col gap-6" data-account-security>
      <p role="status" aria-live="polite" className="sr-only">
        {announcement}
      </p>
      {/* Visible copy of the announcement; the persistent live region above is the one read out. */}
      {announcement !== "" && <Banner tone="success" live="off" title={announcement} />}
      {state.kind === "loading" && <p className="type-body text-dr-muted">{copy.loading}</p>}
      {state.kind === "unavailable" && (
        <Banner tone="error" title={copy.unavailable}>
          <Button
            type="button"
            intent="secondary"
            size="sm"
            onClick={() => {
              setState({ kind: "loading" });
              load(null);
            }}
          >
            {copy.retry}
          </Button>
        </Banner>
      )}
      {state.kind === "ready" && (
        <>
          <MfaSettings
            locale={locale}
            api={api}
            enabled={state.enabled}
            copy={copy}
            formError={formError}
            onChanged={(message) => load(message)}
            onSessionEnded={sessionEnded}
          />
          <SessionList
            locale={locale}
            api={api}
            items={state.sessions}
            nextCursor={state.nextCursor}
            copy={copy}
            formError={formError}
            onReload={(message) => load(message)}
            onLoadMore={() => void loadMore()}
            onSessionEnded={sessionEnded}
          />
        </>
      )}
    </div>
  );
}
