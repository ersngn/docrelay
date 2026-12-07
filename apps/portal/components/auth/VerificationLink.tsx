"use client";

import { createContext, useContext, useEffect, useState, type ReactNode } from "react";

import { linkFragment, readLinkToken } from "../../lib/auth/verificationLink.ts";
import { LocaleSwitchFragmentContext } from "../LocaleSwitch.tsx";

/*
 * Holds the token of the verification link (/{locale}/verify-email#token=…) for the page.
 *
 * The token is read once from the address, then removed from the address bar and from the history entry, and
 * kept in memory only: never in storage, the DOM or a log. Reading the address is not a request, so opening
 * the link changes nothing on the server. A language switch gets the token as an explicit fragment for the same
 * page in the other language; once the token was used or rejected, it is discarded.
 */
export type VerificationLinkState = { status: "reading" } | { status: "missing" } | { status: "present"; token: string };

const VerificationLinkContext = createContext<{ link: VerificationLinkState; discard: () => void }>({ link: { status: "reading" }, discard: () => {} });

export function useVerificationLink() {
  return useContext(VerificationLinkContext);
}

export function VerificationLink({ children }: { children: ReactNode }) {
  const [link, setLink] = useState<VerificationLinkState>({ status: "reading" });

  useEffect(() => {
    // The address is only known in the browser, after hydration.
    const token = readLinkToken(window.location.hash);
    if (window.location.hash !== "") window.history.replaceState(window.history.state, "", window.location.pathname + window.location.search);
    // eslint-disable-next-line react-hooks/set-state-in-effect -- one read of the browser address after hydration
    setLink(token === null ? { status: "missing" } : { status: "present", token });
  }, []);

  const [context] = useState(() => ({ discard: () => setLink({ status: "missing" }) }));
  return (
    <VerificationLinkContext value={{ link, discard: context.discard }}>
      <LocaleSwitchFragmentContext value={link.status === "present" ? linkFragment(link.token) : null}>{children}</LocaleSwitchFragmentContext>
    </VerificationLinkContext>
  );
}
