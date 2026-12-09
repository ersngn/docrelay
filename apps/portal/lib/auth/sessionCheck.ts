import { BUSINESS_COOKIE, parseApiOrigin } from "../api/identityGateway.ts";

/*
 * The caller's business session, verified by the API on every request (I02, ADR-015 A8.6: GET /api/v1/auth/session).
 * Server-only: the session cookie is HttpOnly and only the portal server forwards it. A cookie alone is never treated
 * as a session — only the API's 200 is. The edge's client address is forwarded so the API's per-client limit applies
 * to each user, not to the portal (design note §4.11). No cache across requests; one call per request (React cache).
 */
export type BusinessSession =
  | { status: "signedIn"; userId: string; expiresAt: string }
  | { status: "signedOut"; cookiePresented: boolean }
  | { status: "unavailable" };

const COOKIE_VALUE = /^[A-Za-z0-9_-]{1,4096}$/;
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const TIMEOUT_MS = 5_000;

export async function readBusinessSession(
  cookieValue: string | undefined,
  incoming: Headers,
  apiOrigin: string | undefined,
  send: typeof fetch = fetch,
): Promise<BusinessSession> {
  if (cookieValue === undefined || cookieValue === "") return { status: "signedOut", cookiePresented: false };
  if (!COOKIE_VALUE.test(cookieValue)) return { status: "signedOut", cookiePresented: true };
  const origin = parseApiOrigin(apiOrigin);
  if (origin === null) return { status: "unavailable" };

  const forwarded = new Headers({ cookie: `${BUSINESS_COOKIE}=${cookieValue}`, accept: "application/json" });
  for (const name of ["x-forwarded-for", "x-forwarded-proto", "accept-language"]) {
    const value = incoming.get(name);
    if (value !== null) forwarded.set(name, value);
  }

  let response: Response;
  try {
    response = await send(new URL("/api/v1/auth/session", origin), {
      headers: forwarded,
      redirect: "manual",
      cache: "no-store",
      signal: AbortSignal.timeout(TIMEOUT_MS),
    });
  } catch {
    return { status: "unavailable" };
  }

  if (response.status === 401) return { status: "signedOut", cookiePresented: true };
  if (response.status !== 200) return { status: "unavailable" };
  try {
    const body = (await response.json()) as { userId?: unknown; expiresAt?: unknown };
    return typeof body.userId === "string" && UUID.test(body.userId) && typeof body.expiresAt === "string"
      ? { status: "signedIn", userId: body.userId, expiresAt: body.expiresAt }
      : { status: "unavailable" };
  } catch {
    return { status: "unavailable" };
  }
}
