import type { components, paths } from "@docrelay/api-types";
import createClient from "openapi-fetch";

import { failureOf, retryAfterSeconds, type IdentityFailure } from "../auth/identityApi.ts";
import type { Locale } from "../i18n/locales.ts";

/*
 * Browser client of the W01 Workspaces operations through the portal's own origin (app/api/v1/workspaces), typed from the
 * generated OpenAPI types. The CSRF token (GET /auth/csrf) is kept in memory only. Nothing is retried here: a creation is
 * sent once with the caller's Idempotency-Key, and the caller decides — with the user — whether to retry with the same key.
 */
export type WorkspaceView = components["schemas"]["WorkspaceView"];
export type WorkspaceDirectoryPage = components["schemas"]["WorkspaceDirectoryPage"];

export type CreationFailure =
  | IdentityFailure
  | { kind: "idempotencyConflict" }
  | { kind: "inProgress"; retryAfterSeconds: number | null }
  | { kind: "notFound" };

export type CreationResult = { ok: true; workspace: WorkspaceView } | { ok: false; failure: CreationFailure; requestSent: boolean };

/** Ambiguous outcomes: the workspace may exist. The same key may be retried, and the user is pointed at their list first. */
export function isAmbiguous(failure: CreationFailure): boolean {
  return failure.kind === "network" || failure.kind === "unavailable" || failure.kind === "unexpected" || failure.kind === "inProgress";
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export function createWorkspaceApi(send: typeof fetch = (...request) => fetch(...request), origin = "") {
  const client = createClient<paths>({ baseUrl: `${origin}/api/v1`, credentials: "same-origin", cache: "no-store", fetch: send });
  let csrfToken: string | null = null;

  async function csrf(locale: Locale): Promise<string | IdentityFailure> {
    if (csrfToken !== null) return csrfToken;
    const { data, error, response } = await client.GET("/auth/csrf", { params: { header: { "Accept-Language": locale } } });
    if (data?.token) return (csrfToken = data.token);
    return response.ok ? { kind: "unexpected" } : failureOf(response, error);
  }

  return {
    async create(body: components["schemas"]["WorkspaceCreate"], idempotencyKey: string, locale: Locale): Promise<CreationResult> {
      let token: string | IdentityFailure;
      try {
        token = await csrf(locale);
      } catch {
        return { ok: false, failure: { kind: "network" }, requestSent: false };
      }
      if (typeof token !== "string") return { ok: false, failure: token, requestSent: false };
      try {
        const { data, error, response } = await client.POST("/workspaces", {
          params: { header: { "Accept-Language": locale, "X-CSRF-Token": token, "Idempotency-Key": idempotencyKey } },
          body,
        });
        if (response.status === 201 && data && UUID.test(data.id)) return { ok: true, workspace: data };
        const code = typeof error === "object" && error !== null && "code" in error ? (error as { code: unknown }).code : null;
        if (response.status === 409 && code === "IDEMPOTENCY_CONFLICT") return { ok: false, failure: { kind: "idempotencyConflict" }, requestSent: true };
        if (response.status === 409 && code === "OPERATION_IN_PROGRESS") {
          return { ok: false, failure: { kind: "inProgress", retryAfterSeconds: retryAfterSeconds(response.headers.get("retry-after")) }, requestSent: true };
        }
        if (response.status === 404) return { ok: false, failure: { kind: "notFound" }, requestSent: true };
        const failure = response.ok ? ({ kind: "unexpected" } as const) : failureOf(response, error);
        if (failure.kind === "sessionExpired") csrfToken = null;
        return { ok: false, failure, requestSent: true };
      } catch {
        return { ok: false, failure: { kind: "network" }, requestSent: true };
      }
    },

    async page(cursor: string, locale: Locale): Promise<WorkspaceDirectoryPage | IdentityFailure> {
      try {
        const { data, error, response } = await client.GET("/workspaces", { params: { query: { cursor, limit: 25 }, header: { "Accept-Language": locale } } });
        return data ?? failureOf(response, error);
      } catch {
        return { kind: "network" };
      }
    },
  };
}
