"use client";

import { Button } from "@docrelay/ui/button";
import { LogOut } from "lucide-react";
import { useRef, useState } from "react";

import { createIdentityApi } from "../../lib/auth/identityApi.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import { forgetRetry } from "../../lib/workspaces/retryMemory.ts";

/*
 * Sign-out (I02-T03): DELETE /api/v1/auth/session revokes the session on the server, then the sign-in page is loaded
 * in full, so nothing of the signed-in page stays in memory. When the API answers 401 the session had already ended:
 * that is a sign-out too. Any other failure keeps the user where they are and says so; the session may still be
 * valid, and nothing is retried behind their back.
 */
export function SignOutButton({ locale, label, failedText, size = "md" }: { locale: Locale; label: string; failedText: string; size?: "sm" | "md" }) {
  const [api] = useState(() => createIdentityApi());
  const [pending, setPending] = useState(false);
  const [failed, setFailed] = useState(false);
  const inFlight = useRef(false);

  async function signOut() {
    if (inFlight.current) return;
    inFlight.current = true;
    setPending(true);
    setFailed(false);
    const result = await api.signOut(locale);
    if (result.ok || result.failure.kind === "unauthenticated") {
      forgetRetry(); // W01 D-19: no creation retry metadata outlives the session
      // A full load on purpose (not router.push): no signed-in render, client cache or layout survives sign-out.
      // eslint-disable-next-line @next/next/no-location-assign-relative-destination
      window.location.assign(`/${locale}/login?reason=signedOut`);
      return;
    }
    inFlight.current = false;
    setPending(false);
    setFailed(true);
  }

  return (
    <span className="inline-flex flex-col items-start gap-1">
      <Button type="button" intent="ghost" size={size} loading={pending} iconStart={<LogOut aria-hidden="true" />} onClick={signOut} data-sign-out>
        {label}
      </Button>
      <span role="status" className="type-caption text-dr-error">
        {failed ? failedText : ""}
      </span>
    </span>
  );
}
