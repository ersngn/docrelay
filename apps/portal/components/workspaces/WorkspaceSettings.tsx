"use client";

import { Banner } from "@docrelay/ui/banner";
import { Button } from "@docrelay/ui/button";
import { LoadingState } from "@docrelay/ui/loading-state";
import { PageHeader } from "@docrelay/ui/page-header";
import { RadioGroup } from "@docrelay/ui/radio-group";
import { Select, type SelectOption } from "@docrelay/ui/select";
import { TextField } from "@docrelay/ui/text-field";
import { useRouter } from "next/navigation";
import { useCallback, useEffect, useRef, useState, type FormEvent } from "react";

import type { FieldFailure } from "../../lib/auth/identityApi.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { SettingsMessages } from "../../lib/i18n/messages/settings.ts";
import { createSettingsApi, type SettingsFailure, type SettingsResult, type SettingsView, type WorkspaceView } from "../../lib/workspaces/settingsApi.ts";
import { failureNotice, failureText, type Notice } from "../../lib/workspaces/settingsNotices.ts";
import {
  defaultsChanges,
  defaultsValues,
  fieldErrorKey,
  normalizedName,
  workspaceChanges,
  workspaceValues,
  type DefaultsValues,
  type FieldErrorKey,
  type WorkspaceValues,
} from "../../lib/workspaces/settingsForm.ts";
import { useHydrated } from "../auth/useHydrated.ts";
import { useUnsavedChanges } from "../templates/useUnsavedChanges.tsx";

type Loaded<T> = { value: T; etag: string };
type WorkspaceField = "name" | "locale" | "timeZone";
type Which = "both" | "workspace" | "settings";
type Fetched = [SettingsResult<WorkspaceView> | null, SettingsResult<SettingsView> | null];

/*
 * BUS-17 workspace settings (W02-T02; design W02.md §6, ADR-023). Two forms, each with its own resource and ETag (the
 * workspace tag and the settings tag are independent): saving one never stales the other.
 *  - Only the changed members are sent; nothing is sent when nothing changed.
 *  - 412/428: the user's input is kept and "Load latest values" replaces it with the server's (never silently).
 *  - An ambiguous outcome (network, 503) is never shown as saved: the user loads the latest values first.
 *  - Billing country and currency are shown read-only (the billing flow changes them); retention is read-only (D-03 open);
 *    the reminder default is unavailable until reminder policies exist (N02) and is never sent.
 *  - Leaving with unsaved changes asks first (the builder's guard; R-4: the browser's Back button is not intercepted).
 * The page is for Owner and Admin only; the API authorizes every request again.
 */
export function WorkspaceSettings({
  locale,
  workspaceId,
  copy,
  timeZones,
}: {
  locale: Locale;
  workspaceId: string;
  copy: SettingsMessages;
  timeZones: readonly SelectOption[];
}) {
  const [api] = useState(() => createSettingsApi(workspaceId));
  const router = useRouter();
  const hydrated = useHydrated();
  const [workspace, setWorkspace] = useState<Loaded<WorkspaceView> | null>(null);
  const [settings, setSettings] = useState<Loaded<SettingsView> | null>(null);
  const [loadFailure, setLoadFailure] = useState<SettingsFailure | null>(null);
  const [ws, setWs] = useState<WorkspaceValues | null>(null);
  const [defaults, setDefaults] = useState<DefaultsValues | null>(null);
  const [wsErrors, setWsErrors] = useState<Partial<Record<WorkspaceField, FieldErrorKey>>>({});
  const [wsNotice, setWsNotice] = useState<Notice | null>(null);
  const [defaultsNotice, setDefaultsNotice] = useState<Notice | null>(null);
  const [savingWs, setSavingWs] = useState(false);
  const [savingDefaults, setSavingDefaults] = useState(false);
  const [defaultsError, setDefaultsError] = useState(false);
  /** A save or a "Load latest values" is in flight: one at a time (code review m-3); the fields are locked meanwhile (m-4). */
  const [busy, setBusy] = useState(false);
  const inFlight = useRef(false);
  const wsNoticeRef = useRef<HTMLDivElement>(null);
  const defaultsNoticeRef = useRef<HTMLDivElement>(null);

  const fetchResources = useCallback((which: Which, signal?: AbortSignal) => Promise.all([
    which === "settings" ? null : api.workspace(locale, signal),
    which === "workspace" ? null : api.settings(locale, signal),
  ]), [api, locale]);

  const apply = useCallback((which: Which, [w, s]: Fetched) => {
    const failed = (w !== null && !w.ok ? w.failure : null) ?? (s !== null && !s.ok ? s.failure : null);
    if (failed !== null) {
      if (failed.kind === "unauthenticated") {
        // eslint-disable-next-line @next/next/no-location-assign-relative-destination
        window.location.assign(`/${locale}/login?reason=expired&returnTo=${encodeURIComponent(`/${locale}/w/${workspaceId}/settings`)}`);
        return;
      }
      if (which === "both") setLoadFailure(failed);
      else (which === "workspace" ? setWsNotice : setDefaultsNotice)({ tone: "error", text: failureText(failed, copy) });
      return;
    }
    setLoadFailure(null);
    if (w?.ok) {
      setWorkspace({ value: w.value, etag: w.etag });
      setWs(workspaceValues(w.value));
      setWsErrors({});
    }
    if (s?.ok) {
      setSettings({ value: s.value, etag: s.etag });
      setDefaults(defaultsValues(s.value));
    }
  }, [copy, locale, workspaceId]);

  const load = useCallback(async (which: Which) => apply(which, await fetchResources(which)), [apply, fetchResources]);

  useEffect(() => {
    const abort = new AbortController();
    void fetchResources("both", abort.signal).then((fetched) => {
      if (!abort.signal.aborted) apply("both", fetched);
    });
    return () => abort.abort();
  }, [apply, fetchResources]);

  const wsChanges = workspace && ws ? workspaceChanges(workspace.value, ws) : null;
  const defaultsChange = settings && defaults ? defaultsChanges(settings.value, defaults) : null;
  const unsaved = useUnsavedChanges(wsChanges !== null || defaultsChange !== null, { ...copy.unsaved, close: copy.close });

  useEffect(() => {
    if (wsNotice) wsNoticeRef.current?.focus();
  }, [wsNotice]);
  useEffect(() => {
    if (defaultsNotice) defaultsNoticeRef.current?.focus();
  }, [defaultsNotice]);

  async function saveWorkspace(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (inFlight.current || workspace === null || ws === null) return;
    if (normalizedName(ws.name) === "") {
      setWsErrors({ name: "required" }); // the server's rule; answered without a request (review n-4)
      return;
    }
    const body = workspaceChanges(workspace.value, ws);
    if (body === null) {
      setWsNotice({ tone: "info", text: copy.workspace.noChanges });
      return;
    }
    inFlight.current = true;
    setBusy(true);
    setSavingWs(true);
    setWsNotice(null);
    setWsErrors({});
    try {
      const result = await api.updateWorkspace(body, workspace.etag, locale);
      if (result.ok) {
        setWorkspace({ value: result.value, etag: result.etag });
        setWs(workspaceValues(result.value));
        setWsNotice({ tone: "success", text: copy.workspace.saved });
        // The shell (workspace switcher, server-rendered) shows the new name; this component keeps its state.
        router.refresh();
        return;
      }
      const fields = result.failure.kind === "validation" ? workspaceFieldErrors(result.failure.fields) : {};
      setWsErrors(fields);
      setWsNotice(failureNotice(result.failure, result.requestSent, Object.keys(fields).length > 0, copy));
    } finally {
      inFlight.current = false;
      setBusy(false);
      setSavingWs(false);
    }
  }

  async function saveDefaults(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (inFlight.current || settings === null || defaults === null) return;
    const body = defaultsChanges(settings.value, defaults);
    if (body === null) {
      setDefaultsNotice({ tone: "info", text: copy.defaults.noChanges });
      return;
    }
    inFlight.current = true;
    setBusy(true);
    setSavingDefaults(true);
    setDefaultsNotice(null);
    setDefaultsError(false);
    try {
      const result = await api.updateSettings(body, settings.etag, locale);
      if (result.ok) {
        setSettings({ value: result.value, etag: result.etag });
        setDefaults(defaultsValues(result.value));
        setDefaultsNotice({ tone: "success", text: copy.defaults.saved });
        return;
      }
      const fieldError = result.failure.kind === "validation" && result.failure.fields.some((f) => f.field === "defaultAccessPolicy");
      setDefaultsError(fieldError);
      setDefaultsNotice(failureNotice(result.failure, result.requestSent, fieldError, copy));
    } finally {
      inFlight.current = false;
      setBusy(false);
      setSavingDefaults(false);
    }
  }

  async function loadLatest(which: "workspace" | "settings") {
    if (inFlight.current) return;
    inFlight.current = true;
    setBusy(true);
    (which === "workspace" ? setWsNotice : setDefaultsNotice)(null);
    if (which === "settings") setDefaultsError(false);
    try {
      await load(which);
    } finally {
      inFlight.current = false;
      setBusy(false);
    }
  }

  /** An edit makes a success or info notice stale (review n-2); warnings and errors stay until acted on. */
  const edited = (clear: typeof setWsNotice, notice: Notice | null) => {
    if (notice?.tone === "success" || notice?.tone === "info") clear(null);
  };

  const header = <PageHeader title={copy.title} description={copy.description} />;
  if (loadFailure !== null) {
    return (
      <div data-workspace-settings>
        {header}
        <Banner tone="error" title={copy.loadFailed} action={<Button intent="secondary" onClick={() => void load("both")} data-settings-retry>{copy.retry}</Button>}>
          {failureText(loadFailure, copy)}
        </Banner>
      </div>
    );
  }
  if (workspace === null || settings === null || ws === null || defaults === null) {
    return (
      <div data-workspace-settings>
        {header}
        <LoadingState label={copy.loading} />
      </div>
    );
  }

  const retention = settings.value.retentionDays === null
    ? copy.defaults.retentionNotConfigured
    : copy.defaults.retentionDays.replace("{days}", String(settings.value.retentionDays));

  return (
    <div className="flex flex-col gap-8" data-workspace-settings>
      {header}
      {unsaved.dialog}

      <section aria-labelledby="settings-workspace" className="flex max-w-2xl flex-col gap-4" data-settings-section="workspace">
        <h2 id="settings-workspace" className="type-section">{copy.workspace.heading}</h2>
        <NoticeBox notice={wsNotice} innerRef={wsNoticeRef} copy={copy} onLoadLatest={() => void loadLatest("workspace")} name="workspace" />
        <form noValidate method="post" onSubmit={saveWorkspace} className="flex flex-col gap-5" data-settings-form="workspace">
          <TextField
            label={copy.workspace.nameLabel}
            hint={copy.workspace.nameHint}
            autoComplete="organization"
            required
            maxLength={400}
            value={ws.name}
            disabled={busy}
            onChange={(e) => {
              setWs({ ...ws, name: e.target.value });
              edited(setWsNotice, wsNotice);
            }}
            error={wsErrors.name ? copy.errors.name[wsErrors.name] : undefined}
            data-settings-name
          />
          <div className="flex flex-col gap-2">
            <Select
              label={copy.workspace.localeLabel}
              options={[
                { value: "tr", label: copy.workspace.localeOptions.tr },
                { value: "en", label: copy.workspace.localeOptions.en },
              ]}
              required
              name="locale"
              value={ws.locale}
              disabled={busy}
              onValueChange={(value) => {
                setWs({ ...ws, locale: value === "en" ? "en" : "tr" });
                edited(setWsNotice, wsNotice);
              }}
              error={wsErrors.locale ? copy.errors.locale.invalid : undefined}
            />
            <p className="type-caption text-dr-muted" data-settings-note="locale">{copy.workspace.localeNote}</p>
          </div>
          <div className="flex flex-col gap-2">
            <Select
              label={copy.workspace.timeZoneLabel}
              hint={copy.workspace.timeZoneHint}
              options={timeZones}
              required
              name="timeZone"
              value={ws.timeZone}
              disabled={busy}
              onValueChange={(value) => {
                setWs({ ...ws, timeZone: value });
                edited(setWsNotice, wsNotice);
              }}
              error={wsErrors.timeZone ? copy.errors.timeZone.invalid : undefined}
            />
            <p className="type-caption text-dr-muted" data-settings-note="timeZone">{copy.workspace.timeZoneNote}</p>
          </div>
          <dl className="flex flex-col gap-2 rounded-dr-md border border-dr-border p-4" data-settings-billing>
            <dt className="type-label">{copy.workspace.billingHeading}</dt>
            <dd className="flex flex-wrap gap-x-6 gap-y-1 text-dr-text">
              <span>
                <span className="text-dr-muted">{copy.workspace.billingCountryLabel}: </span>
                <span data-settings-billing-country>{workspace.value.billingCountry}</span>
              </span>
              <span>
                <span className="text-dr-muted">{copy.workspace.currencyLabel}: </span>
                <span data-settings-currency>{workspace.value.currency}</span>
              </span>
            </dd>
            <dd className="type-caption text-dr-muted">{copy.workspace.billingNote}</dd>
          </dl>
          <div>
            <Button type="submit" loading={savingWs} disabled={!hydrated || busy} data-settings-save="workspace">
              {savingWs ? copy.workspace.saving : copy.workspace.save}
            </Button>
          </div>
        </form>
      </section>

      <section aria-labelledby="settings-defaults" className="flex max-w-2xl flex-col gap-4" data-settings-section="defaults">
        <h2 id="settings-defaults" className="type-section">{copy.defaults.heading}</h2>
        <p className="text-dr-muted" data-settings-note="prospective">{copy.defaults.intro}</p>
        <NoticeBox notice={defaultsNotice} innerRef={defaultsNoticeRef} copy={copy} onLoadLatest={() => void loadLatest("settings")} name="defaults" />
        <form noValidate method="post" onSubmit={saveDefaults} className="flex flex-col gap-5" data-settings-form="defaults">
          <RadioGroup
            legend={copy.defaults.accessLabel}
            name="defaultAccessPolicy"
            value={defaults.defaultAccessPolicy}
            disabled={busy}
            error={defaultsError ? copy.errors.defaultAccessPolicy.invalid : undefined}
            onValueChange={(value) => {
              setDefaults({ defaultAccessPolicy: value === "email_otp" ? "email_otp" : "link_only" });
              edited(setDefaultsNotice, defaultsNotice);
            }}
            options={(["link_only", "email_otp"] as const).map((value) => ({
              value,
              label: copy.defaults.accessOptions[value].label,
              description: copy.defaults.accessOptions[value].description,
            }))}
          />
          <div className="flex flex-col gap-1" data-settings-reminder>
            <span className="type-label">{copy.defaults.reminderLabel}</span>
            <span className="text-dr-text">{copy.defaults.reminderNone}</span>
            <span className="type-caption text-dr-muted">{copy.defaults.reminderHint}</span>
          </div>
          <div className="flex flex-col gap-1" data-settings-retention>
            <span className="type-label">{copy.defaults.retentionLabel}</span>
            <span className="text-dr-text">{retention}</span>
            <span className="type-caption text-dr-muted">{copy.defaults.retentionHint}</span>
          </div>
          <div>
            <Button type="submit" loading={savingDefaults} disabled={!hydrated || busy} data-settings-save="defaults">
              {savingDefaults ? copy.defaults.saving : copy.defaults.save}
            </Button>
          </div>
        </form>
      </section>
    </div>
  );
}

function NoticeBox({
  notice,
  innerRef,
  copy,
  onLoadLatest,
  name,
}: {
  notice: Notice | null;
  innerRef: React.RefObject<HTMLDivElement | null>;
  copy: SettingsMessages;
  onLoadLatest: () => void;
  name: string;
}) {
  if (notice === null) return null;
  return (
    <div ref={innerRef} tabIndex={-1} data-settings-notice={name} data-notice-tone={notice.tone}>
      <Banner
        tone={notice.tone}
        title={notice.title}
        action={notice.reload ? <Button intent="secondary" onClick={onLoadLatest} data-settings-load-latest={name}>{copy.failures.loadLatest}</Button> : undefined}
      >
        {notice.text}
      </Banner>
    </div>
  );
}

function workspaceFieldErrors(fields: readonly FieldFailure[]): Partial<Record<WorkspaceField, FieldErrorKey>> {
  const errors: Partial<Record<WorkspaceField, FieldErrorKey>> = {};
  for (const { field, code } of fields) {
    if (field === "name" || field === "locale" || field === "timeZone") errors[field] = fieldErrorKey(code);
  }
  return errors;
}
