import type { Metadata } from "next";
import { notFound } from "next/navigation";

import { AccessState } from "../../../../../../../../components/AccessState.tsx";
import { TemplateBuilder } from "../../../../../../../../components/templates/TemplateBuilder.tsx";
import { redirectToSignIn } from "../../../../../../../../lib/auth/signInRedirect.ts";
import { requireWorkspaceAccess } from "../../../../../../../../lib/guards/server.ts";
import { getMessages } from "../../../../../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../../../../../lib/i18n/params.ts";
import { canEditTemplates } from "../../../../../../../../lib/templates/roles.ts";

/*
 * BUS-12 template builder, existing template (T02-T02; UX route /w/:wid/templates/:id/edit). Owner, Admin and Member
 * only: a Viewer gets the localized 403 state. A malformed template id is a 404 before any lookup. The template is loaded
 * in the browser through the gateway (its ETags are needed there). Never cached.
 */
export const dynamic = "force-dynamic";

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

type Props = { params: Promise<{ locale: string; workspaceId: string; templateId: string }> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return { title: getMessages(localeParam((await params).locale)).templates.editDocumentTitle };
}

export default async function EditTemplatePage({ params }: Props) {
  const { locale: rawLocale, workspaceId, templateId } = await params;
  const locale = localeParam(rawLocale);
  if (!UUID.test(templateId)) notFound();
  const decision = await requireWorkspaceAccess(workspaceId);
  if (decision.kind === "denied") {
    if (decision.reason === "not-found") notFound();
    if (decision.reason === "unauthenticated") await redirectToSignIn(locale, `/${locale}/w/${workspaceId}/templates/${templateId}/edit`);
    return <AccessState locale={locale} surface="business" reason={decision.reason} embedded />;
  }
  if (!canEditTemplates(decision.workspace.role)) return <AccessState locale={locale} surface="business" reason="forbidden" embedded />;
  const id = decision.workspace.workspaceId;
  return <TemplateBuilder key={`${id}:${templateId}`} locale={locale} workspaceId={id} templateId={templateId.toLowerCase()} copy={getMessages(locale).templates} />;
}
