import type { components, paths } from "@docrelay/api-types";
import createClient from "openapi-fetch";

import { failureOf, type FieldFailure, type IdentityFailure } from "../auth/identityApi.ts";
import type { Locale } from "../i18n/locales.ts";

/*
 * Browser client of the W02 workspace settings operations (ADR-023) through the portal's own origin: GetWorkspace and
 * UpdateWorkspace (name, locale, time zone), GetWorkspaceSettings and UpdateWorkspaceSettings (the defaults for new
 * requests). Each loaded or changed resource comes with the server's ETag, which is the only source of the next If-Match
 * (the workspace tag and the settings tag are independent). Nothing is retried: a PATCH is not idempotent by key, and a
 * repeat after a lost answer is a 412 the user resolves by loading the latest values. API error text is never shown:
 * failures are kinds, worded by the portal.
 */
export type WorkspaceView = components["schemas"]["WorkspaceView"];
export type SettingsView = components["schemas"]["SettingsView"];
export type WorkspaceUpdate = components["schemas"]["WorkspaceUpdate"];
export type SettingsUpdate = components["schemas"]["SettingsUpdate"];

export type SettingsFailure =
  | IdentityFailure
  | { kind: "forbidden" }
  | { kind: "notFound" }
  | { kind: "versionMismatch" }
  | { kind: "preconditionRequired" }
  | { kind: "domainValidation"; fields: readonly FieldFailure[] };

export type SettingsResult<T> = { ok: true; value: T; etag: string } | { ok: false; failure: SettingsFailure; requestSent: boolean };

/** Outcomes after which a PATCH may or may not have been applied: the user reloads before deciding again. */
export function isAmbiguous(failure: SettingsFailure): boolean {
  return failure.kind === "network" || failure.kind === "unavailable" || failure.kind === "unexpected";
}

/** The tag no longer matches what the user edited: load the latest values (their input is kept until they do). */
export function isStale(failure: SettingsFailure): boolean {
  return failure.kind === "versionMismatch" || failure.kind === "preconditionRequired";
}

function codeOf(problem: unknown): unknown {
  return typeof problem === "object" && problem !== null && "code" in problem ? (problem as { code: unknown }).code : null;
}

function fieldsOf(problem: unknown): FieldFailure[] {
  const errors = typeof problem === "object" && problem !== null && "errors" in problem ? (problem as { errors: unknown }).errors : null;
  return Array.isArray(errors)
    ? errors.filter((e): e is FieldFailure => typeof e === "object" && e !== null && typeof e.field === "string" && typeof e.code === "string")
    : [];
}

export function settingsFailureOf(response: Response, problem: unknown): SettingsFailure {
  const code = codeOf(problem);
  if (response.status === 403 && code === "FORBIDDEN") return { kind: "forbidden" };
  if (response.status === 404) return { kind: "notFound" };
  if (response.status === 412) return { kind: "versionMismatch" };
  if (response.status === 428) return { kind: "preconditionRequired" };
  if (response.status === 422 && code === "DOMAIN_VALIDATION_FAILED") return { kind: "domainValidation", fields: fieldsOf(problem) };
  return failureOf(response, problem);
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const VERSION = /^[1-9][0-9]{0,18}$/;

export function isWorkspaceView(value: unknown): value is WorkspaceView {
  const w = value as Partial<WorkspaceView> | null;
  return typeof w === "object" && w !== null && typeof w.id === "string" && UUID.test(w.id) && typeof w.name === "string"
    && (w.locale === "tr" || w.locale === "en") && typeof w.timeZone === "string" && typeof w.billingCountry === "string"
    && (w.currency === "TRY" || w.currency === "USD") && typeof w.role === "string" && typeof w.version === "string" && VERSION.test(w.version);
}

export function isSettingsView(value: unknown): value is SettingsView {
  const s = value as Partial<SettingsView> | null;
  return typeof s === "object" && s !== null && typeof s.workspaceId === "string" && UUID.test(s.workspaceId)
    && (s.defaultAccessPolicy === "link_only" || s.defaultAccessPolicy === "email_otp")
    && (s.defaultReminderPolicyId === null || (typeof s.defaultReminderPolicyId === "string" && UUID.test(s.defaultReminderPolicyId)))
    && (s.retentionDays === null || (typeof s.retentionDays === "number" && Number.isInteger(s.retentionDays) && s.retentionDays >= 1))
    && typeof s.version === "string" && VERSION.test(s.version);
}

export function createSettingsApi(workspaceId: string, send: typeof fetch = (...request) => fetch(...request), origin = "") {
  const client = createClient<paths>({ baseUrl: `${origin}/api/v1`, credentials: "same-origin", cache: "no-store", fetch: send });
  const path = { workspaceId };
  let csrfToken: string | null = null;
  // Security review L-1: an answer about another workspace is never shown or used as the next If-Match.
  const requested = workspaceId.toLowerCase();
  const ownWorkspace = (value: unknown): value is WorkspaceView => isWorkspaceView(value) && value.id.toLowerCase() === requested;
  const ownSettings = (value: unknown): value is SettingsView => isSettingsView(value) && value.workspaceId.toLowerCase() === requested;

  async function csrf(locale: Locale): Promise<string | IdentityFailure> {
    if (csrfToken !== null) return csrfToken;
    const { data, error, response } = await client.GET("/auth/csrf", { params: { header: { "Accept-Language": locale } } });
    if (data?.token) return (csrfToken = data.token);
    return response.ok ? { kind: "unexpected" } : failureOf(response, error);
  }

  function answer<T>(response: Response, data: unknown, error: unknown, valid: (value: unknown) => value is T): SettingsResult<T> {
    const etag = response.headers.get("etag");
    if (response.status === 200 && valid(data) && etag !== null) return { ok: true, value: data, etag };
    const failure = response.ok ? ({ kind: "unexpected" } as const) : settingsFailureOf(response, error);
    if (failure.kind === "sessionExpired") csrfToken = null;
    return { ok: false, failure, requestSent: true };
  }

  async function mutate<T>(
    locale: Locale,
    call: (token: string) => Promise<{ data?: unknown; error?: unknown; response: Response }>,
    valid: (value: unknown) => value is T,
  ): Promise<SettingsResult<T>> {
    let token: string | IdentityFailure;
    try {
      token = await csrf(locale);
    } catch {
      return { ok: false, failure: { kind: "network" }, requestSent: false };
    }
    if (typeof token !== "string") return { ok: false, failure: token, requestSent: false };
    try {
      const { data, error, response } = await call(token);
      return answer(response, data, error, valid);
    } catch {
      return { ok: false, failure: { kind: "network" }, requestSent: true };
    }
  }

  async function read<T>(call: () => Promise<{ data?: unknown; error?: unknown; response: Response }>, valid: (value: unknown) => value is T): Promise<SettingsResult<T>> {
    try {
      const { data, error, response } = await call();
      return answer(response, data, error, valid);
    } catch {
      return { ok: false, failure: { kind: "network" }, requestSent: true };
    }
  }

  return {
    workspace(locale: Locale, signal?: AbortSignal): Promise<SettingsResult<WorkspaceView>> {
      return read(() => client.GET("/workspaces/{workspaceId}", { params: { path, header: { "Accept-Language": locale } }, signal }), ownWorkspace);
    },

    settings(locale: Locale, signal?: AbortSignal): Promise<SettingsResult<SettingsView>> {
      return read(() => client.GET("/workspaces/{workspaceId}/settings", { params: { path, header: { "Accept-Language": locale } }, signal }), ownSettings);
    },

    updateWorkspace(body: WorkspaceUpdate, ifMatch: string, locale: Locale): Promise<SettingsResult<WorkspaceView>> {
      return mutate(locale, (token) => client.PATCH("/workspaces/{workspaceId}", {
        params: { path, header: { "Accept-Language": locale, "X-CSRF-Token": token, "If-Match": ifMatch } },
        body,
      }), ownWorkspace);
    },

    updateSettings(body: SettingsUpdate, ifMatch: string, locale: Locale): Promise<SettingsResult<SettingsView>> {
      return mutate(locale, (token) => client.PATCH("/workspaces/{workspaceId}/settings", {
        params: { path, header: { "Accept-Language": locale, "X-CSRF-Token": token, "If-Match": ifMatch } },
        body,
      }), ownSettings);
    },
  };
}

export type SettingsApi = ReturnType<typeof createSettingsApi>;
