import { LoadingState } from "@docrelay/ui/loading-state";
import { PageHeader } from "@docrelay/ui/page-header";
import type { Metadata } from "next";
import { notFound } from "next/navigation";
import { Suspense } from "react";

import { AccessState } from "../../../../../../components/AccessState.tsx";
import { BillingOverview } from "../../../../../../components/billing/BillingOverview.tsx";
import { redirectToSignIn } from "../../../../../../lib/auth/signInRedirect.ts";
import { currentSubscription, currentUsage } from "../../../../../../lib/billing/server.ts";
import { billingState, canViewBilling } from "../../../../../../lib/billing/usage.ts";
import { requireWorkspaceAccess } from "../../../../../../lib/guards/server.ts";
import type { Locale } from "../../../../../../lib/i18n/locales.ts";
import type { BillingMessages } from "../../../../../../lib/i18n/messages/billing.ts";
import { getMessages } from "../../../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../../../lib/i18n/params.ts";
import { currentWorkspace } from "../../../../../../lib/workspaces/server.ts";

/*
 * BUS-18 Billing & usage (B01-T03; design §5.8, §5.9, OD-B01-8). Re-checks access like every business page: the route id
 * is only a selector. Owner and Admin only ("Rol: Owner; Admin kullanım görüntüleme"); a Member or Viewer gets the same
 * not-found state as a non-member (presentation only: the API answers them 403). The header renders at once and the
 * billing reads stream in behind one polite loading announcement. Read only: no checkout, price or plan choice. Never
 * cached.
 */
export const dynamic = "force-dynamic";

type Props = { params: Promise<{ locale: string; workspaceId: string }> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return { title: getMessages(localeParam((await params).locale)).billing.documentTitle };
}

async function BillingContent({ workspaceId, locale, copy, path }: { workspaceId: string; locale: Locale; copy: BillingMessages; path: string }) {
  const [subscription, usage, workspace] = await Promise.all([currentSubscription(workspaceId), currentUsage(workspaceId), currentWorkspace(workspaceId)]);
  return (
    <BillingOverview
      state={billingState(subscription, usage)}
      locale={locale}
      timeZone={workspace.status === "ok" ? workspace.value.timeZone : "UTC"}
      copy={copy}
      reloadHref={path}
    />
  );
}

export default async function BillingPage({ params }: Props) {
  const { locale: rawLocale, workspaceId } = await params;
  const locale = localeParam(rawLocale);
  const path = `/${locale}/w/${workspaceId}/billing`;
  const decision = await requireWorkspaceAccess(workspaceId);
  if (decision.kind === "denied") {
    if (decision.reason === "not-found") notFound();
    if (decision.reason === "unauthenticated") await redirectToSignIn(locale, path);
    return <AccessState locale={locale} surface="business" reason={decision.reason} embedded />;
  }
  if (!canViewBilling(decision.workspace.role)) notFound();

  const copy = getMessages(locale).billing;
  return (
    <div className="flex flex-col gap-8" data-billing-page>
      <PageHeader title={copy.heading} description={copy.intro} />
      <Suspense fallback={<LoadingState label={copy.loading} />}>
        <BillingContent workspaceId={decision.workspace.workspaceId} locale={locale} copy={copy} path={path} />
      </Suspense>
    </div>
  );
}
