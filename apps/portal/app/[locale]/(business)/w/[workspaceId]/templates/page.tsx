import type { Metadata } from "next";
import { notFound } from "next/navigation";

import { AccessState } from "../../../../../../components/AccessState.tsx";
import { TemplateLibrary } from "../../../../../../components/templates/TemplateLibrary.tsx";
import { redirectToSignIn } from "../../../../../../lib/auth/signInRedirect.ts";
import { requireWorkspaceAccess } from "../../../../../../lib/guards/server.ts";
import { getMessages } from "../../../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../../../lib/i18n/params.ts";
import { canEditTemplates } from "../../../../../../lib/templates/roles.ts";

/*
 * BUS-11 template library (T02-T02). Re-checks access like every business page: the route id is only a selector, and the
 * role decides which controls are shown (presentation only; the API authorizes every request). Every role reads the
 * library; Owner, Admin and Member also create and edit. Keyed by workspace. Never cached.
 */
export const dynamic = "force-dynamic";

type Props = { params: Promise<{ locale: string; workspaceId: string }> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return { title: getMessages(localeParam((await params).locale)).templates.documentTitle };
}

export default async function TemplatesPage({ params }: Props) {
  const { locale: rawLocale, workspaceId } = await params;
  const locale = localeParam(rawLocale);
  const decision = await requireWorkspaceAccess(workspaceId);
  if (decision.kind === "denied") {
    if (decision.reason === "not-found") notFound();
    if (decision.reason === "unauthenticated") await redirectToSignIn(locale, `/${locale}/w/${workspaceId}/templates`);
    return <AccessState locale={locale} surface="business" reason={decision.reason} embedded />;
  }
  const id = decision.workspace.workspaceId;
  return <TemplateLibrary key={id} locale={locale} workspaceId={id} canWrite={canEditTemplates(decision.workspace.role)} copy={getMessages(locale).templates} />;
}
