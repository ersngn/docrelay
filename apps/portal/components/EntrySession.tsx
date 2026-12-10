"use client";

import { EmptyState } from "@docrelay/ui/empty-state";
import { Link } from "@docrelay/ui/link";
import { useEffect, useState } from "react";

import { createIdentityApi } from "../lib/auth/identityApi.ts";
import type { Locale } from "../lib/i18n/locales.ts";
import type { AccessMessages } from "../lib/i18n/messages/access.ts";
import { SignOutButton } from "./auth/SignOutButton.tsx";

/*
 * The portal entry's session state (I02, owner decision Q11). Rendered first as signed out (sign-in link); after the
 * page loads it asks the API, through the portal's own origin, whether this browser's session is valid and, if so,
 * says "signed in" and offers sign-out. Display only: it shows no account or workspace data, and every protected route
 * still decides on the server. Anything but a 200 keeps the signed-out view.
 *
 * Client-side on purpose: the entry page stays static, so unsupported locales (and the proxy's rewrite to it) keep the
 * bilingual 404 of app/global-not-found.tsx; a page that reads cookies on the server would lose it.
 */
export function EntrySession({ locale, copy }: { locale: Locale; copy: AccessMessages["entry"] }) {
  const [signedIn, setSignedIn] = useState(false);

  useEffect(() => {
    let active = true;
    void createIdentityApi()
      .sessionState(locale)
      .then((state) => {
        if (active) setSignedIn(state === "signedIn");
      });
    return () => {
      active = false;
    };
  }, [locale]);

  if (signedIn) {
    return (
      <div className="flex flex-col gap-4" data-entry-state="signed-in">
        <EmptyState variant="first-use" title={copy.signedInTitle} description={copy.signedInBody} headingLevel={1} />
        <Link variant="standalone" className="self-center" href={`/${locale}/workspaces`} data-entry-workspaces>
          {copy.workspaces}
        </Link>
        <div className="self-center">
          <SignOutButton locale={locale} label={copy.signOut} failedText={copy.signOutFailed} />
        </div>
      </div>
    );
  }
  return (
    <div className="flex flex-col gap-4" data-entry-state="signed-out">
      <EmptyState variant="first-use" title={copy.title} description={copy.body} headingLevel={1} />
      <Link variant="standalone" className="self-center" href={`/${locale}/login`}>
        {copy.signIn}
      </Link>
    </div>
  );
}
