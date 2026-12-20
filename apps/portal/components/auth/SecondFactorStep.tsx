"use client";

import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { TextField } from "@docrelay/ui/text-field";
import { useEffect, useRef, useState, type FormEvent } from "react";

import { failureText } from "../../lib/auth/failureText.ts";
import type { IdentityApi, IdentityFailure } from "../../lib/auth/identityApi.ts";
import { normalizeCode, RECOVERY_CODE, TOTP_CODE } from "../../lib/auth/secondFactor.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { AuthMessages } from "../../lib/i18n/messages/auth.ts";
import { useFocusOnMount } from "./useFocusOnMount.ts";

/** The API's limits on one challenge (I04 design §5.6): after these the challenge is dead and sign-in starts over. */
export const CHALLENGE_LIFETIME_MS = 5 * 60_000;
export const CHALLENGE_MAX_FAILURES = 5;

type Copy = Pick<AuthMessages, "secondFactor" | "formError">;
type Mode = "totp" | "recovery";

/*
 * AUTH-01 second step (I04-T02; design note I04 §5.13). Shown in place of the password form after `mfa_required`: a
 * 6-digit code (`autocomplete="one-time-code"`, numeric keypad) or, on request, a 12-character recovery code
 * (case-sensitive; spaces are removed). The code goes once, in the body of POST /api/v1/auth/mfa/verify with the
 * challenge id; the challenge is bound to this browser by an HttpOnly cookie the API set. The code is never put in a URL,
 * storage or a log, and the field is cleared after every refusal.
 *
 * Every refusal is the same 401. The API ends a challenge after 5 wrong codes or 5 minutes; the page counts the same
 * two limits and, when either is reached, returns to the password step with a generic message (a dead challenge cannot
 * succeed, so there is nothing to retry). A rate limit (429) keeps the step and states the wait.
 */
export function SecondFactorStep({
  locale,
  copy,
  api,
  challengeId,
  startedAt,
  onSucceeded,
  onRestart,
}: {
  locale: Locale;
  copy: Copy;
  api: IdentityApi;
  challengeId: string;
  /** When the API opened the challenge (Date.now() of the sign-in answer). */
  startedAt: number;
  onSucceeded: () => void;
  /** `ended`: the challenge can no longer succeed; `user`: the user chose to start over. */
  onRestart: (reason: "ended" | "user") => void;
}) {
  const [mode, setMode] = useState<Mode>("totp");
  const [code, setCode] = useState("");
  const [fieldError, setFieldError] = useState<string | null>(null);
  const [failure, setFailure] = useState<Exclude<IdentityFailure, { kind: "validation" }> | null>(null);
  const [pending, setPending] = useState(false);
  const [succeeded, setSucceeded] = useState(false);
  const failures = useRef(0);
  const inFlight = useRef(false);
  const switched = useRef(false);
  const heading = useFocusOnMount<HTMLHeadingElement>();
  const input = useRef<HTMLInputElement>(null);

  function switchMode() {
    setMode((current) => (current === "totp" ? "recovery" : "totp"));
    setCode("");
    setFieldError(null);
    setFailure(null);
    switched.current = true;
  }

  // After a switch the field is a new element (key={mode}): focus it once it exists (review F7).
  useEffect(() => {
    if (!switched.current) return;
    switched.current = false;
    input.current?.focus();
  }, [mode]);

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (inFlight.current || succeeded) return;
    const value = normalizeCode(code);
    if (!(mode === "totp" ? TOTP_CODE : RECOVERY_CODE).test(value)) {
      setFieldError(value === "" ? copy.secondFactor.codeRequired : mode === "totp" ? copy.secondFactor.codeShape : copy.secondFactor.recoveryShape);
      input.current?.focus();
      return;
    }
    inFlight.current = true;
    setPending(true);
    setFieldError(null);
    setFailure(null);
    try {
      const result = await api.verifySecondFactor(challengeId, value, locale);
      if (result.ok) {
        setSucceeded(true);
        onSucceeded();
        return;
      }
      setCode("");
      if (result.failure.kind === "invalidCredentials") {
        failures.current += 1;
        if (failures.current >= CHALLENGE_MAX_FAILURES || Date.now() - startedAt >= CHALLENGE_LIFETIME_MS) return onRestart("ended");
        setFailure(result.failure);
      } else if (result.failure.kind === "validation") {
        setFieldError(mode === "totp" ? copy.secondFactor.codeShape : copy.secondFactor.recoveryShape);
      } else {
        setFailure(result.failure);
      }
      input.current?.focus();
    } finally {
      inFlight.current = false;
      setPending(false);
    }
  }

  const failureMessage =
    failure === null ? null : failure.kind === "invalidCredentials" ? copy.secondFactor.invalidCode : failureText(failure, copy.formError);
  const totp = mode === "totp";

  return (
    <div className="flex flex-col gap-5" data-second-factor>
      <h1 ref={heading} tabIndex={-1} className="type-page [overflow-wrap:anywhere] focus:outline-none">
        {copy.secondFactor.title}
      </h1>
      <p className="type-body text-dr-muted">{totp ? copy.secondFactor.intro : copy.secondFactor.recoveryIntro}</p>
      <form noValidate method="post" onSubmit={submit} className="flex flex-col gap-5">
        {failureMessage !== null && (
          <Banner tone="error" title={copy.formError.title}>
            {failureMessage}
          </Banner>
        )}
        <TextField
          ref={input}
          key={mode}
          label={totp ? copy.secondFactor.codeLabel : copy.secondFactor.recoveryLabel}
          name={totp ? "code" : "recoveryCode"}
          value={code}
          onChange={(event) => setCode(event.target.value)}
          autoComplete={totp ? "one-time-code" : "off"}
          inputMode={totp ? "numeric" : "text"}
          autoCapitalize="none"
          autoCorrect="off"
          spellCheck={false}
          maxLength={totp ? 8 : 24}
          required
          error={fieldError ?? undefined}
        />
        <Button type="submit" loading={pending || succeeded} className="w-full">
          {copy.secondFactor.submit}
        </Button>
      </form>
      <div className="flex flex-col items-start gap-2">
        <Button type="button" intent="ghost" size="sm" onClick={switchMode} disabled={pending || succeeded}>
          {totp ? copy.secondFactor.useRecovery : copy.secondFactor.useAuthenticator}
        </Button>
        <Button type="button" intent="ghost" size="sm" onClick={() => onRestart("user")} disabled={pending || succeeded}>
          {copy.secondFactor.startOver}
        </Button>
      </div>
    </div>
  );
}
