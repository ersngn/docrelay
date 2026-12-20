"use client";

import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { Checkbox } from "@docrelay/ui/checkbox";
import { Link } from "@docrelay/ui/link";
import { TextField } from "@docrelay/ui/text-field";
import { zodResolver } from "@hookform/resolvers/zod";
import { useRef, useState, type FormEvent } from "react";
import { Controller, useForm } from "react-hook-form";

import { failureText, fieldErrorKey } from "../../lib/auth/failureText.ts";
import { createIdentityApi, type IdentityFailure } from "../../lib/auth/identityApi.ts";
import { signInSchema, type SignInValues } from "../../lib/auth/rules.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { AuthMessages } from "../../lib/i18n/messages/auth.ts";
import { PasswordField } from "./PasswordField.tsx";
import { SecondFactorStep } from "./SecondFactorStep.tsx";
import { useHydrated } from "./useHydrated.ts";

type Copy = Pick<AuthMessages, "signIn" | "secondFactor" | "fieldError" | "formError">;
type FieldErrorKey = keyof AuthMessages["fieldError"];
type FormFailure = Exclude<IdentityFailure, { kind: "validation" }>;

/*
 * AUTH-01 sign-in (I02-T02). The address and password go once, in the body of POST /api/v1/auth/session through the
 * portal's own origin; the session cookie is HttpOnly and set by the API. Neither value is put in a URL, in storage
 * or in a log, and the password is cleared after every answer that is not a success.
 *
 * One answer for every refusal of the credentials (unknown address, wrong password, account not activated): "the email
 * address or password is incorrect". For an account with two-step verification (I04) the right password opens a
 * challenge instead of a session, and the second step replaces this form (SecondFactorStep); a dead challenge returns
 * here with a generic message and an empty form. After a success the browser loads the
 * destination (the validated `returnTo`, or the portal entry) in full, so every server-side guard runs with the new
 * session and no state of the signed-out page survives.
 *
 * Before hydration the submit button is disabled, so neither a click nor Enter can make the browser submit the form
 * natively (which would put the address and password into a URL); `method="post"` keeps any stray native submission
 * out of the URL as well (I02 security review M-1).
 *
 * Deviations from the AUTH-01 frame (owner decisions Q10 and Q12, recorded in the I02 evidence): there is no
 * "forgot password" link (no reset flow exists yet), and the typed address is not carried over a language switch.
 */
export function SignInForm({
  locale,
  copy,
  destination,
  notice,
  signUpHref,
}: {
  locale: Locale;
  copy: Copy;
  /** Already validated on the server (lib/auth/returnTo.ts). */
  destination: string;
  notice: "expired" | "signedOut" | null;
  signUpHref: string;
}) {
  const [api] = useState(() => createIdentityApi());
  const [failure, setFailure] = useState<FormFailure | null>(null);
  const [succeeded, setSucceeded] = useState(false);
  const [challenge, setChallenge] = useState<{ id: string; startedAt: number } | null>(null);
  const [restarted, setRestarted] = useState(false);
  const inFlight = useRef(false);
  const hydrated = useHydrated();
  const form = useForm<SignInValues>({ resolver: zodResolver(signInSchema), defaultValues: { email: "", password: "", rememberMe: false } });
  const errors = form.formState.errors;
  const errorText = (name: "email" | "password") => {
    const key = errors[name]?.message as FieldErrorKey | undefined;
    return key && copy.fieldError[key];
  };

  async function signIn({ email, password, rememberMe }: SignInValues) {
    setFailure(null);
    setRestarted(false);
    const result = await api.signIn(email, password, rememberMe, locale);
    if (result.ok && result.next === "secondFactor") {
      form.reset({ email, password: "", rememberMe }); // the password is never kept for the second step
      setChallenge({ id: result.challengeId, startedAt: Date.now() });
      return;
    }
    if (result.ok) {
      setSucceeded(true);
      window.location.assign(destination);
      return;
    }
    form.resetField("password");
    if (result.failure.kind === "validation") {
      const emailFailure = result.failure.fields.find(({ field }) => field === "email");
      if (emailFailure) form.setError("email", { message: fieldErrorKey(emailFailure) }, { shouldFocus: true });
      else setFailure({ kind: "invalidCredentials" });
    } else {
      setFailure(result.failure);
    }
    if (result.failure.kind !== "validation") form.setFocus(result.failure.kind === "invalidCredentials" ? "password" : "email");
  }

  /** One request at a time: a second submit while one is running is ignored. */
  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (inFlight.current || succeeded) return;
    inFlight.current = true;
    try {
      await form.handleSubmit(signIn)(event);
    } finally {
      inFlight.current = false;
    }
  }

  const failureMessage =
    failure === null ? null : failure.kind === "invalidCredentials" ? copy.signIn.invalidCredentials : failureText(failure, copy.formError);

  if (challenge !== null) {
    return (
      <SecondFactorStep
        key={challenge.id}
        locale={locale}
        copy={copy}
        api={api}
        challengeId={challenge.id}
        startedAt={challenge.startedAt}
        onSucceeded={() => {
          setSucceeded(true);
          window.location.assign(destination);
        }}
        onRestart={(reason) => {
          setChallenge(null);
          setRestarted(reason === "ended");
        }}
      />
    );
  }

  return (
    <div className="flex flex-col gap-5">
      <h1 className="type-page [overflow-wrap:anywhere]">{copy.signIn.title}</h1>
      {restarted && failure === null && <Banner tone="warning" title={copy.secondFactor.restarted} />}
      {notice === "expired" && failure === null && !restarted && <Banner tone="warning" title={copy.signIn.sessionEnded} />}
      {notice === "signedOut" && failure === null && <Banner tone="success" title={copy.signIn.signedOut} />}
      <form noValidate method="post" onSubmit={submit} className="flex flex-col gap-5" data-sign-in-form>
        {failureMessage !== null && (
          <Banner tone="error" title={copy.formError.title}>
            {failureMessage}
          </Banner>
        )}
        <TextField
          label={copy.signIn.emailLabel}
          type="email"
          inputMode="email"
          autoComplete="username"
          autoCapitalize="none"
          spellCheck={false}
          required
          error={errorText("email")}
          {...form.register("email")}
        />
        <PasswordField
          label={copy.signIn.passwordLabel}
          autoComplete="current-password"
          required
          error={errorText("password")}
          showLabel={copy.signIn.showPassword}
          hideLabel={copy.signIn.hidePassword}
          {...form.register("password")}
        />
        <Controller
          control={form.control}
          name="rememberMe"
          render={({ field }) => (
            <Checkbox
              checked={field.value}
              onCheckedChange={(checked) => field.onChange(checked === true)}
              label={copy.signIn.rememberMe}
              hint={copy.signIn.rememberMeHint}
            />
          )}
        />
        <Button type="submit" disabled={!hydrated} loading={form.formState.isSubmitting || succeeded} className="w-full">
          {copy.signIn.submit}
        </Button>
      </form>
      <p className="type-body text-dr-muted">{copy.signIn.pendingHint}</p>
      <p className="type-body text-dr-muted">
        {copy.signIn.noAccount} <Link href={signUpHref}>{copy.signIn.createAccount}</Link>
      </p>
    </div>
  );
}
