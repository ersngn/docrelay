import type { paths } from "@docrelay/api-types";
import createClient from "openapi-fetch";

import { failureOf, retryAfterSeconds, type IdentityFailure } from "../auth/identityApi.ts";
import type { Locale } from "../i18n/locales.ts";
import type { ContactCreate, ContactUpdate } from "./contactBodies.ts";
import type { ContactView } from "./contactRules.ts";
import { listQuery, type DirectoryQuery } from "./directory.ts";

/*
 * Browser client of the six C01 Contacts operations through the portal's own origin (lib/api/workspacesGateway.ts),
 * typed from the generated OpenAPI types. The CSRF token is kept in memory only. Nothing is retried here: a mutation is
 * sent once with the caller's If-Match and Idempotency-Key, and the caller decides with the user whether to retry with the
 * same key. The server-issued ETag of every loaded or changed contact is returned with it and is the only source of the
 * next If-Match (C01-T02 D-1). API error text is never passed on: failures are kinds, worded by the portal.
 */
export type ContactFailure =
  | IdentityFailure
  | { kind: "forbidden" }
  | { kind: "notFound" }
  | { kind: "duplicate" }
  | { kind: "stateConflict" }
  | { kind: "versionMismatch" }
  | { kind: "preconditionRequired" }
  | { kind: "idempotencyConflict" }
  | { kind: "inProgress"; retryAfterSeconds: number | null }
  | { kind: "invalidCursor" };

export type ContactResult<T> = { ok: true; value: T } | { ok: false; failure: ContactFailure; requestSent: boolean };

export interface LoadedContact {
  contact: ContactView;
  etag: string;
}

export interface ContactPage {
  items: ContactView[];
  nextCursor: string | null;
}

/** Outcomes after which the mutation may or may not have been applied: the same key may be retried by the user. */
export function isAmbiguous(failure: ContactFailure): boolean {
  return failure.kind === "network" || failure.kind === "unavailable" || failure.kind === "unexpected" || failure.kind === "inProgress";
}

function codeOf(problem: unknown): unknown {
  return typeof problem === "object" && problem !== null && "code" in problem ? (problem as { code: unknown }).code : null;
}

export function contactFailureOf(response: Response, problem: unknown): ContactFailure {
  const code = codeOf(problem);
  if (response.status === 403 && code === "FORBIDDEN") return { kind: "forbidden" };
  if (response.status === 404) return { kind: "notFound" };
  if (response.status === 409 && code === "DUPLICATE_CONTACT") return { kind: "duplicate" };
  if (response.status === 409 && code === "STATE_CONFLICT") return { kind: "stateConflict" };
  if (response.status === 409 && code === "IDEMPOTENCY_CONFLICT") return { kind: "idempotencyConflict" };
  if (response.status === 409 && code === "OPERATION_IN_PROGRESS") return { kind: "inProgress", retryAfterSeconds: retryAfterSeconds(response.headers.get("retry-after")) };
  if (response.status === 412) return { kind: "versionMismatch" };
  if (response.status === 428) return { kind: "preconditionRequired" };
  if (response.status === 400 && code === "INVALID_CURSOR") return { kind: "invalidCursor" };
  return failureOf(response, problem);
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function isContact(value: unknown): value is ContactView {
  const c = value as Partial<ContactView> | null;
  return typeof c === "object" && c !== null && typeof c.id === "string" && UUID.test(c.id) && (c.type === "person" || c.type === "organization")
    && typeof c.displayName === "string" && typeof c.email === "string" && (c.locale === "tr" || c.locale === "en") && typeof c.archived === "boolean"
    && typeof c.createdAt === "string" && (c.externalRef === undefined || typeof c.externalRef === "string");
}

export function createContactApi(workspaceId: string, send: typeof fetch = (...request) => fetch(...request), origin = "") {
  const client = createClient<paths>({ baseUrl: `${origin}/api/v1`, credentials: "same-origin", cache: "no-store", fetch: send });
  const path = { workspaceId };
  let csrfToken: string | null = null;

  async function csrf(locale: Locale): Promise<string | IdentityFailure> {
    if (csrfToken !== null) return csrfToken;
    const { data, error, response } = await client.GET("/auth/csrf", { params: { header: { "Accept-Language": locale } } });
    if (data?.token) return (csrfToken = data.token);
    return response.ok ? { kind: "unexpected" } : failureOf(response, error);
  }

  /** One contact answer: the body and its ETag, or a failure. */
  function loaded(response: Response, data: unknown, error: unknown, expected: number): ContactResult<LoadedContact> {
    const etag = response.headers.get("etag");
    if (response.status === expected && isContact(data) && etag !== null) return { ok: true, value: { contact: data, etag } };
    const failure = response.ok ? ({ kind: "unexpected" } as const) : contactFailureOf(response, error);
    if (failure.kind === "sessionExpired") csrfToken = null;
    return { ok: false, failure, requestSent: true };
  }

  async function mutate(locale: Locale, call: (token: string) => Promise<{ data?: unknown; error?: unknown; response: Response }>, expected: number): Promise<ContactResult<LoadedContact>> {
    let token: string | IdentityFailure;
    try {
      token = await csrf(locale);
    } catch {
      return { ok: false, failure: { kind: "network" }, requestSent: false };
    }
    if (typeof token !== "string") return { ok: false, failure: token, requestSent: false };
    try {
      const { data, error, response } = await call(token);
      return loaded(response, data, error, expected);
    } catch {
      return { ok: false, failure: { kind: "network" }, requestSent: true };
    }
  }

  return {
    async page(query: DirectoryQuery, cursor: string | null, locale: Locale, signal?: AbortSignal): Promise<ContactResult<ContactPage>> {
      try {
        const { data, error, response } = await client.GET("/workspaces/{workspaceId}/contacts", {
          params: { path, query: listQuery(query, cursor), header: { "Accept-Language": locale } },
          signal,
        });
        if (response.status === 200 && data && Array.isArray(data.items) && data.items.every(isContact)) {
          return { ok: true, value: { items: data.items, nextCursor: data.nextCursor ?? null } };
        }
        return { ok: false, failure: response.ok ? { kind: "unexpected" } : contactFailureOf(response, error), requestSent: true };
      } catch {
        return { ok: false, failure: { kind: "network" }, requestSent: true };
      }
    },

    async get(contactId: string, locale: Locale, signal?: AbortSignal): Promise<ContactResult<LoadedContact>> {
      if (!UUID.test(contactId)) return { ok: false, failure: { kind: "notFound" }, requestSent: false };
      try {
        const { data, error, response } = await client.GET("/workspaces/{workspaceId}/contacts/{contactId}", {
          params: { path: { ...path, contactId }, header: { "Accept-Language": locale } },
          signal,
        });
        return loaded(response, data, error, 200);
      } catch {
        return { ok: false, failure: { kind: "network" }, requestSent: true };
      }
    },

    create(body: ContactCreate, idempotencyKey: string, locale: Locale): Promise<ContactResult<LoadedContact>> {
      return mutate(locale, (token) => client.POST("/workspaces/{workspaceId}/contacts", {
        params: { path, header: { "Accept-Language": locale, "X-CSRF-Token": token, "Idempotency-Key": idempotencyKey } },
        body,
      }), 201);
    },

    update(contactId: string, body: ContactUpdate, ifMatch: string, locale: Locale): Promise<ContactResult<LoadedContact>> {
      return mutate(locale, (token) => client.PATCH("/workspaces/{workspaceId}/contacts/{contactId}", {
        params: { path: { ...path, contactId }, header: { "Accept-Language": locale, "X-CSRF-Token": token, "If-Match": ifMatch } },
        body,
      }), 200);
    },

    changeState(contactId: string, action: "archive" | "restore", ifMatch: string, idempotencyKey: string, locale: Locale): Promise<ContactResult<LoadedContact>> {
      const header = { "Accept-Language": locale, "If-Match": ifMatch, "Idempotency-Key": idempotencyKey };
      return mutate(locale, (token) => action === "archive"
        ? client.POST("/workspaces/{workspaceId}/contacts/{contactId}/archive", { params: { path: { ...path, contactId }, header: { ...header, "X-CSRF-Token": token } } })
        : client.POST("/workspaces/{workspaceId}/contacts/{contactId}/restore", { params: { path: { ...path, contactId }, header: { ...header, "X-CSRF-Token": token } } }), 200);
    },
  };
}

export type ContactApi = ReturnType<typeof createContactApi>;
