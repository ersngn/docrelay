import { Link } from "@docrelay/ui/link";
import NextLink from "next/link";

import { formatInstant, meters, type BillingState } from "../../lib/billing/usage.ts";
import type { Locale } from "../../lib/i18n/locales.ts";
import type { BillingMessages } from "../../lib/i18n/messages/billing.ts";
import { UsageMeters } from "./UsageMeters.tsx";

/*
 * The workspace home usage card for Owner and Admin (B01-T03; OD-B01-8: BUS-01's usage summary, which H01 later places on
 * the dashboard). The same meters as BUS-18, the trial end, and a link to BUS-18. A failed read says so in one line; it never
 * shows zero usage. Server-rendered.
 */
export function UsageCard({ state, locale, timeZone, copy, billingHref }: {
  state: BillingState;
  locale: Locale;
  timeZone: string;
  copy: BillingMessages;
  billingHref: string;
}) {
  let body;
  if (state.kind === "ready") {
    const { subscription, usage } = state;
    const line = subscription.status === "expired"
      ? copy.card.expired
      : subscription.status === "trialing" && subscription.periodEnd !== null
        ? copy.card.trialEnds.replace("{date}", formatInstant(subscription.periodEnd, locale, timeZone))
        : copy.plan.statuses[subscription.status];
    body = (
      <>
        <p className="text-dr-muted" data-usage-card-status={subscription.status}>{line}</p>
        <UsageMeters meters={meters(usage, locale)} copy={copy.usage} idPrefix="home-usage" />
      </>
    );
  } else {
    body = (
      <p className="text-dr-muted" data-usage-card-state={state.kind === "unprovisioned" ? "unprovisioned" : "unavailable"}>
        {state.kind === "unprovisioned" ? copy.card.unprovisioned : copy.card.unavailable}
      </p>
    );
  }

  return (
    <section aria-labelledby="home-usage" className="flex max-w-2xl flex-col gap-4 rounded-dr-lg border border-dr-border bg-dr-surface p-4 tablet:p-6" data-usage-card>
      <h2 id="home-usage" className="type-section">{copy.card.heading}</h2>
      {body}
      <div>
        <Link variant="standalone" asChild>
          <NextLink href={billingHref}>{copy.card.link}</NextLink>
        </Link>
      </div>
    </section>
  );
}
