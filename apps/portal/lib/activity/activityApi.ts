import type { paths } from "@docrelay/api-types";
import createClient from "openapi-fetch";

import { failureOf, type IdentityFailure } from "../auth/identityApi.ts";
import type { Locale } from "../i18n/locales.ts";
import { isActivityEntry, listQuery, type ActivityEntry, type ActivityFilter } from "./activityLog.ts";

/*
 * Browser client of ListActivity (`GET /workspaces/{workspaceId}/activity`) through the portal's own origin
 * (lib/api/workspacesGateway.ts), typed from the generated OpenAPI types. Read only: no CSRF token, no mutation. Nothing is
 * retried here; the user retries. API error text is never passed on: failures are kinds, worded by the portal.
 */
export type ActivityFailure = IdentityFailure | { kind: "forbidden" } | { kind: "notFound" } | { kind: "invalidCursor" };

export type ActivityResult<T> = { ok: true; value: T } | { ok: false; failure: ActivityFailure };

export interface ActivityPage {
  items: ActivityEntry[];
  nextCursor: string | null;
}

function codeOf(problem: unknown): unknown {
  return typeof problem === "object" && problem !== null && "code" in problem ? (problem as { code: unknown }).code : null;
}

export function activityFailureOf(response: Response, problem: unknown): ActivityFailure {
  const code = codeOf(problem);
  if (response.status === 403 && code === "FORBIDDEN") return { kind: "forbidden" };
  if (response.status === 404) return { kind: "notFound" };
  if (response.status === 400 && code === "INVALID_CURSOR") return { kind: "invalidCursor" };
  return failureOf(response, problem);
}

export function createActivityApi(workspaceId: string, timeZone: string, send: typeof fetch = (...request) => fetch(...request), origin = "") {
  const client = createClient<paths>({ baseUrl: `${origin}/api/v1`, credentials: "same-origin", cache: "no-store", fetch: send });
  return {
    async page(filter: ActivityFilter, cursor: string | null, locale: Locale, signal?: AbortSignal): Promise<ActivityResult<ActivityPage>> {
      try {
        const { data, error, response } = await client.GET("/workspaces/{workspaceId}/activity", {
          params: { path: { workspaceId }, query: listQuery(filter, cursor, timeZone), header: { "Accept-Language": locale } },
          signal,
        });
        if (response.status === 200 && data && Array.isArray(data.items) && data.items.every(isActivityEntry)
          && (data.nextCursor === null || typeof data.nextCursor === "string")) {
          return { ok: true, value: { items: data.items as ActivityEntry[], nextCursor: data.nextCursor } };
        }
        return { ok: false, failure: response.ok ? { kind: "unexpected" } : activityFailureOf(response, error) };
      } catch {
        return { ok: false, failure: { kind: "network" } };
      }
    },
  };
}

export type ActivityApi = ReturnType<typeof createActivityApi>;
