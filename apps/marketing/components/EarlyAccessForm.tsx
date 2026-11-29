"use client";

import { useEffect, useId, useRef, useState, type FormEvent } from "react";

import type { Dictionary } from "../content/index.ts";
import {
  LIMITS,
  submitPreview,
  validateEarlyAccess,
  type EarlyAccessInput,
  type FieldName,
  type ValidationResult,
} from "../lib/early-access.ts";
import { Icon } from "./Icon";

const EMPTY: EarlyAccessInput = {
  email: "",
  organization: "",
  country: "",
  role: "",
  useCase: "",
  marketingConsent: false,
  website: "",
};

type Status = "idle" | "submitting" | "preview";
const FIELD_ORDER: FieldName[] = ["email", "organization", "country", "role", "useCase"];

/**
 * MOCK-ONLY early-access form (lead gates not approved). Validates in the browser and then discards
 * the input; it never sends, stores or logs anything and the UI says so before and after submitting.
 */
export function EarlyAccessForm({ dict }: { dict: Dictionary }) {
  const t = dict.form;
  const uid = useId();
  const id = (name: string) => `${uid}-${name}`;
  const [values, setValues] = useState<EarlyAccessInput>(EMPTY);
  const [errors, setErrors] = useState<ValidationResult["errors"]>({});
  const [showSummary, setShowSummary] = useState(false);
  const [status, setStatus] = useState<Status>("idle");
  const summaryRef = useRef<HTMLDivElement>(null);
  const resultRef = useRef<HTMLDivElement>(null);
  const emailRef = useRef<HTMLInputElement>(null);
  // Focus moves after React has committed the new state (summary, result or the form again).
  const pendingFocus = useRef<"summary" | "result" | "email" | null>(null);
  const setFocusTarget = (target: "summary" | "result" | "email") => {
    pendingFocus.current = target;
  };
  useEffect(() => {
    const target = pendingFocus.current;
    if (!target) return;
    pendingFocus.current = null;
    ({ summary: summaryRef, result: resultRef, email: emailRef })[target].current?.focus();
  });

  const set = <K extends keyof EarlyAccessInput>(key: K, value: EarlyAccessInput[K]) => {
    setValues((v) => ({ ...v, [key]: value }));
    // Clear a field's error as soon as it is edited; full re-validation happens on submit.
    if (key in errors) setErrors((e) => ({ ...e, [key]: undefined }));
  };

  const message = (field: FieldName): string | undefined => {
    const code = errors[field];
    if (!code) return undefined;
    return code === "tooLong" ? t.errors.tooLong.replace("{max}", String(LIMITS[field])) : t.errors[code];
  };

  async function onSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (status === "submitting") return;
    const result = validateEarlyAccess(values);
    setErrors(result.errors);
    if (!result.ok) {
      setShowSummary(true);
      setFocusTarget("summary");
      return;
    }
    setShowSummary(false);
    setStatus("submitting");
    await submitPreview(values);
    // Discard what was typed: nothing is kept, even in memory.
    setValues(EMPTY);
    setStatus("preview");
    setFocusTarget("result");
  }

  function startAgain() {
    setStatus("idle");
    setErrors({});
    setFocusTarget("email");
  }

  const summaryItems = [
    ...FIELD_ORDER.filter((f) => errors[f]).map((f) => ({ href: `#${id(f)}`, text: message(f)! })),
    ...(errors.form ? [{ href: `#${id("email")}`, text: t.errors.rejected }] : []),
  ];

  return (
    <div className="rounded-dr-xl border border-dr-border bg-dr-surface p-5 shadow-[var(--dr-shadow)] tablet:p-8">
      <div className="mb-6 flex gap-3 rounded-dr-md border border-dr-warning/30 bg-dr-warning-bg p-4 text-sm leading-6 text-dr-warning" data-testid="preview-banner">
        <Icon name="info" size={20} className="mt-0.5 shrink-0" />
        <p className="font-medium">{t.previewBanner}</p>
      </div>

      {status === "preview" ? (
        <div ref={resultRef} tabIndex={-1} aria-labelledby={id("result")} className="rounded-dr-lg bg-dr-info-bg p-5 text-dr-text outline-none focus-visible:outline-2 focus-visible:outline-dr-focus" data-testid="preview-result">
          <h2 id={id("result")} className="flex items-center gap-2 text-lg leading-7 font-semibold">
            <Icon name="info" size={22} className="shrink-0 text-dr-info" />
            {t.success.title}
          </h2>
          <p className="mt-2 text-[0.9375rem] leading-6">{t.success.body}</p>
          <button type="button" onClick={startAgain} className="focus-ring mt-5 inline-flex min-h-11 items-center rounded-dr-md border border-dr-control bg-dr-surface px-4 font-semibold hover:bg-dr-subtle">
            {t.success.reset}
          </button>
        </div>
      ) : (
        <form noValidate onSubmit={onSubmit} aria-labelledby={id("heading")}>
          <h2 id={id("heading")} className="text-xl leading-7 font-semibold">
            {t.heading}
          </h2>

          {showSummary && summaryItems.length > 0 ? (
            <div ref={summaryRef} tabIndex={-1} aria-labelledby={id("summary")} className="mt-5 rounded-dr-md border-2 border-dr-error bg-dr-error-bg p-4 text-dr-error outline-none focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-dr-focus" data-testid="error-summary">
              <p id={id("summary")} className="flex items-center gap-2 font-semibold">
                <Icon name="alert" size={20} />
                {t.errors.summaryTitle}
              </p>
              <ul className="mt-2 list-disc space-y-1 pl-9 text-[0.9375rem]">
                {summaryItems.map((item) => (
                  <li key={item.text}>
                    <a href={item.href} className="focus-ring rounded-dr-sm underline underline-offset-2">
                      {item.text}
                    </a>
                  </li>
                ))}
              </ul>
            </div>
          ) : null}

          <div className="mt-6 grid gap-5 tablet:grid-cols-2">
            <div className="tablet:col-span-2">
              <TextField
                id={id("email")}
                inputRef={emailRef}
                type="email"
                autoComplete="email"
                label={t.fields.email.label}
                suffix={t.required}
                hint={t.fields.email.hint}
                value={values.email}
                maxLength={LIMITS.email}
                required
                error={message("email")}
                onChange={(v) => set("email", v)}
              />
            </div>
            <TextField id={id("organization")} autoComplete="organization" label={t.fields.organization.label} suffix={t.optional} value={values.organization} maxLength={LIMITS.organization} error={message("organization")} onChange={(v) => set("organization", v)} />
            <TextField id={id("country")} autoComplete="country-name" label={t.fields.country.label} suffix={t.optional} value={values.country} maxLength={LIMITS.country} error={message("country")} onChange={(v) => set("country", v)} />
            <div className="tablet:col-span-2">
              <TextField id={id("role")} autoComplete="organization-title" label={t.fields.role.label} suffix={t.optional} value={values.role} maxLength={LIMITS.role} error={message("role")} onChange={(v) => set("role", v)} />
            </div>
            <div className="tablet:col-span-2">
              <TextField id={id("useCase")} multiline label={t.fields.useCase.label} suffix={t.optional} hint={t.fields.useCase.hint} value={values.useCase} maxLength={LIMITS.useCase} error={message("useCase")} onChange={(v) => set("useCase", v)} />
            </div>
          </div>

          {/* Honeypot: off-screen and hidden from assistive technology. */}
          <div aria-hidden="true" className="absolute -left-[9999px] h-px w-px overflow-hidden">
            <label htmlFor={id("website")}>{t.fields.website.label}</label>
            <input id={id("website")} name="website" type="text" tabIndex={-1} autoComplete="off" value={values.website} onChange={(e) => set("website", e.target.value)} />
          </div>

          <div className="mt-6 flex gap-3 rounded-dr-md bg-dr-subtle p-4">
            <input
              id={id("consent")}
              type="checkbox"
              checked={values.marketingConsent}
              onChange={(e) => set("marketingConsent", e.target.checked)}
              aria-describedby={id("consent-hint")}
              className="mt-0.5 size-5 shrink-0 accent-[var(--dr-primary)]"
            />
            <div>
              <label htmlFor={id("consent")} className="text-[0.9375rem] leading-6 font-medium">
                {t.fields.consent.label} <span className="font-normal text-dr-muted">({t.optional})</span>
              </label>
              <p id={id("consent-hint")} className="text-sm leading-5 text-dr-muted">
                {t.fields.consent.hint}
              </p>
            </div>
          </div>

          <div className="mt-6 flex flex-col gap-4">
            <button
              type="submit"
              aria-disabled={status === "submitting"}
              className="focus-ring inline-flex min-h-12 w-full items-center justify-center gap-2 rounded-dr-md bg-dr-primary px-5 text-base font-semibold text-dr-on-primary hover:bg-dr-primary-hover active:bg-dr-primary-pressed aria-disabled:cursor-progress aria-disabled:opacity-80 tablet:w-auto tablet:self-start"
            >
              {status === "submitting" ? t.submitting : t.submit}
            </button>
            <p className="text-sm leading-5 text-dr-muted">{t.privacyNote}</p>
          </div>
        </form>
      )}
    </div>
  );
}

function TextField({
  id,
  label,
  suffix,
  hint,
  error,
  value,
  onChange,
  multiline = false,
  inputRef,
  ...rest
}: {
  id: string;
  label: string;
  suffix: string;
  hint?: string;
  error?: string;
  value: string;
  onChange: (value: string) => void;
  multiline?: boolean;
  inputRef?: React.Ref<HTMLInputElement>;
  type?: string;
  autoComplete?: string;
  maxLength?: number;
  required?: boolean;
}) {
  const hintId = hint ? `${id}-hint` : undefined;
  const errorId = error ? `${id}-error` : undefined;
  const describedBy = [errorId, hintId].filter(Boolean).join(" ") || undefined;
  const control =
    "block w-full rounded-dr-md border bg-dr-surface px-3 text-base text-dr-text placeholder:text-dr-control focus:outline-2 focus:outline-offset-1 focus:outline-dr-focus " +
    (error ? "border-dr-error border-2" : "border-dr-control");
  return (
    <div>
      <label htmlFor={id} className="block text-sm leading-5 font-medium">
        {label} <span className="font-normal text-dr-muted">({suffix})</span>
      </label>
      {hint ? (
        <p id={hintId} className="mt-1 text-sm leading-5 text-dr-muted">
          {hint}
        </p>
      ) : null}
      {error ? (
        <p id={errorId} className="mt-1.5 flex items-center gap-1.5 text-sm leading-5 font-medium text-dr-error">
          <Icon name="alert" size={16} className="shrink-0" />
          {error}
        </p>
      ) : null}
      {multiline ? (
        <textarea
          id={id}
          value={value}
          rows={4}
          aria-invalid={error ? true : undefined}
          aria-describedby={describedBy}
          onChange={(e) => onChange(e.target.value)}
          className={`${control} mt-1.5 min-h-24 py-2.5 leading-6`}
          maxLength={rest.maxLength}
        />
      ) : (
        <input
          id={id}
          ref={inputRef}
          value={value}
          aria-invalid={error ? true : undefined}
          aria-describedby={describedBy}
          aria-required={rest.required || undefined}
          onChange={(e) => onChange(e.target.value)}
          className={`${control} mt-1.5 h-12`}
          type={rest.type ?? "text"}
          autoComplete={rest.autoComplete}
          maxLength={rest.maxLength}
        />
      )}
    </div>
  );
}
