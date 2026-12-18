import { BUSINESS_COOKIE } from "./identityGateway.ts";

/*
 * Transport of the T02 Templates operations through the portal gateway (T02-T02; T02 design §22.2 and the T02-T01
 * obligations §19.2 B and §21: GW-1, GW-2, the 120 s pre-header bound, OD-T02-20). Server-only.
 *
 * - Request bodies (createTemplate, replaceTemplateFields, updateTemplateMetadata) are STREAMED upstream with the
 *   browser's declared Content-Length, pulled only as the API reads them (GW-2): the portal never holds a whole body, so
 *   concurrent maximal bodies cannot accumulate in its memory, and the API reserves admission budget for the declared
 *   size. A field-list body declared above the API's C-9 limit (16 MiB) is refused before anything is read; a stream
 *   that passes 16 MiB is cancelled. The API keeps its own media-type and metadata-size rules (32 KiB).
 * - Response bodies are forwarded as pull-based streams with back-pressure (GW-1): one chunk is read from the API only
 *   when the browser asks for one, so a version page is never buffered. An abort (deadline, API reset, client gone)
 *   errors the stream. Limitation (verified with `next start`, T02-T02.md §8): Next.js 16 then ends the HTTP response
 *   with a clean terminating chunk, so the abort is not visible at the transport level; the bytes delivered are an
 *   incomplete JSON document that never parses, and the portal client reports it as "incomplete".
 * - Deadlines follow the API's approved bounds instead of the portal's general 10 s: the request upload, then the
 *   wait for the response headers (≥ T_pre_max 120 s), then the response body (≥ T_resp_max 300 s). Each has a margin
 *   so the API's own deadline (and its truthful 503 or abort) normally comes first.
 * - Cancellation: when the browser goes away, the upstream request is aborted.
 * - Gated reads (getTemplateDraft, getTemplateVersion, listTemplateVersions) are limited to ONE in flight per browser
 *   session in this portal process; a second concurrent one gets 429 with Retry-After. A cross-site or navigation
 *   request for a gated read is refused (404) before it can take the place. This is session-scoped
 *   protection of the portal, not a distributed or principal-level guarantee: the API's admission gate stays the
 *   authority for every principal and workspace. The session is identified by a SHA-256 digest of its cookie value;
 *   the value itself is never kept.
 */
export const TEMPLATE_FIELDS_BODY_MAX = 16 * 1024 * 1024;

/** The request's declared body length: a number, null when absent, "invalid" when malformed. */
export function declaredLength(headers: Headers): number | null | "invalid" {
  const value = headers.get("content-length");
  if (value === null) return null;
  return /^\d{1,10}$/.test(value) ? Number(value) : "invalid";
}

/**
 * True for a request a cross-site page can trigger with the Lax session cookie: a top-level navigation, or any fetch
 * metadata other than same-origin. Browsers send Sec-Fetch-* on every request; their absence (non-browser clients)
 * is not treated as cross-site.
 */
export function crossSiteOrNavigation(headers: Headers): boolean {
  const site = headers.get("sec-fetch-site");
  const mode = headers.get("sec-fetch-mode");
  return mode === "navigate" || (site !== null && site !== "same-origin");
}

export interface TemplateDeadlines {
  uploadMs: number;
  preHeaderMs: number;
  responseMs: number;
}

export const TEMPLATE_DEADLINES: TemplateDeadlines = { uploadMs: 300_000, preHeaderMs: 150_000, responseMs: 330_000 };

const inFlight = new Set<string>();

/** The digest of the request's business session cookie, or null without one (the API then answers 401 itself). */
export async function sessionKey(headers: Headers): Promise<string | null> {
  const pair = (headers.get("cookie") ?? "").split(";").map((p) => p.trim()).find((p) => p.startsWith(`${BUSINESS_COOKIE}=`));
  const value = pair?.slice(BUSINESS_COOKIE.length + 1) ?? "";
  if (value === "") return null;
  const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(value));
  return Buffer.from(digest).toString("base64url");
}

/** Reserves the session's single gated-read place; false when one is already in flight. */
export function acquireGatedRead(key: string): boolean {
  if (inFlight.has(key)) return false;
  inFlight.add(key);
  return true;
}

export function releaseGatedRead(key: string): void {
  inFlight.delete(key);
}

/** For tests: how many sessions hold a gated read now. */
export function gatedReadsInFlight(): number {
  return inFlight.size;
}

export function busyProblem(): Response {
  const body = { type: "urn:docrelay:problem:rate-limited", title: "RATE_LIMITED", status: 429, code: "RATE_LIMITED", traceId: crypto.randomUUID() };
  return new Response(JSON.stringify(body), { status: 429, headers: { "content-type": "application/problem+json", "cache-control": "no-store", "retry-after": "1" } });
}

export type UploadOutcome = "complete" | "tooLarge" | "clientFailed" | "pending";

/**
 * The incoming body as a pull-based stream limited to `max` bytes. Nothing is read before the upstream asks for it, and
 * at most one chunk is held. `state.outcome` says how it ended; `onComplete` runs once the whole body was forwarded.
 */
export function limitedStream(body: ReadableStream<Uint8Array>, max: number, state: { outcome: UploadOutcome; bytes?: number }, onComplete: () => void): ReadableStream<Uint8Array> {
  const reader = body.getReader();
  let size = 0;
  return new ReadableStream<Uint8Array>(
    {
      async pull(controller) {
        let next: ReadableStreamReadResult<Uint8Array>;
        try {
          next = await reader.read();
        } catch (error) {
          state.outcome = "clientFailed";
          controller.error(error);
          return;
        }
        if (next.done) {
          state.outcome = "complete";
          controller.close();
          onComplete();
          return;
        }
        size += next.value.byteLength;
        state.bytes = size;
        if (size > max) {
          state.outcome = "tooLarge";
          await reader.cancel().catch(() => {});
          controller.error(new Error("request body above the limit"));
          return;
        }
        controller.enqueue(next.value);
      },
      cancel(reason) {
        return reader.cancel(reason).catch(() => {});
      },
    },
    { highWaterMark: 0 },
  );
}

/**
 * The upstream response body as a pull-based stream: one upstream read per downstream pull. `finish` runs exactly once
 * when the body ends, fails, is cancelled by the browser or is aborted.
 */
export function forwardedBody(upstream: ReadableStream<Uint8Array>, finish: () => void): ReadableStream<Uint8Array> {
  const reader = upstream.getReader();
  let done = false;
  const end = () => {
    if (done) return;
    done = true;
    finish();
  };
  return new ReadableStream<Uint8Array>(
    {
      async pull(controller) {
        try {
          const next = await reader.read();
          if (next.done) {
            end();
            controller.close();
          } else {
            controller.enqueue(next.value);
          }
        } catch (error) {
          end();
          controller.error(error);
        }
      },
      cancel(reason) {
        end();
        return reader.cancel(reason).catch(() => {});
      },
    },
    { highWaterMark: 0 },
  );
}

/** A timer that aborts `controller` after `ms` unless cleared. */
export function deadline(controller: AbortController, ms: number): () => void {
  const timer = setTimeout(() => controller.abort(new Error("deadline")), ms);
  return () => clearTimeout(timer);
}
