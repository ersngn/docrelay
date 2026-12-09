"use client";

import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { Checkbox } from "@docrelay/ui/checkbox";
import { Link } from "@docrelay/ui/link";
import { LoadingState } from "@docrelay/ui/loading-state";
import { TextField } from "@docrelay/ui/text-field";
import { zodResolver } from "@hookform/resolvers/zod";
import NextLink from "next/link";
import { useRouter } from "next/navigation";
import { useEffect, useRef, useState, useTransition, type FormEvent } from "react";
import { Controller, useForm } from "react-hook-form";

import { failureText, fieldErrorKey, isRejectedLink, isStaleConsent } from "../../lib/auth/failureText.ts";
import { createIdentityApi, type IdentityApi, type IdentityFailure } from "../../lib/auth/identityApi.ts";
import type { RegistrationDocuments } from "../../lib/auth/registrationConfig.ts";
import { completionSchema, registrationSchema, type CompletionValues, type RegistrationValues } from "../../lib/auth/rules.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { AuthMessages } from "../../lib/i18n/messages/auth.ts";
import { DocumentSentence } from "./DocumentSentence.tsx";
import { PasswordField } from "./PasswordField.tsx";
import { ResendVerification } from "./ResendVerification.tsx";
import { StateHeading } from "./StateHeading.tsx";
import { useFocusOnMount } from "./useFocusOnMount.ts";
import { useHydrated } from "./useHydrated.ts";
import { useVerificationLink } from "./VerificationLink.tsx";

type Copy = Pick<AuthMessages, "completion" | "link" | "activated" | "acknowledgement" | "fieldError" | "formError">;
type FieldErrorKey = keyof AuthMessages["fieldError"];
/** A form-level message; `showCurrentTerms` offers to show the documents published now (the versions changed). */
type FormMessage = { text: string; showCurrentTerms?: boolean };
type FormFailure = Exclude<IdentityFailure, { kind: "validation" }>;

/*
 * AUTH-03 account completion (ADR-015 A2 and A5): the mailbox owner sets a name and a password and accepts the
 * terms; the link's token is sent only with this form's POST. Activation signs nobody in and creates no
 * workspace, and the confirmation says no more than that.
 *
 * A link that is missing, invalid, expired or already used gets one message and a way to request a new link.
 * A rejected field keeps the link usable, and the form says which field to change.
 *
 * Both forms here render only after hydration (the token is read from the address in an effect), and they also carry
 * the guard of every authentication form: a POST form whose submit button is disabled until hydration, so no native
 * submission can put a password, the address or other form data into a URL (owner Decision 2, I02).
 */
export function AccountCompletionForm({
  locale,
  copy,
  documents,
  signInHref,
  newTabLabel,
}: {
  locale: Locale;
  copy: Copy;
  documents: RegistrationDocuments;
  signInHref: string;
  newTabLabel: string;
}) {
  const { link, discard } = useVerificationLink();
  const router = useRouter();
  // While the current documents are fetched, nothing can be accepted or sent: an acceptance belongs to the version shown.
  const [isShowingCurrentTerms, startShowingCurrentTerms] = useTransition();
  const focusTermsWhenShown = useRef(false);
  const [api] = useState(() => createIdentityApi());
  const [activated, setActivated] = useState(false);
  const [linkRejected, setLinkRejected] = useState(false);
  const [message, setMessage] = useState<FormMessage | null>(null);
  const inFlight = useRef(false);
  const hydrated = useHydrated();
  const form = useForm<CompletionValues>({
    resolver: zodResolver(completionSchema),
    defaultValues: { displayName: "", password: "", acceptTerms: false, marketingConsent: false },
  });
  const errorText = (name: keyof CompletionValues) => {
    const key = form.formState.errors[name]?.message as FieldErrorKey | undefined;
    return key && copy.fieldError[key];
  };

  function showFailure(failure: IdentityFailure, requestSent: boolean, token: string) {
    if (failure.kind !== "validation") {
      // Whether the API applied the activation is unknown after a lost or unavailable answer to a request that was sent.
      const unconfirmed = requestSent && (failure.kind === "network" || failure.kind === "unavailable");
      setMessage({ text: unconfirmed ? copy.formError.activationUnconfirmed : failureText(failure, copy.formError) });
      return;
    }
    if (isRejectedLink(failure.fields)) {
      discard(token);
      setLinkRejected(true);
      return;
    }
    if (isStaleConsent(failure.fields)) {
      setMessage({ text: copy.formError.termsChanged, showCurrentTerms: true });
      return;
    }
    const known = failure.fields.filter((f): f is { field: keyof CompletionValues; code: string } => f.field in form.getValues());
    if (known.length === 0) setMessage({ text: copy.formError.unexpected });
    known.forEach((failed, index) => form.setError(failed.field, { message: fieldErrorKey(failed) }, { shouldFocus: index === 0 }));
  }

  async function complete(values: CompletionValues) {
    if (link.status !== "present") return;
    const { token } = link;
    setMessage(null);
    const result = await api.completeAccount(
      {
        token,
        displayName: values.displayName,
        password: values.password,
        acceptTerms: values.acceptTerms,
        termsVersion: documents.termsVersion,
        ...(values.marketingConsent && documents.marketingConsentVersion
          ? { marketingConsent: true, marketingConsentVersion: documents.marketingConsentVersion }
          : {}),
      },
      locale,
    );
    if (result.ok) {
      discard(token);
      form.reset();
      setActivated(true);
    } else {
      showFailure(result.failure, result.requestSent, token);
    }
  }

  /**
   * Shows the documents published now: the page's server part is rendered again (it reads the configuration per
   * request) while the link stays in memory, never in the address. The previous acceptance no longer applies; the
   * boxes are enabled, and the Terms box receives focus, only once the current version is shown.
   */
  function showCurrentTerms() {
    setMessage(null);
    form.resetField("acceptTerms");
    form.resetField("marketingConsent");
    focusTermsWhenShown.current = true;
    startShowingCurrentTerms(() => router.refresh());
  }

  useEffect(() => {
    if (isShowingCurrentTerms || !focusTermsWhenShown.current) return;
    focusTermsWhenShown.current = false;
    form.setFocus("acceptTerms");
  }, [isShowingCurrentTerms, form]);

  /** One request at a time: the link's token is never sent twice by a repeated submit. */
  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (inFlight.current) return;
    inFlight.current = true;
    try {
      await form.handleSubmit(complete)(event);
    } finally {
      inFlight.current = false;
    }
  }

  if (activated) {
    return (
      <div className="flex flex-col gap-5">
        <StateHeading>{copy.activated.title}</StateHeading>
        <Banner tone="success" title={copy.activated.body}>
          {copy.activated.next}
        </Banner>
        <Link asChild variant="standalone">
          <NextLink href={signInHref}>{copy.activated.signIn}</NextLink>
        </Link>
      </div>
    );
  }

  if (link.status === "reading") {
    return (
      <div className="flex flex-col gap-5">
        <h1 className="type-page [overflow-wrap:anywhere]">{copy.completion.title}</h1>
        <LoadingState label={copy.completion.title} />
      </div>
    );
  }

  if (link.status === "missing" || linkRejected) {
    return <NewLinkRequest api={api} locale={locale} copy={copy} rejected={linkRejected} />;
  }

  return (
    <div className="flex flex-col gap-5">
      <div className="flex flex-col gap-2">
        <h1 className="type-page [overflow-wrap:anywhere]">{copy.completion.title}</h1>
        <p className="type-body text-dr-muted">{copy.completion.subtitle}</p>
      </div>
      <form noValidate method="post" onSubmit={submit} className="flex flex-col gap-5" data-completion-form>
        {message && (
          <Banner
            tone="error"
            title={copy.formError.title}
            action={
              message.showCurrentTerms ? (
                <Button type="button" intent="secondary" size="sm" onClick={showCurrentTerms}>
                  {copy.formError.showCurrentTerms}
                </Button>
              ) : undefined
            }
          >
            {message.text}
          </Banner>
        )}
        <TextField label={copy.completion.displayNameLabel} autoComplete="name" required error={errorText("displayName")} {...form.register("displayName")} />
        <PasswordField
          label={copy.completion.passwordLabel}
          hint={copy.completion.passwordHint}
          autoComplete="new-password"
          required
          error={errorText("password")}
          showLabel={copy.completion.showPassword}
          hideLabel={copy.completion.hidePassword}
          {...form.register("password")}
        />
        <Controller
          control={form.control}
          name="acceptTerms"
          render={({ field }) => (
            // The shared Checkbox takes no ref; this gives the form a focus target, so an unaccepted box gets focus
            // (and its error is read) like any other invalid field.
            <div ref={(row) => field.ref(row && { focus: () => row.querySelector<HTMLElement>('[role="checkbox"]')?.focus() })}>
              <Checkbox
                required
                disabled={isShowingCurrentTerms}
                checked={field.value}
                onCheckedChange={(checked) => field.onChange(checked === true)}
                error={errorText("acceptTerms")}
                hint={copy.completion.termsVersion.replace("{version}", documents.termsVersion)}
                label={<DocumentSentence sentence={copy.completion.termsLabel} linkText={copy.completion.termsLink} href={documents.termsUrl} newTabLabel={newTabLabel} />}
              />
            </div>
          )}
        />
        {documents.marketingConsentVersion !== null && (
          <Controller
            control={form.control}
            name="marketingConsent"
            render={({ field }) => (
              <Checkbox
                disabled={isShowingCurrentTerms}
                checked={field.value}
                onCheckedChange={(checked) => field.onChange(checked === true)}
                label={copy.completion.marketingLabel}
                hint={copy.completion.marketingHint}
              />
            )}
          />
        )}
        <p className="type-body text-dr-muted">
          <DocumentSentence sentence={copy.completion.privacy} linkText={copy.completion.privacyLink} href={documents.privacyNoticeUrl} newTabLabel={newTabLabel} />
        </p>
        <Button type="submit" loading={form.formState.isSubmitting} disabled={!hydrated || isShowingCurrentTerms} className="w-full">
          {copy.completion.submit}
        </Button>
      </form>
    </div>
  );
}

/*
 * One state for a link that is missing, invalid, expired or used: ask for the address and request a new link.
 * The answer is the same generic acknowledgement whatever the account's state.
 */
function NewLinkRequest({ api, locale, copy, rejected }: { api: IdentityApi; locale: Locale; copy: Copy; rejected: boolean }) {
  const [sentTo, setSentTo] = useState<string | null>(null);
  const [failure, setFailure] = useState<FormFailure | null>(null);
  const inFlight = useRef(false);
  const hydrated = useHydrated();
  const form = useForm<RegistrationValues>({ resolver: zodResolver(registrationSchema), defaultValues: { email: "" } });
  const emailError = form.formState.errors.email?.message as FieldErrorKey | undefined;

  async function requestLink({ email }: RegistrationValues) {
    setFailure(null);
    const result = await api.resendVerification(email, locale);
    if (result.ok) {
      setSentTo(email);
    } else if (result.failure.kind === "validation") {
      const emailFailure = result.failure.fields.find(({ field }) => field === "email");
      if (emailFailure) form.setError("email", { message: fieldErrorKey(emailFailure) }, { shouldFocus: true });
      else setFailure({ kind: "unexpected" });
    } else {
      setFailure(result.failure);
    }
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (inFlight.current) return;
    inFlight.current = true;
    try {
      await form.handleSubmit(requestLink)(event);
    } finally {
      inFlight.current = false;
    }
  }

  const title = rejected ? copy.link.invalidTitle : copy.link.missingTitle;
  return (
    <div className="flex flex-col gap-5">
      <div className="flex flex-col gap-2">
        {rejected ? <StateHeading>{title}</StateHeading> : <h1 className="type-page [overflow-wrap:anywhere]">{title}</h1>}
        <p className="type-body text-dr-muted">{rejected ? copy.link.invalidBody : copy.link.missingBody}</p>
      </div>
      {sentTo === null ? (
        <form noValidate method="post" onSubmit={submit} className="flex flex-col gap-5" data-new-link-form>
          <h2 className="type-section [overflow-wrap:anywhere]">{copy.link.resendTitle}</h2>
          {failure && (
            <Banner tone="error" title={copy.formError.title}>
              {failureText(failure, copy.formError)}
            </Banner>
          )}
          <TextField
            label={copy.link.resendEmailLabel}
            type="email"
            inputMode="email"
            autoComplete="email"
            autoCapitalize="none"
            spellCheck={false}
            required
            error={emailError && copy.fieldError[emailError]}
            {...form.register("email")}
          />
          <Button type="submit" disabled={!hydrated} loading={form.formState.isSubmitting} className="w-full">
            {copy.link.resendSubmit}
          </Button>
        </form>
      ) : (
        <NewLinkSent api={api} email={sentTo} locale={locale} copy={copy} />
      )}
    </div>
  );
}

/* After a new link was requested: the acknowledgement receives focus, because the form the user was in is gone. */
function NewLinkSent({ api, email, locale, copy }: { api: IdentityApi; email: string; locale: Locale; copy: Copy }) {
  const acknowledgement = useFocusOnMount<HTMLDivElement>();
  return (
    <div className="flex flex-col gap-5">
      <div ref={acknowledgement} tabIndex={-1} className="focus:outline-none">
        <Banner tone="info" title={copy.acknowledgement.resent} />
      </div>
      <ResendVerification api={api} email={email} locale={locale} copy={copy.acknowledgement} errorCopy={copy.formError} startsWaiting />
    </div>
  );
}
