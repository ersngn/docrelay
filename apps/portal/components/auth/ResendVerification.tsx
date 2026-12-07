"use client";

import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { useEffect, useRef, useState } from "react";

import { failureText } from "../../lib/auth/failureText.ts";
import type { IdentityApi, IdentityFailure } from "../../lib/auth/identityApi.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { AuthMessages } from "../../lib/i18n/messages/auth.ts";

/** The API issues at most one link per account in this time (ADR-015 A2.4); the button waits as long. */
const COOLDOWN_SECONDS = 60;

/*
 * "Send a new link" for a known email address. The answer is the same generic acknowledgement whatever the
 * account's state, so nothing here can reveal it. After every request the button waits for the API's reissue
 * interval; the remaining time is shown as text, and only the outcome is announced.
 */
export function ResendVerification({
  api,
  email,
  locale,
  copy,
  errorCopy,
  startsWaiting,
}: {
  api: IdentityApi;
  email: string;
  locale: Locale;
  copy: AuthMessages["acknowledgement"];
  errorCopy: AuthMessages["formError"];
  /** True right after a registration: the first link was requested a moment ago. */
  startsWaiting: boolean;
}) {
  const [secondsLeft, setSecondsLeft] = useState(startsWaiting ? COOLDOWN_SECONDS : 0);
  const [sending, setSending] = useState(false);
  const [outcome, setOutcome] = useState<{ sent: true } | { sent: false; failure: Exclude<IdentityFailure, { kind: "validation" }> } | null>(null);
  const inFlight = useRef(false);

  const waiting = secondsLeft > 0;
  useEffect(() => {
    if (!waiting) return;
    const timer = setInterval(() => setSecondsLeft((seconds) => Math.max(0, seconds - 1)), 1000);
    return () => clearInterval(timer);
  }, [waiting]);

  async function resend() {
    if (inFlight.current || waiting) return;
    inFlight.current = true;
    setSending(true);
    setOutcome(null);
    const result = await api.resendVerification(email, locale);
    inFlight.current = false;
    setSending(false);
    if (result.ok) {
      setOutcome({ sent: true });
      setSecondsLeft(COOLDOWN_SECONDS);
    } else {
      setOutcome({ sent: false, failure: result.failure.kind === "validation" ? { kind: "unexpected" } : result.failure });
    }
  }

  return (
    <div className="flex flex-col items-start gap-3">
      <p className="type-body text-dr-muted">{copy.notReceived}</p>
      <Button type="button" intent="secondary" loading={sending} disabled={waiting} onClick={resend}>
        {copy.resend}
      </Button>
      {waiting && <p className="type-body text-dr-muted">{copy.resendWait.replace("{seconds}", String(secondsLeft))}</p>}
      {outcome?.sent === true && <Banner tone="info" title={copy.resent} className="w-full" />}
      {outcome?.sent === false && <Banner tone="error" title={errorCopy.title} className="w-full">{failureText(outcome.failure, errorCopy)}</Banner>}
    </div>
  );
}
