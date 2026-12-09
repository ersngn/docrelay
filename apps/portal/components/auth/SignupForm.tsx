"use client";

import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { Link } from "@docrelay/ui/link";
import { TextField } from "@docrelay/ui/text-field";
import { zodResolver } from "@hookform/resolvers/zod";
import { useEffect, useRef, useState, type FormEvent } from "react";
import { useForm } from "react-hook-form";

import { failureText, fieldErrorKey } from "../../lib/auth/failureText.ts";
import { createIdentityApi, type IdentityFailure } from "../../lib/auth/identityApi.ts";
import { registrationSchema, type RegistrationValues } from "../../lib/auth/rules.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { AuthMessages } from "../../lib/i18n/messages/auth.ts";
import { DocumentSentence } from "./DocumentSentence.tsx";
import { ResendVerification } from "./ResendVerification.tsx";
import { StateHeading } from "./StateHeading.tsx";
import { useHydrated } from "./useHydrated.ts";

type FormFailure = Exclude<IdentityFailure, { kind: "validation" }>;

/*
 * AUTH-02 registration: the email only (ADR-015 A2). The language is the route's; there is no language field.
 * After the request the same acknowledgement is shown for every address, in place, so neither the address nor
 * any state is put into a URL. Before hydration (or without JavaScript) the submit button is disabled and the form is a
 * POST, so a native submission can never put the address into a URL (owner Decision 2, I02).
 */
export function SignupForm({
  locale,
  copy,
  privacyNoticeUrl,
  signInHref,
  newTabLabel,
}: {
  locale: Locale;
  copy: Pick<AuthMessages, "signup" | "acknowledgement" | "fieldError" | "formError">;
  privacyNoticeUrl: string;
  signInHref: string;
  newTabLabel: string;
}) {
  const [api] = useState(() => createIdentityApi());
  const [acknowledgedEmail, setAcknowledgedEmail] = useState<string | null>(null);
  // Counts the returns from the acknowledgement to the form; each return puts focus back into the email field.
  const [returnsToForm, setReturnsToForm] = useState(0);
  const [failure, setFailure] = useState<FormFailure | null>(null);
  const inFlight = useRef(false);
  const hydrated = useHydrated();
  const form = useForm<RegistrationValues>({ resolver: zodResolver(registrationSchema), defaultValues: { email: "" } });
  const emailError = form.formState.errors.email?.message as keyof AuthMessages["fieldError"] | undefined;

  useEffect(() => {
    if (returnsToForm > 0) form.setFocus("email");
  }, [returnsToForm, form]);

  async function register({ email }: RegistrationValues) {
    setFailure(null);
    const result = await api.register(email, locale);
    if (result.ok) {
      setAcknowledgedEmail(email);
    } else if (result.failure.kind === "validation") {
      const emailFailure = result.failure.fields.find(({ field }) => field === "email");
      if (emailFailure) form.setError("email", { message: fieldErrorKey(emailFailure) }, { shouldFocus: true });
      else setFailure({ kind: "unexpected" });
    } else {
      setFailure(result.failure);
    }
  }

  /** One request at a time: a second submit while one is running is ignored (no duplicate registration). */
  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (inFlight.current) return;
    inFlight.current = true;
    try {
      await form.handleSubmit(register)(event);
    } finally {
      inFlight.current = false;
    }
  }

  if (acknowledgedEmail !== null) {
    const [before, after] = copy.acknowledgement.body.split("{email}");
    return (
      <div className="flex flex-col gap-5">
        <StateHeading>{copy.acknowledgement.title}</StateHeading>
        <div role="status" className="flex flex-col gap-2">
          <p className="type-body-lg [overflow-wrap:anywhere]">
            {before}
            <strong className="font-semibold">{acknowledgedEmail}</strong>
            {after}
          </p>
          <p className="type-body text-dr-muted">{copy.acknowledgement.expiry}</p>
        </div>
        <ResendVerification api={api} email={acknowledgedEmail} locale={locale} copy={copy.acknowledgement} errorCopy={copy.formError} startsWaiting />
        <Button
          type="button"
          intent="ghost"
          className="-ms-4 self-start"
          onClick={() => {
            setAcknowledgedEmail(null);
            setReturnsToForm((count) => count + 1);
          }}
        >
          {copy.acknowledgement.changeEmail}
        </Button>
      </div>
    );
  }

  return (
    <div className="flex flex-col gap-5">
      <div className="flex flex-col gap-2">
        <h1 className="type-page [overflow-wrap:anywhere]">{copy.signup.title}</h1>
        <p className="type-body text-dr-muted">{copy.signup.subtitle}</p>
      </div>
      <form noValidate method="post" onSubmit={submit} className="flex flex-col gap-5" data-signup-form>
        {failure && (
          <Banner tone="error" title={copy.formError.title}>
            {failureText(failure, copy.formError)}
          </Banner>
        )}
        <TextField
          label={copy.signup.emailLabel}
          type="email"
          inputMode="email"
          autoComplete="email"
          autoCapitalize="none"
          spellCheck={false}
          required
          error={emailError && copy.fieldError[emailError]}
          {...form.register("email")}
        />
        <p className="type-body text-dr-muted">
          <DocumentSentence sentence={copy.signup.privacy} linkText={copy.signup.privacyLink} href={privacyNoticeUrl} newTabLabel={newTabLabel} />
        </p>
        <Button type="submit" disabled={!hydrated} loading={form.formState.isSubmitting} className="w-full">
          {copy.signup.submit}
        </Button>
      </form>
      <p className="type-body text-dr-muted">
        {copy.signup.haveAccount} <Link href={signInHref}>{copy.signup.signIn}</Link>
      </p>
    </div>
  );
}
