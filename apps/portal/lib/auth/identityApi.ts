import type { components, paths } from "@docrelay/api-types";
import createClient from "openapi-fetch";

import type { Locale } from "../i18n/locales.ts";

/*
 * Browser client of the Identity API's pre-authentication operations, sign-in and sign-out (I02), through the
 * portal's own origin (app/api/v1/auth). Typed from the generated OpenAPI types.
 *
 *  - CSRF: the token of GET /auth/csrf is kept in memory only and sent as X-CSRF-Token; the API's cookie is
 *    HttpOnly and never visible here. A rejected token is dropped, and the caller is told to try again.
 *  - Nothing is retried: a mutation is sent once, and the caller decides what the user does next.
 *  - No value of a request or a response is logged or stored.
 *  - The CSRF token is bound to the business session (ADR-015 A8.1): it is dropped after a sign-in or sign-out, and
 *    callers reload the page after both anyway.
 */
export type FieldFailure = { field: string; code: string };

export type IdentityFailure =
  | { kind: "validation"; fields: readonly FieldFailure[] }
  | { kind: "rateLimited"; retryAfterSeconds: number | null }
  | { kind: "sessionExpired" }
  | { kind: "invalidCredentials" }
  | { kind: "unauthenticated" }
  | { kind: "unavailable" }
  | { kind: "network" }
  | { kind: "unexpected" };

/** `requestSent` is false when the mutation never left the browser (its CSRF bootstrap failed), so nothing changed. */
export type IdentityResult = { ok: true } | { ok: false; failure: IdentityFailure; requestSent: boolean };

export type AccountCompletion = Omit<components["schemas"]["VerifyEmailRequest"], "locale">;

export interface IdentityApi {
  register(email: string, locale: Locale): Promise<IdentityResult>;
  resendVerification(email: string, locale: Locale): Promise<IdentityResult>;
  completeAccount(completion: AccountCompletion, locale: Locale): Promise<IdentityResult>;
  /** AUTH-01: on success the API has set the business session cookie (HttpOnly; never visible here). */
  signIn(email: string, password: string, rememberMe: boolean, locale: Locale): Promise<IdentityResult>;
  /** Revokes the current session; `unauthenticated` means there was none left to revoke (treat as signed out). */
  signOut(locale: Locale): Promise<IdentityResult>;
  /** Display only (the entry page): whether the API accepts this browser's session now. Never an authorization decision. */
  sessionState(locale: Locale): Promise<"signedIn" | "signedOut" | "unknown">;
}

/** Seconds from a Retry-After header (delay seconds or an HTTP date), or null. */
export function retryAfterSeconds(header: string | null, now: number = Date.now()): number | null {
  if (header === null) return null;
  const seconds = /^\d+$/.test(header.trim()) ? Number(header) : Math.ceil((Date.parse(header) - now) / 1000);
  return Number.isFinite(seconds) && seconds > 0 ? seconds : null;
}

function fieldFailures(problem: unknown): FieldFailure[] {
  const errors = typeof problem === "object" && problem !== null && "errors" in problem ? (problem as { errors: unknown }).errors : null;
  if (!Array.isArray(errors)) return [];
  return errors.flatMap((entry: unknown) => {
    const { field, code } = (typeof entry === "object" && entry !== null ? entry : {}) as { field?: unknown; code?: unknown };
    return typeof field === "string" && typeof code === "string" ? [{ field, code }] : [];
  });
}

/** What the user can be told about a response that is not a success. Decided by status and code, never by text. */
export function failureOf(response: Response, problem: unknown): IdentityFailure {
  const code = typeof problem === "object" && problem !== null && "code" in problem ? (problem as { code: unknown }).code : null;
  if (response.status === 400 && code === "VALIDATION_FAILED") return { kind: "validation", fields: fieldFailures(problem) };
  if (response.status === 401 && code === "INVALID_CREDENTIALS") return { kind: "invalidCredentials" };
  if (response.status === 401) return { kind: "unauthenticated" };
  if (response.status === 403 && code === "CSRF_INVALID") return { kind: "sessionExpired" };
  if (response.status === 429) return { kind: "rateLimited", retryAfterSeconds: retryAfterSeconds(response.headers.get("retry-after")) };
  if (response.status === 503) return { kind: "unavailable" };
  return { kind: "unexpected" };
}

/** `origin` is empty in the browser (the portal's own origin); tests pass an absolute one. */
export function createIdentityApi(send: typeof fetch = (...request) => fetch(...request), origin = ""): IdentityApi {
  const client = createClient<paths>({ baseUrl: `${origin}/api/v1`, credentials: "same-origin", cache: "no-store", fetch: send });
  let csrfToken: string | null = null;

  async function csrf(locale: Locale): Promise<string | IdentityFailure> {
    if (csrfToken !== null) return csrfToken;
    const { data, error, response } = await client.GET("/auth/csrf", { params: { header: { "Accept-Language": locale } } });
    if (data?.token) return (csrfToken = data.token);
    return response.ok ? { kind: "unexpected" } : failureOf(response, error);
  }

  async function mutate(
    locale: Locale,
    post: (headers: { "Accept-Language": Locale; "X-CSRF-Token": string }) => Promise<{ error?: unknown; response: Response }>,
  ): Promise<IdentityResult> {
    let token: string | IdentityFailure;
    try {
      token = await csrf(locale);
    } catch {
      return { ok: false, failure: { kind: "network" }, requestSent: false };
    }
    if (typeof token !== "string") return { ok: false, failure: token, requestSent: false };
    try {
      const { error, response } = await post({ "Accept-Language": locale, "X-CSRF-Token": token });
      if (response.ok) return { ok: true };
      const failure = failureOf(response, error);
      if (failure.kind === "sessionExpired") csrfToken = null;
      return { ok: false, failure, requestSent: true };
    } catch {
      return { ok: false, failure: { kind: "network" }, requestSent: true };
    }
  }

  return {
    register: (email, locale) => mutate(locale, (header) => client.POST("/auth/register", { params: { header }, body: { email, locale } })),
    resendVerification: (email, locale) => mutate(locale, (header) => client.POST("/auth/email/resend", { params: { header }, body: { email, locale } })),
    completeAccount: (completion, locale) =>
      mutate(locale, (header) => client.POST("/auth/email/verify", { params: { header }, body: { ...completion, locale } })),
    signIn: async (email, password, rememberMe, locale) => {
      const result = await mutate(locale, (header) => client.POST("/auth/session", { params: { header }, body: { email, password, rememberMe } }));
      if (result.ok) csrfToken = null; // bound to the previous (anonymous) state
      return result;
    },
    sessionState: async (locale) => {
      try {
        const { response } = await client.GET("/auth/session", { params: { header: { "Accept-Language": locale } } });
        return response.status === 200 ? "signedIn" : response.status === 401 ? "signedOut" : "unknown";
      } catch {
        return "unknown";
      }
    },
    signOut: async (locale) => {
      const result = await mutate(locale, (header) => client.DELETE("/auth/session", { params: { header } }));
      csrfToken = null;
      return result;
    },
  };
}
