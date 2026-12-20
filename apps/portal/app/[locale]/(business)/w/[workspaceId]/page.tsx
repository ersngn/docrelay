import { EmptyState } from "@docrelay/ui/empty-state";
import { LoadingState } from "@docrelay/ui/loading-state";
import { PageHeader } from "@docrelay/ui/page-header";

import { notFound } from "next/navigation";
import { Suspense } from "react";

import { AccessState } from "../../../../../components/AccessState.tsx";
import { UsageCard } from "../../../../../components/billing/UsageCard.tsx";
import { redirectToSignIn } from "../../../../../lib/auth/signInRedirect.ts";
import { currentSubscription, currentUsage } from "../../../../../lib/billing/server.ts";
import { billingState, canViewBilling } from "../../../../../lib/billing/usage.ts";
import { requireWorkspaceAccess } from "../../../../../lib/guards/server.ts";
import type { Locale } from "../../../../../lib/i18n/locales.ts";
import type { BillingMessages } from "../../../../../lib/i18n/messages/billing.ts";
import { getMessages } from "../../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../../lib/i18n/params.ts";
import { currentWorkspace } from "../../../../../lib/workspaces/server.ts";

/*
 * The minimal workspace home (W01, owner decision D-13): the real workspace name and the caller's role, from the server's
 * membership check of this request. B01-T03 (OD-B01-8) adds the usage card for Owner and Admin (BUS-01's usage summary;
 * the BUS-01 Dashboard itself is H01); other roles see no billing data and cause no billing read. Re-checks access: pages
 * render in parallel with layouts and are re-rendered on navigation when the layout is not.
 */
export const dynamic = "force-dynamic";

async function HomeUsage({ workspaceId, locale, copy }: { workspaceId: string; locale: Locale; copy: BillingMessages }) {
  const [subscription, usage, workspace] = await Promise.all([currentSubscription(workspaceId), currentUsage(workspaceId), currentWorkspace(workspaceId)]);
  return (
    <UsageCard
      state={billingState(subscription, usage)}
      locale={locale}
      timeZone={workspace.status === "ok" ? workspace.value.timeZone : "UTC"}
      copy={copy}
      billingHref={`/${locale}/w/${workspaceId}/billing`}
    />
  );
}

export default async function WorkspaceHome({ params }: { params: Promise<{ locale: string; workspaceId: string }> }) {
  const { locale: rawLocale, workspaceId } = await params;
  const locale = localeParam(rawLocale);
  const decision = await requireWorkspaceAccess(workspaceId);
  if (decision.kind === "denied") {
    // The layout may be a persistent (soft-navigation) render; the page decides for itself.
    if (decision.reason === "not-found") notFound();
    if (decision.reason === "unauthenticated") await redirectToSignIn(locale, `/${locale}/w/${workspaceId}`);
    return <AccessState locale={locale} surface="business" reason={decision.reason} embedded />;
  }
  const messages = getMessages(locale);
  const copy = messages.workspaces.home;
  return (
    <div className="flex flex-col gap-6">
      <PageHeader title={decision.workspace.name} />
      <p className="text-dr-muted" data-workspace-role={decision.workspace.role}>
        {copy.roleLine.replace("{role}", messages.shell.roles[decision.workspace.role])}
      </p>
      {canViewBilling(decision.workspace.role) && (
        <Suspense fallback={<LoadingState label={messages.billing.loading} />}>
          <HomeUsage workspaceId={decision.workspace.workspaceId} locale={locale} copy={messages.billing} />
        </Suspense>
      )}
      <EmptyState variant="first-use" title={decision.workspace.name} description={copy.body} headingLevel={2} />
    </div>
  );
}
