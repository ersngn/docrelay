import { EmptyState } from "@docrelay/ui/empty-state";
import { PageHeader } from "@docrelay/ui/page-header";

import { notFound } from "next/navigation";

import { AccessState } from "../../../../../components/AccessState.tsx";
import { redirectToSignIn } from "../../../../../lib/auth/signInRedirect.ts";
import { requireWorkspaceAccess } from "../../../../../lib/guards/server.ts";
import { getMessages } from "../../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../../lib/i18n/params.ts";

/* Placeholder workspace home (BUS-01 Dashboard is a later story). Re-checks access: pages render in parallel with layouts and are re-rendered on navigation when the layout is not. */
export const dynamic = "force-dynamic";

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
  const copy = getMessages(locale).access;
  return (
    <>
      <PageHeader title={copy.placeholder.workspaceTitle} />
      <EmptyState variant="first-use" title={copy.placeholder.workspaceTitle} description={copy.placeholder.workspaceBody} headingLevel={2} />
    </>
  );
}
