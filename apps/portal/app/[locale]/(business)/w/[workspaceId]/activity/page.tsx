import type { Metadata } from "next";
import { notFound } from "next/navigation";

import { AccessState } from "../../../../../../components/AccessState.tsx";
import { ActivityLog } from "../../../../../../components/activity/ActivityLog.tsx";
import { canViewActivity } from "../../../../../../lib/activity/activityLog.ts";
import { redirectToSignIn } from "../../../../../../lib/auth/signInRedirect.ts";
import { currentBusinessSession } from "../../../../../../lib/auth/session.ts";
import { requireWorkspaceAccess } from "../../../../../../lib/guards/server.ts";
import { getMessages } from "../../../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../../../lib/i18n/params.ts";
import { currentWorkspace } from "../../../../../../lib/workspaces/server.ts";

/*
 * BUS-14 activity (U01-T02; design U01 §5.7). Re-checks access like every business page: the route id is only a selector.
 * Owner and Admin only until K01 (OD-U01-2); a Member or Viewer gets the same not-found state as a non-member (presentation
 * only: the API answers them 403). The workspace time zone (for times and the date filter) and the signed-in user's id (for
 * "You") come from the server-side session and workspace reads; without either the page fails closed as unavailable rather
 * than guessing a zone or an actor. Read only. The client component is keyed by workspace. Never cached.
 */
export const dynamic = "force-dynamic";

type Props = { params: Promise<{ locale: string; workspaceId: string }> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return { title: getMessages(localeParam((await params).locale)).activity.documentTitle };
}

export default async function ActivityPage({ params }: Props) {
  const { locale: rawLocale, workspaceId } = await params;
  const locale = localeParam(rawLocale);
  const decision = await requireWorkspaceAccess(workspaceId);
  if (decision.kind === "denied") {
    if (decision.reason === "not-found") notFound();
    if (decision.reason === "unauthenticated") await redirectToSignIn(locale, `/${locale}/w/${workspaceId}/activity`);
    return <AccessState locale={locale} surface="business" reason={decision.reason} embedded />;
  }
  if (!canViewActivity(decision.workspace.role)) notFound();

  const id = decision.workspace.workspaceId;
  // The route id, as the guard read it: the same cached workspace read, so the role and the time zone come from one answer.
  const [session, workspace] = await Promise.all([currentBusinessSession(), currentWorkspace(workspaceId)]);
  if (session.status !== "signedIn" || workspace.status !== "ok") {
    return <AccessState locale={locale} surface="business" reason="unavailable" embedded />;
  }
  return (
    <ActivityLog
      key={id}
      locale={locale}
      workspaceId={id}
      timeZone={workspace.value.timeZone}
      currentUserId={session.userId}
      copy={getMessages(locale).activity}
    />
  );
}
