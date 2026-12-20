"use client";

import { Badge } from "@docrelay/ui/badge";
import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { Checkbox } from "@docrelay/ui/checkbox";
import { Dialog, DialogContent } from "@docrelay/ui/dialog";
import { TextField } from "@docrelay/ui/text-field";
import { useEffect, useRef, useState, type FormEvent } from "react";
import { flushSync } from "react-dom";

import type { AccountApi, AccountFailure, MfaSetup, StepUpAction } from "../../lib/account/accountApi.ts";
import { setupKey } from "../../lib/account/authenticator.ts";
import { failureText } from "../../lib/auth/failureText.ts";
import { isSecondFactor, normalizeCode, TOTP_CODE } from "../../lib/auth/secondFactor.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { AccountMessages } from "../../lib/i18n/messages/account.ts";
import type { AuthMessages } from "../../lib/i18n/messages/auth.ts";
import { QrCode } from "./QrCode.tsx";
import { StepUpDialog } from "./StepUpDialog.tsx";

type Flow =
  | { kind: "idle" }
  | { kind: "stepUp"; action: StepUpAction; notice: string | null }
  | { kind: "setup"; setup: MfaSetup }
  | { kind: "codes"; codes: string[] }
  | { kind: "disable" };

/*
 * BUS-17 two-step verification (I04-T02; design note I04 §5.9–§5.11, §5.13).
 *  - Set up: step-up (password) → BeginMfaSetup → the QR code and the setup key → the first code → ConfirmMfa → the ten
 *    recovery codes, shown once, to copy or download, with an acknowledgement.
 *  - Turn off: step-up (password) → a code or a recovery code → DisableMfa.
 *  - The otpauth URI, the secret and the codes live only in this component's state: never in web storage, the URL,
 *    router state or a log; they are dropped when a dialog closes and when the component unmounts. A download's Blob URL
 *    is revoked at once.
 *  - Confirm and disable rotate the session (the API replaced the cookie and signed out other devices); the status and
 *    the session list are reloaded. A 401 anywhere means this browser's session ended: the page reloads to sign-in.
 *  - An expired grant (403) asks for the step-up again; a changed state (409) reloads the status.
 */
export function MfaSettings({
  locale,
  api,
  enabled,
  copy,
  formError,
  onChanged,
  onSessionEnded,
}: {
  locale: Locale;
  api: AccountApi;
  enabled: boolean;
  copy: AccountMessages;
  formError: AuthMessages["formError"];
  /** Reloads the status and the session list; `announcement` is read out once. */
  onChanged: (announcement: string | null) => void;
  onSessionEnded: () => void;
}) {
  const [flow, setFlow] = useState<Flow>({ kind: "idle" });
  const [error, setError] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  /** Bumped whenever the user starts or leaves a flow, so a late BeginMfaSetup answer opens nothing (review F5). */
  const flowGeneration = useRef(0);

  // Leaving the page drops the URI, the key and the codes from the DOM synchronously, before the browser may keep the
  // page in its back/forward cache: a page restored later never shows them again (security review L-1).
  useEffect(() => {
    const leave = () => {
      flowGeneration.current += 1;
      flushSync(() => setFlow({ kind: "idle" }));
    };
    window.addEventListener("pagehide", leave);
    return () => window.removeEventListener("pagehide", leave);
  }, []);

  /** Failures every step handles the same way; true when handled. */
  function common(failure: AccountFailure, action: StepUpAction): boolean {
    if (failure.kind === "unauthenticated") {
      onSessionEnded();
      return true;
    }
    if (failure.kind === "forbidden") {
      setFlow({ kind: "stepUp", action, notice: copy.stepUp.expired });
      return true;
    }
    if (failure.kind === "conflict") {
      setFlow({ kind: "idle" });
      onChanged(copy.conflict);
      return true;
    }
    return false;
  }

  const messageOf = (failure: AccountFailure, wrong: string) =>
    failure.kind === "wrongFactor"
      ? wrong
      : failure.kind === "validation" || failure.kind === "notFound" || failure.kind === "forbidden" || failure.kind === "conflict"
        ? formError.unexpected
        : failureText(failure, formError);

  async function granted(action: StepUpAction) {
    if (action === "mfa.disable") {
      setError(null);
      setFlow({ kind: "disable" });
      return;
    }
    // The step-up dialog closes at once; the page shows the setup starting.
    const current = ++flowGeneration.current;
    setFlow({ kind: "idle" });
    setPending(true);
    const result = await api.beginSetup(locale);
    setPending(false);
    if (current !== flowGeneration.current) return;
    if (result.ok) {
      setError(null);
      setFlow({ kind: "setup", setup: result.value });
    } else if (!common(result.failure, "mfa.setup")) {
      setFlow({ kind: "idle" });
      setError(messageOf(result.failure, formError.unexpected));
    }
  }

  return (
    <section aria-labelledby="mfa-heading" className="flex flex-col gap-4 rounded-dr-lg border border-dr-border bg-dr-surface p-4 tablet:p-6" data-mfa-settings>
      <div className="flex flex-wrap items-center gap-3">
        <h2 id="mfa-heading" className="type-section">
          {copy.mfa.heading}
        </h2>
        <Badge tone={enabled ? "success" : "neutral"} data-mfa-state={enabled ? "on" : "off"}>
          {enabled ? copy.mfa.on : copy.mfa.off}
        </Badge>
      </div>
      <p className="type-body text-dr-muted">{enabled ? copy.mfa.onBody : copy.mfa.offBody}</p>
      {error !== null && (
        <Banner tone="error" title={formError.title}>
          {error}
        </Banner>
      )}
      <div>
        <Button
          type="button"
          intent={enabled ? "secondary" : "primary"}
          loading={pending}
          onClick={() => {
            flowGeneration.current += 1;
            setError(null);
            setFlow({ kind: "stepUp", action: enabled ? "mfa.disable" : "mfa.setup", notice: null });
          }}
        >
          {enabled ? copy.mfa.turnOff : copy.mfa.setUp}
        </Button>
      </div>

      <StepUpDialog
        // A setup step-up on a page that turned out to be stale (MFA was turned on elsewhere) closes once the status
        // reload shows it; the button then offers to turn MFA off (review F6).
        open={flow.kind === "stepUp" && !(flow.action === "mfa.setup" && enabled)}
        locale={locale}
        api={api}
        action={flow.kind === "stepUp" ? flow.action : "mfa.setup"}
        // mfa.setup takes the factor at step-up only when MFA is on (re-enrolment, not offered here); mfa.disable never.
        needsCode={false}
        notice={flow.kind === "stepUp" ? flow.notice : null}
        copy={copy}
        formError={formError}
        onOpenChange={(open) => !open && setFlow({ kind: "idle" })}
        onGranted={() => void granted(flow.kind === "stepUp" ? flow.action : "mfa.setup")}
        onFailure={(failure) => {
          const action = flow.kind === "stepUp" ? flow.action : "mfa.setup";
          // A 422 at a setup step-up may mean MFA is already on elsewhere (the factor is then required): re-read it.
          if (failure.kind === "wrongFactor" && action === "mfa.setup") onChanged(null);
          return common(failure, action);
        }}
      />

      {flow.kind === "setup" && (
        <SetupDialog
          locale={locale}
          api={api}
          setup={flow.setup}
          copy={copy}
          formError={formError}
          messageOf={messageOf}
          onClose={() => setFlow({ kind: "idle" })}
          onFailure={(failure) => {
            if (failure.kind !== "conflict") return common(failure, "mfa.setup");
            setFlow({ kind: "idle" });
            onChanged(copy.setup.expired);
            return true;
          }}
          onConfirmed={(codes) => {
            setFlow({ kind: "codes", codes });
            onChanged(copy.mfa.enabled);
          }}
        />
      )}

      {flow.kind === "codes" && <CodesDialog codes={flow.codes} copy={copy} onClose={() => setFlow({ kind: "idle" })} />}

      {flow.kind === "disable" && (
        <DisableDialog
          locale={locale}
          api={api}
          copy={copy}
          formError={formError}
          messageOf={messageOf}
          onClose={() => setFlow({ kind: "idle" })}
          onFailure={(failure) => common(failure, "mfa.disable")}
          onDisabled={() => {
            setFlow({ kind: "idle" });
            onChanged(copy.mfa.disabled);
          }}
        />
      )}
    </section>
  );
}

type StepProps = {
  locale: Locale;
  api: AccountApi;
  copy: AccountMessages;
  formError: AuthMessages["formError"];
  messageOf: (failure: AccountFailure, wrong: string) => string;
  onClose: () => void;
  onFailure: (failure: AccountFailure) => boolean;
};

function SetupDialog({ locale, api, setup, copy, formError, messageOf, onClose, onFailure, onConfirmed }: StepProps & { setup: MfaSetup; onConfirmed: (codes: string[]) => void }) {
  const [code, setCode] = useState("");
  const [fieldError, setFieldError] = useState<string | undefined>(undefined);
  const [failure, setFailure] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  const inFlight = useRef(false);
  const input = useRef<HTMLInputElement>(null);
  const key = setupKey(setup.otpAuthUri);

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (inFlight.current) return;
    const value = normalizeCode(code);
    if (!TOTP_CODE.test(value)) {
      setFieldError(copy.setup.codeShape);
      input.current?.focus();
      return;
    }
    inFlight.current = true;
    setPending(true);
    setFieldError(undefined);
    setFailure(null);
    const result = await api.confirm(setup.setupId, value, locale);
    inFlight.current = false;
    setPending(false);
    setCode("");
    if (result.ok) return onConfirmed(result.value.codes);
    if (onFailure(result.failure)) return;
    setFailure(messageOf(result.failure, copy.setup.wrongCode));
    input.current?.focus();
  }

  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent title={copy.setup.title} description={copy.setup.scan} closeLabel={copy.close}>
        <form noValidate method="post" onSubmit={submit} className="flex flex-col gap-4" data-setup-form>
          <div className="flex justify-center">
            <QrCode text={setup.otpAuthUri} label={copy.setup.qrLabel} />
          </div>
          {key !== null && (
            <div className="flex flex-col gap-1">
              <p className="type-body text-dr-muted">{copy.setup.manual}</p>
              <p className="type-body font-mono break-all select-all" data-setup-key>
                {key}
              </p>
            </div>
          )}
          {failure !== null && (
            <Banner tone="error" title={formError.title}>
              {failure}
            </Banner>
          )}
          <TextField
            ref={input}
            label={copy.setup.codeLabel}
            hint={copy.setup.codeHint}
            value={code}
            onChange={(event) => setCode(event.target.value)}
            autoComplete="one-time-code"
            inputMode="numeric"
            maxLength={8}
            required
            error={fieldError}
          />
          <div className="flex flex-wrap justify-end gap-2">
            <Button type="button" intent="secondary" onClick={onClose} disabled={pending}>
              {copy.cancel}
            </Button>
            <Button type="submit" loading={pending}>
              {copy.setup.confirm}
            </Button>
          </div>
        </form>
      </DialogContent>
    </Dialog>
  );
}

/**
 * The ten recovery codes, shown once. Until the acknowledgement is ticked the dialog cannot be dismissed — not by
 * Escape, the overlay or the close button — because closing it loses the codes for good (review F1); an attempt says so.
 */
function CodesDialog({ codes, copy, onClose }: { codes: string[]; copy: AccountMessages; onClose: () => void }) {
  const [acknowledged, setAcknowledged] = useState(false);
  const [blocked, setBlocked] = useState(false);
  const [copied, setCopied] = useState<"copied" | "failed" | null>(null);
  const text = `${copy.codes.fileHeader}\n\n${codes.join("\n")}\n`;

  async function copyCodes() {
    try {
      await navigator.clipboard.writeText(codes.join("\n"));
      setCopied("copied");
    } catch {
      setCopied("failed");
    }
  }

  function download() {
    const url = URL.createObjectURL(new Blob([text], { type: "text/plain;charset=utf-8" }));
    try {
      const link = document.createElement("a");
      link.href = url;
      link.download = copy.codes.fileName;
      link.rel = "noopener";
      link.click();
    } finally {
      URL.revokeObjectURL(url); // at once: the codes never stay reachable through a URL
    }
  }

  return (
    <Dialog
      open
      onOpenChange={(open) => {
        if (open) return;
        if (acknowledged) onClose();
        else setBlocked(true);
      }}
    >
      <DialogContent
        title={copy.codes.title}
        description={copy.codes.body}
        closeLabel={copy.close}
        footer={
          <Button type="button" onClick={onClose} disabled={!acknowledged}>
            {copy.codes.done}
          </Button>
        }
      >
        <div className="flex flex-col gap-4">
          <ol aria-label={copy.codes.listLabel} className="grid grid-cols-1 gap-2 font-mono tablet:grid-cols-2" data-recovery-codes>
            {codes.map((code) => (
              <li key={code} className="rounded-dr-md border border-dr-border bg-dr-subtle px-3 py-2 select-all">
                {code}
              </li>
            ))}
          </ol>
          <div className="flex flex-wrap gap-2">
            <Button type="button" intent="secondary" size="sm" onClick={() => void copyCodes()}>
              {copy.codes.copy}
            </Button>
            <Button type="button" intent="secondary" size="sm" onClick={download}>
              {copy.codes.download}
            </Button>
          </div>
          <p role="status" className="type-caption text-dr-muted">
            {copied === "copied" ? copy.codes.copied : copied === "failed" ? copy.codes.copyFailed : ""}
          </p>
          {blocked && !acknowledged && <Banner tone="warning" title={copy.codes.closeBlocked} />}
          <Checkbox checked={acknowledged} onCheckedChange={(checked) => setAcknowledged(checked === true)} label={copy.codes.acknowledge} />
        </div>
      </DialogContent>
    </Dialog>
  );
}

function DisableDialog({ locale, api, copy, formError, messageOf, onClose, onFailure, onDisabled }: StepProps & { onDisabled: () => void }) {
  const [code, setCode] = useState("");
  const [fieldError, setFieldError] = useState<string | undefined>(undefined);
  const [failure, setFailure] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  const inFlight = useRef(false);

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (inFlight.current) return;
    const value = normalizeCode(code);
    if (!isSecondFactor(value)) return setFieldError(copy.disable.codeShape);
    inFlight.current = true;
    setPending(true);
    setFieldError(undefined);
    setFailure(null);
    const result = await api.disable(value, locale);
    inFlight.current = false;
    setPending(false);
    setCode("");
    if (result.ok) return onDisabled();
    if (onFailure(result.failure)) return;
    setFailure(messageOf(result.failure, copy.disable.wrong));
  }

  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent size="sm" title={copy.disable.title} description={copy.disable.body} closeLabel={copy.close}>
        <form noValidate method="post" onSubmit={submit} className="flex flex-col gap-4" data-disable-form>
          {failure !== null && (
            <Banner tone="error" title={formError.title}>
              {failure}
            </Banner>
          )}
          <TextField
            label={copy.disable.codeLabel}
            value={code}
            onChange={(event) => setCode(event.target.value)}
            autoComplete="one-time-code"
            autoCapitalize="none"
            autoCorrect="off"
            spellCheck={false}
            maxLength={24}
            required
            error={fieldError}
          />
          <div className="flex flex-wrap justify-end gap-2">
            <Button type="button" intent="secondary" onClick={onClose} disabled={pending}>
              {copy.cancel}
            </Button>
            <Button type="submit" intent="danger" loading={pending}>
              {copy.disable.submit}
            </Button>
          </div>
        </form>
      </DialogContent>
    </Dialog>
  );
}
