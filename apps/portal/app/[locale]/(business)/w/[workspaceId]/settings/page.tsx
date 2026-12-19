import type { Metadata } from "next";
import { notFound } from "next/navigation";

import { AccessState } from "../../../../../../components/AccessState.tsx";
import { WorkspaceSettings } from "../../../../../../components/workspaces/WorkspaceSettings.tsx";
import { redirectToSignIn } from "../../../../../../lib/auth/signInRedirect.ts";
import { requireWorkspaceAccess } from "../../../../../../lib/guards/server.ts";
import { getMessages } from "../../../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../../../lib/i18n/params.ts";
import { TIME_ZONES } from "../../../../../../lib/workspaces/referenceData.ts";
import { canManageSettings } from "../../../../../../lib/workspaces/settingsForm.ts";

/*
 * BUS-17 workspace settings (W02-T02; design W02.md §6, OD-W02-4). Re-checks access like every business page: the route id
 * is only a selector. The page is for Owner and Admin only ("Rol: O/A"); a Member or Viewer gets the same not-found state
 * as a non-member (presentation only; the API refuses their writes with 403). The client component is keyed by workspace,
 * so no state of one workspace survives into another. Never cached.
 */
export const dynamic = "force-dynamic";

type Props = { params: Promise<{ locale: string; workspaceId: string }> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return { title: getMessages(localeParam((await params).locale)).settings.documentTitle };
}

export default async function WorkspaceSettingsPage({ params }: Props) {
  const { locale: rawLocale, workspaceId } = await params;
  const locale = localeParam(rawLocale);
  const decision = await requireWorkspaceAccess(workspaceId);
  if (decision.kind === "denied") {
    if (decision.reason === "not-found") notFound();
    if (decision.reason === "unauthenticated") await redirectToSignIn(locale, `/${locale}/w/${workspaceId}/settings`);
    return <AccessState locale={locale} surface="business" reason={decision.reason} embedded />;
  }
  if (!canManageSettings(decision.workspace.role)) notFound();
  const id = decision.workspace.workspaceId;
  return (
    <WorkspaceSettings
      key={id}
      locale={locale}
      workspaceId={id}
      copy={getMessages(locale).settings}
      timeZones={TIME_ZONES.map((zone) => ({ value: zone, label: zone.replaceAll("_", " ") }))}
    />
  );
}
