"use client";

import { Button } from "@docrelay/ui/button";
import { ErrorState } from "@docrelay/ui/error-state";
import { useEffect, useRef } from "react";

import type { Locale } from "../lib/i18n/locales.ts";
import { errors } from "../lib/i18n/messages/errors.ts";

/*
 * Unexpected runtime error inside an App Router error boundary (UX §09 5xx: "do not assume success").
 *  - Never shows the thrown value: no message, stack or digest (digests are server log keys).
 *  - The application never logs it: no console, telemetry or URL reporting. Note: React/Next.js may
 *    still print errors thrown in Client Components (with their real message) to the browser console,
 *    and `next start` prints server errors with their message; error messages must never contain
 *    tokens, ids or personal data.
 *  - Focus moves to the heading so keyboard and screen-reader users land on the message; the panel
 *    is an alert region.
 *  - "Try again" calls Next's retry(), which re-fetches and re-renders the segment (reset() would only
 *    clear client state and re-render stale server output). A persistent server failure renders this
 *    boundary again, so a full reload is offered as the second recovery path; neither promises success.
 */
export function ErrorRecovery({ locale, retry, headingLevel = 1 }: { locale: Locale; retry: () => void; headingLevel?: 1 | 2 }) {
  const copy = errors[locale].error;
  const ref = useRef<HTMLDivElement>(null);

  useEffect(() => {
    const heading = ref.current?.querySelector<HTMLElement>("h1, h2");
    if (!heading) return;
    heading.tabIndex = -1;
    heading.focus();
  }, []);

  return (
    <div ref={ref} data-error-boundary="" className="[&_h1]:focus:outline-none [&_h2]:focus:outline-none">
      <ErrorState
        variant="error"
        live
        headingLevel={headingLevel}
        title={copy.title}
        description={copy.body}
        action={
          <>
            <Button type="button" intent="primary" onClick={() => retry()}>
              {copy.retry}
            </Button>
            <Button type="button" intent="secondary" onClick={() => window.location.reload()}>
              {copy.reload}
            </Button>
          </>
        }
      />
    </div>
  );
}
