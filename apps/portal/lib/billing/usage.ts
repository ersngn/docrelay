import type { MembershipRole } from "../guards/types.ts";
import { formatDateTime, formatNumber } from "../i18n/format.ts";
import type { Locale } from "../i18n/locales.ts";
import type { BillingRead, QuotaDimension, Subscription, Usage } from "./billingReads.ts";

/*
 * Pure view model of BUS-18 and the home usage card (B01 design §5.9, OD-B01-8). Usage counts what is committed and what is
 * reserved (owner decision: reserved usage counts), in one fixed order. Storage is shown in decimal gigabytes (10^9 bytes).
 * Usage above 100 % can only come from the bounded existing-delivery allowance (OD-B01-5); it is shown as over the limit in
 * text, never by colour alone. Presentation only: the API authorizes every read.
 */
/** BUS-18 "Rol: Owner; Admin kullanım görüntüleme" (the API's billing read permission). Presentation only. */
export function canViewBilling(role: MembershipRole): boolean {
  return role === "owner" || role === "admin";
}

export const DIMENSION_ORDER: readonly QuotaDimension[] = ["seats", "active_collections", "storage_bytes"];

const GIGABYTE = 1_000_000_000;

export interface Meter {
  dimension: QuotaDimension;
  /** committed + reserved */
  used: number;
  limit: number;
  reserved: number;
  /** used / limit; 0 for an unused zero limit, Infinity for a used zero limit. */
  ratio: number;
  over: boolean;
  usedText: string;
  limitText: string;
  reservedText: string;
}

export function formatQuantity(dimension: QuotaDimension, value: number, locale: Locale): string {
  return dimension === "storage_bytes"
    ? formatNumber(value / GIGABYTE, locale, { style: "unit", unit: "gigabyte", unitDisplay: "short", maximumFractionDigits: 2 })
    : formatNumber(value, locale, { maximumFractionDigits: 0 });
}

export function meters(usage: Usage, locale: Locale): Meter[] {
  return DIMENSION_ORDER.flatMap((dimension) => {
    const item = usage.items.find((i) => i.dimension === dimension);
    if (!item) return [];
    const used = item.committed + item.reserved;
    const ratio = item.limit > 0 ? used / item.limit : used > 0 ? Number.POSITIVE_INFINITY : 0;
    return [{
      dimension,
      used,
      limit: item.limit,
      reserved: item.reserved,
      ratio,
      over: used > item.limit,
      usedText: formatQuantity(dimension, used, locale),
      limitText: formatQuantity(dimension, item.limit, locale),
      reservedText: formatQuantity(dimension, item.reserved, locale),
    }];
  });
}

/** Width of the filled bar, 0–100 (an over-limit meter is full). */
export function fillPercent(meter: Meter): number {
  return Math.round(Math.min(Math.max(meter.ratio, 0), 1) * 100);
}

export type BillingState =
  | { kind: "ready"; subscription: Subscription; usage: Usage }
  | { kind: "unprovisioned" }
  | { kind: "forbidden" }
  | { kind: "unavailable" };

/**
 * One state from the two reads. No subscription (404) with no usage items is a trial that is not provisioned yet; a 403 from
 * either read is the caller's role; anything inconsistent or failed is unavailable.
 */
export function billingState(subscription: BillingRead<Subscription>, usage: BillingRead<Usage>): BillingState {
  if (subscription.status === "forbidden" || usage.status === "forbidden") return { kind: "forbidden" };
  if (subscription.status === "none" && usage.status === "ok" && usage.value.items.length === 0) return { kind: "unprovisioned" };
  if (subscription.status === "ok" && usage.status === "ok" && usage.value.items.length > 0) {
    return { kind: "ready", subscription: subscription.value, usage: usage.value };
  }

  return { kind: "unavailable" };
}

/** An instant in the workspace's time zone with the zone shown; UTC if the zone is unknown to this runtime. */
export function formatInstant(value: string, locale: Locale, timeZone: string): string {
  try {
    return formatDateTime(value, locale, timeZone);
  } catch (error) {
    if (error instanceof RangeError) return formatDateTime(value, locale, "UTC");
    throw error;
  }
}
