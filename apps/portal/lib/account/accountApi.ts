import type { components, paths } from "@docrelay/api-types";
import createClient from "openapi-fetch";

import { failureOf, type IdentityFailure } from "../auth/identityApi.ts";
import type { Locale } from "../i18n/locales.ts";

/*
 * Browser client of the caller's own account operations (I04-T02; design note I04 §5.9–§5.13) through the portal's own
 * origin (app/api/v1/me): MFA status, step-up, enrolment, confirmation and disable, and the session list and revocation.
 * Typed from the generated OpenAPI types.
 *
 *  - CSRF: the token of GET /auth/csrf is kept in memory only. It is bound to the business session (ADR-015 A8.1), so it
 *    is dropped after every operation that replaces or ends the session (confirm, disable, revoking the current
 *    session) and after a rejected token; the next mutation fetches a fresh one (CS-1).
 *  - Nothing is retried, and no value of a request or a response — the password, a code, the authenticator URI or the
 *    recovery codes — is logged or stored. The caller keeps the setup and the codes in component state only.
 *  - A 401 means this browser's session ended (another tab rotated or revoked it): the caller loads the sign-in page.
 */
export type MfaSetup = components["schemas"]["MfaSetup"];
export type SessionView = components["schemas"]["SessionView"];
export type StepUpAction = components["schemas"]["StepUpAction"];

export type AccountFailure =
  | IdentityFailure
  /** 403 without a CSRF problem: the step-up grant is missing or expired (or the operation is not allowed). */
  | { kind: "forbidden" }
  /** 404: e.g. a session that is already gone. */
  | { kind: "notFound" }
  /** 409: the state changed (MFA already on or off, an expired setup, too little session lifetime left). */
  | { kind: "conflict" }
  /** 422: a wrong password or code at step-up, confirm or disable (one answer for all). */
  | { kind: "wrongFactor" };

export type AccountResult<T> = { ok: true; value: T } | { ok: false; failure: AccountFailure };

export interface AccountApi {
  mfaStatus(locale: Locale): Promise<AccountResult<{ enabled: boolean }>>;
  sessions(locale: Locale, cursor?: string): Promise<AccountResult<{ items: SessionView[]; nextCursor: string | null }>>;
  revokeSession(sessionId: string, locale: Locale): Promise<AccountResult<null>>;
  stepUp(action: StepUpAction, password: string, mfaCode: string | null, locale: Locale): Promise<AccountResult<null>>;
  beginSetup(locale: Locale): Promise<AccountResult<MfaSetup>>;
  confirm(setupId: string, code: string, locale: Locale): Promise<AccountResult<{ codes: string[] }>>;
  disable(code: string, locale: Locale): Promise<AccountResult<null>>;
}

/** The account failure of a non-success answer: the identity mapping plus 403, 404, 409 and 422. */
export function accountFailureOf(response: Response, problem: unknown): AccountFailure {
  const base = failureOf(response, problem);
  if (base.kind !== "unexpected") return base;
  if (response.status === 403) return { kind: "forbidden" };
  if (response.status === 404) return { kind: "notFound" };
  if (response.status === 409) return { kind: "conflict" };
  if (response.status === 422) return { kind: "wrongFactor" };
  return base;
}

type Headers = { "Accept-Language": Locale; "X-CSRF-Token": string };

/** A mapper's answer for a body that does not have the documented shape (`null` is a valid value: "no body"). */
const INVALID = Symbol("invalid");
type Answer<T> = { data?: T; error?: unknown; response: Response };

/** `origin` is empty in the browser (the portal's own origin); tests pass an absolute one. */
export function createAccountApi(send: typeof fetch = (...request) => fetch(...request), origin = ""): AccountApi {
  const client = createClient<paths>({ baseUrl: `${origin}/api/v1`, credentials: "same-origin", cache: "no-store", fetch: send });
  let csrfToken: string | null = null;

  async function read<T, R>(get: () => Promise<Answer<T>>, map: (data: T) => R | typeof INVALID): Promise<AccountResult<R>> {
    try {
      const { data, error, response } = await get();
      if (!response.ok) return { ok: false, failure: accountFailureOf(response, error) };
      const value = data === undefined ? INVALID : map(data);
      return value === INVALID ? { ok: false, failure: { kind: "unexpected" } } : { ok: true, value };
    } catch {
      return { ok: false, failure: { kind: "network" } };
    }
  }

  async function mutate<T, R>(
    locale: Locale,
    post: (headers: Headers) => Promise<Answer<T>>,
    map: (data: T | undefined) => R | typeof INVALID,
    { rotatesSession = false }: { rotatesSession?: boolean } = {},
  ): Promise<AccountResult<R>> {
    if (csrfToken === null) {
      try {
        const { data, error, response } = await client.GET("/auth/csrf", { params: { header: { "Accept-Language": locale } } });
        if (!data?.token) return { ok: false, failure: response.ok ? { kind: "unexpected" } : accountFailureOf(response, error) };
        csrfToken = data.token;
      } catch {
        return { ok: false, failure: { kind: "network" } };
      }
    }
    try {
      const { data, error, response } = await post({ "Accept-Language": locale, "X-CSRF-Token": csrfToken });
      if (!response.ok) {
        const failure = accountFailureOf(response, error);
        if (failure.kind === "sessionExpired" || failure.kind === "unauthenticated") csrfToken = null;
        return { ok: false, failure };
      }
      if (rotatesSession) csrfToken = null; // the session changed: its token did too
      const value = map(data);
      return value === INVALID ? { ok: false, failure: { kind: "unexpected" } } : { ok: true, value };
    } catch {
      if (rotatesSession) csrfToken = null; // unknown outcome: never reuse a token that may belong to the old session
      return { ok: false, failure: { kind: "network" } };
    }
  }

  const header = (locale: Locale) => ({ "Accept-Language": locale });

  return {
    mfaStatus: (locale) =>
      read(() => client.GET("/me/mfa", { params: { header: header(locale) } }), (data) => (typeof data.enabled === "boolean" ? { enabled: data.enabled } : INVALID)),
    sessions: (locale, cursor) =>
      read(
        () => client.GET("/me/sessions", { params: { header: header(locale), query: cursor === undefined ? {} : { cursor } } }),
        (data) => (Array.isArray(data.items) ? { items: data.items, nextCursor: data.nextCursor ?? null } : INVALID),
      ),
    revokeSession: (sessionId, locale) =>
      // Revoking the current session clears its cookie; the caller then loads the sign-in page.
      mutate(locale, (headers) => client.DELETE("/me/sessions/{sessionId}", { params: { header: headers, path: { sessionId } } }), () => null, {
        rotatesSession: true,
      }),
    stepUp: (action, password, mfaCode, locale) =>
      mutate(
        locale,
        (headers) => client.POST("/me/step-up", { params: { header: headers }, body: mfaCode === null ? { action, password } : { action, password, mfaCode } }),
        () => null,
      ),
    beginSetup: (locale) =>
      mutate(
        locale,
        (headers) => client.POST("/me/mfa/setup", { params: { header: headers } }),
        (data) => (data && typeof data.setupId === "string" && typeof data.otpAuthUri === "string" ? data : INVALID),
      ),
    confirm: (setupId, code, locale) =>
      mutate(
        locale,
        (headers) => client.POST("/me/mfa/confirm", { params: { header: headers }, body: { setupId, code } }),
        (data) => (data && Array.isArray(data.codes) && data.codes.every((c) => typeof c === "string") ? { codes: data.codes } : INVALID),
        { rotatesSession: true },
      ),
    disable: (code, locale) =>
      mutate(locale, (headers) => client.POST("/me/mfa/disable", { params: { header: headers }, body: { code } }), () => null, { rotatesSession: true }),
  };
}
