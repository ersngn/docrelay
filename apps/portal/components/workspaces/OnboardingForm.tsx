"use client";

import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { Link } from "@docrelay/ui/link";
import { Select, type SelectOption } from "@docrelay/ui/select";
import { TextField } from "@docrelay/ui/text-field";
import { zodResolver } from "@hookform/resolvers/zod";
import { useEffect, useRef, useState, type FormEvent } from "react";
import { Controller, useForm, useWatch } from "react-hook-form";
import { z } from "zod";

import type { Locale } from "../../lib/i18n/locales.ts";
import type { WorkspaceMessages } from "../../lib/i18n/messages/workspaces.ts";
import { COUNTRY_CODES, TIME_ZONES } from "../../lib/workspaces/referenceData.ts";
import { fingerprintOf, forgetOtherUsers, forgetRetry, keyFor } from "../../lib/workspaces/retryMemory.ts";
import { createWorkspaceApi, isAmbiguous, type CreationFailure } from "../../lib/workspaces/workspaceApi.ts";
import { useHydrated } from "../auth/useHydrated.ts";

type Copy = WorkspaceMessages["onboarding"];
type Field = "name" | "billingCountry" | "locale" | "timeZone";
type FieldErrorKey = "required" | "tooLong" | "invalid";

const COUNTRIES = new Set(COUNTRY_CODES);
const ZONES = new Set(TIME_ZONES);
/** Control and format characters (ZWJ/ZWNJ excepted) and line/paragraph separators, as the server rejects them. */
const FORBIDDEN = /[\p{Cc}\p{Co}\p{Cn}\u2028\u2029]|(?![\u200c\u200d])\p{Cf}/u;

/** Client-side guidance only: the server validates again and is authoritative (design §8). */
const schema = z.object({
  name: z.string().superRefine((value, ctx) => {
    const name = value.normalize("NFC").trim();
    if ([...name].every((c) => /\s|[\u200c\u200d]/u.test(c))) ctx.addIssue({ code: "custom", message: "required" });
    else if ([...name].length > 160) ctx.addIssue({ code: "custom", message: "tooLong" });
    else if (FORBIDDEN.test(name)) ctx.addIssue({ code: "custom", message: "invalid" });
  }),
  billingCountry: z.string().refine((value) => value !== "", { message: "required" }).refine((value) => value === "" || COUNTRIES.has(value), { message: "invalid" }),
  locale: z.enum(["tr", "en"], { message: "required" }),
  timeZone: z.string().refine((value) => value !== "", { message: "required" }).refine((value) => value === "" || ZONES.has(value), { message: "invalid" }),
});

type Values = z.infer<typeof schema>;

/*
 * AUTH-04 onboarding (W01). One workspace creation = one logical operation with one Idempotency-Key:
 *  - the key is kept with a fingerprint of the payload in tab-scoped storage (D-19), so a reload followed by the same
 *    payload reuses it and the server replays instead of creating a second workspace; any change of the values is a new
 *    operation with a new key;
 *  - nothing is retried automatically: after an ambiguous outcome the user is pointed at their workspaces first, and
 *    "Try again" resends the same values with the same key;
 *  - a POST form whose submit button is disabled until hydration (I02 decision), so nothing is ever sent natively or as a
 *    GET query; values never appear in the URL;
 *  - the currency is a preview of the server's rule (TR → TRY, otherwise USD) and says so; the country is not verified.
 * On success the workspace opens with a full document load.
 */
export function OnboardingForm({
  locale,
  userId,
  copy,
  countries,
  timeZones,
  workspacesHref,
}: {
  locale: Locale;
  /** The verified session's user (server-provided): retry metadata is bound to it and never reused for another user. */
  userId: string;
  copy: Copy;
  countries: readonly SelectOption[];
  timeZones: readonly SelectOption[];
  workspacesHref: string;
}) {
  const [api] = useState(() => createWorkspaceApi());
  const [failure, setFailure] = useState<CreationFailure | null>(null);
  const [created, setCreated] = useState(false);
  const inFlight = useRef(false);
  const hydrated = useHydrated();
  const form = useForm<Values>({ resolver: zodResolver(schema), defaultValues: { name: "", billingCountry: "", locale, timeZone: "" } });
  const errors = form.formState.errors;
  const country = useWatch({ control: form.control, name: "billingCountry" });

  useEffect(() => {
    forgetOtherUsers(userId);
    // Suggest the browser's own zone when it is one of the accepted ids; the user can change it.
    const own = Intl.DateTimeFormat().resolvedOptions().timeZone;
    if (form.getValues("timeZone") === "" && ZONES.has(own)) form.setValue("timeZone", own);
  }, [form, userId]);

  const errorText = (name: Field) => {
    const key = errors[name]?.message as FieldErrorKey | undefined;
    const texts: Partial<Record<FieldErrorKey, string>> = copy.errors[name];
    return key ? (texts[key] ?? texts.invalid) : undefined;
  };

  async function create(values: Values) {
    setFailure(null);
    const payload = { name: values.name, billingCountry: values.billingCountry, locale: values.locale, timeZone: values.timeZone };
    const key = keyFor(userId, await fingerprintOf(payload));
    const result = await api.create(payload, key, locale);
    if (result.ok) {
      forgetRetry();
      setCreated(true);
      // A full load on purpose: the new workspace authorizes on the server; no client state carries over.
      // eslint-disable-next-line @next/next/no-location-assign-relative-destination
      window.location.assign(`/${locale}/w/${result.workspace.id}`);
      return;
    }

    if (result.failure.kind === "unauthenticated") {
      // eslint-disable-next-line @next/next/no-location-assign-relative-destination
      window.location.assign(`/${locale}/login?reason=expired&returnTo=${encodeURIComponent(`/${locale}/onboarding`)}`);
      return;
    }

    if (result.failure.kind === "validation") {
      forgetRetry(); // nothing was reserved
      for (const { field, code } of result.failure.fields) {
        if (field === "name" || field === "billingCountry" || field === "locale" || field === "timeZone") {
          const message: FieldErrorKey = code === "REQUIRED" ? "required" : code === "TOO_LONG" ? "tooLong" : "invalid";
          form.setError(field, { message }, { shouldFocus: true });
        }
      }
    } else if (result.failure.kind === "idempotencyConflict" || result.failure.kind === "notFound") {
      forgetRetry(); // this operation cannot continue; the next submit is a new one
    }

    setFailure(result.failure);
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (inFlight.current || created) return;
    inFlight.current = true;
    try {
      await form.handleSubmit(create)(event);
    } finally {
      inFlight.current = false;
    }
  }

  function startOver() {
    forgetRetry();
    setFailure(null);
  }

  const ambiguous = failure !== null && isAmbiguous(failure);
  const message = failure === null ? null : failureMessage(failure, copy);
  const submitting = form.formState.isSubmitting;

  return (
    <div className="flex flex-col gap-6">
      <div className="flex flex-col gap-2">
        <h1 className="type-page [overflow-wrap:anywhere]">{copy.title}</h1>
        <p className="text-dr-muted">{copy.intro}</p>
      </div>
      {created && <Banner tone="success" title={copy.created} />}
      {message !== null && (
        <Banner
          tone={ambiguous ? "warning" : "error"}
          title={ambiguous ? copy.failure.ambiguousTitle : copy.failure.title}
          action={
            ambiguous ? (
              <span className="flex flex-wrap gap-3">
                <Link variant="standalone" href={workspacesHref}>
                  {copy.checkWorkspaces}
                </Link>
              </span>
            ) : failure?.kind === "idempotencyConflict" || failure?.kind === "notFound" ? (
              <Button type="button" intent="secondary" size="sm" onClick={startOver} data-start-over>
                {copy.startOver}
              </Button>
            ) : undefined
          }
        >
          {message}
        </Banner>
      )}
      <form noValidate method="post" onSubmit={submit} className="flex flex-col gap-5" data-onboarding-form>
        <TextField label={copy.nameLabel} hint={copy.nameHint} autoComplete="organization" required maxLength={400} error={errorText("name")} {...form.register("name")} />
        <Controller
          control={form.control}
          name="billingCountry"
          render={({ field }) => (
            <Select
              label={copy.countryLabel}
              hint={copy.countryHint}
              placeholder={copy.countryPlaceholder}
              options={countries}
              required
              name={field.name}
              value={field.value === "" ? undefined : field.value}
              onValueChange={field.onChange}
              error={errorText("billingCountry")}
            />
          )}
        />
        <div className="flex flex-col gap-1" aria-live="polite" data-currency-preview>
          <span className="type-label">{copy.currencyLabel}</span>
          <span className="text-dr-muted">
            {COUNTRIES.has(country) ? copy.currencyPreview.replace("{currency}", country === "TR" ? "TRY" : "USD") : copy.currencyNone}
          </span>
        </div>
        <Controller
          control={form.control}
          name="locale"
          render={({ field }) => (
            <Select
              label={copy.localeLabel}
              options={[
                { value: "tr", label: copy.localeOptions.tr },
                { value: "en", label: copy.localeOptions.en },
              ]}
              required
              name={field.name}
              value={field.value}
              onValueChange={field.onChange}
              error={errorText("locale")}
            />
          )}
        />
        <Controller
          control={form.control}
          name="timeZone"
          render={({ field }) => (
            <Select
              label={copy.timeZoneLabel}
              hint={copy.timeZoneHint}
              placeholder={copy.timeZonePlaceholder}
              options={timeZones}
              required
              name={field.name}
              value={field.value === "" ? undefined : field.value}
              onValueChange={field.onChange}
              error={errorText("timeZone")}
            />
          )}
        />
        <Button type="submit" loading={submitting} disabled={!hydrated || created} data-create-workspace>
          {submitting ? copy.submitting : ambiguous ? copy.tryAgain : copy.submit}
        </Button>
      </form>
    </div>
  );
}

function failureMessage(failure: CreationFailure, copy: Copy): string {
  switch (failure.kind) {
    case "validation":
      return copy.failure.validation;
    case "inProgress":
      return `${copy.failure.inProgress} ${copy.failure.ambiguous}`;
    case "network":
    case "unexpected":
    case "unavailable":
      return copy.failure.ambiguous;
    case "rateLimited":
      return copy.failure.rateLimited;
    case "idempotencyConflict":
    case "notFound":
      return copy.failure.conflict;
    case "sessionExpired":
      return copy.failure.sessionExpired;
    case "unauthenticated":
      return copy.failure.unauthenticated;
    default:
      return copy.failure.unexpected;
  }
}
