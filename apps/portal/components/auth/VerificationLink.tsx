"use client";

import { createContext, Fragment, useCallback, useContext, useEffect, useRef, useState, type ReactNode } from "react";

import { linkFragment, readLinkToken } from "../../lib/auth/verificationLink.ts";
import { LocaleSwitchFragmentContext } from "../LocaleSwitch.tsx";

/*
 * Holds the token of the verification link (/{locale}/verify-email#token=…) for the page.
 *
 * The token is read from the address, then removed from the address bar, the history entry and the router's own
 * record of the address, and kept in memory only: never in storage, the DOM or a log. Reading the address is not a
 * request, so opening the link changes nothing on the server. A link opened again in the same tab (only the fragment
 * changes, so the page does not reload) starts a fresh form with the new token. A language switch gets the token as an
 * explicit fragment for the same page in the other language; once the token was used or rejected, it is discarded.
 * While registration is closed (`closed`), the link is removed from the address and not kept at all.
 */
export type VerificationLinkState = { status: "reading" } | { status: "missing" } | { status: "present"; token: string };

/** `discard(token)` forgets that token; a newer link that arrived meanwhile is kept. */
const VerificationLinkContext = createContext<{ link: VerificationLinkState; discard: (token: string) => void }>({
  link: { status: "reading" },
  discard: () => {},
});

export function useVerificationLink() {
  return useContext(VerificationLinkContext);
}

/**
 * Removes the fragment from the address. A null history state lets the router's patched replaceState take the new
 * address as its own, so a later router refresh cannot write the token back.
 */
function removeFragmentFromAddress() {
  if (window.location.hash === "") return;
  window.history.replaceState(null, "", window.location.pathname + window.location.search);
}

export function VerificationLink({ children, closed = false }: { children: ReactNode; closed?: boolean }) {
  const [link, setLink] = useState<VerificationLinkState>({ status: "reading" });
  const [opened, setOpened] = useState(0);
  // The first reading of the address, kept for React's development re-run of effects (the fragment is gone by then).
  const firstReading = useRef<{ token: string | null } | null>(null);

  useEffect(() => {
    // The address is only known in the browser, after hydration. A page that is (or became) closed keeps no link.
    if (closed) firstReading.current = { token: null };
    else firstReading.current ??= { token: readLinkToken(window.location.hash) };
    const { token } = firstReading.current;
    setLink(token === null ? { status: "missing" } : { status: "present", token });
    // After this commit's effects: the router patches history in an effect that runs after this one.
    queueMicrotask(removeFragmentFromAddress);

    function onLinkOpened() {
      const next = readLinkToken(window.location.hash);
      removeFragmentFromAddress();
      if (next === null || closed) return;
      setLink({ status: "present", token: next });
      setOpened((count) => count + 1); // a fresh form: nothing of the previous link's state is kept
    }
    window.addEventListener("hashchange", onLinkOpened);
    return () => window.removeEventListener("hashchange", onLinkOpened);
  }, [closed]);

  const discard = useCallback((token: string) => {
    if (firstReading.current?.token === token) firstReading.current = { token: null };
    setLink((current) => (current.status === "present" && current.token !== token ? current : { status: "missing" }));
  }, []);
  return (
    <VerificationLinkContext value={{ link, discard }}>
      <LocaleSwitchFragmentContext value={link.status === "present" ? linkFragment(link.token) : null}>
        <Fragment key={opened}>{children}</Fragment>
      </LocaleSwitchFragmentContext>
    </VerificationLinkContext>
  );
}
