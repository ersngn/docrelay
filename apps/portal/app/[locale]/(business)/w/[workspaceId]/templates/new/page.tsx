import type { Metadata } from "next";
import { notFound } from "next/navigation";

import { AccessState } from "../../../../../../../components/AccessState.tsx";
import { TemplateBuilder } from "../../../../../../../components/templates/TemplateBuilder.tsx";
import { redirectToSignIn } from "../../../../../../../lib/auth/signInRedirect.ts";
import { requireWorkspaceAccess } from "../../../../../../../lib/guards/server.ts";
import { getMessages } from "../../../../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../../../../lib/i18n/params.ts";
import { canEditTemplates } from "../../../../../../../lib/templates/roles.ts";

/*
 * BUS-12 template builder, new template (T02-T02). Owner, Admin and Member only: a Viewer gets the localized 403 state
 * (no read-only builder; T02 design §13). Presentation only; the API authorizes every request. Never cached.
 */
export const dynamic = "force-dynamic";

type Props = { params: Promise<{ locale: string; workspaceId: string }> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return { title: getMessages(localeParam((await params).locale)).templates.newDocumentTitle };
}

export default async function NewTemplatePage({ params }: Props) {
  const { locale: rawLocale, workspaceId } = await params;
  const locale = localeParam(rawLocale);
  const decision = await requireWorkspaceAccess(workspaceId);
  if (decision.kind === "denied") {
    if (decision.reason === "not-found") notFound();
    if (decision.reason === "unauthenticated") await redirectToSignIn(locale, `/${locale}/w/${workspaceId}/templates/new`);
    return <AccessState locale={locale} surface="business" reason={decision.reason} embedded />;
  }
  if (!canEditTemplates(decision.workspace.role)) return <AccessState locale={locale} surface="business" reason="forbidden" embedded />;
  const id = decision.workspace.workspaceId;
  return <TemplateBuilder key={id} locale={locale} workspaceId={id} templateId={null} copy={getMessages(locale).templates} />;
}
