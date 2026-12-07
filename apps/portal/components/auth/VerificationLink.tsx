"use client";

import { createContext, Fragment, useContext, useEffect, useState, type ReactNode } from "react";

import { linkFragment, readLinkToken } from "../../lib/auth/verificationLink.ts";
import { LocaleSwitchFragmentContext } from "../LocaleSwitch.tsx";

/*
 * Holds the token of the verification link (/{locale}/verify-email#token=…) for the page.
 *
 * The token is read from the address, then removed from the address bar and from the history entry, and kept in
 * memory only: never in storage, the DOM or a log. Reading the address is not a request, so opening the link changes
 * nothing on the server. A link opened again in the same tab (only the fragment changes, so the page does not reload)
 * starts a fresh form with the new token. A language switch gets the token as an explicit fragment for the same page
 * in the other language; once the token was used or rejected, it is discarded.
 */
export type VerificationLinkState = { status: "reading" } | { status: "missing" } | { status: "present"; token: string };

const VerificationLinkContext = createContext<{ link: VerificationLinkState; discard: () => void }>({ link: { status: "reading" }, discard: () => {} });

export function useVerificationLink() {
  return useContext(VerificationLinkContext);
}

/** The token of the current address, which is then removed from the address bar and the history entry. */
function takeLinkToken(): string | null {
  const token = readLinkToken(window.location.hash);
  if (window.location.hash !== "") window.history.replaceState(window.history.state, "", window.location.pathname + window.location.search);
  return token;
}

export function VerificationLink({ children }: { children: ReactNode }) {
  const [link, setLink] = useState<VerificationLinkState>({ status: "reading" });
  const [opened, setOpened] = useState(0);

  useEffect(() => {
    // The address is only known in the browser, after hydration.
    const token = takeLinkToken();
    // eslint-disable-next-line react-hooks/set-state-in-effect -- one read of the browser address after hydration
    setLink(token === null ? { status: "missing" } : { status: "present", token });

    function onLinkOpened() {
      const next = takeLinkToken();
      if (next === null) return;
      setLink({ status: "present", token: next });
      setOpened((count) => count + 1); // a fresh form: nothing of the previous link's state is kept
    }
    window.addEventListener("hashchange", onLinkOpened);
    return () => window.removeEventListener("hashchange", onLinkOpened);
  }, []);

  const [context] = useState(() => ({ discard: () => setLink({ status: "missing" }) }));
  return (
    <VerificationLinkContext value={{ link, discard: context.discard }}>
      <LocaleSwitchFragmentContext value={link.status === "present" ? linkFragment(link.token) : null}>
        <Fragment key={opened}>{children}</Fragment>
      </LocaleSwitchFragmentContext>
    </VerificationLinkContext>
  );
}
