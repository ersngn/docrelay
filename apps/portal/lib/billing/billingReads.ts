import { getJson, type ReadContext, type WorkspaceRead } from "../workspaces/workspaceReads.ts";

/*
 * Server-side reads of the B01 billing operations for BUS-18 and the workspace home usage card (B01 design §5.8, §5.9;
 * OD-B01-8): getSubscription (GET /workspaces/{id}/billing/subscription) and getUsage (GET /workspaces/{id}/billing/usage).
 * Same transport as the W01 reads (session cookie and the edge's client headers only, no cache, no retry, a short timeout).
 * The API decides from the caller's current membership (Owner and Admin; others 403, non-members 404). Any answer that is
 * not exactly the contract shape is "unavailable", never a default: a failed read must not look like an empty plan or
 * zero usage. Read only: nothing here starts a checkout or changes a plan.
 */
export type SubscriptionStatus = "trialing" | "active" | "past_due" | "suspended" | "cancelled" | "expired";
export type QuotaDimension = "seats" | "active_collections" | "storage_bytes";

export interface Subscription {
  status: SubscriptionStatus;
  /** End of the current period (the trial end for a trial); an ISO-8601 instant. */
  periodEnd: string | null;
}

export interface UsageItem {
  dimension: QuotaDimension;
  limit: number;
  committed: number;
  reserved: number;
}

export interface Usage {
  items: UsageItem[];
  asOf: string;
}

/** A billing read; `forbidden` is the API's 403 (a member without the billing permission). */
export type BillingRead<T> = WorkspaceRead<T> | { status: "forbidden" };

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const INSTANT = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,9})?(Z|[+-]\d{2}:\d{2})$/;
const STATUSES: readonly string[] = ["trialing", "active", "past_due", "suspended", "cancelled", "expired"];
const DIMENSIONS: readonly string[] = ["seats", "active_collections", "storage_bytes"];

const isInstant = (value: unknown): value is string => typeof value === "string" && INSTANT.test(value) && !Number.isNaN(Date.parse(value));
const isCount = (value: unknown): value is number => typeof value === "number" && Number.isSafeInteger(value) && value >= 0;

async function read(context: ReadContext, workspaceId: string, resource: "subscription" | "usage"): Promise<BillingRead<unknown>> {
  if (!UUID.test(workspaceId)) return { status: "none" };
  // getJson maps 401, 404 and failures; a 403 arrives as "unavailable", so ask for it explicitly.
  let forbidden = false;
  const send = context.send ?? fetch;
  const result = await getJson(`/api/v1/workspaces/${workspaceId.toLowerCase()}/billing/${resource}`, {
    ...context,
    send: async (input, init) => {
      const response = await send(input, init);
      forbidden = response.status === 403;
      return response;
    },
  });
  return forbidden ? { status: "forbidden" } : result;
}

/** getSubscription; `none` when the workspace has no subscription yet (the trial is not provisioned) or is not visible. */
export async function readSubscription(context: ReadContext, workspaceId: string): Promise<BillingRead<Subscription>> {
  const result = await read(context, workspaceId, "subscription");
  if (result.status !== "ok") return result;
  const body = result.value as { status?: unknown; periodEnd?: unknown };
  return typeof body === "object" && body !== null && typeof body.status === "string" && STATUSES.includes(body.status)
    && (body.periodEnd === null || isInstant(body.periodEnd))
    ? { status: "ok", value: { status: body.status as SubscriptionStatus, periodEnd: body.periodEnd } }
    : { status: "unavailable" };
}

/** getUsage; an unprovisioned workspace answers `items: []`; otherwise all three dimensions, each once. */
export async function readUsage(context: ReadContext, workspaceId: string): Promise<BillingRead<Usage>> {
  const result = await read(context, workspaceId, "usage");
  if (result.status !== "ok") return result.status === "none" ? { status: "none" } : result;
  const body = result.value as { items?: unknown; asOf?: unknown };
  // Exactly the contract: no items (not provisioned) or all three dimensions; a partial answer is never shown as complete.
  if (typeof body !== "object" || body === null || !Array.isArray(body.items) || ![0, 3].includes(body.items.length) || !isInstant(body.asOf)) {
    return { status: "unavailable" };
  }

  const items: UsageItem[] = [];
  for (const raw of body.items as unknown[]) {
    const item = raw as Partial<UsageItem> | null;
    if (typeof item !== "object" || item === null || typeof item.dimension !== "string" || !DIMENSIONS.includes(item.dimension)
      || items.some((seen) => seen.dimension === item.dimension) || !isCount(item.limit) || !isCount(item.committed) || !isCount(item.reserved)) {
      return { status: "unavailable" };
    }

    items.push({ dimension: item.dimension, limit: item.limit, committed: item.committed, reserved: item.reserved });
  }

  return { status: "ok", value: { items, asOf: body.asOf } };
}
