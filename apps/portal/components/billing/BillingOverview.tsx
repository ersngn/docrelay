import { Badge, type BadgeTone } from "@docrelay/ui/badge";
import { Banner } from "@docrelay/ui/banner";
import { EmptyState } from "@docrelay/ui/empty-state";
import { ErrorState } from "@docrelay/ui/error-state";
import { Link } from "@docrelay/ui/link";

import type { SubscriptionStatus } from "../../lib/billing/billingReads.ts";
import { formatInstant, meters, type BillingState } from "../../lib/billing/usage.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { BillingMessages } from "../../lib/i18n/messages/billing.ts";
import { UsageMeters } from "./UsageMeters.tsx";

/*
 * BUS-18 Billing & usage body (B01-T03; design §5.9, OD-B01-8): the effective plan status, the trial end in the workspace
 * time zone, the three usage meters and "pricing not available yet". No checkout, no price, no plan choice (B03). States:
 * ready, expired (a banner above the same content), unprovisioned (the trial is being set up) and unavailable (a failed
 * read, with a reload link); a 403 from the API (a role change since the page's check) shows the same data-free unavailable
 * state. The page renders the header and the loading state around it. Server-rendered.
 */
const TONE: Record<SubscriptionStatus, BadgeTone> = {
  trialing: "info",
  active: "success",
  past_due: "warning",
  suspended: "error",
  cancelled: "neutral",
  expired: "warning",
};

export function BillingOverview({ state, locale, timeZone, copy, reloadHref }: {
  state: BillingState;
  locale: Locale;
  timeZone: string;
  copy: BillingMessages;
  reloadHref: string;
}) {
  if (state.kind === "unavailable" || state.kind === "forbidden") {
    return (
      <ErrorState
        variant="error"
        title={copy.unavailable.title}
        description={copy.unavailable.body}
        action={<Link variant="standalone" href={reloadHref}>{copy.unavailable.retry}</Link>}
        data-billing-state="unavailable"
      />
    );
  }

  if (state.kind === "unprovisioned") {
    return (
      <EmptyState
        variant="first-use"
        title={copy.unprovisioned.title}
        description={copy.unprovisioned.body}
        action={<Link variant="standalone" href={reloadHref}>{copy.unavailable.retry}</Link>}
        data-billing-state="unprovisioned"
      />
    );
  }

  const { subscription, usage } = state;
  const expired = subscription.status === "expired";
  const trial = subscription.status === "trialing" || expired;
  return (
    <div className="flex flex-col gap-8" data-billing-state="ready" data-billing-status={subscription.status}>
      {expired && (
        <div className="max-w-2xl" data-billing-expired>
          <Banner tone="warning" title={copy.plan.expiredTitle}>{copy.plan.expiredBody}</Banner>
        </div>
      )}
      <section aria-labelledby="billing-plan" className="flex max-w-2xl flex-col gap-4" data-billing-section="plan">
        <h2 id="billing-plan" className="type-section">{copy.plan.heading}</h2>
        <dl className="grid grid-cols-1 gap-x-8 gap-y-3 rounded-dr-md border border-dr-border bg-dr-surface p-4 tablet:grid-cols-2">
          <div className="flex flex-col gap-1">
            <dt className="type-label text-dr-muted">{copy.plan.statusLabel}</dt>
            <dd data-billing-status-label>
              <Badge tone={TONE[subscription.status]}>{copy.plan.statuses[subscription.status]}</Badge>
            </dd>
          </div>
          {subscription.periodEnd !== null && (
            <div className="flex flex-col gap-1">
              <dt className="type-label text-dr-muted">{expired ? copy.plan.trialEndedLabel : trial ? copy.plan.trialEndsLabel : copy.plan.periodEndsLabel}</dt>
              <dd className="text-dr-text" data-billing-period-end>
                <time dateTime={subscription.periodEnd}>{formatInstant(subscription.periodEnd, locale, timeZone)}</time>
              </dd>
            </div>
          )}
        </dl>
      </section>
      <section aria-labelledby="billing-usage" className="flex max-w-2xl flex-col gap-4" data-billing-section="usage">
        <div className="flex flex-wrap items-baseline justify-between gap-x-4 gap-y-1">
          <h2 id="billing-usage" className="type-section">{copy.usage.heading}</h2>
          <p className="type-caption text-dr-muted" data-billing-as-of>
            {copy.usage.asOf.replace("{time}", formatInstant(usage.asOf, locale, timeZone))}
          </p>
        </div>
        <div className="rounded-dr-md border border-dr-border bg-dr-surface p-4">
          <UsageMeters meters={meters(usage, locale)} copy={copy.usage} idPrefix="billing-usage" />
        </div>
        <p className="type-caption text-dr-muted">{copy.usage.overLimitNote}</p>
      </section>
      <section aria-labelledby="billing-pricing" className="flex max-w-2xl flex-col gap-2" data-billing-section="pricing">
        <h2 id="billing-pricing" className="type-section">{copy.pricing.heading}</h2>
        <p className="text-dr-muted" data-billing-pricing>{copy.pricing.body}</p>
      </section>
    </div>
  );
}
