"use client";

import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { Dialog, DialogContent } from "@docrelay/ui/dialog";
import { TextField } from "@docrelay/ui/text-field";
import { useRef, useState, type FormEvent } from "react";

import type { AccountApi, AccountFailure, StepUpAction } from "../../lib/account/accountApi.ts";
import { failureText } from "../../lib/auth/failureText.ts";
import { isSecondFactor, normalizeCode } from "../../lib/auth/secondFactor.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { AccountMessages } from "../../lib/i18n/messages/account.ts";
import type { AuthMessages } from "../../lib/i18n/messages/auth.ts";
import { PasswordField } from "../auth/PasswordField.tsx";

/*
 * The step-up prompt (I04-T02; design note I04 §5.10, §5.13): the password, plus — when the action takes the second
 * factor at step-up and MFA is on — a code. On success the API holds a five-minute grant bound to this session and the
 * action; the page never sees or keeps it, and the caller continues with the protected operation at once. The password
 * and the code are cleared after every answer and on close, and are never put in a URL, storage or a log. Every wrong
 * factor is the same 422; a rate limit states the wait. The dialog opens only from a click on the hydrated page, so its
 * form is never submitted natively (A8.7).
 */
export function StepUpDialog({
  open,
  locale,
  api,
  action,
  needsCode,
  notice,
  copy,
  formError,
  onOpenChange,
  onGranted,
  onFailure,
}: {
  open: boolean;
  locale: Locale;
  api: AccountApi;
  action: StepUpAction;
  needsCode: boolean;
  /** Shown above the form, e.g. "your confirmation expired". */
  notice: string | null;
  copy: Pick<AccountMessages, "stepUp" | "cancel" | "close">;
  formError: AuthMessages["formError"];
  onOpenChange: (open: boolean) => void;
  onGranted: () => void;
  /** Failures the page handles itself (the session ended). */
  onFailure: (failure: AccountFailure) => boolean;
}) {
  const [password, setPassword] = useState("");
  const [code, setCode] = useState("");
  const [errors, setErrors] = useState<{ passphrase?: string; code?: string }>({});
  const [failure, setFailure] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  const inFlight = useRef(false);

  function reset() {
    setPassword("");
    setCode("");
    setErrors({});
    setFailure(null);
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (inFlight.current) return;
    const factor = normalizeCode(code);
    const next: { passphrase?: string; code?: string } = {};
    if (password.length === 0) next.passphrase = copy.stepUp.passwordRequired;
    if (needsCode && !isSecondFactor(factor)) next.code = copy.stepUp.codeRequired;
    setErrors(next);
    if (next.passphrase !== undefined || next.code !== undefined) return;

    inFlight.current = true;
    setPending(true);
    setFailure(null);
    const result = await api.stepUp(action, password, needsCode ? factor : null, locale);
    inFlight.current = false;
    setPending(false);
    setPassword("");
    setCode("");
    if (result.ok) {
      reset();
      onGranted();
      return;
    }
    if (onFailure(result.failure)) return;
    const kind = result.failure.kind;
    setFailure(kind === "wrongFactor" ? copy.stepUp.wrong : kind === "validation" || kind === "forbidden" || kind === "notFound" || kind === "conflict" ? formError.unexpected : failureText(result.failure, formError));
  }

  return (
    <Dialog
      open={open}
      onOpenChange={(next) => {
        if (!next) reset();
        onOpenChange(next);
      }}
    >
      <DialogContent size="sm" title={copy.stepUp.title} description={needsCode ? copy.stepUp.bodyWithCode : copy.stepUp.body} closeLabel={copy.close}>
        <form noValidate method="post" onSubmit={submit} className="flex flex-col gap-4" data-step-up-form>
          {notice !== null && failure === null && <Banner tone="warning" title={notice} />}
          {failure !== null && (
            <Banner tone="error" title={formError.title}>
              {failure}
            </Banner>
          )}
          <PasswordField
            label={copy.stepUp.passwordLabel}
            autoComplete="current-password"
            value={password}
            onChange={(event) => setPassword(event.target.value)}
            required
            error={errors.passphrase}
            showLabel={copy.stepUp.showPassword}
            hideLabel={copy.stepUp.hidePassword}
          />
          {needsCode && (
            <TextField
              label={copy.stepUp.codeLabel}
              value={code}
              onChange={(event) => setCode(event.target.value)}
              autoComplete="one-time-code"
              autoCapitalize="none"
              autoCorrect="off"
              spellCheck={false}
              maxLength={24}
              required
              error={errors.code}
            />
          )}
          <div className="flex flex-wrap justify-end gap-2">
            <Button
              type="button"
              intent="secondary"
              onClick={() => {
                reset();
                onOpenChange(false);
              }}
              disabled={pending}
            >
              {copy.cancel}
            </Button>
            <Button type="submit" loading={pending}>
              {copy.stepUp.submit}
            </Button>
          </div>
        </form>
      </DialogContent>
    </Dialog>
  );
}
