import type { components, paths } from "@docrelay/api-types";
import { REQUIREMENT_FIELD_BOUNDS as bounds } from "@docrelay/api-types/requirement-field-bounds";
import createClient from "openapi-fetch";

import { failureOf, retryAfterSeconds, type FieldFailure, type IdentityFailure } from "../auth/identityApi.ts";
import type { Locale } from "../i18n/locales.ts";

/*
 * Browser client of the nine T02 Templates operations through the portal's own origin (lib/api/workspacesGateway.ts),
 * typed from the generated OpenAPI types (T02-T02). As the Contacts client: the CSRF token is kept in memory only; a
 * mutation is sent once with the caller's If-Match and Idempotency-Key; the server-issued ETag of every loaded or
 * changed resource is returned with it and is the only source of the next If-Match; API text never reaches the page.
 *
 * T02-T01 obligations (§19.2 B, §21; OD-T02-20; UI-R):
 *  - gated reads (the draft, a version, a version page) run one at a time per client: a second waits for the first;
 *    ungated reads run concurrently;
 *  - `Retry-After` is returned with 429 and OPERATION_IN_PROGRESS and the caller waits at least that long; nothing here
 *    retries automatically except the bounded version-page rule;
 *  - a body that cannot be read completely or parsed is a failure ("incomplete"), never a complete answer;
 *  - an incomplete version page is retried at most twice, each time with half the `limit`, then reported (UI-R);
 *    the limit is never changed otherwise.
 */
export type TemplateView = components["schemas"]["TemplateView"];
export type TemplateVersionView = components["schemas"]["TemplateVersionView"];
export type FieldInput = components["schemas"]["FieldInput"];
export type TemplateStatus = components["schemas"]["TemplateStatus"];

export type TemplateFailure =
  | IdentityFailure
  | { kind: "domain"; fields: readonly FieldFailure[] }
  | { kind: "forbidden" }
  | { kind: "notFound" }
  | { kind: "stateConflict" }
  | { kind: "versionMismatch" }
  | { kind: "preconditionRequired" }
  | { kind: "idempotencyConflict" }
  | { kind: "inProgress"; retryAfterSeconds: number | null }
  | { kind: "invalidCursor" }
  | { kind: "tooLarge" }
  | { kind: "incomplete" };

export type TemplateResult<T> = { ok: true; value: T } | { ok: false; failure: TemplateFailure; requestSent: boolean };

export interface Loaded<T> {
  value: T;
  etag: string;
}

export interface Page<T> {
  items: T[];
  nextCursor: string | null;
}

export interface MetadataChange {
  name?: string;
  /** "" clears the draft's description (T02 §6.7). */
  description?: string;
}

/** Outcomes after which a mutation may or may not have been applied. */
export function isAmbiguous(failure: TemplateFailure): boolean {
  return failure.kind === "network" || failure.kind === "unavailable" || failure.kind === "unexpected" || failure.kind === "inProgress" || failure.kind === "incomplete";
}

function codeOf(problem: unknown): unknown {
  return typeof problem === "object" && problem !== null && "code" in problem ? (problem as { code: unknown }).code : null;
}

function fieldFailures(problem: unknown): FieldFailure[] {
  const errors = typeof problem === "object" && problem !== null && "errors" in problem ? (problem as { errors: unknown }).errors : null;
  if (!Array.isArray(errors)) return [];
  return errors.flatMap((entry: unknown) => {
    const { field, code } = (typeof entry === "object" && entry !== null ? entry : {}) as { field?: unknown; code?: unknown };
    return typeof field === "string" && typeof code === "string" ? [{ field, code }] : [];
  });
}

export function templateFailureOf(response: Response, problem: unknown): TemplateFailure {
  const code = codeOf(problem);
  if (response.status === 403 && code === "FORBIDDEN") return { kind: "forbidden" };
  if (response.status === 404) return { kind: "notFound" };
  if (response.status === 409 && code === "STATE_CONFLICT") return { kind: "stateConflict" };
  if (response.status === 409 && code === "IDEMPOTENCY_CONFLICT") return { kind: "idempotencyConflict" };
  if (response.status === 409 && code === "OPERATION_IN_PROGRESS") return { kind: "inProgress", retryAfterSeconds: retryAfterSeconds(response.headers.get("retry-after")) };
  if (response.status === 412) return { kind: "versionMismatch" };
  if (response.status === 413) return { kind: "tooLarge" };
  if (response.status === 422) return { kind: "domain", fields: fieldFailures(problem) };
  if (response.status === 428) return { kind: "preconditionRequired" };
  if (response.status === 400 && code === "INVALID_CURSOR") return { kind: "invalidCursor" };
  return failureOf(response, problem);
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const STATUSES: readonly string[] = ["draft", "published", "archived"];
const TYPES: readonly string[] = bounds.types;

export function isTemplateView(value: unknown): value is TemplateView {
  const t = value as Partial<TemplateView> | null;
  return typeof t === "object" && t !== null && typeof t.id === "string" && UUID.test(t.id) && typeof t.name === "string"
    && (t.description === undefined || typeof t.description === "string") && typeof t.status === "string" && STATUSES.includes(t.status)
    && (t.latestPublishedVersionId === null || (typeof t.latestPublishedVersionId === "string" && UUID.test(t.latestPublishedVersionId)))
    && typeof t.version === "string";
}

function isFieldInput(value: unknown): value is FieldInput {
  const f = value as Partial<FieldInput> | null;
  return typeof f === "object" && f !== null && typeof f.fieldKey === "string" && typeof f.label === "string" && typeof f.type === "string"
    && TYPES.includes(f.type) && typeof f.isRequired === "boolean" && typeof f.position === "number" && typeof f.config === "object" && f.config !== null
    && (f.helpText === undefined || typeof f.helpText === "string");
}

export function isVersionView(value: unknown): value is TemplateVersionView {
  const v = value as Partial<TemplateVersionView> | null;
  return typeof v === "object" && v !== null && typeof v.id === "string" && UUID.test(v.id) && typeof v.templateId === "string"
    && typeof v.revision === "number" && typeof v.published === "boolean" && Array.isArray(v.fields) && v.fields.every(isFieldInput)
    && typeof v.version === "string";
}

/** Runs gated reads one at a time (T02-T01 §19.2 B); each waits for the previous one to settle, success or not. */
export class GatedReads {
  private tail: Promise<unknown> = Promise.resolve();

  run<T>(read: () => Promise<T>): Promise<T> {
    const next = this.tail.then(read, read);
    this.tail = next.catch(() => {});
    return next;
  }
}

export const VERSION_PAGE_RETRIES = 2;

type Raw = { data?: unknown; error?: unknown; response: Response };

export function createTemplateApi(workspaceId: string, send: typeof fetch = (...request) => fetch(...request), origin = "") {
  const client = createClient<paths>({ baseUrl: `${origin}/api/v1`, credentials: "same-origin", cache: "no-store", fetch: send });
  const path = { workspaceId };
  const gate = new GatedReads();
  let csrfToken: string | null = null;

  async function csrf(locale: Locale): Promise<string | IdentityFailure> {
    if (csrfToken !== null) return csrfToken;
    const { data, error, response } = await client.GET("/auth/csrf", { params: { header: { "Accept-Language": locale } } });
    if (data?.token) return (csrfToken = data.token);
    return response.ok ? { kind: "unexpected" } : failureOf(response, error);
  }

  function result<T>(raw: Raw, expected: number, valid: (value: unknown) => value is T): TemplateResult<Loaded<T>> {
    const etag = raw.response.headers.get("etag");
    if (raw.response.status === expected && valid(raw.data) && etag !== null) return { ok: true, value: { value: raw.data, etag } };
    const failure: TemplateFailure = raw.response.status === expected ? { kind: "incomplete" } : raw.response.ok ? { kind: "unexpected" } : templateFailureOf(raw.response, raw.error);
    if (failure.kind === "sessionExpired") csrfToken = null;
    return { ok: false, failure, requestSent: true };
  }

  /** A mutation whose answer could not be read: whether it was applied is unknown. */
  function thrown(): TemplateResult<never> {
    return { ok: false, failure: { kind: "network" }, requestSent: true };
  }

  /**
   * A read through the gateway, parsed here (not by openapi-fetch) so that the two failures stay distinct: no answer at
   * all is "network"; an answer whose body broke off or does not parse is "incomplete" (never a complete result).
   */
  async function getJson(relative: string, query: Record<string, string | number | undefined>, locale: Locale, signal?: AbortSignal): Promise<Raw | { incomplete: true } | { network: true }> {
    const search = new URLSearchParams();
    for (const [name, value] of Object.entries(query)) if (value !== undefined) search.set(name, String(value));
    const url = `${origin}/api/v1/workspaces/${workspaceId}${relative}${search.size === 0 ? "" : `?${search}`}`;
    let response: Response;
    try {
      response = await send(url, { method: "GET", credentials: "same-origin", cache: "no-store", headers: { "Accept-Language": locale }, signal });
    } catch {
      return { network: true };
    }
    let text: string;
    try {
      text = await response.text();
    } catch {
      return { incomplete: true };
    }
    let body: unknown = undefined;
    if (text !== "") {
      try {
        body = JSON.parse(text);
      } catch {
        if (response.ok) return { incomplete: true };
      }
    }
    return response.ok ? { data: body, response } : { error: body, response };
  }

  function unread(raw: { incomplete: true } | { network: true }): TemplateResult<never> {
    return { ok: false, failure: { kind: "incomplete" in raw ? "incomplete" : "network" }, requestSent: true };
  }

  async function read<T>(relative: string, valid: (value: unknown) => value is T, locale: Locale, signal?: AbortSignal): Promise<TemplateResult<Loaded<T>>> {
    const raw = await getJson(relative, {}, locale, signal);
    return "response" in raw ? result(raw, 200, valid) : unread(raw);
  }

  function page<T>(raw: Raw | { incomplete: true } | { network: true }, valid: (value: unknown) => value is T): TemplateResult<Page<T>> {
    if (!("response" in raw)) return unread(raw);
    const data = raw.data as { items?: unknown; nextCursor?: unknown } | undefined;
    if (raw.response.status === 200 && data && Array.isArray(data.items) && data.items.every(valid) && (data.nextCursor === null || data.nextCursor === undefined || typeof data.nextCursor === "string")) {
      return { ok: true, value: { items: data.items, nextCursor: (data.nextCursor as string | null | undefined) ?? null } };
    }
    if (raw.response.status === 200) return { ok: false, failure: { kind: "incomplete" }, requestSent: true };
    return { ok: false, failure: raw.response.ok ? { kind: "unexpected" } : templateFailureOf(raw.response, raw.error), requestSent: true };
  }

  async function mutate<T>(locale: Locale, call: (token: string) => Promise<Raw>, expected: number, valid: (value: unknown) => value is T): Promise<TemplateResult<Loaded<T>>> {
    let token: string | IdentityFailure;
    try {
      token = await csrf(locale);
    } catch {
      return { ok: false, failure: { kind: "network" }, requestSent: false };
    }
    if (typeof token !== "string") return { ok: false, failure: token, requestSent: false };
    try {
      return result(await call(token), expected, valid);
    } catch {
      return thrown();
    }
  }

  const header = (locale: Locale) => ({ "Accept-Language": locale });
  const ids = (templateId: string) => ({ ...path, templateId });

  async function versionPage(templateId: string, cursor: string | null, limit: number, locale: Locale, signal?: AbortSignal): Promise<TemplateResult<Page<TemplateVersionView>>> {
    return page(await getJson(`/templates/${templateId}/versions`, { limit, cursor: cursor ?? undefined }, locale, signal), isVersionView);
  }

  return {
    async page(query: { search: string; status: TemplateStatus | null }, cursor: string | null, limit: number, locale: Locale, signal?: AbortSignal): Promise<TemplateResult<Page<TemplateView>>> {
      const params = { limit, cursor: cursor ?? undefined, search: query.search.trim() === "" ? undefined : query.search, status: query.status ?? undefined };
      return page(await getJson("/templates", params, locale, signal), isTemplateView);
    },

    get(templateId: string, locale: Locale, signal?: AbortSignal): Promise<TemplateResult<Loaded<TemplateView>>> {
      if (!UUID.test(templateId)) return Promise.resolve({ ok: false, failure: { kind: "notFound" }, requestSent: false });
      return read(`/templates/${templateId}`, isTemplateView, locale, signal);
    },

    /** Gated. 404 when the template has no open draft. */
    draft(templateId: string, locale: Locale, signal?: AbortSignal): Promise<TemplateResult<Loaded<TemplateVersionView>>> {
      if (!UUID.test(templateId)) return Promise.resolve({ ok: false, failure: { kind: "notFound" }, requestSent: false });
      return gate.run(() => read(`/templates/${templateId}/draft`, isVersionView, locale, signal));
    },

    /** Gated. */
    version(templateId: string, versionId: string, locale: Locale, signal?: AbortSignal): Promise<TemplateResult<Loaded<TemplateVersionView>>> {
      if (!UUID.test(templateId) || !UUID.test(versionId)) return Promise.resolve({ ok: false, failure: { kind: "notFound" }, requestSent: false });
      return gate.run(() => read(`/templates/${templateId}/versions/${versionId}`, isVersionView, locale, signal));
    },

    /**
     * Gated. UI-R: an incomplete page is retried at most twice, each time with half the previous `limit`; the page
     * returned says which `limit` produced it. Every other failure is returned at once.
     */
    async versions(templateId: string, cursor: string | null, limit: number, locale: Locale, signal?: AbortSignal): Promise<TemplateResult<Page<TemplateVersionView> & { limit: number }>> {
      let size = limit;
      for (let attempt = 0; ; attempt++) {
        const answer = await gate.run(() => versionPage(templateId, cursor, size, locale, signal));
        if (answer.ok) return { ok: true, value: { ...answer.value, limit: size } };
        if (answer.failure.kind !== "incomplete" || attempt === VERSION_PAGE_RETRIES || signal?.aborted) return answer;
        size = Math.max(1, Math.floor(size / 2));
      }
    },

    create(body: { name: string; description?: string; fields: FieldInput[] }, idempotencyKey: string, locale: Locale): Promise<TemplateResult<Loaded<TemplateView>>> {
      return mutate(locale, (token) => client.POST("/workspaces/{workspaceId}/templates", { params: { path, header: { ...header(locale), "X-CSRF-Token": token, "Idempotency-Key": idempotencyKey } }, body }), 201, isTemplateView);
    },

    updateMetadata(templateId: string, change: MetadataChange, ifMatch: string, locale: Locale): Promise<TemplateResult<Loaded<TemplateView>>> {
      return mutate(locale, (token) => client.PATCH("/workspaces/{workspaceId}/templates/{templateId}", { params: { path: ids(templateId), header: { ...header(locale), "X-CSRF-Token": token, "If-Match": ifMatch } }, body: change }), 200, isTemplateView);
    },

    createDraft(templateId: string, ifMatch: string, idempotencyKey: string, locale: Locale): Promise<TemplateResult<Loaded<TemplateVersionView>>> {
      return mutate(locale, (token) => client.POST("/workspaces/{workspaceId}/templates/{templateId}/draft", { params: { path: ids(templateId), header: { ...header(locale), "X-CSRF-Token": token, "If-Match": ifMatch, "Idempotency-Key": idempotencyKey } } }), 201, isVersionView);
    },

    replaceFields(templateId: string, fields: FieldInput[], ifMatch: string, locale: Locale): Promise<TemplateResult<Loaded<TemplateVersionView>>> {
      return mutate(locale, (token) => client.PUT("/workspaces/{workspaceId}/templates/{templateId}/draft", { params: { path: ids(templateId), header: { ...header(locale), "X-CSRF-Token": token, "If-Match": ifMatch } }, body: { fields } }), 200, isVersionView);
    },

    /** T03 (ADR-022): both original preconditions, the draft tag and the template tag the user reviewed. */
    publish(templateId: string, draftTag: string, templateTag: string, idempotencyKey: string, locale: Locale): Promise<TemplateResult<Loaded<TemplateVersionView>>> {
      return mutate(locale, (token) => client.POST("/workspaces/{workspaceId}/templates/{templateId}/draft/publish", {
        params: { path: ids(templateId), header: { ...header(locale), "X-CSRF-Token": token, "If-Match": draftTag, "X-Template-If-Match": templateTag, "Idempotency-Key": idempotencyKey } },
      }), 200, isVersionView);
    },

    archive(templateId: string, templateTag: string, idempotencyKey: string, locale: Locale): Promise<TemplateResult<Loaded<TemplateView>>> {
      return mutate(locale, (token) => client.POST("/workspaces/{workspaceId}/templates/{templateId}/archive", {
        params: { path: ids(templateId), header: { ...header(locale), "X-CSRF-Token": token, "If-Match": templateTag, "Idempotency-Key": idempotencyKey } },
      }), 200, isTemplateView);
    },

    duplicate(templateId: string, idempotencyKey: string, locale: Locale): Promise<TemplateResult<Loaded<TemplateView>>> {
      return mutate(locale, (token) => client.POST("/workspaces/{workspaceId}/templates/{templateId}/duplicate", {
        params: { path: ids(templateId), header: { ...header(locale), "X-CSRF-Token": token, "Idempotency-Key": idempotencyKey } },
      }), 201, isTemplateView);
    },
  };
}

export type TemplateApi = ReturnType<typeof createTemplateApi>;
