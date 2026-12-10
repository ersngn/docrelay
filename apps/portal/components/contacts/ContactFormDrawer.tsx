"use client";

import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { Dialog, DialogContent } from "@docrelay/ui/dialog";
import { Drawer, DrawerContent } from "@docrelay/ui/drawer";
import { RadioGroup } from "@docrelay/ui/radio-group";
import { Select } from "@docrelay/ui/select";
import { TextField } from "@docrelay/ui/text-field";
import { zodResolver } from "@hookform/resolvers/zod";
import { useCallback, useEffect, useRef, useState, type FormEvent } from "react";
import { Controller, useForm } from "react-hook-form";
import { z } from "zod";

import type { Locale } from "../../lib/i18n/locales.ts";
import type { ContactMessages } from "../../lib/i18n/messages/contacts.ts";
import { createBody, formValuesOf, payloadFingerprint, updateBody } from "../../lib/contacts/contactBodies.ts";
import { isAmbiguous, type ContactApi, type ContactFailure, type LoadedContact } from "../../lib/contacts/contactApi.ts";
import { displayNameProblem, emailProblem, externalRefProblem, type ContactField, type ContactFormValues, type FieldProblem } from "../../lib/contacts/contactRules.ts";
import { apiFieldProblems, failureText } from "../../lib/contacts/failureText.ts";
import { OperationKeys } from "../../lib/contacts/operationKeys.ts";
import { goToSignIn } from "../../lib/contacts/text.ts";
import { useHydrated } from "../auth/useHydrated.ts";

/** Client-side guidance only (the shared rules of lib/contacts/contactRules.ts); the API validates again and decides. */
const schema = z.object({
  type: z.enum(["person", "organization", ""]).superRefine((v, ctx) => {
    if (v === "") ctx.addIssue({ code: "custom", message: "required" });
  }),
  displayName: z.string().superRefine((v, ctx) => {
    const problem = displayNameProblem(v);
    if (problem) ctx.addIssue({ code: "custom", message: problem });
  }),
  email: z.string().superRefine((v, ctx) => {
    const problem = emailProblem(v);
    if (problem) ctx.addIssue({ code: "custom", message: problem });
  }),
  locale: z.enum(["tr", "en", ""]).superRefine((v, ctx) => {
    if (v === "") ctx.addIssue({ code: "custom", message: "required" });
  }),
  externalRef: z.string().superRefine((v, ctx) => {
    const problem = externalRefProblem(v);
    if (problem) ctx.addIssue({ code: "custom", message: problem });
  }),
});

type Values = ContactFormValues;

/*
 * Create and edit drawer (BUS-09 "Ekle/düzenle (drawer)"). One open drawer = at most one logical operation at a time:
 *  - create: one Idempotency-Key per exact payload (C01-T02 D-2); "Try again" after an ambiguous outcome resends the same
 *    payload with the same key; any edit makes it a new operation;
 *  - edit: PATCH with the server ETag the drawer was opened with (D-1); only changed members are sent; `externalRef` is
 *    three-state (D-3): the Remove control or an emptied field clears an existing reference with `null`, and an empty
 *    field on a contact without one is omitted. A 412 keeps the user's input on screen and offers the latest version,
 *    which replaces the form only when the user asks; nothing is resent with a new ETag automatically;
 *  - nothing is normalized: a prohibited character is a field error (owner decision A);
 *  - closing with unsaved input asks first; a second click while sending does nothing; values never reach a URL.
 */
export function ContactFormDrawer({
  open,
  mode,
  loaded,
  api,
  locale,
  copy,
  closeLabel,
  onOpenChange,
  onSaved,
  onReloadLatest,
  onForbidden,
}: {
  open: boolean;
  mode: "create" | "edit";
  /** The contact and its server ETag (edit only). */
  loaded: LoadedContact | null;
  api: ContactApi;
  locale: Locale;
  copy: ContactMessages;
  closeLabel: string;
  onOpenChange: (open: boolean) => void;
  onSaved: (saved: LoadedContact, mode: "create" | "edit") => void;
  /** Loads the latest version (edit, after 412); resolves with it, or null when it could not be loaded. */
  onReloadLatest: () => Promise<LoadedContact | null>;
  onForbidden: () => void;
}) {
  const empty: Values = { type: "person", displayName: "", email: "", locale, externalRef: "" };
  const f = copy.form;
  // Escape, an outside click and the close button all ask first: nothing while a request is in flight, and a
  // confirmation when the form holds unsaved input. The open form reports both after each change.
  const formStatus = useRef({ dirty: false, busy: false });
  const [confirmDiscard, setConfirmDiscard] = useState(false);
  const reportStatus = useCallback((status: { dirty: boolean; busy: boolean }) => {
    formStatus.current = status;
  }, []);
  function requestClose() {
    if (formStatus.current.busy) return;
    if (formStatus.current.dirty) setConfirmDiscard(true);
    else onOpenChange(false);
  }
  return (
    <>
    <Drawer open={open} onOpenChange={(next) => (next ? onOpenChange(true) : requestClose())}>
      {open && (
        <FormBody
          key={`${mode}:${loaded?.contact.id ?? "new"}:${loaded?.etag ?? ""}`}
          mode={mode}
          loaded={loaded}
          initial={loaded ? formValuesOf(loaded.contact) : empty}
          api={api}
          locale={locale}
          copy={copy}
          closeLabel={closeLabel}
          requestClose={requestClose}
          onStatus={reportStatus}
          onSaved={onSaved}
          onReloadLatest={onReloadLatest}
          onForbidden={onForbidden}
        />
      )}
    </Drawer>
    <Dialog open={confirmDiscard} onOpenChange={setConfirmDiscard}>
      <DialogContent
        size="sm"
        title={f.discardTitle}
        description={f.discardBody}
        closeLabel={closeLabel}
        footer={
          <>
            <Button type="button" intent="secondary" onClick={() => setConfirmDiscard(false)} data-keep-editing>
              {f.keepEditing}
            </Button>
            <Button
              type="button"
              intent="danger"
              onClick={() => {
                setConfirmDiscard(false);
                formStatus.current = { dirty: false, busy: false };
                onOpenChange(false);
              }}
              data-discard
            >
              {f.discard}
            </Button>
          </>
        }
      />
    </Dialog>
    </>
  );
}

function FormBody({
  mode,
  loaded,
  initial,
  api,
  locale,
  copy,
  closeLabel,
  requestClose,
  onStatus,
  onSaved,
  onReloadLatest,
  onForbidden,
}: {
  mode: "create" | "edit";
  loaded: LoadedContact | null;
  initial: Values;
  requestClose: () => void;
  onStatus: (status: { dirty: boolean; busy: boolean }) => void;
  api: ContactApi;
  locale: Locale;
  copy: ContactMessages;
  closeLabel: string;
  onSaved: (saved: LoadedContact, mode: "create" | "edit") => void;
  onReloadLatest: () => Promise<LoadedContact | null>;
  onForbidden: () => void;
}) {
  const f = copy.form;
  const hydrated = useHydrated();
  const keys = useRef(new OperationKeys());
  const inFlight = useRef(false);
  const [current, setCurrent] = useState<LoadedContact | null>(loaded);
  const [removeReference, setRemoveReference] = useState(false);
  const [failure, setFailure] = useState<ContactFailure | null>(null);
  const [noChanges, setNoChanges] = useState(false);
  const [reloading, setReloading] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);
  const [mismatchAfterRetry, setMismatchAfterRetry] = useState(false);
  // The reference as it was before "Remove reference" emptied the field, restored when the user presses it again.
  const savedReference = useRef("");
  // The previous attempt ended ambiguously: a 412 now may mean that attempt was applied (security review Minor-3).
  const afterAmbiguous = useRef(false);
  const form = useForm<Values>({ resolver: zodResolver(schema), defaultValues: initial });
  const errors = form.formState.errors;
  const submitting = form.formState.isSubmitting;
  const hadReference = (current?.contact.externalRef ?? null) !== null;

  const errorText = (name: ContactField) => {
    const key = errors[name]?.message as FieldProblem | "duplicate" | undefined;
    if (key === "duplicate") return copy.failures.duplicate;
    return key ? f.errors[name][key] ?? f.errors[name].invalid : undefined;
  };

  const dirty = form.formState.isDirty || removeReference;
  useEffect(() => {
    onStatus({ dirty, busy: submitting });
  }, [dirty, submitting, onStatus]);

  async function save(values: Values) {
    setFailure(null);
    setNoChanges(false);
    setNotice(null);
    setMismatchAfterRetry(false);
    if (mode === "create") {
      const body = createBody(values);
      const key = keys.current.keyFor("create", payloadFingerprint(body));
      const result = await api.create(body, key, locale);
      return finish(result);
    }
    if (current === null) return;
    const body = updateBody(current.contact, values, removeReference);
    if (body === null) {
      setNoChanges(true);
      return;
    }
    const result = await api.update(current.contact.id, body, current.etag, locale);
    return finish(result);
  }

  function finish(result: Awaited<ReturnType<ContactApi["create"]>>) {
    if (result.ok) {
      keys.current.settle();
      onSaved(result.value, mode);
      return;
    }
    const failed = result.failure;
    const retriedAfterAmbiguous = afterAmbiguous.current;
    afterAmbiguous.current = isAmbiguous(failed);
    if (!isAmbiguous(failed)) keys.current.settle();
    if (failed.kind === "unauthenticated") {
      goToSignIn(locale);
      return;
    }
    if (failed.kind === "forbidden") onForbidden();
    if (failed.kind === "validation") {
      const problems = apiFieldProblems(failed.fields);
      // In visual order; only the first invalid field takes focus (accessibility review).
      const ordered = (["type", "displayName", "email", "locale", "externalRef"] as const).filter((field) => problems[field] !== undefined);
      ordered.forEach((field, index) => form.setError(field, { message: problems[field] }, { shouldFocus: index === 0 }));
      if (ordered.length > 0) {
        setFailure(null);
        return;
      }
    }
    if (failed.kind === "duplicate") {
      // Shown once, at the field (the summary banner points to it), not also as a second assertive banner.
      form.setError("email", { message: "duplicate" }, { shouldFocus: true });
      setFailure(null);
      return;
    }
    setMismatchAfterRetry(retriedAfterAmbiguous && failed.kind === "versionMismatch");
    setFailure(failed);
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (inFlight.current) return;
    inFlight.current = true;
    try {
      await form.handleSubmit(save)(event);
    } finally {
      inFlight.current = false;
    }
  }

  async function loadLatest() {
    setReloading(true);
    const latest = await onReloadLatest();
    setReloading(false);
    if (latest === null) return;
    keys.current.settle();
    afterAmbiguous.current = false;
    setCurrent(latest);
    setRemoveReference(false);
    setFailure(null);
    form.reset(formValuesOf(latest.contact));
    // The banner holding the focused button is gone: say what happened and put focus on the first field.
    setNotice(f.latestLoaded);
    requestAnimationFrame(() => form.setFocus("displayName"));
  }

  function toggleRemoval() {
    if (!removeReference) {
      savedReference.current = form.getValues("externalRef");
      form.setValue("externalRef", "", { shouldDirty: true });
      setNotice(f.referenceWillBeRemoved);
    } else {
      form.setValue("externalRef", savedReference.current, { shouldDirty: true });
      setNotice(f.referenceKept);
    }
    form.clearErrors("externalRef");
    setRemoveReference((value) => !value);
  }

  const ambiguous = failure !== null && isAmbiguous(failure);
  const failureMessage =
    failure === null
      ? null
      : mismatchAfterRetry
        ? copy.failures.versionMismatchAfterRetry
        : failureText(failure, mode === "create" ? "create" : "update", copy.failures);
  const hasFieldErrors = Object.keys(errors).length > 0;

  return (
    <>
      <DrawerContent
        title={mode === "create" ? f.createTitle : f.editTitle}
        description={f.description}
        closeLabel={closeLabel}
        footer={
          <>
            <Button type="button" intent="secondary" onClick={requestClose} disabled={submitting} data-contact-cancel>
              {f.cancel}
            </Button>
            <Button type="submit" form="contact-form" loading={submitting} disabled={!hydrated} data-contact-submit>
              {submitting ? f.submitting : ambiguous ? copy.failures.retry : mode === "create" ? f.submitCreate : f.submitEdit}
            </Button>
          </>
        }
      >
        <form id="contact-form" noValidate method="post" onSubmit={submit} className="flex flex-col gap-5" data-contact-form>
          {hasFieldErrors && failureMessage === null && <Banner tone="error" title={f.summary} live="assertive" />}
          {failureMessage !== null && (
            <Banner
              tone={ambiguous ? "warning" : "error"}
              title={failureMessage}
              live="assertive"
              action={
                failure?.kind === "versionMismatch" || failure?.kind === "preconditionRequired" ? (
                  <Button type="button" intent="secondary" size="sm" loading={reloading} onClick={loadLatest} data-load-latest>
                    {copy.failures.loadLatest}
                  </Button>
                ) : undefined
              }
            />
          )}
          {noChanges && <Banner tone="info" title={f.noChanges} live="polite" />}
          {/* Always mounted, so a change of its text is announced (accessibility review). */}
          <p className="sr-only" role="status" aria-live="polite" data-form-notice>
            {notice ?? ""}
          </p>
          {notice === f.latestLoaded && <Banner tone="info" title={f.latestLoaded} />}
          <Controller
            control={form.control}
            name="type"
            render={({ field }) => (
              <RadioGroup
                legend={f.typeLegend}
                orientation="horizontal"
                required
                name={field.name}
                value={field.value}
                onValueChange={field.onChange}
                options={[
                  { value: "person", label: copy.types.person },
                  { value: "organization", label: copy.types.organization },
                ]}
                error={errorText("type")}
              />
            )}
          />
          <TextField label={f.displayNameLabel} hint={f.displayNameHint} required autoComplete="off" maxLength={640} error={errorText("displayName")} {...form.register("displayName")} />
          <TextField label={f.emailLabel} type="email" required autoComplete="off" spellCheck={false} maxLength={320} error={errorText("email")} {...form.register("email")} />
          <Controller
            control={form.control}
            name="locale"
            render={({ field }) => (
              <Select
                label={f.localeLabel}
                placeholder={f.localePlaceholder}
                required
                name={field.name}
                value={field.value === "" ? undefined : field.value}
                onValueChange={field.onChange}
                options={[
                  { value: "tr", label: copy.locales.tr },
                  { value: "en", label: copy.locales.en },
                ]}
                error={errorText("locale")}
              />
            )}
          />
          <div className="flex flex-col gap-2" data-external-ref>
            <TextField
              label={f.externalRefLabel}
              hint={removeReference ? f.referenceWillBeRemoved : f.externalRefHint}
              autoComplete="off"
              spellCheck={false}
              maxLength={480}
              readOnly={removeReference}
              error={removeReference ? undefined : errorText("externalRef")}
              {...form.register("externalRef")}
            />
            {mode === "edit" && hadReference && (
              <div className="flex">
                <Button
                  type="button"
                  intent="ghost"
                  size="sm"
                  aria-pressed={removeReference}
                  onClick={toggleRemoval}
                  data-remove-reference
                >
                  {/* A constant name with aria-pressed: "Remove reference, pressed" means it will be removed. */}
                  {f.removeReference}
                </Button>
              </div>
            )}
          </div>
        </form>
      </DrawerContent>
    </>
  );
}
